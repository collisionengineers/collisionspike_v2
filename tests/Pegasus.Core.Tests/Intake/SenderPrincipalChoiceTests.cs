using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The Principal named for a sender the directory ties to several must be one
/// of them; Accident Specialists' own Principal needs a "private report" in the
/// e-mail's fresh text, and Claim Specialists' mail never makes its Case.
/// </summary>
public sealed class SenderPrincipalChoiceTests
{
    private static readonly string[] Firm = ["ACSP", "RJS"];
    private static readonly string[] ClaimSpecialists = ["CS", "RJS", "SWAN"];

    [Theory]
    [InlineData("the other Principal needs no marker", "RJS", "Please see the attached.", SenderPrincipalChoiceOutcome.Accepted)]
    [InlineData("a code outside the set", "QDOS", "A private report please.", SenderPrincipalChoiceOutcome.NotOneOfTheSendersPrincipals)]
    [InlineData("the set is matched without case", "rjs", "Please see the attached.", SenderPrincipalChoiceOutcome.Accepted)]
    [InlineData("the words in the body", "ACSP", "Please can you do a private report for this client.", SenderPrincipalChoiceOutcome.Accepted)]
    [InlineData("case and spacing of the words", "ACSP", "PRIVATE   Report required", SenderPrincipalChoiceOutcome.Accepted)]
    [InlineData("the words in the plural", "acsp", "Two private reports, please.", SenderPrincipalChoiceOutcome.Accepted)]
    [InlineData("an engineers report is not private", "ACSP", "Please do an engineers report for this client.", SenderPrincipalChoiceOutcome.MarkerMissing)]
    [InlineData("no body", "ACSP", null, SenderPrincipalChoiceOutcome.MarkerMissing)]
    [InlineData("a word that only contains it", "ACSP", "A deprivate reporting line.", SenderPrincipalChoiceOutcome.MarkerMissing)]
    public void APrincipalIsCheckedAgainstTheSendersSetAndItsMarker(
        string row, string principal, string? body, SenderPrincipalChoiceOutcome expected)
    {
        Assert.NotEmpty(row);

        Assert.Equal(expected, SenderPrincipalChoice.Check(Firm, principal, body));
    }

    [Fact]
    public void ClaimSpecialistsMailNeverMakesItsCase()
    {
        Assert.Equal(
            SenderPrincipalChoiceOutcome.NeverByEmail,
            SenderPrincipalChoice.Check(ClaimSpecialists, "CS", "A private report, please."));
        Assert.Equal(
            SenderPrincipalChoiceOutcome.Accepted,
            SenderPrincipalChoice.Check(ClaimSpecialists, "SWAN", "Instruction attached."));
    }
}
