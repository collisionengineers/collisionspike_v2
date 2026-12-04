namespace Pegasus.Core.Cases;

/// <summary>
/// The third party insurers a Case records (operator, 4 December 2026). Intake
/// fills <see cref="CaseDataFieldNames.ThirdPartyInsurer"/> from an instruction
/// and only with one of these names; an insurer not listed, or none, leaves it
/// empty. Staff neither type nor change it, and nothing else reads it.
/// </summary>
public static class ThirdPartyInsurers
{
    public const string Hastings = "Hastings";

    /// <summary>Every name the field can hold.</summary>
    public static IReadOnlyList<string> Recognised { get; } = [Hastings];

    /// <summary>The names instructions print, each with the insurer it stands for.</summary>
    private static readonly Dictionary<string, string> ByPrintedName =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // As QDOS instructions print it.
            ["Hastings Direct"] = Hastings
        };

    /// <summary>
    /// The insurer <paramref name="printed"/> names, or null. The whole value
    /// must be a known name: a longer one that only contains it is not.
    /// </summary>
    public static string? Recognise(string? printed) => printed is null
        ? null
        : ByPrintedName.GetValueOrDefault(
            string.Join(' ', printed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
}
