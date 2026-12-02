using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>What Core decides of a Principal named for a sender the directory ties to several.</summary>
public enum SenderPrincipalChoiceOutcome
{
    /// <summary>The Principal is one of the sender's and nothing in the e-mail rules it out.</summary>
    Accepted,

    /// <summary>The Principal is not one the directory ties the sender to.</summary>
    NotOneOfTheSendersPrincipals,

    /// <summary>The Principal's own work is marked by words the e-mail does not carry.</summary>
    MarkerMissing,

    /// <summary>The Principal's work never arrives by e-mail, so no e-mail makes its Case.</summary>
    NeverByEmail
}

/// <summary>
/// The rule for a sender the Contacts directory ties to more than one
/// Principal, its own and those it is a Claim Source for
/// (<see cref="PrincipalSenderContacts.ChoicesFor"/>): the Principal named for
/// a Case must be one of exactly those, and a firm whose own work has a marker
/// is accepted only when the e-mail's fresh text carries it. Accident
/// Specialists' own work asks for a "private report"; Claim Specialists' work
/// never arrives by e-mail, so none of its mail makes a Claim Specialists
/// Case. The set is the directory's; only these two firms' codes are named
/// here.
/// </summary>
public static partial class SenderPrincipalChoice
{
    /// <summary>Accident Specialists' own Principal.</summary>
    public const string AccidentSpecialistsCode = "ACSP";

    /// <summary>Claim Specialists' own Principal.</summary>
    public const string ClaimSpecialistsCode = "CS";

    /// <param name="choices">The Principals the directory ties the sender to.</param>
    /// <param name="principalCode">The Principal named.</param>
    /// <param name="freshBody">What the e-mail's sender wrote, without the history quoted beneath it; null when it is not known.</param>
    public static SenderPrincipalChoiceOutcome Check(
        IReadOnlyCollection<string> choices,
        string principalCode,
        string? freshBody)
    {
        ArgumentNullException.ThrowIfNull(choices);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalCode);
        if (!choices.Contains(principalCode, StringComparer.OrdinalIgnoreCase))
        {
            return SenderPrincipalChoiceOutcome.NotOneOfTheSendersPrincipals;
        }

        if (string.Equals(principalCode, ClaimSpecialistsCode, StringComparison.OrdinalIgnoreCase))
        {
            return SenderPrincipalChoiceOutcome.NeverByEmail;
        }

        return string.Equals(principalCode, AccidentSpecialistsCode, StringComparison.OrdinalIgnoreCase)
            && (freshBody is null || !PrivateReportRegex().IsMatch(freshBody))
                ? SenderPrincipalChoiceOutcome.MarkerMissing
                : SenderPrincipalChoiceOutcome.Accepted;
    }

    [GeneratedRegex(@"\bprivate\s+reports?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrivateReportRegex();
}

/// <summary>The text of a received e-mail as intake read it, for a rule that asks what the e-mail says.</summary>
public interface IIntakeMailText
{
    /// <summary>
    /// The received item's message body as intake kept it (a staff forward's
    /// original, cleaned), or null when none was kept.
    /// </summary>
    Task<string?> BodyTextAsync(Guid receiptId, CancellationToken cancellationToken);
}
