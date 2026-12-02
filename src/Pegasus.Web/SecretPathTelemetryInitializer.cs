using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;

namespace Pegasus.Web;

/// <summary>
/// Keeps a credential that travels in a request path out of request
/// telemetry: Glass's one-use callback correlation and the provider's query,
/// and a photo link's token or a standing link's slug. The
/// recorded URL is the route template and nothing more, and a request name
/// that carries the raw path is renamed to the template too. The logging
/// scope's <c>RequestPath</c>, which every log written during the request
/// carries as a property, is rewritten the same way. An outbound call to
/// Glass's, whose editor key and return address travel in the query, is
/// recorded as its address without the query.
/// </summary>
public sealed class SecretPathTelemetryInitializer : ITelemetryInitializer
{
    private static readonly (string Prefix, string Template)[] SecretPaths =
    [
        ("/Integrations/Glass/Callback/", "/Integrations/Glass/Callback/{correlation}"),
        ("/c/", "/c/{token}"),
        ("/s/", "/s/{slug}")
    ];

    // Glass's editor and launch pages carry these in the query of the request
    // Pegasus makes to them.
    private static readonly string[] SecretQueryMarkers = ["ksid=", "ere_session=", "url0=", "caller="];

    // ASP.NET Core's hosting log scope names the raw request path so.
    private const string RequestPathProperty = "RequestPath";

    public void Initialize(ITelemetry telemetry)
    {
        // Whatever the item, its operation name may carry the raw path: a row
        // emitted before routing is named by the path, not the route template.
        if (telemetry.Context.Operation.Name is { Length: > 0 } operationName)
        {
            telemetry.Context.Operation.Name = Scrub(operationName);
        }

        if (telemetry is ISupportProperties { Properties: { } properties }
            && properties.TryGetValue(RequestPathProperty, out var requestPath)
            && ScrubPath(requestPath) is { } scrubbedPath)
        {
            properties[RequestPathProperty] = scrubbedPath;
        }

        if (telemetry is DependencyTelemetry { Data: { Length: > 0 } data } dependency && CarriesASecret(data))
        {
            dependency.Data = WithoutQuery(data);
            return;
        }

        if (telemetry is not RequestTelemetry { Url: { IsAbsoluteUri: true } url } request)
        {
            return;
        }

        foreach (var (prefix, template) in SecretPaths)
        {
            if (!url.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            request.Url = new UriBuilder(url)
            {
                Path = template,
                Query = string.Empty,
                Fragment = string.Empty
            }.Uri;
            if (request.Name is { } name && name.Contains(url.AbsolutePath, StringComparison.OrdinalIgnoreCase))
            {
                var space = name.IndexOf(' ', StringComparison.Ordinal);
                request.Name = space < 0 ? template : name[..(space + 1)] + template;
            }

            return;
        }
    }

    /// <summary>
    /// Whether an outbound call's recorded address holds a live editor key, a
    /// launch address or a one-use callback token: Glass's editor takes its
    /// session key in the query, and a launch names the callback it returns to.
    /// </summary>
    private static bool CarriesASecret(string data) =>
        SecretQueryMarkers.Any(marker => data.Contains(marker, StringComparison.OrdinalIgnoreCase))
        || data.Contains(SecretPaths[0].Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The address with no query, and a secret path as its template: the host
    /// and the page asked for, which is all a trace needs.
    /// </summary>
    private static string WithoutQuery(string data)
    {
        if (!Uri.TryCreate(data, UriKind.Absolute, out var address))
        {
            var query = data.IndexOf('?', StringComparison.Ordinal);
            return query < 0 ? data : data[..query];
        }

        return ScrubPath(address.AbsolutePath) is { } template
            ? address.GetLeftPart(UriPartial.Authority) + template
            : address.GetLeftPart(UriPartial.Path);
    }

    /// <summary>The template for a secret path, or null for any other path.</summary>
    private static string? ScrubPath(string? path)
    {
        if (path is null)
        {
            return null;
        }

        foreach (var (prefix, template) in SecretPaths)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return template;
            }
        }

        return null;
    }

    /// <summary>An operation name such as <c>GET /c/token</c> with a secret path rewritten to its template.</summary>
    private static string Scrub(string operationName)
    {
        var space = operationName.IndexOf(' ', StringComparison.Ordinal);
        var path = space < 0 ? operationName : operationName[(space + 1)..];
        return ScrubPath(path) is not { } template
            ? operationName
            : space < 0 ? template : operationName[..(space + 1)] + template;
    }
}
