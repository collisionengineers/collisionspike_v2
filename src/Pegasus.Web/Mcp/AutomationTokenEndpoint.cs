using System.Security.Claims;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using Pegasus.Core.Identity;
using Pegasus.Web.Authentication;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Pegasus.Web.Mcp;

/// <summary>
/// Token issuance for the authorization server's two clients. OpenIddict has
/// already authenticated the client (and, for the authorization-code and
/// refresh grants, validated the code or refresh token, the redirect URI and
/// the PKCE verifier) before this passthrough handler runs.
/// <para>
/// The Automation client's client-credentials grant names the Automation
/// Actor: the subject is the client id. Its authorization-code and refresh
/// grants are a connector's and name the member of staff who approved it. The
/// Administrator kill switch is checked for both. Pegasus Desktop's client
/// names the member of staff who signed in.
/// </para>
/// Routine successful issuance stays content-safe telemetry; denials write
/// security events.
/// </summary>
internal static class AutomationTokenEndpoint
{
    public static async Task<IResult> ExchangeAsync(
        HttpContext httpContext,
        AutomationClientRegistry registry,
        ISecurityEventWriter securityEvents,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var request = httpContext.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException(
                "The OpenIddict server request is unavailable.");
        var staffGrant = request.IsAuthorizationCodeGrantType()
            || request.IsRefreshTokenGrantType();
        if (!request.IsClientCredentialsGrantType() && !staffGrant)
        {
            return Forbid(
                Errors.UnsupportedGrantType,
                "Only the client-credentials, authorization-code and refresh-token grants are supported.");
        }

        var clientId = request.ClientId
            ?? throw new InvalidOperationException(
                "The authenticated token request is missing its client identifier.");
        var desktop = registry.IsDesktop(clientId);
        if (desktop && !staffGrant)
        {
            return Forbid(
                Errors.UnauthorizedClient,
                "Only the authorization-code and refresh-token grants are permitted for this client.");
        }

        if (!desktop && !await registry.IsEnabledAsync(clientId, cancellationToken))
        {
            await securityEvents.AppendAsync(
                new SecurityEvent(
                    Guid.NewGuid(),
                    SecurityEventType.Client,
                    SecurityEventOutcome.Denied,
                    clientId,
                    timeProvider.GetUtcNow(),
                    httpContext.TraceIdentifier,
                    "automation_client_disabled")
                    .By(ActionActor.Automation(clientId)),
                cancellationToken);
            return Forbid(
                Errors.UnauthorizedClient,
                "The Automation client registration is disabled.");
        }

        return staffGrant
            ? await ExchangeStaffAsync(
                httpContext,
                desktop ? null : clientId,
                request.IsRefreshTokenGrantType(),
                timeProvider,
                cancellationToken)
            : Results.SignIn(
                AutomationPrincipal.Create(clientId, request.GetScopes()),
                properties: null,
                OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// A code or refresh token that names a member of staff becomes tokens
    /// only while that account could still sign in to Pegasus: enabled,
    /// holding a staff role, not waiting on a password change, and with the
    /// security stamp it had when the person approved it. A disable, a role
    /// change, a password reset and a forced sign-out each move the stamp, so
    /// each ends the grant here. The scopes were fixed at the approval. The
    /// transport records the refusal.
    /// </summary>
    /// <param name="connectorClientId">
    /// The Automation client, for a connector's grant; null for Pegasus Desktop's.
    /// </param>
    private static async Task<IResult> ExchangeStaffAsync(
        HttpContext httpContext,
        string? connectorClientId,
        bool renewal,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var granted = await httpContext.AuthenticateAsync(
            OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        var principal = granted.Principal;
        var grantId = principal?.GetClaim(AutomationMcp.GrantIdentityClaim);
        if (principal is null
            || !StaffGrantPrincipal.NamesStaff(principal)
            || !string.Equals(StaffGrantPrincipal.ConnectorClient(principal), connectorClientId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(grantId)
            || !Guid.TryParse(principal.GetClaim(Claims.Subject), out var staffId))
        {
            return Forbid(Errors.InvalidGrant, "The authorization is no longer valid.");
        }

        var account = await StaffAccountReader.ReadAsync(
            httpContext.RequestServices, staffId, cancellationToken);
        var stamp = principal.GetClaim(AutomationMcp.StaffStampClaim);
        if (account is not { IsEnabled: true, MustChangePassword: false, Role: not null }
            || string.IsNullOrEmpty(stamp)
            || !StaffPrincipalValidator.StampMatches(account.SecurityStamp, stamp))
        {
            return Forbid(Errors.InvalidGrant, "The authorization is no longer valid.");
        }

        var issued = connectorClientId is null
            ? StaffGrantPrincipal.ForDesktop(staffId, stamp, grantId, principal.GetScopes())
            : StaffGrantPrincipal.ForConnector(connectorClientId, staffId, stamp, grantId, principal.GetScopes());
        if (renewal && principal.GetExpirationDate() is { } grantEnds)
        {
            // A renewed refresh token keeps the grant's end, and the access
            // token issued with it does not outlive it.
            var remaining = grantEnds - timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return Forbid(Errors.InvalidGrant, "The authorization is no longer valid.");
            }
            if (remaining < AutomationMcp.AccessTokenLifetime)
            {
                issued.SetAccessTokenLifetime(remaining);
            }
        }

        return Results.SignIn(
            issued,
            properties: null,
            OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    private static IResult Forbid(string error, string description) =>
        Results.Forbid(
            new AuthenticationProperties(new Dictionary<string, string?>
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description
            }),
            [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
}

/// <summary>
/// The principal the client-credentials grant issues: the subject and the
/// grant are the client id, with the granted per-area scopes, the fixed MCP
/// audience and access-token destinations. It names the Automation Actor and
/// no person, and carries no refresh token.
/// </summary>
internal static class AutomationPrincipal
{
    public static ClaimsPrincipal Create(
        string clientId,
        IEnumerable<string> scopes)
    {
        var identity = new ClaimsIdentity(
            TokenValidationParameters.DefaultAuthenticationType,
            Claims.Name,
            Claims.Role);
        identity.SetClaim(Claims.Subject, clientId);
        identity.SetClaim(AutomationMcp.GrantIdentityClaim, clientId);
        identity.SetScopes(scopes);
        identity.SetResources(AutomationMcp.Audience);
        identity.SetDestinations(_ => [Destinations.AccessToken]);
        return new ClaimsPrincipal(identity);
    }
}

/// <summary>
/// The principal a member of staff's approval issues, for Pegasus Desktop or
/// for their connector: the subject is the person's id, never a client id; the
/// grant is the approval's own identity; and it carries the account's security
/// stamp, which every later check compares with the account. A connector's
/// also names the client it was approved for. Audience and destinations are
/// the Automation principal's. The server's refresh tokens do not slide, so a
/// renewal keeps the approval's end: 14 days for a connector, and
/// <see cref="AutomationMcp.DesktopSignInLifetime"/> for Pegasus Desktop.
/// </summary>
internal static class StaffGrantPrincipal
{
    private const string ConnectorGrantPrefix = "grant:";

    public static ClaimsPrincipal ForDesktop(
        Guid staffId,
        string securityStamp,
        string grantId,
        IEnumerable<string> scopes)
    {
        var principal = Create(connectorClientId: null, staffId, securityStamp, grantId, scopes);
        principal.SetRefreshTokenLifetime(AutomationMcp.DesktopSignInLifetime);
        return principal;
    }

    public static ClaimsPrincipal ForConnector(
        string clientId,
        Guid staffId,
        string securityStamp,
        string grantId,
        IEnumerable<string> scopes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        return Create(clientId, staffId, securityStamp, grantId, scopes);
    }

    /// <summary>The identity of one Pegasus Desktop sign-in, kept across its renewals.</summary>
    public static string NewDesktopGrantId() => $"desktop:{Guid.NewGuid():N}";

    /// <summary>The identity of one connector approval, kept across its renewals.</summary>
    public static string NewConnectorGrantId() => $"{ConnectorGrantPrefix}{Guid.NewGuid():N}";

    /// <summary>Whether what holds an AI job is a connector's grant, which is never shown to staff.</summary>
    public static bool IsConnectorGrant(string? holder) =>
        holder?.StartsWith(ConnectorGrantPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// Whether a validated principal names a member of staff: only their
    /// tokens carry the account's security stamp.
    /// </summary>
    public static bool NamesStaff(ClaimsPrincipal principal) =>
        principal.HasClaim(claim => claim.Type == AutomationMcp.StaffStampClaim);

    /// <summary>The client a connector's principal was approved for; null for any other principal.</summary>
    public static string? ConnectorClient(ClaimsPrincipal principal) =>
        principal.FindFirst(AutomationMcp.ConnectorClientClaim)?.Value;

    private static ClaimsPrincipal Create(
        string? connectorClientId,
        Guid staffId,
        string securityStamp,
        string grantId,
        IEnumerable<string> scopes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(securityStamp);
        ArgumentException.ThrowIfNullOrWhiteSpace(grantId);
        var identity = new ClaimsIdentity(
            TokenValidationParameters.DefaultAuthenticationType,
            Claims.Name,
            Claims.Role);
        identity.SetClaim(Claims.Subject, staffId.ToString("D"));
        identity.SetClaim(AutomationMcp.GrantIdentityClaim, grantId);
        identity.SetClaim(AutomationMcp.StaffStampClaim, securityStamp);
        if (connectorClientId is not null)
        {
            identity.SetClaim(AutomationMcp.ConnectorClientClaim, connectorClientId);
        }
        identity.SetScopes(scopes);
        identity.SetResources(AutomationMcp.Audience);
        identity.SetDestinations(_ => [Destinations.AccessToken]);
        return new ClaimsPrincipal(identity);
    }
}
