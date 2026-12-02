using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Estimate header offers Send to AI only once the Engineer's Value is
/// confirmed; before that the control is absent, not drawn locked with an
/// explanation (design authority, no explanatory copy; 15 September walk).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseEstimateHeaderWebTests
{
    /// <summary>
    /// One Production host for both preview routes: a host costs ~95 s to
    /// build, and a theory row per path also listed identically once the
    /// shard partition truncated the long path argument.
    /// </summary>
    [Fact]
    public async Task CaseEstimateHeaderDocumentPreviewsUseTheDeployedBlobFramePolicy()
    {
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>());
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
        });

        foreach (var previewPath in new[]
                 {
                     "/Cases/00000000-0000-0000-0000-000000000001?handler=PreviewReportDraft&section=report",
                     "/Cases/00000000-0000-0000-0000-000000000001?handler=EstimateDocument&estimateId=00000000-0000-0000-0000-000000000002"
                 })
        {
            using var response = await client.GetAsync(previewPath);

            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal(
                "default-src 'self'; object-src 'none'; base-uri 'self'; " +
                "img-src 'self' blob:; frame-src 'self' blob:; frame-ancestors 'self'",
                Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaseEstimateHeaderOffersPrintRepairSpecUnderMoreInReadAndEditMode(bool editing)
    {
        var store = new RecordingCaseDetailsStore();
        var estimates = new SingleEstimateList(store.CaseId);
        if (editing)
        {
            using var workspace = await EnterEngineerEditModeAsync(store, services =>
                Substitute<IListCaseEstimates>(services, estimates), StaffRole.User, keepDatabase: true);
            var html = await GetHtmlAsync(
                workspace.Client,
                $"/Cases/{store.CaseId:D}?section=estimate&estimate={estimates.Estimate.SpecificationId:D}");
            Assert.Contains("data-document-preview", html, StringComparison.Ordinal);
            Assert.Contains(">Print Repair Spec<", html, StringComparison.Ordinal);
            return;
        }

        // A lifecycle state outside the former Assessment CanOpen gate
        // remains a readable Case and still offers this read action.
        store.State = CaseLifecycleState.Held;
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            Substitute<IGetCaseEditBasis>(services, store);
            SubstituteDetailsPageReaders(services, store);
            Substitute<IListCaseEstimates>(services, estimates);
        }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
        });
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");

        var readHtml = await GetHtmlAsync(
            client,
            $"/Cases/{store.CaseId:D}?section=estimate&estimate={estimates.Estimate.SpecificationId:D}");

        Assert.Contains("data-document-preview", readHtml, StringComparison.Ordinal);
        Assert.Contains(">Print Repair Spec<", readHtml, StringComparison.Ordinal);
    }

    /// <summary>
    /// Reading and editing are one layout (operator, 23 September 2026): the
    /// read view draws the editor's header cells, its ten grid columns and its
    /// contract, discount and VAT bars, each value greyed in its control's
    /// place and no control among them.
    /// </summary>
    [Fact]
    public async Task ReadModeDrawsTheEditorsHeaderCellsGridColumnsAndBarsWithoutControls()
    {
        var store = new RecordingCaseDetailsStore();
        var estimates = new SingleEstimateList(store.CaseId);
        var path = $"/Cases/{store.CaseId:D}?section=estimate&estimate={estimates.Estimate.SpecificationId:D}";

        string editing;
        using (var workspace = await EnterEngineerEditModeAsync(store, services =>
            Substitute<IListCaseEstimates>(services, estimates), StaffRole.User, keepDatabase: true))
        {
            editing = WebUtility.HtmlDecode(EstimateSection(await GetHtmlAsync(workspace.Client, path)));
        }
        // The editor has no form of its own: its controls belong to the Case form (one Save).
        Assert.Contains("name=\"estimateName\" form=\"case-edit-form\"", editing, StringComparison.Ordinal);
        // That edit session has ended; the same staff member now reads the Case.
        store.LeaseHolder = null;

        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            Substitute<IGetCaseEditBasis>(services, store);
            SubstituteDetailsPageReaders(services, store);
            Substitute<IListCaseEstimates>(services, estimates);
        }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
        });
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");
        var reading = WebUtility.HtmlDecode(EstimateSection(await GetHtmlAsync(client, path)));
        var readStart = reading.IndexOf("data-estimate-read", StringComparison.Ordinal);
        Assert.True(readStart >= 0, "Read mode must draw the Repair Spec body.");
        var body = reading[readStart..];

        // The rate and the uplift stand in the rate bar under the grid (v38 P5).
        foreach (var label in new[]
        {
            OperatorLabels.CaseWorkspace.EngineerSections.EstimateName,
            OperatorLabels.CaseWorkspace.EngineerSections.LabourRate,
            CaseWorkspaceLabels.Estimate.RegionalUpliftTick,
            CaseWorkspaceLabels.Estimate.Custom,
            OperatorLabels.CaseWorkspace.EngineerSections.OtherCostsPounds,
            OperatorLabels.CaseWorkspace.EngineerSections.VatPercent,
            CaseWorkspaceLabels.EstimateVat.RepairerStatus
        })
        {
            Assert.Contains(label, editing, StringComparison.Ordinal);
            Assert.Contains(label, body, StringComparison.Ordinal);
        }
        Assert.Equal(10, Occurrences(editing, "<th scope=\"col\""));
        Assert.Equal(10, Occurrences(body, "<th scope=\"col\""));
        foreach (var bar in new[] { "data-estimate-contract", "data-estimate-discounts", "data-estimate-vat" })
        {
            Assert.Contains(bar, editing, StringComparison.Ordinal);
            Assert.Contains(bar, body, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("<input", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<select", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<textarea", body, StringComparison.Ordinal);
        Assert.Contains("<div class=\"fc ro\" data-estimate-name-cell>", body, StringComparison.Ordinal);
        // The line's Type reads in the words the editor's control offers.
        Assert.Contains(
            $"<span class=\"gv\">{OperatorLabels.CaseWorkspace.EngineerSections.Repair}</span>",
            body,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A spec tab and New repair spec fetch the Repair Spec part from the
    /// fragment route with the lease header. It draws the very markup
    /// the full page draws for the same choice, its forms carrying the lease
    /// and nothing written to a cookie; only the per-render operation keys and
    /// antiforgery tokens differ.
    /// </summary>
    [Fact]
    public async Task TheEstimateFragmentDrawsTheMarkupTheFullPageDrawsForTheSameChoice()
    {
        var store = new RecordingCaseDetailsStore();
        var estimates = new SingleEstimateList(store.CaseId);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
            Substitute<IListCaseEstimates>(services, estimates), StaffRole.User, keepDatabase: true);

        foreach (var choice in new[] { estimates.Estimate.SpecificationId.ToString("D"), "new" })
        {
            var query = $"section=estimate&estimate={choice}";
            var page = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?{query}");
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"/Cases/{store.CaseId:D}/Section?{query}");
            request.Headers.Add("X-Pegasus-Edit-Lease", store.LeaseToken);

            using var response = await workspace.Client.SendAsync(request);
            var fragment = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, fragment);

            Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
            Assert.Equal(store.LeaseToken, InputValue(fragment, "editLeaseToken"));
            Assert.StartsWith("<section", fragment.TrimStart(), StringComparison.Ordinal);
            Assert.Contains(PerRender(fragment).Trim(), PerRender(page), StringComparison.Ordinal);
        }
    }

    /// <summary>The markup with what every render draws afresh (operation keys, antiforgery tokens) removed.</summary>
    private static string PerRender(string html) => Regex.Replace(
        Regex.Replace(html, "[0-9a-f]{32}", "KEY"),
        "(name=\"__RequestVerificationToken\"[^>]*value=\")[^\"]*",
        "$1TOKEN");

    /// <summary>The Repair Spec section, up to its import drop overlay.</summary>
    private static string EstimateSection(string html)
    {
        var start = html.IndexOf("id=\"section-estimate\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Repair Spec section must render.");
        var end = html.IndexOf("data-estimate-import-overlay", start, StringComparison.Ordinal);
        return end < 0 ? html[start..] : html[start..end];
    }

    [Fact]
    public async Task CaseEstimateHeaderOmitsPrintRepairSpecForAnEmptyDraft()
    {
        var store = new RecordingCaseDetailsStore();
        var estimates = new SingleEstimateList(store.CaseId, includeLine: false);
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            Substitute<IGetCaseEditBasis>(services, store);
            SubstituteDetailsPageReaders(services, store);
            Substitute<IListCaseEstimates>(services, estimates);
        }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
        });
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");

        var html = await GetHtmlAsync(
            client,
            $"/Cases/{store.CaseId:D}?section=estimate&estimate={estimates.Estimate.SpecificationId:D}");

        Assert.DoesNotContain(">Print Repair Spec<", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAConfirmedEngineersValueTheEstimateHeaderShowsNeitherSendToAiNorALockedPill()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEngineerEditModeAsync(store, _ => { }, StaffRole.User);

        var html = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=estimate");

        Assert.Contains("data-case-editing=\"true\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-estimate-send-to-ai", html, StringComparison.Ordinal);
        Assert.DoesNotContain(
            OperatorLabels.CaseWorkspace.EngineerSections.EngineerValueRequired,
            html,
            StringComparison.Ordinal);
    }

    private sealed class SingleEstimateList : IListCaseEstimates
    {
        public SingleEstimateList(Guid caseId, bool includeLine = true)
        {
            var now = new DateTimeOffset(2026, 9, 16, 12, 0, 0, TimeSpan.Zero);
            var details = new EstimateDetails(
                "Estimate 1", 50m, null, 20m,
                EstimateDiscounts.None, EstimateVatPolicy.For(RepairerVatStatus.Registered));
            Estimate = new(
                Guid.NewGuid(), caseId, 1, RepairSpecificationState.Draft,
                new(RepairSpecificationSourceRoute.Manual, null, null, null),
                includeLine
                    ? [new(Guid.NewGuid(), 1, "repair", null, "Repair door", 1m, null, false,
                        null, null, null, null, ActorKind.Staff, "engineer", now)]
                    : [],
                "engineer", now, details);
        }

        public RepairSpecificationVersion Estimate { get; }

        public Task<IReadOnlyList<RepairSpecificationVersion>> ExecuteAsync(
            Guid caseId,
            CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RepairSpecificationVersion>>(
                caseId == Estimate.CaseId ? [Estimate] : []);
    }
}
