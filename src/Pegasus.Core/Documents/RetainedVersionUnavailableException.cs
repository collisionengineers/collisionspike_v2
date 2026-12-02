using System.Globalization;

namespace Pegasus.Core.Documents;

/// <summary>
/// The file is in Box, but Box no longer holds this version of it. Its message
/// is the sentence staff read. It is a <see cref="FileNotFoundException"/>, so
/// a reader that treats every missing file alike still does.
/// </summary>
public sealed class RetainedVersionUnavailableException(int version, Exception? innerException = null)
    : FileNotFoundException(Sentence(version), innerException)
{
    /// <summary>The version's place among the versions Pegasus filed into the Box file, from 1.</summary>
    public int Version { get; } = version;

    /// <summary>The refusal of opening, sending or exporting the version.</summary>
    public static string Sentence(int version) => string.Create(
        CultureInfo.InvariantCulture,
        $"This generation can no longer be opened: Box no longer holds version {version} of this file.");
}
