using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Persists immutable case report generations over the Foundation
/// <c>CaseReportGenerations</c> and <c>GeneratedCaseArtifacts</c> tables.
/// </summary>
/// <remarks>
/// <para>
/// Every write is a short transaction and none of them holds a
/// lock through the renderer or Box: the freeze writes the snapshot and one
/// Pending artifact row, rendering and custody happen outside, and a second
/// short transaction records what custody actually did. This is deliberately
/// not <c>EfMarketResearchAiJobCompletionStore</c>'s shape.
/// </para>
/// <para>
/// The snapshot hash is the SHA-256 of the canonical serialization of the
/// snapshot's <em>material</em> facts — the freeze operation key, its actor
/// and its timestamp are excluded. A separate fee note bypasses fresh snapshot
/// assembly and extends its explicitly named current report generation.
/// </para>
/// </remarks>
public sealed class EfCaseReportGenerationStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    ICaseReportSnapshotSource snapshotSource,
    IReadLogicalDocumentVersion documentReader,
    TimeProvider timeProvider)
    : ICaseReportGenerationStore, IGeneratedCaseArtifactStore,
      IEstimateDocumentPresentationStore
{
    internal const string PolicyVersion = "case_report_generation/v1";
    internal const string ReadyEventKind = "case_report_generation_ready";
    internal const string FrozenEventKind = "case_report_generation_frozen";
    internal const string ArtifactConfirmedEventKind = "case_report_artifact_confirmed";
    internal const string ArtifactOutcomeEventKind = "case_report_artifact_outcome_recorded";
    internal const string StaleEventKind = "case_report_generation_stale";

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<CaseReportFreezeResult> FreezeAsync(
        FreezeCaseReportGenerationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        var operationKey = ValidateOperationKey(request.OperationKey);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);

        async Task<CaseReportFreezeResult?> ResolveReplayAsync()
        {
            var replay = await context.Set<GeneratedCaseArtifactEntity>()
                .SingleOrDefaultAsync(item => item.OperationKey == operationKey, cancellationToken)
                .ConfigureAwait(false);
            if (replay is null)
            {
                return null;
            }

            await RequireReplayIdentityAsync(context, request, replay, cancellationToken)
                .ConfigureAwait(false);
            var replayed = await RequireRecordAsync(
                context, request.CaseId, replay.GenerationId, cancellationToken).ConfigureAwait(false);
            return new(
                replay.State == nameof(CaseReportArtifactStatus.Confirmed)
                    ? CaseReportFreezeOutcome.AlreadyConfirmed
                    : CaseReportFreezeOutcome.Frozen,
                replayed,
                replay.Id,
                []);
        }

        // Replay identity is resolved from the stored command before any
        // current report facts or dates are sampled. The transactional check
        // below closes the race with a concurrent first application.
        if (await ResolveReplayAsync().ConfigureAwait(false) is { } resolvedReplay)
        {
            return resolvedReplay;
        }

        if (request.Kind == CaseReportArtifactKind.AssessmentReport
            && request.TargetGenerationId is not null)
        {
            throw new InvalidOperationException("The case report generation is unavailable.");
        }
        if (request.Kind != CaseReportArtifactKind.AssessmentReport
            && request.TargetGenerationId is null)
        {
            throw new InvalidOperationException("The case report generation is unavailable.");
        }

        // A report freezes freshly projected facts. A separate fee note must
        // instead use the explicitly targeted generation's frozen snapshot;
        // it must not resample today's date or current fee facts.
        CaseReportFreezeInputs? inputs = null;
        if (request.Kind == CaseReportArtifactKind.AssessmentReport)
        {
            // The version is re-read and required under the lock below, so the
            // source's own closing re-read of it is skipped (#1952).
            inputs = await snapshotSource
                .GetAsync(
                    request.CaseId,
                    request.Actor,
                    request.Work,
                    new ReportProjectionReuse(request.Work) { CallerRechecksVersion = true },
                    cancellationToken)
                .ConfigureAwait(false);
            if (inputs is null)
            {
                return new(CaseReportFreezeOutcome.NotFound, null, null, []);
            }
        }

        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken)
            .ConfigureAwait(false);

        if (await ResolveReplayAsync().ConfigureAwait(false) is { } concurrentReplay)
        {
            return concurrentReplay;
        }

        var workflow = await context.CaseWorkflows
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
            .ConfigureAwait(false);
        if (workflow is null)
        {
            return new(CaseReportFreezeOutcome.NotFound, null, null, []);
        }

        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.Require(
            workflow, request.Actor, request.ExpectedCaseVersion, request.LeaseToken, now);
        if (request.Kind != CaseReportArtifactKind.AssessmentReport)
        {
            return await FreezeCompanionAsync(
                context, transaction, workflow, request, operationKey, now, cancellationToken)
                .ConfigureAwait(false);
        }

        var reportInputs = inputs
            ?? throw new ArgumentOutOfRangeException(nameof(request), request.Kind, "Unsupported report artifact kind.");
        CaseMutationGuard.RequireVersion(workflow, reportInputs.CaseVersion);
        // A report is made from the work the request names: the current work,
        // or the Inspection work of a Case that has its Audit (operator,
        // 1 October 2026). Create audit bumps the version, so inputs read for
        // a work that is no longer the one addressed are refused as stale.
        var workId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken)
            .ConfigureAwait(false);
        if (workId != reportInputs.WorkId)
        {
            throw new CaseVersionConflictException(
                request.CaseId, reportInputs.CaseVersion, workflow.Version);
        }

        // Automatic custody does not consume a staff edit lease or advance its
        // Case version. Recheck all source membership/metadata under the
        // Case's workflow lock, which custody's confirmation also takes, so a
        // newly confirmed or removed source cannot slip between the outside
        // projection and the frozen snapshot.
        var confirmed = await EfAssessmentReportProjectionSource.ConfirmedDocumentsAsync(
            context, request.CaseId, cancellationToken);
        var currentSources = EfAssessmentReportProjectionSource.ReportSources(confirmed);
        var currentImages = EfAssessmentReportProjectionSource.ConfirmedImageSources(confirmed);
        if (!currentSources.SequenceEqual(reportInputs.Projection.Sources)
            || currentImages.Count != reportInputs.Readiness.ConfirmedImageSources.Count
            || currentImages.Any(pair =>
                !reportInputs.Readiness.ConfirmedImageSources.TryGetValue(pair.Key, out var captured)
                || pair.Value != captured))
        {
            throw new InvalidOperationException(
                "The source evidence changed while report inputs were being read; generate again.");
        }

        var readiness = CaseReportReadiness.Evaluate(reportInputs.Readiness);
        if (!readiness.IsReady)
        {
            return new(CaseReportFreezeOutcome.NotReady, null, null, readiness.Reasons);
        }

        var reportDate = CaseReportReadiness.ResolveReportDate(
            readiness.RecordedReportDate,
            LondonCalendar.DateAt(now));
        var projected = AssessmentReportProjection.Project(
            reportInputs.Projection with { ReportDate = reportDate });
        if (projected.Snapshot is null)
        {
            return new(CaseReportFreezeOutcome.NotReady, null, null, projected.Reasons);
        }

        var snapshot = BuildSnapshot(request, reportInputs, readiness, projected.Snapshot, reportDate, now, operationKey);
        // The report's file name is frozen with it, read under the same lock:
        // the Principal's name for this report as the work's sends stand.
        var naming = await context.Cases.AsNoTracking()
            .Where(item => item.Id == request.CaseId)
            .Select(item => new
            {
                item.Type,
                item.Principal.InspectionReportNameFirst,
                item.Principal.InspectionReportNameResend,
                item.Principal.AuditReportNameFirst,
                item.Principal.AuditReportNameResend,
                item.Principal.AuditReportNameInitial,
            })
            .SingleAsync(cancellationToken)
            .ConfigureAwait(false);
        var sentCount = await EfCaseReportSendHistoryQueries.SentCountAsync(context, workId, cancellationToken)
            .ConfigureAwait(false);
        snapshot = snapshot with
        {
            ReportFileName = CaseReportDeliveryNaming.ReportName(
                snapshot,
                sentCount,
                new PrincipalReportNames(
                    naming.InspectionReportNameFirst,
                    naming.InspectionReportNameResend,
                    naming.AuditReportNameFirst,
                    naming.AuditReportNameResend,
                    naming.AuditReportNameInitial),
                CaseTypeCodes.Parse(naming.Type),
                reportInputs.WorkKind) + CaseReportDeliveryNaming.Extension,
            // The guide the Engineer's Value came from, as the Original
            // report card names it.
            EngineerValueGuide = reportInputs.EngineerValueGuide,
        };
        var profiles = await EfStaffAccountQueries.ListSignOffEngineersAsync(context, cancellationToken).ConfigureAwait(false);
        if (!await SignatoryMatchesAsync(context, snapshot, CaseSignOffEngineerResolver.Resolve(
                workflow.SignOffEngineerId, workflow.AssignedEngineerId, profiles), [], cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "The sign-off Engineer changed while report inputs were being read; generate again.");
        }
        var snapshotHash = HashOf(MaterialOf(snapshot));

        // A Principal's rule on "the report is generated" runs for a genuinely
        // new generation only, decided here before it runs: never on a reuse,
        // and never letting its own move of the Case version make a reuse
        // look new. Its one action, the Inspection date, is written in this
        // transaction, and the report is frozen with it at the final version.
        if (!await context.Set<CaseReportGenerationEntity>().AsNoTracking()
                .AnyAsync(
                    item => item.WorkId == workId
                        && item.SnapshotHash == snapshotHash
                        && item.SupersededById == null
                        && item.State != nameof(CaseReportGenerationState.Stale),
                    cancellationToken)
                .ConfigureAwait(false))
        {
            var versionBeforeRules = workflow.Version;
            await PrincipalRuleRunner.RunWhenAsync(
                    context, workflow, workId, PrincipalRuleEvent.ReportGenerated, now, cancellationToken)
                .ConfigureAwait(false);
            if (workflow.Version != versionBeforeRules)
            {
                var ruleSnapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                    .SingleAsync(item => item.WorkId == workId, cancellationToken)
                    .ConfigureAwait(false);
                var assessment = reportInputs.Projection.Assessment;
                reportInputs = reportInputs with
                {
                    CaseVersion = workflow.Version,
                    Projection = reportInputs.Projection with
                    {
                        Assessment = assessment with
                        {
                            CaseVersion = workflow.Version,
                            CaseOwned = assessment.CaseOwned with
                            {
                                InspectionDate = CaseDataFieldWriter.ReadEditable(ruleSnapshot).InspectionDate
                            }
                        }
                    }
                };
                projected = AssessmentReportProjection.Project(
                    reportInputs.Projection with { ReportDate = reportDate });
                if (projected.Snapshot is null)
                {
                    // Nothing is saved: the rule's write goes with the refusal.
                    return new(CaseReportFreezeOutcome.NotReady, null, null, projected.Reasons);
                }

                snapshot = BuildSnapshot(request, reportInputs, readiness, projected.Snapshot, reportDate, now, operationKey) with
                {
                    ReportFileName = snapshot.ReportFileName,
                    EngineerValueGuide = snapshot.EngineerValueGuide,
                };
                snapshotHash = HashOf(MaterialOf(snapshot));
            }
        }

        // Reuse only the work's current, un-staled generation: a stale or
        // superseded generation with the same material hash is history, not
        // a deliverable snapshot — reusing it would wedge the report journey
        // on an undeliverable current forever (B09 review, lifecycle).
        var generation = await context.Set<CaseReportGenerationEntity>()
            .SingleOrDefaultAsync(
                item => item.WorkId == workId
                    && item.SnapshotHash == snapshotHash
                    && item.SupersededById == null
                    && item.State != nameof(CaseReportGenerationState.Stale),
                cancellationToken)
            .ConfigureAwait(false);
        if (generation is null)
        {
            generation = new CaseReportGenerationEntity
            {
                Id = Guid.NewGuid(),
                CaseId = request.CaseId,
                WorkId = workId,
                CaseVersion = workflow.Version,
                SnapshotHash = snapshotHash,
                SnapshotJson = JsonSerializer.Serialize(snapshot, SnapshotJsonOptions),
                TemplateVersion = request.TemplateVersion,
                RendererVersion = request.RendererVersion,
                State = nameof(CaseReportGenerationState.Pending),
                GeneratedAtUtc = now,
                Version = 1,
                // An initial report's sends are counted nowhere, so the
                // queries that count read it from the row.
                IsInitial = snapshot.Report.InitialReport,
            };
            await SupersedeCurrentAsync(context, workId, generation.Id, cancellationToken)
                .ConfigureAwait(false);
            context.Set<CaseReportGenerationEntity>().Add(generation);
        }
        else if (await context.Set<GeneratedCaseArtifactEntity>()
            .SingleOrDefaultAsync(
                item => item.GenerationId == generation.Id && item.Kind == request.Kind.ToString(),
                cancellationToken).ConfigureAwait(false) is { } existing)
        {
            if (!string.Equals(existing.OperationKey, operationKey, StringComparison.Ordinal))
            {
                throw new CaseOperationConflictException(request.CaseId, operationKey);
            }

            // The same kind of the same frozen snapshot: reuse the artifact
            // row and its recorded operation key, never a second render
            // identity for the same bytes.
            var record = await RequireRecordAsync(context, request.CaseId, generation.Id, cancellationToken)
                .ConfigureAwait(false);
            return new(
                existing.State == nameof(CaseReportArtifactStatus.Confirmed)
                    ? CaseReportFreezeOutcome.AlreadyConfirmed
                    : CaseReportFreezeOutcome.Frozen,
                record,
                existing.Id,
                []);
        }

        var artifact = new GeneratedCaseArtifactEntity
        {
            Id = Guid.NewGuid(),
            GenerationId = generation.Id,
            Kind = request.Kind.ToString(),
            State = nameof(CaseReportArtifactStatus.Pending),
            OperationKey = operationKey,
        };
        context.Set<GeneratedCaseArtifactEntity>().Add(artifact);
        context.ActionHistory.Add(DocumentActionHistory.Succeeded(
            "case",
            request.CaseId.ToString("D"),
            FrozenEventKind,
            request.Actor,
            now,
            snapshot.OperationKey,
            request.Reason,
            afterJson: DocumentActionHistory.Serialize(new
            {
                GenerationId = generation.Id,
                ArtifactId = artifact.Id,
                Kind = request.Kind.ToString(),
                SnapshotHash = snapshotHash,
                CaseVersion = workflow.Version,
                snapshot.TemplateVersion,
                snapshot.RendererVersion,
                snapshot.ReportDate,
            })));

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        var frozen = await RequireRecordAsync(context, request.CaseId, generation.Id, cancellationToken)
            .ConfigureAwait(false);
        return new(CaseReportFreezeOutcome.Frozen, frozen, artifact.Id, []);
    }

    private static async Task<CaseReportFreezeResult> FreezeCompanionAsync(
        PegasusDbContext context,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CaseWorkflowEntity workflow,
        FreezeCaseReportGenerationRequest request,
        string operationKey,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // A companion document belongs to the generation it targets, which
        // must be of the work the request names (the current work, or the
        // Inspection's once the Audit exists) and still that work's current one.
        var workId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken)
            .ConfigureAwait(false);
        var generation = await context.Set<CaseReportGenerationEntity>()
            .SingleOrDefaultAsync(
                item => item.Id == request.TargetGenerationId
                    && item.CaseId == request.CaseId
                    && item.WorkId == workId
                    && item.SupersededById == null,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The case report generation is unavailable.");
        if (generation.State == nameof(CaseReportGenerationState.Stale))
        {
            throw new InvalidOperationException("The case report generation is unavailable.");
        }

        var snapshot = DeserializeSnapshot(generation);
        var report = await context.Set<GeneratedCaseArtifactEntity>()
            .SingleOrDefaultAsync(
                item => item.GenerationId == generation.Id
                    && item.Kind == nameof(CaseReportArtifactKind.AssessmentReport),
                cancellationToken)
            .ConfigureAwait(false);
        // An initial report has no fee note: it comes with the report after
        // the repairer's invoice.
        if (generation.State != nameof(CaseReportGenerationState.Confirmed)
            || report?.State != nameof(CaseReportArtifactStatus.Confirmed)
            || (generation.IsInitial && request.Kind == CaseReportArtifactKind.FeeNote))
        {
            throw new InvalidOperationException("The case report generation is unavailable.");
        }

        var kind = request.Kind.ToString();
        var existing = await context.Set<GeneratedCaseArtifactEntity>()
            .SingleOrDefaultAsync(
                item => item.GenerationId == generation.Id && item.Kind == kind,
                cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            if (!string.Equals(existing.OperationKey, operationKey, StringComparison.Ordinal))
            {
                throw new CaseOperationConflictException(request.CaseId, operationKey);
            }

            var record = await RequireRecordAsync(
                context, request.CaseId, generation.Id, cancellationToken).ConfigureAwait(false);
            return new(
                existing.State == nameof(CaseReportArtifactStatus.Confirmed)
                    ? CaseReportFreezeOutcome.AlreadyConfirmed
                    : CaseReportFreezeOutcome.Frozen,
                record,
                existing.Id,
                []);
        }

        var artifact = new GeneratedCaseArtifactEntity
        {
            Id = Guid.NewGuid(),
            GenerationId = generation.Id,
            Kind = kind,
            State = nameof(CaseReportArtifactStatus.Pending),
            OperationKey = operationKey,
        };
        context.Set<GeneratedCaseArtifactEntity>().Add(artifact);
        context.ActionHistory.Add(DocumentActionHistory.Succeeded(
            "case",
            request.CaseId.ToString("D"),
            FrozenEventKind,
            request.Actor,
            now,
            operationKey,
            request.Reason,
            afterJson: DocumentActionHistory.Serialize(new
            {
                GenerationId = generation.Id,
                ArtifactId = artifact.Id,
                Kind = kind,
                generation.SnapshotHash,
                CaseVersion = workflow.Version,
                snapshot.TemplateVersion,
                snapshot.RendererVersion,
                snapshot.ReportDate,
            })));

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var frozen = await RequireRecordAsync(
            context, request.CaseId, generation.Id, cancellationToken).ConfigureAwait(false);
        return new(CaseReportFreezeOutcome.Frozen, frozen, artifact.Id, []);
    }

    private static async Task RequireReplayIdentityAsync(
        PegasusDbContext context,
        FreezeCaseReportGenerationRequest request,
        GeneratedCaseArtifactEntity replay,
        CancellationToken cancellationToken)
    {
        // The Principal's Report images is read with the generation, in the
        // same command: whether the report carries vehicle images is decided
        // by it, not by the request.
        var row = await (
                from item in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                join @case in context.Cases.AsNoTracking() on item.CaseId equals @case.Id
                where item.Id == replay.GenerationId
                select new { Generation = item, @case.Principal.ReportImages })
            .SingleAsync(cancellationToken)
            .ConfigureAwait(false);
        var generation = row.Generation;
        var targetMatches = request.Kind == CaseReportArtifactKind.AssessmentReport
            ? request.TargetGenerationId is null
            : request.TargetGenerationId == generation.Id;
        // A report replayed after its Principal's image setting changed would be
        // a different report from the one frozen under this key.
        var imagesMatch = request.Kind != CaseReportArtifactKind.AssessmentReport
            || DeserializeSnapshot(generation).Report.IncludeVehicleImages
                == row.ReportImages;
        if (generation.CaseId != request.CaseId
            || !string.Equals(replay.Kind, request.Kind.ToString(), StringComparison.Ordinal)
            || !targetMatches
            || !imagesMatch)
        {
            throw new CaseOperationConflictException(request.CaseId, replay.OperationKey);
        }
    }

    public async Task<CaseReportGenerationRecord> ConfirmArtifactAsync(
        ConfirmCaseReportArtifactRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        RequireHash(request.Sha256);

        try
        {
            return await ConfirmInTransactionAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (StoreConcurrencyRetry.IsRetryable(exception))
        {
            // The Worker's settle pass reached the same artifact and the
            // database ended one of the two transactions. Confirming is
            // idempotent, so a second attempt reads the row as the other left it.
            return await ConfirmInTransactionAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<CaseReportGenerationRecord> ConfirmInTransactionAsync(
        ConfirmCaseReportArtifactRequest request, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken)
            .ConfigureAwait(false);

        if (await ConfirmArtifactAsync(context, request, cancellationToken).ConfigureAwait(false))
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await RequireRecordAsync(context, request.CaseId, request.GenerationId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The same-context confirmation core the public confirmation and the
    /// Worker's settle pass both call inside their own transaction, so a
    /// generated artifact is confirmed one way whoever confirms it. An
    /// artifact already confirmed with the same bytes is left exactly as it
    /// stands and the answer is false. This never saves — the caller's
    /// transaction does.
    /// </summary>
    internal static async Task<bool> ConfirmArtifactAsync(
        PegasusDbContext context,
        ConfirmCaseReportArtifactRequest request,
        CancellationToken cancellationToken)
    {
        var caseKey = request.CaseId.ToString("D");
        var (generation, artifact) = await RequireArtifactAsync(
            context, request.CaseId, request.GenerationId, request.ArtifactId, cancellationToken)
            .ConfigureAwait(false);

        if (artifact.State == nameof(CaseReportArtifactStatus.Confirmed))
        {
            if (!string.Equals(artifact.Sha256, request.Sha256, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The generated artifact is already confirmed with different immutable bytes.");
            }

            return false;
        }

        artifact.State = nameof(CaseReportArtifactStatus.Confirmed);
        artifact.VersionId = request.VersionId;
        artifact.Sha256 = request.Sha256;
        artifact.FailureCode = null;

        context.ActionHistory.Add(DocumentActionHistory.Succeeded(
            "case",
            caseKey,
            ArtifactConfirmedEventKind,
            request.Actor,
            request.OccurredAtUtc,
            artifact.OperationKey,
            reason: "Confirmed the immutable generated artifact",
            afterJson: DocumentActionHistory.Serialize(new
            {
                GenerationId = generation.Id,
                ArtifactId = artifact.Id,
                artifact.Kind,
                request.DocumentId,
                request.VersionId,
                request.Sha256,
                request.ContentLength,
                request.FileName,
                request.MediaType,
                request.BoxFileId,
                request.BoxVersionId,
            })));

        var siblings = await context.Set<GeneratedCaseArtifactEntity>()
            .Where(item => item.GenerationId == generation.Id)
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        var everyArtifactConfirmed = siblings
            .All(item => item.Id == artifact.Id || item.State == nameof(CaseReportArtifactStatus.Confirmed));
        if (everyArtifactConfirmed && generation.State == nameof(CaseReportGenerationState.Pending))
        {
            generation.State = nameof(CaseReportGenerationState.Confirmed);
        }

        // A06: custody confirmation alone is never "ready". The generation
        // becomes ready only when every artifact it was asked for is
        // confirmed and no material change has staled it in the meantime.
        if (everyArtifactConfirmed && generation.State != nameof(CaseReportGenerationState.Stale))
        {
            var snapshot = DeserializeSnapshot(generation);
            var alreadyReady = await context.ActionHistory
                .AsNoTracking()
                .AnyAsync(
                    item => item.AggregateType == "case"
                        && item.AggregateId == caseKey
                        && item.EventKind == ReadyEventKind
                        && item.CorrelationId == snapshot.OperationKey,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!alreadyReady)
            {
                context.ActionHistory.Add(DocumentActionHistory.Succeeded(
                    "case",
                    caseKey,
                    ReadyEventKind,
                    request.Actor,
                    request.OccurredAtUtc,
                    snapshot.OperationKey,
                    reason: "Every artifact of the current case report generation is confirmed",
                    afterJson: DocumentActionHistory.Serialize(new
                    {
                        GenerationId = generation.Id,
                        generation.SnapshotHash,
                        generation.TemplateVersion,
                        generation.RendererVersion,
                        Artifacts = siblings
                            .OrderBy(item => item.Kind, StringComparer.Ordinal)
                            .Select(item => new { item.Id, item.Kind })
                            .ToArray(),
                    })));
            }
        }

        return true;
    }

    public async Task<CaseReportGenerationRecord> RecordArtifactOutcomeAsync(
        RecordCaseReportArtifactOutcomeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        if (request.Status == CaseReportArtifactStatus.Confirmed)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request), request.Status, "A confirmation is recorded through ConfirmArtifactAsync.");
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken)
            .ConfigureAwait(false);

        var (generation, artifact) = await RequireArtifactAsync(
            context, request.CaseId, request.GenerationId, request.ArtifactId, cancellationToken)
            .ConfigureAwait(false);
        if (artifact.State == nameof(CaseReportArtifactStatus.Confirmed))
        {
            throw new InvalidOperationException(
                "A confirmed generated artifact is immutable and never returns to an unresolved state.");
        }

        artifact.State = request.Status.ToString();
        // The logical version is retained so a retry after a process restart
        // can ask custody what actually happened instead of rendering blind.
        // Everything else custody reported about the object — its document,
        // Box identities and pending storage key — lives on that version row.
        artifact.VersionId = request.VersionId;
        artifact.FailureCode = request.FailureCode;

        context.ActionHistory.Add(DocumentActionHistory.Succeeded(
            "case",
            request.CaseId.ToString("D"),
            ArtifactOutcomeEventKind,
            request.Actor,
            request.OccurredAtUtc,
            artifact.OperationKey,
            reason: $"Recorded the {request.Status} custody outcome of a generated artifact",
            afterJson: DocumentActionHistory.Serialize(new
            {
                GenerationId = generation.Id,
                ArtifactId = artifact.Id,
                artifact.Kind,
                Status = request.Status.ToString(),
                request.DocumentId,
                request.VersionId,
                request.BoxFileId,
                request.BoxVersionId,
                request.PendingContentStorageKey,
                request.FailureCode,
            })));

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return await RequireRecordAsync(context, request.CaseId, request.GenerationId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<CaseReportGenerationRecord?> GetAsync(
        ActionActor actor, Guid caseId, Guid generationId, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await LoadRecordAsync(context, caseId, generationId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CaseReportGenerationRecord> GetForDeliveryAsync(
        SendCaseReportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CaseReportDeliveryPolicy.RequireSender(request.Actor);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var generation = await LoadRecordAsync(context, request.CaseId, request.GenerationId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Case report generation '{request.GenerationId}' is unavailable on case '{request.CaseId}'.");
        var workflow = await context.CaseWorkflows
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");

        // A work's current report is delivered: the current work's, or the
        // Inspection's once the Audit exists, which stays deliverable on its
        // own work (operator, 1 October 2026). The generation must be of the
        // work the request names.
        var workId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken)
            .ConfigureAwait(false);
        if (generation.WorkId != workId)
        {
            throw new InvalidOperationException("The case report generation is unavailable.");
        }
        CaseReportDeliveryPolicy.RequireDeliverable(
            generation.Id,
            generation.State,
            generation.SupersededById is null,
            generation.Version,
            request.ExpectedGenerationVersion);
        CaseMutationGuard.Require(
            workflow, request.Actor, request.ExpectedCaseVersion, request.LeaseToken, timeProvider.GetUtcNow());
        return generation;
    }

    public async Task<CaseReportGenerationRecord?> GetCurrentAsync(
        ActionActor actor, Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var selectedWorkIds = CaseWorkScope.SelectedIds(context, caseId, work);
        var current = await context.Set<CaseReportGenerationEntity>()
            .AsNoTracking()
            .Where(item => selectedWorkIds.Contains(item.WorkId) && item.SupersededById == null)
            .OrderByDescending(item => item.GeneratedAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (current is null)
        {
            return null;
        }

        var artifacts = await ArtifactsByGenerationAsync(context, [current.Id], cancellationToken)
            .ConfigureAwait(false);
        return Map(current, artifacts);
    }

    public async Task<IReadOnlyList<CaseReportGenerationRecord>> ListAsync(
        ActionActor actor, Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workId = await CaseWorkScope.ResolveIdAsync(context, caseId, work, cancellationToken)
            .ConfigureAwait(false);
        var generations = await context.Set<CaseReportGenerationEntity>()
            .AsNoTracking()
            .Where(item => item.WorkId == workId)
            .OrderByDescending(item => item.GeneratedAtUtc)
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        var artifacts = await ArtifactsByGenerationAsync(
            context, generations.Select(item => item.Id).ToArray(), cancellationToken).ConfigureAwait(false);
        return generations.Select(item => Map(item, artifacts)).ToArray();
    }

    /// <summary>
    /// Records a preview viewing as a Case-history event distinct from a
    /// generation event: a preview mutates nothing, so before and after
    /// version stay equal, exactly as an operator note does. The Case's
    /// <c>(CaseId, OperationKey)</c> index is the same race-safe idempotency
    /// boundary every other Case mutation replay uses; the key already
    /// encodes "this Case, this artifact kind, this staff member, this
    /// London day", so a second call within the boundary is a silent no-op.
    /// </summary>
    public async Task RecordDraftPreviewedAsync(
        RecordCaseReportDraftPreviewedRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await RecordPresentationEventAsync(
            context,
            request.CaseId,
            CaseReportPresentationEvents.DraftPreviewed,
            OperationKeyOf(
                "case-report-draft-previewed",
                request.CaseId.ToString("D"),
                request.Kind.ToString(),
                request.Actor,
                request.OccurredAtUtc),
            request.Actor,
            request.Kind == CaseReportArtifactKind.FeeNote
                ? "Fee note draft previewed"
                : "Report draft previewed",
            request.OccurredAtUtc,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordPreviewedAsync(
        RecordEstimateDocumentPreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await RecordPresentationEventAsync(
            context,
            request.CaseId,
            CaseReportPresentationEvents.EstimateDocumentPreviewed,
            OperationKeyOf(
                "case-estimate-document-previewed",
                request.EstimateId.ToString("D"),
                request.EstimateVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                request.Actor,
                request.OccurredAtUtc),
            request.Actor,
            "Estimate document previewed",
            request.OccurredAtUtc,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> MarkStaleAsync(
        Guid caseId, string reasonCode, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken)
            .ConfigureAwait(false);
        var marked = await MarkStaleAsync(
            context, caseId, reasonCode, timeProvider.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
        if (marked == 0)
        {
            return 0;
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return marked;
    }

    /// <summary>
    /// The same-context stale core the sibling B stores call inside their
    /// own transactions, so a material change and the staleness it causes
    /// commit atomically. A change that edits no work of its own moves the
    /// current work's report. This never saves — the caller's transaction
    /// does.
    /// </summary>
    internal static async Task<int> MarkStaleAsync(
        PegasusDbContext context,
        Guid caseId,
        string reasonCode,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken)
            .ConfigureAwait(false);
        return await MarkWorkStaleAsync(context, caseId, workId, reasonCode, nowUtc, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Marks the current work's current generation stale when it is an
    /// initial report: what made it initial, the garage's authorisation, no
    /// longer stands. Any other report is left as it is. Like the rest, this
    /// never saves.
    /// </summary>
    internal static async Task<int> MarkInitialStaleAsync(
        PegasusDbContext context,
        Guid caseId,
        string reasonCode,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken)
            .ConfigureAwait(false);
        var initial = await context.Set<CaseReportGenerationEntity>().AsNoTracking()
            .AnyAsync(
                item => item.WorkId == workId
                    && item.SupersededById == null
                    && item.State != nameof(CaseReportGenerationState.Stale)
                    && item.IsInitial,
                cancellationToken)
            .ConfigureAwait(false);
        return initial
            ? await MarkWorkStaleAsync(context, caseId, workId, reasonCode, nowUtc, cancellationToken)
                .ConfigureAwait(false)
            : 0;
    }

    /// <summary>
    /// Marks the current generation of <paramref name="workId"/> stale: an
    /// edit stales the report of the work it edited, never the other work's
    /// (operator, 2 October 2026), unless the value is the Case's and both
    /// print it. A superseded generation keeps its bytes,
    /// its state and its history exactly as issued. This never calls
    /// <c>SaveChanges</c>: the state is one UPDATE in the open transaction and
    /// the history rows ride the caller's save.
    /// </summary>
    internal static async Task<int> MarkWorkStaleAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        string reasonCode,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        // A generation this context already staled and has not yet saved still
        // reads as not Stale to a caller that has not saved (the state used to
        // reach the database only with the save), so a second rule in the same
        // save records its own stale history row against it, as before. The
        // record is the short list of instances this context staled since its
        // last save; an instance a pooled context's reset has detached reads
        // Detached and is not met again. The list is read, never the tracker.
        Guid[] pending = [];
        if (StalingContexts.TryGetValue(context, out var staled))
        {
            pending = staled
                .Where(item => item.WorkId == workId
                    && item.SupersededById == null
                    && context.Entry(item).State != EntityState.Detached)
                .Select(item => item.Id)
                .ToArray();
        }
        var query = context.Set<CaseReportGenerationEntity>()
            .Where(item => item.WorkId == workId && item.SupersededById == null);
        if (pending.Length == 0)
        {
            query = query.Where(item => item.State != nameof(CaseReportGenerationState.Stale));
        }
        else
        {
            query = query.Where(item => item.State != nameof(CaseReportGenerationState.Stale)
                || pending.Contains(item.Id));
        }

        var current = await query.ToArrayAsync(cancellationToken).ConfigureAwait(false);
        if (current.Length == 0)
        {
            return 0;
        }

        // History first: an unreadable snapshot throws before any row is written.
        foreach (var generation in current)
        {
            MarkGenerationStale(context, caseId, generation, reasonCode, nowUtc);
        }

        // One UPDATE over the set, in the caller's open transaction. The rows
        // read above carry Stale in memory; the column is now Stale in the
        // database too, so its original value is set to Stale and SaveChanges
        // is told not to write it again. Clearing IsModified alone would revert
        // the current value to the original one.
        var fresh = current.Where(item => !pending.Contains(item.Id)).ToArray();
        if (fresh.Length > 0)
        {
            var ids = fresh.Select(item => item.Id).ToArray();
            await context.Set<CaseReportGenerationEntity>()
                .Where(item => ids.Contains(item.Id))
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(item => item.State, nameof(CaseReportGenerationState.Stale)),
                    cancellationToken)
                .ConfigureAwait(false);
            StalingContexts.GetValue(context, StartRecord).AddRange(fresh);
        }

        foreach (var generation in current)
        {
            var state = context.Entry(generation).Property(item => item.State);
            state.OriginalValue = nameof(CaseReportGenerationState.Stale);
            state.IsModified = false;
        }

        return current.Length;
    }

    // The generations a context has staled by set UPDATE and not yet saved.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbContext, List<CaseReportGenerationEntity>>
        StalingContexts = new();

    private static List<CaseReportGenerationEntity> StartRecord(DbContext context)
    {
        void Forget(object? sender, SavedChangesEventArgs e)
        {
            context.SavedChanges -= Forget;
            StalingContexts.Remove(context);
        }

        context.SavedChanges += Forget;
        return [];
    }

    private static void MarkGenerationStale(
        PegasusDbContext context,
        Guid caseId,
        CaseReportGenerationEntity generation,
        string reasonCode,
        DateTimeOffset nowUtc)
    {
        generation.State = nameof(CaseReportGenerationState.Stale);
        context.ActionHistory.Add(new ActionHistoryEntity
        {
            Id = Guid.NewGuid(),
            AggregateType = "case",
            AggregateId = caseId.ToString("D"),
            EventKind = StaleEventKind,
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = PolicyVersion,
            ActorRolesJson = "[]",
            OccurredAtUtc = nowUtc,
            Outcome = "Succeeded",
            CorrelationId = DeserializeSnapshot(generation).OperationKey,
            Reason = reasonCode,
            AfterJson = DocumentActionHistory.Serialize(new
            {
                GenerationId = generation.Id,
                generation.SnapshotHash,
                ReasonCode = reasonCode,
            }),
            PolicyVersion = PolicyVersion,
        });
    }

    /// <summary>
    /// Report outputs are not their own source evidence. The retained operation
    /// identity, not DocumentSource.Generated (also used by uploads), proves it.
    /// The caller commits source membership and invalidation together.
    /// </summary>
    internal static async Task<bool> SourceDocumentChangedAsync(
        PegasusDbContext context, Guid caseId, string operationKey,
        DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (await context.Set<GeneratedCaseArtifactEntity>()
                .AnyAsync(item => item.OperationKey == operationKey, cancellationToken))
        {
            return false;
        }

        await MarkStaleAsync(context, caseId, CaseReportStaleReasons.SourceDocumentsChanged,
            nowUtc, cancellationToken);
        return true;
    }

    internal static async Task MarkChangedSignatoriesStaleAsync(
        PegasusDbContext context, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var profiles = await EfStaffAccountQueries.ListSignOffEngineersAsync(context, cancellationToken);
        var signatureHashes = new Dictionary<Guid, string?>();
        var currentWorkIds = CaseWorkScope.CurrentWorkIds(context);
        var current = await (
            from generation in context.Set<CaseReportGenerationEntity>()
            join workflow in context.CaseWorkflows on generation.CaseId equals workflow.CaseId
            where generation.SupersededById == null
                && generation.State != nameof(CaseReportGenerationState.Stale)
                && currentWorkIds.Contains(generation.WorkId)
            select new { Generation = generation, workflow.SignOffEngineerId, workflow.AssignedEngineerId })
            .ToArrayAsync(cancellationToken);
        foreach (var row in current)
        {
            var signatory = CaseSignOffEngineerResolver.Resolve(
                row.SignOffEngineerId, row.AssignedEngineerId, profiles);
            if (!await SignatoryMatchesAsync(
                    context, DeserializeSnapshot(row.Generation), signatory, signatureHashes, cancellationToken))
            {
                // The row is the work's one current generation, already tracked.
                MarkGenerationStale(context, row.Generation.CaseId, row.Generation,
                    CaseReportStaleReasons.SignatoryChanged, nowUtc);
            }
        }
    }

    /// <summary>
    /// Whether the frozen signatory is still the resolved one. The signature
    /// bytes are read only once the cheaper fields already agree, and their
    /// hash is remembered per account in <paramref name="signatureHashes"/>.
    /// </summary>
    private static async Task<bool> SignatoryMatchesAsync(
        PegasusDbContext context,
        CaseReportGenerationSnapshot snapshot,
        SignOffEngineerProfile? profile,
        Dictionary<Guid, string?> signatureHashes,
        CancellationToken cancellationToken)
    {
        if (profile is null
            || snapshot.SignatoryStaffId != profile.StaffId
            || !string.Equals(snapshot.Report.Signatory.PrintedName, profile.PrintedName, StringComparison.Ordinal)
            || !string.Equals(snapshot.Report.Signatory.Qualifications, profile.Qualifications, StringComparison.Ordinal)
            || !string.Equals(snapshot.SignatureContentType, SignOffSignaturePolicy.MediaType, StringComparison.Ordinal))
        {
            return false;
        }

        if (!signatureHashes.TryGetValue(profile.StaffId, out var hash))
        {
            var signature = await EfStaffAccountQueries.GetSignOffSignatureAsync(
                context, profile.StaffId, cancellationToken).ConfigureAwait(false);
            hash = signature is null ? null : Convert.ToHexStringLower(SHA256.HashData(signature.Content));
            signatureHashes[profile.StaffId] = hash;
        }

        return string.Equals(snapshot.SignatureSha256, hash, StringComparison.Ordinal);
    }

    public async Task<LogicalDocumentContent> OpenAsync(
        ActionActor actor, Guid caseId, Guid generationId, Guid artifactId,
        CancellationToken cancellationToken)
    {
        var record = await GetAsync(actor, caseId, generationId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The case report generation is unavailable.");
        var artifact = record.Artifacts.SingleOrDefault(item => item.Id == artifactId)
            ?? throw new InvalidOperationException("The generated artifact is unavailable.");
        if (artifact.Status != CaseReportArtifactStatus.Confirmed)
        {
            throw new InvalidOperationException(
                "Only a confirmed generated artifact can be reopened; nothing is regenerated on read.");
        }

        var content = await documentReader.OpenAsync(
            new ReadLogicalDocumentVersionRequest(
                actor,
                artifact.DocumentId,
                artifact.VersionId,
                IntakeAssetId: null,
                caseId,
                IntakeReceiptId: null,
                artifact.Sha256!,
                artifact.ContentLength ?? 0),
            cancellationToken).ConfigureAwait(false);

        // Recorded only once the confirmed artifact's bytes are actually
        // reopened — a completed download, never a regeneration
        // attempt or a failed read.
        var occurredAtUtc = timeProvider.GetUtcNow();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        await RecordPresentationEventAsync(
            context,
            caseId,
            CaseReportPresentationEvents.ArtifactDownloaded,
            OperationKeyOf(
                "case-report-artifact-downloaded",
                artifactId.ToString("D"),
                artifact.Kind.ToString(),
                actor,
                occurredAtUtc),
            actor,
            artifact.Kind switch
            {
                CaseReportArtifactKind.FeeNote => "Fee note downloaded",
                // The Principal's own invoice is named as staff know it.
                CaseReportArtifactKind.PrincipalInvoice => "ULA Invoice downloaded",
                // An initial report's own file is named as the Report section names it.
                CaseReportArtifactKind.AssessmentReport when record.IsInitial => "Initial report downloaded",
                _ => "Report downloaded",
            },
            occurredAtUtc,
            cancellationToken).ConfigureAwait(false);

        return content;
    }

    /// <summary>
    /// The deterministic, race-safe operation key one view/download event
    /// dedupes on: this Case-scoped subject (a Case for a preview, one
    /// artifact for a download), this artifact kind, this staff member, this
    /// London calendar day. The key is hashed rather than concatenated
    /// verbatim because <c>CaseWorkflowEvents.OperationKey</c> is bounded to
    /// 100 characters and an automation subject id has no fixed length.
    /// </summary>
    private static string OperationKeyOf(
        string prefix, string subjectId, string kind, ActionActor actor, DateTimeOffset occurredAtUtc) =>
        prefix + ":" + CaseOperationReplay.Hash(string.Join(
            '|',
            subjectId,
            kind,
            actor.Kind.ToString(),
            actor.SubjectId,
            LondonCalendar.DateAt(occurredAtUtc).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>
    /// The shared write behind both presentation events: a
    /// Case-history row that never mutates the Case, so before and after
    /// version stay equal — the same shape <c>operator_note</c> already
    /// uses, and exempted from the per-version uniqueness index the same
    /// way. A concurrent duplicate raced the operation-key index and loses
    /// silently; nothing here needs a hash-equality replay check because the
    /// operation key already determines the recorded fact completely.
    /// </summary>
    private static async Task RecordPresentationEventAsync(
        PegasusDbContext context,
        Guid caseId,
        string eventType,
        string operationKey,
        ActionActor actor,
        string reason,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        var requestHash = CaseOperationReplay.Hash(operationKey);
        if (await CaseOperationReplay.FindAsync(context, caseId, operationKey, requestHash, cancellationToken)
            .ConfigureAwait(false))
        {
            return;
        }

        var workflow = await context.CaseWorkflows
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken)
            .ConfigureAwait(false);
        if (workflow is null)
        {
            return;
        }

        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            Workflow = workflow,
            EventType = eventType,
            OperationKey = operationKey,
            RequestHash = requestHash,
            ActorKind = actor.Kind.ToString(),
            ViaConnector = actor.ViaConnector,
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(actor.Roles.OrderBy(role => role)),
            Reason = reason,
            OccurredAtUtc = occurredAtUtc,
            BeforeVersion = workflow.Version,
            AfterVersion = workflow.Version,
        });

        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 })
        {
            // A concurrent identical view/download raced the operation-key
            // index; the winner already recorded today's event.
        }
    }

    private static CaseReportGenerationSnapshot BuildSnapshot(
        FreezeCaseReportGenerationRequest request,
        CaseReportFreezeInputs inputs,
        CaseReportReadinessResult readiness,
        AssessmentReportSnapshot report,
        DateOnly reportDate,
        DateTimeOffset now,
        string operationKey)
    {
        var signatory = readiness.Signatory
            ?? throw new InvalidOperationException("A ready case report has a resolved sign-off Engineer.");
        var signature = report.Signatory;
        var estimate = inputs.Readiness.CurrentEstimate
            ?? throw new InvalidOperationException("A ready case report has a Current estimate.");

        return new CaseReportGenerationSnapshot(
            request.CaseId,
            inputs.CaseVersion,
            inputs.CaseReference,
            operationKey,
            CaseReportActor.Of(request.Actor),
            now,
            signatory.StaffId,
            Convert.ToHexStringLower(SHA256.HashData(signature.SignatureContent)),
            signature.SignatureContentType,
            estimate.SpecificationId,
            estimate.Version,
            report.Costs,
            // The value the report prints is the recorded field; a card's
            // calculation row is frozen by identity only when one exists.
            report.EngineerValue,
            inputs.Readiness.AppliedValuation?.Id,
            readiness.Content,
            inputs.Projection.Guides ?? ReportGuideSources.None,
            reportDate,
            report.AgreedFee,
            report.FeeDescriptionLines,
            inputs.Projection.Sources
                .Select(source => new CaseReportSnapshotSource(
                    source.Name,
                    source.Version,
                    source.DocumentId ?? Guid.Empty,
                    source.VersionId ?? Guid.Empty,
                    source.Sha256,
                    source.BoxFileId,
                    source.BoxVersionId))
                .ToArray(),
            inputs.Projection.Photos
                .Select(photo => SnapshotImageOf(photo, inputs.Readiness.ConfirmedImageSources))
                .ToArray(),
            request.TemplateVersion,
            request.RendererVersion,
            // Bytes are never frozen: the hashes above pin them and they are
            // reopened through custody once, at render time.
            report with
            {
                Photos = [],
                Signatory = report.Signatory with { SignatureContent = [] },
            })
        {
            CurrentEstimate = estimate
        };
    }

    /// <summary>
    /// One prepared image as the snapshot pins it. The custody-confirmed
    /// source version supplies the document identity and length; it is looked
    /// up once.
    /// </summary>
    private static CaseReportSnapshotImage SnapshotImageOf(
        ReportImageEvidence photo, IReadOnlyDictionary<Guid, DocumentVersion> confirmed)
    {
        var occurrenceId = photo.OccurrenceId ?? Guid.Empty;
        confirmed.TryGetValue(occurrenceId, out var version);
        return new CaseReportSnapshotImage(
            occurrenceId,
            photo.VersionId ?? Guid.Empty,
            version?.DocumentId ?? Guid.Empty,
            version?.ContentLength ?? 0,
            photo.Sha256,
            photo.ContentType,
            photo.CustodyReference,
            photo.Role,
            photo.Order,
            photo.Rotation,
            photo.AppliedCrop,
            photo.BoxFileId,
            photo.BoxVersionId,
            photo.FullPage);
    }

    /// <summary>
    /// The snapshot's material facts: the freeze's own operation key, actor
    /// and timestamp are excluded so the same accepted facts hash to the same
    /// generation however many artifacts are asked of them.
    /// </summary>
    private static CaseReportGenerationSnapshot MaterialOf(CaseReportGenerationSnapshot snapshot) =>
        snapshot with
        {
            OperationKey = string.Empty,
            GeneratedBy = CaseReportActor.None,
            GeneratedAtUtc = default,
        };

    private static string HashOf(CaseReportGenerationSnapshot snapshot) =>
        Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot, SnapshotJsonOptions))));

    // Writes the database only: a generation of this work already tracked by the context would keep its
    // old values (EfRepairSpecificationStore.MakeCurrentAsync shows the .Local sync should a caller track one).
    private static async Task SupersedeCurrentAsync(
        PegasusDbContext context, Guid workId, Guid supersededById, CancellationToken cancellationToken)
    {
        await context.Set<CaseReportGenerationEntity>()
            .Where(item => item.WorkId == workId && item.SupersededById == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.SupersededById, supersededById)
                    .SetProperty(item => item.State, nameof(CaseReportGenerationState.Stale)),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<(CaseReportGenerationEntity Generation, GeneratedCaseArtifactEntity Artifact)>
        RequireArtifactAsync(
            PegasusDbContext context, Guid caseId, Guid generationId, Guid artifactId,
            CancellationToken cancellationToken)
    {
        var generation = await context.Set<CaseReportGenerationEntity>()
            .SingleOrDefaultAsync(item => item.Id == generationId && item.CaseId == caseId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The case report generation is unavailable.");
        var artifact = await context.Set<GeneratedCaseArtifactEntity>()
            .SingleOrDefaultAsync(
                item => item.Id == artifactId && item.GenerationId == generationId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The generated artifact is unavailable.");
        return (generation, artifact);
    }

    private static async Task<CaseReportGenerationRecord> RequireRecordAsync(
        PegasusDbContext context, Guid caseId, Guid generationId, CancellationToken cancellationToken) =>
        await LoadRecordAsync(context, caseId, generationId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The case report generation is unavailable.");

    private static async Task<CaseReportGenerationRecord?> LoadRecordAsync(
        PegasusDbContext context, Guid caseId, Guid generationId, CancellationToken cancellationToken)
    {
        var generation = await context.Set<CaseReportGenerationEntity>()
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == generationId && item.CaseId == caseId, cancellationToken)
            .ConfigureAwait(false);
        if (generation is null)
        {
            return null;
        }

        var artifacts = await ArtifactsByGenerationAsync(context, [generationId], cancellationToken)
            .ConfigureAwait(false);
        return Map(generation, artifacts);
    }

    /// <summary>
    /// Reads every artifact of the named generations, joining the custody
    /// version row for the document, Box and pending-storage identities the
    /// artifact table does not repeat.
    /// </summary>
    private static async Task<ILookup<Guid, CaseReportArtifactRecord>> ArtifactsByGenerationAsync(
        PegasusDbContext context, IReadOnlyList<Guid> generationIds, CancellationToken cancellationToken)
    {
        var rows = await (
                from artifact in context.Set<GeneratedCaseArtifactEntity>().AsNoTracking()
                where generationIds.Contains(artifact.GenerationId)
                join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                    on artifact.VersionId equals version.Id into versions
                from version in versions.DefaultIfEmpty()
                select new
                {
                    artifact.Id,
                    artifact.GenerationId,
                    artifact.Kind,
                    artifact.State,
                    artifact.OperationKey,
                    artifact.VersionId,
                    ArtifactSha256 = artifact.Sha256,
                    artifact.FailureCode,
                    DocumentId = (Guid?)version.DocumentId,
                    ContentLength = (long?)version.ContentLength,
                    FileName = (string?)version.FileName,
                    MediaType = (string?)version.MediaType,
                    version.BoxFileId,
                    version.BoxVersionId,
                    version.PendingContentStorageKey,
                })
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows
            .Select(row => new CaseReportArtifactRecord(
                row.Id,
                row.GenerationId,
                Enum.Parse<CaseReportArtifactKind>(row.Kind),
                Enum.Parse<CaseReportArtifactStatus>(row.State),
                row.OperationKey,
                row.DocumentId,
                row.VersionId,
                row.ArtifactSha256,
                row.ContentLength,
                row.FileName,
                row.MediaType,
                row.BoxFileId,
                row.BoxVersionId,
                row.PendingContentStorageKey,
                row.FailureCode))
            .ToLookup(record => record.GenerationId);
    }

    private static CaseReportGenerationRecord Map(
        CaseReportGenerationEntity generation, ILookup<Guid, CaseReportArtifactRecord> artifacts) =>
        new(
            generation.Id,
            generation.CaseId,
            generation.CaseVersion,
            generation.Version,
            generation.SnapshotHash,
            DeserializeSnapshot(generation),
            generation.TemplateVersion,
            generation.RendererVersion,
            Enum.Parse<CaseReportGenerationState>(generation.State),
            generation.GeneratedAtUtc,
            generation.SupersededById,
            artifacts[generation.Id].OrderBy(item => item.Kind).ToArray())
        {
            WorkId = generation.WorkId,
            WorkKind = CaseWorkKinds.Parse(generation.Work.Kind),
            IsInitial = generation.IsInitial,
        };

    private static CaseReportGenerationSnapshot DeserializeSnapshot(CaseReportGenerationEntity generation) =>
        JsonSerializer.Deserialize<CaseReportGenerationSnapshot>(
            generation.SnapshotJson, SnapshotJsonOptions)
        ?? throw new InvalidDataException(
            $"The frozen snapshot of case report generation '{generation.Id}' is unreadable.");

    private static void RequireHash(string sha256)
    {
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigitLower))
        {
            throw new ArgumentException("A lower-case SHA-256 hash is required.", nameof(sha256));
        }
    }

    private static string ValidateOperationKey(string operationKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        var normalized = operationKey.Trim();
        if (normalized.Length > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(operationKey), "The operation key cannot exceed 100 characters.");
        }

        return normalized;
    }
}

/// <summary>
/// Rehydrates a frozen snapshot for rendering: the pinned image and signature
/// bytes are reopened through the immutable custody reader and the staff
/// account, then re-verified against the frozen hashes. Nothing is re-read
/// from current state, so a later material change can never leak into an
/// already frozen generation's bytes.
/// </summary>
public sealed class EfCaseReportContentSource(
    IReadLogicalDocumentVersion documentReader,
    IStaffAccountQueries staffAccountQueries) : ICaseReportContentSource
{
    public async Task<AssessmentReportSnapshot> ComposeAsync(
        CaseReportGenerationSnapshot snapshot,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var signatory = await staffAccountQueries
            .GetSignOffSignatureAsync(snapshot.SignatoryStaffId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "The frozen sign-off Engineer account is no longer eligible to sign a report.");
        var signatureHash = Convert.ToHexStringLower(SHA256.HashData(signatory.Content));
        if (!signatureHash.Equals(snapshot.SignatureSha256, StringComparison.Ordinal))
        {
            throw new ReportRenderRejectedException(
                "The sign-off Engineer's signature no longer matches the frozen generation.");
        }

        // Nothing is read here, not even the lookups: they are made together
        // the first time an image opens, in two SQL calls whatever the number
        // of images, and each image's bytes are read through its own handle
        // when the renderer prints it. So a render holds at most the two
        // source images it is preparing (QuestPdfAssessmentReportRenderer
        // .ImagesPreparedAtOnce) and a queued render holds none. The lookups
        // belong to no one image: they run without any caller's token, and
        // each open waits for them with its own, so one cancelled open never
        // faults them for the images that open after it, and two first opens
        // at once share the one lookup.
        var lookups = new Lazy<Task<IReadOnlyList<PreparedLogicalDocumentRead>>>(() =>
            documentReader.PrepareAsync(
                actor,
                snapshot.CaseId,
                [.. snapshot.Images.Select(image => new LogicalDocumentVersionRead(
                    image.DocumentId, image.VersionId, image.Sha256, image.ContentLength))],
                CancellationToken.None));
        var photos = snapshot.Images
            .Select((image, index) => new ReportImageEvidence(
                image.FileName,
                image.ContentType,
                ReportImageContent.Opened(token => OpenAsync(image, lookups, index, token)),
                image.Sha256,
                image.Role,
                image.Order,
                image.Rotation,
                image.Crop,
                image.OccurrenceId,
                image.VersionId,
                image.BoxFileId,
                image.BoxVersionId,
                image.FullPage))
            .ToArray();

        return snapshot.Report with
        {
            Photos = photos,
            Signatory = snapshot.Report.Signatory with
            {
                SignatureContent = signatory.Content,
                SignatureContentType = snapshot.SignatureContentType,
            },
        };
    }

    /// <summary>
    /// One pinned image's bytes. The version is opened at its frozen length,
    /// so its bytes are read once into an array of exactly that length. Its
    /// lookups were made with every other image's, the first time any opened.
    /// </summary>
    private static async Task<byte[]> OpenAsync(
        CaseReportSnapshotImage image,
        Lazy<Task<IReadOnlyList<PreparedLogicalDocumentRead>>> lookups,
        int index,
        CancellationToken cancellationToken)
    {
        var prepared = (await lookups.Value.WaitAsync(cancellationToken).ConfigureAwait(false))[index];
        await using var content = await prepared.OpenAsync(cancellationToken).ConfigureAwait(false);
        var bytes = new byte[image.ContentLength];
        await content.Content.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return bytes;
    }
}
