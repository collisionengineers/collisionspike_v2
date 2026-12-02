using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Cw;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class CwInstructionExtractionPolicyTests
{
    // Invented values in Countrywide's layout.
    private static string Body(string request, string telephone, string location) => $"""
        Dear Sirs,

        Please can you {request}:-

        Clients Name: Mr Ainsley Example
        Clients Number: {telephone}
        Vehicle Reg: AB12 CDE
        Make/Model: Example Saloon
        Accident date: 03/03/2031
        Area of impact / related damage: Rear bumper
        Our reference number: 654321
        Vehicle location: {location}
        Date of instruction:

        Thank You,
        """;

    [Theory]
    [InlineData("arrange a physical inspection at your earliest convenience")]
    [InlineData("arrange a desktop inspection")]
    [InlineData("prepare a desktop report based on the attached images.")]
    public void TheLabelledBodySelectsExtractsAndClassifiesAnInspection(string request)
    {
        var (draft, result) = Extract(Body(request, "07000 000000", "1 Example Road\nExample Town"));

        Assert.Empty(result.MissingFields);
        Assert.Equal("Mr Ainsley Example", draft.ClaimantName);
        Assert.Equal("654321", draft.ClaimNumber);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal("Example Saloon", draft.VehicleModel);
        Assert.Equal(new DateOnly(2031, 3, 3), draft.DateOfIncident);
        Assert.Equal("1 Example Road Example Town", draft.InspectionAddress);
        Assert.Equal("07000 000000", draft.ClaimantContactNumber);
    }

    [Theory]
    [InlineData("")]
    [InlineData("N/A")]
    public void ABlankOrNotApplicableRowGivesNoValue(string value)
    {
        var (draft, result) = Extract(Body("arrange a desktop inspection", value, value));

        Assert.Empty(result.MissingFields);
        Assert.Null(draft.InspectionAddress);
        Assert.Null(draft.ClaimantContactNumber);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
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
        Assert.Equal("CW", selection.Policy!.PrincipalCode);

        var classification = new PrincipalMailClassificationPolicy("CW").Classify(read, selection.InstructionContent);
        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent },
            new(2031, 3, 12, 9, 0, 0, TimeSpan.Zero),
            new("CW", CwInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (Assert.IsType<InstructionDraft>(result.InstructionDraft), result);
    }

    private static IntakeSourceReadResult Read(string text) => new(IntakeSourceReadStatus.Readable,
        [new(IntakeEvidenceSource.EmailBody, "cw.msg, message body", text)],
        [new(IntakeEvidenceSource.Sender, "info@countrywidevehicles.com"),
         new(IntakeEvidenceSource.Subject, "654321/Mr Ainsley Example")],
        [], RequiresOcr: false);
}
