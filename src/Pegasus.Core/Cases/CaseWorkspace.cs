using System.Globalization;
using Pegasus.Core.Address;
using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Notifications;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Cases;

/// <summary>
/// How the report describes where the vehicle was when it was assessed. Every
/// Collision Engineers assessment is desktop, so this is never a claim that an
/// Engineer attended: the report location is undetermined, the accepted Image
/// Based Assessment instruction, or a selected physical location the vehicle
/// is at.
/// </summary>
public enum CaseReportAddressTreatment
{
    Undetermined,
    ImageBasedAssessment,
    PhysicalVehicleLocation
}

public enum CaseOdometerUnit
{
    Miles,
    Kilometres
}

/// <summary>What a save records for a reading's unit (<see cref="CaseOdometer.UnitWrite"/>).</summary>
public enum CaseOdometerUnitWrite
{
    Nothing,
    RemoveStaffValue,
    RecordStaffValue
}

/// <summary>
/// The one owner of odometer units and their conversion. The recorded original
/// value and unit are never rewritten: a display in the other unit is computed
/// from the original every time, so repeatedly switching the display can never
/// re-convert an already rounded number. Zero is a reading, not an absence.
/// </summary>
public static class CaseOdometer
{
    public const decimal KilometresPerMile = 1.609344m;

    public static string Format(CaseOdometerUnit unit) => unit switch
    {
        CaseOdometerUnit.Miles => "miles",
        CaseOdometerUnit.Kilometres => "kilometres",
        _ => throw new ArgumentOutOfRangeException(nameof(unit), "The odometer unit is invalid.")
    };

    /// <summary>
    /// The unit a recorded reading is in, as a save writes it. A reading with
    /// no stated unit is in miles; no reading has no unit; a stated
    /// unit that cannot be read stays as stated.
    /// </summary>
    public static string? UnitOf(long? reading, string? statedUnit) =>
        reading is null
            ? null
            : string.IsNullOrWhiteSpace(statedUnit)
                ? Format(CaseOdometerUnit.Miles)
                : TryParseUnit(statedUnit, out var unit) ? Format(unit) : statedUnit;

    /// <summary>
    /// What a save records for a reading's unit. Miles for a reading
    /// with no stated unit is the default and never staff's choice, so the
    /// unit already standing records nothing, however it is spelt; a unit
    /// that returns to the one standing without staff's value removes that
    /// value; any other is staff's. <paramref name="unit"/> is as
    /// <see cref="Format"/> writes it.
    /// </summary>
    public static CaseOdometerUnitWrite UnitWrite(string? accepted, string? withoutStaff, string unit)
    {
        ArgumentException.ThrowIfNullOrEmpty(unit);
        if (UnitOf(0, accepted) == unit)
        {
            return CaseOdometerUnitWrite.Nothing;
        }

        return UnitOf(0, withoutStaff) == unit
            ? CaseOdometerUnitWrite.RemoveStaffValue
            : CaseOdometerUnitWrite.RecordStaffValue;
    }

    public static bool TryParseUnit(string? value, out CaseOdometerUnit unit)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "mile":
            case "miles":
            case "mi":
                unit = CaseOdometerUnit.Miles;
                return true;
            case "kilometre":
            case "kilometres":
            case "kilometer":
            case "kilometers":
            case "km":
                unit = CaseOdometerUnit.Kilometres;
                return true;
            default:
                unit = default;
                return false;
        }
    }

    /// <summary>
    /// The recorded reading expressed in <paramref name="displayUnit"/>. The
    /// result is derived from the original every time, so a caller that
    /// toggles the display never feeds a rounded display back in.
    /// </summary>
    public static decimal Display(
        long originalValue,
        CaseOdometerUnit originalUnit,
        CaseOdometerUnit displayUnit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(originalValue);
        if (originalUnit == displayUnit)
        {
            return originalValue;
        }

        return originalUnit == CaseOdometerUnit.Miles
            ? originalValue * KilometresPerMile
            : originalValue / KilometresPerMile;
    }

    /// <summary>
    /// A recorded reading in whole miles, as a provider that values by mileage
    /// is asked for it. A reading recorded with no unit is in miles — that is
    /// what the estate's odometer field means — but a unit that is stated and
    /// unreadable is ambiguous, so no conversion is offered for it.
    /// </summary>
    public static bool TryWholeMiles(long reading, string? statedUnit, out long miles)
    {
        var unit = CaseOdometerUnit.Miles;
        if (!string.IsNullOrEmpty(statedUnit) && !TryParseUnit(statedUnit, out unit))
        {
            miles = default;
            return false;
        }

        miles = (long)Math.Round(Display(reading, unit, CaseOdometerUnit.Miles), MidpointRounding.AwayFromZero);
        return true;
    }
}

/// <summary>
/// Where a selected inspection location came from. The choice is the operator's
/// pick from the directory suggestions; the source identity and version are the
/// exact maintained row that was copied, so a later change to that row never
/// silently rewrites the case.
/// </summary>
public sealed record CaseLocationProvenance(
    InspectionAddressChoiceKind? SelectedChoice,
    InspectionLocationSourceKind? SourceKind,
    Guid? DirectorySourceId,
    long? DirectorySourceVersion,
    string? DirectorySourceLabel);

/// <summary>
/// The repairer recorded on this Case: the copied identity and version of the
/// Contacts directory organisation a member of staff linked, beside the name
/// and address the Case keeps in its own facts. Only a Repairer-role row may
/// be linked, and the copy is what the Case keeps, so a later directory edit
/// never rewrites the Case.
/// </summary>
public sealed record CaseWorkspaceRepairer(
    Guid? DirectoryOrganizationId,
    long? DirectoryOrganizationVersion,
    string? Name);

/// <summary>
/// The claim source recorded on this case: a copied snapshot of the selected
/// maintained record plus optional Case-local contact overrides. The claim
/// source is distinct from the principal, the sender, the insurer and any
/// third-party engineer.
/// </summary>
public sealed record CaseWorkspaceClaimSource(
    Guid? ClaimSourceId,
    long? ClaimSourceVersion,
    string? Name,
    string? ContactName,
    string? ContactTelephone,
    string? ContactEmailAddress,
    string? OverrideContactName = null,
    string? OverrideContactTelephone = null,
    string? OverrideContactEmailAddress = null)
{
    public string? EffectiveContactName =>
        string.IsNullOrWhiteSpace(OverrideContactName) ? ContactName : OverrideContactName;

    public string? EffectiveContactTelephone =>
        string.IsNullOrWhiteSpace(OverrideContactTelephone) ? ContactTelephone : OverrideContactTelephone;

    public string? EffectiveContactEmailAddress =>
        string.IsNullOrWhiteSpace(OverrideContactEmailAddress) ? ContactEmailAddress : OverrideContactEmailAddress;

    /// <summary>
    /// A submitted override as the Case keeps it. The contact boxes show the
    /// effective contact in both modes (operator, 23 September 2026), so an
    /// override equal to the contact copied from the record is no override of
    /// the Case's own and clears one; null means not submitted.
    /// </summary>
    public static string? SubmittedOverride(string? submitted, string? copied) =>
        submitted is not null
        && string.Equals(submitted.Trim(), copied?.Trim() ?? string.Empty, StringComparison.Ordinal)
            ? string.Empty
            : submitted;
}

public sealed record CaseWorkspaceOdometer(
    long? OriginalValue,
    CaseOdometerUnit? OriginalUnit,
    CaseOdometerUnit? DisplayUnit);

public sealed record CaseWorkspaceOverview(
    string? ClaimantName,
    string? ClaimantContactNumber,
    string? ClaimantAddress,
    string? ClaimNumber,
    DateOnly? IncidentDate,
    string? AccidentCircumstances,
    string? VatStatus,
    string? RepairerAddress,
    CaseWorkspaceClaimSource? ClaimSource,
    CaseWorkspaceRepairer? Repairer = null,
    string? PrincipalNotes = null,
    string? ClaimSourceNotes = null,
    DateOnly? DueBy = null,
    bool? InHire = null,
    DateOnly? ReceivedDate = null);

public sealed record CaseWorkspaceInspection(
    CaseReportAddressTreatment? AddressTreatment,
    string? Address,
    CaseLocationProvenance? Provenance,
    string? StorageLocation,
    DateOnly? InspectionDate,
    DateOnly? InspectionDeadline,
    bool? VehiclePresent,
    string? VehicleConditionAtInspection,
    string? Notes,
    decimal? StoragePerDay,
    decimal? RecoveryCharge);

public sealed record CaseWorkspaceVehicle(
    string? Registration,
    string? Make,
    string? Model,
    CaseWorkspaceOdometer? Odometer,
    IReadOnlyDictionary<string, string?>? AssessmentFields,
    // Appended, never inserted: this record is constructed positionally, so an
    // inserted parameter would silently shift every value after it.
    string? Year = null);

/// <summary>
/// The Damage section's save: the markers drawn on the plan, and its fields,
/// the impacts staff enter among them (v46).
/// </summary>
public sealed record CaseWorkspaceDamage(
    IReadOnlyList<DamageDisc>? Markers,
    IReadOnlyDictionary<string, string?>? AssessmentFields);

/// <summary>
/// A staged image preparation change. Image occurrence identity and its
/// per-image optimistic version remain part of the edit, while the enclosing
/// Case save owns the lease, Case version and one atomic history entry.
/// </summary>
public sealed record CaseWorkspaceImagePreparation(
    IReadOnlyList<CaseAssetPreparationEdit>? Edits);

/// <summary>
/// The guide source cards the Case save records, the Engineer's Value box,
/// and the calculation it records (23 September 2026: one Save). A source
/// card has no Save of its own, and the same source and guide month replaces
/// the earlier card. The Engineer's Value is an ordinary field, typed or
/// filled by the calculation. The <see cref="Adoption"/> is present when the
/// operator chose a card or changed the calculation since the page opened;
/// the save then writes the report's Retail and Trade from the basis card as
/// this save leaves it (operator, 8 October 2026), and records the
/// calculated value against that card while the Engineer's Value holds it, so
/// the Case keeps where the figures came from.
/// </summary>
public sealed record CaseWorkspaceValuation(
    IReadOnlyList<ValuationDetails>? GuideEntries,
    ValuationCalculationSelection? Adoption = null,
    IReadOnlyDictionary<string, string?>? AssessmentFields = null);

/// <summary>
/// The repair specification the editor shows, whole: its header, its lines
/// with the identities they were read at, what it says about the
/// specification it supplements, and a newly chosen labour-rate card. A null
/// <see cref="EstimateId"/> creates the specification (New repair spec). The
/// Case save writes it through the estimate store's own editor routine, so a
/// specification saved here and one saved by the estimate command cannot
/// mean different things.
/// </summary>
public sealed record CaseWorkspaceEstimate(
    Guid? EstimateId,
    EstimateDetails Details,
    IReadOnlyList<EstimateLineInput> Lines,
    IReadOnlyList<Guid?>? ExistingLineIds = null,
    RepairSpecificationSupplementary? Supplementary = null)
{
    public Guid? SelectedRateCardId { get; init; }

    public long? SelectedRateCardVersion { get; init; }

    /// <summary>The editor save this section is, inside the Case save's envelope.</summary>
    public SaveEstimateRequest ToSaveEstimateRequest(SaveCaseWorkspaceRequest owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return new(
            owner.CaseId,
            owner.ExpectedVersion,
            owner.Actor,
            owner.OperationKey,
            owner.Reason ?? string.Empty,
            owner.EditLeaseToken,
            EstimateId,
            Details,
            Lines,
            new(RepairSpecificationPolicy.EditorRoute(owner.Actor), null, null, null),
            ExistingLineIds: ExistingLineIds)
        {
            SelectedRateCardId = SelectedRateCardId,
            SelectedRateCardVersion = SelectedRateCardVersion,
            Supplementary = Supplementary,
            Work = owner.Work,
        };
    }
}

public sealed record CaseWorkspaceSettlement(
    IReadOnlyDictionary<string, string?>? AssessmentFields);

/// <param name="SignOffEngineerId">
/// The Sign-off Engineer the editor showed or the operator chose, or none.
/// A caller that does not send the choice passes the recorded pick, which
/// <see cref="CaseSignOffEngineerResolver.Recorded"/> keeps.
/// </param>
public sealed record CaseWorkspaceReport(
    IReadOnlyDictionary<string, string?>? AssessmentFields,
    Guid? SignOffEngineerId,
    DateOnly? ReportDate);

/// <summary>
/// The Engineer's changes to the report's narrative blocks (v28 P30): a
/// renamed heading, wording written in place of the composed sentence, a new
/// order, a block taken off the report, and paragraphs the Engineer added.
/// The submitted set replaces the Case's own, so a block put back to tracking
/// its fields is simply absent from it.
/// </summary>
public sealed record CaseWorkspaceReportWording(
    IReadOnlyList<CaseReportWording>? Blocks);

/// <summary>
/// The two factual completeness controls. There is no Confirm requirement and
/// no review flag: readiness is evaluated from these persisted facts by the one
/// Core policy inside the save's own transaction, never from a posted boolean.
/// </summary>
public sealed record CaseWorkspaceCompleteness(
    bool? InstructionComplete,
    bool? ImagesComplete);

/// <summary>
/// One Case edit. Every section is optional: a null section was not submitted
/// and is left exactly as persisted, while a submitted section replaces its
/// own members — a null member inside it clears that value. Case notes are a
/// separately attributed append command (AddCaseNote) and are deliberately
/// absent from this replace-style payload.
///
/// The save needs no reason (planning decision A, 13 September): its history
/// line records what changed. A typed <paramref name="Reason"/> is kept beside
/// that account when one is given.
///
/// <see cref="Work"/> names the work the save writes: the current work, or
/// the Inspection (primary) work from the Inspection view once the Audit
/// exists (operator, 2 October 2026). An edit of the primary work while the
/// Audit exists moves nothing that is the Case's: its state is the Audit's.
/// </summary>
public sealed record SaveCaseWorkspaceRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string? Reason,
    string EditLeaseToken)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason ?? string.Empty, EditLeaseToken)
{
    public CaseWorkSelector Work { get; init; } = CaseWorkSelector.Current;

    /// <summary>
    /// The save is a commit of the holder's open edit session: the
    /// lease it is made under is kept and renewed and its next token comes back
    /// in <see cref="SaveCaseWorkspaceResult.SessionLease"/>, so the page
    /// claims nothing after it. Only the Case page's Save sets it; a
    /// one-command or Automation write leaves it false.
    /// </summary>
    public bool ContinuesSession { get; init; }

    public CaseWorkspaceOverview? Overview { get; init; }

    public CaseWorkspaceInspection? Inspection { get; init; }

    public CaseWorkspaceVehicle? Vehicle { get; init; }

    public CaseWorkspaceDamage? Damage { get; init; }

    public CaseWorkspaceImagePreparation? ImagePreparation { get; init; }

    public CaseWorkspaceValuation? Valuation { get; init; }

    public CaseWorkspaceEstimate? Estimate { get; init; }

    public CaseWorkspaceSettlement? Settlement { get; init; }

    public CaseWorkspaceReport? Report { get; init; }

    public CaseWorkspaceReportWording? ReportWording { get; init; }

    public CaseWorkspaceCompleteness? Completeness { get; init; }

    public bool IsEmpty =>
        Overview is null && Inspection is null && Vehicle is null && Damage is null
        && ImagePreparation is null
        && Valuation is null && Estimate is null && Settlement is null && Report is null
        && ReportWording is null
        && Completeness is null;
}

/// <summary>
/// The whole Case surface as it stands after the save. The version, the
/// completeness projection and the readiness rail are read off the projections
/// they already belong to rather than repeated here.
/// </summary>
public sealed record SaveCaseWorkspaceResult(
    CaseDataProjection Data,
    CaseAssessmentProjection Assessment,
    RepairSpecificationVersion? Estimate,
    bool WasReplay)
{
    public long Version => Data.Version;

    public CaseCompletenessProjection Completeness => Data.Completeness;

    public IReadOnlyList<AssessmentReadinessItem> Readiness => Assessment.Readiness;

    /// <summary>
    /// The lease a session save kept (<see cref="SaveCaseWorkspaceRequest.ContinuesSession"/>):
    /// null when the save did not ask to continue the session, or when a replay
    /// found the caller no longer holding the lease.
    /// </summary>
    public CaseSessionLease? SessionLease { get; init; }
}

/// <summary>
/// The lease a session save kept: the next token the page sends and when the
/// renewed lease lapses.
/// </summary>
public sealed record CaseSessionLease(string Token, DateTimeOffset ExpiresAtUtc);

public interface ICaseWorkspaceStore
{
    /// <summary>
    /// <paramref name="signOffProfiles"/> is the eligible sign-off list a caller
    /// has already read to validate the request; the store lists it itself when
    /// the caller passes none.
    /// </summary>
    Task<SaveCaseWorkspaceResult> SaveAsync(
        SaveCaseWorkspaceRequest request,
        CancellationToken cancellationToken,
        IReadOnlyList<SignOffEngineerProfile>? signOffProfiles = null);
}

public interface ISaveCaseWorkspace
{
    Task<SaveCaseWorkspaceResult> ExecuteAsync(
        SaveCaseWorkspaceRequest request,
        CancellationToken cancellationToken);
}

public sealed class SaveCaseWorkspace(
    ICaseWorkspaceStore store,
    IStaffAccountQueries staffAccounts,
    ICaseStaffNotifier? notifier = null) : ISaveCaseWorkspace
{
    private readonly ICaseWorkspaceStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IStaffAccountQueries _staffAccounts =
        staffAccounts ?? throw new ArgumentNullException(nameof(staffAccounts));

    public async Task<SaveCaseWorkspaceResult> ExecuteAsync(
        SaveCaseWorkspaceRequest request,
        CancellationToken cancellationToken)
    {
        var normalized = CaseWorkspacePolicy.ValidateAndNormalize(request);
        // The store classifies the report's freshness against the eligible
        // sign-off Engineers on every save; the list read here is the kept one
        // (#1950), so the store need not read it again under its lock.
        var signOffProfiles = await _staffAccounts.ListSignOffEngineersAsync(cancellationToken);
        if (normalized.Report?.SignOffEngineerId is { } signOffEngineerId)
        {
            CaseSignOffEngineerResolver.RequireEligible(signOffProfiles, signOffEngineerId);
        }

        var result = await _store.SaveAsync(normalized, cancellationToken, signOffProfiles);
        if (!result.WasReplay && notifier is not null)
        {
            // Work Centre D10 cause 3: the Case's engineer is told when someone else
            // edits it; the policy drops the notification when the saver is the engineer.
            await notifier.NotifyAsync(
                StaffNotificationCause.EditedByOther,
                normalized.CaseId,
                result.Data.Identity.Reference,
                result.Assessment.AssignedEngineerId,
                normalized.Actor,
                section: "notes",
                registration: result.Data.Vehicle.Registration.Current?.Value,
                cancellationToken);
        }

        return result;
    }
}

/// <summary>
/// The account a Case save leaves in the history: "Case data saved by {name} —
/// {changed fields}". The name is the actor the entry already carries; this builds
/// the changed-fields part from what the store found different, so the line describes
/// the save rather than asking the person to. A save session leaves one such line
/// listing every field the session changed: <see cref="ExtendSession"/> extends the
/// session's line by what each later save changed.
/// </summary>
public static class CaseWorkspaceChangeSummary
{
    public const int MaximumLength = 2000;

    private const string NoFieldChanged = "No field changed";
    private const string PartSeparator = ", ";
    private const string ReasonSeparator = " · ";
    private const string ClaimSourcePrefix = "Claim source: ";

    public static string Describe(
        CaseEditableData before,
        CaseEditableData after,
        IReadOnlyDictionary<string, object?> beforeFields,
        IReadOnlyDictionary<string, object?> afterFields,
        bool estimateChanged,
        int imagesPrepared,
        string? reason,
        bool wordingChanged = false,
        IReadOnlyList<ValuationDetails>? valuationsRecorded = null,
        bool valuationAdopted = false) =>
        Summarise(
            Parts(
                before,
                after,
                beforeFields,
                afterFields,
                estimateChanged,
                imagesPrepared,
                wordingChanged,
                valuationsRecorded,
                valuationAdopted),
            reason);

    /// <summary>The line for one save: its changed parts, then a typed reason when one is given.</summary>
    public static string Summarise(IReadOnlyList<string> parts, string? reason)
    {
        ArgumentNullException.ThrowIfNull(parts);
        return Bound(WithReason(parts.Count == 0 ? NoFieldChanged : string.Join(PartSeparator, parts), reason));
    }

    /// <summary>
    /// The session's one line once a later save of the session lands:
    /// <paramref name="session"/> is the line the session's saves left so far,
    /// and <paramref name="parts"/> what this save changed. A field already
    /// listed is not listed again; the claim source is named once, by the
    /// source it now is (<paramref name="claimSourceBefore"/> is the source the
    /// line named until this save); prepared images are counted across the
    /// session; and a typed reason is kept beside the ones already given.
    /// </summary>
    public static string ExtendSession(
        string session,
        IReadOnlyList<string> parts,
        string? reason,
        string? claimSourceBefore)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(parts);
        var split = session.IndexOf(ReasonSeparator, StringComparison.Ordinal);
        var fields = split < 0 ? session : session[..split];
        var reasons = split < 0 ? string.Empty : session[(split + ReasonSeparator.Length)..];
        if (fields == NoFieldChanged)
        {
            fields = string.Empty;
        }

        foreach (var part in parts)
        {
            fields = WithPart(fields, part, claimSourceBefore);
        }

        var typed = reason?.Trim();
        if (!string.IsNullOrEmpty(typed) && IndexOfItem(reasons, typed, ReasonSeparator) < 0)
        {
            reasons = reasons.Length == 0 ? typed : reasons + ReasonSeparator + typed;
        }

        return Bound(WithReason(fields.Length == 0 ? NoFieldChanged : fields, reasons));
    }

    /// <summary>What one save changed, each part a name its history line lists.</summary>
    public static IReadOnlyList<string> Parts(
        CaseEditableData before,
        CaseEditableData after,
        IReadOnlyDictionary<string, object?> beforeFields,
        IReadOnlyDictionary<string, object?> afterFields,
        bool estimateChanged,
        int imagesPrepared,
        bool wordingChanged = false,
        IReadOnlyList<ValuationDetails>? valuationsRecorded = null,
        bool valuationAdopted = false)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(beforeFields);
        ArgumentNullException.ThrowIfNull(afterFields);

        List<string> parts = [];
        var claimSourceNamed = false;
        foreach (var property in typeof(CaseEditableData).GetProperties())
        {
            if (Equals(property.GetValue(before), property.GetValue(after)))
            {
                continue;
            }

            // The claim source is one choice copied as a six-member snapshot;
            // the line names the choice once, by the source it now is.
            if (IsClaimSourceSnapshot(property.Name))
            {
                if (!claimSourceNamed)
                {
                    claimSourceNamed = true;
                    parts.Add($"{ClaimSourcePrefix}{after.ClaimSourceName ?? "none"}");
                }

                continue;
            }

            parts.Add(Humanise(property.Name));
        }

        foreach (var name in beforeFields.Keys.Union(afterFields.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            // The market research marker is derived beside Retail and Trade,
            // which name the change; the marker adds no word of its own.
            if (name == AssessmentVocabulary.ValueFromMarketResearch)
            {
                continue;
            }

            beforeFields.TryGetValue(name, out var was);
            afterFields.TryGetValue(name, out var now);
            if (!Equals(was?.ToString(), now?.ToString()))
            {
                parts.Add(Humanise(name));
            }
        }

        if (estimateChanged)
        {
            parts.Add("Estimate");
        }

        if (imagesPrepared > 0)
        {
            parts.Add(ImagesPrepared(imagesPrepared));
        }

        if (wordingChanged)
        {
            parts.Add("Report wording");
        }

        // A guide card the save recorded names its source and guide month
        // (ValuationPolicy.ValidateGuideEntry requires the month).
        foreach (var valuation in valuationsRecorded ?? [])
        {
            parts.Add($"Valuation: {ValuationPolicy.SourceName(valuation.Source)} {valuation.GuideMonth?.ToString("MMM yyyy", CultureInfo.InvariantCulture)}");
        }

        if (valuationAdopted)
        {
            parts.Add("Engineer's Value applied");
        }

        return parts;
    }

    private static string WithPart(string fields, string part, string? claimSourceBefore)
    {
        if (part.StartsWith(ClaimSourcePrefix, StringComparison.Ordinal))
        {
            var named = ClaimSourcePrefix + (claimSourceBefore ?? "none");
            var at = IndexOfItem(fields, named, PartSeparator);
            if (at >= 0)
            {
                return string.Concat(fields.AsSpan(0, at), part, fields.AsSpan(at + named.Length));
            }
        }
        else if (ImageCount(part) is { } added)
        {
            // Splitting on the separator and joining on it again gives back the
            // same text, so only the images part changes.
            var items = fields.Split(PartSeparator);
            for (var index = 0; index < items.Length; index++)
            {
                if (ImageCount(items[index]) is { } had)
                {
                    items[index] = ImagesPrepared(had + added);
                    return string.Join(PartSeparator, items);
                }
            }
        }

        if (IndexOfItem(fields, part, PartSeparator) >= 0)
        {
            return fields;
        }

        return fields.Length == 0 ? part : fields + PartSeparator + part;
    }

    /// <summary>Where <paramref name="item"/> stands whole in the separated <paramref name="list"/>; -1 when it does not.</summary>
    private static int IndexOfItem(string list, string item, string separator)
    {
        for (var at = list.IndexOf(item, StringComparison.Ordinal);
             at >= 0;
             at = list.IndexOf(item, at + 1, StringComparison.Ordinal))
        {
            var end = at + item.Length;
            if ((at == 0 || list.AsSpan(0, at).EndsWith(separator, StringComparison.Ordinal))
                && (end == list.Length || list.AsSpan(end).StartsWith(separator, StringComparison.Ordinal)))
            {
                return at;
            }
        }

        return -1;
    }

    private static string ImagesPrepared(int count) =>
        count == 1 ? "1 image prepared" : $"{count} images prepared";

    private static int? ImageCount(string part)
    {
        if (part == "1 image prepared")
        {
            return 1;
        }

        const string plural = " images prepared";
        return part.EndsWith(plural, StringComparison.Ordinal)
            && int.TryParse(part.AsSpan(0, part.Length - plural.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                ? count
                : null;
    }

    private static string WithReason(string summary, string? reason)
    {
        var trimmed = reason?.Trim();
        return string.IsNullOrEmpty(trimmed) ? summary : $"{summary}{ReasonSeparator}{trimmed}";
    }

    private static string Bound(string summary) =>
        summary.Length <= MaximumLength ? summary : summary[..(MaximumLength - 1)] + "…";

    private static bool IsClaimSourceSnapshot(string propertyName) =>
        propertyName.StartsWith(nameof(CaseEditableData.ClaimSourceId)[..^2], StringComparison.Ordinal)
        && propertyName != nameof(CaseEditableData.ClaimSourceNotes);

    /// <summary>
    /// "vehicle_registration", "VehicleRegistration" and "assessment.outcome" all
    /// read as words: the last dotted segment, split on underscores or capitals,
    /// first letter up.
    /// </summary>
    internal static string Humanise(string name)
    {
        var segment = name[(name.LastIndexOf('.') + 1)..];
        var builder = new System.Text.StringBuilder(segment.Length + 8);
        foreach (var character in segment)
        {
            if (character == '_')
            {
                builder.Append(' ');
            }
            else if (char.IsUpper(character) && builder.Length > 0 && builder[^1] != ' ')
            {
                builder.Append(' ').Append(char.ToLowerInvariant(character));
            }
            else
            {
                builder.Append(builder.Length == 0 ? char.ToUpperInvariant(character) : character);
            }
        }

        return builder.ToString();
    }
}

/// <summary>
/// Validation for the one Case edit. It owns nothing itself: each section is
/// checked by the business owner that already holds that rule —
/// <see cref="CaseDataPolicy"/> for case facts, <see cref="AssessmentPolicy"/>
/// for assessment paths and damage impacts, <see cref="EstimatePolicy"/> and
/// <see cref="RepairSpecificationPolicy"/> for the draft estimate. What this
/// policy adds is the shape of the payload, the union of the assessment paths
/// it writes, the staged image-preparation envelope, and the refusals that
/// only make sense across the whole payload.
/// </summary>
public static class CaseWorkspacePolicy
{
    public const string PolicyKey = "case-workspace-save";
    public const int PolicyVersion = 1;

    public static SaveCaseWorkspaceRequest ValidateAndNormalize(SaveCaseWorkspaceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        CaseLifecycleRules.ValidateMutation(request, requireReason: false);
        if (request.Actor.Kind is not (ActorKind.Staff or ActorKind.Automation))
        {
            throw new InvalidOperationException(
                "Only a staff member or the Automation actor can save the Case workspace.");
        }

        if (request.IsEmpty)
        {
            throw new ArgumentException(
                "A Case save requires at least one submitted section.",
                nameof(request));
        }

        if (request.ImagePreparation is { Edits.Count: 0 })
        {
            throw new ArgumentException(
                "An image preparation section requires at least one image edit.",
                nameof(request));
        }

        // Every assessment path passes the field gate before the transaction
        // opens.
        _ = AssessmentFields(request);

        if (request.Inspection is { } inspection)
        {
            _ = CaseDataPolicy.ResolveInspection(
                inspection.AddressTreatment ?? CaseReportAddressTreatment.Undetermined,
                inspection.Address);
        }

        if (request.Report?.SignOffEngineerId == Guid.Empty)
        {
            throw new ArgumentException(
                "A Sign-off Engineer identifier cannot be empty.",
                nameof(request));
        }

        var validated = request.ReportWording is { } wording
            ? request with { ReportWording = new(ValidateWording(wording.Blocks ?? [])) }
            : request;

        if (validated.Valuation is { GuideEntries: { } guideEntries } valuation)
        {
            validated = validated with
            {
                Valuation = valuation with { GuideEntries = ValidateGuideEntries(guideEntries, validated.Actor) }
            };
        }

        // Recording a calculation against its basis card follows the same
        // selection rules the calculator's preview checks.
        if (validated.Valuation is { Adoption: { } adoption } adopting)
        {
            validated = validated with
            {
                Valuation = adopting with
                {
                    Adoption = ValuationCalculationPolicy.ValidateSelection(adoption, nameof(request))
                }
            };
        }

        return validated.Estimate is { } estimate
            ? validated with { Estimate = ValidateEstimate(estimate, validated) }
            : validated;
    }

    /// <summary>
    /// The guide source cards this save records, each checked by the
    /// valuation policy that owns a card. One source's card for one guide
    /// month is one answer, so the same source and month submitted twice
    /// fails closed instead of letting the submission order decide.
    /// </summary>
    private static List<ValuationDetails> ValidateGuideEntries(
        IReadOnlyList<ValuationDetails> entries,
        ActionActor actor)
    {
        var seen = new HashSet<(ValuationSource, DateOnly?)>();
        var validated = new List<ValuationDetails>(entries.Count);
        foreach (var entry in entries)
        {
            var normalized = ValuationPolicy.ValidateGuideEntry(actor, entry);
            if (!seen.Add((normalized.Source, normalized.GuideMonth)))
            {
                throw new InvalidOperationException(
                    $"The {normalized.Source} valuation for one guide month was submitted more than once.");
            }
            validated.Add(normalized);
        }
        return validated;
    }

    /// <summary>
    /// Every submitted wording block in the one shape the report prints, with
    /// a key named twice refused rather than letting the submission order
    /// decide which change is kept.
    /// </summary>
    private static List<CaseReportWording> ValidateWording(
        IReadOnlyList<CaseReportWording> blocks)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var validated = new List<CaseReportWording>(blocks.Count);
        foreach (var block in blocks)
        {
            var normalized = ReportWordingComposition.Validate(block);
            if (!seen.Add(normalized.Key))
            {
                throw new InvalidOperationException(
                    $"The report wording block '{normalized.Key}' was submitted more than once.");
            }
            validated.Add(normalized);
        }
        return validated;
    }

    /// <summary>
    /// Reconciles a Save with the assessment values system work filled since the page read the
    /// Case (operator, 6 October 2026): the Save posts every control, so a value the page still
    /// shows as it was before the fill is not the operator's answer, and the fill stands. A posted
    /// value equal to the fill changes nothing. Any other posted value would overwrite what the
    /// system wrote unseen, so the Save is refused and the page catches up first.
    /// <paramref name="filledFrom"/> maps each filled path to its value before the first fill
    /// since the page's version; <paramref name="current"/> is the work's current values.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> KeepSystemFills(
        Guid caseId,
        long expectedVersion,
        long caseVersion,
        IReadOnlyDictionary<string, string?> requested,
        IReadOnlyDictionary<string, string?> filledFrom,
        IReadOnlyDictionary<string, string?> current)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(filledFrom);
        ArgumentNullException.ThrowIfNull(current);
        var kept = new Dictionary<string, string?>(requested, StringComparer.Ordinal);
        foreach (var (path, before) in filledFrom)
        {
            if (!requested.TryGetValue(path, out var posted)
                || string.Equals(posted, current.GetValueOrDefault(path), StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(posted, before, StringComparison.Ordinal))
            {
                throw new CaseVersionConflictException(caseId, expectedVersion, caseVersion);
            }

            kept.Remove(path);
        }

        return kept;
    }

    /// <summary>
    /// <see cref="KeepSystemFills"/>' rule for the Inspection date an original
    /// report or a Principal's rule filled since the page's version, which may
    /// have replaced a date: a Save still showing <paramref name="replaced"/>
    /// keeps the fill, one posting the filled date changes nothing, and any
    /// other is refused so the page catches up first. A rule's Received date
    /// and Due by are kept the same way.
    /// </summary>
    public static DateOnly? KeepFilledInspectionDate(
        Guid caseId,
        long expectedVersion,
        long caseVersion,
        DateOnly? posted,
        DateOnly? current,
        DateOnly? replaced) =>
        posted == current || posted == replaced
            ? current
            : throw new CaseVersionConflictException(caseId, expectedVersion, caseVersion);

    /// <summary>
    /// The same reconciliation for the Case's own values. An emptied
    /// box records that staff cleared it, but a box the page showed empty
    /// before system work filled it posts empty too, and that is not staff
    /// emptying it: the fill stands. A value staff typed is theirs, as on any
    /// save. <paramref name="filledFieldNames"/> names each Case-data field
    /// system work filled since the page's version; <paramref name="persisted"/>
    /// is the Case's values as they stand.
    /// </summary>
    public static CaseEditableData KeepSystemCaseDataFills(
        CaseEditableData requested,
        CaseEditableData persisted,
        IReadOnlySet<string> filledFieldNames)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(persisted);
        ArgumentNullException.ThrowIfNull(filledFieldNames);
        bool Kept(string fieldName, object? posted) =>
            posted is null && filledFieldNames.Contains(fieldName);

        var kept = requested;
        if (Kept(CaseDataFieldNames.VehicleRegistration, kept.VehicleRegistration))
        {
            kept = kept with { VehicleRegistration = persisted.VehicleRegistration };
        }
        if (Kept(CaseDataFieldNames.VehicleMake, kept.VehicleMake))
        {
            kept = kept with { VehicleMake = persisted.VehicleMake };
        }
        if (Kept(CaseDataFieldNames.VehicleModel, kept.VehicleModel))
        {
            kept = kept with { VehicleModel = persisted.VehicleModel };
        }
        if (Kept(CaseDataFieldNames.VehicleYear, kept.VehicleYear))
        {
            kept = kept with { VehicleYear = persisted.VehicleYear };
        }
        // The reading's unit was filled with it.
        if (Kept(CaseDataFieldNames.VehicleMileage, kept.VehicleMileage))
        {
            kept = kept with
            {
                VehicleMileage = persisted.VehicleMileage,
                VehicleMileageUnit = persisted.VehicleMileageUnit
            };
        }
        if (Kept(CaseDataFieldNames.ClaimantName, kept.ClaimantName))
        {
            kept = kept with { ClaimantName = persisted.ClaimantName };
        }
        if (Kept(CaseDataFieldNames.ClaimantContactNumber, kept.ClaimantContactNumber))
        {
            kept = kept with { ClaimantContactNumber = persisted.ClaimantContactNumber };
        }
        if (Kept(CaseDataFieldNames.IncidentDate, kept.IncidentDate))
        {
            kept = kept with { IncidentDate = persisted.IncidentDate };
        }
        // A WhatsApp chat's contact filled the party with its version, name
        // and contact details.
        if (Kept(CaseDataFieldNames.ClaimSourceId, kept.ClaimSourceId) && kept.ClaimSourceName is null)
        {
            kept = kept with
            {
                ClaimSourceId = persisted.ClaimSourceId,
                ClaimSourceVersion = persisted.ClaimSourceVersion,
                ClaimSourceName = persisted.ClaimSourceName,
                ClaimSourceContactTelephone = kept.ClaimSourceContactTelephone ?? persisted.ClaimSourceContactTelephone,
                ClaimSourceContactEmailAddress = kept.ClaimSourceContactEmailAddress ?? persisted.ClaimSourceContactEmailAddress
            };
        }
        // A Principal's rule filled In hire.
        if (Kept(CaseDataFieldNames.InHire, kept.InHire))
        {
            kept = kept with { InHire = persisted.InHire };
        }
        if (Kept(CaseDataFieldNames.RepairerId, kept.RepairerId) && kept.RepairerName is null)
        {
            kept = kept with
            {
                RepairerId = persisted.RepairerId,
                RepairerVersion = persisted.RepairerVersion,
                RepairerName = persisted.RepairerName
            };
        }

        return kept;
    }

    /// <summary>
    /// A Principal's rule changed In hire, the Claim Source or the Repairer
    /// since the page's version: <paramref name="replaced"/> is, for each, the
    /// value the page showed before the first such change on this work (empty
    /// for an empty box). A Save still posting that value did not change it,
    /// so the rule's value stands, the chosen contact's version, name and
    /// contact details with it, and the Case's Repairer address as it was;
    /// a value staff chose is theirs, as on any save.
    /// </summary>
    public static CaseEditableData KeepRuleChanges(
        CaseEditableData requested,
        CaseEditableData persisted,
        IReadOnlyDictionary<string, string> replaced)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(persisted);
        ArgumentNullException.ThrowIfNull(replaced);
        bool Unchanged(string fieldName, string posted) =>
            replaced.TryGetValue(fieldName, out var before) && string.Equals(before, posted, StringComparison.Ordinal);
        static string Id(Guid? id) => id?.ToString("D") ?? string.Empty;

        var kept = requested;
        if (Unchanged(CaseDataFieldNames.InHire, kept.InHire switch { true => "true", false => "false", null => string.Empty }))
        {
            kept = kept with { InHire = persisted.InHire };
        }
        // A name typed without a contact record is staff's own entry.
        if (Unchanged(CaseDataFieldNames.ClaimSourceId, Id(kept.ClaimSourceId))
            && (kept.ClaimSourceId is not null || kept.ClaimSourceName is null))
        {
            kept = kept with
            {
                ClaimSourceId = persisted.ClaimSourceId,
                ClaimSourceVersion = persisted.ClaimSourceVersion,
                ClaimSourceName = persisted.ClaimSourceName,
                ClaimSourceContactName = persisted.ClaimSourceContactName,
                ClaimSourceContactTelephone = persisted.ClaimSourceContactTelephone,
                ClaimSourceContactEmailAddress = persisted.ClaimSourceContactEmailAddress
            };
        }
        if (Unchanged(CaseDataFieldNames.RepairerId, Id(kept.RepairerId))
            && (kept.RepairerId is not null || kept.RepairerName is null))
        {
            kept = kept with
            {
                RepairerId = persisted.RepairerId,
                RepairerVersion = persisted.RepairerVersion,
                RepairerName = persisted.RepairerName,
                // The page resolves the address from the link it posts; the
                // Case's address stands with the rule's link.
                RepairerAddress = persisted.RepairerAddress
            };
        }

        return kept;
    }

    /// <summary>
    /// Every assessment path this save writes, normalized once. A path belongs
    /// to exactly one section, so the same path submitted twice fails closed
    /// instead of letting the section order decide.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> AssessmentFields(
        SaveCaseWorkspaceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);

        void Add(string path, string? rawValue)
        {
            if (!fields.TryAdd(path, AssessmentPolicy.NormalizeWritableField(path, rawValue, request.Actor)))
            {
                throw new InvalidOperationException(
                    $"The field '{path}' was submitted by more than one section of the Case save.");
            }
        }

        void AddAll(IReadOnlyDictionary<string, string?>? section, string sectionName)
        {
            if (section is null)
            {
                return;
            }

            foreach (var (path, rawValue) in section)
            {
                if (TypedPaths.Contains(path))
                {
                    throw new InvalidOperationException(
                        $"The field '{path}' is written through the {sectionName} section's own "
                        + "member, not as a free assessment field.");
                }

                Add(path, rawValue);
            }
        }

        AddAll(request.Vehicle?.AssessmentFields, "Vehicle");
        AddAll(request.Damage?.AssessmentFields, "Damage");
        AddAll(request.Valuation?.AssessmentFields, "Valuation");
        AddAll(request.Settlement?.AssessmentFields, "Settlement");
        AddAll(request.Report?.AssessmentFields, "Report");

        if (request.Damage is { } damage && damage.Markers is not null)
        {
            Add(
                AssessmentVocabulary.DamageMarkers,
                AssessmentPolicy.SerializeMarkers(damage.Markers));
        }

        if (request.Inspection is { } inspection)
        {
            Add(AssessmentVocabulary.SettlementStoragePerDay, Money(inspection.StoragePerDay));
            Add(AssessmentVocabulary.CostRecoveryCharge, Money(inspection.RecoveryCharge));
        }

        if (request.Report is { } report)
        {
            Add(
                AssessmentVocabulary.ReportDate,
                report.ReportDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (fields.Count > AssessmentPolicy.MaximumFieldsPerSave)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"A Case save is bounded to {AssessmentPolicy.MaximumFieldsPerSave} assessment fields.");
        }

        return fields;
    }

    /// <summary>
    /// The submitted sections laid over the persisted case facts. A section
    /// that was not submitted leaves its facts alone; a submitted section
    /// replaces every fact it owns, so a null member inside it clears the
    /// stored value.
    /// </summary>
    public static CaseEditableData Overlay(
        CaseEditableData persisted,
        SaveCaseWorkspaceRequest request)
    {
        ArgumentNullException.ThrowIfNull(persisted);
        ArgumentNullException.ThrowIfNull(request);
        var merged = persisted;
        if (request.Overview is { } overview)
        {
            var claimSourceChanged = overview.ClaimSource is null
                || persisted.ClaimSourceId != overview.ClaimSource.ClaimSourceId;
            merged = merged with
            {
                ClaimantName = overview.ClaimantName,
                ClaimantContactNumber = overview.ClaimantContactNumber,
                ClaimantAddress = overview.ClaimantAddress,
                ClaimNumber = overview.ClaimNumber,
                IncidentDate = overview.IncidentDate,
                AccidentCircumstances = overview.AccidentCircumstances,
                PrincipalNotes = overview.PrincipalNotes,
                ClaimSourceNotes = overview.ClaimSourceNotes,
                VatStatus = overview.VatStatus,
                RepairerAddress = overview.RepairerAddress,
                RepairerName = overview.Repairer?.Name,
                RepairerId = overview.Repairer?.DirectoryOrganizationId,
                RepairerVersion = overview.Repairer?.DirectoryOrganizationVersion,
                ClaimSourceId = overview.ClaimSource?.ClaimSourceId,
                ClaimSourceVersion = overview.ClaimSource?.ClaimSourceVersion,
                ClaimSourceName = overview.ClaimSource?.Name,
                ClaimSourceContactName = overview.ClaimSource?.ContactName,
                ClaimSourceContactTelephone = overview.ClaimSource?.ContactTelephone,
                ClaimSourceContactEmailAddress = overview.ClaimSource?.ContactEmailAddress,
                DueBy = overview.DueBy,
                InHire = overview.InHire,
                // Nothing given leaves the date: a Case is never without one.
                ReceivedDate = overview.ReceivedDate ?? persisted.ReceivedDate,
                ClaimSourceOverrideContactName = claimSourceChanged
                    ? null
                    : CaseWorkspaceClaimSource.SubmittedOverride(overview.ClaimSource?.OverrideContactName, overview.ClaimSource?.ContactName)
                        ?? persisted.ClaimSourceOverrideContactName,
                ClaimSourceOverrideContactTelephone = claimSourceChanged
                    ? null
                    : CaseWorkspaceClaimSource.SubmittedOverride(overview.ClaimSource?.OverrideContactTelephone, overview.ClaimSource?.ContactTelephone)
                        ?? persisted.ClaimSourceOverrideContactTelephone,
                ClaimSourceOverrideContactEmailAddress = claimSourceChanged
                    ? null
                    : CaseWorkspaceClaimSource.SubmittedOverride(overview.ClaimSource?.OverrideContactEmailAddress, overview.ClaimSource?.ContactEmailAddress)
                        ?? persisted.ClaimSourceOverrideContactEmailAddress
            };
        }

        if (request.Inspection is { } inspection)
        {
            var (address, mode) = CaseDataPolicy.ResolveInspection(
                inspection.AddressTreatment ?? CaseReportAddressTreatment.Undetermined,
                inspection.Address);
            merged = merged with
            {
                InspectionAddress = address,
                InspectionMode = mode,
                InspectionAddressTreatment = inspection.AddressTreatment,
                InspectionLocationChoice = inspection.Provenance?.SelectedChoice,
                InspectionLocationSource = inspection.Provenance?.SourceKind,
                InspectionLocationSourceId = inspection.Provenance?.DirectorySourceId,
                InspectionLocationSourceVersion = inspection.Provenance?.DirectorySourceVersion,
                InspectionLocationSourceLabel = inspection.Provenance?.DirectorySourceLabel,
                StorageLocation = inspection.StorageLocation,
                InspectionDate = inspection.InspectionDate,
                InspectionDeadline = inspection.InspectionDeadline,
                InspectionVehiclePresent = inspection.VehiclePresent,
                InspectionCondition = inspection.VehicleConditionAtInspection,
                InspectionNotes = inspection.Notes
            };
        }

        if (request.Vehicle is { } vehicle)
        {
            merged = merged with
            {
                VehicleRegistration = vehicle.Registration,
                VehicleMake = vehicle.Make,
                VehicleModel = vehicle.Model,
                VehicleYear = vehicle.Year,
                VehicleMileage = vehicle.Odometer?.OriginalValue,
                VehicleMileageUnit = vehicle.Odometer?.OriginalUnit is { } originalUnit
                    ? CaseOdometer.Format(originalUnit)
                    : null,
                VehicleMileageDisplayUnit = vehicle.Odometer?.DisplayUnit is { } displayUnit
                    ? CaseOdometer.Format(displayUnit)
                    : null
            };
        }

        return merged;
    }

    /// <summary>
    /// Paths a section owns through a typed member. Accepting them again as
    /// free-form assessment fields would give one fact two spellings in one
    /// payload. The Case editor records each of these through its section's
    /// typed member, so each is a path a staff member can confirm.
    /// </summary>
    public static IReadOnlySet<string> TypedPaths { get; } = new HashSet<string>(
        StringComparer.Ordinal)
    {
        AssessmentVocabulary.DamageMarkers,
        AssessmentVocabulary.SettlementStoragePerDay,
        AssessmentVocabulary.CostRecoveryCharge,
        AssessmentVocabulary.ReportDate
    };

    /// <summary>
    /// The specification the save carries, checked by the estimate policy
    /// that owns an editor save (its header, lines, line identities and
    /// author) inside this save's own envelope.
    /// </summary>
    private static CaseWorkspaceEstimate ValidateEstimate(
        CaseWorkspaceEstimate estimate,
        SaveCaseWorkspaceRequest request)
    {
        var validated = EstimatePolicy.ValidateContent(estimate.ToSaveEstimateRequest(request));
        return estimate with
        {
            Details = validated.Details,
            Lines = validated.Lines,
        };
    }

    private static string? Money(decimal? value) =>
        value?.ToString("0.00", CultureInfo.InvariantCulture);
}
