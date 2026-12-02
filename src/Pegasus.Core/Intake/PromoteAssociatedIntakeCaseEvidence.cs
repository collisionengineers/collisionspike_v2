using System.Security.Cryptography;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Intake;

/// <summary>
/// Files the retained evidence from a system-associated receipt on its already
/// matched Case: its source email, its documents and its selected photographs.
/// A receipt filed here is not held; holding custody and Case custody use
/// different operation identities, and confirmation in the holding area is
/// not filing. Once filed, an open Audit awaiting its original report has it
/// recognised among the filed files. A recording that waits for a
/// Case editor neither fails nor holds back the filing:
/// <see cref="RetryDeferredOriginalReportRecognition"/> records it once the
/// lease ends (#1981).
/// </summary>
public sealed class PromoteAssociatedIntakeCaseEvidence(
    IIntakeArtifactStore artifactStore,
    ICaseArtifactCustody custody,
    IAutomaticCaseEvidencePromotionStore promotionStore,
    RecogniseFiledOriginalReport? recogniseOriginalReport = null,
    FillCaseFromVehicleCapture? captureFill = null)
{
    private static readonly ActionActor SystemWorkerActor =
        ActionActor.SystemWorker("intake-processing");

    public async Task<AutomaticCaseEvidencePromotionOutcome> ExecuteAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.CurrentCaseId is not { } caseId)
        {
            return AutomaticCaseEvidencePromotionOutcome.NotApplicable;
        }

        // A registered Image intake reaches the Case through its merge: the
        // fold moves the Vehicle images folder into the Case folder and files
        // what it held, documents and photographs alike, on the Case. Filing them here as well would place them on the Case twice.
        if (receipt.Decision == IntakeDecision.ImageIntakeRegistered)
        {
            return AutomaticCaseEvidencePromotionOutcome.NotApplicable;
        }

        var outcome = await FileAsync(receipt, caseId, cancellationToken);
        if (outcome != AutomaticCaseEvidencePromotionOutcome.Failed)
        {
            if (recogniseOriginalReport is not null)
            {
                await recogniseOriginalReport.ExecuteAsync(caseId, receipt, cancellationToken);
            }

            // A capture PDF's vehicle identity fills the Case its evidence
            // joined; a receipt without one fills nothing.
            if (captureFill is not null)
            {
                await captureFill.ExecuteAsync(caseId, receipt.Id, cancellationToken);
            }
        }

        return outcome;
    }

    private async Task<AutomaticCaseEvidencePromotionOutcome> FileAsync(
        IntakeReceipt receipt,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        // A matched follow-up is filed whether or not it carries photographs:
        // its email and documents belong on the Case too (operator, 23 September 2026).
        // A receipt that retained nothing has nothing to file.
        if (receipt.AssetRecords.Count == 0)
        {
            return AutomaticCaseEvidencePromotionOutcome.NotApplicable;
        }
        var selectedPhotographIds = InstructionEvidenceImages.Select(receipt.AssetRecords)
            .Select(asset => asset.Id)
            .ToHashSet();
        var assets = SelectAssets(receipt, selectedPhotographIds);
        if (assets.Length == 0)
        {
            return AutomaticCaseEvidencePromotionOutcome.NotApplicable;
        }

        var preparation = await promotionStore.PrepareAsync(
            new(
                receipt.Id,
                caseId,
                assets.Select(asset => asset.Id).ToArray(),
                selectedPhotographIds.Count != 0,
                PhotoCapture.PhotoCaptureIntakeRules.DefersCaseImageCompletion(receipt.SourceIdentity.Channel)),
            cancellationToken);
        if (preparation.Disposition != AutomaticCaseEvidencePromotionPreparationDisposition.Ready)
        {
            return AutomaticCaseEvidencePromotionOutcome.NotApplicable;
        }

        var pending = false;
        var failed = false;
        await using var batch = custody.BeginDocumentBatch();
        foreach (var asset in assets)
        {
            var content = await artifactStore.ReadAsync(asset.StorageKey, cancellationToken)
                ?? throw new FileNotFoundException($"The retained intake asset '{asset.Id}' is unavailable.");
            Verify(asset, content.Span);
            await using var stream = DocumentContentCachePublisherExtensions.StreamOf(content);
            var retained = await custody.RetainAsync(
                new(
                    SystemWorkerActor,
                    preparation.CaseId,
                    receipt.Id,
                    asset.Id.ToString("N"),
                    AutomaticCaseEvidencePromotionOperationKey.For(
                        preparation.CaseId, receipt.Id, asset.Id),
                    asset.FileName,
                    asset.MediaType,
                    asset.ContentLength,
                    asset.ContentHash,
                    stream,
                    // A file a member of staff uploaded to a declared Case
                    // takes the type they chose for it;
                    // a photo link's file the type its capture declared by its
                    // kind, with or without a Case when it arrived.
                    asset.Kind != IntakeAssetKind.Source
                        ? IntakeCaseEvidenceRoles.For(asset.Kind, asset.MediaType)
                        : receipt.SourceIdentity.Channel == IntakeSourceChannel.PhotoCapture
                            ? IntakeCaseEvidenceRoles.ForPhotoCapture(asset.MediaType, receipt.DeclaredDocumentType)
                            : receipt.HasDeclaredDestination
                                ? IntakeCaseEvidenceRoles.ForDeclaredUpload(asset.MediaType, receipt.DeclaredDocumentType)
                                : IntakeCaseEvidenceRoles.For(asset.Kind, asset.MediaType),
                    DocumentSource.Intake,
                    preparation.ExpectedCaseVersion,
                    IsAutomaticIntakeEvidencePromotion: true,
                    // The bytes were just read, and verified, from this copy.
                    RetainedStorageKey: asset.StorageKey),
                cancellationToken);
            pending |= retained.Disposition is CaseArtifactCustodyDisposition.Pending
                or CaseArtifactCustodyDisposition.Unknown;
            failed |= retained.Disposition == CaseArtifactCustodyDisposition.Failed;
        }

        return failed ? AutomaticCaseEvidencePromotionOutcome.Failed
            : pending ? AutomaticCaseEvidencePromotionOutcome.Pending
            : AutomaticCaseEvidencePromotionOutcome.Confirmed;
    }

    private static IntakeAssetRecord[] SelectAssets(
        IntakeReceipt receipt,
        HashSet<Guid> selectedPhotographs)
    {
        if (IntakeFileIdentity.SourceAsset(receipt) is null)
        {
            throw new IntakeArtifactIntegrityException();
        }
        return IntakeFileIdentity.Ordered(receipt)
            .Where(asset => asset.Kind == IntakeAssetKind.Source
                && asset.Disposition == IntakeAssetDisposition.Source
                || asset.Kind == IntakeAssetKind.Attachment
                && asset.Disposition == IntakeAssetDisposition.Attachment
                && !InstructionEvidenceImages.IsImage(asset.MediaType)
                || selectedPhotographs.Contains(asset.Id))
            .Where(asset => asset.ContentLength > 0
                && asset.ContentHash.Length == 64
                && !string.IsNullOrWhiteSpace(asset.StorageKey)
                && !string.IsNullOrWhiteSpace(asset.FileName)
                && !string.IsNullOrWhiteSpace(asset.MediaType))
            .DistinctBy(asset => asset.Id)
            .ToArray();
    }

    private static void Verify(IntakeAssetRecord asset, ReadOnlySpan<byte> content)
    {
        if (content.Length != asset.ContentLength
            || !string.Equals(
                Convert.ToHexString(SHA256.HashData(content)), asset.ContentHash,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new IntakeArtifactIntegrityException();
        }
    }
}

public enum AutomaticCaseEvidencePromotionOutcome
{
    NotApplicable,
    Pending,
    Failed,
    Confirmed
}

public enum AutomaticCaseEvidencePromotionPreparationDisposition
{
    NotApplicable,
    Ready
}

public sealed record AutomaticCaseEvidencePromotionPreparation(
    AutomaticCaseEvidencePromotionPreparationDisposition Disposition,
    Guid CaseId = default,
    long ExpectedCaseVersion = 0);

/// <param name="DefersCaseImageCompletion">
/// A photo link's photos complete the Case's images when the capture settles,
/// not as each one files. False, the default, for every other receipt,
/// and for every plan recorded before the flag existed.
/// </param>
public sealed record AutomaticCaseEvidencePromotionRequest(
    Guid IntakeReceiptId,
    Guid CaseId,
    IReadOnlyList<Guid> AssetIds,
    bool HasSelectedPhotographs,
    bool DefersCaseImageCompletion = false);

public sealed record AutomaticCaseEvidencePromotionPlan(
    IReadOnlyList<Guid> AssetIds,
    bool HasSelectedPhotographs,
    bool DefersCaseImageCompletion = false);

/// <summary>Durably establishes one Case-filing plan before content is handed to custody.</summary>
public interface IAutomaticCaseEvidencePromotionStore
{
    Task<AutomaticCaseEvidencePromotionPreparation> PrepareAsync(
        AutomaticCaseEvidencePromotionRequest request,
        CancellationToken cancellationToken);
}

public static class AutomaticCaseEvidencePromotionOperationKey
{
    public static string For(Guid caseId, Guid receiptId, Guid assetId) =>
        $"case-intake:{caseId:N}:{receiptId:N}:{assetId:N}";

    public static string Plan(Guid receiptId) => $"case-intake-promotion:{receiptId:N}";
}

/// <summary>
/// The source-occurrence identity a received photograph takes on its Case,
/// and its inverse. Filed by itself it is the intake asset's id
/// (<see cref="PromoteAssociatedIntakeCaseEvidence"/>); folded in with a
/// Vehicle images record it is the fold's own key for that photograph.
/// The Case page reads the asset back from either, so a photo
/// link's photographs keep their story on the Case however they came.
/// </summary>
public static class IntakeImageOccurrenceIdentity
{
    private const string FoldedPhotographSegment = ":photograph:";

    public static string Folded(string foldOperationKey, Guid assetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(foldOperationKey);
        return $"{foldOperationKey}{FoldedPhotographSegment}{assetId:N}";
    }

    public static bool TryReadAssetId(string? occurrenceIdentity, out Guid assetId)
    {
        assetId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(occurrenceIdentity))
        {
            return false;
        }

        var identity = occurrenceIdentity.Trim();
        var folded = identity.LastIndexOf(FoldedPhotographSegment, StringComparison.Ordinal);
        return Guid.TryParseExact(
            folded < 0 ? identity : identity[(folded + FoldedPhotographSegment.Length)..],
            "N",
            out assetId);
    }
}

/// <summary>
/// The role a retained intake file takes when it is filed on a Case, by this
/// filer, by the image fold or by Case creation: a photograph is an image,
/// even when it is the received file itself (a photograph uploaded to a
/// Case); any other received file is the original source, and anything else
/// is correspondence.
/// </summary>
public static class IntakeCaseEvidenceRoles
{
    public static DocumentSemanticRole For(IntakeAssetKind kind, string mediaType) =>
        InstructionEvidenceImages.IsImage(mediaType) ? DocumentSemanticRole.Image
        : kind == IntakeAssetKind.Source ? DocumentSemanticRole.OriginalSource
        : DocumentSemanticRole.Correspondence;

    /// <summary>
    /// The role a file takes when a member of staff uploaded it to a declared
    /// Case: a photograph is an Image whatever was chosen; otherwise the type
    /// chosen for it, Other when none.
    /// </summary>
    public static DocumentSemanticRole ForDeclaredUpload(string mediaType, DocumentSemanticRole? chosen) =>
        InstructionEvidenceImages.IsImage(mediaType) ? DocumentSemanticRole.Image
        : chosen ?? DocumentTypePolicy.DefaultUploadType;

    /// <summary>
    /// The role a photo link's file takes: the type its capture declared for
    /// it by its kind, Other for paperwork and video whatever their format;
    /// a photograph declares none and is an Image.
    /// </summary>
    public static DocumentSemanticRole ForPhotoCapture(string mediaType, DocumentSemanticRole? declared) =>
        declared ?? ForDeclaredUpload(mediaType, chosen: null);
}
