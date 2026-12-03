using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Assessment;

/// <summary>
/// One maintained valuation addition. The amount held here is the manager's
/// suggestion, not a Case figure: selecting the preset copies its identity,
/// version, label and suggested amount onto the Case, where staff may
/// change the copied amount without ever editing this record.
/// </summary>
public sealed record ValuationPreset(
    Guid Id,
    string Label,
    decimal SuggestedAmount,
    bool Active,
    long Version,
    string UpdatedBy,
    DateTimeOffset UpdatedAtUtc)
{
    /// <summary>
    /// When the record was removed from the maintained list. A removed preset
    /// is gone from the list and from any new selection, but it is never
    /// deleted: a recorded valuation keeps its own snapshot of the label and
    /// suggestion, and the history that names this preset stays readable.
    /// </summary>
    public DateTimeOffset? RemovedAtUtc { get; init; }
}

/// <summary>
/// Creates or updates one preset. <see cref="ExpectedVersion"/> 0 creates the
/// record the caller has already minted an identity for, which is what makes
/// a repeated create idempotent; any other value updates the record at
/// exactly that version.
/// </summary>
public sealed record SaveValuationPresetRequest(
    Guid PresetId,
    string Label,
    decimal SuggestedAmount,
    bool Active,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey)
{
    /// <summary>Required for an update; a newly minted preset has no existing scope.</summary>
}

/// <summary>
/// Removes one preset from the maintained list. The removal is a soft one and
/// carries the expected version, operation key and reason.
/// </summary>
public sealed record RemoveValuationPresetRequest(
    Guid PresetId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string? Reason);

public enum ValuationPresetError
{
    NotFound,
    DuplicateLabel,
    VersionConflict,
    OperationConflict,
    NotSelectable,

    /// <summary>The preset was removed, so it can be neither edited nor selected.</summary>
    Removed
}

public sealed class ValuationPresetException(ValuationPresetError error)
    : InvalidOperationException("The valuation preset request could not be completed.")
{
    public ValuationPresetError Error { get; } = error;
}

public interface IValuationPresetStore
{
    /// <summary>The maintained list: every preset that has not been removed.</summary>
    Task<IReadOnlyList<ValuationPreset>> ListAsync(CancellationToken cancellationToken);

    Task<ValuationPreset> SaveAsync(
        SaveValuationPresetRequest request,
        CancellationToken cancellationToken);

    Task<ValuationPreset> RemoveAsync(
        RemoveValuationPresetRequest request,
        CancellationToken cancellationToken);
}

public interface IListValuationPresets
{
    Task<IReadOnlyList<ValuationPreset>> ExecuteAsync(
        ActionActor actor,
        CancellationToken cancellationToken);
}

public interface ISaveValuationPreset
{
    Task<ValuationPreset> ExecuteAsync(
        SaveValuationPresetRequest request,
        CancellationToken cancellationToken);
}

public interface IRemoveValuationPreset
{
    Task<ValuationPreset> ExecuteAsync(
        RemoveValuationPresetRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// One addition as the Case posts it. A preset selection carries the identity
/// and version the Engineer saw, so a maintained record that moved underneath
/// the form is caught rather than silently applied; a custom addition carries
/// no preset and must name itself.
/// </summary>
public sealed record ValuationAdditionSelection(
    Guid PresetId,
    long PresetVersion,
    string? Label,
    decimal Amount)
{
    /// <summary>
    /// Whether this addition is a value increase: a preset always is, and an
    /// Other one, which carries no preset, only once it has a name and an
    /// amount above zero. One short of
    /// either is left out of the calculation and refuses nothing, whoever
    /// posts it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Counts => PresetId != Guid.Empty || OtherCounts(Label, Amount);

    /// <summary>The Other rule of <see cref="Counts"/>, for a row not yet a selection.</summary>
    public static bool OtherCounts(string? label, decimal amount) =>
        amount > 0m && !string.IsNullOrWhiteSpace(label);
}

/// <summary>
/// One addition as it is calculated and recorded: the maintained label and
/// suggestion resolved from the preset record itself, beside the amount the
/// Engineer chose. <see cref="SuggestedAmount"/> is null for a custom
/// addition, which has no maintained suggestion to depart from.
/// </summary>
public sealed record ValuationAddition(
    Guid PresetId,
    long PresetVersion,
    string Label,
    decimal? SuggestedAmount,
    decimal Amount);

/// <summary>
/// Everything the Engineer chose on the calculator, and nothing else. The
/// preview and the Case Save's adoption carry exactly this shape, so what is
/// shown and what is adopted can never be two different selections.
/// </summary>
public sealed record ValuationCalculationSelection(
    Guid GuideValuationId,
    bool CommercialVat,
    decimal? PriorTotalLossPercentage,
    IReadOnlyList<ValuationAdditionSelection> Additions,
    decimal ConditionDeduction)
{
    /// <summary>
    /// The basis when its card is not recorded yet: a guide card typed in the
    /// same edit, which has no identity until the Case Save records it. The
    /// basis is then that source's card as the Save leaves it, and
    /// <see cref="GuideValuationId"/> is empty. A recorded card is chosen by
    /// its identity, whichever source it is.
    /// </summary>
    public ValuationSource? GuideSource { get; init; }

    /// <summary>
    /// The Engineer chose a card (a click on it, or Enter or Space): an
    /// explicit decision that the Save must record or refuse, never drop.
    /// Absent on every other save.
    /// </summary>
    public bool Use { get; init; }
}

/// <summary>
/// The facts the selection is calculated against, all read from their own
/// owners rather than from the form: the guide card and the moment it was
/// last written, the claimant's own VAT position, and the maintained presets.
/// </summary>
public sealed record ValuationCalculationBasis(
    Guid GuideValuationId,
    DateTimeOffset GuideValuationStampUtc,
    decimal GuideRetailValue,
    bool ClaimantVatRegistered,
    IReadOnlyList<ValuationPreset> Presets)
{
    /// <summary>
    /// The additions this Case has already recorded, taken from its own
    /// applied snapshots. They are what makes a recorded valuation immune to
    /// later maintenance: re-applying an addition the Case already carries
    /// reads it back from the record instead of resolving the preset again,
    /// so an amended, disabled or removed preset cannot refuse the Case's own
    /// history.
    /// </summary>
    public IReadOnlyList<ValuationAddition> RecordedAdditions { get; init; } = [];
}

public sealed record ValuationCalculationInput(
    decimal GuideRetailValue,
    bool CommercialVat,
    bool ClaimantVatRegistered,
    decimal? PriorTotalLossPercentage,
    IReadOnlyList<ValuationAddition> Additions,
    decimal ConditionDeduction);

/// <summary>
/// The ordered calculation, kept whole so the recorded snapshot and the
/// on-screen preview are the same numbers in the same order.
/// </summary>
public sealed record ValuationCalculation(
    decimal GuideRetailValue,
    bool CommercialVatApplied,
    decimal CommercialVatAmount,
    decimal ValueIncludingVat,
    decimal? PriorTotalLossPercentage,
    decimal PriorTotalLossAmount,
    IReadOnlyList<ValuationAddition> Additions,
    decimal AdditionsTotal,
    decimal ConditionDeduction,
    decimal Proposal);

/// <summary>What the calculator shows before anything is adopted.</summary>
public sealed record ValuationPreview(
    Guid GuideValuationId,
    ValuationCalculation Calculation);

/// <summary>
/// What the Engineer asks to see. <see cref="GuideRetailValue"/> and
/// <see cref="ClaimantVatRegistered"/> are the figures the Case Save is about
/// to record and adopt from: the basis card's retail as the Engineer has typed
/// it, and the claimant's VAT position as the form holds it. Left out, the
/// preview reads what is recorded. Either way the arithmetic is the one the
/// Save runs (operator, 28 September 2026: the preview is what the Save uses).
/// </summary>
public sealed record PreviewValuationRequest(
    Guid CaseId,
    ActionActor Actor,
    ValuationCalculationSelection Selection)
{
    public decimal? GuideRetailValue { get; init; }

    public bool? ClaimantVatRegistered { get; init; }

    /// <summary>The work whose valuation the Save will record (operator, 2 October 2026).</summary>
    public CaseWorkSelector Work { get; init; } = CaseWorkSelector.Current;
}

/// <summary>
/// One recorded adoption of an Engineer's Value: the basis card it was
/// calculated from, the whole ordered calculation, the value actually
/// accepted, and who accepted it when and why. <see cref="CaseVersion"/> is
/// the Case version this adoption produced, which is the version a later
/// report snapshot cites alongside <see cref="Id"/>. A later correction
/// records a further row against the same basis rather than rewriting this
/// one.
/// </summary>
public sealed record AppliedValuation(
    Guid Id,
    Guid CaseId,
    long CaseVersion,
    Guid GuideValuationId,
    DateTimeOffset GuideValuationStampUtc,
    ValuationCalculation Calculation,
    decimal AcceptedEngineerValue,
    string AcceptedBy,
    DateTimeOffset AcceptedAtUtc,
    string Reason,
    string CalculationPolicyVersion);

public interface IAppliedValuationStore
{
    Task<ValuationCalculationBasis> ReadBasisAsync(
        Guid caseId,
        CaseWorkSelector work,
        Guid guideValuationId,
        CancellationToken cancellationToken);

    /// <summary>
    /// The facts a calculation needs that are not the basis card: the
    /// maintained presets, the additions the Case already carries and the
    /// claimant's recorded VAT position. The retail figure is zero; the caller
    /// supplies the one the Engineer has typed, so a card not yet recorded can
    /// be previewed.
    /// </summary>
    Task<ValuationCalculationBasis> ReadCalculationContextAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AppliedValuation>> ListAppliedAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken);

    /// <summary>
    /// The prior total loss percentage Experian suggests on the selected work
    /// (20 % while no valuation calculation or Engineer's Value is saved), or null.
    /// </summary>
    Task<decimal?> ReadSuggestedPriorTotalLossAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken);
}

public interface IPreviewValuationCalculation
{
    Task<ValuationPreview> ExecuteAsync(
        PreviewValuationRequest request,
        CancellationToken cancellationToken);
}

public interface IListAppliedValuations
{
    Task<IReadOnlyList<AppliedValuation>> ExecuteAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken);

    Task<decimal?> SuggestedPriorTotalLossAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken);
}

/// <summary>
/// The one owner of valuation arithmetic and of the rules that decide which
/// additions may be selected. The Case preview and the Case Save's adoption
/// call exactly these members, so what staff see and what is recorded can
/// never be two calculations.
/// </summary>
public static class ValuationCalculationPolicy
{
    public const string PolicyKey = "case-valuation-calculation";
    public const int PolicyVersion = 1;
    public const decimal CommercialVatRate = 0.20m;
    public const int MaximumAdditions = 20;
    public const int MaximumAdditionLabelLength = 200;
    public const int MaximumReasonLength = 500;

    /// <summary>
    /// The largest suggested amount a valuation preset keeps, the labour-rate
    /// card's maximum.
    /// </summary>
    public const decimal MaximumPresetAmount = 999_999m;

    /// <summary>
    /// The two prior-total-loss reductions the business applies. There is no
    /// free percentage: an unrecognized value is refused rather than rounded
    /// into one of these.
    /// </summary>
    public static readonly IReadOnlyList<decimal> PriorTotalLossPercentages = [0.10m, 0.20m];

    /// <summary>
    /// The prior-total-loss deduction pre-selected when Experian's latest
    /// check recorded a write-off and the work has no saved valuation yet.
    /// </summary>
    public const decimal ExperianPriorTotalLossPercentage = 0.20m;

    /// <summary>
    /// The prior-total-loss percentage pre-selected on a work with no saved
    /// valuation: 20 % when the latest Experian check found a write-off, else null.
    /// </summary>
    public static decimal? PreselectedPriorTotalLossPercentage(
        bool historyCheckPreviousTotalLoss,
        bool hasSavedValuation,
        bool hasEngineerValue) =>
        historyCheckPreviousTotalLoss && !hasSavedValuation && !hasEngineerValue
            ? ExperianPriorTotalLossPercentage
            : null;

    public static string PolicyStamp => $"{PolicyKey}/v{PolicyVersion}";

    /// <summary>The reason an adoption by the Case Save records.</summary>
    public const string AppliedReason = "Engineer's Value applied.";

    /// <summary>
    /// The refusal when a card was chosen and the Engineer's Value box no
    /// longer holds its figure, so no decision is dropped silently (operator,
    /// 9 October 2026).
    /// </summary>
    public const string UseFigureChanged =
        "The Engineer's Value no longer matches the figure you chose to use.";

    /// <summary>
    /// Printed currency. The value itself stays decimal; only what is shown
    /// is a string, and it is invariant so a report, a page and a test all
    /// print the same characters.
    /// </summary>
    public static string FormatMoney(decimal value) =>
        value.ToString("£#,##0.00", CultureInfo.InvariantCulture);

    /// <summary>
    /// V = round(B x 20%) when commercial VAT applies; A = B + V;
    /// T = round(A x p) for a prior total loss; proposal =
    /// round(A - T + additions - condition deduction). Every step rounds to
    /// whole pounds away from zero, which is the order the business works in.
    /// </summary>
    public static ValuationCalculation Calculate(ValuationCalculationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Additions);
        if (input.GuideRetailValue <= 0m)
        {
            throw new InvalidOperationException(
                "A guide retail value is required before a valuation can be calculated.");
        }

        RequireAmount(input.GuideRetailValue, "guide retail value", nameof(input));
        RequireAmount(input.ConditionDeduction, "condition deduction", nameof(input));
        if (input.Additions.Count > MaximumAdditions)
        {
            throw new ArgumentOutOfRangeException(
                nameof(input),
                $"A valuation carries at most {MaximumAdditions} additions.");
        }
        foreach (var addition in input.Additions)
        {
            ArgumentNullException.ThrowIfNull(addition);
            RequireAmount(addition.Amount, "valuation addition", nameof(input));
        }

        var percentage = ValidatePriorTotalLossPercentage(
            input.PriorTotalLossPercentage,
            nameof(input));

        // Registration is the claimant's own VAT position: it does not
        // suppress a commercial addition, it means there was never one to
        // add. The flag is therefore cleared here rather than refused, and
        // the snapshot records that it was not applied.
        var commercialVatApplied = input.CommercialVat && !input.ClaimantVatRegistered;
        var vat = commercialVatApplied ? Whole(input.GuideRetailValue * CommercialVatRate) : 0m;
        var valueIncludingVat = input.GuideRetailValue + vat;
        var priorTotalLoss = percentage is null ? 0m : Whole(valueIncludingVat * percentage.Value);
        var additionsTotal = input.Additions.Sum(addition => addition.Amount);
        var proposal = Whole(
            valueIncludingVat - priorTotalLoss + additionsTotal - input.ConditionDeduction);
        if (proposal < 0m)
        {
            throw new InvalidOperationException(
                "The valuation deductions exceed the value, so there is no figure to apply.");
        }

        return new(
            input.GuideRetailValue,
            commercialVatApplied,
            vat,
            valueIncludingVat,
            percentage,
            priorTotalLoss,
            [.. input.Additions],
            additionsTotal,
            input.ConditionDeduction,
            proposal);
    }

    /// <summary>
    /// Turns what the Case posted into what is calculated and recorded. An
    /// addition the Case has already recorded at exactly that preset identity
    /// and version is read back from its own snapshot, so re-applying a
    /// recorded valuation never re-resolves it. Anything else is a new
    /// selection: its maintained label and suggested amount come from the
    /// preset record rather than from the form, so a stale or tampered copy
    /// cannot enter the snapshot, and a disabled or removed preset stays
    /// readable in history but cannot be selected again.
    /// </summary>
    public static ValuationCalculationInput Resolve(
        ValuationCalculationSelection selection,
        ValuationCalculationBasis basis)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(basis);
        ArgumentNullException.ThrowIfNull(selection.Additions);
        ArgumentNullException.ThrowIfNull(basis.Presets);
        ArgumentNullException.ThrowIfNull(basis.RecordedAdditions);
        return new(
            basis.GuideRetailValue,
            selection.CommercialVat,
            basis.ClaimantVatRegistered,
            selection.PriorTotalLossPercentage,
            [.. selection.Additions.Select(item => Resolve(item, basis))],
            selection.ConditionDeduction);
    }

    /// <summary>
    /// The selection rules both the preview and the adoption apply, so a
    /// figure that would be refused on adoption is refused while it is still
    /// being previewed.
    /// </summary>
    public static ValuationCalculationSelection ValidateSelection(
        ValuationCalculationSelection selection,
        string parameterName)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(selection.Additions);
        if (selection.GuideValuationId == Guid.Empty
            && !(selection.GuideSource is { } source && ValuationSources.IsGuide(source)))
        {
            throw new ArgumentException(
                "A guide valuation must be selected as the basis.",
                parameterName);
        }
        if (selection.Additions.Count > MaximumAdditions)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"A valuation carries at most {MaximumAdditions} additions.");
        }
        RequireAmount(selection.ConditionDeduction, "condition deduction", parameterName);
        ValidatePriorTotalLossPercentage(selection.PriorTotalLossPercentage, parameterName);
        return selection with
        {
            Additions = [.. selection.Additions.Select(NormalizeSelection)]
        };
    }

    public static PreviewValuationRequest ValidatePreview(PreviewValuationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(request));
        }

        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        return request with
        {
            Selection = ValidateSelection(request.Selection, nameof(request))
        };
    }

    /// <summary>
    /// The calculated proposal adopted as the professional finding.
    /// It must be a value the field can hold, so a zero adoption is
    /// refused here rather than at the field write.
    /// </summary>
    public static decimal AcceptedValue(ValuationCalculation calculation)
    {
        ArgumentNullException.ThrowIfNull(calculation);
        var accepted = calculation.Proposal;
        if (accepted <= 0m)
        {
            throw new InvalidOperationException(
                "An Engineer's Value must be greater than zero.");
        }

        return accepted;
    }

    /// <summary>
    /// Whether the Engineer's Value box the Save records still holds the
    /// calculated figure. A different figure typed over it is the Engineer's
    /// own value, so the Save does not record the calculation against a guide
    /// card as its source. A box the Save does not carry, or holds empty, is
    /// no objection.
    /// </summary>
    public static bool IsEngineerValueBox(decimal accepted, string? box) =>
        string.IsNullOrWhiteSpace(box)
        || (decimal.TryParse(box.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var typed)
            && typed == accepted);

    private static ValuationAddition Resolve(
        ValuationAdditionSelection selection,
        ValuationCalculationBasis basis)
    {
        if (selection.PresetId == Guid.Empty)
        {
            return new(
                Guid.Empty,
                0,
                NormalizeLabel(selection.Label, nameof(selection)),
                null,
                selection.Amount);
        }

        // Already recorded on this Case at this very version: the snapshot is
        // the authority for the label and the maintained suggestion, and the
        // Engineer's own amount is the only thing the form still decides.
        var recorded = basis.RecordedAdditions.FirstOrDefault(item =>
            item.PresetId == selection.PresetId
            && item.PresetVersion == selection.PresetVersion);
        if (recorded is not null)
        {
            return recorded with { Amount = selection.Amount };
        }

        var preset = basis.Presets.SingleOrDefault(item => item.Id == selection.PresetId);
        if (preset is null || !preset.Active || preset.RemovedAtUtc is not null)
        {
            throw new ValuationPresetException(ValuationPresetError.NotSelectable);
        }
        if (preset.Version != selection.PresetVersion)
        {
            throw new ValuationPresetException(ValuationPresetError.VersionConflict);
        }

        return new(
            preset.Id,
            preset.Version,
            preset.Label,
            preset.SuggestedAmount,
            selection.Amount);
    }

    private static ValuationAdditionSelection NormalizeSelection(
        ValuationAdditionSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        RequireAmount(selection.Amount, "valuation addition", nameof(selection));
        if (selection.PresetId == Guid.Empty)
        {
            return selection with
            {
                PresetVersion = 0,
                Label = NormalizeLabel(selection.Label, nameof(selection))
            };
        }
        if (selection.PresetVersion <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(selection),
                "A selected valuation preset carries the version it was read at.");
        }

        return selection with { Label = null };
    }

    internal static string NormalizeLabel(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(
                "A custom valuation addition requires a label.",
                parameterName);
        }

        var normalized = value.Trim();
        if (!IsAdditionLabelInRange(normalized))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"A label cannot exceed {MaximumAdditionLabelLength} characters "
                + "or contain control characters.");
        }

        return normalized;
    }

    /// <summary>
    /// Whether a typed addition label is in range once trimmed: at most
    /// <see cref="MaximumAdditionLabelLength"/> characters and no control
    /// character. A blank label is a separate refusal.
    /// </summary>
    public static bool IsAdditionLabelInRange(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var normalized = value.Trim();
        return normalized.Length <= MaximumAdditionLabelLength && !normalized.Any(char.IsControl);
    }

    /// <summary>
    /// Whether a suggested preset amount is in range: £0.00 to
    /// <see cref="MaximumPresetAmount"/>, in whole pence.
    /// </summary>
    public static bool IsPresetAmountInRange(decimal value) =>
        value >= 0m && value <= MaximumPresetAmount && decimal.Round(value, 2) == value;

    private static decimal? ValidatePriorTotalLossPercentage(
        decimal? percentage,
        string parameterName)
    {
        if (percentage is null)
        {
            return null;
        }
        if (!PriorTotalLossPercentages.Contains(percentage.Value))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                "A prior total loss is recorded at 10% or 20%.");
        }

        return percentage;
    }

    internal static string RequireText(string? value, int maximumLength, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A value is required.", parameterName);
        }

        var normalized = value.Trim();
        if (normalized.Length > maximumLength || normalized.Any(char.IsControl))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"The value cannot exceed {maximumLength} characters "
                + "or contain control characters.");
        }

        return normalized;
    }

    /// <summary>
    /// An optional typed reason. Line breaks are the operator's own
    /// paragraphing, so only length is refused here; blank becomes null.
    /// </summary>
    internal static string? NormalizeOptionalReason(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        if (normalized.Length > MaximumReasonLength)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"A reason cannot exceed {MaximumReasonLength} characters.");
        }

        return normalized;
    }

    internal static void RequireAmount(decimal value, string description, string parameterName)
    {
        if (value < 0m || decimal.Round(value, 2) != value)
        {
            throw new ArgumentException(
                $"The {description} must be a non-negative amount with at most two decimal places.",
                parameterName);
        }
    }

    private static decimal Whole(decimal value) =>
        decimal.Round(value, 0, MidpointRounding.AwayFromZero);
}

public sealed class ListValuationPresets(IValuationPresetStore store) : IListValuationPresets
{
    public Task<IReadOnlyList<ValuationPreset>> ExecuteAsync(
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        return store.ListAsync(cancellationToken);
    }
}

public sealed class SaveValuationPreset(IValuationPresetStore store) : ISaveValuationPreset
{
    public Task<ValuationPreset> ExecuteAsync(
        SaveValuationPresetRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ManageWorkflowConfiguration);
        if (request.PresetId == Guid.Empty || request.ExpectedVersion < 0)
        {
            throw new ArgumentException(
                "A valuation preset identity and expected version are required.",
                nameof(request));
        }
        ValuationCalculationPolicy.RequireAmount(
            request.SuggestedAmount,
            "suggested amount",
            nameof(request));
        if (!ValuationCalculationPolicy.IsPresetAmountInRange(request.SuggestedAmount))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "A suggested amount runs from 0 to 999999.");
        }

        return store.SaveAsync(
            request with
            {
                Label = ValuationCalculationPolicy.NormalizeLabel(
                    request.Label,
                    nameof(request)),
                OperationKey = ValuationCalculationPolicy.RequireText(
                    request.OperationKey,
                    100,
                    nameof(request))
            },
            cancellationToken);
    }
}

/// <summary>
/// Removes one preset from the maintained list. The removal is soft: the
/// record stays for the history and the recorded valuations that name it, and
/// only the maintained list and any new selection lose it.
/// </summary>
public sealed class RemoveValuationPreset(IValuationPresetStore store) : IRemoveValuationPreset
{
    public Task<ValuationPreset> ExecuteAsync(
        RemoveValuationPresetRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ManageWorkflowConfiguration);
        if (request.PresetId == Guid.Empty || request.ExpectedVersion <= 0)
        {
            throw new ArgumentException(
                "A valuation preset identity and the version it was read at are required.",
                nameof(request));
        }

        return store.RemoveAsync(
            request with
            {
                OperationKey = ValuationCalculationPolicy.RequireText(
                    request.OperationKey,
                    100,
                    nameof(request)),
                Reason = ValuationCalculationPolicy.NormalizeOptionalReason(
                    request.Reason,
                    nameof(request))
            },
            cancellationToken);
    }
}

/// <summary>
/// Shows the Engineer what the selection comes to. It runs the arithmetic the
/// Save will, from the figures the Save will use: the basis retail as typed
/// and the claimant's VAT position as the form holds it, else as recorded. It
/// writes nothing: the result fills the Engineer's Value box on screen, and
/// the Case Save records that box like any field and, when the Engineer chose
/// to use the calculation or changed it since the page opened, the calculation
/// against its basis card.
/// </summary>
public sealed class PreviewValuationCalculation(IAppliedValuationStore store)
    : IPreviewValuationCalculation
{
    public async Task<ValuationPreview> ExecuteAsync(
        PreviewValuationRequest request,
        CancellationToken cancellationToken)
    {
        request = ValuationCalculationPolicy.ValidatePreview(request);
        var selection = request.Selection;
        ValuationCalculationBasis basis;
        if (request.GuideRetailValue is { } retail)
        {
            // The card as the Engineer has it, which may not be recorded yet.
            basis = (await store.ReadCalculationContextAsync(request.CaseId, request.Work, cancellationToken))
                with
            {
                GuideValuationId = selection.GuideValuationId,
                GuideRetailValue = retail,
            };
        }
        else if (selection.GuideValuationId != Guid.Empty)
        {
            basis = await store.ReadBasisAsync(
                request.CaseId,
                request.Work,
                selection.GuideValuationId,
                cancellationToken);
        }
        else
        {
            throw new InvalidOperationException(
                "A guide retail value is required before a valuation can be calculated.");
        }

        if (request.ClaimantVatRegistered is { } claimantVatRegistered)
        {
            basis = basis with { ClaimantVatRegistered = claimantVatRegistered };
        }

        return new(
            basis.GuideValuationId,
            ValuationCalculationPolicy.Calculate(
                ValuationCalculationPolicy.Resolve(selection, basis)));
    }
}

public sealed class ListAppliedValuations(IAppliedValuationStore store) : IListAppliedValuations
{
    public Task<IReadOnlyList<AppliedValuation>> ExecuteAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        return store.ListAppliedAsync(caseId, work, cancellationToken);
    }

    public Task<decimal?> SuggestedPriorTotalLossAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        return store.ReadSuggestedPriorTotalLossAsync(caseId, work, cancellationToken);
    }
}

/// <summary>
/// Automatic PAV commentary written when a valuation is adopted against Brego
/// or with a prior total loss deduction (operator, 3 December 2026). Follows
/// <see cref="AssessmentPolicy.FillLands"/>: ticks and fills while neither
/// switch nor text was set by staff or Automation, keeps the wording current as
/// later adoptions change source or deduction (and removes it when neither
/// applies), and leaves both alone once staff or Automation edit, empty or
/// untick them.
/// </summary>
public static class ValuationCommentaryFillPolicy
{
    public const string RecorderId = "valuation-commentary-fill";
    public const string BregoSentence = "Value based on Brego";
    public const string PriorTotalLoss10Sentence = "10% deducted for previous total loss.";
    public const string PriorTotalLoss20Sentence = "20% deducted for previous total loss.";

    /// <summary>
    /// Composes the commentary lines for an adopted valuation, or null when
    /// neither Brego nor a prior total loss deduction applies.
    /// </summary>
    public static string? Compose(ValuationSource basisSource, decimal? priorTotalLossPercentage)
    {
        var brego = basisSource == ValuationSource.Brego ? BregoSentence : null;
        var priorTotalLoss = priorTotalLossPercentage switch
        {
            0.10m => PriorTotalLoss10Sentence,
            0.20m => PriorTotalLoss20Sentence,
            null => null,
            _ => throw new ArgumentOutOfRangeException(
                nameof(priorTotalLossPercentage),
                priorTotalLossPercentage,
                "Prior total loss percentage must be 10%, 20% or null.")
        };
        return brego is not null && priorTotalLoss is not null
            ? brego + "\n" + priorTotalLoss
            : brego ?? priorTotalLoss;
    }

    /// <summary>
    /// Whether automatic PAV commentary may land (or be cleared) on the work's
    /// commentary switch and text: fills when untouched, still auto-filled, or
    /// ticked with no commentary text typed; blocked once staff or Automation
    /// untick it, type commentary text, or clear commentary text while leaving
    /// the switch ticked.
    /// </summary>
    public static bool CanFill(
        ActorKind? flagRecordedByKind,
        string? flagRecordedBy,
        string? flagValue,
        ActorKind? textRecordedByKind,
        string? textRecordedBy,
        string? textValue,
        bool textClearedByCaller)
    {
        var tickedWithoutText = string.Equals(flagValue, "true", StringComparison.Ordinal)
            && !string.Equals(flagRecordedBy, RecorderId, StringComparison.Ordinal)
            && textValue is null
            && !textClearedByCaller;
        if ((!AssessmentPolicy.FillLands(flagRecordedByKind, flagRecordedBy) && !tickedWithoutText)
            || !AssessmentPolicy.FillLands(textRecordedByKind, textRecordedBy))
        {
            return false;
        }

        if (textClearedByCaller)
        {
            return false;
        }

        // Clearing an assessment text box removes its row; when a previously
        // cleared switch remains ticked under RecorderId with no text, keep
        // later fills off.
        return !(string.Equals(flagValue, "true", StringComparison.Ordinal)
            && string.Equals(flagRecordedBy, RecorderId, StringComparison.Ordinal)
            && textValue is null);
    }
}
