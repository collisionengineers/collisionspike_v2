using System.Data.Common;
using System.Net;
using Microsoft.AspNetCore.Routing;
using Pegasus.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class LocalIntakeAccessTests
{
    public static TheoryData<string, bool?> DeniedConfigurations => new()
    {
        { "Development", null },
        { "Development", false }
    };

    [Theory]
    [MemberData(nameof(DeniedConfigurations))]
    public async Task DisabledLocalIntakeReturnsNotFoundWithoutPersistence(
        string environment,
        bool? featureEnabled)
    {
        using var factory = new IntakeWebApplicationFactory(environment, featureEnabled);
        using var client = IntakeWebDriver.CreateClient(factory);

        foreach (var path in new[]
                 {
                      "/Received",
                     $"/Received/{Guid.NewGuid()}/Source",
                     // Retained mail exists only where polling is composed, so the
                     // mail workspace is behind the same gate.
                     "/Inbox",
                     $"/Inbox/{Guid.NewGuid()}"
                 })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        // The gate is on the path, so a POST is refused before any handler is
        // selected. This used to name handler=ReceiveIntake, which stopped
        // existing when manual upload moved to /Upload.
        using var uploadMultipart = new MultipartFormDataContent();
        using var uploadPost = await client.PostAsync("/Received", uploadMultipart);
        Assert.Equal(HttpStatusCode.NotFound, uploadPost.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync();
        try
        {
            Assert.Equal(0, await CountRowsIfPresentAsync(connection, DatabaseTable.IntakeReceipts));
            Assert.Equal(0, await CountRowsIfPresentAsync(connection, DatabaseTable.PrincipalYearCounters));
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    [Theory]
    [InlineData(
        "DevelopmentOffline",
        false,
        "The DevelopmentOffline runtime profile is permitted only in the Development environment.")]
    [InlineData(
        "Production",
        true,
        "Features:LocalIntake requires the DevelopmentOffline runtime profile.")]
    public void ProductionRejectsDevelopmentOnlyConfigurationBeforeAuthenticationStartup(
        string runtimeProfile,
        bool localIntakeEnabled,
        string expectedMessage)
    {
        using var factory = new ConfiguredWebApplicationFactory(
            "Production",
            new Dictionary<string, string?>
            {
                ["Runtime:Profile"] = runtimeProfile,
                ["ConnectionStrings:Pegasus"] =
                    $"Server=(localdb)\\MSSQLLocalDB;Database=Pegasus_InvalidRuntimeProfile_{Guid.NewGuid():N};" +
                    "Integrated Security=true;Encrypt=false",
                ["Features:LocalIntake"] = localIntakeEnabled.ToString()
            });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var configurationException = Assert.IsType<InvalidOperationException>(exception.GetBaseException());

        Assert.Equal(expectedMessage, configurationException.Message);
    }

    [Theory]
    [InlineData("Box:BaseUri")]
    [InlineData("Box:UploadUri")]
    [InlineData("Box:RootFolderId")]
    [InlineData("Box:HoldingFolderId")]
    [InlineData("Box:ConfigJson")]
    [InlineData("Box:ClientSecret")]
    [InlineData("Glass:MarketValueAssessorBaseUri")]
    [InlineData("Glass:EstimatorBaseUri")]
    [InlineData("Glass:CallbackBaseUri")]
    [InlineData("Glass:RepairProfileId")]
    [InlineData("Glass:AutomationAccount:Username")]
    [InlineData("Glass:AutomationAccount:Password")]
    [InlineData("Experian:BaseUri")]
    [InlineData("Experian:TokenUri")]
    [InlineData("GitHub:ProblemReports:Token")]
    [InlineData("GitHub:ProblemReports:Repository")]
    public void ProductionFailsClosedWithoutTheExternalConfigurationItComposes(string missingKey)
    {
        // Production now composes Box-backed custody and managed document content,
        // so a missing Box setting must stop startup rather than silently leaving
        // the staff document surface unavailable.
        var configuration = new Dictionary<string, string?>
        {
            ["Runtime:Profile"] = "Production",
            ["ConnectionStrings:Pegasus"] =
                $"Server=(localdb)\\MSSQLLocalDB;Database=Pegasus_MissingBox_{Guid.NewGuid():N};" +
                "Integrated Security=true;Encrypt=false",
            ["AzureIdentity:WebClientId"] = Guid.NewGuid().ToString("D"),
            ["CustodyStorage:ServiceUri"] = "https://pegasuscustody.blob.core.windows.net/",
            ["Graph:BaseUri"] = "https://graph.microsoft.com/v1.0/",
            ["Graph:TenantId"] = "858cf5b3-aa0a-47a6-9b40-4851fd0afa94",
            ["Graph:ChangeNotificationClientState"] = "integration-client-state",
            ["Box:BaseUri"] = "https://api.box.com/2.0/",
            ["Box:UploadUri"] = "https://upload.box.com/api/2.0/",
            ["Box:RootFolderId"] = "405543781910",
            ["Box:HoldingFolderId"] = "test-holding-folder",
            ["Box:ConfigJson"] = "{}",
            ["Box:ClientSecret"] = "client-secret",
            ["Glass:MarketValueAssessorBaseUri"] = "https://mva.test/",
            ["Glass:EstimatorBaseUri"] = "https://ere.test/",
            ["Glass:CallbackBaseUri"] = "https://pegasus.test/",
            ["Glass:RepairProfileId"] = "4063",
            ["Glass:AutomationAccount:Username"] = "automation-test",
            ["Glass:AutomationAccount:Password"] = "synthetic-automation-password",
            ["Experian:BaseUri"] = "https://sandbox-uk-api.experian.com/ukci/automotive",
            ["Experian:TokenUri"] = "https://sandbox-uk-api.experian.com/oauth2/v1/token",
            ["GitHub:ProblemReports:Token"] = "inert-test-token",
            ["GitHub:ProblemReports:Repository"] = "example/private-problem-reports"
        };
        configuration[missingKey] = null;

        using var factory = new ConfiguredWebApplicationFactory("Production", configuration);

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var configurationException = Assert.IsType<InvalidOperationException>(exception.GetBaseException());

        Assert.Equal(
            $"{missingKey} is required for the Production runtime profile.",
            configurationException.Message);
    }

    private static async Task<long> CountRowsIfPresentAsync(DbConnection connection, DatabaseTable table)
    {
        await using var existenceCommand = connection.CreateCommand();
        existenceCommand.CommandText = "SELECT COUNT(*) FROM sys.tables WHERE name = @name";
        var parameter = existenceCommand.CreateParameter();
        parameter.ParameterName = "@name";
        parameter.Value = table switch
        {
            DatabaseTable.IntakeReceipts => "IntakeReceipts",
            DatabaseTable.PrincipalYearCounters => "PrincipalYearCounters",
            _ => throw new ArgumentOutOfRangeException(nameof(table))
        };
        existenceCommand.Parameters.Add(parameter);
        if (Convert.ToInt64(await existenceCommand.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 0)
        {
            return 0;
        }

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = table switch
        {
            DatabaseTable.IntakeReceipts => "SELECT COUNT(*) FROM IntakeReceipts",
            DatabaseTable.PrincipalYearCounters => "SELECT COUNT(*) FROM PrincipalYearCounters",
            _ => throw new ArgumentOutOfRangeException(nameof(table))
        };
        return Convert.ToInt64(await countCommand.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private enum DatabaseTable
    {
        IntakeReceipts,
        PrincipalYearCounters
    }
}
