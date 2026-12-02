using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Rl;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class RlInstructionExtractionPolicyTests
{
    // Invented values in Regent Law's layout.
    private static string Letter(string reference, string vehicle) => $"""
        Collision Engineers Ltd
        Your Reference:
        Our Reference: {reference}
        3rd April 2031
        URGENT VEHICLE INSPECTION REQUIRED

        Dear Sirs

        Our Client: Mr Ainsley Example
        Accident: 03/03/2031
        {vehicle}

        The circumstances of the accident are: The client was stationary
        when another vehicle collided with the rear.

        Please arrange an inspection of my client's vehicle as soon as possible and provide a report.

        Mr Ainsley Example is available at:
        Address:\t1 Example Road
        \tExample Town
        \tAB1 2CD
        \t

        Mobile Tel:\t07000000000

        Yours faithfully

        Regent Law Limited
        """.Replace("\\t", "\t", StringComparison.Ordinal);

    [Fact]
    public void TheLetterSelectsExtractsAndClassifiesAnInspection()
    {
        var (draft, result) = Extract(Letter("123456.001//RL", "Vehicle Reg:    AB12CDE"));

        Assert.Empty(result.MissingFields);
        Assert.Equal("Mr Ainsley Example", draft.ClaimantName);
        Assert.Equal("123456.001//RL", draft.ClaimNumber);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal(new DateOnly(2031, 3, 3), draft.DateOfIncident);
        Assert.Equal("The client was stationary when another vehicle collided with the rear.", draft.AccidentCircumstances);
        Assert.Equal("1 Example Road, Example Town, AB1 2CD", draft.ClaimantAddress);
        Assert.Equal("07000000000", draft.ClaimantContactNumber);
        Assert.Null(draft.InspectionAddress);
    }

    [Theory]
    [InlineData("Bike:    Example Blue", "Example Blue")]
    [InlineData("Vehicle:   Cycle (Bike) Example 250", "Cycle (Bike) Example 250")]
    public void ABicycleLetterNamesTheBicycleAndMissesTheRegistration(string row, string model)
    {
        var (draft, result) = Extract(Letter("123456.001/AB/AB", row));

        Assert.Equal("Vehicle registration", Assert.Single(result.MissingFields));
        Assert.Null(draft.VehicleRegistration);
        Assert.Equal(model, draft.VehicleModel);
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
        Assert.Equal("RL", selection.Policy!.PrincipalCode);

        var classification = new PrincipalMailClassificationPolicy("RL").Classify(read, selection.InstructionContent);
        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent },
            new(2031, 3, 12, 9, 0, 0, TimeSpan.Zero),
            new("RL", RlInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (Assert.IsType<InstructionDraft>(result.InstructionDraft), result);
    }

    private static IntakeSourceReadResult Read(string text) => new(IntakeSourceReadStatus.Readable,
        [new(IntakeEvidenceSource.DocumentContent, "rl.msg, attachment 1: To Engineer with instructions.DOC", text)],
        [new(IntakeEvidenceSource.Sender, "admin@regentlaw.co.uk"),
         new(IntakeEvidenceSource.Subject, "123456.001/Mr A Example")],
        [], RequiresOcr: false);
}
