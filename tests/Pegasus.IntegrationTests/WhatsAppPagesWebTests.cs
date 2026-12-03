using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Stage 2 P6a contract for <c>/WhatsApp</c>, <c>/WhatsApp/Media/{id}</c>,
/// the shell rail &amp; command palette, and the Case <c>Files → WhatsApp · N</c> tab
/// (both standard and Triage Cases).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppPagesWebTests
{
    private const string BusinessChatJid = "447700900401@s.whatsapp.net";
    private const string PrivateChatJid = "447700900402@s.whatsapp.net";
    private static readonly DateTimeOffset At = IntakeWebApplicationFactory.FixedUtcNow;
    private static readonly string[] ColleagueOwnPhones = ["+447700900555"];
    private static readonly byte[] SampleThumbnailJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];

    [Fact]
    public async Task WhenUnconfiguredWhatsAppRoutesReturn404AndShellItemsAreAbsent()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        Guid realCaseId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var created = await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
                new(actor, "wa-unconfigured-case-1", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Jane Doe", ClaimNumber: "WA-0", VehicleRegistration: "AB12CDE")),
                CancellationToken.None);
            realCaseId = created.CaseId;
        }

        using var home = await client.GetAsync("/");
        home.EnsureSuccessStatusCode();
        var homeHtml = await home.Content.ReadAsStringAsync();
        Assert.DoesNotContain("data-nav-whatsapp", homeHtml, StringComparison.Ordinal);

        using var commandDialog = await client.GetAsync("/Notifications?handler=ShellDialog&name=command");
        commandDialog.EnsureSuccessStatusCode();
        var commandHtml = await commandDialog.Content.ReadAsStringAsync();
        Assert.DoesNotContain("data-command-whatsapp", commandHtml, StringComparison.Ordinal);

        using var integrationsPage = await client.GetAsync("/Administration/Integrations");
        integrationsPage.EnsureSuccessStatusCode();
        var integrationsHtml = await integrationsPage.Content.ReadAsStringAsync();
        Assert.DoesNotContain("data-integrations-whatsapp", integrationsHtml, StringComparison.Ordinal);

        using var waPage = await client.GetAsync("/WhatsApp");
        Assert.Equal(HttpStatusCode.NotFound, waPage.StatusCode);

        using var media = await client.GetAsync($"/WhatsApp/Media/{Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.NotFound, media.StatusCode);

        using var caseTab = await client.GetAsync($"/Cases/{realCaseId:D}?handler=WhatsAppTab");
        Assert.Equal(HttpStatusCode.NotFound, caseTab.StatusCode);
    }

    [Fact]
    public async Task WhenConfiguredWhatsAppPageExcludesPrivateByDefaultAndSupportsAllCategoriesAndChatSkip()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:BridgeToken", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        await SeedChatsAsync(factory.Services);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IWhatsAppBridgeStates>();
            await bridge.RecordAsync(
                new WhatsAppBridgeHealthReport("OFFICE-PC", true, 2, 1, 0, 0, 0, null, false, At, 1),
                batchAccepted: true,
                At,
                CancellationToken.None);
        }

        using var defaultPage = await client.GetAsync("/WhatsApp");
        defaultPage.EnsureSuccessStatusCode();
        var defaultHtml = await defaultPage.Content.ReadAsStringAsync();

        Assert.DoesNotContain("data-nav-whatsapp", defaultHtml, StringComparison.Ordinal);
        Assert.Matches(
            @"<a\b[^>]*class=""nav-link""[^>]*aria-current=""page""[^>]*href=""/Administration""|<a\b[^>]*href=""/Administration""[^>]*aria-current=""page""",
            defaultHtml);
        Assert.Contains($"<p class=\"eyebrow\">{OperatorLabels.Nav.Administration}</p>", defaultHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-back-integrations", defaultHtml, StringComparison.Ordinal);
        Assert.Contains("href=\"/Administration/Integrations\"", defaultHtml, StringComparison.Ordinal);
        Assert.Contains("data-whatsapp-workbench", defaultHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("kept 14 days", defaultHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Messages with no Case link kept", defaultHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Business (default)", defaultHtml, StringComparison.Ordinal);
        var categorySelect = Regex.Match(
            defaultHtml,
            """<select id="wa-category-select".*?</select>""",
            RegexOptions.Singleline).Value;
        Assert.Single(Regex.Matches(categorySelect, ">Business</option>"));
        Assert.Contains("Oakwood Repairs", defaultHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Family Chat", defaultHtml, StringComparison.Ordinal);

        using var commandDialog = await client.GetAsync("/Notifications?handler=ShellDialog&name=command");
        commandDialog.EnsureSuccessStatusCode();
        var commandHtml = await commandDialog.Content.ReadAsStringAsync();
        Assert.DoesNotContain("data-command-whatsapp", commandHtml, StringComparison.Ordinal);

        using var integrationsPage = await client.GetAsync("/Administration/Integrations");
        integrationsPage.EnsureSuccessStatusCode();
        var integrationsHtml = await integrationsPage.Content.ReadAsStringAsync();
        Assert.Contains("data-integrations-whatsapp", integrationsHtml, StringComparison.Ordinal);
        Assert.Contains("data-integrations-whatsapp-open", integrationsHtml, StringComparison.Ordinal);
        Assert.Contains("href=\"/WhatsApp\"", integrationsHtml, StringComparison.Ordinal);
        Assert.Contains("Current &#xB7; Last report", integrationsHtml, StringComparison.Ordinal);

        using var allPage = await client.GetAsync($"/WhatsApp?category={WhatsAppAuditCategories.All}");
        allPage.EnsureSuccessStatusCode();
        var allHtml = await allPage.Content.ReadAsStringAsync();
        Assert.Contains("Oakwood Repairs", allHtml, StringComparison.Ordinal);
        Assert.Contains("Family Chat", allHtml, StringComparison.Ordinal);

        using var paged = await client.GetAsync($"/WhatsApp?category={WhatsAppAuditCategories.All}&chatSkip=1");
        paged.EnsureSuccessStatusCode();
        var pagedHtml = await paged.Content.ReadAsStringAsync();
        Assert.Contains("data-wa-chat-pager", pagedHtml, StringComparison.Ordinal);
        Assert.Contains(">Previous</a>", pagedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CaseAndTriagePagesRenderWhatsAppTabContactFeedLinkUnlinkRefusalAndSafeMedia()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:BridgeToken", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        var (inspectionId, triageId, keptMessageId, revokedMessageId, jpegBytes) =
            await SeedCaseAndMessagesAsync(factory.Services);
        Guid chatId;
        string triageReference;
        await using (var scope = factory.Services.CreateAsyncScope())
        await using (var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            chatId = await context.Set<WhatsAppChatEntity>()
                .Where(chat => chat.ChatJid == BusinessChatJid)
                .Select(chat => chat.Id)
                .SingleAsync();
            triageReference = await context.Cases
                .Where(item => item.Id == triageId)
                .Select(item => item.Reference)
                .SingleAsync();

            // A Received date staff changed does not move where the contact's
            // messages start: they still show from the day it was received.
            var inspectionCase = await context.Cases.SingleAsync(item => item.Id == inspectionId);
            inspectionCase.CorrectedReceivedAtUtc = At.AddYears(1);
            await context.SaveChangesAsync();
        }

        // Standard Case page renders Files -> WhatsApp · 0 tab.
        using var casePage = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        casePage.EnsureSuccessStatusCode();
        var caseHtml = await casePage.Content.ReadAsStringAsync();
        Assert.Contains("id=\"case-files-whatsapp\"", caseHtml, StringComparison.Ordinal);
        Assert.Contains("data-case-whatsapp-host", caseHtml, StringComparison.Ordinal);

        // Triage Case page also renders Files -> WhatsApp · 0 tab.
        using var triagePage = await client.GetAsync($"/Cases/{triageId:D}");
        triagePage.EnsureSuccessStatusCode();
        var triageHtml = await triagePage.Content.ReadAsStringAsync();
        Assert.Contains("id=\"triage-files-whatsapp\"", triageHtml, StringComparison.Ordinal);
        Assert.Contains("data-case-whatsapp-host", triageHtml, StringComparison.Ordinal);

        // Contact feed resolves Principal contact via ContactsAsync, ANDs VRM + search text,
        // marks form data-no-inplace, renders kept file for viewer, and hides revoked body.
        using var contactTab = await client.GetAsync(
            $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=contact&filter=vrm&search=bumper");
        contactTab.EnsureSuccessStatusCode();
        var contactHtml = await contactTab.Content.ReadAsStringAsync();
        Assert.Contains("data-no-inplace", contactHtml, StringComparison.Ordinal);
        Assert.Contains("Principal", contactHtml, StringComparison.Ordinal);
        Assert.Contains("Front bumper damage on XY12 ZZZ", contactHtml, StringComparison.Ordinal);
        Assert.Contains("data-evidence-item", contactHtml, StringComparison.Ordinal);
        Assert.Contains($"/WhatsApp/Media/{keptMessageId:D}", contactHtml, StringComparison.Ordinal);

        // Unfiltered contact feed shows the revoked message as "Message deleted".
        using var allContactTab = await client.GetAsync(
            $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        allContactTab.EnsureSuccessStatusCode();
        var allContactHtml = await allContactTab.Content.ReadAsStringAsync();
        Assert.Contains("Message deleted", allContactHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret revoked caption", allContactHtml, StringComparison.Ordinal);

        // Link message to standard Case via POST and verify it appears in the Linked sub-tab.
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var linkResponse = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
                new KeyValuePair<string, string>("messageIds", keptMessageId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-link-wa-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, linkResponse.StatusCode);
        Assert.Contains("#case-files-whatsapp", linkResponse.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        using var linkedTab = await client.GetAsync(
            $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        linkedTab.EnsureSuccessStatusCode();
        var linkedHtml = await linkedTab.Content.ReadAsStringAsync();
        Assert.Contains("Linked to Case (1)", linkedHtml, StringComparison.Ordinal);
        Assert.Contains("Front bumper damage on XY12 ZZZ", linkedHtml, StringComparison.Ordinal);
        // Open in WhatsApp opens the chat of the newest message shown.
        Assert.Contains($"href=\"/WhatsApp?chatId={chatId:D}\"", linkedHtml, StringComparison.Ordinal);

        // Refused Link (unknown message id) redirects and surfaces Core's refusal notice on the Case page.
        var refuseToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var refuseResponse = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", refuseToken),
                new KeyValuePair<string, string>("messageIds", Guid.NewGuid().ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-link-wa-missing")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, refuseResponse.StatusCode);
        using var afterRefusal = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        afterRefusal.EnsureSuccessStatusCode();
        var afterRefusalHtml = await afterRefusal.Content.ReadAsStringAsync();
        Assert.Contains("One or more selected messages could not be found.", afterRefusalHtml, StringComparison.Ordinal);

        // Unlink message from standard Case via POST and verify count returns to 0.
        var unlinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var unlinkResponse = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=UnlinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", unlinkToken),
                new KeyValuePair<string, string>("messageId", keptMessageId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-unlink-wa-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, unlinkResponse.StatusCode);

        using var afterUnlinkTab = await client.GetAsync(
            $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        afterUnlinkTab.EnsureSuccessStatusCode();
        var afterUnlinkHtml = await afterUnlinkTab.Content.ReadAsStringAsync();
        Assert.Contains("Linked to Case (0)", afterUnlinkHtml, StringComparison.Ordinal);

        // With no confirmed chat, the feed says so and names no contact.
        await SetContactLinkStateAsync(factory.Services, chatId, WhatsAppLinkStates.Suggested);
        using var noChatsTab = await client.GetAsync(
            $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        noChatsTab.EnsureSuccessStatusCode();
        var noChatsHtml = WebUtility.HtmlDecode(await noChatsTab.Content.ReadAsStringAsync());
        Assert.Contains(OperatorLabels.WhatsApp.NoContactChats, noChatsHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-wa-contact-form", noChatsHtml, StringComparison.Ordinal);
        await SetContactLinkStateAsync(factory.Services, chatId, WhatsAppLinkStates.Confirmed);

        // Triage Case WhatsAppTab GET answers on a Triage Case and resolves its Principal contact.
        using var triageTab = await client.GetAsync(
            $"/Cases/{triageId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        triageTab.EnsureSuccessStatusCode();
        var triageTabHtml = await triageTab.Content.ReadAsStringAsync();
        Assert.Contains("Principal", triageTabHtml, StringComparison.Ordinal);
        Assert.Contains("Front bumper damage on XY12 ZZZ", triageTabHtml, StringComparison.Ordinal);

        // Triage Case Link & Unlink POSTs resolve Case kind from Core, redirect to #triage-files-whatsapp and write TriageStatus.
        var triageToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var triageLinkResponse = await client.PostAsync(
            $"/Cases/{triageId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", triageToken),
                new KeyValuePair<string, string>("messageIds", keptMessageId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-link-wa-triage-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, triageLinkResponse.StatusCode);
        Assert.Contains("#triage-files-whatsapp", triageLinkResponse.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        using var triageAfterLink = await client.GetAsync($"/Cases/{triageId:D}");
        triageAfterLink.EnsureSuccessStatusCode();
        var triageAfterLinkHtml = await triageAfterLink.Content.ReadAsStringAsync();
        Assert.Contains("Linked to this Case.", triageAfterLinkHtml, StringComparison.Ordinal);

        var triageUnlinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var triageUnlinkResponse = await client.PostAsync(
            $"/Cases/{triageId:D}?handler=UnlinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", triageUnlinkToken),
                new KeyValuePair<string, string>("messageId", keptMessageId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-unlink-wa-triage-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, triageUnlinkResponse.StatusCode);
        Assert.Contains("#triage-files-whatsapp", triageUnlinkResponse.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        // The WhatsApp page finds a Triage Case and links a message to it.
        using var triageOptions = await client.GetAsync($"/WhatsApp?handler=CaseOptions&q={triageReference}");
        triageOptions.EnsureSuccessStatusCode();
        Assert.Contains($"value=\"{triageReference}\"", await triageOptions.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var pageLinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var pageLinkResponse = await client.PostAsync(
            "/WhatsApp?handler=LinkMessages",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", pageLinkToken),
                new KeyValuePair<string, string>("messageIds", keptMessageId.ToString("D")),
                new KeyValuePair<string, string>("caseReference", triageReference),
                new KeyValuePair<string, string>("operationKey", "test-page-link-wa-triage-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, pageLinkResponse.StatusCode);
        using var triageLinkedTab = await client.GetAsync($"/Cases/{triageId:D}?handler=WhatsAppTab&mode=linked");
        triageLinkedTab.EnsureSuccessStatusCode();
        Assert.Contains("Linked to Case (1)", await triageLinkedTab.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Kept JPEG serves inline with NoStore (revoked files must not stay cached); revoked media returns 404.
        using var mediaOk = await client.GetAsync($"/WhatsApp/Media/{keptMessageId:D}");
        mediaOk.EnsureSuccessStatusCode();
        Assert.Equal("image/jpeg", mediaOk.Content.Headers.ContentType?.MediaType);
        Assert.True(mediaOk.Headers.CacheControl?.NoStore);
        Assert.Equal(jpegBytes, await mediaOk.Content.ReadAsByteArrayAsync());

        using var mediaRevoked = await client.GetAsync($"/WhatsApp/Media/{revokedMessageId:D}");
        Assert.Equal(HttpStatusCode.NotFound, mediaRevoked.StatusCode);

        // The small picture the message carries is served the same way; a message without one, or revoked, has none.
        using var thumbnail = await client.GetAsync($"/WhatsApp/Media/{keptMessageId:D}?thumbnail=true");
        thumbnail.EnsureSuccessStatusCode();
        Assert.Equal("image/jpeg", thumbnail.Content.Headers.ContentType?.MediaType);
        Assert.True(thumbnail.Headers.CacheControl?.NoStore);
        Assert.Equal(jpegBytes, await thumbnail.Content.ReadAsByteArrayAsync());
        using var noThumbnail = await client.GetAsync($"/WhatsApp/Media/{revokedMessageId:D}?thumbnail=true");
        Assert.Equal(HttpStatusCode.NotFound, noThumbnail.StatusCode);
    }

    [Fact]
    public async Task AdminContactLinkingRelinkFileCollectionAndEngineerForbidden()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:BridgeToken", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        Guid chatId;
        Guid orgId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
            var hash = new string('C', 64);
            await store.ApplyBatchAsync(
                new(
                    Guid.NewGuid(), false, At,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, At, 1),
                    null,
                    [new WhatsAppChatInput(BusinessChatJid, "QDOS Desk", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                    null,
                    [
                        EmptyMessage("wa-msg-cached", BusinessChatJid, At) with
                        {
                            MessageType = "image",
                            FileName = "cached.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 1024,
                            FileHash = hash,
                            IsMediaLocallyCached = true
                        }
                    ],
                    null, null, null),
                WhatsAppOwnNumbers.None, At, CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var principal = await SeededPrincipals.QdosAsync(context);
            orgId = principal.OrganizationId;
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(c => c.ChatJid == BusinessChatJid);
            chatId = chat.Id;
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = chatId,
                OrganizationId = orgId,
                State = WhatsAppLinkStates.Suggested,
                EvidenceKind = WhatsAppLinkEvidence.Phone,
                EvidenceSummary = "phone=447700900401",
                CreatedAtUtc = At,
                OperationKey = "wa-admin-suggest-1",
                Version = 1
            });
            await context.SaveChangesAsync();
        }

        // Admin sees Confirm, Dismiss, Add contact link and File collection; a cached file says it was not collected and cannot be asked for.
        using var initial = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        initial.EnsureSuccessStatusCode();
        var initialHtml = await initial.Content.ReadAsStringAsync();
        Assert.Contains($"data-wa-confirm-contact=\"{orgId:D}\"", initialHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-dismiss-contact=\"{orgId:D}\"", initialHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-file-collection-form", initialHtml, StringComparison.Ordinal);
        Assert.Contains("cached.jpg", initialHtml, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WhatsApp.NotCollectedNoContact, WebUtility.HtmlDecode(initialHtml), StringComparison.Ordinal);
        Assert.DoesNotContain("Request file", initialHtml, StringComparison.Ordinal);

        // ContactOptions endpoint returns QDOS with its current version for Admin.
        using var optionsRes = await client.GetAsync($"/WhatsApp?handler=ContactOptions&chatId={chatId:D}&q=QDOS");
        optionsRes.EnsureSuccessStatusCode();
        var optionsJson = await optionsRes.Content.ReadAsStringAsync();
        Assert.Contains(orgId.ToString("D"), optionsJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"version\":1", optionsJson, StringComparison.Ordinal);

        // Confirm suggested contact.
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var confirmRes = await client.PostAsync(
            "/WhatsApp?handler=ConfirmContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "1"),
                new KeyValuePair<string, string>("contactName", "QDOS"),
                new KeyValuePair<string, string>("contactRole", "principal"),
                new KeyValuePair<string, string>("operationKey", "wa-admin-confirm-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, confirmRes.StatusCode);

        using var afterConfirm = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        afterConfirm.EnsureSuccessStatusCode();
        var afterConfirmHtml = await afterConfirm.Content.ReadAsStringAsync();
        Assert.Contains("Confirmed Principal: QDOS.", afterConfirmHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-unlink-contact=\"{orgId:D}\"", afterConfirmHtml, StringComparison.Ordinal);

        // Edit contact note (version is now 2).
        var noteToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var noteRes = await client.PostAsync(
            "/WhatsApp?handler=SetContactNote",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", noteToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "2"),
                new KeyValuePair<string, string>("note", "Main claims desk"),
                new KeyValuePair<string, string>("operationKey", "wa-admin-note-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, noteRes.StatusCode);

        using var afterNote = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        afterNote.EnsureSuccessStatusCode();
        var afterNoteHtml = await afterNote.Content.ReadAsStringAsync();
        Assert.Contains("Note updated.", afterNoteHtml, StringComparison.Ordinal);
        Assert.Contains("data-link-note=\"Main claims desk\"", afterNoteHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("· Main claims desk", afterNoteHtml, StringComparison.Ordinal);
        Assert.Contains($"/Administration/Contacts/Edit/{orgId:D}", afterNoteHtml, StringComparison.Ordinal);

        // Set per-chat file collection override to false (chat version starts at 1 after ApplyBatchAsync).
        var collectToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var collectRes = await client.PostAsync(
            "/WhatsApp?handler=SetFileCollection",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", collectToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("collect", "false"),
                new KeyValuePair<string, string>("expectedVersion", "1"),
                new KeyValuePair<string, string>("operationKey", "wa-admin-collect-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, collectRes.StatusCode);

        using var afterCollect = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        afterCollect.EnsureSuccessStatusCode();
        var afterCollectHtml = await afterCollect.Content.ReadAsStringAsync();
        Assert.Contains("File collection updated.", afterCollectHtml, StringComparison.Ordinal);

        // Unlink confirmed contact (version is now 3 -> becomes 4 dismissed).
        var unlinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var unlinkRes = await client.PostAsync(
            "/WhatsApp?handler=UnlinkContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", unlinkToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "3"),
                new KeyValuePair<string, string>("operationKey", "wa-admin-unlink-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, unlinkRes.StatusCode);

        using var afterUnlink = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        afterUnlink.EnsureSuccessStatusCode();
        var afterUnlinkHtml = await afterUnlink.Content.ReadAsStringAsync();
        Assert.Contains("Contact link removed.", afterUnlinkHtml, StringComparison.Ordinal);

        // Relink the previously unlinked contact using the version returned by ContactOptions (version 4).
        using var relinkOptionsRes = await client.GetAsync($"/WhatsApp?handler=ContactOptions&chatId={chatId:D}&q=QDOS");
        relinkOptionsRes.EnsureSuccessStatusCode();
        var relinkOptionsJson = await relinkOptionsRes.Content.ReadAsStringAsync();
        Assert.Contains("\"version\":4", relinkOptionsJson, StringComparison.Ordinal);

        var relinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var relinkRes = await client.PostAsync(
            "/WhatsApp?handler=ConfirmContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", relinkToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "4"),
                new KeyValuePair<string, string>("operationKey", "wa-admin-relink-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, relinkRes.StatusCode);

        using var afterRelink = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        afterRelink.EnsureSuccessStatusCode();
        var afterRelinkHtml = await afterRelink.Content.ReadAsStringAsync();
        Assert.Contains("Contact link saved.", afterRelinkHtml, StringComparison.Ordinal);
        Assert.Contains($"data-confirmed-contact=\"{orgId:D}\"", afterRelinkHtml, StringComparison.Ordinal);

        // Engineer sees no admin controls and receives 403 Forbidden (never 500) on admin handlers.
        using var engFactory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("WhatsApp:BridgeToken", "test-whatsapp-pages-token");
            builder.ConfigureServices(services =>
                services.PostConfigure<PolicySchemeOptions>(
                    "Pegasus",
                    options => options.ForwardDefaultSelector = static _ =>
                        IdentityConstants.ApplicationScheme));
        });
        await using (var scope = engFactory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
            var user = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = "wa-engineer", IsEnabled = true, MustChangePassword = false };
            Assert.True((await users.CreateAsync(user, "Password-1")).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, StaffRole.Engineer.ToString())).Succeeded);
        }
        using var engClient = await SignInAsync(engFactory, "wa-engineer", "Password-1");
        using var engPage = await engClient.GetAsync($"/WhatsApp?chatId={chatId:D}");
        engPage.EnsureSuccessStatusCode();
        var engHtml = await engPage.Content.ReadAsStringAsync();
        Assert.DoesNotContain("data-wa-file-collection-form", engHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wa-link-contact-open", engHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wa-confirm-contact=", engHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wa-back-integrations", engHtml, StringComparison.Ordinal);

        using var engOptions = await engClient.GetAsync($"/WhatsApp?handler=ContactOptions&chatId={chatId:D}&q=QDOS");
        Assert.Equal(HttpStatusCode.Redirect, engOptions.StatusCode);
        Assert.Contains("/Account/AccessDenied", engOptions.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        var engToken = ExtractAntiforgery(engHtml);
        using var engConfirm = await engClient.PostAsync(
            "/WhatsApp?handler=ConfirmContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", engToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-eng-confirm")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, engConfirm.StatusCode);
        Assert.Contains("/Account/AccessDenied", engConfirm.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        using var engCollect = await engClient.PostAsync(
            "/WhatsApp?handler=SetFileCollection",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", engToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("collect", "false"),
                new KeyValuePair<string, string>("expectedVersion", "1"),
                new KeyValuePair<string, string>("operationKey", "wa-eng-collect")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, engCollect.StatusCode);
        Assert.Contains("/Account/AccessDenied", engCollect.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CaseWhatsAppActionsKeepEditSessionAcrossFileAndChaseGateQueryByStateAndALinkedFileWaitsOnTriage()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:BridgeToken", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        var (inspectionId, triageId, keptInboundId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);

        // Seed an outbound kept JPEG (for File to Case + Record chase) and a cached uncollected file (linked to the Triage Case).
        Guid outboundId;
        Guid uncollectedId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
            var staging = scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>();
            var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(2);
            var hashOut = new string('D', 64);
            var hashUnc = new string('E', 64);
            var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
            await store.ApplyBatchAsync(
                new(
                    Guid.NewGuid(), false, now,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, now, 1),
                    null,
                    [new WhatsAppChatInput(BusinessChatJid, "QDOS Desk", false, null, null, null, null, null, false, now, 0, 0, null, false, false)],
                    null,
                    [
                        EmptyMessage("wa-msg-outbound", BusinessChatJid, now) with
                        {
                            FromMe = true,
                            MessageType = "image",
                            Caption = "Chasing images for XY12 ZZZ",
                            FileName = "chase.jpg",
                            MimeType = "image/jpeg",
                            FileSize = jpegBytes.Length,
                            FileHash = hashOut,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-msg-triage-uncached", BusinessChatJid, now.AddMinutes(1)) with
                        {
                            MessageType = "image",
                            FileName = "triage-photo.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 1024,
                            FileHash = hashUnc,
                            IsMediaLocallyCached = true
                        }
                    ],
                    null, null, null),
                WhatsAppOwnNumbers.None, now, CancellationToken.None);
            var outKey = await staging.StoreAsync(hashOut, jpegBytes, "image/jpeg", CancellationToken.None);
            await store.RecordStagedMediaAsync("wa-msg-outbound", outKey, hashOut, now, CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            outboundId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-msg-outbound")
                .Select(m => m.Id)
                .SingleAsync();
            uncollectedId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-msg-triage-uncached")
                .Select(m => m.Id)
                .SingleAsync();
        }

        // Link both outbound and inbound messages to inspection Case (currently NotReady).
        var linkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var linkRes = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", linkToken),
                new KeyValuePair<string, string>("messageIds", outboundId.ToString("D")),
                new KeyValuePair<string, string>("messageIds", keptInboundId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-actions-link-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, linkRes.StatusCode);

        // Claim an edit lease on the NotReady Case.
        long caseVersion;
        string leaseToken;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(inspectionId, CancellationToken.None);
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new ClaimCaseEditLeaseRequest(inspectionId, workflow!.Version, actor, "wa-actions-lease-1"),
                CancellationToken.None);
            caseVersion = lease.Version;
            leaseToken = lease.Token;
        }

        // Fragment GET with edit lease on NotReady: File to Case & Chase shown on outbound; Query ABSENT (not Report sent).
        using var tabReq = new HttpRequestMessage(HttpMethod.Get, $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        tabReq.Headers.Add("X-Pegasus-Edit-Lease", leaseToken);
        using var tabRes = await client.SendAsync(tabReq);
        tabRes.EnsureSuccessStatusCode();
        var tabHtml = await tabRes.Content.ReadAsStringAsync();
        Assert.Contains($"data-case-wa-file=\"{outboundId:D}\"", tabHtml, StringComparison.Ordinal);
        Assert.Contains($"data-case-wa-chase-panel=\"{outboundId:D}\"", tabHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-case-wa-chase-panel=\"{keptInboundId:D}\"", tabHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-wa-query-panel=", tabHtml, StringComparison.Ordinal);

        // File kept JPEG to Case: ExecuteCaseCommandAsync reclaims the lease so the Case stays in edit mode.
        var fileToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var fileRes = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=FileWhatsAppMedia",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", fileToken),
                new KeyValuePair<string, string>("messageId", outboundId.ToString("D")),
                new KeyValuePair<string, string>("target", WhatsAppFileTarget.Image.ToString()),
                new KeyValuePair<string, string>("expectedVersion", caseVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("editLeaseToken", leaseToken),
                new KeyValuePair<string, string>("operationKey", "wa-actions-file-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, fileRes.StatusCode);

        using var afterFilePage = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        afterFilePage.EnsureSuccessStatusCode();
        var afterFileHtml = await afterFilePage.Content.ReadAsStringAsync();
        Assert.Contains("Filed to Case Images.", afterFileHtml, StringComparison.Ordinal);
        var reclaimedLeaseMatch = Regex.Match(afterFileHtml, """name="editLeaseToken"\s+value="([^"]+)""");
        var reclaimedVersionMatch = Regex.Match(afterFileHtml, """name="expectedVersion"\s+value="(\d+)""");
        Assert.True(reclaimedLeaseMatch.Success, "Case must remain in edit mode with a reclaimed lease after filing.");
        Assert.True(reclaimedVersionMatch.Success);
        var reclaimedLease = reclaimedLeaseMatch.Groups[1].Value;
        var reclaimedVersion = reclaimedVersionMatch.Groups[1].Value;
        Assert.NotEqual(leaseToken, reclaimedLease);

        // Record WhatsApp chase using the reclaimed lease (Case stays in edit mode).
        var chaseToken = ExtractAntiforgery(afterFileHtml);
        using var chaseRes = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=RecordWhatsAppChase",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", chaseToken),
                new KeyValuePair<string, string>("messageId", outboundId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", reclaimedVersion),
                new KeyValuePair<string, string>("editLeaseToken", reclaimedLease),
                new KeyValuePair<string, string>("targetParty", "QDOS Desk"),
                new KeyValuePair<string, string>("outcome", "Answered"),
                new KeyValuePair<string, string>("note", "Confirmed photos sent"),
                new KeyValuePair<string, string>("operationKey", "wa-actions-chase-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, chaseRes.StatusCode);

        using var afterChasePage = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        afterChasePage.EnsureSuccessStatusCode();
        var afterChaseHtml = await afterChasePage.Content.ReadAsStringAsync();
        Assert.Contains("Chase recorded.", afterChaseHtml, StringComparison.Ordinal);

        // Move Case to ReportSent: Open query is now offered on the inbound message and succeeds.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {CaseLifecycleState.ReportSent.ToString()} WHERE CaseId = {inspectionId}");
        }

        using var reportSentTab = await client.GetAsync($"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        reportSentTab.EnsureSuccessStatusCode();
        var reportSentHtml = await reportSentTab.Content.ReadAsStringAsync();
        Assert.Contains($"data-case-wa-query-panel=\"{keptInboundId:D}\"", reportSentHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-case-wa-query-panel=\"{outboundId:D}\"", reportSentHtml, StringComparison.Ordinal);

        var queryToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var queryRes = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=OpenWhatsAppQuery",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", queryToken),
                new KeyValuePair<string, string>("messageId", keptInboundId.ToString("D")),
                new KeyValuePair<string, string>("details", "Asked for estimate breakdown"),
                new KeyValuePair<string, string>("operationKey", "wa-actions-query-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, queryRes.StatusCode);

        using var afterQueryPage = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        afterQueryPage.EnsureSuccessStatusCode();
        var afterQueryHtml = await afterQueryPage.Content.ReadAsStringAsync();
        Assert.Contains("Query opened.", afterQueryHtml, StringComparison.Ordinal);

        // Reload Linked tab: shows Filed in Images and Chase recorded.
        using var afterActionsTab = await client.GetAsync($"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        afterActionsTab.EnsureSuccessStatusCode();
        var afterActionsHtml = await afterActionsTab.Content.ReadAsStringAsync();
        Assert.Contains("Filed in Images", afterActionsHtml, StringComparison.Ordinal);
        Assert.Contains("Chase recorded", afterActionsHtml, StringComparison.Ordinal);

        // A cached file of a message linked to a Triage Case is asked for by the link.
        var triageLinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var triageLinkRes = await client.PostAsync(
            $"/Cases/{triageId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", triageLinkToken),
                new KeyValuePair<string, string>("messageIds", uncollectedId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-triage-link-uncollected")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, triageLinkRes.StatusCode);
        Assert.Contains("#triage-files-whatsapp", triageLinkRes.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        using var triageLinkedTab = await client.GetAsync($"/Cases/{triageId:D}?handler=WhatsAppTab&mode=linked");
        triageLinkedTab.EnsureSuccessStatusCode();
        var triageLinkedHtml = await triageLinkedTab.Content.ReadAsStringAsync();
        Assert.Contains("triage-photo.jpg", triageLinkedHtml, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WhatsApp.WaitingForUpload, triageLinkedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Request file", triageLinkedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyDeploymentOutboundLabelUnknownTypeAlbumAndRoleTakenConfirmOmitted()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:BridgeToken", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        // Empty deployment shows "No chats yet."
        using var emptyRes = await client.GetAsync("/WhatsApp");
        emptyRes.EnsureSuccessStatusCode();
        var emptyHtml = await emptyRes.Content.ReadAsStringAsync();
        Assert.Contains(OperatorLabels.WhatsApp.NoChatsYet, emptyHtml, StringComparison.Ordinal);

        Guid chatId;
        Guid quoteParentId;
        Guid firstImageId;
        Guid secondImageId;
        Guid partLinkedAId;
        Guid partLinkedBId;
        Guid competingOrgId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
            var createCase = scope.ServiceProvider.GetRequiredService<ICreateManualCase>();
            var linkMessages = scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesToCase>();
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var linkedCase = await createCase.ExecuteAsync(
                new(actor, "wa-redesign-case-1", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Pat Reed", ClaimNumber: "WA-RD-1", VehicleRegistration: "RD12ABC")),
                CancellationToken.None);

            var hash1 = new string('1', 64);
            var hash2 = new string('2', 64);
            var hash3 = new string('3', 64);
            var hash4 = new string('4', 64);
            var hash5 = new string('5', 64);
            var hashVoice = new string('6', 64);
            var ownNumbers = new WhatsAppOwnNumbers(ColleagueOwnPhones);
            await store.ApplyBatchAsync(
                new(
                    Guid.NewGuid(), false, At,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, At, 1),
                    null,
                    [new WhatsAppChatInput(BusinessChatJid, "Northgate Desk", true, null, "Northgate Desk", "Main claims group description", null, null, false, At, 0, 0, null, false, false)],
                    null,
                    [
                        EmptyMessage("false_447700900401@g.us_3EB0REALSTANZA_447700900999@s.whatsapp.net", BusinessChatJid, At) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            Body = "Parent question for quote test."
                        },
                        EmptyMessage("wa-redesign-me", BusinessChatJid, At.AddSeconds(5)) with
                        {
                            FromMe = true,
                            SenderDisplayName = "Me",
                            QuotedStanzaId = "3EB0REALSTANZA",
                            QuotedBody = "Parent question for quote test.",
                            Body = "Confirmed, thanks."
                        },
                        EmptyMessage("wa-redesign-colleague", BusinessChatJid, At.AddSeconds(8)) with
                        {
                            FromMe = false,
                            SenderDisplayName = "Alex Colleague",
                            SenderPhoneNormalized = "447700900555",
                            Body = "Colleague follow-up."
                        },
                        EmptyMessage("wa-redesign-poll", BusinessChatJid, At.AddSeconds(10)) with
                        {
                            MessageType = "poll_creation",
                            Body = null
                        },
                        EmptyMessage("wa-redesign-ptt", BusinessChatJid, At.AddSeconds(12)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "ptt",
                            FileName = "voice.ogg",
                            MimeType = "audio/ogg",
                            FileSize = 4096,
                            FileHash = hashVoice,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-redesign-alb-1", BusinessChatJid, At.AddSeconds(20)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            Caption = "First photo caption",
                            FileName = "front.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = hash1,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-redesign-alb-2", BusinessChatJid, At.AddSeconds(30)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            FileName = "side.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = hash2,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-redesign-alb-3-captioned", BusinessChatJid, At.AddSeconds(40)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            Caption = "Second photo caption must not drop",
                            FileName = "rear.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = hash3,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-redesign-part-a", BusinessChatJid, At.AddMinutes(5)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            FileName = "linked-a.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = hash4,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-redesign-part-b", BusinessChatJid, At.AddMinutes(5).AddSeconds(10)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            FileName = "unlinked-b.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = hash5,
                            IsMediaLocallyCached = true
                        }
                    ],
                    null, null, null),
                ownNumbers, At, CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var principal = await SeededPrincipals.QdosAsync(context);
            competingOrgId = Guid.NewGuid();
            context.Add(new OrganizationEntity
            {
                Id = competingOrgId,
                Role = "principal",
                Name = "Competing Principal Ltd",
                Version = 0
            });
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(c => c.ChatJid == BusinessChatJid);
            chatId = chat.Id;
            quoteParentId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "false_447700900401@g.us_3EB0REALSTANZA_447700900999@s.whatsapp.net")
                .Select(m => m.Id)
                .SingleAsync();
            firstImageId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-redesign-alb-1")
                .Select(m => m.Id)
                .SingleAsync();
            secondImageId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-redesign-alb-2")
                .Select(m => m.Id)
                .SingleAsync();
            partLinkedAId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-redesign-part-a")
                .Select(m => m.Id)
                .SingleAsync();
            partLinkedBId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-redesign-part-b")
                .Select(m => m.Id)
                .SingleAsync();

            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = chatId,
                OrganizationId = principal.OrganizationId,
                State = WhatsAppLinkStates.Confirmed,
                EvidenceKind = WhatsAppLinkEvidence.Staff,
                CreatedAtUtc = At,
                OperationKey = "wa-redesign-confirmed-principal",
                Version = 1
            });
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = chatId,
                OrganizationId = competingOrgId,
                State = WhatsAppLinkStates.Suggested,
                EvidenceKind = WhatsAppLinkEvidence.Name,
                EvidenceSummary = "name=COMPETING",
                CreatedAtUtc = At,
                OperationKey = "wa-redesign-suggested-principal",
                Version = 1
            });
            await context.SaveChangesAsync();

            // Link only part A of the second image pair so it must not group with unlinked part B.
            await linkMessages.ExecuteAsync(
                new WhatsAppManualCaseLink(actor, linkedCase.CaseId, [partLinkedAId], null, "wa-redesign-part-link-1"),
                CancellationToken.None);
        }

        using var pageRes = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        pageRes.EnsureSuccessStatusCode();
        var html = await pageRes.Content.ReadAsStringAsync();

        // Outbound FromMe reads Collision Engineers (never Me); colleague's own phone keeps colleague's name on outbound side.
        Assert.Contains("<div class=\"wa-run-sender\">Collision Engineers</div>", html, StringComparison.Ordinal);
        Assert.Contains("<div class=\"wa-run-sender\">Alex Colleague</div>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Me<", html, StringComparison.Ordinal);

        // Bare stanza quote links to real-shaped stored provider id and shows parent sender name.
        Assert.Contains($"<a class=\"wa-quote\" href=\"#wa-msg-{quoteParentId:D}\">", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"wa-quote-sender\">Ray</span>", html, StringComparison.Ordinal);

        // Unknown/non-text message type renders exact muted element; voice note with file hash renders Audio not collected.
        Assert.Contains($"<div class=\"wa-msg-body wa-msg-body--muted\">{OperatorLabels.WhatsApp.Poll}</div>", html, StringComparison.Ordinal);
        Assert.Contains($"<div class=\"wa-msg-body wa-msg-body--muted\">{OperatorLabels.WhatsApp.AudioNotCollected}</div>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("voice.ogg", html, StringComparison.Ordinal);

        // Group description is rendered.
        Assert.Contains("Main claims group description", html, StringComparison.Ordinal);

        // Consecutive uncaptioned images group as one album; a subsequent captioned photo breaks the album so its caption is kept.
        Assert.Contains("data-wa-album=\"true\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-wa-album-ids=\"{firstImageId:D},{secondImageId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains("First photo caption", html, StringComparison.Ordinal);
        Assert.Contains("Second photo caption must not drop", html, StringComparison.Ordinal);

        // Part-linked pair must not group into one album.
        Assert.DoesNotContain($"data-wa-album-ids=\"{partLinkedAId:D},{partLinkedBId:D}\"", html, StringComparison.Ordinal);

        // Confirm is omitted for a second suggested Principal while one is already confirmed.
        Assert.DoesNotContain($"data-wa-confirm-contact=\"{competingOrgId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-wa-dismiss-contact=\"{competingOrgId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains("Unlink existing Principal first.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReaderFieldsDrawThumbnailLocationPollEventAndHideWhenRevoked()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:BridgeToken", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        var thumbB64 = Convert.ToBase64String(SampleThumbnailJpeg);
        Guid chatId;
        Guid singleThumbId;
        Guid videoThumbId;
        Guid albumKeptId;
        Guid albumThumbId;
        Guid sharedAlbum1Id;
        Guid sharedAlbum2Id;
        Guid sharedAlbum3Id;
        Guid diffAlbum1Id;
        Guid diffAlbum2Id;
        Guid revokedId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
            var staging = scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>();
            var hashKept = new string('7', 64);
            var hashThumb = new string('8', 64);
            var hashVideo = new string('9', 64);
            var hashRevoked = new string('A', 64);

            await store.ApplyBatchAsync(
                new(
                    Guid.NewGuid(), false, At,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, At, 1),
                    null,
                    [new WhatsAppChatInput(BusinessChatJid, "Field Desk", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                    null,
                    [
                        EmptyMessage("wa-rf-thumb-only", BusinessChatJid, At) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            FileName = "yard-photo.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 1048576,
                            FileHash = hashThumb,
                            IsMediaLocallyCached = false,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-video-thumb", BusinessChatJid, At.AddMinutes(3)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "video",
                            FileName = "walkaround.mp4",
                            MimeType = "video/mp4",
                            FileSize = 4194304,
                            FileHash = hashVideo,
                            IsMediaLocallyCached = false,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-alb-kept", BusinessChatJid, At.AddMinutes(6)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            FileName = "alb-kept.jpg",
                            MimeType = "image/jpeg",
                            FileSize = SampleThumbnailJpeg.Length,
                            FileHash = hashKept,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-rf-alb-thumb", BusinessChatJid, At.AddMinutes(6).AddSeconds(15)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            FileName = "alb-thumb.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 524288,
                            FileHash = hashThumb,
                            IsMediaLocallyCached = false,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-shared-1", BusinessChatJid, At.AddMinutes(8)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            MimeType = "image/jpeg",
                            IsMediaLocallyCached = true,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-shared-2", BusinessChatJid, At.AddMinutes(8).AddSeconds(10)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            MimeType = "image/jpeg",
                            IsMediaLocallyCached = true,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-shared-3", BusinessChatJid, At.AddMinutes(8).AddSeconds(20)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            MimeType = "image/jpeg",
                            IsMediaLocallyCached = true,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-location", BusinessChatJid, At.AddMinutes(10)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "location",
                            LocationText = "Unit 4, Example Road",
                            Latitude = 51.50125,
                            Longitude = -0.12345
                        },
                        EmptyMessage("wa-rf-poll", BusinessChatJid, At.AddMinutes(11)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "poll_creation",
                            PollName = "Which day for inspection?"
                        },
                        EmptyMessage("wa-rf-event", BusinessChatJid, At.AddMinutes(12)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "event_creation",
                            EventName = "Site visit at storage yard"
                        },
                        EmptyMessage("wa-rf-revoked", BusinessChatJid, At.AddMinutes(13)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            FileName = "secret-revoked.jpg",
                            MimeType = "image/jpeg",
                            FileHash = hashRevoked,
                            InlineThumbnailBase64 = thumbB64,
                            LocationText = "Secret revoked address",
                            Latitude = 52.11111,
                            Longitude = -1.22222,
                            PollName = "Secret revoked poll",
                            EventName = "Secret revoked event",
                            RevokedAtUtc = At.AddMinutes(14)
                        },
                        EmptyMessage("wa-rf-diff-1", BusinessChatJid, At.AddMinutes(15)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            MimeType = "image/jpeg",
                            IsMediaLocallyCached = true,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-diff-2", BusinessChatJid, At.AddMinutes(15).AddSeconds(10)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            MimeType = "image/jpeg",
                            IsMediaLocallyCached = false,
                            InlineThumbnailBase64 = thumbB64
                        }
                    ],
                    null, null, null),
                WhatsAppOwnNumbers.None, At, CancellationToken.None);

            var keptKey = await staging.StoreAsync(hashKept, SampleThumbnailJpeg, "image/jpeg", CancellationToken.None);
            await store.RecordStagedMediaAsync("wa-rf-alb-kept", keptKey, hashKept, At, CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            chatId = await context.Set<WhatsAppChatEntity>()
                .Where(c => c.ChatJid == BusinessChatJid)
                .Select(c => c.Id)
                .SingleAsync();
            singleThumbId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-thumb-only")
                .Select(m => m.Id)
                .SingleAsync();
            videoThumbId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-video-thumb")
                .Select(m => m.Id)
                .SingleAsync();
            albumKeptId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-alb-kept")
                .Select(m => m.Id)
                .SingleAsync();
            albumThumbId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-alb-thumb")
                .Select(m => m.Id)
                .SingleAsync();
            sharedAlbum1Id = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-shared-1")
                .Select(m => m.Id)
                .SingleAsync();
            sharedAlbum2Id = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-shared-2")
                .Select(m => m.Id)
                .SingleAsync();
            sharedAlbum3Id = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-shared-3")
                .Select(m => m.Id)
                .SingleAsync();
            diffAlbum1Id = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-diff-1")
                .Select(m => m.Id)
                .SingleAsync();
            diffAlbum2Id = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-diff-2")
                .Select(m => m.Id)
                .SingleAsync();
            revokedId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-revoked")
                .Select(m => m.Id)
                .SingleAsync();
        }

        using var pageRes = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        pageRes.EnsureSuccessStatusCode();
        var html = await pageRes.Content.ReadAsStringAsync();

        // Single image and video with thumbnail and no held file draw non-expanding preview via Media?thumbnail=true (never data:).
        Assert.Contains($"/WhatsApp/Media/{singleThumbId:D}?thumbnail=true", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"/WhatsApp/Media/{videoThumbId:D}?thumbnail=true", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(OperatorLabels.WhatsApp.NotOnOfficePc, html, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WhatsApp.NotCollectedVideo, html, StringComparison.Ordinal);
        Assert.DoesNotContain("data:image/", html, StringComparison.OrdinalIgnoreCase);

        // Mixed album (held + unheld) keeps both in one grid, omits a shared state on the foot line,
        // and places the per-tile state on the unheld tile only.
        var mixedAlbumHtml = Regex.Match(
            html,
            $@"<article id=""wa-msg-{albumKeptId:D}"".*?</article>",
            RegexOptions.Singleline).Value;
        Assert.NotEmpty(mixedAlbumHtml);
        Assert.Contains($"data-wa-album-ids=\"{albumKeptId:D},{albumThumbId:D}\"", mixedAlbumHtml, StringComparison.Ordinal);
        Assert.Contains($"/WhatsApp/Media/{albumThumbId:D}?thumbnail=true", mixedAlbumHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"data-wa-album-meta>{OperatorLabels.WhatsApp.AlbumPhotosCount(2)}</span>", mixedAlbumHtml, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(mixedAlbumHtml, "wa-album-tile-state"));
        Assert.Contains($"<span class=\"wa-album-tile-state\">{OperatorLabels.WhatsApp.NotOnOfficePc}</span>", mixedAlbumHtml, StringComparison.Ordinal);

        // Album whose parts share one not-held state shows that state once on the foot line and puts no state label on tiles.
        var sharedAlbumHtml = Regex.Match(
            html,
            $@"<article id=""wa-msg-{sharedAlbum1Id:D}"".*?</article>",
            RegexOptions.Singleline).Value;
        Assert.NotEmpty(sharedAlbumHtml);
        Assert.Contains($"data-wa-album-ids=\"{sharedAlbum1Id:D},{sharedAlbum2Id:D},{sharedAlbum3Id:D}\"", sharedAlbumHtml, StringComparison.Ordinal);
        Assert.Contains(
            $"data-wa-album-meta>{OperatorLabels.WhatsApp.AlbumPhotosCount(3)} · {OperatorLabels.WhatsApp.NotCollectedNoContact}</span>",
            sharedAlbumHtml,
            StringComparison.Ordinal);
        Assert.DoesNotContain("wa-album-tile-state", sharedAlbumHtml, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(sharedAlbumHtml, Regex.Escape(OperatorLabels.WhatsApp.NotCollectedNoContact)));

        // Album whose unheld parts differ keeps per-tile state labels beneath each preview and omits a shared foot state.
        var diffAlbumHtml = Regex.Match(
            html,
            $@"<article id=""wa-msg-{diffAlbum1Id:D}"".*?</article>",
            RegexOptions.Singleline).Value;
        Assert.NotEmpty(diffAlbumHtml);
        Assert.Contains($"data-wa-album-ids=\"{diffAlbum1Id:D},{diffAlbum2Id:D}\"", diffAlbumHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-album-meta>{OperatorLabels.WhatsApp.AlbumPhotosCount(2)}</span>", diffAlbumHtml, StringComparison.Ordinal);
        Assert.Contains($"<span class=\"wa-album-tile-state\">{OperatorLabels.WhatsApp.NotCollectedNoContact}</span>", diffAlbumHtml, StringComparison.Ordinal);
        Assert.Contains($"<span class=\"wa-album-tile-state\">{OperatorLabels.WhatsApp.NotOnOfficePc}</span>", diffAlbumHtml, StringComparison.Ordinal);

        // Shared location draws text and coordinates with no outbound link.
        Assert.Contains("data-wa-location", html, StringComparison.Ordinal);
        Assert.Contains("Unit 4, Example Road", html, StringComparison.Ordinal);
        Assert.Contains("51.50125, -0.12345", html, StringComparison.Ordinal);

        // Poll and event draw their names.
        Assert.Contains("data-wa-poll", html, StringComparison.Ordinal);
        Assert.Contains("Which day for inspection?", html, StringComparison.Ordinal);
        Assert.Contains("data-wa-event", html, StringComparison.Ordinal);
        Assert.Contains("Site visit at storage yard", html, StringComparison.Ordinal);

        // Revoked message shows none of thumbnail, location, coordinates, poll name or event name.
        Assert.Contains(OperatorLabels.WhatsApp.MessageDeleted, html, StringComparison.Ordinal);
        Assert.DoesNotContain($"/WhatsApp/Media/{revokedId:D}?thumbnail=true", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Secret revoked address", html, StringComparison.Ordinal);
        Assert.DoesNotContain("52.11111", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret revoked poll", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret revoked event", html, StringComparison.Ordinal);

        // Media thumbnail handler serves the JPEG with NoStore and 404s when revoked.
        using var thumbRes = await client.GetAsync($"/WhatsApp/Media/{singleThumbId:D}?thumbnail=true");
        thumbRes.EnsureSuccessStatusCode();
        Assert.Equal("image/jpeg", thumbRes.Content.Headers.ContentType?.MediaType);
        Assert.True(thumbRes.Headers.CacheControl?.NoStore);
        Assert.Equal(SampleThumbnailJpeg, await thumbRes.Content.ReadAsByteArrayAsync());

        using var revokedThumbRes = await client.GetAsync($"/WhatsApp/Media/{revokedId:D}?thumbnail=true");
        Assert.Equal(HttpStatusCode.NotFound, revokedThumbRes.StatusCode);
    }

    private static async Task SetContactLinkStateAsync(IServiceProvider services, Guid chatId, string state)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        await context.Set<WhatsAppChatContactLinkEntity>()
            .Where(link => link.ChatId == chatId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.State, state));
    }

    private static string ExtractAntiforgery(string html)
    {
        var match = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
        Assert.True(match.Success, "Antiforgery token not found.");
        return match.Groups[1].Value;
    }

    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> factory, string userName, string password)
    {
        var client = IntakeWebDriver.CreateClient(factory);
        using var getSignIn = await client.GetAsync("/Account/SignIn");
        getSignIn.EnsureSuccessStatusCode();
        var token = ExtractAntiforgery(await getSignIn.Content.ReadAsStringAsync());
        using var post = await client.PostAsync(
            "/Account/SignIn",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
                new KeyValuePair<string, string>("UserName", userName),
                new KeyValuePair<string, string>("Password", password)
            ]));
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        return client;
    }

    [Theory]
    [InlineData("audit", "audit=contact_details", "Matched in audit by contact details")]
    [InlineData("audit", "audit=mail", "Matched in audit by e-mail history")]
    [InlineData("audit", "audit=messages", "Matched in audit by message history")]
    [InlineData("audit", "audit=name_only", "Matched in audit by chat name")]
    [InlineData(WhatsAppLinkEvidence.Phone, "phone=447700900412", "Matched by phone (447700900412)")]
    [InlineData(WhatsAppLinkEvidence.SharedMembers, "shared_members=2", "Matched by shared group members (2)")]
    [InlineData(WhatsAppLinkEvidence.Name, "name=OAKWOOD", "Matched by chat name")]
    public void SuggestionEvidenceMapsEveryEvidenceKindToOperatorWords(string kind, string summary, string expected)
    {
        Assert.Equal(expected, OperatorLabels.WhatsApp.SuggestionEvidence(kind, summary));
    }

    private static async Task SeedChatsAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
        await store.ApplyBatchAsync(
            new(
                Guid.NewGuid(),
                false,
                At,
                new WhatsAppHealthInput("OFFICE-PC", true, 2, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [
                    new WhatsAppChatInput(BusinessChatJid, "Oakwood Repairs", false, null, null, null, null, null, false, At, 0, 0, null, false, false),
                    new WhatsAppChatInput(PrivateChatJid, "Family Chat", false, null, null, null, null, null, false, At.AddMinutes(1), 0, 0, null, false, false)
                ],
                null,
                null,
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);

        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var privateChat = await context.Set<WhatsAppChatEntity>().SingleAsync(c => c.ChatJid == PrivateChatJid);
        privateChat.AuditSeedCategory = WhatsAppAuditCategories.Private;
        await context.SaveChangesAsync();
    }

    private static async Task<(Guid InspectionId, Guid TriageId, Guid KeptMessageId, Guid RevokedMessageId, byte[] JpegBytes)>
        SeedCaseAndMessagesAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var createCase = scope.ServiceProvider.GetRequiredService<ICreateManualCase>();
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

        var inspection = await createCase.ExecuteAsync(
            new(actor, "wa-web-inspection-1", "QDOS", CaseType.Inspection,
                new(ClaimantName: "Jane Doe", ClaimNumber: "WA-1", VehicleRegistration: "XY12ZZZ")),
            CancellationToken.None);
        var triage = await createCase.ExecuteAsync(
            new(actor, "wa-web-triage-1", "QDOS", CaseType.Triage,
                new(VehicleRegistration: "AB12CDE")),
            CancellationToken.None);

        var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
        var staging = scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>();
        var hashKept = new string('A', 64);
        var hashRevoked = new string('B', 64);
        var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };

        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(1);
        await store.ApplyBatchAsync(
            new(
                Guid.NewGuid(),
                false,
                now,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, now, 1),
                null,
                [
                    new WhatsAppChatInput(BusinessChatJid, "QDOS Desk", false, null, null, null, null, null, false, now, 0, 0, null, false, false)
                ],
                null,
                [
                    EmptyMessage("wa-msg-kept", BusinessChatJid, now) with
                    {
                        MessageType = "image",
                        Caption = "Front bumper damage on XY12 ZZZ",
                        FileName = "bumper.jpg",
                        MimeType = "image/jpeg",
                        FileSize = jpegBytes.Length,
                        FileHash = hashKept,
                        IsMediaLocallyCached = true,
                        InlineThumbnailBase64 = Convert.ToBase64String(jpegBytes),
                        FreshRegistrations = ["XY12 ZZZ"]
                    },
                    EmptyMessage("wa-msg-revoked", BusinessChatJid, now.AddMinutes(1)) with
                    {
                        MessageType = "image",
                        Caption = "Secret revoked caption",
                        FileName = "deleted.jpg",
                        MimeType = "image/jpeg",
                        FileSize = jpegBytes.Length,
                        FileHash = hashRevoked,
                        IsMediaLocallyCached = true,
                        RevokedAtUtc = now.AddMinutes(2)
                    }
                ],
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            now,
            CancellationToken.None);

        var keptKey = await staging.StoreAsync(hashKept, jpegBytes, "image/jpeg", CancellationToken.None);
        var revokedKey = await staging.StoreAsync(hashRevoked, jpegBytes, "image/jpeg", CancellationToken.None);
        await store.RecordStagedMediaAsync("wa-msg-kept", keptKey, hashKept, now, CancellationToken.None);
        await store.RecordStagedMediaAsync("wa-msg-revoked", revokedKey, hashRevoked, now, CancellationToken.None);

        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(c => c.ChatJid == BusinessChatJid);
        context.Add(new WhatsAppChatContactLinkEntity
        {
            Id = Guid.NewGuid(),
            ChatId = chat.Id,
            OrganizationId = principal.OrganizationId,
            State = WhatsAppLinkStates.Confirmed,
            EvidenceKind = WhatsAppLinkEvidence.Staff,
            CreatedAtUtc = now,
            OperationKey = "wa-web-confirm-principal",
            Version = 1
        });
        await context.SaveChangesAsync();

        var keptId = await context.Set<RetainedWhatsAppMessageEntity>()
            .Where(m => m.ProviderMessageId == "wa-msg-kept")
            .Select(m => m.Id)
            .SingleAsync();
        var revokedId = await context.Set<RetainedWhatsAppMessageEntity>()
            .Where(m => m.ProviderMessageId == "wa-msg-revoked")
            .Select(m => m.Id)
            .SingleAsync();

        return (inspection.CaseId, triage.CaseId, keptId, revokedId, jpegBytes);
    }

    private static WhatsAppMessageInput EmptyMessage(string id, string chatJid, DateTimeOffset at) =>
        new(
            id, null, chatJid, false, null, null, null, at, "chat", null, null, false, null, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);
}
