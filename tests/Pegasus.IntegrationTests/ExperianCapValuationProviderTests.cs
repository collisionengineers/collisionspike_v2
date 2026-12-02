using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Experian;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// CAP as a guide valuation source through Experian: the
/// CAP-valuation Custom Search at the Case's mileage in whole miles, CAP's
/// retail and clean as the card's retail and trade, the current month
/// whatever month was asked, Experian's own "not found" as no data,
/// an answer without CAP's figures as CAP not valuing the vehicle
/// for Experian's reason and every other failure as unavailable,
/// nothing but figures on the
/// quote, and the account of its own it signs in with, apart from
/// the vehicle history check's.
/// </summary>
public sealed class ExperianCapValuationProviderTests
{
    private const string BaseUri = "https://sandbox-uk-api.experian.com/ukci/automotive";
    private const string TokenUri = "https://sandbox-uk-api.experian.com/oauth2/v1/token";
    private const string ClientSecret = "synthetic-client-secret";
    private const string Password = "synthetic-experian-password";
    private const string AccessToken = "synthetic-access-token";
    private const string Registration = "AB12CDE";

    // 19 November 2026, London.
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly CurrentMonth = new(2026, 11, 1);

    private const string Token = $$$"""{"access_token":"{{{AccessToken}}}","expires_in":"1800","token_type":"Bearer"}""";

    private const string Valued = """
        {"vehicle":{"summary":{"vrm":"AB12CDE"},"valuations":{"cap":{"valuation":
          {"retail":9450,"clean":7800,"average":7300,"below":6500,"valuationmileage":41000}}}}}
        """;

    [Fact]
    public async Task ACapValuationAsksAtTheCasesMileageAndAnswersRetailAndCleanForTheCurrentMonth()
    {
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, Valued));

        // An earlier month is asked; CAP is valued only as it stands today.
        var quote = await harness.Provider.GetAsync(Request(new DateOnly(2026, 8, 1)), default);

        Assert.Equal(ValuationSource.Cap, harness.Provider.Source);
        Assert.Equal(9_450m, quote.RetailValue);
        Assert.Equal(7_800m, quote.TradeValue);
        Assert.Equal(CurrentMonth, quote.GuideMonth);
        Assert.Equal(41_000L, quote.Mileage);
        Assert.Null(quote.Report);
        Assert.Null(quote.Vin);

        Assert.Equal(2, harness.Requests.Count);
        var vehicle = harness.Requests[1];
        Assert.Equal(HttpMethod.Post, vehicle.Method);
        Assert.Equal(new Uri(BaseUri + "/v2/vehicle/"), vehicle.Uri);
        Assert.Equal("Bearer " + AccessToken, vehicle.Authorization);
        Assert.Equal(
            """{"vrm":"AB12CDE","currentmileage":41000,"data":{"cap":{"valuation":true}}}""",
            vehicle.Body);
        Assert.DoesNotContain(Registration, vehicle.Uri.AbsoluteUri, StringComparison.Ordinal);
        Assert.Empty(harness.Logger.Messages);
    }

    [Fact]
    public async Task AKilometreReadingIsAskedInWholeMiles()
    {
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, Valued));

        var quote = await harness.Provider.GetAsync(Request(CurrentMonth, mileage: 100_000, unit: "km"), default);

        Assert.Contains("\"currentmileage\":62137,", harness.Requests[1].Body, StringComparison.Ordinal);
        // The quote stands for the Case's own reading.
        Assert.Equal(100_000L, quote.Mileage);
    }

    [Fact]
    public async Task AnUnreadableMileageUnitIsUnavailableAndAsksNothing()
    {
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, Valued));

        await Assert.ThrowsAsync<GuideValuationProviderUnavailableException>(() =>
            harness.Provider.GetAsync(Request(CurrentMonth, unit: "furlongs"), default));

        Assert.Empty(harness.Requests);
        Assert.Contains(harness.Logger.Messages, message =>
            message.Contains("experian.cap.mileage_unit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExperiansOwnNotFoundIsNoDataForTheRegistration()
    {
        var harness = Harness.Create(vehicle: _ => Json(
            HttpStatusCode.NotFound,
            """{"detail":"Vehicle not found","errors":{"error":"Vehicle not found on database"},"status":404,"title":"Not Found"}"""));

        var notValued = await Assert.ThrowsAsync<GuideValuationNotValuedException>(() =>
            harness.Provider.GetAsync(Request(CurrentMonth), default));

        Assert.Equal(ValuationSource.Cap, notValued.ValuationSource);
        Assert.Equal(GuideValuationNotValuedReason.NoVehicleData, notValued.Reason);
        Assert.Contains(harness.Logger.Messages, message =>
            message.Contains("experian.cap.not_found", StringComparison.Ordinal));
        harness.AssertNothingSecretLogged();
    }

    /// <summary>
    /// An answer that names the vehicle but not CAP's two figures has not
    /// valued it, and is never a card of blanks or zeroes: CAP cannot value
    /// it, for the reason Experian's messages give. 108 is a mileage
    /// too high, 109 one too low, and 107 or anything else, a permission
    /// refusal aside, is CAP declining it. The log names Experian's message ids.
    /// </summary>
    [Theory]
    [InlineData("unable-107", GuideValuationNotValuedReason.Declined, "valuation=absent messages=107,110")]
    [InlineData("too-high-108", GuideValuationNotValuedReason.MileageTooHigh, "valuation=absent messages=13,108")]
    [InlineData("too-low-109", GuideValuationNotValuedReason.MileageTooLow, "valuation=absent messages=109")]
    [InlineData("void-85", GuideValuationNotValuedReason.Declined, "valuation=absent messages=85")]
    [InlineData("unable-with-permission", GuideValuationNotValuedReason.Declined, "valuation=absent messages=100,107")]
    [InlineData("cap-without-valuation", GuideValuationNotValuedReason.Declined, "valuation=absent")]
    [InlineData("retail-only", GuideValuationNotValuedReason.Declined, "figures=absent")]
    [InlineData("zero-figures", GuideValuationNotValuedReason.Declined, "figures=absent")]
    public async Task AnAnswerWithoutCapsFiguresIsNotValuedForExperiansReason(
        string shape, GuideValuationNotValuedReason reason, string detail)
    {
        // Named rows: the answers are too long to tell apart in a test name.
        var answer = shape switch
        {
            "unable-107" => Refused("""{"id":"107","title":"CAP is unable to provide a valuation for this vehicle"},{"id":"110"}"""),
            "too-high-108" => Refused("""{"id":"13","title":"Plate Change"},{"id":"108","title":"Mileage supplied is too high to provide a CAP valuation"}"""),
            "too-low-109" => Refused("""{"id":"109","title":"Mileage supplied is too low to provide a CAP valuation"}"""),
            "void-85" => Refused("""{"id":"85","title":"Void VRM"}"""),
            "unable-with-permission" => Refused("""{"id":"100","title":"Permission"},{"id":"107"}"""),
            "cap-without-valuation" => """{"vehicle":{"valuations":{"cap":{"messages":["No valuation"]}}}}""",
            "retail-only" => """{"vehicle":{"valuations":{"cap":{"valuation":{"retail":9450}}}}}""",
            _ => """{"vehicle":{"valuations":{"cap":{"valuation":{"retail":0,"clean":0}}}}}""",
        };
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, answer));

        var notValued = await Assert.ThrowsAsync<GuideValuationNotValuedException>(() =>
            harness.Provider.GetAsync(Request(CurrentMonth), default));

        Assert.Equal(ValuationSource.Cap, notValued.ValuationSource);
        Assert.Equal(reason, notValued.Reason);
        Assert.Contains(harness.Logger.Messages, message =>
            message.Contains("experian.cap.not_valued", StringComparison.Ordinal)
            && message.Contains("reason=" + reason, StringComparison.Ordinal)
            && message.Contains(detail, StringComparison.Ordinal));
        harness.AssertNothingSecretLogged();

        static string Refused(string messages) =>
            """{"vehicle":{"summary":{"vrm":"AB12CDE"}},"messages":[""" + messages + "]}";
    }

    /// <summary>
    /// A permission refusal without 107, or an answer naming no vehicle, is
    /// not CAP declining the vehicle: it is unavailable, logged with
    /// Experian's message ids.
    /// </summary>
    [Theory]
    [InlineData("permission-message", "valuation=absent messages=100")]
    [InlineData("no-vehicle", "vehicle=absent")]
    public async Task APermissionRefusalOrNoVehicleIsUnavailable(string shape, string detail)
    {
        var answer = shape == "permission-message"
            ? """{"vehicle":{"summary":{"vrm":"AB12CDE"}},"messages":[{"id":"100","title":"Permission"}]}"""
            : """{"messages":[]}""";
        var harness = Harness.Create(vehicle: _ => Json(HttpStatusCode.OK, answer));

        await Assert.ThrowsAsync<GuideValuationProviderUnavailableException>(() =>
            harness.Provider.GetAsync(Request(CurrentMonth), default));

        Assert.Contains(harness.Logger.Messages, message =>
            message.Contains("experian.cap.unreadable", StringComparison.Ordinal)
            && message.Contains(detail, StringComparison.Ordinal));
        harness.AssertNothingSecretLogged();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "experian.cap.provider_failed")]
    [InlineData(HttpStatusCode.BadRequest, "experian.cap.rejected")]
    [InlineData(HttpStatusCode.Forbidden, "experian.cap.forbidden")]
    [InlineData(HttpStatusCode.TooManyRequests, "experian.cap.throttled")]
    [InlineData(HttpStatusCode.InternalServerError, "experian.cap.provider_failed")]
    public async Task EveryOtherRefusalIsUnavailableAndLoggedByCode(HttpStatusCode status, string code)
    {
        // A 404 without Experian's error body is a gateway's, not Experian's answer.
        var harness = Harness.Create(vehicle: _ => Json(status, "<html>refused</html>"));

        await Assert.ThrowsAsync<GuideValuationProviderUnavailableException>(() =>
            harness.Provider.GetAsync(Request(CurrentMonth), default));

        Assert.Contains(harness.Logger.Messages, message =>
            message.Contains(code, StringComparison.Ordinal) && message.Contains("stage=vehicle", StringComparison.Ordinal));
        harness.AssertNothingSecretLogged();
    }

    [Fact]
    public async Task ATokenExperianRefusesIsRenewedOnce()
    {
        var calls = 0;
        var harness = Harness.Create(vehicle: _ => ++calls == 1
            ? Json(HttpStatusCode.Unauthorized, "{}")
            : Json(HttpStatusCode.OK, Valued));

        var quote = await harness.Provider.GetAsync(Request(CurrentMonth), default);

        Assert.Equal(9_450m, quote.RetailValue);
        Assert.Equal(2, harness.TokenRequests);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ALoginNotSetIsUnavailableBeforeAnyCall()
    {
        var harness = Harness.Create(
            vehicle: _ => Json(HttpStatusCode.OK, Valued),
            account: _ => Task.FromResult(ExperianAccount.Create(null, Setting)));

        await Assert.ThrowsAsync<GuideValuationProviderUnavailableException>(() =>
            harness.Provider.GetAsync(Request(CurrentMonth), default));

        Assert.Empty(harness.Requests);
        Assert.Contains(harness.Logger.Messages, message =>
            message.Contains("experian.cap.configuration", StringComparison.Ordinal)
            && message.Contains("The Experian login is not set.", StringComparison.Ordinal));
    }

    /// <summary>
    /// Experian issues its permissions per account, so each act
    /// has a client of its own: the valuation signs in with the CAP login and
    /// the vehicle history check with the history login, both read from the
    /// database, each keeps its token, and neither act reads the
    /// other's login.
    /// </summary>
    [Fact]
    [Trait("Category", "SqlServer")]
    public async Task EachActSignsInWithItsOwnLoginAndKeepsItsOwnToken()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        IDbContextFactory<PegasusDbContext> contextFactory;
        await using (var scope = database.CreateAsyncScope())
        {
            contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        }

        var protection = new EphemeralDataProtectionProvider();
        var logins = new EfIntegrationLoginStore(contextFactory, protection, TimeProvider.System);
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await logins.ReplaceAsync(
            administrator, IntegrationLogin.ExperianHistory, 0, LoginValues("condition-user"), "seed-history", default);
        await logins.ReplaceAsync(
            administrator, IntegrationLogin.ExperianCap, 0, LoginValues("cap-user"), "seed-cap", default);

        var signIns = new List<string>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new CazanaGuideValuationProviderTests.FixedClock(Now));
        services.AddSingleton(contextFactory);
        services.AddSingleton<IDataProtectionProvider>(protection);
        services.AddExperianVehicleHistoryCheck(Setting);
        services.AddExperianCapValuation(Setting);
        services.AddSingleton<IHttpClientFactory>(new ScriptedClientFactory(
            new CazanaGuideValuationProviderTests.Answering(async request =>
            {
                if (request.RequestUri != new Uri(TokenUri))
                {
                    return Json(
                        HttpStatusCode.OK,
                        """{"vehicle":{"provenance":{"condition":[]},"valuations":{"cap":{"valuation":{"retail":9450,"clean":7800}}}}}""");
                }

                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                signIns.Add(body.RootElement.GetProperty("username").GetString()!);
                return Json(HttpStatusCode.OK, Token);
            })));
        using var provider = services.BuildServiceProvider();
        var valuation = provider.GetRequiredService<IGuideValuationProvider>();
        var history = provider.GetRequiredService<IVehicleHistoryCheckProvider>();

        await valuation.GetAsync(Request(CurrentMonth), default);
        var check = await history.CheckAsync(Registration, default);
        // A second valuation reuses the valuation's own token.
        await valuation.GetAsync(Request(CurrentMonth), default);

        Assert.True(check.VehicleFound);
        Assert.Collection(
            signIns,
            first => Assert.Equal("cap-user", first),
            second => Assert.Equal("condition-user", second));
    }

    /// <summary>
    /// A host that composes both acts has one CAP provider and one history
    /// check, each over its own client, and building them reads no login: the
    /// login is read from the database on each call, so a login not
    /// set never stops a Case page. The composition-only database does not
    /// exist, so a read at resolution would fail this test.
    /// </summary>
    [Fact]
    public void BothActsComposeTheirOwnClientAndReadTheLoginOnlyWhenCalling()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        TestIntegrationLogins.AddCompositionOnlyStore(services);
        services.AddExperianVehicleHistoryCheck(Setting);
        services.AddExperianCapValuation(Setting);
        using var provider = services.BuildServiceProvider();

        var source = Assert.Single(provider.GetServices<IGuideValuationProvider>());
        Assert.IsType<ExperianCapValuationProvider>(source);
        Assert.Equal(ValuationSource.Cap, source.Source);
        Assert.IsType<ExperianVehicleHistoryProvider>(
            Assert.Single(provider.GetServices<IVehicleHistoryCheckProvider>()));
        Assert.NotSame(
            provider.GetRequiredKeyedService<ExperianClient>(nameof(ExperianCapValuationProvider)),
            provider.GetRequiredKeyedService<ExperianClient>(nameof(ExperianVehicleHistoryProvider)));
    }

    private static GuideValuationRequest Request(DateOnly month, long mileage = 41_000, string? unit = null) => new(
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
        Guid.NewGuid(),
        Registration,
        mileage,
        unit,
        month);

    private static string? Setting(string key) => key switch
    {
        "Experian:BaseUri" => BaseUri,
        "Experian:TokenUri" => TokenUri,
        _ => null,
    };

    /// <summary>One Experian login's values: the user name differs between the two logins.</summary>
    private static Dictionary<IntegrationLoginField, string> LoginValues(string username) => new()
    {
        [IntegrationLoginField.ClientId] = "synthetic-client-id",
        [IntegrationLoginField.ClientSecret] = ClientSecret,
        [IntegrationLoginField.Username] = username,
        [IntegrationLoginField.Password] = Password
    };

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        CazanaGuideValuationProviderTests.Json(status, body);

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Authorization, string? Body);

    private sealed class Harness(
        ExperianCapValuationProvider provider,
        CapturingLogger<ExperianCapValuationProvider> logger,
        List<RecordedRequest> requests)
    {
        public ExperianCapValuationProvider Provider { get; } = provider;

        public CapturingLogger<ExperianCapValuationProvider> Logger { get; } = logger;

        public List<RecordedRequest> Requests { get; } = requests;

        public int TokenRequests => Requests.Count(request => request.Uri == new Uri(TokenUri));

        public static Harness Create(
            Func<HttpRequestMessage, HttpResponseMessage> vehicle,
            Func<CancellationToken, Task<ExperianAccount>>? account = null)
        {
            var requests = new List<RecordedRequest>();
            var logger = new CapturingLogger<ExperianCapValuationProvider>();
            var clock = new CazanaGuideValuationProviderTests.FixedClock(Now);
            var client = new ExperianClient(
                new ScriptedClientFactory(new CazanaGuideValuationProviderTests.Answering(async request =>
                {
                    var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
                    requests.Add(new(
                        request.Method,
                        request.RequestUri!,
                        request.Headers.Authorization?.ToString(),
                        body));
                    return request.RequestUri == new Uri(TokenUri)
                        ? Json(HttpStatusCode.OK, Token)
                        : vehicle(request);
                })),
                account ?? (_ => Task.FromResult(ExperianAccount.Create(
                    TestIntegrationLogins.Experian(
                        IntegrationLogin.ExperianCap, "synthetic-client-id", ClientSecret, "synthetic-user", Password),
                    Setting))),
                clock);
            return new(new ExperianCapValuationProvider(client, clock, logger), logger, requests);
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

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
