using Microsoft.AspNetCore.Authorization;
using Azure.Core;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore.Authentication;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Validation.AspNetCore;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.Web.Mcp;

/// <summary>
/// Composition for the configuration-gated Automation Actor MCP ingress.
/// Nothing here is registered unless <c>Features:AutomationMcp</c> enabled it
/// at startup; the application otherwise keeps failing closed by exposing no
/// such ingress.
/// </summary>
public static class AutomationMcpExtensions
{
    /// <summary>
    /// How every tool writes its answer. A tool's output schema requires each
    /// of its properties, so a null is written as null; the MCP library's own
    /// options leave it out, and a client that checks refuses the answer.
    /// Every <c>WithTools</c> below takes these.
    /// </summary>
    internal static readonly JsonSerializerOptions ToolJson = new(McpJsonUtilities.DefaultOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static IServiceCollection AddPegasusAutomationMcp(
        this IServiceCollection services,
        AutomationMcpOptions options,
        string productVersion,
        TokenCredential? credential)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);

        services.AddSingleton(options);
        services.AddScoped<AutomationClientRegistry>();
        services.AddScoped<AutomationActorResolver>();
        services.AddScoped<AutomationMcpAuditor>();

        if (!options.UseDevelopmentKeys)
        {
            // Key Vault is a remote read behind a managed-identity token, so the
            // certificates load after the port binds, not while services are
            // composed. Registered before OpenIddict so the credentials are in
            // the options before the server's own configuration reads them; the
            // store's gate keeps any request from building the options earlier.
            var managedCredential = credential ?? throw new InvalidOperationException(
                "A managed-identity credential is required for Automation OAuth certificates.");
            var store = new OAuthCertificateStore();
            services.AddSingleton(store);
            services.AddHostedService(provider => new OAuthCertificateLoadService(
                store,
                () => KeyVaultOAuthCertificateLoader.Load(
                    managedCredential,
                    options.SigningCertificateSecretUris,
                    options.EncryptionCertificateSecretUris),
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(30),
                provider.GetRequiredService<ILogger<OAuthCertificateLoadService>>()));
            services.Configure<OpenIddictServerOptions>(store.AddTo);
        }

        services.AddOpenIddict()
            .AddCore(core => core
                .UseEntityFrameworkCore()
                .UseDbContext<PegasusDbContext>())
            .AddServer(server =>
            {
                server.SetTokenEndpointUris(AutomationMcp.TokenEndpointPath);
                server.SetAuthorizationEndpointUris(AutomationMcp.AuthorizationEndpointPath);
                // Pegasus Desktop ends its sign-in here. OpenIddict
                // answers revocation itself; only a client holding the
                // endpoint's permission may call it, and the Automation client
                // does not.
                server.SetRevocationEndpointUris(AutomationMcp.RevocationEndpointPath);
                server.AllowClientCredentialsFlow();
                // External MCP connectors (for example the Claude.ai remote
                // connector) obtain tokens by authorization code + PKCE with an
                // Administrator consent step; the client registration only
                // receives that grant when redirect URIs are configured.
                server.AllowAuthorizationCodeFlow().RequireProofKeyForCodeExchange();
                server.AllowRefreshTokenFlow();
                server.RegisterScopes([.. AutomationMcp.Scopes]);
                // MCP clients name the protected resource (RFC 8707) in their
                // authorization requests; the only valid one is this /mcp.
                server.RegisterResources(options.ResourceUri.AbsoluteUri);
                server.SetAccessTokenLifetime(AutomationMcp.AccessTokenLifetime);
                server.SetRefreshTokenLifetime(AutomationMcp.RefreshTokenLifetime);
                // A hard cap: a connector re-consents at least fortnightly, and
                // a Pegasus Desktop sign-in, whose principal carries its own
                // eight hours, ends when they are up.
                server.DisableSlidingRefreshTokenExpiration();
                if (options.UseDevelopmentKeys)
                {
                    server.AddEncryptionCertificate(CreateIsolatedCertificate("Pegasus MCP development encryption"));
                    server.AddSigningCertificate(CreateIsolatedCertificate("Pegasus MCP development signing"));
                }
                // Outside development keys the certificates join the options
                // once OAuthCertificateLoadService has read them (registered
                // above). TLS terminates at the App Service front end (the site is
                // HTTPS only); the app listens on plain HTTP behind it, as
                // does the in-process integration test server.
                server.UseAspNetCore()
                    .EnableTokenEndpointPassthrough()
                    .EnableAuthorizationEndpointPassthrough()
                    .DisableTransportSecurityRequirement();
            })
            .AddValidation(validation =>
            {
                validation.UseLocalServer();
                validation.UseAspNetCore();
                validation.AddAudiences(AutomationMcp.Audience);
            });

        services.AddAuthentication()
            .AddMcp(
                AutomationMcp.AuthenticationScheme,
                displayName: "Pegasus Automation MCP",
                mcpOptions =>
                {
                    mcpOptions.ForwardAuthenticate =
                        OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
                    // One document for the one server, listing every scope: a
                    // connector asks for them all and the Administrator ticks
                    // the ones its grant holds.
                    mcpOptions.ResourceMetadataUri = new Uri(
                        AutomationMcp.ResourceMetadataPath,
                        UriKind.Relative);
                    mcpOptions.ResourceMetadata = new()
                    {
                        Resource = options.ResourceUri.AbsoluteUri,
                        AuthorizationServers = { options.PublicOrigin.AbsoluteUri },
                        ScopesSupported = [.. AutomationMcp.Scopes],
                        ResourceName = "Pegasus Automation MCP"
                    };
                });
        services.AddAuthorizationBuilder()
            .AddPolicy(AutomationMcp.EndpointPolicy, policy =>
            {
                policy.AddAuthenticationSchemes(AutomationMcp.AuthenticationScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context =>
                    context.User.GetAudiences().Contains(
                        AutomationMcp.Audience,
                        StringComparer.Ordinal)
                    && AutomationMcp.Scopes.Any(context.User.HasScope));
            })
            .AddPolicy(AutomationMcp.DocumentsEndpointPolicy, policy =>
            {
                policy.AddAuthenticationSchemes(AutomationMcp.AuthenticationScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context =>
                    context.User.GetAudiences().Contains(
                        AutomationMcp.Audience,
                        StringComparer.Ordinal)
                    && context.User.HasScope(AutomationMcp.DocumentsScope));
            })
            .AddPolicy(AutomationMcp.IntakeEndpointPolicy, policy =>
            {
                policy.AddAuthenticationSchemes(AutomationMcp.AuthenticationScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context =>
                    context.User.GetAudiences().Contains(
                        AutomationMcp.Audience,
                        StringComparer.Ordinal)
                    && context.User.HasScope(AutomationMcp.IntakeScope));
            });

        // One server with every tool registered; tools/list is filtered by the
        // token's scopes.
        var toolListing = new AutomationToolListing();
        services.AddMcpServer(server =>
            {
                server.ServerInfo = new()
                {
                    Name = AutomationMcp.ServerName,
                    Version = productVersion
                };
                server.ServerInstructions = AutomationMcp.Instructions;
            })
            .WithHttpTransport(transport => transport.Stateless = true)
            .WithRequestFilters(filters => filters.AddListToolsFilter(toolListing.Filter))
            .WithTools<CaseMcpTools>(ToolJson)
            .WithTools<CaseEditMcpTools>(ToolJson)
            .WithTools<ValuationMcpTools>(ToolJson)
            .WithTools<CaseLifecycleMcpTools>(ToolJson)
            .WithTools<CaseQueryMcpTools>(ToolJson)
            .WithTools<EditLeaseMcpTools>(ToolJson)
            .WithTools<IntakeMcpTools>(ToolJson)
            .WithTools<DocumentMcpTools>(ToolJson)
            .WithTools<DocumentUploadMcpTools>(ToolJson)
            .WithTools<DocumentActionMcpTools>(ToolJson)
            .WithTools<ReportMcpTools>(ToolJson)
            .WithTools<ReportPreparationMcpTools>(ToolJson)
            .WithTools<AssessmentMcpTools>(ToolJson)
            .WithTools<MailMcpTools>(ToolJson)
            .WithTools<ClassifierRunMcpTools>(ToolJson)
            .WithTools<UnidentifiedMcpTools>(ToolJson)
            .WithTools<ImageIntakeMcpTools>(ToolJson)
            .WithTools<UploadGroupMcpTools>(ToolJson)
            .WithTools<TriageMcpTools>(ToolJson)
            .WithTools<AiJobMcpTools>(ToolJson)
            .WithTools<MarketResearchMcpTools>(ToolJson)
            .WithTools<WorkCentreMcpTools>(ToolJson)
            .WithTools<PhotoCaptureMcpTools>(ToolJson)
            .WithTools<SendMcpTools>(ToolJson)
            .WithTools<GlassMcpTools>(ToolJson)
            .WithTools<WhatsAppMcpTools>(ToolJson);
        return services;
    }

    private static X509Certificate2 CreateIsolatedCertificate(string subject)
    {
        using var key = RSA.Create(3072);
        var request = new CertificateRequest(
            $"CN={subject}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        using var generated = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
        return X509CertificateLoader.LoadPkcs12(
            generated.Export(X509ContentType.Pkcs12),
            null,
            X509KeyStorageFlags.EphemeralKeySet);
    }

    /// <summary>
    /// Maps the bearer-only automation surface: the token endpoint (client
    /// credentials, authorization code, refresh), the revocation endpoint's
    /// rate limit, the one streamable-HTTP MCP
    /// endpoint at <c>/mcp</c>, whose GET and DELETE answer 405 because the
    /// transport is stateless, and the two original-bytes routes the download
    /// tools name as <c>contentUrl</c>. The Administrator consent page at
    /// <c>/authorize</c> is a Razor Page (staff cookie), not mapped here. A
    /// staff browser cookie is never accepted on <c>/mcp</c>: the endpoint
    /// policy authenticates exclusively with the automation bearer scheme, and
    /// an unauthenticated call receives 401 with WWW-Authenticate naming the
    /// resource metadata.
    /// </summary>
    public static void MapPegasusAutomationMcp(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost(AutomationMcp.TokenEndpointPath, AutomationTokenEndpoint.ExchangeAsync)
            .AllowAnonymous()
            .RequireRateLimiting(AutomationMcp.RateLimitPolicy);
        // OpenIddict answers a revocation request inside authentication, so
        // this handler is never reached; the endpoint exists to put the
        // request under the ingress rate limit, which runs before it.
        app.MapPost(
                AutomationMcp.RevocationEndpointPath,
                () => Results.StatusCode(StatusCodes.Status404NotFound))
            .AllowAnonymous()
            .RequireRateLimiting(AutomationMcp.RateLimitPolicy);
        app.MapMcp(AutomationMcp.McpEndpointPath)
            .RequireAuthorization(AutomationMcp.EndpointPolicy)
            .RequireRateLimiting(AutomationMcp.RateLimitPolicy);
        // A stateless MapMcp maps POST only; without these, GET and DELETE
        // fall to the staff fallback policy and its sign-in redirect.
        app.MapMethods(
                AutomationMcp.McpEndpointPath,
                [HttpMethods.Get, HttpMethods.Delete],
                context =>
                {
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    context.Response.Headers.Allow = HttpMethods.Post;
                    return Task.CompletedTask;
                })
            .RequireAuthorization(AutomationMcp.EndpointPolicy)
            .RequireRateLimiting(AutomationMcp.RateLimitPolicy);

        app.MapGet(
                AutomationMcp.DocumentContentPath + "/{occurrenceId:guid}/versions/{versionId:guid}",
                AutomationDocumentStreaming.GetAsync)
            .RequireAuthorization(AutomationMcp.DocumentsEndpointPolicy)
            .RequireRateLimiting(AutomationMcp.RateLimitPolicy);
        app.MapGet(
                AutomationMcp.IntakeSourceContentPath + "/{receiptId:guid}",
                AutomationDocumentStreaming.GetIntakeSourceAsync)
            .RequireAuthorization(AutomationMcp.IntakeEndpointPolicy)
            .RequireRateLimiting(AutomationMcp.RateLimitPolicy);
    }
}
