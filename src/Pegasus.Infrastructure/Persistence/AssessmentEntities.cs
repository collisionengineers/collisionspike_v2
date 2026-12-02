namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// One current assessment field value with recording and confirmation
/// provenance. The current row never erases evidence: every change is
/// recorded with its before and after values in the permanent action
/// history written by the same transaction.
/// </summary>
internal sealed class CaseAssessmentFieldEntity
{
    public Guid WorkId { get; set; }
    public CaseWorkEntity Work { get; set; } = null!;
    public required string FieldPath { get; set; }
    public required string Value { get; set; }
    public required string RecordedByKind { get; set; }
    public required string RecordedBy { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; }
}

internal sealed class CaseEstimateLineEntity
{
    public Guid Id { get; set; }
    public Guid WorkId { get; set; }
    public CaseWorkEntity Work { get; set; } = null!;
    public int Position { get; set; }
    public required string LineType { get; set; }
    public string? GuideCode { get; set; }
    public string? Description { get; set; }
    public decimal? WorkUnits { get; set; }
    public decimal? PaintWorkUnits { get; set; }
    public int? Quantity { get; set; }
    public decimal? Price { get; set; }
    public bool Unpriced { get; set; }
    public string? PartNumber { get; set; }
    public string? Betterment { get; set; }
    public string? EvidenceLabel { get; set; }
    public string? Justification { get; set; }
    public required string RecordedByKind { get; set; }
    public required string RecordedBy { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; }
    public string? Operation { get; set; }
    public decimal? Materials { get; set; }
    public string? OriginalValuesJson { get; set; }
    public string? SourceDocumentIdentity { get; set; }
    public Guid? SourceDocumentVersionId { get; set; }
    public string? SourceDocumentSha256 { get; set; }
    public string? SourceRowIdentity { get; set; }
    public string? AmendedBy { get; set; }
    public DateTimeOffset? AmendedAtUtc { get; set; }
    public Guid? RepairSpecificationId { get; set; }
    public CaseRepairSpecificationEntity? RepairSpecification { get; set; }
}

internal sealed class CaseRepairSpecificationEntity
{
    public Guid Id { get; set; }
    public Guid WorkId { get; set; }
    public CaseWorkEntity Work { get; set; } = null!;
    public int Version { get; set; }
    public required string State { get; set; }
    public required string SourceRoute { get; set; }
    public string? SourceArtifactReference { get; set; }
    public string? SourceVersion { get; set; }
    public string? SourceSha256 { get; set; }
    public required string CreatedBy { get; set; }
    public required string CreationOperationKey { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }

    // Named estimate header. At most one row per work carries IsCurrent;
    // the Current estimate is the one the report costs from.
    public required string Name { get; set; }
    public decimal? LabourRate { get; set; }
    public bool RegionalUplift { get; set; }
    public decimal? OtherCosts { get; set; }
    public Guid? RateCardId { get; set; }
    public long? RateCardVersion { get; set; }
    public decimal? PartsDiscountPercent { get; set; }
    public decimal? MaterialsDiscountPercent { get; set; }
    public decimal? SpecialistDiscountPercent { get; set; }
    public decimal? OverallDiscountPercent { get; set; }
    public bool? LabourVatApplicable { get; set; }
    public bool? PartsVatApplicable { get; set; }
    public bool? MaterialsVatApplicable { get; set; }
    public bool? SpecialistVatApplicable { get; set; }
    public string RepairerVatStatus { get; set; } = "Registered";
    public decimal VatPercent { get; set; }
    public bool IsCurrent { get; set; }
    public Guid? AiJobId { get; set; }
    public string? LastOperationKey { get; set; }

    // What this specification says about the one it supplements (v28 P20).
    public Guid? SupplementaryOfSnapshotId { get; set; }
    public string? SupplementaryReason { get; set; }
    public bool SupplementaryExplainOnReport { get; set; }
    public string? SupplementaryStatement { get; set; }

    // The Glass's estimate this specification belongs to (operator,
    // 6 October 2026): the stock vehicle it stands on, the estimate id that
    // vehicle last answered and what the vehicle was proved against. All set
    // or none.
    public string? GlassVehicleId { get; set; }
    public string? GlassEstimateId { get; set; }
    public string? GlassNatCode { get; set; }
    public bool? GlassPlaceholder { get; set; }
    public string? GlassRegistration { get; set; }
    public long? GlassMileageMiles { get; set; }
    public List<CaseEstimateLineEntity> Lines { get; set; } = [];
}

/// <summary>
/// One frozen version of a repair specification (v28 P43): the header and
/// lines as JSON, numbered per specification, with how it came about.
/// </summary>
internal sealed class CaseRepairSpecificationSnapshotEntity
{
    public Guid Id { get; set; }
    public Guid WorkId { get; set; }
    public CaseWorkEntity Work { get; set; } = null!;
    public Guid SpecificationId { get; set; }
    public int Number { get; set; }
    public required string Kind { get; set; }
    public required string Origin { get; set; }
    public required string CreatedBy { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public required string DetailsJson { get; set; }
    public required string LinesJson { get; set; }
    public required string SupplementaryJson { get; set; }
    public required string ContentHash { get; set; }
    public decimal Gross { get; set; }
    public bool SentOnReport { get; set; }
}

/// <summary>One wording in the unroadworthy reason bank (v28 P15).</summary>
internal sealed class UnroadworthyReasonEntity
{
    public Guid Id { get; set; }
    public required string Text { get; set; }
    public required string CreatedBy { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

/// <summary>
/// One Engineer change to a report wording block (v28 P30). A Case holds a
/// row only for a block whose heading, wording, order or presence the
/// Engineer changed, plus one per paragraph they wrote themselves.
/// </summary>
internal sealed class CaseReportWordingEntity
{
    public Guid Id { get; set; }
    public Guid WorkId { get; set; }
    public CaseWorkEntity Work { get; set; } = null!;
    public required string BlockKey { get; set; }
    public string? Title { get; set; }
    public string? Text { get; set; }
    public int? Order { get; set; }
    public bool Included { get; set; }
    public bool Manual { get; set; }
    public required string UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

internal sealed class CaseValuationEntity
{
    public Guid Id { get; set; }
    public Guid WorkId { get; set; }
    public CaseWorkEntity Work { get; set; } = null!;
    public required string Source { get; set; }
    public DateOnly Date { get; set; }
    public TimeOnly Time { get; set; }
    public DateOnly? GuideMonth { get; set; }
    public long? Mileage { get; set; }
    public decimal? RetailValue { get; set; }
    public decimal? TradeValue { get; set; }
    public required string RecordedBy { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; }
    public string? LastEditedBy { get; set; }
    public DateTimeOffset? LastEditedAtUtc { get; set; }
}

/// <summary>
/// One submission of market research from Pegasus Desktop (issue 2166): who
/// sent it and when, which way it came, the month and proposed value of its
/// card, and the research record as it was sent. A row is written once and
/// never changed; <see cref="OperationKey"/> replays it on its Case.
/// </summary>
internal sealed class MarketResearchSubmissionEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public required string OperationKey { get; set; }
    public required string InputHash { get; set; }
    public required string SubmittedBy { get; set; }
    public DateTimeOffset SubmittedAtUtc { get; set; }
    public required string Review { get; set; }
    public DateOnly GuideMonth { get; set; }
    public decimal ProposedValue { get; set; }
    public required string RecordJson { get; set; }
    public Guid ValuationId { get; set; }

    /// <summary>The market research request the submission completed, when one was waiting.</summary>
    public Guid? ClosedAiJobId { get; set; }
}

/// <summary>
/// One file of a submission, as the Case document it was filed as. A
/// screenshot names the advert it shows.
/// </summary>
internal sealed class MarketResearchSubmissionFileEntity
{
    public Guid Id { get; set; }
    public Guid SubmissionId { get; set; }
    public int Position { get; set; }
    public required string Kind { get; set; }
    public int? AdvertNumber { get; set; }
    public Guid OccurrenceId { get; set; }
    public Guid VersionId { get; set; }
}

/// <summary>
/// One Administrator switch, mirroring the Automation client kill-switch
/// pattern: Send to AI and the automatic Glass's valuation on the
/// Automation &amp; AI settings panel, and the temporary Case/PO suffix on
/// Configuration.
/// </summary>
internal sealed class SendToAiControlEntity
{
    public const string SingletonId = "send-to-ai";
    public const string AutomaticGuideValuationId = "automatic-guide-valuation";
    public const string AutomaticBregoValuationId = "automatic-guide-valuation-brego";
    public const string AutomaticCazanaValuationId = "automatic-guide-valuation-cazana";
    public const string AutomaticCapValuationId = "automatic-guide-valuation-cap";
    public const string AutomaticVehicleHistoryCheckId = "automatic-vehicle-history-check";
    public const string CaseReferenceSuffixId = "case-reference-suffix";

    /// <summary>
    /// The state a switch with no row is in: on for Send to AI, the automatic
    /// Glass's valuation and the Case/PO suffix; off for the four automatic
    /// switches added on 26 November 2026, each ask being paid or metered.
    /// No row is seeded for any of them.
    /// </summary>
    public static bool DefaultEnabled(string id) => id is not (
        AutomaticBregoValuationId
        or AutomaticCazanaValuationId
        or AutomaticCapValuationId
        or AutomaticVehicleHistoryCheckId);

    public required string Id { get; set; }
    public bool Enabled { get; set; }
    public int Version { get; set; }
}

/// <summary>
/// One AI job on the pull-based ledger. Creation is
/// idempotent per operation key; transitions are optimistic on Version.
/// A subject that is a Case is correlated to it by SubjectId; no foreign
/// key, because the subject may also be an Unidentified item or the queue.
/// </summary>
internal sealed class AiJobEntity
{
    public Guid JobId { get; set; }
    public required string Kind { get; set; }
    public required string SubjectKind { get; set; }
    public Guid? SubjectId { get; set; }
    public required string SubjectReference { get; set; }
    public required string Instruction { get; set; }
    public int? TargetPercentOfEngineerValue { get; set; }
    public decimal? EngineerValueAtSend { get; set; }
    public required string State { get; set; }
    public required string OperationKey { get; set; }
    public required string RequestHash { get; set; }
    public required string CreatedByKind { get; set; }
    public required string CreatedBy { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public string? TakenBy { get; set; }
    public DateTimeOffset? TakenAtUtc { get; set; }
    public DateTimeOffset? LeaseExpiresAtUtc { get; set; }
    public string? ProgressNote { get; set; }
    public string? ResultKind { get; set; }
    public string? ResultReference { get; set; }
    public string? ResultText { get; set; }
    public Guid? MarketResearchDocumentOccurrenceId { get; set; }
    public Guid? MarketResearchDocumentVersionId { get; set; }
    public Guid? MarketResearchValuationId { get; set; }
    public string? MarketResearchCompletionHash { get; set; }
    // When the client wrote its draft (Draft ready), so the draft can age (Work Centre D9).
    public DateTimeOffset? DraftReadyAtUtc { get; set; }
    public DateTimeOffset? ClosedAtUtc { get; set; }
    public string? ClosureReason { get; set; }
    public string? LastOperationKey { get; set; }
    public long Version { get; set; }
}
