using Microsoft.AspNetCore.Diagnostics;

namespace Pegasus.Web.PrincipalApi;

/// <summary>
/// The answers the Principal API gives outside its own handlers. Every answer
/// under <see cref="PrincipalApi.SurfacePath"/> is the contract's JSON or a
/// problem document, with the gate on or off: a route that matches nothing is
/// 404, a method a route does not take is 405, a refused rate is 429 and a
/// fault is 500. None of them meets the staff fallback policy and its sign-in
/// redirect, or the HTML error page (FRD-09, R1342, R1364).
/// </summary>
public static class PrincipalApiSurface
{
    /// <summary>
    /// Carried by every endpoint <see cref="PrincipalApiEndpoints.MapPegasusPrincipalApi"/>
    /// maps, so the surface tells its own routes from anything else routing
    /// chose under its path.
    /// </summary>
    internal static readonly object EndpointMarker = new Marker();

    public static bool IsSurfacePath(PathString path) =>
        path.StartsWithSegments(PrincipalApi.SurfacePath);

    /// <summary>
    /// A fault under the surface is a 500 problem document. Wired inside the
    /// application's own exception handler, and the developer exception page,
    /// so it catches first in every environment; the registered
    /// <see cref="IExceptionHandler"/> services, the client-abort 499 among
    /// them, still run before it. A request the server could not read
    /// (<see cref="BadHttpRequestException"/>: a truncated or malformed body,
    /// a body sent too slowly, one over the size limit) is the caller's
    /// fault, and its problem carries the status the server gave it (400,
    /// 408, 413), not a 500 that tells the caller to try again.
    /// </summary>
    public static void UsePrincipalApiFaults(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseWhen(
            context => IsSurfacePath(context.Request.Path),
            branch => branch.UseExceptionHandler(new ExceptionHandlerOptions
            {
                ExceptionHandler = context =>
                    Results.Problem(statusCode: FaultStatusCode(context)).ExecuteAsync(context)
            }));
    }

    /// <summary>
    /// A refused rate under the surface is a 429 problem document; the
    /// limiter has already set the status and <c>Retry-After</c> (FRD-09,
    /// R1342, R1364).
    /// </summary>
    public static Task WriteRateLimitedAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests).ExecuteAsync(context);
    }

    private static int FaultStatusCode(HttpContext context) =>
        context.Features.Get<IExceptionHandlerFeature>()?.Error is BadHttpRequestException refused
            ? refused.StatusCode
            : StatusCodes.Status500InternalServerError;

    /// <summary>
    /// A request under the surface that no Principal API endpoint took is a
    /// 404 problem document, answered after routing and before
    /// authentication. That covers an unknown path, another version, an id
    /// the route constraint refuses, and the whole surface when the gate is
    /// off. Routing's own 405 endpoint is answered 404 here too: the
    /// surface's routes map their own 405 (<see cref="MapMethodNotAllowed"/>),
    /// so routing's can only come from a catch-all elsewhere, such as the
    /// static assets' runtime fallback, and would otherwise disclose a shape
    /// the surface does not have.
    /// </summary>
    public static void UsePrincipalApiUnmatchedRoutes(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.Use(async (context, next) =>
        {
            if (IsSurfacePath(context.Request.Path)
                && context.GetEndpoint()?.Metadata.GetMetadata<Marker>() is null)
            {
                await Results.Problem(statusCode: StatusCodes.Status404NotFound).ExecuteAsync(context);
                return;
            }

            await next(context);
        });
    }

    /// <summary>
    /// Answers every method <paramref name="pattern"/> does not take with a
    /// 405 problem document naming the one it does. Mapped rather than left
    /// to routing: where the static assets' runtime fallback is mapped (a host
    /// run from its build output, as the tests and the test instance are), its
    /// GET/HEAD catch-all is offered a GET or HEAD the route refuses, declines
    /// it on its file constraint and leaves no endpoint at all, so routing's
    /// 405 never appears. Ordered after the route's own handler, and
    /// anonymous as routing's 405 is: the method is refused before the
    /// credential matters.
    /// </summary>
    internal static void MapMethodNotAllowed(this RouteGroupBuilder group, string pattern, string allow) =>
        group.Map(pattern, (HttpContext context) =>
            {
                context.Response.Headers.Allow = allow;
                return Results.Problem(statusCode: StatusCodes.Status405MethodNotAllowed);
            })
            .WithOrder(1)
            .AllowAnonymous();

    private sealed class Marker
    {
    }
}
