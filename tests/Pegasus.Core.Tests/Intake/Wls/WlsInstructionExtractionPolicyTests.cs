using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Wls;

/// <summary>
/// Woodlands Solicitors' instruction letter as the PDF reader returns it: a
/// reference line above the address block, a "Re: Our Client:" block of
/// labelled lines and a "Yours faithfully" closing. Every value is invented.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class WlsInstructionExtractionPolicyTests
{
    private static readonly DateTimeOffset ReadAt = new(2031, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private const string LetterLabel = "wls.msg, attachment 2: 01 Instruction Letter.pdf, page 1";

    private static readonly string[] ExtractedFieldNames =
        ["Claimant name", "Claim reference", "Vehicle registration", "Incident date", "Claimant address"];

    [Theory]
    [InlineData("AB.10001.EXAMPLE", "Mr Ainsley Example", "1 Test Road  Testtown  TT1 1AA", "AB12 CDE", "03-Nov-2031", "AB12CDE", "2031-11-03")]
    [InlineData("AB.10002.SAMPLE", "Mrs Bea Sample", "2 Sample Lane  Exampleton  EX2 2BB", "CD34 EFG", "19-Nov-2031", "CD34EFG", "2031-11-19")]
    [InlineData("AB.10003.TRIAL", "Miss Cy Trial", "3 Trial Way  Trialford  TR3 3CC", "EF56 GHJ", "23-Sep-2031", "EF56GHJ", "2031-09-23")]
    public void EachLetterSelectsWlsAndExtractsEveryField(
        string reference,
        string client,
        string address,
        string vehicleRegistration,
        string accidentDate,
        string registration,
        string incidentDate)
    {
        var (_, result) = SelectAndExtract(Read(Letter(reference, client, address, vehicleRegistration, accidentDate)));
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Empty(result.MissingFields);
        Assert.Equal(
            ExtractedFieldNames.Order(StringComparer.Ordinal),
            result.Fields.Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.All(result.Fields, field => Assert.False(field.HasConflict));
        Assert.Equal(reference, Value(result, "Claim reference"));
        Assert.Equal(client, Value(result, "Claimant name"));
        Assert.Equal(address.Replace("  ", " ", StringComparison.Ordinal), Value(result, "Claimant address"));

        Assert.Equal("WLS", draft.SuggestedPrincipalCode);
        Assert.Equal(client, draft.ClaimantName);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(registration, draft.VehicleRegistration);
        Assert.Equal(DateOnly.ParseExact(incidentDate, "yyyy-MM-dd", CultureInfo.InvariantCulture), draft.DateOfIncident);
        Assert.Equal(address.Replace("  ", " ", StringComparison.Ordinal), draft.ClaimantAddress);
        Assert.Null(draft.InspectionAddress);
        Assert.Null(draft.VehicleMake);
        Assert.Null(draft.VehicleModel);
    }

    [Theory]
    [InlineData("Woodlands Solicitors")]
    [InlineData("Our Client:")]
    [InlineData("Vehicle Registration:")]
    [InlineData("Date of Accident:")]
    public void ALetterMissingARequiredSignalIsNotSelected(string signal)
    {
        // Signals match case-insensitively, so every printed line carrying the
        // signal goes.
        var letter = string.Join('\n', SampleLetter()
            .Split('\n')
            .Where(line => !line.Contains(signal, StringComparison.OrdinalIgnoreCase)));

        var selection = SelectPolicy(Read(letter));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "WLS");
    }

    [Theory]
    [InlineData("Connexus Vehicle Assessors")]
    [InlineData("Exclusive Vehicle Assessors")]
    public void ANegativeSignalRefusesTheLetter(string firm)
    {
        var selection = SelectPolicy(Read($"{SampleLetter()}\n{firm}"));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "WLS");
    }

    [Fact]
    public void AReferenceBelowTheClientBlockIsNotRead()
    {
        // The reference is the one printed above the block; a later "Our Ref:"
        // line (a footer, a quoted letter) must not become a second value.
        var (_, result) = SelectAndExtract(Read(SampleLetter() + "\nOur Ref: ZZ.99999.OTHER"));

        Assert.Equal("AB.10001.EXAMPLE", Value(result, "Claim reference"));
        Assert.False(Field(result, "Claim reference").HasConflict);
    }

    [Fact]
    public void ExtractionRefusesAnotherPrincipalAndIncompleteContent()
    {
        var policy = new WlsInstructionExtractionPolicy();
        var letter = SampleLetter();

        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.DocumentContent, LetterLabel, letter)], [], [], false),
            ReadAt,
            new("PCH", WlsInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.DocumentContent, LetterLabel, letter)], [], [], RequiresOcr: false, IsIncomplete: true),
            ReadAt,
            new("WLS", WlsInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
    }

    [Fact]
    public void TheArrangeAnInspectionSentenceClassifiesANewInspectionInstruction()
    {
        var read = Read(SampleLetter());
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("WLS").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);
    }

    [Fact]
    public void AnAcceptedWlsSenderTakesTheRoute()
    {
        var route = new PrincipalMailRoutePolicy().Evaluate(new(IntakeSourceReadStatus.Readable, [],
            [new(IntakeEvidenceSource.Sender, "handler@woodlands-solicitors.com")], [], RequiresOcr: false));

        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("WLS", route.SelectedRoute?.PrincipalCode);
        Assert.Equal(MailRouteKind.DirectPrincipal, route.SelectedRoute?.Kind);
    }

    private static string SampleLetter() => Letter(
        "AB.10001.EXAMPLE", "Mr Ainsley Example", "1 Test Road  Testtown  TT1 1AA", "AB12 CDE", "03-Nov-2031");

    private static string Letter(string reference, string client, string address, string registration, string accidentDate)
    {
        string[] lines =
        [
            "Date: 09 November 2031 ",
            $"Our Ref: {reference} ",
            "Collision Engineers ",
            "1 Example Street",
            "Exampletown",
            "EX1 1AA   ",
            "Dear Sirs, ",
            $"Re: Our Client: {client} ",
            $"Client Address: {address} ",
            $"Vehicle Registration: {registration} ",
            $"Date of Accident: {accidentDate} ",
            "We act on behalf of my above-named client in the recovery of damages resulting from a Road Traffic",
            "Accident which occurred on the above date. ",
            "Please arrange an inspection of our client’s vehicle as soon as possible and provide a report detailing the",
            "damage sustained, costs of repair or cost of replacement if beyond repair. ",
            "Yours faithfully ",
            "Woodlands Solicitors"
        ];
        return string.Join('\n', lines);
    }

    private static IntakeSourceReadResult Read(string letter) => new(
        IntakeSourceReadStatus.Readable,
        [
            new(IntakeEvidenceSource.EmailBody, "wls.msg, message body", "Good Afternoon,\n\nPlease find attached new instructions for a desktop report.\n\nKind Regards\n\nA Handler\n\nWoodlands Solicitors"),
            new(IntakeEvidenceSource.DocumentContent, LetterLabel, letter)
        ],
        [
            new(IntakeEvidenceSource.Sender, "handler@woodlands-solicitors.com"),
            new(IntakeEvidenceSource.Subject, "Mr Ainsley Example - Our Ref: AB.10001.EXAMPLE")
        ],
        [],
        RequiresOcr: false);

    private static InstructionPolicySelection SelectPolicy(IntakeSourceReadResult read)
    {
        var policies = typeof(IInstructionExtractionPolicy).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IInstructionExtractionPolicy).IsAssignableFrom(type))
            .Select(type => (IInstructionExtractionPolicy)Activator.CreateInstance(type)!)
            .ToArray();
        return new InstructionExtractionPolicySelector(policies).Select(read, InstructionDocumentSignature.InstructionRole);
    }

    private static (InstructionPolicySelection Selection, InstructionExtractionResult Result) SelectAndExtract(IntakeSourceReadResult read)
    {
        var selection = SelectPolicy(read);
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("WLS", selection.Policy!.PrincipalCode);
        Assert.Equal(LetterLabel, Assert.Single(selection.InstructionContent).SourceLabel);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent }, ReadAt,
            new("WLS", WlsInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (selection, result);
    }

    private static InstructionReviewField Field(InstructionExtractionResult result, string name) =>
        Assert.Single(result.Fields, field => field.Name == name);

    private static string? Value(InstructionExtractionResult result, string name) => Field(result, name).SuggestedValue;
}
