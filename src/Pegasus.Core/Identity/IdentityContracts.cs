using System.Collections.Frozen;
using System.Text.Json.Serialization;

namespace Pegasus.Core.Identity;

public enum StaffRole
{
    Administrator,
    Engineer,
    User
}

public static class StaffRoleNames
{
    public const string Administrator = nameof(StaffRole.Administrator);
    public const string Engineer = nameof(StaffRole.Engineer);
    public const string User = nameof(StaffRole.User);

    public static IReadOnlyList<string> All { get; } =
        [Administrator, Engineer, User];
}

public enum ActorKind
{
    Staff,
    SystemWorker,
    Automation,
    Principal
}

public sealed class ActionActor
{
    private static readonly FrozenSet<StaffRole> NoRoles = Array.Empty<StaffRole>().ToFrozenSet();

    private ActionActor(
        ActorKind kind,
        string subjectId,
        FrozenSet<StaffRole> roles)
    {
        Kind = kind;
        SubjectId = subjectId;
        Roles = roles;
    }

    public ActorKind Kind { get; }

    public string SubjectId { get; }

    public IReadOnlySet<StaffRole> Roles { get; }

    /// <summary>
    /// The connector grant a member of staff is acting through, or null when
    /// they act in Pegasus itself or from Pegasus Desktop. The person is the
    /// actor either way. Only a staff actor carries one, and it is never part
    /// of a command's hash: the same person repeating an operation key repeats
    /// the same command.
    /// </summary>
    [JsonIgnore]
    public string? ConnectorGrant { get; private init; }

    /// <summary>
    /// The member of staff is acting through their connector: the mark history
    /// carries beside their name.
    /// </summary>
    [JsonIgnore]
    public bool ViaConnector => ConnectorGrant is not null;

    /// <summary>
    /// Who a claim on an AI job belongs to: the connector grant, or the actor
    /// when no grant stands behind the call.
    /// </summary>
    [JsonIgnore]
    public string ClaimHolder => ConnectorGrant ?? SubjectId;

    public bool IsInRole(StaffRole role) => Roles.Contains(role);

    public static ActionActor Staff(Guid staffId, IEnumerable<StaffRole> roles)
    {
        if (staffId == Guid.Empty)
        {
            throw new ArgumentException("A staff actor requires a non-empty staff identifier.", nameof(staffId));
        }

        ArgumentNullException.ThrowIfNull(roles);
        var assignedRoles = roles.ToArray();
        if (assignedRoles.Length != 1)
        {
            throw new ArgumentException(
                "An enabled staff actor requires exactly one current role.",
                nameof(roles));
        }
        if (!Enum.IsDefined(assignedRoles[0]))
        {
            throw new ArgumentOutOfRangeException(
                nameof(roles),
                "A staff actor requires recognized current roles.");
        }

        return new ActionActor(
            ActorKind.Staff,
            staffId.ToString("D"),
            new[] { assignedRoles[0] }.ToFrozenSet());
    }

    /// <summary>A member of staff acting through the connector they approved under this grant.</summary>
    public static ActionActor StaffViaConnector(Guid staffId, IEnumerable<StaffRole> roles, string grantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(grantId);
        var actor = Staff(staffId, roles);
        return new ActionActor(actor.Kind, actor.SubjectId, actor.Roles.ToFrozenSet())
        {
            ConnectorGrant = grantId.Trim()
        };
    }

    public static ActionActor SystemWorker(string workerId) =>
        CreateNonStaff(ActorKind.SystemWorker, workerId, nameof(workerId));

    public static ActionActor Automation(string actorId) =>
        CreateNonStaff(ActorKind.Automation, actorId, nameof(actorId));

    /// <summary>
    /// A Principal API caller: the authenticated Principal is the
    /// subject, so every submission is attributable to that Principal and
    /// never to a credential, an e-mail domain or a tenant.
    /// </summary>
    public static ActionActor Principal(Guid principalId)
    {
        if (principalId == Guid.Empty)
        {
            throw new ArgumentException("A Principal actor requires a non-empty principal identifier.", nameof(principalId));
        }

        return new ActionActor(ActorKind.Principal, principalId.ToString("D"), NoRoles);
    }

    private static ActionActor CreateNonStaff(ActorKind kind, string subjectId, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId, parameterName);
        return new ActionActor(kind, subjectId.Trim(), NoRoles);
    }
}

public enum SecurityEventType
{
    SignIn,
    PasswordChanged,
    Token,
    Client,
    RateLimited,
    SecurityStampChanged,
    SecurityConfigurationChanged
}

public enum SecurityEventOutcome
{
    Succeeded,
    Denied
}

/// <summary>
/// One security event. <see cref="SubjectId"/> is what the event is <em>about</em>
/// — the account disabled, the client refused, the credential presented — and is
/// never assumed to be who caused it. <see cref="ActorKind"/> and
/// <see cref="ActorSubjectId"/> name the acting principal, so an administration
/// action reads as the operator who took it rather than as the account it landed
/// on. Both are absent together when the request carried no attributable
/// principal at all (an anonymous rate-limited call, a failed sign-in that never
/// identified anyone); readers label such a row by what it is instead of
/// inventing an actor.
/// </summary>
public sealed record SecurityEvent(
    Guid Id,
    SecurityEventType Type,
    SecurityEventOutcome Outcome,
    string SubjectId,
    DateTimeOffset OccurredAtUtc,
    string CorrelationId,
    string? ReasonCode = null,
    ActorKind? ActorKind = null,
    string? ActorSubjectId = null)
{
    /// <summary>
    /// The same event attributed to the principal that caused it, taken from the
    /// authorization actor the use case already carries.
    /// </summary>
    public SecurityEvent By(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return this with { ActorKind = actor.Kind, ActorSubjectId = actor.SubjectId };
    }

    /// <summary>
    /// The same event attributed to a principal whose kind and subject are known
    /// without a full authorization actor — a staff sign-in decision, where the
    /// subject is established but the current role set is not what is being
    /// recorded.
    /// </summary>
    public SecurityEvent By(ActorKind kind, string subjectId) =>
        string.IsNullOrWhiteSpace(subjectId)
            ? this
            : this with { ActorKind = kind, ActorSubjectId = subjectId.Trim() };
}

public sealed record ActionHistoryEntry(
    Guid Id,
    string AggregateType,
    string AggregateId,
    string EventKind,
    ActionActor Actor,
    DateTimeOffset OccurredAtUtc,
    string Outcome,
    string CorrelationId,
    string? Reason = null,
    string? BeforeJson = null,
    string? AfterJson = null,
    string? PolicyVersion = null);

public interface ISecurityEventWriter
{
    Task AppendAsync(SecurityEvent securityEvent, CancellationToken cancellationToken);
}

public interface IActionHistoryWriter
{
    Task AppendAsync(ActionHistoryEntry entry, CancellationToken cancellationToken);

    /// <summary>
    /// Appends an entry whose <see cref="ActionHistoryEntry.Id"/> is derived
    /// from the operation it records rather than fresh, and answers whether
    /// this call is the one that wrote it. False means another writer recorded
    /// the same operation first and its row stands — an outcome to act on, not
    /// a fault to hide.
    /// </summary>
    Task<bool> TryAppendAsync(ActionHistoryEntry entry, CancellationToken cancellationToken);
}
