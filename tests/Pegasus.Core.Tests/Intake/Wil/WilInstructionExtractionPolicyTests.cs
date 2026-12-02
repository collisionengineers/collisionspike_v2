using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Wil;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class WilInstructionExtractionPolicyTests
{
    // Invented values in Williams and Co's layout.
    [Theory]
    [InlineData("Example \u2013 AB12 CDE", "Example")]
    [InlineData("AB12 CDE", null)]
    public void TheLetterSelectsExtractsAndClassifiesAnInspection(string vehicle, string? make)
    {
        var (draft, result) = Extract($"""
            Collision Engineers Ltd Contact : A Handler
            Date : 3rd April 2031 Our ref : 123456.001/AB/AB
            URGENT VEHICLE INSPECTION REQUIRED
            Dear Sirs
            Our Client: Mr Ainsley Example
            Address: 1 Example Road, Example Town, AB1 2CD
            Telephone: 07000 000000
            Vehicle: {vehicle}
            Accident: 3rd March 2031
            We act on behalf of the above-named client who is the owner of the vehicle.
            The accident circumstances are as follows: The Defendant emerged from a junction.
            We would be obliged if you could arrange to inspect our client's vehicle and thereafter prepare a report.
            Yours sincerely
            Williams & Co
            """);

        Assert.Empty(result.MissingFields);
        Assert.Equal("Mr Ainsley Example", draft.ClaimantName);
        Assert.Equal("123456.001/AB/AB", draft.ClaimNumber);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal(make, draft.VehicleMake);
        Assert.Equal(new DateOnly(2031, 3, 3), draft.DateOfIncident);
        Assert.Equal("The Defendant emerged from a junction.", draft.AccidentCircumstances);
        Assert.Equal("1 Example Road, Example Town, AB1 2CD", draft.ClaimantAddress);
        Assert.Equal("07000 000000", draft.ClaimantContactNumber);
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
        Assert.Equal("WIL", selection.Policy!.PrincipalCode);

        var classification = new PrincipalMailClassificationPolicy("WIL").Classify(read, selection.InstructionContent);
        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent },
            new(2031, 3, 12, 9, 0, 0, TimeSpan.Zero),
            new("WIL", WilInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (Assert.IsType<InstructionDraft>(result.InstructionDraft), result);
    }

    private static IntakeSourceReadResult Read(string text) => new(IntakeSourceReadStatus.Readable,
        [new(IntakeEvidenceSource.DocumentContent, "wil.msg, attachment 1: To Engineer with instructions.doc", text)],
        [new(IntakeEvidenceSource.Sender, "office@williamsinjurylaw.co.uk"),
         new(IntakeEvidenceSource.Subject, "123456.001/Mr A Example")],
        [], RequiresOcr: false);
}
