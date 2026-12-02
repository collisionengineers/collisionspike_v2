using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MimeKit;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Pegasus.Core.Address;
using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Notifications;
using Pegasus.Core.ReleaseNotes;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.IntegrationTests.Support;

namespace Pegasus.IntegrationTests;

public sealed class IntakeWebApplicationFactory : WebApplicationFactory<Program>
{
    internal static readonly DateTimeOffset FixedUtcNow = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    /// <summary>
    /// A database-less host's connection string: a host under <c>.invalid</c>,
    /// which cannot resolve, so a connection the guard does not see fails within
    /// its one-second timeout instead of reaching a database.
    /// </summary>
    private const string UnresolvableConnectionString =
        "Server=tcp:pegasus-database-less.invalid,1433;Database=Pegasus;Integrated Security=True;Connect Timeout=1;Encrypt=False";

    private readonly string environment;
    private readonly bool? localIntakeEnabled;
    private readonly TimeProvider timeProvider;
    private readonly IIntakeArtifactStore? artifactStore;
    private readonly IInstructionExtractionPolicy? extractionPolicy;
    private readonly IMailClassificationPolicy? mailClassificationPolicy;
    private readonly IVrmRecognitionEngine? recognitionEngine;
    private readonly IResolveApprovedMailboxIdentity? approvedMailboxIdentityResolver;
    private readonly DbCommandInterceptor? commandInterceptor;
    private readonly bool useIntegrationTestAuthentication;
    private readonly bool initializeDevelopmentOffline;
    private readonly Task<LocalDbTestDatabase>? databaseRestore;
    private bool databaseRestoreObserved;
    private readonly DatabaseOpenGuard? databaseOpenGuard;
    private bool databaseOpenAttemptsReported;
    private readonly string workingDirectory = Path.Combine(
        Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));

    public IntakeWebApplicationFactory()
        : this("Development", true, useIntegrationTestAuthentication: false)
    {
    }

    internal IntakeWebApplicationFactory(TimeProvider timeProvider)
        : this("Development", true, timeProvider, useIntegrationTestAuthentication: false)
    {
    }

    internal IntakeWebApplicationFactory(
        bool useIntegrationTestAuthentication = false,
        bool initializeDevelopmentOffline = true)
        : this(
            "Development",
            true,
            useIntegrationTestAuthentication: useIntegrationTestAuthentication,
            initializeDevelopmentOffline: initializeDevelopmentOffline)
    {
    }

    internal IntakeWebApplicationFactory(
        string environment,
        bool? localIntakeEnabled,
        TimeProvider? timeProvider = null,
        IIntakeArtifactStore? artifactStore = null,
        IInstructionExtractionPolicy? extractionPolicy = null,
        bool useIntegrationTestAuthentication = false,
        bool initializeDevelopmentOffline = true,
        IVrmRecognitionEngine? recognitionEngine = null,
        IMailClassificationPolicy? mailClassificationPolicy = null,
        IResolveApprovedMailboxIdentity? approvedMailboxIdentityResolver = null,
        DbCommandInterceptor? commandInterceptor = null)
    {
        this.environment = environment;
        this.localIntakeEnabled = localIntakeEnabled;
        this.timeProvider = timeProvider ?? new TestTimeProvider(FixedUtcNow);
        this.artifactStore = artifactStore;
        this.extractionPolicy = extractionPolicy;
        this.recognitionEngine = recognitionEngine;
        this.mailClassificationPolicy = mailClassificationPolicy;
        this.approvedMailboxIdentityResolver = approvedMailboxIdentityResolver;
        this.commandInterceptor = commandInterceptor;
        this.useIntegrationTestAuthentication = useIntegrationTestAuthentication;
        this.initializeDevelopmentOffline = initializeDevelopmentOffline;
        // Restored from the per-run template rather than migrated here: this
        // constructor is the suite's most-repeated database lifecycle.
        // CreateHost still runs DevelopmentOfflineInitialization, whose own
        // MigrateAsync then finds nothing to apply. The restore starts here
        // and runs beside the test's own set-up; the first use of the
        // database awaits it (DatabaseAsync); only host creation, which
        // cannot await, blocks on it once (RestoredDatabase).
        databaseRestore = Task.Run(() => LocalDbTestDatabase.CreateAsync());
    }

    private IntakeWebApplicationFactory(DatabaseOpenGuard databaseOpenGuard)
    {
        environment = "Development";
        localIntakeEnabled = true;
        timeProvider = new TestTimeProvider(FixedUtcNow);
        useIntegrationTestAuthentication = true;
        this.databaseOpenGuard = databaseOpenGuard;
    }

    /// <summary>
    /// A host for a test whose Case data is a recording store: it restores no
    /// database and runs no offline initialisation, signs requests in through
    /// <see cref="IntegrationTestAuthenticationHandler"/>, answers the shell's
    /// reads, the staff directory and the Case page's other reads as the
    /// migrated database answers them (<see cref="DatabaseLessCaseReads"/>),
    /// and refuses and records every connection it is asked to open. Its
    /// disposal reports the record, so a test that reached the database fails
    /// even where the page swallowed the refusal. A test's own substitution
    /// still replaces a default.
    /// </summary>
    internal static IntakeWebApplicationFactory WithoutDatabase() => new(new DatabaseOpenGuard());

    /// <summary>
    /// The restore the constructor started, for an async caller to await;
    /// throws for a database-less host. A failed restore throws where it is
    /// awaited, and once more at disposal only if no use saw it.
    /// </summary>
    internal Task<LocalDbTestDatabase> DatabaseAsync
    {
        get
        {
            if (databaseRestore is null)
            {
                throw new InvalidOperationException(
                    "This factory was built without a database (IntakeWebApplicationFactory.WithoutDatabase).");
            }

            databaseRestoreObserved = true;
            return databaseRestore;
        }
    }

    /// <summary>
    /// The restored database for a caller that cannot await (host creation,
    /// a synchronous read): blocks once on the restore, off the test's
    /// synchronisation context. An async caller awaits <see cref="DatabaseAsync"/>.
    /// </summary>
    private LocalDbTestDatabase? RestoredDatabase
        => databaseRestore is null ? null : DatabaseAsync.GetAwaiter().GetResult();

    internal LocalDbTestDatabase Database => RestoredDatabase
        ?? throw new InvalidOperationException(
            "This factory was built without a database (IntakeWebApplicationFactory.WithoutDatabase).");

    /// <summary>The connections a database-less host refused, in order; empty for a host with a database.</summary>
    internal IReadOnlyList<string> DatabaseOpenAttempts => databaseOpenGuard?.Attempts ?? [];

    internal string ArtifactDirectory => Path.Combine(workingDirectory, "intake-artifacts");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.UseSetting(
            "Features:LocalIntake",
            (localIntakeEnabled ?? false).ToString());
        builder.UseSetting(
            "Features:LocalDocumentCustody",
            environment.Equals("Development", StringComparison.OrdinalIgnoreCase).ToString());
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var values = new Dictionary<string, string?>
            {
                ["Runtime:Profile"] = environment.Equals(
                    "Development",
                    StringComparison.OrdinalIgnoreCase)
                    ? "DevelopmentOffline"
                    : "Production",
                ["ConnectionStrings:Pegasus"] = RestoredDatabase?.ConnectionString ?? UnresolvableConnectionString,
                ["Intake:LocalArtifactPath"] = ArtifactDirectory,
                ["Features:LocalIntake"] = (localIntakeEnabled ?? false).ToString(),
                ["Features:LocalDocumentCustody"] = environment.Equals(
                    "Development",
                    StringComparison.OrdinalIgnoreCase).ToString(),
                ["Graph:TenantId"] = "858cf5b3-aa0a-47a6-9b40-4851fd0afa94",
                ["Graph:ChangeNotificationClientState"] = "integration-client-state",
                // The startup warm-up reads in the background; a test host
                // skips it so its own command counts stay exact.
                ["Startup:Warmup"] = "false",
                // Nor does it run the automatic request pass in the background.
                ["Valuation:AutomaticPassInterval"] = "00:00:00",
            };

            configuration.AddInMemoryCollection(values);
        });
        builder.ConfigureServices(services =>
        {
            if (commandInterceptor is not null)
            {
                services.ConfigureDbContext<PegasusDbContext>(
                    options => options.AddInterceptors(commandInterceptor),
                    ServiceLifetime.Singleton);
            }
            if (databaseOpenGuard is not null)
            {
                services.ConfigureDbContext<PegasusDbContext>(
                    options => options.AddInterceptors(databaseOpenGuard),
                    ServiceLifetime.Singleton);
                SubstituteDatabaseLessReads(services);
            }
            // Program.cs configures data protection only on the Production
            // branch, so a Development host would otherwise fall back to the
            // machine-global key ring under
            // %LOCALAPPDATA%\ASP.NET\DataProtection-Keys under one
            // discriminator — the suite's only genuinely shared OS resource
            // once hosts are built concurrently. ConfiguredWebApplicationFactory
            // already does this.
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            if (useIntegrationTestAuthentication)
            {
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = "IntegrationTest";
                    options.DefaultChallengeScheme = "IntegrationTest";
                }).AddScheme<AuthenticationSchemeOptions, IntegrationTestAuthenticationHandler>("IntegrationTest", _ => { });
            }
            services.RemoveAll<TimeProvider>();
            // TestServer hosts exercise Web mutations without an
            // Azurite process. Production must compose the required queue
            // publishers, but this host replaces transport only after the
            // Core route tests have proved its exact-ID call contract.
            services.RemoveAll<ICommittedIntakeWorkPublisher>();
            services.AddScoped<ICommittedIntakeWorkPublisher, DiscardingCommittedWorkPublisher>();
            services.RemoveAll<IIntakeWorkEnqueuer>();
            services.AddScoped<IIntakeWorkEnqueuer, IntakeWebDriver.NoOpIntakeWorkEnqueuer>();
            services.RemoveAll<ICommittedExternalWorkPublisher>();
            services.AddScoped<ICommittedExternalWorkPublisher, DiscardingCommittedWorkPublisher>();
            services.AddSingleton(timeProvider);
            // The escape window follows the frozen clock, not the server's.
            services.RemoveAll<IIntakeStoreClock>();
            services.AddSingleton<IIntakeStoreClock>(new TimeProviderStoreClock(timeProvider));
            if (artifactStore is not null)
            {
                services.RemoveAll<IIntakeArtifactStore>();
                services.AddSingleton(artifactStore);
            }
            if (extractionPolicy is not null)
            {
                services.RemoveAll<IInstructionExtractionPolicy>();
                services.AddSingleton(extractionPolicy);
            }
            if (recognitionEngine is not null)
            {
                services.RemoveAll<IVrmRecognitionEngine>();
                services.AddSingleton(recognitionEngine);
            }
            if (mailClassificationPolicy is not null)
            {
                services.RemoveAll<IMailClassificationPolicy>();
                services.RemoveAll<IEnumerable<IMailClassificationPolicy>>();
                services.AddSingleton(mailClassificationPolicy);
            }
            if (approvedMailboxIdentityResolver is not null)
            {
                services.RemoveAll<IResolveApprovedMailboxIdentity>();
                services.RemoveAll<ICheckApprovedMailboxAccess>();
                services.AddSingleton(approvedMailboxIdentityResolver);
                services.AddSingleton<ICheckApprovedMailboxAccess>(provider =>
                    (ICheckApprovedMailboxAccess)provider
                        .GetRequiredService<IResolveApprovedMailboxIdentity>());
            }
        });
    }

    /// <summary>
    /// The reads a database-less host answers itself, registered before any
    /// test's own substitution so that one still replaces them.
    /// </summary>
    private static void SubstituteDatabaseLessReads(IServiceCollection services)
    {
        CaseWebTestSupport.Substitute<IMyStaffNotifications>(services, new EmptyStaffNotifications());
        CaseWebTestSupport.Substitute<IMyReleaseNotes>(services, new NoReleaseNotes());
        // After offline initialisation the directory holds the one
        // Administrator, so the stand-in names that account.
        var staff = new CaseWebTestSupport.StubStaffAccounts(
            DevelopmentOfflineIdentity.AdministratorId,
            DevelopmentOfflineIdentity.UserName,
            StaffRole.Administrator);
        CaseWebTestSupport.Substitute<IStaffAccountQueries>(services, staff);
        CaseWebTestSupport.Substitute<ICaseEngineerChoices>(services, staff);
        var reads = new DatabaseLessCaseReads();
        CaseWebTestSupport.Substitute<ICaseKindQueries>(services, reads);
        CaseWebTestSupport.Substitute<ICaseAssetPreparationQueries>(services, reads);
        CaseWebTestSupport.Substitute<IInspectionAddressChoicesQueries>(services, reads);
        CaseWebTestSupport.Substitute<IAiJobQueries>(services, reads);
        CaseWebTestSupport.Substitute<IListCaseEstimates>(services, reads);
        CaseWebTestSupport.Substitute<ILabourRateCardStore>(services, reads);
        CaseWebTestSupport.Substitute<IUnroadworthyReasonBankStore>(services, reads);
        CaseWebTestSupport.Substitute<ICaseReportSnapshotSource>(services, reads);
        CaseWebTestSupport.Substitute<ICaseReportGenerationStore>(services, reads);
        CaseWebTestSupport.Substitute<ISendToAiControl>(services, reads);
        CaseWebTestSupport.Substitute<IListCaseValuations>(services, reads);
        CaseWebTestSupport.Substitute<IListAppliedValuations>(services, reads);
        CaseWebTestSupport.Substitute<IMarketResearchSubmissionQueries>(services, reads);
        CaseWebTestSupport.Substitute<IValuationPresetStore>(services, reads);
        CaseWebTestSupport.Substitute<IContactDirectoryQueries>(services, reads);
        CaseWebTestSupport.Substitute<ILeaseCaseForEdit>(services, reads);
        CaseWebTestSupport.Substitute<IReadImageTagVocabulary>(services, reads);
        CaseWebTestSupport.Substitute<IImageIntakeQueries>(services, reads);
        // The photo links on a Case: a database-less host has none,
        // and the Files section reads them whenever the feature is on.
        var photoCapture = new DatabaseLessPhotoCapture();
        CaseWebTestSupport.Substitute<Pegasus.Core.PhotoCapture.IPhotoCaptureQueries>(services, photoCapture);
        CaseWebTestSupport.Substitute<Pegasus.Core.PhotoCapture.IPhotoCaptureCaseReader>(services, photoCapture);
        CaseWebTestSupport.Substitute<Pegasus.Core.PhotoCapture.IStandingPhotoLinkStore>(services, photoCapture);
    }

    /// <summary>A host with no photo links: every read answers empty, and a standing link is never found.</summary>
    private sealed class DatabaseLessPhotoCapture :
        Pegasus.Core.PhotoCapture.IPhotoCaptureQueries,
        Pegasus.Core.PhotoCapture.IPhotoCaptureCaseReader,
        Pegasus.Core.PhotoCapture.IStandingPhotoLinkStore
    {
        public Task<Pegasus.Core.PhotoCapture.PhotoCaptureListPage> ListAsync(
            Pegasus.Core.PhotoCapture.PhotoCaptureListFilter filter,
            CancellationToken cancellationToken) =>
            Task.FromResult(new Pegasus.Core.PhotoCapture.PhotoCaptureListPage(
                [],
                0,
                new Dictionary<Pegasus.Core.PhotoCapture.PhotoCaptureScope, int>()));

        public Task<Pegasus.Core.PhotoCapture.PhotoCaptureListRow?> GetRowAsync(Guid captureId, CancellationToken cancellationToken) =>
            Task.FromResult<Pegasus.Core.PhotoCapture.PhotoCaptureListRow?>(null);

        public Task<IReadOnlyList<Pegasus.Core.PhotoCapture.CasePhotoCaptureStory>> ListForCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Pegasus.Core.PhotoCapture.CasePhotoCaptureStory>>([]);

        public Task<IReadOnlyList<Pegasus.Core.PhotoCapture.CasePhotoCaptureStory>> ListForImageIntakeAsync(Guid imageIntakeId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Pegasus.Core.PhotoCapture.CasePhotoCaptureStory>>([]);

        public Task<IReadOnlyList<Pegasus.Core.PhotoCapture.PhotoLinkAct>> ListHistoryAsync(Guid captureId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Pegasus.Core.PhotoCapture.PhotoLinkAct>>([]);

        public Task<IReadOnlyList<Pegasus.Core.PhotoCapture.StandingPhotoLinkListing>> ListStandingLinksAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Pegasus.Core.PhotoCapture.StandingPhotoLinkListing>>([]);

        public Task<int> CountAwaitingAsync(CancellationToken cancellationToken) => Task.FromResult(0);

        public Task<Pegasus.Core.PhotoCapture.PhotoCaptureCaseFacts?> GetAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<Pegasus.Core.PhotoCapture.PhotoCaptureCaseFacts?>(null);

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink?> FindBySlugAsync(string slug, CancellationToken cancellationToken) =>
            Task.FromResult<Pegasus.Core.PhotoCapture.StandingPhotoLink?>(null);

        Task<Pegasus.Core.PhotoCapture.StandingPhotoLink?> Pegasus.Core.PhotoCapture.IStandingPhotoLinkStore.GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<Pegasus.Core.PhotoCapture.StandingPhotoLink?>(null);

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink?> FindForOrganizationAsync(Guid organizationId, CancellationToken cancellationToken) =>
            Task.FromResult<Pegasus.Core.PhotoCapture.StandingPhotoLink?>(null);

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink?> FindWebsiteAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Pegasus.Core.PhotoCapture.StandingPhotoLink?>(null);

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink> CreateAsync(
            Pegasus.Core.PhotoCapture.StandingPhotoLinkKind kind, Guid? organizationId, string slug,
            Pegasus.Core.PhotoCapture.PhotoCaptureMode forwardedMode, bool liveCameraOnly, int linkLifetimeDays,
            bool originalsInBackground, Pegasus.Core.PhotoCapture.StandingPhotoLinkChange change,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("A database-less host creates no standing link.");

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink> UpdateDefaultsAsync(
            Guid id, long expectedVersion, Pegasus.Core.PhotoCapture.PhotoCaptureMode forwardedMode,
            bool liveCameraOnly, int linkLifetimeDays, bool originalsInBackground,
            Pegasus.Core.PhotoCapture.StandingPhotoLinkChange change, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A database-less host holds no standing link.");

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink> SetPausedAsync(Guid id, long expectedVersion, bool paused, Pegasus.Core.PhotoCapture.StandingPhotoLinkChange change, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A database-less host holds no standing link.");

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink> SetRetiredAsync(Guid id, long expectedVersion, Pegasus.Core.PhotoCapture.StandingPhotoLinkChange change, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A database-less host holds no standing link.");

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink> ReplaceSlugAsync(Guid id, long expectedVersion, string newSlug, Pegasus.Core.PhotoCapture.StandingPhotoLinkChange change, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A database-less host holds no standing link.");

        public Task<IReadOnlyList<Pegasus.Core.PhotoCapture.StandingPhotoLinkAddress>> ListAddressesAsync(Guid standingLinkId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Pegasus.Core.PhotoCapture.StandingPhotoLinkAddress>>([]);

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLinkAddressBook> GetAddressBookAsync(Guid standingLinkId, CancellationToken cancellationToken) =>
            Task.FromResult(new Pegasus.Core.PhotoCapture.StandingPhotoLinkAddressBook([], []));

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink> AddAddressAsync(Guid id, long expectedVersion, string name, string address, Pegasus.Core.PhotoCapture.StandingPhotoLinkChange change, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A database-less host holds no standing link.");

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink> ChangeAddressAsync(Guid id, long expectedVersion, Guid addressId, string name, string address, Pegasus.Core.PhotoCapture.StandingPhotoLinkChange change, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A database-less host holds no standing link.");

        public Task<Pegasus.Core.PhotoCapture.StandingPhotoLink> RemoveAddressAsync(Guid id, long expectedVersion, Guid addressId, Pegasus.Core.PhotoCapture.StandingPhotoLinkChange change, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A database-less host holds no standing link.");

        public Task<int> CountMintedSinceAsync(Guid standingLinkId, DateTimeOffset sinceUtc, CancellationToken cancellationToken) =>
            Task.FromResult(0);
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        // A database-less host has nothing to migrate and no account to
        // create: its requests sign in through the integration handler.
        if (databaseOpenGuard is not null)
        {
            return host;
        }

        using var scope = host.Services.CreateScope();
        if (initializeDevelopmentOffline)
        {
            DevelopmentOfflineInitialization.InitializeAsync(scope.ServiceProvider)
                .GetAwaiter()
                .GetResult();
        }
        else
        {
            DevelopmentOfflineInitialization.MigrateAsync(scope.ServiceProvider)
                .GetAwaiter()
                .GetResult();
        }
        return host;
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                try
                {
                    DisposeDatabase();
                }
                finally
                {
                    if (Directory.Exists(workingDirectory))
                    {
                        Directory.Delete(workingDirectory, recursive: true);
                    }
                }
            }
        }

        if (disposing)
        {
            ReportDatabaseOpenAttempts();
        }
    }

    private void DisposeDatabase()
    {
        // A restore that failed has already disposed itself, and a test that
        // used the database has already seen the failure; one nobody used
        // still fails here, as the constructor used to.
        if (databaseRestore is null || (databaseRestoreObserved && databaseRestore.IsFaulted))
        {
            return;
        }

        databaseRestore.GetAwaiter().GetResult().DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Fails the disposal of a database-less host that refused a connection,
    /// naming every refusal. It reports once, so a repeated disposal is quiet.
    /// </summary>
    private void ReportDatabaseOpenAttempts()
    {
        if (databaseOpenGuard is null || databaseOpenAttemptsReported)
        {
            return;
        }

        databaseOpenAttemptsReported = true;
        var attempts = databaseOpenGuard.Attempts;
        if (attempts.Count > 0)
        {
            throw new InvalidOperationException(
                $"This database-less test host refused {attempts.Count} database connection(s):"
                + Environment.NewLine
                + string.Join(Environment.NewLine, attempts));
        }
    }

    private sealed class TestTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

internal sealed class IntegrationTestAuthenticationHandler(
    Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
    Microsoft.Extensions.Logging.ILoggerFactory logger,
    System.Text.Encodings.Web.UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers.ContainsKey("X-Test-Anonymous"))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        // A test that needs a second person (e.g. a reader beside the
        // Administrator) names their staff id; the default stays the
        // development Administrator.
        var subject = Request.Headers.TryGetValue("X-Test-Subject", out var requestedSubject)
            && Guid.TryParse(requestedSubject.ToString(), out var parsedSubject)
            ? parsedSubject
            : DevelopmentOfflineIdentity.AdministratorId;
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, subject.ToString("D")),
            new Claim(ClaimTypes.Name, "integration-user"),
            new Claim("display_name", "Integration User")
        };
        if (Request.Headers.TryGetValue("X-Test-Roles", out var requestedRoles))
        {
            // A test that needs a specific staff role (e.g. Engineer)
            // names it; the default identity stays Administrator-only.
            foreach (var role in requestedRoles.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
            }
        }
        else if (!Request.Headers.ContainsKey("X-Test-Roleless"))
        {
            claims.Add(new Claim(ClaimTypes.Role, "Administrator"));
        }
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Redirect("/Account/SignIn?ReturnUrl=" + Uri.EscapeDataString(Request.PathBase + Request.Path + Request.QueryString));
        return Task.CompletedTask;
    }
}

internal static partial class IntakeWebDriver
{
    public static HttpClient CreateClient(WebApplicationFactory<Program> factory) => factory.CreateClient(
        new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost:7139")
        });

    /// <summary>
    /// Enabled User-role accounts <c>bulk-000</c> onwards, written straight to
    /// the store, one row and one role each, with no password to hash. They
    /// sort before the seeded administrator.
    /// </summary>
    public static async Task SeedUserAccountsAsync(IntakeWebApplicationFactory factory, int count)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var role = await context.Roles.SingleAsync(item => item.Name == StaffRoleNames.User);
        for (var index = 0; index < count; index++)
        {
            var userName = $"bulk-{index:D3}";
            var user = new PegasusIdentityUser
            {
                Id = Guid.NewGuid(),
                UserName = userName,
                NormalizedUserName = userName.ToUpperInvariant(),
                IsEnabled = true,
                MustChangePassword = false,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                ConcurrencyStamp = Guid.NewGuid().ToString("N"),
            };
            context.Users.Add(user);
            context.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = user.Id, RoleId = role.Id });
        }
        await context.SaveChangesAsync();
    }

    /// <summary>The id of the account <paramref name="userName"/> names.</summary>
    public static async Task<Guid> StaffIdAsync(IntakeWebApplicationFactory factory, string userName)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        return await context.Users.Where(user => user.UserName == userName).Select(user => user.Id).SingleAsync();
    }

    public static async Task<UploadResult> UploadAsync(
        HttpClient client,
        GenuineCorpusSample sample,
        string? externalReceiptToken = null,
        CancellationToken cancellationToken = default) =>
        await UploadAsync(
            client,
            sample.UploadName,
            sample.MediaType,
            sample.Bytes,
            externalReceiptToken,
            cancellationToken: cancellationToken);

    public static async Task<UploadResult> UploadAsync(
        HttpClient client,
        string uploadName,
        string mediaType,
        byte[] bytes,
        string? externalReceiptToken = null,
        Guid? declaredCaseId = null,
        Pegasus.Core.Documents.DocumentSemanticRole? documentType = null,
        CancellationToken cancellationToken = default)
    {
        var form = await GetUploadFormTokensAsync(client, cancellationToken);
        return await PostUploadAsync(
            client,
            form.AntiforgeryToken,
            uploadName,
            mediaType,
            bytes,
            externalReceiptToken ?? form.ExternalReceiptToken,
            declaredCaseId,
            documentType,
            cancellationToken);
    }

    public static async Task<UploadResult> UploadAndProcessAsync(
        WebApplicationFactory<Program> factory,
        HttpClient client,
        GenuineCorpusSample sample,
        string? externalReceiptToken = null,
        CancellationToken cancellationToken = default)
    {
        var upload = await UploadAsync(
            client,
            sample,
            externalReceiptToken,
            cancellationToken);
        return await ProcessQueuedAsync(factory, upload, cancellationToken);
    }

    public static async Task<UploadResult> UploadAndProcessAsync(
        WebApplicationFactory<Program> factory,
        HttpClient client,
        string uploadName,
        string mediaType,
        byte[] bytes,
        string? externalReceiptToken = null,
        CancellationToken cancellationToken = default)
    {
        var upload = await UploadAsync(
            client,
            uploadName,
            mediaType,
            bytes,
            externalReceiptToken,
            cancellationToken: cancellationToken);
        return await ProcessQueuedAsync(factory, upload, cancellationToken);
    }

    /// <summary>
    /// Drains the upload's staged work through the Worker's own use cases and
    /// points the result at the received-item screen.
    /// </summary>
    /// <remarks>
    /// Every ingress stages pending work; the Web host never processes it. This
    /// stands in for the Worker timer and queue trigger with an immediate
    /// enqueuer. The result names the processed receipt and points at its
    /// retained original (<c>/Received/{id}/Source</c>, the kept viewer route).
    /// Where the upload itself landed is asked with <see cref="Landing"/>.
    /// </remarks>
    public static async Task<UploadResult> ProcessQueuedAsync(
        WebApplicationFactory<Program> factory,
        UploadResult upload,
        CancellationToken cancellationToken = default)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;

        if (TryGetUploadGroupId(upload.Location, out var groupId))
        {
            var groups = services.GetRequiredService<IIntakeSubmissionGroupStore>();
            var group = await groups.GetAsync(groupId, cancellationToken)
                ?? throw new InvalidOperationException("The upload group was not persisted.");
            var first = Guid.Empty;
            foreach (var member in group.Members.OrderBy(item => item.Ordinal))
            {
                var memberEvaluation = await DrainStagedAsync(services, member.StagedReceiptId, cancellationToken);
                first = first == Guid.Empty ? memberEvaluation.ProcessedReceiptId : first;
            }

            return upload with
            {
                Location = new Uri($"/Received/{first:D}/Source", UriKind.Relative),
                ProcessedReceiptId = first
            };
        }

        // The token the upload was posted under identifies its receipt exactly,
        // whatever the page did next. Where the redirect names a case it cannot
        // be trusted for this: an image set that joins an existing case lands on
        // that case, whose origin receipt is the instruction's, not the image's.
        var byToken = upload.ExternalReceiptToken is null
            ? null
            : await TryResolveByTokenAsync(services, upload.ExternalReceiptToken, cancellationToken);
        if (byToken is { } tokenReceiptId)
        {
            return upload with
            {
                Location = new Uri(
                    $"/Received/{tokenReceiptId:D}/Source" + (IsDuplicateLanding(upload) ? "?duplicate=true" : string.Empty),
                    UriKind.Relative),
                ProcessedReceiptId = tokenReceiptId
            };
        }

        var landing = Landing(upload);
        // An upload with a declared Case lands on that Case, not on a status
        // page; its staged receipt is still exactly the token it was posted
        // under, so it is drained by that identity.
        var stagedReceiptId = landing.StagedReceiptId
            ?? await TryResolveStagedByTokenAsync(services, upload.ExternalReceiptToken, cancellationToken)
            ?? throw new InvalidOperationException(
                $"The upload landed on '{upload.Location}', which names nothing that can be processed.");
        var evaluation = await DrainStagedAsync(services, stagedReceiptId, cancellationToken);
        var processedReceiptId = evaluation.ProcessedReceiptId;

        var detailLocation = $"/Received/{processedReceiptId:D}/Source"
            + (landing.IsDuplicate ? "?duplicate=true" : string.Empty);
        return upload with
        {
            Location = new Uri(detailLocation, UriKind.Relative),
            ProcessedReceiptId = processedReceiptId
        };
    }

    private static bool TryGetUploadGroupId(Uri? location, out Guid id)
    {
        id = Guid.Empty;
        if (location is null)
        {
            return false;
        }

        var segments = location.OriginalString.Split('?', 2)[0]
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 3
            && string.Equals(segments[0], "Upload", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[1], "Group", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(segments[2], out id);
    }

    /// <summary>
    /// The processed receipt an upload produced, found by the token it was
    /// posted under, or null where processing has not produced one yet.
    /// </summary>
    private static async Task<Guid?> TryResolveByTokenAsync(
        IServiceProvider services,
        string externalReceiptToken,
        CancellationToken cancellationToken)
    {
        // The page canonicalises the token, so a caller that posted it in a
        // different case is looking for the canonical form.
        var token = Guid.TryParseExact(externalReceiptToken, "N", out var parsed)
            ? parsed.ToString("N")
            : externalReceiptToken;
        var store = services.GetRequiredService<IIntakeReceiptStore>();
        var receipt = await store.FindBySourceIdentityAsync(
            new(IntakeSourceChannel.ManualUpload, token),
            cancellationToken);
        return receipt?.Id;
    }

    private static async Task<Guid?> TryResolveStagedByTokenAsync(
        IServiceProvider services,
        string? externalReceiptToken,
        CancellationToken cancellationToken)
    {
        if (externalReceiptToken is null)
        {
            return null;
        }

        var token = Guid.TryParseExact(externalReceiptToken, "N", out var parsed)
            ? parsed.ToString("N")
            : externalReceiptToken;
        var staged = await services.GetRequiredService<IIntakeWorkStore>().FindBySourceIdentityAsync(
            new(IntakeSourceChannel.ManualUpload, token),
            cancellationToken);
        return staged?.Id;
    }

    private static bool IsDuplicateLanding(UploadResult upload) =>
        upload.StatusCode == HttpStatusCode.Redirect
        && upload.Location is not null
        && Landing(upload).IsDuplicate;

    /// <summary>
    /// What the upload's redirect names: the staged receipt on
    /// <c>/Upload/Status/{id}</c>, and whether the page was told it is a replay.
    /// </summary>
    public static UploadLanding Landing(UploadResult result)
    {
        Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        Assert.NotNull(result.Location);
        var location = result.Location!.OriginalString;
        var path = location.Split('?', 2)[0];
        var query = ParseLocationQuery(result);
        var isDuplicate = query.TryGetValue("duplicate", out var duplicateValues)
            && bool.TryParse(duplicateValues.SingleOrDefault(), out var parsedDuplicate)
            && parsedDuplicate;
        var lastSegment = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        var stagedReceiptId =
            path.StartsWith("/Upload/Status/", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(lastSegment, out var pathId)
                ? pathId
                : (Guid?)null;
        return new(stagedReceiptId, isDuplicate);
    }

    /// <summary>
    /// The one receipt in the database.
    /// </summary>
    /// <remarks>
    /// A file that could not be read has no next screen to go to, so the
    /// upload reports the failure on the page the operator is still looking at
    /// and the redirect that used to carry the identifier is gone. The receipt
    /// is still retained, and for a single-upload test this is how to find it.
    /// </remarks>
    public static async Task<Guid> SoleReceiptIdAsync(
        IntakeWebApplicationFactory factory,
        CancellationToken cancellationToken = default)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var receipts = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
        var all = await receipts.ListByCursorAsync(null, null, 100, cancellationToken);
        return Assert.Single(all.Items).Id;
    }

    /// <summary>GETs a page, asserts 200, and returns its HTML.</summary>
    public static async Task<string> GetHtmlAsync(
        HttpClient client,
        string url,
        CancellationToken cancellationToken = default)
    {
        using var response = await client.GetAsync(url, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        return html;
    }


    public static async Task<string> GetAntiforgeryTokenAsync(
        HttpClient client,
        CancellationToken cancellationToken = default) =>
        (await GetUploadFormTokensAsync(client, cancellationToken)).AntiforgeryToken;

    public static async Task<UploadFormTokens> GetUploadFormTokensAsync(
        HttpClient client,
        CancellationToken cancellationToken = default)
    {
        using var formPage = await client.GetAsync("/Upload", cancellationToken);
        formPage.EnsureSuccessStatusCode();
        var html = await formPage.Content.ReadAsStringAsync(cancellationToken);
        var tokenTag = AntiforgeryTagRegex().Match(html);
        Assert.True(tokenTag.Success, "The real upload page must render an antiforgery token.");
        var tokenValue = AntiforgeryValueRegex().Match(tokenTag.Value);
        Assert.True(tokenValue.Success, "The antiforgery token must have a value.");
        var receiptTokenTag = ExternalReceiptTokenTagRegex().Match(html);
        Assert.True(receiptTokenTag.Success, "The real upload page must render an external receipt token.");
        var receiptTokenValue = AntiforgeryValueRegex().Match(receiptTokenTag.Value);
        Assert.True(receiptTokenValue.Success, "The external receipt token must have a value.");
        return new(
            WebUtility.HtmlDecode(tokenValue.Groups["value"].Value),
            WebUtility.HtmlDecode(receiptTokenValue.Groups["value"].Value));
    }

    public static async Task<UploadResult> PostUploadAsync(
        HttpClient client,
        string? antiforgeryToken,
        string? uploadName,
        string mediaType,
        byte[]? bytes,
        string? externalReceiptToken = null,
        Guid? declaredCaseId = null,
        Pegasus.Core.Documents.DocumentSemanticRole? documentType = null,
        CancellationToken cancellationToken = default)
    {

        using var multipart = new MultipartFormDataContent();
        if (antiforgeryToken is not null)
        {
            multipart.Add(new StringContent(antiforgeryToken), "__RequestVerificationToken");
        }

        if (externalReceiptToken is not null)
        {
            multipart.Add(new StringContent(externalReceiptToken), "ExternalReceiptToken");
        }

        // The Case declared before the upload (Add evidence on a Case page).
        if (declaredCaseId is { } declared)
        {
            multipart.Add(new StringContent(declared.ToString("D")), "DeclaredCaseId");
        }

        // The type chosen for the one file on its row: the
        // select upload.js names for the file's place in the post.
        if (documentType is { } chosen)
        {
            multipart.Add(new StringContent(chosen.ToString()), "DocumentTypes[0]");
        }

        if (uploadName is not null && bytes is not null)
        {
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
            multipart.Add(file, "Upload", uploadName);
        }

        using var response = await client.PostAsync("/Upload", multipart, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        return new(
            response.StatusCode,
            response.Headers.Location,
            responseBody,
            ExternalReceiptToken: externalReceiptToken);
    }

    public static async Task<UploadResult> PostUploadManyAsync(
        HttpClient client,
        string antiforgeryToken,
        string externalReceiptToken,
        IReadOnlyList<(string Name, string MediaType, byte[] Bytes)> files,
        CancellationToken cancellationToken = default)
    {
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(antiforgeryToken), "__RequestVerificationToken");
        multipart.Add(new StringContent(externalReceiptToken), "ExternalReceiptToken");
        foreach (var item in files)
        {
            var content = new ByteArrayContent(item.Bytes);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(item.MediaType);
            multipart.Add(content, "Upload", item.Name);
        }

        using var response = await client.PostAsync("/Upload", multipart, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        return new(
            response.StatusCode,
            response.Headers.Location,
            responseBody,
            ExternalReceiptToken: externalReceiptToken);
    }

    public static Guid ReceiptId(UploadResult result)
    {
        if (result.ProcessedReceiptId is { } processedReceiptId)
        {
            return processedReceiptId;
        }

        var id = Landing(result).StagedReceiptId;
        Assert.True(
            id is not null,
            $"The upload should land on the item it created; it landed on '{result.Location}'.");
        return id!.Value;
    }

    private static Dictionary<string, Microsoft.Extensions.Primitives.StringValues> ParseLocationQuery(
        UploadResult result)
    {
        Assert.NotNull(result.Location);
        var location = result.Location!.OriginalString;
        var queryIndex = location.IndexOf('?', StringComparison.Ordinal);
        return queryIndex < 0
            ? []
            : QueryHelpers.ParseQuery(location[queryIndex..]);
    }

    /// <summary>
    /// The Worker's processor, built by hand because the Web host deliberately
    /// does not register it: tests that need to drain work must say so.
    /// Re-evaluation reads the retained source bytes from the intake artifact
    /// store, so the processor needs no logical document reader.
    /// </summary>
    internal static ProcessQueuedIntake CreateProcessor(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(services);
    }

    /// <summary>
    /// Runs the Worker's replay of a linked receipt's staged work, which a
    /// staff link enqueues: it files the receipt's evidence on the Case and
    /// settles its Unidentified item. A receipt with no staged work is left
    /// alone.
    /// </summary>
    internal static async Task ReplayLinkedFilingAsync(
        IServiceProvider services,
        Guid receiptId,
        CancellationToken cancellationToken = default)
    {
        var stagedReceiptId = await services.GetRequiredService<IIntakeWorkStore>()
            .FindStagedReceiptIdForReceiptAsync(receiptId, cancellationToken);
        if (stagedReceiptId is { } id)
        {
            await CreateProcessor(services).ExecuteAsync(id, cancellationToken);
        }
    }

    /// <summary>
    /// Runs the Worker's grouped-image reconcile sweep and its Case-filing
    /// replay once each, in the timer's order, standing in for its timer. A
    /// grouped upload's members can drain in an order that leaves a member's
    /// group outcome pending for this sweep (the ordinal-zero member's group
    /// lookup resolves only through it), and a filing that waited for an
    /// editor is filed by the replay, so a test about a settled state must
    /// run both just as production does.
    /// </summary>
    internal static async Task ReconcileGroupedImageIntakeAsync(
        IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        var reconcile = ActivatorUtilities.CreateInstance<ReconcileGroupedImageIntake>(
            services,
            (IProcessQueuedIntake)CreateProcessor(services));
        _ = await reconcile.ExecuteAsync(50, cancellationToken);
        _ = await ActivatorUtilities.CreateInstance<ReplayCaseFilings>(services)
            .ExecuteAsync(50, cancellationToken);
    }

    /// <summary>
    /// Runs the Worker's photo capture settle once, standing in for its timer.
    /// The Web host cannot resolve the settle, whose registration
    /// asks for the Worker's own processor, so the processor is handed in as
    /// the grouped-image reconcile's is.
    /// </summary>
    internal static Task<Pegasus.Core.PhotoCapture.SettlePhotoCapturesResult> SettlePhotoCapturesAsync(
        IServiceProvider services,
        CancellationToken cancellationToken = default) =>
        ActivatorUtilities.CreateInstance<Pegasus.Core.PhotoCapture.SettlePhotoCaptures>(
                services,
                (IProcessQueuedIntake)CreateProcessor(services))
            .ExecuteAsync(50, cancellationToken);

    /// <summary>
    /// Dispatches and processes one staged receipt to its completed evaluation,
    /// standing in for the Worker timer and queue trigger. A replay may already
    /// name completed work, so it reads before dispatching.
    /// </summary>
    internal static async Task<IntakeEvaluationRevision> DrainStagedAsync(
        IServiceProvider services,
        Guid stagedReceiptId,
        CancellationToken cancellationToken = default)
    {
        var workStore = services.GetRequiredService<IIntakeWorkStore>();
        var evaluation = await workStore.GetCompletedEvaluationAsync(stagedReceiptId, cancellationToken);
        while (evaluation is null)
        {
            Assert.Equal(1, await DispatchNextAsync(services, workStore, cancellationToken));
            evaluation = await workStore.GetCompletedEvaluationAsync(stagedReceiptId, cancellationToken);
        }

        return evaluation;
    }

    internal static async Task<(QueuedIntakeStatus Status, IntakeEvaluationRevision? Evaluation)>
        DrainStagedToTerminalAsync(
            IServiceProvider services,
            Guid stagedReceiptId,
            CancellationToken cancellationToken = default)
    {
        var workStore = services.GetRequiredService<IIntakeWorkStore>();
        var statusQueries = services.GetRequiredService<IQueuedIntakeStatusQueries>();
        var status = await statusQueries.GetAsync(stagedReceiptId, cancellationToken)
            ?? throw new InvalidOperationException("The staged receipt has no processing status.");
        while (status.Status is not QueuedIntakeStatusKind.Complete
               and not QueuedIntakeStatusKind.Failed)
        {
            Assert.Equal(1, await DispatchNextAsync(services, workStore, cancellationToken));
            status = await statusQueries.GetAsync(stagedReceiptId, cancellationToken)
                ?? throw new InvalidOperationException("The staged receipt lost its processing status.");
        }

        return (
            status,
            await workStore.GetCompletedEvaluationAsync(stagedReceiptId, cancellationToken));
    }

    /// <summary>
    /// A manual image upload whose read matched existing Cases waits
    /// unregistered for staff. Leaving it undecided records the decline and the
    /// Worker's replay of the receipt's completed work registers the images.
    /// </summary>
    internal static async Task DeclineImageMatchAndReplayAsync(
        IServiceProvider services,
        Guid receiptId,
        CancellationToken cancellationToken = default)
    {
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, cancellationToken)
            ?? throw new InvalidOperationException("The receipt does not exist.");
        var groups = services.GetRequiredService<IIntakeSubmissionGroupStore>();
        var group = await groups.FindForMemberSourceAsync(receipt.SourceIdentity, cancellationToken)
            ?? throw new InvalidOperationException("The upload has no submission group.");
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        // The upload as its page reads it: Leave is offered only on an upload
        // that offers it, so a fixture that does not is refused here.
        var state = await Pegasus.Web.Presentation.UploadGroupState.LoadAsync(
            groups,
            services.GetRequiredService<IQueuedIntakeStatusQueries>(),
            services.GetRequiredService<IGetIntake>(),
            services.GetRequiredService<Pegasus.Web.Presentation.IUploadOutcomeQueries>(),
            group.Id,
            actor,
            cancellationToken)
            ?? throw new InvalidOperationException("The upload does not exist.");
        await services.GetRequiredService<IDeclineImageMatch>().ExecuteAsync(
            group.Id,
            state.AwaitsDecision,
            state.LeaveFiles,
            actor,
            cancellationToken);
        await ReplayCompletedWorkAsync(services, receiptId, cancellationToken);
    }

    /// <summary>Runs the Worker's replay of a receipt's completed staged work.</summary>
    internal static async Task ReplayCompletedWorkAsync(
        IServiceProvider services,
        Guid receiptId,
        CancellationToken cancellationToken = default)
    {
        var stagedReceiptId = await services.GetRequiredService<IIntakeWorkStore>()
            .FindStagedReceiptIdForReceiptAsync(receiptId, cancellationToken)
            ?? throw new InvalidOperationException("The receipt has no staged work.");
        await CreateProcessor(services).ExecuteAsync(stagedReceiptId, cancellationToken);
    }

    private static async Task<int> DispatchNextAsync(
        IServiceProvider services,
        IIntakeWorkStore workStore,
        CancellationToken cancellationToken)
    {
        var dispatcher = new DispatchPendingIntakeWork(
            workStore,
            new ImmediateIntakeWorkEnqueuer(CreateProcessor(services)),
            services.GetRequiredService<TimeProvider>());
        var dispatched = await dispatcher.ExecuteAsync(1, cancellationToken);
        if (dispatched != 0)
        {
            return dispatched;
        }

        // A recoverable failure under load reschedules the item with a retry
        // backoff the frozen test clock never reaches. Dispatch once from a
        // clock past any backoff so the retry runs now, as the Worker timer does.
        var lateDispatcher = new DispatchPendingIntakeWork(
            workStore,
            new ImmediateIntakeWorkEnqueuer(CreateProcessor(services)),
            new OffsetTimeProvider(
                services.GetRequiredService<TimeProvider>(),
                TimeSpan.FromMinutes(10)));
        return await lateDispatcher.ExecuteAsync(1, cancellationToken);
    }

    private sealed class OffsetTimeProvider(TimeProvider inner, TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + offset;
    }

    internal sealed class ImmediateIntakeWorkEnqueuer(ProcessQueuedIntake processor)
        : IIntakeWorkEnqueuer
    {
        public Task EnqueueAsync(
            Guid stagedReceiptId,
            CancellationToken cancellationToken) =>
            processor.ExecuteAsync(stagedReceiptId, cancellationToken);
    }

    /// <summary>
    /// Advances a work item from pending to dispatched without processing it,
    /// so a test can choose exactly which member's processing pass runs when
    /// rather than folding dispatch and processing into one call.
    /// </summary>
    internal sealed class NoOpIntakeWorkEnqueuer : IIntakeWorkEnqueuer
    {
        public Task EnqueueAsync(
            Guid stagedReceiptId,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    [GeneratedRegex("<input[^>]*name=\"__RequestVerificationToken\"[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AntiforgeryTagRegex();

    [GeneratedRegex("<input[^>]*name=\"ExternalReceiptToken\"[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExternalReceiptTokenTagRegex();

    [GeneratedRegex("value=\"(?<value>[^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AntiforgeryValueRegex();
}

internal sealed record UploadResult(
    HttpStatusCode StatusCode,
    Uri? Location,
    string ResponseBody,
    Guid? ProcessedReceiptId = null,
    string? ExternalReceiptToken = null);

/// <summary>
/// What an upload's redirect names.
/// </summary>
/// <param name="StagedReceiptId">
/// The staged receipt the status page shows, which still has to be dispatched
/// before there is anything to read.
/// </param>
/// <param name="IsDuplicate">Whether the page was told the file is a replay.</param>
internal sealed record UploadLanding(Guid? StagedReceiptId, bool IsDuplicate);

internal sealed record UploadFormTokens(string AntiforgeryToken, string ExternalReceiptToken);

internal static class IntakeTestEvidence
{
    public static byte[] CreatePdf(string text)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(PageSize.A4).AddText(text, 10, new PdfPoint(36, 780), font);
        return builder.Build();
    }

    /// <summary>
    /// A PDF of vehicle photographs and nothing else — no text, no plate to
    /// read: the operator's own case (26 September 2026). Each photograph is
    /// a distinct 200×240 RGB image well above the retention threshold, so
    /// the reader keeps every one as an embedded image asset. With a
    /// <paramref name="letterhead"/>, the page also prints that text, so the
    /// PDF has a readable text layer like an assessor's "Vehicle Images"
    /// sheet (the operator's case of 28 October 2026).
    /// </summary>
    public static byte[] CreatePhotographPdf(int photographCount, int seed = 1, string? letterhead = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(photographCount);
        var objectBodies = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
        };
        const int firstImageObject = 4;
        var contentObject = firstImageObject + photographCount;
        var fontObject = contentObject + 1;
        var resources = string.Join(
            " ",
            Enumerable.Range(0, photographCount).Select(index => $"/Im{index + 1} {firstImageObject + index} 0 R"));
        var fontResource = letterhead is null ? string.Empty : $" /Font << /F1 {fontObject} 0 R >>";
        objectBodies.Add(Encoding.ASCII.GetBytes(
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] "
            + $"/Resources << /XObject << {resources} >>{fontResource} >> /Contents {contentObject} 0 R >>"));
        for (var index = 0; index < photographCount; index++)
        {
            var pixels = new byte[200 * 240 * 3];
            new Random(seed + index).NextBytes(pixels);
            using var imageObject = new MemoryStream();
            imageObject.Write(Encoding.ASCII.GetBytes(
                "<< /Type /XObject /Subtype /Image /Width 200 /Height 240 "
                + $"/ColorSpace /DeviceRGB /BitsPerComponent 8 /Length {pixels.Length} >>\nstream\n"));
            imageObject.Write(pixels);
            imageObject.Write(Encoding.ASCII.GetBytes("\nendstream"));
            objectBodies.Add(imageObject.ToArray());
        }

        var text = letterhead is null
            ? string.Empty
            : $"BT /F1 10 Tf 36 760 Td ({letterhead.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")}) Tj ET\n";
        var operators = text + string.Concat(
            Enumerable.Range(0, photographCount).Select(index =>
                $"q\n250 0 0 300 {20 + index * 20} {400 - index * 20} cm\n/Im{index + 1} Do\nQ\n"));
        var operatorBytes = Encoding.ASCII.GetBytes(operators);
        objectBodies.Add(
            [.. Encoding.ASCII.GetBytes($"<< /Length {operatorBytes.Length} >>\nstream\n"), .. operatorBytes, .. Encoding.ASCII.GetBytes("endstream")]);
        if (letterhead is not null)
        {
            objectBodies.Add(Encoding.ASCII.GetBytes(
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"));
        }

        using var output = new MemoryStream();
        output.Write(Encoding.ASCII.GetBytes("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n"));
        var offsets = new List<long>();
        for (var index = 0; index < objectBodies.Count; index++)
        {
            offsets.Add(output.Position);
            output.Write(Encoding.ASCII.GetBytes($"{index + 1} 0 obj\n"));
            output.Write(objectBodies[index]);
            output.Write(Encoding.ASCII.GetBytes("\nendobj\n"));
        }

        var xref = output.Position;
        output.Write(Encoding.ASCII.GetBytes($"xref\n0 {objectBodies.Count + 1}\n0000000000 65535 f \n"));
        foreach (var offset in offsets)
        {
            output.Write(Encoding.ASCII.GetBytes($"{offset:0000000000} 00000 n \n"));
        }

        output.Write(Encoding.ASCII.GetBytes(
            $"trailer\n<< /Size {objectBodies.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
        return output.ToArray();
    }

    /// <summary>
    /// A documented QDOS definitive instruction represented as an actual PDF
    /// document. Callers place it in their existing intake transport instead
    /// of relying on email-body text to select or classify an instruction.
    /// </summary>
    public static byte[] CreateDefinitiveQdosInstructionDocument(
        string? claimantName = null,
        string? claimNumber = null,
        string? registration = null,
        string? vehicle = null,
        string notificationTitle = "ENGINEER NOTIFICATION",
        IEnumerable<string>? additionalLines = null,
        bool addSignatureLines = true,
        IEnumerable<string>? interleavedClientDetailsLines = null)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        var lines = new List<string> { notificationTitle };
        if (addSignatureLines)
        {
            lines.Add("QDOS");
            lines.Add($"Our Client’s Vehicle: {vehicle ?? string.Empty}");
            lines.Add($"Registration: {registration ?? string.Empty}");
        }
        if (!string.IsNullOrWhiteSpace(claimantName))
        {
            lines.Add($"Claimant Name: {claimantName}");
        }

        if (!string.IsNullOrWhiteSpace(claimNumber))
        {
            lines.Add($"Claim Number: {claimNumber}");
        }

        if (additionalLines is not null)
        {
            lines.AddRange(additionalLines
                .SelectMany(line => line.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        }

        if (interleavedClientDetailsLines is not null)
        {
            lines.AddRange(interleavedClientDetailsLines);
        }

        foreach (var (line, index) in lines.Select((line, index) => (line, index)))
        {
            page.AddText(line, 10, new PdfPoint(36, 780 - (index * 16)), font);
        }

        return builder.Build();
    }

    // The retained QDOS Engineer Triage request shape. It is classified by the
    // real mail-classification policy, which is the sole owner of Triage
    // eligibility.
    public static TestEmail CreateEngineerTriageRequest(
        string fileName,
        IReadOnlyList<(string FileName, string MediaType, byte[] Content)>? attachments = null) =>
        CreateEmail(
            fileName,
            "Good morning\r\n\r\nPlease see the attached images to determine if the vehicle is "
            + "repairable or a total loss. We have noted the vehicle as roadworthy.",
            subject: "Engineer Triage - Our Claim Reference : 46246/1 - Vehicle Registration : VO75DFJ",
            attachments: attachments);

    public static TestEmail CreateEmail(
        string fileName,
        string body,
        string senderAddress = "instructions@qdosassist.co.uk",
        string subject = "QDOS test instruction",
        IReadOnlyList<(string FileName, string MediaType, byte[] Content)>? attachments = null)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Synthetic sender", senderAddress));
        message.To.Add(new MailboxAddress("Pegasus Intake", "intake@example.test"));
        message.Subject = subject;
        var text = new TextPart("plain") { Text = body };
        if (attachments is { Count: > 0 })
        {
            var multipart = new Multipart("mixed") { text };
            foreach (var (attachmentName, attachmentMediaType, content) in attachments)
            {
                var type = ContentType.Parse(attachmentMediaType);
                multipart.Add(new MimePart(type.MediaType, type.MediaSubtype)
                {
                    Content = new MimeContent(new MemoryStream(content)),
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                    ContentTransferEncoding = ContentEncoding.Base64,
                    FileName = attachmentName
                });
            }

            message.Body = multipart;
        }
        else
        {
            message.Body = text;
        }
        using var output = new MemoryStream();
        message.WriteTo(output);
        return new(fileName, "message/rfc822", output.ToArray());
    }

    public static async Task AssertNoDurableIntakeReceiptsAsync(IntakeWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var receipts = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
        Assert.Empty((await receipts.ListByCursorAsync(null, null, 100, CancellationToken.None)).Items);
    }
}

/// <summary>
/// Reads a staged receipt's intake work item straight from the database, with
/// the same mapping <see cref="EfIntakeWorkStore"/> uses. Read-only: it asks
/// whether the work is still in hand, it does not claim it.
/// </summary>
internal static class IntakeWorkItemReads
{
    public static async Task<IntakeWorkItem?> FindAsync(IServiceProvider services, Guid stagedReceiptId)
    {
        await using var context = await services
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var e = await context.IntakeWorkItems
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.StagedReceiptId == stagedReceiptId);
        return e is null
            ? null
            : new IntakeWorkItem(
                e.Id,
                e.StagedReceiptId,
                e.OperationKey,
                EfIntakeWorkStore.ParseState(e.State),
                e.AttemptCount,
                e.DueAtUtc,
                e.LeaseToken,
                e.LeaseExpiresAtUtc,
                e.ProcessedReceiptId,
                e.FailureCode,
                e.ProcessedReceiptId is not null && e.CompletedAtUtc is not null,
                e.ProcessedReceiptId is not null && e.CompletedAtUtc is null);
    }
}

internal sealed record TestEmail(string FileName, string MediaType, byte[] Content);


/// <summary>
/// Submits a fixture through the same mailbox ingress that owns automatic
/// routing, classification and Triage creation. It deliberately does not use
/// the staff Upload page, whose ManualUpload channel requires a staff decision.
/// </summary>
internal static class MailboxIntakeTestData
{
    public static Task<Guid> SubmitAndProcessAsync(
        IServiceProvider services,
        TestEmail email,
        string? externalReceiptToken = null) =>
        SubmitAndProcessAsync(
            services,
            email.FileName,
            email.MediaType,
            email.Content,
            externalReceiptToken);

    public static Task<Guid> SubmitAndProcessAsync(
        IServiceProvider services,
        string fileName,
        string mediaType,
        byte[] content,
        string? externalReceiptToken = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        ArgumentNullException.ThrowIfNull(content);
        return AllocationTestData.SubmitAndProcessAsync(
            services,
            new(
                fileName,
                mediaType,
                content,
                services.GetRequiredService<TimeProvider>().GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(
                    IntakeSourceChannel.Mailbox,
                    externalReceiptToken ?? Guid.NewGuid().ToString("N"))),
            $"mailbox-submit:{Guid.NewGuid():N}");
    }

    /// <summary>
    /// A Triage Case as intake or staff write it: a Case row of the seeded
    /// QDOS Principal with a t. reference, and its open Triage row. With an
    /// origin receipt it is the Triage that receipt opened, carrying the
    /// receipt's source identity; without one it is a Triage staff created
    /// directly. Neither writes a CaseIntakeLinks row: a Triage is not a link.
    /// </summary>
    public static async Task<Guid> SeedTriageCaseAsync(
        IServiceProvider services,
        Guid? originReceiptId,
        string reference)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var sequence = 1 + (await context.Cases
            .Where(item => item.SequenceLineageId == principal.SequenceLineageId && item.Year == now.Year)
            .MaxAsync(item => (int?)item.Sequence) ?? 0);
        var origin = originReceiptId is { } receiptId
            ? await context.IntakeReceipts
                .Where(item => item.Id == receiptId)
                .Select(item => new { item.SourceChannel, item.ExternalReceiptToken, item.SourceHash })
                .SingleAsync()
            : null;
        var caseId = Guid.NewGuid();
        context.AddRange(
            new CaseEntity
            {
                Id = caseId,
                PrincipalId = principal.Id,
                SequenceLineageId = principal.SequenceLineageId,
                Year = now.Year,
                Sequence = sequence,
                Reference = reference,
                Type = CaseTypeCodes.Triage,
                InitialState = null,
                CustodyState = "pending",
                OriginIntakeReceiptId = originReceiptId,
                CreatedAtUtc = now,
                Version = 0,
                ConcurrencyToken = Guid.NewGuid()
            },
            new TriageEntity
            {
                CaseId = caseId,
                OriginReceiptId = originReceiptId,
                SourceChannel = origin?.SourceChannel,
                ExternalReceiptToken = origin?.ExternalReceiptToken,
                SourceHash = origin?.SourceHash,
                EvaluationRevisionId = origin is null ? null : Guid.NewGuid(),
                NormalizedVehicleRegistration = "AB12CDE",
                State = "open",
                CreatedAtUtc = now,
                CreationOperationKey = $"triage:{reference}",
                Version = 0,
                ConcurrencyToken = Guid.NewGuid()
            });
        await context.SaveChangesAsync();
        return caseId;
    }

    /// <summary>A staff member's active link from a receipt to a Case, as the Link to Case confirmation writes it.</summary>
    public static async Task LinkReceiptAsync(
        IServiceProvider services,
        Guid receiptId,
        Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        context.IntakeManualAssociations.Add(new()
        {
            IntakeReceiptId = receiptId,
            CaseId = caseId,
            IsActive = true,
            Version = 1,
            LinkedAtUtc = services.GetRequiredService<TimeProvider>().GetUtcNow(),
            ActorKind = ActorKind.Staff.ToString(),
            ActorSubjectId = DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
            ActorRolesJson = "[\"Administrator\"]",
            Reason = "Fixture message association.",
            LastOperationKey = $"fixture-link:{Guid.NewGuid():N}"
        });
        await context.SaveChangesAsync();
    }
}

internal sealed record GenuineCorpusSample(string Hash, string UploadName, string MediaType, byte[] Bytes);

internal static class GenuineQdosCorpus
{
    private static readonly Lazy<Dictionary<string, string>> PathsByHash = new(BuildPathsByHash);

    public static bool IsPresent => Directory.Exists(CorpusRoot);

    public static bool Contains(string expectedHash) =>
        IsPresent && PathsByHash.Value.ContainsKey(expectedHash);

    public static GenuineCorpusSample Read(string expectedHash)
    {
        Assert.True(PathsByHash.Value.TryGetValue(expectedHash, out var path),
            $"The frozen genuine-corpus item {expectedHash[..12]}... is absent.");
        var bytes = File.ReadAllBytes(path!);
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.Equal(expectedHash, actualHash);
        var extension = Path.GetExtension(path);
        return new(
            expectedHash,
            expectedHash[..12] + extension,
            extension.Equals(".eml", StringComparison.OrdinalIgnoreCase) ? "message/rfc822" : "application/pdf",
            bytes);
    }

    private static Dictionary<string, string> BuildPathsByHash()
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(CorpusRoot, "*.*", SearchOption.AllDirectories)
                     .Where(path => Path.GetExtension(path).Equals(".eml", StringComparison.OrdinalIgnoreCase)
                                    || Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = File.OpenRead(path);
            paths[Convert.ToHexString(SHA256.HashData(stream))] = path;
        }

        return paths;
    }

    private static string CorpusRoot
    {
        get
        {
            var configuredRoot = QdosCorpus.Root;
            var qdosEmailCorpus = Path.Combine(configuredRoot, "qdos-email-corpus");
            return Directory.Exists(qdosEmailCorpus) ? qdosEmailCorpus : configuredRoot;
        }
    }
}

internal sealed class GenuineQdosCorpusFactAttribute : FactAttribute
{
    public GenuineQdosCorpusFactAttribute(params string[] requiredHashes)
    {
        if (!GenuineQdosCorpus.IsPresent)
        {
            Skip = "The configured corpus root has no genuine QDOS source files; genuine-input evidence was not run.";
            return;
        }

        var missing = requiredHashes.FirstOrDefault(hash => !GenuineQdosCorpus.Contains(hash));
        if (missing is not null)
        {
            Skip = $"This machine's configured genuine corpus lacks the frozen item {missing[..12]}...; corpora differ per system.";
        }
    }
}
