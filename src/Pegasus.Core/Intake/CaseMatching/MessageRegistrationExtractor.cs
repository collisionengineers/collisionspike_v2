using System.Text.RegularExpressions;
using Pegasus.Core.Cases;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Intake;

/// <summary>
/// The vehicle registrations a message names in its free text (a subject
/// now, a chat message later). A registration is a current, prefix or suffix
/// UK shape, written whole or with one space or hyphen inside it, and is
/// returned in <see cref="CaseRegistration.Normalize"/> form. Dateless shapes
/// (one to four digits and letters) are not read from free text, where a
/// reference or a house number is far more likely than a plate.
/// </summary>
/// <remarks>
/// A run of letters, digits, hyphens and oblique strokes is read as the claim
/// reference grammar reads it (<see cref="MailClaimReferenceTokens"/>), so a
/// registration inside a longer run, or beside an oblique stroke, is part of a
/// reference and not a plate. A token that is one of the claim references the
/// caller passes is a claim reference even when it is shaped like a plate.
/// </remarks>
public static partial class MessageRegistrationExtractor
{
    public const int MaximumRegistrations = 10;

    public static IReadOnlyList<string> Extract(
        string? text,
        IEnumerable<string>? claimReferences = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var claims = (claimReferences ?? [])
            .Select(CaseRegistration.Normalize)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var runs = RunRegex().Matches(text);
        var found = new List<string>();
        for (var index = 0; index < runs.Count && found.Count < MaximumRegistrations; index++)
        {
            var run = runs[index];
            // The two halves of a spaced registration (AB12 CDE) are two runs
            // with exactly one space between them.
            if (index + 1 < runs.Count
                && runs[index + 1].Index == run.Index + run.Length + 1
                && text[run.Index + run.Length] == ' '
                && Registration(run.Value + runs[index + 1].Value, claims) is { } spaced)
            {
                Add(spaced);
                index++;
                continue;
            }

            if (Registration(run.Value, claims) is { } whole)
            {
                Add(whole);
            }
        }

        return found;

        void Add(string registration)
        {
            if (!found.Contains(registration))
            {
                found.Add(registration);
            }
        }
    }

    private static string? Registration(string run, HashSet<string> claims)
    {
        if (run.Contains('/', StringComparison.Ordinal)
            || CaseRegistration.Normalize(run) is not { } normalized
            || claims.Contains(normalized)
            || !UkRegistrationShapes.IsDatedShape(normalized))
        {
            return null;
        }

        return normalized;
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9/\-])[A-Za-z0-9/\-]+(?![A-Za-z0-9/\-])", RegexOptions.CultureInvariant)]
    private static partial Regex RunRegex();
}
