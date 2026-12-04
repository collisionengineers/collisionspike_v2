using Pegasus.Core.Address;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Cases;

public enum CaseDataValueKind
{
    Fact,
    Suggestion,
    Confirmed
}

public enum CaseDataSourceKind
{
    IntakeEvidence,
    MailRoute,
    CaseAcceptance,
    StaffCorrection,
    VehicleLookup,
    PrincipalSetting,

    /// <summary>
    /// Stated by the instructing Principal over the Principal API. It is
    /// a field provenance in its own right, distinct from extraction and from
    /// staff entry.
    /// </summary>
    PrincipalApi,

    /// <summary>
    /// Typed by the sender on a photo link and written into an empty field
    /// when the capture settled. Shown with the source tag "Photo link"; never
    /// replaces a value already there except a mileage that is the DVSA
    /// estimate.
    /// </summary>
    PhotoLink
}

public enum CaseInspectionMode
{
    PhysicalAddress,
    ImageBasedAssessment
}

public sealed record CaseDataSource(
    CaseDataSourceKind Kind,
    string Identity,
    string Label,
    string PolicyKey,
    int PolicyVersion);

public sealed record CaseDataValue<T>(
    T Value,
    CaseDataValueKind Kind,
    CaseDataSource Source,
    string? ConfirmedByActor = null,
    DateTimeOffset? ConfirmedAtUtc = null)
    where T : notnull
{
    public bool IsAccepted => Kind is CaseDataValueKind.Fact or CaseDataValueKind.Confirmed;
}

public sealed record CaseField<T>(
    CaseDataValue<T>? Fact,
    CaseDataValue<T>? Suggestion,
    CaseDataValue<T>? Confirmed)
    where T : notnull
{
    public CaseDataValue<T>? Current => Confirmed ?? Fact ?? Suggestion;

    /// <summary>
    /// Staff emptied the box: the field has no value, and the extracted or
    /// looked-up value behind it is neither shown nor used.
    /// </summary>
    public bool Cleared { get; init; }
}

public sealed record CaseOriginIdentity(
    Guid? IntakeReceiptId,
    IntakeSourceChannel? Channel,
    string? ExternalReceiptToken,
    string? SourceHash,
    DateTimeOffset? ReceivedAtUtc,
    string? SourceReaderKey,
    string? SourceReaderVersion,
    string? ExtractionPolicyKey,
    int? ExtractionPolicyVersion);

public sealed record CasePrincipalData(CaseField<string> PrincipalCode);

/// <summary>
/// The claimant. <see cref="ContactNumber"/> and <see cref="Address"/> are the
/// claimant's own.
/// </summary>
public sealed record CaseClaimantData(
    CaseField<string> Name,
    CaseField<string> ContactNumber,
    CaseField<string> Address);

public sealed record CaseClaimData(CaseField<string> Number)
{
    /// <summary>
    /// The third party's insurer as intake recognised it
    /// (<see cref="ThirdPartyInsurers"/>). No save writes it.
    /// </summary>
    public CaseField<string> ThirdPartyInsurer { get; init; } = new(null, null, null);
}

public sealed record CaseVehicleData(
    CaseField<string> Registration,
    CaseField<string> Make,
    CaseField<string> Model,
    CaseField<string> Year,
    CaseField<long> Mileage,
    CaseField<string> MileageUnit)
{
    /// <summary>
    /// The combined description printed by an instruction when it does not
    /// separately state the vehicle make and model. It remains source-only;
    /// callers must not split or confirm it as either typed field.
    /// </summary>
    public CaseField<string> Description { get; init; } = new(null, null, null);
}

public sealed record CaseAccidentData(
    CaseField<DateOnly> IncidentDate,
    CaseField<string> Circumstances);

/// <summary>
/// The instruction's own facts. <see cref="ReceivedDate"/> is the Case's
/// Received date, which is its one instruction date (operator, 24 September
/// 2026; <see cref="CaseDataPolicy.ReceivedDate"/>): nothing extracts, stores
/// or edits a separate instruction date, and staff may set the Received date.
/// </summary>
public sealed record CaseInstructionData(
    DateOnly ReceivedDate,
    CaseField<string> VatStatus);

public sealed record CaseInspectionData(
    CaseField<DateOnly> InspectionDate,
    CaseField<DateOnly> Deadline,
    CaseField<string> Address,
    CaseField<CaseInspectionMode> Mode,
    CaseField<string>? StorageLocation = null,
    CaseField<string>? RepairerAddress = null,
    CaseField<string>? RepairerName = null);

public sealed record CaseCompletenessEvaluation(
    bool SatisfiesPolicy,
    string PolicyKey,
    int PolicyVersion)
{
    public IReadOnlyList<string> MissingRequirements { get; init; } = [];

    public bool Equals(CaseCompletenessEvaluation? other) =>
        other is not null
        && SatisfiesPolicy == other.SatisfiesPolicy
        && PolicyKey == other.PolicyKey
        && PolicyVersion == other.PolicyVersion
        && MissingRequirements.SequenceEqual(other.MissingRequirements, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(SatisfiesPolicy);
        hash.Add(PolicyKey, StringComparer.Ordinal);
        hash.Add(PolicyVersion);
        foreach (var requirement in MissingRequirements)
        {
            hash.Add(requirement, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }
}

public sealed record CaseCompletenessProjection(
    CaseCompleteness Values,
    CaseCompletenessEvaluation Evaluation)
{
    /// <summary>
    /// While the instruction is incomplete, the required instruction items the
    /// Case's data still lacks, by their field labels: the gate names every
    /// required item that is still missing.
    /// </summary>
    public IReadOnlyList<string> MissingInstructionItems { get; init; } = [];

    public bool Equals(CaseCompletenessProjection? other) =>
        other is not null
        && Values == other.Values
        && Evaluation == other.Evaluation
        && MissingInstructionItems.SequenceEqual(other.MissingInstructionItems, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Values);
        hash.Add(Evaluation);
        foreach (var item in MissingInstructionItems)
        {
            hash.Add(item, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }
}

public sealed record CaseDataProjection(
    CaseIdentity Identity,
    CaseOriginIdentity Origin,
    DateTimeOffset AcceptedAtUtc,
    long Version,
    CaseLifecycleState State,
    CaseCompletenessProjection Completeness,
    CasePrincipalData Principal,
    CaseClaimantData Claimant,
    CaseClaimData Claim,
    CaseVehicleData Vehicle,
    CaseAccidentData Accident,
    CaseInstructionData Instruction,
    CaseInspectionData Inspection,
    // Appended for the v1 Case workspace.
    CaseWorkspaceData? Workspace = null,
    Guid? StandaloneAuditEvidenceId = null,
    // The workflow configuration's AI draft target the projection was read under;
    // set only by the reads that evaluate completeness against the configuration.
    int? AiDraftTargetDays = null)
{
    /// <summary>The AI draft target this projection was read under.</summary>
    public int RequiredAiDraftTargetDays => AiDraftTargetDays
        ?? throw new InvalidOperationException("The case data was read without the workflow configuration.");
}

/// <summary>
/// The v1 Case workspace facts that carry no intake candidate set: every one
/// is entered by staff through the one Case save, so the current value is the
/// whole story and a per-value fact/suggestion/confirmed triple would be three
/// copies of the same thing.
/// </summary>
public sealed record CaseWorkspaceData(
    CaseWorkspaceClaimSource? ClaimSource,
    CaseReportAddressTreatment? InspectionAddressTreatment,
    CaseLocationProvenance? InspectionLocationProvenance,
    bool? InspectionVehiclePresent,
    string? InspectionCondition,
    string? InspectionNotes,
    CaseOdometerUnit? VehicleMileageDisplayUnit,
    CaseWorkspaceRepairer? Repairer = null,
    string? PrincipalNotes = null,
    string? ClaimSourceNotes = null,
    bool? InHire = null);

public sealed record CaseEditableData(
    string? ClaimantName = null,
    string? ClaimNumber = null,
    string? VehicleRegistration = null,
    string? VehicleMake = null,
    string? VehicleModel = null,
    long? VehicleMileage = null,
    string? VehicleMileageUnit = null,
    string? AccidentCircumstances = null,
    DateOnly? IncidentDate = null,
    string? VatStatus = null,
    DateOnly? InspectionDate = null,
    DateOnly? InspectionDeadline = null,
    string? InspectionAddress = null,
    CaseInspectionMode? InspectionMode = null,
    string? ClaimantContactNumber = null,
    string? ClaimantAddress = null,
    string? StorageLocation = null,
    // The v1 Case workspace: the claim source snapshot, the
    // report-address treatment and its provenance, the inspection values
    // and the repairer address.
    string? RepairerAddress = null,
    Guid? ClaimSourceId = null,
    long? ClaimSourceVersion = null,
    string? ClaimSourceName = null,
    string? ClaimSourceContactName = null,
    string? ClaimSourceContactTelephone = null,
    string? ClaimSourceContactEmailAddress = null,
    string? VehicleMileageDisplayUnit = null,
    CaseReportAddressTreatment? InspectionAddressTreatment = null,
    InspectionAddressChoiceKind? InspectionLocationChoice = null,
    InspectionLocationSourceKind? InspectionLocationSource = null,
    Guid? InspectionLocationSourceId = null,
    long? InspectionLocationSourceVersion = null,
    string? InspectionLocationSourceLabel = null,
    bool? InspectionVehiclePresent = null,
    string? InspectionCondition = null,
    string? InspectionNotes = null,
    // Appended for the Case repairer: the repairer's name beside
    // the address already above, and the linked Contacts directory row.
    string? RepairerName = null,
    Guid? RepairerId = null,
    long? RepairerVersion = null,
    // Appended for the Vehicle section: the manufacture year is a Case fact
    // beside the make and model, not an assessment field. Same rule as above —
    // appended, never inserted.
    string? VehicleYear = null,
    // Appended for the Overview notes band: this Case's own notes beside the
    // Principal and Claim source records' notes. Same rule as above.
    string? PrincipalNotes = null,
    string? ClaimSourceNotes = null,
    // Appended for the Overview editor. Due by is projected through CaseDueWork;
    // the contact overrides are Case-local values beside the selected source's
    // immutable snapshot.
    DateOnly? DueBy = null,
    string? ClaimSourceOverrideContactName = null,
    string? ClaimSourceOverrideContactTelephone = null,
    string? ClaimSourceOverrideContactEmailAddress = null,
    // Appended for the Claim section: whether the vehicle is in hire (null: not told).
    bool? InHire = null,
    // The Case's own Received date, kept on the Case rather than its data
    // rows. A Case always has one, so a save cannot empty it.
    DateOnly? ReceivedDate = null);

public interface ICaseDataQueries
{
    Task<CaseDataProjection?> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken);
}


