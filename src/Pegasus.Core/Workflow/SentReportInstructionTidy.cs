using System.Collections.Concurrent;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Workflow;

/// <summary>
/// A Report sent whose instruction e-mail has not yet been tidied: the answered
/// instruction still sits where Pegasus found it.
/// <paramref name="InternetMessageId"/> is its Message-ID as retained and
/// <paramref name="SentFolderIdentity"/> the mailbox's Sent Items folder: when the
/// stored identity no longer resolves, the instruction is looked up by Message-ID,
/// and the Sent copy, which carries the same Message-ID, is never touched.
/// </summary>
public sealed record SentReportInstructionCandidate(
    Guid OperationId,
    long OperationVersion,
    Guid CaseId,
    Guid RetainedMessageId,
    string MailboxIdentity,
    string ImmutableMessageId,
    int Attempts,
    string? InternetMessageId = null,
    string? SentFolderIdentity = null);

public enum SentReportInstructionTidyOutcome
{
    Moved,
    AlreadyMoved,
    MessageMissing,
    Failed
}

public sealed record SentReportInstructionTidyResult(
    int ExaminedCount,
    int MovedCount,
    int AlreadyMovedCount,
    int MessageMissingCount,
    int FailedCount);

public interface ISentReportInstructionTidyStore
{
    /// <summary>
    /// Confirmed report sends that answered a retained instruction, whose
    /// instruction has not been tidied and has had fewer than
    /// <see cref="TidySentReportInstructions.MaximumAttempts"/> failed attempts,
    /// oldest Sent item first.
    /// </summary>
    Task<IReadOnlyList<SentReportInstructionCandidate>> ListDueAsync(
        int maximumItems,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records one attempt under the operation's version guard. Returns false
    /// when the operation changed since it was listed. A failure counts one
    /// attempt and stays due until the bound is reached.
    /// </summary>
    Task<bool> RecordAsync(
        Guid operationId,
        long expectedVersion,
        SentReportInstructionTidyOutcome outcome,
        string? failureCode,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

/// <summary>One Outlook move of an answered instruction: from its folder to Deleted Items.</summary>
public sealed record RetainedMessageMove(
    string MailboxIdentity,
    string SourceFolderId,
    string ImmutableMessageId,
    string DestinationFolderId);

/// <summary>
/// The mailbox side of the tidy. Only the Worker composes the Graph
/// mover; every other host has <see cref="UnavailableRetainedMessageMover"/>.
/// </summary>
public interface IRetainedMessageMover
{
    // Every member throws ApprovedMailboxServerFaultException when the mailbox's
    // server answers a 5xx; any other failure keeps its own type.
    bool IsAvailable { get; }

    /// <summary>The message's current folder, or null when it is no longer in the mailbox.</summary>
    Task<string?> GetParentFolderIdAsync(
        string mailboxIdentity,
        string immutableMessageId,
        CancellationToken cancellationToken);

    /// <summary>The mailbox's Deleted Items folder identity.</summary>
    Task<string> ResolveDeletedItemsFolderIdAsync(
        string mailboxIdentity,
        CancellationToken cancellationToken);

    /// <summary>
    /// The messages of the mailbox that carry this Message-ID, in whichever
    /// folders they sit: how the original of a staff forward is found when
    /// Pegasus holds no copy of it. The Message-ID is given with or
    /// without its angle brackets.
    /// </summary>
    Task<IReadOnlyList<MailboxMessageLocation>> FindMessagesAsync(
        string mailboxIdentity,
        string internetMessageId,
        CancellationToken cancellationToken);

    Task MoveAsync(
        RetainedMessageMove move,
        CancellationToken cancellationToken);
}

/// <summary>
/// The mailbox's server (Exchange, through Graph) answered a server error. A tidy
/// counts it as no attempt: nothing is recorded and the mailbox is left alone for
/// the rest of the run. The inner exception names Graph's error code and request id.
/// </summary>
public sealed class ApprovedMailboxServerFaultException(Exception inner)
    : Exception(inner.Message, inner);

public sealed class UnavailableRetainedMessageMover : IRetainedMessageMover
{
    public bool IsAvailable => false;

    public Task<string?> GetParentFolderIdAsync(string mailboxIdentity, string immutableMessageId, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);

    public Task<string> ResolveDeletedItemsFolderIdAsync(string mailboxIdentity, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Outlook moves are unavailable in this runtime.");

    public Task<IReadOnlyList<MailboxMessageLocation>> FindMessagesAsync(string mailboxIdentity, string internetMessageId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MailboxMessageLocation>>([]);

    public Task MoveAsync(RetainedMessageMove move, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Outlook moves are unavailable in this runtime.");
}

/// <summary>
/// After a report send is confirmed by its Sent item, moves the answered
/// instruction e-mail to Deleted Items, once, recoverably. It never
/// deletes permanently, never touches an unrelated message, and does nothing in
/// a host that cannot reach the mailbox.
/// </summary>
public sealed class TidySentReportInstructions(
    ISentReportInstructionTidyStore store,
    IRetainedMessageMover mover,
    TimeProvider timeProvider)
{
    public const int MaximumAttempts = 3;
    public const string MailboxNotPermittedFailureCode = "mailbox_not_permitted";
    public const string MoveFailedFailureCode = "move_failed";

    // Outlook allows four concurrent requests per mailbox; two leaves the Worker headroom.
    private const int MaximumConcurrentMoves = 2;

    public async Task<SentReportInstructionTidyResult> ExecuteAsync(
        int maximumItems,
        ActionActor systemActor,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumItems, 1);
        ArgumentNullException.ThrowIfNull(systemActor);
        StaffAuthorization.Require(systemActor, StaffAccessRight.ExecuteSystemWork);
        if (systemActor.Kind != ActorKind.SystemWorker)
        {
            throw new UnauthorizedAccessException(
                "Tidying a sent report's instruction requires a system-worker actor.");
        }

        if (!mover.IsAvailable)
        {
            return new(0, 0, 0, 0, 0);
        }

        var candidates = await store.ListDueAsync(maximumItems, cancellationToken);
        var deletedItemsByMailbox = new ConcurrentDictionary<string, Lazy<Task<string>>>(StringComparer.Ordinal);
        var moved = 0;
        var alreadyMoved = 0;
        var missing = 0;
        var failed = 0;
        var examined = 0;
        var throttled = 0;
        // A mailbox whose Exchange answered 5xx this run: its candidates wait for the next run.
        var unavailable = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        // Sends that answered one retained instruction run one after another, so the
        // later send finds the instruction already moved.
        await Parallel.ForEachAsync(
            candidates.GroupBy(candidate => candidate.RetainedMessageId),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaximumConcurrentMoves,
                CancellationToken = cancellationToken,
            },
            async (sends, token) =>
            {
                foreach (var candidate in sends)
                {
                    // A flag, not a cancellation, so moves already under way finish and record.
                    if (Volatile.Read(ref throttled) != 0)
                    {
                        return;
                    }

                    if (unavailable.ContainsKey(candidate.MailboxIdentity))
                    {
                        continue;
                    }

                    (SentReportInstructionTidyOutcome Outcome, string? FailureCode)? tidied;
                    try
                    {
                        tidied = await TidyOneAsync(
                            candidate, deletedItemsByMailbox, unavailable, token);
                    }
                    catch (ApprovedSentSourceThrottledException)
                    {
                        // The mailbox asked us to wait: nothing was tried, so nothing is
                        // recorded as an attempt and no further candidate is started.
                        Volatile.Write(ref throttled, 1);
                        return;
                    }

                    if (tidied is not { } result)
                    {
                        continue;
                    }

                    var (outcome, failureCode) = result;
                    Interlocked.Increment(ref examined);
                    await store.RecordAsync(
                        candidate.OperationId,
                        candidate.OperationVersion,
                        outcome,
                        failureCode,
                        timeProvider.GetUtcNow(),
                        token);
                    switch (outcome)
                    {
                        case SentReportInstructionTidyOutcome.Moved:
                            Interlocked.Increment(ref moved);
                            break;
                        case SentReportInstructionTidyOutcome.AlreadyMoved:
                            Interlocked.Increment(ref alreadyMoved);
                            break;
                        case SentReportInstructionTidyOutcome.MessageMissing:
                            Interlocked.Increment(ref missing);
                            break;
                        default:
                            Interlocked.Increment(ref failed);
                            break;
                    }
                }
            });

        return new(examined, moved, alreadyMoved, missing, failed);
    }

    /// <summary>
    /// The outcome to record, or null when the mailbox's Exchange answered a server
    /// error: that is no attempt, so nothing is recorded and the mailbox is left
    /// alone for the rest of the run while the other mailboxes carry on.
    /// </summary>
    private async Task<(SentReportInstructionTidyOutcome Outcome, string? FailureCode)?> TidyOneAsync(
        SentReportInstructionCandidate candidate,
        ConcurrentDictionary<string, Lazy<Task<string>>> deletedItemsByMailbox,
        ConcurrentDictionary<string, byte> unavailable,
        CancellationToken cancellationToken)
    {
        try
        {
            var parent = await mover.GetParentFolderIdAsync(
                candidate.MailboxIdentity,
                candidate.ImmutableMessageId,
                cancellationToken);
            if (parent is null)
            {
                // The stored identity no longer resolves, as it does not once another
                // tidy has moved the message: find it by its Message-ID wherever it is.
                if (candidate.InternetMessageId is not { } internetMessageId)
                {
                    return (SentReportInstructionTidyOutcome.MessageMissing, null);
                }

                return (await TidyByMessageIdAsync(
                    candidate, internetMessageId, deletedItemsByMailbox, cancellationToken), null);
            }

            var deleted = await DeletedItemsAsync(candidate.MailboxIdentity, deletedItemsByMailbox, cancellationToken);

            if (string.Equals(parent, deleted, StringComparison.Ordinal))
            {
                return (SentReportInstructionTidyOutcome.AlreadyMoved, null);
            }

            await mover.MoveAsync(
                new RetainedMessageMove(
                    candidate.MailboxIdentity,
                    parent,
                    candidate.ImmutableMessageId,
                    deleted),
                cancellationToken);
            return (SentReportInstructionTidyOutcome.Moved, null);
        }
        catch (Exception exception) when (IsGraphServerFault(exception))
        {
            unavailable.TryAdd(candidate.MailboxIdentity, 0);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            and not ApprovedSentSourceThrottledException)
        {
            return (SentReportInstructionTidyOutcome.Failed, FailureCode(exception));
        }
    }

    /// <summary>
    /// Moves every copy of the instruction's Message-ID in its mailbox, wherever
    /// filed, except the Sent Items copy: Moved if any was moved, AlreadyMoved if
    /// each sits in Deleted Items, MessageMissing if there is none.
    /// </summary>
    private async Task<SentReportInstructionTidyOutcome> TidyByMessageIdAsync(
        SentReportInstructionCandidate candidate,
        string internetMessageId,
        ConcurrentDictionary<string, Lazy<Task<string>>> deletedItemsByMailbox,
        CancellationToken cancellationToken)
    {
        var found = await mover.FindMessagesAsync(
            candidate.MailboxIdentity, internetMessageId, cancellationToken);
        var received = found
            .Where(message => !string.Equals(message.ParentFolderId, candidate.SentFolderIdentity, StringComparison.Ordinal))
            .ToArray();
        if (received.Length == 0)
        {
            return SentReportInstructionTidyOutcome.MessageMissing;
        }

        var deleted = await DeletedItemsAsync(candidate.MailboxIdentity, deletedItemsByMailbox, cancellationToken);
        var moved = false;
        foreach (var message in received)
        {
            if (string.Equals(message.ParentFolderId, deleted, StringComparison.Ordinal))
            {
                continue;
            }

            await mover.MoveAsync(
                new RetainedMessageMove(
                    candidate.MailboxIdentity,
                    message.ParentFolderId,
                    message.ImmutableMessageId,
                    deleted),
                cancellationToken);
            moved = true;
        }

        return moved
            ? SentReportInstructionTidyOutcome.Moved
            : SentReportInstructionTidyOutcome.AlreadyMoved;
    }

    // One lookup per mailbox per run, shared by candidates in flight together; a
    // failed lookup is shared too, and each candidate records its own failure.
    private Task<string> DeletedItemsAsync(
        string mailboxIdentity,
        ConcurrentDictionary<string, Lazy<Task<string>>> deletedItemsByMailbox,
        CancellationToken cancellationToken) =>
        deletedItemsByMailbox.GetOrAdd(
            mailboxIdentity,
            mailbox => new Lazy<Task<string>>(
                () => mover.ResolveDeletedItemsFolderIdAsync(mailbox, cancellationToken))).Value;

    /// <summary>The mailbox's server failed, not the move, so it is no attempt.</summary>
    internal static bool IsGraphServerFault(Exception exception) =>
        exception is ApprovedMailboxServerFaultException;

    private static string FailureCode(Exception exception) => exception switch
    {
        ApprovedMailboxAccessDeniedException or UnauthorizedAccessException => MailboxNotPermittedFailureCode,
        _ => MoveFailedFailureCode
    };
}
