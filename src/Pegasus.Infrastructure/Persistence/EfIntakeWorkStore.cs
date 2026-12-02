using Pegasus.Core.Intake;
using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfIntakeWorkStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IIntakeWorkStore, IStagedArtifactAuthority
{
    public async Task<IntakeStagedReceipt?> FindBySourceIdentityAsync(
        IntakeSourceIdentity sourceIdentity,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceIdentity);
        var channel = EfIntakeReceiptStore.ToCode(sourceIdentity.Channel);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.IntakeStagedReceipts
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.SourceChannel == channel
                    && item.ExternalReceiptToken == sourceIdentity.ExternalReceiptToken,
                cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<StagedArtifactAuthority?> FindAsync(
        string storageKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var staged = await context.IntakeStagedReceipts
            .AsNoTracking()
            .Include(item => item.WorkItem)
            .SingleOrDefaultAsync(
                item => item.StorageKey == storageKey,
                cancellationToken);
        if (staged is null)
        {
            return null;
        }

        var state = StagedArtifactAuthorityState.Unmatched;
        if (staged.WorkItem is { } workItem)
        {
            state = workItem.State switch
            {
                "failed" => StagedArtifactAuthorityState.Failed,
                "completed" => await HasDurablyRetainedSourceAsync(
                    context,
                    workItem,
                    staged,
                    cancellationToken)
                    ? StagedArtifactAuthorityState.Completed
                    : StagedArtifactAuthorityState.CompletedSourceNotRetained,
                "pending" or "dispatching" or "dispatched" or "processing" or "retry_scheduled"
                    => StagedArtifactAuthorityState.Pending,
                _ => StagedArtifactAuthorityState.Unmatched
            };
        }

        return new(
            staged.StorageKey,
            staged.SourceHash,
            staged.SourceLength,
            state);
    }

    private static async Task<bool> HasDurablyRetainedSourceAsync(
        PegasusDbContext context,
        IntakeWorkItemEntity workItem,
        IntakeStagedReceiptEntity staged,
        CancellationToken cancellationToken)
    {
        if (workItem.ProcessedReceiptId is not { } receiptId)
        {
            return false;
        }

        return await context.IntakeAssets
            .AsNoTracking()
            .AnyAsync(
                asset => asset.IntakeReceiptId == receiptId
                    && asset.Kind == "source"
                    && asset.ContentHash == staged.SourceHash
                    && asset.ContentLength == staged.SourceLength
                    && asset.StorageKey != staged.StorageKey,
                cancellationToken);
    }

    public Task<ReceivedIntake> ReceiveAsync(
        IntakeStagedReceipt receipt,
        string operationKey,
        CancellationToken cancellationToken) =>
        ReceiveWithRetryAsync(receipt, operationKey, cancellationToken);

    private Task<ReceivedIntake> ReceiveWithRetryAsync(
        IntakeStagedReceipt receipt,
        string operationKey,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => ReceiveCoreAsync(receipt, operationKey, token),
            cancellationToken,
            StoreConcurrencyRetry.IsDeadlockOrKeyCollision);

    private async Task<ReceivedIntake> ReceiveCoreAsync(
        IntakeStagedReceipt receipt,
        string operationKey,
        CancellationToken cancellationToken)
    {
        var channel = EfIntakeReceiptStore.ToCode(receipt.SourceIdentity.Channel);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        var existing = await context.IntakeStagedReceipts
            .Include(item => item.WorkItem)
            .SingleOrDefaultAsync(
                item => item.SourceChannel == channel
                    && item.ExternalReceiptToken == receipt.SourceIdentity.ExternalReceiptToken,
                cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.SourceHash, receipt.SourceHash, StringComparison.Ordinal))
            {
                throw new IntakeSourceIdentityConflictException(
                    existing.SourceHash,
                    receipt.SourceHash);
            }

            if (existing.WorkItem is null)
            {
                throw new InvalidDataException(
                    "The staged intake receipt does not have a durable work item.");
            }

            return new(existing.Id, true);
        }

        var entity = new IntakeStagedReceiptEntity
        {
            Id = receipt.Id,
            SourceFileName = receipt.SourceFileName,
            MediaType = receipt.MediaType,
            SourceLength = receipt.SourceLength,
            SourceHash = receipt.SourceHash,
            SourceChannel = channel,
            ExternalReceiptToken = receipt.SourceIdentity.ExternalReceiptToken,
            ReceivedAtUtc = receipt.ReceivedAtUtc,
            Actor = receipt.Actor,
            StorageKey = receipt.StorageKey,
            StagedAtUtc = receipt.StagedAtUtc,
            DeclaredCaseId = receipt.DeclaredCaseId,
            DeclaredDocumentType = receipt.DeclaredDocumentType?.ToString()
        };
        context.IntakeStagedReceipts.Add(entity);
        context.IntakeWorkItems.Add(new()
        {
            Id = Guid.NewGuid(),
            StagedReceipt = entity,
            StagedReceiptId = entity.Id,
            OperationKey = operationKey,
            State = ToCode(IntakeWorkState.Pending),
            AttemptCount = 0,
            DueAtUtc = receipt.StagedAtUtc
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(entity.Id, false);
    }

    public async Task<IntakeWorkItem?> ClaimDispatchAsync(
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        if (await FindNextDispatchCandidateAsync(context, nowUtc, cancellationToken) is not { } candidateId)
        {
            return null;
        }

        // A claim that lost the item to a concurrent one waits on its lock,
        // then finds it no longer pending, and the tick ends at that null.
        var item = await Locked(context, candidateId).SingleOrDefaultAsync(
            item => item.State == "pending" || item.State == "retry_scheduled",
            cancellationToken);
        if (item is null || item.DueAtUtc > nowUtc)
        {
            return null;
        }

        item.LeaseToken = Guid.NewGuid().ToString("N");
        item.LeaseExpiresAtUtc = nowUtc.Add(leaseDuration);
        item.State = ToCode(IntakeWorkState.Dispatching);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(item);
    }

    public async Task<IntakeWorkItem?> ClaimDispatchAsync(
        Guid stagedReceiptId,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        if (stagedReceiptId == Guid.Empty)
        {
            throw new ArgumentException("A staged receipt identifier is required.", nameof(stagedReceiptId));
        }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var item = await LockedForReceipt(context, stagedReceiptId).SingleOrDefaultAsync(
            candidate => (candidate.State == "pending" || candidate.State == "retry_scheduled")
                && candidate.DueAtUtc <= nowUtc,
            cancellationToken);
        if (item is null)
        {
            return null;
        }

        item.LeaseToken = Guid.NewGuid().ToString("N");
        item.LeaseExpiresAtUtc = nowUtc.Add(leaseDuration);
        item.State = ToCode(IntakeWorkState.Dispatching);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(item);
    }

    public Task MarkDispatchedAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        UpdateDispatchClaimIfOwnedAsync(
            workItemId,
            leaseToken,
            IntakeWorkState.Dispatched,
            nowUtc,
            clearFailure: true,
            cancellationToken);

    public Task ReleaseDispatchAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        CancellationToken cancellationToken) =>
        UpdateDispatchClaimIfOwnedAsync(
            workItemId,
            leaseToken,
            IntakeWorkState.Pending,
            dueAtUtc,
            clearFailure: false,
            cancellationToken);

    public async Task<(IntakeWorkItem WorkItem, IntakeStagedReceipt Receipt)?> ClaimProcessingAsync(
        Guid stagedReceiptId,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var item = await LockedForReceipt(context, stagedReceiptId)
            .Include(item => item.StagedReceipt)
            .SingleOrDefaultAsync(cancellationToken);
        if (item is null || item.State is "completed" or "failed")
        {
            return null;
        }

        if (item.State == "processing" && item.LeaseExpiresAtUtc > nowUtc)
        {
            return null;
        }

        if (item.State is not ("dispatching" or "dispatched" or "processing"))
        {
            return null;
        }

        item.State = ToCode(IntakeWorkState.Processing);
        item.AttemptCount++;
        item.LeaseToken = Guid.NewGuid().ToString("N");
        item.LeaseExpiresAtUtc = nowUtc.Add(leaseDuration);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var mapped = Map(item);
        if (item.ProcessedReceiptId is { } receiptId
            && await context.IntakeReceipts.AnyAsync(receipt => receipt.Id == receiptId
                && receipt.FailureCode == "reevaluation_pending", cancellationToken))
        {
            mapped = mapped with { IsReevaluation = true, HasPendingEvaluation = false };
        }
        return (mapped, Map(item.StagedReceipt));
    }

    public async Task<IntakeEvaluationRevision> RecordEvaluationAsync(
        Guid workItemId,
        string leaseToken,
        Guid processedReceiptId,
        DateTimeOffset completedAtUtc,
        bool isReevaluation,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var item = await Locked(context, workItemId).SingleOrDefaultAsync(
            item => item.LeaseToken == leaseToken,
            cancellationToken)
            ?? throw new InvalidOperationException("The intake work item lease was lost before completion.");
        var stagedReceiptId = item.StagedReceiptId;
        if (!isReevaluation && item.ProcessedReceiptId is not null && item.CompletedAtUtc is null)
        {
            var pending = await context.IntakeEvaluations
                .Where(candidate => candidate.StagedReceiptId == stagedReceiptId
                    && candidate.ProcessedReceiptId == processedReceiptId)
                .OrderByDescending(candidate => candidate.Revision)
                .FirstAsync(cancellationToken);
            return Map(pending);
        }
        var revision = (await context.IntakeEvaluations
            .Where(evaluation => evaluation.StagedReceiptId == stagedReceiptId)
            .Select(evaluation => (int?)evaluation.Revision)
            .MaxAsync(cancellationToken) ?? 0) + 1;
        var evaluation = new IntakeEvaluationEntity
        {
            Id = Guid.NewGuid(),
            StagedReceiptId = item.StagedReceiptId,
            ProcessedReceiptId = processedReceiptId,
            Revision = revision,
            EvaluatedAtUtc = completedAtUtc
        };
        context.IntakeEvaluations.Add(evaluation);
        item.ProcessedReceiptId = processedReceiptId;
        item.CompletedAtUtc = null;
        item.FailureCode = null;
        // A photo link's item learns its receipt here, under the work item's
        // lock, so its capture can settle without a second sweep.
        await EfPhotoCaptureItemProcessing.RecordIfPhotoCaptureAsync(
            context, stagedReceiptId, processedReceiptId, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(evaluation);
    }

    public Task CompleteProcessingAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken) =>
        UpdateClaimedAsync(workItemId, leaseToken, item =>
        {
            if (item.ProcessedReceiptId is null)
            {
                throw new InvalidOperationException("Intake cannot complete before its evaluation is recorded.");
            }

            item.State = ToCode(IntakeWorkState.Completed);
            item.CompletedAtUtc = completedAtUtc;
            item.LeaseToken = null;
            item.LeaseExpiresAtUtc = null;
            item.FailureCode = null;
        }, cancellationToken);

    public async Task<IntakeEvaluationRevision?> GetCompletedEvaluationAsync(
        Guid stagedReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var item = await context.IntakeWorkItems
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.StagedReceiptId == stagedReceiptId && item.State == "completed",
                cancellationToken);
        if (item is null)
        {
            return null;
        }

        if (item.ProcessedReceiptId is not { } processedReceiptId)
        {
            throw new InvalidDataException(
                "The completed intake work item does not identify its processed receipt.");
        }

        var evaluation = await context.IntakeEvaluations
            .AsNoTracking()
            .Where(candidate => candidate.StagedReceiptId == stagedReceiptId
                && candidate.ProcessedReceiptId == processedReceiptId)
            .OrderByDescending(candidate => candidate.Revision)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidDataException(
                "The completed intake work item does not have an evaluation revision.");
        return Map(evaluation);
    }

    public async Task RetryProcessingAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        string failureCode,
        bool terminal,
        CancellationToken cancellationToken)
    {
        await UpdateClaimedAsync(workItemId, leaseToken, item =>
        {
            item.State = ToCode(terminal ? IntakeWorkState.Failed : IntakeWorkState.RetryScheduled);
            item.DueAtUtc = dueAtUtc;
            item.FailureCode = failureCode;
            item.LeaseToken = null;
            item.LeaseExpiresAtUtc = null;
        }, cancellationToken);
    }

    public async Task MarkPoisonedAsync(
        Guid stagedReceiptId,
        DateTimeOffset failedAtUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var item = await context.IntakeWorkItems.SingleOrDefaultAsync(
            item => item.StagedReceiptId == stagedReceiptId,
            cancellationToken)
            ?? throw new InvalidDataException("The poisoned intake work message does not identify a staged receipt.");
        if (item.State == "completed")
        {
            return;
        }

        item.State = ToCode(IntakeWorkState.Failed);
        item.DueAtUtc = failedAtUtc;
        item.FailureCode = "queue_poisoned";
        item.LeaseToken = null;
        item.LeaseExpiresAtUtc = null;
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> RecoverInterruptedWorkAsync(
        DateTimeOffset nowUtc,
        DateTimeOffset staleDispatchedBeforeUtc,
        int maximumItems,
        CancellationToken cancellationToken)
    {
        if (maximumItems <= 0)
        {
            return 0;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await FindRecoveryCandidatesAsync(
            context,
            nowUtc,
            staleDispatchedBeforeUtc,
            maximumItems,
            cancellationToken);
        var recovered = 0;
        foreach (var candidate in candidates)
        {
            var terminal = candidate.State == "processing" && candidate.AttemptCount >= 5;
            var targetState = candidate.State switch
            {
                "dispatching" => ToCode(IntakeWorkState.Pending),
                "dispatched" => ToCode(IntakeWorkState.Pending),
                "processing" when terminal => ToCode(IntakeWorkState.Failed),
                "processing" => ToCode(IntakeWorkState.RetryScheduled),
                _ => throw new InvalidDataException(
                    $"Unknown recoverable intake work state '{candidate.State}'.")
            };
            var failureCode = terminal ? "processing_lease_expired" : null;
            recovered += await context.IntakeWorkItems
                .Where(item => item.Id == candidate.Id
                    && item.State == candidate.State
                    && item.AttemptCount == candidate.AttemptCount
                    && item.LeaseToken == candidate.LeaseToken
                    && item.LeaseExpiresAtUtc == candidate.LeaseExpiresAtUtc
                    && item.DueAtUtc == candidate.DueAtUtc)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.State, targetState)
                        .SetProperty(item => item.DueAtUtc, nowUtc)
                        .SetProperty(item => item.FailureCode, failureCode)
                        .SetProperty(item => item.LeaseToken, (string?)null)
                        .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null),
                    cancellationToken);
        }

        return recovered;
    }

    public async Task<Guid?> FindStagedReceiptIdForReceiptAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.IntakeEvaluations
            .AsNoTracking()
            .Where(item => item.ProcessedReceiptId == intakeReceiptId)
            .OrderByDescending(item => item.Revision)
            .Select(item => (Guid?)item.StagedReceiptId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The earliest due item waiting for dispatch, read as one row.
    /// </summary>
    private static Task<Guid?> FindNextDispatchCandidateAsync(
        PegasusDbContext context,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        context.IntakeWorkItems
            .AsNoTracking()
            .Where(item => (item.State == "pending" || item.State == "retry_scheduled")
                && item.DueAtUtc <= nowUtc)
            .OrderBy(item => item.DueAtUtc)
            .ThenBy(item => item.Id)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The work item, read <c>UPDLOCK, HOLDLOCK</c> for the rest of the
    /// transaction. A work item has no concurrency token, so each claim and
    /// lease-guarded write reads it this way and a concurrent one waits.
    /// </summary>
    private static IQueryable<IntakeWorkItemEntity> Locked(PegasusDbContext context, Guid workItemId) =>
        context.IntakeWorkItems.FromSqlInterpolated(
            $"SELECT * FROM [IntakeWorkItems] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {workItemId}");

    private static IQueryable<IntakeWorkItemEntity> LockedForReceipt(
        PegasusDbContext context,
        Guid stagedReceiptId) =>
        context.IntakeWorkItems.FromSqlInterpolated(
            $"SELECT * FROM [IntakeWorkItems] WITH (UPDLOCK, HOLDLOCK) WHERE [StagedReceiptId] = {stagedReceiptId}");

    private static async Task<RecoveryCandidate[]> FindRecoveryCandidatesAsync(
        PegasusDbContext context,
        DateTimeOffset nowUtc,
        DateTimeOffset staleDispatchedBeforeUtc,
        int maximumItems,
        CancellationToken cancellationToken)
    {
        // A lease row is recoverable when its lease has expired; a dispatched
        // row once it has waited the stale age, which the DueAtUtc test below
        // already states. The order is the time each became recoverable, then
        // Id, so the due test and the cut are one statement.
        var staleDispatchedAgeMilliseconds = (nowUtc - staleDispatchedBeforeUtc).TotalMilliseconds;
        return await context.IntakeWorkItems
            .AsNoTracking()
            .Where(item => ((item.State == "dispatching" || item.State == "processing")
                    && item.LeaseExpiresAtUtc <= nowUtc)
                || (item.State == "dispatched"
                    && item.LeaseToken == null
                    && item.LeaseExpiresAtUtc == null
                    && item.DueAtUtc <= staleDispatchedBeforeUtc))
            .OrderBy(item => item.LeaseExpiresAtUtc
                ?? item.DueAtUtc.AddMilliseconds(staleDispatchedAgeMilliseconds))
            .ThenBy(item => item.Id)
            .Take(maximumItems)
            .Select(item => new RecoveryCandidate(
                item.Id,
                item.State,
                item.AttemptCount,
                item.LeaseToken,
                item.LeaseExpiresAtUtc,
                item.DueAtUtc))
            .ToArrayAsync(cancellationToken);
    }

    private readonly record struct RecoveryCandidate(
        Guid Id,
        string State,
        int AttemptCount,
        string? LeaseToken,
        DateTimeOffset? LeaseExpiresAtUtc,
        DateTimeOffset DueAtUtc);

    private async Task UpdateDispatchClaimIfOwnedAsync(
        Guid workItemId,
        string leaseToken,
        IntakeWorkState targetState,
        DateTimeOffset dueAtUtc,
        bool clearFailure,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseToken);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var targetStateCode = ToCode(targetState);
        var updated = await context.IntakeWorkItems
            .Where(item => item.Id == workItemId
                && item.LeaseToken == leaseToken
                && item.State == "dispatching")
            .ExecuteUpdateAsync(setters =>
            {
                setters.SetProperty(item => item.State, targetStateCode);
                setters.SetProperty(item => item.DueAtUtc, dueAtUtc);
                setters.SetProperty(item => item.LeaseToken, (string?)null);
                setters.SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null);
                if (clearFailure)
                {
                    setters.SetProperty(item => item.FailureCode, (string?)null);
                }
            }, cancellationToken);
        if (updated == 1)
        {
            return;
        }

        if (updated != 0)
        {
            throw new InvalidDataException(
                "The intake dispatch claim update affected more than one work item.");
        }

        if (!await context.IntakeWorkItems.AnyAsync(
                item => item.Id == workItemId,
                cancellationToken))
        {
            throw new InvalidDataException("The intake dispatch work item does not exist.");
        }
    }

    private async Task UpdateClaimedAsync(
        Guid workItemId,
        string leaseToken,
        Action<IntakeWorkItemEntity> update,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var item = await context.IntakeWorkItems.SingleOrDefaultAsync(item =>
            item.Id == workItemId && item.LeaseToken == leaseToken,
            cancellationToken)
            ?? throw new InvalidOperationException("The intake work item lease was lost before its state could be persisted.");
        update(item);
        await context.SaveChangesAsync(cancellationToken);
    }

    internal static IntakeStagedReceipt Map(IntakeStagedReceiptEntity entity) => new(
        entity.Id,
        entity.SourceFileName,
        entity.MediaType,
        entity.SourceLength,
        entity.SourceHash,
        new(EfIntakeReceiptStore.ParseSourceChannel(entity.SourceChannel), entity.ExternalReceiptToken),
        entity.ReceivedAtUtc,
        entity.Actor,
        entity.StorageKey,
        entity.StagedAtUtc,
        entity.DeclaredCaseId,
        EfIntakeReceiptStore.ParseDeclaredDocumentType(entity.DeclaredDocumentType));

    private static IntakeWorkItem Map(IntakeWorkItemEntity entity) => new(
        entity.Id,
        entity.StagedReceiptId,
        entity.OperationKey,
        ParseState(entity.State),
        entity.AttemptCount,
        entity.DueAtUtc,
        entity.LeaseToken,
        entity.LeaseExpiresAtUtc,
        entity.ProcessedReceiptId,
        entity.FailureCode,
        entity.ProcessedReceiptId is not null && entity.CompletedAtUtc is not null,
        entity.ProcessedReceiptId is not null && entity.CompletedAtUtc is null);

    private static IntakeEvaluationRevision Map(IntakeEvaluationEntity entity) => new(
        entity.Id,
        entity.StagedReceiptId,
        entity.ProcessedReceiptId,
        entity.Revision,
        entity.EvaluatedAtUtc);

    private static string ToCode(IntakeWorkState value) => value switch
    {
        IntakeWorkState.Pending => "pending",
        IntakeWorkState.Dispatching => "dispatching",
        IntakeWorkState.Dispatched => "dispatched",
        IntakeWorkState.Processing => "processing",
        IntakeWorkState.RetryScheduled => "retry_scheduled",
        IntakeWorkState.Completed => "completed",
        IntakeWorkState.Failed => "failed",
        _ => throw new InvalidOperationException($"Unknown IntakeWorkState value '{(int)value}'.")
    };

    internal static IntakeWorkState ParseState(string value) => value switch
    {
        "pending" => IntakeWorkState.Pending,
        "dispatching" => IntakeWorkState.Dispatching,
        "dispatched" => IntakeWorkState.Dispatched,
        "processing" => IntakeWorkState.Processing,
        "retry_scheduled" => IntakeWorkState.RetryScheduled,
        "completed" => IntakeWorkState.Completed,
        "failed" => IntakeWorkState.Failed,
        _ => throw new InvalidDataException($"Unknown persisted intake work state '{value}'.")
    };
}
