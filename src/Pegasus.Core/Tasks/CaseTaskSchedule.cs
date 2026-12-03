using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tasks;

/// <summary>
/// When a scheduled Case task opens. A task is scheduled for one of the Case's stages, in
/// the order a Case moves through them; it opens as the Case reaches that stage, or one
/// beyond it, and one scheduled for a stage the Case is already at or past opens at once.
/// A Held Case has no place in that order, so a task scheduled on it waits.
/// </summary>
public static class CaseTaskSchedule
{
    /// <summary>The stages a task can be scheduled for, in order.</summary>
    public static IReadOnlyList<CaseLifecycleState> Stages { get; } =
        [CaseLifecycleState.NotReady, CaseLifecycleState.Review, CaseLifecycleState.ReportPreparation, CaseLifecycleState.ReportSent];

    public static bool IsSchedulable(CaseLifecycleState stage) => RankOf(stage) >= 0;

    /// <summary>Whether a Case at <paramref name="current"/> has reached <paramref name="scheduled"/>.</summary>
    public static bool IsReached(CaseLifecycleState scheduled, CaseLifecycleState current)
    {
        var target = RankOf(scheduled);
        var at = RankOf(current);
        return target >= 0 && at >= 0 && at >= target;
    }

    /// <summary>
    /// Whether an open task can stand in for the Case's Next action: not on a Case that is closed
    /// or archived (it has none) and not on a Held one, whose Release Hold stays the step.
    /// </summary>
    public static bool CanReplaceNextAction(CaseWorkflowRecord workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return workflow.Archive is null
            && !CaseLifecycleRules.IsTerminal(workflow.State)
            && workflow.State != CaseLifecycleState.Held;
    }

    private static int RankOf(CaseLifecycleState state) => state switch
    {
        CaseLifecycleState.NotReady => 0,
        CaseLifecycleState.Review => 1,
        CaseLifecycleState.ReportPreparation => 2,
        CaseLifecycleState.ReportSent => 3,
        _ => -1
    };
}
