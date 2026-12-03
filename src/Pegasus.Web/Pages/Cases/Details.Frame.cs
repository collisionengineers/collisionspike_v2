using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// The v26 frame of the Case record: the ribbon's facts and chips, the
/// Actions menu's state-dependent items, per-section availability and the
/// aside (Figures and Next action). The
/// section-owned members live in their own partial files beside this one, each
/// named for its section; <c>Details.cshtml.cs</c> keeps the page's load, the
/// shared Save and what several sections use (#1730).
/// </summary>
public sealed partial class DetailsModel
{
    /// <summary>The Case's Draft ready AI jobs, oldest first, for the Next action panel.</summary>
    public IReadOnlyList<AiDraft> AiDrafts { get; private set; } = [];

    /// <summary>
    /// The lease is this browser's and the Case is not archived: the page-wide
    /// edit session is open. A Completed or Query Case offers no session of
    /// its own; Return to Engineer runs from the Actions menu without one.
    /// </summary>
    public bool IsEditing => !string.IsNullOrWhiteSpace(LeaseToken)
        && CurrentWorkflow is { Archive: null } workflow
        && !CaseLifecycleRules.IsTerminal(workflow.State);

    /// <summary>A colleague holds the Case's edit lease.</summary>
    public bool ColleagueIsEditing =>
        !ViewerHoldsEditAuthority && CurrentEditLease is not null && EditAuthorityHolder is not null;

    /// <summary>
    /// The viewer's own request to edit standing against the colleague's lease, whatever its
    /// answer: pending draws the waiting line, unanswered offers Take
    /// over anyway, declined says so and offers Ask to edit again.
    /// </summary>
    public CaseEditRequestSnapshot? ViewerEditRequest { get; private set; }

    /// <summary>The viewer's own request is still inside its answer window.</summary>
    public bool ViewerEditRequestIsPending =>
        ViewerEditRequest is { Answer: null } request
        && CaseEditAuthority.IsRequestPending(request.RequestedAtUtc, request.Answer, clock.GetUtcNow());

    /// <summary>
    /// The ribbon offers Ask to edit: a member of staff holds the lease, the viewer is not asking
    /// already, and nobody else's request is still being answered.
    /// </summary>
    public bool ViewerMayAskToEdit { get; private set; }

    /// <summary>
    /// The request addressed to the viewer, who holds the lease, still inside its answer window,
    /// as the long poll opens the popup for it: the Accept or Deny dialog draws from it, with <see cref="EditRequester"/> naming who asks.
    /// </summary>
    public CaseEditRequestSnapshot? EditRequestToAnswer { get; private set; }

    public CaseEditAuthorityHolder? EditRequester { get; private set; }

    /// <summary>
    /// The one place the page reads the lease and the request into its flags, for the first
    /// response and for a commit answered in place alike.
    /// </summary>
    private void ApplyLeaseState(
        CaseEditLeaseSnapshot activeLease,
        CaseEditRequestSnapshot? request,
        ActionActor actor,
        bool viewerHoldsLease,
        CaseEditAuthorityHolder holder,
        CaseEditAuthorityHolder? requester)
    {
        var now = clock.GetUtcNow();
        ViewerHoldsEditAuthority = viewerHoldsLease;
        EditAuthorityHolder = holder;
        ViewerMayTakeOver = CaseEditAuthority.CanTakeOver(
            activeLease.HolderKind, activeLease.Holder, activeLease.ExpiresAtUtc, actor, request, now);
        ViewerEditRequest = request is not null && CaseEditAuthority.IsRequester(request, actor)
            ? request
            : null;
        var anotherIsAsking = request is not null
            && ViewerEditRequest is null
            && CaseEditAuthority.IsRequestPending(request.RequestedAtUtc, request.Answer, now);
        ViewerMayAskToEdit = !viewerHoldsLease
            && CaseEditAuthority.CanRequest(
                activeLease.HolderKind, activeLease.Holder, activeLease.ExpiresAtUtc, actor, now)
            && ViewerEditRequest is not { Answer: null }
            && !anotherIsAsking;
        EditRequestToAnswer = viewerHoldsLease
            && request is not null
            && CaseEditAuthority.IsRequestPending(request.RequestedAtUtc, request.Answer, now)
                ? request
                : null;
        EditRequester = requester;
    }

    /// <summary>
    /// The Tasks dialog offers its actions (Add task, Assign, Complete, Cancel).
    /// Core owns the rule; the dialog draws from this and the Tasks body's
    /// roster read follows it.
    /// </summary>
    public bool TasksMayChange =>
        (TasksSection?.Frame.Workflow ?? Case?.Workflow) is { } workflow
        && CaseTaskActions.MayChange(workflow, ColleagueIsEditing);

    /// <summary>
    /// Create audit is listed in the Actions menu of every Inspection + Audit
    /// Case, in every state (operator, 1 October 2026); the type is fixed
    /// identity, so no other Case lists it.
    /// </summary>
    public bool OffersCreateAudit =>
        Case is { } details && details.Summary.CaseType == CaseType.InspectionAndAudit;

    /// <summary>
    /// Why the listed Create audit is greyed out, stated on hover, or null
    /// when it is live: a colleague holds the lease, or Core's shared Audit
    /// policy refuses it (Held, closed, archived, an Audit already, no
    /// Engineer, or its Claim Source's rule). The command runs under the session's lease or one claimed
    /// for it (operator, 29 September 2026), so it is live in and out of an
    /// edit session.
    /// </summary>
    public string? CreateAuditCondition
    {
        get
        {
            if (Case is not { } details)
            {
                return null;
            }
            if (ColleagueIsEditing && EditAuthorityHolder is { } holder)
            {
                return $"{EditModeDisplay.HolderName(holder)} is editing";
            }
            return AuditPolicy.Refusal(details.Summary.CaseType, details.Workflow, Works, details.AuditLimit) is { } refusal
                ? AuditPolicy.Message(refusal, details.AuditLimit)
                : null;
        }
    }

    /// <summary>The listed Create audit is live: its dialog renders and its button opens it.</summary>
    public bool CanCreateAudit => OffersCreateAudit && CreateAuditCondition is null;

    /// <summary>
    /// Assign Engineer is live: a Review or With Engineer Case (#1213) whose
    /// data the viewer may act on, with an eligible Engineer to choose. Its
    /// dialog renders, and the Actions menu and the Next action both open it
    /// (issue 1025).
    /// </summary>
    public bool CanAssignEngineer =>
        Case is { } details
        && CaseLifecycleRules.CanBeAssigned(details.Workflow.State)
        && !ColleagueIsEditing
        && AssignEngineerChoices is { Engineers.Count: > 0 };

    /// <summary>
    /// The signed-in person's staff id, which Take posts beside Assign
    /// Engineer while the Case has no Engineer (#1213, v41 K9); null when
    /// Take is not offered.
    /// </summary>
    public Guid? TakeEngineerId =>
        CanAssignEngineer && Case!.Workflow.AssignedEngineerId is null
            ? AssignEngineerChoices!.ViewerStaffId
            : null;

    /// <summary>
    /// The ribbon's Engineer: the assigned Engineer's name, else Unassigned
    /// before the report, else Not recorded.
    /// </summary>
    public string RibbonEngineer =>
        EngineerDisplayName
        ?? (CaseLifecycleRules.IsClosed(Case!.Workflow.State)
            ? OperatorLabels.CaseWorkspace.AbsentValue
            : OperatorLabels.CaseWorkspace.Unassigned);

    /// <summary>
    /// Return to work is live: a closed Case other than Created in
    /// error, not archived, that no colleague is editing. Its dialog renders
    /// and the Actions menu opens it.
    /// </summary>
    public bool CanReturnToWork =>
        Case is { } details
        && CaseLifecycleRules.CanBeReopened(details.Workflow.State)
        && details.Workflow.Archive is null
        && !ColleagueIsEditing;

    /// <summary>
    /// Place on Hold is live: a Case Core allows to be held (Not ready, Review
    /// or With Engineer) that no colleague is editing. Its dialog renders and
    /// the Actions menu opens it.
    /// </summary>
    public bool CanPlaceOnHold =>
        Case is { } details
        && CaseLifecycleRules.CanBeHeld(details.Workflow.State)
        && !ColleagueIsEditing;

    /// <summary>
    /// Open or log a query is live once the report is sent, on a Case that is
    /// not archived. A colleague editing the Case does not block it.
    /// </summary>
    public bool CanOpenQuery =>
        Case is { } details && CaseQueryRules.CanOpen(details.Workflow);

    /// <summary>The oldest open query, which the Next action's Answer query routes to.</summary>
    public CaseOpenQueryRoute? OldestOpenQuery => Case?.OldestOpenQuery;

    /// <summary>The Audit reference the dialog announces: <c>a.{Case/PO}</c>.</summary>
    public string? ProposedAuditReference =>
        Case is { } details
            ? CaseReferenceFormat.AuditReport(details.Workflow.Identity.Reference)
            : null;

    /// <summary>The Engineer sections that follow the assessment access rule.</summary>
    private static readonly HashSet<string> EngineerSectionKeys =
        new(StringComparer.Ordinal) { "damage", "valuation", "estimate", "settlement", "report" };

    /// <summary>Whether the section's controls are live in the current session.</summary>
    public bool SectionIsEditable(string key) =>
        key is "files" or "notes"
            ? CanEditCaseData
            : EngineerSectionKeys.Contains(key)
                ? CanEditEngineering
                : CanEditCaseFields;

    /// <summary>
    /// The one availability sentence a section states in its head while an
    /// edit session (this viewer's or a colleague's) keeps it reading; null
    /// when the section edits, or when nothing is being edited at all.
    /// </summary>
    public string? SectionAvailability(string key)
    {
        if (CurrentWorkflow is null)
        {
            return null;
        }
        // A colleague's lease is said once, on the ribbon chip beside Take
        // over (v36 item A, 9 October 2026); the section heads repeat nothing.
        if (ColleagueIsEditing)
        {
            return null;
        }
        if (!IsEditing || SectionIsEditable(key))
        {
            return null;
        }
        return null;
    }

    /// <summary>
    /// Whether a section head offers Edit: outside an edit session, while no
    /// one holds the Case's lease, on a Case this viewer could edit, for a
    /// section that has controls at all. A held lease is taken over from the
    /// ribbon only; a lazily loaded section does not resolve the holder, so it
    /// asks whether any lease is live rather than whose it is. The Files and
    /// Notes sections act through their own immediate posts. Both views offer
    /// it (operator, 2 October 2026).
    /// </summary>
    public bool SectionOffersEdit(string key) =>
        !IsEditing
        && CurrentEditLease is null
        && CurrentWorkflow is { Archive: null } workflow
        && !CaseLifecycleRules.IsTerminal(workflow.State)
        && workflow.State != CaseLifecycleState.Held
        && key is not ("files" or "notes" or "queries")
        // An Engineer section offers Edit only where this viewer's session
        // would edit it (v36 item W, 9 October 2026): claiming the lease from
        // a section that then locks helps no one.
        && (!EngineerSectionKeys.Contains(key) || (AssessmentCanOpen && !AssessmentIsReadOnly));

    /// <summary>The state chip's text, with the hold's review date when one is set.</summary>
    public string StateChipText
    {
        get
        {
            var workflow = Case!.Workflow;
            var stage = OperatorLabels.CaseStage(workflow.State, workflow.HasOpenQuery);
            return workflow.State == CaseLifecycleState.Held && workflow.HoldReviewOn is { } reviewOn
                ? $"{stage} · review on {reviewOn:d MMM}"
                : stage;
        }
    }

    /// <summary>
    /// Whether the Overview draws Overdue beside Due by:
    /// an open Case whose persisted due instant the Work Centre's one rule
    /// (<see cref="Pegasus.Core.Operations.NeedsAttentionPolicy.Priority"/>) reads as Overdue.
    /// Report sent and the closures never draw it.
    /// </summary>
    public bool DueIsOverdue
    {
        get
        {
            if (Case is not { Summary.DueAtUtc: { } due } details
                || CaseLifecycleRules.IsClosed(details.Workflow.State))
            {
                return false;
            }

            var now = clock.GetUtcNow();
            var (_, dayEndUtc, _) = Pegasus.Core.LondonCalendar.DayAndWeekBoundariesAt(now);
            return Pegasus.Core.Operations.NeedsAttentionPolicy.Priority(due, now, dayEndUtc)
                == Pegasus.Core.Operations.NeedsAttentionPriority.Overdue;
        }
    }

    /// <summary>The Case type chip; absent for a plain Inspection.</summary>
    /// <summary>
    /// A standalone Audit of an original engineer's report carries the
    /// Original report section (v28 P51); a Garage authorisation and invoice
    /// Audit has no original report.
    /// </summary>
    public bool IsAuditCase => Case?.Summary is
    {
        CaseType: CaseType.Audit,
        AuditWorkflow: AuditWorkflowKind.OriginalEngineerReport
    };

    /// <summary>Damage and Valuation read inside Vehicle (v28 P26): their hosts stay, their links go, the Vehicle link speaks for them.</summary>
    public static bool IsNestedSection(string key) => key is "damage" or "valuation";

    /// <summary>Whether the section row shows this key on this Case.</summary>
    public bool SectionIsShown(string key) => !IsNestedSection(key) && (key != "original-report" || IsAuditCase);

    /// <summary>The link the section row marks current: a nested section is its parent's.</summary>
    public string SectionLinkKey => IsNestedSection(Section) ? "vehicle" : Section;

    public string? CaseTypeChip => Case?.Summary.CaseType switch
    {
        CaseType.Audit => "Audit",
        CaseType.InspectionAndAudit => "Inspection + Audit",
        _ => null
    };

    /// <summary>
    /// The report blockers the aside's Report not ready card lists: while the
    /// viewed work's report is not ready, every blocker, each linking to the
    /// section that clears it. The Inspection view lists the
    /// Inspection report's own blockers whatever the Case's state (operator,
    /// 2 October 2026); the Audit view lists the Audit's while its assessment
    /// is writable. Empty otherwise.
    /// </summary>
    public IReadOnlyList<AssessmentReadinessItem> ReportNotReadyBlockers =>
        (IsInspectionView || !AssessmentIsReadOnly) && ReportDraftNotReady ? ReportDraftReasons : [];

    /// <summary>
    /// The Case's open tasks, oldest first, which the Next action lists once
    /// Report sent is recorded, each linking to the Tasks section (operator,
    /// 6 October 2026). The page frame reads none before the send.
    /// </summary>
    public IReadOnlyList<Pegasus.Core.Tasks.CaseOpenTask> OpenTasks => Case?.OpenTasks ?? [];

    /// <summary>
    /// Why Archive is greyed, stated on hover, or null when it is live: the
    /// Case has an open task (operator, 6 October 2026). Core owns the
    /// sentence the store's refusal also states.
    /// </summary>
    public string? OpenTasksCondition =>
        OpenTasks.Count > 0 ? Pegasus.Core.Tasks.CaseTaskRules.OpenTasksBlockTerminal : null;

    /// <summary>
    /// The Case requirements the Report not ready card lists beside the
    /// blockers: every one outstanding, in whatever state, since the card is
    /// their one home on the Case page (operator, 8 October 2026); an Audit
    /// still missing its original report says so past Not ready too. The
    /// Inspection view states the Inspection report's own step and lists none.
    /// </summary>
    public IReadOnlyList<CaseRequirement> ReportNotReadyRequirements =>
        IsInspectionView ? [] : OutstandingRequirements;

    /// <summary>
    /// The Case requirement the Next action's one step names, drawn in full
    /// with a control to the section that clears it: the first outstanding
    /// one while the Case is Not ready, the state whose step it is
    /// (<see cref="CaseNextAction"/>); null otherwise, so a Held Case's step
    /// is always its hold. The aside passes the
    /// step and the requirements it already holds, so each is worked out
    /// once per render.
    /// </summary>
    public CaseRequirement? NextActionRequirement(
        CaseNextActionStep next,
        IReadOnlyList<CaseRequirement> requirements) =>
        CaseNextAction.ReadsTheRequirements(Case!.Workflow)
        && next.Blocker is null
        && requirements is [var first, ..]
            ? first
            : null;

    /// <summary>
    /// The Next action's one step (operator, 8 October 2026): the AI draft
    /// rows come first (rendered by the view), then the viewed work's next
    /// step (<see cref="CaseNextAction"/>): the first outstanding Case
    /// requirement of a Not ready Case, the state's own step (a Held Case's
    /// hold with its reason), or, while the report is not ready,
    /// its first blocker in page order. A read-only Audit view names Report
    /// not ready instead. The Inspection view states the Inspection report's
    /// own step and nothing once a send of that report is accepted
    /// (operator, 2 and 12 October 2026). Everything else outstanding is the Report not ready card's.
    /// </summary>
    /// <param name="requirements">
    /// The Case requirements outstanding, as the aside holds them
    /// (<see cref="ReportNotReadyRequirements"/>); the Inspection view reads none.
    /// </param>
    public CaseNextActionStep? NextAction(IReadOnlyList<CaseRequirement> requirements)
    {
        if (IsInspectionView)
        {
            return CaseNextAction.OfPastWork(
                ReportNotReadyBlockers,
                BlockerSectionKey,
                CurrentReportGeneration,
                Works?.Primary.ReportSentEvidence,
                ReportSendHistory.Accepted);
        }
        var details = Case!;
        var next = CaseNextAction.Of(
            details.Workflow,
            details.Summary.CaseType,
            Works,
            requirements is [var first, ..] ? first.Title : null,
            ReportDraftNotReady ? ReportDraftReasons : [],
            BlockerSectionKey,
            CurrentReportGeneration,
            ReportSendHistory.Accepted,
            OpenTasks.Count > 0,
            details.AuditLimit,
            nextReportIsInitial: NextReportIsInitial,
            takeoverTask: details.TakeoverTask);
        return next is { Blocker: not null } && AssessmentIsReadOnly
            ? new(CaseWorkspaceLabels.Report.NotReady, "report")
            : next;
    }

    /// <summary>The Figures aside's repair cost inc VAT from the current estimate.</summary>
    public decimal? RepairCostIncVat =>
        CurrentSpecification is { } estimate
            ? Pegasus.Core.Reports.ReportRepairCosts.For(estimate).Total
            : null;

    /// <summary>
    /// Create audit (v29 P5): the Case gains its Audit work and from then on
    /// reads its Audit view. It posts in place with the lease handling of the
    /// other Actions-menu lifecycle actions and lands back on this Case's
    /// default view with no notice; a refusal states Core's reason.
    /// </summary>
    public Task<IActionResult> OnPostCreateAuditAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        string? editLeaseToken,
        CancellationToken cancellationToken) =>
        ExecuteCaseCommandUnderLeaseAsync(
            id,
            expectedVersion,
            editLeaseToken,
            "create_audit",
            async (actor, lease) =>
            {
                await createAudit.ExecuteAsync(
                    new(id, expectedVersion, actor, RequireOperationKey(operationKey), lease),
                    cancellationToken);
                return null;
            },
            exception => exception is AuditCreationException refusal
                ? refusal.Message
                : CaseCommandRefused);

    /// <summary>
    /// Every lease-carrying store mutation consumes the lease. An immediate
    /// post (a valuation, an estimate action, a lookup) is not the end of the
    /// operator's edit session (v25 decision F), so after one succeeds the
    /// base reclaims a fresh lease with these two readers.
    /// </summary>
    protected override (ICaseWorkflowQueries Workflows, CaseEditLeases Leases)? LeaseReclaim => (caseWorkflows, leases);
}
