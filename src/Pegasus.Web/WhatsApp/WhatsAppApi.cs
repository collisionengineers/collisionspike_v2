namespace Pegasus.Web.WhatsApp;

/// <summary>
/// Fixed names for the reader's machine surface: one path, one bearer scheme
/// that accepts the configured token and nothing else, and a rate-limit
/// policy partitioned by calling address (the limiter runs before
/// authentication, so a presented token cannot be the partition).
/// </summary>
public static class WhatsAppApi
{
    public const string SurfacePath = "/api/whatsapp";
    public const string AuthenticationScheme = "PegasusWhatsAppBridge";
    public const string EndpointPolicy = "WhatsAppBridgeEndpoint";
    public const string RateLimitPolicy = "WhatsAppBridge";
    public const string Realm = "pegasus-whatsapp-bridge";
    public const int RequestsPerCallerPerMinute = 120;

    public const long IngestRequestLimitBytes = 4L * 1024 * 1024;
    public const long HeartbeatRequestLimitBytes = 64L * 1024;

    public const string FileHashHeader = "X-WhatsApp-FileHash";
    public const string ContentSha256Header = "X-Content-Sha256";
}
