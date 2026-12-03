using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfLinkedCaseReplacementStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider,
    IEnumerable<Pegasus.Core.Intake.IPrincipalCaseMatchPolicy>? caseMatchPolicies = null)
    : ILinkedCaseReplacementStore
{
    public async Task<CaseAcceptanceOutcome> CreateAsync(
        CreateLinkedReplacementRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestHash = RequestHash(request);

        return await StoreConcurrencyRetry.ExecuteAsync(
            token => CreateOnceAsync(request, requestHash, token),
            cancellationToken,
            findCommitted: token => FindReplayAsync(request, requestHash, token));
    }

    public async Task<Pegasus.Core.Intake.IntakeSourceChannel?> GetOriginChannelAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var principalApiCode = EfIntakeReceiptStore.ToCode(Pegasus.Core.Intake.IntakeSourceChannel.PrincipalApi);
        var fromPrincipalApi = await (
            from @case in context.Cases.AsNoTracking()
            where @case.Id == caseId
            join receipt in context.Set<IntakeReceiptEntity>().AsNoTracking()
                on @case.OriginIntakeReceiptId equals receipt.Id
            select receipt.SourceChannel == principalApiCode)
            .SingleOrDefaultAsync(cancellationToken);
        return fromPrincipalApi ? Pegasus.Core.Intake.IntakeSourceChannel.PrincipalApi : null;
    }

    private async Task<CaseAcceptanceOutcome> CreateOnceAsync(
        CreateLinkedReplacementRequest request,
        string requestHash,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);

        var replayEvent = await context.CaseWorkflowEvents
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId
                    && item.OperationKey == request.OperationKey,
                cancellationToken);
        if (replayEvent is not null)
        {
            EnsureExactReplay(request, requestHash, replayEvent);
            return await LoadReplayOutcomeAsync(context, request.CaseId, cancellationToken);
        }

        var original = await context.CaseWorkflows
            .Include(item => item.Case)
            .ThenInclude(item => item.Principal)
            .Include(item => item.DueWork)
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        CaseMutationGuard.RequireMutable(original);
        CaseMutationGuard.RequireWriteVersion(original, request.Actor, request.ExpectedVersion);
        CaseMutationGuard.RequireLease(original, request.Actor, request.EditLeaseToken, timeProvider.GetUtcNow());
        if (IsTerminal(original.State))
        {
            throw new InvalidOperationException(
                "A closed case cannot allocate another corrected-principal replacement.");
        }
        if (original.ReplacementCaseId is not null)
        {
            throw new InvalidOperationException(
                "The wrong-principal case already has an immutable replacement link.");
        }

        var replacementPrincipal = await context.Principals
            .Include(item => item.Organization)
            .SingleOrDefaultAsync(
                item => item.Code == request.ReplacementPrincipalCode && item.IsActive,
                cancellationToken)
            ?? throw new InvalidOperationException(
                $"The active corrected principal '{request.ReplacementPrincipalCode}' does not exist.");
        if (replacementPrincipal.Id == original.Case.PrincipalId)
        {
            throw new InvalidOperationException(
                "A wrong-principal replacement must use a different corrected principal.");
        }
        // The replacement keeps the original's type, so its Case/PO takes the
        // same prefix; it never carries an Audit report reference of its own.
        var now = timeProvider.GetUtcNow();
        // Correct principal carries no registration to allocation, so the
        // standing Private customer record is refused here.
        var allocatedIdentity = await CaseIdentityAllocator.AllocateAsync(
            context,
            replacementPrincipal,
            CaseTypeCodes.Parse(original.Case.Type),
            registration: null,
            now,
            cancellationToken);
        var originalCaseData = await context.CaseDataSnapshots
            .Include(item => item.Fields)
            .SingleOrDefaultAsync(item => item.WorkId == original.CaseId, cancellationToken)
            ?? throw new InvalidDataException(
                "The original case has no immutable typed case-data snapshot.");

        var initialState = ParseInitialState(original.Case.InitialState);
        var replacementCaseId = Guid.NewGuid();
        var custodyWorkId = Guid.NewGuid();
        var replacementCase = new CaseEntity
        {
            Id = replacementCaseId,
            PrincipalId = replacementPrincipal.Id,
            Principal = replacementPrincipal,
            SequenceLineageId = replacementPrincipal.SequenceLineageId,
            Year = allocatedIdentity.Year,
            Sequence = allocatedIdentity.Sequence,
            Reference = allocatedIdentity.Reference,
            AuditReference = null,
            Type = original.Case.Type,
            // The replacement is a new Case of the corrected Principal, so a
            // standalone Audit takes that Principal's Audit workflow.
            AuditWorkflow = PrincipalAuditWorkflowPolicy.ToCode(PrincipalAuditWorkflowPolicy.ForNewCase(
                CaseTypeCodes.Parse(original.Case.Type),
                PrincipalAuditWorkflowPolicy.Parse(replacementPrincipal.AuditWorkflow))),
            InitialState = original.Case.InitialState,
            CustodyState = "pending",
            OriginIntakeReceiptId = original.Case.OriginIntakeReceiptId,
            CorrectedReceivedAtUtc = original.Case.CorrectedReceivedAtUtc,
            StandaloneAuditAssessment = original.Case.StandaloneAuditAssessment,
            StandaloneAuditEvidenceId = original.Case.StandaloneAuditEvidenceId,
            AcceptedInspectionDeadline = original.Case.AcceptedInspectionDeadline,
            InstructionComplete = original.Case.InstructionComplete,
            ImagesComplete = original.Case.ImagesComplete,
            CreatedAtUtc = now,
            Version = 0
        };
        context.Cases.Add(replacementCase);
        NewCaseAssessmentDefaults.Apply(context, replacementCaseId, replacementPrincipal, now);
        var replacementCaseData = CloneCaseDataSnapshot(originalCaseData, replacementCase);
        context.CaseDataSnapshots.Add(replacementCaseData);
        ConfirmReplacementPrincipal(replacementCaseData, request, now);
        // The replacement case must be matchable in its own right: the Created in error
        // original's index row stays (redirects resolve through it), and the replacement
        // gets its own row in this same transaction.
        CaseMatchIndexProjector.Apply(
            context,
            existing: null,
            CaseMatchIndexProjector.Project(
                replacementCase,
                replacementCaseData.Fields,
                caseMatchPolicies ?? [],
                now));


        var replacementWorkflow = new CaseWorkflowEntity
        {
            CaseId = replacementCaseId,
            Case = replacementCase,
            State = CaseInitialWorkflowState.From(initialState).ToString(),
            OriginalCaseId = original.CaseId,
            OriginalCase = original.Case,
            StateEnteredAtUtc = now,
            Version = 0
        };
        context.CaseWorkflows.Add(replacementWorkflow);
        if (initialState == CaseInitialState.NotReady)
        {
            context.CaseDueWork.Add(new CaseDueWorkEntity
            {
                CaseId = replacementCaseId,
                Workflow = replacementWorkflow,
                MissingMaterialReason = original.DueWork?.MissingMaterialReason
                    ?? "Corrected replacement awaits required material",
                DueBy = original.DueWork?.DueBy ?? original.Case.AcceptedInspectionDeadline,
                DueBySetByStaff = original.DueWork?.DueBySetByStaff ?? false,
                State = nameof(CaseDueWorkState.Scheduled),
                NextChaseAtUtc = CaseChaseSchedule.NextChaseAt(now, (await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken)).ChaseIntervalDays),
                Version = 0
            });
        }

        context.ExternalWorkItems.Add(new ExternalWorkItemEntity
        {
            Id = custodyWorkId,
            CaseId = replacementCaseId,
            Case = replacementCase,
            Kind = "create_case_custody",
            OperationKey = $"case-custody:{replacementCaseId:N}",
            State = "pending",
            AttemptCount = 0,
            DueAtUtc = now,
            CaseRootCreationToken = CustodyCreationOwner.Create()
        });

        await EfCaseTaskStore.CancelOpenOnCorrectionAsync(
            context,
            original,
            request.Actor,
            request.OperationKey,
            request.Reason,
            now,
            cancellationToken);
        var beforeVersion = original.Version;
        original.State = nameof(CaseLifecycleState.CreatedInError);
        original.StateEnteredAtUtc = now;
        original.ClosureOutcome = nameof(CaseClosureOutcome.CreatedInError);
        original.ReplacementCaseId = replacementCaseId;
        original.ReplacementCase = replacementCase;
        CaseChaseState.Stop(original.DueWork);
        original.Version++;
        CaseMutationGuard.EndWriteLease(original);

        AddWorkflowEvent(
            context,
            original,
            request.Actor,
            request.OperationKey,
            request.Reason,
            requestHash,
            "case_created_in_error_replaced",
            now,
            beforeVersion,
            original.Version);
        AddWorkflowEvent(
            context,
            replacementWorkflow,
            request.Actor,
            ReplacementOperationKey(request.OperationKey),
            request.Reason,
            requestHash,
            "case_created_as_replacement",
            now,
            0,
            0);
        context.CaseHistory.Add(new CaseHistoryEntity
        {
            Id = Guid.NewGuid(),
            CaseId = replacementCaseId,
            Case = replacementCase,
            EventType = "case_created_as_replacement",
            Actor = request.Actor.SubjectId,
            Reason = request.Reason,
            OccurredAtUtc = now,
            OperationKey = ReplacementOperationKey(request.OperationKey),
            BeforeVersion = null,
            AfterVersion = 0
        });

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return MapOutcome(replacementCase, custodyWorkId, isDuplicate: false);
    }

    private static CaseDataSnapshotEntity CloneCaseDataSnapshot(
        CaseDataSnapshotEntity original,
        CaseEntity replacementCase)
    {
        var replacement = new CaseDataSnapshotEntity
        {
            WorkId = replacementCase.Id,
            OriginIntakeReceiptId = original.OriginIntakeReceiptId,
            OriginSourceChannel = original.OriginSourceChannel,
            OriginExternalReceiptToken = original.OriginExternalReceiptToken,
            OriginSourceHash = original.OriginSourceHash,
            OriginReceivedAtUtc = original.OriginReceivedAtUtc,
            SourceReaderKey = original.SourceReaderKey,
            SourceReaderVersion = original.SourceReaderVersion,
            ExtractionPolicyKey = original.ExtractionPolicyKey,
            ExtractionPolicyVersion = original.ExtractionPolicyVersion,
            CompletenessPolicyKey = original.CompletenessPolicyKey,
            CompletenessPolicyVersion = original.CompletenessPolicyVersion,
            CompletenessPolicySatisfied = original.CompletenessPolicySatisfied,
            AcceptedAtUtc = original.AcceptedAtUtc,
            ClaimSourceOverrideContactName = original.ClaimSourceOverrideContactName,
            ClaimSourceOverrideContactTelephone = original.ClaimSourceOverrideContactTelephone,
            ClaimSourceOverrideContactEmailAddress = original.ClaimSourceOverrideContactEmailAddress
        };
        replacement.Fields.AddRange(original.Fields.Select(field => new CaseDataFieldEntity
        {
            WorkId = replacementCase.Id,
            Snapshot = replacement,
            FieldName = field.FieldName,
            ValueKind = field.ValueKind,
            ValueType = field.ValueType,
            Value = field.Value,
            SourceKind = field.SourceKind,
            SourceIdentity = field.SourceIdentity,
            SourceLabel = field.SourceLabel,
            PolicyKey = field.PolicyKey,
            PolicyVersion = field.PolicyVersion,
            ConfirmedByActor = field.ConfirmedByActor,
            ConfirmedAtUtc = field.ConfirmedAtUtc
        }));
        return replacement;
    }

    /// <summary>
    /// The replacement Case's reference and sequence are allocated under
    /// <see cref="CreateLinkedReplacementRequest.ReplacementPrincipalCode"/>,
    /// but <see cref="CloneCaseDataSnapshot"/> above copies every field
    /// verbatim, so without this the clone's principal_code — and the
    /// CaseMatchIndex row <see cref="CaseMatchIndexProjector.Project"/> derives
    /// from it — still named the old Principal, breaking image/mail matching
    /// and the case export's "Work Provider" after a Wrong-Principal correction.
    /// Mirrors the upsert approach in
    /// <see cref="CaseDataSnapshotFactory.AddStaffAllocatedPrincipal"/>: the
    /// staff actor who requested the correction is recorded as confirming the
    /// corrected Principal, using the same <c>staff_correction</c> provenance
    /// the acceptance path uses for a person's own corrected value. Any
    /// existing Fact (e.g. from a mail route on the original) is left in
    /// place as history — Confirmed only supersedes it for
    /// <see cref="CaseField{T}.Current"/>.
    /// </summary>
    private static void ConfirmReplacementPrincipal(
        CaseDataSnapshotEntity replacementCaseData,
        CreateLinkedReplacementRequest request,
        DateTimeOffset now)
    {
        var value = request.ReplacementPrincipalCode.Trim();
        var underlying = replacementCaseData.Fields.SingleOrDefault(
            item => item.FieldName == CaseDataFieldNames.PrincipalCode
                && item.ValueKind is CaseDataCodes.Fact or CaseDataCodes.Suggestion
                && string.Equals(item.Value, value, StringComparison.OrdinalIgnoreCase));
        replacementCaseData.Fields.RemoveAll(
            item => item.FieldName == CaseDataFieldNames.PrincipalCode
                && item.ValueKind == CaseDataCodes.Confirmed);
        replacementCaseData.Fields.Add(new()
        {
            WorkId = replacementCaseData.WorkId,
            Snapshot = replacementCaseData,
            FieldName = CaseDataFieldNames.PrincipalCode,
            ValueKind = CaseDataCodes.Confirmed,
            ValueType = CaseDataCodes.Text,
            Value = value,
            SourceKind = underlying?.SourceKind ?? CaseDataCodes.StaffCorrection,
            SourceIdentity = underlying?.SourceIdentity ?? request.CaseId.ToString("D"),
            SourceLabel = underlying?.SourceLabel ?? "staff-corrected wrong-principal replacement",
            PolicyKey = underlying?.PolicyKey ?? replacementCaseData.CompletenessPolicyKey,
            PolicyVersion = underlying?.PolicyVersion ?? replacementCaseData.CompletenessPolicyVersion,
            ConfirmedByActor = request.Actor.SubjectId,
            ConfirmedAtUtc = now
        });
    }

    private async Task<CaseAcceptanceOutcome?> FindReplayAsync(
        CreateLinkedReplacementRequest request,
        string requestHash,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var replayEvent = await context.CaseWorkflowEvents
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId
                    && item.OperationKey == request.OperationKey,
                cancellationToken);
        if (replayEvent is null)
        {
            return null;
        }

        EnsureExactReplay(request, requestHash, replayEvent);
        return await LoadReplayOutcomeAsync(context, request.CaseId, cancellationToken);
    }

    private static async Task<CaseAcceptanceOutcome> LoadReplayOutcomeAsync(
        PegasusDbContext context,
        Guid originalCaseId,
        CancellationToken cancellationToken)
    {
        var originalLink = await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => item.CaseId == originalCaseId)
            .Select(item => new
            {
                item.ReplacementCaseId,
                item.State,
                item.ClosureOutcome
            })
            .SingleAsync(cancellationToken);
        if (originalLink.ReplacementCaseId is not { } replacementId
            || originalLink.State != nameof(CaseLifecycleState.CreatedInError)
            || originalLink.ClosureOutcome != nameof(CaseClosureOutcome.CreatedInError))
        {
            throw new InvalidDataException(
                "The replacement operation history has no immutable replacement link.");
        }

        var reciprocalOriginalCaseId = await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => item.CaseId == replacementId)
            .Select(item => item.OriginalCaseId)
            .SingleAsync(cancellationToken);
        if (reciprocalOriginalCaseId != originalCaseId)
        {
            throw new InvalidDataException(
                "The replacement operation history has no reciprocal original-case link.");
        }
        var replacement = await context.Cases
            .AsNoTracking()
            .Include(item => item.Principal)
            .SingleAsync(item => item.Id == replacementId, cancellationToken);
        var custodyWorkId = await context.ExternalWorkItems
            .AsNoTracking()
            .Where(item => item.CaseId == replacementId && item.Kind == "create_case_custody")
            .Select(item => item.Id)
            .SingleAsync(cancellationToken);
        return MapOutcome(replacement, custodyWorkId, isDuplicate: true);
    }

    private static void EnsureExactReplay(
        CreateLinkedReplacementRequest request,
        string requestHash,
        CaseWorkflowEventEntity replayEvent)
    {
        if (!string.Equals(replayEvent.RequestHash, requestHash, StringComparison.Ordinal))
        {
            throw new CaseOperationConflictException(request.CaseId, request.OperationKey);
        }
    }

    private static void AddWorkflowEvent(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActionActor actor,
        string operationKey,
        string reason,
        string requestHash,
        string eventType,
        DateTimeOffset occurredAtUtc,
        long beforeVersion,
        long afterVersion) => context.CaseWorkflowEvents.Add(new CaseWorkflowEventEntity
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Workflow = workflow,
            EventType = eventType,
            OperationKey = operationKey,
            RequestHash = requestHash,
            ActorKind = actor.Kind.ToString(),
            ViaConnector = actor.ViaConnector,
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = RolesJson(actor),
            Reason = reason,
            OccurredAtUtc = occurredAtUtc,
            BeforeVersion = beforeVersion,
            AfterVersion = afterVersion
        });

    private static bool IsTerminal(string state) => state is
        nameof(CaseLifecycleState.PrincipalCancelled) or
        nameof(CaseLifecycleState.CollisionEngineersRejected) or
        nameof(CaseLifecycleState.CreatedInError);

    private static CaseInitialState ParseInitialState(string? value) => value switch
    {
        "not_ready" => CaseInitialState.NotReady,
        "review" => CaseInitialState.Review,
        _ => throw new InvalidDataException(
            $"Unknown persisted case initial state '{value}'.")
    };

    private static CaseCustodyState ParseCustodyState(string value) => value switch
    {
        "pending" => CaseCustodyState.Pending,
        "confirmed" => CaseCustodyState.Confirmed,
        "failed" => CaseCustodyState.Failed,
        _ => throw new InvalidDataException(
            $"Unknown persisted case custody state '{value}'.")
    };

    private static CaseAcceptanceOutcome MapOutcome(
        CaseEntity entity,
        Guid custodyWorkId,
        bool isDuplicate) => new(
        new(
            entity.Id,
            entity.Principal.Code,
            entity.Year,
            entity.Sequence,
            entity.Reference,
            entity.AuditReference),
        ParseInitialState(entity.InitialState),
        ParseCustodyState(entity.CustodyState),
        custodyWorkId,
        isDuplicate);

    private static string RequestHash(CreateLinkedReplacementRequest request)
    {
        var material = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            request.CaseId,
            request.ExpectedVersion,
            actorKind = request.Actor.Kind.ToString(),
            actorSubjectId = request.Actor.SubjectId,
            actorRoles = request.Actor.Roles.OrderBy(role => role).Select(role => role.ToString()).ToArray(),
            request.OperationKey,
            request.Reason,
            editLeaseTokenHash = Hash(request.EditLeaseToken),
            request.ReplacementPrincipalCode
        });
        return Hash(material);
    }

    private static string ReplacementOperationKey(string operationKey) =>
        $"replacement:{Hash(operationKey)[..64]}";

    private static string RolesJson(ActionActor actor) =>
        JsonSerializer.Serialize(actor.Roles.OrderBy(role => role));

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
