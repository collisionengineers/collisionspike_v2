using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Matt;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class MattInstructionExtractionPolicyTests
{
    // Invented values in Matt Rowland Solicitors' layout.
    private static string Letter(string located) => $"""
        Our Reference:\tABCD/123456/Example
        Your Reference:
        3rd April 2031
        Dear Sirs
        Our Client:\t\t\tMr Ainsley Example
        Our Clients Address:\t1 Example Road, Example Town, AB1 2CD
        Accident Date:\t\t3rd March 2031
        We act on behalf of the above-named Client.
        Accident Circumstances
        We are instructed by our client that the accident occurred as follows:
        Client was stationary when another vehicle collided with the rear.
        Instructions to Expert
        We would be grateful if you could now arrange for an inspection of our Client\u2019s damaged vehicle. The vehicle is a Example  Saloon, registration number AB12 CDE .
        The vehicle is located at {located}
        We would be grateful if you could arrange an inspection and then provide a CPR compliant report.
        Yours faithfully
        MATT ROWLAND SOLICITORS
        """.Replace("\\t", "\t", StringComparison.Ordinal).Replace("\\u2019", "\u2019", StringComparison.Ordinal);

    [Theory]
    [InlineData("Example Garage. Please liaise with Example Garage on 0700 000 0000.", "Example Garage", null)]
    [InlineData("the Client\u2019s Home Address. Please call our client on 07000 000 000 to arrange a time.", "1 Example Road, Example Town, AB1 2CD", "07000 000 000")]
    public void TheLetterSelectsExtractsAndClassifiesAnInspection(string located, string inspectionAddress, string? telephone)
    {
        var (draft, result) = Extract(Letter(located));

        Assert.Empty(result.MissingFields);
        Assert.Equal("Mr Ainsley Example", draft.ClaimantName);
        Assert.Equal("ABCD/123456/Example", draft.ClaimNumber);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal("Example Saloon", draft.VehicleModel);
        Assert.Equal(new DateOnly(2031, 3, 3), draft.DateOfIncident);
        Assert.Equal("Client was stationary when another vehicle collided with the rear.", draft.AccidentCircumstances);
        Assert.Equal(inspectionAddress, draft.InspectionAddress);
        Assert.Equal("1 Example Road, Example Town, AB1 2CD", draft.ClaimantAddress);
        Assert.Equal(telephone, draft.ClaimantContactNumber);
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
        Assert.Equal("MATT", selection.Policy!.PrincipalCode);

        var classification = new PrincipalMailClassificationPolicy("MATT").Classify(read, selection.InstructionContent);
        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent },
            new(2031, 3, 12, 9, 0, 0, TimeSpan.Zero),
            new("MATT", MattInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (Assert.IsType<InstructionDraft>(result.InstructionDraft), result);
    }

    private static IntakeSourceReadResult Read(string text) => new(IntakeSourceReadStatus.Readable,
        [new(IntakeEvidenceSource.DocumentContent, "matt.msg, attachment 1: letter.DOC", text)],
        [new(IntakeEvidenceSource.Sender, "info@mattrowlandsolicitors.co.uk"),
         new(IntakeEvidenceSource.Subject, "Our Ref: ABCD/123456/Example")],
        [], RequiresOcr: false);
}
