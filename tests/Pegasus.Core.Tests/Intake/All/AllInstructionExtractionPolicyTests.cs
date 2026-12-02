using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.All;

/// <summary>
/// Alliance &amp; Cooper Solicitors' instruction e-mail as the message reader
/// returns its body: an Our Ref line, then labelled lines from Our client to
/// the sentence "We act on behalf". Every value is invented.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class AllInstructionExtractionPolicyTests
{
    private static readonly DateTimeOffset ReadAt = new(2031, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private const string BodyLabel = "all.eml, message body";

    private static readonly string[] ExtractedFieldNames =
    [
        "Claimant name", "Claim reference", "Vehicle registration", "Incident date",
        "Claimant address", "Claimant contact number"
    ];

    [Theory]
    [InlineData("AC/PI/BK-1001", "Mr. Ainsley Example", "AB12CDE", "03/11/2031", "’", "AB12CDE", "2031-11-03")]
    [InlineData("AC/PI/BK/FB-1002", "Mrs Bea Sample", "CD34 EFG", "19/10/2031", "'", "CD34EFG", "2031-10-19")]
    public void EachEmailSelectsAllAndExtractsEveryField(
        string reference,
        string client,
        string vehicleRegistration,
        string accidentDate,
        string apostrophe,
        string registration,
        string incidentDate)
    {
        var (_, result) = SelectAndExtract(Read(Body(reference, client, vehicleRegistration, accidentDate, apostrophe)));
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Empty(result.MissingFields);
        Assert.Equal(
            ExtractedFieldNames.Order(StringComparer.Ordinal),
            result.Fields.Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.All(result.Fields, field => Assert.False(field.HasConflict));
        Assert.Equal("ALL", draft.SuggestedPrincipalCode);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(client, draft.ClaimantName);
        Assert.Equal(registration, draft.VehicleRegistration);
        Assert.Equal(DateOnly.ParseExact(incidentDate, "yyyy-MM-dd", CultureInfo.InvariantCulture), draft.DateOfIncident);
        Assert.Equal("1 Test Road, Testtown, TT1 1AA", draft.ClaimantAddress);
        Assert.Equal("0700 000 0000", draft.ClaimantContactNumber);
        Assert.Null(draft.InspectionAddress);
    }

    [Theory]
    [InlineData("Alliance & Cooper Solicitors")]
    [InlineData("Our client:")]
    [InlineData("Vehicle Registration:")]
    [InlineData("Accident Date:")]
    public void AnEmailMissingARequiredSignalIsNotSelected(string signal)
    {
        // Signals match case-insensitively, so every printed line carrying the
        // signal goes.
        var body = string.Join('\n', SampleBody()
            .Split('\n')
            .Where(line => !line.Contains(signal, StringComparison.OrdinalIgnoreCase)));

        var selection = SelectPolicy(Read(body));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "ALL");
    }

    [Theory]
    [InlineData("Connexus Vehicle Assessors")]
    [InlineData("Exclusive Vehicle Assessors")]
    public void ANegativeSignalRefusesTheEmail(string firm)
    {
        var selection = SelectPolicy(Read($"{SampleBody()}\n{firm}"));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "ALL");
    }

    [Fact]
    public void ExtractionRefusesAnotherPrincipalAndIncompleteContent()
    {
        var policy = new AllInstructionExtractionPolicy();
        var body = SampleBody();

        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.EmailBody, BodyLabel, body)], [], [], false),
            ReadAt,
            new("PCH", AllInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.EmailBody, BodyLabel, body)], [], [], RequiresOcr: false, IsIncomplete: true),
            ReadAt,
            new("ALL", AllInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
    }

    [Fact]
    public void TheArrangeToExamineSentenceClassifiesANewInspectionInstruction()
    {
        var read = Read(SampleBody());
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("ALL").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);
    }

    [Fact]
    public void AnAcceptedAllSenderTakesTheRoute()
    {
        var route = new PrincipalMailRoutePolicy().Evaluate(new(IntakeSourceReadStatus.Readable, [],
            [new(IntakeEvidenceSource.Sender, "handler@ac-solicitors.co.uk")], [], RequiresOcr: false));

        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("ALL", route.SelectedRoute?.PrincipalCode);
        Assert.Equal(MailRouteKind.DirectPrincipal, route.SelectedRoute?.Kind);
    }

    private static string SampleBody() => Body("AC/PI/BK-1001", "Mr. Ainsley Example", "AB12CDE", "03/11/2031", "’");

    private static string Body(string reference, string client, string registration, string accidentDate, string apostrophe)
    {
        string[] lines =
        [
            " ",
            "Dear Sirs,",
            " ",
            "Hope this email finds you well.",
            " ",
            $"Our Ref: {reference}",
            " ",
            $"Our client: {client}",
            $"Client{apostrophe}s Home Address: 1 Test Road, Testtown, TT1 1AA ",
            $"Client{apostrophe}s telephone No: 0700 000 0000 ",
            $"Vehicle Registration: {registration}",
            $"Accident Date: {accidentDate}",
            " ",
            "We act on behalf of the above-named client and would be most obliged If you",
            "would kindly arrange to examine our client’s vehicle and thereafter forward",
            "to us your report in duplicate.",
            " ",
            "Kind regards, ",
            " ",
            "A Handler ",
            "Administrative assistant ",
            "E:  handler@ac-solicitors.co.uk",
            "Alliance & Cooper Solicitors provide legal services to its clients."
        ];
        return string.Join('\n', lines);
    }

    private static IntakeSourceReadResult Read(string body) => new(
        IntakeSourceReadStatus.Readable,
        [new(IntakeEvidenceSource.EmailBody, BodyLabel, body)],
        [
            new(IntakeEvidenceSource.Sender, "handler@ac-solicitors.co.uk"),
            new(IntakeEvidenceSource.Subject, "Mr. Ainsley Example | Our ref AC/PI/BK-1001 New engineer's instructions")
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
        Assert.Equal("ALL", selection.Policy!.PrincipalCode);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent }, ReadAt,
            new("ALL", AllInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (selection, result);
    }
}
