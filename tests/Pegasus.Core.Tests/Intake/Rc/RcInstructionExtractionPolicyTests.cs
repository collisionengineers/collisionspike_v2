using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Rc;

/// <summary>
/// Rees Clayton Solicitors' "To Engineer with instructions" Word letter as the
/// legacy Word reader returns it: Our Ref and Your Ref lines above the address
/// block, the "URGENT VEHICLE INSPECTION REQUIRED" heading and a "Dear Sirs"
/// block with the client and accident lines. It carries no registration.
/// Every value is invented.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class RcInstructionExtractionPolicyTests
{
    private static readonly DateTimeOffset ReadAt = new(2031, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private const string LetterLabel = "rc.msg, attachment 2: To Engineer with instructions.DOC";

    private static readonly string[] ExtractedFieldNames = ["Claim reference", "Claimant name", "Incident date"];

    [Theory]
    [InlineData("100001.001/AB1/CD2", "Mr Ainsley Example", "26/06/2031", "2031-06-26")]
    [InlineData("100002.001/CD2/CD2", "Ms Bea Sample", "27/05/2031", "2031-05-27")]
    public void EachLetterSelectsRcAndExtractsItsFields(string reference, string client, string accident, string incidentDate)
    {
        var (_, result) = SelectAndExtract(Read(Letter(reference, client, accident)));
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Empty(result.MissingFields);
        Assert.Equal(
            ExtractedFieldNames,
            result.Fields.Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.All(result.Fields, field => Assert.False(field.HasConflict));
        Assert.Equal("RC", draft.SuggestedPrincipalCode);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(client, draft.ClaimantName);
        Assert.Equal(DateOnly.ParseExact(incidentDate, "yyyy-MM-dd", CultureInfo.InvariantCulture), draft.DateOfIncident);
        Assert.Null(draft.VehicleRegistration);
        Assert.Null(draft.InspectionAddress);
    }

    [Theory]
    [InlineData("Rees Clayton Solicitors")]
    [InlineData("URGENT VEHICLE INSPECTION REQUIRED")]
    [InlineData("Our Client:")]
    public void ALetterMissingARequiredSignalIsNotSelected(string signal)
    {
        // Signals match case-insensitively, so every printed line carrying the
        // signal goes.
        var letter = string.Join('\n', SampleLetter()
            .Split('\n')
            .Where(line => !line.Contains(signal, StringComparison.OrdinalIgnoreCase)));

        var selection = SelectPolicy(Read(letter));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "RC");
    }

    [Theory]
    [InlineData("Connexus Vehicle Assessors")]
    [InlineData("Exclusive Vehicle Assessors")]
    public void ANegativeSignalRefusesTheLetter(string firm)
    {
        var selection = SelectPolicy(Read($"{SampleLetter()}\n{firm}"));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "RC");
    }

    [Fact]
    public void AnotherFirmsLetterWithTheSameHeadingIsNotSelectedAsRc()
    {
        var letter = SampleLetter().Replace("Rees Clayton Solicitors", "Abrahams Solicitors", StringComparison.Ordinal);

        var selection = SelectPolicy(Read(letter));

        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "RC");
    }

    [Fact]
    public void ExtractionRefusesAnotherPrincipalAndIncompleteContent()
    {
        var policy = new RcInstructionExtractionPolicy();
        var letter = SampleLetter();

        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.DocumentContent, LetterLabel, letter)], [], [], false),
            ReadAt,
            new("PCH", RcInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.DocumentContent, LetterLabel, letter)], [], [], RequiresOcr: false, IsIncomplete: true),
            ReadAt,
            new("RC", RcInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
    }

    [Fact]
    public void TheArrangeAnInspectionSentenceClassifiesANewInspectionInstruction()
    {
        var read = Read(SampleLetter());
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("RC").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);
    }

    [Fact]
    public void AnAcceptedRcSenderTakesTheRoute()
    {
        var route = new PrincipalMailRoutePolicy().Evaluate(new(IntakeSourceReadStatus.Readable, [],
            [new(IntakeEvidenceSource.Sender, "handler@reesclayton.co.uk")], [], RequiresOcr: false));

        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("RC", route.SelectedRoute?.PrincipalCode);
        Assert.Equal(MailRouteKind.DirectPrincipal, route.SelectedRoute?.Kind);
    }

    private static string SampleLetter() => Letter("100001.001/AB1/CD2", "Mr Ainsley Example", "26/06/2031");

    private static string Letter(string reference, string client, string accident)
    {
        string[] lines =
        [
            "Our Ref:     " + reference,
            "",
            "Your Ref:     ",
            "",
            "Date:          29th June 2031 \t\tCollision Engineers",
            "1 Example Street",
            "Exampletown",
            "",
            "URGENT VEHICLE INSPECTION REQUIRED",
            "",
            "Dear Sirs",
            "",
            $"Our Client: {client} ",
            $"Accident: {accident} ",
            "",
            "I act on behalf of my above named client in the recovery of damages resulting from a  accident which occurred on the above date. ",
            "",
            "Please arrange an inspection of my client’s vehicle as soon as possible and provide a report detailing the damage sustained. ",
            "",
            "Yours faithfully",
            "",
            "A Handler",
            "Rees Clayton Solicitors"
        ];
        return string.Join('\n', lines);
    }

    private static IntakeSourceReadResult Read(string letter) => new(
        IntakeSourceReadStatus.Readable,
        [
            new(IntakeEvidenceSource.EmailBody, "rc.msg, message body", "Hi,\nPlease see attached.\nKind regards,\nA Handler"),
            new(IntakeEvidenceSource.DocumentContent, LetterLabel, letter)
        ],
        [
            new(IntakeEvidenceSource.Sender, "handler@reesclayton.co.uk"),
            new(IntakeEvidenceSource.Subject, "Ref: 100001.001 - Mr Ainsley Example - New eng ins")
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
        Assert.Equal("RC", selection.Policy!.PrincipalCode);
        Assert.Equal(LetterLabel, Assert.Single(selection.InstructionContent).SourceLabel);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent }, ReadAt,
            new("RC", RcInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (selection, result);
    }
}
