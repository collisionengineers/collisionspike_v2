using System.Net;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Actors;
using Pegasus.Core.AiWork;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Web.Pages;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Work Centre as the v30 B ledger over Work Centre D1–D10: the compact
/// five-count strip, the paged Needs attention table grouped by due day with
/// empty groups omitted, Office/Mine, the kind filter and Find, the row that
/// opens its facts and actions in place, the section tabs, New cases with
/// arrival chips and the since-you-last-looked line, and AI jobs with per-kind
/// actions. The Core reads are replaced by recording fakes so the page's
/// rendering and the query it sends are what is asserted.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WorkCentreWebTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task NeedsAttentionGroupsByDueDayAndOmitsEmptyGroups()
    {
        var snapshot = new FakeSnapshot
        {
            Items =
            [
                Item(NeedsAttentionKind.ReviewCase, "QDOS26001", NeedsAttentionPriority.Overdue, Now.AddDays(-2)),
                Item(NeedsAttentionKind.HeldDecision, "QDOS26002", NeedsAttentionPriority.Normal, Now.AddDays(9))
            ],
            OverdueCount = 1,
            TodayCount = 0,
            LaterCount = 1
        };
        using var host = Host(snapshot);
        using var client = Client(host);

        var html = await GetOkAsync(client, "/");

        Assert.Contains("data-wc-group=\"overdue\"><td colspan=\"7\"><h3>Overdue (1)</h3>", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-group=\"later\"><td colspan=\"7\"><h3>Later (1)</h3>", html, StringComparison.Ordinal);
        // An empty due group is not drawn (WG, operator 25 September 2026).
        Assert.DoesNotContain("Due today (0)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing due today", html, StringComparison.Ordinal);
        Assert.Contains("days overdue", html, StringComparison.Ordinal);
        Assert.Contains("wc-due--overdue", html, StringComparison.Ordinal);
        // Five Office queues in their own refresh section, no Blocked (D7); the
        // fifth counts the active Triage Cases and opens the Cases Triage tab.
        Assert.Contains("data-wc-refresh-section=\"metrics\" data-wc-refresh-state=\"current\"", html, StringComparison.Ordinal);
        Assert.Equal(5, Regex.Count(html, "class=\"wc-queue-cell [^\"]*\" data-value="));
        Assert.Matches(
            "data-value=\"triage\" href=\"/Cases\\?tab=triage\">\\s*<span class=\"wc-queue-label\">Triages</span>\\s*<strong class=\"wc-queue-val\">5</strong>",
            html);
        // The head reads Updated HH:MM; nothing opens by itself.
        Assert.Contains("data-wc-refresh-outcome-label>Updated ", html, StringComparison.Ordinal);
        Assert.DoesNotContain("wc-inline-detail", html, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"status status--red\"", html, StringComparison.Ordinal);
        // The ledger's columns.
        Assert.Contains($">{OperatorLabels.WorkCentre.NextAction}</th>", html, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.WorkCentre.RecordDetail}</th>", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Each of the three reads is timed in its own allowlisted phase, and the
    /// page is the page it was.
    /// </summary>
    [Fact]
    public async Task TheThreeSectionReadsEmitTheirOwnPhasesAndThePageStillRenders()
    {
        var phases = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == Pegasus.Core.Documents.DocumentReadTelemetry.ActivitySourceName,
            Sample = static (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = activity => phases.Add(activity.DisplayName)
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        var snapshot = new FakeSnapshot
        {
            Items = [Item(NeedsAttentionKind.ReviewCase, "QDOS26004", NeedsAttentionPriority.Normal, Now.AddDays(1))],
            TodayCount = 1
        };
        using var host = Host(snapshot);
        using var client = Client(host);

        var html = await GetOkAsync(client, "/");

        Assert.Contains("QDOS26004", html, StringComparison.Ordinal);
        foreach (var phase in new[] { "web.workcentre.attention", "web.workcentre.newcases", "web.workcentre.systemactions", "web.workcentre.aijobs", "web.workcentre.activity" })
        {
            Assert.True(Pegasus.Core.Documents.DocumentReadTelemetry.IsAllowedPhase(phase), phase);
            Assert.Contains(phase, phases);
        }
    }

    [Fact]
    public async Task AnEmptyOfficeSaysNoWorkToShowAndAnEmptyMineKeepsTheSwitch()
    {
        using var host = Host(new FakeSnapshot());
        using var client = Client(host);

        var office = await GetOkAsync(client, "/");
        Assert.Contains(OperatorLabels.WorkCentre.NoWorkToShow, office, StringComparison.Ordinal);
        Assert.Contains("class=\"panel wc-ledger\" hidden=\"hidden\"", office, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"wc-tab-attention\"", office, StringComparison.Ordinal);

        // Mine keeps its section, so Office stays one click away.
        var mine = await GetOkAsync(client, "/?scope=mine");
        Assert.DoesNotContain(OperatorLabels.WorkCentre.NoWorkToShow, mine, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WorkCentre.NothingNeedsAttention, mine, StringComparison.Ordinal);
        Assert.Contains("data-wc-scope-link=\"office\"", mine, StringComparison.Ordinal);
        Assert.Contains("Page 1 of 1 &#xB7; earliest due first", mine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OfficeIsTheDefaultForAUserAndMineIsSentWhenChosen()
    {
        var snapshot = new FakeSnapshot
        {
            Items = [Item(NeedsAttentionKind.ReviewCase, "QDOS26003", NeedsAttentionPriority.Normal, Now.AddDays(3))],
            LaterCount = 1
        };
        using var host = Host(snapshot);
        using var client = Client(host, StaffRoleNames.User);

        var office = await GetOkAsync(client, "/");
        Assert.Equal(NeedsAttentionScope.Office, Assert.Single(snapshot.Queries).Scope);
        Assert.Contains("data-wc-scope=\"office\"", office, StringComparison.Ordinal);
        Assert.Contains("data-wc-scope-named=\"false\"", office, StringComparison.Ordinal);
        Assert.Contains("data-wc-scope-link=\"mine\"", office, StringComparison.Ordinal);

        snapshot.Queries.Clear();
        var mine = await GetOkAsync(client, "/?scope=mine");
        Assert.Equal(NeedsAttentionScope.Mine, Assert.Single(snapshot.Queries).Scope);
        Assert.Contains("data-wc-scope=\"mine\"", mine, StringComparison.Ordinal);
        Assert.Contains("data-wc-scope-named=\"true\"", mine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheKindFilterAndFindAreSentAndChipsCountTheWholeScope()
    {
        var snapshot = new FakeSnapshot
        {
            UnfilteredKindCounts = new Dictionary<NeedsAttentionKind, int>
            {
                [NeedsAttentionKind.HeldDecision] = 3,
                [NeedsAttentionKind.Triage] = 5
            }
        };
        using var host = Host(snapshot);
        using var client = Client(host);

        var html = await GetOkAsync(client, "/?kind=held&kind=triage&q=+QDOS26+");

        // One read: Core counts the chips over the scope before the kind filter
        // and applies the term before paging.
        var filtered = Assert.Single(snapshot.Queries);
        Assert.Equal([NeedsAttentionKind.HeldDecision, NeedsAttentionKind.Triage], filtered.Kinds!.ToArray());
        Assert.Equal("QDOS26", filtered.Search);
        Assert.Matches("data-wc-kind=\"held\">Held<span class=\"n\">3</span>", html);
        Assert.Matches("data-wc-kind=\"triage\">Triage<span class=\"n\">5</span>", html);
        Assert.Contains("class=\"chip on\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"q\" value=\"QDOS26\"", html, StringComparison.Ordinal);
        // Clear filters drops both the kinds and the term; the chip links keep the term.
        Assert.Contains($"href=\"/?scope=office&amp;tab=attention\" data-wc-clear>{OperatorLabels.WorkCentre.ClearFilters}</a>", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/?scope=office&amp;kind=triage&amp;q=QDOS26&amp;tab=attention\"", html, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WorkCentre.NoMatches, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PagingReadsPageOfNAndLinksTheNeighbours()
    {
        var snapshot = new FakeSnapshot
        {
            Items = Enumerable.Range(0, 50)
                .Select(index => Item(NeedsAttentionKind.ReviewCase, $"QDOS2{index:D4}", NeedsAttentionPriority.Normal, Now.AddDays(20)))
                .ToArray(),
            TotalCountOverride = 120,
            LaterCount = 120
        };
        using var host = Host(snapshot);
        using var client = Client(host);

        var html = await GetOkAsync(client, "/?page=2&tab=attention");

        Assert.Equal(2, snapshot.Queries[0].Page);
        Assert.Contains("Page 2 of 3 &#xB7; earliest due first", html, StringComparison.Ordinal);
        Assert.Contains($"href=\"/?scope=office&amp;tab=attention\">{OperatorLabels.WorkCentre.Previous}</a>", html, StringComparison.Ordinal);
        Assert.Contains($"href=\"/?scope=office&amp;page=3&amp;tab=attention\">{OperatorLabels.WorkCentre.Next}</a>", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// An Unassigned open query on a Report sent Case is a Query row on Office,
    /// with Open query and Take. One assigned to the viewer is on Mine, without Take.
    /// </summary>
    [Fact]
    public async Task AnUnassignedQueryIsTakenFromOfficeAndAViewersQueryIsOnMine()
    {
        var caseId = Guid.NewGuid();
        var queryId = Guid.NewGuid();
        var viewer = Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId;
        var unassigned = QueryItem(queryId, caseId, owner: null);
        var assigned = QueryItem(Guid.NewGuid(), Guid.NewGuid(), owner: viewer);

        using (var office = Host(new FakeSnapshot { Items = [unassigned], LaterCount = 1 }))
        using (var client = Client(office))
        {
            var html = await GetOkAsync(client, "/?scope=office");
            var row = Regex.Match(html, $"<tr id=\"wc-row-{queryId:D}\".*?</tr>", RegexOptions.Singleline).Value;
            Assert.Contains("data-wc-row-kind=\"query\"", row, StringComparison.Ordinal);
            Assert.Contains($"href=\"/Cases/{caseId:D}?section=queries\"", row, StringComparison.Ordinal);
            Assert.Contains($">{OperatorLabels.WorkCentre.OpenQuery}</span>", row, StringComparison.Ordinal);
            var take = Regex.Match(row, "<form[^>]*data-wc-take[^>]*>.*?</form>", RegexOptions.Singleline).Value;
            Assert.Contains("action=\"/?handler=TakeQuery\"", take, StringComparison.Ordinal);
            Assert.Contains($"name=\"queryId\" value=\"{queryId}\"", take, StringComparison.Ordinal);
        }

        using (var mine = Host(new FakeSnapshot { Items = [assigned], LaterCount = 1 }))
        using (var client = Client(mine))
        {
            var html = await GetOkAsync(client, "/?scope=mine");
            var row = Regex.Match(html, $"<tr id=\"wc-row-{assigned.Id:D}\".*?</tr>", RegexOptions.Singleline).Value;
            Assert.Contains("data-wc-row-kind=\"query\"", row, StringComparison.Ordinal);
            Assert.Contains($">{OperatorLabels.WorkCentre.OpenQuery}</span>", row, StringComparison.Ordinal);
            Assert.DoesNotContain("handler=TakeQuery", row, StringComparison.Ordinal);
            Assert.DoesNotContain("data-wc-take", row, StringComparison.Ordinal);
        }
    }

    private static NeedsAttentionItem QueryItem(Guid queryId, Guid caseId, Guid? owner) =>
        new(
            NeedsAttentionKind.Query,
            queryId,
            "QDOS26010",
            "When is the supplementary due?",
            "QDOS",
            nameof(NeedsAttentionKind.Query),
            NeedsAttentionPriority.Normal,
            Owner: owner is null ? NeedsAttentionPolicy.UnassignedOwner : "alex",
            Due: null,
            LastOutcome: null,
            Source: null,
            Attempts: null,
            Received: Now.AddHours(-2))
        {
            OwnerStaffId = owner,
            Route = $"/Cases/{caseId:D}?section=queries",
            RecordRoute = $"/Cases/{caseId:D}"
        };

    /// <summary>
    /// #1213 (v41 W8, signed off 19 October 2026): an Unassigned row carries
    /// Take, a small primary button, beside Assign Engineer, and so does its
    /// open row. Take posts the existing Assign Engineer handler with the
    /// signed-in person's staff id; there is still no Assign to me.
    /// </summary>
    [Fact]
    public async Task AnUnassignedRowAndItsOpenRowCarryTakeBesideAssignEngineer()
    {
        var unassigned = Item(NeedsAttentionKind.UnassignedEngineer, "QDOS26005", NeedsAttentionPriority.Today, Now.AddHours(3)) with
        {
            Route = "/Cases/00000000-0000-0000-0000-000000000005?section=assign",
            RecordRoute = "/Cases/00000000-0000-0000-0000-000000000005"
        };
        using var host = Host(new FakeSnapshot { Items = [unassigned], TodayCount = 1 });
        using var client = Client(host);

        var closed = await GetOkAsync(client, "/");
        Assert.Contains($"href=\"/?scope=office&amp;selected={unassigned.Id:D}&amp;tab=attention\"", closed, StringComparison.Ordinal);
        // The reference opens the Case.
        Assert.Contains("<a href=\"/Cases/00000000-0000-0000-0000-000000000005\">QDOS26005</a>", closed, StringComparison.Ordinal);
        Assert.DoesNotContain("wc-inline-detail", closed, StringComparison.Ordinal);
        var take = Regex.Match(closed, "<form[^>]*data-wc-take[^>]*>.*?</form>", RegexOptions.Singleline).Value;
        Assert.Contains("action=\"/?handler=AssignEngineer\"", take, StringComparison.Ordinal);
        Assert.Contains($"name=\"caseId\" value=\"{unassigned.Id}\"", take, StringComparison.Ordinal);
        Assert.Contains(
            $"name=\"engineerId\" value=\"{Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId}\"",
            take,
            StringComparison.Ordinal);
        Assert.Contains("name=\"__RequestVerificationToken\"", take, StringComparison.Ordinal);
        Assert.Matches($"class=\"btn btn--primary btn--small\"[^>]*>{OperatorLabels.WorkCentre.Take}</button>", take);
        Assert.Matches(
            $"(?s)<div class=\"wc-row-actions\">\\s*<a class=\"btn[^\"]*\"[^>]*data-wc-dialog=\"wc-assign-dialog\">.*?{OperatorLabels.WorkCentre.AssignEngineer}.*?data-wc-take",
            closed);

        var html = await GetOkAsync(client, $"/?selected={unassigned.Id:D}");

        // The open row: its chip reads amber Due today, a second click closes it.
        Assert.Contains($"data-wc-row=\"{unassigned.Id}\" data-wc-row-kind=\"unassigned\" data-wc-record=\"{unassigned.Id}\" aria-selected=\"true\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/?scope=office&amp;tab=attention\"\n", html.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains($"aria-expanded=\"true\" aria-controls=\"wc-detail-{unassigned.Id:D}\"", html, StringComparison.Ordinal);
        Assert.Contains($"id=\"wc-detail-{unassigned.Id}\"", html, StringComparison.Ordinal);
        // The chip's tone follows the fixture's due group; its words follow the host clock.
        Assert.Contains("class=\"status status--amber\">", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Vehicle</dt>", html, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WorkCentre.AssignEngineer, html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=AssignToMe", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Assign to me", html, StringComparison.Ordinal);
        // The row's Take and the open row's beside its Assign Engineer.
        Assert.Equal(2, Regex.Count(html, "data-wc-take"));
        var openRowActions = Regex.Match(html, "data-wc-actions>(.*?)</div>", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("data-wc-take", openRowActions, StringComparison.Ordinal);
    }

    /// <summary>
    /// Row actions are quiet buttons; only the opened row's own action stays
    /// dark, so the table is no longer a column of black buttons (v41 W5,
    /// signed off 19 October 2026).
    /// </summary>
    [Fact]
    public async Task RowActionsAreQuietAndOnlyTheOpenedRowsActionStaysDark()
    {
        var review = Item(NeedsAttentionKind.ReviewCase, "QDOS26008", NeedsAttentionPriority.Today, Now.AddHours(3));
        var held = Item(NeedsAttentionKind.HeldDecision, "QDOS26009", NeedsAttentionPriority.Normal, Now.AddDays(4));
        using var host = Host(new FakeSnapshot { Items = [review, held], TodayCount = 1, LaterCount = 1 });
        using var client = Client(host);

        var html = await GetOkAsync(client, $"/?selected={review.Id:D}");

        var cells = Regex.Matches(html, "<td class=\"wc-col-action\">(.*?)</td>", RegexOptions.Singleline)
            .Select(match => match.Groups[1].Value)
            .ToArray();
        Assert.Equal(2, cells.Length);
        Assert.All(cells, cell => Assert.Matches("<a class=\"btn btn--small\" href=", cell));
        var openRowActions = Regex.Match(html, "data-wc-actions>(.*?)</div>", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("class=\"btn btn--dark\"", openRowActions, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1213 (v41 W8): Mine lists a With Engineer row, its kind chip and bold
    /// line reading With Engineer, its action Open Case, its Due No due date
    /// when the Case has none; its kind chip sits beside Unassigned on Mine.
    /// </summary>
    [Fact]
    public async Task MineListsAWithEngineerRowThatOpensTheCase()
    {
        var caseId = Guid.NewGuid();
        var withEngineer = new NeedsAttentionItem(
            NeedsAttentionKind.WithEngineer,
            caseId,
            "QDOS26007",
            "Ford Focus AB12CDE",
            "QDOS",
            "ReportPreparation",
            NeedsAttentionPriority.Normal,
            Owner: "alex",
            Due: null,
            LastOutcome: null,
            Source: null,
            Attempts: null,
            Received: Now.AddDays(-2))
        {
            OwnerStaffId = Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId,
            Route = $"/Cases/{caseId:D}",
            RecordRoute = $"/Cases/{caseId:D}"
        };
        using var host = Host(new FakeSnapshot { Items = [withEngineer], LaterCount = 1 });
        using var client = Client(host);

        var mine = await GetOkAsync(client, "/?scope=mine");

        var row = Regex.Match(mine, $"<tr id=\"wc-row-{caseId:D}\".*?</tr>", RegexOptions.Singleline).Value;
        Assert.Contains("data-wc-row-kind=\"with-engineer\"", row, StringComparison.Ordinal);
        Assert.Contains($"<small>{OperatorLabels.WorkCentre.WithEngineer}</small>", row, StringComparison.Ordinal);
        Assert.Contains($"<span>{OperatorLabels.WorkCentre.OpenCase}</span>", row, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/{caseId:D}\"", row, StringComparison.Ordinal);
        Assert.Contains("No due date", row, StringComparison.Ordinal);
        Assert.Matches(
            $"data-wc-kind=\"unassigned\">Unassigned<span class=\"n\">0</span></a>\\s*<a[^>]*data-wc-kind=\"with-engineer\">{OperatorLabels.WorkCentre.WithEngineer}<span class=\"n\">1</span>",
            mine);
        Assert.DoesNotContain("data-wc-kind=\"with-engineer\"", await GetOkAsync(client, "/"), StringComparison.Ordinal);
    }

    /// <summary>
    /// #1213 (v41 W8): the Work Centre's Assign Engineer list keeps its empty
    /// first option and required, puts the signed-in person first as "Name
    /// (you)", then the others, then Unassigned.
    /// </summary>
    [Fact]
    public async Task TheAssignEngineerListPutsTheSignedInPersonFirstAndOffersUnassigned()
    {
        var store = new CaseWebTestSupport.RecordingCaseDetailsStore();
        var viewer = Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId;
        var colleague = Guid.NewGuid();
        var unassigned = Item(NeedsAttentionKind.UnassignedEngineer, "QDOS3100043", NeedsAttentionPriority.Today, Now.AddHours(3)) with
        {
            Id = store.CaseId,
            Route = $"/Cases/{store.CaseId:D}?section=assign"
        };
        var roster = new RosterStaffAccounts(
        [
            new StaffAccountSummary(colleague, "colleague", true, false, StaffRole.Engineer),
            new StaffAccountSummary(viewer, "alex", true, false, StaffRole.Administrator)
        ]);
        using var host = Host(
            new FakeSnapshot { Items = [unassigned], TodayCount = 1 },
            caseHeader: store,
            configure: services =>
            {
                services.RemoveAll<IStaffAccountQueries>();
                services.AddSingleton<IStaffAccountQueries>(roster);
            });
        using var client = Client(host);

        var html = await GetOkAsync(client, $"/?selected={store.CaseId:D}&assign=true");

        var select = Regex.Match(html, "<select id=\"wc-assign-engineer\" name=\"engineerId\" required[^>]*>(.*?)</select>", RegexOptions.Singleline);
        Assert.True(select.Success, "The Assign Engineer list is not rendered required.");
        Assert.Equal(
            [
                ("", OperatorLabels.WorkCentre.ChooseEngineer),
                (viewer.ToString("D"), OperatorLabels.Triage.You("alex")),
                (colleague.ToString("D"), "colleague"),
                (AssignEngineerChoice.UnassignedValue, OperatorLabels.CaseWorkspace.Unassigned)
            ],
            Regex.Matches(select.Groups[1].Value, "<option value=\"(?<value>[^\"]*)\">(?<label>[^<]*)</option>")
                .Select(option => (option.Groups["value"].Value, WebUtility.HtmlDecode(option.Groups["label"].Value)))
                .ToArray());
    }

    /// <summary>
    /// Take and Unassigned post the one Assign Engineer handler (#1213): the
    /// Engineer is read through the shared nullable parse, the reason is
    /// left to Core, and a value that names neither is refused unassigned.
    /// </summary>
    [Fact]
    public async Task TakeAndUnassignedPostTheAssignEngineerHandlerWithNoReason()
    {
        var store = new CaseWebTestSupport.RecordingCaseDetailsStore { State = Pegasus.Core.Workflow.CaseLifecycleState.Review };
        var viewer = Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId;
        using var host = Host(
            new FakeSnapshot(),
            configure: services =>
            {
                CaseWebTestSupport.Substitute<IGetCaseEditBasis>(services, store);
                CaseWebTestSupport.Substitute<Pegasus.Core.Workflow.ILeaseCaseForEdit>(services, store);
                CaseWebTestSupport.Substitute<Pegasus.Core.Workflow.IAssignCaseEngineer>(services, store);
            });
        using var client = Client(host);
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);

        async Task<HttpResponseMessage> PostAsync(string engineerId, string operationKey) =>
            await client.PostAsync("/?handler=AssignEngineer", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["caseId"] = store.CaseId.ToString("D"),
                ["engineerId"] = engineerId,
                ["operationKey"] = operationKey,
                ["returnUrl"] = "/?scope=office",
                ["__RequestVerificationToken"] = token
            }));

        using var taken = await PostAsync(viewer.ToString("D"), "take-from-the-row");
        using var handed = await PostAsync(AssignEngineerChoice.UnassignedValue, "hand-to-unassigned");
        using var refused = await PostAsync(string.Empty, "hand-to-nobody");

        Assert.All(new[] { taken, handed, refused }, response =>
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode));
        Assert.Equal(
            [("take-from-the-row", (Guid?)viewer), ("hand-to-unassigned", null)],
            store.EngineerAssignments.Select(request => (request.OperationKey, request.EngineerId)).ToArray());
        Assert.All(store.EngineerAssignments, request => Assert.Equal(string.Empty, request.Reason));
        // Each post claimed a lease and released it after the assignment,
        // whatever the assignment answered.
        Assert.Equal(3, store.LeaseReleases.Count);
    }

    /// <summary>
    /// An Open tasks row (operator, 6 October 2026) names the Case's first open
    /// task and how many more, has no due date, and opens the Case at Tasks.
    /// </summary>
    [Fact]
    public async Task AnOpenTasksRowNamesItsFirstTaskAndOpensTheCaseAtTasks()
    {
        var caseId = Guid.NewGuid();
        var tasks = new NeedsAttentionItem(
            NeedsAttentionKind.OpenTasks,
            caseId,
            "QDOS26006",
            "Ford Focus AB12CDE",
            "QDOS",
            "Chase the payment",
            NeedsAttentionPriority.Normal,
            Owner: NeedsAttentionPolicy.UnassignedOwner,
            Due: null,
            LastOutcome: null,
            Source: null,
            Attempts: null,
            Received: Now.AddDays(-1))
        {
            MoreCount = 2,
            Route = $"/Cases/{caseId:D}?dialog=tasks"
        };
        using var host = Host(new FakeSnapshot { Items = [tasks], LaterCount = 1 });
        using var client = Client(host);

        var html = await GetOkAsync(client, $"/?selected={caseId:D}");

        Assert.Contains($"data-wc-row=\"{caseId}\" data-wc-row-kind=\"tasks\"", html, StringComparison.Ordinal);
        Assert.Contains(HtmlEncoder.Default.Encode("Chase the payment (+2 more)"), html, StringComparison.Ordinal);
        Assert.Contains("<small>Tasks</small>", html, StringComparison.Ordinal);
        Assert.Matches("data-wc-kind=\"tasks\">Tasks<span class=\"n\">1</span>", html);
        Assert.Contains("No due date", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Vehicle</dt>", html, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/{caseId:D}?dialog=tasks\"", html, StringComparison.Ordinal);
        Assert.Contains("<span>Open tasks</span>", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// assign=true reopens the Assign Engineer dialog for the selected Unassigned
    /// Engineer row. Its facts come from the Case header (one bounded read), and
    /// a page without assign=true renders the same dialog shut.
    /// </summary>
    [Fact]
    public async Task AssignTrueOpensTheAssignmentDialogFromTheCaseHeader()
    {
        var store = new CaseWebTestSupport.RecordingCaseDetailsStore();
        var unassigned = Item(NeedsAttentionKind.UnassignedEngineer, "QDOS3100042", NeedsAttentionPriority.Today, Now.AddHours(3)) with
        {
            Id = store.CaseId,
            Route = $"/Cases/{store.CaseId:D}?section=assign"
        };
        using var host = Host(new FakeSnapshot { Items = [unassigned], TodayCount = 1 }, caseHeader: store);
        using var client = Client(host);

        var shut = await GetOkAsync(client, $"/?selected={store.CaseId:D}");
        // Razor writes a space before the raw attribute and the attribute carries its own,
        // so the two attributes are separated by two spaces; the markup is unchanged.
        Assert.Matches("id=\"wc-assign-dialog\" class=\"dialog-backdrop\" data-dialog=\"wc-assign-dialog\"\\s+hidden>", shut);
        // The shell's own notifications dialog may open on load, so look at this dialog only.
        Assert.DoesNotMatch("data-dialog=\"wc-assign-dialog\"\\s+data-dialog-open-on-load", shut);

        var open = await GetOkAsync(client, $"/?selected={store.CaseId:D}&assign=true");
        Assert.Matches("data-dialog=\"wc-assign-dialog\"\\s+data-dialog-open-on-load=\"true\">", open);
        Assert.Contains("QDOS3100042</h2>", open, StringComparison.Ordinal);
        Assert.Contains($"name=\"caseId\" value=\"{store.CaseId}\"", open, StringComparison.Ordinal);
        Assert.Equal(2, store.HeaderReads);
    }

    [Fact]
    public async Task NewCasesShowArrivalChipsAndTheSinceYouLastLookedLine()
    {
        var lastSeen = Now.AddHours(-5);
        var feed = new FakeRecentCases
        {
            LastSeen = lastSeen,
            Rows =
            [
                new(Guid.NewGuid(), "QDOS26100", "AB12CDE", "Mr A Claimant", "QDOS", Now.AddHours(-1), CaseArrival.PrincipalApi),
                new(Guid.NewGuid(), "QDOS26101", "CD34EFG", "Ms B Claimant", "QDOS", Now.AddHours(-2), CaseArrival.Automation),
                new(Guid.NewGuid(), "PCH26102", "EF56GHJ", "Mr C Claimant", "PCH", Now.AddDays(-2), CaseArrival.Email)
            ]
        };
        using var host = Host(new FakeSnapshot(), feed);
        using var client = Client(host);

        var html = await GetOkAsync(client, "/?tab=new-cases");

        Assert.True(feed.Calls.Single().MarkSeen, "The first page of an open marks the look.");
        // The section has its tab, with its count, and is the one shown.
        Assert.Matches("data-wc-tab-link=\"new-cases\"\\s+aria-selected=\"true\"", html);
        Assert.Contains("New cases<span class=\"tab-count\">3</span>", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-outcome=\"current\" data-wc-tab=\"new-cases\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-arrival>Principal API</span>", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-arrival>Automation</span>", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-arrival>E-mail</span>", html, StringComparison.Ordinal);
        // The tab lists new Cases only; what automation does to a Case is its history.
        Assert.DoesNotContain("Changed by automation", html, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(html, "data-wc-divider"));
        Assert.True(
            html.IndexOf("QDOS26101", StringComparison.Ordinal) < html.IndexOf("data-wc-divider", StringComparison.Ordinal)
                && html.IndexOf("data-wc-divider", StringComparison.Ordinal) < html.IndexOf("PCH26102", StringComparison.Ordinal),
            "The line falls between what is new since the last look and what is not.");
        Assert.Contains("Last 7 days &#xB7; 3 rows", html, StringComparison.Ordinal);

        // A refresh does not move the person's last look.
        feed.Calls.Clear();
        _ = await GetOkAsync(client, $"/?refresh=true&since={Uri.EscapeDataString(lastSeen.ToString("O"))}");
        Assert.False(feed.Calls.Single().MarkSeen);
    }

    [Fact]
    public async Task EmptySectionsHaveNoTabAndAnUnavailableOneKeepsItsTabWithADash()
    {
        var snapshot = new FakeSnapshot
        {
            Items = [Item(NeedsAttentionKind.ReviewCase, "QDOS26150", NeedsAttentionPriority.Today, Now.AddHours(2))],
            TodayCount = 1
        };
        using var host = Host(snapshot, jobs: new FakeAiJobs { Throw = true });
        using var client = Client(host);

        var html = await GetOkAsync(client, "/?tab=new-cases");

        // No New cases: no tab, and the named tab falls back to the first shown.
        Assert.DoesNotContain("data-wc-tab-link=\"new-cases\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-outcome=\"partial\" data-wc-tab=\"ai-actions\"", html, StringComparison.Ordinal);
        // AI actions could not be read: the tab stays with a dash and the section says so.
        Assert.Contains($"{OperatorLabels.WorkCentre.AiActions}<span class=\"tab-count\">&#x2014;</span>", html, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WorkCentre.AiActionsUnavailable, html, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.WorkCentre.NoWorkToShow, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshHandlerReturnsOnlyTheWorkCentreBodyAndRetainsRefreshState()
    {
        var lastSeen = Now.AddHours(-2);
        var selected = Item(NeedsAttentionKind.ReviewCase, "QDOS26150", NeedsAttentionPriority.Today, Now.AddHours(2));
        var snapshot = new FakeSnapshot { Items = [selected], TodayCount = 1, TotalCountOverride = 100 };
        var feed = new FakeRecentCases
        {
            LastSeen = lastSeen,
            Rows = [new(Guid.NewGuid(), "QDOS26100", "AB12CDE", "Mr A Claimant", "QDOS", Now.AddHours(-1), CaseArrival.Manual)]
        };
        using var host = Host(snapshot, feed);
        using var client = Client(host);

        using var response = await client.GetAsync(
            $"/?handler=Refresh&scope=mine&kind=review&q=QDOS&tab=new-cases&selected={selected.Id:D}&page=2&newPage=3&refresh=true&since={Uri.EscapeDataString(lastSeen.ToString("O"))}");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("data-work-centre", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<html", html, StringComparison.OrdinalIgnoreCase);
        var query = Assert.Single(snapshot.Queries);
        Assert.Equal(NeedsAttentionScope.Mine, query.Scope);
        Assert.Equal("QDOS", query.Search);
        Assert.Equal((3, false), Assert.Single(feed.Calls));
        Assert.Contains("name=\"refresh\" value=\"true\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"q\" value=\"QDOS\" data-refresh-field", html, StringComparison.Ordinal);
        Assert.Contains("name=\"tab\" value=\"new-cases\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"newPage\" value=\"3\"", html, StringComparison.Ordinal);
        Assert.Contains($"name=\"since\" value=\"{HtmlEncoder.Default.Encode($"{lastSeen:O}")}\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshHandlerMarksOnlyTheFailedSectionsUnavailable()
    {
        using var host = Host(new FakeSnapshot { Throw = true });
        using var client = Client(host);

        var html = await GetOkAsync(client, "/?handler=Refresh&refresh=true");

        Assert.Contains("data-wc-refresh-outcome=\"partial\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-section=\"metrics\" data-wc-refresh-state=\"unavailable\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-section=\"attention\" data-wc-refresh-state=\"unavailable\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-section=\"new-cases\" data-wc-refresh-state=\"current\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-section=\"ai-actions\" data-wc-refresh-state=\"current\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshHandlerMarksTheWholeFragmentFailedWhenEverySectionReadFails()
    {
        using var host = Host(
            new FakeSnapshot { Throw = true },
            new FakeRecentCases { Throw = true },
            new FakeAiJobs { Throw = true },
            activity: new FakeActivity { Throw = true },
            systemActions: new FakeSystemActions { Throw = true });
        using var client = Client(host);

        var html = await GetOkAsync(client, "/?handler=Refresh&refresh=true");

        Assert.Contains("data-wc-refresh-outcome=\"failed\"", html, StringComparison.Ordinal);
        Assert.Contains(">Refresh unavailable</span>", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-section=\"metrics\" data-wc-refresh-state=\"unavailable\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-section=\"activity\" data-wc-refresh-state=\"unavailable\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-section=\"attention\" data-wc-refresh-state=\"unavailable\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-section=\"new-cases\" data-wc-refresh-state=\"unavailable\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-section=\"ai-actions\" data-wc-refresh-state=\"unavailable\"", html, StringComparison.Ordinal);
        // Every failed section keeps its tab, with a dash.
        Assert.Equal(4, Regex.Count(html, "<span class=\"tab-count\">&#x2014;</span>"));
    }

    [Fact]
    public async Task AiJobsListDraftReadyTakenQueuedAndFailedWithPerKindActions()
    {
        var caseId = Guid.NewGuid();
        var estimate = Job(AiJobKind.Estimate, AiJobState.DraftReady, "QDOS26200", caseId);
        var query = Job(AiJobKind.QueryResponse, AiJobState.DraftReady, "QDOS26201", Guid.NewGuid());
        var taken = Job(AiJobKind.Estimate, AiJobState.Taken, "QDOS26202", Guid.NewGuid()) with { LeaseExpiresAtUtc = Now.AddMinutes(30) };
        var failed = Job(AiJobKind.Estimate, AiJobState.Failed, "QDOS26203", caseId) with
        {
            ClosedAtUtc = Now.AddHours(-3),
            ClosureReason = "The client refused the job: the estimate lines could not be read"
        };
        var research = Job(AiJobKind.MarketResearch, AiJobState.DraftReady, "QDOS26204", Guid.NewGuid());
        var jobs = new FakeAiJobs { Open = [estimate, query, taken, research] };
        using var host = Host(new FakeSnapshot(), jobs: jobs);
        using var client = Client(host);
        // The window is the host clock's, not the test's: the failed job closed
        // three hours before the host's now.
        var hostNow = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        failed = failed with { ClosedAtUtc = hostNow.AddHours(-3) };
        jobs.Recent.Add(failed);

        var html = await GetOkAsync(client, "/?tab=ai-actions");

        Assert.Contains($"{OperatorLabels.WorkCentre.AiActions}<span class=\"tab-count\">4</span>", html, StringComparison.Ordinal);
        Assert.Contains("2 draft ready &#xB7; 1 failed", html, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/{caseId:D}?section=estimate\">Review AI Proposal</a>", html, StringComparison.Ordinal);
        Assert.Contains(">Reply with AI draft</a>", html, StringComparison.Ordinal);
        // Complete job belongs to a Query response, not an Estimate; it returns to this tab.
        Assert.Equal(1, Regex.Count(html, "handler=CompleteAiJob"));
        Assert.Contains("name=\"returnUrl\" value=\"/?scope=office&amp;tab=ai-actions\"", html, StringComparison.Ordinal);
        Assert.Contains("wc-col-started", html, StringComparison.Ordinal);
        Assert.Matches("Taken until \\d\\d:\\d\\d", html);
        Assert.Contains("The client refused the job: the estimate lines could not be read", html, StringComparison.Ordinal);
        Assert.Contains($"data-wc-job=\"{failed.JobId}\"", html, StringComparison.Ordinal);
        // Market research never waits for a person.
        Assert.DoesNotContain($"data-wc-job=\"{research.JobId}\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADraftReadyQueuePassCompletesByHandAndShowsNoDraftLink()
    {
        var pass = Job(AiJobKind.UnidentifiedQueuePass, AiJobState.DraftReady, "Unidentified queue", Guid.NewGuid()) with
        {
            SubjectKind = AiJobSubjectKind.Queue,
            SubjectId = null
        };
        var jobs = new FakeAiJobs { Open = [pass] };
        // A queue pass has no record to open, so its draft carries no route.
        using var host = Host(new FakeSnapshot(), jobs: jobs);
        using var client = Client(host);

        var html = await GetOkAsync(client, "/?tab=ai-actions");

        Assert.Equal(1, Regex.Count(html, "handler=CompleteAiJob"));
        var actions = Regex.Match(html, "<div class=\"wc-row-actions wc-job-actions\">(.*?)</div>", RegexOptions.Singleline);
        Assert.True(actions.Success);
        Assert.DoesNotContain("<a ", actions.Groups[1].Value, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every row ends in its own icon-only Dismiss (v32 item B): each
    /// Needs attention row whether open or not, each New cases row and each AI
    /// job; the open row repeats none. A dismissed job leaves the AI jobs tab
    /// and the only notice is its leaving.
    /// </summary>
    [Fact]
    public async Task EveryRowOffersDismissAndADismissedJobLeavesTheAiJobsTab()
    {
        var item = Item(NeedsAttentionKind.ReviewCase, "QDOS26300", NeedsAttentionPriority.Today, Now.AddHours(3));
        var newCase = new RecentCaseRow(
            Guid.NewGuid(), "QDOS26301", "AB12CDE", "Meridian Claims", "QDOS", Now.AddHours(-1), CaseArrival.Email);
        var queued = Job(AiJobKind.Estimate, AiJobState.Queued, "QDOS26302", Guid.NewGuid());
        var kept = Job(AiJobKind.Estimate, AiJobState.Queued, "QDOS26303", Guid.NewGuid());
        using var host = Host(
            new FakeSnapshot { Items = [item], TodayCount = 1 },
            new FakeRecentCases { Rows = [newCase] },
            new FakeAiJobs { Open = [queued, kept] });
        using var client = Client(host);

        var closed = await GetOkAsync(client, "/");
        Assert.Contains($"id=\"wc-row-{item.Id:D}\"", closed, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Dismiss QDOS26300\"", closed, StringComparison.Ordinal);
        Assert.Contains($"name=\"recordId\" value=\"{item.Id}\"", closed, StringComparison.Ordinal);

        var attention = await GetOkAsync(client, $"/?selected={item.Id:D}");
        Assert.Contains("data-wc-dismiss", attention, StringComparison.Ordinal);
        Assert.Contains($"name=\"recordId\" value=\"{item.Id}\"", attention, StringComparison.Ordinal);
        var openRowActions = Regex.Match(attention, "data-wc-actions>(.*?)</div>", RegexOptions.Singleline);
        Assert.True(openRowActions.Success);
        Assert.DoesNotContain("handler=Dismiss", openRowActions.Groups[1].Value, StringComparison.Ordinal);
        // A dismissal returns to the row that follows, or the list's heading.
        Assert.Contains("#wc-attention-title\"", attention, StringComparison.Ordinal);
        Assert.Contains($"name=\"recordId\" value=\"{newCase.CaseId}\"", attention, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Dismiss QDOS26301\"", attention, StringComparison.Ordinal);
        Assert.Contains($"name=\"recordId\" value=\"{queued.JobId}\"", attention, StringComparison.Ordinal);

        using var dismissed = await client.PostAsync("/?handler=Dismiss", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["recordId"] = queued.JobId.ToString("D"),
            ["returnUrl"] = "/?scope=office&tab=ai-actions",
            ["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client)
        }));
        Assert.Equal(HttpStatusCode.Redirect, dismissed.StatusCode);
        Assert.Equal("/?scope=office&tab=ai-actions", dismissed.Headers.Location?.OriginalString);

        var jobs = await GetOkAsync(client, "/?tab=ai-actions");
        Assert.DoesNotContain($"data-wc-job=\"{queued.JobId}\"", jobs, StringComparison.Ordinal);
        Assert.Contains($"data-wc-job=\"{kept.JobId}\"", jobs, StringComparison.Ordinal);
        Assert.DoesNotContain("Dismissed", jobs, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Activity panel (v32 items C to J): four figures, each today and
    /// this week, in a table under the counts, drawn even when there is no work to
    /// show, one Updated clock on the page, and a failed read that shows the
    /// notice and no figure.
    /// </summary>
    [Fact]
    public async Task TheActivityPanelShowsEveryFigureTodayAndThisWeekAndNeverAZeroWhenItCannotBeRead()
    {
        using var host = Host(new FakeSnapshot(), activity: new FakeActivity { Counts = new WorkCentreActivityCounts(new(3, 5), new(6, 17), new(3, 11), new(18, 64)) });
        using var client = Client(host);

        var html = await GetOkAsync(client, "/");

        Assert.Contains("data-wc-refresh-section=\"activity\" data-wc-refresh-state=\"current\"", html, StringComparison.Ordinal);
        foreach (var (figure, value) in new[] { ("new-cases-today", "3"), ("sent-today", "6"), ("reports-today", "3"), ("emails-today", "18") })
        {
            Assert.Contains($"data-figure=\"{figure}\">{value}</strong>", html, StringComparison.Ordinal);
        }
        foreach (var (figure, value) in new[] { ("new-cases-week", 5), ("sent-week", 17), ("reports-week", 11), ("emails-week", 64) })
        {
            Assert.Contains($"data-figure=\"{figure}\">{OperatorLabels.WorkCentre.ThisWeekCount(value)}</small>", html, StringComparison.Ordinal);
        }

        // Nothing else was read, so the page says so and still draws the figures (item O).
        Assert.Contains("data-wc-nothing", html, StringComparison.Ordinal);
        // One clock (item J): the head's, and no per-section one.
        Assert.Equal(1, Regex.Count(html, ">Updated \\d\\d:\\d\\d<"));
        Assert.DoesNotContain("wc-freshness", html, StringComparison.Ordinal);

        using var failing = Host(new FakeSnapshot(), activity: new FakeActivity { Throw = true });
        using var failingClient = Client(failing);
        var unavailable = await GetOkAsync(failingClient, "/");
        Assert.Contains(OperatorLabels.WorkCentre.ActivityUnavailable, unavailable, StringComparison.Ordinal);
        Assert.DoesNotContain("data-figure=\"sent-today\"", unavailable, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-section=\"activity\" data-wc-refresh-state=\"unavailable\"", unavailable, StringComparison.Ordinal);
        Assert.Contains("data-wc-refresh-outcome=\"partial\"", unavailable, StringComparison.Ordinal);
    }

    /// <summary>A Taken job's note reads "Taken until HH:MM" (v32 item K) in the AI jobs table.</summary>
    [Fact]
    public async Task ATakenJobReadsTakenUntilInTheJobsTable()
    {
        var taken = Job(AiJobKind.QueryResponse, AiJobState.Taken, "QDOS26310", Guid.NewGuid()) with { LeaseExpiresAtUtc = Now.AddMinutes(15) };
        using var host = Host(new FakeSnapshot(), jobs: new FakeAiJobs { Open = [taken] });
        using var client = Client(host);

        var html = await GetOkAsync(client, "/?tab=ai-actions");

        Assert.Contains("wc-jobs-table", html, StringComparison.Ordinal);
        Assert.Matches("Taken until \\d\\d:\\d\\d", html);
        Assert.DoesNotContain("Lease expires", html, StringComparison.Ordinal);
        Assert.Contains($"id=\"wc-job-{taken.JobId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Dismiss QDOS26310\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedLiveReadIsStatedAndRendersNoZeroMetrics()
    {
        using var host = Host(new FakeSnapshot { Throw = true });
        using var client = Client(host);

        var html = await GetOkAsync(client, "/");

        Assert.Contains(OperatorLabels.WorkCentre.Unavailable, html, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"wc-queue-cell", html, StringComparison.Ordinal);
        Assert.Contains("Needs attention<span class=\"tab-count\">&#x2014;</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(InvalidOperationException), html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheUtilityBarShowsNewCaseWithNoExtraCreateCaseHeaderButton()
    {
        using var host = Host(new FakeSnapshot());
        using var client = Client(host);

        var workCentreHtml = await GetOkAsync(client, "/");
        Assert.Equal(1, Regex.Count(workCentreHtml, ">New case</span>"));
        Assert.DoesNotContain(">Create Case</span>", workCentreHtml, StringComparison.Ordinal);

        var searchHtml = await GetOkAsync(client, "/Search");
        Assert.Equal(1, Regex.Count(searchHtml, ">New case</span>"));
        Assert.DoesNotContain(">Create Case</span>", searchHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBrandAndWorkCentreNavLinksRenderUnscopedFromTheServer()
    {
        using var host = Host(new FakeSnapshot());
        using var client = Client(host, StaffRoleNames.User);

        var html = await GetOkAsync(client, "/");

        // A saved Mine scope is added in the browser by site.js, never rendered.
        Assert.Matches("<a class=\"brand\"[^>]*href=\"/\"[^>]*>", html);
        Assert.Matches("<a class=\"nav-link\"[^>]*href=\"/\"[^>]*>", html);
    }

    private static NeedsAttentionItem Item(
        NeedsAttentionKind kind,
        string reference,
        NeedsAttentionPriority priority,
        DateTimeOffset due) =>
        new(
            kind,
            Guid.NewGuid(),
            reference,
            "Ford Focus AB12CDE",
            "QDOS",
            kind.ToString(),
            priority,
            Owner: NeedsAttentionPolicy.NoPersonOwner,
            due,
            LastOutcome: null,
            Source: null,
            Attempts: null,
            Received: Now.AddDays(-3))
        {
            Route = "/Cases"
        };

    private static AiJobRecord Job(AiJobKind kind, AiJobState state, string reference, Guid subjectId) =>
        new(
            Guid.NewGuid(),
            kind,
            AiJobSubjectKind.Case,
            subjectId,
            reference,
            "front bumper replacement",
            null,
            null,
            state,
            ActorKind.Staff,
            Guid.NewGuid().ToString("D"),
            Now.AddHours(-6),
            Now.AddDays(3),
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            1);

    private static WebApplicationFactory<Program> Host(
        FakeSnapshot snapshot,
        FakeRecentCases? feed = null,
        FakeAiJobs? jobs = null,
        IGetCaseHeader? caseHeader = null,
        FakeActivity? activity = null,
        FakeSystemActions? systemActions = null,
        Action<IServiceCollection>? configure = null) =>
        new IntakeWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGetOperationsSnapshot>();
                services.AddSingleton<IGetOperationsSnapshot>(snapshot);
                services.RemoveAll<IListRecentCases>();
                services.AddSingleton<IListRecentCases>(feed ?? new FakeRecentCases());
                services.RemoveAll<IListSystemActions>();
                services.AddSingleton<IListSystemActions>(systemActions ?? new FakeSystemActions());
                services.RemoveAll<IAiJobQueries>();
                services.AddSingleton<IAiJobQueries>(jobs ?? new FakeAiJobs());
                services.RemoveAll<IGetWorkCentreActivity>();
                services.AddSingleton<IGetWorkCentreActivity>(activity ?? new FakeActivity());
                if (caseHeader is not null)
                {
                    services.RemoveAll<IGetCaseHeader>();
                    services.AddSingleton(caseHeader);
                }

                configure?.Invoke(services);
            }));

    /// <summary>The roster the Assign Engineer list reads, in the store's own order.</summary>
    private sealed class RosterStaffAccounts(StaffAccountSummary[] accounts) : IStaffAccountQueries
    {
        public Task<StaffAccountQuerySlice> ListAsync(int offset, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(new StaffAccountQuerySlice([.. accounts.Skip(offset).Take(limit)], false));

        public Task<StaffAccountSummary?> GetAsync(Guid staffId, CancellationToken cancellationToken) =>
            Task.FromResult(accounts.FirstOrDefault(account => account.Id == staffId));

        public Task<IReadOnlyList<StaffAccountSummary>> GetManyAsync(
            IReadOnlyCollection<Guid> staffIds,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StaffAccountSummary>>([.. accounts.Where(account => staffIds.Contains(account.Id))]);

        public Task<IReadOnlyList<SignOffEngineerProfile>> ListSignOffEngineersAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SignOffEngineerProfile>>([]);

        public Task<SignOffSignature?> GetSignOffSignatureAsync(Guid staffId, CancellationToken cancellationToken) =>
            Task.FromResult<SignOffSignature?>(null);
    }

    private static HttpClient Client(WebApplicationFactory<Program> host, string? role = null)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost:7139")
        });
        if (role is not null)
        {
            client.DefaultRequestHeaders.Add("X-Test-Roles", role);
        }

        return client;
    }

    private static async Task<string> GetOkAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return html;
    }

    private sealed class FakeActivity : IGetWorkCentreActivity
    {
        public WorkCentreActivityCounts Counts { get; init; } = new(new(0, 0), new(0, 0), new(0, 0), new(0, 0));

        public bool Throw { get; init; }

        public Task<WorkCentreActivityCounts> ExecuteAsync(ActionActor actor, DateTimeOffset asOfUtc, CancellationToken cancellationToken)
        {
            if (Throw)
            {
                throw new InvalidOperationException("activity failed");
            }

            return Task.FromResult(Counts);
        }
    }

    private sealed class FakeSnapshot : IGetOperationsSnapshot
    {
        public List<NeedsAttentionQuery> Queries { get; } = [];

        public NeedsAttentionItem[] Items { get; init; } = [];

        public int OverdueCount { get; init; }

        public int TodayCount { get; init; }

        public int LaterCount { get; init; }

        public int? TotalCountOverride { get; init; }

        public IReadOnlyDictionary<NeedsAttentionKind, int>? UnfilteredKindCounts { get; init; }

        public bool Throw { get; init; }

        public Task<OperationsSnapshot> ExecuteAsync(ActionActor actor, CancellationToken cancellationToken = default) =>
            ExecuteAsync(new NeedsAttentionQuery(actor), cancellationToken);

        public Task<OperationsSnapshot> ExecuteAsync(NeedsAttentionQuery query, CancellationToken cancellationToken = default)
        {
            Queries.Add(query);
            if (Throw)
            {
                throw new InvalidOperationException("sensitive store failure");
            }

            var total = TotalCountOverride ?? Items.Length;
            var counts = UnfilteredKindCounts
                ?? Enum.GetValues<NeedsAttentionKind>().ToDictionary(kind => kind, kind => Items.Count(item => item.Kind == kind));
            var page = new NeedsAttentionPage(Items, query.Page, GetOperationsSnapshot.PageSize, total, counts, OverdueCount, TodayCount, LaterCount);
            return Task.FromResult(new OperationsSnapshot(Now, 0, 0, [], new CaseStageCounts(1, 2, 3, 0), Items)
            {
                Attention = page,
                Metrics = new WorkCentreMetrics(1, 2, 3, 4, 5)
            });
        }
    }

    private sealed class FakeSystemActions : IListSystemActions
    {
        public bool Throw { get; init; }

        public Task<SystemActionPage> ExecuteAsync(
            ActionActor actor,
            SystemActionFilter filter,
            string? search,
            int page,
            CancellationToken cancellationToken,
            DateTimeOffset? asOfUtc = null)
        {
            if (Throw)
            {
                throw new InvalidOperationException("system actions failed");
            }

            return Task.FromResult(new SystemActionPage(
                [],
                page,
                SystemActionsPolicy.PageSize,
                0,
                Enum.GetValues<SystemActionKind>().ToDictionary(kind => kind, _ => 0)));
        }
    }

    private sealed class FakeRecentCases : IListRecentCases
    {
        public List<(int Page, bool MarkSeen)> Calls { get; } = [];

        public IReadOnlyList<RecentCaseRow> Rows { get; init; } = [];

        public DateTimeOffset? LastSeen { get; init; }

        public bool Throw { get; init; }

        public Task<RecentCasesFeed> ExecuteAsync(
            ActionActor actor, int page, bool markSeen, CaseArrival? arrival, string? search,
            CancellationToken cancellationToken, DateTimeOffset? asOfUtc = null)
        {
            Calls.Add((page, markSeen));
            if (Throw)
            {
                throw new InvalidOperationException("recent cases failed");
            }
            // The store tallies the window per channel before any filter; so does the fake.
            return Task.FromResult(new RecentCasesFeed(
                new RecentCasesPage(Rows, page, RecentCasesPolicy.PageSize, Rows.Count)
                {
                    ArrivalCounts = Enum.GetValues<CaseArrival>()
                        .ToDictionary(channel => channel, channel => Rows.Count(row => row.Arrival == channel))
                },
                RecentCasesPolicy.WindowStart(Now),
                LastSeen));
        }
    }

    private sealed class FakeAiJobs : IAiJobQueries
    {
        public IReadOnlyList<AiJobRecord> Open { get; init; } = [];

        public List<AiJobRecord> Recent { get; } = [];

        public bool Throw { get; init; }

        public Task<IReadOnlyList<AiJobRecord>> ListOpenAsync(CancellationToken cancellationToken) =>
            Throw
                ? Task.FromException<IReadOnlyList<AiJobRecord>>(new InvalidOperationException("AI jobs failed"))
                : Task.FromResult(Open);

        public Task<IReadOnlyList<AiJobRecord>> ListRecentAsync(int max, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AiJobRecord>>(Recent);

        public Task<AiJobQueryPage> ListOpenPageAsync(AiJobKind? kind, string grantId, DateTimeOffset? afterCreatedAtUtc, Guid? afterJobId, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<AiJobRecord>> ListOpenForSubjectAsync(Guid subjectId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AiJobRecord>>([]);

        public Task<AiJobRecord?> GetPendingMarketResearchAsync(Guid subjectId, CancellationToken cancellationToken) =>
            Task.FromResult<AiJobRecord?>(null);

        public Task<AiJobCounts> GetCountsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new AiJobCounts(Open.Count, Recent.Count));
    }
}
