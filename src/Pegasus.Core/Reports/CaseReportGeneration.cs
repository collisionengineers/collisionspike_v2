using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Serialization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;

namespace Pegasus.Core.Reports;

/// <summary>
/// One generation request. <paramref name="Work"/> names the work whose
/// report is made: the current work by default, or the Inspection (primary)
/// work of a Case that already has its Audit, whose report is still prepared
/// and sent on its own (operator, 1 October 2026).
/// </summary>
public sealed record GenerateCaseReportRequest(
    ActionActor Actor, Guid CaseId, long ExpectedCaseVersion, string LeaseToken,
    string OperationKey, CaseReportArtifactKind Kind, string Reason,
    Guid? TargetGenerationId = null,
    CaseWorkSelector Work = CaseWorkSelector.Current);
public interface IGenerateCaseReport
{
    Task<CaseReportGenerationResult> ExecuteAsync(
        GenerateCaseReportRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// One custody batch for the artifacts generated until it is disposed: the
    /// report and its fee note prove the Case folder once between them.
    /// (#1952). Opened in the flow that awaits both generations, so it
    /// reaches each filing. A fake that files nothing has nothing to batch.
    /// </summary>
    IAsyncDisposable BeginBatch() => NoCustodyBatch.Instance;
}

/// <summary>
/// The separately addressable artifacts one accepted snapshot produces. Each
/// is generated on its own request; none is rendered speculatively. Every
/// <see cref="AssessmentReport"/> ends with its fee note. A Principal that
/// wants the fee note on its own as well is sent the separate
/// <see cref="FeeNote"/> document beside the report.
///
/// <see cref="RepairSpecification"/> and <see cref="ImagePack"/> are the two
/// companion documents a delivery may attach (v28 P22). The specification is
/// the estimate document the generation pinned; the image pack is the
/// included images alone, two to a page.
/// </summary>
public enum CaseReportArtifactKind
{
    AssessmentReport,
    FeeNote,
    RepairSpecification,
    ImagePack,

    /// <summary>
    /// The Principal's own invoice to its client for the repair cost the
    /// report assessed, in the Principal's name (the ULA Invoice): a companion
    /// of the confirmed report rendered from the same frozen snapshot, as the
    /// fee note is, and only for a Repairable or Contract repair outcome.
    /// Last, because other code orders by this enum's value.
    /// </summary>
    PrincipalInvoice,
}

/// <summary>
/// One artifact's durable custody state. <c>Pending</c> and <c>Unknown</c>
/// are retained, never silently retried away: a later attempt reuses the same
/// generation, snapshot hash and operation key.
/// </summary>
public enum CaseReportArtifactStatus
{
    Pending,
    Confirmed,
    Failed,
    Unknown,
}

/// <summary>
/// A generation is <c>Pending</c> until every artifact it was asked for is
/// confirmed, <c>Confirmed</c> once they are, and <c>Stale</c> once a material
/// Case fact moved. A stale generation keeps its bytes and its history: it is
/// simply no longer the Case's current one.
/// </summary>
public enum CaseReportGenerationState
{
    Pending,
    Confirmed,
    Stale,
}

/// <summary>
/// The five independent report output choices (v3 § Report). They select what the generated report says;
/// none of them deletes evidence. The first three are off until recorded on;
/// the court line and the statement of truth are on until recorded off.
/// </summary>
public sealed record CaseReportContentSwitches(
    bool DiscloseGuideSource,
    bool IncludeValuationCommentary,
    bool IncludeUnrelatedDamage,
    bool AddressToTheCourt = true,
    bool IncludeStatementOfTruth = true)
{
    public static readonly CaseReportContentSwitches None = new(false, false, false);

    /// <summary>The switches that are on until the Case records "false".</summary>
    private static readonly HashSet<string> OnUntilRecordedOff = new(StringComparer.Ordinal)
    {
        AssessmentVocabulary.ReportFaoTheCourt,
        AssessmentVocabulary.ReportIncludeStatementOfTruth,
    };

    /// <summary>
    /// Whether a switch is on, from the value the Case records for it: the
    /// one reading of "absent" for every switch, so the page, the freshness
    /// check and the generation agree.
    /// </summary>
    public static bool IsOn(string path, string? recorded) =>
        OnUntilRecordedOff.Contains(path)
            ? !string.Equals(recorded, "false", StringComparison.OrdinalIgnoreCase)
            : string.Equals(recorded, "true", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The guide provenance the report's source-aware wording reads. Only the
/// valuation guide decides the accepted Glass's sentence; when no Glass's
/// guide was used the sentence is omitted rather than rewritten (H5 — the
/// approved v3 specification supplies no substitute wording).
/// </summary>
public sealed record ReportGuideSources(IReadOnlyList<ValuationSource> ValuationGuides)
{
    public static readonly ReportGuideSources None = new([]);

    [JsonIgnore]
    public bool UsesGlassesValuationGuide => ValuationGuides.Contains(ValuationSource.Glasses);
}

/// <summary>
/// The actor a generation was frozen by, reduced to the two fields the frozen
/// snapshot needs. Roles are recorded on the action-history row, not here.
/// </summary>
public sealed record CaseReportActor(
    string Kind, string SubjectId, IReadOnlyList<string> Roles)
{
    public static readonly CaseReportActor None = new(string.Empty, string.Empty, []);

    public static CaseReportActor Of(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return new(
            actor.Kind.ToString(),
            actor.SubjectId,
            actor.Roles.OrderBy(role => role).Select(role => role.ToString()).ToArray());
    }
}

/// <summary>
/// One prepared image as the frozen snapshot pins it: the confirmed source
/// identity and hash plus the report role, order, rotation, crop and full-page
/// choice. Bytes are never frozen — they are reopened by exact hash, one image
/// at a time, when the renderer prints it. The file name is the one staff see.
/// </summary>
public sealed record CaseReportSnapshotImage(
    Guid OccurrenceId,
    Guid VersionId,
    Guid DocumentId,
    long ContentLength,
    string Sha256,
    string ContentType,
    string FileName,
    CaseAssetReportRole Role,
    int? Order,
    CaseAssetRotation Rotation,
    CaseAssetCrop Crop,
    string? BoxFileId,
    string? BoxVersionId,
    bool FullPage = false);

/// <summary>
/// One accepted source document as the frozen snapshot pins it.
/// </summary>
public sealed record CaseReportSnapshotSource(
    string Name,
    string Version,
    Guid DocumentId,
    Guid VersionId,
    string Sha256,
    string? BoxFileId,
    string? BoxVersionId);

/// <summary>
/// The immutable record of everything a generated report is made of. It is
/// frozen inside one short transaction, hashed canonically, and never
/// rewritten: a later material change marks the generation stale instead.
/// </summary>
/// <remarks>
/// Bytes are deliberately absent. <see cref="Report"/> carries the rendered
/// facts with empty image and signature content; the signature digest and the
/// per-image and per-source hashes pin the exact bytes, which
/// <see cref="ICaseReportContentSource"/> reopens through custody at render
/// time and re-verifies against those hashes.
///
/// <see cref="EngineerValue"/> is the recorded Engineer's Value field, the
/// figure the report prints, whether typed or filled from a guide card.
/// <see cref="AppliedValuationId"/> names the calculation row a card-based
/// value came from and is absent for typed values (operator, 26 September
/// 2026).
/// </remarks>
public sealed record CaseReportGenerationSnapshot(
    Guid CaseId,
    long CaseVersion,
    string CaseReference,
    string OperationKey,
    CaseReportActor GeneratedBy,
    DateTimeOffset GeneratedAtUtc,
    Guid SignatoryStaffId,
    string SignatureSha256,
    string SignatureContentType,
    Guid CurrentEstimateId,
    int CurrentEstimateVersion,
    ReportRepairCosts Costs,
    decimal EngineerValue,
    Guid? AppliedValuationId,
    CaseReportContentSwitches Content,
    ReportGuideSources Guides,
    DateOnly ReportDate,
    decimal AgreedFee,
    IReadOnlyList<string> FeeDescriptionLines,
    IReadOnlyList<CaseReportSnapshotSource> Sources,
    IReadOnlyList<CaseReportSnapshotImage> Images,
    string TemplateVersion,
    string RendererVersion,
    AssessmentReportSnapshot Report)
{
    /// <summary>The exact Current repair specification used by this generation.</summary>
    public required RepairSpecificationVersion CurrentEstimate { get; init; }

    /// <summary>
    /// The name the report is filed under, its extension included: the
    /// Principal's name for this report, or the standard name, as the work's
    /// sends stood when it was frozen. Frozen so a retried filing
    /// names the same file. Null only on a snapshot frozen before report
    /// names, whose report keeps the renderer's name it was first filed under.
    /// </summary>
    public string? ReportFileName { get; init; }

    /// <summary>
    /// The guide of the valuation card <see cref="AppliedValuationId"/>'s
    /// calculation was based on, as the report was frozen: the guide the
    /// Original report card names beside the Engineer's Value.
    /// Null for a typed value, and on a snapshot frozen before the guide was
    /// kept, where only <see cref="Guides"/> holds it.
    /// </summary>
    public ValuationSource? EngineerValueGuide { get; init; }
}

/// <summary>
/// Where a generated document's file stands, in plain meaning. It is read
/// from the artifact row's own status and identities, so every reader says
/// the same thing about the same row.
/// </summary>
public enum CaseReportArtifactFiling
{
    /// <summary>The row was frozen but holds no file at all: the render never finished.</summary>
    NotProduced,

    /// <summary>The file was drawn and is on its way to Box.</summary>
    BeingStored,

    /// <summary>The file is in Box.</summary>
    Stored,

    /// <summary>Storing the file failed.</summary>
    StorageFailed,

    /// <summary>What became of the file is not known.</summary>
    Unconfirmed,
}

/// <summary>
/// One artifact row of a generation. Logical identities are retained for a
/// Pending or Unknown custody outcome so a retry after process restart can
/// ask custody what actually happened instead of rendering again blindly.
/// </summary>
public sealed record CaseReportArtifactRecord(
    Guid Id,
    Guid GenerationId,
    CaseReportArtifactKind Kind,
    CaseReportArtifactStatus Status,
    string OperationKey,
    Guid? DocumentId,
    Guid? VersionId,
    string? Sha256,
    long? ContentLength,
    string? FileName,
    string? MediaType,
    string? BoxFileId,
    string? BoxVersionId,
    string? PendingContentStorageKey,
    string? FailureCode)
{
    /// <summary>
    /// Where this document's file stands. A Pending row is being stored only
    /// once custody has given it a version; until then no file exists.
    /// </summary>
    [JsonIgnore]
    public CaseReportArtifactFiling Filing => Status switch
    {
        CaseReportArtifactStatus.Confirmed => CaseReportArtifactFiling.Stored,
        CaseReportArtifactStatus.Failed => CaseReportArtifactFiling.StorageFailed,
        CaseReportArtifactStatus.Unknown => CaseReportArtifactFiling.Unconfirmed,
        _ => VersionId is null
            ? CaseReportArtifactFiling.NotProduced
            : CaseReportArtifactFiling.BeingStored,
    };
}

/// <summary>
/// A generation with its frozen snapshot and every artifact asked of it.
/// </summary>
public sealed record CaseReportGenerationRecord(
    Guid Id,
    Guid CaseId,
    long CaseVersion,
    long Version,
    string SnapshotHash,
    CaseReportGenerationSnapshot Snapshot,
    string TemplateVersion,
    string RendererVersion,
    CaseReportGenerationState State,
    DateTimeOffset GeneratedAtUtc,
    Guid? SupersededById,
    IReadOnlyList<CaseReportArtifactRecord> Artifacts)
{
    /// <summary>The work the report was made from; always set by the store.</summary>
    public Guid WorkId { get; init; }

    public CaseWorkKind WorkKind { get; init; }

    /// <summary>
    /// Whether this is a Garage authorisation and invoice Audit's initial
    /// report (<see cref="AssessmentReportSnapshot.InitialReport"/>), stored
    /// with the generation: its sends are counted nowhere.
    /// </summary>
    public bool IsInitial { get; init; }
}

public enum CaseReportGenerationOutcome
{
    Generated,
    NotReady,
    NotFound,
    Pending,
    Failed,
}

public sealed record CaseReportGenerationResult(
    CaseReportGenerationOutcome Outcome,
    CaseReportGenerationRecord? Generation,
    IReadOnlyList<AssessmentReadinessItem> Reasons);

public enum CaseReportFreezeOutcome
{
    /// <summary>The snapshot was frozen and an artifact row now awaits custody.</summary>
    Frozen,

    /// <summary>An earlier attempt already confirmed this exact artifact.</summary>
    AlreadyConfirmed,

    /// <summary>Persisted readiness refused the generation; nothing was written.</summary>
    NotReady,

    /// <summary>The Case does not exist or the actor cannot see it.</summary>
    NotFound,
}

public sealed record CaseReportFreezeResult(
    CaseReportFreezeOutcome Outcome,
    CaseReportGenerationRecord? Generation,
    Guid? ArtifactId,
    IReadOnlyList<AssessmentReadinessItem> Reasons);

/// <summary>
/// One freeze. An <see cref="CaseReportArtifactKind.AssessmentReport"/>
/// request freezes a fresh snapshot; any other kind names the confirmed
/// generation it extends in <see cref="TargetGenerationId"/>.
/// </summary>
public sealed record FreezeCaseReportGenerationRequest(
    ActionActor Actor,
    Guid CaseId,
    long ExpectedCaseVersion,
    string LeaseToken,
    string OperationKey,
    CaseReportArtifactKind Kind,
    string Reason,
    string TemplateVersion,
    string RendererVersion,
    Guid? TargetGenerationId = null,
    CaseWorkSelector Work = CaseWorkSelector.Current);

public sealed record ConfirmCaseReportArtifactRequest(
    ActionActor Actor,
    Guid CaseId,
    Guid GenerationId,
    Guid ArtifactId,
    Guid DocumentId,
    Guid VersionId,
    string Sha256,
    long ContentLength,
    // The name the file was filed under, for the history row; null when the
    // confirming caller did not file it and custody's record holds the name.
    string? FileName,
    string MediaType,
    string? BoxFileId,
    string? BoxVersionId,
    DateTimeOffset OccurredAtUtc);

public sealed record RecordCaseReportArtifactOutcomeRequest(
    ActionActor Actor,
    Guid CaseId,
    Guid GenerationId,
    Guid ArtifactId,
    CaseReportArtifactStatus Status,
    Guid? DocumentId,
    Guid? VersionId,
    string? BoxFileId,
    string? BoxVersionId,
    string? PendingContentStorageKey,
    string? FailureCode,
    DateTimeOffset OccurredAtUtc);

/// <summary>
/// The persistence boundary for report generation. Every write is a short
/// transaction; no rendering, Box or HTTP work ever happens inside
/// one (H7 — deliberately not
/// <c>EfMarketResearchAiJobCompletionStore</c>'s shape).
/// </summary>
public interface ICaseReportGenerationStore
{
    /// <summary>
    /// Reloads permission, lease, expected Case version and persisted
    /// readiness, freezes the immutable snapshot, and writes the generation
    /// plus one Pending artifact row for the requested kind. An operation-key
    /// replay is accepted only for the same command identity. A separate fee
    /// note names and extends the current confirmed generation from its frozen
    /// snapshot; it never freezes or supersedes a report generation.
    /// </summary>
    Task<CaseReportFreezeResult> FreezeAsync(
        FreezeCaseReportGenerationRequest request, CancellationToken cancellationToken);

    Task<CaseReportGenerationRecord> ConfirmArtifactAsync(
        ConfirmCaseReportArtifactRequest request, CancellationToken cancellationToken);

    Task<CaseReportGenerationRecord> RecordArtifactOutcomeAsync(
        RecordCaseReportArtifactOutcomeRequest request, CancellationToken cancellationToken);

    Task<CaseReportGenerationRecord?> GetAsync(
        ActionActor actor, Guid caseId, Guid generationId, CancellationToken cancellationToken);

    /// <summary>
    /// The generation one delivery names, read under the Case's edit lease:
    /// reloads permission, the held lease and the expected Case version, and
    /// requires the generation to be of the work the request names, that
    /// work's current one, confirmed, and at the expected version.
    /// </summary>
    Task<CaseReportGenerationRecord> GetForDeliveryAsync(
        SendCaseReportRequest request, CancellationToken cancellationToken);

    /// <summary>The selected work's current generation.</summary>
    Task<CaseReportGenerationRecord?> GetCurrentAsync(
        ActionActor actor, Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken);

    Task<IReadOnlyList<CaseReportGenerationRecord>> ListAsync(
        ActionActor actor, Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken);

    /// <summary>
    /// Marks the Case's current generation stale. Superseded generations are
    /// never rewritten. Returns the number of generations marked.
    /// </summary>
    Task<int> MarkStaleAsync(Guid caseId, string reasonCode, CancellationToken cancellationToken);

    /// <summary>
    /// Records that a staff member viewed the working draft preview inline.
    /// Idempotent per Case, artifact kind, staff member and
    /// London calendar day: a repeat preview the same day is a silent no-op,
    /// never a second Case-history row.
    /// </summary>
    Task RecordDraftPreviewedAsync(
        RecordCaseReportDraftPreviewedRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Records a generated report file as stored once custody has filed it. A
/// request can end while its file is still on its way to Box; the file is
/// filed afterwards and the report's own record would otherwise stay Pending
/// until someone pressed Generate report again. Each pass confirms at most
/// <c>maximumItems</c> such files and returns how many it confirmed. It
/// leaves alone a report frozen, or a file recorded, in the last three
/// minutes, so it never competes with the request still producing it.
/// </summary>
public interface ISettleFiledCaseReportArtifacts
{
    Task<int> ExecuteAsync(int maximumItems, CancellationToken cancellationToken);
}

/// <summary>
/// Reopens a confirmed generated artifact's immutable bytes. It never
/// regenerates and never returns a Pending, Failed or Unknown artifact.
/// </summary>
public interface IGeneratedCaseArtifactStore
{
    Task<LogicalDocumentContent> OpenAsync(
        ActionActor actor, Guid caseId, Guid generationId, Guid artifactId,
        CancellationToken cancellationToken);
}

/// <summary>
/// Everything one freeze needs, read once from persisted state at the Case
/// version the freeze is guarded against. Image bytes are deliberately absent:
/// freezing pins hashes, and the bytes are opened once at render time.
/// </summary>
public sealed record CaseReportFreezeInputs(
    AssessmentReportProjectionInput Projection,
    CaseReportReadinessInput Readiness,
    string CaseReference,
    long CaseVersion)
{
    /// <summary>The work the inputs were read from.</summary>
    public Guid WorkId { get; init; }

    public CaseWorkKind WorkKind { get; init; }

    /// <summary>
    /// The guide of the card the latest applied valuation was based on, read
    /// with the inputs; null when no applied valuation exists.
    /// </summary>
    public ValuationSource? EngineerValueGuide { get; init; }
}

/// <summary>
/// The one read model a freeze loads. It is composed from the same accepted
/// queries the Assessment screen and the report preview already use.
/// </summary>
public interface ICaseReportSnapshotSource
{
    /// <param name="reuse">
    /// Reads the caller already holds for this Case, used in place of reading
    /// them again; null reads everything.
    /// </param>
    Task<CaseReportFreezeInputs?> GetAsync(
        Guid caseId,
        ActionActor actor,
        CaseWorkSelector work,
        ReportProjectionReuse? reuse,
        CancellationToken cancellationToken);
}

/// <summary>
/// Reads a page already made for one Case and work, handed to the snapshot
/// source so it does not repeat them. The workspace and the applied valuations
/// are the work's own and are used only for that work; the image preparations
/// and the frame's works are the Case's. A value that belongs to another Case
/// is refused.
/// </summary>
public sealed record ReportProjectionReuse(
    CaseWorkSelector Work,
    AssessmentWorkspace? Workspace = null,
    IReadOnlyList<CaseAssetPreparation>? Preparations = null,
    IReadOnlyList<AppliedValuation>? AppliedValuations = null,
    CaseSectionFrame? Frame = null)
{
    /// <summary>
    /// The caller re-reads the Case's version under its own lock and refuses
    /// inputs read at another version, so the source skips its own closing
    /// re-read of the version (#1952). Only the report freeze sets it; a page
    /// read, which has no lock, keeps the source's check.
    /// </summary>
    public bool CallerRechecksVersion { get; init; }

    /// <summary>
    /// The Case's works as the reused frame read them, while the Case is still
    /// at <paramref name="version"/>. Only Create audit adds a work, and it
    /// moves the version, so a frame read at another version is not used.
    /// </summary>
    public CaseWorkSet? WorksFor(Guid caseId, long version)
    {
        if (Frame is { } frame
            && (frame.Summary.CaseId != caseId || frame.Workflow.CaseId != caseId))
        {
            throw new ArgumentException("The reused Case frame belongs to another Case.", nameof(caseId));
        }

        return Frame is { Works: { } works } read && read.Workflow.Version == version ? works : null;
    }

    public AssessmentWorkspace? WorkspaceFor(Guid caseId, CaseWorkSelector work)
    {
        if (Workspace is { Header.CaseId: var workspaceCaseId } && workspaceCaseId != caseId)
        {
            throw new ArgumentException("The reused Assessment workspace belongs to another Case.", nameof(caseId));
        }

        return work == Work ? Workspace : null;
    }

    public IReadOnlyList<CaseAssetPreparation>? PreparationsFor(Guid caseId) =>
        Preparations is { } preparations && preparations.Any(preparation => preparation.CaseId != caseId)
            ? throw new ArgumentException("A reused image preparation belongs to another Case.", nameof(caseId))
            : Preparations;

    public IReadOnlyList<AppliedValuation>? AppliedValuationsFor(Guid caseId, CaseWorkSelector work)
    {
        if (AppliedValuations is { } applied && applied.Any(valuation => valuation.CaseId != caseId))
        {
            throw new ArgumentException("A reused applied valuation belongs to another Case.", nameof(caseId));
        }

        return work == Work ? AppliedValuations : null;
    }
}

/// <summary>
/// Rehydrates a frozen snapshot into a renderable
/// <see cref="AssessmentReportSnapshot"/> by reopening the pinned image and
/// signature bytes through custody and re-verifying them against the frozen
/// hashes.
/// </summary>
public interface ICaseReportContentSource
{
    Task<AssessmentReportSnapshot> ComposeAsync(
        CaseReportGenerationSnapshot snapshot,
        ActionActor actor,
        CancellationToken cancellationToken);
}

/// <summary>
/// The reasons a Case's material facts changed under a generation. They are
/// recorded on the stale transition so the operator sees why regeneration is
/// required.
/// </summary>
public static class CaseReportStaleReasons
{
    public const string AssessmentFactsChanged = "assessment_facts_changed";
    public const string EstimateChanged = "estimate_changed";
    public const string ValuationChanged = "valuation_changed";
    public const string ImagePreparationChanged = "image_preparation_changed";
    public const string SignatoryChanged = "signatory_changed";
    public const string ReportContentChanged = "report_content_changed";
    public const string SourceDocumentsChanged = "source_documents_changed";
}

/// <summary>
/// The Case-history event types a report artifact's <em>presentation</em>
/// records — distinct from generation itself. A preview only ever
/// renders the unretained working draft; a download only ever reopens a
/// confirmed, immutable generation artifact. Neither is a Case mutation: both
/// are recorded at most once per Case (or artifact), staff member and London
/// calendar day, so an operator re-opening the same report repeatedly in one
/// day never grows the Case's history — there is no per-frame browsing log.
/// </summary>
public static class CaseReportPresentationEvents
{
    public const string DraftPreviewed = "case_report_draft_previewed";
    public const string EstimateDocumentPreviewed = "case_estimate_document_previewed";
    public const string ArtifactDownloaded = "case_report_artifact_downloaded";
}

/// <summary>
/// Records a staff member viewing the unretained working draft preview
/// (inline display) of the requested artifact kind.
/// </summary>
public sealed record RecordCaseReportDraftPreviewedRequest(
    ActionActor Actor, Guid CaseId, CaseReportArtifactKind Kind, DateTimeOffset OccurredAtUtc);

/// <summary>
/// The inputs post-review report readiness is decided from, all reloaded from
/// persisted state.
/// </summary>
public sealed record CaseReportReadinessInput(
    CaseAssessmentProjection Assessment,
    Guid? PersistedSignOffEngineerId,
    Guid? AssignedEngineerId,
    IReadOnlyList<SignOffEngineerProfile> EligibleSignOffEngineers,
    RepairSpecificationVersion? CurrentEstimate,
    AppliedValuation? AppliedValuation,
    IReadOnlyList<CaseAssetPreparation> Preparations,
    IReadOnlyDictionary<Guid, DocumentVersion> ConfirmedImageSources,
    // What a Garage authorisation and invoice Audit's report waits for;
    // none on any other Case.
    CaseGarageFacts Garage = default);

public sealed record CaseReportReadinessResult(
    IReadOnlyList<AssessmentReadinessItem> Reasons,
    SignOffEngineerProfile? Signatory,
    IReadOnlyList<PreparedReportImage> Images,
    CaseReportContentSwitches Content,
    DateOnly? RecordedReportDate)
{
    public bool IsReady => Reasons.Count == 0;
}

/// <summary>
/// The one owner of "may this Case's report be generated". It reloads only
/// persisted facts and never re-decides Review-entry lifecycle gates. The
/// Case facts the report prints are
/// <see cref="AssessmentPolicy"/> post-review items, which this rail and
/// <see cref="AssessmentReportProjection.Prepare"/> both compose. The retired
/// D18 Engineer name/qualification/signature items are gone: the selected
/// sign-off account owns those facts.
/// </summary>
public static class CaseReportReadiness
{
    public const string EngineerRequirement = "Engineer";
    public const string SignatoryRequirement = "Sign-off Engineer";
    public const string CurrentEstimateRequirement = "Current repair spec";
    public const string LabourRateRequirement = "Repair spec labour rate";
    public const string RepairerVatRequirement = "Repairer VAT status";
    public const string OverviewImageRequirement = "Overview image";
    public const string ImageSourceRequirement = "Report image sources";
    public const string ValuationCommentaryRequirement = "Valuation commentary";
    public const string UnrelatedDamageRequirement = "Unrelated damage";
    public const string GarageAuthorisationRequirement = "Authorise garage";
    public const string RepairInvoiceRequirement = "Repair invoice";

    // Staff cannot clear these two on the Case: the name and signature are
    // the account's (operator, 26 September 2026).
    private const string AccountResolution =
        "An Administrator sets a name and signature on the account in Accounts.";

    internal static readonly AssessmentReadinessItem SignOffAccountMissing = new(
        SignatoryRequirement, "Case sign-off account",
        "No staff account is a Sign-off Engineer with a signature on file.",
        AccountResolution);

    internal static readonly AssessmentReadinessItem SignOffAccountIncomplete = new(
        SignatoryRequirement, "Case sign-off account",
        "The Sign-off Engineer's account has no name or signature the report can print.",
        AccountResolution);

    /// <summary>
    /// Accounts are offered and the Case resolves to none of them, so staff
    /// clear this one on the Case.
    /// </summary>
    public static readonly AssessmentReadinessItem SignOffEngineerNotChosen = new(
        SignatoryRequirement, "Case record",
        "The Case has no Sign-off Engineer.",
        "Choose the Sign-off Engineer on Case details.");

    /// <summary>
    /// A With Engineer Case that is Unassigned: an Engineer must take it
    /// before its report (operator, 15 October 2026, #1213 ruling 3). Its
    /// words are existing ones (the ribbon's Engineer, the Case record, the
    /// shared refusal and the Assign Engineer action) and no Case section
    /// clears it, so it links none.
    /// </summary>
    public static readonly AssessmentReadinessItem AssignedEngineerMissing = new(
        EngineerRequirement, "Case record",
        CaseLifecycleRules.AssignedEngineerRequired,
        "Assign Engineer");

    /// <summary>
    /// A Garage authorisation and invoice Audit whose garage is not yet
    /// authorised. No Case section
    /// clears it: the Next action's Mark done does, so it links none. Its
    /// words and the Repair invoice blocker's are the operator's.
    /// </summary>
    public static readonly AssessmentReadinessItem GarageAuthorisationMissing = new(
        GarageAuthorisationRequirement, "Case record",
        "The garage has not been authorised.",
        "Mark done");

    /// <summary>
    /// Such an Audit with no confirmed Repair invoice among its files.
    /// Files clears it.
    /// </summary>
    public static readonly AssessmentReadinessItem RepairInvoiceMissing = new(
        RepairInvoiceRequirement, "Case files",
        "No Repair invoice is filed on the Case.",
        "File the repairer's invoice on Files with the type Repair invoice.");

    internal static readonly AssessmentReadinessItem CurrentEstimateMissing = new(
        CurrentEstimateRequirement, "Estimates",
        "No repair spec is Current on the Case.",
        "Import an estimate, bring one back from Glass's or add a new repair spec on the Repair Spec section; Use repair spec switches to an existing one.");

    internal static readonly AssessmentReadinessItem CurrentEstimateEmpty = new(
        CurrentEstimateRequirement, "Estimates",
        "The Current repair spec has no lines.",
        "Add the repair lines to the Current repair spec on the Repair Spec section.");

    internal static readonly AssessmentReadinessItem LabourRateMissing = new(
        LabourRateRequirement, "Estimates",
        "The Current repair spec has no labour rate, and the report prints the hourly rate.",
        "Record the labour rate on the Repair Spec section.");

    // Public so the Case page can open the control it names (issue 898).
    public static readonly AssessmentReadinessItem RepairerVatHandPicked = new(
        RepairerVatRequirement, "Estimates",
        "The Current repair spec charges VAT on a hand-picked set of costs, and the report has no wording for that set.",
        "Use Reset to repairer status beside VAT charged on, on the Repair Spec section.");

    /// <summary>
    /// The repairer VAT blocker, or none when the report has wording for what
    /// the Current repair spec charges VAT on. The preview and generation
    /// both name it, so neither prints a VAT row the template cannot word.
    /// </summary>
    internal static AssessmentReadinessItem? RepairerVatBlocker(RepairSpecificationVersion currentEstimate)
    {
        ArgumentNullException.ThrowIfNull(currentEstimate);
        var details = currentEstimate.Details;
        return ReportRepairCosts.VatLabelOf(details.VatPolicy, details.VatPercent) is null
            ? RepairerVatHandPicked
            : null;
    }

    public static CaseReportReadinessResult Evaluate(CaseReportReadinessInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var assessment = input.Assessment;
        var reasons = new List<AssessmentReadinessItem>(
            AssessmentPolicy.EvaluatePostReviewReadiness(assessment));

        void Require(bool ok, AssessmentReadinessItem item)
        {
            if (!ok)
            {
                reasons.Add(item);
            }
        }

        Require(input.AssignedEngineerId is not null, AssignedEngineerMissing);
        // A Garage authorisation and invoice Audit's report waits for the
        // garage's authorisation, unless its Outcome is a total loss or cash
        // in lieu. Its first report is then the initial one; once that has
        // been sent, the next waits for the repairer's invoice.
        if (input.Garage is { Applies: true, Waived: false })
        {
            Require(input.Garage.Authorised, GarageAuthorisationMissing);
            Require(
                !input.Garage.InitialReportSent || input.Garage.RepairInvoiceFiled,
                RepairInvoiceMissing);
        }
        var signatory = CaseSignOffEngineerResolver.Resolve(
            input.PersistedSignOffEngineerId,
            input.AssignedEngineerId,
            input.EligibleSignOffEngineers);
        if (SignOffBlocker(
                signatory is null ? null : IsComplete(signatory),
                input.EligibleSignOffEngineers.Count > 0) is { } signOff)
        {
            reasons.Add(signOff);
        }

        Require(input.CurrentEstimate is not null, CurrentEstimateMissing);
        Require(input.CurrentEstimate is null || input.CurrentEstimate.Lines.Count > 0, CurrentEstimateEmpty);
        Require(
            input.CurrentEstimate is null || input.CurrentEstimate.Details.HourlyRate > 0m,
            LabourRateMissing);
        if (input.CurrentEstimate is { } estimate && RepairerVatBlocker(estimate) is { } repairerVat)
        {
            reasons.Add(repairerVat);
        }

        // The image tag decides how an image in the report prints (operator,
        // 26 September 2026). The one image a report needs is its Overview;
        // the Close-up is optional (operator, 7 October 2026).
        var images = CaseAssetPreparationPolicy.ForReport(input.Preparations);
        Require(
            images.Any(image => image.Role == CaseAssetReportRole.Overview),
            new(
                OverviewImageRequirement, "Case files",
                "The report prints one Overview image and no image in the report is tagged Overview.",
                "Tag one Case image Overview on the Files section."));
        // Only an image that can print is one of these (operator, 26
        // September 2026), so this names one whose stored version changed
        // between the two reads.
        var changed = images
            .Where(image => !MatchesConfirmedSource(image, input.ConfirmedImageSources))
            .Select(image => input.Preparations.First(item => item.OccurrenceId == image.OccurrenceId).SourceFileName)
            .ToArray();
        Require(
            changed.Length == 0,
            new(
                ImageSourceRequirement, "Case files",
                $"The stored version of {string.Join(", ", changed)} has changed.",
                "Open the Files section to see the image as it is stored now."));

        var content = ContentOf(assessment);
        var recordedDate = Date(assessment, AssessmentVocabulary.ReportDate);
        Require(
            !content.IncludeValuationCommentary
                || AssessmentReportProjection.ValuationCommentaryOf(assessment, input.AppliedValuation?.Reason) is not null,
            new(
                ValuationCommentaryRequirement, "Valuation",
                "Valuation commentary is selected for the report but none is recorded.",
                "Write the valuation commentary on the Report section, or turn off Valuation commentary under Report wording on the Report section.",
                Field: AssessmentVocabulary.ReportValuationCommentaryText));
        Require(
            !content.IncludeUnrelatedDamage
                || !string.IsNullOrWhiteSpace(Value(assessment, AssessmentVocabulary.DamageUnrelated)),
            new(
                UnrelatedDamageRequirement, "Report",
                "Unrelated damage is selected for the report but none is recorded.",
                "Record the unrelated damage on the Damage section, or turn off Unrelated damage under Report wording on the Report section.",
                Field: AssessmentVocabulary.DamageUnrelated));

        return new(reasons, signatory, images, content, recordedDate);
    }

    /// <summary>
    /// The Sign-off Engineer blocker, or none when the Case's Sign-off
    /// Engineer can sign the report. <paramref name="resolvedIsComplete"/> is
    /// null when the Case resolves to no account.
    /// </summary>
    internal static AssessmentReadinessItem? SignOffBlocker(bool? resolvedIsComplete, bool accountsOffered) =>
        resolvedIsComplete switch
        {
            true => null,
            false => SignOffAccountIncomplete,
            null => accountsOffered ? SignOffEngineerNotChosen : SignOffAccountMissing,
        };

    /// <summary>
    /// The report content switches as persisted, read through
    /// <see cref="CaseReportContentSwitches.IsOn"/>: absent means off for
    /// the first three and on for the court line and the statement.
    /// </summary>
    public static CaseReportContentSwitches ContentOf(CaseAssessmentProjection assessment)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        return new(
            Flag(assessment, AssessmentVocabulary.ReportDiscloseGuideSource),
            Flag(assessment, AssessmentVocabulary.ReportValuationCommentary),
            Flag(assessment, AssessmentVocabulary.ReportIncludeUnrelatedDamage),
            Flag(assessment, AssessmentVocabulary.ReportFaoTheCourt),
            Flag(assessment, AssessmentVocabulary.ReportIncludeStatementOfTruth));
    }

    /// <summary>
    /// The report date a generation freezes: the Report date recorded on the
    /// Case when there is one, otherwise the date generation itself is
    /// happening on (operator, 7 October 2026). Generation never writes its
    /// date back into the Case.
    /// </summary>
    public static DateOnly ResolveReportDate(DateOnly? recorded, DateOnly generatedOn) =>
        recorded ?? generatedOn;

    // An eligible account always has a PNG signature (the query requires one),
    // so only the printed name can be missing.
    private static bool IsComplete(SignOffEngineerProfile profile) =>
        !string.IsNullOrWhiteSpace(profile.PrintedName);

    private static bool MatchesConfirmedSource(
        PreparedReportImage image,
        IReadOnlyDictionary<Guid, DocumentVersion> confirmed) =>
        confirmed.TryGetValue(image.OccurrenceId, out var version)
        && version.Id == image.VersionId
        && string.Equals(version.Sha256, image.Sha256, StringComparison.Ordinal);

    private static string? Value(CaseAssessmentProjection assessment, string path) =>
        assessment.Field(path)?.Value;

    private static bool Flag(CaseAssessmentProjection assessment, string path) =>
        CaseReportContentSwitches.IsOn(path, Value(assessment, path));

    private static DateOnly? Date(CaseAssessmentProjection assessment, string path) =>
        Value(assessment, path) is { } value
            && DateOnly.TryParseExact(
                value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;
}

/// <summary>
/// Generates exactly one requested artifact from an immutable frozen
/// snapshot. The sequence is fixed: guard and freeze in a short transaction,
/// render and retain outside every transaction, then confirm or record the
/// custody outcome in a second short transaction. A concurrent material Case
/// change between freeze and confirm leaves the generation confirmed but
/// stale — rendering finishing later never makes it current again. A retry
/// asks custody what was filed first and never draws again a file custody
/// already holds.
/// </summary>
public sealed class GenerateCaseReport(
    ICaseReportGenerationStore store,
    ICaseReportContentSource contentSource,
    IAssessmentReportRenderer renderer,
    IRenderCaseEstimateDocument repairSpecificationDocuments,
    ICaseArtifactCustody custody,
    ICaseArtifactCustodyStatus custodyStatus,
    TimeProvider timeProvider) : IGenerateCaseReport
{
    // Not async: the batch is an ambient scope the custody adapters read from
    // the calling flow, so it must be opened in the caller's own flow.
    public IAsyncDisposable BeginBatch() => custody.BeginDocumentBatch();

    /// <summary>
    /// The generation a fee note is made for once a report request has run:
    /// the report's own, when the generation is Confirmed with a Confirmed
    /// report artifact and no Confirmed fee note yet; null otherwise, for
    /// any other kind, and for an initial report, which has no fee note. The
    /// one statement of the pairing the Case page and the MCP tool both make.
    /// </summary>
    public static Guid? FeeNoteTargetOf(CaseReportArtifactKind requested, CaseReportGenerationRecord? generation) =>
        requested == CaseReportArtifactKind.AssessmentReport
        && HasConfirmedReport(generation)
        && !generation.IsInitial
        && !generation.Artifacts.Any(artifact => artifact is
        {
            Kind: CaseReportArtifactKind.FeeNote,
            Status: CaseReportArtifactStatus.Confirmed,
        })
            ? generation.Id
            : null;

    /// <summary>
    /// The generation the Principal's own invoice (the ULA Invoice) is made
    /// for once a report request has run, as <see cref="FeeNoteTargetOf"/>
    /// pairs the fee note: the report's own, when the generation is Confirmed
    /// with a Confirmed report artifact, its frozen report has an invoice to
    /// make (<see cref="UlaInvoiceCalculation.IsDue"/>: a Total loss and a
    /// Cash in lieu have none), and it has no Confirmed invoice yet;
    /// null otherwise, for any other kind, and for an initial report.
    /// </summary>
    public static Guid? PrincipalInvoiceTargetOf(
        CaseReportArtifactKind requested, CaseReportGenerationRecord? generation) =>
        requested == CaseReportArtifactKind.AssessmentReport
        && HasConfirmedReport(generation)
        && !generation.IsInitial
        && !generation.Artifacts.Any(artifact => artifact is
        {
            Kind: CaseReportArtifactKind.PrincipalInvoice,
            Status: CaseReportArtifactStatus.Confirmed,
        })
        && UlaInvoiceCalculation.IsDue(generation.Snapshot.Report)
            ? generation.Id
            : null;

    /// <summary>
    /// Whether <paramref name="generation"/> is Confirmed with a Confirmed
    /// report artifact: the generation every companion a report request goes
    /// on to make is made for.
    /// </summary>
    internal static bool HasConfirmedReport([NotNullWhen(true)] CaseReportGenerationRecord? generation) =>
        generation is { State: CaseReportGenerationState.Confirmed }
        && generation.Artifacts.Any(artifact => artifact is
        {
            Kind: CaseReportArtifactKind.AssessmentReport,
            Status: CaseReportArtifactStatus.Confirmed,
        });

    public async Task<CaseReportGenerationResult> ExecuteAsync(
        GenerateCaseReportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);

        var frozen = await store.FreezeAsync(
            new FreezeCaseReportGenerationRequest(
                request.Actor,
                request.CaseId,
                request.ExpectedCaseVersion,
                request.LeaseToken,
                request.OperationKey,
                request.Kind,
                request.Reason,
                AssessmentReportContract.TemplateVersion,
                renderer.EngineVersion,
                request.TargetGenerationId,
                request.Work),
            cancellationToken).ConfigureAwait(false);

        switch (frozen.Outcome)
        {
            case CaseReportFreezeOutcome.NotFound:
                return new(CaseReportGenerationOutcome.NotFound, null, []);
            case CaseReportFreezeOutcome.NotReady:
                return new(CaseReportGenerationOutcome.NotReady, null, frozen.Reasons);
            case CaseReportFreezeOutcome.AlreadyConfirmed:
                return new(CaseReportGenerationOutcome.Generated, frozen.Generation, []);
        }

        var generation = frozen.Generation
            ?? throw new InvalidOperationException("A frozen generation is required.");
        var artifact = generation.Artifacts.Single(item => item.Id == frozen.ArtifactId);
        var artifactKind = artifact.Kind;

        // Restart-safe retry: ask custody what was filed under this artifact
        // before drawing anything. A drawn file carries its own creation
        // time, so a second drawing never matches the bytes custody holds
        // and custody would refuse it. The status read is occurrence-exact
        // (G24) and the artifact record keeps no occurrence id, so the read is
        // by the retain operation key, which is this artifact's recovery
        // identity (G15) and addresses the same object. The artifact row need
        // not hold a version: a request that ended after custody recorded the
        // file and before its outcome was written left none.
        if (artifact.Status != CaseReportArtifactStatus.Confirmed)
        {
            var status = await custodyStatus
                .FindByOperationKeyAsync(request.Actor, request.CaseId, artifact.OperationKey, cancellationToken)
                .ConfigureAwait(false);
            if (status is { Disposition: CaseArtifactCustodyDisposition.Confirmed })
            {
                // Custody's record holds the name; the report's is frozen.
                var filedName = artifact.FileName
                    ?? (artifactKind == CaseReportArtifactKind.AssessmentReport ? generation.Snapshot.ReportFileName : null);
                return Result(await ConfirmAsync(request, generation, artifact, status, filedName, cancellationToken)
                    .ConfigureAwait(false));
            }
            if (status is not null)
            {
                return await RecordOutcomeAsync(request, generation, artifact, status, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var rendered = artifactKind == CaseReportArtifactKind.RepairSpecification
            ? await RenderRepairSpecificationAsync(request, generation, cancellationToken)
                .ConfigureAwait(false)
            : await RenderFromSnapshotAsync(request, generation, artifactKind, cancellationToken)
                .ConfigureAwait(false);

        // The report is filed under its frozen name; its companions keep the
        // names their renderer gives them.
        var fileName = artifactKind == CaseReportArtifactKind.AssessmentReport
            ? generation.Snapshot.ReportFileName ?? rendered.SuggestedFileName
            : rendered.SuggestedFileName;
        await using var content = new MemoryStream(rendered.Pdf, writable: false);
        var retained = await custody.RetainAsync(
            new CaseArtifactCustodyRequest(
                request.Actor,
                request.CaseId,
                IntakeReceiptId: null,
                OccurrenceIdentity: OccurrenceIdentityOf(generation.Id, artifactKind),
                OperationKey: artifact.OperationKey,
                FileName: fileName,
                MediaType: "application/pdf",
                ContentLength: rendered.Pdf.LongLength,
                Sha256: rendered.Sha256,
                Content: content,
                // The Audit work's report is filed in the a. folder.
                Folder: generation.WorkKind == CaseWorkKind.Audit
                    ? CaseCustodyFolder.Audit
                    : CaseCustodyFolder.Case,
                SeriesIdentity: SeriesIdentityOf(generation, artifactKind)),
            cancellationToken).ConfigureAwait(false);

        if (retained.Disposition == CaseArtifactCustodyDisposition.Confirmed)
        {
            return Result(await ConfirmAsync(request, generation, artifact, retained, fileName, cancellationToken)
                .ConfigureAwait(false));
        }

        return await RecordOutcomeAsync(request, generation, artifact, retained, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Records what custody said about a file it has not confirmed, with
    /// custody's own identities, and answers Failed or Pending.
    /// </summary>
    private async Task<CaseReportGenerationResult> RecordOutcomeAsync(
        GenerateCaseReportRequest request,
        CaseReportGenerationRecord generation,
        CaseReportArtifactRecord artifact,
        CaseArtifactCustodyResult custodyResult,
        CancellationToken cancellationToken)
    {
        var recorded = await store.RecordArtifactOutcomeAsync(
            new RecordCaseReportArtifactOutcomeRequest(
                request.Actor,
                request.CaseId,
                generation.Id,
                artifact.Id,
                StatusOf(custodyResult.Disposition),
                custodyResult.DocumentId,
                custodyResult.VersionId,
                custodyResult.BoxFileId,
                custodyResult.BoxVersionId,
                custodyResult.PendingContentStorageKey,
                custodyResult.FailureCode,
                timeProvider.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);
        return new(
            custodyResult.Disposition == CaseArtifactCustodyDisposition.Failed
                ? CaseReportGenerationOutcome.Failed
                : CaseReportGenerationOutcome.Pending,
            recorded,
            []);
    }

    private async Task<RenderedReportArtifact> RenderFromSnapshotAsync(
        GenerateCaseReportRequest request,
        CaseReportGenerationRecord generation,
        CaseReportArtifactKind kind,
        CancellationToken cancellationToken)
    {
        var report = await contentSource
            .ComposeAsync(generation.Snapshot, request.Actor, cancellationToken)
            .ConfigureAwait(false);
        report.Validate();

        using var render = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        render.CancelAfter(AssessmentReportRenderPolicy.RenderTimeout);
        return await new GenerateAssessmentReportDraft(renderer)
            .ExecuteAsync(report, kind, render.Token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The repair specification a delivery attaches (v28 P22) is the document
    /// the specification section already prints, rendered from the estimate
    /// this generation pinned. An estimate that has moved on since, or one
    /// that cannot be printed, fails the artifact closed rather than
    /// attaching a specification the report never priced.
    /// </summary>
    private async Task<RenderedReportArtifact> RenderRepairSpecificationAsync(
        GenerateCaseReportRequest request,
        CaseReportGenerationRecord generation,
        CancellationToken cancellationToken)
    {
        var pinned = generation.Snapshot;
        var document = await repairSpecificationDocuments
            .ExecuteAsync(request.CaseId, pinned.CurrentEstimateId, request.Actor, cancellationToken)
            .ConfigureAwait(false);
        if (document.Outcome != RenderCaseEstimateDocumentOutcome.Rendered || document.Artifact is null)
        {
            throw new ReportRenderRejectedException(document.Reasons.Count > 0
                ? string.Join(" ", document.Reasons)
                : "The repair specification this generation pinned cannot be printed.");
        }
        if (document.EstimateVersion != pinned.CurrentEstimateVersion)
        {
            throw new ReportRenderRejectedException(
                $"The repair specification is at version {document.EstimateVersion}, "
                + $"not the version {pinned.CurrentEstimateVersion} this generation pinned.");
        }
        return document.Artifact;
    }

    /// <summary>
    /// The custody occurrence identity of one generated artifact. It is
    /// derived from the generation and the kind, so a retry of the same
    /// generation addresses the same object.
    /// </summary>
    public static string OccurrenceIdentityOf(Guid generationId, CaseReportArtifactKind kind) =>
        $"case-report:{generationId:D}:{kind}";

    /// <summary>
    /// The series a generated artifact replaces earlier ones in: the same kind
    /// for the same work, and for a repair specification the same estimate.
    /// A regeneration is filed in Box as a new version of the series' file
    /// (operator, 4 November 2026).
    /// </summary>
    public static string SeriesIdentityOf(CaseReportGenerationRecord generation, CaseReportArtifactKind kind)
    {
        ArgumentNullException.ThrowIfNull(generation);
        return kind == CaseReportArtifactKind.RepairSpecification
            ? $"case-report:{generation.WorkId:D}:{kind}:{generation.Snapshot.CurrentEstimateId:D}"
            : $"case-report:{generation.WorkId:D}:{kind}";
    }

    private Task<CaseReportGenerationRecord> ConfirmAsync(
        GenerateCaseReportRequest request,
        CaseReportGenerationRecord generation,
        CaseReportArtifactRecord artifact,
        CaseArtifactCustodyResult custodyResult,
        string? fileName,
        CancellationToken cancellationToken) => store.ConfirmArtifactAsync(
            new ConfirmCaseReportArtifactRequest(
                request.Actor,
                request.CaseId,
                generation.Id,
                artifact.Id,
                custodyResult.DocumentId ?? throw new InvalidOperationException(
                    "A confirmed case artifact must carry its logical document identity."),
                custodyResult.VersionId ?? throw new InvalidOperationException(
                    "A confirmed case artifact must carry its logical version identity."),
                custodyResult.Sha256 ?? throw new InvalidOperationException(
                    "A confirmed case artifact must carry its content hash."),
                custodyResult.ContentLength ?? throw new InvalidOperationException(
                    "A confirmed case artifact must carry its content length."),
                fileName,
                custodyResult.MediaType ?? "application/pdf",
                custodyResult.BoxFileId,
                custodyResult.BoxVersionId,
                timeProvider.GetUtcNow()),
            cancellationToken);

    private static CaseReportGenerationResult Result(CaseReportGenerationRecord generation) =>
        new(CaseReportGenerationOutcome.Generated, generation, []);

    private static CaseReportArtifactStatus StatusOf(CaseArtifactCustodyDisposition disposition) =>
        disposition switch
        {
            CaseArtifactCustodyDisposition.Pending => CaseReportArtifactStatus.Pending,
            CaseArtifactCustodyDisposition.Failed => CaseReportArtifactStatus.Failed,
            CaseArtifactCustodyDisposition.Unknown => CaseReportArtifactStatus.Unknown,
            _ => throw new ArgumentOutOfRangeException(
                nameof(disposition), disposition, "A confirmed custody disposition is not recorded as an outcome."),
        };
}
