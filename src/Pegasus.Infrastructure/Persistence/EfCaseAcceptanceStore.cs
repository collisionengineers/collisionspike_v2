using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfCaseAcceptanceStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider? timeProvider = null,
    IEnumerable<Pegasus.Core.Intake.IPrincipalCaseMatchPolicy>? caseMatchPolicies = null,
    Pegasus.Core.Vehicle.VehicleLookupAvailability? vehicleLookupAvailability = null)
    : ICaseAcceptanceStore
{
    private const string CreationReason = "Case created from received item.";

    public async Task<CaseAcceptanceOutcome> AcceptAsync(
        CaseAcceptanceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.PrincipalCode);
        if (request.Actor.Kind is not (ActorKind.Staff or ActorKind.Automation or ActorKind.SystemWorker))
        {
            throw new ArgumentException(
                "Case acceptance requires a staff, Automation or system-worker actor.",
                nameof(request));
        }
        ArgumentNullException.ThrowIfNull(request.Completeness);
        ArgumentNullException.ThrowIfNull(request.CompletenessEvaluation);
        ArgumentNullException.ThrowIfNull(request.WorkflowConfiguration);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CompletenessEvaluation.PolicyKey);
        if (request.CompletenessEvaluation.PolicyVersion < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "The completeness policy version must be positive.");
        }
        if (request.IntakeReceiptId == Guid.Empty)
        {
            throw new ArgumentException("An intake receipt is required for case acceptance.", nameof(request));
        }

        if (request.ExpectedIntakeVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The expected intake version cannot be negative.");
        }

        if (!Enum.IsDefined(request.CaseType) || request.CaseType == CaseType.Triage)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The case type is invalid.");
        }
        if (request.StandaloneAuditEvidenceId == Guid.Empty)
        {
            throw new ArgumentException(
                "The standalone Audit evidence identity is invalid.",
                nameof(request));
        }
        if (request.CaseType != CaseType.Audit && request.StandaloneAuditEvidenceId is not null)
        {
            throw new ArgumentException(
                "Only a standalone Audit can link standalone Audit evidence.",
                nameof(request));
        }
        if (request.Actor.SubjectId.Length > 200)
        {
            throw new ArgumentException("The case acceptance actor subject cannot exceed 200 characters.", nameof(request));
        }
        if (request.OperationKey.Length > 100)
        {
            throw new ArgumentException("The case acceptance operation key cannot exceed 100 characters.", nameof(request));
        }

        if (request.PrincipalCode.Trim().Length > 20)
        {
            throw new ArgumentException("The principal code cannot exceed 20 characters.", nameof(request));
        }

        request = request with
        {
            OperationKey = request.OperationKey.Trim()
        };
        // Shape only. Whether this principal may hold a case is settled below,
        // inside the transaction, by whether the principal record exists and is
        // active — not by which principal it happens to be.
        var principalCode = CasePrincipalCode.Normalize(request.PrincipalCode);
        var command = CreateAcceptanceCommand(request, principalCode);

        try
        {
            return await StoreConcurrencyRetry.ExecuteAsync(
                token => AcceptOnceAsync(request, principalCode, command, token),
                cancellationToken,
                findCommitted: async token => await FindAcceptedAsync(request, principalCode, command, token) is { } duplicate
                    ? duplicate with { IsDuplicate = true }
                    : null);
        }
        catch (Exception exception) when (StoreConcurrencyRetry.IsRetryable(exception))
        {
            throw new IntakeVersionConflictException();
        }
    }

    private async Task<CaseAcceptanceOutcome> AcceptOnceAsync(
        CaseAcceptanceRequest request,
        string principalCode,
        AcceptanceCommand command,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The receipt is the first lock, so a second acceptance of it waits
        // for the first and replays it below.
        await EfIntakeReceiptStore.LockAsync(context, request.IntakeReceiptId, cancellationToken);

        var existingLink = await context.CaseIntakeLinks
            .AsNoTracking()
            .Include(item => item.Case)
            .ThenInclude(item => item.Principal)
            .SingleOrDefaultAsync(item => item.IntakeReceiptId == request.IntakeReceiptId, cancellationToken);
        if (existingLink is not null)
        {
            EnsureExactReplay(existingLink, request, principalCode, command);
            var duplicateOutcome = Map(existingLink.Case, existingLink.CustodyWorkId, true);
            if (request.AllocationAttemptId is { } replayAttemptId)
            {
                await EfIntakeAllocationStore.CompleteSuccessInTransactionAsync(
                    context,
                    replayAttemptId,
                    request.IntakeReceiptId,
                    request.OperationKey,
                    request.ExpectedIntakeVersion,
                    CaseTypeCodes.ToCode(request.CaseType),
                    principalCode,
                    request.StandaloneAuditEvidenceId,
                    duplicateOutcome,
                    request.AllocationCompletedAtUtc!.Value,
                    cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            return duplicateOutcome;
        }
        CaseDataPolicy.ValidateCompleteness(request.Completeness);

        var principal = await context.Principals
            .Include(item => item.Organization)
            .SingleOrDefaultAsync(
                item => item.Code == principalCode && item.IsActive,
                cancellationToken)
            ?? throw new PrincipalUnavailableException(principalCode);
        if (!string.Equals(
                principal.InspectionMode,
                PrincipalInspectionModePolicy.ToCode(request.PrincipalInspectionMode),
                StringComparison.Ordinal))
        {
            throw new IntakeVersionConflictException();
        }

        var acceptedAtUtc = timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();
        // Acceptance carries no registration to allocation, so the standing
        // Private customer record is refused here.
        var allocatedIdentity = await CaseIdentityAllocator.AllocateAsync(
            context, principal, request.CaseType, registration: null, acceptedAtUtc, cancellationToken);

        var receipt = await context.IntakeReceipts
            .Include(item => item.InstructionDraft)
            .Include(item => item.MailRouteDecision)
            .Include(item => item.MailClassificationDecision)
            .Include(item => item.CaseMatchDecision)
            .SingleOrDefaultAsync(item => item.Id == request.IntakeReceiptId, cancellationToken)
            ?? throw new InvalidOperationException("The intake receipt does not exist.");
        if (receipt.Version != request.ExpectedIntakeVersion)
        {
            throw new IntakeVersionConflictException();
        }

        // Two decisions can produce a case, and they are the two the business
        // recognises: a definitive instruction, which processing allocates
        // automatically, and material a person has sorted. Anything
        // else - unreadable, unsupported, an image registration - is
        // refused here, so the fail-closed boundary does not depend on which
        // caller asked.
        if (!IntakeDecisionPolicy.CanBecomeCase(
                EfIntakeReceiptStore.ParseDecision(receipt.Decision)))
        {
            throw new InvalidOperationException(
                "Only a definitive instruction or an item that needs sorting can become a case.");
        }
        if (await context.UnidentifiedItems.AsNoTracking().AnyAsync(item =>
                item.OriginKind == nameof(UnidentifiedOriginKind.Receipt)
                && item.OriginId == receipt.Id
                && item.State == nameof(UnidentifiedState.Resolved)
                && item.ResolutionTargetKind == nameof(UnidentifiedResolutionTargetKind.Closed),
                cancellationToken))
        {
            throw new InvalidOperationException(
                "Reopen the closed Unidentified item before creating a case from its source.");
        }
        var standaloneAuditEvidence = await ResolveStandaloneAuditEvidenceAsync(
            context,
            request,
            cancellationToken);
        // A Principal API Audit may arrive with no report, so no evidence row
        // exists (that row needs a retained report asset, and its presence
        // would clear Original report missing). Its declared verdict is still
        // the Case's intake verdict from creation (#919, operator ruling).
        var declaredAuditVerdict = standaloneAuditEvidence is null
            ? await ReadDeclaredAuditVerdictAsync(context, request, receipt, cancellationToken)
            : null;
        var standaloneAuditAssessment = standaloneAuditEvidence is null
            ? declaredAuditVerdict
            : AuditAssessmentCode.Parse(standaloneAuditEvidence.Assessment);

        var caseId = Guid.NewGuid();
        var custodyWorkId = Guid.NewGuid();
        // The command's office configuration with this Principal's own
        // requirements laid over it, read with the Principal in this transaction.
        var workflowConfiguration = await CaseReviewGate.ForSaveAsync(
            context, request.WorkflowConfiguration, principal, cancellationToken);

        var caseEntity = new CaseEntity
        {
            Id = caseId,
            PrincipalId = principal.Id,
            Principal = principal,
            SequenceLineageId = principal.SequenceLineageId,
            Year = allocatedIdentity.Year,
            Sequence = allocatedIdentity.Sequence,
            Reference = allocatedIdentity.Reference,
            AuditReference = null,
            Type = CaseTypeCodes.ToCode(request.CaseType),
            // A standalone Audit takes its Principal's Audit workflow now and keeps it.
            AuditWorkflow = PrincipalAuditWorkflowPolicy.ToCode(PrincipalAuditWorkflowPolicy.ForNewCase(
                request.CaseType, PrincipalAuditWorkflowPolicy.Parse(principal.AuditWorkflow))),
            CustodyState = ToCode(CaseCustodyState.Pending),
            OriginIntakeReceiptId = receipt.Id,
            StandaloneAuditAssessment = standaloneAuditAssessment is null
                ? null
                : AuditAssessmentCode.ToCode(standaloneAuditAssessment.Value),
            StandaloneAuditEvidenceId = standaloneAuditEvidence?.Id,
            AcceptedInspectionDeadline = request.AcceptedInspectionDeadline,
            InstructionComplete = request.Completeness.InstructionComplete,
            ImagesComplete = request.Completeness.ImagesComplete,
            CreatedAtUtc = acceptedAtUtc,
            Version = 0
        };
        context.Cases.Add(caseEntity);
        NewCaseAssessmentDefaults.Apply(context, caseId, principal, acceptedAtUtc);
        Pegasus.Core.Assessment.OriginalReportReading? reportReading = null;
        if (standaloneAuditEvidence is not null)
        {
            // A standalone Audit is created with its Original report cells
            // filled from the retained report (v28 P51). A reading of any other
            // bytes is ignored, which leaves the intake verdict alone to fill
            // Repairable status.
            reportReading = request.OriginalReport is { } read
                && string.Equals(
                    read.Sha256,
                    standaloneAuditEvidence.OriginalReportAsset.ContentHash,
                    StringComparison.OrdinalIgnoreCase)
                    ? read
                    : null;
            await OriginalReportPrefillWriter.ApplyAsync(
                context, caseId, reportReading, standaloneAuditAssessment, acceptedAtUtc, cancellationToken);
        }
        else if (declaredAuditVerdict is not null)
        {
            // No report is retained, so nothing is read: the declared verdict
            // alone fills Repairable status. A report filed later reconciles
            // by OriginalReportPrefillPolicy.Writes like any other.
            await OriginalReportPrefillWriter.ApplyAsync(
                context, caseId, null, declaredAuditVerdict, acceptedAtUtc, cancellationToken);
        }
        // The instruction's text is read once for both contact types, which
        // are linked to the Principal the Case is made for.
        var instructionText = await CaseDataSnapshotFactory.ReadInstructionTextAsync(
            context, receipt, cancellationToken);
        var dataSnapshot = CaseDataSnapshotFactory.Create(
            caseEntity,
            receipt,
            request,
            acceptedAtUtc,
            await CaseDataSnapshotFactory.EstablishClaimSourceAsync(
                context, receipt, principal.Code, instructionText, cancellationToken),
            await CaseDataSnapshotFactory.EstablishRepairerAsync(
                context, receipt, principal.Code, instructionText, cancellationToken));
        // The mileage the original report states fills the accepted data's
        // empty mileage before the gate reads it, and the report's date is the
        // Audit's Inspection date.
        if (standaloneAuditEvidence is not null)
        {
            OriginalReportPrefillWriter.FillInspectionDate(
                dataSnapshot,
                reportReading,
                standaloneAuditEvidence.OriginalReportAssetId.ToString("D"),
                standaloneAuditEvidence.OriginalReportAsset.FileName);
            OriginalReportPrefillWriter.FillMileage(
                dataSnapshot,
                reportReading,
                standaloneAuditEvidence.OriginalReportAssetId.ToString("D"),
                standaloneAuditEvidence.OriginalReportAsset.FileName);
        }
        // A new Case with no mileage is created Not ready on every route, the
        // automatic one included, and so is one with no registration,
        // which the automatic route's waiver does not cover: the
        // accepted data answers it, not the command. A lookup, a staff edit
        // or the original report's stated mileage that fills the
        // mileage moves the Case on once it has its registration.
        // A Case without its claimant name or claim number starts with its
        // instruction incomplete on every route, the automatic one included,
        // and the Case names the field as missing. The accepted data
        // answers it, as it does the vehicle gate.
        var completeness = CaseInstructionCompleteness.MissingClaimFacts(dataSnapshot, principal).Count > 0
            ? request.Completeness with { InstructionComplete = false }
            : request.Completeness;
        caseEntity.InstructionComplete = completeness.InstructionComplete;
        if (workflowConfiguration.Principal is not null)
        {
            // A Principal's own requirements read the accepted data; the
            // automatic route keeps its credit for every item but the claim facts.
            var privateCustomer = principal.ReferenceScheme == PrincipalReferenceSchemes.Registration;
            var current = CaseRequirementFacts.From(CaseDataFieldWriter.ReadEditable(dataSnapshot), privateCustomer);
            completeness = completeness with
            {
                Current = request.Completeness.InstructionComplete
                    ? current.WithAutomaticCredit(CaseInstructionCompleteness.MissingClaimFacts(dataSnapshot, principal))
                    : current
            };
        }
        var completenessEvaluation = CaseCompletenessPolicy.Evaluate(
            completeness,
            workflowConfiguration,
            CaseInstructionCompleteness.VehicleGate(dataSnapshot, null, CaseGarage.ForNewCase(caseEntity)));
        var initialState = completenessEvaluation.SatisfiesPolicy
            ? CaseInitialState.Review
            : CaseInitialState.NotReady;
        caseEntity.InitialState = ToCode(initialState);
        dataSnapshot.CompletenessPolicySatisfied = completenessEvaluation.SatisfiesPolicy;
        dataSnapshot.CompletenessPolicyKey = completenessEvaluation.PolicyKey;
        dataSnapshot.CompletenessPolicyVersion = completenessEvaluation.PolicyVersion;
        context.CaseDataSnapshots.Add(dataSnapshot);
        CaseMatchIndexProjector.Apply(
            context,
            existing: null,
            CaseMatchIndexProjector.Project(
                caseEntity,
                dataSnapshot.Fields,
                caseMatchPolicies ?? [],
                acceptedAtUtc));
        var workflowEntity = new CaseWorkflowEntity
        {
            Case = caseEntity,
            CaseId = caseId,
            State = CaseInitialWorkflowState.From(initialState).ToString(),
            StateEnteredAtUtc = acceptedAtUtc,
            Version = 0
        };
        context.CaseWorkflows.Add(workflowEntity);
        if (initialState == CaseInitialState.NotReady)
        {
            context.CaseDueWork.Add(new()
            {
                CaseId = caseId,
                Workflow = workflowEntity,
                MissingMaterialReason = "Details are incomplete",
                DueBy = request.AcceptedInspectionDeadline,
                State = CaseDueWorkState.Scheduled.ToString(),
                NextChaseAtUtc = CaseChaseSchedule.NextChaseAt(acceptedAtUtc, workflowConfiguration.ChaseIntervalDays),
                Version = 0
            });
        }
        context.CaseIntakeLinks.Add(new()
        {
            IntakeReceiptId = receipt.Id,
            Case = caseEntity,
            CaseId = caseId,
            CustodyWorkId = custodyWorkId,
            LinkedAtUtc = acceptedAtUtc,
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = RolesJson(request.Actor),
            Reason = CreationReason,
            OperationKey = request.OperationKey,
            ExpectedIntakeVersion = request.ExpectedIntakeVersion,
            AcceptanceCommandMaterialJson = command.MaterialJson,
            AcceptanceCommandFingerprint = command.Fingerprint
        });

        // The accepted instruction's registration is a Fact on the snapshot
        // above, so the DVLA/MOT lookup is due now rather than on the Worker's
        // next reconciliation sweep. Enqueued in the acceptance transaction so
        // it cannot outlive a rolled-back acceptance; published by AcceptIntake
        // after the commit. Looked-up values remain suggestions.
        Guid? vehicleLookupWorkId = null;
        if (vehicleLookupAvailability?.RequestsEnabled == true)
        {
            var currentRegistration = EfVehicleWorkflowStore.CurrentRegistration(
                dataSnapshot.Fields
                    .Where(field => field.FieldName == CaseDataFieldNames.VehicleRegistration)
                    .Select(field => (field.ValueKind, field.Value)));
            if (currentRegistration is not null)
            {
                vehicleLookupWorkId = EfVehicleWorkflowStore.EnqueueForCase(
                    context,
                    caseId,
                    caseEntity,
                    currentRegistration,
                    workflowEntity.Version,
                    acceptedAtUtc);
            }
        }

        // The Case's automatic requests are recorded here too, beside its
        // vehicle lookup, one for each Administrator switch that is on. The Web
        // host runs each once the facts it asks about are accepted.
        await EfAutomaticRequestStore.EnqueueForCaseAsync(
            context, caseId, caseEntity, acceptedAtUtc, cancellationToken);

        receipt.ManualAssociation = new()
        {
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            CaseId = caseId,
            Case = caseEntity,
            IsActive = true,
            Version = 0,
            LinkedAtUtc = acceptedAtUtc,
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = RolesJson(request.Actor),
            Reason = CreationReason,
            LastOperationKey = request.OperationKey
        };
        context.CaseHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            Case = caseEntity,
            CaseId = caseId,
            EventType = "case_accepted",
            Actor = request.Actor.SubjectId,
            Reason = CreationReason,
            OccurredAtUtc = acceptedAtUtc,
            OperationKey = request.OperationKey,
            BeforeVersion = null,
            AfterVersion = 0
        });
        if (request.PrincipalInspectionMode == CaseInspectionMode.ImageBasedAssessment)
        {
            context.CaseHistory.Add(new()
            {
                Id = Guid.NewGuid(),
                Case = caseEntity,
                CaseId = caseId,
                EventType = "principal_inspection_mode_applied",
                Actor = request.Actor.SubjectId,
                Reason = "Principal setting: inspection address autofilled as Image Based Assessment",
                OccurredAtUtc = acceptedAtUtc,
                OperationKey = $"principal-mode:{caseId:N}",
                BeforeVersion = null,
                AfterVersion = 0
            });
        }
        context.ExternalWorkItems.Add(new()
        {
            Id = custodyWorkId,
            Case = caseEntity,
            CaseId = caseId,
            Kind = "create_case_custody",
            OperationKey = $"case-custody:{caseId:N}",
            State = "pending",
            AttemptCount = 0,
            DueAtUtc = acceptedAtUtc,
            CaseRootCreationToken = CustodyCreationOwner.Create(),
            // An audit no longer has a second folder to create.
            AuditFolderCreationToken = null
        });
        receipt.Version++;
        context.IntakeMutationHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            CaseId = caseId,
            Case = caseEntity,
            EventType = "intake_case_association_seeded",
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = RolesJson(request.Actor),
            Reason = CreationReason,
            OperationKey = request.OperationKey,
            RequestFingerprint = command.Fingerprint,
            OccurredAtUtc = acceptedAtUtc,
            ExpectedIntakeVersion = request.ExpectedIntakeVersion,
            BeforeIntakeVersion = request.ExpectedIntakeVersion,
            AfterIntakeVersion = receipt.Version,
            ExpectedCaseVersion = null,
            BeforeCaseVersion = null,
            AfterCaseVersion = 0
        });

        var outcome = Map(caseEntity, custodyWorkId, false, vehicleLookupWorkId);
        if (request.AllocationAttemptId is { } allocationAttemptId)
        {
            await EfIntakeAllocationStore.CompleteSuccessInTransactionAsync(
                context,
                allocationAttemptId,
                request.IntakeReceiptId,
                request.OperationKey,
                request.ExpectedIntakeVersion,
                CaseTypeCodes.ToCode(request.CaseType),
                principalCode,
                request.StandaloneAuditEvidenceId,
                outcome,
                request.AllocationCompletedAtUtc!.Value,
                cancellationToken);
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    /// <summary>
    /// The verdict a Principal API Audit declared, or null for any other Case.
    /// The submission id is the receipt's external token.
    /// </summary>
    private static async Task<AuditAssessment?> ReadDeclaredAuditVerdictAsync(
        PegasusDbContext context,
        CaseAcceptanceRequest request,
        IntakeReceiptEntity receipt,
        CancellationToken cancellationToken)
    {
        if (request.CaseType != CaseType.Audit
            || !string.Equals(
                receipt.SourceChannel,
                EfIntakeReceiptStore.ToCode(IntakeSourceChannel.PrincipalApi),
                StringComparison.Ordinal)
            || !Guid.TryParseExact(receipt.ExternalReceiptToken, "N", out var submissionId))
        {
            return null;
        }

        var json = await context.PrincipalSubmissions
            .AsNoTracking()
            .Where(item => item.Id == submissionId)
            .Select(item => item.DeclaredInstructionJson)
            .SingleOrDefaultAsync(cancellationToken);
        return json is null
            ? null
            : EfPrincipalSubmissionStore.ReadDeclaration(submissionId, json).OriginalReportVerdict;
    }

    private static async Task<StandaloneAuditEvidenceEntity?> ResolveStandaloneAuditEvidenceAsync(
        PegasusDbContext context,
        CaseAcceptanceRequest request,
        CancellationToken cancellationToken)
    {
        if (request.CaseType != CaseType.Audit
            || request.StandaloneAuditEvidenceId is null)
        {
            return null;
        }

        var evidenceId = request.StandaloneAuditEvidenceId.Value;
        var evidence = await context.Set<StandaloneAuditEvidenceEntity>()
            .AsNoTracking()
            .Include(item => item.OriginalReportAsset)
            .SingleOrDefaultAsync(
                item => item.Id == evidenceId
                    && item.IntakeReceiptId == request.IntakeReceiptId,
                cancellationToken)
            ?? throw new InvalidOperationException(
                "The standalone Audit evidence is not retained for this intake receipt.");
        var hasAutomaticLiteralRecord = string.Equals(
                evidence.ConfirmedByKind,
                nameof(ActorKind.SystemWorker),
                StringComparison.Ordinal)
            && string.Equals(
                evidence.ConfirmedBySubjectId,
                "system-worker:automatic-standalone-audit",
                StringComparison.Ordinal);
        if (!hasAutomaticLiteralRecord
            || evidence.ResultingReceiptVersion > request.ExpectedIntakeVersion
            || evidence.RequestHash.Length != 64
            || evidence.RequestHash.Any(character => !char.IsAsciiHexDigit(character)))
        {
            throw new InvalidDataException(
                "The retained Audit evidence is incomplete or invalid.");
        }

        var report = evidence.OriginalReportAsset;
        if (report.IntakeReceiptId != request.IntakeReceiptId
            || report.Id != evidence.OriginalReportAssetId
            || report.Kind is not ("source" or "attachment")
            || report.ContentLength <= 0
            || string.IsNullOrWhiteSpace(report.StorageKey)
            || report.ContentHash.Length != 64
            || report.ContentHash.Any(character => !char.IsAsciiHexDigit(character)))
        {
            throw new InvalidDataException(
                "The retained Audit evidence does not identify a valid original Engineer report.");
        }

        _ = AuditAssessmentCode.Parse(evidence.Assessment);
        return evidence;
    }

    private async Task<CaseAcceptanceOutcome?> FindAcceptedAsync(
        CaseAcceptanceRequest request,
        string principalCode,
        AcceptanceCommand command,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var link = await context.CaseIntakeLinks
            .AsNoTracking()
            .Include(item => item.Case)
            .ThenInclude(item => item.Principal)
            .SingleOrDefaultAsync(
                item => item.IntakeReceiptId == request.IntakeReceiptId,
                cancellationToken);
        if (link is null)
        {
            return null;
        }

        EnsureExactReplay(link, request, principalCode, command);
        return Map(link.Case, link.CustodyWorkId, true);
    }

    private static void EnsureExactReplay(
        CaseIntakeLinkEntity link,
        CaseAcceptanceRequest request,
        string principalCode,
        AcceptanceCommand command)
    {
        if (!string.Equals(link.OperationKey, request.OperationKey, StringComparison.Ordinal)
            || link.ExpectedIntakeVersion != request.ExpectedIntakeVersion
            || !string.Equals(
                link.AcceptanceCommandMaterialJson,
                command.MaterialJson,
                StringComparison.Ordinal)
            || !string.Equals(
                link.AcceptanceCommandFingerprint,
                command.Fingerprint,
                StringComparison.Ordinal)
            || link.ActorKind != request.Actor.Kind.ToString()
            || link.ActorSubjectId != request.Actor.SubjectId
            || link.ActorRolesJson != RolesJson(request.Actor)
            || !string.Equals(link.Case.Type, CaseTypeCodes.ToCode(request.CaseType), StringComparison.Ordinal)
            || !string.Equals(link.Case.Principal.Code, principalCode, StringComparison.Ordinal)
            || link.Case.StandaloneAuditEvidenceId != request.StandaloneAuditEvidenceId)
        {
            throw new CaseAcceptanceOperationConflictException(
                request.IntakeReceiptId,
                request.OperationKey);
        }
    }

    private static CaseAcceptanceOutcome Map(
        CaseEntity entity,
        Guid custodyWorkId,
        bool isDuplicate,
        Guid? vehicleLookupWorkId = null) => new(
        new(
            entity.Id,
            entity.Principal.Code,
            entity.Year,
            entity.Sequence,
            entity.Reference,
            entity.AuditReference),
        ParseInitialState(entity.InitialState),
        CaseCustodyState.Pending,
        custodyWorkId,
        isDuplicate,
        vehicleLookupWorkId);


    private static string ToCode(CaseInitialState value) => value switch
    {
        CaseInitialState.NotReady => "not_ready",
        CaseInitialState.Review => "review",
        _ => throw new InvalidOperationException($"Unknown CaseInitialState value '{(int)value}'.")
    };

    private static CaseInitialState ParseInitialState(string? value) => value switch
    {
        "not_ready" => CaseInitialState.NotReady,
        "review" => CaseInitialState.Review,
        _ => throw new InvalidDataException($"Unknown persisted case initial state '{value}'.")
    };

    private static string ToCode(CaseCustodyState value) => value switch
    {
        CaseCustodyState.Pending => "pending",
        CaseCustodyState.Confirmed => "confirmed",
        CaseCustodyState.Failed => "failed",
        _ => throw new InvalidOperationException($"Unknown CaseCustodyState value '{(int)value}'.")
    };


    private static AcceptanceCommand CreateAcceptanceCommand(
        CaseAcceptanceRequest request,
        string principalCode)
    {
        var materialJson = JsonSerializer.Serialize(new AcceptanceCommandMaterial(
            6,
            request.IntakeReceiptId,
            request.ExpectedIntakeVersion,
            request.Actor.Kind.ToString(),
            request.Actor.SubjectId,
            request.Actor.Roles
                .OrderBy(role => role)
                .Select(role => role.ToString())
                .ToArray(),
            CaseTypeCodes.ToCode(request.CaseType),
            principalCode,
            request.Completeness.InstructionComplete,
            request.Completeness.ImagesComplete,
            request.StandaloneAuditEvidenceId,
            request.AcceptedInspectionDeadline,
            PrincipalInspectionModePolicy.ToCode(request.PrincipalInspectionMode)));
        var fingerprint = Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(materialJson)));
        return new(materialJson, fingerprint);
    }

    private sealed record AcceptanceCommand(
        string MaterialJson,
        string Fingerprint);

    private sealed record AcceptanceCommandMaterial(
        int SchemaVersion,
        Guid IntakeReceiptId,
        long ExpectedIntakeVersion,
        string ActorKind,
        string ActorSubjectId,
        IReadOnlyList<string> ActorRoles,
        string CaseType,
        string PrincipalCode,
        bool InstructionComplete,
        bool ImagesComplete,
        Guid? StandaloneAuditEvidenceId,
        DateOnly? AcceptedInspectionDeadline,
        string PrincipalInspectionMode);

    private static string RolesJson(ActionActor actor) =>
        JsonSerializer.Serialize(
            actor.Roles
                .OrderBy(role => role)
                .Select(role => role.ToString())
                .ToArray());
}
