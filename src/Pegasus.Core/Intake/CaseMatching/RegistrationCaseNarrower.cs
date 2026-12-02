namespace Pegasus.Core.Intake;

/// <summary>
/// Narrows the Cases that carry one registration by the incident date a
/// message states. The date only excludes: with several Cases, those with a
/// different (or no) date drop; a message with no date, or one Case, narrows
/// nothing.
/// </summary>
public static class RegistrationCaseNarrower
{
    /// <summary>
    /// The Cases left after the date narrowing, one entry per Case. A date
    /// that matches none of several candidates leaves none.
    /// </summary>
    public static IReadOnlyList<Guid> Narrow(
        IEnumerable<MailAssociationRegistrationCandidate> candidates,
        DateOnly? incidentDate)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var distinct = candidates
            .GroupBy(candidate => candidate.CaseId)
            .Select(group => group.First())
            .ToArray();
        if (distinct.Length > 1 && incidentDate is { } date)
        {
            distinct = distinct.Where(candidate => candidate.IncidentDate == date).ToArray();
        }

        return distinct.Select(candidate => candidate.CaseId).ToArray();
    }

    /// <summary>The one Case the registration names after narrowing, else null.</summary>
    public static Guid? OnlyCase(
        IEnumerable<MailAssociationRegistrationCandidate> candidates,
        DateOnly? incidentDate) =>
        Narrow(candidates, incidentDate) is [var only] ? only : null;
}
