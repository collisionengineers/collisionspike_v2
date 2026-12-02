using System.Security.Cryptography;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Dfd;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class DfdInstructionExtractionPolicyTests
{
    [ReferencePackTheory]
    [Trait("Category", "Corpus")]
    [InlineData("3963d0e94ba1-DFD_01.pdf.txt", "DFD 01.pdf", "a8eebc6d0c4088cd8d7a1ccff8dc690a5f8a13c96457d1bc04b1aed7b4930782", "RJP/81517", "Samantha Wilson", "2026-04-28", "LS69OYW", "TBC", "TPV reverses into our o/s from a side road", "DFD")]
    [InlineData("7b34209b42ae-DFD_02.pdf.txt", "DFD 02.pdf", "10f47df9a02a19c111e0ad07d9f739e904b4665fbe8a452640f4f7a1814fb72d", "RJP/81516", "Henry Jones", "2026-04-29", "YS19OUA", "Car 2 Go", "TP pulls from side road into our path", "Car 2 Go")]
    [InlineData("1e59ede6a8e1-DFD_03.pdf.txt", "DFD 03.pdf", "bc276820f055a184e8ca0f977b59e5bcdeb703ed15ebff24772f24511d0760d1", "RJP/81513", "Farid Erfani", "2026-04-24", "DA17PGO", "SMC", "TP pulls onto roundabout into our rear n/s", "SMC")]
    [InlineData("dfb9201274d6-DFD_04.pdf.txt", "DFD 04.pdf", "6b27e492c18fbb4fde08ec059acbc3a79a18e2db4fa5036dfbae32224d96744b", "RJP/81509", "Ali Abdul", "2026-04-14", "KJ17HHR", "Whippendell Road, Watford", "Hit whilst parked", "DFD")]
    [InlineData("30d1d453e4fd-DFD_05.pdf.txt", "DFD 05.pdf", "ee4fab522c6f4bb5b3fbc693f405ac6282aa166d9af5bf9868f0f9a0d728019d", "RJP/81508", "Alan Joseph", "2026-04-01", "GV12RHF", "SMC", "Parked car we are passing opens door into out path", "SMC")]
    public void RecordedFormFieldsRemainGeometryBound(string extractedFile, string originalFile, string sha256,
        string reference, string claimant, string incidentDate, string registration,
        string location, string circumstances, string source)
    {
        var root = ReferencePack.Root();
        _ = File.ReadAllText(Path.Combine(root, "astra_output", "extractions", "text", extractedFile));
        var original = File.ReadAllBytes(Path.Combine(root, "principal-docs", "original-mapper-instruction-corpus", originalFile));
        Assert.Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(original)));
        var result = Extract(reference, claimant, incidentDate, registration, location, circumstances, source);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(claimant, draft.ClaimantName);
        Assert.Equal(incidentDate, Date(draft.DateOfIncident));
        Assert.Equal(registration, draft.VehicleRegistration);
        Assert.Equal(location, draft.InspectionAddress);
        Assert.Equal(circumstances, draft.AccidentCircumstances);
        Assert.Equal(source, Field(result, "Claim source").SuggestedValue);
        Assert.All(result.Fields.SelectMany(field => field.Candidates), candidate => Assert.Equal(IntakeLocatorKind.FormField, candidate.Locator!.Kind));
        Assert.Equal("Text4", Assert.Single(Field(result, "Claim reference").Candidates).Locator!.FormField);
        Assert.Null(draft.VehicleMake);
        Assert.Null(draft.VehicleModel);
        Assert.Null(draft.InspectionDate);
        Assert.Null(draft.VatStatus);
    }

    /// <summary>
    /// The live template (receipts of 6 and 9 November 2026): the accident
    /// date is form field Text16, which version 1 read as Additional information
    /// while looking for a Text7 the form no longer has.
    /// </summary>
    [Fact]
    public void TheLiveFormsAccidentDateIsTheIncidentDate()
    {
        var result = ExtractLiveForm(("Text16", "5/11/26"), ("Text17", "6/11/26"));

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal(new DateOnly(2026, 11, 5), draft.DateOfIncident);
        Assert.Equal("Text16", Assert.Single(Field(result, "Incident date").Candidates).Locator!.FormField);
        Assert.DoesNotContain("Incident date", result.MissingFields);
    }

    [Fact]
    public void TheDateInstructedIsNeitherAFieldNorAdditionalInformation()
    {
        var result = ExtractLiveForm(("Text16", "5/11/26"), ("Text17", "6/11/26"));

        var additional = Field(result, "Additional information");
        Assert.Null(additional.SuggestedValue);
        Assert.Empty(additional.Candidates);
        Assert.False(additional.HasConflict);
        // The boundaries stop neighbouring values; they are not fields of the instruction.
        Assert.Equal(
            new DfdInstructionExtractionPolicy().FieldRoles.Keys.Order(StringComparer.Ordinal).ToArray(),
            result.Fields.Select(field => field.Name).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void AdditionalInformationReadsItsOwnBoxAlone()
    {
        var result = ExtractLiveForm(("Text15", "Keys are with the garage."), ("Text16", "5/11/26"), ("Text17", "6/11/26"));

        var additional = Field(result, "Additional information");
        Assert.Equal("Keys are with the garage.", additional.SuggestedValue);
        Assert.False(additional.HasConflict);
    }

    /// <summary>
    /// The form prints "(Below is optional)" under the contact field. With the
    /// field blank, the page-text fallback must stop at that line rather than
    /// read it as the claimant's contact.
    /// </summary>
    [Fact]
    public void ABlankContactFieldDoesNotReadTheOptionalSectionNote()
    {
        var result = ExtractLiveForm(("Text16", "5/11/26"));

        var contact = Field(result, "Claimant contact");
        Assert.Null(contact.SuggestedValue);
        Assert.Empty(contact.Candidates);
    }

    [Fact]
    public void TheEarlierTemplatesText7StillReadsTheIncidentDate()
    {
        var result = ExtractLiveForm(("Text7", "28/04/2026"));

        Assert.Equal(new DateOnly(2026, 4, 28), Assert.IsType<InstructionDraft>(result.InstructionDraft).DateOfIncident);
    }

    private static InstructionExtractionResult Extract(params string[] values)
    {
        string[] names = ["Text4", "Text6", "Text16", "Text8", "Text10", "Text11", "Text13"];
        var fields = names.Zip(values, (name, value) => new IntakeContentFragment(
            IntakeEvidenceSource.PdfContent, $"DFD form field {name}", value, IntakeSourceLocator.ForFormField(name, 1))).ToArray();
        return new DfdInstructionExtractionPolicy().Extract(
            new(IntakeSourceReadStatus.Readable, fields, [], [], RequiresOcr: false),
            new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero), new("DFD", DfdInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
    }

    private static InstructionExtractionResult ExtractLiveForm(params (string Name, string Value)[] furtherFields) =>
        new DfdInstructionExtractionPolicy().Extract(
            new(IntakeSourceReadStatus.Readable, DfdLiveFormFixture.Content(furtherFields), [], [], RequiresOcr: false),
            new(2026, 11, 9, 12, 0, 0, TimeSpan.Zero), new("DFD", DfdInstructionExtractionPolicy.DocumentProfileKeyValue, 1));

    private static InstructionReviewField Field(InstructionExtractionResult result, string name) => Assert.Single(result.Fields, field => field.Name == name);
    private static string? Date(DateOnly? value) => value?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
