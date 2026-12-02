using System.Security.Cryptography;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Notifications;

namespace Pegasus.Core.ImageIntake;

/// <summary>
/// What one automation pass concluded about a receipt.
/// </summary>
/// <param name="Receipt">The receipt's state after this pass.</param>
/// <param name="GroupPending">
/// True only when <paramref name="Receipt"/> is a member of a submission
/// group whose own outcome did not complete this pass — the group is still
/// waiting on sibling members/recognition, or this receipt's own
/// registration attempt lost a transient concurrency race. Always false for
/// the non-group path and for a group that resolved to a legitimate terminal
/// outcome (no usable or ambiguous VRM, technical failure), which are
/// unchanged Unidentified scope. What the caller does with a pending outcome is
/// owned by <c>ProcessQueuedIntake.ApplyImageIntakeAutomationAsync</c>.
/// </param>
/// <param name="AssociatedCase">
/// True when the images were filed on an existing Case without registering an
/// Image intake (operator, 11 October 2026): the caller promotes the receipt's
/// evidence to that Case.
/// </param>
/// <param name="AwaitingStaffDecision">
/// True when a manual upload matched one or more existing Cases and waits for
/// staff to choose a destination: nothing is registered, held or made
/// Unidentified while it waits.
/// </param>
/// <param name="WaitsInNoCaseFound">
/// True when an e-mail carries a vehicle-capture document whose printed
/// registration no Case holds: it waits in No Case Found with its
/// photographs, so the caller registers nothing for it, not even an
/// Unidentified item, and Register images, Link to case and the classifier
/// agent's Pre-Pegasus case stay available on it.
/// </param>
/// <param name="GroupReading">
/// The submission group as this pass read it, when the group resolved
/// Unidentified (<paramref name="UnidentifiedGroup"/> is the whole group) or
/// is still pending (<paramref name="GroupPending"/>): what
/// <see cref="RegisterUnidentifiedSubmissionGroup"/> holds before the group
/// registers, whether the routing resolved it or the sweep's escape closed
/// it, so neither the group nor a member it read is read again for it.
/// </param>
public sealed record ImageIntakeAutomationOutcome(
    IntakeReceipt Receipt,
    bool GroupPending = false,
    RegisterUnidentifiedRequest? UnidentifiedGroup = null,
    bool AssociatedCase = false,
    bool AwaitingStaffDecision = false,
    ImageIntakeGroupReading? GroupReading = null,
    bool WaitsInNoCaseFound = false);

/// <summary>
/// A submission group as one automation pass read it: the group, the member
/// receipts the pass read, in ordinal order, and the members whose receipts
/// it did not read. A member whose receipt the pass looked for and did not
/// find is in neither: it has nothing to hold.
/// </summary>
public sealed record ImageIntakeGroupReading(
    IntakeSubmissionGroup Group,
    IReadOnlyList<IntakeReceipt> Receipts,
    IReadOnlyList<IntakeSubmissionGroupMember> Unread);

/// <summary>
/// The post-persistence intake hook for image-only material: scan every
/// retained image, record every outcome, and — at the provisional bar —
/// automatically file mailed images on the one unambiguous eligible Case, hold
/// a manual upload that matched Cases for a staff destination, or register the
/// Image intake (operator, 11 October 2026). Never blocks or fails intake:
/// every failure leaves the receipt exactly as the pipeline decided it.
/// </summary>
public interface IImageIntakeAutomation
{
    Task<ImageIntakeAutomationOutcome> ApplyAsync(IntakeReceipt receipt, CancellationToken cancellationToken);

    /// <summary>
    /// The one registration an e-mail's photographs read for mail linking:
    /// those inside its PDF, text layer or images only, and those attached
    /// beside it. It also reads a photos-only e-mail the pipeline classified
    /// ("Also photos-only mail"). Null when the e-mail is neither, or
    /// its photographs read none or disagree.
    /// </summary>
    Task<string?> ReadMailedPhotographsAsync(IntakeReceipt receipt, CancellationToken cancellationToken);
}

public sealed class ImageIntakeAutomation(
    IVrmRecognitionEngine engine,
    IVrmSuggestionStore suggestionStore,
    IIntakeArtifactStore artifactStore,
    IImageIntakeOriginResolver originResolver,
    IImageIntakeStore imageIntakeStore,
    IRegisterImageIntake registerImageIntake,
    IImageIntakeCaseCandidates caseCandidates,
    IIntakeReceiptQueries receiptQueries,
    IImageIntakeCasePairing casePairing,
    TimeProvider timeProvider,
    IAutomaticCaseAssociationStore associationStore,
    IIntakeSubmissionGroupStore? groupStore = null,
    ICaseStaffNotifier? caseNotifier = null,
    RecordedVehicleCaptureReading? captureReadings = null,
    Pegasus.Core.Triage.ITriageQueries? triageQueries = null) : IImageIntakeAutomation
{
    public const string ActorId = "image-intake-automation";
    public const string MatchPolicyKey = "image_registration_match";
    public const int MatchPolicyVersion = 1;
    private const string SystemActor = "system-worker:" + ActorId;

    public async Task<ImageIntakeAutomationOutcome> ApplyAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (ImageIntakeLifecycleRules.IsPhotographReadEligible(receipt))
        {
            // An e-mail's photographs were read before mail linking.
            return receipt.SourceIdentity.Channel == IntakeSourceChannel.ManualUpload
                ? await ReadFiledUploadPhotographsAsync(receipt, cancellationToken)
                : new(receipt);
        }

        if (ImageIntakeLifecycleRules.IsTriageRequestPhotographReadEligible(receipt))
        {
            // After Triage opening, on the first pass and on replay alike, so
            // a request that opened its Triage is known and not read.
            await ReadTriageRequestPhotographsAsync(receipt, cancellationToken);
            return new(receipt);
        }

        if (receipt.SourceIdentity.Channel == IntakeSourceChannel.PhotoCapture)
        {
            return await ApplyPhotoCaptureAsync(receipt, cancellationToken);
        }

        if (!ImageIntakeLifecycleRules.IsImageAutomationEligible(receipt)
            || receipt.Decision is not (IntakeDecision.NeedsSorting or IntakeDecision.ImageIntakeRegistered))
        {
            return new(receipt);
        }

        var existing = await imageIntakeStore.GetByOriginReceiptAsync(receipt.Id, cancellationToken);
        if (existing is not null)
        {
            try
            {
                // A policy re-evaluation recomputes the decision without
                // knowledge of the permanent registration; re-assert it.
                await imageIntakeStore.EnsureRegisteredReceiptDecisionAsync(
                    receipt.Id,
                    cancellationToken);
                await casePairing.PairRegisteredReceiptAsync(receipt.Id, cancellationToken, existing);
                return new(await receiptQueries.GetAsync(receipt.Id, cancellationToken) ?? receipt);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                return new(receipt);
            }
        }

        if (groupStore is not null)
        {
            var groupOutcome = await TryApplyGroupAsync(receipt, cancellationToken);
            if (groupOutcome is not null)
            {
                return groupOutcome;
            }
        }

        if (await PrintedRegistrationAsync(receipt, cancellationToken) is { } printed)
        {
            // A capture PDF prints the vehicle's registration; its photographs
            // pair on that, never on plate reads, and with no
            // Case holding it nothing registers.
            return await TryRegisterAndAssociateAsync(
                receipt,
                printed,
                [],
                cancellationToken,
                isPrinted: true) ?? new(receipt);
        }

        var suggestions = await ScanAsync(receipt, cancellationToken);
        if (suggestions.Any(suggestion => suggestion.Outcome is
                VrmRecognitionOutcomeKind.TechnicalFailure
                or VrmRecognitionOutcomeKind.Unavailable))
        {
            // A single PDF can carry several photographs. A readable plate
            // on one does not make a failed recognition on another harmless:
            // the whole evidence set remains technically incomplete and is
            // handed to staff with that explicit reason.
            return new(receipt, UnidentifiedGroup:
                BuildTechnicalFailureRegistrationRequest(receipt));
        }
        var confidentRegistrations = VrmRecognitionProvisionalBar.DistinctAcceptedRegistrations(suggestions);
        if (confidentRegistrations.Length > VrmRecognitionProvisionalBar.RequiredDistinctRegistrations)
        {
            // A standalone PDF is still a set of photographs. Conflicting
            // confident reads must be visible as an identification conflict,
            // not collapsed to the generic no-readable-identification route.
            return new(receipt, UnidentifiedGroup:
                BuildConflictingRegistrationRequest(receipt));
        }
        if (confidentRegistrations.Length
            != VrmRecognitionProvisionalBar.RequiredDistinctRegistrations)
        {
            return new(receipt);
        }

        var registration = confidentRegistrations[0];
        var updated = await TryRegisterAndAssociateAsync(
            receipt,
            registration,
            suggestions,
            cancellationToken);
        return updated ?? new(receipt);
    }

    /// <summary>
    /// A photo link's receipt: one with a Case already files through
    /// its declared destination and is not this automation's; one that is
    /// the origin of a registered Vehicle images record pairs as any origin
    /// does; one with no submission group yet waits for its capture to settle,
    /// registering and holding nothing; one in its batch's group routes with
    /// the group, every member reading as the registration its sender typed.
    /// </summary>
    private async Task<ImageIntakeAutomationOutcome> ApplyPhotoCaptureAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (receipt.Decision is not (IntakeDecision.NeedsSorting or IntakeDecision.ImageIntakeRegistered)
            || receipt.CurrentCaseId is not null)
        {
            return new(receipt);
        }

        var existing = await imageIntakeStore.GetByOriginReceiptAsync(receipt.Id, cancellationToken);
        if (existing is not null)
        {
            try
            {
                await imageIntakeStore.EnsureRegisteredReceiptDecisionAsync(receipt.Id, cancellationToken);
                await casePairing.PairRegisteredReceiptAsync(receipt.Id, cancellationToken, existing);
                return new(await receiptQueries.GetAsync(receipt.Id, cancellationToken) ?? receipt);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                return new(receipt);
            }
        }

        if (groupStore is null)
        {
            return new(receipt, GroupPending: true);
        }

        return await TryApplyGroupAsync(receipt, cancellationToken) ?? new(receipt, GroupPending: true);
    }

    /// <summary>
    /// A lone manual upload filed as a file whose photographs are still read:
    /// every selected photograph gets its
    /// durable recognition outcome, and the upload's destination query turns
    /// one confident read into Case suggestions for staff to confirm.
    /// Nothing routes here: no registration, no association and no
    /// Unidentified item. A member of a multi-file batch is left to the
    /// group's own rule, which never scans a non-image member.
    /// </summary>
    private async Task<ImageIntakeAutomationOutcome> ReadFiledUploadPhotographsAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (groupStore is not null
            && await groupStore.FindForMemberSourceAsync(receipt.SourceIdentity, cancellationToken)
                is { HasSiblingMembers: true })
        {
            return new(receipt);
        }

        await ScanAsync(receipt, cancellationToken);
        return new(receipt);
    }

    /// <summary>
    /// A Triage request that opened no Triage has its photographs read and
    /// every read recorded, for the classifier agent. Nothing is returned:
    /// the read feeds neither mail linking nor Triage opening. Without a
    /// Triage read to ask, it is not read.
    /// </summary>
    private async Task ReadTriageRequestPhotographsAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (triageQueries is null
            || await triageQueries.GetByOriginReceiptAsync(receipt.Id, cancellationToken) is not null)
        {
            return;
        }

        await ScanAsync(
            receipt,
            ImageIntakeLifecycleRules.MailedPhotographCandidates(receipt),
            cancellationToken);
    }

    /// <summary>
    /// An e-mail filed as a file has the photographs inside its PDF read,
    /// those inside its Word document
    /// and those attached beside it,
    /// and so does a photos-only e-mail the pipeline
    /// classified ("Also photos-only mail"). Every photograph gets its
    /// durable recognition outcome; the one registration they agree on is a
    /// mail-linking signal. The read itself registers, links and holds
    /// nothing.
    /// </summary>
    public async Task<string?> ReadMailedPhotographsAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.SourceIdentity.Channel != IntakeSourceChannel.Mailbox
            || !(ImageIntakeLifecycleRules.IsPhotographReadEligible(receipt)
                || ImageIntakeLifecycleRules.IsPhotographOnlyMailReadEligible(receipt)))
        {
            return null;
        }

        // The selection keeps only the photographs among the candidates.
        var suggestions = await ScanAsync(
            receipt,
            ImageIntakeLifecycleRules.MailedPhotographCandidates(receipt),
            cancellationToken);
        return VrmRecognitionProvisionalBar.SingleAcceptedRegistration(suggestions);
    }

    private static RegisterUnidentifiedRequest BuildTechnicalFailureRegistrationRequest(
        IntakeReceipt receipt) => new(
            UnidentifiedOrigin.Receipt(receipt.Id),
            UnidentifiedReasonCode.TechnicalProcessingFailure,
            "image_recognition_failure",
            ActionActor.SystemWorker(ActorId),
            $"unidentified:image-receipt:{receipt.Id:N}:recognition-failure",
            receipt.ReceivedAtUtc)
        {
            SourceAssetId = IntakeFileIdentity.SourceAsset(receipt)?.Id
        };

    private static RegisterUnidentifiedRequest BuildConflictingRegistrationRequest(
        IntakeReceipt receipt) => new(
            UnidentifiedOrigin.Receipt(receipt.Id),
            UnidentifiedReasonCode.ConflictingIdentification,
            "conflicting_vrms",
            ActionActor.SystemWorker(ActorId),
            $"unidentified:image-receipt:{receipt.Id:N}:conflicting-vrms",
            receipt.ReceivedAtUtc)
        {
            SourceAssetId = IntakeFileIdentity.SourceAsset(receipt)?.Id
        };

    private async Task<ImageIntakeAutomationOutcome?> TryApplyGroupAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        var group = await groupStore!.FindForMemberSourceAsync(
            receipt.SourceIdentity,
            cancellationToken);
        if (PhotoCapture.PhotoCaptureIntakeRules.WaitsForSettle(receipt, group))
        {
            return new(receipt, GroupPending: true);
        }
        if (group?.Discard is not null)
        {
            // The durable manual discard terminalizes the submission without
            // deleting custody. It also shuts this route before a completed
            // queue replay can register or associate its retained images.
            return new(receipt);
        }
        if (group is null
            || (!group.HasSiblingMembers
                && group.Channel != IntakeSourceChannel.WhatsApp
                && !PhotoCapture.PhotoCaptureIntakeRules.UsesDeclaredRegistration(group)))
        {
            // Every manual upload is a submission group, but this
            // decision table scopes itself to a submission with more than
            // one member: a one-member group is a lone image and stays on
            // the single-image path below, whose exact-match candidate rule
            // (operator-directed 2026-08-03) differs from the group's, which
            // never associates while it routes.
            return null;
        }

        var members = group.Members.OrderBy(member => member.Ordinal).ToArray();
        if (members.Length < group.ExpectedMemberCount)
        {
            // Fewer member rows exist than the originating submission
            // declared: later files in the same batch are still being
            // staged. This is distinct from the per-row check below, which
            // can only see rows that already exist. Retriable, not terminal:
            // the caller must defer rather than fall back to Unidentified.
            return new(receipt, GroupPending: true, GroupReading: new(group, [], members));
        }

        var receipts = new List<IntakeReceipt>(members.Length);
        for (var index = 0; index < members.Length; index++)
        {
            var memberReceipt = await receiptQueries.FindBySourceIdentityAsync(
                new(
                    group.Channel,
                    GroupedIntakeMemberToken.Create(group.SubmissionToken, members[index].Ordinal)),
                cancellationToken);
            if (memberReceipt is null)
            {
                return new(receipt, GroupPending: true, GroupReading: new(group, receipts, members[(index + 1)..]));
            }

            receipts.Add(memberReceipt);
        }

        // A batch can mix vehicle images with known report/Triage/associated
        // material; only automation-eligible members run recognition or are
        // stamped by this registration. A member already registered by this
        // group remains in the evidence set for replay stability even after a
        // later association, so its identity cannot be split into a second
        // Image intake.
        // A photo link's batch carries the registration its sender typed:
        // every member, each a photograph, reads as that
        // registration and no plate is read.
        var declared = PhotoCapture.PhotoCaptureIntakeRules.UsesDeclaredRegistration(group);
        var imageReceipts = declared
            ? receipts.ToArray()
            : receipts
                .Where(memberReceipt =>
                    ImageIntakeLifecycleRules.IsImageAutomationEligible(memberReceipt)
                    || memberReceipt.Decision == IntakeDecision.ImageIntakeRegistered)
                .ToArray();

        var recognitions = new List<ImageIntakeGroupMemberRecognition>(imageReceipts.Length);
        var scans = new List<(IntakeReceipt Receipt, IReadOnlyList<ImageVrmSuggestion> Suggestions)>();
        foreach (var memberReceipt in declared ? [] : imageReceipts)
        {
            var suggestions = await ScanAsync(memberReceipt, cancellationToken);
            scans.Add((memberReceipt, suggestions));
            // Each selected photograph has an independent recognition result.
            // Do not collapse a receipt to its best read: two photographs in
            // one PDF can disagree, and that disagreement must route the
            // whole submission to Unidentified rather than hide one result.
            foreach (var suggestion in suggestions)
            {
                recognitions.Add(new(
                    memberReceipt.Id,
                    suggestion.Outcome is VrmRecognitionOutcomeKind.Suggested
                        or VrmRecognitionOutcomeKind.NoReadableResult
                        or VrmRecognitionOutcomeKind.TechnicalFailure
                        or VrmRecognitionOutcomeKind.Unavailable,
                    suggestion.Outcome,
                    suggestion.SuggestedRegistration,
                    suggestion.Confidence,
                    suggestion.FailureCode,
                    CouldNotBeRead: IntakeDecisionPolicy.CouldNotBeRead(memberReceipt.Decision)));
            }
            if (suggestions.Count == 0)
            {
                // A selected asset with no durable result is retriable, not a
                // no-readable-registration vote.
                recognitions.Add(new(
                    memberReceipt.Id,
                    IsTerminal: false,
                    VrmRecognitionOutcomeKind.NoReadableResult,
                    null,
                    null,
                    CouldNotBeRead: IntakeDecisionPolicy.CouldNotBeRead(memberReceipt.Decision)));
            }
        }

        if (declared)
        {
            foreach (var memberReceipt in imageReceipts)
            {
                recognitions.Add(new(
                    memberReceipt.Id,
                    IsTerminal: true,
                    VrmRecognitionOutcomeKind.Suggested,
                    group.DeclaredRegistration,
                    Confidence: 1d));
            }
        }

        var routing = ImageIntakeGroupRoutingPolicy.Evaluate(
            recognitions,
            imageReceipts.Length);
        if (routing.Decision is ImageIntakeGroupRoutingDecision.WaitingForMembers
            or ImageIntakeGroupRoutingDecision.WaitingForRecognition)
        {
            // Recognition has not finished for every member yet. Retriable,
            // not terminal.
            return new(receipt, GroupPending: true, GroupReading: new(group, receipts, []));
        }

        if (routing.Decision is ImageIntakeGroupRoutingDecision.RouteToUnidentified
            or ImageIntakeGroupRoutingDecision.TechnicalFailure
            || routing.NormalizedRegistration is null)
        {
            // No accepted VRM is available for ImageIntake registration. This
            // is a legitimate, resolved group outcome (not retriable): keep
            // the intact group available for Unidentified, including the
            // explicit conflicting_vrms outcome (Unidentified scope, unchanged).
            return new(
                receipt,
                UnidentifiedGroup: ImageIntakeGroupRoutingPolicy.BuildUnidentifiedRegistrationRequest(
                    group, routing.ReasonCode),
                GroupReading: new(group, receipts, []));
        }

        if (group.Channel == IntakeSourceChannel.ManualUpload)
        {
            // The eligible Cases serve only this wait: a group never
            // associates while it routes.
            var registrationCandidates = VrmRecognitionProvisionalBar.DistinctAcceptedRegistrations(recognitions);
            IReadOnlyList<ImageIntakeCaseCandidate> eligibleCases = registrationCandidates.Length == 1
                ? CaseAssociationEligibility.FormalCases(await caseCandidates.FindEligibleByRegistrationAsync(
                    registrationCandidates[0],
                    cancellationToken))
                : [];
            if (eligibleCases.Count >= 1 && MatchWaitIsOpen(group))
            {
                // A usable registration that matches existing Cases registers
                // nothing while staff decide
                // (operator, 11 October 2026); once staff have linked a member the
                // decision is theirs to finish, so it neither waits nor registers.
                if (receipts.Any(HasStaffAssociation))
                {
                    return new(receipt);
                }

                return new(receipt, AwaitingStaffDecision: true);
            }
        }

        // The group is the registration unit: exactly one
        // ImageIntake exists per submission group, registered once under a
        // group-scoped operation key, with every image-only member's receipt
        // moved to the registered decision against that one reference. A
        // group whose registration attempt loses a transient concurrency
        // race is not silently dropped — it is reported back as pending so
        // the caller defers it via the durable-work retry convention instead
        // of ever letting a member fall through to the instruction-fallback/
        // Unidentified path while the group could still resolve.
        var registered = await TryRegisterGroupAsync(
            group,
            imageReceipts[0],
            scans,
            routing,
            cancellationToken);

        var finalReceipt = await receiptQueries.GetAsync(receipt.Id, cancellationToken) ?? receipt;
        var pending = !registered && finalReceipt.Decision == IntakeDecision.NeedsSorting;
        return new(finalReceipt, pending, GroupReading: pending ? new(group, receipts, []) : null);

    }

    /// <summary>
    /// Registers the whole submission group as one ImageIntake. The group's
    /// primary member — its lowest-ordinal image-only member — carries the
    /// registration origin, and every racing sibling computes the same
    /// primary from the same durable membership, so the group-scoped
    /// operation key (<c>image-intake-register:group:{id}</c>) replays
    /// instead of duplicating no matter which member's work item runs it.
    /// The store moves every image-only member receipt to the registered
    /// decision in the registration transaction; the re-assert loop below
    /// covers the replay path (a straggler re-driven after the group already
    /// registered), whose probe returns the record without touching
    /// receipts.
    /// </summary>
    /// <remarks>
    /// No group associates a Case while it routes; it only registers its
    /// read. A manual submission keeps staff confirmation over the
    /// Case link, even where one photograph read a unique existing Case, so a
    /// match waits for staff before it gets here. A photo link's batch was
    /// matched at its settle with its Principal and typed date, which this
    /// path does not see, so it registers and its record pairs by those.
    /// </remarks>
    private async Task<bool> TryRegisterGroupAsync(
        IntakeSubmissionGroup group,
        IntakeReceipt primary,
        IReadOnlyList<(IntakeReceipt Receipt, IReadOnlyList<ImageVrmSuggestion> Suggestions)> scans,
        ImageIntakeGroupRoutingResult routing,
        CancellationToken cancellationToken)
    {
        var actor = ActionActor.SystemWorker(ActorId);
        try
        {
            var origin = await originResolver.ResolveOriginAsync(primary.Id, cancellationToken);
            if (origin is null)
            {
                return false;
            }

            var record = await registerImageIntake.ExecuteAsync(
                new(
                    origin,
                    routing.NormalizedRegistration!,
                    actor,
                    $"image-intake-register:group:{group.Id:N}",
                    "Automatic registration of the whole submission group from a confident vehicle-registration read on its retained image evidence.",
                    SubmissionGroupId: group.Id),
                cancellationToken);
            foreach (var (memberReceipt, suggestions) in scans)
            {
                await ConfirmUsedSuggestionsAsync(
                    suggestions,
                    record.NormalizedVehicleRegistration,
                    actor,
                    cancellationToken);
                if (memberReceipt.Decision == IntakeDecision.NeedsSorting)
                {
                    await imageIntakeStore.EnsureRegisteredReceiptDecisionAsync(
                        memberReceipt.Id,
                        cancellationToken);
                }
            }

            return true;
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return false;
        }
    }

    /// <summary>
    /// The one Case a confident read may register and associate against: an
    /// exact confirmed registration wins; otherwise a lone candidate
    /// completes a truncated read with its confirmed value. A printed
    /// registration is complete, so it matches exactly or not at all.
    /// Ambiguity of any kind resolves to none.
    /// </summary>
    private static ImageIntakeCaseCandidate? SelectAssociationTarget(
        IReadOnlyList<ImageIntakeCaseCandidate> unscoped,
        string read,
        Guid? principalId,
        bool isPrinted = false)
    {
        // Same Principal scope as the registered-target policy. No caller
        // knows a Principal at registration; the parameter keeps one rule.
        var candidates = ImageIntakeCasePairing.ScopeToPrincipal(unscoped, principalId);
        var exactMatches = candidates
            .Where(candidate => string.Equals(
                candidate.ConfirmedRegistration,
                read,
                StringComparison.Ordinal))
            .ToArray();
        if (exactMatches.Length == 1)
        {
            return exactMatches[0];
        }

        return !isPrinted && exactMatches.Length == 0 && candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// The registration a capture PDF on this receipt prints, as intake
    /// recorded it, or null. A lookup fault falls back to plate reads.
    /// </summary>
    private async Task<string?> PrintedRegistrationAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (captureReadings is null)
        {
            return null;
        }

        try
        {
            return (await captureReadings.FindAsync(receipt, cancellationToken))?.Registration;
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return null;
        }
    }

    private Task<IReadOnlyList<ImageVrmSuggestion>> ScanAsync(
        IntakeReceipt receipt,
        CancellationToken cancellationToken) =>
        ScanAsync(receipt, receipt.AssetRecords, cancellationToken);

    /// <summary>
    /// Reads the photographs selected from <paramref name="assets"/>, a subset
    /// of the receipt's retained assets.
    /// </summary>
    private async Task<IReadOnlyList<ImageVrmSuggestion>> ScanAsync(
        IntakeReceipt receipt,
        IEnumerable<IntakeAssetRecord> assets,
        CancellationToken cancellationToken)
    {
        // Recognition is re-triggered by every group event (a sibling member
        // arriving, a replay); without this, every trigger re-ran the ONNX
        // engine on every already-scanned member. A recorded suggestion for
        // the exact asset/content is a durable terminal outcome (recording
        // is idempotent by operation key, so there is at most one), so it is
        // reused rather than recomputed.
        var recordedByAsset = (await suggestionStore.ListForReceiptAsync(receipt.Id, cancellationToken))
            .ToDictionary(suggestion => suggestion.IntakeAssetId);
        var selectedAssets = InstructionEvidenceImages.Select(assets);
        var results = new List<ImageVrmSuggestion>(selectedAssets.Count);
        foreach (var asset in selectedAssets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (recordedByAsset.TryGetValue(asset.Id, out var recorded)
                && string.Equals(recorded.StorageKey, asset.StorageKey, StringComparison.Ordinal)
                && string.Equals(recorded.ContentHash, asset.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(recorded);
                continue;
            }

            var result = await RecognizeAsync(asset, cancellationToken);
            var best = VrmRecognitionProvisionalBar.OfferedCandidate(result.Candidates
                .Where(candidate => IsUsableRegistration(candidate.NormalizedRegistration))
                .ToArray());
            var draft = new ImageVrmSuggestionDraft(
                receipt.Id,
                asset.Id,
                asset.StorageKey,
                asset.ContentHash,
                result.EngineKey,
                result.EngineVersion,
                result.ModelHashes,
                best is null && result.Kind == VrmRecognitionOutcomeKind.Suggested
                    ? VrmRecognitionOutcomeKind.NoReadableResult
                    : result.Kind,
                best?.NormalizedRegistration,
                best?.Confidence,
                result.FailureCode,
                result.FailureReason,
                $"vrm-scan:{receipt.Id:N}:{asset.Id:N}");
            // Recognition is only a completed decision once its asset-scoped
            // outcome is durable. Omitting a failed write would let a later
            // photograph register the receipt from a partial evidence set;
            // propagate so durable intake retries the whole idempotent scan.
            results.Add(await suggestionStore.RecordAsync(draft, cancellationToken));
        }

        return results;
    }

    private async Task<VrmRecognitionResult> RecognizeAsync(
        IntakeAssetRecord asset,
        CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte>? bytes;
        try
        {
            bytes = await artifactStore.ReadAsync(asset.StorageKey, cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return Failure("artifact_read_failure", "The retained image could not be read.");
        }

        if (bytes is null)
        {
            return Failure("artifact_missing", "The retained image is no longer available.");
        }

        var contentHash = Convert.ToHexString(SHA256.HashData(bytes.Value.Span));
        if (!string.Equals(contentHash, asset.ContentHash, StringComparison.OrdinalIgnoreCase))
        {
            return Failure(
                "artifact_integrity_failure",
                "The retained image bytes no longer match their recorded hash.");
        }

        try
        {
            return await engine.RecognizeAsync(bytes.Value, cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return Failure("recognition_failure", "Vehicle-registration recognition failed for this image.");
        }

        static VrmRecognitionResult Failure(string code, string reason) => new(
            VrmRecognitionOutcomeKind.TechnicalFailure,
            [],
            "unavailable",
            "0",
            string.Empty,
            code,
            reason);
    }

    /// <summary>
    /// Whether a plate read may be recorded as a registration. A read that is
    /// digits alone, such as a taxi licence plate, never is.
    /// </summary>
    private static bool IsUsableRegistration(string registration) =>
        !string.IsNullOrWhiteSpace(registration)
        && registration.Length <= 20
        && registration.All(character =>
            char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character))
        && !registration.All(char.IsAsciiDigit);

    /// <summary>
    /// Whether a manual upload's matched Cases are still waiting for staff:
    /// not declined, and the group's escape window not yet closed.
    /// </summary>
    private static bool MatchWaitIsOpen(IntakeSubmissionGroup group) =>
        group.ImageMatchDeclined is null && !IntakeEscapeWindow.HasClosed(group);

    private static bool HasStaffAssociation(IntakeReceipt receipt) =>
        receipt.ManualAssociationActorKind == ActorKind.Staff;

    /// <summary>
    /// The legacy single-receipt registration path — a receipt that is not a
    /// member of any submission group. Group members never come through
    /// here: their whole group registers once via
    /// <see cref="TryRegisterGroupAsync"/>. A mailbox image whose confident
    /// read has one unambiguous Case is filed on that Case without an Image
    /// intake; a manual upload that matches Cases waits for staff.
    /// </summary>
    private async Task<ImageIntakeAutomationOutcome?> TryRegisterAndAssociateAsync(
        IntakeReceipt receipt,
        string read,
        IReadOnlyList<ImageVrmSuggestion> suggestions,
        CancellationToken cancellationToken,
        bool isPrinted = false)
    {
        var actor = ActionActor.SystemWorker(ActorId);
        // Candidate selection before registration: the case's
        // instruction-supplied registration is the registered identity,
        // never the incomplete read (operator-directed 2026-08-03).
        var candidates = receipt.CurrentCaseId is null
            ? CaseAssociationEligibility.FormalCases(
                await caseCandidates.FindEligibleByRegistrationAsync(read, cancellationToken))
            : [];
        var isManual = receipt.SourceIdentity.Channel == IntakeSourceChannel.ManualUpload;
        var target = isManual
            ? null
            : SelectAssociationTarget(candidates, read, principalId: null, isPrinted);
        if (target is not null)
        {
            // The images join the matched Case; no Image intake or Box folder
            // is made for them (operator, 11 October 2026).
            var reason = isPrinted
                ? $"Automatic association: the registration {read} printed on the capture document matches case {target.CaseReference}'s confirmed registration."
                : string.Equals(target.ConfirmedRegistration, read, StringComparison.Ordinal)
                ? $"Automatic association: the confident read {read} matches case {target.CaseReference}'s confirmed registration."
                : $"Automatic association: the confident read {read} matches case {target.CaseReference}'s confirmed registration with one character missing.";
            var association = await associationStore.AssociateFromMatchAsync(
                new(
                    receipt.Id,
                    target.CaseId,
                    MatchPolicyKey,
                    MatchPolicyVersion,
                    SystemActor,
                    $"image-case-association:{receipt.Id:N}",
                    reason),
                timeProvider.GetUtcNow(),
                cancellationToken);
            if (association == AutomaticCaseAssociationOutcome.Associated && caseNotifier is not null)
            {
                await caseNotifier.NotifyMailArrivalAsync(target.CaseId, receipt.Id, null, cancellationToken);
            }

            await ConfirmUsedSuggestionsAsync(suggestions, target.ConfirmedRegistration, actor, cancellationToken);
            return new(
                await receiptQueries.GetAsync(receipt.Id, cancellationToken) ?? receipt,
                AssociatedCase: true);
        }

        if (isManual && candidates.Count >= 1 && groupStore is not null
            && await groupStore.FindForMemberSourceAsync(receipt.SourceIdentity, cancellationToken)
                is { } group
            && MatchWaitIsOpen(group)
            && !HasStaffAssociation(receipt))
        {
            return new(receipt, AwaitingStaffDecision: true);
        }

        if (isPrinted && receipt.SourceIdentity.Channel == IntakeSourceChannel.Mailbox)
        {
            // A vehicle-capture document on mail, or a staff forward of it, is
            // images for an existing Case, never new work: with no Case
            // holding its printed registration the e-mail stays No Case Found
            // with its photographs, for staff to link or register and for the
            // classifier agent to read; no Image Intake is made for it and it
            // is not registered Unidentified either. A capture document staff
            // upload by hand falls through and registers like any other
            // upload, under the printed registration.
            return new(receipt, WaitsInNoCaseFound: true);
        }

        var origin = await originResolver.ResolveOriginAsync(receipt.Id, cancellationToken);
        if (origin is null)
        {
            return null;
        }

        var record = await registerImageIntake.ExecuteAsync(
            new(
                origin,
                read,
                actor,
                $"image-intake-register:{receipt.Id:N}",
                "Automatic registration from a confident vehicle-registration read on the retained image evidence."),
            cancellationToken);
        await ConfirmUsedSuggestionsAsync(
            suggestions,
            record.NormalizedVehicleRegistration,
            actor,
            cancellationToken);
        return new(await receiptQueries.GetAsync(receipt.Id, cancellationToken) ?? receipt);
    }

    private async Task ConfirmUsedSuggestionsAsync(
        IReadOnlyList<ImageVrmSuggestion> suggestions,
        string registration,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        foreach (var suggestion in suggestions)
        {
            if (suggestion.Disposition != ImageVrmSuggestionDisposition.Pending
                || suggestion.Outcome != VrmRecognitionOutcomeKind.Suggested
                || suggestion.SuggestedRegistration is null
                || !VrmRegistrationMatching.IsMatch(suggestion.SuggestedRegistration, registration)
                || suggestion.Confidence < VrmRecognitionProvisionalBar.MinimumAutomaticConfidence)
            {
                continue;
            }

            try
            {
                await suggestionStore.SetDispositionAsync(
                    new(
                        suggestion.Id,
                        ImageVrmSuggestionDisposition.Confirmed,
                        actor,
                        "The automatic registration used this confident read.",
                        $"vrm-confirm:{suggestion.Id:N}"),
                    cancellationToken);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                // Disposition is bookkeeping over an already-recorded
                // suggestion; a failure never blocks the registration.
            }
        }
    }
}
