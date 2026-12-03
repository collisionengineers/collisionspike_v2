using Pegasus.Core.Identity;

namespace Pegasus.Core.Workflow;

/// <summary>
/// The mutable Triage and Image Intake records which use the common edit
/// ownership boundary. A scope is always one record, never a page or a
/// collection.
/// </summary>
public enum EditScopeKind
{
    Triage = 0,
    ImageIntake = 1
}

/// <summary>
/// A short-lived authorised claim on one mutable Triage or Image Intake
/// record. The opaque token is returned only to its holder: persistence
/// retains it, as the Case lease does, so the holder's own claim resumes it and
/// a replayed claim returns it, and proves every presented token
/// against its retained digest.
/// </summary>
public sealed record EditScopeLease(
    EditScopeKind ScopeKind,
    Guid RecordId,
    string Token,
    string Holder,
    long RecordVersion,
    DateTimeOffset ExpiresAtUtc)
{
    public long Generation { get; init; }
}

/// <summary>
/// The live ownership state an authorised reader may use to explain why an
/// existing record cannot be edited. The retained subject remains an internal
/// identity; presentation resolves it through the staff-account query before
/// showing a name.
/// </summary>
public sealed record EditScopeSnapshot(
    EditScopeKind ScopeKind,
    Guid RecordId,
    ActorKind? HolderKind,
    string Holder,
    long RecordVersion,
    DateTimeOffset ExpiresAtUtc);

public sealed record ClaimEditScopeRequest(
    EditScopeKind ScopeKind,
    Guid RecordId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey)
{
    /// <summary>
    /// An authorised editor explicitly asks for a live scope. Their own resumes
    /// with the same token and nothing recorded; a colleague's is taken
    /// over, its old token invalidated atomically and the takeover recorded.
    /// An Image Intake record's is taken over as a Case lease is
    /// (<see cref="CaseEditAuthority.CanTakeOver"/>): a member of staff takes an
    /// Automation Actor's at once, and a member of staff's only after asking its
    /// holder and getting no answer. A Triage Case's scope is taken over at once
    /// (<see cref="CaseEditAuthority.CanTakeOverRecordScope"/>). The Automation
    /// Actor never takes over an Automation holder. Without
    /// it, any live scope refuses the claim (<see cref="EditScopeAuthority.RequireClaim"/>).
    /// </summary>
    public bool TakeOver { get; init; }
}

public sealed record HeartbeatEditScopeRequest(
    EditScopeKind ScopeKind,
    Guid RecordId,
    ActionActor Actor,
    string LeaseToken);

public sealed record ReleaseEditScopeRequest(
    EditScopeKind ScopeKind,
    Guid RecordId,
    ActionActor Actor,
    string OperationKey,
    string LeaseToken);

public sealed class EditScopeVersionConflictException(
    EditScopeKind scopeKind,
    Guid recordId,
    long expectedVersion,
    long actualVersion)
    : InvalidOperationException(
        $"{scopeKind} '{recordId}' is at version {actualVersion}, not expected version {expectedVersion}.")
{
    public EditScopeKind ScopeKind { get; } = scopeKind;
    public Guid RecordId { get; } = recordId;
    public long ExpectedVersion { get; } = expectedVersion;
    public long ActualVersion { get; } = actualVersion;
}

public sealed class EditScopeConflictException(EditScopeKind scopeKind, Guid recordId)
    : InvalidOperationException($"{scopeKind} '{recordId}' is currently being edited by another actor.")
{
    public EditScopeKind ScopeKind { get; } = scopeKind;
    public Guid RecordId { get; } = recordId;
}

public sealed class EditScopeExpiredException(EditScopeKind scopeKind, Guid recordId)
    : InvalidOperationException($"The edit lease for {scopeKind} '{recordId}' is no longer valid.")
{
    public EditScopeKind ScopeKind { get; } = scopeKind;
    public Guid RecordId { get; } = recordId;
}

/// <summary>
/// What <see cref="EditScopeAuthority.RequireClaim"/> lets a claim do: claim a scope nobody holds,
/// resume the caller's own live scope, or take over a colleague's.
/// </summary>
public enum EditScopeClaim
{
    New = 0,
    Resume = 1,
    TakeOver = 2
}

/// <summary>
/// The policy shared by Triage and Image intake edit scopes. Case persistence
/// remains its own owner.
/// </summary>
public static class EditScopeAuthority
{
    public static void RequireActor(EditScopeKind scopeKind, ActionActor actor)
    {
        var right = scopeKind switch
        {
            EditScopeKind.Triage or EditScopeKind.ImageIntake => StaffAccessRight.PerformCasework,
            _ => throw new ArgumentOutOfRangeException(nameof(scopeKind))
        };
        StaffAuthorization.Require(actor, right);
    }

    public static readonly TimeSpan Duration = CaseEditAuthority.LeaseDuration;

    public static readonly TimeSpan HeartbeatInterval = CaseEditAuthority.HeartbeatInterval;

    public static bool IsHeld(DateTimeOffset? expiresAtUtc, DateTimeOffset nowUtc) =>
        CaseEditAuthority.IsHeld(expiresAtUtc, nowUtc);

    public static bool IsHolder(
        ActorKind? retainedHolderKind,
        string? retainedHolder,
        ActionActor actor) =>
        CaseEditAuthority.IsHolder(retainedHolderKind, retainedHolder, actor);

    /// <summary>
    /// The Case rule for both: a scope is claimed at the record's current
    /// version, and a claim or a write under the scope is refused only when it expects a version
    /// newer than the one the record or the scope stands at
    /// (<see cref="CaseEditAuthority.RequireVersionUnderLease"/>). An older expectation is not the
    /// scope's refusal; a record store's own version check on its write is its own.
    /// </summary>
    public static void RequireVersion(
        EditScopeKind scopeKind,
        Guid recordId,
        long currentVersion,
        long expectedVersion)
    {
        if (expectedVersion > currentVersion)
        {
            throw new EditScopeVersionConflictException(
                scopeKind, recordId, expectedVersion, currentVersion);
        }
    }

    /// <summary>
    /// <see cref="RequireVersion"/> for a write under the scope, by the Case rule for a holder's
    /// window their connector has written past (<see cref="CaseEditAuthority.RequireWriteVersion"/>).
    /// </summary>
    public static void RequireWriteVersion(
        EditScopeKind scopeKind,
        Guid recordId,
        long currentVersion,
        long expectedVersion,
        ActionActor actor,
        long? connectorVersion)
    {
        RequireVersion(scopeKind, recordId, currentVersion, expectedVersion);
        if (CaseEditAuthority.IsBehindConnector(expectedVersion, actor, connectorVersion))
        {
            throw new EditScopeVersionConflictException(
                scopeKind, recordId, expectedVersion, currentVersion);
        }
    }

    /// <summary>
    /// What a claim on a record scope does, by the Case rules. A scope that is not held is claimed
    /// afresh. A live scope refuses every claim that does not ask to take it over, the holder's own
    /// one-off claim included, so a one-off command never ends the holder's open window. Asked, the
    /// staff holder's own live scope resumes with the same token and nothing recorded,
    /// (<see cref="CaseEditAuthority.CanResume"/>), and a colleague's is taken
    /// over where <see cref="CaseEditAuthority.CanTakeOver"/> (an Image Intake record, with the
    /// <paramref name="request"/> its scope retains) or <see cref="CaseEditAuthority.CanTakeOverRecordScope"/>
    /// (a Triage Case) allows it: the Automation Actor never takes over an Automation holder, itself
    /// included, and a holder whose kind was never recorded is taken over by nobody.
    /// </summary>
    public static EditScopeClaim RequireClaim(
        EditScopeKind scopeKind,
        Guid recordId,
        ActionActor actor,
        bool takeOver,
        ActorKind? retainedHolderKind,
        string? retainedHolder,
        DateTimeOffset? expiresAtUtc,
        DateTimeOffset nowUtc,
        CaseEditRequestSnapshot? request = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!IsHeld(expiresAtUtc, nowUtc))
        {
            return EditScopeClaim.New;
        }

        if (takeOver)
        {
            if (CaseEditAuthority.CanResume(retainedHolderKind, retainedHolder, expiresAtUtc, actor, nowUtc))
            {
                return EditScopeClaim.Resume;
            }

            if (!IsHolder(retainedHolderKind, retainedHolder, actor)
                && (scopeKind == EditScopeKind.ImageIntake
                    ? CaseEditAuthority.CanTakeOver(
                        retainedHolderKind, retainedHolder, expiresAtUtc, actor, request, nowUtc)
                    : CaseEditAuthority.CanTakeOverRecordScope(retainedHolderKind, actor)))
            {
                return EditScopeClaim.TakeOver;
            }
        }

        throw new EditScopeConflictException(scopeKind, recordId);
    }

    /// <summary>
    /// A claim replayed with the operation key and details of the claim that issued the retained
    /// scope returns that scope's token, for a record scope as for a Case,
    /// while the scope is still live: a lapsed one is expired, as a lapsed Case lease's replay is.
    /// The retained scope is the replayed claimant's, since that claim made it.
    /// </summary>
    public static void RequireReplay(
        EditScopeKind scopeKind,
        Guid recordId,
        ActionActor actor,
        ActorKind? retainedHolderKind,
        string? retainedHolder,
        DateTimeOffset? expiresAtUtc,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!IsHeld(expiresAtUtc, nowUtc))
        {
            throw new EditScopeExpiredException(scopeKind, recordId);
        }

        if (!IsHolder(retainedHolderKind, retainedHolder, actor))
        {
            throw new EditScopeConflictException(scopeKind, recordId);
        }
    }

    /// <summary>
    /// Refuses a heartbeat, release or write that does not present the scope its actor holds, by
    /// the Case rule (<see cref="CaseEditAuthority.RequireLease"/>). No retained scope, or a
    /// presented token that is missing or not an issued token's length, is expired. A live scope
    /// held by another actor, or whose retained hash the presented token does not match, is a
    /// conflict. A holder whose scope lapsed but whose token still matches carries on, staff or
    /// the Automation Actor alike: nobody claimed the record since; a
    /// lapsed scope that is not the presenter's, or whose token does not match, is expired.
    /// Infrastructure supplies the retained material and the fixed-time comparison, which is asked
    /// only once the holder has been matched; the refusal order is business policy and lives here.
    /// </summary>
    public static void RequireScope(
        EditScopeKind scopeKind,
        Guid recordId,
        ActionActor actor,
        string? presentedLeaseToken,
        ActorKind? retainedHolderKind,
        string? retainedHolder,
        DateTimeOffset? expiresAtUtc,
        Func<string, bool> presentedTokenMatchesRetainedHash,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(presentedTokenMatchesRetainedHash);
        if (string.IsNullOrWhiteSpace(retainedHolder)
            || string.IsNullOrWhiteSpace(presentedLeaseToken)
            || presentedLeaseToken.Length != CaseEditAuthority.LeaseTokenLength)
        {
            throw new EditScopeExpiredException(scopeKind, recordId);
        }

        var proven = IsHolder(retainedHolderKind, retainedHolder, actor)
            && presentedTokenMatchesRetainedHash(presentedLeaseToken);
        if (proven)
        {
            return;
        }

        if (IsHeld(expiresAtUtc, nowUtc))
        {
            throw new EditScopeConflictException(scopeKind, recordId);
        }

        throw new EditScopeExpiredException(scopeKind, recordId);
    }
}

/// <summary>
/// Asks the member of staff who holds an Image Intake record's edit scope to hand it over, as
/// <see cref="RaiseCaseEditRequestRequest"/> does for a Case. The request, its answers, its
/// outcomes and its refusals are the Case's (<see cref="CaseEditRequestSnapshot"/>,
/// <see cref="CaseEditRequestAnswer"/>, <see cref="CaseEditRequestOutcome"/>,
/// <see cref="CaseEditRequestRefusal"/>), so one flow serves every record that offers Take over.
/// </summary>
public sealed record RaiseEditScopeRequestRequest(
    EditScopeKind ScopeKind,
    Guid RecordId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey);

public sealed record EditScopeRequestRaised(
    CaseEditRequestOutcome Outcome,
    CaseEditRequestSnapshot? Request,
    EditScopeLease? Lease);

/// <summary>
/// The holder's answer to a request, proven by the holder's own scope token from any of their
/// windows; a withdrawal is the requester's and carries no token.
/// </summary>
public sealed record AnswerEditScopeRequestRequest(
    EditScopeKind ScopeKind,
    Guid RecordId,
    ActionActor Actor,
    Guid RequestId,
    CaseEditRequestAnswer Answer,
    string? LeaseToken);

/// <summary>
/// A record scope's holder and request facts as a page or the Automation Actor's waiting call
/// reads them (<see cref="CaseEditRequestView"/> for a Case). <see cref="Stamp"/> changes whenever
/// anything the reader acts on changes. <see cref="OwnLease"/> is the caller's own live scope when
/// the caller is the holder, so a requester whose request was accepted learns its token from the
/// same read; it is never another holder's.
/// </summary>
public sealed record EditScopeRequestView(
    string Stamp,
    long Version,
    ActorKind? HolderKind,
    string? Holder,
    bool HolderIsLive,
    DateTimeOffset? ExpiresAtUtc,
    CaseEditRequestSnapshot? Request,
    bool RequestIsPending,
    EditScopeLease? OwnLease);

public sealed class EditScopeRequestRefusedException(
    EditScopeKind scopeKind,
    Guid recordId,
    CaseEditRequestRefusal refusal)
    : InvalidOperationException(refusal switch
    {
        CaseEditRequestRefusal.AlreadyAsked => $"Another editor has already asked to edit {scopeKind} '{recordId}'.",
        CaseEditRequestRefusal.Declined => $"The request to edit {scopeKind} '{recordId}' was declined.",
        _ => $"The request to edit {scopeKind} '{recordId}' was not answered."
    })
{
    public EditScopeKind ScopeKind { get; } = scopeKind;
    public Guid RecordId { get; } = recordId;
    public CaseEditRequestRefusal Refusal { get; } = refusal;
}

/// <summary>
/// The request flow of an Image Intake record's edit scope, the Case lease's flow
/// (<see cref="ILeaseCaseForEdit"/>) over the record. Only an Image Intake scope takes requests: a
/// Triage Case's scope is held for one save and is never asked for.
/// </summary>
public interface IEditScopeRequests
{
    Task<EditScopeRequestRaised> RaiseRequestAsync(
        RaiseEditScopeRequestRequest request,
        CancellationToken cancellationToken);

    Task AnswerRequestAsync(
        AnswerEditScopeRequestRequest request,
        CancellationToken cancellationToken);

    Task<EditScopeRequestView> ReadRequestAsync(
        EditScopeKind scopeKind,
        Guid recordId,
        ActionActor actor,
        CancellationToken cancellationToken);
}

/// <summary>
/// The long poll behind the Image Intake page and the Automation Actor's waiting call, the Case's
/// (<see cref="CaseEditRequestWatch"/>) over a record scope: it answers at once when the scope or
/// its request differs from what the caller last saw, and otherwise holds until the next change,
/// until a pending request's answer window closes, or until the hold runs out. The record's
/// identity wakes it on <see cref="ICaseEditSignal"/>, as a Case's does.
/// </summary>
public sealed class EditScopeRequestWatch(
    IEditScopeRequests requests,
    ICaseEditSignal signal,
    TimeProvider timeProvider)
{
    private readonly IEditScopeRequests _requests =
        requests ?? throw new ArgumentNullException(nameof(requests));
    private readonly ICaseEditSignal _signal =
        signal ?? throw new ArgumentNullException(nameof(signal));
    private readonly TimeProvider _timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public async Task<EditScopeRequestView> WaitAsync(
        EditScopeKind scopeKind,
        Guid recordId,
        ActionActor actor,
        string? knownStamp,
        TimeSpan hold,
        CancellationToken cancellationToken)
    {
        if (recordId == Guid.Empty)
        {
            throw new ArgumentException("A record identifier is required.", nameof(recordId));
        }
        ArgumentNullException.ThrowIfNull(actor);
        if (hold < TimeSpan.Zero || hold > CaseEditRequestWatch.MaximumHold)
        {
            throw new ArgumentOutOfRangeException(
                nameof(hold), $"The hold must be between zero and {CaseEditRequestWatch.MaximumHold}.");
        }

        // The wake-up is taken before the read, so a change that lands between them is not slept through.
        var wake = _signal.NextAsync(recordId, cancellationToken);
        var view = await _requests.ReadRequestAsync(scopeKind, recordId, actor, cancellationToken);
        if (knownStamp is null || !string.Equals(view.Stamp, knownStamp, StringComparison.Ordinal))
        {
            return view;
        }

        var wait = hold;
        if (view.Request is { Answer: null } request && view.RequestIsPending)
        {
            var untilWindowCloses =
                request.RequestedAtUtc + CaseEditAuthority.RequestAnswerWindow - _timeProvider.GetUtcNow();
            if (untilWindowCloses < wait)
            {
                wait = untilWindowCloses < TimeSpan.Zero ? TimeSpan.Zero : untilWindowCloses;
            }
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.WhenAny(wake, Task.Delay(wait, _timeProvider, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
        }

        return await _requests.ReadRequestAsync(scopeKind, recordId, actor, cancellationToken);
    }
}

public interface IEditScopeLeases
{
    Task<EditScopeSnapshot?> GetActiveAsync(
        EditScopeKind scopeKind,
        Guid recordId,
        ActionActor actor,
        CancellationToken cancellationToken);

    Task<EditScopeLease> ClaimAsync(
        ClaimEditScopeRequest request,
        CancellationToken cancellationToken);

    Task<EditScopeLease> HeartbeatAsync(
        HeartbeatEditScopeRequest request,
        CancellationToken cancellationToken);

    Task ReleaseAsync(
        ReleaseEditScopeRequest request,
        CancellationToken cancellationToken);
}
