using System.Net;
using Microsoft.AspNetCore.Hosting;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Stage 2 P6a contract for <c>/WhatsApp</c>, <c>/WhatsApp/Media/{id}</c>,
/// the shell rail link, and the Case <c>Files → WhatsApp · N</c> tab.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppPagesWebTests
{
    [Fact]
    public async Task WhenUnconfiguredWhatsAppRoutesReturn404AndRailItemIsAbsent()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        using var home = await client.GetAsync("/");
        home.EnsureSuccessStatusCode();
        var homeHtml = await home.Content.ReadAsStringAsync();
        Assert.DoesNotContain("data-nav-whatsapp", homeHtml, StringComparison.Ordinal);

        using var waPage = await client.GetAsync("/WhatsApp");
        Assert.Equal(HttpStatusCode.NotFound, waPage.StatusCode);

        using var media = await client.GetAsync($"/WhatsApp/Media/{Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.NotFound, media.StatusCode);
    }

    [Fact]
    public async Task WhenConfiguredWhatsAppPageRendersRailAndWorkbench()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:BridgeToken", "test-whatsapp-pages-token"));
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        using var waPage = await client.GetAsync("/WhatsApp");
        waPage.EnsureSuccessStatusCode();
        var html = await waPage.Content.ReadAsStringAsync();

        Assert.Contains("data-nav-whatsapp", html, StringComparison.Ordinal);
        Assert.Contains("data-whatsapp-workbench", html, StringComparison.Ordinal);
        Assert.Contains("Messages with no Case link kept", html, StringComparison.Ordinal);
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
}
