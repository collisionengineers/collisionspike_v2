using System.Diagnostics;
using System.Security.Cryptography;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.PrincipalApi;

namespace Pegasus.Core.Intake;

public sealed class ProcessIntake(
    IIntakeSourceReader sourceReader,
    IIntakeReceiptStore receiptStore,
    IIntakeArtifactStore artifactStore,
    InstructionExtractionPolicySelector extractionPolicies,
    IMailRoutePolicy mailRoutePolicy,
    IIntermediaryRegistry intermediaryRegistry,
    IEnumerable<IMailClassificationPolicy> mailClassificationPolicies,
    EvaluateIntakeCaseMatch caseMatchEvaluator,
    TimeProvider timeProvider,
    IRecordAutomaticStandaloneAuditEvidence? automaticStandaloneAuditEvidence = null,
    IRegisterUnidentified? registerUnidentified = null,
    IPrincipalSubmissionBindings? principalSubmissionBindings = null,
    RecordThirdPartyReportReading? recordThirdPartyReportReading = null,
    RetainIncomingArtifact? retainIncomingArtifact = null,
    IRetainedMailboxMessageStore? retainedMessages = null,
    PhotoCapture.IPhotoCaptureStore? photoCaptures = null)
{
    public async Task<IntakeReceipt> ExecuteAsync(
        IntakeSource source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.DeclaredCaseId is not null || source.DeclaredDocumentType is not null)
        {
            // Only the queued Worker pass links a declared destination; this
            // direct path files nowhere and would leave the declaration idle.
            throw new ArgumentException(
                "A declared upload destination is processed only by queued intake.",
                nameof(source));
        }

        // No retry orchestration wraps this direct/manual-upload path, so a
        // reader fault here has no later attempt to defer to: treat it as final.
        var receipt = await ExecuteCoreAsync(
            source,
            retainedSourceStorageKey: null,
            replaceExisting: false,
            isFinalAttempt: true,
            cancellationToken);
        // No destination automation runs on this path, so nothing files the
        // receipt anywhere else: it is held.
        return await RetainHoldingAssetsAsync(receipt, cancellationToken);
    }

    /// <param name="isFinalAttempt">
    /// True when the caller's own retry schedule (if any) has no further
    /// attempt left for this work item. A transient reader fault is only
    /// converted into a terminal technical-failure receipt — and only then
    /// registered as Unidentified — once this is true; otherwise it
    /// propagates so the queued caller can retry and processing stays
    /// in-flight rather than allocating a U-reference.
    /// </param>
    internal Task<IntakeReceipt> ExecuteRetainedAsync(
        IntakeSource source,
        string retainedSourceStorageKey,
        bool replaceExisting = false,
        bool isFinalAttempt = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(retainedSourceStorageKey);
        return ExecuteCoreAsync(
            source,
            retainedSourceStorageKey,
            replaceExisting,
            isFinalAttempt,
            cancellationToken);
    }

    private async Task<IntakeReceipt> ExecuteCoreAsync(
        IntakeSource source,
        string? retainedSourceStorageKey,
        bool replaceExisting,
        bool isFinalAttempt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source.FileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(source.SourceIdentity.ExternalReceiptToken);

        var safeSource = source with { FileName = Path.GetFileName(source.FileName) };
        var sourceHash = Convert.ToHexString(SHA256.HashData(source.Content.Span));
        var existing = await receiptStore.FindBySourceIdentityAsync(
            source.SourceIdentity,
            cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.SourceHash, sourceHash, StringComparison.Ordinal))
            {
                throw new IntakeSourceIdentityConflictException();
            }

            if (!replaceExisting)
            {
                var recordedExisting = await RecordAutomaticAuditEvidenceAsync(
                    existing,
                    existing.MailClassificationDecision,
                    cancellationToken);
                return recordedExisting with { IsDuplicate = true };
            }
        }

        // A corrected classification is the accepted one: a re-evaluation reads
        // it in place of the classifier, so the receipt's decision, evidence and
        // audit evidence all follow the correction.
        var retainedClassification = replaceExisting && existing is { IsMailClassificationCorrected: true }
            ? existing.MailClassificationDecision
            : null;

        IntakeAssetRecord sourceAsset;
        if (retainedSourceStorageKey is null)
        {
            IntakeAssetCandidate sourceCandidate = new(
                "uploaded source",
                safeSource.FileName,
                safeSource.MediaType,
                safeSource.Content,
                IntakeAssetKind.Source,
                IntakeAssetDisposition.Source);
            sourceAsset = AssetRecord(
                sourceCandidate,
                await StoreAsync(sourceCandidate.Content, cancellationToken));
        }
        else
        {
            sourceAsset = new(
                Guid.NewGuid(),
                "uploaded source",
                safeSource.FileName,
                safeSource.MediaType,
                IntakeAssetKind.Source,
                IntakeAssetDisposition.Source,
                safeSource.Content.Length,
                sourceHash,
                retainedSourceStorageKey,
                null,
                null,
                null,
                null);
        }

        IntakeSourceReadResult readResult;
        try
        {
            readResult = await sourceReader.ReadAsync(safeSource, cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception)
            && (isFinalAttempt || !IntakeExceptionPolicy.IsTransientFailure(exception)))
        {
            // A non-transient reader fault is always terminal. A transient
            // fault (I/O, timeout, database, or a dependency-unavailable
            // adapter fault) is only terminal once the caller has no retry
            // left; otherwise it propagates so the retained/queued caller
            // (DurableIntake) retries it on its bounded schedule. Retryable
            // processing must remain in processing and never allocate a
            // U-reference; only a terminal fault after custody succeeds does.
            readResult = new(
                IntakeSourceReadStatus.TechnicalFailure,
                [],
                [],
                [],
                false,
                "source_reader_failure",
                "The uploaded source could not be read because of a technical failure.",
                ReaderKey: "intake_source_reader",
                ReaderVersion: "1");
        }

        // One capture designation per reading: retention keeps its photographs
        // and the assessment reads from it that a capture PDF is no document.
        var capture = VehicleCaptureImages.Designate(readResult);
        var assets = new List<IntakeAssetRecord> { sourceAsset };
        // Storage is by content hash and a retry presents the same bytes,
        // so a candidate stored before a sibling fails is harmless. Bytes
        // carried by several placements are hashed and stored once, and
        // each placement keeps its own row (operator, 22 October 2026).
        var candidates = InstructionEvidenceImages.RetentionCandidates(readResult, capture).ToArray();
        var stored = (await RunRetentionsAsync(
                candidates.Select(candidate => candidate.Content)
                    .Distinct(InstructionEvidenceImages.SameBytes)
                    .ToArray(),
                content => StoreAsync(content, cancellationToken),
                cancellationToken))
            .ToDictionary(item => item.Content, InstructionEvidenceImages.SameBytes);
        assets.AddRange(candidates.Select(candidate => AssetRecord(candidate, stored[candidate.Content])));

        var processedAtUtc = timeProvider.GetUtcNow();
        // A file whose Case the uploading member of staff chose first has
        // nothing left to identify: it is read and its photographs kept like
        // any other upload, and the queued caller links it where they said.
        // A photo link's item has nothing to identify either: its capture
        // declared its Case, or its capture settles into a Vehicle images
        // record; no principal, route, match or OCR work runs.
        var assessment = safeSource.DeclaredCaseId is null
            && safeSource.SourceIdentity.Channel is not (IntakeSourceChannel.PhotoCapture or IntakeSourceChannel.WhatsApp)
            ? await AssessAsync(
                readResult,
                capture,
                safeSource.SourceIdentity,
                safeSource.ReceivedAtUtc,
                retainedClassification,
                cancellationToken)
            : DeclaredDestinationAssessment(
                readResult,
                await PhotoLinkDestinationReasonAsync(safeSource, cancellationToken));
        var draft = new IntakeReceiptDraft(
            safeSource.FileName,
            safeSource.MediaType,
            safeSource.Content.Length,
            sourceHash,
            safeSource.SourceIdentity,
            safeSource.ReceivedAtUtc,
            processedAtUtc,
            safeSource.Actor,
            assessment.Decision,
            assessment.DecisionReason,
            assessment.Evidence,
            assessment.Fields,
            assessment.InstructionDraft,
            assessment.MissingFields,
            assessment.FailureCode,
            assessment.FailureReason,
            readResult.ReaderKey,
            readResult.ReaderVersion,
            assessment.ExtractionPolicyKey,
            assessment.ExtractionPolicyVersion,
            assets,
            // Every scanned document page is OCR'd, declared destination or
            // not: the text is for the report reader as much as for
            // identification, and a report added to a Case is still a report.
            readResult.ScannedPdfPages,
            assessment.MailRouteDecision,
            assessment.MailClassificationDecision,
            assessment.CaseMatchDecision,
            safeSource.SourceIdentity.Channel == IntakeSourceChannel.Mailbox
                ? IntakeSearchProjection.Create(readResult, assessment.MailRouteDecision)
                : [],
            safeSource.DeclaredCaseId,
            safeSource.DeclaredDocumentType);

        var receipt = replaceExisting
            ? await receiptStore.ReplaceEvaluationAsync(draft, cancellationToken)
            : await receiptStore.StoreAsync(draft, cancellationToken);
        await RetainUploadedCorrespondenceAsync(safeSource, sourceHash, readResult, cancellationToken);
        // Holding custody waits for the destination: only a receipt that no
        // automatic destination files is held (RequiresHolding).
        var recorded = await RecordAutomaticAuditEvidenceAsync(
            receipt,
            assessment.MailClassificationDecision,
            cancellationToken);
        await RecordThirdPartyReportSourceAsync(receipt, readResult, cancellationToken);
        await RegisterUnidentifiedIfTerminalAsync(receipt, cancellationToken);
        return recorded;
    }

    /// <summary>
    /// An uploaded email is correspondence: it is retained the way a polled
    /// message is, under the upload scope, so the Case's Correspondence tab
    /// lists it and the mail viewer opens it. A polled message is retained by
    /// the mailbox poll itself; a source that is not an email has nothing to
    /// retain here. Retention is idempotent on the source bytes, so a replay
    /// is a no-op.
    /// </summary>
    private async Task RetainUploadedCorrespondenceAsync(
        IntakeSource source,
        string sourceHash,
        IntakeSourceReadResult readResult,
        CancellationToken cancellationToken)
    {
        if (retainedMessages is null
            || source.SourceIdentity.Channel != IntakeSourceChannel.ManualUpload
            || readResult.RootEmail is not { } email)
        {
            return;
        }

        await retainedMessages.RetainAsync(
            UploadedCorrespondence.Retained(source, sourceHash, email, timeProvider.GetUtcNow()),
            cancellationToken);
    }

    /// <summary>
    /// Whether a receipt's files belong in the holding folder once destination
    /// automation has run. Holding is for intake with no settled destination;
    /// a receipt an automatic destination files is not held (operator,
    /// 23 September 2026): a new Case files it through the Case's own custody,
    /// a Vehicle images record into its own folder, and an automatic
    /// association onto the matched Case. Anything else - Unidentified,
    /// Triage, a manual upload, a failed or suppressed allocation, a filing
    /// that failed or does not apply - is held.
    /// </summary>
    internal static bool RequiresHolding(
        IntakeReceipt receipt,
        AutomaticCaseEvidencePromotionOutcome promotion) =>
        PhotoCapture.PhotoCaptureIntakeRules.IsHeld(receipt.SourceIdentity.Channel)
        && receipt.AcceptedCaseId is null
        && receipt.Decision != IntakeDecision.ImageIntakeRegistered
        && promotion is not (AutomaticCaseEvidencePromotionOutcome.Confirmed
            or AutomaticCaseEvidencePromotionOutcome.Pending);

    /// <summary>
    /// Ensures every eligible retained intake asset has confirmed holding
    /// custody. An asset another custody already confirmed (its Case or
    /// Vehicle images folder) is left where it is.
    /// </summary>
    internal async Task<IntakeReceipt> RetainHoldingAssetsAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (retainIncomingArtifact is null)
        {
            return receipt;
        }

        await HoldAssetsAsync(receipt, cancellationToken);

        // Retention writes custody state and Box identities through its own
        // store. Reload rather than returning the pre-handoff projection so
        // the current caller, gallery and following automation all see the
        // confirmed files without waiting for a later request. Whether this
        // call found a duplicate is the caller's fact, not a stored one.
        var reloaded = await receiptStore.FindBySourceIdentityAsync(receipt.SourceIdentity, cancellationToken)
            ?? throw new InvalidDataException(
                "The receipt retained for holding custody is no longer available.");
        return reloaded with { IsDuplicate = receipt.IsDuplicate };
    }

    /// <summary>
    /// The hand-over alone: every eligible retained intake asset not yet
    /// confirmed is handed to holding custody, and an unconfirmed hand-over
    /// throws. The receipt is not read again, so a caller that does not read
    /// it afterwards (<see cref="RegisterUnidentifiedSubmissionGroup"/>) pays
    /// no reload.
    /// </summary>
    internal async Task HoldAssetsAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (retainIncomingArtifact is null)
        {
            return;
        }

        RetainIncomingArtifact retention = retainIncomingArtifact;
        var actor = ActionActor.SystemWorker("intake-processing");
        var selectedPhotographIds = InstructionEvidenceImages.Select(receipt.AssetRecords)
            .Select(asset => asset.Id)
            .ToHashSet();
        var candidates = IntakeFileIdentity.Ordered(receipt)
            .Where(asset => asset.CustodyState != IncomingArtifactCustodyState.Confirmed)
            .Where(asset => IsHoldingRetentionCandidate(asset, selectedPhotographIds))
            .ToArray();

        // One receipt's holding retention is one batch sharing one folder
        // proof, and up to four files are retained at once.
        RetainedIncomingArtifact[] retained;
        await using (retention.BeginBatch())
        {
            retained = await RunRetentionsAsync(
                candidates,
                asset => RetainHoldingAssetAsync(
                    retention, actor, receipt.Id, asset, cancellationToken),
                cancellationToken);
        }

        var unconfirmedStates = retained
            .Where(item => !item.IsConfirmed)
            .Select(item => item.State)
            .ToHashSet();
        if (unconfirmedStates.Count != 0)
        {
            // RetainIncomingArtifact has recorded the honest custody state.
            // Do not allow the queue to acknowledge this receipt as complete
            // while its durable files remain unavailable; its existing bounded
            // transient retry schedule re-presents the same operation keys.
            Activity.Current?.SetTag("intake.holding_custody", "unconfirmed");
            Activity.Current?.SetTag(
                "intake.holding_custody_states",
                string.Join(',', unconfirmedStates.OrderBy(state => state)));
            throw new IntakeDependencyUnavailableException(
                "Incoming file custody is not confirmed.");
        }

        Activity.Current?.SetTag("intake.holding_custody", "confirmed");
    }

    /// <summary>
    /// How many of one receipt's files are retained at once, whether stored
    /// as intake artifacts or put into holding custody.
    /// </summary>
    internal const int MaximumConcurrentRetentions = 4;

    /// <summary>
    /// Runs one retention per item, up to <see cref="MaximumConcurrentRetentions"/>
    /// at once. Every retention runs to its own end, so a failure never
    /// abandons an upload already in flight; the results are in item order,
    /// and the first failure, in item order, is then thrown.
    /// </summary>
    private static async Task<TResult[]> RunRetentionsAsync<TItem, TResult>(
        TItem[] items,
        Func<TItem, Task<TResult>> retain,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(MaximumConcurrentRetentions);
        return await Task.WhenAll(items.Select(async item =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await retain(item);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private async Task<RetainedIncomingArtifact> RetainHoldingAssetAsync(
        RetainIncomingArtifact retention,
        ActionActor actor,
        Guid receiptId,
        IntakeAssetRecord asset,
        CancellationToken cancellationToken)
    {
        var content = await artifactStore.ReadAsync(asset.StorageKey, cancellationToken)
            ?? throw new FileNotFoundException(
                $"The retained intake asset '{asset.Id}' is unavailable.");
        await using var stream = DocumentContentCachePublisherExtensions.StreamOf(content);
        return await retention.ExecuteAsync(
            actor,
            new(
                OccurrenceId: asset.Id,
                CaseId: null,
                IntakeReceiptId: receiptId,
                OperationKey: IncomingArtifactOperationKey.ForIntake(receiptId, asset.Id),
                ProposedFileName: asset.FileName,
                MediaType: asset.MediaType,
                ContentLength: asset.ContentLength,
                Sha256: asset.ContentHash),
            stream,
            cancellationToken);
    }

    private static bool IsHoldingRetentionCandidate(
        IntakeAssetRecord asset,
        HashSet<Guid> selectedPhotographIds)
    {
        var isSource = asset.Kind == IntakeAssetKind.Source;
        var isNonImageDocument = asset.Kind != IntakeAssetKind.EmbeddedImage
            && !InstructionEvidenceImages.IsImage(asset.MediaType);
        return (isSource || isNonImageDocument || selectedPhotographIds.Contains(asset.Id))
            && asset.ContentLength > 0
            && asset.ContentHash.Length == 64
            && !string.IsNullOrWhiteSpace(asset.StorageKey)
            && !string.IsNullOrWhiteSpace(asset.FileName)
            && !string.IsNullOrWhiteSpace(asset.MediaType);
    }

    /// <summary>
    /// Reads each retained document that may be a third-party engineer report
    /// and records what it says as ordinary source candidates: one reading per
    /// document, never the whole e-mail flattened into one. The e-mail body is
    /// not a report and is never read as one; nor is an image.
    ///
    /// Retention is the right place for it: the role is a property of the bytes
    /// that were just retained, not of anything a member of staff does later,
    /// and recording it here keeps the candidates beside the retained document
    /// from the start. It changes no receipt decision, allocates nothing and
    /// writes no Engineer value. The recorder is optional for the same reason
    /// the other analysis composition is: until it is registered, intake
    /// behaves exactly as before.
    ///
    /// What became of the reading is tagged on every path, including the ones
    /// that record nothing: without that, an environment where every reading
    /// fails looks exactly like one that receives no third-party reports.
    /// </summary>
    private async Task RecordThirdPartyReportSourceAsync(
        IntakeReceipt receipt,
        IntakeSourceReadResult readResult,
        CancellationToken cancellationToken)
    {
        if (recordThirdPartyReportReading is null)
        {
            return;
        }

        if (readResult.Status != IntakeSourceReadStatus.Readable)
        {
            // The reader failed or refused the format. The report reading never
            // began, which is a different fact from "this document carries no
            // report signature".
            return;
        }

        // The same files Mark as original report and recognition consider: the
        // uploaded file itself or a message's attachments, never an image and
        // never the message, whose letter prints dates and references of its own.
        var documents = receipt.AssetRecords
            .Where(OriginalReportPolicy.IsRecognitionCandidate)
            .ToArray();
        if (documents.Length == 0)
        {
            return;
        }

        foreach (var asset in documents)
        {
            await recordThirdPartyReportReading.ExecuteAsync(
                receipt,
                asset,
                ThirdPartyReportDocuments.ForDocument(
                    readResult,
                    IntakeOcrOperations.DocumentLabel(receipt, asset)),
                RecordThirdPartyReportReading.OperationKey(asset),
                activity: null,
                cancellationToken);
        }
    }

    private async Task RegisterUnidentifiedIfTerminalAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (registerUnidentified is null || !IsUnidentifiedEligible(receipt))
        {
            return;
        }

        await registerUnidentified.ExecuteAsync(
            BuildUnidentifiedRegistrationRequest(receipt),
            cancellationToken);
    }

    /// <summary>
    /// True for a receipt this hook should register directly. Image-only
    /// material at <see cref="IntakeDecision.NeedsSorting"/> is excluded here
    /// because <c>ImageIntakeAutomation</c> still gets a chance to resolve it
    /// to <see cref="IntakeDecision.ImageIntakeRegistered"/>; the queued
    /// caller (<c>ProcessQueuedIntake</c>) registers it as Unidentified itself
    /// once that automation runs and confirms no confident registration was
    /// made, so that material is never silently dropped from both queues.
    /// </summary>
    internal static bool IsUnidentifiedEligible(IntakeReceipt receipt) =>
        receipt.Decision is IntakeDecision.NeedsSorting
            or IntakeDecision.Unsupported
            or IntakeDecision.OcrRequired
            or IntakeDecision.TechnicalFailure
        && BecomesUnidentified(receipt)
        && !IsDeferredForAutomation(receipt);

    /// <summary>
    /// Only images become Unidentified (operator, 13 October 2026): image-only
    /// material from any channel, or an uploaded image file that could not be
    /// read. An e-mail with no Case waits in the Inbox's No Case Found scope,
    /// and a document that cannot be placed is refused by its upload; neither
    /// gets a U-reference.
    /// </summary>
    internal static bool BecomesUnidentified(IntakeReceipt receipt) =>
        PhotoCapture.PhotoCaptureIntakeRules.BecomesUnidentified(receipt.SourceIdentity.Channel)
        && (ImageIntakeLifecycleRules.IsImageOnlyMaterial(receipt)
            || UnidentifiedMediaKindPolicy.Classify(receipt.SourceIdentity.Channel, receipt.MediaType)
                == UnidentifiedMediaKind.Image);

    /// <summary>
    /// Which receipts this hook leaves for the queued caller to register.
    /// Named once because two components need the same membership rule and
    /// need it in opposite polarity — this hook skips them, and
    /// <c>ProcessQueuedIntake</c> registers whichever of them its own
    /// automation did not resolve. Written out twice, a third deferral reason
    /// would have to be added in both places and nothing would catch a miss.
    /// </summary>
    internal static bool IsDeferredForAutomation(IntakeReceipt receipt) =>
        // A declared destination is linked by the queued caller before any
        // registration question arises; a linked receipt is never registered
        // and an unlinkable one (its Case gone) is registered there instead.
        receipt.HasDeclaredDestination
        || (receipt.Decision == IntakeDecision.NeedsSorting
            && (ImageIntakeLifecycleRules.IsImageAutomationEligible(receipt)
                || IsTriageRequest(receipt)));

    /// <summary>
    /// Whether this receipt is a Triage request. One reading, so no surface
    /// re-derives it from the category.
    ///
    /// Two routes reach the same answer. A mail instruction has it read by the
    /// accepted route classification; a Principal API submission has its
    /// Principal declare it, and carries no classification at all. Both record
    /// the same <see cref="IntakeEvidenceFinding.AcceptedTriageMatch"/>, which
    /// is already what Triage creation itself keys off — so reading the
    /// evidence keeps one answer for both. Without the second clause a declared
    /// Triage opened its Triage record and an Unidentified item beside it, the
    /// two-queues defect already closed for the mail route.
    ///
    /// The classification clause stays: a Triage-request classification on a
    /// route that was not accepted carries no accepted-match evidence, and
    /// must still read as one here.
    /// </summary>
    public static bool IsTriageRequest(IntakeReceipt receipt) =>
        receipt.MailClassificationDecision is { IsTriageRequest: true }
        || receipt.Evidence.Any(item => item.Finding == IntakeEvidenceFinding.AcceptedTriageMatch);

    internal static RegisterUnidentifiedRequest BuildUnidentifiedRegistrationRequest(IntakeReceipt receipt)
    {
        var reason = MapUnidentifiedReason(receipt);
        var source = IntakeFileIdentity.SourceAsset(receipt);
        return new(
            UnidentifiedOrigin.Receipt(receipt.Id),
            reason,
            receipt.FailureReason ?? receipt.DecisionReason,
            ActionActor.SystemWorker("intake-processing"),
            $"intake-unidentified:{receipt.Id:N}:{receipt.Version}",
            // The queue and detail UI order and display Unidentified work by
            // when the source arrived, not when this processing attempt ran;
            // a delayed or retried attempt must not misreport either.
            receipt.ReceivedAtUtc)
        {
            // An item that could not be read says what kind of file it was, and every
            // item names the original so the record offers Open file (never the receipt).
            FileKind = reason == UnidentifiedReasonCode.CouldNotBeRead
                ? UnidentifiedFileKind.Describe(receipt.MediaType, receipt.SourceFileName)
                : null,
            SourceAssetId = source?.Id
        };
    }

    /// <summary>
    /// Selects the specific reason from evidence the assessment already
    /// established, rather than collapsing every non-Unsupported,
    /// non-TechnicalFailure outcome into <see cref="UnidentifiedReasonCode.NoUsableIdentification"/>.
    /// </summary>
    /// <remarks>
    /// Unsupported, OCR that failed and a technical failure on a file are one
    /// outcome to the person (Received file D3, Q3): the file could not be read,
    /// and the item ages in the work list like any other.
    /// </remarks>
    private static UnidentifiedReasonCode MapUnidentifiedReason(IntakeReceipt receipt) => receipt.Decision switch
    {
        IntakeDecision.Unsupported
            or IntakeDecision.OcrRequired
            or IntakeDecision.TechnicalFailure => UnidentifiedReasonCode.CouldNotBeRead,
        _ when receipt.CaseMatchDecision?.Outcome == CaseMatchOutcome.Ambiguous =>
            UnidentifiedReasonCode.ConflictingIdentification,
        _ when receipt.Evidence.Any(evidence => evidence.Signal == "intake_limit_exceeded") =>
            UnidentifiedReasonCode.UnreadableOrCorruptContent,
        _ => UnidentifiedReasonCode.NoUsableIdentification
    };

    /// <summary>
    /// Records the automatic Audit evidence a receipt calls for, and returns
    /// the receipt at the version recording left it: recording moves the
    /// stored receipt on a version, and the evidence carries the one it made.
    /// </summary>
    private async Task<IntakeReceipt> RecordAutomaticAuditEvidenceAsync(
        IntakeReceipt receipt,
        MailClassificationResult? classification,
        CancellationToken cancellationToken)
    {
        // An e-mailed Audit has its report identified by the route's own
        // classification; a Principal API Audit has it declared, and the verdict
        // with it (operator decision, 2026-08-28). Either way exactly one
        // retained attachment is the original report and one AuditAssessment
        // is recorded separately from the a. reference. A Principal API Audit
        // sent without its report records nothing here.
        var report = classification?.StandaloneAuditReport
            ?? await DeclaredAuditReportAsync(receipt, cancellationToken);
        if (report is null)
        {
            return receipt;
        }

        var reportAsset = receipt.AssetRecords.SingleOrDefault(asset =>
            string.Equals(asset.SourceLabel, report.AssetSourceLabel, StringComparison.Ordinal));
        if (reportAsset is null)
        {
            throw new InvalidDataException(
                "The classified Audit report is not retained as an intake attachment.");
        }
        if (automaticStandaloneAuditEvidence is null)
        {
            throw new InvalidOperationException(
                "Automatic Audit evidence recording is not configured.");
        }

        var evidence = await automaticStandaloneAuditEvidence.ExecuteAsync(
            new(receipt.Id, receipt.Version, reportAsset.Id, report.Assessment),
            cancellationToken);
        return evidence.IsDuplicate ? receipt : receipt with { Version = evidence.ReceiptVersion };
    }

    /// <summary>
    /// The original report a Principal API Audit declared, or null when the
    /// receipt is not one or carries no report. The verdict is the
    /// Principal's own (operator, 2026-08-28), replacing the read of the
    /// report's literal outcome for this route. The report file is optional
    /// (operator, 2026-09-28): an Audit sent without one keeps Original report
    /// missing until the report arrives.
    /// </summary>
    private async Task<StandaloneAuditReportEvaluation?> DeclaredAuditReportAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (receipt.SourceIdentity.Channel != IntakeSourceChannel.PrincipalApi
            || !receipt.AssetRecords.Any(asset => string.Equals(
                asset.SourceLabel,
                PrincipalInstructionPolicy.OriginalReportSourceLabel,
                StringComparison.Ordinal)))
        {
            return null;
        }

        var binding = await FindPrincipalBindingAsync(receipt.SourceIdentity, cancellationToken);
        return binding?.Instruction is { CaseType: CaseType.Audit, OriginalReportVerdict: { } verdict }
            ? new(PrincipalInstructionPolicy.OriginalReportSourceLabel, verdict)
            : null;
    }

    /// <summary>
    /// The Intake log's reason for a photo link's item: one
    /// with no Case yet waits for its capture to be sent; one whose capture
    /// has its Case names who declared it, as its link to the Case does
    /// (<see cref="PhotoCapture.PhotoCaptureIntakeRules.DeclaredDestinationReason"/>).
    /// Null for any other source: a staff upload's own reason stands.
    /// </summary>
    private async Task<string?> PhotoLinkDestinationReasonAsync(IntakeSource source, CancellationToken cancellationToken)
    {
        if (source.SourceIdentity.Channel == IntakeSourceChannel.WhatsApp)
        {
            return source.DeclaredCaseId is null
                ? WhatsApp.WhatsAppBurstIntake.WaitingReason
                : WhatsApp.WhatsAppBurstIntake.DeclaredDestinationReason;
        }

        if (source.SourceIdentity.Channel != IntakeSourceChannel.PhotoCapture)
        {
            return null;
        }

        if (source.DeclaredCaseId is null)
        {
            return PhotoCapture.PhotoCaptureIntakeRules.WaitingReason;
        }

        var capture = photoCaptures is not null && IntakeActorIdentity.TryParsePhotoCapture(source.Actor, out var captureId)
            ? await photoCaptures.GetAsync(captureId, cancellationToken)
            : null;
        return PhotoCapture.PhotoCaptureIntakeRules.DeclaredDestinationReason(capture);
    }

    /// <summary>
    /// The assessment of a file whose Case a member of staff chose before
    /// uploading it (Add evidence on a Case page): its bytes are read
    /// and its photographs kept like any other upload, but no principal,
    /// route, match or OCR work runs, because nothing is left to identify. A
    /// file that cannot be read keeps that honest decision; its original still
    /// files on the Case. A photo link's item is assessed the same way and
    /// gives its own reason (<paramref name="photoLinkReason"/>),
    /// never a staff upload's.
    /// </summary>
    private static IntakeAssessment DeclaredDestinationAssessment(IntakeSourceReadResult readResult, string? photoLinkReason)
    {
        var readerEvidence = ReaderEvidence(readResult);
        return ReaderFailureAssessment(readResult, readerEvidence)
            ?? new(
                IntakeDecision.NeedsSorting,
                photoLinkReason ?? ProcessQueuedIntake.DeclaredDestinationReason,
                [
                    .. readerEvidence,
                    .. (readResult.IsIncomplete ? new[] { IncompleteReadEvidence() } : []),
                    new IntakeEvidence(
                        IntakeEvidenceSource.SystemDefault,
                        IntakeEvidenceStrength.Strong,
                        IntakeEvidenceFinding.Information,
                        IntakeEvidenceSignals.DeclaredDestination,
                        photoLinkReason ?? "The destination Case was declared by staff on upload; no identification ran.")
                ],
                [],
                null,
                [],
                null,
                null,
                null,
                null,
                null);
    }

    private static IntakeEvidence[] ReaderEvidence(IntakeSourceReadResult readResult) =>
        readResult.Issues
            .Select(issue => new IntakeEvidence(
                issue.Source,
                IntakeEvidenceStrength.Strong,
                IntakeEvidenceFinding.Information,
                issue.Code,
                issue.Reason))
            .ToArray();

    private const string IncompleteReadReason =
        "The source was retained, but processing could not be completed safely and requires manual sorting.";

    private const string PrincipalSubmissionNotFoundReason = "The submission this source belongs to was not found.";

    /// <summary>
    /// The signal that keeps an incomplete read out of image automation,
    /// whichever assessment carries the read.
    /// </summary>
    private static IntakeEvidence IncompleteReadEvidence() => new(
        IntakeEvidenceSource.SystemDefault,
        IntakeEvidenceStrength.Strong,
        IntakeEvidenceFinding.Information,
        IntakeEvidenceSignals.IncompleteRead,
        IncompleteReadReason);

    /// <summary>The honest decision for bytes the reader could not read, whatever the route; null when it could.</summary>
    private static IntakeAssessment? ReaderFailureAssessment(
        IntakeSourceReadResult readResult,
        IReadOnlyList<IntakeEvidence> readerEvidence)
    {
        if (readResult.Status == IntakeSourceReadStatus.Unsupported)
        {
            return IntakeAssessment.Failure(
                IntakeDecision.Unsupported,
                "The uploaded source is not readable as a supported email, document, PDF or image.",
                readResult.FailureCode ?? "unsupported_source",
                readResult.FailureReason ?? "The file is unsupported or corrupt.",
                readerEvidence);
        }

        if (readResult.Status == IntakeSourceReadStatus.TechnicalFailure)
        {
            return IntakeAssessment.Failure(
                IntakeDecision.TechnicalFailure,
                "The uploaded source could not be assessed because of a technical failure.",
                readResult.FailureCode ?? "technical_failure",
                readResult.FailureReason ?? "The source could not be processed at this time.",
                readerEvidence);
        }

        return null;
    }

    private async Task<IntakeAssessment> AssessAsync(
        IntakeSourceReadResult readResult,
        VehicleCaptureDesignation capture,
        IntakeSourceIdentity sourceIdentity,
        DateTimeOffset receivedAtUtc,
        MailClassificationResult? retainedClassification,
        CancellationToken cancellationToken)
    {
        var sourceChannel = sourceIdentity.Channel;
        var readerEvidence = ReaderEvidence(readResult);
        if (ReaderFailureAssessment(readResult, readerEvidence) is { } unreadable)
        {
            return unreadable;
        }

        if (readResult.IsIncomplete)
        {
            // An incomplete read never enters image automation. A source carrying a PDF or a Word document is a document
            // carrier whether or not its read completed: a PDF a limit stopped
            // is still a PDF it carries.
            return new(
                IntakeDecision.NeedsSorting,
                IncompleteReadReason,
                [
                    .. AppendImageAutomationBlockerEvidence(
                        readerEvidence,
                        ThirdPartyReportProfiles.CarriesDocument(readResult, capture)
                            ? IntakeEvidenceSignals.RecognizedNonImageDocument
                            : null),
                    IncompleteReadEvidence()
                ],
                [],
                null,
                [],
                null,
                null,
                null,
                null,
                null);
        }

        if (sourceChannel == IntakeSourceChannel.PrincipalApi)
        {
            // A Principal states its instruction; nothing about it is read out of
            // the submitted files, and no mail route or extraction policy
            // applies. A source with no retained submission binding is refused
            // rather than guessed at: a submission is accepted or rejected, never
            // left for sorting, so it fails as an unreadable retained
            // submission does.
            var binding = await FindPrincipalBindingAsync(sourceIdentity, cancellationToken);
            if (binding is null)
            {
                return IntakeAssessment.Failure(
                    IntakeDecision.TechnicalFailure,
                    PrincipalSubmissionNotFoundReason,
                    PrincipalInstructionPolicy.UnreadableSubmissionFailureCode,
                    PrincipalSubmissionNotFoundReason,
                    readerEvidence);
            }

            // Existing-Case rejection, before any draft, review field,
            // completeness evaluation or allocation. The keys are the four
            // DECLARED identity facts only — nothing is read out of the
            // submitted files — normalized by the Principal's own policy.
            //
            // Assumption: the authenticated Principal's code and the work
            // Principal code are one vocabulary. They are matched by ordinal
            // equality against IPrincipalCaseMatchPolicy.PrincipalCode, and
            // DeclaredAssessment already stamps binding.PrincipalCode on the
            // draft as the Principal code. A Principal with no instruction
            // profile is matched by the default policy.
            var declared = binding.Instruction.Draft;
            var principalMatchDecision = await caseMatchEvaluator.ExecuteDeclaredAsync(
                binding.PrincipalCode,
                new(
                    declared.ClaimNumber,
                    declared.VehicleRegistration,
                    declared.ClaimantName,
                    declared.DateOfIncident),
                cancellationToken);
            if (principalMatchDecision.Outcome is CaseMatchOutcome.UniqueMatch
                or CaseMatchOutcome.Ambiguous)
            {
                throw new PrincipalExistingCaseMatchException();
            }

            return DeclaredAssessment(
                binding,
                readerEvidence,
                principalMatchDecision);
        }

        var instructionSelection = extractionPolicies.Select(readResult, InstructionDocumentSignature.InstructionRole);
        readerEvidence = AppendImageAutomationBlockerEvidence(
            readerEvidence,
            NonImageDocumentSignal(readResult, capture),
            instructionSelection.Outcome == InstructionPolicySelectionOutcome.Ambiguous
                ? IntakeEvidenceSignals.AmbiguousInstructionSelection
                : null);
        var mailRouteDecision = await EvaluateMailRouteAsync(
            readResult, sourceChannel, instructionSelection, cancellationToken);
        if (mailRouteDecision is not null
            && mailRouteDecision.Disposition != MailRouteDisposition.Accepted)
        {
            return new(
                IntakeDecision.NeedsSorting,
                mailRouteDecision.Reason,
                readerEvidence,
                [],
                null,
                [],
                null,
                null,
                null,
                null,
                mailRouteDecision,
                MailClassificationResult.NoPolicy(mailRouteDecision.Reason));
        }

        var principalContext = EstablishPrincipalContext(mailRouteDecision)
            ?? EstablishManualUploadPrincipalContext(sourceChannel, instructionSelection);
        var conflictingProfile = instructionSelection.Outcome == InstructionPolicySelectionOutcome.Ambiguous
            || (instructionSelection.Policy is { } selected
                && principalContext is not null
                && !string.Equals(selected.PrincipalCode, principalContext.PrincipalCode, StringComparison.Ordinal));
        if (conflictingProfile
            && instructionSelection.Outcome != InstructionPolicySelectionOutcome.Ambiguous)
        {
            readerEvidence = AppendImageAutomationBlockerEvidence(
                readerEvidence,
                IntakeEvidenceSignals.ConflictingInstructionSelection);
        }
        var extractionPolicy = principalContext is null || conflictingProfile ? null
            : instructionSelection.Policy ?? (principalContext.PrincipalCode == QdosInstructionExtractionPolicy.SupportedPrincipalCode
                ? extractionPolicies.ForPrincipal(principalContext.PrincipalCode) : null);
        var instructionRead = instructionSelection.InstructionContent.Count > 0
            ? readResult with
            {
                Content = instructionSelection.InstructionContent,
                Companions = CompanionContent(readResult, instructionSelection.InstructionContent)
            }
            : principalContext?.PrincipalCode == QdosInstructionExtractionPolicy.SupportedPrincipalCode
                ? readResult
                : readResult with { Content = PrincipalMailRoutePolicy.CurrentInstructionContent(readResult).ToArray() };
        // Every mail message leaves with a decision, so staff can correct one no
        // policy classified; an uploaded or API file without a route keeps none.
        var mailClassificationDecision = retainedClassification
            ?? EvaluateMailClassification(
                readResult,
                conflictingProfile ? null : principalContext?.PrincipalCode,
                instructionSelection.InstructionContent)
            ?? (mailRouteDecision is null
                ? null
                : MailClassificationResult.NoPolicy("No classification policy ran for the accepted mail route."));
        var caseMatchDecision = await caseMatchEvaluator.ExecuteAsync(
            instructionRead,
            extractionPolicy is null ? null : mailRouteDecision,
            cancellationToken);
        // A candidate label names its retained source asset, not a page: every
        // page from one PDF carries that asset label. This is the same
        // source-identity distinction enforced by the OCR scheduler and
        // retained-instruction analysis. OCR can resolve one scanned source;
        // more than one requires a staff decision rather than a merged result.
        var requiresExplicitMultiSourceScanReview = readResult.RequiresOcr
            && sourceChannel is IntakeSourceChannel.Mailbox or IntakeSourceChannel.ManualUpload
            && readResult.ScannedPdfPages.Select(candidate => candidate.SourceLabel)
                .Distinct(StringComparer.Ordinal).Skip(1).Any();
        if (principalContext is null)
        {
            if (requiresExplicitMultiSourceScanReview)
            {
                return new(
                    IntakeDecision.NeedsSorting,
                    "Instructions with more than one scanned source require staff review.",
                    readerEvidence,
                    [],
                    null,
                    [],
                    null,
                    null,
                    null,
                    null,
                    mailRouteDecision,
                    mailClassificationDecision,
                    caseMatchDecision);
            }

            if (readResult.RequiresOcr)
            {
                return new(
                    IntakeDecision.OcrRequired,
                    "Readable content is insufficient to establish a principal and scanned PDF pages require OCR.",
                    readerEvidence,
                    [],
                    null,
                    [],
                    "ocr_required",
                    "The PDF appears to contain scanned pages without enough embedded text for review.",
                    null,
                    null,
                    mailRouteDecision,
                    mailClassificationDecision,
                    caseMatchDecision);
            }

            return new(
                IntakeDecision.NeedsSorting,
                "Unrecognised Principal",
                readerEvidence,
                [],
                null,
                [],
                null,
                null,
                null,
                null,
                mailRouteDecision,
                mailClassificationDecision,
                caseMatchDecision);
        }

        if (extractionPolicy is null)
        {
            if (requiresExplicitMultiSourceScanReview && !conflictingProfile)
            {
                return new(
                    IntakeDecision.NeedsSorting,
                    "Instructions with more than one scanned source require staff review.",
                    readerEvidence,
                    [],
                    null,
                    [],
                    null,
                    null,
                    null,
                    null,
                    mailRouteDecision,
                    mailClassificationDecision,
                    caseMatchDecision);
            }

            return new(
                readResult.RequiresOcr && !conflictingProfile ? IntakeDecision.OcrRequired : IntakeDecision.NeedsSorting,
                conflictingProfile
                    ? "The instruction profile conflicts with the established principal or another instruction."
                    : "No agreeing instruction profile was identified for the established principal.",
                readerEvidence, [], null, [],
                readResult.RequiresOcr && !conflictingProfile ? "ocr_required" : null,
                readResult.RequiresOcr && !conflictingProfile ? "Scanned instruction content requires OCR." : null,
                null, null, mailRouteDecision, mailClassificationDecision, caseMatchDecision);
        }

        var policyResult = extractionPolicy.Extract(
            instructionRead,
            new(receivedAtUtc),
            principalContext);
        EnsureConsistentPolicyResult(policyResult, principalContext);
        var (decision, reason, failureCode, failureReason) = policyResult.Applicability switch
        {
            InstructionPolicyApplicability.Applicable => (
                IntakeDecision.CaseCreated,
                "A definitive instruction was identified and is eligible for case allocation.",
                null,
                null),
            InstructionPolicyApplicability.Indeterminate when requiresExplicitMultiSourceScanReview => (
                IntakeDecision.NeedsSorting,
                "Instructions with more than one scanned source require staff review.",
                null,
                null),
            InstructionPolicyApplicability.Indeterminate when readResult.RequiresOcr => (
                IntakeDecision.OcrRequired,
                "Readable content is insufficient to decide which principal instruction policy applies.",
                "ocr_required",
                "The PDF appears to contain scanned pages without enough embedded text for review."),
            InstructionPolicyApplicability.NotApplicable or InstructionPolicyApplicability.Indeterminate => (
                IntakeDecision.NeedsSorting,
                "The readable content does not provide enough evidence to suggest a principal.",
                null,
                null),
            _ => throw new InvalidOperationException(
                $"Unknown instruction policy applicability value '{(int)policyResult.Applicability}'.")
        };
        if (caseMatchDecision is { Outcome: CaseMatchOutcome.Ambiguous }
            && decision == IntakeDecision.CaseCreated)
        {
            decision = IntakeDecision.NeedsSorting;
            reason = "Competing candidate cases match this message; the association requires manual sorting.";
        }
        if (decision == IntakeDecision.CaseCreated
            && mailClassificationDecision is not { CaseType: not null }
            && mailClassificationDecision is not { IsTriageRequest: true })
        {
            if (requiresExplicitMultiSourceScanReview)
            {
                decision = IntakeDecision.NeedsSorting;
                reason = "Instructions with more than one scanned source require staff review.";
            }
            else
            {
                decision = readResult.RequiresOcr ? IntakeDecision.OcrRequired : IntakeDecision.NeedsSorting;
                reason = "The current instruction does not identify one accepted work type.";
                if (readResult.RequiresOcr)
                {
                    failureCode = "ocr_required";
                    failureReason = "Scanned instruction content is required to establish the work type.";
                }
            }
        }
        // A classified Triage request is pre-case work, so it cannot start
        // automatic Case allocation. Only accepted-route evidence below may
        // additionally open a Triage; the Principal API supplies its own
        // declared evidence, while manual classification remains staff-held.
        if (mailClassificationDecision is { IsTriageRequest: true }
            && decision == IntakeDecision.CaseCreated)
        {
            decision = IntakeDecision.NeedsSorting;
            reason = "A Triage request is pre-case work; no case is created from it.";
        }

        var triageMatch = mailRouteDecision?.Disposition == MailRouteDisposition.Accepted
            ? AcceptedTriageMatchEvidence(mailClassificationDecision)
            : null;

        IntakeEvidence[] evidence = triageMatch is null
            ? [.. readerEvidence, .. policyResult.Evidence]
            : [.. readerEvidence, .. policyResult.Evidence, triageMatch];

        return new(
            decision,
            reason,
            evidence,
            policyResult.Fields,
            policyResult.InstructionDraft,
            policyResult.MissingFields,
            failureCode,
            failureReason,
            policyResult.PolicyKey,
            policyResult.PolicyVersion,
            mailRouteDecision,
            mailClassificationDecision,
            caseMatchDecision);
    }

    /// <summary>
    /// The whole-source document-carrier signal, or null when the source
    /// carries no recognised report, no PDF (operator, 22 October 2026) and
    /// no Word document.
    /// </summary>
    private static string? NonImageDocumentSignal(
        IntakeSourceReadResult readResult,
        VehicleCaptureDesignation capture) =>
        ThirdPartyReportProfiles.HasRecognizedNonImageDocument(readResult, capture)
            ? IntakeEvidenceSignals.RecognizedNonImageDocument
            : null;

    /// <summary>
    /// Persists a finite policy fact that prevents selected photographs from
    /// replacing the original document's known non-image route. The signal is
    /// deliberately separate from the decision and reason: those remain the
    /// assessment owner's explanation for staff.
    /// </summary>
    private static IntakeEvidence[] AppendImageAutomationBlockerEvidence(
        IReadOnlyList<IntakeEvidence> evidence,
        params string?[] signals)
    {
        var additions = signals
            .Where(signal => !string.IsNullOrWhiteSpace(signal))
            .Select(signal => new IntakeEvidence(
                IntakeEvidenceSource.SystemDefault,
                IntakeEvidenceStrength.Strong,
                IntakeEvidenceFinding.Information,
                signal!,
                "A known document role or instruction selection requires the original intake route."))
            .ToArray();
        return additions.Length == 0 ? [.. evidence] : [.. evidence, .. additions];
    }

    /// <summary>
    /// The accepted Triage match, derived from the route's own classification
    /// decision rather than from a separate matcher.
    /// </summary>
    /// <remarks>
    /// Triage begins when "the exact accepted route policy
    /// classifies a Principal request as an assessment request" (see
    /// docs/product/intake.md), and the route policy is the only owner of message-type classification.
    /// A second matcher asking the same question was therefore a duplicate
    /// owner, and the only implementation it ever had was the null one — so
    /// the gate downstream could never pass and no Triage was ever created
    /// from intake.
    ///
    /// The source is <see cref="IntakeEvidenceSource.SystemDefault"/> because
    /// this finding is a policy judgement over the whole message, not a value
    /// lifted from one part of it; which tell fired is carried precisely by
    /// the detail and by the recorded classification decision itself.
    /// </remarks>
    private static IntakeEvidence? AcceptedTriageMatchEvidence(
        MailClassificationResult? classification) =>
        MailTriageMatch.Evidence(classification);

    /// <summary>
    /// Classification belongs to the established Principal — the accepted
    /// route's Principal. A Principal API submission never reaches here: its
    /// Principal declares the instruction's type rather than having it read.
    /// </summary>
    private MailClassificationResult? EvaluateMailClassification(
        IntakeSourceReadResult readResult,
        string? principalCode,
        IReadOnlyList<IntakeContentFragment> instructionContent)
    {
        if (principalCode is null)
        {
            return null;
        }

        var policy = mailClassificationPolicies.SingleOrDefault(candidate =>
            string.Equals(
                candidate.PrincipalCode,
                principalCode,
                StringComparison.Ordinal));
        if (policy is null)
        {
            return null;
        }

        var result = policy.Classify(readResult, instructionContent);
        EnsureConsistentClassificationResult(result);
        return result;
    }

    /// <summary>
    /// A Principal API source is bound to the Principal whose credential
    /// submitted it: the binding is the retained submission record,
    /// found by the member's source identity, never inferred from the
    /// content or a sender. A source without a binding fails closed to
    /// sorting.
    /// </summary>
    private Task<PrincipalSubmissionBinding?> FindPrincipalBindingAsync(
        IntakeSourceIdentity sourceIdentity,
        CancellationToken cancellationToken) =>
        principalSubmissionBindings is null
            ? Task.FromResult<PrincipalSubmissionBinding?>(null)
            : principalSubmissionBindings.FindAsync(sourceIdentity, cancellationToken);

    /// <summary>
    /// The assessment for a submission whose Principal declared its instruction.
    /// Nothing is extracted: the values are the ones the authenticated
    /// Principal stated, and they are recorded as review fields carrying
    /// <see cref="IntakeEvidenceSource.PrincipalDeclaration"/> so the case shows
    /// where each came from.
    ///
    /// This is a substitution, not a second pipeline. Everything downstream —
    /// allocation, Triage creation, custody, action history, the durable Worker
    /// path — runs exactly as it does for an e-mail instruction.
    /// </summary>
    private static IntakeAssessment DeclaredAssessment(
        PrincipalSubmissionBinding binding,
        IReadOnlyList<IntakeEvidence> readerEvidence,
        CaseMatchEvaluationResult? caseMatchDecision)
    {
        var instruction = binding.Instruction;
        var isTriage = instruction.CaseType == CaseType.Triage;
        var draft = instruction.Draft with
        {
            SuggestedPrincipalCode = CasePrincipalCode.Normalize(binding.PrincipalCode)
        };
        var fields = PrincipalInstructionPolicy.ReviewFields(draft, instruction);
        var missingFields = InstructionDraftCompleteness.MissingFieldNames(draft);
        IntakeEvidence[] evidence = isTriage
            ?
            [
                .. readerEvidence,
                PrincipalInstructionPolicy.DeclarationEvidence(instruction.CaseType),
                PrincipalInstructionPolicy.TriageEvidence()
            ]
            : [.. readerEvidence, PrincipalInstructionPolicy.DeclarationEvidence(instruction.CaseType)];

        // The identity-critical field, the vehicle registration, is the only
        // one that may withhold a reference; a missing claimant name or claim
        // number, like ordinary detail, leaves the case Not ready exactly as it
        // does for an e-mail.
        var missingIdentity = InstructionDraftCompleteness.MissingIdentityCriticalFieldNames(draft);
        var decision = missingIdentity.Count > 0 || isTriage
            ? IntakeDecision.NeedsSorting
            : IntakeDecision.CaseCreated;
        var reason = missingIdentity.Count > 0
            ? $"The declared instruction does not identify the vehicle: {string.Join(", ", missingIdentity)}."
            : isTriage
                ? "A Triage request is pre-case work; no case is created from it."
                : "The authenticated Principal declared a definitive instruction.";
        return new(
            decision,
            reason,
            evidence,
            fields,
            draft,
            missingFields,
            null,
            null,
            PrincipalInstructionPolicy.PolicyKey,
            PrincipalInstructionPolicy.PolicyVersion,
            // No mail route and no mail classification apply to a declared
            // instruction; the case-match decision is now recorded even when it
            // is NoMatch or NoKeys, so the receipt carries the evidence that
            // the existing-Case check ran.
            null,
            null,
            caseMatchDecision);
    }

    // Narrowing the extraction input to the selected instruction
    // document, and that silently dropped every fact only the accompanying
    // third-party engineer report states — production QDOS cases stopped
    // carrying a mileage. The submission's other current documents travel
    // alongside as companions instead, split on the same document identity
    // the selector groups by, so a policy's report grammar can read them
    // while no labelled instruction field ever comes from one.
    private static IReadOnlyList<IntakeContentFragment> CompanionContent(
        IntakeSourceReadResult readResult,
        IReadOnlyList<IntakeContentFragment> selected)
    {
        var selectedDocuments = selected
            .Select(fragment => InstructionExtractionPolicySelector.DocumentIdentity(fragment.SourceLabel))
            .ToHashSet(StringComparer.Ordinal);
        return
        [
            .. PrincipalMailRoutePolicy.CurrentInstructionContent(readResult)
                .Where(fragment => !selectedDocuments.Contains(
                    InstructionExtractionPolicySelector.DocumentIdentity(fragment.SourceLabel)))
        ];
    }

    private static EstablishedPrincipalContext? EstablishPrincipalContext(
        MailRouteEvaluationResult? mailRouteDecision) =>
        mailRouteDecision is
        {
            Disposition: MailRouteDisposition.Accepted,
            SelectedRoute: { } route
        }
            ? new(route.PrincipalCode, mailRouteDecision.PolicyKey, mailRouteDecision.PolicyVersion)
            : null;

    // A staff-uploaded file has no trusted transport route: an embedded email
    // sender is part of the file, not the channel identity. A uniquely selected
    // document profile can nevertheless propose its own principal so staff can
    // review and explicitly accept the retained draft. This does not create a
    // mail-route result and manual uploads remain excluded from automatic
    // allocation by AllocateIntake.
    private static EstablishedPrincipalContext? EstablishManualUploadPrincipalContext(
        IntakeSourceChannel sourceChannel,
        InstructionPolicySelection selection) =>
        sourceChannel == IntakeSourceChannel.ManualUpload
        && selection is
        {
            Outcome: InstructionPolicySelectionOutcome.Selected,
            Policy: { } policy
        }
        && policy is IInstructionDocumentProfile profile
            ? new(policy.PrincipalCode, profile.DocumentProfileKey, profile.DocumentProfileVersion)
            : null;

    private static void EnsureConsistentClassificationResult(MailClassificationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(result.Predicates);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.Reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.PolicyKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(result.PolicyVersion);

        if (result.Predicates.Any(predicate =>
                string.IsNullOrWhiteSpace(predicate.Key)
                || string.IsNullOrWhiteSpace(predicate.Detail))
            || result.Predicates
                .Select(predicate => predicate.Key)
                .Distinct(StringComparer.Ordinal)
                .Count() != result.Predicates.Count)
        {
            throw new InvalidOperationException(
                "The mail-classification policy returned incomplete or duplicate predicate evidence.");
        }

        var consistent = result.Outcome switch
        {
            MailClassificationOutcome.Classified => result.Category is not null,
            MailClassificationOutcome.Unclassified => result.Category is null,
            _ => false
        };
        if (!consistent)
        {
            throw new InvalidOperationException(
                "The mail-classification outcome is inconsistent with its category.");
        }
    }

    private async Task<MailRouteEvaluationResult?> EvaluateMailRouteAsync(
        IntakeSourceReadResult readResult,
        IntakeSourceChannel sourceChannel,
        InstructionPolicySelection instruction,
        CancellationToken cancellationToken)
    {
        // A Principal API submission's route identity is its credential, and a
        // manual upload awaits a staff decision. Sender metadata inside either
        // submitted file is not a channel route identity.
        if (sourceChannel is IntakeSourceChannel.PrincipalApi or IntakeSourceChannel.ManualUpload)
        {
            return null;
        }

        if (sourceChannel != IntakeSourceChannel.Mailbox
            && !readResult.TransportEvidence.Any(item =>
                item.Source == IntakeEvidenceSource.Sender
                && item.SenderIdentityKind == IntakeSenderIdentityKind.Transport))
        {
            return null;
        }

        // No intermediary is accepted without a selected instruction profile.
        var intermediaries = instruction.Outcome == InstructionPolicySelectionOutcome.Selected
            ? await intermediaryRegistry.LoadAsync(cancellationToken)
            : null;
        var result = mailRoutePolicy.Evaluate(readResult, instruction, intermediaries);
        EnsureConsistentMailRouteResult(result);
        return result;
    }

    private static void EnsureConsistentMailRouteResult(MailRouteEvaluationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(result.Predicates);
        ArgumentNullException.ThrowIfNull(result.TransportIdentities);
        ArgumentNullException.ThrowIfNull(result.OriginalIdentities);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.Reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.PolicyKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(result.PolicyVersion);

        if (result.Predicates.Any(predicate =>
                string.IsNullOrWhiteSpace(predicate.Key)
                || string.IsNullOrWhiteSpace(predicate.Detail))
            || result.Predicates
                .Select(predicate => predicate.Key)
                .Distinct(StringComparer.Ordinal)
                .Count() != result.Predicates.Count)
        {
            throw new InvalidOperationException(
                "The mail-route policy returned incomplete or duplicate predicate evidence.");
        }

        if (result.TransportIdentities
                .Concat(result.OriginalIdentities)
                .Any(identity =>
                    string.IsNullOrWhiteSpace(identity.Address)
                    || string.IsNullOrWhiteSpace(identity.SourceLabel)))
        {
            throw new InvalidOperationException(
                "The mail-route policy returned incomplete sender identity evidence.");
        }
        if (result.EffectiveSender is { } effectiveSender
            && (string.IsNullOrWhiteSpace(effectiveSender.Address)
                || string.IsNullOrWhiteSpace(effectiveSender.SourceLabel)))
        {
            throw new InvalidOperationException(
                "The mail-route policy returned an incomplete effective sender identity.");
        }


        if (result.Disposition == MailRouteDisposition.Accepted)
        {
            if (result.SelectedRoute is null || result.EffectiveSender is null)
            {
                throw new InvalidOperationException(
                    "An accepted mail route requires a selected route and effective sender.");
            }
            if (!result.TransportIdentities
                    .Concat(result.OriginalIdentities)
                    .Any(identity =>
                        string.Equals(
                            identity.Address,
                            result.EffectiveSender.Address,
                            StringComparison.OrdinalIgnoreCase)
                        && string.Equals(
                            identity.SourceLabel,
                            result.EffectiveSender.SourceLabel,
                            StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    "The accepted mail-route effective sender is not present in its identity evidence.");
            }


            ArgumentException.ThrowIfNullOrWhiteSpace(result.SelectedRoute.RouteOwnerCode);
            ArgumentException.ThrowIfNullOrWhiteSpace(result.SelectedRoute.PrincipalCode);
            if (!Enum.IsDefined(result.SelectedRoute.Kind))
            {
                throw new InvalidOperationException("The selected mail-route kind is not recognized.");
            }

            return;
        }

        if (result.SelectedRoute is not null)
        {
            throw new InvalidOperationException(
                "A mail route that was not accepted cannot contain a selected route.");
        }

        if (!Enum.IsDefined(result.Disposition))
        {
            throw new InvalidOperationException("The mail-route disposition is not recognized.");
        }
    }

    private static void EnsureConsistentPolicyResult(
        InstructionExtractionResult policyResult,
        EstablishedPrincipalContext principalContext)
    {
        if (policyResult.Applicability == InstructionPolicyApplicability.Applicable
            && policyResult.InstructionDraft is null)
        {
            throw new InvalidOperationException(
                "The instruction extraction policy returned Applicable without an instruction draft.");
        }

        if (policyResult.Applicability is InstructionPolicyApplicability.NotApplicable
                or InstructionPolicyApplicability.Indeterminate
            && policyResult.InstructionDraft is not null)
        {
            throw new InvalidOperationException(
                $"The instruction extraction policy returned {policyResult.Applicability} with an instruction draft.");
        }

        if (policyResult.InstructionDraft is { } draft
            && !string.Equals(
                draft.SuggestedPrincipalCode,
                principalContext.PrincipalCode,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The instruction draft principal does not match the established principal.");
        }
    }

    private async Task<StoredContent> StoreAsync(
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        var contentHash = Convert.ToHexString(SHA256.HashData(content.Span));
        try
        {
            return new(content, contentHash, await artifactStore.StoreAsync(contentHash, content, cancellationToken));
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            throw new IntakeArtifactRetentionException(exception);
        }
    }

    private static IntakeAssetRecord AssetRecord(IntakeAssetCandidate candidate, StoredContent stored) =>
        new(
            Guid.NewGuid(),
            candidate.SourceLabel,
            Path.GetFileName(candidate.FileName),
            candidate.MediaType,
            candidate.Kind,
            candidate.Disposition,
            candidate.Content.Length,
            stored.ContentHash,
            stored.StorageKey,
            candidate.PageNumber,
            candidate.Bounds,
            candidate.WidthPixels,
            candidate.HeightPixels);

    private readonly record struct StoredContent(
        ReadOnlyMemory<byte> Content,
        string ContentHash,
        string StorageKey);

    private sealed record IntakeAssessment(
        IntakeDecision Decision,
        string DecisionReason,
        IReadOnlyList<IntakeEvidence> Evidence,
        IReadOnlyList<InstructionReviewField> Fields,
        InstructionDraft? InstructionDraft,
        IReadOnlyList<string> MissingFields,
        string? FailureCode,
        string? FailureReason,
        string? ExtractionPolicyKey,
        int? ExtractionPolicyVersion,
        MailRouteEvaluationResult? MailRouteDecision,
        MailClassificationResult? MailClassificationDecision = null,
        CaseMatchEvaluationResult? CaseMatchDecision = null)
    {
        public static IntakeAssessment Failure(
            IntakeDecision decision,
            string decisionReason,
            string failureCode,
            string failureReason,
            IReadOnlyList<IntakeEvidence> evidence) =>
            new(decision, decisionReason, evidence, [], null, [], failureCode, failureReason, null, null, null);
    }
}
