using System.Net;

namespace Pegasus.IntegrationTests;

public sealed partial class WorkflowConfigurationWebTests
{
    /// <summary>
    /// A deployment with no WhatsApp bearer token shows no WhatsApp panel and
    /// its handler answers 404; one with the token shows how many days
    /// messages not linked to a Case are kept, refuses a value outside 1 to 14, saves a valid
    /// one, and keeps it when another panel is saved.
    /// </summary>
    [Fact]
    public async Task TheWhatsAppRetentionPanelIsShownOnlyWhereTheReaderIsConfiguredAndKeepsItsDays()
    {
        using var plain = new IntakeWebApplicationFactory();
        using var plainClient = IntakeWebDriver.CreateClient(plain);
        var plainHtml = await GetPageAsync(plainClient);
        Assert.DoesNotContain("name=\"WhatsAppRetentionDays\"", plainHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=SaveWhatsApp", plainHtml, StringComparison.Ordinal);
        using var notFound = await plainClient.PostAsync(
            Route + "?handler=SaveWhatsApp",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = Field(plainHtml, "__RequestVerificationToken"),
                ["WorkflowExpectedVersion"] = Field(plainHtml, "WorkflowExpectedVersion"),
                ["WorkflowOperationKey"] = Field(plainHtml, "WorkflowOperationKey"),
                ["WhatsAppRetentionDays"] = "3"
            }));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(
            builder => builder.UseSetting("WhatsApp:BridgeToken", "retention-test-token"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var html = await GetPageAsync(client);
        Assert.Matches("name=\"WhatsAppRetentionDays\"[^>]*min=\"1\"[^>]*max=\"14\"[^>]*value=\"14\"", html);

        var form = WhatsAppForm(html, "20");
        using var refused = await client.PostAsync(Route + "?handler=SaveWhatsApp", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains(
            "WhatsApp retention must be between 1 and 14 days.",
            await refused.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);

        using var saved = await client.PostAsync(
            Route + "?handler=SaveWhatsApp", new FormUrlEncodedContent(WhatsAppForm(html, "3")));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var after = await GetPageAsync(client);
        Assert.Matches("name=\"WhatsAppRetentionDays\"[^>]*value=\"3\"", after);

        // Saving the targets panel carries the stored retention, not the default.
        using var targets = await client.PostAsync(
            Route + "?handler=SaveTargets", new FormUrlEncodedContent(TargetsForm(after, "9")));
        Assert.Equal(HttpStatusCode.Redirect, targets.StatusCode);
        var final = await GetPageAsync(client);
        Assert.Matches("name=\"WhatsAppRetentionDays\"[^>]*value=\"3\"", final);
        Assert.Matches("name=\"ChaseIntervalDays\"[^>]*value=\"9\"", final);
    }

    private static List<KeyValuePair<string, string>> WhatsAppForm(string html, string days) =>
    [
        new("WorkflowExpectedVersion", Field(html, "WorkflowExpectedVersion")),
        new("WorkflowOperationKey", Field(html, "WorkflowOperationKey")),
        new("__RequestVerificationToken", Field(html, "__RequestVerificationToken")),
        new("WhatsAppRetentionDays", days)
    ];
}
