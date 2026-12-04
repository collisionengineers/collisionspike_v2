using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;

namespace Pegasus.Core.Workflow;

/// <summary>
/// The editable state of an accepted case. Terminal outcomes are states rather than a
/// generic "closed" flag so that projections and history cannot lose the selected outcome.
/// </summary>
public enum CaseLifecycleState
{
    NotReady,
    Held,
    Review,
    ReportPreparation,
    /// <summary>
    /// The report has been sent: the Case's last stage, still editable. A query
    /// is a record on the Case, not a state (operator, 11 October 2026).
    /// </summary>
    ReportSent,
    PrincipalCancelled,
    CollisionEngineersRejected,
    CreatedInError,
    SourceEmailUnlinked
}

public enum CaseClosureOutcome
{
    PrincipalCancelled,
    CollisionEngineersRejected,
    CreatedInError,
    SourceEmailUnlinked
}

public enum CaseReopenDestination
{
    NotReady,
    Review,
    ReportPreparation,
    ReportSent
}

/// <summary>Where a Case query came from: a tagged e-mail or a staff member's log.</summary>
public enum CaseQuerySource
{
    Mail,
    Staff
}

/// <summary>How a staff-logged query reached the office (operator, 11 October 2026).</summary>
public enum CaseQueryChannel
{
    Email,
    Phone,
    WhatsApp,
    Other
}

/// <summary>
/// How an open query closed: resolved by staff, Automation or a flagged reply,
/// or withdrawn because its e-mail was untagged or unlinked before any resolution.
/// </summary>
public enum CaseQueryClosure
{
    Resolved,
    Withdrawn
}

/// <summary>
/// The office's workflow settings. The five target-day values give every kind of
/// Work Centre work a due instant: an item is due that many calendar days after
/// its event, at midnight Europe/London, so a target of 0 means "by the end of
/// the day it happened". Working days are not modelled anywhere.
/// </summary>
public sealed record CaseWorkflowConfiguration(
    string PolicyKey,
    int PolicyVersion)
{
    public const int MinimumChaseIntervalDays = 1;
    public const int MaximumChaseIntervalDays = 365;
    public const int MinimumTargetDays = 0;
    public const int MaximumTargetDays = 365;

    public bool RequireInstructions { get; init; } = true;
    public bool RequireImages { get; init; } = true;
    public int ChaseIntervalDays { get; init; } = 7;

    /// <summary>
    /// A Principal's own requirements, when it has any
    /// (<see cref="ForPrincipal"/>); null is the office's standard, and the
    /// standard reads exactly as it always has.
    /// </summary>
    public PrincipalReviewRequirements? Principal { get; init; }

    /// <summary>What a policy key carries when a Principal's own requirements made it.</summary>
    public const string PrincipalKeyMarker = "+p:";

    /// <summary>
    /// Whether a recorded policy key is one a Principal's own requirements
    /// made: the evidence that a Case was admitted under them.
    /// </summary>
    public static bool IsPrincipalPolicyKey(string? policyKey) =>
        policyKey?.Contains(PrincipalKeyMarker, StringComparison.Ordinal) == true;

    /// <summary>
    /// The configuration a Case of a Principal with <paramref name="workflow"/>
    /// is judged by: the office's, with the Principal's requirements laid over
    /// it. A Principal with no requirements of its own gets this one unchanged,
    /// policy identity included. One with requirements gets its own identity,
    /// the office's key with a digest of those requirements alone, so a change
    /// to its rules never reads as a change to readiness.
    /// </summary>
    public CaseWorkflowConfiguration ForPrincipal(PrincipalWorkflow workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        if (workflow.Requirements.Count == 0)
        {
            return this;
        }

        var requirements = PrincipalReviewRequirements.From(workflow);
        return this with
        {
            PolicyKey = $"{PolicyKey}{PrincipalKeyMarker}{requirements.Digest}",
            RequireInstructions = workflow.SettingFor(PrincipalRequirement.Instructions) switch
            {
                PrincipalRequirementSetting.Required => true,
                PrincipalRequirementSetting.NotRequired => false,
                _ => RequireInstructions
            },
            RequireImages = workflow.SettingFor(PrincipalRequirement.Images) switch
            {
                PrincipalRequirementSetting.Required => true,
                PrincipalRequirementSetting.NotRequired => false,
                _ => RequireImages
            },
            Principal = requirements
        };
    }

    /// <summary>An Unidentified item is due this many days after it was received.</summary>
    public int UnidentifiedTargetDays { get; init; }

    /// <summary>A Triage record without a finding is due this many days after it opened.</summary>
    public int TriageTargetDays { get; init; } = 1;

    /// <summary>
    /// A held Case is due this many days after the hold was placed, unless the hold
    /// carries its own review date.
    /// </summary>
    public int HeldTargetDays { get; init; } = 7;

    /// <summary>A Case in Review, with or without an engineer, is due this many days after it entered Review.</summary>
    public int ReviewTargetDays { get; init; } = 1;

    /// <summary>An AI job in Draft ready is due this many days after the draft was written.</summary>
    public int AiDraftTargetDays { get; init; } = 1;

    /// <summary>How many days a message not linked to a Case is kept (1 to 14).</summary>
    public int WhatsAppRetentionDays { get; init; } = Pegasus.Core.WhatsApp.WhatsAppRetention.DefaultDays;

    /// <summary>Whether photos from chats linked to a contact are received into Image Intake.</summary>
    public bool WhatsAppAutoIngestLinkedChatImages { get; init; } = true;

    /// <summary>The mode Send a photo link starts on.</summary>
    public Pegasus.Core.PhotoCapture.PhotoCaptureMode PhotoLinkStartMode { get; init; } =
        Pegasus.Core.PhotoCapture.PhotoCaptureMode.Guided;

    /// <summary>Whether Send starts with Live camera only on.</summary>
    public bool PhotoLinkStartLiveCameraOnly { get; init; } = true;

    /// <summary>Whether Send starts with full-size originals on.</summary>
    public bool PhotoLinkStartOriginals { get; init; } = true;

    // Held as text so two configurations with the same lifetimes are equal:
    // a record compares a list by reference, and this one is compared by value.
    private readonly string _photoLinkLifetimesOffered =
        FormatLifetimes(Pegasus.Core.PhotoCapture.CaptureLimits.LifetimeDays);

    /// <summary>
    /// The lifetimes Send offers, in days, from 3, 7 and 14; Extend and
    /// a contact's link defaults keep all three.
    /// </summary>
    public IReadOnlyList<int> PhotoLinkLifetimesOffered
    {
        get => [.. _photoLinkLifetimesOffered
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(day => int.Parse(day, System.Globalization.CultureInfo.InvariantCulture))];
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _photoLinkLifetimesOffered = FormatLifetimes(value);
        }
    }

    private static string FormatLifetimes(IEnumerable<int> days) =>
        string.Join(',', days.Select(day => day.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>The offered lifetime Send starts selected.</summary>
    public int PhotoLinkDefaultLifetimeDays { get; init; } =
        Pegasus.Core.PhotoCapture.CaptureLimits.DefaultLifetimeDays;

    /// <summary>
    /// The Case requirement a Case with no mileage names on its way into
    /// Review, on every route.
    /// </summary>
    public const string VehicleMileageRequirement = "Vehicle mileage";

    /// <summary>
    /// The Case requirement a Not ready Case with no registration names, and
    /// which holds it there even when its mileage is recorded.
    /// </summary>
    public const string VehicleRegistrationRequirement = "Vehicle registration";

    /// <summary>
    /// The Case requirement a Garage authorisation and invoice Audit names on
    /// its way into Review until a confirmed External estimate is filed.
    /// </summary>
    public const string ExternalEstimateRequirement = "External estimate";

    /// <param name="facts">The Case's stored instruction and image facts.</param>
    /// <param name="vehicleGate">
    /// The Case's vehicle gate (<see cref="CaseCompletenessPolicy.VehicleGate"/>).
    /// It is not configuration: no registration or no mileage keeps a Case
    /// Not ready whatever the required items are.
    /// </param>
    public IReadOnlyList<string> MissingRequirements(CaseCompleteness facts, CaseVehicleGate vehicleGate)
    {
        ArgumentNullException.ThrowIfNull(facts);
        List<string> missing = [];
        if (RequireInstructions && !InstructionsPass(facts))
        {
            missing.Add("Instructions");
        }
        else
        {
            // While the instruction is incomplete its row already names the
            // registration and the mileage among its missing items. They are
            // named in the order they are asked for.
            if (!vehicleGate.RegistrationRecorded) missing.Add(VehicleRegistrationRequirement);
            if (!vehicleGate.MileageRecorded) missing.Add(VehicleMileageRequirement);
        }
        if (RequireImages && !facts.ImagesComplete) missing.Add("Images");
        if (Principal is { } principal)
        {
            // An extra is judged on the Case's current facts: nothing is latched.
            if (principal.RequireInspectionDate && facts.Current?.InspectionDateRecorded != true)
            {
                missing.Add(InspectionDateRequirement);
            }
            if (principal.RequireInHireTold && facts.Current?.InHireTold != true)
            {
                missing.Add(InHireRequirement);
            }
        }
        // Not configuration: it belongs to the Case's Audit workflow.
        if (!vehicleGate.ExternalEstimateFiled) missing.Add(ExternalEstimateRequirement);
        return missing;
    }

    /// <summary>The requirement a Principal's required Inspection date names; the field's own label.</summary>
    public const string InspectionDateRequirement = "Inspection date";

    /// <summary>The requirement a Principal's required In hire names; the field's own label.</summary>
    public const string InHireRequirement = "In hire";

    /// <summary>
    /// The instruction part of the gate. The standard reads the stored latch
    /// alone. A Principal that relaxes items also passes a Case whose current
    /// facts answer every item it still asks for; the latch itself is never
    /// set to satisfy a waiver.
    /// </summary>
    private bool InstructionsPass(CaseCompleteness facts) =>
        facts.InstructionComplete
        || (Principal is { WaivedFields.Count: > 0 } principal
            && facts.Current is { } current
            && current.MissingInstructionFields.All(principal.WaivedFields.Contains));
}

public interface ICaseWorkflowConfiguration
{
    Task<CaseWorkflowConfiguration> GetCurrentAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The codes of the Principals with requirements of their own. A Case of
    /// one of them already in Review keeps the admission it was given, so it
    /// is ready for an Engineer whatever the office's switches say. None
    /// where the reader knows of no Principal workflow.
    /// </summary>
    Task<IReadOnlySet<string>> GetPrincipalsWithOwnRequirementsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));

    /// <summary>
    /// The Cases among <paramref name="caseIds"/> admitted to Review under
    /// their Principal's own requirements, as their recorded policy says:
    /// they keep that admission after the Principal returns to the standard.
    /// None where the reader knows of no Principal workflow.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetAdmittedUnderOwnRequirementsAsync(
        IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
}

/// <summary>
/// A human approval of one immutable report artifact. It does not claim the report was sent.
/// </summary>
public sealed record ReportApprovalEvidence(
    Guid ApprovalId,
    string ArtifactIdentity,
    string ArtifactSha256,
    ActionActor ApprovedBy,
    DateTimeOffset ApprovedAtUtc);

/// <summary>
/// Caller-supplied identity of the immutable report artifact being approved. The approving
/// actor and approval time are assigned by the authenticated mutation boundary.
/// </summary>
public sealed record ReportApprovalSubmission(
    Guid ApprovalId,
    string ArtifactIdentity,
    string ArtifactSha256);

/// <summary>
/// Exact retained approved-mailbox Sent evidence. A caller cannot substitute a draft,
/// manual assertion, queue result, prepared text, or a report file for this evidence.
/// </summary>
public sealed record ApprovedMailboxReportSentEvidence(
    Guid EvidenceId,
    string MailboxIdentity,
    string SentFolderIdentity,
    string ImmutableItemIdentity,
    string InternetMessageIdentity,
    string ConversationIdentity,
    string ReplyChainIdentity,
    string SourceOccurrenceIdentity,
    string SourceSha256,
    string MimeSha256,
    DateTimeOffset SentAtUtc,
    DateTimeOffset DiscoveredAtUtc,
    ActionActor DiscoveredBy,
    DateTimeOffset LinkedAtUtc,
    ActionActor LinkedBy);

public sealed record CaseWorkflowRecord(
    Guid CaseId,
    CaseIdentity Identity,
    CaseLifecycleState State,
    Guid? AssignedEngineerId,
    ReportApprovalEvidence? ReportApproval,
    ApprovedMailboxReportSentEvidence? ReportSentEvidence,
    CaseDueWork? DueWork,
    CaseClosureOutcome? ClosureOutcome,
    Guid? OriginalCaseId,
    Guid? ReplacementCaseId,
    long Version)
{
    public CaseArchive? Archive { get; init; }

    public Guid? SignOffEngineerId { get; init; }

    /// <summary>The Case's type.</summary>
    public CaseType CaseType { get; init; }

    /// <summary>
    /// What a standalone Audit works from, taken from its Principal when the
    /// Case was created; the original engineer's report on every other
    /// Case type.
    /// </summary>
    public AuditWorkflowKind AuditWorkflow { get; init; }

    /// <summary>
    /// When the Engineer marked the garage authorised on a Garage
    /// authorisation and invoice Audit; null until then, and again
    /// after Undo garage authorisation.
    /// </summary>
    public DateTimeOffset? GarageAuthorisedAtUtc { get; init; }

    /// <summary>When the current hold was placed; null unless the Case is Held.</summary>
    public DateTimeOffset? HeldAtUtc { get; init; }

    /// <summary>The hold's optional review date (Europe/London); cleared when the hold is released.</summary>
    public DateOnly? HoldReviewOn { get; init; }

    /// <summary>The reason the current hold was placed with; cleared when the hold is released.</summary>
    public string? HoldReason { get; init; }

    /// <summary>
    /// Whether the current hold waits for the repair invoice, so a confirmed
    /// Repair invoice releases it; false outside Held, and cleared with the hold.
    /// </summary>
    public bool HoldAwaitsRepairInvoice { get; init; }

    /// <summary>
    /// When the Case entered its current lifecycle state, so Review and Held ageing
    /// count from the transition rather than from creation. Null for a workflow
    /// recorded before the moment was kept.
    /// </summary>
    public DateTimeOffset? StateEnteredAtUtc { get; init; }

    /// <summary>
    /// Whether the Case has at least one open query. The one fact every screen,
    /// queue and filter reads for the Query stage; the query records themselves
    /// are the Case's Queries section.
    /// </summary>
    public bool HasOpenQuery { get; init; }
}

public sealed record CaseEditLease(
    Guid CaseId,
    string Token,
    string Holder,
    long Version,
    DateTimeOffset ExpiresAtUtc)
{
    public long Generation { get; init; }
}

public sealed class CaseVersionConflictException(Guid caseId, long expectedVersion, long actualVersion)
    : InvalidOperationException($"Case '{caseId}' is at version {actualVersion}, not expected version {expectedVersion}.")
{
    public Guid CaseId { get; } = caseId;

    public long ExpectedVersion { get; } = expectedVersion;

    public long ActualVersion { get; } = actualVersion;
}

public sealed class CaseEditLeaseConflictException(Guid caseId, long caseVersion)
    : InvalidOperationException($"Case '{caseId}' is currently being edited by another actor.")
{
    public Guid CaseId { get; } = caseId;

    public long CaseVersion { get; } = caseVersion;
}

public sealed class CaseEditLeaseExpiredException(Guid caseId, long caseVersion)
    : InvalidOperationException($"The edit lease for case '{caseId}' is no longer valid.")
{
    public Guid CaseId { get; } = caseId;

    public long CaseVersion { get; } = caseVersion;
}

/// <summary>
/// A Review-gated transition was attempted while the case's own
/// persisted completeness facts say it is not ready. The facts are re-read by
/// the transition store inside its own transaction, so this is never a report
/// of what a client claimed.
/// </summary>
public sealed class CaseReviewReadinessException(Guid caseId)
    : InvalidOperationException(
        $"Case '{caseId}' requires complete instructions and images before Review.")
{
    public Guid CaseId { get; } = caseId;
}

public sealed class CaseOperationConflictException(Guid caseId, string operationKey)
    : InvalidOperationException($"Operation '{operationKey}' was already applied to case '{caseId}' with different inputs.")
{
    public Guid CaseId { get; } = caseId;

    public string OperationKey { get; } = operationKey;
}

/// <summary>
/// A mutation was attempted on a closed case, which is application read-only until an
/// authorized reopen. A designed refusal, not a fault.
/// </summary>
public sealed class CaseTerminalMutationException(Guid caseId)
    : InvalidOperationException(
        $"Closed case '{caseId}' is application read-only until an authorized reopen.")
{
    public Guid CaseId { get; } = caseId;
}

/// <summary>
/// Claims one short-lived edit lease. Within a case, the normalized operation key identifies this
/// exact request, including the expected version and the complete authorized actor identity.
/// </summary>
public sealed record ClaimCaseEditLeaseRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey)
{
    public bool TakeOver { get; init; }
}

/// <summary>
/// Extends the lease the caller already holds, so an open editor is never timed
/// out mid-edit. It carries no operation key and no expected version: a version
/// cannot move under a live lease, because every mutation clears the lease as it
/// commits, so demanding one would only invent a failure the holder cannot fix.
/// </summary>
public sealed record HeartbeatCaseEditLeaseRequest(
    Guid CaseId,
    ActionActor Actor,
    string LeaseToken);

public sealed record ReleaseCaseEditLeaseRequest(
    Guid CaseId,
    ActionActor Actor,
    string OperationKey,
    string LeaseToken);

/// <summary>
/// Asks for the live edit lease the caller already holds. The holder is the staff member, not the
/// window, so any page they open on the case resumes that same lease instead of offering them a
/// takeover of themselves. It carries no token because the caller is proving who they are, not
/// which window they are in.
/// </summary>
public sealed record ResumeCaseEditLeaseRequest(
    Guid CaseId,
    ActionActor Actor);

public abstract record CaseMutationRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken);

public sealed record ChangeCaseStateRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

/// <summary>
/// Places a hold. <paramref name="ReviewOn"/> is the optional Europe/London calendar date
/// the person means to look at the Case again (today or later); when given it is the
/// Work Centre due instant for the held decision, otherwise the Held decision target
/// applies from the moment of the hold. Nothing is sent on that date.
/// </summary>
public sealed record PutCaseOnHoldRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    DateOnly? ReviewOn = null)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

public sealed record ReturnCaseToReviewRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

/// <summary>
/// Mark the garage authorised on a Garage authorisation and invoice Audit.
/// It takes no reason from the caller:
/// the history reason is Core's, so a caller's Reason is replaced.
/// </summary>
public sealed record AuthoriseGarageRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

/// <summary>Take the garage's authorisation back, with a reason.</summary>
public sealed record UndoGarageAuthorisationRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

/// <summary>
/// The store of the garage authorisation milestone. Each act re-reads the
/// Case under its lock and asks <see cref="Pegasus.Core.Lifecycle.GarageAuthorisationPolicy"/>
/// before it changes anything.
/// </summary>
public interface IGarageAuthorisationStore
{
    Task<CaseWorkflowRecord> AuthoriseGarageAsync(
        AuthoriseGarageRequest request,
        CancellationToken cancellationToken);

    Task<CaseWorkflowRecord> UndoGarageAuthorisationAsync(
        UndoGarageAuthorisationRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// Hand a Review or With Engineer Case to an Engineer, or to Unassigned when
/// <see cref="EngineerId"/> is null (#1213). The history reason is Core's, so
/// a caller's <see cref="CaseMutationRequest.Reason"/> is replaced.
/// </summary>
public sealed record AssignCaseEngineerRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    Guid? EngineerId)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

public sealed record RecordCaseReportApprovalRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    ReportApprovalSubmission Approval,
    CaseWorkSelector Work = CaseWorkSelector.Current)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

/// <summary>
/// Links retained Sent evidence to one report. <paramref name="Work"/> is
/// the current work by default; the Inspection (primary) work of a Case that
/// has its Audit links its own evidence without touching the Case's state
/// (operator, 1 October 2026).
/// </summary>
public sealed record LinkReportEvidenceRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    Guid EvidenceId,
    CaseWorkSelector Work = CaseWorkSelector.Current)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

/// <summary>
/// System-worker request to associate retained exact approved-mailbox Sent evidence when
/// the polling policy supplied one unambiguous authoritative Case identity.
/// <paramref name="GenerationId"/> is the report generation the send carried,
/// when the send was Pegasus's own: it names the work the evidence proves.
/// <paramref name="SecondGenerationId"/> is the other work's report the same
/// send carried, if any: the one Sent item proves both works (operator, 12
/// October 2026). It is left out of the request hash while absent.
/// <paramref name="SendOperationId"/> is that send's own operation, whose
/// recorded after-send list becomes the Case's tasks; it too is left out of
/// the request hash while absent.
/// </summary>
public sealed record AutoLinkReportEvidenceRequest(
    Guid CaseId,
    Guid EvidenceId,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    Guid? GenerationId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? SecondGenerationId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? SendOperationId = null);

public enum AutoLinkReportEvidenceDisposition
{
    Linked,
    NotLinked
}

/// <summary>
/// Minimal committed association returned to the Worker without exposing the broader
/// case projection or requiring unrelated Case/Principal reads.
/// </summary>
public sealed record AutoLinkedReportEvidence(
    Guid CaseId,
    Guid EvidenceId,
    CaseLifecycleState State,
    long Version,
    bool OfCurrentWork = true);

/// <summary>
/// A policy denial or a concurrent staff change is a retained, visible non-link rather
/// than an overwrite. Link is present only for the canonical committed/replayed association.
/// </summary>
public sealed record AutoLinkReportEvidenceResult(
    AutoLinkReportEvidenceDisposition Disposition,
    AutoLinkedReportEvidence? Link,
    string? NotLinkedReasonCode)
{
    /// <summary>
    /// The tasks this link created, in the same transaction, from the after-send
    /// list the delivery froze. Empty when nothing was linked, the send
    /// was not Pegasus's own, the list was empty, or the link replayed.
    /// </summary>
    public IReadOnlyList<CaseTaskRecord> TasksCreated { get; init; } = [];
}

/// <summary>
/// The outcome of staff Mark report sent: the Case's workflow as it now stands and
/// the tasks the link created from the delivery's frozen after-send list.
/// </summary>
public sealed record LinkReportEvidenceResult(
    CaseWorkflowRecord Workflow,
    IReadOnlyList<CaseTaskRecord> TasksCreated);

/// <summary>
/// The outcome of Assign Engineer: the Case's workflow as it now stands, and whether
/// the store answered an operation it had already committed (which tells nobody again).
/// </summary>
public sealed record CaseEngineerAssignment(CaseWorkflowRecord Workflow, bool IsReplay);

public sealed record UnlinkReportEvidenceRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    Guid EvidenceId)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

public sealed record CloseCaseRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    CaseClosureOutcome Outcome)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

public sealed record ReopenCaseRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    CaseReopenDestination? Destination)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

public sealed record ReturnCaseToEngineerRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

/// <summary>
/// Opens one query on a Report sent Case (operator, 27 October 2026). Exactly
/// one of <paramref name="RetainedMessageId"/> and <paramref name="Channel"/>:
/// a linked e-mail, or a query that reached the office outside Pegasus's mail.
/// No edit lease, expected version or reason — a colleague editing the Case
/// does not block it. A new query is Unassigned.
/// </summary>
public sealed record OpenCaseQueryRequest(
    Guid CaseId,
    ActionActor Actor,
    string OperationKey,
    Guid? RetainedMessageId,
    CaseQueryChannel? Channel,
    string? Details);

/// <summary>
/// Marks one query done, or reopens one Done query. No edit lease, expected
/// version or reason (operator, 27 October 2026).
/// </summary>
public sealed record CaseQueryActRequest(
    Guid QueryId,
    ActionActor Actor,
    string OperationKey);

/// <summary>
/// Assigns one open query, or sets it Unassigned when
/// <paramref name="AssigneeStaffId"/> is null. Taking it posts the actor's own
/// staff id. No edit lease, expected version or reason.
/// </summary>
public sealed record AssignCaseQueryRequest(
    Guid QueryId,
    ActionActor Actor,
    string OperationKey,
    Guid? AssigneeStaffId);

public interface ICaseWorkflowQueries
{
    Task<CaseWorkflowRecord?> GetAsync(Guid caseId, CancellationToken cancellationToken);

    /// <summary>
    /// The assigned engineer of each listed Case, in one read. A Case with no
    /// workflow is absent; a Case with no engineer maps to <see langword="null"/>.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, Guid?>> GetAssignedEngineersAsync(
        IReadOnlyCollection<Guid> caseIds,
        CancellationToken cancellationToken);

    Task<bool> HasOperationAsync(Guid caseId, string operationKey, CancellationToken cancellationToken);
}

/// <summary>
/// Atomic persistence boundary for case edit leases. An exact claim replay returns the
/// same opaque token and expiry, and an exact release replay returns success, before mutable-state,
/// version, ownership, or expiry preconditions are evaluated. Reusing an operation key with
/// different request material fails with <see cref="CaseOperationConflictException"/>.
/// Actor authorization always precedes replay recovery.
/// </summary>
public interface ILeaseCaseForEdit
{
    Task<CaseEditLease> ClaimAsync(ClaimCaseEditLeaseRequest request, CancellationToken cancellationToken);

    Task<CaseEditLease> HeartbeatAsync(
        HeartbeatCaseEditLeaseRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the caller's own live lease, with the same token and its expiry renewed as a
    /// heartbeat renews it, or null when the caller does not hold a live lease on the case. Like a
    /// heartbeat it records no operation and no history.
    /// </summary>
    Task<CaseEditLease?> ResumeAsync(
        ResumeCaseEditLeaseRequest request,
        CancellationToken cancellationToken);

    Task ReleaseAsync(ReleaseCaseEditLeaseRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Asks the member of staff holding the lease to hand it over. One request
    /// stands per Case: another editor's pending request refuses the call with
    /// <see cref="CaseEditRequestRefusedException"/>, and the caller's own request sent again
    /// answers its current state. A free lease, the caller's own lease and an Automation-held
    /// lease are answered without a request, as <see cref="CaseEditRequestOutcome"/> says. A
    /// request is telemetry, not history.
    /// </summary>
    Task<CaseEditRequestRaised> RaiseRequestAsync(
        RaiseCaseEditRequestRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Answers the request. Accept hands the lease to the requester in the same transaction: a
    /// new token under the requester, the holder's edit session ended, one history line under the
    /// takeover event type. Decline and Withdraw only record the answer. An answer to a request
    /// that no longer stands, or one not addressed to the caller, is refused with
    /// <see cref="CaseEditLeaseExpiredException"/>.
    /// </summary>
    Task AnswerRequestAsync(
        AnswerCaseEditRequestRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// The Case's lease and request facts for a waiting page or call: one read, no lock, no write.
    /// </summary>
    Task<CaseEditRequestView> ReadRequestAsync(
        Guid caseId,
        ActionActor actor,
        CancellationToken cancellationToken);
}

/// <summary>
/// The Automation kill switch: the client registration's grant change, Stop's release of
/// every Case lease and Triage or Image Intake scope Automation holds, live or lapsed, and the
/// permanent history row commit together or not at all. The store locks the registration row and
/// reads its enabled state under that lock; <c>changeGrant</c> is the caller's change to the
/// registration, made on the same unit of work, and runs only when the state differs.
/// </summary>
public interface IAutomationSwitchStore
{
    Task<AutomationSwitchOutcome> SetAsync(
        AutomationSwitchCommand command,
        Func<CancellationToken, Task> changeGrant,
        CancellationToken cancellationToken);
}

public sealed record AutomationSwitchCommand(
    string ClientId,
    bool Enabled,
    ActionActor Actor,
    string? Reason,
    string OperationKey);

/// <summary>Whether the switch changed, and on Stop what was released.</summary>
public sealed record AutomationSwitchOutcome(bool Changed, AutomationLeasesReleased? Released);

public sealed record AutomationLeasesReleased(IReadOnlyList<Guid> CaseIds, int EditScopes);

/// <summary>
/// Persistence port for all case workflow mutations. Each operation is one atomic transaction:
/// optimistic-version and lease checks, case/due-work change, exact evidence link where supplied,
/// idempotency, and permanent action history either all commit or all fail.
/// </summary>
public interface ICaseWorkflowStore : ICaseWorkflowQueries, ILeaseCaseForEdit
{
    /// <summary>
    /// Starts the Case's work (Review to With Engineer). The store refuses the state and
    /// the assigned Engineer's eligibility inside its own transaction.
    /// </summary>
    Task<CaseWorkflowRecord> StartWorkAsync(
        CaseMutationRequest request,
        CancellationToken cancellationToken);

    Task<CaseWorkflowRecord> HoldAsync(PutCaseOnHoldRequest request, CancellationToken cancellationToken);

    Task<CaseWorkflowRecord> ReleaseHoldAsync(
        CaseMutationRequest request,
        CancellationToken cancellationToken);

    Task<CaseWorkflowRecord> ReturnToReviewAsync(
        ReturnCaseToReviewRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Hands the Case to the Engineer (or to nobody). The store refuses the state,
    /// reads the Engineer's eligibility and resolves the Sign-off Engineer inside
    /// its own transaction; a replay answers the committed record.
    /// </summary>
    Task<CaseEngineerAssignment> AssignEngineerAsync(
        AssignCaseEngineerRequest request,
        CaseLifecycleState targetState,
        CancellationToken cancellationToken);

    Task<CaseWorkflowRecord> RecordReportApprovalAsync(
        RecordCaseReportApprovalRequest request,
        CancellationToken cancellationToken);

    Task<LinkReportEvidenceResult> LinkReportEvidenceAsync(
        LinkReportEvidenceRequest request,
        CancellationToken cancellationToken);

    Task<CaseWorkflowRecord> UnlinkReportEvidenceAsync(
        UnlinkReportEvidenceRequest request,
        CancellationToken cancellationToken);

    Task<CaseWorkflowRecord> CloseAsync(CloseCaseRequest request, CancellationToken cancellationToken);

    Task<CaseWorkflowRecord> ReopenAsync(ReopenCaseRequest request, CancellationToken cancellationToken);

    Task<CaseWorkflowRecord> ReturnToEngineerAsync(
        ReturnCaseToEngineerRequest request,
        CancellationToken cancellationToken);

    /// <summary>Opens one query and returns its id. A replay of the same operation returns that id.</summary>
    Task<Guid> OpenQueryAsync(
        OpenCaseQueryRequest request,
        CancellationToken cancellationToken);

    /// <summary>Marks one open query done and recomputes the Case's open-query mark.</summary>
    Task<CaseWorkflowRecord> MarkQueryDoneAsync(
        CaseQueryActRequest request,
        CancellationToken cancellationToken);

    /// <summary>Reopens one Done query and sets the Case's open-query mark.</summary>
    Task<CaseWorkflowRecord> ReopenQueryAsync(
        CaseQueryActRequest request,
        CancellationToken cancellationToken);

    /// <summary>Assigns one open query, or sets it Unassigned.</summary>
    Task<CaseWorkflowRecord> AssignQueryAsync(
        AssignCaseQueryRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// Transactional persistence boundary for the system-worker auto-link path. It shares the
/// staff link's evidence and chronology guards without requiring a staff lease; a successful
/// link advances the Case version as system work, and whoever holds the edit lease keeps it.
/// </summary>
public interface IAutoLinkReportEvidenceStore
{
    Task<AutoLinkReportEvidenceResult> TryAutoLinkAsync(
        AutoLinkReportEvidenceRequest request,
        CancellationToken cancellationToken);
}

public interface IPutCaseOnHold
{
    Task<CaseWorkflowRecord> ExecuteAsync(PutCaseOnHoldRequest request, CancellationToken cancellationToken);
}

public interface IAssignCaseEngineer
{
    Task<CaseWorkflowRecord> ExecuteAsync(AssignCaseEngineerRequest request, CancellationToken cancellationToken);
}


public interface IRecordCaseReportApproval
{
    Task<CaseWorkflowRecord> ExecuteAsync(
        RecordCaseReportApprovalRequest request,
        CancellationToken cancellationToken);
}

public interface ILinkReportEvidence
{
    Task<LinkReportEvidenceResult> ExecuteAsync(
        LinkReportEvidenceRequest request,
        CancellationToken cancellationToken);
}

public interface IAutoLinkReportEvidence
{
    Task<AutoLinkReportEvidenceResult> ExecuteAsync(
        AutoLinkReportEvidenceRequest request,
        CancellationToken cancellationToken);
}

public interface IUnlinkReportEvidence
{
    Task<CaseWorkflowRecord> ExecuteAsync(
        UnlinkReportEvidenceRequest request,
        CancellationToken cancellationToken);
}

public interface ICloseCase
{
    Task<CaseWorkflowRecord> ExecuteAsync(CloseCaseRequest request, CancellationToken cancellationToken);
}

public interface IReopenCase
{
    Task<CaseWorkflowRecord> ExecuteAsync(ReopenCaseRequest request, CancellationToken cancellationToken);
}

public interface IOpenCaseQuery
{
    /// <summary>Opens the query and returns its id.</summary>
    Task<Guid> ExecuteAsync(
        OpenCaseQueryRequest request,
        CancellationToken cancellationToken);
}

public interface IMarkCaseQueryDone
{
    Task<CaseWorkflowRecord> ExecuteAsync(
        CaseQueryActRequest request,
        CancellationToken cancellationToken);
}

public interface IReopenCaseQuery
{
    Task<CaseWorkflowRecord> ExecuteAsync(
        CaseQueryActRequest request,
        CancellationToken cancellationToken);
}

public interface IAssignCaseQuery
{
    Task<CaseWorkflowRecord> ExecuteAsync(
        AssignCaseQueryRequest request,
        CancellationToken cancellationToken);
}
