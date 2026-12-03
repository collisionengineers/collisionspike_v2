using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Operations;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A Triage is a Case (decision R): it answers on <c>/Cases/{id}</c> and on
/// none of the Case workflow's sub-routes, takes the shared Case sequence, gets
/// standard Case custody and is a staff link destination in any state. Proved
/// against the real database and the real Web host.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed partial class TriageCaseWebTests
{
    private static readonly string[] CaseWorkflowSubRoutes =
    [
        "Tasks",
        "Vehicle",
        "Workflow",
        "Closure",
        "Documents/Export"
    ];

    [Fact]
    public async Task AManualTriageCaseTakesTheCaseSequenceAndReplays()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var request = ManualTriageRequest("manual-triage-replay", "AB12CDE");
        var create = services.GetRequiredService<ICreateManualCase>();

        var created = await create.ExecuteAsync(request, CancellationToken.None);
        var replayed = await create.ExecuteAsync(request, CancellationToken.None);

        // The factory clock is in 2031: the first QDOS Case/PO of the year.
        Assert.Equal("t.QDOS31001", created.Reference);
        Assert.Equal(created, replayed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => create.ExecuteAsync(
            request with { Data = new(VehicleRegistration: "XY12ZZZ") },
            CancellationToken.None));

        var detail = Assert.IsType<TriageDetail>(await services.GetRequiredService<ITriageQueries>()
            .GetAsync(created.CaseId, CancellationToken.None));
        Assert.Null(detail.Record.Origin);
        Assert.Equal("AB12CDE", detail.Record.NormalizedVehicleRegistration);
        Assert.Equal(TriageState.Open, detail.Record.State);
        Assert.Equal(created.Reference, detail.Record.Reference);
        Assert.Equal("QDOS", detail.PrincipalCode);

        await using (var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            // A Triage Case has no Case workflow, data snapshot or match index
            // entry, and exactly one standard custody work item.
            Assert.False(await context.CaseWorkflows.AnyAsync(item => item.CaseId == created.CaseId));
            Assert.False(await context.CaseMatchIndex.AnyAsync(item => item.CaseId == created.CaseId));
            Assert.Equal(1, await context.Cases.CountAsync());
            Assert.Equal(1, await context.Triage.CountAsync());
            Assert.Equal(1, await context.ExternalWorkItems.CountAsync(item =>
                item.CaseId == created.CaseId && item.Kind == ExternalWorkKinds.CreateCaseCustody));
        }

        using var response = await client.GetAsync($"/Cases/{created.CaseId:D}");
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("t.QDOS31001", html, StringComparison.Ordinal);
        Assert.Contains("class=\"record triage-record\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"section-files\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(TriageState.Completed)]
    [InlineData(TriageState.Cancelled)]
    public async Task ATriageCaseInAClosedStateStillShowsItsRecordAndFiles(TriageState state)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, $"closed-triage-{state}");
        await SetTriageStateAsync(factory.Services, triage.CaseId, state);

        using var response = await client.GetAsync($"/Cases/{triage.CaseId:D}");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("class=\"record triage-record\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"section-files\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Triage Case's Documents tab gives a stored Word document the same
    /// View the Case record does: a PDF rendering of it, whose Download is the
    /// row's own file. A text file stays a download and a PDF stays the
    /// viewer's own item. The Triage's files are its standard Case documents,
    /// so the fixture adds them to the real Triage read.
    /// </summary>
    [Fact]
    public async Task ATriageCaseGivesAStoredWordDocumentAViewOfItsPdfRendering()
    {
        var docxId = Guid.NewGuid();
        var docxVersionId = Guid.NewGuid();
        var octetId = Guid.NewGuid();
        var octetVersionId = Guid.NewGuid();
        var textId = Guid.NewGuid();
        var pdfId = Guid.NewGuid();
        Pegasus.Core.Documents.CaseDocument[] documents =
        [
            Document(
                docxId, docxVersionId, "assessment.docx",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
            Document(octetId, octetVersionId, "report.docx", "application/octet-stream"),
            Document(textId, Guid.NewGuid(), "notes.txt", "text/plain"),
            Document(pdfId, Guid.NewGuid(), "instruction.pdf", "application/pdf")
        ];
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGetTriage>();
                services.AddScoped<IGetTriage>(provider => new TriageWithDocuments(
                    ActivatorUtilities.CreateInstance<GetTriage>(provider),
                    documents));
            }));
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, "triage-word-view");

        var html = await GetHtmlAsync(client, $"/Cases/{triage.CaseId:D}");

        foreach (var (occurrenceId, versionId, fileName) in new[]
        {
            (docxId, docxVersionId, "assessment.docx"),
            (octetId, octetVersionId, "report.docx")
        })
        {
            var row = TriageDocumentRow(html, occurrenceId);
            var download = $"/Cases/{triage.CaseId:D}/Documents/{occurrenceId:D}/Download?versionId={versionId:D}";
            Assert.Contains(
                $"href=\"{download}&amp;inline=true&amp;renderer={Pegasus.Core.Documents.CaseDocumentPreviews.RenditionIdentity}\"",
                row,
                StringComparison.OrdinalIgnoreCase);
            Assert.Contains("data-document-preview", row, StringComparison.Ordinal);
            Assert.Contains($"data-download-href=\"{download}\"", row, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"data-file-name=\"{fileName}\"", row, StringComparison.Ordinal);
            Assert.DoesNotContain("data-evidence-item", row, StringComparison.Ordinal);
        }

        var text = TriageDocumentRow(html, textId);
        Assert.DoesNotContain("data-document-preview", text, StringComparison.Ordinal);
        Assert.DoesNotContain("data-evidence-item", text, StringComparison.Ordinal);

        var pdf = TriageDocumentRow(html, pdfId);
        Assert.Contains("data-evidence-item", pdf, StringComparison.Ordinal);
        Assert.DoesNotContain("data-document-preview", pdf, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Principal's "Notes on every Case" shows on a Triage Case in
    /// every state, read-only (no control) and once; a Principal with no note,
    /// or only blanks, draws nothing.
    /// </summary>
    [Theory]
    [InlineData(TriageState.Open)]
    [InlineData(TriageState.AwaitingInformation)]
    [InlineData(TriageState.FindingRecorded)]
    [InlineData(TriageState.Completed)]
    [InlineData(TriageState.Cancelled)]
    public async Task TheTriagePageShowsThePrincipalsStandingNoteReadOnlyAndNothingWhenBlank(TriageState state)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, $"principal-note-{state}");
        await SetTriageStateAsync(factory.Services, triage.CaseId, state);
        var path = $"/Cases/{triage.CaseId:D}";

        // The test database seeds QDOS with its SOP text, so the note starts cleared.
        await SetPrincipalNoteAsync(factory.Services, "QDOS", null);
        var withoutNote = await GetHtmlAsync(client, path);
        await SetPrincipalNoteAsync(factory.Services, "QDOS", "   ");
        var withBlankNote = await GetHtmlAsync(client, path);
        await SetPrincipalNoteAsync(factory.Services, "QDOS", "Send every report to the desk first");
        var withNote = await GetHtmlAsync(client, path);

        Assert.DoesNotContain("data-record-notes=\"principal\"", withoutNote, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-notes=\"principal\"", withBlankNote, StringComparison.Ordinal);
        var start = withNote.IndexOf("data-record-notes=\"principal\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Principal's note is not drawn.");
        Assert.Equal(start, withNote.LastIndexOf("data-record-notes=\"principal\"", StringComparison.Ordinal));
        var note = withNote[start..withNote.IndexOf("</div></div>", start, StringComparison.Ordinal)];
        Assert.Contains(Pegasus.Web.Presentation.CaseWorkspaceLabels.Frame.PrincipalNotes, note, StringComparison.Ordinal);
        Assert.Contains("Send every report to the desk first", note, StringComparison.Ordinal);
        Assert.DoesNotContain("<input", note, StringComparison.Ordinal);
        Assert.DoesNotContain("<textarea", note, StringComparison.Ordinal);
        // It stands in the record body, outside the tab panels, so it shows on every tab.
        Assert.True(start > withNote.IndexOf("class=\"record-body\"", StringComparison.Ordinal));
        Assert.True(start < withNote.IndexOf("data-file-tab-panel=\"files\"", StringComparison.Ordinal));
    }

    /// <summary>
    /// Every Triage Case of a Principal reads the Principal's
    /// current note, a change of the organisation's note shows on the next read
    /// with no Triage write, and the note is read inside the Triage statements
    /// (the organisation is joined, never read by a command of its own).
    /// </summary>
    [Fact]
    public async Task TheTriageReadCarriesThePrincipalsLiveNoteInTheSameStatements()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: counter);
        var services = factory.Services;
        var first = await CreateManualTriageAsync(services, "principal-note-first");
        var second = await CreateManualTriageAsync(services, "principal-note-second");
        await SetPrincipalNoteAsync(services, "QDOS", "Standing note one");
        await using var scope = services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<ITriageQueries>();

        counter.Reset();
        var firstRead = Assert.IsType<TriageDetail>(await queries.GetAsync(first.CaseId, CancellationToken.None));
        var secondRead = Assert.IsType<TriageDetail>(await queries.GetAsync(second.CaseId, CancellationToken.None));
        var organizationOnlyCommands = counter.CountMentioning("[Organizations]", without: "[Triage]");

        Assert.Equal("Standing note one", firstRead.PrincipalNotes);
        Assert.Equal("Standing note one", secondRead.PrincipalNotes);
        Assert.True(counter.Count > 0, "The interceptor observed no commands at all.");
        Assert.True(
            organizationOnlyCommands == 0,
            "The Principal's note was read by a command of its own." + Environment.NewLine + counter.Describe());

        await SetPrincipalNoteAsync(services, "QDOS", "Standing note two");
        var changed = Assert.IsType<TriageDetail>(await queries.GetAsync(first.CaseId, CancellationToken.None));

        Assert.Equal("Standing note two", changed.PrincipalNotes);
        Assert.Equal(firstRead.Record.Version, changed.Record.Version);
        Assert.Equal(firstRead.History.Count, changed.History.Count);
    }

    [Fact]
    public async Task ATriageCaseIsNotFoundOnEveryCaseWorkflowSubRoute()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, "triage-sub-routes");
        var inspection = await CreateManualInspectionAsync(factory.Services, "inspection-sub-routes");

        foreach (var subRoute in CaseWorkflowSubRoutes)
        {
            using var response = await client.GetAsync($"/Cases/{triage.CaseId:D}/{subRoute}");
            Assert.True(
                response.StatusCode == HttpStatusCode.NotFound,
                $"/Cases/{{id}}/{subRoute} answered {(int)response.StatusCode} for a Triage Case.");
        }

        // The guard is by kind, not a blanket refusal: an instructed Case still
        // answers on its own sub-routes. The others are post-only, so
        // Documents/Export's GET (a redirect to the Case) is the control.
        using var caseExport = await client.GetAsync($"/Cases/{inspection.CaseId:D}/Documents/Export");
        Assert.NotEqual(HttpStatusCode.NotFound, caseExport.StatusCode);
    }

    [Fact]
    public async Task TheLinkCaseDialogAsksForACasePoAndOffersTheCasesMatchingWhatIsTyped()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, "link-picker-triage");
        var inspection = await CreateManualInspectionAsync(factory.Services, "link-picker-inspection");

        using var page = await client.GetAsync($"/Cases/{triage.CaseId:D}");
        var html = await page.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("for=\"triage-link-case-id\">Case / PO</label>", html, StringComparison.Ordinal);
        Assert.Contains(
            $"data-case-picker-url=\"/Cases/{triage.CaseId:D}?handler=TriageLinkCaseOptions\"",
            html,
            StringComparison.Ordinal);

        using var options = await client.GetAsync(
            $"/Cases/{triage.CaseId:D}?handler=TriageLinkCaseOptions&q={Uri.EscapeDataString(inspection.Reference)}");
        var optionsHtml = await options.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, options.StatusCode);
        Assert.Contains(
            $"data-case-picker-choice=\"{inspection.Reference}\"",
            optionsHtml,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task EachKindOfCaseRefusesTheOtherKindsHandlers()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, "wrong-kind-triage");
        var inspection = await CreateManualInspectionAsync(factory.Services, "wrong-kind-inspection");
        var antiforgeryToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);

        using var caseHandlerOnTriage = await client.PostAsync(
            $"/Cases/{triage.CaseId:D}?handler=ClaimLease",
            ExpectedVersionForm(antiforgeryToken, 0));
        Assert.Equal(HttpStatusCode.NotFound, caseHandlerOnTriage.StatusCode);

        using var sectionOnTriage = await client.GetAsync($"/Cases/{triage.CaseId:D}/Section");
        Assert.Equal(HttpStatusCode.NotFound, sectionOnTriage.StatusCode);

        using var triageHandlerOnCase = await client.PostAsync(
            $"/Cases/{inspection.CaseId:D}?handler=TriageAction",
            ExpectedVersionForm(antiforgeryToken, 0));
        Assert.Equal(HttpStatusCode.NotFound, triageHandlerOnCase.StatusCode);

        using var triageHandlerOnNothing = await client.PostAsync(
            $"/Cases/{Guid.NewGuid():D}?handler=TriageAction",
            ExpectedVersionForm(antiforgeryToken, 0));
        Assert.Equal(HttpStatusCode.NotFound, triageHandlerOnNothing.StatusCode);
    }

    [Fact]
    public async Task AManualTriageCaseGetsStandardCaseCustodyWithoutAWorkflow()
    {
        using var factory = new IntakeWebApplicationFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var triage = await CreateManualTriageAsync(services, "manual-triage-custody");

        await services.GetRequiredService<IProcessQueuedCustody>()
            .ExecuteAsync(await CustodyWorkIdAsync(services, triage.CaseId), CancellationToken.None);

        var detail = Assert.IsType<TriageDetail>(await services.GetRequiredService<ITriageQueries>()
            .GetAsync(triage.CaseId, CancellationToken.None));
        Assert.Equal(CaseCustodyState.Confirmed, detail.CustodyState);
        // Custody changes no Triage state or version.
        Assert.Equal(TriageState.Open, detail.Record.State);
        Assert.Equal(0, detail.Record.Version);
        await using var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        Assert.False(await context.CaseWorkflows.AnyAsync(item => item.CaseId == triage.CaseId));
    }

    /// <summary>
    /// A Triage Case has no workflow row, yet a failure of its custody is still
    /// recorded on the Case, whether the adapter fails or the queue gives the
    /// work up.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedTriageCaseCustodyReadsFailed(bool poisoned)
    {
        using var factory = new IntakeWebApplicationFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var triage = await CreateManualTriageAsync(services, $"failed-triage-custody-{poisoned}");
        var workId = await CustodyWorkIdAsync(services, triage.CaseId);
        var workStore = services.GetRequiredService<IExternalWorkStore>();
        var clock = services.GetRequiredService<TimeProvider>();

        if (poisoned)
        {
            await workStore.MarkPoisonedAsync(workId, clock.GetUtcNow(), CancellationToken.None);
        }
        else
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => new EfQueuedCustodyProcessor(
                services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                workStore,
                new FailingCaseCustody(),
                clock).ExecuteAsync(workId, CancellationToken.None));
        }

        var detail = Assert.IsType<TriageDetail>(await services.GetRequiredService<ITriageQueries>()
            .GetAsync(triage.CaseId, CancellationToken.None));
        Assert.Equal(CaseCustodyState.Failed, detail.CustodyState);
        Assert.Equal(TriageState.Open, detail.Record.State);
    }

    [Fact]
    [Trait("Category", "QdosAlphaAcceptance")]
    public async Task AnIntakeTriageCaseRetainsItsSourceInStandardCaseCustody()
    {
        using var factory = new IntakeWebApplicationFactory();
        var email = IntakeTestEvidence.CreateEngineerTriageRequest("triage-custody.eml");
        await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, email);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var queries = services.GetRequiredService<ITriageQueries>();
        var summary = Assert.Single(await queries.ListAsync(null, CancellationToken.None));

        await services.GetRequiredService<IProcessQueuedCustody>()
            .ExecuteAsync(await CustodyWorkIdAsync(services, summary.CaseId), CancellationToken.None);

        var detail = Assert.IsType<TriageDetail>(await queries.GetAsync(summary.CaseId, CancellationToken.None));
        Assert.Equal(CaseCustodyState.Confirmed, detail.CustodyState);
        Assert.NotEmpty(detail.Documents);
        Assert.Equal(TriageState.Open, detail.Record.State);
        Assert.Equal(summary.Version, detail.Record.Version);
    }

    /// <summary>
    /// t.QDOS26079: the claimant the request names is on the Triage ribbon,
    /// and the letter's "Our client was stationary…" prose is not read as one.
    /// </summary>
    [Fact]
    public async Task TheTriageRibbonNamesTheClaimantTheRequestCarries()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var email = IntakeTestEvidence.CreateEmail(
            "triage-claimant.eml",
            "Good morning\r\n\r\nPlease see the attached images to determine if the vehicle is "
            + "repairable or a total loss. We have noted the vehicle as roadworthy.\r\n\r\n"
            + "Our Client:         Mrs Amber Garratt\r\n"
            + "Our client was stationary, queuing in their car in the left lane of Hengist Way (A299).",
            subject: "Engineer Triage - Our Claim Reference : 46246/1 - Vehicle Registration : VO75DFJ");
        await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, email);
        await using var scope = factory.Services.CreateAsyncScope();
        var summary = Assert.Single(await scope.ServiceProvider.GetRequiredService<ITriageQueries>()
            .ListAsync(null, CancellationToken.None));

        var ribbon = TriageRibbon(await GetHtmlAsync(client, $"/Cases/{summary.CaseId:D}"));

        Assert.Contains("data-triage-claimant>Mrs Amber Garratt</span>", ribbon, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "QdosAlphaAcceptance")]
    public async Task ATriageRequestWhosePrincipalIsNotEstablishedWaitsWithNoCaseAndNoUnidentifiedItem()
    {
        // Only images become Unidentified (operator, 13 October 2026): the
        // e-mail waits in the Inbox's No Case Found scope instead.
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ITriagePrincipalGate>();
                services.AddSingleton<ITriagePrincipalGate>(new NoEstablishedPrincipal());
            }));
        var email = IntakeTestEvidence.CreateEngineerTriageRequest("triage-without-principal.eml");

        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, email);

        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<ITriageQueries>()
            .ListAsync(null, CancellationToken.None));
        Assert.Null(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
            .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None));
        Assert.Null((await GetReceiptAsync(scope.ServiceProvider, receiptId)).CurrentCaseId);
    }

    /// <summary>
    /// Staff "Link to Case" reaches every Triage Case and every Case in any
    /// state (operator, 24 September 2026). A Triage Case answers through its
    /// Triage version and edit scope, and the link reopens nothing.
    /// </summary>
    [Fact]
    public async Task StaffLinkReachesACompletedTriageCaseAndACaseInAnyState()
    {
        using var factory = new IntakeWebApplicationFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var link = services.GetRequiredService<ILinkIntake>();

        var triage = await CreateManualTriageAsync(services, "link-completed-triage");
        await SetTriageStateAsync(services, triage.CaseId, TriageState.Completed);
        var triageReceiptId = await TriageQueuesWebTests.StoreMinimalReceiptAsync(services, "link-to-triage.pdf");
        var triageScope = await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.Triage, triage.CaseId, 0, actor, "link-completed-triage-edit"),
            CancellationToken.None);
        await link.ExecuteAsync(
            new LinkIntakeRequest(
                triageReceiptId,
                triage.CaseId,
                (await GetReceiptAsync(services, triageReceiptId)).Version,
                0,
                triageScope.Token,
                actor,
                "link-completed-triage",
                "Staff confirmed this material belongs with the Triage."),
            CancellationToken.None);

        Assert.Equal(triage.CaseId, (await GetReceiptAsync(services, triageReceiptId)).CurrentCaseId);
        var linkedTriage = Assert.IsType<TriageDetail>(await services.GetRequiredService<ITriageQueries>()
            .GetAsync(triage.CaseId, CancellationToken.None));
        Assert.Equal(TriageState.Completed, linkedTriage.Record.State);
        Assert.Equal(1, linkedTriage.Record.Version);

        // A link posted at the version read before that one is refused as
        // changed, though its scope is live and its own.
        var staleReceiptId = await TriageQueuesWebTests.StoreMinimalReceiptAsync(services, "link-to-triage-stale.pdf");
        var staleReceipt = await GetReceiptAsync(services, staleReceiptId);
        var staleScope = await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.Triage, triage.CaseId, 1, actor, "link-stale-triage-edit"),
            CancellationToken.None);
        await Assert.ThrowsAsync<EditScopeVersionConflictException>(() => link.ExecuteAsync(
            new LinkIntakeRequest(
                staleReceiptId,
                triage.CaseId,
                staleReceipt.Version,
                0,
                staleScope.Token,
                actor,
                "link-stale-triage",
                "Staff confirmed this material belongs with the Triage."),
            CancellationToken.None));
        Assert.Null((await GetReceiptAsync(services, staleReceiptId)).CurrentCaseId);

        var inspection = await CreateManualInspectionAsync(services, "link-cancelled-case");
        await using (var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            await context.CaseWorkflows.Where(item => item.CaseId == inspection.CaseId)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    item => item.State, nameof(CaseLifecycleState.PrincipalCancelled)));
        }
        var workflow = Assert.IsType<CaseWorkflowRecord>(await services.GetRequiredService<ICaseWorkflowQueries>()
            .GetAsync(inspection.CaseId, CancellationToken.None));
        var caseLease = await services.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
            new ClaimCaseEditLeaseRequest(inspection.CaseId, workflow.Version, actor, "link-cancelled-case-lease"),
            CancellationToken.None);
        var caseReceiptId = await TriageQueuesWebTests.StoreMinimalReceiptAsync(services, "link-to-cancelled.pdf");
        await link.ExecuteAsync(
            new LinkIntakeRequest(
                caseReceiptId,
                inspection.CaseId,
                (await GetReceiptAsync(services, caseReceiptId)).Version,
                caseLease.Version,
                caseLease.Token,
                actor,
                "link-to-cancelled-case",
                "Staff confirmed this material belongs with the Case."),
            CancellationToken.None);

        Assert.Equal(inspection.CaseId, (await GetReceiptAsync(services, caseReceiptId)).CurrentCaseId);
        Assert.Equal(
            CaseLifecycleState.PrincipalCancelled,
            Assert.IsType<CaseWorkflowRecord>(await services.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(inspection.CaseId, CancellationToken.None)).State);
    }

    /// <summary>
    /// A staff link does not classify the message. A Triage Case and a closed
    /// Case stay as they are, and no query is opened.
    /// </summary>
    [Fact]
    public async Task AStaffLinkDoesNotClassifyTheMessageOrOpenAQuery()
    {
        using var factory = new IntakeWebApplicationFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var link = services.GetRequiredService<ILinkIntake>();

        var triage = await CreateManualTriageAsync(services, "classify-linked-triage");
        var triageReceiptId = await TriageQueuesWebTests.StoreMinimalReceiptAsync(
            services,
            "classify-to-triage.eml",
            sourceIdentity: new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N")));
        var triageScope = await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.Triage, triage.CaseId, 0, actor, "classify-linked-triage-edit"),
            CancellationToken.None);
        await link.ExecuteAsync(
            new LinkIntakeRequest(
                triageReceiptId,
                triage.CaseId,
                (await GetReceiptAsync(services, triageReceiptId)).Version,
                0,
                triageScope.Token,
                actor,
                "classify-linked-triage",
                "Staff confirmed this message belongs with the Triage."),
            CancellationToken.None);

        var inspection = await CreateManualInspectionAsync(services, "classify-cancelled-case");
        await using (var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            await context.CaseWorkflows.Where(item => item.CaseId == inspection.CaseId)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    item => item.State, nameof(CaseLifecycleState.PrincipalCancelled)));
        }
        var workflow = Assert.IsType<CaseWorkflowRecord>(await services.GetRequiredService<ICaseWorkflowQueries>()
            .GetAsync(inspection.CaseId, CancellationToken.None));
        var caseLease = await services.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
            new ClaimCaseEditLeaseRequest(inspection.CaseId, workflow.Version, actor, "classify-cancelled-case-lease"),
            CancellationToken.None);
        var caseReceiptId = await TriageQueuesWebTests.StoreMinimalReceiptAsync(
            services,
            "classify-to-cancelled.eml",
            sourceIdentity: new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N")));
        await link.ExecuteAsync(
            new LinkIntakeRequest(
                caseReceiptId,
                inspection.CaseId,
                (await GetReceiptAsync(services, caseReceiptId)).Version,
                caseLease.Version,
                caseLease.Token,
                actor,
                "classify-cancelled-case-link",
                "Staff confirmed this message belongs with the Case."),
            CancellationToken.None);

        foreach (var receiptId in new[] { triageReceiptId, caseReceiptId })
        {
            Assert.Null((await GetReceiptAsync(services, receiptId)).MailClassificationDecision);
        }

        await using var verify = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        Assert.Empty(await verify.CaseQueries
            .Where(item => item.IntakeReceiptId == triageReceiptId || item.IntakeReceiptId == caseReceiptId)
            .ToListAsync());
    }

    /// <summary>
    /// A Triage Case has no Edit step (plan 01): no Edit Triage, Take over or
    /// edit-session Cancel in any state, no heartbeat and no leaving beacon.
    /// The ribbon carries the Principal and the Case, and there is no Source
    /// panel.
    /// </summary>
    [Theory]
    [InlineData(TriageState.Open)]
    [InlineData(TriageState.AwaitingInformation)]
    [InlineData(TriageState.FindingRecorded)]
    [InlineData(TriageState.Completed)]
    [InlineData(TriageState.Cancelled)]
    public async Task TheTriagePageHasNoEditStepInAnyState(TriageState state)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, $"no-edit-step-{state}");
        await SetTriageStateAsync(factory.Services, triage.CaseId, state);

        var html = await GetHtmlAsync(client, $"/Cases/{triage.CaseId:D}");

        Assert.DoesNotContain("Edit Triage", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Take over", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=TriageEdit", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=TriageCancelEdit", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-edit-heartbeat", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-edit-scope-release", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"editLeaseToken\"", html, StringComparison.Ordinal);

        var ribbon = TriageRibbon(html);
        Assert.Contains(
            $"<span class=\"ribbon-label\">{Pegasus.Web.Presentation.OperatorLabels.Principal}</span><span class=\"ribbon-value\">QDOS</span>",
            ribbon,
            StringComparison.Ordinal);
        Assert.Contains("<span class=\"ribbon-label\">Case</span>", ribbon, StringComparison.Ordinal);
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.NoCase, ribbon, StringComparison.Ordinal);
        Assert.DoesNotContain("triage-source-title", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Source</h2>", html, StringComparison.Ordinal);
        Assert.Contains("data-triage-finding", html, StringComparison.Ordinal);
        // The page's actions are one Actions menu (v31); Await information,
        // Open message and the record bar are gone.
        Assert.DoesNotContain("await_information", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-triage-action=\"open-message\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("record-bar", html, StringComparison.Ordinal);
        var mutable = state is not (TriageState.Completed or TriageState.Cancelled);
        Assert.Equal(mutable, ribbon.Contains("data-dialog-open=\"triage-cancel-dialog\"", StringComparison.Ordinal));
        Assert.Equal(!mutable, ribbon.Contains("data-dialog-open=\"triage-reopen-dialog\"", StringComparison.Ordinal));
        Assert.Equal(
            state is TriageState.Open or TriageState.AwaitingInformation or TriageState.FindingRecorded,
            html.Contains("data-dialog=\"triage-finding-dialog\"", StringComparison.Ordinal));
    }

    /// <summary>
    /// Complete posts once, with no reason and no prior claim; Complete needs
    /// no response evidence. It writes its fixed history text and shows its
    /// own notice.
    /// </summary>
    [Fact]
    public async Task CompletePostsOnceWithNoReason()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var completing = await CreateManualTriageAsync(factory.Services, "one-post-complete");
        var antiforgery = AntiforgeryValue(await GetHtmlAsync(client, $"/Cases/{completing.CaseId:D}"));

        var recorded = await PostTriageActionAsync(
            client,
            completing.CaseId,
            antiforgery,
            0,
            "record_finding",
            ("reason", "Reviewed the request images."),
            ("roadworthiness", nameof(RoadworthinessFinding.Roadworthy)));
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.FindingRecorded, recorded, StringComparison.Ordinal);

        var completed = await PostTriageActionAsync(client, completing.CaseId, antiforgery, 1, "complete");
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Completed, completed, StringComparison.Ordinal);
        // A Triage staff created directly came by no e-mail: no reply to offer.
        Assert.DoesNotContain("data-triage-reply-link", completed, StringComparison.Ordinal);
        var completedDetail = await GetTriageAsync(factory.Services, completing.CaseId);
        Assert.Equal(TriageState.Completed, completedDetail.Record.State);
        Assert.Empty(completedDetail.ResponseEvidence);
        Assert.Equal("triage_state_completed", completedDetail.History[^1].EventType);
        Assert.Equal(CompleteTriage.Reason, completedDetail.History[^1].Reason);

        await AssertNoLiveScopeAsync(factory.Services, completing.CaseId);
    }

    /// <summary>
    /// Record finding with Complete Triage ticked records the finding and
    /// completes on the version it left, in one post (operator, 5 October
    /// 2026). The same post again replays both saves: nothing is recorded or
    /// completed twice.
    /// </summary>
    [Fact]
    public async Task RecordFindingWithCompleteTriageTickedCompletesInOnePost()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, "record-and-complete");
        var page = await GetHtmlAsync(client, $"/Cases/{triage.CaseId:D}");
        var dialog = FindingDialog(page);
        Assert.Contains($"<h2 id=\"triage-finding-dialog-title\" tabindex=\"-1\">{Pegasus.Web.Presentation.OperatorLabels.Triage.RecordFinding}</h2>", dialog, StringComparison.Ordinal);
        Assert.Contains("name=\"completeTriage\" value=\"true\"", dialog, StringComparison.Ordinal);
        // A Triage staff created directly came by no e-mail: no reply to tick.
        Assert.DoesNotContain("name=\"replyWithFinding\"", dialog, StringComparison.Ordinal);
        var antiforgery = AntiforgeryValue(page);
        var operationKey = Guid.NewGuid().ToString("N");
        (string, string)[] fields =
        [
            ("reason", "Reviewed the request images."),
            ("roadworthiness", nameof(RoadworthinessFinding.Roadworthy)),
            ("completeTriage", "true")
        ];

        var completed = await PostTriageActionAsync(client, triage.CaseId, antiforgery, 0, "record_finding", operationKey, fields);

        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Completed, completed, StringComparison.Ordinal);
        var detail = await GetTriageAsync(factory.Services, triage.CaseId);
        Assert.Equal(TriageState.Completed, detail.Record.State);
        Assert.Single(detail.Findings);
        Assert.Equal("triage_state_completed", detail.History[^1].EventType);
        var historyCount = detail.History.Count;

        _ = await PostTriageActionAsync(client, triage.CaseId, antiforgery, 0, "record_finding", operationKey, fields);
        var replayed = await GetTriageAsync(factory.Services, triage.CaseId);
        Assert.Equal(TriageState.Completed, replayed.Record.State);
        Assert.Single(replayed.Findings);
        Assert.Equal(historyCount, replayed.History.Count);
        await AssertNoLiveScopeAsync(factory.Services, triage.CaseId);
    }

    /// <summary>
    /// One Assign control with no prior claim: the roster lists the signed-in
    /// account first as "(you)" with nothing preselected, and Unassign posts
    /// from the same dialog with no reason.
    /// </summary>
    [Fact]
    public async Task AssignNeedsNoClaimAndListsTheSignedInAccountFirst()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, "assign-roster");
        // Sorts before the signed-in account by user name, so first place is
        // the page's ordering, not the roster's.
        var colleague = await CreateStaffAccountAsync(factory.Services, "aaron-engineer");

        var page = await GetHtmlAsync(client, $"/Cases/{triage.CaseId:D}");
        var ribbon = TriageRibbon(page);
        Assert.Contains("data-dialog-open=\"triage-assign-dialog\"", ribbon, StringComparison.Ordinal);
        Assert.Contains("<span>Assign</span>", ribbon, StringComparison.Ordinal);
        var options = AssigneeOptions(page);
        Assert.Equal(string.Empty, options[0].Value);
        Assert.Equal(DevelopmentOfflineIdentity.AdministratorId.ToString("D"), options[1].Value);
        Assert.Equal(
            Pegasus.Web.Presentation.OperatorLabels.Triage.You(DevelopmentOfflineIdentity.UserName),
            options[1].Text);
        Assert.Contains(options, option => option.Value == colleague.ToString("D") && option.Text == "aaron-engineer");
        Assert.DoesNotContain("selected", AssignDialog(page), StringComparison.Ordinal);
        // Nobody is assigned yet, so there is nothing to unassign.
        Assert.DoesNotContain("data-triage-unassign", page, StringComparison.Ordinal);

        var antiforgery = AntiforgeryValue(page);
        var assigned = await PostTriageActionAsync(
            client, triage.CaseId, antiforgery, 0, "assign", ("assigneeId", colleague.ToString("D")));
        Assert.Contains(
            Pegasus.Web.Presentation.OperatorLabels.Triage.AssignedTo("aaron-engineer"),
            assigned,
            StringComparison.Ordinal);
        Assert.Contains("<span>Reassign</span>", TriageRibbon(assigned), StringComparison.Ordinal);
        Assert.Contains("data-triage-unassign", assigned, StringComparison.Ordinal);
        Assert.Equal(colleague, (await GetTriageAsync(factory.Services, triage.CaseId)).Record.AssigneeId);

        var unassigned = await PostTriageActionAsync(client, triage.CaseId, antiforgery, 1, "unassign");
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Unassigned, unassigned, StringComparison.Ordinal);
        var detail = await GetTriageAsync(factory.Services, triage.CaseId);
        Assert.Null(detail.Record.AssigneeId);
        Assert.Equal("triage_unassigned", detail.History[^1].EventType);
        Assert.Equal(UnassignTriage.Reason, detail.History[^1].Reason);
        await AssertNoLiveScopeAsync(factory.Services, triage.CaseId);
    }

    /// <summary>
    /// An Automation session holding the Triage record refuses a staff save
    /// with the "is editing" wording; the page still renders and nothing
    /// changes.
    /// </summary>
    [Fact]
    public async Task AnAutomationSessionHoldingTheRecordRefusesAStaffAssign()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, "automation-holds-triage");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IEditScopeLeases>().ClaimAsync(
                new(EditScopeKind.Triage, triage.CaseId, 0, ActionActor.Automation("triage-test-client"), "automation-holds-triage-edit"),
                CancellationToken.None);
        }

        var antiforgery = AntiforgeryValue(await GetHtmlAsync(client, $"/Cases/{triage.CaseId:D}"));
        var refused = await PostTriageActionAsync(
            client,
            triage.CaseId,
            antiforgery,
            0,
            "assign",
            ("assigneeId", DevelopmentOfflineIdentity.AdministratorId.ToString("D")));

        Assert.Contains("AI is editing this Triage record.", refused, StringComparison.Ordinal);
        Assert.Contains("class=\"record triage-record\"", refused, StringComparison.Ordinal);
        var detail = await GetTriageAsync(factory.Services, triage.CaseId);
        Assert.Null(detail.Record.AssigneeId);
        Assert.Equal(0, detail.Record.Version);
    }

    /// <summary>
    /// A repeated post — a double click, or a reload that re-posts — is a
    /// replay of its operation key, not a refusal: the second post gets the
    /// completed record and its notice, and nothing is written twice. A
    /// genuinely stale post is still refused as changed.
    /// </summary>
    [Fact]
    public async Task ARepeatedCompleteIsReplayedNotRefused()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, "repeat-complete");
        var antiforgery = AntiforgeryValue(await GetHtmlAsync(client, $"/Cases/{triage.CaseId:D}"));
        _ = await PostTriageActionAsync(
            client,
            triage.CaseId,
            antiforgery,
            0,
            "record_finding",
            ("reason", "Reviewed the request images."),
            ("roadworthiness", nameof(RoadworthinessFinding.Roadworthy)));
        var operationKey = Guid.NewGuid().ToString("N");

        var first = await PostTriageActionAsync(client, triage.CaseId, antiforgery, 1, "complete", operationKey);
        var second = await PostTriageActionAsync(client, triage.CaseId, antiforgery, 1, "complete", operationKey);

        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Completed, first, StringComparison.Ordinal);
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Completed, second, StringComparison.Ordinal);
        Assert.DoesNotContain(Pegasus.Web.Presentation.OperatorLabels.Triage.Changed, second, StringComparison.Ordinal);
        var detail = await GetTriageAsync(factory.Services, triage.CaseId);
        Assert.Equal(TriageState.Completed, detail.Record.State);
        Assert.Equal(2, detail.Record.Version);
        Assert.Single(detail.History, entry => entry.EventType == "triage_state_completed");
        await AssertNoLiveScopeAsync(factory.Services, triage.CaseId);

        // A different post at the old version is not a repeat: the store's
        // version check refuses it as changed, and nothing is written.
        var stale = await PostTriageActionAsync(client, triage.CaseId, antiforgery, 1, "reopen", ("reason", "Stale reopen"));
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Changed, stale, StringComparison.Ordinal);
        Assert.Equal(2, (await GetTriageAsync(factory.Services, triage.CaseId)).Record.Version);
        await AssertNoLiveScopeAsync(factory.Services, triage.CaseId);

        // A colleague's Complete from a page opened before the first one
        // landed: Core would say the state does not permit it, a sentence
        // about a state this operator never saw. They are told it changed.
        var late = await PostTriageActionAsync(
            client, triage.CaseId, antiforgery, 1, "complete", Guid.NewGuid().ToString("N"));
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Changed, late, StringComparison.Ordinal);
        Assert.DoesNotContain("only after a finding is recorded", late, StringComparison.Ordinal);
        Assert.Equal(2, (await GetTriageAsync(factory.Services, triage.CaseId)).Record.Version);
        await AssertNoLiveScopeAsync(factory.Services, triage.CaseId);
    }

    /// <summary>
    /// On a Completed Triage the finding reads its recorded values, Record
    /// finding is gone, and Record correction opens the same fields in a
    /// dialog; the correction supersedes the finding and returns the Triage
    /// to Finding recorded.
    /// </summary>
    [Fact]
    public async Task ACompletedTriageShowsTheFindingAndOffersRecordCorrection()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triage = await CreateManualTriageAsync(factory.Services, "completed-correction");
        var antiforgery = AntiforgeryValue(await GetHtmlAsync(client, $"/Cases/{triage.CaseId:D}"));
        _ = await PostTriageActionAsync(
            client,
            triage.CaseId,
            antiforgery,
            0,
            "record_finding",
            ("reason", "Reviewed the request images."),
            ("roadworthiness", nameof(RoadworthinessFinding.Roadworthy)),
            ("assessment", nameof(AssessmentFinding.Repairable)));
        var finding = Assert.Single((await GetTriageAsync(factory.Services, triage.CaseId)).Findings);
        var completed = await PostTriageActionAsync(client, triage.CaseId, antiforgery, 1, "complete");

        var readOut = FindingReadOut(completed);
        Assert.Contains(">Roadworthy</dd>", readOut, StringComparison.Ordinal);
        Assert.Contains(">Repairable</dd>", readOut, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog=\"triage-finding-dialog\"", completed, StringComparison.Ordinal);
        Assert.Contains("data-dialog-open=\"triage-correction-dialog\"", TriageRibbon(completed), StringComparison.Ordinal);
        var dialog = CorrectionDialog(completed);
        Assert.Contains("data-triage-determinations", dialog, StringComparison.Ordinal);
        Assert.Contains("value=\"supersede_finding\"", dialog, StringComparison.Ordinal);
        Assert.Contains($"name=\"supersedesFindingId\" value=\"{finding.Id:D}\"", dialog, StringComparison.Ordinal);
        Assert.Contains("value=\"Roadworthy\" selected=\"selected\"", dialog, StringComparison.Ordinal);
        Assert.Contains("value=\"Repairable\" selected=\"selected\"", dialog, StringComparison.Ordinal);

        var corrected = await PostTriageActionAsync(
            client,
            triage.CaseId,
            antiforgery,
            2,
            "supersede_finding",
            ("reason", "Further images show the damage."),
            ("roadworthiness", nameof(RoadworthinessFinding.Unroadworthy)),
            ("assessment", nameof(AssessmentFinding.TotalLoss)),
            ("supersedesFindingId", finding.Id.ToString("D")));
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.FindingRecorded, corrected, StringComparison.Ordinal);
        var detail = await GetTriageAsync(factory.Services, triage.CaseId);
        Assert.Equal(TriageState.FindingRecorded, detail.Record.State);
        Assert.Equal(finding.Id, detail.Findings.Single(item => item.SupersedesFindingId is not null).SupersedesFindingId);
        await AssertNoLiveScopeAsync(factory.Services, triage.CaseId);
    }

    private static CreateManualCaseRequest ManualTriageRequest(string operationKey, string registration) => new(
        ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
        operationKey,
        "QDOS",
        CaseType.Triage,
        new(VehicleRegistration: registration));

    private static async Task<CaseIdentity> CreateManualTriageAsync(IServiceProvider services, string operationKey)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            ManualTriageRequest(operationKey, "AB12CDE"),
            CancellationToken.None);
    }

    private static async Task<CaseIdentity> CreateManualInspectionAsync(IServiceProvider services, string operationKey)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(
                ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                operationKey,
                "QDOS",
                CaseType.Inspection,
                new(ClaimantName: "Jane Doe", ClaimNumber: "C-1", VehicleRegistration: "XY12ZZZ")),
            CancellationToken.None);
    }

    /// <summary>
    /// Completion needs a recorded finding; the state is what the page and
    /// the link rule read, so the fixture sets it directly.
    /// </summary>
    private static async Task SetTriageStateAsync(IServiceProvider services, Guid caseId, TriageState state)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var code = EfTriageStore.ToCode(state);
        await context.Triage.Where(item => item.CaseId == caseId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, code));
    }

    /// <summary>The Principal's organisation note, as Contacts edit stores it.</summary>
    private static async Task SetPrincipalNoteAsync(IServiceProvider services, string principalCode, string? note)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var organizationId = await context.Principals
            .Where(item => item.Code == principalCode)
            .Select(item => item.OrganizationId)
            .SingleAsync();
        await context.Organizations.Where(item => item.Id == organizationId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.NotesOnEveryCase, note));
    }

    private static async Task<Guid> CustodyWorkIdAsync(IServiceProvider services, Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        return await context.ExternalWorkItems
            .Where(item => item.CaseId == caseId && item.Kind == ExternalWorkKinds.CreateCaseCustody)
            .Select(item => item.Id)
            .SingleAsync();
    }

    /// <summary>The Triage Case page's Files section, from its head to its end.</summary>
    private static string FilesSection(string html)
    {
        var start = html.IndexOf("id=\"section-files\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Files section is not rendered.");
        var end = html.IndexOf("</section>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The Files section is not closed.");
        return html[start..end];
    }

    /// <summary>One row of the Triage Case's Documents tab, up to the next row or the Correspondence tab.</summary>
    private static string TriageDocumentRow(string html, Guid occurrenceId)
    {
        var marker = html.IndexOf($"data-document-row=\"{occurrenceId:D}\"", StringComparison.Ordinal);
        Assert.True(marker >= 0, "The document row is not rendered.");
        var end = html.IndexOf("data-document-row=", marker + 1, StringComparison.Ordinal);
        if (end < 0)
        {
            end = html.IndexOf("id=\"triage-files-correspondence\"", marker, StringComparison.Ordinal);
        }
        Assert.True(end > marker, "The document row is not closed.");
        return html[marker..end];
    }

    private static async Task<IntakeReceipt> GetReceiptAsync(IServiceProvider services, Guid receiptId)
    {
        await using var scope = services.CreateAsyncScope();
        return Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None));
    }

    /// <summary>One Triage page action, posted once as the page posts it.</summary>
    private static Task<string> PostTriageActionAsync(
        HttpClient client,
        Guid triageCaseId,
        string antiforgery,
        long expectedVersion,
        string actionName,
        params (string Name, string Value)[] fields) =>
        PostTriageActionAsync(client, triageCaseId, antiforgery, expectedVersion, actionName, Guid.NewGuid().ToString("N"), fields);

    /// <summary>The same action under a chosen operation key, so a post can be repeated.</summary>
    private static async Task<string> PostTriageActionAsync(
        HttpClient client,
        Guid triageCaseId,
        string antiforgery,
        long expectedVersion,
        string actionName,
        string operationKey,
        params (string Name, string Value)[] fields)
    {
        using var response = await client.PostAsync(
            $"/Cases/{triageCaseId:D}?handler=TriageAction",
            Form(
                antiforgery,
                [
                    ("expectedVersion", expectedVersion.ToString(CultureInfo.InvariantCulture)),
                    ("operationKey", operationKey),
                    ("actionName", actionName),
                    .. fields
                ]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<TriageDetail> GetTriageAsync(IServiceProvider services, Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        return Assert.IsType<TriageDetail>(await scope.ServiceProvider.GetRequiredService<ITriageQueries>()
            .GetAsync(caseId, CancellationToken.None));
    }

    /// <summary>Every save ends its own hold, so nothing is left holding the record.</summary>
    private static async Task AssertNoLiveScopeAsync(IServiceProvider services, Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        Assert.Null(await scope.ServiceProvider.GetRequiredService<IEditScopeLeases>().GetActiveAsync(
            EditScopeKind.Triage,
            caseId,
            ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
            CancellationToken.None));
    }

    private static async Task<Guid> CreateStaffAccountAsync(IServiceProvider services, string userName)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var user = new PegasusIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            IsEnabled = true,
            MustChangePassword = false
        };
        Assert.True((await users.CreateAsync(user)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, StaffRole.Engineer.ToString())).Succeeded);
        return user.Id;
    }

    /// <summary>The Triage ribbon, from its facts to the end of its Actions menu.</summary>
    private static string TriageRibbon(string html)
    {
        var start = html.IndexOf("class=\"ribbon triage-ribbon\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Triage ribbon is not rendered.");
        var end = html.IndexOf("class=\"triage-tabrow\"", start, StringComparison.Ordinal);
        Assert.True(end > start, "The Triage ribbon has no tab row after it.");
        return html[start..end];
    }

    /// <summary>The finding the tab row reads out.</summary>
    private static string FindingReadOut(string html)
    {
        var start = html.IndexOf("data-triage-finding", StringComparison.Ordinal);
        Assert.True(start >= 0, "The finding is not rendered.");
        var end = html.IndexOf("</dl>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    private static string FindingDialog(string html)
    {
        var start = html.IndexOf("data-dialog=\"triage-finding-dialog\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Record finding dialog is not rendered.");
        var end = html.IndexOf("</section>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    private static string CorrectionDialog(string html)
    {
        var start = html.IndexOf("data-dialog=\"triage-correction-dialog\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Record correction dialog is not rendered.");
        var end = html.IndexOf("</section>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    private static string AssignDialog(string html)
    {
        var start = html.IndexOf("data-dialog=\"triage-assign-dialog\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Assign dialog is not rendered.");
        var end = html.IndexOf("</section>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    private static (string Value, string Text)[] AssigneeOptions(string html) =>
    [
        .. AssigneeOptionRegex().Matches(AssignDialog(html))
            .Select(match => (
                match.Groups["value"].Value,
                System.Net.WebUtility.HtmlDecode(match.Groups["text"].Value).Trim()))
    ];

    [System.Text.RegularExpressions.GeneratedRegex(
        "<option value=\"(?<value>[^\"]*)\"[^>]*>(?<text>[^<]*)</option>",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex AssigneeOptionRegex();

    private static FormUrlEncodedContent ExpectedVersionForm(string antiforgeryToken, long expectedVersion) => new(
    [
        KeyValuePair.Create("__RequestVerificationToken", antiforgeryToken),
        KeyValuePair.Create("expectedVersion", expectedVersion.ToString(CultureInfo.InvariantCulture))
    ]);

    private sealed class NoEstablishedPrincipal : ITriagePrincipalGate
    {
        public Task<Guid?> GetEstablishedPrincipalIdAsync(Guid receiptId, CancellationToken cancellationToken) =>
            Task.FromResult<Guid?>(null);

        public Task<bool> ThreadHoldsCaseOrTriageAsync(Guid receiptId, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    /// <summary>The real Triage read, with the Case documents a test files on it.</summary>
    private sealed class TriageWithDocuments(
        IGetTriage inner,
        IReadOnlyList<Pegasus.Core.Documents.CaseDocument> documents) : IGetTriage
    {
        public async Task<TriageDetail?> ExecuteAsync(
            GetTriageQuery query,
            CancellationToken cancellationToken = default) =>
            await inner.ExecuteAsync(query, cancellationToken) is { } detail
                ? detail with { Documents = documents }
                : null;
    }

    private sealed class FailingCaseCustody : ICaseCustody
    {
        private static HttpRequestException Failure() => new("Fixture adapter failure.");

        public Task<CaseCustodyRoot> CreateCaseRootAsync(
            Guid caseId, string caseReference, string creationOwnerToken, string operationKey,
            CancellationToken cancellationToken) => throw Failure();

        public Task<CaseCustodyRoot> GetExistingCaseRootAsync(
            Guid caseId,
            string caseReference,
            CancellationToken cancellationToken) => throw Failure();

        public Task<CustodyDocumentVersion> RetainAcceptedIntakeSourceAsync(
            CaseCustodyRoot root, IntakeSourceCustodyReference source, string operationKey,
            CancellationToken cancellationToken) => throw Failure();

        public Task<string> CreateAuditReferenceFolderAsync(
            CaseCustodyRoot root, string auditReference, string creationOwnerToken, string operationKey,
            CancellationToken cancellationToken) => throw Failure();
    }
}
