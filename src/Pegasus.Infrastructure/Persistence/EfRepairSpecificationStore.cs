using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Repair specifications and named estimates share one table and one
/// aggregate. A case holds several live estimates and at most one is Current;
/// each method writes the Case history and replays by operation key.
/// </summary>
public sealed class EfRepairSpecificationStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : IRepairSpecificationStore
{
    internal const string SourceHashReplayEventType = "estimate_source_replay_bound";
    private const string CaseAggregateType = "case";

    /// <summary>
    /// The one serializer settings object this aggregate uses, for the
    /// request hash, the history payloads and the estimate's own JSON
    /// columns alike.
    /// </summary>
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record SourceHashReplaySnapshot(
        string SourceSha256,
        Guid EstimateId = default);

    public async Task RequireImportAuthorityAsync(ImportRawEstimateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        EstimatePolicy.RequireImportActor(request.Actor);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await RequiredWorkflowAsync(context, request.CaseId, cancellationToken);
        CaseMutationGuard.Require(workflow, request.Actor, request.ExpectedVersion, request.EditLeaseToken, Now());
        RequireAssessmentEditable(workflow);
    }

    public async Task<EstimateImportResult?> ProbeSourceHashReplayAsync(
        Guid caseId,
        string operationKey,
        string sourceSha256,
        CancellationToken cancellationToken)
    {
        var normalizedSha256 = ImportRawEstimate.NormalizeSha256(sourceSha256);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var binding = await context.ActionHistory
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.AggregateType == CaseAggregateType
                    && item.AggregateId == caseId.ToString("D")
                    && item.CorrelationId == operationKey
                    && item.EventKind == SourceHashReplayEventType,
                cancellationToken);
        return binding is null
            ? null
            : await ReadSourceHashReplayAsync(context, binding, normalizedSha256, cancellationToken);
    }

    public async Task<EstimateImportResult> BindSourceHashReplayAsync(
        Guid caseId,
        string operationKey,
        string sourceSha256,
        Guid estimateId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var normalizedSha256 = ImportRawEstimate.NormalizeSha256(sourceSha256);
        if (estimateId == Guid.Empty)
        {
            throw new ArgumentException("An estimate result is required.", nameof(estimateId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        _ = await RequiredWorkflowForUpdateAsync(context, caseId, cancellationToken);
        var existing = await context.ActionHistory
            .SingleOrDefaultAsync(
                item => item.AggregateType == CaseAggregateType
                    && item.AggregateId == caseId.ToString("D")
                    && item.CorrelationId == operationKey,
                cancellationToken);
        if (existing is not null)
        {
            if (existing.EventKind == SourceHashReplayEventType)
            {
                return await ReadSourceHashReplayAsync(context, existing, normalizedSha256, cancellationToken);
            }

            if (existing.EventKind != "estimate_created"
                || ReadHistoryEstimateId(existing) != estimateId)
            {
                throw new CaseOperationConflictException(caseId, operationKey);
            }

            var linkedEstimate = await RequiredEstimateOfCaseAsync(context, caseId, estimateId, cancellationToken);
            if (!string.Equals(linkedEstimate.CreationOperationKey, operationKey, StringComparison.Ordinal)
                || !string.Equals(linkedEstimate.SourceSha256, normalizedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new CaseOperationConflictException(caseId, operationKey);
            }

            return new(estimateId);
        }

        // The import found the estimate on the work it addresses; the binding
        // needs only that it is this Case's and holds this source.
        var estimate = await RequiredEstimateOfCaseAsync(context, caseId, estimateId, cancellationToken);
        if (!string.Equals(estimate.SourceSha256, normalizedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new CaseOperationConflictException(caseId, operationKey);
        }

        var now = Now();
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = CaseAggregateType,
            AggregateId = caseId.ToString("D"),
            EventKind = SourceHashReplayEventType,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(actor.Roles.OrderBy(role => role), JsonOptions),
            OccurredAtUtc = now,
            Outcome = "Succeeded",
            CorrelationId = operationKey,
            Reason = ImportRawEstimate.ImportReason,
            BeforeJson = JsonSerializer.Serialize(new SourceHashReplaySnapshot(normalizedSha256), JsonOptions),
            AfterJson = JsonSerializer.Serialize(new SourceHashReplaySnapshot(normalizedSha256, estimateId), JsonOptions),
            PolicyVersion = $"{RepairSpecificationPolicy.PolicyKey}/source-replay"
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(estimateId);
    }

    public Task<RepairSpecificationVersion> SaveEstimateAsync(
        SaveEstimateRequest request, CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => PersistEstimateAsync(request, importedDocument: false, token),
            cancellationToken);

    /// <summary>
    /// The Estimate Apply command: the saved Draft and both scaling snapshots
    /// share this one transaction and one operation key. The page
    /// saves the specification with the Case before it asks.
    /// </summary>
    public Task<RepairSpecificationVersion> ScaleAsync(
        ScaleRepairSpecificationRequest request,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(token => ScaleOnceAsync(request, token), cancellationToken);

    private async Task<RepairSpecificationVersion> ScaleOnceAsync(
        ScaleRepairSpecificationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.EngineerValue is not { } engineerValue || engineerValue <= 0m)
        {
            throw new InvalidOperationException("An Engineer's Value is required before scaling.");
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        // The Engineer's Value is read by the act, not posted: the hash is the
        // operator's intent, so a replay is judged on what was asked.
        var replayHash = Hash(request with { EngineerValue = null });
        if (await CaseOperationReplay.FindEventTypeAsync(
                context, request.CaseId, request.OperationKey, replayHash, cancellationToken) is { } replayedEventType)
        {
            return await ReplayedAsync(context, request.CaseId, request.OperationKey, replayedEventType, cancellationToken);
        }

        var workflow = await RequiredWorkflowAsync(context, request.CaseId, cancellationToken);
        var now = Now();
        Guard(workflow, request.ExpectedVersion, request.Actor, request.EditLeaseToken, now);
        var workId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken);
        var specificationId = request.SpecificationId;
        var entity = await RequiredEstimateAsync(context, workId, specificationId, cancellationToken);
        var edited = Map(entity);
        entity.LastOperationKey = request.OperationKey;

        var result = RepairSpecificationScaling.Scale(
            edited,
            RepairSpecificationScaling.TargetGross(engineerValue, request.TargetPercentOfValue),
            request.Floors);
        var reason = RepairSpecificationWording.Scaled(result, request.TargetPercentOfValue);

        var latest = await context.CaseRepairSpecificationSnapshots
            .Where(item => item.SpecificationId == specificationId)
            .OrderByDescending(item => item.Number)
            .FirstOrDefaultAsync(cancellationToken);
        var beforeScaling = EfRepairSpecificationSnapshotStore.Freeze(
            context, workId, edited, request.Actor, RepairSpecificationSnapshotKind.BeforeScaling,
            "Before scaling", now, latest);

        context.CaseEstimateLines.RemoveRange(entity.Lines.ToArray());
        entity.Lines.Clear();
        ApplyDetails(entity, result.Details);
        AddLines(context, entity, result.Lines, request.Actor, now);
        var scaled = Map(entity);
        EfRepairSpecificationSnapshotStore.Freeze(
            context, workId, scaled, request.Actor, RepairSpecificationSnapshotKind.Scaled,
            reason, now, beforeScaling);
        if (entity.IsCurrent)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context, request.CaseId, workId, "current_estimate_saved", now, cancellationToken);
        }
        AddHistory(
            context,
            workflow,
            request.Actor,
            request.OperationKey,
            reason,
            "estimate_scaled",
            replayHash,
            new { entity.Id, entity.Version, entity.Name, Lines = entity.Lines.Count },
            now);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    /// <summary>Restores a frozen version and both restore marks in one transaction.</summary>
    public Task<RepairSpecificationVersion> RestoreSnapshotAsync(
        RestoreRepairSpecificationSnapshotRequest request,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(token => RestoreSnapshotOnceAsync(request, token), cancellationToken);

    private async Task<RepairSpecificationVersion> RestoreSnapshotOnceAsync(
        RestoreRepairSpecificationSnapshotRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var requestHash = Hash(request);
        if (await CaseOperationReplay.FindEventTypeAsync(context, request.CaseId, request.OperationKey, requestHash, cancellationToken) is { } replayedEventType)
        {
            return await ReplayedAsync(context, request.CaseId, request.OperationKey, replayedEventType, cancellationToken);
        }

        var workflow = await RequiredWorkflowAsync(context, request.CaseId, cancellationToken);
        var now = Now();
        Guard(workflow, request.ExpectedVersion, request.Actor, request.EditLeaseToken, now);
        var workId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken);
        var entity = await RequiredEstimateAsync(context, workId, request.SpecificationId, cancellationToken);
        var specification = Map(entity);
        var versionRow = await context.CaseRepairSpecificationSnapshots
            .SingleOrDefaultAsync(
                item => item.WorkId == workId && item.Id == request.SnapshotId,
                cancellationToken)
            ?? throw new KeyNotFoundException("The version was not found.");
        if (versionRow.SpecificationId != request.SpecificationId)
        {
            throw new InvalidOperationException("The version belongs to another repair specification.");
        }

        var version = EfRepairSpecificationSnapshotStore.Map(versionRow);
        var latest = await context.CaseRepairSpecificationSnapshots
            .Where(item => item.SpecificationId == request.SpecificationId)
            .OrderByDescending(item => item.Number)
            .FirstOrDefaultAsync(cancellationToken);
        var beforeRestore = EfRepairSpecificationSnapshotStore.Freeze(
            context, workId,
            specification,
            request.Actor,
            RepairSpecificationSnapshotKind.BeforeRestore,
            $"Before v{version.Number} was restored",
            now,
            latest);

        context.CaseEstimateLines.RemoveRange(entity.Lines.ToArray());
        entity.Lines.Clear();
        ApplyDetails(entity, version.Details);
        ApplySupplementary(entity, version.Supplementary);
        AddLines(
            context,
            entity,
            version.Lines.Select(RepairSpecificationScaling.ToInput).ToArray(),
            request.Actor,
            now);
        entity.LastOperationKey = request.OperationKey;
        var restored = Map(entity);
        EfRepairSpecificationSnapshotStore.Freeze(
            context, workId,
            restored,
            request.Actor,
            RepairSpecificationSnapshotKind.Restored,
            $"Restored from v{version.Number} ({version.Origin})",
            now,
            beforeRestore);
        if (entity.IsCurrent)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context, request.CaseId, workId, "current_estimate_saved", now, cancellationToken);
        }
        AddHistory(
            context,
            workflow,
            request.Actor,
            request.OperationKey,
            $"Restored from v{version.Number} ({version.Origin})",
            "estimate_restored",
            requestHash,
            new { entity.Id, entity.Version, entity.Name, Lines = entity.Lines.Count },
            now);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    /// <summary>Restores the latest scale pair and records terminal removal in the same transaction.</summary>
    public Task<RepairSpecificationVersion> RemoveScalingAsync(
        RemoveRepairSpecificationScalingRequest request,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(token => RemoveScalingOnceAsync(request, token), cancellationToken);

    private async Task<RepairSpecificationVersion> RemoveScalingOnceAsync(
        RemoveRepairSpecificationScalingRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var requestHash = Hash(request);
        if (await CaseOperationReplay.FindEventTypeAsync(context, request.CaseId, request.OperationKey, requestHash, cancellationToken) is { } replayedEventType)
        {
            return await ReplayedAsync(context, request.CaseId, request.OperationKey, replayedEventType, cancellationToken);
        }

        var workflow = await RequiredWorkflowAsync(context, request.CaseId, cancellationToken);
        // An import since the latest scaling is a new grid and ends it (v38 P3).
        var latestScale = await context.CaseRepairSpecificationSnapshots
            .Where(item => item.SpecificationId == request.SpecificationId
                && (item.Kind == RepairSpecificationSnapshotKind.Scaled.ToString()
                    || item.Kind == RepairSpecificationSnapshotKind.ScalingRemoved.ToString()
                    || item.Kind == RepairSpecificationSnapshotKind.Imported.ToString()))
            .OrderByDescending(item => item.Number)
            .FirstOrDefaultAsync(cancellationToken);
        if (latestScale is null || latestScale.Kind != RepairSpecificationSnapshotKind.Scaled.ToString())
        {
            throw new InvalidOperationException("The repair specification has no removable scaling.");
        }
        var latestSnapshot = await context.CaseRepairSpecificationSnapshots
            .Where(item => item.SpecificationId == request.SpecificationId)
            .OrderByDescending(item => item.Number)
            .FirstAsync(cancellationToken);
        var beforeRow = await context.CaseRepairSpecificationSnapshots
            .Where(item => item.SpecificationId == request.SpecificationId
                && item.Kind == RepairSpecificationSnapshotKind.BeforeScaling.ToString()
                && item.Number < latestScale.Number)
            .OrderByDescending(item => item.Number)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException("The repair specification has no version before scaling.");

        var now = Now();
        Guard(workflow, request.ExpectedVersion, request.Actor, request.EditLeaseToken, now);
        var workId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken);
        var entity = await RequiredEstimateAsync(context, workId, request.SpecificationId, cancellationToken);
        var before = EfRepairSpecificationSnapshotStore.Map(beforeRow);

        context.CaseEstimateLines.RemoveRange(entity.Lines.ToArray());
        entity.Lines.Clear();
        ApplyDetails(entity, before.Details);
        ApplySupplementary(entity, before.Supplementary);
        AddLines(
            context,
            entity,
            before.Lines.Select(RepairSpecificationScaling.ToInput).ToArray(),
            request.Actor,
            now);
        entity.LastOperationKey = request.OperationKey;
        var restored = Map(entity);
        EfRepairSpecificationSnapshotStore.Freeze(
            context, workId,
            restored,
            request.Actor,
            RepairSpecificationSnapshotKind.ScalingRemoved,
            "Scaling removed",
            now,
            latestSnapshot);
        if (entity.IsCurrent)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context, request.CaseId, workId, "current_estimate_saved", now, cancellationToken);
        }
        AddHistory(
            context,
            workflow,
            request.Actor,
            request.OperationKey,
            "Scaling removed",
            "estimate_scaling_removed",
            requestHash,
            new { entity.Id, entity.Version, entity.Name, Lines = entity.Lines.Count },
            now);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    public Task<RepairSpecificationVersion> SaveImportedEstimateAsync(
        SaveEstimateRequest request, CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => PersistEstimateAsync(EstimatePolicy.ValidateImportedSave(request), importedDocument: true, token),
            cancellationToken);

    private async Task<RepairSpecificationVersion> PersistEstimateAsync(
        SaveEstimateRequest request,
        bool importedDocument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var workflow = await RequiredWorkflowAsync(context, request.CaseId, cancellationToken);
        var now = Now();
        var workId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken);
        if (importedDocument)
        {
            CaseMutationGuard.Require(workflow, request.Actor, request.ExpectedVersion, request.EditLeaseToken, now);
            RequireAssessmentEditable(workflow);
            // The workflow lock and source census share this transaction: two
            // concurrent completions cannot create two estimates for one
            // Case/hash. A discarded import is gone, so its source is free. A
            // Glass's return that updates its spec answers only for that
            // spec's own source.
            var existingImport = await context.CaseRepairSpecifications.Include(item => item.Lines)
                .FirstOrDefaultAsync(item => item.WorkId == workId
                    && item.SourceSha256 == request.Source.Sha256
                    && (request.EstimateId == null || item.Id == request.EstimateId), cancellationToken);
            if (existingImport is not null)
            {
                return Map(existingImport);
            }
        }
        var requestHash = Hash(request);
        if (await CaseOperationReplay.FindEventTypeAsync(context, request.CaseId, request.OperationKey, requestHash, cancellationToken) is { } replayedEventType)
        {
            return await ReplayedAsync(context, request.CaseId, request.OperationKey, replayedEventType, cancellationToken);
        }
        Guard(workflow, request.ExpectedVersion, request.Actor, request.EditLeaseToken, now, request.KeepsLease);

        // An import onto a live spec (v38 P3; a Glass's return updating its
        // spec, 6 October 2026): the grid it replaces is frozen first, so the
        // versions keep what the import replaced.
        var importedOnto = importedDocument && request.EstimateId is not null;
        RepairSpecificationVersion? outgoing = null;
        CaseRepairSpecificationSnapshotEntity? beforeImport = null;
        if (importedOnto)
        {
            outgoing = Map(await RequiredEstimateAsync(context, workId, request.EstimateId!.Value, cancellationToken));
            var latestBefore = await context.CaseRepairSpecificationSnapshots
                .Where(item => item.SpecificationId == outgoing.SpecificationId)
                .OrderByDescending(item => item.Number)
                .FirstOrDefaultAsync(cancellationToken);
            beforeImport = EfRepairSpecificationSnapshotStore.Freeze(
                context, workId, outgoing, request.Actor, RepairSpecificationSnapshotKind.BeforeImport,
                "Before import", now, latestBefore);
        }

        var edit = await ApplyEditAsync(context, workId, request, now, leaveUnchanged: false, cancellationToken, importedOnto);
        var entity = edit.Entity;
        request = edit.Evidenced;
        if (importedOnto)
        {
            // What the import changed, against the version the last sent
            // report used, else the grid it replaced: the spec's supplementary
            // statement, composed now and printed when the Engineer says so.
            var sent = await context.CaseRepairSpecificationSnapshots.Include(item => item.Work)
                .Where(item => item.SpecificationId == entity.Id && item.SentOnReport)
                .OrderByDescending(item => item.Number)
                .FirstOrDefaultAsync(cancellationToken);
            var baseSpecification = sent is null ? outgoing! : EfRepairSpecificationSnapshotStore.Map(sent).AsSpecification();
            ApplySupplementary(entity, RepairSpecificationComparison.ForImport(
                sent?.Id ?? beforeImport!.Id, baseSpecification, Map(entity)));
        }
        if (importedDocument)
        {
            // v1 of an imported specification is the import itself (v28 P43).
            // An import onto a spec numbers after the version frozen before it.
            var latest = beforeImport ?? await context.CaseRepairSpecificationSnapshots
                .Where(item => item.SpecificationId == entity.Id)
                .OrderByDescending(item => item.Number)
                .FirstOrDefaultAsync(cancellationToken);
            EfRepairSpecificationSnapshotStore.Freeze(
                context, workId, Map(entity), request.Actor, RepairSpecificationSnapshotKind.Imported,
                "Imported " + Pegasus.Core.Assessment.RepairSpecificationRouteWords.Of(request.Source.Route), now,
                latest);
        }
        if (edit.ChangesCurrent)
        {
            // A new Current estimate, or an edit of the Current one, changes
            // what a generated report costs from; an edit of another estimate
            // never stales a generation.
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context, request.CaseId, workId, "current_estimate_saved", now, cancellationToken);
        }
        AddHistory(context, workflow, request.Actor, request.OperationKey, request.Reason,
            request.EventType ?? edit.EventType, requestHash,
            new { entity.Id, entity.Version, entity.Name, Lines = request.Lines.Count, Previous = edit.ReplacedCurrent }, now);
        if (importedDocument)
        {
            // The document's VIN fills the work's empty VIN (operator,
            // 7 October 2026), as system work after the import.
            await GlassVinFillWriter.ApplyAsync(
                context, workflow, workId, request.Vin, $"{request.OperationKey}:vin",
                request.Source.Route == RepairSpecificationSourceRoute.Glasses
                    ? GlassVinFillWriter.GlassReason
                    : GlassVinFillWriter.EstimateReason,
                now, cancellationToken);
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    /// <summary>
    /// What one editor save did to a specification, inside its caller's
    /// transaction. <see cref="ChangesCurrent"/> is true when the save edited
    /// the Current estimate or created one that became Current, replacing
    /// <see cref="ReplacedCurrent"/>.
    /// </summary>
    internal sealed record EstimateEdit(
        CaseRepairSpecificationEntity Entity,
        string EventType,
        bool ChangesCurrent,
        bool Changed,
        SaveEstimateRequest Evidenced,
        object? BeforeLines,
        object? AfterLines,
        IReadOnlyList<Guid> ReplacedCurrent);

    /// <summary>
    /// The one routine that writes a specification from an editor save, inside
    /// the caller's transaction and under the caller's guard: it creates the
    /// estimate or replaces a live one's header, lines and supplementary
    /// statement, carries each line's evidence and resolves a newly chosen
    /// labour-rate card. A staff member's new estimate becomes Current
    /// (<see cref="RepairSpecificationPolicy.BecomesCurrentWhenCreated"/>).
    /// The estimate command and the Case save both write through it, so the
    /// two cannot record different things for the same edit. With
    /// <paramref name="leaveUnchanged"/> an edit that is the specification
    /// exactly as recorded writes nothing. The caller resolves
    /// <paramref name="workId"/>, the work the save addresses.
    /// </summary>
    internal static async Task<EstimateEdit> ApplyEditAsync(
        PegasusDbContext context,
        Guid workId,
        SaveEstimateRequest request,
        DateTimeOffset now,
        bool leaveUnchanged,
        CancellationToken cancellationToken,
        bool importedOnto = false)
    {
        CaseRepairSpecificationEntity entity;
        RepairSpecificationVersion? existing = null;
        string eventType;
        var editingCurrent = false;
        if (request.EstimateId is { } estimateId)
        {
            entity = await RequiredEstimateAsync(context, workId, estimateId, cancellationToken);
            editingCurrent = entity.IsCurrent;
            existing = Map(entity);
            eventType = "estimate_updated";
        }
        else
        {
            entity = new CaseRepairSpecificationEntity
            {
                Id = Guid.NewGuid(),
                WorkId = workId,
                Version = await NextVersionAsync(context, workId, cancellationToken),
                State = RepairSpecificationState.Draft.ToString(),
                SourceRoute = request.Source.Route.ToString(),
                CreatedBy = request.Actor.SubjectId,
                CreationOperationKey = request.OperationKey,
                CreatedAtUtc = now,
                Name = request.Details.Name,
                AiJobId = request.AiJobId,
            };
            eventType = "estimate_created";
        }
        request = EstimatePolicy.ApplyEditorEvidence(request, existing, now);
        if (request.SelectedRateCardId is { } rateCardId)
        {
            var card = await context.LabourRateCards.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == rateCardId, cancellationToken);
            if (card is null || card.Version != request.SelectedRateCardVersion)
                throw new InvalidOperationException("The selected labour-rate card changed. Select a current card.");
            request = request with { Details = request.Details with
            {
                LabourRate = card.PanelRate,
                Rate = new EstimateRateSnapshot(card.Id, card.Version, card.PanelRate)
            } };
        }
        else if (request.SelectedRateCardVersion is not null)
            throw new ArgumentException("Select a labour-rate card for the specified version.");
        if (leaveUnchanged && EstimatePolicy.IsUnchanged(request, existing))
        {
            return new(entity, eventType, editingCurrent, Changed: false, request, null, null, []);
        }

        if (existing is null)
        {
            context.CaseRepairSpecifications.Add(entity);
        }
        var beforeLines = entity.Lines.OrderBy(line => line.Position).Select(EstimateLineWriter.Evidence).ToArray();
        if (existing is not null)
        {
            context.CaseEstimateLines.RemoveRange(entity.Lines.ToArray());
            entity.Lines.Clear();
        }
        entity.SourceRoute = request.Source.Route.ToString();
        entity.SourceArtifactReference = request.Source.ArtifactReference;
        entity.SourceVersion = request.Source.SourceVersion;
        entity.SourceSha256 = request.Source.Sha256;
        entity.AiJobId = request.AiJobId ?? entity.AiJobId;
        entity.LastOperationKey = request.OperationKey;
        ApplyDetails(entity, request.Details);
        ApplySupplementary(entity, request.Supplementary);
        if (request.GlassEstimate is { } glass)
        {
            entity.GlassVehicleId = glass.VehicleId;
            entity.GlassEstimateId = glass.EstimateId;
            entity.GlassNatCode = glass.NatCode;
            entity.GlassPlaceholder = glass.Placeholder;
            entity.GlassRegistration = glass.Registration;
            entity.GlassMileageMiles = glass.MileageMiles;
        }
        AddLines(context, entity, request.Lines, request.Actor, now);
        IReadOnlyList<Guid> replacedCurrent = [];
        // What a staff member imports is the spec in use at once, also when
        // the import lands on a spec that was not (operator, 25 September and
        // 6 October 2026; v38 P3).
        if ((existing is null || (importedOnto && !entity.IsCurrent))
            && RepairSpecificationPolicy.BecomesCurrentWhenCreated(
                request.Actor, request.Source.Route, request.AwaitsUse))
        {
            replacedCurrent = await MakeCurrentAsync(context, workId, entity, cancellationToken);
        }
        var afterLines = entity.Lines.OrderBy(line => line.Position).Select(EstimateLineWriter.Evidence).ToArray();
        return new(
            entity, eventType, editingCurrent || entity.IsCurrent, Changed: true, request,
            beforeLines, afterLines, replacedCurrent);
    }

    public Task<RepairSpecificationVersion> DuplicateEstimateAsync(
        DuplicateEstimateRequest request,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(token => DuplicateEstimateOnceAsync(request, token), cancellationToken);

    private async Task<RepairSpecificationVersion> DuplicateEstimateOnceAsync(
        DuplicateEstimateRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var requestHash = Hash(request);
        if (await CaseOperationReplay.FindEventTypeAsync(context, request.CaseId, request.OperationKey, requestHash, cancellationToken) is { } replayedEventType)
        {
            return await ReplayedAsync(context, request.CaseId, request.OperationKey, replayedEventType, cancellationToken);
        }
        var workflow = await RequiredWorkflowAsync(context, request.CaseId, cancellationToken);
        var now = Now();
        Guard(workflow, request.ExpectedVersion, request.Actor, request.EditLeaseToken, now);
        var workId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken);
        var original = await RequiredEstimateAsync(context, workId, request.EstimateId, cancellationToken);

        // A copy is the staff member's own working estimate: it keeps the figures
        // and lines but not the document provenance or the AI job of the
        // original, and its name is bounded like any typed name.
        var name = original.Name + EstimatePolicy.CopySuffix;
        var entity = new CaseRepairSpecificationEntity
        {
            Id = Guid.NewGuid(),
            WorkId = workId,
            Version = await NextVersionAsync(context, workId, cancellationToken),
            State = RepairSpecificationState.Draft.ToString(),
            SourceRoute = RepairSpecificationSourceRoute.Manual.ToString(),
            CreatedBy = request.Actor.SubjectId,
            CreationOperationKey = request.OperationKey,
            CreatedAtUtc = now,
            LastOperationKey = request.OperationKey,
            Name = name.Length <= EstimatePolicy.MaximumNameLength
                ? name
                : name[..EstimatePolicy.MaximumNameLength],
        };
        // The header the copy keeps is the original's own canonical header —
        // rate snapshot, discounts, VAT categories and percentage — applied
        // through the single owner of that mapping.
        ApplyDetails(entity, ReadDetails(original) with { Name = entity.Name });
        context.CaseRepairSpecifications.Add(entity);
        foreach (var line in original.Lines.OrderBy(item => item.Position))
        {
            context.CaseEstimateLines.Add(
                CloneLine(line, entity, request.Actor, now));
        }
        AddHistory(context, workflow, request.Actor, request.OperationKey, request.Reason,
            "estimate_duplicated", requestHash,
            new { entity.Id, entity.Version, entity.Name, SourceEstimateId = original.Id }, now);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    public Task DiscardEstimateAsync(
        DiscardEstimateRequest request,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(token => DiscardEstimateOnceAsync(request, token), cancellationToken);

    private async Task DiscardEstimateOnceAsync(
        DiscardEstimateRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var requestHash = Hash(request);
        if (await CaseOperationReplay.FindAsync(context, request.CaseId, request.OperationKey, requestHash, cancellationToken))
        {
            return;
        }
        var workflow = await RequiredWorkflowAsync(context, request.CaseId, cancellationToken);
        var now = Now();
        Guard(workflow, request.ExpectedVersion, request.Actor, request.EditLeaseToken, now);
        var workId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken);
        // The rule reads the specification alone: its lines and numbered
        // versions are deleted below without being read.
        var entity = await context.CaseRepairSpecifications
            .SingleOrDefaultAsync(item => item.Id == request.EstimateId && item.WorkId == workId, cancellationToken)
            ?? throw new InvalidOperationException("The estimate was not found on this case.");
        EstimatePolicy.ValidateDiscard(Map(entity));
        // Discard deletes the spec with its lines and numbered versions
        // (operator, 11 October 2026); the history below keeps who, when and
        // why. The Current spec cannot be discarded, so no report it feeds
        // changes.
        await context.CaseEstimateLines
            .Where(line => line.RepairSpecificationId == entity.Id)
            .ExecuteDeleteAsync(cancellationToken);
        await context.CaseRepairSpecificationSnapshots
            .Where(item => item.WorkId == workId && item.SpecificationId == entity.Id)
            .ExecuteDeleteAsync(cancellationToken);
        context.CaseRepairSpecifications.Remove(entity);
        AddHistory(context, workflow, request.Actor, request.OperationKey, request.Reason,
            "estimate_discarded", requestHash, new { entity.Id, entity.Version, entity.Name }, now);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<RepairSpecificationVersion> SetCurrentEstimateAsync(
        SetCurrentEstimateRequest request,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(token => SetCurrentEstimateOnceAsync(request, token), cancellationToken);

    private async Task<RepairSpecificationVersion> SetCurrentEstimateOnceAsync(
        SetCurrentEstimateRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var requestHash = Hash(request);
        if (await CaseOperationReplay.FindEventTypeAsync(context, request.CaseId, request.OperationKey, requestHash, cancellationToken) is { } replayedEventType)
        {
            return await ReplayedAsync(context, request.CaseId, request.OperationKey, replayedEventType, cancellationToken);
        }
        var workflow = await RequiredWorkflowAsync(context, request.CaseId, cancellationToken);
        var now = Now();
        Guard(workflow, request.ExpectedVersion, request.Actor, request.EditLeaseToken, now);
        var workId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken);
        var beforeEstimate = await ReadReportEstimateDependenciesAsync(
            context,
            workId,
            cancellationToken);
        var entity = await RequiredEstimateAsync(context, workId, request.EstimateId, cancellationToken);

        // Use repair spec switches which live estimate the Case uses.
        EstimatePolicy.ValidateSetCurrent(Map(entity), request.Actor);
        // The first read already names the one Current estimate.
        Guid[] previous = beforeEstimate.CurrentEstimateId is { } currentId && currentId != entity.Id
            ? [currentId]
            : [];
        await MakeCurrentAsync(context, workId, entity, previous, cancellationToken);
        entity.LastOperationKey = request.OperationKey;
        await MarkEstimateStaleIfNeededAsync(
            context,
            request.CaseId,
            workId,
            beforeEstimate,
            new(entity.Id, entity.Version),
            now,
            cancellationToken);
        AddHistory(context, workflow, request.Actor, request.OperationKey, request.Reason,
            "estimate_set_current", requestHash,
            new { entity.Id, entity.Version, entity.Name, Previous = previous }, now);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    public Task<IReadOnlyList<RepairSpecificationVersion>> ListEstimatesAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken) =>
        ListEstimatesAsync(caseId, work, held: null, cancellationToken);

    public async Task<IReadOnlyList<RepairSpecificationVersion>> ListEstimatesAsync(
        Guid caseId,
        CaseWorkSelector work,
        RepairSpecificationVersion? held,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var selectedWorkIds = CaseWorkScope.SelectedIds(context, caseId, work);
        // The lines of the version the caller holds are not read again.
        var heldId = held?.SpecificationId ?? Guid.Empty;
        var entities = await context.CaseRepairSpecifications.AsNoTracking()
            .Include(item => item.Lines.Where(line => line.RepairSpecificationId != heldId))
            .Where(item => selectedWorkIds.Contains(item.WorkId))
            .OrderBy(item => item.Version)
            .ToArrayAsync(cancellationToken);
        var estimates = new RepairSpecificationVersion[entities.Length];
        for (var index = 0; index < entities.Length; index++)
        {
            var entity = entities[index];
            if (held is null || entity.Id != held.SpecificationId)
            {
                estimates[index] = Map(entity);
            }
            else if (entity.Version == held.Version)
            {
                estimates[index] = Map(entity) with { Lines = held.Lines };
            }
            else
            {
                // Edited since the caller read it: its lines are not the version listed.
                entity.Lines = await context.CaseEstimateLines.AsNoTracking()
                    .Where(line => line.RepairSpecificationId == entity.Id)
                    .ToListAsync(cancellationToken);
                estimates[index] = Map(entity);
            }
        }
        return estimates;
    }

    public async Task<RepairSpecificationVersion?> GetEstimateAsync(
        Guid caseId,
        CaseWorkSelector work,
        Guid estimateId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var selectedWorkIds = CaseWorkScope.SelectedIds(context, caseId, work);
        var entity = await context.CaseRepairSpecifications.AsNoTracking().Include(item => item.Lines)
            .Where(item => item.Id == estimateId && selectedWorkIds.Contains(item.WorkId))
            .SingleOrDefaultAsync(cancellationToken);
        return entity is null ? null : Map(entity);
    }

    /// <summary>
    /// The keyset-paged sibling of <see cref="ListEstimatesAsync"/>:
    /// newest version first, then estimate id. Projects the
    /// bounded <see cref="CaseEstimatePageItem"/> header
    /// and never includes <see cref="CaseRepairSpecificationEntity.Lines"/> —
    /// a case can carry many superseded versions, each with an unbounded
    /// line list a keyset page never needs.
    /// </summary>
    public async Task<IReadOnlyList<CaseEstimatePageItem>> ListByCursorAsync(
        Guid caseId,
        int? afterVersion,
        Guid? afterId,
        int fetchCount,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        var rows = context.CaseRepairSpecifications.AsNoTracking()
            .Where(item => item.WorkId == workId);
        if (afterId is { } id)
        {
            var afterValue = afterVersion!.Value;
            rows = rows.Where(item =>
                item.Version < afterValue
                || (item.Version == afterValue && item.Id < id));
        }

        var entities = await rows
            .OrderByDescending(item => item.Version)
            .ThenByDescending(item => item.Id)
            .Take(fetchCount)
            .ToArrayAsync(cancellationToken);
        return entities.Select(MapPageItem).ToArray();
    }

    public async Task<RepairSpecificationVersion?> GetVersionAsync(
        Guid caseId, Guid specificationId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.CaseRepairSpecifications.AsNoTracking().Include(item => item.Lines)
            .SingleOrDefaultAsync(item => item.Work.CaseId == caseId && item.Id == specificationId, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<RepairSpecificationVersion?> GetCurrentAsync(
        Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        var entity = await CurrentQuery(context, workId).AsNoTracking().Include(item => item.Lines)
            .SingleOrDefaultAsync(cancellationToken);
        return entity is null ? null : Map(entity);
    }

    /// <summary>
    /// The single owner of "which row is the Case work's current
    /// specification", shared by every reader so none diverges on it.
    /// </summary>
    internal static IQueryable<CaseRepairSpecificationEntity> CurrentQuery(
        PegasusDbContext context, Guid workId) => context.CaseRepairSpecifications
        .Where(item => item.WorkId == workId && item.IsCurrent);

    /// <summary>
    /// Makes <paramref name="entity"/> the work's Current estimate inside the
    /// caller's transaction and returns the estimates it replaced. The
    /// previous Current is cleared in SQL first: the filtered unique index
    /// refuses two Current rows, and a flag change is not a key change EF
    /// would order before the new row. Nothing else the caller has pending
    /// is written early.
    /// </summary>
    internal static async Task<IReadOnlyList<Guid>> MakeCurrentAsync(
        PegasusDbContext context,
        Guid workId,
        CaseRepairSpecificationEntity entity,
        CancellationToken cancellationToken)
    {
        var previous = await context.CaseRepairSpecifications
            .Where(item => item.WorkId == workId && item.IsCurrent && item.Id != entity.Id)
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        await MakeCurrentAsync(context, workId, entity, previous, cancellationToken);
        return previous;
    }

    /// <summary>
    /// <see cref="MakeCurrentAsync(PegasusDbContext, Guid, CaseRepairSpecificationEntity, CancellationToken)"/>
    /// for a caller that already holds the estimates it replaces.
    /// </summary>
    private static async Task MakeCurrentAsync(
        PegasusDbContext context,
        Guid workId,
        CaseRepairSpecificationEntity entity,
        Guid[] previous,
        CancellationToken cancellationToken)
    {
        if (previous.Length > 0)
        {
            // A Principal's rule asks whether the work's Current specification
            // was complete before this save: the flag cleared here is gone by then.
            context.SpecificationsCurrentBeforeSave.UnionWith(previous);
            await context.CaseRepairSpecifications
                .Where(item => previous.Contains(item.Id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.IsCurrent, false), cancellationToken);
            foreach (var tracked in context.CaseRepairSpecifications.Local.Where(item => previous.Contains(item.Id)))
            {
                tracked.IsCurrent = false;
                context.Entry(tracked).Property(item => item.IsCurrent).IsModified = false;
            }
        }
        entity.IsCurrent = true;
    }

    internal static async Task<int> NextVersionAsync(
        PegasusDbContext context, Guid workId, CancellationToken cancellationToken) =>
        (await context.CaseRepairSpecifications
            .Where(item => item.WorkId == workId)
            .MaxAsync(item => (int?)item.Version, cancellationToken) ?? 0) + 1;

    /// <summary>
    /// The one place an estimate header takes its edited values. The Case
    /// workspace save applies the same header inside its own transaction, so a
    /// header saved through the workspace and one saved through the estimate
    /// command cannot end up meaning different things.
    /// </summary>
    internal static void ApplyDetails(CaseRepairSpecificationEntity entity, EstimateDetails details)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(details);
        entity.Name = details.Name;
        // One rate column. The rate snapshot's hourly rate is the estimate's
        // labour rate — EstimateDetails.HourlyRate reads it that way — so the
        // snapshot adds only the rate card it was taken from, never a second
        // copy of the rate itself.
        entity.LabourRate = details.Rate?.HourlyRate ?? details.LabourRate;
        entity.RateCardId = details.Rate?.RateCardId;
        entity.RateCardVersion = details.Rate?.RateCardVersion;
        entity.RegionalUplift = details.RegionalUplift;
        entity.OtherCosts = details.OtherCosts;
        entity.VatPercent = details.VatPercent;

        // Discounts are fractions in Core and percentages in the column the
        // schema named; four decimal places survive the conversion exactly.
        entity.PartsDiscountPercent = Percent(details.Discounts?.Parts);
        entity.MaterialsDiscountPercent = Percent(details.Discounts?.Materials);
        entity.SpecialistDiscountPercent = Percent(details.Discounts?.Specialist);
        entity.OverallDiscountPercent = Percent(details.Discounts?.Overall);

        // The effective policy is always recorded, so an estimate saved
        // without an explicit one keeps the meaning EstimateDetails gives it
        // rather than reading back as an unrecorded status. The four
        // applicable flags are written only for a hand-made override: their
        // presence is what "the operator chose these categories" means. A
        // restored version frozen as Unknown is recorded as Registered.
        var vat = details.VatPolicy.Standing();
        entity.RepairerVatStatus = vat.RepairerStatus.ToString();
        entity.LabourVatApplicable = Applicable(vat, EstimateVatCategories.Labour);
        entity.PartsVatApplicable = Applicable(vat, EstimateVatCategories.Parts);
        entity.MaterialsVatApplicable = Applicable(vat, EstimateVatCategories.Materials);
        entity.SpecialistVatApplicable = Applicable(vat, EstimateVatCategories.Specialist);
    }

    private static decimal? Percent(decimal? fraction) => fraction * 100m;

    private static void ApplySupplementary(
        CaseRepairSpecificationEntity entity,
        RepairSpecificationSupplementary? supplementary)
    {
        entity.SupplementaryOfSnapshotId = supplementary?.OfSnapshotId;
        entity.SupplementaryReason = supplementary?.Reason;
        entity.SupplementaryExplainOnReport = supplementary?.ExplainOnReport ?? false;
        entity.SupplementaryStatement = supplementary?.Statement;
    }

    private static bool? Applicable(EstimateVatPolicy policy, EstimateVatCategories category) =>
        policy.CategoriesOverridden ? policy.Charges(category) : null;

    /// <summary>
    /// The reverse of <see cref="ApplyDetails"/>: the canonical header as the
    /// row records it. A row that names no applicable categories carries the
    /// status's own defaults.
    /// </summary>
    private static EstimateDetails ReadDetails(CaseRepairSpecificationEntity entity)
    {
        var status = Enum.Parse<RepairerVatStatus>(entity.RepairerVatStatus);
        var overridden = entity.LabourVatApplicable is not null
            || entity.PartsVatApplicable is not null
            || entity.MaterialsVatApplicable is not null
            || entity.SpecialistVatApplicable is not null;
        var vat = overridden
            ? new EstimateVatPolicy(
                status,
                Category(entity.LabourVatApplicable, EstimateVatCategories.Labour)
                    | Category(entity.PartsVatApplicable, EstimateVatCategories.Parts)
                    | Category(entity.MaterialsVatApplicable, EstimateVatCategories.Materials)
                    | Category(entity.SpecialistVatApplicable, EstimateVatCategories.Specialist),
                true)
            : EstimateVatPolicy.For(status);

        var discounts = entity.PartsDiscountPercent is null
            && entity.MaterialsDiscountPercent is null
            && entity.SpecialistDiscountPercent is null
            && entity.OverallDiscountPercent is null
            ? null
            : new EstimateDiscounts(
                Fraction(entity.PartsDiscountPercent),
                Fraction(entity.MaterialsDiscountPercent),
                Fraction(entity.SpecialistDiscountPercent),
                Fraction(entity.OverallDiscountPercent));

        var rate = entity.RateCardId is null && entity.RateCardVersion is null
            ? null
            : new EstimateRateSnapshot(
                entity.RateCardId, entity.RateCardVersion, entity.LabourRate ?? 0m);

        return new(
            entity.Name, entity.LabourRate, entity.OtherCosts, entity.VatPercent,
            discounts, vat, rate, entity.RegionalUplift);
    }

    private static EstimateVatCategories Category(bool? applicable, EstimateVatCategories category) =>
        applicable == true ? category : EstimateVatCategories.None;

    private static decimal Fraction(decimal? percent) => percent is { } value ? value / 100m : 0m;

    private static void AddLines(
        PegasusDbContext context, CaseRepairSpecificationEntity target,
        IReadOnlyList<EstimateLineInput> lines, ActionActor actor, DateTimeOffset now)
    {
        var position = 0;
        foreach (var line in lines)
        {
            position++;
            context.CaseEstimateLines.Add(NewLine(line, position, target, actor, now));
        }
    }

    /// <summary>The recorded result of a Case operation already applied under this key, if any.</summary>
    internal static Task<string?> ReplayedCaseAfterJsonAsync(
        PegasusDbContext context, Guid caseId, string operationKey, string eventKind, CancellationToken cancellationToken) =>
        context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateType == "case" && item.AggregateId == caseId.ToString("D")
                && item.CorrelationId == operationKey && item.EventKind == eventKind)
            .Select(item => item.AfterJson)
            .SingleOrDefaultAsync(cancellationToken);

    private static async Task<RepairSpecificationVersion> ReplayedAsync(
        PegasusDbContext context, Guid caseId, string operationKey, string eventType, CancellationToken cancellationToken)
    {
        // LastOperationKey moves on every edit. The append-only operation
        // history keeps the result identity even after K2 has been followed
        // by K3; a replay reads that aggregate now, never reapplies K2.
        var after = await ReplayedCaseAfterJsonAsync(context, caseId, operationKey, eventType, cancellationToken);
        using var result = JsonDocument.Parse(after
            ?? throw new InvalidOperationException("The estimate operation has no recorded result identity."));
        var estimateId = result.RootElement.GetProperty("id").GetGuid();
        return Map(await context.CaseRepairSpecifications.AsNoTracking().Include(item => item.Lines)
            .SingleAsync(item => item.Work.CaseId == caseId && item.Id == estimateId, cancellationToken));
    }

    private static async Task<EstimateImportResult> ReadSourceHashReplayAsync(
        PegasusDbContext context,
        ActionHistoryEntity binding,
        string sourceSha256,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(binding.AggregateId, out var caseId)
            || binding.EventKind != SourceHashReplayEventType
            || binding.Outcome != "Succeeded"
            || binding.AfterJson is null)
        {
            throw new InvalidDataException("The source-hash replay binding is invalid.");
        }

        SourceHashReplaySnapshot? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<SourceHashReplaySnapshot>(
                binding.AfterJson, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The source-hash replay binding is invalid.", exception);
        }

        if (snapshot is null
            || snapshot.EstimateId == Guid.Empty
            || snapshot.SourceSha256 is null
            || !CaseOperationReplay.FixedTimeEquals(snapshot.SourceSha256, sourceSha256))
        {
            throw new CaseOperationConflictException(caseId, binding.CorrelationId);
        }

        var estimate = await context.CaseRepairSpecifications.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Work.CaseId == caseId && item.Id == snapshot.EstimateId,
                cancellationToken);
        if (estimate is null)
        {
            // The spec the import made has since been discarded and deleted;
            // the old key no longer has a result to answer with.
            throw new CaseOperationConflictException(caseId, binding.CorrelationId);
        }

        return new(snapshot.EstimateId);
    }

    private static Guid? ReadHistoryEstimateId(ActionHistoryEntity history)
    {
        if (string.IsNullOrWhiteSpace(history.AfterJson))
        {
            return null;
        }

        using var document = JsonDocument.Parse(history.AfterJson);
        return document.RootElement.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.String
            && id.TryGetGuid(out var estimateId)
            ? estimateId
            : null;
    }

    // A write finds its estimate in the work it addresses only: an estimate of
    // the other work is not found here.
    private static async Task<CaseRepairSpecificationEntity> RequiredEstimateAsync(
        PegasusDbContext context, Guid workId, Guid estimateId, CancellationToken cancellationToken) =>
        await context.CaseRepairSpecifications.Include(item => item.Lines)
            .SingleOrDefaultAsync(item => item.Id == estimateId && item.WorkId == workId, cancellationToken)
        ?? throw new InvalidOperationException("The estimate was not found on this case.");

    private static async Task<CaseRepairSpecificationEntity> RequiredEstimateOfCaseAsync(
        PegasusDbContext context, Guid caseId, Guid estimateId, CancellationToken cancellationToken) =>
        await context.CaseRepairSpecifications.Include(item => item.Lines)
            .SingleOrDefaultAsync(item => item.Id == estimateId && item.Work.CaseId == caseId, cancellationToken)
        ?? throw new InvalidOperationException("The estimate was not found on this case.");

    private static async Task<CaseReportEstimateDependencies> ReadReportEstimateDependenciesAsync(
        PegasusDbContext context,
        Guid workId,
        CancellationToken cancellationToken)
    {
        var current = await context.CaseRepairSpecifications.AsNoTracking()
            .Where(item => item.WorkId == workId && item.IsCurrent)
            .Select(item => new { item.Id, item.Version })
            .SingleOrDefaultAsync(cancellationToken);
        return current is null
            ? new(null, null)
            : new(current.Id, current.Version);
    }

    private static async Task MarkEstimateStaleIfNeededAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        CaseReportEstimateDependencies before,
        CaseReportEstimateDependencies after,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var freshness = CaseReportFreshness.ClassifyEstimate(before, after);
        if (freshness.IsStale)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context,
                caseId,
                workId,
                freshness.ReasonCode!,
                now,
                cancellationToken);
        }
    }

    private static async Task<CaseWorkflowEntity> RequiredWorkflowAsync(
        PegasusDbContext context, Guid caseId, CancellationToken cancellationToken) =>
        await context.CaseWorkflows.Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken)
        ?? throw new KeyNotFoundException($"Case '{caseId}' was not found.");

    private static async Task<CaseWorkflowEntity> RequiredWorkflowForUpdateAsync(
        PegasusDbContext context, Guid caseId, CancellationToken cancellationToken)
    {
        if (context.Database.IsSqlServer())
        {
            var lockedCaseId = await context.CaseWorkflows
                .FromSqlInterpolated($"""
                    SELECT *
                    FROM [CaseWorkflows] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [CaseId] = {caseId}
                    """)
                .AsNoTracking()
                .Select(item => (Guid?)item.CaseId)
                .SingleOrDefaultAsync(cancellationToken);
            if (lockedCaseId is null)
            {
                throw new KeyNotFoundException($"Case '{caseId}' was not found.");
            }
        }

        return await RequiredWorkflowAsync(context, caseId, cancellationToken);
    }

    /// <summary>
    /// The guard every specification write passes: the Case open and writable,
    /// the lease proven, the version not from the future. The write advances
    /// the Case, and the lease it was made under ends or stays as
    /// <see cref="CaseEditAuthority.WriteEndsLease"/> says for the writer and
    /// <see cref="SaveEstimateRequest.KeepsLease"/>.
    /// </summary>
    private static void Guard(
        CaseWorkflowEntity workflow, long expectedVersion, ActionActor actor, string lease, DateTimeOffset now,
        bool keepLease = false)
    {
        CaseMutationGuard.RequireMutable(workflow);
        if (!Enum.TryParse<CaseLifecycleState>(workflow.State, out var state)
            || !AssessmentPolicy.IsWritableState(state))
        {
            throw new InvalidOperationException(
                "The assessment is read-only in the current case state.");
        }
        CaseMutationGuard.RequireLease(workflow, actor, lease, now);
        CaseMutationGuard.RequireWriteVersion(workflow, actor, expectedVersion);
        CaseMutationGuard.Complete(workflow, keepLease);
    }

    private static void RequireAssessmentEditable(CaseWorkflowEntity workflow)
    {
        if (AssessmentAccessPolicy.IsReadOnly(new(Enum.Parse<CaseLifecycleState>(workflow.State))))
        {
            throw new InvalidOperationException("The assessment is read-only in the current case state.");
        }
    }

    private static string RequiredReason(string value) =>
        string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("A reason is required.") : value.Trim();

    private DateTimeOffset Now()
    {
        var now = timeProvider.GetUtcNow();
        return now.Offset == TimeSpan.Zero ? now : now.ToUniversalTime();
    }

    private static string Hash<T>(T request) =>
        CaseOperationReplay.Hash(JsonSerializer.Serialize(request, JsonOptions));

    /// <summary>
    /// A duplicate is the staff member's own working estimate, so it keeps the
    /// figures and drops where they came from.
    /// </summary>
    private static CaseEstimateLineEntity CloneLine(
        CaseEstimateLineEntity line, CaseRepairSpecificationEntity target, ActionActor actor,
        DateTimeOffset now) =>
        NewLine(new(
            line.LineType, line.GuideCode, line.Description, line.WorkUnits, line.Price,
            line.Unpriced, line.PartNumber, line.Betterment,
            line.EvidenceLabel, line.Justification, line.PaintWorkUnits, line.Quantity,
            line.Materials,
            null, null, null, null, null, null, null),
            line.Position, target, actor, now);

    private static EstimateLineOrigin? ReadOrigin(CaseEstimateLineEntity line) =>
        line.OriginalValuesJson is { Length: > 0 } json
            ? JsonSerializer.Deserialize<EstimateLineOrigin>(json, JsonOptions)
            : null;

    private static CaseEstimateLineEntity NewLine(
        EstimateLineInput line, int position, CaseRepairSpecificationEntity target,
        ActionActor actor, DateTimeOffset now) =>
        EstimateLineWriter.NewLine(line, position, target.WorkId, target, actor, now);

    internal static RepairSpecificationVersion Map(CaseRepairSpecificationEntity entity)
    {
        var details = ReadDetails(entity);
        return new(
            entity.Id, entity.Work.CaseId, entity.Version,
            Enum.Parse<RepairSpecificationState>(entity.State),
            new(Enum.Parse<RepairSpecificationSourceRoute>(entity.SourceRoute),
                entity.SourceArtifactReference, entity.SourceVersion, entity.SourceSha256),
            entity.Lines.OrderBy(line => line.Position).Select(line => new CaseEstimateLineRecord(
                line.Id, line.Position, line.LineType, line.GuideCode, line.Description,
                line.WorkUnits, line.Price, line.Unpriced, line.PartNumber, line.Betterment,
                line.EvidenceLabel, line.Justification,
                Enum.Parse<ActorKind>(line.RecordedByKind), line.RecordedBy, line.RecordedAtUtc,
                line.PaintWorkUnits, line.Quantity,
                line.Materials, ReadOrigin(line), line.SourceDocumentIdentity,
                line.SourceDocumentVersionId, line.SourceDocumentSha256, line.SourceRowIdentity,
                line.AmendedBy, line.AmendedAtUtc)).ToArray(),
            entity.CreatedBy, entity.CreatedAtUtc,
            details,
            entity.IsCurrent, entity.AiJobId,
            entity.SupplementaryOfSnapshotId is { } supplementaryOf
                ? new(supplementaryOf, entity.SupplementaryReason ?? string.Empty,
                    entity.SupplementaryExplainOnReport, entity.SupplementaryStatement ?? string.Empty)
                : null);
    }

    /// <summary>
    /// The bounded <see cref="CaseEstimatePageItem"/> sibling of <see
    /// cref="Map"/>, read without
    /// <c>entity.Lines</c> ever being included.
    /// </summary>
    internal static CaseEstimatePageItem MapPageItem(CaseRepairSpecificationEntity entity) => new(
        entity.Id, entity.Work.CaseId, entity.Version,
        Enum.Parse<RepairSpecificationState>(entity.State),
        new(Enum.Parse<RepairSpecificationSourceRoute>(entity.SourceRoute),
            entity.SourceArtifactReference, entity.SourceVersion, entity.SourceSha256),
        entity.Name,
        entity.IsCurrent);

    private static void AddHistory(
        PegasusDbContext context, CaseWorkflowEntity workflow, ActionActor actor,
        string operationKey, string reason, string eventType, string requestHash, object after,
        DateTimeOffset now) =>
        CaseMutationHistory.Add(
            context,
            workflow,
            actor,
            operationKey,
            RequiredReason(reason),
            eventType,
            requestHash,
            workflow.Version - 1,
            workflow.Version,
            "{}",
            JsonSerializer.Serialize(after, JsonOptions),
            $"{RepairSpecificationPolicy.PolicyKey}/v{RepairSpecificationPolicy.PolicyVersion}",
            now);
}

/// <summary>
/// The one owner of an estimate's line rows. Replacing an estimate's lines is
/// a whole-list operation — positions are contiguous and start at one — and
/// every line carries the provenance of the actor that saved it.
/// The estimate commands and the Case workspace save write lines through
/// here, so the two routes cannot record different provenance for the same
/// edit.
/// </summary>
internal static class EstimateLineWriter
{
    public static CaseEstimateLineEntity NewLine(
        EstimateLineInput line,
        int position,
        Guid workId,
        CaseRepairSpecificationEntity? specification,
        ActionActor actor,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(actor);
        return new()
        {
            Id = Guid.NewGuid(),
            WorkId = workId,
            RepairSpecificationId = specification?.Id,
            RepairSpecification = specification,
            Position = position,
            LineType = line.Type,
            GuideCode = line.GuideCode,
            Description = line.Description,
            WorkUnits = line.WorkUnits,
            PaintWorkUnits = line.PaintWorkUnits,
            Quantity = line.Quantity,
            Price = line.Price,
            Unpriced = line.Unpriced,
            PartNumber = line.PartNumber,
            Betterment = line.Betterment,
            EvidenceLabel = line.EvidenceLabel,
            Justification = line.Justification,
            Materials = line.Materials,
            // The editor's operation vocabulary, projected from the persisted
            // line type by the one mapping that owns it. The line type stays
            // the value every rule reads; this column only makes the row
            // legible in the operation's own words.
            Operation = EstimateOperations.FromLineType(line.Type).ToString(),
            OriginalValuesJson = line.Origin is null
                ? null
                : JsonSerializer.Serialize(line.Origin, EfRepairSpecificationStore.JsonOptions),
            SourceDocumentIdentity = line.SourceDocumentIdentity,
            SourceDocumentVersionId = line.SourceDocumentVersionId,
            SourceDocumentSha256 = line.SourceDocumentSha256,
            SourceRowIdentity = line.SourceRowIdentity,
            AmendedBy = line.AmendedBy,
            AmendedAtUtc = line.AmendedAtUtc,
            RecordedByKind = actor.Kind.ToString(),
            RecordedBy = actor.SubjectId,
            RecordedAtUtc = now
        };
    }

    public static object Evidence(CaseEstimateLineEntity line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return new
        {
            line.Position,
            line.LineType,
            line.GuideCode,
            line.Description,
            line.WorkUnits,
            line.PaintWorkUnits,
            line.Quantity,
            line.Price,
            line.Unpriced,
            line.PartNumber,
            line.Betterment,
            line.EvidenceLabel,
            line.Justification
        };
    }
}
