using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The WhatsApp panel of a contact's own page and the Contacts list's WhatsApp
/// column: drawn, and read, only where <c>WhatsApp:BridgeToken</c> is
/// configured, with the same decisions the WhatsApp page makes.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class ContactWhatsAppWebTests
{
    private const string ContactName = "Oakwood Fixture Repairs";
    private const string ListPath = "/Administration/Contacts?search=Oakwood%20Fixture";
    private static readonly DateTimeOffset At = IntakeWebApplicationFactory.FixedUtcNow;

    [Fact]
    public async Task WithNoBridgeTokenNeitherPageShowsNorReadsAnythingOfWhatsApp()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: counter);
        using var client = IntakeWebDriver.CreateClient(factory);
        var contactId = await AddContactAsync(factory.Services, ContactName);
        var chatId = await AddChatAsync(factory.Services, "447700900501@s.whatsapp.net", "Oakwood desk");
        await AddLinkAsync(factory.Services, chatId, contactId, WhatsAppLinkStates.Confirmed);
        var path = Path(contactId);

        counter.Reset();
        var page = await IntakeWebDriver.GetHtmlAsync(client, path);
        var list = await IntakeWebDriver.GetHtmlAsync(client, ListPath);

        Assert.Equal(0, counter.CountMentioning("[WhatsAppChat"));
        Assert.Contains(ContactName, list, StringComparison.Ordinal);
        Assert.DoesNotContain("contact-whatsapp", page, StringComparison.Ordinal);
        Assert.DoesNotContain("case-picker.js", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<th>WhatsApp</th>", list, StringComparison.Ordinal);
        using var options = await client.GetAsync($"{path}?handler=WhatsAppChatOptions&q=Oak");
        Assert.Equal(HttpStatusCode.NotFound, options.StatusCode);
        foreach (var handler in new[] { "ConfirmWhatsAppChat", "DismissWhatsAppChat", "UnlinkWhatsAppChat" })
        {
            using var refused = await PostAsync(client, path, handler, chatId, 1);
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }

        Assert.Equal(WhatsAppLinkStates.Confirmed, await StateAsync(factory.Services, chatId, contactId));
    }

    [Fact]
    public async Task ASuggestedChatIsConfirmedThenUnlinkedFromTheContactsPage()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = Configured(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var contactId = await AddContactAsync(factory.Services, ContactName);
        var chatId = await AddChatAsync(factory.Services, "120363043077428501@g.us", "Oakwood group", isGroup: true);
        await AddLinkAsync(factory.Services, chatId, contactId, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Phone, "phone=447700900501", "Seeded relationship note");
        var path = Path(contactId);

        var suggested = Panel(await IntakeWebDriver.GetHtmlAsync(client, path));
        Assert.Contains("Oakwood group", suggested, StringComparison.Ordinal);
        Assert.Contains($"chatId={chatId:D}", suggested, StringComparison.Ordinal);
        // A group whose roster is not known is sent with no members.
        Assert.Contains("Group chat", suggested, StringComparison.Ordinal);
        Assert.DoesNotContain("0 members", suggested, StringComparison.Ordinal);
        Assert.Contains("Matched by phone (447700900501)", suggested, StringComparison.Ordinal);
        Assert.Contains("handler=ConfirmWhatsAppChat", suggested, StringComparison.Ordinal);
        Assert.Contains("handler=DismissWhatsAppChat", suggested, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=UnlinkWhatsAppChat", suggested, StringComparison.Ordinal);
        Assert.DoesNotContain("Seeded relationship note", suggested, StringComparison.Ordinal);
        await AssertListedChatsAsync(client, "—");

        using var confirmed = await PostAsync(client, path, "ConfirmWhatsAppChat", chatId, 1);
        Assert.Equal(HttpStatusCode.Redirect, confirmed.StatusCode);
        Assert.EndsWith("#contact-whatsapp", confirmed.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal(WhatsAppLinkStates.Confirmed, await StateAsync(factory.Services, chatId, contactId));
        var linked = Panel(await IntakeWebDriver.GetHtmlAsync(client, path));
        Assert.Contains("Contact link saved.", linked, StringComparison.Ordinal);
        Assert.Contains("handler=UnlinkWhatsAppChat", linked, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=DismissWhatsAppChat", linked, StringComparison.Ordinal);
        await AssertListedChatsAsync(client, "1");

        // A decision made from the page as it was before is refused in the panel.
        using var stale = await PostAsync(client, path, "UnlinkWhatsAppChat", chatId, 1);
        Assert.Equal(HttpStatusCode.Redirect, stale.StatusCode);
        Assert.Contains(
            "Another change was saved first. Refresh and try again.",
            Panel(await IntakeWebDriver.GetHtmlAsync(client, path)),
            StringComparison.Ordinal);
        Assert.Equal(WhatsAppLinkStates.Confirmed, await StateAsync(factory.Services, chatId, contactId));

        using var unlinked = await PostAsync(client, path, "UnlinkWhatsAppChat", chatId, 2);
        Assert.Equal(HttpStatusCode.Redirect, unlinked.StatusCode);
        Assert.Equal(WhatsAppLinkStates.Dismissed, await StateAsync(factory.Services, chatId, contactId));
        var ended = Panel(await IntakeWebDriver.GetHtmlAsync(client, path));
        Assert.Contains("Contact link removed.", ended, StringComparison.Ordinal);
        Assert.Contains("No WhatsApp chats linked to this contact.", ended, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASuggestedChatIsDismissedAndAnExpiredFormChangesNothing()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = Configured(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var contactId = await AddContactAsync(factory.Services, ContactName);
        var chatId = await AddChatAsync(factory.Services, "447700900502@s.whatsapp.net", "Oakwood desk");
        await AddLinkAsync(factory.Services, chatId, contactId, WhatsAppLinkStates.Suggested);
        var path = Path(contactId);

        using var expired = await PostAsync(client, path, "DismissWhatsAppChat", chatId, 1, operationKey: "not-a-key");
        Assert.Equal(HttpStatusCode.Redirect, expired.StatusCode);
        Assert.Equal(WhatsAppLinkStates.Suggested, await StateAsync(factory.Services, chatId, contactId));
        Assert.Contains(
            OperatorLabels.Contacts.EditFormExpired,
            Panel(await IntakeWebDriver.GetHtmlAsync(client, path)),
            StringComparison.Ordinal);

        using var dismissed = await PostAsync(client, path, "DismissWhatsAppChat", chatId, 1);
        Assert.Equal(HttpStatusCode.Redirect, dismissed.StatusCode);
        Assert.Equal(WhatsAppLinkStates.Dismissed, await StateAsync(factory.Services, chatId, contactId));
        var panel = Panel(await IntakeWebDriver.GetHtmlAsync(client, path));
        Assert.Contains("Suggested link dismissed.", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("Oakwood desk", panel, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LinkAChatOffersChatsByNameAndASecondContactOfTheTypeIsRefused()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = Configured(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var contactId = await AddContactAsync(factory.Services, ContactName);
        var otherId = await AddContactAsync(factory.Services, "Oakwood Fixture Bodyshop");
        var inactiveId = await AddContactAsync(factory.Services, "Oakwood Fixture Closed", active: false);
        var chatId = await AddChatAsync(factory.Services, "447700900503@s.whatsapp.net", "Oakwood desk");
        var path = Path(contactId);

        Assert.Contains("data-contact-link-chat", Panel(await IntakeWebDriver.GetHtmlAsync(client, path)), StringComparison.Ordinal);
        var offered = await IntakeWebDriver.GetHtmlAsync(client, $"{path}?handler=WhatsAppChatOptions&q=oakw");
        Assert.Contains($"value=\"{chatId:D}\"", offered, StringComparison.Ordinal);
        Assert.Contains("Oakwood desk · Direct chat", offered, StringComparison.Ordinal);
        Assert.DoesNotContain("linkVersion", offered, StringComparison.Ordinal);

        using var linked = await PostAsync(client, path, "ConfirmWhatsAppChat", chatId, null);
        Assert.Equal(HttpStatusCode.Redirect, linked.StatusCode);
        Assert.Equal(WhatsAppLinkStates.Confirmed, await StateAsync(factory.Services, chatId, contactId));
        Assert.DoesNotContain(
            "Oakwood desk",
            await IntakeWebDriver.GetHtmlAsync(client, $"{path}?handler=WhatsAppChatOptions&q=oakw"),
            StringComparison.Ordinal);

        using var second = await PostAsync(client, Path(otherId), "ConfirmWhatsAppChat", chatId, null);
        Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        Assert.Contains(
            "Unlink existing Repairer first.",
            Panel(await IntakeWebDriver.GetHtmlAsync(client, Path(otherId))),
            StringComparison.Ordinal);
        Assert.Null(await StateAsync(factory.Services, chatId, otherId));

        // An unlinked chat is offered again with its link's version.
        using var unlinked = await PostAsync(client, path, "UnlinkWhatsAppChat", chatId, 1);
        Assert.Equal(HttpStatusCode.Redirect, unlinked.StatusCode);
        Assert.Contains(
            "linkVersion=2",
            await IntakeWebDriver.GetHtmlAsync(client, $"{path}?handler=WhatsAppChatOptions&q=oakw"),
            StringComparison.Ordinal);

        Assert.DoesNotContain(
            "data-contact-link-chat",
            Panel(await IntakeWebDriver.GetHtmlAsync(client, Path(inactiveId))),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheContactsPageReadsItsChatsOnceHoweverManyThereAreAndTheListCountsThemOnce()
    {
        var counter = new SqlStatementCounter();
        using var baseFactory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: counter);
        using var factory = Configured(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var contactId = await AddContactAsync(factory.Services, ContactName);
        var path = Path(contactId);
        for (var number = 1; number <= 3; number++)
        {
            var chatId = await AddChatAsync(factory.Services, $"44770090060{number}@s.whatsapp.net", $"Oakwood chat {number}");
            await AddLinkAsync(factory.Services, chatId, contactId, WhatsAppLinkStates.Confirmed);
        }

        _ = await IntakeWebDriver.GetHtmlAsync(client, path);
        counter.Reset();
        var page = await IntakeWebDriver.GetHtmlAsync(client, path);
        Assert.Contains("Oakwood chat 3", page, StringComparison.Ordinal);
        Assert.True(counter.CountMentioning("[WhatsAppChatContactLinks]") == 1, counter.Describe());

        counter.Reset();
        var list = await IntakeWebDriver.GetHtmlAsync(client, ListPath);
        Assert.Contains(ContactName, list, StringComparison.Ordinal);
        Assert.True(counter.CountMentioning("[WhatsAppChatContactLinks]") == 1, counter.Describe());
    }

    private static WebApplicationFactory<Program> Configured(IntakeWebApplicationFactory factory) =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("WhatsApp:BridgeToken", "test-whatsapp-contacts-token"));

    private static string Path(Guid contactId) => $"/Administration/Contacts/Edit/{contactId:D}";

    private static string Panel(string html)
    {
        var start = html.IndexOf("id=\"contact-whatsapp\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The contact's page has no WhatsApp panel.");
        return WebUtility.HtmlDecode(html[start..html.IndexOf("</section>", start, StringComparison.Ordinal)]);
    }

    // The cells of the contact's row from Last case on: none, the WhatsApp count, the status chip.
    private static async Task AssertListedChatsAsync(HttpClient client, string expected)
    {
        var row = await ListRowAsync(client);
        Assert.True(
            Regex.IsMatch(row, $"<td>—</td>\\s*<td>{expected}</td>\\s*<td>\\s*<span class=\"status"),
            row);
    }

    private static async Task<string> ListRowAsync(HttpClient client)
    {
        var html = WebUtility.HtmlDecode(await IntakeWebDriver.GetHtmlAsync(client, ListPath));
        Assert.Contains("<th>WhatsApp</th>", html, StringComparison.Ordinal);
        var start = html.IndexOf($"<td>{ContactName}</td>", StringComparison.Ordinal);
        Assert.True(start >= 0, "The contact is not listed.");
        return html[start..html.IndexOf("</tr>", start, StringComparison.Ordinal)];
    }

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string path, string handler, Guid chatId, long? version, string? operationKey = null)
    {
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        var fields = new List<KeyValuePair<string, string>>
        {
            new("__RequestVerificationToken", token),
            new("chatId", chatId.ToString("D")),
            new("whatsAppOperationKey", operationKey ?? Guid.NewGuid().ToString("N"))
        };
        if (version is { } number)
        {
            fields.Add(new("linkVersion", number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        return await client.PostAsync($"{path}?handler={handler}", new FormUrlEncodedContent(fields));
    }

    private static async Task<Guid> AddContactAsync(IServiceProvider services, string name, bool active = true)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await Factory(scope).CreateDbContextAsync();
        var id = Guid.NewGuid();
        context.Organizations.Add(new OrganizationEntity { Id = id, Name = name, Role = "repairer", Active = active, Version = 0 });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> AddChatAsync(IServiceProvider services, string jid, string name, bool isGroup = false)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync(
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [new WhatsAppChatInput(jid, name, isGroup, null, null, null, null, isGroup ? 0 : null, false, At, 0, 0, null, false, false)],
                null, null, null, null, null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);
        await using var context = await Factory(scope).CreateDbContextAsync();
        return await context.Set<WhatsAppChatEntity>().Where(chat => chat.ChatJid == jid).Select(chat => chat.Id).SingleAsync();
    }

    private static async Task AddLinkAsync(
        IServiceProvider services,
        Guid chatId,
        Guid contactId,
        string state,
        string evidenceKind = WhatsAppLinkEvidence.Name,
        string? evidenceSummary = null,
        string? note = null)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await Factory(scope).CreateDbContextAsync();
        context.Add(new WhatsAppChatContactLinkEntity
        {
            Id = Guid.NewGuid(),
            ChatId = chatId,
            OrganizationId = contactId,
            State = state,
            EvidenceKind = evidenceKind,
            EvidenceSummary = evidenceSummary,
            RelationshipNote = note,
            CreatedAtUtc = At,
            OperationKey = $"contact-page-{chatId:N}",
            Version = 1
        });
        await context.SaveChangesAsync();
    }

    private static async Task<string?> StateAsync(IServiceProvider services, Guid chatId, Guid contactId)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await Factory(scope).CreateDbContextAsync();
        return await context.Set<WhatsAppChatContactLinkEntity>()
            .Where(link => link.ChatId == chatId && link.OrganizationId == contactId)
            .Select(link => link.State)
            .SingleOrDefaultAsync();
    }

    private static IDbContextFactory<PegasusDbContext> Factory(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
}
