using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Experian;

/// <summary>
/// Experian as the connected vehicle history check. Run Experian
/// check asks <c>POST /v2/vehicle/</c>, through its own
/// <see cref="ExperianClient"/>, for the registration's condition (write-off)
/// markers only, and answers the markers the insurer has not removed.
///
/// <para>
/// <b>Every failure is "unavailable".</b> The page says the same approved
/// sentence whatever stopped the check — the account, Experian or the
/// network — and the reason goes to the host log by its failure code and
/// stage. The one exception is Experian answering that it holds no vehicle
/// for the registration, which is its own answer.
/// </para>
/// </summary>
public sealed partial class ExperianVehicleHistoryProvider(
    ExperianClient client,
    ILogger<ExperianVehicleHistoryProvider> logger) : IVehicleHistoryCheckProvider
{
    public async Task<VehicleHistoryCheckResult> CheckAsync(string registration, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registration);
        try
        {
            // A Custom Search for the condition block alone.
            var (status, body) = await client.QueryVehicleAsync(
                JsonSerializer.SerializeToUtf8Bytes(
                    new VehicleQuery(registration, new VehicleQueryData(Condition: true))),
                cancellationToken);

            using (body)
            {
                if (status == HttpStatusCode.NotFound && ExperianClient.IsVehicleNotFound(body))
                {
                    LogNotFound(logger, ExperianFailureCode.NotFound);
                    return VehicleHistoryCheckResult.NotFound;
                }

                if ((int)status is < 200 or > 299)
                {
                    throw new ExperianFailure("vehicle", status, null);
                }

                return Answer(body);
            }
        }
        catch (Exception exception) when (exception is ExperianFailure or InvalidOperationException)
        {
            var code = Code(exception);
            LogUnavailable(
                logger,
                code,
                Detail(exception),
                code == ExperianFailureCode.Transport ? exception.InnerException : null);
            throw new VehicleHistoryCheckUnavailableException(exception);
        }
    }

    /// <summary>Experian's message for a plate change on record ("Plate Change").</summary>
    internal const string PlateChangeMessageId = "13";

    /// <summary>Experian's message for a vehicle imported from outside the EU.</summary>
    internal const string ImportedOutsideEuMessageId = "20";

    /// <summary>Experian's message for a vehicle with no DVLA registration.</summary>
    internal const string NoDvlaRegistrationMessageId = "29";

    /// <summary>Experian's message refusing a block the account may not see.</summary>
    internal const string PermissionDeniedMessageId = "100";

    /// <summary>
    /// The vehicle's answer. <c>vehicle.provenance.condition[]</c>
    /// holds its MIAFTR entries, without the ones the insurer has removed:
    /// category is <c>losstype</c>, else <c>status</c>, with the
    /// entry's <c>theftindicator</c> and <c>lossdate</c>. Experian
    /// leaves the condition block out when the vehicle has none, so an answer
    /// without it has no write-off records, unless message 100 refuses
    /// ConditionRecords ("Permission to view ConditionRecords was denied"):
    /// that check could not answer, so it is unavailable, never a clean
    /// vehicle, and the log names Experian's message ids. Message 13 ("Plate
    /// Change") is a plate change on record; message 20, or
    /// <c>vehicle.status.imported</c> "NonEU", an import from outside the EU
    /// with the summary's first UK registration and manufacture years; message
    /// 29 no DVLA registration. Other messages, including a refusal of
    /// another block, do not change the answer.
    /// </summary>
    internal static VehicleHistoryCheckResult Answer(JsonDocument? body)
    {
        if (body?.RootElement is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("vehicle", out var vehicle)
            || vehicle.ValueKind != JsonValueKind.Object)
        {
            throw new ExperianFailure("vehicle", null, "vehicle=absent");
        }

        var messages = Messages(root);
        if (messages.Any(message => message.Id == PermissionDeniedMessageId
            && message.Title.Contains("ConditionRecords", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ExperianFailure("vehicle", null, "condition=refused" + ExperianClient.MessageIds(root));
        }

        var records = new List<VehicleWriteOffRecord>();
        if (vehicle.TryGetProperty("provenance", out var provenance))
        {
            if (provenance.ValueKind != JsonValueKind.Object)
            {
                throw new ExperianFailure("vehicle", null, "provenance=unreadable" + ExperianClient.MessageIds(root));
            }

            if (provenance.TryGetProperty("condition", out var conditions))
            {
                if (conditions.ValueKind != JsonValueKind.Array)
                {
                    throw new ExperianFailure("vehicle", null, "condition=unreadable" + ExperianClient.MessageIds(root));
                }

                foreach (var condition in conditions.EnumerateArray())
                {
                    if (condition.ValueKind != JsonValueKind.Object
                        || !string.IsNullOrWhiteSpace(Text(condition, "dateremoved")))
                    {
                        continue;
                    }

                    records.Add(new(
                        Text(condition, "losstype") ?? Text(condition, "status"),
                        Text(condition, "theftindicator"),
                        Date(Text(condition, "lossdate"))));
                }
            }
        }

        return VehicleHistoryCheckResult.Found(
            records,
            messages.Any(message => message.Id == PlateChangeMessageId),
            messages.Any(message => message.Id == ImportedOutsideEuMessageId) || ImportedNonEu(vehicle)
                ? Import(vehicle)
                : null,
            messages.Any(message => message.Id == NoDvlaRegistrationMessageId));
    }

    private static bool ImportedNonEu(JsonElement vehicle) =>
        vehicle.TryGetProperty("status", out var status)
        && status.ValueKind == JsonValueKind.Object
        && string.Equals(Text(status, "imported"), "NonEU", StringComparison.OrdinalIgnoreCase);

    /// <summary>The import's years from <c>vehicle.summary</c>, where Experian gives them.</summary>
    private static VehicleImportRecord Import(JsonElement vehicle)
    {
        if (!vehicle.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.Object)
        {
            return new(null, null);
        }

        int? manufactured = summary.TryGetProperty("yearofmanufacture", out var year)
            && year.ValueKind == JsonValueKind.Number
            && year.TryGetInt32(out var value)
            ? value
            : Date(Text(summary, "dateofmanufacture"))?.Year;
        return new(Date(Text(summary, "dateoffirstreginuk"))?.Year, manufactured);
    }

    /// <summary>Experian's top-level messages, each id with its title.</summary>
    private static List<(string Id, string Title)> Messages(JsonElement root)
    {
        var messages = new List<(string Id, string Title)>();
        if (!root.TryGetProperty("messages", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return messages;
        }

        foreach (var message in list.EnumerateArray())
        {
            if (message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("id", out var id)
                && id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                messages.Add((id.ToString().Trim(), Text(message, "title") ?? string.Empty));
            }
        }

        return messages;
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;

    /// <summary>The calendar date as Experian wrote it, whatever time or offset follows.</summary>
    private static DateOnly? Date(string? value) =>
        value is { Length: >= 10 }
        && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    private static string Code(Exception exception) => exception switch
    {
        ExperianFailure failure => failure.Status switch
        {
            HttpStatusCode.BadRequest => ExperianFailureCode.Rejected,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ExperianFailureCode.Forbidden,
            HttpStatusCode.NotFound => ExperianFailureCode.ProviderFailed,
            HttpStatusCode.TooManyRequests => ExperianFailureCode.Throttled,
            not null => ExperianFailureCode.ProviderFailed,
            null when failure.InnerException is not null => ExperianFailureCode.Transport,
            null => ExperianFailureCode.Unreadable,
        },
        _ => ExperianFailureCode.Configuration,
    };

    private static string Detail(Exception exception) => exception switch
    {
        ExperianFailure failure => $"stage={failure.Stage}"
            + (failure.Status is { } status ? $" status={(int)status}" : string.Empty)
            + (failure.Detail is { } detail ? " " + detail : string.Empty),
        // A configuration refusal names its key and nothing secret.
        _ => exception.Message,
    };

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Experian vehicle history check was unavailable at {FailureCode} {Detail}")]
    private static partial void LogUnavailable(ILogger logger, string failureCode, string detail, Exception? exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Experian vehicle history check answered {FailureCode}")]
    private static partial void LogNotFound(ILogger logger, string failureCode);

    internal static class ExperianFailureCode
    {
        public const string NotFound = "experian.history.not_found";
        public const string Rejected = "experian.history.rejected";
        public const string Forbidden = "experian.history.forbidden";
        public const string Throttled = "experian.history.throttled";
        public const string ProviderFailed = "experian.history.provider_failed";
        public const string Unreadable = "experian.history.unreadable";
        public const string Transport = "experian.history.transport";
        public const string Configuration = "experian.history.configuration";
    }

    /// <summary>The <c>VehicleQueryV2</c> request: <c>{"vrm":…,"data":{"condition":true}}</c>.</summary>
    private sealed record VehicleQuery(
        [property: System.Text.Json.Serialization.JsonPropertyName("vrm")] string Vrm,
        [property: System.Text.Json.Serialization.JsonPropertyName("data")] VehicleQueryData Data);

    private sealed record VehicleQueryData(
        [property: System.Text.Json.Serialization.JsonPropertyName("condition")] bool Condition);
}
