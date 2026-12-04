using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Cases;

public sealed record Principal(
    Guid Id,
    Guid OrganizationId,
    string Code,
    Guid SequenceLineageId,
    Guid? PredecessorId,
    Guid? SuccessorId,
    bool IsActive,
    long Version,
    CaseInspectionMode InspectionMode = CaseInspectionMode.PhysicalAddress,
    PrincipalReportSendingRules? ReportSending = null,
    // The record's "Notes on every Case" (Contacts planning, 13 September): shown
    // read-only on every Case of this Principal, read live from the record and
    // never copied. Null when the record carries none, or when a reader did not
    // load the organisation.
    string? NotesOnEveryCase = null,
    // The agreed fee a new Case of this Principal starts with (5 October 2026).
    decimal DefaultFee = PrincipalDefaultFeePolicy.Standard,
    // What its reports are called; none means the standard names.
    PrincipalReportNames? ReportNames = null,
    // The VAT number its fee notes print; null means the standard number.
    string? FeeNoteVatNumber = null,
    // What its standalone Audits work from; a new Audit takes it at creation.
    AuditWorkflowKind AuditWorkflow = AuditWorkflowKind.OriginalEngineerReport,
    // The invoice Generate report also makes in its own name, and the
    // VAT number and payment terms that invoice prints; null leaves the row out.
    PrincipalInvoiceKind PrincipalInvoice = PrincipalInvoiceKind.None,
    string? InvoiceVatNumber = null,
    string? InvoicePaymentTerms = null,
    // The Outgoing mailbox a report send starts on when no mailbox the
    // instruction e-mail arrived in can send it; staff may change it, as they
    // may any From. Its own setting since 25 November 2026.
    string? SendFromMailbox = null,
    // Whether its reports carry vehicle images; false generates them without.
    // (operator, 6 October 2026). Its own setting since 25 November 2026.
    bool ReportImages = true,
    // Its requirements and rules apart from the standard (operator, 4 December 2026).
    Pegasus.Core.Workflow.PrincipalWorkflow? Workflow = null)
{
    /// <summary>The Principal's workflow; the standard when none was named.</summary>
    public Pegasus.Core.Workflow.PrincipalWorkflow Workflow { get; init; } =
        Workflow ?? Pegasus.Core.Workflow.PrincipalWorkflow.Standard;

    /// <summary>
    /// The Principal's report sending rules (Report Sending SOP v8). Every
    /// Principal has them; one built without naming them has the defaults.
    /// </summary>
    public PrincipalReportSendingRules ReportSending { get; init; } =
        ReportSending ?? PrincipalReportSendingRules.Default;

    /// <summary>What the Principal's reports are called; <see cref="PrincipalReportNames.None"/> when it names none.</summary>
    public PrincipalReportNames ReportNames { get; init; } =
        ReportNames ?? PrincipalReportNames.None;
}

public enum CaseType
{
    Inspection,
    Audit,
    InspectionAndAudit,
    Triage
}

public enum AuditAssessment
{
    Repairable,
    TotalLoss
}

public static class AuditAssessmentCode
{
    public static string ToCode(AuditAssessment value) => value switch
    {
        AuditAssessment.Repairable => "repairable",
        AuditAssessment.TotalLoss => "total_loss",
        _ => throw new InvalidOperationException($"Unknown AuditAssessment value '{(int)value}'.")
    };

    public static AuditAssessment Parse(string value) => value switch
    {
        "repairable" => AuditAssessment.Repairable,
        "total_loss" => AuditAssessment.TotalLoss,
        _ => throw new InvalidDataException($"Unknown persisted Audit assessment '{value}'.")
    };
}

/// <summary>
/// The shape of a principal code on its way into an allocation.
/// </summary>
/// <remarks>
/// This replaced <c>QdosAlphaCaseActivationPolicy.RequireActivatedPrincipal</c>,
/// which refused every principal but <c>QDOS</c>. Nothing about the business
/// asked for that: allocation fails closed on a principal that does not exist
/// or is not active, and the acceptance transaction already establishes both
/// against the principal record. The activation check was a second, blunter
/// rule sitting in front of the real one, and it made a correctly registered
/// principal unusable.
///
/// What remains is the shape a code must have to be looked up at all.
/// Document identification belongs to the registered principal policies;
/// this code-shape check does not identify or activate a principal.
/// </remarks>
public static class CasePrincipalCode
{
    public const int MaximumLength = 20;

    public static string Normalize(string principalCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(principalCode);
        var normalized = principalCode.Trim().ToUpperInvariant();
        if (normalized.Length > MaximumLength)
        {
            throw new ArgumentException(
                $"The principal code must be {MaximumLength} characters or fewer.",
                nameof(principalCode));
        }

        return normalized;
    }
}

public enum CaseInitialState
{
    NotReady,
    Review
}

public enum CaseCustodyState
{
    Pending,
    Confirmed,
    Failed
}

public sealed record CaseCompleteness(
    bool InstructionComplete,
    bool ImagesComplete)
{
    /// <summary>
    /// The Case's current facts, which only a Principal's own requirements
    /// read (<see cref="Pegasus.Core.Workflow.CaseWorkflowConfiguration.Principal"/>);
    /// null where the reader holds none, when only the stored facts count.
    /// A History line of the standard's Case records it not at all.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Pegasus.Core.Workflow.CaseRequirementFacts? Current { get; init; }

    /// <param name="vehicleGate">The Case's vehicle gate (<see cref="CaseCompletenessPolicy.VehicleGate"/>).</param>
    public bool IsReadyForReview(CaseVehicleGate vehicleGate) =>
        InstructionComplete && ImagesComplete && vehicleGate.IsOpen;
}

/// <summary>
/// The two vehicle facts a Case needs on its way into Review, whatever
/// Workflow configuration requires: its mileage on every route and its
/// registration, the one item the automatic route's waiver does not cover.
/// </summary>
/// <param name="RegistrationRecorded">The Case has a registration, or has passed the gate.</param>
/// <param name="MileageRecorded">The Case has a mileage, or has passed the gate.</param>
public readonly record struct CaseVehicleGate(bool RegistrationRecorded, bool MileageRecorded)
{
    /// <summary>
    /// The gate of a Case past Not ready, or of a command that does not state
    /// the vehicle facts because its store reads them.
    /// </summary>
    public static CaseVehicleGate Open => new(true, true);

    /// <summary>
    /// A Garage authorisation and invoice Audit also needs the garage's
    /// estimate, a confirmed External estimate, on its way into Review.
    /// True on every other Case, and once
    /// the Case has passed the gate.
    /// </summary>
    public bool ExternalEstimateFiled { get; init; } = true;

    public bool IsOpen => RegistrationRecorded && MileageRecorded && ExternalEstimateFiled;
}

/// <summary>
/// What a Garage authorisation and invoice Audit holds towards its reports:
/// whether the Case is one, whether its garage is
/// authorised, whether its recorded Outcome waives the authorisation and the
/// invoice (total loss or cash in lieu), whether a confirmed External
/// estimate and a confirmed Repair invoice are filed on it, and whether a
/// send of its initial report has been accepted.
/// </summary>
public readonly record struct CaseGarageFacts(
    bool Applies,
    bool Authorised,
    bool Waived,
    bool ExternalEstimateFiled,
    bool RepairInvoiceFiled,
    bool InitialReportSent = false)
{
    /// <summary>The facts of a Case that is not a Garage authorisation and invoice Audit.</summary>
    public static CaseGarageFacts None => default;
}

public sealed record CaseIdentity(
    Guid CaseId,
    string PrincipalCode,
    int Year,
    int Sequence,
    string Reference,
    string? AuditReference = null);

public sealed record StandaloneAuditEvidence(
    Guid Id,
    Guid IntakeReceiptId,
    Guid OriginalReportAssetId,
    AuditAssessment Assessment,
    Guid ConfirmedByStaffId,
    DateTimeOffset ConfirmedAtUtc,
    string Reason,
    long ReceiptVersion,
    bool IsDuplicate);

public sealed record RecordAutomaticStandaloneAuditEvidenceRequest(
    Guid IntakeReceiptId,
    long ExpectedIntakeVersion,
    Guid OriginalReportAssetId,
    AuditAssessment Assessment);
public sealed class StandaloneAuditEvidenceConflictException(Guid intakeReceiptId)
    : InvalidOperationException(
        $"Standalone Audit evidence for intake receipt '{intakeReceiptId}' was already confirmed with different evidence.")
{
    public Guid IntakeReceiptId { get; } = intakeReceiptId;
}

public interface IRecordAutomaticStandaloneAuditEvidence
{
    Task<StandaloneAuditEvidence> ExecuteAsync(
        RecordAutomaticStandaloneAuditEvidenceRequest request,
        CancellationToken cancellationToken);
}

public interface IStandaloneAuditEvidenceQueries
{
    Task<StandaloneAuditEvidence?> GetForReceiptAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken);
}

public sealed record CaseAcceptanceRequest(
    Guid IntakeReceiptId,
    long ExpectedIntakeVersion,
    ActionActor Actor,
    string OperationKey,
    CaseType CaseType,
    string PrincipalCode,
    CaseCompleteness Completeness,
    CaseCompletenessEvaluation CompletenessEvaluation,
    CaseWorkflowConfiguration WorkflowConfiguration,
    CaseInspectionMode PrincipalInspectionMode,
    Guid? StandaloneAuditEvidenceId = null,
    DateOnly? AcceptedInspectionDeadline = null,
    Guid? AllocationAttemptId = null,
    DateTimeOffset? AllocationCompletedAtUtc = null,
    OriginalReportReading? OriginalReport = null);

/// <summary>
/// What the acceptance transaction committed. <paramref name="VehicleLookupWorkId"/>
/// is the automatic vehicle-lookup work item that same transaction enqueued,
/// present only where the accepted instruction carried one unambiguous
/// registration and lookups are composed; the caller publishes it after the
/// commit so the Worker starts the lookup immediately rather than on the next
/// reconciliation sweep.
/// </summary>
public sealed record CaseAcceptanceOutcome(
    CaseIdentity Identity,
    CaseInitialState InitialState,
    CaseCustodyState CustodyState,
    Guid CustodyWorkId,
    bool IsDuplicate,
    Guid? VehicleLookupWorkId = null);

public sealed class CaseAcceptanceOperationConflictException(
    Guid intakeReceiptId,
    string operationKey)
    : InvalidOperationException(
        $"Intake receipt '{intakeReceiptId}' was already accepted by a different operation or with different inputs.")
{
    public Guid IntakeReceiptId { get; } = intakeReceiptId;

    public string OperationKey { get; } = operationKey;
}

/// <summary>
/// Persists the acceptance transaction. Implementations allocate the principal-lineage/year
/// sequence, create the case and intake link, record history, and enqueue custody as one commit.
/// </summary>
public interface ICaseAcceptanceStore
{
    Task<CaseAcceptanceOutcome> AcceptAsync(
        CaseAcceptanceRequest request,
        CancellationToken cancellationToken);
}

public sealed record CreateLinkedReplacementRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    string ReplacementPrincipalCode)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

public interface ICreateLinkedReplacement
{
    Task<CaseAcceptanceOutcome> ExecuteAsync(
        CreateLinkedReplacementRequest request,
        CancellationToken cancellationToken);
}
public interface ILinkedCaseReplacementStore
{
    /// <summary>
    /// The original's open tasks are cancelled with the correction's reason in the same commit
    /// that closes it as Created in error (operator, 16 October 2026).
    /// </summary>
    Task<CaseAcceptanceOutcome> CreateAsync(
        CreateLinkedReplacementRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="IntakeSourceChannel.PrincipalApi"/> when the Case's origin intake receipt came
    /// through the Principal API, else null. Correct principal reads it to refuse such a Case.
    /// </summary>
    Task<IntakeSourceChannel?> GetOriginChannelAsync(
        Guid caseId,
        CancellationToken cancellationToken);
}


/// <summary>
/// Change an existing principal's report settings: whether its reports carry
/// vehicle images and what they are called. The default fee, the
/// default inspection location, the Send from mailbox and the notes shown on
/// every Case belong to the contact and its Save.
/// </summary>
public sealed record UpdatePrincipalReportSettingsRequest(
    Guid PrincipalId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string? Reason,
    bool ReportImages,
    long ExpectedContactVersion,
    PrincipalReportNames? ReportNames = null,
    string? FeeNoteVatNumber = null,
    AuditWorkflowKind AuditWorkflow = AuditWorkflowKind.OriginalEngineerReport,
    PrincipalInvoiceKind PrincipalInvoice = PrincipalInvoiceKind.None,
    string? InvoiceVatNumber = null,
    string? InvoicePaymentTerms = null);

public sealed record ReplacePrincipalRequest(
    Guid PrincipalId,
    long ExpectedVersion,
    string SuccessorCode,
    ActionActor Actor,
    string OperationKey,
    string? Reason,
    long ExpectedContactVersion);

/// <summary>
/// Replace a principal's report sending rules with the ones an administrator
/// entered.
/// </summary>
public sealed record UpdatePrincipalReportSendingRequest(
    Guid PrincipalId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    PrincipalReportSendingRules Rules,
    long ExpectedContactVersion);

/// <summary>Replace a Principal's workflow (its requirements and rules) in place.</summary>
public sealed record UpdatePrincipalWorkflowRequest(
    Guid PrincipalId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    Pegasus.Core.Workflow.PrincipalWorkflow Workflow,
    long ExpectedContactVersion);

public interface IUpdatePrincipalWorkflow
{
    Task<Principal> ExecuteAsync(
        UpdatePrincipalWorkflowRequest request,
        CancellationToken cancellationToken);
}

public interface IUpdatePrincipalReportSending
{
    Task<Principal> ExecuteAsync(
        UpdatePrincipalReportSendingRequest request,
        CancellationToken cancellationToken);
}

public interface IReplacePrincipal
{
    Task<Principal> ExecuteAsync(ReplacePrincipalRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Change a principal's report settings without replacing it.
/// </summary>
public interface IUpdatePrincipalReportSettings
{
    Task<Principal> ExecuteAsync(
        UpdatePrincipalReportSettingsRequest request,
        CancellationToken cancellationToken);
}
