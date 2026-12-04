using System.Globalization;
using Pegasus.Core.Actors;
using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Tasks;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Cases;

/// <param name="States">
/// The lifecycle states a Case may be in; null or empty matches every state.
/// More than one lets a caller find an operator stage that spans Core states,
/// such as With Engineer (operator decision D3), in one paged search.
/// </param>
/// <param name="Unassigned">
/// True matches the Cases with no assigned Engineer: alone, only those; beside
/// <paramref name="EngineerId"/>, those and that Engineer's. The Work Centre
/// reads With Engineer's Unassigned Cases, and on Mine the viewer's with them,
/// in one read (#1213).
/// </param>
public sealed record CaseSearchFilters(
    string? CaseReference = null,
    string? Registration = null,
    string? Claimant = null,
    string? ClaimNumber = null,
    string? Principal = null,
    IReadOnlyList<CaseLifecycleState>? States = null,
    Guid? EngineerId = null,
    DateOnly? ReceivedDate = null,
    DateOnly? FromDate = null,
    DateOnly? ToDate = null,
    string? Origin = null,
    string? Query = null,
    bool IncludeTriage = false,
    bool? HasOpenQuery = null,
    bool Unassigned = false);

/// <summary>
/// The sort a case list renders in. Newest received first is the default
/// everywhere; the rest are the sortable columns, each in both directions.
/// The orders after <see cref="PrincipalDesc"/> are the numbered search's
/// alone: the cursor search refuses them.
/// </summary>
public enum CaseSearchOrder
{
    ReceivedDesc,
    ReceivedAsc,
    ReferenceAsc,
    ReferenceDesc,
    RegistrationAsc,
    RegistrationDesc,
    ClaimantAsc,
    ClaimantDesc,
    PrincipalAsc,
    PrincipalDesc,

    /// <summary>By the Case's one due instant.</summary>
    DueAsc,
    DueDesc,

    /// <summary>By the assigned Engineer's name.</summary>
    EngineerAsc,
    EngineerDesc,

    /// <summary>By the stage words: a Held Case with a review date reads before Query.</summary>
    StageAsc,
    StageDesc,

    /// <summary>By a Held Case's review date.</summary>
    HoldReviewAsc,
    HoldReviewDesc
}

public sealed record SearchCasesQuery(
    ActionActor Actor,
    CaseSearchFilters Filters,
    int Page = 1,
    int PageSize = 25,
    CaseSearchOrder Order = CaseSearchOrder.ReceivedDesc);

/// <summary>
/// One case as a list row. <see cref="VehicleMake"/> and
/// <see cref="VehicleModel"/> ride the same projection so the Search page can
/// draw its vehicle column and selected-case preview from the search read
/// alone; they are display facts, not filters. The accident circumstances are
/// not on the row: <see cref="IGetCaseCircumstances"/> reads them for one Case.
/// </summary>
public sealed record CaseSearchItem(
    Guid CaseId,
    string Reference,
    string? AuditReference,
    CaseType CaseType,
    string Principal,
    CaseLifecycleState State,
    Guid? EngineerId,
    string? Registration,
    string? Claimant,
    string? ClaimNumber,
    DateTimeOffset ReceivedAtUtc,
    string Origin,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? DueAtUtc = null,
    string? VehicleMake = null,
    string? VehicleModel = null)
{
    /// <summary>
    /// The case's recorded completeness facts (<see cref="CaseCompleteness"/>),
    /// so a Not ready list can say what each case is still missing without a
    /// second query per row. Null when the store did not project them.
    /// </summary>
    public bool? InstructionComplete { get; init; }

    public bool? ImagesComplete { get; init; }

    /// <summary>
    /// When the Case was in fact received, set only where staff changed its
    /// Received date.
    /// </summary>
    public DateTimeOffset? ReceivedBeforeChangeAtUtc { get; init; }

    /// <summary>
    /// What a standalone Audit works from, taken from its Principal when the
    /// Case was created; the original engineer's report on every other
    /// Case type.
    /// </summary>
    public AuditWorkflowKind AuditWorkflow { get; init; }

    /// <summary>The hold's review date when the Case is Held with one, so a list can read "Held · review on 24 Sep".</summary>
    public DateOnly? HoldReviewOn { get; init; }

    /// <summary>
    /// The member of staff whose edit lease on the Case is live, so a list can
    /// say who is editing it before anyone opens it; null when nobody is.
    /// </summary>
    public Guid? EditingStaffId { get; init; }

    /// <summary>When the current hold was placed; null unless the Case is Held.</summary>
    public DateTimeOffset? HeldAtUtc { get; init; }

    /// <summary>When the Case entered its current state, so Review ageing counts from the transition.</summary>
    public DateTimeOffset? StateEnteredAtUtc { get; init; }

    /// <summary>Whether the Case holds an open query, which a list reads as the Query stage.</summary>
    public bool HasOpenQuery { get; init; }

    /// <summary>
    /// The Triage state of a Triage Case row (<see cref="CaseType"/> is
    /// <see cref="CaseType.Triage"/>), which has no Case workflow: the
    /// positional <see cref="State"/> is unused for such a row. Null for
    /// every other Case. Rows of Triage Cases appear only when the search asks
    /// for them (<see cref="CaseSearchFilters.IncludeTriage"/>).
    /// </summary>
    public Pegasus.Core.Triage.TriageState? TriageState { get; init; }

    /// <summary>
    /// The Case workflow's version, and whether the Case is archived: the facts
    /// a destination search checks without a second read. Null (and false) for
    /// a Triage Case, which has no workflow.
    /// </summary>
    public long? WorkflowVersion { get; init; }

    public bool Archived { get; init; }

    /// <summary>The Triage record's version, null for a Case with no Triage record.</summary>
    public long? TriageVersion { get; init; }
}

public sealed record SearchCasesResult(
    IReadOnlyList<CaseSearchItem> Items,
    int Page,
    int PageSize,
    bool HasPreviousPage,
    bool HasNextPage);

/// <summary>
/// A live lease as other readers see it. <paramref name="HolderKind"/> is null only for a lease
/// retained before the holder's kind was recorded; such a holder is nobody's and stays read-only
/// to every actor until the lease expires.
/// </summary>
public sealed record CaseEditLeaseSnapshot(
    string Holder,
    ActorKind? HolderKind,
    DateTimeOffset ExpiresAtUtc,
    string OperationKey,
    long Generation = 0);

public sealed record CaseGuidanceEntry(string EventType, string OrganizationName, long TemplateVersion, string Text);

public sealed record CaseHistoryEntry(
    string EventType,
    string Actor,
    string ActorKind,
    DateTimeOffset OccurredAtUtc,
    string? Reason,
    long BeforeVersion,
    long AfterVersion)
{
    /// <summary>
    /// The operator-facing name for <see cref="Actor"/>, resolved by <see cref="GetCaseNotesSection"/>
    /// (see <see cref="ActorDisplayNames"/>). Defaults to the
    /// same honest "not yet resolved" fallback a missing account gets, so a caller
    /// that forgets to populate it never renders the raw subject id.
    /// </summary>
    public string ActorDisplayName { get; init; } = ActorDisplayNames.UnknownStaff;

    /// <summary>
    /// The persisted event's own stable identifier, appended so
    /// existing positional construction keeps compiling. Populated by the
    /// store from the row it read the entry from; a history entry built any
    /// other way (e.g. in a test fake) never had one and stays
    /// <see cref="Guid.Empty"/>.
    /// </summary>
    public Guid EntryId { get; init; }

    /// <summary>The member of staff did it through their connector.</summary>
    public bool ViaConnector { get; init; }

    public IReadOnlyList<CaseGuidanceEntry> Guidance { get; init; } = [];
}

public sealed record CaseCorrespondenceEmail(
    Guid RetainedMessageId,
    DateTimeOffset ReceivedAtUtc,
    string? EffectiveSenderAddress,
    string? SenderDisplayName,
    string? SenderAddress,
    string? Subject,
    MailCategory? Classification,
    string? SourceSha256 = null,
    bool IsSent = false)
{
    /// <summary>
    /// The current classification's version, which a correction posted from
    /// the row (Tag as query) must name; null for a message with no decision.
    /// </summary>
    public long? ClassificationVersion { get; init; }

    /// <summary>
    /// The message's non-withdrawn query, if it has one: open reads Query,
    /// resolved reads Done. Absent when the message holds no such query.
    /// </summary>
    public CaseQuerySummary? Query { get; init; }
}

/// <summary>
/// One query on a Case (see docs/product/cases.md): a linked e-mail,
/// shown through its message, or a staff-logged query with its channel and
/// details. Open while <see cref="ClosedAs"/> is null. A new query is
/// Unassigned until taken or assigned.
/// </summary>
public sealed record CaseQueryItem(
    Guid Id,
    CaseQuerySource Source,
    CaseQueryChannel? Channel,
    string? Details,
    CaseCorrespondenceEmail? Message,
    DateTimeOffset RaisedAtUtc,
    string RaisedByKind,
    string RaisedBy,
    CaseQueryClosure? ClosedAs,
    DateTimeOffset? ClosedAtUtc,
    string? ClosedByKind,
    string? ClosedBy)
{
    public bool IsOpen => ClosedAs is null;

    public string RaisedByDisplayName { get; init; } = RaisedBy;

    public string? ClosedByDisplayName { get; init; } = ClosedBy;

    /// <summary>The staff member the query is assigned to; null while Unassigned.</summary>
    public Guid? AssigneeStaffId { get; init; }

    /// <summary>That person's name, resolved on read; null while Unassigned.</summary>
    public string? AssignedTo { get; init; }
}

/// <summary>
/// The open query the Next action routes to: a mail query leads to that
/// message's reply, a logged query to Mark done.
/// </summary>
public sealed record CaseOpenQueryRoute(Guid QueryId, CaseQuerySource Source, Guid? RetainedMessageId);

/// <summary>
/// A message's non-withdrawn query, as Correspondence and the Inbox read it:
/// open or done, and who holds it.
/// </summary>
public sealed record CaseQuerySummary(Guid Id, bool IsOpen, string? AssignedTo);

/// <summary>
/// The record-level notes shown read-only on a Case's Overview beside the Case's own:
/// the Principal record's and the Claim source record's "Notes on every Case". They are
/// read live from the records when the Case is read and never copied onto it, so a change
/// to a record shows on every Case at once.
/// </summary>
public sealed record CaseRecordNotes(string? PrincipalNotes, string? ClaimSourceNotes);

public sealed record GetCaseQuery(
    Guid CaseId,
    ActionActor Actor,
    CaseWorkSelector Work = CaseWorkSelector.Current);

/// <summary>
/// A bounded read of a case: its identity, workflow and lease, with the
/// document, history and task lists collapsed to their counts so a host that
/// only needs to know how much a case carries never pays to read it all.
/// </summary>
public sealed record GetCaseHeaderQuery(Guid CaseId, ActionActor Actor);

/// <summary>
/// The common identity, workflow, live-lease and custody-state facts every
/// lazily rendered Case section needs. It deliberately has no body
/// collections: each section supplies only its own content.
/// </summary>
/// <param name="StandaloneAuditEvidenceId">
/// The standalone-Audit evidence an Audit kept at intake, read with the Case
/// row, so a caller holding only the frame knows whether
/// <see cref="OriginalReportPolicy.IsMissing"/> turns on the Case's
/// documents.
/// </param>
public sealed record CaseSectionFrame(
    CaseSearchItem Summary,
    CaseWorkflowRecord Workflow,
    CaseEditLeaseSnapshot? ActiveEditLease,
    string? CustodyFolderRemoteId = null,
    CaseCustodyState CustodyState = CaseCustodyState.Pending,
    CaseWorkSet? Works = null,
    Guid? StandaloneAuditEvidenceId = null)
{
    /// <summary>
    /// The request to edit standing against <see cref="ActiveEditLease"/>,
    /// read with the lease; null when none stands.
    /// </summary>
    public CaseEditRequestSnapshot? EditRequest { get; init; }

    /// <summary>
    /// The rule of the Claim Source the Case names, read live, for an
    /// Inspection + Audit Case that has no Audit yet and whose Claim Source's
    /// Audit reports setting is not Allow; null otherwise. Whether it
    /// withholds the Audit is <see cref="CaseAuditLimit.Withholds"/>.
    /// </summary>
    public CaseAuditLimit? AuditLimit { get; init; }
}

/// <summary>
/// The already-authorized page inputs a directly rendered body may reuse. A
/// fragment leaves these absent and obtains the same content through its
/// focused reader. A supplied frame is request-local and must belong to the
/// requested Case.
/// </summary>
/// <param name="ColleagueIsEditing">
/// A colleague holds the Case's edit lease, as the page knows it; only the
/// Tasks body uses it, to know whether task actions are offered
/// (<see cref="CaseTaskActions.MayChange"/>).
/// </param>
public sealed record GetCaseSectionQuery(
    Guid CaseId,
    ActionActor Actor,
    AssessmentWorkspace? AssessmentWorkspace = null,
    bool HasAssessmentWorkspace = false,
    CaseDataProjection? Data = null,
    IReadOnlyList<CaseDocument>? Documents = null,
    CaseSectionFrame? Frame = null,
    CaseWorkSelector Work = CaseWorkSelector.Current,
    bool ColleagueIsEditing = false,
    int NotesPage = 1,
    int HistoryPage = 1);

/// <summary>
/// The Case page's first-response frame. It keeps the identity, workflow,
/// accepted data and report files that the permanently rendered page consumes,
/// but deliberately excludes deferred section bodies. <see cref="OpenTasks"/>
/// are the Case's open tasks, oldest first, once Report sent is recorded; none
/// (null or empty) before.
/// </summary>
public sealed record CasePageFrame(
    CaseSectionFrame Frame,
    IReadOnlyList<CaseDocument> Documents,
    IReadOnlyList<RetainedApprovedMailboxReportSentEvidence> AvailableReportSentEvidence,
    CaseRecordNotes RecordNotes,
    CaseDataProjection Data,
    Guid? CancellationMessageId = null,
    IReadOnlyList<CaseLinkedTriage>? LinkedTriage = null,
    IReadOnlyList<CaseOpenTask>? OpenTasks = null)
{
    public CaseSearchItem Summary => Frame.Summary;
    public CaseWorkflowRecord Workflow => Frame.Workflow;
    public CaseEditLeaseSnapshot? ActiveEditLease => Frame.ActiveEditLease;
    public CaseAuditLimit? AuditLimit => Frame.AuditLimit;

    /// <summary>The oldest open query, read only while the Case has one; null otherwise.</summary>
    public CaseOpenQueryRoute? OldestOpenQuery { get; init; }

    /// <summary>
    /// The open task that is the Case's Next action in place of the computed step: read only
    /// while the Case has a Next action that one could replace; null otherwise.
    /// </summary>
    public CaseOpenTask? TakeoverTask { get; init; }

    /// <summary>The Case's active alerts, oldest first; none on a closed or archived Case.</summary>
    public IReadOnlyList<CaseAlert> Alerts { get; init; } = [];

    /// <summary>The Case's pinned notes, the latest pinned first.</summary>
    public IReadOnlyList<CasePinnedNote> PinnedNotes { get; init; } = [];
}

/// <summary>
/// The persistence half of <see cref="CasePageFrame"/>. <see
/// cref="LinkedCancellationMessageId"/> is the newest retained message currently
/// linked to the Case whose current classification is a received cancellation;
/// the store reads it only while <see cref="CaseCancellationNotice.Applies"/>.
/// The store reads <see cref="OpenTasks"/> only once Report sent is recorded.
/// </summary>
public sealed record CasePageFrameData(
    CaseSectionFrame Frame,
    IReadOnlyList<CaseDocument> Documents,
    IReadOnlyList<RetainedApprovedMailboxReportSentEvidence> AvailableReportSentEvidence,
    CaseRecordNotes RecordNotes,
    Guid? LinkedCancellationMessageId = null,
    IReadOnlyList<CaseLinkedTriage>? LinkedTriage = null,
    IReadOnlyList<CaseOpenTask>? OpenTasks = null)
{
    /// <summary>The oldest open query, read only while the workflow says the Case has one.</summary>
    public CaseOpenQueryRoute? OldestOpenQuery { get; init; }

    /// <summary>The open task that takes over the Case's Next action, read only while one could.</summary>
    public CaseOpenTask? TakeoverTask { get; init; }

    /// <summary>The Case's active alerts, oldest first; none on a closed or archived Case.</summary>
    public IReadOnlyList<CaseAlert> Alerts { get; init; } = [];

    /// <summary>The Case's pinned notes, the latest pinned first.</summary>
    public IReadOnlyList<CasePinnedNote> PinnedNotes { get; init; } = [];
}

/// <summary>
/// A Triage Case linked to this Case (see docs/product/intake.md), as the Case aside
/// lists it: its <c>t.</c> Case/PO, state and current finding, whose two
/// dimensions are each null until recorded.
/// </summary>
public sealed record CaseLinkedTriage(
    Guid CaseId,
    string Reference,
    TriageState State,
    RoadworthinessFinding? Roadworthiness,
    AssessmentFinding? Assessment);

/// <summary>
/// The cancellation an open Case shows in its Next action (see
/// docs/product/cases.md): the newest linked received message whose current classification
/// is a cancellation, while the Case is neither closed nor archived. The
/// classification is read live, so a correction shows or clears it at once.
/// </summary>
public static class CaseCancellationNotice
{
    /// <summary>Whether the Case can show a cancellation: it is neither closed nor archived.</summary>
    public static bool Applies(CaseWorkflowRecord workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return workflow.Archive is null && !CaseLifecycleRules.IsTerminal(workflow.State);
    }
}

public sealed record CaseVehicleSection(
    CaseSectionFrame Frame,
    CaseDataProjection Data,
    VehicleLookupObservation? LatestVehicleObservation,
    CaseAssessmentProjection? Assessment);

public sealed record CaseValuationSection(
    CaseSectionFrame Frame,
    CaseDataProjection Data,
    CaseAssessmentProjection? Assessment);

/// <summary>
/// One page of a Notes section tab, newest first, with the number of entries
/// the tab holds in all.
/// </summary>
public sealed record CaseTimelinePage(IReadOnlyList<CaseHistoryEntry> Items, int Total, int Page)
{
    /// <summary>The entries a tab shows at a time.</summary>
    public const int Size = 50;

    public static CaseTimelinePage Empty { get; } = new([], 0, 1);

    public int PageCount => PageCountOf(Total);

    public static int PageCountOf(int total) => Math.Max(1, (total + Size - 1) / Size);

    /// <summary>The page shown for a requested one: the first for none, the last for one past the end.</summary>
    public static int Clamp(int requested, int total) => Math.Clamp(requested, 1, PageCountOf(total));
}

/// <summary>
/// The Case's timeline as the Notes section reads it: what was written
/// about the Case, and everything else that happened to it.
/// </summary>
public sealed record CaseTimeline(CaseTimelinePage Notes, CaseTimelinePage History)
{
    /// <summary>The <see cref="CaseHistoryEntry.EntryId"/> of each pinned note.</summary>
    public IReadOnlyList<Guid> PinnedNoteIds { get; init; } = [];
}

public sealed record CaseNotesSection(
    CaseSectionFrame Frame,
    CaseTimelinePage Notes,
    CaseTimelinePage History)
{
    /// <summary>The <see cref="CaseHistoryEntry.EntryId"/> of each pinned note.</summary>
    public IReadOnlyList<Guid> PinnedNoteIds { get; init; } = [];
}

/// <summary>
/// The Queries body: every query raised on the Case, open ones first, each
/// newest first, then the resolved ones. Withdrawn queries are not listed.
/// </summary>
public sealed record CaseQueriesSection(
    CaseSectionFrame Frame,
    IReadOnlyList<CaseQueryItem> Queries);

/// <summary>
/// The Tasks body source: the Case's tasks, open ones first; the names of the
/// enabled staff they are assigned to; and the enabled staff, an open task's Assign
/// choices, read only while an Assign form can render or a task names an assignee. A task
/// held by an account that is no longer enabled has no name here and reads Unassigned
/// (operator, 22 October 2026).
/// </summary>
public sealed record CaseTasksSection(
    CaseSectionFrame Frame,
    IReadOnlyList<CaseTaskRecord> Tasks,
    IReadOnlyDictionary<Guid, string> AssigneeNames,
    IReadOnlyList<CaseEngineerChoice> AssigneeChoices);

/// <summary>
/// Whether the Tasks body offers its actions: a Held or closed Case, an archived
/// one and a Case a colleague is editing show the list without them. The Tasks
/// body and the page that draws it both ask here.
/// </summary>
public static class CaseTaskActions
{
    public static bool MayChange(CaseWorkflowRecord workflow, bool colleagueIsEditing)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return !CaseLifecycleRules.IsTerminal(workflow.State)
            && workflow.State != CaseLifecycleState.Held
            && workflow.Archive is null
            && !colleagueIsEditing;
    }
}

/// <summary>
/// The Files body source. Documents and correspondence belong together because
/// the section renders them together; history, tasks and unrelated Case bodies do not.
/// </summary>
public sealed record CaseFilesSection(
    CaseSectionFrame Frame,
    IReadOnlyList<CaseDocument> Documents,
    string? CustodyFolderRemoteId,
    CaseCustodyState CustodyState,
    IReadOnlyList<CaseCorrespondenceEmail> CorrespondenceEmails,
    Guid? StandaloneAuditEvidenceId = null,
    CaseCustodyState? AuditCustodyState = null,
    string? AuditCustodyFolderRemoteId = null);

/// <summary>
/// Persistence material used only to prove a fragment's render-only lease
/// header. It never exposes the retained token or token hash.
/// </summary>
public sealed record CaseRenderLeaseValidation(
    Guid CaseId,
    long CaseVersion,
    ActorKind? HolderKind,
    string? Holder,
    DateTimeOffset? ExpiresAtUtc,
    bool HasTokenHash,
    bool TokenMatches);

public sealed record CaseHeader(
    CaseSearchItem Summary,
    CaseWorkflowRecord Workflow,
    CaseEditLeaseSnapshot? ActiveEditLease,
    int DocumentCount,
    int HistoryCount,
    int OpenTaskCount,
    CaseWorkSet? Works = null);

public interface ICaseQueryStore
{
    Task<SearchCasesResult> SearchAsync(
        SearchCasesQuery query,
        CancellationToken cancellationToken);

    /// <summary>
    /// A case's summary, workflow and edit-lease facts, with its document,
    /// history and open-task lists reduced to their counts instead of
    /// materializing every row.
    /// </summary>
    Task<CaseHeader?> GetHeaderAsync(
        GetCaseHeaderQuery query,
        CancellationToken cancellationToken);

    /// <summary>
    /// The frame required by a Case body. Unlike <see cref="GetHeaderAsync"/>,
    /// it does not count document, history or task rows.
    /// </summary>
    Task<CaseSectionFrame?> GetSectionFrameAsync(
        Guid caseId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads the non-deferred body of the initial Case page. The unlinked
    /// sent evidence is read only where the page can draw it: the Primary work
    /// or a Case in Report preparation; otherwise the list is empty.
    /// </summary>
    Task<CasePageFrameData?> GetPageFrameAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads the Notes section's two tabs, each newest first and
    /// <see cref="CaseTimelinePage.Size"/> at a time: the Case notes, and
    /// every other entry of the timeline. A page past the end reads the last.
    /// </summary>
    Task<CaseTimeline> ListTimelineAsync(
        Guid caseId,
        int notesPage,
        int historyPage,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads the Case's queries for the Queries section: every open or
    /// resolved query, a mail query carrying its message, in no set order.
    /// </summary>
    Task<IReadOnlyList<CaseQueryItem>> ListCaseQueriesAsync(
        Guid caseId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads the document-oriented body used by Files. A caller that already
    /// holds a Case-bound frame supplies it so this reader does not reread the
    /// workflow and summary.
    /// </summary>
    Task<CaseFilesSectionData?> GetFilesSectionAsync(
        Guid caseId,
        bool includeDocuments,
        CaseSectionFrame? frame,
        CancellationToken cancellationToken);

    /// <summary>Gets only the material needed to prove a render-only lease header.</summary>
    Task<CaseRenderLeaseValidation?> GetRenderLeaseValidationAsync(
        Guid caseId,
        string presentedToken,
        CancellationToken cancellationToken);

    /// <summary>Returns display references for a bounded set of Cases.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetReferencesAsync(
        IReadOnlyCollection<Guid> caseIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// The keyset-paged sibling of <see cref="SearchAsync"/>. The
    /// after-values are the decoded cursor's sort position: <paramref
    /// name="afterReceivedAtUtc"/> for the two received-date orders,
    /// <paramref name="afterSortText"/> for every text-column order; both
    /// null on the first page. <paramref name="fetchCount"/> is the caller's
    /// limit plus one, so it can tell whether another page follows.
    /// </summary>
    Task<IReadOnlyList<CaseSearchItem>> SearchByCursorAsync(
        CaseSearchFilters filters,
        CaseSearchOrder order,
        DateTimeOffset? afterReceivedAtUtc,
        string? afterSortText,
        Guid? afterId,
        int fetchCount,
        CancellationToken cancellationToken);

    /// <summary>
    /// A case's document occurrences, newest recorded first then occurrence
    /// id. The row unit is the occurrence —
    /// not the document — so a document carrying more occurrences than the
    /// caller's limit still enumerates every one of them across consecutive
    /// pages; a document-unit page cannot split one document's occurrences.
    /// <paramref name="afterRecordedAtUtc"/>/<paramref name="afterId"/> are
    /// the decoded cursor's sort position, both null on the first page.
    /// </summary>
    Task<IReadOnlyList<CaseDocumentPageItem>> ListDocumentsByCursorAsync(
        Guid caseId,
        DateTimeOffset? afterRecordedAtUtc,
        Guid? afterId,
        int fetchCount,
        CancellationToken cancellationToken);

    /// <summary>
    /// A case's history, newest event first then entry id.
    /// <paramref name="afterOccurredAtUtc"/>/<paramref name="afterId"/> are
    /// the decoded cursor's sort position, both null on the first page.
    /// </summary>
    Task<IReadOnlyList<CaseHistoryEntry>> ListHistoryByCursorAsync(
        Guid caseId,
        DateTimeOffset? afterOccurredAtUtc,
        Guid? afterId,
        int fetchCount,
        CancellationToken cancellationToken);
}

public interface ISearchCases
{
    Task<SearchCasesResult> ExecuteAsync(
        SearchCasesQuery query,
        CancellationToken cancellationToken);
}

public interface IGetCaseHeader
{
    Task<CaseHeader?> ExecuteAsync(
        GetCaseHeaderQuery query,
        CancellationToken cancellationToken);
}

public interface IGetCasePageFrame
{
    Task<CasePageFrame?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// What a Case edit reads beside the operator's submitted values: the Case's
/// frame and its current work's data. It supplies unshown values and state
/// checks, never write authority; the write still carries the submitted
/// version and lease.
/// </summary>
public sealed record CaseEditBasis(CaseSectionFrame Frame, CaseDataProjection Data)
{
    public CaseSearchItem Summary => Frame.Summary;

    public CaseWorkflowRecord Workflow => Frame.Workflow;
}

/// <summary>
/// The bounded read a Save needs: the frame and the data, not documents,
/// history or tasks.
/// </summary>
public interface IGetCaseEditBasis
{
    Task<CaseEditBasis?> ExecuteAsync(GetCaseQuery query, CancellationToken cancellationToken);
}

public sealed class GetCaseEditBasis(
    ICaseQueryStore store,
    ICaseDataQueries caseDataQueries) : IGetCaseEditBasis
{
    public async Task<CaseEditBasis?> ExecuteAsync(GetCaseQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(query));
        }

        // The data read needs only the identity and the work, not the frame,
        // and each store opens its own context, so the two overlap.
        var frameTask = store.GetSectionFrameAsync(query.CaseId, cancellationToken);
        var dataTask = caseDataQueries.GetAsync(query.CaseId, query.Work, cancellationToken);
        await Task.WhenAll(frameTask, dataTask);
        var frame = frameTask.Result;
        if (frame is null)
        {
            return null;
        }

        var data = dataTask.Result
            ?? throw new InvalidDataException("The accepted case is missing its typed data projection.");
        if (data.Identity.CaseId != frame.Workflow.CaseId)
        {
            throw new InvalidDataException("A composed case projection belongs to another case.");
        }

        return new(frame, data);
    }
}

/// <summary>
/// The authorized frame-only read of a Case: its summary, workflow, lease,
/// custody and works, without the accepted data or any body. The Cases queue
/// detail reads it; a caller that needs the data reads
/// <see cref="IGetCaseEditBasis"/>.
/// </summary>
public interface IGetCaseSectionFrame
{
    Task<CaseSectionFrame?> ExecuteAsync(GetCaseQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// Requires <see cref="StaffAccessRight.PerformCasework"/> and a case
/// identifier, then returns the store's frame; null when the Case has no
/// workflow.
/// </summary>
public sealed class GetCaseSectionFrame(ICaseQueryStore store) : IGetCaseSectionFrame
{
    private readonly ICaseQueryStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<CaseSectionFrame?> ExecuteAsync(GetCaseQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(query));
        }
        return _store.GetSectionFrameAsync(query.CaseId, cancellationToken);
    }
}

/// <summary>
/// The persistence half of <see cref="CaseFilesSection"/>. It contains only
/// Files-owned rows; the page frame supplies the already-rendered documents.
/// </summary>
/// <remarks>
/// <see cref="AuditCustodyState"/> is the Audit's <c>a.</c> folder, present
/// only once the Case has an Audit work.
/// </remarks>
public sealed record CaseFilesSectionData(
    CaseSectionFrame Frame,
    IReadOnlyList<CaseDocument> Documents,
    string? CustodyFolderRemoteId,
    CaseCustodyState CustodyState,
    IReadOnlyList<CaseCorrespondenceEmail> CorrespondenceEmails,
    Guid? StandaloneAuditEvidenceId = null,
    CaseCustodyState? AuditCustodyState = null,
    string? AuditCustodyFolderRemoteId = null);

public interface IGetCaseVehicleSection
{
    Task<CaseVehicleSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken);
}

public interface IGetCaseValuationSection
{
    Task<CaseValuationSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken);
}

public interface IGetCaseNotesSection
{
    Task<CaseNotesSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken);
}

public interface IGetCaseQueriesSection
{
    Task<CaseQueriesSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken);
}

public interface IGetCaseTasksSection
{
    Task<CaseTasksSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken);
}

public interface IGetCaseFilesSection
{
    Task<CaseFilesSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken);
}

public sealed record ValidateCaseRenderLeaseQuery(Guid CaseId, ActionActor Actor, string Token);

public interface IValidateCaseRenderLease
{
    Task<bool> ExecuteAsync(ValidateCaseRenderLeaseQuery query, CancellationToken cancellationToken);
}

public sealed class GetCasePageFrame(
    ICaseQueryStore store,
    ICaseDataQueries caseDataQueries,
    IStaffAccountQueries staffAccounts) : IGetCasePageFrame
{
    public async Task<CasePageFrame?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken)
    {
        CaseSectionQueries.Validate(query);
        // A caller that already holds the Case's data as the Case now stands
        // (the save's own projection, answering the commit it just made) hands
        // it in and the data read is skipped (#1951); it is used only while the
        // frame shows the same version and state, so a write that landed in
        // between is read, not papered over. Otherwise the two reads need only
        // the Case id and work, and each opens its own context, so they run
        // together. A missing Case is a quiet null from the frame whatever the
        // data read returned.
        var frameRead = store.GetPageFrameAsync(query.CaseId, query.Work, cancellationToken);
        var dataRead = query.Data is null
            ? caseDataQueries.GetAsync(query.CaseId, query.Work, cancellationToken)
            : Task.FromResult<CaseDataProjection?>(query.Data);
        try
        {
            // Both reads end before this method does, so neither outlives the
            // request or faults unobserved. A frame fault is the one reported.
            await Task.WhenAll(frameRead, dataRead);
        }
        catch (Exception) when (frameRead.IsCompletedSuccessfully && frameRead.Result is null)
        {
            // A missing Case is a quiet null; the unused data read cannot change that.
            return null;
        }

        var frame = frameRead.Result;
        if (frame is null)
        {
            return null;
        }

        var read = dataRead.Result;
        if (query.Data is { } known
            && (known.Version != frame.Frame.Workflow.Version || known.State != frame.Frame.Workflow.State))
        {
            read = await caseDataQueries.GetAsync(query.CaseId, query.Work, cancellationToken);
        }
        var data = read
            ?? throw new InvalidDataException("The accepted case is missing its typed data projection.");
        // The names are read only for a Case with an alert or a pinned note.
        IReadOnlyDictionary<Guid, string> names = frame.Alerts.Count == 0 && frame.PinnedNotes.Count == 0
            ? new Dictionary<Guid, string>()
            : await ActorDisplayNames.ResolveStaffNamesAsync(
                staffAccounts,
                frame.Alerts.Select(alert => alert.RaisedByStaffId).OfType<Guid>()
                    .Concat(frame.PinnedNotes
                        .Where(note => note.ActorKind == nameof(ActorKind.Staff) && Guid.TryParse(note.Actor, out _))
                        .Select(note => Guid.Parse(note.Actor))),
                cancellationToken);
        return new(
            frame.Frame,
            frame.Documents,
            frame.AvailableReportSentEvidence,
            frame.RecordNotes,
            data,
            CaseCancellationNotice.Applies(frame.Frame.Workflow) ? frame.LinkedCancellationMessageId : null,
            frame.LinkedTriage,
            frame.OpenTasks)
        {
            Alerts = [.. frame.Alerts.Select(alert => alert with
            {
                RaisedByName = CaseAlertRequests.Name(alert.RaisedByStaffId, names)
            })],
            PinnedNotes = [.. frame.PinnedNotes.Select(note => note with
            {
                ActorDisplayName = Enum.TryParse<ActorKind>(note.ActorKind, out var kind)
                    ? ActorDisplayNames.Resolve(kind, note.Actor, names)
                    : ActorDisplayNames.UnknownStaff
            })],
            TakeoverTask = frame.TakeoverTask,
            OldestOpenQuery = frame.OldestOpenQuery
        };
    }
}

public sealed class GetCaseVehicleSection(
    ICaseQueryStore store,
    IGetAssessmentWorkspace workspaces,
    ICaseDataQueries caseDataQueries,
    IVehicleEvidenceQueries vehicleEvidenceQueries) : IGetCaseVehicleSection
{
    public async Task<CaseVehicleSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken)
    {
        CaseSectionQueries.Validate(query);
        var (frame, workspace) = await CaseSectionQueries.FrameAndWorkspaceAsync(
            query, store, workspaces, cancellationToken);
        if (frame is null)
        {
            return null;
        }

        var data = workspace?.Data ?? query.Data ?? await caseDataQueries.GetAsync(query.CaseId, query.Work, cancellationToken)
            ?? throw new InvalidDataException("The accepted case is missing its typed data projection.");
        // The workspace reads the Case's latest observation, so a workspace
        // without one means the Case has none; the evidence is not read again.
        var evidence = workspace is not null
            ? workspace.LatestVehicleObservation
            : (await vehicleEvidenceQueries.GetAsync(query.CaseId, cancellationToken))?.LatestObservation;
        return new(frame, data, evidence, workspace?.Assessment);
    }
}

public sealed class GetCaseValuationSection(
    ICaseQueryStore store,
    IGetAssessmentWorkspace workspaces,
    ICaseDataQueries caseDataQueries) : IGetCaseValuationSection
{
    public async Task<CaseValuationSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken)
    {
        CaseSectionQueries.Validate(query);
        var (frame, workspace) = await CaseSectionQueries.FrameAndWorkspaceAsync(
            query, store, workspaces, cancellationToken);
        if (frame is null)
        {
            return null;
        }

        var data = workspace?.Data ?? query.Data ?? await caseDataQueries.GetAsync(query.CaseId, query.Work, cancellationToken)
            ?? throw new InvalidDataException("The accepted case is missing its typed data projection.");
        return new(frame, data, workspace?.Assessment);
    }
}

public sealed class GetCaseNotesSection(
    ICaseQueryStore store,
    IStaffAccountQueries staffAccounts) : IGetCaseNotesSection
{
    public async Task<CaseNotesSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken)
    {
        CaseSectionQueries.Validate(query);
        var frame = query.Frame ?? await store.GetSectionFrameAsync(query.CaseId, cancellationToken);
        if (frame is null)
        {
            return null;
        }

        var timeline = await store.ListTimelineAsync(
            query.CaseId, query.NotesPage, query.HistoryPage, cancellationToken);
        var staffIds = timeline.Notes.Items.Concat(timeline.History.Items)
            .Where(entry => entry.ActorKind == nameof(ActorKind.Staff) && Guid.TryParse(entry.Actor, out _))
            .Select(entry => Guid.Parse(entry.Actor));
        var names = await ActorDisplayNames.ResolveStaffNamesAsync(staffAccounts, staffIds, cancellationToken);
        CaseTimelinePage Named(CaseTimelinePage page) => page with
        {
            Items = page.Items.Select(entry => entry with
            {
                ActorDisplayName = Enum.TryParse<ActorKind>(entry.ActorKind, out var kind)
                    ? ActorDisplayNames.Resolve(kind, entry.Actor, names)
                    : ActorDisplayNames.UnknownStaff
            }).ToArray()
        };
        return new(frame, Named(timeline.Notes), Named(timeline.History))
        {
            PinnedNoteIds = timeline.PinnedNoteIds
        };
    }
}

public sealed class GetCaseQueriesSection(
    ICaseQueryStore store,
    IStaffAccountQueries staffAccounts) : IGetCaseQueriesSection
{
    public async Task<CaseQueriesSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken)
    {
        CaseSectionQueries.Validate(query);
        var frame = query.Frame ?? await store.GetSectionFrameAsync(query.CaseId, cancellationToken);
        if (frame is null)
        {
            return null;
        }

        var queries = await store.ListCaseQueriesAsync(query.CaseId, cancellationToken);
        var staffIds = queries
            .SelectMany(item => new[] { (item.RaisedByKind, item.RaisedBy), (item.ClosedByKind, item.ClosedBy) })
            .Where(pair => pair.Item1 == nameof(ActorKind.Staff) && Guid.TryParse(pair.Item2, out _))
            .Select(pair => Guid.Parse(pair.Item2!))
            .Concat(queries.Select(item => item.AssigneeStaffId).OfType<Guid>());
        var names = await ActorDisplayNames.ResolveStaffNamesAsync(staffAccounts, staffIds, cancellationToken);
        return new(frame, queries
            .OrderBy(item => item.IsOpen ? 0 : 1)
            .ThenByDescending(item => item.RaisedAtUtc)
            .Select(item => item with
            {
                RaisedByDisplayName = Display(item.RaisedByKind, item.RaisedBy, names),
                ClosedByDisplayName = item.ClosedByKind is null || item.ClosedBy is null
                    ? null
                    : Display(item.ClosedByKind, item.ClosedBy, names),
                AssignedTo = item.AssigneeStaffId is { } assignee && names.TryGetValue(assignee, out var assigned)
                    ? assigned
                    : null
            })
            .ToArray());
    }

    private static string Display(string kind, string subject, IReadOnlyDictionary<Guid, string> names) =>
        Enum.TryParse<ActorKind>(kind, out var parsed)
            ? ActorDisplayNames.Resolve(parsed, subject, names)
            : ActorDisplayNames.UnknownStaff;
}

public sealed class GetCaseTasksSection(
    ICaseQueryStore store,
    ICaseTaskQueries tasks,
    ICaseEngineerChoices enabledStaff) : IGetCaseTasksSection
{
    public async Task<CaseTasksSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken)
    {
        CaseSectionQueries.Validate(query);
        var frame = query.Frame ?? await store.GetSectionFrameAsync(query.CaseId, cancellationToken);
        if (frame is null)
        {
            return null;
        }

        var listed = await tasks.ListAsync(query.CaseId, cancellationToken);
        var assigneeIds = new HashSet<Guid>();
        var anyOpen = false;
        foreach (var task in listed)
        {
            if (task.AssigneeId is { } assigneeId)
            {
                assigneeIds.Add(assigneeId);
            }
            anyOpen |= task.State == CaseTaskState.Open;
        }

        // The enabled staff are an open task's Assign choices and the only
        // names an assignee reads as, so a task held by an account no longer
        // enabled reads Unassigned and has no option of its own (operator,
        // 22 October 2026). They are read once, and only when an Assign form
        // can render (a task is open and the actions are offered) or a task
        // names an assignee.
        var assignOffered = anyOpen && CaseTaskActions.MayChange(frame.Workflow, query.ColleagueIsEditing);
        IReadOnlyList<CaseEngineerChoice> enabled = assignOffered || assigneeIds.Count > 0
            ? await enabledStaff.GetAsync(query.Actor, cancellationToken)
            : [];
        var names = new Dictionary<Guid, string>();
        foreach (var choice in enabled)
        {
            if (assigneeIds.Contains(choice.StaffId))
            {
                names[choice.StaffId] = choice.DisplayName;
            }
        }
        return new(frame, listed, names, enabled);
    }
}

public sealed class GetCaseFilesSection(ICaseQueryStore store) : IGetCaseFilesSection
{
    public async Task<CaseFilesSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken)
    {
        CaseSectionQueries.Validate(query);
        var body = await store.GetFilesSectionAsync(
            query.CaseId,
            query.Documents is null,
            query.Frame,
            cancellationToken);
        if (body is null)
        {
            return null;
        }

        return new(body.Frame, query.Documents ?? body.Documents, body.CustodyFolderRemoteId,
            body.CustodyState, body.CorrespondenceEmails,
            body.StandaloneAuditEvidenceId,
            body.AuditCustodyState, body.AuditCustodyFolderRemoteId);
    }
}

public sealed class ValidateCaseRenderLease(
    ICaseQueryStore store,
    TimeProvider timeProvider) : IValidateCaseRenderLease
{
    public async Task<bool> ExecuteAsync(ValidateCaseRenderLeaseQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.CaseId == Guid.Empty
            || string.IsNullOrWhiteSpace(query.Token)
            || query.Token.Length != CaseEditAuthority.LeaseTokenLength)
        {
            return false;
        }

        var validation = await store.GetRenderLeaseValidationAsync(
            query.CaseId, query.Token, cancellationToken);
        if (validation is null)
        {
            return false;
        }

        try
        {
            CaseEditAuthority.RequireLease(
                validation.CaseId,
                validation.CaseVersion,
                query.Actor,
                query.Token,
                validation.HolderKind,
                validation.Holder,
                validation.HasTokenHash,
                validation.ExpiresAtUtc,
                validation.TokenMatches,
                timeProvider.GetUtcNow());
            return true;
        }
        catch (CaseEditLeaseExpiredException)
        {
            return false;
        }
        catch (CaseEditLeaseConflictException)
        {
            return false;
        }
    }
}

/// <summary>
/// A Case's document rows alone, with their occurrences, versions and tags: what a
/// caller that needs only the files reads instead of the whole Case. An unknown
/// Case has no documents.
/// </summary>
public interface ICaseDocumentQueries
{
    Task<IReadOnlyList<CaseDocument>> ListAsync(Guid caseId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether a current, not removed document of the Case holds the Audit
    /// report role (<see cref="OriginalReportPolicy.IsMissing"/>), in one
    /// indexed query, for a caller that has not read the documents.
    /// </summary>
    Task<bool> HasCurrentAuditReportAsync(Guid caseId, CancellationToken cancellationToken);
}

/// <summary>
/// What holds a Not ready Case besides its instruction and image facts, so
/// the Not ready queue names it rather than leaving a row that lacks neither
/// unexplained.
/// </summary>
/// <param name="CustodyFailed">The Case's document storage failed, which holds it Not ready until a retry confirms it.</param>
/// <param name="VehicleGate">
/// Whether the Case's accepted data holds a registration and a mileage;
/// without either it stays Not ready.
/// </param>
/// <param name="OriginalReportMissing"><see cref="OriginalReportPolicy.IsMissing"/> for the Case.</param>
public sealed record NotReadyCaseBlockers(
    bool CustodyFailed,
    CaseVehicleGate VehicleGate,
    bool OriginalReportMissing)
{
    /// <summary>
    /// The configuration the Case is judged by when its Principal has
    /// requirements of its own; null when the office's standard applies.
    /// </summary>
    public Pegasus.Core.Workflow.CaseWorkflowConfiguration? Configuration { get; init; }

    /// <summary>The Case's current facts, which only a Principal's own requirements read.</summary>
    public Pegasus.Core.Workflow.CaseRequirementFacts? Current { get; init; }

    /// <summary>
    /// The configuration this Case is judged by: its Principal's own, else
    /// <paramref name="office"/>.
    /// </summary>
    public Pegasus.Core.Workflow.CaseWorkflowConfiguration ConfigurationOr(
        Pegasus.Core.Workflow.CaseWorkflowConfiguration office) => Configuration ?? office;
}

/// <summary>The Not ready queue's own read: every listed Case's <see cref="NotReadyCaseBlockers"/> in one query.</summary>
public interface INotReadyCaseQueries
{
    Task<IReadOnlyDictionary<Guid, NotReadyCaseBlockers>> GetBlockersAsync(
        IReadOnlyCollection<Guid> caseIds,
        CancellationToken cancellationToken);
}

/// <summary>The retained report-Sent evidence no Case has linked yet.</summary>
public interface IAvailableReportSentEvidenceQueries
{
    Task<IReadOnlyList<RetainedApprovedMailboxReportSentEvidence>> ListAsync(CancellationToken cancellationToken);
}

public sealed record ListCaseReferencesQuery(ActionActor Actor, IReadOnlyCollection<Guid> CaseIds);

public sealed class ListCaseReferences(ICaseQueryStore store)
{
    public Task<IReadOnlyDictionary<Guid, string>> ExecuteAsync(ListCaseReferencesQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.CaseIds);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        var caseIds = query.CaseIds.Distinct().ToArray();
        if (caseIds.Length > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "No more than 100 Case references can be read at once.");
        }
        if (caseIds.Any(id => id == Guid.Empty))
        {
            throw new ArgumentException("A Case identifier is required.", nameof(query));
        }
        return store.GetReferencesAsync(caseIds, cancellationToken);
    }
}

internal static class CaseSectionQueries
{
    public static void Validate(GetCaseSectionQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(query));
        }
        if (query.AssessmentWorkspace is { Header.CaseId: var workspaceCaseId }
            && workspaceCaseId != query.CaseId)
        {
            throw new ArgumentException("The Assessment workspace belongs to another Case.", nameof(query));
        }
        if (query.Data is { Identity.CaseId: var dataCaseId } && dataCaseId != query.CaseId)
        {
            throw new ArgumentException("The Case data belongs to another Case.", nameof(query));
        }
        if (query.Frame is { } frame
            && (frame.Summary.CaseId != query.CaseId || frame.Workflow.CaseId != query.CaseId))
        {
            throw new ArgumentException("The Case section frame belongs to another Case.", nameof(query));
        }
    }

    public static Task<AssessmentWorkspace?> WorkspaceAsync(
        GetCaseSectionQuery query,
        IGetAssessmentWorkspace workspaces,
        CancellationToken cancellationToken) =>
        query.HasAssessmentWorkspace
            ? Task.FromResult(query.AssessmentWorkspace)
            : workspaces.ExecuteAsync(new(query.CaseId, query.Actor, query.Work), cancellationToken);

    /// <summary>
    /// The section frame and the workspace, for a section that reads both. A
    /// frame the page supplied is used as it is; otherwise the two reads need
    /// only the Case id and work and each opens its own context, so they run
    /// together. A missing Case is a quiet null whatever the workspace read
    /// returned or faulted with; any other fault is the frame's, then the
    /// workspace's.
    /// </summary>
    public static async Task<(CaseSectionFrame? Frame, AssessmentWorkspace? Workspace)> FrameAndWorkspaceAsync(
        GetCaseSectionQuery query,
        ICaseQueryStore store,
        IGetAssessmentWorkspace workspaces,
        CancellationToken cancellationToken)
    {
        if (query.Frame is { } supplied)
        {
            return (supplied, await WorkspaceAsync(query, workspaces, cancellationToken));
        }

        var frameRead = store.GetSectionFrameAsync(query.CaseId, cancellationToken);
        var workspaceRead = WorkspaceAsync(query, workspaces, cancellationToken);
        try
        {
            // Both reads end before this method does, so neither outlives the
            // request or faults unobserved.
            await Task.WhenAll(frameRead, workspaceRead);
        }
        catch (Exception) when (frameRead.IsCompletedSuccessfully && frameRead.Result is null)
        {
            return (null, null);
        }

        return (frameRead.Result, workspaceRead.Result);
    }
}

/// <summary>
/// Requires <see cref="StaffAccessRight.PerformCasework"/> and a case
/// identifier, then delegates straight to the store's counted read.
/// </summary>
public sealed class GetCaseHeader(ICaseQueryStore store) : IGetCaseHeader
{
    private readonly ICaseQueryStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<CaseHeader?> ExecuteAsync(
        GetCaseHeaderQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(query));
        }
        return _store.GetHeaderAsync(query, cancellationToken);
    }
}

public static class CaseRegistration
{
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var compact = string.Concat(value.Trim().Where(char.IsLetterOrDigit)).ToUpperInvariant();
        return compact.Length == 0 ? null : compact;
    }
}

/// <summary>
/// The filter/order validation and normalization <see cref="SearchCases"/>
/// and <see cref="SearchCasesByCursor"/> share, so the two search
/// entry points can never drift into two rules for what a valid filter is.
/// </summary>
internal static class CaseSearchQueryValidation
{
    public static CaseSearchFilters ValidateAndNormalize(CaseSearchFilters filters, CaseSearchOrder order)
    {
        ArgumentNullException.ThrowIfNull(filters);
        if (filters.EngineerId == Guid.Empty)
        {
            throw new ArgumentException("The Engineer filter is invalid.", nameof(filters));
        }
        if (filters.States is { } states && states.Any(state => !Enum.IsDefined(state)))
        {
            throw new ArgumentException("The lifecycle-state filter is invalid.", nameof(filters));
        }
        if (!Enum.IsDefined(order))
        {
            throw new ArgumentException("The sort order is invalid.", nameof(order));
        }
        if (filters.FromDate is { } fromDate
            && filters.ToDate is { } toDate
            && fromDate > toDate)
        {
            throw new ArgumentException("The start date cannot be after the end date.", nameof(filters));
        }

        return filters with
        {
            CaseReference = Normalize(filters.CaseReference, 100, nameof(CaseSearchFilters.CaseReference)),
            Registration = NormalizeRegistration(filters.Registration),
            Claimant = Normalize(filters.Claimant, 300, nameof(CaseSearchFilters.Claimant)),
            ClaimNumber = Normalize(filters.ClaimNumber, 100, nameof(CaseSearchFilters.ClaimNumber)),
            Principal = Normalize(filters.Principal, 20, nameof(CaseSearchFilters.Principal))?.ToUpperInvariant(),
            States = filters.States is { Count: > 0 } requested ? requested.Distinct().Order().ToArray() : null,
            Origin = Normalize(filters.Origin, 100, nameof(CaseSearchFilters.Origin)),
            Query = Normalize(filters.Query, 300, nameof(CaseSearchFilters.Query))
        };
    }

    private static string? Normalize(string? value, int maximumLength, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        if (normalized.Length > maximumLength)
        {
            throw new ArgumentOutOfRangeException(parameterName, $"The filter cannot exceed {maximumLength} characters.");
        }

        return normalized;
    }

    private static string? NormalizeRegistration(string? value)
    {
        var normalized = Normalize(value, 20, nameof(CaseSearchFilters.Registration));
        if (normalized is null)
        {
            return null;
        }

        var compact = CaseRegistration.Normalize(normalized);
        if (compact is null)
        {
            throw new ArgumentException("The registration filter is invalid.", nameof(value));
        }

        return compact;
    }
}

public sealed class SearchCases(ICaseQueryStore store) : ISearchCases
{
    private readonly ICaseQueryStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<SearchCasesResult> ExecuteAsync(
        SearchCasesQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.Page is < 1 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "The requested page is outside the supported range.");
        }
        if (query.PageSize is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "The requested page size is outside the supported range.");
        }

        var normalized = query with
        {
            Filters = CaseSearchQueryValidation.ValidateAndNormalize(query.Filters, query.Order)
        };

        return _store.SearchAsync(normalized, cancellationToken);
    }
}

// --- Stable cursor continuations ----------------------------------------

// Cursor page, limit and rejection primitives are the shared Pegasus.Core
// CursorPage<T>, CursorPaging and CursorRejectedException (G9); this file adds the Case queries.


/// <summary>
/// The one page-assembly rule every Case cursor query shares: a store is
/// asked for one row more than the limit, and that extra row is what says
/// another page follows. It is dropped from the returned items, and the last
/// kept row mints the next cursor through the shared <see
/// cref="ICursorProtector"/> (G9); when it is absent the page is the last one
/// and carries no cursor.
/// </summary>
internal static class CursorPageBuilder
{
    public static CursorPage<T> Build<T>(
        IReadOnlyList<T> rows,
        int limit,
        ICursorProtector protector,
        string scope,
        Func<T, string> sortKeyOf,
        Func<T, Guid> idOf)
    {
        if (rows.Count <= limit)
        {
            return new(rows, null);
        }

        var items = rows.Take(limit).ToArray();
        var last = items[^1];
        return new(items, protector.Protect(scope, sortKeyOf(last), idOf(last)));
    }
}

/// <summary>
/// A stable-cursor sibling of <see cref="SearchCasesQuery"/> (requested
/// by the MCP adapters). <see cref="Cursor"/> null starts
/// from the first page; <see cref="Limit"/> null takes
/// <see cref="CursorPaging.DefaultLimit"/>.
/// </summary>
public sealed record SearchCasesCursorQuery(
    ActionActor Actor,
    CaseSearchFilters Filters,
    CaseSearchOrder Order = CaseSearchOrder.ReceivedDesc,
    string? Cursor = null,
    int? Limit = null);

/// <summary>
/// The keyset-paged sibling of <see cref="SearchCases"/>. Shares the same
/// authorization and filter/order validation
/// (<see cref="CaseSearchQueryValidation"/>) so the two search entry points
/// can never disagree about what a valid query is.
/// </summary>
public sealed class SearchCasesByCursor(ICaseQueryStore store, ICursorProtector protector)
{
    private readonly ICaseQueryStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ICursorProtector _protector = protector ?? throw new ArgumentNullException(nameof(protector));

    public async Task<CursorPage<CaseSearchItem>> ExecuteAsync(
        SearchCasesCursorQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        var limit = CursorPaging.NormalizeLimit(query.Limit);
        var filters = CaseSearchQueryValidation.ValidateAndNormalize(query.Filters, query.Order);
        // A cursor holds one received instant or one text value, so only those orders continue.
        if (query.Order > CaseSearchOrder.PrincipalDesc)
        {
            throw new ArgumentException("The sort order is invalid.", nameof(query));
        }

        var scope = CursorPaging.CreateScope(
            "SearchCases",
            query.Actor,
            filters.CaseReference,
            filters.Registration,
            filters.Claimant,
            filters.ClaimNumber,
            filters.Principal,
            filters.States is { } states ? string.Join(",", states) : null,
            filters.EngineerId?.ToString(),
            InvariantDate(filters.ReceivedDate),
            InvariantDate(filters.FromDate),
            InvariantDate(filters.ToDate),
            filters.Origin,
            filters.Query,
            query.Order.ToString());

        DateTimeOffset? afterReceivedAtUtc = null;
        string? afterSortText = null;
        Guid? afterId = null;
        if (query.Cursor is { Length: > 0 } cursor)
        {
            var position = _protector.Unprotect(cursor, scope);
            if (IsReceivedDateOrder(query.Order))
            {
                afterReceivedAtUtc = CursorPaging.DecodeUtcTimestamp(position.SortKey);
            }
            else
            {
                afterSortText = position.SortKey;
            }
            afterId = position.Id;
        }

        var rows = await _store.SearchByCursorAsync(
            filters, query.Order, afterReceivedAtUtc, afterSortText, afterId, limit + 1, cancellationToken);

        return CursorPageBuilder.Build(
            rows,
            limit,
            _protector,
            scope,
            item => IsReceivedDateOrder(query.Order)
                ? CursorPaging.EncodeUtcTimestamp(item.ReceivedAtUtc)
                : SortTextOf(item, query.Order),
            item => item.CaseId);
    }

    private static bool IsReceivedDateOrder(CaseSearchOrder order) =>
        order is CaseSearchOrder.ReceivedAsc or CaseSearchOrder.ReceivedDesc;

    private static string SortTextOf(CaseSearchItem item, CaseSearchOrder order) => order switch
    {
        CaseSearchOrder.ReferenceAsc or CaseSearchOrder.ReferenceDesc => item.Reference,
        CaseSearchOrder.RegistrationAsc or CaseSearchOrder.RegistrationDesc => item.Registration ?? string.Empty,
        CaseSearchOrder.ClaimantAsc or CaseSearchOrder.ClaimantDesc => item.Claimant ?? string.Empty,
        CaseSearchOrder.PrincipalAsc or CaseSearchOrder.PrincipalDesc => item.Principal,
        _ => throw new ArgumentOutOfRangeException(nameof(order), order, "Unsupported cursor sort order.")
    };

    private static string? InvariantDate(DateOnly? value) =>
        value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>
/// One case's cursor-paged sub-list request: documents, history,
/// and (Estimates.cs) estimates all share this shape, so a caller only
/// learns one query record for every per-case list.
/// </summary>
public sealed record CaseListCursorQuery(ActionActor Actor, Guid CaseId, string? Cursor = null, int? Limit = null);

/// <summary>
/// One row of the cursor-paged case document list: a single occurrence paired with exactly the version it names.
/// A host that flattens a page item-for-item can never lose occurrences the
/// way a document-unit page does when one document carries more occurrences
/// than the limit — the occurrence is the page unit, so the version a host
/// shows beside it is the one that occurrence itself names, never "the
/// current one of the document".
/// </summary>
public sealed record CaseDocumentPageItem(
    DocumentOccurrence Occurrence,
    DocumentVersion Version);

public interface IListCaseDocumentsByCursor
{
    Task<CursorPage<CaseDocumentPageItem>> ExecuteAsync(
        CaseListCursorQuery query,
        CancellationToken cancellationToken);
}

public interface IListCaseHistoryByCursor
{
    Task<CursorPage<CaseHistoryEntry>> ExecuteAsync(
        CaseListCursorQuery query,
        CancellationToken cancellationToken);
}

/// <summary>
/// Applies the Case actor boundary
/// (<see cref="StaffAccessRight.PerformCasework"/>) before reading a case's
/// documents, newest occurrence first then occurrence id.
/// </summary>
public sealed class ListCaseDocumentsByCursor(ICaseQueryStore store, ICursorProtector protector)
    : IListCaseDocumentsByCursor
{
    private readonly ICaseQueryStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ICursorProtector _protector = protector ?? throw new ArgumentNullException(nameof(protector));

    public async Task<CursorPage<CaseDocumentPageItem>> ExecuteAsync(
        CaseListCursorQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(query));
        }
        var limit = CursorPaging.NormalizeLimit(query.Limit);
        var scope = CaseListCursorScope.For("ListCaseDocuments", query.Actor, query.CaseId);

        DateTimeOffset? afterRecordedAtUtc = null;
        Guid? afterId = null;
        if (query.Cursor is { Length: > 0 } cursor)
        {
            var position = _protector.Unprotect(cursor, scope);
            afterRecordedAtUtc = CursorPaging.DecodeUtcTimestamp(position.SortKey);
            afterId = position.Id;
        }

        var rows = await _store.ListDocumentsByCursorAsync(
            query.CaseId, afterRecordedAtUtc, afterId, limit + 1, cancellationToken);

        return CursorPageBuilder.Build(
            rows,
            limit,
            _protector,
            scope,
            item => CursorPaging.EncodeUtcTimestamp(item.Occurrence.RecordedAtUtc),
            item => item.Occurrence.Id);
    }
}

/// <summary>
/// Applies the Case actor boundary
/// (<see cref="StaffAccessRight.PerformCasework"/>) before reading a
/// case's history, newest event first then entry id.
/// </summary>
public sealed class ListCaseHistoryByCursor(ICaseQueryStore store, ICursorProtector protector)
    : IListCaseHistoryByCursor
{
    private readonly ICaseQueryStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ICursorProtector _protector = protector ?? throw new ArgumentNullException(nameof(protector));

    public async Task<CursorPage<CaseHistoryEntry>> ExecuteAsync(
        CaseListCursorQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(query));
        }
        var limit = CursorPaging.NormalizeLimit(query.Limit);
        var scope = CaseListCursorScope.For("ListCaseHistory", query.Actor, query.CaseId);

        DateTimeOffset? afterOccurredAtUtc = null;
        Guid? afterId = null;
        if (query.Cursor is { Length: > 0 } cursor)
        {
            var position = _protector.Unprotect(cursor, scope);
            afterOccurredAtUtc = CursorPaging.DecodeUtcTimestamp(position.SortKey);
            afterId = position.Id;
        }

        var rows = await _store.ListHistoryByCursorAsync(
            query.CaseId, afterOccurredAtUtc, afterId, limit + 1, cancellationToken);

        return CursorPageBuilder.Build(
            rows,
            limit,
            _protector,
            scope,
            entry => CursorPaging.EncodeUtcTimestamp(entry.OccurredAtUtc),
            entry => entry.EntryId);
    }
}

/// <summary>
/// The one scope rule every <see cref="CaseListCursorQuery"/>-shaped cursor
/// (documents, history, and Estimates.cs' estimates) shares: the query name
/// plus an actor and the case identifier, since these lists carry no
/// separate filter or order for a cursor to be minted against. Binding the
/// query name into the scope (<see cref="CursorPaging.CreateScope"/>) also
/// keeps a documents cursor from being replayed against the history or
/// estimates list for the same case.
/// </summary>
internal static class CaseListCursorScope
{
    public static string For(string query, ActionActor actor, Guid caseId) =>
        CursorPaging.CreateScope(query, actor, caseId.ToString());
}
