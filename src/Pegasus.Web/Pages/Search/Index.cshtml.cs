using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Pegasus.Core.Actors;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Search;

/// <summary>
/// Search: the advanced filter grid over the case query, a
/// results table whose selectable rows preview the selected Case beside it.
/// </summary>
/// <remarks>
/// The grid's ten fields map 1:1 onto the existing search parameters; the
/// pre-port parameters this design does not draw (<c>case</c>,
/// <c>receivedDate</c>, <c>kind</c>) stay bound and pager-preserved. The preview pane is built
/// from the row projection plus one batched Engineer-name resolve rather than
/// a per-row Case read: the wave-1 selection script needs a preview template
/// per row regardless. The accident circumstances are the one fact the
/// projection leaves out: the page reads them for the selected Case alone,
/// and a row selected later asks for its own through the
/// <c>Circumstances</c> handler.
/// Closed Cases render their "Closed" chip here — this is the one work view
/// that lists them.
/// </remarks>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed partial class IndexModel(
    ISearchCases searchCases,
    IGetCaseCircumstances getCaseCircumstances,
    IImageIntakeQueries imageIntakeQueries,
    IStaffAccountQueries staffAccounts,
    ICaseEngineerChoices engineerChoices,
    INotReadyCaseQueries notReadyCases,
    TimeProvider timeProvider,
    ILogger<IndexModel> logger) : StaffPageModel
{
    private const int ResultsPerPage = 25;

    // The Case page views an Inspection + Audit Case's two entries open.
    private const string InspectionView = "inspection";
    private const string AuditView = "audit";

    [BindProperty(SupportsGet = true, Name = "case")]
    public string? CaseReference { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Registration { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Claimant { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? ClaimNumber { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Principal { get; set; }

    /// <summary>The Case stage filter's key (<see cref="OperatorLabels.CaseStageOptions"/>); null or unknown is every stage.</summary>
    [BindProperty(SupportsGet = true)]
    public string? State { get; set; }

    [BindProperty(SupportsGet = true)]
    public Guid? EngineerId { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateOnly? ReceivedDate { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateOnly? FromDate { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateOnly? ToDate { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Origin { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Query { get; set; }

    [BindProperty(SupportsGet = true, Name = "kind")]
    public string? RecordKindFilter { get; set; }

    /// <summary>The row the Selected Case pane reads; the first row when unset.</summary>
    [BindProperty(SupportsGet = true, Name = "selected")]
    public Guid? SelectedId { get; set; }

    /// <summary>
    /// Which of an Inspection + Audit Case's two entries is selected
    /// (<c>inspection</c> or <c>audit</c>): both are the same Case, so the Case
    /// id alone cannot tell them apart. Unset selects the Case's first entry.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "selectedView")]
    public string? SelectedView { get; set; }

    public int PageNumber { get; private set; } = 1;

    public SearchCasesResult? Results { get; private set; }

    public IReadOnlyList<ResultRow> Rows { get; private set; } = [];

    public ResultRow? Selected { get; private set; }

    public IReadOnlyList<ImageIntakeSummary> ImageIntakeResults { get; private set; } = [];

    /// <summary>The Principal filter's choices: every active Principal's code, and the one filtering when it is not active (v41 W2).</summary>
    public IReadOnlyList<string> PrincipalOptions { get; private set; } = [];

    /// <summary>The Engineer filter's choices: every enabled account, and the one filtering when it is not enabled (v41 W2).</summary>
    public IReadOnlyList<CaseEngineerChoice> EngineerOptions { get; private set; } = [];

    public bool QueryFailed { get; private set; }

    /// <summary>
    /// When this page's queries last returned. Set only after they succeed,
    /// so a failed load never claims to be fresh.
    /// </summary>
    public DateTimeOffset? LoadedAtUtc { get; private set; }

    /// <summary>
    /// One results-table row and the same row's preview facts, composed
    /// here where the search item is in hand: the vehicle column, the
    /// preview's fact grid and its outstanding requirements all read the
    /// one search projection, with no per-row Case read.
    /// An Inspection + Audit Case with its Audit is two entries of the same
    /// Case: <c>Reference</c> is the entry's own reference (the Case/PO or
    /// <c>a.{Case/PO}</c>) and <c>View</c> the Case page view it opens
    /// (<c>inspection</c> or <c>audit</c>; null for a Case listed once).
    /// The accident circumstances are not in the projection: the Case the
    /// page read carries them as <c>Circumstances</c> (null once read and
    /// blank), and every other entry carries instead the address
    /// (<c>CircumstancesHref</c>) that reads them when the row is selected.
    /// </summary>
    public sealed record ResultRow(
        CaseSearchItem Item,
        string Reference,
        string? View,
        string DetailHref,
        string SelectHref,
        string Muted,
        string Chip,
        string Vehicle,
        string PrincipalReference,
        string Engineer,
        string Editing,
        string Due,
        string NextAction,
        IReadOnlyList<OperatorLabels.CaseRequirement> Outstanding,
        string? Circumstances,
        string? CircumstancesHref);

    public async Task<IActionResult> OnGetAsync(
        [FromQuery(Name = "page")] int? pageNumber,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (RecordKindFilter is not (null or "" or "instructions" or "images"))
        {
            return NotFound();
        }
        PageNumber = pageNumber ?? 1;

        try
        {
            // The filter lists, the Image Intake lookups and the Case search read
            // independently, so they run together.
            var filterOptionsLoad = LoadFilterOptionsAsync(actor, cancellationToken);
            if (!ModelState.IsValid)
            {
                await filterOptionsLoad;
                return Page();
            }

            var imageIntakeLoad = RecordKindFilter != "instructions"
                ? LoadImageIntakeResultsAsync(cancellationToken)
                : Task.CompletedTask;

            if (RecordKindFilter == "images")
            {
                await Task.WhenAll(imageIntakeLoad, filterOptionsLoad);
                LoadedAtUtc = timeProvider.GetUtcNow();
                return Page();
            }

            Task<SearchCasesResult> caseSearch;
            try
            {
                caseSearch = searchCases.ExecuteAsync(
                    new(
                        actor,
                        new(
                            CaseReference,
                            Registration,
                            Claimant,
                            ClaimNumber,
                            Principal,
                            // The State filter is a stage: Query finds every open Case with an open query.
                            OperatorLabels.FindCaseStageOption(State)?.States,
                            EngineerId,
                            ReceivedDate,
                            FromDate,
                            ToDate,
                            Origin,
                            Query,
                            // Search is the one list that finds Triage Cases (decision W).
                            IncludeTriage: true,
                            HasOpenQuery: OperatorLabels.FindCaseStageOption(State)?.HasOpenQuery),
                        PageNumber,
                        ResultsPerPage),
                    cancellationToken);
            }
            catch
            {
                // Validation throws before any task starts: the other reads still land first.
                await Task.WhenAll(imageIntakeLoad, filterOptionsLoad);
                throw;
            }

            await Task.WhenAll(imageIntakeLoad, filterOptionsLoad);
            Results = await caseSearch;
            // The circumstances are read for the one Case the pane opens on;
            // every other row asks for its own when it is selected.
            var previewedCaseId = PreviewedCaseId(Results.Items);
            var circumstances = previewedCaseId is { } previewed
                ? await getCaseCircumstances.ExecuteAsync(actor, previewed, cancellationToken)
                : null;
            // Paging counts Cases: the page's Cases expand into their entries here.
            Rows = await ComposeRowsAsync(previewedCaseId, circumstances, cancellationToken);

            var selectedRow = SelectedId is { } selectedId
                ? Rows.FirstOrDefault(row => row.Item.CaseId == selectedId
                    && (SelectedView is null || row.View == SelectedView))
                : Rows.Count > 0 ? Rows[0] : null;
            if (SelectedId is not null && selectedRow is null)
            {
                return NotFound();
            }

            if (selectedRow is not null)
            {
                SelectedId = selectedRow.Item.CaseId;
                SelectedView = selectedRow.View;
                Selected = selectedRow;
            }

            LoadedAtUtc = timeProvider.GetUtcNow();
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCaseSearchFailed(logger, exception);
            QueryFailed = true;
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }

        return Page();
    }

    /// <summary>
    /// The Principal and Engineer filters are selects (v41 W2): each lists what
    /// the filter can find, whatever the page of results shows. A value already
    /// filtering stays listed when it is not among them, so the control that
    /// made the filter never hides it.
    /// </summary>
    private async Task LoadFilterOptionsAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        var principalsRead = imageIntakeQueries.ListActivePrincipalCodesAsync(cancellationToken);
        var engineersRead = engineerChoices.GetAsync(actor, cancellationToken);
        await Task.WhenAll(principalsRead, engineersRead);

        var codes = (await principalsRead).ToList();
        if (!string.IsNullOrWhiteSpace(Principal)
            && !codes.Contains(Principal, StringComparer.OrdinalIgnoreCase))
        {
            codes.Add(Principal);
            codes.Sort(StringComparer.Ordinal);
        }
        PrincipalOptions = codes;

        var engineers = (await engineersRead).ToList();
        if (EngineerId is { } filtering && engineers.All(choice => choice.StaffId != filtering))
        {
            engineers.Add(new CaseEngineerChoice(filtering, filtering.ToString("D")));
        }
        EngineerOptions = engineers;
    }

    /// <summary>
    /// One Case's accident circumstances, as the preview prints them, for a row
    /// the operator selects after the page was drawn. The answer is JSON the
    /// page's script writes into the preview.
    /// </summary>
    public async Task<IActionResult> OnGetCircumstancesAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var circumstances = await getCaseCircumstances.ExecuteAsync(actor, id, cancellationToken);
            return new JsonResult(new { circumstances = CircumstancesText(circumstances) });
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
    }

    /// <summary>The circumstances as the preview prints them: the text, or "Not recorded" once read and blank.</summary>
    public static string CircumstancesText(string? circumstances) =>
        string.IsNullOrWhiteSpace(circumstances) ? "Not recorded" : circumstances;

    /// <summary>
    /// The Case the pane opens on, whose circumstances the page reads: the
    /// selected Case when it is on the page, otherwise the first result's. A
    /// selected Case that is not on the page opens nothing (the page answers
    /// Not Found), so none is read for it.
    /// </summary>
    private Guid? PreviewedCaseId(IReadOnlyList<CaseSearchItem> items)
    {
        if (SelectedId is not { } selectedId)
        {
            return items.Count > 0 ? items[0].CaseId : null;
        }

        return items.Any(item => item.CaseId == selectedId) ? selectedId : null;
    }

    /// <summary>
    /// The additive Image-intake lookup: an exact Image Intake
    /// Reference or a registration search surfaces Image-intake rows beside
    /// case results. Case-search schema is unchanged — an Image Intake
    /// Reference is not a Case reference. With the `Images` filter and no
    /// search input, every Image intake is listed.
    /// </summary>
    private async Task LoadImageIntakeResultsAsync(CancellationToken cancellationToken)
    {
        var results = new List<ImageIntakeSummary>();
        var seen = new HashSet<Guid>();
        foreach (var candidate in new[] { CaseReference, Query }
            .Select(raw => raw?.Trim().ToUpperInvariant())
            .Where(candidate => !string.IsNullOrEmpty(candidate))
            .OfType<string>()
            .Distinct())
        {
            var byReference = await imageIntakeQueries.GetByReferenceAsync(
                candidate,
                cancellationToken);
            if (byReference is not null && seen.Add(byReference.Record.Id))
            {
                // The lifecycle state travels with the row. Omitting it took
                // ImageIntakeSummary's AwaitingInstruction default, so an
                // exact-reference hit on a merged or closed record rendered
                // the wrong chip while the registration search beside it
                // rendered the right one.
                results.Add(new ImageIntakeSummary(
                    byReference.Record.Id,
                    byReference.Record.Origin.ReceiptId,
                    byReference.Record.ImageIntakeReference,
                    byReference.Record.NormalizedVehicleRegistration,
                    byReference.AssociatedCaseId,
                    byReference.AssociatedCaseReference,
                    byReference.RegisteredAtUtc,
                    byReference.Custody,
                    byReference.State,
                    byReference.ClosureReason));
            }
        }

        foreach (var compact in new[] { Registration, Query }
            .Select(raw => new string((raw ?? string.Empty)
                .ToUpperInvariant()
                .Where(character => char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character))
                .ToArray()))
            .Where(compact => compact.Length > 0)
            .Distinct())
        {
            foreach (var summary in await imageIntakeQueries.SearchByRegistrationAsync(
                compact,
                cancellationToken))
            {
                if (seen.Add(summary.Id))
                {
                    results.Add(summary);
                }
            }
        }

        if (results.Count == 0
            && RecordKindFilter == "images"
            && string.IsNullOrWhiteSpace(CaseReference)
            && string.IsNullOrWhiteSpace(Registration)
            && string.IsNullOrWhiteSpace(Query))
        {
            results.AddRange(await imageIntakeQueries.ListAsync(associated: null, state: null, cancellationToken));
        }

        ImageIntakeResults = results;
    }

    /// <summary>
    /// The display rows: one batched staff-name resolve covers every
    /// Engineer on the page, and the outstanding requirements read the
    /// completeness facts the search already projected (the Cases-page rule:
    /// only a Not ready case has any). An Inspection + Audit Case with its
    /// Audit lists as two entries, <c>{Case/PO}</c> opening the Inspection
    /// view and <c>a.{Case/PO}</c> the Audit view (decision 8); a Triage Case
    /// shows its own Triage state. Both entries of the Case whose
    /// circumstances were read carry them; every other entry carries the
    /// address that reads its own.
    /// </summary>
    private async Task<IReadOnlyList<ResultRow>> ComposeRowsAsync(
        Guid? circumstancesCaseId,
        string? circumstances,
        CancellationToken cancellationToken)
    {
        var items = Results?.Items ?? [];
        // A Not ready Case of a Principal with requirements of its own is
        // judged as the Cases list judges it; the standard reads its two flags.
        var notReadyIds = items
            .Where(item => item.State == CaseLifecycleState.NotReady && item.CaseType != CaseType.Triage)
            .Select(item => item.CaseId)
            .ToArray();
        var blockers = notReadyIds.Length == 0
            ? new Dictionary<Guid, NotReadyCaseBlockers>()
            : await notReadyCases.GetBlockersAsync(notReadyIds, cancellationToken);
        var engineerIds = items
            .SelectMany(item => new[] { item.EngineerId, item.EditingStaffId })
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();
        var engineerNames = engineerIds.Length == 0
            ? (IReadOnlyDictionary<Guid, string>)new Dictionary<Guid, string>()
            : await ActorDisplayNames.ResolveStaffNamesAsync(
                staffAccounts,
                engineerIds,
                cancellationToken);

        return items
            .SelectMany(item => item.AuditReference is { } auditReference
                ? new[] { Entry(item, item.Reference, InspectionView), Entry(item, auditReference, AuditView) }
                : [Entry(item, item.Reference, null)])
            .ToArray();

        ResultRow Entry(CaseSearchItem item, string reference, string? view)
        {
            // A Triage Case has no completeness requirements.
            var outstanding =
                item.CaseType != CaseType.Triage
                && item is { State: CaseLifecycleState.NotReady, InstructionComplete: { } instructions, ImagesComplete: { } images }
                    ? blockers.GetValueOrDefault(item.CaseId) is { Configuration: { } own } blocker
                        ? OperatorLabels.CaseRequirements(own.MissingRequirements(
                            new(instructions, images) { Current = blocker.Current },
                            blocker.VehicleGate))
                        : OperatorLabels.CaseRequirements(!instructions, !images)
                    : [];
            var isRead = item.CaseId == circumstancesCaseId;
            return new ResultRow(
                item,
                reference,
                view,
                view is null ? $"/Cases/{item.CaseId:D}" : $"/Cases/{item.CaseId:D}?view={view}",
                Href(selected: item.CaseId, selectedView: view),
                Join(item.Claimant, item.Principal),
                StateLabel(item),
                string.Join(
                    " ",
                    new[] { item.VehicleMake, item.VehicleModel }
                        .Where(part => !string.IsNullOrWhiteSpace(part))),
                item.ClaimNumber ?? "Not recorded",
                item.EngineerId is { } engineerId
                    ? ActorDisplayNames.Resolve(ActorKind.Staff, engineerId.ToString("D"), engineerNames)
                    : "Unassigned",
                item.EditingStaffId is { } editing
                    ? ActorDisplayNames.Resolve(ActorKind.Staff, editing.ToString("D"), engineerNames)
                    : string.Empty,
                item.DueAtUtc is { } due ? OperatorLabels.DueDate(due) : "Not recorded",
                outstanding.Count > 0 ? outstanding[0].Resolve : "Not recorded",
                outstanding,
                isRead ? circumstances : null,
                isRead ? null : Url.Page("/Search/Index", "Circumstances", new { id = item.CaseId }));
        }
    }

    /// <summary>
    /// The state chip's words: a Triage Case's own lifecycle
    /// (<see cref="OperatorLabels.TriageState"/>), otherwise the Case stage.
    /// </summary>
    private static string StateLabel(CaseSearchItem item) =>
        item.CaseType == CaseType.Triage && item.TriageState is { } triageState
            ? OperatorLabels.TriageState(triageState)
            : OperatorLabels.CaseStage(item.State, item.HasOpenQuery);

    /// <summary>
    /// This page's address with the given overrides. Every bound filter
    /// rides along, including the ones the grid does not draw, so paging
    /// and row selection never drop a filter an old link carried.
    /// </summary>
    public string Href(int? page = null, Guid? selected = null, string? selectedView = null)
    {
        var values = RouteValues(page ?? PageNumber);
        values["selected"] = selected?.ToString("D");
        values["selectedView"] = selectedView;
        return QueryHelpers.AddQueryString(
            "/Search",
            values.Where(item => !string.IsNullOrWhiteSpace(item.Value)));
    }

    /// <summary>
    /// The fields a refresh resubmits: the active filters, page and
    /// selected row (and which of its Case's entries), so refreshing reruns
    /// the search the operator is looking at.
    /// </summary>
    public IReadOnlyDictionary<string, string?> RefreshFields()
    {
        var values = RouteValues(PageNumber);
        values["selected"] = SelectedId?.ToString("D");
        values["selectedView"] = SelectedView;
        return values;
    }

    private Dictionary<string, string?> RouteValues(int pageNumber)
    {
        var values = new Dictionary<string, string?>
        {
            ["page"] = pageNumber.ToString(CultureInfo.InvariantCulture)
        };
        AddIfPresent(values, "case", CaseReference);
        AddIfPresent(values, "registration", Registration);
        AddIfPresent(values, "claimant", Claimant);
        AddIfPresent(values, "claimNumber", ClaimNumber);
        AddIfPresent(values, "principal", Principal);
        AddIfPresent(values, "state", OperatorLabels.FindCaseStageOption(State)?.Key);
        AddIfPresent(values, "engineerId", EngineerId?.ToString("D"));
        AddIfPresent(
            values,
            "receivedDate",
            ReceivedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        AddIfPresent(
            values,
            "fromDate",
            FromDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        AddIfPresent(
            values,
            "toDate",
            ToDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        AddIfPresent(values, "origin", Origin);
        AddIfPresent(values, "query", Query);
        AddIfPresent(values, "kind", RecordKindFilter);
        return values;
    }

    /// <summary>"first · second", dropping whichever half is absent.</summary>
    public static string Join(string? first, string? second) =>
        string.Join(
            " · ",
            new[] { first, second }.Where(part => !string.IsNullOrWhiteSpace(part)));

    private static void AddIfPresent(
        Dictionary<string, string?> values,
        string key,
        string? value)
    {
        if (value is not null)
        {
            values[key] = value;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The authorized case search query failed.")]
    private static partial void LogCaseSearchFailed(ILogger logger, Exception exception);
}
