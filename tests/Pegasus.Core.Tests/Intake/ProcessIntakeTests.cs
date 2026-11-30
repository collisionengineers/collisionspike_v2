using System.Security.Cryptography;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.PrincipalApi;

namespace Pegasus.Core.Tests.Intake;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class ProcessIntakeTests
{
    private static readonly DateTimeOffset ProcessedAtUtc = new(2031, 4, 5, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ReceivedAtUtc = new(2030, 12, 31, 16, 45, 0, TimeSpan.Zero);

    // The text Microsoft.Data.SqlClient 6.1.1 gives an exhausted connection pool.
    private const string SqlClientPoolTimeoutMessage =
        "Timeout expired.  The timeout period elapsed prior to obtaining a connection from the pool.  "
        + "This may have occurred because all pooled connections were in use and max pool size was reached.";

    [Fact]
    public async Task AConflictingSelectedPrincipalCannotExtractClassifyOrAssociate()
    {
        // A structural signature probe only: no invented instruction or email.
        var read = Readable(content: [new(IntakeEvidenceSource.DocumentContent, "attachment",
            "New INSTRUCTIONS:\nVehicle Registration Number:\nMake/Model:")]);
        var receipt = await CreateSut(new StubReader(read), new RecordingStore(),
            extractionPolicy: new FwInstructionExtractionPolicy()).ExecuteAsync(CreateSource());
        Assert.Equal(MailRouteDisposition.Accepted, receipt.MailRouteDecision?.Disposition);
        Assert.Equal("QDOS", receipt.MailRouteDecision?.SelectedRoute?.PrincipalCode);
        Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
        Assert.Null(receipt.InstructionDraft);
        Assert.Null(receipt.ExtractionPolicyKey);
        Assert.Equal(MailClassificationResult.NoPolicyKey, receipt.MailClassificationDecision?.PolicyKey);
        Assert.NotEqual(CaseMatchOutcome.UniqueMatch, receipt.CaseMatchDecision?.Outcome);
        Assert.Contains("conflicts", receipt.DecisionReason, StringComparison.Ordinal);
        // The route is accepted, but a conflicting profile leaves the item
        // with no established Principal (R966).
        Assert.Equal("QDOS", EstablishedIntakePrincipal.RouteCode(receipt.MailRouteDecision));
        Assert.Null(EstablishedIntakePrincipal.CodeFor(receipt));
    }

    [Fact]
    public async Task AnAcceptedRouteWithNoInstructionProfileStillEstablishesItsPrincipal()
    {
        // An informal e-mail from a Principal's own domain: no profile is
        // selected, so there is no draft, and the route names the Principal
        // for Open the Triage and Create case (R966).
        var read = Readable(
            transportEvidence:
            [
                new(
                    IntakeEvidenceSource.Sender,
                    "info@fairwaylegal.co.uk",
                    IntakeSenderIdentityKind.Transport,
                    "outer message")
            ],
            content: [new(IntakeEvidenceSource.EmailBody, "outer message, body", "Please could you call me about this vehicle.")]);
        var receipt = await CreateSut(new StubReader(read), new RecordingStore(),
            extractionPolicy: new FwInstructionExtractionPolicy()).ExecuteAsync(CreateSource());

        Assert.Equal(MailRouteDisposition.Accepted, receipt.MailRouteDecision?.Disposition);
        Assert.Null(receipt.InstructionDraft);
        Assert.Equal("FW", EstablishedIntakePrincipal.CodeFor(receipt));
    }

    [Theory]
    [InlineData(IntakeSourceReadStatus.Unsupported, IntakeDecision.Unsupported, "unsupported_test", "The test source is unsupported.")]
    [InlineData(IntakeSourceReadStatus.TechnicalFailure, IntakeDecision.TechnicalFailure, "technical_test", "The test source could not be read.")]
    public async Task UnreadableResultIsPersistedWithItsFailure(
        IntakeSourceReadStatus status,
        IntakeDecision expectedDecision,
        string failureCode,
        string failureReason)
    {
        var readResult = new IntakeSourceReadResult(
            status,
            [],
            [],
            [new("reader_issue", "The reader supplied diagnostic context.", IntakeEvidenceSource.FileName)],
            false,
            failureCode,
            failureReason);
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(readResult), store);

        var result = await sut.ExecuteAsync(CreateSource());

        var draft = Assert.Single(store.Drafts);
        Assert.Equal(expectedDecision, draft.Decision);
        Assert.Equal(failureCode, draft.FailureCode);
        Assert.Equal(failureReason, draft.FailureReason);
        Assert.Contains(draft.Evidence, evidence =>
            evidence.Signal == "reader_issue" &&
            evidence.Finding == IntakeEvidenceFinding.Information);
        Assert.Equal(expectedDecision, result.Decision);
        Assert.Equal(failureCode, result.FailureCode);
    }

    /// <summary>
    /// Add evidence on a Case page declares the upload's Case before the
    /// upload (FRD-18). Processing keeps the file and its photographs like
    /// any other upload but identifies nothing: no principal, no OCR, no
    /// Unidentified item. The queued caller links it where the member of
    /// staff said.
    /// </summary>
    [Fact]
    public async Task DeclaredDestinationRecordsNeedsSortingWithoutAssessmentOcrOrUnidentified()
    {
        var declaredCaseId = Guid.NewGuid();
        var photograph = new IntakeAssetCandidate(
            "uploaded selected.pdf, page 1, image 1",
            "page-1-image-1.jpg",
            "image/jpeg",
            new byte[60_000],
            IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded,
            PageNumber: 1,
            WidthPixels: 640,
            HeightPixels: 480);
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [new(IntakeEvidenceSource.PdfContent, "uploaded source", "Vehicle photographs")],
            [],
            [],
            RequiresOcr: true,
            Assets: [photograph],
            OcrCandidates: [new("uploaded selected.pdf", 1)]);
        var store = new RecordingStore();
        var registerUnidentified = new RecordingRegisterUnidentified();
        var sut = CreateSut(new StubReader(read), store, registerUnidentified: registerUnidentified);
        var source = CreateSource() with
        {
            SourceIdentity = new(IntakeSourceChannel.ManualUpload, "33333333333333333333333333333333"),
            DeclaredCaseId = declaredCaseId,
            DeclaredDocumentType = DocumentSemanticRole.ExternalEstimate
        };

        var receipt = await sut.ExecuteRetainedAsync(source, "retained/selected.pdf");

        var draft = Assert.Single(store.Drafts);
        Assert.Equal(IntakeDecision.NeedsSorting, draft.Decision);
        Assert.Equal(ProcessQueuedIntake.DeclaredDestinationReason, draft.DecisionReason);
        Assert.Equal(declaredCaseId, draft.DeclaredCaseId);
        // The type chosen at upload reaches the processed receipt with the
        // declaration (R564), for the filer to read.
        Assert.Equal(DocumentSemanticRole.ExternalEstimate, draft.DeclaredDocumentType);
        Assert.Contains(draft.Evidence, evidence =>
            evidence.Signal == IntakeEvidenceSignals.DeclaredDestination
            && evidence.Finding == IntakeEvidenceFinding.Information);
        Assert.Null(draft.MailRouteDecision);
        Assert.Null(draft.CaseMatchDecision);
        Assert.Null(draft.InstructionDraft);
        Assert.Empty(draft.Fields);
        // Scanned document pages are OCR'd for the report reader whatever the
        // destination; identification is what does not run here.
        Assert.Single(draft.ScannedPdfPages);
        Assert.Contains(draft.AssetRecords, asset => asset.Kind == IntakeAssetKind.EmbeddedImage);
        Assert.Empty(registerUnidentified.Requests);
        Assert.Equal(declaredCaseId, receipt.DeclaredCaseId);
        Assert.True(receipt.HasDeclaredDestination);
        Assert.True(ProcessIntake.IsDeferredForAutomation(receipt));
        Assert.False(ProcessIntake.IsUnidentifiedEligible(receipt));
    }

    [Fact]
    public async Task DeclaredDestinationUnreadableSourceKeepsItsReaderDecisionAndIsNotRegistered()
    {
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Unsupported,
            [],
            [],
            [],
            false,
            "unsupported_test",
            "The test source is unsupported.");
        var store = new RecordingStore();
        var registerUnidentified = new RecordingRegisterUnidentified();
        var sut = CreateSut(new StubReader(read), store, registerUnidentified: registerUnidentified);
        var source = CreateSource() with
        {
            SourceIdentity = new(IntakeSourceChannel.ManualUpload, "44444444444444444444444444444444"),
            DeclaredCaseId = Guid.NewGuid()
        };

        var receipt = await sut.ExecuteRetainedAsync(source, "retained/selected.pdf");

        var draft = Assert.Single(store.Drafts);
        Assert.Equal(IntakeDecision.Unsupported, draft.Decision);
        Assert.Equal("unsupported_test", draft.FailureCode);
        Assert.NotNull(draft.DeclaredCaseId);
        // The queued caller links it and files the original; nothing here
        // gives it a U-reference it is about to stop deserving.
        Assert.Empty(registerUnidentified.Requests);
        Assert.False(ProcessIntake.IsUnidentifiedEligible(receipt));
    }

    /// <summary>
    /// A photo link's item with no Case yet waits for its capture to be sent:
    /// nothing identifies it, and the Intake log gives the reason in the
    /// operator's words (9 November 2026; R805), not a staff upload's.
    /// </summary>
    [Fact]
    public async Task APhotoLinkItemWithNoCaseRecordsThatItWaitsForItsCapture()
    {
        var store = new RecordingStore();
        var registerUnidentified = new RecordingRegisterUnidentified();
        var sut = CreateSut(new StubReader(Readable()), store, registerUnidentified: registerUnidentified);
        var source = CreateSource() with
        {
            SourceIdentity = new(IntakeSourceChannel.PhotoCapture, "55555555555555555555555555555555-1")
        };

        await sut.ExecuteRetainedAsync(source, "retained/photo.jpg");

        var draft = Assert.Single(store.Drafts);
        Assert.Equal(IntakeDecision.NeedsSorting, draft.Decision);
        Assert.Equal(Pegasus.Core.PhotoCapture.PhotoCaptureIntakeRules.WaitingReason, draft.DecisionReason);
        Assert.Contains(draft.Evidence, evidence =>
            evidence.Signal == IntakeEvidenceSignals.DeclaredDestination
            && evidence.Detail == Pegasus.Core.PhotoCapture.PhotoCaptureIntakeRules.WaitingReason);
        Assert.DoesNotContain(draft.Evidence, evidence => evidence.Detail.Contains("declared by staff", StringComparison.Ordinal));
        Assert.Empty(registerUnidentified.Requests);
    }

    /// <summary>
    /// A photo link's item whose capture has its Case gives the Intake log
    /// the sentence R805 fixed for whoever declared that Case: the link sent
    /// from the Case, or the registration typed on the link; never a staff
    /// upload's.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APhotoLinkItemWithItsCaseRecordsWhoDeclaredIt(bool sentFromCase)
    {
        var capture = Pegasus.Core.Tests.PhotoCapture.PhotoCaptureTestData.Capture(
            origin: sentFromCase
                ? Pegasus.Core.PhotoCapture.PhotoCaptureOrigin.CaseLink
                : Pegasus.Core.PhotoCapture.PhotoCaptureOrigin.StandingStaff) with
        {
            IssuedByStaffId = sentFromCase ? Guid.NewGuid() : null
        };
        var captures = Pegasus.Core.Tests.ImageIntake.AutomaticImageIntakeTests.Forwarder
            .For<Pegasus.Core.PhotoCapture.IPhotoCaptureStore>(null);
        captures.Overrides[nameof(Pegasus.Core.PhotoCapture.IPhotoCaptureStore.GetAsync)] = args =>
            Task.FromResult((Guid)args[0]! == capture.Id ? capture : null);
        var store = new RecordingStore();
        var registerUnidentified = new RecordingRegisterUnidentified();
        var sut = CreateSut(
            new StubReader(Readable()),
            store,
            registerUnidentified: registerUnidentified,
            photoCaptures: (Pegasus.Core.PhotoCapture.IPhotoCaptureStore)captures.Proxy);
        var source = CreateSource() with
        {
            Actor = IntakeActorIdentity.PhotoCapture(capture.Id),
            SourceIdentity = new(IntakeSourceChannel.PhotoCapture, "11111111111111111111111111111111-1"),
            DeclaredCaseId = capture.CaseId
        };

        await sut.ExecuteRetainedAsync(source, "retained/photo.jpg");

        var expected = sentFromCase
            ? Pegasus.Core.PhotoCapture.PhotoCaptureIntakeRules.CaseLinkDestinationReason
            : Pegasus.Core.PhotoCapture.PhotoCaptureIntakeRules.RoutedDestinationReason;
        var draft = Assert.Single(store.Drafts);
        Assert.Equal(IntakeDecision.NeedsSorting, draft.Decision);
        Assert.Equal(expected, draft.DecisionReason);
        Assert.Contains(draft.Evidence, evidence =>
            evidence.Signal == IntakeEvidenceSignals.DeclaredDestination
            && evidence.Detail == expected);
        Assert.DoesNotContain(draft.Evidence, evidence => evidence.Detail.Contains("declared by staff", StringComparison.Ordinal));
        Assert.Empty(registerUnidentified.Requests);
    }

    [Fact]
    public async Task DeclaredDestinationIsRefusedOnTheDirectPath()
    {
        var sut = CreateSut(new StubReader(Readable()), new RecordingStore());
        var source = CreateSource() with { DeclaredCaseId = Guid.NewGuid() };

        await Assert.ThrowsAsync<ArgumentException>(() => sut.ExecuteAsync(source));
    }

    [Fact]
    public async Task ADeclaredDocumentTypeIsRefusedOnTheDirectPath()
    {
        var sut = CreateSut(new StubReader(Readable()), new RecordingStore());
        var source = CreateSource() with { DeclaredDocumentType = DocumentSemanticRole.ExternalEstimate };

        await Assert.ThrowsAsync<ArgumentException>(() => sut.ExecuteAsync(source));
    }

    [Fact]
    public async Task ReaderExceptionIsSanitisedBeforePersistence()
    {
        const string sensitiveDetail = "storage-account-secret-detail";
        var reader = new StubReader((_, _) => throw new InvalidOperationException(sensitiveDetail));
        var store = new RecordingStore();
        var sut = CreateSut(reader, store);

        var result = await sut.ExecuteAsync(CreateSource());

        var draft = Assert.Single(store.Drafts);
        Assert.Equal(IntakeDecision.TechnicalFailure, draft.Decision);
        Assert.Equal("source_reader_failure", draft.FailureCode);
        Assert.Equal("The uploaded source could not be read because of a technical failure.", draft.FailureReason);
        Assert.DoesNotContain(sensitiveDetail, draft.FailureReason, StringComparison.Ordinal);
        Assert.DoesNotContain(sensitiveDetail, result.FailureReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReaderCancellationIsPropagatedWithoutPersistence()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var reader = new StubReader((_, token) => throw new OperationCanceledException(token));
        var store = new RecordingStore();
        var sut = CreateSut(reader, store);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.ExecuteAsync(CreateSource(), cancellation.Token));

        Assert.Empty(store.Drafts);
    }

#pragma warning disable CA2201 // These tests verify that runtime-reserved terminal exceptions are never swallowed.
    [Fact]
    public void ExceptionPolicyRejectsTerminalExceptionsAndAcceptsRecoverableExceptions()
    {
        Assert.False(IntakeExceptionPolicy.IsRecoverable(new OperationCanceledException()));
        Assert.False(IntakeExceptionPolicy.IsRecoverable(new OutOfMemoryException()));
        Assert.False(IntakeExceptionPolicy.IsRecoverable(new AccessViolationException()));
        Assert.True(IntakeExceptionPolicy.IsRecoverable(new InvalidOperationException()));
    }

    [Fact]
    public async Task ReaderOutOfMemoryIsPropagatedWithoutPersistence()
    {
        var reader = new StubReader((_, _) => throw new OutOfMemoryException());
        var store = new RecordingStore();
        var sut = CreateSut(reader, store);

        await Assert.ThrowsAsync<OutOfMemoryException>(() => sut.ExecuteAsync(CreateSource()));

        Assert.Empty(store.Drafts);
    }
#pragma warning restore CA2201

    [Fact]
    public void ExceptionPolicyTreatsTheSqlClientPoolTimeoutAsTransient() =>
        Assert.True(IntakeExceptionPolicy.IsTransientFailure(
            new InvalidOperationException(SqlClientPoolTimeoutMessage)));

    [Fact]
    public void ExceptionPolicyTreatsAPoolTimeoutInsideAnotherExceptionAsTransient() =>
        Assert.True(IntakeExceptionPolicy.IsTransientFailure(
            new InvalidOperationException(
                "The save failed.",
                new InvalidOperationException(SqlClientPoolTimeoutMessage))));

    [Fact]
    public void ExceptionPolicyDoesNotTreatAnotherInvalidOperationAsTransient() =>
        Assert.False(IntakeExceptionPolicy.IsTransientFailure(
            new InvalidOperationException("The sequence contains no elements.")));

    [Fact]
    public async Task FirstAttemptTransientReaderFailurePropagatesWithoutAllocatingUnidentified()
    {
        // Retryable processing must remain in processing: a transient reader
        // fault (timeout, I/O, dependency-unavailable) on an attempt that the
        // queued caller can still retry must not be persisted as a terminal
        // receipt, and must therefore never allocate a U-reference.
        var reader = new StubReader((_, _) => throw new TimeoutException("transient reader outage"));
        var store = new RecordingStore();
        var registerUnidentified = new RecordingRegisterUnidentified();
        var sut = CreateSut(reader, store, registerUnidentified: registerUnidentified);

        await Assert.ThrowsAsync<TimeoutException>(() => sut.ExecuteRetainedAsync(
            CreateSource(),
            "retained-storage-key",
            replaceExisting: false,
            isFinalAttempt: false));

        Assert.Empty(store.Drafts);
        Assert.Empty(registerUnidentified.Requests);
    }

    [Theory]
    [InlineData("mail", IntakeSourceChannel.Mailbox, "application/pdf", "selected.pdf")]
    [InlineData("upload-pdf", IntakeSourceChannel.ManualUpload, "application/pdf", "scan.pdf")]
    public async Task FinalAttemptTransientReaderFailureIsTerminalAndAllocatesNoUnidentifiedForNonImageMaterial(
        string name,
        IntakeSourceChannel channel,
        string mediaType,
        string fileName)
    {
        // Once the queued caller has no retry left, the same transient reader
        // fault must still resolve to a terminal technical-failure receipt so
        // custody is not silently stranded. Only images become Unidentified
        // (operator, 13 October 2026): an e-mail waits in the Inbox's No Case
        // Found scope and a document is refused by its upload.
        var reader = new StubReader((_, _) => throw new TimeoutException("transient reader outage"));
        var store = new RecordingStore();
        var registerUnidentified = new RecordingRegisterUnidentified();
        var sut = CreateSut(reader, store, registerUnidentified: registerUnidentified);

        var result = await sut.ExecuteRetainedAsync(
            CreateSource() with
            {
                FileName = fileName,
                MediaType = mediaType,
                SourceIdentity = new(channel, $"transient-{name}")
            },
            "retained-storage-key",
            replaceExisting: false,
            isFinalAttempt: true);

        Assert.Equal(IntakeDecision.TechnicalFailure, result.Decision);
        var draft = Assert.Single(store.Drafts);
        Assert.Equal(IntakeDecision.TechnicalFailure, draft.Decision);
        Assert.Empty(registerUnidentified.Requests);
    }

    [Fact]
    public async Task FinalAttemptTransientReaderFailureOnAnUploadedImageAllocatesUnidentified()
    {
        // The image twin: an uploaded image file that could not be read still
        // becomes an Unidentified item. Received file Q3: a file processing
        // could not read is one outcome to the person, Could not be read, and
        // the item says what kind of file it was.
        var reader = new StubReader((_, _) => throw new TimeoutException("transient reader outage"));
        var store = new RecordingStore();
        var registerUnidentified = new RecordingRegisterUnidentified();
        var sut = CreateSut(reader, store, registerUnidentified: registerUnidentified);

        var result = await sut.ExecuteRetainedAsync(
            CreateSource() with
            {
                FileName = "IMG_1.jpg",
                MediaType = "image/jpeg",
                SourceIdentity = new(IntakeSourceChannel.ManualUpload, "transient-upload-image")
            },
            "retained-storage-key",
            replaceExisting: false,
            isFinalAttempt: true);

        Assert.Equal(IntakeDecision.TechnicalFailure, result.Decision);
        var request = Assert.Single(registerUnidentified.Requests);
        Assert.Equal(UnidentifiedReasonCode.CouldNotBeRead, request.ReasonCode);
        Assert.Equal("Image", request.FileKind);
    }

    [Theory]
    [InlineData("application/pdf", "scan.pdf", "PDF")]
    [InlineData("image/jpeg", "IMG_1.jpg", "Image")]
    [InlineData("application/vnd.openxmlformats-officedocument.wordprocessingml.document", "letter.docx", "Word document")]
    [InlineData("application/octet-stream", "unknown.xyz", "XYZ file")]
    [InlineData("application/octet-stream", "", "File")]
    public void TheFileKindReadsInOperatorWords(string mediaType, string fileName, string expected) =>
        Assert.Equal(expected, UnidentifiedFileKind.Describe(mediaType, fileName));

    [Fact]
    public async Task StoreCancellationIsPropagatedWithoutRetry()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var store = new RecordingStore((_, token) => throw new OperationCanceledException(token));
        var sut = CreateSut(new StubReader(Readable()), store);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.ExecuteAsync(CreateSource(), cancellation.Token));

        Assert.Single(store.Drafts);
    }

    [Fact]
    public async Task ArtifactFailureIsRetryableWithSameTokenAndCreatesNoReceipt()
    {
        var artifactStore = new RecordingArtifactStore(failuresBeforeSuccess: 1);
        var reader = new StubReader(Readable());
        var store = new RecordingStore();
        var sut = CreateSut(reader, store, artifactStore);
        var source = CreateSource();

        await Assert.ThrowsAsync<IntakeArtifactRetentionException>(() => sut.ExecuteAsync(source));

        Assert.Empty(reader.Sources);
        Assert.Empty(store.Drafts);

        var retried = await sut.ExecuteAsync(source);

        Assert.Equal(source.SourceIdentity, retried.SourceIdentity);
        Assert.Single(store.Drafts);
        Assert.Equal(2, artifactStore.StoredHashes.Count);
        Assert.Equal(artifactStore.StoredHashes[0], artifactStore.StoredHashes[1]);
    }

    [Fact]
    public async Task PostArtifactPersistenceFailureLeavesReusableBytesForRetry()
    {
        var attempts = 0;
        var store = new RecordingStore((draft, _) =>
        {
            attempts++;
            return attempts == 1
                ? Task.FromException<IntakeReceipt>(new InvalidOperationException("controlled database failure"))
                : Task.FromResult(RecordingStore.RecordFrom(draft));
        });
        var artifactStore = new RecordingArtifactStore();
        var sut = CreateSut(new StubReader(Readable()), store, artifactStore);
        var source = CreateSource();

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(source));
        var retried = await sut.ExecuteAsync(source);

        Assert.Equal(source.SourceIdentity, retried.SourceIdentity);
        Assert.Equal(2, store.Drafts.Count);
        Assert.Equal(2, artifactStore.StoredHashes.Count);
        Assert.Equal(artifactStore.StoredHashes[0], artifactStore.StoredHashes[1]);
    }

    [Fact]
    public async Task IncompleteReaderResultOverridesConfirmingQdosContent()
    {
        var readResult = Readable(content:
        [
            new(
                IntakeEvidenceSource.DocumentContent,
                "controlled incomplete content",
                "QDOS instruction\nClaimant Name: A\nClaim Number: B")
        ]) with { IsIncomplete = true };
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(readResult), store);

        var result = await sut.ExecuteAsync(CreateSource());

        Assert.Equal(IntakeDecision.NeedsSorting, result.Decision);
        Assert.Null(result.InstructionDraft);
        Assert.Null(result.ExtractionPolicyKey);
    }

    [Fact]
    public async Task IncompleteReadWithPhotographsRegistersUnidentifiedWithoutDeferringToImageAutomation()
    {
        // An incomplete read never enters image automation (ADR-0005 item 11,
        // operator, 12 October 2026), so this hook registers it itself.
        var photograph = new IntakeAssetCandidate(
            "incomplete.pdf, page 1, image 1",
            "page-1-image-1.jpg",
            "image/jpeg",
            new byte[121_652],
            IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded,
            PageNumber: 1,
            WidthPixels: 547,
            HeightPixels: 650);
        var readResult = Readable(
            transportEvidence: [],
            content:
            [
                new(
                    IntakeEvidenceSource.PdfContent,
                    "incomplete.pdf, page 1",
                    "Supplementary Report")
            ]) with
        {
            Assets = [photograph],
            IsIncomplete = true
        };
        var store = new RecordingStore();
        var registerUnidentified = new RecordingRegisterUnidentified();
        var sut = CreateSut(new StubReader(readResult), store, registerUnidentified: registerUnidentified);
        var source = CreateSource() with
        {
            SourceIdentity = new(IntakeSourceChannel.ManualUpload, "incomplete-read")
        };

        var receipt = await sut.ExecuteRetainedAsync(source, "retained/incomplete.pdf");

        Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
        var signal = Assert.Single(receipt.Evidence, item =>
            item.Signal == IntakeEvidenceSignals.IncompleteRead);
        Assert.Equal(IntakeEvidenceSource.SystemDefault, signal.Source);
        Assert.Equal(receipt.DecisionReason, signal.Detail);
        Assert.True(ImageIntakeLifecycleRules.IsImageOnlyMaterial(receipt));
        Assert.False(ImageIntakeLifecycleRules.IsImageAutomationEligible(receipt));
        Assert.False(ProcessIntake.IsDeferredForAutomation(receipt));
        var request = Assert.Single(registerUnidentified.Requests);
        Assert.Equal(UnidentifiedOrigin.Receipt(receipt.Id), request.Origin);
    }

    [Fact]
    public async Task SenderlessScannedDocumentRetainsOcrRequiredWithoutEstablishingQdos()
    {
        var readResult = Readable(
            requiresOcr: true,
            transportEvidence: [],
            content:
            [
                new(
                    IntakeEvidenceSource.PdfContent,
                    "uploaded scan, page 1",
                    string.Empty)
            ]);
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(readResult), store);
        var source = CreateSource() with
        {
            SourceIdentity = new(IntakeSourceChannel.ManualUpload, "senderless-scan")
        };

        var result = await sut.ExecuteAsync(source);

        Assert.Equal(IntakeDecision.OcrRequired, result.Decision);
        Assert.Equal("ocr_required", result.FailureCode);
        Assert.Null(result.MailRouteDecision);
        Assert.Null(result.InstructionDraft);
        Assert.Empty(result.Fields);
    }

    [Fact]
    public async Task IncompleteReaderResultRetainsCustodyWithoutConsultingExtractionPolicy()
    {
        var derivedAsset = new IntakeAssetCandidate(
            "embedded vehicle image",
            "vehicle.jpg",
            "image/jpeg",
            new byte[40_000],
            IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded,
            PageNumber: 1,
            WidthPixels: 800,
            HeightPixels: 600);
        var readResult = Readable(content:
        [
            new(
                IntakeEvidenceSource.DocumentContent,
                "controlled incomplete content",
                "QDOS instruction\nClaimant Name: A\nClaim Number: B")
        ]) with
        {
            Assets = [derivedAsset],
            IsIncomplete = true
        };
        var store = new RecordingStore();
        var artifactStore = new RecordingArtifactStore();
        var sut = CreateSut(
            new StubReader(readResult),
            store,
            artifactStore,
            new ThrowingPolicy());

        var result = await sut.ExecuteAsync(CreateSource());

        var draft = Assert.Single(store.Drafts);
        var assets = Assert.IsAssignableFrom<IReadOnlyList<IntakeAssetRecord>>(draft.Assets);
        Assert.Equal(IntakeDecision.NeedsSorting, result.Decision);
        Assert.Equal(IntakeDecision.NeedsSorting, draft.Decision);
        Assert.Null(draft.InstructionDraft);
        Assert.Null(draft.ExtractionPolicyKey);
        Assert.Equal(IntakeEvidenceSignals.IncompleteRead, Assert.Single(draft.Evidence).Signal);
        Assert.Collection(
            assets,
            source =>
            {
                Assert.Equal(IntakeAssetKind.Source, source.Kind);
                Assert.Equal(IntakeAssetDisposition.Source, source.Disposition);
            },
            derived =>
            {
                Assert.Equal("embedded vehicle image", derived.SourceLabel);
                Assert.Equal("vehicle.jpg", derived.FileName);
                Assert.Equal(IntakeAssetKind.EmbeddedImage, derived.Kind);
                Assert.Equal(IntakeAssetDisposition.Embedded, derived.Disposition);
            });
        Assert.Equal(2, artifactStore.StoredHashes.Count);
    }

    [Fact]
    public async Task ReevaluationReadsACorrectedClassificationInsteadOfClassifyingAgain()
    {
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(Readable()), store);
        var source = CreateSource();
        var first = await sut.ExecuteAsync(source);
        var correction = MailClassificationResult.Classified(
            MailCategory.NewInstruction,
            [],
            "Corrected by staff.",
            "shared-mail-policy",
            2,
            CaseType.Inspection);

        // A corrected decision (version above one) is read in place of the
        // classifier, so the replaced evaluation carries it.
        store.ExistingRecord = first with { MailClassificationDecision = correction, MailClassificationVersion = 2 };
        var reevaluated = await sut.ExecuteRetainedAsync(source, "retained-storage-key", replaceExisting: true);
        Assert.Same(correction, store.Drafts[^1].MailClassificationDecision);
        Assert.Same(correction, reevaluated.MailClassificationDecision);

        // An automatic decision (version one) is classified again.
        store.ExistingRecord = first with { MailClassificationDecision = correction, MailClassificationVersion = 1 };
        await sut.ExecuteRetainedAsync(source, "retained-storage-key", replaceExisting: true);
        Assert.NotSame(correction, store.Drafts[^1].MailClassificationDecision);
    }

    [Fact]
    public async Task MatchingReceiptReplayDoesNotReadOrRetainSourceAgain()
    {
        var reader = new StubReader(Readable());
        var store = new RecordingStore();
        var artifactStore = new RecordingArtifactStore();
        var sut = CreateSut(reader, store, artifactStore);
        var source = CreateSource();

        var first = await sut.ExecuteAsync(source);
        store.ExistingRecord = first;

        var replay = await sut.ExecuteAsync(source);

        Assert.Equal(first.Id, replay.Id);
        Assert.True(replay.IsDuplicate);
        Assert.Single(reader.Sources);
        Assert.Single(store.Drafts);
        Assert.Single(artifactStore.StoredHashes);
    }

    [Fact]
    public async Task ReceiptReplayResumesHoldingRetentionAfterTheFirstRecordingFailure()
    {
        var receiptStore = new RecordingStore();
        var artifactStore = new RecordingArtifactStore();
        var retentionStore = new ReplayHoldingRetentionStore();
        var custody = new RecordingHoldingCustody();
        var retention = new RetainIncomingArtifact(custody, retentionStore);
        var reader = new StubReader(Readable());
        var sut = CreateSut(
            reader, receiptStore, artifactStore,
            retainIncomingArtifact: retention);
        var source = CreateSource();

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(source));
        receiptStore.ExistingRecord = RecordingStore.RecordFrom(
            Assert.Single(receiptStore.Drafts));

        var replay = await sut.ExecuteAsync(source);

        Assert.True(replay.IsDuplicate);
        Assert.Single(reader.Sources);
        Assert.Single(receiptStore.Drafts);
        Assert.Equal(2, custody.OperationKeys.Count);
        Assert.Single(custody.OperationKeys.Distinct(StringComparer.Ordinal));
        Assert.Equal(IncomingArtifactCustodyState.Confirmed, retentionStore.State);
    }

    [Fact]
    public async Task EmbeddedBannerIsExcludedBeforeItCanReachHoldingCustody()
    {
        var banner = new IntakeAssetCandidate(
            "uploaded images.pdf, page 1, image 1",
            "page-1-image-1.png",
            "image/png",
            new byte[110_783],
            IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded,
            PageNumber: 1,
            WidthPixels: 1990,
            HeightPixels: 437);
        var photograph = new IntakeAssetCandidate(
            "uploaded images.pdf, page 1, image 2",
            "page-1-image-2.jpg",
            "image/jpeg",
            new byte[121_652],
            IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded,
            PageNumber: 1,
            WidthPixels: 547,
            HeightPixels: 650);
        var readResult = Readable() with { Assets = [banner, photograph] };
        var artifactStore = new RecordingArtifactStore();

        var receipt = await CreateSut(
            new StubReader(readResult), new RecordingStore(), artifactStore).ExecuteAsync(CreateSource());

        Assert.Equal(["selected.pdf", "page-1-image-2.jpg"],
            receipt.AssetRecords.Select(asset => asset.FileName));
        Assert.Equal(2, artifactStore.StoredHashes.Count);
    }

    /// <summary>
    /// R225 (operator, 22 October 2026): one row per visible placement, the
    /// bytes stored once and shared.
    /// </summary>
    [Fact]
    public async Task APhotographPlacedThreeTimesIsStoredOnceWithARowPerPlacement()
    {
        var photograph = new byte[121_652];
        var placements = Enumerable.Range(1, 3)
            .Select(image => new IntakeAssetCandidate(
                $"uploaded images.pdf, page 1, image {image}",
                $"page-1-image-{image}.jpg",
                "image/jpeg",
                photograph,
                IntakeAssetKind.EmbeddedImage,
                IntakeAssetDisposition.Embedded,
                PageNumber: 1,
                WidthPixels: 547,
                HeightPixels: 650))
            .ToArray();
        var artifactStore = new RecordingArtifactStore();

        var receipt = await CreateSut(
                new StubReader(Readable() with { Assets = placements }), new RecordingStore(), artifactStore)
            .ExecuteAsync(CreateSource());

        var rows = receipt.AssetRecords.Where(asset => asset.Kind == IntakeAssetKind.EmbeddedImage).ToArray();
        Assert.Equal(
            ["page-1-image-1.jpg", "page-1-image-2.jpg", "page-1-image-3.jpg"],
            rows.Select(asset => asset.FileName));
        Assert.Equal(3, rows.Select(asset => asset.Id).Distinct().Count());
        Assert.Single(rows.Select(asset => asset.StorageKey).Distinct());
        Assert.Equal(2, artifactStore.StoredHashes.Count);
    }

    /// <summary>
    /// One receipt's files go into holding custody up to four at once, and a
    /// file that fails does not stop the others: each runs to its own end
    /// before the failure is thrown.
    /// </summary>
    [Fact]
    public async Task HoldingCustodyRetainsFourFilesAtOnceAndAFailureLetsTheOthersFinish()
    {
        var receiptStore = new RecordingStore();
        var custody = new OverlappingHoldingCustody(ProcessIntake.MaximumConcurrentRetentions);
        var sut = CreateSut(
            new StubReader(Readable() with { Assets = PdfAttachments(9) }),
            receiptStore,
            retainIncomingArtifact: new RetainIncomingArtifact(
                custody, new FailingLookupHoldingRetentionStore(failingLookup: 2)));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.ExecuteAsync(CreateSource()));

        Assert.Equal(FailingLookupHoldingRetentionStore.FailureMessage, failure.Message);
        Assert.Equal(ProcessIntake.MaximumConcurrentRetentions, custody.MaximumInFlight);
        var held = Assert.Single(receiptStore.Drafts).AssetRecords.Count;
        Assert.True(held > ProcessIntake.MaximumConcurrentRetentions);
        Assert.Equal(held - 1, custody.OperationKeys.Count);
    }

    /// <summary>
    /// One receipt's reader candidates are stored up to four at once, and a
    /// candidate that fails does not stop the others: each runs to its own end
    /// before the failure is thrown. The failure thrown is the first in reader
    /// order, although a later candidate fails earlier.
    /// </summary>
    [Fact]
    public async Task RetentionStoresFourCandidatesAtOnceAndAFailureLetsTheOthersFinish()
    {
        var documents = PdfAttachments(9);
        byte[] failing = [2, 4];
        var artifactStore = new OverlappingArtifactStore(
            ProcessIntake.MaximumConcurrentRetentions, failing);
        var receiptStore = new RecordingStore();
        var sut = CreateSut(
            new StubReader(Readable() with { Assets = documents }), receiptStore, artifactStore);

        var failure = await Assert.ThrowsAsync<IntakeArtifactRetentionException>(
            () => sut.ExecuteAsync(CreateSource()));

        Assert.Equal("controlled artifact failure for document 2", failure.InnerException?.Message);
        Assert.Equal(ProcessIntake.MaximumConcurrentRetentions, artifactStore.MaximumInFlight);
        Assert.Equal(1 + documents.Length, artifactStore.Calls);
        Assert.Equal(1 + documents.Length - failing.Length, artifactStore.StoredCount);
        Assert.Empty(receiptStore.Drafts);
    }

    /// <summary>
    /// The receipt lists the source and then the candidates in reader order,
    /// whatever order the uploads finish in.
    /// </summary>
    [Fact]
    public async Task RetentionKeepsCandidateOrderWhenUploadsFinishOutOfOrder()
    {
        var documents = PdfAttachments(9);
        var artifactStore = new OverlappingArtifactStore(ProcessIntake.MaximumConcurrentRetentions);
        var sut = CreateSut(
            new StubReader(Readable() with { Assets = documents }), new RecordingStore(), artifactStore);

        var receipt = await sut.ExecuteAsync(CreateSource());

        Assert.Equal(new byte[] { 4, 3, 2, 1 }, artifactStore.HeldFinishOrder);
        Assert.Equal(
            documents.Select(document => document.FileName).Prepend("selected.pdf"),
            receipt.AssetRecords.Select(asset => asset.FileName));
    }

    [Fact]
    public async Task UnconfirmedHoldingCustodyKeepsTheReceiptOnTheExistingRetryPath()
    {
        var receiptStore = new RecordingStore();
        var retention = new RetainIncomingArtifact(
            new RecordingHoldingCustody(CaseArtifactCustodyDisposition.Unknown),
            new UnknownHoldingRetentionStore());
        var sut = CreateSut(
            new StubReader(Readable()), receiptStore,
            retainIncomingArtifact: retention);

        await Assert.ThrowsAsync<IntakeDependencyUnavailableException>(
            () => sut.ExecuteAsync(CreateSource()));

        Assert.Single(receiptStore.Drafts);
    }

    [Theory]
    [InlineData(false, IntakeDecision.NeedsSorting, AutomaticCaseEvidencePromotionOutcome.NotApplicable, true)]
    [InlineData(false, IntakeDecision.CaseCreated, AutomaticCaseEvidencePromotionOutcome.NotApplicable, true)]
    [InlineData(false, IntakeDecision.NeedsSorting, AutomaticCaseEvidencePromotionOutcome.Failed, true)]
    [InlineData(true, IntakeDecision.CaseCreated, AutomaticCaseEvidencePromotionOutcome.NotApplicable, false)]
    [InlineData(false, IntakeDecision.ImageIntakeRegistered, AutomaticCaseEvidencePromotionOutcome.NotApplicable, false)]
    [InlineData(false, IntakeDecision.NeedsSorting, AutomaticCaseEvidencePromotionOutcome.Confirmed, false)]
    [InlineData(false, IntakeDecision.NeedsSorting, AutomaticCaseEvidencePromotionOutcome.Pending, false)]
    public async Task OnlyIntakeNoAutomaticDestinationFilesIsHeld(
        bool allocated,
        IntakeDecision decision,
        AutomaticCaseEvidencePromotionOutcome promotion,
        bool held)
    {
        var receipt = await CreateSut(new StubReader(Readable()), new RecordingStore())
            .ExecuteAsync(CreateSource());
        var settled = receipt with
        {
            Decision = decision,
            AcceptedCaseId = allocated ? Guid.NewGuid() : null
        };

        Assert.Equal(held, ProcessIntake.RequiresHolding(settled, promotion));
    }

    [Fact]
    public async Task ConfirmedHoldingCustodyDoesNotReadStagingAgainDuringRepair()
    {
        var receiptStore = new RecordingStore();
        var artifacts = new RecordingArtifactStore();
        var initial = await CreateSut(
            new StubReader(Readable()), receiptStore, artifacts).ExecuteAsync(CreateSource());
        var confirmed = initial with
        {
            Assets = initial.AssetRecords
                .Select(asset => asset with { CustodyState = IncomingArtifactCustodyState.Confirmed })
                .ToArray()
        };
        receiptStore.ExistingRecord = confirmed;
        var custody = new RecordingHoldingCustody();
        var sut = CreateSut(
            new StubReader(Readable()), receiptStore, artifacts,
            retainIncomingArtifact: new RetainIncomingArtifact(
                custody, new UnknownHoldingRetentionStore()));

        var repaired = await sut.RetainHoldingAssetsAsync(confirmed, CancellationToken.None);

        Assert.Equal(confirmed.Id, repaired.Id);
        Assert.Equal(0, artifacts.ReadCount);
        Assert.Empty(custody.OperationKeys);
    }

    [Theory]
    [InlineData("Connexus Vehicle Assessors\nEngineer Repairable Report")]
    [InlineData("INVOICE\nAmount Due")]
    public async Task RecognizedNonImageDocumentWithPhotographRemainsOnItsOriginalRoute(
        string documentText)
    {
        var photograph = new IntakeAssetCandidate(
            "standalone-report.pdf, page 1, image 1",
            "vehicle.jpg",
            "image/jpeg",
            new byte[121_652],
            IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded,
            PageNumber: 1,
            WidthPixels: 547,
            HeightPixels: 650);
        var readResult = Readable(
            transportEvidence: [],
            content:
            [
                new(
                    IntakeEvidenceSource.PdfContent,
                    "standalone-report.pdf, page 1",
                    documentText)
            ]) with { Assets = [photograph] };
        var source = CreateSource() with
        {
            SourceIdentity = new(IntakeSourceChannel.ManualUpload, "standalone-report")
        };

        var receipt = await CreateSut(new StubReader(readResult), new RecordingStore())
            .ExecuteAsync(source);

        Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
        Assert.Equal(
            "Unrecognised Principal",
            receipt.DecisionReason);
        Assert.Null(receipt.InstructionDraft);
        Assert.Empty(receipt.Fields);
        Assert.Contains(receipt.Evidence, item =>
            item.Signal == IntakeEvidenceSignals.RecognizedNonImageDocument);
        // R186: the report is correspondence or evidence, so it is neither
        // Image Intake nor Unidentified material; its photograph is still
        // selected, to be filed with it once its Case is matched (R226).
        Assert.False(ImageIntakeLifecycleRules.IsImageOnlyMaterial(receipt));
        Assert.False(ImageIntakeLifecycleRules.IsImageAutomationEligible(receipt));
        Assert.False(ProcessIntake.IsDeferredForAutomation(receipt));
        Assert.False(ProcessIntake.IsUnidentifiedEligible(receipt));
        Assert.Single(InstructionEvidenceImages.Select(receipt.AssetRecords));
    }

    /// <summary>
    /// R296-R298 (operator, 22 October 2026): a PDF with a readable text layer
    /// is a document whatever its issuer, an image-only PDF a source carries is
    /// a document too, and one signal covers the whole source, so its loose
    /// photographs open no Image Intake or Unidentified item. Every shape's
    /// photographs stay selected, and once its Case is matched they are filed
    /// with it as Case images (R226). An uploaded PDF of photographs alone,
    /// and photographs with no PDF, stay image material.
    /// </summary>
    [Theory]
    [InlineData("text-attached", false, true, true, false, false)]
    [InlineData("image-attached", false, false, true, false, false)]
    [InlineData("pdf-loose", false, false, false, false, false)]
    [InlineData("text-case", false, true, true, false, true)]
    [InlineData("image-case", false, false, true, false, true)]
    [InlineData("loose-case", false, false, false, false, true)]
    [InlineData("root-text", true, true, true, false, false)]
    [InlineData("root-image", true, false, true, true, false)]
    [InlineData("no-pdf", null, false, false, true, false)]
    public async Task APdfMakesItsSourceADocumentCarrier(
        string shape,
        bool? pdfIsRoot,
        bool hasTextLayer,
        bool photographInPdf,
        bool imageMaterial,
        bool withCase)
    {
        _ = shape;
        var pdfLabel = pdfIsRoot == true ? "uploaded selected.pdf" : "outer message, attachment 1: report.pdf";
        var photograph = photographInPdf
            ? new IntakeAssetCandidate(
                $"{pdfLabel}, page 1, image 1", "page-1-image-1.jpg", "image/jpeg", new byte[121_652],
                IntakeAssetKind.EmbeddedImage, IntakeAssetDisposition.Embedded, PageNumber: 1,
                WidthPixels: 547, HeightPixels: 650)
            : new IntakeAssetCandidate(
                "outer message, attachment 2: damage.jpg", "damage.jpg", "image/jpeg", new byte[121_652],
                IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment,
                WidthPixels: 547, HeightPixels: 650);
        var readResult = Readable(transportEvidence: []) with
        {
            Assets = [photograph],
            Pdfs = pdfIsRoot is { } isRoot ? [new(pdfLabel, isRoot, PageCount: 1, hasTextLayer)] : []
        };
        var source = CreateSource() with
        {
            SourceIdentity = new(IntakeSourceChannel.ManualUpload, $"document-carrier-{shape}")
        };

        var artifactStore = new RecordingArtifactStore();

        var receipt = await CreateSut(new StubReader(readResult), new RecordingStore(), artifactStore)
            .ExecuteAsync(source);

        Assert.Equal(
            !imageMaterial,
            receipt.Evidence.Any(item => item.Signal == IntakeEvidenceSignals.RecognizedNonImageDocument));
        Assert.Equal(imageMaterial, ImageIntakeLifecycleRules.IsImageOnlyMaterial(receipt));
        Assert.Equal(imageMaterial, ProcessIntake.BecomesUnidentified(receipt));
        Assert.Single(InstructionEvidenceImages.Select(receipt.AssetRecords));
        if (withCase)
        {
            var caseId = Guid.NewGuid();
            var custody = new RecordingHoldingCustody();
            var filing = await new PromoteAssociatedIntakeCaseEvidence(
                    artifactStore, custody, new ReadyPromotionStore())
                .ExecuteAsync(receipt with { ManualAssociationVersion = 1, ManualLinkedCaseId = caseId });

            Assert.Equal(AutomaticCaseEvidencePromotionOutcome.Confirmed, filing);
            var filed = Assert.Single(
                custody.Requests,
                request => request.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.Image);
            Assert.Equal(photograph.FileName, filed.FileName);
            Assert.Equal<Guid?>(caseId, filed.CaseId);
        }
    }

    /// <summary>
    /// R297-R298 (operator, 22 October 2026): an e-mail whose PDF attachment
    /// a read limit stopped still carries a PDF, so it is a document carrier:
    /// the photographs read before the stop are kept and selected, and the
    /// e-mail opens no Image Intake or Unidentified item.
    /// </summary>
    [Fact]
    public async Task AnEmailWhosePdfAttachmentAReadLimitStoppedIsStillADocumentCarrier()
    {
        const string pdfLabel = "outer message, attachment 1: VD IMAGES.pdf";
        var photograph = new IntakeAssetCandidate(
            $"{pdfLabel}, page 1, image 1", "page-1-image-1.jpg", "image/jpeg", new byte[121_652],
            IntakeAssetKind.EmbeddedImage, IntakeAssetDisposition.Embedded, PageNumber: 1,
            WidthPixels: 547, HeightPixels: 650);
        var readResult = Readable(transportEvidence: []) with
        {
            IsIncomplete = true,
            Assets = [photograph],
            Pdfs = [new(pdfLabel, IsRoot: false, PageCount: 12, HasTextLayer: false)]
        };
        var source = CreateSource() with
        {
            SourceIdentity = new(IntakeSourceChannel.ManualUpload, "document-carrier-over-budget")
        };

        var receipt = await CreateSut(new StubReader(readResult), new RecordingStore())
            .ExecuteAsync(source);

        Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
        Assert.Contains(receipt.Evidence, item => item.Signal == IntakeEvidenceSignals.IncompleteRead);
        Assert.Contains(receipt.Evidence, item => item.Signal == IntakeEvidenceSignals.RecognizedNonImageDocument);
        Assert.Single(InstructionEvidenceImages.Select(receipt.AssetRecords));
        Assert.False(ImageIntakeLifecycleRules.IsImageOnlyMaterial(receipt));
        Assert.False(ProcessIntake.BecomesUnidentified(receipt));
        Assert.False(ProcessIntake.IsUnidentifiedEligible(receipt));
    }

    /// <summary>
    /// R939 and R940 (operator, 11 November 2026), from U76: an instruction
    /// letter sent as a .docx whose header picture was its only "photograph".
    /// A source carrying a Word document is a document carrier as one carrying
    /// a PDF is, whether or not its read completed, and a picture in the
    /// document's header or footer is letterhead art and is not kept. A .docx
    /// of photographs keeps them, selected and among the photographs the mail
    /// read reads. A Word document that is itself the source is unchanged.
    /// </summary>
    [Theory]
    [InlineData("letter-with-letterhead", true, "header", false, true, 0)]
    [InlineData("photographs-in-docx", true, "body", false, true, 1)]
    [InlineData("docx-beside-a-photograph", true, "attached", false, true, 1)]
    [InlineData("docx-a-limit-stopped", true, "body", true, true, 1)]
    [InlineData("docx-is-the-source", false, "body", false, false, 1)]
    public async Task AWordDocumentMakesItsSourceADocumentCarrier(
        string shape,
        bool carried,
        string placement,
        bool incomplete,
        bool carrier,
        int photographs)
    {
        const string wordLabel = "outer message, attachment 1: Instructing_Repairer.docx";
        var picture = placement == "attached"
            ? new IntakeAssetCandidate(
                "outer message, attachment 2: damage.jpg", "damage.jpg", "image/jpeg", new byte[121_652],
                IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment,
                WidthPixels: 547, HeightPixels: 650)
            : new IntakeAssetCandidate(
                $"{wordLabel}, embedded image 1", "image1.png", "image/png", new byte[845_593],
                IntakeAssetKind.EmbeddedImage, IntakeAssetDisposition.Embedded,
                WidthPixels: 1112, HeightPixels: 1414,
                InHeaderOrFooter: placement == "header");
        var readResult = Readable(transportEvidence: []) with
        {
            IsIncomplete = incomplete,
            Assets = [picture],
            CarriesWordDocument = carried
        };
        var source = CreateSource() with
        {
            SourceIdentity = new(IntakeSourceChannel.ManualUpload, $"word-carrier-{shape}")
        };

        var receipt = await CreateSut(new StubReader(readResult), new RecordingStore())
            .ExecuteAsync(source);

        var imageMaterial = !carrier && photographs != 0;
        Assert.Equal(
            carrier,
            receipt.Evidence.Any(item => item.Signal == IntakeEvidenceSignals.RecognizedNonImageDocument));
        Assert.Equal(photographs, InstructionEvidenceImages.Select(receipt.AssetRecords).Count);
        Assert.Equal(
            photographs,
            InstructionEvidenceImages.Select(ImageIntakeLifecycleRules.MailedPhotographCandidates(receipt)).Count);
        Assert.Equal(imageMaterial, ImageIntakeLifecycleRules.IsImageOnlyMaterial(receipt));
        Assert.Equal(imageMaterial, ProcessIntake.BecomesUnidentified(receipt));
    }

    [Fact]
    public async Task ConflictingInstructionSelectionWithPhotographRemainsOnItsOriginalRoute()
    {
        var photograph = new IntakeAssetCandidate(
            "conflicting-instruction.pdf, page 1, image 1",
            "vehicle.jpg",
            "image/jpeg",
            new byte[121_652],
            IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded,
            PageNumber: 1,
            WidthPixels: 547,
            HeightPixels: 650);
        var readResult = Readable(
            content:
            [
                new(
                    IntakeEvidenceSource.PdfContent,
                    "conflicting-instruction.pdf, page 1",
                    "Other provider instruction")
            ]) with { Assets = [photograph] };
        var policies = new IInstructionExtractionPolicy[]
        {
            new QdosInstructionExtractionPolicy(),
            new ProfilePolicy("OTHER", "Other provider instruction")
        };

        var receipt = await CreateSut(
                new StubReader(readResult),
                new RecordingStore(),
                extractionPolicies: policies)
            .ExecuteAsync(CreateSource());

        Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
        Assert.Equal(
            "The instruction profile conflicts with the established principal or another instruction.",
            receipt.DecisionReason);
        Assert.Null(receipt.InstructionDraft);
        Assert.Empty(receipt.Fields);
        Assert.Contains(receipt.Evidence, item =>
            item.Signal == IntakeEvidenceSignals.ConflictingInstructionSelection);
        Assert.True(ImageIntakeLifecycleRules.IsImageOnlyMaterial(receipt));
        Assert.False(ImageIntakeLifecycleRules.IsImageAutomationEligible(receipt));
        Assert.False(ProcessIntake.IsDeferredForAutomation(receipt));
    }

    [Fact]
    public async Task OcrRequirementWithoutConfirmingContentIsPersistedForReview()
    {
        var readResult = Readable(requiresOcr: true);
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(readResult), store);

        var result = await sut.ExecuteAsync(CreateSource());

        var draft = Assert.Single(store.Drafts);
        Assert.Equal(IntakeDecision.OcrRequired, draft.Decision);
        Assert.Equal("ocr_required", draft.FailureCode);
        Assert.NotEmpty(draft.Fields);
        Assert.NotEmpty(draft.MissingFields);
        Assert.Equal(IntakeDecision.OcrRequired, result.Decision);
        Assert.Contains(result.Evidence, item => item.Signal == "additional-scanned-content");
    }

    [Fact]
    public async Task ApplicableQdosContentRemainsCaseCreatedWhenAdditionalPagesRequireOcr()
    {
        var content = new IntakeContentFragment(
            IntakeEvidenceSource.DocumentContent,
            "controlled readable page",
            "ENGINEER NOTIFICATION\nQDOS instruction\nClaimant Name: Review Claimant\nClaim Number: Q-2");
        var sut = CreateSut(
            new StubReader(Readable(requiresOcr: true, content: [content])),
            new RecordingStore());

        var result = await sut.ExecuteAsync(CreateSource());

        Assert.Equal(IntakeDecision.CaseCreated, result.Decision);
        Assert.Equal("QDOS", Assert.IsType<InstructionDraft>(result.InstructionDraft).SuggestedPrincipalCode);
        Assert.Contains(result.Evidence, item => item.Signal == "additional-scanned-content");
    }

    [Fact]
    public async Task MailboxStaffForwardUsesOriginalSenderAndPersistsCompleteRouteDecision()
    {
        var readResult = Readable(
            transportEvidence:
            [
                new(
                    IntakeEvidenceSource.Sender,
                    "staff@collisionengineers.co.uk",
                    IntakeSenderIdentityKind.Transport,
                    "outer message"),
                new(
                    IntakeEvidenceSource.Sender,
                    "instructions@qdosassist.co.uk",
                    IntakeSenderIdentityKind.AttachedOriginal,
                    "attached original")
            ],
            content:
            [
                new(
                    IntakeEvidenceSource.EmailBody,
                    "attached original body",
                    "QDOS instruction\nClaimant Name: Review Claimant\nClaim Number: Q-ROUTE")
            ]);
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(readResult), store);
        var source = CreateSource() with
        {
            FileName = "mailbox-message.eml",
            MediaType = "message/rfc822",
            SourceIdentity = new(IntakeSourceChannel.Mailbox, "mailbox-route-accepted")
        };

        var result = await sut.ExecuteAsync(source);

        Assert.Equal(IntakeDecision.NeedsSorting, result.Decision);
        var route = Assert.IsType<MailRouteEvaluationResult>(result.MailRouteDecision);
        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("staff@collisionengineers.co.uk", Assert.Single(route.TransportIdentities).Address);
        Assert.Equal("instructions@qdosassist.co.uk", Assert.Single(route.OriginalIdentities).Address);
        Assert.Equal("instructions@qdosassist.co.uk", route.EffectiveSender?.Address);
        Assert.NotEmpty(route.Predicates);
        Assert.Same(route, Assert.Single(store.Drafts).MailRouteDecision);
    }

    [Theory]
    [InlineData("qdosassist.co.uk")]
    [InlineData("qdosassists.co.uk")]
    [InlineData("qdoslaw.co.uk")]
    public async Task AcceptedDirectSenderEstablishesQdosWithoutContentMarker(string domain)
    {
        var readResult = Readable(
            transportEvidence:
            [
                new(
                    IntakeEvidenceSource.Sender,
                    $"instructions@{domain}",
                    IntakeSenderIdentityKind.Transport,
                    "outer message")
            ],
            content:
            [
                new(IntakeEvidenceSource.EmailBody, "message body", "Please process the attachment."),
                new(IntakeEvidenceSource.DocumentContent, "attachment", "ENGINEER NOTIFICATION\nClaimant Name: Direct Claimant"),
                new(IntakeEvidenceSource.DocumentContent, "attachment", "Claim Number: DIRECT-1")
            ]);

        var result = await CreateSut(new StubReader(readResult), new RecordingStore())
            .ExecuteAsync(CreateSource());

        Assert.Equal(IntakeDecision.CaseCreated, result.Decision);
        Assert.Equal("QDOS", Assert.IsType<InstructionDraft>(result.InstructionDraft).SuggestedPrincipalCode);
        Assert.DoesNotContain(result.Evidence, item =>
            item.Signal is "qdos-content-marker" or "qdos-transport-marker" or "instruction-structure");
    }

    [Fact]
    public async Task StaffForwardPriorSenderEstablishesQdosWithoutContentMarker()
    {
        var readResult = Readable(
            transportEvidence:
            [
                new(IntakeEvidenceSource.Sender, "staff@collisionengineers.co.uk", IntakeSenderIdentityKind.Transport, "outer message"),
                new(IntakeEvidenceSource.Sender, "prior@qdoslaw.co.uk", IntakeSenderIdentityKind.InlineForwardedOriginal, "prior message")
            ],
            content:
            [
                new(IntakeEvidenceSource.EmailBody, "forward body", "Please process the attached instruction."),
                new(IntakeEvidenceSource.DocumentContent, "attachment one", "ENGINEER NOTIFICATION\nClaimant Name: Forwarded Claimant"),
                new(IntakeEvidenceSource.DocumentContent, "attachment two", "Claim Number: FORWARD-1")
            ]);

        var result = await CreateSut(new StubReader(readResult), new RecordingStore())
            .ExecuteAsync(CreateSource());

        Assert.Equal(IntakeDecision.CaseCreated, result.Decision);
        Assert.Equal("prior@qdoslaw.co.uk", result.MailRouteDecision?.EffectiveSender?.Address);
        Assert.Equal("QDOS", Assert.IsType<InstructionDraft>(result.InstructionDraft).SuggestedPrincipalCode);
    }

    [Theory]
    [InlineData(IntakeSourceChannel.ManualUpload)]
    [InlineData(IntakeSourceChannel.Automation)]
    public async Task ContentOnlyQdosCannotEstablishPrincipalOnNonMailboxChannel(
        IntakeSourceChannel channel)
    {
        var readResult = Readable(
            transportEvidence: [],
            content:
            [
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "untrusted content",
                    "QDOS instruction\nClaimant Name: Content Claimant\nClaim Number: CONTENT-1")
            ]);
        var source = CreateSource() with
        {
            SourceIdentity = new(channel, $"content-only-{channel}")
        };

        var result = await CreateSut(new StubReader(readResult), new RecordingStore())
            .ExecuteAsync(source);

        Assert.Equal(IntakeDecision.NeedsSorting, result.Decision);
        Assert.Null(result.InstructionDraft);
        Assert.Null(result.MailRouteDecision);
    }

    [Fact]
    public async Task ContentOnlyQdosCannotOverrideNonMatchingMailboxSender()
    {
        var readResult = Readable(
            transportEvidence:
            [
                new(IntakeEvidenceSource.Sender, "sender@example.invalid", IntakeSenderIdentityKind.Transport, "outer message")
            ],
            content:
            [
                new(
                    IntakeEvidenceSource.EmailBody,
                    "message body",
                    "QDOS instruction\nClaimant Name: Content Claimant\nClaim Number: CONTENT-2")
            ]);

        var result = await CreateSut(new StubReader(readResult), new RecordingStore())
            .ExecuteAsync(CreateSource());

        Assert.Equal(IntakeDecision.NeedsSorting, result.Decision);
        Assert.Null(result.InstructionDraft);
        Assert.Equal(MailRouteDisposition.NoMatch, result.MailRouteDecision?.Disposition);
    }

    [Fact]
    public async Task ASelectedProfileHandsTheLoadedIntermediariesToTheRoute()
    {
        var loaded = new IntermediaryDomains([("desk@linked-route.example", "OTHER")]);
        var registry = new FixedIntermediaryRegistry(loaded);
        var routePolicy = new RecordingMailRoutePolicy();

        var receipt = await CreateSut(
                new StubReader(RouteRead("route-profile.pdf, page 1", "Recording profile instruction")),
                new RecordingStore(),
                extractionPolicies: [new ProfilePolicy("OTHER", "Recording profile instruction")],
                mailRoutePolicy: routePolicy,
                intermediaryRegistry: registry)
            .ExecuteAsync(CreateSource());

        Assert.Equal(1, registry.Loads);
        Assert.Same(loaded, Assert.Single(routePolicy.Intermediaries));
        Assert.Equal(MailRouteDisposition.NoMatch, receipt.MailRouteDecision?.Disposition);
    }

    [Fact]
    public async Task WithoutASelectedProfileTheIntermediariesAreNotRead()
    {
        var registry = new FixedIntermediaryRegistry(IntermediaryDomains.Empty);
        var routePolicy = new RecordingMailRoutePolicy();

        var receipt = await CreateSut(
                new StubReader(RouteRead("route-body.pdf, page 1", "Please see the attached.")),
                new RecordingStore(),
                extractionPolicies: [new ProfilePolicy("OTHER", "Recording profile instruction")],
                mailRoutePolicy: routePolicy,
                intermediaryRegistry: registry)
            .ExecuteAsync(CreateSource());

        Assert.Equal(0, registry.Loads);
        Assert.Null(Assert.Single(routePolicy.Intermediaries));
        Assert.Equal(MailRouteDisposition.NoMatch, receipt.MailRouteDecision?.Disposition);
    }

    private static IntakeSourceReadResult RouteRead(string label, string text) =>
        Readable(
            transportEvidence:
            [
                new(IntakeEvidenceSource.Sender, "claims@unlinked-route.example", IntakeSenderIdentityKind.Transport, "outer message")
            ],
            content: [new(IntakeEvidenceSource.PdfContent, label, text)]);

    [Fact]
    public async Task ExtractionDraftPrincipalMustMatchAcceptedRoute()
    {
        var store = new RecordingStore();
        var policy = new StubPolicy(new(
            InstructionPolicyApplicability.Applicable,
            [],
            [],
            new("OTHER", null, null, null, null, null, null, null, null, null),
            [],
            "adversarial_policy",
            1));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateSut(new StubReader(Readable()), store, extractionPolicy: policy)
                .ExecuteAsync(CreateSource()));

        Assert.Contains("does not match", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(store.Drafts);
    }

    [Fact]
    public async Task AuditWithSeparateOriginalReportRecordsLiteralOutcomeBeforeAllocation()
    {
        const string instructionLabel = "message, attachment 1: audit-instructions.pdf";
        const string reportLabel = "message, attachment 2: original-report.pdf";
        var automaticEvidence = new RecordingAutomaticAuditEvidence();
        var readResult = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                new(
                    IntakeEvidenceSource.DocumentContent,
                    instructionLabel,
                    "AUDIT REPORT NOTIFICATION\nQDOS instruction\nClaimant Name: Review Claimant\nClaim Number: Q-AUDIT"),
                new(
                    IntakeEvidenceSource.PdfContent,
                    $"{reportLabel}, page 1",
                    "The vehicle is repairable.")
            ],
            [new(IntakeEvidenceSource.Sender, "instructions@qdosassist.co.uk", IntakeSenderIdentityKind.Transport, "outer message")],
            [],
            false,
            Assets:
            [
                new(instructionLabel, "audit-instructions.pdf", "application/pdf", new byte[] { 1 }, IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment),
                new(reportLabel, "original-report.pdf", "application/pdf", new byte[] { 2 }, IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment)
            ]);
        var store = new RecordingStore();
        var sut = CreateSut(
            new StubReader(readResult),
            store,
            automaticStandaloneAuditEvidence: automaticEvidence);

        var source = CreateSource() with
        {
            FileName = "audit.eml",
            MediaType = "message/rfc822",
            SourceIdentity = new(IntakeSourceChannel.Mailbox, "audit-with-original-report")
        };
        var result = await sut.ExecuteAsync(source);

        Assert.Equal(IntakeDecision.CaseCreated, result.Decision);
        var recorded = Assert.Single(automaticEvidence.Requests);
        Assert.Equal(AuditAssessment.Repairable, recorded.Assessment);
        Assert.Equal(Assert.Single(Assert.Single(store.Drafts).Assets!, asset => asset.SourceLabel == reportLabel).Id, recorded.OriginalReportAssetId);
        // Recording the evidence moved the stored receipt on a version; the receipt returned is at it.
        Assert.Equal(recorded.ExpectedIntakeVersion + 1, result.Version);

        // A transient evidence-store failure after receipt persistence is
        // retried from the existing durable receipt, without rereading email.
        store.ExistingRecord = result;
        var replay = await sut.ExecuteAsync(source);
        Assert.True(replay.IsDuplicate);
        Assert.Equal(2, automaticEvidence.Requests.Count);
    }

    [Fact]
    public async Task AuditWithoutOriginalReportStillCreatesACaseDestination()
    {
        const string instructionLabel = "message, attachment 1: audit-instructions.pdf";
        var automaticEvidence = new RecordingAutomaticAuditEvidence();
        var readResult = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                new(
                    IntakeEvidenceSource.DocumentContent,
                    instructionLabel,
                    "AUDIT REPORT NOTIFICATION\nQDOS instruction\nClaimant Name: Review Claimant\nClaim Number: Q-AUDIT")
            ],
            [new(IntakeEvidenceSource.Sender, "instructions@qdosassist.co.uk", IntakeSenderIdentityKind.Transport, "outer message")],
            [],
            false,
            Assets:
            [
                new(instructionLabel, "audit-instructions.pdf", "application/pdf", new byte[] { 1 }, IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment)
            ]);
        var store = new RecordingStore();
        var sut = CreateSut(
            new StubReader(readResult),
            store,
            automaticStandaloneAuditEvidence: automaticEvidence);

        var result = await sut.ExecuteAsync(CreateSource() with
        {
            FileName = "audit.eml",
            MediaType = "message/rfc822",
            SourceIdentity = new(IntakeSourceChannel.Mailbox, "audit-without-original-report")
        });

        Assert.Equal(IntakeDecision.CaseCreated, result.Decision);
        Assert.Equal(CaseType.Audit, result.MailClassificationDecision!.CaseType);
        Assert.Null(result.MailClassificationDecision.StandaloneAuditReport);
        Assert.Empty(automaticEvidence.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrincipalApiAuditRecordsItsDeclaredVerdictOnlyWithARetainedReport(bool withReport)
    {
        // The report file is optional (operator, 2026-09-28). Without it the
        // Audit is still processed, on first run and on replay, and records no
        // evidence: the Case keeps Original report missing until it arrives.
        var automaticEvidence = new RecordingAutomaticAuditEvidence();
        var readResult = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [],
            [],
            [],
            false,
            Assets: withReport
                ?
                [
                    new(
                        PrincipalInstructionPolicy.OriginalReportSourceLabel,
                        "original-report.pdf",
                        "application/pdf",
                        new byte[] { 2 },
                        IntakeAssetKind.Attachment,
                        IntakeAssetDisposition.Attachment)
                ]
                : []);
        var identity = new IntakeSourceIdentity(IntakeSourceChannel.PrincipalApi, "principal-audit");
        var store = new RecordingStore();
        var sut = CreateSut(
            new StubReader(readResult),
            store,
            automaticStandaloneAuditEvidence: automaticEvidence,
            principalSubmissionBindings: new SinglePrincipalBinding(identity, new(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "QDOS",
                new PrincipalInstruction(
                    CaseType.Audit,
                    AuditAssessment.Repairable,
                    new InstructionDraft(
                        SuggestedPrincipalCode: null,
                        ClaimantName: "Review Claimant",
                        ClaimNumber: "Q-AUDIT",
                        VehicleRegistration: "AB12CDE",
                        VehicleMake: null,
                        VehicleModel: null,
                        VehicleMileage: null,
                        AccidentCircumstances: null,
                        DateOfIncident: null,
                        InspectionAddress: null)))));
        var source = CreateSource() with
        {
            FileName = PrincipalInstructionPolicy.SourceFileName,
            MediaType = PrincipalInstructionPolicy.SourceMediaType,
            SourceIdentity = identity
        };

        var result = await sut.ExecuteAsync(source);
        store.ExistingRecord = result;
        var replay = await sut.ExecuteAsync(source);

        Assert.Equal(IntakeDecision.CaseCreated, result.Decision);
        Assert.True(replay.IsDuplicate);
        if (withReport)
        {
            Assert.Equal(2, automaticEvidence.Requests.Count);
            Assert.All(automaticEvidence.Requests, request =>
                Assert.Equal(AuditAssessment.Repairable, request.Assessment));
        }
        else
        {
            Assert.Empty(automaticEvidence.Requests);
        }
    }

    /// <summary>
    /// R1361: a submission is accepted or rejected, never left for sorting. A
    /// Principal API source no retained submission is bound to fails as an
    /// unreadable retained submission does, with the reason it was refused.
    /// </summary>
    [Fact]
    public async Task APrincipalApiSourceWithNoRetainedSubmissionIsATechnicalFailure()
    {
        var store = new RecordingStore();
        var sut = CreateSut(
            new StubReader(Readable()),
            store,
            principalSubmissionBindings: new SinglePrincipalBinding(
                new IntakeSourceIdentity(IntakeSourceChannel.PrincipalApi, "another-submission"),
                new(Guid.NewGuid(), Guid.NewGuid(), "QDOS", new PrincipalInstruction(
                    CaseType.Inspection,
                    null,
                    new InstructionDraft(null, null, null, "AB12CDE", null, null, null, null, null, null)))));
        var source = CreateSource() with
        {
            FileName = PrincipalInstructionPolicy.SourceFileName,
            MediaType = PrincipalInstructionPolicy.SourceMediaType,
            SourceIdentity = new IntakeSourceIdentity(IntakeSourceChannel.PrincipalApi, "unbound-submission")
        };

        var result = await sut.ExecuteAsync(source);

        var draft = Assert.Single(store.Drafts);
        Assert.Equal(IntakeDecision.TechnicalFailure, draft.Decision);
        Assert.Equal("The submission this source belongs to was not found.", draft.DecisionReason);
        Assert.Equal("principal_submission_unreadable", draft.FailureCode);
        Assert.Equal("The submission this source belongs to was not found.", draft.FailureReason);
        Assert.Null(draft.InstructionDraft);
        Assert.Equal(IntakeDecision.TechnicalFailure, result.Decision);
        Assert.Equal("principal_submission_unreadable", result.FailureCode);
    }

    private sealed class SinglePrincipalBinding(
        IntakeSourceIdentity identity,
        PrincipalSubmissionBinding binding) : IPrincipalSubmissionBindings
    {
        public Task<PrincipalSubmissionBinding?> FindAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken) =>
            Task.FromResult<PrincipalSubmissionBinding?>(sourceIdentity == identity ? binding : null);
    }

    [Fact]
    public async Task AmbiguousCaseMatchForcesNeedsSortingOnAnOtherwiseCaseCreatedMessage()
    {
        var caseA = Guid.NewGuid();
        var caseB = Guid.NewGuid();
        var readResult = Readable(
            transportEvidence:
            [
                new(
                    IntakeEvidenceSource.Sender,
                    "instructions@qdosassist.co.uk",
                    IntakeSenderIdentityKind.Transport,
                    "outer message")
            ],
            content:
            [
                new(
                    IntakeEvidenceSource.EmailBody,
                    "message body",
                    "QDOS instruction\nClaimant Name: Review Claimant\nClaim Number: 12345/1")
            ]);
        var store = new RecordingStore();
        var evaluator = new EvaluateIntakeCaseMatch(
            [new FixedKeysMatchPolicy(new("12345/1", "AB12CDE", null, null, null))],
            new FixedCandidatesQueries(
            [
                new(caseA, "QDOS", "12345/1", null, null, null, null,
                    Pegasus.Core.Workflow.CaseLifecycleState.Review, null),
                new(caseB, "QDOS", null, "AB12CDE", null, null, null,
                    Pegasus.Core.Workflow.CaseLifecycleState.Review, null)
            ]));
        var sut = CreateSut(new StubReader(readResult), store, caseMatchEvaluator: evaluator);
        var source = CreateSource() with
        {
            FileName = "ambiguous-match.eml",
            MediaType = "message/rfc822",
            SourceIdentity = new(IntakeSourceChannel.Mailbox, "mailbox-ambiguous-match")
        };

        var result = await sut.ExecuteAsync(source);

        Assert.Equal(IntakeDecision.NeedsSorting, result.Decision);
        var match = Assert.IsType<CaseMatchEvaluationResult>(result.CaseMatchDecision);
        Assert.Equal(CaseMatchOutcome.Ambiguous, match.Outcome);
        Assert.Null(match.MatchedCaseId);
        Assert.Equal(2, match.Candidates.Count);
        Assert.Contains("Competing candidate cases", result.DecisionReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AmbiguousCaseMatchOnAnEmailRegistersNoUnidentifiedButKeepsItsConflictingReason()
    {
        // An e-mail no longer becomes an Unidentified item (operator, 13
        // October 2026): it waits in the Inbox's No Case Found scope. The
        // reason mapping still serves image material: competing candidate
        // cases is a specific, evidenced reason; it must not collapse into the
        // generic NoUsableIdentification fallback.
        var caseA = Guid.NewGuid();
        var caseB = Guid.NewGuid();
        var readResult = Readable(
            transportEvidence:
            [
                new(
                    IntakeEvidenceSource.Sender,
                    "instructions@qdosassist.co.uk",
                    IntakeSenderIdentityKind.Transport,
                    "outer message")
            ],
            content:
            [
                new(
                    IntakeEvidenceSource.EmailBody,
                    "message body",
                    "QDOS instruction\nClaimant Name: Review Claimant\nClaim Number: 12345/1")
            ]);
        var store = new RecordingStore();
        var evaluator = new EvaluateIntakeCaseMatch(
            [new FixedKeysMatchPolicy(new("12345/1", "AB12CDE", null, null, null))],
            new FixedCandidatesQueries(
            [
                new(caseA, "QDOS", "12345/1", null, null, null, null,
                    Pegasus.Core.Workflow.CaseLifecycleState.Review, null),
                new(caseB, "QDOS", null, "AB12CDE", null, null, null,
                    Pegasus.Core.Workflow.CaseLifecycleState.Review, null)
            ]));
        var registerUnidentified = new RecordingRegisterUnidentified();
        var sut = CreateSut(
            new StubReader(readResult),
            store,
            caseMatchEvaluator: evaluator,
            registerUnidentified: registerUnidentified);
        var source = CreateSource() with
        {
            FileName = "ambiguous-match.eml",
            MediaType = "message/rfc822",
            SourceIdentity = new(IntakeSourceChannel.Mailbox, "mailbox-ambiguous-match-2")
        };

        var result = await sut.ExecuteAsync(source);

        Assert.Equal(IntakeDecision.NeedsSorting, result.Decision);
        Assert.Empty(registerUnidentified.Requests);
        var receipt = RecordingStore.RecordFrom(Assert.Single(store.Drafts));
        Assert.False(ProcessIntake.IsUnidentifiedEligible(receipt));
        Assert.Equal(
            UnidentifiedReasonCode.ConflictingIdentification,
            ProcessIntake.BuildUnidentifiedRegistrationRequest(receipt).ReasonCode);
    }

    [Fact]
    public async Task ClassificationIsRecordedOnlyAndNeverChangesTheIntakeDecision()
    {
        // The same message processed with and without the classification
        // policy must land on the identical decision: a classification is a
        // recorded observation, not a general queue or destination change.
        //
        // Triage is pre-case work by definition and has its own test below.
        // This one is driven by an automatic reply, which the policy reads
        // (its predicate is recorded) without giving it a category, and which
        // changes nothing.
        IntakeSourceReadResult ReadResult() => Readable(
            transportEvidence:
            [
                new(
                    IntakeEvidenceSource.Sender,
                    "instructions@qdosassist.co.uk",
                    IntakeSenderIdentityKind.Transport,
                    "outer message"),
                new(
                    IntakeEvidenceSource.Subject,
                    "Automatic reply: your message",
                    IntakeSenderIdentityKind.Transport,
                    "outer message")
            ],
            content:
            [
                new(
                    IntakeEvidenceSource.EmailBody,
                    "message body",
                    "I am out of the office until Monday.")
            ]);
        IntakeSource Source(string key) => CreateSource() with
        {
            FileName = "classification-separation.eml",
            MediaType = "message/rfc822",
            SourceIdentity = new(IntakeSourceChannel.Mailbox, key)
        };

        var classifiedStore = new RecordingStore();
        var classified = await CreateSut(new StubReader(ReadResult()), classifiedStore)
            .ExecuteAsync(Source("classification-separation-on"));
        var unclassifiedStore = new RecordingStore();
        var unclassified = await CreateSut(
                new StubReader(ReadResult()),
                unclassifiedStore,
                classificationPolicies: [])
            .ExecuteAsync(Source("classification-separation-off"));

        var recorded = Assert.IsType<MailClassificationResult>(classified.MailClassificationDecision);
        Assert.Equal(PrincipalMailClassificationPolicy.Key, recorded.PolicyKey);
        Assert.Contains(recorded.Predicates, predicate => predicate.Key == "subject.automatic-reply" && predicate.Matched);
        Assert.Equal(MailClassificationOutcome.Unclassified, recorded.Outcome);
        Assert.NotEqual(PrincipalMailClassificationPolicy.Key, unclassified.MailClassificationDecision?.PolicyKey);
        Assert.Equal(unclassified.Decision, classified.Decision);
        Assert.Equal(unclassified.DecisionReason, classified.DecisionReason);
    }

    [Fact]
    public async Task ATriageRequestIsNeverACaseAndCarriesOneAcceptedTriageMatch()
    {
        // The operator's rule: a Triage request is pre-case work. Left as
        // CaseCreated it went to automatic allocation, which failed closed for
        // want of a case type it correctly does not carry, and the message
        // ended in no queue at all.
        var receipt = await CreateSut(
                new StubReader(Readable(
                    content:
                    [
                        new(
                            IntakeEvidenceSource.EmailBody,
                            "message body",
                            "Registration:  VN64WNG\nTriage Only Request\nPlease find attached our client's images.")
                    ])),
                new RecordingStore())
            .ExecuteAsync(CreateSource() with
            {
                FileName = "triage-request.eml",
                MediaType = "message/rfc822",
                SourceIdentity = new(IntakeSourceChannel.Mailbox, "triage-request-not-a-case")
            });

        Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
        Assert.Equal("A Triage request is pre-case work; no case is created from it.", receipt.DecisionReason);

        var match = Assert.Single(
            receipt.Evidence,
            item => item.Finding == IntakeEvidenceFinding.AcceptedTriageMatch);
        Assert.Equal(IntakeEvidenceStrength.Strong, match.Strength);
        Assert.Equal(PrincipalMailClassificationPolicy.Key, match.MatcherKey);
        Assert.Equal(PrincipalMailClassificationPolicy.Version, match.MatcherVersion);
        Assert.Contains("body.triage-only-request", match.Detail);

        // The registration survives: it is what decides the operator's branch.
        Assert.Equal("VN64WNG", Assert.IsType<InstructionDraft>(receipt.InstructionDraft).VehicleRegistration);
    }

    [Fact]
    public async Task ATriageRequestIsNotRegisteredUnidentifiedByProcessingItself()
    {
        // Triage creation runs after this hook, so registering here would give
        // every Triage request an Unidentified item it is about to stop
        // deserving. The queued caller registers the ones that open no Triage.
        var registerUnidentified = new RecordingRegisterUnidentified();
        var receipt = await CreateSut(
                new StubReader(Readable(
                    content:
                    [
                        new(
                            IntakeEvidenceSource.EmailBody,
                            "message body",
                            "Triage Only Request\nPlease find attached our client's images.")
                    ])),
                new RecordingStore(),
                registerUnidentified: registerUnidentified)
            .ExecuteAsync(CreateSource() with
            {
                FileName = "triage-request-deferred.eml",
                MediaType = "message/rfc822",
                SourceIdentity = new(IntakeSourceChannel.Mailbox, "triage-request-deferred")
            });

        Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
        Assert.False(ProcessIntake.IsUnidentifiedEligible(receipt));
        Assert.Empty(registerUnidentified.Requests);
    }

    [Fact]
    public async Task AMessageCarryingTwoCategoryTellsIsUnclassifiedAndIsNoTriageMatch()
    {
        // Competing tells are not a Triage request: the message is one no policy
        // may resolve, and it must reach staff rather than open pre-case work.
        var receipt = await CreateSut(
                new StubReader(Readable(
                    content:
                    [
                        new(
                            IntakeEvidenceSource.EmailBody,
                            "message body",
                            "Triage Only Request"),
                        new(
                            IntakeEvidenceSource.DocumentContent,
                            "instruction attachment",
                            "AUDIT REPORT NOTIFICATION")
                    ])),
                new RecordingStore())
            .ExecuteAsync(CreateSource() with
            {
                FileName = "ambiguous.eml",
                MediaType = "message/rfc822",
                SourceIdentity = new(IntakeSourceChannel.Mailbox, "triage-ambiguous")
            });

        var classification = Assert.IsType<MailClassificationResult>(receipt.MailClassificationDecision);
        Assert.Equal(MailClassificationOutcome.Unclassified, classification.Outcome);
        Assert.Contains("triage-request", classification.Reason, StringComparison.Ordinal);
        Assert.Contains("new-instruction", classification.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(
            receipt.Evidence,
            item => item.Finding == IntakeEvidenceFinding.AcceptedTriageMatch);
    }

    [Fact]
    public async Task CompetingClassificationIsRecordedOnlyAndNeverChangesTheIntakeDecision()
    {
        IntakeSourceReadResult ReadResult() => Readable(
            transportEvidence:
            [
                new(
                    IntakeEvidenceSource.Sender,
                    "instructions@qdosassist.co.uk",
                    IntakeSenderIdentityKind.Transport,
                    "outer message")
            ],
            content:
            [
                new(
                    IntakeEvidenceSource.EmailBody,
                    "message body",
                    "Triage Only Request. Please provide an initial assessment."),
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "attached letter",
                    "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1")
            ]);
        IntakeSource Source(string key) => CreateSource() with
        {
            FileName = "classification-ambiguity-separation.eml",
            MediaType = "message/rfc822",
            SourceIdentity = new(IntakeSourceChannel.Mailbox, key)
        };

        var ambiguousStore = new RecordingStore();
        var ambiguous = await CreateSut(new StubReader(ReadResult()), ambiguousStore)
            .ExecuteAsync(Source("classification-ambiguity-on"));
        var withoutStore = new RecordingStore();
        var without = await CreateSut(
                new StubReader(ReadResult()),
                withoutStore,
                classificationPolicies: [])
            .ExecuteAsync(Source("classification-ambiguity-off"));

        var recorded = Assert.IsType<MailClassificationResult>(ambiguous.MailClassificationDecision);
        Assert.Equal(MailClassificationOutcome.Unclassified, recorded.Outcome);
        Assert.Equal(MailClassificationOutcome.Unclassified, without.MailClassificationDecision?.Outcome);
        Assert.Equal(without.Decision, ambiguous.Decision);
        Assert.Equal(without.DecisionReason, ambiguous.DecisionReason);
    }

    private sealed class FixedKeysMatchPolicy(CaseMatchKeys keys) : IPrincipalCaseMatchPolicy
    {
        public string PrincipalCode => "QDOS";
        public string PolicyKey => "qdos_case_match";
        public int PolicyVersion => 1;
        public CaseMatchKeys ExtractMatchKeys(IntakeSourceReadResult readResult) => keys;
        public CaseMatchIndexKeys DeriveIndexKeys(CaseMatchSourceData caseData) =>
            new(null, null, null, null, null);
    }

    private sealed class FixedCandidatesQueries(IReadOnlyList<CaseMatchCandidate> candidates)
        : ICaseMatchCandidateQueries
    {
        public Task<IReadOnlyList<CaseMatchCandidate>> FindByAnyKeyAsync(
            string principalCode,
            CaseMatchKeys keys,
            CancellationToken cancellationToken) =>
            Task.FromResult(candidates);

        public Task<CaseMatchCandidate?> FindByCaseIdAsync(
            Guid caseId,
            CancellationToken cancellationToken) =>
            Task.FromResult(candidates.FirstOrDefault(item => item.CaseId == caseId));
    }

    [Fact]
    public async Task MailboxStaffForwardWithAmbiguousOriginalsFailsBeforeInstructionExtraction()
    {
        var readResult = Readable(
            transportEvidence:
            [
                new(
                    IntakeEvidenceSource.Sender,
                    "staff@collisionengineers.co.uk",
                    IntakeSenderIdentityKind.Transport,
                    "outer message"),
                new(
                    IntakeEvidenceSource.Sender,
                    "first@qdosassist.co.uk",
                    IntakeSenderIdentityKind.AttachedOriginal,
                    "attached original one"),
                new(
                    IntakeEvidenceSource.Sender,
                    "second@qdosassist.co.uk",
                    IntakeSenderIdentityKind.AttachedOriginal,
                    "attached original two")
            ],
            content:
            [
                new(
                    IntakeEvidenceSource.EmailBody,
                    "attached original body",
                    "QDOS instruction\nClaimant Name: Review Claimant\nClaim Number: Q-AMBIGUOUS")
            ]);
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(readResult), store);
        var source = CreateSource() with
        {
            FileName = "ambiguous-mailbox-message.eml",
            MediaType = "message/rfc822",
            SourceIdentity = new(IntakeSourceChannel.Mailbox, "mailbox-route-ambiguous")
        };

        var result = await sut.ExecuteAsync(source);

        Assert.Equal(IntakeDecision.NeedsSorting, result.Decision);
        Assert.Null(result.InstructionDraft);
        var route = Assert.IsType<MailRouteEvaluationResult>(result.MailRouteDecision);
        Assert.Equal(MailRouteDisposition.NeedsSorting, route.Disposition);
        Assert.Null(route.SelectedRoute);
        Assert.Equal(2, route.OriginalIdentities.Count);
        var draft = Assert.Single(store.Drafts);
        Assert.Null(draft.ExtractionPolicyKey);
        Assert.Same(route, draft.MailRouteDecision);
    }

    [Fact]
    public async Task ApplicablePolicyResultWithoutDraftFailsBeforePersistence()
    {
        var store = new RecordingStore();
        var policy = new StubPolicy(new(
            InstructionPolicyApplicability.Applicable,
            [],
            [new("Claimant name", "Review Claimant", [], false, false)],
            null,
            ["Claim number"],
            "adversarial_policy",
            1));
        var sut = CreateSut(new StubReader(Readable()), store, extractionPolicy: policy);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.ExecuteAsync(CreateSource()));

        Assert.Contains("Applicable", error.Message, StringComparison.Ordinal);
        Assert.Contains("draft", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(store.Drafts);
    }

    [Theory]
    [InlineData(InstructionPolicyApplicability.NotApplicable)]
    [InlineData(InstructionPolicyApplicability.Indeterminate)]
    public async Task NonApplicablePolicyResultWithDraftFailsBeforePersistence(
        InstructionPolicyApplicability applicability)
    {
        var store = new RecordingStore();
        var policy = new StubPolicy(new(
            applicability,
            [],
            [new("Claimant name", "Review Claimant", [], false, false)],
            new("SHOULD_NOT_PERSIST", null, null, null, null, null, null, null, null, null),
            ["Claim number"],
            "adversarial_policy",
            1));
        var sut = CreateSut(new StubReader(Readable()), store, extractionPolicy: policy);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.ExecuteAsync(CreateSource()));

        Assert.Contains(applicability.ToString(), error.Message, StringComparison.Ordinal);
        Assert.Contains("draft", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(store.Drafts);
    }

    [Fact]
    public async Task WeakTransportMarkerAloneDoesNotConfirmInstructionContent()
    {
        var readResult = Readable(
            transportEvidence: [new(IntakeEvidenceSource.FileName, "QDOS-upload.pdf")]);
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(readResult), store);

        var result = await sut.ExecuteAsync(CreateSource());

        var draft = Assert.Single(store.Drafts);
        Assert.Equal(IntakeDecision.NeedsSorting, draft.Decision);
        Assert.Empty(draft.Evidence);
        Assert.Equal(IntakeDecision.NeedsSorting, result.Decision);
    }

    [Fact]
    public async Task PersistenceDraftUsesSafeBasenameHashClockActorAndSourceIdentity()
    {
        byte[] content = [0x10, 0x20, 0x30, 0x40];
        var source = new IntakeSource(
            Path.Combine("untrusted", "nested", "selected.pdf"),
            "application/pdf",
            content,
            ReceivedAtUtc,
            "operator-123",
            new(IntakeSourceChannel.ManualUpload, "11111111111111111111111111111111"));
        var reader = new StubReader(Readable());
        var store = new RecordingStore();
        var sut = CreateSut(reader, store);

        await sut.ExecuteAsync(source);

        Assert.Equal("selected.pdf", Assert.Single(reader.Sources).FileName);
        var draft = Assert.Single(store.Drafts);
        Assert.Equal("selected.pdf", draft.SourceFileName);
        Assert.Equal("application/pdf", draft.MediaType);
        Assert.Equal(content.Length, draft.SourceLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(content)), draft.SourceHash);
        Assert.Equal(ReceivedAtUtc, draft.ReceivedAtUtc);
        Assert.Equal(ProcessedAtUtc, draft.ProcessedAtUtc);
        Assert.Equal("operator-123", draft.Actor);
        Assert.Equal(source.SourceIdentity, draft.SourceIdentity);
    }

    [Fact]
    public async Task ConfirmedContentCreatesTypedReviewDraftWithoutCaseSemantics()
    {
        var content = new IntakeContentFragment(
            IntakeEvidenceSource.DocumentContent,
            "controlled protocol fixture",
            """
            ENGINEER NOTIFICATION
            QDOS instruction
            Claimant Name: Review Claimant
            Claim Number: PROTOCOL-001
            Vehicle Registration: AB12 CDE
            Vehicle Make: Example Make
            Vehicle Model: Example Model
            Vehicle Mileage: 12,345 miles
            Accident Circumstances: Controlled fixture circumstances
            Date of Incident: 04/03/2031
            Instruction Date: 05/03/2031
            Inspection Address: Image Based Assessment
            """);
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(Readable(content: [content])), store);

        var result = await sut.ExecuteAsync(CreateSource());

        var draft = Assert.Single(store.Drafts);
        var typed = Assert.IsType<InstructionDraft>(draft.InstructionDraft);
        Assert.Equal(IntakeDecision.CaseCreated, result.Decision);
        Assert.Equal("QDOS", typed.SuggestedPrincipalCode);
        Assert.Equal("Review Claimant", typed.ClaimantName);
        Assert.Equal("PROTOCOL-001", typed.ClaimNumber);
        Assert.Equal("AB12CDE", typed.VehicleRegistration);
        Assert.Equal("Example Make", typed.VehicleMake);
        Assert.Equal("Example Model", typed.VehicleModel);
        Assert.Equal(12345L, typed.VehicleMileage);
        Assert.Equal("Controlled fixture circumstances", typed.AccidentCircumstances);
        Assert.Equal(new DateOnly(2031, 3, 4), typed.DateOfIncident);
        Assert.DoesNotContain(draft.Fields, field => field.Name == "Instruction date");
        Assert.Equal("Image Based Assessment", typed.InspectionAddress);
        Assert.Equal(
            "AB12 CDE",
            Assert.Single(draft.Fields, field => field.Name == "Vehicle registration").SuggestedValue);
        Assert.Equal(
            "12,345 miles",
            Assert.Single(draft.Fields, field => field.Name == "Vehicle mileage").SuggestedValue);
        Assert.Equal(
            "04/03/2031",
            Assert.Single(draft.Fields, field => field.Name == "Date of incident").SuggestedValue);
    }

    [Fact]
    public async Task ACompanionEngineerReportSuppliesTheDraftMileage()
    {
        // The selector picks the letter alone: the QDOS signature treats an
        // "Exclusive Vehicle Assessors" report as a negative signal, and
        // narrowing the policy's input to the selected document alone meant
        // every report-sourced mileage was silently lost. The submission's
        // other documents travel alongside as companion content.
        var letter = new IntakeContentFragment(
            IntakeEvidenceSource.PdfContent,
            "attachment 6: 42255_1_LtrtoAuditEngin.pdf, page 1",
            """
            QDOS instruction
            Our Client’s Vehicle: AUDI
            Registration: LF62GOC
            Claimant Name: Review Claimant
            Claim Number: COMPANION-1
            """);
        var report = new IntakeContentFragment(
            IntakeEvidenceSource.PdfContent,
            "attachment 7: ExclusiveVehicleAssessors.pdf, page 1",
            """
            Exclusive Vehicle Assessors
            REPAIRABLE REPORT
            Vehicle: AUDI NOT RECORDED Colour: Black Speedo: 50921 Miles
            Reg No: LF62GOC Registered: Feb 2026 Type: 5 Door Hatchback Trans:
            """);
        var sut = CreateSut(
            new StubReader(Readable(content: [letter, report])),
            new RecordingStore());

        var result = await sut.ExecuteAsync(CreateSource());

        var typed = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal(50_921L, typed.VehicleMileage);
        Assert.Equal("LF62GOC", typed.VehicleRegistration);
    }

    [Theory]
    [InlineData("Claim Number | PROTOCOL-BLANK-001")]
    [InlineData("Claim Number PROTOCOL-BLANK-001")]
    public async Task BlankFieldDoesNotConsumeTheNextFieldLabel(string claimNumberLine)
    {
        var content = new IntakeContentFragment(
            IntakeEvidenceSource.DocumentContent,
            "controlled blank-field fixture",
            $$"""
            ENGINEER NOTIFICATION
            QDOS instruction
            Claimant Name:
            {{claimNumberLine}}
            Vehicle Registration: AB12 CDE
            """);
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(Readable(content: [content])), store);

        var result = await sut.ExecuteAsync(CreateSource());

        Assert.Equal(IntakeDecision.CaseCreated, result.Decision);
        Assert.Contains("Claimant name", result.MissingFields);
        var claimantName = Assert.Single(result.Fields, field => field.Name == "Claimant name");
        Assert.Null(claimantName.SuggestedValue);
        Assert.Empty(claimantName.Candidates);
        Assert.False(claimantName.HasConflict);
        Assert.Null(Assert.IsType<InstructionDraft>(result.InstructionDraft).ClaimantName);
        Assert.Equal(
            "PROTOCOL-BLANK-001",
            Assert.Single(result.Fields, field => field.Name == "Claim number").SuggestedValue);
    }

    [Fact]
    public async Task FieldValueMayRemainOnTheNextLine()
    {
        var content = new IntakeContentFragment(
            IntakeEvidenceSource.DocumentContent,
            "controlled next-line fixture",
            """
            QDOS instruction
            Claimant Name:
            Review Claimant
            Claim Number: PROTOCOL-NEXT-LINE-001
            Vehicle Registration: AB12 CDE
            """);
        var sut = CreateSut(new StubReader(Readable(content: [content])), new RecordingStore());

        var result = await sut.ExecuteAsync(CreateSource());

        Assert.Equal("Review Claimant", Assert.IsType<InstructionDraft>(result.InstructionDraft).ClaimantName);
        Assert.DoesNotContain("Claimant name", result.MissingFields);
    }

    [Fact]
    public async Task InvalidAndConflictingTypedValuesRetainCandidatesWithNullTypedValues()
    {
        var content = new IntakeContentFragment(
            IntakeEvidenceSource.EmailBody,
            "controlled email body",
            """
            QDOS instruction
            Claim Number: PROTOCOL-INVALID
            Vehicle Registration: AB12 CDE
            Vehicle Mileage: unknown pending review
            Date of Incident: 04/03/2031
            Date of Incident: 05/03/2031
            """);
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(Readable(content: [content])), store);

        var result = await sut.ExecuteAsync(CreateSource());

        var typed = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Null(typed.VehicleMileage);
        Assert.Null(typed.DateOfIncident);
        var mileage = Assert.Single(result.Fields, field => field.Name == "Vehicle mileage");
        Assert.Equal("unknown pending review", mileage.SuggestedValue);
        Assert.Single(mileage.Candidates);
        Assert.Equal("controlled email body", mileage.Candidates[0].SourceLabel);
        var incidentDate = Assert.Single(result.Fields, field => field.Name == "Date of incident");
        Assert.True(incidentDate.HasConflict);
        Assert.Null(incidentDate.SuggestedValue);
        Assert.Equal(2, incidentDate.Candidates.Count);
    }

    [Fact]
    public async Task OverlongStringsAndInvalidRegistrationRemainFullCandidatesButTypedValuesAreNull()
    {
        var claimant = new string('C', 301);
        var claimNumber = new string('N', 101);
        var make = new string('K', 101);
        var model = new string('M', 101);
        var circumstances = new string('A', 2001);
        var address = new string('I', 1001);
        const string registration = "INVALID!* REGISTRATION";
        var content = new IntakeContentFragment(
            IntakeEvidenceSource.DocumentContent,
            "controlled overlong document",
            $"""
            QDOS instruction
            Claimant Name: {claimant}
            Claim Number: {claimNumber}
            Vehicle Registration: {registration}
            Vehicle Make: {make}
            Vehicle Model: {model}
            Accident Circumstances: {circumstances}
            Inspection Address: {address}
            """);
        var store = new RecordingStore();
        var sut = CreateSut(new StubReader(Readable(content: [content])), store);

        var result = await sut.ExecuteAsync(CreateSource());

        var typed = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Null(typed.ClaimantName);
        Assert.Null(typed.ClaimNumber);
        Assert.Null(typed.VehicleRegistration);
        Assert.Null(typed.VehicleMake);
        Assert.Null(typed.VehicleModel);
        Assert.Null(typed.AccidentCircumstances);
        Assert.Null(typed.InspectionAddress);
        foreach (var (fieldName, expectedValue) in new[]
                 {
                     ("Claimant name", claimant),
                     ("Claim number", claimNumber),
                     ("Vehicle registration", registration),
                     ("Vehicle make", make),
                     ("Vehicle model", model),
                     ("Accident circumstances", circumstances),
                     ("Inspection address", address)
                 })
        {
            var field = Assert.Single(result.Fields, item => item.Name == fieldName);
            Assert.Equal(expectedValue, field.SuggestedValue);
            var candidate = Assert.Single(field.Candidates);
            Assert.Equal(expectedValue, candidate.Value);
            Assert.Equal(IntakeEvidenceSource.DocumentContent, candidate.Source);
            Assert.Equal("controlled overlong document", candidate.SourceLabel);
        }
    }

    [Fact]
    public async Task AReportAttachmentIsRecordedUnderItsOwnAssetKeyAndTheMailIsNotReadAsAReport()
    {
        // One mail: a body, and a Connexus report as its attachment.
        var report = new byte[] { 0x25, 0x50, 0x44, 0x46 };
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.EmailBody, "uploaded mail.eml, message body", "Please find the report attached."),
                new(
                    IntakeEvidenceSource.PdfContent,
                    "uploaded mail.eml, attachment 1: connexus.pdf, page 1",
                    """
                    Mr D Roberton                                        Date:  09/03/2026
                    29 Waterton Avenue
                    Gravesend                                            Our Ref:  00077570/PK
                    DA12 2PY                                             Your Ref: EHR97818

                                   Engineer Repairable Report - Amended Report

                    Dear Sirs,

                       Reg No: LD71JHJ      Registered: Sep 2021    Type: 5 Door Hatchback

                         Vehicle Value: £9,267.00      Repair Cost: £6,143.90 inc VAT     Roadworthy: No

                    Phil Kendrick AQP CAE AMIMI
                    Connexus Vehicle Assessors
                    """,
                    IntakeSourceLocator.ForPage(1))
            ],
            [],
            [],
            RequiresOcr: false,
            Assets:
            [
                new(
                    "uploaded mail.eml, attachment 1: connexus.pdf",
                    "connexus.pdf",
                    "application/pdf",
                    report,
                    IntakeAssetKind.Attachment,
                    IntakeAssetDisposition.Attachment)
            ],
            ReaderKey: "mimekit_pdfpig_openxml",
            ReaderVersion: "r");
        var store = new RecordingStore();
        var analyses = new RecordingAnalysisStore();
        var sut = CreateSut(
            new StubReader(read),
            store,
            recordThirdPartyReportReading: new RecordThirdPartyReportReading(analyses, new FixedTimeProvider(ProcessedAtUtc)));
        var source = CreateSource() with { FileName = "mail.eml", MediaType = "message/rfc822" };

        var receipt = await sut.ExecuteRetainedAsync(source, "retained/mail.eml");

        var attachment = Assert.Single(receipt.AssetRecords, asset => asset.Kind == IntakeAssetKind.Attachment);
        var mail = Assert.Single(receipt.AssetRecords, asset => asset.Kind == IntakeAssetKind.Source);
        // The report is read as its own document and recorded against its own asset.
        var recorded = Assert.Single(analyses.Records);
        Assert.Equal(RecordThirdPartyReportReading.OperationKey(attachment), recorded.OperationKey);
        Assert.Equal($"third-party-report:{attachment.Id}", recorded.OperationKey);
        Assert.Equal(attachment.Id, recorded.IntakeAssetId);
        Assert.Equal(receipt.Id, recorded.ReceiptId);
        Assert.Equal(RetainedInstructionAnalysisOutcome.Analyzed, recorded.Outcome);
        Assert.Contains(
            recorded.Candidates,
            candidate => candidate.Field == ThirdPartyReportFields.Registration && candidate.NormalizedValue == "LD71JHJ");
        // The mail itself is never a report, so nothing is recorded against it.
        Assert.DoesNotContain(analyses.Records, analysis => analysis.IntakeAssetId == mail.Id);
    }

    private sealed class RecordingAnalysisStore : IRetainedInstructionAnalysisStore
    {
        public List<RetainedInstructionAnalysis> Records { get; } = [];

        public Task<RetainedInstructionAnalysis?> FindByOperationKeyAsync(
            string operationKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Records.FirstOrDefault(item =>
                string.Equals(item.OperationKey, operationKey, StringComparison.Ordinal)));

        public Task<(RetainedInstructionAnalysis Analysis, bool IsReplay)> RecordAsync(
            RetainedInstructionAnalysis analysis,
            CancellationToken cancellationToken = default)
        {
            var existing = Records.FirstOrDefault(item =>
                string.Equals(item.OperationKey, analysis.OperationKey, StringComparison.Ordinal));
            if (existing is not null)
            {
                return Task.FromResult((existing, true));
            }

            Records.Add(analysis);
            return Task.FromResult((analysis, false));
        }
    }

    private static ProcessIntake CreateSut(
        IIntakeSourceReader reader,
        IIntakeReceiptStore store,
        IIntakeArtifactStore? artifactStore = null,
        IInstructionExtractionPolicy? extractionPolicy = null,
        IReadOnlyList<IInstructionExtractionPolicy>? extractionPolicies = null,
        IMailRoutePolicy? mailRoutePolicy = null,
        EvaluateIntakeCaseMatch? caseMatchEvaluator = null,
        IReadOnlyList<IMailClassificationPolicy>? classificationPolicies = null,
        IRecordAutomaticStandaloneAuditEvidence? automaticStandaloneAuditEvidence = null,
        IRegisterUnidentified? registerUnidentified = null,
        RetainIncomingArtifact? retainIncomingArtifact = null,
        IPrincipalSubmissionBindings? principalSubmissionBindings = null,
        RecordThirdPartyReportReading? recordThirdPartyReportReading = null,
        IIntermediaryRegistry? intermediaryRegistry = null,
        Pegasus.Core.PhotoCapture.IPhotoCaptureStore? photoCaptures = null) =>
        new(reader, store, artifactStore ?? new RecordingArtifactStore(),
            new InstructionExtractionPolicySelector(
                extractionPolicies ?? [extractionPolicy ?? new QdosInstructionExtractionPolicy()]),
            mailRoutePolicy ?? new PrincipalMailRoutePolicy(),
            intermediaryRegistry ?? new FixedIntermediaryRegistry(IntermediaryDomains.Empty),
            classificationPolicies ?? [new PrincipalMailClassificationPolicy("QDOS")],
            caseMatchEvaluator ?? new EvaluateIntakeCaseMatch([], new NoCaseMatchCandidates()),
            new FixedTimeProvider(ProcessedAtUtc),
            automaticStandaloneAuditEvidence,
            registerUnidentified,
            principalSubmissionBindings,
            recordThirdPartyReportReading,
            retainIncomingArtifact: retainIncomingArtifact,
            photoCaptures: photoCaptures);

    private sealed class FixedIntermediaryRegistry(IntermediaryDomains intermediaries) : IIntermediaryRegistry
    {
        public int Loads { get; private set; }

        public Task<IntermediaryDomains> LoadAsync(CancellationToken cancellationToken)
        {
            Loads++;
            return Task.FromResult(intermediaries);
        }
    }

    private sealed class RecordingMailRoutePolicy : IMailRoutePolicy
    {
        public List<IntermediaryDomains?> Intermediaries { get; } = [];

        public MailRouteEvaluationResult Evaluate(
            IntakeSourceReadResult readResult,
            InstructionPolicySelection? instruction = null,
            IntermediaryDomains? intermediaries = null)
        {
            Intermediaries.Add(intermediaries);
            return new PrincipalMailRoutePolicy().Evaluate(readResult, instruction, intermediaries);
        }
    }

    private sealed class NoCaseMatchCandidates : ICaseMatchCandidateQueries
    {
        public Task<IReadOnlyList<CaseMatchCandidate>> FindByAnyKeyAsync(
            string principalCode,
            CaseMatchKeys keys,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CaseMatchCandidate>>([]);

        public Task<CaseMatchCandidate?> FindByCaseIdAsync(
            Guid caseId,
            CancellationToken cancellationToken) =>
            Task.FromResult<CaseMatchCandidate?>(null);
    }

    private static IntakeSource CreateSource() =>
        new(
            "selected.pdf",
            "application/pdf",
            new byte[] { 0x01 },
            ReceivedAtUtc,
            "operator",
            new(IntakeSourceChannel.Mailbox, "22222222222222222222222222222222"));

    /// <summary>Synthetic PDF attachments whose second byte is their number, from one.</summary>
    private static IntakeAssetCandidate[] PdfAttachments(int count) =>
        Enumerable.Range(1, count)
            .Select(index => new IntakeAssetCandidate(
                $"outer message, attachment {index}: document-{index}.pdf",
                $"document-{index}.pdf",
                "application/pdf",
                new byte[] { 0x25, (byte)index },
                IntakeAssetKind.Attachment,
                IntakeAssetDisposition.Attachment))
            .ToArray();

    private static IntakeSourceReadResult Readable(
        bool requiresOcr = false,
        IReadOnlyList<IntakeTransportEvidence>? transportEvidence = null,
        IReadOnlyList<IntakeContentFragment>? content = null) =>
        new(
            IntakeSourceReadStatus.Readable,
            content ?? [],
            transportEvidence ??
            [
                new(
                    IntakeEvidenceSource.Sender,
                    "instructions@qdosassist.co.uk",
                    IntakeSenderIdentityKind.Transport,
                    "outer message")
            ],
            [],
            requiresOcr);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubReader : IIntakeSourceReader
    {
        private readonly Func<IntakeSource, CancellationToken, Task<IntakeSourceReadResult>> read;

        public StubReader(IntakeSourceReadResult result)
            : this((_, _) => Task.FromResult(result))
        {
        }

        public StubReader(Func<IntakeSource, CancellationToken, Task<IntakeSourceReadResult>> read)
        {
            this.read = read;
        }

        public List<IntakeSource> Sources { get; } = [];

        public Task<IntakeSourceReadResult> ReadAsync(
            IntakeSource source,
            CancellationToken cancellationToken)
        {
            Sources.Add(source);
            return read(source, cancellationToken);
        }
    }

    private sealed class StubPolicy(InstructionExtractionResult result) : IInstructionExtractionPolicy
    {
        public string PrincipalCode => "QDOS";

        public InstructionExtractionResult Extract(
            IntakeSourceReadResult readResult,
            InstructionExtractionTiming timing,
            EstablishedPrincipalContext principalContext) => result;
    }

    private sealed class ProfilePolicy(string principalCode, string requiredSignal)
        : IInstructionExtractionPolicy, IInstructionDocumentProfile
    {
        public string PrincipalCode => principalCode;

        public string DocumentProfileKey => $"{principalCode.ToLowerInvariant()}_test_instruction";

        public int DocumentProfileVersion => 1;

        public InstructionDocumentSignature Signature => new(
            InstructionDocumentSignature.InstructionRole,
            [requiredSignal],
            []);

        public InstructionExtractionResult Extract(
            IntakeSourceReadResult readResult,
            InstructionExtractionTiming timing,
            EstablishedPrincipalContext principalContext) =>
            throw new InvalidOperationException("A conflicting profile must not extract an instruction.");
    }

    private sealed class ThrowingPolicy : IInstructionExtractionPolicy
    {
        public string PrincipalCode => "QDOS";

        public InstructionExtractionResult Extract(
            IntakeSourceReadResult readResult,
            InstructionExtractionTiming timing,
            EstablishedPrincipalContext principalContext) =>
            throw new InvalidOperationException(
                "The extraction policy must not run for an incomplete reader result.");
    }

    private sealed class RecordingStore : IIntakeReceiptStore
    {
        private readonly Func<IntakeReceiptDraft, CancellationToken, Task<IntakeReceipt>> store;

        public RecordingStore()
            : this((draft, _) => Task.FromResult(RecordFrom(draft)))
        {
        }

        public RecordingStore(Func<IntakeReceiptDraft, CancellationToken, Task<IntakeReceipt>> store)
        {
            this.store = store;
        }

        public List<IntakeReceiptDraft> Drafts { get; } = [];

        public IntakeReceipt? ExistingRecord { get; set; }

        public Task<IntakeReceipt?> FindBySourceIdentityAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken) =>
            Task.FromResult(
                ExistingRecord?.SourceIdentity == sourceIdentity
                    ? ExistingRecord
                    : null);

        public async Task<IntakeReceipt> StoreAsync(IntakeReceiptDraft draft, CancellationToken cancellationToken)
        {
            Drafts.Add(draft);
            var receipt = await store(draft, cancellationToken);
            ExistingRecord = receipt;
            return receipt;
        }
        public async Task<IntakeReceipt> ReplaceEvaluationAsync(
            IntakeReceiptDraft draft,
            CancellationToken cancellationToken)
        {
            Drafts.Add(draft);
            var receipt = await store(draft, cancellationToken);
            ExistingRecord = receipt;
            return receipt;
        }

        public static IntakeReceipt RecordFrom(IntakeReceiptDraft draft) =>
            new(
                new Guid("eb239fbc-cfd4-46c9-87dd-c784404ff3f6"),
                draft.SourceFileName,
                draft.MediaType,
                draft.SourceLength,
                draft.SourceHash,
                draft.SourceIdentity,
                draft.ReceivedAtUtc,
                draft.ProcessedAtUtc,
                draft.Decision,
                draft.DecisionReason,
                draft.Evidence,
                draft.Fields,
                draft.InstructionDraft,
                draft.MissingFields,
                draft.FailureCode,
                draft.FailureReason,
                false,
                draft.SourceReaderKey,
                draft.SourceReaderVersion,
                draft.ExtractionPolicyKey,
                draft.ExtractionPolicyVersion,
                Assets: draft.Assets,
                MailRouteDecision: draft.MailRouteDecision,
                MailClassificationDecision: draft.MailClassificationDecision,
                CaseMatchDecision: draft.CaseMatchDecision,
                DeclaredCaseId: draft.DeclaredCaseId);
    }

    private sealed class RecordingRegisterUnidentified : IRegisterUnidentified
    {
        public List<RegisterUnidentifiedRequest> Requests { get; } = [];

        public Task<UnidentifiedRegisterResult> ExecuteAsync(
            RegisterUnidentifiedRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var item = new UnidentifiedItem(
                Guid.NewGuid(),
                1,
                "U1",
                request.Origin,
                request.ReasonCode,
                request.SafeDetail,
                UnidentifiedState.Open,
                request.CreatedAtUtc,
                null,
                request.Actor,
                null,
                null,
                null,
                null,
                null,
                0);
            return Task.FromResult(new UnidentifiedRegisterResult(item, IsReplay: false));
        }
    }

    private sealed class RecordingArtifactStore(int failuresBeforeSuccess = 0) : IIntakeArtifactStore
    {
        private int remainingFailures = failuresBeforeSuccess;

        public List<string> StoredHashes { get; } = [];

        public int ReadCount { get; private set; }

        private readonly Dictionary<string, ReadOnlyMemory<byte>> contentByKey = [];

        public Task<string> StoreAsync(
            string contentHash,
            ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken)
        {
            StoredHashes.Add(contentHash);
            if (remainingFailures > 0)
            {
                remainingFailures--;
                throw new IOException("controlled artifact failure");
            }

            var key = $"sha256/{contentHash[..2]}/{contentHash}";
            contentByKey[key] = content;
            return Task.FromResult(key);
        }

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(
            string storageKey,
            CancellationToken cancellationToken)
        {
            ReadCount++;
            return Task.FromResult<ReadOnlyMemory<byte>?>(contentByKey.GetValueOrDefault(storageKey));
        }

        public async Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId,
            string contentHash,
            Stream content,
            long contentLength,
            DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var storageKey = await StoreAsync(contentHash, buffer.ToArray(), cancellationToken);
            return new(
                storageKey,
                contentHash,
                contentLength,
                firstSeenAtUtc,
                StagedArtifactDisposition.Pending,
                string.Empty);
        }
    }

    private sealed class RecordingHoldingCustody(
        CaseArtifactCustodyDisposition disposition = CaseArtifactCustodyDisposition.Confirmed) : ICaseArtifactCustody
    {
        public List<string> OperationKeys { get; } = [];

        public List<CaseArtifactCustodyRequest> Requests { get; } = [];

        public Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request, CancellationToken cancellationToken)
        {
            OperationKeys.Add(request.OperationKey);
            Requests.Add(request);
            return Task.FromResult(new CaseArtifactCustodyResult(
                disposition,
                null, null, null, "holding-file", "holding-version",
                request.Sha256, request.ContentLength, request.MediaType, null, null));
        }
    }

    /// <summary>A Case-filing plan that is always ready, on the Case the request names.</summary>
    private sealed class ReadyPromotionStore : IAutomaticCaseEvidencePromotionStore
    {
        public Task<AutomaticCaseEvidencePromotionPreparation> PrepareAsync(
            AutomaticCaseEvidencePromotionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new AutomaticCaseEvidencePromotionPreparation(
                AutomaticCaseEvidencePromotionPreparationDisposition.Ready, request.CaseId));
    }

    /// <summary>
    /// Holding custody whose first <paramref name="overlap"/> calls wait for one
    /// another, so the most that ever run at once is observed exactly.
    /// </summary>
    private sealed class OverlappingHoldingCustody(int overlap) : ICaseArtifactCustody
    {
        private readonly TaskCompletionSource overlapped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock sync = new();
        private int inFlight;

        public int MaximumInFlight { get; private set; }

        public System.Collections.Concurrent.ConcurrentBag<string> OperationKeys { get; } = new();

        public async Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request, CancellationToken cancellationToken)
        {
            int running;
            lock (sync)
            {
                running = ++inFlight;
                MaximumInFlight = Math.Max(MaximumInFlight, running);
            }
            if (running == overlap)
            {
                overlapped.TrySetResult();
            }
            try
            {
                await Task.WhenAny(overlapped.Task, Task.Delay(TimeSpan.FromSeconds(10), cancellationToken));
                OperationKeys.Add(request.OperationKey);
                return new(
                    CaseArtifactCustodyDisposition.Confirmed,
                    null, null, null, "holding-file", "holding-version",
                    request.Sha256, request.ContentLength, request.MediaType, null, null);
            }
            finally
            {
                lock (sync)
                {
                    inFlight--;
                }
            }
        }
    }

    /// <summary>
    /// An artifact store whose first call, the source stored alone, completes
    /// at once. The next <paramref name="overlap"/> calls wait for one another,
    /// so the most that ever run at once is observed exactly: the last of them
    /// pauses first, long enough for a caller with no limit to start another.
    /// They then finish in reverse of the order they arrived. A document whose
    /// number is in <paramref name="failingDocuments"/> fails as it finishes.
    /// </summary>
    private sealed class OverlappingArtifactStore(int overlap, byte[]? failingDocuments = null)
        : IIntakeArtifactStore
    {
        private static readonly TimeSpan OverlapGrace = TimeSpan.FromMilliseconds(100);

        private readonly Lock sync = new();
        private readonly List<TaskCompletionSource> turns = [];
        private int calls;
        private int arrivals;
        private int inFlight;
        private int stored;

        public int MaximumInFlight { get; private set; }

        public int Calls => calls;

        public int StoredCount => stored;

        /// <summary>The document numbers of the waiting calls, in the order they finished.</summary>
        public List<byte> HeldFinishOrder { get; } = [];

        public async Task<string> StoreAsync(
            string contentHash,
            ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken)
        {
            var key = $"sha256/{contentHash[..2]}/{contentHash}";
            int arrival;
            TaskCompletionSource? turn = null;
            lock (sync)
            {
                if (++calls == 1)
                {
                    stored++;
                    return key;
                }

                arrival = ++arrivals;
                MaximumInFlight = Math.Max(MaximumInFlight, ++inFlight);
                if (arrival < overlap)
                {
                    turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    turns.Add(turn);
                }
            }

            var document = content.Span[1];
            try
            {
                if (turn is not null)
                {
                    await Task.WhenAny(turn.Task, Task.Delay(TimeSpan.FromSeconds(10), cancellationToken));
                }
                else if (arrival == overlap)
                {
                    await Task.Delay(OverlapGrace, cancellationToken);
                }

                if (failingDocuments?.Contains(document) == true)
                {
                    throw new IOException($"controlled artifact failure for document {document}");
                }

                lock (sync)
                {
                    stored++;
                }

                return key;
            }
            finally
            {
                lock (sync)
                {
                    inFlight--;
                    if (arrival <= overlap)
                    {
                        HeldFinishOrder.Add(document);
                    }

                    // The call that arrived just before this one may now finish.
                    if (arrival > 1 && arrival <= overlap)
                    {
                        turns[arrival - 2].TrySetResult();
                    }
                }
            }
        }

        public Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId,
            string contentHash,
            Stream content,
            long contentLength,
            DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("The overlap test only stores.");

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(
            string storageKey,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("The overlap test only stores.");
    }

    /// <summary>Every arrival is unoffered, and looking up the nth one fails.</summary>
    private sealed class FailingLookupHoldingRetentionStore(int failingLookup) : IIncomingArtifactRetentionStore
    {
        public const string FailureMessage = "controlled retention lookup failure";
        private int lookups;

        public Task<RetainedIncomingArtifact?> FindAsync(
            string operationKey,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref lookups) == failingLookup)
            {
                throw new InvalidOperationException(FailureMessage);
            }
            var assetId = Guid.ParseExact(operationKey.Split(':')[2], "N");
            return Task.FromResult<RetainedIncomingArtifact?>(
                new(assetId, operationKey, IncomingArtifactCustodyState.Unknown));
        }

        public Task<bool> TryClaimHandOverAsync(
            string operationKey,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public Task RecordAsync(
            RetainedIncomingArtifact artifact,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class UnknownHoldingRetentionStore : IIncomingArtifactRetentionStore
    {
        public Task<RetainedIncomingArtifact?> FindAsync(
            string operationKey,
            CancellationToken cancellationToken)
        {
            var assetId = Guid.ParseExact(operationKey.Split(':')[2], "N");
            return Task.FromResult<RetainedIncomingArtifact?>(
                new(assetId, operationKey, IncomingArtifactCustodyState.Unknown));
        }

        public Task<bool> TryClaimHandOverAsync(
            string operationKey,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public Task RecordAsync(
            RetainedIncomingArtifact artifact,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ReplayHoldingRetentionStore : IIncomingArtifactRetentionStore
    {
        private int claim = 1;
        private int recordings;

        public IncomingArtifactCustodyState State { get; private set; } =
            IncomingArtifactCustodyState.Unknown;

        public Task<RetainedIncomingArtifact?> FindAsync(
            string operationKey, CancellationToken cancellationToken)
        {
            var assetId = Guid.ParseExact(operationKey.Split(':')[2], "N");
            return Task.FromResult<RetainedIncomingArtifact?>(new(
                assetId, operationKey, State));
        }

        public Task<bool> TryClaimHandOverAsync(
            string operationKey, CancellationToken cancellationToken) =>
            Task.FromResult(Interlocked.Exchange(ref claim, 0) == 1);

        public Task RecordAsync(
            RetainedIncomingArtifact artifact, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref recordings) == 1)
            {
                throw new InvalidOperationException("controlled retention recording failure");
            }
            State = artifact.State;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAutomaticAuditEvidence : IRecordAutomaticStandaloneAuditEvidence
    {
        public List<RecordAutomaticStandaloneAuditEvidenceRequest> Requests { get; } = [];

        public Task<StandaloneAuditEvidence> ExecuteAsync(
            RecordAutomaticStandaloneAuditEvidenceRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new StandaloneAuditEvidence(
                Guid.NewGuid(),
                request.IntakeReceiptId,
                request.OriginalReportAssetId,
                request.Assessment,
                Guid.Empty,
                ProcessedAtUtc,
                "The retained original report states the literal outcome.",
                request.ExpectedIntakeVersion + 1,
                false));
        }
    }
}
