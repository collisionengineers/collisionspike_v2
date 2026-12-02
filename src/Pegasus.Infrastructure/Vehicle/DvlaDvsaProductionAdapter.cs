using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Vehicle;

public sealed record DvlaDvsaProductionOptions(
    Uri DvlaBaseUri,
    string DvlaApiKey,
    Uri DvsaBaseUri,
    Uri DvsaTokenUri,
    string DvsaClientId,
    string DvsaClientSecret,
    string DvsaApiKey,
    string DvsaScope)
{
    public static DvlaDvsaProductionOptions Create(IReadOnlyDictionary<string, string?> values) => new(
        RequireUri(values, "Dvla:BaseUri", "driver-vehicle-licensing.api.gov.uk"),
        Require(values, "Dvla:ApiKey"),
        RequireUri(values, "Dvsa:BaseUri", "history.mot.api.gov.uk"),
        RequireHttpsUri(values, "Dvsa:TokenUri"),
        Require(values, "Dvsa:ClientId"),
        Require(values, "Dvsa:ClientSecret"),
        Require(values, "Dvsa:ApiKey"),
        Require(values, "Dvsa:Scope"));

    private static string Require(IReadOnlyDictionary<string, string?> values, string key)
    {
        if (!values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
        {
            throw new InvalidOperationException($"{key} is required for the production vehicle adapter.");
        }
        return value.Trim();
    }

    private static Uri RequireUri(IReadOnlyDictionary<string, string?> values, string key, string host)
    {
        var uri = RequireHttpsUri(values, key);
        if (!uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{key} must use the approved provider host.");
        }
        return uri;
    }

    private static Uri RequireHttpsUri(IReadOnlyDictionary<string, string?> values, string key)
    {
        var value = Require(values, key);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException($"{key} must be an absolute HTTPS URI.");
        }
        return uri;
    }
}

internal sealed class DvlaDvsaProductionAdapter(
    DvlaDvsaProductionOptions options,
    HttpClient httpClient,
    TimeProvider timeProvider) : IVehicleLookupAdapter, IDisposable
{
    private readonly SemaphoreSlim tokenLock = new(1, 1);
    private string? dvsaToken;
    private DateTimeOffset dvsaTokenExpiresAtUtc;

    public void Dispose() => tokenLock.Dispose();

    public async Task<VehicleLookupResult> LookupAsync(
        VehicleLookupRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var retrievedAtUtc = timeProvider.GetUtcNow();
        var dvlaRead = ReadDvlaAsync(request.Registration, cancellationToken);
        var dvsaRead = ReadDvsaAsync(request.Registration, cancellationToken);
        // Both reads finish before either result is taken, so a failed DVLA
        // read never leaves the DVSA read running unobserved; awaiting the
        // DVLA read first keeps its exception the one that surfaces.
        await Task.WhenAny(Task.WhenAll(dvlaRead, dvsaRead));
        var dvla = await dvlaRead;
        var dvsa = await dvsaRead;
        var identity = Hash($"{dvla.Identity}\n{dvsa.Identity}");

        // VES never returns a model, so the DVSA vehicle object is the only
        // description of the model there is; the fill policy owns which
        // provider answers for each member.
        var vehicle = VehicleLookupFillPolicy.Merge(dvla.Vehicle, dvsa.Vehicle);

        VehicleLookupResult result;
        if (vehicle is not null || dvsa.Tests.Count > 0)
        {
            var failure = dvla.Failure
                ?? dvsa.Failure
                ?? (dvla.NotFound ? new VehicleLookupFailure(VehicleLookupFailure.DvlaNotFound, Retryable: false) : null)
                ?? (dvsa.NotFound ? new VehicleLookupFailure(VehicleLookupFailure.DvsaNotFound, Retryable: false) : null);
            var sourceAge = MaxAge(dvla.ResponseAge, dvsa.ResponseAge);
            result = new(
                request.Registration,
                failure is not null
                    ? VehicleLookupOutcome.Partial
                    : sourceAge > TimeSpan.Zero
                        ? VehicleLookupOutcome.Stale
                        : VehicleLookupOutcome.Current,
                "dvla-ves+dvsa-mot-history",
                "ves-1.2+mot-history-v1",
                identity,
                retrievedAtUtc,
                retrievedAtUtc - sourceAge,
                retrievedAtUtc - sourceAge,
                vehicle,
                dvsa.Tests,
                failure,
                dvsa.FirstRegisteredOn);
        }
        else if (dvla.NotFound && dvsa.NotFound)
        {
            result = FailureResult(request.Registration, VehicleLookupOutcome.NotFound, identity, retrievedAtUtc, null);
        }
        else
        {
            var failure = dvla.Failure ?? dvsa.Failure
                ?? new VehicleLookupFailure("provider_unavailable", Retryable: true);
            var outcome = failure.Code.Contains("throttled", StringComparison.Ordinal)
                ? VehicleLookupOutcome.Throttled
                : failure.Code.Contains("invalid", StringComparison.Ordinal)
                    || failure.Code.Contains("denied", StringComparison.Ordinal)
                    || failure.Code.Contains("malformed", StringComparison.Ordinal)
                    // A status the provider contract does not describe —
                    // including a 404 whose body is not the provider's
                    // vehicle-not-found error — is this side's failure to
                    // reach the provider correctly, not a transient outage to
                    // sit out.
                    || failure.Code.Contains("_failed_", StringComparison.Ordinal)
                        ? VehicleLookupOutcome.Failed
                        : VehicleLookupOutcome.Unavailable;
            result = FailureResult(request.Registration, outcome, identity, retrievedAtUtc, failure);
        }
        result.EnsureValidFor(request);
        return result;
    }

    private async Task<ProviderVehicleResult> ReadDvlaAsync(
        string registration,
        CancellationToken cancellationToken)
    {
        var uri = new Uri(options.DvlaBaseUri, "vehicles");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.TryAddWithoutValidation("x-api-key", options.DvlaApiKey);
        request.Content = JsonContent.Create(new { registrationNumber = registration });
        using var response = await SendOrUnreachedAsync(request, cancellationToken);
        if (response is null)
        {
            return new(null, false, new("dvla_unavailable", Retryable: true), "dvla-unreached", TimeSpan.Zero);
        }
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var identity = Hash(body);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return IsVehicleNotFoundBody(body, registration)
                ? new(null, true, null, identity, response.Headers.Age ?? TimeSpan.Zero)
                : new(
                    null,
                    false,
                    new("dvla_failed_404", Retryable: false),
                    identity,
                    response.Headers.Age ?? TimeSpan.Zero);
        }
        if (!response.IsSuccessStatusCode)
        {
            return new(null, false, ProviderFailure("dvla", response), identity, response.Headers.Age ?? TimeSpan.Zero);
        }
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return new(
                new(
                    Text(root, "make"),
                    Text(root, "model"),
                    Number(root, "yearOfManufacture"),
                    Number(root, "engineCapacity"),
                    Text(root, "fuelType"),
                    Text(root, "typeApproval"),
                    Text(root, "wheelplan"),
                    Number(root, "revenueWeight"),
                    Text(root, "colour"),
                    ParseProviderDate(Text(root, "taxDueDate"))),
                false,
                null,
                identity,
                response.Headers.Age ?? TimeSpan.Zero);
        }
        catch (JsonException)
        {
            return new(null, false, new("dvla_malformed", Retryable: false), identity, response.Headers.Age ?? TimeSpan.Zero);
        }
    }

    private async Task<ProviderMotResult> ReadDvsaAsync(
        string registration,
        CancellationToken cancellationToken)
    {
        var token = await GetDvsaTokenAsync(cancellationToken);
        if (token.Failure is not null)
        {
            return new(null, [], false, token.Failure, token.Identity, TimeSpan.Zero);
        }
        var uri = new Uri(options.DvsaBaseUri, Uri.EscapeDataString(registration));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        request.Headers.TryAddWithoutValidation("X-API-Key", options.DvsaApiKey);
        using var response = await SendOrUnreachedAsync(request, cancellationToken);
        if (response is null)
        {
            return new(null, [], false, new("dvsa_unavailable", Retryable: true), "dvsa-unreached", TimeSpan.Zero);
        }
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var identity = Hash(body);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return IsVehicleNotFoundBody(body, registration)
                ? new(null, [], true, null, identity, response.Headers.Age ?? TimeSpan.Zero)
                : new(
                    null,
                    [],
                    false,
                    new("dvsa_failed_404", Retryable: false),
                    identity,
                    response.Headers.Age ?? TimeSpan.Zero);
        }
        if (!response.IsSuccessStatusCode)
        {
            return new(null, [], false, ProviderFailure("dvsa", response), identity, response.Headers.Age ?? TimeSpan.Zero);
        }
        try
        {
            using var document = JsonDocument.Parse(body);
            var vehicles = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().ToArray()
                : [document.RootElement];
            var rawTests = vehicles
                .SelectMany(vehicle => vehicle.TryGetProperty("motTests", out var values)
                    && values.ValueKind == JsonValueKind.Array
                        ? values.EnumerateArray().ToArray()
                        : [])
                .ToArray();
            var tests = rawTests
                .Select(ParseMot)
                .Where(item => item is not null)
                .Cast<MotTestObservation>()
                .ToArray();
            // A vehicle with no MOT history and a vehicle whose entire MOT
            // history we failed to read look identical downstream — both
            // produce no mileage. They are not the same thing, and treating
            // them as the same is how a provider-side format change stayed
            // invisible in production. Reading none of what was offered is
            // a failure and says so.
            if (rawTests.Length > 0 && tests.Length == 0)
            {
                return new(
                    null,
                    [],
                    false,
                    new("dvsa_unreadable_tests", Retryable: false),
                    identity,
                    response.Headers.Age ?? TimeSpan.Zero);
            }
            return new(
                vehicles.Select(ParseDvsaVehicle).FirstOrDefault(item => item is not null),
                tests,
                false,
                null,
                identity,
                response.Headers.Age ?? TimeSpan.Zero,
                vehicles.Select(ParseFirstRegistration).FirstOrDefault(item => item is not null));
        }
        catch (JsonException)
        {
            return new(null, [], false, new("dvsa_malformed", Retryable: false), identity, response.Headers.Age ?? TimeSpan.Zero);
        }
    }

    private async Task<TokenResult> GetDvsaTokenAsync(CancellationToken cancellationToken)
    {
        if (dvsaToken is not null && dvsaTokenExpiresAtUtc > timeProvider.GetUtcNow().AddMinutes(1))
        {
            return new(dvsaToken, null, Hash(dvsaToken));
        }
        await tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (dvsaToken is not null && dvsaTokenExpiresAtUtc > timeProvider.GetUtcNow().AddMinutes(1))
            {
                return new(dvsaToken, null, Hash(dvsaToken));
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, options.DvsaTokenUri)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = options.DvsaClientId,
                    ["client_secret"] = options.DvsaClientSecret,
                    ["scope"] = options.DvsaScope
                })
            };
            using var response = await SendOrUnreachedAsync(request, cancellationToken);
            if (response is null)
            {
                return new(null, new("dvsa_auth_unavailable", Retryable: true), "dvsa-auth-unreached");
            }
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var identity = Hash(body);
            if (!response.IsSuccessStatusCode)
            {
                return new(null, ProviderFailure("dvsa_auth", response), identity);
            }
            using var document = JsonDocument.Parse(body);
            var token = Text(document.RootElement, "access_token");
            var expires = Number(document.RootElement, "expires_in");
            if (string.IsNullOrWhiteSpace(token) || expires is null or <= 0)
            {
                return new(null, new("dvsa_auth_malformed", Retryable: false), identity);
            }
            dvsaToken = token;
            dvsaTokenExpiresAtUtc = timeProvider.GetUtcNow().AddSeconds(expires.Value);
            return new(token, null, identity);
        }
        catch (JsonException)
        {
            return new(null, new("dvsa_auth_malformed", Retryable: false), "dvsa-auth-malformed");
        }
        finally
        {
            tokenLock.Release();
        }
    }

    /// <summary>
    /// A DVSA date, which is not always a date. The MOT History API writes
    /// `completedDate` as a full instant — `2026-05-14T13:11:22.000Z` —
    /// which <see cref="DateOnly.TryParse(string, IFormatProvider,
    /// DateTimeStyles, out DateOnly)"/> rejects outright. Reading it as a
    /// date only meant every MOT test failed to parse and was dropped, for
    /// every vehicle, with no failure recorded anywhere: the mileage was
    /// always there and never once reached a case.
    /// </summary>
    private static DateOnly? ParseProviderDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var instant)
            ? DateOnly.FromDateTime(instant.UtcDateTime)
            : null;
    }

    private static MotTestObservation? ParseMot(JsonElement value)
    {
        if (ParseProviderDate(Text(value, "completedDate")) is not { } date
            || string.IsNullOrWhiteSpace(Text(value, "testResult")))
        {
            return null;
        }
        var expiry = ParseProviderDate(Text(value, "expiryDate"));
        // DVSA writes a placeholder 0 on an odometer it did not read, so only a
        // value it read, in a unit we know, is a reading. The test stands.
        var resultType = Text(value, "odometerResultType")?.Trim();
        var unit = string.IsNullOrEmpty(resultType)
            || string.Equals(resultType, "READ", StringComparison.OrdinalIgnoreCase)
                ? ParseMileageUnit(Text(value, "odometerUnit"))
                : null;
        var mileage = unit is null ? null : LongNumber(value, "odometerValue");
        return new(date, Text(value, "testResult")!, expiry, mileage, mileage is null ? null : unit);
    }

    private static VehicleMileageUnit? ParseMileageUnit(string? value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            "MI" or "MILES" => VehicleMileageUnit.Miles,
            "KM" or "KILOMETRES" => VehicleMileageUnit.Kilometres,
            _ => null
        };

    /// <summary>
    /// The vehicle the DVSA MOT History API describes alongside its tests.
    /// It carries the model, which VES does not, so it is the only source of
    /// the model the product has. Null where the element describes nothing.
    /// </summary>
    private static VehicleDetails? ParseDvsaVehicle(JsonElement value) =>
        value.ValueKind != JsonValueKind.Object
            ? null
            // Merge normalises blank members to null and answers null for a
            // record that describes nothing, which is exactly the test here.
            : VehicleLookupFillPolicy.Merge(
                new(
                    Text(value, "make"),
                    Text(value, "model"),
                    ParseManufactureYear(value),
                    ParseEngineSize(value),
                    Text(value, "fuelType"),
                    null,
                    null,
                    null,
                    Text(value, "primaryColour"),
                    null),
                null);

    /// <summary>
    /// The day the vehicle was first registered, which the MOT mileage estimate
    /// takes as the odometer's zero: DVSA's <c>firstUsedDate</c>, else its
    /// <c>registrationDate</c>. DVSA documents the first as "the date the
    /// vehicle was first registered" and the second as "the date the vehicle
    /// was registered"; they differ for an import, whose odometer ran before it
    /// was registered here.
    /// </summary>
    private static DateOnly? ParseFirstRegistration(JsonElement value) =>
        ParseProviderDate(Text(value, "firstUsedDate"))
        ?? ParseProviderDate(Text(value, "registrationDate"));

    /// <summary>
    /// The MOT History API writes <c>manufactureDate</c> as a full instant for
    /// some vehicles, a plain date for others, and a bare year for the rest.
    /// All three mean the same year.
    /// </summary>
    private static int? ParseManufactureYear(JsonElement value)
    {
        var text = Text(value, "manufactureDate")?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return text.Length == 4
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
                ? year
                : ParseProviderDate(text)?.Year;
    }

    /// <summary>
    /// <c>engineSize</c> is documented as a string but arrives as a number for
    /// some vehicles; anything outside a capacity's range is not a capacity.
    /// </summary>
    private static int? ParseEngineSize(JsonElement value) =>
        LongNumber(value, "engineSize") is { } size and > 0 and <= int.MaxValue
            ? (int)size
            : null;

    private static VehicleLookupResult FailureResult(
        string registration,
        VehicleLookupOutcome outcome,
        string identity,
        DateTimeOffset retrievedAtUtc,
        VehicleLookupFailure? failure) => new(
            registration,
            outcome,
            "dvla-ves+dvsa-mot-history",
            "ves-1.2+mot-history-v1",
            identity,
            retrievedAtUtc,
            null,
            null,
            null,
            [],
            failure);

    /// <summary>
    /// Whether a provider's 404 body is that provider's own vehicle-not-found
    /// error, rather than a gateway or route 404.
    /// </summary>
    /// <remarks>
    /// Both providers answer an unknown registration with 404 and a JSON error
    /// body: DVLA VES writes an <c>errors</c> array whose element carries the
    /// status and code "404" with the title "Vehicle Not Found", and the DVSA
    /// MOT History API writes its own JSON error naming the vehicle. Both also
    /// sit behind API gateways that answer a wrong path, a mis-set base URI or
    /// a withdrawn subscription with a 404 of their own — "Resource not found",
    /// or no JSON at all. Treating every 404 as "no such vehicle" is how a
    /// live Case came to record <c>not_found</c> for a registration the
    /// provider may never have been asked about (WP8): a broken route is a
    /// failure, and it now says so. Nothing here trusts the body's shape —
    /// unparseable or unrecognised means failure, never absence.
    /// </remarks>
    private static bool IsVehicleNotFoundBody(byte[] body, string registration)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return ErrorElements(document.RootElement).Any(element =>
                IsVehicleNotFoundElement(element.Value, element.FromErrorCollection, registration));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a single error element (an object, a bare string, or anything
    /// else) says "vehicle not found". A string element — as in
    /// <c>{"errors":["Resource not found"]}</c> or a bare
    /// <c>["Resource not found"]</c> array — is its own text; any other
    /// non-object shape (number, bool, null, nested array) carries no
    /// recognisable signal and is never "vehicle not found".
    /// </summary>
    private static bool IsVehicleNotFoundElement(
        JsonElement value, bool fromErrorCollection, string registration)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            return fromErrorCollection && SaysVehicleNotFound(value.GetString(), registration);
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        // DVSA's own code for a registration it does not hold.
        if (ErrorCodeProperties.Any(property => string.Equals(
            Text(value, property)?.Trim(), "MOTH-NF-01", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return (fromErrorCollection
                && (IsFourOhFour(Text(value, "code"))
                    || IsFourOhFour(Text(value, "status"))))
            || ErrorTextProperties
                .Select(property => Text(value, property))
                .Any(text => SaysVehicleNotFound(text, registration));
    }

    private static readonly string[] ErrorCodeProperties = ["errorCode", "code"];

    private static readonly string[] ErrorTextProperties =
        ["title", "detail", "message", "errorMessage", "reason", "error_description"];

    private static bool IsFourOhFour(string? value) =>
        string.Equals(value?.Trim(), "404", StringComparison.Ordinal);

    /// <summary>
    /// The vehicle-not-found wording, as either provider may phrase it. The
    /// gateway's own "Resource not found" names no vehicle and no registration
    /// and is deliberately not matched.
    /// </summary>
    private static bool SaysVehicleNotFound(string? text, string registration)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Replace('_', ' ');
        if (HasWords(value, "vehicle not found") || HasWords(value, "no mot"))
        {
            return true;
        }

        return HasWords(value, "not found")
            && (HasWords(value, "vehicle")
                || HasWords(value, "mot")
                || HasWords(value, registration));
    }

    /// <summary>Whether the text has the words whole: "remote" does not have "mot".</summary>
    private static bool HasWords(string text, string words) =>
        Regex.IsMatch(
            text,
            $@"\b{Regex.Escape(words)}\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The error objects in a provider body: the document itself, and the
    /// elements of an <c>errors</c>/<c>error</c> collection or a bare array.
    /// Only a collection element's bare "404" code counts as the VES
    /// vehicle-not-found signal — a root-level status code is what a gateway
    /// writes about its own route.
    /// </summary>
    private static IEnumerable<(JsonElement Value, bool FromErrorCollection)> ErrorElements(
        JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                yield return (item, true);
            }

            yield break;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        yield return (root, false);
        foreach (var name in new[] { "errors", "error" })
        {
            if (!root.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    yield return (item, true);
                }
            }
            else if (value.ValueKind == JsonValueKind.Object)
            {
                yield return (value, true);
            }
        }
    }

    /// <summary>
    /// Sends one provider request, answering null when no HTTP response came
    /// back at all (connection, TLS, DNS or the client's timeout). The caller
    /// reports that provider unavailable and retryable, the failure a 5xx gives, so the queued
    /// lookup takes its own back-off. Thrown out of the adapter, it was not a
    /// failure the lookup knows: when DVSA refused the TLS handshake for 35
    /// minutes on 9 November 2026 the queue redelivered within minutes and
    /// poisoned the work with no observation and no later retry. The caller's
    /// own cancellation still surfaces.
    /// </summary>
    private async Task<HttpResponseMessage?> SendOrUnreachedAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
                                          && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static VehicleLookupFailure ProviderFailure(string provider, HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter?.Delta;
        return response.StatusCode switch
        {
            HttpStatusCode.BadRequest => new($"{provider}_invalid", Retryable: false),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new($"{provider}_denied", Retryable: false),
            HttpStatusCode.TooManyRequests => new(
                $"{provider}_throttled",
                Retryable: true,
                retryAfter is { } delay && delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(30)),
            _ when (int)response.StatusCode >= 500 => new($"{provider}_unavailable", Retryable: true),
            _ => new($"{provider}_failed_{(int)response.StatusCode}", Retryable: false)
        };
    }

    private static string? Text(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(property, out var result)
            && result.ValueKind == JsonValueKind.String
            ? result.GetString()
            : null;

    private static int? Number(JsonElement value, string property) =>
        value.TryGetProperty(property, out var result) && result.TryGetInt32(out var number)
            ? number
            : null;

    private static long? LongNumber(JsonElement value, string property)
    {
        if (!value.TryGetProperty(property, out var result))
        {
            return null;
        }
        if (result.ValueKind == JsonValueKind.Number && result.TryGetInt64(out var number))
        {
            return number;
        }
        return result.ValueKind == JsonValueKind.String
            && long.TryParse(result.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
                ? number
                : null;
    }

    private static string Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));
    private static string Hash(ReadOnlySpan<byte> value) => Convert.ToHexString(SHA256.HashData(value));

    private static TimeSpan MaxAge(TimeSpan left, TimeSpan right) =>
        left > right ? left : right;

    private sealed record ProviderVehicleResult(
        VehicleDetails? Vehicle,
        bool NotFound,
        VehicleLookupFailure? Failure,
        string Identity,
        TimeSpan ResponseAge);
    private sealed record ProviderMotResult(
        VehicleDetails? Vehicle,
        IReadOnlyList<MotTestObservation> Tests,
        bool NotFound,
        VehicleLookupFailure? Failure,
        string Identity,
        TimeSpan ResponseAge,
        DateOnly? FirstRegisteredOn = null);
    private sealed record TokenResult(string? Token, VehicleLookupFailure? Failure, string Identity);
}
