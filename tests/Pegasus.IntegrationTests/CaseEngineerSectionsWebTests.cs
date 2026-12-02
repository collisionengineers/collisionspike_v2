using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Actors;
using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Documents;
using Pegasus.Core.Workflow;

namespace Pegasus.IntegrationTests;

/// <summary>The Engineer workbench is part of every Case render.</summary>
[Trait("Category", "SqlServer")]
public sealed class CaseEngineerSectionsWebTests
{
    public static TheoryData<CaseLifecycleState> LifecycleStates =>
        new(Enum.GetValues<CaseLifecycleState>());

    [Theory]
    [MemberData(nameof(LifecycleStates))]
    public async Task EveryLifecycleStateRendersAllEngineerSectionsAndRecordedValues(
        CaseLifecycleState state)
    {
        var source = new EngineerSectionSource(state);
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGetCasePageFrame>();
                services.RemoveAll<IGetAssessmentWorkspace>();
                services.RemoveAll<ICaseReportSnapshotSource>();
                services.RemoveAll<IListCaseEstimates>();
                services.RemoveAll<ISendToAiControl>();
                services.AddSingleton<IGetCaseEditBasis>(source);
                services.AddSingleton<IGetCasePageFrame>(source);
                services.AddSingleton<IGetAssessmentWorkspace>(source);
                services.AddSingleton<ICaseReportSnapshotSource>(source);
                services.AddSingleton<IListCaseEstimates>(source);
                services.AddSingleton<ISendToAiControl>(new EnabledSendToAiControl());
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");

        using var response = await client.GetAsync($"/Cases/{source.CaseId:D}?section=estimate");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        foreach (var section in new[] { "damage", "valuation", "estimate", "settlement", "report" })
        {
            Assert.Contains($"id=\"section-{section}\"", html, StringComparison.Ordinal);
        }
        Assert.Contains("right_rear", html, StringComparison.Ordinal);
        Assert.Contains("repairable", html, StringComparison.Ordinal);
        // The Engineer's comments are the Engineer's Comments wording block's
        // alone, with no field of their own.
        Assert.DoesNotContain("data-field=\"narrative.engineers_comments\"", html, StringComparison.Ordinal);
        Assert.Contains("Estimate 1", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-salvage-range", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-salvage-snap", html, StringComparison.Ordinal);
        Assert.DoesNotContain("staff-reviewed", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reviewed by staff", html, StringComparison.OrdinalIgnoreCase);
        // The Incident narrative and the statement of truth are Core's, composed
        // in every state, as the issued report printed them; neither is a
        // recorded field.
        // Each sentence is its own line block (v47).
        Assert.Matches(
            "data-damage-narrative>\\s*<span class=\"fv-line\">"
            + Regex.Escape(ReportWordingComposition.NatureOfIncidentSentence("moderate", "right_rear"))
            + "</span>\\s*</div>",
            html);
        Assert.Contains(AssessmentReportContract.StatementOfTruth1, html, StringComparison.Ordinal);

        if (!AssessmentPolicy.IsWritableState(state))
        {
            Assert.DoesNotContain("New repair spec", html, StringComparison.Ordinal);
            Assert.DoesNotContain("Import estimate", html, StringComparison.Ordinal);
            Assert.DoesNotContain("Save repair spec", html, StringComparison.Ordinal);
            Assert.DoesNotContain("Generate report draft", html, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("id=\"case-estimate-import-form\"", html, StringComparison.Ordinal);
            Assert.Contains("Import estimate", html, StringComparison.Ordinal);
            Assert.Contains("handler=ImportEstimate", html, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// GET ?estimate=new must not depend on the actor's role or the assessment
    /// being open to render the (read-only) editor panel; a Held Case offers
    /// no import to anyone.
    /// </summary>
    [Theory]
    [InlineData("User", CaseLifecycleState.Held)]
    [InlineData("Engineer", CaseLifecycleState.Held)]
    public async Task NewEstimateGetRendersReadOnlyEditorWhenNotEditable(string role, CaseLifecycleState state)
    {
        var source = new EngineerSectionSource(state);
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGetCasePageFrame>();
                services.RemoveAll<IGetAssessmentWorkspace>();
                services.RemoveAll<ICaseReportSnapshotSource>();
                services.RemoveAll<IListCaseEstimates>();
                services.RemoveAll<ISendToAiControl>();
                services.AddSingleton<IGetCaseEditBasis>(source);
                services.AddSingleton<IGetCasePageFrame>(source);
                services.AddSingleton<IGetAssessmentWorkspace>(source);
                services.AddSingleton<ICaseReportSnapshotSource>(source);
                services.AddSingleton<IListCaseEstimates>(source);
                services.AddSingleton<ISendToAiControl>(new EnabledSendToAiControl());
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("X-Test-Roles", role);

        using var response = await client.GetAsync($"/Cases/{source.CaseId:D}?section=estimate&estimate=new");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("id=\"section-estimate\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"case-estimate-import-form\"", html, StringComparison.Ordinal);
    }

    private sealed class EngineerSectionSource :
        IGetCaseEditBasis,
        IGetCasePageFrame,
        IGetAssessmentWorkspace,
        ICaseReportSnapshotSource,
        IListCaseEstimates
    {
        private readonly CaseSectionFrame frame;
        private readonly AssessmentWorkspace workspace;
        private readonly RepairSpecificationVersion estimate;
        public EngineerSectionSource(CaseLifecycleState state)
        {
            CaseId = Guid.NewGuid();
            var identity = new CaseIdentity(CaseId, "QDOS", 2026, 42, "QDOS-2026-00042");
            var workflow = new CaseWorkflowRecord(
                CaseId,
                identity,
                state,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                7);
            var summary = new CaseSearchItem(
                CaseId,
                identity.Reference,
                null,
                CaseType.Inspection,
                "Approved Principal",
                state,
                null,
                "AB12CDE",
                "Alex Example",
                "P-100",
                DateTimeOffset.UtcNow,
                "Email",
                DateTimeOffset.UtcNow);
            var assessment = new CaseAssessmentProjection(
                CaseId,
                identity.Reference,
                workflow.Version,
                state,
                null,
                Fields(),
                [],
                new("AB12CDE", null, null, null, null, null, "tbc", null, new DateOnly(2026, 8, 2), null,
                    null, "Alex Example", "P-100"));
            workspace = AssessmentWorkspaceTestData.Create(assessment);
            frame = new(summary, workflow, null);
            estimate = Estimate(CaseId);
            workspace = workspace with
            {
                Header = workspace.Header with { State = state },
                CurrentSpecification = estimate
            };
        }

        public Guid CaseId { get; }

        Task<CaseEditBasis?> IGetCaseEditBasis.ExecuteAsync(
            GetCaseQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<CaseEditBasis?>(query.CaseId == CaseId ? new(frame, workspace.Data) : null);

        Task<CasePageFrame?> IGetCasePageFrame.ExecuteAsync(
            GetCaseSectionQuery query,
            CancellationToken cancellationToken) =>
            Task.FromResult<CasePageFrame?>(query.CaseId == CaseId
                ? new(frame, [], [], new(null, null), workspace.Data)
                : null);

        public Task<AssessmentWorkspace?> ExecuteAsync(
            GetAssessmentWorkspaceQuery query,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AssessmentWorkspace?>(query.CaseId == CaseId ? workspace : null);

        public Task<IReadOnlyList<RepairSpecificationVersion>> ExecuteAsync(
            Guid caseId,
            CaseWorkSelector work,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RepairSpecificationVersion>>(
                caseId == CaseId ? [estimate] : []);

        public Task<CaseReportFreezeInputs?> GetAsync(Guid caseId, ActionActor actor, CaseWorkSelector work, ReportProjectionReuse? reuse, CancellationToken cancellationToken) =>
            Task.FromResult<CaseReportFreezeInputs?>(caseId != CaseId ? null : new(
                new(workspace.Assessment, workspace.Assessment.Reference, [], null, [], [], estimate),
                new(workspace.Assessment, null, null, [], estimate, null, [], new Dictionary<Guid, DocumentVersion>()),
                workspace.Assessment.Reference, frame.Workflow.Version));

        private static IReadOnlyList<AssessmentFieldValue> Fields()
        {
            AssessmentFieldValue Field(string path, string value) => new(
                path,
                value,
                ActorKind.Staff,
                "engineer-1",
                DateTimeOffset.UtcNow);
            return
            [
                Field(AssessmentVocabulary.Impacts, "[{\"severity\":\"moderate\",\"location\":\"right_rear\",\"note\":\"\"}]"),
                Field(AssessmentVocabulary.DamageMarkers, "[{\"x\":0.5,\"y\":0.92,\"r\":0.12}]"),
                Field(AssessmentVocabulary.Outcome, "repairable"),
                Field(AssessmentVocabulary.SalvageCategory, "S"),
                Field(AssessmentVocabulary.SalvageValue, "750.00"),
                Field(AssessmentVocabulary.CostRecoveryCharge, "120.00"),
                Field(AssessmentVocabulary.HistoryCheck, "History clear"),
                Field(AssessmentVocabulary.AgreedFee, "120.00"),
                Field(AssessmentVocabulary.FeeDescriptionLines, "Engineering assessment"),
                Field(AssessmentVocabulary.ValueEngineer, "5000.00")
            ];
        }

        private static RepairSpecificationVersion Estimate(Guid caseId) => new(
            Guid.NewGuid(),
            caseId,
            1,
            RepairSpecificationState.Draft,
            new(RepairSpecificationSourceRoute.Manual, null, null, null),
            [
                new(
                    Guid.NewGuid(), 1, "new_part", null, "FRONT BUMPER", null, 620.20m, false,
                    "51 11 8 067", null, null, null,
                    ActorKind.Staff, "engineer-1", DateTimeOffset.UtcNow),
            ],
            "engineer-1",
            DateTimeOffset.UtcNow,
            new("Estimate 1", 50m, 25m, 20m),
            true);
    }

    private sealed class EnabledSendToAiControl : ISendToAiControl
    {
        public Task<bool> IsEnabledAsync(CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<bool> SetEnabledAsync(
            bool enabled,
            ActionActor actor,
            string? reason,
            string operationKey,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
