using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tasks;

public enum CaseTaskState
{
    Open,
    Completed,
    Cancelled,

    /// <summary>
    /// Waiting for its stage: the task opens when the Case reaches the stage it was scheduled
    /// for (<see cref="CaseTaskRecord.ScheduledStage"/>). It is not open work: it blocks nothing
    /// and is not a Next action.
    /// </summary>
    Scheduled
}

public sealed record CaseTaskRecord(
    Guid Id,
    Guid CaseId,
    string Description,
    Guid? AssigneeId,
    CaseTaskState State,
    long Version,
    long CaseVersion,
    CaseLifecycleState? ScheduledStage = null,
    bool TakesOverNextAction = false);

/// <summary>
/// An open task as the Case's Next action lists it once Report sent is recorded: what it
/// is, and the task it links to in the Tasks dialog. <paramref name="TakesOverNextAction"/>
/// marks the one that is the Case's Next action in place of the computed step, and
/// <paramref name="Version"/> is the task's version, which completing it must quote.
/// </summary>
public sealed record CaseOpenTask(
    Guid Id,
    string Description,
    bool TakesOverNextAction = false,
    long Version = 0);

public sealed class CaseTaskVersionConflictException(
    Guid taskId,
    long expectedVersion,
    long actualVersion)
    : InvalidOperationException(
        $"Case task '{taskId}' is at version {actualVersion}, not expected version {expectedVersion}.")
{
    public Guid TaskId { get; } = taskId;
    public long ExpectedVersion { get; } = expectedVersion;
    public long ActualVersion { get; } = actualVersion;
}

public sealed record CaseTaskAssigneeStatus(
    bool Exists,
    bool IsEnabled);

public sealed record CreateCaseTaskRequest(
    Guid CaseId,
    Guid TaskId,
    long ExpectedCaseVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    string Description,
    Guid? AssigneeId = null,
    CaseLifecycleState? ScheduledStage = null,
    bool TakesOverNextAction = false);

public abstract record ExistingCaseTaskMutationRequest(
    Guid CaseId,
    Guid TaskId,
    long ExpectedCaseVersion,
    long ExpectedTaskVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken);

public sealed record AssignCaseTaskRequest(
    Guid CaseId,
    Guid TaskId,
    long ExpectedCaseVersion,
    long ExpectedTaskVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    Guid? AssigneeId)
    : ExistingCaseTaskMutationRequest(
        CaseId,
        TaskId,
        ExpectedCaseVersion,
        ExpectedTaskVersion,
        Actor,
        OperationKey,
        Reason,
        EditLeaseToken);

public sealed record CompleteCaseTaskRequest(
    Guid CaseId,
    Guid TaskId,
    long ExpectedCaseVersion,
    long ExpectedTaskVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken)
    : ExistingCaseTaskMutationRequest(
        CaseId,
        TaskId,
        ExpectedCaseVersion,
        ExpectedTaskVersion,
        Actor,
        OperationKey,
        Reason,
        EditLeaseToken);

public sealed record CancelCaseTaskRequest(
    Guid CaseId,
    Guid TaskId,
    long ExpectedCaseVersion,
    long ExpectedTaskVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken)
    : ExistingCaseTaskMutationRequest(
        CaseId,
        TaskId,
        ExpectedCaseVersion,
        ExpectedTaskVersion,
        Actor,
        OperationKey,
        Reason,
        EditLeaseToken);

/// <summary>
/// Atomic persistence port for case-task mutations. Implementations own the case/task
/// concurrency checks, active edit-lease check, idempotent replay and permanent history write.
/// </summary>
public interface ICaseTaskStore
{
    Task<bool> HasOperationAsync(
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken);

    Task<CaseTaskRecord> CreateAsync(
        CreateCaseTaskRequest request,
        CancellationToken cancellationToken);

    Task<CaseTaskRecord> AssignAsync(
        AssignCaseTaskRequest request,
        CancellationToken cancellationToken);

    Task<CaseTaskRecord> CompleteAsync(
        CompleteCaseTaskRequest request,
        CancellationToken cancellationToken);

    Task<CaseTaskRecord> CancelAsync(
        CancelCaseTaskRequest request,
        CancellationToken cancellationToken);
}

public interface ICaseTaskQueries
{
    Task<IReadOnlyList<CaseTaskRecord>> ListAsync(
        Guid caseId,
        CancellationToken cancellationToken);

    /// <summary>Whether the Case has at least one open task, without listing them.</summary>
    Task<bool> HasOpenAsync(
        Guid caseId,
        CancellationToken cancellationToken);

    /// <summary>
    /// The Case's open task that takes over its Next action: the oldest when several do; null
    /// when none does.
    /// </summary>
    Task<CaseOpenTask?> FindTakeoverAsync(
        Guid caseId,
        CancellationToken cancellationToken);
}

public interface ICaseTaskAssigneeDirectory
{
    Task<CaseTaskAssigneeStatus> GetAsync(
        Guid staffId,
        CancellationToken cancellationToken);
}

public interface ICreateCaseTask
{
    Task<CaseTaskRecord> ExecuteAsync(
        CreateCaseTaskRequest request,
        CancellationToken cancellationToken);
}

public interface IAssignCaseTask
{
    Task<CaseTaskRecord> ExecuteAsync(
        AssignCaseTaskRequest request,
        CancellationToken cancellationToken);
}

public interface ICompleteCaseTask
{
    Task<CaseTaskRecord> ExecuteAsync(
        CompleteCaseTaskRequest request,
        CancellationToken cancellationToken);
}

public interface ICancelCaseTask
{
    Task<CaseTaskRecord> ExecuteAsync(
        CancelCaseTaskRequest request,
        CancellationToken cancellationToken);
}

/// <summary>The recorded reasons for tasks that Pegasus creates rather than staff.</summary>
public static class CaseTaskReasons
{
    /// <summary>
    /// The reason on a task created when Report sent is recorded, from the after-send list
    /// the delivery froze from the Principal's sending rules.
    /// </summary>
    public const string ReportSent = "Report sent: after-send task from the Principal's sending rules";
}
