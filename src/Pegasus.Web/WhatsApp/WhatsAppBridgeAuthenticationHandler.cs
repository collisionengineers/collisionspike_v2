using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Pegasus.Core.Identity;

namespace Pegasus.Web.WhatsApp;

/// <summary>
/// Authenticates <c>Authorization: Bearer &lt;WhatsApp:BridgeToken&gt;</c>. No
/// cookie, no session, no antiforgery: a staff browser cookie is never
/// accepted here and the token is never accepted anywhere else. The token is
/// compared in fixed time, and every refused presentation is a security event
/// that never carries the token.
/// </summary>
internal sealed class WhatsAppBridgeAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    WhatsAppBridgeSettings settings,
    ISecurityEventWriter securityEvents,
    TimeProvider timeProvider)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string Subject = "whatsapp-bridge";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(header))
        {
            return AuthenticateResult.NoResult();
        }

        const string bearer = "Bearer ";
        var presented = header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)
            ? header[bearer.Length..].Trim()
            : null;
        if (presented is null || !Matches(presented))
        {
            await DenyAsync("whatsapp_bridge_token_rejected");
            return AuthenticateResult.Fail("The WhatsApp reader's token is not valid.");
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, Subject)], Scheme.Name);
        return AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (string.IsNullOrEmpty(Request.Headers.Authorization.ToString()))
        {
            await DenyAsync("whatsapp_bridge_token_missing");
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = $"Bearer realm=\"{WhatsAppApi.Realm}\"";
        await Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "The WhatsApp reader's token is missing or not valid.")
            .ExecuteAsync(Context);
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "The WhatsApp reader's token may not perform this operation.")
            .ExecuteAsync(Context);

    /// <summary>Both sides are hashed first, so the compare takes the same time whatever was presented.</summary>
    private bool Matches(string presented) =>
        settings.BridgeToken is { } expected
        && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)),
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)));

    private Task DenyAsync(string reasonCode) =>
        securityEvents.AppendAsync(
            new SecurityEvent(
                Guid.NewGuid(),
                SecurityEventType.Token,
                SecurityEventOutcome.Denied,
                Subject,
                timeProvider.GetUtcNow(),
                Context.TraceIdentifier,
                reasonCode),
            Context.RequestAborted);
}
