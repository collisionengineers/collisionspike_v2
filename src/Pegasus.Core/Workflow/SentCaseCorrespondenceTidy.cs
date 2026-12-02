using System.Collections.Concurrent;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Workflow;

/// <summary>
/// A confirmed send that carried the Delete case correspondence tick and whose
/// Case's received e-mails have not yet been tidied.
/// <paramref name="PreparedAtUtc"/> is the cut-off: only mail Pegasus held
/// when the send was prepared is moved.
/// </summary>
public sealed record SentCaseCorrespondenceCandidate(
    Guid OperationId,
    long OperationVersion,
    Guid CaseId,
    DateTimeOffset PreparedAtUtc,
    int Attempts);

/// <summary>
/// One received e-mail of the Case, or the original a staff forward among them
/// was made from, in the approved mailbox it sits in.
/// <paramref name="InternetMessageId"/> is its Message-ID as retained (null for a
/// message retained without one) and <paramref name="SentFolderIdentity"/> the
/// mailbox's Sent Items folder: when the stored identity no longer resolves, the
/// message is looked up by Message-ID, and the Sent copy, which carries the same
/// Message-ID, is never touched.
/// </summary>
public sealed record CaseCorrespondenceMessage(
    Guid RetainedMessageId,
    string MailboxIdentity,
    string ImmutableMessageId,
    string? InternetMessageId = null,
    string? SentFolderIdentity = null);

/// <summary>
/// The original of a staff forward among the Case's received e-mails that
/// Pegasus never retained, because the mailbox that forwarded it is not read
/// for Incoming mail or the original arrived before it was. It is named by
/// the forwarding mailbox and the Message-ID the forward answers, and is
/// found in that mailbox itself, so the original goes with its forward
/// whether or not the mailbox's Inbox is read.
/// <paramref name="SentFolderIdentity"/> is the mailbox's Sent Items folder,
/// whose copy is never touched.
/// </summary>
public sealed record UnretainedForwardOriginal(
    string MailboxIdentity,
    string? SentFolderIdentity,
    string InternetMessageId);

/// <summary>One message of a mailbox and the folder it sits in now.</summary>
public sealed record MailboxMessageLocation(
    string ImmutableMessageId,
    string ParentFolderId);

/// <summary>What one run did with one send's messages.</summary>
public sealed record SentCaseCorrespondenceCounts(
    int Moved,
    int AlreadyMoved,
    int Missing,
    int Failed);

public sealed record SentCaseCorrespondenceTidyResult(
    int ExaminedCount,
    int MovedCount,
    int AlreadyMovedCount,
    int MessageMissingCount,
    int FailedCount);

public interface ISentCaseCorrespondenceTidyStore
{
    /// <summary>
    /// Confirmed sends that carried the tick, whose correspondence has not
    /// been tidied and which have had fewer than
    /// <see cref="TidySentCaseCorrespondence.MaximumAttempts"/> failed
    /// attempts, oldest Sent item first.
    /// </summary>
    Task<IReadOnlyList<SentCaseCorrespondenceCandidate>> ListDueAsync(
        int maximumItems,
        CancellationToken cancellationToken);

    /// <summary>
    /// The Case's received e-mails as they stand linked now: Inbox-scope
    /// retained mail in an Approved, activated mailbox, retained at or
    /// before <paramref name="retainedAtOrBeforeUtc"/>. Pegasus's own Sent
    /// items and uploaded files are never among them. With a
    /// Collision Engineers staff forward held in instructions@ comes the
    /// original its reply headers name in the mailbox that forwarded it,
    /// linked to the Case or not, unless it holds another Case.
    /// </summary>
    Task<IReadOnlyList<CaseCorrespondenceMessage>> ListMessagesAsync(
        Guid caseId,
        DateTimeOffset retainedAtOrBeforeUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// The originals of the staff forwards among those e-mails that Pegasus
    /// holds no Inbox copy of in the mailbox that forwarded them: one
    /// for each forward, the first message its reply headers name, in
    /// an Approved, activated mailbox. An original Pegasus retained is
    /// never among them: it is <see cref="ListMessagesAsync"/>'s, which
    /// leaves one that holds another Case.
    /// </summary>
    Task<IReadOnlyList<UnretainedForwardOriginal>> ListUnretainedForwardOriginalsAsync(
        Guid caseId,
        DateTimeOffset retainedAtOrBeforeUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records one run under the operation's version guard. Returns false when
    /// the operation changed since it was listed. A run with a failed message
    /// counts one attempt and stays due until the bound is reached; a run with
    /// none ends the tidy.
    /// </summary>
    Task<bool> RecordAsync(
        Guid operationId,
        long expectedVersion,
        SentCaseCorrespondenceCounts counts,
        string? failureCode,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

/// <summary>
/// After a send that carried the Delete case correspondence tick is confirmed
/// by its Sent item, moves the Case's received e-mails to Deleted Items,
/// recoverably. It never deletes permanently, never touches a
/// message of another Case, and does nothing in a host that cannot reach the
/// mailbox.
/// </summary>
public sealed class TidySentCaseCorrespondence(
    ISentCaseCorrespondenceTidyStore store,
    IRetainedMessageMover mover,
    TimeProvider timeProvider)
{
    public const int MaximumAttempts = 3;
    public const string MailboxNotPermittedFailureCode = TidySentReportInstructions.MailboxNotPermittedFailureCode;
    public const string MoveFailedFailureCode = TidySentReportInstructions.MoveFailedFailureCode;

    // Outlook allows four concurrent requests per mailbox; two leaves the Worker headroom.
    private const int MaximumConcurrentCases = 2;

    private enum MoveOutcome
    {
        Moved,
        AlreadyMoved,
        Missing,
        NotPermitted,
        Failed,

        // Exchange answered a server error: no attempt, nothing recorded.
        Deferred
    }

    public async Task<SentCaseCorrespondenceTidyResult> ExecuteAsync(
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
                "Tidying a sent mail's Case correspondence requires a system-worker actor.");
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
        // A mailbox whose Exchange answered 5xx this run: its messages wait for the next run.
        var unavailable = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        // Two ticked sends on one Case name the same messages, so they run one after
        // another and the later send finds them already moved.
        await Parallel.ForEachAsync(
            candidates.GroupBy(candidate => candidate.CaseId),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaximumConcurrentCases,
                CancellationToken = cancellationToken,
            },
            async (sends, token) =>
            {
                foreach (var candidate in sends)
                {
                    // A flag, not a cancellation, so sends already under way finish and record.
                    if (Volatile.Read(ref throttled) != 0)
                    {
                        return;
                    }

                    (SentCaseCorrespondenceCounts Counts, string? FailureCode)? tidied;
                    try
                    {
                        tidied = await TidyOneSendAsync(
                            candidate, deletedItemsByMailbox, unavailable, token);
                    }
                    catch (ApprovedSentSourceThrottledException)
                    {
                        // The mailbox asked us to wait: the send records no attempt and
                        // no further send is started. What it had moved is found already
                        // moved on the next run.
                        Volatile.Write(ref throttled, 1);
                        return;
                    }

                    if (tidied is not { } result)
                    {
                        // A mailbox answered a server error: the send records no attempt and
                        // the next run finds what it moved already moved.
                        continue;
                    }

                    var (counts, failureCode) = result;
                    Interlocked.Increment(ref examined);
                    await store.RecordAsync(
                        candidate.OperationId,
                        candidate.OperationVersion,
                        counts,
                        failureCode,
                        timeProvider.GetUtcNow(),
                        token);
                    Interlocked.Add(ref moved, counts.Moved);
                    Interlocked.Add(ref alreadyMoved, counts.AlreadyMoved);
                    Interlocked.Add(ref missing, counts.Missing);
                    Interlocked.Add(ref failed, counts.Failed);
                }
            });

        return new(examined, moved, alreadyMoved, missing, failed);
    }

    /// <summary>
    /// The counts to record, or null when a mailbox's Exchange answered a server
    /// error for one of the send's messages: that is no attempt, so nothing is
    /// recorded for the send.
    /// </summary>
    private async Task<(SentCaseCorrespondenceCounts Counts, string? FailureCode)?> TidyOneSendAsync(
        SentCaseCorrespondenceCandidate candidate,
        ConcurrentDictionary<string, Lazy<Task<string>>> deletedItemsByMailbox,
        ConcurrentDictionary<string, byte> unavailable,
        CancellationToken cancellationToken)
    {
        var messages = await store.ListMessagesAsync(
            candidate.CaseId, candidate.PreparedAtUtc, cancellationToken);
        var originals = await store.ListUnretainedForwardOriginalsAsync(
            candidate.CaseId, candidate.PreparedAtUtc, cancellationToken);
        var moved = 0;
        var alreadyMoved = 0;
        var missing = 0;
        var failed = 0;
        var notPermitted = false;
        var deferred = false;
        void Tally(MoveOutcome outcome)
        {
            switch (outcome)
            {
                case MoveOutcome.Moved:
                    moved++;
                    break;
                case MoveOutcome.AlreadyMoved:
                    alreadyMoved++;
                    break;
                case MoveOutcome.Missing:
                    missing++;
                    break;
                case MoveOutcome.NotPermitted:
                    failed++;
                    notPermitted = true;
                    break;
                case MoveOutcome.Deferred:
                    deferred = true;
                    break;
                default:
                    failed++;
                    break;
            }
        }

        // One message at a time: a send's messages share a mailbox more often than not.
        foreach (var message in messages)
        {
            var outcome = await MoveOneAsync(message, deletedItemsByMailbox, unavailable, cancellationToken);
            if (outcome == MoveOutcome.Missing && message.InternetMessageId is { } internetMessageId)
            {
                // The stored identity no longer resolves, as it does not after the
                // answered-instruction tidy moved the message in the same run: find
                // the message by its Message-ID wherever it now is, Deleted Items
                // included. Missing only if it is nowhere.
                foreach (var found in await MoveOriginalAsync(
                    new UnretainedForwardOriginal(
                        message.MailboxIdentity, message.SentFolderIdentity, internetMessageId),
                    deletedItemsByMailbox,
                    unavailable,
                    cancellationToken))
                {
                    Tally(found);
                }

                continue;
            }

            Tally(outcome);
        }

        // Then each forward's original Pegasus never retained, found in the
        // mailbox that forwarded it.
        foreach (var original in originals)
        {
            foreach (var outcome in await MoveOriginalAsync(original, deletedItemsByMailbox, unavailable, cancellationToken))
            {
                Tally(outcome);
            }
        }

        if (deferred)
        {
            return null;
        }

        var failureCode = failed == 0
            ? null
            : notPermitted ? MailboxNotPermittedFailureCode : MoveFailedFailureCode;
        return (new SentCaseCorrespondenceCounts(moved, alreadyMoved, missing, failed), failureCode);
    }

    /// <summary>
    /// Moves every message of a mailbox that carries one Message-ID (a forward's
    /// unretained original, or a retained message whose stored identity no
    /// longer resolves), wherever it is filed, except the mailbox's own Sent
    /// Items copy. One already in Deleted Items counts as already moved; none
    /// found counts as one message no longer in the mailbox.
    /// </summary>
    private async Task<IReadOnlyList<MoveOutcome>> MoveOriginalAsync(
        UnretainedForwardOriginal original,
        ConcurrentDictionary<string, Lazy<Task<string>>> deletedItemsByMailbox,
        ConcurrentDictionary<string, byte> unavailable,
        CancellationToken cancellationToken)
    {
        if (unavailable.ContainsKey(original.MailboxIdentity))
        {
            return [MoveOutcome.Deferred];
        }

        var outcomes = new List<MoveOutcome>();
        try
        {
            var found = await mover.FindMessagesAsync(
                original.MailboxIdentity,
                original.InternetMessageId,
                cancellationToken);
            var received = found
                .Where(message => !string.Equals(message.ParentFolderId, original.SentFolderIdentity, StringComparison.Ordinal))
                .ToArray();
            if (received.Length == 0)
            {
                return [MoveOutcome.Missing];
            }

            var deleted = await DeletedItemsAsync(original.MailboxIdentity, deletedItemsByMailbox, cancellationToken);
            foreach (var message in received)
            {
                if (string.Equals(message.ParentFolderId, deleted, StringComparison.Ordinal))
                {
                    outcomes.Add(MoveOutcome.AlreadyMoved);
                    continue;
                }

                await mover.MoveAsync(
                    new RetainedMessageMove(
                        original.MailboxIdentity,
                        message.ParentFolderId,
                        message.ImmutableMessageId,
                        deleted),
                    cancellationToken);
                outcomes.Add(MoveOutcome.Moved);
            }
        }
        catch (Exception exception) when (TidySentReportInstructions.IsGraphServerFault(exception))
        {
            unavailable.TryAdd(original.MailboxIdentity, 0);
            outcomes.Add(MoveOutcome.Deferred);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            and not ApprovedSentSourceThrottledException)
        {
            outcomes.Add(Refused(exception));
        }

        return outcomes;
    }

    // One lookup per mailbox per run, shared by sends in flight together; a
    // failed lookup is shared too, and each message counts its own failure.
    private Task<string> DeletedItemsAsync(
        string mailboxIdentity,
        ConcurrentDictionary<string, Lazy<Task<string>>> deletedItemsByMailbox,
        CancellationToken cancellationToken) =>
        deletedItemsByMailbox.GetOrAdd(
            mailboxIdentity,
            mailbox => new Lazy<Task<string>>(
                () => mover.ResolveDeletedItemsFolderIdAsync(mailbox, cancellationToken))).Value;

    private static MoveOutcome Refused(Exception exception) =>
        exception is ApprovedMailboxAccessDeniedException or UnauthorizedAccessException
            ? MoveOutcome.NotPermitted
            : MoveOutcome.Failed;

    private async Task<MoveOutcome> MoveOneAsync(
        CaseCorrespondenceMessage message,
        ConcurrentDictionary<string, Lazy<Task<string>>> deletedItemsByMailbox,
        ConcurrentDictionary<string, byte> unavailable,
        CancellationToken cancellationToken)
    {
        if (unavailable.ContainsKey(message.MailboxIdentity))
        {
            return MoveOutcome.Deferred;
        }

        try
        {
            var parent = await mover.GetParentFolderIdAsync(
                message.MailboxIdentity,
                message.ImmutableMessageId,
                cancellationToken);
            if (parent is null)
            {
                return MoveOutcome.Missing;
            }

            var deleted = await DeletedItemsAsync(message.MailboxIdentity, deletedItemsByMailbox, cancellationToken);

            if (string.Equals(parent, deleted, StringComparison.Ordinal))
            {
                return MoveOutcome.AlreadyMoved;
            }

            await mover.MoveAsync(
                new RetainedMessageMove(
                    message.MailboxIdentity,
                    parent,
                    message.ImmutableMessageId,
                    deleted),
                cancellationToken);
            return MoveOutcome.Moved;
        }
        catch (Exception exception) when (TidySentReportInstructions.IsGraphServerFault(exception))
        {
            unavailable.TryAdd(message.MailboxIdentity, 0);
            return MoveOutcome.Deferred;
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            and not ApprovedSentSourceThrottledException)
        {
            return Refused(exception);
        }
    }
}
