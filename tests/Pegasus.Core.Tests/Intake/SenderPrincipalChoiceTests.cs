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

/// <summary>
/// A route is a staff forward when its effective sender is none of its
/// transport senders; the marker is then read from the forwarded original's
/// own text, below its header block and above anything older.
/// </summary>
public sealed class StaffForwardMarkerTests
{
    private static MailRouteEvaluationResult Route(string transport, string effective) => new(
        MailRouteDisposition.NoMatch,
        null,
        [],
        "Test route.",
        "test-route",
        1,
        [new(transport, "outer message")],
        [],
        new(effective, "forwarded message"));

    [Fact]
    public void ARouteIsAStaffForwardOnlyWhenTheEffectiveSenderIsNoTransportSender()
    {
        Assert.True(IntakeSearchProjection.IsStaffForward(Route("desk@collisionengineers.co.uk", "fee@firm.example")));
        Assert.False(IntakeSearchProjection.IsStaffForward(Route("fee@firm.example", "FEE@firm.example")));
        Assert.False(IntakeSearchProjection.IsStaffForward(null));
    }

    [Fact]
    public void AForwardsHeaderAndOlderHistoryNeverCarryTheMarker()
    {
        const string stored =
            "From: fee@firm.example\nSent: 1 December 2026 10:00\nTo: desk@collisionengineers.co.uk\nSubject: Private Report\n\n"
            + "Please inspect the vehicle.\n\n"
            + "From: someone@elsewhere.example\nSent: 30 November 2026 09:00\nTo: fee@firm.example\nSubject: Earlier\n\nWe once asked for a private report.";

        var fresh = StaffForwardBodyCleaner.FreshBody(stored, isStaffForward: true);

        Assert.Equal(
            SenderPrincipalChoiceOutcome.MarkerMissing,
            SenderPrincipalChoice.Check(["ACSP", "RJS"], "ACSP", fresh));
        Assert.Contains("Please inspect the vehicle.", fresh, StringComparison.Ordinal);
    }

    [Fact]
    public void AForwardedOriginalThatAsksForTheReportCarriesTheMarker()
    {
        const string stored =
            "From: fee@firm.example\nSent: 1 December 2026 10:00\nTo: desk@collisionengineers.co.uk\nSubject: New job\n\n"
            + "Please do a private report on the vehicle.";

        var fresh = StaffForwardBodyCleaner.FreshBody(stored, isStaffForward: true);

        Assert.Equal(
            SenderPrincipalChoiceOutcome.Accepted,
            SenderPrincipalChoice.Check(["ACSP", "RJS"], "ACSP", fresh));
    }
}
