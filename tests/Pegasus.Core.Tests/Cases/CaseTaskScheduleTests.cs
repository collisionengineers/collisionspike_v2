using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Cases;

public sealed class CaseTaskScheduleTests
{
    [Theory]
    [InlineData(CaseLifecycleState.Review, CaseLifecycleState.NotReady, false)]
    [InlineData(CaseLifecycleState.Review, CaseLifecycleState.Review, true)]
    [InlineData(CaseLifecycleState.Review, CaseLifecycleState.ReportPreparation, true)]
    [InlineData(CaseLifecycleState.ReportSent, CaseLifecycleState.ReportPreparation, false)]
    [InlineData(CaseLifecycleState.ReportSent, CaseLifecycleState.ReportSent, true)]
    [InlineData(CaseLifecycleState.NotReady, CaseLifecycleState.ReportSent, true)]
    [InlineData(CaseLifecycleState.Review, CaseLifecycleState.Held, false)]
    [InlineData(CaseLifecycleState.Review, CaseLifecycleState.PrincipalCancelled, false)]
    public void ATaskIsReachedAtItsStageOrBeyondIt(CaseLifecycleState scheduled, CaseLifecycleState current, bool reached) =>
        Assert.Equal(reached, CaseTaskSchedule.IsReached(scheduled, current));

    [Theory]
    [InlineData(CaseLifecycleState.NotReady, true)]
    [InlineData(CaseLifecycleState.Review, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, true)]
    [InlineData(CaseLifecycleState.ReportSent, true)]
    [InlineData(CaseLifecycleState.Held, false)]
    [InlineData(CaseLifecycleState.CreatedInError, false)]
    public void OnlyTheStagesACaseMovesThroughCanBeScheduled(CaseLifecycleState stage, bool schedulable) =>
        Assert.Equal(schedulable, CaseTaskSchedule.IsSchedulable(stage));

    [Theory]
    [InlineData(CaseLifecycleState.NotReady, true)]
    [InlineData(CaseLifecycleState.ReportSent, true)]
    [InlineData(CaseLifecycleState.Held, false)]
    [InlineData(CaseLifecycleState.PrincipalCancelled, false)]
    public void ATaskCanStandInForTheNextActionOnlyWhereTheCaseHasOne(CaseLifecycleState state, bool replaces)
    {
        var caseId = Guid.NewGuid();
        var workflow = new CaseWorkflowRecord(
            caseId, new CaseIdentity(caseId, "QDOS", 2031, 1, "QDOS31001"), state,
            null, null, null, null, null, null, null, 1);

        Assert.Equal(replaces, CaseTaskSchedule.CanReplaceNextAction(workflow));
    }

    [Fact]
    public void AnArchivedCaseHasNoNextActionToReplace()
    {
        var caseId = Guid.NewGuid();
        var workflow = new CaseWorkflowRecord(
            caseId, new CaseIdentity(caseId, "QDOS", 2031, 1, "QDOS31001"), CaseLifecycleState.ReportSent,
            null, null, null, null, null, null, null, 1)
        {
            Archive = new CaseArchive(DateTimeOffset.UnixEpoch, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), "Archived")
        };

        Assert.False(CaseTaskSchedule.CanReplaceNextAction(workflow));
    }

    [Fact]
    public void ACreateRequestForAStageACaseDoesNotMoveThroughIsRefused()
    {
        var request = Create(CaseLifecycleState.Held);

        Assert.Throws<ArgumentException>(() => CaseTaskRules.ValidateCreate(request));
        CaseTaskRules.ValidateCreate(Create(CaseLifecycleState.Review));
        CaseTaskRules.ValidateCreate(Create(null));
    }

    [Theory]
    [InlineData(CaseTaskState.Open, true)]
    [InlineData(CaseTaskState.Scheduled, true)]
    [InlineData(CaseTaskState.Completed, false)]
    [InlineData(CaseTaskState.Cancelled, false)]
    public void AScheduledTaskCanBeCancelledButOnlyAnOpenOneCompleted(CaseTaskState state, bool actionable)
    {
        var task = new CaseTaskRecord(Guid.NewGuid(), Guid.NewGuid(), "Chase", null, state, 0, 1);

        if (actionable)
        {
            CaseTaskRules.RequireOpenOrScheduled(task, "cancelled");
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => CaseTaskRules.RequireOpenOrScheduled(task, "cancelled"));
        }

        Assert.Equal(state == CaseTaskState.Open, Record(() => CaseTaskRules.RequireOpen(task, "completed")));
    }

    private static bool Record(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static CreateCaseTaskRequest Create(CaseLifecycleState? stage) => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        0,
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
        "create-scheduled",
        "Added from the Tasks section",
        "lease-token",
        "Chase the repairer",
        ScheduledStage: stage);
}
