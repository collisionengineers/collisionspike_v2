using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Actors;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Administration.Contacts;

/// <summary>The Rules tab panel a save belongs to.</summary>
public enum WorkflowPanel
{
    None,
    Requirements,
    Rules
}

/// <summary>
/// The Rules tab's two sections above the sending rules (round v62): what the
/// Principal needs before Review, and its rules. Every save posts the whole
/// workflow, its own change made to the workflow as stored, as the sending
/// rules do; <see cref="PrincipalWorkflow.Normalize"/> is the one check.
/// </summary>
public sealed partial class EditModel
{
    // A rule's dialogs open by address on the tab, as the sending rules' do:
    // ?whenRule=new, ?whenRule={number from 1} and ?removeWhen={number}.
    [BindProperty(SupportsGet = true, Name = "whenRule")] public string? WorkflowRuleKey { get; set; }
    [BindProperty(SupportsGet = true, Name = "removeWhen")] public string? WorkflowRemoveKey { get; set; }
    [BindProperty] public string? WorkflowOperationKey { get; set; } = NewOperationKey();
    [BindProperty] public string? WorkflowDraftChange { get; set; }
    [BindProperty] public int WorkflowRuleNumber { get; set; }
    [BindProperty] public int WorkflowMoveBy { get; set; }

    // A panel's notice and refusal show at the top of that panel.
    [TempData] public string? RequirementsStatus { get; set; }
    [TempData] public string? RulesStatus { get; set; }
    /// <summary>The panel whose save was refused, so no other panel draws its sentence.</summary>
    public WorkflowPanel RefusedPanel { get; private set; }

    public PrincipalWorkflow Workflow { get; private set; } = PrincipalWorkflow.Standard;
    public WorkflowDialog WorkflowDialog { get; private set; }
    public int? WorkflowRuleIndex { get; private set; }
    public WorkflowRuleDraft? WorkflowDraft { get; private set; }

    /// <summary>The office's standard, which the requirement rows read beside the Principal's choice.</summary>
    public CaseWorkflowConfiguration? StandardConfiguration { get; private set; }

    /// <summary>The requirement choices as posted, kept when a save is refused; else the stored ones.</summary>
    public IReadOnlyDictionary<PrincipalRequirement, PrincipalRequirementSetting> RequirementChoices { get; private set; } =
        new Dictionary<PrincipalRequirement, PrincipalRequirementSetting>();

    /// <summary>The Engineers a rule may assign; read only where that action is offered.</summary>
    public IReadOnlyList<CaseEngineerChoice> WorkflowEngineers { get; private set; } = [];

    /// <summary>The requirements in the order the section lists them.</summary>
    public static IReadOnlyList<PrincipalRequirement> RequirementOrder { get; } =
    [
        PrincipalRequirement.Instructions,
        PrincipalRequirement.ClaimantName,
        PrincipalRequirement.ClaimNumber,
        PrincipalRequirement.VehicleMake,
        PrincipalRequirement.VehicleModel,
        PrincipalRequirement.AccidentCircumstances,
        PrincipalRequirement.IncidentDate,
        PrincipalRequirement.InspectionAddress,
        PrincipalRequirement.Images,
        PrincipalRequirement.InspectionDate,
        PrincipalRequirement.InHireTold
    ];

    /// <summary>The actions this release carries out; a list never offers one the save would refuse.</summary>
    public static IReadOnlyList<PrincipalRuleActionKind> OfferedActions { get; } =
        [.. Enum.GetValues<PrincipalRuleActionKind>().Where(PrincipalRulePolicy.IsBuilt)];

    /// <summary>An instruction item: one of the ordinary items Instructions covers.</summary>
    public static bool IsInstructionItem(PrincipalRequirement requirement) =>
        PrincipalReviewRequirements.ItemFields.ContainsKey(requirement);

    /// <summary>
    /// What a requirement may be set to: a choice that would change nothing is
    /// not offered, so an item can only be dropped and an extra only asked for.
    /// </summary>
    public static IReadOnlyList<PrincipalRequirementSetting> Choices(PrincipalRequirement requirement) =>
        IsInstructionItem(requirement) ? [PrincipalRequirementSetting.NotRequired]
        : PrincipalWorkflow.Extras.Contains(requirement) ? [PrincipalRequirementSetting.Required]
        : [PrincipalRequirementSetting.Required, PrincipalRequirementSetting.NotRequired];

    /// <summary>The standard's answer for a requirement: the office's two switches, every item, neither extra.</summary>
    public bool StandardRequires(PrincipalRequirement requirement) => requirement switch
    {
        PrincipalRequirement.Instructions => StandardConfiguration?.RequireInstructions ?? true,
        PrincipalRequirement.Images => StandardConfiguration?.RequireImages ?? true,
        _ when PrincipalWorkflow.Extras.Contains(requirement) => false,
        _ => StandardConfiguration?.RequireInstructions ?? true
    };

    /// <summary>Whether a requirement applies once the Principal's choice is laid over the standard.</summary>
    public bool Applies(PrincipalRequirement requirement) =>
        RequirementChoices.TryGetValue(requirement, out var setting)
            ? setting == PrincipalRequirementSetting.Required
            : StandardRequires(requirement);

    public Task<IActionResult> OnPostSaveRequirementsAsync(Guid id, CancellationToken cancellationToken) =>
        SaveWorkflowAsync(id, WorkflowSave.Requirements, cancellationToken);

    public Task<IActionResult> OnPostSaveWhenRuleAsync(Guid id, CancellationToken cancellationToken) =>
        SaveWorkflowAsync(id, WorkflowSave.Rule, cancellationToken);

    public Task<IActionResult> OnPostRemoveWhenRuleAsync(Guid id, CancellationToken cancellationToken) =>
        SaveWorkflowAsync(id, WorkflowSave.Remove, cancellationToken);

    public Task<IActionResult> OnPostMoveWhenRuleAsync(Guid id, CancellationToken cancellationToken) =>
        SaveWorkflowAsync(id, WorkflowSave.Move, cancellationToken);

    public Task<IActionResult> OnPostToggleWhenRuleAsync(Guid id, CancellationToken cancellationToken) =>
        SaveWorkflowAsync(id, WorkflowSave.Toggle, cancellationToken);

    private enum WorkflowSave { Requirements, Rule, Remove, Move, Toggle }

    private async Task<IActionResult> SaveWorkflowAsync(Guid id, WorkflowSave save, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        if (id == Guid.Empty) return BadRequest();
        ContactId = id;
        Tab = ReportSendingTab;
        ClearModelStatePreservingErrors(
            nameof(PrincipalExpectedVersion),
            nameof(ExpectedVersion),
            nameof(WorkflowOperationKey),
            nameof(WorkflowRuleNumber),
            nameof(WorkflowMoveBy));
        var expectedVersion = PrincipalExpectedVersion;
        var draft = save == WorkflowSave.Rule ? WorkflowRuleDraft.Read(Request.Form) : null;
        var posted = save == WorkflowSave.Requirements ? ReadRequirements(Request.Form) : null;
        if (!await LoadPrincipalAsync(actor, cancellationToken, readCredential: false)) return NotFound();
        if (!IsOperationKeyValid(WorkflowOperationKey)) ModelState.AddModelError(string.Empty, OperatorLabels.PrincipalAdministration.FormExpired);
        if (ModelState.IsValid)
        {
            var current = Principal!.Workflow;
            var next = save switch
            {
                WorkflowSave.Requirements => current with { Requirements = posted! },
                WorkflowSave.Rule => WithRule(current, draft!),
                WorkflowSave.Remove => RuleAt(WorkflowRemoveKey, current) is { } removed
                    ? current with { Rules = [.. current.Rules.Where((_, at) => at != removed)] }
                    : null,
                WorkflowSave.Toggle => RuleAt(WorkflowRuleNumber.ToString(CultureInfo.InvariantCulture), current) is { } toggled
                    ? current with { Rules = [.. current.Rules.Select((rule, at) => at == toggled ? rule with { On = !rule.On } : rule)] }
                    : null,
                _ => WorkflowMoveBy is -1 or 1
                    && RuleAt(WorkflowRuleNumber.ToString(CultureInfo.InvariantCulture), current) is { } moving
                    && moving + WorkflowMoveBy >= 0
                    && moving + WorkflowMoveBy < current.Rules.Count
                        ? current with { Rules = Swapped(current.Rules, moving, moving + WorkflowMoveBy) }
                        : null
            };
            // The rule the form named is gone: the rules changed after the page was drawn.
            if (next is null) ModelState.AddModelError(string.Empty, OperatorLabels.PrincipalAdministration.ErrorMessage(OrganizationAdministrationError.StaleVersion));
            else
            {
                try
                {
                    await updatePrincipalWorkflow.ExecuteAsync(new(
                        Principal!.Id, expectedVersion, actor, WorkflowOperationKey!,
                        next, ExpectedVersion), cancellationToken);
                    if (save == WorkflowSave.Requirements) RequirementsStatus = OperatorLabels.PrincipalRules.RequirementsUpdated;
                    else RulesStatus = OperatorLabels.PrincipalRules.RulesUpdated;
                    return RedirectToPage(new { id = ContactId, tab = Tab });
                }
                catch (PrincipalWorkflowException exception) { ModelState.AddModelError(string.Empty, OperatorLabels.PrincipalRules.Refusal(exception)); }
                catch (OrganizationAdministrationException exception) { ModelState.AddModelError(string.Empty, PrincipalAdministrationErrorMessage(exception)); }
                catch (ArgumentException) { ModelState.AddModelError(string.Empty, OperatorLabels.PrincipalAdministration.SettingsNotAccepted); }
                catch (StaffAuthorizationException) { return Forbid(); }
            }
        }
        // The dialog or the section is drawn again with what was typed and its refusal.
        RefusedPanel = save == WorkflowSave.Requirements ? WorkflowPanel.Requirements : WorkflowPanel.Rules;
        WorkflowDraft = draft;
        await PopulateAsync(actor, cancellationToken);
        if (posted is not null)
        {
            RequirementChoices = posted.ToDictionary(choice => choice.Requirement, choice => choice.Setting);
        }
        return Page();
    }

    /// <summary>
    /// The rule dialog with one row added or removed, as its buttons post it
    /// without script: nothing is saved, and the dialog is drawn again from the
    /// posted draft.
    /// </summary>
    public async Task<IActionResult> OnPostWhenRuleDraftAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        if (id == Guid.Empty) return BadRequest();
        ContactId = id;
        Tab = ReportSendingTab;
        ClearModelStatePreservingErrors();
        var posted = (PrincipalExpectedVersion, WorkflowOperationKey);
        WorkflowDraft = WorkflowRuleDraft.Read(Request.Form).Change(WorkflowDraftChange);
        await PopulateAsync(actor, cancellationToken);
        if (Contact is null || Principal is null) return NotFound();
        // The draft still answers to the version and form the dialog was opened with.
        (PrincipalExpectedVersion, WorkflowOperationKey) = posted;
        return Page();
    }

    // A new rule goes at the end. An edited one keeps its id and its place,
    // except that one switched between When and If is a new rule.
    private PrincipalWorkflow? WithRule(PrincipalWorkflow current, WorkflowRuleDraft draft)
    {
        if (WorkflowRuleKey == NewRuleKey)
        {
            return current with { Rules = [.. current.Rules, draft.ToRule(Guid.NewGuid(), on: true)] };
        }
        if (RuleAt(WorkflowRuleKey, current) is not { } index)
        {
            return null;
        }
        var existing = current.Rules[index];
        var id = existing.BeginsWithIf == (draft.Fact is not null) ? existing.Id : Guid.NewGuid();
        var edited = draft.ToRule(id, existing.On);
        return current with { Rules = [.. current.Rules.Select((rule, at) => at == index ? edited : rule)] };
    }

    // The posted choices: a row left on Follow setting is no choice. An item's
    // choice is dropped when the Principal sets Instructions to Not required,
    // which leaves it nothing to change.
    private static List<PrincipalRequirementChoice> ReadRequirements(IFormCollection form)
    {
        var choices = new List<PrincipalRequirementChoice>();
        foreach (var requirement in RequirementOrder)
        {
            if (Enum.TryParse<PrincipalRequirementSetting>(form[$"Requirement.{requirement}"].ToString(), out var setting)
                && Enum.IsDefined(setting)
                && Choices(requirement).Contains(setting))
            {
                choices.Add(new(requirement, setting));
            }
        }

        var noInstructions = choices.Any(choice => choice.Requirement == PrincipalRequirement.Instructions
            && choice.Setting == PrincipalRequirementSetting.NotRequired);
        return noInstructions ? [.. choices.Where(choice => !IsInstructionItem(choice.Requirement))] : choices;
    }

    /// <summary>What sets a rule off, as its sentence opens: "When …" or "If …".</summary>
    public string RuleBeginning(PrincipalRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.When is { } ruleEvent) return $"{OperatorLabels.PrincipalRules.When} {OperatorLabels.PrincipalRules.Event(ruleEvent)}";
        var condition = rule.If!;
        var fact = OperatorLabels.PrincipalRules.Fact(condition.Fact);
        return PrincipalWorkflow.FlagFacts.Contains(condition.Fact)
            ? $"{OperatorLabels.PrincipalRules.If} {fact}"
            : $"{OperatorLabels.PrincipalRules.If} {ConditionWords(condition)}";
    }

    /// <summary>The rest of the sentence: what the rule does, then its Only if.</summary>
    public string RuleRest(PrincipalRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var join = $" {OperatorLabels.PrincipalAdministration.JoinAnd} ";
        var then = string.Join(join, rule.Then.Select(action => OperatorLabels.PrincipalRules.Phrase(action, ActionValue(action))));
        var onlyIf = rule.OnlyIf.Count == 0
            ? string.Empty
            : $", only if {string.Join($" {OperatorLabels.PrincipalAdministration.JoinOr} ", rule.OnlyIf.Select(group => string.Join(join, group.Select(ConditionWords))))}";
        var rest = $", {then}{onlyIf}";
        return rest.EndsWith(".”", StringComparison.Ordinal) ? rest : rest + ".";
    }

    private string ConditionWords(PrincipalRuleCondition condition)
    {
        var isWord = condition.Not ? OperatorLabels.PrincipalAdministration.IsNot : OperatorLabels.PrincipalAdministration.Is;
        var values = string.Join(
            $" {OperatorLabels.PrincipalAdministration.JoinOr} ",
            condition.Values.Select(value => ConditionValue(condition.Fact, value)));
        return $"{OperatorLabels.PrincipalRules.Fact(condition.Fact)} {isWord} {values}";
    }

    private string ConditionValue(PrincipalRuleFact fact, string value) => fact switch
    {
        PrincipalRuleFact.ClaimSource => ContactName(ClaimSourceChoices, value),
        PrincipalRuleFact.Repairer => ContactName(RepairerChoices, value),
        PrincipalRuleFact.CaseType => OperatorLabels.CaseTypeName(value),
        PrincipalRuleFact.InHire => CaseWorkspaceLabels.Frame.InHireValue(value),
        _ => OperatorLabels.Humanise(value)
    };

    private string ActionValue(PrincipalRuleAction action) => action.Kind switch
    {
        PrincipalRuleActionKind.SetInHire => CaseWorkspaceLabels.Frame.InHireValue(action.Value ?? string.Empty),
        PrincipalRuleActionKind.SetRoadworthiness or PrincipalRuleActionKind.SetOutcome => OperatorLabels.Humanise(action.Value),
        PrincipalRuleActionKind.SetDueBy => action.Date?.ToString("dd MMM yyyy", CultureInfo.InvariantCulture) ?? string.Empty,
        PrincipalRuleActionKind.SetClaimSource => ContactName(ClaimSourceChoices, action.TargetId?.ToString("D")),
        PrincipalRuleActionKind.SetRepairer => ContactName(RepairerChoices, action.TargetId?.ToString("D")),
        PrincipalRuleActionKind.AssignEngineer =>
            WorkflowEngineers.FirstOrDefault(choice => choice.StaffId == action.TargetId)?.DisplayName
                ?? ActorDisplayNames.FormerStaff,
        _ => action.Text ?? string.Empty
    };

    // A contact that no longer exists reads as its id, as the sending rules show it.
    private static string ContactName(IReadOnlyList<ContactChoice> choices, string? id) =>
        choices.FirstOrDefault(choice => string.Equals(choice.OrganizationId.ToString("D"), id, StringComparison.OrdinalIgnoreCase))?.Name
            ?? id ?? string.Empty;

    private static List<PrincipalRule> Swapped(IReadOnlyList<PrincipalRule> rules, int from, int to)
    {
        var moved = rules.ToList();
        (moved[from], moved[to]) = (moved[to], moved[from]);
        return moved;
    }

    private static int? RuleAt(string? number, PrincipalWorkflow workflow) =>
        int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= 1 && parsed <= workflow.Rules.Count
            ? parsed - 1
            : null;

    // The standard and, where a rule dialog may offer it, the Engineers; then
    // the dialog the address opens. Only on an active Principal's Rules tab.
    private async Task LoadWorkflowAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        WorkflowDialog = WorkflowDialog.None;
        WorkflowRuleIndex = null;
        if (Principal is not { IsActive: true } || CurrentTab != ReportSendingTab) return;
        Workflow = Principal.Workflow;
        RequirementChoices = Workflow.Requirements.ToDictionary(choice => choice.Requirement, choice => choice.Setting);
        StandardConfiguration = await workflowConfiguration.GetCurrentAsync(cancellationToken);
        if (OfferedActions.Contains(PrincipalRuleActionKind.AssignEngineer))
        {
            WorkflowEngineers = await engineerChoices.GetAsync(actor, cancellationToken);
        }
        if (WorkflowRuleKey == NewRuleKey)
        {
            WorkflowDialog = WorkflowDialog.Rule;
            WorkflowDraft ??= WorkflowRuleDraft.NewRule;
        }
        else if (RuleAt(WorkflowRuleKey, Workflow) is { } rule)
        {
            WorkflowDialog = WorkflowDialog.Rule;
            WorkflowRuleIndex = rule;
            WorkflowDraft ??= WorkflowRuleDraft.From(Workflow.Rules[rule]);
        }
        else if (RuleAt(WorkflowRemoveKey, Workflow) is { } removed)
        {
            WorkflowDialog = WorkflowDialog.Remove;
            WorkflowRuleIndex = removed;
        }
    }
}
