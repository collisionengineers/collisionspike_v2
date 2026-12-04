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
}
