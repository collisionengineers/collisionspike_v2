using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Address;

public enum InspectionAddressEvidenceKind
{
    PhysicalAddress,
    ImageBasedAssessment
}

public enum InspectionAddressResolutionState
{
    Unresolved,
    Suggested,
    Accepted,
    Corrected,

    /// <summary>
    /// A member of staff entered the inspection address because the source
    /// carried none. Appended last so the persisted ordinal of every existing
    /// state is unchanged.
    /// </summary>
    Supplied
}

public enum InspectionAddressStaffDecision
{
    AcceptSuggestion,
    CorrectSuggestion,

    /// <summary>
    /// Enter the physical location directly, where extraction found no
    /// address evidence at all. This is not inference: nothing is derived from
    /// the source, a person states the location and their identity is retained
    /// with it. Inferring an address is prohibited, not recording one a
    /// person supplied.
    /// </summary>
    SupplyAddress
}

public sealed record InspectionAddressProvenance(
    IntakeEvidenceSource Source,
    string SourceLabel,
    string PolicyKey,
    int PolicyVersion);

public sealed record InspectionAddressEvidence(
    string Value,
    InspectionAddressEvidenceKind Kind,
    InspectionAddressProvenance Provenance);

public sealed record InspectionAddressSuggestion(
    string Value,
    InspectionAddressEvidenceKind Kind,
    IReadOnlyList<InspectionAddressProvenance> Provenance,
    string Fingerprint);

public sealed record InspectionAddressEvaluation(
    InspectionAddressSuggestion? Suggestion,
    IReadOnlyList<InspectionAddressEvidence> ConflictingEvidence);

public sealed record InspectionAddressResolutionSnapshot(
    Guid IntakeReceiptId,
    long ReceiptVersion,
    InspectionAddressResolutionState State,
    InspectionAddressEvaluation Evaluation,
    string? ResolvedValue,
    ActorKind? ResolvedByKind,
    string? ResolvedBy,
    DateTimeOffset? ResolvedAtUtc);

/// <param name="SuggestionFingerprint">
/// The fingerprint of the suggestion the staff member was looking at, proving
/// the evidence has not moved underneath them. Null or empty only for
/// <see cref="InspectionAddressStaffDecision.SupplyAddress"/>, where there is
/// no suggestion to fingerprint.
/// </param>
/// <param name="CorrectedValue">
/// The address the staff member typed: the correction for
/// <see cref="InspectionAddressStaffDecision.CorrectSuggestion"/> and the
/// supplied location for <see cref="InspectionAddressStaffDecision.SupplyAddress"/>.
/// One field rather than two, because it is the same thing — a value a person
/// keyed — and the decision already says which.
/// </param>
public sealed record InspectionAddressResolutionRequest(
    Guid IntakeReceiptId,
    long ExpectedReceiptVersion,
    string? SuggestionFingerprint,
    InspectionAddressStaffDecision Decision,
    string? CorrectedValue,
    ActionActor Actor,
    Guid OperationId,
    string CorrelationId);

/// <summary>
/// Which resolution states let a case be created.
/// </summary>
/// <remarks>
/// This test was written out twice — once in the staff screen and once in the
/// case-data snapshot factory — and each copy had to be found and changed
/// whenever a state was added. It is one rule about business evidence, so it
/// lives in Core and both callers ask it: the create screen decides whether to
/// ask for an address at all, and the snapshot factory decides whether a
/// resolved one belongs on the case.
/// </remarks>
public static class InspectionAddressResolutionPolicy
{
    /// <summary>
    /// Whether a member of staff or the Automation actor has settled the
    /// inspection address, by any of the three routes: accepting what was
    /// extracted, correcting it, or supplying it where nothing was extracted.
    /// </summary>
    public static bool IsSettled(InspectionAddressResolutionState state) => state switch
    {
        InspectionAddressResolutionState.Accepted
            or InspectionAddressResolutionState.Corrected
            or InspectionAddressResolutionState.Supplied => true,
        InspectionAddressResolutionState.Unresolved
            or InspectionAddressResolutionState.Suggested => false,
        _ => throw new InvalidOperationException(
            $"Unknown inspection-address resolution state '{(int)state}'.")
    };

    /// <summary>
    /// Whether the inspection address permits case creation.
    /// </summary>
    /// <remarks>
    /// An Image Based Assessment Principal records the mode itself as the
    /// address when the case is created, so there is nothing for a person to
    /// settle first; every other Principal needs a settled physical location.
    /// </remarks>
    public static bool SatisfiesCaseCreation(
        InspectionAddressResolutionState state,
        bool principalIsImageBased) =>
        principalIsImageBased || IsSettled(state);

    /// <summary>
    /// Who may settle an inspection address: a member of staff, or the
    /// Automation actor, which does the casework staff do (operator,
    /// 7 October 2026). The settler is kept as its actor kind and subject, so
    /// an address the Automation actor settled never reads as a staff one.
    /// </summary>
    public static (ActorKind Kind, string Subject) RequireSettler(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return actor.Kind switch
        {
            ActorKind.Staff when Guid.TryParse(actor.SubjectId, out var staffId) && staffId != Guid.Empty =>
                (ActorKind.Staff, staffId.ToString("D")),
            ActorKind.Automation when !string.IsNullOrWhiteSpace(actor.SubjectId) =>
                (ActorKind.Automation, actor.SubjectId),
            _ => throw new ArgumentException(
                "Inspection-address resolution requires a staff or Automation actor.",
                nameof(actor))
        };
    }

    /// <summary>
    /// The word a settled address's provenance names its settler by:
    /// "staff-corrected", "Automation-supplied" and so on.
    /// </summary>
    public static string SettlerWord(ActorKind kind) => kind switch
    {
        ActorKind.Staff => "staff",
        ActorKind.Automation => "Automation",
        _ => throw new InvalidOperationException(
            $"Actor kind '{kind}' cannot settle an inspection address.")
    };
}

public interface IInspectionAddressResolutionStore
{
    Task<InspectionAddressResolutionSnapshot?> GetAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken);

    Task<InspectionAddressResolutionSnapshot> ResolveAsync(
        InspectionAddressResolutionRequest request,
        CancellationToken cancellationToken);
}

public enum InspectionAddressChoiceKind
{
    ImageBasedAssessment,
    ClaimantAddress,
    RepairerLocation,
    StorageLocation,
    PreviousAddress,
    ManualEntry,

    /// <summary>
    /// A reviewed inspection location linked to the Case's Principal, offered
    /// by its own name between Storage location and the previous addresses
    /// (operator, 16 October 2026). Its rows are the "new
    /// <c>InspectionLocations</c> reference table read by the existing
    /// <c>Directory</c> source kind", that is
    /// <see cref="InspectionLocationSourceKind.Directory"/>. Stored by name, so
    /// its position here is free.
    /// </summary>
    DirectoryLocation
}

public sealed record InspectionAddressChoicesData(
    string? ClaimantAddress,
    string? RepairerAddress,
    string? StorageLocation,
    IReadOnlyList<string> PreviousAddresses,
    // The Case's recorded repairer name, so the repairer option
    // says which repairer rather than only offering an address.
    string? RepairerName = null,
    // The reviewed inspection locations linked to the Case's Principal.
    IReadOnlyList<DirectoryInspectionLocation>? DirectoryLocations = null)
{
    /// <summary>
    /// The choices a Case offers from its own data, its Principal's history
    /// and its Principal's reviewed inspection locations.
    /// </summary>
    public static InspectionAddressChoicesData Of(
        CaseDataProjection data,
        IReadOnlyList<string> previousAddresses,
        IReadOnlyList<DirectoryInspectionLocation>? directoryLocations = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(previousAddresses);
        return new(
            data.Claimant.Address.Current?.Value,
            data.Inspection.RepairerAddress?.Current?.Value,
            data.Inspection.StorageLocation?.Current?.Value,
            previousAddresses,
            data.Inspection.RepairerName?.Current?.Value,
            directoryLocations);
    }
}

/// <param name="SourceLabel">
/// Which record the address came from, where the Case knows it — the
/// repairer's or the reviewed location's name. Null when the kind is the
/// whole provenance.
/// </param>
public sealed record InspectionAddressChoice(
    InspectionAddressChoiceKind Kind,
    string? Address,
    string? SourceLabel = null)
{
    public bool IsAvailable => Kind is InspectionAddressChoiceKind.ImageBasedAssessment
        or InspectionAddressChoiceKind.ManualEntry
        || Address is not null;
}

public static class InspectionAddressChoices
{
    public static IReadOnlyList<InspectionAddressChoice> Resolve(
        InspectionAddressChoicesData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        return
        [
            new(
                InspectionAddressChoiceKind.ImageBasedAssessment,
                Ext18InspectionAddressPolicy.ImageBasedAssessment),
            new(InspectionAddressChoiceKind.ClaimantAddress, data.ClaimantAddress),
            new(
                InspectionAddressChoiceKind.RepairerLocation,
                data.RepairerAddress,
                data.RepairerName),
            new(InspectionAddressChoiceKind.StorageLocation, data.StorageLocation),
            .. (data.DirectoryLocations ?? []).Select(location =>
                new InspectionAddressChoice(
                    InspectionAddressChoiceKind.DirectoryLocation,
                    location.Address,
                    location.Name)),
            .. data.PreviousAddresses.Select(address =>
                new InspectionAddressChoice(InspectionAddressChoiceKind.PreviousAddress, address)),
            new(InspectionAddressChoiceKind.ManualEntry, null)
        ];
    }
}

public interface IInspectionAddressChoicesQueries
{
    /// <summary>
    /// The inspection addresses confirmed on the Principal's other Cases, one
    /// per address, most recently confirmed first. The Case's own addresses
    /// come from the Case data the caller already holds.
    /// </summary>
    Task<IReadOnlyList<string>> GetPreviousAddressesAsync(
        Guid caseId,
        CancellationToken cancellationToken);

    /// <summary>
    /// The active reviewed inspection locations linked to the Case's
    /// Principal, ordered by name. Reference data "may rank
    /// suggestions but never choose an address", so the order is the name's
    /// alone and nothing is chosen.
    /// </summary>
    Task<IReadOnlyList<DirectoryInspectionLocation>> GetDirectoryLocationsAsync(
        Guid caseId,
        CancellationToken cancellationToken);
}

public sealed class InspectionAddressResolutionConcurrencyException()
    : InvalidOperationException("The intake evidence changed before the inspection address could be resolved.");

public enum InspectionLocationSourceKind
{
    Claimant, Repairer, Storage, PriorPrincipalLocation, Directory, PrincipalDefault
}
