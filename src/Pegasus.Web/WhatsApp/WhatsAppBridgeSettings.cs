using Pegasus.Core.WhatsApp;

namespace Pegasus.Web.WhatsApp;

/// <summary>
/// Whether this deployment takes WhatsApp from the office PC's reader. The
/// bearer token the reader presents is the switch: with no
/// <c>WhatsApp:BridgeToken</c> configured the reader's endpoints answer 404,
/// no WhatsApp row appears in Service health and the retention setting is
/// not shown.
/// </summary>
public sealed class WhatsAppBridgeSettings(string? bridgeToken, IEnumerable<string?>? ownNumbers = null)
{
    public const string BridgeTokenKey = "WhatsApp:BridgeToken";
    public const string OwnNumbersKey = "WhatsApp:OwnNumbers";

    public bool IsConfigured { get; } = !string.IsNullOrWhiteSpace(bridgeToken);

    /// <summary>The configured token, or null when WhatsApp is not configured.</summary>
    internal string? BridgeToken { get; } = string.IsNullOrWhiteSpace(bridgeToken) ? null : bridgeToken.Trim();

    /// <summary>Collision Engineers' own numbers, which make a message theirs wherever it was sent from.</summary>
    public WhatsAppOwnNumbers OwnNumbers { get; } = new(ownNumbers ?? []);

    /// <summary>
    /// The settings from configuration. Own numbers may be a list
    /// (<c>WhatsApp:OwnNumbers:0</c>, <c>:1</c>) or one value with the
    /// numbers separated by commas or semicolons.
    /// </summary>
    public static WhatsAppBridgeSettings From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var own = configuration.GetSection(OwnNumbersKey);
        return new(
            configuration[BridgeTokenKey],
            own.GetChildren()
                .Select(child => child.Value)
                .Append(own.Value)
                .SelectMany(value => (value ?? string.Empty).Split(',', ';')));
    }
}
