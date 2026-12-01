using Pegasus.Core.Cases;

namespace Pegasus.Core.Intake;

/// <summary>
/// The Repairer a received item establishes for the Case made from it, and
/// the instruction field that named it, its Repairer name or its Introducer
/// (R1370); <paramref name="Field"/> is null when the instruction's text
/// named it instead (R1264).
/// </summary>
public sealed record EstablishedRepairer(ContactChoice Repairer, InstructionReviewField? Field);

/// <summary>
/// The Repairer a received item has established: the one owner of that answer
/// for every route that makes a Case from the item (operator, 12 November
/// 2026; R1025, R1027). It is the rule <see cref="EstablishedIntakeClaimSource"/>
/// applies to an instruction's claim source: the repairer the instruction
/// names is the Case's when that name is an active Repairer's, ignoring
/// capitals. Otherwise the introducer it names (SBL's and OAK's
/// Introducer), when that name is an active Repairer's compared as the Claim
/// Source fill compares names (<see cref="NamedInText.NameKey"/>; operator, 1
/// December 2026; R1370). Otherwise the instruction's text: the one active
/// Repairer linked to the Case's Principal that its subject, body or
/// attachment text names, ignoring capitals and spaces (operator, 25 November
/// 2026; R1264). Two or more matches, or none, establish nothing, and a name
/// that is not a Repairer never becomes one.
/// </summary>
public static class EstablishedIntakeRepairer
{
    /// <summary>
    /// Whether the item carries anything this rule reads, so a caller reads
    /// the Repairers only for an item that could take one.
    /// </summary>
    public static bool HasEvidence(IEnumerable<InstructionReviewField> fields, string? instructionText) =>
        NamedIn(fields) is not null
        || IntroducerIn(fields) is not null
        || !string.IsNullOrWhiteSpace(instructionText);

    /// <summary>
    /// The one repairer the instruction names, or null when it names none,
    /// its field is conflicted, or two fields name different ones.
    /// </summary>
    public static InstructionReviewField? NamedIn(IEnumerable<InstructionReviewField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var named = fields
            .Where(field => field.ToCaseDataFieldName() == CaseDataFieldNames.RepairerName
                && !field.HasConflict
                && !string.IsNullOrWhiteSpace(field.SuggestedValue))
            .ToArray();
        return named.Select(field => field.SuggestedValue!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() == 1
                ? named[0]
                : null;
    }

    /// <param name="fields">The item's instruction review fields.</param>
    /// <param name="activeRepairers">Every active Repairer, with its linked Principals.</param>
    /// <param name="casePrincipalCode">The Principal the Case is made for.</param>
    /// <param name="instructionText">The instruction's subject, body and attachment text, or null.</param>
    public static EstablishedRepairer? For(
        IEnumerable<InstructionReviewField> fields,
        IReadOnlyList<ContactChoice> activeRepairers,
        string? casePrincipalCode = null,
        string? instructionText = null)
    {
        ArgumentNullException.ThrowIfNull(activeRepairers);
        if (NamedIn(fields) is { } field)
        {
            var name = field.SuggestedValue!.Trim();
            var named = activeRepairers
                .Where(repairer => string.Equals(repairer.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToArray();
            if (named.Length == 1)
            {
                return new(named[0], field);
            }
        }

        // An introducer that is a garage held as a Repairer is the Case's
        // Repairer as well (R1370).
        if (IntroducerIn(fields) is { } introducer
            && NamedInText.NameKey(introducer.SuggestedValue!) is { Length: > 0 } introduced)
        {
            var named = activeRepairers
                .Where(repairer => string.Equals(NamedInText.NameKey(repairer.Name), introduced, StringComparison.Ordinal))
                .Take(2)
                .ToArray();
            if (named.Length == 1)
            {
                return new(named[0], introducer);
            }
        }

        return NamedInText.LinkedContact(
                instructionText, casePrincipalCode, activeRepairers, NamedInText.Compact) is { } mentioned
            ? new(mentioned, null)
            : null;
    }

    /// <summary>
    /// The one introducer the instruction names in its
    /// <see cref="EstablishedIntakeClaimSource.IntroducerField"/>, or null when
    /// it names none, its field is conflicted, or two fields name different
    /// ones (R1370).
    /// </summary>
    private static InstructionReviewField? IntroducerIn(IEnumerable<InstructionReviewField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var named = fields
            .Where(field => field.Name == EstablishedIntakeClaimSource.IntroducerField
                && !field.HasConflict
                && !string.IsNullOrWhiteSpace(field.SuggestedValue))
            .ToArray();
        return named.Select(field => NamedInText.NameKey(field.SuggestedValue!))
            .Distinct(StringComparer.Ordinal)
            .Count() == 1
                ? named[0]
                : null;
    }
}
