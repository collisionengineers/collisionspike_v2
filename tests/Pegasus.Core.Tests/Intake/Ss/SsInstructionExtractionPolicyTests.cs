using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Ss;

/// <summary>
/// Savas &amp; Savage's two Word templates as the legacy Word reader returns
/// them: the "Initial Instructions" letter (a lone file reference on its first
/// line, tab-separated labelled lines) and the "Inspection Request Sheet" (a
/// table of label and value cells). Every value is invented.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class SsInstructionExtractionPolicyTests
{
    private static readonly DateTimeOffset ReadAt = new(2031, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private const string DocumentLabel = "ss.msg, attachment 2: Letter to Engineer.DOC";

    private static readonly string[] ExtractedFieldNames =
    [
        "Claimant name", "Claim reference", "Vehicle registration", "Incident date",
        "Vehicle make", "Vehicle model", "Claimant address"
    ];

    [Theory]
    [InlineData("SA/TM/BKE/10001/Example", "Ms Ainsley Example", "7th April 2031", "Ford", "Ranger", "AB12 CDE", "AB12CDE", "2031-04-07")]
    [InlineData("SA/ATH/JER/10002/Sample", "Mrs Bea Sample", "18th February 2031", "Audi", "A3", "cd34 efg", "CD34EFG", "2031-02-18")]
    [InlineData("SA/TM/KK/10003/Trial", "Mr Cy Trial", "1st September 2031", "Nissan", "Navara", "EF56 GHJ", "EF56GHJ", "2031-09-01")]
    public void EachLetterSelectsSsAndExtractsEveryField(
        string reference,
        string client,
        string accident,
        string make,
        string model,
        string vehicleRegistration,
        string registration,
        string incidentDate)
    {
        var read = Read(Letter(reference, client, accident, make, model, vehicleRegistration));

        var (selection, result) = SelectAndExtract(read);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Equal(SsInstructionExtractionPolicy.LetterVariantKey, Assert.Single(selection.MatchedVariantKeys));
        AssertExtracted(result, draft, reference, client, make, model, registration, incidentDate);
        Assert.Equal("1 Test Road, Testtown, TT1 1AA.", draft.ClaimantAddress);
    }

    [Theory]
    [InlineData("SA/TM/BKE/10004/Example", "Mr Ainsley Example", "11/02/2031", "Ford", "Transit", "yp68 ncy", "YP68NCY", "2031-02-11")]
    [InlineData("SA/ATH/BKE/10005/Sample", "Mrs Bea Sample", "23/09/2031", "Vauxhall", "Vivaro", "EF56 GHJ", "EF56GHJ", "2031-09-23")]
    public void EachSheetSelectsSsAndReadsItsCells(
        string reference,
        string client,
        string accident,
        string make,
        string model,
        string vehicleRegistration,
        string registration,
        string incidentDate)
    {
        var read = Read(Sheet(reference, client, accident, make, model, vehicleRegistration));

        var (selection, result) = SelectAndExtract(read);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Equal(SsInstructionExtractionPolicy.SheetVariantKey, Assert.Single(selection.MatchedVariantKeys));
        Assert.Equal(
            ExtractedFieldNames.Where(name => name != "Claimant address").Order(StringComparer.Ordinal),
            result.Fields.Where(field => field.SuggestedValue is not null).Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Empty(result.MissingFields);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(client, draft.ClaimantName);
        Assert.Equal(make, draft.VehicleMake);
        Assert.Equal(model, draft.VehicleModel);
        Assert.Equal(registration, draft.VehicleRegistration);
        Assert.Equal(DateOnly.ParseExact(incidentDate, "yyyy-MM-dd", CultureInfo.InvariantCulture), draft.DateOfIncident);
        Assert.Null(draft.ClaimantAddress);
        Assert.Equal(
            IntakeLocatorKind.TableCell,
            Assert.Single(Field(result, "Claim reference").Candidates).Locator!.Kind);
    }

    [Theory]
    [InlineData("savasandsavage.co.uk")]
    [InlineData("Our Client")]
    [InlineData("Accident on")]
    [InlineData("Vehicle Registration")]
    public void ALetterMissingARequiredSignalIsNotSelected(string signal)
    {
        // Signals match case-insensitively, so every printed line carrying the
        // signal goes.
        var letter = string.Join('\n', SampleLetter()
            .Split('\n')
            .Where(line => !line.Contains(signal, StringComparison.OrdinalIgnoreCase)));

        var selection = SelectPolicy(Read(letter));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "SS");
    }

    [Theory]
    [InlineData("Connexus Vehicle Assessors")]
    [InlineData("Exclusive Vehicle Assessors")]
    public void ANegativeSignalRefusesTheLetter(string firm)
    {
        var selection = SelectPolicy(Read($"{SampleLetter()}\n{firm}"));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain(selection.Matches, policy => policy.PrincipalCode == "SS");
    }

    [Fact]
    public void ADocumentWithTheDomainAloneIsNotASavasAndSavageInstruction()
    {
        // The domain alone is in any message the firm signs; a template variant
        // must hold as well.
        var selection = SelectPolicy(Read("Please see the attached.\nKind regards\nA Handler\nhandler@savasandsavage.co.uk"));

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
    }

    [Fact]
    public void ExtractionRefusesAnotherPrincipalAndIncompleteContent()
    {
        var policy = new SsInstructionExtractionPolicy();
        var letter = SampleLetter();

        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.DocumentContent, DocumentLabel, letter)], [], [], false),
            ReadAt,
            new("PCH", SsInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
        Assert.Throws<ArgumentException>(() => policy.Extract(
            new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.DocumentContent, DocumentLabel, letter)], [], [], RequiresOcr: false, IsIncomplete: true),
            ReadAt,
            new("SS", SsInstructionExtractionPolicy.DocumentProfileKeyValue, 1)));
    }

    [Fact]
    public void TheLettersInstructToInspectSentenceClassifiesANewInspectionInstruction()
    {
        var read = Read(SampleLetter());
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("SS").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);
    }

    [Fact]
    public void TheSheetNamesNoWorkAndWaitsForStaff()
    {
        var read = Read(Sheet("SA/TM/BKE/10004/Example", "Mr Ainsley Example", "11/02/2031", "Ford", "Transit", "AB12 CDE"));
        var (selection, _) = SelectAndExtract(read);

        var classification = new PrincipalMailClassificationPolicy("SS").Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Unclassified, classification.Outcome);
    }

    [Fact]
    public void AnAcceptedSsSenderTakesTheRoute()
    {
        var route = new PrincipalMailRoutePolicy().Evaluate(new(IntakeSourceReadStatus.Readable, [],
            [new(IntakeEvidenceSource.Sender, "handler@savasandsavage.co.uk")], [], RequiresOcr: false));

        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("SS", route.SelectedRoute?.PrincipalCode);
        Assert.Equal(MailRouteKind.DirectPrincipal, route.SelectedRoute?.Kind);
    }

    private static void AssertExtracted(
        InstructionExtractionResult result,
        InstructionDraft draft,
        string reference,
        string client,
        string make,
        string model,
        string registration,
        string incidentDate)
    {
        Assert.Empty(result.MissingFields);
        Assert.Equal(
            ExtractedFieldNames.Order(StringComparer.Ordinal),
            result.Fields.Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.All(result.Fields, field => Assert.False(field.HasConflict));
        Assert.Equal("SS", draft.SuggestedPrincipalCode);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(client, draft.ClaimantName);
        Assert.Equal(make, draft.VehicleMake);
        Assert.Equal(model, draft.VehicleModel);
        Assert.Equal(registration, draft.VehicleRegistration);
        Assert.Equal(DateOnly.ParseExact(incidentDate, "yyyy-MM-dd", CultureInfo.InvariantCulture), draft.DateOfIncident);
        Assert.Null(draft.InspectionAddress);
    }

    private static string SampleLetter() => Letter(
        "SA/TM/BKE/10001/Example", "Ms Ainsley Example", "7th April 2031", "Ford", "Ranger", "AB12 CDE");

    private static string Letter(string reference, string client, string accident, string make, string model, string registration)
    {
        string[] lines =
        [
            $"\t{reference} ",
            "\t ",
            "\t16th April 2031 ",
            "Collision Engineers",
            "1 Example Street",
            "Exampletown",
            "EX1 1AA",
            "BY FAX & POST:\t ",
            "Dear Sirs",
            $"Our Client :\t{client}",
            $"Accident on :\t{accident} ",
            "We write to instruct you to inspect our above named client’s vehicle. The details are as follows;",
            "Clients Address:\t 1 Test Road, Testtown, TT1 1AA.",
            "Telephone Numbers:\t   07000 000 000",
            $"Vehicle Make:\t\t{make} \t\t",
            $"Vehicle Model\t:\t{model}",
            $"Vehicle Registration:\t{registration} ",
            "Would you please contact the client to establish where the vehicle is being held.",
            "Yours sincerely",
            "Mr A Handler ",
            "handler@savasandsavage.co.uk "
        ];
        return string.Join('\n', lines);
    }

    private static IntakeContentFragment[] Sheet(
        string reference, string client, string accident, string make, string model, string registration)
    {
        (string Label, string Value)[] rows =
        [
            ("Company Name", "Savas & Savage Solicitors Ltd"),
            ("File Ref No.", reference),
            ("File Handler Email", "handler@savasandsavage.co.uk"),
            ("Client or Third Party", client),
            ("Vehicle Make", make),
            ("Vehicle Model", model),
            ("Registration No.", registration),
            ("Vehicle Location", "Please confirm with client"),
            ("Accident Date", accident),
            ("Area of Damage", "Please confirm with client")
        ];
        var cells = rows.SelectMany((row, index) => new[]
        {
            Cell(index + 1, 1, row.Label),
            Cell(index + 1, 2, row.Value)
        });
        var flattened = string.Join('\t', rows.Select(row => $"{row.Label}\t{row.Value}"));
        return [new(IntakeEvidenceSource.DocumentContent, DocumentLabel, flattened), .. cells];
    }

    private static IntakeContentFragment Cell(int row, int column, string text) => new(
        IntakeEvidenceSource.DocumentContent,
        $"{DocumentLabel}, table 1 row {row} column {column}",
        text,
        IntakeSourceLocator.ForCell(1, row, column));

    private static IntakeSourceReadResult Read(string letter) =>
        Read(new IntakeContentFragment[] { new(IntakeEvidenceSource.DocumentContent, DocumentLabel, letter) });

    private static IntakeSourceReadResult Read(IntakeContentFragment[] document) => new(
        IntakeSourceReadStatus.Readable,
        [new(IntakeEvidenceSource.EmailBody, "ss.msg, message body", "Please see attached.\nKind regards\nA Handler"), .. document],
        [
            new(IntakeEvidenceSource.Sender, "handler@savasandsavage.co.uk"),
            new(IntakeEvidenceSource.Subject, "Our Client: Ms Ainsley Example Our Ref: SA/TM/BKE/10001/Example")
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
        Assert.Equal("SS", selection.Policy!.PrincipalCode);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent }, ReadAt,
            new("SS", SsInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        return (selection, result);
    }

    private static InstructionReviewField Field(InstructionExtractionResult result, string name) =>
        Assert.Single(result.Fields, field => field.Name == name);
}
