using System.Diagnostics;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Pegasus.Web;

/// <summary>
/// Drops the request rows and the SQL rows that carry no information, so the
/// daily telemetry cap is spent on staff pages: the readiness probes (one a
/// minute; once the schema has been found current, one SQL call each), the
/// diagnostics version endpoint, static files, the App Service Always On
/// ping (<c>GET /</c> answered with a redirect), the capture app's static files (not its API), the SQL calls of the
/// keep-warm passes, and the Case and Vehicle images pages' request-to-edit long poll
/// (<c>WatchEditRequest</c>, held up to about 25 seconds) and its
/// once-a-minute lease beat (<c>HeartbeatLease</c>) with their SQL calls, and
/// the Glass's helper extension's poll every two seconds while an editor
/// window is open (<c>/Integrations/Glass/Help/Poll</c>), so
/// they count against neither the page's budget nor the cap. A failed one (unsuccessful, or a 5xx) is always kept, so
/// a failing probe still shows. It also drops an exception row that is only a
/// cancellation (<see cref="ClientAbort"/>) raised while its request was
/// aborted; any other exception is kept. Everything else passes through. It
/// runs before adaptive sampling, so what it drops does not count against the
/// sampling budget either.
/// </summary>
public sealed class QuietRequestTelemetryFilter(
    ITelemetryProcessor next,
    IHttpContextAccessor? httpContextAccessor = null) : ITelemetryProcessor
{
    private static readonly PathString[] QuietPrefixes =
    [
        "/health",
        "/css",
        "/js",
        "/fonts",
        "/images",
        "/diagnostics",
        "/capture/capture.css",
        "/capture/capture.js",
        "/capture/img",
        "/Integrations/Glass/Help/Poll"
    ];

    public void Process(ITelemetry item)
    {
        if (!IsQuiet(item))
        {
            next.Process(item);
        }
    }

    /// <summary>
    /// Whether a request path is one of the quiet ones. The keep-warm
    /// page signal skips the same paths.
    /// </summary>
    internal static bool IsQuietPath(PathString path)
    {
        foreach (var prefix in QuietPrefixes)
        {
            if (path.StartsWithSegments(prefix))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the request is a Case or Vehicle images page's request-to-edit long poll or
    /// its lease heartbeat (<c>HeartbeatLease</c>; a Vehicle images page's is <c>HeartbeatEdit</c>),
    /// named by the handler in the query string.
    /// </summary>
    internal static bool IsQuietHandler(PathString path, QueryString query)
    {
        if (!(path.StartsWithSegments("/Cases") || path.StartsWithSegments("/VehicleImages")) || !query.HasValue)
        {
            return false;
        }

        var handler = QueryHelpers.ParseQuery(query.Value)
            .TryGetValue("handler", out var values) ? values.ToString() : string.Empty;
        return string.Equals(handler, "WatchEditRequest", StringComparison.OrdinalIgnoreCase)
            || string.Equals(handler, "HeartbeatLease", StringComparison.OrdinalIgnoreCase)
            || string.Equals(handler, "HeartbeatEdit", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsQuiet(ITelemetry item) => item switch
    {
        RequestTelemetry request => !IsFailure(request.Success, request.ResponseCode)
            && (IsQuietPath(RequestPath(request))
                || IsQuietHandler(RequestPath(request), RequestQuery(request))
                || IsAlwaysOnPing(request)),
        DependencyTelemetry dependency => !IsFailure(dependency.Success, dependency.ResultCode)
            && (IsQuietPath(PathOf(dependency.Context.Operation.Name))
                || InQuietHandlerRequest()
                || InWarmUpPass()),
        ExceptionTelemetry exception => IsAbortedCancellation(exception),
        _ => false
    };

    /// <summary>
    /// Whether the exception is a cancellation raised on a request whose caller
    /// has hung up. The request is the one running on this flow, so an exception
    /// outside a request, or on a live one, is kept.
    /// </summary>
    private bool IsAbortedCancellation(ExceptionTelemetry telemetry) =>
        telemetry.Exception is { } exception
        && httpContextAccessor?.HttpContext is { RequestAborted.IsCancellationRequested: true }
        && ClientAbort.IsCancellation(exception);

    /// <summary>
    /// Whether the call was made inside a keep-warm pass. A pass has no request,
    /// so its calls carry no path; it runs under one activity, and a dependency
    /// is tracked on the flow that made the call, where that activity is an
    /// ancestor of the current one. A pass reads what staff pages read, every
    /// few minutes, and its successful calls say nothing a page does not.
    /// </summary>
    private static bool InWarmUpPass()
    {
        for (var activity = Activity.Current; activity is not null; activity = activity.Parent)
        {
            if (activity.OperationName == Health.StartupWarmup.PassActivityName)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the call was made on a request that is a quiet handler.</summary>
    private bool InQuietHandlerRequest() =>
        httpContextAccessor?.HttpContext?.Request is { } request
        && IsQuietHandler(request.Path, request.QueryString);

    private static QueryString RequestQuery(RequestTelemetry request) =>
        request.Url is { IsAbsoluteUri: true } url ? new QueryString(url.Query) : default;

    private static bool IsFailure(bool? success, string? resultCode) =>
        success == false
        || (int.TryParse(resultCode, out var status) && status >= 500);

    private static bool IsAlwaysOnPing(RequestTelemetry request) =>
        request.Name?.StartsWith("GET ", StringComparison.Ordinal) == true
        && RequestPath(request) == "/"
        && request.ResponseCode == "302";

    private static PathString RequestPath(RequestTelemetry request) =>
        request.Url is { IsAbsoluteUri: true } url ? url.AbsolutePath : PathOf(request.Name);

    /// <summary>The path of an operation name such as <c>GET /health/ready</c>.</summary>
    private static PathString PathOf(string? operationName)
    {
        if (string.IsNullOrEmpty(operationName))
        {
            return default;
        }

        var space = operationName.IndexOf(' ');
        var path = space < 0 ? operationName : operationName[(space + 1)..];
        return path.StartsWith('/') ? new PathString(path) : default;
    }
}
