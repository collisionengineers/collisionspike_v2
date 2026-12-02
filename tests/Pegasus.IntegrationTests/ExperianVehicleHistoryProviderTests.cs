using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;
using Pegasus.Infrastructure.Experian;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Experian as the vehicle history check: the password-grant
/// sign-in and its cached token, the condition-only Custom Search, the
/// write-off records without the removed ones, Experian's own "not
/// found", and the one answer — unavailable — every other failure
/// gives, with the credentials, token and registration kept out of
/// every URL and log.
/// </summary>
public sealed class ExperianVehicleHistoryProviderTests
{
    private const string BaseUri = "https://sandbox-uk-api.experian.com/ukci/automotive";
    private const string TokenUri = "https://sandbox-uk-api.experian.com/oauth2/v1/token";
    private const string ClientId = "synthetic-client-id";
    private const string ClientSecret = "synthetic-client-secret";
    private const string Username = "synthetic-user";
    private const string Password = "synthetic-experian-password";
    private const string AccessToken = "synthetic-access-token";
    private const string Registration = "AB12CDE";

    private static readonly DateTimeOffset Now = new(2026, 11, 6, 10, 0, 0, TimeSpan.Zero);

    private const string Token = $$$"""{"access_token":"{{{AccessToken}}}","expires_in":"1800","token_type":"Bearer"}""";

    private const string CleanVehicle = """{"vehicle":{"summary":{"vrm":"AB12CDE"},"provenance":{"condition":[]}}}""";

    [Fact]
    public async Task ACleanVehicleSignsInWithThePasswordGrantAndAsksForConditionOnly()
    {
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, CleanVehicle));

        var result = await harness.Provider.CheckAsync(Registration, default);

        Assert.True(result.VehicleFound);
        Assert.Empty(result.WriteOffs);
        Assert.Equal(2, harness.Requests.Count);

        var token = harness.Requests[0];
        Assert.Equal(HttpMethod.Post, token.Method);
        Assert.Equal(new Uri(TokenUri), token.Uri);
        Assert.Equal("password", Assert.Single(token.Headers["Grant_type"]));
        using (var body = JsonDocument.Parse(token.Body!))
        {
            Assert.Equal(Username, body.RootElement.GetProperty("username").GetString());
            Assert.Equal(Password, body.RootElement.GetProperty("password").GetString());
            Assert.Equal(ClientId, body.RootElement.GetProperty("client_id").GetString());
            Assert.Equal(ClientSecret, body.RootElement.GetProperty("client_secret").GetString());
        }

        var vehicle = harness.Requests[1];
        Assert.Equal(HttpMethod.Post, vehicle.Method);
        Assert.Equal(new Uri(BaseUri + "/v2/vehicle/"), vehicle.Uri);
        Assert.Equal("Bearer " + AccessToken, vehicle.Authorization);
        Assert.Equal("""{"vrm":"AB12CDE","data":{"condition":true}}""", vehicle.Body);
        Assert.DoesNotContain(Registration, vehicle.Uri.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteOffsAreCarriedWithoutTheRemovedOnes()
    {
        const string answer = """
            {"vehicle":{"provenance":{"condition":[
              {"losstype":"Category S","status":"Written off","theftindicator":"NOT STOLEN","causeofdamage":"A","lossdate":"2021-03-12T00:00:00","insurername":"Aviva","claimnumber":"123456"},
              {"losstype":"Category N","causeofdamage":"F","lossdate":"2019-01-02T00:00:00","insurername":"Direct Line","dateremoved":"2019-06-01T00:00:00"},
              {"status":"Category C","causeofdamage":"Z"}
            ]}}}
            """;
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, answer));

        var result = await harness.Provider.CheckAsync(Registration, default);

        Assert.True(result.VehicleFound);
        Assert.Collection(
            result.WriteOffs,
            first => Assert.Equal(new VehicleWriteOffRecord("Category S", "NOT STOLEN", new DateOnly(2021, 3, 12)), first),
            second => Assert.Equal(new VehicleWriteOffRecord("Category C", null, null), second));
    }

    [Fact]
    public async Task TheTokenIsReusedWhileItHasAMinuteLeftAndRenewedAfter()
    {
        var clock = new MovingClock(Now);
        var harness = Harness.Create(
            vehicle: _ => Json(HttpStatusCode.OK, CleanVehicle),
            token: () => Json(HttpStatusCode.OK, """{"access_token":"t","expires_in":120}"""),
            clock: clock);

        await harness.Provider.CheckAsync(Registration, default);
        clock.UtcNow = Now.AddSeconds(30);
        await harness.Provider.CheckAsync(Registration, default);
        Assert.Equal(1, harness.TokenRequests);

        clock.UtcNow = Now.AddSeconds(61);
        await harness.Provider.CheckAsync(Registration, default);
        Assert.Equal(2, harness.TokenRequests);
    }

    /// <summary>
    /// A replaced login is used on the next check: the token kept for the
    /// login's old generation is not reused, however long it has left.
    /// </summary>
    [Fact]
    public async Task ATokenKeptForAnOlderGenerationOfTheLoginIsNotReused()
    {
        long generation = 1;
        var harness = Harness.Create(
            vehicle: _ => Json(HttpStatusCode.OK, CleanVehicle),
            account: _ => Task.FromResult(Account(generation)));

        await harness.Provider.CheckAsync(Registration, default);
        await harness.Provider.CheckAsync(Registration, default);
        Assert.Equal(1, harness.TokenRequests);

        generation = 2;
        await harness.Provider.CheckAsync(Registration, default);
        Assert.Equal(2, harness.TokenRequests);
    }

    [Fact]
    public async Task ATokenExperianRefusesIsRenewedOnce()
    {
        var calls = 0;
        var harness = Harness.Create(vehicle: _ => ++calls == 1
            ? Json(HttpStatusCode.Unauthorized, "{}")
            : Json(HttpStatusCode.OK, CleanVehicle));

        var result = await harness.Provider.CheckAsync(Registration, default);

        Assert.True(result.VehicleFound);
        Assert.Equal(2, harness.TokenRequests);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ExperiansOwnNotFoundIsItsAnswer()
    {
        var harness = Harness.Create(vehicle: _ => Json(
            HttpStatusCode.NotFound,
            """{"detail":"No vehicle found","errors":{"error":"Vehicle not found"},"status":404,"title":"Not Found"}"""));

        var result = await harness.Provider.CheckAsync(Registration, default);

        Assert.False(result.VehicleFound);
        Assert.Contains(harness.Logger.Messages, message => message.Contains("experian.history.not_found", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "experian.history.provider_failed")]
    [InlineData(HttpStatusCode.BadRequest, "experian.history.rejected")]
    [InlineData(HttpStatusCode.Forbidden, "experian.history.forbidden")]
    [InlineData(HttpStatusCode.TooManyRequests, "experian.history.throttled")]
    [InlineData(HttpStatusCode.InternalServerError, "experian.history.provider_failed")]
    public async Task EveryOtherRefusalIsUnavailableAndLoggedByCode(HttpStatusCode status, string code)
    {
        // A 404 without Experian's error body is a gateway's, not Experian's answer.
        var harness = Harness.Create(vehicle: _ => Json(status, "<html>refused</html>"));

        await Assert.ThrowsAsync<VehicleHistoryCheckUnavailableException>(() =>
            harness.Provider.CheckAsync(Registration, default));

        Assert.Contains(harness.Logger.Messages, message =>
            message.Contains(code, StringComparison.Ordinal) && message.Contains("stage=vehicle", StringComparison.Ordinal));
        harness.AssertNothingSecretLogged();
    }

    [Fact]
    public async Task ARefusedSignInIsUnavailable()
    {
        var harness = Harness.Create(
            vehicle: _ => Json(HttpStatusCode.OK, CleanVehicle),
            token: () => Json(HttpStatusCode.Unauthorized, """{"error":"invalid_grant"}"""));

        await Assert.ThrowsAsync<VehicleHistoryCheckUnavailableException>(() =>
            harness.Provider.CheckAsync(Registration, default));

        Assert.Single(harness.Requests);
        Assert.Contains(harness.Logger.Messages, message =>
            message.Contains("experian.history.forbidden", StringComparison.Ordinal) && message.Contains("stage=token", StringComparison.Ordinal));
        harness.AssertNothingSecretLogged();
    }

    [Fact]
    public async Task AnUnreadableAnswerIsUnavailable()
    {
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, "not json"));

        await Assert.ThrowsAsync<VehicleHistoryCheckUnavailableException>(() =>
            harness.Provider.CheckAsync(Registration, default));

        Assert.Contains(harness.Logger.Messages, message => message.Contains("experian.history.unreadable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARefusalOfTheConditionRecordsIsUnavailableNotClean()
    {
        // UAT's answer to the CAP account on 18 November 2026: the vehicle, no
        // provenance block, and message 100 refusing the condition records.
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, """
            {"messages":[{"id":"13","title":"Plate Change"},{"id":"100","title":"Permission to view ConditionRecords was denied"}],
             "vehicle":{"summary":{"vrm":"AB12CDE"}}}
            """));

        await Assert.ThrowsAsync<VehicleHistoryCheckUnavailableException>(() =>
            harness.Provider.CheckAsync(Registration, default));

        Assert.Contains(harness.Logger.Messages, message =>
            message.Contains("experian.history.unreadable", StringComparison.Ordinal)
            && message.Contains("condition=refused messages=13,100", StringComparison.Ordinal));
        harness.AssertNothingSecretLogged();
    }

    /// <summary>
    /// Experian leaves the condition block out for a vehicle with no records
    /// (UAT, 20 November 2026: SW15CWX, SC15ZXZ and MT73GGO answered the
    /// vehicle alone, with no messages), so that answer is clean.
    /// </summary>
    [Fact]
    public async Task AnAnswerWithoutAConditionBlockOrRefusalIsClean()
    {
        var harness = Harness.Create(vehicle: _ => Json(
            HttpStatusCode.OK,
            """{"instance":"rrt-1","vehicle":{"status":{"scrapped":"NotScrapped"},"summary":{"vrm":"AB12CDE"}}}"""));

        var result = await harness.Provider.CheckAsync(Registration, default);

        Assert.True(result.VehicleFound);
        Assert.Empty(result.WriteOffs);
        Assert.False(result.PlateChangeOnRecord);
    }

    /// <summary>
    /// Message 13 is a plate change on record (UAT, 20 November 2026,
    /// PF15UJM), carried without the PlateChanges block. Its refusal, when
    /// plate changes were asked for, does not make the write-off answer
    /// unavailable.
    /// </summary>
    [Fact]
    public async Task APlateChangeMessageIsCarriedAndAnotherBlocksRefusalIsNotUnavailable()
    {
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, """
            {"messages":[{"id":"13","title":"Plate Change","guidance":"See plate change details"},{"id":"100","title":"Permission to view PlateChanges was denied"}],
             "vehicle":{"summary":{"vrm":"AB12CDE"}}}
            """));

        var result = await harness.Provider.CheckAsync(Registration, default);

        Assert.True(result.VehicleFound);
        Assert.Empty(result.WriteOffs);
        Assert.True(result.PlateChangeOnRecord);
    }

    /// <summary>
    /// A populated answer as UAT gave it for OV08ESN on 20 November 2026: the
    /// record names its category in <c>status</c>, and message 53 beside it
    /// changes nothing.
    /// </summary>
    [Fact]
    public async Task ARecordWithAnInformationMessageIsCarried()
    {
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, """
            {"messages":[{"id":"53","title":"Total Loss Claim, Non Structural Damage"}],
             "vehicle":{"provenance":{"condition":[
               {"losstype":null,"status":"CAT N NON STRUCTURAL DAMAGE","theftindicator":"NOT STOLEN","lossdate":"2025-09-06T00:00:00Z","causeofdamage":"A","dateremoved":null,"insurername":"First Central Underwriting Lim","claimnumber":"Redacted"}
             ]}}}
            """));

        var result = await harness.Provider.CheckAsync(Registration, default);

        Assert.Equal(
            new VehicleWriteOffRecord("CAT N NON STRUCTURAL DAMAGE", "NOT STOLEN", new DateOnly(2025, 9, 6)),
            Assert.Single(result.WriteOffs));
        Assert.False(result.PlateChangeOnRecord);
        Assert.Null(result.ImportedFromOutsideEu);
        Assert.False(result.NoDvlaRegistration);
    }

    /// <summary>
    /// BP60XUK as UAT answered it on 20 November 2026: message 20 and
    /// <c>status.imported</c> "NonEU", with the summary's first UK
    /// registration and manufacture dates.
    /// </summary>
    [Fact]
    public async Task AnImportFromOutsideTheEuCarriesItsYears()
    {
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, """
            {"messages":[{"id":"20","title":"Vehicle Imported From Outside EU","guidance":"See the additional DVLA data"}],
             "vehicle":{"status":{"imported":"NonEU"},
                        "summary":{"dateoffirstreginuk":"2020-10-06T00:00:00Z","dateofmanufacture":"2010-12-31T00:00:00Z","yearofmanufacture":null}}}
            """));

        var result = await harness.Provider.CheckAsync(Registration, default);

        Assert.Equal(new VehicleImportRecord(2020, 2010), result.ImportedFromOutsideEu);
        Assert.Empty(result.WriteOffs);
    }

    /// <summary>LW15GWG-like: the status alone marks the import, without message 20.</summary>
    [Fact]
    public async Task TheImportStatusAloneIsAnImport()
    {
        var harness = Harness.Create(vehicle: _ => Json(
            HttpStatusCode.OK,
            """{"vehicle":{"status":{"imported":"NonEU"},"summary":{"yearofmanufacture":2015}}}"""));

        var result = await harness.Provider.CheckAsync(Registration, default);

        Assert.Equal(new VehicleImportRecord(null, 2015), result.ImportedFromOutsideEu);
    }

    /// <summary>AB12ABC as UAT answered it on 20 November 2026: message 29.</summary>
    [Fact]
    public async Task NoDvlaRegistrationIsCarried()
    {
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, """
            {"messages":[{"id":"29","title":"No DVLA Registration"}],
             "vehicle":{"status":{"imported":"NotImported"},"summary":{"vrm":"AB12ABC"}}}
            """));

        var result = await harness.Provider.CheckAsync(Registration, default);

        Assert.True(result.NoDvlaRegistration);
        Assert.Null(result.ImportedFromOutsideEu);
        Assert.Empty(result.WriteOffs);
    }

    [Fact]
    public async Task AConditionBlockThatIsNotAListIsUnavailable()
    {
        var harness = Harness.Create(vehicle: _ => Json(
            HttpStatusCode.OK,
            """{"vehicle":{"provenance":{"condition":"none"}}}"""));

        await Assert.ThrowsAsync<VehicleHistoryCheckUnavailableException>(() =>
            harness.Provider.CheckAsync(Registration, default));

        Assert.Contains(harness.Logger.Messages, message => message.Contains("condition=unreadable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATransportFailureIsUnavailable()
    {
        var harness = Harness.Create(vehicle: _ => throw new HttpRequestException("connection reset"));

        await Assert.ThrowsAsync<VehicleHistoryCheckUnavailableException>(() =>
            harness.Provider.CheckAsync(Registration, default));

        Assert.Contains(harness.Logger.Messages, message => message.Contains("experian.history.transport", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALoginNotSetIsUnavailableBeforeAnyCall()
    {
        var harness = Harness.Create(
            vehicle: _ => Json(HttpStatusCode.OK, CleanVehicle),
            account: _ => Task.FromResult(ExperianAccount.Create(null, Setting)));

        await Assert.ThrowsAsync<VehicleHistoryCheckUnavailableException>(() =>
            harness.Provider.CheckAsync(Registration, default));

        Assert.Empty(harness.Requests);
        Assert.Contains(harness.Logger.Messages, message =>
            message.Contains("experian.history.configuration", StringComparison.Ordinal)
            && message.Contains("The Experian login is not set.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http://sandbox-uk-api.experian.com/ukci/automotive")]
    [InlineData("https://experian.example.test/ukci/automotive")]
    [InlineData("https://user@sandbox-uk-api.experian.com/ukci/automotive")]
    public void TheAccountRefusesAnAddressThatIsNotHttpsExperian(string baseUri)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ExperianAccount.Create(
                Login(),
                key => key == "Experian:BaseUri" ? baseUri : Setting(key)));

        Assert.Equal("Experian:BaseUri must be an HTTPS Experian address.", exception.Message);
        Assert.Equal(nameof(ExperianAccount), Account(1).ToString());
    }

    [Fact]
    public void TheAccountRefusesABlankOrControlValueAndAnotherIntegrationsLogin()
    {
        Assert.Throws<InvalidOperationException>(() => ExperianAccount.Create(
            TestIntegrationLogins.Experian(IntegrationLogin.ExperianHistory, ClientId, " ", Username, Password),
            Setting));
        Assert.Throws<InvalidOperationException>(() => ExperianAccount.Create(
            TestIntegrationLogins.Experian(IntegrationLogin.ExperianHistory, ClientId, ClientSecret, Username, "pass\nword"),
            Setting));
        Assert.Throws<InvalidOperationException>(() => ExperianAccount.Create(
            TestIntegrationLogins.Glass(Username, Password),
            Setting));

        var account = ExperianAccount.Create(
            TestIntegrationLogins.Experian(IntegrationLogin.ExperianHistory, $" {ClientId} ", ClientSecret, $" {Username} ", $" {Password} ", generation: 4),
            Setting);
        Assert.Equal(ClientId, account.ClientId);
        Assert.Equal(Username, account.Username);
        Assert.Equal($" {Password} ", account.Password);
        Assert.Equal(4, account.Generation);
    }

    private static string? Setting(string key) => key switch
    {
        "Experian:BaseUri" => BaseUri,
        "Experian:TokenUri" => TokenUri,
        _ => null,
    };

    private static Pegasus.Infrastructure.IntegrationLoginMaterial Login(long generation = 1) =>
        TestIntegrationLogins.Experian(IntegrationLogin.ExperianHistory, ClientId, ClientSecret, Username, Password, generation);

    private static ExperianAccount Account(long generation) => ExperianAccount.Create(Login(generation), Setting);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        CazanaGuideValuationProviderTests.Json(status, body);

    private sealed record RecordedRequest(
        HttpMethod Method,
        Uri Uri,
        string? Authorization,
        IReadOnlyDictionary<string, string[]> Headers,
        string? Body);

    private sealed class Harness(
        ExperianVehicleHistoryProvider provider,
        CapturingLogger logger,
        List<RecordedRequest> requests)
    {
        public ExperianVehicleHistoryProvider Provider { get; } = provider;

        public CapturingLogger Logger { get; } = logger;

        public List<RecordedRequest> Requests { get; } = requests;

        public int TokenRequests => Requests.Count(request => request.Uri == new Uri(TokenUri));

        public static Harness Create(
            Func<HttpRequestMessage, HttpResponseMessage> vehicle,
            Func<HttpResponseMessage>? token = null,
            Func<CancellationToken, Task<ExperianAccount>>? account = null,
            TimeProvider? clock = null)
        {
            var requests = new List<RecordedRequest>();
            var logger = new CapturingLogger();
            return new(
                new ExperianVehicleHistoryProvider(
                    new ExperianClient(
                        new ScriptedClientFactory(new CazanaGuideValuationProviderTests.Answering(async request =>
                        {
                            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
                            requests.Add(new(
                                request.Method,
                                request.RequestUri!,
                                request.Headers.Authorization?.ToString(),
                                request.Headers.ToDictionary(header => header.Key, header => header.Value.ToArray(), StringComparer.OrdinalIgnoreCase),
                                body));
                            return request.RequestUri == new Uri(TokenUri)
                                ? token?.Invoke() ?? Json(HttpStatusCode.OK, Token)
                                : vehicle(request);
                        })),
                        account ?? (_ => Task.FromResult(Account(1))),
                        clock ?? new MovingClock(Now)),
                    logger),
                logger,
                requests);
        }

        public void AssertNothingSecretLogged()
        {
            foreach (var message in Logger.Messages)
            {
                Assert.DoesNotContain(Password, message, StringComparison.Ordinal);
                Assert.DoesNotContain(ClientSecret, message, StringComparison.Ordinal);
                Assert.DoesNotContain(AccessToken, message, StringComparison.Ordinal);
                Assert.DoesNotContain(Registration, message, StringComparison.Ordinal);
            }
        }
    }

    private sealed class MovingClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class CapturingLogger : ILogger<ExperianVehicleHistoryProvider>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
