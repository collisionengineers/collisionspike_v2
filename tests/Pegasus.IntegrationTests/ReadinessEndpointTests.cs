using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.CaseExport;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Intake;

namespace Pegasus.IntegrationTests;

public sealed class WebCompositionTests
{
    [Theory]
    [InlineData("Production", typeof(AzureBlobIntakeArtifactStore))]
    [InlineData("Development", typeof(FileSystemIntakeArtifactStore))]
    public void RuntimeProfilesResolveOperationsSnapshotWithTheirIntendedArtifactStore(
        string environment,
        Type expectedArtifactStoreType)
    {
        var settings = environment.Equals("Development", StringComparison.Ordinal)
            ? new Dictionary<string, string?>
            {
                ["Intake:LocalArtifactPath"] = Path.Combine(
                    Path.GetTempPath(),
                    "Pegasus.WebCompositionTests",
                    Guid.NewGuid().ToString("N"))
            }
            : new Dictionary<string, string?>();
        using var factory = new ConfiguredWebApplicationFactory(environment, settings);
        using var scope = factory.Services.CreateScope();

        Assert.IsType(
            expectedArtifactStoreType,
            scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>());
        Assert.IsType<GetOperationsSnapshot>(
            scope.ServiceProvider.GetRequiredService<IGetOperationsSnapshot>());
    }

    [Fact]
    public void ProductionHostComposesBoxCustodyAndTheStaffDocumentSurface()
    {
        // ProductionCompositionTests wire AddPegasusInfrastructure directly, so
        // only a real-host resolution proves Program.cs still passes the
        // production storage profile through to composition.
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>());
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;

        Assert.IsType<BoxCaseCustody>(services.GetRequiredService<ICaseCustody>());
        Assert.IsType<BoxDocumentContentStore>(
            services.GetRequiredService<IDocumentContentStore>());
        Assert.NotNull(services.GetRequiredService<IAddCaseDocument>());
        Assert.NotNull(services.GetRequiredService<ISnapshotCaseVideo>());
        Assert.NotNull(services.GetRequiredService<IDownloadCaseDocument>());
        Assert.NotNull(services.GetRequiredService<IExportCaseBundle>());
    }
}

[Trait("Category", "SqlServer")]
public sealed class SqlServerReadinessEndpointTests
{
    [Fact]
    public async Task UnavailableSqlKeepsLivenessSuccessfulAndMakesReadinessUnavailable()
    {
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Pegasus"] =
                    "Server=127.0.0.1,1;Database=Pegasus_Unavailable;Integrated Security=true;" +
                    "Encrypt=false;Connect Timeout=1"
            });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        using var live = await client.GetAsync("/health/live");
        using var ready = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("Healthy", await live.Content.ReadAsStringAsync());
        Assert.Equal("Unhealthy", await ready.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// The platform's start-up ping reaches the instance over plain HTTP and
    /// waits for a 200. It answers from the warm-up alone, so an unreachable
    /// database cannot hold a new instance in a restart loop, and it is never
    /// redirected to HTTPS while pages still are.
    /// </summary>
    [Fact]
    public async Task TheWarmUpProbeAnswersPlainHttpWithoutTheDatabase()
    {
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Pegasus"] =
                    "Server=127.0.0.1,1;Database=Pegasus_Unavailable;Integrated Security=true;" +
                    "Encrypt=false;Connect Timeout=1",
                ["https_port"] = "443"
            });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("http://localhost")
        });

        using var warm = await client.GetAsync("/health/warm");
        using var ready = await client.GetAsync("/health/ready");
        using var page = await client.GetAsync("/Account/SignIn");

        Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        Assert.Equal("Healthy", await warm.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, page.StatusCode);
        Assert.Equal(Uri.UriSchemeHttps, page.Headers.Location?.Scheme);
    }

    [Fact]
    public async Task PendingSqlMigrationMakesReadinessUnavailable()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        using var factory = SqlServerFactory(database.ConnectionString);
        using var client = CreateClient(factory);

        using var ready = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("Unhealthy", await ready.Content.ReadAsStringAsync());
        await using var context = await database.CreateContextAsync();
        Assert.Empty(await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name IN (N'IntakeReceipts', N'IntakeReceiptEvents')"));
    }

    /// <summary>
    /// A probe that finds pending migrations remembers nothing: the next probe
    /// reads the migration history again, so it still reports them while they
    /// are pending and sees the database once it is current.
    /// </summary>
    [Fact]
    public async Task APendingMigrationIsNotRememberedAndTheNextProbeChecksAgain()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        using var factory = SqlServerFactory(database.ConnectionString);
        using var client = CreateClient(factory);

        using var firstPending = await client.GetAsync("/health/ready");
        using var secondPending = await client.GetAsync("/health/ready");
        await database.MigrateAsync();
        using var current = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, firstPending.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, secondPending.StatusCode);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
    }

    [Fact]
    public async Task MigratedSqlDatabaseMakesReadinessSuccessful()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        using var factory = SqlServerFactory(database.ConnectionString);
        using var client = CreateClient(factory);

        using var ready = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("Healthy", await ready.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task UnhealthyResponseDoesNotExposeDatabaseOrConnectionDetails()
    {
        const string databaseName = "Pegasus_SecretDatabaseName";
        const string applicationName = "Pegasus_Readiness_NoLeak";
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Pegasus"] =
                    $"Server=127.0.0.1,1;Database={databaseName};Application Name={applicationName};" +
                    "Integrated Security=true;" +
                    "Encrypt=false;Connect Timeout=1"
            });
        using var client = CreateClient(factory);

        using var response = await client.GetAsync("/health/ready");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", body);
        Assert.DoesNotContain(databaseName, body, StringComparison.Ordinal);
        Assert.DoesNotContain(applicationName, body, StringComparison.Ordinal);
        Assert.DoesNotContain("SqlException", body, StringComparison.Ordinal);
    }

    private static ConfiguredWebApplicationFactory SqlServerFactory(string connectionString) => new(
        "Production",
        new Dictionary<string, string?>
        {
            ["ConnectionStrings:Pegasus"] = connectionString
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) => factory.CreateClient(
        new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
}

[Trait("Category", "SqlServer")]
public sealed class LocalDbReadinessEndpointTests
{
    [Fact]
    public async Task DevelopmentLocalDbMakesReadinessSuccessful()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        using var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// The schema can only change at a release, so once a probe has found it
    /// current the check only connects: the first probe reads the migration
    /// history, the second does not, and issues exactly one command, the
    /// connection check.
    /// </summary>
    [Fact]
    public async Task ASecondHealthyProbeDoesNotReadTheMigrationHistory()
    {
        var commands = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: commands);
        using var client = IntakeWebDriver.CreateClient(factory);

        commands.Reset();
        using var first = await client.GetAsync("/health/ready");
        var firstCommands = commands.Statements;
        commands.Reset();
        using var second = await client.GetAsync("/health/ready");
        var secondCommands = commands.Statements;

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Contains(firstCommands, text => text.Contains("__EFMigrationsHistory", StringComparison.Ordinal));
        Assert.DoesNotContain(secondCommands, text => text.Contains("__EFMigrationsHistory", StringComparison.Ordinal));
        Assert.Single(secondCommands);
        Assert.True(secondCommands.Count < firstCommands.Count);
    }

    [Fact]
    public async Task DevelopmentStartupDoesNotApplyMigrations()
    {
        var workingDirectory = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.StartupMigrationTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingDirectory);

        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
            using var factory = new ConfiguredWebApplicationFactory(
                "Development",
                new Dictionary<string, string?>
                {
                    ["Runtime:Profile"] = "DevelopmentOffline",
                    ["ConnectionStrings:Pegasus"] = database.ConnectionString,
                    ["Intake:LocalArtifactPath"] = Path.Combine(workingDirectory, "intake"),
                    ["Features:LocalIntake"] = "false"
                });
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("https://localhost")
            });

            using var liveResponse = await client.GetAsync("/health/live");
            using var readyResponse = await client.GetAsync("/health/ready");

            Assert.Equal(HttpStatusCode.OK, liveResponse.StatusCode);
            Assert.Equal("Healthy", await liveResponse.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.ServiceUnavailable, readyResponse.StatusCode);
            Assert.Equal("Unhealthy", await readyResponse.Content.ReadAsStringAsync());
            Assert.Equal(
                0,
                await database.ScalarAsync<int>(
                    "SELECT COUNT(*) FROM sys.tables WHERE name = N'__EFMigrationsHistory'"));
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }
}


internal sealed class ConfiguredWebApplicationFactory(
    string environment,
    IReadOnlyDictionary<string, string?> settings) : WebApplicationFactory<Program>
{
    internal const string TestBoxConfigJson = """
    {
      "boxAppSettings": {
        "clientID": "test-client-id",
        "appAuth": {
          "publicKeyID": "test-key-id",
          "privateKey": "test-private-key",
          "passphrase": "test-passphrase"
        }
      },
      "enterpriseID": "test-enterprise-id"
    }
    """;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var effectiveSettings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Runtime:Profile"] = environment.Equals("Production", StringComparison.Ordinal)
                ? "Production"
                : "DevelopmentOffline",
            ["ConnectionStrings:Pegasus"] =
                "Server=(localdb)\\MSSQLLocalDB;Database=Pegasus_ConfiguredFactory;" +
                "Integrated Security=true;Encrypt=false",
            ["AzureIdentity:WebClientId"] = "10213243-5465-7687-98a9-bacbdcedfe0f",
            ["IntakeQueue:ServiceUri"] = "https://pegasustransporttest.queue.core.windows.net/",
            ["CustodyStorage:ServiceUri"] = "https://pegasuscustodytest.blob.core.windows.net/",
            // The Production profile composes Box-backed custody, so a host needs
            // Box settings to start. These are inert test credentials; no Box call
            // is made by composing them.
            ["Box:BaseUri"] = "https://api.box.com/2.0/",
            ["Box:UploadUri"] = "https://upload.box.com/api/2.0/",
            ["Box:RootFolderId"] = "405543781910",
            ["Box:HoldingFolderId"] = "test-holding-folder",
            ["Box:ConfigJson"] = TestBoxConfigJson,
            ["Box:ClientSecret"] = "test-client-secret",
            ["Graph:BaseUri"] = "https://graph.microsoft.com/v1.0/",
            ["Graph:TenantId"] = "858cf5b3-aa0a-47a6-9b40-4851fd0afa94",
            ["Graph:ChangeNotificationClientState"] = "integration-client-state",
            // Production requires the Glass's adapter settings
            // to start. Reserved test origins; no provider call is made by
            // composing them.
            ["Glass:MarketValueAssessorBaseUri"] = "https://mva.test/",
            ["Glass:EstimatorBaseUri"] = "https://ere.test/",
            ["Glass:CallbackBaseUri"] = "https://pegasus.test/",
            ["Glass:RepairProfileId"] = "4063",
            ["Glass:AutomationAccount:Username"] = "automation-test",
            ["Glass:AutomationAccount:Password"] = "synthetic-automation-password",
            // Experian's endpoints are settings; the integrations' logins are
            // the database's.
            ["Experian:BaseUri"] = "https://sandbox-uk-api.experian.com/ukci/automotive",
            ["Experian:TokenUri"] = "https://sandbox-uk-api.experian.com/oauth2/v1/token",
            ["GitHub:ProblemReports:Token"] = "inert-test-token",
            ["GitHub:ProblemReports:Repository"] = "example/private-problem-reports",
            // The startup warm-up reads in the background; a test host skips
            // it so readiness answers for the database alone.
            ["Startup:Warmup"] = "false"
        };
        foreach (var setting in settings)
        {
            effectiveSettings[setting.Key] = setting.Value;
        }

        builder.UseEnvironment(environment);
        foreach (var setting in effectiveSettings.Where(setting => setting.Value is not null))
        {
            builder.UseSetting(setting.Key, setting.Value);
        }
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(effectiveSettings));
        builder.ConfigureServices(services =>
        {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
        });
    }
}
