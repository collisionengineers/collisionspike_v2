using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Tests.Intake.ThirdPartyReports;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class AutomaticImageIntakeTests
{
    private const int DefaultImageContentLength = 5;

    [Theory]
    [InlineData(IntakeSourceChannel.Mailbox)]
    [InlineData(IntakeSourceChannel.PrincipalApi)]
    public async Task MailboxSingleMatchAssociatesWithoutRegistering(
        IntakeSourceChannel sourceChannel)
    {
        var harness = new Harness(sourceChannel: sourceChannel);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates =
        [
            new(Guid.NewGuid(), "QDS26001", 3, "AB12CDE", DateTimeOffset.UnixEpoch)
        ];

        var outcome = await harness.ApplyAsync();

        Assert.True(outcome.AssociatedCase);
        Assert.False(outcome.AwaitingStaffDecision);
        Assert.Empty(harness.Register.Requests);
        var association = Assert.Single(harness.AssociationStore.Requests);
        Assert.Equal(harness.Receipt.Id, association.IntakeReceiptId);
        Assert.Equal(harness.CaseCandidates.Candidates[0].CaseId, association.CaseId);
        Assert.Equal(ImageIntakeAutomation.MatchPolicyKey, association.MatchPolicyKey);
        Assert.Equal(ImageIntakeAutomation.MatchPolicyVersion, association.MatchPolicyVersion);
        Assert.Equal($"image-case-association:{harness.Receipt.Id:N}", association.OperationKey);
        Assert.Equal(harness.Receipt.Id, outcome.Receipt.Id);
        Assert.Equal(harness.CaseCandidates.Candidates[0].CaseId, outcome.Receipt.CurrentCaseId);
        var suggestion = Assert.Single(harness.SuggestionStore.Records);
        Assert.Equal(VrmRecognitionOutcomeKind.Suggested, suggestion.Outcome);
        Assert.Contains(
            harness.SuggestionStore.Dispositions,
            disposition => disposition.Disposition == ImageVrmSuggestionDisposition.Confirmed);
    }

    [Fact]
    public async Task ManualMatchWaitsWithoutRegistering()
    {
        var harness = new Harness(inGroup: true);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates = [new(Guid.NewGuid(), "QDS26001", 3, "AB12CDE", DateTimeOffset.UnixEpoch)];

        var outcome = await harness.ApplyAsync();

        Assert.True(outcome.AwaitingStaffDecision);
        Assert.False(outcome.AssociatedCase);
        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.AssociationStore.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
        Assert.Null(harness.ImageIntakeQueries.Existing);
    }

    [Fact]
    public async Task ManualMatchPastTheWindowRegisters()
    {
        var harness = new Harness(
            inGroup: true,
            groupReceivedAtUtc: DateTimeOffset.UtcNow - IntakeEscapeWindow.Length - TimeSpan.FromMinutes(1));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates = [new(Guid.NewGuid(), "QDS26001", 3, "AB12CDE", DateTimeOffset.UnixEpoch)];

        var outcome = await harness.ApplyAsync();
        await harness.ApplyAsync();

        Assert.False(outcome.AwaitingStaffDecision);
        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal(harness.Receipt.Id, registration.Origin.ReceiptId);
        Assert.Equal(harness.Receipt.SourceIdentity, registration.Origin.SourceIdentity);
        Assert.Equal(harness.Receipt.SourceHash.ToLowerInvariant(), registration.Origin.SourceHash);
        Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, harness.ImageIntakeQueries.Existing!.State);
        Assert.Empty(harness.MutationStore.AutoLinks);
        Assert.Equal(1, harness.ImageIntakeQueries.EnsureRegisteredCalls);
    }

    [Fact]
    public async Task DeclinedManualMatchRegisters()
    {
        var harness = new Harness(
            inGroup: true,
            imageMatchDeclined: new("staff-1", DateTimeOffset.UtcNow));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates = [new(Guid.NewGuid(), "QDS26001", 3, "AB12CDE", DateTimeOffset.UnixEpoch)];

        var outcome = await harness.ApplyAsync();

        Assert.False(outcome.AwaitingStaffDecision);
        Assert.Single(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task ManualNoCandidateRegisters()
    {
        var harness = new Harness(inGroup: true);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        var outcome = await harness.ApplyAsync();

        Assert.False(outcome.AwaitingStaffDecision);
        Assert.Single(harness.Register.Requests);
    }

    [Fact]
    public async Task NoCandidateCaseRegistersWithoutAssociating()
    {
        var harness = new Harness();
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        await harness.ApplyAsync();

        Assert.Single(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task AmbiguousCandidatesRegisterWithoutAssociating()
    {
        var harness = new Harness();
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates =
        [
            new(Guid.NewGuid(), "QDS26001", 1, "AB12CDE", DateTimeOffset.UnixEpoch),
            new(Guid.NewGuid(), "QDS26002", 1, "AB12CDE", DateTimeOffset.UnixEpoch)
        ];

        await harness.ApplyAsync();

        Assert.Single(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task BelowBarReadRecordsTheSuggestionOnly()
    {
        var harness = new Harness();
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.50));

        await harness.ApplyAsync();

        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
        var suggestion = Assert.Single(harness.SuggestionStore.Records);
        Assert.Equal(ImageVrmSuggestionDisposition.Pending, harness.SuggestionStore.Records[0].Disposition);
        Assert.Equal("AB12CDE", suggestion.SuggestedRegistration);
    }

    [Fact]
    public async Task TwoDistinctConfidentReadsAbstainFromRegistering()
    {
        var harness = new Harness(assetCount: 2);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("XY34ZZZ", 0.95));

        await harness.ApplyAsync();

        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
        Assert.Equal(2, harness.SuggestionStore.Records.Count);
    }

    [Fact]
    public async Task UnavailableEngineRecordsTheOutcomeAndNeverBlocks()
    {
        var harness = new Harness();
        harness.Engine.Enqueue(new VrmRecognitionResult(
            VrmRecognitionOutcomeKind.Unavailable,
            [],
            "fast-alpr-onnx",
            "1",
            string.Empty,
            "engine_unavailable",
            "The engine dependency could not be initialised."));

        var outcome = await harness.ApplyAsync();

        Assert.Empty(harness.Register.Requests);
        var suggestion = Assert.Single(harness.SuggestionStore.Records);
        Assert.Equal(VrmRecognitionOutcomeKind.Unavailable, suggestion.Outcome);
        Assert.Equal(IntakeDecision.NeedsSorting, outcome.Receipt.Decision);
    }

    [Fact]
    public async Task AlreadyAssociatedReceiptIsNotReroutedThroughImageAutomation()
    {
        var harness = new Harness(manualLinkedCaseId: Guid.NewGuid());

        await harness.ApplyAsync();

        Assert.Equal(0, harness.Engine.Calls);
        Assert.Empty(harness.SuggestionStore.Records);
        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task TruncatedReadCompletesFromTheSingleCandidatesConfirmedRegistration()
    {
        var harness = new Harness(sourceChannel: IntakeSourceChannel.Mailbox);
        harness.Engine.Enqueue(Suggested("BX69YL", 0.95));
        harness.CaseCandidates.Candidates =
        [
            new(Guid.NewGuid(), "QDS26003", 2, "BX69YLM", DateTimeOffset.UnixEpoch)
        ];

        var outcome = await harness.ApplyAsync();

        Assert.True(outcome.AssociatedCase);
        Assert.Empty(harness.Register.Requests);
        var association = Assert.Single(harness.AssociationStore.Requests);
        Assert.Equal(harness.CaseCandidates.Candidates[0].CaseId, association.CaseId);
        Assert.Contains("one character missing", association.Reason, StringComparison.Ordinal);
        Assert.Contains(
            harness.SuggestionStore.Dispositions,
            disposition => disposition.Disposition == ImageVrmSuggestionDisposition.Confirmed);
    }

    [Fact]
    public async Task ExactCandidateBeatsAOneCharacterMissingCandidate()
    {
        var harness = new Harness(sourceChannel: IntakeSourceChannel.Mailbox);
        harness.Engine.Enqueue(Suggested("BX69YLM", 0.95));
        var exactCaseId = Guid.NewGuid();
        harness.CaseCandidates.Candidates =
        [
            new(exactCaseId, "QDS26004", 1, "BX69YLM", DateTimeOffset.UnixEpoch),
            new(Guid.NewGuid(), "QDS26005", 1, "BX69YLMA", DateTimeOffset.UnixEpoch)
        ];

        await harness.ApplyAsync();

        Assert.Empty(harness.Register.Requests);
        Assert.Equal(exactCaseId, Assert.Single(harness.AssociationStore.Requests).CaseId);
    }

    [Fact]
    public async Task AnInsertedFifthPositionOneCompletesFromTheConfirmedRegistration()
    {
        var harness = new Harness(sourceChannel: IntakeSourceChannel.Mailbox);
        harness.Engine.Enqueue(Suggested("PK201YHR", 0.95));
        harness.CaseCandidates.Candidates =
        [
            new(Guid.NewGuid(), "QDS26008", 2, "PK20YHR", DateTimeOffset.UnixEpoch)
        ];

        await harness.ApplyAsync();

        Assert.Empty(harness.Register.Requests);
        Assert.Equal(
            harness.CaseCandidates.Candidates[0].CaseId,
            Assert.Single(harness.AssociationStore.Requests).CaseId);
    }

    [Fact]
    public async Task TwoOneCharacterMissingCandidatesAreAmbiguous()
    {
        var harness = new Harness(sourceChannel: IntakeSourceChannel.Mailbox);
        harness.Engine.Enqueue(Suggested("BX69YL", 0.95));
        harness.CaseCandidates.Candidates =
        [
            new(Guid.NewGuid(), "QDS26006", 1, "BX69YLM", DateTimeOffset.UnixEpoch),
            new(Guid.NewGuid(), "QDS26007", 1, "BX69YLP", DateTimeOffset.UnixEpoch)
        ];

        await harness.ApplyAsync();

        // Registration proceeds with the read itself; no association and no
        // guessed completion between the two candidates.
        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal("BX69YL", registration.NormalizedVehicleRegistration);
        Assert.Empty(harness.MutationStore.AutoLinks);
        Assert.Empty(harness.AssociationStore.Requests);
    }

    [Fact]
    public async Task MailboxSeveralMatchesRegisters()
    {
        var harness = new Harness(sourceChannel: IntakeSourceChannel.Mailbox);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates =
        [
            new(Guid.NewGuid(), "QDS26001", 1, "AB12CDE", DateTimeOffset.UnixEpoch),
            new(Guid.NewGuid(), "QDS26002", 1, "AB12CDE", DateTimeOffset.UnixEpoch)
        ];

        var outcome = await harness.ApplyAsync();

        Assert.False(outcome.AssociatedCase);
        Assert.False(outcome.AwaitingStaffDecision);
        Assert.Single(harness.Register.Requests);
        Assert.Empty(harness.AssociationStore.Requests);
    }

    [Fact]
    public async Task InstructionBearingReceiptIsNeverScanned()
    {
        var harness = new Harness(mediaType: "application/pdf");

        await harness.ApplyAsync();

        Assert.Equal(0, harness.Engine.Calls);
        Assert.Empty(harness.SuggestionStore.Records);
        Assert.Empty(harness.Register.Requests);
    }

    [Fact]
    public async Task PdfScansOnlySelectedPhotographsAndRegistersWithoutACaseMatch()
    {
        var pdf = Asset("images.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var photograph = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 547, height: 650);
        var harness = new Harness(retainedAssets: [pdf, photograph]);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        await harness.ApplyAsync();

        Assert.Equal(1, harness.Engine.Calls);
        Assert.Equal(photograph.Id, Assert.Single(harness.SuggestionStore.Records).IntakeAssetId);
        Assert.Single(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task AFiledPdfUploadReadsItsPhotographsForSuggestionsAndRegistersNothing()
    {
        // A PDF with a text layer is filed as a file; the photographs inside
        // are still vehicle images, so they are read and the one registration
        // they name offers the Case to staff. The file itself never registers or becomes Unidentified.
        var pdf = Asset("1_Images-V1.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var photograph = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 26_700, width: 576, height: 768);
        var harness = new Harness(retainedAssets: [pdf, photograph], evidence: [FiledDocument()], inGroup: true);
        harness.Engine.Enqueue(Suggested("SH65HTL", 0.95));
        harness.CaseCandidates.Candidates =
        [
            new(Guid.NewGuid(), "QDS26120", 3, "SH65HTL", DateTimeOffset.UnixEpoch)
        ];

        var outcome = await harness.ApplyAsync();

        Assert.Equal(1, harness.Engine.Calls);
        var record = Assert.Single(harness.SuggestionStore.Records);
        Assert.Equal(photograph.Id, record.IntakeAssetId);
        Assert.Equal("SH65HTL", record.SuggestedRegistration);
        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.AssociationStore.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
        Assert.False(outcome.AssociatedCase);
        Assert.False(outcome.AwaitingStaffDecision);
        Assert.Null(outcome.UnidentifiedGroup);
    }

    [Fact]
    public async Task AFiledPdfInAMultiFileBatchIsLeftToTheGroupsRule()
    {
        // A batch decides by its image members; a non-image member is never
        // scanned for a registration, text layer or not.
        var pdf = Asset("1_Images-V1.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var photograph = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 26_700, width: 576, height: 768);
        var harness = new Harness(
            retainedAssets: [pdf, photograph], evidence: [FiledDocument()], inGroup: true, expectedMemberCount: 2);
        harness.Engine.Enqueue(Suggested("SH65HTL", 0.95));

        await harness.ApplyAsync();

        Assert.Equal(0, harness.Engine.Calls);
        Assert.Empty(harness.SuggestionStore.Records);
        Assert.Empty(harness.Register.Requests);
    }

    [Theory]
    [InlineData(IntakeSourceChannel.Mailbox, false)]
    [InlineData(IntakeSourceChannel.ManualUpload, true)]
    public async Task AFiledPdfIsReadOnlyAsAnUndeclaredManualUpload(IntakeSourceChannel channel, bool declared)
    {
        // Mail reads its photographs before mail linking, not here, and a declared destination needs no identification.
        var pdf = Asset("1_Images-V1.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var photograph = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 26_700, width: 576, height: 768);
        var harness = new Harness(
            sourceChannel: channel,
            retainedAssets: [pdf, photograph],
            evidence: [FiledDocument()],
            declaredCaseId: declared ? Guid.NewGuid() : null);
        harness.Engine.Enqueue(Suggested("SH65HTL", 0.95));

        await harness.ApplyAsync();

        Assert.Equal(0, harness.Engine.Calls);
        Assert.Empty(harness.SuggestionStore.Records);
        Assert.Empty(harness.Register.Requests);
    }

    [Fact]
    public async Task AMailedPdfsPhotographsAndThoseBesideItAreReadForMailLinking()
    {
        // An e-mail carrying a PDF is filed as a file; the plate the
        // photographs inside the PDF read is a mail-linking signal, and so is the plate of a photograph attached
        // beside it. Every read is recorded, and the
        // read itself registers, links and holds nothing.
        var email = Asset("vehicle-images.eml", "message/rfc822", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var pdf = Asset("1_Images-V1.pdf", "application/pdf", IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment);
        var photograph = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 26_700, width: 576, height: 768, pageNumber: 1);
        var beside = Asset(
            "vehicle.jpg", "image/jpeg", IntakeAssetKind.Attachment,
            IntakeAssetDisposition.Attachment, width: 800, height: 600);
        var harness = new Harness(
            sourceChannel: IntakeSourceChannel.Mailbox,
            retainedAssets: [email, pdf, photograph, beside],
            evidence: [FiledDocument()]);
        harness.Engine.Enqueue(Suggested("SH65HTL", 0.95));
        harness.Engine.Enqueue(Suggested("SH65HTL", 0.95));

        var registration = await harness.ReadMailedPhotographsAsync();

        Assert.Equal("SH65HTL", registration);
        Assert.Equal(2, harness.Engine.Calls);
        Assert.Equal(
            new[] { beside.Id, photograph.Id }.Order().ToArray(),
            harness.SuggestionStore.Records.Select(record => record.IntakeAssetId).Order().ToArray());
        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.AssociationStore.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);

        // Image automation does not read the e-mail a second time.
        var outcome = await harness.ApplyAsync();
        Assert.Equal(2, harness.Engine.Calls);
        Assert.False(outcome.AssociatedCase);
        Assert.Null(outcome.UnidentifiedGroup);
    }

    [Fact]
    public async Task AMailedWordDocumentsPhotographsAreReadForMailLinking()
    {
        // A set of photographs is saved as a .docx as readily as a PDF.
        // The e-mail carrying it is filed
        // as a file, and the plate the photographs inside the Word document
        // read is a mail-linking signal as a PDF's is. A Word picture has no
        // page, which is what once kept it out of the read.
        var email = Asset("vehicle-images.eml", "message/rfc822", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var word = Asset(
            "vehicle-images.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            IntakeAssetKind.Attachment,
            IntakeAssetDisposition.Attachment);
        var photograph = Asset(
            "image1.jpeg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 26_700, width: 576, height: 768);
        var harness = new Harness(
            sourceChannel: IntakeSourceChannel.Mailbox,
            retainedAssets: [email, word, photograph],
            evidence: [FiledDocument()]);
        harness.Engine.Enqueue(Suggested("SH65HTL", 0.95));

        var registration = await harness.ReadMailedPhotographsAsync();

        Assert.Equal("SH65HTL", registration);
        Assert.Equal(1, harness.Engine.Calls);
        Assert.Equal(photograph.Id, Assert.Single(harness.SuggestionStore.Records).IntakeAssetId);
        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.AssociationStore.Requests);
    }

    [Fact]
    public async Task APhotographBesideAMailedPdfThatReadsAnotherPlateLeavesNoRegistration()
    {
        // The beside photograph joins the PDF's in the one agreement:
        // two plates disagree, so mail linking has no registration from them.
        var email = Asset("vehicle-images.eml", "message/rfc822", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var pdf = Asset("1_Images-V1.pdf", "application/pdf", IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment);
        var photograph = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 26_700, width: 576, height: 768, pageNumber: 1);
        var beside = Asset(
            "vehicle.jpg", "image/jpeg", IntakeAssetKind.Attachment,
            IntakeAssetDisposition.Attachment, width: 800, height: 600);
        var harness = new Harness(
            sourceChannel: IntakeSourceChannel.Mailbox,
            retainedAssets: [email, pdf, photograph, beside],
            evidence: [FiledDocument()]);
        harness.Engine.Enqueue(Suggested("SH65HTL", 0.95));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        Assert.Null(await harness.ReadMailedPhotographsAsync());
        Assert.Equal(2, harness.SuggestionStore.Records.Count);
        Assert.Equal(
            ["AB12CDE", "SH65HTL"],
            VrmRecognitionProvisionalBar.DistinctAcceptedRegistrations(harness.SuggestionStore.Records)
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ATriageRequestThatOpenedNoTriageHasItsPhotographsReadAndRecordedOnly()
    {
        // The Worker reads a Triage request's photographs once Triage opening
        // has run and records the reads for the classifier agent. The read opens no Triage, links nothing and
        // gives mail linking nothing: the request stays in No Case Found.
        var harness = PhotosOnlyMail(TriageRequest());
        harness.Engine.Enqueue(Suggested("SH65HTL", 0.95));

        Assert.Null(await harness.ReadMailedPhotographsAsync());
        Assert.Equal(0, harness.Engine.Calls);

        var outcome = await harness.ApplyAsync();

        Assert.Equal(1, harness.Engine.Calls);
        var read = Assert.Single(harness.SuggestionStore.Records);
        Assert.Equal("SH65HTL", read.SuggestedRegistration);
        Assert.Equal(harness.Receipt.Id, Assert.Single(harness.TriageQueries.OriginReads));
        Assert.Same(harness.Receipt, outcome.Receipt);
        Assert.False(outcome.AssociatedCase);
        Assert.False(outcome.WaitsInNoCaseFound);
        Assert.Null(outcome.UnidentifiedGroup);
        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.AssociationStore.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task ATriageRequestThatOpenedItsTriageIsNotRead()
    {
        var harness = PhotosOnlyMail(TriageRequest());
        harness.TriageQueries.SummariesByOriginReceipt[harness.Receipt.Id] = new(
            Guid.NewGuid(), "SH65HTL", Pegasus.Core.Triage.TriageState.Open, null, null,
            DateTimeOffset.UtcNow, 0, "t.QDOS26001", "QDOS");

        await harness.ApplyAsync();

        Assert.Equal(0, harness.Engine.Calls);
        Assert.Empty(harness.SuggestionStore.Records);
    }

    [Fact]
    public async Task AClassifiedPhotosOnlyEmailWithNoCaseIsReadForMailLinking()
    {
        // An e-mail that carries photographs instead of a PDF and that the
        // pipeline classified has them read like a filed e-mail's, and the
        // plate they agree on is a mail-linking signal (operator, 6 November
        // 2026, "Also photos-only mail"). Image automation leaves it.
        var harness = PhotosOnlyMail(MailClassificationResult.Classified(
            MailCategory.Cancellation, [], "The mailbox classifier identified a cancellation.", "test", 1));
        harness.Engine.Enqueue(Suggested("SH65HTL", 0.95));

        Assert.Equal("SH65HTL", await harness.ReadMailedPhotographsAsync());
        Assert.Equal(1, harness.Engine.Calls);
        Assert.Single(harness.SuggestionStore.Records);

        var outcome = await harness.ApplyAsync();
        Assert.Equal(1, harness.Engine.Calls);
        Assert.Null(outcome.UnidentifiedGroup);
        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.AssociationStore.Requests);
    }

    [Fact]
    public async Task AnUnclassifiedPhotosOnlyEmailIsLeftToImageAutomation()
    {
        // Unclassified mail of photographs is image automation's own route,
        // so the mail-linking read does not read it as well.
        var harness = PhotosOnlyMail(MailClassificationResult.Unclassified([], "No category matched.", "test", 1));

        Assert.Null(await harness.ReadMailedPhotographsAsync());
        Assert.Equal(0, harness.Engine.Calls);
        Assert.Empty(harness.SuggestionStore.Records);
    }

    /// <summary>An e-mail whose only evidence is one photograph attached to it.</summary>
    private static Harness PhotosOnlyMail(MailClassificationResult classification) => new(
        sourceChannel: IntakeSourceChannel.Mailbox,
        retainedAssets:
        [
            Asset("vehicle-images.eml", "message/rfc822", IntakeAssetKind.Source, IntakeAssetDisposition.Source),
            Asset("vehicle.jpg", "image/jpeg", IntakeAssetKind.Attachment,
                IntakeAssetDisposition.Attachment, width: 800, height: 600)
        ],
        classification: classification);

    private static MailClassificationResult TriageRequest() => MailClassificationResult.Classified(
        MailCategory.TriageRequest, [], "The mailbox classifier identified a Triage request.", "test", 1);

    private static readonly string[] TwoPdfPhotographs = ["page-1-image-1.jpg", "page-1-image-2.jpg"];

    [Theory]
    [InlineData("no-plate", IntakeSourceChannel.Mailbox, true, null, null, 2)]
    [InlineData("disagree", IntakeSourceChannel.Mailbox, true, "SH65HTL", "AB12CDE", 2)]
    [InlineData("upload", IntakeSourceChannel.ManualUpload, true, "SH65HTL", "SH65HTL", 0)]
    [InlineData("image-only", IntakeSourceChannel.Mailbox, false, "SH65HTL", "SH65HTL", 0)]
    public async Task AMailedPdfReadGivesNoRegistrationUnlessItsPhotographsAgreeOnOne(
        string row,
        IntakeSourceChannel channel,
        bool filed,
        string? first,
        string? second,
        int expectedReads)
    {
        // No readable plate, or plates that disagree, give mail linking no
        // registration, so the e-mail waits in No Case Found as before. The
        // Upload page reads in image automation, and an e-mail that is
        // not filed as a file is image automation's own route.
        var pdf = Asset("1_Images-V1.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var photographs = TwoPdfPhotographs
            .Select(fileName => Asset(
                fileName, "image/jpeg", IntakeAssetKind.EmbeddedImage,
                IntakeAssetDisposition.Embedded, contentLength: 26_700, width: 576, height: 768, pageNumber: 1))
            .ToArray();
        var harness = new Harness(
            sourceChannel: channel,
            retainedAssets: [pdf, .. photographs],
            evidence: filed ? [FiledDocument()] : []);
        foreach (var read in new[] { first, second }.OfType<string>())
        {
            harness.Engine.Enqueue(Suggested(read, 0.95));
        }

        var registration = await harness.ReadMailedPhotographsAsync();

        Assert.True(registration is null, $"{row}: read {registration}.");
        Assert.Equal(expectedReads, harness.Engine.Calls);
        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.AssociationStore.Requests);
    }

    /// <summary>The whole-source signal a PDF with a readable text layer carries.</summary>
    private static IntakeEvidence FiledDocument() => new(
        IntakeEvidenceSource.SystemDefault,
        IntakeEvidenceStrength.Strong,
        IntakeEvidenceFinding.Information,
        IntakeEvidenceSignals.RecognizedNonImageDocument,
        "The source carries a PDF with a readable text layer.");

    [Fact]
    public async Task PdfWithAGoodReadAndRecognitionFailureRoutesTheWholeReceiptToTechnicalUnidentified()
    {
        var pdf = Asset("images.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var firstPhoto = Asset(
            "page-1-image-1.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 547, height: 650);
        var secondPhoto = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 552, height: 650);
        var harness = new Harness(retainedAssets: [pdf, firstPhoto, secondPhoto]);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(new VrmRecognitionResult(
            VrmRecognitionOutcomeKind.TechnicalFailure,
            [],
            "fast-alpr-onnx",
            "1",
            string.Empty,
            "engine_failure",
            "The recognition engine could not process this photograph."));

        var outcome = await harness.ApplyAsync();

        Assert.Equal(2, harness.Engine.Calls);
        Assert.Empty(harness.Register.Requests);
        var request = Assert.IsType<Pegasus.Core.Intake.Unidentified.RegisterUnidentifiedRequest>(
            outcome.UnidentifiedGroup);
        Assert.Equal(Pegasus.Core.Intake.Unidentified.UnidentifiedOrigin.Receipt(harness.Receipt.Id), request.Origin);
        Assert.Equal(Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.TechnicalProcessingFailure, request.ReasonCode);
        Assert.Equal("image_recognition_failure", request.SafeDetail);
    }

    [Fact]
    public async Task PdfWithConflictingPhotographReadsRoutesTheReceiptToConflictingUnidentified()
    {
        var pdf = Asset("images.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var firstPhoto = Asset(
            "page-1-image-1.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 547, height: 650);
        var secondPhoto = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 552, height: 650);
        var harness = new Harness(retainedAssets: [pdf, firstPhoto, secondPhoto]);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("BX69YLM", 0.95));

        var outcome = await harness.ApplyAsync();

        Assert.Equal(2, harness.Engine.Calls);
        Assert.Empty(harness.Register.Requests);
        var request = Assert.IsType<Pegasus.Core.Intake.Unidentified.RegisterUnidentifiedRequest>(
            outcome.UnidentifiedGroup);
        Assert.Equal(Pegasus.Core.Intake.Unidentified.UnidentifiedOrigin.Receipt(harness.Receipt.Id), request.Origin);
        Assert.Equal(Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.ConflictingIdentification, request.ReasonCode);
        Assert.Equal("conflicting_vrms", request.SafeDetail);
    }

    [Fact]
    public async Task PdfWithATaxiPlateReadBesideTheRegistrationRegistersTheRegistration()
    {
        // Issue 1681: a read that is digits
        // alone is never a registration, so the taxi plate does not conflict.
        var pdf = Asset("images.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var firstPhoto = Asset(
            "page-1-image-1.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 547, height: 650);
        var secondPhoto = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 552, height: 650);
        var harness = new Harness(retainedAssets: [pdf, firstPhoto, secondPhoto]);
        harness.Engine.Enqueue(Suggested("KY14DJE", 0.95));
        harness.Engine.Enqueue(Suggested("35016", 0.95));

        var outcome = await harness.ApplyAsync();

        Assert.Equal(2, harness.Engine.Calls);
        Assert.Null(outcome.UnidentifiedGroup);
        Assert.Equal("KY14DJE", Assert.Single(harness.Register.Requests).NormalizedVehicleRegistration);
        var taxiPlate = Assert.Single(harness.SuggestionStore.Records, record => record.IntakeAssetId == secondPhoto.Id);
        Assert.Equal(VrmRecognitionOutcomeKind.NoReadableResult, taxiPlate.Outcome);
        Assert.Null(taxiPlate.SuggestedRegistration);
    }

    [Fact]
    public async Task AConfidentReadOfDigitsAloneIsNeverARegistration()
    {
        var harness = new Harness();
        harness.Engine.Enqueue(Suggested("35016", 0.95));

        await harness.ApplyAsync();

        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
        var suggestion = Assert.Single(harness.SuggestionStore.Records);
        Assert.Equal(VrmRecognitionOutcomeKind.NoReadableResult, suggestion.Outcome);
        Assert.Null(suggestion.SuggestedRegistration);
    }

    [Fact]
    public async Task ImageGroupWithATaxiPlateReadBesideTheRegistrationRegistersTheRegistration()
    {
        var harness = new GroupHarness(memberCount: 2);
        harness.Engine.Enqueue(Suggested("35016", 0.95));
        harness.Engine.Enqueue(Suggested("KY14DJE", 0.95));

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.Null(outcome.UnidentifiedGroup);
        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal("KY14DJE", registration.NormalizedVehicleRegistration);
        Assert.Equal(harness.GroupId, registration.SubmissionGroupId);
    }

    [Fact]
    public async Task AnImageShowingATaxiPlateAndTheRegistrationRecordsTheRegistration()
    {
        // The taxi plate is the larger and more confident read in the photograph.
        var harness = new Harness();
        harness.Engine.Enqueue(Plates(Plate("35016", 0.97, 200, 80), Plate("KY14DJE", 0.90, 100, 40)));

        await harness.ApplyAsync();

        var suggestion = Assert.Single(harness.SuggestionStore.Records);
        Assert.Equal(VrmRecognitionOutcomeKind.Suggested, suggestion.Outcome);
        Assert.Equal("KY14DJE", suggestion.SuggestedRegistration);
        Assert.Equal("KY14DJE", Assert.Single(harness.Register.Requests).NormalizedVehicleRegistration);
    }

    [Fact]
    public async Task PdfWithATruncatedReadBesideTheFullReadRegistersTheFullRead()
    {
        // The incident shape (operator, 12 October 2026): one photograph read
        // AK24UYD and another the truncated AK24. That is one plate.
        var pdf = Asset("images.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var firstPhoto = Asset(
            "page-1-image-1.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 547, height: 650);
        var secondPhoto = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 552, height: 650);
        var harness = new Harness(retainedAssets: [pdf, firstPhoto, secondPhoto]);
        harness.Engine.Enqueue(Suggested("AK24UYD", 0.89));
        harness.Engine.Enqueue(Suggested("AK24", 0.85));

        var outcome = await harness.ApplyAsync();

        Assert.Null(outcome.UnidentifiedGroup);
        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal("AK24UYD", registration.NormalizedVehicleRegistration);
    }

    [Fact]
    public async Task ImageGroupWithATruncatedReadBesideTheFullReadRegistersTheFullRead()
    {
        var harness = new GroupHarness(memberCount: 2);
        harness.Engine.Enqueue(Suggested("AK24", 0.85));
        harness.Engine.Enqueue(Suggested("AK24UYD", 0.89));

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.Null(outcome.UnidentifiedGroup);
        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal("AK24UYD", registration.NormalizedVehicleRegistration);
        Assert.Equal(harness.GroupId, registration.SubmissionGroupId);
    }

    [Fact]
    public async Task ADominantPlateBeatsAMoreConfidentThirdPartyPlateInTheSameImage()
    {
        // A third-party plate in the photograph out-scores the subject
        // vehicle's larger plate (operator, 15 October 2026).
        var harness = new Harness();
        harness.Engine.Enqueue(ThirdPartyBesideTheSubject());

        var outcome = await harness.ApplyAsync();

        Assert.Null(outcome.UnidentifiedGroup);
        var suggestion = Assert.Single(harness.SuggestionStore.Records);
        Assert.Equal(VrmRecognitionOutcomeKind.Suggested, suggestion.Outcome);
        Assert.Equal("AB12CDE", suggestion.SuggestedRegistration);
        Assert.Equal(0.88, suggestion.Confidence);
        Assert.Equal("AB12CDE", Assert.Single(harness.Register.Requests).NormalizedVehicleRegistration);
    }

    [Fact]
    public async Task APdfWhoseOtherPhotographAgreesOnTheDominantPlateRegistersInsteadOfConflicting()
    {
        var pdf = Asset("images.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var firstPhoto = Asset(
            "page-1-image-1.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 547, height: 650);
        var secondPhoto = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 552, height: 650);
        var harness = new Harness(retainedAssets: [pdf, firstPhoto, secondPhoto]);
        harness.Engine.Enqueue(ThirdPartyBesideTheSubject());
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        var outcome = await harness.ApplyAsync();

        Assert.Equal(2, harness.Engine.Calls);
        Assert.Null(outcome.UnidentifiedGroup);
        Assert.Equal(
            ["AB12CDE", "AB12CDE"],
            harness.SuggestionStore.Records.Select(suggestion => suggestion.SuggestedRegistration));
        Assert.Equal("AB12CDE", Assert.Single(harness.Register.Requests).NormalizedVehicleRegistration);
    }

    [Fact]
    public async Task AGroupWhoseOtherMemberAgreesOnTheDominantPlateRegistersTheGroup()
    {
        var harness = new GroupHarness(memberCount: 2);
        harness.Engine.Enqueue(ThirdPartyBesideTheSubject());
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.Null(outcome.UnidentifiedGroup);
        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal("AB12CDE", registration.NormalizedVehicleRegistration);
        Assert.Equal(harness.GroupId, registration.SubmissionGroupId);
    }

    [Fact]
    public async Task ALargePlateBelowTheBarNeverOutranksAnAcceptedSmallPlate()
    {
        var harness = new Harness();
        harness.Engine.Enqueue(Plates(
            Plate("ZZ99ZZZ", 0.60, width: 240, height: 52),
            Plate("AB12CDE", 0.95, width: 60, height: 14)));

        await harness.ApplyAsync();

        var suggestion = Assert.Single(harness.SuggestionStore.Records);
        Assert.Equal(VrmRecognitionOutcomeKind.Suggested, suggestion.Outcome);
        Assert.Equal("AB12CDE", suggestion.SuggestedRegistration);
        Assert.Equal(0.95, suggestion.Confidence);
        Assert.Equal("AB12CDE", Assert.Single(harness.Register.Requests).NormalizedVehicleRegistration);
    }

    [Fact]
    public async Task PdfSuggestionPersistenceFailureOnSecondPhotoPropagatesWithoutRegistration()
    {
        var pdf = Asset("images.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
        var firstPhoto = Asset(
            "page-1-image-1.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 547, height: 650);
        var secondPhoto = Asset(
            "page-1-image-2.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded, contentLength: 90_000, width: 552, height: 650);
        var harness = new Harness(retainedAssets: [pdf, firstPhoto, secondPhoto]);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.SuggestionStore.FailOnRecordNumber = 2;

        var error = await Assert.ThrowsAsync<IOException>(() => harness.ApplyAsync());

        Assert.Equal("Simulated suggestion persistence failure.", error.Message);
        Assert.Equal(2, harness.Engine.Calls);
        Assert.Single(harness.SuggestionStore.Records);
        Assert.Empty(harness.Register.Requests);
    }

    [Fact]
    public async Task SingleRegistrationFailurePropagatesForDurableRetry()
    {
        var harness = new Harness();
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Register.FailForReceiptIds.Add(harness.Receipt.Id);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.ApplyAsync());

        Assert.Equal("Simulated transient concurrency failure registering this receipt.", error.Message);
        Assert.Empty(harness.Register.Requests);
        Assert.Null(harness.ImageIntakeQueries.Existing);
    }

    [Fact]
    public async Task ExistingRegistrationShortCircuitsTheScanAndRetriesPairingExactlyOnce()
    {
        var harness = new Harness(sourceChannel: IntakeSourceChannel.Mailbox);
        harness.ImageIntakeQueries.Existing = new ImageIntakeDetail(
            new(
                Guid.NewGuid(),
                new(
                    harness.Receipt.Id,
                    harness.Receipt.SourceIdentity,
                    harness.Receipt.SourceHash.ToLowerInvariant(),
                    Guid.NewGuid()),
                "AB12CDE",
                "AB12CDE-01"),
            DateTimeOffset.UtcNow,
            null,
            null);
        var caseId = Guid.NewGuid();
        harness.CaseCandidates.Candidates = [new(caseId, "QDS26013", 1, "AB12CDE", DateTimeOffset.UnixEpoch)];

        await harness.ApplyAsync();
        await harness.ApplyAsync();

        Assert.Equal(0, harness.Engine.Calls);
        Assert.Empty(harness.Register.Requests);
        Assert.Equal(caseId, Assert.Single(harness.MutationStore.AutoLinks).CaseId);
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, harness.ImageIntakeQueries.Existing!.State);
    }

    /// <summary>
    /// A photo link's batch was matched at its settle with the link's
    /// Principal and the typed date, which the group's own count does not
    /// see, so its group registers its record and never associates in the
    /// same pass, even with one eligible Case; the record pairs by the typed
    /// date afterwards.
    /// </summary>
    [Fact]
    public async Task APhotoLinkGroupWithOneEligibleCaseRegistersAndDoesNotAssociate()
    {
        var harness = new GroupHarness(memberCount: 2, sourceChannel: IntakeSourceChannel.PhotoCapture);
        harness.GroupStore.Group = harness.GroupStore.Group! with
        {
            DeclaredRegistration = "AB12CDE",
            DeclaredIncidentDate = new DateOnly(2026, 10, 28)
        };
        harness.CaseCandidates.Candidates = [new(Guid.NewGuid(), "QDS26013", 1, "AB12CDE", DateTimeOffset.UnixEpoch)];

        await harness.ApplyAsync(triggerOrdinal: 1);

        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal("AB12CDE", registration.NormalizedVehicleRegistration);
        Assert.Equal(harness.GroupId, registration.SubmissionGroupId);
        Assert.Empty(harness.MutationStore.AutoLinks);
        Assert.Equal(0, harness.Engine.Calls);
    }

    /// <summary>
    /// A WhatsApp burst is the unit even when it holds one image: it routes as
    /// a group, registers its one registration for the record to pair, and
    /// never associates a Case while it routes.
    /// </summary>
    [Fact]
    public async Task AWhatsAppBurstOfOneRoutesAsAGroupAndRegistersWithoutAssociating()
    {
        var harness = new GroupHarness(memberCount: 1, sourceChannel: IntakeSourceChannel.WhatsApp);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates = [new(Guid.NewGuid(), "QDS26013", 1, "AB12CDE", DateTimeOffset.UnixEpoch)];

        await harness.ApplyAsync(triggerOrdinal: 0);

        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal("AB12CDE", registration.NormalizedVehicleRegistration);
        Assert.Equal(harness.GroupId, registration.SubmissionGroupId);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task AWhatsAppBurstWhosePhotographsReadNoRegistrationIsOneUnidentifiedItem()
    {
        var harness = new GroupHarness(memberCount: 2, sourceChannel: IntakeSourceChannel.WhatsApp);

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.Empty(harness.Register.Requests);
        var request = Assert.IsType<Pegasus.Core.Intake.Unidentified.RegisterUnidentifiedRequest>(
            outcome.UnidentifiedGroup);
        Assert.Equal(Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.NoUsableIdentification, request.ReasonCode);
        Assert.Equal("group_no_accepted_vrm", request.SafeDetail);
    }

    [Fact]
    public async Task GroupRegistrationFailureReportsGroupPendingInsteadOfFallingBack()
    {
        // The grouped-image straggler contract, kept under the
        // group-as-registration-unit shape:
        // the group's one registration attempt loses a transient concurrency
        // race (simulated here as a recoverable exception from the register
        // port). The trigger member must be reported back as GroupPending,
        // never silently left to fall through to the instruction-fallback/
        // Unidentified path with its NeedsSorting decision looking final.
        var harness = new GroupHarness(memberCount: 2);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Register.FailForReceiptIds.Add(harness.Receipts[0].Id);

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.True(outcome.GroupPending);
        Assert.Equal(IntakeDecision.NeedsSorting, outcome.Receipt.Decision);
        Assert.Empty(harness.Register.Requests);
    }

    [Fact]
    public async Task ConflictingImageMembersReturnOneGroupOriginAndTheConflictingReason()
    {
        var harness = new GroupHarness(memberCount: 2);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("BX69YLM", 0.95));
        var first = await harness.ApplyAsync(triggerOrdinal: 0);
        var second = await harness.ApplyAsync(triggerOrdinal: 1);
        var request = Assert.IsType<Pegasus.Core.Intake.Unidentified.RegisterUnidentifiedRequest>(first.UnidentifiedGroup);
        Assert.Equal(Pegasus.Core.Intake.Unidentified.UnidentifiedOrigin.SubmissionGroup(harness.GroupId), request.Origin);
        Assert.Equal(Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.ConflictingIdentification, request.ReasonCode);
        Assert.Equal("conflicting_vrms", request.SafeDetail);
        var replay = Assert.IsType<Pegasus.Core.Intake.Unidentified.RegisterUnidentifiedRequest>(second.UnidentifiedGroup);
        Assert.Equal(request.Origin, replay.Origin);
        Assert.Equal(request.ReasonCode, replay.ReasonCode);
        Assert.Equal(request.SafeDetail, replay.SafeDetail);
        Assert.Equal(request.OperationKey, replay.OperationKey);
        Assert.Equal(request.CreatedAtUtc, replay.CreatedAtUtc);
        Assert.Equal(ActorKind.SystemWorker, request.Actor.Kind);
        Assert.Equal(ImageIntakeAutomation.ActorId, request.Actor.SubjectId);
        Assert.Empty(request.Actor.Roles);
        Assert.Equal(request.Actor.Kind, replay.Actor.Kind);
        Assert.Equal(request.Actor.SubjectId, replay.Actor.SubjectId);
        Assert.True(request.Actor.Roles.SetEquals(replay.Actor.Roles));
        Assert.False(first.GroupPending);
        Assert.Empty(harness.Register.Requests);
    }

    [Fact]
    public async Task AmbiguousGroupEligibilityHandsOffDespiteAPerMemberExactMatch()
    {
        // Both members read the same registration, but the group holds two
        // raw candidates for it — one an exact match, one a one-character-
        // longer fuzzy match. Past its wait the group hands off to
        // ImageIntake however many Cases carry its read. A member-level candidate
        // search would, on its own, resolve the ambiguity by exact match and
        // associate — that must never overrule the group decision.
        var harness = new GroupHarness(
            memberCount: 2,
            receivedAtUtc: DateTimeOffset.UtcNow - IntakeEscapeWindow.Length - TimeSpan.FromMinutes(1));
        harness.Engine.Enqueue(Suggested("BX69YLM", 0.95));
        harness.Engine.Enqueue(Suggested("BX69YLM", 0.95));
        var exactCaseId = Guid.NewGuid();
        harness.CaseCandidates.Candidates =
        [
            new(exactCaseId, "QDS26010", 1, "BX69YLM", DateTimeOffset.UnixEpoch),
            new(Guid.NewGuid(), "QDS26011", 1, "BX69YLMA", DateTimeOffset.UnixEpoch)
        ];

        await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.Empty(harness.MutationStore.AutoLinks);
        // Registration still happens — once for the group, with the read
        // itself (no guessed completion between the two candidates).
        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal("BX69YLM", registration.NormalizedVehicleRegistration);
        Assert.Equal(harness.GroupId, registration.SubmissionGroupId);
    }

    [Fact]
    public async Task AGroupRegistrationReassertsEachStillPendingMembersDecision()
    {
        // A straggler re-driven after its group already registered replays
        // the registration without touching receipts; the automation then
        // re-asserts the registered decision for every member still at
        // Needs sorting through the existing re-assert convention.
        var harness = new GroupHarness(memberCount: 2);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.Equal(2, harness.ImageIntakeQueries.EnsureRegisteredCalls);
    }

    [Fact]
    public async Task RecognitionRunsOnceEvenWhenTheGroupIsTriggeredTwice()
    {
        var harness = new GroupHarness(memberCount: 2);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        await harness.ApplyAsync(triggerOrdinal: 1);
        await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.Equal(2, harness.Engine.Calls);
    }

    [Fact]
    public async Task ManualGroupMatchWaitsWithoutRegistering()
    {
        var harness = new GroupHarness(memberCount: 2);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates = [new(Guid.NewGuid(), "QDS26013", 1, "AB12CDE", DateTimeOffset.UnixEpoch)];

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.True(outcome.AwaitingStaffDecision);
        Assert.False(outcome.GroupPending);
        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task ManualGroupMatchPastTheWindowRegistersTheGroupOnce()
    {
        var harness = new GroupHarness(
            memberCount: 2,
            receivedAtUtc: DateTimeOffset.UtcNow - IntakeEscapeWindow.Length - TimeSpan.FromMinutes(1));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates = [new(Guid.NewGuid(), "QDS26013", 1, "AB12CDE", DateTimeOffset.UnixEpoch)];

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.False(outcome.AwaitingStaffDecision);
        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal(harness.GroupId, registration.SubmissionGroupId);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task DeclinedManualGroupMatchRegistersTheGroup()
    {
        var harness = new GroupHarness(
            memberCount: 2,
            imageMatchDeclined: new("staff-1", DateTimeOffset.UtcNow));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates = [new(Guid.NewGuid(), "QDS26013", 1, "AB12CDE", DateTimeOffset.UnixEpoch)];

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.False(outcome.AwaitingStaffDecision);
        Assert.Single(harness.Register.Requests);
    }

    [Fact]
    public async Task ManualGroupWithNoMatchRegistersTheGroup()
    {
        var harness = new GroupHarness(memberCount: 2);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.False(outcome.AwaitingStaffDecision);
        // The group is the registration unit: one registration for the whole
        // submission group, keyed to the group and originating from its
        // lowest-ordinal image member — never one per member.
        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal(harness.GroupId, registration.SubmissionGroupId);
        Assert.Equal($"image-intake-register:group:{harness.GroupId:N}", registration.OperationKey);
        Assert.Equal(harness.Receipts[0].Id, registration.Origin.ReceiptId);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task AStaffLinkedMemberNeitherWaitsNorRegistersTheGroup()
    {
        var harness = new GroupHarness(memberCount: 2);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.CaseCandidates.Candidates = [new(Guid.NewGuid(), "QDS26013", 1, "AB12CDE", DateTimeOffset.UnixEpoch)];
        // Staff linked then reversed the first member: the decision is theirs.
        harness.ReplaceReceipt(0, harness.Receipts[0] with
        {
            ManualAssociationVersion = 1,
            ManualAssociationActorKind = ActorKind.Staff
        });

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.False(outcome.AwaitingStaffDecision);
        Assert.False(outcome.GroupPending);
        Assert.Empty(harness.Register.Requests);
    }

    [Fact]
    public async Task AGroupWithFewerStagedMembersThanDeclaredNeverFinalizes()
    {
        // The originating submission declared three files; only the one
        // that triggered automation has landed as a member row so far. The
        // group must not be evaluated as complete just because every row
        // that happens to exist also has a receipt.
        var harness = new GroupHarness(memberCount: 1, expectedMemberCount: 3);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        await harness.ApplyAsync(triggerOrdinal: 0);

        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    [Fact]
    public async Task ANonImageGroupMemberIsExcludedFromRecognitionAndDoesNotBlockTheDecision()
    {
        var harness = new GroupHarness(
            memberCount: 2,
            mediaTypeByOrdinal: new Dictionary<int, string> { [1] = "application/pdf" });
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        await harness.ApplyAsync(triggerOrdinal: 0);

        Assert.Equal(1, harness.Engine.Calls);
        Assert.Single(harness.Register.Requests);
        Assert.Empty(harness.MutationStore.AutoLinks);
    }

    private static VrmRecognitionResult Suggested(string registration, double confidence) =>
        Plates(new VrmPlateCandidate(registration, registration, confidence, null));

    private static VrmRecognitionResult Plates(params VrmPlateCandidate[] plates) => new(
        VrmRecognitionOutcomeKind.Suggested,
        plates,
        "fast-alpr-onnx",
        "1",
        "plate-detection=abc;plate-recognition=def");

    private static VrmPlateCandidate Plate(string registration, double confidence, double width, double height) =>
        new(registration, registration, confidence, new VrmPlateBounds(10, 20, 10 + width, 20 + height));

    /// <summary>A small, more confident third-party plate beside the subject vehicle's larger plate.</summary>
    private static VrmRecognitionResult ThirdPartyBesideTheSubject() => Plates(
        Plate("ZZ99ZZZ", 0.97, width: 60, height: 14),
        Plate("AB12CDE", 0.88, width: 240, height: 52));

    private static byte[] ContentFor(string identity, long contentLength)
    {
        var bytes = new byte[checked((int)contentLength)];
        var seed = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        for (var index = 0; index < bytes.Length; index++)
        {
            bytes[index] = seed[index % seed.Length];
        }

        return bytes;
    }

    private static string HashFor(string identity, long contentLength) =>
        Convert.ToHexString(SHA256.HashData(ContentFor(identity, contentLength)));

    private static IntakeAssetRecord Asset(
        string fileName,
        string mediaType,
        IntakeAssetKind kind,
        IntakeAssetDisposition disposition,
        long contentLength = -1,
        int? width = null,
        int? height = null,
        int? pageNumber = null)
    {
        var length = contentLength < 0 ? DefaultImageContentLength : contentLength;
        return new(
            Guid.NewGuid(),
            "uploaded source",
            fileName,
            mediaType,
            kind,
            disposition,
            length,
            HashFor(fileName, length),
            $"storage/{Guid.NewGuid():N}",
            pageNumber,
            null,
            width,
            height);
    }

    [Fact]
    public async Task ACapturePdfsPrintedRegistrationPairsItsPhotographsWithoutPlateReads()
    {
        var harness = CaptureHarness("AB12CDE");
        harness.Engine.Enqueue(Suggested("ZZ99ZZZ", 0.99));
        harness.CaseCandidates.Candidates =
        [
            new(Guid.NewGuid(), "QDS26001", 3, "AB12CDE", DateTimeOffset.UnixEpoch)
        ];

        var outcome = await harness.ApplyAsync();

        Assert.True(outcome.AssociatedCase);
        Assert.Equal(0, harness.Engine.Calls);
        Assert.Empty(harness.SuggestionStore.Records);
        Assert.Empty(harness.Register.Requests);
        var association = Assert.Single(harness.AssociationStore.Requests);
        Assert.Equal(harness.CaseCandidates.Candidates[0].CaseId, association.CaseId);
        Assert.Contains("printed on the capture document", association.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APrintedRegistrationIsCompleteSoItNeverFillsInANearMiss()
    {
        // The lone candidate a truncated plate read would complete from.
        var harness = CaptureHarness("AB12CDE");
        harness.CaseCandidates.Candidates =
        [
            new(Guid.NewGuid(), "QDS26003", 2, "AB12CDEX", DateTimeOffset.UnixEpoch)
        ];

        var outcome = await harness.ApplyAsync();

        Assert.Empty(harness.AssociationStore.Requests);
        Assert.Empty(harness.Register.Requests);
        Assert.False(outcome.AssociatedCase);
        Assert.Equal(0, harness.Engine.Calls);
    }

    /// <summary>
    /// A vehicle-capture document is images for an existing Case, never new
    /// work: with no Case holding its printed
    /// registration nothing registers, the e-mail stays No Case Found with its
    /// photographs, and no plate read is attempted. A staff forward of the same
    /// document takes this same path, so a second Image Intake for the
    /// registration cannot arise from it.
    /// </summary>
    [Fact]
    public async Task ACapturePdfWhosePrintedRegistrationMatchesNoCaseRegistersNothing()
    {
        var harness = CaptureHarness("LS74JYY");
        harness.Engine.Enqueue(Suggested("LS74JYY", 0.99));
        harness.CaseCandidates.Candidates = [];

        var outcome = await harness.ApplyAsync();

        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.AssociationStore.Requests);
        Assert.False(outcome.AssociatedCase);
        Assert.Null(outcome.UnidentifiedGroup);
        Assert.True(outcome.WaitsInNoCaseFound);
        Assert.Equal(0, harness.Engine.Calls);
        Assert.Empty(harness.SuggestionStore.Records);
    }

    /// <summary>
    /// A capture document staff upload by hand, with no Case holding its
    /// printed registration, registers an Image intake under that registration
    /// so staff have a record to link: only mail, or a staff forward of it,
    /// waits in No Case Found.
    /// </summary>
    [Fact]
    public async Task AHandUploadedCapturePdfWhosePrintedRegistrationMatchesNoCaseRegisters()
    {
        var harness = new Harness(
            sourceChannel: IntakeSourceChannel.ManualUpload,
            retainedAssets:
            [
                Asset("LINE_LEVEL_ESTIMATE.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source),
                Asset("page-3-image-1.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
                    IntakeAssetDisposition.Embedded, contentLength: 30_236, width: 800, height: 600)
            ],
            printedRegistration: "LS74JYY");
        harness.CaseCandidates.Candidates = [];

        var outcome = await harness.ApplyAsync();

        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal("LS74JYY", registration.NormalizedVehicleRegistration);
        Assert.False(outcome.WaitsInNoCaseFound);
        Assert.False(outcome.AssociatedCase);
        Assert.Empty(harness.AssociationStore.Requests);
        Assert.Equal(0, harness.Engine.Calls);
    }

    /// <summary>
    /// A hand upload still waits for staff when a Case holds the printed
    /// registration, as any upload does.
    /// </summary>
    [Fact]
    public async Task AHandUploadedCapturePdfWhosePrintedRegistrationMatchesACaseWaitsForStaff()
    {
        var harness = new Harness(
            sourceChannel: IntakeSourceChannel.ManualUpload,
            retainedAssets:
            [
                Asset("LINE_LEVEL_ESTIMATE.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source),
                Asset("page-3-image-1.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
                    IntakeAssetDisposition.Embedded, contentLength: 30_236, width: 800, height: 600)
            ],
            inGroup: true,
            printedRegistration: "LS74JYY");
        harness.CaseCandidates.Candidates =
        [
            new(Guid.NewGuid(), "QDS26001", 3, "LS74JYY", DateTimeOffset.UnixEpoch)
        ];

        var outcome = await harness.ApplyAsync();

        Assert.True(outcome.AwaitingStaffDecision);
        Assert.Empty(harness.Register.Requests);
        Assert.Empty(harness.AssociationStore.Requests);
    }

    /// <summary>
    /// A hand-uploaded group that holds a capture document registers from its
    /// photographs' plate reads, as every group does: the printed registration
    /// is not read for a group.
    /// </summary>
    [Fact]
    public async Task AHandUploadedGroupHoldingACapturePdfRegistersFromItsPlateReads()
    {
        var harness = new GroupHarness(memberCount: 2, firstMemberPrintedRegistration: "ZZ99ZZZ");
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));

        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);

        Assert.False(outcome.WaitsInNoCaseFound);
        var registration = Assert.Single(harness.Register.Requests);
        Assert.Equal("AB12CDE", registration.NormalizedVehicleRegistration);
        Assert.Equal(harness.GroupId, registration.SubmissionGroupId);
    }

    /// <summary>
    /// Through the queued caller, on its first pass and on a completed
    /// redelivery, a capture e-mail whose printed registration no Case holds
    /// gets no Image intake, no Case and no Unidentified item: it stays
    /// image-only and NeedsSorting, waiting in No Case Found (docs/product/intake.md). The plain photograph e-mail the
    /// same caller processes next is still registered Unidentified.
    /// </summary>
    [Theory]
    [InlineData("live")]
    [InlineData("replay")]
    public async Task AQueuedCaptureEmailNoCaseHoldsIsNotRegisteredUnidentified(string path)
    {
        var replay = path == "replay";
        var register = new CountingRegisterUnidentified();
        var capture = CaptureHarness("LS74JYY");
        capture.CaseCandidates.Candidates = [];

        var outcome = await ProcessQueuedAsync(capture, register, replay);

        Assert.Equal(
            replay ? QueuedIntakeProcessingOutcome.NoOp : QueuedIntakeProcessingOutcome.Completed,
            outcome);
        Assert.Equal(0, register.Calls);
        Assert.Empty(capture.Register.Requests);
        Assert.Empty(capture.AssociationStore.Requests);
        var stored = Assert.IsType<IntakeReceipt>(
            await capture.ReceiptQueries.GetAsync(capture.Receipt.Id, CancellationToken.None));
        Assert.Null(stored.CurrentCaseId);
        Assert.Equal(IntakeDecision.NeedsSorting, stored.Decision);
        Assert.True(ImageIntakeLifecycleRules.IsImageOnlyMaterial(stored));

        var following = new Harness(sourceChannel: IntakeSourceChannel.Mailbox);

        await ProcessQueuedAsync(following, register, replay);

        Assert.Equal(1, register.Calls);
        Assert.Empty(following.Register.Requests);
    }

    /// <summary>
    /// Runs one harness receipt through <see cref="ProcessQueuedIntake"/>:
    /// a claimed work item whose evaluation is already recorded, or a
    /// completed redelivery of it.
    /// </summary>
    private static async Task<QueuedIntakeProcessingOutcome> ProcessQueuedAsync(
        Harness harness,
        CountingRegisterUnidentified register,
        bool replay)
    {
        var receipt = harness.Receipt;
        harness.ReceiptQueries.Receipt = receipt;
        var stagedReceiptId = Guid.NewGuid();
        var evaluation = new IntakeEvaluationRevision(
            Guid.NewGuid(), stagedReceiptId, receipt.Id, 1, receipt.ReceivedAtUtc);
        var workItem = new IntakeWorkItem(
            Guid.NewGuid(),
            stagedReceiptId,
            "queued-capture",
            IntakeWorkState.Processing,
            1,
            receipt.ReceivedAtUtc,
            "lease",
            null,
            receipt.Id,
            null,
            HasPendingEvaluation: true);
        var staged = new IntakeStagedReceipt(
            stagedReceiptId,
            receipt.SourceFileName,
            receipt.MediaType,
            receipt.SourceLength,
            receipt.SourceHash,
            receipt.SourceIdentity,
            receipt.ReceivedAtUtc,
            "system-worker:mailbox",
            "staging/source",
            receipt.ReceivedAtUtc);
        var work = Forwarder.For<IIntakeWorkStore>(null);
        work.Overrides[nameof(IIntakeWorkStore.ClaimProcessingAsync)] =
            _ => Task.FromResult<(IntakeWorkItem WorkItem, IntakeStagedReceipt Receipt)?>(
                replay ? null : (workItem, staged));
        work.Overrides[nameof(IIntakeWorkStore.GetCompletedEvaluationAsync)] =
            _ => Task.FromResult<IntakeEvaluationRevision?>(evaluation);
        work.Overrides[nameof(IIntakeWorkStore.RecordEvaluationAsync)] = _ => Task.FromResult(evaluation);
        work.Overrides[nameof(IIntakeWorkStore.CompleteProcessingAsync)] = _ => Task.CompletedTask;
        var artifacts = Forwarder.For<IIntakeArtifactStore>(null);
        artifacts.Overrides[nameof(IIntakeArtifactStore.TryCompleteStagedAsync)] = _ => Task.FromResult(true);
        var allocation = Forwarder.For<IAllocateIntake>(null);
        allocation.Overrides[nameof(IAllocateIntake.AttemptAutomaticAsync)] =
            _ => Task.FromResult<IntakeAllocationResult?>(null);
        var processIntake = new ProcessIntake(
            null!,
            (IIntakeReceiptStore)Forwarder.For<IIntakeReceiptStore>(null).Proxy,
            harness.ArtifactStore,
            null!,
            null!,
            null!,
            [],
            null!,
            TimeProvider.System);
        var processor = new ProcessQueuedIntake(
            (IIntakeWorkStore)work.Proxy,
            (IIntakeArtifactStore)artifacts.Proxy,
            processIntake,
            harness.ReceiptQueries,
            (Pegasus.Core.Triage.ICreateTriageFromIntake)
                Forwarder.For<Pegasus.Core.Triage.ICreateTriageFromIntake>(null).Proxy,
            (Pegasus.Core.Triage.ITriagePrincipalGate)
                Forwarder.For<Pegasus.Core.Triage.ITriagePrincipalGate>(null).Proxy,
            (Pegasus.Core.Intake.IAutomaticCaseAssociationStore)
                Forwarder.For<Pegasus.Core.Intake.IAutomaticCaseAssociationStore>(null).Proxy,
            (IAllocateIntake)allocation.Proxy,
            TimeProvider.System,
            (IIntakeOcrOperationStore)Forwarder.For<IIntakeOcrOperationStore>(null).Proxy,
            harness.Automation,
            register);

        return (await processor.ProcessAsync(stagedReceiptId)).Outcome;
    }

    private static Harness CaptureHarness(string printedRegistration) =>
        new(
            sourceChannel: IntakeSourceChannel.Mailbox,
            retainedAssets:
            [
                Asset("LINE_LEVEL_ESTIMATE.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source),
                Asset("page-3-image-1.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
                    IntakeAssetDisposition.Embedded, contentLength: 30_236, width: 800, height: 600)
            ],
            printedRegistration: printedRegistration);

    private sealed class Harness
    {
        public Harness(
            int assetCount = 1,
            string mediaType = "image/jpeg",
            Guid? manualLinkedCaseId = null,
            IntakeSourceChannel sourceChannel = IntakeSourceChannel.ManualUpload,
            IReadOnlyList<IntakeAssetRecord>? retainedAssets = null,
            bool inGroup = false,
            DateTimeOffset? groupReceivedAtUtc = null,
            ImageMatchDeclined? imageMatchDeclined = null,
            string? printedRegistration = null,
            IReadOnlyList<IntakeEvidence>? evidence = null,
            Guid? declaredCaseId = null,
            int expectedMemberCount = 1,
            MailClassificationResult? classification = null)
        {
            var assets = retainedAssets?.ToArray() ?? Enumerable.Range(0, assetCount)
                .Select(index =>
                {
                    var kind = index == 0
                        ? IntakeAssetKind.Source
                        : IntakeAssetKind.Attachment;
                    var fileName = $"vehicle-{index}.jpg";
                    return new IntakeAssetRecord(
                        Guid.NewGuid(),
                        "uploaded source",
                        fileName,
                        mediaType,
                        kind,
                        kind == IntakeAssetKind.Source
                            ? IntakeAssetDisposition.Source
                            : IntakeAssetDisposition.Attachment,
                        DefaultImageContentLength,
                        HashFor(fileName, DefaultImageContentLength),
                        $"storage/{index}",
                        null,
                        null,
                        null,
                        null);
                })
                .ToArray();
            var source = assets.Single(asset => asset.Kind == IntakeAssetKind.Source
                && asset.Disposition == IntakeAssetDisposition.Source);
            Receipt = new IntakeReceipt(
                Guid.NewGuid(),
                source.FileName,
                source.MediaType,
                source.ContentLength,
                source.ContentHash,
                new IntakeSourceIdentity(sourceChannel, "receipt-token"),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                IntakeDecision.NeedsSorting,
                "The readable content does not provide enough evidence to suggest a principal.",
                evidence ?? [],
                [],
                null,
                [],
                null,
                null,
                false,
                "intake_source_reader",
                "1",
                null,
                null,
                assets,
                ManualLinkedCaseId: manualLinkedCaseId,
                ManualAssociationVersion: manualLinkedCaseId is null ? null : 0,
                MailClassificationDecision: classification,
                DeclaredCaseId: declaredCaseId);
            foreach (var asset in assets)
            {
                ArtifactStore.Content[asset.StorageKey] = ContentFor(
                    asset.FileName,
                    asset.ContentLength);
            }

            Register.ImageStore = ImageIntakeQueries;
            ImageIntakeQueries.ReceiptQueries = ReceiptQueries;
            MutationStore.ReceiptQueries = ReceiptQueries;
            AssociationStore.ReceiptQueries = ReceiptQueries;
            if (inGroup)
            {
                // A manual upload of one file is still a submission group.
                GroupStore.Group = new IntakeSubmissionGroup(
                    Guid.NewGuid(),
                    sourceChannel,
                    "receipt-token",
                    expectedMemberCount,
                    "staff:test",
                    groupReceivedAtUtc ?? DateTimeOffset.UtcNow,
                    [],
                    ImageMatchDeclined: imageMatchDeclined);
            }
            Automation = new ImageIntakeAutomation(
                Engine,
                SuggestionStore,
                ArtifactStore,
                OriginResolver,
                ImageIntakeQueries,
                Register,
                CaseCandidates,
                ReceiptQueries,
                new ImageIntakeCasePairing(
                    ImageIntakeQueries,
                    CaseCandidates,
                    MutationStore,
                    TimeProvider.System,
                    new CommittedWorkPublisherDouble(),
                    ReceiptQueries),
                TimeProvider.System,
                AssociationStore,
                inGroup ? GroupStore : null,
                triageQueries: TriageQueries,
                captureReadings: printedRegistration is null
                    ? null
                    : new RecordedVehicleCaptureReading(new VehicleCaptureFixture.Analyses().Record(
                        Receipt,
                        Receipt.AssetRecords.Single(asset => asset.MediaType == "application/pdf"),
                        VehicleCaptureFixture.Rows((ThirdPartyReportFields.Registration, printedRegistration)))));
        }

        public IntakeReceipt Receipt { get; }

        public FakeEngine Engine { get; } = new();

        public FakeSuggestionStore SuggestionStore { get; } = new();

        public FakeArtifactStore ArtifactStore { get; } = new();

        public FakeOriginResolver OriginResolver { get; } = new();

        public FakeImageIntakeQueries ImageIntakeQueries { get; } = new();

        public FakeRegister Register { get; } = new();

        public FakeCaseCandidates CaseCandidates { get; } = new();

        public FakeMutationStore MutationStore { get; } = new();

        public FakeAssociationStore AssociationStore { get; } = new();

        public FakeGroupStore GroupStore { get; } = new();

        public FakeReceiptQueries ReceiptQueries { get; } = new();

        public Pegasus.Core.Tests.Intake.ReconcileUnidentifiedDestinationsTests.FakeTriageQueries TriageQueries { get; } = new();

        public ImageIntakeAutomation Automation { get; }

        public Task<ImageIntakeAutomationOutcome> ApplyAsync()
        {
            OriginResolver.Origin = new ImageIntakeOrigin(
                Receipt.Id,
                Receipt.SourceIdentity,
                Receipt.SourceHash.ToLowerInvariant(),
                Guid.NewGuid());
            ReceiptQueries.Receipt = Receipt;
            return Automation.ApplyAsync(Receipt, CancellationToken.None);
        }

        public Task<string?> ReadMailedPhotographsAsync() =>
            Automation.ReadMailedPhotographsAsync(Receipt, CancellationToken.None);
    }

    private sealed class FakeEngine : IVrmRecognitionEngine
    {
        private readonly Queue<VrmRecognitionResult> results = new();

        public int Calls { get; private set; }

        public void Enqueue(VrmRecognitionResult result) => results.Enqueue(result);

        public Task<VrmRecognitionResult> RecognizeAsync(
            ReadOnlyMemory<byte> imageBytes,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(results.Count > 0
                ? results.Dequeue()
                : new VrmRecognitionResult(
                    VrmRecognitionOutcomeKind.NoReadableResult,
                    [],
                    "fast-alpr-onnx",
                    "1",
                    string.Empty));
        }
    }

    private sealed class FakeSuggestionStore : IVrmSuggestionStore
    {
        public List<ImageVrmSuggestion> Records { get; } = [];

        public List<ImageVrmSuggestionDispositionRequest> Dispositions { get; } = [];

        public int? FailOnRecordNumber { get; set; }

        public int RecordCalls { get; private set; }

        public Task<ImageVrmSuggestion> RecordAsync(
            ImageVrmSuggestionDraft draft,
            CancellationToken cancellationToken)
        {
            RecordCalls++;
            if (FailOnRecordNumber == RecordCalls)
            {
                throw new IOException("Simulated suggestion persistence failure.");
            }
            var suggestion = new ImageVrmSuggestion(
                Guid.NewGuid(),
                draft.IntakeReceiptId,
                draft.IntakeAssetId,
                draft.StorageKey,
                draft.ContentHash,
                draft.EngineKey,
                draft.EngineVersion,
                draft.ModelHashes,
                draft.Outcome,
                draft.SuggestedRegistration,
                draft.Confidence,
                draft.FailureCode,
                draft.FailureReason,
                DateTimeOffset.UtcNow,
                ImageVrmSuggestionDisposition.Pending,
                null,
                null,
                null);
            Records.Add(suggestion);
            return Task.FromResult(suggestion);
        }

        public Task<IReadOnlyList<ImageVrmSuggestion>> ListForReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ImageVrmSuggestion>>(
                Records.Where(record => record.IntakeReceiptId == intakeReceiptId).ToArray());

        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageVrmSuggestion>>> ListForReceiptsAsync(
            IReadOnlyCollection<Guid> intakeReceiptIds,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<ImageVrmSuggestion>>>(
                intakeReceiptIds.Distinct().ToDictionary(
                    id => id,
                    id => (IReadOnlyList<ImageVrmSuggestion>)Records
                        .Where(record => record.IntakeReceiptId == id)
                        .ToArray()));

        public Task<ImageVrmSuggestion> SetDispositionAsync(
            ImageVrmSuggestionDispositionRequest request,
            CancellationToken cancellationToken)
        {
            Dispositions.Add(request);
            var suggestion = Records.Single(record => record.Id == request.SuggestionId);
            return Task.FromResult(suggestion with { Disposition = request.Disposition });
        }
    }

    private sealed class FakeArtifactStore : IIntakeArtifactStore
    {
        public Dictionary<string, byte[]> Content { get; } = [];

        public Task<string> StoreAsync(
            string contentHash,
            ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(
            string storageKey,
            CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(
                Content.TryGetValue(storageKey, out var bytes) ? bytes : null);

        public Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId,
            string contentHash,
            Stream content,
            long contentLength,
            DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeOriginResolver : IImageIntakeOriginResolver
    {
        public ImageIntakeOrigin? Origin { get; set; }

        public Dictionary<Guid, ImageIntakeOrigin> Origins { get; } = [];

        public Task<ImageIntakeOrigin?> ResolveOriginAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) =>
            Task.FromResult(
                Origins.TryGetValue(intakeReceiptId, out var origin) ? origin : Origin);
    }

    private sealed class FakeImageIntakeQueries : IImageIntakeStore
    {
        public FakeReceiptQueries ReceiptQueries { get; set; } = null!;

        public Task<IReadOnlyList<ImageIntakeImage>> ListImagesAsync(Guid imageIntakeId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ImageIntakeImage>>(ReceiptQueries.Receipts
                .Where(ImageIntakeLifecycleRules.IsImageOnlyMaterial)
                .Select(receipt => new ImageIntakeImage(receipt.Id, receipt.SourceFileName, receipt.MediaType)).ToArray());

        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>> ListImagesAsync(
            IReadOnlyCollection<Guid> imageIntakeIds,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<ImageIntakeImage> images = ReceiptQueries.Receipts
                .Where(ImageIntakeLifecycleRules.IsImageOnlyMaterial)
                .Select(receipt => new ImageIntakeImage(receipt.Id, receipt.SourceFileName, receipt.MediaType))
                .ToArray();
            return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>>(
                imageIntakeIds.Distinct().ToDictionary(imageIntakeId => imageIntakeId, _ => images));
        }

        public Task<ImageIntakeRecord> MergeAsync(MergeImageInitiatedCaseRequest request, CancellationToken cancellationToken)
        {
            Assert.All(ReceiptQueries.Receipts.Where(ImageIntakeLifecycleRules.IsImageOnlyMaterial),
                receipt => Assert.Equal(request.CaseId, receipt.CurrentCaseId));
            var record = Existing!.Record with { State = ImageInitiatedCaseState.MergedIntoInstructionCase, MergedIntoCaseId = request.CaseId };
            Existing = Existing with { Record = record, AssociatedCaseId = request.CaseId };
            return Task.FromResult(record);
        }

        public Task<IReadOnlyList<ImageIntakeSummary>> ListPendingPairingAsync(
            int maximumItems, Guid? caseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ImageIntakeDetail? Existing { get; set; }

        public int EnsureRegisteredCalls { get; private set; }

        public Task<ImageIntakeOperationReplay?> ProbeRegisterReplayAsync(
            RegisterImageIntakeRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult<ImageIntakeOperationReplay?>(null);

        public Task<ImageIntakeRecord> RegisterAsync(
            RegisterImageIntakeRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task EnsureRegisteredReceiptDecisionAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken)
        {
            EnsureRegisteredCalls++;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ImageIntakeSummary>> ListAsync(
            bool? associated,
            ImageInitiatedCaseState? state,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ImageIntakeSummary>>([]);

        public Task<ImageIntakeDetail?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<ImageIntakeDetail?>(null);

        public Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<ImageIntakeDetail?> GetByReferenceAsync(
            string imageIntakeReference,
            CancellationToken cancellationToken) =>
            Task.FromResult<ImageIntakeDetail?>(null);

        public Task<ImageIntakeDetail?> GetByOriginReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) => Task.FromResult(Existing);

        public Task<ImageIntakeRecord?> GetRecordByOriginReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) => Task.FromResult(Existing?.Record);

        public Task<IReadOnlyList<ImageIntakeSummary>> ListForCaseAsync(
            Guid caseId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ImageIntakeSummary>>([]);

        public Task<IReadOnlyList<ImageIntakeSummary>> SearchByRegistrationAsync(
            string normalizedVehicleRegistration,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ImageIntakeSummary>>([]);
    }

    private sealed class FakeRegister : IRegisterImageIntake
    {
        public FakeImageIntakeQueries ImageStore { get; set; } = null!;

        public int GroupExpectedMemberCount { get; set; } = 1;

        public List<RegisterImageIntakeRequest> Requests { get; } = [];

        /// <summary>
        /// Simulates a member's registration losing a transient concurrency
        /// race (e.g. the shared VRM-sequence row) — a recoverable exception
        /// the caller is expected to
        /// report back as pending rather than silently absorb.
        /// </summary>
        public HashSet<Guid> FailForReceiptIds { get; } = [];

        public Task<ImageIntakeRecord> ExecuteAsync(
            RegisterImageIntakeRequest request,
            CancellationToken cancellationToken)
        {
            ImageIntakeLifecycleRules.ValidateRegister(request);
            if (FailForReceiptIds.Contains(request.Origin.ReceiptId))
            {
                throw new InvalidOperationException(
                    "Simulated transient concurrency failure registering this receipt.");
            }

            Requests.Add(request);
            var record = new ImageIntakeRecord(
                Guid.NewGuid(),
                request.Origin,
                request.NormalizedVehicleRegistration,
                ImageIntakeReferenceFormat.Create(request.NormalizedVehicleRegistration, 1),
                SubmissionGroupId: request.SubmissionGroupId);
            ImageStore.Existing = new(record, DateTimeOffset.UtcNow, null, null,
                GroupExpectedMemberCount: GroupExpectedMemberCount);
            return Task.FromResult(record);
        }
    }

    private sealed class FakeCaseCandidates : IImageIntakeCaseCandidates
    {
        public IReadOnlyList<ImageIntakeCaseCandidate> Candidates { get; set; } = [];

        public Task<IReadOnlyList<ImageIntakeCaseCandidate>> FindEligibleByRegistrationAsync(
            string normalizedVehicleRegistration,
            CancellationToken cancellationToken) => Task.FromResult(Candidates);
    }

    private sealed class FakeMutationStore : IIntakeMutationStore
    {
        public FakeReceiptQueries ReceiptQueries { get; set; } = null!;
        public List<AutomaticIntakeLinkRequest> AutoLinks { get; } = [];

        public Task<IntakeReceipt> ResolveAsync(
            ResolveIntakeRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IntakeReceipt> ScheduleReevaluationAsync(
            ReevaluateIntakeRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IntakeReceipt> ScheduleOcrRetryAsync(
            RetryIntakeOcrRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task LinkAsync(
            LinkIntakeRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ReverseLinkAsync(
            ReverseIntakeLinkRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<long> AutoLinkAsync(
            AutomaticIntakeLinkRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken)
        {
            AutoLinks.Add(request);
            if (ReceiptQueries.Receipt?.Id == request.ReceiptId)
            {
                ReceiptQueries.Receipt = ReceiptQueries.Receipt with
                { ManualLinkedCaseId = request.CaseId, ManualAssociationVersion = 0 };
            }
            var index = ReceiptQueries.Receipts.FindIndex(receipt => receipt.Id == request.ReceiptId);
            if (index >= 0)
            {
                ReceiptQueries.Receipts[index] = ReceiptQueries.Receipts[index] with
                { ManualLinkedCaseId = request.CaseId, ManualAssociationVersion = 0 };
            }
            return Task.FromResult(request.ExpectedCaseVersion + 1);
        }
    }

    private sealed class FakeAssociationStore : Pegasus.Core.Intake.IAutomaticCaseAssociationStore
    {
        public FakeReceiptQueries ReceiptQueries { get; set; } = null!;
        public List<AutomaticCaseAssociationRequest> Requests { get; } = [];

        public Task<AutomaticCaseAssociationOutcome> AssociateFromMatchAsync(
            AutomaticCaseAssociationRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (ReceiptQueries.Receipt?.Id == request.IntakeReceiptId)
            {
                ReceiptQueries.Receipt = ReceiptQueries.Receipt with
                {
                    ManualLinkedCaseId = request.CaseId,
                    ManualAssociationVersion = 0,
                    ManualAssociationActorKind = ActorKind.SystemWorker
                };
            }
            return Task.FromResult(AutomaticCaseAssociationOutcome.Associated);
        }
    }

    /// <summary>
    /// The sweep escapes only a replay that left its group pending, once the
    /// group's window has closed on the store's reading the replay's
    /// automation took, and its escape then holds every member before
    /// registering the group. It reads neither the group
    /// nor the receipt again, and of the members only one the automation did
    /// not read.
    /// </summary>
    [Theory]
    [InlineData("completed", QueuedIntakeProcessingOutcome.Completed, "none", 3, 0, 0)]
    [InlineData("deferred", QueuedIntakeProcessingOutcome.RetryScheduled, "none", 3, 0, 0)]
    [InlineData("pending-open", QueuedIntakeProcessingOutcome.RetryScheduled, "all", 0, 0, 0)]
    [InlineData("pending-closed", QueuedIntakeProcessingOutcome.RetryScheduled, "all", 3, 0, 1)]
    [InlineData("pending-partial", QueuedIntakeProcessingOutcome.RetryScheduled, "first", 3, 1, 1)]
    public async Task GroupedImageSweepEscapesFromWhatThePendingReplayRead(
        string row,
        QueuedIntakeProcessingOutcome outcome,
        string membersRead,
        int ageHours,
        int expectedMemberReads,
        int expectedEscapes)
    {
        Assert.NotEmpty(row);
        var harness = new GroupHarness(memberCount: 2);
        var probe = new HoldingProbe(harness);
        var receiptId = harness.Receipts[0].Id;
        harness.GroupStore.StoreNowUtc = harness.GroupStore.Group!.ReceivedAtUtc.AddHours(ageHours);
        var group = harness.GroupStore.Group with { ReadAtUtc = harness.GroupStore.StoreNowUtc };
        ImageIntakeGroupReading? reading = membersRead switch
        {
            "all" => new(group, harness.Receipts, []),
            "first" => new(group, [harness.Receipts[0]], [group.Members[1]]),
            _ => null
        };
        var replay = new QueuedIntakeProcessingResult(
            outcome,
            reading is null
                ? null
                : new ImageIntakeAutomationOutcome(harness.Receipts[0], GroupPending: true, GroupReading: reading));
        var receiptReads = Forwarder.For<IIntakeReceiptQueries>(harness.ReceiptQueries);
        var groups = Forwarder.For<IIntakeSubmissionGroupStore>(harness.GroupStore);
        groups.Overrides[nameof(IIntakeSubmissionGroupStore.ListPendingImageGroupReceiptsAsync)] =
            _ => Task.FromResult<IReadOnlyList<Guid>>([receiptId]);
        var work = Forwarder.For<IIntakeWorkStore>(null!);
        work.Overrides[nameof(IIntakeWorkStore.FindStagedReceiptIdForReceiptAsync)] =
            _ => Task.FromResult<Guid?>(Guid.NewGuid());
        var register = new CountingRegisterUnidentified();
        var sweep = new ReconcileGroupedImageIntake(
            (IIntakeReceiptQueries)receiptReads.Proxy,
            (IIntakeSubmissionGroupStore)groups.Proxy,
            (IIntakeWorkStore)work.Proxy,
            new FixedOutcomeProcessor(replay),
            new RegisterUnidentifiedSubmissionGroup(probe.ProcessIntake, register));

        var result = await sweep.ExecuteAsync(5);

        Assert.Equal(1, receiptReads.Calls.Count(call => call == nameof(IIntakeReceiptQueries.GetAsync)));
        Assert.Equal(expectedEscapes, result.Escaped);
        Assert.Equal(expectedEscapes, register.Calls);
        Assert.Equal(0, result.Failures);
        Assert.Equal(
            nameof(IIntakeSubmissionGroupStore.ListPendingImageGroupReceiptsAsync),
            Assert.Single(groups.Calls));
        Assert.Equal(
            expectedMemberReads,
            receiptReads.Calls.Count(call => call == nameof(IIntakeReceiptQueries.FindBySourceIdentityAsync)));
        var expectedHeld = expectedEscapes == 0
            ? Array.Empty<IntakeSourceIdentity>()
            : harness.Receipts.Select(receipt => receipt.SourceIdentity).ToArray();
        Assert.Equal(expectedHeld, probe.Held);
    }

    [Theory]
    [InlineData("before-length", -1, false)]
    [InlineData("at-length", 0, true)]
    [InlineData("after-length", 1, true)]
    public void TheEscapeWindowClosesFromExactlyItsLengthOnTheStoresReading(
        string row,
        int ticksFromLength,
        bool closed)
    {
        Assert.NotEmpty(row);
        var receivedAtUtc = new DateTimeOffset(2026, 10, 23, 9, 0, 0, TimeSpan.Zero);
        var group = new IntakeSubmissionGroup(
            Guid.NewGuid(), IntakeSourceChannel.ManualUpload, "window", 2, "staff:test", receivedAtUtc, [])
        {
            ReadAtUtc = receivedAtUtc + IntakeEscapeWindow.Length + TimeSpan.FromTicks(ticksFromLength)
        };

        Assert.Equal(closed, IntakeEscapeWindow.HasClosed(group));
        // A group no read returned has no store clock and is never judged on the process clock.
        Assert.Throws<InvalidOperationException>(
            () => IntakeEscapeWindow.HasClosed(group with { ReadAtUtc = null }));
    }

    /// <summary>
    /// A group that resolves Unidentified hands back every member receipt its
    /// pass read, and the hold owner holds each of them once from that list,
    /// with no further group or member read.
    /// </summary>
    [Fact]
    public async Task AResolvedGroupHoldsEveryMemberFromWhatTheAutomationLoaded()
    {
        var harness = new GroupHarness(memberCount: 3);
        var probe = new HoldingProbe(harness);
        harness.Engine.Enqueue(Suggested("AB12CDE", 0.95));
        harness.Engine.Enqueue(Suggested("BX69YLM", 0.95));
        harness.Engine.Enqueue(Suggested("BX69YLM", 0.95));
        var outcome = await harness.ApplyAsync(triggerOrdinal: 1);
        var request = Assert.IsType<Pegasus.Core.Intake.Unidentified.RegisterUnidentifiedRequest>(
            outcome.UnidentifiedGroup);
        var members = Assert.IsType<ImageIntakeGroupReading>(outcome.GroupReading).Receipts;
        Assert.Equal(harness.Receipts.Select(receipt => receipt.Id), members.Select(member => member.Id));
        var register = new CountingRegisterUnidentified();

        var registered = await new RegisterUnidentifiedSubmissionGroup(probe.ProcessIntake, register)
            .ExecuteAsync(harness.GroupStore.Group!.Channel, request, members, CancellationToken.None);

        Assert.True(registered);
        Assert.Equal(harness.Receipts.Select(receipt => receipt.SourceIdentity), probe.Held);
        Assert.Equal(1, register.Calls);
    }

    /// <summary>
    /// A photo link's group is never Unidentified: handed to the
    /// hold owner it holds nothing and registers nothing.
    /// </summary>
    [Fact]
    public async Task APhotoLinkGroupIsNeitherHeldNorRegisteredUnidentified()
    {
        var harness = new GroupHarness(memberCount: 2, sourceChannel: IntakeSourceChannel.PhotoCapture);
        var probe = new HoldingProbe(harness);
        var register = new CountingRegisterUnidentified();
        var group = harness.GroupStore.Group!;

        var registered = await new RegisterUnidentifiedSubmissionGroup(probe.ProcessIntake, register).ExecuteAsync(
            group.Channel,
            ImageIntakeGroupRoutingPolicy.BuildUnidentifiedRegistrationRequest(group, "group_processing_incomplete"),
            harness.Receipts,
            CancellationToken.None);

        Assert.False(registered);
        Assert.Empty(probe.Held);
        Assert.Equal(0, register.Calls);
    }

    /// <summary>
    /// A photo link's group still pending past its window is re-driven by the
    /// sweep, pass after pass, and never escapes to Unidentified: nothing is
    /// held or registered and no member is read for an escape.
    /// </summary>
    [Fact]
    public async Task APhotoLinkGroupPastItsWindowIsReDrivenAndNeverEscapes()
    {
        var harness = new GroupHarness(memberCount: 2, sourceChannel: IntakeSourceChannel.PhotoCapture);
        var probe = new HoldingProbe(harness);
        var receiptId = harness.Receipts[0].Id;
        harness.GroupStore.StoreNowUtc = harness.GroupStore.Group!.ReceivedAtUtc.AddHours(3);
        var group = harness.GroupStore.Group with { ReadAtUtc = harness.GroupStore.StoreNowUtc };
        var replay = new QueuedIntakeProcessingResult(
            QueuedIntakeProcessingOutcome.RetryScheduled,
            new ImageIntakeAutomationOutcome(
                harness.Receipts[0],
                GroupPending: true,
                GroupReading: new(group, [harness.Receipts[0]], [group.Members[1]])));
        var receiptReads = Forwarder.For<IIntakeReceiptQueries>(harness.ReceiptQueries);
        var groups = Forwarder.For<IIntakeSubmissionGroupStore>(harness.GroupStore);
        groups.Overrides[nameof(IIntakeSubmissionGroupStore.ListPendingImageGroupReceiptsAsync)] =
            _ => Task.FromResult<IReadOnlyList<Guid>>([receiptId]);
        var work = Forwarder.For<IIntakeWorkStore>(null!);
        work.Overrides[nameof(IIntakeWorkStore.FindStagedReceiptIdForReceiptAsync)] =
            _ => Task.FromResult<Guid?>(Guid.NewGuid());
        var register = new CountingRegisterUnidentified();
        var sweep = new ReconcileGroupedImageIntake(
            (IIntakeReceiptQueries)receiptReads.Proxy,
            (IIntakeSubmissionGroupStore)groups.Proxy,
            (IIntakeWorkStore)work.Proxy,
            new FixedOutcomeProcessor(replay),
            new RegisterUnidentifiedSubmissionGroup(probe.ProcessIntake, register));

        var result = await sweep.ExecuteAsync(5);

        Assert.Equal(1, result.Retried);
        Assert.Equal(0, result.Escaped);
        Assert.Equal(0, register.Calls);
        Assert.Empty(probe.Held);
        Assert.Equal(
            0,
            receiptReads.Calls.Count(call => call == nameof(IIntakeReceiptQueries.FindBySourceIdentityAsync)));
    }

    private static readonly Dictionary<int, string> VideoFirst = new() { [0] = "video/mp4" };

    /// <summary>
    /// The sweep re-drives a photo link's group through any member, so one
    /// whose first member is a video is retried as the capture's re-drive; a
    /// staff upload led by a video is no image group to re-drive.
    /// </summary>
    [Theory]
    [InlineData(IntakeSourceChannel.PhotoCapture, 1)]
    [InlineData(IntakeSourceChannel.ManualUpload, 0)]
    public async Task AGroupLedByAVideoIsReDrivenOnlyWhenItIsAPhotoLinksBatch(
        IntakeSourceChannel channel,
        int expectedRetries)
    {
        var harness = new GroupHarness(memberCount: 2, mediaTypeByOrdinal: VideoFirst, sourceChannel: channel);
        var probe = new HoldingProbe(harness);
        var receiptId = harness.Receipts[0].Id;
        var groups = Forwarder.For<IIntakeSubmissionGroupStore>(harness.GroupStore);
        groups.Overrides[nameof(IIntakeSubmissionGroupStore.ListPendingImageGroupReceiptsAsync)] =
            _ => Task.FromResult<IReadOnlyList<Guid>>([receiptId]);
        var work = Forwarder.For<IIntakeWorkStore>(null!);
        work.Overrides[nameof(IIntakeWorkStore.FindStagedReceiptIdForReceiptAsync)] =
            _ => Task.FromResult<Guid?>(Guid.NewGuid());
        var sweep = new ReconcileGroupedImageIntake(
            harness.ReceiptQueries,
            (IIntakeSubmissionGroupStore)groups.Proxy,
            (IIntakeWorkStore)work.Proxy,
            new FixedOutcomeProcessor(new QueuedIntakeProcessingResult(QueuedIntakeProcessingOutcome.Completed)),
            new RegisterUnidentifiedSubmissionGroup(probe.ProcessIntake, new CountingRegisterUnidentified()));

        var result = await sweep.ExecuteAsync(5);

        Assert.Equal(expectedRetries, result.Candidates);
        Assert.Equal(expectedRetries, result.Retried);
        Assert.Equal(0, result.Escaped);
    }

    /// <summary>
    /// A completed redelivery whose group is still missing a member, read
    /// after the group's window has closed, is scheduled for retry and holds
    /// nothing. The group is read by the redelivery's discard check and by
    /// the automation, and not again once the automation reports the group
    /// pending: the escape is the sweep's (criterion 7).
    /// </summary>
    [Fact]
    public async Task AGroupPendingRedeliveryPastTheWindowHoldsNothing()
    {
        var harness = new GroupHarness(memberCount: 2, expectedMemberCount: 3);
        var probe = new HoldingProbe(harness);
        harness.GroupStore.StoreNowUtc =
            harness.GroupStore.Group!.ReceivedAtUtc + IntakeEscapeWindow.Length + TimeSpan.FromHours(1);
        var receipt = harness.Receipts[0];
        var stagedReceiptId = Guid.NewGuid();
        var work = Forwarder.For<IIntakeWorkStore>(null);
        work.Overrides[nameof(IIntakeWorkStore.ClaimProcessingAsync)] =
            _ => Task.FromResult<(IntakeWorkItem WorkItem, IntakeStagedReceipt Receipt)?>(null);
        work.Overrides[nameof(IIntakeWorkStore.GetCompletedEvaluationAsync)] =
            _ => Task.FromResult<IntakeEvaluationRevision?>(
                new(Guid.NewGuid(), stagedReceiptId, receipt.Id, 1, receipt.ReceivedAtUtc));
        var allocation = Forwarder.For<IAllocateIntake>(null);
        allocation.Overrides[nameof(IAllocateIntake.AttemptAutomaticAsync)] =
            _ => Task.FromResult<IntakeAllocationResult?>(null);
        var groups = Forwarder.For<IIntakeSubmissionGroupStore>(harness.GroupStore);
        var register = new CountingRegisterUnidentified();
        var processor = new ProcessQueuedIntake(
            (IIntakeWorkStore)work.Proxy,
            (IIntakeArtifactStore)Forwarder.For<IIntakeArtifactStore>(null).Proxy,
            probe.ProcessIntake,
            harness.ReceiptQueries,
            (Pegasus.Core.Triage.ICreateTriageFromIntake)
                Forwarder.For<Pegasus.Core.Triage.ICreateTriageFromIntake>(null).Proxy,
            (Pegasus.Core.Triage.ITriagePrincipalGate)
                Forwarder.For<Pegasus.Core.Triage.ITriagePrincipalGate>(null).Proxy,
            (Pegasus.Core.Intake.IAutomaticCaseAssociationStore)
                Forwarder.For<Pegasus.Core.Intake.IAutomaticCaseAssociationStore>(null).Proxy,
            (IAllocateIntake)allocation.Proxy,
            TimeProvider.System,
            (IIntakeOcrOperationStore)Forwarder.For<IIntakeOcrOperationStore>(null).Proxy,
            harness.Automation,
            register,
            submissionGroups: (IIntakeSubmissionGroupStore)groups.Proxy);

        var result = await processor.ProcessAsync(stagedReceiptId);

        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, result.Outcome);
        // The reading goes back to the sweep: a group still missing a member
        // row has had no member receipt read, so every member is unread.
        Assert.Equal(
            harness.GroupStore.Group!.Members,
            Assert.IsType<ImageIntakeGroupReading>(result.PendingGroup?.GroupReading).Unread);
        Assert.Empty(probe.Held);
        Assert.Equal(0, register.Calls);
        // The redelivery's own group read is its discard check; the
        // automation's is the only other.
        Assert.Equal(nameof(IIntakeSubmissionGroupStore.FindForMemberSourceAsync), Assert.Single(groups.Calls));
        Assert.Equal(2, harness.GroupStore.MemberSourceReads);
    }

    private sealed class FixedOutcomeProcessor(QueuedIntakeProcessingResult result) : IProcessQueuedIntake
    {
        public Task<QueuedIntakeProcessingResult> ProcessAsync(
            Guid stagedReceiptId,
            CancellationToken cancellationToken = default) => Task.FromResult(result);
    }

    /// <summary>
    /// A <see cref="ProcessIntake"/> whose holding hand-over records each
    /// receipt it holds: each member's source file is offered to holding
    /// custody, whose retention record already reads it confirmed, and that
    /// offer is what is recorded, once per receipt held. The receipt store
    /// answers nothing, so a hold that read a receipt again would throw.
    /// </summary>
    private sealed class HoldingProbe
    {
        public HoldingProbe(GroupHarness harness)
        {
            var assets = harness.Receipts
                .SelectMany(receipt => receipt.AssetRecords.Select(asset => (receipt, asset)))
                .ToDictionary(
                    item => IncomingArtifactOperationKey.ForIntake(item.receipt.Id, item.asset.Id),
                    item => item);
            var retentions = Forwarder.For<IIncomingArtifactRetentionStore>(null);
            retentions.Overrides[nameof(IIncomingArtifactRetentionStore.FindAsync)] = args =>
            {
                var (receipt, asset) = assets[(string)args[0]!];
                lock (Held)
                {
                    if (Held.Count == 0 || Held[^1] != receipt.SourceIdentity)
                    {
                        Held.Add(receipt.SourceIdentity);
                    }
                }

                return Task.FromResult<RetainedIncomingArtifact?>(new(
                    asset.Id,
                    (string)args[0]!,
                    IncomingArtifactCustodyState.Confirmed,
                    Sha256: asset.ContentHash,
                    ContentLength: asset.ContentLength));
            };
            var custody = Forwarder.For<ICaseArtifactCustody>(null);
            custody.Overrides[nameof(ICaseArtifactCustody.BeginDocumentBatch)] = _ => NoCustodyBatch.Instance;
            ProcessIntake = new ProcessIntake(
                null!,
                (IIntakeReceiptStore)Forwarder.For<IIntakeReceiptStore>(null).Proxy,
                harness.ArtifactStore,
                null!,
                null!,
                null!,
                [],
                null!,
                TimeProvider.System,
                retainIncomingArtifact: new RetainIncomingArtifact(
                    (ICaseArtifactCustody)custody.Proxy,
                    (IIncomingArtifactRetentionStore)retentions.Proxy));
        }

        public ProcessIntake ProcessIntake { get; }

        public List<IntakeSourceIdentity> Held { get; } = [];
    }

    private sealed class CountingRegisterUnidentified : Pegasus.Core.Intake.Unidentified.IRegisterUnidentified
    {
        public int Calls { get; private set; }

        public Task<Pegasus.Core.Intake.Unidentified.UnidentifiedRegisterResult> ExecuteAsync(
            Pegasus.Core.Intake.Unidentified.RegisterUnidentifiedRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<Pegasus.Core.Intake.Unidentified.UnidentifiedRegisterResult>(null!);
        }
    }

    /// <summary>Forwards to a target, recording method names; named methods can be overridden.</summary>
    public class Forwarder : System.Reflection.DispatchProxy
    {
        public object? Target { get; private set; }

        public List<string> Calls { get; } = [];

        public Dictionary<string, Func<object?[], object?>> Overrides { get; } = [];

        public object Proxy => this;

        public static Forwarder For<T>(object? target)
            where T : class
        {
            var forwarder = (Forwarder)(object)Create<T, Forwarder>();
            forwarder.Target = target;
            return forwarder;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            return Overrides.TryGetValue(targetMethod.Name, out var handler)
                ? handler(args ?? [])
                : targetMethod.Invoke(Target, args);
        }
    }

    private sealed class FakeReceiptQueries : IIntakeReceiptQueries
    {
        public IntakeReceipt? Receipt { get; set; }

        public List<IntakeReceipt> Receipts { get; } = [];

        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(
                Receipts.FirstOrDefault(receipt => receipt.Id == id)
                    ?? (Receipt?.Id == id ? Receipt : null));

        public Task<IntakeReceipt?> FindBySourceIdentityAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken) =>
            Task.FromResult(
                Receipts.FirstOrDefault(receipt => receipt.SourceIdentity == sourceIdentity)
                    ?? (Receipt is not null && Receipt.SourceIdentity == sourceIdentity ? Receipt : null));
    }

    private sealed class FakeGroupStore : IIntakeSubmissionGroupStore
    {
        public Task<IReadOnlyList<Guid>> ListPendingImageGroupReceiptsAsync(int maximumItems, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IntakeSubmissionGroup? Group { get; set; }

        public Task<IntakeSubmissionGroup?> GetAsync(
            Guid groupId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IntakeSubmissionGroup?> FindAsync(
            IntakeSourceChannel channel,
            string submissionToken,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        /// <summary>The store's clock as a read reports it; now unless a test sets it.</summary>
        public DateTimeOffset? StoreNowUtc { get; set; }

        /// <summary>How many times the group has been read for a member.</summary>
        public int MemberSourceReads { get; private set; }

        public Task<IntakeSubmissionGroup?> FindForMemberSourceAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken = default)
        {
            MemberSourceReads++;
            return Task.FromResult<IntakeSubmissionGroup?>(
                Group is null ? null : Group with { ReadAtUtc = StoreNowUtc ?? DateTimeOffset.UtcNow });
        }

        public Task<IntakeSubmissionGroup> GetOrCreateAsync(
            Guid groupId,
            IntakeSourceChannel channel,
            string submissionToken,
            int expectedMemberCount,
            string actor,
            DateTimeOffset receivedAtUtc,
            Guid? parentReceiptId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IntakeSubmissionGroupMember> AddMemberAsync(
            Guid groupId,
            int ordinal,
            ReceivedIntake received,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<IntakeSubmissionGroupMember>> ListMembersAsync(
            Guid groupId,
            CancellationToken cancellationToken = default) =>
            // The group pass reads Group.Members; it never lists them again.
            throw new NotSupportedException();
    }

    /// <summary>
    /// A completed multi-image group, wired the same way
    /// <see cref="ImageIntakeAutomation"/> discovers one in production: each
    /// member's receipt carries the <see cref="GroupedIntakeMemberToken"/>
    /// shape, and the group store resolves any member's source identity back
    /// to the shared group.
    /// </summary>
    private sealed class GroupHarness
    {
        private readonly ImageIntakeAutomation automation;

        public GroupHarness(
            int memberCount,
            int? expectedMemberCount = null,
            IReadOnlyDictionary<int, string>? mediaTypeByOrdinal = null,
            IntakeSourceChannel sourceChannel = IntakeSourceChannel.ManualUpload,
            DateTimeOffset? receivedAtUtc = null,
            ImageMatchDeclined? imageMatchDeclined = null,
            string? firstMemberPrintedRegistration = null)
        {
            const string submissionToken = "group-token";
            var captureAnalyses = new VehicleCaptureFixture.Analyses();
            var groupId = Guid.NewGuid();
            GroupId = groupId;
            var members = new List<IntakeSubmissionGroupMember>(memberCount);
            for (var ordinal = 0; ordinal < memberCount; ordinal++)
            {
                var mediaType = mediaTypeByOrdinal is not null
                    && mediaTypeByOrdinal.TryGetValue(ordinal, out var overriddenMediaType)
                        ? overriddenMediaType
                        : "image/jpeg";
                var asset = new IntakeAssetRecord(
                    Guid.NewGuid(),
                    "uploaded source",
                    $"vehicle-{ordinal}.jpg",
                    mediaType,
                    IntakeAssetKind.Source,
                    IntakeAssetDisposition.Source,
                    DefaultImageContentLength,
                    HashFor($"vehicle-{ordinal}.jpg", DefaultImageContentLength),
                    $"storage/group/{ordinal}",
                    null,
                    null,
                    null,
                    null);
                ArtifactStore.Content[asset.StorageKey] = ContentFor(
                    asset.FileName,
                    asset.ContentLength);

                IReadOnlyList<IntakeAssetRecord> memberAssets = [asset];
                if (firstMemberPrintedRegistration is not null && ordinal == 0)
                {
                    // The first member is a vehicle-capture document: its PDF
                    // prints a registration and carries one photograph.
                    var capturePdf = Asset(
                        "LINE_LEVEL_ESTIMATE.pdf", "application/pdf", IntakeAssetKind.Source, IntakeAssetDisposition.Source);
                    memberAssets =
                    [
                        capturePdf,
                        Asset("page-3-image-1.jpg", "image/jpeg", IntakeAssetKind.EmbeddedImage,
                            IntakeAssetDisposition.Embedded, contentLength: 30_236, width: 800, height: 600)
                    ];
                    foreach (var memberAsset in memberAssets)
                    {
                        ArtifactStore.Content[memberAsset.StorageKey] = ContentFor(
                            memberAsset.FileName,
                            memberAsset.ContentLength);
                    }
                }

                var token = GroupedIntakeMemberToken.Create(submissionToken, ordinal);
                var receipt = new IntakeReceipt(
                    Guid.NewGuid(),
                    $"vehicle-{ordinal}.jpg",
                    memberAssets[0].MediaType,
                    DefaultImageContentLength,
                    HashFor($"vehicle-{ordinal}.jpg", DefaultImageContentLength),
                    new IntakeSourceIdentity(sourceChannel, token),
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    IntakeDecision.NeedsSorting,
                    "The readable content does not provide enough evidence to suggest a principal.",
                    [],
                    [],
                    null,
                    [],
                    null,
                    null,
                    false,
                    "intake_source_reader",
                    "1",
                    null,
                    null,
                    memberAssets);
                Receipts.Add(receipt);
                if (firstMemberPrintedRegistration is not null && ordinal == 0)
                {
                    captureAnalyses.Record(
                        receipt,
                        memberAssets[0],
                        VehicleCaptureFixture.Rows((ThirdPartyReportFields.Registration, firstMemberPrintedRegistration)));
                }

                ReceiptQueries.Receipts.Add(receipt);
                OriginResolver.Origins[receipt.Id] = new ImageIntakeOrigin(
                    receipt.Id,
                    receipt.SourceIdentity,
                    receipt.SourceHash.ToLowerInvariant(),
                    Guid.NewGuid());
                members.Add(new IntakeSubmissionGroupMember(
                    groupId, ordinal, receipt.Id, receipt.SourceFileName, receipt.SourceHash, false));
            }

            GroupStore.Group = new IntakeSubmissionGroup(
                groupId,
                sourceChannel,
                submissionToken,
                expectedMemberCount ?? memberCount,
                "staff:test",
                receivedAtUtc ?? DateTimeOffset.UtcNow,
                members,
                ImageMatchDeclined: imageMatchDeclined);

            Register.ImageStore = ImageIntakeQueries;
            Register.GroupExpectedMemberCount = GroupStore.Group.ExpectedMemberCount;
            ImageIntakeQueries.ReceiptQueries = ReceiptQueries;
            MutationStore.ReceiptQueries = ReceiptQueries;
            AssociationStore.ReceiptQueries = ReceiptQueries;
            automation = new ImageIntakeAutomation(
                Engine,
                SuggestionStore,
                ArtifactStore,
                OriginResolver,
                ImageIntakeQueries,
                Register,
                CaseCandidates,
                ReceiptQueries,
                new ImageIntakeCasePairing(
                    ImageIntakeQueries,
                    CaseCandidates,
                    MutationStore,
                    TimeProvider.System,
                    new CommittedWorkPublisherDouble(),
                    ReceiptQueries),
                TimeProvider.System,
                AssociationStore,
                GroupStore,
                captureReadings: firstMemberPrintedRegistration is null
                    ? null
                    : new RecordedVehicleCaptureReading(captureAnalyses));
        }

        public Guid GroupId { get; }

        public List<IntakeReceipt> Receipts { get; } = [];

        public FakeEngine Engine { get; } = new();

        public FakeSuggestionStore SuggestionStore { get; } = new();

        public FakeArtifactStore ArtifactStore { get; } = new();

        public FakeOriginResolver OriginResolver { get; } = new();

        public FakeImageIntakeQueries ImageIntakeQueries { get; } = new();

        public FakeRegister Register { get; } = new();

        public FakeCaseCandidates CaseCandidates { get; } = new();

        public FakeMutationStore MutationStore { get; } = new();

        public FakeAssociationStore AssociationStore { get; } = new();

        public FakeReceiptQueries ReceiptQueries { get; } = new();

        public FakeGroupStore GroupStore { get; } = new();

        public IImageIntakeAutomation Automation => automation;

        public Task<ImageIntakeAutomationOutcome> ApplyAsync(int triggerOrdinal) =>
            automation.ApplyAsync(Receipts[triggerOrdinal], CancellationToken.None);

        public void ReplaceReceipt(int ordinal, IntakeReceipt receipt)
        {
            Receipts[ordinal] = receipt;
            ReceiptQueries.Receipts[ordinal] = receipt;
        }
    }
}
