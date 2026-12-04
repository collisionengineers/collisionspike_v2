using System.Net;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;
using TaskLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.Tasks;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Tasks page: the manual chase is covered beside the workspace tests; these cover the case
/// task lifecycle and the report-Sent evidence links.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseTasksWebTests
{
    [Fact]
    public async Task TasksPageBindsReportEvidenceLinks()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ILinkReportEvidence>(services, store);
            Substitute<IUnlinkReportEvidence>(services, store);
        });
        var evidenceId = Guid.NewGuid();
        using var linked = await workspace.PostAsync(
            "Tasks?handler=LinkReportEvidence",
            workspace.MutationForm("link-evidence", "Report sent", ("evidenceId", evidenceId.ToString("D"))));
        using var unlinked = await workspace.PostAsync(
            "Tasks?handler=UnlinkReportEvidence",
            workspace.MutationForm("unlink-evidence", "Wrong message", ("evidenceId", evidenceId.ToString("D"))));

        AssertPrg(linked, store.CaseId);
        AssertPrg(unlinked, store.CaseId);
        var link = Assert.Single(store.EvidenceLinks);
        var unlink = Assert.Single(store.EvidenceUnlinks);
        AssertLeasedMutation(workspace, link, "link-evidence", "Report sent");
        AssertLeasedMutation(workspace, unlink, "unlink-evidence", "Wrong message");
        Assert.Equal(evidenceId, link.EvidenceId);
        Assert.Equal(evidenceId, unlink.EvidenceId);
    }
    /// <summary>
    /// Inspection address: the recorded value and, in edit
    /// context, an editor for it. The record renders every section
    /// at once, so the Inspection section no longer carries a whole-record
    /// form of its own — its control is associated with the one record form,
    /// which is the only entry for `inspectionAddress`, and that one form
    /// still carries every editable value the Case save writes.
    /// </summary>
    [Fact]
    public async Task InspectionAddressEditorContributesTheOnlyAddressEntryToTheRecordForm()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<Pegasus.Core.Address.IInspectionAddressChoicesQueries>(services, store));

        var page = await GetHtmlAsync(
            workspace.Client,
            $"/Cases/{store.CaseId:D}?section=inspection");

        Assert.Contains("1 Depot Road", page, StringComparison.Ordinal);
        Assert.DoesNotContain("case-inspection-address-form", page, StringComparison.Ordinal);
        Assert.Contains(
            "id=\"inspection-address\" class=\"fi\" name=\"inspectionAddress\" form=\"case-edit-form\"",
            page,
            StringComparison.Ordinal);
        Assert.Equal(
            1,
            page.Split("name=\"inspectionAddress\"", StringSplitOptions.None).Length - 1);

        var formStart = page.IndexOf("id=\"case-edit-form\"", StringComparison.Ordinal);
        Assert.True(formStart >= 0, "The record edit form is not rendered.");
        var html = page[formStart..];
        Assert.Contains($"/Cases/{store.CaseId:D}?handler=Save", page, StringComparison.Ordinal);
        foreach (var field in new[]
        {
            "claimantName",
            "claimantContactNumber",
            "claimantAddress",
            "claimNumber",
            "vehicleRegistration",
            "vehicleMake",
            "vehicleModel",
            "vehicleMileage",
            "vehicleMileageUnit",
            "accidentCircumstances",
            "incidentDate",
            "dueBy",
            "claimSourceContactName",
            "claimSourceContactTelephone",
            "claimSourceContactEmail",
            "vatStatus",
            "inspectionDate",
            "inspectionDeadline",
            "storageLocation"
        })
        {
            Assert.Contains($"name=\"{field}\"", html, StringComparison.Ordinal);
        }
        Assert.Equal(
            1,
            html.Split("name=\"vehicleMileageUnit\"", StringSplitOptions.None).Length - 1);
        Assert.Contains(
            "<select id=\"edit-mileage-unit\" class=\"fi\" name=\"vehicleMileageUnit\" form=\"case-edit-form\" data-typed-with=\"edit-mileage\">",
            html,
            StringComparison.Ordinal);

        Assert.Contains("name=\"storageLocation\" form=\"case-edit-form\"", page, StringComparison.Ordinal);
        var imageBased = page.IndexOf("value=\"ImageBasedAssessment\"", StringComparison.Ordinal);
        var claimant = page.IndexOf("value=\"ClaimantAddress\"", StringComparison.Ordinal);
        var repairer = page.IndexOf("value=\"RepairerLocation\"", StringComparison.Ordinal);
        var storage = page.IndexOf("value=\"StorageLocation\"", StringComparison.Ordinal);
        var previous = page.IndexOf("value=\"PreviousAddress\"", StringComparison.Ordinal);
        var manual = page.IndexOf("value=\"ManualEntry\"", StringComparison.Ordinal);
        // A choice the Case can take is offered plainly, in the resolution's
        // order; one it cannot take (this Case records no claimant or repairer
        // address) is absent, never disabled with a suffix (v36 item H,
        // 9 October 2026).
        Assert.True(imageBased >= 0 && imageBased < storage && storage < previous && previous < manual);
        Assert.Equal(-1, claimant);
        Assert.Equal(-1, repairer);
        var storageOption = WebUtility.HtmlDecode(
            page[storage..page.IndexOf("</option>", storage, StringComparison.Ordinal)]);
        Assert.DoesNotContain("disabled", storageOption, StringComparison.Ordinal);
        Assert.DoesNotContain(" · not recorded", page, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Principal's reviewed inspection locations are offered at Inspect at
    /// by their own names, between Storage location and the previous
    /// addresses (operator, 16 October 2026). Nothing is chosen for staff: no
    /// location is selected and the address input keeps the recorded address.
    /// </summary>
    [Fact]
    public async Task ReviewedLocationsAreOfferedByNameBetweenStorageAndPreviousAndNeverPreselected()
    {
        var store = new RecordingCaseDetailsStore
        {
            DirectoryInspectionLocations =
            [
                new(Guid.NewGuid(), "Alpha Body Centre", "1 Test Street, Testtown TE1 1ST"),
                new(Guid.NewGuid(), "Beta Yard", "2 Test Street, Testtown TE2 2ST")
            ]
        };
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<Pegasus.Core.Address.IInspectionAddressChoicesQueries>(services, store));

        var page = await GetHtmlAsync(
            workspace.Client,
            $"/Cases/{store.CaseId:D}?section=inspection");

        var storage = page.IndexOf("value=\"StorageLocation\"", StringComparison.Ordinal);
        var alpha = page.IndexOf("value=\"DirectoryLocation\"", StringComparison.Ordinal);
        var beta = page.IndexOf("value=\"DirectoryLocation\"", alpha + 1, StringComparison.Ordinal);
        var previous = page.IndexOf("value=\"PreviousAddress\"", StringComparison.Ordinal);
        Assert.True(storage >= 0 && storage < alpha && alpha < beta && beta < previous);
        string Option(int start) => WebUtility.HtmlDecode(
            page[start..(page.IndexOf("</option>", start, StringComparison.Ordinal) + "</option>".Length)]);
        foreach (var (start, name, address) in new[]
        {
            (alpha, "Alpha Body Centre", "1 Test Street, Testtown TE1 1ST"),
            (beta, "Beta Yard", "2 Test Street, Testtown TE2 2ST")
        })
        {
            var option = Option(start);
            Assert.Contains($"data-address=\"{address}\"", option, StringComparison.Ordinal);
            Assert.EndsWith($">{name}</option>", option, StringComparison.Ordinal);
            Assert.DoesNotContain("selected", option, StringComparison.Ordinal);
        }
        var manual = page.IndexOf("value=\"ManualEntry\"", StringComparison.Ordinal);
        Assert.Contains("selected=\"selected\"", Option(manual), StringComparison.Ordinal);
        var input = page.IndexOf("id=\"inspection-address\"", StringComparison.Ordinal);
        Assert.Contains(
            "value=\"1 Depot Road\"",
            page[input..page.IndexOf("/>", input, StringComparison.Ordinal)],
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The Overview editor writes the same editable values, so it must carry the
    /// claimant's own contact number and address too: the Case save replaces the
    /// submitted section whole, so anything the form omits would be cleared.
    /// </summary>
    [Fact]
    public async Task OverviewEditorAlsoPostsTheClaimantContactNumberAndAddress()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, _ => { });

        var html = await workspace.GetWorkspaceAsync();

        Assert.Contains("name=\"claimantContactNumber\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"claimantAddress\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"storageLocation\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Notes: entries carry the date, the clock time and the
    /// actor, and both writing actions post the handlers the case already has.
    /// </summary>
    [Fact]
    public async Task AddNoteStaysInNotesAndRecordChaseIsAnActionsItemAgainstTheExistingHandlers()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, _ => { });

        var html = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=notes");

        Assert.Contains($"/Cases/{store.CaseId:D}/Tasks?handler=AddNote", html, StringComparison.Ordinal);
        Assert.Contains(
            $"/Cases/{store.CaseId:D}/Tasks?handler=RecordManualChase",
            html,
            StringComparison.Ordinal);

        // The one opener is the Actions menu's item (v60): Notes has no button.
        var actions = Regex.Match(
            html,
            "<details class=\"menu\" data-menu data-case-actions>.*?</details>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(actions.Success, "The Actions menu is not rendered.");
        Assert.Contains("data-dialog-open=\"case-chase-dialog\" data-case-record-chase", actions.Value, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(html, "data-dialog-open=\"case-chase-dialog\""));
    }



    [Fact]
    public async Task ManualChasePostUsesAntiforgeryServerActorLiveLeaseVersionAndReplayKey()
    {
        // The attempt time is the server's clock at the post, never a value
        // the form carried (PR 670 port), so the host's clock is pinned here.
        var attemptedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        using var baseFactory = new IntakeWebApplicationFactory(
            new CaseWorkflowPersistenceTests.MutableTimeProvider(attemptedAtUtc));
        var store = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.RemoveAll<IRecordManualCaseChase>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<ILeaseCaseForEdit>(store);
                Substitute<ICaseWorkflowQueries>(services, store);
                services.AddSingleton<IRecordManualCaseChase>(store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var initialHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        var claimOperationKey = InputValue(initialHtml, "operationKey");
        using var claimResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", claimOperationKey)));
        AssertPrg(claimResponse, store.CaseId);
        Assert.Single(store.Claims);
        Assert.Equal(claimOperationKey, store.Claims[0].OperationKey);

        using (var recoveryClient = factory.CreateClient(new WebApplicationFactoryClientOptions
               {
                   AllowAutoRedirect = false,
                   BaseAddress = new Uri("https://localhost")
               }))
        {
            var recoveryHtml = await GetHtmlAsync(recoveryClient, $"/Cases/{store.CaseId:D}");
            // A second window of the holder resumes the same lease: no takeover of themselves.
            Assert.Equal(store.LeaseToken, InputValue(recoveryHtml, "editLeaseToken"));
            Assert.DoesNotContain("Take over", RecordBar(recoveryHtml), StringComparison.Ordinal);
            Assert.DoesNotContain("name=\"takeOver\"", recoveryHtml, StringComparison.Ordinal);
        }
        Assert.Single(store.Claims);

        var leasedHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=notes");
        var refreshedHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=notes");
        Assert.Equal(
            InputValue(leasedHtml, "editLeaseToken"),
            InputValue(refreshedHtml, "editLeaseToken"));
        leasedHtml = refreshedHtml;
        // Record chase is the Actions menu's item and its dialog, offered while
        // the lease is held and a chase is scheduled.
        Assert.Contains("Record chase", leasedHtml, StringComparison.Ordinal);
        Assert.Contains("name=\"recipient\"", leasedHtml, StringComparison.Ordinal);
        Assert.Contains("name=\"content\"", leasedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"attemptedAtUtc\"", leasedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"targetPartyOrAddress\"", leasedHtml, StringComparison.Ordinal);
        var chaseForm = ManualChaseMarkup(leasedHtml);
        Assert.DoesNotContain("name=\"reason\"", chaseForm, StringComparison.Ordinal);
        var operationKey = "manual-chase-replay";
        using var firstResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}/Tasks?handler=RecordManualChase",
            ManualChaseForm(AntiforgeryValue(leasedHtml), store, operationKey));
        AssertPrg(firstResponse, store.CaseId);

        var currentHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        AssertCarriesNoLease(currentHtml);
        using var replayResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}/Tasks?handler=RecordManualChase",
            ManualChaseForm(AntiforgeryValue(currentHtml), store, operationKey));
        AssertPrg(replayResponse, store.CaseId);

        Assert.Equal(2, store.ManualChases.Count);
        var command = store.ManualChases[0];
        var replay = store.ManualChases[1];
        Assert.Equal(command with { Actor = replay.Actor }, replay);
        Assert.Equal(command.Actor.Kind, replay.Actor.Kind);
        Assert.Equal(command.Actor.SubjectId, replay.Actor.SubjectId);
        Assert.Equal(command.Actor.Roles, replay.Actor.Roles);
        Assert.Equal(store.CaseId, command.CaseId);
        Assert.Equal(store.CaseVersion, command.ExpectedCaseVersion);
        Assert.Equal(store.LeaseToken, command.EditLeaseToken);
        Assert.Equal(operationKey, command.OperationKey);
        Assert.Equal(ActorKind.Staff, command.Actor.Kind);
        Assert.Equal(attemptedAtUtc, command.AttemptedAtUtc);
        Assert.NotEmpty(command.Actor.Roles);
        Assert.Equal("Telephone", command.Channel);
        Assert.Equal("Provider claims team", command.TargetPartyOrAddress);
        Assert.Equal("Awaiting requested photographs", command.Outcome);
        Assert.Equal("Asked provider for missing images", command.Note);
    }


    private static FormUrlEncodedContent ManualChaseForm(
        string antiforgeryToken,
        RecordingCaseDetailsStore store,
        string operationKey) => Form(
            antiforgeryToken,
            ("id", store.CaseId.ToString("D")),
            ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
            ("operationKey", operationKey),
            ("editLeaseToken", store.LeaseToken),
            ("channel", "Telephone"),
            ("recipient", "Provider claims team"),
            ("outcome", "Awaiting requested photographs"),
            ("content", "Asked provider for missing images"));


    private static string ManualChaseMarkup(string html)
    {
        var start = html.IndexOf("handler=RecordManualChase", StringComparison.Ordinal);
        Assert.True(start >= 0, "The manual chase form is not rendered.");
        var end = html.IndexOf("</form>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The manual chase form is not closed.");
        return html[start..end];
    }

    /// <summary>
    /// Tasks is the Actions menu's dialog, not a section (operator, 13 October 2026): the section
    /// row and the record have no Tasks, the menu's item opens the dialog and ?dialog=tasks draws
    /// it open without script; drawn closed, its body is fetched as it opens. The dialog lists
    /// the Case's tasks and offers Complete, Cancel and
    /// Assign on an open task and Add task, in and out of the edit session (operator,
    /// 13 October 2026); a closed task never offers an
    /// action. Assign offers the enabled named staff, a task held by an account no longer
    /// enabled reads Unassigned (operator, 22 October 2026), and a description has no length
    /// limit.
    /// </summary>
    [Fact]
    public async Task TasksDialogListsTheTasksFromTheActionsMenuAndOffersItsActionsInTheEditSession()
    {
        var store = new RecordingCaseDetailsStore();
        var open = new CaseTaskRecord(
            Guid.NewGuid(), store.CaseId, "Send the figures to the garage", null, CaseTaskState.Open, 0, store.CaseVersion);
        var done = new CaseTaskRecord(
            Guid.NewGuid(), store.CaseId, "Phone the claimant", null, CaseTaskState.Completed, 1, store.CaseVersion);
        var formerAssignee = Guid.NewGuid();
        var former = new CaseTaskRecord(
            Guid.NewGuid(), store.CaseId, "Collect the keys", formerAssignee, CaseTaskState.Open, 2, store.CaseVersion);
        var colleague = new CaseEngineerChoice(Guid.NewGuid(), "colleague.engineer");
        var held = new CaseTaskRecord(
            Guid.NewGuid(), store.CaseId, "Chase the repairer", colleague.StaffId, CaseTaskState.Open, 3, store.CaseVersion);
        store.Tasks.AddRange([open, done, former, held]);
        store.TaskStaff.Add(colleague);
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<IGetCaseTasksSection>(services, store);
            Substitute<ICreateCaseTask>(services, store);
            Substitute<IAssignCaseTask>(services, store);
            Substitute<ICompleteCaseTask>(services, store);
            Substitute<ICancelCaseTask>(services, store);
        });

        Assert.DoesNotContain(
            Pegasus.Web.Presentation.OperatorLabels.CaseWorkspace.Sections,
            section => section.Key == "tasks");

        var html = WebUtility.HtmlDecode(
            await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?dialog=tasks"));

        Assert.Contains("data-dialog=\"case-tasks-dialog\" data-dialog-open-on-load=\"true\">", html, StringComparison.Ordinal);
        var section = Section(html, "case-tasks-dialog-title");
        Assert.Contains("Send the figures to the garage", section, StringComparison.Ordinal);
        Assert.Contains("Phone the claimant", section, StringComparison.Ordinal);
        Assert.Contains("Open", section, StringComparison.Ordinal);
        Assert.Contains("Completed", section, StringComparison.Ordinal);
        Assert.Contains("handler=CreateCaseTask", section, StringComparison.Ordinal);
        Assert.Contains("handler=CompleteCaseTask", section, StringComparison.Ordinal);
        Assert.Contains("handler=CancelCaseTask", section, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"reason\"", section, StringComparison.Ordinal);
        Assert.Contains("id=\"case-task-description\"", section, StringComparison.Ordinal);
        Assert.Matches("<form [^>]*class=\"note-form\"[^>]*data-case-task-form", section);
        Assert.Contains("class=\"task-schedule-grid\"", section, StringComparison.Ordinal);
        Assert.DoesNotContain("maxlength", section, StringComparison.Ordinal);
        var openRow = Regex.Match(
            section,
            $"<tr data-case-task=\"{open.Id:D}\".*?</tr>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(openRow.Success, "The open task's row is not rendered.");
        Assert.Contains("class=\"row-actions\"", openRow.Value, StringComparison.Ordinal);
        // The gap before Cancel task is written against task-cancel: only the Cancel form carries it.
        var cancelTagged = Assert.Single(
            Regex.Matches(openRow.Value, "<form\\b[^>]*\\bclass=\"task-cancel\"[^>]*>", RegexOptions.CultureInvariant).Cast<Match>());
        Assert.Contains("handler=CancelCaseTask", cancelTagged.Value, StringComparison.Ordinal);
        Assert.Contains("handler=AssignCaseTask", openRow.Value, StringComparison.Ordinal);
        Assert.Contains("name=\"assigneeId\"", openRow.Value, StringComparison.Ordinal);
        Assert.Contains($"<option value=\"\" selected=\"selected\">{TaskLabels.Unassigned}</option>", openRow.Value, StringComparison.Ordinal);
        Assert.Contains($"value=\"{colleague.StaffId:D}\"", openRow.Value, StringComparison.Ordinal);
        Assert.Contains($">{colleague.DisplayName}</option>", openRow.Value, StringComparison.Ordinal);
        Assert.Contains($">{TaskLabels.Assign}</span>", openRow.Value, StringComparison.Ordinal);
        var formerRow = Regex.Match(
            section,
            $"<tr data-case-task=\"{former.Id:D}\".*?</tr>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(formerRow.Success, "The task assigned outside the enabled list is not rendered.");
        // A task held by an account no longer enabled reads Unassigned, with
        // the unassigned task's option (operator, 22 October 2026).
        Assert.Contains($"<td>{TaskLabels.Unassigned}</td>", formerRow.Value, StringComparison.Ordinal);
        Assert.Contains(
            $"<option value=\"\" selected=\"selected\">{TaskLabels.Unassigned}</option>",
            formerRow.Value,
            StringComparison.Ordinal);
        Assert.DoesNotContain($"value=\"{formerAssignee:D}\"", formerRow.Value, StringComparison.Ordinal);
        var heldRow = Regex.Match(
            section,
            $"<tr data-case-task=\"{held.Id:D}\".*?</tr>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(heldRow.Success, "The task assigned to an enabled colleague is not rendered.");
        Assert.Contains($"<td>{colleague.DisplayName}</td>", heldRow.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("<option value=\"\"", heldRow.Value, StringComparison.Ordinal);
        Assert.Contains(
            $"<option value=\"{colleague.StaffId:D}\" selected=\"selected\">{colleague.DisplayName}</option>",
            heldRow.Value,
            StringComparison.Ordinal);
        Assert.Contains($">{TaskLabels.Assign}</span>", heldRow.Value, StringComparison.Ordinal);
        var doneRow = Regex.Match(
            section,
            $"<tr data-case-task=\"{done.Id:D}\".*?</tr>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(doneRow.Success, "The completed task's row is not rendered.");
        Assert.DoesNotContain("handler=", doneRow.Value, StringComparison.Ordinal);

        // Read without the dialog asked for: no Tasks section, the dialog drawn hidden,
        // and the Actions menu's item opening it.
        var closed = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}"));
        Assert.DoesNotContain("section-tasks", closed, StringComparison.Ordinal);
        Assert.Contains("<div id=\"case-tasks-dialog\" class=\"dialog-backdrop\" data-dialog=\"case-tasks-dialog\" hidden>", closed, StringComparison.Ordinal);
        var actions = Regex.Match(
            closed,
            "<details class=\"menu\" data-menu data-case-actions>.*?</details>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(actions.Success, "The Actions menu is not rendered.");
        var opener = Regex.Match(actions.Value, "<a [^>]*data-case-tasks-open[^>]*>", RegexOptions.CultureInvariant);
        Assert.True(opener.Success, "The Actions menu does not offer Tasks.");
        Assert.Contains("data-dialog-open=\"case-tasks-dialog\"", opener.Value, StringComparison.Ordinal);
        Assert.Contains("dialog=tasks", opener.Value, StringComparison.Ordinal);

        // Drawn closed, the dialog's body is fetched as it opens.
        Assert.Matches("data-case-tasks-body data-lazy-tasks=\"\">\\s*</div>", closed);
        Assert.DoesNotContain("Send the figures to the garage", closed, StringComparison.Ordinal);

        // The body's fragment answers (its read phase is allow-listed) and reads without the
        // render lease; its actions are offered out of a session too, each claiming the
        // Case's lease for the one command (operator, 13 October 2026).
        using var read = await workspace.Client.GetAsync($"/Cases/{store.CaseId:D}/Section?section=tasks");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var fragment = WebUtility.HtmlDecode(await read.Content.ReadAsStringAsync());
        Assert.Contains("data-case-tasks-body", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("data-lazy-tasks", fragment, StringComparison.Ordinal);
        Assert.Contains("Send the figures to the garage", fragment, StringComparison.Ordinal);
        Assert.Contains("handler=CompleteCaseTask", fragment, StringComparison.Ordinal);
        Assert.Contains("handler=AssignCaseTask", fragment, StringComparison.Ordinal);
        Assert.Contains("handler=CreateCaseTask", fragment, StringComparison.Ordinal);
    }

    /// <summary>A task action returns to the record with the Tasks dialog drawn open.</summary>
    private static void AssertReturnsToTheTasksDialog(HttpResponseMessage response, Guid caseId)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/Cases/{caseId:D}?dialog=tasks", response.Headers.Location?.OriginalString);
    }

    /// <summary>
    /// Complete, Cancel, Assign and Add task post the session's envelope to their use cases with
    /// the fixed reason each carries, and land back on the Tasks section; the session carries on.
    /// </summary>
    [Fact]
    public async Task CompleteCancelAssignAndAddPostTheSessionsEnvelopeWithTheirFixedReasons()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<IGetCaseTasksSection>(services, store);
            Substitute<ICreateCaseTask>(services, store);
            Substitute<IAssignCaseTask>(services, store);
            Substitute<ICompleteCaseTask>(services, store);
            Substitute<ICancelCaseTask>(services, store);
        });
        var taskId = Guid.NewGuid();
        var assigneeId = Guid.NewGuid();
        const string completeKey = "1a1b1c1d1e1f10111213141516171819";
        const string cancelKey = "2a2b2c2d2e2f20212223242526272829";
        const string addKey = "3a3b3c3d3e3f30313233343536373839";
        const string assignKey = "4a4b4c4d4e4f40414243444546474849";

        using var assigned = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=AssignCaseTask",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("taskId", taskId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("expectedTaskVersion", "3"),
                ("operationKey", assignKey),
                ("editLeaseToken", store.LeaseToken),
                ("assigneeId", assigneeId.ToString("D"))));
        AssertReturnsToTheTasksDialog(assigned, store.CaseId);
        var assign = Assert.Single(store.TaskAssignments);
        AssertTaskMutation(workspace, assign, assignKey, TaskLabels.AssignReason);
        Assert.Equal(taskId, assign.TaskId);
        Assert.Equal(3, assign.ExpectedTaskVersion);
        Assert.Equal(assigneeId, assign.AssigneeId);

        using var completed = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=CompleteCaseTask",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("taskId", taskId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("expectedTaskVersion", "4"),
                ("operationKey", completeKey),
                ("editLeaseToken", store.LeaseToken)));
        AssertReturnsToTheTasksDialog(completed, store.CaseId);
        var complete = Assert.Single(store.TaskCompletions);
        AssertTaskMutation(workspace, complete, completeKey, TaskLabels.CompleteReason);
        Assert.Equal(taskId, complete.TaskId);
        Assert.Equal(4, complete.ExpectedTaskVersion);

        using var cancelled = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=CancelCaseTask",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("taskId", taskId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("expectedTaskVersion", "5"),
                ("operationKey", cancelKey),
                ("editLeaseToken", store.LeaseToken)));
        AssertReturnsToTheTasksDialog(cancelled, store.CaseId);
        var cancel = Assert.Single(store.TaskCancellations);
        AssertTaskMutation(workspace, cancel, cancelKey, TaskLabels.CancelReason);
        Assert.Equal(5, cancel.ExpectedTaskVersion);

        using var added = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=CreateCaseTask",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("taskId", taskId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", addKey),
                ("editLeaseToken", store.LeaseToken),
                ("description", "Authorise the garage")));
        AssertReturnsToTheTasksDialog(added, store.CaseId);
        var create = Assert.Single(store.TaskCreations);
        AssertTaskMutation(workspace, create.Actor, create.CaseId, create.ExpectedCaseVersion, create.EditLeaseToken, create.OperationKey, create.Reason, addKey, TaskLabels.AddReason);
        Assert.Equal(taskId, create.TaskId);
        Assert.Equal("Authorise the garage", create.Description);
        Assert.Null(create.AssigneeId);
    }

    /// <summary>
    /// C2 Scheduled tasks in the Tasks dialog: the When selector offers the ordinary,
    /// current-stage and four stage choices; a Scheduled row shows its When text, navy
    /// chip, Next action chip when taking over, and Assign + Cancel (never Complete),
    /// each form carrying a unique id; posting a future stage lands on ?dialog=tasks
    /// with "Task scheduled.", while a reached stage lands with "The task was added.".
    /// </summary>
    [Fact]
    public async Task TasksDialogRendersWhenChoicesAndScheduledTaskActionsAndPostsStageChoice()
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.Review };
        var scheduled = new CaseTaskRecord(
            Guid.NewGuid(), store.CaseId, "Chase settlement figures", null, CaseTaskState.Scheduled, 0, store.CaseVersion,
            ScheduledStage: CaseLifecycleState.ReportSent, TakesOverNextAction: true);
        var open = new CaseTaskRecord(
            Guid.NewGuid(), store.CaseId, "Confirm inspection access", null, CaseTaskState.Open, 2, store.CaseVersion,
            ScheduledStage: null, TakesOverNextAction: true);
        var colleague = new CaseEngineerChoice(Guid.NewGuid(), "colleague.engineer");
        store.Tasks.AddRange([open, scheduled]);
        store.TaskStaff.Add(colleague);
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<IGetCaseTasksSection>(services, store);
            Substitute<ICreateCaseTask>(services, store);
            Substitute<IAssignCaseTask>(services, store);
            Substitute<ICompleteCaseTask>(services, store);
            Substitute<ICancelCaseTask>(services, store);
        });

        var html = WebUtility.HtmlDecode(
            await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?dialog=tasks"));
        var dialog = Section(html, "case-tasks-dialog-title");

        Assert.Contains("id=\"case-task-form\"", dialog, StringComparison.Ordinal);
        Assert.Contains("id=\"case-task-when\" name=\"taskWhen\" data-task-when", dialog, StringComparison.Ordinal);
        Assert.Contains($"<option value=\"ordinary\">{TaskLabels.OrdinaryTask}</option>", dialog, StringComparison.Ordinal);
        Assert.Contains($"<option value=\"current\">{TaskLabels.CurrentStageTakesOver}</option>", dialog, StringComparison.Ordinal);
        Assert.Contains("<option value=\"stage:NotReady\">When Not ready is reached</option>", dialog, StringComparison.Ordinal);
        Assert.Contains("<option value=\"stage:Review\">When Review is reached</option>", dialog, StringComparison.Ordinal);
        Assert.Contains("<option value=\"stage:ReportPreparation\">When With Engineer is reached</option>", dialog, StringComparison.Ordinal);
        Assert.Contains("<option value=\"stage:ReportSent\">When Report sent is reached</option>", dialog, StringComparison.Ordinal);
        Assert.Contains("id=\"case-task-stage-takeover-wrap\" data-task-stage-takeover hidden", dialog, StringComparison.Ordinal);
        Assert.Contains(TaskLabels.TakeOverNextAction, dialog, StringComparison.Ordinal);
        Assert.Contains($"<th>{TaskLabels.When}</th>", dialog, StringComparison.Ordinal);

        var scheduledRow = Regex.Match(
            dialog,
            $"<tr data-case-task=\"{scheduled.Id:D}\"[^>]*>.*?</tr>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(scheduledRow.Success, "The Scheduled task's row is not rendered.");
        Assert.Contains("status--navy", scheduledRow.Value, StringComparison.Ordinal);
        Assert.Contains($">{TaskLabels.Scheduled}</span>", scheduledRow.Value, StringComparison.Ordinal);
        Assert.Contains("Scheduled task · When Report sent is reached", scheduledRow.Value, StringComparison.Ordinal);
        Assert.Contains($"status--navy status--plain\">{Pegasus.Web.Presentation.CaseWorkspaceLabels.Frame.NextAction}</span>", scheduledRow.Value, StringComparison.Ordinal);
        Assert.Contains($"id=\"case-task-assign-{scheduled.Id:N}\"", scheduledRow.Value, StringComparison.Ordinal);
        Assert.Contains($"id=\"case-task-cancel-{scheduled.Id:N}\"", scheduledRow.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=CompleteCaseTask", scheduledRow.Value, StringComparison.Ordinal);

        var openRow = Regex.Match(
            dialog,
            $"<tr data-case-task=\"{open.Id:D}\"[^>]*>.*?</tr>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(openRow.Success, "The open take-over task's row is not rendered.");
        Assert.Contains($"id=\"case-task-complete-{open.Id:N}\"", openRow.Value, StringComparison.Ordinal);
        Assert.Contains(TaskLabels.CurrentStageTakesOver, openRow.Value, StringComparison.Ordinal);

        // Posting a future stage creates a Scheduled task and shows "Task scheduled.".
        var scheduledId = Guid.NewGuid();
        using var createdScheduled = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=CreateCaseTask",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("taskId", scheduledId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", "5a5b5c5d5e5f50515253545556575859"),
                ("editLeaseToken", store.LeaseToken),
                ("description", "Request final invoice"),
                ("taskWhen", "stage:ReportSent"),
                ("takeOverNextAction", "true")));
        AssertReturnsToTheTasksDialog(createdScheduled, store.CaseId);
        var scheduledRequest = Assert.Single(store.TaskCreations);
        Assert.Equal(CaseLifecycleState.ReportSent, scheduledRequest.ScheduledStage);
        Assert.True(scheduledRequest.TakesOverNextAction);
        var afterScheduled = WebUtility.HtmlDecode(
            await GetHtmlAsync(workspace.Client, createdScheduled.Headers.Location!.OriginalString));
        Assert.Contains(TaskLabels.ScheduledNotice, afterScheduled, StringComparison.Ordinal);

        // Posting a stage already reached opens at once and shows "The task was added.".
        using var createdImmediate = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=CreateCaseTask",
            Form(
                AntiforgeryValue(afterScheduled),
                ("id", store.CaseId.ToString("D")),
                ("taskId", Guid.NewGuid().ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", "6a6b6c6d6e6f60616263646566676869"),
                ("editLeaseToken", InputValue(afterScheduled, "editLeaseToken")),
                ("description", "Verify review notes"),
                ("taskWhen", "stage:Review")));
        AssertReturnsToTheTasksDialog(createdImmediate, store.CaseId);
        var afterImmediate = WebUtility.HtmlDecode(
            await GetHtmlAsync(workspace.Client, createdImmediate.Headers.Location!.OriginalString));
        Assert.Contains(TaskLabels.AddedNotice, afterImmediate, StringComparison.Ordinal);
    }

    /// <summary>
    /// C2 Next action takeover in the aside: an open task that takes over renders as the
    /// step with a unique-id Complete form (fromDialog=false) and a Tasks dialog link,
    /// does not duplicate itself in the Report sent open-tasks list below, returns to the
    /// Case (not ?dialog=tasks) with the completed notice, and omits Complete while a
    /// colleague holds the lease.
    /// </summary>
    [Fact]
    public async Task NextActionShowsTakeoverTaskWithCompleteAndTasksLinkAndReturnsToCase()
    {
        var takeover = new CaseOpenTask(Guid.NewGuid(), "Phone the garage for keys", TakesOverNextAction: true, Version: 4);
        var other = new CaseOpenTask(Guid.NewGuid(), "File final receipt", TakesOverNextAction: false, Version: 1);
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportSent,
            TakeoverTask = takeover,
            OpenTasks = [takeover, other]
        };
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<IGetCaseTasksSection>(services, store);
            Substitute<ICompleteCaseTask>(services, store);
        });

        var html = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}"));
        var step = Regex.Match(
            html,
            $"<div class=\"next-step next-step--item\" data-next-step data-next-scheduled-task=\"{takeover.Id:D}\">.*?</div>\\s*</div>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(step.Success, "The Next action take-over task step is not rendered.");
        Assert.Contains($"<strong data-next-label>{takeover.Description}</strong>", step.Value, StringComparison.Ordinal);
        Assert.Contains($"id=\"case-next-task-complete-{takeover.Id:N}\"", step.Value, StringComparison.Ordinal);
        Assert.Contains("name=\"fromDialog\" value=\"false\"", step.Value, StringComparison.Ordinal);
        Assert.Contains("name=\"expectedTaskVersion\" value=\"4\"", step.Value, StringComparison.Ordinal);
        Assert.Contains($"data-busy-label=\"{Pegasus.Web.Presentation.OperatorLabels.Busy.Completing}\"", step.Value, StringComparison.Ordinal);
        Assert.Contains("data-dialog-open=\"case-tasks-dialog\"", step.Value, StringComparison.Ordinal);

        // The open-tasks sub-panel lists the other open task and does not repeat the take-over task.
        var openList = Regex.Match(
            html,
            "<div class=\"sub-panel blockers\" data-open-tasks>.*?</div>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(openList.Success, "The Report sent open-tasks sub-panel is not rendered.");
        Assert.Contains(other.Description, openList.Value, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-open-task=\"{takeover.Id:D}\"", openList.Value, StringComparison.Ordinal);

        // Completing from Next action (fromDialog=false) returns to the Case without opening the dialog, with the notice.
        using var completed = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=CompleteCaseTask",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("taskId", takeover.Id.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("expectedTaskVersion", "4"),
                ("operationKey", "7a7b7c7d7e7f70717273747576777879"),
                ("editLeaseToken", store.LeaseToken),
                ("fromDialog", "false")));
        Assert.Equal(HttpStatusCode.Redirect, completed.StatusCode);
        var location = completed.Headers.Location?.OriginalString ?? string.Empty;
        Assert.StartsWith($"/Cases/{store.CaseId:D}", location, StringComparison.Ordinal);
        Assert.DoesNotContain("dialog=tasks", location, StringComparison.Ordinal);
        var afterComplete = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, location));
        Assert.Contains(TaskLabels.CompletedNotice, afterComplete, StringComparison.Ordinal);

        // While a colleague holds the lease, Complete is omitted and the Tasks link stays.
        store.HoldLease(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));
        var lockedHtml = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}"));
        var lockedStep = Regex.Match(
            lockedHtml,
            $"<div class=\"next-step next-step--item\" data-next-step data-next-scheduled-task=\"{takeover.Id:D}\">.*?</div>\\s*</div>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(lockedStep.Success, "The take-over step should still render while a colleague edits.");
        Assert.DoesNotContain("handler=CompleteCaseTask", lockedStep.Value, StringComparison.Ordinal);
        Assert.Contains("data-dialog-open=\"case-tasks-dialog\"", lockedStep.Value, StringComparison.Ordinal);
    }

    private static void AssertTaskMutation(
        LeasedWorkspace workspace,
        ExistingCaseTaskMutationRequest request,
        string operationKey,
        string reason) =>
        AssertTaskMutation(
            workspace,
            request.Actor,
            request.CaseId,
            request.ExpectedCaseVersion,
            request.EditLeaseToken,
            request.OperationKey,
            request.Reason,
            operationKey,
            reason);

    private static void AssertTaskMutation(
        LeasedWorkspace workspace,
        ActionActor actor,
        Guid caseId,
        long expectedCaseVersion,
        string editLeaseToken,
        string recordedOperationKey,
        string recordedReason,
        string operationKey,
        string reason)
    {
        AssertClaimant(workspace, actor);
        Assert.Equal(workspace.Store.CaseId, caseId);
        Assert.Equal(workspace.Store.CaseVersion, expectedCaseVersion);
        Assert.Equal(workspace.Store.LeaseToken, editLeaseToken);
        Assert.Equal(operationKey, recordedOperationKey);
        Assert.Equal(reason, recordedReason);
    }

    /// <summary>
    /// What each reasoned lifecycle mutation posts from the leased workspace — the case id, its
    /// version, operation key, lease token, reason, and action-specific fields.
    /// </summary>
}
