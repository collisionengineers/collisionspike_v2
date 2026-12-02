using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Core.Custody;

namespace Pegasus.Core.ImageIntake;

public sealed class RegisterImageIntake(
    IImageIntakeStore store,
    ICommittedExternalWorkPublisher committedExternalWorkPublisher) : IRegisterImageIntake
{
    private readonly IImageIntakeStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<ImageIntakeRecord> ExecuteAsync(
        RegisterImageIntakeRequest request,
        CancellationToken cancellationToken)
    {
        ImageIntakeLifecycleRules.ValidateRegister(request);
        // Register images by hand is refused for a Principal API submission;
        // the system worker's automatic registration is not.
        IntakeChannelPolicy.RequireSortableBy(request.Actor, request.Origin.SourceIdentity);
        var replay = await _store.ProbeRegisterReplayAsync(request, cancellationToken);
        if (replay is not null)
        {
            return replay.Result;
        }

        var registered = await _store.RegisterAsync(request, cancellationToken);
        if (registered.PendingExternalWorkId is { } workItemId)
        {
            await committedExternalWorkPublisher.PublishAsync(workItemId, cancellationToken);
        }

        return registered;
    }
}

/// <summary>
/// Staff correct the as-read registration of a registered Image intake: the
/// store records the new registration and the correction in the record's
/// history, then pairing runs again on it. Pairing failing after the
/// correction is committed leaves the next reconciliation pass to retry it.
/// </summary>
public sealed class CorrectImageIntakeRegistration(
    IImageIntakeStore store,
    IImageIntakeCasePairing pairing)
{
    public async Task<ImageIntakeRecord> ExecuteAsync(
        CorrectImageIntakeRegistrationRequest request,
        CancellationToken cancellationToken)
    {
        ImageIntakeLifecycleRules.ValidateCorrectRegistration(request);
        var corrected = await store.CorrectRegistrationAsync(request, cancellationToken);
        await pairing.PairRegisteredReceiptAsync(corrected.Origin.ReceiptId, cancellationToken);
        return corrected;
    }
}

public static class ImageIntakeLifecycleRules
{
    /// <summary>
    /// Recording, replacing or clearing the known principal is casework, not a
    /// lifecycle transition, so it takes no operation key and no reason. A
    /// null principal is the `Not known` state and is accepted; only an empty
    /// identifier is rejected.
    /// </summary>
    public static void ValidateSetPrincipal(SetImageIntakePrincipalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor, nameof(request));
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        RequireId(request.ImageIntakeId, nameof(request.ImageIntakeId));
        if (request.PrincipalId == Guid.Empty)
        {
            throw new ArgumentException("A principal identifier cannot be empty.", nameof(request));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(request.ExpectedVersion);
    }

    /// <summary>
    /// Correcting the registration is a staff casework act on the record, the
    /// same right as the Principal; the registration is the normalised form
    /// <see cref="NormalizeRegistrationInput"/> produces.
    /// </summary>
    public static void ValidateCorrectRegistration(CorrectImageIntakeRegistrationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor, nameof(request));
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        RequireId(request.ImageIntakeId, nameof(request.ImageIntakeId));
        ValidateNormalizedRegistration(request.NormalizedVehicleRegistration);
        ArgumentOutOfRangeException.ThrowIfNegative(request.ExpectedVersion);
    }

    /// <summary>
    /// Merge is reached from the automatic pairing paths as well as a staff
    /// link, so it accepts the system worker on the same terms as automatic
    /// registration.
    /// </summary>
    public static void ValidateMerge(MergeImageInitiatedCaseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor, nameof(request));
        RequireRegistrationActor(request.Actor);
        RequireId(request.ImageIntakeId, nameof(request.ImageIntakeId));
        RequireId(request.CaseId, nameof(request.CaseId));
        ValidateOperation(request.OperationKey);
        RequireText(request.Reason, "A reason is required.", 500, nameof(request.Reason));
        ArgumentOutOfRangeException.ThrowIfNegative(request.ExpectedVersion);
    }

    /// <summary>
    /// Staff closure is always a reasoned casework decision — never automatic,
    /// so unlike merge it admits no system-worker actor.
    /// </summary>
    public static void ValidateClose(CloseImageInitiatedCaseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor, nameof(request));
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        RequireId(request.ImageIntakeId, nameof(request.ImageIntakeId));
        ValidateOperation(request.OperationKey);
        RequireText(request.Reason, "A reason is required.", 500, nameof(request.Reason));
        ArgumentOutOfRangeException.ThrowIfNegative(request.ExpectedVersion);
    }

    /// <summary>
    /// `Awaiting instruction` is the one state a transition may leave;
    /// `Merged into instruction case` and `Staff-closed` are permanent
    /// outcomes. Core owns which states are terminal — the store enforces it
    /// by calling this before it mutates the row.
    /// </summary>
    public static void RequireTransitionable(ImageInitiatedCaseState current)
    {
        if (current != ImageInitiatedCaseState.AwaitingInstruction)
        {
            throw new InvalidOperationException("A terminal Image-initiated Case cannot be changed.");
        }
    }

    private static void RequireId(Guid value, string parameterName)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("An identifier is required.", parameterName);
        }
    }
    /// <summary>
    /// Image evidence material: at least one selected photograph, no
    /// extracted instruction evidence and no recognised non-image document.
    /// The retained source can be an image, a PDF of photographs, or an email
    /// carrying photographs; it is preserved alongside the selected images and
    /// does not itself disqualify the route. A source carrying a recognised
    /// report, a PDF or a Word document is a document carrier, never Image
    /// Intake or Unidentified material; its photographs are still selected, so
    /// they are filed with it once its Case is matched.
    /// This is the one owner of the rule; the automation, intake surface and
    /// registration write path all consume it.
    /// </summary>
    public static bool IsImageOnlyMaterial(IntakeReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return receipt.InstructionDraft is null
            && receipt.Fields.Count == 0
            && !HasRecognizedNonImageDocument(receipt)
            && InstructionEvidenceImages.HasSelectedPhotographs(receipt);
    }

    /// <summary>
    /// A manual upload or an e-mail that is filed as a file and still carries
    /// photographs: a PDF with a text layer or images only, or a recognised
    /// report, whose selected photographs are vehicle images all the same.
    /// Its photographs are read for a
    /// registration: the upload offers the Cases the read matches, and
    /// on mail the plate its photographs read, inside the PDF or attached
    /// beside it, is a mail-linking signal. The file itself never
    /// registers an Image intake or an Unidentified item. A declared
    /// destination needs no identification.
    /// </summary>
    public static bool IsPhotographReadEligible(IntakeReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return receipt.SourceIdentity.Channel is IntakeSourceChannel.ManualUpload or IntakeSourceChannel.Mailbox
            && receipt.CurrentCaseId is null
            && !receipt.HasDeclaredDestination
            && receipt.Decision == IntakeDecision.NeedsSorting
            && receipt.InstructionDraft is null
            && HasRecognizedNonImageDocument(receipt)
            && InstructionEvidenceImages.HasSelectedPhotographs(receipt)
            && IsSupportedImageEvidenceSource(receipt.MediaType);
    }

    /// <summary>
    /// An e-mail that carries photographs instead of a PDF and that the
    /// pipeline classified ("Also photos-only mail"): no recognised document, no Case and no instruction draft, with
    /// a category, so it is not the Unclassified mail image automation reads
    /// (<see cref="IsImageAutomationEligible"/>). Its photographs are read as
    /// a filed e-mail's are, and the plate they agree on is a mail-linking
    /// signal. A Triage request is
    /// <see cref="IsTriageRequestPhotographReadEligible"/>'s, which only
    /// records.
    /// </summary>
    public static bool IsPhotographOnlyMailReadEligible(IntakeReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return receipt.SourceIdentity.Channel == IntakeSourceChannel.Mailbox
            && receipt.CurrentCaseId is null
            && !receipt.HasDeclaredDestination
            && receipt.Decision == IntakeDecision.NeedsSorting
            && receipt.InstructionDraft is null
            && receipt.MailClassificationDecision is { IsClassified: true }
            && !ProcessIntake.IsTriageRequest(receipt)
            && !HasRecognizedNonImageDocument(receipt)
            && HasMailedPhotographs(receipt)
            && IsSupportedImageEvidenceSource(receipt.MediaType);
    }

    /// <summary>
    /// A Triage request with no Case whose e-mail carries photographs: they
    /// are read and the reads recorded, for the classifier agent to open the
    /// Triage with the agreed read. The read
    /// feeds neither mail linking nor Triage opening; the pipeline still
    /// leaves the request in No Case Found. A request that opened its
    /// Triage is not read; the caller asks, since the receipt does not say.
    /// </summary>
    public static bool IsTriageRequestPhotographReadEligible(IntakeReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return receipt.SourceIdentity.Channel == IntakeSourceChannel.Mailbox
            && receipt.CurrentCaseId is null
            && ProcessIntake.IsTriageRequest(receipt)
            && HasMailedPhotographs(receipt);
    }

    /// <summary>
    /// The assets an e-mail's photograph read selects from: the images the
    /// reader took from a PDF's pages or from a Word document,
    /// (a set of photographs is saved as a .docx as readily as a PDF),
    /// and the attachments. An image in the e-mail's body is not among them.
    /// </summary>
    internal static IEnumerable<IntakeAssetRecord> MailedPhotographCandidates(IntakeReceipt receipt) =>
        receipt.AssetRecords.Where(asset =>
            asset.Kind is IntakeAssetKind.EmbeddedImage or IntakeAssetKind.Attachment);

    private static bool HasMailedPhotographs(IntakeReceipt receipt) =>
        InstructionEvidenceImages.Select(MailedPhotographCandidates(receipt)).Count != 0;

    private static bool HasRecognizedNonImageDocument(IntakeReceipt receipt) =>
        receipt.Evidence.Any(item =>
            item is
            {
                Source: IntakeEvidenceSource.SystemDefault,
                Finding: IntakeEvidenceFinding.Information,
                Signal: IntakeEvidenceSignals.RecognizedNonImageDocument
            });

    /// <summary>
    /// The narrower automatic route for image evidence. A photograph does not
    /// supersede a known instruction/report/triage or an established Case
    /// association, and only direct image, PDF and email sources are admitted.
    /// This keeps an incidental photograph in arbitrary office material from
    /// changing its normal intake destination.
    /// </summary>
    public static bool IsImageAutomationEligible(IntakeReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!IsImageOnlyMaterial(receipt)
            || receipt.CurrentCaseId is not null
            || ProcessIntake.IsTriageRequest(receipt)
            || receipt.Evidence.Any(item =>
                item is
                {
                    Source: IntakeEvidenceSource.SystemDefault,
                    Finding: IntakeEvidenceFinding.Information,
                    Signal: IntakeEvidenceSignals.AmbiguousInstructionSelection
                        or IntakeEvidenceSignals.ConflictingInstructionSelection
                        or IntakeEvidenceSignals.IncompleteRead
                })
            || !IsSupportedImageEvidenceSource(receipt.MediaType))
        {
            return false;
        }

        return receipt.MailClassificationDecision is not { } classification
            || classification.Outcome == MailClassificationOutcome.Unclassified;
    }

    /// <summary>
    /// The staff registration route: unlinked image-only material with no mail
    /// category. A New instruction, Triage
    /// request or Cancellation is not registered as images. Automation never
    /// widens to it; staff offer and run it.
    /// </summary>
    public static bool IsImageRegistrationEligible(IntakeReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return receipt.CurrentCaseId is null
            && IsImageOnlyMaterial(receipt)
            && receipt.MailClassificationDecision?.Category is null;
    }

    private static bool IsSupportedImageEvidenceSource(string mediaType) =>
        InstructionEvidenceImages.IsImage(mediaType)
        || mediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)
        || EmailSourceFormat.IsMailMessage(fileName: null, mediaType);

    public static void ValidateRegister(RegisterImageIntakeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Origin, nameof(request));
        ValidateOrigin(request.Origin);
        ValidateNormalizedRegistration(request.NormalizedVehicleRegistration);
        ArgumentNullException.ThrowIfNull(request.Actor, nameof(request));
        RequireRegistrationActor(request.Actor);
        ValidateOperation(request.OperationKey);
        RequireText(request.Reason, "A reason is required.", 500, nameof(request));
    }

    /// <summary>
    /// Registration is a reasoned staff casework action or the intake
    /// pipeline's automatic registration under the system worker actor
    /// (operator-directed 2026-08-03; the provisional recognition bar governs
    /// when the pipeline may register).
    /// </summary>
    private static void RequireRegistrationActor(ActionActor actor)
    {
        if (actor.Kind == ActorKind.SystemWorker)
        {
            return;
        }

        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
    }

    /// <summary>
    /// The one owner for turning staff-typed registration input into the
    /// normalized form <see cref="ValidateNormalizedRegistration"/> accepts:
    /// uppercase ASCII letters and digits, separators removed.
    /// </summary>
    public static string NormalizeRegistrationInput(string? raw) =>
        new((raw ?? string.Empty)
            .ToUpperInvariant()
            .Where(character => char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character))
            .ToArray());

    internal static void ValidateNormalizedRegistration(string registration)
    {
        RequireText(registration, "A normalized vehicle registration is required.", 20, nameof(registration));
        if (registration.Any(character => !(char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character))))
        {
            throw new ArgumentException(
                "The vehicle registration must be uppercase ASCII letters and digits with no separators.",
                nameof(registration));
        }
    }

    private static void ValidateOrigin(ImageIntakeOrigin origin)
    {
        if (origin.ReceiptId == Guid.Empty)
        {
            throw new ArgumentException("An originating intake receipt is required.", nameof(origin));
        }

        ArgumentNullException.ThrowIfNull(origin.SourceIdentity, nameof(origin));
        if (!Enum.IsDefined(origin.SourceIdentity.Channel))
        {
            throw new ArgumentOutOfRangeException(nameof(origin), "The intake source channel is invalid.");
        }

        RequireText(
            origin.SourceIdentity.ExternalReceiptToken,
            "The source receipt token is required.",
            200,
            nameof(origin));
        RequireText(origin.SourceHash, "The source hash is required.", 64, nameof(origin));
        if (origin.EvaluationRevisionId == Guid.Empty)
        {
            throw new ArgumentException("A completed intake evaluation revision is required.", nameof(origin));
        }

        if (origin.SourceHash.Length != 64
            || origin.SourceHash.Any(character => !char.IsAsciiHexDigit(character)))
        {
            throw new ArgumentException("The source hash must be a SHA-256 hexadecimal value.", nameof(origin));
        }
    }

    private static void ValidateOperation(string operationKey) =>
        RequireText(operationKey, "An operation key is required.", 100, nameof(operationKey));

    private static void RequireText(string value, string message, int maximumLength, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(message, parameterName);
        }

        if (value.Length > maximumLength)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"The value cannot exceed {maximumLength} characters.");
        }
    }
}
