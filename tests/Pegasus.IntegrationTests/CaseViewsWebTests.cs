using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.IntegrationTests.Reports;
using Pegasus.Web.Presentation;

using static Pegasus.IntegrationTests.CaseWebTestSupport;
using Frame = Pegasus.Web.Presentation.CaseWorkspaceLabels.Frame;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The two views of an Inspection + Audit Case once it has its Audit (v29
/// option 4, Stage 2 slice 7): the Views card heading the aside, the Audit
/// view by default, the Inspection view that reads and edits the primary work
/// (operator, 2 October 2026), the Report of each view, the Audit folder chip
/// in Files, and Create audit's dialog and in-place post.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseViewsWebTests
{
    /// <summary>The recording store's Case/PO and the Audit report's reference.</summary>
    private const string Reference = "QDOS3100042";
    private const string AuditReference = "a.QDOS3100042";

    private static readonly DateTimeOffset InspectionSentAtUtc = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    /// <summary>An Inspection + Audit Case after Create audit: With Engineer on its Audit.</summary>
    private static RecordingCaseDetailsStore AuditedCase()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.InspectionAndAudit
        };
        store.GiveAudit(InspectionSentAtUtc);
        return store;
    }

    /// <summary>An Inspection + Audit Case whose Inspection report is sent, with its Engineer.</summary>
    private static RecordingCaseDetailsStore SentCase(Guid engineerId) => new()
    {
        State = CaseLifecycleState.ReportSent,
        SummaryCaseType = CaseType.InspectionAndAudit,
        AssignedEngineerId = engineerId,
        ReportSentEvidence = SentEvidence(InspectionSentAtUtc)
    };

    [Fact]
    public async Task ACaseWithoutAnAuditHasNoViewsCardAndIgnoresTheView()
    {
        var store = new RecordingCaseDetailsStore { SummaryCaseType = CaseType.InspectionAndAudit };
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection");

        Assert.DoesNotContain("data-case-views", html, StringComparison.Ordinal);
        // Razor keeps a data- attribute whose value is null, empty: no view is named.
        Assert.DoesNotMatch("data-case-view=\"[^\"]", html);
        Assert.Contains("data-section-edit=", html, StringComparison.Ordinal);
        Assert.Contains("data-case-edit-form", RecordBar(html), StringComparison.Ordinal);
        // No form names a view the Case does not have.
        Assert.DoesNotContain("name=\"view\" value=\"inspection\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Linked cases (operator, 7 October 2026): a linked Triage Case is listed
    /// in its own aside card, after Views and before Figures, as its t. Case/PO
    /// link, its state chip and its current finding. A Case with nothing linked
    /// has no card.
    /// </summary>
    [Fact]
    public async Task LinkedTriageCasesAreListedInTheirOwnAsideCard()
    {
        var unlinked = new RecordingCaseDetailsStore { SummaryCaseType = CaseType.InspectionAndAudit };
        using (var unlinkedHost = new ReadingHost(unlinked))
        {
            Assert.DoesNotContain(
                "data-case-linked-triage",
                await unlinkedHost.ReadAsync($"/Cases/{unlinked.CaseId:D}"),
                StringComparison.Ordinal);
        }

        var triageId = Guid.NewGuid();
        var store = AuditedCase();
        store.LinkedTriage =
        [
            new(triageId, "t.QDOS3100041", Pegasus.Core.Triage.TriageState.Completed,
                Pegasus.Core.Triage.RoadworthinessFinding.Roadworthy,
                Pegasus.Core.Triage.AssessmentFinding.Repairable)
        ];
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var cardAt = html.IndexOf("<section class=\"panel context-card\" data-case-linked-triage>", StringComparison.Ordinal);
        Assert.True(cardAt > html.IndexOf("data-case-views>", StringComparison.Ordinal), "Linked cases must follow Views.");
        Assert.True(cardAt < html.IndexOf("data-figures>", StringComparison.Ordinal), "Linked cases must precede Figures.");
        var card = html[cardAt..html.IndexOf("</section>", cardAt, StringComparison.Ordinal)];
        Assert.Contains($"<h2>{Frame.LinkedCases}</h2>", card, StringComparison.Ordinal);
        Assert.Contains($"<a href=\"/Cases/{triageId:D}\">t.QDOS3100041</a>", card, StringComparison.Ordinal);
        Assert.Contains(
            Pegasus.Web.Pages.Cases.TriageCaseView.StateLabel(Pegasus.Core.Triage.TriageState.Completed),
            card,
            StringComparison.Ordinal);
        Assert.Contains(
            $"<span class=\"linked-finding\">{Pegasus.Web.Pages.Cases.TriageCaseView.RoadworthinessLabel(Pegasus.Core.Triage.RoadworthinessFinding.Roadworthy)}"
            + $" · {Pegasus.Web.Pages.Cases.TriageCaseView.AssessmentLabel(Pegasus.Core.Triage.AssessmentFinding.Repairable)}</span>",
            card,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStandaloneAuditHasOneViewAndKeepsItsOriginalReport()
    {
        var store = new RecordingCaseDetailsStore { SummaryCaseType = CaseType.Audit };
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection");

        Assert.DoesNotContain("data-case-views", html, StringComparison.Ordinal);
        Assert.Contains("id=\"section-original-report\"", html, StringComparison.Ordinal);
        Assert.Contains("data-section-edit=", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Once the Case has its Audit, the Views card is the aside's first card
    /// and the page opens on the Audit: its row reads plain with the Case's
    /// state chip exactly as the ribbon renders it, and the Inspection row is
    /// the link to <c>?view=inspection</c> with its Report sent chip.
    /// </summary>
    [Fact]
    public async Task TheViewsCardHeadsTheAsideAndTheCaseOpensOnItsAudit()
    {
        var store = AuditedCase();
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var asideStart = html.IndexOf("data-case-aside>", StringComparison.Ordinal);
        Assert.True(asideStart >= 0, "The aside is not rendered.");
        Assert.Equal(
            html.IndexOf("<section class=\"panel context-card\" data-case-views>", asideStart, StringComparison.Ordinal),
            html.IndexOf("<section", asideStart, StringComparison.Ordinal));
        var card = ViewsCard(html);
        Assert.Contains($"<h2>{Frame.Views}</h2>", card, StringComparison.Ordinal);

        var inspection = ViewRow(card, "inspection");
        Assert.Contains(
            $"<a href=\"/Cases/{store.CaseId:D}?view=inspection\">{Frame.InspectionView} · {Reference}</a>",
            inspection,
            StringComparison.Ordinal);
        Assert.Contains($"<span class=\"status status--green\">{OperatorLabels.CaseStage(CaseLifecycleState.ReportSent)}</span>", inspection, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-current", inspection, StringComparison.Ordinal);

        var audit = ViewRow(card, "audit");
        Assert.Contains($"<span aria-current=\"page\">{Frame.AuditView} · {AuditReference}</span>", audit, StringComparison.Ordinal);
        Assert.DoesNotContain("href=", audit, StringComparison.Ordinal);
        Assert.Contains(RibbonStateChip(html), audit, StringComparison.Ordinal);

        Assert.Equal(CaseWorkSelector.Current, Assert.Single(store.PageFrameQueries).Work);
    }

    /// <summary>
    /// Create audit no longer waits for the Inspection report to be sent
    /// (operator, 1 October 2026): an Audit created before that leaves the
    /// Inspection row without a Report sent chip, never with one it did not earn.
    /// </summary>
    [Fact]
    public async Task TheInspectionRowHasNoSentChipWhenItsReportWasNeverSent()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.InspectionAndAudit
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var inspection = ViewRow(ViewsCard(html), "inspection");
        Assert.Contains($"{Frame.InspectionView} · {Reference}</a>", inspection, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.CaseStage(CaseLifecycleState.ReportSent), inspection, StringComparison.Ordinal);
        Assert.DoesNotContain("status--green", inspection, StringComparison.Ordinal);
        // Razor keeps a data- attribute whose value is null, empty: no view is named.
        Assert.DoesNotMatch("data-case-view=\"[^\"]", html);
        Assert.Contains("data-section-edit=", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Inspection view reads the primary work and edits it (operator,
    /// 2 October 2026): the ribbon's Edit and every section head's Edit, each
    /// claim naming the view, no read-only label anywhere, and its section
    /// links, Refresh and mounted bodies stay in the view.
    /// </summary>
    [Fact]
    public async Task TheInspectionViewReadsThePrimaryWorkAndOffersEdit()
    {
        var store = AuditedCase();
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection");

        Assert.Equal(CaseWorkSelector.Primary, Assert.Single(store.PageFrameQueries).Work);
        Assert.Contains("data-case-view=\"inspection\"", html, StringComparison.Ordinal);
        Assert.Contains("data-case-edit-form", RecordBar(html), StringComparison.Ordinal);
        Assert.DoesNotContain("Read-only · Audit created", html, StringComparison.Ordinal);
        foreach (var key in new[] { "overview", "claim", "inspection", "estimate", "settlement", "report" })
        {
            Assert.Contains($"data-section-edit=\"{key}\"", html, StringComparison.Ordinal);
            Assert.Matches(
                $"name=\"section\" value=\"{key}\" />\\s*<input type=\"hidden\" name=\"view\" value=\"inspection\" />",
                html);
            Assert.DoesNotContain($"data-section-availability=\"{key}\"", html, StringComparison.Ordinal);
        }

        var card = ViewsCard(html);
        Assert.Contains($"<span aria-current=\"page\">{Frame.InspectionView} · {Reference}</span>", ViewRow(card, "inspection"), StringComparison.Ordinal);
        Assert.Contains(
            $"<a href=\"/Cases/{store.CaseId:D}\">{Frame.AuditView} · {AuditReference}</a>",
            ViewRow(card, "audit"),
            StringComparison.Ordinal);

        Assert.Contains(
            $"href=\"/Cases/{store.CaseId:D}?section=claim&view=inspection#section-claim\"",
            html,
            StringComparison.Ordinal);
        // Refresh replays the view through the shared refresh button's field.
        Assert.Contains("<input type=\"hidden\" name=\"view\" value=\"inspection\" data-refresh-field=\"view\" />", html, StringComparison.Ordinal);

        var files = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection&section=files");
        Assert.DoesNotContain("data-section-availability=\"files\"", files, StringComparison.Ordinal);
        Assert.DoesNotContain("data-section-availability=\"notes\"", files, StringComparison.Ordinal);

        var vehicle = await host.ReadAsync($"/Cases/{store.CaseId:D}/Section?section=vehicle&view=inspection");
        Assert.Equal(CaseWorkSelector.Primary, store.VehicleSectionQueries[^1].Work);
        Assert.Contains("data-section-edit=\"vehicle\"", vehicle, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"view\" value=\"inspection\" />", vehicle, StringComparison.Ordinal);
        var audited = await host.ReadAsync($"/Cases/{store.CaseId:D}/Section?section=vehicle");
        Assert.Equal(CaseWorkSelector.Current, store.VehicleSectionQueries[^1].Work);
        Assert.Contains("data-section-edit=\"vehicle\"", audited, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"view\" value=\"inspection\"", audited, StringComparison.Ordinal);
    }

    /// <summary>
    /// The lease is Case-wide (Decisions answer 3), and its holder at
    /// <c>?view=inspection</c> edits the Inspection there (operator, 2 October
    /// 2026): the Case form names the view, and a save posted from it writes
    /// the primary work and returns to the Inspection view.
    /// </summary>
    [Fact]
    public async Task TheLeaseHolderSavesThePrimaryWorkFromTheInspectionView()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.InspectionAndAudit,
            AcceptWorkspaceSaves = true
        };
        store.GiveAudit(InspectionSentAtUtc);
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ISaveCaseWorkspace>(services, store));

        var html = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?view=inspection"));

        var bar = RecordBar(html);
        Assert.Contains($">{Frame.Editing}</span>", bar, StringComparison.Ordinal);
        Assert.Contains("data-case-done", bar, StringComparison.Ordinal);
        Assert.Contains("data-case-save-now", bar, StringComparison.Ordinal);
        Assert.Contains("data-case-actions", bar, StringComparison.Ordinal);
        Assert.Contains("id=\"case-edit-form\"", html, StringComparison.Ordinal);
        Assert.Contains("form=\"case-edit-form\"", MainColumn(html), StringComparison.Ordinal);
        Assert.Matches(
            "(?s)id=\"case-edit-form\"[^>]*>(?:(?!</form>).)*<input type=\"hidden\" name=\"view\" value=\"inspection\" />",
            html);
        Assert.DoesNotContain("Read-only · Audit created", html, StringComparison.Ordinal);

        using var saved = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(
                Guid.NewGuid().ToString("N"),
                "Inspection corrected",
                ("claimantName", "Inspection claimant"),
                ("section", "claim"),
                ("view", "inspection")));

        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal(
            $"/Cases/{store.CaseId:D}?section=claim&view=inspection",
            saved.Headers.Location?.OriginalString);
        Assert.Equal(CaseWorkSelector.Primary, Assert.Single(store.Saves).Work);
    }

    /// <summary>
    /// One report per work (v29 P4): the Audit view's card carries a.{Case/PO}
    /// and shows the Audit report alone (operator, 2 October 2026); the
    /// Inspection view shows its own report, sent or not, with the same
    /// delivery and More menu the Audit view offers (operator, 2 October 2026).
    /// Each view's send form also offers the other work's report as its own
    /// unticked choice, so one email can carry both (operator, 12 October
    /// 2026); nothing else of the other report is shown.
    /// </summary>
    [Fact]
    public async Task EachViewShowsItsOwnReport()
    {
        var store = AuditedCase();
        var reports = new ReportsPerWork(store.CaseId);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
            Substitute<ICaseReportGenerationStore>(services, reports), keepDatabase: true);
        var sentLine = $"{Reference} · {OperatorLabels.CaseStage(CaseLifecycleState.ReportSent)} {OperatorLabels.OfficeTime(InspectionSentAtUtc)}";

        var auditHtml = WebUtility.HtmlDecode(await workspace.GetWorkspaceAsync());
        var auditReport = Section(auditHtml, "section-report-title");
        Assert.Contains($"<span class=\"mono\" data-report-reference>{AuditReference} · </span>", auditReport, StringComparison.Ordinal);
        Assert.DoesNotContain(sentLine, auditReport, StringComparison.Ordinal);
        // The send is the Send report dialog among the Case dialogs (v48);
        // the section offers it from its head and holds no form.
        var auditSend = SendDialog(auditHtml);
        AssertOffersOnlyTheOtherReportsChoice(auditSend, reports.Inspection!);
        Assert.Contains($"{AuditReference} · </span>", ReportStatus(auditReport), StringComparison.Ordinal);
        Assert.Contains("data-report-send-open", auditReport, StringComparison.Ordinal);
        Assert.DoesNotContain("data-send-report", auditReport, StringComparison.Ordinal);
        Assert.Contains("data-send-report", auditSend, StringComparison.Ordinal);
        Assert.Contains($"<p class=\"eyebrow\">Report · {AuditReference}</p>", auditSend, StringComparison.Ordinal);
        // The delivery message is the Case report delivery template (Report
        // Sending SOP wording), rendered for staff to edit before Send report.
        Assert.Matches(
            "<textarea[^>]*name=\"coveringMessage\"[^>]*data-report-message>[^<]*Please see attached report and fee note\\.[^<]*Kind Regards</textarea>",
            auditSend);
        Assert.Contains($"<input type=\"hidden\" name=\"generationId\" value=\"{reports.Audit!.Id:D}\" />", auditSend, StringComparison.Ordinal);

        var inspectionHtml = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?view=inspection"));
        var inspectionReport = Section(inspectionHtml, "section-report-title");
        var inspectionSend = SendDialog(inspectionHtml);
        // The sent report reads as its generation, as the Audit's does.
        Assert.DoesNotContain(sentLine, ReportStatus(inspectionReport), StringComparison.Ordinal);
        Assert.Contains("data-report-filing", ReportStatus(inspectionReport), StringComparison.Ordinal);
        Assert.Contains($"<input type=\"hidden\" name=\"generationId\" value=\"{reports.Inspection!.Id:D}\" />", inspectionSend, StringComparison.Ordinal);
        AssertOffersOnlyTheOtherReportsChoice(inspectionSend, reports.Audit!);
        Assert.DoesNotContain("data-report-reference", inspectionReport, StringComparison.Ordinal);
        Assert.Contains($"<p class=\"eyebrow\">Report · {Reference}</p>", inspectionSend, StringComparison.Ordinal);
        Assert.Contains("data-report-send-open", inspectionReport, StringComparison.Ordinal);
        Assert.Equal(
            auditReport.Contains("data-report-menu", StringComparison.Ordinal),
            inspectionReport.Contains("data-report-menu", StringComparison.Ordinal));
        Assert.Contains("<input type=\"hidden\" name=\"view\" value=\"inspection\" />", inspectionSend, StringComparison.Ordinal);
        Assert.Contains(CaseWorkSelector.Primary, reports.CurrentReads);
    }

    /// <summary>
    /// Files names the Audit's a. folder beside the Case folder, mirroring the
    /// Case chip's states and tones (operator, 24 September 2026).
    /// </summary>
    [Theory]
    [InlineData(CaseCustodyState.Confirmed, "audit-folder", "status--green", "Box audit · confirmed")]
    [InlineData(CaseCustodyState.Confirmed, null, "status--amber", "Box audit folder: unavailable")]
    [InlineData(CaseCustodyState.Pending, null, "status--amber", "Box audit folder: preparing")]
    [InlineData(CaseCustodyState.Failed, null, "status--red", "Box audit folder: unavailable")]
    public async Task FilesNamesTheAuditFolderAsTheCaseFolderIsNamed(
        CaseCustodyState state, string? remoteId, string tone, string text)
    {
        var store = AuditedCase();
        store.AuditCustodyState = state;
        store.AuditCustodyFolderRemoteId = remoteId;
        using var host = new ReadingHost(store);

        var files = Section(await host.ReadAsync($"/Cases/{store.CaseId:D}?section=files"), "section-files-title");

        Assert.Contains(
            $"<span class=\"status {tone} status--plain\" data-audit-custody-chip>{text}</span>",
            files,
            StringComparison.Ordinal);
        Assert.True(
            files.IndexOf("data-custody-chip", StringComparison.Ordinal)
                < files.IndexOf("data-audit-custody-chip", StringComparison.Ordinal),
            "The Audit folder's chip follows the Case folder's.");
    }

    [Fact]
    public async Task FilesHasNoAuditFolderChipWithoutAnAudit()
    {
        var store = new RecordingCaseDetailsStore { SummaryCaseType = CaseType.InspectionAndAudit };
        using var host = new ReadingHost(store);

        var files = Section(await host.ReadAsync($"/Cases/{store.CaseId:D}?section=files"), "section-files-title");

        Assert.Contains("data-custody-chip", files, StringComparison.Ordinal);
        Assert.DoesNotContain("data-audit-custody-chip", files, StringComparison.Ordinal);
    }

    /// <summary>
    /// Decision D: the dialog states the Case, the Audit reference it gains
    /// and the Engineer; there is no Outcome row and no reason.
    /// </summary>
    [Fact]
    public async Task CreateAuditStatesTheCaseTheAuditReferenceAndTheEngineer()
    {
        var engineerId = Guid.NewGuid();
        var store = SentCase(engineerId);
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IStaffAccountQueries>(services, new StubStaffAccounts(engineerId, "Ed Mawdsley", StaffRole.Engineer)));

        var html = WebUtility.HtmlDecode(await workspace.GetWorkspaceAsync());

        Assert.Contains("data-create-audit", RecordBar(html), StringComparison.Ordinal);
        var dialog = Section(html, "case-create-audit-dialog-title");
        Assert.Contains("handler=CreateAudit", dialog, StringComparison.Ordinal);
        Assert.Contains($"<dt>{Frame.AuditDialogCase}</dt><dd class=\"mono\">{Reference}</dd>", dialog, StringComparison.Ordinal);
        Assert.Contains($"<dt>{Frame.AuditReference}</dt><dd class=\"mono\" data-audit-reference>{AuditReference}</dd>", dialog, StringComparison.Ordinal);
        Assert.Contains(
            $"<dt>{OperatorLabels.CaseWorkspace.RibbonEngineer}</dt><dd data-audit-engineer>Ed Mawdsley</dd>",
            dialog,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Outcome", dialog, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"reason\"", dialog, StringComparison.Ordinal);
    }

    /// <summary>
    /// Where the assessment cannot open, the sign-off list the report snapshot
    /// already read this request is reused (efficiency A2-09): the page
    /// reads it a second time only when no snapshot ran. The assigned
    /// Engineer's name is read through the cached name read (A1-04).
    /// </summary>
    [Theory]
    [InlineData("a", true, 0)]
    [InlineData("b", false, 1)]
    public async Task TheSignOffListTheSnapshotReadIsNotReadAgain(string row, bool snapshotRuns, int expectedListReads)
    {
        Assert.NotEmpty(row);
        var engineerId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.Held,
            AssignedEngineerId = engineerId
        };
        var staff = new CountingStaffAccounts(engineerId, "Ed Mawdsley");
        using var host = new ReadingHost(store, services =>
        {
            Substitute<IStaffAccountQueries>(services, staff);
            if (snapshotRuns)
            {
                Substitute<ICaseReportSnapshotSource>(
                    services,
                    new AssessmentReportDraftWebTests.FakeProjectionSource(
                        AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
            }
        });

        _ = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        Assert.Equal(expectedListReads, staff.SignOffListReads);
        Assert.Equal(1, staff.EngineerNameReads);
        Assert.Equal(0, staff.SummaryReads);
    }

    /// <summary>
    /// The dialog's one primary posts the session's envelope to the use case
    /// and lands back on this Case's default view with no notice; a refusal
    /// stays on the Case with Core's approved reason.
    /// </summary>
    [Fact]
    public async Task CreateAuditPostsInPlaceWithoutANoticeOrStatesTheRefusal()
    {
        var store = SentCase(Guid.NewGuid());
        var createAudit = new RecordingCreateAudit();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ICreateAudit>(services, createAudit));

        const string operationKey = "6a6b6c6d6e6f60616263646566676869";
        using var created = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=CreateAudit",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", operationKey),
                ("editLeaseToken", store.LeaseToken)));

        AssertPrg(created, store.CaseId, expectedQuery: string.Empty);
        var request = Assert.Single(createAudit.Requests);
        AssertClaimant(workspace, request.Actor);
        Assert.Equal(store.CaseId, request.CaseId);
        Assert.Equal(store.CaseVersion, request.ExpectedVersion);
        Assert.Equal(store.LeaseToken, request.EditLeaseToken);
        Assert.Equal(operationKey, request.OperationKey);
        Assert.DoesNotContain("data-confirmation", await workspace.GetWorkspaceAsync(), StringComparison.Ordinal);

        createAudit.Refusal = AuditRefusal.Held;
        using var refused = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=CreateAudit",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", "7a7b7c7d7e7f70717273747576777879"),
                ("editLeaseToken", store.LeaseToken)));

        AssertPrg(refused, store.CaseId, expectedQuery: string.Empty);
        var after = WebUtility.HtmlDecode(await workspace.GetWorkspaceAsync());
        Assert.Contains("A held case cannot have an audit created from it.", after, StringComparison.Ordinal);
        Assert.Single(createAudit.Requests);
    }

    /// <summary>
    /// The Inspection report still to be sent after Create audit (operator,
    /// 1 October 2026): the Inspection view sends it on its own
    /// work, its forms naming the view.
    /// </summary>
    [Fact]
    public async Task TheInspectionViewSendsItsReportWhileItAwaitsSending()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.InspectionAndAudit
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        var reports = new ReportsPerWork(store.CaseId);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
            Substitute<ICaseReportGenerationStore>(services, reports), keepDatabase: true);

        var inspectionHtml = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?view=inspection"));
        var inspectionReport = Section(inspectionHtml, "section-report-title");
        var inspectionSend = SendDialog(inspectionHtml);
        Assert.DoesNotContain(OperatorLabels.CaseStage(CaseLifecycleState.ReportSent), ReportStatus(inspectionReport), StringComparison.Ordinal);
        Assert.Contains("data-report-send-open", inspectionReport, StringComparison.Ordinal);
        Assert.Contains("data-send-report", inspectionSend, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"view\" value=\"inspection\" />", inspectionSend, StringComparison.Ordinal);
        Assert.Contains($"<input type=\"hidden\" name=\"generationId\" value=\"{reports.Inspection!.Id:D}\" />", inspectionSend, StringComparison.Ordinal);
        AssertOffersOnlyTheOtherReportsChoice(inspectionSend, reports.Audit!);
        Assert.DoesNotContain("data-report-reference", inspectionReport, StringComparison.Ordinal);
        Assert.Contains(CaseWorkSelector.Primary, reports.CurrentReads);
    }

    /// <summary>
    /// The Next action is the viewed work's (operator, 2 October 2026): the
    /// Inspection view states the Inspection report's own step, its link
    /// staying in that view, and nothing once a send of that report is
    /// accepted, before its Sent item is observed (operator, 12 October
    /// 2026); the Audit view states the Audit's step as before.
    /// </summary>
    [Fact]
    public async Task TheInspectionViewsNextActionIsTheInspectionReports()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.InspectionAndAudit,
            AssignedEngineerId = Guid.NewGuid()
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        var reports = new ReportsPerWork(store.CaseId) { Inspection = null };
        var sends = new SendsPerWork();
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<ICaseReportSendHistoryQueries>(services, sends);
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });
        var inspectionPath = $"/Cases/{store.CaseId:D}?view=inspection";

        // No Inspection generation yet: Generate report, in the Inspection view.
        var next = NextAction(await host.ReadAsync(inspectionPath));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.GenerateReport}</strong>", next, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/{store.CaseId:D}?section=report&view=inspection#section-report\"", next, StringComparison.Ordinal);
        Assert.Contains("data-section-jump=\"report\"", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-not-ready", next, StringComparison.Ordinal);

        // The Audit's own step is untouched by the Inspection's: its stored
        // report awaits delivery, and its link lands on the Audit view.
        var auditNext = NextAction(await host.ReadAsync($"/Cases/{store.CaseId:D}"));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", auditNext, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/{store.CaseId:D}?section=report#section-report\"", auditNext, StringComparison.Ordinal);

        // The Inspection report stored: its delivery is the step.
        reports.Inspection = ReportsPerWork.Generation(store.CaseId, Reference, CaseWorkKind.Primary);
        next = NextAction(await host.ReadAsync(inspectionPath));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", next, StringComparison.Ordinal);
        Assert.Contains("view=inspection#section-report", next, StringComparison.Ordinal);

        // A send of the Inspection report accepted, its Sent item not yet
        // observed: nothing more for the Inspection, and the Audit still
        // sends its own.
        sends.Inspection = 1;
        AssertNoNextActionCard(await host.ReadAsync(inspectionPath));
        auditNext = NextAction(await host.ReadAsync($"/Cases/{store.CaseId:D}"));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", auditNext, StringComparison.Ordinal);

        // A send of the Audit report accepted: the Audit's step is done too,
        // and its card is not drawn.
        sends.Audit = 1;
        AssertNoNextActionCard(await host.ReadAsync($"/Cases/{store.CaseId:D}"));

        // The Inspection report's Sent item observed: still nothing.
        sends.Inspection = 0;
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: true);
        AssertNoNextActionCard(await host.ReadAsync(inspectionPath));
    }

    /// <summary>
    /// A Held Case's hold is the Audit view's step only: the Inspection view
    /// states the Inspection report's own step, unsent, as for any other
    /// state.
    /// </summary>
    [Fact]
    public async Task AHeldCasesInspectionViewStatesTheInspectionReportsStep()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.Held,
            SummaryCaseType = CaseType.InspectionAndAudit,
            AssignedEngineerId = Guid.NewGuid(),
            HoldReason = "Awaiting the claimant"
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        var reports = new ReportsPerWork(store.CaseId) { Inspection = null };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<ICaseReportSendHistoryQueries>(services, new SendsPerWork());
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });
        var inspectionPath = $"/Cases/{store.CaseId:D}?view=inspection";

        // No Inspection generation yet: Generate report, not the hold.
        var next = NextAction(await host.ReadAsync(inspectionPath));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.GenerateReport}</strong>", next, StringComparison.Ordinal);
        Assert.Contains("view=inspection#section-report", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-held", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-release-hold", next, StringComparison.Ordinal);

        // The Inspection report stored: its delivery is the step.
        reports.Inspection = ReportsPerWork.Generation(store.CaseId, Reference, CaseWorkKind.Primary);
        next = NextAction(await host.ReadAsync(inspectionPath));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-held", next, StringComparison.Ordinal);

        // The Audit view of the same Case keeps the hold.
        var auditNext = NextAction(await host.ReadAsync($"/Cases/{store.CaseId:D}"));
        Assert.Contains("data-next-held>", auditNext, StringComparison.Ordinal);
        Assert.Contains("data-next-hold-reason>Awaiting the claimant</small>", auditNext, StringComparison.Ordinal);
        Assert.Contains("data-next-release-hold", auditNext, StringComparison.Ordinal);
    }

    /// <summary>
    /// Once the Inspection report is stored and until it is sent, the Next
    /// action of an Inspection + Audit Case that has no Audit yet is Create
    /// audit with the Actions menu's own control (operator, 2 and 12 October
    /// 2026), and Send report beside it for a Case that needs no Audit
    /// (operator, 5 November 2026); without an Engineer the Case is handed on
    /// first (#1213). Any other Case sends its stored report. Once the report
    /// is sent and the Case has no open query, neither has a step (operator,
    /// 11 October and 5 November 2026).
    /// </summary>
    [Theory]
    [InlineData(CaseType.InspectionAndAudit, true, true)]
    [InlineData(CaseType.InspectionAndAudit, false, true)]
    [InlineData(CaseType.InspectionAndAudit, false, false)]
    [InlineData(CaseType.Inspection, true, true)]
    [InlineData(CaseType.Inspection, false, true)]
    public async Task CreateAuditBesideSendReportIsTheNextActionUntilTheInspectionReportIsSent(
        CaseType caseType, bool sent, bool engineerAssigned)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = sent ? CaseLifecycleState.ReportSent : CaseLifecycleState.ReportPreparation,
            SummaryCaseType = caseType,
            AssignedEngineerId = engineerAssigned ? Guid.NewGuid() : null,
            ReportSentEvidence = sent ? SentEvidence(InspectionSentAtUtc) : null
        };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        if (sent)
        {
            AssertNoNextActionCard(html);
            return;
        }
        var next = NextAction(html);
        Assert.DoesNotContain("data-next-mark-completed", next, StringComparison.Ordinal);
        if (!engineerAssigned)
        {
            Assert.Contains(CaseWorkspaceLabels.AssignEngineer, next, StringComparison.Ordinal);
            Assert.DoesNotContain("data-next-create-audit", next, StringComparison.Ordinal);
            return;
        }
        if (caseType != CaseType.InspectionAndAudit)
        {
            Assert.Contains(
                $"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>",
                next,
                StringComparison.Ordinal);
            Assert.DoesNotContain("data-next-create-audit", next, StringComparison.Ordinal);
            Assert.DoesNotContain("data-next-resolve-query", next, StringComparison.Ordinal);
            return;
        }
        // The step is Create audit's own control, not its words beside it
        // (operator, 8 October 2026), with Send report beside it; reading,
        // Send report jumps to the Report section.
        Assert.DoesNotContain("data-next-label", next, StringComparison.Ordinal);
        Assert.Contains("data-next-audit-or-send", next, StringComparison.Ordinal);
        var sendReport = Regex.Match(next, $"<a [^>]*data-next-send-report[^>]*>{CaseWorkspaceLabels.ReportDelivery.SendReport}</a>");
        Assert.True(sendReport.Success, "Send report is not drawn beside Create audit.");
        Assert.Contains("data-section-jump=\"report\"", sendReport.Value, StringComparison.Ordinal);
        Assert.Contains(
            $"<button type=\"button\" class=\"btn next-step-go\" data-dialog-open=\"case-create-audit-dialog\" data-next-create-audit>{Frame.CreateAudit}</button>",
            next,
            StringComparison.Ordinal);
        Assert.DoesNotContain("menu-gated", next, StringComparison.Ordinal);
    }

    /// <summary>
    /// Where the Case's Claim Source withholds the Audit, Create audit is not
    /// the Next action: Send report is, with one line naming the rule, and the
    /// Actions menu keeps Create audit greyed with the same sentence on hover.
    /// A rule that does not apply to this Case changes nothing.
    /// </summary>
    [Theory]
    [InlineData("never", ClaimSourceAuditReports.Never, false, "no audit on any Case")]
    [InlineData("total-loss", ClaimSourceAuditReports.NotOnTotalLoss, true, "no audit on Total loss")]
    [InlineData("not-total-loss", ClaimSourceAuditReports.NotOnTotalLoss, false, null)]
    public async Task ACaseWhoseClaimSourceWithholdsTheAuditSendsItsReportAndSaysWhy(
        string name, ClaimSourceAuditReports setting, bool totalLoss, string? rule)
    {
        Assert.NotEmpty(name);
        var limit = new CaseAuditLimit("Bracken Brokers", setting, totalLoss);
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.InspectionAndAudit,
            AssignedEngineerId = Guid.NewGuid(),
            AuditLimit = limit
        };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });

        var html = WebUtility.HtmlDecode(await host.ReadAsync($"/Cases/{store.CaseId:D}"));

        var next = NextAction(html);
        if (rule is null)
        {
            Assert.Contains("data-next-create-audit", next, StringComparison.Ordinal);
            Assert.DoesNotContain("data-next-audit-limit", html, StringComparison.Ordinal);
            Assert.DoesNotContain("data-create-audit-condition", html, StringComparison.Ordinal);
            return;
        }

        var sentence = $"Audit not produced — Bracken Brokers rule ({rule}).";
        Assert.Equal(sentence, limit.Notice);
        Assert.DoesNotContain("data-next-create-audit", next, StringComparison.Ordinal);
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", next, StringComparison.Ordinal);
        Assert.Contains($"<small data-next-audit-limit>{sentence}</small>", next, StringComparison.Ordinal);
        Assert.Contains($"title=\"{sentence}\" data-create-audit-condition=\"{sentence}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog-open=\"case-create-audit-dialog\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Report sent Case with an open query answers it next, before Create
    /// audit (operator, 27 October 2026): a query that came by e-mail leads to
    /// that message's reply with Mark query done ticked, while staff mail is
    /// available; otherwise, and for a staff-logged query, the step is Mark
    /// done. The ribbon's chip reads Query.
    /// </summary>
    [Theory]
    [InlineData(CaseQuerySource.Mail, true, CaseType.Inspection)]
    [InlineData(CaseQuerySource.Mail, false, CaseType.Inspection)]
    [InlineData(CaseQuerySource.Staff, true, CaseType.InspectionAndAudit)]
    public async Task ResolveQueryIsTheNextActionOfAReportSentCaseWithAnOpenQuery(
        CaseQuerySource source, bool staffMail, CaseType caseType)
    {
        var messageId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportSent,
            SummaryCaseType = caseType,
            AssignedEngineerId = Guid.NewGuid(),
            ReportSentEvidence = SentEvidence(InspectionSentAtUtc),
            HasOpenQuery = true,
            OldestOpenQuery = new(Guid.NewGuid(), source, source == CaseQuerySource.Mail ? messageId : null)
        };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
            if (staffMail)
            {
                Substitute<IStaffMailSend>(services, new OfferedStaffMailSend());
            }
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");
        var next = NextAction(html);

        Assert.Contains("data-next-answer-query", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-create-audit", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-mark-completed", next, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.QueryStage}</span>", RibbonStateChip(html), StringComparison.Ordinal);
        if (source == CaseQuerySource.Mail && staffMail)
        {
            Assert.Contains($"<strong data-next-label>{Frame.AnswerQuery}</strong>", next, StringComparison.Ordinal);
            var reply = Regex.Match(next, "<a[^>]*data-next-reply-query[^>]*>");
            Assert.True(reply.Success, "The Next action does not lead to the query's reply.");
            Assert.Contains($"href=\"/Inbox?open={messageId:D}", reply.Value, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("compose=reply", reply.Value, StringComparison.Ordinal);
            Assert.Contains($"correspondenceCaseReference={Reference}", reply.Value, StringComparison.Ordinal);
            Assert.Contains("markQueryDone=true", reply.Value, StringComparison.Ordinal);
            Assert.DoesNotContain("handler=MarkQueryDone", next, StringComparison.OrdinalIgnoreCase);
            return;
        }
        Assert.DoesNotContain("data-next-reply-query", next, StringComparison.Ordinal);
        Assert.Contains("handler=MarkQueryDone", next, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(CaseWorkspaceLabels.Queries.MarkDone, next, StringComparison.Ordinal);
        Assert.Contains(Frame.AnswerQuery, next, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Report sent Case with no open query reads Report sent and has no
    /// query step (operator, 11 October 2026).
    /// </summary>
    [Fact]
    public async Task AReportSentCaseWithoutAnOpenQueryReadsReportSentAndHasNoQueryStep()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportSent,
            AssignedEngineerId = Guid.NewGuid(),
            ReportSentEvidence = SentEvidence(InspectionSentAtUtc)
        };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        AssertNoNextActionCard(html);
        Assert.Contains($">{OperatorLabels.CaseStage(CaseLifecycleState.ReportSent)}</span>", RibbonStateChip(html), StringComparison.Ordinal);
    }

    /// <summary>
    /// Once Report sent is recorded, the Case's open tasks are the Next
    /// action, oldest first, each a jump to Tasks (operator, 6 October 2026);
    /// no line is drawn above them.
    /// </summary>
    [Fact]
    public async Task OpenTasksAreListedInTheNextActionOnceTheReportIsSent()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportSent,
            SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid(),
            ReportSentEvidence = SentEvidence(InspectionSentAtUtc)
        };
        Pegasus.Core.Tasks.CaseOpenTask[] openTasks =
        [
            new(Guid.NewGuid(), "Send the invoice to the Principal"),
            new(Guid.NewGuid(), "Phone the claimant")
        ];
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
            Substitute<IGetCasePageFrame>(services, new PageFrameWithOpenTasks(store, openTasks));
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var next = NextAction(html);
        var listStart = next.IndexOf("data-open-tasks>", StringComparison.Ordinal);
        Assert.True(listStart >= 0, "The Next action must list the open tasks.");
        var list = next[listStart..];
        Assert.True(
            list.IndexOf(openTasks[0].Description, StringComparison.Ordinal)
                < list.IndexOf(openTasks[1].Description, StringComparison.Ordinal),
            "The open tasks are listed oldest first.");
        foreach (var task in openTasks)
        {
            Assert.Contains($"data-open-task=\"{task.Id:D}\"", list, StringComparison.Ordinal);
            Assert.Contains(task.Description, list, StringComparison.Ordinal);
            // The row is the link: its description opens the dialog (v41 K3).
            Assert.Matches(
                $"<li class=\"blocker\" data-open-task=\"{task.Id:D}\">\\s*<a [^>]*data-dialog-open=\"case-tasks-dialog\"[^>]*><strong>{Regex.Escape(task.Description)}</strong></a>\\s*</li>",
                list);
        }
        // Each opens the Tasks dialog, with ?dialog=tasks drawing it open without script.
        Assert.Equal(openTasks.Length, Occurrences(list, "data-dialog-open=\"case-tasks-dialog\""));
        Assert.Contains("dialog=tasks", list, StringComparison.Ordinal);
        Assert.DoesNotContain("section-tasks", list, StringComparison.Ordinal);
    }

    /// <summary>
    /// A closed Case that still has an open task lists Archive greyed with the
    /// same sentence (operator, 6 October 2026).
    /// </summary>
    [Fact]
    public async Task OpenTasksGreyArchive()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.PrincipalCancelled,
            ReportSentEvidence = SentEvidence(InspectionSentAtUtc)
        };
        var condition = Pegasus.Core.Tasks.CaseTaskRules.OpenTasksBlockTerminal;
        using var host = new ReadingHost(store, services =>
            Substitute<IGetCasePageFrame>(
                services,
                new PageFrameWithOpenTasks(store, [new(Guid.NewGuid(), "Return the keys")])));

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");
        var bar = RecordBar(html);

        Assert.Contains($"<span class=\"menu-gated\" title=\"{condition}\" data-open-tasks-condition=\"{condition}\">", bar, StringComparison.Ordinal);
        Assert.Contains("disabled aria-disabled=\"true\" data-archive-case>", bar, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog-open=\"case-archive-dialog\"", bar, StringComparison.Ordinal);

        // The task remains, so the card is drawn, holding the task list.
        Assert.Contains("data-open-tasks>", NextAction(html), StringComparison.Ordinal);
    }

    /// <summary>
    /// A closed or archived Case with nothing left to do draws no Next action
    /// card, not one reading None with a Notes link (operator, 19 October
    /// 2026).
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.PrincipalCancelled, false)]
    [InlineData(CaseLifecycleState.CollisionEngineersRejected, false)]
    [InlineData(CaseLifecycleState.CreatedInError, false)]
    [InlineData(CaseLifecycleState.SourceEmailUnlinked, false)]
    [InlineData(CaseLifecycleState.ReportSent, true)]
    public async Task AClosedOrArchivedCaseDrawsNoNextActionCard(CaseLifecycleState state, bool archived)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = state,
            ReportSentEvidence = SentEvidence(InspectionSentAtUtc),
            Archive = archived
                ? new(InspectionSentAtUtc, ActionActor.SystemWorker("archiver"), "Archived for this test")
                : null
        };
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        AssertNoNextActionCard(html);
    }

    /// <summary>
    /// Generate report posted from the Inspection view makes the Inspection
    /// report, lands back on the Inspection view with that report marked to
    /// open once, and the Next action there moves on to its delivery
    /// (operator, 2 October 2026).
    /// </summary>
    [Fact]
    public async Task GenerateReportFromTheInspectionViewReturnsToItWithTheReportToOpen()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.InspectionAndAudit,
            AssignedEngineerId = Guid.NewGuid()
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        var reports = new ReportsPerWork(store.CaseId) { Inspection = null };
        var generator = new InspectionReportGenerator(reports, store.CaseId);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<IGetCaseHeader>(services, store);
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<IGenerateCaseReport>(services, generator);
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        }, keepDatabase: true);
        var caseId = store.CaseId.ToString("D");

        using var generated = await workspace.Client.PostAsync(
            $"/Cases/{caseId}?handler=GenerateReport&section=report",
            Form(
                workspace.AntiforgeryToken,
                ("id", caseId),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", store.LeaseToken),
                ("expectedCaseVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("view", "inspection")));

        Assert.Equal(HttpStatusCode.Redirect, generated.StatusCode);
        Assert.Equal($"/Cases/{caseId}?section=report&view=inspection", generated.Headers.Location?.OriginalString);
        Assert.Equal(CaseWorkSelector.Primary, Assert.Single(generator.Requests).Work);

        var arrived = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, generated.Headers.Location!.OriginalString));
        var report = Section(arrived, "section-report-title");
        Assert.Matches(
            "<a[^>]*data-report-artifact=\"AssessmentReport\"[^>]*data-open-on-arrival=\"true\"",
            report);
        Assert.Contains($"generationId={reports.Inspection!.Id:D}", report, StringComparison.Ordinal);
        Assert.Contains("view=inspection", report, StringComparison.Ordinal);
        var next = NextAction(arrived);
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", next, StringComparison.Ordinal);

        var later = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{caseId}?section=report&view=inspection"));
        Assert.DoesNotContain("data-open-on-arrival=\"true\"", later, StringComparison.Ordinal);
    }

    /// <summary>
    /// While the Inspection report is not ready, the Inspection view's Next
    /// action is that report's own first blocker and its Report not ready
    /// card lists every one, each linking to its section in the Inspection
    /// view (operator, 2 October 2026; 8 October 2026).
    /// </summary>
    [Fact]
    public async Task TheInspectionViewListsTheInspectionReportsBlockers()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.InspectionAndAudit,
            AssignedEngineerId = Guid.NewGuid()
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId) { Inspection = null });
            Substitute<ICaseReportSnapshotSource>(services, store);
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection");
        var next = NextAction(html);
        var card = ReportNotReadyRegex().Match(html);

        Assert.True(card.Success, "The Report not ready card is not rendered.");
        Assert.DoesNotContain("data-report-not-ready", next, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(next, "data-next-label"));
        Assert.Matches("(?s)data-next-step data-report-blocker=\"[a-z-]+\".*?href=\"[^\"]*view=inspection#section-", next);
        var blockerLinks = Regex.Matches(card.Value, "data-report-blocker=\"[a-z-]+\".*?href=\"([^\"]+)\"", RegexOptions.Singleline);
        Assert.NotEmpty(blockerLinks);
        Assert.All(blockerLinks, link => Assert.Contains("view=inspection#section-", link.Groups[1].Value, StringComparison.Ordinal));
    }

    /// <summary>
    /// The Inspection report already sent is generated and sent
    /// again from the Inspection view when needed (operator, 2 October 2026):
    /// each command posted from it reaches the report use cases on the
    /// Inspection's own work and lands back on the Inspection view's Report.
    /// </summary>
    [Fact]
    public async Task TheInspectionReportIsGeneratedAndSentAgainFromTheInspectionView()
    {
        var store = AuditedCase();
        var commands = new RecordingReportCommands();
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<IGenerateCaseReport>(services, commands);
            Substitute<ISendCaseReport>(services, commands);
        }, keepDatabase: true);
        var caseId = store.CaseId.ToString("D");
        var version = store.CaseVersion.ToString(CultureInfo.InvariantCulture);

        async Task PostFromTheInspectionViewAsync(string handler, string? dialog, params (string Name, string Value)[] fields)
        {
            using var posted = await workspace.Client.PostAsync(
                $"/Cases/{caseId}?handler={handler}&section=report",
                Form(workspace.AntiforgeryToken, [("id", caseId), .. fields, ("view", "inspection")]));

            Assert.Equal(HttpStatusCode.Redirect, posted.StatusCode);
            Assert.Equal(
                $"/Cases/{caseId}?section=report&view=inspection{(dialog is null ? string.Empty : $"&dialog={dialog}")}",
                posted.Headers.Location?.OriginalString);
        }

        await PostFromTheInspectionViewAsync(
            "GenerateReport",
            dialog: null,
            ("operationKey", Guid.NewGuid().ToString("N")),
            ("editLeaseToken", store.LeaseToken),
            ("expectedCaseVersion", version));
        // The recording fake refuses the send once it has the request, and a
        // refused send lands back with the Send report dialog reopened on its
        // notice (v48 item N), still on the Inspection view's Report.
        await PostFromTheInspectionViewAsync(
            "SendReport",
            dialog: "send-report",
            ("operationKey", Guid.NewGuid().ToString("N")),
            ("editLeaseToken", store.LeaseToken),
            ("expectedCaseVersion", version),
            ("generationId", Guid.NewGuid().ToString("D")),
            ("expectedGenerationVersion", "1"),
            ("coveringMessage", "Please find attached our report."),
            ("toRecipients", "handler@principal.example"));

        Assert.Equal(2, commands.Calls.Count);
        Assert.Equal(CaseWorkSelector.Primary, Assert.IsType<GenerateCaseReportRequest>(commands.Calls[0]).Work);
        Assert.Equal(CaseWorkSelector.Primary, Assert.IsType<SendCaseReportRequest>(commands.Calls[1]).Work);
    }

    /// <summary>
    /// Mark report sent from the Inspection view marks the Inspection's own
    /// work and lands back on that view's Report section.
    /// </summary>
    [Fact]
    public async Task MarkReportSentFromTheInspectionViewReturnsToItsReport()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.InspectionAndAudit
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ILinkReportEvidence>(services, store));

        using var linked = await workspace.PostAsync(
            "Tasks?handler=LinkReportEvidence",
            workspace.MutationForm(
                "link-evidence",
                "Report sent",
                ("evidenceId", Guid.NewGuid().ToString("D")),
                ("view", "inspection")));

        Assert.Equal(HttpStatusCode.Redirect, linked.StatusCode);
        Assert.Equal(
            $"/Cases/{store.CaseId:D}?section=report&view=inspection",
            linked.Headers.Location?.OriginalString);
        Assert.Equal(CaseWorkSelector.Primary, Assert.Single(store.EvidenceLinks).Work);
    }

    private static string ViewsCard(string html)
    {
        var start = html.IndexOf("data-case-views>", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Views card is not rendered.");
        var end = html.IndexOf("</section>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    private static string ViewRow(string card, string key)
    {
        var start = card.IndexOf($"data-case-view-row=\"{key}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The {key} view row is not rendered.");
        var end = card.IndexOf("</div>", start, StringComparison.Ordinal);
        return card[start..end];
    }

    /// <summary>The aside's Next action card.</summary>
    private static string NextAction(string html)
    {
        var card = NextActionRegex().Match(html);
        Assert.True(card.Success, "The Next action card is not rendered.");
        return card.Value;
    }

    /// <summary>The aside draws no Next action card at all.</summary>
    private static void AssertNoNextActionCard(string html)
    {
        Assert.False(NextActionRegex().IsMatch(html), "A Next action card is rendered.");
        Assert.DoesNotContain("data-next-action", html, StringComparison.Ordinal);
    }

    /// <summary>The report card's status line.</summary>
    private static string ReportStatus(string report)
    {
        var start = report.IndexOf("data-report-status", StringComparison.Ordinal);
        Assert.True(start >= 0, "The report card's status is not rendered.");
        var end = report.IndexOf("</div>", start, StringComparison.Ordinal);
        return report[start..end];
    }

    /// <summary>The store's page frame with the open tasks the frame reads once Report sent is recorded.</summary>
    private sealed class PageFrameWithOpenTasks(
        RecordingCaseDetailsStore store,
        IReadOnlyList<Pegasus.Core.Tasks.CaseOpenTask> openTasks) : IGetCasePageFrame
    {
        public async Task<CasePageFrame?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken) =>
            await ((IGetCasePageFrame)store).ExecuteAsync(query, cancellationToken) is { } frame
                ? frame with { OpenTasks = openTasks }
                : null;
    }

    /// <summary>
    /// Staff reads that count the sign-off list reads, the assigned Engineer's
    /// name reads and the summary reads of that Engineer a name never needs.
    /// </summary>
    private sealed class CountingStaffAccounts(Guid engineerId, string userName) : IStaffAccountQueries
    {
        private int engineerNameReads;
        private int signOffListReads;
        private int summaryReads;

        public int EngineerNameReads => Volatile.Read(ref engineerNameReads);

        public int SignOffListReads => Volatile.Read(ref signOffListReads);

        public int SummaryReads => Volatile.Read(ref summaryReads);

        public Task<IReadOnlyDictionary<Guid, string>> GetNamesAsync(
            IReadOnlyCollection<Guid> staffIds,
            CancellationToken cancellationToken)
        {
            if (!staffIds.Contains(engineerId))
            {
                return Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
            }

            Interlocked.Increment(ref engineerNameReads);
            return Task.FromResult<IReadOnlyDictionary<Guid, string>>(
                new Dictionary<Guid, string> { [engineerId] = userName });
        }

        public Task<IReadOnlyList<SignOffEngineerProfile>> ListSignOffEngineersAsync(
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref signOffListReads);
            return Task.FromResult<IReadOnlyList<SignOffEngineerProfile>>([]);
        }

        public Task<StaffAccountSummary?> GetAsync(Guid staffId, CancellationToken cancellationToken)
        {
            if (staffId == engineerId)
            {
                Interlocked.Increment(ref summaryReads);
            }

            return Task.FromResult<StaffAccountSummary?>(null);
        }

        public Task<IReadOnlyList<StaffAccountSummary>> GetManyAsync(
            IReadOnlyCollection<Guid> staffIds,
            CancellationToken cancellationToken)
        {
            if (staffIds.Contains(engineerId))
            {
                Interlocked.Increment(ref summaryReads);
            }

            return Task.FromResult<IReadOnlyList<StaffAccountSummary>>([]);
        }

        public Task<StaffAccountQuerySlice> ListAsync(int offset, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(new StaffAccountQuerySlice([], false));

        public Task<SignOffSignature?> GetSignOffSignatureAsync(Guid staffId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");
    }

    /// <summary>A reading client with the recording store and any further substitutions.</summary>
    private sealed class ReadingHost : IDisposable
    {
        private readonly IntakeWebApplicationFactory baseFactory = new();
        private readonly WebApplicationFactory<Program> factory;

        public ReadingHost(RecordingCaseDetailsStore store, Action<IServiceCollection>? substitute = null)
        {
            factory = baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    Substitute<IGetCaseEditBasis>(services, store);
                    SubstituteDetailsPageReaders(services, store);
                    substitute?.Invoke(services);
                }));
            Client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("https://localhost")
            });
        }

        public HttpClient Client { get; }

        public async Task<string> ReadAsync(string path) =>
            WebUtility.HtmlDecode(await GetHtmlAsync(Client, path));

        public void Dispose()
        {
            Client.Dispose();
            factory.Dispose();
            baseFactory.Dispose();
        }
    }

    /// <summary>
    /// Each work's current generation: the Audit's for the current work, the
    /// Inspection's for the primary one. Only the reads the Case page makes
    /// are answered.
    /// </summary>
    // The other work's report is in the send dialog only: an unticked Files
    // row naming its generation, with its version beside it (v48 item D).
    private static void AssertOffersOnlyTheOtherReportsChoice(string send, CaseReportGenerationRecord other)
    {
        var id = other.Id.ToString("D");
        Assert.Matches(
            $"<input type=\"checkbox\" id=\"report-attach-other\" name=\"secondGenerationId\" value=\"{id}\"\\s+data-report-attach-other-report[^>]*/>",
            send);
        Assert.DoesNotMatch(
            $"<input type=\"checkbox\" id=\"report-attach-other\"[^>]*checked",
            send);
        Assert.Contains(
            $"<input type=\"hidden\" name=\"secondExpectedGenerationVersion\" value=\"{other.Version}\" />",
            send,
            StringComparison.Ordinal);
        Assert.Single(Regex.Matches(send, $"name=\"secondGenerationId\" value=\"{Regex.Escape(id)}\""));
    }

    /// <summary>The Send report dialog's markup (v48), backdrop to its form's close.</summary>
    private static string SendDialog(string html)
    {
        var start = html.IndexOf("id=\"case-send-report-dialog\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Send report dialog is not rendered.");
        var end = html.IndexOf("</form>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    /// <summary>
    /// The Original report card (v48 items I–M; operator, 4 November 2026):
    /// on the Audit view of an Inspection + Audit Case, after Figures, the
    /// Inspection report as generated: its printed repair cost, its salvage
    /// value as it was a Total loss, and its Engineer's Value with the guide
    /// its basis card came from, money as Figures draws it. The guide is the
    /// one the snapshot froze: a card re-applied since names
    /// another guide, and the card still reads the frozen one and no
    /// valuation. The Inspection view draws no card.
    /// </summary>
    [Fact]
    public async Task TheAuditViewDrawsTheInspectionReportsFiguresAsTheOriginalReportCard()
    {
        var store = AuditedCase();
        var reports = new ReportsPerWork(store.CaseId);
        var inspection = reports.Inspection!;
        var appliedId = Guid.NewGuid();
        var guideId = Guid.NewGuid();
        reports.Inspection = inspection with
        {
            Snapshot = inspection.Snapshot with
            {
                EngineerValue = 5000m,
                AppliedValuationId = appliedId,
                EngineerValueGuide = Pegasus.Core.Assessment.ValuationSource.Cazana,
                Report = inspection.Snapshot.Report with
                {
                    Outcome = AssessmentReportOutcome.TotalLoss,
                    EngineerValue = 5000m,
                    SalvageCategory = "S",
                    SalvageValue = 1250m
                }
            }
        };
        // The live rows now name Glass's: the Engineer re-applied another card.
        var valuations = new ValuationLists(store.CaseId, appliedId, guideId, Pegasus.Core.Assessment.ValuationSource.Glasses);
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<Pegasus.Core.Assessment.IListAppliedValuations>(services, valuations);
            Substitute<Pegasus.Core.Assessment.IListCaseValuations>(services, valuations);
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var cardAt = html.IndexOf("<section class=\"panel context-card\" data-original-report>", StringComparison.Ordinal);
        Assert.True(cardAt > html.IndexOf("data-figures>", StringComparison.Ordinal), "Original report must follow Figures.");
        var card = html[cardAt..html.IndexOf("</section>", cardAt, StringComparison.Ordinal)];
        Assert.Contains($"<h2>{Frame.OriginalReport}</h2>", card, StringComparison.Ordinal);
        var gross = string.Create(CultureInfo.GetCultureInfo("en-GB"), $"£{inspection.Snapshot.Costs.Printed.Gross:N2}");
        Assert.Contains($"<dt>{Frame.RepairCostIncVat}</dt><dd class=\"mono\" data-original-repair-cost>{gross}</dd>", card, StringComparison.Ordinal);
        Assert.Contains($"<dt>{CaseWorkspaceLabels.Settlement.SalvageValue}</dt><dd class=\"mono\" data-original-salvage-value>£1,250.00</dd>", card, StringComparison.Ordinal);
        Assert.Contains($"<dt>{Frame.EngineersValue}</dt><dd class=\"mono\" data-original-engineers-value>£5,000.00 (Cazana)</dd>", card, StringComparison.Ordinal);
        // The settlement the Total loss report printed: pre-accident value less salvage.
        Assert.Contains($"<dt>{CaseWorkspaceLabels.Settlement.RecommendedSettlement}</dt><dd class=\"mono\" data-original-settlement>£3,750.00</dd>", card, StringComparison.Ordinal);
        Assert.True(
            card.IndexOf("data-original-engineers-value", StringComparison.Ordinal)
                < card.IndexOf("data-original-settlement", StringComparison.Ordinal),
            "Settlement follows the Engineer's Value.");
        Assert.DoesNotContain(CaseWorkSelector.Primary, valuations.AppliedReads);
        Assert.DoesNotContain(CaseWorkSelector.Primary, valuations.CardReads);
        Assert.DoesNotContain("id=\"section-original-report\"", html, StringComparison.Ordinal);

        var inspectionHtml = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection");
        Assert.DoesNotContain("data-original-report", inspectionHtml, StringComparison.Ordinal);
    }

    private static readonly ReportGuideSources CazanaOnly = new([Pegasus.Core.Assessment.ValuationSource.Cazana]);

    private static readonly ReportGuideSources CazanaAndGlasses =
        new([Pegasus.Core.Assessment.ValuationSource.Cazana, Pegasus.Core.Assessment.ValuationSource.Glasses]);

    /// <summary>
    /// A snapshot frozen before the guide was kept names its guide
    /// only when its report was taken from a single guide; with two, the
    /// Engineer's Value is drawn without brackets.
    /// </summary>
    [Fact]
    public async Task AnOlderSnapshotNamesItsGuideOnlyWhenItHeldOne()
    {
        var store = AuditedCase();
        var reports = new ReportsPerWork(store.CaseId);
        var inspection = reports.Inspection!;
        var snapshot = inspection.Snapshot with
        {
            EngineerValue = 5000m,
            AppliedValuationId = Guid.NewGuid(),
            EngineerValueGuide = null,
        };
        var valuations = new ValuationLists(store.CaseId, Guid.NewGuid(), Guid.NewGuid(), Pegasus.Core.Assessment.ValuationSource.Glasses);
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<Pegasus.Core.Assessment.IListAppliedValuations>(services, valuations);
            Substitute<Pegasus.Core.Assessment.IListCaseValuations>(services, valuations);
        });

        reports.Inspection = inspection with
        {
            Snapshot = snapshot with { Guides = CazanaOnly }
        };
        Assert.Contains(
            "data-original-engineers-value>£5,000.00 (Cazana)</dd>",
            await host.ReadAsync($"/Cases/{store.CaseId:D}"),
            StringComparison.Ordinal);

        reports.Inspection = inspection with
        {
            Snapshot = snapshot with { Guides = CazanaAndGlasses }
        };
        Assert.Contains(
            "data-original-engineers-value>£5,000.00</dd>",
            await host.ReadAsync($"/Cases/{store.CaseId:D}"),
            StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkSelector.Primary, valuations.AppliedReads);
    }

    /// <summary>
    /// The card's rows follow the report: a Repairable Inspection report has
    /// no Salvage value row, and a typed Engineer's Value names no guide;
    /// before any Inspection report exists the card draws the absent glyph.
    /// A Case without its Audit has no card and reads no valuation.
    /// </summary>
    [Fact]
    public async Task TheOriginalReportCardFollowsTheReportItReads()
    {
        var store = AuditedCase();
        var reports = new ReportsPerWork(store.CaseId);
        reports.Inspection = reports.Inspection! with
        {
            Snapshot = reports.Inspection!.Snapshot with { EngineerValue = 4200m, AppliedValuationId = null }
        };
        var valuations = new ValuationLists(store.CaseId, Guid.NewGuid(), Guid.NewGuid(), Pegasus.Core.Assessment.ValuationSource.Glasses);
        using (var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<Pegasus.Core.Assessment.IListAppliedValuations>(services, valuations);
            Substitute<Pegasus.Core.Assessment.IListCaseValuations>(services, valuations);
        }))
        {
            var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");
            var cardAt = html.IndexOf("data-original-report>", StringComparison.Ordinal);
            Assert.True(cardAt >= 0, "The Audit view draws the Original report card.");
            var card = html[cardAt..html.IndexOf("</section>", cardAt, StringComparison.Ordinal)];
            Assert.DoesNotContain("data-original-salvage-value", card, StringComparison.Ordinal);
            Assert.DoesNotContain("data-original-settlement", card, StringComparison.Ordinal);
            Assert.Contains("data-original-engineers-value>£4,200.00</dd>", card, StringComparison.Ordinal);
            // A typed value names no calculation row, so it names no guide.
            Assert.DoesNotContain(CaseWorkSelector.Primary, valuations.AppliedReads);

            reports.Inspection = null;
            var without = await host.ReadAsync($"/Cases/{store.CaseId:D}");
            var absentAt = without.IndexOf("data-original-report>", StringComparison.Ordinal);
            Assert.True(absentAt >= 0, "The card is drawn before an Inspection report exists.");
            var absent = without[absentAt..without.IndexOf("</section>", absentAt, StringComparison.Ordinal)];
            Assert.Contains("<dd class=\"mono absent\" data-original-repair-cost>—</dd>", absent, StringComparison.Ordinal);
            Assert.Contains("<dd class=\"mono absent\" data-original-engineers-value>—</dd>", absent, StringComparison.Ordinal);
            Assert.DoesNotContain("data-original-salvage-value", absent, StringComparison.Ordinal);
            Assert.DoesNotContain("data-original-settlement", absent, StringComparison.Ordinal);
        }

        var single = new RecordingCaseDetailsStore { SummaryCaseType = CaseType.InspectionAndAudit };
        var singleValuations = new ValuationLists(single.CaseId, Guid.NewGuid(), Guid.NewGuid(), Pegasus.Core.Assessment.ValuationSource.Glasses);
        using var singleHost = new ReadingHost(single, services =>
        {
            Substitute<Pegasus.Core.Assessment.IListAppliedValuations>(services, singleValuations);
            Substitute<Pegasus.Core.Assessment.IListCaseValuations>(services, singleValuations);
        });
        Assert.DoesNotContain("data-original-report", await singleHost.ReadAsync($"/Cases/{single.CaseId:D}"), StringComparison.Ordinal);
        Assert.Empty(singleValuations.AppliedReads);
        Assert.Empty(singleValuations.CardReads);
    }

    /// <summary>
    /// The primary work's one applied valuation and the guide card it was
    /// calculated from, answering only the reads the card makes.
    /// </summary>
    private sealed class ValuationLists(Guid caseId, Guid appliedId, Guid guideId, Pegasus.Core.Assessment.ValuationSource source)
        : Pegasus.Core.Assessment.IListAppliedValuations, Pegasus.Core.Assessment.IListCaseValuations
    {
        public List<CaseWorkSelector> AppliedReads { get; } = [];

        public List<CaseWorkSelector> CardReads { get; } = [];

        Task<IReadOnlyList<Pegasus.Core.Assessment.AppliedValuation>> Pegasus.Core.Assessment.IListAppliedValuations.ExecuteAsync(
            Guid forCase, CaseWorkSelector work, CancellationToken cancellationToken)
        {
            AppliedReads.Add(work);
            var calculation = new Pegasus.Core.Assessment.ValuationCalculation(5000m, false, 0m, 5000m, null, 0m, [], 0m, 0m, 5000m);
            return Task.FromResult<IReadOnlyList<Pegasus.Core.Assessment.AppliedValuation>>(
            [
                new(appliedId, caseId, 3, guideId, InspectionSentAtUtc, calculation, 5000m, "test", InspectionSentAtUtc, "Applied.", "test")
            ]);
        }

        Task<decimal?> Pegasus.Core.Assessment.IListAppliedValuations.SuggestedPriorTotalLossAsync(
            Guid forCase, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<decimal?>(null);

        Task<IReadOnlyList<Pegasus.Core.Assessment.CaseValuation>> Pegasus.Core.Assessment.IListCaseValuations.ExecuteAsync(
            Guid forCase, CaseWorkSelector work, CancellationToken cancellationToken)
        {
            CardReads.Add(work);
            return Task.FromResult<IReadOnlyList<Pegasus.Core.Assessment.CaseValuation>>(
            [
                new(guideId, caseId, new(source, new DateOnly(2031, 5, 1), new TimeOnly(9, 0), null, 5000m, 4500m), "test", InspectionSentAtUtc)
            ]);
        }
    }

    /// <summary>
    /// Each work's report sends Graph accepted whose Sent item is not yet
    /// observed, as the send history counts them.
    /// </summary>
    internal sealed class SendsPerWork : ICaseReportSendHistoryQueries
    {
        public int Inspection { get; set; }

        public int Audit { get; set; }

        public Task<CaseReportSendHistory> GetAsync(
            Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult(new CaseReportSendHistory(
                0, null, work == CaseWorkSelector.Primary ? Inspection : Audit));
    }

    internal sealed class ReportsPerWork(Guid caseId) : ICaseReportGenerationStore
    {
        /// <summary>The Audit's current generation; null while it has none.</summary>
        public CaseReportGenerationRecord? Audit { get; set; } = Generation(caseId, AuditReference, CaseWorkKind.Audit);

        /// <summary>The Inspection's current generation; null while it has none.</summary>
        public CaseReportGenerationRecord? Inspection { get; set; } = Generation(caseId, Reference, CaseWorkKind.Primary);

        public List<CaseWorkSelector> CurrentReads { get; } = [];

        public Task<CaseReportGenerationRecord?> GetCurrentAsync(
            ActionActor actor, Guid id, CaseWorkSelector work, CancellationToken cancellationToken)
        {
            CurrentReads.Add(work);
            return Task.FromResult(work == CaseWorkSelector.Primary ? Inspection : Audit);
        }

        public Task<CaseReportGenerationRecord> GetForDeliveryAsync(
            SendCaseReportRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseReportGenerationRecord?> GetAsync(
            ActionActor actor, Guid id, Guid generationId, CancellationToken cancellationToken) =>
            Task.FromResult(
                generationId == Inspection?.Id ? Inspection : generationId == Audit?.Id ? Audit : null);

        public Task<IReadOnlyList<CaseReportGenerationRecord>> ListAsync(
            ActionActor actor, Guid id, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CaseReportGenerationRecord>>(
                (work == CaseWorkSelector.Primary ? Inspection : Audit) is { } current ? [current] : []);

        public Task<CaseReportFreezeResult> FreezeAsync(
            FreezeCaseReportGenerationRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseReportGenerationRecord> ConfirmArtifactAsync(
            ConfirmCaseReportArtifactRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseReportGenerationRecord> RecordArtifactOutcomeAsync(
            RecordCaseReportArtifactOutcomeRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> MarkStaleAsync(Guid id, string reasonCode, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public Task RecordDraftPreviewedAsync(
            RecordCaseReportDraftPreviewedRequest request, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        /// <summary>One confirmed, stored generation of <paramref name="kind"/>'s work, referenced <paramref name="reference"/>.</summary>
        public static CaseReportGenerationRecord Generation(Guid caseId, string reference, CaseWorkKind kind)
        {
            var input = AssessmentReportDraftWebTests.ReadyInput(caseId);
            var report = AssessmentReportProjection.Project(input).Snapshot!;
            var generationId = Guid.NewGuid();
            var snapshot = new CaseReportGenerationSnapshot(
                caseId, 0, reference, "operation-1", CaseReportActor.None, InspectionSentAtUtc,
                Guid.NewGuid(), new string('a', 64), "image/png", input.CurrentEstimate!.SpecificationId, input.CurrentEstimate.Version,
                report.Costs, report.EngineerValue, Guid.NewGuid(),
                report.Content, report.Guides, report.ReportDate,
                report.AgreedFee, report.FeeDescriptionLines, [], [],
                AssessmentReportContract.TemplateVersion, "fake", report)
            {
                CurrentEstimate = input.CurrentEstimate
            };
            return new(
                generationId, caseId, 0, 1, new string('b', 64), snapshot,
                AssessmentReportContract.TemplateVersion, "fake",
                CaseReportGenerationState.Confirmed, InspectionSentAtUtc, null,
                [
                    new(
                        Guid.NewGuid(), generationId, CaseReportArtifactKind.AssessmentReport,
                        CaseReportArtifactStatus.Confirmed, "operation-1",
                        Guid.NewGuid(), Guid.NewGuid(), new string('c', 64), 3,
                        reference + "_report.pdf", "application/pdf",
                        null, null, null, null),
                ])
            {
                WorkId = kind == CaseWorkKind.Primary ? caseId : Guid.NewGuid(),
                WorkKind = kind
            };
        }
    }

    /// <summary>The Create audit use case, recorded rather than run.</summary>
    private sealed class RecordingCreateAudit : ICreateAudit
    {
        public List<CreateAuditRequest> Requests { get; } = [];

        public AuditRefusal? Refusal { get; set; }

        public Task<CreateAuditResult> ExecuteAsync(CreateAuditRequest request, CancellationToken cancellationToken)
        {
            if (Refusal is { } refusal)
            {
                throw new AuditCreationException(request.CaseId, refusal);
            }
            Requests.Add(request);
            return Task.FromResult(new CreateAuditResult(
                new CaseIdentity(request.CaseId, "QDOS", 2031, 42, Reference),
                Guid.NewGuid(),
                AuditReference,
                false));
        }
    }

    /// <summary>Generate report on the Inspection work: stores one confirmed generation as the Inspection's current one.</summary>
    private sealed class InspectionReportGenerator(ReportsPerWork reports, Guid caseId) : IGenerateCaseReport
    {
        public List<GenerateCaseReportRequest> Requests { get; } = [];

        public Task<CaseReportGenerationResult> ExecuteAsync(
            GenerateCaseReportRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            reports.Inspection = ReportsPerWork.Generation(caseId, Reference, CaseWorkKind.Primary);
            return Task.FromResult(new CaseReportGenerationResult(
                CaseReportGenerationOutcome.Generated, reports.Inspection, []));
        }
    }

    /// <summary>
    /// The report use cases, recorded rather than run: each refuses after
    /// recording, the way a use case states its own refusal, so the page
    /// answers with its redirect.
    /// </summary>
    private sealed class RecordingReportCommands
        : IGenerateCaseReport, ISendCaseReport
    {
        public List<object> Calls { get; } = [];

        public Task<CaseReportGenerationResult> ExecuteAsync(
            GenerateCaseReportRequest request, CancellationToken cancellationToken)
        {
            Calls.Add(request);
            throw new InvalidOperationException("Recorded.");
        }

        public Task<StaffMailOperation> ExecuteAsync(
            SendCaseReportRequest request, CancellationToken cancellationToken)
        {
            Calls.Add(request);
            throw new InvalidOperationException("Recorded.");
        }
    }
}
