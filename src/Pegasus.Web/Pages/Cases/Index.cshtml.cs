using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Pegasus.Core.Actors;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;
using SearchIndexModel = Pegasus.Web.Pages.Search.IndexModel;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// Cases (v59): the rail of queues with queried counts and the open scope as a
/// full-width table, a chosen row's quick detail opening beneath it. Case
/// queues sort from their headings and filter by Find, Principal and, in With
/// Engineer, Engineer.
/// </summary>
/// <remarks>
/// The rail is one continuous list with no groups (issue 1046): Not ready,
/// Unassigned Images, Review, With Engineer, Queries, Triage and Held
/// (operator, 13 October 2026). Report sent Cases have no queue; Search's
/// State filter finds them. Queries lists every open Case with an open query
/// (operator, 11 October 2026). Unassigned Images shows the image records
/// awaiting an instruction (Identified) or, behind its Show filter, the open
/// Unidentified items, or the closed ones (received file D5); nothing here
/// lists a Blocked receipt or links to a received item (received file D1, D2).
///
/// The queue is <c>?tab=</c>; the earlier <c>?queue=</c> is accepted as
/// an alias and hyphenated spellings normalise to the same keys.
/// </remarks>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
public sealed class IndexModel(
    IListTriage listTriage,
    ISearchCases searchCases,
    IGetCaseSectionFrame getCaseSectionFrame,
    ICaseDocumentQueries caseDocuments,
    INotReadyCaseQueries notReadyCases,
    ICaseReportSnapshotSource reportSnapshotSource,
    ICaseReportGenerationStore reportGenerations,
    ICaseReportSendHistoryQueries reportSendHistory,
    IDashboardQueries dashboardQueries,
    IUnidentifiedStore unidentifiedStore,
    IImageIntakeQueries imageIntakeQueries,
    IUploadCaseDecision caseDecision,
    IGetIntake getIntake,
    IStaffAccountQueries staffAccounts,
    ICaseWorkflowConfiguration workflowConfiguration,
    ICaseEngineerChoices engineerChoices,
    Pegasus.Core.Tasks.ICaseTaskQueries caseTasks,
    TimeProvider timeProvider) : UploadConfirmationPageModel(caseDecision)
{
    private const int PageSize = 25;

    /// <summary>
    /// Not ready and Closed items are one read of the newest 100 — the bounded
    /// exception-queue trade-off, not a second convention. The Identified and
    /// Unidentified lists are paged at <see cref="PageSize"/>.
    /// </summary>
    private const int MergedPageSize = 100;

    /// <summary>The Engineer filter's value for the Cases with no assigned Engineer.</summary>
    public const string UnassignedEngineer = "unassigned";

    private const string ReferenceSort = "reference";
    private const string RegistrationSort = "registration";
    private const string ClaimantSort = "claimant";
    private const string PrincipalSort = "principal";
    private const string ReceivedSort = "received";
    private const string DueSort = "due";
    private const string MissingSort = "missing";
    private const string EngineerSort = "engineer";
    private const string StateSort = "state";
    private const string Ascending = "asc";
    private const string Descending = "desc";

    /// <summary>Every <c>sort</c> value some Case queue has a column for.</summary>
    private static readonly string[] SortKeys =
    [
        ReferenceSort, RegistrationSort, ClaimantSort, PrincipalSort, ReceivedSort, DueSort,
        MissingSort, EngineerSort, StateSort
    ];

    private readonly ICaseEngineerChoices _engineerChoices =
        engineerChoices ?? throw new ArgumentNullException(nameof(engineerChoices));

    private readonly IListTriage _listTriage =
        listTriage ?? throw new ArgumentNullException(nameof(listTriage));
    private readonly ISearchCases _searchCases =
        searchCases ?? throw new ArgumentNullException(nameof(searchCases));
    private readonly IGetCaseSectionFrame _getCaseSectionFrame =
        getCaseSectionFrame ?? throw new ArgumentNullException(nameof(getCaseSectionFrame));
    private readonly ICaseDocumentQueries _caseDocuments =
        caseDocuments ?? throw new ArgumentNullException(nameof(caseDocuments));
    private readonly INotReadyCaseQueries _notReadyCases =
        notReadyCases ?? throw new ArgumentNullException(nameof(notReadyCases));
    private readonly ICaseReportSnapshotSource _reportSnapshotSource =
        reportSnapshotSource ?? throw new ArgumentNullException(nameof(reportSnapshotSource));
    private readonly ICaseReportGenerationStore _reportGenerations =
        reportGenerations ?? throw new ArgumentNullException(nameof(reportGenerations));
    private readonly ICaseReportSendHistoryQueries _reportSendHistory =
        reportSendHistory ?? throw new ArgumentNullException(nameof(reportSendHistory));
    private readonly IDashboardQueries _dashboardQueries =
        dashboardQueries ?? throw new ArgumentNullException(nameof(dashboardQueries));
    private readonly IUnidentifiedStore _unidentifiedStore =
        unidentifiedStore ?? throw new ArgumentNullException(nameof(unidentifiedStore));
    private readonly IImageIntakeQueries _imageIntakeQueries =
        imageIntakeQueries ?? throw new ArgumentNullException(nameof(imageIntakeQueries));
    private readonly IStaffAccountQueries _staffAccounts =
        staffAccounts ?? throw new ArgumentNullException(nameof(staffAccounts));
    private readonly ICaseWorkflowConfiguration _workflowConfiguration =
        workflowConfiguration ?? throw new ArgumentNullException(nameof(workflowConfiguration));
    private readonly ICaseTaskQueries _caseTasks =
        caseTasks ?? throw new ArgumentNullException(nameof(caseTasks));
    private readonly TimeProvider _timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    /// <summary>
    /// The staff names the queue rows resolved, kept so the selected row's
    /// detail does not read the same Engineer again.
    /// </summary>
    private IReadOnlyDictionary<Guid, string> _engineerNames = new Dictionary<Guid, string>();

    /// <summary>
    /// What holds each listed Not ready Case besides its instruction and
    /// images, and the configuration its requirements are read against; read
    /// once for the queue and kept for the selected row's detail.
    /// </summary>
    private IReadOnlyDictionary<Guid, NotReadyCaseBlockers> _notReadyBlockers =
        new Dictionary<Guid, NotReadyCaseBlockers>();
    private CaseWorkflowConfiguration? _notReadyConfiguration;

    /// <summary>One rail entry: its key, label and icon.</summary>
    public sealed record Tab(string Key, string Label, string Icon);

    /// <summary>
    /// The rail, in rail order. Every label comes from
    /// <see cref="OperatorLabels.CaseStage"/> (D3) or is the operator's own
    /// name for the queue.
    /// </summary>
    public static readonly IReadOnlyList<Tab> Tabs =
    [
        new("not_ready", OperatorLabels.CaseStage(CaseLifecycleState.NotReady), "icon-clock"),
        new("unassigned", "Unassigned Images", "icon-image"),
        new("review", OperatorLabels.CaseStage(CaseLifecycleState.Review), "icon-check-circle"),
        new("with_engineer", OperatorLabels.CaseStage(CaseLifecycleState.ReportPreparation), "icon-user"),
        new("query", "Queries", "icon-reply"),
        new("triage", "Triage", "icon-file-text"),
        new("held", OperatorLabels.CaseStage(CaseLifecycleState.Held), "icon-pause")
    ];

    /// <summary>
    /// When these counts and rows were last read. Set only after the queries
    /// return, so a failed load never claims to be fresh.
    /// </summary>
    public DateTimeOffset? LoadedAtUtc { get; private set; }

    /// <summary>True when the live queues could not be read: the page says so rather than rendering zeros.</summary>
    public bool IsUnavailable { get; private set; }

    [BindProperty(SupportsGet = true, Name = "tab")]
    public string? TabFilter { get; set; }

    /// <summary>The earlier name of <see cref="TabFilter"/>, accepted as an alias.</summary>
    [BindProperty(SupportsGet = true, Name = "queue")]
    public string? QueueFilter { get; set; }

    /// <summary>The open rail scope; hyphenated spellings normalise to it.</summary>
    public string Queue => (string.IsNullOrWhiteSpace(TabFilter)
            ? string.IsNullOrWhiteSpace(QueueFilter) ? "not_ready" : QueueFilter
            : TabFilter)
        .Trim().ToLowerInvariant().Replace('-', '_');

    public Tab CurrentTab => Tabs.First(tab => tab.Key == Queue);

    /// <summary>The Principal filter; it only filters Case rows, so only Case queues offer it.</summary>
    [BindProperty(SupportsGet = true, Name = "principal")]
    public string? PrincipalFilter { get; set; }

    /// <summary>Find: the shared free-text Case search, held to the open Case queue.</summary>
    [BindProperty(SupportsGet = true, Name = "find")]
    public string? FindFilter { get; set; }

    /// <summary>With Engineer's filter: a member of staff's id, or <see cref="UnassignedEngineer"/>.</summary>
    [BindProperty(SupportsGet = true, Name = "engineer")]
    public string? EngineerFilter { get; set; }

    /// <summary>The sorted column of a Case queue; unset is newest received first.</summary>
    [BindProperty(SupportsGet = true, Name = "sort")]
    public string? SortColumn { get; set; }

    [BindProperty(SupportsGet = true, Name = "dir")]
    public string? SortDirection { get; set; }

    /// <summary>
    /// The Unassigned Images Show filter: the identified image records (default),
    /// <c>unidentified</c> for the open Unidentified items or <c>closed</c> for the closed ones.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "show")]
    public string? ShowFilter { get; set; }

    // "page" is also the Razor Pages route value naming this page, which
    // outranks the query string; bind the list's page from the query.
    [FromQuery(Name = "page")]
    [BindProperty(SupportsGet = true)]
    public int CurrentPage { get; set; } = 1;

    /// <summary>The row whose quick detail is open beneath it; none when unset.</summary>
    [BindProperty(SupportsGet = true, Name = "selected")]
    public Guid? SelectedId { get; set; }

    /// <summary>Whether Unassigned Images is showing Unidentified items, open or closed.</summary>
    public bool ShowingUnidentified => Queue == "unassigned" && ShowFilter is "unidentified" or "closed";

    public bool ShowingClosed => Queue == "unassigned" && ShowFilter == "closed";

    /// <summary>Whether the scope lists Case rows, so the Principal filter applies.</summary>
    public static bool ListsCases(string queue) =>
        queue is "not_ready" or "review" or "with_engineer" or "query" or "held";

    public CaseStageCounts StageCounts { get; private set; } = new(0, 0, 0, 0);

    public int TriageCount { get; private set; }

    public int AwaitingInstructionCount { get; private set; }

    /// <summary>Open Unidentified items only; a closed item is never counted.</summary>
    public int UnidentifiedCount { get; private set; }

    public int Count(Tab tab) => tab.Key switch
    {
        "not_ready" => StageCounts.NotReady,
        "review" => StageCounts.Review,
        "with_engineer" => StageCounts.WithEngineer,
        "query" => StageCounts.Query,
        "triage" => TriageCount,
        "unassigned" => AwaitingInstructionCount + UnidentifiedCount,
        "held" => StageCounts.Held,
        _ => 0
    };

    public enum RowKind
    {
        Case,
        Image,
        Triage,
        Unidentified
    }

    public enum CellKind
    {
        Text,
        Mono,
        Link,
        Chip,
        Late,
        Date,
        Received,
        Lack,
        Quiet
    }

    /// <summary>
    /// One table cell: its text, how it renders, for a chip or a Missing dot its
    /// tone, and a line beneath the reference naming who is editing.
    /// </summary>
    public sealed record Cell(string Text, CellKind Kind = CellKind.Text, string? Tone = null, string? Note = null)
    {
        public static Cell Empty => new("—");

        public static Cell Of(string? text) => string.IsNullOrWhiteSpace(text) ? Empty : new(text);
    }

    /// <summary>
    /// One row of the scope table: its cells (in <see cref="Columns"/> order,
    /// the first opening the record), the quick-detail heading and facts, when
    /// it was received and the record's address.
    /// </summary>
    public sealed record QueueRow(
        RowKind Kind,
        Guid Id,
        string Title,
        IReadOnlyList<Cell> Cells,
        DateTimeOffset ReceivedAtUtc,
        string DetailHref,
        IReadOnlyList<(string Label, string Value)> Facts,
        Guid? OriginReceiptId = null,
        string? Chip = null,
        string? ChipTone = null,
        string? Notice = null,
        string? NoticeTone = null);

    public IReadOnlyList<QueueRow> Rows { get; private set; } = [];

    /// <summary>One column: its heading, its width class and, where it sorts, its <c>sort</c> value.</summary>
    public sealed record Column(string Label, string? Width = null, string? Sort = null);

    private static readonly Column[] CaseColumns =
    [
        new("Case/PO", "c-ref", ReferenceSort),
        new("Registration", "c-reg", RegistrationSort),
        new("Claimant", "c-cl", ClaimantSort),
        new("Principal", "c-prin", PrincipalSort),
        new("Received", "c-date", ReceivedSort),
        new("Due", "c-date", DueSort)
    ];

    /// <summary>The open scope's columns. Review has no State column: every row there is in Review.</summary>
    public IReadOnlyList<Column> Columns => Queue switch
    {
        "triage" => [new("Reference", "c-tref"), new("Registration", "c-reg"), new("Principal", "c-prin"), new("Received", "c-date"), new("Assignee"), new("State", "c-tri")],
        "unassigned" when ShowingClosed => [new("Reference"), new("Received"), new("Material"), new("Outcome"), new("Source")],
        "unassigned" when ShowingUnidentified => [new("Reference"), new("Received"), new("Material"), new("Reason"), new("Source")],
        "unassigned" => [new("Image reference"), new("Registration"), new("Received"), new("Images"), new("Source")],
        "not_ready" => [.. CaseColumns, new("Missing", "c-last", MissingSort)],
        "with_engineer" => [.. CaseColumns, new("Engineer", "c-last", EngineerSort)],
        "review" => CaseColumns,
        "held" => [.. CaseColumns, new("State", "c-last-held", StateSort)],
        _ => [.. CaseColumns, new("State", "c-last", StateSort)]
    };

    /// <summary>The column the open queue is sorted by; null where the list has a fixed order.</summary>
    public string? ActiveSort => ListsCases(Queue) ? SortColumn ?? ReceivedSort : null;

    /// <summary>Newest received first is the default, so Received alone starts descending.</summary>
    public bool SortsDescending => SortDirection is null ? ActiveSort == ReceivedSort : SortDirection == Descending;

    /// <summary><c>aria-sort</c> of a heading: only the sorted column states it.</summary>
    public string? AriaSort(Column column) =>
        column.Sort is null || column.Sort != ActiveSort ? null : SortsDescending ? "descending" : "ascending";

    /// <summary>
    /// A heading's address: the sorted column turns round; another column takes
    /// its first press, Received newest first and the rest ascending. The
    /// fragment names the heading, so the keyboard returns to it.
    /// </summary>
    public string SortHref(Column column)
    {
        var descending = column.Sort == ActiveSort ? !SortsDescending : column.Sort == ReceivedSort;
        var isDefault = column.Sort == ReceivedSort && descending;
        return Address(
            Queue,
            selected: null,
            page: 1,
            keepFilters: true,
            sort: isDefault ? null : column.Sort,
            direction: isDefault ? null : descending ? Descending : Ascending) + $"#cases-sort-{column.Sort}";
    }

    /// <summary>
    /// A row's own address: the open row's closes it, another row's opens it.
    /// The fragment names the row's button, so the keyboard returns to it.
    /// </summary>
    public string RowHref(QueueRow row) =>
        Href(selected: SelectedId == row.Id ? null : row.Id) + $"#{RowButtonId(row)}";

    public static string RowButtonId(QueueRow row) => $"cases-row-{row.Id:N}";

    public static string RowDetailId(QueueRow row) => $"cases-detail-{row.Id:N}";

    public bool HasPreviousPage { get; private set; }

    public bool HasNextPage { get; private set; }

    /// <summary>The Principal select's options, on the Case queues.</summary>
    public IReadOnlyList<string> Principals { get; private set; } = [];

    /// <summary>The Engineer select's choices, as Search offers them; With Engineer only.</summary>
    public IReadOnlyList<CaseEngineerChoice> EngineerOptions { get; private set; } = [];

    /// <summary>Whether a filter is narrowing the open Case queue.</summary>
    public bool HasFilters =>
        ListsCases(Queue) && (PrincipalFilter is not null || FindFilter is not null || EngineerFilter is not null);

    /// <summary>
    /// The open row's quick detail. A Case carries its outstanding requirements;
    /// every kind carries its facts, an optional notice and the link to its
    /// full record.
    /// </summary>
    public sealed record QuickDetail(
        RowKind Kind,
        string Eyebrow,
        string Heading,
        string DetailHref,
        string OpenLabel,
        IReadOnlyList<(string Label, string Value)> Facts,
        IReadOnlyList<OperatorLabels.CaseRequirement>? Outstanding = null,
        Guid? OriginReceiptId = null,
        IReadOnlyList<(string Label, string Value)>? Work = null,
        string? StateChip = null,
        string? StateTone = null,
        string? Notice = null,
        string? NoticeTone = null);

    public QuickDetail? Selected { get; private set; }

    /// <summary>The receipt version the Attach form reviews.</summary>
    public long? SelectedImageReceiptVersion { get; private set; }

    /// <summary>The existing submission workflow owns a manual multi-image decision.</summary>
    public Guid? SelectedImageSubmissionGroupId { get; private set; }

    /// <summary>
    /// This page's address with the given overrides. Filters ride along per
    /// the target scope — Principal on Case queues, Show on Unassigned Images,
    /// Find, Engineer and the sort on the open queue — so a link never carries
    /// a filter its destination cannot use.
    /// </summary>
    public string Href(string? tab = null, Guid? selected = null, int? page = null, bool keepFilters = true)
    {
        var target = tab ?? Queue;
        return Address(
            target,
            selected,
            page,
            keepFilters,
            sort: target == Queue ? SortColumn : null,
            direction: target == Queue ? SortDirection : null);
    }

    private string Address(string target, Guid? selected, int? page, bool keepFilters, string? sort, string? direction)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["tab"] = target,
            ["sort"] = sort,
            ["dir"] = direction
        };
        if (keepFilters)
        {
            if (ListsCases(target))
            {
                values["principal"] = PrincipalFilter;
                if (target == Queue)
                {
                    values["find"] = FindFilter;
                    values["engineer"] = EngineerFilter;
                }
            }
            if (target == "unassigned")
            {
                values["show"] = ShowFilter;
            }
        }
        var pageNumber = page ?? CurrentPage;
        values["page"] = pageNumber > 1
            ? pageNumber.ToString(CultureInfo.InvariantCulture)
            : null;
        values["selected"] = selected?.ToString("D");
        return QueryHelpers.AddQueryString(
            "/Cases",
            values.Where(item => !string.IsNullOrWhiteSpace(item.Value)));
    }

    // The Cases page has no review dialog: one press resolves the typed
    // reference and adds the image to that Case.
    protected override bool AttachInOnePress => true;

    protected override IActionResult RedirectToSurface(Guid id) =>
        RedirectToPage(new { tab = "unassigned", selected = id });

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        SortColumn = EmptyToNull(SortColumn);
        SortDirection = EmptyToNull(SortDirection);
        FindFilter = EmptyToNull(FindFilter);
        EngineerFilter = EmptyToNull(EngineerFilter);
        if (Tabs.All(tab => tab.Key != Queue)
            || CurrentPage > 10_000
            || ShowFilter is not (null or "" or "identified" or "unidentified" or "closed")
            || (SortColumn is not null && !SortKeys.Contains(SortColumn, StringComparer.Ordinal))
            || SortDirection is not (null or Ascending or Descending)
            || FindFilter is { Length: > 300 }
            || (EngineerFilter is not (null or UnassignedEngineer) && !Guid.TryParse(EngineerFilter, out _)))
        {
            return NotFound();
        }

        CurrentPage = Math.Max(1, CurrentPage);
        PrincipalFilter = EmptyToNull(PrincipalFilter);
        ShowFilter = Queue == "unassigned" && ShowFilter is "unidentified" or "closed" ? ShowFilter : null;
        // The rail carries the sort to the next queue; one without that column
        // reads its own order. Find and Engineer belong to the queue they filter.
        if (SortColumn is not null && Columns.All(column => column.Sort != SortColumn))
        {
            SortColumn = null;
            SortDirection = null;
        }
        if (!ListsCases(Queue))
        {
            SortDirection = null;
            FindFilter = null;
        }
        if (Queue != "with_engineer")
        {
            EngineerFilter = null;
        }

        try
        {
            return await LoadAsync(actor, cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A failed live read is not an empty queue.
            IsUnavailable = true;
            Rows = [];
            Selected = null;
            return Page();
        }
    }

    private async Task<IActionResult> LoadAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        // Every group carries its count whichever one is open. The three
        // count queries use their own DbContext each, so they run together.
        // A Case queue's Principal select lists the Principals on every Case
        // queue (v41 U3), which the stage counts' statement reads with them.
        var queuesTask = ListsCases(Queue)
            ? _dashboardQueries.GetCaseQueuesAsync(cancellationToken)
            : CountsAloneAsync(_dashboardQueries.GetCaseStageCountsAsync(cancellationToken));
        var awaitingTask = _dashboardQueries.GetAwaitingInstructionCountAsync(cancellationToken);
        var triageTask = _listTriage.CountAsync(
            actor,
            TriageLifecycleRules.ActiveStates,
            cancellationToken);
        var openUnidentifiedCountTask = _unidentifiedStore.CountOpenAsync(cancellationToken);
        await Task.WhenAll(queuesTask, awaitingTask, triageTask, openUnidentifiedCountTask);
        StageCounts = queuesTask.Result.Counts;
        AwaitingInstructionCount = awaitingTask.Result;
        TriageCount = triageTask.Result;
        UnidentifiedCount = openUnidentifiedCountTask.Result;
        if (ListsCases(Queue))
        {
            Principals = PrincipalOptions(queuesTask.Result.Principals);
        }
        if (Queue == "with_engineer")
        {
            EngineerOptions = await LoadEngineerOptionsAsync(actor, cancellationToken);
        }

        var rows = Queue switch
        {
            "triage" => await LoadTriageAsync(actor, cancellationToken),
            "unassigned" when ShowingClosed => await LoadClosedUnidentifiedAsync(cancellationToken),
            "unassigned" when ShowingUnidentified => await LoadOpenUnidentifiedAsync(cancellationToken),
            "unassigned" => await LoadAwaitingAsync(cancellationToken),
            "not_ready" => await LoadNotReadyAsync(actor, cancellationToken),
            _ => await LoadCasesAsync(actor, cancellationToken)
        };
        // A Case queue shows its query's order. The other lists keep newest
        // received first, which Closed items' newest-closed read does not give.
        Rows = ListsCases(Queue)
            ? rows
            : rows
                .OrderByDescending(row => row.ReceivedAtUtc)
                .ThenBy(row => row.Title, StringComparer.Ordinal)
                .ToArray();

        var selectedRow = SelectedId is { } selectedId
            ? Rows.FirstOrDefault(row => row.Id == selectedId)
            : null;
        if (SelectedId is not null && selectedRow is null)
        {
            var isPostAttachRedirect = Queue == "unassigned" && !ShowingUnidentified
                && (TempData.ContainsKey("Confirmation")
                    || TempData.ContainsKey("UploadConfirmationError"));
            if (!isPostAttachRedirect)
            {
                return NotFound();
            }

            // A row just attached to a case leaves Unassigned Images
            // (LoadAwaitingAsync excludes it), so its post-attach redirect no longer
            // resolves. Preserve the TempData notice and drop only that stale selection.
            SelectedId = null;
        }

        if (selectedRow is not null)
        {
            SelectedId = selectedRow.Id;
            Selected = await LoadDetailAsync(actor, selectedRow, cancellationToken);
            if (Selected is { Kind: RowKind.Image, OriginReceiptId: { } receiptId })
            {
                SelectedImageReceiptVersion = (await getIntake.ExecuteAsync(
                    new(receiptId, actor), cancellationToken))?.Version;
                var image = await _imageIntakeQueries.GetAsync(SelectedId.Value, cancellationToken);
                if (RequiresGroupConfirmation(image) && image!.Record.SubmissionGroupId is { } groupId)
                {
                    SelectedImageSubmissionGroupId = groupId;
                }
            }
        }

        LoadedAtUtc = _timeProvider.GetUtcNow();
        return Page();
    }

    protected override async Task<bool> SurfaceContainsReceiptAsync(
        Guid surfaceId,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        var image = await _imageIntakeQueries.GetByOriginReceiptAsync(receiptId, cancellationToken);
        return image is not null
            && image.Record.Id == surfaceId
            && image.Record.Origin.ReceiptId == receiptId
            && !RequiresGroupConfirmation(image);
    }

    // The Cases page types the exact reference; Find within the upload's
    // viable Cases belongs to the Upload surfaces.
    protected override IReadOnlyList<Guid> SearchReceiptIds => [];

    protected override async Task<IActionResult> RenderSurfaceAsync(
        Guid surfaceId,
        CancellationToken cancellationToken)
    {
        TabFilter = "unassigned";
        ShowFilter = null;
        SelectedId = surfaceId;
        return await OnGetAsync(cancellationToken);
    }

    private static bool RequiresGroupConfirmation(ImageIntakeDetail? image) =>
        image is not null
        && image.Record.Origin.SourceIdentity.Channel == IntakeSourceChannel.ManualUpload
        && image.Record.SubmissionGroupId is not null
        && image.GroupExpectedMemberCount > 1;

    private async Task<IReadOnlyList<QueueRow>> LoadCasesAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        // Each queue is one stage option: Queries is every open Case with an
        // open query, whatever its state (operator, 11 October 2026).
        var stage = OperatorLabels.FindCaseStageOption(Queue switch
        {
            "review" => nameof(CaseLifecycleState.Review),
            "with_engineer" => nameof(CaseLifecycleState.ReportPreparation),
            "query" => OperatorLabels.QueryStage,
            _ => nameof(CaseLifecycleState.Held)
        })!;
        var result = await _searchCases.ExecuteAsync(
            new(
                actor,
                Filters(stage.States, stage.HasOpenQuery),
                CurrentPage,
                PageSize,
                Order),
            cancellationToken);
        HasPreviousPage = CurrentPage > 1;
        HasNextPage = result.HasNextPage;
        var items = result.Items.ToArray();
        _engineerNames = await EngineerNamesAsync(items, cancellationToken);
        return items.Select(item => CaseRow(item, _engineerNames)).ToArray();
    }

    /// <summary>
    /// Formal Not ready Cases.
    /// </summary>
    private async Task<IReadOnlyList<QueueRow>> LoadNotReadyAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        var result = await _searchCases.ExecuteAsync(
            new(
                actor,
                Filters([CaseLifecycleState.NotReady], hasOpenQuery: null),
                Page: 1,
                PageSize: MergedPageSize,
                Order),
            cancellationToken);

        var items = result.Items.ToArray();
        _engineerNames = await EngineerNamesAsync(items, cancellationToken);
        _notReadyConfiguration = await _workflowConfiguration.GetCurrentAsync(cancellationToken);
        _notReadyBlockers = await _notReadyCases.GetBlockersAsync(
            items.Select(item => item.CaseId).ToArray(),
            cancellationToken);
        var rows = items.Select(item => CaseRow(item, _engineerNames)).ToArray();
        if (ActiveSort != MissingSort)
        {
            return rows;
        }

        // Missing is worked out after the read, so it orders the Cases that read
        // returned: the newest 100.
        var missing = items.ToDictionary(item => item.CaseId, item => NotReadyCell(item).Text);
        var ordered = SortsDescending
            ? rows.OrderByDescending(row => missing[row.Id], StringComparer.Ordinal)
            : rows.OrderBy(row => missing[row.Id], StringComparer.Ordinal);
        return ordered.ThenBy(row => row.Title, StringComparer.Ordinal).ToArray();
    }

    private CaseSearchFilters Filters(IReadOnlyList<CaseLifecycleState> states, bool? hasOpenQuery) =>
        new(
            States: states,
            Principal: PrincipalFilter,
            HasOpenQuery: hasOpenQuery,
            Query: FindFilter,
            EngineerId: Guid.TryParse(EngineerFilter, out var engineerId) ? engineerId : null,
            Unassigned: EngineerFilter == UnassignedEngineer);

    /// <summary>The query order of the open queue's sort.</summary>
    private CaseSearchOrder Order => (ActiveSort, SortsDescending) switch
    {
        (ReferenceSort, false) => CaseSearchOrder.ReferenceAsc,
        (ReferenceSort, true) => CaseSearchOrder.ReferenceDesc,
        (RegistrationSort, false) => CaseSearchOrder.RegistrationAsc,
        (RegistrationSort, true) => CaseSearchOrder.RegistrationDesc,
        (ClaimantSort, false) => CaseSearchOrder.ClaimantAsc,
        (ClaimantSort, true) => CaseSearchOrder.ClaimantDesc,
        (PrincipalSort, false) => CaseSearchOrder.PrincipalAsc,
        (PrincipalSort, true) => CaseSearchOrder.PrincipalDesc,
        (ReceivedSort, false) => CaseSearchOrder.ReceivedAsc,
        (DueSort, false) => CaseSearchOrder.DueAsc,
        (DueSort, true) => CaseSearchOrder.DueDesc,
        (EngineerSort, false) => CaseSearchOrder.EngineerAsc,
        (EngineerSort, true) => CaseSearchOrder.EngineerDesc,
        (StateSort, false) => Queue == "held" ? CaseSearchOrder.HoldReviewAsc : CaseSearchOrder.StageAsc,
        (StateSort, true) => Queue == "held" ? CaseSearchOrder.HoldReviewDesc : CaseSearchOrder.StageDesc,
        // Received newest first, and Missing, which is ordered after the read.
        _ => CaseSearchOrder.ReceivedDesc
    };

    private async Task<IReadOnlyList<CaseEngineerChoice>> LoadEngineerOptionsAsync(
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var choices = (await _engineerChoices.GetAsync(actor, cancellationToken)).ToList();
        // The Engineer filtering stays listed when no longer enabled, so the
        // control that made the filter never hides it.
        if (Guid.TryParse(EngineerFilter, out var filtering) && choices.All(choice => choice.StaffId != filtering))
        {
            var names = await ActorDisplayNames.ResolveStaffNamesAsync(_staffAccounts, [filtering], cancellationToken);
            choices.Add(new(filtering, ActorDisplayNames.Resolve(ActorKind.Staff, filtering.ToString("D"), names)));
        }

        return choices;
    }

    private async Task<IReadOnlyList<QueueRow>> LoadAwaitingAsync(CancellationToken cancellationToken)
    {
        var images = await ReadAwaitingWindowAsync(cancellationToken);
        if (SelectedId is { } selectedId
            && !Request.Query.ContainsKey("page")
            && images.All(item => item.Id != selectedId)
            && await _imageIntakeQueries.ListPositionAsync(
                associated: false,
                ImageInitiatedCaseState.AwaitingInstruction,
                selectedId,
                cancellationToken) is { } position)
        {
            // A link that names a record without a page opens the page that holds it.
            CurrentPage = (position / PageSize) + 1;
            images = await ReadAwaitingWindowAsync(cancellationToken);
        }

        SetPager(AwaitingInstructionCount);
        var configuration = await _workflowConfiguration.GetCurrentAsync(cancellationToken);
        return images
            .Select(item => ImageRow(item, configuration.ChaseIntervalDays))
            .ToArray();
    }

    private Task<IReadOnlyList<ImageIntakeSummary>> ReadAwaitingWindowAsync(CancellationToken cancellationToken) =>
        _imageIntakeQueries.ListWindowAsync(
            associated: false,
            ImageInitiatedCaseState.AwaitingInstruction,
            WindowSkip,
            PageSize,
            cancellationToken);

    private int WindowSkip => (CurrentPage - 1) * PageSize;

    /// <summary>The pager flags for a list of <paramref name="total"/> rows paged at <see cref="PageSize"/>.</summary>
    private void SetPager(int total)
    {
        HasPreviousPage = CurrentPage > 1;
        HasNextPage = CurrentPage * PageSize < total;
    }

    private async Task<IReadOnlyList<QueueRow>> LoadTriageAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        var page = await _listTriage.ExecuteAsync(new(actor, TriageLifecycleRules.ActiveStates, TriageCount, CurrentPage, PageSize), cancellationToken);
        HasPreviousPage = page.Page > 1;
        HasNextPage = page.Page < page.TotalPages;
        var assignees = await ActorDisplayNames.ResolveStaffNamesAsync(
            _staffAccounts,
            page.Items.Where(item => item.AssigneeId is not null).Select(item => item.AssigneeId!.Value),
            cancellationToken);
        return page.Items
            .Select(item => TriageRow(item, item.AssigneeId is { } assigneeId
                ? ActorDisplayNames.Resolve(ActorKind.Staff, assigneeId.ToString("D"), assignees)
                : null))
            .ToArray();
    }

    /// <summary>
    /// The Closed filter (received file D5): each closed item with the reason it
    /// was closed, which its queue row carries.
    /// </summary>
    private async Task<IReadOnlyList<QueueRow>> LoadClosedUnidentifiedAsync(CancellationToken cancellationToken) =>
        (await _unidentifiedStore.ListClosedQueueAsync(null, MergedPageSize, cancellationToken))
            .Select(ClosedUnidentifiedRow)
            .ToArray();

    private async Task<IReadOnlyList<QueueRow>> LoadOpenUnidentifiedAsync(CancellationToken cancellationToken)
    {
        var rows = await _unidentifiedStore.ListQueueWindowAsync(null, WindowSkip, PageSize, cancellationToken);
        SetPager(UnidentifiedCount);
        return rows.Select(UnidentifiedRow).ToArray();
    }

    private async Task<IReadOnlyDictionary<Guid, string>> EngineerNamesAsync(
        IEnumerable<CaseSearchItem> items,
        CancellationToken cancellationToken) =>
        await ActorDisplayNames.ResolveStaffNamesAsync(
            _staffAccounts,
            items.SelectMany(item => new[] { item.EngineerId, item.EditingStaffId })
                .Where(id => id is not null)
                .Select(id => id!.Value)
                .Distinct(),
            cancellationToken);

    /// <summary>
    /// The selected row's quick detail. The record kinds already carry their
    /// facts; only the Case's own requirements and work need reading here,
    /// from its frame and only what its Next action names (PERF-WEB-03).
    /// </summary>
    private async Task<QuickDetail> LoadDetailAsync(ActionActor actor, QueueRow row, CancellationToken cancellationToken)
    {
        if (row.Kind != RowKind.Case)
        {
            return RecordDetail(row);
        }

        var frame = await _getCaseSectionFrame.ExecuteAsync(new(row.Id, actor), cancellationToken)
            ?? throw new InvalidOperationException($"Case '{row.Id}' was listed but could not be read.");
        var workflow = frame.Workflow;
        var summary = frame.Summary;
        var caseId = workflow.CaseId;

        // Current work is the Case's Next action, the one the Case page's
        // aside states (issue 896), read from the same facts. In Held it is
        // the reason the hold was placed with, which no outstanding
        // requirement replaces. In Not ready it is the first outstanding
        // requirement in the aside's order: Original report missing on an
        // Audit without its report, then the completeness facts the
        // configuration requires, the registration and the mileage among
        // them, behind a failed document storage, which holds the Case
        // whatever else it has. Only Not ready reads the configuration. The
        // Not ready queue has already read what holds each of its Cases; from any other
        // queue only an Audit kept without standalone evidence reads whether
        // its report is filed, a Not ready Garage authorisation and invoice
        // Audit reads its External estimate, which
        // docs/product/case-workspace.md names on every queue, and the
        // registration and the mileage are named only on the Not ready queue.
        IReadOnlyList<string> missingRequirements = [];
        string? firstRequirement = null;
        if (CaseNextAction.ReadsTheRequirements(workflow))
        {
            var listed = _notReadyBlockers.GetValueOrDefault(caseId);
            var configurationRead = _workflowConfiguration.GetCurrentAsync(cancellationToken);
            var auditReportRead = listed is null
                && OriginalReportPolicy.ReadsTheDocuments(
                    summary.CaseType, summary.AuditWorkflow, frame.StandaloneAuditEvidenceId)
                ? _caseDocuments.HasCurrentAuditReportAsync(caseId, cancellationToken)
                : Task.FromResult(false);
            // A Case not listed on the Not ready queue reads its own blockers:
            // the garage's gate, and its Principal's own requirements.
            var blockersRead = listed is null
                && workflow.State == CaseLifecycleState.NotReady
                ? _notReadyCases.GetBlockersAsync([caseId], cancellationToken)
                : null;
            await Task.WhenAll(configurationRead, auditReportRead, blockersRead ?? Task.CompletedTask);
            var read = blockersRead?.Result.GetValueOrDefault(caseId);
            CaseVehicleGate? garageGate = read is not null
                && Pegasus.Core.Lifecycle.GarageAuthorisationPolicy.Applies(summary.CaseType, summary.AuditWorkflow)
                ? read.VehicleGate with { RegistrationRecorded = true, MileageRecorded = true }
                : null;
            var blockers = listed ?? read;
            missingRequirements = CaseCompletenessPolicy.Evaluate(
                new(summary.InstructionComplete ?? false, summary.ImagesComplete ?? false) { Current = blockers?.Current },
                blockers?.ConfigurationOr(configurationRead.Result) ?? configurationRead.Result,
                listed?.VehicleGate ?? garageGate ?? CaseVehicleGate.Open).MissingRequirements;
            var originalReportMissing = listed?.OriginalReportMissing
                ?? OriginalReportPolicy.IsMissing(
                    summary.CaseType, summary.AuditWorkflow, frame.StandaloneAuditEvidenceId, auditReportRead.Result);
            firstRequirement = frame.CustodyState == CaseCustodyState.Failed
                ? OperatorLabels.DocumentStorageFailed
                : originalReportMissing
                    ? OperatorLabels.OriginalReportMissing
                    : missingRequirements is [var firstMissing, ..] ? OperatorLabels.RequirementIncomplete(firstMissing) : null;
        }
        var outstanding = workflow.State == CaseLifecycleState.NotReady
            ? OperatorLabels.CaseRequirements(missingRequirements)
            : [];

        // Once the report is the Case's concern: its readiness while the
        // assessment can open, the current report and whether a send of it
        // was accepted. Once Report sent is recorded the Case's open tasks are
        // its step, as the Case page's aside lists them (operator, 6 October
        // 2026). The snapshot, the current report, its sends and whether a task
        // is open are independent reads.
        IReadOnlyList<AssessmentReadinessItem> reportBlockers = [];
        CaseReportGenerationRecord? currentReport = null;
        var nextReportIsInitial = false;
        var reportSent = false;
        var hasOpenTasks = false;
        var readsTheReport = CaseNextAction.ReadsTheReport(workflow);
        var readsOpenTasks = workflow.ReportSentEvidence is not null;
        var readsTakeover = CaseTaskSchedule.CanReplaceNextAction(workflow);
        CaseOpenTask? takeoverTask = null;
        if (readsTheReport || readsOpenTasks || readsTakeover)
        {
            using var reads = new BoundedReads(cancellationToken);
            var snapshotTask = readsTheReport && AssessmentAccessPolicy.For(actor, workflow).CanOpen
                ? reads.Start(token => _reportSnapshotSource.GetAsync(caseId, actor, CaseWorkSelector.Current, reuse: null, token))
                : null;
            var currentTask = readsTheReport
                ? reads.Start(token => _reportGenerations.GetCurrentAsync(actor, caseId, CaseWorkSelector.Current, token))
                : null;
            var historyTask = readsTheReport
                ? reads.Start(token => _reportSendHistory.GetAsync(caseId, CaseWorkSelector.Current, token))
                : null;
            var openTasksTask = readsOpenTasks
                ? reads.Start(token => _caseTasks.HasOpenAsync(caseId, token))
                : null;
            var takeoverRead = readsTakeover
                ? reads.Start(token => _caseTasks.FindTakeoverAsync(caseId, token))
                : null;
            await reads.WhenAllAsync();
            takeoverTask = takeoverRead?.Result;
            if (snapshotTask?.Result is { } reportInputs)
            {
                reportBlockers = CaseWorkspaceLabels.Report.InPageOrder(
                    CaseReportReadiness.Evaluate(reportInputs.Readiness).Reasons);
                nextReportIsInitial = reportInputs.Projection.InitialReport;
            }
            currentReport = currentTask?.Result;
            reportSent = historyTask?.Result.Accepted ?? false;
            hasOpenTasks = openTasksTask?.Result ?? false;
        }
        var next = CaseNextAction.Of(
            workflow,
            summary.CaseType,
            frame.Works,
            firstRequirement,
            reportBlockers,
            _ => null,
            currentReport,
            reportSent,
            hasOpenTasks,
            frame.AuditLimit,
            nextReportIsInitial: nextReportIsInitial,
            takeoverTask: takeoverTask);

        // With no step remaining the row is omitted. A Held Case's reads
        // the reason its hold was placed with, else the state's own words.
        var work = new List<(string Label, string Value)>(3);
        if (next is not null)
        {
            work.Add(("Current work", next.HoldReason ?? next.Label));
        }

        var engineer = "Not assigned";
        if (workflow.AssignedEngineerId is { } engineerId)
        {
            // The queue rows already resolved this name; only an id the rows
            // did not carry is read.
            var names = _engineerNames.ContainsKey(engineerId)
                ? _engineerNames
                : await ActorDisplayNames.ResolveStaffNamesAsync(_staffAccounts, [engineerId], cancellationToken);
            engineer = ActorDisplayNames.Resolve(ActorKind.Staff, engineerId.ToString("D"), names);
        }
        work.Add(("Engineer", engineer));

        if (summary.DueAtUtc is { } due)
        {
            work.Add(("Due", OperatorLabels.DueDate(due)));
        }

        var vehicle = string.Join(" ", new[] { summary.VehicleMake, summary.VehicleModel }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return new(
            RowKind.Case,
            OperatorLabels.SourceChannel(summary.Origin),
            row.Title,
            row.DetailHref,
            "Open full Case",
            [
                ("Vehicle", vehicle.Length > 0 ? vehicle : "Not recorded"),
                ("Type", OperatorLabels.CaseTypeName(summary.CaseType))
            ],
            outstanding,
            Work: work,
            StateChip: row.Chip,
            StateTone: row.ChipTone);
    }

    private static QuickDetail RecordDetail(QueueRow row) =>
        new(
            row.Kind,
            row.Kind switch
            {
                RowKind.Image => "Image-initiated Case",
                RowKind.Triage => "Triage",
                _ => "Unidentified"
            },
            row.Title,
            row.DetailHref,
            row.Kind switch
            {
                RowKind.Image => "Open image record",
                RowKind.Triage => "Open Triage",
                _ => "Open Unidentified"
            },
            row.Facts,
            OriginReceiptId: row.OriginReceiptId,
            StateChip: row.Chip,
            StateTone: row.ChipTone,
            Notice: row.Notice,
            NoticeTone: row.NoticeTone);

    /// <summary>"Held · review on 24 Sep" when a held Case has a review date; otherwise the D3 stage name.</summary>
    public static string StateChipText(CaseSearchItem item) =>
        item.State == CaseLifecycleState.Held && item.HoldReviewOn is { } reviewOn
            ? $"{OperatorLabels.CaseStage(CaseLifecycleState.Held)} · review on {reviewOn.ToString("d MMM", CultureInfo.InvariantCulture)}"
            : OperatorLabels.CaseStage(item.State, item.HasOpenQuery);

    /// <summary>What a Not ready Case reads when nothing it needs is outstanding: one staff reopened to Not ready.</summary>
    public const string ReviewPending = "Review pending";

    /// <summary>
    /// What holds a Not ready Case, in the words the Case page uses: a failed document storage, then an
    /// Audit's missing original report, then the requirements the configuration names as missing, the
    /// registration and the mileage among them, as "Instructions and images" has always joined two. <see
    /// cref="ReviewPending"/> is left for a Case that lacks none of them.
    /// </summary>
    public static string MissingText(
        CaseSearchItem item,
        CaseWorkflowConfiguration configuration,
        NotReadyCaseBlockers? blockers)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(configuration);
        if (blockers is { CustodyFailed: true })
        {
            return OperatorLabels.DocumentStorageFailed;
        }
        if (blockers is { OriginalReportMissing: true })
        {
            return OperatorLabels.OriginalReportMissing;
        }

        var missing = (blockers?.ConfigurationOr(configuration) ?? configuration).MissingRequirements(
            new(item.InstructionComplete ?? false, item.ImagesComplete ?? false) { Current = blockers?.Current },
            blockers?.VehicleGate ?? CaseVehicleGate.Open);
        return missing.Count switch
        {
            0 => ReviewPending,
            1 => missing[0],
            _ => $"{missing[0]} and {string.Join(" and ", missing.Skip(1)).ToLowerInvariant()}"
        };
    }

    private QueueRow CaseRow(CaseSearchItem item, IReadOnlyDictionary<Guid, string> engineers)
    {
        var now = _timeProvider.GetUtcNow();
        var chip = StateChipText(item);
        Cell? last = Queue switch
        {
            "not_ready" => NotReadyCell(item),
            // A With Engineer Case with no Engineer reads Unassigned (#1213, v41 W8).
            "with_engineer" => item.EngineerId is { } engineerId
                ? Cell.Of(ActorDisplayNames.Resolve(ActorKind.Staff, engineerId.ToString("D"), engineers))
                : new Cell(OperatorLabels.CaseWorkspace.Unassigned, CellKind.Quiet),
            "review" => null,
            _ => new Cell(chip, CellKind.Chip)
        };
        // Who holds the Case's edit lease right now, so nobody opens a Case only
        // to find it taken (D2 of the 15 September walk).
        var editing = item.EditingStaffId is { } editor
            ? $"{CaseWorkspaceLabels.Frame.Editing} · {ActorDisplayNames.Resolve(ActorKind.Staff, editor.ToString("D"), engineers)}"
            : null;
        List<Cell> cells =
        [
            new Cell(item.Reference, CellKind.Link, Note: editing),
            item.Registration is { } registration ? new Cell(registration, CellKind.Mono) : Cell.Empty,
            Cell.Of(item.Claimant),
            Cell.Of(item.Principal),
            new Cell(OperatorLabels.OfficeDate(item.ReceivedAtUtc), CellKind.Received),
            item.DueAtUtc is { } due
                ? new Cell(OperatorLabels.DueDate(due), due <= now ? CellKind.Late : CellKind.Date)
                : Cell.Empty
        ];
        if (last is not null)
        {
            cells.Add(last);
        }

        return new QueueRow(
            RowKind.Case,
            item.CaseId,
            SearchIndexModel.Join(item.Reference, item.Registration),
            cells,
            item.ReceivedAtUtc,
            $"/Cases/{item.CaseId:D}",
            [],
            Chip: chip,
            ChipTone: null);
    }

    private Cell NotReadyCell(CaseSearchItem item)
    {
        var missing = MissingText(
            item,
            _notReadyConfiguration ?? throw new InvalidOperationException("The Not ready queue was not read."),
            _notReadyBlockers.GetValueOrDefault(item.CaseId));
        return new Cell(missing, CellKind.Lack, missing == ReviewPending ? "neutral" : "amber");
    }

    private QueueRow ImageRow(ImageIntakeSummary item, int chaseIntervalDays)
    {
        var imageCountLabel = $"{item.ImageCount} retained image{(item.ImageCount == 1 ? string.Empty : "s")}";
        var facts = new List<(string Label, string Value)>
        {
            ("Image reference", item.ImageIntakeReference),
            ("Registration", item.NormalizedVehicleRegistration),
            ("Images", imageCountLabel),
        };
        facts.Add(("Received", OperatorLabels.OfficeDate(item.RegisteredAtUtc)));
        facts.Add(("Source", OperatorLabels.SourceChannel(item.Source)));
        facts.Add(("Chase", OperatorLabels.ImageChaseState(
            ImageIntakeChaseSchedule.IsChaseDue(
                item.RegisteredAtUtc,
                _timeProvider.GetUtcNow(),
                chaseIntervalDays))));
        return new QueueRow(
            RowKind.Image,
            item.Id,
            SearchIndexModel.Join(item.ImageIntakeReference, item.NormalizedVehicleRegistration),
            [
                new Cell(item.ImageIntakeReference, CellKind.Link),
                new Cell(item.NormalizedVehicleRegistration, CellKind.Mono),
                new Cell(OperatorLabels.OfficeDate(item.RegisteredAtUtc), CellKind.Received),
                new Cell(item.ImageCount.ToString(CultureInfo.InvariantCulture)),
                new Cell(OperatorLabels.SourceChannel(item.Source))
            ],
            item.RegisteredAtUtc,
            $"/VehicleImages/{item.Id:D}",
            facts,
            item.OriginReceiptId,
            Chip: "Awaiting instruction",
            ChipTone: "amber");
    }

    private static QueueRow TriageRow(TriageSummary item, string? assignee)
    {
        var facts = new List<(string Label, string Value)>
        {
            ("Reference", item.Reference)
        };
        facts.Add(("Registration", item.NormalizedVehicleRegistration));
        facts.Add(("Principal", item.PrincipalCode ?? "Not known"));
        facts.Add(("Assigned to", assignee ?? "Unassigned"));
        facts.Add(("Opened", OperatorLabels.OfficeDate(item.CreatedAtUtc)));
        return new QueueRow(
            RowKind.Triage,
            item.CaseId,
            SearchIndexModel.Join(item.Reference, item.NormalizedVehicleRegistration),
            [
                new Cell(item.Reference, CellKind.Link),
                new Cell(item.NormalizedVehicleRegistration, CellKind.Mono),
                Cell.Of(item.PrincipalCode),
                new Cell(OperatorLabels.OfficeDate(item.CreatedAtUtc), CellKind.Received),
                Cell.Of(assignee),
                new Cell(OperatorLabels.TriageState(item.State), CellKind.Chip)
            ],
            item.CreatedAtUtc,
            $"/Cases/{item.CaseId:D}",
            facts,
            Chip: OperatorLabels.TriageState(item.State));
    }

    private static QueueRow UnidentifiedRow(UnidentifiedQueueRow row) => new(
        RowKind.Unidentified,
        row.Id,
        SearchIndexModel.Join(row.Reference, OperatorLabels.UnidentifiedMediaKind(row.MediaKind)),
        [
            new Cell(row.Reference, CellKind.Link),
            new Cell(OperatorLabels.OfficeTime(row.ReceivedAtUtc), CellKind.Received),
            new Cell(OperatorLabels.UnidentifiedMediaKind(row.MediaKind)),
            new Cell(OperatorLabels.UnidentifiedReason(row.ReasonCode)),
            new Cell(Handle(row))
        ],
        row.ReceivedAtUtc,
        $"/Unidentified/{row.Id:D}",
        [
            ("Reference", row.Reference),
            ("Material", OperatorLabels.UnidentifiedMediaKind(row.MediaKind)),
            ("Received", OperatorLabels.OfficeTime(row.ReceivedAtUtc)),
            ("Source", Handle(row))
        ],
        Notice: OperatorLabels.UnidentifiedReason(row.ReasonCode),
        NoticeTone: "warning");

    private static QueueRow ClosedUnidentifiedRow(UnidentifiedQueueRow row)
    {
        var outcome = string.IsNullOrWhiteSpace(row.ResolutionReason) ? "Closed" : $"Closed · {row.ResolutionReason}";
        return new(
            RowKind.Unidentified,
            row.Id,
            SearchIndexModel.Join(row.Reference, OperatorLabels.UnidentifiedMediaKind(row.MediaKind)),
            [
                new Cell(row.Reference, CellKind.Link),
                new Cell(OperatorLabels.OfficeTime(row.ReceivedAtUtc), CellKind.Received),
                new Cell(OperatorLabels.UnidentifiedMediaKind(row.MediaKind)),
                new Cell(outcome),
                new Cell(Handle(row))
            ],
            row.ReceivedAtUtc,
            $"/Unidentified/{row.Id:D}",
            [
                ("Reference", row.Reference),
                ("Material", OperatorLabels.UnidentifiedMediaKind(row.MediaKind)),
                ("Received", OperatorLabels.OfficeTime(row.ReceivedAtUtc)),
                ("Source", Handle(row))
            ],
            Notice: outcome,
            NoticeTone: "success");
    }

    /// <summary>
    /// The Principal select's options (v41 U3): every Principal that appears
    /// in the Case queues, whichever queue and page are open, plus the
    /// Principal filtering the list, so the choice that is filtering is never
    /// invisible in the control that made it.
    /// </summary>
    private string[] PrincipalOptions(IReadOnlyList<string> queuePrincipals) =>
        [.. (PrincipalFilter is null ? queuePrincipals : queuePrincipals.Append(PrincipalFilter))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    /// <summary>The scopes with no Principal select read the stage counts alone.</summary>
    private static async Task<CaseQueues> CountsAloneAsync(Task<CaseStageCounts> counts) =>
        new(await counts, []);

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// The operator-meaningful handle for an Unidentified row: the original
    /// filename for an image or document, or the subject and sender for an
    /// e-mail (formatted by the one shared rule,
    /// <see cref="OperatorLabels.EmailHandle"/>, that the Unidentified detail
    /// page also uses). Never a GUID or internal reference.
    /// </summary>
    private static string Handle(UnidentifiedQueueRow row) => row.MediaKind switch
    {
        UnidentifiedMediaKind.Email => OperatorLabels.EmailHandle(row.EmailSubject, row.EmailSender),
        _ => row.FileName ?? "Not available"
    };
}
