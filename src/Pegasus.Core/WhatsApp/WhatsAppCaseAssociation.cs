using Pegasus.Core.Identity;

namespace Pegasus.Core.WhatsApp;

/// <summary>What points a WhatsApp message at a Case.</summary>
public enum WhatsAppAssociationSignal
{
    /// <summary>The message quotes one that is linked to a Case.</summary>
    QuotedReply,

    /// <summary>Another message of the same album, or the same sender within 75 seconds, is linked to a Case.</summary>
    BurstOrAlbumSibling,

    /// <summary>The message's text names a Case's reference or a claim reference.</summary>
    CaseOrClaimReference,

    /// <summary>The message's own text names one vehicle registration that exactly one Case carries.</summary>
    VehicleRegistration
}

/// <summary>
/// The Cases each signal offers for one message. Every set holds only Cases
/// that can take a link (not archived); a signal with nothing to offer is
/// empty and takes no part.
/// </summary>
public sealed record WhatsAppAssociationEvidence(
    Guid MessageId,
    IReadOnlyList<Guid> QuotedReplyCaseIds,
    IReadOnlyList<Guid> SiblingCaseIds,
    IReadOnlyList<Guid> ReferenceCaseIds,
    IReadOnlyList<Guid> RegistrationCaseIds);

/// <summary>The one Case every signal that offered anything agrees on.</summary>
public sealed record WhatsAppAssociationTarget(Guid CaseId, IReadOnlyList<WhatsAppAssociationSignal> Signals)
{
    /// <summary>The signals as the link records them, in a fixed order.</summary>
    public string Reason => string.Join(',', Signals.Select(signal => signal switch
    {
        WhatsAppAssociationSignal.QuotedReply => "quoted_reply",
        WhatsAppAssociationSignal.BurstOrAlbumSibling => "burst_or_album_sibling",
        WhatsAppAssociationSignal.CaseOrClaimReference => "case_or_claim_reference",
        _ => "vehicle_registration"
    }));
}

/// <summary>
/// Which Case a message belongs to: the signals that have any candidate each
/// contribute their whole set and the sets are intersected, exactly as mail
/// is. The message links only when exactly one Case is left; two or none
/// leave it for staff. No signal outranks another, and the chat's contact
/// does not narrow a registration two Cases share.
/// </summary>
public static class WhatsAppCaseAssociationPolicy
{
    public const string PolicyKey = "whatsapp_case_association";
    public const int PolicyVersion = 1;

    /// <summary>How far apart in time one sender's messages are still one burst.</summary>
    public const int BurstSeconds = 75;

    /// <summary>
    /// How far back before <see cref="WhatsAppAssociationSweepCursor.LastRunUtc"/>
    /// the recent pass looks, covering Web-to-Worker clock skew, batches that
    /// commit after a run starts, and a burst image whose sibling text arrives
    /// on the next minute's tick.
    /// </summary>
    public static readonly TimeSpan RecentWindowOverlap = TimeSpan.FromMinutes(3);

    public static WhatsAppAssociationTarget? SelectTarget(WhatsAppAssociationEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var offered = new List<(WhatsAppAssociationSignal Signal, HashSet<Guid> Cases)>();
        void Offer(WhatsAppAssociationSignal signal, IReadOnlyList<Guid> cases)
        {
            if (cases.Count > 0)
            {
                offered.Add((signal, new HashSet<Guid>(cases)));
            }
        }

        Offer(WhatsAppAssociationSignal.QuotedReply, evidence.QuotedReplyCaseIds);
        Offer(WhatsAppAssociationSignal.BurstOrAlbumSibling, evidence.SiblingCaseIds);
        Offer(WhatsAppAssociationSignal.CaseOrClaimReference, evidence.ReferenceCaseIds);
        Offer(WhatsAppAssociationSignal.VehicleRegistration, evidence.RegistrationCaseIds);
        if (offered.Count == 0)
        {
            return null;
        }

        var agreed = new HashSet<Guid>(offered[0].Cases);
        foreach (var item in offered.Skip(1))
        {
            agreed.IntersectWith(item.Cases);
        }

        return agreed.Count == 1
            ? new(agreed.Single(), [.. offered.Select(item => item.Signal)])
            : null;
    }
}

/// <summary>Where the association sweep reads from next: the last message it read.</summary>
public sealed record WhatsAppAssociationPosition(DateTimeOffset TimestampUtc, Guid MessageId);

/// <summary>
/// Where the Worker's association sweep resumes: <see cref="After"/> walks
/// undecided messages oldest first so messages that never link cannot keep the
/// front of the queue and a Case made after a message is still found, and
/// <see cref="LastRunUtc"/> marks when the sweep last started so up to the
/// batch limit of messages retained in the recent window are tried within a
/// minute. A singleton, because the Worker builds the timer's function afresh
/// for every tick; after a restart, <see cref="LastRunUtc"/> is null so the
/// first tick reads the newest undecided messages retained overall and starts
/// <see cref="After"/> at the oldest.
/// </summary>
public sealed class WhatsAppAssociationSweepCursor
{
    public WhatsAppAssociationPosition? After { get; set; }

    public DateTimeOffset? LastRunUtc { get; set; }
}

public sealed record WhatsAppAssociationSummary(int Read, int Linked);

/// <summary>
/// Links retained WhatsApp messages to the one Case their text and their
/// neighbours point at. It reads a message that has no Case link at all,
/// never one staff unlinked (a link that was ended stays as a row), and
/// never a revoked one. Each tick tries up to <c>maximumMessages</c> newest
/// messages retained since <see cref="WhatsAppCaseAssociationPolicy.RecentWindowOverlap"/>
/// before <see cref="WhatsAppAssociationSweepCursor.LastRunUtc"/> (or the
/// newest <c>maximumMessages</c> overall on the first tick after a restart),
/// then reads up to <c>maximumMessages</c> oldest first and resumes where it
/// stopped so larger batches and Cases made after a message are still found.
/// </summary>
public sealed class AssociateRetainedWhatsAppWithCase(
    IWhatsAppCaseAssociationStore store,
    WhatsAppAssociationSweepCursor cursor,
    TimeProvider timeProvider)
{
    public async Task<WhatsAppAssociationSummary> ExecuteAsync(int maximumMessages, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumMessages);
        var startedAt = timeProvider.GetUtcNow();
        var seen = new HashSet<Guid>();
        var linked = 0;

        var sinceUtc = cursor.LastRunUtc is { } lastRun
            ? lastRun - WhatsAppCaseAssociationPolicy.RecentWindowOverlap
            : (DateTimeOffset?)null;
        var recent = await store.ListRetainedSinceAsync(sinceUtc, maximumMessages, cancellationToken);
        // Within the newest slice, earlier messages go before the replies and
        // burst siblings that follow them seconds later.
        foreach (var position in recent.OrderBy(item => item.TimestampUtc).ThenBy(item => item.MessageId))
        {
            if (seen.Add(position.MessageId) && await TryLinkAsync(position.MessageId, cancellationToken))
            {
                linked++;
            }
        }

        var page = await store.ListUnlinkedAsync(cursor.After, maximumMessages, cancellationToken);
        foreach (var position in page)
        {
            if (seen.Add(position.MessageId) && await TryLinkAsync(position.MessageId, cancellationToken))
            {
                linked++;
            }
        }

        // A short page is the end of the queue: the next tick starts again.
        cursor.After = page.Count < maximumMessages ? null : page[^1];
        cursor.LastRunUtc = startedAt;
        return new(seen.Count, linked);
    }

    private async Task<bool> TryLinkAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var evidence = await store.ReadEvidenceAsync(messageId, cancellationToken);
        var target = evidence is null ? null : WhatsAppCaseAssociationPolicy.SelectTarget(evidence);
        return target is not null
            && await store.LinkAutomaticallyAsync(messageId, target, timeProvider.GetUtcNow(), cancellationToken);
    }
}

/// <summary>Staff linking messages to a Case. Every message goes on it or none does.</summary>
public sealed record WhatsAppManualCaseLink(
    ActionActor Actor,
    Guid CaseId,
    IReadOnlyList<Guid> MessageIds,
    string? Reason,
    string OperationKey);

public sealed record WhatsAppLinkMessagesResult(int Linked, int AlreadyLinked);

/// <summary>Staff ending one message's link to a Case.</summary>
public sealed record WhatsAppManualCaseUnlink(
    ActionActor Actor,
    Guid CaseId,
    Guid MessageId,
    string? Reason,
    string OperationKey);

public sealed record WhatsAppUnlinkResult(bool Replayed);

public enum WhatsAppCaseLinkError
{
    /// <summary>No Case has this id.</summary>
    CaseNotFound,

    /// <summary>The Case is archived, so nothing is linked to it.</summary>
    CaseNotLinkable,
    MessageNotFound,

    /// <summary>The message is not linked to this Case.</summary>
    LinkNotFound,

    /// <summary>The message has no file Pegasus holds, or it was revoked.</summary>
    NoFileToFile,

    /// <summary>The file is filed as an image but is not one.</summary>
    NotAnImage,

    /// <summary>The message's link already records one chase, or one query.</summary>
    AlreadyRecorded
}

public sealed class WhatsAppCaseLinkException(WhatsAppCaseLinkError error)
    : Exception("The message's link to the Case could not be changed.")
{
    public WhatsAppCaseLinkError Error { get; } = error;
}

/// <summary>
/// The WhatsApp links to Cases as the sweep and staff use them. A link that
/// ends is kept with who ended it and why; the same message may be linked to
/// the same Case again by staff, as a new link.
/// </summary>
public interface IWhatsAppCaseAssociationStore
{
    /// <summary>
    /// The next messages after <paramref name="after"/>, oldest first, that
    /// have no Case link in any state, are not revoked and are undecided.
    /// </summary>
    Task<IReadOnlyList<WhatsAppAssociationPosition>> ListUnlinkedAsync(
        WhatsAppAssociationPosition? after,
        int maximum,
        CancellationToken cancellationToken);

    /// <summary>
    /// Up to <paramref name="maximum"/> messages retained at or after
    /// <paramref name="sinceUtc"/> (or the newest ones when it is null),
    /// newest first, that have no Case link in any state, are not revoked and
    /// are undecided.
    /// </summary>
    Task<IReadOnlyList<WhatsAppAssociationPosition>> ListRetainedSinceAsync(
        DateTimeOffset? sinceUtc,
        int maximum,
        CancellationToken cancellationToken);

    /// <summary>The evidence for one message, or null when it is gone, revoked or already has a link row.</summary>
    Task<WhatsAppAssociationEvidence?> ReadEvidenceAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>Links the message unless it has a link row by now. Returns whether it did.</summary>
    Task<bool> LinkAutomaticallyAsync(
        Guid messageId,
        WhatsAppAssociationTarget target,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<WhatsAppLinkMessagesResult> LinkAsync(
        WhatsAppManualCaseLink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<WhatsAppUnlinkResult> UnlinkAsync(
        WhatsAppManualCaseUnlink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

/// <summary>Staff link one or more messages to a Case, with one history entry for the request.</summary>
public sealed class LinkWhatsAppMessagesToCase(IWhatsAppCaseAssociationStore store, TimeProvider timeProvider)
{
    public const int MaximumMessages = 100;

    /// <summary>
    /// Each message's own key is this key and the message's id, and a Case's
    /// links are unique by key.
    /// </summary>
    public const int MaximumOperationKeyLength = 60;

    public Task<WhatsAppLinkMessagesResult> ExecuteAsync(
        WhatsAppManualCaseLink request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        var messageIds = (request.MessageIds ?? []).Distinct().ToList();
        if (request.CaseId == Guid.Empty
            || messageIds.Count is 0 or > MaximumMessages
            || messageIds.Contains(Guid.Empty)
            || string.IsNullOrWhiteSpace(request.OperationKey)
            || request.OperationKey.Trim().Length > MaximumOperationKeyLength)
        {
            throw new ArgumentException("A link needs a Case, 1 to 100 messages and an operation key of at most 60 characters.");
        }

        return store.LinkAsync(
            request with
            {
                MessageIds = messageIds,
                Reason = WhatsAppIngestPolicy.Clip(request.Reason?.Trim(), 1000),
                OperationKey = request.OperationKey.Trim()
            },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}

/// <summary>Staff end one message's link to a Case.</summary>
public sealed class UnlinkWhatsAppMessageFromCase(IWhatsAppCaseAssociationStore store, TimeProvider timeProvider)
{
    public Task<WhatsAppUnlinkResult> ExecuteAsync(
        WhatsAppManualCaseUnlink request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        if (request.CaseId == Guid.Empty
            || request.MessageId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.OperationKey)
            || request.OperationKey.Trim().Length > LinkWhatsAppMessagesToCase.MaximumOperationKeyLength)
        {
            throw new ArgumentException("An unlink needs a Case, a message and an operation key of at most 60 characters.");
        }

        return store.UnlinkAsync(
            request with
            {
                Reason = WhatsAppIngestPolicy.Clip(request.Reason?.Trim(), 1000),
                OperationKey = request.OperationKey.Trim()
            },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}
