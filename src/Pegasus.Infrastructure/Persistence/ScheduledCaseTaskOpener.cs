using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Opens the Case tasks that were waiting for a stage. Whatever moves a Case into a stage, the
/// save that records the move opens the Scheduled tasks of that Case the stage reaches (or has
/// passed), and a Case that closes cancels the ones still waiting so they cannot block its
/// Archive. It runs from the context's save, so no writer of the Case's state needs to know.
/// Each change is the system's own work: the task's version moves on and an
/// <c>ActionHistory</c> row records it; the Case's version is the move's own.
/// </summary>
internal static class ScheduledCaseTaskOpener
{
    internal const string ActorId = "scheduled-case-tasks";
    internal const string OpenedEvent = "case_task_opened";
    internal const string CancelledEvent = "case_task_cancelled";
    internal const string OpenedReason = "Opened: the Case reached the task's stage";
    internal const string ClosedReason = "Cancelled: the Case closed before the task's stage";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private static readonly ActionActor Actor = ActionActor.SystemWorker(ActorId);

    public static async Task ApplyAsync(PegasusDbContext context, CancellationToken cancellationToken)
    {
        context.ChangeTracker.DetectChanges();
        var moves = context.ChangeTracker.Entries<CaseWorkflowEntity>()
            .Where(entry => entry.State == EntityState.Modified
                && entry.Property(item => item.State).IsModified
                && !string.Equals(
                    entry.Property(item => item.State).OriginalValue,
                    entry.Entity.State,
                    StringComparison.Ordinal))
            .Select(entry => (entry.Entity.CaseId, entry.Entity.State))
            .ToArray();
        foreach (var (caseId, stateName) in moves)
        {
            await OpenForAsync(context, caseId, stateName, cancellationToken);
        }
    }

    /// <summary>
    /// Opens (or, for a closing stage, cancels) the Case's waiting tasks for
    /// one stage it has just entered: for a writer that moves a Case through
    /// more than one stage before its save, so each stage it passed opens its tasks.
    /// </summary>
    internal static async Task OpenForAsync(
        PegasusDbContext context, Guid caseId, string stateName, CancellationToken cancellationToken)
    {
        {
            if (!Enum.TryParse<CaseLifecycleState>(stateName, out var state))
            {
                return;
            }

            var closing = CaseLifecycleRules.IsTerminal(state);
            if (!closing && !CaseTaskSchedule.IsSchedulable(state))
            {
                return;
            }

            var waiting = await context.CaseTasks
                .Where(item => item.CaseId == caseId && item.State == nameof(CaseTaskState.Scheduled))
                .ToArrayAsync(cancellationToken);
            foreach (var task in waiting)
            {
                // A task a correction already cancelled in this save is tracked as Cancelled.
                if (task.State != nameof(CaseTaskState.Scheduled))
                {
                    continue;
                }

                if (!closing
                    && !(Enum.TryParse<CaseLifecycleState>(task.ScheduledStage, out var scheduled)
                        && CaseTaskSchedule.IsReached(scheduled, state)))
                {
                    continue;
                }

                var before = Snapshot(task);
                task.State = closing ? nameof(CaseTaskState.Cancelled) : nameof(CaseTaskState.Open);
                task.Version = checked(task.Version + 1);
                context.ActionHistory.Add(new()
                {
                    Id = Guid.NewGuid(),
                    AggregateType = "case_task",
                    AggregateId = task.Id.ToString("D"),
                    EventKind = closing ? CancelledEvent : OpenedEvent,
                    ActorKind = Actor.Kind.ToString(),
                    ActorSubjectId = Actor.SubjectId,
                    ActorRolesJson = "[]",
                    OccurredAtUtc = TimeProvider.System.GetUtcNow(),
                    Outcome = "Succeeded",
                    CorrelationId = $"{ActorId}:{task.Id:D}:{task.Version}",
                    Reason = closing ? ClosedReason : OpenedReason,
                    BeforeJson = before,
                    AfterJson = Snapshot(task),
                    PolicyVersion = "case-task-v1"
                });
            }
        }
    }

    private static string Snapshot(CaseTaskEntity task) =>
        JsonSerializer.Serialize(
            new { task.Id, task.CaseId, task.Description, task.AssigneeId, task.State, task.Version, task.ScheduledStage, task.TakesOverNextAction },
            SerializerOptions);
}
