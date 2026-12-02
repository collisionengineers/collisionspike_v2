using Microsoft.AspNetCore.Diagnostics;

namespace Pegasus.Web.WhatsApp;

/// <summary>
/// The answers the reader's surface gives outside its own handlers. Every
/// answer under <see cref="WhatsAppApi.SurfacePath"/> is JSON or a problem
/// document, with the token configured or not: a route that matches nothing
/// is 404 and a fault is 500. None of them meets the staff fallback policy
/// and its sign-in redirect, or the HTML error page.
/// </summary>
public static class WhatsAppSurface
{
    /// <summary>Carried by every endpoint the surface maps, so it tells its own routes from anything else routing chose under its path.</summary>
    internal static readonly object EndpointMarker = new Marker();

    public static bool IsSurfacePath(PathString path) =>
        path.StartsWithSegments(WhatsAppApi.SurfacePath);

    /// <summary>
    /// A fault under the surface is a problem document. A request the server
    /// could not read (a truncated body, one over the size limit) is the
    /// caller's fault, and its problem carries the status the server gave it.
    /// </summary>
    public static void UseWhatsAppFaults(this WebApplication app)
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

    private static int FaultStatusCode(HttpContext context) =>
        context.Features.Get<IExceptionHandlerFeature>()?.Error is BadHttpRequestException refused
            ? refused.StatusCode
            : StatusCodes.Status500InternalServerError;

    /// <summary>
    /// A request under the surface that none of its endpoints took is a 404
    /// problem document, answered after routing and before authentication.
    /// With no token configured the surface maps no endpoint, so this is the
    /// whole of its answer.
    /// </summary>
    public static void UseWhatsAppUnmatchedRoutes(this WebApplication app)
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

    private sealed class Marker
    {
    }
}
