using System.Text.RegularExpressions;
using Pegasus.Core.Cases;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Intake;

/// <summary>
/// The vehicle registrations a message names in its free text (a subject
/// now, a chat message later), returned in <see cref="CaseRegistration.Normalize"/>
/// form. A registration is a current (two letters, two digits, three
/// letters), prefix (a letter, one to three digits, three letters) or suffix
/// (three letters, one to three digits, a letter) UK shape, written whole or
/// with one hyphen between its two parts; a current shape may also be written
/// with one space between them. A space is not read inside a prefix or suffix
/// shape: in free text it matches vehicle models and ordinary words
/// ("BMW 320D", "for 9k", "Ref 45A") far more often than a plate. Dateless
/// shapes (one to four digits and letters) are not read either, where a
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
            // The two halves of a spaced current registration (AB12 CDE) are
            // two runs with exactly one space between them.
            if (index + 1 < runs.Count
                && runs[index + 1].Index == run.Index + run.Length + 1
                && text[run.Index + run.Length] == ' '
                && CurrentFirstHalfRegex().IsMatch(run.Value)
                && CurrentSecondHalfRegex().IsMatch(runs[index + 1].Value)
                && Registration(run.Value + runs[index + 1].Value, claims) is { } spaced)
            {
                Add(spaced);
                index++;
                continue;
            }

            if (WholeRegex().IsMatch(run.Value)
                && Registration(run.Value, claims) is { } whole)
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
        if (CaseRegistration.Normalize(run) is not { } normalized
            || claims.Contains(normalized)
            || !UkRegistrationShapes.IsDatedShape(normalized))
        {
            return null;
        }

        return normalized;
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9/\-])[A-Za-z0-9/\-]+(?![A-Za-z0-9/\-])", RegexOptions.CultureInvariant)]
    private static partial Regex RunRegex();

    [GeneratedRegex(@"^(?:[A-Za-z]{2}[0-9]{2}-?[A-Za-z]{3}|[A-Za-z][0-9]{1,3}-?[A-Za-z]{3}|[A-Za-z]{3}-?[0-9]{1,3}[A-Za-z])$", RegexOptions.CultureInvariant)]
    private static partial Regex WholeRegex();

    [GeneratedRegex(@"^[A-Za-z]{2}[0-9]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex CurrentFirstHalfRegex();

    [GeneratedRegex(@"^[A-Za-z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex CurrentSecondHalfRegex();
}
