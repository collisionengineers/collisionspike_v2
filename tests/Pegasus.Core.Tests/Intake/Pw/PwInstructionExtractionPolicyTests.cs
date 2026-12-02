using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Pw;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class PwInstructionExtractionPolicyTests
{
    // Invented values in Porter Wood Law's layout. The Word letter prints its
    // heading table one cell to a line and leaves zero-width spaces.
    private const string WordLetter = """
        Our Ref:
        ABC/DE/1234
        Please ask for:
        A Handler
        Your Ref:
        Date:
        3 April 2031
        Dear Sirs
        Our Client: Mr Ainsley Example
        Road Traffic Accident 03/03/2031
        Address: 1 Example Road, Example Town, AB1 2CD
        Telephone number ~07000 000 000
        Email address: example@example.com
        Vehicle Details ~ ~Example Saloon, blue ~
        Reg. No. ~AB12 CDE
        We act on behalf of Mr Ainsley Example.
        Please arrange to inspect the vehicle with a view to providing us with a report.
        Yours faithfully
        Porter Wood Law
        """;

    private const string PdfLetter = """
        Our Ref: ABC/DE/1234 Please ask for: A Handler
        Dear Sirs
        Our client: Mr Ainsley Example
        RTA: 03/03/2031
        Address: 1 Example Road, Example Town, AB1 2CD
        Telephone number : 07000 000 000
        Vehicle Details: Example Saloon, blue
        Reg. No: AB12CDE
        Please arrange to inspect the vehicle with a view to providing us with a report.
        Yours faithfully
        Porter Wood Law
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheLetterSelectsExtractsAndClassifiesAnInspection(bool word)
    {
        var (draft, result) = Extract(word ? WordLetter.Replace('~', '\u200B') : PdfLetter);

        Assert.Empty(result.MissingFields);
        Assert.Equal("Mr Ainsley Example", draft.ClaimantName);
        Assert.Equal("ABC/DE/1234", draft.ClaimNumber);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal("Example Saloon, blue", draft.VehicleModel);
        Assert.Equal(new DateOnly(2031, 3, 3), draft.DateOfIncident);
        Assert.Equal("1 Example Road, Example Town, AB1 2CD", draft.ClaimantAddress);
        Assert.Equal("07000 000 000", draft.ClaimantContactNumber);
        Assert.Null(draft.InspectionAddress);
    }

    private static (InstructionDraft Draft, InstructionExtractionResult Result) Extract(string text)
    {
        var read = Read(text);
        var policies = typeof(IInstructionExtractionPolicy).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IInstructionExtractionPolicy).IsAssignableFrom(type))
            .Select(type => (IInstructionExtractionPolicy)Activator.CreateInstance(type)!)
            .ToArray();
        var selection = new InstructionExtractionPolicySelector(policies).Select(read, InstructionDocumentSignature.InstructionRole);
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("PW", selection.Policy!.PrincipalCode);

        var classification = new PrincipalMailClassificationPolicy("PW").Classify(read, selection.InstructionContent);
        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent },
            new(2031, 3, 12, 9, 0, 0, TimeSpan.Zero),
            new("PW", PwInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (Assert.IsType<InstructionDraft>(result.InstructionDraft), result);
    }

    private static IntakeSourceReadResult Read(string text) => new(IntakeSourceReadStatus.Readable,
        [new(IntakeEvidenceSource.DocumentContent, "pw.msg, attachment 1: letter.docx", text)],
        [new(IntakeEvidenceSource.Sender, "office@porterwoodlaw.co.uk"),
         new(IntakeEvidenceSource.Subject, "ABC.1234")],
        [], RequiresOcr: false);
}
