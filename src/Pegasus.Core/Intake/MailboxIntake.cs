using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Intake;

public sealed record ApprovedInboxPollLease(
    Guid ApprovedMailboxId,
    string GraphMailboxId,
    string MailboxAddress,
    string InboxFolderIdentity,
    DateTimeOffset ActivatedAtUtc,
    string? Cursor,
    string LeaseToken,
    DateTimeOffset StartBoundaryUtc = default,
    long Generation = 1);

public sealed record ApprovedInboxSourceRejection(
    string FailureCode,
    long? SourceLength,
    string? SourceHash,
    string? RetentionKey,
    string? OriginalSourceHash = null,
    string? EvidenceMarker = null);

public sealed record RetainedMailboxAttachment(
    string FileName,
    string MediaType,
    long ContentLength);

public static class MailboxMessageIdentity
{
    public const int MaximumCanonicalLength = 500;

    /// <summary>
    /// How many In-Reply-To and References identities one retained message
    /// carries. The bound is the mail association query's parameter bound.
    /// </summary>
    public const int MaximumReplyIdentities = 100;

    /// <summary>
    /// One comparison representation for RFC Message-ID across Core and storage.
    /// Message-ID transport values are retained verbatim as evidence; this key is
    /// trimmed, Unicode-normalized and case-folded only for mailbox-scoped identity.
    /// </summary>
    public static string CanonicalizeInternetMessageIdentity(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var canonical = value.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        if (canonical.Length > MaximumCanonicalLength)
        {
            throw new ArgumentException(
                $"The canonical Internet Message-ID exceeds {MaximumCanonicalLength} characters.",
                nameof(value));
        }

        return canonical;
    }
}

/// <summary>
/// Everything the mail workspace shows about one message, as the source read it.
/// </summary>
/// <remarks>
/// Carried on the polled message rather than re-derived later because the MIME is
/// in hand exactly once, at poll time. <c>BodyPlainText</c> is retained with the
/// rest: the alternative is re-reading the artifact on every view, which on a
/// workstation with no Worker running means the viewer is blank.
/// <c>HasHtmlBody</c> is whether the original has an HTML part, so it can be
/// shown as it was sent; null where the MIME could not be read.
/// </remarks>
public sealed record RetainedMailboxMessageMetadata(
    string FolderIdentity,
    string? ConversationIdentity,
    string? InternetMessageIdentity,
    IReadOnlyList<string> InReplyToIdentities,
    string? SenderAddress,
    string? SenderDisplayName,
    IReadOnlyList<string> ToAddresses,
    IReadOnlyList<string> CcAddresses,
    IReadOnlyList<string> ReplyToAddresses,
    string? Subject,
    string? BodyPlainText,
    IReadOnlyList<RetainedMailboxAttachment> Attachments,
    bool IsRead,
    bool? HasHtmlBody = null);

public sealed record ApprovedInboxMessage(
    string ImmutableMessageId,
    string FileName,
    ReadOnlyMemory<byte> MimeContent,
    DateTimeOffset ReceivedAtUtc,
    string NextCursor)
{
    public ApprovedInboxSourceRejection? SourceRejection { get; init; }

    /// <summary>
    /// What the workspace will display, where the source could read it. An init
    /// property rather than a constructor parameter, following
    /// <see cref="SourceRejection"/>: a source that supplies none still polls, and
    /// the messages it brought in are then absent from the viewer rather than the
    /// poll refusing them.
    /// </summary>
    public RetainedMailboxMessageMetadata? RetainedMetadata { get; init; }
}

/// <summary>
/// One retained message row. Written once, on the tick that first accepted the
/// message, and never updated: the fact recorded is what arrived, not what the
/// mailbox looks like now.
/// </summary>
public sealed record RetainedMailboxMessage(
    Guid? MailboxId,
    string MailboxAddress,
    string ImmutableMessageId,
    string ExternalReceiptToken,
    DateTimeOffset ReceivedAtUtc,
    long SourceLength,
    string SourceSha256,
    RetainedMailboxMessageMetadata Metadata,
    DateTimeOffset RetainedAtUtc,
    MailFolderScope Folder = MailFolderScope.Inbox);

public interface IRetainedMailboxMessageStore
{
    /// <summary>
    /// Inserts the row if the mailbox has never retained this message identity.
    /// A redelivery is a no-op, never an update.
    /// </summary>
    Task RetainAsync(
        RetainedMailboxMessage message,
        CancellationToken cancellationToken);

    /// <summary>
    /// Whether the mailbox has retained this provider item: a message with this
    /// canonical Internet message id (<see cref="MailboxMessageIdentity"/>) retained
    /// under this immutable message id. A different item that reuses the Internet
    /// message id is not this one. A point read on the mailbox's unique identity
    /// index.
    /// </summary>
    Task<bool> HasRetainedMessageAsync(
        Guid mailboxId,
        string immutableMessageId,
        string canonicalInternetMessageIdentity,
        CancellationToken cancellationToken);
}

/// <summary>Writes the one log line of an own-reply copy the Inbox poll dropped.</summary>
public interface IOwnReplyDropLog
{
    void Dropped(Guid approvedMailboxId, string immutableMessageId);
}

public sealed record ApprovedInboxPage(
    IReadOnlyList<ApprovedInboxMessage> Messages,
    string NextCursor);

public sealed record ApprovedInboxPoisonMessage(
    string OccurrenceKey,
    string ImmutableMessageId,
    string FileName,
    long? SourceLength,
    string? SourceHash,
    string? OriginalSourceHash,
    string? EvidenceMarker,
    string? StorageKey,
    DateTimeOffset ReceivedAtUtc,
    string FailureCode);

/// <summary>
/// The mail provider refused this mailbox outright. Approving an address in Pegasus
/// grants nothing at the tenant: the application still needs the tenant's own
/// application access policy to admit it. Distinguished from a generic transport
/// failure so the administration surface can say which of the two happened.
/// </summary>
public sealed class ApprovedMailboxAccessDeniedException(
    string message,
    Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Whether the mailbox has already retained this item: the same immutable message
/// id with the same Internet message id, as Graph reports them. A source that reads
/// a delta asks this for each item before it downloads the item, and leaves out an
/// item the mailbox already holds. Another item that reuses a retained Internet
/// message id is not held: it is downloaded, and intake judges it.
/// </summary>
public delegate Task<bool> RetainedMessageCheck(
    string immutableMessageId,
    string internetMessageIdentity,
    CancellationToken cancellationToken);

public interface IApprovedInboxSource
{
    Task<ApprovedInboxPage> ReadAsync(
        ApprovedInboxPollLease lease,
        int maximumMessages,
        CancellationToken cancellationToken);

    /// <summary>
    /// The same read, except that an item the mailbox has already retained
    /// (<paramref name="alreadyRetained"/>) is neither downloaded nor returned. Its
    /// place in the page still counts, so the page's cursors move past it. An item
    /// with no Internet message id is read as usual.
    ///
    /// Default: the read without the check. A source with no Internet message id
    /// before it reads a message has nothing to ask.
    /// </summary>
    Task<ApprovedInboxPage> ReadAsync(
        ApprovedInboxPollLease lease,
        int maximumMessages,
        RetainedMessageCheck alreadyRetained,
        CancellationToken cancellationToken) =>
        ReadAsync(lease, maximumMessages, cancellationToken);

    Task<ApprovedInboxMessage?> ReadNotifiedAsync(
        ApprovedInboxPollLease lease,
        string immutableMessageId,
        CancellationToken cancellationToken) => Task.FromResult<ApprovedInboxMessage?>(null);
}

/// <summary>Why a poll claims a mailbox's lease.</summary>
public enum ApprovedInboxClaimKind
{
    /// <summary>The fallback poll of the whole estate.</summary>
    Sweep,

    /// <summary>A wake that reads the mailbox's delta: a lifecycle event or a recorded wake.</summary>
    MailboxWake,

    /// <summary>A creation notification that reads its one message.</summary>
    MessageWake
}

public interface IApprovedInboxPollStore
{
    /// <summary>
    /// The mailbox's lease, or null when the mailbox is no longer offered, not yet
    /// due or leased to another poll. A wake that finds it not yet due or leased is
    /// recorded, so the recovery timer polls the mailbox on its next minute
    /// (operator ruling of 15 October 2026); a blocked sweep records nothing. A
    /// granted <see cref="ApprovedInboxClaimKind.Sweep"/> or
    /// <see cref="ApprovedInboxClaimKind.MailboxWake"/> reads the delta, so it clears
    /// the recorded wake; a <see cref="ApprovedInboxClaimKind.MessageWake"/> leaves it.
    /// </summary>
    Task<ApprovedInboxPollLease?> ClaimAsync(
        ApprovedIntakeMailbox mailbox,
        ApprovedInboxClaimKind kind,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    /// <summary>The mailboxes with a recorded wake, oldest first. A read: it claims nothing.</summary>
    Task<IReadOnlyList<Guid>> ListPendingWakeAsync(CancellationToken cancellationToken);

    Task AdvanceAsync(
        Guid approvedMailboxId,
        string leaseToken,
        string nextCursor,
        DateTimeOffset advancedAtUtc,
        CancellationToken cancellationToken);

    Task QuarantineAsync(
        Guid approvedMailboxId,
        string leaseToken,
        ApprovedInboxPoisonMessage message,
        string nextCursor,
        DateTimeOffset quarantinedAtUtc,
        CancellationToken cancellationToken);

    Task CompleteAsync(
        Guid approvedMailboxId,
        string leaseToken,
        string nextCursor,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken);

    Task ReleaseAsync(
        Guid approvedMailboxId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        string failureCode,
        CancellationToken cancellationToken);

    Task CompleteNotificationAsync(
        Guid approvedMailboxId,
        string leaseToken,
        CancellationToken cancellationToken);
}

/// <param name="maximumContentLength">
/// The size of one received message this mailbox accepts, envelope and
/// attachments together. It is a parameter only so that a test can exercise
/// both sides of the boundary; nothing configures it.
/// </param>
public sealed class PollApprovedInbox(
    IApprovedIntakeMailboxes approvedIntakeMailboxes,
    IApprovedMailboxPolicy approvedMailboxPolicy,
    IApprovedInboxPollStore pollStore,
    IApprovedInboxSource inboxSource,
    IIntakeArtifactStore artifactStore,
    IIntakeQuarantineArtifactStore quarantineArtifactStore,
    ReceiveIntake receiveIntake,
    IRetainedMailboxMessageStore retainedMessageStore,
    IOwnReplyDropLog ownReplyDropLog,
    TimeProvider timeProvider,
    long maximumContentLength = IntakeEnvelopeLimits.MaximumMailboxContentLength)
{
    private const int MaximumFileNameLength = 260;
    private const int MaximumExternalReceiptTokenLength = 200;
    private const int MaximumActorLength = 200;
    private const int MaximumMailboxIdentityLength = 100;
    private const int MaximumFolderIdentityLength = 200;
    private const int MaximumRetainedFolderIdentityLength = 500;
    private const int MaximumMessageIdentityLength = 500;
    private const int MaximumAddressLength = 320;
    private const int MaximumSubjectLength = 1000;
    private const int MaximumMediaTypeLength = 200;
    private const int MaximumRecipientCount = 50;
    private const string SystemWorkerActorPrefix = "system-worker:";
    private static readonly TimeSpan PollLeaseDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How many approved mailboxes are polled at once, by the Inbox poll here and
    /// by the Sent poll alike. Each is still polled under its own lease and cursor.
    /// </summary>
    internal const int MaximumConcurrentMailboxPolls = 3;

    /// <summary>
    /// How long a poll its caller cancelled has to record its failure and free
    /// its lease, for the Inbox poll here and the Sent poll alike. The caller's
    /// token is cancelled by then, so that release runs under this one.
    /// </summary>
    internal static readonly TimeSpan CutOffReleaseBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Polls every mailbox the approved estate currently offers for inbound intake,
    /// each under its own lease and cursor, up to three at once.
    /// <paramref name="maximumMessages"/> bounds one mailbox, not the tick, so a
    /// busy mailbox cannot starve the others.
    /// </summary>
    public async Task<int> ExecuteAsync(
        int maximumMessages,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        var actorCode = ValidateRequest(maximumMessages, actor);

        var mailboxes = await approvedIntakeMailboxes.ListPollableAsync(cancellationToken);
        ArgumentNullException.ThrowIfNull(mailboxes);

        // Fail closed on the whole estate before claiming anything: a malformed
        // identity is an administration defect, not a per-message poison.
        foreach (var mailbox in mailboxes)
        {
            ValidateMailbox(mailbox);
        }

        return await PollEachAsync(
            mailboxes,
            ApprovedInboxClaimKind.Sweep,
            maximumMessages,
            actorCode,
            cancellationToken);
    }

    /// <summary>
    /// Polls, as a mailbox wake, each mailbox whose wake found it leased or not yet
    /// due, so that wake is answered before the next fallback poll (operator ruling
    /// of 15 October 2026). When no wake is recorded this is one read, and the estate
    /// is not listed. A recorded mailbox the estate no longer offers is skipped.
    /// </summary>
    public async Task<int> ExecutePendingWakesAsync(
        int maximumMessages,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        var actorCode = ValidateRequest(maximumMessages, actor);
        var pending = await pollStore.ListPendingWakeAsync(cancellationToken);
        ArgumentNullException.ThrowIfNull(pending);
        if (pending.Count == 0)
        {
            return 0;
        }

        var offered = await approvedIntakeMailboxes.ListPollableAsync(cancellationToken);
        ArgumentNullException.ThrowIfNull(offered);
        var mailboxes = pending
            .Select(approvedMailboxId => offered.FirstOrDefault(
                mailbox => mailbox.ApprovedMailboxId == approvedMailboxId))
            .OfType<ApprovedIntakeMailbox>()
            .ToArray();
        foreach (var mailbox in mailboxes)
        {
            ValidateMailbox(mailbox);
        }

        return await PollEachAsync(
            mailboxes,
            ApprovedInboxClaimKind.MailboxWake,
            maximumMessages,
            actorCode,
            cancellationToken);
    }

    private async Task<int> PollEachAsync(
        IReadOnlyList<ApprovedIntakeMailbox> mailboxes,
        ApprovedInboxClaimKind kind,
        int maximumMessages,
        string actorCode,
        CancellationToken cancellationToken)
    {
        var handledMessages = 0;
        // Each mailbox writes only its own failure slot, so no list is shared
        // between the polls, and the failures are read back in estate order, not
        // in the order the polls happened to finish.
        var failureSlots = mailboxes.Select(_ => new List<Exception>()).ToArray();
        await Parallel.ForEachAsync(
            Enumerable.Range(0, mailboxes.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaximumConcurrentMailboxPolls,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var handled = await PollMailboxAsync(
                    mailboxes[index],
                    kind,
                    maximumMessages,
                    actorCode,
                    failureSlots[index],
                    token);
                Interlocked.Add(ref handledMessages, handled);
            });

        var failures = failureSlots.SelectMany(slot => slot).ToList();

        // One failure keeps its exact type and stack so existing callers and tests
        // that assert on a specific intake exception still see it unchanged.
        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        if (failures.Count > 1)
        {
            throw new AggregateException(
                "One or more approved mailboxes failed during the bounded inbox poll.",
                failures);
        }

        return handledMessages;
    }

    public async Task<int> ExecuteMailboxAsync(
        Guid approvedMailboxId,
        int maximumMessages,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        if (approvedMailboxId == Guid.Empty)
        {
            throw new ArgumentException("The approved mailbox identity is required.", nameof(approvedMailboxId));
        }

        var actorCode = ValidateRequest(maximumMessages, actor);
        var mailbox = await approvedIntakeMailboxes.GetPollableAsync(
            approvedMailboxId,
            cancellationToken);
        if (mailbox is null)
        {
            return 0;
        }

        ValidateMailbox(mailbox);
        var failures = new List<Exception>();
        var handled = await PollMailboxAsync(
            mailbox,
            ApprovedInboxClaimKind.MailboxWake,
            maximumMessages,
            actorCode,
            failures,
            cancellationToken);
        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        return handled;
    }

    public async Task<int> ExecuteNotificationAsync(
        Guid approvedMailboxId,
        long generation,
        string immutableMessageId,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(immutableMessageId);
        var actorCode = ValidateRequest(1, actor);
        var mailbox = await approvedIntakeMailboxes.GetPollableAsync(approvedMailboxId, cancellationToken);
        if (mailbox is null || mailbox.Generation != generation)
        {
            return 0;
        }

        var lease = await pollStore.ClaimAsync(
            mailbox,
            ApprovedInboxClaimKind.MessageWake,
            timeProvider.GetUtcNow(),
            PollLeaseDuration,
            cancellationToken);
        if (lease is null)
        {
            return 0;
        }

        try
        {
            var message = await inboxSource.ReadNotifiedAsync(lease, immutableMessageId, cancellationToken);
            var notificationHandled = false;
            if (message is not null
                && message.ReceivedAtUtc >= EffectiveStartBoundary(lease)
                && !await IsOwnReplyCopyAsync(lease, message, cancellationToken))
            {
                try
                {
                    var prepared = PrepareMessage(lease, actorCode, message, maximumContentLength);
                    await receiveIntake.ExecuteAsync(
                        prepared.Source,
                        CreateOperationKey(prepared.ExternalReceiptToken),
                        cancellationToken);
                    if (prepared.RetainedMessage is { } retained)
                    {
                        await retainedMessageStore.RetainAsync(
                            retained with { RetainedAtUtc = timeProvider.GetUtcNow() },
                            cancellationToken);
                    }
                }
                catch (IntakeSourceIdentityConflictException exception)
                {
                    // As the sweep does, and for the same reason as a malformed message
                    // below: a retry meets the same conflict and ends in the poison queue.
                    await QuarantineSourceIdentityConflictAsync(
                        lease,
                        message,
                        exception,
                        message.ImmutableMessageId,
                        lease.Cursor ?? message.NextCursor,
                        cancellationToken);
                }
                catch (MalformedApprovedInboxMessageException exception)
                {
                    // The scheduled sweep quarantines the same rejection (oversize or
                    // malformed) through this exact store call rather than dead-lettering
                    // the queue message; a notification wake must reach the same outcome,
                    // not release-and-rethrow into a retry that can only fail the same way
                    // again. Its occurrence key is seeded from the message's own immutable
                    // identity rather than a scan cursor: a wake has no page position of
                    // its own, and the mailbox's cursor can sit still across several wakes,
                    // where the sweep's cursor-based key relies on strictly advancing
                    // per message. And unlike the sweep, a wake never advances the
                    // mailbox's own delta cursor — only timer/lifecycle recovery does
                    // that — so the quarantine record's cursor is the lease's own current
                    // one, unchanged; a mailbox with no cursor yet (never swept) has
                    // nothing behind it to lose, so it seeds the same starting point the
                    // first real sweep would compute for itself.
                    await QuarantineMalformedMessageAsync(
                        lease,
                        message,
                        exception.FailureCode,
                        message.ImmutableMessageId,
                        lease.Cursor ?? message.NextCursor,
                        cancellationToken);
                }

                notificationHandled = true;
            }

            // A notification names one message, not a completed mailbox scan.
            // Timer/lifecycle recovery alone advances the delta cursor.
            await pollStore.CompleteNotificationAsync(
                lease.ApprovedMailboxId,
                lease.LeaseToken,
                cancellationToken);
            return notificationHandled ? 1 : 0;
        }
        catch
        {
            await pollStore.ReleaseAsync(
                lease.ApprovedMailboxId,
                lease.LeaseToken,
                timeProvider.GetUtcNow().Add(FailureRetryDelay),
                "notification_fetch_failure",
                cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// A message the mailbox has retained was accepted first, because the poll
    /// retains after the shared intake call. Only the same provider item counts: an
    /// item that reuses a retained Internet message id is read, so intake replays it
    /// or quarantines it as a source identity conflict. An Internet message id that
    /// cannot be canonicalised cannot have been retained, so that item is read and
    /// rejected as it always was.
    /// </summary>
    private async Task<bool> IsRetainedAsync(
        ApprovedInboxPollLease lease,
        string immutableMessageId,
        string internetMessageIdentity,
        CancellationToken cancellationToken)
    {
        string canonical;
        try
        {
            canonical = MailboxMessageIdentity.CanonicalizeInternetMessageIdentity(internetMessageIdentity);
        }
        catch (ArgumentException)
        {
            return false;
        }

        return await retainedMessageStore.HasRetainedMessageAsync(
            lease.ApprovedMailboxId,
            immutableMessageId,
            canonical,
            cancellationToken);
    }

    private static string ValidateRequest(int maximumMessages, ActionActor actor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumMessages);
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.Kind != ActorKind.SystemWorker)
        {
            throw new UnauthorizedAccessException("Approved inbox polling requires a system-worker actor.");
        }

        var actorCode = $"{SystemWorkerActorPrefix}{actor.SubjectId}";
        if (actorCode.Length > MaximumActorLength)
        {
            throw new ArgumentException(
                $"The system-worker identity must be {MaximumActorLength - SystemWorkerActorPrefix.Length} characters or fewer.",
                nameof(actor));
        }

        return actorCode;
    }

    private async Task<int> PollMailboxAsync(
        ApprovedIntakeMailbox mailbox,
        ApprovedInboxClaimKind kind,
        int maximumMessages,
        string actorCode,
        List<Exception> failures,
        CancellationToken cancellationToken)
    {
        // The whole body sits inside the boundary, claim included. A claim, a lease
        // validation or an approval re-check that threw from outside it escaped this
        // method, escaped the loop over the estate, and bypassed the aggregation
        // below — so one mailbox's failure skipped every mailbox after it and threw
        // away every failure already collected before it.
        ApprovedInboxPollLease? lease = null;
        try
        {
            lease = await pollStore.ClaimAsync(
                mailbox,
                kind,
                timeProvider.GetUtcNow(),
                PollLeaseDuration,
                cancellationToken);
            if (lease is null)
            {
                return 0;
            }

            ValidateLease(lease);

            // Re-check after claiming, exactly as the Sent side does: the estate may have
            // disabled this mailbox between listing and claiming.
            if (!await approvedMailboxPolicy.IsApprovedAsync(
                    lease.MailboxAddress,
                    ApprovedMailboxRouteScope.Incoming,
                    cancellationToken))
            {
                await pollStore.ReleaseAsync(
                    lease.ApprovedMailboxId,
                    lease.LeaseToken,
                    timeProvider.GetUtcNow().Add(FailureRetryDelay),
                    "mailbox_not_approved",
                    cancellationToken);
                return 0;
            }

            return await PollOneAsync(lease, maximumMessages, actorCode, cancellationToken);
        }
        catch (Exception exception) when (
            exception is OperationCanceledException
            || IntakeExceptionPolicy.IsRecoverable(exception))
        {
            // A poll that was cut off is a failed poll, visible on its mailbox.
            // When the caller cancelled, which is the Worker's
            // budget or the Worker stopping, no release can run under its token,
            // so that release has its own short budget.
            var callerCancelled = cancellationToken.IsCancellationRequested;

            // Only a lease that was actually claimed can be released, and a release
            // that fails must not replace the failure that caused it: the lease
            // lapses on its own, and the original exception is what the estate needs
            // to be told about.
            if (lease is not null)
            {
                using var releaseBudget = callerCancelled
                    ? new CancellationTokenSource(CutOffReleaseBudget)
                    : null;
                try
                {
                    await pollStore.ReleaseAsync(
                        lease.ApprovedMailboxId,
                        lease.LeaseToken,
                        timeProvider.GetUtcNow().Add(FailureRetryDelay),
                        FailureCode(exception),
                        releaseBudget?.Token ?? cancellationToken);
                }
                catch (Exception releaseFailure) when (
                    releaseFailure is OperationCanceledException
                    || IntakeExceptionPolicy.IsRecoverable(releaseFailure))
                {
                    // Swallowed deliberately; the lease lapses and the original
                    // failure below is the one that matters.
                }
            }

            // The caller's own cancellation still stops the poll. A time-out
            // nobody asked for is this mailbox's failure like any other.
            if (callerCancelled && exception is OperationCanceledException)
            {
                throw;
            }

            failures.Add(exception);
            return 0;
        }
    }

    private async Task<int> PollOneAsync(
        ApprovedInboxPollLease lease,
        int maximumMessages,
        string actorCode,
        CancellationToken cancellationToken)
    {
        // The webhook wake downloads a message and retains it without moving the
        // cursor, so the delta meets that same message again. The mailbox has
        // already retained it, so the sweep neither downloads nor passes it on.
        var page = await inboxSource.ReadAsync(
            lease,
            maximumMessages,
            (immutableMessageId, internetMessageIdentity, token) =>
                IsRetainedAsync(lease, immutableMessageId, internetMessageIdentity, token),
            cancellationToken);
        ValidatePage(page, maximumMessages);

        var handledMessages = 0;
        foreach (var message in page.Messages)
        {
            var beforeStart = message.ReceivedAtUtc < EffectiveStartBoundary(lease);
            if (beforeStart || await IsOwnReplyCopyAsync(lease, message, cancellationToken))
            {
                await pollStore.AdvanceAsync(
                    lease.ApprovedMailboxId,
                    lease.LeaseToken,
                    message.NextCursor,
                    timeProvider.GetUtcNow(),
                    cancellationToken);
                if (!beforeStart)
                {
                    // The wake leaves the same copy for this sweep to meet, so
                    // the drop is logged here alone, once the cursor is past it.
                    ownReplyDropLog.Dropped(lease.ApprovedMailboxId, message.ImmutableMessageId);
                }

                handledMessages++;
                continue;
            }

            PreparedMessage prepared;
            try
            {
                prepared = PrepareMessage(lease, actorCode, message, maximumContentLength);
            }
            catch (MalformedApprovedInboxMessageException exception)
            {
                // Position-based on both counts: within one deterministic
                // page scan, a lease-loss replay meets the same message at
                // the same cursor.
                await QuarantineMalformedMessageAsync(
                    lease,
                    message,
                    exception.FailureCode,
                    message.NextCursor,
                    message.NextCursor,
                    cancellationToken);
                handledMessages++;
                continue;
            }

            try
            {
                await receiveIntake.ExecuteAsync(
                    prepared.Source,
                    CreateOperationKey(prepared.ExternalReceiptToken),
                    cancellationToken);
            }
            catch (IntakeSourceIdentityConflictException exception)
            {
                await QuarantineSourceIdentityConflictAsync(
                    lease,
                    message,
                    exception,
                    message.NextCursor,
                    message.NextCursor,
                    cancellationToken);
                handledMessages++;
                continue;
            }

            // Between acceptance and the cursor advance, deliberately. After, so a
            // source-identity conflict is quarantined and never appears in the
            // workspace as something that arrived cleanly; before, so a failed
            // retain leaves the cursor where it was and the outer catch releases
            // the lease — the next tick redelivers the message and the store's
            // insert-if-absent makes that harmless.
            if (prepared.RetainedMessage is { } retained)
            {
                await retainedMessageStore.RetainAsync(
                    retained with { RetainedAtUtc = timeProvider.GetUtcNow() },
                    cancellationToken);
            }

            await pollStore.AdvanceAsync(
                lease.ApprovedMailboxId,
                lease.LeaseToken,
                message.NextCursor,
                timeProvider.GetUtcNow(),
                cancellationToken);
            handledMessages++;
        }

        await pollStore.CompleteAsync(
            lease.ApprovedMailboxId,
            lease.LeaseToken,
            page.NextCursor,
            timeProvider.GetUtcNow(),
            cancellationToken);
        return handledMessages;
    }

    /// <param name="occurrenceKeySeed">
    /// What makes this occurrence's identity unique within the mailbox. The
    /// sweep passes <paramref name="message"/>'s own page-scan cursor: within
    /// one deterministic scan, a rescan from the same starting point meets the
    /// same message at the same position, so a lease-loss replay recomputes
    /// the identical key and <see cref="IApprovedInboxPollStore.QuarantineAsync"/>
    /// recognises it. A notification wake is not a scan position — its own
    /// message has no cursor of its own and, while the mailbox's cursor sits
    /// still between real sweeps, two different rejected notifications could
    /// otherwise collide on the one still cursor — so it seeds the key from
    /// the message's own immutable identity instead.
    /// </param>
    /// <param name="nextCursor">
    /// What the poison row's <c>CursorAfterMessage</c> records and, deliberately,
    /// the only thing that ever advances the mailbox's own delta cursor: the
    /// sweep's page position, or — for a notification wake, which must never
    /// move that cursor — the lease's own current cursor unchanged.
    /// </param>
    private async Task QuarantineMalformedMessageAsync(
        ApprovedInboxPollLease lease,
        ApprovedInboxMessage message,
        string failureCode,
        string occurrenceKeySeed,
        string nextCursor,
        CancellationToken cancellationToken)
    {
        long? sourceLength;
        string? sourceHash;
        string? originalSourceHash;
        string? evidenceMarker;
        string? storageKey;
        if (message.SourceRejection is { } rejection)
        {
            ValidateSourceRejection(message, rejection, maximumContentLength);
            sourceLength = rejection.SourceLength;
            sourceHash = rejection.SourceHash;
            originalSourceHash = rejection.OriginalSourceHash;
            evidenceMarker = rejection.EvidenceMarker;
            storageKey = rejection.RetentionKey;
            if (storageKey is not null)
            {
                await VerifyRetainedArtifactAsync(
                    new(
                        storageKey,
                        sourceHash!,
                        sourceLength!.Value),
                    cancellationToken);
            }
        }
        else
        {
            sourceLength = message.MimeContent.Length;
            sourceHash = Convert.ToHexString(SHA256.HashData(message.MimeContent.Span));
            originalSourceHash = null;
            evidenceMarker = null;
            try
            {
                storageKey = await artifactStore.StoreAsync(
                    sourceHash,
                    message.MimeContent,
                    cancellationToken);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                throw new IntakeArtifactRetentionException(exception);
            }
            await VerifyRetainedArtifactAsync(
                new(storageKey, sourceHash, message.MimeContent.Length),
                cancellationToken);
        }

        await pollStore.QuarantineAsync(
            lease.ApprovedMailboxId,
            lease.LeaseToken,
            new(
                CreateOccurrenceKey(occurrenceKeySeed),
                message.ImmutableMessageId ?? string.Empty,
                message.FileName ?? string.Empty,
                sourceLength,
                sourceHash,
                originalSourceHash,
                evidenceMarker,
                storageKey,
                message.ReceivedAtUtc,
                failureCode),
            nextCursor,
            timeProvider.GetUtcNow(),
            cancellationToken);
    }

    /// <param name="occurrenceKeySeed">
    /// As for <see cref="QuarantineMalformedMessageAsync"/>: the sweep's page
    /// cursor, or the message's own identity for a notification wake.
    /// </param>
    /// <param name="nextCursor">
    /// The cursor the poison row records: the sweep's page position, or the
    /// lease's own unchanged cursor for a wake, which never moves it.
    /// </param>
    private async Task QuarantineSourceIdentityConflictAsync(
        ApprovedInboxPollLease lease,
        ApprovedInboxMessage message,
        IntakeSourceIdentityConflictException conflict,
        string occurrenceKeySeed,
        string nextCursor,
        CancellationToken cancellationToken)
    {
        var sourceHash = Convert.ToHexString(SHA256.HashData(message.MimeContent.Span));
        if (!IsHash(conflict.ExistingSourceHash)
            || !IsHash(conflict.PresentedSourceHash)
            || !string.Equals(
                conflict.PresentedSourceHash,
                sourceHash,
                StringComparison.Ordinal))
        {
            throw new IntakeArtifactIntegrityException();
        }

        string storageKey;
        try
        {
            storageKey = await artifactStore.StoreAsync(
                sourceHash,
                message.MimeContent,
                cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            throw new IntakeArtifactRetentionException(exception);
        }

        await VerifyRetainedArtifactAsync(
            new(storageKey, sourceHash, message.MimeContent.Length),
            cancellationToken);
        await pollStore.QuarantineAsync(
            lease.ApprovedMailboxId,
            lease.LeaseToken,
            new(
                CreateOccurrenceKey(occurrenceKeySeed),
                message.ImmutableMessageId,
                message.FileName,
                message.MimeContent.Length,
                sourceHash,
                conflict.ExistingSourceHash,
                "identity_conflict",
                storageKey,
                message.ReceivedAtUtc,
                "source_identity_conflict"),
            nextCursor,
            timeProvider.GetUtcNow(),
            cancellationToken);
    }

    private static void ValidateMailbox(ApprovedIntakeMailbox mailbox)
    {
        ArgumentNullException.ThrowIfNull(mailbox);
        RequireExactIdentity(
            mailbox.GraphMailboxId,
            MaximumMailboxIdentityLength,
            "approved mailbox identity");
        ArgumentException.ThrowIfNullOrWhiteSpace(mailbox.Address);
        RequireExactIdentity(
            mailbox.InboxFolderIdentity,
            MaximumFolderIdentityLength,
            "approved Inbox folder identity");
    }

    private static void RequireExactIdentity(string value, int maximumLength, string description)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > maximumLength
            || value.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
        {
            throw new ArgumentException(
                $"The {description} is not an exact identity of {maximumLength} characters or fewer.");
        }
    }

    private static void ValidateLease(ApprovedInboxPollLease lease)
    {
        if (lease.ApprovedMailboxId == Guid.Empty)
        {
            throw new ArgumentException("The approved mailbox identity is required.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(lease.GraphMailboxId);
        ArgumentException.ThrowIfNullOrWhiteSpace(lease.MailboxAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(lease.InboxFolderIdentity);
        if (lease.ActivatedAtUtc == default)
        {
            throw new ArgumentException("The approved mailbox activation time is required.");
        }
        if (lease.Generation <= 0)
        {
            throw new ArgumentException("The approved mailbox generation boundary is required.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(lease.LeaseToken);
    }

    private static DateTimeOffset EffectiveStartBoundary(ApprovedInboxPollLease lease) =>
        lease.StartBoundaryUtc == default ? lease.ActivatedAtUtc : lease.StartBoundaryUtc;

    private static void ValidatePage(ApprovedInboxPage page, int maximumMessages)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(page.Messages);
        if (page.Messages.Count > maximumMessages)
        {
            throw new InvalidDataException("The approved inbox source returned more messages than requested.");
        }

        if (string.IsNullOrWhiteSpace(page.NextCursor))
        {
            throw new InvalidDataException("The approved inbox source returned an invalid cursor.");
        }

        var cursors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in page.Messages)
        {
            if (message is null)
            {
                throw new InvalidDataException("The approved inbox source returned a missing message.");
            }

            if (string.IsNullOrWhiteSpace(message.NextCursor)
                || !cursors.Add(message.NextCursor))
            {
                throw new InvalidDataException(
                    "The approved inbox source did not return a unique cursor after each message.");
            }
        }

        if (page.Messages.Count > 0
            && !string.Equals(
                page.Messages[^1].NextCursor,
                page.NextCursor,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The approved inbox page cursor does not identify the state after its final message.");
        }
    }

    /// <summary>
    /// The Inbox copy of the mailbox's own reply: a message whose sender is the
    /// receiving approved mailbox itself, as when staff put desk@ in To or Cc
    /// of desk@'s answer. It is not handed to intake; the Sent copy is the
    /// record, so only where the mailbox is also Outgoing, which is what reads
    /// its Sent Items. The rule keys on the
    /// receiving mailbox alone, so a staff forward from one approved mailbox
    /// into another is unaffected.
    /// </summary>
    private async Task<bool> IsOwnReplyCopyAsync(
        ApprovedInboxPollLease lease,
        ApprovedInboxMessage message,
        CancellationToken cancellationToken) =>
        message.RetainedMetadata?.SenderAddress is { } sender
        && string.Equals(sender.Trim(), lease.MailboxAddress.Trim(), StringComparison.OrdinalIgnoreCase)
        && await approvedMailboxPolicy.IsApprovedAsync(
            lease.MailboxAddress,
            ApprovedMailboxRouteScope.Outgoing,
            cancellationToken);

    private static PreparedMessage PrepareMessage(
        ApprovedInboxPollLease lease,
        string actorCode,
        ApprovedInboxMessage message,
        long maximumContentLength)
    {
        var mailboxId = lease.ApprovedMailboxId.ToString("D");
        if (string.IsNullOrWhiteSpace(message.ImmutableMessageId))
        {
            throw new MalformedApprovedInboxMessageException(
                "missing_message_identity",
                "The approved inbox message identity is missing.");
        }

        if (string.IsNullOrWhiteSpace(message.FileName))
        {
            throw new MalformedApprovedInboxMessageException(
                "missing_message_file_name",
                "The approved inbox message file name is missing.");
        }

        string safeFileName;
        try
        {
            safeFileName = Path.GetFileName(message.FileName);
        }
        catch (ArgumentException exception)
        {
            throw new MalformedApprovedInboxMessageException(
                "invalid_message_file_name",
                "The approved inbox message file name is invalid.",
                exception);
        }

        if (string.IsNullOrWhiteSpace(safeFileName))
        {
            throw new MalformedApprovedInboxMessageException(
                "invalid_message_file_name",
                "The approved inbox message file name is invalid.");
        }

        if (safeFileName.Length > MaximumFileNameLength)
        {
            throw new MalformedApprovedInboxMessageException(
                "message_file_name_too_long",
                $"The approved inbox message file name exceeds {MaximumFileNameLength} characters.");
        }

        if (message.SourceRejection is { } rejection)
        {
            ValidateSourceRejection(message, rejection, maximumContentLength);
            throw new MalformedApprovedInboxMessageException(
                rejection.FailureCode,
                "The approved inbox source rejected the message before materializing its content.");
        }

        if (message.MimeContent.IsEmpty)
        {
            throw new MalformedApprovedInboxMessageException(
                "empty_message",
                "The approved inbox message is empty.");
        }

        if (message.MimeContent.Length > maximumContentLength)
        {
            throw new MalformedApprovedInboxMessageException(
                "message_too_large",
                "The approved inbox message exceeds the mailbox intake limit.");
        }

        if (message.RetainedMetadata is { } retainedMetadata)
        {
            ValidateRetainedMetadata(retainedMetadata);
        }

        // Retained mail uses the mailbox-scoped RFC identity for both intake and
        // workspace idempotency. Graph's immutable item id remains an independent
        // provider coordinate, so a provider-id change cannot create a second
        // business occurrence for the same message.
        var sourceMessageIdentity = message.RetainedMetadata?.InternetMessageIdentity is { } rfcIdentity
            ? $"rfc:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                MailboxMessageIdentity.CanonicalizeInternetMessageIdentity(rfcIdentity))))}"
            : message.ImmutableMessageId;
        var externalReceiptToken = $"{mailboxId.Length}:{mailboxId}{sourceMessageIdentity}";
        if (externalReceiptToken.Length > MaximumExternalReceiptTokenLength)
        {
            throw new MalformedApprovedInboxMessageException(
                "message_identity_too_long",
                "The approved inbox message identity exceeds the supported length.");
        }

        RetainedMailboxMessage? retainedMessage = null;
        if (message.RetainedMetadata is { } metadata)
        {
            retainedMessage = new(
                lease.ApprovedMailboxId,
                lease.MailboxAddress,
                message.ImmutableMessageId,
                externalReceiptToken,
                message.ReceivedAtUtc,
                message.MimeContent.Length,
                Convert.ToHexString(SHA256.HashData(message.MimeContent.Span)),
                metadata,
                // Replaced with the clock reading taken at the write, which is the
                // only place that knows when the row was actually made.
                message.ReceivedAtUtc);
        }

        return new(
            new(
                safeFileName,
                "message/rfc822",
                message.MimeContent,
                message.ReceivedAtUtc,
                actorCode,
                new(IntakeSourceChannel.Mailbox, externalReceiptToken)),
            externalReceiptToken,
            retainedMessage);
    }

    /// <summary>
    /// Bounds on what the workspace will store, applied before anything is written.
    /// A source that hands over a 4 KB subject or a thousand recipients is
    /// malformed, and the poll treats it as poison rather than truncating material
    /// an operator will later read as if it were complete.
    /// </summary>
    private static void ValidateRetainedMetadata(RetainedMailboxMessageMetadata metadata)
    {
        var valid = IsBounded(metadata.FolderIdentity, MaximumRetainedFolderIdentityLength)
            && IsOptionalBounded(metadata.ConversationIdentity, MaximumMessageIdentityLength)
            // The RFC identity is the durable, mailbox-scoped duplicate boundary.
            // Graph's immutable item id remains separate on the envelope: neither
            // identity is allowed to stand in for the other.
            && IsCanonicalInternetMessageIdentity(metadata.InternetMessageIdentity)
            && IsReplyIdentityList(metadata.InReplyToIdentities)
            && IsOptionalBounded(metadata.SenderAddress, MaximumAddressLength)
            && IsOptionalBounded(metadata.SenderDisplayName, MaximumAddressLength)
            && IsOptionalBounded(metadata.Subject, MaximumSubjectLength)
            && IsAddressList(metadata.ToAddresses)
            && IsAddressList(metadata.CcAddresses)
            && IsAddressList(metadata.ReplyToAddresses)
            && metadata.Attachments is not null
            && metadata.Attachments.All(attachment =>
                attachment is not null
                && IsBounded(attachment.FileName, MaximumFileNameLength)
                && IsBounded(attachment.MediaType, MaximumMediaTypeLength)
                && attachment.ContentLength >= 0);
        if (!valid)
        {
            throw new MalformedApprovedInboxMessageException(
                "invalid_message_metadata",
                "The approved inbox message metadata is outside the retained bounds.");
        }
    }

    private static bool IsAddressList(IReadOnlyList<string>? addresses) =>
        addresses is not null
        && addresses.Count <= MaximumRecipientCount
        && addresses.All(address => IsBounded(address, MaximumAddressLength));

    private static bool IsReplyIdentityList(IReadOnlyList<string>? identities) =>
        identities is not null
        && identities.Count <= MailboxMessageIdentity.MaximumReplyIdentities
        && identities.Distinct(StringComparer.Ordinal).Count() == identities.Count
        && identities.All(IsCanonicalInternetMessageIdentity);

    private static bool IsBounded(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength;

    private static bool IsOptionalBounded(string? value, int maximumLength) =>
        value is null || IsBounded(value, maximumLength);

    private static bool IsCanonicalInternetMessageIdentity(string? value)
    {
        if (!IsBounded(value, MaximumMessageIdentityLength))
        {
            return false;
        }

        try
        {
            _ = MailboxMessageIdentity.CanonicalizeInternetMessageIdentity(value!);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private async Task VerifyRetainedArtifactAsync(
        IntakeQuarantineArtifact artifact,
        CancellationToken cancellationToken)
    {
        try
        {
            await quarantineArtifactStore.VerifyAsync(artifact, cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            throw new IntakeArtifactRetentionException(exception);
        }
    }

    private static void ValidateSourceRejection(
        ApprovedInboxMessage message,
        ApprovedInboxSourceRejection rejection,
        long maximumContentLength)
    {
        var valid = rejection.FailureCode switch
        {
            "message_too_large" =>
                rejection.SourceLength > maximumContentLength
                && IsHash(rejection.SourceHash)
                && IsStorageKey(rejection.RetentionKey)
                && rejection.OriginalSourceHash is null
                && rejection.EvidenceMarker is null,
            "immutable_source_changed" =>
                rejection.SourceLength is >= 0
                && IsHash(rejection.SourceHash)
                && IsStorageKey(rejection.RetentionKey)
                && IsHash(rejection.OriginalSourceHash)
                && !string.Equals(
                    rejection.SourceHash,
                    rejection.OriginalSourceHash,
                    StringComparison.Ordinal)
                && string.Equals(rejection.EvidenceMarker, "changed", StringComparison.Ordinal),
            "immutable_source_missing" =>
                rejection.SourceLength is null
                && rejection.SourceHash is null
                && rejection.RetentionKey is null
                && IsHash(rejection.OriginalSourceHash)
                && string.Equals(rejection.EvidenceMarker, "missing", StringComparison.Ordinal),
            _ => false
        };
        if (!message.MimeContent.IsEmpty || !valid)
        {
            throw new InvalidDataException(
                "The approved inbox source returned an invalid rejection descriptor.");
        }
    }

    private static bool IsHash(string? value) =>
        value is { Length: 64 }
        && value.All(char.IsAsciiHexDigit);

    private static bool IsStorageKey(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 200;

    private static string CreateOccurrenceKey(string nextCursor) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nextCursor)));

    private static string CreateOperationKey(string externalReceiptToken)
    {
        Span<byte> identityBytes = stackalloc byte[Encoding.UTF8.GetByteCount(externalReceiptToken)];
        Encoding.UTF8.GetBytes(externalReceiptToken, identityBytes);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(identityBytes, hash);
        return $"mailbox:{Convert.ToHexString(hash)}";
    }

    private static string FailureCode(Exception exception) => exception switch
    {
        IntakeArtifactRetentionException => "artifact_retention_failure",
        IntakeSourceIdentityConflictException => "source_identity_conflict",
        ApprovedMailboxAccessDeniedException => "mailbox_access_denied",
        InvalidDataException or ArgumentException => "invalid_mailbox_source",
        _ => "mailbox_poll_failure"
    };

    private readonly record struct PreparedMessage(
        IntakeSource Source,
        string ExternalReceiptToken,
        RetainedMailboxMessage? RetainedMessage);

    private sealed class MalformedApprovedInboxMessageException(
        string failureCode,
        string message,
        Exception? innerException = null)
        : Exception(message, innerException)
    {
        public string FailureCode { get; } = failureCode;
    }
}
