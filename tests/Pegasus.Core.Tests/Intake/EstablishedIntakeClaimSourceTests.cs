using Pegasus.Core.Cases;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// R1014, R1017: a new Case takes the Claim Source its instruction names, when
/// that name is an active Claim Source's; otherwise the one linked Claim
/// Source its intermediary sender matches; otherwise (R1264) the one linked
/// Claim Source its text names; otherwise none. Names are compared ignoring
/// punctuation, "&amp;"/"and" and Ltd/Limited (R1370). Synthetic names and
/// addresses only.
/// </summary>
public sealed class EstablishedIntakeClaimSourceTests
{
    private static readonly ContactChoice Named = Source("Fleet Route Solutions", null);
    private static readonly ContactChoice Sender = Source("Claims Route", "desk@claims-route.example", "PCH", "QDOS");
    private static readonly ContactChoice Unlinked = Source("Other Route", "desk@other-route.example");
    private static readonly ContactChoice CarClaims = Source("CarClaims", null, "AX", "PCH");
    private static readonly ContactChoice HireRoute = Source("Hire Route Partners", null, "AX");
    private static readonly ContactChoice BridgeClaims = Source("Bridge Claims", null, "QDOS");
    private static readonly ContactChoice Bodyshop = Source("M A Bodyshop", null, "OAK");
    private static readonly ContactChoice Recovery = Source("RTA Recovery & Storage", null, "OAK");
    private static readonly ContactChoice Sons = Source("Smith and Sons Limited", null, "OAK");

    [Theory]
    [InlineData(EstablishedIntakeClaimSource.IntroducerField, "Fleet Route Solutions")]
    [InlineData(EstablishedIntakeClaimSource.IntroducerField, "FLEET ROUTE SOLUTIONS")]
    [InlineData(EstablishedIntakeClaimSource.ClaimSourceField, "  fleet route solutions ")]
    public void TheInstructionsNamedClaimSourceIsTaken(string fieldName, string printed)
    {
        var field = Field(fieldName, printed);

        var established = EstablishedIntakeClaimSource.For([field], null, null, [Named, Sender, Unlinked]);

        Assert.NotNull(established);
        Assert.Same(Named, established.ClaimSource);
        Assert.Equal(IntakeClaimSourceOrigin.Instruction, established.Origin);
        Assert.Same(field, established.Field);
    }

    [Fact]
    public void TheInstructionComesBeforeTheSender()
    {
        var established = EstablishedIntakeClaimSource.For(
            [Field(EstablishedIntakeClaimSource.IntroducerField, "Fleet Route Solutions")],
            "PCH",
            "reports@claims-route.example",
            [Named, Sender]);

        Assert.Same(Named, established?.ClaimSource);
    }

    [Fact]
    public void ANameThatIsNoClaimSourceFallsToTheSender()
    {
        var established = EstablishedIntakeClaimSource.For(
            [Field(EstablishedIntakeClaimSource.ClaimSourceField, "A firm the directory does not hold")],
            "PCH",
            "reports@claims-route.example",
            [Named, Sender]);

        Assert.NotNull(established);
        Assert.Same(Sender, established.ClaimSource);
        Assert.Equal(IntakeClaimSourceOrigin.Sender, established.Origin);
        Assert.Null(established.Field);
    }

    [Fact]
    public void ANameThatIsNoClaimSourceAndNoIntermediaryEstablishNothing()
    {
        var fields = new[] { Field(EstablishedIntakeClaimSource.ClaimSourceField, "A firm the directory does not hold") };

        Assert.True(EstablishedIntakeClaimSource.HasEvidence(fields, null));
        Assert.Null(EstablishedIntakeClaimSource.For(fields, null, "reports@claims-route.example", [Named, Sender]));
    }

    [Fact]
    public void AConflictedFieldNamesNothing()
    {
        var conflicted = new InstructionReviewField(
            EstablishedIntakeClaimSource.IntroducerField, "Fleet Route Solutions", [], false, HasConflict: true);

        Assert.Null(EstablishedIntakeClaimSource.NamedIn([conflicted]));
        Assert.False(EstablishedIntakeClaimSource.HasEvidence([conflicted], null));
    }

    [Fact]
    public void TwoFieldsNamingDifferentClaimSourcesNameNothing()
    {
        var fields = new[]
        {
            Field(EstablishedIntakeClaimSource.ClaimSourceField, "Fleet Route Solutions"),
            Field(EstablishedIntakeClaimSource.IntroducerField, "Claims Route")
        };

        Assert.Null(EstablishedIntakeClaimSource.NamedIn(fields));
        Assert.Null(EstablishedIntakeClaimSource.For(fields, null, null, [Named, Sender]));
    }

    [Fact]
    public void AnotherFieldIsNotAClaimSource()
    {
        var fields = new[] { Field("Hire company", "Fleet Route Solutions"), Field("Source", "Fleet Route Solutions") };

        Assert.False(EstablishedIntakeClaimSource.HasEvidence(fields, null));
        Assert.Null(EstablishedIntakeClaimSource.For(fields, null, null, [Named]));
    }

    [Theory]
    [InlineData("exact-domain", "PCH", "reports@claims-route.example", true)]
    [InlineData("upper-case-sender", "QDOS", "REPORTS@CLAIMS-ROUTE.EXAMPLE", true)]
    [InlineData("another-principal", "QCL", "reports@claims-route.example", false)]
    [InlineData("subdomain", "PCH", "reports@mail.claims-route.example", false)]
    [InlineData("unlinked-claim-source", "PCH", "reports@other-route.example", false)]
    [InlineData("malformed-sender", "PCH", "claims-route.example", false)]
    public void AnIntermediarySenderGivesItsLinkedClaimSource(
        string row, string principalCode, string sender, bool expected)
    {
        Assert.NotEmpty(row);

        var established = EstablishedIntakeClaimSource.For([], principalCode, sender, [Named, Sender, Unlinked]);

        Assert.Equal(expected, established is not null);
        if (expected)
        {
            Assert.Same(Sender, established!.ClaimSource);
        }
    }

    [Fact]
    public void ADirectRouteGivesNoClaimSource()
    {
        Assert.False(EstablishedIntakeClaimSource.HasEvidence([], null));
        Assert.Null(EstablishedIntakeClaimSource.For([], null, "reports@claims-route.example", [Sender]));
    }

    [Fact]
    public void TwoLinkedClaimSourcesOnTheSendersDomainGiveNone()
    {
        var second = Source("Claims Route North", "north@claims-route.example", "PCH");

        Assert.Null(EstablishedIntakeClaimSource.For([], "PCH", "reports@claims-route.example", [Sender, second]));
    }

    [Fact]
    public void ASharedMailDomainMatchesOnlyTheClaimSourcesMailbox()
    {
        var mailbox = Source("Mailbox Route", "claims.route@gmail.com", "YML");

        Assert.Same(
            mailbox,
            EstablishedIntakeClaimSource.For([], "YML", "Claims.Route@GMAIL.com", [mailbox])?.ClaimSource);
        Assert.Null(EstablishedIntakeClaimSource.For([], "YML", "someone.else@gmail.com", [mailbox]));
    }

    /// <summary>
    /// R1264: otherwise the one active Claim Source linked to the Case's
    /// Principal that the instruction's text names, capitals and spaces
    /// ignored.
    /// </summary>
    [Theory]
    [InlineData("exact", "Our client was introduced by CarClaims.")]
    [InlineData("spaced", "Our client was introduced by Car Claims.")]
    [InlineData("capitals", "OUR CLIENT WAS INTRODUCED BY car claims")]
    public void TheOneLinkedClaimSourceTheTextNamesIsTaken(string row, string text)
    {
        Assert.NotEmpty(row);

        var established = EstablishedIntakeClaimSource.For(
            [], null, null, [Named, CarClaims, HireRoute, BridgeClaims], "AX", text);

        Assert.NotNull(established);
        Assert.Same(CarClaims, established.ClaimSource);
        Assert.Equal(IntakeClaimSourceOrigin.InstructionText, established.Origin);
        Assert.Null(established.Field);
    }

    [Fact]
    public void TwoLinkedClaimSourcesTheTextNamesGiveNone()
    {
        Assert.Null(EstablishedIntakeClaimSource.For(
            [], null, null, [CarClaims, HireRoute], "AX", "Introduced by CarClaims for Hire Route Partners."));
    }

    [Fact]
    public void AClaimSourceTheTextNamesThatIsNotLinkedToThePrincipalGivesNone()
    {
        Assert.Null(EstablishedIntakeClaimSource.For(
            [], null, null, [CarClaims, BridgeClaims], "AX", "Introduced by Bridge Claims."));
        Assert.Null(EstablishedIntakeClaimSource.For(
            [], null, null, [Named, CarClaims], "AX", "Introduced by Fleet Route Solutions."));
    }

    [Fact]
    public void TheInstructionsNamedClaimSourceComesBeforeTheText()
    {
        var field = Field(EstablishedIntakeClaimSource.IntroducerField, "Fleet Route Solutions");

        var established = EstablishedIntakeClaimSource.For(
            [field], null, null, [Named, CarClaims], "AX", "Introduced by CarClaims.");

        Assert.Same(Named, established?.ClaimSource);
        Assert.Equal(IntakeClaimSourceOrigin.Instruction, established?.Origin);
    }

    [Fact]
    public void TheSenderComesBeforeTheText()
    {
        var established = EstablishedIntakeClaimSource.For(
            [], "PCH", "reports@claims-route.example", [Sender, CarClaims], "PCH", "Introduced by CarClaims.");

        Assert.Same(Sender, established?.ClaimSource);
        Assert.Equal(IntakeClaimSourceOrigin.Sender, established?.Origin);
    }

    [Fact]
    public void NoTextGivesNone()
    {
        Assert.False(EstablishedIntakeClaimSource.HasEvidence([], null, null));
        Assert.False(EstablishedIntakeClaimSource.HasEvidence([], null, "  "));
        Assert.True(EstablishedIntakeClaimSource.HasEvidence([], null, "Introduced by CarClaims."));
        Assert.Null(EstablishedIntakeClaimSource.For([], null, null, [CarClaims], "AX", null));
        Assert.Null(EstablishedIntakeClaimSource.For([], null, null, [CarClaims], "AX", "  "));
        Assert.Null(EstablishedIntakeClaimSource.For([], null, null, [CarClaims], null, "Introduced by CarClaims."));
    }

    /// <summary>
    /// R1370: the Claim Source fill compares names ignoring capitals, spaces,
    /// punctuation, "&amp;"/"and" and the words Ltd and Limited.
    /// </summary>
    [Theory]
    [InlineData("initials-with-stops", "M.a Bodyshop Ltd", "M A Bodyshop")]
    [InlineData("initials-run-together", "MA BODYSHOP LIMITED", "M A Bodyshop")]
    [InlineData("and-for-ampersand", "R.t.a Recovery And Storage Ltd", "RTA Recovery & Storage")]
    [InlineData("ampersand-for-and", "Smith & Sons", "Smith and Sons Limited")]
    public void TheInstructionsNamedClaimSourceIsTakenIgnoringPunctuationAndAndLimited(
        string row, string printed, string expected)
    {
        Assert.NotEmpty(row);
        var field = Field(EstablishedIntakeClaimSource.IntroducerField, printed);

        var established = EstablishedIntakeClaimSource.For([field], null, null, [Named, Bodyshop, Recovery, Sons]);

        Assert.NotNull(established);
        Assert.Equal(expected, established.ClaimSource.Name);
        Assert.Equal(IntakeClaimSourceOrigin.Instruction, established.Origin);
        Assert.Same(field, established.Field);
    }

    [Theory]
    [InlineData("other-words", "M A Bodyshops", "M A Bodyshop")]
    [InlineData("and-is-a-word", "Smith Sons", "Smith and Sons")]
    [InlineData("limited-inside-a-word", "Unlimited Motors", "Un Motors")]
    public void OnlyPunctuationAndAndLimitedAreIgnored(string row, string printed, string name)
    {
        Assert.NotEmpty(row);

        Assert.NotEqual(NamedInText.NameKey(name), NamedInText.NameKey(printed));
        Assert.Null(EstablishedIntakeClaimSource.For(
            [Field(EstablishedIntakeClaimSource.IntroducerField, printed)], null, null, [Source(name, null)]));
    }

    [Fact]
    public void TwoClaimSourcesOfTheSameNameIgnoringPunctuationGiveNone()
    {
        var twin = Source("M.A. Bodyshop Ltd", null, "OAK");

        Assert.Null(EstablishedIntakeClaimSource.For(
            [Field(EstablishedIntakeClaimSource.IntroducerField, "MA Bodyshop")], null, null, [Bodyshop, twin]));
        Assert.Null(EstablishedIntakeClaimSource.For([], null, null, [Bodyshop, twin], "OAK", "Introduced by MA Bodyshop."));
    }

    [Fact]
    public void TwoFieldsNamingOneClaimSourceIgnoringPunctuationNameIt()
    {
        var fields = new[]
        {
            Field(EstablishedIntakeClaimSource.ClaimSourceField, "M A Bodyshop"),
            Field(EstablishedIntakeClaimSource.IntroducerField, "M.a Bodyshop Ltd")
        };

        Assert.Same(Bodyshop, EstablishedIntakeClaimSource.For(fields, null, null, [Bodyshop])?.ClaimSource);
    }

    [Theory]
    [InlineData("initials-with-stops", "The introducer is called M.a Bodyshop Ltd. Please inspect.", "M A Bodyshop")]
    [InlineData("and-for-ampersand", "Introduced by RTA Recovery and Storage Limited", "RTA Recovery & Storage")]
    [InlineData("ampersand-for-and", "Introduced by SMITH & SONS LTD.", "Smith and Sons Limited")]
    public void TheOneLinkedClaimSourceTheTextNamesIsTakenIgnoringPunctuationAndAndLimited(
        string row, string text, string expected)
    {
        Assert.NotEmpty(row);

        var established = EstablishedIntakeClaimSource.For(
            [], null, null, [Named, Bodyshop, Recovery, Sons], "OAK", text);

        Assert.NotNull(established);
        Assert.Equal(expected, established.ClaimSource.Name);
        Assert.Equal(IntakeClaimSourceOrigin.InstructionText, established.Origin);
    }

    private static InstructionReviewField Field(string name, string value) =>
        new(
            name,
            value,
            [new(value, IntakeEvidenceSource.PdfContent, "instruction.pdf")],
            IsDefaulted: false,
            HasConflict: false);

    private static ContactChoice Source(string name, string? email, params string[] linkedPrincipalCodes) =>
        new(
            Guid.NewGuid(),
            name,
            ContactRole.ClaimSource,
            Version: 1,
            Email: email,
            Telephone: null,
            Address: null,
            Postcode: null,
            NotesOnEveryCase: null,
            LinkedPrincipalCodes: linkedPrincipalCodes);
}
