namespace Pegasus.Web.WhatsApp;

/// <summary>
/// Whether this deployment takes WhatsApp from the office PC's reader. The
/// bearer token the reader presents is the switch: with no
/// <c>WhatsApp:BridgeToken</c> configured the reader's endpoints answer 404,
/// no WhatsApp row appears in Service health and the retention setting is
/// not shown.
/// </summary>
public sealed class WhatsAppBridgeSettings(string? bridgeToken)
{
    public const string BridgeTokenKey = "WhatsApp:BridgeToken";

    public bool IsConfigured { get; } = !string.IsNullOrWhiteSpace(bridgeToken);

    /// <summary>The configured token, or null when WhatsApp is not configured.</summary>
    internal string? BridgeToken { get; } = string.IsNullOrWhiteSpace(bridgeToken) ? null : bridgeToken.Trim();
}
