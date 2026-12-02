using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Tp;

/// <summary>
/// Taylor Price Solicitors' "To Engineer with instructions" Word letter as the
/// legacy Word reader returns it, trailing spaces included: Your and Our
/// Reference lines above the salutation, then a labelled block. Every value is
/// invented.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class TpInstructionExtractionPolicyTests
{
    private static readonly DateTimeOffset ReadAt = new(2031, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private const string LetterLabel = "tp.msg, attachment 2: To Engineer with instructions.DOC";

    private static readonly string[] NoEarlierMessage = [];

    private static readonly string[] ExtractedFieldNames =
        ["Claimant name", "Claim reference", "Vehicle registration", "Vehicle make", "Incident date"];

    [Theory]
    [InlineData("100001.001/AB/A Handler", "Example Motors Limited", "17/09/2031", "Range Rover", "AB12 CDE", "AB12CDE", "2031-09-17")]
    [InlineData("100002.002/AB/A Handler", "Mr Ainsley Example", "05/10/2031", "BYD", "CD34 EFG", "CD34EFG", "2031-10-05")]
    [InlineData("100003.001//A Handler", "Sample Taxis Limited", "25/10/2031", "Ford", "EF56 GHJ", "EF56GHJ", "2031-10-25")]
    public void EachLetterSelectsTpAndExtractsEveryField(
        string reference,
        string client,
        string accidentDate,
        string make,
        string vehicleRegistration,
        string registration,
        string incidentDate)
    {
        var (_, result) = SelectAndExtract(Read(Letter(reference, client, accidentDate, make, vehicleRegistration)));
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Empty(result.MissingFields);
        Assert.Equal(
            ExtractedFieldNames.Order(StringComparer.Ordinal),
            result.Fields.Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.All(result.Fields, field => Assert.False(field.HasConflict));
        Assert.Equal("TP", draft.SuggestedPrincipalCode);
        Assert.Equal(client, draft.ClaimantName);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(make, draft.VehicleMake);
        Assert.Equal(registration, draft.VehicleRegistration);
        Assert.Equal(DateOnly.ParseExact(incidentDate, "yyyy-MM-dd", CultureInfo.InvariantCulture), draft.DateOfIncident);
        Assert.Null(draft.VehicleModel);
        Assert.Null(draft.InspectionAddress);
        Assert.Null(draft.AccidentCircumstances);
    }

    [Theory]
    [InlineData("Taylor Price Solicitors")]
    [InlineData("Our Client:")]
    [InlineData("Client VRN:")]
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
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "TP");
    }

    [Theory]
    [InlineData("Connexus Vehicle Assessors")]
    [InlineData("Exclusive Vehicle Assessors")]
    public void ANegativeSignalRefusesTheLetter(string firm)
    {
        var selection = SelectPolicy(Read($"{SampleLetter()}\n{firm}"));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "TP");
    }

    [Fact]
    public void TheReferenceIsTheOurReferenceLineNotTheYourReferenceLine()
    {
        var letter = SampleLetter().Replace("Your Reference:  ", "Your Reference: ZZ.99999", StringComparison.Ordinal);

        var (_, result) = SelectAndExtract(Read(letter));

        Assert.Equal("100001.001/AB/A Handler", Assert.IsType<InstructionDraft>(result.InstructionDraft).ClaimNumber);
    }

    [Fact]
    public void ExtractionRefusesAnotherPrincipalAndIncompleteContent()
    {
        var policy = new TpInstructionExtractionPolicy();
        var letter = SampleLetter();

        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.DocumentContent, LetterLabel, letter)], [], [], false),
            ReadAt,
            new("PCH", TpInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.DocumentContent, LetterLabel, letter)], [], [], RequiresOcr: false, IsIncomplete: true),
            ReadAt,
            new("TP", TpInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
    }

    [Fact]
    public void TheArrangeAnInspectionSentenceClassifiesANewInspectionInstruction()
    {
        var read = Read(SampleLetter());
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("TP").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);
    }

    [Fact]
    public void AReSubjectOnAFreshInstructionDoesNotStopIt()
    {
        // Taylor Price head every instruction "Re:<file number>/<client>",
        // meaning "regarding"; the message carries no In-Reply-To or References.
        const string subject = "Re:100001.001/Example Motors Limited";
        var read = Read(SampleLetter()) with
        {
            TransportEvidence =
            [
                new(IntakeEvidenceSource.Sender, "handler@taylorprice.co.uk"),
                new(IntakeEvidenceSource.Subject, subject)
            ],
            RootEmail = new IntakeEmailSummary(
                "handler@taylorprice.co.uk", null, [], [], [], subject,
                "Please see attached", [], null, null, NoEarlierMessage)
        };
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("TP").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(CaseType.Inspection, classification.CaseType);
    }

    [Fact]
    public void AnAcceptedTpSenderTakesTheRoute()
    {
        var route = new PrincipalMailRoutePolicy().Evaluate(new(IntakeSourceReadStatus.Readable, [],
            [new(IntakeEvidenceSource.Sender, "handler@taylorprice.co.uk")], [], RequiresOcr: false));

        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("TP", route.SelectedRoute?.PrincipalCode);
        Assert.Equal(MailRouteKind.DirectPrincipal, route.SelectedRoute?.Kind);
    }

    private static string SampleLetter() => Letter(
        "100001.001/AB/A Handler", "Example Motors Limited", "17/09/2031", "Range Rover", "AB12 CDE");

    private static string Letter(string reference, string client, string accidentDate, string make, string registration)
    {
        string[] lines =
        [
            "Collission Engineers ",
            " ",
            "Your Reference:  ",
            $"Our Reference: {reference} ",
            "",
            "27th September 2031 ",
            "",
            "Dear Sirs",
            "",
            $"Our Client: {client} ",
            $"Date of Accident: {accidentDate} ",
            $"Vehicle Make: {make}",
            $"Client VRN: {registration} ",
            "Vehicle Location:  ",
            "Contact Name: ",
            "Contact Number:  ",
            "Accident Circumstances: Claimant was driving along when the third party driver hit the rear of the vehicle.",
            "We write with regards to the above matter.",
            "",
            "It is requested that you arrange an inspection of our client’s vehicle so as to produce a comprehensive report in relation to the damage sustained.",
            "",
            "Yours faithfully",
            "",
            "A Handler",
            "Taylor Price Solicitors"
        ];
        return string.Join('\n', lines);
    }

    private static IntakeSourceReadResult Read(string letter) => new(
        IntakeSourceReadStatus.Readable,
        [
            new(IntakeEvidenceSource.EmailBody, "tp.msg, message body", "Please see attached.\n\nKind regards\nA Handler\nTaylor Price Solicitors"),
            new(IntakeEvidenceSource.DocumentContent, LetterLabel, letter)
        ],
        [
            new(IntakeEvidenceSource.Sender, "handler@taylorprice.co.uk"),
            new(IntakeEvidenceSource.Subject, "Re:100001.001/Example Motors Limited")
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
        Assert.Equal("TP", selection.Policy!.PrincipalCode);
        Assert.Equal(LetterLabel, Assert.Single(selection.InstructionContent).SourceLabel);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent }, ReadAt,
            new("TP", TpInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (selection, result);
    }
}
