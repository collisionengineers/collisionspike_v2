using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Workflow;

/// <summary>
/// Which rules an event or a changed fact sets off, and whether a matched
/// rule can do everything it says (operator, 4 December 2026).
/// </summary>
public sealed class PrincipalRulePolicyTests
{
    private static readonly Guid Hackney = new("00000000-0000-4000-8000-00000000f001");
    private static readonly Guid Other = new("00000000-0000-4000-8000-00000000f002");

    private static readonly PrincipalRuleFacts Inspection = new(CaseType.Inspection, CaseWorkKind.Primary);

    private static readonly PrincipalRuleCaseState Open = new(
        CaseLifecycleState.NotReady, false, false, false, false, false, false, false, false, false, false);

    private static PrincipalRule Rule(
        PrincipalRuleEvent? when = null,
        PrincipalRuleCondition? @if = null,
        IReadOnlyList<IReadOnlyList<PrincipalRuleCondition>>? onlyIf = null,
        bool on = true,
        params PrincipalRuleAction[] then) =>
        new(Guid.NewGuid(), on, when, @if, onlyIf ?? [],
            then.Length == 0 ? [new(PrincipalRuleActionKind.SetInspectionDateToday)] : then);

    private static PrincipalWorkflow Of(params PrincipalRule[] rules) => new(PrincipalWorkflow.CurrentVersion, [], rules);

    [Fact]
    public void AWhenRuleMatchesItsEventOnlyWhileItIsOn()
    {
        var on = Rule(PrincipalRuleEvent.ReviewReached);
        var off = Rule(PrincipalRuleEvent.ReviewReached, on: false);
        var other = Rule(PrincipalRuleEvent.CaseCreated);

        var matched = PrincipalRulePolicy.MatchWhen(Of(on, off, other), PrincipalRuleEvent.ReviewReached, Inspection);

        Assert.Equal(on.Id, Assert.Single(matched).Rule.Id);
    }

    [Fact]
    public void AnOnlyIfLimitsTheCasesARuleRunsOn()
    {
        var rule = Rule(PrincipalRuleEvent.ReviewReached, onlyIf: [[new(PrincipalRuleFact.InHire, [CaseInHire.Yes])]]);

        Assert.Empty(PrincipalRulePolicy.MatchWhen(Of(rule), PrincipalRuleEvent.ReviewReached, Inspection));
        Assert.Single(PrincipalRulePolicy.MatchWhen(
            Of(rule), PrincipalRuleEvent.ReviewReached, Inspection with { InHire = CaseInHire.Yes }));
    }

    [Fact]
    public void AnIfRuleRunsWhenItsFactBecomesTrueNotWhileItStaysTrue()
    {
        var rule = Rule(@if: new(PrincipalRuleFact.ClaimSource, [Hackney.ToString("D")]));
        var none = Inspection;
        var hackney = Inspection with { ClaimSourceId = Hackney };
        var other = Inspection with { ClaimSourceId = Other };

        Assert.Single(PrincipalRulePolicy.MatchIf(Of(rule), none, hackney));
        Assert.Single(PrincipalRulePolicy.MatchIf(Of(rule), other, hackney));
        Assert.Empty(PrincipalRulePolicy.MatchIf(Of(rule), hackney, hackney));
        Assert.Empty(PrincipalRulePolicy.MatchIf(Of(rule), hackney, other));
    }

    [Fact]
    public void ACaseCreatedWithTheFactGetsTheRule()
    {
        var rule = Rule(@if: new(PrincipalRuleFact.ImagesComplete, []));

        Assert.Single(PrincipalRulePolicy.MatchIfAtCreation(Of(rule), Inspection with { ImagesComplete = true }));
        Assert.Empty(PrincipalRulePolicy.MatchIfAtCreation(Of(rule), Inspection));
    }

    [Fact]
    public void ARunKeyIsPerRuleAndWorkForWhenAndPerRuleAndCaseForIf()
    {
        var rule = Guid.NewGuid();
        var caseId = Guid.NewGuid();

        Assert.NotEqual(PrincipalRulePolicy.WhenKey(rule, caseId), PrincipalRulePolicy.IfKey(rule, caseId));
        Assert.True(PrincipalRulePolicy.WhenKey(rule, caseId).Length <= 100);
    }

    [Fact]
    public void ARuleIsAllOrNothing()
    {
        var rule = Rule(
            PrincipalRuleEvent.ReviewReached,
            then: [new(PrincipalRuleActionKind.SetInHire, Value: CaseInHire.Yes), new(PrincipalRuleActionKind.SetInspectionDateToday)]);
        var match = Assert.Single(PrincipalRulePolicy.MatchWhen(Of(rule), PrincipalRuleEvent.ReviewReached, Inspection));

        var plan = PrincipalRulePolicy.Plan(match, Inspection, Open with { InspectionDateSetByPerson = true });

        Assert.False(plan.Applies);
        Assert.Empty(plan.Actions);
        Assert.Equal(PrincipalRulePolicy.SetByPersonReason, plan.RefusedBecause);
        Assert.Equal(2, PrincipalRulePolicy.Plan(match, Inspection, Open).Actions.Count);
    }

    [Fact]
    public void NothingRunsOnAClosedOrArchivedCase()
    {
        var match = Assert.Single(PrincipalRulePolicy.MatchWhen(
            Of(Rule(PrincipalRuleEvent.ReportSentReached)), PrincipalRuleEvent.ReportSentReached, Inspection));

        Assert.Equal(PrincipalRulePolicy.ClosedReason, PrincipalRulePolicy.Plan(match, Inspection, Open with { Archived = true }).RefusedBecause);
        Assert.Equal(
            PrincipalRulePolicy.ClosedReason,
            PrincipalRulePolicy.Plan(match, Inspection, Open with { State = CaseLifecycleState.PrincipalCancelled }).RefusedBecause);
    }

    [Fact]
    public void AStandaloneAuditsDateMovesOnlyWhenTheMatchedPartSaysAudit()
    {
        var audit = new PrincipalRuleFacts(CaseType.Audit, CaseWorkKind.Primary);
        PrincipalRuleCondition isAudit = new(PrincipalRuleFact.CaseType, [nameof(CaseType.Audit)]);
        PrincipalRuleCondition notInspection = new(PrincipalRuleFact.CaseType, [nameof(CaseType.Inspection)], Not: true);
        PrincipalRuleCondition inHire = new(PrincipalRuleFact.InHire, [CaseInHire.NotTold]);

        string? Refusal(PrincipalRule rule) =>
            PrincipalRulePolicy.Plan(
                Assert.Single(PrincipalRulePolicy.MatchWhen(Of(rule), PrincipalRuleEvent.ReportGenerated, audit)),
                audit,
                Open).RefusedBecause;

        Assert.Equal(PrincipalRulePolicy.StandaloneAuditDateReason, Refusal(Rule(PrincipalRuleEvent.ReportGenerated)));
        Assert.Equal(
            PrincipalRulePolicy.StandaloneAuditDateReason,
            Refusal(Rule(PrincipalRuleEvent.ReportGenerated, onlyIf: [[notInspection]])));
        Assert.Equal(
            PrincipalRulePolicy.StandaloneAuditDateReason,
            Refusal(Rule(PrincipalRuleEvent.ReportGenerated, onlyIf: [[inHire], [isAudit]])));
        Assert.Null(Refusal(Rule(PrincipalRuleEvent.ReportGenerated, onlyIf: [[isAudit]])));
    }

    [Fact]
    public void ReleaseHoldOnlyReleasesARulesHold()
    {
        var match = Assert.Single(PrincipalRulePolicy.MatchWhen(
            Of(Rule(PrincipalRuleEvent.ReviewReached, then: [new(PrincipalRuleActionKind.ReleaseHold)])),
            PrincipalRuleEvent.ReviewReached,
            Inspection));
        var held = Open with { State = CaseLifecycleState.Held };

        Assert.Equal(PrincipalRulePolicy.NotHeldByRuleReason, PrincipalRulePolicy.Plan(match, Inspection, held).RefusedBecause);
        Assert.True(PrincipalRulePolicy.Plan(
            match, Inspection, held with { HeldByRule = true, PreHoldState = CaseLifecycleState.Review }).Applies);
        Assert.Equal(
            PrincipalRulePolicy.NotHeldByRuleReason,
            PrincipalRulePolicy.Plan(match, Inspection, held with { HeldByRule = true }).RefusedBecause);
    }

    [Fact]
    public void EachActionIsCheckedAgainstTheCaseAsTheActionsBeforeItLeaveIt()
    {
        var holdThenRelease = Assert.Single(PrincipalRulePolicy.MatchWhen(
            Of(Rule(
                PrincipalRuleEvent.ReviewReached,
                then: [new(PrincipalRuleActionKind.PlaceOnHold, Text: "Wait"), new(PrincipalRuleActionKind.ReleaseHold)])),
            PrincipalRuleEvent.ReviewReached,
            Inspection));
        var holdTwice = Assert.Single(PrincipalRulePolicy.MatchWhen(
            Of(Rule(
                PrincipalRuleEvent.ReviewReached,
                then: [new(PrincipalRuleActionKind.PlaceOnHold, Text: "Wait"), new(PrincipalRuleActionKind.PlaceOnHold, Text: "Again")])),
            PrincipalRuleEvent.ReviewReached,
            Inspection));
        var returnThenAssign = Assert.Single(PrincipalRulePolicy.MatchWhen(
            Of(Rule(
                PrincipalRuleEvent.ReportSentReached,
                then: [new(PrincipalRuleActionKind.ReturnToReview), new(PrincipalRuleActionKind.AssignEngineer, TargetId: Guid.NewGuid())])),
            PrincipalRuleEvent.ReportSentReached,
            Inspection));
        var review = Open with { State = CaseLifecycleState.Review };

        Assert.True(PrincipalRulePolicy.Plan(holdThenRelease, Inspection, review).Applies);
        Assert.Equal(PrincipalRulePolicy.CannotHoldReason, PrincipalRulePolicy.Plan(holdTwice, Inspection, review).RefusedBecause);
        Assert.True(PrincipalRulePolicy.Plan(
            returnThenAssign, Inspection, Open with { State = CaseLifecycleState.ReportSent }).Applies);
    }
}
