using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Presentation;

/// <summary>
/// One step of a Case's Next action: its words, the section its link opens,
/// the blocker it names while the report is not ready, and whether it opens
/// the Actions menu's Create audit or Assign Engineer dialog, or is Resolve
/// query, rather than a section, or is the Case's open tasks, which the
/// Next action lists in its place (operator, 6 October 2026). Create audit
/// is the step only before the Inspection report is sent, and the Case page
/// draws Send report beside it for a Case that needs no Audit (operator,
/// 5 November 2026). <paramref name="Notice"/> is the one line under the
/// step: the Claim Source rule that withheld Create audit.
/// <paramref name="HoldReason"/> is a Held Case's reason the hold was placed
/// with, when one is stored: the line under the step, and the Cases quick
/// detail's Current work.
/// </summary>
public sealed record CaseNextActionStep(
    string Label,
    string SectionKey,
    AssessmentReadinessItem? Blocker = null,
    bool OpensCreateAudit = false,
    bool OpensAssignEngineer = false,
    bool ListsOpenTasks = false,
    bool MarksGarageAuthorised = false,
    string? Notice = null,
    string? HoldReason = null,
    CaseOpenTask? TakeoverTask = null);

/// <summary>
/// The one Next action of a Case: the Case page's aside states it and the
/// Cases quick detail shows it as the Case's current work, so both name the
/// same step (issue 896). Once the Case has its Audit, the Inspection view
/// states the Inspection report's own step instead (operator, 2 October 2026).
/// </summary>
public static class CaseNextAction
{
    /// <summary>
    /// The next permitted lifecycle action and the section it links to. A
    /// Held Case's step is the hold itself, with the reason it was placed
    /// with, whatever requirement is outstanding. In
    /// Review, and With Engineer while the Case has no Engineer (#1213), it is
    /// Assign Engineer, which opens the Actions menu's dialog (issue 1025). A
    /// Report sent Case with an open query resolves it (operator, 11 October.
    /// 2026). With Engineer, while the report is not ready, it names the first
    /// blocker at the section that clears it, and at the Report section when
    /// that blocker has none, and carries that blocker. Once the report is
    /// stored, an Inspection + Audit Case without its Audit offers Create audit
    /// with Send report beside it, until the report is sent (operator, 5
    /// November 2026); any other Case sends the report. On a Garage
    /// authorisation and invoice Audit the generate and send steps name the
    /// initial report while it is the one. Once a send of the
    /// report is accepted the step is its open tasks while it has any
    /// (operator, 6 October 2026), else none (operator, 12 October 2026). A
    /// closed or archived Case has none. Null when no step remains: the Case
    /// page draws no Next action card for it and the Cases quick detail no
    /// Current work row.
    /// </summary>
    /// <param name="caseType">The Case's type: Create audit follows the stored report of an Inspection + Audit Case.</param>
    /// <param name="works">The Case's works; null reads as the primary work alone.</param>
    /// <param name="firstRequirement">The first outstanding requirement's words, if any; read in Not ready only.</param>
    /// <param name="reportBlockers">The report readiness items; empty when the report is ready or its readiness was not read.</param>
    /// <param name="blockerSection">The section that clears a blocker on this Case, or null.</param>
    /// <param name="reportSent">Whether a send of the current work's report was accepted: Pegasus's own send record, which the Sent evidence follows.</param>
    /// <param name="hasOpenTasks">Whether the Case has an open task; read once the report is sent.</param>
    /// <param name="takeoverTask">The open task that stands in for the computed step, where the Case has one (<see cref="CaseTaskSchedule.CanReplaceNextAction"/>); it is the step, whatever the Case's stage.</param>
    /// <param name="auditLimit">The rule of the Case's Claim Source, when it has one: where it withholds the Audit, Create audit is not the step and the step carries the rule's line.</param>
    /// <param name="nextReportIsInitial">
    /// Whether the report the Case would generate next is a Garage
    /// authorisation and invoice Audit's initial report: the generate step
    /// then reads Generate initial report. The send step reads Send initial
    /// report while the current report is one.
    /// </param>
    public static CaseNextActionStep? Of(
        CaseWorkflowRecord workflow,
        CaseType caseType,
        CaseWorkSet? works,
        string? firstRequirement,
        IReadOnlyList<AssessmentReadinessItem> reportBlockers,
        Func<AssessmentReadinessItem, string?> blockerSection,
        CaseReportGenerationRecord? currentReport,
        bool reportSent,
        bool hasOpenTasks = false,
        CaseAuditLimit? auditLimit = null,
        bool nextReportIsInitial = false,
        CaseOpenTask? takeoverTask = null)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(reportBlockers);
        ArgumentNullException.ThrowIfNull(blockerSection);
        if (HasNoStep(workflow))
        {
            return null;
        }
        // An open task that takes over the Next action is the step, with Complete beside a link
        // to the Tasks dialog; Release Hold stays the step of a Held Case.
        if (takeoverTask is not null && CaseTaskSchedule.CanReplaceNextAction(workflow))
        {
            return new(takeoverTask.Description, "overview", TakeoverTask: takeoverTask);
        }
        if (BeforeTheReport(workflow, firstRequirement) is { } early)
        {
            return early;
        }
        // An open query is the next concern of any open Case (the Query stage).
        // The step is Answer query; the aside chooses Reply or Mark done from
        // the oldest open query.
        if (CaseQueryRules.IsQueryStage(workflow.State, workflow.HasOpenQuery))
        {
            return new(CaseWorkspaceLabels.Frame.AnswerQuery, "queries");
        }
        return ReportStep(
                reportBlockers,
                blockerSection,
                currentReport,
                // Core offers Authorise garage only With Engineer, with an
                // Engineer; the blocker itself says the rest.
                offersGarageAuthorisation: workflow is
                {
                    State: CaseLifecycleState.ReportPreparation,
                    AssignedEngineerId: not null
                },
                nextReportIsInitial)
            ?? (workflow.ReportSentEvidence is not null || reportSent
                ? AfterTheSend(hasOpenTasks)
                : AuditStep(workflow, caseType, works, auditLimit, DeliveryStep(currentReport)));
    }

    /// <summary>
    /// The Inspection report's own step once the Case has its Audit, as the
    /// Inspection view states it: the Case's state is the Audit's, so no state
    /// gate applies; once a send of the Inspection report is accepted there
    /// is no step (operator, 2 and 12 October 2026), unless a later change
    /// made that report stale, when it is generated again.
    /// </summary>
    /// <param name="sentEvidence">The Inspection work's own Sent evidence, if any.</param>
    /// <param name="reportSent">Whether a send of the Inspection report was accepted.</param>
    public static CaseNextActionStep? OfPastWork(
        IReadOnlyList<AssessmentReadinessItem> reportBlockers,
        Func<AssessmentReadinessItem, string?> blockerSection,
        CaseReportGenerationRecord? report,
        ApprovedMailboxReportSentEvidence? sentEvidence,
        bool reportSent)
    {
        ArgumentNullException.ThrowIfNull(reportBlockers);
        ArgumentNullException.ThrowIfNull(blockerSection);
        return ReportStep(reportBlockers, blockerSection, report, offersGarageAuthorisation: false, nextReportIsInitial: false)
            ?? (sentEvidence is not null || reportSent ? null : DeliveryStep(report));
    }

    /// <summary>
    /// Whether the Next action reads the report's readiness and the current
    /// report; a caller that has not loaded them need not.
    /// </summary>
    public static bool ReadsTheReport(CaseWorkflowRecord workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return !HasNoStep(workflow)
            && BeforeTheReport(workflow, null) is null
            && !CaseQueryRules.IsQueryStage(workflow.State, workflow.HasOpenQuery);
    }

    /// <summary>
    /// Whether the Next action names the Case's first outstanding requirement:
    /// in Not ready only, since a Held Case's step is its hold; a caller that
    /// has not read the requirements need not for any other state.
    /// </summary>
    public static bool ReadsTheRequirements(CaseWorkflowRecord workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return workflow.State == CaseLifecycleState.NotReady;
    }

    // A closed or archived Case has no step and reads no report.
    private static bool HasNoStep(CaseWorkflowRecord workflow) =>
        workflow.Archive is not null || CaseLifecycleRules.IsTerminal(workflow.State);

    // The steps the Case takes before the report is its next concern.
    private static CaseNextActionStep? BeforeTheReport(CaseWorkflowRecord workflow, string? firstRequirement)
    {
        // A With Engineer Case with no Engineer is handed on before its report
        // is anyone's concern (#1213, v41 K9).
        if (workflow.State == CaseLifecycleState.Review
            || workflow is { State: CaseLifecycleState.ReportPreparation, AssignedEngineerId: null })
        {
            return new(CaseWorkspaceLabels.AssignEngineer, "overview", OpensAssignEngineer: true);
        }
        // A Held Case's step is the hold: its words are the state's own, and
        // it carries the reason the hold was placed with. An outstanding
        // requirement does not replace it.
        if (workflow.State == CaseLifecycleState.Held)
        {
            return new(OperatorLabels.CaseStage(workflow.State), "overview", HoldReason: workflow.HoldReason);
        }
        if (ReadsTheRequirements(workflow))
        {
            return new(firstRequirement ?? OperatorLabels.CaseStage(workflow.State), "overview");
        }
        return null;
    }

    // What stands between a work and its stored report; null once the report
    // is stored, when Create audit or delivery is the step.
    private static CaseNextActionStep? ReportStep(
        IReadOnlyList<AssessmentReadinessItem> reportBlockers,
        Func<AssessmentReadinessItem, string?> blockerSection,
        CaseReportGenerationRecord? report,
        bool offersGarageAuthorisation,
        bool nextReportIsInitial)
    {
        if (reportBlockers.Count > 0)
        {
            // The step is the first blocker, linking to the section that
            // clears it, and to Report when it has none. It never counts the
            // rest: the Case requires no summary. The Case page's aside draws it
            // in full and lists every blocker in its Report not ready card
            // (operator, 8 October 2026).
            // On a Garage authorisation and invoice Audit the Engineer
            // authorises the garage before anything else, so that blocker is
            // the step wherever it stands in the list, and the aside draws
            // its Mark done.
            if (offersGarageAuthorisation
                && reportBlockers.Contains(CaseReportReadiness.GarageAuthorisationMissing))
            {
                return new(
                    CaseReportReadiness.GarageAuthorisationRequirement,
                    "report",
                    CaseReportReadiness.GarageAuthorisationMissing,
                    MarksGarageAuthorised: true);
            }
            var first = reportBlockers[0];
            return new(first.Requirement, blockerSection(first) ?? "report", first);
        }
        var generate = CaseWorkspaceLabels.ReportDelivery.Generate(nextReportIsInitial);
        if (report is null || report.State == CaseReportGenerationState.Stale)
        {
            return new(generate, "report");
        }
        // A report that is not stored cannot be delivered. One on its way to
        // Box is waited for; one never drawn, failed or not confirmed is
        // generated again.
        var reportFiling = report.Artifacts
            .FirstOrDefault(artifact => artifact.Kind == CaseReportArtifactKind.AssessmentReport)
            ?.Filing;
        if (reportFiling != CaseReportArtifactFiling.Stored)
        {
            return new(
                reportFiling == CaseReportArtifactFiling.BeingStored
                    ? CaseWorkspaceLabels.ReportDelivery.WaitingForStorage
                    : generate,
                "report");
        }
        return null;
    }

    // Send report, or Send initial report while the stored report is one.
    private static CaseNextActionStep DeliveryStep(CaseReportGenerationRecord? report) =>
        new(CaseWorkspaceLabels.ReportDelivery.Send(report is { IsInitial: true }), "report");

    // Once the report is sent, the Case's open tasks are what is left to do;
    // the Next action lists them, each opening the Tasks dialog (operator,
    // 6 and 13 October 2026). With none, nothing is (operator, 12 October 2026).
    private static CaseNextActionStep? AfterTheSend(bool hasOpenTasks) =>
        hasOpenTasks
            ? new(OperatorLabels.WorkCentre.OpenTasks, "overview", ListsOpenTasks: true)
            : null;

    // What follows the stored, unsent report of an Inspection + Audit Case that
    // has no Audit yet: Create audit, with Send report beside it for a Case
    // that needs no Audit (operator, 5 November 2026). A Case without an
    // Engineer is handed on first (BeforeTheReport). Any other Case sends its
    // report, and one whose Claim Source withholds the Audit says so beneath.
    private static CaseNextActionStep AuditStep(
        CaseWorkflowRecord workflow,
        CaseType caseType,
        CaseWorkSet? works,
        CaseAuditLimit? limit,
        CaseNextActionStep delivery) =>
        AuditPolicy.Refusal(caseType, workflow, works, limit) switch
        {
            null => new(CaseWorkspaceLabels.Frame.CreateAudit, "overview", OpensCreateAudit: true),
            AuditRefusal.ClaimSourceLimit => delivery with { Notice = limit!.Notice },
            _ => delivery
        };
}
