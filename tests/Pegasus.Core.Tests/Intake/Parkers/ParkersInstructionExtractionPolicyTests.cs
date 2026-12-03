using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Parkers;

/// <summary>
/// Parkers Solicitors' letter of instruction as the PDF reader returns it: a
/// letterhead, a "Dear Sirs" salutation, labelled lines with a space before
/// each colon, and the Our Ref line below the signature. Every value is
/// invented.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class ParkersInstructionExtractionPolicyTests
{
    private static readonly DateTimeOffset ReadAt = new(2031, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private const string LetterLabel = "parkers.msg, attachment 2: ab1-1 exp 09.09.31 - LOI.pdf, page 1";

    private static readonly string[] ExtractedFieldNames =
        ["Claimant name", "Claim reference", "Vehicle registration", "Vehicle model", "Incident date", "Claimant contact number"];

    [Theory]
    [InlineData("AB1-1/CD", "Mr Ainsley Example", "AB12 CDE", "Tesla Model Y (Dual Motor) Long Range Auto", "13 August 2031", "AB12CDE", "2031-08-13")]
    [InlineData("EF2-3/GH", "Mrs Bea Sample", "CD34 EFG", "Mercedes-Benz E220", "02 March 2031", "CD34EFG", "2031-03-02")]
    public void EachLetterSelectsParkersAndExtractsEveryField(
        string reference,
        string client,
        string vehicleRegistration,
        string model,
        string accidentDate,
        string registration,
        string incidentDate)
    {
        var (_, result) = SelectAndExtract(Read(Letter(reference, client, vehicleRegistration, model, accidentDate)));
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Empty(result.MissingFields);
        Assert.Equal(
            ExtractedFieldNames.Order(StringComparer.Ordinal),
            result.Fields.Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.All(result.Fields, field => Assert.False(field.HasConflict));
        Assert.Equal("PARKERS", draft.SuggestedPrincipalCode);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(client, draft.ClaimantName);
        Assert.Equal(registration, draft.VehicleRegistration);
        Assert.Equal(model, draft.VehicleModel);
        Assert.Equal(DateOnly.ParseExact(incidentDate, "yyyy-MM-dd", CultureInfo.InvariantCulture), draft.DateOfIncident);
        Assert.Equal("0700 000 0000", draft.ClaimantContactNumber);
        Assert.Null(draft.VehicleMake);
        Assert.Null(draft.InspectionAddress);
    }

    [Theory]
    [InlineData("Parkers Solicitors")]
    [InlineData("Our Car Reg")]
    [InlineData("Accident Dated")]
    public void ALetterMissingARequiredSignalIsNotSelected(string signal)
    {
        // Signals match case-insensitively, so every printed line carrying the
        // signal goes.
        var letter = string.Join('\n', SampleLetter()
            .Split('\n')
            .Where(line => !line.Contains(signal, StringComparison.OrdinalIgnoreCase)));

        var selection = SelectPolicy(Read(letter));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "PARKERS");
    }

    [Theory]
    [InlineData("Connexus Vehicle Assessors")]
    [InlineData("Exclusive Vehicle Assessors")]
    public void ANegativeSignalRefusesTheLetter(string firm)
    {
        var selection = SelectPolicy(Read($"{SampleLetter()}\n{firm}"));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "PARKERS");
    }

    [Fact]
    public void ALetterWithoutItsOurRefLineLeavesTheReferenceMissing()
    {
        var letter = string.Join('\n', SampleLetter().Split('\n').Where(line => !line.StartsWith("Our Ref:", StringComparison.Ordinal)));

        var (_, result) = SelectAndExtract(Read(letter));

        Assert.Contains("Claim reference", result.MissingFields);
    }

    [Fact]
    public void ExtractionRefusesAnotherPrincipalAndIncompleteContent()
    {
        var policy = new ParkersInstructionExtractionPolicy();
        var letter = SampleLetter();

        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.PdfContent, LetterLabel, letter)], [], [], false),
            ReadAt,
            new("PCH", ParkersInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.PdfContent, LetterLabel, letter)], [], [], RequiresOcr: false, IsIncomplete: true),
            ReadAt,
            new("PARKERS", ParkersInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
    }

    [Fact]
    public void TheDesktopReportLetterClassifiesANewInspectionInstruction()
    {
        var read = Read(SampleLetter());
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("PARKERS").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);
        Assert.True(Predicate(classification, "instruction.explicit-inspection"));
        Assert.False(Predicate(classification, "instruction.explicit-audit"));
    }

    [Fact]
    public void AStaffForwardedDesktopReportLetterRoutesAndClassifiesAsInspection()
    {
        const string forwardedBody =
            "Please process this instruction.\n\nFrom: handler@parkers-solicitors.co.uk\nSent: Tuesday, 9 September 2031 09:00\nTo: engineers@collisionengineers.co.uk\nSubject: AB1-1_CD - Mr Ainsley Example - LOI\n\nHi,\nPlease find attached the letter of instructions.";
        var read = Read(SampleLetter()) with
        {
            Content =
            [
                new(IntakeEvidenceSource.EmailBody, "parkers-forward.msg, message body", forwardedBody),
                new(IntakeEvidenceSource.PdfContent, LetterLabel, SampleLetter())
            ],
            TransportEvidence =
            [
                new(IntakeEvidenceSource.Sender, "staff@collisionengineers.co.uk"),
                new(IntakeEvidenceSource.Subject, "FW: AB1-1_CD - Mr Ainsley Example - LOI"),
                // The source reader adds this from the staff forward's header.
                new(IntakeEvidenceSource.Sender, "handler@parkers-solicitors.co.uk",
                    IntakeSenderIdentityKind.InlineForwardedOriginal,
                    "parkers-forward.msg, inline forwarded-message header")
            ]
        };

        var route = new PrincipalMailRoutePolicy().Evaluate(read);
        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("PARKERS", route.SelectedRoute?.PrincipalCode);

        var (selection, _) = SelectAndExtract(read);
        var classification = new PrincipalMailClassificationPolicy("PARKERS").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);
    }

    [Fact]
    public void ALetterWithoutTheInstructingSentenceProvesNoWork()
    {
        var letter = string.Join('\n', SampleLetter()
            .Split('\n')
            .Where(line => !line.Contains("instruct you to prepare", StringComparison.Ordinal)
                && !line.Contains("a Desktop Report as to", StringComparison.Ordinal)));
        var read = Read(letter);
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("PARKERS").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Unclassified, classification.Outcome);
        Assert.False(Predicate(classification, "instruction.explicit-inspection"));
    }

    [Fact]
    public void TheSentenceIsParkersTellAlone()
    {
        var read = Read(SampleLetter());
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("PHOUSE").Classify(read, selection.InstructionContent);

        Assert.False(Predicate(classification, "instruction.explicit-inspection"));
    }

    [Fact]
    public void AReplyCarryingTheLetterStaysReplyContext()
    {
        const string subject = "RE: AB1-1_CD - Mr Ainsley Example - LOI";
        var read = Read(SampleLetter()) with
        {
            TransportEvidence =
            [
                new(IntakeEvidenceSource.Sender, "handler@parkers-solicitors.co.uk"),
                new(IntakeEvidenceSource.Subject, subject)
            ],
            RootEmail = new IntakeEmailSummary(
                "handler@parkers-solicitors.co.uk", null, [], [], [], subject,
                "Following up on our earlier email", [], null, null, ["<earlier@parkers-solicitors.co.uk>"])
        };
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("PARKERS").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Unclassified, classification.Outcome);
        Assert.True(Predicate(classification, "subject.reply-context"));
    }

    private static bool Predicate(MailClassificationResult result, string key) =>
        result.Predicates.Single(predicate => predicate.Key == key).Matched;

    [Fact]
    public void AnAcceptedParkersSenderTakesTheRoute()
    {
        var route = new PrincipalMailRoutePolicy().Evaluate(new(IntakeSourceReadStatus.Readable, [],
            [new(IntakeEvidenceSource.Sender, "handler@parkers-solicitors.co.uk")], [], RequiresOcr: false));

        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("PARKERS", route.SelectedRoute?.PrincipalCode);
        Assert.Equal(MailRouteKind.DirectPrincipal, route.SelectedRoute?.Kind);
    }

    private static string SampleLetter() => Letter(
        "AB1-1/CD", "Mr Ainsley Example", "AB12 CDE", "Tesla Model Y (Dual Motor) Long Range Auto", "13 August 2031");

    private static string Letter(string reference, string client, string registration, string model, string accidentDate)
    {
        string[] lines =
        [
            "   Head Office",
            "1 Example Road, Exampletown, EX1 1AA",
            "T: + 44 (0) 100 000 0000",
            "W: parkers-solicitors.co.uk ",
            "Parkers Solicitors is a trading style of Parkers Solicitors Limited a company registered in England & Wales.",
            "Dear Sirs ",
            $"Re:  Our Client : {client} ",
            $"Our Car Reg : {registration} ",
            $"Our  Model  : {model} ",
            $"Accident Dated : {accidentDate}   ",
            "Location  : Example Garage, 2 Test Street,                                       ",
            "Testtown, TT1 1AA ",
            "Telephone : 0700 000 0000 ",
            "Desktop Report ",
            "_________________________________________________________________ ",
            "We act for the above named Client. ",
            "In reliance upon our exchange of emails, we write to instruct you to prepare",
            "a Desktop Report as to the repair costs/replacement cost valuation within 48 hours of these instructions. ",
            "Yours sincerely ",
            "For PARKERS SOLICITORS LIMITED ",
            "Miss A Handler ",
            "Collision Engineers ",
            "By EMAIL to: engineers@collisionengineers.co.uk",
            $"Our Ref:    {reference}",
            "Date: 9 September 2031  "
        ];
        return string.Join('\n', lines);
    }

    private static IntakeSourceReadResult Read(string letter) => new(
        IntakeSourceReadStatus.Readable,
        [
            new(IntakeEvidenceSource.EmailBody, "parkers.msg, message body", "Hi,\nPlease find attached the letter of instructions.\nThank you.\nKind regards,\nA Handler"),
            new(IntakeEvidenceSource.PdfContent, LetterLabel, letter)
        ],
        [
            new(IntakeEvidenceSource.Sender, "handler@parkers-solicitors.co.uk"),
            new(IntakeEvidenceSource.Subject, "AB1-1_CD - Mr Ainsley Example - LOI")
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
        Assert.Equal("PARKERS", selection.Policy!.PrincipalCode);
        Assert.Equal(LetterLabel, Assert.Single(selection.InstructionContent).SourceLabel);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent }, ReadAt,
            new("PARKERS", ParkersInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (selection, result);
    }
}
