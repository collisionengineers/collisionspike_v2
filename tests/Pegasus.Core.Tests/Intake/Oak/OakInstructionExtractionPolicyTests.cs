using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Oak;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed partial class OakInstructionExtractionPolicyTests
{
    [ReferencePackTheory]
    [Trait("Category", "Corpus")]
    [InlineData("1a271f062d95-OAK_01.DOC.txt", "OAK 01.DOC", "2253a09ce674ef3e52548694f14d9b00e989789212acb210f4766ecd35979da7", "TJD/GRAHAM/S486562.001", "Mr Sam Graham", "B24SRG", null, "17 Powdermill Brae, Gorebridge, EH23 4HX", "CL in the left lane of a roundabout then TP moved into CL's lane and hit CL's vehicle..", "O'malley Recovery")]
    [InlineData("e06eeacbd66a-OAK_02.DOC.txt", "OAK 02.DOC", "22395559092263e89dd7440e61e26521a0f693e87355ccdaf5f64bae77b06d4e", "TJD/PACHLA/S486035.001", "Ms Anna Pachla", "EN18KEJ", null, "19 J Annandale Street, Edinburgh, EH21 7AH", "Client was driving her Taxi in the left lane. TP was going in same direction in right hand lane. Suddenly TP changed into the clients lane and collided with the clients vehicle. She thinks his intention was to turn left..", "Hfdrz Ltd Taxi")]
    [InlineData("542cc4a722c6-OAK_03.DOC.txt", "OAK 03.DOC", "c48c8702830036066d21ddacc9f3d224a0bfe5db15d5d68ad45d76a42a46f19a", "JAA/MORGAN/S486439.001", "Mr Lewis Morgan", "CV68OVM", null, "41 Moffat Crescent, Lochgelly, KY5 9NY", "CL stationary on the road due to traffic when the oncoming TP hit CL's vehicle and proceed down the road.", "Wilson Breakdown Recovery")]
    [InlineData("4b7a89910814-OAK_04.DOC.txt", "OAK 04.DOC", "191ac025ab19d0174375e8bf831ea6083f1ed2ef61be182e4055fe01cd5cfaa2", "GHE/BUTT/S486424.001", "Mr Mohammad Butt", "SG12BLS", "TOYOTA YARIS VVT-I SR", "15 Greenacres Drive, Glasgow, G53 7BB", "that our client was proceeding correctly through a green light at a cross road when the defendant ran a red light, cutting across them to turn right, colliding with our client’s vehicle.", "Undent It")]
    [InlineData("acb244aa252f-OAK_05.DOC.txt", "OAK 05.DOC", "70424671cf11e236e570db5bf0f806a23499d7d663f857f0a2c73c67e3c89b41", "JPS/O'DONNELL/S486079.001", "Mr James O'Donnell", "MF17WYH", null, "99 Littleton Park, Barrhead, Glasgow, G78 2FA", "Clients was progressing down the narrow road as the tp initially was stationary in the passing place (photos attached). Tp all of a sudden pulled out of the passing place giving the client no where to go and colliding with the side of clients vehicle also pushing the vehicle into the hedges..", "Spray Tek Accident Repair Centre Ltd")]
    public void RecordedHeadersAndInstructionBlocksRemainRoleAligned(
        string extractedFile,
        string originalFile,
        string originalSha256,
        string reference,
        string claimant,
        string registration,
        string? model,
        string address,
        string circumstances,
        string source)
    {
        var root = ReferencePack.Root();
        var text = File.ReadAllText(Path.Combine(root, "astra_output", "extractions", "text", extractedFile));
        var original = File.ReadAllBytes(Path.Combine(
            root, "principal-docs", "original-mapper-instruction-corpus", originalFile));
        Assert.Equal(originalSha256, Convert.ToHexStringLower(SHA256.HashData(original)));

        var result = Extract(StructuredRead(text));
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(claimant, draft.ClaimantName);
        Assert.Equal(registration, draft.VehicleRegistration);
        Assert.Null(draft.VehicleMake);
        Assert.Equal(model, draft.VehicleModel);
        Assert.Equal(address, draft.InspectionAddress);
        Assert.Equal(circumstances, draft.AccidentCircumstances);
        Assert.Equal(source, Field(result, "Source").SuggestedValue);
        Assert.Equal(source, Field(result, "Introducer").SuggestedValue);
        Assert.Equal("T1R1C3", Assert.Single(Field(result, "Claim reference").Candidates).Locator!.Cell);
        Assert.Equal(IntakeLocatorKind.TableCell,
            Assert.Single(Field(result, "Claim reference").Candidates).Locator!.Kind);
        Assert.Null(draft.InspectionDate);
        Assert.Null(draft.VatStatus);
    }

    [Fact]
    public void SequentialFlattenedHeaderValuesFailClosed()
    {
        var text = """
            Our Ref:
            Your Ref:
            Date:
            TJD/GRAHAM/S486562.001
            05/05/26
            URGENT VEHICLE INSPECTION REQUIRED
            Dear Sirs
            Our Client: Mr Sam Graham
            Accident: 5th May 2026
            Client reg: B24 SRG
            Client model: ,
            Yours sincerely
            Oakwood Scotland Solicitors Limited
            """;

        var result = Extract(Read(text));
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Null(draft.ClaimNumber);
        Assert.Empty(Field(result, "Claim reference").Candidates);
        Assert.Equal("Mr Sam Graham", draft.ClaimantName);
        Assert.Equal("B24SRG", draft.VehicleRegistration);
        Assert.Null(draft.VehicleModel);
    }

    [Fact]
    public void GenericTotalLossLanguageRemainsRequestedWorkNotOutcome()
    {
        var text = """
            Dear Sirs
            Our Client: Mr Mohammad Butt
            Accident: 3rd May 2026
            Client reg: SG12 BLS
            Client model: TOYOTA YARIS VVT-I SR
            Source: Undent It
            Please arrange an inspection of my client’s vehicle as soon as possible and provide a report detailing the damage sustained, costs of repair or cost of replacement if beyond repair.
            The introducer is called Undent It.
            Yours sincerely
            Oakwood Scotland Solicitors Limited
            """;

        var result = Extract(Read(text));

        Assert.Contains("cost of replacement if beyond repair", Field(result, "Requested work").SuggestedValue);
        Assert.DoesNotContain(result.Fields, field => field.Name.Contains("outcome", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Evidence, item =>
            item.Finding == IntakeEvidenceFinding.ExtractedField
            && item.Signal.Contains("outcome", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// R1370: Oakwood writes an introducer's initials with full stops. A full
    /// stop inside the name is kept, and the one that ends the sentence is
    /// not, so the name is not cut to its first letter.
    /// </summary>
    [Theory]
    [InlineData("rta-recovery", "R.t.a Recovery And Storage Ltd")]
    [InlineData("ma-bodyshop", "M.a Bodyshop Ltd")]
    public void TheIntroducerKeepsAFullStopInsideItsName(string row, string introducer)
    {
        Assert.NotEmpty(row);
        var text = $"""
            Dear Sirs
            Our Client: Mr Mohammad Butt
            Accident: 3rd May 2026
            Client reg: SG12 BLS
            Client model: TOYOTA YARIS VVT-I SR
            Source: {introducer}
            Please arrange an inspection of my client’s vehicle as soon as possible.
            The introducer is called {introducer}.
            Yours sincerely
            Oakwood Scotland Solicitors Limited
            """;

        var result = Extract(Read(text));

        Assert.Equal(introducer, Field(result, "Introducer").SuggestedValue);
    }

    [Fact]
    public void SelectorUsesDocumentEvidenceWithoutSenderRouteActivation()
    {
        var read = Read("""
            Dear Sirs
            Our Client: Mr Sam Graham
            Client reg: B24 SRG
            Client model: ,
            Oakwood Scotland Solicitors Limited
            """);

        var selection = new InstructionExtractionPolicySelector([new OakInstructionExtractionPolicy()])
            .Select(read, InstructionDocumentSignature.InstructionRole);

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("OAK", selection.Policy!.PrincipalCode);
    }

    [Fact]
    public void TheLiveLetterSelectsExtractsAndClassifiesAnInspection()
    {
        // Invented values in the layout the reader gives Oakwood's
        // "Engineer - Letter - Instructions.DOC" (RTF in a .DOC): the header
        // table prints tab-separated in the body and its cells are emitted
        // under the document's own label, so the aligned reference cell and
        // the letter are one document for the selector (#1834).
        const string label = "uploaded Oakwood Scotland Solicitors- Instructions.eml, attachment 1: Engineer - Letter - Instructions.DOC";
        var read = new IntakeSourceReadResult(IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.DocumentContent, label, """
                    Collision Engineers	
                    	
                    Our Ref:
                    Your Ref:
                    Date:
                    	

                    ABC/EXAMPLE/S500000.001
                     
                    09/11/26 	
                    URGENT VEHICLE INSPECTION REQUIRED

                    Dear Sirs

                    Our Client:	Mr Ainsley Example
                    Accident:	5th November 2026
                    Client reg:	AB12 CDE
                    Client model:	, 
                    Source:	Example Accident Repair Centre 

                    I act on behalf of the above named client in the recovery of damages resulting from an accident which occurred on the above date. 

                    The circumstances of the accident are Client was stationary at traffic lights when the third party ran into the rear of the vehicle.

                    Please arrange an inspection of my client’s vehicle as soon as possible and provide a report detailing the damage sustained, costs of repair or cost of replacement if beyond repair. 

                    The introducer is called Example Accident Repair Centre. 

                    I have advised my client of your instruction. Please make arrangements for the inspection with my client. Mr Ainsley Example is available at:

                    Address:	1 Example Street 
                    	Glasgow 
                    	G1 1AA 
                    	 
                     
                    Mobile Tel:	07000 000000  

                    Finally having regard to your reasonable fees, I hereby confirm that this firm will be responsible for the same in accordance with our agreement. 

                    Yours sincerely

                    A Handler
                    Oakwood Scotland Solicitors Limited
                    """),
                new(IntakeEvidenceSource.DocumentContent, $"{label}, table 1 row 1 column 1", "Collision Engineers",
                    IntakeSourceLocator.ForCell(1, 1, 1)),
                new(IntakeEvidenceSource.DocumentContent, $"{label}, table 1 row 1 column 2", "Our Ref:\nYour Ref:\nDate:",
                    IntakeSourceLocator.ForCell(1, 1, 2)),
                new(IntakeEvidenceSource.DocumentContent, $"{label}, table 1 row 1 column 3", "ABC/EXAMPLE/S500000.001\n \n09/11/26",
                    IntakeSourceLocator.ForCell(1, 1, 3))
            ],
            [new(IntakeEvidenceSource.Sender, "handler@oakwoodsolicitors.co.uk"),
             new(IntakeEvidenceSource.Subject, "Oakwood Scotland Solicitors- Instructions")],
            [], RequiresOcr: false);
        var policies = typeof(IInstructionExtractionPolicy).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IInstructionExtractionPolicy).IsAssignableFrom(type))
            .Select(type => (IInstructionExtractionPolicy)Activator.CreateInstance(type)!)
            .ToArray();

        var selection = new InstructionExtractionPolicySelector(policies).Select(read, InstructionDocumentSignature.InstructionRole);
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("OAK", selection.Policy!.PrincipalCode);

        var result = selection.Policy.Extract(read with { Content = selection.InstructionContent },
            new(2026, 11, 9, 12, 0, 0, TimeSpan.Zero),
            new("OAK", OakInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        Assert.Equal(InstructionPolicyApplicability.Applicable, result.Applicability);
        Assert.Empty(result.MissingFields);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal("ABC/EXAMPLE/S500000.001", draft.ClaimNumber);
        Assert.Equal("T1R1C3", Assert.Single(Field(result, "Claim reference").Candidates).Locator!.Cell);
        Assert.Equal("Mr Ainsley Example", draft.ClaimantName);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Null(draft.VehicleModel);
        Assert.Equal(new DateOnly(2026, 11, 5), draft.DateOfIncident);
        Assert.Equal("1 Example Street, Glasgow, G1 1AA", draft.InspectionAddress);
        Assert.Equal(
            "Client was stationary at traffic lights when the third party ran into the rear of the vehicle.",
            draft.AccidentCircumstances);
        Assert.Equal("Example Accident Repair Centre", Field(result, "Source").SuggestedValue);
        Assert.Equal("Example Accident Repair Centre", Field(result, "Introducer").SuggestedValue);

        var classification = new PrincipalMailClassificationPolicy("OAK").Classify(read, selection.InstructionContent);
        Assert.Equal(MailClassificationOutcome.Classified, classification.Outcome);
        Assert.Equal(MailCategory.NewInstruction, classification.Category);
        Assert.Equal(CaseType.Inspection, classification.CaseType);
    }

    private static InstructionExtractionResult Extract(IntakeSourceReadResult read) =>
        new OakInstructionExtractionPolicy().Extract(
            read,
            new(2026, 5, 6, 12, 0, 0, TimeSpan.Zero),
            new("OAK", OakInstructionExtractionPolicy.DocumentProfileKeyValue, 1));

    private static IntakeSourceReadResult StructuredRead(string text)
    {
        var header = HeaderTableRegex().Match(text);
        Assert.True(header.Success, "The recorded OAK extraction no longer contains its header table.");
        return Read(
            text,
            new(IntakeEvidenceSource.DocumentContent, "OAK header labels", "Our Ref:\nYour Ref:\nDate:",
                IntakeSourceLocator.ForCell(1, 1, 2)),
            new(IntakeEvidenceSource.DocumentContent, "OAK header values", header.Groups["values"].Value,
                IntakeSourceLocator.ForCell(1, 1, 3)));
    }

    private static IntakeSourceReadResult Read(string text, params IntakeContentFragment[] structured) => new(
        IntakeSourceReadStatus.Readable,
        [new(IntakeEvidenceSource.DocumentContent, "OAK instruction.DOC", text), .. structured],
        [],
        [],
        RequiresOcr: false);

    private static InstructionReviewField Field(InstructionExtractionResult result, string name) =>
        Assert.Single(result.Fields, field => field.Name == name);

    [GeneratedRegex(@"(?ms)^\|\s*Our Ref:\s*Your Ref:\s*Date:\s*\|\s*(?<values>.+?)\s*\|\s*^URGENT VEHICLE", RegexOptions.CultureInvariant, 100)]
    private static partial Regex HeaderTableRegex();
}
