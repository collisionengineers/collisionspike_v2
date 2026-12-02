using Azure.Storage.Blobs;
using Azure.Core;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Pegasus.Core.Custody;
using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;
using Pegasus.Core.CaseExport;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.ReleaseNotes;
using Pegasus.Core.Reports;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Assessment;
using Pegasus.Infrastructure.Intake;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Email;
using Pegasus.Infrastructure.Glass;
using Pegasus.Infrastructure.Vehicle;
using Pegasus.Web;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Production runtime profile must compose the real durable-storage services,
/// not the unavailable fallbacks. These are registration assertions only — no Box,
/// Graph, or Azure call is made, and a composed service is not a deployed feature.
/// </summary>
public sealed class ProductionCompositionTests
{
    private static readonly string[] DocumentReadTelemetryPhases =
    [
        "document.preview",
        "document.thumbnail.render.gate",
        "document.rendition.open",
        "web.case.resource",
        "web.case.result",
        "web.workcentre.resource",
        "web.workcentre.result",
        "web.workcentre.main",
        "web.workcentre.refresh.resource",
        "web.workcentre.refresh.result",
        "web.workcentre.refresh.main",
        "web.case.frame",
        "web.case.workspace",
        "web.case.direct-sections",
        "web.case.engineer-sections",
        "web.case.extras",
        "web.case.commit",
        "web.case.section.resource",
        "web.case.section.result",
        "web.auth.validation",
        "web.shell.notifications",
        "report.renderer.initialize",
        "web.workcentre.attention",
        "web.workcentre.newcases",
        "web.workcentre.systemactions",
        "web.workcentre.aijobs",
        "web.workcentre.activity",
        "report.photos.prepare",
        "report.pdf.generate",
        "db.connection.open"
    ];

    [Fact]
    public async Task DevelopmentOfflineComposesFailClosedStaffMailWithoutMailTransport()
    {
        using var factory = new IntakeWebApplicationFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var reportSender = services.GetRequiredService<IStaffReportSend>();
        var mailSender = services.GetRequiredService<IStaffMailSend>();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var generationId = Guid.NewGuid();
        var attachments = Array.Empty<StaffMailAttachment>();
        var command = new StaffReportSendCommand(
            new StaffMailSendCommand(
                actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport, generationId, 1,
                StaffMailComposeMode.New, null, [new("operator@example.test", null)], [],
                "Case report", "Body", attachments, "offline-report-send"),
            new ReportSendReadinessRequest(
                actor, Guid.NewGuid(), generationId, 1, attachments));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => reportSender.SendAsync(command, CancellationToken.None));

        Assert.Equal(
            "Staff mail delivery is unavailable in the DevelopmentOffline runtime profile.",
            error.Message);
        var mailError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => mailSender.SendAsync(command.Mail, CancellationToken.None));
        Assert.Equal(error.Message, mailError.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => mailSender.GetAsync(actor, Guid.NewGuid(), new CancellationToken(canceled: true)));
        Assert.Null(services.GetService<IStaffMailTransport>());
        Assert.Null(services.GetService<GraphMailClient>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExternalHttpClientsKeepIndependentTimeoutsAndHeaders(bool boxFirst)
    {
        var services = NewServices();
        if (boxFirst) services.AddProductionBoxCustody(_ => BoxOptions());
        services.AddProductionApprovedMailboxResolver("https://graph.microsoft.com/v1.0/");
        if (!boxFirst) services.AddProductionBoxCustody(_ => BoxOptions());
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var box = factory.CreateClient(nameof(BoxContentClient));
        using var graph = factory.CreateClient(nameof(GraphMailClient));

        Assert.Equal(BoxJwtAuthorizationHeaderProvider.RequestTimeout, box.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(100), graph.Timeout);
        box.DefaultRequestHeaders.Add("X-Composition-Only", "box");
        box.Timeout = TimeSpan.FromSeconds(1);
        Assert.False(graph.DefaultRequestHeaders.Contains("X-Composition-Only"));
        Assert.Equal(TimeSpan.FromSeconds(100), graph.Timeout);
    }

    // The Box and Graph clients are created once inside singletons, so the factory never
    // rotates their handlers. Their own connection pool has to expire connections, or a DNS
    // change is never seen until the process restarts. Both Graph registrations are checked:
    // the Web host's resolver and the Worker's adapters.
    [Fact]
    public void BoxAndGraphClientsPoolConnectionsForTenMinutes()
    {
        var web = NewServices();
        web.AddProductionBoxCustody(_ => BoxOptions());
        web.AddProductionApprovedMailboxResolver("https://graph.microsoft.com/v1.0/");
        AssertPoolsConnectionsForTenMinutes(web, nameof(BoxContentClient));
        AssertPoolsConnectionsForTenMinutes(web, nameof(GraphMailClient));

        var worker = NewServices();
        worker.AddProductionExternalAdapters(
            GraphApprovedMailboxOptions.Create("https://graph.microsoft.com/v1.0/"),
            new DvlaDvsaProductionOptions(
                new Uri("https://driver-vehicle-licensing.api.gov.uk/"),
                "dvla-key",
                new Uri("https://history.mot.api.gov.uk/"),
                new Uri("https://login.microsoftonline.com/tenant/oauth2/v2.0/token"),
                "dvsa-client",
                "dvsa-secret",
                "dvsa-key",
                "scope"));
        AssertPoolsConnectionsForTenMinutes(worker, nameof(GraphMailClient));
    }

    private static void AssertPoolsConnectionsForTenMinutes(ServiceCollection services, string clientName)
    {
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(clientName);
        var builder = provider.GetRequiredService<HttpMessageHandlerBuilder>();
        foreach (var action in options.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        using var handler = Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
        Assert.Equal(TimeSpan.FromMinutes(10), handler.PooledConnectionLifetime);
    }

    [Fact]
    public void CasePageAndCanonicalImportResolveTheirEstimateParsersAndGlassSessions()
    {
        using var provider = BuildProduction();
        using var scope = provider.CreateScope();
        var parsers = provider.GetServices<IEstimateDocumentParser>().ToArray();

        Assert.Equal(3, parsers.Length);
        Assert.IsType<PdfEstimateDocumentParser>(provider.GetRequiredService<IEstimateDocumentParser>());
        Assert.Same(provider.GetRequiredService<JsonEstimateParser>(), Assert.Single(parsers.OfType<JsonEstimateParser>()));
        Assert.Single(parsers.OfType<GlassEstimateXmlParser>());
        Assert.Single(parsers.OfType<PdfEstimateDocumentParser>());
        Assert.Single(parsers, parser => parser.CanParse("estimate.pdf", "application/pdf"));
        Assert.IsType<ImportRawEstimate>(scope.ServiceProvider.GetRequiredService<IImportRawEstimate>());
        Assert.IsType<EfGlassRepairEstimateSessionStore>(
            scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionStore>());
    }

    [Fact]
    public void GlassGatewayUsesValidatedConfigurationScopedStoreAndInertNamedHandler()
    {
        using var provider = BuildGlassProduction(GlassConfiguration());
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;

        Assert.IsType<GlassRepairEstimateGateway>(
            services.GetRequiredService<IGlassRepairEstimateGateway>());
        var store = services.GetRequiredService<IGlassRepairEstimateSessionStore>();
        Assert.Same(store, services.GetRequiredService<IGlassRepairEstimateSessionReader>());

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(GlassRepairEstimateOptions.HttpClientName);
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }
        var primary = Assert.IsType<HttpClientHandler>(handler);
        Assert.False(primary.AllowAutoRedirect);
        Assert.False(primary.UseCookies);
        using var client = provider.GetRequiredService<IHttpClientFactory>()
            .CreateClient(GlassRepairEstimateOptions.HttpClientName);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
    }

    [Fact]
    public void GlassGatewayRefusesMissingRequiredConfigurationByKeyAtHostBuild()
    {
        var configuration = GlassConfiguration();
        configuration.Remove("Glass:RepairProfileId");

        // Nothing in Glass:* is a secret, so the options are a value read at
        // composition: a missing key stops the host, not an Engineer's Launch.
        var error = Assert.Throws<InvalidOperationException>(
            () => BuildGlassProduction(configuration));

        Assert.Contains("Glass:RepairProfileId", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AHostWithoutGlassComposesTheUnavailableGatewayAndSaysSo()
    {
        var services = NewServices();
        services.AddDataProtection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddPegasusInfrastructure(
            ConfigureDatabase,
            documentStorage: registrations => registrations.AddProductionDocumentStorage(
                static _ => new BlobContainerClient(
                    new Uri("https://pegasuscomposition.blob.core.windows.net/transient-intake")),
                static _ => false,
                static _ => BoxOptions()));
        services.AddUnavailableGlassRepairEstimates();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.Same(
            GlassRepairEstimateAvailability.Unavailable,
            scope.ServiceProvider.GetRequiredService<GlassRepairEstimateAvailability>());
        Assert.IsType<UnavailableGlassRepairEstimateGateway>(
            scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateGateway>());
        // The Case record still reads the sessions it holds.
        Assert.IsType<EfGlassRepairEstimateSessionStore>(
            scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionReader>());
    }

    /// <summary>
    /// Glass's is a connected guide source only where a host composes it, and
    /// composing or resolving it reads no login: the login is read from the
    /// database on each valuation, so a login not set never stops a
    /// Case page. The composition-only database does not exist, so a read at
    /// resolution would fail this test.
    /// </summary>
    [Fact]
    public void GlassValuationIsConnectedOnlyWhereComposedAndReadsItsLoginOnlyWhenValuing()
    {
        using var bare = BuildGlassProduction(
            GlassConfiguration(),
            services =>
            {
                services.AddScoped<IScheduleGuideValuationReport, NothingScheduled>();
                services.AddScoped<IFetchGuideValuation, FetchGuideValuation>();
            });
        using (var scope = bare.CreateScope())
        {
            Assert.False(scope.ServiceProvider.GetRequiredService<IFetchGuideValuation>()
                .IsConnected(ValuationSource.Glasses));
        }

        using var connected = BuildGlassProduction(GlassConfiguration(), services =>
        {
            services.AddScoped<IScheduleGuideValuationReport, NothingScheduled>();
            services.AddScoped<IFetchGuideValuation, FetchGuideValuation>();
            services.AddGlassGuideValuation();
        });
        using var connectedScope = connected.CreateScope();
        var fetch = connectedScope.ServiceProvider.GetRequiredService<IFetchGuideValuation>();

        Assert.True(fetch.IsConnected(ValuationSource.Glasses));
        Assert.False(fetch.IsConnected(ValuationSource.Brego));
        Assert.IsType<GlassGuideValuationProvider>(
            Assert.Single(connectedScope.ServiceProvider.GetServices<IGuideValuationProvider>()));
    }

    private sealed class NothingScheduled : IScheduleGuideValuationReport
    {
        public Task ScheduleAsync(FileGuideValuationReportRequest request, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private const string BoxConfigJson = """
    {
      "boxAppSettings": {
        "clientID": "client-id",
        "appAuth": {
          "publicKeyID": "key-id",
          "privateKey": "private-key",
          "passphrase": "passphrase"
        }
      },
      "enterpriseID": "enterprise-id"
    }
    """;

    /// <summary>
    /// The Box token is renewed in the background wherever production Box
    /// custody is composed, and nowhere else. Web and the Worker both compose
    /// it through <c>AddProductionDocumentStorage</c>.
    /// </summary>
    [Fact]
    public void ProductionComposesTheBoxTokenRenewalAndTheOfflineProfileDoesNot()
    {
        var services = NewServices();
        services.AddPegasusInfrastructure(
            ConfigureDatabase,
            documentStorage: registrations => registrations.AddProductionDocumentStorage(
                static _ => new BlobContainerClient(
                    new Uri("https://pegasuscomposition.blob.core.windows.net/transient-intake")),
                static _ => false,
                static _ => BoxOptions()));

        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(BoxTokenRenewalService));

        using var offline = new IntakeWebApplicationFactory();
        Assert.DoesNotContain(
            offline.Services.GetServices<IHostedService>(),
            service => service is BoxTokenRenewalService);
    }

    [Fact]
    public void ProductionProfileComposesBoxCustodyAndDocumentContent()
    {
        using var provider = BuildProduction();
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;

        Assert.IsType<BoxCaseCustody>(services.GetRequiredService<ICaseCustody>());
        Assert.IsType<BoxDocumentContentStore>(services.GetRequiredService<IDocumentContentStore>());
        Assert.IsType<AzureBlobIntakeArtifactStore>(services.GetRequiredService<IIntakeArtifactStore>());
        Assert.IsType<AzureBlobIntakeArtifactStore>(
            services.GetRequiredService<IIntakeQuarantineArtifactStore>());
        // The store that serves a read is the one that publishes what is filed.
        Assert.Same(
            services.GetRequiredService<IReadLogicalDocumentVersion>(),
            services.GetRequiredService<IDocumentContentCachePublisher>());
    }

    /// <summary>
    /// Production views a Word document as Box's PDF representation, kept in
    /// the content cache; a profile without Box custody and that cache has no
    /// rendering, so a Word document there stays a download.
    /// </summary>
    [Fact]
    public void ProductionRendersWordDocumentsThroughTheCachedBoxRepresentationAndOfflineDoesNot()
    {
        using var provider = BuildProduction();
        using var scope = provider.CreateScope();

        Assert.IsType<CaseDocumentPdfRenditionReader>(
            scope.ServiceProvider.GetRequiredService<IRenderDocumentAsPdf>());

        using var offline = new IntakeWebApplicationFactory();
        using var offlineScope = offline.Services.CreateScope();
        Assert.IsType<NoDocumentPdfRenderer>(
            offlineScope.ServiceProvider.GetRequiredService<IRenderDocumentAsPdf>());
    }

    [Fact]
    public void ProductionProfileComposesTheStaffDocumentAndExportSurface()
    {
        using var provider = BuildProduction();
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;

        Assert.NotNull(services.GetRequiredService<IAddCaseDocument>());
        Assert.NotNull(services.GetRequiredService<ISnapshotCaseVideo>());
        Assert.NotNull(services.GetRequiredService<IDownloadCaseDocument>());
        Assert.NotNull(services.GetRequiredService<ILogicallyRemoveDocument>());
        Assert.IsType<SetDocumentType>(services.GetRequiredService<ISetDocumentType>());
        Assert.NotNull(services.GetRequiredService<ITagCaseImage>());
        Assert.NotNull(services.GetRequiredService<IUntagCaseImage>());
        Assert.NotNull(services.GetRequiredService<ICreateImageTag>());
        Assert.NotNull(services.GetRequiredService<IReadImageTagVocabulary>());
        Assert.NotNull(services.GetRequiredService<IExportCaseBundle>());
        Assert.NotNull(services.GetRequiredService<IProcessQueuedCustody>());
    }

    [Fact]
    public void ProductionCustodyAndExportPortsResolveOnlyApprovedAdaptersAndCoreUseCases()
    {
        using var provider = BuildProduction();
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;

        Assert.IsType<BoxCaseCustody>(services.GetRequiredService<ICaseCustody>());
        Assert.IsType<BoxDocumentContentStore>(services.GetRequiredService<IDocumentContentStore>());
        Assert.IsType<RetryCaseCustody>(services.GetRequiredService<IRetryCaseCustody>());
        Assert.IsType<EfCaseExportStore>(services.GetRequiredService<IExportCaseBundle>());
    }

    [Fact]
    public void ProductionProfileComposesExactlyOneCustodyAndContentImplementation()
    {
        using var provider = BuildProduction();

        Assert.Single(provider.GetServices<ICaseCustody>());
        Assert.Single(provider.GetServices<IDocumentContentStore>());
        Assert.Single(provider.GetServices<IIntakeArtifactStore>());
    }

    [Fact]
    public void ProductionProfileSharesOperationsSnapshotWithAttentionRows()
    {
        using var provider = BuildProduction();
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;

        var snapshot = services.GetRequiredService<GetOperationsSnapshot>();

        Assert.Same(snapshot, services.GetRequiredService<IGetOperationsSnapshot>());
        Assert.Single(services.GetServices<IGetOperationsSnapshot>());
    }

    [Fact]
    public void ProductionProfileDrivesTriageFromTheAcceptedRouteClassification()
    {
        // Automatic Triage matching was pinned inactive while its predicates
        // were unaccepted. They are now accepted, and they live where docs/product/intake.md
        // and docs/architecture.md put them: the route's own classification policy. This
        // test keeps the same protection pointed at the real mechanism — one
        // named, versioned owner, activated deliberately and not as a side
        // effect of composition.
        using var provider = BuildProduction();

        var classifiers = provider.GetServices<IMailClassificationPolicy>().ToArray();
        Assert.Equal(provider.GetServices<IInstructionExtractionPolicy>().Select(policy => policy.PrincipalCode).Order(),
            classifiers.Select(policy => policy.PrincipalCode).Order());
        var classification = Assert.Single(classifiers, policy => policy.PrincipalCode == "QDOS");
        Assert.IsType<PrincipalMailClassificationPolicy>(classification);
        Assert.Equal(PrincipalMailClassificationPolicy.Key, classification.PolicyKey);
        Assert.Equal(PrincipalMailClassificationPolicy.Version, classification.PolicyVersion);
        Assert.Equal(classifiers.Select(policy => policy.PrincipalCode).Order(),
            provider.GetServices<IPrincipalCaseMatchPolicy>().Select(policy => policy.PrincipalCode).Order());
    }

    [Fact]
    public void ProductionProfileComposesAllInstructionProfilesAndTheIntakeProcessor()
    {
        using var provider = BuildProduction();
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;

        var policies = services.GetServices<IInstructionExtractionPolicy>().ToArray();
        Assert.Equal(PrincipalMailRoutePolicy.AcceptedIdentities.Count, policies.Length);
        Assert.Equal(
            policies.Length,
            policies.Select(policy => policy.PrincipalCode).Distinct(StringComparer.Ordinal).Count());
        Assert.All(policies, policy => Assert.IsAssignableFrom<IInstructionDocumentProfile>(policy));

        var qdos = services.GetRequiredService<QdosInstructionExtractionPolicy>();
        Assert.Same(qdos, Assert.Single(policies, policy => policy is QdosInstructionExtractionPolicy));

        Assert.NotNull(services.GetRequiredService<ProcessIntake>());
        Assert.NotNull(services.GetRequiredService<InstructionExtractionPolicySelector>());
        var analysis = services.GetRequiredService<AnalyzeRetainedInstruction>();
        Assert.Same(analysis, services.GetRequiredService<IAnalyzeRetainedInstruction>());
    }

    [Fact]
    public void ProductionProfileComposesIncomingArtifactRetention()
    {
        var services = NewServices();
        services.AddPegasusInfrastructure(
            ConfigureDatabase,
            documentStorage: registrations => registrations.AddProductionDocumentStorage(
                static _ => new BlobContainerClient(
                    new Uri("https://pegasuscomposition.blob.core.windows.net/transient-intake")),
                static _ => false,
                static _ => BoxOptions()));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<EfIncomingArtifactRetentionStore>(
            scope.ServiceProvider.GetRequiredService<IIncomingArtifactRetentionStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<RetainIncomingArtifact>());
        Assert.IsType<BoxDocumentContentStore>(
            scope.ServiceProvider.GetRequiredService<IDocumentContentStore>());
    }

    [Fact]
    public void ProductionWebComposesSecretPathUrlSanitizationAndTheGuideValuationSources()
    {
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>
            {
                ["APPLICATIONINSIGHTS_CONNECTION_STRING"] =
                    "InstrumentationKey=00000000-0000-0000-0000-000000000000"
            });

        Assert.Contains(
            factory.Services.GetServices<ITelemetryInitializer>(),
            initializer => initializer is SecretPathTelemetryInitializer);
        // The same host connects Glass's, Cazana, Brego
        // and CAP through Experian as guide
        // valuation sources, one provider each.
        Assert.Equal(
            [ValuationSource.Glasses, ValuationSource.Cazana, ValuationSource.Brego, ValuationSource.Cap],
            factory.Services.GetServices<IGuideValuationProvider>().Select(provider => provider.Source));
        // It connects Experian as the vehicle history check.
        Assert.IsType<Pegasus.Infrastructure.Experian.ExperianVehicleHistoryProvider>(
            Assert.Single(factory.Services.GetServices<Pegasus.Core.Vehicle.IVehicleHistoryCheckProvider>()));
    }

    [Fact]
    public void ProductionWebTelemetryCollectsNoEventCounters()
    {
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>
            {
                ["APPLICATIONINSIGHTS_CONNECTION_STRING"] =
                    "InstrumentationKey=00000000-0000-0000-0000-000000000000"
            });

        // The module is configured when the telemetry configuration is built.
        // Metrics are never sampled, so a counter would be an unsampled row
        // every collection interval; the stock module asks for none.
        _ = factory.Services.GetRequiredService<TelemetryConfiguration>();
        var module = factory.Services.GetServices<ITelemetryModule>()
            .OfType<Microsoft.ApplicationInsights.Extensibility.EventCounterCollector.EventCounterCollectionModule>()
            .Single();

        Assert.Empty(module.Counters);
    }

    [Fact]
    public void ProductionWebTelemetryDropsQuietRowsBeforeAdaptiveSampling()
    {
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>
            {
                ["APPLICATIONINSIGHTS_CONNECTION_STRING"] =
                    "InstrumentationKey=00000000-0000-0000-0000-000000000000"
            });

        // The SDK builds the registered processors into the default sink's chain
        // (filter, metrics extractor, live metrics, adaptive sampling, transmission).
        // TelemetryConfiguration.TelemetryProcessors is only the configuration's own
        // pass-through entry point that hands each item to the sinks, so it never lists them.
        var processors = factory.Services.GetRequiredService<TelemetryConfiguration>()
            .DefaultTelemetrySink.TelemetryProcessors.ToList();

        var filter = processors.FindIndex(processor => processor is QuietRequestTelemetryFilter);
        var sampling = processors.FindIndex(processor => processor.GetType().Name.Contains("Sampling", StringComparison.Ordinal));
        Assert.True(filter >= 0, "The quiet-row filter is not in the telemetry processor chain.");
        Assert.True(sampling >= 0, "Adaptive sampling is not in the telemetry processor chain.");
        Assert.True(
            filter < sampling,
            "The quiet-row filter must run before adaptive sampling so dropped rows do not spend its budget.");
    }

    [Fact]
    public void ProductionWebRunsTheRuntimeHeartbeat()
    {
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>
            {
                ["APPLICATIONINSIGHTS_CONNECTION_STRING"] =
                    "InstrumentationKey=00000000-0000-0000-0000-000000000000"
            });

        Assert.Contains(
            factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(),
            service => service is Pegasus.Web.Health.RuntimeHeartbeat);
    }

    [Fact]
    public void ARecordedPhaseReachesTheBridgeWithItsMeasuredDuration()
    {
        var channel = new RecordingTelemetryChannel();
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>
            {
                ["APPLICATIONINSIGHTS_CONNECTION_STRING"] =
                    "InstrumentationKey=00000000-0000-0000-0000-000000000000"
            })
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ITelemetryChannel>();
                services.AddSingleton<ITelemetryChannel>(channel);
            }));

        _ = factory.Services.GetRequiredService<DocumentReadTelemetryBridge>();
        using var request = new Activity("test.request").Start();

        DocumentReadTelemetry.Record("db.connection.open", TimeSpan.FromMilliseconds(250));

        var timing = Assert.Single(
            channel.Sent.OfType<EventTelemetry>()
                .Where(item => item.Context.Operation.Id == request.TraceId.ToHexString()),
            item => item.Name == "Pegasus.Document.Read");
        Assert.Equal("db.connection.open", timing.Properties["phase"]);
        Assert.Equal(250, timing.Metrics["durationMs"], 1);
        Assert.Equal(request.Id, timing.Context.Operation.ParentId);
    }

    [Fact]
    public void ProductionWebTelemetryEmitsAllowlistedDocumentTimingWithRequestCorrelation()
    {
        var channel = new RecordingTelemetryChannel();
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>
            {
                ["APPLICATIONINSIGHTS_CONNECTION_STRING"] =
                    "InstrumentationKey=00000000-0000-0000-0000-000000000000"
            })
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ITelemetryChannel>();
                services.AddSingleton<ITelemetryChannel>(channel);
            }));

        _ = factory.Services.GetRequiredService<DocumentReadTelemetryBridge>();
        foreach (var phase in DocumentReadTelemetryPhases)
        {
            using var request = new Activity("test.request").Start();
            using (DocumentReadTelemetry.Start(phase))
            {
            }

            var timing = Assert.Single(
                channel.Sent.OfType<EventTelemetry>()
                    .Where(item => item.Context.Operation.Id == request.TraceId.ToHexString()),
                item => item.Name == "Pegasus.Document.Read"
                    && item.Context.Operation.ParentId == request.Id);
            Assert.IsAssignableFrom<ISupportSampling>(timing);
            Assert.Equal(phase, timing.Properties["phase"]);
            Assert.Equal("Production", timing.Properties["AspNetCoreEnvironment"]);
            Assert.Equal(2, timing.Properties.Count);
            Assert.True(timing.Metrics["durationMs"] >= 0);
            Assert.Equal(["durationMs"], timing.Metrics.Keys);
            Assert.Equal(request.TraceId.ToHexString(), timing.Context.Operation.Id);
            Assert.Equal(request.Id, timing.Context.Operation.ParentId);
        }
    }

    [Fact]
    public void DocumentReadTelemetryDoesNotEmitWhenTheConfiguredClientIsDisabled()
    {
        var channel = new RecordingTelemetryChannel();
        using var configuration = TelemetryConfiguration.CreateDefault();
        configuration.TelemetryChannel = channel;
        configuration.DisableTelemetry = true;
        using var bridge = new DocumentReadTelemetryBridge(new TelemetryClient(configuration));

        using (DocumentReadTelemetry.Start("document.preview"))
        {
        }

        Assert.Empty(channel.Sent);
    }

    [Fact]
    public void ProfileWithoutDurableStorageStillFailsClosed()
    {
        var services = NewServices();
        services.AddPegasusInfrastructure(ConfigureDatabase);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<UnavailableCaseCustody>(
            scope.ServiceProvider.GetRequiredService<ICaseCustody>());
        Assert.Null(scope.ServiceProvider.GetService<IDocumentContentStore>());
        Assert.Null(scope.ServiceProvider.GetService<IAddCaseDocument>());
        Assert.Null(scope.ServiceProvider.GetService<ISnapshotCaseVideo>());
    }

    [Fact]
    public void AnInfrastructureOnlyHostResolvesTheStaffNamesAndReleaseNoteReads()
    {
        // The Worker composes AddPegasusInfrastructure and never AddPegasusStaffIdentity.
        var services = NewServices();
        services.AddPegasusInfrastructure(ConfigureDatabase);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        Assert.IsType<EfStaffAccountQueries>(
            scope.ServiceProvider.GetRequiredService<IStaffAccountQueries>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IReleaseNoteStore>());
    }

    [Fact]
    public void TheContextIsPooledAndTheScopedContextIsLeasedFromTheSamePool()
    {
        var services = NewServices();
        services.AddPegasusInfrastructure(ConfigureDatabase);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        var factory = provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        // A context a store disposes is the one the next store is handed.
        var first = factory.CreateDbContext();
        first.Dispose();
        var second = factory.CreateDbContext();
        Assert.Same(first, second);
        second.Dispose();

        // Identity and OpenIddict take the context from their scope: the same
        // pooled instance for the whole scope, back in the pool when it ends.
        using (var scope = provider.CreateScope())
        {
            var scoped = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
            Assert.Same(first, scoped);
            Assert.Same(scoped, scope.ServiceProvider.GetRequiredService<PegasusDbContext>());
        }

        var third = factory.CreateDbContext();
        Assert.Same(first, third);
        third.Dispose();
    }

    [Fact]
    public void ALocalArtifactRootAndAnExternalStorageProfileAreMutuallyExclusive()
    {
        var services = NewServices();

        Assert.Throws<InvalidOperationException>(() => services.AddPegasusInfrastructure(
            ConfigureDatabase,
            _ => Path.Combine(Path.GetTempPath(), "pegasus-composition-conflict"),
            documentStorage: registrations => registrations.AddProductionBoxCustody(_ => BoxOptions())));
    }

    [Fact]
    public void AnUnresolvedBoxSecretFailsTheFirstBoxUseNotHostBuild()
    {
        // Parsing the Box secret during host build aborted the whole
        // worker process (exit 134) whenever the platform handed over an
        // unresolved Key Vault reference. Composition must succeed and non-Box
        // services must resolve; only the first Box resolution fails closed.
        var services = NewServices();
        services.AddPegasusInfrastructure(
            ConfigureDatabase,
            documentStorage: registrations => registrations.AddProductionDocumentStorage(
                static _ => new BlobContainerClient(
                    new Uri("https://pegasuscomposition.blob.core.windows.net/transient-intake")),
                static _ => false,
                static _ => BoxCustodyOptions.Create(
                    "https://api.box.com/2.0/",
                    "https://upload.box.com/api/2.0/",
                    "405543781910",
                    "@Microsoft.KeyVault(SecretUri=https://example.vault.azure.net/secrets/box-config-json)",
                    "client-secret",
                    "test-holding-folder")));
        using var provider = services.BuildServiceProvider();

        Assert.IsType<AzureBlobIntakeArtifactStore>(
            provider.GetRequiredService<IIntakeArtifactStore>());
        var error = Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredService<ICaseCustody>());
        Assert.Contains("unresolved Key Vault reference", error.Message, StringComparison.Ordinal);
    }

    private static ServiceProvider BuildProduction()
    {
        var services = NewServices();
        services.AddPegasusInfrastructure(
            ConfigureDatabase,
            documentStorage: registrations => registrations.AddProductionDocumentStorage(
                static _ => new BlobContainerClient(
                    new Uri("https://pegasuscomposition.blob.core.windows.net/transient-intake")),
                static _ => false,
                static _ => BoxOptions()));
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildGlassProduction(
        Dictionary<string, string?> configuration,
        Action<IServiceCollection>? compose = null)
    {
        var services = NewServices();
        services.AddDataProtection();
        // The gateway reads the per-staff credential, a staff-identity surface.
        services.AddPegasusStaffIdentity();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(configuration)
            .Build());
        services.AddPegasusInfrastructure(
            ConfigureDatabase,
            documentStorage: registrations => registrations.AddProductionDocumentStorage(
                static _ => new BlobContainerClient(
                    new Uri("https://pegasuscomposition.blob.core.windows.net/transient-intake")),
                static _ => false,
                static _ => BoxOptions()));
        services.AddGlassRepairEstimates(
            GlassRepairEstimateOptions.Create(key => configuration.GetValueOrDefault(key)));
        compose?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static Dictionary<string, string?> GlassConfiguration() => new(StringComparer.Ordinal)
    {
        ["Glass:MarketValueAssessorBaseUri"] = "https://mva.example.test/",
        ["Glass:EstimatorBaseUri"] = "https://estimator.example.test/",
        ["Glass:CallbackBaseUri"] = "https://pegasus.example.test/",
        ["Glass:RepairProfileId"] = "17",
    };

    private static ServiceCollection NewServices() => new();

    private static void ConfigureDatabase(IServiceProvider _, DbContextOptionsBuilder options) =>
        options.UseSqlServer("Server=(localdb)\\MSSQLLocalDB;Database=PegasusCompositionOnly;");

    private static BoxCustodyOptions BoxOptions() => BoxCustodyOptions.Create(
        "https://api.box.com/2.0/",
        "https://upload.box.com/api/2.0/",
        "405543781910",
        BoxConfigJson,
        "client-secret",
        "test-holding-folder");

    private sealed class RecordingTelemetryChannel : ITelemetryChannel
    {
        private readonly ConcurrentQueue<ITelemetry> sent = [];

        public IEnumerable<ITelemetry> Sent => sent.ToArray();

        public bool? DeveloperMode { get; set; }

        public string EndpointAddress { get; set; } = string.Empty;

        public void Send(ITelemetry item) => sent.Enqueue(item);

        public void Flush()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class CompositionCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("unused", DateTimeOffset.MaxValue);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
