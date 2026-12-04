using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Custody;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfDocumentCustodyStore(
    IDbContextFactory<PegasusDbContext> dbContextFactory,
    IDocumentContentStore contentStore,
    TimeProvider timeProvider,
    IMemoryCache cache,
    IDocumentContentCachePublisher? cachePublisher = null) :
    IAddCaseDocument,
    ISnapshotCaseVideo,
    IDownloadCaseDocument,
    IGetCaseDocumentMetadata,
    IOpenCaseDocumentBatch,
    IReadCaseDocumentPreview,
    ILogicallyRemoveDocument,
    IMarkAsOriginalReportStore,
    IRecogniseOriginalReportStore,
    ISetDocumentTypeStore,
    ITagCaseImage,
    IUntagCaseImage,
    ICreateImageTag,
    ISetCaseImageInReport
{
    internal const string OriginalReportRecordedEventKind = "original_report_recorded";
    /// <summary>The history word for a document's type changed to anything but Audit report.</summary>
    internal const string DocumentTypeSetEventKind = "case_document_type_set";

    /// <summary>What a recognised Audatex estimate recorded on its Case.</summary>
    internal const string EstimateReadEventKind = "estimate_read";
    private const string DocumentTypePolicyVersion = "document-type-v1";
    /// <summary>The two history words an image tag writes on the case.</summary>
    internal const string ImageTaggedEventKind = "case_image_tagged";
    internal const string ImageUntaggedEventKind = "case_image_untagged";
    /// <summary>The history words for putting an image in the report or taking it out.</summary>
    internal const string ImageInReportEventKind = "case_image_in_report";
    internal const string ImageOutOfReportEventKind = "case_image_out_of_report";
    internal const string ImagesCompletedFromAddedImageEventKind = "case_images_completed_from_added_image";

    public async Task<AddCaseDocumentResult> ExecuteAsync(
        AddCaseDocumentCommand command,
        CancellationToken cancellationToken = default)
    {
        ValidateAddCommand(command);
        var contentHash = ComputeSha256(command.Content.Span);

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, command.CaseId, cancellationToken);

        var replayOccurrence = await context.Set<DocumentOccurrenceEntity>()
            .SingleOrDefaultAsync(
                occurrence => occurrence.CaseId == command.CaseId
                    && occurrence.OperationKey == command.OperationKey,
                cancellationToken);
        if (replayOccurrence is not null)
        {
            var replayVersion = await context.Set<DocumentVersionEntity>()
                .SingleAsync(version => version.Id == replayOccurrence.VersionId, cancellationToken);
            // A type changed since the add is compared as the add filed it.
            var filedRole = await FiledRoleAsync(context, replayOccurrence, cancellationToken);
            EnsureReplayMatches(command, replayOccurrence, filedRole, replayVersion, contentHash);
            return new(ToOccurrence(replayOccurrence), ToVersion(replayVersion), true);
        }
        var workflow = await RequireWorkflowAsync(context, command.CaseId, cancellationToken);
        CaseMutationGuard.Require(
            workflow,
            command.Actor,
            command.ExpectedCaseVersion,
            command.EditLeaseToken,
            timeProvider.GetUtcNow());
        var now = timeProvider.GetUtcNow();
        var pending = await PrepareAddAsync(
            context, contentStore, workflow, command, contentHash, now, cancellationToken);
        try
        {
            var beforeVersion = workflow.Version;
            CaseMutationGuard.Complete(workflow);
            if (command.SemanticRole == DocumentSemanticRole.Image)
            {
                await CompleteAddedImageIfNeededAsync(
                    context,
                    workflow,
                    command.Actor,
                    command.OperationKey.Trim(),
                    "Confirmed image addition completed the Case's images.",
                    beforeVersion,
                    now,
                    cancellationToken);
            }
            await context.SaveChangesAsync(cancellationToken);
            // A garage Audit's External estimate or Repair invoice moves the
            // Case in the same save, within the one version an upload takes,
            // as an image's completion does.
            if (EndsGarageWait(command.SemanticRole)
                && await EfCaseWorkflowStore.EndGarageWaitAsync(
                    context, workflow, command.Actor, beforeVersion, now, cancellationToken))
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            await RollbackFailedAddAsync(
                transaction, command.CaseId, workflow.Case.Reference, pending, exception);
            throw;
        }

        // The version is committed and its file is in Box. The cache copy comes
        // last, outside the catch above, so it can never undo the add.
        await PublishAddedAsync(cachePublisher, pending, command.Content, cancellationToken);
        return pending.Result with { IsReplay = false };
    }

    async Task<AddCaseDocumentResult> ISnapshotCaseVideo.ExecuteAsync(
        SnapshotCaseVideoCommand command,
        CancellationToken cancellationToken)
    {
        VideoSnapshotPolicy.Validate(command);
        var mediaType = VideoSnapshotPolicy.NormalizeImageMediaType(command.MediaType);
        var operationKey = command.OperationKey.Trim();
        var sourceOccurrenceIdentity = VideoSnapshotPolicy.SourceOccurrenceIdentityFor(
            command.VideoOccurrenceId,
            command.TimestampMs,
            operationKey);
        var contentHash = ComputeSha256(command.Content.Span);

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, command.CaseId, cancellationToken);

        var replayOccurrence = await context.Set<DocumentOccurrenceEntity>()
            .SingleOrDefaultAsync(
                occurrence => occurrence.CaseId == command.CaseId
                    && occurrence.OperationKey == operationKey,
                cancellationToken);
        if (replayOccurrence is not null)
        {
            var replayVersion = await context.Set<DocumentVersionEntity>()
                .SingleAsync(version => version.Id == replayOccurrence.VersionId, cancellationToken);
            var filedRole = await FiledRoleAsync(context, replayOccurrence, cancellationToken);
            if (filedRole != DocumentSemanticRole.Image
                || replayOccurrence.Source != DocumentSource.StaffUpload
                || !string.Equals(replayOccurrence.SourceOccurrenceIdentity, sourceOccurrenceIdentity, StringComparison.Ordinal)
                || !string.Equals(replayVersion.MediaType, mediaType, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(replayVersion.Sha256, contentHash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The document operation key was reused with different content or metadata.");
            }

            return new(ToOccurrence(replayOccurrence), ToVersion(replayVersion), true);
        }

        var workflow = await RequireWorkflowAsync(context, command.CaseId, cancellationToken);
        // Case filing neither waits on nor breaks a live edit lease.
        CaseMutationGuard.RequireOpen(workflow, command.Actor);

        var sourceVideo = await (
                from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                    on occurrence.VersionId equals version.Id
                where occurrence.CaseId == command.CaseId
                    && occurrence.Id == command.VideoOccurrenceId
                    && version.DocumentId == occurrence.DocumentId
                    && version.IsCurrent
                    && !version.IsLogicallyRemoved
                    && version.CustodyStatus == DocumentCustodyStatus.Confirmed
                select new { version.FileName, version.MediaType })
            .SingleOrDefaultAsync(cancellationToken);
        if (sourceVideo is null || !VideoSnapshotPolicy.IsSupportedVideoMediaType(sourceVideo.MediaType))
        {
            throw new InvalidOperationException("The source video is unavailable.");
        }

        var existingFileNames = await (
                from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                    on occurrence.VersionId equals version.Id
                where occurrence.CaseId == command.CaseId
                    && version.IsCurrent
                    && !version.IsLogicallyRemoved
                select version.FileName)
            .ToListAsync(cancellationToken);
        var fileName = VideoSnapshotPolicy.FileNameFor(
            sourceVideo.FileName,
            command.TimestampMs,
            mediaType,
            existingFileNames);
        var now = timeProvider.GetUtcNow();
        var addCommand = new AddCaseDocumentCommand(
            command.CaseId,
            fileName,
            mediaType,
            command.Content,
            DocumentSemanticRole.Image,
            DocumentSource.StaffUpload,
            sourceOccurrenceIdentity,
            command.Actor,
            operationKey,
            workflow.Version,
            string.Empty);
        var pending = await PrepareAddAsync(
            context, contentStore, workflow, addCommand, contentHash, now, cancellationToken);
        try
        {
            var beforeVersion = workflow.Version;
            CaseMutationGuard.Advance(workflow);
            await CompleteAddedImageIfNeededAsync(
                context,
                workflow,
                command.Actor,
                operationKey,
                $"Snapshot from {sourceVideo.FileName} completed the Case's images.",
                beforeVersion,
                now,
                cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            await RollbackFailedAddAsync(
                transaction, command.CaseId, workflow.Case.Reference, pending, exception);
            throw;
        }

        await PublishAddedAsync(cachePublisher, pending, command.Content, cancellationToken);
        return pending.Result with { IsReplay = false };
    }

    private async Task RollbackFailedAddAsync(
        IDbContextTransaction transaction,
        Guid caseId,
        string caseReference,
        PendingDocumentAdd pending,
        Exception exception)
    {
        Exception? rollbackFailure = null;
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception caught)
        {
            rollbackFailure = caught;
        }

        try
        {
            if (pending.ContentWrite.Disposition == DocumentContentWriteDisposition.Created)
            {
                await DocumentContentRollback.RemoveOrphanAsync(
                    dbContextFactory,
                    contentStore,
                    caseId,
                    caseReference,
                    pending.Version.Id,
                    exception);
            }
        }
        catch (Exception cleanupFailure) when (rollbackFailure is not null)
        {
            throw new AggregateException(
                "The document database write failed, its rollback could not be confirmed, and custody cleanup did not complete.",
                exception,
                rollbackFailure,
                cleanupFailure);
        }

        if (rollbackFailure is not null)
        {
            throw new AggregateException(
                "The document database transaction failed and its rollback could not be confirmed.",
                exception,
                rollbackFailure);
        }
    }

    /// <summary>
    /// Marks the Case's images complete once a confirmed JPEG or PNG image is
    /// added, snapshotted or retyped on the Case, through the one completion
    /// owner, so readiness is re-evaluated and an eligible Not ready Case moves
    /// to Review, and records the completion as every other one is.
    /// </summary>
    private static async Task CompleteAddedImageIfNeededAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActionActor actor,
        string operationKey,
        string reason,
        long beforeVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (workflow.Case.ImagesComplete)
        {
            return;
        }

        var (before, after, evaluation) = await EfCaseArtifactCustody.CompleteCaseImagesAsync(
            context, workflow, now, cancellationToken);
        var historyKey = $"images-complete:{CaseOperationReplay.Hash(operationKey)[..32]}";
        CaseMutationHistory.Add(
            context,
            workflow,
            actor,
            historyKey,
            reason,
            ImagesCompletedFromAddedImageEventKind,
            CaseOperationReplay.Hash(historyKey),
            beforeVersion,
            workflow.Version,
            JsonSerializer.Serialize(before),
            JsonSerializer.Serialize(after),
            $"{evaluation.PolicyKey}/v{evaluation.PolicyVersion}",
            now);
    }
    async Task<CaseDocumentMetadata?> IGetCaseDocumentMetadata.ExecuteAsync(
        GetCaseDocumentMetadataQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidateActor(query.Actor);
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await (
            from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
            join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                on occurrence.DocumentId equals version.DocumentId
            where occurrence.CaseId == query.CaseId
                && occurrence.Id == query.OccurrenceId
                && version.Id == query.VersionId
                && occurrence.VersionId == version.Id
                && version.DocumentId == occurrence.DocumentId
                && version.CustodyStatus == DocumentCustodyStatus.Confirmed
                && !version.IsLogicallyRemoved
            select new CaseDocumentMetadata(
                query.CaseId,
                occurrence.Id,
                occurrence.DocumentId,
                version.Id,
                version.FileName,
                version.MediaType,
                version.ContentLength,
                version.Sha256))
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The batch download's versions in one read: the metadata query's rule
    /// (the Case's own occurrence at its current, confirmed, not-removed
    /// version) for the whole set, with the Case identity and each document's
    /// custody folder joined in, so the opens that follow need no SQL. Only
    /// the columns the metadata and the custody address carry are read. Any
    /// item that does not pass refuses the batch before anything is opened.
    /// </summary>
    async Task<ICaseDocumentBatch?> IOpenCaseDocumentBatch.ExecuteAsync(
        OpenCaseDocumentBatchQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.Items);
        ValidateActor(query.Actor);
        var operationKey = ValidateOperationKey(query.OperationKey);
        // Each item's row key, formatted once for its row and the caller's
        // result. The last is the longest, and it must fit as well.
        var itemKeys = new string[query.Items.Count];
        for (var index = 0; index < itemKeys.Length; index++)
        {
            itemKeys[index] = OpenCaseDocumentBatchQuery.ItemOperationKey(operationKey, index);
        }
        if (itemKeys.Length > 0)
        {
            ValidateOperationKey(itemKeys[^1]);
        }
        var occurrenceIds = query.Items.Select(item => item.OccurrenceId).ToArray();
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await (
            from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
            join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                on occurrence.VersionId equals version.Id
            join document in context.Set<CaseDocumentEntity>().AsNoTracking()
                on occurrence.DocumentId equals document.Id
            join caseEntity in context.Cases.AsNoTracking()
                on occurrence.CaseId equals caseEntity.Id
            where occurrence.CaseId == query.CaseId
                && occurrenceIds.Contains(occurrence.Id)
                && version.DocumentId == occurrence.DocumentId
                && version.CustodyStatus == DocumentCustodyStatus.Confirmed
                && !version.IsLogicallyRemoved
            select new
            {
                OccurrenceId = occurrence.Id,
                occurrence.Ordinal,
                occurrence.DocumentId,
                occurrence.SemanticRole,
                VersionId = version.Id,
                version.Version,
                version.FileName,
                version.MediaType,
                version.ContentLength,
                version.Sha256,
                version.BoxFileId,
                version.BoxVersionId,
                document.CustodyFolder,
                document.CustodySubfolder,
                caseEntity.Reference,
                caseEntity.CustodyRootRemoteId,
                caseEntity.AuditCustodyRemoteId,
                caseEntity.MarketResearchCustodyRemoteId
            })
            .ToDictionaryAsync(row => row.OccurrenceId, cancellationToken);

        var metadata = new CaseDocumentMetadata[query.Items.Count];
        var reads = new ManagedDocumentContentRead[query.Items.Count];
        for (var index = 0; index < metadata.Length; index++)
        {
            var item = query.Items[index];
            if (!rows.TryGetValue(item.OccurrenceId, out var row) || row.VersionId != item.VersionId)
            {
                return null;
            }

            metadata[index] = new(
                query.CaseId,
                row.OccurrenceId,
                row.DocumentId,
                row.VersionId,
                row.FileName,
                row.MediaType,
                row.ContentLength,
                row.Sha256);
            reads[index] = new(
                new ManagedDocumentContentAddress(
                    query.CaseId,
                    row.Reference,
                    CaseCustodyFolders.RootOf(
                        row.CustodyFolder,
                        row.CustodySubfolder,
                        row.CustodyRootRemoteId,
                        row.AuditCustodyRemoteId,
                        row.MarketResearchCustodyRemoteId),
                    row.OccurrenceId,
                    row.Ordinal,
                    row.DocumentId,
                    row.VersionId,
                    row.Version,
                    row.FileName,
                    row.MediaType,
                    row.BoxFileId,
                    row.BoxVersionId),
                row.Sha256,
                row.ContentLength);
        }

        return new OpenedDocumentBatch(
            dbContextFactory, contentStore, timeProvider, query.Actor, itemKeys, metadata, reads);
    }

    /// <summary>
    /// The occurrence lookup a preview needs, and nothing else. It
    /// takes no operation key, writes no <c>ActionHistory</c> row and opens no
    /// content: the caller reads the bytes through
    /// <see cref="IReadLogicalDocumentVersion"/>, which verifies the same
    /// custody hash on every read. The Case-membership rule is the audited
    /// download's rule, restated by the same query shape rather than relaxed.
    /// A version whose custody is still <c>Pending</c> is returned with that
    /// state, so the caller can answer "not yet" instead of "no such file".
    /// </summary>
    async Task<CaseDocumentPreview?> IReadCaseDocumentPreview.ExecuteAsync(
        CaseDocumentPreviewQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidateActor(query.Actor);
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await (
            from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
            join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                on occurrence.DocumentId equals version.DocumentId
            where occurrence.CaseId == query.CaseId
                && occurrence.Id == query.OccurrenceId
                && version.Id == query.VersionId
                && occurrence.VersionId == version.Id
                && version.DocumentId == occurrence.DocumentId
                && !version.IsLogicallyRemoved
            select new CaseDocumentPreview(
                query.CaseId,
                occurrence.Id,
                occurrence.DocumentId,
                version.Id,
                version.FileName,
                version.MediaType,
                version.ContentLength,
                version.Sha256,
                version.CustodyStatus))
            .SingleOrDefaultAsync(cancellationToken);
    }

    async Task<DocumentDownload?> IDownloadCaseDocument.ExecuteAsync(
        DownloadCaseDocumentQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidateActor(query.Actor);
        var operationKey = ValidateOperationKey(query.OperationKey);
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var caseIdentity = await context.Set<CaseEntity>()
            .Where(value => value.Id == query.CaseId)
            .Select(value => new
            {
                value.Reference,
                value.CustodyRootRemoteId,
                value.AuditCustodyRemoteId,
                value.MarketResearchCustodyRemoteId
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (caseIdentity is null)
        {
            return null;
        }

        var history = await FindDocumentHistoryAsync(context, operationKey, cancellationToken);
        var item = await (
            from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
            join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                on occurrence.DocumentId equals version.DocumentId
            where occurrence.CaseId == query.CaseId
                && occurrence.Id == query.OccurrenceId
                && version.Id == query.VersionId
                && version.DocumentId == occurrence.DocumentId
                && version.CustodyStatus == DocumentCustodyStatus.Confirmed
                && !version.IsLogicallyRemoved
            select new
            {
                Occurrence = occurrence,
                Version = version,
                Folder = context.Set<CaseDocumentEntity>()
                    .Where(document => document.Id == occurrence.DocumentId)
                    .Select(document => document.CustodyFolder)
                    .First(),
                Subfolder = context.Set<CaseDocumentEntity>()
                    .Where(document => document.Id == occurrence.DocumentId)
                    .Select(document => document.CustodySubfolder)
                    .First()
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (item is null)
        {
            if (history is not null)
            {
                throw new InvalidOperationException(
                    "The document operation key was already used for another audited action.");
            }

            return null;
        }

        var afterJson = DocumentActionHistory.Serialize(new DocumentDownloadHistoryValue(
            query.CaseId,
            query.OccurrenceId,
            query.VersionId,
            item.Version.Sha256));
        if (history is not null)
        {
            DocumentActionHistory.RequireExactReplay(
                history,
                "case_document",
                query.VersionId.ToString("D"),
                "document_downloaded",
                query.Actor,
                reason: null,
                afterJson: afterJson);
        }

        var stream = await RetainedVersionReads.ReadAsync(
            dbContextFactory,
            item.Version.Id,
            () => contentStore.OpenReadVersionAsync(
                Address(
                    query.CaseId,
                    caseIdentity.Reference,
                    CaseCustodyFolders.RootOf(
                        item.Folder,
                        item.Subfolder,
                        caseIdentity.CustodyRootRemoteId,
                        caseIdentity.AuditCustodyRemoteId,
                        caseIdentity.MarketResearchCustodyRemoteId),
                    item.Occurrence,
                    item.Version),
                item.Version.Sha256,
                item.Version.ContentLength,
                cancellationToken),
            cancellationToken);
        try
        {
            if (history is null)
            {
                context.ActionHistory.Add(DocumentActionHistory.Succeeded(
                    "case_document",
                    query.VersionId.ToString("D"),
                    "document_downloaded",
                    query.Actor,
                    timeProvider.GetUtcNow(),
                    operationKey,
                    afterJson: afterJson));
                await context.SaveChangesAsync(cancellationToken);
            }

            return new(
                stream,
                item.Version.FileName,
                item.Version.MediaType,
                item.Version.ContentLength,
                item.Version.Sha256);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    async Task ILogicallyRemoveDocument.ExecuteAsync(
        LogicallyRemoveDocumentCommand command,
        CancellationToken cancellationToken)
    {
        ValidateActor(command.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.Reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.OperationKey);

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var occurrence = await context.Set<DocumentOccurrenceEntity>()
            .SingleOrDefaultAsync(
                value => value.CaseId == command.CaseId && value.Id == command.OccurrenceId,
                cancellationToken)
            ?? throw new InvalidOperationException("The document occurrence is unavailable.");
        var version = await context.Set<DocumentVersionEntity>()
            .SingleAsync(value => value.Id == occurrence.VersionId, cancellationToken);
        if (version.IsLogicallyRemoved)
        {
            if (!string.Equals(version.RemovalReason, command.Reason.Trim(), StringComparison.Ordinal)
                || !string.Equals(version.RemovalOperationKey, command.OperationKey, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The document has already been removed for a different reason.");
            }

            return;
        }
        var workflow = await RequireWorkflowAsync(context, command.CaseId, cancellationToken);
        CaseMutationGuard.Require(
            workflow,
            command.Actor,
            command.ExpectedCaseVersion,
            command.EditLeaseToken,
            timeProvider.GetUtcNow());

        version.IsLogicallyRemoved = true;
        version.IsCurrent = false;
        version.RemovalReason = command.Reason.Trim();
        version.RemovalOperationKey = command.OperationKey;
        var beforeVersion = workflow.Version;
        CaseMutationGuard.Complete(workflow);
        AddRemovalNote(context, workflow, command, beforeVersion, timeProvider.GetUtcNow());
        await EfCaseReportGenerationStore.SourceDocumentChangedAsync(
            context, command.CaseId, occurrence.OperationKey, timeProvider.GetUtcNow(), cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    Task<OriginalReportRecorded> IMarkAsOriginalReportStore.MarkAsOriginalReportAsync(
        MarkAsOriginalReportCommand command,
        OriginalReportReading? reading,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => MarkAsOriginalReportOnceAsync(command, reading, token),
            cancellationToken);

    private async Task<OriginalReportRecorded> MarkAsOriginalReportOnceAsync(
        MarkAsOriginalReportCommand command,
        OriginalReportReading? reading,
        CancellationToken cancellationToken)
    {
        OriginalReportPolicy.ValidateRequest(command);
        var operationKey = command.OperationKey.Trim();
        var requestHash = CaseOperationReplay.Hash(JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            command.CaseId,
            command.ExpectedVersion,
            command.DocumentOccurrenceId,
            command.DocumentVersionId,
            actorKind = command.Actor.Kind.ToString(),
            actorSubjectId = command.Actor.SubjectId,
            actorRoles = command.Actor.Roles.OrderBy(role => role).Select(role => role.ToString()).ToArray(),
            operationKey,
            command.EditLeaseToken
        }));

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, command.CaseId, cancellationToken);
        if (await CaseOperationReplay.FindAsync(
                context,
                command.CaseId,
                operationKey,
                requestHash,
                cancellationToken))
        {
            var replay = await context.CaseWorkflowEvents.AsNoTracking()
                .SingleAsync(
                    item => item.CaseId == command.CaseId
                        && item.OperationKey == operationKey,
                    cancellationToken);
            return JsonSerializer.Deserialize<OriginalReportRecorded>(replay.ResultJson!)
                ?? throw new InvalidDataException(
                    "The original-report operation result is invalid.");
        }

        var workflow = await RequireWorkflowAsync(context, command.CaseId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.Require(
            workflow,
            command.Actor,
            command.ExpectedVersion,
            command.EditLeaseToken,
            now);
        var occurrence = await context.Set<DocumentOccurrenceEntity>()
            .SingleOrDefaultAsync(
                item => item.CaseId == command.CaseId
                    && item.Id == command.DocumentOccurrenceId,
                cancellationToken)
            ?? throw new InvalidOperationException(
                "The document occurrence is unavailable.");
        var version = await context.Set<DocumentVersionEntity>()
            .SingleAsync(item => item.Id == occurrence.VersionId, cancellationToken);
        if (!version.IsCurrent || version.IsLogicallyRemoved || version.Id != command.DocumentVersionId)
        {
            throw new InvalidOperationException(
                "The document occurrence is unavailable.");
        }
        OriginalReportPolicy.RequireEligible(
            CaseTypeCodes.Parse(workflow.Case.Type),
            PrincipalAuditWorkflowPolicy.Parse(workflow.Case.AuditWorkflow),
            LifecycleStateOf(workflow),
            occurrence.SemanticRole);

        var existing = await CurrentAuditReports(context, command.CaseId)
            .SingleOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            if (existing.Id != occurrence.Id)
            {
                throw new InvalidOperationException(
                    "A different document is already marked as the original report.");
            }

            return new(
                command.CaseId,
                occurrence.Id,
                version.FileName,
                workflow.Version);
        }

        var result = await RecordOriginalReportAsync(
            context, workflow, occurrence, version, command.Actor, operationKey, requestHash,
            reading, "original-report-role-v2", OriginalReportHistoryLine(version), now, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    async Task<FiledOriginalReportCandidates> IRecogniseOriginalReportStore.FindAwaitingCandidatesAsync(
        Guid caseId,
        Guid receiptId,
        IReadOnlyCollection<FiledOriginalReportLookup> assets,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assets);
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows.AsNoTracking()
            .Include(value => value.Case)
            .SingleOrDefaultAsync(value => value.CaseId == caseId, cancellationToken);
        if (workflow is null || !await AwaitsRecognitionAsync(context, workflow, cancellationToken))
        {
            return new(false, []);
        }

        if (assets.Count == 0)
        {
            return new(true, []);
        }

        // The receipt's files are found on the Case by the hash of their bytes,
        // so a file filed at acceptance, by a matched follow-up or by the fold
        // is found the same way. Mail intake records a hash in capitals and
        // custody in lower case, so the comparison ignores case.
        var assetsByHash = assets
            .GroupBy(asset => asset.Sha256.Trim().ToLowerInvariant(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().IntakeAssetId, StringComparer.Ordinal);
        var filed = await (
                from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                    on occurrence.VersionId equals version.Id
                where occurrence.CaseId == caseId
                    && occurrence.SemanticRole != DocumentSemanticRole.Image
                    && version.IsCurrent
                    && !version.IsLogicallyRemoved
                    && version.CustodyStatus != DocumentCustodyStatus.Failed
                orderby occurrence.Ordinal
                select new { OccurrenceId = occurrence.Id, version.Sha256, VersionId = version.Id })
            .ToListAsync(cancellationToken);
        return new(
            true,
            [
                .. filed
                    .Where(item => assetsByHash.ContainsKey(item.Sha256.Trim().ToLowerInvariant()))
                    .Select(item => new FiledOriginalReportCandidate(
                        assetsByHash[item.Sha256.Trim().ToLowerInvariant()], item.OccurrenceId, item.VersionId))
            ]);
    }

    Task<OriginalReportRecorded?> IRecogniseOriginalReportStore.RecordRecognisedAsync(
        RecordRecognisedOriginalReport command,
        OriginalReportReading reading,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync<OriginalReportRecorded?>(
            token => RecordRecognisedOnceAsync(command, reading, token),
            cancellationToken);

    private async Task<OriginalReportRecorded?> RecordRecognisedOnceAsync(
        RecordRecognisedOriginalReport command,
        OriginalReportReading reading,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(reading);
        StaffAuthorization.Require(command.Actor, StaffAccessRight.ExecuteSystemWork);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.OperationKey);
        var operationKey = command.OperationKey.Trim();
        var requestHash = CaseOperationReplay.Hash(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            command.CaseId,
            command.IntakeReceiptId,
            command.DocumentOccurrenceId,
            command.DocumentVersionId,
            operationKey
        }));

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, command.CaseId, cancellationToken);
        if (await CaseOperationReplay.FindAsync(
                context,
                command.CaseId,
                operationKey,
                requestHash,
                cancellationToken))
        {
            var replay = await context.CaseWorkflowEvents.AsNoTracking()
                .SingleAsync(
                    item => item.CaseId == command.CaseId
                        && item.OperationKey == operationKey,
                    cancellationToken);
            return JsonSerializer.Deserialize<OriginalReportRecorded>(replay.ResultJson!)
                ?? throw new InvalidDataException(
                    "The original-report operation result is invalid.");
        }

        // Everything the recognition was decided on is read again here: a
        // Case that no longer awaits its report, or a document that changed,
        // records nothing.
        var authority = await CaseMutationGuard.LoadAsync(context, command.CaseId, cancellationToken);
        if (authority?.Workflow is not { } workflow
            || !await AwaitsRecognitionAsync(context, workflow, cancellationToken))
        {
            return null;
        }

        var occurrence = await context.Set<DocumentOccurrenceEntity>()
            .SingleOrDefaultAsync(
                item => item.CaseId == command.CaseId
                    && item.Id == command.DocumentOccurrenceId,
                cancellationToken);
        var version = occurrence is null
            ? null
            : await context.Set<DocumentVersionEntity>()
                .SingleAsync(item => item.Id == occurrence.VersionId, cancellationToken);
        if (occurrence is null
            || version is null
            || !version.IsCurrent
            || version.IsLogicallyRemoved
            || version.Id != command.DocumentVersionId
            || version.CustodyStatus == DocumentCustodyStatus.Failed
            || occurrence.SemanticRole == DocumentSemanticRole.Image)
        {
            return null;
        }

        var now = timeProvider.GetUtcNow();
        if (authority.SystemWorkYields(now))
        {
            throw new IntakeDependencyUnavailableException(
                "Original report recognition is waiting for the Case editor.");
        }

        var result = await RecordOriginalReportAsync(
            context, workflow, occurrence, version, command.Actor, operationKey, requestHash,
            reading, "original-report-recognition-v1", OriginalReportHistoryLine(version), now, cancellationToken);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            // The Case changed between the read above and this save: an editor
            // claimed it or another writer advanced it. Nothing was recorded.
            throw new IntakeDependencyUnavailableException(
                "The Case changed while its original report was recognised.", exception);
        }
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    Task ISetDocumentTypeStore.SetDocumentTypeAsync(
        SetDocumentTypeCommand command,
        OriginalReportReading? reading,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => SetDocumentTypeOnceAsync(command, reading, token),
            cancellationToken);

    /// <summary>
    /// A document's type changed on Mark as original report's path: the
    /// workflow lock, the replay by operation key, the Case's guards, the
    /// version and the timeline row. A change to Audit report is Mark's own
    /// recording; a change to or from Image saves as a tag does, so a current
    /// report whose images it changes goes stale.
    /// </summary>
    private async Task SetDocumentTypeOnceAsync(
        SetDocumentTypeCommand command,
        OriginalReportReading? reading,
        CancellationToken cancellationToken)
    {
        DocumentTypePolicy.Validate(command);
        var operationKey = command.OperationKey.Trim();
        var reason = command.Reason.Trim();
        var requestHash = CaseOperationReplay.Hash(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            command.CaseId,
            command.OccurrenceId,
            command.VersionId,
            newRole = command.NewRole.ToString(),
            reason,
            command.ExpectedCaseVersion,
            actorKind = command.Actor.Kind.ToString(),
            actorSubjectId = command.Actor.SubjectId,
            actorRoles = command.Actor.Roles.OrderBy(role => role).Select(role => role.ToString()).ToArray(),
            operationKey,
            command.EditLeaseToken
        }));

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, command.CaseId, cancellationToken);
        // Answered before any refusal: once applied, the type this key set is
        // the type the document has, which a first submission would refuse.
        if (await CaseOperationReplay.FindAsync(
                context,
                command.CaseId,
                operationKey,
                requestHash,
                cancellationToken))
        {
            return;
        }

        var workflow = await RequireWorkflowAsync(context, command.CaseId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.Require(
            workflow,
            command.Actor,
            command.ExpectedCaseVersion,
            command.EditLeaseToken,
            now);
        var occurrence = await RequireOccurrenceAsync(
            context, command.CaseId, command.OccurrenceId, cancellationToken);
        var version = await context.Set<DocumentVersionEntity>()
            .SingleAsync(item => item.Id == occurrence.VersionId, cancellationToken);
        if (!version.IsCurrent || version.IsLogicallyRemoved || version.Id != command.VersionId)
        {
            throw new InvalidOperationException(
                "The document occurrence is unavailable.");
        }
        DocumentTypePolicy.RequireChange(occurrence.SemanticRole, command.NewRole, version.MediaType);

        if (command.NewRole == DocumentSemanticRole.AuditReport)
        {
            OriginalReportPolicy.RequireEligible(
                CaseTypeCodes.Parse(workflow.Case.Type),
                PrincipalAuditWorkflowPolicy.Parse(workflow.Case.AuditWorkflow),
                LifecycleStateOf(workflow),
                occurrence.SemanticRole);
            if (await CurrentAuditReports(context, command.CaseId).AnyAsync(cancellationToken))
            {
                throw new InvalidOperationException(
                    "A different document is already marked as the original report.");
            }

            await RecordOriginalReportAsync(
                context, workflow, occurrence, version, command.Actor, operationKey, requestHash,
                reading, DocumentTypePolicyVersion, reason, now, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        // Only Image is read by the report's image set, so only a change to or
        // from it reads that set before and after.
        var reportImagesBefore = occurrence.SemanticRole == DocumentSemanticRole.Image
            || command.NewRole == DocumentSemanticRole.Image
                ? await EfCaseAssetPreparationStore.LoadCurrentAsync(context, command.CaseId, cancellationToken)
                : null;
        var beforeVersion = workflow.Version;
        var beforeRole = occurrence.SemanticRole;
        occurrence.SemanticRole = command.NewRole;
        CaseMutationGuard.Complete(workflow);
        CaseMutationHistory.Add(
            context,
            workflow,
            command.Actor,
            operationKey,
            reason,
            DocumentTypeSetEventKind,
            requestHash,
            beforeVersion,
            workflow.Version,
            JsonSerializer.Serialize(new { occurrence.Id, SemanticRole = beforeRole.ToString() }),
            JsonSerializer.Serialize(new { occurrence.Id, SemanticRole = occurrence.SemanticRole.ToString() }),
            DocumentTypePolicyVersion,
            now);
        if (command.NewRole == DocumentSemanticRole.Image
            && version.CustodyStatus == DocumentCustodyStatus.Confirmed
            && !workflow.Case.ImagesComplete)
        {
            // The completion is its own Case change, after the type's, so
            // each history row has its own version.
            var completionBeforeVersion = workflow.Version;
            CaseMutationGuard.Advance(workflow);
            await CompleteAddedImageIfNeededAsync(
                context,
                workflow,
                command.Actor,
                operationKey,
                $"{version.FileName} changed to Image completed the Case's images.",
                completionBeforeVersion,
                now,
                cancellationToken);
        }
        // A Garage authorisation and invoice Audit's Repair invoice decides
        // whether its report is the initial one, so a change to or from that
        // type stales the report as a new file would.
        if ((beforeRole == DocumentSemanticRole.RepairInvoice
                || command.NewRole == DocumentSemanticRole.RepairInvoice)
            && CaseGarage.Applies(workflow.Case))
        {
            await EfCaseReportGenerationStore.MarkStaleAsync(
                context, command.CaseId, CaseReportStaleReasons.SourceDocumentsChanged, now, cancellationToken);
        }
        if (reportImagesBefore is null)
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        else
        {
            await SaveStalingChangedReportImagesAsync(
                context, command.CaseId, reportImagesBefore, now, cancellationToken);
        }
        // The move is its own Case change, after the type's.
        if (EndsGarageWait(command.NewRole)
            && await EfCaseWorkflowStore.EndGarageWaitAsync(
                context, workflow, command.Actor, null, now, cancellationToken))
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Records what a newly recognised Audatex estimate states on the Case it
    /// is filed on (<see cref="IEstimateRecognitionCandidates.RecordReadingAsync"/>),
    /// as system work that leaves whoever is editing their lease: the type
    /// its header gives each of its files there that nobody typed
    /// (<see cref="FiledEstimateTypePolicy"/>), and the Case's empty mileage,
    /// on one history line, and its empty VIN, on the line every
    /// filled VIN records. A Garage authorisation and invoice Audit
    /// the new type ends the wait of is moved by the Worker's garage sweep,
    /// as for every route but staff's own acts. The operation is the
    /// version's, so it records once.
    /// </summary>
    internal static async Task RecordEstimateReadingOnceAsync(
        IDbContextFactory<PegasusDbContext> dbContextFactory,
        TimeProvider timeProvider,
        EstimateRecognitionCandidate candidate,
        FiledEstimateReading reading,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(reading);
        var actor = ActionActor.SystemWorker(RecogniseFiledEstimates.ActorId);
        var operationKey = $"estimate-read:{candidate.VersionId:N}";
        var requestHash = CaseOperationReplay.Hash(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            candidate.CaseId,
            candidate.VersionId,
            operationKey
        }));

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, candidate.CaseId, cancellationToken);
        if (await CaseOperationReplay.FindAsync(
                context, candidate.CaseId, operationKey, requestHash, cancellationToken))
        {
            return;
        }

        // A closed or archived Case, and a Triage Case, are not changed.
        var authority = await CaseMutationGuard.LoadAsync(context, candidate.CaseId, cancellationToken);
        if (authority?.Workflow is not { } workflow
            || workflow.ArchivedAtUtc is not null
            || CaseLifecycleRules.IsTerminal(LifecycleStateOf(workflow)))
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        if (authority.SystemWorkYields(now))
        {
            throw new IntakeDependencyUnavailableException(
                "Estimate recognition is waiting for the Case editor.");
        }

        var version = await context.Set<DocumentVersionEntity>()
            .SingleOrDefaultAsync(item => item.Id == candidate.VersionId, cancellationToken);
        if (version is not { IsCurrent: true, IsLogicallyRemoved: false, CustodyStatus: DocumentCustodyStatus.Confirmed })
        {
            return;
        }

        var beforeVersion = workflow.Version;
        var retyped = new List<(Guid Id, DocumentSemanticRole Before)>();
        if (reading.HeaderType is { } headerType)
        {
            var caseKey = candidate.CaseId.ToString("D");
            var occurrences = await context.Set<DocumentOccurrenceEntity>()
                .Where(item => item.CaseId == candidate.CaseId && item.VersionId == version.Id)
                .OrderBy(item => item.Ordinal)
                .ToListAsync(cancellationToken);
            foreach (var occurrence in occurrences.Where(item => item.SemanticRole != headerType))
            {
                // A Change type by staff or the Automation Actor names the
                // occurrence in its history row.
                var occurrenceKey = occurrence.Id.ToString("D");
                var typeChanged = await context.ActionHistory.AnyAsync(
                    item => item.AggregateType == "case"
                        && item.AggregateId == caseKey
                        && item.EventKind == DocumentTypeSetEventKind
                        && item.AfterJson != null
                        && item.AfterJson.Contains(occurrenceKey),
                    cancellationToken);
                if (FiledEstimateTypePolicy.MayType(
                        occurrence.Source, occurrence.SemanticRole, occurrence.SourceOccurrenceIdentity, typeChanged))
                {
                    retyped.Add((occurrence.Id, occurrence.SemanticRole));
                    occurrence.SemanticRole = headerType;
                }
            }
        }

        var workId = await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
        var filled = await FillMileageAsync(
            context, workflow, workId, reading.Mileage,
            snapshot => OriginalReportPrefillWriter.FillMileage(
                snapshot, reading.Mileage, reading.MileageUnit, version.Id.ToString("D"), version.FileName,
                FiledEstimateReading.MileagePolicyKey, FiledEstimateReading.MileagePolicyVersion),
            now, cancellationToken);
        if (retyped.Count > 0 || filled.Count > 0)
        {
            CaseMutationGuard.Advance(workflow);
            CaseMutationHistory.Add(
                context,
                workflow,
                actor,
                operationKey,
                FiledEstimateReading.HistoryLine(version.FileName),
                EstimateReadEventKind,
                requestHash,
                beforeVersion,
                workflow.Version,
                JsonSerializer.Serialize(new
                {
                    Documents = retyped.Select(item => new { item.Id, SemanticRole = item.Before.ToString() }),
                    Fields = filled.ToDictionary(item => item.Key, _ => (string?)null)
                }),
                JsonSerializer.Serialize(new
                {
                    Documents = retyped.Select(item => new { item.Id, SemanticRole = reading.HeaderType.ToString() }),
                    Fields = filled
                }),
                "filed-estimate-reading-v1",
                now);
            // A Save prepared before the fill keeps the mileage it filled
            // (EfVehicleLookupWorkStore.FilledCaseDataSinceAsync).
            context.CaseWorkflowEvents.Local.Single(item =>
                item.CaseId == workflow.CaseId
                && item.OperationKey == operationKey).ResultJson = JsonSerializer.Serialize(new
                {
                    Facts = filled.Keys.ToArray()
                });
        }

        await GlassVinFillWriter.ApplyAsync(
            context, workflow, workId, reading.Vin, $"{operationKey}:vin", GlassVinFillWriter.EstimateReason,
            now, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>The two types whose filing can end a Garage authorisation and invoice Audit's wait.</summary>
    private static bool EndsGarageWait(DocumentSemanticRole role) =>
        role is DocumentSemanticRole.ExternalEstimate or DocumentSemanticRole.RepairInvoice;

    /// <summary>The history line a Mark and a recognition write.</summary>
    private static string OriginalReportHistoryLine(DocumentVersionEntity version) =>
        $"Original report: {version.FileName}";

    /// <summary>
    /// Records <paramref name="occurrence"/> as the Case's original report —
    /// the one body a staff Mark, a recognition and a change of type to Audit
    /// report share: the role, the Original report cells, the empty Case
    /// mileage and the Inspection date filled from its own reading, the Case version and the history
    /// line, which a change of type gives as the reason typed for it.
    /// </summary>
    private static async Task<OriginalReportRecorded> RecordOriginalReportAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        DocumentOccurrenceEntity occurrence,
        DocumentVersionEntity version,
        ActionActor actor,
        string operationKey,
        string requestHash,
        OriginalReportReading? reading,
        string policyVersion,
        string historyLine,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var beforeVersion = workflow.Version;
        var beforeRole = occurrence.SemanticRole;
        occurrence.SemanticRole = DocumentSemanticRole.AuditReport;
        // The marked document fills the Original report cells staff have not
        // confirmed (v28 P51). A reading of any other bytes fills nothing from
        // the report.
        var workId = await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
        var markedReading = reading is not null
            && string.Equals(reading.Sha256, version.Sha256, StringComparison.OrdinalIgnoreCase)
                ? reading
                : null;
        var filled = (await OriginalReportPrefillWriter.ApplyAsync(
                context,
                workId,
                markedReading,
                workflow.Case.StandaloneAuditAssessment is { } verdict ? AuditAssessmentCode.Parse(verdict) : null,
                now,
                cancellationToken))
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        // The history lists the mileage it filled beside the cells, empty before.
        foreach (var (fieldName, value) in await FillReportMileageAsync(
                     context, workflow, workId, version, markedReading, now, cancellationToken))
        {
            filled[fieldName] = (null, value);
        }
        // The report's date is the Audit's Inspection date. A generated report
        // prints it, so one made before this date no longer stands.
        var inspected = await FillReportInspectionDateAsync(
            context, workId, version, markedReading, cancellationToken);
        if (inspected is { } dated)
        {
            filled[CaseDataFieldNames.InspectionDate] = dated;
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context,
                workflow.CaseId,
                workId,
                CaseReportStaleReasons.AssessmentFactsChanged,
                now,
                cancellationToken);
            // A Principal that requires an Inspection date before Review may
            // have been waiting for this one: re-check a Not ready Case once
            // the date has landed. The standard never reads the date here.
            if (workId == workflow.CaseId
                && workflow.State == nameof(CaseLifecycleState.NotReady)
                && (await CaseReviewGate.ReadAsync(context, workflow.Case.PrincipalId, cancellationToken))
                    .Principal is { RequireInspectionDate: true })
            {
                var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                    .SingleAsync(item => item.WorkId == workId, cancellationToken);
                await CaseInstructionCompleteness.ApplyReadinessAsync(
                    context, workflow, snapshot, now, cancellationToken);
            }
        }
        // A Mark by staff or the Automation Actor is made under the lease and
        // ends it; a recognition is system work and leaves whoever is editing
        // their lease.
        if (actor.Kind != ActorKind.SystemWorker)
        {
            CaseMutationGuard.Complete(workflow);
        }
        else
        {
            CaseMutationGuard.Advance(workflow);
        }
        var result = new OriginalReportRecorded(
            workflow.CaseId,
            occurrence.Id,
            version.FileName,
            workflow.Version,
            inspected?.Before);
        CaseMutationHistory.Add(
            context,
            workflow,
            actor,
            operationKey,
            historyLine,
            OriginalReportRecordedEventKind,
            requestHash,
            beforeVersion,
            workflow.Version,
            JsonSerializer.Serialize(new
            {
                occurrence.Id,
                SemanticRole = beforeRole.ToString(),
                Fields = filled.ToDictionary(item => item.Key, item => item.Value.Before)
            }),
            JsonSerializer.Serialize(new
            {
                occurrence.Id,
                SemanticRole = occurrence.SemanticRole.ToString(),
                Fields = filled.ToDictionary(item => item.Key, item => (string?)item.Value.After)
            }),
            policyVersion,
            now);
        context.CaseWorkflowEvents.Local.Single(item =>
            item.CaseId == workflow.CaseId
            && item.OperationKey == operationKey).ResultJson = JsonSerializer.Serialize(new
            {
                result.CaseId,
                result.DocumentOccurrenceId,
                result.FileName,
                result.CaseVersion,
                result.ReplacedInspectionDate,
                // That it filled the Inspection date, an empty one included,
                // which a save prepared before it did not change
                // (EfVehicleLookupWorkStore.FilledCaseDataSinceAsync).
                Facts = inspected is null ? null : new[] { CaseDataFieldNames.InspectionDate }
            });
        return result;
    }

    /// <summary>
    /// Gives the work the recorded report's date as its Inspection date
    /// (<see cref="OriginalReportPrefillWriter.FillInspectionDate"/>).
    /// </summary>
    private static async Task<(string? Before, string After)?> FillReportInspectionDateAsync(
        PegasusDbContext context,
        Guid workId,
        DocumentVersionEntity version,
        OriginalReportReading? reading,
        CancellationToken cancellationToken)
    {
        if (OriginalReportPrefillPolicy.InspectionDate(reading) is null)
        {
            return null;
        }

        // Tracked, so the field the fill adds or changes is saved with the rest.
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken);
        return snapshot is null
            ? null
            : OriginalReportPrefillWriter.FillInspectionDate(
                snapshot, reading, version.Id.ToString("D"), version.FileName);
    }

    /// <summary>
    /// Fills the work's empty mileage from the mileage the recorded report
    /// states, and returns the fields filled. A Not ready Case whose own
    /// work it filled has its readiness re-checked, as a lookup's mileage does:
    /// the mileage was empty before, so the Case moves to Review by
    /// itself when nothing else is missing. Only a Not ready Case is
    /// re-checked, so a Case past it is never sent back.
    /// </summary>
    private static Task<Dictionary<string, string>> FillReportMileageAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        DocumentVersionEntity version,
        OriginalReportReading? reading,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        FillMileageAsync(
            context, workflow, workId, reading?.Mileage,
            snapshot => OriginalReportPrefillWriter.FillMileage(
                snapshot, reading, version.Id.ToString("D"), version.FileName),
            now, cancellationToken);

    /// <summary>
    /// The fill <paramref name="fill"/> makes on the work's snapshot when the
    /// document states a <paramref name="reading"/>, with the Not ready
    /// re-check <see cref="FillReportMileageAsync"/> describes.
    /// </summary>
    private static async Task<Dictionary<string, string>> FillMileageAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        long? reading,
        Func<CaseDataSnapshotEntity, Dictionary<string, string>> fill,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (reading is null)
        {
            return new Dictionary<string, string>();
        }

        // Tracked, so the fields the fill adds join it.
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken);
        if (snapshot is null)
        {
            return new Dictionary<string, string>();
        }

        var filled = fill(snapshot);
        if (filled.Count > 0
            && workId == workflow.CaseId
            && workflow.State == nameof(CaseLifecycleState.NotReady))
        {
            // The mileage is a required instruction item as well.
            CaseInstructionCompleteness.CompleteIfPresent(snapshot);
            await CaseInstructionCompleteness.ApplyReadinessAsync(
                context, workflow, snapshot, now, cancellationToken);
        }

        return filled;
    }

    /// <summary>The Case's current, not removed document with the Audit report role.</summary>
    internal static IQueryable<DocumentOccurrenceEntity> CurrentAuditReports(PegasusDbContext context, Guid caseId) =>
        from item in context.Set<DocumentOccurrenceEntity>()
        join itemVersion in context.Set<DocumentVersionEntity>()
            on item.VersionId equals itemVersion.Id
        where item.CaseId == caseId
            && item.SemanticRole == DocumentSemanticRole.AuditReport
            && itemVersion.IsCurrent
            && !itemVersion.IsLogicallyRemoved
        select item;

    private static async Task<bool> AwaitsRecognitionAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        CancellationToken cancellationToken) =>
        OriginalReportPolicy.AwaitsRecognition(
            CaseTypeCodes.Parse(workflow.Case.Type),
            PrincipalAuditWorkflowPolicy.Parse(workflow.Case.AuditWorkflow),
            LifecycleStateOf(workflow),
            workflow.ArchivedAtUtc is not null,
            workflow.Case.StandaloneAuditEvidenceId,
            await CurrentAuditReports(context, workflow.CaseId).AnyAsync(cancellationToken));

    private static CaseLifecycleState LifecycleStateOf(CaseWorkflowEntity workflow) =>
        Enum.TryParse<CaseLifecycleState>(workflow.State, out var parsedState)
            && Enum.IsDefined(parsedState)
                ? parsedState
                : throw new InvalidDataException(
                    $"Case '{workflow.CaseId}' has an unrecognized lifecycle state.");

    /// <summary>
    /// Puts the removal on the case's Notes tab, in the same transaction, so a
    /// file is never removed without the note or noted without the removal.
    /// </summary>
    /// <remarks>
    /// <c>CaseWorkflowEvents</c>, not <c>CaseHistory</c>. Only the former is
    /// read by anything operator-facing; a row written to the latter persists,
    /// reports success and leaves the timeline empty — which is exactly how the
    /// Release 22 note defect reached production. The neighbouring
    /// <c>custody_confirmed</c> writes model the wrong table and are invisible
    /// today; do not copy them.
    ///
    /// The removal reason is the note body — it is already required, already
    /// bounded at 500, and already the thing a person typed to explain
    /// themselves.
    ///
    /// The actor is the member of staff who pressed the control, not a system
    /// identity. "Created by the system" describes who writes the note, not who
    /// acted; every other staff mutation on this timeline records the staff
    /// actor.
    ///
    /// <c>(CaseId, AfterVersion)</c> is unique, so the note must carry a
    /// version some mutation has claimed. It carries the one
    /// <see cref="CaseMutationGuard.Complete"/> just claimed, which nothing else
    /// takes — a version-neutral note would collide on a second removal.
    /// </remarks>
    private static void AddRemovalNote(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        LogicallyRemoveDocumentCommand command,
        long beforeVersion,
        DateTimeOffset occurredAtUtc) =>
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Workflow = workflow,
            EventType = "case_document_removed",
            OperationKey = command.OperationKey,
            RequestHash = command.OperationKey,
            ActorKind = command.Actor.Kind.ToString(),
            ViaConnector = command.Actor.ViaConnector,
            ActorSubjectId = command.Actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(command.Actor.Roles.OrderBy(role => role)),
            Reason = command.Reason.Trim(),
            OccurredAtUtc = occurredAtUtc,
            BeforeVersion = beforeVersion,
            AfterVersion = workflow.Version
        });

    async Task ITagCaseImage.ExecuteAsync(
        TagCaseImageCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateActor(command.Actor);
        var operationKey = ValidateOperationKey(command.OperationKey);

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var occurrence = await RequireOccurrenceAsync(
            context, command.CaseId, command.OccurrenceId, cancellationToken);
        var tag = await context.Set<ImageTagEntity>()
            .SingleOrDefaultAsync(value => value.Id == command.TagId, cancellationToken)
            ?? throw new InvalidOperationException("The image tag is unavailable.");
        var assignment = await context.Set<DocumentOccurrenceTagEntity>()
            .SingleOrDefaultAsync(
                value => value.OccurrenceId == occurrence.Id && value.TagId == tag.Id,
                cancellationToken);
        var history = await FindDocumentHistoryAsync(context, operationKey, cancellationToken);
        var afterJson = DocumentActionHistory.Serialize(
            new ImageTagHistoryValue(occurrence.Id, tag.Id, tag.Name));
        // A replay asserts the audited action, not the current state: a tag is
        // reversible, so the same key can be resubmitted after the tag has
        // legitimately come off again. It is answered before the taggable-image
        // rule for the same reason the untag path does: the image may since
        // have been superseded or removed, which does not unmake the action
        // this key already recorded.
        if (history is not null)
        {
            DocumentActionHistory.RequireExactReplay(
                history,
                "case_document",
                command.CaseId.ToString("D"),
                ImageTaggedEventKind,
                command.Actor,
                reason: null,
                afterJson);
            return;
        }
        // Only a first submission puts a tag on, so only it has to hold the
        // rule about which images may carry one.
        await RequireTaggableImageAsync(context, occurrence, cancellationToken);
        if (assignment is not null)
        {
            throw new InvalidOperationException("This image already carries that tag.");
        }

        var workflow = await RequireWorkflowAsync(context, command.CaseId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.Require(
            workflow,
            command.Actor,
            command.ExpectedCaseVersion,
            command.EditLeaseToken,
            now);
        var reportImagesBefore = await EfCaseAssetPreparationStore.LoadCurrentAsync(
            context, command.CaseId, cancellationToken);
        context.Set<DocumentOccurrenceTagEntity>().Add(new()
        {
            OccurrenceId = occurrence.Id,
            TagId = tag.Id,
            AppliedByKind = command.Actor.Kind.ToString(),
            AppliedBySubjectId = command.Actor.SubjectId,
            AppliedAtUtc = now,
            OperationKey = operationKey
        });
        if (ImageTagVocabulary.TakesImageOutOfReport(tag.Id) && occurrence.InReport)
        {
            // The tag took the image out, so the Case history says so, as
            // it does when staff take one out. The line has a key of its
            // own: the tag's replay finds its one line by the command's key.
            SetInReport(occurrence, inReport: false, command.Actor, now);
            context.ActionHistory.Add(DocumentActionHistory.Succeeded(
                "case_document",
                command.CaseId.ToString("D"),
                ImageOutOfReportEventKind,
                command.Actor,
                now,
                $"out-of-report:{CaseOperationReplay.Hash(operationKey)}",
                afterJson: DocumentActionHistory.Serialize(
                    new ImageInReportHistoryValue(occurrence.Id, InReport: false))));
        }
        context.ActionHistory.Add(DocumentActionHistory.Succeeded(
            "case_document",
            command.CaseId.ToString("D"),
            ImageTaggedEventKind,
            command.Actor,
            now,
            operationKey,
            afterJson: afterJson));
        CaseMutationGuard.Complete(workflow);
        await SaveStalingChangedReportImagesAsync(
            context, command.CaseId, reportImagesBefore, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    async Task IUntagCaseImage.ExecuteAsync(
        UntagCaseImageCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateActor(command.Actor);
        var operationKey = ValidateOperationKey(command.OperationKey);

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var occurrence = await RequireOccurrenceAsync(
            context, command.CaseId, command.OccurrenceId, cancellationToken);
        var tag = await context.Set<ImageTagEntity>()
            .SingleOrDefaultAsync(value => value.Id == command.TagId, cancellationToken)
            ?? throw new InvalidOperationException("The image tag is unavailable.");
        var assignment = await context.Set<DocumentOccurrenceTagEntity>()
            .SingleOrDefaultAsync(
                value => value.OccurrenceId == occurrence.Id && value.TagId == tag.Id,
                cancellationToken);
        var history = await FindDocumentHistoryAsync(context, operationKey, cancellationToken);
        var afterJson = DocumentActionHistory.Serialize(
            new ImageTagHistoryValue(occurrence.Id, tag.Id, tag.Name));
        if (history is not null)
        {
            DocumentActionHistory.RequireExactReplay(
                history,
                "case_document",
                command.CaseId.ToString("D"),
                ImageUntaggedEventKind,
                command.Actor,
                reason: null,
                afterJson);
            return;
        }
        if (assignment is null)
        {
            throw new InvalidOperationException("This image does not carry that tag.");
        }

        var workflow = await RequireWorkflowAsync(context, command.CaseId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.Require(
            workflow,
            command.Actor,
            command.ExpectedCaseVersion,
            command.EditLeaseToken,
            now);
        var reportImagesBefore = await EfCaseAssetPreparationStore.LoadCurrentAsync(
            context, command.CaseId, cancellationToken);
        context.Set<DocumentOccurrenceTagEntity>().Remove(assignment);
        context.ActionHistory.Add(DocumentActionHistory.Succeeded(
            "case_document",
            command.CaseId.ToString("D"),
            ImageUntaggedEventKind,
            command.Actor,
            now,
            operationKey,
            afterJson: afterJson));
        CaseMutationGuard.Complete(workflow);
        await SaveStalingChangedReportImagesAsync(
            context, command.CaseId, reportImagesBefore, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Puts one image in the report or takes it out, at once (operator, 26
    /// September 2026): the flag, the image's preparation version, one history
    /// line and the Case version, under the same guards and replay rule as a
    /// tag. An image put back in follows the images already ordered.
    /// </summary>
    async Task ISetCaseImageInReport.ExecuteAsync(
        SetCaseImageInReportCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateActor(command.Actor);
        var operationKey = ValidateOperationKey(command.OperationKey);
        var eventKind = command.InReport ? ImageInReportEventKind : ImageOutOfReportEventKind;
        var afterJson = DocumentActionHistory.Serialize(
            new ImageInReportHistoryValue(command.OccurrenceId, command.InReport));

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        if (await FindDocumentHistoryAsync(context, operationKey, cancellationToken) is { } history)
        {
            DocumentActionHistory.RequireExactReplay(
                history,
                "case_document",
                command.CaseId.ToString("D"),
                eventKind,
                command.Actor,
                reason: null,
                afterJson);
            return;
        }

        var occurrence = await RequireOccurrenceAsync(
            context, command.CaseId, command.OccurrenceId, cancellationToken);
        await RequireTaggableImageAsync(context, occurrence, cancellationToken);
        if (occurrence.InReport == command.InReport)
        {
            throw new InvalidOperationException(command.InReport
                ? "This image is already in the report."
                : "This image is already out of the report.");
        }

        var workflow = await RequireWorkflowAsync(context, command.CaseId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.Require(
            workflow,
            command.Actor,
            command.ExpectedCaseVersion,
            command.EditLeaseToken,
            now);
        var reportImagesBefore = await EfCaseAssetPreparationStore.LoadCurrentAsync(
            context, command.CaseId, cancellationToken);
        SetInReport(occurrence, command.InReport, command.Actor, now);
        context.ActionHistory.Add(DocumentActionHistory.Succeeded(
            "case_document",
            command.CaseId.ToString("D"),
            eventKind,
            command.Actor,
            now,
            operationKey,
            afterJson: afterJson));
        CaseMutationGuard.Complete(workflow);
        await SaveStalingChangedReportImagesAsync(
            context, command.CaseId, reportImagesBefore, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Writes whether the report uses an image. Out of the report it keeps no
    /// order and no page of its own; its preparation version moves, so a
    /// Case save staged against the old state is refused.
    /// </summary>
    private static void SetInReport(
        DocumentOccurrenceEntity occurrence,
        bool inReport,
        ActionActor actor,
        DateTimeOffset now)
    {
        occurrence.InReport = inReport;
        occurrence.SupportingOrder = null;
        if (!inReport)
        {
            occurrence.PreparationFullPage = false;
        }
        occurrence.PreparationVersion = checked(occurrence.PreparationVersion + 1);
        occurrence.PreparedBy = $"{actor.Kind}:{actor.SubjectId}";
        occurrence.PreparedAtUtc = now;
    }

    /// <summary>
    /// Saves this command's writes and, when they change the images the report
    /// uses or how one prints, marks the current generation stale in the same
    /// transaction: tags and In report decide them (operator, 26 September 2026).
    /// </summary>
    private static async Task SaveStalingChangedReportImagesAsync(
        PegasusDbContext context,
        Guid caseId,
        IReadOnlyList<CaseAssetPreparation> reportImagesBefore,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await context.SaveChangesAsync(cancellationToken);
        var reportImagesAfter = await EfCaseAssetPreparationStore.LoadCurrentAsync(
            context, caseId, cancellationToken);
        if (CaseReportFreshness.ClassifyImages(reportImagesBefore, reportImagesAfter).IsStale)
        {
            await EfCaseReportGenerationStore.MarkStaleAsync(
                context, caseId, CaseReportStaleReasons.ImagePreparationChanged, now, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Adds an operator's own word to the shared vocabulary. The vocabulary is
    /// global, so this takes no case and no lease - only the casework right, a
    /// name nothing else already uses, and an operation key that makes a
    /// resubmitted form return the tag it already created.
    /// </summary>
    async Task<CreateImageTagResult> ICreateImageTag.ExecuteAsync(
        CreateImageTagCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateActor(command.Actor);
        var operationKey = ValidateOperationKey(command.OperationKey);
        var name = ImageTagVocabulary.Normalize(command.Name);
        var normalizedName = ImageTagVocabulary.NormalizeKey(name);

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var replay = await context.Set<ImageTagEntity>()
            .SingleOrDefaultAsync(
                value => value.CreateOperationKey == operationKey, cancellationToken);
        if (replay is not null)
        {
            if (!string.Equals(replay.NormalizedName, normalizedName, StringComparison.Ordinal)
                || !string.Equals(replay.Colour, command.Colour.ToString(), StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The image tag operation key was reused with a different name or colour.");
            }

            return new(EfImageTagVocabularyReader.ToImageTag(replay), IsReplay: true);
        }
        if (await context.Set<ImageTagEntity>()
                .AnyAsync(value => value.NormalizedName == normalizedName, cancellationToken))
        {
            throw new ImageTagNameInUseException(name);
        }

        var created = new ImageTagEntity
        {
            Id = Guid.NewGuid(),
            Name = name,
            NormalizedName = normalizedName,
            Colour = command.Colour.ToString(),
            IsBuiltIn = false,
            CreatedAtUtc = timeProvider.GetUtcNow(),
            CreatedBy = command.Actor.SubjectId,
            CreateOperationKey = operationKey,
            Version = 1
        };
        context.Set<ImageTagEntity>().Add(created);
        context.ActionHistory.Add(DocumentActionHistory.Succeeded(
            "image_tag",
            created.Id.ToString("D"),
            "image_tag_created",
            command.Actor,
            created.CreatedAtUtc,
            operationKey,
            afterJson: DocumentActionHistory.Serialize(
                new ImageTagCreatedHistoryValue(created.Id, created.Name, created.Colour))));
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsDuplicateKeyFailure(exception))
        {
            // The AnyAsync check above is not itself transactional: a concurrent create with the
            // same normalized name can still land between it and this insert. IX_ImageTags_NormalizedName
            // is the actual guard, so its violation is the same refusal the pre-check reports.
            throw new ImageTagNameInUseException(name);
        }
        EfImageTagVocabularyReader.EvictVocabulary(cache);
        return new(EfImageTagVocabularyReader.ToImageTag(created), IsReplay: false);
    }

    private static bool IsDuplicateKeyFailure(Exception exception) => exception switch
    {
        SqlException { Number: 2601 or 2627 } => true,
        DbUpdateException { InnerException: { } innerException } =>
            IsDuplicateKeyFailure(innerException),
        _ => false
    };

    private static async Task<DocumentOccurrenceEntity> RequireOccurrenceAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid occurrenceId,
        CancellationToken cancellationToken) =>
        await context.Set<DocumentOccurrenceEntity>()
            .SingleOrDefaultAsync(
                value => value.CaseId == caseId && value.Id == occurrenceId,
                cancellationToken)
        ?? throw new InvalidOperationException("The document occurrence is unavailable.");

    /// <summary>
    /// The occurrence a tag may be put on: a custody-confirmed, current,
    /// unremoved JPEG or PNG image of this case - the same set the operator's
    /// Images tab draws.
    /// </summary>
    private static async Task RequireTaggableImageAsync(
        PegasusDbContext context,
        DocumentOccurrenceEntity occurrence,
        CancellationToken cancellationToken)
    {
        var version = await context.Set<DocumentVersionEntity>()
            .SingleAsync(value => value.Id == occurrence.VersionId, cancellationToken);
        if (occurrence.SemanticRole != DocumentSemanticRole.Image
            || version.CustodyStatus != DocumentCustodyStatus.Confirmed
            || !version.IsCurrent
            || version.IsLogicallyRemoved
            || !IsSupportedImageMediaType(version.MediaType))
        {
            throw new InvalidOperationException(
                "Only a custody-confirmed current JPEG or PNG image may be tagged.");
        }
    }

    private static async Task<CaseWorkflowEntity> RequireWorkflowAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        return await context.CaseWorkflows
            .Include(value => value.Case)
            .SingleOrDefaultAsync(value => value.CaseId == caseId, cancellationToken)
            ?? throw new InvalidOperationException("The case is unavailable.");
    }

    internal static void ValidateAddCommand(AddCaseDocumentCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateActor(command.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.FileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.MediaType);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.SourceOccurrenceIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.OperationKey);
        if (command.Content.IsEmpty)
        {
            throw new ArgumentException("Document content is required.", nameof(command));
        }
        if (command.SemanticRole == DocumentSemanticRole.Image
            && !IsSupportedImageMediaType(command.MediaType.Trim()))
        {
            throw new InvalidOperationException("Only a JPEG or PNG file may have the Image type.");
        }
    }

    private static void ValidateActor(ActionActor actor) =>
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);

    private static string ValidateOperationKey(string operationKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        var normalized = operationKey.Trim();
        if (normalized.Length > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(operationKey),
                "The operation key cannot exceed 100 characters.");
        }

        return normalized;
    }

    private static Task<ActionHistoryEntity?> FindDocumentHistoryAsync(
        PegasusDbContext context,
        string operationKey,
        CancellationToken cancellationToken) =>
        context.ActionHistory.SingleOrDefaultAsync(
            value => value.AggregateType == "case_document"
                && value.CorrelationId == operationKey,
            cancellationToken);

    /// <summary>
    /// The type an add filed <paramref name="occurrence"/> with. A later change
    /// of type, a Mark, or a filed estimate's reading keeps the type it
    /// replaced in its history, so the first of those for the occurrence
    /// holds it; with none, the type is the one filed. Read on every replayed add, so a replay naming the type a
    /// later change gave the occurrence still conflicts.
    /// </summary>
    private static async Task<DocumentSemanticRole> FiledRoleAsync(
        PegasusDbContext context,
        DocumentOccurrenceEntity occurrence,
        CancellationToken cancellationToken)
    {
        var caseId = occurrence.CaseId.ToString("D");
        var occurrenceId = occurrence.Id.ToString("D");
        var changes = await context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateType == "case"
                && item.AggregateId == caseId
                && (item.EventKind == DocumentTypeSetEventKind
                    || item.EventKind == OriginalReportRecordedEventKind
                    || item.EventKind == EstimateReadEventKind)
                && item.BeforeJson != null
                && item.BeforeJson.Contains(occurrenceId))
            .OrderBy(item => item.OccurredAtUtc)
            .Select(item => item.BeforeJson!)
            .ToListAsync(cancellationToken);
        foreach (var before in changes)
        {
            if (JsonSerializer.Deserialize<RoleHistoryValue>(before) is not { } change)
            {
                continue;
            }

            foreach (var value in change.Documents ?? [change])
            {
                if (value.Id == occurrence.Id
                    && Enum.TryParse<DocumentSemanticRole>(value.SemanticRole, out var filed))
                {
                    return filed;
                }
            }
        }

        return occurrence.SemanticRole;
    }

    internal static void EnsureReplayMatches(
        AddCaseDocumentCommand command,
        DocumentOccurrenceEntity occurrence,
        DocumentSemanticRole filedRole,
        DocumentVersionEntity version,
        string contentHash)
    {
        if (filedRole != command.SemanticRole
            || occurrence.Source != command.Source
            || !string.Equals(occurrence.SourceOccurrenceIdentity, command.SourceOccurrenceIdentity, StringComparison.Ordinal)
            || !string.Equals(version.FileName, GetSafeFileName(command.FileName), StringComparison.Ordinal)
            || !string.Equals(version.MediaType, command.MediaType.Trim(), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(version.Sha256, contentHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The document operation key was reused with different content or metadata.");
        }
    }

    internal static string GetSafeFileName(string fileName)
    {
        var value = Path.GetFileName(fileName.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Any(char.IsControl))
        {
            throw new ArgumentException("The document file name is invalid.", nameof(fileName));
        }

        return value;
    }

    private static bool IsSupportedImageMediaType(string mediaType) =>
        string.Equals(mediaType, "image/jpeg", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mediaType, "image/png", StringComparison.OrdinalIgnoreCase);

    internal static string ComputeSha256(ReadOnlySpan<byte> content) =>
        Convert.ToHexStringLower(SHA256.HashData(content));

    internal static DocumentOccurrence ToOccurrence(DocumentOccurrenceEntity value) => new(
        value.Id,
        value.CaseId,
        value.DocumentId,
        value.VersionId,
        value.SemanticRole,
        value.Source,
        value.SourceOccurrenceIdentity,
        value.RecordedAtUtc,
        [],
        value.Ordinal);

    internal static ManagedDocumentContentAddress Address(
        Guid caseId,
        string caseReference,
        string? caseRootRemoteId,
        DocumentOccurrenceEntity occurrence,
        DocumentVersionEntity version) => new(
        caseId,
        caseReference,
        caseRootRemoteId,
        occurrence.Id,
        occurrence.Ordinal,
        occurrence.DocumentId,
        version.Id,
        version.Version,
        version.FileName,
        version.MediaType,
        version.BoxFileId,
        version.BoxVersionId);

    internal static DocumentVersion ToVersion(DocumentVersionEntity value) => new(
        value.Id,
        value.DocumentId,
        value.Version,
        value.FileName,
        value.MediaType,
        value.ContentLength,
        value.Sha256,
        value.CustodyStatus,
        value.CreatedAtUtc,
        value.CreatedBy,
        value.IsCurrent,
        value.IsLogicallyRemoved,
        value.RemovalReason);

    /// <summary>
    /// The number the Case's next document takes: one past its highest, and
    /// never 1, which is the source the Case was created from.
    /// </summary>
    internal static async Task<int> NextDocumentOrdinalAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var lastOrdinal = await context.Set<CaseDocumentEntity>()
            .Where(value => value.CaseId == caseId)
            .Select(value => (int?)value.Ordinal)
            .MaxAsync(cancellationToken) ?? 1;
        return checked(lastOrdinal + 1);
    }

    internal static async Task<PendingDocumentAdd> PrepareAddAsync(
        PegasusDbContext context,
        IDocumentContentStore contentStore,
        CaseWorkflowEntity workflow,
        AddCaseDocumentCommand command,
        string contentHash,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var staged = await StageAddAsync(
            context, workflow, command, contentHash, now, subfolder: null, newDocumentOrdinal: null, cancellationToken);
        return staged.Written(await contentStore.StoreVersionAsync(
            staged.Address, command.Content, contentHash, cancellationToken));
    }

    /// <summary>
    /// The rows of a document add, tracked and not yet saved, with the address
    /// its bytes go to: <see cref="PrepareAddAsync"/> without the write, for a
    /// caller that files several documents in one transaction and writes
    /// their bytes together. Such a caller numbers its new documents itself
    /// (<paramref name="newDocumentOrdinal"/>), since the next number is read
    /// from what is saved. A document kept in a
    /// <paramref name="subfolder"/> is not one of the Case's own documents,
    /// so it is no source of the report and marks none stale.
    /// </summary>
    internal static async Task<StagedDocumentAdd> StageAddAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        AddCaseDocumentCommand command,
        string contentHash,
        DateTimeOffset now,
        string? subfolder,
        int? newDocumentOrdinal,
        CancellationToken cancellationToken)
    {
        var document = await context.Set<CaseDocumentEntity>()
            .SingleOrDefaultAsync(
                value => value.CaseId == command.CaseId
                    && value.SourceOccurrenceIdentity == command.SourceOccurrenceIdentity,
                cancellationToken);
        if (document is null)
        {
            document = new()
            {
                Id = Guid.NewGuid(),
                CaseId = command.CaseId,
                Ordinal = newDocumentOrdinal
                    ?? await NextDocumentOrdinalAsync(context, command.CaseId, cancellationToken),
                SourceOccurrenceIdentity = command.SourceOccurrenceIdentity,
                CustodySubfolder = subfolder
            };
            context.Add(document);
        }

        var existingVersions = await context.Set<DocumentVersionEntity>()
            .Where(version => version.DocumentId == document.Id)
            .ToListAsync(cancellationToken);
        foreach (var existingVersion in existingVersions)
        {
            existingVersion.IsCurrent = false;
        }

        var version = new DocumentVersionEntity
        {
            Id = Guid.NewGuid(),
            DocumentId = document.Id,
            Version = existingVersions.Count == 0 ? 1 : checked(existingVersions.Max(value => value.Version) + 1),
            FileName = GetSafeFileName(command.FileName),
            MediaType = command.MediaType.Trim(),
            ContentLength = command.Content.Length,
            Sha256 = contentHash,
            CustodyStatus = DocumentCustodyStatus.Confirmed,
            CreatedAtUtc = now,
            CreatedBy = $"{command.Actor.Kind}:{command.Actor.SubjectId}",
            IsCurrent = true
        };
        var occurrence = new DocumentOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CaseId = command.CaseId,
            DocumentId = document.Id,
            VersionId = version.Id,
            Ordinal = document.Ordinal,
            SemanticRole = command.SemanticRole,
            Source = command.Source,
            SourceOccurrenceIdentity = command.SourceOccurrenceIdentity,
            RecordedAtUtc = now,
            OperationKey = command.OperationKey
        };
        context.Add(version);
        context.Add(occurrence);
        if (document.CustodySubfolder is null)
        {
            await EfCaseReportGenerationStore.SourceDocumentChangedAsync(
                context, command.CaseId, command.OperationKey, now, cancellationToken);
        }

        return new(
            occurrence,
            version,
            Address(
                command.CaseId,
                workflow.Case.Reference,
                CaseCustodyFolders.RootOf(workflow.Case, document),
                occurrence,
                version));
    }

    /// <summary>A document add whose rows are staged and whose bytes are not yet written.</summary>
    internal sealed record StagedDocumentAdd(
        DocumentOccurrenceEntity Occurrence,
        DocumentVersionEntity Version,
        ManagedDocumentContentAddress Address)
    {
        /// <summary>Records where the store filed the bytes.</summary>
        public PendingDocumentAdd Written(DocumentContentWriteResult contentWrite)
        {
            ArgumentNullException.ThrowIfNull(contentWrite);
            Version.BoxFileId = contentWrite.RemoteId;
            Version.BoxVersionId = contentWrite.BoxVersionId;
            return new(
                new(ToOccurrence(Occurrence), ToVersion(Version), false),
                Version,
                contentWrite);
        }
    }

    internal sealed record PendingDocumentAdd(
        AddCaseDocumentResult Result,
        DocumentVersionEntity Version,
        DocumentContentWriteResult ContentWrite);

    /// <summary>
    /// Publishes the read-cache copy of a version <see cref="PrepareAddAsync"/>
    /// filed, once the caller's transaction has committed it: the cache row
    /// refers to the version row, so it cannot come earlier. Best effort.
    /// </summary>
    internal static Task PublishAddedAsync(
        IDocumentContentCachePublisher? publisher,
        PendingDocumentAdd pending,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken) =>
        publisher is null
            ? Task.CompletedTask
            : publisher.PublishAsync(
                DocumentContentCacheKey.ForVersion(pending.Version.Id),
                content,
                pending.Version.Sha256,
                cancellationToken);

    private sealed record DocumentDownloadHistoryValue(
        Guid CaseId,
        Guid OccurrenceId,
        Guid VersionId,
        string Sha256);

    /// <summary>
    /// An opened batch: its reads go straight to custody, verified against
    /// each version's hash and length, and its download rows, the audited
    /// download's shape under <see cref="OpenCaseDocumentBatchQuery.ItemOperationKey"/>,
    /// are written together in one save.
    /// </summary>
    private sealed class OpenedDocumentBatch(
        IDbContextFactory<PegasusDbContext> dbContextFactory,
        IDocumentContentStore contentStore,
        TimeProvider timeProvider,
        ActionActor actor,
        string[] itemKeys,
        CaseDocumentMetadata[] metadata,
        ManagedDocumentContentRead[] reads) : ICaseDocumentBatch
    {
        public IReadOnlyList<CaseDocumentMetadata> Metadata => metadata;

        public IReadOnlyList<string> ItemOperationKeys => itemKeys;

        public ValueTask<ReadOnlyMemory<byte>> ReadContentAsync(
            int index,
            CancellationToken cancellationToken) =>
            new(RetainedVersionReads.ReadAsync(
                dbContextFactory,
                reads[index].Address.VersionId,
                () => ManagedVersionBytes.ReadAsync(
                    contentStore, cachedVersions: null, reads[index], cancellationToken).AsTask(),
                cancellationToken));

        public async Task RecordDownloadedAsync(
            IReadOnlyCollection<int> indexes,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(indexes);
            if (indexes.Count == 0)
            {
                return;
            }

            await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var now = timeProvider.GetUtcNow();
            foreach (var index in indexes)
            {
                var item = metadata[index];
                context.ActionHistory.Add(DocumentActionHistory.Succeeded(
                    "case_document",
                    item.VersionId.ToString("D"),
                    "document_downloaded",
                    actor,
                    now,
                    itemKeys[index],
                    afterJson: DocumentActionHistory.Serialize(new DocumentDownloadHistoryValue(
                        item.CaseId,
                        item.OccurrenceId,
                        item.VersionId,
                        item.Sha256))));
            }
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed record ImageTagHistoryValue(
        Guid OccurrenceId,
        Guid TagId,
        string Name);

    private sealed record ImageInReportHistoryValue(
        Guid OccurrenceId,
        bool InReport);

    private sealed record ImageTagCreatedHistoryValue(
        Guid TagId,
        string Name,
        string Colour);

    /// <summary>
    /// The occurrence and type a change of type or a Mark writes as its before
    /// value; a filed estimate's reading writes each it retyped in
    /// <see cref="Documents"/>.
    /// </summary>
    private sealed record RoleHistoryValue(
        Guid Id,
        string? SemanticRole,
        IReadOnlyList<RoleHistoryValue>? Documents = null);
}
