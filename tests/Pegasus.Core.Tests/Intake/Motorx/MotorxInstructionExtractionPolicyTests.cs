using System.Globalization;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Motorx;

/// <summary>
/// Motor X Assistance's RTA claim form as the PDF reader returns it: one line
/// per label and value, no colons, the address block between the DOB and NI No
/// lines and the accident description ending at the Google Link line. Every
/// value is invented.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class MotorxInstructionExtractionPolicyTests
{
    private static readonly DateTimeOffset ReadAt = new(2031, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private const string FormLabel = "motorx.msg, attachment 2: 1000001 - CF.pdf, page 1";

    private static readonly string[] ExtractedFieldNames =
    [
        "Claimant name", "Claim reference", "Vehicle registration", "Vehicle make", "Vehicle model",
        "Incident date", "Claimant address", "Accident circumstances"
    ];

    [Theory]
    [InlineData("1000001", "Ainsley", "Example", "AB12 CDE", "Toyota", "Yaris", "23/05/2031", "AB12CDE", "2031-05-23")]
    [InlineData("1000002", "MD Bea", "Sample", "CD34 EFG", "Mercedes-Benz", "E220", "02/11/2031", "CD34EFG", "2031-11-02")]
    [InlineData("1000003", "Cy", "Trial", "S44 VGF", "BMW", "530E", "14/01/2031", "S44VGF", "2031-01-14")]
    public void EachFormSelectsMotorxAndExtractsEveryField(
        string reference,
        string firstName,
        string surname,
        string vehicleRegistration,
        string make,
        string model,
        string accidentDate,
        string registration,
        string incidentDate)
    {
        var (_, result) = SelectAndExtract(Read(Form(reference, firstName, surname, vehicleRegistration, make, model, accidentDate)));
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Empty(result.MissingFields);
        Assert.Equal(
            ExtractedFieldNames.Order(StringComparer.Ordinal),
            result.Fields.Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.All(result.Fields, field => Assert.False(field.HasConflict));
        Assert.Equal("MOTORX", draft.SuggestedPrincipalCode);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal($"{firstName} {surname}", draft.ClaimantName);
        Assert.Equal(registration, draft.VehicleRegistration);
        Assert.Equal(make, draft.VehicleMake);
        Assert.Equal(model, draft.VehicleModel);
        Assert.Equal(DateOnly.ParseExact(incidentDate, "yyyy-MM-dd", CultureInfo.InvariantCulture), draft.DateOfIncident);
        Assert.Equal("1 Test Road, Testtown, United Kingdom, TT1 1AA", draft.ClaimantAddress);
        Assert.Equal(
            "Our clients vehicle was parked when the third party driver struck the front of it.",
            draft.AccidentCircumstances);
        Assert.Null(draft.InspectionAddress);
    }

    [Theory]
    [InlineData("RTA Claim Form")]
    [InlineData("Clients Vehicle Reg")]
    [InlineData("Accident Description")]
    public void AFormMissingARequiredSignalIsNotSelected(string signal)
    {
        // Signals match case-insensitively, so every printed line carrying the
        // signal goes.
        var form = string.Join('\n', SampleForm()
            .Split('\n')
            .Where(line => !line.Contains(signal, StringComparison.OrdinalIgnoreCase)));

        var selection = SelectPolicy(Read(form));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "MOTORX");
    }

    [Theory]
    [InlineData("Connexus Vehicle Assessors")]
    [InlineData("Exclusive Vehicle Assessors")]
    public void ANegativeSignalRefusesTheForm(string firm)
    {
        var selection = SelectPolicy(Read($"{SampleForm()}\n{firm}"));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "MOTORX");
    }

    [Fact]
    public void AFormWithoutASurnameReadsNoClaimant()
    {
        var form = string.Join('\n', SampleForm().Split('\n').Where(line => !line.StartsWith("Surname ", StringComparison.Ordinal)));

        var (_, result) = SelectAndExtract(Read(form));

        Assert.Contains("Claimant name", result.MissingFields);
        Assert.Null(Assert.IsType<InstructionDraft>(result.InstructionDraft).ClaimantName);
    }

    [Fact]
    public void ExtractionRefusesAnotherPrincipalAndIncompleteContent()
    {
        var policy = new MotorxInstructionExtractionPolicy();
        var form = SampleForm();

        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.PdfContent, FormLabel, form)], [], [], false),
            ReadAt,
            new("PCH", MotorxInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.PdfContent, FormLabel, form)], [], [], RequiresOcr: false, IsIncomplete: true),
            ReadAt,
            new("MOTORX", MotorxInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
    }

    [Fact]
    public void TheFormNamesNoWorkAndWaitsForStaff()
    {
        var read = Read(SampleForm());
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("MOTORX").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Unclassified, classification.Outcome);
    }

    [Fact]
    public void AnAcceptedMotorxSenderTakesTheRoute()
    {
        var route = new PrincipalMailRoutePolicy().Evaluate(new(IntakeSourceReadStatus.Readable, [],
            [new(IntakeEvidenceSource.Sender, "info@motorx.uk")], [], RequiresOcr: false));

        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("MOTORX", route.SelectedRoute?.PrincipalCode);
        Assert.Equal(MailRouteKind.DirectPrincipal, route.SelectedRoute?.Kind);
    }

    private static string SampleForm() => Form("1000001", "Ainsley", "Example", "AB12 CDE", "Toyota", "Yaris", "23/05/2031");

    private static string Form(
        string reference, string firstName, string surname, string registration, string make, string model, string accidentDate)
    {
        string[] lines =
        [
            $"Ref {reference}PI Repair Hire Recovery Storage",
            $"First Name {firstName}",
            $"Surname {surname}",
            "DOB 01/01/1990",
            "1 Test Road",
            "Testtown",
            "United Kingdom",
            "TT1 1AA",
            "NI No AB 00 00 00 C",
            "Contact No. 07000000000",
            "Email example@example.invalid",
            "Occupation Private Hire Driver",
            $"Clients Vehicle Reg {registration}",
            $"Clients Vehicle Make {make}",
            $"Clients Vehicle Model {model}",
            "Insurance",
            "Cover",
            $"Date {accidentDate} Time 12:55",
            "Location Example Retail Park EX1 1AA",
            "Weather Clear Road Conditions Dry",
            "Accident Description Our clients vehicle was parked when the third party",
            "driver struck the front of it.",
            "Google Link https://example.invalid/map",
            "Third Party Name Another Example",
            "TP Reg ZZ99 ZZZ",
            "AddressClient Details",
            "Clients Vehicle Details",
            "Accident Details",
            "Third Party Details",
            "RTA Claim Form Task Assignee"
        ];
        return string.Join('\n', lines);
    }

    private static IntakeSourceReadResult Read(string form) => new(
        IntakeSourceReadStatus.Readable,
        [
            new(IntakeEvidenceSource.EmailBody, "motorx.msg, message body", "Please find attached claim form for new instructions.\n\nPictures will follow via WhatsApp.\n\nKind Regards,\nA Handler"),
            new(IntakeEvidenceSource.PdfContent, FormLabel, form)
        ],
        [
            new(IntakeEvidenceSource.Sender, "info@motorx.uk"),
            new(IntakeEvidenceSource.Subject, "1000001 - Ainsley Example (AB12 CDE)")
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
        Assert.Equal("MOTORX", selection.Policy!.PrincipalCode);
        Assert.Equal(FormLabel, Assert.Single(selection.InstructionContent).SourceLabel);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent }, ReadAt,
            new("MOTORX", MotorxInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (selection, result);
    }
}
