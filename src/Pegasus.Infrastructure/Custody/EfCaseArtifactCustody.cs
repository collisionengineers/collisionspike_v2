using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pegasus.Core.Custody;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.Infrastructure.Custody;

internal sealed class EfCaseArtifactCustody(
    IDbContextFactory<PegasusDbContext> dbContextFactory,
    IDocumentContentStore documentContentStore,
    IIntakeQuarantineArtifactStore quarantineArtifactStore,
    TimeProvider timeProvider,
    BoxContentClient? box = null,
    string? holdingFolderId = null,
    IDocumentContentCachePublisher? cachePublisher = null) : ICaseArtifactCustody, ICaseArtifactCustodyStatus
{
    internal const long MaximumArtifactContentLength = 128L * 1024 * 1024;
    public async Task<CaseArtifactCustodyResult> RetainAsync(
        CaseArtifactCustodyRequest request,
        CancellationToken cancellationToken)
    {
        Validate(request);
        RequireRetainAuthorization(request.Actor);
        await using var staged = new StagedArtifact(
            await StageVerifiedAsync(request.Content, request.ContentLength, request.Sha256, cancellationToken));
        // The caller read these verified bytes from the intake store's own
        // content-addressed copy, so that copy is the pending copy: storing
        // and reading it back again would only find the same blob.
        var retained = request.RetainedStorageKey is { } retainedStorageKey
            ? quarantineArtifactStore.TryAdopt(retainedStorageKey, request.Sha256, request.ContentLength)
            : null;
        if (retained is null)
        {
            staged.Content.Position = 0;
            retained = await quarantineArtifactStore.StoreStreamAsync(
                staged.Content, request.ContentLength, cancellationToken);
            if (retained.ContentLength != request.ContentLength
                || !string.Equals(retained.ContentHash, NormalizeHash(request.Sha256), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The retained artifact does not match the verified content.");
            }
            await quarantineArtifactStore.VerifyAsync(retained, cancellationToken);
        }
        return request.CaseId is { } caseId
            ? await RetainCaseAsync(caseId, request, staged, retained.StorageKey, cancellationToken)
            : await RetainHoldingAsync(request, staged, cancellationToken);
    }

    private static void RequireRetainAuthorization(ActionActor actor)
    {
        if (actor.Kind == ActorKind.SystemWorker)
        {
            StaffAuthorization.Require(actor, StaffAccessRight.ExecuteSystemWork);
            return;
        }
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
    }

    /// <summary>
    /// Files the next version of a Case image that is already filed. The
    /// occurrence keeps its identity and names the new version, so its tags,
    /// report place and preparation carry on; the bytes go into Box as the next
    /// version of the image's own file; a version left pending is filed by
    /// reconciliation, which finds it through the occurrence like any other.
    /// </summary>
    public async Task<CaseArtifactCustodyResult> RetainNextVersionAsync(
        CaseArtifactVersionRequest request,
        CancellationToken cancellationToken)
    {
        Validate(request);
        RequireRetainAuthorization(request.Actor);
        await using var staged = new StagedArtifact(
            await StageVerifiedAsync(request.Content, request.ContentLength, request.Sha256, cancellationToken));
        staged.Content.Position = 0;
        var retained = await quarantineArtifactStore.StoreStreamAsync(
            staged.Content, request.ContentLength, cancellationToken);
        if (retained.ContentLength != request.ContentLength
            || !string.Equals(retained.ContentHash, NormalizeHash(request.Sha256), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The retained artifact does not match the verified content.");
        }
        await quarantineArtifactStore.VerifyAsync(retained, cancellationToken);
        var recorded = await StoreConcurrencyRetry.ExecuteAsync(
            token => RecordPendingNextVersionAsync(request, retained.StorageKey, token),
            cancellationToken,
            StoreConcurrencyRetry.IsDeadlockOrKeyCollision);
        if (recorded.ImmediateResult is { } immediateResult)
        {
            return immediateResult;
        }
        return await FileRecordedVersionAsync(
            request.CaseId,
            recorded,
            staged,
            retained.StorageKey,
            new Filing(request.ContentLength, null, 0),
            cancellationToken);
    }

    public async Task<CaseArtifactCustodyResult> GetAsync(
        ActionActor actor,
        Guid caseId,
        Guid documentId,
        Guid versionId,
        Guid occurrenceId,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty || documentId == Guid.Empty || versionId == Guid.Empty
            || occurrenceId == Guid.Empty)
        {
            throw new ArgumentException("Complete Case artifact identities are required.");
        }
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        var version = await (
            from document in db.Set<CaseDocumentEntity>().AsNoTracking()
            join item in db.Set<DocumentVersionEntity>().AsNoTracking()
                on document.Id equals item.DocumentId
            join occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
                on item.Id equals occurrence.VersionId
            where document.CaseId == caseId
                && document.Id == documentId
                && item.Id == versionId
                && occurrence.Id == occurrenceId
                && occurrence.CaseId == caseId
                && occurrence.DocumentId == documentId
                && !item.IsLogicallyRemoved
            select new { Version = item, OccurrenceId = occurrence.Id })
            .SingleOrDefaultAsync(cancellationToken);
        if (version is null)
        {
            throw new FileNotFoundException("The authorized Case artifact version is unavailable.");
        }
        return Status(version.Version, version.OccurrenceId);
    }

    public async Task<CaseArtifactCustodyResult?> FindByOperationKeyAsync(
        ActionActor actor,
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty || string.IsNullOrWhiteSpace(operationKey))
        {
            throw new ArgumentException("A Case and custody operation key are required.");
        }
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        var version = await (
            from occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
            join document in db.Set<CaseDocumentEntity>().AsNoTracking()
                on occurrence.DocumentId equals document.Id
            join item in db.Set<DocumentVersionEntity>().AsNoTracking()
                on occurrence.VersionId equals item.Id
            where occurrence.OperationKey == operationKey
                && occurrence.CaseId == caseId
                && document.CaseId == caseId
                && item.DocumentId == document.Id
                && !item.IsLogicallyRemoved
            select new { Version = item, OccurrenceId = occurrence.Id })
            .SingleOrDefaultAsync(cancellationToken);
        if (version is not null)
        {
            return Status(version.Version, version.OccurrenceId);
        }
        return null;
    }

    private static CaseArtifactCustodyResult Status(DocumentVersionEntity version, Guid occurrenceId) =>
        version.CustodyStatus switch
        {
            DocumentCustodyStatus.Confirmed => Confirmed(version, occurrenceId),
            DocumentCustodyStatus.Pending => Pending(version, occurrenceId, "case_custody_pending"),
            DocumentCustodyStatus.Failed => Failed(version, occurrenceId, "case_custody_failed"),
            _ => throw new InvalidDataException("The artifact custody status is invalid.")
        };

    private sealed record RecordedCaseVersion(
        CaseEntity? Case,
        CaseDocumentEntity? Document,
        DocumentVersionEntity? Version,
        DocumentOccurrenceEntity? Occurrence,
        CaseArtifactCustodyResult? ImmediateResult,
        string? SeriesBoxFileId = null);

    private async Task<CaseArtifactCustodyResult> RetainCaseAsync(
        Guid caseId,
        CaseArtifactCustodyRequest request,
        StagedArtifact staged,
        string pendingContentStorageKey,
        CancellationToken cancellationToken)
    {
        var recorded = await StoreConcurrencyRetry.ExecuteAsync(
            token => RecordPendingCaseVersionAsync(caseId, request, pendingContentStorageKey, token),
            cancellationToken,
            StoreConcurrencyRetry.IsDeadlockOrKeyCollision);
        if (recorded.ImmediateResult is { } immediateResult)
        {
            return immediateResult;
        }
        return await FileRecordedVersionAsync(
            caseId, recorded, staged, pendingContentStorageKey, Filing.Of(request), cancellationToken);
    }

    /// <summary>
    /// What a filing needs of its request once its version is recorded: the
    /// bytes' length and, for an automatic intake promotion, the receipt and
    /// Case version the confirmation checks again.
    /// </summary>
    private sealed record Filing(long ContentLength, Guid? AutomaticPromotionReceiptId, long ExpectedCaseVersion)
    {
        public bool IsAutomaticPromotion => AutomaticPromotionReceiptId is not null;

        public static Filing Of(CaseArtifactCustodyRequest request) => new(
            request.ContentLength,
            request.IsAutomaticIntakeEvidencePromotion ? request.IntakeReceiptId : null,
            request.ExpectedCaseVersion ?? 0);
    }

    /// <summary>
    /// Writes a recorded pending version's bytes to the document store,
    /// confirms the version and publishes its cache copy: the tail every Case
    /// filing shares, whether the version is a new document's first or an
    /// image's next.
    /// </summary>
    private async Task<CaseArtifactCustodyResult> FileRecordedVersionAsync(
        Guid caseId,
        RecordedCaseVersion recorded,
        StagedArtifact staged,
        string pendingContentStorageKey,
        Filing filing,
        CancellationToken cancellationToken)
    {
        var content = staged.Content;
        var caseEntity = recorded.Case!;
        var document = recorded.Document!;
        var version = recorded.Version!;
        var occurrence = recorded.Occurrence!;
        // A document is filed in its own folder; the Audit's a. folder may
        // not exist yet, and reconciliation files the document once it does.
        var auditFolder = CaseCustodyFolders.IsAudit(document);
        var folderRoot = CaseCustodyFolders.RootOf(caseEntity, document);
        if (string.IsNullOrWhiteSpace(folderRoot))
        {
            return Pending(version, occurrence.Id, auditFolder ? "audit_custody_pending" : "case_custody_pending");
        }

        // An automatic promotion's target (its association, the archive and
        // the Case's state) was checked before the version
        // was recorded and is checked again inside the confirmation below; a
        // target that stops accepting the filing in between leaves the
        // version pending there.
        var address = new ManagedDocumentContentAddress(
            caseId,
            caseEntity.Reference,
            folderRoot,
            occurrence.Id,
            occurrence.Ordinal,
            document.Id,
            version.Id,
            version.Version,
            version.FileName,
            version.MediaType,
            version.BoxFileId,
            version.BoxVersionId,
            recorded.SeriesBoxFileId);
        content.Position = 0;
        DocumentContentWriteResult write;
        try
        {
            // The staged stream was verified against this hash when it was staged,
            // so the Box store takes it as is instead of copying and hashing again.
            write = documentContentStore is BoxDocumentContentStore boxStore
                ? await boxStore.StoreVerifiedStreamAsync(
                    address, content, filing.ContentLength, version.Sha256, cancellationToken)
                : await documentContentStore.StoreVersionAsync(
                    address, content, filing.ContentLength, version.Sha256, cancellationToken);
        }
        catch (HttpRequestException exception) when (filing.IsAutomaticPromotion)
        {
            // The version is already recorded Pending, so Core's bounded retry
            // and the pending-custody reconciliation both find it again.
            throw ContentWriteUnavailable(exception);
        }
        if (write.Disposition == DocumentContentWriteDisposition.Deferred)
        {
            // Box took another version of the series file during the upload
            // twice over, so nothing was filed: the version stays pending for
            // reconciliation and the caller is answered Pending, not refused.
            return Pending(version, occurrence.Id, auditFolder ? "audit_custody_pending" : "case_custody_pending");
        }
        if (documentContentStore is BoxDocumentContentStore
            && (string.IsNullOrWhiteSpace(write.RemoteId)
                || string.IsNullOrWhiteSpace(write.BoxVersionId)))
        {
            throw new InvalidDataException(
                "Confirmed artifact custody requires exact Box file and version identities.");
        }
        var capturedRoot = address.CaseRootRemoteId!;
        var (result, confirmed) = await StoreConcurrencyRetry.ExecuteAsync(
            token => ConfirmCaseVersionAsync(
                caseId,
                filing,
                version,
                occurrence,
                pendingContentStorageKey,
                document,
                capturedRoot,
                write,
                token),
            cancellationToken,
            StoreConcurrencyRetry.IsDeadlockOrKeyCollision);
        if (!confirmed)
        {
            return result;
        }
        // The version is confirmed and committed, and the staged bytes are still
        // in hand: the cache copy is written now so its first read is a hit. It
        // is best effort and never changes what this call answers.
        await PublishFiledAsync(
            DocumentContentCacheKey.ForVersion(version.Id),
            staged,
            version.Sha256,
            filing.ContentLength,
            cancellationToken);
        return result;
    }

    private async Task<RecordedCaseVersion> RecordPendingCaseVersionAsync(
        Guid caseId,
        CaseArtifactCustodyRequest request,
        string pendingContentStorageKey,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        // Serializable: an automatic promotion is decided on the receipt's
        // association, the Case's workflow and the Case's documents; no one
        // row covers them. Any other write is one SaveChanges, and a lost
        // ordinal race is the unique index's collision, retried above.
        await using var initialWriteTransaction = request.IsAutomaticIntakeEvidencePromotion
            ? await db.Database.BeginSerializableAsync(cancellationToken)
            : null;
        if (initialWriteTransaction is not null)
        {
            // The Case's workflow (or Triage) lock first, so concurrent
            // automatic filings serialize on it before taking any document
            // range lock.
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(db, caseId, cancellationToken);
        }
        var existing = await (
            from persistedOccurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
            join persistedVersion in db.Set<DocumentVersionEntity>().AsNoTracking()
                on persistedOccurrence.VersionId equals persistedVersion.Id
            where persistedOccurrence.CaseId == caseId
                && persistedOccurrence.OperationKey == request.OperationKey
            select new { Occurrence = persistedOccurrence, Version = persistedVersion })
            .SingleOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            if (existing.Version.IsLogicallyRemoved)
            {
                throw new FileNotFoundException("The Case artifact version was removed.");
            }
            RequireReplay(existing.Occurrence, existing.Version, request);
            if (existing.Version.CustodyStatus == DocumentCustodyStatus.Confirmed)
            {
                RequireConfirmed(existing.Version, documentContentStore is BoxDocumentContentStore);
                await CommitAsync(initialWriteTransaction, cancellationToken);
                return new(null, null, null, null, Confirmed(existing.Version, existing.Occurrence.Id));
            }
            if (existing.Version.CustodyStatus is DocumentCustodyStatus.Pending
                or DocumentCustodyStatus.Failed)
            {
                await CommitAsync(initialWriteTransaction, cancellationToken);
                return new(null, null, null, null, Status(existing.Version, existing.Occurrence.Id));
            }
        }

        // A Triage Case keeps standard Case files but has no workflow; its
        // Triage is the authority, and a member of staff's link may file
        // receipt evidence on it (IntakePromotionTarget owns that rule).
        var authority = await CaseMutationGuard.LoadAsync(db, caseId, cancellationToken)
            ?? throw new InvalidOperationException("The artifact Case is unavailable.");
        if (request.IsAutomaticIntakeEvidencePromotion)
        {
            await RequireAutomaticPromotionTargetAsync(db, caseId, request, cancellationToken);
        }
        var caseEntity = authority.Case;
        var document = existing is null ? new CaseDocumentEntity
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            Ordinal = await EfDocumentCustodyStore.NextDocumentOrdinalAsync(db, caseId, cancellationToken),
            SourceOccurrenceIdentity = request.OccurrenceIdentity,
            CustodyFolder = CaseCustodyFolders.ToCode(request.Folder),
            SeriesIdentity = string.IsNullOrWhiteSpace(request.SeriesIdentity)
                ? null
                : request.SeriesIdentity.Trim()
        } : await db.Set<CaseDocumentEntity>().SingleAsync(
            value => value.Id == existing.Version.DocumentId, cancellationToken);
        var version = existing?.Version ?? new DocumentVersionEntity
        {
            Id = Guid.NewGuid(),
            DocumentId = document.Id,
            Version = 1,
            FileName = SafeName(request.FileName),
            MediaType = request.MediaType.Trim(),
            ContentLength = request.ContentLength,
            Sha256 = NormalizeHash(request.Sha256),
            PendingContentStorageKey = pendingContentStorageKey,
            CustodyStatus = DocumentCustodyStatus.Pending,
            CreatedAtUtc = timeProvider.GetUtcNow(),
            CreatedBy = $"{request.Actor.Kind}:{request.Actor.SubjectId}",
            IsCurrent = true
        };
        var occurrence = existing?.Occurrence ?? new DocumentOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            DocumentId = document.Id,
            VersionId = version.Id,
            Ordinal = document.Ordinal,
            SemanticRole = request.SemanticRole,
            Source = request.Source,
            SourceOccurrenceIdentity = request.OccurrenceIdentity,
            RecordedAtUtc = version.CreatedAtUtc,
            OperationKey = request.OperationKey
        };
        if (existing is null)
        {
            db.AddRange(document, version, occurrence);
            if (request.IsAutomaticIntakeEvidencePromotion
                && request.SemanticRole == DocumentSemanticRole.Image
                && Guid.TryParseExact(request.OccurrenceIdentity.Trim(), "N", out var intakeAssetId))
            {
                // Crop, rotation and tags made on the image before it had a Case
                // travel with it, and a Third party or Reflection image arrives
                // out of the report.
                await EfPreCaseImagePreparationStore.CopyToOccurrenceAsync(
                    db, intakeAssetId, occurrence, cancellationToken);
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            db.Attach(version);
        }
        if (string.IsNullOrWhiteSpace(version.PendingContentStorageKey))
        {
            version.PendingContentStorageKey = pendingContentStorageKey;
            await db.SaveChangesAsync(cancellationToken);
        }
        var seriesBoxFileId = await SeriesBoxFileIdAsync(db, document, version, cancellationToken);
        await CommitAsync(initialWriteTransaction, cancellationToken);
        return new(caseEntity, document, version, occurrence, null, seriesBoxFileId);
    }

    /// <summary>
    /// Records the next version of the image an occurrence names, Pending and
    /// current, and points the occurrence at it, so its tags, report place and
    /// preparation carry on and the pending-custody reconciliation finds the
    /// version through the occurrence. The same bytes already filed as a
    /// version of the image are a replay and answer that version; an
    /// occurrence that no longer names the image's current version is
    /// refused. The earlier version's Box file is the series file the new
    /// version goes into.
    /// </summary>
    private async Task<RecordedCaseVersion> RecordPendingNextVersionAsync(
        CaseArtifactVersionRequest request,
        string pendingContentStorageKey,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        var occurrence = await db.Set<DocumentOccurrenceEntity>()
            .SingleOrDefaultAsync(
                value => value.Id == request.OccurrenceId && value.CaseId == request.CaseId,
                cancellationToken)
            ?? throw new FileNotFoundException("The Case image occurrence is unavailable.");
        if (occurrence.SemanticRole != DocumentSemanticRole.Image)
        {
            throw new InvalidOperationException("Only a Case image takes a later version this way.");
        }
        // The document row is held so two originals for one image serialize.
        await db.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [CaseDocuments] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {occurrence.DocumentId}",
            cancellationToken);
        var document = await db.Set<CaseDocumentEntity>()
            .SingleAsync(value => value.Id == occurrence.DocumentId, cancellationToken);
        var versions = await db.Set<DocumentVersionEntity>()
            .Where(value => value.DocumentId == document.Id)
            .OrderBy(value => value.Version)
            .ToListAsync(cancellationToken);
        var hash = NormalizeHash(request.Sha256);
        var named = versions.Find(value => value.Id == occurrence.VersionId)
            ?? throw new InvalidDataException("The Case image occurrence names no version.");
        var same = versions.Find(value => !value.IsLogicallyRemoved
            && value.ContentLength == request.ContentLength
            && string.Equals(value.Sha256, hash, StringComparison.OrdinalIgnoreCase));
        if (same is not null)
        {
            if (same.CustodyStatus == DocumentCustodyStatus.Confirmed)
            {
                RequireConfirmed(same, documentContentStore is BoxDocumentContentStore);
            }
            await transaction.CommitAsync(cancellationToken);
            return new(null, null, null, null, Status(same, occurrence.Id));
        }
        if (!named.IsCurrent || versions.Exists(value => value.Version > named.Version && !value.IsLogicallyRemoved))
        {
            throw new InvalidOperationException("The occurrence no longer names the Case image's current version.");
        }
        if (named.CustodyStatus != DocumentCustodyStatus.Confirmed)
        {
            throw new InvalidOperationException("The Case image's current version is not filed yet.");
        }
        var authority = await CaseMutationGuard.LoadAsync(db, request.CaseId, cancellationToken)
            ?? throw new InvalidOperationException("The artifact Case is unavailable.");
        var version = new DocumentVersionEntity
        {
            Id = Guid.NewGuid(),
            DocumentId = document.Id,
            Version = checked(versions.Max(value => value.Version) + 1),
            FileName = SafeName(request.FileName),
            MediaType = request.MediaType.Trim(),
            ContentLength = request.ContentLength,
            Sha256 = hash,
            PendingContentStorageKey = pendingContentStorageKey,
            CustodyStatus = DocumentCustodyStatus.Pending,
            CreatedAtUtc = timeProvider.GetUtcNow(),
            CreatedBy = $"{request.Actor.Kind}:{request.Actor.SubjectId}",
            IsCurrent = true
        };
        foreach (var earlier in versions)
        {
            earlier.IsCurrent = false;
        }
        occurrence.VersionId = version.Id;
        db.Add(version);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(authority.Case, document, version, occurrence, null, named.BoxFileId);
    }

    /// <summary>
    /// The Box file a version is filed into as its next version. A later
    /// version of the same document goes on the document's own file, the one a
    /// confirmed earlier version of it was filed into (a Case image's full-size
    /// original). A document of a series goes on the newest filed
    /// version of another document of the same series in the same Case folder
    /// (operator, 4 November 2026). Null when the document is in no series or
    /// none of it is filed yet, and null when a newer version of the series,
    /// filed or still pending, was recorded after this one, so a file filed
    /// late never becomes the current version over a newer one.
    /// </summary>
    internal static async Task<string?> SeriesBoxFileIdAsync(
        PegasusDbContext db,
        CaseDocumentEntity document,
        DocumentVersionEntity version,
        CancellationToken cancellationToken)
    {
        if (version.Version > 1)
        {
            var own = await db.Set<DocumentVersionEntity>().AsNoTracking()
                .Where(item => item.DocumentId == document.Id
                    && item.Id != version.Id
                    && item.Version < version.Version
                    && item.CustodyStatus == DocumentCustodyStatus.Confirmed
                    && item.BoxFileId != null
                    && !item.IsLogicallyRemoved)
                .OrderByDescending(item => item.Version)
                .Select(item => item.BoxFileId)
                .FirstOrDefaultAsync(cancellationToken);
            if (own is not null)
            {
                return own;
            }
        }
        if (document.SeriesIdentity is null)
        {
            return null;
        }
        var series =
            from other in db.Set<CaseDocumentEntity>().AsNoTracking()
            join item in db.Set<DocumentVersionEntity>().AsNoTracking()
                on other.Id equals item.DocumentId
            where other.CaseId == document.CaseId
                && other.SeriesIdentity == document.SeriesIdentity
                && other.CustodyFolder == document.CustodyFolder
                && other.CustodySubfolder == document.CustodySubfolder
                && other.Id != document.Id
                && !item.IsLogicallyRemoved
            select item;
        if (await series.AnyAsync(
                item => item.CustodyStatus != DocumentCustodyStatus.Failed
                    && item.CreatedAtUtc > version.CreatedAtUtc,
                cancellationToken))
        {
            return null;
        }
        return await series
            .Where(filed => filed.CustodyStatus == DocumentCustodyStatus.Confirmed && filed.BoxFileId != null)
            .OrderByDescending(filed => filed.CreatedAtUtc)
            .ThenByDescending(filed => filed.Id)
            .Select(filed => filed.BoxFileId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static Task CommitAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction,
        CancellationToken cancellationToken) =>
        transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

    private async Task<(CaseArtifactCustodyResult Result, bool Confirmed)> ConfirmCaseVersionAsync(
        Guid caseId,
        Filing filing,
        DocumentVersionEntity version,
        DocumentOccurrenceEntity occurrence,
        string pendingContentStorageKey,
        CaseDocumentEntity document,
        string capturedRoot,
        DocumentContentWriteResult write,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        // Serializable: the confirmation is decided on the receipt's
        // association, the Case's workflow and the pending version; no one
        // row covers them.
        await using var confirmation = await db.Database.BeginSerializableAsync(cancellationToken);
        // The Case's workflow lock first, as the report freeze takes it: a
        // source confirmed here is in the frozen census or marks it stale.
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(db, caseId, cancellationToken);
        // Rechecked inside the serializable confirmation, so a Case that moved
        // while the bytes were being written is caught before the version is
        // confirmed against it.
        var promotionTargetCurrent = !filing.IsAutomaticPromotion
            || await IntakePromotionTarget.IsCurrentAsync(
                db, caseId, filing.AutomaticPromotionReceiptId!.Value, cancellationToken);
        // The Case still keeps the document's folder where the bytes were written.
        var caseAtRoot = db.Cases
            .Where(caseValue => caseValue.Id == caseId)
            .Where(CaseCustodyFolders.RootIs(document, capturedRoot));
        var changed = await db.Set<DocumentVersionEntity>()
            .Where(value => value.Id == version.Id
                && value.CustodyStatus == DocumentCustodyStatus.Pending
                && value.PendingContentStorageKey == pendingContentStorageKey
                && caseAtRoot.Any()
                && promotionTargetCurrent)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(value => value.BoxFileId, write.RemoteId)
                .SetProperty(value => value.BoxVersionId, write.BoxVersionId)
                .SetProperty(value => value.CustodyStatus, DocumentCustodyStatus.Confirmed)
                .SetProperty(value => value.PendingContentStorageKey, (string?)null),
                cancellationToken);
        if (changed == 0)
        {
            // Reconciliation may have filed this version while the bytes were
            // being written here, so the stored row says what happened to it.
            var current = await db.Set<DocumentVersionEntity>().AsNoTracking()
                .SingleAsync(value => value.Id == version.Id, cancellationToken);
            if (current.CustodyStatus == DocumentCustodyStatus.Confirmed)
            {
                RequireConfirmed(current, documentContentStore is BoxDocumentContentStore);
            }
            await confirmation.CommitAsync(cancellationToken);
            return (Status(current, occurrence.Id), false);
        }
        version.BoxFileId = write.RemoteId;
        version.BoxVersionId = write.BoxVersionId;
        version.CustodyStatus = DocumentCustodyStatus.Confirmed;
        version.PendingContentStorageKey = null;
        await RecordConfirmedSourceChangeAsync(
            db, caseId, occurrence.OperationKey, timeProvider.GetUtcNow(), cancellationToken);
        if (filing.AutomaticPromotionReceiptId is { } promotionReceiptId)
        {
            await RecordFiledIntakeAssetAsync(
                db, promotionReceiptId, occurrence.SourceOccurrenceIdentity,
                write.RemoteId, write.BoxVersionId, capturedRoot, cancellationToken);
            await CompleteAutomaticPromotionIfReadyAsync(
                db, caseId, promotionReceiptId,
                filing.ExpectedCaseVersion, timeProvider.GetUtcNow(), cancellationToken);
        }
        // A garage Audit's External estimate or Repair invoice, an upload's
        // declared type say, moves the Case as it is filed.
        if (occurrence.SemanticRole is DocumentSemanticRole.ExternalEstimate or DocumentSemanticRole.RepairInvoice)
        {
            await EfCaseWorkflowStore.EndGarageWaitOnFilingAsync(
                db, caseId, timeProvider.GetUtcNow(), cancellationToken);
        }
        await confirmation.CommitAsync(cancellationToken);
        return (Confirmed(version, occurrence.Id), true);
    }

    /// <summary>
    /// Publishes the read-cache copy of a file this call has just filed, from
    /// the staged and verified bytes. It never throws. Inside a document batch
    /// the publish runs beside the batch's next upload and the batch's scope
    /// waits for it, and the staged bytes stay until it ends; outside one the
    /// call waits for it.
    /// </summary>
    private async Task PublishFiledAsync(
        DocumentContentCacheKey key,
        StagedArtifact staged,
        string sha256,
        long contentLength,
        CancellationToken cancellationToken)
    {
        if (cachePublisher is not { } publisher)
        {
            return;
        }
        if (filingBatch.Value is { } batch
            && await batch.TryStartAsync(async () =>
            {
                try
                {
                    await publisher.PublishAsync(
                        key, staged.Content, sha256, contentLength, cancellationToken);
                }
                finally
                {
                    await staged.ReleaseAsync();
                }
            }))
        {
            staged.PassToPublish();
            return;
        }
        await publisher.PublishAsync(key, staged.Content, sha256, contentLength, cancellationToken);
    }

    /// <summary>
    /// The staged, verified bytes of one retention. Whoever publishes the
    /// read-cache copy after the call returns owns them until that ends.
    /// </summary>
    private sealed class StagedArtifact(FileStream content) : IAsyncDisposable
    {
        private bool passedToPublish;

        public FileStream Content { get; } = content;

        public void PassToPublish() => passedToPublish = true;

        public ValueTask ReleaseAsync() => Content.DisposeAsync();

        public ValueTask DisposeAsync() =>
            passedToPublish ? ValueTask.CompletedTask : Content.DisposeAsync();
    }

    /// <summary>
    /// The batch scope of the document writes one flow makes: the folder
    /// proofs they share and the read-cache publishes they leave running
    /// while the next one uploads. Disposing it waits for those publishes.
    /// </summary>
    private sealed class DocumentBatch(EfCaseArtifactCustody custody, IDisposable proofs) : IAsyncDisposable
    {
        /// <summary>
        /// How many publishes run at once: the most retentions one receipt
        /// has at once, so no more staged files wait than are being retained.
        /// A retention that starts while every slot is held waits for a
        /// publish it did not wait on before (promotion retains one at a
        /// time, so its fifth waits on the first). That wait is bounded by the
        /// store's own timeout and is no longer than its own inline publish.
        /// </summary>
        private const int MaximumConcurrentPublishes = 4;

        private readonly SemaphoreSlim slots = new(MaximumConcurrentPublishes);
        private readonly List<Task> publishes = [];
        private int ended;

        public async ValueTask<bool> TryStartAsync(Func<Task> publish)
        {
            if (Volatile.Read(ref ended) != 0)
            {
                return false;
            }
            // Each publish is bounded by the store's own timeout, so this wait is too.
            await slots.WaitAsync(CancellationToken.None);
            var running = RunAsync(publish);
            lock (publishes)
            {
                publishes.Add(running);
            }
            return true;
        }

        private async Task RunAsync(Func<Task> publish)
        {
            try
            {
                await publish();
            }
            finally
            {
                slots.Release();
            }
        }

        // Not async: the scope is left in the caller's own flow, as the proofs' is.
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref ended, 1) != 0)
            {
                return ValueTask.CompletedTask;
            }
            custody.filingBatch.Value = null;
            proofs.Dispose();
            Task[] pending;
            lock (publishes)
            {
                pending = [.. publishes];
            }
            if (pending.Length == 0)
            {
                slots.Dispose();
                return ValueTask.CompletedTask;
            }
            return new(EndAsync(pending));
        }

        private async Task EndAsync(Task[] pending)
        {
            try
            {
                await Task.WhenAll(pending);
            }
            finally
            {
                slots.Dispose();
            }
        }
    }

    private readonly AsyncLocal<DocumentBatch?> filingBatch = new();

    /// <summary>
    /// The named fault Core retries on. The Box transport's own exception type
    /// stays in the adapter, and the message carries no response content.
    /// </summary>
    private static IntakeDependencyUnavailableException ContentWriteUnavailable(
        HttpRequestException exception) =>
        new("The Case artifact content store is unavailable.", exception);

    private static async Task RequireAutomaticPromotionTargetAsync(
        PegasusDbContext db,
        Guid caseId,
        CaseArtifactCustodyRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Actor.Kind != ActorKind.SystemWorker
            || request.IntakeReceiptId is not { } receiptId
            || !await IntakePromotionTarget.IsCurrentAsync(db, caseId, receiptId, cancellationToken))
        {
            throw new IntakeDependencyUnavailableException(
                "The associated Case is no longer safe for evidence filing.");
        }
    }

    public IAsyncDisposable BeginDocumentBatch()
    {
        if (filingBatch.Value is not null)
        {
            return NoCustodyBatch.Instance;
        }
        var batch = new DocumentBatch(
            this,
            documentContentStore is BoxDocumentContentStore boxStore
                ? boxStore.BeginFolderProofBatch()
                : NoCustodyBatch.Instance);
        filingBatch.Value = batch;
        return batch;
    }

    internal static bool TryGetAutomaticPromotionReceiptId(
        string operationKey,
        Guid caseId,
        out Guid receiptId)
    {
        receiptId = Guid.Empty;
        var parts = operationKey.Split(':', StringSplitOptions.None);
        return parts.Length == 4
            && parts[0] == "case-intake"
            && Guid.TryParseExact(parts[1], "N", out var operationCaseId)
            && operationCaseId == caseId
            && Guid.TryParseExact(parts[2], "N", out receiptId)
            && Guid.TryParseExact(parts[3], "N", out _);
    }

    internal static async Task CompleteAutomaticPromotionIfReadyAsync(
        PegasusDbContext db,
        Guid caseId,
        Guid receiptId,
        long expectedCaseVersion,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        // Every caller has already found the promotion target current inside
        // the same serializable confirmation, so it is not asked again here.
        // The completion marker and the plan are read together.
        var completionKey = $"case-intake-promotion-complete:{receiptId:N}";
        var planKey = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId);
        var history = await db.IntakeMutationHistory.AsNoTracking()
            .Where(item => item.OperationKey == completionKey || item.OperationKey == planKey)
            .ToArrayAsync(cancellationToken);
        if (history.Any(item => item.OperationKey == completionKey))
        {
            return;
        }

        var plan = history.SingleOrDefault(item => item.OperationKey == planKey);
        if (plan?.CaseId != caseId || string.IsNullOrWhiteSpace(plan.AfterJson))
        {
            return;
        }
        var promotionPlan = JsonSerializer.Deserialize<AutomaticCaseEvidencePromotionPlan>(plan.AfterJson);
        var assetIds = promotionPlan?.AssetIds?.ToArray() ?? [];
        if (assetIds.Length == 0 || assetIds.Distinct().Count() != assetIds.Length)
        {
            throw new InvalidDataException("The automatic Case evidence plan is invalid.");
        }
        var keys = assetIds.Select(assetId =>
            AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, assetId)).ToArray();
        var confirmed = await (
            from occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
            join version in db.Set<DocumentVersionEntity>().AsNoTracking()
                on occurrence.VersionId equals version.Id
            where occurrence.CaseId == caseId
                && keys.Contains(occurrence.OperationKey)
                && version.CustodyStatus == DocumentCustodyStatus.Confirmed
                && !version.IsLogicallyRemoved
            select occurrence.OperationKey)
            .Distinct()
            .CountAsync(cancellationToken);
        if (confirmed != keys.Length)
        {
            return;
        }
        // A Triage Case has no workflow and records no image completeness;
        // its filing completes like a receipt with no photographs.
        var workflow = await db.CaseWorkflows
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        if (!promotionPlan!.HasSelectedPhotographs || workflow is null || promotionPlan.DefersCaseImageCompletion)
        {
            // Nothing on the Case changes here, so the row records the version
            // the caller filed against (the plan's, inline), not a fresh read
            // of the Case or its Triage.
            db.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
            {
                Id = Guid.NewGuid(),
                IntakeReceiptId = receiptId,
                CaseId = caseId,
                EventType = "intake_case_evidence_promotion_completed",
                ActorKind = nameof(ActorKind.SystemWorker),
                ActorSubjectId = "intake-processing",
                ActorRolesJson = "[]",
                Reason = workflow is null
                    ? "All planned retained receipt evidence has confirmed Case custody; a Triage Case records no image completeness."
                    : promotionPlan.DefersCaseImageCompletion
                        ? "All planned retained receipt evidence has confirmed Case custody; a photo link's photos complete the images when the capture settles."
                        : "All planned retained receipt evidence has confirmed Case custody; no selected photographs were present.",
                OperationKey = completionKey,
                RequestFingerprint = plan.RequestFingerprint,
                OccurredAtUtc = nowUtc,
                ExpectedIntakeVersion = plan.ExpectedIntakeVersion,
                BeforeIntakeVersion = plan.AfterIntakeVersion,
                AfterIntakeVersion = plan.AfterIntakeVersion,
                ExpectedCaseVersion = expectedCaseVersion,
                BeforeCaseVersion = expectedCaseVersion,
                AfterCaseVersion = expectedCaseVersion
            });
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var (before, after, evaluation) = await CompleteCaseImagesAsync(
            db, workflow, nowUtc, cancellationToken);
        var beforeVersion = workflow.Version;
        workflow.Version++;
        CaseMutationHistory.Add(
            db,
            workflow,
            ActionActor.SystemWorker("intake-processing"),
            completionKey,
            "Confirmed automatic Case filing completed the receipt's selected evidence set.",
            "case_images_completed_from_automatic_intake_evidence",
            plan.RequestFingerprint,
            beforeVersion,
            workflow.Version,
            JsonSerializer.Serialize(before),
            JsonSerializer.Serialize(after),
            $"{evaluation.PolicyKey}/v{evaluation.PolicyVersion}",
            nowUtc);
        db.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receiptId,
            CaseId = caseId,
            EventType = "intake_case_evidence_promotion_completed",
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = "intake-processing",
            ActorRolesJson = "[]",
            Reason = "All planned retained receipt evidence has confirmed Case custody.",
            OperationKey = completionKey,
            RequestFingerprint = plan.RequestFingerprint,
            OccurredAtUtc = nowUtc,
            ExpectedIntakeVersion = plan.ExpectedIntakeVersion,
            BeforeIntakeVersion = plan.AfterIntakeVersion,
            AfterIntakeVersion = plan.AfterIntakeVersion,
            ExpectedCaseVersion = beforeVersion,
            BeforeCaseVersion = beforeVersion,
            AfterCaseVersion = workflow.Version,
            BeforeJson = JsonSerializer.Serialize(before),
            AfterJson = JsonSerializer.Serialize(after)
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Marks the Case's images complete once its photographs are confirmed in
    /// Case custody, and re-evaluates readiness from the stored facts:
    /// a Not ready Case with nothing else missing moves to Review.
    /// The caller owns the Case version and the history line.
    /// </summary>
    internal static async Task<(CaseCompleteness Before, CaseCompleteness After, CaseCompletenessEvaluation Evaluation)>
        CompleteCaseImagesAsync(
            PegasusDbContext db,
            CaseWorkflowEntity workflow,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken)
    {
        // With its fields: readiness reads the Case's mileage.
        var snapshot = await EfCaseDataStore.SnapshotQuery(db, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workflow.CaseId, cancellationToken)
            ?? throw new InvalidDataException("The associated Case has no data snapshot.");
        var before = new CaseCompleteness(
            snapshot.Work.Case.InstructionComplete,
            snapshot.Work.Case.ImagesComplete);
        snapshot.Work.Case.ImagesComplete = true;
        var evaluation = await CaseInstructionCompleteness.ApplyReadinessAsync(
            db, workflow, snapshot, nowUtc, cancellationToken);
        return (before, before with { ImagesComplete = true }, evaluation);
    }

    /// <summary>
    /// An intake asset filed on its Case is read from the Case folder from then
    /// on: its confirmed copy is the Case document, so it needs no holding copy
    /// and readers expect the Case root as its parent.
    /// </summary>
    internal static async Task RecordFiledIntakeAssetAsync(
        PegasusDbContext db,
        Guid receiptId,
        string occurrenceIdentity,
        string? boxFileId,
        string? boxVersionId,
        string caseRootRemoteId,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(occurrenceIdentity.Trim(), "N", out var assetId))
        {
            throw new InvalidDataException("The filed intake evidence has no retained asset identity.");
        }
        var asset = await db.Set<IntakeAssetEntity>()
            .SingleOrDefaultAsync(value => value.Id == assetId && value.IntakeReceiptId == receiptId,
                cancellationToken)
            ?? throw new InvalidDataException("The filed intake evidence has no retained asset identity.");
        asset.ConfirmCustody(boxFileId, boxVersionId, caseRootRemoteId);
        await db.SaveChangesAsync(cancellationToken);
    }

    internal static async Task RecordConfirmedSourceChangeAsync(
        PegasusDbContext db, Guid caseId, string operationKey,
        DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (await EfCaseReportGenerationStore.SourceDocumentChangedAsync(
                db, caseId, operationKey, nowUtc, cancellationToken))
        {
            // Custody is not a staff edit: keep the Engineer's live authority
            // for the import that retained these artifacts. Freeze rechecks
            // the complete source census in its own transaction.
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<CaseArtifactCustodyResult> RetainHoldingAsync(
        CaseArtifactCustodyRequest request,
        StagedArtifact staged,
        CancellationToken cancellationToken)
    {
        var content = staged.Content;
        var receiptId = request.IntakeReceiptId!.Value;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        if (!Guid.TryParseExact(request.OccurrenceIdentity.Trim(), "N", out var assetId))
        {
            throw new InvalidOperationException("The holding artifact has no retained intake identity.");
        }
        var asset = await db.Set<IntakeAssetEntity>()
            .SingleOrDefaultAsync(value => value.IntakeReceiptId == receiptId
                && value.Id == assetId,
                cancellationToken)
            ?? throw new InvalidOperationException("The holding artifact has no retained intake identity.");
        if (!string.Equals(asset.FileName, request.FileName, StringComparison.Ordinal)
            || asset.ContentLength != request.ContentLength
            || !string.Equals(asset.ContentHash, request.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The holding occurrence identity was reused with different content or metadata.");
        }
        if (documentContentStore is not BoxDocumentContentStore)
        {
            await quarantineArtifactStore.VerifyAsync(
                new IntakeQuarantineArtifact(
                    asset.StorageKey,
                    asset.ContentHash,
                    asset.ContentLength),
                cancellationToken);
            asset.CustodyStatus = "confirmed";
            await db.SaveChangesAsync(cancellationToken);
            return new(
                CaseArtifactCustodyDisposition.Confirmed,
                null, null, null, null, null,
                asset.ContentHash,
                asset.ContentLength,
                asset.MediaType,
                null,
                null);
        }
        if (box is null || string.IsNullOrWhiteSpace(holdingFolderId))
        {
            throw new InvalidOperationException("Box holding custody is not configured.");
        }
        // A replay of a confirmed asset answers from its record, before Box is asked anything.
        if (!string.IsNullOrWhiteSpace(asset.BoxFileId)
            && !string.IsNullOrWhiteSpace(asset.BoxVersionId))
        {
            return new(
                CaseArtifactCustodyDisposition.Confirmed,
                null, null, null,
                asset.BoxFileId,
                asset.BoxVersionId,
                asset.ContentHash,
                asset.ContentLength,
                asset.MediaType,
                null,
                null);
        }
        // One receipt's holding retention is one batch, so the holding folder is
        // proved once for the batch. The name is not looked for first:
        // a file that already holds it is Box's 409, and the upload accepts it
        // only once it has read those bytes back and found them the same.
        var store = (BoxDocumentContentStore)documentContentStore;
        BoxContentClient client = box;
        var holdingFolder = await store.ProveFolderAsync(holdingFolderId, cancellationToken);
        var fileName = $"{receiptId:N}-{asset.Id:N}-{SafeName(request.FileName)}";
        var normalizedHash = NormalizeHash(request.Sha256);
        BoxContentClient.BoxUpload upload;
        try
        {
            // The staged stream was verified against this hash when it was
            // staged, so it is uploaded as it is rather than hashed again.
            upload = await BoxDocumentContentStore.RetryTransientAsync(
                token =>
                {
                    content.Position = 0;
                    return client.UploadVerifiedAsync(
                        holdingFolder,
                        fileName,
                        content,
                        request.ContentLength,
                        request.MediaType,
                        normalizedHash,
                        token);
                },
                cancellationToken);
        }
        catch (Exception exception) when (BoxContentClient.IsFenceFailure(exception))
        {
            store.DropProof(holdingFolderId);
            throw;
        }
        var file = upload.File;
        var versionId = file.VersionId
            ?? throw new InvalidDataException("Box omitted the holding file version identity.");
        if (upload.Created)
        {
            // Box's answer to the upload carries the SHA-1 of the file it has
            // just made, so the staged bytes are compared with that and the new
            // version is not downloaded again. A name Box already held was
            // verified by download inside the upload (the 409).
            await VerifyCreatedUploadAsync(file, content, cancellationToken);
        }
        asset.ConfirmCustody(file.Id, versionId, holdingFolderId);
        await db.SaveChangesAsync(cancellationToken);
        // The asset is confirmed and its staged bytes are still in hand, so its
        // first read is a cache hit. Best effort; it never changes the answer.
        await PublishFiledAsync(
            DocumentContentCacheKey.ForIntakeAsset(asset.Id),
            staged,
            normalizedHash,
            request.ContentLength,
            cancellationToken);
        return new(
            CaseArtifactCustodyDisposition.Confirmed,
            null, null, null,
            file.Id,
            versionId,
            normalizedHash,
            request.ContentLength,
            request.MediaType,
            null,
            null);
    }

    private static CaseArtifactCustodyResult Confirmed(DocumentVersionEntity version, Guid occurrenceId) => new(
        CaseArtifactCustodyDisposition.Confirmed,
        version.DocumentId,
        version.Id,
        occurrenceId,
        version.BoxFileId,
        version.BoxVersionId,
        version.Sha256,
        version.ContentLength,
        version.MediaType,
        null,
        null);

    private static void RequireConfirmed(DocumentVersionEntity version, bool requiresBoxIdentity)
    {
        if (version.CustodyStatus != DocumentCustodyStatus.Confirmed
            || requiresBoxIdentity
                && (string.IsNullOrWhiteSpace(version.BoxFileId)
                    || string.IsNullOrWhiteSpace(version.BoxVersionId)))
        {
            throw new InvalidDataException(
                "Confirmed artifact custody is missing its exact Box identity.");
        }
    }

    private static CaseArtifactCustodyResult Pending(DocumentVersionEntity version, Guid occurrenceId, string code) => new(
        CaseArtifactCustodyDisposition.Pending,
        version.DocumentId, version.Id, occurrenceId, version.BoxFileId, version.BoxVersionId,
        version.Sha256, version.ContentLength, version.MediaType, code,
        version.PendingContentStorageKey!);

    private static CaseArtifactCustodyResult Failed(DocumentVersionEntity version, Guid occurrenceId, string code) => new(
        CaseArtifactCustodyDisposition.Failed,
        version.DocumentId, version.Id, occurrenceId, version.BoxFileId, version.BoxVersionId,
        version.Sha256, version.ContentLength, version.MediaType, code,
        version.PendingContentStorageKey);

    private static void RequireReplay(
        DocumentOccurrenceEntity occurrence,
        DocumentVersionEntity version,
        CaseArtifactCustodyRequest request)
    {
        if (!string.Equals(occurrence.SourceOccurrenceIdentity, request.OccurrenceIdentity, StringComparison.Ordinal)
            || !string.Equals(version.FileName, SafeName(request.FileName), StringComparison.Ordinal)
            || !string.Equals(version.MediaType, request.MediaType.Trim(), StringComparison.OrdinalIgnoreCase)
            || version.ContentLength != request.ContentLength
            || !string.Equals(version.Sha256, NormalizeHash(request.Sha256), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The artifact operation key was reused with different content or metadata.");
        }
    }

    private static async Task<FileStream> StageVerifiedAsync(
        Stream content,
        long contentLength,
        string sha256,
        CancellationToken cancellationToken)
    {
        if (contentLength > MaximumArtifactContentLength)
        {
            throw new InvalidDataException("The artifact exceeds the supported bounded custody size.");
        }
        var path = Path.Combine(Path.GetTempPath(), $"pegasus-custody-{Guid.NewGuid():N}.tmp");
        var staged = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long copied = 0;
            while (true)
            {
                var read = await content.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0)
                {
                    break;
                }
                copied = checked(copied + read);
                if (copied > contentLength)
                {
                    throw new InvalidDataException("Artifact length verification failed.");
                }
                hash.AppendData(buffer, 0, read);
                await staged.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (copied != contentLength
                || !string.Equals(actual, NormalizeHash(sha256), StringComparison.Ordinal))
            {
                throw new InvalidDataException("Artifact content verification failed.");
            }
            await staged.FlushAsync(cancellationToken);
            staged.Position = 0;
            return staged;
        }
        catch
        {
            await staged.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Checks a file Box has just created against the staged bytes it was made
    /// from: Box's answer must carry the file's SHA-1, and it must be the SHA-1
    /// of those bytes. The staged stream is left at its start, where the cache
    /// publish reads it.
    /// </summary>
    private static async Task VerifyCreatedUploadAsync(
        BoxContentClient.BoxItem file,
        Stream staged,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(file.Sha1))
        {
            throw new InvalidDataException("Box omitted the holding file SHA-1.");
        }
        using var hash = BoxContentClient.CreateSha1();
        var buffer = new byte[64 * 1024];
        staged.Position = 0;
        while (true)
        {
            var read = await staged.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                break;
            }
            hash.AppendData(buffer, 0, read);
        }
        staged.Position = 0;
        if (!string.Equals(
                Convert.ToHexStringLower(hash.GetHashAndReset()),
                file.Sha1,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Artifact content verification failed.");
        }
    }

    private static void Validate(CaseArtifactCustodyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var automaticPromotion = request.IsAutomaticIntakeEvidencePromotion;
        var hasCase = request.CaseId is { } caseId && caseId != Guid.Empty;
        var hasReceipt = request.IntakeReceiptId is { } receiptId && receiptId != Guid.Empty;
        if ((automaticPromotion
                ? !hasCase || !hasReceipt
                    || request.Actor.Kind != ActorKind.SystemWorker
                    || request.ExpectedCaseVersion is not { } expectedCaseVersion
                    || expectedCaseVersion < 0
                : hasCase == hasReceipt)
            || request.CaseId == Guid.Empty
            || request.IntakeReceiptId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.OccurrenceIdentity)
            || string.IsNullOrWhiteSpace(request.OperationKey)
            || string.IsNullOrWhiteSpace(request.FileName)
            || string.IsNullOrWhiteSpace(request.MediaType)
            || request.ContentLength < 0
            || !request.Content.CanRead)
        {
            throw new ArgumentException("A complete Case or holding artifact request is required.", nameof(request));
        }
        _ = NormalizeHash(request.Sha256);
    }

    private static void Validate(CaseArtifactVersionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CaseId == Guid.Empty
            || request.OccurrenceId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.FileName)
            || string.IsNullOrWhiteSpace(request.MediaType)
            || request.ContentLength < 0
            || !request.Content.CanRead)
        {
            throw new ArgumentException("A complete Case image version request is required.", nameof(request));
        }
        _ = NormalizeHash(request.Sha256);
    }

    private static string SafeName(string value) => CustodyNames.SafeName(Path.GetFileName(value));

    private static string NormalizeHash(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length != 64 || value.Any(character => !char.IsAsciiHexDigit(character)))
        {
            throw new ArgumentException("A SHA-256 hash is required.", nameof(value));
        }
        return value.ToLowerInvariant();
    }
}

/// <param name="FirstFailure">
/// The exception type of the first failed candidate in the run, or null when none failed.
/// </param>
public sealed record PendingArtifactCustodyReconciliationResult(
    int Candidates,
    int Confirmed,
    int Retained,
    int Failures,
    string? FirstFailure);

public sealed partial class ReconcilePendingArtifactCustody
{
    private readonly IDbContextFactory<PegasusDbContext> dbContextFactory;
    private readonly IDocumentContentStore contentStore;
    private readonly IIntakeArtifactStore artifactStore;
    private readonly TimeProvider timeProvider;
    private readonly IDocumentContentCachePublisher? cachePublisher;
    private readonly ILogger logger;
    private const string AttemptEvent = "ArtifactCustodyReconciliationAttempt";
    private const string RetainedOutcome = "Retained";
    private const string FailedOutcome = "Failed";

    /// <summary>
    /// The one retained attempt that delays the version like a failed filing:
    /// its Case has no Box root yet, so every sweep until it has one would
    /// retain it again and record one more row.
    /// </summary>
    private const string CaseRootUnavailableReason = "CaseRootUnavailable";

    public ReconcilePendingArtifactCustody(
        IDbContextFactory<PegasusDbContext> dbContextFactory,
        IDocumentContentStore contentStore,
        IIntakeArtifactStore artifactStore,
        TimeProvider? timeProvider = null,
        IDocumentContentCachePublisher? cachePublisher = null,
        ILogger<ReconcilePendingArtifactCustody>? logger = null)
    {
        this.dbContextFactory = dbContextFactory;
        this.contentStore = contentStore;
        this.artifactStore = artifactStore;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.cachePublisher = cachePublisher;
        this.logger = logger ?? NullLogger<ReconcilePendingArtifactCustody>.Instance;
    }
    public async Task<PendingArtifactCustodyReconciliationResult> ExecuteAsync(
        int maximumItems,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        // Left out before Take, so a version that is waiting does not use up one
        // of the slots that fresh work could have had.
        var waiting = await WaitingVersionIdsAsync(db, cancellationToken);
        // A version recorded moments ago is still being filed by the request
        // that recorded it; filing it here too races that upload in Box.
        var recordedBefore = timeProvider.GetUtcNow() - PendingCustodyRetryPolicy.InlineFilingGrace;
        var candidates = await (
            from version in db.Set<DocumentVersionEntity>().AsNoTracking()
            join document in db.Set<CaseDocumentEntity>().AsNoTracking()
                on version.DocumentId equals document.Id
            join occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
                on version.Id equals occurrence.VersionId
            join caseEntity in db.Cases.AsNoTracking()
                on document.CaseId equals caseEntity.Id
            where version.CustodyStatus == DocumentCustodyStatus.Pending
                && version.PendingContentStorageKey != null
                && version.CreatedAtUtc <= recordedBefore
                && !waiting.Contains(version.Id)
            let lastAttempt = db.Set<ActionHistoryEntity>()
                .Where(history => history.AggregateType == nameof(DocumentVersionEntity)
                    && history.AggregateId == version.Id.ToString()
                    && history.EventKind == AttemptEvent)
                .Max(history => (DateTimeOffset?)history.OccurredAtUtc)
            orderby lastAttempt == null descending, lastAttempt, version.CreatedAtUtc, version.Id
            select new { Version = version, Document = document, Occurrence = occurrence, Case = caseEntity })
            .Take(maximumItems)
            .ToArrayAsync(cancellationToken);
        var confirmed = 0; var retained = 0; var failures = 0;
        string? firstFailure = null;
        using var batch = contentStore is BoxDocumentContentStore boxStore
            ? boxStore.BeginFolderProofBatch()
            : NoCustodyBatch.Instance;
        foreach (var candidate in candidates)
        {
            var folderRoot = CaseCustodyFolders.RootOf(candidate.Case, candidate.Document);
            if (string.IsNullOrWhiteSpace(folderRoot))
            {
                await RecordAttemptAsync(candidate.Version.Id, RetainedOutcome, CaseRootUnavailableReason);
                retained++;
                continue;
            }
            var automaticPromotion = await AutomaticPromotionTargetAsync(
                db, candidate.Case.Id, candidate.Occurrence.OperationKey, cancellationToken);
            if (automaticPromotion is { IsCurrent: false })
            {
                await RecordAttemptAsync(candidate.Version.Id, RetainedOutcome, "AutomaticPromotionTargetChanged");
                retained++;
                continue;
            }
            try
            {
                var bytes = await artifactStore.ReadAsync(
                    candidate.Version.PendingContentStorageKey!,
                    cancellationToken)
                    ?? throw new FileNotFoundException("Pending artifact content is unavailable.");
                Verify(bytes.Span, candidate.Version.Sha256, candidate.Version.ContentLength);
                var address = new ManagedDocumentContentAddress(
                    candidate.Case.Id,
                    candidate.Case.Reference,
                    folderRoot,
                    candidate.Occurrence.Id,
                    candidate.Occurrence.Ordinal,
                    candidate.Document.Id,
                    candidate.Version.Id,
                    candidate.Version.Version,
                    candidate.Version.FileName,
                    candidate.Version.MediaType,
                    candidate.Version.BoxFileId,
                    candidate.Version.BoxVersionId,
                    await EfCaseArtifactCustody.SeriesBoxFileIdAsync(
                        db, candidate.Document, candidate.Version, cancellationToken));
                var write = await contentStore.StoreVersionAsync(
                    address, bytes, candidate.Version.Sha256, cancellationToken);
                if (write.Disposition == DocumentContentWriteDisposition.Deferred)
                {
                    // Nothing was filed; the next sweep tries again.
                    await RecordAttemptAsync(candidate.Version.Id, RetainedOutcome, "SeriesFileContended");
                    retained++;
                    continue;
                }
                if (contentStore is BoxDocumentContentStore
                    && (string.IsNullOrWhiteSpace(write.RemoteId)
                        || string.IsNullOrWhiteSpace(write.BoxVersionId)))
                {
                    throw new InvalidDataException("Recovered custody omitted the exact Box identity.");
                }
                await using var update = await dbContextFactory.CreateDbContextAsync(cancellationToken);
                // Serializable: the confirmation is decided on the receipt's
                // association, the Case's workflow and the pending version;
                // no one row covers them.
                await using var confirmation = await update.Database.BeginSerializableAsync(cancellationToken);
                await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(
                    update, candidate.Case.Id, cancellationToken);
                if (automaticPromotion is { } promotion
                    && !await IntakePromotionTarget.IsCurrentAsync(
                        update, candidate.Case.Id, promotion.ReceiptId, cancellationToken))
                {
                    await RecordAttemptAsync(candidate.Version.Id, RetainedOutcome, "AutomaticPromotionTargetChanged");
                    retained++;
                    continue;
                }
                // The Case still keeps the document's folder where the bytes were written.
                var caseAtRoot = update.Cases
                    .Where(caseValue => caseValue.Id == candidate.Case.Id)
                    .Where(CaseCustodyFolders.RootIs(candidate.Document, folderRoot));
                var changed = await update.Set<DocumentVersionEntity>()
                    .Where(value => value.Id == candidate.Version.Id
                        && value.CustodyStatus == DocumentCustodyStatus.Pending
                        && value.PendingContentStorageKey == candidate.Version.PendingContentStorageKey
                        && caseAtRoot.Any())
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(value => value.BoxFileId, write.RemoteId)
                        .SetProperty(value => value.BoxVersionId, write.BoxVersionId)
                        .SetProperty(value => value.CustodyStatus, DocumentCustodyStatus.Confirmed)
                        .SetProperty(value => value.PendingContentStorageKey, (string?)null),
                        cancellationToken);
                if (changed == 1)
                {
                    await EfCaseArtifactCustody.RecordConfirmedSourceChangeAsync(
                        update, candidate.Case.Id, candidate.Occurrence.OperationKey,
                        timeProvider.GetUtcNow(), cancellationToken);
                    if (automaticPromotion is { } completedPromotion)
                    {
                        await EfCaseArtifactCustody.RecordFiledIntakeAssetAsync(
                            update, completedPromotion.ReceiptId,
                            candidate.Occurrence.SourceOccurrenceIdentity,
                            write.RemoteId, write.BoxVersionId,
                            candidate.Case.CustodyRootRemoteId!, cancellationToken);
                        await EfCaseArtifactCustody.CompleteAutomaticPromotionIfReadyAsync(
                            update, candidate.Case.Id, completedPromotion.ReceiptId,
                            completedPromotion.ExpectedCaseVersion, timeProvider.GetUtcNow(), cancellationToken);
                    }
                    await confirmation.CommitAsync(cancellationToken);
                    confirmed++;
                    // The file is filed and confirmed, and its verified bytes are
                    // still in hand, so the cache copy is written now. It never throws.
                    if (cachePublisher is not null)
                    {
                        await cachePublisher.PublishAsync(
                            DocumentContentCacheKey.ForVersion(candidate.Version.Id),
                            bytes,
                            candidate.Version.Sha256,
                            cancellationToken);
                    }
                }
                else
                {
                    await RecordAttemptAsync(candidate.Version.Id, RetainedOutcome, "CustodyStateChanged");
                    retained++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                // The sweep swallows the failure, so this line is the only place that says why.
                LogAttemptFailed(
                    logger, candidate.Version.Id, exception.GetType().Name, exception.Message);
                await RecordAttemptAsync(
                    candidate.Version.Id,
                    FailedOutcome,
                    exception.GetType().Name);
                firstFailure ??= exception.GetType().Name;
                failures++;
            }
        }
        return new(candidates.Length, confirmed, retained, failures, firstFailure);
    }

    /// <summary>
    /// The pending versions still inside the wait that follows a failed filing
    /// or an attempt that found its Case with no Box root
    /// (<see cref="PendingCustodyRetryPolicy"/>). Only a version whose newest
    /// delaying attempt is newer than the longest wait and than any other
    /// retained outcome can wait, so the query reads a handful of rows at most.
    /// An attempt retained for another reason (a contended series file, a
    /// changed Case or promotion target) is tried again at the next sweep.
    /// </summary>
    private async Task<Guid[]> WaitingVersionIdsAsync(
        PegasusDbContext db,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var since = now - PendingCustodyRetryPolicy.LongestWait;
        var failedLately = await (
            from version in db.Set<DocumentVersionEntity>().AsNoTracking()
            where version.CustodyStatus == DocumentCustodyStatus.Pending
                && version.PendingContentStorageKey != null
            // Each let is a scalar over its own correlated subquery. A let that held
            // the attempts as a query would sit in the projection and EF cannot
            // translate a collection there.
            let lastFailed = db.Set<ActionHistoryEntity>()
                .Where(history => history.AggregateType == nameof(DocumentVersionEntity)
                    && history.AggregateId == version.Id.ToString()
                    && history.EventKind == AttemptEvent
                    && (history.Outcome == FailedOutcome
                        || (history.Outcome == RetainedOutcome
                            && history.Reason == CaseRootUnavailableReason)))
                .Max(history => (DateTimeOffset?)history.OccurredAtUtc)
            let lastRetained = db.Set<ActionHistoryEntity>()
                .Where(history => history.AggregateType == nameof(DocumentVersionEntity)
                    && history.AggregateId == version.Id.ToString()
                    && history.EventKind == AttemptEvent
                    && history.Outcome == RetainedOutcome
                    && history.Reason != CaseRootUnavailableReason)
                .Max(history => (DateTimeOffset?)history.OccurredAtUtc)
            where lastFailed > since && (lastRetained == null || lastRetained < lastFailed)
            select new
            {
                version.Id,
                LastFailedAtUtc = lastFailed,
                ConsecutiveFailures = db.Set<ActionHistoryEntity>()
                    .Count(history => history.AggregateType == nameof(DocumentVersionEntity)
                        && history.AggregateId == version.Id.ToString()
                        && history.EventKind == AttemptEvent
                        && (history.Outcome == FailedOutcome
                            || (history.Outcome == RetainedOutcome
                                && history.Reason == CaseRootUnavailableReason))
                        && (lastRetained == null || history.OccurredAtUtc > lastRetained))
            })
            .ToArrayAsync(cancellationToken);
        return failedLately
            .Where(item => PendingCustodyRetryPolicy.IsWaiting(
                item.ConsecutiveFailures, item.LastFailedAtUtc!.Value, now))
            .Select(item => item.Id)
            .ToArray();
    }

    private static async Task<AutomaticPromotionTarget?> AutomaticPromotionTargetAsync(
        PegasusDbContext db,
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        if (!EfCaseArtifactCustody.TryGetAutomaticPromotionReceiptId(
                operationKey, caseId, out var receiptId))
        {
            return null;
        }
        var plan = await db.IntakeMutationHistory.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationKey
                == AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId), cancellationToken);
        if (plan?.CaseId != caseId)
        {
            return new(receiptId, 0, false);
        }
        var target = await IntakePromotionTarget.EvaluateAsync(db, caseId, receiptId, cancellationToken);
        return target.Disposition == CaseFilingTargetDisposition.Current
            ? new(receiptId, target.Version, true)
            : new(receiptId, 0, false);
    }

    private sealed record AutomaticPromotionTarget(
        Guid ReceiptId,
        long ExpectedCaseVersion,
        bool IsCurrent);

    /// <summary>
    /// Records one attempt. A record that cannot be written costs that item its
    /// attempt row (so it is tried again next sweep) and is named in the log; it
    /// never stops the other candidates.
    /// </summary>
    private async Task RecordAttemptAsync(Guid versionId, string outcome, string reason)
    {
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
            db.Add(new ActionHistoryEntity
            {
                Id = Guid.NewGuid(),
                AggregateType = nameof(DocumentVersionEntity),
                AggregateId = versionId.ToString(),
                EventKind = AttemptEvent,
                ActorKind = nameof(ActorKind.SystemWorker),
                ActorSubjectId = "artifact-custody-reconciliation",
                ActorRolesJson = "[]",
                OccurredAtUtc = timeProvider.GetUtcNow(),
                Outcome = outcome,
                CorrelationId = versionId.ToString(),
                Reason = reason
            });
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogAttemptNotRecorded(logger, versionId, exception.GetType().Name, exception.Message);
        }
    }

    // The version id is the attempt row's correlation id; no Case, document name,
    // actor or content value is logged.
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Pending artifact custody recovery failed for version {VersionId}: {ExceptionType}: {ExceptionMessage}")]
    private static partial void LogAttemptFailed(
        ILogger logger, Guid versionId, string exceptionType, string exceptionMessage);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The custody attempt for version {VersionId} could not be recorded: {ExceptionType}: {ExceptionMessage}")]
    private static partial void LogAttemptNotRecorded(
        ILogger logger, Guid versionId, string exceptionType, string exceptionMessage);

    private static void Verify(ReadOnlySpan<byte> bytes, string expectedHash, long expectedLength)
    {
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (bytes.Length != expectedLength
            || !string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Pending artifact content verification failed.");
        }
    }
}
