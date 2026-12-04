using System.Globalization;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Pages.Administration.Contacts;

/// <summary>One Only if row as drawn or posted: the fact, is or is not, and the values chosen.</summary>
public sealed record WorkflowConditionDraft(PrincipalRuleFact Fact, bool Not, IReadOnlyList<string> Values);

/// <summary>
/// One Then row as drawn or posted. <see cref="Value"/> is the chosen code,
/// contact or Engineer, or the typed text; Due by keeps its date and its days
/// apart, as typed.
/// </summary>
public sealed record WorkflowActionDraft(
    PrincipalRuleActionKind Kind,
    string Value = "",
    bool Pin = false,
    string Date = "",
    string Days = "");

/// <summary>
/// The rule a Rules dialog edits, as the form posts it. <see cref="Begins"/>
/// is <c>When:{event}</c> or <c>If:{fact}</c>; an If fact's chosen values post
/// as <c>Begin.{fact}</c>. The rows post as <c>Cond.{group}.{row}.*</c> and
/// <c>Action.{row}.*</c>, as the sending rules' dialog posts its own. Nothing
/// is checked here: <see cref="PrincipalWorkflow.Normalize"/> refuses what is
/// wrong when the whole workflow is saved.
/// </summary>
public sealed record WorkflowRuleDraft(
    string Begins,
    IReadOnlyList<string> BeginValues,
    IReadOnlyList<IReadOnlyList<WorkflowConditionDraft>> OnlyIf,
    IReadOnlyList<WorkflowActionDraft> Then)
{
    public const string WhenPrefix = "When:";
    public const string IfPrefix = "If:";
    public const string BeginsField = "Begins";
    public const string ConditionPrefix = "Cond";
    public const string ActionPrefix = "Action";

    /// <summary>What And and Or add.</summary>
    public static WorkflowConditionDraft BlankCondition { get; } = new(PrincipalRuleFact.CaseType, false, []);

    /// <summary>What Add action adds.</summary>
    public static WorkflowActionDraft BlankAction { get; } = new(PrincipalRuleActionKind.AddCaseTask);

    /// <summary>A new rule: when Review is reached, one empty Case task, for every Case.</summary>
    public static WorkflowRuleDraft NewRule { get; } = new(
        WhenPrefix + PrincipalRuleEvent.ReviewReached, [], [], [BlankAction]);

    /// <summary>The event the rule begins with; null where it begins with a fact.</summary>
    public PrincipalRuleEvent? Event =>
        Begins.StartsWith(WhenPrefix, StringComparison.Ordinal)
            && Enum.TryParse<PrincipalRuleEvent>(Begins[WhenPrefix.Length..], out var value)
            && Enum.IsDefined(value)
                ? value
                : null;

    /// <summary>The fact the rule begins with; null where it begins with an event.</summary>
    public PrincipalRuleFact? Fact =>
        Begins.StartsWith(IfPrefix, StringComparison.Ordinal)
            && Enum.TryParse<PrincipalRuleFact>(Begins[IfPrefix.Length..], out var value)
            && Enum.IsDefined(value)
                ? value
                : null;

    public static WorkflowRuleDraft From(PrincipalRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new(
            rule.If is { } condition ? IfPrefix + condition.Fact : WhenPrefix + rule.When,
            rule.If?.Values ?? [],
            [.. rule.OnlyIf.Select(group => (IReadOnlyList<WorkflowConditionDraft>)
                [.. group.Select(item => new WorkflowConditionDraft(item.Fact, item.Not, item.Values))])],
            [.. rule.Then.Select(action => new WorkflowActionDraft(
                action.Kind,
                action.TargetId?.ToString("D") ?? action.Value ?? action.Text ?? string.Empty,
                action.Pin,
                action.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
                action.Days?.ToString(CultureInfo.InvariantCulture) ?? string.Empty))]);
    }

    /// <summary>The rule this draft stands for, under <paramref name="id"/>.</summary>
    public PrincipalRule ToRule(Guid id, bool on) =>
        new(
            id,
            on,
            Event,
            Fact is { } fact ? new PrincipalRuleCondition(fact, BeginValues) : null,
            [.. OnlyIf.Select(group => (IReadOnlyList<PrincipalRuleCondition>)
                [.. group.Select(item => new PrincipalRuleCondition(item.Fact, item.Values, item.Not))])],
            [.. Then.Select(ToAction)]);

    private static PrincipalRuleAction ToAction(WorkflowActionDraft action)
    {
        var typed = string.IsNullOrWhiteSpace(action.Value) ? null : action.Value;
        return action.Kind switch
        {
            PrincipalRuleActionKind.SetInHire
                or PrincipalRuleActionKind.SetRoadworthiness
                or PrincipalRuleActionKind.SetOutcome => new(action.Kind, Value: typed),
            PrincipalRuleActionKind.SetClaimSource
                or PrincipalRuleActionKind.SetRepairer
                or PrincipalRuleActionKind.AssignEngineer => new(
                    action.Kind, TargetId: Guid.TryParse(typed, out var target) ? target : null),
            PrincipalRuleActionKind.AddCaseTask
                or PrincipalRuleActionKind.RaiseAlert
                or PrincipalRuleActionKind.PlaceOnHold => new(action.Kind, Text: typed),
            PrincipalRuleActionKind.AddCaseNote => new(action.Kind, Text: typed, Pin: action.Pin),
            PrincipalRuleActionKind.SetDueBy => new(
                action.Kind,
                Date: DateOnly.TryParseExact(action.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date
                    : null,
                Days: int.TryParse(action.Days, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) ? days : null),
            _ => new(action.Kind)
        };
    }

    /// <summary>
    /// The draft a dialog form posted. Rows are read in the order of their
    /// numbers, so a row added in place under a higher number than the rest
    /// takes its place at the end of its group or list.
    /// </summary>
    public static WorkflowRuleDraft Read(IFormCollection form)
    {
        ArgumentNullException.ThrowIfNull(form);
        string[] Many(string name) => [.. form[name].Select(value => value ?? string.Empty).Where(value => value.Length > 0)];
        string One(string name) => form[name].ToString();

        var begins = One(BeginsField);
        var draft = new WorkflowRuleDraft(begins, [], [], []);
        var beginValues = draft.Fact is { } beginning ? Many($"{BeginsField}.{beginning}") : [];

        var conditions = new List<(int Group, int Row, WorkflowConditionDraft Condition)>();
        var actions = new List<(int Row, WorkflowActionDraft Action)>();
        foreach (var key in form.Keys)
        {
            var parts = key.Split('.');
            if (parts.Length == 4
                && parts[0] == ConditionPrefix
                && parts[3] == "Fact"
                && TryIndex(parts[1], out var group)
                && TryIndex(parts[2], out var row)
                && Enum.TryParse<PrincipalRuleFact>(One(key), out var fact)
                && Enum.IsDefined(fact))
            {
                var prefix = $"{ConditionPrefix}.{parts[1]}.{parts[2]}";
                conditions.Add((group, row, new(fact, One($"{prefix}.Not") == "true", Many($"{prefix}.{fact}"))));
            }
            else if (parts.Length == 3
                && parts[0] == ActionPrefix
                && parts[2] == "Kind"
                && TryIndex(parts[1], out var actionRow)
                && Enum.TryParse<PrincipalRuleActionKind>(One(key), out var kind)
                && Enum.IsDefined(kind))
            {
                var prefix = $"{ActionPrefix}.{parts[1]}";
                actions.Add((actionRow, new(
                    kind,
                    One($"{prefix}.{ValueField(kind)}").Trim(),
                    One($"{prefix}.Pin") == "true",
                    One($"{prefix}.Date"),
                    One($"{prefix}.Days"))));
            }
        }

        return new(
            begins,
            beginValues,
            [.. conditions
                .OrderBy(item => item.Group)
                .ThenBy(item => item.Row)
                .GroupBy(item => item.Group)
                .Select(group => (IReadOnlyList<WorkflowConditionDraft>)[.. group.Select(item => item.Condition)])],
            [.. actions.OrderBy(item => item.Row).Select(item => item.Action)]);
    }

    /// <summary>
    /// Which of a row's controls holds the value of <paramref name="kind"/>:
    /// every row draws them all, and only this one is read.
    /// </summary>
    public static string ValueField(PrincipalRuleActionKind kind) => kind switch
    {
        PrincipalRuleActionKind.SetInHire => "InHire",
        PrincipalRuleActionKind.SetRoadworthiness => "Roadworthiness",
        PrincipalRuleActionKind.SetOutcome => "Outcome",
        PrincipalRuleActionKind.SetClaimSource => "ClaimSource",
        PrincipalRuleActionKind.SetRepairer => "Repairer",
        PrincipalRuleActionKind.AssignEngineer => "Engineer",
        _ => "Text"
    };

    /// <summary>
    /// The draft with one row added or removed, as the dialog's And, Or, Add
    /// action and remove buttons post it without script: <c>and:{group}</c>,
    /// <c>or</c>, <c>action</c>, <c>remove-condition:{group}:{row}</c> and
    /// <c>remove-action:{row}</c>, numbered as drawn. A group left with no
    /// condition goes. Anything else leaves the draft as it is.
    /// </summary>
    public WorkflowRuleDraft Change(string? change)
    {
        var parts = (change ?? string.Empty).Split(':');
        var groups = OnlyIf.Select(group => group.ToList()).ToList();
        var actions = Then.ToList();
        switch (parts[0])
        {
            case "and" when parts.Length == 2 && TryIndex(parts[1], out var group) && group < groups.Count:
                groups[group].Add(BlankCondition);
                break;
            case "or" when parts.Length == 1:
                groups.Add([BlankCondition]);
                break;
            case "action" when parts.Length == 1:
                actions.Add(Event == PrincipalRuleEvent.ReportGenerated
                    ? new(PrincipalRuleActionKind.SetInspectionDateToday)
                    : BlankAction);
                break;
            case "remove-condition" when parts.Length == 3
                && TryIndex(parts[1], out var group)
                && TryIndex(parts[2], out var row)
                && group < groups.Count
                && row < groups[group].Count:
                groups[group].RemoveAt(row);
                if (groups[group].Count == 0)
                {
                    groups.RemoveAt(group);
                }
                break;
            case "remove-action" when parts.Length == 2 && TryIndex(parts[1], out var row) && row < actions.Count:
                actions.RemoveAt(row);
                break;
            default:
                return this;
        }

        return this with
        {
            OnlyIf = [.. groups.Select(group => (IReadOnlyList<WorkflowConditionDraft>)group)],
            Then = actions
        };
    }

    private static bool TryIndex(string value, out int index) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index < 10_000;
}

/// <summary>The dialog a Rules address opens.</summary>
public enum WorkflowDialog
{
    None,
    Rule,
    Remove
}
