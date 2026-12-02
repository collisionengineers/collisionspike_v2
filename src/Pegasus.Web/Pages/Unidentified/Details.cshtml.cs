using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.AiWork;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Operations;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Unidentified;

/// <summary>
/// The Unidentified record (v26, received file D2): everything the removed
/// received-file page hosted for material no route identified. Eight actions —
/// Open file, Open message, Request again, Link to Case, Create case, Register
/// images, Send to AI, Close with reason — plus Open the Triage, registration
/// readings with Dismiss, and Reopen on a closed item. Nothing here links to a receipt page.
/// </summary>
[Authorize(Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed partial class DetailsModel(
    GetUnidentifiedItemContext getContext,
    IUnidentifiedStore store,
    ICloseUnidentified closeUnidentified,
    ReopenUnidentified reopenUnidentified,
    IIntakeAssociationDestinationQueries destinations,
    OneCommandEdit oneCommandEdit,
    ICreateAiJob createAiJob,
    ILinkIntake linkIntake,
    DismissRegistrationReading dismissReading,
    Pegasus.Web.Intake.StaffIntakeActions intakeActions,
    IGetPreCaseImagePreparations getPreparations,
    Pegasus.Core.Documents.IReadImageTagVocabulary tagVocabulary,
    TimeProvider timeProvider,
    GetRetainedMailPreview getRetainedMailPreview,
    IApprovedMailboxStore approvedMailboxes,
    ILogger<DetailsModel> logger) : StaffPageModel
{
    public const string LinkDialog = "link";
    public const string RegisterDialog = "register";
    public const string TriageDialog = "triage";
    public const string CloseDialog = "close";
    public const string ReopenDialog = "reopen";

    public UnidentifiedItemContext Context { get; private set; } = null!;

    /// <summary>The item's image's recorded crop and tags (pre-Case crop and tag, v26).</summary>
    public IReadOnlyDictionary<Guid, PreCaseImagePreparation> Preparations { get; private set; } =
        new Dictionary<Guid, PreCaseImagePreparation>();

    /// <summary>The tag vocabulary the viewer's Tag select offers.</summary>
    public IReadOnlyList<Pegasus.Core.Documents.ImageTag> ImageTags { get; private set; } = [];

    public UnidentifiedItem Item => Context.Item;

    public IntakeReceipt? Receipt => Context.Receipt;

    public IntakeSubmissionGroup? SubmissionGroup => Context.SubmissionGroup;

    /// <summary>
    /// The receipt or completed members that supply the material this item
    /// represents. A group origin has no single receipt of its own.
    /// </summary>
    public IReadOnlyList<IntakeReceipt> MaterialReceipts { get; private set; } = [];

    /// <summary>The retained originals and non-image e-mail attachments.</summary>
    public IReadOnlyList<RetainedIntakeFile> RetainedFiles => MaterialReceipts
        .SelectMany(receipt => IntakeFileIdentity.Ordered(receipt)
            .Where(asset => asset.Kind == IntakeAssetKind.Source
                || (receipt.SourceIdentity.Channel == IntakeSourceChannel.Mailbox
                    && asset.Kind == IntakeAssetKind.Attachment
                    && !InstructionEvidenceImages.IsImage(asset.MediaType)))
            .Select(asset => new RetainedIntakeFile(
                receipt.Id,
                asset,
                asset.Kind == IntakeAssetKind.Source)))
        .ToArray();

    public IReadOnlyList<UnidentifiedHistoryEntry> History { get; private set; } = [];

    public bool IsOpen => Item.State == UnidentifiedState.Open;

    /// <summary>The dialog to open on load: a no-script search round trip or a refused post keeps its dialog open.</summary>
    [BindProperty(SupportsGet = true, Name = "dialog")]
    public string? OpenDialog { get; set; }

    [BindProperty(SupportsGet = true, Name = "caseQuery")]
    public string? CaseQuery { get; set; }

    public IReadOnlyList<IntakeAssociationDestination> CaseResults { get; private set; } = [];

    /// <summary>Link to Case is offered for retained material a Case can take.</summary>
    public bool CanLinkCase => IsOpen && Receipt is { } receipt && IntakeAssociationDestinationPolicy.CanOffer(receipt);

    /// <summary>A manual upload group is linked or registered from its own group decision.</summary>
    public bool IsUploadGroup => SubmissionGroup?.Channel == IntakeSourceChannel.ManualUpload;

    public bool CanCreateCase => IsOpen && Receipt is { } receipt
        && receipt.AcceptedCaseId is null
        && receipt.AllocationState is null
        && (IntakeDecisionPolicy.CanBecomeCase(receipt.Decision) || receipt.Decision == IntakeDecision.OcrRequired);

    public bool CanRegisterImages => Context.CanRegisterImages;

    public bool CanOpenTriage => Context.CanOpenTriage;

    /// <summary>The original retained file, separately from extracted photographs.</summary>
    public IntakeAssetRecord? SourceAsset => Receipt is { } receipt
        ? IntakeFileIdentity.SourceAsset(receipt)
        : null;

    /// <summary>
    /// The selected photographs this item contains. A PDF may carry several;
    /// its source media type must not suppress their review surface.
    /// </summary>
    public IReadOnlyList<RetainedIntakeImage> EvidenceImages => MaterialReceipts
        .SelectMany(receipt => InstructionEvidenceImages.Select(receipt.AssetRecords)
            .Select(asset => new RetainedIntakeImage(receipt.Id, asset)))
        .ToArray();

    /// <summary>
    /// VRM observations from each represented receipt. A group's list is
    /// review-only; its one agreeing reading prefills Register images.
    /// </summary>
    public IReadOnlyList<ImageVrmSuggestion> RegistrationReadings { get; private set; } = [];

    public bool IsSourceStored => SourceAsset?.CustodyState == IncomingArtifactCustodyState.Confirmed;

    /// <summary>Open file: the retained original, through the kept source route.</summary>
    public string? OpenFileHref => Receipt is { } receipt && Context.SourceMessageId is null && IsSourceStored
        ? $"/Received/{receipt.Id:D}/Source"
        : Receipt is { } emailReceipt && IsSourceStored && !IsEmail
            ? $"/Received/{emailReceipt.Id:D}/Source"
            : null;

    public string? OpenMessageHref => Context.SourceMessageId is { } messageId
        ? Pegasus.Core.Notifications.StaffNotificationPolicy.MessageRoute(messageId)
        : null;

    /// <summary>
    /// Request again composes a reply to the message the material came in.
    /// Material without a source message has no Request again action.
    /// </summary>
    public string? RequestAgainHref => IsOpen && Context.SourceMessageId is { } messageId
        ? ReplyHrefFor(messageId)
        : null;

    /// <summary>
    /// Reply to the message the material came in (operator, 12 October 2026),
    /// by default from the mailbox it arrived in. While the item is
    /// open, Request again is that same reply, so Reply is offered once the
    /// item is closed.
    /// </summary>
    public string? ReplyHref => !IsOpen && SourceMessageCanReply && Context.SourceMessageId is { } messageId
        ? ReplyHrefFor(messageId)
        : null;

    /// <summary>Whether a mailbox can send the reply (<see cref="StaffMailAnswer"/>) and the message has a sender to answer.</summary>
    public bool SourceMessageCanReply { get; private set; }

    private static string ReplyHrefFor(Guid messageId) =>
        $"{Pegasus.Core.Notifications.StaffNotificationPolicy.MessageRoute(messageId)}&compose=reply";

    public bool IsEmail => UnidentifiedMediaKindPolicy.Classify(Receipt?.SourceIdentity.Channel, Receipt?.MediaType)
        == UnidentifiedMediaKind.Email;

    public string MaterialLabel => OperatorLabels.UnidentifiedMediaKind(
        UnidentifiedMediaKindPolicy.Classify(Receipt?.SourceIdentity.Channel, Receipt?.MediaType));

    /// <summary>The filename or the e-mail's subject and sender; never an identifier.</summary>
    public string Handle
    {
        get
        {
            if (Receipt is not { } receipt)
            {
                return SubmissionGroup is { } group ? $"{group.Members.Count} retained files" : "Not available";
            }

            if (IsEmail)
            {
                var subject = receipt.Evidence.FirstOrDefault(item => item.Source == IntakeEvidenceSource.Subject)?.Detail;
                return OperatorLabels.EmailHandle(subject, receipt.MailRouteDecision?.EffectiveSender?.Address);
            }

            return receipt.SourceFileName;
        }
    }

    public string SourceLabel => Receipt is { } receipt
        ? OperatorLabels.SourceChannel(receipt.SourceIdentity.Channel)
        : SubmissionGroup is { } group ? OperatorLabels.SourceChannel(group.Channel) : "Not available";

    /// <summary>"Could not be read · PDF" for an unreadable item; null for every other reason.</summary>
    public string? CouldNotBeRead => Item.ReasonCode == UnidentifiedReasonCode.CouldNotBeRead
        ? string.IsNullOrWhiteSpace(Item.FileKind) ? "Could not be read" : $"Could not be read · {Item.FileKind}"
        : null;

    public string? ClosedOutcome => Item.IsClosed
        ? string.IsNullOrWhiteSpace(Item.ResolutionReason) ? "Closed" : $"Closed · {Item.ResolutionReason}"
        : null;

    [TempData(Key = "UnidentifiedStatus")]
    public string? StatusMessage { get; set; }

    [TempData(Key = "UnidentifiedError")]
    public string? ErrorMessage { get; set; }

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken cancellationToken) =>
        await LoadAsync(id, cancellationToken) ?? Page();

    /// <summary>
    /// Link to Case: the chosen Case's lease — or a Triage Case's edit scope —
    /// is claimed for the link and consumed by it.
    /// </summary>
    public async Task<IActionResult> OnPostLinkCaseAsync(
        Guid id,
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var context = await getContext.ExecuteAsync(actor, id, cancellationToken);
            if (context?.Receipt is not { } receipt || context.Item.State != UnidentifiedState.Open)
            {
                throw new InvalidOperationException("The item can no longer be linked.");
            }

            var destination = await destinations.GetAsync(receipt, caseId, actor, cancellationToken)
                ?? throw new InvalidOperationException("The selected Case is not available for this material.");
            await oneCommandEdit.RunAsync(
                destination.CaseId,
                destination.IsTriageCase,
                destination.Version,
                actor,
                NewOperationKey(),
                lease => linkIntake.ExecuteAsync(
                    new LinkIntakeRequest(
                        receipt.Id,
                        caseId,
                        receipt.Version,
                        lease.Version,
                        lease.Token,
                        actor,
                        operationKey,
                        $"Linked from {context.Item.Reference}."),
                    cancellationToken),
                cancellationToken);
            // The link commits the association and resolves this item; the
            // Worker files the material on the Case (LinkIntake).
            StatusMessage = $"{context.Item.Reference} was linked to {destination.Reference}. {OperatorLabels.Upload.AppearUnderFiles}";
            return RedirectToPage(new { id });
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCommandFailed(logger, "link_case", id, exception);
            ErrorMessage = "The material was not linked because the Case or the item changed, someone is editing the Case, or the link is not permitted.";
            return RedirectToPage(new { id, dialog = LinkDialog, caseQuery = CaseQuery });
        }
    }

    /// <summary>Register images: the item's material becomes an Image-initiated Case under the registration given.</summary>
    public Task<IActionResult> OnPostRegisterImagesAsync(
        Guid id,
        string? vehicleRegistration,
        string reason,
        string operationKey,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            id,
            "register_images",
            RegisterDialog,
            async (actor, context) =>
            {
                var record = await intakeActions.RegisterItemImagesAsync(
                    actor, context, vehicleRegistration, reason, operationKey, cancellationToken);
                return OperatorLabels.RegisterImages.Registered(record.ImageIntakeReference);
            },
            cancellationToken);

    /// <summary>
    /// Open the Triage: a Triage request held here for want of a registration is
    /// promoted by someone supplying one; the receipt's accepted Triage-match
    /// record is passed back as recorded.
    /// </summary>
    public Task<IActionResult> OnPostOpenTriageAsync(
        Guid id,
        string? vehicleRegistration,
        string operationKey,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            id,
            "open_triage",
            TriageDialog,
            async (actor, context) =>
            {
                if (!context.CanOpenTriage || context.Receipt is not { } receipt)
                {
                    throw new InvalidOperationException("A Triage cannot be opened from this item.");
                }

                await intakeActions.OpenTriageAsync(actor, receipt, vehicleRegistration, operationKey, cancellationToken);
                return "The Triage was opened.";
            },
            cancellationToken);

    /// <summary>
    /// Send to AI: queues one Unidentified-resolution job for this
    /// open item. The proposal it returns is reviewed here and confirmed
    /// through the item's own actions; it never resolves the item itself.
    /// </summary>
    public Task<IActionResult> OnPostSendToAiAsync(
        Guid id,
        string operationKey,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            id,
            "send_to_ai",
            null,
            async (actor, context) =>
            {
                if (context.Item.State != UnidentifiedState.Open)
                {
                    throw new InvalidOperationException("Only an open item can be sent to AI.");
                }

                try
                {
                    await createAiJob.ExecuteAsync(
                        new(
                            AiJobKind.UnidentifiedResolution,
                            context.Item.Id,
                            SubjectReference: null,
                            AiJobPolicy.UnidentifiedResolutionInstruction,
                            TargetPercentOfEngineerValue: null,
                            actor,
                            operationKey),
                        cancellationToken);
                }
                catch (InvalidOperationException)
                {
                    throw new SendToAiRefusedException("AI work is not accepting new jobs.");
                }

                return "The Unidentified item was sent to AI.";
            },
            cancellationToken);

    /// <summary>Close with reason (received file D5): the item leaves the open list and stays reachable under Closed.</summary>
    public Task<IActionResult> OnPostCloseAsync(
        Guid id,
        long expectedVersion,
        string reason,
        string operationKey,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            id,
            "close",
            CloseDialog,
            async (actor, context) =>
            {
                await closeUnidentified.ExecuteAsync(
                    new CloseUnidentifiedRequest(id, expectedVersion, actor, operationKey, reason, timeProvider.GetUtcNow()),
                    cancellationToken);
                return $"{context.Item.Reference} was closed.";
            },
            cancellationToken);

    /// <summary>Reopen a resolved item with a reason; it returns to the open list.</summary>
    public Task<IActionResult> OnPostReopenAsync(
        Guid id,
        long expectedVersion,
        string reason,
        string operationKey,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            id,
            "reopen",
            ReopenDialog,
            async (actor, context) =>
            {
                await reopenUnidentified.ExecuteAsync(
                    new ReopenUnidentifiedRequest(id, expectedVersion, actor, operationKey, reason, timeProvider.GetUtcNow()),
                    cancellationToken);
                return $"{context.Item.Reference} was reopened.";
            },
            cancellationToken);

    /// <summary>Dismiss a registration reading with a reason.</summary>
    public Task<IActionResult> OnPostDismissReadingAsync(
        Guid id,
        Guid suggestionId,
        string reason,
        string operationKey,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            id,
            "dismiss_reading",
            null,
            async (actor, context) =>
            {
                await dismissReading.ExecuteAsync(
                    context, suggestionId, actor, reason, operationKey, cancellationToken);
                return "The registration reading was dismissed.";
            },
            cancellationToken);

    public static string ReadingLabel(ImageVrmSuggestion reading) => reading.Outcome switch
    {
        VrmRecognitionOutcomeKind.Suggested => reading.SuggestedRegistration ?? "Not recorded",
        VrmRecognitionOutcomeKind.NoReadableResult => "No readable registration",
        VrmRecognitionOutcomeKind.TechnicalFailure => "Technical failure",
        VrmRecognitionOutcomeKind.Unavailable => "Recognition unavailable",
        _ => OperatorLabels.Humanise(reading.Outcome.ToString())
    };

    public static string DispositionLabel(ImageVrmSuggestionDisposition disposition) => disposition switch
    {
        ImageVrmSuggestionDisposition.Pending => "Not decided",
        ImageVrmSuggestionDisposition.Dismissed => "Dismissed",
        ImageVrmSuggestionDisposition.Confirmed => "Accepted",
        _ => OperatorLabels.Humanise(disposition.ToString())
    };

    public static string CustodyLabel(IncomingArtifactCustodyState state) => state switch
    {
        IncomingArtifactCustodyState.Pending => "Storing",
        IncomingArtifactCustodyState.Confirmed => "Stored",
        IncomingArtifactCustodyState.Unknown => "Storage status unknown",
        IncomingArtifactCustodyState.Failed => "Storage failed",
        _ => OperatorLabels.Humanise(state.ToString())
    };

    private async Task<IActionResult?> LoadAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        UnidentifiedItemContext? context;
        try
        {
            context = await getContext.ExecuteAsync(actor, id, cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        if (context is null)
        {
            return NotFound();
        }

        Context = context;
        MaterialReceipts = context.Receipt is { } originReceipt ? [originReceipt] : [];
        RegistrationReadings = context.RegistrationReadings;
        if (context.Item.Origin.Kind == UnidentifiedOriginKind.SubmissionGroup && SubmissionGroup is not null)
        {
            // The context already holds the member receipts and every member's
            // readings: the page shows all of them, not only those of the
            // members that can register.
            MaterialReceipts = context.MemberReceipts;
            RegistrationReadings = context.MemberReceipts
                .SelectMany(receipt => context.MemberReadings[receipt.Id])
                .ToArray();
        }

        var imageAssetIds = EvidenceImages.Select(image => image.Asset.Id).ToArray();
        if (imageAssetIds.Length > 0)
        {
            Preparations = await getPreparations.ExecuteAsync(actor, imageAssetIds, cancellationToken);
            ImageTags = await tagVocabulary.ListAsync(cancellationToken);
        }

        if (!IsOpen && context.SourceMessageId is { } sourceMessageId
            && await getRetainedMailPreview.ExecuteAsync(actor, sourceMessageId, cancellationToken: cancellationToken) is { } source)
        {
            SourceMessageCanReply = !string.IsNullOrWhiteSpace(source.Summary.SenderAddress)
                && (await approvedMailboxes.ListAsync(cancellationToken)).Any(mailbox => mailbox.CanSend);
        }

        History = await store.HistoryAsync(id, cancellationToken);
        if (CanLinkCase && Receipt is { } receipt)
        {
            var query = CaseQuery?.Trim();
            CaseResults = string.IsNullOrWhiteSpace(query) || query.Length < 2
                ? await destinations.GetSuggestedAsync(receipt, actor, cancellationToken)
                : await destinations.SearchAsync(receipt, query.Length > 300 ? query[..300] : query, actor, cancellationToken);
        }

        return null;
    }

    private async Task<IActionResult> ExecuteAsync(
        Guid id,
        string commandName,
        string? dialog,
        Func<Pegasus.Core.Identity.ActionActor, UnidentifiedItemContext, Task<string>> execute,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var context = await getContext.ExecuteAsync(actor, id, cancellationToken);
            if (context is null)
            {
                return NotFound();
            }

            StatusMessage = await execute(actor, context);
            return RedirectToPage(new { id });
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCommandFailed(logger, commandName, id, exception);
            ErrorMessage = exception switch
            {
                ArgumentException argument => argument.Message,
                SendToAiRefusedException refused => refused.Message,
                _ => OperatorLabels.ActionNotApplied
            };
            return dialog is null ? RedirectToPage(new { id }) : RedirectToPage(new { id, dialog });
        }
    }

    /// <summary>The Administrator switch, or Core, refused a new AI job; its sentence is shown as it is.</summary>
    private sealed class SendToAiRefusedException(string message) : Exception(message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unidentified command {CommandName} failed for {RecordId}.")]
    private static partial void LogCommandFailed(ILogger logger, string commandName, Guid recordId, Exception exception);
}
