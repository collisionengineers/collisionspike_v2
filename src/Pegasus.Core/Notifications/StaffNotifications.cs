using Pegasus.Core.AiWork;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Notifications;

/// <summary>
/// What raises a personal notification (Work Centre D10). The bell is personal
/// notifications and nothing else: office-wide work never appears in it, and
/// nothing else raises one until decided. Market research raises none.
/// </summary>
public enum StaffNotificationCause
{
    /// <summary>An AI draft is ready on a Case: the Case's engineer, otherwise the person who started the job.</summary>
    AiDraftReady,

    /// <summary>A Case was assigned to an engineer: that engineer.</summary>
    CaseAssigned,

    /// <summary>A Case the engineer is assigned to was edited by someone else.</summary>
    EditedByOther,

    /// <summary>A Case the engineer is assigned to received an e-mail.</summary>
    EmailReceived,

    /// <summary>A post-report query arrived on a Case the engineer is assigned to.</summary>
    QueryReceived,

    /// <summary>A cancellation arrived on, or was corrected onto, an open Case the engineer is assigned to.</summary>
    CancellationReceived,

    /// <summary>An open query was assigned to a staff member other than the actor.</summary>
    QueryAssigned,

    /// <summary>A photo link's photos are in on a Case the engineer is assigned to.</summary>
    PhotosReceived,

    /// <summary>A Principal's rule asked for the Case's engineer to be told (operator, 4 December 2026).</summary>
    PrincipalRule
}

/// <summary>
/// One notification for one person. <see cref="Route"/> is the relative application
/// path the shell opens — the Case at its Repair Spec section, the message, or the
/// Unidentified item, per cause. <see cref="CaseId"/> is null only for an
/// Unidentified resolution draft, whose subject is a U-reference rather than a Case.
/// </summary>
public sealed record StaffNotification(
    Guid Id,
    Guid StaffId,
    Guid? CaseId,
    string Reference,
    string? Registration,
    StaffNotificationCause Cause,
    string Route,
    DateTimeOffset RaisedAtUtc,
    DateTimeOffset? ReadAtUtc)
{
    /// <summary>The person whose act raised it, for "Edited by E Mawdsley"; null when no person did.</summary>
    public string? ActorSubjectId { get; init; }

    public bool IsUnread => ReadAtUtc is null;
}

public sealed record NewStaffNotification(
    Guid StaffId,
    Guid? CaseId,
    string Reference,
    string? Registration,
    StaffNotificationCause Cause,
    string Route,
    string? ActorSubjectId);

public interface IStaffNotificationStore
{
    Task<StaffNotification> AddAsync(NewStaffNotification notification, CancellationToken cancellationToken);

    /// <summary>The person's notifications raised at or after <paramref name="sinceUtc"/>, newest first.</summary>
    Task<IReadOnlyList<StaffNotification>> ListAsync(
        Guid staffId,
        DateTimeOffset sinceUtc,
        CancellationToken cancellationToken);

    /// <summary>How many of the person's notifications raised at or after <paramref name="sinceUtc"/> are unread.</summary>
    Task<int> CountUnreadAsync(
        Guid staffId,
        DateTimeOffset sinceUtc,
        CancellationToken cancellationToken);

    /// <summary>Marks one of the person's notifications read; a notification that is not theirs is left alone.</summary>
    Task<StaffNotification?> MarkReadAsync(Guid staffId, Guid notificationId, DateTimeOffset readAtUtc, CancellationToken cancellationToken);

    Task<int> MarkAllReadAsync(Guid staffId, DateTimeOffset readAtUtc, CancellationToken cancellationToken);

    /// <summary>Removes notifications raised before <paramref name="cutoffUtc"/>; returns how many went.</summary>
    Task<int> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken);
}

/// <summary>
/// The one owner of who is told what. Nothing here sends anything: a notification
/// is a row the bell reads.
/// </summary>
public static class StaffNotificationPolicy
{
    /// <summary>Notifications older than this drop off the list and are purged.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    public const int MaximumRouteLength = 400;

    /// <summary>
    /// Who a notification goes to, or null for nobody. The actor is never told
    /// about their own act. An AI draft goes to the assigned staff member,
    /// otherwise to the staff member who started the job. Assignment and
    /// "changed hands" causes go to the assigned staff member.
    /// </summary>
    public static Guid? Recipient(
        StaffNotificationCause cause,
        Guid? caseEngineerId,
        Guid? jobStarterStaffId,
        Guid? actorStaffId,
        Guid? assigneeStaffId = null)
    {
        var recipient = cause switch
        {
            StaffNotificationCause.AiDraftReady => caseEngineerId ?? jobStarterStaffId,
            StaffNotificationCause.CaseAssigned => caseEngineerId,
            StaffNotificationCause.EditedByOther
                or StaffNotificationCause.EmailReceived
                or StaffNotificationCause.QueryReceived
                or StaffNotificationCause.CancellationReceived
                or StaffNotificationCause.PhotosReceived
                or StaffNotificationCause.PrincipalRule => caseEngineerId,
            // The assignee, and only when that is not the actor (a Take tells nobody).
            StaffNotificationCause.QueryAssigned => assigneeStaffId,
            _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, null)
        };
        return recipient is { } id && id != Guid.Empty && id != actorStaffId ? id : null;
    }

    public static Guid? StaffId(ActionActor? actor) =>
        actor is { Kind: ActorKind.Staff } && Guid.TryParse(actor.SubjectId, out var id) && id != Guid.Empty
            ? id
            : null;

    public static string CaseRoute(Guid caseId, string? section = null) =>
        section is null ? $"/Cases/{caseId:D}" : $"/Cases/{caseId:D}?section={section}";

    /// <summary>The Case with its Tasks dialog drawn open (operator, 13 October 2026).</summary>
    public static string CaseTasksRoute(Guid caseId) => $"/Cases/{caseId:D}?dialog=tasks";

    /// <summary>
    /// The message as the Inbox's dialog: every in-app link to a message opens
    /// it there; <c>/Inbox/{id}</c> stays for
    /// a new tab and for no script.
    /// </summary>
    public static string MessageRoute(Guid retainedMessageId) => $"/Inbox?open={retainedMessageId:D}";

    public static string UnidentifiedRoute(Guid unidentifiedId) => $"/Unidentified/{unidentifiedId:D}";

    /// <summary>
    /// The message's reply composer opened on an AI draft:
    /// the reply is filed against the job's Case, Mark query done starts
    /// ticked, and the composer reads the draft from the named job.
    /// </summary>
    public static string MessageReplyRoute(Guid retainedMessageId, string caseReference, Guid jobId) =>
        $"{MessageRoute(retainedMessageId)}&compose=reply"
        + $"&correspondenceCaseReference={Uri.EscapeDataString(caseReference)}"
        + $"&markQueryDone=true&aiJob={jobId:D}";

    /// <summary>
    /// Where an AI draft opens, per kind: Estimate at the Case's Repair Spec section,
    /// Query response at the reply composer of the message it answers when the
    /// job names one, otherwise the Case's correspondence, Unidentified
    /// resolution at the item. The Work Centre, the Case's Next action and
    /// draft notifications all open this route. Market research and the queue
    /// pass raise nothing (null).
    /// </summary>
    public static string? AiDraftRoute(AiJobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Kind switch
        {
            AiJobKind.Estimate when job.SubjectId is { } caseId => CaseRoute(caseId, "estimate"),
            AiJobKind.QueryResponse when job.SubjectId is { } caseId =>
                AiJobPolicy.QueryResponseMessageId(job) is { } messageId
                    ? MessageReplyRoute(messageId, job.SubjectReference, job.JobId)
                    : CaseRoute(caseId, "correspondence"),
            AiJobKind.UnidentifiedResolution when job.SubjectId is { } itemId => UnidentifiedRoute(itemId),
            _ => null
        };
    }

    public static string ValidateRoute(string route)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        var value = route.Trim();
        if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal)
            || value.Length > MaximumRouteLength || value.Any(char.IsControl))
        {
            throw new ArgumentException("A notification route is a relative application path.", nameof(route));
        }

        return value;
    }
}

/// <summary>
/// What a caller knows when something happens on a Case; the policy decides who
/// is told, and <see cref="RaiseStaffNotification"/> writes the row.
/// </summary>
public sealed record StaffNotificationEvent(
    StaffNotificationCause Cause,
    Guid? CaseId,
    string Reference,
    string? Registration,
    string Route,
    Guid? CaseEngineerId,
    ActionActor? Actor,
    Guid? JobStarterStaffId = null);

public sealed class RaiseStaffNotification(IStaffNotificationStore store)
{
    private readonly IStaffNotificationStore _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>The notification written, or null when the policy names nobody.</summary>
    public async Task<StaffNotification?> ExecuteAsync(
        StaffNotificationEvent notificationEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notificationEvent);
        ArgumentException.ThrowIfNullOrWhiteSpace(notificationEvent.Reference);
        var recipient = StaffNotificationPolicy.Recipient(
            notificationEvent.Cause,
            notificationEvent.CaseEngineerId,
            notificationEvent.JobStarterStaffId,
            StaffNotificationPolicy.StaffId(notificationEvent.Actor));
        if (recipient is not { } staffId)
        {
            return null;
        }

        return await _store.AddAsync(
            new NewStaffNotification(
                staffId,
                notificationEvent.CaseId,
                notificationEvent.Reference.Trim(),
                notificationEvent.Registration,
                notificationEvent.Cause,
                StaffNotificationPolicy.ValidateRoute(notificationEvent.Route),
                notificationEvent.Actor?.SubjectId),
            cancellationToken);
    }
}

/// <summary>The bell: the signed-in person's own notifications and nothing else.</summary>
public interface IMyStaffNotifications
{
    Task<IReadOnlyList<StaffNotification>> ListAsync(ActionActor actor, CancellationToken cancellationToken);

    /// <summary>The bell's unread figure, counted over the same window as <see cref="ListAsync"/> without reading a row.</summary>
    Task<int> UnreadCountAsync(ActionActor actor, CancellationToken cancellationToken);

    /// <summary>Marks the notification read and returns it, so the caller can open its route; null when it is not the person's.</summary>
    Task<StaffNotification?> OpenAsync(ActionActor actor, Guid notificationId, CancellationToken cancellationToken);

    Task<int> MarkAllReadAsync(ActionActor actor, CancellationToken cancellationToken);
}

public sealed class MyStaffNotifications(
    IStaffNotificationStore store,
    TimeProvider timeProvider) : IMyStaffNotifications
{
    private readonly IStaffNotificationStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public Task<IReadOnlyList<StaffNotification>> ListAsync(ActionActor actor, CancellationToken cancellationToken) =>
        _store.ListAsync(RequireStaff(actor), Since(), cancellationToken);

    public Task<int> UnreadCountAsync(ActionActor actor, CancellationToken cancellationToken) =>
        _store.CountUnreadAsync(RequireStaff(actor), Since(), cancellationToken);

    public Task<StaffNotification?> OpenAsync(ActionActor actor, Guid notificationId, CancellationToken cancellationToken)
    {
        if (notificationId == Guid.Empty)
        {
            throw new ArgumentException("A notification identifier is required.", nameof(notificationId));
        }

        return _store.MarkReadAsync(RequireStaff(actor), notificationId, _timeProvider.GetUtcNow(), cancellationToken);
    }

    public Task<int> MarkAllReadAsync(ActionActor actor, CancellationToken cancellationToken) =>
        _store.MarkAllReadAsync(RequireStaff(actor), _timeProvider.GetUtcNow(), cancellationToken);

    private DateTimeOffset Since() => _timeProvider.GetUtcNow() - StaffNotificationPolicy.Retention;

    private static Guid RequireStaff(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.AccessStaffApplication);
        return StaffNotificationPolicy.StaffId(actor)
            ?? throw new StaffAuthorizationException(StaffAccessRight.AccessStaffApplication);
    }
}

/// <summary>
/// The Worker's sweep: notifications past the retention drop off. Reads filter on
/// the same window, so the purge is housekeeping rather than the rule.
/// </summary>
public sealed class PurgeStaffNotifications(
    IStaffNotificationStore store,
    TimeProvider timeProvider)
{
    private readonly IStaffNotificationStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public Task<int> ExecuteAsync(CancellationToken cancellationToken) =>
        _store.PurgeOlderThanAsync(_timeProvider.GetUtcNow() - StaffNotificationPolicy.Retention, cancellationToken);
}
