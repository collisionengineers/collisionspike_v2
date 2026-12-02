using System.Net;
using System.Security.Authentication;
using System.Text;
using Pegasus.Core.Vehicle;
using Pegasus.Infrastructure.Vehicle;

namespace Pegasus.IntegrationTests;

public sealed class ProductionVehicleLookupTests
{
    /// <summary>
    /// What DVLA VES answers for a registration it does not hold: its
    /// documented errors array, carrying the status and code "404" and the
    /// title "Vehicle Not Found".
    /// </summary>
    private const string DvlaVehicleNotFound =
        """{"errors":[{"status":"404","code":"404","title":"Vehicle Not Found","detail":"Vehicle Not Found"}]}""";

    /// <summary>
    /// What the DVSA MOT History API answers for a registration it does not
    /// hold: its own JSON error, naming the vehicle.
    /// </summary>
    private const string DvsaVehicleNotFound =
        """{"errors":[{"status":"404","code":"MOTH-NOT-FOUND","title":"Vehicle not found","detail":"No vehicle found with that registration"}]}""";

    /// <summary>
    /// What an API gateway answers for a wrong path, a mis-set base URI or a
    /// withdrawn subscription. It is a 404 about a route, and says nothing
    /// about any vehicle.
    /// </summary>
    private const string GatewayNotFound =
        """{"statusCode":404,"message":"Resource not found"}""";

    [Fact]
    public async Task SuccessfulDvlaAndDvsaResponsesProduceCurrentEvidenceWithProvenance()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.True(request.Headers.Contains("x-api-key"));
                return Json(HttpStatusCode.OK, """{"make":"FORD","model":"FOCUS","yearOfManufacture":2020,"engineCapacity":999,"fuelType":"PETROL","typeApproval":"M1","wheelplan":"2 AXLE RIGID BODY","revenueWeight":1800,"colour":"BLUE","taxDueDate":"2027-01-01"}""");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.True(request.Headers.Contains("X-API-Key"));
            return Json(HttpStatusCode.OK, """[{"make":"FORD","model":"FOCUS","manufactureDate":"2020-03-01","engineSize":"999","primaryColour":"Blue","motTests":[{"completedDate":"2026-01-02","testResult":"PASSED","expiryDate":"2027-01-01","odometerValue":"12000","odometerUnit":"mi"}]}]""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Current, result.Outcome);
        Assert.Equal("FORD", result.Vehicle?.Make);
        Assert.Equal("M1", result.Vehicle?.TypeApproval);
        Assert.Equal("2 AXLE RIGID BODY", result.Vehicle?.Wheelplan);
        Assert.Equal(1800, result.Vehicle?.RevenueWeightKg);
        // DVLA's colour ranks first; DVSA's primary colour is the fallback.
        Assert.Equal("BLUE", result.Vehicle?.Colour);
        Assert.Equal(new DateOnly(2027, 1, 1), result.Vehicle?.TaxDueDate);
        Assert.Equal(12000, Assert.Single(result.MotTests).Mileage);
        Assert.Equal("ves-1.2+mot-history-v1", result.ProviderVersion);
        Assert.Equal(64, result.ResponseIdentity.Length);
    }

    [Fact]
    public async Task TheMotHistoryApisRealDateShapeIsRead()
    {
        // Verbatim from a live DVSA call for DP07EFB. The API
        // writes completedDate as a full instant, not a date. Every fixture
        // here used a date-only string, so the tests passed while
        // production silently discarded every MOT test for every vehicle
        // and no mileage was ever derived. The odometer is in KM for this
        // vehicle, which the unit mapping must carry rather than assume.
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                // VES answers no model, ever.
                return Json(HttpStatusCode.OK, """{"make":"TOYOTA","yearOfManufacture":2007}""");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.OK, """{"make":"TOYOTA","model":"ALPHARD","registration":"DP07EFB","manufactureDate":"2007-06-29T00:00:00.000Z","engineSize":"2362","fuelType":"Petrol","motTests":[{"completedDate":"2026-05-14T13:11:22.000Z","testResult":"PASSED","expiryDate":"2027-05-13","odometerValue":"113068","odometerUnit":"KM"},{"completedDate":"2025-05-14T15:38:02.000Z","testResult":"PASSED","odometerValue":"102742","odometerUnit":"KM"}]}""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("DP07EFB"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Current, result.Outcome);
        Assert.Equal(2, result.MotTests.Count);
        // The model is the DVSA vehicle object's alone; DVLA answers for the
        // make and year it did return.
        Assert.Equal("ALPHARD", result.Vehicle?.Model);
        Assert.Equal("TOYOTA", result.Vehicle?.Make);
        Assert.Equal(2007, result.Vehicle?.ManufactureYear);
        Assert.Equal(2362, result.Vehicle?.EngineCapacityCc);
        var latest = result.MotTests[0];
        Assert.Equal(new DateOnly(2026, 5, 14), latest.TestDate);
        Assert.Equal(113068, latest.Mileage);
        Assert.Equal(VehicleMileageUnit.Kilometres, latest.MileageUnit);
    }

    /// <summary>
    /// The day the vehicle was first registered travels with the answer for
    /// the MOT mileage estimate: DVSA's <c>firstUsedDate</c>, which it
    /// documents as that day, else its <c>registrationDate</c>, in either
    /// date shape the API writes. Invented values; none is made up where DVSA
    /// gives neither.
    /// </summary>
    [Fact]
    public async Task DvsaFirstRegistrationDateTravelsWithTheAnswer()
    {
        Assert.Equal(
            new DateOnly(2007, 6, 29),
            await FirstRegisteredOnAsync(
                """{"make":"TOYOTA","model":"ALPHARD","firstUsedDate":"2007-06-29T00:00:00.000Z","registrationDate":"2019-01-07","motTests":[]}"""));
        Assert.Equal(
            new DateOnly(2023, 1, 17),
            await FirstRegisteredOnAsync(
                """{"make":"FORD","model":"FOCUS","registrationDate":"2023-01-17","motTests":[]}"""));
        Assert.Null(await FirstRegisteredOnAsync("""{"make":"FORD","model":"FOCUS","motTests":[]}"""));

        static async Task<DateOnly?> FirstRegisteredOnAsync(string dvsaBody)
        {
            using var adapter = Create(request =>
                request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk"
                    ? Json(HttpStatusCode.OK, """{"make":"FORD","yearOfManufacture":2023}""")
                    : request.RequestUri.Host == "login.microsoftonline.com"
                        ? Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""")
                        : Json(HttpStatusCode.OK, dvsaBody));
            var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);
            return result.FirstRegisteredOn;
        }
    }

    [Fact]
    public async Task DvsaPrimaryColourDescribesTheColourVesDoesNotGive()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(HttpStatusCode.OK, """{"make":"TOYOTA","yearOfManufacture":2007,"taxDueDate":"2026-11-01"}""");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.OK, """{"make":"TOYOTA","model":"ALPHARD","primaryColour":"Silver","motTests":[]}""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("DP07EFB"), CancellationToken.None);

        Assert.Equal("Silver", result.Vehicle?.Colour);
        Assert.Equal(new DateOnly(2026, 11, 1), result.Vehicle?.TaxDueDate);
    }

    [Fact]
    public async Task MotTestsThatAllFailToReadAreAFailureRatherThanSilence()
    {
        // A vehicle with no MOT history and a vehicle whose history we
        // cannot read both yield no mileage, so the two were
        // indistinguishable in production. They must not be.
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(HttpStatusCode.OK, """{"make":"FORD","model":"FOCUS","yearOfManufacture":2020}""");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.OK, """[{"motTests":[{"completedDate":"not a date at all","testResult":"PASSED"}]}]""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Empty(result.MotTests);
        Assert.Equal("dvsa_unreadable_tests", result.Failure?.Code);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.NotFound, VehicleLookupOutcome.NotFound, null)]
    [InlineData(HttpStatusCode.BadRequest, HttpStatusCode.NotFound, VehicleLookupOutcome.Failed, "dvla_invalid")]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.NotFound, VehicleLookupOutcome.Failed, "dvla_denied")]
    [InlineData(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable, VehicleLookupOutcome.Throttled, "dvla_throttled")]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, VehicleLookupOutcome.Unavailable, "dvla_unavailable")]
    public async Task ProviderFailuresMapToTypedOutcomes(
        HttpStatusCode dvlaStatus,
        HttpStatusCode dvsaStatus,
        VehicleLookupOutcome expected,
        string? expectedFailureCode)
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(
                    dvlaStatus,
                    dvlaStatus == HttpStatusCode.NotFound ? DvlaVehicleNotFound : "{}");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(
                dvsaStatus,
                dvsaStatus == HttpStatusCode.NotFound ? DvsaVehicleNotFound : "{}");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(expectedFailureCode, result.Failure?.Code);
        Assert.Null(result.Vehicle);
        Assert.Empty(result.MotTests);
    }

    [Fact]
    public async Task OneProviderNotFoundPreservesTheOtherEvidenceAsPartial()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(HttpStatusCode.OK, """{"make":"FORD"}""");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.NotFound, DvsaVehicleNotFound);
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Partial, result.Outcome);
        Assert.Equal("FORD", result.Vehicle?.Make);
        Assert.Equal("dvsa_not_found", result.Failure?.Code);
        Assert.False(result.Failure!.Retryable);
    }

    [Fact]
    public async Task CachedProviderEvidenceIsExplicitlyStaleWithSourceAge()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                var response = Json(HttpStatusCode.OK, """{"make":"FORD"}""");
                response.Headers.Age = TimeSpan.FromMinutes(30);
                return response;
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.OK, """[{"motTests":[]}]""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Stale, result.Outcome);
        Assert.Equal(TimeSpan.FromMinutes(30), result.RetrievedAtUtc - result.SourceObservedAtUtc);
        Assert.Null(result.Failure);
    }

    [Fact]
    public async Task DvsaOauthTokenIsCachedAcrossLookups()
    {
        var tokenCalls = 0;
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(HttpStatusCode.NotFound, DvlaVehicleNotFound);
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                tokenCalls++;
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.NotFound, DvsaVehicleNotFound);
        });

        await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);
        await adapter.LookupAsync(new VehicleLookupRequest("XY12ZZZ"), CancellationToken.None);

        Assert.Equal(1, tokenCalls);
    }

    [Fact]
    public async Task ShortLivedDvsaOauthTokenIsRefreshedBeforeReuse()
    {
        var tokenCalls = 0;
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(HttpStatusCode.NotFound, DvlaVehicleNotFound);
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                tokenCalls++;
                return Json(HttpStatusCode.OK, $"{{\"access_token\":\"token-{tokenCalls}\",\"expires_in\":30}}");
            }
            return Json(HttpStatusCode.NotFound, DvsaVehicleNotFound);
        });

        await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);
        await adapter.LookupAsync(new VehicleLookupRequest("XY12ZZZ"), CancellationToken.None);

        Assert.Equal(2, tokenCalls);
    }

    [Fact]
    public async Task MalformedProviderPayloadIsTypedAndContainsNoInventedEvidence()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(HttpStatusCode.OK, "not-json");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.NotFound, DvsaVehicleNotFound);
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Failed, result.Outcome);
        Assert.Equal("dvla_malformed", result.Failure?.Code);
        Assert.Null(result.Vehicle);
        Assert.Empty(result.MotTests);
    }

    /// <summary>
    /// WP8: a 404 whose body is not the provider's vehicle-not-found error is
    /// this side failing to reach the provider — a wrong path, a mis-set base
    /// URI, a withdrawn subscription — and must never be recorded as "this
    /// vehicle does not exist". The Case then shows a failure the operator can
    /// act on instead of a confident, false absence.
    /// </summary>
    [Fact]
    public async Task AGatewayNotFoundIsAFailureRatherThanAnUnknownVehicle()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.NotFound, GatewayNotFound);
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Failed, result.Outcome);
        Assert.Equal("dvla_failed_404", result.Failure?.Code);
        Assert.False(result.Failure!.Retryable);
        Assert.Null(result.Vehicle);
        Assert.Empty(result.MotTests);
    }

    /// <summary>
    /// A 404 body that is not JSON at all — an HTML error page from a proxy —
    /// is likewise a failure, never an absent vehicle.
    /// </summary>
    [Fact]
    public async Task ANonJsonNotFoundBodyIsAFailure()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.NotFound, "<html><body>404 Not Found</body></html>");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Failed, result.Outcome);
        Assert.Equal("dvla_failed_404", result.Failure?.Code);
    }

    /// <summary>
    /// A gateway 404 whose <c>errors</c> array holds plain strings rather than
    /// objects — e.g. <c>{"errors":["Resource not found"]}</c> — must not
    /// throw when the code inspects each element for a "404" code/status: a
    /// string element has no such properties. It names no vehicle, so it is a
    /// failure, never an absent vehicle.
    /// </summary>
    [Fact]
    public async Task AStringErrorsArrayNotFoundBodyIsAFailure()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.NotFound, """{"errors":["Resource not found"]}""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Failed, result.Outcome);
        Assert.Equal("dvla_failed_404", result.Failure?.Code);
    }

    /// <summary>
    /// A bare JSON array of strings at the document root — no wrapping
    /// <c>errors</c> object at all — must likewise not throw, and must not be
    /// read as naming a vehicle.
    /// </summary>
    [Fact]
    public async Task ABareStringArrayNotFoundBodyIsAFailure()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.NotFound, """["Resource not found"]""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Failed, result.Outcome);
        Assert.Equal("dvla_failed_404", result.Failure?.Code);
    }

    /// <summary>
    /// One provider's route 404 beside the other's real evidence is a partial
    /// answer carrying that failure, not the "vehicle not found" partial.
    /// </summary>
    [Fact]
    public async Task ADvsaGatewayNotFoundBesideDvlaEvidenceCarriesTheFailure()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(HttpStatusCode.OK, """{"make":"FORD"}""");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.NotFound, GatewayNotFound);
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Partial, result.Outcome);
        Assert.Equal("dvsa_failed_404", result.Failure?.Code);
        Assert.Equal("FORD", result.Vehicle?.Make);
    }

    /// <summary>
    /// A registration VES does not hold, beside a DVSA answer that describes
    /// the vehicle: the description is real evidence and survives as a partial
    /// answer carrying the DVLA failure.
    /// </summary>
    [Fact]
    public async Task DvlaNotFoundBesideADvsaDescriptionKeepsTheVehicle()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(HttpStatusCode.NotFound, DvlaVehicleNotFound);
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.OK, """{"make":"TOYOTA","model":"ALPHARD","manufactureDate":"2007-06-29","engineSize":2362,"fuelType":"Petrol","motTests":[{"completedDate":"2026-05-14T13:11:22.000Z","testResult":"PASSED","odometerValue":"113068","odometerUnit":"mi"}]}""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("DP07EFB"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Partial, result.Outcome);
        Assert.Equal("dvla_not_found", result.Failure?.Code);
        Assert.Equal("TOYOTA", result.Vehicle?.Make);
        Assert.Equal("ALPHARD", result.Vehicle?.Model);
        Assert.Equal(2007, result.Vehicle?.ManufactureYear);
        Assert.Equal(2362, result.Vehicle?.EngineCapacityCc);
        Assert.Equal("Petrol", result.Vehicle?.FuelType);
    }

    /// <summary>
    /// The MOT History API answers some registrations with an array of vehicle
    /// objects rather than one object, and writes <c>manufactureDate</c> as a
    /// bare year for some vehicles. Both shapes describe the same vehicle.
    /// </summary>
    [Fact]
    public async Task TheArrayShapedDvsaAnswerCarriesTheVehicleToo()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(HttpStatusCode.OK, """{"make":"FORD","yearOfManufacture":2020,"engineCapacity":999}""");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.OK, """[{"make":"FORD","model":"FOCUS","manufactureDate":"2019","engineSize":"1499","motTests":[{"completedDate":"2026-01-02","testResult":"PASSED","odometerValue":"12000","odometerUnit":"mi"}]}]""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Current, result.Outcome);
        Assert.Equal("FOCUS", result.Vehicle?.Model);
        // DVLA answers first for every member it holds.
        Assert.Equal(2020, result.Vehicle?.ManufactureYear);
        Assert.Equal(999, result.Vehicle?.EngineCapacityCc);
    }

    /// <summary>
    /// A DVSA answer describing the vehicle with an empty MOT history is a
    /// vehicle that has never been tested, not a reading failure.
    /// </summary>
    [Fact]
    public async Task ADescribedVehicleWithNoMotHistoryIsEvidenceRatherThanFailure()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "driver-vehicle-licensing.api.gov.uk")
            {
                return Json(HttpStatusCode.NotFound, DvlaVehicleNotFound);
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.OK, """{"make":"FORD","model":"FOCUS","motTests":[]}""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Partial, result.Outcome);
        Assert.Equal("dvla_not_found", result.Failure?.Code);
        Assert.Equal("FOCUS", result.Vehicle?.Model);
        Assert.Empty(result.MotTests);
    }

    private const string DvlaHost = "driver-vehicle-licensing.api.gov.uk";

    private static HttpResponseMessage PairedProviders(
        HttpRequestMessage request,
        bool dvlaThrows,
        bool dvsaThrows)
    {
        if (request.RequestUri!.Host == DvlaHost)
        {
            // Not an HttpRequestException: the adapter reports that as the
            // provider unavailable rather than letting it surface.
            return dvlaThrows
                ? throw new IOException("dvla transport")
                : Json(HttpStatusCode.OK, """{"make":"FORD"}""");
        }
        if (request.RequestUri.Host == "login.microsoftonline.com")
        {
            return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
        }
        return dvsaThrows
            ? throw new TimeoutException("dvsa transport")
            : Json(HttpStatusCode.OK, """{"make":"FORD","model":"FOCUS","motTests":[]}""");
    }

    [Fact]
    public async Task WhenBothProvidersAnswerTheLookupIsCurrent()
    {
        using var adapter = Create(request => PairedProviders(request, dvlaThrows: false, dvsaThrows: false));

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Current, result.Outcome);
        Assert.Equal("FOCUS", result.Vehicle?.Model);
    }

    [Fact]
    public async Task WhenOnlyDvlaThrowsItsExceptionSurfaces()
    {
        using var adapter = Create(request => PairedProviders(request, dvlaThrows: true, dvsaThrows: false));

        var thrown = await Assert.ThrowsAsync<IOException>(() =>
            adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None));

        Assert.Equal("dvla transport", thrown.Message);
    }

    [Fact]
    public async Task WhenOnlyDvsaThrowsItsExceptionSurfaces()
    {
        using var adapter = Create(request => PairedProviders(request, dvlaThrows: false, dvsaThrows: true));

        var thrown = await Assert.ThrowsAsync<TimeoutException>(() =>
            adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None));

        Assert.Equal("dvsa transport", thrown.Message);
    }

    [Fact]
    public async Task WhenBothProvidersThrowTheDvlaExceptionWins()
    {
        using var adapter = Create(request => PairedProviders(request, dvlaThrows: true, dvsaThrows: true));

        var thrown = await Assert.ThrowsAsync<IOException>(() =>
            adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None));

        Assert.Equal("dvla transport", thrown.Message);
    }

    /// <summary>
    /// DVSA refusing the TLS handshake (9 November 2026): no HTTP response at
    /// all. It is DVSA unavailable and retryable, as a 5xx is, so the queued
    /// lookup backs off instead of being poisoned; DVLA's answer stands as a
    /// partial result.
    /// </summary>
    [Fact]
    public async Task ADvsaTransportFailureBesideDvlaEvidenceIsARetryablePartial()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == DvlaHost)
            {
                return Json(HttpStatusCode.OK, """{"make":"FORD"}""");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            throw new HttpRequestException(
                "The SSL connection could not be established, see inner exception.",
                new AuthenticationException("Authentication failed because the remote party sent a TLS alert."));
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Partial, result.Outcome);
        Assert.Equal("dvsa_unavailable", result.Failure?.Code);
        Assert.True(result.Failure!.Retryable);
        Assert.Equal("FORD", result.Vehicle?.Make);
    }

    [Fact]
    public async Task ADvlaTransportFailureBesideDvsaEvidenceIsARetryablePartial()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == DvlaHost)
            {
                throw new HttpRequestException("No such host is known.");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            return Json(HttpStatusCode.OK, """{"make":"FORD","model":"FOCUS","motTests":[]}""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Partial, result.Outcome);
        Assert.Equal("dvla_unavailable", result.Failure?.Code);
        Assert.True(result.Failure!.Retryable);
        Assert.Equal("FOCUS", result.Vehicle?.Model);
    }

    [Fact]
    public async Task ADvsaTokenTransportFailureBesideDvlaEvidenceIsARetryablePartial()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == DvlaHost)
            {
                return Json(HttpStatusCode.OK, """{"make":"FORD"}""");
            }
            if (request.RequestUri.Host == "login.microsoftonline.com")
            {
                throw new HttpRequestException("Connection refused");
            }
            return Json(HttpStatusCode.OK, """{"make":"FORD","model":"FOCUS","motTests":[]}""");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Partial, result.Outcome);
        Assert.Equal("dvsa_auth_unavailable", result.Failure?.Code);
        Assert.True(result.Failure!.Retryable);
        Assert.Equal("FORD", result.Vehicle?.Make);
    }

    [Fact]
    public async Task TransportFailuresAtBothProvidersAreARetryableUnavailableLookup()
    {
        using var adapter = Create(request =>
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}""");
            }
            throw new HttpRequestException("Connection refused");
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Unavailable, result.Outcome);
        Assert.Equal("dvla_unavailable", result.Failure?.Code);
        Assert.True(result.Failure!.Retryable);
        Assert.Null(result.Vehicle);
    }

    /// <summary>
    /// A Northern Ireland car whose retest DVSA did not read: "0" in miles,
    /// marked NO_ODOMETER. It is a test and not a reading.
    /// </summary>
    [Fact]
    public async Task AnOdometerDvsaDidNotReadGivesNoReading()
    {
        using var adapter = CreateWithTests(
            """{"completedDate":"2019-08-07","testResult":"FAILED","odometerValue":"76931","odometerUnit":"MI","odometerResultType":"READ"},{"completedDate":"2019-08-16","testResult":"PASSED","odometerValue":"0","odometerUnit":"MI","odometerResultType":"NO_ODOMETER"},{"completedDate":"2022-02-20","testResult":"PASSED","odometerValue":"89057","odometerUnit":"MI","odometerResultType":"READ"}""");

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(3, result.MotTests.Count);
        var unread = result.MotTests[1];
        Assert.Equal("PASSED", unread.TestStatus);
        Assert.Null(unread.Mileage);
        Assert.Null(unread.MileageUnit);
        var estimate = MotMileageEstimationPolicy.Estimate(
            result.MotTests, new DateOnly(2019, 8, 16), result.FirstRegisteredOn);
        Assert.Equal(77_049L, estimate?.Miles);
    }

    [Theory]
    [InlineData("\"odometerUnit\":\"MI\",\"odometerResultType\":\"UNREADABLE\"", null)]
    [InlineData("\"odometerUnit\":null", null)]
    [InlineData("\"odometerUnit\":\"LEAGUES\"", null)]
    [InlineData("\"odometerUnit\":\"KM\"", VehicleMileageUnit.Kilometres)]
    [InlineData("\"odometerUnit\":\"mi\",\"odometerResultType\":\"READ\"", VehicleMileageUnit.Miles)]
    public async Task OnlyAReadValueInAKnownUnitIsAReading(string odometer, VehicleMileageUnit? expected)
    {
        using var adapter = CreateWithTests(
            """{"completedDate":"2026-01-02","testResult":"PASSED","odometerValue":"12000",""" + odometer + "}");

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        var test = Assert.Single(result.MotTests);
        Assert.Equal(expected, test.MileageUnit);
        Assert.Equal(expected is null ? (long?)null : 12_000L, test.Mileage);
    }

    [Theory]
    [InlineData("Remote endpoint not found")]
    [InlineData("Promotion not found")]
    [InlineData("No motor route")]
    public async Task ARoute404WhoseWordsOnlyContainMotIsAFailure(string message)
    {
        using var adapter = Create(request => request.RequestUri!.Host switch
        {
            DvlaHost => Json(HttpStatusCode.NotFound, DvlaVehicleNotFound),
            "login.microsoftonline.com" => Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}"""),
            _ => Json(HttpStatusCode.NotFound, $$"""{"message":"{{message}}"}""")
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Failed, result.Outcome);
        Assert.Equal("dvsa_failed_404", result.Failure?.Code);
    }

    [Fact]
    public async Task ADvlaRoute404WhoseWordsOnlyContainMotIsAFailure()
    {
        using var adapter = Create(request => request.RequestUri!.Host switch
        {
            DvlaHost => Json(HttpStatusCode.NotFound, """{"message":"Remote endpoint not found"}"""),
            "login.microsoftonline.com" => Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}"""),
            _ => Json(HttpStatusCode.NotFound, DvsaVehicleNotFound)
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal("dvla_failed_404", result.Failure?.Code);
    }

    [Theory]
    [InlineData("""{"errorCode":"MOTH-NF-01","errorMessage":"Not held"}""")]
    [InlineData("""{"message":"No MOT tests found"}""")]
    [InlineData("""{"message":"AB12CDE not found"}""")]
    public async Task DvsasOwnNotFoundStillCounts(string body)
    {
        using var adapter = Create(request => request.RequestUri!.Host switch
        {
            DvlaHost => Json(HttpStatusCode.NotFound, DvlaVehicleNotFound),
            "login.microsoftonline.com" => Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}"""),
            _ => Json(HttpStatusCode.NotFound, body)
        });

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.NotFound, result.Outcome);
    }

    [Fact]
    public async Task AProviderThatDoesNotAnswerInTimeIsARetryableUnavailable()
    {
        using var client = new HttpClient(new UnansweringHandler()) { Timeout = TimeSpan.FromMilliseconds(50) };
        using var adapter = Create(client);

        var result = await adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Unavailable, result.Outcome);
        Assert.Equal("dvla_unavailable", result.Failure?.Code);
        Assert.True(result.Failure!.Retryable);
    }

    [Fact]
    public async Task TheCallersOwnCancellationStillThrows()
    {
        using var client = new HttpClient(new UnansweringHandler());
        using var adapter = Create(client);
        using var caller = new CancellationTokenSource();

        var lookup = adapter.LookupAsync(new VehicleLookupRequest("AB12CDE"), caller.Token);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
    }

    private static DvlaDvsaProductionAdapter CreateWithTests(string tests) =>
        Create(request => request.RequestUri!.Host switch
        {
            DvlaHost => Json(HttpStatusCode.OK, """{"make":"FORD"}"""),
            "login.microsoftonline.com" => Json(HttpStatusCode.OK, """{"access_token":"dvsa-token","expires_in":3600}"""),
            _ => Json(HttpStatusCode.OK, """{"make":"FORD","model":"FOCUS","motTests":[""" + tests + "]}")
        });

    private static DvlaDvsaProductionAdapter Create(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        Create(new HttpClient(new DelegateHandler(handler)));

    private static DvlaDvsaProductionAdapter Create(HttpClient client)
    {
        var values = new Dictionary<string, string?>
        {
            ["Dvla:BaseUri"] = "https://driver-vehicle-licensing.api.gov.uk/vehicle-enquiry/v1/",
            ["Dvla:ApiKey"] = "dvla-key",
            ["Dvsa:BaseUri"] = "https://history.mot.api.gov.uk/v1/trade/vehicles/registration/",
            ["Dvsa:TokenUri"] = "https://login.microsoftonline.com/tenant/oauth2/v2.0/token",
            ["Dvsa:ClientId"] = "client",
            ["Dvsa:ClientSecret"] = "secret",
            ["Dvsa:ApiKey"] = "dvsa-key",
            ["Dvsa:Scope"] = "https://tapi.dvsa.gov.uk/.default"
        };
        return new(
            DvlaDvsaProductionOptions.Create(values),
            client,
            TimeProvider.System);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class UnansweringHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Never answered.");
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
