using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// C1 markup contract for Case alerts (pop-up on load, fetch suppression,
/// colleague-editing restriction, lazy/inline management dialog) and pinned
/// notes (first in aside, Pin/Unpin controls, Closed-Case omission).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed partial class CaseAlertsWebTests
{
    [GeneratedRegex("""name="__RequestVerificationToken"[^>]*value="([^"]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex AntiforgeryPattern();

    [Fact]
    public async Task AlertPopupDialogAndPinnedNotesMarkupFollowsC1Rules()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.PostConfigure<PolicySchemeOptions>(
                    "Pegasus",
                    options => options.ForwardDefaultSelector = static _ =>
                        IdentityConstants.ApplicationScheme)));

        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        var admin = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        Guid openCaseId;
        Guid closedCaseId;
        Guid raiserId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var createCase = scope.ServiceProvider.GetRequiredService<ICreateManualCase>();
            openCaseId = (await createCase.ExecuteAsync(
                new(admin, "c1-open-case-1", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Jane Doe", ClaimNumber: "C1-1", VehicleRegistration: "AB12CDE")),
                CancellationToken.None)).CaseId;
            closedCaseId = (await createCase.ExecuteAsync(
                new(admin, "c1-closed-case-1", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "John Doe", ClaimNumber: "C1-2", VehicleRegistration: "CD34EFG")),
                CancellationToken.None)).CaseId;

            raiserId = await CreateEngineerAsync(scope.ServiceProvider, "alert-raiser", "Password-1");
            await CreateEngineerAsync(scope.ServiceProvider, "alert-reader", "Password-1");
        }

        using var raiserClient = await SignInAsync(factory, "alert-raiser", "Password-1");
        using var readerClient = await SignInAsync(factory, "alert-reader", "Password-1");

        // Before any pin, #aside-pinned-notes is absent.
        var beforePinHtml = await GetHtmlAsync(readerClient, $"/Cases/{openCaseId:D}");
        Assert.DoesNotContain("id=\"aside-pinned-notes\"", beforePinHtml, StringComparison.Ordinal);

        // Raiser raises an alert via POST.
        var raiserInitial = await GetHtmlAsync(raiserClient, $"/Cases/{openCaseId:D}");
        using (var raiseRes = await raiserClient.PostAsync(
            $"/Cases/{openCaseId:D}?handler=RaiseCaseAlert",
            Form(
                AntiforgeryValue(raiserInitial),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("text", "Do not release report before call"),
                ("section", "overview"))))
        {
            Assert.Equal(HttpStatusCode.Redirect, raiseRes.StatusCode);
        }

        // The raiser is owed their own alert: it pops up on their next load, and
        // Actions shows Case alerts (1).
        var raiserAfterRaise = await GetHtmlAsync(raiserClient, $"/Cases/{openCaseId:D}");
        Assert.Contains("data-dialog=\"case-alert-dialog\" data-dialog-open-on-load=\"true\"", raiserAfterRaise, StringComparison.Ordinal);
        Assert.Contains("data-dialog=\"case-alert-check-dialog\" hidden", raiserAfterRaise, StringComparison.Ordinal);
        Assert.Contains("data-case-alerts-menu-item", raiserAfterRaise, StringComparison.Ordinal);
        Assert.Contains("Case alerts (1)", raiserAfterRaise, StringComparison.Ordinal);

        // ?dialog=alerts renders inline body with NO data-dialog-fragment attribute on #case-alerts-dialog.
        var alertsDialogHtml = await GetHtmlAsync(raiserClient, $"/Cases/{openCaseId:D}?dialog=alerts");
        Assert.Contains("data-case-alerts-body", alertsDialogHtml, StringComparison.Ordinal);
        Assert.Contains("Do not release report before call", alertsDialogHtml, StringComparison.Ordinal);
        var alertsDialogTag = Regex.Match(alertsDialogHtml, """<div id="case-alerts-dialog"[^>]*>""");
        Assert.True(alertsDialogTag.Success);
        Assert.DoesNotContain("data-dialog-fragment", alertsDialogTag.Value, StringComparison.Ordinal);

        // Second staff member: normal GET shows pop-up with open-on-load="true", focus on heading, amber banner, Cancel & Acknowledge.
        var readerLoad = await GetHtmlAsync(readerClient, $"/Cases/{openCaseId:D}");
        Assert.Contains("id=\"case-alert-dialog\" class=\"dialog-backdrop\" data-dialog=\"case-alert-dialog\" data-dialog-open-on-load=\"true\"", readerLoad, StringComparison.Ordinal);
        Assert.Contains("id=\"case-alert-dialog-title\" tabindex=\"-1\" data-dialog-initial-focus", readerLoad, StringComparison.Ordinal);
        Assert.Contains("notice notice--warning", readerLoad, StringComparison.Ordinal);
        Assert.Contains("data-popup-ack-alert=", readerLoad, StringComparison.Ordinal);
        Assert.Contains("data-popup-cancel-alert=", readerLoad, StringComparison.Ordinal);

        // Second staff member: X-Requested-With: fetch does NOT render data-dialog-open-on-load="true".
        using (var fetchReq = new HttpRequestMessage(HttpMethod.Get, $"/Cases/{openCaseId:D}"))
        {
            fetchReq.Headers.Add("X-Requested-With", "fetch");
            using var fetchRes = await readerClient.SendAsync(fetchReq);
            fetchRes.EnsureSuccessStatusCode();
            var fetchHtml = await fetchRes.Content.ReadAsStringAsync();
            Assert.DoesNotContain("data-dialog=\"case-alert-dialog\" data-dialog-open-on-load=\"true\"", fetchHtml, StringComparison.Ordinal);
        }

        // While raiser holds the edit lease, reader sees Acknowledge only (no Cancel alert in pop-up, no Case alerts in Actions).
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var raiserActor = ActionActor.Staff(raiserId, [StaffRole.Engineer]);
            var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(openCaseId, CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new ClaimCaseEditLeaseRequest(openCaseId, workflow!.Version, raiserActor, "c1-colleague-lease"),
                CancellationToken.None);
        }

        var readerColleagueEditing = await GetHtmlAsync(readerClient, $"/Cases/{openCaseId:D}");
        Assert.Contains("data-popup-ack-alert=", readerColleagueEditing, StringComparison.Ordinal);
        Assert.DoesNotContain("data-popup-cancel-alert=", readerColleagueEditing, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-alerts-menu-item", readerColleagueEditing, StringComparison.Ordinal);

        // Reader acknowledges the alert; pop-up is gone on the next GET.
        var alertIdMatch = Regex.Match(readerColleagueEditing, """data-popup-ack-alert="([^"]+)""");
        Assert.True(alertIdMatch.Success);
        using (var ackRes = await readerClient.PostAsync(
            $"/Cases/{openCaseId:D}?handler=AcknowledgeCaseAlert",
            Form(
                AntiforgeryValue(readerColleagueEditing),
                ("alertId", alertIdMatch.Groups[1].Value),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("fromDialog", "false"),
                ("section", "overview"))))
        {
            Assert.Equal(HttpStatusCode.Redirect, ackRes.StatusCode);
        }

        var readerAfterAck = await GetHtmlAsync(readerClient, $"/Cases/{openCaseId:D}");
        Assert.DoesNotContain("id=\"case-alert-dialog\"", readerAfterAck, StringComparison.Ordinal);

        // The check before Generate report and Send report still shows an alert
        // this person has acknowledged, with nothing in it that posts.
        var checkPath = $"/Cases/{openCaseId:D}/Section?section=alert-check";
        var check = await GetHtmlAsync(readerClient, checkPath);
        Assert.Contains($"data-check-alert=\"{alertIdMatch.Groups[1].Value}\"", check, StringComparison.Ordinal);
        Assert.Contains("Do not release report before call", check, StringComparison.Ordinal);
        Assert.Contains($">{CaseWorkspaceLabels.Alerts.CheckTitle}</h2>", check, StringComparison.Ordinal);
        Assert.Contains($"data-dialog-close>{CaseWorkspaceLabels.Alerts.GoBack}</button>", check, StringComparison.Ordinal);
        Assert.Contains("data-alert-check-go></button>", check, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", check, StringComparison.Ordinal);

        // A cancelled alert leaves the check; with none standing it is empty.
        var raiserWithAlert = await GetHtmlAsync(raiserClient, $"/Cases/{openCaseId:D}");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var raiserActor = ActionActor.Staff(raiserId, [StaffRole.Engineer]);
            await scope.ServiceProvider.GetRequiredService<CancelCaseAlert>().ExecuteAsync(
                new(openCaseId, Guid.Parse(alertIdMatch.Groups[1].Value), raiserActor, "c1-cancel-open"),
                CancellationToken.None);
        }

        Assert.Contains("data-popup-ack-alert=", raiserWithAlert, StringComparison.Ordinal);
        var emptyCheck = await GetHtmlAsync(readerClient, checkPath);
        Assert.DoesNotContain("data-check-alert=", emptyCheck, StringComparison.Ordinal);
        Assert.DoesNotContain("data-alert-check-go", emptyCheck, StringComparison.Ordinal);

        // Pin a note as it is added: #aside-pinned-notes appears FIRST inside <aside data-case-aside>.
        var raiserNotes = await GetHtmlAsync(raiserClient, $"/Cases/{openCaseId:D}?section=notes");
        Assert.Contains("data-pin-to-sidebar-checkbox", raiserNotes, StringComparison.Ordinal);
        using (var pinNoteRes = await raiserClient.PostAsync(
            $"/Cases/{openCaseId:D}/Tasks?handler=AddNote",
            Form(
                AntiforgeryValue(raiserNotes),
                ("id", openCaseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("note", "Insurer asked for front-quarter photo"),
                ("pin", "true"))))
        {
            Assert.Equal(HttpStatusCode.Redirect, pinNoteRes.StatusCode);
        }

        var withPinHtml = await GetHtmlAsync(readerClient, $"/Cases/{openCaseId:D}?section=notes");
        var asideIndex = withPinHtml.IndexOf("data-case-aside>", StringComparison.Ordinal);
        var pinnedCardIndex = withPinHtml.IndexOf("id=\"aside-pinned-notes\"", StringComparison.Ordinal);
        var firstAsideSectionIndex = withPinHtml.IndexOf("<section", asideIndex, StringComparison.Ordinal);
        Assert.True(asideIndex > 0 && pinnedCardIndex > asideIndex);
        Assert.True(pinnedCardIndex - firstAsideSectionIndex < 60, "Pinned notes card must be the first section in the aside.");
        Assert.Contains("Insurer asked for front-quarter photo", withPinHtml, StringComparison.Ordinal);
        Assert.Contains("id=\"unpin-aside-", withPinHtml, StringComparison.Ordinal);
        Assert.Contains("id=\"pin-note-", withPinHtml, StringComparison.Ordinal);
        // v60: the pin is the button, named for what it does and described by its note,
        // with what Undo needs; a long note is cut by script, so the page draws no cut.
        var unpin = Regex.Match(withPinHtml, "<button[^>]*data-unpin-aside-note=\"[^\"]+\"[^>]*>");
        Assert.True(unpin.Success, "The pinned card offers no pin.");
        Assert.Contains("aria-label=\"Unpin\"", unpin.Value, StringComparison.Ordinal);
        Assert.Contains("aria-describedby=\"pin-text-", unpin.Value, StringComparison.Ordinal);
        Assert.Contains("data-pin-form=\"card\"", withPinHtml, StringComparison.Ordinal);
        Assert.Contains("data-pin-form=\"row\"", withPinHtml, StringComparison.Ordinal);
        Assert.Contains("data-undo-key=\"", withPinHtml, StringComparison.Ordinal);
        Assert.Contains("data-undo-label=\"Undo\"", withPinHtml, StringComparison.Ordinal);
        Assert.Contains("class=\"note is-pinned\"", withPinHtml, StringComparison.Ordinal);
        Assert.Contains("data-more=\"Show more\"", withPinHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("is-clamped", withPinHtml, StringComparison.Ordinal);

        // Closed Case: no pop-up, no Pin/Unpin, no Pin to sidebar checkbox.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var raiserActor = ActionActor.Staff(raiserId, [StaffRole.Engineer]);
            await scope.ServiceProvider.GetRequiredService<RaiseCaseAlert>().ExecuteAsync(
                new(closedCaseId, raiserActor, "c1-closed-alert", "Closed case alert"),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<IAddCaseNote>().ExecuteAsync(
                new(closedCaseId, raiserActor, "c1-closed-note", "Note before close") { Pin = true },
                CancellationToken.None);

            var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(closedCaseId, CancellationToken.None);
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new ClaimCaseEditLeaseRequest(closedCaseId, workflow!.Version, admin, "c1-close-lease"),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ICloseCase>().ExecuteAsync(
                new(closedCaseId, lease.Version, admin, "c1-close-op", "Principal cancelled.", lease.Token, CaseClosureOutcome.PrincipalCancelled),
                CancellationToken.None);
        }

        var closedHtml = await GetHtmlAsync(readerClient, $"/Cases/{closedCaseId:D}?section=notes");
        Assert.DoesNotContain("id=\"case-alert-dialog\"", closedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-alerts-menu-item", closedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("case-alert-check-dialog", closedHtml, StringComparison.Ordinal);
        var closedCheck = await GetHtmlAsync(readerClient, $"/Cases/{closedCaseId:D}/Section?section=alert-check");
        Assert.DoesNotContain("data-check-alert=", closedCheck, StringComparison.Ordinal);
        Assert.DoesNotContain("data-unpin-aside-note=", closedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-pin-note=", closedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-pin-to-sidebar-checkbox", closedHtml, StringComparison.Ordinal);
    }

    private static async Task<Guid> CreateEngineerAsync(IServiceProvider services, string userName, string password)
    {
        var users = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var user = new PegasusIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            IsEnabled = true,
            MustChangePassword = false
        };
        Assert.True((await users.CreateAsync(user, password)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, StaffRole.Engineer.ToString())).Succeeded);
        return user.Id;
    }

    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> factory, string userName, string password)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost:7139")
        });
        var signIn = await GetHtmlAsync(client, "/Account/SignIn");
        using var response = await client.PostAsync(
            "/Account/SignIn",
            Form(AntiforgeryValue(signIn), ("UserName", userName), ("Password", password)));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    private static async Task<string> GetHtmlAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static string AntiforgeryValue(string html)
    {
        var match = AntiforgeryPattern().Match(html);
        Assert.True(match.Success, "Antiforgery token not found in HTML.");
        return match.Groups[1].Value;
    }

    private static FormUrlEncodedContent Form(string antiforgeryToken, params (string Name, string Value)[] values) =>
        new(values
            .Select(value => KeyValuePair.Create(value.Name, value.Value))
            .Append(KeyValuePair.Create("__RequestVerificationToken", antiforgeryToken)));
}
