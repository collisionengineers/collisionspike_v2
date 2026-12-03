using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Vehicle;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Intake;
using Pegasus.Infrastructure.Email;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Vehicle;
using Pegasus.Infrastructure.Transport;

namespace Pegasus.Worker;

public static class WorkerDependencyInjection
{
    private const string DevelopmentOfflineProfile = "DevelopmentOffline";
    private const string ProductionProfile = "Production";
    private const string LiveOcrFeatureKey = "Features:LiveOcr";

    public static IServiceCollection AddPegasusWorker(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var runtimeProfile = configuration["Runtime:Profile"]
            ?? throw new InvalidOperationException("Runtime:Profile is required.");
        var developmentOffline = runtimeProfile.Equals(
            DevelopmentOfflineProfile,
            StringComparison.Ordinal);
        if (!developmentOffline && !runtimeProfile.Equals(ProductionProfile, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unsupported Runtime:Profile '{runtimeProfile}'.");
        }
        ProductionExternalOptions? productionOptions = developmentOffline
            ? null
            : GetProductionExternalOptions(configuration);
        // The local live-integration opt-ins. Each is a DevelopmentOffline
        // feature in the same sense as Features:LocalIntake: Production never
        // reads them, and a Production host that carries one fails at start
        // naming the key rather than composing a second storage or vendor truth.
        var liveVehicleLookup = RequireOfflineFeature(configuration, developmentOffline, "Features:LiveVehicleLookup");
        var liveBoxCustody = RequireOfflineFeature(configuration, developmentOffline, "Features:LiveBoxCustody");
        var liveGraphMail = RequireOfflineFeature(configuration, developmentOffline, LocalGraphCredential.FeatureKey);
        var liveOcr = RequireOfflineFeature(configuration, developmentOffline, LiveOcrFeatureKey);
        AzureDocumentIntelligenceOptions? ocrOptions = null;
        var ocrEndpointValue = configuration[WorkerAzureClientFactory.DocumentIntelligenceEndpointKey];
        if (liveOcr && string.IsNullOrWhiteSpace(ocrEndpointValue))
        {
            throw new InvalidOperationException(
                $"{WorkerAzureClientFactory.DocumentIntelligenceEndpointKey} is required for {LiveOcrFeatureKey}.");
        }
        if ((!developmentOffline || liveOcr) && !string.IsNullOrEmpty(ocrEndpointValue))
        {
            if (string.IsNullOrWhiteSpace(ocrEndpointValue)
                || !Uri.TryCreate(ocrEndpointValue, UriKind.Absolute, out var ocrEndpoint)
                || !ocrEndpoint.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"{WorkerAzureClientFactory.DocumentIntelligenceEndpointKey} must be an absolute HTTPS URI.");
            }

            ocrOptions = AzureDocumentIntelligenceOptions.Create(ocrEndpoint);
        }
        // The hosted test instance reads production's Document Intelligence
        // account with its existing Graph app registration, granted Cognitive
        // Services User on that account. Parsed
        // here, so a missing Graph key fails the start naming it; handed to the
        // OCR adapter alone, so the Graph clients and telemetry are unchanged.
        var liveOcrCredential = liveOcr
            ? LocalGraphCredential.Create(key => configuration[key], LiveOcrFeatureKey)
            : null;
        var azureClientRegistration = developmentOffline
            ? WorkerAzureClientFactory.CreateDevelopmentOffline(configuration, liveOcr)
            : WorkerAzureClientFactory.CreateProduction(configuration);

        // Live Box custody offline keeps the production storage shape (blob-backed
        // intake artifacts, cached document reads, Box case custody) over the run's
        // Azurite container, so Web and Worker still share one storage truth. The
        // Azurite connection string was validated by CreateDevelopmentOffline above.
        if (liveBoxCustody)
        {
            var intakeConnectionString = configuration["IntakeStorage:ConnectionString"]
                ?? configuration["AzureWebJobsStorage"]
                ?? throw new InvalidOperationException(
                    "AzureWebJobsStorage is required for Features:LiveBoxCustody.");
            // Pinned to the newest service version the repository's Azurite pin
            // (3.36.0) speaks; the SDK's default is ahead of it, and Azurite
            // refuses the request rather than downgrading.
            services.AddSingleton(new Azure.Storage.Blobs.BlobContainerClient(
                intakeConnectionString,
                WorkerAzureClientFactory.IntakeArtifactContainerName,
                new Azure.Storage.Blobs.BlobClientOptions(
                    Azure.Storage.Blobs.BlobClientOptions.ServiceVersion.V2025_11_05)));
        }
        var composesLocalArtifactRoot = developmentOffline && !liveBoxCustody;
        Func<IServiceProvider, string>? localArtifactRootFactory = composesLocalArtifactRoot
            ? _ => GetOfflineArtifactRoot(configuration, environment)
            : null;
        var approvedBoxRoot = developmentOffline
            ? BoxCustodyOptions.DevelopmentRootFolderId
            : BoxCustodyOptions.ProductionRootFolderId;
        services.AddPegasusInfrastructure(
            (_, options) => ConfigureDatabase(configuration, options),
            localArtifactRootFactory,
            documentStorage: composesLocalArtifactRoot
                ? null
                : registrations => registrations.AddProductionDocumentStorage(
                    provider => provider.GetRequiredService<Azure.Storage.Blobs.BlobContainerClient>(),
                    provider => provider.GetRequiredService<WorkerStorageProvisioning>()
                        .AllowLocalCreateIfNotExists,
                    // Deferred to first Box use: parsing this at host build aborted
                    // the whole worker process whenever the platform handed over an
                    // unresolved Key Vault reference.
                    _ => CreateBoxCustodyOptions(configuration, approvedBoxRoot)));
        // The photo link settle runs only where the capture surface is composed;
        // (Features:PhotoCapture); the gate is read here once, so the
        // timer never reads configuration.
        services.AddSingleton(new PhotoCaptureWorkerGate(configuration.GetValue<bool>("Features:PhotoCapture")));
        // Cases written before their Principal had matching rules get their
        // index rows.
        services.AddCaseMatchIndexBackfill();
        if (!composesLocalArtifactRoot)
        {
            // Box folders follow the Case/PO's temporary -p suffix.
            services.AddCaseReferenceSuffixBoxRename();
        }
        // The shared use cases include the paged queries the Web serves; this
        // host serves none, and says so if one is ever asked for.
        services.AddSingleton<Pegasus.Core.ICursorProtector, Pegasus.Infrastructure.Support.UnavailableCursorProtector>();
        azureClientRegistration.AddTo(services);
        services.AddSingleton<StaffNotificationPurgeSchedule>();
        services.AddSingleton<DocumentUploadSweepSchedule>();
        services.AddSingleton<WhatsAppRetentionPurgeSchedule>();
        services.AddSingleton<WhatsAppLinkSuggestionSchedule>();
        services.AddSingleton<Pegasus.Core.WhatsApp.WhatsAppAssociationSweepCursor>();
        services.AddSingleton<Pegasus.Core.WhatsApp.WhatsAppPartyFillCursor>();
        // Collision Engineers' own numbers are no evidence a chat belongs to a
        // contact; the Web reads the same key to tell whose message it is.
        var whatsAppOwnNumbers = configuration.GetSection("WhatsApp:OwnNumbers");
        services.AddSingleton(new Pegasus.Core.WhatsApp.WhatsAppOwnNumbers(
            whatsAppOwnNumbers.GetChildren().Select(child => child.Value).Append(whatsAppOwnNumbers.Value)));
        services.AddSingleton<StagedArtifactSweepCursor>();
        services.AddSingleton<Pegasus.Core.Documents.DocumentUploadSweepCursor>();
        services.AddSingleton<Pegasus.Core.Triage.TriagePairingSweepCursor>();

        if (developmentOffline)
        {
            if (liveGraphMail)
            {
                // The hosted test instance composes
                // Production's Graph mail side over an app registration: the
                // pollers, the answered-instruction move and staff send. Change
                // subscriptions are added only when the settings file names the
                // Funnelled webhook and its client state; without them the
                // five-minute recovery poll alone carries mail.
                services.AddSingleton(LocalGraphCredential.Create(key => configuration[key]));
                services.AddGraphApprovedMail(
                    GraphApprovedMailboxOptions.Create(configuration["Graph:BaseUri"]));
                if (LocalGraphCredential.HasChangeNotifications(key => configuration[key]))
                {
                    services.AddSingleton<GraphMailboxChangeSubscriptions>();
                }
            }
            else
            {
                services.AddLocalApprovedInbox(
                    _ => GetLocalApprovedInboxOptions(configuration, environment));
                services.AddLocalApprovedSent(
                    _ => GetLocalApprovedSentOptions(configuration, environment));
            }
            if (liveVehicleLookup)
            {
                // Parsed eagerly, as Production does: a missing DVLA/DVSA key
                // fails the Worker at start naming the key, not the first lookup.
                services.AddLiveVehicleLookup(
                    DvlaDvsaProductionOptions.Create(ReadVehicleValues(configuration)));
            }
            else
            {
                services.AddSingleton(VehicleLookupAvailability.DevelopmentOfflineReplay);
                services.AddSingleton<IVehicleLookupAdapter>(provider =>
                    new DvlaDvsaReplayAdapter(
                        Path.Combine(GetOfflineArtifactRoot(configuration, environment), "vehicle-replay"),
                        provider.GetRequiredService<TimeProvider>()));
            }
        }
        else
        {
            services.AddProductionExternalAdapters(
                productionOptions!.Value.Graph,
                productionOptions.Value.Vehicle);
        }

        if (ocrOptions is not null)
        {
            services.AddSingleton(ocrOptions);
            if (liveOcrCredential is { } instanceCredential)
            {
                services.AddHttpClient<IIntakeOcrProvider, AzureDocumentIntelligenceOcr>(
                    (HttpClient httpClient, IServiceProvider provider) => new AzureDocumentIntelligenceOcr(
                        provider.GetRequiredService<AzureDocumentIntelligenceOptions>(),
                        httpClient,
                        instanceCredential,
                        provider.GetRequiredService<TimeProvider>()));
            }
            else
            {
                // Production: the Worker's managed identity, the registered credential.
                services.AddHttpClient<IIntakeOcrProvider, AzureDocumentIntelligenceOcr>();
            }
            services.AddScoped<IProcessIntakeOcr, ProcessIntakeOcr>();
        }

        services.AddScoped<IProcessQueuedVehicleLookup, ProcessQueuedVehicleLookup>();
        services.AddScoped<IProcessQueuedExternalWork, ProcessQueuedExternalWork>();
        services.AddScoped<VehicleRegistrationCandidateLookup>();

        services.AddSingleton<IIntakeWorkEnqueuer>(serviceProvider =>
        {
            var queues = serviceProvider.GetRequiredService<WorkerQueueClients>();
            var provisioning = serviceProvider.GetRequiredService<WorkerStorageProvisioning>();
            return new AzureQueueIntakeWorkEnqueuer(
                queues.WorkQueue,
                provisioning.AllowLocalCreateIfNotExists);
        });
        services.AddScoped<ProcessQueuedIntake>();
        services.AddScoped<IProcessQueuedIntake>(serviceProvider =>
            serviceProvider.GetRequiredService<ProcessQueuedIntake>());
        services.AddScoped<ReconcilePoisonedIntakeWork>();
        services.AddScoped<ReconcileStagedArtifacts>();
        services.AddScoped<Pegasus.Core.Documents.RetryDeferredOriginalReportRecognition>();
        services.AddScoped<Pegasus.Core.Documents.SweepAbandonedDocumentUploads>();
        services.AddScoped<Pegasus.Core.WhatsApp.PurgeExpiredWhatsAppData>();
        services.AddScoped<Pegasus.Core.WhatsApp.SuggestWhatsAppContactLinks>();
        services.AddScoped<Pegasus.Core.WhatsApp.AssociateRetainedWhatsAppWithCase>();
        services.AddScoped<Pegasus.Core.WhatsApp.SettleWhatsAppMediaBursts>();
        services.AddScoped<Pegasus.Core.WhatsApp.FillCasePartiesFromWhatsApp>();
        services.AddScoped<ReconcileGroupedImageIntake>();
        services.AddScoped<AssociateThreadSiblings>();
        services.AddScoped<ReplayCaseFilings>();
        services.AddSingleton<IExternalWorkEnqueuer>(serviceProvider =>
        {
            var queues = serviceProvider.GetRequiredService<WorkerQueueClients>();
            var provisioning = serviceProvider.GetRequiredService<WorkerStorageProvisioning>();
            return new AzureQueueExternalWorkEnqueuer(
                queues.WorkQueue,
                provisioning.AllowLocalCreateIfNotExists);
        });
        services.AddScoped<ICommittedExternalWorkPublisher>(serviceProvider =>
            serviceProvider.GetRequiredService<DispatchPendingExternalWork>());
        services.AddScoped<ReconcilePoisonedExternalWork>();
        services.AddScoped<ReconcilePoisonedQueueWork>();
        services.AddScoped<DispatchPendingWork>();
        // Composed in both profiles: it does nothing when no Graph adapter is present.
        services.AddScoped<MaintainMailboxChangeSubscriptions>();
        // Composed in both profiles; the offline mover is unavailable, so it does nothing there.
        services.AddSentReportInstructionTidy();
        services.AddSentCaseCorrespondenceTidy();
        return services;
    }

    private static bool RequireOfflineFeature(
        IConfiguration configuration,
        bool developmentOffline,
        string key)
    {
        var enabled = configuration.GetValue<bool>(key);
        if (enabled && !developmentOffline)
        {
            throw new InvalidOperationException(
                $"{key} requires the DevelopmentOffline runtime profile.");
        }

        return enabled;
    }

    private static ProductionExternalOptions GetProductionExternalOptions(
        IConfiguration configuration)
    {
        var graph = GraphApprovedMailboxOptions.Create(configuration["Graph:BaseUri"]);
        return new(graph, DvlaDvsaProductionOptions.Create(ReadVehicleValues(configuration)));
    }

    private static Dictionary<string, string?> ReadVehicleValues(IConfiguration configuration) =>
        new(StringComparer.Ordinal)
        {
            ["Dvla:BaseUri"] = configuration["Dvla:BaseUri"],
            ["Dvla:ApiKey"] = configuration["Dvla:ApiKey"],
            ["Dvsa:BaseUri"] = configuration["Dvsa:BaseUri"],
            ["Dvsa:TokenUri"] = configuration["Dvsa:TokenUri"],
            ["Dvsa:ClientId"] = configuration["Dvsa:ClientId"],
            ["Dvsa:ClientSecret"] = configuration["Dvsa:ClientSecret"],
            ["Dvsa:ApiKey"] = configuration["Dvsa:ApiKey"],
            ["Dvsa:Scope"] = configuration["Dvsa:Scope"]
        };

    private static BoxCustodyOptions CreateBoxCustodyOptions(
        IConfiguration configuration,
        string approvedRootFolderId) =>
        BoxCustodyOptions.Create(
            configuration["Box:BaseUri"],
            configuration["Box:UploadUri"],
            configuration["Box:RootFolderId"],
            configuration["Box:ConfigJson"],
            configuration["Box:ClientSecret"],
            configuration["Box:HoldingFolderId"],
            approvedRootFolderId);

    private static void ConfigureDatabase(
        IConfiguration configuration,
        DbContextOptionsBuilder options)
    {
        var connectionString = configuration.GetConnectionString("Pegasus")
            ?? throw new InvalidOperationException("Connection string 'Pegasus' is required.");
        PegasusSqlServer.Configure(options, connectionString);
    }

    private static string GetOfflineArtifactRoot(
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var localPath = configuration["Intake:LocalArtifactPath"];
        if (string.IsNullOrWhiteSpace(localPath))
        {
            throw new InvalidOperationException(
                "Intake:LocalArtifactPath is required for deterministic offline source retention.");
        }

        return Path.GetFullPath(Path.Combine(environment.ContentRootPath, localPath));
    }

    private static LocalApprovedInboxOptions GetLocalApprovedInboxOptions(
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var localPath = configuration["ApprovedInbox:LocalRootPath"]
            ?? throw new InvalidOperationException("ApprovedInbox:LocalRootPath is required.");
        return new(
            DevelopmentOfflineProfile,
            Path.GetFullPath(Path.Combine(environment.ContentRootPath, localPath)));
    }

    private static LocalApprovedSentOptions GetLocalApprovedSentOptions(
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var mailboxId = configuration["ApprovedSent:MailboxId"]
            ?? throw new InvalidOperationException("ApprovedSent:MailboxId is required.");
        var mailboxAddress = configuration["ApprovedSent:MailboxAddress"]
            ?? throw new InvalidOperationException("ApprovedSent:MailboxAddress is required.");
        var sentFolderIdentity = configuration["ApprovedSent:SentFolderIdentity"]
            ?? throw new InvalidOperationException("ApprovedSent:SentFolderIdentity is required.");
        var localPath = configuration["ApprovedSent:LocalRootPath"]
            ?? throw new InvalidOperationException("ApprovedSent:LocalRootPath is required.");
        return new(
            DevelopmentOfflineProfile,
            mailboxId,
            mailboxAddress,
            sentFolderIdentity,
            Path.GetFullPath(Path.Combine(environment.ContentRootPath, localPath)));
    }
    private readonly record struct ProductionExternalOptions(
        GraphApprovedMailboxOptions Graph,
        DvlaDvsaProductionOptions Vehicle);

}

/// <summary>Whether this Worker composes the photo capture settle (Features:PhotoCapture).</summary>
public sealed record PhotoCaptureWorkerGate(bool Enabled);
