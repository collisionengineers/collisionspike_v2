using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Custody;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfQueuedCustodyProcessor(
    IDbContextFactory<PegasusDbContext> dbContextFactory,
    IExternalWorkStore workStore,
    ICaseCustody caseCustody,
    TimeProvider timeProvider,
    IDocumentContentCachePublisher? cachePublisher = null,
    PrefetchedExternalWork? prefetched = null,
    ICommittedExternalWorkPublisher? committedPublisher = null) : IProcessQueuedCustody
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);

    public async Task ExecuteAsync(Guid workId, CancellationToken cancellationToken)
    {
        if (workId == Guid.Empty)
        {
            throw new ArgumentException("A custody work identifier is required.", nameof(workId));
        }

        var leaseToken = Guid.NewGuid().ToString("N");
        CustodyWorkPayload payload;
        while (true)
        {
            await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var work = prefetched?.Take(workId)
                ?? await context.ExternalWorkItems
                    .AsNoTracking()
                    .SingleOrDefaultAsync(value => value.Id == workId, cancellationToken)
                ?? throw new InvalidOperationException("The custody work item is unavailable.");
            if (work.Kind is not (ExternalWorkKinds.CreateCaseCustody
                or ExternalWorkKinds.CreateAuditReferenceCustody
                or ExternalWorkKinds.CreateImageCaseCustody
                or ExternalWorkKinds.MergeImageCaseCustody))
            {
                throw new InvalidDataException("The external work item is not a supported custody operation.");
            }

            if (work.State is "completed" or "failed")
            {
                return;
            }

            var now = timeProvider.GetUtcNow();
            if (string.Equals(work.State, "processing", StringComparison.Ordinal)
                && work.LeaseExpiresAtUtc > now)
            {
                throw new InvalidOperationException("The custody work item is already leased.");
            }

            if (work.State is not ("pending" or "dispatching" or "queued" or "processing"))
            {
                throw new InvalidDataException(
                    $"The custody work item has unknown state '{work.State}'.");
            }

            var claimed = await context.ExternalWorkItems
                .Where(value => value.Id == work.Id
                    && value.State == work.State
                    && value.LeaseToken == work.LeaseToken
                    && value.LeaseExpiresAtUtc == work.LeaseExpiresAtUtc)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(value => value.State, "processing")
                    .SetProperty(value => value.AttemptCount, value => value.AttemptCount + 1)
                    .SetProperty(value => value.LeaseToken, leaseToken)
                    .SetProperty(value => value.LeaseExpiresAtUtc, now.Add(LeaseDuration))
                    .SetProperty(value => value.FailureCode, (string?)null)
                    .SetProperty(value => value.FailureReason, (string?)null),
                    cancellationToken);
            if (claimed == 0)
            {
                continue;
            }

            try
            {
                payload = work.Kind switch
                {
                    ExternalWorkKinds.CreateImageCaseCustody => await LoadImageCreatePayloadAsync(
                        context,
                        RequireImageIntakeId(work),
                        work.OperationKey,
                        work.CaseRootCreationToken,
                        cancellationToken),
                    ExternalWorkKinds.MergeImageCaseCustody => await LoadImageMergePayloadAsync(
                        context,
                        RequireImageIntakeId(work),
                        work.OperationKey,
                        cancellationToken),
                    _ => await LoadPayloadAsync(
                        context,
                        work.Kind,
                        work.CaseId ?? throw new InvalidDataException(
                            "The case custody work item has no owning case."),
                        work.OperationKey,
                        work.CaseRootCreationToken,
                        work.AuditFolderCreationToken,
                        cancellationToken)
                };
            }
            catch (Exception exception)
            {
                await workStore.FailProcessingAsync(
                    workId,
                    leaseToken,
                    timeProvider.GetUtcNow(),
                    GetFailureCode(exception),
                    GetFailureReason(exception),
                    CancellationToken.None);
                throw;
            }

            break;
        }

        try
        {
            var leaseGuard = new CustodyEffectLeaseGuard(
                token => workStore.HoldsProcessingLeaseAsync(workId, leaseToken, token));
            if (payload is ImageMergePayload imageMerge)
            {
                // The fold reads its lease just before its Box work: a wait,
                // a failure or a recording checks it in the write it makes.
                await ProcessImageMergeAsync(
                    workId, leaseToken, imageMerge, leaseGuard, cancellationToken);
                return;
            }
            await leaseGuard.RequireCurrentAsync(cancellationToken);
            if (payload is ImageCreatePayload imageCreate)
            {
                await ProcessImageCreateAsync(
                    workId, leaseToken, imageCreate, leaseGuard, cancellationToken);
                return;
            }

            var casePayload = (WorkPayload)payload;
            var isAuditCustody = string.Equals(
                casePayload.WorkKind,
                ExternalWorkKinds.CreateAuditReferenceCustody,
                StringComparison.Ordinal);
            // The Audit's a. folder is created inside the Case's existing folder.
            var root = isAuditCustody
                ? await ExistingCaseRootAsync(
                    casePayload.CaseId,
                    casePayload.CaseReference,
                    casePayload.CaseRootRemoteId,
                    cancellationToken)
                : await caseCustody.CreateCaseRootAsync(
                    casePayload.CaseId,
                    casePayload.CaseReference,
                    RequireCreationOwner(casePayload.CaseRootCreationToken),
                    $"{casePayload.OperationKey}:root",
                    leaseGuard,
                    cancellationToken);
            await leaseGuard.RequireCurrentAsync(cancellationToken);
            if (isAuditCustody)
            {
                if (string.IsNullOrWhiteSpace(casePayload.AuditReference))
                {
                    throw new InvalidDataException(
                        "The later Audit custody operation has no allocated Audit identity.");
                }
                var auditFolderRemoteId = await caseCustody.CreateAuditReferenceFolderAsync(
                    root,
                    casePayload.AuditReference,
                    RequireCreationOwner(casePayload.AuditFolderCreationToken),
                    $"{casePayload.OperationKey}:audit",
                    leaseGuard,
                    cancellationToken);
                await leaseGuard.RequireCurrentAsync(cancellationToken);
                await CompleteAuditCustodyAsync(
                    workId,
                    leaseToken,
                    root,
                    auditFolderRemoteId,
                    cancellationToken);
            }
            else
            {
                if (casePayload.IntakeReceiptId is null)
                {
                    await CompleteManualCaseCustodyAsync(
                        workId,
                        leaseToken,
                        root,
                        cancellationToken);
                    return;
                }

                var version = await caseCustody.RetainAcceptedIntakeSourceAsync(
                    root,
                    new(
                        casePayload.IntakeReceiptId.Value,
                        casePayload.SourceFileName!,
                        casePayload.MediaType!,
                        casePayload.SourceHash!,
                        casePayload.SourceObjectKey!,
                        casePayload.SourceLength!.Value),
                    $"{casePayload.OperationKey}:source",
                    leaseGuard,
                    cancellationToken);
                await leaseGuard.RequireCurrentAsync(cancellationToken);
                var retainedFiles = new List<RetainedCaseFile>
                {
                    new(
                        1,
                        casePayload.SourceFileName!,
                        casePayload.MediaType!,
                        casePayload.SourceLength!.Value,
                        casePayload.SourceHash!,
                        IntakeCaseEvidenceRoles.For(IntakeAssetKind.Source, casePayload.MediaType!),
                        $"{casePayload.OperationKey}:source",
                        version.RemoteId,
                        version.BoxVersionId,
                        casePayload.SourceAssetId)
                };
                retainedFiles.AddRange(await RetainInstructionAttachmentsAsync(
                    root, casePayload, leaseGuard, cancellationToken));
                // An audit's files live in its own case folder, so
                // there is no separate audit folder to create for one. A later
                // Audit reference on a non-audit case still gets its folder.
                var auditFolderRemoteId = string.IsNullOrWhiteSpace(casePayload.AuditReference)
                        ? null
                        : await caseCustody.CreateAuditReferenceFolderAsync(
                        root,
                        casePayload.AuditReference,
                        RequireCreationOwner(casePayload.AuditFolderCreationToken),
                        $"{casePayload.OperationKey}:audit",
                        leaseGuard,
                        cancellationToken);
                await leaseGuard.RequireCurrentAsync(cancellationToken);
                await CompleteCaseCustodyAsync(
                    workId,
                    leaseToken,
                    root,
                    version,
                    auditFolderRemoteId,
                    retainedFiles,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await workStore.FailProcessingAsync(
                workId,
                leaseToken,
                timeProvider.GetUtcNow(),
                "custody_cancelled",
                "Case evidence storage was interrupted before completion.",
                CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            await workStore.FailProcessingAsync(
                workId,
                leaseToken,
                timeProvider.GetUtcNow(),
                GetFailureCode(exception),
                GetFailureReason(exception),
                CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// The Case's custody root. The Case's recorded folder is proved directly
    /// when there is one; a Case that has none yet is looked up by name.
    /// </summary>
    private Task<CaseCustodyRoot> ExistingCaseRootAsync(
        Guid caseId,
        string caseReference,
        string? recordedRemoteId,
        CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(recordedRemoteId)
            ? caseCustody.GetExistingCaseRootAsync(caseId, caseReference, cancellationToken)
            : caseCustody.GetExistingCaseRootAsync(caseId, caseReference, recordedRemoteId, cancellationToken);

    /// <summary>
    /// Each attached document of the accepted instruction, then each of its
    /// photographs, lands beside the retained source as its own file. The
    /// assets were retained at intake; ordinals follow the source at 002
    /// onward, documents in stable file-name order, and replay verifies rather
    /// than re-uploads. The documents go up to three at a time, then the
    /// photographs do, and the list this returns keeps the ordinal order
    /// whichever upload finishes first. The lease is checked after each batch.
    ///
    /// A standalone Audit's original report was identified at intake, and the
    /// Case was created knowing it (its Original report cells filled at
    /// acceptance). That file is filed as the Audit report: nothing later
    /// recognises it, because a Case that already holds its report does not
    /// await one, so its role is given here with every other attachment's.
    /// Every other attachment is an Instruction unless what it prints gives
    /// it another type (<see cref="IntakeAttachmentTypePolicy"/>), read from
    /// the text intake kept for it when it read the e-mail.
    /// </summary>
    private async Task<IReadOnlyList<RetainedCaseFile>> RetainInstructionAttachmentsAsync(
        CaseCustodyRoot root,
        WorkPayload casePayload,
        CustodyEffectLeaseGuard leaseGuard,
        CancellationToken cancellationToken)
    {
        var receiptId = casePayload.IntakeReceiptId ?? throw new InvalidDataException(
            "Receipt-backed custody has no receipt identity.");
        var retained = new List<RetainedCaseFile>();
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await context.Set<IntakeAssetEntity>()
            .AsNoTracking()
            .Where(asset => asset.IntakeReceiptId == receiptId
                && asset.Kind != "source")
            .ToListAsync(cancellationToken);
        var attachments = candidates
            .Where(asset => asset.Kind == "attachment" && !InstructionEvidenceImages.IsImage(asset.MediaType))
            .OrderBy(asset => asset.FileName)
            .ThenBy(asset => asset.Id)
            .ToList();
        var originalReportAssetId = await context.Cases
            .AsNoTracking()
            .Where(item => item.Id == casePayload.CaseId && item.StandaloneAuditEvidenceId != null)
            .Join(
                context.Set<StandaloneAuditEvidenceEntity>().AsNoTracking(),
                item => item.StandaloneAuditEvidenceId,
                evidence => evidence.Id,
                (item, evidence) => (Guid?)evidence.OriginalReportAssetId)
            .SingleOrDefaultAsync(cancellationToken);
        var attachmentTexts = await context.IntakeSearchDocuments
            .AsNoTracking()
            .Where(document => document.IntakeReceiptId == receiptId && document.AttachmentOrdinal != null)
            .Select(document => new { document.SourceLabel, document.Text })
            .ToListAsync(cancellationToken);
        var filingTypes = attachmentTexts
            .GroupBy(document => document.SourceLabel, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => IntakeAttachmentTypePolicy.FilingType(group.First().Text),
                StringComparer.Ordinal);
        retained.AddRange(await RetainTogetherAsync(
            attachments,
            leaseGuard,
            async (attachment, index, token) =>
            {
                var version = await caseCustody.RetainAcceptedIntakeAttachmentAsync(
                    root,
                    new(
                        receiptId,
                        attachment.FileName,
                        attachment.MediaType,
                        attachment.ContentHash,
                        attachment.StorageKey,
                        attachment.ContentLength),
                    index + 2,
                    $"{casePayload.OperationKey}:attachment:{attachment.Id:N}",
                    leaseGuard,
                    token);
                return new RetainedCaseFile(
                    index + 2,
                    attachment.FileName,
                    attachment.MediaType,
                    attachment.ContentLength,
                    attachment.ContentHash,
                    // The standalone Audit's original report is the Audit report.
                    attachment.Id == originalReportAssetId
                        ? DocumentSemanticRole.AuditReport
                        : filingTypes.GetValueOrDefault(attachment.SourceLabel) ?? DocumentSemanticRole.Instruction,
                    $"{casePayload.OperationKey}:attachment:{attachment.Id:N}",
                    version.RemoteId,
                    version.BoxVersionId,
                    attachment.Id);
            },
            cancellationToken));

        // The photographs, attached, inline or embedded in the instruction's
        // documents, land as their own files after the documents, resolved
        // through the one evidence-image selection, so one photograph carried
        // twice is filed once.
        var photographs = InstructionEvidenceImages
            .Select(candidates.Select(EfIntakeReceiptStore.MapAsset))
            .ToArray();
        retained.AddRange(await RetainTogetherAsync(
            photographs,
            leaseGuard,
            async (photograph, index, token) =>
            {
                var operationKey = $"{casePayload.OperationKey}:{PhotographOperation(photograph.Kind)}:{photograph.Id:N}";
                var version = await caseCustody.RetainAcceptedIntakeAttachmentAsync(
                    root,
                    new(
                        receiptId,
                        photograph.FileName,
                        photograph.MediaType,
                        photograph.ContentHash,
                        photograph.StorageKey,
                        photograph.ContentLength),
                    attachments.Count + index + 2,
                    operationKey,
                    leaseGuard,
                    token);
                return new RetainedCaseFile(
                    attachments.Count + index + 2,
                    photograph.FileName,
                    photograph.MediaType,
                    photograph.ContentLength,
                    photograph.ContentHash,
                    DocumentSemanticRole.Image,
                    operationKey,
                    version.RemoteId,
                    version.BoxVersionId,
                    photograph.Id);
            },
            cancellationToken));

        return retained;
    }

    /// <summary>
    /// The operation-key segment a filed photograph carries: ':attachment:'
    /// for a file that arrived attached, ':embedded:' for one found inside a
    /// document, ':inline:' for one in the message body.
    /// </summary>
    private static string PhotographOperation(IntakeAssetKind kind) => kind switch
    {
        IntakeAssetKind.Attachment => "attachment",
        IntakeAssetKind.InlineImage => "inline",
        _ => "embedded"
    };

    /// <summary>
    /// Records the files intake put in the case folder as case documents, so
    /// the case can list and open them.
    ///
    /// The files are already in Box, uploaded by the custody route above or
    /// moved in by a Vehicle images fold, so this writes records only — it
    /// never sends the content a second time. A read resolves the file by the
    /// file and version identity recorded here.
    ///
    /// Idempotent by operation key: custody work can be retried, and a
    /// replay must not produce a second copy of a document that is already
    /// recorded.
    /// </summary>
    private static async Task RecordRetainedCaseFilesAsync(
        PegasusDbContext context,
        Guid caseId,
        string caseRootRemoteId,
        IReadOnlyList<RetainedCaseFile> retainedFiles,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        ICollection<FiledRetainedContent>? recorded = null)
    {
        if (retainedFiles.Count == 0)
        {
            return;
        }

        var operationKeys = retainedFiles.Select(file => file.OperationKey).ToArray();
        var alreadyRecorded = await context.Set<DocumentOccurrenceEntity>()
            .Where(occurrence => occurrence.CaseId == caseId
                && operationKeys.Contains(occurrence.OperationKey))
            .Select(occurrence => occurrence.OperationKey)
            .ToListAsync(cancellationToken);
        var recordedKeys = alreadyRecorded.ToHashSet(StringComparer.Ordinal);
        var added = false;

        // The intake assets, preparations, tags and photo link arrivals of the
        // files still to be recorded are read once for the completion, not
        // once for each file.
        var pendingAssetIds = retainedFiles
            .Where(file => file.IntakeAssetId is not null && !recordedKeys.Contains(file.OperationKey))
            .Select(file => file.IntakeAssetId!.Value)
            .Distinct()
            .ToArray();
        var assetsById = pendingAssetIds.Length == 0
            ? []
            : await context.Set<IntakeAssetEntity>()
                .Where(value => pendingAssetIds.Contains(value.Id))
                .ToDictionaryAsync(value => value.Id, cancellationToken);
        var (preparationsByAsset, tagsByAsset, arrivalsByAsset) =
            await EfPreCaseImagePreparationStore.LoadForAssetsAsync(
                context, pendingAssetIds, cancellationToken);

        foreach (var file in retainedFiles)
        {
            if (!recordedKeys.Add(file.OperationKey))
            {
                continue;
            }

            var document = new CaseDocumentEntity
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                Ordinal = file.Ordinal,
                SourceOccurrenceIdentity = file.OperationKey
            };
            var version = new DocumentVersionEntity
            {
                Id = Guid.NewGuid(),
                DocumentId = document.Id,
                Version = 1,
                FileName = file.FileName,
                MediaType = file.MediaType,
                ContentLength = file.ContentLength,
                // A document's hash is recorded in small letters, as every
                // other writer records it; intake keeps its own in capitals.
                Sha256 = file.ContentHash.ToLowerInvariant(),
                BoxFileId = file.BoxFileId,
                BoxVersionId = file.BoxVersionId,
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = now,
                CreatedBy = "system:custody",
                IsCurrent = true
            };
            context.Add(document);
            context.Add(version);
            added = true;
            if (file.IntakeAssetId is { } intakeAssetId)
            {
                var asset = assetsById.GetValueOrDefault(intakeAssetId)
                    ?? throw new InvalidOperationException("The intake asset is unavailable.");
                // The Case folder holds the confirmed copy: readers expect it.
                asset.ConfirmCustody(file.BoxFileId, file.BoxVersionId, caseRootRemoteId);
                // The version is new, and the copy intake retained is the file
                // that was just filed: its read-cache copy follows the commit.
                recorded?.Add(new(
                    DocumentContentCacheKey.ForVersion(version.Id),
                    asset.StorageKey,
                    version.Sha256,
                    version.ContentLength));
            }
            var occurrence = new DocumentOccurrenceEntity
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                DocumentId = document.Id,
                VersionId = version.Id,
                Ordinal = file.Ordinal,
                SemanticRole = file.SemanticRole,
                Source = DocumentSource.Intake,
                SourceOccurrenceIdentity = file.OperationKey,
                RecordedAtUtc = now,
                OperationKey = file.OperationKey
            };
            context.Add(occurrence);
            if (file.IntakeAssetId is { } preparedAssetId)
            {
                // Crop, rotation and tags made on the image before it had a Case
                // travel with it onto the Case document, and a photo link's
                // image arrives in its basket.
                EfPreCaseImagePreparationStore.ApplyToOccurrence(
                    context,
                    occurrence,
                    preparationsByAsset.GetValueOrDefault(preparedAssetId),
                    [.. tagsByAsset[preparedAssetId]],
                    arrivalsByAsset.GetValueOrDefault(preparedAssetId));
            }
        }
        if (added)
        {
            await EfCaseReportGenerationStore.MarkStaleAsync(
                context, caseId, Pegasus.Core.Reports.CaseReportStaleReasons.SourceDocumentsChanged,
                now, cancellationToken);
        }
    }

    /// <summary>
    /// Moves a document another filing recorded on one of initial custody's
    /// numbers to the Case's next free number (#1964).
    /// Initial custody numbers the instruction's files from 2 and puts those
    /// numbers in their Box names before it records them. A filing made in
    /// between, such as the automatic Glass's valuation report, takes the
    /// next number, which is 2. It cannot have reached Box, because the
    /// Case has no folder until this completion, so its number is in no Box
    /// name and it can move. A document with a Box file keeps its number,
    /// and the insert then fails on the duplicate as before.
    /// </summary>
    private static async Task MoveUnfiledDocumentsOffRetainedNumbersAsync(
        PegasusDbContext context,
        Guid caseId,
        IReadOnlyList<RetainedCaseFile> retainedFiles,
        CancellationToken cancellationToken)
    {
        if (retainedFiles.Count == 0)
        {
            return;
        }

        var claimed = retainedFiles.Select(file => file.Ordinal).Distinct().ToArray();
        var unfiled = await context.Set<CaseDocumentEntity>()
            .Where(document => document.CaseId == caseId
                && claimed.Contains(document.Ordinal)
                && !context.Set<DocumentVersionEntity>().Any(
                    version => version.DocumentId == document.Id && version.BoxFileId != null))
            .OrderBy(document => document.Ordinal)
            .Select(document => document.Id)
            .ToListAsync(cancellationToken);
        if (unfiled.Count == 0)
        {
            return;
        }

        var next = Math.Max(
            claimed.Max() + 1,
            await EfDocumentCustodyStore.NextDocumentOrdinalAsync(context, caseId, cancellationToken));
        foreach (var documentId in unfiled)
        {
            var ordinal = next++;
            await context.Set<CaseDocumentEntity>()
                .Where(document => document.Id == documentId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(document => document.Ordinal, ordinal),
                    cancellationToken);
            await context.Set<DocumentOccurrenceEntity>()
                .Where(occurrence => occurrence.DocumentId == documentId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(occurrence => occurrence.Ordinal, ordinal),
                    cancellationToken);
        }
    }

    /// <summary>
    /// A file a completion has just filed: the identity it is read by (a new
    /// Case document version, or a Vehicle images asset), and the copy intake
    /// retained of the file, which is what the Box upload was read from. The
    /// custody adapter held the bytes before the completion committed, and
    /// what it filed is readable only once it has, so the read-cache copy is
    /// written after the commit from the retained copy. Box is not read.
    /// </summary>
    internal sealed record FiledRetainedContent(
        DocumentContentCacheKey Key,
        string StorageKey,
        string Sha256,
        long ContentLength);

    /// <summary>
    /// Writes the read-cache copy of each file a committed completion filed,
    /// up to <see cref="MaximumConcurrentUploads"/> at a time, each with its
    /// own database context. It is best effort: the publisher never
    /// throws, so a failure here can never fail the work item. Each publish
    /// gives up after five seconds, and once one has failed the publisher skips
    /// the rest of this work item's, so a store that is down holds the work
    /// item for one wait and not one for each wave. The first view of a file
    /// that was not published then misses and publishes as it always did.
    /// </summary>
    private async Task PublishFiledAsync(
        List<FiledRetainedContent> filed,
        CancellationToken cancellationToken)
    {
        if (cachePublisher is null || filed.Count == 0)
        {
            return;
        }
        try
        {
            await Parallel.ForEachAsync(
                filed,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaximumConcurrentUploads,
                    CancellationToken = cancellationToken
                },
                (item, token) => new ValueTask(cachePublisher.PublishRetainedIntakeCopyAsync(
                    item.Key,
                    item.StorageKey,
                    item.Sha256,
                    item.ContentLength,
                    token)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host is stopping; the work is complete and the first read publishes.
        }
    }

    /// <summary>
    /// One file this case's intake put in the case folder, and the record it
    /// needs so the case can show it. The ordinal is the Case document's
    /// number: the one the upload used, or the next free one for a file a
    /// fold moved in.
    /// </summary>
    private sealed record RetainedCaseFile(
        int Ordinal,
        string FileName,
        string MediaType,
        long ContentLength,
        string ContentHash,
        DocumentSemanticRole SemanticRole,
        string OperationKey,
        string BoxFileId,
        string? BoxVersionId,
        Guid? IntakeAssetId);

    private static async Task<WorkPayload> LoadPayloadAsync(
        PegasusDbContext context,
        string workKind,
        Guid caseId,
        string operationKey,
        string? caseRootCreationToken,
        string? auditFolderCreationToken,
        CancellationToken cancellationToken)
    {
        var caseEntity = await context.Cases
            .AsNoTracking()
            .SingleAsync(value => value.Id == caseId, cancellationToken);
        if (caseEntity.OriginIntakeReceiptId is null)
        {
            return new(
                workKind,
                caseEntity.Id,
                caseEntity.Type,
                caseEntity.Reference,
                caseEntity.AuditReference,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                operationKey,
                caseRootCreationToken,
                auditFolderCreationToken,
                caseEntity.CustodyRootRemoteId);
        }
        var receipt = await context.IntakeReceipts
            .AsNoTracking()
            .SingleAsync(value => value.Id == caseEntity.OriginIntakeReceiptId.Value, cancellationToken);

        var source = await context.IntakeAssets
            .AsNoTracking()
            .Where(value => value.IntakeReceiptId == receipt.Id
                && value.Kind == "source"
                && value.Disposition == "source")
            .Select(value => new SourcePayload(
                value.Id,
                value.FileName,
                value.MediaType,
                value.ContentLength,
                value.ContentHash,
                value.StorageKey))
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidDataException(
                "The processed intake receipt has no retained source lineage.");
        EnsureSourceMatchesReceipt(receipt, source);

        var stagedSource = await context.IntakeWorkItems
            .AsNoTracking()
            .Where(value => value.ProcessedReceiptId == receipt.Id)
            .Select(value => new StagedSourcePayload(
                value.StagedReceipt.SourceFileName,
                value.StagedReceipt.MediaType,
                value.StagedReceipt.SourceLength,
                value.StagedReceipt.SourceHash,
                value.StagedReceipt.SourceChannel,
                value.StagedReceipt.ExternalReceiptToken))
            .SingleOrDefaultAsync(cancellationToken);
        if (stagedSource is not null)
        {
            EnsureStagedSourceMatchesReceipt(receipt, stagedSource);
        }
        return new(
            workKind,
            caseEntity.Id,
            caseEntity.Type,
            caseEntity.Reference,
            caseEntity.AuditReference,
            receipt.Id,
            receipt.SourceFileName,
            receipt.MediaType,
            receipt.SourceHash,
            source.StorageKey,
            source.ContentLength,
            source.IntakeAssetId,
            operationKey,
            caseRootCreationToken,
            auditFolderCreationToken,
            caseEntity.CustodyRootRemoteId);
    }

    private static void EnsureSourceMatchesReceipt(
        IntakeReceiptEntity receipt,
        SourcePayload source)
    {
        if (source.ContentLength != receipt.SourceLength
            || !string.Equals(source.SourceHash, receipt.SourceHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(source.SourceFileName, receipt.SourceFileName, StringComparison.Ordinal)
            || !string.Equals(source.MediaType, receipt.MediaType, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(source.StorageKey))
        {
            throw new InvalidDataException(
                "The retained intake source lineage does not match the processed receipt.");
        }
    }

    private static void EnsureStagedSourceMatchesReceipt(
        IntakeReceiptEntity receipt,
        StagedSourcePayload source)
    {
        if (source.ContentLength != receipt.SourceLength
            || !string.Equals(source.SourceHash, receipt.SourceHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(source.SourceFileName, receipt.SourceFileName, StringComparison.Ordinal)
            || !string.Equals(source.MediaType, receipt.MediaType, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(source.SourceChannel, receipt.SourceChannel, StringComparison.Ordinal)
            || !string.Equals(
                source.ExternalReceiptToken,
                receipt.ExternalReceiptToken,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The staged intake lineage does not match the processed receipt.");
        }
    }

    private async Task CompleteCaseCustodyAsync(
        Guid workId,
        string leaseToken,
        CaseCustodyRoot root,
        CustodyDocumentVersion version,
        string? auditFolderRemoteId,
        IReadOnlyList<RetainedCaseFile> retainedFiles,
        CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var work = await TakeCompletableWorkAsync(context, workId, leaseToken, now, cancellationToken);
        if (work is null)
        {
            return;
        }

        // A Triage Case has no workflow: its Triage is the authority, and
        // custody completing neither moves its state nor its version.
        var authority = await CaseMutationGuard.LoadAsync(
            context,
            work.CaseId ?? throw new InvalidDataException("The case custody work item has no owning case."),
            cancellationToken)
            ?? throw new InvalidOperationException("The custody work item's Case is unavailable.");
        authority.RequireMutable();
        var caseEntity = authority.Case;

        var beforeVersion = authority.Version;
        caseEntity.CustodyRootRemoteId = root.RemoteId;
        caseEntity.CustodySourceRemoteId = version.RemoteId;
        caseEntity.CustodySourceContentHash = version.ContentHash;
        caseEntity.CustodySourceETag = version.ETag;
        caseEntity.CustodyConfirmedAtUtc = now;
        caseEntity.CustodyState = "confirmed";
        if (auditFolderRemoteId is not null)
        {
            caseEntity.AuditCustodyRemoteId = auditFolderRemoteId;
            caseEntity.AuditCustodyConfirmedAtUtc = now;
        }
        // Use the same factual completeness rule as intake acceptance, the
        // vehicle gate included.
        var completeness = new CaseCompleteness(
            caseEntity.InstructionComplete,
            caseEntity.ImagesComplete);
        // A Principal with requirements of its own is judged as every other
        // reader judges it. Any other keeps this path's own raw rule
        // unchanged, which the readiness rule in cases.md does not describe:
        // the two are left as they are for the operator.
        var reviewGate = await CaseReviewGate.ReadAsync(context, caseEntity.PrincipalId, cancellationToken);
        if (authority.Workflow is { } workflow
            && workflow.State == CaseLifecycleState.NotReady.ToString()
            && (reviewGate.Principal is null
                ? completeness.IsReadyForReview(
                    await CaseInstructionCompleteness.StoredVehicleGateAsync(
                        context, caseEntity.Id, workflow.State, cancellationToken))
                : workflow.AssignedEngineerId is null
                    && await CustomisedReadyAsync(context, caseEntity.Id, workflow.State, reviewGate, cancellationToken)))
        {
            workflow.State = CaseLifecycleState.Review.ToString();
        }
        var recorded = new List<FiledRetainedContent>(retainedFiles.Count);
        await MoveUnfiledDocumentsOffRetainedNumbersAsync(
            context, caseEntity.Id, retainedFiles, cancellationToken);
        await RecordRetainedCaseFilesAsync(
            context, caseEntity.Id, root.RemoteId, retainedFiles, now, cancellationToken, recorded);
        authority.CompleteSystemMutation();
        CompleteWork(work, now, version.RemoteId);
        context.Set<CaseHistoryEntity>().Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = caseEntity.Id,
            EventType = "custody_confirmed",
            Actor = "system",
            Reason = "Accepted source custody confirmed.",
            OccurredAtUtc = now,
            OperationKey = $"{work.OperationKey}:confirmed",
            BeforeVersion = beforeVersion,
            AfterVersion = authority.Version
        });
        var woken = await WakeFoldsIntoCaseAsync(context, caseEntity.Id, now, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await PublishWokenFoldsAsync(woken, cancellationToken);
        await PublishFiledAsync(recorded, cancellationToken);
    }

    private async Task CompleteManualCaseCustodyAsync(
        Guid workId,
        string leaseToken,
        CaseCustodyRoot root,
        CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var work = await TakeCompletableWorkAsync(context, workId, leaseToken, now, cancellationToken);
        if (work is null)
        {
            return;
        }

        var authority = await CaseMutationGuard.LoadAsync(
            context,
            work.CaseId ?? throw new InvalidDataException("The case custody work item has no owning case."),
            cancellationToken)
            ?? throw new InvalidOperationException("The custody work item's Case is unavailable.");
        var caseEntity = authority.Case;
        if (caseEntity.OriginIntakeReceiptId is not null)
        {
            throw new InvalidDataException("Manual custody completion requires a receiptless Case.");
        }
        authority.RequireMutable();

        var beforeVersion = authority.Version;
        caseEntity.CustodyRootRemoteId = root.RemoteId;
        caseEntity.CustodyConfirmedAtUtc = now;
        caseEntity.CustodyState = "confirmed";
        authority.CompleteSystemMutation();
        CompleteWork(work, now, root.RemoteId);
        context.CaseHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = caseEntity.Id,
            EventType = "manual_case_folder_created",
            Actor = "system",
            Reason = "Case folder created for a directly entered case.",
            OccurredAtUtc = now,
            OperationKey = $"{work.OperationKey}:confirmed",
            BeforeVersion = beforeVersion,
            AfterVersion = authority.Version
        });
        var woken = await WakeFoldsIntoCaseAsync(context, caseEntity.Id, now, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await PublishWokenFoldsAsync(woken, cancellationToken);
    }

    private async Task CompleteAuditCustodyAsync(
        Guid workId,
        string leaseToken,
        CaseCustodyRoot root,
        string auditFolderRemoteId,
        CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var work = await TakeCompletableWorkAsync(
            context,
            workId,
            leaseToken,
            now,
            cancellationToken,
            "The Audit custody work item lease was lost before completion could be persisted.");
        if (work is null)
        {
            return;
        }
        if (!string.Equals(
                work.Kind,
                ExternalWorkKinds.CreateAuditReferenceCustody,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The work item is not a later Audit custody operation.");
        }

        var caseEntity = await context.Cases
            .SingleAsync(value => value.Id == work.CaseId, cancellationToken);
        var workflow = await context.CaseWorkflows
            .SingleAsync(value => value.CaseId == work.CaseId, cancellationToken);
        CaseMutationGuard.RequireMutable(workflow);
        if (string.IsNullOrWhiteSpace(caseEntity.AuditReference))
        {
            throw new InvalidDataException(
                "The later Audit custody operation has no immutable Audit identity.");
        }

        // The folder is not a workflow fact: whoever is editing the Audit keeps
        // their lease and version, as a Case note leaves them.
        caseEntity.CustodyRootRemoteId = root.RemoteId;
        caseEntity.AuditCustodyRemoteId = auditFolderRemoteId;
        caseEntity.AuditCustodyConfirmedAtUtc = now;
        CompleteWork(work, now, auditFolderRemoteId);
        context.CaseHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = caseEntity.Id,
            EventType = "audit_custody_confirmed",
            Actor = "system",
            Reason = "Later Audit reference custody confirmed.",
            OccurredAtUtc = now,
            OperationKey = $"{work.OperationKey}:confirmed",
            BeforeVersion = workflow.Version,
            AfterVersion = workflow.Version
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// The classified failure codes an operator's recovery depends on, and — for
    /// anything unclassified — the exception's own type name appended to the
    /// fallback.
    ///
    /// Two production audits failed custody with
    /// <c>custody_unexpected_failure</c> and nothing anywhere retained what
    /// actually threw, so diagnosis meant reading source and writing
    /// reproductions instead of reading a type. A type name carries no case
    /// content, this column is not operator-facing (the operator reads
    /// <see cref="GetFailureReason"/>, which is unchanged), and an unclassified
    /// failure that cannot say what it was is a defect in its own right.
    /// </summary>
    internal static string GetFailureCode(Exception exception) => exception switch
    {
        FileNotFoundException => "source_unavailable",
        InvalidDataException => "source_integrity_conflict",
        UnauthorizedAccessException => "custody_scope_denied",
        CustodyProcessingLeaseLostException => "custody_lease_lost",
        OperationCanceledException => "custody_cancelled",
        HttpRequestException or IOException => "custody_dependency_failure",
        // Another filing took the Case document number first. The files are
        // already in the Case folder, so image custody retries and takes the
        // next. Initial case custody is never retried automatically;
        // it moves an unfiled document off its numbers instead, and a document
        // already in Box stays a failure that staff or the Automation Actor retry.
        DbUpdateException collision when IsDocumentOrdinalCollision(collision) =>
            "custody_dependency_failure",
        _ => Truncate($"{UnexpectedFailureCode}:{exception.GetType().Name}")
    };

    private const string UnexpectedFailureCode = "custody_unexpected_failure";

    private static bool IsDocumentOrdinalCollision(DbUpdateException exception) =>
        exception.InnerException?.Message.Contains(
            "IX_CaseDocuments_CaseId_Ordinal",
            StringComparison.Ordinal) == true;

    /// <summary>The column holds 100 characters; a long type name must not fail the write it is describing.</summary>
    private static string Truncate(string value) =>
        value.Length <= 100 ? value : value[..100];

    internal static string GetFailureReason(Exception exception) => GetFailureCode(exception) switch
    {
        "source_unavailable" => "The original evidence is unavailable from retained storage.",
        "source_integrity_conflict" => "The retained evidence no longer matches the accepted source.",
        "custody_scope_denied" => "The approved Case storage location could not be verified.",
        "custody_lease_lost" => "Case evidence storage stopped because this processing attempt no longer owns the work.",
        "custody_dependency_failure" =>
            "Case evidence could not be stored because the storage service was unavailable.",
        "custody_cancelled" => "Case evidence storage was interrupted before completion.",
        _ => "Case evidence could not be stored."
    };

    private static string RequireCreationOwner(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException(
                "The custody operation has no predeclared remote creation owner.");
        }
        BoxCaseCustody.ValidateCreationOwnerToken(value);
        return value;
    }

    private static Guid RequireImageIntakeId(ExternalWorkItemEntity work) =>
        work.ImageIntakeId ?? throw new InvalidDataException(
            "The image-case custody work item has no owning Image intake.");

    private static async Task<ImageCreatePayload> LoadImageCreatePayloadAsync(
        PegasusDbContext context,
        Guid imageIntakeId,
        string operationKey,
        string? caseRootCreationToken,
        CancellationToken cancellationToken)
    {
        var intake = await context.ImageIntakes
            .AsNoTracking()
            .SingleAsync(value => value.Id == imageIntakeId, cancellationToken);
        var assets = await LoadImageAssetsAsync(context, intake, cancellationToken);
        return new(
            intake.Id,
            intake.ImageIntakeReference,
            operationKey,
            caseRootCreationToken,
            assets);
    }

    private static async Task<ImageMergePayload> LoadImageMergePayloadAsync(
        PegasusDbContext context,
        Guid imageIntakeId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        // The record and the Case it merged into, in one read.
        var intake = await (
                from image in context.ImageIntakes.AsNoTracking()
                where image.Id == imageIntakeId
                join formal in context.Cases.AsNoTracking()
                    on image.MergedIntoCaseId equals (Guid?)formal.Id into merged
                from formal in merged.DefaultIfEmpty()
                select new
                {
                    image.ImageIntakeReference,
                    image.CustodyState,
                    image.CustodyRootRemoteId,
                    image.MergedIntoCaseId,
                    CaseReference = formal == null ? null : formal.Reference,
                    CaseCustodyState = formal == null ? null : formal.CustodyState,
                    CaseCustodyRootRemoteId = formal == null ? null : formal.CustodyRootRemoteId
                })
            .SingleAsync(cancellationToken);
        var mergedIntoCaseId = intake.MergedIntoCaseId
            ?? throw new InvalidDataException(
                "The image-case fold has no merged formal Case recorded.");
        // The case root folder is named for the reference the create path
        // used: the Case/PO of every Case, a standalone Audit's included.
        var caseReference = intake.CaseReference
            ?? throw new InvalidOperationException("The custody work item's Case is unavailable.");
        // A fold waiting for a folder waits at least until the create storing
        // that folder can next finish or retry: its lease while it runs, or
        // its due time when a Box failure put it off. The read runs only on
        // such a wait (IX_ExternalWorkItems_ImageIntakeId for the record's
        // folder, IX_ExternalWorkItems_CaseId for the Case's).
        var folderCreate = !FoldWaitsForAFolder(
                intake.CustodyState,
                intake.CustodyRootRemoteId,
                intake.CaseCustodyState,
                intake.CaseCustodyRootRemoteId)
            ? null
            : intake.CustodyRootRemoteId is null
                ? context.ExternalWorkItems.Where(value => value.ImageIntakeId == imageIntakeId
                    && value.Kind == ExternalWorkKinds.CreateImageCaseCustody)
                : context.ExternalWorkItems.Where(value => value.CaseId == mergedIntoCaseId
                    && value.Kind == ExternalWorkKinds.CreateCaseCustody);
        var folderCreateNotBeforeUtc = folderCreate is null
            ? null
            : await folderCreate
                .AsNoTracking()
                .Select(value => (DateTimeOffset?)(value.LeaseExpiresAtUtc ?? value.DueAtUtc))
                .MaxAsync(cancellationToken);
        return new(
            imageIntakeId,
            intake.ImageIntakeReference,
            intake.CustodyState,
            intake.CustodyRootRemoteId,
            folderCreateNotBeforeUtc,
            mergedIntoCaseId,
            caseReference,
            intake.CaseCustodyState,
            intake.CaseCustodyRootRemoteId,
            operationKey);
    }

    /// <summary>
    /// Resolves the retained source documents and selected photographs this
    /// registration covers: the origin receipt plus, for a group registration,
    /// every registered member. A PDF/email source and ordinary attachments
    /// stay with the selected photographs; embedded banners and signatures
    /// never reach the image-case folder because the shared Core selection
    /// excludes them before this projection.
    /// </summary>
    private static async Task<IReadOnlyList<ImageAssetPayload>> LoadImageAssetsAsync(
        PegasusDbContext context,
        ImageIntakeEntity intake,
        CancellationToken cancellationToken)
    {
        var receiptIds = await EfImageIntakeStore.ResolveOrderedImageReceiptIdsAsync(
            context,
            intake.OriginReceiptId,
            intake.SubmissionGroupId,
            cancellationToken);
        var receipts = await context.IntakeReceipts
            .AsNoTracking()
            .Where(receipt => receiptIds.Contains(receipt.Id))
            .ToDictionaryAsync(receipt => receipt.Id, cancellationToken);
        var assetsByReceipt = (await context.IntakeAssets
            .AsNoTracking()
            .Where(asset => receiptIds.Contains(asset.IntakeReceiptId))
            .ToArrayAsync(cancellationToken))
            .GroupBy(asset => asset.IntakeReceiptId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<IntakeAssetRecord>)group
                    .Select(EfIntakeReceiptStore.MapAsset).ToArray());

        var registeredDecision = EfIntakeReceiptStore.ToCode(IntakeDecision.ImageIntakeRegistered);
        var assets = new List<ImageAssetPayload>();
        foreach (var receiptId in receiptIds)
        {
            if (!receipts.TryGetValue(receiptId, out var receipt))
            {
                throw new InvalidDataException(
                    "A registered group member receipt no longer exists.");
            }
            if (!string.Equals(receipt.Decision, registeredDecision, StringComparison.Ordinal))
            {
                // A mixed-batch member (or a receipt a later staff decision
                // re-routed) is not part of this registration's image set.
                continue;
            }
            if (!assetsByReceipt.TryGetValue(receiptId, out var retainedAssets))
            {
                throw new InvalidDataException(
                    "A registered image receipt has no retained source lineage.");
            }

            var source = retainedAssets.SingleOrDefault(asset => asset.Kind == IntakeAssetKind.Source
                && asset.Disposition == IntakeAssetDisposition.Source)
                ?? throw new InvalidDataException(
                    "A registered image receipt has no retained source lineage.");
            if (!string.Equals(source.ContentHash, receipt.SourceHash, StringComparison.OrdinalIgnoreCase)
                || source.ContentLength != receipt.SourceLength)
            {
                throw new InvalidDataException(
                    "The registered image receipt source does not match its retained source asset.");
            }

            var selectedAssetIds = InstructionEvidenceImages
                .Select(retainedAssets)
                .Select(asset => asset.Id)
                .ToHashSet();
            var files = retainedAssets
                .Where(asset => asset.Kind == IntakeAssetKind.Source
                    || asset.Kind == IntakeAssetKind.Attachment
                        && asset.Disposition == IntakeAssetDisposition.Attachment
                        && !InstructionEvidenceImages.IsImage(asset.MediaType)
                    || selectedAssetIds.Contains(asset.Id))
                .OrderBy(asset => asset.Kind == IntakeAssetKind.Source ? 0
                    : asset.Kind == IntakeAssetKind.Attachment ? 1 : 2)
                .ThenBy(asset => asset.FileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(asset => asset.Id)
                .ToArray();
            foreach (var file in files)
            {
                assets.Add(new(
                    receipt.Id,
                    file.Id,
                    file.FileName,
                    file.MediaType,
                    file.ContentHash,
                    file.StorageKey,
                    file.ContentLength));
            }
        }
        if (assets.Count == 0)
        {
            throw new InvalidDataException(
                "The Image intake has no registered image material to store.");
        }
        return assets;
    }

    private async Task ProcessImageCreateAsync(
        Guid workId,
        string leaseToken,
        ImageCreatePayload payload,
        CustodyEffectLeaseGuard leaseGuard,
        CancellationToken cancellationToken)
    {
        var root = await caseCustody.CreateCaseRootAsync(
            payload.ImageIntakeId,
            payload.ImageReference,
            RequireCreationOwner(payload.CaseRootCreationToken),
            $"{payload.OperationKey}:root",
            leaseGuard,
            cancellationToken);
        await leaseGuard.RequireCurrentAsync(cancellationToken);
        var retained = await RetainTogetherAsync(
            payload.Assets,
            leaseGuard,
            async (asset, index, token) =>
            {
                var version = await caseCustody.RetainImageCaseAssetAsync(
                    root,
                    new(
                        asset.IntakeReceiptId,
                        asset.FileName,
                        asset.MediaType,
                        asset.ContentHash,
                        asset.StorageKey,
                        asset.ContentLength,
                        IntakeAssetId: asset.AssetId),
                    index + 1,
                    $"{payload.OperationKey}:asset:{asset.AssetId:N}",
                    leaseGuard,
                    token);
                return (AssetId: asset.AssetId, Version: version);
            },
            cancellationToken);
        await CompleteImageCreateAsync(workId, leaseToken, root, retained, cancellationToken);
    }

    /// <summary>
    /// How many files of one work item go to Box at the same time. A filing is
    /// nearly all Box time, so two or three at once cut it roughly in step.
    /// The number stays small because Box limits each application by request
    /// and a Worker instance runs several work items at once.
    /// </summary>
    private const int MaximumConcurrentUploads = 3;

    /// <summary>
    /// Runs <paramref name="retain"/> for every item, up to
    /// <see cref="MaximumConcurrentUploads"/> at a time, and returns the results
    /// in the items' own order. Each result goes into the slot of its item, so
    /// the order never depends on which upload finishes first.
    ///
    /// The first failure stops the batch: uploads not yet started never start,
    /// running ones are cancelled, and that first failure, not a sibling's
    /// cancellation, is what surfaces. Each upload has already sent a 429 or
    /// 5xx answer again before it fails, so a failure here is Box
    /// failing every attempt, and it is the work item's failure. An image-case
    /// custody item then re-arms itself with backoff. A Case's custody item
    /// stays failed until the Automation Actor retries it.
    ///
    /// The lease is checked once after the batch, and the caller checked it
    /// before. The adapter checks it once more before each upload, as it always
    /// has; this adds none, because each check is a SQL read.
    /// </summary>
    private static async Task<TResult[]> RetainTogetherAsync<TItem, TResult>(
        IReadOnlyList<TItem> items,
        CustodyEffectLeaseGuard leaseGuard,
        Func<TItem, int, CancellationToken, Task<TResult>> retain,
        CancellationToken cancellationToken)
    {
        var results = new TResult[items.Count];
        ExceptionDispatchInfo? first = null;
        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, items.Count),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaximumConcurrentUploads,
                    CancellationToken = cancellationToken
                },
                async (index, token) =>
                {
                    try
                    {
                        results[index] = await retain(items[index], index, token);
                    }
                    catch (Exception exception)
                    {
                        Interlocked.CompareExchange(
                            ref first,
                            ExceptionDispatchInfo.Capture(exception),
                            null);
                        throw;
                    }
                });
        }
        catch when (first is not null)
        {
            first.Throw();
        }
        if (items.Count > 0)
        {
            await leaseGuard.RequireCurrentAsync(cancellationToken);
        }
        return results;
    }

    private async Task ProcessImageMergeAsync(
        Guid workId,
        string leaseToken,
        ImageMergePayload payload,
        CustodyEffectLeaseGuard leaseGuard,
        CancellationToken cancellationToken)
    {
        if (string.Equals(payload.ImageCustodyState, ImageCustodyStates.Merged, StringComparison.Ordinal))
        {
            await CompleteImageMergeAsync(
                workId, leaseToken, payload.CaseId, payload.ImageReference, folded: true, cancellationToken);
            return;
        }
        if (FoldWaitsForAFolder(
                payload.ImageCustodyState,
                payload.ImageCustodyRootRemoteId,
                payload.CaseCustodyState,
                payload.CaseCustodyRootRemoteId))
        {
            // A folder the fold moves from or into is still being stored:
            // the fold waits for it without spending an attempt.
            await DeferForFolderAsync(workId, leaseToken, payload.FolderCreateNotBeforeUtc, cancellationToken);
            return;
        }
        if (payload.ImageCustodyRootRemoteId is null)
        {
            if (payload.ImageCustodyState is null)
            {
                // Registered before image-case custody existed: there is no
                // external folder to fold, and nothing may be invented now.
                await CompleteImageMergeAsync(
                    workId, leaseToken, payload.CaseId, payload.ImageReference, folded: false, cancellationToken);
                return;
            }
            // The create-side work terminally failed and awaits a reasoned
            // retry; the fold retries after it lands.
            throw new IOException(
                "The image evidence folder has not been stored yet; the fold retries after it is.");
        }
        if (string.IsNullOrWhiteSpace(payload.CaseCustodyRootRemoteId))
        {
            throw new IOException(
                "The formal case evidence folder has not been stored yet; the fold retries after it is.");
        }

        await leaseGuard.RequireCurrentAsync(cancellationToken);
        // The record's folder is known by the identity recorded when it was
        // stored. A fold that moved the files and stopped before recording
        // them has already removed it, and custody replays that as a fold
        // already done.
        var imageRoot = new CaseCustodyRoot(
            payload.ImageIntakeId,
            payload.ImageCustodyRootRemoteId,
            payload.ImageReference);
        var caseRoot = await ExistingCaseRootAsync(
            payload.CaseId,
            payload.CaseRootReference,
            payload.CaseCustodyRootRemoteId,
            cancellationToken);
        await caseCustody.MergeImageCaseContentsAsync(
            imageRoot,
            caseRoot,
            $"{payload.OperationKey}:fold",
            leaseGuard,
            cancellationToken);
        await leaseGuard.RequireCurrentAsync(cancellationToken);
        await CompleteImageMergeAsync(
            workId, leaseToken, payload.CaseId, payload.ImageReference, folded: true, cancellationToken);
    }

    /// <summary>
    /// Whether a fold has a folder to wait for: the record's, still being
    /// stored, or, once the record's is stored, the Case's. A folder whose
    /// create failed is not waited for; the fold keeps its failure path.
    /// The merge transition reads the same answer to create the fold
    /// already waiting.
    /// </summary>
    internal static bool FoldWaitsForAFolder(
        string? imageCustodyState,
        string? imageCustodyRootRemoteId,
        string? caseCustodyState,
        string? caseCustodyRootRemoteId) =>
        imageCustodyRootRemoteId is null
            ? string.Equals(imageCustodyState, ImageCustodyStates.Pending, StringComparison.Ordinal)
            : string.IsNullOrWhiteSpace(caseCustodyRootRemoteId)
                && string.Equals(caseCustodyState, "pending", StringComparison.Ordinal);

    /// <summary>
    /// Returns the fold to pending until the folder it waits for lands: due
    /// <see cref="ImageCustodyRetryPolicy.FolderWait"/> ahead, or at
    /// <paramref name="notBeforeUtc"/> when that is later: the end of the
    /// running create's lease, or the create's own next attempt. The custody
    /// that stores the folder makes the fold due as it lands. The call
    /// returns normally: a thrown wait would come back with each queue
    /// redelivery and use up the message's dequeues.
    /// </summary>
    private Task DeferForFolderAsync(
        Guid workId,
        string leaseToken,
        DateTimeOffset? notBeforeUtc,
        CancellationToken cancellationToken)
    {
        var dueAtUtc = timeProvider.GetUtcNow().Add(ImageCustodyRetryPolicy.FolderWait);
        return workStore.DeferProcessingAsync(
            workId,
            leaseToken,
            notBeforeUtc is { } notBefore && notBefore > dueAtUtc ? notBefore : dueAtUtc,
            cancellationToken);
    }

    private async Task CompleteImageCreateAsync(
        Guid workId,
        string leaseToken,
        CaseCustodyRoot root,
        (Guid AssetId, CustodyDocumentVersion Version)[] retained,
        CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var work = await TakeCompletableWorkAsync(context, workId, leaseToken, now, cancellationToken);
        if (work is null)
        {
            return;
        }

        var imageIntakeId = RequireImageIntakeId(work);
        var intake = await context.ImageIntakes
            .SingleAsync(value => value.Id == imageIntakeId, cancellationToken);
        intake.CustodyRootRemoteId = root.RemoteId;
        intake.CustodyConfirmedAtUtc ??= now;
        if (!string.Equals(intake.CustodyState, ImageCustodyStates.Merged, StringComparison.Ordinal))
        {
            intake.CustodyState = ImageCustodyStates.Confirmed;
        }
        // The Vehicle images folder holds each registered file: its assets are
        // read from there rather than from a holding copy (operator, 23 September 2026).
        var assetIds = retained.Select(item => item.AssetId).ToArray();
        var assets = await context.IntakeAssets
            .Where(value => assetIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, cancellationToken);
        var filed = new List<FiledRetainedContent>(retained.Length);
        foreach (var (assetId, version) in retained)
        {
            if (!assets.TryGetValue(assetId, out var asset))
            {
                throw new InvalidDataException("A registered image file no longer has its retained asset.");
            }
            asset.ConfirmCustody(version.RemoteId, version.BoxVersionId, root.RemoteId);
            filed.Add(new(
                DocumentContentCacheKey.ForIntakeAsset(asset.Id),
                asset.StorageKey,
                asset.ContentHash,
                asset.ContentLength));
        }
        CompleteWork(work, now, root.RemoteId);
        // Only a record merged before its folder was stored has a fold
        // waiting for it. The record's folder is the second to be stored
        // only where the Case's folder already is; a fold still waiting for
        // the Case's folder is woken by the Case's custody.
        IReadOnlyList<Guid> woken = intake.MergedIntoCaseId is null
            ? []
            : await WakeWaitingFoldsAsync(
                context.ExternalWorkItems.Where(item => item.ImageIntakeId == imageIntakeId
                    && !string.IsNullOrWhiteSpace(item.Case!.CustodyRootRemoteId)),
                now,
                cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await PublishWokenFoldsAsync(woken, cancellationToken);
        // These files are never held (a Vehicle images record files its own),
        // so nothing else publishes them. Each is read by its asset before any
        // Case has it, and is published from the copy intake retained.
        await PublishFiledAsync(filed, cancellationToken);
    }

    /// <summary>
    /// The Case's folder is stored: wakes the Case's folds whose record's
    /// folder is stored too. A fold still waiting for its record's folder is
    /// woken by the record's custody.
    /// </summary>
    private static Task<IReadOnlyList<Guid>> WakeFoldsIntoCaseAsync(
        PegasusDbContext context,
        Guid caseId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        WakeWaitingFoldsAsync(
            context.ExternalWorkItems.Where(item => item.CaseId == caseId
                && item.ImageIntake!.CustodyRootRemoteId != null),
            now,
            cancellationToken);

    /// <summary>
    /// Makes each pending fold the query names due now, in the completion's
    /// transaction, and returns them to publish once it commits. The custody
    /// that stores the second of a fold's two folders wakes it, so a fold
    /// still waiting for the other folder is not run only to wait again. A
    /// fold mid-attempt is not pending, and two custodies committing at once
    /// can each miss the other's folder; the recovery tick then picks the
    /// fold up after its own wait: FolderWait, or the rest of the lease of
    /// the create it read when that is longer.
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> WakeWaitingFoldsAsync(
        IQueryable<ExternalWorkItemEntity> owned,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var folds = await owned
            .Where(item => item.Kind == ExternalWorkKinds.MergeImageCaseCustody
                && item.State == ExternalWorkStatePersistence.Pending)
            .ToListAsync(cancellationToken);
        foreach (var fold in folds.Where(fold => fold.DueAtUtc > now))
        {
            fold.DueAtUtc = now;
        }
        return [.. folds.Select(fold => fold.Id)];
    }

    /// <summary>
    /// Publishes each woken fold as committed work, so it runs now rather than
    /// on the next recovery tick, which stays the fallback.
    /// </summary>
    private async Task PublishWokenFoldsAsync(
        IReadOnlyList<Guid> woken,
        CancellationToken cancellationToken)
    {
        if (committedPublisher is null)
        {
            return;
        }
        foreach (var fold in woken)
        {
            await committedPublisher.PublishAsync(fold, cancellationToken);
        }
    }

    /// <summary>
    /// Records the fold under one Case version. It is system work, so a member
    /// of staff editing the Case keeps their lease, and their next save, sent
    /// with the version they loaded, lands. A staff save that commits
    /// between this read and its save, or a Case document number another
    /// filing took first, is retried in process from a fresh read.
    /// </summary>
    private async Task CompleteImageMergeAsync(
        Guid workId,
        string leaseToken,
        Guid caseId,
        string imageReference,
        bool folded,
        CancellationToken cancellationToken)
    {
        List<FiledRetainedContent> recorded;
        try
        {
            recorded = await StoreConcurrencyRetry.ExecuteAsync(
                token => RecordImageMergeAsync(workId, leaseToken, caseId, imageReference, folded, token),
                cancellationToken);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            // The Case moved under every attempt. The files are already in
            // the Case folder, so the fold retries as for a dependency failure.
            throw new IOException(
                "The Case changed while the fold recorded its files; the fold retries.",
                exception);
        }
        // Nothing was uploaded by the fold, so nobody held the bytes; each file
        // it recorded as a Case document is published from the retained copy.
        await PublishFiledAsync(recorded, cancellationToken);
    }

    private async Task<List<FiledRetainedContent>> RecordImageMergeAsync(
        Guid workId,
        string leaseToken,
        Guid caseId,
        string imageReference,
        bool folded,
        CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var work = await TakeCompletableWorkAsync(context, workId, leaseToken, now, cancellationToken);
        if (work is null)
        {
            return [];
        }

        var imageIntakeId = RequireImageIntakeId(work);
        var intake = await context.ImageIntakes
            .SingleAsync(value => value.Id == imageIntakeId, cancellationToken);
        var alreadyMerged = string.Equals(intake.CustodyState, ImageCustodyStates.Merged, StringComparison.Ordinal);
        CaseMutationGuard? authority = null;
        PhotoCaptureEntity? capture = null;
        if (folded && !alreadyMerged)
        {
            // A record a photo link's batch made completes the Case's images
            // only if its capture has not: the capture is read under
            // its lock, taken after the Case's, before the Case is read.
            capture = await LockRecordCaptureAsync(context, intake.SubmissionGroupId, caseId, cancellationToken);
            // A Triage Case has no workflow: its Triage is the authority, and
            // the fold leaves its version alone. A staff link reaches a Case in
            // any lifecycle state (operator, 24 September 2026), so the fold
            // that completes it does too; the recorded association decides.
            authority = await CaseMutationGuard.LoadAsync(context, caseId, cancellationToken)
                ?? throw new InvalidOperationException("The custody work item's Case is unavailable.");
            var staffDecision = await context.IntakeManualAssociations.AsNoTracking().AnyAsync(
                association => association.IntakeReceiptId == intake.OriginReceiptId
                    && association.ActorKind == nameof(ActorKind.Staff),
                cancellationToken);
            authority.RequireMutable(anyLifecycleState: staffDecision);
        }
        var moved = new List<IntakeAssetEntity>();
        if (folded && intake.CustodyRootRemoteId is { } imageRoot)
        {
            // The fold moved the image folder's files into the Case folder;
            // Box keeps their file and version identities, only the parent changes.
            var caseRoot = authority is not null
                ? authority.Case.CustodyRootRemoteId
                : await context.Cases
                    .Where(value => value.Id == caseId)
                    .Select(value => value.CustodyRootRemoteId)
                    .SingleAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(caseRoot))
            {
                moved = await context.IntakeAssets
                    .Where(value => value.BoxParentFolderId == imageRoot)
                    .ToListAsync(cancellationToken);
                foreach (var asset in moved)
                {
                    asset.BoxParentFolderId = caseRoot;
                }
            }
        }
        var recorded = new List<FiledRetainedContent>(moved.Count);
        if (authority is not null)
        {
            intake.CustodyState = ImageCustodyStates.Merged;
            intake.CustodyMergedAtUtc ??= now;
            var beforeVersion = authority.Version;
            // The photographs are Case images from here (operator, 27
            // September 2026), and the files they came in are Case
            // documents (operator, 28 September 2026). Filed by this
            // completion, under its version.
            var filed = await RecordFoldedFilesAsync(
                context, intake, authority.Case, work.OperationKey, moved, now, cancellationToken, recorded);
            // A Triage Case has no workflow and records no image
            // completeness; a Case in any lifecycle state takes the fold's.
            if (filed > 0
                && PhotoCaptureImages.Completes(
                    capture?.ImagesCompletedAtUtc,
                    authority.Case.ImagesComplete,
                    takesSystemCompletion: authority.Workflow is not null))
            {
                await CompleteCaseImagesAsync(
                    context, authority.Workflow!, work.OperationKey, beforeVersion, now, cancellationToken);
            }

            if (filed > 0 && capture is { ImagesCompletedAtUtc: null })
            {
                // The capture's one images-complete is spent with its photos
                // on the Case, in the transaction that merged them.
                capture.ImagesCompletedAtUtc = now;
                capture.Version++;
            }

            authority.CompleteSystemMutation();
            context.CaseHistory.Add(new()
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                EventType = "image_custody_merged",
                Actor = "system",
                Reason = $"Image evidence {imageReference} was moved into the Case evidence storage.",
                OccurredAtUtc = now,
                OperationKey = $"{work.OperationKey}:confirmed",
                BeforeVersion = beforeVersion,
                AfterVersion = authority.Version
            });
        }
        CompleteWork(work, now, intake.CustodyRootRemoteId);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return recorded;
    }

    /// <summary>
    /// The photo link's capture whose batch made the record, read under its
    /// update lock, or null for a record no capture made. The Case's
    /// workflow (or Triage) row is locked first, then the capture's: the order
    /// the settle's own images completion takes
    /// (<see cref="EfPhotoCaptureCaseWriter.CompleteImagesAsync"/>). The capture
    /// store's writes (a batch's close, its reach) take the capture's lock and
    /// never a Case's, and this fold writes nothing before it holds both, so
    /// no two of them wait on each other in a cycle.
    /// </summary>
    private static async Task<PhotoCaptureEntity?> LockRecordCaptureAsync(
        PegasusDbContext context,
        Guid? submissionGroupId,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (submissionGroupId is not { } groupId)
        {
            return null;
        }

        var captureId = await context.PhotoCaptureBatches.AsNoTracking()
            .Where(batch => batch.SubmissionGroupId == groupId)
            .Select(batch => (Guid?)batch.CaptureId)
            .FirstOrDefaultAsync(cancellationToken);
        if (captureId is not { } id)
        {
            return null;
        }

        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [PhotoCaptures] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {id}",
            cancellationToken);
        return await context.PhotoCaptures.SingleAsync(item => item.Id == id, cancellationToken);
    }

    /// <summary>
    /// The Case's photographs are confirmed in its custody, so its images are
    /// complete and its readiness is re-evaluated as it is when a linked
    /// message's photographs are filed. Recorded under the fold's
    /// version, with the readiness policy it used.
    /// </summary>
    private static async Task CompleteCaseImagesAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        string foldOperationKey,
        long beforeVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (before, after, evaluation) = await EfCaseArtifactCustody.CompleteCaseImagesAsync(
            context, workflow, now, cancellationToken);
        var operationKey = $"{foldOperationKey}:images-complete";
        CaseMutationHistory.Add(
            context,
            workflow,
            ActionActor.SystemWorker("custody"),
            operationKey,
            "The merged Vehicle images photographs completed the Case's images.",
            "case_images_completed_from_merged_photographs",
            CaseOperationReplay.Hash(operationKey),
            beforeVersion,
            checked(beforeVersion + 1),
            JsonSerializer.Serialize(before),
            JsonSerializer.Serialize(after),
            $"{evaluation.PolicyKey}/v{evaluation.PolicyVersion}",
            now);
    }

    /// <summary>
    /// Records what the fold moved as documents of the Case: the
    /// record's received files and their attachments — a report PDF the
    /// photographs came out of, which staff may then mark as the original
    /// report — and each photograph as an image. Returns how many photographs
    /// it recorded. The fold left each file in the Case folder under the file
    /// and version identity its asset already carries, so this writes records
    /// only. Each takes the next Case document number, and its own operation
    /// key under the fold's, so a replay adds nothing.
    /// </summary>
    internal static async Task<int> RecordFoldedFilesAsync(
        PegasusDbContext context,
        ImageIntakeEntity intake,
        CaseEntity caseEntity,
        string foldOperationKey,
        IReadOnlyCollection<IntakeAssetEntity> moved,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        ICollection<FiledRetainedContent>? recorded = null)
    {
        // A file the record shows is filed only when the record's folder held
        // it: nothing else has a file in the Case folder.
        var folded = moved.ToDictionary(asset => asset.Id);
        var photographs = await EfImageIntakeStore.ListPhotographsAsync(
            context, intake.OriginReceiptId, intake.SubmissionGroupId, cancellationToken);
        var photographIds = photographs.Select(item => item.Asset.Id).ToHashSet();
        var ordinal = await EfDocumentCustodyStore.NextDocumentOrdinalAsync(
            context, caseEntity.Id, cancellationToken);
        var files = new List<RetainedCaseFile>(folded.Count);
        var documents = moved
            .Where(asset => !photographIds.Contains(asset.Id))
            .Select(asset => (Entity: asset, Record: EfIntakeReceiptStore.MapAsset(asset)))
            .Where(asset => (asset.Record.Kind == IntakeAssetKind.Source
                    && asset.Record.Disposition == IntakeAssetDisposition.Source
                    || asset.Record.Kind == IntakeAssetKind.Attachment
                    && asset.Record.Disposition == IntakeAssetDisposition.Attachment)
                && !InstructionEvidenceImages.IsImage(asset.Record.MediaType))
            .OrderBy(asset => asset.Record.Kind == IntakeAssetKind.Source ? 0 : 1)
            .ThenBy(asset => asset.Record.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(asset => asset.Record.Id);
        foreach (var (file, document) in documents)
        {
            files.Add(new(
                ordinal++,
                document.FileName,
                document.MediaType,
                document.ContentLength,
                document.ContentHash,
                IntakeCaseEvidenceRoles.For(document.Kind, document.MediaType),
                $"{foldOperationKey}:document:{document.Id:N}",
                file.BoxFileId
                    ?? throw new InvalidDataException("A folded file has no recorded file identity."),
                file.BoxVersionId,
                document.Id));
        }

        var photographCount = 0;
        foreach (var (_, photograph) in photographs)
        {
            if (!folded.TryGetValue(photograph.Id, out var file))
            {
                continue;
            }

            files.Add(new(
                ordinal++,
                photograph.FileName,
                photograph.MediaType,
                photograph.ContentLength,
                photograph.ContentHash,
                DocumentSemanticRole.Image,
                IntakeImageOccurrenceIdentity.Folded(foldOperationKey, photograph.Id),
                file.BoxFileId
                    ?? throw new InvalidDataException("A folded photograph has no recorded file identity."),
                file.BoxVersionId,
                photograph.Id));
            photographCount++;
        }

        await RecordRetainedCaseFilesAsync(
            context,
            caseEntity.Id,
            caseEntity.CustodyRootRemoteId
                ?? throw new InvalidDataException("The Case the record merged into has no evidence folder."),
            files,
            now,
            cancellationToken,
            recorded);
        return photographCount;
    }

    /// <summary>
    /// Loads the work row for completion under the current processing lease.
    /// Returns null when another completion already made it terminal; throws
    /// when the lease was lost before the completion could be persisted.
    /// </summary>
    private static async Task<ExternalWorkItemEntity?> TakeCompletableWorkAsync(
        PegasusDbContext context,
        Guid workId,
        string leaseToken,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        string leaseLostMessage =
            "The custody work item lease was lost before completion could be persisted.")
    {
        var work = await context.ExternalWorkItems
            .SingleOrDefaultAsync(
                value => value.Id == workId
                    && value.State == "processing"
                    && value.LeaseToken == leaseToken
                    && value.LeaseExpiresAtUtc > now,
                cancellationToken);
        if (work is not null)
        {
            return work;
        }

        var state = await context.ExternalWorkItems
            .AsNoTracking()
            .Where(value => value.Id == workId)
            .Select(value => value.State)
            .SingleOrDefaultAsync(cancellationToken);
        if (string.Equals(state, "completed", StringComparison.Ordinal))
        {
            return null;
        }

        throw new InvalidOperationException(leaseLostMessage);
    }

    private static void CompleteWork(
        ExternalWorkItemEntity work,
        DateTimeOffset now,
        string? externalReceipt)
    {
        work.State = "completed";
        work.CompletedAtUtc = now;
        work.ExternalReceipt = externalReceipt;
        work.LeaseToken = null;
        work.LeaseExpiresAtUtc = null;
        work.FailureCode = null;
        work.FailureReason = null;
    }

    private abstract record CustodyWorkPayload;

    private sealed record ImageCreatePayload(
        Guid ImageIntakeId,
        string ImageReference,
        string OperationKey,
        string? CaseRootCreationToken,
        IReadOnlyList<ImageAssetPayload> Assets) : CustodyWorkPayload;

    private sealed record ImageAssetPayload(
        Guid IntakeReceiptId,
        Guid AssetId,
        string FileName,
        string MediaType,
        string ContentHash,
        string StorageKey,
        long ContentLength);

    private sealed record ImageMergePayload(
        Guid ImageIntakeId,
        string ImageReference,
        string? ImageCustodyState,
        string? ImageCustodyRootRemoteId,
        DateTimeOffset? FolderCreateNotBeforeUtc,
        Guid CaseId,
        string CaseRootReference,
        string? CaseCustodyState,
        string? CaseCustodyRootRemoteId,
        string OperationKey) : CustodyWorkPayload;

    private sealed record WorkPayload(
        string WorkKind,
        Guid CaseId,
        string CaseType,
        string CaseReference,
        string? AuditReference,
        Guid? IntakeReceiptId,
        string? SourceFileName,
        string? MediaType,
        string? SourceHash,
        string? SourceObjectKey,
        long? SourceLength,
        Guid? SourceAssetId,
        string OperationKey,
        string? CaseRootCreationToken,
        string? AuditFolderCreationToken,
        string? CaseRootRemoteId) : CustodyWorkPayload;

    private sealed record SourcePayload(
        Guid IntakeAssetId,
        string SourceFileName,
        string MediaType,
        long ContentLength,
        string SourceHash,
        string StorageKey);

    private sealed record StagedSourcePayload(
        string SourceFileName,
        string MediaType,
        long ContentLength,
        string SourceHash,
        string SourceChannel,
        string ExternalReceiptToken);

    /// <summary>A customised Principal's Case, judged on its stored and current facts and its vehicle gate.</summary>
    private static async Task<bool> CustomisedReadyAsync(
        PegasusDbContext context,
        Guid caseId,
        string workflowState,
        Pegasus.Core.Workflow.CaseWorkflowConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: false)
            .SingleAsync(item => item.WorkId == caseId, cancellationToken);
        var garage = await CaseGarage.ReadAsync(context, caseId, cancellationToken);
        return CaseCompletenessPolicy.Evaluate(
                CaseReviewGate.Facts(snapshot, configuration),
                configuration,
                CaseInstructionCompleteness.StoredVehicleGate(snapshot, workflowState, garage))
            .SatisfiesPolicy;
    }
}
