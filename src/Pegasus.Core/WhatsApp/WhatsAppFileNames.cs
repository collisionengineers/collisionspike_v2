namespace Pegasus.Core.WhatsApp;

/// <summary>Which file name WhatsApp gave a file Pegasus keeps may be kept as it is.</summary>
public static class WhatsAppFileNames
{
    /// <summary>The longest name the document store keeps.</summary>
    public const int MaximumLength = 255;

    /// <summary>
    /// The name, trimmed, when the document store would accept it: not empty,
    /// at most <see cref="MaximumLength"/> characters, no control character,
    /// not a path and not a dot. Null when it would not, so the caller names
    /// the file from when its message was sent.
    /// </summary>
    public static string? Usable(string? given)
    {
        var name = given?.Trim();
        return !string.IsNullOrWhiteSpace(name)
            && name.Length <= MaximumLength
            && name is not ("." or "..")
            && !name.Any(char.IsControl)
            && !name.Contains('/', StringComparison.Ordinal)
            && !name.Contains('\\', StringComparison.Ordinal)
                ? name
                : null;
    }
}
