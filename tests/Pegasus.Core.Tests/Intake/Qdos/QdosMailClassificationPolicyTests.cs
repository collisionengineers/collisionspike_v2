using Pegasus.Core.Intake;
using Pegasus.Core.Cases;

namespace Pegasus.Core.Tests.Intake.Qdos;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class PrincipalMailClassificationPolicyTests
{
    [Fact]
    public void PolicyKeyAndVersionAreStable()
    {
        Assert.Equal("principal_mail_classification", PrincipalMailClassificationPolicy.Key);
        Assert.Equal(10, PrincipalMailClassificationPolicy.Version);
    }

    /// <summary>
    /// Version 4: garage allocation, repairs authorised and report chase are
    /// plain correspondence. The PAV dispute sentence sets OpensQuery and is
    /// not a category.
    /// </summary>
    [Theory]
    [InlineData(
        "garage allocation",
        "We refer to the above claim and to the instructions that were sent to you on 11 June 2026.\nPlease be advised that the garage allocated to this claim are shown below for your records:\nName\nEssex Emergency Services Ltd")]
    [InlineData(
        "repairs authorised",
        "We refer to your previous without prejudice inspection.\nWe are now able to authorise repairs. Please can you arrange this with the\r\ngarage below:\nName: John Card ARC")]
    [InlineData(
        "report chase",
        "We note that we have recently given you instructions to inspect our client's vehicle and prepare a report, however; we note that we have heard nothing further from you since then.\nPlease provide us with a copy of your report by return.")]
    public void AGeneratedOperationalNoticeIsUnclassifiedCorrespondence(string notice, string body)
    {
        Assert.NotEmpty(notice);
        var result = Classify(subject: "(EREF23) RTA on 06/06/2026 : Mr Example (Our Ref: KAD/45975/1, Vehicle: M15GGF)", body: body);

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
        Assert.False(result.OpensQuery);
    }

    [Fact]
    public void APavDisputeSetsOpensQueryAndIsNotACategory()
    {
        var result = Classify(
            subject: "(EREF23) RTA on 06/06/2026 : Mr Example (Our Ref: KAD/45975/1, Vehicle: M15GGF)",
            body: "We refer to the above claim and further to previous correspondence.\nThe client has confirmed that they do not agree with the figure for the pre-accident value of their vehicle. The client has therefore provided their comments and evidence to support an increased value.");

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
        Assert.True(result.OpensQuery);
        Assert.True(result.Predicates.Single(item => item.Key == "body.pav-dispute-letter").Matched);
    }

    [Fact]
    public void TheOperationalNoticesTogetherStayUnclassified()
    {
        var result = Classify(body:
            "Please be advised that the garage allocated to this claim are shown below for your records:\n"
            + "We are now able to authorise repairs. Please can you arrange this with the garage below:\n"
            + "we note that we have heard nothing further from you since then.");

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
        Assert.False(result.OpensQuery);
    }

    [Fact]
    public void AChaseAndADisputeTogetherAreCorrespondenceThatOpensAQuery()
    {
        var result = Classify(body:
            "we note that we have heard nothing further from you since then.\n"
            + "The client has confirmed that they do not agree with the figure for the pre-accident value of their vehicle.");

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
        Assert.True(result.OpensQuery);
    }

    [Theory]
    [InlineData("please be advised that the garage allocated to this claim are shown below for your records:")]
    [InlineData("As discussed, we have heard nothing further from you since then.")]
    [InlineData("The client does not agree with the figure for the pre-accident value of their vehicle.")]
    public void AHumanParaphraseOfANoticeIsNotTheTell(string body)
    {
        Assert.Equal(MailClassificationOutcome.Unclassified, Classify(body: body).Outcome);
    }

    [Fact]
    public void ANoticeOnAReplyThreadKeepsItsCategoryInReplyContext()
    {
        var result = Classify(
            subject: "RE: (EREF12) RTA on 15/06/2026 : Mr Example (Our Ref: SAB/46286/1, Vehicle: HN13XMO)",
            body: "we note that we have heard nothing further from you since then.");

        Assert.Null(result.Category);
        Assert.False(result.OpensQuery);
        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
    }

    [Fact]
    public void TriagePhraseInTheBodyClassifiesPreInstruction()
    {
        var result = Classify(body:
            "Triage Only Request. Please find attached our client's images.");

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.TriageRequest, result.Category);
    }

    /// <summary>
    /// MAIL-012. QDOS's other triage template carries no body phrase at all —
    /// its tell is the generated subject line. U34 was one of these: a real
    /// triage request with a photograph that matched no predicate and fell
    /// through to Unclassified. The corpus holds five of them and seven of the
    /// body-phrase kind, with no message carrying both.
    /// </summary>
    [Fact]
    public void TheGeneratedTriageSubjectClassifiesPreInstruction()
    {
        var result = Classify(
            subject: "Engineer Triage - Our Claim Reference 47939/1, Vehicle registration GD65TVY",
            body: "Can you kindly advise if the vehicle would be considered repairable.");

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.TriageRequest, result.Category);
    }

    /// <summary>
    /// Every QDOS message reaches the mailbox as a staff forward, so the tell
    /// sits behind a Fw: prefix in practice — as it did on U34.
    /// </summary>
    /// <summary>
    /// Every QDOS message reaches the mailbox as a staff forward, so the tell
    /// sits behind a Fw: prefix in practice — as it did on U34. Leading
    /// whitespace, with or without a prefix, is a transport artefact and not a
    /// human sentence, so it does not hide the tell either.
    /// </summary>
    [Theory]
    [InlineData("Fw: Engineer Triage - Our Claim Reference 47939/1")]
    [InlineData("   Fw:  Re:  Engineer Triage - Our Claim Reference 47939/1")]
    [InlineData(" Engineer Triage - Our Claim Reference 47939/1")]
    [InlineData("\tEngineer Triage - Our Claim Reference 47939/1")]
    public void TheTriageSubjectIsReadThroughForwardPrefixesAndLeadingSpace(string subject)
    {
        var result = Classify(
            subject: subject,
            body: "Can you kindly advise if the vehicle would be considered repairable.");

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.TriageRequest, result.Category);
    }

    /// <summary>
    /// Both tells at once is one triage request, not two candidates. A second
    /// candidate for the same category would resolve to Unclassified, leaving a
    /// message carrying more evidence classified worse than one carrying less.
    /// </summary>
    [Fact]
    public void BothTriageTellsTogetherStillClassifyAsOneTriageRequest()
    {
        var result = Classify(
            subject: "Engineer Triage - Our Claim Reference 47939/1",
            body: "Triage Only Request. Please advise on repairability.");

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.TriageRequest, result.Category);
    }

    [Fact]
    public void DuplicatePdfAndDocumentTriageLettersAreOneCategoryCandidate()
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.PdfContent, "message, attachment 1, triage.pdf, page 1", TriageLetter()),
                new(IntakeEvidenceSource.DocumentContent, "message, attachment 2, triage.doc", TriageLetter())
            ],
            [new(IntakeEvidenceSource.Subject, "EREF - RTA")],
            [],
            false));

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.TriageRequest, result.Category);
        Assert.True(result.Predicates.Single(item => item.Key == "attachment.triage-only-request").Matched);
    }

    [Fact]
    public void CrLfTriageLetterClassifiesAsOneCategoryCandidate()
    {
        var result = Classify(document: TriageLetter().Replace("\n", "\r\n", StringComparison.Ordinal));

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.TriageRequest, result.Category);
    }

    [Fact]
    public void DistinctTriageLettersRemainCompetingCandidates()
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.PdfContent, "message, attachment 1, triage-one.pdf", TriageLetter()),
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "message, attachment 2, triage-two.doc",
                    TriageLetter().Replace("47939/1", "48120/1", StringComparison.Ordinal)
                        .Replace("AB12 CDE", "XY34 ZZZ", StringComparison.Ordinal))
            ],
            [new(IntakeEvidenceSource.Subject, "EREF - RTA")],
            [],
            false));

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
        Assert.Contains("triage-one.pdf", result.Reason, StringComparison.Ordinal);
        Assert.Contains("triage-two.doc", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void UnrelatedDocumentMentionOfTriageTitleDoesNotClassify()
    {
        var result = Classify(document:
            "Our Ref: 47939/1\nOur Client: Example\nRegistration: AB12 CDE\n"
            + "The earlier attachment was called Triage Only Request.");

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.False(result.Predicates.Single(item => item.Key == "attachment.triage-only-request").Matched);
    }

    [Theory]
    [InlineData("Please provide an initial assessment of whether the vehicle is not roadworthy and repairable.\nAn official inspection instruction will follow.")]
    [InlineData("Please provide an initial assessment of whether the vehicle is roadworthy and repairable.\nAn official inspection instruction will not follow.")]
    [InlineData("Please provide an initial assessment of whether the vehicle is roadworthy and repairable.\nNo official inspection instruction will follow.")]
    [InlineData("Please provide an initial assessment of whether the vehicle is roadworthy and repairable.\nWe cannot confirm whether an official inspection instruction will follow.")]
    [InlineData("It may be possible to provide an initial assessment of whether the vehicle is roadworthy and repairable.\nAn official inspection instruction will follow.")]
    public void NegatedAssessmentOrFollowOnInstructionDoesNotClassify(string request)
    {
        var result = Classify(document:
            "Triage Only Request\nOur Ref: 47939/1\nOur Client: Mrs Example\n"
            + "Registration: AB12 CDE\n" + request);

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
    }

    [Fact]
    public void PlainAndCombinedEngineerLettersRemainUnclassified()
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.PdfContent, "message, attachment 1, plain.pdf", "ENGINEER NOTIFICATION"),
                new(IntakeEvidenceSource.DocumentContent, "message, attachment 2, combined.doc", "ENGINEER NOTIFICATION (REPORT + AUDIT REPORT)")
            ],
            [],
            [],
            false));

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.CaseType);
        Assert.Contains("new-instruction/Inspection,", result.Reason, StringComparison.Ordinal);
        Assert.Contains("new-instruction/InspectionAndAudit", result.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// The tell is a generated opening line, not the words appearing anywhere.
    /// A human writing about a triage is not an instruction to open one.
    /// </summary>
    [Theory]
    [InlineData("Chasing your Engineer Triage response for 47939/1")]
    [InlineData("engineer triage - our claim reference 47939/1")]
    public void ATriageMentionThatIsNotTheGeneratedLineIsNotTheTell(string subject)
    {
        var result = Classify(subject: subject, body: "Any update on this one?");

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
    }

    /// <summary>
    /// A chaser on a triage thread is a triage request in reply context, which
    /// is a destination view and not a case allocation. The corpus holds one:
    /// "RE: Engineer Triage - Our Claim Reference : 46246/1 - Vehicle".
    /// </summary>
    [Fact]
    public void AReplyOnATriageThreadIsATriageRequestInReplyContext()
    {
        var result = Classify(
            subject: "RE: Engineer Triage - Our Claim Reference : 46246/1 - Vehicle",
            body: "Any update on this one?");

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.TriageRequest, result.Category);
        Assert.True(result.IsReplyContext);
    }

    /// <summary>
    /// A subject is third-party input and this runs on every received message,
    /// so the prefix rule must be linear. Written with whitespace on both
    /// sides of the repeated group, a long chain of prefixes that never
    /// reaches the tell takes exponential time: twenty "Re:  " ran past five
    /// seconds. A stalled classification has no exception and no telemetry —
    /// the mail pipeline simply stops.
    /// </summary>
    [Fact]
    public void ALongPrefixChainDoesNotStallClassification()
    {
        var subject = string.Concat(Enumerable.Repeat("Re:  ", 24)) + "chase";
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        var result = Classify(subject: subject, body: "Any update on this one?");

        elapsed.Stop();
        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);

        // Ten seconds, not two: the failure this guards is exponential, so at 24
        // prefixes a regressed rule takes minutes and any bound catches it,
        // while a bound near the linear cost fails on a loaded runner instead.
        Assert.True(
            elapsed.Elapsed < TimeSpan.FromSeconds(10),
            $"Classifying a {subject.Length}-character subject took {elapsed.Elapsed}.");
    }

    [Fact]
    public void AuditNotificationTitleInAnAttachmentClassifiesNewInstructionAudit()
    {
        var result = Classify(document:
            "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1\nPlease can you prepare an audit report.");

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.NewInstruction, result.Category);
        Assert.Equal(CaseType.Audit, result.CaseType);
        Assert.Null(result.StandaloneAuditReport);
    }

    [Theory]
    [InlineData("The vehicle is repairable.", AuditAssessment.Repairable)]
    [InlineData("This vehicle is a total loss.", AuditAssessment.TotalLoss)]
    public void AuditInstructionAndSeparateOriginalReportProduceTheLiteralAssessment(
        string reportText,
        AuditAssessment expectedAssessment)
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "message, attachment 1, audit-instructions.pdf",
                    "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1"),
                new(
                    IntakeEvidenceSource.PdfContent,
                    "message, attachment 2, original-report.pdf, page 1",
                    reportText)
            ],
            [],
            [],
            false));

        Assert.Equal(CaseType.Audit, result.CaseType);
        var report = Assert.IsType<StandaloneAuditReportEvaluation>(result.StandaloneAuditReport);
        Assert.Equal(expectedAssessment, report.Assessment);
        Assert.Equal("message, attachment 2, original-report.pdf", report.AssetSourceLabel);
    }

    [Fact]
    public void AuditInstructionWithoutASeparateOriginalReportCannotProduceAnAssessment()
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "message, attachment 1, audit-instructions.pdf",
                    "AUDIT REPORT NOTIFICATION\nThis assessment is repairable.")
            ],
            [],
            [],
            false));

        Assert.Equal(CaseType.Audit, result.CaseType);
        Assert.Null(result.StandaloneAuditReport);
    }

    [Fact]
    public void OriginalReportWithBothOutcomesCannotProduceAnAssessment()
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "message, attachment 1, audit-instructions.pdf",
                    "AUDIT REPORT NOTIFICATION"),
                new(
                    IntakeEvidenceSource.PdfContent,
                    "message, attachment 2, original-report.pdf, page 1",
                    "The vehicle is repairable and also a total loss.")
            ],
            [],
            [],
            false));

        Assert.Null(result.StandaloneAuditReport);
    }

    // A repairable supplement that cites a previous total loss prints both
    // literals; the extraction reads its title as the outcome (#864).
    private const string RepairableReportCitingAPreviousTotalLoss = """
        Mr D Roberton                                        Date:  09/03/2026
        Gravesend                                            Our Ref:  00077570/PK
                                                             Your Ref: EHR97818

                       Engineer Repairable Report - Amended Report

        Client/Insured: Mr D Roberton

            Vehicle: RENAULT CLIO ICONIC TCE      Colour: WHITE       Speedo: 46954     Miles
           Reg No: LD71JHJ      Registered: Sep 2021    Type: 5 Door Hatchback
          Damage: Light        Accidental Damage Front       Incident: 05/03/2026
             Vehicle Value: £9,267.00      Repair Cost: £6,143.90 inc VAT     Roadworthy: No

        The vehicle has a previous CAT N – total loss recorded against it.

        Phil Kendrick AQP CAE AMIMI
        Connexus Vehicle Assessors
        """;

    [Fact]
    public void ABothLiteralReportIsDecidedByTheExtractionsPrintedOutcome()
    {
        var result = ClassifyAuditWithReport(RepairableReportCitingAPreviousTotalLoss);

        Assert.Equal(CaseType.Audit, result.CaseType);
        var report = Assert.IsType<StandaloneAuditReportEvaluation>(result.StandaloneAuditReport);
        Assert.Equal(AuditAssessment.Repairable, report.Assessment);
        Assert.Equal("message, attachment 2, original-report.pdf", report.AssetSourceLabel);
    }

    [Fact]
    public void TheExtractionsOutcomeDecidesEvenWhenALiteralPointsTheOtherWay()
    {
        // Montgomery prints its outcome alone on a line; "repairable" appears
        // only in prose, so the printed TOTAL LOSS is the report's outcome.
        var result = ClassifyAuditWithReport("""
            MontgomeryAssessors
                  Consulting Motor Engineers, locus reports, Claims investigation.

            TOTAL LOSS
            Our Reference No:    DA/425
            Your Reference No:   47592/1

            The damage would be repairable but the repair cost exceeds the value.
            """);

        var report = Assert.IsType<StandaloneAuditReportEvaluation>(result.StandaloneAuditReport);
        Assert.Equal(AuditAssessment.TotalLoss, report.Assessment);
    }

    [Theory]
    [InlineData("""
        MontgomeryAssessors
              Consulting Motor Engineers, locus reports, Claims investigation.

        Our Reference No:    DA/425
        The damage is repairable, and a total loss was considered.
        """)]
    [InlineData("The vehicle is repairable, previously a total loss.")]
    public void ABothLiteralReportTheExtractionCannotDecideGetsNoAutomaticAssessment(string reportText)
    {
        var result = ClassifyAuditWithReport(reportText);

        Assert.Equal(CaseType.Audit, result.CaseType);
        Assert.Null(result.StandaloneAuditReport);
    }

    private static MailClassificationResult ClassifyAuditWithReport(string reportText) =>
        new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "message, attachment 1, audit-instructions.pdf",
                    "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1"),
                new(
                    IntakeEvidenceSource.PdfContent,
                    "message, attachment 2, original-report.pdf, page 1",
                    reportText)
            ],
            [],
            [],
            false));

    [Theory]
    [InlineData("The vehicle is unrepairable.")]
    [InlineData("The vehicle is not repairable.")]
    [InlineData("The vehicle is not a total loss.")]
    public void NegatedOrSubwordOutcomeCannotProduceAnAssessment(string reportText)
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "message, attachment 1, audit-instructions.pdf",
                    "AUDIT REPORT NOTIFICATION"),
                new(
                    IntakeEvidenceSource.PdfContent,
                    "message, attachment 2, original-report.pdf, page 1",
                    reportText)
            ],
            [],
            [],
            false));

        Assert.Equal(CaseType.Audit, result.CaseType);
        Assert.Null(result.StandaloneAuditReport);
    }

    [Theory]
    [InlineData("ENGINEER NOTIFICATION (REPORT + AUDIT REPORT)\nOur Ref: 23456/1")]
    [InlineData("ENGINEER NOTIFICATION\nOur Ref: 23456/1")]
    public void EngineerNotificationTitleClassifiesNewInstructionInspection(string document)
    {
        var result = Classify(document: document);

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.NewInstruction, result.Category);
        Assert.Equal(
            document.Contains("REPORT + AUDIT REPORT", StringComparison.Ordinal)
                ? CaseType.InspectionAndAudit
                : CaseType.Inspection,
            result.CaseType);
    }

    [Fact]
    public void AutomaticReplySubjectIsUnclassified()
    {
        var result = Classify(subject: "Automatic reply: (EREF8) RTA on 18/06/2026");

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
        Assert.False(result.OpensQuery);
        Assert.True(result.Predicates.Single(item => item.Key == "subject.automatic-reply").Matched);
    }

    [Fact]
    public void ReplyPrefixMirrorsTheUnderlyingCategoryWithReplyContext()
    {
        var result = Classify(
            subject: "RE: (EREF9) RTA on 18/06/2026 : Mrs Jane Example",
            document: "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1");

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.NewInstruction, result.Category);
        Assert.True(result.IsReplyContext);
    }

    [Fact]
    public void ForwardPrefixDoesNotSetReplyContext()
    {
        var result = Classify(
            subject: "FW: (EREF9) RTA on 18/06/2026 : Mrs Jane Example",
            document: "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1");

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.False(result.IsReplyContext);
    }

    [Fact]
    public void ForwardedReplyCarriesReplyContext()
    {
        // The ordinary shape of a reply in this mailbox: every QDOS message
        // reaches us as a staff forward, so the reply prefix sits behind the
        // forward rather than in front of it.
        var result = Classify(
            subject: "FW: RE: (EREF9) RTA on 18/06/2026 : Mrs Jane Example",
            document: "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1");

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.True(result.IsReplyContext);
    }

    [Fact]
    public void ForwardedReplyToATriageRequestIsReplyContextNotANewRequest()
    {
        // Without this the thread test where the Triage opens never
        // runs on the shape it was written for, and thread correspondence
        // opens a second Triage.
        var result = Classify(
            subject: "FW: RE: Engineer Triage - AB12 CDE",
            document: string.Empty);

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.TriageRequest, result.Category);
        Assert.True(result.IsReplyContext);
    }

    [Fact]
    public void RepeatedForwardsStillRevealTheReplyBeneathThem()
    {
        var result = Classify(
            subject: "FWD: FW: Re: (EREF9) RTA on 18/06/2026 : Mrs Jane Example",
            document: "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1");

        Assert.True(result.IsReplyContext);
    }

    [Fact]
    public void AuditChaserBodyWithoutAnInstructionLetterFailsClosed()
    {
        var result = Classify(
            subject: "(EREF26) RTA on 20/05/2026 : Mrs Jane Example (Our Ref: AB/98765/1)",
            body: "Please can you forward your final audit report as soon as possible.");

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
    }

    [Fact]
    public void SimultaneousCategoryPredicatesAreUnclassifiedWithNoInventedWinner()
    {
        var result = Classify(
            body: "Triage Only Request. Please provide an initial assessment.",
            document: "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1");

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
        Assert.Null(result.CaseType);
        Assert.Contains("triage-request", result.Reason, StringComparison.Ordinal);
        Assert.Contains("new-instruction", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingMatchingFailsClosedAsUnclassified()
    {
        var result = Classify(body: "General correspondence with no generated tell.");

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
        Assert.DoesNotContain("Candidates", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("this was a triage only request originally", null)]
    [InlineData(null, "Please see our audit report notification below.")]
    [InlineData(null, "The engineer notification was sent last week.")]
    public void TellsAreCaseExactSoHumanProseNeverMatchesThem(string? body, string? document)
    {
        var result = Classify(body: body, document: document);

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
    }

    [Fact]
    public void TellsInsideAnAttachedMessageNeverClassifyTheCarryingMessage()
    {
        // A chaser that carries the original instruction email as an
        // attachment must classify on its own content, not the original's.
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(
                    IntakeEvidenceSource.EmailBody,
                    "message body",
                    "Please can you provide an update on this instruction."),
                new(
                    IntakeEvidenceSource.EmailBody,
                    "message body, attached email 1",
                    "Triage Only Request. Please find attached our client's images."),
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "message body, attached email 1, attached letter",
                    "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1")
            ],
            [new(IntakeEvidenceSource.Subject, "RE: (EREF9) RTA on 18/06/2026")],
            [],
            false));

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.Category);
        Assert.Null(result.CaseType);
    }

    [Theory]
    [InlineData(true, "ENGINEER NOTIFICATION", CaseType.Inspection)]
    [InlineData(true, "AUDIT REPORT NOTIFICATION", CaseType.Audit)]
    [InlineData(false, "ENGINEER NOTIFICATION", null)]
    public void QdosClassificationUsesOnlyTheProvedAttachedOriginal(
        bool staffForward, string title, CaseType? expected)
    {
        // Structural envelope evidence over the existing generated tells;
        // this is not represented as another genuine corpus email.
        var read = new IntakeSourceReadResult(IntakeSourceReadStatus.Readable,
            [new(IntakeEvidenceSource.PdfContent,
                "message, attached email 1, attachment 1: instruction.pdf, page 1", title),
             new(IntakeEvidenceSource.PdfContent,
                "message, attached email 1, attachment 2: original-report.pdf, page 1", "Repairable")],
            [
                new(IntakeEvidenceSource.Sender,
                    staffForward ? "digital@collisionengineers.co.uk" : "instructions@qdosassist.co.uk",
                    IntakeSenderIdentityKind.Transport, "message"),
                new(IntakeEvidenceSource.Sender, "instructions@qdosassist.co.uk",
                    IntakeSenderIdentityKind.AttachedOriginal, "message, attached email 1")
            ], [], false);
        var policy = new PrincipalMailClassificationPolicy("QDOS");
        var classification = policy.Classify(read);
        Assert.Equal(expected, classification.CaseType);
        if (expected == CaseType.Audit)
        {
            Assert.NotNull(classification.StandaloneAuditReport);
        }
        else
        {
            Assert.Null(classification.StandaloneAuditReport);
        }
        Assert.Null(policy.Classify(read with
        {
            Content = [read.Content[0] with
                { SourceLabel = "message, attached email 1, attached email 2, attachment 1: instruction.pdf" }]
        }).CaseType);
    }

    [Fact]
    public void CombinedMarkerInADifferentDocumentDoesNotUpgradeInspection()
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.DocumentContent, "instruction letter", "ENGINEER NOTIFICATION\nOur Ref: 23456/1"),
                new(IntakeEvidenceSource.DocumentContent, "unrelated attachment", "REPORT + AUDIT REPORT")
            ],
            [],
            [],
            false));

        Assert.Equal(CaseType.Inspection, result.CaseType);
    }

    [Fact]
    public void CombinedMarkerInsideNestedEmailDoesNotUpgradeInspection()
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.DocumentContent, "instruction letter", "ENGINEER NOTIFICATION\nOur Ref: 23456/1"),
                new(IntakeEvidenceSource.DocumentContent, "message body, attached email 1, attached letter", "ENGINEER NOTIFICATION (REPORT + AUDIT REPORT)")
            ],
            [],
            [],
            false));

        Assert.Equal(CaseType.Inspection, result.CaseType);
    }

    [Fact]
    public void CombinedMarkerWithoutEngineerTitleDoesNotCreateACaseType()
    {
        var result = Classify(document: "REPORT + AUDIT REPORT");

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.CaseType);
    }

    [Fact]
    public void SimultaneousAuditAndEngineerTitlesAreUnclassifiedWithoutACaseType()
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.DocumentContent, "audit instruction", "AUDIT REPORT NOTIFICATION"),
                new(IntakeEvidenceSource.DocumentContent, "engineer instruction", "ENGINEER NOTIFICATION")
            ],
            [],
            [],
            false));

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.CaseType);
        Assert.Contains("new-instruction/Audit", result.Reason, StringComparison.Ordinal);
        Assert.Contains("new-instruction/Inspection", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryPredicateIsAlwaysRecordedWithAUniqueKey()
    {
        var result = Classify(body: "Anything at all.");

        // Version 4 dropped the three Case update notices (operator, 27 October 2026).
        Assert.Equal(8, result.Predicates.Count);
        Assert.Equal(
            result.Predicates.Count,
            result.Predicates.Select(predicate => predicate.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(result.Predicates, predicate => Assert.False(string.IsNullOrWhiteSpace(predicate.Detail)));
    }

    private static MailClassificationResult Classify(
        string? subject = null,
        string? body = null,
        string? document = null)
    {
        var content = new List<IntakeContentFragment>();
        if (body is not null)
        {
            content.Add(new(IntakeEvidenceSource.EmailBody, "message body", body));
        }

        if (document is not null)
        {
            content.Add(new(IntakeEvidenceSource.DocumentContent, "attached letter", document));
        }

        return new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            content,
            subject is null ? [] : [new(IntakeEvidenceSource.Subject, subject)],
            [],
            false));
    }

    private static string TriageLetter() =>
        "Triage Only Request\nOur Ref: 47939/1\nOur Client: Mrs Example\n"
        + "Our Client's Vehicle: Ford Focus\nRegistration: AB12 CDE\n"
        + "Please provide an initial assessment of whether the vehicle is roadworthy and repairable.\n"
        + "An official inspection instruction will follow.";
}
