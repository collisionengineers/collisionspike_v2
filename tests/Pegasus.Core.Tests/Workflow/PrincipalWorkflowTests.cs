using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Workflow;

/// <summary>
/// A Principal's workflow as stored: what Normalize accepts and refuses, and
/// how the stored text reads back (operator, 4 December 2026).
/// </summary>
public sealed class PrincipalWorkflowTests
{
    private static readonly Guid RuleId = new("00000000-0000-4000-8000-00000000a001");
    private static readonly Guid OtherRuleId = new("00000000-0000-4000-8000-00000000a002");
    private const string ContactId = "00000000-0000-4000-8000-00000000f001";

    private static PrincipalRuleAction DateToday() => new(PrincipalRuleActionKind.SetInspectionDateToday);

    private static PrincipalRule When(
        PrincipalRuleEvent when, PrincipalRuleAction? action = null, Guid? id = null) =>
        new(id ?? RuleId, true, when, null, [], [action ?? DateToday()]);

    private static PrincipalRule If(PrincipalRuleCondition condition, PrincipalRuleAction? action = null) =>
        new(RuleId, true, null, condition, [], [action ?? new(PrincipalRuleActionKind.AddCaseTask, Text: "Check it")]);

    private static PrincipalWorkflow With(params PrincipalRule[] rules) => new(PrincipalWorkflow.CurrentVersion, [], rules);

    private static PrincipalWorkflowRule Refusal(PrincipalWorkflow workflow) =>
        Assert.Throws<PrincipalWorkflowException>(() => PrincipalWorkflow.Normalize(workflow)).Rule;

    [Fact]
    public void TheStandardStoresNothingAndNothingReadsAsTheStandard()
    {
        Assert.Null(PrincipalWorkflow.ToStoredText(PrincipalWorkflow.Standard));
        Assert.True(PrincipalWorkflow.FromStoredText(null).IsStandard);
        Assert.True(PrincipalWorkflow.FromStoredText("  ").IsStandard);
    }

    [Fact]
    public void AStoredWorkflowReadsBackAsTheSameValue()
    {
        var workflow = new PrincipalWorkflow(
            PrincipalWorkflow.CurrentVersion,
            [
                new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired),
                new(PrincipalRequirement.AccidentCircumstances, PrincipalRequirementSetting.NotRequired),
                new(PrincipalRequirement.InHireTold, PrincipalRequirementSetting.Required)
            ],
            [
                When(PrincipalRuleEvent.RepairSpecificationComplete),
                new(
                    OtherRuleId,
                    false,
                    null,
                    new(PrincipalRuleFact.ClaimSource, [ContactId]),
                    [[new(PrincipalRuleFact.CaseType, ["Inspection"])]],
                    [
                        new(PrincipalRuleActionKind.AddCaseTask, Text: "Hackney job"),
                        new(PrincipalRuleActionKind.SetDueBy, Days: 3),
                        new(PrincipalRuleActionKind.SetInHire, Value: "Yes")
                    ])
            ]);

        var text = PrincipalWorkflow.ToStoredText(workflow);
        var read = PrincipalWorkflow.FromStoredText(text);

        Assert.NotNull(text);
        Assert.Contains("\"version\":1", text, StringComparison.Ordinal);
        Assert.Equal(PrincipalWorkflow.Normalize(workflow), read);
        Assert.Equal(PrincipalRequirementSetting.NotRequired, read.SettingFor(PrincipalRequirement.Images));
        Assert.Null(read.SettingFor(PrincipalRequirement.Instructions));
        Assert.True(read.Rules[1].BeginsWithIf);
        Assert.False(read.Rules[1].On);
        Assert.Equal("Hackney job", read.Rules[1].Then[0].Text);
    }

    [Fact]
    public void RequirementsAreStoredInOneOrderWhateverWasPosted()
    {
        PrincipalRequirementChoice images = new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired);
        PrincipalRequirementChoice date = new(PrincipalRequirement.InspectionDate, PrincipalRequirementSetting.Required);

        Assert.Equal(
            PrincipalWorkflow.ToStoredText(new(PrincipalWorkflow.CurrentVersion, [images, date], [])),
            PrincipalWorkflow.ToStoredText(new(PrincipalWorkflow.CurrentVersion, [date, images], [])));
    }

    [Fact]
    public void AnotherVersionIsRefusedOnReadAndOnSave()
    {
        var refused = Assert.Throws<PrincipalWorkflowException>(
            () => PrincipalWorkflow.FromStoredText("{\"version\":2,\"requirements\":[],\"rules\":[]}"));

        Assert.Equal(PrincipalWorkflowRule.UnknownVersion, refused.Rule);
        Assert.Equal(PrincipalWorkflowRule.UnknownVersion, Refusal(new(2, [], [])));
        Assert.Throws<PrincipalWorkflowException>(() => PrincipalWorkflow.FromStoredText("{\"rules\":[]}"));
    }

    [Fact]
    public void AnExtraCanBeRequiredButNotRelaxed()
    {
        var relaxed = new PrincipalWorkflow(
            PrincipalWorkflow.CurrentVersion,
            [new(PrincipalRequirement.InHireTold, PrincipalRequirementSetting.NotRequired)],
            []);

        Assert.Equal(PrincipalWorkflowRule.RequirementCannotBeRelaxed, Refusal(relaxed));
    }

    [Fact]
    public void AnInstructionItemCanBeRelaxedButNotRequiredAgain()
    {
        var required = new PrincipalWorkflow(
            PrincipalWorkflow.CurrentVersion,
            [new(PrincipalRequirement.AccidentCircumstances, PrincipalRequirementSetting.Required)],
            []);

        Assert.Equal(PrincipalWorkflowRule.ItemAlreadyRequired, Refusal(required));
    }

    [Fact]
    public void ARequirementIsChosenOnce()
    {
        var twice = new PrincipalWorkflow(
            PrincipalWorkflow.CurrentVersion,
            [
                new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired),
                new(PrincipalRequirement.Images, PrincipalRequirementSetting.Required)
            ],
            []);

        Assert.Equal(PrincipalWorkflowRule.RepeatedRequirement, Refusal(twice));
    }

    [Fact]
    public void ARuleHasItsOwnIdAndExactlyOneBeginning()
    {
        Assert.Equal(
            PrincipalWorkflowRule.RepeatedRuleId,
            Refusal(With(When(PrincipalRuleEvent.CaseCreated), When(PrincipalRuleEvent.ReviewReached))));
        Assert.Equal(
            PrincipalWorkflowRule.MissingRuleId,
            Refusal(With(When(PrincipalRuleEvent.CaseCreated, id: Guid.Empty))));
        Assert.Equal(
            PrincipalWorkflowRule.NoBeginning,
            Refusal(With(new PrincipalRule(RuleId, true, null, null, [], [DateToday()]))));
        Assert.Equal(
            PrincipalWorkflowRule.TwoBeginnings,
            Refusal(With(new PrincipalRule(
                RuleId, true, PrincipalRuleEvent.CaseCreated, new(PrincipalRuleFact.ImagesComplete, []), [], [DateToday()]))));
    }

    [Fact]
    public void ARuleNeedsAnAction()
    {
        Assert.Equal(
            PrincipalWorkflowRule.NoActions,
            Refusal(With(new PrincipalRule(RuleId, true, PrincipalRuleEvent.CaseCreated, null, [], []))));
    }

    [Fact]
    public void AnIfBeginsWhenAFactBecomesTrueNeverWhenItIsAbsent()
    {
        var notInHire = If(new(PrincipalRuleFact.InHire, ["Yes"], Not: true));

        Assert.Equal(PrincipalWorkflowRule.IfMustBePositive, Refusal(With(notInHire)));
    }

    [Fact]
    public void ATrueOrFalseFactCarriesNoValues()
    {
        var normalized = PrincipalWorkflow.Normalize(With(If(new(PrincipalRuleFact.PreviousTotalLoss, ["anything"]))));

        Assert.Empty(normalized.Rules[0].If!.Values);
    }

    [Fact]
    public void AnOnlyIfNamesOnlyFactsEveryEventHas()
    {
        var rule = When(PrincipalRuleEvent.ReviewReached) with
        {
            OnlyIf = [[new(PrincipalRuleFact.GarageAuthorised, [])]]
        };

        Assert.Equal(PrincipalWorkflowRule.FactNotForOnlyIf, Refusal(With(rule)));
    }

    [Fact]
    public void ValuesAreCheckedAgainstTheirFact()
    {
        Assert.Equal(
            PrincipalWorkflowRule.UnknownValue,
            Refusal(With(If(new(PrincipalRuleFact.Outcome, ["written_off"])))));
        Assert.Equal(
            PrincipalWorkflowRule.UnknownValue,
            Refusal(With(If(new(PrincipalRuleFact.CaseType, ["Triage"])))));
        Assert.Equal(
            PrincipalWorkflowRule.UnknownValue,
            Refusal(With(If(new(PrincipalRuleFact.ClaimSource, ["Hackney"])))));
        Assert.Equal(
            PrincipalWorkflowRule.EmptyCondition,
            Refusal(With(If(new(PrincipalRuleFact.InHire, [" "])))));
    }

    [Fact]
    public void AContactIsStoredInOneFormAndOnce()
    {
        var upper = ContactId.ToUpperInvariant();
        var normalized = PrincipalWorkflow.Normalize(With(If(new(PrincipalRuleFact.ClaimSource, [upper, ContactId]))));

        Assert.Equal(ContactId, Assert.Single(normalized.Rules[0].If!.Values));
    }

    [Fact]
    public void AnAlertANoteAndAnEngineerNotificationAreKeptAsWritten()
    {
        var actions = PrincipalWorkflow.Normalize(With(new PrincipalRule(
            RuleId, true, PrincipalRuleEvent.CaseCreated, null, [],
            [
                new(PrincipalRuleActionKind.RaiseAlert, Text: " Look "),
                new(PrincipalRuleActionKind.AddCaseNote, Text: "Call them", Pin: true),
                new(PrincipalRuleActionKind.NotifyEngineer, Text: "ignored")
            ]))).Rules[0].Then;

        Assert.Equal(PrincipalRuleActionKind.RaiseAlert, actions[0].Kind);
        Assert.True(actions[1].Pin);
        Assert.Equal(new PrincipalRuleAction(PrincipalRuleActionKind.NotifyEngineer), actions[2]);
    }

    [Fact]
    public void TheGeneratedReportAllowsOnlyTheInspectionDate()
    {
        var task = new PrincipalRuleAction(PrincipalRuleActionKind.AddCaseTask, Text: "Check");

        Assert.Equal(
            PrincipalWorkflowRule.ActionNotForEvent,
            Refusal(With(When(PrincipalRuleEvent.ReportGenerated, task))));
        Assert.Single(PrincipalWorkflow.Normalize(With(When(PrincipalRuleEvent.ReportGenerated))).Rules);
    }

    [Fact]
    public void EachActionCarriesOnlyWhatItsKindUses()
    {
        var normalized = PrincipalWorkflow.Normalize(With(When(
            PrincipalRuleEvent.CaseCreated,
            new(PrincipalRuleActionKind.SetInspectionDateToday, Value: "x", Text: "y", Days: 2))));

        Assert.Equal(new PrincipalRuleAction(PrincipalRuleActionKind.SetInspectionDateToday), normalized.Rules[0].Then[0]);
    }

    [Fact]
    public void ActionsAreRefusedWithoutWhatTheyNeed()
    {
        PrincipalWorkflowRule For(PrincipalRuleAction action) =>
            Refusal(With(When(PrincipalRuleEvent.CaseCreated, action)));

        Assert.Equal(PrincipalWorkflowRule.ValueRequired, For(new(PrincipalRuleActionKind.SetInHire)));
        Assert.Equal(PrincipalWorkflowRule.UnknownValue, For(new(PrincipalRuleActionKind.SetInHire, Value: "Maybe")));
        Assert.Equal(PrincipalWorkflowRule.UnknownValue, For(new(PrincipalRuleActionKind.SetRoadworthiness, Value: "fine")));
        Assert.Equal(PrincipalWorkflowRule.TargetRequired, For(new(PrincipalRuleActionKind.AssignEngineer)));
        Assert.Equal(PrincipalWorkflowRule.TextRequired, For(new(PrincipalRuleActionKind.PlaceOnHold, Text: " ")));
        Assert.Equal(
            PrincipalWorkflowRule.TextTooLong,
            For(new(PrincipalRuleActionKind.PlaceOnHold, Text: new string('a', PrincipalWorkflow.MaximumHoldReasonLength + 1))));
        Assert.Equal(PrincipalWorkflowRule.TextRequired, For(new(PrincipalRuleActionKind.PlaceOnHold)));
    }

    [Fact]
    public void ATaskHasNoLengthLimit()
    {
        var text = new string('a', PrincipalWorkflow.MaximumNoteLength + 1);
        var normalized = PrincipalWorkflow.Normalize(With(When(
            PrincipalRuleEvent.CaseCreated, new(PrincipalRuleActionKind.AddCaseTask, Text: text))));

        Assert.Equal(text, normalized.Rules[0].Then[0].Text);
    }

    [Fact]
    public void DueByTakesADateOrADayCountNotBoth()
    {
        PrincipalWorkflowRule For(PrincipalRuleAction action) =>
            Refusal(With(When(PrincipalRuleEvent.CaseCreated, action)));

        Assert.Equal(PrincipalWorkflowRule.DueByNeedsOneOfDateOrDays, For(new(PrincipalRuleActionKind.SetDueBy)));
        Assert.Equal(
            PrincipalWorkflowRule.DueByNeedsOneOfDateOrDays,
            For(new(PrincipalRuleActionKind.SetDueBy, Date: new DateOnly(2026, 12, 24), Days: 3)));
        Assert.Equal(
            PrincipalWorkflowRule.DaysOutOfRange,
            For(new(PrincipalRuleActionKind.SetDueBy, Days: PrincipalWorkflow.MaximumDueByDays + 1)));
    }

    [Fact]
    public void NoForbiddenActionCanBeStored()
    {
        // Close case, Mark report sent, sending, the agreed fee and the salvage value (operator, 4 December 2026).
        var names = Enum.GetNames<PrincipalRuleActionKind>();

        Assert.DoesNotContain(names, name => name.Contains("Close", StringComparison.Ordinal)
            || name.Contains("Send", StringComparison.Ordinal)
            || name.Contains("Sent", StringComparison.Ordinal)
            || name.Contains("Chase", StringComparison.Ordinal)
            || name.Contains("Fee", StringComparison.Ordinal)
            || name.Contains("Salvage", StringComparison.Ordinal)
            || name.Contains("PhotoLink", StringComparison.Ordinal));
        Assert.Throws<System.Text.Json.JsonException>(() => PrincipalWorkflow.FromStoredText(
            "{\"version\":1,\"requirements\":[],\"rules\":[{\"id\":\"" + RuleId
            + "\",\"on\":true,\"when\":\"CaseCreated\",\"onlyIf\":[],\"then\":[{\"kind\":\"CloseCase\"}]}]}"));
    }

    [Fact]
    public void ARuleSetsEachValueOnceAndInHireOnlyToYesOrNo()
    {
        var twice = new PrincipalRule(
            RuleId, true, PrincipalRuleEvent.ReviewReached, null, [],
            [new(PrincipalRuleActionKind.SetOutcome, Value: "repairable"), new(PrincipalRuleActionKind.SetOutcome, Value: "total_loss")]);
        var twoTasks = new PrincipalRule(
            RuleId, true, PrincipalRuleEvent.ReviewReached, null, [],
            [new(PrincipalRuleActionKind.AddCaseTask, Text: "One"), new(PrincipalRuleActionKind.AddCaseTask, Text: "Two")]);
        var notTold = new PrincipalRule(
            RuleId, true, PrincipalRuleEvent.ReviewReached, null, [],
            [new(PrincipalRuleActionKind.SetInHire, Value: CaseInHire.NotTold)]);

        Assert.Equal(PrincipalWorkflowRule.RepeatedSet, Refusal(With(twice)));
        Assert.Equal(2, PrincipalWorkflow.Normalize(With(twoTasks)).Rules[0].Then.Count);
        Assert.Equal(PrincipalWorkflowRule.UnknownValue, Refusal(With(notTold)));
    }
}
