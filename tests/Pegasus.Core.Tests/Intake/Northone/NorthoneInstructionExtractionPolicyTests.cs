using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Northone;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class NorthoneInstructionExtractionPolicyTests
{
    // Invented values in Northone Solicitors' layout.
    [Theory]
    [InlineData("Example Garage.", "Example Garage")]
    [InlineData("1 Example Road, Example Town, AB1 2CD\n\n07000000000", "1 Example Road, Example Town, AB1 2CD")]
    public void TheLabelledBodySelectsExtractsAndClassifiesAnInspection(string address, string expected)
    {
        var (draft, result) = Extract($"""
            Dear Sirs,
            Re: Our Client: AINSLEY EXAMPLE
            Accident Date: 03.03.2031
            Client Reg: AB12 CDE
            We write in regards to our above-named Client and request that you inspect our Clients vehicle at the following address:
            {address}
            We await to hear from you further.
            Kind Regards,
            For and on behalf of
            Northone Solicitors
            """);

        Assert.Empty(result.MissingFields);
        Assert.Equal("AINSLEY EXAMPLE", draft.ClaimantName);
        Assert.Equal("C123456", draft.ClaimNumber);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal(new DateOnly(2031, 3, 3), draft.DateOfIncident);
        Assert.Equal(expected, draft.InspectionAddress);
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
        Assert.Equal("NORTHONE", selection.Policy!.PrincipalCode);

        var classification = new PrincipalMailClassificationPolicy("NORTHONE").Classify(read, selection.InstructionContent);
        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent },
            new(2031, 3, 12, 9, 0, 0, TimeSpan.Zero),
            new("NORTHONE", NorthoneInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (Assert.IsType<InstructionDraft>(result.InstructionDraft), result);
    }

    private static IntakeSourceReadResult Read(string text) => new(IntakeSourceReadStatus.Readable,
        [new(IntakeEvidenceSource.EmailBody, "northone.msg, message body", text)],
        [new(IntakeEvidenceSource.Sender, "office@northonesolicitors.co.uk"),
         new(IntakeEvidenceSource.Subject, "C123456 - AINSLEY EXAMPLE")],
        [], RequiresOcr: false);
}
