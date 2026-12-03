using System.Globalization;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfImageIntakeStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider? timeProvider = null) : IImageIntakeStore
{
    public async Task<ImageIntakeOperationReplay?> ProbeRegisterReplayAsync(
        RegisterImageIntakeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operationKey = request.OperationKey.Trim();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await context.ImageIntakes
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.CreationOperationKey == operationKey,
                cancellationToken);
        if (existing is null)
        {
            return null;
        }

        EnsureRegisterReplay(existing, request);
        return new(Map(existing));
    }

    public async Task<ImageIntakeRecord> RegisterAsync(
        RegisterImageIntakeRequest request,
        CancellationToken cancellationToken)
    {
        ImageIntakeLifecycleRules.ValidateRegister(request);
        var operationKey = request.OperationKey.Trim();
        var vrm = request.NormalizedVehicleRegistration.Trim().ToUpperInvariant();
        var sourceChannel = ToChannelCode(request.Origin.SourceIdentity.Channel);
        var sourceToken = request.Origin.SourceIdentity.ExternalReceiptToken.Trim();
        var sourceHash = request.Origin.SourceHash.ToLowerInvariant();
        var requestFingerprint = RegisterFingerprint(request, vrm);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The submission group, then the originating receipt, are the first
        // locks, so a second registration of either waits and replays below.
        if (request.SubmissionGroupId is { } lockedGroupId)
        {
            await context.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM [IntakeSubmissionGroups] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {lockedGroupId}",
                cancellationToken);
        }
        await EfIntakeReceiptStore.LockAsync(context, request.Origin.ReceiptId, cancellationToken);

        var now = timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();
        var replay = await context.ImageIntakes
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.CreationOperationKey == operationKey,
                cancellationToken);
        if (replay is not null)
        {
            EnsureRegisterReplay(replay, request);
            return Map(replay);
        }

        if (request.SubmissionGroupId is { } replayGroupId)
        {
            // One ImageIntake per submission group: a row already stamped
            // with this group is this registration, however it was keyed.
            var groupExisting = await context.ImageIntakes.AsNoTracking().SingleOrDefaultAsync(
                item => item.SubmissionGroupId == replayGroupId,
                cancellationToken);
            if (groupExisting is not null)
            {
                if (!string.Equals(groupExisting.NormalizedVehicleRegistration, vrm, StringComparison.Ordinal))
                {
                    throw new ImageIntakeOperationConflictException(
                        groupExisting.OriginReceiptId,
                        operationKey);
                }

                return Map(groupExisting);
            }
        }

        var existing = await context.ImageIntakes.SingleOrDefaultAsync(
            item => item.OriginReceiptId == request.Origin.ReceiptId
                || (item.SourceChannel == sourceChannel && item.ExternalReceiptToken == sourceToken),
            cancellationToken);
        if (existing is not null)
        {
            if (existing.OriginReceiptId != request.Origin.ReceiptId
                || existing.SourceChannel != sourceChannel
                || existing.ExternalReceiptToken != sourceToken
                || !string.Equals(existing.SourceHash, sourceHash, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(existing.NormalizedVehicleRegistration, vrm, StringComparison.Ordinal))
            {
                throw new IntakeSourceIdentityConflictException();
            }

            if (request.SubmissionGroupId is { } adoptGroupId && existing.SubmissionGroupId is null)
            {
                // The same identity was registered through the single-receipt
                // path (an ordinal-zero member whose group lookup missed)
                // before the group-scoped registration ran. Adopt the row
                // into the group so the sibling members converge on it
                // instead of staying stranded at Needs sorting.
                existing.SubmissionGroupId = adoptGroupId;
                await RegisterGroupMemberReceiptsAsync(
                    context,
                    adoptGroupId,
                    existing.OriginReceiptId,
                    existing.ImageIntakeReference,
                    request,
                    operationKey,
                    requestFingerprint,
                    now,
                    cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            return Map(existing);
        }

        var receipt = await context.IntakeReceipts
            .Include(item => item.InstructionDraft)
            .Include(item => item.Assets)
            .Include(item => item.MailRouteDecision)
            .Include(item => item.MailClassificationDecision)
            .Include(item => item.ManualAssociation)
            .AsSplitQuery()
            .SingleOrDefaultAsync(
                item => item.Id == request.Origin.ReceiptId,
                cancellationToken)
            ?? throw new InvalidOperationException("The originating intake receipt does not exist.");
        if (receipt.SourceChannel != sourceChannel
            || receipt.ExternalReceiptToken != sourceToken
            || !string.Equals(receipt.SourceHash, sourceHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new IntakeSourceIdentityConflictException();
        }

        var evaluationExists = await context.IntakeEvaluations.AsNoTracking().AnyAsync(
            item => item.Id == request.Origin.EvaluationRevisionId
                && item.ProcessedReceiptId == request.Origin.ReceiptId,
            cancellationToken);
        if (!evaluationExists)
        {
            throw new InvalidOperationException(
                "The registering intake evaluation revision does not exist for the receipt.");
        }

        var acceptedCaseId = await context.CaseIntakeLinks.AsNoTracking()
            .Where(link => link.IntakeReceiptId == receipt.Id)
            .Select(link => (Guid?)link.CaseId)
            .SingleOrDefaultAsync(cancellationToken);
        if (receipt.Decision != EfIntakeReceiptStore.ToCode(IntakeDecision.NeedsSorting)
            || !ImageIntakeLifecycleRules.IsImageRegistrationEligible(
                EfIntakeReceiptStore.Map(receipt, isDuplicate: false, acceptedCaseId: acceptedCaseId)))
        {
            throw new InvalidOperationException(
                "Only an image-only intake receipt awaiting sorting can register an Image intake.");
        }

        // UPDLOCK, HOLDLOCK, as CaseIdentityAllocator: Image intakes of one
        // vehicle registration queue here, and a missing row locks its key.
        var sequence = await context.ImageIntakeSequences
            .FromSqlInterpolated($"""
                SELECT * FROM [ImageIntakeSequences] WITH (UPDLOCK, HOLDLOCK)
                WHERE [NormalizedVehicleRegistration] = {vrm}
                """)
            .SingleOrDefaultAsync(cancellationToken);
        if (sequence is null)
        {
            sequence = new ImageIntakeSequenceEntity
            {
                NormalizedVehicleRegistration = vrm,
                LastAllocatedSequence = 0
            };
            context.ImageIntakeSequences.Add(sequence);
        }

        // Deliberately no ceiling: the reference format expands past `-99`
        // instead of exhausting, and a sequence value is never reused.
        var allocatedSequence = checked(++sequence.LastAllocatedSequence);
        var reference = ImageIntakeReferenceFormat.Create(vrm, allocatedSequence);
        var entity = new ImageIntakeEntity
        {
            Id = Guid.NewGuid(),
            OriginReceiptId = request.Origin.ReceiptId,
            SourceChannel = sourceChannel,
            ExternalReceiptToken = sourceToken,
            SourceHash = sourceHash,
            EvaluationRevisionId = request.Origin.EvaluationRevisionId,
            SubmissionGroupId = request.SubmissionGroupId,
            NormalizedVehicleRegistration = vrm,
            ImageIntakeReference = reference,
            CreatedAtUtc = now,
            CreatedByActorKind = request.Actor.Kind.ToString(),
            CreatedByActorSubjectId = request.Actor.SubjectId,
            Reason = request.Reason.Trim(),
            CreationOperationKey = operationKey,
            RequestFingerprint = requestFingerprint,
            LifecycleState = ToCode(ImageInitiatedCaseState.AwaitingInstruction),
            LifecycleVersion = 0,
            CustodyState = ImageCustodyStates.Pending
        };
        context.ImageIntakes.Add(entity);

        // Same durable outbox convention as EfCaseAcceptanceStore.AcceptAsync:
        // the Box folder for this Image-initiated Case is created by queued
        // external work, so an unreachable Box can never block registration.
        var custodyWorkId = Guid.NewGuid();
        context.ExternalWorkItems.Add(new ExternalWorkItemEntity
        {
            Id = custodyWorkId,
            ImageIntake = entity,
            ImageIntakeId = entity.Id,
            Kind = ExternalWorkKinds.CreateImageCaseCustody,
            OperationKey = $"image-case-custody:{entity.Id:N}",
            State = "pending",
            AttemptCount = 0,
            DueAtUtc = now,
            CaseRootCreationToken = CustodyCreationOwner.Create()
        });

        var beforeVersion = receipt.Version;
        var beforeJson = Snapshot(receipt);
        receipt.Decision = EfIntakeReceiptStore.ToCode(IntakeDecision.ImageIntakeRegistered);
        receipt.DecisionReason =
            $"Vehicle images {reference} was registered for this image-only material.";
        receipt.FailureCode = null;
        receipt.FailureReason = null;
        receipt.Version++;
        context.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            EventType = "image_intake_registered",
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(request.Actor.Roles.OrderBy(role => role)),
            Reason = request.Reason.Trim(),
            OperationKey = operationKey,
            RequestFingerprint = requestFingerprint,
            OccurredAtUtc = now,
            ExpectedIntakeVersion = beforeVersion,
            BeforeIntakeVersion = beforeVersion,
            AfterIntakeVersion = receipt.Version,
            BeforeJson = beforeJson,
            AfterJson = Snapshot(receipt)
        });

        if (request.SubmissionGroupId is { } submissionGroupId)
        {
            // The group is the registration unit: every image-only member
            // receipt still awaiting sorting moves to the registered decision
            // against the one reference, in this same transaction, so no
            // member is ever left looking unresolved after its group
            // resolved.
            await RegisterGroupMemberReceiptsAsync(
                context,
                submissionGroupId,
                request.Origin.ReceiptId,
                reference,
                request,
                operationKey,
                requestFingerprint,
                now,
                cancellationToken);
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new IntakeVersionConflictException();
        }

        return Map(entity) with { PendingExternalWorkId = custodyWorkId };
    }

    /// <summary>
    /// Moves every automation-eligible member receipt of the registered submission
    /// group that is still awaiting sorting to `ImageIntakeRegistered`
    /// against the group's one reference, each with its own mutation-history
    /// row. Members are resolved through the durable membership itself
    /// (group members → their staged receipts' latest evaluation → the
    /// processed receipt), never a caller-supplied list. A member that is
    /// not automation-eligible (a mixed batch's instruction/report/Triage
    /// document) or already
    /// carries another decision stands untouched.
    /// </summary>
    private static async Task RegisterGroupMemberReceiptsAsync(
        PegasusDbContext context,
        Guid submissionGroupId,
        Guid originReceiptId,
        string imageIntakeReference,
        RegisterImageIntakeRequest request,
        string operationKey,
        string requestFingerprint,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var memberReceiptIds =
            (await ResolveGroupMemberReceiptsAsync(context, submissionGroupId, cancellationToken))
            .Select(pair => pair.ProcessedReceiptId)
            .Where(receiptId => receiptId != originReceiptId)
            .Distinct()
            .ToArray();
        if (memberReceiptIds.Length == 0)
        {
            return;
        }

        var receipts = await context.IntakeReceipts
            .Include(item => item.InstructionDraft)
            .Include(item => item.Assets)
            .Include(item => item.MailRouteDecision)
            .Include(item => item.MailClassificationDecision)
            .Include(item => item.ManualAssociation)
            .AsSplitQuery()
            .Where(item => memberReceiptIds.Contains(item.Id))
            .ToArrayAsync(cancellationToken);
        var acceptedCaseIds = await context.CaseIntakeLinks.AsNoTracking()
            .Where(link => memberReceiptIds.Contains(link.IntakeReceiptId))
            .Select(link => new { link.IntakeReceiptId, link.CaseId })
            .ToDictionaryAsync(link => link.IntakeReceiptId, link => (Guid?)link.CaseId, cancellationToken);
        var photoCaptureChannel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.PhotoCapture);
        foreach (var receipt in receipts)
        {
            // A photo link's batch registers whole, its paperwork and video
            // with its photographs, so the record's folder holds
            // everything the sender sent and the fold files all of it.
            if (receipt.Decision != EfIntakeReceiptStore.ToCode(IntakeDecision.NeedsSorting)
                || (receipt.SourceChannel != photoCaptureChannel
                    && !IsImageAutomationEligible(
                        receipt,
                        acceptedCaseIds.GetValueOrDefault(receipt.Id))))
            {
                continue;
            }

            var beforeVersion = receipt.Version;
            var beforeJson = Snapshot(receipt);
            receipt.Decision = EfIntakeReceiptStore.ToCode(IntakeDecision.ImageIntakeRegistered);
            receipt.DecisionReason =
                $"Vehicle images {imageIntakeReference} was registered for this image-only material.";
            receipt.FailureCode = null;
            receipt.FailureReason = null;
            receipt.Version++;
            context.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
            {
                Id = Guid.NewGuid(),
                IntakeReceiptId = receipt.Id,
                IntakeReceipt = receipt,
                EventType = "image_intake_registered",
                ActorKind = request.Actor.Kind.ToString(),
                ActorSubjectId = request.Actor.SubjectId,
                ActorRolesJson = JsonSerializer.Serialize(request.Actor.Roles.OrderBy(role => role)),
                Reason = request.Reason.Trim(),
                OperationKey = $"{operationKey}:{receipt.Id:N}",
                RequestFingerprint = requestFingerprint,
                OccurredAtUtc = now,
                ExpectedIntakeVersion = beforeVersion,
                BeforeIntakeVersion = beforeVersion,
                AfterIntakeVersion = receipt.Version,
                BeforeJson = beforeJson,
                AfterJson = Snapshot(receipt)
            });
        }
    }

    /// <summary>
    /// Resolves a submission group's member receipts through the durable
    /// membership itself (member → latest evaluation → processed receipt),
    /// ordered by member ordinal. The one implementation of that rule:
    /// registration above and the queued image-case custody processor both
    /// resolve members through it.
    /// </summary>
    internal static async Task<IReadOnlyList<(int Ordinal, Guid ProcessedReceiptId)>>
        ResolveGroupMemberReceiptsAsync(
            PegasusDbContext context,
            Guid submissionGroupId,
            CancellationToken cancellationToken)
    {
        var groups = await ResolveGroupMemberReceiptsAsync(context, [submissionGroupId], false, cancellationToken);
        return groups.TryGetValue(submissionGroupId, out var members) ? members : [];
    }

    private static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<(int Ordinal, Guid ProcessedReceiptId)>>>
        ResolveGroupMemberReceiptsAsync(
            PegasusDbContext context,
            Guid[] submissionGroupIds,
            bool registeredOnly,
            CancellationToken cancellationToken)
    {
        if (submissionGroupIds.Length == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<(int Ordinal, Guid ProcessedReceiptId)>>();
        }

        var rows = await (
            from member in context.IntakeSubmissionGroupMembers.AsNoTracking()
            where submissionGroupIds.Contains(member.GroupId)
            from evaluation in context.IntakeEvaluations.AsNoTracking()
                .Where(evaluation => evaluation.StagedReceiptId == member.StagedReceiptId)
                .OrderByDescending(evaluation => evaluation.Revision).Take(1)
            where !registeredOnly || context.IntakeMutationHistory.Any(history =>
                history.IntakeReceiptId == evaluation.ProcessedReceiptId
                && history.EventType == "image_intake_registered")
            select new { member.GroupId, member.Ordinal, evaluation.ProcessedReceiptId })
            .ToArrayAsync(cancellationToken);
        return rows.GroupBy(row => row.GroupId).ToDictionary(
            group => group.Key,
            group => (IReadOnlyList<(int Ordinal, Guid ProcessedReceiptId)>)group.OrderBy(row => row.Ordinal)
                .Select(row => (row.Ordinal, row.ProcessedReceiptId)).ToArray());
    }

    /// <summary>
    /// The one owner of the ordered receipt-id set an Image intake covers:
    /// the group members by submission ordinal (when the group is the
    /// registration unit) with the origin receipt first when it is not
    /// already among them. The custody payload loader and the gallery query
    /// both compose from this.
    /// </summary>
    internal static async Task<IReadOnlyList<Guid>> ResolveOrderedImageReceiptIdsAsync(
        PegasusDbContext context,
        Guid originReceiptId,
        Guid? submissionGroupId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<(int Ordinal, Guid ProcessedReceiptId)> members = [];
        if (submissionGroupId is { } groupId)
        {
            var groups = await ResolveGroupMemberReceiptsAsync(context, [groupId], true, cancellationToken);
            members = groups.TryGetValue(groupId, out var registered) ? registered : [];
        }
        return OrderedImageReceiptIds(originReceiptId, members.Select(pair => pair.ProcessedReceiptId));
    }

    private static Guid[] OrderedImageReceiptIds(Guid originReceiptId, IEnumerable<Guid> members)
    {
        var ordered = members.ToList();
        if (!ordered.Contains(originReceiptId))
        {
            ordered.Insert(0, originReceiptId);
        }
        return ordered.Distinct().ToArray();
    }

    public async Task EnsureRegisteredReceiptDecisionAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfIntakeReceiptStore.LockAsync(context, intakeReceiptId, cancellationToken);
        var registration = await FindForReceiptAsync(context, intakeReceiptId, cancellationToken)
            ?? await FindRegisteredGroupForMemberAsync(context, intakeReceiptId, cancellationToken);
        if (registration is null)
        {
            return;
        }

        var receipt = await context.IntakeReceipts.SingleOrDefaultAsync(
            item => item.Id == intakeReceiptId,
            cancellationToken);
        if (receipt is null
            || receipt.Decision != EfIntakeReceiptStore.ToCode(IntakeDecision.NeedsSorting))
        {
            return;
        }

        var beforeVersion = receipt.Version;
        var beforeJson = Snapshot(receipt);
        receipt.Decision = EfIntakeReceiptStore.ToCode(IntakeDecision.ImageIntakeRegistered);
        receipt.DecisionReason =
            $"Vehicle images {registration.ImageIntakeReference} remains registered for this image-only material.";
        receipt.FailureCode = null;
        receipt.FailureReason = null;
        receipt.Version++;
        context.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receipt.Id,
            IntakeReceipt = receipt,
            EventType = "image_intake_registration_reasserted",
            ActorKind = "SystemWorker",
            ActorSubjectId = "image-intake-automation",
            ActorRolesJson = "[]",
            Reason = "The receipt decision was re-asserted after a policy re-evaluation; the registration is permanent.",
            OperationKey = $"image-intake-reassert:{Guid.NewGuid():N}",
            RequestFingerprint = registration.RequestFingerprint,
            OccurredAtUtc = timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow(),
            ExpectedIntakeVersion = beforeVersion,
            BeforeIntakeVersion = beforeVersion,
            AfterIntakeVersion = receipt.Version,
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
    }

    public Task<ImageIntakeRecord> MergeAsync(
        MergeImageInitiatedCaseRequest request,
        CancellationToken cancellationToken)
    {
        ImageIntakeLifecycleRules.ValidateMerge(request);
        return TransitionAsync(
            request.ImageIntakeId,
            request.ExpectedVersion,
            request.OperationKey,
            request.Actor,
            request.Reason,
            request.EditLeaseToken,
            "merged_into_instruction_case",
            ImageInitiatedCaseState.MergedIntoInstructionCase,
            request.CaseId,
            request.ExpectedStaffOriginAssociationVersion,
            cancellationToken);
    }

    public Task<ImageIntakeRecord> CloseAsync(
        CloseImageInitiatedCaseRequest request,
        CancellationToken cancellationToken)
    {
        ImageIntakeLifecycleRules.ValidateClose(request);
        return TransitionAsync(
            request.ImageIntakeId,
            request.ExpectedVersion,
            request.OperationKey,
            request.Actor,
            request.Reason,
            request.EditLeaseToken,
            "staff_closed",
            ImageInitiatedCaseState.StaffClosed,
            null,
            null,
            cancellationToken);
    }

    /// <summary>
    /// The known principal is casework metadata, not registration identity and
    /// not a lifecycle transition: it writes no lifecycle event. The equality
    /// check runs before the active-principal check deliberately — a value that
    /// was legitimately recorded while its principal was active must survive a
    /// re-submission after that principal is deactivated, as a no-op. Only an
    /// actual change requires an active principal.
    /// </summary>
    /// <remarks>
    /// The write is guarded by <c>LifecycleVersion</c> rather than a token of
    /// its own: one Image Intake, one optimistic token. A principal save
    /// therefore does invalidate a concurrently-open Merge or Close form,
    /// which is the intended trade — those forms are reloaded, and a second
    /// token would let two staff members write the same record while each
    /// believed they held the current version. A same-value re-submission
    /// leaves the version alone, so the only edits that can invalidate a form
    /// are ones that genuinely changed the record.
    /// </remarks>
    public async Task<ImageIntakeRecord> SetPrincipalAsync(
        SetImageIntakePrincipalRequest request,
        CancellationToken cancellationToken)
    {
        ImageIntakeLifecycleRules.ValidateSetPrincipal(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // An Image intake has no concurrency token, so its row is locked
        // before it is read.
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [ImageIntakes] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {request.ImageIntakeId}",
            cancellationToken);
        var entity = await context.ImageIntakes.SingleOrDefaultAsync(
            item => item.Id == request.ImageIntakeId,
            cancellationToken)
            ?? throw new KeyNotFoundException($"Image intake '{request.ImageIntakeId}' was not found.");
        if (entity.LifecycleVersion != request.ExpectedVersion)
        {
            throw new DbUpdateConcurrencyException(
                "This Image Intake changed before the principal assignment.");
        }
        await EfEditScopeStore.RequireAsync(
            context,
            EditScopeKind.ImageIntake,
            entity.Id,
            entity.LifecycleVersion,
            request.ExpectedVersion,
            request.Actor,
            request.EditLeaseToken,
            timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow(),
            cancellationToken);

        if (entity.PrincipalId == request.PrincipalId)
        {
            EfEditScopeStore.Complete(context, EditScopeKind.ImageIntake, entity.Id, entity.LifecycleVersion);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Map(entity);
        }

        if (request.PrincipalId is { } principalId
            && !await context.Principals.AsNoTracking().AnyAsync(
                principal => principal.Id == principalId && principal.IsActive,
                cancellationToken))
        {
            throw new InvalidOperationException("The selected principal is not active.");
        }

        entity.PrincipalId = request.PrincipalId;
        entity.LifecycleVersion++;
        EfEditScopeStore.Complete(context, EditScopeKind.ImageIntake, entity.Id, entity.LifecycleVersion);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    /// <summary>
    /// A registered identity otherwise never changes, so a correction is a
    /// reasoned lifecycle event: the registration is replaced, the version
    /// moves, and the event names the old and the new registration. The
    /// Image reference, the request fingerprint and the creation operation
    /// key stay as registered, so a replay of the original registration still
    /// answers with the record and the Box folder keeps its name. Only a
    /// record still awaiting its Case can be corrected.
    /// </summary>
    public async Task<ImageIntakeRecord> CorrectRegistrationAsync(
        CorrectImageIntakeRegistrationRequest request,
        CancellationToken cancellationToken)
    {
        ImageIntakeLifecycleRules.ValidateCorrectRegistration(request);
        var registration = request.NormalizedVehicleRegistration;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [ImageIntakes] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {request.ImageIntakeId}",
            cancellationToken);
        var entity = await context.ImageIntakes.SingleOrDefaultAsync(
            item => item.Id == request.ImageIntakeId,
            cancellationToken)
            ?? throw new KeyNotFoundException($"Image intake '{request.ImageIntakeId}' was not found.");
        if (entity.LifecycleVersion != request.ExpectedVersion)
        {
            throw new DbUpdateConcurrencyException(
                "This Image Intake changed before the registration was corrected.");
        }

        var now = timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();
        await EfEditScopeStore.RequireAsync(
            context,
            EditScopeKind.ImageIntake,
            entity.Id,
            entity.LifecycleVersion,
            request.ExpectedVersion,
            request.Actor,
            request.EditLeaseToken,
            now,
            cancellationToken);
        ImageIntakeLifecycleRules.RequireTransitionable(ParseState(entity.LifecycleState));

        if (string.Equals(entity.NormalizedVehicleRegistration, registration, StringComparison.Ordinal))
        {
            EfEditScopeStore.Complete(context, EditScopeKind.ImageIntake, entity.Id, entity.LifecycleVersion);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Map(entity);
        }

        var reason = $"Registration corrected from {entity.NormalizedVehicleRegistration} to {registration}.";
        var before = entity.LifecycleVersion;
        entity.NormalizedVehicleRegistration = registration;
        entity.LifecycleVersion++;
        EfEditScopeStore.Complete(context, EditScopeKind.ImageIntake, entity.Id, entity.LifecycleVersion);
        context.ImageIntakeLifecycleEvents.Add(new ImageIntakeLifecycleEventEntity
        {
            Id = Guid.NewGuid(),
            ImageIntakeId = entity.Id,
            EventType = "image_intake_registration_corrected",
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(request.Actor.Roles.OrderBy(role => role)),
            Reason = reason,
            OperationKey = $"image-intake-registration-correct:{entity.Id:N}:{before.ToString(CultureInfo.InvariantCulture)}",
            RequestFingerprint = TransitionFingerprint(
                entity.Id, "image_intake_registration_corrected", request.Actor, reason, null, null),
            OccurredAtUtc = now,
            BeforeVersion = before,
            AfterVersion = entity.LifecycleVersion
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    public async Task<IReadOnlyList<Principal>> ListActivePrincipalsAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var principals = await context.Principals.AsNoTracking()
            .Where(principal => principal.IsActive)
            .OrderBy(principal => principal.Code)
            .ToArrayAsync(cancellationToken);
        return principals.Select(EfOrganizationAdministration.ToPrincipal).ToArray();
    }

    public async Task<IReadOnlyList<string>> ListActivePrincipalCodesAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Principals.AsNoTracking()
            .Where(principal => principal.IsActive)
            .OrderBy(principal => principal.Code)
            .Select(principal => principal.Code)
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListNewCasePrincipalCodesAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Principals.AsNoTracking()
            .Where(principal => principal.IsActive
                && principal.ReferenceScheme == PrincipalReferenceSchemes.PrincipalSequence)
            .OrderBy(principal => principal.Code)
            .Select(principal => principal.Code)
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ImageIntakeLifecycleEvent>> ListHistoryAsync(
        Guid imageIntakeId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.ImageIntakeLifecycleEvents.AsNoTracking()
            .Where(item => item.ImageIntakeId == imageIntakeId)
            .OrderByDescending(item => item.OccurredAtUtc)
            .ThenByDescending(item => item.Id)
            .ToArrayAsync(cancellationToken);
        return rows.Select(Map).ToArray();
    }

    private async Task<ImageIntakeRecord> TransitionAsync(
        Guid imageIntakeId,
        long expectedVersion,
        string operationKey,
        ActionActor actor,
        string reason,
        string editLeaseToken,
        string eventType,
        ImageInitiatedCaseState targetState,
        Guid? caseId,
        long? expectedStaffOriginAssociationVersion,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var operation = operationKey.Trim();
        var fingerprint = TransitionFingerprint(imageIntakeId, eventType, actor, reason, caseId,
            expectedStaffOriginAssociationVersion);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Serializable: an automatic merge is decided on the one eligible Case
        // among every Case with the registration, and on each member
        // receipt's association; no one row covers them.
        await using var transaction = await context.Database.BeginSerializableAsync(cancellationToken);
        var replay = await context.ImageIntakeLifecycleEvents.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationKey == operation, cancellationToken);
        if (replay is not null)
        {
            var replayEntity = await context.ImageIntakes.AsNoTracking()
                .SingleAsync(item => item.Id == replay.ImageIntakeId, cancellationToken);
            if (replay.ImageIntakeId != imageIntakeId
                || !FingerprintEquals(replay.RequestFingerprint, fingerprint))
            {
                throw new ImageIntakeOperationConflictException(replayEntity.OriginReceiptId, operation);
            }

            return Map(replayEntity);
        }

        var entity = await context.ImageIntakes.SingleOrDefaultAsync(item => item.Id == imageIntakeId, cancellationToken)
            ?? throw new KeyNotFoundException($"Image intake '{imageIntakeId}' was not found.");
        if (entity.LifecycleVersion != expectedVersion)
        {
            throw new DbUpdateConcurrencyException("The Image-initiated Case changed before this transition.");
        }
        if (actor.Kind == ActorKind.Staff)
        {
            await EfEditScopeStore.RequireAsync(
                context,
                EditScopeKind.ImageIntake,
                entity.Id,
                entity.LifecycleVersion,
                expectedVersion,
                actor,
                editLeaseToken,
                timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow(),
                cancellationToken);
        }
        ImageIntakeLifecycleRules.RequireTransitionable(ParseState(entity.LifecycleState));

        string? caseReference = null;
        CaseMutationGuard? mergeAuthority = null;
        if (caseId is { } targetCaseId)
        {
            // A Case answers through its workflow; a Triage Case, which has
            // none, through its Triage. Only an archived Case is refused here.
            var caseAuthority = await CaseMutationGuard.LoadAsync(context, targetCaseId, cancellationToken)
                ?? throw new KeyNotFoundException($"Case '{targetCaseId}' does not exist.");
            caseAuthority.RequireMutable(anyLifecycleState: true);

            var images = await ListImagesAsync(context, entity.OriginReceiptId, entity.SubmissionGroupId, cancellationToken);
            var memberIds = images.Select(image => image.ReceiptId).Prepend(entity.OriginReceiptId).Distinct().ToArray();
            var associations = await context.IntakeManualAssociations.AsNoTracking()
                .Where(item => memberIds.Contains(item.IntakeReceiptId)).ToArrayAsync(cancellationToken);
            // The recorded association owns the decision, not the actor running
            // this retry. A staff override remains valid even when its initial
            // association did not require an optional rationale; automatic
            // links must still agree with the complete current identity set.
            var originAssociation = associations.SingleOrDefault(item => item.IntakeReceiptId == entity.OriginReceiptId);
            var staffDecision = originAssociation?.ActorKind == nameof(ActorKind.Staff);
            // A staff link reaches every Case in any lifecycle state and every
            // Triage Case (operator, 24 September 2026), and this merge
            // completes it there. Automatic pairing keeps its eligibility.
            if (!staffDecision && !caseAuthority.IsEligibleForAutomaticAssociation())
            {
                throw new ImageIntakeCaseNotEligibleException(targetCaseId);
            }
            if (caseAuthority.SystemWorkYields(timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow()))
            {
                throw new IntakeAssociationConflictException("The Case is being edited; image merge yields.");
            }

            if (associations.Length != memberIds.Length
                || associations.Any(item => !item.IsActive || item.CaseId != targetCaseId))
            {
                throw new IntakeAssociationConflictException(
                    "Every registered image receipt must still be linked to the merge destination.");
            }
            if (staffDecision
                ? expectedStaffOriginAssociationVersion != originAssociation!.Version
                : expectedStaffOriginAssociationVersion is not null)
            {
                throw new IntakeAssociationConflictException("The originating staff decision changed before merge.");
            }
            if (!staffDecision)
            {
                var candidates = await EfImageIntakeCaseCandidates.FindEligibleByRegistrationAsync(
                    context, entity.NormalizedVehicleRegistration, cancellationToken);
                var group = await GroupFactsAsync(context, entity.SubmissionGroupId, cancellationToken);
                if (ImageIntakeCasePairing.SelectRegisteredTarget(candidates,
                        entity.NormalizedVehicleRegistration, entity.PrincipalId, group.ExpectedMemberCount,
                        ParseChannel(entity.SourceChannel), entity.CreatedAtUtc, group.DeclaredIncidentDate)?.CaseId != targetCaseId)
                {
                    throw new IntakeAssociationConflictException("The automatic image association is no longer unambiguous.");
                }
            }
            caseReference = caseAuthority.Case.Reference;
            mergeAuthority = caseAuthority;
        }

        var now = timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();
        var before = entity.LifecycleVersion;
        entity.LifecycleState = ToCode(targetState);
        entity.LifecycleVersion++;
        entity.MergedIntoCaseId = caseId;
        entity.MergedIntoCaseReference = caseReference;
        entity.ClosureReason = targetState == ImageInitiatedCaseState.StaffClosed ? reason.Trim() : null;
        entity.ClosedAtUtc = targetState == ImageInitiatedCaseState.StaffClosed ? now : null;
        if (actor.Kind == ActorKind.Staff)
        {
            EfEditScopeStore.Complete(context, EditScopeKind.ImageIntake, entity.Id, entity.LifecycleVersion);
        }
        context.ImageIntakeLifecycleEvents.Add(new ImageIntakeLifecycleEventEntity
        {
            Id = Guid.NewGuid(),
            ImageIntakeId = entity.Id,
            EventType = eventType,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(actor.Roles.OrderBy(role => role)),
            Reason = reason.Trim(),
            OperationKey = operation,
            RequestFingerprint = fingerprint,
            OccurredAtUtc = now,
            BeforeVersion = before,
            AfterVersion = entity.LifecycleVersion,
            CaseId = caseId,
            CaseReference = caseReference
        });
        Guid? mergeWorkId = null;
        var foldWaitsForAFolder = false;
        if (caseId is { } linkedCaseId)
        {
            // Fold the image-case Box folder into the paired case through the
            // same durable outbox that created it: the transition commits here
            // regardless of Box availability, and the queued work moves the
            // contents and removes the emptied folder. A fold whose folder is
            // still being stored is created already waiting, as its first
            // attempt would leave it; the custody that stores the folder
            // makes it due.
            mergeWorkId = Guid.NewGuid();
            foldWaitsForAFolder = EfQueuedCustodyProcessor.FoldWaitsForAFolder(
                entity.CustodyState,
                entity.CustodyRootRemoteId,
                mergeAuthority!.Case.CustodyState,
                mergeAuthority.Case.CustodyRootRemoteId);
            context.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = mergeWorkId.Value,
                ImageIntake = entity,
                ImageIntakeId = entity.Id,
                CaseId = linkedCaseId,
                Kind = ExternalWorkKinds.MergeImageCaseCustody,
                OperationKey = $"image-case-custody-merge:{entity.Id:N}",
                State = "pending",
                AttemptCount = 0,
                DueAtUtc = foldWaitsForAFolder ? now.Add(ImageCustodyRetryPolicy.FolderWait) : now
            });
            var formalCaseReason =
                $"Image-initiated case {entity.ImageIntakeReference} merged into {caseReference}: {reason.Trim()}";
            if (mergeAuthority.Workflow is { } workflow)
            {
                // On the Case timeline, which reads the workflow events. The
                // merge is a system completion, so it advances the version a
                // member of staff's next save is checked against.
                var beforeCaseVersion = workflow.Version;
                mergeAuthority.CompleteSystemMutation();
                CaseMutationHistory.Add(
                    context,
                    workflow,
                    actor,
                    $"{operation}:formal-case",
                    formalCaseReason,
                    "image_initiated_case_merged",
                    fingerprint,
                    beforeCaseVersion,
                    workflow.Version,
                    JsonSerializer.Serialize(new { ImageIntakeId = entity.Id, entity.ImageIntakeReference, State = ToCode(ImageInitiatedCaseState.AwaitingInstruction) }),
                    JsonSerializer.Serialize(new { ImageIntakeId = entity.Id, entity.ImageIntakeReference, State = ToCode(targetState), CaseReference = caseReference }),
                    "image-intake-lifecycle/v1",
                    now);
            }
            else
            {
                context.CaseHistory.Add(new CaseHistoryEntity
                {
                    Id = Guid.NewGuid(),
                    CaseId = linkedCaseId,
                    EventType = "image_initiated_case_merged",
                    Actor = actor.SubjectId,
                    Reason = formalCaseReason,
                    OperationKey = $"{operation}:formal-case",
                    OccurredAtUtc = now,
                    BeforeVersion = null,
                    AfterVersion = 0
                });
            }
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        // A waiting fold is not handed back to publish: its claim would find
        // nothing due.
        return Map(entity) with { PendingExternalWorkId = foldWaitsForAFolder ? null : mergeWorkId };
    }

    public async Task<IReadOnlyList<ImageIntakeSummary>> ListAsync(
        bool? associated,
        ImageInitiatedCaseState? state,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ProjectAsync(
            NewestFirst(ListFilter(context, associated, state)),
            context,
            cancellationToken);
    }

    public async Task<IReadOnlyList<ImageIntakeSummary>> ListWindowAsync(
        bool? associated,
        ImageInitiatedCaseState? state,
        int skip,
        int take,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // The window is applied before the projection, so only its rows pay
        // for the per-row reads.
        return await ProjectAsync(
            NewestFirst(ListFilter(context, associated, state)).Skip(skip).Take(take),
            context,
            cancellationToken);
    }

    public async Task<int?> ListPositionAsync(
        bool? associated,
        ImageInitiatedCaseState? state,
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = ListFilter(context, associated, state);
        var createdAtUtc = await query
            .Where(item => item.Id == id)
            .Select(item => (DateTimeOffset?)item.CreatedAtUtc)
            .SingleOrDefaultAsync(cancellationToken);
        if (createdAtUtc is not { } created)
        {
            return null;
        }

        // The rows ahead of it in the NewestFirst order.
        return await query.CountAsync(
            item => item.CreatedAtUtc > created
                || (item.CreatedAtUtc == created && item.Id.CompareTo(id) > 0),
            cancellationToken);
    }

    /// <summary>
    /// The one owner of the <see cref="ListAsync"/> filter: lifecycle state and
    /// whether the record has a current Case.
    /// </summary>
    private static IQueryable<ImageIntakeEntity> ListFilter(
        PegasusDbContext context,
        bool? associated,
        ImageInitiatedCaseState? state)
    {
        IQueryable<ImageIntakeEntity> query = context.ImageIntakes.AsNoTracking();
        if (state is { } lifecycleState)
        {
            var code = ToCode(lifecycleState);
            query = query.Where(intake => intake.LifecycleState == code);
        }
        if (associated is { } wantsCase)
        {
            // The SQL form of CurrentCaseId: a staff association decides when
            // one exists (active names its Case, inactive names none);
            // otherwise an accepted Case link does.
            Expression<Func<ImageIntakeEntity, bool>> hasCase = intake =>
                context.IntakeManualAssociations.Any(association =>
                    association.IntakeReceiptId == intake.OriginReceiptId && association.IsActive)
                || (!context.IntakeManualAssociations.Any(association =>
                        association.IntakeReceiptId == intake.OriginReceiptId)
                    && context.CaseIntakeLinks.Any(link => link.IntakeReceiptId == intake.OriginReceiptId));
            query = query.Where(wantsCase
                ? hasCase
                : Expression.Lambda<Func<ImageIntakeEntity, bool>>(
                    Expression.Not(hasCase.Body),
                    hasCase.Parameters));
        }

        return query;
    }

    /// <summary>
    /// The one owner of the <see cref="ListAsync"/> order; the id breaks ties
    /// so a window boundary falls the same way on every read.
    /// </summary>
    private static IOrderedQueryable<ImageIntakeEntity> NewestFirst(IQueryable<ImageIntakeEntity> query) =>
        query.OrderByDescending(item => item.CreatedAtUtc).ThenByDescending(item => item.Id);

    public async Task<IReadOnlyList<ImageIntakeSummary>> ListPendingPairingAsync(
        int maximumItems,
        Guid? caseId,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var awaiting = ToCode(ImageInitiatedCaseState.AwaitingInstruction);
        var rows = await ProjectAsync(
            context.ImageIntakes.AsNoTracking()
                .Where(intake => intake.LifecycleState == awaiting
                    && !context.IntakeManualAssociations.Any(association =>
                        association.IntakeReceiptId == intake.OriginReceiptId && !association.IsActive))
                .OrderBy(intake => intake.CreatedAtUtc).ThenBy(intake => intake.Id),
            context, cancellationToken);
        if (rows.Count == 0)
        {
            // The sweep runs every minute and usually nothing is waiting:
            // that is one read, with no Case, lease, archive or association read.
            return [];
        }

        // An automatic target is chosen among the Cases whose registration
        // matches the read (SelectRegisteredTarget scopes and counts only the
        // matches it is given), so the Case read is bounded to the Cases the
        // waiting reads can match. The near-miss rule still decides each one.
        var eligible = await EfImageIntakeCaseCandidates
            .EligibleQuery(context, rows.Select(row => row.NormalizedVehicleRegistration))
            .ToArrayAsync(cancellationToken);
        // Only a staff link can name an archived Case (an automatic target is
        // never archived), so only the Cases the waiting records are linked to
        // can matter.
        var linkedCaseIds = rows.Where(row => row.AssociatedCaseId is not null)
            .Select(row => row.AssociatedCaseId!.Value).Distinct().ToArray();
        var archivedCases = linkedCaseIds.Length == 0
            ? []
            : await context.CaseWorkflows.AsNoTracking()
                .Where(workflow => workflow.ArchivedAtUtc != null && linkedCaseIds.Contains(workflow.CaseId))
                .Select(workflow => workflow.CaseId).ToArrayAsync(cancellationToken);

        // The established near-miss rule is not SQL-translatable. Evaluate
        // current eligibility before the bound, never permanently mark a
        // no-match row: a later Case or correction can make it actionable.
        // Manual associations are read for the waiting records' origin receipts
        // now, and for a record's image receipts once it has a target.
        var associations = new Dictionary<Guid, IntakeManualAssociationEntity>();
        await LoadAssociationsAsync(
            context, associations, rows.Select(row => row.OriginReceiptId), cancellationToken);
        var targeted = new List<(ImageIntakeSummary Intake, Guid Target, Guid? AutomaticTarget, bool StaffDecision)>();
        foreach (var intake in rows)
        {
            var matches = eligible.Where(candidate => VrmRegistrationMatching.IsMatch(
                intake.NormalizedVehicleRegistration, candidate.ConfirmedRegistration)).ToArray();
            var automaticTarget = ImageIntakeCasePairing.SelectRegisteredTarget(matches,
                intake.NormalizedVehicleRegistration, intake.PrincipalId, intake.GroupExpectedMemberCount,
                intake.Source, intake.RegisteredAtUtc, intake.DeclaredIncidentDate);
            var targetCaseId = automaticTarget?.CaseId;
            var staffDecision = false;
            if (intake.AssociatedCaseId is { } linkedCaseId)
            {
                staffDecision = associations.TryGetValue(intake.OriginReceiptId, out var association)
                    && association.ActorKind == nameof(ActorKind.Staff);
                if (staffDecision)
                {
                    // A staff link reaches every Case in any lifecycle state and
                    // every Triage Case (operator, 24 September 2026); only an
                    // archived Case is refused its merge.
                    targetCaseId = archivedCases.Contains(linkedCaseId) ? null : linkedCaseId;
                }
                else if (targetCaseId != linkedCaseId)
                {
                    targetCaseId = null;
                }
            }
            if (targetCaseId is { } target && (caseId is null || target == caseId))
            {
                targeted.Add((intake, target, automaticTarget?.CaseId, staffDecision));
            }
        }
        if (targeted.Count == 0)
        {
            return [];
        }

        // Only a lease on a target can hold a record back, so the lease read
        // covers the targets alone.
        var now = timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();
        var targetIds = targeted.Select(item => item.Target).Distinct().ToArray();
        var leasedCases = await context.CaseWorkflows.AsNoTracking()
            .Where(workflow => targetIds.Contains(workflow.CaseId) && workflow.EditLeaseExpiresAtUtc > now)
            .Select(workflow => workflow.CaseId)
            .ToArrayAsync(cancellationToken);
        var pending = new List<ImageIntakeSummary>();
        var unleased = targeted.Where(item => !leasedCases.Contains(item.Target)).ToArray();
        // Images are read in one batch per round, sized to the slots still
        // open, so a record the early stop would never reach is never read.
        for (var next = 0; next < unleased.Length && pending.Count < maximumItems;)
        {
            var round = unleased[next..Math.Min(unleased.Length, next + maximumItems - pending.Count)];
            next += round.Length;
            var imagesByIntake = await ListImagesAsync(
                round.Select(item => item.Intake.Id).ToArray(), cancellationToken);
            foreach (var (intake, target, automaticTargetId, staffDecision) in round)
            {
                var images = imagesByIntake.GetValueOrDefault(intake.Id) ?? [];
                await LoadAssociationsAsync(
                    context,
                    associations,
                    images.Select(image => image.ReceiptId).Where(receiptId => receiptId != intake.OriginReceiptId),
                    cancellationToken);
                if (images.Any(image => associations.TryGetValue(image.ReceiptId, out var association)
                        ? !association.IsActive || association.CaseId != target
                        : !staffDecision && automaticTargetId != target))
                {
                    continue;
                }
                // A manual group staff have started is theirs to finish; it waits
                // outside the bounded batch until every member is linked.
                var members = images.Select(image => image.ReceiptId).Prepend(intake.OriginReceiptId).Distinct()
                    .Select(memberId => associations.GetValueOrDefault(memberId)).ToArray();
                if (ImageIntakeCasePairing.AwaitsStaffCompletion(intake.Source,
                        members.Any(member => member?.ActorKind == nameof(ActorKind.Staff)),
                        members.All(member => member is { IsActive: true } && member.CaseId == target)))
                {
                    continue;
                }
                pending.Add(intake);
            }
        }
        return pending;
    }

    /// <summary>
    /// Adds the manual associations of the receipts not already in
    /// <paramref name="loaded"/>. A receipt with no association adds nothing.
    /// </summary>
    private static async Task LoadAssociationsAsync(
        PegasusDbContext context,
        Dictionary<Guid, IntakeManualAssociationEntity> loaded,
        IEnumerable<Guid> receiptIds,
        CancellationToken cancellationToken)
    {
        var missing = receiptIds.Where(receiptId => !loaded.ContainsKey(receiptId)).Distinct().ToArray();
        if (missing.Length == 0)
        {
            return;
        }

        var found = await context.IntakeManualAssociations.AsNoTracking()
            .Where(association => missing.Contains(association.IntakeReceiptId))
            .ToArrayAsync(cancellationToken);
        foreach (var association in found)
        {
            loaded[association.IntakeReceiptId] = association;
        }
    }

    public async Task<ImageIntakeDetail?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await GetDetailAsync(context, item => item.Id == id, cancellationToken);
    }

    public async Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.ImageIntakes.AsNoTracking()
            .AnyAsync(item => item.Id == id, cancellationToken);
    }

    public async Task<ImageIntakeDetail?> GetByReferenceAsync(
        string imageIntakeReference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(imageIntakeReference))
        {
            return null;
        }

        var reference = imageIntakeReference.Trim().ToUpperInvariant();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await GetDetailAsync(
            context,
            item => item.ImageIntakeReference == reference,
            cancellationToken);
    }

    public async Task<ImageIntakeDetail?> GetByOriginReceiptAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await FindForReceiptAsync(context, intakeReceiptId, cancellationToken);
        return entity is null
            ? null
            : await ToDetailAsync(context, entity, entity.Principal?.Code, cancellationToken);
    }

    public async Task<ImageIntakeRecord?> GetRecordByOriginReceiptAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await FindForReceiptAsync(context, intakeReceiptId, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    /// <summary>
    /// <see cref="GetByOriginReceiptAsync"/> for a set of receipts in one or
    /// two reads however many there are: the records whose origin is one of
    /// them, then, for the others, the group-stamped records their submission
    /// groups registered (the same rule as <see cref="FindForReceiptAsync"/>).
    /// Only the first asked receipt that reaches a record is read in full.
    /// </summary>
    public async Task<ImageIntakeOriginRecords> GetByOriginReceiptsAsync(
        IReadOnlyList<Guid> intakeReceiptIds,
        CancellationToken cancellationToken)
    {
        var wanted = intakeReceiptIds.Distinct().ToArray();
        if (wanted.Length == 0)
        {
            return new(new HashSet<Guid>(), null);
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var found = new Dictionary<Guid, (ImageIntakeEntity Intake, string? PrincipalCode)>();
        var origins = await context.ImageIntakes
            .AsNoTracking()
            .Where(item => wanted.Contains(item.OriginReceiptId))
            .Select(intake => new
            {
                ReceiptId = intake.OriginReceiptId,
                Intake = intake,
                PrincipalCode = intake.Principal != null ? intake.Principal.Code : null
            })
            .ToArrayAsync(cancellationToken);
        foreach (var row in origins)
        {
            found[row.ReceiptId] = (row.Intake, row.PrincipalCode);
        }

        var remaining = wanted.Where(receiptId => !found.ContainsKey(receiptId)).ToArray();
        if (remaining.Length > 0)
        {
            var grouped = await (
                from evaluation in context.IntakeEvaluations.AsNoTracking()
                where remaining.Contains(evaluation.ProcessedReceiptId)
                    && context.IntakeMutationHistory.Any(history =>
                        history.IntakeReceiptId == evaluation.ProcessedReceiptId
                        && (history.EventType == "image_intake_registered"
                            || history.EventType == "image_intake_registration_reasserted"))
                join member in context.IntakeSubmissionGroupMembers.AsNoTracking()
                    on evaluation.StagedReceiptId equals member.StagedReceiptId
                join intake in context.ImageIntakes.AsNoTracking()
                    on (Guid?)member.GroupId equals intake.SubmissionGroupId
                select new
                {
                    ReceiptId = evaluation.ProcessedReceiptId,
                    Intake = intake,
                    PrincipalCode = intake.Principal != null ? intake.Principal.Code : null
                })
                .ToArrayAsync(cancellationToken);
            foreach (var row in grouped)
            {
                found.TryAdd(row.ReceiptId, (row.Intake, row.PrincipalCode));
            }
        }

        var firstReceiptId = wanted.FirstOrDefault(found.ContainsKey);
        ImageIntakeDetail? first = null;
        if (found.TryGetValue(firstReceiptId, out var firstRecord))
        {
            first = await ToDetailAsync(context, firstRecord.Intake, firstRecord.PrincipalCode, cancellationToken);
        }

        return new(found.Keys.ToHashSet(), first);
    }

    /// <summary>
    /// Resolves the ImageIntake a receipt belongs to: its own origin
    /// registration, or — when the receipt is a member of a submission group
    /// registered as one unit — the group's single registration, reached
    /// through the durable membership itself (the receipt's evaluations name
    /// its staged receipt, the staged receipt names its group member row,
    /// and the group id names the group-stamped intake).
    /// </summary>
    internal static async Task<ImageIntakeEntity?> FindForReceiptAsync(
        PegasusDbContext context,
        Guid intakeReceiptId,
        CancellationToken cancellationToken)
    {
        var entity = await context.ImageIntakes
            .AsNoTracking()
            .Include(item => item.Principal)
            .SingleOrDefaultAsync(
                item => item.OriginReceiptId == intakeReceiptId,
                cancellationToken);
        if (entity is not null)
        {
            return entity;
        }

        return await (
            from evaluation in context.IntakeEvaluations.AsNoTracking()
            where evaluation.ProcessedReceiptId == intakeReceiptId
                && context.IntakeMutationHistory.Any(history =>
                    history.IntakeReceiptId == intakeReceiptId
                    && (history.EventType == "image_intake_registered"
                        || history.EventType == "image_intake_registration_reasserted"))
            join member in context.IntakeSubmissionGroupMembers.AsNoTracking()
                on evaluation.StagedReceiptId equals member.StagedReceiptId
            join intake in context.ImageIntakes.AsNoTracking().Include(item => item.Principal)
                on (Guid?)member.GroupId equals intake.SubmissionGroupId
            select intake)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Finds the registration a late group member must join. The initial group
    /// registration can commit while this member's evaluation is not yet
    /// recorded, so it cannot have an <c>image_intake_registered</c> history
    /// row of its own yet. This helper is deliberately used only while
    /// re-asserting an automation-eligible member's registered decision.
    /// </summary>
    private static Task<ImageIntakeEntity?> FindRegisteredGroupForMemberAsync(
        PegasusDbContext context,
        Guid intakeReceiptId,
        CancellationToken cancellationToken) =>
        (
            from evaluation in context.IntakeEvaluations.AsNoTracking()
            where evaluation.ProcessedReceiptId == intakeReceiptId
            join member in context.IntakeSubmissionGroupMembers.AsNoTracking()
                on evaluation.StagedReceiptId equals member.StagedReceiptId
            join intake in context.ImageIntakes.AsNoTracking().Include(item => item.Principal)
                on (Guid?)member.GroupId equals intake.SubmissionGroupId
            select intake)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<ImageIntakeSummary>> ListForCaseAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await ProjectAsync(
            context.ImageIntakes.AsNoTracking().Where(intake =>
                context.IntakeManualAssociations.Any(association =>
                    association.IntakeReceiptId == intake.OriginReceiptId
                    && association.IsActive && association.CaseId == caseId)
                || (!context.IntakeManualAssociations.Any(association =>
                        association.IntakeReceiptId == intake.OriginReceiptId)
                    && context.CaseIntakeLinks.Any(link =>
                        link.IntakeReceiptId == intake.OriginReceiptId && link.CaseId == caseId))),
            context,
            cancellationToken);
        return rows;
    }

    public async Task<IReadOnlyList<ImageIntakeImage>> ListImagesAsync(
        Guid imageIntakeId,
        CancellationToken cancellationToken)
    {
        var images = await ListImagesAsync([imageIntakeId], cancellationToken);
        return images.TryGetValue(imageIntakeId, out var found) ? found : [];
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>> ListImagesAsync(
        IReadOnlyCollection<Guid> imageIntakeIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(imageIntakeIds);
        var result = new Dictionary<Guid, IReadOnlyList<ImageIntakeImage>>();
        if (imageIntakeIds.Count == 0)
        {
            return result;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        foreach (var ids in imageIntakeIds.Distinct().Chunk(200))
        {
            var intakes = await context.ImageIntakes.AsNoTracking()
                .Where(item => ids.Contains(item.Id))
                .Select(item => new { item.Id, item.OriginReceiptId, item.SubmissionGroupId })
                .ToArrayAsync(cancellationToken);
            var groupIds = intakes.Where(item => item.SubmissionGroupId.HasValue)
                .Select(item => item.SubmissionGroupId!.Value).Distinct().ToArray();
            var groups = await ResolveGroupMemberReceiptsAsync(context, groupIds, true, cancellationToken);
            var receipts = intakes.ToDictionary(item => item.Id, item => OrderedImageReceiptIds(
                item.OriginReceiptId,
                item.SubmissionGroupId is { } groupId && groups.TryGetValue(groupId, out var members)
                    ? members.Select(member => member.ProcessedReceiptId) : []));
            var assetsByReceipt = new Dictionary<Guid, IReadOnlyList<IntakeAssetRecord>>();
            var preparations = new Dictionary<Guid, PreCaseImagePreparation>();
            foreach (var receiptIds in receipts.Values.SelectMany(value => value).Distinct().Chunk(200))
            {
                // The crop and rotation recorded on each asset come back in the
                // same read (a left join on the asset's key), so the tile's
                // address can name what the tile route will draw at no extra
                // round trip.
                var rows = await (
                    from asset in context.IntakeAssets.AsNoTracking()
                    where receiptIds.Contains(asset.IntakeReceiptId)
                    join recorded in context.Set<IntakeAssetPreparationEntity>().AsNoTracking()
                        on asset.Id equals recorded.IntakeAssetId into recordedPreparations
                    from recorded in recordedPreparations.DefaultIfEmpty()
                    select new { Asset = asset, Recorded = recorded })
                    .ToArrayAsync(cancellationToken);
                foreach (var row in rows.Where(row => row.Recorded is not null))
                {
                    preparations[row.Asset.Id] =
                        EfPreCaseImagePreparationStore.Map(row.Asset.Id, row.Recorded, []);
                }
                foreach (var receiptAssets in rows.GroupBy(row => row.Asset.IntakeReceiptId))
                {
                    assetsByReceipt.Add(
                        receiptAssets.Key,
                        receiptAssets.Select(row => EfIntakeReceiptStore.MapAsset(row.Asset)).ToArray());
                }
            }
            foreach (var intake in intakes)
            {
                result.Add(
                    intake.Id,
                    receipts[intake.Id]
                        .Where(assetsByReceipt.ContainsKey)
                        .SelectMany(receiptId => InstructionEvidenceImages
                            .Select(assetsByReceipt[receiptId])
                            .Select(asset => ToImage(receiptId, asset, preparations.GetValueOrDefault(asset.Id))))
                        .ToArray());
            }
        }
        return result;
    }

    internal static async Task<IReadOnlyList<ImageIntakeImage>> ListImagesAsync(
        PegasusDbContext context,
        Guid originReceiptId,
        Guid? submissionGroupId,
        CancellationToken cancellationToken) =>
        [.. (await ListPhotographsAsync(context, originReceiptId, submissionGroupId, cancellationToken))
            .Select(photograph => ToImage(photograph.ReceiptId, photograph.Asset))];

    /// <summary>
    /// The photographs a record shows, in stored order, each with its retained
    /// asset: what the record's page lists and what its merge files on the Case.
    /// </summary>
    internal static async Task<IReadOnlyList<(Guid ReceiptId, IntakeAssetRecord Asset)>> ListPhotographsAsync(
        PegasusDbContext context,
        Guid originReceiptId,
        Guid? submissionGroupId,
        CancellationToken cancellationToken)
    {
        var receiptIds = await ResolveOrderedImageReceiptIdsAsync(
            context,
            originReceiptId,
            submissionGroupId,
            cancellationToken);
        // Durable membership and recorded registration, not a mutable queue
        // decision, define the images: never-registered mixed-batch siblings
        // are excluded, but reversal cannot hide a member from merge guards.
        // The Core selection applies after this bounded receipt query
        // because it owns source/attachment/embedded-image eligibility.
        var rows = await context.IntakeAssets
            .AsNoTracking()
            .Where(asset => receiptIds.Contains(asset.IntakeReceiptId))
            .ToArrayAsync(cancellationToken);
        var byReceipt = rows.GroupBy(row => row.IntakeReceiptId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<IntakeAssetRecord>)group
                    .Select(EfIntakeReceiptStore.MapAsset).ToArray());
        var photographs = new List<(Guid ReceiptId, IntakeAssetRecord Asset)>(rows.Length);
        foreach (var receiptId in receiptIds)
        {
            if (byReceipt.TryGetValue(receiptId, out var assets))
            {
                photographs.AddRange(InstructionEvidenceImages
                    .Select(assets)
                    .Select(asset => (receiptId, asset)));
            }
        }
        return photographs;
    }

    private static bool IsImageAutomationEligible(
        IntakeReceiptEntity receipt,
        Guid? acceptedCaseId) =>
        ImageIntakeLifecycleRules.IsImageAutomationEligible(
            EfIntakeReceiptStore.Map(receipt, isDuplicate: false, acceptedCaseId: acceptedCaseId));

    private static ImageIntakeImage ToImage(
        Guid receiptId,
        IntakeAssetRecord asset,
        PreCaseImagePreparation? preparation = null) =>
        new(receiptId, asset.FileName, asset.MediaType, asset.CustodyState)
        {
            AssetId = asset.Id,
            ContentHash = asset.ContentHash,
            Preparation = preparation
        };

    public async Task<IReadOnlyList<ImageIntakeSummary>> SearchByRegistrationAsync(
        string normalizedVehicleRegistration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(normalizedVehicleRegistration))
        {
            return [];
        }

        var vrm = normalizedVehicleRegistration.Trim().ToUpperInvariant();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ProjectAsync(
            context.ImageIntakes
                .AsNoTracking()
                .Where(item => item.NormalizedVehicleRegistration == vrm)
                .OrderByDescending(item => item.CreatedAtUtc),
            context,
            cancellationToken);
    }

    /// <summary>
    /// The principal code comes out of the same read as a LEFT JOIN through the
    /// navigation rather than a follow-up lookup, so a detail read stays one
    /// round trip whether or not a principal is recorded.
    /// </summary>
    private static async Task<ImageIntakeDetail?> GetDetailAsync(
        PegasusDbContext context,
        System.Linq.Expressions.Expression<Func<ImageIntakeEntity, bool>> predicate,
        CancellationToken cancellationToken)
    {
        var row = await context.ImageIntakes
            .AsNoTracking()
            .Where(predicate)
            .Select(intake => new
            {
                Intake = intake,
                PrincipalCode = intake.Principal != null ? intake.Principal.Code : null
            })
            .SingleOrDefaultAsync(cancellationToken);
        return row is null
            ? null
            : await ToDetailAsync(context, row.Intake, row.PrincipalCode, cancellationToken);
    }

    private static async Task<ImageIntakeDetail> ToDetailAsync(
        PegasusDbContext context,
        ImageIntakeEntity entity,
        string? principalCode,
        CancellationToken cancellationToken)
    {
        var association = await AssociationAsync(context, entity.OriginReceiptId, cancellationToken);
        var group = await GroupFactsAsync(context, entity.SubmissionGroupId, cancellationToken);
        return new ImageIntakeDetail(
            Map(entity),
            entity.CreatedAtUtc,
            association?.CaseId,
            association?.CaseReference,
            ParseCustodyState(entity.CustodyState),
            principalCode,
            group.ExpectedMemberCount,
            association?.CaseVersion,
            group.DeclaredIncidentDate);
    }

    /// <summary>
    /// What pairing reads from a record's group in one read: its expected
    /// member count, and the accident date a photo link's sender typed.
    /// A record with no group is a lone image with no date.
    /// </summary>
    internal static async Task<(int ExpectedMemberCount, DateOnly? DeclaredIncidentDate)> GroupFactsAsync(
        PegasusDbContext context, Guid? groupId, CancellationToken cancellationToken)
    {
        if (groupId is null)
        {
            return (1, null);
        }

        var facts = await context.IntakeSubmissionGroups.AsNoTracking()
            .Where(group => group.Id == groupId)
            .Select(group => new { group.ExpectedMemberCount, group.DeclaredIncidentDate })
            .SingleAsync(cancellationToken);
        return (facts.ExpectedMemberCount, facts.DeclaredIncidentDate);
    }

    private static async Task<IReadOnlyList<ImageIntakeSummary>> ProjectAsync(
        IQueryable<ImageIntakeEntity> query,
        PegasusDbContext context,
        CancellationToken cancellationToken)
    {
        var rows = await query
            .Select(intake => new
            {
                intake.Id,
                intake.OriginReceiptId,
                intake.ImageIntakeReference,
                intake.NormalizedVehicleRegistration,
                intake.CreatedAtUtc,
                intake.SourceChannel,
                intake.CustodyState,
                intake.MergedIntoCaseId,
                intake.LifecycleState,
                intake.ClosureReason,
                intake.PrincipalId,
                intake.SubmissionGroupId,
                GroupExpectedMemberCount = context.IntakeSubmissionGroups
                    .Where(group => group.Id == intake.SubmissionGroupId)
                    .Select(group => (int?)group.ExpectedMemberCount).FirstOrDefault() ?? 1,
                DeclaredIncidentDate = context.IntakeSubmissionGroups
                    .Where(group => group.Id == intake.SubmissionGroupId)
                    .Select(group => group.DeclaredIncidentDate).FirstOrDefault(),
                // The one set-based projection carries the principal code as a
                // LEFT JOIN: no per-row read, so the queue's read count does not
                // grow with the number of rows.
                PrincipalCode = intake.Principal != null ? intake.Principal.Code : null,
                Association = context.IntakeManualAssociations
                    .Where(association => association.IntakeReceiptId == intake.OriginReceiptId)
                    .Select(association => new { association.IsActive, association.CaseId })
                    .FirstOrDefault(),
                AcceptedCaseId = context.CaseIntakeLinks
                    .Where(link => link.IntakeReceiptId == intake.OriginReceiptId)
                    .Select(link => (Guid?)link.CaseId)
                    .FirstOrDefault()
            })
            .ToArrayAsync(cancellationToken);
        var groupIds = rows.Where(row => row.SubmissionGroupId.HasValue)
            .Select(row => row.SubmissionGroupId!.Value).Distinct().ToArray();
        var groupMembers = await ResolveGroupMemberReceiptsAsync(context, groupIds, true, cancellationToken);
        var receiptIdsByIntake = rows.ToDictionary(
            row => row.Id,
            row => OrderedImageReceiptIds(
                row.OriginReceiptId,
                row.SubmissionGroupId is { } groupId && groupMembers.TryGetValue(groupId, out var members)
                    ? members.Select(member => member.ProcessedReceiptId)
                    : []));
        var allReceiptIds = receiptIdsByIntake.Values.SelectMany(value => value).Distinct().ToArray();
        var selectedByReceipt = allReceiptIds.Length == 0
            ? new Dictionary<Guid, int>()
            : (await context.IntakeAssets.AsNoTracking()
                    .Where(asset => allReceiptIds.Contains(asset.IntakeReceiptId))
                    // Only the columns InstructionEvidenceImages.Select reads.
                    .Select(asset => new
                    {
                        asset.IntakeReceiptId,
                        asset.Id,
                        asset.FileName,
                        asset.MediaType,
                        asset.Kind,
                        asset.Disposition,
                        asset.ContentLength,
                        asset.ContentHash
                    })
                    .ToArrayAsync(cancellationToken))
                .GroupBy(asset => asset.IntakeReceiptId)
                .ToDictionary(
                    group => group.Key,
                    group => InstructionEvidenceImages.Select(group.Select(asset => new IntakeAssetRecord(
                        asset.Id,
                        string.Empty,
                        asset.FileName,
                        asset.MediaType,
                        EfIntakeReceiptStore.ParseAssetKind(asset.Kind),
                        EfIntakeReceiptStore.ParseAssetDisposition(asset.Disposition),
                        asset.ContentLength,
                        asset.ContentHash,
                        string.Empty,
                        null,
                        null,
                        null,
                        null))).Count);
        var imageCounts = receiptIdsByIntake.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Sum(receiptId => selectedByReceipt.GetValueOrDefault(receiptId)));
        var associatedCaseIds = rows
            .Select(row => CurrentCaseId(
                row.Association?.IsActive,
                row.Association?.CaseId,
                row.AcceptedCaseId))
            .Where(caseId => caseId is not null)
            .Select(caseId => caseId!.Value)
            .Distinct()
            .ToArray();
        var references = associatedCaseIds.Length == 0
            ? []
            : await context.Cases
                .AsNoTracking()
                .Where(caseEntity => associatedCaseIds.Contains(caseEntity.Id))
                .ToDictionaryAsync(
                    caseEntity => caseEntity.Id,
                    caseEntity => caseEntity.Reference,
                    cancellationToken);
        return rows
            .Select(row =>
            {
                var caseId = CurrentCaseId(
                    row.Association?.IsActive,
                    row.Association?.CaseId,
                    row.AcceptedCaseId);
                return new ImageIntakeSummary(
                    row.Id,
                    row.OriginReceiptId,
                    row.ImageIntakeReference,
                    row.NormalizedVehicleRegistration,
                    caseId,
                    caseId is { } id && references.TryGetValue(id, out var reference)
                        ? reference
                        : null,
                    row.CreatedAtUtc,
                    ParseCustodyState(row.CustodyState),
                    ParseState(row.LifecycleState),
                    row.ClosureReason,
                    imageCounts[row.Id],
                    ParseChannel(row.SourceChannel),
                    row.PrincipalCode,
                    row.PrincipalId,
                    row.GroupExpectedMemberCount,
                    // The fold files them on the Case the record merged into,
                    // which after a reversal may not be the Case it is
                    // associated with now.
                    row.CustodyState == ImageCustodyStates.Merged && row.MergedIntoCaseId == caseId,
                    row.DeclaredIncidentDate);
            })
            .ToArray();
    }

    private static async Task<(Guid CaseId, string CaseReference, long CaseVersion)?> AssociationAsync(
        PegasusDbContext context,
        Guid originReceiptId,
        CancellationToken cancellationToken)
    {
        var association = await context.IntakeManualAssociations
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == originReceiptId)
            .Select(item => new { item.IsActive, item.CaseId })
            .SingleOrDefaultAsync(cancellationToken);
        var acceptedCaseId = await context.CaseIntakeLinks
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == originReceiptId)
            .Select(item => (Guid?)item.CaseId)
            .SingleOrDefaultAsync(cancellationToken);
        var caseId = CurrentCaseId(association?.IsActive, association?.CaseId, acceptedCaseId);
        if (caseId is null)
        {
            return null;
        }

        var reference = await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId.Value)
            .Select(item => item.Reference)
            .SingleAsync(cancellationToken);
        // A Triage Case is linked to as every Case is; its version is its Triage's.
        var version = await CaseMutationGuard.ReadVersionAsync(context, caseId.Value, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{caseId.Value}' does not exist.");
        return (caseId.Value, reference, version);
    }

    /// <summary>
    /// Mirrors <c>IntakeReceipt.CurrentCaseId</c>: once any manual association
    /// exists it owns the current link (active → its case, reversed → none);
    /// otherwise an accepted origin link applies.
    /// </summary>
    private static Guid? CurrentCaseId(bool? manualIsActive, Guid? manualCaseId, Guid? acceptedCaseId) =>
        manualIsActive is null
            ? acceptedCaseId
            : manualIsActive.Value
                ? manualCaseId
                : null;

    private static ImageCustodyState? ParseCustodyState(string? state) => state switch
    {
        null => null,
        ImageCustodyStates.Pending => ImageCustodyState.Pending,
        ImageCustodyStates.Confirmed => ImageCustodyState.Confirmed,
        ImageCustodyStates.Merged => ImageCustodyState.Merged,
        ImageCustodyStates.Failed => ImageCustodyState.Failed,
        _ => throw new InvalidOperationException($"Unknown image custody state '{state}'.")
    };

    private static void EnsureRegisterReplay(ImageIntakeEntity entity, RegisterImageIntakeRequest request)
    {
        var vrm = request.NormalizedVehicleRegistration.Trim().ToUpperInvariant();
        var fingerprint = RegisterFingerprint(request, vrm);
        if (entity.OriginReceiptId != request.Origin.ReceiptId
            || !FingerprintEquals(entity.RequestFingerprint, fingerprint))
        {
            throw new ImageIntakeOperationConflictException(
                request.Origin.ReceiptId,
                request.OperationKey.Trim());
        }
    }

    private static bool FingerprintEquals(string retained, string supplied)
    {
        var left = Encoding.UTF8.GetBytes(retained);
        var right = Encoding.UTF8.GetBytes(supplied);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static string RegisterFingerprint(RegisterImageIntakeRequest request, string vrm) =>
        Hash(string.Join(
            '|',
            "image_intake_register",
            request.Origin.ReceiptId.ToString("N"),
            ToChannelCode(request.Origin.SourceIdentity.Channel),
            request.Origin.SourceIdentity.ExternalReceiptToken.Trim(),
            request.Origin.SourceHash.ToLowerInvariant(),
            request.Origin.EvaluationRevisionId.ToString("N"),
            vrm,
            request.Actor.Kind.ToString(),
            request.Actor.SubjectId,
            request.Reason.Trim())
            // Appended only when a group is present so every fingerprint
            // recorded before group registration existed stays replayable.
            + (request.SubmissionGroupId is { } groupId ? $"|group:{groupId:N}" : string.Empty));

    /// <summary>
    /// Mirrors <see cref="RegisterFingerprint"/> for a lifecycle transition: a
    /// replayed operation key must carry the exact same command, or it is a
    /// conflicting reuse rather than a retry.
    /// </summary>
    private static string TransitionFingerprint(
        Guid imageIntakeId,
        string eventType,
        ActionActor actor,
        string reason,
        Guid? caseId,
        long? expectedStaffOriginAssociationVersion) =>
        Hash(string.Join(
            '|',
            "image_intake_transition",
            imageIntakeId.ToString("N"),
            eventType,
            actor.Kind.ToString(),
            actor.SubjectId,
            reason.Trim(),
            caseId?.ToString("N") ?? string.Empty)
            + (expectedStaffOriginAssociationVersion is { } version
                ? $"|staff-origin:{version.ToString(CultureInfo.InvariantCulture)}" : string.Empty));

    private static string Snapshot(IntakeReceiptEntity receipt) => JsonSerializer.Serialize(new
    {
        receipt.Id,
        receipt.Decision,
        receipt.DecisionReason,
        receipt.Version
    });

    private static string Hash(string material) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));

    private static string ToChannelCode(IntakeSourceChannel channel) => channel switch
    {
        IntakeSourceChannel.ManualUpload => "manual_upload",
        IntakeSourceChannel.Mailbox => "mailbox",
        IntakeSourceChannel.PrincipalApi => "principal_api",
        IntakeSourceChannel.PhotoCapture => "photo_capture",
        IntakeSourceChannel.WhatsApp => "whatsapp",
        _ => throw new InvalidOperationException($"Unknown intake source channel value '{(int)channel}'.")
    };

    internal static IntakeSourceChannel ParseChannel(string value) => value switch
    {
        "manual_upload" => IntakeSourceChannel.ManualUpload,
        "mailbox" => IntakeSourceChannel.Mailbox,
        "principal_api" => IntakeSourceChannel.PrincipalApi,
        "photo_capture" => IntakeSourceChannel.PhotoCapture,
        "whatsapp" => IntakeSourceChannel.WhatsApp,
        _ => throw new InvalidDataException($"Unknown intake source channel code '{value}'.")
    };

    /// <summary>
    /// Reused by <c>EfDashboardQueries</c> so the Not ready count agrees with
    /// this store's own definition of "image-initiated, awaiting
    /// instruction" instead of duplicating the state-code literal.
    /// </summary>
    internal static string ToCode(ImageInitiatedCaseState state) => state switch
    {
        ImageInitiatedCaseState.AwaitingInstruction => "awaiting_instruction",
        ImageInitiatedCaseState.MergedIntoInstructionCase => "merged_into_instruction_case",
        ImageInitiatedCaseState.StaffClosed => "staff_closed",
        _ => throw new InvalidDataException($"Unknown Image-initiated state '{state}'.")
    };

    internal static ImageInitiatedCaseState ParseState(string state) => state switch
    {
        "awaiting_instruction" => ImageInitiatedCaseState.AwaitingInstruction,
        "merged_into_instruction_case" => ImageInitiatedCaseState.MergedIntoInstructionCase,
        "staff_closed" => ImageInitiatedCaseState.StaffClosed,
        _ => throw new InvalidDataException($"Unknown Image-initiated state '{state}'.")
    };

    private static ImageIntakeLifecycleEvent Map(ImageIntakeLifecycleEventEntity entity) => new(
        entity.Id,
        entity.ImageIntakeId,
        entity.EventType,
        ParseActor(entity.ActorKind, entity.ActorSubjectId, entity.ActorRolesJson),
        entity.OccurredAtUtc,
        entity.Reason,
        entity.OperationKey,
        entity.BeforeVersion,
        entity.AfterVersion,
        entity.CaseId,
        entity.CaseReference);

    private static ActionActor ParseActor(string kind, string subjectId, string rolesJson)
    {
        var actorKind = Enum.Parse<ActorKind>(kind, ignoreCase: false);
        return actorKind switch
        {
            ActorKind.Staff => ActionActor.Staff(
                Guid.Parse(subjectId),
                JsonSerializer.Deserialize<StaffRole[]>(rolesJson) ?? []),
            ActorKind.SystemWorker => ActionActor.SystemWorker(subjectId),
            ActorKind.Automation => ActionActor.Automation(subjectId),
            _ => throw new InvalidDataException($"Unknown actor kind '{kind}'.")
        };
    }

    private static ImageIntakeRecord Map(ImageIntakeEntity entity) => new(
        entity.Id,
        new ImageIntakeOrigin(
            entity.OriginReceiptId,
            new IntakeSourceIdentity(ParseChannel(entity.SourceChannel), entity.ExternalReceiptToken),
            entity.SourceHash,
            entity.EvaluationRevisionId),
        entity.NormalizedVehicleRegistration,
        entity.ImageIntakeReference,
        ParseState(entity.LifecycleState),
        entity.MergedIntoCaseId,
        entity.MergedIntoCaseReference,
        entity.ClosureReason,
        entity.ClosedAtUtc,
        entity.LifecycleVersion,
        entity.SubmissionGroupId,
        PrincipalId: entity.PrincipalId);
}

public sealed class EfImageIntakeOriginResolver(
    IDbContextFactory<PegasusDbContext> contextFactory) : IImageIntakeOriginResolver
{
    public async Task<ImageIntakeOrigin?> ResolveOriginAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken)
    {
        if (intakeReceiptId == Guid.Empty)
        {
            return null;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var receipt = await context.IntakeReceipts
            .AsNoTracking()
            .Where(item => item.Id == intakeReceiptId)
            .Select(item => new { item.SourceChannel, item.ExternalReceiptToken, item.SourceHash })
            .SingleOrDefaultAsync(cancellationToken);
        if (receipt is null)
        {
            return null;
        }

        var evaluationRevisionId = await context.IntakeEvaluations
            .AsNoTracking()
            .Where(item => item.ProcessedReceiptId == intakeReceiptId)
            .OrderByDescending(item => item.Revision)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (evaluationRevisionId is null)
        {
            return null;
        }

        var channel = receipt.SourceChannel switch
        {
            "manual_upload" => IntakeSourceChannel.ManualUpload,
            "mailbox" => IntakeSourceChannel.Mailbox,
            "principal_api" => IntakeSourceChannel.PrincipalApi,
        "photo_capture" => IntakeSourceChannel.PhotoCapture,
            "whatsapp" => IntakeSourceChannel.WhatsApp,
            _ => throw new InvalidDataException(
                $"Unknown intake source channel code '{receipt.SourceChannel}'.")
        };
        return new ImageIntakeOrigin(
            intakeReceiptId,
            new IntakeSourceIdentity(channel, receipt.ExternalReceiptToken),
            receipt.SourceHash,
            evaluationRevisionId.Value);
    }
}

public sealed class EfImageIntakeCaseCandidates(
    IDbContextFactory<PegasusDbContext> contextFactory) : IImageIntakeCaseCandidates
{
    internal static readonly string[] EligibleStates = Enum.GetValues<CaseLifecycleState>()
        .Where(state => CaseAssociationEligibility.IsFormalCaseEligible(state, false))
        .Select(state => state.ToString())
        .ToArray();

    /// <summary>The Triage states that take vehicle images automatically, as stored.</summary>
    private static readonly string[] EligibleTriageStates = Enum.GetValues<TriageState>()
        .Where(state => CaseAssociationEligibility.IsTriageCaseEligible(state, linkedToInstructionCase: false))
        .Select(state => EfTriageStore.ToCode(state))
        .ToArray();

    private const string LikeEscape = "\\";

    internal static IQueryable<ImageIntakeCaseCandidate> EligibleQuery(PegasusDbContext context) =>
        Project(EligibleCases(context));

    /// <summary>
    /// The eligible Cases whose registration one of <paramref name="reads"/>
    /// can match. Each read's candidate forms are sent as LIKE patterns: the
    /// form itself, and the form with one '_' at every position. The database
    /// ignores case, so the patterns can keep a Case the match rule refuses,
    /// and never leave out one it accepts. The caller still applies
    /// <see cref="VrmRegistrationMatching.IsMatch"/> to every Case it reads.
    /// </summary>
    internal static IQueryable<ImageIntakeCaseCandidate> EligibleQuery(
        PegasusDbContext context,
        IEnumerable<string> reads)
    {
        var patterns = RegistrationPatterns(reads);
        // One JSON parameter rather than one parameter a pattern: a busy
        // estate's patterns must never reach the 2,100-parameter limit.
        return Project(EligibleCases(context).Where(item => EF.Parameter(patterns)
            .Any(pattern => EF.Functions.Like(item.Registration, pattern, LikeEscape))));
    }

    internal static string[] RegistrationPatterns(IEnumerable<string> reads)
    {
        ArgumentNullException.ThrowIfNull(reads);
        var patterns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var form in reads.Distinct(StringComparer.Ordinal).SelectMany(VrmRegistrationMatching.CandidateForms))
        {
            var characters = form.Select(EscapeLike).ToArray();
            patterns.Add(string.Concat(characters));
            for (var position = 0; position <= characters.Length; position++)
            {
                patterns.Add(string.Concat(characters[..position]) + "_" + string.Concat(characters[position..]));
            }
        }
        return [.. patterns];
    }

    private static string EscapeLike(char character)
    {
        var text = character.ToString(CultureInfo.InvariantCulture);
        return character is '%' or '_' or '[' or '\\' ? LikeEscape + text : text;
    }

    private static IQueryable<EligibleCase> EligibleCases(PegasusDbContext context) =>
        (from workflow in context.CaseWorkflows.AsNoTracking()
        join caseEntity in context.Cases.AsNoTracking() on workflow.CaseId equals caseEntity.Id
        join principal in context.Principals.AsNoTracking() on caseEntity.PrincipalId equals principal.Id
        join index in context.CaseMatchIndex.AsNoTracking() on caseEntity.Id equals index.CaseId into indices
        from index in indices.DefaultIfEmpty()
        where EligibleStates.Contains(workflow.State)
            && workflow.ReportSentEvidenceId == null
            && workflow.ArchivedAtUtc == null
        select new EligibleCase
        {
            CaseId = caseEntity.Id,
            Reference = caseEntity.Reference,
            Version = workflow.Version,
            Registration = index == null ? string.Empty : index.NormalizedVrm ?? string.Empty,
            CreatedAtUtc = caseEntity.CreatedAtUtc,
            PrincipalId = caseEntity.PrincipalId,
            PrincipalCode = principal.Code,
            IsTriage = false,
            IncidentDate = index == null ? null : index.IncidentDate
        })
        // An open Triage Case not yet linked to its instruction Case takes
        // vehicle images too; it has no workflow or match index, so its own
        // accepted registration and Triage version stand in.
        .Concat(
            from triage in context.Triage.AsNoTracking()
            join caseEntity in context.Cases.AsNoTracking() on triage.CaseId equals caseEntity.Id
            join principal in context.Principals.AsNoTracking() on caseEntity.PrincipalId equals principal.Id
            // A Triage Case has no match-index row; the outer join keeps the
            // incident date a column on both sides of the concatenation.
            join triageIndex in context.CaseMatchIndex.AsNoTracking() on caseEntity.Id equals triageIndex.CaseId into triageIndices
            from triageIndex in triageIndices.DefaultIfEmpty()
            where EligibleTriageStates.Contains(triage.State)
                && triage.LinkedInstructionCaseId == null
            select new EligibleCase
            {
                CaseId = caseEntity.Id,
                Reference = caseEntity.Reference,
                Version = triage.Version,
                Registration = triage.NormalizedVehicleRegistration,
                CreatedAtUtc = caseEntity.CreatedAtUtc,
                PrincipalId = caseEntity.PrincipalId,
                PrincipalCode = principal.Code,
                IsTriage = true,
                IncidentDate = triageIndex == null ? null : triageIndex.IncidentDate
            });

    private static IQueryable<ImageIntakeCaseCandidate> Project(IQueryable<EligibleCase> cases) =>
        cases.OrderBy(item => item.Reference)
            .Select(item => new ImageIntakeCaseCandidate(
                item.CaseId, item.Reference, item.Version, item.Registration, item.CreatedAtUtc,
                item.PrincipalId, item.PrincipalCode, item.IsTriage, item.IncidentDate));

    private sealed class EligibleCase
    {
        public Guid CaseId { get; init; }
        public required string Reference { get; init; }
        public long Version { get; init; }
        public required string Registration { get; init; }
        public DateTimeOffset CreatedAtUtc { get; init; }
        public Guid PrincipalId { get; init; }
        public required string PrincipalCode { get; init; }
        public bool IsTriage { get; init; }
        public DateOnly? IncidentDate { get; init; }
    }

    internal static async Task<IReadOnlyList<ImageIntakeCaseCandidate>> FindEligibleByRegistrationAsync(
        PegasusDbContext context,
        string read,
        CancellationToken cancellationToken)
    {
        // Keep the accepted one-missing-character rule in its Core owner.
        var eligible = await EligibleQuery(context, [read]).ToArrayAsync(cancellationToken);
        return eligible.Where(candidate =>
            VrmRegistrationMatching.IsMatch(read, candidate.ConfirmedRegistration)).ToArray();
    }

    public async Task<IReadOnlyList<ImageIntakeCaseCandidate>> FindEligibleByRegistrationAsync(
        string normalizedVehicleRegistration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(normalizedVehicleRegistration))
        {
            return [];
        }

        var read = normalizedVehicleRegistration.Trim().ToUpperInvariant();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await FindEligibleByRegistrationAsync(context, read, cancellationToken);
    }
}

public sealed class EfImageVrmSuggestionStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider? timeProvider = null) : IVrmSuggestionStore
{
    public async Task<ImageVrmSuggestion> RecordAsync(
        ImageVrmSuggestionDraft draft,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.OperationKey);
        var operationKey = draft.OperationKey.Trim();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The operation key's row, or the gap a new one would fill, is the
        // first lock, so a second record under the key waits and replays.
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [ImageVrmSuggestions] WITH (UPDLOCK, HOLDLOCK) WHERE [OperationKey] = {operationKey}",
            cancellationToken);
        var existing = await context.ImageVrmSuggestions
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationKey == operationKey, cancellationToken);
        if (existing is not null)
        {
            return Map(existing);
        }

        var entity = new ImageVrmSuggestionEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = draft.IntakeReceiptId,
            IntakeAssetId = draft.IntakeAssetId,
            StorageKey = draft.StorageKey,
            ContentHash = draft.ContentHash.ToLowerInvariant(),
            EngineKey = draft.EngineKey,
            EngineVersion = draft.EngineVersion,
            ModelHashes = draft.ModelHashes,
            Outcome = ToCode(draft.Outcome),
            SuggestedRegistration = draft.SuggestedRegistration,
            Confidence = draft.Confidence,
            FailureCode = draft.FailureCode,
            FailureReason = draft.FailureReason,
            OccurredAtUtc = timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow(),
            OperationKey = operationKey,
            Disposition = ToCode(ImageVrmSuggestionDisposition.Pending)
        };
        context.ImageVrmSuggestions.Add(entity);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    public async Task<IReadOnlyList<ImageVrmSuggestion>> ListForReceiptAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.ImageVrmSuggestions
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == intakeReceiptId)
            .OrderBy(item => item.OccurredAtUtc)
            .ThenBy(item => item.Id)
            .ToArrayAsync(cancellationToken);
        return rows.Select(Map).ToArray();
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageVrmSuggestion>>> ListForReceiptsAsync(
        IReadOnlyCollection<Guid> intakeReceiptIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intakeReceiptIds);
        var ids = intakeReceiptIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<ImageVrmSuggestion>>();
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.ImageVrmSuggestions
            .AsNoTracking()
            .Where(item => ids.Contains(item.IntakeReceiptId))
            .OrderBy(item => item.OccurredAtUtc)
            .ThenBy(item => item.Id)
            .ToArrayAsync(cancellationToken);
        var byReceipt = rows.ToLookup(item => item.IntakeReceiptId);
        return ids.ToDictionary(
            id => id,
            id => (IReadOnlyList<ImageVrmSuggestion>)byReceipt[id].Select(Map).ToArray());
    }

    public async Task<ImageVrmSuggestion> SetDispositionAsync(
        ImageVrmSuggestionDispositionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        if (request.Disposition == ImageVrmSuggestionDisposition.Pending)
        {
            throw new ArgumentException(
                "A suggestion disposition cannot return to pending.",
                nameof(request));
        }

        var operationKey = request.OperationKey.Trim();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [ImageVrmSuggestions] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {request.SuggestionId}",
            cancellationToken);
        var entity = await context.ImageVrmSuggestions.SingleOrDefaultAsync(
            item => item.Id == request.SuggestionId,
            cancellationToken)
            ?? throw new KeyNotFoundException(
                $"Image VRM suggestion '{request.SuggestionId}' was not found.");
        if (string.Equals(entity.DispositionOperationKey, operationKey, StringComparison.Ordinal))
        {
            return Map(entity);
        }

        if (entity.Disposition != ToCode(ImageVrmSuggestionDisposition.Pending))
        {
            throw new InvalidOperationException(
                "The suggestion already has a recorded staff disposition.");
        }

        entity.Disposition = ToCode(request.Disposition);
        entity.DispositionActor = $"{request.Actor.Kind}:{request.Actor.SubjectId}";
        entity.DispositionReason = request.Reason.Trim();
        entity.DispositionOperationKey = operationKey;
        entity.DisposedAtUtc = timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    private static string ToCode(VrmRecognitionOutcomeKind value) => value switch
    {
        VrmRecognitionOutcomeKind.Suggested => "suggested",
        VrmRecognitionOutcomeKind.NoReadableResult => "no_readable_result",
        VrmRecognitionOutcomeKind.TechnicalFailure => "technical_failure",
        VrmRecognitionOutcomeKind.Unavailable => "unavailable",
        _ => throw new InvalidOperationException($"Unknown recognition outcome value '{(int)value}'.")
    };

    private static VrmRecognitionOutcomeKind ParseOutcome(string value) => value switch
    {
        "suggested" => VrmRecognitionOutcomeKind.Suggested,
        "no_readable_result" => VrmRecognitionOutcomeKind.NoReadableResult,
        "technical_failure" => VrmRecognitionOutcomeKind.TechnicalFailure,
        "unavailable" => VrmRecognitionOutcomeKind.Unavailable,
        _ => throw new InvalidDataException($"Unknown recognition outcome code '{value}'.")
    };

    private static string ToCode(ImageVrmSuggestionDisposition value) => value switch
    {
        ImageVrmSuggestionDisposition.Pending => "pending",
        ImageVrmSuggestionDisposition.Confirmed => "confirmed",
        ImageVrmSuggestionDisposition.Dismissed => "dismissed",
        _ => throw new InvalidOperationException($"Unknown suggestion disposition value '{(int)value}'.")
    };

    private static ImageVrmSuggestionDisposition ParseDisposition(string value) => value switch
    {
        "pending" => ImageVrmSuggestionDisposition.Pending,
        "confirmed" => ImageVrmSuggestionDisposition.Confirmed,
        "dismissed" => ImageVrmSuggestionDisposition.Dismissed,
        _ => throw new InvalidDataException($"Unknown suggestion disposition code '{value}'.")
    };

    private static ImageVrmSuggestion Map(ImageVrmSuggestionEntity entity) => new(
        entity.Id,
        entity.IntakeReceiptId,
        entity.IntakeAssetId,
        entity.StorageKey,
        entity.ContentHash,
        entity.EngineKey,
        entity.EngineVersion,
        entity.ModelHashes,
        ParseOutcome(entity.Outcome),
        entity.SuggestedRegistration,
        entity.Confidence,
        entity.FailureCode,
        entity.FailureReason,
        entity.OccurredAtUtc,
        ParseDisposition(entity.Disposition),
        entity.DispositionActor,
        entity.DispositionReason,
        entity.DisposedAtUtc);
}
