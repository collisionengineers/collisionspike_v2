using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfIntakeMutationStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider? timeProvider = null)
    : IIntakeMutationStore, IAutomaticCaseAssociationStore,
      IAutomaticMailCaseAssociationEvidenceQueries,
      IAutomaticCaseEvidencePromotionStore
{
    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;
    public async Task<AutomaticCaseEvidencePromotionPreparation> PrepareAsync(
        AutomaticCaseEvidencePromotionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.IntakeReceiptId == Guid.Empty || request.CaseId == Guid.Empty
            || request.AssetIds.Count == 0 || request.AssetIds.Any(id => id == Guid.Empty)
            || request.AssetIds.Distinct().Count() != request.AssetIds.Count)
        {
            throw new ArgumentException("A receipt, Case and distinct retained assets are required.", nameof(request));
        }

        var operationKey = AutomaticCaseEvidencePromotionOperationKey.Plan(request.IntakeReceiptId);
        var assetIds = request.AssetIds.Order().ToArray();
        // The photo link hold-back is kept in the plan but not hashed: a
        // receipt's channel never changes, and hashing it would make every
        // plan recorded before it conflict on replay.
        var requestHash = Hash(JsonSerializer.Serialize(new
        {
            request.IntakeReceiptId,
            request.CaseId,
            AssetIds = assetIds,
            request.HasSelectedPhotographs
        }));
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireCaseQueryLockAsync(
            context, transaction, request.CaseId, request.IntakeReceiptId, cancellationToken);

        var receipt = await context.IntakeReceipts
            .SingleOrDefaultAsync(item => item.Id == request.IntakeReceiptId, cancellationToken)
            ?? throw new KeyNotFoundException("The intake receipt does not exist.");
        // One rule for whether this Case may receive the receipt's evidence,
        // shared with every custody step (IntakePromotionTarget): a staff
        // decision files on any Case in any state, the pipeline's own only
        // where automatic association is accepted.
        var target = await IntakePromotionTarget.EvaluateAsync(
            context, request.CaseId, request.IntakeReceiptId, cancellationToken);
        if (target.Disposition == CaseFilingTargetDisposition.NotApplicable)
        {
            return new(AutomaticCaseEvidencePromotionPreparationDisposition.NotApplicable);
        }

        var replay = await context.IntakeMutationHistory
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationKey == operationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.IntakeReceiptId != request.IntakeReceiptId
                || replay.CaseId != request.CaseId
                || !FixedTimeHashEquals(replay.RequestFingerprint, requestHash))
            {
                throw new IntakeOperationConflictException();
            }
            if (await context.IntakeMutationHistory.AsNoTracking().AnyAsync(
                    item => item.OperationKey
                        == $"case-intake-promotion-complete:{request.IntakeReceiptId:N}",
                    cancellationToken))
            {
                return new(AutomaticCaseEvidencePromotionPreparationDisposition.NotApplicable);
            }

            return new(AutomaticCaseEvidencePromotionPreparationDisposition.Ready, request.CaseId, target.Version);
        }

        var actualAssetIds = await context.IntakeAssets.AsNoTracking()
            .Where(asset => asset.IntakeReceiptId == request.IntakeReceiptId
                && assetIds.Contains(asset.Id))
            .Select(asset => asset.Id)
            .ToArrayAsync(cancellationToken);
        if (actualAssetIds.Length != assetIds.Length)
        {
            throw new IntakeAssociationConflictException(
                "The retained evidence changed before automatic Case filing began.");
        }

        context.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = request.IntakeReceiptId,
            CaseId = request.CaseId,
            EventType = "intake_case_evidence_promotion_started",
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = "intake-processing",
            ActorRolesJson = "[]",
            Reason = "Automatic filing of retained receipt evidence on its uniquely associated Case.",
            OperationKey = operationKey,
            RequestFingerprint = requestHash,
            OccurredAtUtc = timeProvider.GetUtcNow(),
            ExpectedIntakeVersion = receipt.Version,
            BeforeIntakeVersion = receipt.Version,
            AfterIntakeVersion = receipt.Version,
            ExpectedCaseVersion = target.Version,
            BeforeCaseVersion = target.Version,
            AfterCaseVersion = target.Version,
            // The plan carries the photo link hold-back to the confirmation
            // that would otherwise complete the Case's images.
            AfterJson = JsonSerializer.Serialize(
                new AutomaticCaseEvidencePromotionPlan(
                    assetIds,
                    request.HasSelectedPhotographs,
                    request.DefersCaseImageCompletion))
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(AutomaticCaseEvidencePromotionPreparationDisposition.Ready, request.CaseId, target.Version);
    }

    /// <summary>
    /// The association a member of staff declared before uploading (Add
    /// evidence on a Case page): written in their name, receipt-side only, in
    /// the same shape as <see cref="AssociateFromMatchAsync"/>. Any prior
    /// association row — the pipeline's, or one staff made or reversed after
    /// the upload — is the later or better-informed decision and wins.
    /// </summary>
    public async Task<DeclaredDestinationLinkOutcome> LinkDeclaredDestinationAsync(
        DeclaredDestinationLinkRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Decider);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        if (request.ReceiptId == Guid.Empty || request.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A receipt and a declared Case are required.", nameof(request));
        }
        var operationKey = request.OperationKey.Trim();
        var requestHash = Hash(JsonSerializer.Serialize(new
        {
            request.ReceiptId,
            request.CaseId,
            StaffSubjectId = request.Decider.SubjectId.Trim()
        }));

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireCaseQueryLockAsync(
            context, transaction, request.CaseId, request.ReceiptId, cancellationToken);
        await EfIntakeReceiptStore.LockAsync(context, request.ReceiptId, cancellationToken);

        var replay = await context.IntakeMutationHistory
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationKey == operationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.IntakeReceiptId != request.ReceiptId
                || !FixedTimeHashEquals(replay.RequestFingerprint, requestHash))
            {
                throw new IntakeOperationConflictException();
            }

            return DeclaredDestinationLinkOutcome.AlreadyLinked;
        }

        var receipt = await LoadReceiptAsync(context, request.ReceiptId, cancellationToken)
            ?? throw new KeyNotFoundException("The intake receipt does not exist.");
        if (receipt.ManualAssociation is { } existing)
        {
            return existing.IsActive && existing.CaseId == request.CaseId
                ? DeclaredDestinationLinkOutcome.AlreadyLinked
                : DeclaredDestinationLinkOutcome.Superseded;
        }
        if (await AcceptedCaseIdAsync(context, request.ReceiptId, cancellationToken) is not null)
        {
            return DeclaredDestinationLinkOutcome.Superseded;
        }

        // Any Case or Triage Case in any state may be declared; only one that
        // is gone, or archived, cannot take it.
        var authority = await CaseMutationGuard.LoadAsync(context, request.CaseId, cancellationToken);
        if (authority is null || authority.Workflow?.ArchivedAtUtc is not null)
        {
            return DeclaredDestinationLinkOutcome.CaseUnavailable;
        }

        var @case = authority.Case;
        var beforeVersion = receipt.Version;
        var beforeJson = Snapshot(receipt);
        var reason = request.Reason.Trim();
        var subjectId = request.Decider.SubjectId.Trim();
        var actorKind = request.Decider.Kind.ToString();
        receipt.ManualAssociation = new IntakeManualAssociationEntity
        {
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            CaseId = @case.Id,
            Case = @case,
            IsActive = true,
            Version = 0,
            LinkedAtUtc = occurredAtUtc,
            ActorKind = actorKind,
            ActorSubjectId = subjectId,
            ActorRolesJson = "[]",
            Reason = reason,
            LastOperationKey = operationKey,
            MatchPolicyKey = null,
            MatchPolicyVersion = null
        };
        receipt.Version++;
        context.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            CaseId = @case.Id,
            Case = @case,
            EventType = "intake_case_linked",
            ActorKind = actorKind,
            ActorSubjectId = subjectId,
            ActorRolesJson = "[]",
            Reason = reason,
            OperationKey = operationKey,
            RequestFingerprint = requestHash,
            OccurredAtUtc = occurredAtUtc,
            ExpectedIntakeVersion = beforeVersion,
            BeforeIntakeVersion = beforeVersion,
            AfterIntakeVersion = receipt.Version,
            ExpectedCaseVersion = null,
            BeforeCaseVersion = null,
            AfterCaseVersion = null,
            BeforeJson = beforeJson,
            AfterJson = Snapshot(receipt)
        });

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return DeclaredDestinationLinkOutcome.Linked;
    }

    public async Task<AutomaticMailCaseAssociationEvidence?> GetAsync(
        Guid intakeReceiptId,
        string? photographRegistration,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await LoadMailAssociationEvidenceAsync(
            context, intakeReceiptId, photographRegistration, cancellationToken);
    }

    public async Task<AutomaticCaseAssociationOutcome> AssociateFromMatchAsync(
        AutomaticCaseAssociationRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.MatchPolicyKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MatchPolicyVersion);
        if (request.ExpectedEvidenceFingerprint is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.ExpectedEvidenceFingerprint);
        }
        var operationKey = request.OperationKey.Trim();
        var requestHash = RequestHash("intake_case_linked_automatic", request);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Serializable: the matching evidence names the one Case among every
        // Case with the registration, and the thread's Cases; no one row
        // covers them, and the write abstains when they change.
        await using var transaction = await context.Database.BeginSerializableAsync(cancellationToken);
        await AcquireCaseQueryLockAsync(
            context, transaction, request.CaseId, request.IntakeReceiptId, cancellationToken);

        var replay = await context.IntakeMutationHistory
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationKey == operationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.IntakeReceiptId != request.IntakeReceiptId
                || !FixedTimeHashEquals(replay.RequestFingerprint, requestHash))
            {
                throw new IntakeOperationConflictException();
            }

            return AutomaticCaseAssociationOutcome.AlreadyAssociated;
        }

        var receipt = await LoadReceiptAsync(context, request.IntakeReceiptId, cancellationToken)
            ?? throw new KeyNotFoundException("The intake receipt does not exist.");
        if (receipt.ManualAssociation is not null)
        {
            // Any prior association row — active, or deliberately reversed by staff —
            // stops the automatic write: a staff unlink must never be silently re-linked
            // by a later evaluation. Relinking stays the staff LinkIntake path.
            return AutomaticCaseAssociationOutcome.AlreadyAssociated;
        }

        var acceptedCaseId = await AcceptedCaseIdAsync(
            context,
            request.IntakeReceiptId,
            cancellationToken);
        if (acceptedCaseId is not null)
        {
            return AutomaticCaseAssociationOutcome.AlreadyAssociated;
        }

        if (request.ExpectedEvidenceFingerprint is { } expectedFingerprint)
        {
            var currentEvidence = await LoadMailAssociationEvidenceAsync(
                context,
                request.IntakeReceiptId,
                request.PhotographRegistration,
                cancellationToken);
            if (currentEvidence is null
                || !FixedTimeHashEquals(currentEvidence.Fingerprint, expectedFingerprint))
            {
                throw new IntakeAssociationConflictException(
                    "The retained-mail matching evidence changed before association; the automatic association yields.");
            }
        }

        // A Triage Case has no workflow row: it answers through its Triage, as
        // on every Case-level path, so a reply the thread links to its Triage
        // is written rather than failing to find a workflow.
        var authority = await CaseMutationGuard.LoadAsync(context, request.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The matched case does not exist.");
        var caseWorkflow = authority.Workflow;
        // The accepted eliminator predicates make every lifecycle state
        // eligible, but that operator decision does not cover an archived
        // case — that still yields. A Triage Case has no archive.
        //
        // A live staff edit lease deliberately does not stop this write. What
        // follows normally touches only the receipt: the association and
        // history rows below, and receipt.Version. A classified received
        // post-report query is the exception: its association changes a
        // Completed case to Query in this same transaction. The ordinary
        // append-only receipt records sit outside editable Case state, so
        // waiting on an editor's lease would silently cost ordinary automatic
        // associations for the length of an editing session.
        authority.RequireMutable(anyLifecycleState: true);

        var @case = authority.Case;
        var beforeVersion = receipt.Version;
        var beforeJson = Snapshot(receipt);
        var reason = request.Reason.Trim();
        // The any-prior-row guard above means no association row exists here.
        receipt.ManualAssociation = new IntakeManualAssociationEntity
        {
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            CaseId = @case.Id,
            Case = @case,
            IsActive = true,
            Version = 0,
            LinkedAtUtc = occurredAtUtc,
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = request.Actor.Trim(),
            ActorRolesJson = "[]",
            Reason = reason,
            LastOperationKey = operationKey,
            MatchPolicyKey = request.MatchPolicyKey.Trim(),
            MatchPolicyVersion = request.MatchPolicyVersion
        };

        receipt.Version++;
        // A message whose classification opens a query, joining a Case whose
        // report is sent, opens one. Recorded as the Case's own event. A
        // Triage Case has no report to query.
        long? beforeCaseVersion = null;
        var queryRaised = false;
        if (caseWorkflow is not null)
        {
            var workflowVersion = caseWorkflow.Version;
            beforeCaseVersion = workflowVersion;
            var beforeStateJson = CaseQueryLedger.SnapshotState(caseWorkflow);
            queryRaised = await OpenQueryOnMailJoinedAsync(
                context, receipt, caseWorkflow, operationKey, occurredAtUtc, cancellationToken);
            if (queryRaised)
            {
                CaseMutationGuard.Advance(caseWorkflow);
                CaseQueryLedger.AddQueryHistory(
                    context, caseWorkflow, workflowVersion, CaseQueryLedger.QueryReceivedEvent,
                    ActorKind.SystemWorker, CaseQueryLedger.QueryCriteriaActor, "[]", false,
                    operationKey, requestHash, CaseQueryLedger.QueryCriteriaReason, occurredAtUtc, beforeStateJson);
            }
        }
        context.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            CaseId = @case.Id,
            Case = @case,
            EventType = "intake_case_linked_automatic",
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = request.Actor.Trim(),
            ActorRolesJson = "[]",
            Reason = reason,
            OperationKey = operationKey,
            RequestFingerprint = requestHash,
            OccurredAtUtc = occurredAtUtc,
            ExpectedIntakeVersion = beforeVersion,
            BeforeIntakeVersion = beforeVersion,
            AfterIntakeVersion = receipt.Version,
            ExpectedCaseVersion = queryRaised ? beforeCaseVersion : null,
            BeforeCaseVersion = queryRaised ? beforeCaseVersion : null,
            AfterCaseVersion = queryRaised ? caseWorkflow!.Version : null,
            BeforeJson = beforeJson,
            AfterJson = Snapshot(receipt)
        });

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AutomaticCaseAssociationOutcome.Associated;
    }

    public Task<IntakeReceipt> ResolveAsync(
        ResolveIntakeRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            request.ReceiptId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            request.Reason,
            "intake_resolved",
            RequestHash("intake_resolved", request),
            expectedCaseId: null,
            expectedCaseVersion: null,
            editLeaseToken: null,
            (context, receipt, _, _, _) =>
            {
                var correctedDraft = request.CorrectedDraft
                    ?? throw new ArgumentException(
                        "A corrected draft is required for a draft correction.",
                        nameof(request));
                ApplyResolvedDraft(receipt, correctedDraft);
                ApplyDraftToReviewFields(receipt, correctedDraft);
                // A missing registration leaves the material for a person to
                // resolve; a missing claimant name or claim number and ordinary
                // thin detail travel with an allocated Case as Not ready.
                var missing = InstructionDraftCompleteness
                    .MissingIdentityCriticalFieldNames(correctedDraft);
                var canBecomeCase = missing.Count == 0;
                receipt.Decision = EfIntakeReceiptStore.ToCode(
                    canBecomeCase ? IntakeDecision.CaseCreated : IntakeDecision.NeedsSorting);
                receipt.DecisionReason = canBecomeCase
                    ? "The intake correction produced a reviewable instruction draft."
                    : "The intake correction was retained but the instruction does not name the vehicle.";
                receipt.FailureCode = null;
                receipt.FailureReason = canBecomeCase
                    ? null
                    : $"{string.Join(", ", missing)} remains unresolved.";
                return Task.CompletedTask;
            },
            occurredAtUtc,
            cancellationToken);

    public Task<IntakeReceipt> ScheduleReevaluationAsync(
        ReevaluateIntakeRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            request.ReceiptId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            request.Reason,
            "intake_reevaluation_queued",
            RequestHash("intake_reevaluation_queued", request),
            expectedCaseId: null,
            expectedCaseVersion: null,
            editLeaseToken: null,
            async (context, receipt, _, _, token) =>
            {
                // A first holding hand-over can fail after receipt persistence
                // but before an evaluation is recorded. The immutable ingress
                // identity owns the work in both that state and ordinary replay.
                var workItem = await context.IntakeWorkItems
                    .Include(item => item.StagedReceipt)
                    .SingleOrDefaultAsync(item =>
                        item.StagedReceipt.SourceChannel == receipt.SourceChannel
                        && item.StagedReceipt.ExternalReceiptToken == receipt.ExternalReceiptToken,
                        token)
                    ?? throw new IntakeNeverEvaluatedException();
                if (workItem.StagedReceipt.SourceHash != receipt.SourceHash
                    || workItem.StagedReceipt.SourceLength != receipt.SourceLength
                    || workItem.ProcessedReceiptId is { } processedId && processedId != receipt.Id)
                {
                    throw new IntakeArtifactIntegrityException();
                }
                if (workItem.State == "processing"
                    && workItem.LeaseExpiresAtUtc is { } leaseExpiresAtUtc
                    && leaseExpiresAtUtc > occurredAtUtc)
                {
                    throw new IntakeAlreadyEvaluatingException();
                }

                workItem.State = "pending";
                workItem.ProcessedReceiptId = receipt.Id;
                workItem.DueAtUtc = occurredAtUtc;
                workItem.LeaseToken = null;
                workItem.LeaseExpiresAtUtc = null;
                workItem.FailureCode = null;
                // This receipt marker distinguishes a new evaluation from a
                // custody retry, including when the first holding failed before
                // any evaluation row existed. The prior decision remains on
                // the receipt until the Worker replaces it.
                receipt.FailureCode = "reevaluation_pending";
            },
            occurredAtUtc,
            cancellationToken);

    public Task<IntakeReceipt> ScheduleOcrRetryAsync(
        RetryIntakeOcrRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            request.ReceiptId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            request.Reason,
            "intake_ocr_retry_queued",
            RequestHash("intake_ocr_retry_queued", request),
            expectedCaseId: null,
            expectedCaseVersion: null,
            editLeaseToken: null,
            async (context, receipt, _, _, token) =>
            {
                var last = await EfIntakeOcrOperationStore.FindLastForReceiptAsync(context, receipt.Id, token)
                    ?? throw new IntakeOcrRetryRefusedException();
                if (!IntakeOcrRetryPolicy.CanRetry(
                        EfIntakeOcrOperationStore.EffectiveState(last.Operation.State, last.WorkItem.State)))
                {
                    throw new IntakeOcrRetryRefusedException();
                }

                // Web re-queues the work only; the Worker resumes the operation.
                EfIntakeOcrOperationStore.RequeueForStaffRetry(last.WorkItem, occurredAtUtc);
            },
            occurredAtUtc,
            cancellationToken);

    public async Task LinkAsync(
        LinkIntakeRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        _ = await ExecuteAsync(
            request.ReceiptId,
            request.ExpectedIntakeVersion,
            request.Actor,
            request.OperationKey,
            reason,
            "intake_case_linked",
            RequestHash("intake_case_linked", request),
            request.CaseId,
            request.ExpectedCaseVersion,
            request.EditLeaseToken,
            async (context, receipt, @case, _, token) =>
            {
                if (@case is null)
                {
                    throw new InvalidOperationException("A case is required for an intake association.");
                }

                if (receipt.ManualAssociation is { IsActive: true })
                {
                    throw new IntakeAssociationConflictException(
                        "The intake receipt already has an active manual case association.");
                }

                if (receipt.ManualAssociation is null)
                {
                    receipt.ManualAssociation = new IntakeManualAssociationEntity
                    {
                        IntakeReceiptId = receipt.Id,
                        IntakeReceipt = receipt,
                        CaseId = @case.Id,
                        Case = @case,
                        IsActive = true,
                        Version = 0,
                        LinkedAtUtc = occurredAtUtc,
                        ActorKind = request.Actor.Kind.ToString(),
                        ActorSubjectId = request.Actor.SubjectId,
                        ActorRolesJson = RolesJson(request.Actor),
                        Reason = reason,
                        LastOperationKey = request.OperationKey.Trim()
                    };
                }
                else
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
                    var association = receipt.ManualAssociation;
                    association.CaseId = @case.Id;
                    association.Case = @case;
                    association.IsActive = true;
                    association.Version++;
                    association.LinkedAtUtc = occurredAtUtc;
                    association.UnlinkedAtUtc = null;
                    association.ActorKind = request.Actor.Kind.ToString();
                    association.ActorSubjectId = request.Actor.SubjectId;
                    association.ActorRolesJson = RolesJson(request.Actor);
                    association.Reason = reason;
                    association.LastOperationKey = request.OperationKey.Trim();
                    // A staff relink is a staff decision: the automatic
                    // match-policy stamp from an earlier reversed automatic
                    // association must not carry onto it.
                    association.MatchPolicyKey = null;
                    association.MatchPolicyVersion = null;
                }
            },
            occurredAtUtc,
            cancellationToken);
    }

    public async Task ReverseLinkAsync(
        ReverseIntakeLinkRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        _ = await ExecuteAsync(
            request.ReceiptId,
            request.ExpectedIntakeVersion,
            request.Actor,
            request.OperationKey,
            request.Reason,
            "intake_case_link_reversed",
            RequestHash("intake_case_link_reversed", request),
            request.CaseId,
            request.ExpectedCaseVersion,
            request.EditLeaseToken,
            async (context, receipt, @case, acceptedCaseId, token) =>
            {
                var association = receipt.ManualAssociation;
                if (association is null
                    || !association.IsActive
                    || association.CaseId != request.CaseId)
                {
                    throw new IntakeAssociationConflictException(
                        "The requested active intake-to-case association does not exist.");
                }

                association.IsActive = false;
                association.Version++;
                association.UnlinkedAtUtc = occurredAtUtc;
                association.ActorKind = request.Actor.Kind.ToString();
                association.ActorSubjectId = request.Actor.SubjectId;
                association.ActorRolesJson = RolesJson(request.Actor);
                association.Reason = request.Reason.Trim();
                association.LastOperationKey = request.OperationKey.Trim();

                // Unlinking the email whose own acceptance created
                // this case takes the case's only source away, so the case is
                // cancelled with it. A receipt since relinked to some other
                // case is not that case's source, and unlinking it leaves that
                // case alone.
                if (acceptedCaseId == request.CaseId)
                {
                    await CancelOnSourceUnlinkAsync(context, @case, occurredAtUtc, token);
                }
            },
            occurredAtUtc,
            cancellationToken);
    }

    /// <summary>
    /// Cancel the case whose source email has just been unlinked. The accepted
    /// origin row is left untouched — both origins stay on the record and
    /// nothing is deleted. The case reaches its terminal state here rather than
    /// through <c>CloseCase</c>, which refuses this outcome: it belongs to the
    /// unlink action and to the unlink's own transaction, exactly as
    /// <c>Created in error</c> belongs to the replacement action.
    /// </summary>
    private static async Task CancelOnSourceUnlinkAsync(
        PegasusDbContext context,
        CaseEntity? @case,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        if (@case is null)
        {
            throw new InvalidOperationException("A case is required for an intake association.");
        }

        var workflow = await context.CaseWorkflows
            .Include(item => item.DueWork)
            .SingleAsync(item => item.CaseId == @case.Id, cancellationToken);
        workflow.State = nameof(CaseLifecycleState.SourceEmailUnlinked);
        workflow.StateEnteredAtUtc = occurredAtUtc;
        workflow.ClosureOutcome = nameof(CaseClosureOutcome.SourceEmailUnlinked);
        CaseChaseState.Stop(workflow);
    }

    /// <summary>
    /// The pipeline's one-shot automatic association: a system-worker actor,
    /// no staff edit lease, and the same association write, replay protection
    /// and history rows as the manual link. Automatic association keeps the
    /// Image-intake case eligibility; completing a staff group decision reaches
    /// every Case in any lifecycle state and every Triage Case, as the staff
    /// link it completes does (operator, 24 September 2026). It refuses to run
    /// while any staff edit lease is active on the case. It returns the Case
    /// version the link recorded (a replay, the version it recorded then).
    /// </summary>
    public async Task<long> AutoLinkAsync(
        AutomaticIntakeLinkRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ExecuteSystemWork);
        var operationKey = request.OperationKey.Trim();
        var reason = request.Reason.Trim();
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        const string eventType = "intake_case_auto_linked";
        var requestHash = RequestHash(eventType, request);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Serializable: the link is decided on the one eligible Case among
        // every Case with the registration, and on each group member's
        // association; no one row covers them.
        await using var transaction = await context.Database.BeginSerializableAsync(cancellationToken);
        var replay = await context.IntakeMutationHistory
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationKey == operationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.IntakeReceiptId != request.ReceiptId
                || !string.Equals(replay.EventType, eventType, StringComparison.Ordinal)
                || !FixedTimeHashEquals(replay.RequestFingerprint, requestHash))
            {
                throw new IntakeOperationConflictException();
            }

            return replay.AfterCaseVersion
                ?? throw new InvalidOperationException("The recorded automatic link has no Case version.");
        }

        var receipt = await LoadReceiptAsync(context, request.ReceiptId, cancellationToken)
            ?? throw new KeyNotFoundException("The intake receipt does not exist.");
        var acceptedCaseId = await AcceptedCaseIdAsync(context, request.ReceiptId, cancellationToken);
        if (acceptedCaseId is not null)
        {
            throw new IntakeAssociationConflictException(
                "An accepted intake receipt cannot be associated automatically.");
        }

        if (receipt.ManualAssociation is not null)
        {
            throw new IntakeAssociationConflictException(
                "The intake receipt already has a case-association history; later changes are staff decisions.");
        }

        var imageIntake = await EfImageIntakeStore.FindForReceiptAsync(
            context, request.ReceiptId, cancellationToken)
            ?? throw new IntakeAssociationConflictException("Automatic image association requires a registered Image intake.");
        ImageIntakeLifecycleRules.RequireTransitionable(
            EfImageIntakeStore.ParseState(imageIntake.LifecycleState));
        var (memberCount, declaredIncidentDate) = await EfImageIntakeStore.GroupFactsAsync(
            context, imageIntake.SubmissionGroupId, cancellationToken);
        var originAssociation = imageIntake.SubmissionGroupId is null ? null
            : await context.IntakeManualAssociations.AsNoTracking().SingleOrDefaultAsync(
                item => item.IntakeReceiptId == imageIntake.OriginReceiptId, cancellationToken);
        if (originAssociation is not null
            && (!originAssociation.IsActive || originAssociation.CaseId != request.CaseId))
        {
            throw new IntakeAssociationConflictException("The group origin has a different current association decision.");
        }
        var staffGroupOrigin = memberCount > 1
            && originAssociation is not null
            && originAssociation.ActorKind == nameof(ActorKind.Staff)
                ? originAssociation : null;
        if (request.ExpectedStaffOriginAssociationVersion != staffGroupOrigin?.Version)
        {
            throw new IntakeAssociationConflictException("The originating staff group decision changed before completion.");
        }
        var sourceChannel = EfImageIntakeStore.ParseChannel(imageIntake.SourceChannel);
        if (sourceChannel == IntakeSourceChannel.ManualUpload)
        {
            // A manual group staff have started keeps their per-member links.
            var images = await EfImageIntakeStore.ListImagesAsync(
                context, imageIntake.OriginReceiptId, imageIntake.SubmissionGroupId, cancellationToken);
            var memberIds = images.Select(image => image.ReceiptId).Prepend(imageIntake.OriginReceiptId).ToArray();
            if (await context.IntakeManualAssociations.AsNoTracking().AnyAsync(
                    item => memberIds.Contains(item.IntakeReceiptId) && item.ActorKind == nameof(ActorKind.Staff),
                    cancellationToken))
            {
                throw new IntakeAssociationConflictException(
                    "Staff have started this manual group's decision; it gains no automatic link.");
            }
        }
        if (staffGroupOrigin is null)
        {
            var candidates = await EfImageIntakeCaseCandidates.FindEligibleByRegistrationAsync(
                context, imageIntake.NormalizedVehicleRegistration, cancellationToken);
            var currentTarget = ImageIntakeCasePairing.SelectRegisteredTarget(candidates,
                imageIntake.NormalizedVehicleRegistration, imageIntake.PrincipalId, memberCount,
                sourceChannel, imageIntake.CreatedAtUtc, declaredIncidentDate);
            if (currentTarget?.CaseId != request.CaseId)
            {
                throw new IntakeAssociationConflictException(
                    "The current Image intake identity does not identify one eligible Case unambiguously.");
            }
        }

        // A Case answers through its workflow; a Triage Case through its
        // Triage. Only automatic association needs an eligible target: a
        // pre-report Case, or an open Triage Case not yet linked.
        var caseAuthority = await CaseMutationGuard.LoadAsync(context, request.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The case does not exist.");
        var automatic = staffGroupOrigin is null;
        caseAuthority.RequireMutable(anyLifecycleState: !automatic);

        if (caseAuthority.Version != request.ExpectedCaseVersion)
        {
            throw new CaseVersionConflictException(
                request.CaseId,
                request.ExpectedCaseVersion,
                caseAuthority.Version);
        }

        if (caseAuthority.SystemWorkYields(occurredAtUtc))
        {
            throw new IntakeAssociationConflictException(
                "The case is being edited by a staff member; the automatic association yields.");
        }

        if (automatic && !caseAuthority.IsEligibleForAutomaticAssociation())
        {
            throw new ImageIntakeCaseNotEligibleException(request.CaseId);
        }

        var @case = caseAuthority.Case;
        var beforeCaseVersion = caseAuthority.Version;
        var beforeVersion = receipt.Version;
        var beforeJson = Snapshot(receipt);
        receipt.ManualAssociation = new IntakeManualAssociationEntity
        {
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            CaseId = @case.Id,
            Case = @case,
            IsActive = true,
            Version = 0,
            LinkedAtUtc = occurredAtUtc,
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = RolesJson(request.Actor),
            Reason = reason,
            LastOperationKey = operationKey
        };
        receipt.Version++;
        caseAuthority.CompleteSystemMutation();
        var afterJson = Snapshot(receipt);
        if (staffGroupOrigin is not null)
        {
            var evidence = JsonNode.Parse(afterJson)!.AsObject();
            evidence["StaffGroupDecision"] = JsonSerializer.SerializeToNode(new
            {
                imageIntake.SubmissionGroupId,
                OriginReceiptId = staffGroupOrigin.IntakeReceiptId,
                staffGroupOrigin.CaseId,
                staffGroupOrigin.Version,
                staffGroupOrigin.ActorKind,
                staffGroupOrigin.ActorSubjectId,
                staffGroupOrigin.ActorRolesJson,
                staffGroupOrigin.Reason,
                staffGroupOrigin.LastOperationKey
            });
            afterJson = evidence.ToJsonString();
        }
        if (caseAuthority.Workflow is { } caseWorkflow)
        {
            context.CaseWorkflowEvents.Add(new()
            {
                Id = Guid.NewGuid(),
                CaseId = caseWorkflow.CaseId,
                Workflow = caseWorkflow,
                EventType = eventType,
                OperationKey = operationKey,
                RequestHash = requestHash,
                ActorKind = request.Actor.Kind.ToString(),
                ViaConnector = request.Actor.ViaConnector,
                ActorSubjectId = request.Actor.SubjectId,
                ActorRolesJson = RolesJson(request.Actor),
                Reason = reason,
                OccurredAtUtc = occurredAtUtc,
                BeforeVersion = beforeCaseVersion,
                AfterVersion = caseWorkflow.Version,
                ResultJson = afterJson
            });
        }
        context.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            CaseId = @case.Id,
            Case = @case,
            EventType = eventType,
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = RolesJson(request.Actor),
            Reason = reason,
            OperationKey = operationKey,
            RequestFingerprint = requestHash,
            OccurredAtUtc = occurredAtUtc,
            ExpectedIntakeVersion = beforeVersion,
            BeforeIntakeVersion = beforeVersion,
            AfterIntakeVersion = receipt.Version,
            ExpectedCaseVersion = request.ExpectedCaseVersion,
            BeforeCaseVersion = beforeCaseVersion,
            AfterCaseVersion = caseAuthority.Version,
            BeforeJson = beforeJson,
            AfterJson = afterJson
        });

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new IntakeVersionConflictException();
        }

        return caseAuthority.Version;
    }

    private async Task<IntakeReceipt> ExecuteAsync(
        Guid receiptId,
        long expectedVersion,
        ActionActor actor,
        string operationKey,
        string? reason,
        string eventType,
        string requestHash,
        Guid? expectedCaseId,
        long? expectedCaseVersion,
        string? editLeaseToken,
        Func<PegasusDbContext, IntakeReceiptEntity, CaseEntity?, Guid?, CancellationToken, Task> mutate,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        operationKey = operationKey.Trim();
        reason = reason?.Trim();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        if (expectedCaseId is { } lockedCaseId)
        {
            await AcquireCaseQueryLockAsync(
                context, transaction, lockedCaseId, receiptId, cancellationToken);
        }

        var replay = await context.IntakeMutationHistory
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationKey == operationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.IntakeReceiptId != receiptId
                || !string.Equals(replay.EventType, eventType, StringComparison.Ordinal)
                || !FixedTimeHashEquals(replay.RequestFingerprint, requestHash))
            {
                throw new IntakeOperationConflictException();
            }

            var replayed = await LoadReceiptAsync(context, receiptId, cancellationToken)
                ?? throw new InvalidDataException("The replayed intake receipt no longer exists.");
            var replayedAcceptedCaseId = await AcceptedCaseIdAsync(context, receiptId, cancellationToken);
            return EfIntakeReceiptStore.Map(replayed, false, replayedAcceptedCaseId);
        }

        var receipt = await LoadReceiptAsync(context, receiptId, cancellationToken)
            ?? throw new KeyNotFoundException("The intake receipt does not exist.");
        if (receipt.Version != expectedVersion)
        {
            throw new IntakeVersionConflictException();
        }

        var acceptedCaseId = await AcceptedCaseIdAsync(context, receiptId, cancellationToken);
        var isAssociationMutation = eventType is
            "intake_case_linked" or "intake_case_link_reversed";
        if (acceptedCaseId is not null && !isAssociationMutation)
        {
            throw new IntakeReceiptBecameCaseException();
        }
        if (await context.UnidentifiedItems.AsNoTracking().AnyAsync(item =>
                item.OriginKind == nameof(UnidentifiedOriginKind.Receipt)
                && item.OriginId == receiptId
                && item.State == nameof(UnidentifiedState.Resolved)
                && item.ResolutionTargetKind == nameof(UnidentifiedResolutionTargetKind.Closed),
                cancellationToken))
        {
            throw new IntakeUnidentifiedClosedException();
        }
        if (eventType == "intake_case_linked"
            && acceptedCaseId is not null
            && receipt.ManualAssociation is null)
        {
            throw new IntakeAssociationConflictException(
                "The accepted intake origin association must be reversed before relinking.");
        }

        CaseEntity? @case = null;
        CaseMutationGuard? caseAuthority = null;
        long? beforeCaseVersion = null;
        if (expectedCaseId is { } caseId)
        {
            // A staff link, and its reversal, reaches every Case in any
            // lifecycle state and every Triage Case (operator, 24 September
            // 2026); a Triage Case answers through its Triage version and edit
            // scope.
            caseAuthority = await CaseMutationGuard.LoadAsync(context, caseId, cancellationToken)
                ?? throw new KeyNotFoundException("The case does not exist.");
            await caseAuthority.RequireStaffAuthorityAsync(
                context,
                actor,
                expectedCaseVersion
                    ?? throw new InvalidOperationException("An expected case version is required."),
                editLeaseToken
                    ?? throw new InvalidOperationException("A case edit lease token is required."),
                occurredAtUtc,
                anyLifecycleState: true,
                cancellationToken);
            if (eventType == "intake_case_linked")
            {
                var sourceReceipt = EfIntakeReceiptStore.Map(receipt, false, acceptedCaseId);
                if (!IntakeAssociationDestinationPolicy.CanOffer(sourceReceipt)
                    || (caseAuthority.Workflow is { } linkWorkflow
                        && !IntakeAssociationDestinationPolicy.IsViable(linkWorkflow.ArchivedAtUtc is not null)))
                {
                    throw new IntakeAssociationConflictException(
                        "The selected case is not currently available for this retained source.");
                }
            }
            @case = caseAuthority.Case;
            beforeCaseVersion = caseAuthority.Version;
        }
        var caseWorkflow = caseAuthority?.Workflow;


        var beforeVersion = receipt.Version;
        var beforeJson = Snapshot(receipt);
        await mutate(context, receipt, @case, acceptedCaseId, cancellationToken);
        receipt.Version++;
        var queryRaised = false;
        var queryWithdrawn = false;
        var beforeStateJson = caseWorkflow is null ? null : CaseQueryLedger.SnapshotState(caseWorkflow);
        if (caseWorkflow is not null)
        {
            if (eventType == "intake_case_linked")
            {
                queryRaised = await OpenQueryOnMailJoinedAsync(
                    context, receipt, caseWorkflow, operationKey, occurredAtUtc, cancellationToken);
            }
            else if (eventType == "intake_case_link_reversed")
            {
                queryWithdrawn = await CaseQueryLedger.WithdrawForMailAsync(
                    context, receipt, caseWorkflow, actor.Kind, actor.SubjectId, occurredAtUtc, cancellationToken);
            }
        }
        caseAuthority?.CompleteStaffMutation(context);
        if (caseWorkflow is not null && beforeCaseVersion is not null)
        {
            if (queryRaised || queryWithdrawn)
            {
                // The link that raises the query, or the unlink that withdraws
                // it, records that; the intake history row still records the
                // link or unlink itself.
                CaseQueryLedger.AddQueryHistory(
                    context, caseWorkflow, beforeCaseVersion.Value,
                    queryRaised ? CaseQueryLedger.QueryReceivedEvent : CaseQueryLedger.QueryWithdrawnEvent,
                    queryRaised ? ActorKind.SystemWorker : actor.Kind,
                    queryRaised ? CaseQueryLedger.QueryCriteriaActor : actor.SubjectId,
                    queryRaised ? "[]" : RolesJson(actor),
                    !queryRaised && actor.ViaConnector,
                    operationKey, requestHash,
                    queryRaised ? CaseQueryLedger.QueryCriteriaReason : reason,
                    occurredAtUtc, beforeStateJson!);
            }
            else
            {
                context.CaseWorkflowEvents.Add(new()
                {
                    Id = Guid.NewGuid(),
                    CaseId = caseWorkflow.CaseId,
                    Workflow = caseWorkflow,
                    EventType = eventType,
                    OperationKey = operationKey,
                    RequestHash = requestHash,
                    ActorKind = actor.Kind.ToString(),
                    ViaConnector = actor.ViaConnector,
                    ActorSubjectId = actor.SubjectId,
                    ActorRolesJson = RolesJson(actor),
                    Reason = reason,
                    OccurredAtUtc = occurredAtUtc,
                    BeforeVersion = beforeCaseVersion.Value,
                    AfterVersion = caseWorkflow.Version,
                    ResultJson = Snapshot(receipt)
                });
            }
        }
        context.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            CaseId = @case?.Id,
            Case = @case,
            EventType = eventType,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = RolesJson(actor),
            Reason = reason,
            OperationKey = operationKey,
            RequestFingerprint = requestHash,
            OccurredAtUtc = occurredAtUtc,
            ExpectedIntakeVersion = expectedVersion,
            BeforeIntakeVersion = beforeVersion,
            AfterIntakeVersion = receipt.Version,
            ExpectedCaseVersion = expectedCaseVersion,
            BeforeCaseVersion = beforeCaseVersion,
            AfterCaseVersion = caseAuthority?.Version,
            BeforeJson = beforeJson,
            AfterJson = Snapshot(receipt)
        });

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new IntakeVersionConflictException();
        }

        return EfIntakeReceiptStore.Map(receipt, false, acceptedCaseId);
    }

    /// <summary>
    /// A mailbox message has just been linked. When the classification decision
    /// opens a query, the Case's report is sent, and the message does not
    /// already hold a query, open one. The caller records the Case event.
    /// </summary>
    private static async Task<bool> OpenQueryOnMailJoinedAsync(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        CaseWorkflowEntity workflow,
        string operationKey,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        if (receipt.SourceChannel != "mailbox")
        {
            return false;
        }

        var opensQuery = receipt.MailClassificationDecision?.OpensQuery == true;
        var reportIsSent = EfCaseWorkflowStore.ReportIsSent(workflow);
        var withdrawn = nameof(CaseQueryClosure.Withdrawn);
        var messageHasQuery = await context.CaseQueries.AnyAsync(
            item => item.CaseId == workflow.CaseId
                && item.IntakeReceiptId == receipt.Id
                && item.ClosedAs != withdrawn,
            cancellationToken);
        if (!CaseQueryRules.OpensOnMailJoined(reportIsSent, opensQuery, messageHasQuery))
        {
            return false;
        }

        var messageId = await context.RetainedMailboxMessages
            .Where(item => item.ExternalReceiptToken == receipt.ExternalReceiptToken)
            .Select(item => (Guid?)item.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (messageId is not { } retainedMessageId)
        {
            return false;
        }

        await CaseQueryLedger.OpenForMessageAsync(
            context,
            workflow,
            retainedMessageId,
            ActionActor.SystemWorker(CaseQueryLedger.QueryCriteriaActor),
            operationKey,
            occurredAtUtc,
            cancellationToken);
        return true;
    }

    private static Task<IntakeReceiptEntity?> LoadReceiptAsync(
        PegasusDbContext context,
        Guid receiptId,
        CancellationToken cancellationToken) =>
        context.IntakeReceipts
            .Include(item => item.Assets)
            .Include(item => item.InstructionDraft)
            .Include(item => item.MailRouteDecision)
            .Include(item => item.MailClassificationDecision)
            .Include(item => item.CaseMatchDecision)
            .Include(item => item.ManualAssociation)
            .AsSplitQuery()
            .SingleOrDefaultAsync(item => item.Id == receiptId, cancellationToken);

    internal static async Task AcquireCaseQueryLockAsync(
        PegasusDbContext context,
        IDbContextTransaction transaction,
        Guid caseId,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        var connection = context.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandTimeout = context.Database.GetCommandTimeout() ?? command.CommandTimeout;
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sp_getapplock
                @Resource = @resource,
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = @lockTimeout;
            SELECT @result;
            """;
        AddParameter(command, "@resource", $"case-query:{caseId:N}:{receiptId:N}");
        AddParameter(command, "@lockTimeout", checked(command.CommandTimeout * 1000));
        var result = Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);
        if (result < 0)
        {
            throw new InvalidOperationException("The query association could not be serialized.");
        }
    }

    private static void AddParameter(
        System.Data.Common.DbCommand command,
        string name,
        object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static Task<Guid?> AcceptedCaseIdAsync(
        PegasusDbContext context,
        Guid receiptId,
        CancellationToken cancellationToken) =>
        context.CaseIntakeLinks
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId)
            .Select(item => (Guid?)item.CaseId)
            .SingleOrDefaultAsync(cancellationToken);

    private static void ApplyResolvedDraft(
        IntakeReceiptEntity receipt,
        InstructionDraft draft)
    {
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
        entity.InspectionDate = draft.InspectionDate;
        entity.InspectionAddress = draft.InspectionAddress;
        receipt.InstructionDraft = entity;
    }
    /// <summary>
    /// Puts the corrected values back onto the review fields, and records the
    /// staff member as the source of anything they keyed themselves.
    /// </summary>
    /// <remarks>
    /// This used only to overwrite <c>SuggestedValue</c> on fields extraction
    /// had already produced, which left two holes. A value a person typed where
    /// extraction found nothing had no review field at all, so acceptance threw
    /// "has no unambiguous source provenance" and a wholly hand-keyed item could
    /// not become a case. And a value a person typed <em>over</em> an extracted
    /// one kept the extracted candidate as its only provenance, so the case
    /// recorded a staff correction as though the document had said it.
    ///
    /// Both are answered the same way: the keyed value becomes a candidate in
    /// its own right, sourced to the staff correction. Nothing is invented —
    /// the candidate says exactly where the value came from.
    ///
    /// A staff candidate is deliberately not content evidence, so
    /// <see cref="Pegasus.Core.Address.Ext18InspectionAddressPolicy"/> ignores
    /// it: a typed address can never come back as an extracted suggestion, and
    /// an address fingerprint rendered on a screen does not move underneath the
    /// person looking at it.
    /// </remarks>
    private static void ApplyDraftToReviewFields(
        IntakeReceiptEntity receipt,
        InstructionDraft draft)
    {
        var drafted = InstructionDraftFields.All
            .Where(field => field.StaffKeyed)
            .Select(field => (Name: field.Label, Value: field.Value(draft)));
        var fields = EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson).ToList();
        foreach (var (name, value) in drafted)
        {
            var index = fields.FindIndex(
                field => string.Equals(field.Name, name, StringComparison.Ordinal));
            if (index < 0)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    fields.Add(new(name, value, [StaffCandidate(value)], false, false));
                }

                continue;
            }

            var field = fields[index];
            if (string.IsNullOrWhiteSpace(value))
            {
                fields[index] = field with { SuggestedValue = value };
                continue;
            }

            var candidates = field.Candidates.Any(candidate =>
                    string.Equals(candidate.Value, value, StringComparison.OrdinalIgnoreCase))
                ? field.Candidates
                : [.. field.Candidates, StaffCandidate(value)];
            // The conflict is gone because a person settled it by stating the
            // value; the losing candidates stay on the record.
            fields[index] = field with
            {
                SuggestedValue = value,
                Candidates = candidates,
                HasConflict = false
            };
        }

        receipt.FieldsJson = EfIntakeReceiptStore.SerializeFields([.. fields]);
    }

    private static InstructionFieldCandidate StaffCandidate(string value) =>
        new(value, IntakeEvidenceSource.StaffCorrection, "keyed by staff");

    private static string Snapshot(IntakeReceiptEntity receipt) => JsonSerializer.Serialize(new
    {
        receipt.Id,
        receipt.Decision,
        receipt.DecisionReason,
        receipt.Version,
        Fields = EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson),
        InstructionDraft = receipt.InstructionDraft is null
            ? null
            : new
            {
                receipt.InstructionDraft.SuggestedPrincipalCode,
                receipt.InstructionDraft.ClaimantName,
                receipt.InstructionDraft.ClaimNumber,
                receipt.InstructionDraft.VehicleRegistration,
                receipt.InstructionDraft.VehicleMake,
                receipt.InstructionDraft.VehicleModel,
                receipt.InstructionDraft.VehicleMileage,
                receipt.InstructionDraft.AccidentCircumstances,
                receipt.InstructionDraft.DateOfIncident,
                receipt.InstructionDraft.InspectionAddress,
                receipt.InstructionDraft.InspectionDate
            },
        Association = receipt.ManualAssociation is null
            ? null
            : new
            {
                receipt.ManualAssociation.CaseId,
                receipt.ManualAssociation.IsActive,
                receipt.ManualAssociation.Version,
                receipt.ManualAssociation.LinkedAtUtc,
                receipt.ManualAssociation.UnlinkedAtUtc,
                receipt.ManualAssociation.MatchPolicyKey,
                receipt.ManualAssociation.MatchPolicyVersion
            },
        MailRouteDecision = receipt.MailRouteDecision is null
            ? null
            : new
            {
                receipt.MailRouteDecision.Disposition,
                receipt.MailRouteDecision.PrincipalCode,
                receipt.MailRouteDecision.PolicyKey,
                receipt.MailRouteDecision.PolicyVersion,
                receipt.MailRouteDecision.Reason
            },
        MailClassificationDecision = receipt.MailClassificationDecision is null
            ? null
            : new
            {
                receipt.MailClassificationDecision.Outcome,
                receipt.MailClassificationDecision.Category,
                receipt.MailClassificationDecision.IsReplyContext,
                receipt.MailClassificationDecision.PolicyKey,
                receipt.MailClassificationDecision.PolicyVersion,
                receipt.MailClassificationDecision.Reason
            },
        CaseMatchDecision = receipt.CaseMatchDecision is null
            ? null
            : new
            {
                receipt.CaseMatchDecision.Outcome,
                receipt.CaseMatchDecision.MatchedCaseId,
                receipt.CaseMatchDecision.RedirectedFromCaseId,
                receipt.CaseMatchDecision.PolicyKey,
                receipt.CaseMatchDecision.PolicyVersion,
                receipt.CaseMatchDecision.Reason
            }
    });

    private static string RolesJson(ActionActor actor) =>
        JsonSerializer.Serialize(actor.Roles.OrderBy(role => role));

    // The reason is left out: it is derived from the matching evidence, not an
    // operator input, so a redelivery whose fresh evidence names one more
    // agreeing signal must still replay as AlreadyAssociated.
    private static string RequestHash(string eventType, AutomaticCaseAssociationRequest request)
        => Hash(JsonSerializer.Serialize(new
        {
            EventType = eventType,
            request.IntakeReceiptId,
            request.CaseId,
            request.MatchPolicyKey,
            request.MatchPolicyVersion,
            request.Actor,
            request.OperationKey
        }));

    private static async Task<AutomaticMailCaseAssociationEvidence?> LoadMailAssociationEvidenceAsync(
        PegasusDbContext context,
        Guid intakeReceiptId,
        string? photographRegistration,
        CancellationToken cancellationToken)
    {
        var receipt = await context.IntakeReceipts
            .AsNoTracking()
            .Where(item => item.Id == intakeReceiptId && item.SourceChannel == "mailbox")
            .Select(item => new
            {
                item.Id,
                item.Version,
                item.ExternalReceiptToken,
                VehicleRegistration = item.InstructionDraft == null
                    ? null
                    : item.InstructionDraft.VehicleRegistration,
                IncidentDate = item.InstructionDraft == null
                    ? (DateOnly?)null
                    : item.InstructionDraft.DateOfIncident
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (receipt is null)
        {
            return null;
        }

        var message = await context.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.ExternalReceiptToken == receipt.ExternalReceiptToken)
            .Select(item => new
            {
                item.MailboxId,
                item.ConversationIdentity,
                item.InReplyToIdentitiesJson,
                item.Subject,
                item.BodyPlainText
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (message is null)
        {
            return null;
        }

        Guid[] threadCaseIds = [];
        if (!string.IsNullOrWhiteSpace(message.ConversationIdentity))
        {
            // A message is never thread evidence for itself: the association an
            // earlier attempt wrote must not join the intersection on a
            // redelivery and make the evidence look different from the write.
            threadCaseIds = await CurrentIntakeAssociations.HeldCaseIdsAsync(
                context,
                CurrentIntakeAssociations
                    .ThreadReceipts(context, message.MailboxId, message.ConversationIdentity)
                    .Where(item => item.Id != receipt.Id),
                cancellationToken);
        }

        var replyIdentities = DeserializeReplyIdentities(message.InReplyToIdentitiesJson);
        var replyCaseIds = await ReplyCaseIdsAsync(context, replyIdentities, cancellationToken);

        var claimTokens = MailClaimReferenceTokens.Extract(message.Subject, message.BodyPlainText);
        var (claimReferenceCaseIds, matchedClaimTokens) = await ClaimReferenceCaseIdsAsync(
            context,
            claimTokens,
            cancellationToken);

        // The registration the message names: the instruction's, else the one
        // its subject names alone (a token that is a Case's claim reference is
        // not one, however it is shaped), else the one its photographs read,
        // inside its PDF or attached beside it.
        var normalizedRegistration = Pegasus.Core.Cases.CaseRegistration.Normalize(receipt.VehicleRegistration);
        if (normalizedRegistration is null)
        {
            normalizedRegistration = MessageRegistrationExtractor
                .Extract(message.Subject, matchedClaimTokens) is [var onlySubjectRegistration]
                    ? onlySubjectRegistration
                    : Pegasus.Core.Cases.CaseRegistration.Normalize(photographRegistration);
        }
        var registrationCandidates = await RegistrationCandidatesAsync(
            context,
            normalizedRegistration,
            cancellationToken);

        // Every signal's candidate set is cut to the Cases that can take an
        // association, once, because the Core policy cannot see the difference:
        // an archived Case must never reach it (D16). A Triage Case can take
        // one: a reply links to the Triage as a reply links to a Case.
        // The cut is the store's loader,
        // CaseMutationGuard: a Case with its workflow, or a Triage Case
        // with its Triage. The registration read already filters its own rows.
        var candidates = threadCaseIds
            .Concat(replyCaseIds)
            .Concat(claimReferenceCaseIds)
            .Distinct()
            .ToArray();
        if (candidates.Length > 0)
        {
            var eligible = await context.Cases
                .AsNoTracking()
                .Where(item => candidates.Contains(item.Id)
                    && (context.CaseWorkflows.Any(workflow => workflow.CaseId == item.Id
                            && workflow.ArchivedAtUtc == null)
                        || context.Triage.Any(triage => triage.CaseId == item.Id)))
                .Select(item => item.Id)
                .ToArrayAsync(cancellationToken);
            var eligibleIds = eligible.ToHashSet();
            threadCaseIds = threadCaseIds.Where(eligibleIds.Contains).ToArray();
            replyCaseIds = replyCaseIds.Where(eligibleIds.Contains).ToArray();
            claimReferenceCaseIds = claimReferenceCaseIds.Where(eligibleIds.Contains).ToArray();
        }

        return new(
            receipt.Id,
            receipt.Version,
            (message.MailboxId ?? UploadedCorrespondence.MailboxId).ToString("D"),
            message.ConversationIdentity,
            normalizedRegistration,
            receipt.IncidentDate,
            threadCaseIds,
            replyCaseIds,
            claimReferenceCaseIds,
            registrationCandidates);
    }

    /// <summary>
    /// The Cases whose current registration is the message's, each with the
    /// incident date the case-match index derived for it. A Case with no index
    /// row still contributes its registration and a null date: it links when it
    /// is the only candidate, and is dropped by a narrowing that has a date to
    /// compare.
    /// </summary>
    internal static async Task<MailAssociationRegistrationCandidate[]> RegistrationCandidatesAsync(
        PegasusDbContext context,
        string? normalizedRegistration,
        CancellationToken cancellationToken)
    {
        if (normalizedRegistration is null)
        {
            return [];
        }

        var registrations = await context.CaseDataFields
            .AsNoTracking()
            .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration
                && context.CaseWorkflows.Any(workflow =>
                    workflow.CaseId == item.WorkId && workflow.ArchivedAtUtc == null))
            .Select(item => new { CaseId = item.WorkId, item.ValueKind, item.Value })
            .ToListAsync(cancellationToken);
        // A registration staff emptied links nothing: neither the instruction's
        // nor any other behind it is used.
        var clearedCaseIds = registrations
            .Where(item => CaseDataFieldValues.IsCleared(item.ValueKind, item.Value))
            .Select(item => item.CaseId)
            .ToHashSet();
        var caseIds = registrations
            .Where(item => !clearedCaseIds.Contains(item.CaseId))
            .Where(item => string.Equals(
                Pegasus.Core.Cases.CaseRegistration.Normalize(item.Value),
                normalizedRegistration,
                StringComparison.Ordinal))
            .Select(item => item.CaseId)
            .Distinct()
            .Order()
            .ToArray();
        if (caseIds.Length == 0)
        {
            return [];
        }

        var incidentDates = await context.CaseMatchIndex
            .AsNoTracking()
            .Where(item => caseIds.Contains(item.CaseId))
            .Select(item => new { item.CaseId, item.IncidentDate })
            .ToListAsync(cancellationToken);
        return caseIds
            .Select(caseId => new MailAssociationRegistrationCandidate(
                caseId,
                incidentDates.FirstOrDefault(row => row.CaseId == caseId)?.IncidentDate))
            .ToArray();
    }

    /// <summary>
    /// The Cases the message's In-Reply-To and References headers point at: a
    /// retained received message's own Case, a Pegasus Sent item's authoritative
    /// Case identities, a report-sent evidence row's Case, and the Case of an
    /// initial report's accepted send, which records no evidence row. Any approved
    /// mailbox contributes; the mailbox a message was read from does not bound
    /// the reply chain (D13).
    /// </summary>
    private static async Task<Guid[]> ReplyCaseIdsAsync(
        PegasusDbContext context,
        string[] replyIdentities,
        CancellationToken cancellationToken)
    {
        if (replyIdentities.Length == 0)
        {
            return [];
        }

        var lookup = ReplyIdentityLookup(replyIdentities);

        var caseIds = new List<Guid>();

        var inbox = EfRetainedMailboxMessageStore.ToCode(MailFolderScope.Inbox);
        var pointedAtTokens = await context.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.FolderScope == inbox
                && item.CanonicalInternetMessageIdentity != null
                && lookup.Contains(item.CanonicalInternetMessageIdentity))
            .Select(item => item.ExternalReceiptToken)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (pointedAtTokens.Count > 0)
        {
            caseIds.AddRange(await CurrentIntakeAssociations.HeldCaseIdsAsync(
                context,
                context.IntakeReceipts.Where(item => item.SourceChannel == "mailbox"
                    && pointedAtTokens.Contains(item.ExternalReceiptToken)),
                cancellationToken));
        }

        var sentCaseIdentities = await context.ApprovedSentPollOutcomes
            .AsNoTracking()
            .Where(item => item.InternetMessageIdentity != null
                && item.AuthoritativeCaseIdentitiesJson != null
                && lookup.Contains(item.InternetMessageIdentity))
            .Select(item => item.AuthoritativeCaseIdentitiesJson!)
            .ToListAsync(cancellationToken);
        foreach (var identities in sentCaseIdentities)
        {
            caseIds.AddRange(JsonSerializer.Deserialize<Guid[]>(identities)
                ?? throw new InvalidDataException(
                    "A retained Sent item has no authoritative Case identities."));
        }

        var reportSentCaseIds = await context.CaseReportSentEvidence
            .AsNoTracking()
            .Where(item => item.CaseId != null
                && lookup.Contains(item.InternetMessageIdentity))
            .Select(item => item.CaseId!.Value)
            .ToListAsync(cancellationToken);
        caseIds.AddRange(reportSentCaseIds);

        // The Message-ID Pegasus assigns names its send operation.
        var operationIds = replyIdentities
            .Select(StaffMailCorrelationHeaders.TryReadOperationId)
            .OfType<Guid>()
            .ToArray();
        if (operationIds.Length > 0)
        {
            caseIds.AddRange(await (
                from send in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
                from generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                where operationIds.Contains(send.Id)
                    && (generation.Id == send.ContextId || generation.Id == send.SecondContextId)
                    && generation.IsInitial
                    && send.Purpose == StaffMailPurpose.CaseReport
                    && (send.State == StaffMailState.Submitted || send.State == StaffMailState.Sent)
                select generation.CaseId)
                .ToListAsync(cancellationToken));
        }

        return caseIds.Distinct().Order().ToArray();
    }

    /// <summary>
    /// The Cases whose indexed durable claim token the message's subject or
    /// body names, across every Principal (D14), an archived Case left out so
    /// it can neither take the association nor stop a token being read as a
    /// registration. The index holds the durable
    /// tail a full reference normalises to, so both the token and its tail are
    /// offered.
    /// </summary>
    internal static async Task<(Guid[] CaseIds, string[] MatchedTokens)> ClaimReferenceCaseIdsAsync(
        PegasusDbContext context,
        IReadOnlyList<string> claimTokens,
        CancellationToken cancellationToken)
    {
        if (claimTokens.Count == 0)
        {
            return ([], []);
        }

        var tokens = claimTokens.ToArray();
        var matches = await context.CaseMatchIndex
            .AsNoTracking()
            .Where(item => item.DurableClaimToken != null
                && tokens.Contains(item.DurableClaimToken)
                && (context.CaseWorkflows.Any(workflow => workflow.CaseId == item.CaseId
                        && workflow.ArchivedAtUtc == null)
                    || context.Triage.Any(triage => triage.CaseId == item.CaseId)))
            .Select(item => new { item.CaseId, item.DurableClaimToken })
            .ToListAsync(cancellationToken);
        return (
            matches.Select(item => item.CaseId).Distinct().Order().ToArray(),
            matches.Select(item => item.DurableClaimToken!).Distinct().ToArray());
    }

    internal static string[] DeserializeReplyIdentities(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<string[]>(json)
                ?? throw new InvalidDataException(
                    "A retained message has no exact reply-chain identities.");

    /// <summary>
    /// The values a retained identity column is compared with for the given
    /// reply identities. A reply header carries the Message-ID without its
    /// angle brackets (MimeKit strips them), while a Graph item, a Sent poll
    /// outcome and report-sent evidence retain the transport value with them.
    /// Each identity is offered in both forms and compared by plain equality:
    /// the identity columns' case-insensitive collation is what every other
    /// identity comparison in this store already relies on.
    /// </summary>
    internal static string[] ReplyIdentityLookup(IEnumerable<string> replyIdentities) =>
        replyIdentities
            .SelectMany(identity => identity.Length > 1
                && identity[0] == '<'
                && identity[^1] == '>'
                    ? new[] { identity, identity[1..^1] }
                    : new[] { identity, $"<{identity}>" })
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static string RequestHash(string eventType, ResolveIntakeRequest request) =>
        Hash(JsonSerializer.Serialize(new
        {
            EventType = eventType,
            request.ReceiptId,
            request.ExpectedVersion,
            request.Kind,
            request.CorrectedDraft,
            Actor = ActorMaterial(request.Actor),
            request.OperationKey,
            request.Reason
        }));

    private static string RequestHash(string eventType, ReevaluateIntakeRequest request) =>
        Hash(JsonSerializer.Serialize(new
        {
            EventType = eventType,
            request.ReceiptId,
            request.ExpectedVersion,
            Actor = ActorMaterial(request.Actor),
            request.OperationKey,
            request.Reason
        }));

    private static string RequestHash(string eventType, RetryIntakeOcrRequest request) =>
        Hash(JsonSerializer.Serialize(new
        {
            EventType = eventType,
            request.ReceiptId,
            request.ExpectedVersion,
            Actor = ActorMaterial(request.Actor),
            request.OperationKey,
            request.Reason
        }));

    private static string RequestHash(string eventType, AutomaticIntakeLinkRequest request) =>
        Hash(JsonSerializer.Serialize(new
        {
            EventType = eventType,
            request.ReceiptId,
            request.CaseId,
            request.ExpectedCaseVersion,
            Actor = ActorMaterial(request.Actor),
            request.OperationKey,
            request.Reason
        }) + (request.ExpectedStaffOriginAssociationVersion is { } version
            ? $"|staff-origin:{version.ToString(CultureInfo.InvariantCulture)}" : string.Empty));

    private static string RequestHash(string eventType, LinkIntakeRequest request) =>
        Hash(JsonSerializer.Serialize(new
        {
            EventType = eventType,
            request.ReceiptId,
            request.CaseId,
            request.ExpectedIntakeVersion,
            request.ExpectedCaseVersion,
            request.EditLeaseToken,
            Actor = ActorMaterial(request.Actor),
            request.OperationKey,
            request.Reason
        }));

    private static string RequestHash(string eventType, ReverseIntakeLinkRequest request) =>
        Hash(JsonSerializer.Serialize(new
        {
            EventType = eventType,
            request.ReceiptId,
            request.CaseId,
            request.ExpectedIntakeVersion,
            request.ExpectedCaseVersion,
            request.EditLeaseToken,
            Actor = ActorMaterial(request.Actor),
            request.OperationKey,
            request.Reason
        }));

    private static object ActorMaterial(ActionActor actor) => new
    {
        Kind = actor.Kind.ToString(),
        actor.SubjectId,
        Roles = actor.Roles.OrderBy(role => role).Select(role => role.ToString()).ToArray()
    };

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool FixedTimeHashEquals(string left, string right) =>
        left.Length == 64
        && right.Length == 64
        && CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left),
            Convert.FromHexString(right));
}
