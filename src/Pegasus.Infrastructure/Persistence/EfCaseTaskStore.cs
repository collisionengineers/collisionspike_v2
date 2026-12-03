using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Notifications;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfCaseTaskStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : ICaseTaskStore, ICaseTaskQueries, ICaseTaskAssigneeDirectory
{
    private static readonly JsonSerializerOptions SerializerOptions =
        new(JsonSerializerDefaults.Web);

    public async Task<bool> HasOperationAsync(
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.CaseWorkflowEvents.AsNoTracking().AnyAsync(
            item => item.CaseId == caseId && item.OperationKey == operationKey.Trim(),
            cancellationToken);
    }
    public async Task<IReadOnlyList<CaseTaskRecord>> ListAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var caseVersion = await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => (long?)item.Version)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{caseId}' was not found.");
        var tasks = await context.CaseTasks
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .OrderBy(item => item.State == nameof(CaseTaskState.Open) ? 0
                : item.State == nameof(CaseTaskState.Scheduled) ? 1
                : item.State == nameof(CaseTaskState.Completed) ? 2 : 3)
            .ThenBy(item => item.Description)
            .ThenBy(item => item.Id)
            .Take(500)
            .ToArrayAsync(cancellationToken);
        return tasks.Select(item => Map(item, caseVersion)).ToArray();
    }

    public async Task<bool> HasOpenAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.CaseTasks
            .AsNoTracking()
            .AnyAsync(
                item => item.CaseId == caseId && item.State == nameof(CaseTaskState.Open),
                cancellationToken);
    }

    /// <summary>
    /// The Case's open tasks, oldest first, as the Next action lists them once Report sent is
    /// recorded (operator, 6 October 2026). A task's age is its <c>case_task_created</c>
    /// history entry; it is read inside the caller's context so the page frame pays one
    /// connection for it.
    /// </summary>
    internal static async Task<IReadOnlyList<CaseOpenTask>> ReadOpenAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var open = await context.CaseTasks
            .AsNoTracking()
            .Where(item => item.CaseId == caseId && item.State == nameof(CaseTaskState.Open))
            .Select(item => new { item.Id, item.Description, item.TakesOverNextAction, item.Version })
            .ToArrayAsync(cancellationToken);
        if (open.Length == 0)
        {
            return [];
        }

        var ids = open.Select(item => item.Id.ToString("D")).ToArray();
        var created = await context.ActionHistory
            .AsNoTracking()
            .Where(item => item.AggregateType == "case_task"
                && item.EventKind == "case_task_created"
                && ids.Contains(item.AggregateId))
            .Select(item => new { item.AggregateId, item.OccurredAtUtc })
            .ToArrayAsync(cancellationToken);
        var createdAt = created
            .GroupBy(item => item.AggregateId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Min(item => item.OccurredAtUtc), StringComparer.Ordinal);
        return open
            .OrderBy(item => createdAt.TryGetValue(item.Id.ToString("D"), out var at) ? at : DateTimeOffset.MaxValue)
            .ThenBy(item => item.Id)
            .Select(item => new CaseOpenTask(item.Id, item.Description, item.TakesOverNextAction, item.Version))
            .ToArray();
    }

    public async Task<CaseOpenTask?> FindTakeoverAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ReadTakeoverAsync(context, caseId, cancellationToken);
    }

    /// <summary>
    /// The Case's open task that takes over its Next action, the oldest when several do,
    /// read inside the caller's context so the page frame pays one connection for it.
    /// </summary>
    internal static async Task<CaseOpenTask?> ReadTakeoverAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return await context.CaseTasks
            .AsNoTracking()
            .Where(item => item.CaseId == caseId
                && item.State == nameof(CaseTaskState.Open)
                && item.TakesOverNextAction)
            .OrderBy(item => item.CreatedAtUtc)
            .ThenBy(item => item.Id)
            .Select(item => new CaseOpenTask(item.Id, item.Description, true, item.Version))
            .FirstOrDefaultAsync(cancellationToken);
    }


    public async Task<CaseTaskAssigneeStatus> GetAsync(
        Guid staffId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var staff = await context.Users.AsNoTracking()
            .Where(item => item.Id == staffId)
            .Select(item => new { item.IsEnabled })
            .SingleOrDefaultAsync(cancellationToken);
        return staff is null
            ? new(false, false)
            : new(true, staff.IsEnabled);
    }

    public async Task<CaseTaskRecord> CreateAsync(
        CreateCaseTaskRequest request,
        CancellationToken cancellationToken)
    {
        CaseTaskRules.ValidateCreate(request);
        var eventKind = "case_task_created";
        var requestHash = RequestHash(
            eventKind,
            request.CaseId,
            request.TaskId,
            request.ExpectedCaseVersion,
            expectedTaskVersion: null,
            request.Actor,
            request.OperationKey,
            request.Reason,
            request.EditLeaseToken,
            request.Description,
            request.AssigneeId,
            request.ScheduledStage,
            request.TakesOverNextAction);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var replay = await FindReplayAsync(
            context,
            request.CaseId,
            request.OperationKey,
            cancellationToken);
        if (replay is not null)
        {
            return RequireExactReplay(replay, eventKind, requestHash, request.CaseId, request.OperationKey);
        }

        var workflow = await LoadWorkflowAsync(context, request.CaseId, cancellationToken);
        CaseMutationGuard.RequireWriteVersion(workflow, request.Actor, request.ExpectedCaseVersion);
        CaseMutationGuard.RequireMutable(workflow);
        CaseTaskRules.RequireNonTerminal(ParseLifecycleState(workflow.State));
        CaseMutationGuard.RequireLease(workflow, request.Actor, request.EditLeaseToken, timeProvider.GetUtcNow());
        if (await context.CaseTasks.AnyAsync(item => item.Id == request.TaskId, cancellationToken))
        {
            throw new InvalidOperationException("The case-task identifier is already in use.");
        }
        await RequireEligibleAssigneeAsync(context, request.AssigneeId, cancellationToken);

        var createdAtUtc = timeProvider.GetUtcNow();
        // A task scheduled for a stage the Case is at or past opens at once; one for a stage
        // ahead of it (or made on a Held Case) waits for the Case to reach it.
        var waits = request.ScheduledStage is { } scheduled
            && !CaseTaskSchedule.IsReached(scheduled, ParseLifecycleState(workflow.State));
        var task = new CaseTaskEntity
        {
            Id = request.TaskId,
            CaseId = request.CaseId,
            Workflow = workflow,
            Description = request.Description.Trim(),
            AssigneeId = request.AssigneeId,
            State = waits ? nameof(CaseTaskState.Scheduled) : nameof(CaseTaskState.Open),
            Version = 0,
            CreatedAtUtc = createdAtUtc,
            CreatedByStaffId = StaffNotificationPolicy.StaffId(request.Actor),
            ScheduledStage = request.ScheduledStage?.ToString(),
            TakesOverNextAction = request.TakesOverNextAction
        };
        context.CaseTasks.Add(task);
        var beforeCaseVersion = workflow.Version;
        workflow.Version = checked(workflow.Version + 1);
        CaseMutationGuard.EndWriteLease(workflow);
        var result = Map(task, workflow.Version);
        AddHistory(
            context,
            workflow,
            request.Actor,
            request.Actor.ViaConnector,
            request.OperationKey.Trim(),
            request.Reason.Trim(),
            eventKind,
            requestHash,
            beforeCaseVersion,
            result,
            before: null,
            createdAtUtc);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public Task<CaseTaskRecord> AssignAsync(
        AssignCaseTaskRequest request,
        CancellationToken cancellationToken)
    {
        CaseTaskRules.ValidateExisting(request);
        CaseTaskRules.ValidateAssigneeId(request.AssigneeId, nameof(request));
        return MutateAsync(
            request,
            "case_task_assigned",
            request.AssigneeId,
            async (context, task, token) =>
            {
                await RequireEligibleAssigneeAsync(context, request.AssigneeId, token);
                task.AssigneeId = request.AssigneeId;
            },
            cancellationToken);
    }

    public Task<CaseTaskRecord> CompleteAsync(
        CompleteCaseTaskRequest request,
        CancellationToken cancellationToken)
    {
        CaseTaskRules.ValidateExisting(request);
        return MutateAsync(
            request,
            "case_task_completed",
            assigneeId: null,
            static (context, task, token) =>
            {
                task.State = nameof(CaseTaskState.Completed);
                return Task.CompletedTask;
            },
            cancellationToken);
    }

    public Task<CaseTaskRecord> CancelAsync(
        CancelCaseTaskRequest request,
        CancellationToken cancellationToken)
    {
        CaseTaskRules.ValidateExisting(request);
        return MutateAsync(
            request,
            "case_task_cancelled",
            assigneeId: null,
            static (context, task, token) =>
            {
                task.State = nameof(CaseTaskState.Cancelled);
                return Task.CompletedTask;
            },
            cancellationToken);
    }

    /// <summary>
    /// Adds one open, unassigned task and its <c>case_task_created</c> event inside the
    /// caller's transaction, for a task that is a consequence of a recorded fact (Report
    /// sent) rather than a staff edit. It takes no edit lease and no expected version on
    /// purpose: the caller has already authorised and versioned the recorded fact, and the
    /// task moves the Case's version on once, like any task creation. The caller owns the
    /// replay check, the commit and the Case's own guards.
    /// </summary>
    internal static CaseTaskRecord AddConsequenceTask(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActionActor actor,
        bool viaConnector,
        Guid taskId,
        string description,
        string operationKey,
        string reason,
        DateTimeOffset occurredAtUtc)
    {
        const string eventKind = "case_task_created";
        var beforeCaseVersion = workflow.Version;
        var requestHash = RequestHash(
            eventKind,
            workflow.CaseId,
            taskId,
            beforeCaseVersion,
            expectedTaskVersion: null,
            actor,
            operationKey,
            reason,
            editLeaseToken: "consequence-of-recorded-fact",
            description,
            assigneeId: null);
        var task = new CaseTaskEntity
        {
            Id = taskId,
            CaseId = workflow.CaseId,
            Workflow = workflow,
            Description = description.Trim(),
            AssigneeId = null,
            State = nameof(CaseTaskState.Open),
            Version = 0,
            CreatedAtUtc = occurredAtUtc,
            CreatedByStaffId = StaffNotificationPolicy.StaffId(actor)
        };
        context.CaseTasks.Add(task);
        // System work: the version moves on and an editor keeps their session.
        CaseMutationGuard.Advance(workflow);
        var result = Map(task, workflow.Version);
        AddHistory(
            context,
            workflow,
            actor,
            viaConnector,
            operationKey,
            reason,
            eventKind,
            requestHash,
            beforeCaseVersion,
            result,
            before: null,
            occurredAtUtc);
        return result;
    }

    /// <summary>
    /// Cancels every open task of a Case that is being corrected to a new Principal, each with
    /// the correction's reason, inside the caller's transaction (operator, 16 October 2026).
    /// A task's version moves on once and its <c>case_task_cancelled</c> action history is
    /// written under the correction's operation key. No workflow event is written: those are
    /// unique per Case version, and the caller moves the Case's version on once for the whole
    /// correction. The caller owns the replay check, the guards and the commit.
    /// </summary>
    internal static async Task CancelOpenOnCorrectionAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActionActor actor,
        string operationKey,
        string reason,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        var open = await context.CaseTasks
            .Where(item => item.CaseId == workflow.CaseId
                && (item.State == nameof(CaseTaskState.Open) || item.State == nameof(CaseTaskState.Scheduled)))
            .ToArrayAsync(cancellationToken);
        var caseVersionAfter = checked(workflow.Version + 1);
        foreach (var task in open)
        {
            var before = Map(task, workflow.Version);
            task.State = nameof(CaseTaskState.Cancelled);
            task.Version = checked(task.Version + 1);
            AddActionHistory(
                context,
                actor,
                operationKey,
                reason,
                "case_task_cancelled",
                Map(task, caseVersionAfter),
                before,
                occurredAtUtc);
        }
    }

    private async Task<CaseTaskRecord> MutateAsync<TRequest>(
        TRequest request,
        string eventKind,
        Guid? assigneeId,
        Func<PegasusDbContext, CaseTaskEntity, CancellationToken, Task> apply,
        CancellationToken cancellationToken)
        where TRequest : ExistingCaseTaskMutationRequest
    {
        var requestHash = RequestHash(
            eventKind,
            request.CaseId,
            request.TaskId,
            request.ExpectedCaseVersion,
            request.ExpectedTaskVersion,
            request.Actor,
            request.OperationKey,
            request.Reason,
            request.EditLeaseToken,
            description: null,
            assigneeId);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var replay = await FindReplayAsync(
            context,
            request.CaseId,
            request.OperationKey,
            cancellationToken);
        if (replay is not null)
        {
            return RequireExactReplay(replay, eventKind, requestHash, request.CaseId, request.OperationKey);
        }

        var workflow = await LoadWorkflowAsync(context, request.CaseId, cancellationToken);
        CaseMutationGuard.RequireWriteVersion(workflow, request.Actor, request.ExpectedCaseVersion);
        CaseMutationGuard.RequireMutable(workflow);
        CaseTaskRules.RequireNonTerminal(ParseLifecycleState(workflow.State));
        CaseMutationGuard.RequireLease(workflow, request.Actor, request.EditLeaseToken, timeProvider.GetUtcNow());
        var task = await context.CaseTasks.SingleOrDefaultAsync(
            item => item.Id == request.TaskId && item.CaseId == request.CaseId,
            cancellationToken)
            ?? throw new KeyNotFoundException(
                $"Case task '{request.TaskId}' was not found on case '{request.CaseId}'.");
        RequireTaskVersion(task, request.ExpectedTaskVersion);
        var before = Map(task, workflow.Version);
        if (eventKind == "case_task_completed")
        {
            CaseTaskRules.RequireOpen(before, "completed");
        }
        else
        {
            CaseTaskRules.RequireOpenOrScheduled(before, eventKind switch
            {
                "case_task_assigned" => "assigned, reassigned or unassigned",
                "case_task_cancelled" => "cancelled",
                _ => "changed"
            });
        }

        await apply(context, task, cancellationToken);
        var beforeCaseVersion = workflow.Version;
        task.Version = checked(task.Version + 1);
        workflow.Version = checked(workflow.Version + 1);
        CaseMutationGuard.EndWriteLease(workflow);
        var result = Map(task, workflow.Version);
        AddHistory(
            context,
            workflow,
            request.Actor,
            request.Actor.ViaConnector,
            request.OperationKey.Trim(),
            request.Reason.Trim(),
            eventKind,
            requestHash,
            beforeCaseVersion,
            result,
            before,
            timeProvider.GetUtcNow());
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<CaseWorkflowEntity> LoadWorkflowAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken) =>
        await context.CaseWorkflows.SingleOrDefaultAsync(
            item => item.CaseId == caseId,
            cancellationToken)
        ?? throw new KeyNotFoundException($"Case '{caseId}' was not found.");

    private static Task<CaseWorkflowEventEntity?> FindReplayAsync(
        PegasusDbContext context,
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken) =>
        context.CaseWorkflowEvents.AsNoTracking().SingleOrDefaultAsync(
            item => item.CaseId == caseId && item.OperationKey == operationKey.Trim(),
            cancellationToken);

    private static CaseTaskRecord RequireExactReplay(
        CaseWorkflowEventEntity replay,
        string eventKind,
        string requestHash,
        Guid caseId,
        string operationKey)
    {
        if (!string.Equals(replay.EventType, eventKind, StringComparison.Ordinal)
            || !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(replay.RequestHash),
                Convert.FromHexString(requestHash))
            || replay.ResultJson is null)
        {
            throw new CaseOperationConflictException(caseId, operationKey);
        }

        return JsonSerializer.Deserialize<CaseTaskRecord>(replay.ResultJson, SerializerOptions)
            ?? throw new InvalidDataException("The persisted case-task replay result is invalid.");
    }

    private static async Task RequireEligibleAssigneeAsync(
        PegasusDbContext context,
        Guid? assigneeId,
        CancellationToken cancellationToken)
    {
        if (assigneeId is null)
        {
            return;
        }

        var staff = await context.Users
            .Where(item => item.Id == assigneeId.Value)
            .Select(item => new { item.IsEnabled })
            .SingleOrDefaultAsync(cancellationToken);
        CaseTaskRules.RequireEligibleAssignee(
            staff is null
                ? new(false, false)
                : new(true, staff.IsEnabled));
    }

    private static void RequireTaskVersion(CaseTaskEntity task, long expectedVersion)
    {
        if (task.Version != expectedVersion)
        {
            throw new CaseTaskVersionConflictException(task.Id, expectedVersion, task.Version);
        }
    }

    private static void AddHistory(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActionActor actor,
        bool viaConnector,
        string operationKey,
        string reason,
        string eventKind,
        string requestHash,
        long beforeCaseVersion,
        CaseTaskRecord result,
        CaseTaskRecord? before,
        DateTimeOffset occurredAtUtc)
    {
        var resultJson = JsonSerializer.Serialize(result, SerializerOptions);
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Workflow = workflow,
            EventType = eventKind,
            OperationKey = operationKey,
            RequestHash = requestHash,
            ActorKind = actor.Kind.ToString(),
            ViaConnector = viaConnector,
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(actor.Roles.OrderBy(role => role)),
            Reason = reason,
            OccurredAtUtc = occurredAtUtc,
            BeforeVersion = beforeCaseVersion,
            AfterVersion = workflow.Version,
            ResultJson = resultJson
        });
        AddActionHistory(
            context,
            actor,
            operationKey,
            reason,
            eventKind,
            result,
            before,
            occurredAtUtc);
    }

    private static void AddActionHistory(
        PegasusDbContext context,
        ActionActor actor,
        string operationKey,
        string reason,
        string eventKind,
        CaseTaskRecord result,
        CaseTaskRecord? before,
        DateTimeOffset occurredAtUtc) => context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = "case_task",
            AggregateId = result.Id.ToString("D"),
            EventKind = eventKind,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(
                actor.Roles.OrderBy(role => role).Select(role => role.ToString()),
                SerializerOptions),
            OccurredAtUtc = occurredAtUtc,
            Outcome = "Succeeded",
            CorrelationId = operationKey,
            Reason = reason,
            BeforeJson = before is null
                ? null
                : JsonSerializer.Serialize(before, SerializerOptions),
            AfterJson = JsonSerializer.Serialize(result, SerializerOptions),
            PolicyVersion = "case-task-v1"
        });

    private static CaseTaskRecord Map(CaseTaskEntity task, long caseVersion) =>
        new(
            task.Id,
            task.CaseId,
            task.Description,
            task.AssigneeId,
            Enum.Parse<CaseTaskState>(task.State),
            task.Version,
            caseVersion,
            Enum.TryParse<CaseLifecycleState>(task.ScheduledStage, out var stage) ? stage : null,
            task.TakesOverNextAction);

    private static CaseLifecycleState ParseLifecycleState(string value) =>
        Enum.TryParse<CaseLifecycleState>(value, ignoreCase: false, out var state)
        && Enum.IsDefined(state)
            ? state
            : throw new InvalidDataException(
                $"Unknown persisted case lifecycle state '{value}'.");

    private static string RequestHash(
        string eventKind,
        Guid caseId,
        Guid taskId,
        long expectedCaseVersion,
        long? expectedTaskVersion,
        ActionActor actor,
        string operationKey,
        string reason,
        string editLeaseToken,
        string? description,
        Guid? assigneeId,
        CaseLifecycleState? scheduledStage = null,
        bool takesOverNextAction = false)
    {
        // An ordinary task's hash is the one it has always had; a scheduled one adds its schedule.
        var parts = new Dictionary<string, object?>
        {
            ["eventKind"] = eventKind,
            ["caseId"] = caseId,
            ["taskId"] = taskId,
            ["expectedCaseVersion"] = expectedCaseVersion,
            ["expectedTaskVersion"] = expectedTaskVersion,
            ["actorKind"] = actor.Kind.ToString(),
            ["actorSubjectId"] = actor.SubjectId,
            ["actorRoles"] = actor.Roles.OrderBy(role => role).Select(role => role.ToString()).ToArray(),
            ["operationKey"] = operationKey.Trim(),
            ["reason"] = reason.Trim(),
            ["editLeaseTokenHash"] = Hash(editLeaseToken),
            ["description"] = description?.Trim(),
            ["assigneeId"] = assigneeId
        };
        if (scheduledStage is not null || takesOverNextAction)
        {
            parts["scheduledStage"] = scheduledStage?.ToString();
            parts["takesOverNextAction"] = takesOverNextAction;
        }

        return Hash(JsonSerializer.Serialize(parts, SerializerOptions));
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
