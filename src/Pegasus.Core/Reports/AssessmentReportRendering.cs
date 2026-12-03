using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json.Serialization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;

namespace Pegasus.Core.Reports;

public static class AssessmentReportContract
{
    /// <summary>
    /// v6 (27 September 2026): the snapshot carries only what the template
    /// (<c>reference/rendererref1</c>) prints. v7 (28 September 2026): the
    /// damage carries the vehicle drawing its bursts are printed on. v8
    /// (2 November 2026): the content switches carry the court line and the
    /// statement of truth, and R&amp;I lines leave the work lists.
    /// v9 (3 November 2026): the impacts are the ones staff enter and the
    /// damage markers are positions only (v46), so the snapshot carries no
    /// derived impact severity or location.
    /// </summary>
    public const string TemplateVersion = "rendererref1-v9";
    /// <summary>The standard VAT number: what a fee note prints unless its Principal has its own.</summary>
    public const string VatNumber = "262 0937 10";
    /// <summary>The longest fee note VAT number a Principal may carry: it shares the footer's one line.</summary>
    public const int MaximumVatNumberLength = 20;

    /// <summary>
    /// A Principal's fee note VAT number as it is kept: trimmed and printed as
    /// typed, and null when the box is empty or holds the standard number, so
    /// null always means <see cref="VatNumber"/>.
    /// </summary>
    public static string? NormalizeVatNumber(string? vatNumber)
    {
        var trimmed = vatNumber?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Equals(VatNumber, StringComparison.Ordinal))
        {
            return null;
        }
        if (trimmed.Length > MaximumVatNumberLength)
        {
            throw new ArgumentException(
                $"A fee note VAT number has at most {MaximumVatNumberLength} characters.", nameof(vatNumber));
        }
        return trimmed;
    }
    public const decimal FeeVatRate = 0.20m;
    public const string AccountName = "Collision Engineers Ltd";
    public const string BankName = "Lloyds Bank";
    public const string SortCode = "30-12-80";
    public const string AccountNumber = "50858868";
    public const string RemittanceEmail = "accounts@collisionengineers.co.uk";
    public const string FeeTerms = "As per this agreement, following which we reserve the right to claim statutory interest at 8% above the Bank of England reference rate in force on the date the debt becomes overdue and at any subsequent rate where the reference rate changes and the debt remains unpaid, in accordance with the Late Payment of Commercial Debts (Interest) Act 1998 as amended and supplemented by the Late Payment of Commercial Debts Regulations 2002. Payment is due in full within 89 days from the date of this report unless otherwise stated. In addition, for unpaid debts up to £999.99 we are allowed to claim compensation of £40.00.";
    public const string AdditionalFeeTerms = "Any requests for addendum reports or letters, including those required for clarification, plus Counsel, Court or other meetings, will be subject to a further charge and subject to Civil Procedure Rule 35.6. The instructing party confirm to be liable for the charges of this report and any subsequent addendum reports on acceptance of this report by electronic mail. If you do not so wish to be bound by these terms you must reject the report and confirm so immediately.";
    public const string StatementOfTruth1 = "I declare that I understand my duty in providing this report to the court and I confirm that I have complied with that duty. I understand that this duty overrides any other obligation. The report is based upon instructions received.";
    public const string StatementOfTruth2 = "I confirm that I have made clear which facts and matters referred to in this report are within my own knowledge and which are not. Those that are within my own knowledge I confirm to be true. The opinions I have expressed represent my true and complete professional opinion on the matters to which they refer.";
    /// <summary>
    /// The accepted guide-disclosure sentence, verbatim from the accepted
    /// <c>StatementOfTruth3</c> paragraph. It names Glass's, so it is printed
    /// only when the operator has turned "Disclose guide source" on and a
    /// Glass's valuation guide was actually used. No replacement sentence is
    /// invented for another guide: the sentence is omitted (H5).
    /// </summary>
    public const string StatementOfTruthGuide = "We have used Glass's Evaluator to assist with the valuation of the vehicle and Thatcham and/or manufacturer's data to compile the repair specification.";
    public const string StatementOfTruth3 = "Parts prices are subject to fluctuation and further damage may be found upon dismantling the vehicle. Our valuation is based on the mileage information provided and assuming that the vehicle has a valid MOT certificate (where applicable) to support such.";
    public const string StatementOfTruth4 = "We appreciate your instructions and enclose our fee note for your kind attention, which we confirm remains payable irrespective of the outcome of this case. Please ensure this is passed to your accounts department.";

    /// <summary>
    /// Whether the accepted Glass's guide-disclosure sentence prints: the
    /// operator turned "Disclose guide source" on <em>and</em> a Glass's
    /// valuation guide was actually used. No sentence is substituted for
    /// another guide — the approved v3 specification supplies none.
    /// </summary>
    public static bool PrintsGuideDisclosure(CaseReportContentSwitches content, ReportGuideSources guides)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(guides);
        return content.DiscloseGuideSource && guides.UsesGlassesValuationGuide;
    }

    /// <summary>
    /// The accepted statement of truth in print order: the one owner. The PDF
    /// prints it and the Case's Report section shows it read-only; no Case
    /// edits its words. With Include statement of truth off, the two court
    /// declarations and the heading are left out and the parts-price caveat
    /// and the fee-note paragraph still print.
    /// </summary>
    public static IReadOnlyList<string> StatementOfTruth(CaseReportContentSwitches content, ReportGuideSources guides)
    {
        ArgumentNullException.ThrowIfNull(content);
        var sentences = new List<string>();
        if (content.IncludeStatementOfTruth)
        {
            sentences.Add(StatementOfTruth1);
            sentences.Add(StatementOfTruth2);
        }
        if (PrintsGuideDisclosure(content, guides))
        {
            sentences.Add(StatementOfTruthGuide);
        }
        sentences.Add(StatementOfTruth3);
        sentences.Add(StatementOfTruth4);
        return sentences;
    }

    /// <summary>
    /// The statement's paragraphs in their three printed parts, for the Case's
    /// Report wording to show read-only beside the switches that choose them
    /// (v45 D, I): the two court declarations Include statement of truth
    /// prints, the guide sentence Disclose guide source prints (null unless a
    /// Glass's guide was used) and the two paragraphs every report prints.
    /// Available before a report can be projected.
    /// </summary>
    public static ReportStatementParts StatementPartsOf(AssessmentReportProjectionInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var guides = input.Guides ?? ReportGuideSources.None;
        return new(
            [StatementOfTruth1, StatementOfTruth2],
            guides.UsesGlassesValuationGuide ? StatementOfTruthGuide : null,
            [StatementOfTruth3, StatementOfTruth4]);
    }

    /// <summary>
    /// The category recorded when a total loss has no salvage category
    /// (operator, 26 September 2026): the badge reads TOTAL LOSS with no
    /// category and no salvage paragraph prints. Every other recorded
    /// category prints its accepted wording.
    /// </summary>
    public const string NoSalvageCategory = "N/A";
}

public enum AssessmentReportOutcome
{
    TotalLoss,
    Repairable,
    CashInLieu,
    ContractRepair,
}

/// <summary>The statement of truth's paragraphs by the switch that prints them (v45).</summary>
public sealed record ReportStatementParts(
    IReadOnlyList<string> Court,
    string? Guide,
    IReadOnlyList<string> Closing);

/// <summary>The one mapping from a recorded outcome code (<c>assessment.outcome</c>, <c>original_report.outcome</c>) to its outcome.</summary>
public static class AssessmentReportOutcomes
{
    public static AssessmentReportOutcome Parse(string value) => value switch
    {
        "total_loss" => AssessmentReportOutcome.TotalLoss,
        "repairable" => AssessmentReportOutcome.Repairable,
        "cash_in_lieu" => AssessmentReportOutcome.CashInLieu,
        "contract_repair" => AssessmentReportOutcome.ContractRepair,
        _ => throw new InvalidOperationException($"Unrecognized assessment outcome '{value}'."),
    };
}

/// <summary>
/// One custody-confirmed source document the report draws on. The printed
/// provenance triple is <see cref="Name"/>/<see cref="Version"/>/<see
/// cref="Sha256"/>; the logical and Box identifiers are carried so a frozen
/// generation snapshot pins the exact retained object, and are never printed.
/// </summary>
public sealed record AcceptedReportSource(
    string Name,
    string Version,
    string Sha256,
    Guid? DocumentId = null,
    Guid? VersionId = null,
    string? BoxFileId = null,
    string? BoxVersionId = null)
{
    public void Validate()
    {
        Required(Name, nameof(Name));
        Required(Version, nameof(Version));
        if (Sha256.Length != 64 || !Sha256.All(Uri.IsHexDigit))
        {
            throw new ReportRenderRejectedException("Every accepted source requires a SHA-256 hash.");
        }
    }

    internal static void Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ReportRenderRejectedException($"{name} is required.");
        }
    }
}

/// <summary>
/// The vehicle facts the report prints: the template's Vehicle Details and
/// Vehicle Data and no others (operator, 27 September 2026). The Case records
/// more about the vehicle than the report prints. <see cref="Engine"/> and
/// <see cref="Fuel"/> are as recorded; <see cref="AssessmentReportWording"/>
/// formats them for print.
/// </summary>
public sealed record ReportVehicle(
    string Registration,
    string Make,
    string Model,
    string Year,
    string Condition,
    string MileageDescription,
    string MileageSource,
    string? Vin,
    string? Engine,
    string? Fuel);

/// <summary>
/// One impact the report prints (v46): the severity and location codes staff
/// entered. Only an impact naming both is printed; its note is not.
/// </summary>
public sealed record ReportImpact(string Severity, string Location);

/// <summary>
/// The damage the report prints: the markers the diagram draws (unit-plan
/// discs) on the drawing of the recorded vehicle (a DamagePlanGeometry
/// profile), the impacts Impact Magnitude and Nature of Incident name, one to
/// a line, and the unrelated damage its own block describes.
/// </summary>
public sealed record ReportDamage(
    IReadOnlyList<DamageDisc> Markers,
    IReadOnlyList<ReportImpact> Impacts,
    string? Unrelated,
    string Profile);

/// <summary>
/// The one settlement fact the report prints beyond its own figures: the
/// agreed contract repair sum, held only for a contract repair.
/// </summary>
public sealed record ReportSettlement(decimal? ContractSum = null);

/// <summary>
/// The bytes of one report image, opened when the renderer prints that image
/// and not before, so a render holds in memory only the bounded few source
/// images it is preparing at that moment however many the report prints. An
/// adapter that reads custody supplies <see cref="Opened"/>.
/// </summary>
public sealed class ReportImageContent
{
    private readonly Func<CancellationToken, Task<byte[]>> open;

    private ReportImageContent(Func<CancellationToken, Task<byte[]>> open) => this.open = open;

    /// <summary>Bytes read from custody each time the image is opened.</summary>
    public static ReportImageContent Opened(Func<CancellationToken, Task<byte[]>> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        return new(open);
    }

    internal Task<byte[]> OpenAsync(CancellationToken cancellationToken) => open(cancellationToken);
}

/// <summary>
/// One prepared report image: the confirmed custody content plus the report
/// role, supporting order, rotation and crop an Engineer chose through
/// <see cref="CaseAssetPreparationPolicy"/>. The preparation values are
/// carried, never re-decided here. The retained source bytes are never
/// modified; the renderer prints a re-encoded print-resolution copy.
/// </summary>
public sealed record ReportImageEvidence(
    string CustodyReference,
    string ContentType,
    ReportImageContent Content,
    string Sha256,
    CaseAssetReportRole Role = CaseAssetReportRole.Supporting,
    int? Order = null,
    CaseAssetRotation Rotation = CaseAssetRotation.None,
    CaseAssetCrop? Crop = null,
    Guid? OccurrenceId = null,
    Guid? VersionId = null,
    string? BoxFileId = null,
    string? BoxVersionId = null,
    bool FullPage = false)
{
    [JsonIgnore]
    public CaseAssetCrop AppliedCrop => Crop ?? CaseAssetCrop.Full;

    public static bool IsAcceptedContentType(string? contentType) =>
        contentType is "image/jpeg" or "image/png" or "image/webp";

    public void Validate()
    {
        AcceptedReportSource.Required(CustodyReference, nameof(CustodyReference));
        AcceptedReportSource.Required(Sha256, nameof(Sha256));
        if (!IsAcceptedContentType(ContentType) || Content is null)
        {
            throw new ReportRenderRejectedException("Every report image requires accepted image bytes and content type.");
        }
        AppliedCrop.Validate();
        if (!Enum.IsDefined(Rotation))
        {
            throw new ReportRenderRejectedException(
                $"Report image '{CustodyReference}' carries an unrecognized rotation.");
        }
    }

    /// <summary>
    /// The image's bytes, opened for one print and verified against the
    /// custody hash as they are opened. The caller owns the array and lets
    /// go of it as soon as it has decoded it.
    /// </summary>
    public async Task<byte[]> OpenAsync(CancellationToken cancellationToken = default)
    {
        var bytes = await Content.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (bytes is not { Length: > 0 })
        {
            throw new ReportRenderRejectedException("Every report image requires accepted image bytes and content type.");
        }
        // A hash is compared by value: intake records it in capitals and
        // staff uploads in small letters, and both name the same bytes.
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!actual.Equals(Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new ReportRenderRejectedException(
                $"The stored version of {CustodyReference} has changed. "
                + "Open the Files section to see the image as it is stored now.");
        }
        return bytes;
    }
}

/// <summary>
/// The one owner of the renderer's wall-clock budget: the renderer adapter
/// and generation both cancel a render that runs past it, and neither keeps a
/// second copy. It bounds time only; every image the Engineer includes prints,
/// whatever their number or source file size (operator, 24 September 2026).
/// </summary>
public static class AssessmentReportRenderPolicy
{
    /// <summary>The wall-clock budget for one render.</summary>
    public static readonly TimeSpan RenderTimeout = TimeSpan.FromMinutes(2);
}

/// <summary>
/// The report's repair-cost block: the Current estimate's canonical
/// <see cref="EstimateTotals"/> (the one owner of estimate money; see
/// docs/product/estimates.md) plus the hours and rate the
/// report prints as descriptive quantities. Nothing here re-derives a figure.
/// The VAT row's label states what the estimate's own percentage is charged
/// on, in the template's words.
/// </summary>
public sealed record ReportRepairCosts(
    decimal LabourHours,
    decimal PaintHours,
    decimal HourlyRate,
    EstimateTotals Totals)
{
    /// <summary>The one mapping from a Current estimate to the report's cost block.</summary>
    public static ReportRepairCosts For(RepairSpecificationVersion estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        var hours = EstimateHours.Of(estimate);
        return new(
            hours.PricedPanel,
            hours.PricedPaint,
            estimate.Details.HourlyRate,
            EstimateTotals.Compute(estimate));
    }

    [JsonIgnore]
    public EstimatePrintedTotals Printed => Totals.Printed;

    [JsonIgnore]
    public decimal VatPercent => Totals.VatPercent;

    [JsonIgnore]
    public decimal Total => Totals.Printed.Gross;

    /// <summary>
    /// The labour hours the report prints, in its Labour Hours row and its
    /// Labour Hours tile: panel hours plus paint hours. The Case page reads
    /// this figure too, so the two never disagree.
    /// </summary>
    [JsonIgnore]
    public decimal TotalLabourHours => LabourHours + PaintHours;

    /// <summary>
    /// Total labour as the report prints it: printed panel labour plus printed
    /// paint labour, so the rows above Sub Total add up to it.
    /// </summary>
    [JsonIgnore]
    public decimal TotalLabour => Totals.Printed.Labour;

    /// <summary>
    /// The printed VAT row's label, or null when the template has no wording
    /// for what this estimate charges VAT on. A report is never generated
    /// without one: <see cref="CaseReportReadiness.RepairerVatBlocker"/> names
    /// the gap first.
    /// </summary>
    [JsonIgnore]
    public string? VatLabel => VatLabelOf(Totals.VatPolicy, VatPercent);

    /// <summary>
    /// The template's two VAT rows (DESIGN_SPEC.md § values and repair cost
    /// calculation): a registered repairer charges VAT on the whole sub total
    /// and the row reads "VAT (20%)"; a repairer who is not registered charges
    /// it on parts and paint only and the row says so. The percentage is the
    /// estimate's own. Any other hand-picked set of costs has no accepted
    /// wording.
    /// </summary>
    public static string? VatLabelOf(EstimateVatPolicy policy, decimal vatPercent)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var percent = vatPercent.ToString("0.##", CultureInfo.InvariantCulture);
        if (policy.Categories == EstimateVatCategories.All)
        {
            return $"VAT ({percent}%)";
        }
        return policy.Categories == PartsAndPaint
            ? $"VAT ({percent}% — parts & paint only)"
            : null;
    }

    private const EstimateVatCategories PartsAndPaint =
        EstimateVatCategories.Parts | EstimateVatCategories.Materials;

    /// <summary>
    /// Fails closed when the printed components do not reconcile to the
    /// printed total, the report has no hourly rate to print, or the VAT row
    /// has no wording.
    /// </summary>
    public void Validate()
    {
        if (HourlyRate <= 0m || LabourHours < 0m || PaintHours < 0m)
        {
            throw new ReportRenderRejectedException(
                "The report's labour hours and hourly rate are incomplete.");
        }
        var components = Printed.Parts + Printed.Labour + Printed.Materials + Printed.Specialist;
        if (components != Printed.Net || Printed.Net + Printed.Vat != Printed.Gross)
        {
            throw new ReportRenderRejectedException(
                "The printed repair-cost components do not reconcile to the printed total.");
        }
        if (VatLabel is null)
        {
            throw new ReportRenderRejectedException(
                "The report cannot print the VAT on this repair spec. "
                + "Record the repairer's VAT status on the Repair Spec section.");
        }
    }
}

public sealed record ReportSignatory(
    string PrintedName,
    string? Qualifications,
    byte[] SignatureContent,
    string SignatureContentType)
{
    [JsonIgnore]
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(PrintedName)
        && SignatureContent is { Length: > 0 }
        && ReportImageEvidence.IsAcceptedContentType(SignatureContentType);

    public void Validate()
    {
        if (!IsComplete)
        {
            throw new ReportRenderRejectedException(
                "The report signatory requires a printed name and accepted signature image.");
        }
    }
}

public sealed record AssessmentReportPresentation(
    string Title,
    string Badge,
    string SettlementHeading,
    string SettlementLabel,
    string SettlementText,
    decimal? RecommendedSettlement)
{
    /// <summary>
    /// An enumerated assessment code as the Case page reads it. The report
    /// prints none of these: its own words are
    /// <see cref="ReportWordingComposition"/>'s and
    /// <see cref="AssessmentReportWording"/>'s.
    /// </summary>
    public static string AssessmentCode(string? code) => code switch
    {
        null => "—",
        "semi_automatic" => "Semi-automatic",
        "cvt" => "CVT",
        "ok" => "OK",
        "repair_kit" => "Repair kit",
        "not_fitted" => "Not fitted",
        _ => CultureInfo.GetCultureInfo("en-GB").TextInfo.ToTitleCase(
            code.Replace('_', ' ').ToLowerInvariant()),
    };
}

/// <summary>
/// The accepted facts one report prints, frozen with its generation.
/// <see cref="IncludeVehicleImages"/> false means the report is generated
/// with no vehicle images, as its Principal's report sending rules say
/// (operator, 6 October 2026): the images are still pinned here, and the
/// separate images document prints them. A snapshot frozen before the rule
/// existed reads as true. <see cref="VatNumber"/> is the Principal's fee note
/// VAT number as it stood at generation, null for the standard number; it is
/// left out of the stored snapshot when null, so a snapshot of the standard
/// number is the same bytes it was before a Principal could have its own.
/// <see cref="PrincipalInvoice"/> is what the Principal's own invoice prints
/// beyond the report's facts, frozen with them; null for a
/// Principal that has no such invoice, and then left out of the stored
/// snapshot the same way, so every other snapshot keeps its bytes and hash.
/// <see cref="InitialReport"/> marks a Garage authorisation and invoice
/// Audit's initial report, made before the repairer's invoice
/// (<see cref="Pegasus.Core.Lifecycle.GarageAuthorisationPolicy.MakesInitialReport"/>): it
/// prints no fee note pages and has no fee note and no Principal's invoice,
/// and nothing on its face says it is initial. It is stored only when true.
/// </summary>
public sealed record AssessmentReportSnapshot(
    string OurReference,
    // Null only for a one-off Case for a private customer with no claim
    // number: the Your Ref row is then left out.
    string? YourReference,
    DateOnly ReportDate,
    string ClaimantName,
    DateOnly IncidentDate,
    DateOnly InstructionsReceived,
    DateOnly Assessed,
    IReadOnlyList<string> ReportFor,
    ReportVehicle Vehicle,
    AssessmentReportOutcome Outcome,
    string LegalStatus,
    string? UnroadworthyReason,
    string AssessmentMethod,
    string? LocationAddress,
    decimal EngineerValue,
    decimal RetailValue,
    decimal? TradeValue,
    string? SalvageCategory,
    decimal? SalvageValue,
    ReportRepairCosts Costs,
    IReadOnlyList<string> NewParts,
    IReadOnlyList<string> Repairs,
    IReadOnlyList<string> Operations,
    ReportDamage Damage,
    ReportSettlement Settlement,
    string HistoryCheck,
    ReportSignatory Signatory,
    decimal AgreedFee,
    IReadOnlyList<string> FeeDescriptionLines,
    IReadOnlyList<ReportImageEvidence> Photos,
    IReadOnlyList<AcceptedReportSource> Sources,
    CaseReportContentSwitches Content,
    ReportGuideSources Guides,
    string? ValuationCommentary = null,
    string PayloadVersion = AssessmentReportContract.TemplateVersion,
    string? SupplementaryStatement = null,
    IReadOnlyList<CaseReportWording>? Wording = null,
    bool IncludeVehicleImages = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? VatNumber = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    UlaInvoiceSnapshot? PrincipalInvoice = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool InitialReport = false)
{
    /// <summary>
    /// The narrative the report prints, in the Engineer's order (v28 P30):
    /// the snapshot's own frozen facts composed under the Engineer's changes
    /// as they stood when it was frozen. A block the Engineer never touched
    /// composes from the snapshot, so the printed words can never disagree
    /// with the facts printed beside them; a snapshot frozen before the
    /// blocks existed holds no changes and composes them all.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<ReportWordingBlock> PrintedWording =>
        ReportWordingComposition.Compose(this, Wording ?? []);

    /// <summary>Whether this report prints the Glass's guide-disclosure sentence (H5).</summary>
    [JsonIgnore]
    public bool PrintsGuideDisclosure => AssessmentReportContract.PrintsGuideDisclosure(Content, Guides);

    /// <summary>The accepted statement of truth this report prints, in order.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> StatementOfTruth => AssessmentReportContract.StatementOfTruth(Content, Guides);

    /// <summary>
    /// Whether the vehicle is recorded as unroadworthy. The template prints
    /// that badge in red and the roadworthy one in charcoal, and the
    /// Engineer's Comments carry the reason.
    /// </summary>
    [JsonIgnore]
    public bool IsUnroadworthy => LegalStatus.Equals("unroadworthy", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the vehicle was assessed from images. The report then names no
    /// address and carries the Desktop Assessment section.
    /// </summary>
    [JsonIgnore]
    public bool IsImageBased => AssessmentMethod == "image_based";

    /// <summary>
    /// The images in printed order: Overview first, Close-up second, then
    /// Supporting by its persisted order (operator, 7 October 2026).
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<ReportImageEvidence> OrderedPhotos => Photos
        .OrderBy(photo => photo.Role switch
        {
            CaseAssetReportRole.Overview => 0,
            CaseAssetReportRole.CloseUp => 1,
            _ => 2,
        })
        .ThenBy(photo => photo.Order ?? int.MaxValue)
        .ToArray();

    public void Validate()
    {
        AcceptedReportSource.Required(OurReference, nameof(OurReference));
        if (YourReference is not null)
        {
            AcceptedReportSource.Required(YourReference, nameof(YourReference));
        }
        AcceptedReportSource.Required(ClaimantName, nameof(ClaimantName));
        AcceptedReportSource.Required(Vehicle.Registration, nameof(Vehicle.Registration));
        AcceptedReportSource.Required(HistoryCheck, nameof(HistoryCheck));
        if (Signatory is null)
        {
            throw new ReportRenderRejectedException("The report signatory is required.");
        }
        Signatory.Validate();
        AcceptedReportSource.Required(PayloadVersion, nameof(PayloadVersion));
        // A report generated without vehicle images needs none to print.
        if (ReportFor.Count == 0 || (IncludeVehicleImages && Photos.Count == 0) || Sources.Count == 0)
        {
            throw new ReportRenderRejectedException("Report addressee, photo custody and accepted source evidence are required.");
        }
        Costs.Validate();
        if (EngineerValue <= 0 || AgreedFee <= 0)
        {
            throw new ReportRenderRejectedException("Accepted report amounts are incomplete or invalid.");
        }
        if (Content.IncludeValuationCommentary && string.IsNullOrWhiteSpace(ValuationCommentary))
        {
            throw new ReportRenderRejectedException(
                "Valuation commentary was selected for the report but none is recorded.");
        }
        if (Content.IncludeUnrelatedDamage && string.IsNullOrWhiteSpace(Damage.Unrelated))
        {
            throw new ReportRenderRejectedException(
                "Unrelated damage was selected for the report but none is recorded.");
        }
        if (Outcome == AssessmentReportOutcome.TotalLoss &&
            (!IsRecordedSalvageCategory(SalvageCategory) || SalvageValue is null or < 0))
        {
            throw new ReportRenderRejectedException("The total-loss report requires a recorded salvage category and salvage value.");
        }
        if (IsUnroadworthy && string.IsNullOrWhiteSpace(UnroadworthyReason))
        {
            throw new ReportRenderRejectedException("An accepted unroadworthy reason is required.");
        }
        if (ReportFor.Any(string.IsNullOrWhiteSpace))
        {
            throw new ReportRenderRejectedException("Report inputs cannot contain blank entries.");
        }
        foreach (var source in Sources)
        {
            source.Validate();
        }
        foreach (var photo in Photos)
        {
            photo.Validate();
        }
        if (AssessmentMethod is not ("image_based" or "physical") ||
            AssessmentMethod == "physical" && string.IsNullOrWhiteSpace(LocationAddress))
        {
            throw new ReportRenderRejectedException("The accepted assessment method/location is incomplete.");
        }
        if (!PayloadVersion.Equals(AssessmentReportContract.TemplateVersion, StringComparison.Ordinal))
        {
            // Staff read this refusal: a report frozen before the layout
            // changed cannot be printed on the layout that replaced it.
            throw new ReportRenderRejectedException(
                "This report was generated before the report's layout changed, so it cannot be printed again. "
                + "Save a change to the Case, then generate the report again.");
        }
        if (Outcome == AssessmentReportOutcome.ContractRepair && Settlement.ContractSum is not > 0)
        {
            throw new ReportRenderRejectedException("Contract repair requires a confirmed positive agreed sum.");
        }
    }

    /// <summary>
    /// The title, badge, settlement heading, value box label and settlement
    /// sentence of each outcome, word for word as the template's four sample
    /// reports print them. The badge of a total loss with no category is the
    /// operator's ruling of 26 September 2026.
    /// </summary>
    public AssessmentReportPresentation Presentation() => Outcome switch
    {
        AssessmentReportOutcome.TotalLoss => new(
            "TOTAL LOSS REPORT",
            SalvageCategory == AssessmentReportContract.NoSalvageCategory
                ? "TOTAL LOSS"
                : $"TOTAL LOSS — CATEGORY {SalvageCategory}",
            "Settlement",
            "Recommended equitable settlement (pre-accident value less salvage)",
            $"We consider that an equitable settlement would be {Money(EngineerValue - SalvageValue!.Value)}, which represents the pre-accident engineer value of the vehicle of {Money(EngineerValue)} less the value of the salvage of {Money(SalvageValue.Value)}.",
            EngineerValue - SalvageValue!.Value),
        AssessmentReportOutcome.Repairable => new(
            "REPAIRABLE REPORT", "REPAIRABLE",
            "Settlement", "Recommended settlement (calculated repair cost)",
            $"This vehicle is considered a repairable proposition and we have calculated a repair cost of {Money(Costs.Total)}.",
            Costs.Total),
        AssessmentReportOutcome.CashInLieu => new(
            "CASH IN LIEU REPORT", "CASH IN LIEU",
            "Settlement", "Recommended cash in lieu settlement (estimated repair cost)",
            $"We recommend settlement by way of a cash in lieu payment based upon the estimated repair cost of {Money(Costs.Total)}.",
            Costs.Total),
        AssessmentReportOutcome.ContractRepair => new(
            "CONTRACT REPAIR REPORT", "CONTRACT REPAIR",
            "Contract Repair", "Agreed contract repair (including VAT)",
            ReportWordingComposition.ContractRepairSentence(Settlement.ContractSum!.Value),
            Settlement.ContractSum!.Value),
        _ => throw new ReportRenderRejectedException("Unsupported assessment outcome."),
    };

    [JsonIgnore]
    public decimal FeeNet => AgreedFee;

    [JsonIgnore]
    public decimal FeeVat => decimal.Round(
        FeeNet * AssessmentReportContract.FeeVatRate, 2, MidpointRounding.AwayFromZero);
    [JsonIgnore]
    public decimal FeeTotal => FeeNet + FeeVat;

    private static string Money(decimal value) =>
        value.ToString("£#,##0.00", CultureInfo.GetCultureInfo("en-GB"));

    /// <summary>
    /// One of the assessment vocabulary's own salvage category codes, exactly
    /// as recorded. Anything else is unknown outcome data and stops rendering
    /// rather than printing a badge with no matching wording.
    /// </summary>
    private static bool IsRecordedSalvageCategory(string? category) =>
        category is not null
        && AssessmentVocabulary.Definitions[AssessmentVocabulary.SalvageCategory].Codes is { } codes
        && codes.Contains(category, StringComparer.Ordinal);
}

public sealed record RenderedReportArtifact(
    string SuggestedFileName,
    byte[] Pdf,
    int PageCount,
    string Sha256,
    string TemplateVersion,
    string EngineVersion);

/// <summary>
/// Renders exactly the requested artifact kind. A caller that wants the
/// assessment report and a separate fee-note document asks twice from the
/// same frozen snapshot; nothing is rendered and discarded. The
/// <see cref="CaseReportArtifactKind.AssessmentReport"/> render always ends
/// with the fee note's pages; the separate fee-note document is those pages
/// alone.
/// </summary>
public interface IAssessmentReportRenderer
{
    /// <summary>
    /// The rendering engine's own version, known without rendering, so a
    /// generation can freeze it before the renderer runs.
    /// </summary>
    string EngineVersion { get; }

    Task<RenderedReportArtifact> RenderAsync(
        AssessmentReportSnapshot snapshot,
        CaseReportArtifactKind kind,
        CancellationToken cancellationToken = default);
}

public sealed class GenerateAssessmentReportDraft(IAssessmentReportRenderer renderer)
{
    public async Task<RenderedReportArtifact> ExecuteAsync(
        AssessmentReportSnapshot snapshot,
        CaseReportArtifactKind kind,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        snapshot.Validate();
        var artifact = await renderer.RenderAsync(snapshot, kind, cancellationToken).ConfigureAwait(false);
        var actualHash = Convert.ToHexStringLower(SHA256.HashData(artifact.Pdf));
        if (!actualHash.Equals(artifact.Sha256, StringComparison.Ordinal))
        {
            throw new ReportRenderRejectedException("The renderer returned an artifact with mismatched provenance.");
        }
        return artifact;
    }
}

public sealed class ReportRenderRejectedException(string message) : Exception(message);
