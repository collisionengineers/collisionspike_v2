using Pegasus.Core.Cases;
using Pegasus.Core.Lifecycle;

namespace Pegasus.Core.Workflow;

/// <summary>
/// What a rule reads of a Case when an event happens or a fact changes: the
/// facts as the save leaves them, for the work the event is about.
/// </summary>
/// <param name="CaseType">The Case's type.</param>
/// <param name="Work">The work the event is about; the primary work for a Case-wide event.</param>
/// <param name="ClaimSourceId">The Case's chosen Claim Source, if any.</param>
/// <param name="RepairerId">The Case's chosen Repairer, if any.</param>
/// <param name="Outcome">The work's recorded outcome code, if any.</param>
/// <param name="InHire">The Case's In hire fact: Yes, No or NotTold.</param>
/// <param name="PreviousTotalLoss">The work's latest vehicle history check found a write-off.</param>
/// <param name="ImagesComplete">The Case's images are complete.</param>
/// <param name="GarageAuthorised">The garage is authorised.</param>
public sealed record PrincipalRuleFacts(
    CaseType CaseType,
    CaseWorkKind Work,
    Guid? ClaimSourceId = null,
    Guid? RepairerId = null,
    string? Outcome = null,
    string InHire = CaseInHire.NotTold,
    bool PreviousTotalLoss = false,
    bool ImagesComplete = false,
    bool GarageAuthorised = false)
{
    /// <summary>A standalone Audit, whose Inspection date is its original report's.</summary>
    public bool StandaloneAudit => CaseType == CaseType.Audit;
}

/// <summary>A rule that matched, with the Only if group that matched (null when it has none).</summary>
public sealed record PrincipalRuleMatch(PrincipalRule Rule, IReadOnlyList<PrincipalRuleCondition>? MatchedGroup);

/// <summary>
/// What one rule will do, decided before anything is applied: every action
/// it applies, or the one reason it does nothing. A rule is all or nothing.
/// </summary>
public sealed record PrincipalRulePlan(
    PrincipalRule Rule,
    IReadOnlyList<PrincipalRuleAction> Actions,
    string? RefusedBecause)
{
    public bool Applies => RefusedBecause is null;
}

/// <summary>
/// What an action needs to know about the Case, as the store reads it under
/// the Case's lock, to decide whether it may act. A refusal is a reason, never
/// an exception. <see cref="PreHoldState"/> is the stage a hold returns to.
/// The Received date and Due by keep no record of who set them, so one
/// already set, by a person or a rule, stands (<see cref="ReceivedDateAlreadySet"/>,
/// <see cref="DueByAlreadySet"/>).
/// </summary>
public sealed record PrincipalRuleCaseState(
    CaseLifecycleState State,
    bool Archived,
    bool InspectionDateSetByPerson,
    bool ReceivedDateAlreadySet,
    bool InHireSetByPerson,
    bool DueByAlreadySet,
    bool OutcomeRecordedOrTouchedByPerson,
    bool RoadworthinessRecordedOrTouchedByPerson,
    bool ClaimSourceSetByPerson,
    bool RepairerSetByPerson,
    bool HeldByRule,
    CaseLifecycleState? PreHoldState = null);

/// <summary>
/// The one owner of how a Principal's rules run (operator, 4 December 2026):
/// which rules an event or a changed fact sets off, which of those have
/// already run, and whether each can do all it says. It decides; the store
/// applies, inside the event's own transaction under the Case's lock.
/// </summary>
public static class PrincipalRulePolicy
{
    /// <summary>The name a rule's History line and its writes are recorded under.</summary>
    public const string RecorderId = "principal-rule";

    /// <summary>The History event type of one rule run.</summary>
    public const string RunEventType = "principal_rule_ran";

    /// <summary>
    /// A When rule's run key: once per rule and work. Creation is the primary
    /// work's (whose id is the Case's); a stage is the Case's current work's,
    /// so once Create audit makes the Audit current a stage rule that ran for
    /// the Inspection runs again for the Audit, and a re-entry of a stage on
    /// the same work runs nothing; a repair specification or a report is its
    /// own work's.
    /// </summary>
    public static string WhenKey(Guid ruleId, Guid workId) => $"rule-when:{ruleId:N}:{workId:N}";

    /// <summary>An If rule's run key: once per rule and Case.</summary>
    public static string IfKey(Guid ruleId, Guid caseId) => $"rule-if:{ruleId:N}:{caseId:N}";

    /// <summary>The rules that are on, begin with <paramref name="when"/> and whose Only if the Case meets.</summary>
    public static IReadOnlyList<PrincipalRuleMatch> MatchWhen(
        PrincipalWorkflow workflow, PrincipalRuleEvent when, PrincipalRuleFacts facts)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(facts);
        return
        [
            .. workflow.Rules
                .Where(rule => rule.On && rule.When == when)
                .Select(rule => Match(rule, facts))
                .OfType<PrincipalRuleMatch>()
        ];
    }

    /// <summary>
    /// The rules that are on and begin with a fact that was not true before
    /// this save and is after it, whose Only if the Case meets after it.
    /// </summary>
    public static IReadOnlyList<PrincipalRuleMatch> MatchIf(
        PrincipalWorkflow workflow, PrincipalRuleFacts before, PrincipalRuleFacts after)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return
        [
            .. workflow.Rules
                .Where(rule => rule.On
                    && rule.If is { } condition
                    && !Holds(condition, before)
                    && Holds(condition, after))
                .Select(rule => Match(rule, after))
                .OfType<PrincipalRuleMatch>()
        ];
    }

    /// <summary>
    /// The rules that begin with a fact which is already true when the Case
    /// is created: a Case created with the fact gets it (operator, 4 December
    /// 2026: it runs whoever gave the Case the fact, Pegasus included).
    /// </summary>
    public static IReadOnlyList<PrincipalRuleMatch> MatchIfAtCreation(
        PrincipalWorkflow workflow, PrincipalRuleFacts created)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(created);
        return
        [
            .. workflow.Rules
                .Where(rule => rule.On && rule.If is { } condition && Holds(condition, created))
                .Select(rule => Match(rule, created))
                .OfType<PrincipalRuleMatch>()
        ];
    }

    private static PrincipalRuleMatch? Match(PrincipalRule rule, PrincipalRuleFacts facts)
    {
        if (rule.OnlyIf.Count == 0)
        {
            return new(rule, null);
        }

        var group = rule.OnlyIf.FirstOrDefault(conditions => conditions.All(condition => Holds(condition, facts)));
        return group is null ? null : new(rule, group);
    }

    /// <summary>
    /// Whether one condition holds: "is" when the Case holds the fact among
    /// the values, "is not" otherwise, an unset fact included; a true-or-false
    /// fact holds when true (or, with Not, false).
    /// </summary>
    public static bool Holds(PrincipalRuleCondition condition, PrincipalRuleFacts facts)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(facts);
        var holds = condition.Fact switch
        {
            PrincipalRuleFact.ClaimSource => Among(facts.ClaimSourceId?.ToString("D"), condition.Values),
            PrincipalRuleFact.Repairer => Among(facts.RepairerId?.ToString("D"), condition.Values),
            PrincipalRuleFact.CaseType => Among(facts.CaseType.ToString(), condition.Values),
            PrincipalRuleFact.Outcome => Among(facts.Outcome, condition.Values),
            PrincipalRuleFact.InHire => Among(facts.InHire, condition.Values),
            PrincipalRuleFact.PreviousTotalLoss => facts.PreviousTotalLoss,
            PrincipalRuleFact.ImagesComplete => facts.ImagesComplete,
            PrincipalRuleFact.GarageAuthorised => facts.GarageAuthorised,
            _ => false
        };
        return holds != condition.Not;
    }

    private static bool Among(string? value, IReadOnlyList<string> values) =>
        value is not null && values.Contains(value, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What one matched rule will do: each action checked against the Case
    /// before any is applied. One action the Case does not allow refuses the
    /// whole rule, with that action's reason.
    /// </summary>
    public static PrincipalRulePlan Plan(PrincipalRuleMatch match, PrincipalRuleFacts facts, PrincipalRuleCaseState state)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(state);
        if (state.Archived || CaseLifecycleRules.IsTerminal(state.State))
        {
            return new(match.Rule, [], ClosedReason);
        }

        // Each action is checked against the Case as the actions before it leave it.
        var working = state;
        foreach (var action in match.Rule.Then)
        {
            if (Refusal(action, match, facts, working) is { } reason)
            {
                return new(match.Rule, [], reason);
            }

            working = After(action, working);
        }

        return new(match.Rule, match.Rule.Then, null);
    }

    /// <summary>
    /// The Case's stage as one action leaves it: a hold, a release to the
    /// stage the hold kept, an assignment, a return to Review. Every other
    /// action leaves the stage as it is.
    /// </summary>
    public static PrincipalRuleCaseState After(PrincipalRuleAction action, PrincipalRuleCaseState state)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(state);
        return action.Kind switch
        {
            PrincipalRuleActionKind.PlaceOnHold => state with
            {
                State = CaseLifecycleState.Held, HeldByRule = true, PreHoldState = state.State
            },
            PrincipalRuleActionKind.ReleaseHold => state with
            {
                State = state.PreHoldState ?? state.State, HeldByRule = false, PreHoldState = null
            },
            PrincipalRuleActionKind.AssignEngineer => state with { State = CaseLifecycleState.ReportPreparation },
            PrincipalRuleActionKind.ReturnToReview => state with { State = CaseLifecycleState.Review },
            _ => state
        };
    }

    // The reasons a History line gives. Placeholder words until the operator gives them.
    public const string ClosedReason = "The Case is closed or archived.";
    public const string SetByPersonReason = "A member of staff set or cleared this value.";
    public const string AlreadySetReason = "This value was already set by a member of staff or an earlier rule.";
    public const string StandaloneAuditDateReason = "A standalone Audit's Inspection date is its original report's, and the rule does not name Audit.";
    public const string NotHeldByRuleReason = "The Case is not on a hold a rule placed.";
    public const string CannotHoldReason = "A case can be held only from Not ready, Review or With Engineer.";
    public const string CannotAssignReason = "An Engineer can be assigned only in Review or With Engineer.";
    public const string CannotReturnReason = "A Case returns to Review only from With Engineer or Report sent.";
    public const string NotYetReason = "This action is not available yet.";

    private static string? Refusal(
        PrincipalRuleAction action, PrincipalRuleMatch match, PrincipalRuleFacts facts, PrincipalRuleCaseState state) =>
        action.Kind switch
        {
            PrincipalRuleActionKind.SetInspectionDateToday when state.InspectionDateSetByPerson => SetByPersonReason,
            PrincipalRuleActionKind.SetInspectionDateToday when facts.StandaloneAudit && !ConsentsToAudit(match) =>
                StandaloneAuditDateReason,
            PrincipalRuleActionKind.SetReceivedDateToday when state.ReceivedDateAlreadySet => AlreadySetReason,
            PrincipalRuleActionKind.SetInHire when state.InHireSetByPerson => SetByPersonReason,
            PrincipalRuleActionKind.SetDueBy when state.DueByAlreadySet => AlreadySetReason,
            PrincipalRuleActionKind.SetOutcome when state.OutcomeRecordedOrTouchedByPerson => SetByPersonReason,
            PrincipalRuleActionKind.SetRoadworthiness when state.RoadworthinessRecordedOrTouchedByPerson => SetByPersonReason,
            PrincipalRuleActionKind.SetClaimSource when state.ClaimSourceSetByPerson => SetByPersonReason,
            PrincipalRuleActionKind.SetRepairer when state.RepairerSetByPerson => SetByPersonReason,
            PrincipalRuleActionKind.PlaceOnHold when !CaseLifecycleRules.CanBeHeld(state.State) => CannotHoldReason,
            PrincipalRuleActionKind.ReleaseHold
                when state.State != CaseLifecycleState.Held
                    || !state.HeldByRule
                    || state.PreHoldState is not (
                        CaseLifecycleState.NotReady
                        or CaseLifecycleState.Review
                        or CaseLifecycleState.ReportPreparation
                        or CaseLifecycleState.ReportSent) =>
                NotHeldByRuleReason,
            PrincipalRuleActionKind.AssignEngineer when !CaseLifecycleRules.CanBeAssigned(state.State) => CannotAssignReason,
            PrincipalRuleActionKind.ReturnToReview
                when state.State is not (CaseLifecycleState.ReportPreparation or CaseLifecycleState.ReportSent) =>
                CannotReturnReason,
            _ when !IsBuilt(action.Kind) => NotYetReason,
            _ => null
        };

    /// <summary>
    /// A rule may change a standalone Audit's Inspection date only when the
    /// part of its Only if that matched says, positively, that the Case type
    /// is Audit: another branch, or an "is not", gives no consent.
    /// </summary>
    public static bool ConsentsToAudit(PrincipalRuleMatch match)
    {
        ArgumentNullException.ThrowIfNull(match);
        return match.MatchedGroup is { } group
            && group.Any(condition => condition.Fact == PrincipalRuleFact.CaseType
                && !condition.Not
                && condition.Values.Contains(nameof(CaseType.Audit), StringComparer.Ordinal));
    }

    /// <summary>
    /// The actions this release carries out. The rest are refused at save
    /// until the release that carries them out.
    /// </summary>
    public static bool IsBuilt(PrincipalRuleActionKind kind) => kind is not (
        PrincipalRuleActionKind.RaiseAlert or PrincipalRuleActionKind.AddCaseNote);

    /// <summary>
    /// The History line of one run: the rule's sentence is the Web's; this is
    /// the reason Core records, in placeholder words.
    /// </summary>
    public static string Reason(PrincipalRulePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.Applies ? "Rule applied." : $"Rule not applied: {plan.RefusedBecause}";
    }
}
