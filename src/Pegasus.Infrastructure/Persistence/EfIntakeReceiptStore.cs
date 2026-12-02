using System.Text.Json;
using Pegasus.Core.Intake;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfIntakeReceiptStore(IDbContextFactory<PegasusDbContext> contextFactory)
    : IIntakeReceiptStore, IIntakeReceiptQueries
{
    private const int JsonVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<IntakeReceipt> StoreAsync(
        IntakeReceiptDraft draft,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => StoreOnceAsync(draft, token),
            cancellationToken,
            StoreConcurrencyRetry.IsDeadlockOrKeyCollision,
            async token =>
            {
                var duplicate = await FindBySourceIdentityAsync(draft.SourceIdentity, token);
                if (duplicate is null)
                {
                    return null;
                }

                EnsureMatchingContent(duplicate.SourceHash, draft.SourceHash);
                return duplicate with { IsDuplicate = true };
            });
    public async Task<IntakeReceipt> ReplaceEvaluationAsync(
        IntakeReceiptDraft draft,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var channelCode = ToCode(draft.SourceIdentity.Channel);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The receipt row is the first lock, so a staff change to it waits for
        // the re-evaluation or is read by it. SELECT * reads the row itself,
        // so the lock is on the row and not only on the source-identity index.
        await context.Database.ExecuteSqlAsync(
            $"""
            SELECT * FROM [IntakeReceipts] WITH (UPDLOCK, HOLDLOCK)
            WHERE [SourceChannel] = {channelCode}
              AND [ExternalReceiptToken] = {draft.SourceIdentity.ExternalReceiptToken}
            """,
            cancellationToken);
        var receipt = await context.IntakeReceipts
            .Include(item => item.Assets)
            .Include(item => item.InstructionDraft)
            .Include(item => item.MailRouteDecision)
            .Include(item => item.MailClassificationDecision)
            .Include(item => item.CaseMatchDecision)
            .Include(item => item.ManualAssociation)
            .AsSplitQuery()
            .SingleOrDefaultAsync(
                item => item.SourceChannel == channelCode
                    && item.ExternalReceiptToken == draft.SourceIdentity.ExternalReceiptToken,
                cancellationToken)
            ?? throw new InvalidDataException(
                "The intake receipt selected for re-evaluation does not exist.");
        EnsureMatchingContent(receipt.SourceHash, draft.SourceHash);

        var retainedSource = receipt.Assets
            .Where(item => item.Kind == ToCode(IntakeAssetKind.Source)
                && item.Disposition == ToCode(IntakeAssetDisposition.Source))
            .Take(2)
            .ToArray();
        var evaluatedSource = draft.AssetRecords
            .Where(item => item.Kind == IntakeAssetKind.Source
                && item.Disposition == IntakeAssetDisposition.Source)
            .Take(2)
            .ToArray();
        if (retainedSource.Length != 1
            || evaluatedSource.Length != 1
            || retainedSource[0].ContentLength != evaluatedSource[0].ContentLength
            || !string.Equals(
                retainedSource[0].ContentHash,
                evaluatedSource[0].ContentHash,
                StringComparison.Ordinal)
            || !string.Equals(
                retainedSource[0].StorageKey,
                evaluatedSource[0].StorageKey,
                StringComparison.Ordinal))
        {
            throw new IntakeArtifactIntegrityException();
        }

        // The originals of the three versioned decision records are preserved in the
        // re-evaluation event before the in-place replacement below: a rule change never
        // silently erases the decision history it supersedes.
        var priorDecisions = new
        {
            MailRoute = receipt.MailRouteDecision is null
                ? null
                : MapMailRouteDecision(receipt.MailRouteDecision),
            MailClassification = receipt.MailClassificationDecision is null
                ? null
                : MapMailClassificationDecision(receipt.MailClassificationDecision),
            CaseMatch = receipt.CaseMatchDecision is null
                ? null
                : MapCaseMatchDecision(receipt.CaseMatchDecision)
        };

        receipt.ProcessedAtUtc = draft.ProcessedAtUtc;
        receipt.SourceReaderKey = draft.SourceReaderKey;
        receipt.SourceReaderVersion = draft.SourceReaderVersion;
        receipt.ExtractionPolicyKey = draft.ExtractionPolicyKey;
        receipt.ExtractionPolicyVersion = draft.ExtractionPolicyVersion;
        receipt.Decision = ToCode(draft.Decision);
        receipt.DecisionReason = draft.DecisionReason;
        receipt.EvidenceJson = SerializeEvidence(draft.Evidence);
        receipt.FieldsJson = SerializeFields(draft.Fields);
        receipt.OcrCandidatesJson = SerializeEnvelope(draft.ScannedPdfPages);
        receipt.FailureCode = draft.FailureCode;
        receipt.FailureReason = draft.FailureReason;
        receipt.DeclaredCaseId = draft.DeclaredCaseId;
        receipt.DeclaredDocumentType = draft.DeclaredDocumentType?.ToString();
        ApplyInstructionDraft(context, receipt, draft.InstructionDraft);
        ApplyMailRouteDecision(context, receipt, draft.MailRouteDecision);
        ApplyMailClassificationDecision(
            context,
            receipt,
            draft.MailClassificationDecision,
            draft.Actor,
            draft.ProcessedAtUtc);
        ApplyCaseMatchDecision(context, receipt, draft.CaseMatchDecision);
        AppendNewDerivedAssets(context, receipt, draft.AssetRecords);
        await ReplaceSearchDocumentsAsync(context, receipt, draft.SearchDocumentRecords, cancellationToken);
        receipt.Version++;

        context.IntakeReceiptEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receipt.Id,
            EventType = "intake_receipt_reevaluated",
            Actor = draft.Actor,
            OccurredAtUtc = draft.ProcessedAtUtc,
            DetailsJson = SerializeEnvelope(new
            {
                Decision = receipt.Decision,
                receipt.Version,
                receipt.ExtractionPolicyKey,
                receipt.ExtractionPolicyVersion,
                PriorDecisions = priorDecisions
            })
        });

        var acceptedCaseId = await context.CaseIntakeLinks
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == receipt.Id)
            .Select(item => (Guid?)item.CaseId)
            .SingleOrDefaultAsync(cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(receipt, false, acceptedCaseId);
    }

    /// <summary>
    /// One keyset page of received items, newest first, strictly after the
    /// caller's recorded position.
    ///
    /// The order is (ReceivedAtUtc DESC, Id DESC). The id is not decoration:
    /// two receipts can share a millisecond, and without it a page boundary
    /// that falls between them either drops one or serves it twice, silently,
    /// for ever.
    /// </summary>
    public async Task<KeysetPage<IntakeReceiptSummary>> ListByCursorAsync(
        IntakeDecision? decision,
        KeysetPosition? after,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);

        var matches = context.IntakeReceipts.AsNoTracking();
        if (decision is { } requested)
        {
            var code = ToCode(requested);
            matches = matches.Where(item => item.Decision == code);
        }

        if (after is { } position)
        {
            // Descending order, so "after" means strictly older: an equal
            // timestamp continues at a strictly smaller id. Written as two
            // comparisons rather than a tuple so SQL Server translates it and
            // the index on (ReceivedAtUtc, Id) is used.
            matches = matches.Where(item =>
                item.ReceivedAtUtc < position.SortKey
                || (item.ReceivedAtUtc == position.SortKey
                    && item.Id.CompareTo(position.Id) < 0));
        }

        // One row beyond the page: its presence is what says another page
        // exists, without a second count query that could disagree with it.
        var rows = await matches
            .OrderByDescending(item => item.ReceivedAtUtc)
            .ThenByDescending(item => item.Id)
            .Take(limit + 1)
            .Select(item => new SummaryRow(
                item.Id,
                item.SourceFileName,
                item.ReceivedAtUtc,
                item.Decision,
                item.FailureReason,
                item.EvidenceJson,
                item.MailRouteDecision!.EffectiveSenderAddress))
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > limit;
        var page = rows.Take(limit).ToArray();
        var summaries = await EnrichAsync(context, page, cancellationToken);
        var next = hasMore && page.Length > 0
            ? new KeysetPosition(page[^1].ReceivedAtUtc, page[^1].Id)
            : null;
        return new(summaries, next);
    }

    private sealed record SummaryRow(
        Guid Id,
        string SourceFileName,
        DateTimeOffset ReceivedAtUtc,
        string Decision,
        string? FailureReason,
        string EvidenceJson,
        string? Sender);

    /// <summary>
    /// Adds the case link and allocation state to one page of rows with one
    /// query each, never one per row.
    /// </summary>
    private static async Task<IReadOnlyList<IntakeReceiptSummary>> EnrichAsync(
        PegasusDbContext context,
        IReadOnlyList<SummaryRow> rows,
        CancellationToken cancellationToken)
    {
        var receiptIds = rows.Select(item => item.Id).ToArray();
        if (receiptIds.Length == 0)
        {
            return [];
        }

        var cases = await context.IntakeManualAssociations
            .AsNoTracking()
            .Where(association => association.IsActive
                && receiptIds.Contains(association.IntakeReceiptId))
            .Select(association => new
            {
                association.IntakeReceiptId,
                association.CaseId,
                association.Case.Reference
            })
            .ToDictionaryAsync(item => item.IntakeReceiptId, cancellationToken);
        var allocationStates = await GetAllocationStatesAsync(context, receiptIds, cancellationToken);

        return rows.Select(item =>
        {
            cases.TryGetValue(item.Id, out var linkedCase);
            allocationStates.TryGetValue(item.Id, out var allocationState);
            return new IntakeReceiptSummary(
                item.Id,
                item.SourceFileName,
                item.ReceivedAtUtc,
                ParseDecision(item.Decision),
                item.FailureReason,
                item.Sender,
                ReadSubject(item.EvidenceJson),
                linkedCase?.CaseId,
                linkedCase?.Reference,
                allocationState);
        }).ToArray();
    }

    public async Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        (await GetManyAsync([id], cancellationToken)).SingleOrDefault();

    /// <summary>
    /// Four queries whatever the number of receipts: the receipts with their
    /// one-to-one parts, their Assets, their accepted Cases and their latest
    /// allocation attempts.
    /// </summary>
    public async Task<IReadOnlyList<IntakeReceipt>> GetManyAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken)
    {
        var receiptIds = ids.Distinct().ToArray();
        if (receiptIds.Length == 0)
        {
            return [];
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entities = await context.IntakeReceipts
            .AsNoTracking()
            .Include(item => item.Assets)
            .Include(item => item.InstructionDraft)
            .Include(item => item.MailRouteDecision)
            .Include(item => item.MailClassificationDecision)
            .Include(item => item.CaseMatchDecision)
            .Include(item => item.ManualAssociation)
            .ThenInclude(item => item!.Case)
            .AsSplitQuery()
            .Where(item => receiptIds.Contains(item.Id))
            .ToListAsync(cancellationToken);
        if (entities.Count == 0)
        {
            return [];
        }

        var acceptedCases = await context.CaseIntakeLinks
            .AsNoTracking()
            .Where(item => receiptIds.Contains(item.IntakeReceiptId))
            .Select(item => new { item.IntakeReceiptId, item.CaseId, item.Case.Reference })
            .ToDictionaryAsync(item => item.IntakeReceiptId, cancellationToken);
        var allocationStates = await GetAllocationStatesAsync(context, receiptIds, cancellationToken);
        var entitiesById = entities.ToDictionary(item => item.Id);
        return receiptIds
            .Where(entitiesById.ContainsKey)
            .Select(id =>
            {
                var entity = entitiesById[id];
                acceptedCases.TryGetValue(id, out var acceptedCase);
                allocationStates.TryGetValue(id, out var allocationState);
                return Map(
                    entity,
                    false,
                    acceptedCase?.CaseId,
                    allocationState,
                    acceptedCase?.Reference,
                    entity.ManualAssociation is { IsActive: true } association
                        ? association.Case.Reference
                        : null);
            })
            .ToArray();
    }

    public async Task<IntakeReceipt?> FindBySourceIdentityAsync(
        IntakeSourceIdentity sourceIdentity,
        CancellationToken cancellationToken)
    {
        var channelCode = ToCode(sourceIdentity.Channel);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.IntakeReceipts
            .AsNoTracking()
            .Include(item => item.Assets)
            .Include(item => item.InstructionDraft)
            .Include(item => item.MailRouteDecision)
            .Include(item => item.MailClassificationDecision)
            .Include(item => item.CaseMatchDecision)
            .Include(item => item.ManualAssociation)
            .ThenInclude(item => item!.Case)
            .AsSplitQuery()
            .SingleOrDefaultAsync(
                item => item.SourceChannel == channelCode
                    && item.ExternalReceiptToken == sourceIdentity.ExternalReceiptToken,
                cancellationToken);
        if (entity is null)
        {
            return null;
        }

        var acceptedCase = await context.CaseIntakeLinks
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == entity.Id)
            .Select(item => new { item.CaseId, item.Case.Reference })
            .SingleOrDefaultAsync(cancellationToken);
        var allocationState = await GetAllocationStateAsync(context, entity.Id, cancellationToken);
        return Map(
            entity,
            false,
            acceptedCase?.CaseId,
            allocationState,
            acceptedCase?.Reference,
            entity.ManualAssociation is { IsActive: true } association
                ? association.Case.Reference
                : null);
    }

    public async Task<IntakeAssetRecord?> GetAssetAsync(
        Guid receiptId,
        Guid assetId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.IntakeAssets
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.IntakeReceiptId == receiptId && item.Id == assetId,
                cancellationToken);
        return entity is null ? null : MapAsset(entity);
    }

    private async Task<IntakeReceipt> StoreOnceAsync(
        IntakeReceiptDraft draft,
        CancellationToken cancellationToken)
    {
        var channelCode = ToCode(draft.SourceIdentity.Channel);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        var existingQuery = context.IntakeReceipts
            .AsNoTracking()
            .Include(item => item.Assets)
            .Include(item => item.InstructionDraft)
            .Include(item => item.MailRouteDecision)
            .Include(item => item.MailClassificationDecision)
            .Include(item => item.CaseMatchDecision)
            .Include(item => item.ManualAssociation);
        if (context.Database.IsSqlServer())
        {
            existingQuery = context.IntakeReceipts
                .FromSqlInterpolated($"""
                    SELECT *
                    FROM [IntakeReceipts] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [SourceChannel] = {channelCode}
                      AND [ExternalReceiptToken] = {draft.SourceIdentity.ExternalReceiptToken}
                """)
                .AsNoTracking()
                .Include(item => item.Assets)
                .Include(item => item.InstructionDraft)
                .Include(item => item.MailRouteDecision)
            .Include(item => item.MailClassificationDecision)
            .Include(item => item.CaseMatchDecision)
                .Include(item => item.ManualAssociation);
        }

        var existing = await existingQuery.SingleOrDefaultAsync(
            item => item.SourceChannel == channelCode
                && item.ExternalReceiptToken == draft.SourceIdentity.ExternalReceiptToken,
            cancellationToken);
        if (existing is not null)
        {
            EnsureMatchingContent(existing.SourceHash, draft.SourceHash);
            return Map(existing, true);
        }

        var receipt = new IntakeReceiptEntity
        {
            Id = Guid.NewGuid(),
            SourceFileName = draft.SourceFileName,
            MediaType = draft.MediaType,
            SourceLength = draft.SourceLength,
            SourceHash = draft.SourceHash,
            SourceChannel = channelCode,
            ExternalReceiptToken = draft.SourceIdentity.ExternalReceiptToken,
            ReceivedAtUtc = draft.ReceivedAtUtc,
            ProcessedAtUtc = draft.ProcessedAtUtc,
            SourceReaderKey = draft.SourceReaderKey,
            SourceReaderVersion = draft.SourceReaderVersion,
            ExtractionPolicyKey = draft.ExtractionPolicyKey,
            ExtractionPolicyVersion = draft.ExtractionPolicyVersion,
            Decision = ToCode(draft.Decision),
            DecisionReason = draft.DecisionReason,
            EvidenceJson = SerializeEvidence(draft.Evidence),
            FieldsJson = SerializeFields(draft.Fields),
            OcrCandidatesJson = SerializeEnvelope(draft.ScannedPdfPages),
            FailureCode = draft.FailureCode,
            FailureReason = draft.FailureReason,
            DeclaredCaseId = draft.DeclaredCaseId,
            DeclaredDocumentType = draft.DeclaredDocumentType?.ToString()
        };
        if (draft.InstructionDraft is not null)
        {
            receipt.InstructionDraft = new()
            {
                IntakeReceiptId = receipt.Id,
                IntakeReceipt = receipt,
                SuggestedPrincipalCode = draft.InstructionDraft.SuggestedPrincipalCode,
                ClaimantName = draft.InstructionDraft.ClaimantName,
                ClaimNumber = draft.InstructionDraft.ClaimNumber,
                VehicleRegistration = draft.InstructionDraft.VehicleRegistration,
                VehicleMake = draft.InstructionDraft.VehicleMake,
                VehicleModel = draft.InstructionDraft.VehicleModel,
                VehicleMileage = draft.InstructionDraft.VehicleMileage,
                AccidentCircumstances = draft.InstructionDraft.AccidentCircumstances,
                DateOfIncident = draft.InstructionDraft.DateOfIncident,
                InspectionDate = draft.InstructionDraft.InspectionDate,
                InspectionAddress = draft.InstructionDraft.InspectionAddress,
                VehicleMileageUnit = draft.InstructionDraft.VehicleMileageUnit,
                VatStatus = draft.InstructionDraft.VatStatus,
                ClaimantAddress = draft.InstructionDraft.ClaimantAddress,
                ClaimantContactNumber = draft.InstructionDraft.ClaimantContactNumber,
                Notes = draft.InstructionDraft.Notes
            };
        }

        if (draft.MailRouteDecision is not null)
        {
            receipt.MailRouteDecision = MapMailRouteDecision(draft.MailRouteDecision, receipt);
        }

        if (draft.MailClassificationDecision is not null)
        {
            receipt.MailClassificationDecision =
                MapMailClassificationDecision(draft.MailClassificationDecision, receipt);
            receipt.MailClassificationDecision.DecidedByActor = draft.Actor;
            receipt.MailClassificationDecision.DecidedAtUtc = draft.ProcessedAtUtc;
        }

        if (draft.CaseMatchDecision is not null)
        {
            receipt.CaseMatchDecision = MapCaseMatchDecision(draft.CaseMatchDecision, receipt);
        }

        receipt.Assets.AddRange(draft.AssetRecords.Select(asset => new IntakeAssetEntity
        {
            Id = asset.Id,
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            SourceLabel = asset.SourceLabel,
            FileName = asset.FileName,
            MediaType = asset.MediaType,
            Kind = ToCode(asset.Kind),
            Disposition = ToCode(asset.Disposition),
            ContentLength = asset.ContentLength,
            ContentHash = asset.ContentHash,
            StorageKey = asset.StorageKey,
            PageNumber = asset.PageNumber,
            BoundsJson = asset.Bounds is null ? null : SerializeEnvelope(asset.Bounds),
            WidthPixels = asset.WidthPixels,
            HeightPixels = asset.HeightPixels
        }));
        AddSearchDocuments(receipt, draft.SearchDocumentRecords);
        context.IntakeReceipts.Add(receipt);
        context.IntakeReceiptEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receipt.Id,
            EventType = "intake_receipt_recorded",
            Actor = draft.Actor,
            OccurredAtUtc = draft.ProcessedAtUtc,
            DetailsJson = SerializeEnvelope(new IntakeReceiptEventDetails(
                ToCode(draft.Decision),
                channelCode,
                draft.SourceIdentity.ExternalReceiptToken,
                draft.SourceHash))
        });

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(receipt, false);
    }

    /// <summary>
    /// Takes the receipt's row <c>UPDLOCK, HOLDLOCK</c> for the rest of the
    /// caller's transaction, so writes that decide from the receipt's state
    /// queue on it.
    /// </summary>
    internal static Task LockAsync(
        PegasusDbContext context,
        Guid receiptId,
        CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [IntakeReceipts] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {receiptId}",
            cancellationToken);

    internal static IntakeReceipt Map(
        IntakeReceiptEntity entity,
        bool isDuplicate,
        Guid? acceptedCaseId = null,
        IntakeAllocationState? allocationState = null,
        string? acceptedCaseReference = null,
        string? manualLinkedCaseReference = null)
    {
        var fields = DeserializeFields(entity.FieldsJson);
        return new(
            entity.Id,
            entity.SourceFileName,
            entity.MediaType,
            entity.SourceLength,
            entity.SourceHash,
            new(ParseSourceChannel(entity.SourceChannel), entity.ExternalReceiptToken),
            entity.ReceivedAtUtc,
            entity.ProcessedAtUtc,
            ParseDecision(entity.Decision),
            entity.DecisionReason,
            DeserializeEvidence(entity.EvidenceJson),
            fields,
            entity.InstructionDraft is null ? null : MapInstructionDraft(entity.InstructionDraft),
            fields.Where(field => field.Candidates.Count == 0).Select(field => field.Name).ToArray(),
            entity.FailureCode,
            entity.FailureReason,
            isDuplicate,
            entity.SourceReaderKey,
            entity.SourceReaderVersion,
            entity.ExtractionPolicyKey,
            entity.ExtractionPolicyVersion,
            entity.Assets.OrderBy(asset => asset.Id).Select(MapAsset).ToArray(),
            DeserializeEnvelope<IReadOnlyList<ScannedPdfOcrCandidate>>(entity.OcrCandidatesJson) ?? [],
            entity.MailRouteDecision is null ? null : MapMailRouteDecision(entity.MailRouteDecision),
            entity.Version,
            acceptedCaseId,
            entity.ManualAssociation is { IsActive: true } association ? association.CaseId : null,
            entity.ManualAssociation?.Version,
            entity.MailClassificationDecision is null
                ? null
                : MapMailClassificationDecision(entity.MailClassificationDecision),
            entity.CaseMatchDecision is null
                ? null
                : MapCaseMatchDecision(entity.CaseMatchDecision),
            allocationState,
            acceptedCaseReference,
            manualLinkedCaseReference,
            entity.ManualAssociation is { IsActive: true } activeAssociation
                && Enum.TryParse<ActorKind>(activeAssociation.ActorKind, ignoreCase: false, out var associationActorKind)
                ? associationActorKind
                : null,
            entity.ManualAssociation is { IsActive: true } activeAssociationKey
                ? activeAssociationKey.LastOperationKey
                : null,
            entity.DeclaredCaseId,
            entity.MailClassificationDecision?.Version,
            ParseDeclaredDocumentType(entity.DeclaredDocumentType));
    }

    /// <summary>The stored type name back to its value; a null or unknown name is no choice.</summary>
    internal static DocumentSemanticRole? ParseDeclaredDocumentType(string? stored) =>
        Enum.TryParse<DocumentSemanticRole>(stored, ignoreCase: false, out var type) && Enum.IsDefined(type)
            ? type
            : null;

    private static async Task<IntakeAllocationState?> GetAllocationStateAsync(
        PegasusDbContext context,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        var attempt = await context.IntakeAllocationAttempts
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId)
            .OrderByDescending(item => item.AttemptNumber)
            .FirstOrDefaultAsync(cancellationToken);
        return attempt is null
            ? null
            : IntakeAllocationState.FromAttempt(EfIntakeAllocationStore.Map(attempt));
    }

    /// <summary>The latest allocation attempt of each receipt, one query for all of them.</summary>
    private static async Task<Dictionary<Guid, IntakeAllocationState>> GetAllocationStatesAsync(
        PegasusDbContext context,
        Guid[] receiptIds,
        CancellationToken cancellationToken) =>
        (await context.IntakeAllocationAttempts
            .AsNoTracking()
            .Where(item => receiptIds.Contains(item.IntakeReceiptId)
                && item.AttemptNumber == context.IntakeAllocationAttempts
                    .Where(other => other.IntakeReceiptId == item.IntakeReceiptId)
                    .Max(other => other.AttemptNumber))
            .ToListAsync(cancellationToken))
            .ToDictionary(
                item => item.IntakeReceiptId,
                item => IntakeAllocationState.FromAttempt(EfIntakeAllocationStore.Map(item)));

    private static InstructionDraft MapInstructionDraft(InstructionDraftEntity entity) => new(
        entity.SuggestedPrincipalCode,
        entity.ClaimantName,
        entity.ClaimNumber,
        entity.VehicleRegistration,
        entity.VehicleMake,
        entity.VehicleModel,
        entity.VehicleMileage,
        entity.AccidentCircumstances,
        entity.DateOfIncident,
        entity.InspectionAddress,
        entity.InspectionDate,
        entity.VehicleMileageUnit,
        entity.VatStatus,
        entity.ClaimantAddress,
        entity.ClaimantContactNumber,
        entity.Notes);

    private static IntakeMailRouteDecisionEntity MapMailRouteDecision(
        MailRouteEvaluationResult decision,
        IntakeReceiptEntity receipt) =>
        new()
        {
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            Disposition = ToCode(decision.Disposition),
            RouteOwnerCode = decision.SelectedRoute?.RouteOwnerCode,
            RouteKind = decision.SelectedRoute is null ? null : ToCode(decision.SelectedRoute.Kind),
            PrincipalCode = decision.SelectedRoute?.PrincipalCode,
            PredicatesJson = SerializeEnvelope(decision.Predicates),
            Reason = decision.Reason,
            PolicyKey = decision.PolicyKey,
            PolicyVersion = decision.PolicyVersion,
            TransportIdentitiesJson = SerializeEnvelope(decision.TransportIdentities),
            OriginalIdentitiesJson = SerializeEnvelope(decision.OriginalIdentities),
            EffectiveSenderAddress = decision.EffectiveSender?.Address,
            EffectiveSenderSourceLabel = decision.EffectiveSender?.SourceLabel
        };
    private static IntakeMailClassificationDecisionEntity MapMailClassificationDecision(
        MailClassificationResult decision,
        IntakeReceiptEntity receipt) =>
        new()
        {
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            Outcome = ToCode(decision.Outcome),
            Category = decision.Category is { } category ? MailCategories.Code(category) : null,
            CaseType = decision.CaseType is null ? null : CaseTypeCodes.ToCode(decision.CaseType.Value),
            IsReplyContext = decision.IsReplyContext,
            OpensQuery = decision.OpensQuery,
            PredicatesJson = SerializeEnvelope(decision.Predicates),
            Reason = decision.Reason,
            PolicyKey = decision.PolicyKey,
            PolicyVersion = decision.PolicyVersion,
            StandaloneAuditReportAssetSourceLabel = decision.StandaloneAuditReport?.AssetSourceLabel,
            StandaloneAuditReportAssessment = decision.StandaloneAuditReport is { } report
                ? ToCode(report.Assessment)
                : null,
            DecidedByActor = string.Empty,
            DecidedAtUtc = receipt.ProcessedAtUtc
        };

    internal static MailClassificationResult MapMailClassificationDecision(
        IntakeMailClassificationDecisionEntity entity)
    {
        MailCategory? category = entity.Category is null ? null : MailCategories.Parse(entity.Category);

        var hasAnyAuditReportValue = entity.StandaloneAuditReportAssetSourceLabel is not null
            || entity.StandaloneAuditReportAssessment is not null;
        var hasCompleteAuditReport = entity.StandaloneAuditReportAssetSourceLabel is not null
            && entity.StandaloneAuditReportAssessment is not null;
        if (hasAnyAuditReportValue != hasCompleteAuditReport)
        {
            throw new InvalidDataException(
                "The persisted standalone Audit report evaluation is incomplete.");
        }

        return new(
            ParseMailClassificationOutcome(entity.Outcome),
            category,
            DeserializeEnvelope<IReadOnlyList<MailClassificationPredicateResult>>(entity.PredicatesJson),
            entity.Reason,
            entity.PolicyKey,
            entity.PolicyVersion,
            entity.CaseType is null ? null : CaseTypeCodes.Parse(entity.CaseType),
            hasCompleteAuditReport
                ? new(
                    entity.StandaloneAuditReportAssetSourceLabel!,
                    AuditAssessmentCode.Parse(entity.StandaloneAuditReportAssessment!))
                : null,
            entity.IsReplyContext,
            entity.OpensQuery);
    }

    internal static void ApplyMailClassificationDecision(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        MailClassificationResult? decision,
        string actor,
        DateTimeOffset decidedAtUtc)
    {
        // A correction (a version above one) is the accepted decision: automated
        // re-evaluation neither overwrites nor removes it, so its permanent
        // history cannot go with it.
        if (receipt.MailClassificationDecision is { Version: > 1 })
        {
            return;
        }

        if (decision is null)
        {
            if (receipt.MailClassificationDecision is not null)
            {
                context.Remove(receipt.MailClassificationDecision);
                receipt.MailClassificationDecision = null;
            }
            return;
        }

        var replacement = MapMailClassificationDecision(decision, receipt);
        if (receipt.MailClassificationDecision is null)
        {
            replacement.DecidedByActor = actor;
            replacement.DecidedAtUtc = decidedAtUtc;
            receipt.MailClassificationDecision = replacement;
            return;
        }

        var entity = receipt.MailClassificationDecision;
        entity.Outcome = replacement.Outcome;
        entity.Category = replacement.Category;
        entity.CaseType = replacement.CaseType;
        entity.IsReplyContext = replacement.IsReplyContext;
        entity.OpensQuery = replacement.OpensQuery;
        entity.PredicatesJson = replacement.PredicatesJson;
        entity.Reason = replacement.Reason;
        entity.PolicyKey = replacement.PolicyKey;
        entity.PolicyVersion = replacement.PolicyVersion;
        entity.StandaloneAuditReportAssetSourceLabel = replacement.StandaloneAuditReportAssetSourceLabel;
        entity.StandaloneAuditReportAssessment = replacement.StandaloneAuditReportAssessment;
        entity.DecidedByActor = actor;
        entity.DecidedAtUtc = decidedAtUtc;
    }

    private static IntakeCaseMatchDecisionEntity MapCaseMatchDecision(
        CaseMatchEvaluationResult decision,
        IntakeReceiptEntity receipt) =>
        new()
        {
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            Outcome = ToCode(decision.Outcome),
            MatchedCaseId = decision.MatchedCaseId,
            RedirectedFromCaseId = decision.RedirectedFromCaseId,
            MatchKeysJson = SerializeEnvelope(decision.Keys),
            CandidatesJson = SerializeEnvelope(decision.Candidates),
            Reason = decision.Reason,
            PolicyKey = decision.PolicyKey,
            PolicyVersion = decision.PolicyVersion
        };

    private static CaseMatchEvaluationResult MapCaseMatchDecision(
        IntakeCaseMatchDecisionEntity entity) =>
        new(
            ParseCaseMatchOutcome(entity.Outcome),
            entity.MatchedCaseId,
            entity.RedirectedFromCaseId,
            DeserializeEnvelope<CaseMatchKeys>(entity.MatchKeysJson)
                ?? new(null, null, null, null, null),
            DeserializeEnvelope<IReadOnlyList<CaseMatchCandidateEvaluation>>(entity.CandidatesJson)
                ?? [],
            entity.Reason,
            entity.PolicyKey,
            entity.PolicyVersion);

    private static void ApplyCaseMatchDecision(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        CaseMatchEvaluationResult? decision)
    {
        if (decision is null)
        {
            if (receipt.CaseMatchDecision is not null)
            {
                context.Remove(receipt.CaseMatchDecision);
                receipt.CaseMatchDecision = null;
            }
            return;
        }

        var replacement = MapCaseMatchDecision(decision, receipt);
        if (receipt.CaseMatchDecision is null)
        {
            receipt.CaseMatchDecision = replacement;
            return;
        }

        var entity = receipt.CaseMatchDecision;
        entity.Outcome = replacement.Outcome;
        entity.MatchedCaseId = replacement.MatchedCaseId;
        entity.RedirectedFromCaseId = replacement.RedirectedFromCaseId;
        entity.MatchKeysJson = replacement.MatchKeysJson;
        entity.CandidatesJson = replacement.CandidatesJson;
        entity.Reason = replacement.Reason;
        entity.PolicyKey = replacement.PolicyKey;
        entity.PolicyVersion = replacement.PolicyVersion;
    }

    private static void ApplyInstructionDraft(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        InstructionDraft? draft)
    {
        if (draft is null)
        {
            if (receipt.InstructionDraft is not null)
            {
                context.Remove(receipt.InstructionDraft);
                receipt.InstructionDraft = null;
            }
            return;
        }

        var entity = receipt.InstructionDraft ?? new InstructionDraftEntity
        {
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt
        };
        entity.SuggestedPrincipalCode = draft.SuggestedPrincipalCode;
        entity.ClaimantName = draft.ClaimantName;
        entity.ClaimNumber = draft.ClaimNumber;
        entity.VehicleRegistration = draft.VehicleRegistration;
        entity.VehicleMake = draft.VehicleMake;
        entity.VehicleModel = draft.VehicleModel;
        entity.VehicleMileage = draft.VehicleMileage;
        entity.AccidentCircumstances = draft.AccidentCircumstances;
        entity.DateOfIncident = draft.DateOfIncident;
        entity.InspectionAddress = draft.InspectionAddress;
        entity.InspectionDate = draft.InspectionDate;
        entity.VehicleMileageUnit = draft.VehicleMileageUnit;
        entity.VatStatus = draft.VatStatus;
        entity.ClaimantAddress = draft.ClaimantAddress;
        entity.ClaimantContactNumber = draft.ClaimantContactNumber;
        entity.Notes = draft.Notes;
        receipt.InstructionDraft = entity;
    }

    private static async Task ReplaceSearchDocumentsAsync(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        IReadOnlyList<IntakeSearchDocument> documents,
        CancellationToken cancellationToken)
    {
        // The unique (IntakeReceiptId, Ordinal) index means the old rows must be gone
        // before the replacements are saved; the receipt's documents are not loaded.
        await context.IntakeSearchDocuments
            .Where(item => item.IntakeReceiptId == receipt.Id)
            .ExecuteDeleteAsync(cancellationToken);
        AddSearchDocuments(receipt, documents);
        // These replacement rows have application-generated keys. They are new
        // dependents of a tracked receipt, so mark them Added explicitly.
        context.AddRange(receipt.SearchDocuments);
    }

    private static void AddSearchDocuments(
        IntakeReceiptEntity receipt,
        IReadOnlyList<IntakeSearchDocument> documents)
    {
        for (var ordinal = 0; ordinal < documents.Count; ordinal++)
        {
            var document = documents[ordinal];
            receipt.SearchDocuments.Add(new()
            {
                Id = Guid.NewGuid(),
                IntakeReceiptId = receipt.Id,
                IntakeReceipt = receipt,
                Ordinal = ordinal,
                AttachmentOrdinal = document.AttachmentOrdinal,
                SourceLabel = document.SourceLabel,
                AttachmentFileName = document.AttachmentFileName,
                Text = document.Text
            });
        }
    }

    private static void ApplyMailRouteDecision(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        MailRouteEvaluationResult? decision)
    {
        if (decision is null)
        {
            if (receipt.MailRouteDecision is not null)
            {
                context.Remove(receipt.MailRouteDecision);
                receipt.MailRouteDecision = null;
            }
            return;
        }

        var replacement = MapMailRouteDecision(decision, receipt);
        if (receipt.MailRouteDecision is null)
        {
            receipt.MailRouteDecision = replacement;
            return;
        }

        var entity = receipt.MailRouteDecision;
        entity.Disposition = replacement.Disposition;
        entity.RouteOwnerCode = replacement.RouteOwnerCode;
        entity.RouteKind = replacement.RouteKind;
        entity.PrincipalCode = replacement.PrincipalCode;
        entity.PredicatesJson = replacement.PredicatesJson;
        entity.Reason = replacement.Reason;
        entity.PolicyKey = replacement.PolicyKey;
        entity.PolicyVersion = replacement.PolicyVersion;
        entity.TransportIdentitiesJson = replacement.TransportIdentitiesJson;
        entity.OriginalIdentitiesJson = replacement.OriginalIdentitiesJson;
        entity.EffectiveSenderAddress = replacement.EffectiveSenderAddress;
        entity.EffectiveSenderSourceLabel = replacement.EffectiveSenderSourceLabel;
    }

    private static void AppendNewDerivedAssets(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        IReadOnlyList<IntakeAssetRecord> evaluatedAssets)
    {
        var existing = receipt.Assets
            .Select(AssetIdentity)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var asset in evaluatedAssets.Where(item => item.Kind != IntakeAssetKind.Source))
        {
            if (!existing.Add(AssetIdentity(asset)))
            {
                continue;
            }

            var retained = new IntakeAssetEntity
            {
                Id = asset.Id,
                IntakeReceiptId = receipt.Id,
                IntakeReceipt = receipt,
                SourceLabel = asset.SourceLabel,
                FileName = asset.FileName,
                MediaType = asset.MediaType,
                Kind = ToCode(asset.Kind),
                Disposition = ToCode(asset.Disposition),
                ContentLength = asset.ContentLength,
                ContentHash = asset.ContentHash,
                StorageKey = asset.StorageKey,
                PageNumber = asset.PageNumber,
                BoundsJson = asset.Bounds is null ? null : SerializeEnvelope(asset.Bounds),
                WidthPixels = asset.WidthPixels,
                HeightPixels = asset.HeightPixels
            };
            receipt.Assets.Add(retained);
            context.Add(retained);
        }
    }

    private static string AssetIdentity(IntakeAssetEntity asset) =>
        $"{asset.Kind}|{asset.Disposition}|{asset.ContentHash}|{asset.StorageKey}";

    private static string AssetIdentity(IntakeAssetRecord asset) =>
        $"{ToCode(asset.Kind)}|{ToCode(asset.Disposition)}|{asset.ContentHash}|{asset.StorageKey}";

    private static MailRouteEvaluationResult MapMailRouteDecision(
        IntakeMailRouteDecisionEntity entity)
    {
        var hasAnySelectionValue = entity.RouteOwnerCode is not null
            || entity.RouteKind is not null
            || entity.PrincipalCode is not null;
        var hasCompleteSelection = entity.RouteOwnerCode is not null
            && entity.RouteKind is not null
            && entity.PrincipalCode is not null;
        if (hasAnySelectionValue != hasCompleteSelection)
        {
            throw new InvalidDataException(
                "The persisted mail-route selection is incomplete.");
        }

        var hasAnyEffectiveSenderValue = entity.EffectiveSenderAddress is not null
            || entity.EffectiveSenderSourceLabel is not null;
        var hasCompleteEffectiveSender = entity.EffectiveSenderAddress is not null
            && entity.EffectiveSenderSourceLabel is not null;
        if (hasAnyEffectiveSenderValue != hasCompleteEffectiveSender)
        {
            throw new InvalidDataException(
                "The persisted effective sender identity is incomplete.");
        }

        return new(
            ParseMailRouteDisposition(entity.Disposition),
            hasCompleteSelection
                ? new(
                    entity.RouteOwnerCode!,
                    ParseMailRouteKind(entity.RouteKind!),
                    entity.PrincipalCode!)
                : null,
            DeserializeEnvelope<IReadOnlyList<MailRoutePredicateResult>>(entity.PredicatesJson),
            entity.Reason,
            entity.PolicyKey,
            entity.PolicyVersion,
            DeserializeEnvelope<IReadOnlyList<MailRouteIdentity>>(entity.TransportIdentitiesJson),
            DeserializeEnvelope<IReadOnlyList<MailRouteIdentity>>(entity.OriginalIdentitiesJson),
            hasCompleteEffectiveSender
                ? new(entity.EffectiveSenderAddress!, entity.EffectiveSenderSourceLabel!)
                : null);
    }

    internal static IntakeAssetRecord MapAsset(IntakeAssetEntity entity) => new(
        entity.Id,
        entity.SourceLabel,
        entity.FileName,
        entity.MediaType,
        ParseAssetKind(entity.Kind),
        ParseAssetDisposition(entity.Disposition),
        entity.ContentLength,
        entity.ContentHash,
        entity.StorageKey,
        entity.PageNumber,
        entity.BoundsJson is null ? null : DeserializeEnvelope<IntakeAssetBounds>(entity.BoundsJson),
        entity.WidthPixels,
        entity.HeightPixels,
        string.IsNullOrWhiteSpace(entity.CustodyStatus)
            ? IncomingArtifactCustodyState.Unknown
            : EfIncomingArtifactRetentionStore.ParseCustodyState(entity.CustodyStatus));

    /// <summary>
    /// The message subject, read back from the recorded evidence.
    /// </summary>
    /// <remarks>
    /// The subject is not a column; it is evidence, recorded by the reader that
    /// found it. Reading it here rather than adding a column keeps one writer
    /// for the fact and avoids a migration for something the Inbox only
    /// displays.
    /// </remarks>
    /// <summary>
    /// Internal rather than private: <c>EfUnidentifiedStore.ListQueueAsync</c>
    /// reuses this to extract the e-mail subject for an Unidentified queue
    /// row, so the JSON evidence format has exactly one reader.
    /// </summary>
    internal static string? ReadSubject(string evidenceJson)
    {
        try
        {
            return DeserializeEvidence(evidenceJson)
                .FirstOrDefault(item => item.Source == IntakeEvidenceSource.Subject)
                ?.Detail;
        }
        catch (JsonException)
        {
            // A row whose evidence cannot be read still has a file name and a
            // decision, and the Inbox is more useful showing those than failing.
            return null;
        }
    }

    internal static string SerializeEvidence(IReadOnlyList<IntakeEvidence> evidence) =>
        SerializeEnvelope<IReadOnlyList<PersistedEvidence>>(evidence.Select(item => new PersistedEvidence(
            IntakeEvidenceSourceCodes.ToCode(item.Source),
            ToCode(item.Strength),
            ToCode(item.Finding),
            item.Signal,
            item.Detail,
            item.MatcherKey,
            item.MatcherVersion)).ToArray());

    internal static IntakeEvidence[] DeserializeEvidence(string json) =>
        (DeserializeEnvelope<IReadOnlyList<PersistedEvidence>>(json) ?? [])
        .Select(item => new IntakeEvidence(
            IntakeEvidenceSourceCodes.Parse(item.Source),
            ParseEvidenceStrength(item.Strength),
            ParseEvidenceFinding(item.Finding),
            item.Signal,
            item.Detail,
            item.MatcherKey,
            item.MatcherVersion))
        .ToArray();

    internal static string SerializeFields(IReadOnlyList<InstructionReviewField> fields) =>
        SerializeEnvelope<IReadOnlyList<PersistedField>>(fields.Select(field => new PersistedField(
            field.Name,
            field.SuggestedValue,
            field.Candidates.Select(candidate => new PersistedFieldCandidate(
                candidate.Value,
                IntakeEvidenceSourceCodes.ToCode(candidate.Source),
                candidate.SourceLabel,
                candidate.Locator,
                candidate.RawValue)).ToArray(),
            field.IsDefaulted,
            field.HasConflict)).ToArray());

    internal static InstructionReviewField[] DeserializeFields(string json) =>
        (DeserializeEnvelope<IReadOnlyList<PersistedField>>(json) ?? [])
        .Select(field => new InstructionReviewField(
            field.Name,
            field.SuggestedValue,
            field.Candidates.Select(candidate => new InstructionFieldCandidate(
                candidate.Value,
                IntakeEvidenceSourceCodes.Parse(candidate.Source),
                candidate.SourceLabel,
                candidate.Locator,
                candidate.RawValue)).ToArray(),
            field.IsDefaulted,
            field.HasConflict))
        .ToArray();

    internal static string SerializeEnvelope<T>(T data) =>
        JsonSerializer.Serialize(new VersionedEnvelope<T>(JsonVersion, data), JsonOptions);

    private static T DeserializeEnvelope<T>(string json)
    {
        var envelope = JsonSerializer.Deserialize<VersionedEnvelope<T>>(json, JsonOptions)
            ?? throw new InvalidDataException("The persisted intake JSON envelope is missing.");
        if (envelope.Version != JsonVersion)
        {
            throw new InvalidDataException($"Unsupported persisted intake JSON version '{envelope.Version}'.");
        }

        return envelope.Data
            ?? throw new InvalidDataException("The persisted intake JSON envelope has no data.");
    }

    private static string ToCode(MailRouteDisposition value) => value switch
    {
        MailRouteDisposition.Accepted => "accepted",
        MailRouteDisposition.NoMatch => "no_match",
        MailRouteDisposition.NeedsSorting => "needs_sorting",
        _ => throw UnknownEnum(value)
    };

    private static MailRouteDisposition ParseMailRouteDisposition(string value) => value switch
    {
        "accepted" => MailRouteDisposition.Accepted,
        "no_match" => MailRouteDisposition.NoMatch,
        "needs_sorting" => MailRouteDisposition.NeedsSorting,
        _ => throw UnknownCode("mail-route disposition", value)
    };

    private static string ToCode(MailClassificationOutcome value) => value switch
    {
        MailClassificationOutcome.Classified => "classified",
        MailClassificationOutcome.Unclassified => "unclassified",
        _ => throw UnknownEnum(value)
    };

    private static MailClassificationOutcome ParseMailClassificationOutcome(string value) => value switch
    {
        "classified" => MailClassificationOutcome.Classified,
        "unclassified" => MailClassificationOutcome.Unclassified,
        _ => throw UnknownCode("mail-classification outcome", value)
    };

    internal static string ToCode(AuditAssessment value) => AuditAssessmentCode.ToCode(value);

    private static string ToCode(CaseMatchOutcome value) => value switch
    {
        CaseMatchOutcome.UniqueMatch => "unique_match",
        CaseMatchOutcome.NoMatch => "no_match",
        CaseMatchOutcome.NoKeys => "no_keys",
        CaseMatchOutcome.Ambiguous => "ambiguous",
        _ => throw UnknownEnum(value)
    };

    private static CaseMatchOutcome ParseCaseMatchOutcome(string value) => value switch
    {
        "unique_match" => CaseMatchOutcome.UniqueMatch,
        "no_match" => CaseMatchOutcome.NoMatch,
        "no_keys" => CaseMatchOutcome.NoKeys,
        "ambiguous" => CaseMatchOutcome.Ambiguous,
        _ => throw UnknownCode("case-match outcome", value)
    };

    internal static string ToCode(MailRouteKind value) => value switch
    {
        MailRouteKind.DirectPrincipal => "direct_principal",
        MailRouteKind.Intermediary => "intermediary",
        _ => throw UnknownEnum(value)
    };

    private static MailRouteKind ParseMailRouteKind(string value) => value switch
    {
        "direct_principal" => MailRouteKind.DirectPrincipal,
        "intermediary" => MailRouteKind.Intermediary,
        _ => throw UnknownCode("mail-route kind", value)
    };

    internal static string ToCode(IntakeDecision value) => value switch
    {
        IntakeDecision.CaseCreated => "case_created",
        IntakeDecision.NeedsSorting => "needs_sorting",
        IntakeDecision.Unsupported => "unsupported",
        IntakeDecision.OcrRequired => "ocr_required",
        IntakeDecision.TechnicalFailure => "technical_failure",
        IntakeDecision.ImageIntakeRegistered => "image_intake_registered",
        _ => throw UnknownEnum(value)
    };

    internal static IntakeDecision ParseDecision(string value) => value switch
    {
        "case_created" => IntakeDecision.CaseCreated,
        "needs_sorting" => IntakeDecision.NeedsSorting,
        "unsupported" => IntakeDecision.Unsupported,
        "ocr_required" => IntakeDecision.OcrRequired,
        "technical_failure" => IntakeDecision.TechnicalFailure,
        "image_intake_registered" => IntakeDecision.ImageIntakeRegistered,
        _ => throw UnknownCode("decision", value)
    };

    /// <summary>
    /// Internal rather than private: <c>EfDashboardQueries</c> reuses this so
    /// a channel-scoped count (e.g. mail received today) asks the one place
    /// this mapping is defined instead of duplicating the channel code.
    /// </summary>
    internal static string ToCode(IntakeSourceChannel value) => value switch
    {
        IntakeSourceChannel.ManualUpload => "manual_upload",
        IntakeSourceChannel.Mailbox => "mailbox",
        IntakeSourceChannel.Automation => "automation",
        IntakeSourceChannel.PrincipalApi => "principal_api",
        IntakeSourceChannel.PhotoCapture => "photo_capture",
        IntakeSourceChannel.WhatsApp => "whatsapp",
        _ => throw UnknownEnum(value)
    };

    /// <summary>
    /// Internal rather than private: <c>EfUnidentifiedStore.ListQueueAsync</c>
    /// reuses this to classify an Unidentified row's media kind, so the
    /// persisted channel code has exactly one parser.
    /// </summary>
    internal static IntakeSourceChannel ParseSourceChannel(string value) => value switch
    {
        "manual_upload" => IntakeSourceChannel.ManualUpload,
        "mailbox" => IntakeSourceChannel.Mailbox,
        "automation" => IntakeSourceChannel.Automation,
        "principal_api" => IntakeSourceChannel.PrincipalApi,
        "photo_capture" => IntakeSourceChannel.PhotoCapture,
        "whatsapp" => IntakeSourceChannel.WhatsApp,
        _ => throw UnknownCode("source channel", value)
    };

    private static string ToCode(IntakeEvidenceStrength value) => value switch
    {
        IntakeEvidenceStrength.Strong => "strong",
        IntakeEvidenceStrength.Weak => "weak",
        _ => throw UnknownEnum(value)
    };

    private static IntakeEvidenceStrength ParseEvidenceStrength(string value) => value switch
    {
        "strong" => IntakeEvidenceStrength.Strong,
        "weak" => IntakeEvidenceStrength.Weak,
        _ => throw UnknownCode("evidence strength", value)
    };

    private static string ToCode(IntakeEvidenceFinding value) => value switch
    {
        IntakeEvidenceFinding.SupportsPrincipal => "supports_principal",
        IntakeEvidenceFinding.ContradictsTransport => "contradicts_transport",
        IntakeEvidenceFinding.ExtractedField => "extracted_field",
        IntakeEvidenceFinding.ConflictingField => "conflicting_field",
        IntakeEvidenceFinding.MissingField => "missing_field",
        IntakeEvidenceFinding.Information => "information",
        IntakeEvidenceFinding.AcceptedTriageMatch => "accepted_triage_match",
        _ => throw UnknownEnum(value)
    };

    private static IntakeEvidenceFinding ParseEvidenceFinding(string value) => value switch
    {
        "supports_principal" => IntakeEvidenceFinding.SupportsPrincipal,
        "contradicts_transport" => IntakeEvidenceFinding.ContradictsTransport,
        "extracted_field" => IntakeEvidenceFinding.ExtractedField,
        "conflicting_field" => IntakeEvidenceFinding.ConflictingField,
        "missing_field" => IntakeEvidenceFinding.MissingField,
        "information" => IntakeEvidenceFinding.Information,
        "accepted_triage_match" => IntakeEvidenceFinding.AcceptedTriageMatch,
        _ => throw UnknownCode("evidence finding", value)
    };

    private static string ToCode(IntakeAssetKind value) => value switch
    {
        IntakeAssetKind.Source => "source",
        IntakeAssetKind.Attachment => "attachment",
        IntakeAssetKind.InlineImage => "inline_image",
        IntakeAssetKind.EmbeddedImage => "embedded_image",
        _ => throw UnknownEnum(value)
    };

    internal static IntakeAssetKind ParseAssetKind(string value) => value switch
    {
        "source" => IntakeAssetKind.Source,
        "attachment" => IntakeAssetKind.Attachment,
        "inline_image" => IntakeAssetKind.InlineImage,
        "embedded_image" => IntakeAssetKind.EmbeddedImage,
        _ => throw UnknownCode("asset kind", value)
    };

    private static string ToCode(IntakeAssetDisposition value) => value switch
    {
        IntakeAssetDisposition.Source => "source",
        IntakeAssetDisposition.Attachment => "attachment",
        IntakeAssetDisposition.Inline => "inline",
        IntakeAssetDisposition.Embedded => "embedded",
        _ => throw UnknownEnum(value)
    };

    internal static IntakeAssetDisposition ParseAssetDisposition(string value) => value switch
    {
        "source" => IntakeAssetDisposition.Source,
        "attachment" => IntakeAssetDisposition.Attachment,
        "inline" => IntakeAssetDisposition.Inline,
        "embedded" => IntakeAssetDisposition.Embedded,
        _ => throw UnknownCode("asset disposition", value)
    };

    private static InvalidDataException UnknownCode(string kind, string value) =>
        new($"Unknown persisted intake {kind} code '{value}'.");

    private static InvalidOperationException UnknownEnum<T>(T value) where T : struct, Enum =>
        new($"Unknown {typeof(T).Name} value '{Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture)}'.");

    private static void EnsureMatchingContent(string existingSourceHash, string sourceHash)
    {
        if (!string.Equals(existingSourceHash, sourceHash, StringComparison.Ordinal))
        {
            throw new IntakeSourceIdentityConflictException();
        }
    }

    private sealed record VersionedEnvelope<T>(int Version, T Data);
    private sealed record PersistedEvidence(
        string Source,
        string Strength,
        string Finding,
        string Signal,
        string Detail,
        string? MatcherKey = null,
        int? MatcherVersion = null);
    private sealed record PersistedField(
        string Name,
        string? SuggestedValue,
        IReadOnlyList<PersistedFieldCandidate> Candidates,
        bool IsDefaulted,
        bool HasConflict);
    private sealed record PersistedFieldCandidate(
        string Value,
        string Source,
        string SourceLabel,
        IntakeSourceLocator? Locator,
        string? RawValue);
    private sealed record IntakeReceiptEventDetails(
        string Decision,
        string SourceChannel,
        string ExternalReceiptToken,
        string SourceHash);
}
