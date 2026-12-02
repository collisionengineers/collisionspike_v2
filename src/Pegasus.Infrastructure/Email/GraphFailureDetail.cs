using System.Text.Json;

namespace Pegasus.Infrastructure.Email;

/// <summary>
/// What a failed Graph response says about itself, for the exception and log line
/// an engineer reads: Graph's own error code and the request ids Microsoft asks to
/// be quoted. Each value is kept only if it is a short run of letters, digits and
/// <c>_ . -</c>; no message body, address or token is ever carried.
/// </summary>
internal static class GraphFailureDetail
{
    private const int MaximumValueLength = 100;

    /// <summary>
    /// A parenthesised clause such as <c> (error code ErrorServerBusy, request-id …,
    /// client-request-id …)</c> naming what is present, or empty when none is.
    /// </summary>
    public static string Describe(HttpResponseMessage response, string body)
    {
        ArgumentNullException.ThrowIfNull(response);
        var parts = new List<string>(3);
        if (ErrorCode(body) is { } code)
        {
            parts.Add($"error code {code}");
        }
        if (Header(response, "request-id") is { } requestId)
        {
            parts.Add($"request-id {requestId}");
        }
        if (Header(response, "client-request-id") is { } clientRequestId)
        {
            parts.Add($"client-request-id {clientRequestId}");
        }
        return parts.Count == 0 ? string.Empty : $" ({string.Join(", ", parts)})";
    }

    private static string? ErrorCode(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                    ? Safe(code.GetString())
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values)
            ? Safe(values.FirstOrDefault())
            : null;

    private static string? Safe(string? value) =>
        value is { Length: > 0 and <= MaximumValueLength }
            && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-')
                ? value
                : null;
}
