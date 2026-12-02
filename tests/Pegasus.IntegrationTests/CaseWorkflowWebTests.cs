using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Workflow page: hold and release are covered beside the workspace tests; these
/// cover return-to-Review, Engineer assignment and finding, and the linked replacement.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseWorkflowWebTests
{
    [Fact]
    public Task WorkflowPageReturnsNotFoundOnGet() => AssertPostOnlyPageAsync("Workflow");

    [Fact]
    public Task VehiclePageReturnsNotFoundOnGet() => AssertPostOnlyPageAsync("Vehicle");

    [Fact]
    public Task CustodyPageReturnsNotFoundOnGet() => AssertPostOnlyPageAsync("Custody");

    [Fact]
    public Task TasksPageReturnsNotFoundOnGet() => AssertPostOnlyPageAsync("Tasks");

    [Fact]
    public Task ClosurePageReturnsNotFoundOnGet() => AssertPostOnlyPageAsync("Closure");

    private static async Task AssertPostOnlyPageAsync(string page)
    {
        using var factory = IntakeWebApplicationFactory.WithoutDatabase();
        using var client = IntakeWebDriver.CreateClient(factory);

        using var response = await client.GetAsync($"/Cases/{Guid.NewGuid():D}/{page}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task NativeHandoffDialogAssignsAnEnabledUserWithoutASeparateReviewActionAndKeepsEditing()
    {
        var engineerId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.Review };
        var staff = new StubStaffAccounts(engineerId, "User", StaffRole.User);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<IAssignCaseEngineer>(services, store);
            Substitute<IStaffAccountQueries>(services, staff);
            Substitute<ICaseEngineerChoices>(services, staff);
        }, StaffRole.User);
        var html = await workspace.GetWorkspaceAsync();
        Assert.Contains("Assign Engineer", RecordBar(html), StringComparison.Ordinal);
        var dialog = Section(html, "case-handoff-dialog-title");
        Assert.Contains("handler=AssignEngineer", dialog, StringComparison.Ordinal);
        Assert.Contains(engineerId.ToString("D"), dialog, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"reason\"", dialog, StringComparison.Ordinal);
        Assert.DoesNotContain("reviewed", dialog, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("handler=StartWork", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Start report preparation", html, StringComparison.Ordinal);

        using var denied = await workspace.PostAsync("Workflow?handler=AssignEngineer",
            new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        using var response = await workspace.PostAsync("Workflow?handler=AssignEngineer",
            Form(AntiforgeryValue(dialog),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", InputValue(dialog, "expectedVersion")),
                ("operationKey", InputValue(dialog, "operationKey")),
                ("editLeaseToken", InputValue(dialog, "editLeaseToken")),
                ("engineerId", engineerId.ToString("D"))));
        AssertPrg(response, store.CaseId);
        var handoff = Assert.Single(store.EngineerAssignments);
        // Core composes the history reason (#1213), so the page sends none.
        AssertLeasedMutation(workspace, handoff, InputValue(dialog, "operationKey"), string.Empty);
        Assert.Equal(engineerId, handoff.EngineerId);
        Assert.Empty(store.Transitions);

        // Assigning while editing keeps the edit session (operator, 9 October
        // 2026): the redirected page still edits, with a lease in the edit form.
        var landed = await GetHtmlAsync(workspace.Client, response.Headers.Location!.OriginalString);
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.WorkCentre.Assigned, landed, StringComparison.Ordinal);
        Assert.Contains("data-case-editing=\"true\"", landed, StringComparison.Ordinal);
        var editForm = landed[landed.IndexOf("id=\"case-edit-form\"", StringComparison.Ordinal)..];
        editForm = editForm[..editForm.IndexOf("</form>", StringComparison.Ordinal)];
        Assert.Contains(
            $"name=\"editLeaseToken\" value=\"{store.LeaseToken}\"",
            editForm,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkflowPageBindsReviewReturnEngineerAssignmentAndLinkedReplacement()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ITransitionCase>(services, store);
            Substitute<IAssignCaseEngineer>(services, store);
            Substitute<ICreateLinkedReplacement>(services, store);
        });
        var engineerId = Guid.NewGuid();

        using var returned = await workspace.PostAsync(
            "Workflow?handler=ReturnToReview",
            workspace.MutationForm("return-to-review", "Images arrived"));
        using var assigned = await workspace.PostAsync(
            "Workflow?handler=AssignEngineer",
            workspace.MutationForm("assign-engineer", "Engineer available", ("engineerId", engineerId.ToString("D"))));
        using var replaced = await workspace.PostAsync(
            "Workflow?handler=CreateLinkedReplacement",
            workspace.MutationForm("create-replacement", "Wrong principal", ("replacementPrincipalCode", "ACME")));

        AssertPrg(returned, store.CaseId);
        AssertPrg(assigned, store.CaseId);
        AssertPrg(replaced, store.CaseId);

        var transition = Assert.Single(store.Transitions);
        AssertLeasedMutation(workspace, transition, "return-to-review", "Images arrived");
        Assert.Equal(CaseTransitionDestination.Review, transition.Destination);

        var assignment = Assert.Single(store.EngineerAssignments);
        AssertLeasedMutation(workspace, assignment, "assign-engineer", string.Empty);
        Assert.Equal(engineerId, assignment.EngineerId);

        var replacement = Assert.Single(store.LinkedReplacements);
        AssertLeasedMutation(workspace, replacement, "create-replacement", "Wrong principal");
        Assert.Equal("ACME", replacement.ReplacementPrincipalCode);
        var html = await workspace.GetWorkspaceAsync();
        Assert.Contains("Replacement case ACME3100001 was allocated and linked.", html, StringComparison.Ordinal);

        await AssertRefusalKeepsEditModeAsync(
            workspace,
            "Workflow?handler=CreateLinkedReplacement",
            workspace.MutationForm("create-replacement-2", "Second look", ("replacementPrincipalCode", "ACME")));
        await AssertLostLeaseClearsEditModeAsync(
            workspace,
            "Workflow?handler=ReturnToReview",
            workspace.MutationForm("return-to-review-2", "Lease gone"));
    }

    /// <summary>
    /// Export case is an Actions menu item on every standard Case in
    /// every state. It posts the export form straight to the download route;
    /// there is no dialog and no separate send page.
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.NotReady)]
    [InlineData(CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.ReportPreparation)]
    [InlineData(CaseLifecycleState.ReportSent)]
    [InlineData(CaseLifecycleState.PrincipalCancelled)]
    public async Task ExportCaseIsOfferedInEveryState(CaseLifecycleState state)
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore { State = state };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseVehicleSection>(services, store);
                Substitute<IGetCaseValuationSection>(services, store);
                Substitute<IGetCaseNotesSection>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");

        var recordBar = RecordBar(html);
        Assert.Contains("<span>Export case</span>", recordBar, StringComparison.Ordinal);
        Assert.Contains("data-case-export", recordBar, StringComparison.Ordinal);
        Assert.Contains(
            $"/Cases/{store.CaseId:D}/Documents/Export?handler=Bundle",
            recordBar,
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// D10: "report sent" is confirmed from detected Sent evidence and is never
    /// asserted by hand, so the action renders only while the case is With
    /// Engineer, this browser holds the edit authority, and retained evidence
    /// exists. The evidence is named by mailbox and time; the transport handles
    /// and hashes it also carries stay internal.
    /// </summary>

    [Fact]
    public async Task LifecyclePostsBindHoldReleaseAndNativeHandoffToAuthenticatedLease()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.RemoveAll<IHoldCase>();
                services.RemoveAll<IReleaseCase>();
                services.RemoveAll<ITransitionCase>();
                services.RemoveAll<IAssignCaseEngineer>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<ILeaseCaseForEdit>(store);
                Substitute<ICaseWorkflowQueries>(services, store);
                services.AddSingleton<IHoldCase>(store);
                services.AddSingleton<IReleaseCase>(store);
                services.AddSingleton<ITransitionCase>(store);
                services.AddSingleton<IAssignCaseEngineer>(store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var initialHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        using var claimResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", InputValue(initialHtml, "operationKey"))));
        AssertPrg(claimResponse, store.CaseId);

        var leasedHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        // The hold control is state-gated on the bar and its reason dialog
        // carries the lease envelope; the posts below exercise every route.
        Assert.Contains("Place on Hold", leasedHtml, StringComparison.Ordinal);
        Assert.Contains("data-dialog=\"case-hold-dialog\"", leasedHtml, StringComparison.Ordinal);
        Assert.Contains("name=\"reason\"", leasedHtml, StringComparison.Ordinal);
        var antiforgeryToken = AntiforgeryValue(leasedHtml);
        using var holdResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}/Workflow?handler=Hold",
            LifecycleForm(antiforgeryToken, store, "hold-case", "Awaiting provider"));
        using var releaseResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}/Workflow?handler=ReleaseHold",
            LifecycleForm(antiforgeryToken, store, "release-case", "Provider replied"));
        var engineerId = Guid.NewGuid();
        using var handoffResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}/Workflow?handler=AssignEngineer",
            Form(antiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", "native-handoff"),
                ("editLeaseToken", store.LeaseToken),
                ("engineerId", engineerId.ToString("D"))));

        AssertPrg(holdResponse, store.CaseId);
        AssertPrg(releaseResponse, store.CaseId);
        AssertPrg(handoffResponse, store.CaseId);
        // The edit session's claim, then one reclaim after each action: an
        // action taken inside the session keeps it (operator, 9 October 2026).
        Assert.Equal(4, store.Claims.Count);
        var actorSubjectId = store.Claims[0].Actor.SubjectId;
        Assert.All(store.Claims, claim => Assert.Equal(actorSubjectId, claim.Actor.SubjectId));
        var hold = Assert.Single(store.Holds);
        var release = Assert.Single(store.Releases);
        var handoff = Assert.Single(store.EngineerAssignments);
        Assert.Equal(actorSubjectId, hold.Actor.SubjectId);
        Assert.Equal(actorSubjectId, release.Actor.SubjectId);
        Assert.Equal(actorSubjectId, handoff.Actor.SubjectId);
        Assert.Equal(store.CaseVersion, hold.ExpectedVersion);
        Assert.Equal(store.CaseVersion, release.ExpectedVersion);
        Assert.Equal(store.CaseVersion, handoff.ExpectedVersion);
        Assert.Equal(store.LeaseToken, hold.EditLeaseToken);
        Assert.Equal(store.LeaseToken, release.EditLeaseToken);
        Assert.Equal(store.LeaseToken, handoff.EditLeaseToken);
        Assert.Equal("hold-case", hold.OperationKey);
        Assert.Equal("release-case", release.OperationKey);
        Assert.Equal("native-handoff", handoff.OperationKey);
        Assert.Equal(string.Empty, handoff.Reason);
        Assert.Equal(engineerId, handoff.EngineerId);
        Assert.Empty(store.Transitions);
    }

    /// <summary>
    /// #1213 (v41 K9): the Case's Assign Engineer handler reads the Engineer
    /// through the Work Centre's shared parse, so the Unassigned option hands
    /// the Case to nobody, and a value that names neither is refused before
    /// Core; the page sends no reason.
    /// </summary>
    [Fact]
    public async Task AssignEngineerPostsUnassignedAndRefusesAValueThatNamesNoEngineer()
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.ReportPreparation };
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IAssignCaseEngineer>(services, store));

        using var handed = await workspace.PostAsync(
            "Workflow?handler=AssignEngineer",
            workspace.MutationForm(
                "hand-to-unassigned",
                string.Empty,
                ("engineerId", Pegasus.Web.Presentation.AssignEngineerChoice.UnassignedValue)));
        AssertPrg(handed, store.CaseId);
        var handoff = Assert.Single(store.EngineerAssignments);
        AssertLeasedMutation(workspace, handoff, "hand-to-unassigned", string.Empty);
        Assert.Null(handoff.EngineerId);

        // The list's empty first option names no Engineer: refused, editing kept.
        store.HoldLease(workspace.Claimant);
        using var refused = await workspace.PostAsync(
            "Workflow?handler=AssignEngineer",
            workspace.MutationForm("hand-to-nobody", string.Empty, ("engineerId", string.Empty)));
        AssertPrg(refused, store.CaseId);
        Assert.Single(store.EngineerAssignments);
        var html = await workspace.GetWorkspaceAsync();
        Assert.Contains("role=\"alert\"", html, StringComparison.Ordinal);
        Assert.Equal(store.LeaseToken, InputValue(html, "editLeaseToken"));
    }
}
