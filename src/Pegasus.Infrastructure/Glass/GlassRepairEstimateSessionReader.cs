using Pegasus.Core.Assessment;

namespace Pegasus.Infrastructure.Glass;

/// <summary>
/// The reads the Case workspace, the callback page and the Glass's window make
/// that <see cref="IGlassRepairEstimateSessionStore"/> does not answer.
/// </summary>
/// <remarks>
/// <para>
/// The shared contract addresses a session by its id, which is everything the
/// gateway needs: it either creates a session or is handed one. A screen has
/// neither — the Estimate section knows a Case and the staff member looking at it,
/// and the provider's redirect knows only the one-use correlation it was
/// launched under; the Glass's window knows a session id but must answer only
/// its owner. These are answered here, in Infrastructure, because a second
/// read model in Core would be a second owner of the same row.
/// </para>
/// <para>
/// A read answers the same <see cref="GlassRepairEstimateSession"/> the store
/// already projects, except the two a caller acts on straight away
/// (<see cref="FindByCallbackAsync"/> and <see cref="GetOwnMaterialAsync"/>),
/// which answer the session's whole <see cref="GlassRepairEstimateSessionMaterial"/>
/// so the gateway is handed what was read instead of reading it again. The
/// material opens to nobody but the gateway: its protected state, cookie jar
/// and callback fingerprint stay sealed, and the gateway re-proves the
/// correlation itself.
/// </para>
/// </remarks>
public interface IGlassRepairEstimateSessionReader
{
    /// <summary>
    /// The staff member's own newest session for a Case in the Glass's window,
    /// or null when they have none. Scoped to the one Pegasus user on purpose: a session runs inside
    /// another staff member's external account and is not theirs to see or resume.
    /// </summary>
    Task<GlassRepairEstimateSession?> GetForCaseAsync(
        Guid caseId, Guid pegasusUserId, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="GetForCaseAsync"/>'s session, for the Case page, with the
    /// build whose list the staff member sees there
    /// (<see cref="GlassRepairEstimateSessionPolicy.ListedBuild"/>),
    /// and one session a connector runs on the Case: their own connector's while
    /// it holds their login, else anyone's that holds a login, else the newest.
    /// One query, reading their two newest sessions on the Case and that one.
    /// Null when there is none of them.
    /// </summary>
    Task<GlassRepairEstimateCaseSession?> GetForCaseWithBuildAsync(
        Guid caseId, Guid pegasusUserId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the session is on the Case and the staff member's own, or one a
    /// connector runs there: whom the Case page's Close may name.
    /// </summary>
    Task<bool> IsOnCaseToCloseAsync(
        Guid sessionId, Guid caseId, Guid pegasusUserId, CancellationToken cancellationToken);

    /// <summary>
    /// The newest session on the Case the staff member's connector runs, or
    /// null when it has none: what their connector's own tools act on.
    /// </summary>
    Task<GlassRepairEstimateSession?> GetAutomationForCaseAsync(
        Guid caseId, Guid pegasusUserId, CancellationToken cancellationToken);

    /// <summary>
    /// The sessions of a Case a connector's Glass's tools choose from
    /// (<see cref="GlassSessionHelpPolicy.Find"/>): the newest one the staff
    /// member's connector runs, and the sessions in a Glass's window that are
    /// <c>Active</c>. One query on the Case.
    /// </summary>
    Task<GlassSessionHelpCandidates> FindHelpableForCaseAsync(
        Guid caseId, Guid pegasusUserId, CancellationToken cancellationToken);

    /// <summary>
    /// The session a one-use correlation names, found by the fingerprint the
    /// launch recorded rather than by the token itself — the token is never
    /// stored. Null when nothing was launched under it.
    /// </summary>
    Task<GlassRepairEstimateSessionMaterial?> FindByCallbackAsync(
        string correlation, CancellationToken cancellationToken);

    /// <summary>
    /// The session that holds a Glass's login now, on whichever Case and
    /// whoever's it is, or null when none does: the store's own read
    /// (<see cref="IGlassRepairEstimateSessionStore.FindLiveForAccountAsync"/>).
    /// The Estimate section reads it so a Case that cannot launch says where
    /// the login is held rather than refusing after the fact.
    /// </summary>
    Task<GlassRepairEstimateSession?> FindLiveForAccountAsync(
        string normalizedExternalAccountKey, CancellationToken cancellationToken);

    /// <summary>
    /// The session with this id when the staff member runs it in the Glass's
    /// window, or null. Another staff member's session, and one a connector
    /// runs, answers null, so the Glass's window
    /// that watches a session cannot tell it from one that does not exist.
    /// </summary>
    Task<GlassRepairEstimateSession?> GetOwnAsync(
        Guid sessionId, Guid pegasusUserId, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="GetOwnAsync"/>'s session with its material, for the Glass's
    /// window's Go, which hands it on to the gateway; null under the same rule.
    /// </summary>
    Task<GlassRepairEstimateSessionMaterial?> GetOwnMaterialAsync(
        Guid sessionId, Guid pegasusUserId, CancellationToken cancellationToken);

    /// <summary>
    /// The state of <see cref="GetOwnAsync"/>'s session and its build, for the
    /// window's poll; null under the same rule. Nothing protected is read.
    /// </summary>
    Task<GlassRepairEstimateSessionProgress?> GetOwnProgressAsync(
        Guid sessionId, Guid pegasusUserId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether pressing Glass's on this repair spec first asks to import it:
    /// the spec has lines and belongs to
    /// no Glass's estimate. Asked only where the press would start a new
    /// estimate, so it is the one read the question costs.
    /// </summary>
    Task<bool> OffersBuildAsync(Guid specificationId, CancellationToken cancellationToken);
}

/// <summary>What the Glass's window's poll reads of its session: the state and the build, if any.</summary>
public sealed record GlassRepairEstimateSessionProgress(
    GlassRepairEstimateSessionState State, GlassEstimateBuild? Build);

/// <summary>
/// The staff member's newest Glass's session on a Case, if any, and the build
/// whose list they see there, which may be the session's own or, while that
/// session is a build's reopen, the build's; and the
/// session a connector runs there that the page shows, if any.
/// </summary>
public sealed record GlassRepairEstimateCaseSession(
    GlassRepairEstimateSession? Session, GlassEstimateBuild? Build, GlassRepairEstimateSession? Automation = null);
