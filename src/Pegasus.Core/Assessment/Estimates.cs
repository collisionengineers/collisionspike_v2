using System.Globalization;
using System.Text.Json.Serialization;
using Pegasus.Core.AiWork;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Assessment;

/// <summary>
/// Which repairer VAT position the repair spec stands on (B04), recorded on
/// the spec itself, the only owner of the fact. A spec with no recorded
/// status stands on <see cref="RepairerVatStatuses.Default"/> (operator, 19
/// October 2026). <see cref="RepairerVatStatus.Unknown"/> is stored nowhere:
/// live specs and frozen versions were rewritten to Registered, a save
/// refuses it and a restore records <see cref="RepairerVatStatuses.Default"/>.
/// The claimant's VAT position never controls estimate VAT.
/// </summary>
public enum RepairerVatStatus
{
    Unknown,
    Registered,
    NotRegistered,
}

/// <summary>
/// The repairer VAT status a spec stands on when none was recorded, and the
/// statuses staff and the tools may choose. <see cref="RepairerVatStatus.Unknown"/>
/// is the enum's zero value and not a choice.
/// </summary>
public static class RepairerVatStatuses
{
    public const RepairerVatStatus Default = RepairerVatStatus.Registered;

    /// <summary>The refusal for any save whose status is not a choice.</summary>
    public const string NotAChoice = "The repairer VAT status must be Registered or NotRegistered.";

    public static IReadOnlyList<RepairerVatStatus> Choosable { get; } =
        [RepairerVatStatus.Registered, RepairerVatStatus.NotRegistered];

    /// <summary>The names of <see cref="Choosable"/>, which the tool vocabulary lists.</summary>
    public static IReadOnlyList<string> ChoosableNames { get; } =
        [.. Choosable.Select(status => status.ToString())];

    public static bool IsChoosable(RepairerVatStatus status) => Choosable.Contains(status);
}

/// <summary>
/// The cost categories the estimate's VAT percentage applies to. Labour
/// covers panel labour (including Specialist work units) and paint labour;
/// Materials covers row materials and the estimate's additional materials.
/// </summary>
[Flags]
public enum EstimateVatCategories
{
    None = 0,
    Labour = 1,
    Parts = 2,
    Materials = 4,
    Specialist = 8,
    All = Labour | Parts | Materials | Specialist,
}

/// <summary>
/// Which categories the estimate's VAT percentage is charged on, and why.
/// The percentage itself stays on <see cref="EstimateDetails.VatPercent"/>
/// (D9) — this record never carries a second copy of it.
/// <see cref="CategoriesOverridden"/> records that the operator chose the
/// categories by hand instead of taking them from the repairer's status.
/// </summary>
public sealed record EstimateVatPolicy(
    RepairerVatStatus RepairerStatus,
    EstimateVatCategories Categories,
    bool CategoriesOverridden)
{
    /// <summary>Registered charges all four; not registered charges parts and materials.</summary>
    public static EstimateVatCategories DefaultFor(RepairerVatStatus status) => status switch
    {
        RepairerVatStatus.Registered => EstimateVatCategories.All,
        RepairerVatStatus.NotRegistered => EstimateVatCategories.Parts | EstimateVatCategories.Materials,
        RepairerVatStatus.Unknown => EstimateVatCategories.None,
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static EstimateVatPolicy For(RepairerVatStatus status) =>
        new(status, DefaultFor(status), false);

    /// <summary>
    /// The policy a Repair Spec edit records. Categories that were not chosen
    /// by hand follow the repairer's status: a changed status with the saved
    /// categories left as they were takes the new status's own categories
    /// (issue 898). Otherwise the posted categories stand, and they are an
    /// override when they differ from the status's own.
    /// </summary>
    public static EstimateVatPolicy Revised(
        EstimateVatPolicy saved, RepairerVatStatus status, EstimateVatCategories categories)
    {
        ArgumentNullException.ThrowIfNull(saved);
        return status != saved.RepairerStatus && !saved.CategoriesOverridden && categories == saved.Categories
            ? For(status)
            : new(status, categories, categories != DefaultFor(status));
    }

    /// <summary>
    /// The policy a live spec may stand on. A choosable status stands as it
    /// is; Unknown (a version frozen before Registered became the default)
    /// stands on <see cref="RepairerVatStatuses.Default"/>, keeping hand-picked
    /// categories and taking the default's own otherwise.
    /// </summary>
    public EstimateVatPolicy Standing()
    {
        if (RepairerVatStatuses.IsChoosable(RepairerStatus))
        {
            return this;
        }
        var own = DefaultFor(RepairerVatStatuses.Default);
        var categories = CategoriesOverridden ? Categories : own;
        return new(RepairerVatStatuses.Default, categories, categories != own);
    }

    public bool Charges(EstimateVatCategories category) => (Categories & category) == category;
}

/// <summary>
/// The four estimate discounts as fractions in [0,1]: parts, materials,
/// specialist (which also carries off-pattern amounts), and the overall
/// discount applied after the other three.
/// </summary>
public sealed record EstimateDiscounts(
    decimal Parts,
    decimal Materials,
    decimal Specialist,
    decimal Overall)
{
    public static EstimateDiscounts None { get; } = new(0m, 0m, 0m, 0m);
}

/// <summary>
/// The labour rate the estimate was priced at, and the rate card version it
/// was taken from when one exists. One rate prices panel, paint and Specialist
/// work-unit hours (B04); there is no second paint rate in the arithmetic.
/// </summary>
public sealed record EstimateRateSnapshot(
    Guid? RateCardId,
    long? RateCardVersion,
    decimal HourlyRate);

/// <summary>
/// The editable header of one named repair specification on a Case (see
/// docs/product/estimates.md). Money is in pounds to two places;
/// the one labour rate is per hour, lifted by <see cref="RegionalUpliftFactor"/>
/// when the regional uplift is on (v28 P17); the VAT percentage is free per
/// estimate (D9). Materials sit on the lines (v28 P48), so the header carries
/// no materials figure.
/// </summary>
/// <remarks>
/// D9 reconciliation: the B04 plan writes VAT as 20 %, this repository keeps
/// the free per-estimate percentage and computes VAT as
/// <c>Taxable × VatPercent / 100</c>. The percentage never states a
/// repairer's VAT position: an estimate that records no <see cref="Vat"/>
/// policy stands on <see cref="RepairerVatStatuses.Default"/> and charges
/// VAT on all four categories.
/// </remarks>
public sealed record EstimateDetails(
    string Name,
    decimal? LabourRate,
    decimal? OtherCosts,
    decimal VatPercent,
    EstimateDiscounts? Discounts = null,
    EstimateVatPolicy? Vat = null,
    EstimateRateSnapshot? Rate = null,
    bool RegionalUplift = false)
{
    /// <summary>The London and Home Counties uplift on the labour rate (v28 P17): + 15 %.</summary>
    public const decimal RegionalUpliftFactor = 1.15m;

    /// <summary>The rate as typed or as the card gave it, before any uplift.</summary>
    public decimal BaseHourlyRate => Rate?.HourlyRate ?? LabourRate ?? 0m;

    /// <summary>The one rate that prices panel, paint and Specialist work-unit hours, uplifted when the regional uplift is on.</summary>
    public decimal HourlyRate => RegionalUplift ? BaseHourlyRate * RegionalUpliftFactor : BaseHourlyRate;

    public EstimateDiscounts AppliedDiscounts => Discounts ?? EstimateDiscounts.None;

    public EstimateVatPolicy VatPolicy => Vat ?? EstimateVatPolicy.For(RepairerVatStatuses.Default);
}

/// <summary>
/// The estimate editor's line operations. The persisted vocabulary stays
/// <see cref="EstimateLineCodes.Types"/>; this is the one mapping between
/// the two, so neither the screen nor a parser invents its own.
/// </summary>
public enum EstimateOperation
{
    Replace,
    Repair,
    RemoveAndRefit,
    Paint,
    Blend,
    Specialist,
    Other,
}

public static class EstimateOperations
{
    /// <summary>The line type an operation lands as when nothing finer is known.</summary>
    public static string ToLineType(EstimateOperation operation) => operation switch
    {
        EstimateOperation.Replace => "new_part",
        EstimateOperation.Repair => "repair",
        EstimateOperation.RemoveAndRefit => "rnr",
        EstimateOperation.Paint => "paint_repair",
        EstimateOperation.Blend => "paint_blend",
        EstimateOperation.Specialist => "specialist_fixed",
        EstimateOperation.Other => "check_labour",
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    /// <summary>
    /// The line type an operation lands as when its hours are known: a
    /// Specialist line with hours is priced by work units, at the estimate's
    /// rate; one without is a fixed amount.
    /// </summary>
    public static string ToLineType(EstimateOperation operation, decimal? workUnits) =>
        operation == EstimateOperation.Specialist && workUnits > 0m ? "specialist_wu" : ToLineType(operation);

    public static EstimateOperation FromLineType(string lineType) => lineType switch
    {
        "new_part" => EstimateOperation.Replace,
        "repair" => EstimateOperation.Repair,
        "rnr" => EstimateOperation.RemoveAndRefit,
        "paint_new" or "paint_repair" or "paint_prep" => EstimateOperation.Paint,
        "paint_blend" => EstimateOperation.Blend,
        "specialist_fixed" or "specialist_wu" => EstimateOperation.Specialist,
        "check_labour" => EstimateOperation.Other,
        _ => throw new InvalidOperationException($"Unknown estimate line type '{lineType}'."),
    };

    /// <summary>
    /// The line type an edited line keeps. The Case editor offers no choice
    /// finer than <see cref="EstimateOperation"/>, so a stored line it leaves
    /// on the same operation keeps its own kind: a Specialist line by work
    /// units or at a fixed price, which decides whether its hours are priced,
    /// and a paint line's level (new part, repair, preparation). An edit that
    /// names a finer type than the operation's default is that type.
    /// </summary>
    public static string Carry(string editedType, string storedType)
    {
        var operation = FromLineType(editedType);
        return operation == FromLineType(storedType)
            && (operation == EstimateOperation.Specialist
                || string.Equals(editedType, ToLineType(operation), StringComparison.Ordinal))
                ? storedType
                : editedType;
    }

    public static bool TryParse(string? value, out EstimateOperation operation)
    {
        switch (value?.Trim())
        {
            case "Replace": operation = EstimateOperation.Replace; return true;
            case "Repair": operation = EstimateOperation.Repair; return true;
            case "R&I" or "RemoveAndRefit": operation = EstimateOperation.RemoveAndRefit; return true;
            case "Paint": operation = EstimateOperation.Paint; return true;
            case "Blend": operation = EstimateOperation.Blend; return true;
            case "Specialist": operation = EstimateOperation.Specialist; return true;
            case "Other": operation = EstimateOperation.Other; return true;
            default: operation = default; return false;
        }
    }

    /// <summary>
    /// The columns a line type prices (v38 P1, operator, 12 October 2026):
    /// what the editor draws a box for. A Replace line prices a part (its
    /// number, quantity and unit amount), hours and materials; Repair prices
    /// hours and materials; R&amp;I hours alone; Paint and Blend hours, paint
    /// hours and materials; Specialist a quantity, a unit amount, hours and
    /// materials; Other (an included operation) hours alone. A value sitting
    /// in a column its type does not price is still kept and still priced as
    /// <see cref="EstimateTotals.Compute"/> prices it (an off-pattern cell);
    /// the map decides what is drawn, never what is recorded.
    /// </summary>
    public static EstimateLineColumns PricedColumns(EstimateOperation operation) => operation switch
    {
        EstimateOperation.Replace => EstimateLineColumns.PartNumber | EstimateLineColumns.Quantity
            | EstimateLineColumns.UnitAmount | EstimateLineColumns.Hours | EstimateLineColumns.Materials,
        EstimateOperation.Repair => EstimateLineColumns.Hours | EstimateLineColumns.Materials,
        EstimateOperation.RemoveAndRefit => EstimateLineColumns.Hours,
        EstimateOperation.Paint or EstimateOperation.Blend =>
            EstimateLineColumns.Hours | EstimateLineColumns.PaintHours | EstimateLineColumns.Materials,
        EstimateOperation.Specialist => EstimateLineColumns.Quantity | EstimateLineColumns.UnitAmount
            | EstimateLineColumns.Hours | EstimateLineColumns.Materials,
        EstimateOperation.Other => EstimateLineColumns.Hours,
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    /// <summary>The columns a recorded line's type prices; a type the mapping does not know prices Hours alone.</summary>
    public static EstimateLineColumns PricedColumnsOf(string lineType)
    {
        try
        {
            return PricedColumns(FromLineType(lineType));
        }
        catch (InvalidOperationException)
        {
            return EstimateLineColumns.Hours;
        }
    }
}

/// <summary>The figure columns of an estimate line the editor can price (v38 P1).</summary>
[Flags]
public enum EstimateLineColumns
{
    None = 0,
    PartNumber = 1,
    Quantity = 2,
    UnitAmount = 4,
    Hours = 8,
    PaintHours = 16,
    Materials = 32,
}

/// <summary>
/// Glass's included operations: an
/// operation Glass's marks as included in another row's labour lands as an
/// Other line with neither hours nor a price, noted as included in its row.
/// The note is the line's Justification; this is the one place that writes
/// it and the one place that recognises it, so the grid can draw the line as
/// included (v36 item AC, 9 October 2026).
/// </summary>
public static class IncludedOperations
{
    public const string NotePrefix = "Included";

    /// <summary>The note for an included operation: where it is included, when the source says.</summary>
    public static string Note(string? includedIn) =>
        includedIn is null ? "Included; no separate charge." : $"Included in {includedIn}; no separate charge.";

    /// <summary>Whether a line is an included operation: an Other line with no charge whose note says so.</summary>
    public static bool IsIncluded(string type, decimal? workUnits, decimal? price, string? justification) =>
        EstimateOperations.FromLineType(type) == EstimateOperation.Other
        && workUnits is null
        && price is null
        && justification is not null
        && justification.StartsWith(NotePrefix, StringComparison.Ordinal);

    /// <summary>The note's own sentence, without the annotations that may follow it.</summary>
    public static string Sentence(string justification)
    {
        var end = justification.IndexOf('.', StringComparison.Ordinal);
        return end < 0 ? justification : justification[..(end + 1)];
    }
}

/// <summary>
/// One estimate line's values as they stood when the line was imported, so
/// an amendment never erases what the source document said.
/// </summary>
public sealed record EstimateLineOrigin(
    string Type,
    string? Description,
    string? PartNumber,
    int? Quantity,
    decimal? WorkUnits,
    decimal? PaintWorkUnits,
    decimal? Price,
    decimal? Materials);

/// <summary>
/// A value the estimate carries that its own line type does not price —
/// paint hours on a panel line, a unit amount on a labour line. The value is
/// retained and reported, never dropped and never silently re-bucketed.
/// </summary>
public sealed record EstimateAnomaly(
    int Position,
    string Field,
    decimal Value,
    string Reason);

/// <summary>
/// The unrounded arithmetic of one estimate, in the plan's own terms:
/// <c>Category = P(1-dP) + L + Q + M(1-dM) + (S+O)(1-dS)</c>,
/// <c>Net = Category(1-dA)</c>, <c>Taxable</c> the selected discounted
/// categories, <c>Vat = Taxable x VatPercent / 100</c>,
/// <c>Gross = Net + Vat</c>. The five components are already discounted,
/// overall discount included, so they sum to <see cref="Net"/> exactly.
/// </summary>
public sealed record EstimateRawTotals(
    decimal Parts,
    decimal PanelLabour,
    decimal PaintLabour,
    decimal Materials,
    decimal Specialist,
    decimal OffPattern,
    decimal Category,
    decimal Net,
    decimal Taxable,
    decimal Vat,
    decimal Gross);

/// <summary>
/// The printed projection of <see cref="EstimateRawTotals"/>: each of the
/// five components and the VAT rounded independently to two decimals away
/// from zero, printed Net the sum of the printed components, printed Gross
/// printed Net plus printed VAT. A residual penny is never moved into VAT or
/// into a category to make the raw and printed figures agree.
/// </summary>
public sealed record EstimatePrintedTotals(
    decimal Parts,
    decimal PanelLabour,
    decimal PaintLabour,
    decimal Materials,
    decimal Specialist,
    decimal Net,
    decimal Vat,
    decimal Gross)
{
    /// <summary>
    /// Total labour: printed panel labour plus printed paint labour. It is a
    /// sum of printed components, so it reconciles to <see cref="Net"/> with
    /// the parts, materials and specialist figures beside it.
    /// </summary>
    [JsonIgnore]
    public decimal Labour => PanelLabour + PaintLabour;
}

/// <summary>
/// The figures the EVA breakdown prints (<see cref="EstimateTotals.Breakdown"/>):
/// the four categories before any discount, what the discounts took off each,
/// and the three discount rates as fractions. Other is the Specialist category.
/// </summary>
public sealed record EstimatePrintedBreakdown(
    decimal Labour,
    decimal Materials,
    decimal Parts,
    decimal Other,
    decimal LabourDiscount,
    decimal MaterialsDiscount,
    decimal PartsDiscount,
    decimal OtherDiscount,
    decimal LabourDiscountRate,
    decimal MaterialsDiscountRate,
    decimal PartsDiscountRate)
{
    public decimal TotalDiscount => LabourDiscount + MaterialsDiscount + PartsDiscount + OtherDiscount;
}

/// <summary>
/// The one classification of estimate hours. Only hours which the calculation
/// prices at the estimate rate are included in <see cref="PricedTotal"/>;
/// fixed-price Specialist hours remain visible separately.
/// </summary>
public sealed record EstimateHours(
    decimal Replace,
    decimal Repair,
    decimal RemoveAndRefit,
    decimal Check,
    decimal SpecialistPriced,
    decimal Paint,
    decimal Blend,
    decimal UnpricedSpecialist)
{
    /// <summary>Panel-rate hours carried by Paint and Blend rows.</summary>
    public decimal PaintPanel { get; init; }
    public decimal BlendPanel { get; init; }

    public decimal PaintTotal => PaintPanel + Paint;
    public decimal BlendTotal => BlendPanel + Blend;
    public decimal PricedPanel =>
        Replace + Repair + RemoveAndRefit + Check + SpecialistPriced + PaintPanel + BlendPanel;
    public decimal PricedPaint => Paint + Blend;
    public decimal PricedTotal => PricedPanel + PricedPaint;

    public static EstimateHours Of(RepairSpecificationVersion estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        decimal replace = 0m, repair = 0m, removeAndRefit = 0m, check = 0m;
        decimal specialistPriced = 0m, paint = 0m, blend = 0m, unpricedSpecialist = 0m;
        decimal paintPanel = 0m, blendPanel = 0m;
        foreach (var line in estimate.Lines)
        {
            var operation = EstimateOperations.FromLineType(line.Type);
            switch (operation)
            {
                case EstimateOperation.Replace: replace += line.WorkUnits ?? 0m; break;
                case EstimateOperation.Repair: repair += line.WorkUnits ?? 0m; break;
                case EstimateOperation.RemoveAndRefit: removeAndRefit += line.WorkUnits ?? 0m; break;
                case EstimateOperation.Other: check += line.WorkUnits ?? 0m; break;
                case EstimateOperation.Specialist:
                    if (line.Type == "specialist_wu")
                    {
                        specialistPriced += line.WorkUnits ?? 0m;
                    }
                    else
                    {
                        unpricedSpecialist += line.WorkUnits ?? 0m;
                    }
                    break;
                case EstimateOperation.Paint:
                    paintPanel += line.WorkUnits ?? 0m;
                    paint += line.PaintWorkUnits ?? 0m;
                    break;
                case EstimateOperation.Blend:
                    blendPanel += line.WorkUnits ?? 0m;
                    blend += line.PaintWorkUnits ?? 0m;
                    break;
                default:
                    throw new InvalidOperationException($"Unknown estimate operation '{operation}'.");
            }
        }
        return new(replace, repair, removeAndRefit, check, specialistPriced, paint, blend, unpricedSpecialist)
        {
            PaintPanel = paintPanel,
            BlendPanel = blendPanel,
        };
    }
}

/// <summary>
/// The single owner of estimate money (see
/// docs/product/estimates.md). Nothing else in the application adds up an estimate.
/// </summary>
public sealed record EstimateTotals(
    EstimateRawTotals Raw,
    EstimatePrintedTotals Printed,
    EstimateVatPolicy VatPolicy,
    decimal VatPercent,
    int CalculationPolicyVersion,
    IReadOnlyList<EstimateAnomaly> OffPattern)
{
    public static EstimateTotals Compute(RepairSpecificationVersion estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        var details = estimate.Details;
        var discounts = details.AppliedDiscounts;
        var rate = details.HourlyRate;
        var anomalies = new List<EstimateAnomaly>();
        var hours = EstimateHours.Of(estimate);
        var (parts, materials, specialist, offPattern) = Sum(estimate, anomalies);

        var panelLabour = hours.PricedPanel * rate;
        var paintLabour = hours.PricedPaint * rate;
        var discountedParts = parts * (1m - discounts.Parts);
        var discountedMaterials = materials * (1m - discounts.Materials);
        var discountedSpecialist = (specialist + offPattern) * (1m - discounts.Specialist);
        var category = discountedParts + panelLabour + paintLabour + discountedMaterials + discountedSpecialist;
        var overall = 1m - discounts.Overall;

        var rawParts = discountedParts * overall;
        var rawPanelLabour = panelLabour * overall;
        var rawPaintLabour = paintLabour * overall;
        var rawMaterials = discountedMaterials * overall;
        var rawSpecialist = discountedSpecialist * overall;
        var net = category * overall;

        var policy = details.VatPolicy;
        var taxable =
            (policy.Charges(EstimateVatCategories.Parts) ? rawParts : 0m)
            + (policy.Charges(EstimateVatCategories.Labour) ? rawPanelLabour + rawPaintLabour : 0m)
            + (policy.Charges(EstimateVatCategories.Materials) ? rawMaterials : 0m)
            + (policy.Charges(EstimateVatCategories.Specialist) ? rawSpecialist : 0m);
        var vat = taxable * details.VatPercent / 100m;

        var raw = new EstimateRawTotals(
            rawParts, rawPanelLabour, rawPaintLabour, rawMaterials, rawSpecialist,
            offPattern, category, net, taxable, vat, net + vat);

        var printedParts = Pence(rawParts);
        var printedPanelLabour = Pence(rawPanelLabour);
        var printedPaintLabour = Pence(rawPaintLabour);
        var printedMaterials = Pence(rawMaterials);
        var printedSpecialist = Pence(rawSpecialist);
        var printedNet = printedParts + printedPanelLabour + printedPaintLabour
            + printedMaterials + printedSpecialist;
        var printedVat = Pence(vat);
        var printed = new EstimatePrintedTotals(
            printedParts, printedPanelLabour, printedPaintLabour, printedMaterials,
            printedSpecialist, printedNet, printedVat, printedNet + printedVat);

        return new(
            raw, printed, policy, details.VatPercent,
            RepairSpecificationPolicy.PolicyVersion, anomalies);
    }

    /// <summary>
    /// The EVA breakdown's figures: each
    /// category before any discount, printed to the penny, and what its
    /// discounts took off it, its share of the overall discount included.
    /// Each discount is the category before discount less the printed
    /// component, so the categories less the Total Disc are the printed Net
    /// exactly. Labour carries no discount of its own, so its rate is nought.
    /// </summary>
    public static EstimatePrintedBreakdown Breakdown(RepairSpecificationVersion estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        var details = estimate.Details;
        var discounts = details.AppliedDiscounts;
        var hours = EstimateHours.Of(estimate);
        var (parts, materials, specialist, offPattern) = Sum(estimate, []);
        var printed = Compute(estimate).Printed;

        var labour = Pence(hours.PricedPanel * details.HourlyRate) + Pence(hours.PricedPaint * details.HourlyRate);
        var beforeMaterials = Pence(materials);
        var beforeParts = Pence(parts);
        var other = Pence(specialist + offPattern);
        return new(
            labour, beforeMaterials, beforeParts, other,
            labour - printed.Labour,
            beforeMaterials - printed.Materials,
            beforeParts - printed.Parts,
            other - printed.Specialist,
            LabourDiscountRate: 0m,
            MaterialsDiscountRate: discounts.Materials,
            PartsDiscountRate: discounts.Parts);
    }

    /// <summary>
    /// The undiscounted parts, materials, fixed Specialist (the header's other
    /// costs included) and off-pattern amounts of an estimate's lines, noting
    /// each value its line type does not price.
    /// </summary>
    private static (decimal Parts, decimal Materials, decimal Specialist, decimal OffPattern) Sum(
        RepairSpecificationVersion estimate, List<EstimateAnomaly> anomalies)
    {
        decimal parts = 0m;
        decimal materials = 0m;
        decimal specialist = estimate.Details.OtherCosts ?? 0m;
        decimal offPattern = 0m;
        foreach (var line in estimate.Lines)
        {
            var operation = EstimateOperations.FromLineType(line.Type);
            var quantity = line.Quantity is { } supplied && supplied > 0 ? supplied : 1;
            var amount = (line.Price ?? 0m) * quantity;
            materials += line.Materials ?? 0m;

            switch (operation)
            {
                case EstimateOperation.Replace:
                    parts += amount;
                    break;
                case EstimateOperation.Specialist:
                    if (line.Type == "specialist_wu")
                    {
                        offPattern += OffPatternAmount(line, amount, anomalies);
                    }
                    else
                    {
                        specialist += amount;
                        if (line.WorkUnits is { } fixedHours && fixedHours != 0m)
                        {
                            anomalies.Add(new(
                                line.Position, "hours", fixedHours,
                                "Hours on a fixed-price Specialist line are retained but not priced."));
                        }
                    }
                    break;
                case EstimateOperation.Paint or EstimateOperation.Blend:
                    offPattern += OffPatternAmount(line, amount, anomalies);
                    break;
                default:
                    offPattern += OffPatternAmount(line, amount, anomalies);
                    break;
            }

            if (operation is not (EstimateOperation.Paint or EstimateOperation.Blend)
                && line.PaintWorkUnits is { } strayPaintHours && strayPaintHours != 0m)
            {
                anomalies.Add(new(
                    line.Position, "paint hours", strayPaintHours,
                    "Paint hours on a line that is not Paint or Blend are retained but not priced."));
            }
        }
        return (parts, materials, specialist, offPattern);
    }

    private static decimal OffPatternAmount(
        CaseEstimateLineRecord line, decimal amount, List<EstimateAnomaly> anomalies)
    {
        if (amount == 0m)
        {
            return 0m;
        }
        anomalies.Add(new(
            line.Position, "unit amount", amount,
            "A unit amount on a line that prices no part is retained in specialist treatment."));
        return amount;
    }

    private static decimal Pence(decimal value) =>
        decimal.Round(value, 2, MidpointRounding.AwayFromZero);

}

/// <summary>
/// Validation and actor rules for named estimates. Changing an estimate is
/// casework, for staff and the Automation actor alike (operator, 7 October
/// 2026); an estimate the Automation actor creates is an <c>AiDraft</c>, and
/// may cite the Estimate job it fulfils. Only staff put an estimate in use
/// (<see cref="RepairSpecificationPolicy.RequireStaffAuthor"/>). Every live
/// estimate, the Current one included, is edited in place.
/// </summary>
public static class EstimatePolicy
{
    public const int MaximumNameLength = 100;
    public const decimal DefaultVatPercent = 20m;
    public const string CopySuffix = " copy";

    /// <summary>
    /// The editor posts stable line identities, not a copy of hidden source
    /// evidence. Resolve that evidence only after the operation replay check.
    /// A line's guide code, betterment, evidence label and justification are
    /// carried unless the save supplies its own; its source provenance always
    /// is. A line keeps its stored type unless the edit changed the operation
    /// (<see cref="EstimateOperations.Carry"/>), and its stored hours while the
    /// posted figure is still their <see cref="EditorHoursDecimals"/> reading.
    /// </summary>
    public static SaveEstimateRequest ApplyEditorEvidence(
        SaveEstimateRequest request, RepairSpecificationVersion? existing, DateTimeOffset savedAtUtc)
    {
        var details = RetainEditorRate(request.Details, existing?.Details);
        if (request.ExistingLineIds is not { } identities)
        {
            return request with { Details = details };
        }
        var previousLines = existing?.Lines.ToDictionary(line => line.Id)
            ?? new Dictionary<Guid, CaseEstimateLineRecord>();
        var lines = request.Lines.Select((line, index) =>
        {
            if (identities[index] is not { } lineId)
            {
                return line;
            }
            if (!previousLines.TryGetValue(lineId, out var previous))
            {
                throw new InvalidOperationException("An estimate line changed before this edit was saved.");
            }
            var carried = line with
            {
                Type = EstimateOperations.Carry(line.Type, previous.Type),
                WorkUnits = CarryHours(line.WorkUnits, previous.WorkUnits),
                PaintWorkUnits = CarryHours(line.PaintWorkUnits, previous.PaintWorkUnits),
                GuideCode = line.GuideCode ?? previous.GuideCode,
                // The line normalizer clears To be confirmed on a priced line.
                Unpriced = previous.Unpriced || line.Unpriced,
                Betterment = line.Betterment ?? previous.Betterment,
                EvidenceLabel = line.EvidenceLabel ?? previous.EvidenceLabel,
                Justification = line.Justification ?? previous.Justification,
                Origin = previous.Origin,
                SourceDocumentIdentity = previous.SourceDocumentIdentity,
                SourceDocumentVersionId = previous.SourceDocumentVersionId,
                SourceDocumentSha256 = previous.SourceDocumentSha256,
                SourceRowIdentity = previous.SourceRowIdentity,
            };
            var (amendedBy, amendedAtUtc) = StampAmendment(
                carried, previous, request.Actor.SubjectId, savedAtUtc);
            return carried with { AmendedBy = amendedBy, AmendedAtUtc = amendedAtUtc };
        }).ToArray();
        return request with
        {
            Lines = AssessmentPolicy.NormalizeRepairSpecificationLines(lines),
            Details = details,
            Source = existing?.Source ?? request.Source,
            AiJobId = existing?.AiJobId ?? request.AiJobId,
        };
    }

    /// <summary>
    /// The spec an editor save would record, unsaved: what the Target % of
    /// value preview scales (issue 897). The edit is read on the Case save's
    /// own terms, its content checked by <see cref="ValidateContent"/> and
    /// its lines carried from the saved spec by <see cref="ApplyEditorEvidence"/>,
    /// so a line keeps the Specialist sub-type the save keeps. A preview
    /// records nothing, so it carries no command envelope.
    /// </summary>
    public static RepairSpecificationVersion Edited(
        Guid caseId,
        ActionActor actor,
        RepairSpecificationVersion? saved,
        EstimateDetails details,
        IReadOnlyList<EstimateLineInput> lines,
        IReadOnlyList<Guid?>? existingLineIds,
        DateTimeOffset at)
    {
        var edit = ValidateContent(new SaveEstimateRequest(
            caseId, 0, actor, string.Empty, string.Empty, string.Empty, saved?.SpecificationId, details, lines,
            new(RepairSpecificationSourceRoute.Manual, null, null, null), ExistingLineIds: existingLineIds));
        var recorded = ApplyEditorEvidence(edit, saved, at);
        return Provisional(caseId, saved, recorded.Details, recorded.Lines, at);
    }

    /// <summary>
    /// A spec's header and lines as an unsaved Draft of the saved spec (or of
    /// a new one): what Supplementary compares and the preview scales.
    /// </summary>
    public static RepairSpecificationVersion Provisional(
        Guid caseId,
        RepairSpecificationVersion? saved,
        EstimateDetails details,
        IReadOnlyList<EstimateLineInput> lines,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(details);
        ArgumentNullException.ThrowIfNull(lines);
        return new(
            saved?.SpecificationId ?? Guid.Empty, caseId, saved?.Version ?? 1, RepairSpecificationState.Draft,
            saved?.Source ?? new(RepairSpecificationSourceRoute.Manual, null, null, null),
            [.. lines.Select((line, index) => new CaseEstimateLineRecord(
                Guid.Empty, index + 1, line.Type, line.GuideCode, line.Description, line.WorkUnits, line.Price,
                line.Unpriced, line.PartNumber, line.Betterment, line.EvidenceLabel, line.Justification,
                ActorKind.Staff, string.Empty, at,
                line.PaintWorkUnits, line.Quantity, line.Materials))],
            string.Empty, at, details);
    }

    /// <summary>
    /// A rate-card snapshot is server evidence. An editor may carry the exact
    /// persisted snapshot through an unchanged rate, but cannot manufacture or
    /// alter it. A new card selection is resolved by the persistence store.
    /// </summary>
    public static EstimateDetails RetainEditorRate(EstimateDetails submitted, EstimateDetails? existing)
    {
        var persisted = existing?.Rate;
        if (submitted.Rate is not null && submitted.Rate != persisted)
        {
            throw new ArgumentException(
                "The labour-rate card snapshot changed. Reload the estimate before saving.");
        }

        return submitted with
        {
            Rate = persisted is { } card && submitted.LabourRate == card.HourlyRate
                ? card
                : null,
        };
    }

    /// <summary>
    /// Amendment attribution for one saved estimate line. An editor replaces
    /// the whole line collection on save, so a line that came back unchanged
    /// keeps the attribution it already carried, while a line whose editable
    /// values moved names the operator who moved them and when. The caller
    /// supplies the actor and the server's time; this policy decides.
    /// </summary>
    public static (string? AmendedBy, DateTimeOffset? AmendedAtUtc) StampAmendment(
        EstimateLineInput saved,
        CaseEstimateLineRecord loaded,
        string actor,
        DateTimeOffset amendedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        return IsAmendmentUnchanged(saved, loaded)
            ? (loaded.AmendedBy, loaded.AmendedAtUtc)
            : (actor, amendedAtUtc);
    }

    /// <summary>
    /// Whether an editor save, with its evidence carried and its rate card
    /// resolved, is the estimate exactly as recorded: the same lines in the
    /// same order, no line amended, the same header and the same supplementary
    /// statement. The one Case Save posts the whole editor every time, so an
    /// estimate nobody touched is left as it is rather than rewritten — which
    /// would restamp its lines' provenance and stale a report it pinned.
    /// </summary>
    public static bool IsUnchanged(SaveEstimateRequest evidenced, RepairSpecificationVersion? existing)
    {
        ArgumentNullException.ThrowIfNull(evidenced);
        if (existing is null
            || evidenced.EstimateId != existing.SpecificationId
            || evidenced.ExistingLineIds is not { } identities
            || evidenced.Lines.Count != existing.Lines.Count
            || identities.Count != existing.Lines.Count)
        {
            return false;
        }
        for (var index = 0; index < existing.Lines.Count; index++)
        {
            if (identities[index] != existing.Lines[index].Id
                || !IsAmendmentUnchanged(evidenced.Lines[index], existing.Lines[index]))
            {
                return false;
            }
        }
        var posted = evidenced.Details;
        var recorded = existing.Details;
        return string.Equals(posted.Name, recorded.Name, StringComparison.Ordinal)
            && posted.LabourRate == recorded.LabourRate
            && posted.Rate == recorded.Rate
            && posted.RegionalUplift == recorded.RegionalUplift
            && posted.OtherCosts == recorded.OtherCosts
            && posted.VatPercent == recorded.VatPercent
            && posted.AppliedDiscounts == recorded.AppliedDiscounts
            && posted.VatPolicy == recorded.VatPolicy
            && evidenced.Supplementary == existing.Supplementary;
    }

    /// <summary>
    /// The eight values an operator can change on a line. The operation is
    /// compared in the editor's vocabulary, because the Case editor offers no
    /// finer choice than <see cref="EstimateOperation"/>: an imported
    /// <c>paint_new</c> line the operator never touched comes back as
    /// <c>paint_repair</c>, and that is not an amendment.
    /// </summary>
    public static bool IsAmendmentUnchanged(EstimateLineInput saved, CaseEstimateLineRecord loaded)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(loaded);
        return EstimateOperations.FromLineType(saved.Type) == EstimateOperations.FromLineType(loaded.Type)
            && string.Equals(saved.Description, loaded.Description, StringComparison.Ordinal)
            && string.Equals(saved.PartNumber, loaded.PartNumber, StringComparison.Ordinal)
            && saved.Quantity == loaded.Quantity
            && saved.WorkUnits == loaded.WorkUnits
            && saved.PaintWorkUnits == loaded.PaintWorkUnits
            && saved.Materials == loaded.Materials
            && saved.Price == loaded.Price;
    }

    /// <summary>
    /// The editor shows hours to two decimal places (v36 item X). A line whose
    /// posted figure is still that two-decimal reading of its stored hours was
    /// not moved by the operator and keeps its stored precision.
    /// </summary>
    private static decimal? CarryHours(decimal? submitted, decimal? previous) =>
        submitted is { } hours && previous is { } stored
        && hours == decimal.Round(stored, EditorHoursDecimals, MidpointRounding.AwayFromZero)
            ? stored
            : submitted;

    /// <summary>
    /// The decimals the editor reads and shows hours to; stored hours
    /// keep <see cref="WorkUnitDecimals"/>.
    /// </summary>
    public const int EditorHoursDecimals = 2;

    /// <summary>An hours box's text: the figure to <see cref="EditorHoursDecimals"/> decimals.</summary>
    public static string EditorHoursText(decimal hours) =>
        hours.ToString("F" + EditorHoursDecimals, CultureInfo.InvariantCulture);

    /// <summary>An hours box's <c>step</c>: one unit of <see cref="EditorHoursDecimals"/>'s last decimal.</summary>
    public static string EditorHoursStep { get; } =
        new decimal(1, 0, 0, false, EditorHoursDecimals).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The precision an estimate line's hours are kept to. A provider states
    /// time in its own unit — Glass's in sixtieths of an hour or work units,
    /// Audatex in work units to its printed time basis — and the import
    /// converts it to hours, so B04 retains the converted figure instead of
    /// rounding it to the editor's 0.01 step, and the persisted column is
    /// <c>decimal(18,6)</c>.
    /// </summary>
    public const int WorkUnitDecimals = 6;

    /// <summary>The bound on one line's hours; beyond it the figure is not time.</summary>
    public const decimal MaximumLineWorkUnits = 1_000m;

    public static EstimateDetails ValidateDetails(EstimateDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        var name = details.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException("An estimate name is required.", nameof(details));
        }
        if (name.Length > MaximumNameLength || name.Any(char.IsControl))
        {
            throw new ArgumentException(
                $"An estimate name cannot exceed {MaximumNameLength} characters or contain control characters.",
                nameof(details));
        }
        Money(details.LabourRate, "labour rate");
        Money(details.OtherCosts, "other costs");
        if (details.VatPercent is < 0 or > 100 || decimal.Round(details.VatPercent, 2) != details.VatPercent)
        {
            throw new ArgumentException(
                "The VAT percentage must be between 0 and 100 with at most two decimal places.",
                nameof(details));
        }
        if (details.Discounts is { } discounts)
        {
            ValidateDiscounts(discounts);
        }
        if (details.Vat is { } vat)
        {
            ValidateVatPolicy(vat);
        }
        if (details.Rate is { } rate)
        {
            Money(rate.HourlyRate, "labour rate");
        }
        return details with { Name = name };
    }

    /// <summary>
    /// Every discount is a fraction of one, in [0,1], to at most four
    /// decimal places — the precision the estimate header stores.
    /// </summary>
    public static EstimateDiscounts ValidateDiscounts(EstimateDiscounts discounts)
    {
        ArgumentNullException.ThrowIfNull(discounts);
        Fraction(discounts.Parts, "parts discount");
        Fraction(discounts.Materials, "materials discount");
        Fraction(discounts.Specialist, "specialist discount");
        Fraction(discounts.Overall, "overall discount");
        return discounts;
    }

    /// <summary>
    /// The status must be a choice, whoever saves. Categories
    /// that were not overridden by hand must be the repairer status's own
    /// defaults, so the recorded policy and the status can never disagree
    /// about why VAT is charged.
    /// </summary>
    public static EstimateVatPolicy ValidateVatPolicy(EstimateVatPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!RepairerVatStatuses.IsChoosable(policy.RepairerStatus))
        {
            throw new ArgumentException(RepairerVatStatuses.NotAChoice, nameof(policy));
        }
        if ((policy.Categories & ~EstimateVatCategories.All) != 0)
        {
            throw new ArgumentException("Unknown estimate VAT categories.", nameof(policy));
        }
        if (!policy.CategoriesOverridden
            && policy.Categories != EstimateVatPolicy.DefaultFor(policy.RepairerStatus))
        {
            throw new ArgumentException(
                "VAT categories that differ from the repairer's status must be recorded as an override.",
                nameof(policy));
        }
        return policy;
    }

    private static void Fraction(decimal value, string description)
    {
        if (value is < 0m or > 1m || decimal.Round(value, 4) != value)
        {
            throw new ArgumentException(
                $"The {description} must be a fraction between 0 and 1 with at most four decimal places.",
                nameof(value));
        }
    }

    public static SaveEstimateRequest ValidateSave(SaveEstimateRequest request)
    {
        CaseLifecycleRules.ValidateMutation(request);
        return ValidateContent(request);
    }

    /// <summary>
    /// The estimate's own content: its header, lines, line identities, source
    /// and author. The Case save carries an estimate inside its own envelope,
    /// so it checks this part alone; <see cref="ValidateSave"/> adds the
    /// command's envelope.
    /// </summary>
    public static SaveEstimateRequest ValidateContent(SaveEstimateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Lines);
        if (request.ExistingLineIds is { } identities)
        {
            var suppliedIds = identities.OfType<Guid>().ToArray();
            if (identities.Count != request.Lines.Count || suppliedIds.Contains(Guid.Empty)
                || suppliedIds.Distinct().Count() != suppliedIds.Length
                || (request.EstimateId is null && suppliedIds.Length > 0))
            {
                throw new ArgumentException("The editor's line identities do not match this estimate.", nameof(request));
            }
        }
        if (request.EstimateId == Guid.Empty || request.AiJobId == Guid.Empty)
        {
            throw new ArgumentException("An identifier cannot be empty when supplied.", nameof(request));
        }
        var source = RepairSpecificationPolicy.ValidateSource(request.Source);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        if (request.Actor.Kind == ActorKind.Automation
            && source.Route != RepairSpecificationSourceRoute.AiDraft)
        {
            throw new InvalidOperationException(
                "An estimate the Automation actor types in is an AI draft.");
        }
        return request with
        {
            Details = ValidateDetails(request.Details),
            Lines = AssessmentPolicy.NormalizeRepairSpecificationLines(request.Lines),
            Source = source,
        };
    }

    public static void RequireImportActor(ActionActor actor) =>
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);

    /// <summary>
    /// A document import is not an AI-draft save; it records a source-backed
    /// estimate, either a new one or onto the live spec it names (a Glass's
    /// return for its spec, or a document import onto the selected spec).
    /// </summary>
    public static SaveEstimateRequest ValidateImportedSave(SaveEstimateRequest request)
    {
        CaseLifecycleRules.ValidateMutation(request);
        RequireImportActor(request.Actor);
        // An import creates a source-backed spec or lands on a live one
        // (v38 P3): it never carries editor identities or an AI job.
        if (request.AiJobId is not null || request.ExistingLineIds is not null
            || !RepairSpecificationPolicy.IsDocumentRoute(request.Source.Route))
        {
            throw new InvalidOperationException("A retained document import records a source-backed estimate only.");
        }
        return request with
        {
            Details = ValidateDetails(request.Details),
            Lines = AssessmentPolicy.NormalizeRepairSpecificationLines(request.Lines),
            Source = RepairSpecificationPolicy.ValidateSource(request.Source),
        };
    }

    /// <summary>
    /// One estimate line's money and time. The shared line normalizer calls
    /// this for every path that writes an estimate line, so panel hours,
    /// paint hours and row materials have exactly one rule between the
    /// editor, the importers and the assessment draft.
    /// </summary>
    public static void ValidateLineAmounts(EstimateLineInput line)
    {
        ArgumentNullException.ThrowIfNull(line);
        WorkUnits(line.WorkUnits, "work units");
        WorkUnits(line.PaintWorkUnits, "paint work units");
        Money(line.Materials, "line materials amount");
    }

    private static void WorkUnits(decimal? value, string description)
    {
        if (value is { } hours
            && (hours < 0 || hours > MaximumLineWorkUnits
                || decimal.Round(hours, WorkUnitDecimals) != hours))
        {
            throw new ArgumentException(
                $"Estimate {description} must be between 0 and {MaximumLineWorkUnits} "
                + $"with at most {WorkUnitDecimals} decimal places.",
                nameof(value));
        }
    }

    /// <summary>
    /// A job an estimate cites must be an Estimate job on this case. Citing
    /// one is optional (operator, 7 October 2026): a job is how an external
    /// agent picks up work, not a precondition of saving an estimate.
    /// </summary>
    public static void ValidateCitedJob(AiJobRecord? job, SaveEstimateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (job is null)
        {
            throw new InvalidOperationException("The cited AI job was not found.");
        }
        if (job.Kind != AiJobKind.Estimate || job.SubjectId != request.CaseId)
        {
            throw new InvalidOperationException("The cited AI job is not an Estimate job on this case.");
        }
    }

    /// <summary>
    /// Discard deletes a spec, so the one the Case uses cannot be discarded;
    /// switch to another first.
    /// </summary>
    public static void ValidateDiscard(RepairSpecificationVersion estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        if (estimate.IsCurrent)
        {
            throw new InvalidOperationException("The repair spec in use cannot be discarded.");
        }
    }

    /// <summary>
    /// Use repair spec switches the Case to another live estimate:
    /// an older one, a copy or an AI draft. A new staff estimate is already in
    /// use when it is created.
    /// </summary>
    public static void ValidateSetCurrent(RepairSpecificationVersion estimate, ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        RepairSpecificationPolicy.RequireStaffAuthor(actor);
    }

    private static void Money(decimal? value, string description)
    {
        if (value is { } amount && (amount < 0 || decimal.Round(amount, 2) != amount))
        {
            throw new ArgumentException(
                $"The {description} must be a non-negative amount with at most two decimal places.",
                nameof(value));
        }
    }
}

/// <summary>
/// Create (<see cref="EstimateId"/> null) or replace the whole content of a
/// live estimate: header, ordered lines and source provenance, under the
/// same actor, lease, version and operation-key guards as every case
/// mutation. <see cref="AiJobId"/> is required for an AI draft.
/// </summary>
public sealed record SaveEstimateRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    Guid? EstimateId,
    EstimateDetails Details,
    IReadOnlyList<EstimateLineInput> Lines,
    RepairSpecificationSource Source,
    Guid? AiJobId = null,
    IReadOnlyList<Guid?>? ExistingLineIds = null)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken)
{
    public Guid? SelectedRateCardId { get; init; }
    public long? SelectedRateCardVersion { get; init; }

    /// <summary>The history event an act records instead of the plain save (v28 P44): scaled, scaling removed, restored.</summary>
    public string? EventType { get; init; }

    /// <summary>What this specification says about the one it supplements (v28 P20); null clears it.</summary>
    public RepairSpecificationSupplementary? Supplementary { get; init; }

    /// <summary>The work whose specification this writes (operator, 2 October 2026).</summary>
    public CaseWorkSelector Work { get; init; } = CaseWorkSelector.Current;

    /// <summary>
    /// A new specification that waits for Use repair spec whoever recorded it:
    /// what the assistant in Pegasus Desktop files under a member of staff's
    /// name (<see cref="RepairSpecificationPolicy.BecomesCurrentWhenCreated(ActionActor, RepairSpecificationSourceRoute, bool)"/>).
    /// Left out of the request's replay identity unless it is set, so a save
    /// recorded before the mark existed still replays.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AwaitsUse { get; init; }

    /// <summary>
    /// The write advances the Case but leaves the lease it was made under in
    /// place: a Glass's return landing its estimate under the staff member's
    /// own session (operator, 6 October 2026). Every other staff write ends
    /// its lease, and the page claims it again.
    /// </summary>
    public bool KeepsLease { get; init; }

    /// <summary>
    /// The Glass's estimate the specification belongs to, recorded with the
    /// return that names it; null leaves what is recorded as it stands.
    /// </summary>
    public GlassEstimateLink? GlassEstimate { get; init; }

    /// <summary>
    /// The VIN an imported document names, filling the work's VIN where it
    /// holds none (<see cref="GlassVinFillPolicy"/>); null fills nothing.
    /// </summary>
    public string? Vin { get; init; }
}

public sealed record DuplicateEstimateRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    Guid EstimateId)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken)
{
    public CaseWorkSelector Work { get; init; } = CaseWorkSelector.Current;
}

/// <summary>The reason is the discard reason and is recorded in the Case history.</summary>
public sealed record DiscardEstimateRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    Guid EstimateId)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken)
{
    public CaseWorkSelector Work { get; init; } = CaseWorkSelector.Current;
}

public sealed record SetCurrentEstimateRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    Guid EstimateId)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken)
{
    public CaseWorkSelector Work { get; init; } = CaseWorkSelector.Current;
}

public interface ISaveEstimate
{
    Task<RepairSpecificationVersion> ExecuteAsync(SaveEstimateRequest request, CancellationToken cancellationToken);
}

public interface IDuplicateEstimate
{
    Task<RepairSpecificationVersion> ExecuteAsync(DuplicateEstimateRequest request, CancellationToken cancellationToken);
}

public interface IDiscardEstimate
{
    Task ExecuteAsync(DiscardEstimateRequest request, CancellationToken cancellationToken);
}

public interface ISetCurrentEstimate
{
    Task<RepairSpecificationVersion> ExecuteAsync(SetCurrentEstimateRequest request, CancellationToken cancellationToken);
}

public interface IListCaseEstimates
{
    Task<IReadOnlyList<RepairSpecificationVersion>> ExecuteAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken);

    /// <summary>
    /// The listing for a caller that already holds one version with its lines
    /// (<paramref name="held"/>, as read a moment ago): the list carries it
    /// as held and its lines are not read again. The default is the plain
    /// listing.
    /// </summary>
    Task<IReadOnlyList<RepairSpecificationVersion>> ExecuteAsync(
        Guid caseId,
        CaseWorkSelector work,
        RepairSpecificationVersion? held,
        CancellationToken cancellationToken) =>
        ExecuteAsync(caseId, work, cancellationToken);

    /// <summary>
    /// One estimate on the selected work, or null when the id is not one of
    /// them. The default lists and picks.
    /// </summary>
    async Task<RepairSpecificationVersion?> FindAsync(
        Guid caseId,
        CaseWorkSelector work,
        Guid estimateId,
        CancellationToken cancellationToken) =>
        (await ExecuteAsync(caseId, work, cancellationToken))
            .SingleOrDefault(estimate => estimate.SpecificationId == estimateId);
}

/// <summary>
/// The bounded cursor-page projection of a <see
/// cref="RepairSpecificationVersion"/>: the
/// header fields a list surface needs, without embedding the
/// specification's <see cref="RepairSpecificationVersion.Lines"/> — a case
/// can carry many estimates and each an unbounded line list, so a
/// keyset page never grows with a specification's line count. A caller
/// wanting the lines reads the version directly
/// (<see cref="IRepairSpecificationStore.GetVersionAsync"/>).
/// </summary>
public sealed record CaseEstimatePageItem(
    Guid SpecificationId,
    Guid CaseId,
    int Version,
    RepairSpecificationState State,
    RepairSpecificationSource Source,
    string Name,
    bool IsCurrent);

/// <summary>
/// The keyset-paged sibling of <see cref="IListCaseEstimates"/> (requested by
/// the MCP adapters): newest version first, then
/// estimate id.
/// </summary>
public interface IListCaseEstimatesByCursor
{
    Task<CursorPage<CaseEstimatePageItem>> ExecuteAsync(
        CaseListCursorQuery query,
        CancellationToken cancellationToken);
}

public sealed class SaveEstimate(
    IRepairSpecificationStore store,
    IAiJobStore jobs) : ISaveEstimate
{
    public async Task<RepairSpecificationVersion> ExecuteAsync(
        SaveEstimateRequest request,
        CancellationToken cancellationToken)
    {
        var validated = EstimatePolicy.ValidateSave(request);
        if (validated.AiJobId is { } jobId)
        {
            var job = await jobs.GetAsync(jobId, cancellationToken);
            EstimatePolicy.ValidateCitedJob(job, validated);
        }
        return await store.SaveEstimateAsync(validated, cancellationToken);
    }
}

public sealed class DuplicateEstimate(IRepairSpecificationStore store) : IDuplicateEstimate
{
    public Task<RepairSpecificationVersion> ExecuteAsync(
        DuplicateEstimateRequest request,
        CancellationToken cancellationToken)
    {
        CaseLifecycleRules.ValidateMutation(request);
        return store.DuplicateEstimateAsync(request, cancellationToken);
    }
}

public sealed class DiscardEstimate(IRepairSpecificationStore store) : IDiscardEstimate
{
    public Task ExecuteAsync(
        DiscardEstimateRequest request,
        CancellationToken cancellationToken)
    {
        CaseLifecycleRules.ValidateMutation(request);
        return store.DiscardEstimateAsync(request, cancellationToken);
    }
}

/// <summary>
/// Use repair spec. It also consumes an Estimate job's result: once the AI
/// draft is Current, the Draft-ready job it cites is confirmed Completed
/// through the one confirm (<see cref="AiJobConsumption"/>; see
/// docs/product/automation.md). A job the confirm leaves as it was stays so — a staff member's
/// choice of estimate never depends on the ledger.
/// </summary>
public sealed class SetCurrentEstimate(
    IRepairSpecificationStore store,
    IAiJobStore jobs,
    IConfirmAiJob confirmJob,
    TimeProvider timeProvider) : ISetCurrentEstimate
{
    public async Task<RepairSpecificationVersion> ExecuteAsync(
        SetCurrentEstimateRequest request,
        CancellationToken cancellationToken)
    {
        CaseLifecycleRules.ValidateMutation(request);
        RepairSpecificationPolicy.RequireStaffAuthor(request.Actor);
        var current = await store.SetCurrentEstimateAsync(request, cancellationToken);
        if (current.AiJobId is not { } jobId)
        {
            return current;
        }
        var job = await jobs.GetAsync(jobId, cancellationToken);
        if (job is not null)
        {
            _ = await AiJobConsumption.ConfirmAsync(
                jobs, confirmJob, job, request.Actor, request.OperationKey,
                timeProvider.GetUtcNow(), cancellationToken);
        }
        return current;
    }
}

public sealed class ListCaseEstimates(IRepairSpecificationStore store) : IListCaseEstimates
{
    public Task<IReadOnlyList<RepairSpecificationVersion>> ExecuteAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }
        return store.ListEstimatesAsync(caseId, work, cancellationToken);
    }

    public Task<IReadOnlyList<RepairSpecificationVersion>> ExecuteAsync(
        Guid caseId,
        CaseWorkSelector work,
        RepairSpecificationVersion? held,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }
        return store.ListEstimatesAsync(caseId, work, held, cancellationToken);
    }

    public Task<RepairSpecificationVersion?> FindAsync(
        Guid caseId,
        CaseWorkSelector work,
        Guid estimateId,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }
        return store.GetEstimateAsync(caseId, work, estimateId, cancellationToken);
    }
}

/// <summary>
/// Applies the Case actor boundary
/// (<see cref="StaffAccessRight.PerformCasework"/>) before reading a
/// case's estimates, newest version first then estimate id.
/// </summary>
public sealed class ListCaseEstimatesByCursor(IRepairSpecificationStore store, ICursorProtector protector)
    : IListCaseEstimatesByCursor
{
    public async Task<CursorPage<CaseEstimatePageItem>> ExecuteAsync(
        CaseListCursorQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(query));
        }
        var limit = CursorPaging.NormalizeLimit(query.Limit);
        var scope = CaseListCursorScope.For("ListCaseEstimates", query.Actor, query.CaseId);

        int? afterVersion = null;
        Guid? afterId = null;
        if (query.Cursor is { Length: > 0 } cursor)
        {
            var position = protector.Unprotect(cursor, scope);
            if (!int.TryParse(position.SortKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version))
            {
                throw new CursorRejectedException("The cursor is malformed.");
            }
            afterVersion = version;
            afterId = position.Id;
        }

        var rows = await store.ListByCursorAsync(
            query.CaseId, afterVersion, afterId, limit + 1, cancellationToken);

        return CursorPageBuilder.Build(
            rows,
            limit,
            protector,
            scope,
            estimate => estimate.Version.ToString(CultureInfo.InvariantCulture),
            estimate => estimate.SpecificationId);
    }
}
