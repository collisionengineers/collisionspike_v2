using System.Globalization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Presentation;

public static partial class OperatorLabels
{
    /// <summary>
    /// The Principal's Rules tab (round v62): what the Principal needs before
    /// Review, and its rules. A word another screen already uses is read from
    /// that screen's owner; the rest are listed for the operator.
    /// </summary>
    public static class PrincipalRules
    {
        public const string Requirement = "Requirement";
        public const string Standard = "Standard";
        public const string Principal = "Principal";
        public const string Required = "Required";
        public const string NotRequired = "Not required";
        public const string FollowSetting = "Follow setting";
        public const string RulesForACase = "Rules for a Case";
        public const string When = "When";
        public const string If = "If";
        public const string WhenOrIf = "When or If";
        public const string OnlyIf = "Only if";
        public const string On = "On";
        public const string Off = "Off";
        public const string NoRules = "No rules.";
        public const string RequirementsUpdated = "Requirements updated.";
        public const string RulesUpdated = "Rules updated.";
        public const string Days = "Days";
        public const string Date = "Date";
        public const string Pin = "Pin";
        public const string Engineer = "Engineer";

        /// <summary>The sentence a Principal's waived Images adds: Generate report still needs it.</summary>
        public static string GenerateStillNeedsOverview =>
            $"{Pegasus.Core.Reports.CaseReportReadiness.OverviewImageRequirement} · Generate report";

        /// <summary>An External estimate is asked of one kind of Audit only.</summary>
        public static string ExternalEstimateRow =>
            $"{CaseWorkflowConfiguration.ExternalEstimateRequirement} (Garage authorisation & invoice)";

        public static string RequirementName(PrincipalRequirement requirement) => requirement switch
        {
            PrincipalRequirement.Instructions => WorkflowConfiguration.Instructions,
            PrincipalRequirement.Images => WorkflowConfiguration.Images,
            PrincipalRequirement.InspectionDate => CaseWorkflowConfiguration.InspectionDateRequirement,
            PrincipalRequirement.InHireTold => CaseWorkflowConfiguration.InHireRequirement,
            _ => InstructionDraftFields.All
                .First(field => field.CaseDataFieldName == PrincipalReviewRequirements.ItemFields[requirement])
                .Label
        };

        public static string Setting(PrincipalRequirementSetting? setting) => setting switch
        {
            PrincipalRequirementSetting.Required => Required,
            PrincipalRequirementSetting.NotRequired => NotRequired,
            _ => FollowSetting
        };

        /// <summary>The words a rule reads for what sets it off, after "When" or "If".</summary>
        public static string Event(PrincipalRuleEvent ruleEvent) => ruleEvent switch
        {
            PrincipalRuleEvent.CaseCreated => "the Case is created",
            PrincipalRuleEvent.NotReadyReached => $"{CaseStage(CaseLifecycleState.NotReady)} is reached",
            PrincipalRuleEvent.ReviewReached => $"{CaseStage(CaseLifecycleState.Review)} is reached",
            PrincipalRuleEvent.WithEngineerReached => $"{CaseStage(CaseLifecycleState.ReportPreparation)} is reached",
            PrincipalRuleEvent.ReportSentReached => $"{CaseStage(CaseLifecycleState.ReportSent)} is reached",
            PrincipalRuleEvent.RepairSpecificationComplete => "the repair specification is complete",
            PrincipalRuleEvent.ReportGenerated => "the report is generated",
            _ => ruleEvent.ToString()
        };

        public static string Fact(PrincipalRuleFact fact) => fact switch
        {
            PrincipalRuleFact.ClaimSource => "Claim Source",
            PrincipalRuleFact.Repairer => "Repairer",
            PrincipalRuleFact.CaseType => "Case type",
            PrincipalRuleFact.Outcome => "Outcome",
            PrincipalRuleFact.InHire => CaseWorkspaceLabels.Frame.InHire,
            PrincipalRuleFact.PreviousTotalLoss => "a previous total loss is found",
            PrincipalRuleFact.ImagesComplete => "the images are complete",
            PrincipalRuleFact.GarageAuthorised => "the garage is authorised",
            _ => fact.ToString()
        };

        /// <summary>An action as the dialog's list names it.</summary>
        public static string Action(PrincipalRuleActionKind kind) => kind switch
        {
            PrincipalRuleActionKind.SetInspectionDateToday => "Set the Inspection date to today",
            PrincipalRuleActionKind.SetReceivedDateToday => "Set the Received date to today",
            PrincipalRuleActionKind.SetInHire => "Set In hire",
            PrincipalRuleActionKind.SetDueBy => "Set Due by",
            PrincipalRuleActionKind.SetClaimSource => "Set Claim Source",
            PrincipalRuleActionKind.SetRepairer => "Set Repairer",
            PrincipalRuleActionKind.SetRoadworthiness => "Set Roadworthiness",
            PrincipalRuleActionKind.SetOutcome => "Set Outcome",
            PrincipalRuleActionKind.AddCaseTask => "Add a Case task",
            PrincipalRuleActionKind.AddCaseNote => "Add a Case note",
            PrincipalRuleActionKind.RaiseAlert => "Raise alert",
            PrincipalRuleActionKind.PlaceOnHold => "Place on Hold",
            PrincipalRuleActionKind.ReleaseHold => "Release Hold",
            PrincipalRuleActionKind.AssignEngineer => "Assign Engineer",
            PrincipalRuleActionKind.ReturnToReview => "Return to Review",
            PrincipalRuleActionKind.NotifyEngineer => "Notify the Engineer",
            _ => kind.ToString()
        };

        public static string ActionGroup(PrincipalRuleActionKind kind) => kind switch
        {
            PrincipalRuleActionKind.AddCaseTask or PrincipalRuleActionKind.AddCaseNote
                or PrincipalRuleActionKind.RaiseAlert or PrincipalRuleActionKind.NotifyEngineer => "Add to the Case",
            PrincipalRuleActionKind.PlaceOnHold or PrincipalRuleActionKind.ReleaseHold
                or PrincipalRuleActionKind.AssignEngineer or PrincipalRuleActionKind.ReturnToReview => "Hold and move the Case",
            _ => "Set a field"
        };

        /// <summary>An action's words in a rule's sentence, before its value.</summary>
        public static string Phrase(PrincipalRuleAction action, string value) => action.Kind switch
        {
            PrincipalRuleActionKind.SetInspectionDateToday => "set the Inspection date to today",
            PrincipalRuleActionKind.SetReceivedDateToday => "set the Received date to today",
            PrincipalRuleActionKind.SetInHire => $"set In hire to {value}",
            PrincipalRuleActionKind.SetDueBy when action.Days is { } days =>
                string.Create(CultureInfo.InvariantCulture, $"set Due by {days} days ahead"),
            PrincipalRuleActionKind.SetDueBy => $"set Due by to {value}",
            PrincipalRuleActionKind.SetClaimSource => $"set Claim Source to {value}",
            PrincipalRuleActionKind.SetRepairer => $"set Repairer to {value}",
            PrincipalRuleActionKind.SetRoadworthiness => $"set Roadworthiness to {value}",
            PrincipalRuleActionKind.SetOutcome => $"set Outcome to {value}",
            PrincipalRuleActionKind.AddCaseTask => $"add the Case task “{value}”",
            PrincipalRuleActionKind.AddCaseNote when action.Pin => $"add the note “{value}” and pin it",
            PrincipalRuleActionKind.AddCaseNote => $"add the note “{value}”",
            PrincipalRuleActionKind.RaiseAlert => $"raise the alert “{value}”",
            PrincipalRuleActionKind.PlaceOnHold => $"place it on Hold “{value}”",
            PrincipalRuleActionKind.ReleaseHold => "release the Hold",
            PrincipalRuleActionKind.AssignEngineer => $"assign {value}",
            PrincipalRuleActionKind.ReturnToReview => "return it to Review",
            PrincipalRuleActionKind.NotifyEngineer => "notify the Engineer",
            _ => action.Kind.ToString()
        };

        /// <summary>
        /// Why a workflow was refused, in the sending rules' own sentences
        /// where the meaning is the same.
        /// </summary>
        public static string Refusal(PrincipalWorkflowException refusal)
        {
            ArgumentNullException.ThrowIfNull(refusal);
            var where = refusal.RuleIndex is { } index
                ? PrincipalAdministration.RuleNumber(index + 1)
                : WorkflowConfiguration.RequiredBeforeReview;
            return refusal.Rule switch
            {
                PrincipalWorkflowRule.NoActions => $"{where}: add at least one action.",
                PrincipalWorkflowRule.TextRequired => $"{where}: the text is required.",
                PrincipalWorkflowRule.TargetRequired => refusal.Field == nameof(PrincipalRuleActionKind.AssignEngineer)
                    ? $"{where}: choose an Engineer."
                    : $"{where}: choose a contact from the list.",
                PrincipalWorkflowRule.EmptyCondition or PrincipalWorkflowRule.ValueRequired => $"{where}: a condition needs a value.",
                PrincipalWorkflowRule.UnknownValue => $"{where}: choose a value from the list.",
                PrincipalWorkflowRule.NoBeginning or PrincipalWorkflowRule.TwoBeginnings => $"{where}: choose one When or If.",
                PrincipalWorkflowRule.IfMustBePositive => $"{where}: an If cannot be “is not”.",
                PrincipalWorkflowRule.ActionNotForEvent => $"{where}: that action cannot follow that When.",
                PrincipalWorkflowRule.DueByNeedsOneOfDateOrDays => $"{where}: give a date or a number of days, not both.",
                PrincipalWorkflowRule.DaysOutOfRange => string.Create(
                    CultureInfo.InvariantCulture, $"{where}: days must be 0 to {PrincipalWorkflow.MaximumDueByDays}."),
                PrincipalWorkflowRule.TextTooLong => $"{where}: the text is too long.",
                PrincipalWorkflowRule.RepeatedSet => $"{where}: set each value once.",
                _ => PrincipalAdministration.SettingsNotAccepted
            };
        }
    }
}
