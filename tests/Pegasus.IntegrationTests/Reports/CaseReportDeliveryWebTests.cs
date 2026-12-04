using Pegasus.Core.Cases;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests.Reports;

public sealed partial class AssessmentReportDraftWebTests
{
    [Theory]
    [InlineData("GenerateReport", CaseReportArtifactKind.AssessmentReport)]
    [InlineData("GenerateRepairSpec", CaseReportArtifactKind.RepairSpecification)]
    public async Task ImmutableArtifactPostsCarryServerActorCaseVersionAndLease(
        string handler,
        CaseReportArtifactKind expectedKind)
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        var operationKey = Guid.NewGuid().ToString("N");
        var targetGenerationId = Guid.NewGuid();
        var recorder = new CaseWebTestSupport.RecordingGenerateReport();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            generateReport: recorder);
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler={handler}&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", operationKey),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "41"),
                ("targetGenerationId", targetGenerationId.ToString("D"))));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var request = Assert.Single(recorder.Requests);
        Assert.Equal(caseId, request.CaseId);
        Assert.Equal(41, request.ExpectedCaseVersion);
        Assert.Equal("held-report-lease", request.LeaseToken);
        Assert.Equal(operationKey, request.OperationKey);
        Assert.Equal(expectedKind, request.Kind);
        Assert.Equal(
            expectedKind == CaseReportArtifactKind.AssessmentReport ? null : targetGenerationId,
            request.TargetGenerationId);
        Assert.Equal(ActorKind.Staff, request.Actor.Kind);
        Assert.Contains(StaffRole.User, request.Actor.Roles);
    }

    /// <summary>
    /// The report always ends with its fee note, so the generate form offers
    /// no fee-note choice and posts the report alone.
    /// </summary>
    [Fact]
    public async Task GenerateReportOffersNoFeeNoteChoice()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        var recorder = new CaseWebTestSupport.RecordingGenerateReport();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            generateReport: recorder);
        using var client = Client(factory);
        // v26: Generate report is the head's primary inside the edit session.
        var html = await EnterEditModeAsync(client, caseId);
        var generateForm = FormHtml(html, "GenerateReport");

        Assert.Contains("data-generate-report", generateForm, StringComparison.Ordinal);
        Assert.Contains(
            $"data-alert-check=\"{Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.GenerateReport}\"",
            WebUtility.HtmlDecode(generateForm),
            StringComparison.Ordinal);
        Assert.DoesNotContain("includeFeeNote", generateForm, StringComparison.Ordinal);
        Assert.DoesNotContain("form=\"case-generate-report-form\"", html, StringComparison.Ordinal);

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=GenerateReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var request = Assert.Single(recorder.Requests);
        Assert.Equal(CaseReportArtifactKind.AssessmentReport, request.Kind);
        Assert.Null(request.TargetGenerationId);
    }

    /// <summary>
    /// Generate report makes the report and its separate fee note (operator,
    /// 7 October 2026): the one form carries an operation key for each, and
    /// the More menu offers no Generate fee note.
    /// </summary>
    [Fact]
    public async Task GenerateReportFormCarriesDistinctReportAndFeeNoteOperationKeys()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]));
        using var client = Client(factory);
        var html = await EnterEditModeAsync(client, caseId);
        var reportForm = FormHtml(html, "GenerateReport");

        Assert.False(string.IsNullOrWhiteSpace(InputValue(reportForm, "feeNoteOperationKey")));
        Assert.NotEqual(
            InputValue(reportForm, "operationKey"),
            InputValue(reportForm, "feeNoteOperationKey"));
        Assert.DoesNotContain("handler=GenerateFeeNote", html, StringComparison.Ordinal);
        // The Principal's own invoice follows the fee note under a key of its own.
        var invoiceKey = InputValue(reportForm, "principalInvoiceOperationKey");
        Assert.False(string.IsNullOrWhiteSpace(invoiceKey));
        Assert.NotEqual(InputValue(reportForm, "operationKey"), invoiceKey);
        Assert.NotEqual(InputValue(reportForm, "feeNoteOperationKey"), invoiceKey);
    }

    /// <summary>
    /// A confirmed report and fee note whose Principal's own invoice is due
    /// and not confirmed offers Generate report again with the report's own
    /// key, as for a fee note: the report replays and the invoice is made,
    /// under its retained key when it was tried before.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(CaseReportArtifactStatus.Failed)]
    public async Task AConfirmedReportWhoseInvoiceIsDueOffersGenerateReportReplayingTheReport(
        CaseReportArtifactStatus? invoiceStatus)
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        const string retainedOperationKey = "retained-principal-invoice-operation";
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(new FakeCurrentGeneration(
                    caseId,
                    feeNoteStatus: CaseReportArtifactStatus.Confirmed,
                    reportOperationKey: "confirmed-report-operation",
                    principalInvoiceStatus: invoiceStatus,
                    principalInvoiceOperationKey: retainedOperationKey,
                    principalInvoice: PrincipalInvoiceFacts));
            }));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);
        var reportForm = FormHtml(html, "GenerateReport");

        Assert.Equal("confirmed-report-operation", InputValue(reportForm, "operationKey"));
        var invoiceKey = InputValue(reportForm, "principalInvoiceOperationKey");
        if (invoiceStatus is null)
        {
            Assert.False(string.IsNullOrWhiteSpace(invoiceKey));
            Assert.NotEqual(retainedOperationKey, invoiceKey);
        }
        else
        {
            Assert.Equal(retainedOperationKey, invoiceKey);
        }
    }

    /// <summary>What the Principal's own invoice prints beyond the report, for a Principal that has one.</summary>
    private static readonly UlaInvoiceSnapshot PrincipalInvoiceFacts = new(
        ["United Legal Assistance Limited", "130c Lord Street", "Southport PR9 0AE"],
        ["Alex Example"],
        "FORD FOCUS");

    [Fact]
    public async Task ConfirmedReportDoesNotRenderAFreshConflictingSubmission()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var generator = new RecordingGenerationJourney(caseId, failFirst: false);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            generateReport: generator)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(generator);
            }));
        using var client = Client(factory);
        var initialHtml = await EnterEditModeAsync(client, caseId);
        var form = FormHtml(initialHtml, "GenerateReport");

        using var generated = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=GenerateReport&section=report",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", caseId.ToString("D")),
                ("operationKey", InputValue(form, "operationKey")),
                ("feeNoteOperationKey", InputValue(form, "feeNoteOperationKey")),
                ("editLeaseToken", InputValue(form, "editLeaseToken")),
                ("expectedCaseVersion", InputValue(form, "expectedCaseVersion"))));

        Assert.Equal(HttpStatusCode.Redirect, generated.StatusCode);
        // The one press makes the report, then its separate fee note from
        // the generation the report confirmed.
        Assert.Collection(
            generator.Requests,
            report =>
            {
                Assert.Equal(CaseReportArtifactKind.AssessmentReport, report.Kind);
                Assert.Equal(InputValue(form, "operationKey"), report.OperationKey);
                Assert.Null(report.TargetGenerationId);
            },
            feeNote =>
            {
                Assert.Equal(CaseReportArtifactKind.FeeNote, feeNote.Kind);
                Assert.Equal(InputValue(form, "feeNoteOperationKey"), feeNote.OperationKey);
                Assert.NotNull(feeNote.TargetGenerationId);
            });
        var confirmedHtml = await EnterEditModeAsync(client, caseId);
        Assert.Contains("data-report-fee-card", confirmedHtml, StringComparison.Ordinal);
        Assert.Contains("data-report-artifact=\"AssessmentReport\"", confirmedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-generate-report", confirmedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"case-generate-report-form\"", confirmedHtml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CaseReportArtifactStatus.Pending)]
    [InlineData(CaseReportArtifactStatus.Failed)]
    [InlineData(CaseReportArtifactStatus.Unknown)]
    public async Task UnconfirmedFeeNoteKeepsRetryActionWithItsRetainedOperationKey(
        CaseReportArtifactStatus status)
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        const string retainedOperationKey = "retained-fee-note-operation";
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(new FakeCurrentGeneration(
                    caseId,
                    feeNoteStatus: status,
                    feeNoteOperationKey: retainedOperationKey,
                    reportOperationKey: "confirmed-report-operation"));
            }));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);
        var reportForm = FormHtml(html, "GenerateReport");

        // Generate report is the retry: it replays the confirmed report and
        // makes the fee note under the fee note's retained key.
        Assert.Equal("confirmed-report-operation", InputValue(reportForm, "operationKey"));
        Assert.Equal(retainedOperationKey, InputValue(reportForm, "feeNoteOperationKey"));
        Assert.DoesNotContain("handler=GenerateFeeNote", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A stale generation's confirmed fee note keeps its key: Generate report
    /// makes a new generation, whose fee note is a new operation.
    /// </summary>
    [Fact]
    public async Task RegeneratingAfterAChangeGivesTheFeeNoteANewOperationKey()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        const string previousOperationKey = "previous-fee-note-operation";
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(new FakeCurrentGeneration(
                    caseId,
                    feeNoteStatus: CaseReportArtifactStatus.Confirmed,
                    feeNoteOperationKey: previousOperationKey,
                    stale: true));
            }));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);
        var feeNoteKey = InputValue(FormHtml(html, "GenerateReport"), "feeNoteOperationKey");

        Assert.False(string.IsNullOrWhiteSpace(feeNoteKey));
        Assert.NotEqual(previousOperationKey, feeNoteKey);
    }

    /// <summary>
    /// A report the Worker confirmed after its request ended has no fee note
    /// yet, so Generate report is offered again with the report's own key:
    /// the report replays and the fee note is made.
    /// </summary>
    [Fact]
    public async Task AConfirmedReportWithoutItsFeeNoteOffersGenerateReportReplayingTheReport()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(new FakeCurrentGeneration(
                    caseId, reportOperationKey: "confirmed-report-operation"));
            }));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);
        var reportForm = FormHtml(html, "GenerateReport");

        Assert.Equal("confirmed-report-operation", InputValue(reportForm, "operationKey"));
        Assert.False(string.IsNullOrWhiteSpace(InputValue(reportForm, "feeNoteOperationKey")));
    }

    /// <summary>
    /// With the report and its fee note both confirmed, Attach starts with
    /// Report and Fee note ticked and every other document unticked.
    /// </summary>
    [Fact]
    public async Task AttachStartsWithTheReportAndFeeNoteTicked()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(new FakeCurrentGeneration(
                    caseId,
                    feeNoteStatus: CaseReportArtifactStatus.Confirmed,
                    repairSpecStatus: CaseReportArtifactStatus.Confirmed));
            }));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);

        // The report is always attached: a ticked value with its hidden field,
        // not a disabled control (v36 item Z, 9 October 2026).
        var report = AttachChoice(html, CaseReportArtifactKind.AssessmentReport);
        Assert.StartsWith("<span class=\"choice is-static\"", report, StringComparison.Ordinal);
        Assert.Contains("data-on=\"true\"", report, StringComparison.Ordinal);
        Assert.Contains(
            $"<input type=\"hidden\" name=\"attach\" value=\"{CaseReportArtifactKind.AssessmentReport}\" />",
            html,
            StringComparison.Ordinal);
        Assert.Contains("checked=\"checked\"", AttachChoice(html, CaseReportArtifactKind.FeeNote), StringComparison.Ordinal);
        Assert.DoesNotContain("checked", AttachChoice(html, CaseReportArtifactKind.RepairSpecification), StringComparison.Ordinal);
        Assert.DoesNotContain("data-generate-report", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The ULA Invoice is listed after the fee note and starts ticked, as the
    /// fee note does.
    /// </summary>
    [Fact]
    public async Task AttachStartsWithTheUlaInvoiceTicked()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(new FakeCurrentGeneration(
                    caseId,
                    feeNoteStatus: CaseReportArtifactStatus.Confirmed,
                    principalInvoiceStatus: CaseReportArtifactStatus.Confirmed,
                    principalInvoice: PrincipalInvoiceFacts));
            }));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);

        Assert.Contains(
            "checked=\"checked\"",
            AttachChoice(html, CaseReportArtifactKind.PrincipalInvoice),
            StringComparison.Ordinal);
        Assert.Contains(
            $"aria-label=\"{Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.AttachPrincipalInvoice}\"",
            AttachChoice(html, CaseReportArtifactKind.PrincipalInvoice),
            StringComparison.Ordinal);
        Assert.True(
            html.IndexOf($"data-send-file=\"{CaseReportArtifactKind.FeeNote}\"", StringComparison.Ordinal)
                < html.IndexOf($"data-send-file=\"{CaseReportArtifactKind.PrincipalInvoice}\"", StringComparison.Ordinal));
        // The invoice is confirmed, so Generate report is not offered for it.
        Assert.DoesNotContain("data-generate-report", html, StringComparison.Ordinal);
    }

    private static string AttachChoice(string html, CaseReportArtifactKind kind) =>
        Regex.Match(html, $"<(?:input|span)[^>]*data-report-attach-choice=\"{kind}\"[^>]*>").Value is { Length: > 0 } input
            ? input
            : throw new Xunit.Sdk.XunitException($"No Attach choice for {kind}.");

    [Theory]
    [InlineData(CaseReportArtifactKind.RepairSpecification, CaseReportArtifactStatus.Pending)]
    [InlineData(CaseReportArtifactKind.RepairSpecification, CaseReportArtifactStatus.Failed)]
    [InlineData(CaseReportArtifactKind.RepairSpecification, CaseReportArtifactStatus.Unknown)]
    [InlineData(CaseReportArtifactKind.ImagePack, CaseReportArtifactStatus.Pending)]
    [InlineData(CaseReportArtifactKind.ImagePack, CaseReportArtifactStatus.Failed)]
    [InlineData(CaseReportArtifactKind.ImagePack, CaseReportArtifactStatus.Unknown)]
    public async Task UnconfirmedCompanionKeepsRetryActionWithItsRetainedOperationKey(
        CaseReportArtifactKind kind,
        CaseReportArtifactStatus status)
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        const string retainedOperationKey = "retained-companion-operation";
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(new FakeCurrentGeneration(
                    caseId,
                    repairSpecStatus: kind == CaseReportArtifactKind.RepairSpecification ? status : null,
                    repairSpecOperationKey: retainedOperationKey,
                    imagePackStatus: kind == CaseReportArtifactKind.ImagePack ? status : null,
                    imagePackOperationKey: retainedOperationKey));
            }));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);
        var handler = kind == CaseReportArtifactKind.RepairSpecification
            ? "GenerateRepairSpec"
            : "GenerateImagePack";
        var form = FormHtml(html, handler);

        Assert.Equal(retainedOperationKey, InputValue(form, "operationKey"));
        Assert.NotEqual(Guid.Empty, Guid.Parse(InputValue(form, "targetGenerationId")));
    }

    [Fact]
    public async Task FailedReportRedirectKeepsItsFrozenCommandForASuccessfulRetry()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var generator = new RecordingGenerationJourney(caseId, failFirst: true);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            generateReport: generator)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(generator);
            }));
        using var client = Client(factory);
        var initialHtml = await EnterEditModeAsync(client, caseId);
        var initialForm = FormHtml(initialHtml, "GenerateReport");
        var retainedOperationKey = InputValue(initialForm, "operationKey");

        using var failed = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=GenerateReport&section=report",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", caseId.ToString("D")),
                ("operationKey", retainedOperationKey),
                ("editLeaseToken", InputValue(initialForm, "editLeaseToken")),
                ("expectedCaseVersion", InputValue(initialForm, "expectedCaseVersion"))));

        Assert.Equal(HttpStatusCode.Redirect, failed.StatusCode);
        var retryHtml = await GetHtmlAsync(client, failed.Headers.Location!.OriginalString);
        var retryForm = FormHtml(retryHtml, "GenerateReport");
        Assert.Equal(retainedOperationKey, InputValue(retryForm, "operationKey"));

        using var retried = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=GenerateReport&section=report",
            Form(
                AntiforgeryValue(retryHtml),
                ("id", caseId.ToString("D")),
                ("operationKey", InputValue(retryForm, "operationKey")),
                ("editLeaseToken", InputValue(retryForm, "editLeaseToken")),
                ("expectedCaseVersion", InputValue(retryForm, "expectedCaseVersion"))));

        Assert.Equal(HttpStatusCode.Redirect, retried.StatusCode);
        Assert.Collection(
            generator.Requests,
            request =>
            {
                Assert.Equal(retainedOperationKey, request.OperationKey);
                Assert.Equal(0, request.ExpectedCaseVersion);
            },
            request =>
            {
                Assert.Equal(retainedOperationKey, request.OperationKey);
                Assert.Equal(0, request.ExpectedCaseVersion);
            });
        Assert.Equal(CaseReportGenerationOutcome.Generated, generator.LastOutcome);
    }

    [Fact]
    public async Task UnconfirmedReportDoesNotOfferGenerateWithoutAPreparedDraft()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        const string retainedOperationKey = "retained-report-operation";
        var projection = ReadyInput(caseId);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new UnavailableSnapshotSource(projection),
            new FakeRenderer([1]))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(new FakeCurrentGeneration(
                    caseId,
                    reportStatus: CaseReportArtifactStatus.Failed,
                    reportOperationKey: retainedOperationKey));
            }));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);

        Assert.DoesNotContain("data-generate-report", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"case-generate-report-form\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(retainedOperationKey, html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A confirmed separate fee note is opened from the report card, beside
    /// Open report (issue 912); a fee note not yet confirmed offers no such
    /// link.
    /// </summary>
    [Theory]
    [InlineData(CaseReportArtifactStatus.Confirmed, true)]
    [InlineData(CaseReportArtifactStatus.Pending, false)]
    [InlineData(null, false)]
    public async Task TheReportCardOpensAConfirmedSeparateFeeNote(
        CaseReportArtifactStatus? feeNoteStatus,
        bool offered)
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var generation = new FakeCurrentGeneration(caseId, feeNoteStatus);
        using var factory = WithCurrentGeneration(baseFactory, caseId, generation);
        using var client = Client(factory);

        var card = ReportCard(await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report"));

        OpenReportLink(card);
        if (offered)
        {
            var feeNote = generation.Record.Artifacts.Single(artifact => artifact.Kind == CaseReportArtifactKind.FeeNote);
            var link = CardLink(card, "data-report-fee-card", "Open fee note");
            Assert.Contains($"artifactId={feeNote.Id:D}", link, StringComparison.Ordinal);
            Assert.Contains("data-document-preview", link, StringComparison.Ordinal);
            Assert.Contains(
                $"<span>{Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.OpenFeeNote}</span>",
                link,
                StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("data-report-fee-card", card, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The card says when the report was generated and where its file stands,
    /// in the words Files uses for a file, on a chip whose colour is green only
    /// once the file is stored. A report that was never drawn gives no date. No
    /// state name from the code reaches the card.
    /// </summary>
    [Theory]
    [InlineData(CaseReportArtifactStatus.Confirmed, true, "Stored", "status--green", true)]
    [InlineData(CaseReportArtifactStatus.Pending, true, "Storing", "status--amber", true)]
    [InlineData(CaseReportArtifactStatus.Pending, false, "Not generated", "status--amber", false)]
    [InlineData(CaseReportArtifactStatus.Failed, true, "Storage failed", "status--red", true)]
    [InlineData(CaseReportArtifactStatus.Unknown, true, "Not confirmed", "status--neutral", true)]
    public async Task TheReportCardSaysWhereTheReportStandsInPlainWords(
        CaseReportArtifactStatus status, bool filed, string words, string tone, bool datesTheGeneration)
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        using var factory = WithCurrentGeneration(baseFactory, caseId, status, filed);
        using var client = Client(factory);

        var card = ReportCard(WebUtility.HtmlDecode(await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report")));

        Assert.Contains(
            $"<span class=\"status status--plain {tone}\" data-report-filing>{words}</span>",
            card,
            StringComparison.Ordinal);
        var generated = Pegasus.Core.LondonCalendar.TimeAt(ReportFixtureAtUtc)
            .ToString("d MMMM yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var dated = $"<span>{Pegasus.Web.Presentation.CaseWorkspaceLabels.Report.Generated} <b>{generated}</b> · </span>";
        if (datesTheGeneration)
        {
            Assert.Contains(dated, card, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain(Pegasus.Web.Presentation.CaseWorkspaceLabels.Report.Generated, card, StringComparison.Ordinal);
        }

        // The card holds both facts; no list below repeats them.
        Assert.DoesNotContain("data-report-generation", card, StringComparison.Ordinal);
        var read = CaseWebTestSupport.VisibleText(card);
        Assert.DoesNotContain("State", read, StringComparison.Ordinal);
        foreach (var name in Enum.GetNames<CaseReportArtifactStatus>()
            .Concat(Enum.GetNames<CaseReportGenerationState>())
            .Concat(Enum.GetNames<CaseReportArtifactFiling>())
            .Where(name => name != words))
        {
            Assert.DoesNotContain(name, read, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Open report is offered only for a stored report, and opens it in the
    /// page's document viewer as Preview opens the draft: the same viewer
    /// attributes and the eye glyph, the file name the viewer titles it with,
    /// and a real link for a browser without script.
    /// </summary>
    [Theory]
    [InlineData(CaseReportArtifactStatus.Confirmed, true, true)]
    [InlineData(CaseReportArtifactStatus.Pending, true, false)]
    [InlineData(CaseReportArtifactStatus.Pending, false, false)]
    [InlineData(CaseReportArtifactStatus.Failed, true, false)]
    [InlineData(CaseReportArtifactStatus.Unknown, true, false)]
    public async Task OpenReportOpensTheStoredReportInTheViewer(
        CaseReportArtifactStatus status, bool filed, bool offered)
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var generation = new FakeCurrentGeneration(caseId, reportStatus: status, reportFiled: filed);
        using var factory = WithCurrentGeneration(baseFactory, caseId, generation);
        using var client = Client(factory);

        var card = ReportCard(WebUtility.HtmlDecode(await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report")));

        if (!offered)
        {
            Assert.DoesNotContain("data-report-artifact", card, StringComparison.Ordinal);
            Assert.DoesNotContain(
                Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.OpenReport, card, StringComparison.Ordinal);
            return;
        }

        var link = OpenReportLink(card);
        var report = Assert.Single(generation.Record.Artifacts);
        Assert.Contains($"href=\"/Cases/{caseId:D}?", link, StringComparison.Ordinal);
        Assert.Contains("handler=GeneratedArtifact", link, StringComparison.Ordinal);
        Assert.Contains($"generationId={generation.Record.Id:D}", link, StringComparison.Ordinal);
        Assert.Contains($"artifactId={report.Id:D}", link, StringComparison.Ordinal);
        Assert.Contains("target=\"_blank\"", link, StringComparison.Ordinal);
        Assert.Contains("data-document-preview", link, StringComparison.Ordinal);
        Assert.Contains("data-no-inplace", link, StringComparison.Ordinal);
        Assert.Contains("data-file-name=\"CE_100_report.pdf\"", link, StringComparison.Ordinal);
        Assert.Matches("<use href=\"[^\"]*#icon-eye\" />", link);
        Assert.DoesNotContain("#icon-download", link, StringComparison.Ordinal);
        Assert.Contains(
            $"<span>{Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.OpenReport}</span>",
            link,
            StringComparison.Ordinal);
        // Only the draft's link carries the mark that names the viewer's Download draft.
        Assert.DoesNotMatch("data-report-preview(?![-\\w])", link);
        // Reading the Case is not arriving from a generation.
        Assert.DoesNotContain("data-open-on-arrival=\"true\"", link, StringComparison.Ordinal);
    }

    /// <summary>
    /// The page that follows a successful Generate report marks the report it
    /// has just stored, so the script opens it in the viewer. The mark is on
    /// that one page: reading the Case again does not carry it.
    /// </summary>
    [Fact]
    public async Task ThePageThatFollowsGenerateReportMarksTheReportToOpenOnce()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var generator = new RecordingGenerationJourney(caseId, failFirst: false);
        using var factory = WithGenerationJourney(baseFactory, caseId, generator);
        using var client = Client(factory);
        var initialHtml = await EnterEditModeAsync(client, caseId);
        var form = FormHtml(initialHtml, "GenerateReport");

        using var generated = await PostGenerateReportAsync(client, caseId, initialHtml, form);

        Assert.Equal(HttpStatusCode.Redirect, generated.StatusCode);
        var arrived = WebUtility.HtmlDecode(await GetHtmlAsync(client, generated.Headers.Location!.OriginalString));
        Assert.Contains(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.ReportGenerated, arrived, StringComparison.Ordinal);
        var link = OpenReportLink(ReportCard(arrived));
        Assert.Contains("data-open-on-arrival=\"true\"", link, StringComparison.Ordinal);
        Assert.Contains("data-document-preview", link, StringComparison.Ordinal);

        var later = WebUtility.HtmlDecode(await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report"));
        Assert.DoesNotContain("data-open-on-arrival=\"true\"", later, StringComparison.Ordinal);
        Assert.Contains("data-document-preview", OpenReportLink(ReportCard(later)), StringComparison.Ordinal);
    }

    /// <summary>
    /// A generation that stored nothing leaves nothing to open: the page that
    /// follows a failed Generate report carries no mark.
    /// </summary>
    [Fact]
    public async Task AGenerationThatStoredNothingMarksNothingToOpen()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var generator = new RecordingGenerationJourney(caseId, failFirst: true);
        using var factory = WithGenerationJourney(baseFactory, caseId, generator);
        using var client = Client(factory);
        var initialHtml = await EnterEditModeAsync(client, caseId);
        var form = FormHtml(initialHtml, "GenerateReport");

        using var failed = await PostGenerateReportAsync(client, caseId, initialHtml, form);

        Assert.Equal(HttpStatusCode.Redirect, failed.StatusCode);
        var arrived = await GetHtmlAsync(client, failed.Headers.Location!.OriginalString);
        Assert.DoesNotContain("data-open-on-arrival=\"true\"", arrived, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-artifact", arrived, StringComparison.Ordinal);
    }

    /// <summary>
    /// Generate report downloads nothing, so its button carries the glyph the
    /// other Generate actions carry.
    /// </summary>
    [Fact]
    public async Task GenerateReportCarriesTheGenerateGlyph()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]));
        using var client = Client(factory);

        var form = FormHtml(await EnterEditModeAsync(client, caseId), "GenerateReport");

        Assert.Matches("<use href=\"[^\"]*#icon-file-text\" />", form);
        Assert.DoesNotContain("#icon-download", form, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every change is saved as it is made (operator, 29 September 2026), so
    /// nothing is unsaved when Generate report is pressed: its form carries
    /// no save-first marker and no words for a press a save left not ready.
    /// </summary>
    [Fact]
    public async Task GenerateReportInEditModeCarriesNoSaveFirstMarker()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]));
        using var client = Client(factory);

        var form = WebUtility.HtmlDecode(FormHtml(await EnterEditModeAsync(client, caseId), "GenerateReport"));

        Assert.DoesNotContain("data-case-save-first", form, StringComparison.Ordinal);
        Assert.DoesNotContain("data-save-first-dropped", form, StringComparison.Ordinal);
        Assert.Contains("name=\"editLeaseToken\"", form, StringComparison.Ordinal);
    }

    /// <summary>
    /// Delivery is the next action only once the report is stored. While its
    /// file is on its way to Box the aside says it is waited for; a report
    /// never drawn, failed or not confirmed is generated again.
    /// </summary>
    [Theory]
    [InlineData(CaseReportArtifactStatus.Confirmed, true, Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendReport)]
    [InlineData(CaseReportArtifactStatus.Pending, true, Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.WaitingForStorage)]
    [InlineData(CaseReportArtifactStatus.Pending, false, Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.GenerateReport)]
    [InlineData(CaseReportArtifactStatus.Failed, true, Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.GenerateReport)]
    [InlineData(CaseReportArtifactStatus.Unknown, true, Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.GenerateReport)]
    public async Task TheNextActionIsDeliveryOnlyOnceTheReportIsStored(
        CaseReportArtifactStatus status, bool filed, string expected)
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        using var factory = WithCurrentGeneration(baseFactory, caseId, status, filed);
        using var client = Client(factory);

        var html = WebUtility.HtmlDecode(await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report"));

        var nextAction = CaseWebTestSupport.NextActionRegex().Match(html);
        Assert.True(nextAction.Success, "The Case aside must state its Next action.");
        Assert.Equal(expected, NextLabelRegex().Match(nextAction.Value).Groups["label"].Value);
        var link = SectionJumpRegex().Match(nextAction.Value);
        Assert.True(link.Success, "The Next action must link to a section.");
        Assert.Equal("report", link.Groups["key"].Value);
    }

    /// <summary>
    /// A stale generation is stated once, in the aside's Next action above its
    /// Generate report line (issue 899): no page-wide bar and no second
    /// notice in the Report section.
    /// </summary>
    [Fact]
    public async Task AStaleGenerationIsStatedOnceInTheNextAction()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        using var factory = WithCurrentGeneration(
            baseFactory, caseId, new FakeCurrentGeneration(caseId, stale: true));
        using var client = Client(factory);

        var html = WebUtility.HtmlDecode(await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report"));

        var nextAction = CaseWebTestSupport.NextActionRegex().Match(html);
        Assert.True(nextAction.Success, "The Case aside must state its Next action.");
        Assert.Contains("data-report-stale", nextAction.Value, StringComparison.Ordinal);
        Assert.Contains(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.GenerationStaleNotice,
            nextAction.Value,
            StringComparison.Ordinal);
        Assert.Equal(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.GenerateReport,
            NextLabelRegex().Match(nextAction.Value).Groups["label"].Value);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(html, "data-report-stale"));
        Assert.DoesNotContain("data-stale-bar", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmedFeeNoteDownloadIsLimitedToFeePane()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(new FakeCurrentGeneration(
                    caseId,
                    feeNoteStatus: CaseReportArtifactStatus.Confirmed));
            }));
        using var client = Client(factory);

        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");
        var reportPaneStart = html.IndexOf("<div id=\"report-pane-report\"", StringComparison.Ordinal);
        var feePaneStart = html.IndexOf("<div id=\"report-pane-fee\"", StringComparison.Ordinal);
        Assert.True(reportPaneStart >= 0);
        Assert.True(feePaneStart > reportPaneStart);

        var reportPane = html[reportPaneStart..feePaneStart];
        var feePane = html[feePaneStart..];
        Assert.Contains("data-report-artifact=\"AssessmentReport\"", reportPane, StringComparison.Ordinal);
        Assert.Contains("data-report-fee-artifact", feePane, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-artifact=\"FeeNote\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// One step (operator, 6 October 2026): the delivery form's fields reach
    /// the send under the server's actor, the held lease and the form's own
    /// operation key, with what the Principal's rules asked of staff on the
    /// same form: the fingerprint the form was drawn from, the ticked holds
    /// and the reason for overriding a Stop.
    /// </summary>
    [Fact]
    public async Task SendReportCarriesTheTickedHoldsAndTheOverrideReason()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        var send = new RecordingSendReport(StaffMailState.Submitted);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: send);
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0"),
                ("generationId", Guid.NewGuid().ToString("D")),
                ("expectedGenerationVersion", "13"),
                ("coveringMessage", "Edited by staff."),
                ("toRecipients", "reviewed@recipient.example"),
                ("dispatchFingerprint", "FORM-FINGERPRINT"),
                ("stopOverrideReason", "Agreed by phone."),
                ("holdsDone", "Authorise the garage."),
                ("holdsDone", "Check the WhatsApp group.")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var request = Assert.Single(send.Requests);
        Assert.Equal("FORM-FINGERPRINT", request.DispatchFingerprint);
        Assert.Equal("Agreed by phone.", request.StopOverrideReason);
        Assert.Equal(["Authorise the garage.", "Check the WhatsApp group."], request.AcknowledgedHolds);
        Assert.False(request.TidiesCaseCorrespondence);
    }

    /// <summary>
    /// Delete case correspondence:
    /// the dialog's tick reaches the send as posted, and a send posted
    /// without it deletes nothing.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendReportCarriesTheDeleteCaseCorrespondenceTick(bool ticked)
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        var send = new RecordingSendReport(StaffMailState.Submitted);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: send);
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");
        var fields = new List<(string Name, string Value)>
        {
            ("id", caseId.ToString("D")),
            ("operationKey", Guid.NewGuid().ToString("N")),
            ("editLeaseToken", "held-report-lease"),
            ("expectedCaseVersion", "0"),
            ("generationId", Guid.NewGuid().ToString("D")),
            ("expectedGenerationVersion", "13"),
            ("coveringMessage", "Report attached."),
            ("toRecipients", "reviewed@recipient.example")
        };
        if (ticked)
        {
            fields.Add(("deleteCaseCorrespondence", "true"));
        }

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(AntiforgeryValue(html), [.. fields]));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var request = Assert.Single(send.Requests);
        Assert.Equal(ticked, request.TidiesCaseCorrespondence);
    }

    /// <summary>
    /// When Core refuses the send, the refusal it states is shown on the
    /// Case, so staff read why the report was not sent: a changed dispatch,
    /// a subject staff made too long and a name past custody's bound (#1912), never "Retry the operation".
    /// </summary>
    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusedSendStatesWhyOnTheCase(string refusal)
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: new RefusingSendReport(refusal));
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0"),
                ("generationId", Guid.NewGuid().ToString("D")),
                ("expectedGenerationVersion", "1"),
                ("coveringMessage", "Please find attached our report."),
                ("toRecipients", "reviewed@recipient.example"),
                ("dispatchFingerprint", "STALE")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // The refusal lands back on the Report section with the dialog asked
        // to open on its notice (v48 item N).
        Assert.Contains("dialog=send-report", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var reloaded = WebUtility.HtmlDecode(await GetHtmlAsync(client, response.Headers.Location!.OriginalString!));
        Assert.Contains(refusal, reloaded, StringComparison.Ordinal);
        Assert.DoesNotContain("Retry the operation", reloaded, StringComparison.Ordinal);
    }

    /// <summary>
    /// A send whose provider answer is ambiguous (a Graph server error or a
    /// timeout, which the engine records Unknown and throws) lands back on
    /// the Report section with "The send result is not yet known.", as a
    /// returned Unknown does, never on the error page.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASendWithAnUnknownProviderOutcomeStaysOnTheReport(bool timedOut)
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: new AmbiguousSendReport(timedOut
                ? new TaskCanceledException("The request timed out.", new TimeoutException())
                : new HttpRequestException(
                    "Microsoft Graph returned 503.", null, HttpStatusCode.ServiceUnavailable)));
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0"),
                ("generationId", Guid.NewGuid().ToString("D")),
                ("expectedGenerationVersion", "1"),
                ("coveringMessage", "Please find attached our report."),
                ("toRecipients", "reviewed@recipient.example")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.OriginalString;
        Assert.Contains("section=report", location, StringComparison.Ordinal);
        Assert.DoesNotContain("Error", location, StringComparison.Ordinal);
        var reloaded = WebUtility.HtmlDecode(await GetHtmlAsync(client, location));
        Assert.Contains(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendUnknown,
            reloaded,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Retry the operation", reloaded, StringComparison.Ordinal);
    }

    public static TheoryData<string> Refusals => new()
    {
        CaseReportDeliveryPolicy.DispatchChanged,
        CaseReportDeliveryPolicy.SubjectTooLong,
        CaseReportDeliveryNaming.FileNameTooLong,
    };

    /// <summary>
    /// The delivery form follows the Principal's rules as one plan: it says
    /// when the work's report was already sent and from which mailbox this
    /// one leaves, seeds To and Cc from the plan and says what set the Cc and
    /// what the rules removed, states its warnings, and gives each hold its
    /// Done tick. It shows nothing for a Case task a rule adds after sending.
    /// (operator, 25 November 2026; D14). It asks nothing: a rule whose fact the Case has not set,
    /// here the Repairer and the Claim Source, does not apply, so neither its
    /// copy, its hold nor its Stop is on the form. The form carries the
    /// fingerprint it was drawn from. There is no Prepare step and no Still to
    /// do list.
    /// </summary>
    [Fact]
    public async Task TheDeliveryFormFollowsThePrincipalsRules()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var facts = new ReportDispatchFacts(
            "QDOS26001", "PK12TMZ", "Principal Ltd",
            EveryCase(
                new(ReportSendingActionKind.Cc, Addresses: ["office@principal.example"]),
                new(ReportSendingActionKind.NeverCc, Addresses: ["noreply@principal.example"]),
                new(ReportSendingActionKind.Attach, File: ReportSendingFile.Audatex),
                new(ReportSendingActionKind.Hold, Text: "Authorise the garage."),
                new(ReportSendingActionKind.Task, Text: "Send the WhatsApp.")) with
            {
                Rules =
                [
                    new([[new(ReportSendingFact.Outcome, ["repairable"])]],
                        [new(ReportSendingActionKind.Task, Text: ReportDispatchPolicy.GarageFiguresTask)]),
                    new([[new(ReportSendingFact.Repairer, [Guid.NewGuid().ToString("D")])]],
                        [new(ReportSendingActionKind.Cc, Addresses: ["luton@principal.example"])]),
                    new([[new(ReportSendingFact.ClaimSource, [Guid.NewGuid().ToString("D")])]],
                        [
                            new(ReportSendingActionKind.Hold, Text: "Check the images."),
                            new(ReportSendingActionKind.Stop, Text: "Images must come from the assessor.")
                        ])
                ]
            },
            new ReportInstructionMessage(
                Guid.NewGuid(), Guid.NewGuid(), "engineers@collisionengineers.example", "immutable-1",
                null, null, "handler@principal.example",
                ["noreply@principal.example", "copy@principal.example"], "Claim for PK12TMZ", SenderAddress: null),
            Outcome: "repairable");
        // The already-sent line lists every address the last send went to, To then Cc (v41 K5).
        var history = new CaseReportSendHistory(
            1, null,
            LastSentAtUtc: new DateTimeOffset(2026, 10, 3, 13, 2, 0, TimeSpan.Zero),
            LastTo: ["a@principal.example"],
            LastCc: ["b@principal.example"]);
        // The report replies to the instruction email, From starting on the
        // mailbox it arrived in (operator, 12 October 2026), which staff may
        // change to any other that can send.
        var engineers = OutgoingMailbox("engineers@collisionengineers.example");
        var desk = OutgoingMailbox("desk@collisionengineers.example");
        using var factory = WithDispatchFacts(
            baseFactory, caseId, new FakeCurrentGeneration(caseId), facts, history,
            new CaseInstructionEmail(
                Guid.NewGuid(), engineers.Id, engineers.Address, "immutable-1", null, null,
                "Claim for PK12TMZ", "handler@principal.example", null),
            engineers,
            desk);
        using var client = Client(factory);

        var html = WebUtility.HtmlDecode(await EnterEditModeAsync(client, caseId));

        var form = FormHtml(html, "SendReport");
        Assert.Contains(
            "<p class=\"muted\" data-report-already-sent>Already sent on 3 Oct 2026 14:02 to a@principal.example, b@principal.example.</p>",
            form,
            StringComparison.Ordinal);
        var from = Regex.Match(
            form,
            "<select[^>]*name=\"fromMailboxId\"[^>]*data-report-from>(?<options>.*?)</select>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(from.Success, "The delivery form drew no From select.");
        Assert.Contains(
            $"<option value=\"{engineers.Id:D}\" selected=\"selected\">engineers@collisionengineers.example</option>",
            from.Groups["options"].Value,
            StringComparison.Ordinal);
        Assert.Contains(
            $"<option value=\"{desk.Id:D}\">desk@collisionengineers.example</option>",
            from.Groups["options"].Value,
            StringComparison.Ordinal);
        // Neither rule applies, so nothing is stopped and nothing is asked.
        Assert.DoesNotContain("data-report-stop", form, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-question", form, StringComparison.Ordinal);
        Assert.Equal(["handler@principal.example"], InputValues(form, "toRecipients"));
        Assert.Equal(["copy@principal.example", "office@principal.example"], InputValues(form, "ccRecipients"));
        Assert.Contains(
            $"data-report-cc-hint>Cc set by: Instruction Cc; {ReportDispatchPolicy.EveryCaseSource}; removed: noreply@principal.example (never cc)</span>",
            form,
            StringComparison.Ordinal);
        Assert.Contains(
            $"data-report-warning>{ReportDispatchPolicy.NoFiledEstimateWarning}</span>",
            form,
            StringComparison.Ordinal);
        Assert.Contains(
            $"data-report-warning>{ReportDispatchPolicy.NoSeparateFeeNoteWarning}</span>",
            form,
            StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-filed-estimates", form, StringComparison.Ordinal);
        // A Case task is made when Report sent is recorded; the dialog shows none (D14).
        Assert.DoesNotContain("data-report-after-sending", form, StringComparison.Ordinal);
        Assert.DoesNotContain("Send the WhatsApp.", form, StringComparison.Ordinal);
        Assert.DoesNotContain(ReportDispatchPolicy.GarageFiguresTask, form, StringComparison.Ordinal);
        Assert.Contains(
            "<input type=\"checkbox\" name=\"holdsDone\" value=\"Authorise the garage.\" required data-report-hold />",
            form,
            StringComparison.Ordinal);
        // The Claim Source rule's hold is not offered: its rule does not apply.
        Assert.DoesNotContain("Check the images.", form, StringComparison.Ordinal);
        // The hold and its Done tick share one line (v41 K2).
        Assert.Equal(1, Regex.Count(form, "<div class=\"cluster\" data-report-hold-row>"));
        Assert.Equal(facts.Fingerprint, InputValue(form, "dispatchFingerprint"));
        Assert.Contains(
            $">{Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendReport}<",
            form,
            StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-missing-companion", form, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=PrepareReportDelivery", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-still-to-do", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Reading a Case whose report was sent (v48 items G and N; operator,
    /// 4 November 2026): the section says when and to whom the report was
    /// already sent under its preview card, repeats no delivery cells, and
    /// offers no Send report: the dialog exists only while editing.
    /// </summary>
    [Fact]
    public async Task ReadModeStatesTheLastSendUnderThePreviewCardAndOffersNoSend()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var facts = new ReportDispatchFacts(
            "QDOS26001", "PK12TMZ", "Principal Ltd", PrincipalReportSendingRules.Default, null)
        {
            OriginalSender = "handler@principal.example"
        };
        var history = new CaseReportSendHistory(
            1, null,
            LastSentAtUtc: new DateTimeOffset(2026, 10, 3, 13, 2, 0, TimeSpan.Zero),
            LastTo: ["handler@principal.example", "claims@principal.example"],
            LastCc: []);
        using var factory = WithDispatchFacts(baseFactory, caseId, new FakeCurrentGeneration(caseId), facts, history);
        using var client = Client(factory);

        var html = WebUtility.HtmlDecode(await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report"));

        var section = ReportSection(html);
        Assert.Contains(
            "<p class=\"muted\" data-report-already-sent>Already sent on 3 Oct 2026 14:02 to handler@principal.example, claims@principal.example.</p>",
            section,
            StringComparison.Ordinal);
        Assert.True(
            section.IndexOf("data-report-preview-card", StringComparison.Ordinal)
                < section.IndexOf("data-report-already-sent", StringComparison.Ordinal),
            "The Already sent line follows the preview card.");
        Assert.DoesNotContain("data-send-report-read", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-last-to", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-send-report", html, StringComparison.Ordinal);
        Assert.DoesNotContain("case-send-report-dialog", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-send-open", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Report section's markup, head to foot: from its id to its own
    /// closing tag (its title's id is <c>section-report-title</c>, so the
    /// next <c>id="section-</c> is two lines in, not the next section).
    /// </summary>
    private static string ReportSection(string html)
    {
        var start = html.IndexOf("id=\"section-report\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Report section is not rendered.");
        var end = html.IndexOf("</section>", start, StringComparison.Ordinal);
        return end < 0 ? html[start..] : html[start..end];
    }

    /// <summary>The Send report dialog's markup, backdrop to its close.</summary>
    private static string SendDialog(string html)
    {
        var start = html.IndexOf("id=\"case-send-report-dialog\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Send report dialog is not rendered.");
        var end = html.IndexOf("</form>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    /// <summary>
    /// v48 (operator, 4 November 2026): while editing with the report stored,
    /// the section head offers Send report, which opens the composer dialog
    /// among the Case dialogs; the section itself holds no form. The dialog's
    /// one form posts SendReport with every hidden field, From, To and Cc
    /// boxes each with their ×, the Subject prefilled with the derived
    /// subject, the Message, and one Files row per confirmed document with
    /// its include tick, the name as a viewer link, Rename and the hidden
    /// name field that posts a rename.
    /// </summary>
    [Fact]
    public async Task TheSendReportDialogHoldsTheComposerWithSubjectAndFilesRows()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var generation = new FakeCurrentGeneration(
            caseId,
            feeNoteStatus: CaseReportArtifactStatus.Confirmed,
            repairSpecStatus: CaseReportArtifactStatus.Confirmed);
        // The Subject prefills from the dispatch facts' derived subject, so the
        // page needs the facts a real Case has (the Default rules require no
        // companion, so the Files rows stay as the generation has them).
        var facts = new ReportDispatchFacts(
            "QDOS26001", "PK12TMZ", "Principal Ltd", PrincipalReportSendingRules.Default, null);
        using var factory = WithDispatchFacts(baseFactory, caseId, generation, facts, CaseReportSendHistory.None);
        using var client = Client(factory);

        var html = WebUtility.HtmlDecode(await EnterEditModeAsync(client, caseId));

        var section = ReportSection(html);
        Assert.Contains("data-dialog-open=\"case-send-report-dialog\" data-report-send-open", section, StringComparison.Ordinal);
        // Send report is asked about the Case's alerts first.
        var sendWords = Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendReport;
        Assert.Contains($"data-alert-check=\"{sendWords}\" data-dialog-open=\"case-send-report-dialog\" data-report-send-open", section, StringComparison.Ordinal);
        Assert.DoesNotContain("data-send-report", section, StringComparison.Ordinal);
        var dialogsAt = html.IndexOf("<div data-case-dialogs>", StringComparison.Ordinal);
        Assert.True(html.IndexOf("id=\"case-send-report-dialog\"", StringComparison.Ordinal) > dialogsAt, "The dialog is a Case dialog.");

        var dialog = SendDialog(html);
        Assert.Contains("class=\"dialog mail-compose-dialog dialog--send\"", dialog, StringComparison.Ordinal);
        Assert.Contains("data-dialog-carry", dialog, StringComparison.Ordinal);
        Assert.Contains("handler=SendReport", dialog, StringComparison.Ordinal);
        foreach (var name in new[] { "operationKey", "editLeaseToken", "expectedCaseVersion", "generationId", "expectedGenerationVersion", "view", "dispatchFingerprint" })
        {
            Assert.Contains($"<input type=\"hidden\" name=\"{name}\"", dialog, StringComparison.Ordinal);
        }
        Assert.Contains("name=\"fromMailboxId\"", dialog, StringComparison.Ordinal);
        Assert.Matches("<span class=\"recip-box\">\\s*<input name=\"toRecipients\"[^>]*>\\s*<button type=\"button\" class=\"btn btn--small btn--icon\" data-remove-mail-recipient", dialog);
        Assert.Matches("<span class=\"recip-box\">\\s*<input name=\"ccRecipients\"[^>]*>\\s*<button type=\"button\" class=\"btn btn--small btn--icon\" data-remove-mail-recipient", dialog);
        var subject = InputTag(dialog, "data-report-subject");
        Assert.Contains("name=\"subject\"", subject, StringComparison.Ordinal);
        Assert.Contains($"maxlength=\"{CaseReportDeliveryPolicy.MaximumSubjectLength}\"", subject, StringComparison.Ordinal);
        Assert.Matches("value=\"[^\"]+\"", subject);
        Assert.Contains("name=\"coveringMessage\"", dialog, StringComparison.Ordinal);

        // The Files rows: the report, always on, under its delivery name; the
        // fee note on; the Repair Spec off; each a viewer link with Rename.
        Assert.Equal(
            [nameof(CaseReportArtifactKind.AssessmentReport), nameof(CaseReportArtifactKind.FeeNote), nameof(CaseReportArtifactKind.RepairSpecification)],
            Regex.Matches(dialog, "data-send-file=\"([A-Za-z]+)\"").Select(match => match.Groups[1].Value).ToArray());
        var reportRow = FileRow(dialog, CaseReportArtifactKind.AssessmentReport);
        Assert.Contains($"data-default-name=\"{generation.Record.Snapshot.CaseReference}", reportRow, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"attach\" value=\"AssessmentReport\" />", reportRow, StringComparison.Ordinal);
        Assert.Contains("data-document-preview", reportRow, StringComparison.Ordinal);
        Assert.Contains("data-rename-file", reportRow, StringComparison.Ordinal);
        // The v48 copy (issue 1914): the eyebrow, the × name, the row's
        // kind and size and Rename named for the file.
        Assert.Matches("<p class=\"eyebrow\">Report · [^<]+</p>", dialog);
        Assert.Contains("aria-label=\"Remove recipient\"", dialog, StringComparison.Ordinal);
        Assert.Contains("<small>Report · under 0.1 MB</small>", reportRow, StringComparison.Ordinal);
        var reportName = Regex.Match(reportRow, "data-default-name=\"([^\"]+)\"").Groups[1].Value;
        Assert.Contains($"aria-label=\"Rename {reportName}\"", reportRow, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"fileName-AssessmentReport\" value=\"\" data-send-file-name />", reportRow, StringComparison.Ordinal);
        // A name is at most custody's 120 characters, .pdf included,
        // and its box owns its Escape so the dialog stays open (#1911).
        Assert.Contains(
            $"maxlength=\"{CaseReportDeliveryNaming.MaximumFileNameLength - CaseReportDeliveryNaming.Extension.Length}\" aria-label=\"{Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.FileName}\" data-send-file-stem data-own-escape />",
            reportRow,
            StringComparison.Ordinal);
        Assert.Contains("checked=\"checked\"", FileRow(dialog, CaseReportArtifactKind.FeeNote), StringComparison.Ordinal);
        Assert.Contains("name=\"fileName-FeeNote\"", FileRow(dialog, CaseReportArtifactKind.FeeNote), StringComparison.Ordinal);
        Assert.DoesNotContain("checked", InputTag(FileRow(dialog, CaseReportArtifactKind.RepairSpecification), "data-report-attach-choice=\"RepairSpecification\""), StringComparison.Ordinal);
        Assert.Contains("data-dialog-close", dialog, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(html, "handler=SendReport"));
    }

    /// <summary>
    /// Delete case correspondence:
    /// the dialog's last row, after the holds and before the footer, is the
    /// tick under its label, ticked on every open.
    /// </summary>
    [Fact]
    public async Task TheSendReportDialogEndsWithATickedDeleteCaseCorrespondence()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var facts = new ReportDispatchFacts(
            "QDOS26001", "PK12TMZ", "Principal Ltd",
            EveryCase(new ReportSendingAction(ReportSendingActionKind.Hold, Text: "Authorise the garage.")),
            null);
        using var factory = WithDispatchFacts(
            baseFactory, caseId, new FakeCurrentGeneration(caseId), facts, CaseReportSendHistory.None);
        using var client = Client(factory);

        var html = WebUtility.HtmlDecode(await EnterEditModeAsync(client, caseId));

        var dialog = SendDialog(html);
        var tick = InputTag(dialog, "data-delete-case-correspondence");
        Assert.Equal(
            "<input type=\"checkbox\" name=\"deleteCaseCorrespondence\" value=\"true\" checked=\"checked\" data-delete-case-correspondence />",
            tick);
        Assert.Single(Regex.Matches(dialog, "data-delete-case-correspondence"));
        Assert.Contains(
            $"<label class=\"choice\">{tick}<span>{Pegasus.Web.Presentation.OperatorLabels.StaffMail.DeleteCaseCorrespondence}</span></label>",
            dialog,
            StringComparison.Ordinal);
        var tickAt = dialog.IndexOf(tick, StringComparison.Ordinal);
        var holdAt = dialog.LastIndexOf("data-report-hold", StringComparison.Ordinal);
        Assert.True(holdAt >= 0, "The Principal's hold is rendered with its tick.");
        Assert.True(holdAt < tickAt, "The tick follows the holds.");
        Assert.True(
            tickAt < dialog.IndexOf("<footer class=\"mail-compose-footer\">", StringComparison.Ordinal),
            "The tick precedes the footer.");
    }

    /// <summary>The Files row whose opening tag carries <paramref name="mark"/>, up to the next row.</summary>
    private static string RowFrom(string dialog, string mark)
    {
        var start = dialog.IndexOf(mark, StringComparison.Ordinal);
        Assert.True(start >= 0, $"No Files row carries {mark}.");
        var end = dialog.IndexOf("data-send-file=\"", start + 1, StringComparison.Ordinal);
        return end < 0 ? dialog[start..] : dialog[start..end];
    }

    private static string FileRow(string dialog, CaseReportArtifactKind kind)
    {
        var start = dialog.IndexOf($"data-send-file=\"{kind}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No Files row for {kind}.");
        var end = dialog.IndexOf("data-send-file=\"", start + 1, StringComparison.Ordinal);
        return end < 0 ? dialog[start..] : dialog[start..end];
    }

    /// <summary>
    /// v48 items C and E: the subject and the names staff gave the documents
    /// reach the send as posted, the other work's names with its report.
    /// </summary>
    [Fact]
    public async Task SendReportCarriesTheSubjectAndTheNamesStaffGave()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        var otherGenerationId = Guid.NewGuid();
        var send = new RecordingSendReport(StaffMailState.Submitted);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: send);
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0"),
                ("generationId", Guid.NewGuid().ToString("D")),
                ("expectedGenerationVersion", "13"),
                ("coveringMessage", "Both reports attached."),
                ("toRecipients", "reviewed@recipient.example"),
                ("subject", " Our report on PK12 TMZ "),
                ("fileName-AssessmentReport", ""),
                ("fileName-FeeNote", "Fee note for PK12 TMZ.pdf"),
                ("secondGenerationId", otherGenerationId.ToString("D")),
                ("secondExpectedGenerationVersion", "4"),
                ("secondFileName-AssessmentReport", "Inspection report.pdf")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var request = Assert.Single(send.Requests);
        Assert.Equal(" Our report on PK12 TMZ ", request.Subject);
        // The report's empty name posts nothing: it keeps its policy name.
        Assert.Equal("Fee note for PK12 TMZ.pdf", request.AttachmentNames![CaseReportArtifactKind.FeeNote]);
        Assert.Single(request.AttachmentNames);
        var second = Assert.IsType<SecondCaseReport>(request.SecondReport);
        Assert.Equal("Inspection report.pdf", second.AttachmentNames![CaseReportArtifactKind.AssessmentReport]);
        Assert.Single(second.AttachmentNames);
    }

    /// <summary>
    /// A rule's Stop that the Case already meets is stated and its override
    /// reason is required. With no instruction email to reply to, the From
    /// choice starts at the Principal's Send from mailbox, and the filed
    /// estimate the rules attach is named.
    /// </summary>
    [Fact]
    public async Task AStopThatAppliesIsStatedAndItsOverrideReasonIsRequired()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var claimSourceId = Guid.NewGuid();
        var estimate = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(), new string('e', 64), 500, "PK12TMZ estimate.pdf", "application/pdf");
        var estimateOccurrence = Guid.NewGuid();
        var facts = new ReportDispatchFacts(
            "QDOS26001", "PK12TMZ", "Principal Ltd",
            EveryCase(new ReportSendingAction(ReportSendingActionKind.Attach, File: ReportSendingFile.Audatex)) with
            {
                Rules =
                [
                    new([[new(ReportSendingFact.ClaimSource, [claimSourceId.ToString("D")])]],
                        [new(ReportSendingActionKind.Stop, Text: "Do not send reports for this Claim Source.")])
                ]
            },
            null,
            ClaimSourceId: claimSourceId,
            ClaimSourceName: "Claims Direct")
        {
            OriginalSender = "handler@principal.example",
            FiledEstimates = [new FiledEstimateAttachment(estimate, Pegasus.Core.Assessment.EstimateFormats.AudatexProvider, estimateOccurrence)]
        };
        var reports = OutgoingMailbox("reports@collisionengineers.example");
        var desk = OutgoingMailbox("principal-desk@collisionengineers.example");
        // The Principal's own Send from is where the send starts.
        using var factory = WithDispatchFacts(
            baseFactory, caseId, new FakeCurrentGeneration(caseId, feeNoteStatus: CaseReportArtifactStatus.Confirmed),
            facts, CaseReportSendHistory.None, null, reports, desk)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseInstructionEmailQueries>();
                services.AddSingleton<ICaseInstructionEmailQueries>(
                    new FixedInstructionEmail(caseId, null, "principal-desk@collisionengineers.example"));
            }));
        using var client = Client(factory);

        var html = WebUtility.HtmlDecode(await EnterEditModeAsync(client, caseId));

        var form = FormHtml(html, "SendReport");
        Assert.Contains(
            $"<option value=\"{desk.Id:D}\" selected=\"selected\">principal-desk@collisionengineers.example</option>",
            form,
            StringComparison.Ordinal);
        Assert.Contains(
            $"<option value=\"{reports.Id:D}\">reports@collisionengineers.example</option>",
            form,
            StringComparison.Ordinal);
        Assert.Matches("data-report-stop>\\s*<span><strong>Stopped\\.</strong> Do not send reports for this Claim Source\\.</span>", form);
        Assert.Contains("required", InputTag(form, "data-report-stop-override"), StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-question", form, StringComparison.Ordinal);
        // The filed estimate is a Files row, on, whose name opens it in the
        // Case viewer and which Rename names for the send by its occurrence,
        // its .pdf kept.
        var estimateRow = RowFrom(form, "data-send-file=\"estimate\"");
        Assert.Contains("<span class=\"choice is-static\" data-on=\"true\">", estimateRow, StringComparison.Ordinal);
        Assert.Contains("<b data-send-file-label>PK12TMZ estimate.pdf</b>", estimateRow, StringComparison.Ordinal);
        Assert.Contains(
            $"href=\"/Cases/{caseId:D}/Documents/{estimateOccurrence:D}/Download?versionId={estimate.VersionId:D}&inline=true\"",
            estimateRow,
            StringComparison.Ordinal);
        Assert.Contains("data-document-preview", estimateRow, StringComparison.Ordinal);
        Assert.Contains("data-rename-file", estimateRow, StringComparison.Ordinal);
        Assert.Contains("data-extension=\".pdf\"", estimateRow, StringComparison.Ordinal);
        Assert.Contains("value=\"PK12TMZ estimate\"", InputTag(estimateRow, "data-send-file-stem"), StringComparison.Ordinal);
        Assert.Contains(
            $"<input type=\"hidden\" name=\"caseFileName-{estimateOccurrence:N}\" value=\"\" data-send-file-name />",
            estimateRow,
            StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-warning", form, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-after-sending", form, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-hold", form, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-already-sent", form, StringComparison.Ordinal);
        Assert.Equal(["handler@principal.example"], InputValues(form, "toRecipients"));
    }

    /// <summary>
    /// Each External estimate and Repair invoice the Principal's Offer
    /// ticks list is a Files row after the ULA Invoice, unticked, named with
    /// its document type and size, posting its occurrence; a file the
    /// Estimate or Audatex tick already attaches is not offered again.
    /// Its name opens it in the Case viewer, as a document or as an
    /// image, and Rename names it for the send, its own extension kept.
    /// </summary>
    [Fact]
    public async Task TheDialogOffersEachOfferedFileUntickedAfterTheUlaInvoice()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var estimate = new OfferedCaseFile(
            Guid.NewGuid(),
            Pegasus.Core.Documents.DocumentSemanticRole.ExternalEstimate,
            new(Guid.NewGuid(), Guid.NewGuid(), new string('e', 64), 2048, "Garage estimate.pdf", "application/pdf"));
        var invoice = new OfferedCaseFile(
            Guid.NewGuid(),
            Pegasus.Core.Documents.DocumentSemanticRole.RepairInvoice,
            new(Guid.NewGuid(), Guid.NewGuid(), new string('f', 64), 1024, "Repair invoice.jpg", "image/jpeg"));
        var recognised = new OfferedCaseFile(
            Guid.NewGuid(),
            Pegasus.Core.Documents.DocumentSemanticRole.ExternalEstimate,
            new(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64), 500, "Audatex estimate.pdf", "application/pdf"));
        var facts = new ReportDispatchFacts(
            "QDOS26001", "PK12TMZ", "Principal Ltd",
            EveryCase(
                new(ReportSendingActionKind.Attach, File: ReportSendingFile.Audatex),
                new(ReportSendingActionKind.Attach, File: ReportSendingFile.OfferExternalEstimates),
                new(ReportSendingActionKind.Attach, File: ReportSendingFile.OfferRepairInvoices)),
            null)
        {
            OriginalSender = "handler@principal.example",
            FiledEstimates = [new FiledEstimateAttachment(recognised.Attachment, Pegasus.Core.Assessment.EstimateFormats.AudatexProvider)],
            OfferableFiles = [estimate, recognised, invoice]
        };
        using var factory = WithDispatchFacts(
            baseFactory,
            caseId,
            new FakeCurrentGeneration(
                caseId,
                feeNoteStatus: CaseReportArtifactStatus.Confirmed,
                principalInvoiceStatus: CaseReportArtifactStatus.Confirmed,
                principalInvoice: PrincipalInvoiceFacts),
            facts,
            CaseReportSendHistory.None);
        using var client = Client(factory);

        var html = WebUtility.HtmlDecode(await EnterEditModeAsync(client, caseId));

        var form = FormHtml(html, "SendReport");
        Assert.Equal(
            [estimate.OccurrenceId.ToString("D"), invoice.OccurrenceId.ToString("D")],
            InputValues(form, "offeredFile"));
        foreach (var (file, label) in new[]
        {
            (estimate, Pegasus.Web.Presentation.OperatorLabels.DocumentRole(Pegasus.Core.Documents.DocumentSemanticRole.ExternalEstimate)),
            (invoice, Pegasus.Web.Presentation.OperatorLabels.DocumentRole(Pegasus.Core.Documents.DocumentSemanticRole.RepairInvoice))
        })
        {
            var row = (
                Index: form.IndexOf($"data-report-offered-file=\"{file.OccurrenceId:D}\"", StringComparison.Ordinal),
                Value: RowFrom(form, $"data-report-offered-file=\"{file.OccurrenceId:D}\""));
            var tick = InputTag(row.Value, "name=\"offeredFile\"");
            Assert.DoesNotContain("checked", tick, StringComparison.Ordinal);
            Assert.Contains($"aria-label=\"{label}\"", tick, StringComparison.Ordinal);
            Assert.Contains($"<b data-send-file-label>{file.Attachment.FileName}</b>", row.Value, StringComparison.Ordinal);
            Assert.Contains(
                Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.KindAndSize(label, file.Attachment.ContentLength),
                row.Value,
                StringComparison.Ordinal);
            var extension = Path.GetExtension(file.Attachment.FileName);
            Assert.Contains($"data-extension=\"{extension}\"", row.Value, StringComparison.Ordinal);
            Assert.Contains("data-rename-file", row.Value, StringComparison.Ordinal);
            Assert.Contains(
                $"value=\"{Path.GetFileNameWithoutExtension(file.Attachment.FileName)}\" maxlength=\"{CaseReportDeliveryNaming.MaximumFileNameLength - extension.Length}\"",
                InputTag(row.Value, "data-send-file-stem"),
                StringComparison.Ordinal);
            Assert.Contains($"name=\"caseFileName-{file.OccurrenceId:N}\"", row.Value, StringComparison.Ordinal);
            Assert.Contains(
                $"href=\"/Cases/{caseId:D}/Documents/{file.OccurrenceId:D}/Download?versionId={file.Attachment.VersionId:D}&inline=true\"",
                row.Value,
                StringComparison.Ordinal);
            Assert.True(
                form.IndexOf($"data-send-file=\"{CaseReportArtifactKind.PrincipalInvoice}\"", StringComparison.Ordinal)
                    < row.Index);
        }
        // A PDF opens as the generated rows do; an image in the image viewer.
        Assert.Contains(
            "data-document-preview",
            RowFrom(form, $"data-report-offered-file=\"{estimate.OccurrenceId:D}\""),
            StringComparison.Ordinal);
        Assert.Contains(
            "data-evidence-item data-media-type=\"image/jpeg\"",
            RowFrom(form, $"data-report-offered-file=\"{invoice.OccurrenceId:D}\""),
            StringComparison.Ordinal);
        // The file the Audatex tick attaches is its filed estimate row only.
        Assert.DoesNotContain(recognised.OccurrenceId.ToString("D"), form, StringComparison.Ordinal);
        Assert.Contains("<b data-send-file-label>Audatex estimate.pdf</b>", form, StringComparison.Ordinal);
    }

    /// <summary>
    /// An initial report's send offers the Case's CE estimates as Files
    /// rows drawn ticked, where no Offer file asks for them; the External
    /// estimate no Offer file asks for is not offered.
    /// </summary>
    [Fact]
    public async Task AnInitialReportsDialogOffersItsCeEstimatesTicked()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var ceEstimate = new OfferedCaseFile(
            Guid.NewGuid(),
            Pegasus.Core.Documents.DocumentSemanticRole.CeEstimate,
            new(Guid.NewGuid(), Guid.NewGuid(), new string('c', 64), 4096, "Authorised figures.pdf", "application/pdf"));
        var external = new OfferedCaseFile(
            Guid.NewGuid(),
            Pegasus.Core.Documents.DocumentSemanticRole.ExternalEstimate,
            new(Guid.NewGuid(), Guid.NewGuid(), new string('e', 64), 2048, "Garage estimate.pdf", "application/pdf"));
        var facts = new ReportDispatchFacts("QDOS26001", "PK12TMZ", "Principal Ltd", EveryCase(), null)
        {
            OriginalSender = "handler@principal.example",
            OfferableFiles = [ceEstimate, external]
        };
        using var factory = WithDispatchFacts(
            baseFactory,
            caseId,
            new FakeCurrentGeneration(caseId, initial: true),
            facts,
            CaseReportSendHistory.None);
        using var client = Client(factory);

        var html = WebUtility.HtmlDecode(await EnterEditModeAsync(client, caseId));

        var form = FormHtml(html, "SendReport");
        Assert.Equal([ceEstimate.OccurrenceId.ToString("D")], InputValues(form, "offeredFile"));
        var tick = InputTag(
            RowFrom(form, $"data-report-offered-file=\"{ceEstimate.OccurrenceId:D}\""), "name=\"offeredFile\"");
        Assert.Contains("checked=\"checked\"", tick, StringComparison.Ordinal);
        Assert.Contains(
            $"aria-label=\"{Pegasus.Web.Presentation.OperatorLabels.DocumentRole(Pegasus.Core.Documents.DocumentSemanticRole.CeEstimate)}\"",
            tick,
            StringComparison.Ordinal);
        Assert.DoesNotContain(external.OccurrenceId.ToString("D"), form, StringComparison.Ordinal);
    }

    /// <summary>
    /// An initial report is named as one where staff meet it (operator,
    /// 2 December 2026): the Report card is headed Initial report, and the
    /// section's Send and the Send dialog's title and submit read Send
    /// initial report.
    /// </summary>
    [Fact]
    public async Task AnInitialReportIsSentUnderItsOwnName()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        using var factory = WithCurrentGeneration(
            baseFactory, caseId, new FakeCurrentGeneration(caseId, initial: true));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);

        var labels = Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendInitialReport;
        var section = ReportSection(html);
        Assert.Contains(
            $"<div class=\"pt\" data-report-title>{Pegasus.Web.Presentation.CaseWorkspaceLabels.Report.InitialReport}</div>",
            section,
            StringComparison.Ordinal);
        Assert.Matches(
            new Regex($"data-report-send-open>.*?<span>{labels}</span>", RegexOptions.Singleline),
            section);
        // The alert check's go-on button reads as the pressed button does.
        Assert.Contains(
            $"data-alert-check=\"{labels}\" data-dialog-open=\"case-send-report-dialog\" data-report-send-open",
            section,
            StringComparison.Ordinal);
        // It has no fee note, so nothing is left for Generate to make.
        Assert.DoesNotContain("id=\"case-generate-report-form\"", section, StringComparison.Ordinal);
        var dialog = SendDialog(html);
        Assert.Contains("initial report.pdf", dialog, StringComparison.Ordinal);
        Assert.Contains($">{labels}<", dialog, StringComparison.Ordinal);
        Assert.DoesNotContain(
            $">{Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendReport}<",
            dialog,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// With no current report and the next one initial, the Case page's Next
    /// action and the Report section's head both read Generate initial report.
    /// </summary>
    [Fact]
    public async Task TheCasePageNamesTheInitialReportItWouldGenerate()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var generator = new RecordingGenerationJourney(caseId, failFirst: false);
        using var factory = Compose(
                baseFactory,
                new FakeGetCase(caseId),
                FullAssessmentProjection(caseId),
                new FakeProjectionSource(ReadyInput(caseId) with { InitialReport = true }),
                new FakeRenderer([1]),
                generateReport: generator)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(generator);
            }));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);

        var label = Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.GenerateInitialReport;
        Assert.Contains($"<strong data-next-label>{label}</strong>", html, StringComparison.Ordinal);
        Assert.Contains($"<span>{label}</span>", FormHtml(html, "GenerateReport"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The Next action names the initial report too: Generate initial report
    /// while the report the Case would make next is one, then Send initial
    /// report while the stored current report is one; any other report keeps
    /// Generate report and Send report.
    /// </summary>
    [Fact]
    public void TheNextActionNamesTheInitialReport()
    {
        var caseId = Guid.NewGuid();
        var workflow = new Pegasus.Core.Workflow.CaseWorkflowRecord(
            caseId,
            new(caseId, "ULA", 2026, 1, "a.ULA26001"),
            Pegasus.Core.Workflow.CaseLifecycleState.ReportPreparation,
            Guid.NewGuid(),
            null,
            null,
            null,
            null,
            null,
            null,
            3)
        {
            CaseType = CaseType.Audit,
            AuditWorkflow = AuditWorkflowKind.GarageAuthorisationAndInvoice
        };

        Pegasus.Web.Presentation.CaseNextActionStep? Step(CaseReportGenerationRecord? report, bool nextReportIsInitial) =>
            Pegasus.Web.Presentation.CaseNextAction.Of(
                workflow, CaseType.Audit, null, null, [], _ => null, report, reportSent: false,
                nextReportIsInitial: nextReportIsInitial);

        Assert.Equal(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.GenerateInitialReport,
            Step(null, nextReportIsInitial: true)?.Label);
        Assert.Equal(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.GenerateReport,
            Step(null, nextReportIsInitial: false)?.Label);
        Assert.Equal(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendInitialReport,
            Step(new FakeCurrentGeneration(caseId, initial: true).Record, nextReportIsInitial: false)?.Label);
        Assert.Equal(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendReport,
            Step(new FakeCurrentGeneration(caseId).Record, nextReportIsInitial: false)?.Label);
    }

    /// <summary>
    /// The offered files staff ticked reach the send, with the names
    /// staff gave the Case's files, by occurrence; a row left on its filed
    /// name posts nothing.
    /// </summary>
    [Fact]
    public async Task SendReportCarriesTheTickedOfferedFiles()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        var send = new RecordingSendReport(StaffMailState.Submitted);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: send);
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");
        var estimate = Guid.NewGuid();
        var invoice = Guid.NewGuid();

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0"),
                ("generationId", Guid.NewGuid().ToString("D")),
                ("expectedGenerationVersion", "13"),
                ("coveringMessage", "Edited by staff.\r\n\r\nKind regards"),
                ("toRecipients", "reviewed@recipient.example"),
                ("offeredFile", estimate.ToString("D")),
                ("offeredFile", invoice.ToString("D")),
                ($"caseFileName-{estimate:N}", "Garage estimate for PK12 TMZ.pdf"),
                ($"caseFileName-{invoice:N}", ""),
                ("caseFileName-estimate", "Not a file.pdf")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var request = Assert.Single(send.Requests);
        Assert.Equal([estimate, invoice], request.OfferedFileIds);
        var named = Assert.Single(request.CaseFileNames!);
        Assert.Equal((estimate, "Garage estimate for PK12 TMZ.pdf"), (named.Key, named.Value));
    }

    /// <summary>
    /// A companion the Principal requires is attached as a fixed value and
    /// labelled as required once it is generated; one that is not generated
    /// yet is named and withholds Send report.
    /// </summary>
    [Fact]
    public async Task ARequiredCompanionNotYetGeneratedWithholdsSendReport()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var facts = new ReportDispatchFacts(
            "QDOS26001", "PK12TMZ", "Principal Ltd",
            EveryCase(
                new(ReportSendingActionKind.Attach, File: ReportSendingFile.VehicleImagesDocument),
                new(ReportSendingActionKind.Attach, File: ReportSendingFile.FigureBreakdown)),
            null)
        {
            OriginalSender = "handler@principal.example"
        };
        using var factory = WithDispatchFacts(
            baseFactory,
            caseId,
            new FakeCurrentGeneration(caseId, repairSpecStatus: CaseReportArtifactStatus.Confirmed),
            facts,
            CaseReportSendHistory.None);
        using var client = Client(factory);

        var html = WebUtility.HtmlDecode(await EnterEditModeAsync(client, caseId));

        var form = FormHtml(html, "SendReport");
        Assert.Contains("data-report-missing-companion=\"ImagePack\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-missing-companion=\"RepairSpecification\"", form, StringComparison.Ordinal);
        var repairSpec = AttachChoice(form, CaseReportArtifactKind.RepairSpecification);
        Assert.StartsWith("<span class=\"choice is-static\"", repairSpec, StringComparison.Ordinal);
        Assert.Contains("data-on=\"true\"", repairSpec, StringComparison.Ordinal);
        Assert.Contains(
            $"{Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.AttachRepairSpec} {Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.RequiredForPrincipal}",
            form,
            StringComparison.Ordinal);
        Assert.Contains(
            "<input type=\"hidden\" name=\"attach\" value=\"RepairSpecification\" />",
            form,
            StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"submit\"", form, StringComparison.Ordinal);
    }

    /// <summary>
    /// Generate report makes each companion the Principal requires,
    /// so it is offered again for a confirmed report while one is not
    /// generated: the report's own key replays the report, and the companion
    /// keeps the key it was tried under before.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(CaseReportArtifactStatus.Failed)]
    public async Task AConfirmedReportMissingARequiredCompanionOffersGenerateReportReplayingTheReport(
        CaseReportArtifactStatus? repairSpecStatus)
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        const string retainedOperationKey = "retained-repair-spec-operation";
        using var factory = WithDispatchFacts(
            baseFactory,
            caseId,
            new FakeCurrentGeneration(
                caseId,
                feeNoteStatus: CaseReportArtifactStatus.Confirmed,
                reportOperationKey: "confirmed-report-operation",
                repairSpecStatus: repairSpecStatus,
                repairSpecOperationKey: retainedOperationKey),
            RequiringBreakdown(),
            CaseReportSendHistory.None);
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);
        var reportForm = FormHtml(html, "GenerateReport");

        Assert.Equal("confirmed-report-operation", InputValue(reportForm, "operationKey"));
        var repairSpecKey = InputValue(reportForm, "repairSpecOperationKey");
        if (repairSpecStatus is null)
        {
            Assert.False(string.IsNullOrWhiteSpace(repairSpecKey));
            Assert.NotEqual(retainedOperationKey, repairSpecKey);
        }
        else
        {
            Assert.Equal(retainedOperationKey, repairSpecKey);
        }
        Assert.False(string.IsNullOrWhiteSpace(InputValue(reportForm, "imagePackOperationKey")));
    }

    /// <summary>
    /// One press of Generate report makes the report and then, in the same
    /// custody batch, the companion the Principal requires and the generation
    /// does not hold yet, under the form's key for it.
    /// </summary>
    [Fact]
    public async Task GenerateReportGoesOnToMakeTheCompanionThePrincipalRequires()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        // The re-offered form replays the report's own key, which the page
        // accepts only in the form it issues keys in.
        var generation = new FakeCurrentGeneration(
            caseId,
            feeNoteStatus: CaseReportArtifactStatus.Confirmed,
            reportOperationKey: Guid.NewGuid().ToString("N"));
        var recorder = new CaseWebTestSupport.RecordingGenerateReport
        {
            Outcome = CaseReportGenerationOutcome.Generated,
            Generation = generation.Record,
        };
        using var factory = WithDispatchFacts(baseFactory, caseId, generation, RequiringBreakdown(), CaseReportSendHistory.None)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGenerateCaseReport>();
                services.AddSingleton<IGenerateCaseReport>(recorder);
            }));
        using var client = Client(factory);
        var html = await EnterEditModeAsync(client, caseId);
        var form = FormHtml(html, "GenerateReport");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=GenerateReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", InputValue(form, "operationKey")),
                ("feeNoteOperationKey", InputValue(form, "feeNoteOperationKey")),
                ("principalInvoiceOperationKey", InputValue(form, "principalInvoiceOperationKey")),
                ("imagePackOperationKey", InputValue(form, "imagePackOperationKey")),
                ("repairSpecOperationKey", InputValue(form, "repairSpecOperationKey")),
                ("editLeaseToken", InputValue(form, "editLeaseToken")),
                ("expectedCaseVersion", InputValue(form, "expectedCaseVersion"))));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // The fee note is confirmed already and the generation froze no image,
        // so the report is followed by the figure breakdown alone.
        Assert.Collection(
            recorder.Requests,
            report =>
            {
                Assert.Equal(CaseReportArtifactKind.AssessmentReport, report.Kind);
                Assert.Equal(generation.Record.Snapshot.OperationKey, report.OperationKey);
            },
            breakdown =>
            {
                Assert.Equal(CaseReportArtifactKind.RepairSpecification, breakdown.Kind);
                Assert.Equal(InputValue(form, "repairSpecOperationKey"), breakdown.OperationKey);
                Assert.Equal(generation.Record.Id, breakdown.TargetGenerationId);
            });
        Assert.All(recorder.BatchDepthAtRequest, depth => Assert.Equal(1, depth));
    }

    /// <summary>A Principal that requires the figure breakdown, as Montreal Prestige does.</summary>
    private static ReportDispatchFacts RequiringBreakdown() => new(
        "QDOS26001", "PK12TMZ", "Principal Ltd",
        PrincipalReportSendingRules.Default with
        {
            EveryCase =
            [
                .. PrincipalReportSendingRules.Default.EveryCase,
                new(ReportSendingActionKind.Attach, File: ReportSendingFile.FigureBreakdown),
            ]
        },
        null)
    {
        OriginalSender = "handler@principal.example"
    };

    /// <summary>
    /// One step (operator, 6 October 2026): the delivery form's fields reach
    /// the send under the server's actor, the held lease and the form's own
    /// operation key.
    /// </summary>
    [Fact]
    public async Task SendReportCarriesGenerationReviewedFieldsAndServerAuthority()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        var generationId = Guid.NewGuid();
        var operationKey = Guid.NewGuid().ToString("N");
        var fromMailboxId = Guid.NewGuid();
        var send = new RecordingSendReport(StaffMailState.Submitted);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: send);
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", operationKey),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0"),
                ("generationId", generationId.ToString("D")),
                ("expectedGenerationVersion", "13"),
                ("coveringMessage", "Edited by staff.\r\n\r\nKind regards"),
                ("toRecipients", "reviewed@recipient.example"),
                ("ccRecipients", "copy@recipient.example"),
                ("fromMailboxId", fromMailboxId.ToString("D"))));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var request = Assert.Single(send.Requests);
        Assert.Equal(caseId, request.CaseId);
        // The From staff chose reaches the send; Core decides whether it may
        // send.
        Assert.Equal(fromMailboxId, request.FromMailboxId);
        Assert.Equal(0, request.ExpectedCaseVersion);
        Assert.Equal("held-report-lease", request.LeaseToken);
        Assert.Equal(generationId, request.GenerationId);
        Assert.Equal(13, request.ExpectedGenerationVersion);
        Assert.Equal(operationKey, request.OperationKey);
        // The message the operator submitted goes to the send as posted;
        // Core makes its line endings plain.
        Assert.Equal("Edited by staff.\r\n\r\nKind regards", request.CoveringMessage);
        Assert.Equal(ActorKind.Staff, request.Actor.Kind);
        Assert.Equal("reviewed@recipient.example", Assert.Single(request.ReviewedRecipients!.To));
        Assert.Equal("copy@recipient.example", Assert.Single(request.ReviewedRecipients.Cc));
        Assert.Null(request.SecondReport);
        Assert.Equal(CaseWorkSelector.Current, request.Work);
        // A form with no hold and no Stop posts no holds or reason.
        Assert.Null(request.DispatchFingerprint);
        Assert.Empty(request.AcknowledgedHolds!);
        Assert.Null(request.StopOverrideReason);
    }

    /// <summary>
    /// The other work's report ticked (operator, 12 October 2026) reaches the
    /// send as the second report: its generation at the version the form
    /// showed, its report and the documents of it ticked.
    /// </summary>
    [Fact]
    public async Task SendReportCarriesTheOtherWorksReportWhenItsTickIsOn()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        var otherGenerationId = Guid.NewGuid();
        var send = new RecordingSendReport(StaffMailState.Submitted);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: send);
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0"),
                ("generationId", Guid.NewGuid().ToString("D")),
                ("expectedGenerationVersion", "13"),
                ("coveringMessage", "Both reports attached."),
                ("toRecipients", "reviewed@recipient.example"),
                ("secondGenerationId", otherGenerationId.ToString("D")),
                ("secondExpectedGenerationVersion", "4"),
                ("secondAttach", nameof(CaseReportArtifactKind.FeeNote))));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var second = Assert.IsType<SecondCaseReport>(Assert.Single(send.Requests).SecondReport);
        Assert.Equal(otherGenerationId, second.GenerationId);
        Assert.Equal(4, second.ExpectedGenerationVersion);
        Assert.Equal([CaseReportArtifactKind.AssessmentReport, CaseReportArtifactKind.FeeNote], second.Attach);
    }

    /// <summary>
    /// v28 P22: the delivery attaches the documents the operator ticked, and
    /// the Attach choice reaches the send as the operator made it.
    /// </summary>
    [Fact]
    public async Task SendReportCarriesTheDocumentsTheOperatorChose()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        var send = new RecordingSendReport(StaffMailState.Submitted);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: send);
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0"),
                ("generationId", Guid.NewGuid().ToString("D")),
                ("expectedGenerationVersion", "13"),
                ("coveringMessage", "Edited by staff.\r\n\r\nKind regards"),
                ("toRecipients", "reviewed@recipient.example"),
                ("attach", nameof(CaseReportArtifactKind.AssessmentReport)),
                ("attach", nameof(CaseReportArtifactKind.ImagePack))));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var request = Assert.Single(send.Requests);
        Assert.Equal(
            [CaseReportArtifactKind.AssessmentReport, CaseReportArtifactKind.ImagePack],
            request.Attach);
    }

    /// <summary>
    /// The message is what staff review before Send report: a blank one
    /// never reaches the send and the operator is told why.
    /// </summary>
    [Fact]
    public async Task SendReportRefusesABlankMessage()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var caseId = Guid.NewGuid();
        var send = new RecordingSendReport(StaffMailState.Submitted);
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: send);
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0"),
                ("generationId", Guid.NewGuid().ToString("D")),
                ("expectedGenerationVersion", "13"),
                ("coveringMessage", "  "),
                ("toRecipients", "reviewed@recipient.example")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Empty(send.Requests);
        var reloaded = WebUtility.HtmlDecode(await GetHtmlAsync(client, response.Headers.Location!.OriginalString!));
        Assert.Contains(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.MessageRefused,
            reloaded,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A stored report offers one delivery form with one Send report, and no
    /// second step (operator, 6 October 2026).
    /// </summary>
    [Fact]
    public async Task AStoredReportOffersOneDeliveryFormWithOneSendReport()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        using var factory = WithCurrentGeneration(
            baseFactory, caseId, new FakeCurrentGeneration(caseId));
        using var client = Client(factory);

        var html = await EnterEditModeAsync(client, caseId);

        var form = FormHtml(html, "SendReport");
        Assert.Contains("data-send-report", form, StringComparison.Ordinal);
        Assert.Contains("name=\"toRecipients\"", form, StringComparison.Ordinal);
        Assert.Contains("name=\"coveringMessage\"", form, StringComparison.Ordinal);
        // Staff choose From on every report send.
        Assert.Contains("name=\"fromMailboxId\"", form, StringComparison.Ordinal);
        Assert.Contains("data-report-from", form, StringComparison.Ordinal);
        Assert.Contains(
            $">{Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendReport}<",
            form,
            StringComparison.Ordinal);
        Assert.Single(Regex.Matches(html, "handler=SendReport"));
        Assert.DoesNotContain("handler=PrepareReportDelivery", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=SendPreparedReport", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-delivery", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The transport's returned state is stated as it is: only an observed
    /// send says sent. The form is offered again after any outcome, so the
    /// same report can be sent again (operator, 6 October 2026).
    /// </summary>
    [Theory]
    [InlineData(StaffMailState.Sent)]
    [InlineData(StaffMailState.Submitted)]
    [InlineData(StaffMailState.Unknown)]
    [InlineData(StaffMailState.Failed)]
    public async Task SendReportStatesTheTransportOutcomeAndOffersTheFormAgain(
        StaffMailState returnedState)
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = Guid.NewGuid();
        var send = new RecordingSendReport(returnedState);
        var generation = new FakeCurrentGeneration(caseId);
        var snapshots = new RecordingRepairSpecificationSnapshots();
        using var factory = Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            sendReport: send)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(generation);
                services.RemoveAll<IRepairSpecificationSnapshotStore>();
                services.AddSingleton<IRepairSpecificationSnapshotStore>(snapshots);
            }));
        using var client = Client(factory);
        var html = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");

        using var response = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=SendReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", "held-report-lease"),
                ("expectedCaseVersion", "0"),
                ("generationId", generation.Record.Id.ToString("D")),
                ("expectedGenerationVersion", "1"),
                ("coveringMessage", "Please find attached our report."),
                ("toRecipients", "reviewed@recipient.example")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Single(send.Requests);

        var reloaded = await GetHtmlAsync(client, response.Headers.Location!.OriginalString!);
        var expectedMessage = returnedState switch
        {
            StaffMailState.Sent => Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendObservedSent,
            StaffMailState.Submitted => Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendAccepted,
            StaffMailState.Failed => Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendFailed,
            _ => Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendUnknown
        };
        Assert.Contains(expectedMessage, reloaded, StringComparison.Ordinal);
        if (returnedState != StaffMailState.Sent)
        {
            Assert.DoesNotContain(
                Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendObservedSent,
                reloaded,
                StringComparison.Ordinal);
        }
        Assert.Empty(snapshots.Requests);

        var editing = await EnterEditModeAsync(client, caseId);
        Assert.Contains("data-send-report", editing, StringComparison.Ordinal);
    }

    /// <summary>
    /// v26: the Report section's lease-carrying controls render inside the
    /// page-wide edit session, entered through the ribbon's Edit Case claim.
    /// </summary>
    private static async Task<string> EnterEditModeAsync(HttpClient client, Guid caseId)
    {
        var initial = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");
        using var claim = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(initial),
                ("id", caseId.ToString("D")),
                ("expectedVersion", InputValue(initial, "expectedVersion")),
                ("operationKey", InputValue(initial, "operationKey")),
                ("section", "report")));
        Assert.Equal(HttpStatusCode.Redirect, claim.StatusCode);
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=report");
        Assert.Contains("data-case-editing=\"true\"", editing, StringComparison.Ordinal);
        return editing;
    }

    /// <summary>The Case page over one current generation whose report stands as given.</summary>
    private static WebApplicationFactory<Program> WithCurrentGeneration(
        IntakeWebApplicationFactory baseFactory,
        Guid caseId,
        CaseReportArtifactStatus status,
        bool filed) =>
        WithCurrentGeneration(
            baseFactory,
            caseId,
            new FakeCurrentGeneration(caseId, reportStatus: status, reportFiled: filed));

    private static WebApplicationFactory<Program> WithCurrentGeneration(
        IntakeWebApplicationFactory baseFactory,
        Guid caseId,
        FakeCurrentGeneration generation) =>
        Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(generation);
            }));

    /// <summary>
    /// The Case page over one current generation, with the dispatch facts
    /// and the send history the delivery form is drawn from and, when given,
    /// the Case's instruction email and the approved mailboxes its From row
    /// is drawn from.
    /// </summary>
    private static WebApplicationFactory<Program> WithDispatchFacts(
        IntakeWebApplicationFactory baseFactory,
        Guid caseId,
        FakeCurrentGeneration generation,
        ReportDispatchFacts facts,
        CaseReportSendHistory history,
        CaseInstructionEmail? instruction = null,
        params ApprovedMailbox[] mailboxes) =>
        WithCurrentGeneration(baseFactory, caseId, generation)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IReportRecipientSuggestionQueries>();
                services.AddSingleton<IReportRecipientSuggestionQueries>(new FakeDispatchFacts(caseId, facts));
                services.RemoveAll<ICaseReportSendHistoryQueries>();
                services.AddSingleton<ICaseReportSendHistoryQueries>(new FakeSendHistory(history));
                if (mailboxes.Length > 0)
                {
                    services.RemoveAll<ICaseInstructionEmailQueries>();
                    services.AddSingleton<ICaseInstructionEmailQueries>(new FixedInstructionEmail(caseId, instruction, null));
                    services.RemoveAll<IApprovedMailboxStore>();
                    services.AddSingleton<IApprovedMailboxStore>(new FixedMailboxes(mailboxes));
                }
            }));

    /// <summary>The standard On every Case actions (reply all, the separate fee note) and <paramref name="actions"/>, with no rule.</summary>
    private static PrincipalReportSendingRules EveryCase(params ReportSendingAction[] actions) =>
        new([.. PrincipalReportSendingRules.Default.EveryCase, .. actions], []);

    /// <summary>An activated and identified Outgoing mailbox: one that can send.</summary>
    private static ApprovedMailbox OutgoingMailbox(string address) => new(
        Guid.NewGuid(), address, [ApprovedMailboxRouteScope.Outgoing],
        "identity", "inbox", "sent", IdentityIsBound: true, ActivatedAtUtc: ReportFixtureAtUtc, Version: 1, Generation: 1);

    /// <summary>The Case page over a generation the page itself asks for and then reads back.</summary>
    private static WebApplicationFactory<Program> WithGenerationJourney(
        IntakeWebApplicationFactory baseFactory,
        Guid caseId,
        RecordingGenerationJourney generator) =>
        Compose(
            baseFactory,
            new FakeGetCase(caseId),
            FullAssessmentProjection(caseId),
            new FakeProjectionSource(ReadyInput(caseId)),
            new FakeRenderer([1]),
            generateReport: generator)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseReportGenerationStore>();
                services.AddSingleton<ICaseReportGenerationStore>(generator);
            }));

    /// <summary>Generate report as the page's own form posts it.</summary>
    private static Task<HttpResponseMessage> PostGenerateReportAsync(
        HttpClient client, Guid caseId, string html, string form) =>
        client.PostAsync(
            $"/Cases/{caseId:D}?handler=GenerateReport&section=report",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("operationKey", InputValue(form, "operationKey")),
                ("editLeaseToken", InputValue(form, "editLeaseToken")),
                ("expectedCaseVersion", InputValue(form, "expectedCaseVersion"))));

    /// <summary>The Report section's card: its title, its status line and Open report.</summary>
    private static string ReportCard(string html)
    {
        var start = html.IndexOf("<div class=\"pv\" data-report-preview-card>", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Report section must render its card.");
        var end = html.IndexOf("<div class=\"fg g4\">", start, StringComparison.Ordinal);
        Assert.True(end > start, "The report's fields must follow its card.");
        return html[start..end];
    }

    /// <summary>The card's link to the stored report.</summary>
    private static string OpenReportLink(string card) =>
        CardLink(card, "data-report-artifact=\"AssessmentReport\"", "Open report");

    /// <summary>The card's link carrying <paramref name="mark"/>.</summary>
    private static string CardLink(string card, string mark, string name)
    {
        var link = System.Text.RegularExpressions.Regex.Match(
            card,
            $"<a[^>]*{mark}[^>]*>.*?</a>",
            System.Text.RegularExpressions.RegexOptions.Singleline
                | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        Assert.True(link.Success, $"The card must offer {name}.");
        return link.Value;
    }

    private static string InputValue(string html, string name)
    {
        var tag = System.Text.RegularExpressions.Regex.Match(
            html,
            $"<input[^>]*name=\"{System.Text.RegularExpressions.Regex.Escape(name)}\"[^>]*>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        Assert.True(tag.Success, $"The page must render an input named {name}.");
        var value = System.Text.RegularExpressions.Regex.Match(tag.Value, "value=\"(?<value>[^\"]*)\"");
        Assert.True(value.Success, $"The input {name} must have a value.");
        return WebUtility.HtmlDecode(value.Groups["value"].Value);
    }

    /// <summary>The one input tag carrying <paramref name="mark"/>.</summary>
    private static string InputTag(string html, string mark)
    {
        var tag = Regex.Match(
            html,
            $"<input[^>]*{Regex.Escape(mark)}[^>]*>",
            RegexOptions.CultureInvariant);
        Assert.True(tag.Success, $"The form must render an input carrying {mark}.");
        return tag.Value;
    }

    /// <summary>The values of every input named <paramref name="name"/>, in page order.</summary>
    private static string[] InputValues(string html, string name) =>
    [
        .. Regex.Matches(
                html,
                $"<input[^>]*name=\"{Regex.Escape(name)}\"[^>]*value=\"(?<value>[^\"]*)\"[^>]*>",
                RegexOptions.CultureInvariant)
            .Select(match => WebUtility.HtmlDecode(match.Groups["value"].Value))
    ];

    private static string FormHtml(string html, string handler)
    {
        var form = System.Text.RegularExpressions.Regex.Match(
            html,
            $"<form[^>]*(?:action=\"[^\"]*handler={handler}[^\"]*\"|asp-page-handler=\"{handler}\")[^>]*>[\\s\\S]*?</form>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
                | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        Assert.True(form.Success, $"The page must render the {handler} form.");
        return form.Value;
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
        });
        // All report-delivery actions in this suite run as a User. The
        // request recorders below prove the page still carries the server-side
        // actor, version and lease through generation, preparation and send.
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");
        return client;
    }

    /// <summary>
    /// One confirmed current generation, so the card the page renders can be
    /// read. Only the reads the Case page makes are answered.
    /// </summary>
    internal sealed class FakeCurrentGeneration(
        Guid caseId,
        CaseReportArtifactStatus? feeNoteStatus = null,
        string? feeNoteOperationKey = null,
        CaseReportArtifactStatus reportStatus = CaseReportArtifactStatus.Confirmed,
        string? reportOperationKey = null,
        CaseReportArtifactStatus? repairSpecStatus = null,
        string? repairSpecOperationKey = null,
        CaseReportArtifactStatus? imagePackStatus = null,
        string? imagePackOperationKey = null,
        bool reportFiled = false,
        bool stale = false,
        CaseReportArtifactStatus? principalInvoiceStatus = null,
        string? principalInvoiceOperationKey = null,
        UlaInvoiceSnapshot? principalInvoice = null,
        bool initial = false)
        : ICaseReportGenerationStore
    {
        private readonly CaseReportGenerationRecord record = (GenerationRecord(
            caseId,
            feeNoteStatus,
            feeNoteOperationKey,
            reportStatus,
            reportOperationKey,
            repairSpecStatus,
            repairSpecOperationKey,
            imagePackStatus,
            imagePackOperationKey,
            reportFiled,
            principalInvoiceStatus,
            principalInvoiceOperationKey,
            principalInvoice) is var generation && stale
                ? generation with { State = CaseReportGenerationState.Stale }
                : generation) with
        {
            IsInitial = initial,
            Snapshot = generation.Snapshot with
            {
                Report = generation.Snapshot.Report with { InitialReport = initial }
            }
        };

        public CaseReportGenerationRecord Record => record;

        public Task<CaseReportGenerationRecord?> GetCurrentAsync(
            ActionActor actor, Guid id, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<CaseReportGenerationRecord?>(record);

        public Task<CaseReportGenerationRecord> GetForDeliveryAsync(
            SendCaseReportRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseReportGenerationRecord?> GetAsync(
            ActionActor actor, Guid id, Guid generationId, CancellationToken cancellationToken) =>
            Task.FromResult<CaseReportGenerationRecord?>(record);

        public Task<IReadOnlyList<CaseReportGenerationRecord>> ListAsync(
            ActionActor actor, Guid id, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CaseReportGenerationRecord>>([record]);

        public Task<CaseReportFreezeResult> FreezeAsync(
            FreezeCaseReportGenerationRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseReportGenerationRecord> ConfirmArtifactAsync(
            ConfirmCaseReportArtifactRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseReportGenerationRecord> RecordArtifactOutcomeAsync(
            RecordCaseReportArtifactOutcomeRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> MarkStaleAsync(Guid id, string reasonCode, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public Task RecordDraftPreviewedAsync(
            RecordCaseReportDraftPreviewedRequest request, CancellationToken cancellationToken) =>
            Task.CompletedTask;

    }

    private sealed class RecordingGenerationJourney(Guid caseId, bool failFirst)
        : IGenerateCaseReport, ICaseReportGenerationStore
    {
        private CaseReportGenerationRecord? current;

        public List<GenerateCaseReportRequest> Requests { get; } = [];

        public CaseReportGenerationOutcome? LastOutcome { get; private set; }

        public Task<CaseReportGenerationResult> ExecuteAsync(
            GenerateCaseReportRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Kind == CaseReportArtifactKind.FeeNote)
            {
                current = GenerationRecord(
                    caseId,
                    feeNoteStatus: CaseReportArtifactStatus.Confirmed,
                    feeNoteOperationKey: request.OperationKey,
                    reportOperationKey: current!.Artifacts
                        .Single(artifact => artifact.Kind == CaseReportArtifactKind.AssessmentReport)
                        .OperationKey);
                return Task.FromResult(new CaseReportGenerationResult(
                    CaseReportGenerationOutcome.Generated, current, []));
            }
            var status = failFirst && Requests.Count == 1
                ? CaseReportArtifactStatus.Failed
                : CaseReportArtifactStatus.Confirmed;
            current = GenerationRecord(
                caseId,
                feeNoteStatus: null,
                feeNoteOperationKey: null,
                reportStatus: status,
                reportOperationKey: request.OperationKey);
            LastOutcome = status == CaseReportArtifactStatus.Failed
                ? CaseReportGenerationOutcome.Failed
                : CaseReportGenerationOutcome.Generated;
            return Task.FromResult(new CaseReportGenerationResult(
                LastOutcome.Value,
                current,
                []));
        }

        public Task<CaseReportGenerationRecord?> GetCurrentAsync(
            ActionActor actor,
            Guid id,
            CaseWorkSelector work, CancellationToken cancellationToken) => Task.FromResult(current);

        public Task<CaseReportGenerationRecord> GetForDeliveryAsync(
            SendCaseReportRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseReportGenerationRecord?> GetAsync(
            ActionActor actor,
            Guid id,
            Guid generationId,
            CancellationToken cancellationToken) => Task.FromResult(current);

        public Task<IReadOnlyList<CaseReportGenerationRecord>> ListAsync(
            ActionActor actor,
            Guid id,
            CaseWorkSelector work, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CaseReportGenerationRecord>>(
                current is null ? [] : [current]);

        public Task<CaseReportFreezeResult> FreezeAsync(
            FreezeCaseReportGenerationRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CaseReportGenerationRecord> ConfirmArtifactAsync(
            ConfirmCaseReportArtifactRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CaseReportGenerationRecord> RecordArtifactOutcomeAsync(
            RecordCaseReportArtifactOutcomeRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> MarkStaleAsync(
            Guid id,
            string reasonCode,
            CancellationToken cancellationToken) => Task.FromResult(0);

        public Task RecordDraftPreviewedAsync(
            RecordCaseReportDraftPreviewedRequest request,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static CaseReportGenerationRecord GenerationRecord(
        Guid caseId,
        CaseReportArtifactStatus? feeNoteStatus,
        string? feeNoteOperationKey,
        CaseReportArtifactStatus reportStatus = CaseReportArtifactStatus.Confirmed,
        string? reportOperationKey = null,
        CaseReportArtifactStatus? repairSpecStatus = null,
        string? repairSpecOperationKey = null,
        CaseReportArtifactStatus? imagePackStatus = null,
        string? imagePackOperationKey = null,
        bool reportFiled = false,
        CaseReportArtifactStatus? principalInvoiceStatus = null,
        string? principalInvoiceOperationKey = null,
        UlaInvoiceSnapshot? principalInvoice = null)
    {
        reportOperationKey ??= "operation-1";
        var input = ReadyInput(caseId);
        // The Principal's own invoice's facts, frozen only for a Principal that has one.
        var report = AssessmentReportProjection.Project(input).Snapshot! with { PrincipalInvoice = principalInvoice };
        var generationId = Guid.NewGuid();
        var snapshot = new CaseReportGenerationSnapshot(
            caseId, 0, "CE-100", reportOperationKey, CaseReportActor.None, ReportFixtureAtUtc,
            Guid.NewGuid(), new string('a', 64), "image/png", input.CurrentEstimate!.SpecificationId, input.CurrentEstimate.Version,
            report.Costs, report.EngineerValue, Guid.NewGuid(),
            report.Content, report.Guides, report.ReportDate,
            report.AgreedFee, report.FeeDescriptionLines, [], [],
            AssessmentReportContract.TemplateVersion, "fake", report)
        {
            CurrentEstimate = input.CurrentEstimate
        };
        var reportConfirmed = reportStatus == CaseReportArtifactStatus.Confirmed;
        // A report that is not confirmed may still have a file: custody gave
        // it a version, which carries the document's own facts.
        var reportHasFile = reportConfirmed || reportFiled;
        List<CaseReportArtifactRecord> artifacts =
        [
            new(
                Guid.NewGuid(), generationId, CaseReportArtifactKind.AssessmentReport,
                reportStatus, reportOperationKey,
                reportHasFile ? Guid.NewGuid() : null,
                reportHasFile ? Guid.NewGuid() : null,
                reportConfirmed ? new string('c', 64) : null,
                reportHasFile ? 3 : null,
                reportHasFile ? "CE_100_report.pdf" : null,
                reportHasFile ? "application/pdf" : null,
                null, null,
                reportHasFile && !reportConfirmed ? "pending/ce-100-assessment" : null,
                reportStatus == CaseReportArtifactStatus.Failed ? "transient_failure" : null),
        ];
        if (feeNoteStatus is { } status)
        {
            artifacts.Add(new(
                Guid.NewGuid(), generationId, CaseReportArtifactKind.FeeNote,
                status, feeNoteOperationKey ?? "fee-note-operation", null,
                null, null, null, null, null, null, null, null,
                status == CaseReportArtifactStatus.Failed ? "transient_failure" : null));
        }
        AddCompanionArtifact(
            artifacts,
            generationId,
            CaseReportArtifactKind.RepairSpecification,
            repairSpecStatus,
            repairSpecOperationKey,
            "CE_100_repair_specification.pdf");
        AddCompanionArtifact(
            artifacts,
            generationId,
            CaseReportArtifactKind.ImagePack,
            imagePackStatus,
            imagePackOperationKey,
            "CE_100_images.pdf");
        AddCompanionArtifact(
            artifacts,
            generationId,
            CaseReportArtifactKind.PrincipalInvoice,
            principalInvoiceStatus,
            principalInvoiceOperationKey,
            "ULA_Invoice_P_100.pdf");
        return new(
            generationId, caseId, 0, 1, new string('b', 64), snapshot,
            AssessmentReportContract.TemplateVersion, "fake",
            reportConfirmed
                ? CaseReportGenerationState.Confirmed
                : CaseReportGenerationState.Pending,
            ReportFixtureAtUtc, null,
            artifacts);
    }

    private static void AddCompanionArtifact(
        List<CaseReportArtifactRecord> artifacts,
        Guid generationId,
        CaseReportArtifactKind kind,
        CaseReportArtifactStatus? status,
        string? operationKey,
        string fileName)
    {
        if (status is not { } value)
        {
            return;
        }

        var confirmed = value == CaseReportArtifactStatus.Confirmed;
        artifacts.Add(new(
            Guid.NewGuid(), generationId, kind, value,
            operationKey ?? $"{kind}-operation",
            confirmed ? Guid.NewGuid() : null,
            confirmed ? Guid.NewGuid() : null,
            confirmed ? new string('c', 64) : null,
            confirmed ? 3 : null,
            confirmed ? fileName : null,
            confirmed ? "application/pdf" : null,
            null, null, null,
            value == CaseReportArtifactStatus.Failed ? "transient_failure" : null));
    }

    private sealed class UnavailableSnapshotSource(AssessmentReportProjectionInput input)
        : IAssessmentReportProjectionSource, ICaseReportSnapshotSource
    {
        public Task<AssessmentReportProjectionInput?> GetAsync(
            Guid caseId,
            ActionActor actor,
            CaseWorkSelector work,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AssessmentReportProjectionInput?>(input);

        Task<CaseReportFreezeInputs?> ICaseReportSnapshotSource.GetAsync(
            Guid caseId,
            ActionActor actor,
            CaseWorkSelector work, ReportProjectionReuse? reuse, CancellationToken cancellationToken) =>
            Task.FromResult<CaseReportFreezeInputs?>(null);
    }

    private sealed class RecordingSendReport(StaffMailState state) : ISendCaseReport
    {
        public List<SendCaseReportRequest> Requests { get; } = [];

        public Task<StaffMailOperation> ExecuteAsync(
            SendCaseReportRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new StaffMailOperation(
                Guid.NewGuid(), state, null, 1, ReportFixtureAtUtc,
                state == StaffMailState.Submitted ? ReportFixtureAtUtc : null,
                null, null, Guid.NewGuid(), 1, new string('a', 64), null, null,
                StaffMailPurpose.CaseReport, request.GenerationId,
                request.ExpectedGenerationVersion, null));
        }
    }

    /// <summary>A send that Core refuses with <paramref name="refusal"/>.</summary>
    private sealed class RefusingSendReport(string refusal) : ISendCaseReport
    {
        public Task<StaffMailOperation> ExecuteAsync(
            SendCaseReportRequest request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException(refusal);
    }

    /// <summary>
    /// A send the engine recorded Unknown and threw, as it does when the
    /// provider answers <paramref name="providerFault"/>.
    /// </summary>
    private sealed class AmbiguousSendReport(Exception providerFault) : ISendCaseReport
    {
        public Task<StaffMailOperation> ExecuteAsync(
            SendCaseReportRequest request,
            CancellationToken cancellationToken) =>
            throw new StaffMailOutcomeUnknownException(
                new StaffMailOperation(
                    Guid.NewGuid(), StaffMailState.Unknown, StaffMailAttemptStage.CreateDraft, 2,
                    ReportFixtureAtUtc, null, null, "provider_outcome_unknown", Guid.NewGuid(), 1,
                    new string('a', 64), null, null, StaffMailPurpose.CaseReport,
                    request.GenerationId, request.ExpectedGenerationVersion, null),
                providerFault);
    }

    /// <summary>The dispatch facts of one Case, as the delivery form reads them.</summary>
    private sealed class FakeDispatchFacts(Guid caseId, ReportDispatchFacts facts) : IReportRecipientSuggestionQueries
    {
        public Task<ReportDispatchFacts?> GetAsync(
            Guid ownerCaseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<ReportDispatchFacts?>(ownerCaseId == caseId ? facts : null);
    }

    private sealed class FakeSendHistory(CaseReportSendHistory history) : ICaseReportSendHistoryQueries
    {
        public Task<CaseReportSendHistory> GetAsync(
            Guid ownerCaseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult(history);
    }

    /// <summary>The Case's instruction email and its Principal's Send from, the same rules the dispatch facts carry.</summary>
    private sealed class FixedInstructionEmail(Guid caseId, CaseInstructionEmail? instruction, string? sendFrom) : ICaseInstructionEmailQueries
    {
        public Task<CaseInstructionEmail?> GetAsync(Guid ownerCaseId, CancellationToken cancellationToken) =>
            Task.FromResult(ownerCaseId == caseId ? instruction : null);

        public Task<string?> SendFromAsync(Guid ownerCaseId, CancellationToken cancellationToken) =>
            Task.FromResult(ownerCaseId == caseId ? sendFrom : null);
    }

    private sealed class FixedMailboxes(ApprovedMailbox[] mailboxes) : IApprovedMailboxStore
    {
        public Task<IReadOnlyList<ApprovedMailbox>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ApprovedMailbox>>(mailboxes);

        public Task<ApprovedMailbox> UpdateAsync(
            UpdateApprovedMailboxRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> IsApprovedAsync(
            string mailboxAddress, ApprovedMailboxRouteScope routeScope, CancellationToken cancellationToken) =>
            Task.FromResult(mailboxes.Any(mailbox =>
                mailbox.RouteScopes.Contains(routeScope)
                && string.Equals(mailbox.Address, mailboxAddress, StringComparison.OrdinalIgnoreCase)));
    }

    private sealed class RecordingRepairSpecificationSnapshots : IRepairSpecificationSnapshotStore
    {
        public List<FreezeRepairSpecificationRequest> Requests { get; } = [];

        public Task<RepairSpecificationSnapshot> FreezeAsync(
            FreezeRepairSpecificationRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new RepairSpecificationSnapshot(
                Guid.NewGuid(), request.CaseId, request.SpecificationId, 1, request.Kind,
                request.Origin, request.Actor.SubjectId, ReportFixtureAtUtc,
                new EstimateDetails("Sent", 0m, null, 0m), [], 0m, true));
        }

        public Task<IReadOnlyList<RepairSpecificationSnapshot>> ListAsync(
            Guid caseId, Guid specificationId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RepairSpecificationSnapshot>>([]);

        public Task<RepairSpecificationSnapshot?> GetAsync(
            Guid caseId, Guid specificationId, Guid snapshotId, CancellationToken cancellationToken) =>
            Task.FromResult<RepairSpecificationSnapshot?>(null);

        public Task<IReadOnlyList<RepairSpecificationSnapshotSummary>> ListSummariesAsync(
            Guid caseId, Guid specificationId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RepairSpecificationSnapshotSummary>>([]);

        public Task<IReadOnlyList<RepairSpecificationSnapshot>> ListForSpecificationsAsync(
            Guid caseId, IReadOnlyCollection<Guid> specificationIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RepairSpecificationSnapshot>>([]);
    }

    private static FormUrlEncodedContent Form(
        string antiforgeryToken, params (string Name, string Value)[] values)
    {
        var fields = values
            .Select(item => new KeyValuePair<string, string>(item.Name, item.Value))
            .Append(new("__RequestVerificationToken", antiforgeryToken));
        return new(fields);
    }
}
