using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.IntegrationTests.Reports;
using Pegasus.Web.Presentation;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// v28 P30: the report's narrative is the Engineer's wording blocks in their
/// order. The Report section offers every block the report would print, each
/// control joining the record's one Save form, and states them as derived
/// cells without the lease. A Case whose report cannot yet be projected has
/// no panel at all.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseReportWordingWebTests
{
    private const string NatureSentence =
        "The vehicle has suffered moderate collision/impact damage to the right rear.";

    [Fact]
    public async Task TheReportSectionOffersEveryWordingBlockThroughTheOneSaveForm()
    {
        var store = ReadyStore();
        using var workspace = await EnterEditModeAsync(store, services => Register(services, store));

        var report = SectionHtml(await workspace.GetWorkspaceAsync(), "report");

        Assert.Contains("data-report-wording", report, StringComparison.Ordinal);
        foreach (var key in new[] { "nature", "comments", "history", "condition", "settlement" })
        {
            Assert.Contains($"data-wording-block=\"{key}\"", report, StringComparison.Ordinal);
        }
        // A repairable Case has no salvage paragraph to print.
        Assert.DoesNotContain("data-wording-block=\"salvage\"", report, StringComparison.Ordinal);
        Assert.Contains(NatureSentence, report, StringComparison.Ordinal);
        Assert.Contains("wordingEdits[0].Key", report, StringComparison.Ordinal);
        // Each row carries the sentence and the heading it was composed with, so the page
        // can send a block it still shows as drawn as no change (#2042).
        Assert.Matches(
            "data-wording-block=\"nature\"\\s+data-wording-composed=\"" + Regex.Escape(NatureSentence)
                + "\"\\s+data-wording-heading=\"Nature of Incident\"",
            report);

        // Every control the panel posts belongs to the Case's one Save form.
        var controls = Regex.Matches(report, "<(?:input|textarea)[^>]*name=\"wordingEdits\\[[^\"]*\"[^>]*>");
        Assert.NotEmpty(controls);
        Assert.All(controls, control =>
            Assert.Contains("form=\"case-edit-form\"", control.Value, StringComparison.Ordinal));
    }

    /// <summary>
    /// Valuation commentary and Unrelated damage are offered whatever their
    /// switch says, drawn hidden while it is off, their switch their only
    /// on/off: their rows post no on/off of their own (v45 A).
    /// </summary>
    [Fact]
    public async Task TheSwitchOwnedBlocksAreOfferedHiddenWhileTheirSwitchIsOff()
    {
        var store = ReadyStore();
        using var workspace = await EnterEditModeAsync(store, services => Register(services, store));

        var report = SectionHtml(await workspace.GetWorkspaceAsync(), "report");

        foreach (var key in new[] { ReportWordingComposition.ValuationCommentary, ReportWordingComposition.UnrelatedDamage })
        {
            Assert.Matches($"<div class=\"wb\" hidden=\"hidden\" data-wording-row data-wording-block=\"{key}\"", report);
            Assert.Matches(
                $"name=\"wordingEdits\\[[0-9]+\\]\\.Key\" value=\"{key}\"[^>]*form=\"case-edit-form\"",
                report);
        }
        Assert.DoesNotMatch(
            "data-wording-included[^>]*data-wording-toggle=\"(?:commentary|unrelated)\"",
            report);
        // The commentary's text box is the PAV commentary field (v45 E),
        // joining the Case's one Save form, and its tick box reads "PAV commentary".
        Assert.Contains("<span>PAV commentary</span>", report, StringComparison.Ordinal);
        Assert.DoesNotContain("Valuation commentary", report, StringComparison.Ordinal);
        Assert.Equal(
            "PAV commentary",
            CaseWorkspaceLabels.Editors.Label(CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.ReportValuationCommentary)));
        Assert.Equal(
            "PAV commentary text",
            CaseWorkspaceLabels.Editors.Label(CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.ReportValuationCommentaryText)));
        Assert.Matches(
            $"<textarea[^>]*name=\"{Regex.Escape(CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.ReportValuationCommentaryText))}\" form=\"case-edit-form\"",
            report);
    }

    /// <summary>
    /// Wording the Engineer writes travels with the Case save; wording that
    /// reads the same as the composed sentence is no change, so the block
    /// keeps tracking its fields.
    /// </summary>
    [Fact]
    public async Task TheWordingTheEngineerWroteTravelsWithTheCaseSave()
    {
        var store = ReadyStore();
        using var workspace = await EnterEditModeAsync(store, services => Register(services, store));
        await workspace.GetWorkspaceAsync();

        using var response = await SaveAsync(
            workspace,
            ("wordingEdits[0].Key", "nature"),
            ("wordingEdits[0].Title", "Nature of Incident"),
            ("wordingEdits[0].Text", "The vehicle was struck from behind while stationary."),
            ("wordingEdits[0].Order", "0"),
            ("wordingEdits[0].Included", "true"),
            ("wordingEdits[0].Manual", "false"),
            ("wordingEdits[1].Key", "condition"),
            ("wordingEdits[1].Title", "Pre-Incident Condition"),
            ("wordingEdits[1].Text", "The vehicle is considered to be in good condition for its age and type."),
            ("wordingEdits[1].Order", "6"),
            ("wordingEdits[1].Included", "false"),
            ("wordingEdits[1].Manual", "false"));

        AssertPrg(response, store.CaseId);
        var blocks = Assert.Single(store.Saves).ReportWording!.Blocks!;
        var nature = blocks.Single(block => block.Key == "nature");
        Assert.Equal("The vehicle was struck from behind while stationary.", nature.Text);
        Assert.Null(nature.Title);
        Assert.Null(nature.Order);
        Assert.True(nature.Included);
        var condition = blocks.Single(block => block.Key == "condition");
        Assert.Null(condition.Text);
        Assert.Null(condition.Title);
        Assert.False(condition.Included);
    }

    [Fact]
    public async Task TheWordingReadsAsDerivedCellsWithoutTheLease()
    {
        var store = ReadyStore();
        var html = await ReadCaseAsync(store, services => Register(services, store));

        var report = SectionHtml(html, "report");
        Assert.Contains("data-report-wording", report, StringComparison.Ordinal);
        Assert.Contains(NatureSentence, report, StringComparison.Ordinal);
        Assert.DoesNotContain("wordingEdits[", report, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wording-new", report, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Case whose report cannot yet be projected has no wording blocks to
    /// offer, so Report wording holds its settings' five report switches alone
    /// (v45 B), and the statement of truth it prints in every state.
    /// </summary>
    [Fact]
    public async Task ACaseWhoseReportCannotBeProjectedHasTheFiveSwitchesAndNoBlocks()
    {
        var store = ReadyStore();
        var html = await ReadCaseAsync(
            store,
            services => Substitute<ICaseReportSnapshotSource>(
                services, new ReadyReportSnapshots(store, currentEstimate: false)));

        var report = SectionHtml(html, "report");
        Assert.Contains("data-wording-settings", report, StringComparison.Ordinal);
        Assert.Equal(5, Regex.Count(report, "class=\"choice is-static\"[^>]*data-wording-toggle="));
        Assert.DoesNotContain("data-wording-block=\"nature\"", report, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wording-block=\"commentary\"", report, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1800: a save the wording rows do not travel with never reads the
    /// report, so a Total loss's salvage category lands while the report cannot
    /// yet be projected. Wording the Engineer changed meanwhile is refused, with
    /// no composed sentence to compare it with, and nothing else in that save lands.
    /// #1814: the page says so in the operator's sentence, the wording
    /// panel carries that sentence so the page's script knows the refusal and leaves
    /// the refused wording out of the saves that follow, and such a save lands.
    /// </summary>
    [Fact]
    public async Task OnlyChangedWordingIsRefusedWhileTheReportCannotBeProjected()
    {
        var store = ReadyStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<IGetAssessmentAccess>(services, new FakeGetAssessmentAccess(canOpen: true));
            Substitute<ICaseReportSnapshotSource>(services, new ReadyReportSnapshots(store, currentEstimate: false));
        });
        await workspace.GetWorkspaceAsync();
        var category = Pegasus.Web.Presentation.CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.SalvageCategory);

        using var landed = await SaveAsync(workspace, (category, "S"));

        AssertPrg(landed, store.CaseId);
        Assert.Equal(
            "S",
            Assert.Single(store.Saves).Settlement!.AssessmentFields![AssessmentVocabulary.SalvageCategory]);

        using var refused = await SaveAsync(
            workspace,
            (category, "N"),
            ("wordingEdits[0].Key", "nature"),
            ("wordingEdits[0].Title", "Nature of Incident"),
            ("wordingEdits[0].Text", "The vehicle was struck from behind while stationary."),
            ("wordingEdits[0].Order", "0"),
            ("wordingEdits[0].Included", "true"),
            ("wordingEdits[0].Manual", "false"));

        AssertPrg(refused, store.CaseId);
        Assert.Single(store.Saves);
        // The operator's sentence, in the refusal and on the wording panel.
        const string sentence =
            "The report is not ready, so its wording cannot be saved yet. Nothing in this save was stored. Your wording is still on the page.";
        var page = await workspace.GetWorkspaceAsync();
        var marker = $"data-wording-refusal=\"{sentence}\"";
        Assert.Contains("data-report-wording " + marker, SectionHtml(page, "report"), StringComparison.Ordinal);
        Assert.Contains(sentence, page.Replace(marker, string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);

        using var after = await SaveAsync(workspace, (category, "N"));

        AssertPrg(after, store.CaseId);
        Assert.Equal(2, store.Saves.Count);
        Assert.Null(store.Saves[1].ReportWording);
    }

    private static RecordingCaseDetailsStore ReadyStore() => new()
    {
        State = CaseLifecycleState.ReportPreparation,
        CaseState = CaseLifecycleState.ReportPreparation
    };

    private static void Register(
        IServiceCollection services,
        RecordingCaseDetailsStore store,
        IReadOnlyList<CaseReportWording>? wording = null)
    {
        Substitute<ISaveCaseWorkspace>(services, store);
        Substitute<IGetAssessmentAccess>(services, new FakeGetAssessmentAccess(canOpen: true));
        Substitute<ICaseReportSnapshotSource>(
            services,
            new ReadyReportSnapshots(store, currentEstimate: true, wording));
    }

    private static async Task<string> ReadCaseAsync(
        RecordingCaseDetailsStore store, Action<IServiceCollection> substitutePorts)
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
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
                substitutePorts(services);
            }));
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        return await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=report");
    }

    private static Task<HttpResponseMessage> SaveAsync(
        LeasedWorkspace workspace, params (string Name, string Value)[] fields) =>
        workspace.Client.PostAsync(
            $"/Cases/{workspace.Store.CaseId:D}?handler=Save",
            Form(
                workspace.AntiforgeryToken,
                [
                    ("id", workspace.Store.CaseId.ToString("D")),
                    ("expectedVersion", workspace.Store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                    ("operationKey", Guid.NewGuid().ToString("N")),
                    ("editLeaseToken", workspace.Store.LeaseToken),
                    .. fields
                ]));

    /// <summary>One section element's markup, from its opening tag to the next section's.</summary>
    private static string SectionHtml(string html, string key)
    {
        var start = html.IndexOf($"id=\"section-{key}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The {key} section must render.");
        var next = html.IndexOf("<section class=\"record-section", start, StringComparison.Ordinal);
        return next < 0 ? html[start..] : html[start..next];
    }

    /// <summary>
    /// A Case whose report projects: the ready report fixture's own facts,
    /// with the Current estimate withheld when the report is not to project.
    /// </summary>
    internal sealed class ReadyReportSnapshots(
        RecordingCaseDetailsStore store,
        bool currentEstimate,
        IReadOnlyList<CaseReportWording>? wording = null)
        : ICaseReportSnapshotSource
    {
        public Task<CaseReportFreezeInputs?> GetAsync(
            Guid caseId, ActionActor actor, CaseWorkSelector work, ReportProjectionReuse? reuse, CancellationToken cancellationToken)
        {
            var projection = AssessmentReportDraftWebTests.ReadyInput(caseId);
            if (!currentEstimate)
            {
                projection = projection with { CurrentEstimate = null };
            }
            projection = projection with { Wording = wording };
            return Task.FromResult<CaseReportFreezeInputs?>(new(
                projection,
                new(
                    projection.Assessment,
                    null,
                    null,
                    [],
                    projection.CurrentEstimate,
                    null,
                    [],
                    new Dictionary<Guid, DocumentVersion>()),
                projection.OurReference,
                store.CaseVersion));
        }
    }
}
