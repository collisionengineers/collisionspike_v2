using Pegasus.Core.Cases;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;
using Pegasus.Web.Pages.Cases;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The New task dialog's When choice as the page reads it, and the Next action a task that
/// takes it over gives.
/// </summary>
public sealed class CaseTaskScheduleWebTests
{
    [Theory]
    [InlineData(null, null, false, null, false)]
    [InlineData("ordinary", "ReportSent", true, null, false)]
    [InlineData("current", null, false, null, true)]
    [InlineData("stage", "ReportSent", false, CaseLifecycleState.ReportSent, false)]
    [InlineData("stage", "Review", true, CaseLifecycleState.Review, true)]
    [InlineData("stage:ReportSent", null, false, CaseLifecycleState.ReportSent, false)]
    [InlineData("stage:Review", "NotReady", true, CaseLifecycleState.Review, true)]
    public void TheWhenChoiceMeansTheStageAndTheTakeoverItPosts(
        string? when,
        string? stage,
        bool takeOver,
        CaseLifecycleState? expectedStage,
        bool expectedTakeOver)
    {
        var (parsedStage, parsedTakeOver) = CaseTaskWhen.Parse(when, stage, takeOver);

        Assert.Equal(expectedStage, parsedStage);
        Assert.Equal(expectedTakeOver, parsedTakeOver);
    }

    [Theory]
    [InlineData("stage", "Held")]
    [InlineData("stage", "PrincipalCancelled")]
    [InlineData("stage", "99")]
    [InlineData("stage", null)]
    [InlineData("stage:Held", null)]
    [InlineData("stage:", null)]
    [InlineData("later", null)]
    public void AChoiceTheDialogDoesNotOfferIsRefused(string when, string? stage) =>
        Assert.Throws<ArgumentException>(() => CaseTaskWhen.Parse(when, stage, false));

    [Fact]
    public void TheStageChoicesAreTheStagesACaseMovesThroughInTheirOwnWords() =>
        Assert.Equal(
            [("NotReady", "Not ready"), ("Review", "Review"), ("ReportPreparation", "With Engineer"), ("ReportSent", "Report sent")],
            CaseTaskWhen.StageChoices);

    [Fact]
    public void AnOpenTaskThatTakesOverIsTheNextActionOfACaseThatHasOne()
    {
        var takeover = new CaseOpenTask(Guid.NewGuid(), "Phone the garage", true, 2);

        var step = NextAction(CaseLifecycleState.Review, takeover);

        Assert.NotNull(step);
        Assert.Equal("Phone the garage", step.Label);
        Assert.Same(takeover, step.TakeoverTask);
        Assert.False(step.OpensAssignEngineer);
    }

    [Fact]
    public void WithoutATakeoverTheComputedStepStands()
    {
        var step = NextAction(CaseLifecycleState.Review, null);

        Assert.NotNull(step);
        Assert.True(step.OpensAssignEngineer);
        Assert.Null(step.TakeoverTask);
    }

    [Fact]
    public void ReleaseHoldStaysTheStepOfAHeldCase()
    {
        var step = NextAction(
            CaseLifecycleState.Held,
            new CaseOpenTask(Guid.NewGuid(), "Phone the garage", true, 2),
            holdReason: "Awaiting the claimant");

        Assert.NotNull(step);
        Assert.Null(step.TakeoverTask);
        Assert.Equal(OperatorLabels.CaseStage(CaseLifecycleState.Held), step.Label);
        Assert.Equal("Awaiting the claimant", step.HoldReason);
    }

    [Fact]
    public void AClosedCaseHasNoNextActionWhateverTasksItHas()
    {
        var step = NextAction(CaseLifecycleState.PrincipalCancelled, new CaseOpenTask(Guid.NewGuid(), "Phone the garage", true, 2));

        Assert.Null(step);
    }

    private static CaseNextActionStep? NextAction(
        CaseLifecycleState state, CaseOpenTask? takeover, string? holdReason = null)
    {
        var caseId = Guid.NewGuid();
        var workflow = new CaseWorkflowRecord(
            caseId, new CaseIdentity(caseId, "QDOS", 2031, 1, "QDOS31001"), state,
            null, null, null, null, null, null, null, 1)
        {
            HoldReason = holdReason
        };
        return CaseNextAction.Of(
            workflow,
            CaseType.Inspection,
            null,
            "Add the vehicle registration",
            [],
            _ => null,
            null,
            false,
            takeoverTask: takeover);
    }
}
