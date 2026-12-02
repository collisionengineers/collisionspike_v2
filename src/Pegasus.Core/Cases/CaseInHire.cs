namespace Pegasus.Core.Cases;

/// <summary>
/// Whether the claimant's vehicle is in hire, as a Case holds and a sending
/// rule reads it. Staff set it on the Case (Yes or No); a Case where it was
/// never set has not been told, and a rule's "Not told" is that Case. The
/// values are stored by name wherever a rule holds them.
/// </summary>
public static class CaseInHire
{
    public const string Yes = "Yes";
    public const string No = "No";
    public const string NotTold = "NotTold";

    /// <summary>Every value, in the order the rule builder offers them.</summary>
    public static IReadOnlyList<string> Values { get; } = [Yes, No, NotTold];

    /// <summary>The value a Case's stored fact stands for: unset is not told.</summary>
    public static string Of(bool? inHire) => inHire switch
    {
        true => Yes,
        false => No,
        null => NotTold
    };
}
