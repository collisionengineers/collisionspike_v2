using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.ImageIntake;

[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
public sealed class DetailsModel(
    IVrmSuggestionStore vrmSuggestionStore,
    IImageIntakeCaseCandidates imageIntakeCaseCandidates,
    IImageIntakeStore imageIntakeStore,
    CorrectImageIntakeRegistration correctRegistration,
    IGetIntake getIntake,
    ITriageQueries triageQueries,
    IEditScopeLeases editScopes,
    IEditScopeRequests editScopeRequests,
    EditScopeRequestWatch editScopeWatch,
    IHostApplicationLifetime hostLifetime,
    TimeProvider clock,
    IDescribeCaseEditAuthorityHolder describeEditAuthorityHolder,
    IGetPreCaseImagePreparations getPreparations,
    Pegasus.Core.Documents.IReadImageTagVocabulary tagVocabulary,
    Pegasus.Core.Intake.GetRetainedMail? getRetainedMail = null,
    Pegasus.Core.PhotoCapture.IPhotoCaptureQueries? photoCaptureQueries = null) : StaffPageModel
{
    public ImageIntakeDetail Detail { get; private set; } = null!;

    /// <summary>
    /// The photo links whose photos made this record: read only when
    /// the record came from the Photo link channel, for its source card.
    /// </summary>
    public IReadOnlyList<Pegasus.Core.PhotoCapture.CasePhotoCaptureStory> PhotoCaptures { get; private set; } = [];

    /// <summary>Each image's recorded crop and tags, by its asset (pre-Case crop and tag, v26).</summary>
    public IReadOnlyDictionary<Guid, PreCaseImagePreparation> Preparations { get; private set; } =
        new Dictionary<Guid, PreCaseImagePreparation>();

    /// <summary>The tag vocabulary the viewer's Tag select offers.</summary>
    public IReadOnlyList<Pegasus.Core.Documents.ImageTag> ImageTags { get; private set; } = [];

    /// <summary>Whether the staff photo-capture pages exist; the photo count links to them only then.</summary>
    public bool PhotoCaptureEnabled => Pegasus.Web.Presentation.ShellRail.PhotoCaptureEnabled(
        HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>());

    /// <summary>The Inbox message the images came in, when they came by e-mail (Open message).</summary>
    public Guid? SourceMessageId { get; private set; }

    /// <summary>
    /// Each receipt represented by the image record: its origin first, then
    /// the selected photographs' receipts. This keeps every original retained
    /// file visible alongside its selected photograph.
    /// </summary>
    public IReadOnlyList<IntakeReceipt> RetainedReceipts { get; private set; } = [];

    /// <summary>The image record's origin receipt, when it remains available to this operator.</summary>
    public IntakeReceipt? SourceReceipt => RetainedReceipts.FirstOrDefault(receipt =>
        receipt.Id == Detail.Record.Origin.ReceiptId);

    public IntakeAssetRecord? SourceAsset => SourceReceipt is { } receipt
        ? IntakeFileIdentity.SourceAsset(receipt)
        : null;

    public bool IsSourceStored => SourceAsset?.CustodyState == IncomingArtifactCustodyState.Confirmed;

    /// <summary>
    /// Originals for every represented receipt, plus non-image e-mail
    /// attachments such as a PDF submitted with selected photographs, less
    /// every image the Images gallery already shows: the list holds only what
    /// the gallery does not, and is empty when it shows everything.
    /// </summary>
    public IReadOnlyList<RetainedIntakeFile> RetainedFiles => RetainedReceipts
        .SelectMany(receipt => IntakeFileIdentity.Ordered(receipt)
            .Where(asset => (asset.Kind == IntakeAssetKind.Source
                    || (receipt.SourceIdentity.Channel == IntakeSourceChannel.Mailbox
                        && asset.Kind == IntakeAssetKind.Attachment
                        && !InstructionEvidenceImages.IsImage(asset.MediaType)))
                && !InGallery(receipt.Id, asset))
            .Select(asset => new RetainedIntakeFile(
                receipt.Id,
                asset,
                asset.Kind == IntakeAssetKind.Source)))
        .ToArray();

    /// <summary>Whether an image file is one the gallery shows: its own asset, or its receipt's source where the gallery names no asset.</summary>
    private bool InGallery(Guid receiptId, IntakeAssetRecord asset) =>
        InstructionEvidenceImages.IsImage(asset.MediaType)
        && Images.Any(image => image.ReceiptId == receiptId
            && (image.AssetId == asset.Id || (image.AssetId is null && asset.Kind == IntakeAssetKind.Source)));

    /// <summary>Open file: the retained original through the kept source route, never the receipt page.</summary>
    public string? OpenFileHref => IsSourceStored
        ? $"/Received/{Detail.Record.Origin.ReceiptId:D}/Source"
        : null;

    /// <summary>Add to an existing case: the Cases list's Unassigned Images attach owns the decision.</summary>
    public string AddToCaseHref => $"/Cases?tab=unassigned&selected={Detail.Record.Id:D}";

    public IReadOnlyList<ImageIntakeLifecycleEvent> History { get; private set; } = [];

    public IReadOnlyList<ImageIntakeImage> Images { get; private set; } = [];

    public IReadOnlyList<ImageVrmSuggestion> Suggestions { get; private set; } = [];

    public IReadOnlyList<ImageIntakeCaseCandidate> AssociationCandidates { get; private set; } = [];

    public IReadOnlyList<Principal> PrincipalOptions { get; private set; } = [];

    /// <summary>
    /// Why automatic association leaves this record to staff, from the same
    /// Core policy the pairing applies; null when there is nothing to explain.
    /// </summary>
    public ImageIntakeAutomationWithheld? AutomationWithheld { get; private set; }

    /// <summary>
    /// The Triage opened from this record's origin receipt, if any — the same
    /// receipt-keyed lookup <c>Pegasus.Web.Pages.Intake.DetailsModel</c> uses
    /// (<see cref="ITriageQueries.GetByOriginReceiptAsync"/>), so this page can
    /// link straight to the disposition/assignment controls that already live
    /// on the Triage page.
    /// </summary>
    public TriageSummary? Triage { get; private set; }

    public EditScopeLease? EditLease { get; private set; }

    public bool IsEditing => EditLease is not null;

    /// <summary>
    /// The viewer may take over the colleague's live scope as a Case lease is taken over
    /// (<see cref="CaseEditAuthority.CanTakeOver"/>): at once when the Automation Actor holds it,
    /// and when a member of staff does, only after the viewer asked and was not answered. The
    /// viewer's own scope is never taken over: Edit simply claims it back.
    /// </summary>
    public bool CanTakeOverEdit { get; private set; }

    /// <summary>
    /// The viewer holds a live scope from another window; Edit replaces it without a takeover.
    /// </summary>
    public bool ViewerHoldsEditScope { get; private set; }

    /// <summary>Someone other than the viewer holds the record's live edit scope.</summary>
    public bool ColleagueIsEditing { get; private set; }

    /// <summary>The colleague who holds the scope, named by account (the Automation Actor as itself).</summary>
    public CaseEditAuthorityHolder? EditAuthorityHolder { get; private set; }

    /// <summary>
    /// The viewer's own request to edit standing against the colleague's scope, whatever its
    /// answer: pending draws the waiting line, unanswered offers Take over anyway, declined says
    /// so and offers Ask to edit again.
    /// </summary>
    public CaseEditRequestSnapshot? ViewerEditRequest { get; private set; }

    /// <summary>The viewer's own request is still inside its answer window.</summary>
    public bool ViewerEditRequestIsPending =>
        ViewerEditRequest is { Answer: null } request
        && CaseEditAuthority.IsRequestPending(request.RequestedAtUtc, request.Answer, clock.GetUtcNow());

    /// <summary>
    /// The ribbon offers Ask to edit: a member of staff holds the scope, the viewer is not asking
    /// already, and nobody else's request is still being answered.
    /// </summary>
    public bool ViewerMayAskToEdit { get; private set; }

    /// <summary>
    /// The request addressed to the viewer, who holds the scope, still inside its answer window:
    /// the Accept or Deny dialog draws from it, with <see cref="EditRequester"/> naming who asks.
    /// </summary>
    public CaseEditRequestSnapshot? EditRequestToAnswer { get; private set; }

    public CaseEditAuthorityHolder? EditRequester { get; private set; }

    /// <summary>The long poll runs while the viewer holds the scope or has asked for it.</summary>
    public bool WatchesEditRequests => IsEditing || ViewerEditRequest is not null;

    /// <summary>What the page drew of the viewer's request, for the long poll to compare with.</summary>
    public string DrawnEditRequest => ViewerEditRequest switch
    {
        null => string.Empty,
        { Answer: CaseEditRequestAnswer.Accepted } => "accepted",
        { Answer: CaseEditRequestAnswer.Declined } => "declined",
        { Answer: CaseEditRequestAnswer.Withdrawn } => "withdrawn",
        _ => ViewerEditRequestIsPending ? "pending" : "unanswered"
    };

    /// <summary>The popup's sentence to the holder, naming the record as the page does elsewhere.</summary>
    public static string AsksToEdit(string name) => CaseWorkspaceLabels.Frame.AsksToEditRecord(name, RecordName);

    public static string TitleFlash(string name) => CaseWorkspaceLabels.Frame.TitleFlash(name);

    /// <summary>The record as the operator reading an ownership sentence names it.</summary>
    private const string RecordName = "Vehicle images record";

    /// <summary>What a Principal, Close or Edit post says when the record changed underneath it.</summary>
    private const string ChangedWhileWorking = "This Vehicle images changed while you were working. Reload and try again.";

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken cancellationToken)
    {
        var detail = await imageIntakeStore.GetAsync(id, cancellationToken);
        if (detail is null)
        {
            return NotFound();
        }

        Detail = detail;
        var hasActor = TryGetActor(out var actor);
        // The reads below are independent of one another, so they run side by
        // side; the receipts, preparations and tags start once the images are in.
        using var reads = new BoundedReads(cancellationToken);
        var imagesRead = reads.Start(token => imageIntakeStore.ListImagesAsync(id, token));
        var editScopeRead = hasActor
            && StaffAuthorization.IsAuthorized(actor!, StaffAccessRight.PerformCasework)
                ? reads.Start(token => editScopeRequests.ReadRequestAsync(
                    EditScopeKind.ImageIntake, id, actor!, token))
                : null;
        var historyRead = reads.Start(token => imageIntakeStore.ListHistoryAsync(id, token));
        var suggestionsRead = reads.Start(token => vrmSuggestionStore.ListForReceiptAsync(
            detail.Record.Origin.ReceiptId, token));
        var candidatesRead = detail.AssociatedCaseId is null
            ? reads.Start(token => imageIntakeCaseCandidates.FindEligibleByRegistrationAsync(
                detail.Record.NormalizedVehicleRegistration, token))
            : null;
        var principalsRead = IsEditing
            ? reads.Start(token => imageIntakeStore.ListActivePrincipalsAsync(token))
            : null;
        var triageRead = reads.Start(token => triageQueries.GetByOriginReceiptAsync(
            detail.Record.Origin.ReceiptId, token));
        var photoCapturesRead = photoCaptureQueries is not null
            && detail.Record.Origin.SourceIdentity.Channel == IntakeSourceChannel.PhotoCapture
                ? reads.Start(token => photoCaptureQueries.ListForImageIntakeAsync(id, token))
                : null;
        var sourceMessageRead = getRetainedMail is not null && hasActor
            ? reads.Start(token => getRetainedMail.FindIdBySourceAsync(
                actor!, detail.Record.Origin.SourceIdentity, token))
            : null;

        var images = await imagesRead;
        var receiptsRead = hasActor
            ? reads.Start(token => getIntake.ExecuteManyAsync(
                new[] { detail.Record.Origin.ReceiptId }
                    .Concat(images.Select(image => image.ReceiptId))
                    .ToArray(),
                actor!,
                token))
            : null;
        var preparationsRead = hasActor
            ? reads.Start(token => getPreparations.ExecuteAsync(
                actor!,
                images.Where(image => image.AssetId is not null).Select(image => image.AssetId!.Value).ToArray(),
                token))
            : null;
        var tagsRead = hasActor && images.Count > 0
            ? reads.Start(token => tagVocabulary.ListAsync(token))
            : null;
        await reads.WhenAllAsync();

        Images = images;
        if (editScopeRead is not null)
        {
            await ApplyEditStateAsync(await editScopeRead, actor!, cancellationToken);
        }
        if (receiptsRead is not null)
        {
            RetainedReceipts = await receiptsRead;
        }
        if (preparationsRead is not null)
        {
            Preparations = await preparationsRead;
        }
        if (tagsRead is not null)
        {
            ImageTags = await tagsRead;
        }
        History = await historyRead;
        Suggestions = await suggestionsRead;
        AssociationCandidates = candidatesRead is null ? [] : await candidatesRead;
        if (principalsRead is not null)
        {
            PrincipalOptions = await principalsRead;
        }

        AutomationWithheld = detail.State == ImageInitiatedCaseState.AwaitingInstruction
            ? ImageIntakeCasePairing.ExplainWithheld(
                AssociationCandidates,
                detail.Record.NormalizedVehicleRegistration,
                detail.Record.PrincipalId,
                detail.GroupExpectedMemberCount,
                detail.DeclaredIncidentDate)
            : null;
        Triage = await triageRead;
        if (sourceMessageRead is not null)
        {
            SourceMessageId = await sourceMessageRead;
        }
        if (photoCapturesRead is not null)
        {
            PhotoCaptures = await photoCapturesRead;
        }

        return Page();
    }

    public static string CustodyLabel(IncomingArtifactCustodyState state) => state switch
    {
        IncomingArtifactCustodyState.Pending => "Storing",
        IncomingArtifactCustodyState.Confirmed => "Stored",
        IncomingArtifactCustodyState.Unknown => "Storage status unknown",
        IncomingArtifactCustodyState.Failed => "Storage failed",
        _ => OperatorLabels.Humanise(state.ToString())
    };

    public async Task<IActionResult> OnPostPrincipalAsync(
        Guid id,
        Guid? principalId,
        long expectedVersion,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!ModelState.IsValid)
        {
            return await OnGetAsync(id, cancellationToken);
        }

        try
        {
            await imageIntakeStore.SetPrincipalAsync(
                new(id, principalId, actor, expectedVersion)
                {
                    EditLeaseToken = editLeaseToken
                },
                cancellationToken);
            return RedirectToPage(new { id });
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError("principalId", exception.Message);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            ModelState.AddModelError(
                string.Empty,
                ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                await EditConflictMessageAsync(id, actor, cancellationToken));
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeExpiredException)
        {
            ModelState.AddModelError(
                string.Empty,
                "Editing expired before this change was saved. Reload and try again.");
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeVersionConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await OnGetAsync(id, cancellationToken);
        }
    }

    public async Task<IActionResult> OnPostCorrectRegistrationAsync(
        Guid id,
        string? registration,
        long expectedVersion,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            await correctRegistration.ExecuteAsync(
                new(id, ImageIntakeLifecycleRules.NormalizeRegistrationInput(registration), actor, expectedVersion)
                {
                    EditLeaseToken = editLeaseToken
                },
                cancellationToken);
            return RedirectToPage(new { id });
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError("registration", exception.Message);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            ModelState.AddModelError(string.Empty, ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                await EditConflictMessageAsync(id, actor, cancellationToken));
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeExpiredException)
        {
            ModelState.AddModelError(
                string.Empty,
                "Editing expired before this change was saved. Reload and try again.");
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeVersionConflictException)
        {
            ModelState.AddModelError(string.Empty, ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await OnGetAsync(id, cancellationToken);
        }
    }

    public async Task<IActionResult> OnPostCloseAsync(
        Guid id,
        long expectedVersion,
        string reason,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            await imageIntakeStore.CloseAsync(
                new(
                    id,
                    actor,
                    $"image-intake-staff-close:{id:N}:{expectedVersion}",
                    reason,
                    expectedVersion)
                {
                    EditLeaseToken = editLeaseToken
                },
                cancellationToken);
            return RedirectToPage(new { id });
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError("reason", exception.Message);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            ModelState.AddModelError(
                string.Empty,
                ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                await EditConflictMessageAsync(id, actor, cancellationToken));
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeExpiredException)
        {
            ModelState.AddModelError(
                string.Empty,
                "Editing expired before this change was saved. Reload and try again.");
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeVersionConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await OnGetAsync(id, cancellationToken);
        }
    }

    public async Task<IActionResult> OnPostEditAsync(
        Guid id,
        long expectedVersion,
        bool takeOver,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            EditLease = await editScopes.ClaimAsync(
                new(
                    EditScopeKind.ImageIntake,
                    id,
                    expectedVersion,
                    actor,
                    $"image-intake-edit:{Guid.NewGuid():N}")
                {
                    TakeOver = takeOver
                },
                cancellationToken);
            await OnGetAsync(id, cancellationToken);
            return Page();
        }
        catch (EditScopeConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                await EditConflictMessageAsync(id, actor, cancellationToken));
        }
        catch (EditScopeVersionConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                ChangedWhileWorking);
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
        }

        return await OnGetAsync(id, cancellationToken);
    }

    public async Task<IActionResult> OnPostCancelEditAsync(
        Guid id,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            await editScopes.ReleaseAsync(
                new(
                    EditScopeKind.ImageIntake,
                    id,
                    actor,
                    $"image-intake-edit-release:{Guid.NewGuid():N}",
                    editLeaseToken),
                cancellationToken);
        }
        catch (EditScopeExpiredException)
        {
            // The scope is already unusable. A read-only reload is the correct
            // cancellation result and commits no record mutation.
        }
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostHeartbeatEditAsync(
        Guid id,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            await editScopes.HeartbeatAsync(
                new(EditScopeKind.ImageIntake, id, actor, editLeaseToken),
                cancellationToken);
            return new OkResult();
        }
        catch (Exception exception) when (exception is EditScopeExpiredException or EditScopeConflictException)
        {
            // Expired, or handed to the colleague who asked: either way this page no longer holds it.
            return new ConflictObjectResult("Editing this Vehicle images record has ended. Reload it before making further changes.");
        }
    }

    /// <summary>
    /// The one place the page reads the scope and the request into its flags, as a Case page
    /// reads its lease: only a request addressed to the live holder stands.
    /// </summary>
    private async Task ApplyEditStateAsync(
        EditScopeRequestView view,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var holderKind = view.HolderKind;
        ViewerHoldsEditScope = view.HolderIsLive && EditScopeAuthority.IsHolder(holderKind, view.Holder, actor);
        ColleagueIsEditing = view.HolderIsLive && !ViewerHoldsEditScope;
        var request = view.Request is { } retained
            && CaseEditAuthority.RequestStands(retained, holderKind, view.Holder, view.ExpiresAtUtc, now)
                ? retained
                : null;
        CanTakeOverEdit = ColleagueIsEditing
            && CaseEditAuthority.CanTakeOver(holderKind, view.Holder, view.ExpiresAtUtc, actor, request, now);
        ViewerEditRequest = request is not null && CaseEditAuthority.IsRequester(request, actor) ? request : null;
        var anotherIsAsking = request is not null
            && ViewerEditRequest is null
            && CaseEditAuthority.IsRequestPending(request.RequestedAtUtc, request.Answer, now);
        ViewerMayAskToEdit = ColleagueIsEditing
            && CaseEditAuthority.CanRequest(holderKind, view.Holder, view.ExpiresAtUtc, actor, now)
            && ViewerEditRequest is not { Answer: null }
            && !anotherIsAsking;
        EditRequestToAnswer = ViewerHoldsEditScope
            && request is not null
            && CaseEditAuthority.IsRequestPending(request.RequestedAtUtc, request.Answer, now)
                ? request
                : null;
        if (ColleagueIsEditing && view.Holder is { } holder && (ViewerEditRequest is not null || ViewerMayAskToEdit))
        {
            EditAuthorityHolder = await describeEditAuthorityHolder.ExecuteAsync(
                holderKind, holder, actor, cancellationToken);
        }
        if (EditRequestToAnswer is { } asking && asking.RequesterKind is { } requesterKind)
        {
            EditRequester = await describeEditAuthorityHolder.ExecuteAsync(
                requesterKind, asking.Requester, actor, cancellationToken);
        }
    }

    /// <summary>
    /// Asks the member of staff holding the scope to hand it over. The page the requester
    /// redraws reads the request's state from the record itself, so nothing is kept in TempData.
    /// A script post answers the state as JSON; a plain post redraws the page.
    /// </summary>
    public async Task<IActionResult> OnPostRequestEditAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        string state;
        try
        {
            var raised = await editScopeRequests.RaiseRequestAsync(
                new(EditScopeKind.ImageIntake, id, expectedVersion, actor,
                    string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim()),
                cancellationToken);
            state = raised.Outcome switch
            {
                CaseEditRequestOutcome.Pending => "pending",
                CaseEditRequestOutcome.Free => "free",
                CaseEditRequestOutcome.Held => "held",
                CaseEditRequestOutcome.AutomationHeld => "automation-held",
                CaseEditRequestOutcome.Accepted => "accepted",
                _ => throw new InvalidDataException($"An unknown request outcome '{raised.Outcome}' was answered.")
            };
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (EditScopeRequestRefusedException exception)
        {
            state = exception.Refusal == CaseEditRequestRefusal.AlreadyAsked ? "already-asked" : "declined";
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            state = "refused";
        }

        return IsScriptRequest ? new JsonResult(new { state }) : RedirectToPage(new { id });
    }

    /// <summary>
    /// The holder's Accept or Deny, or the requester's withdrawal. Accept hands the scope over,
    /// so the holder's page redraws read-only; a withdrawal is beacon-safe and answers 204
    /// whatever it found.
    /// </summary>
    public async Task<IActionResult> OnPostAnswerEditRequestAsync(
        Guid id,
        Guid requestId,
        string? answer,
        string? editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var parsed = answer?.Trim().ToLowerInvariant() switch
        {
            "accept" => CaseEditRequestAnswer.Accepted,
            "decline" => CaseEditRequestAnswer.Declined,
            "withdraw" => CaseEditRequestAnswer.Withdrawn,
            _ => (CaseEditRequestAnswer?)null
        };
        if (parsed is not { } parsedAnswer || id == Guid.Empty || requestId == Guid.Empty)
        {
            return BadRequest();
        }

        try
        {
            await editScopeRequests.AnswerRequestAsync(
                new(EditScopeKind.ImageIntake, id, actor, requestId, parsedAnswer, editLeaseToken),
                cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (parsedAnswer == CaseEditRequestAnswer.Withdrawn)
            {
                return new NoContentResult();
            }
            return IsScriptRequest ? new StatusCodeResult(StatusCodes.Status409Conflict) : RedirectToPage(new { id });
        }

        return IsScriptRequest || parsedAnswer == CaseEditRequestAnswer.Withdrawn
            ? new NoContentResult()
            : RedirectToPage(new { id });
    }

    /// <summary>
    /// The long poll: answers at once when the record's scope or request differs from the stamp
    /// the page last saw, otherwise holds on the record's signal for up to
    /// <see cref="CaseEditRequestWatch.MaximumHold"/> and answers the record as it stands. A page
    /// that has gone gets nothing; a host that is stopping answers at once.
    /// </summary>
    public async Task<IActionResult> OnPostWatchEditRequestAsync(
        Guid id,
        string? stamp,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (id == Guid.Empty)
        {
            return BadRequest();
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, hostLifetime.ApplicationStopping);
        EditScopeRequestView view;
        try
        {
            view = await editScopeWatch.WaitAsync(
                EditScopeKind.ImageIntake,
                id,
                actor,
                string.IsNullOrWhiteSpace(stamp) ? null : stamp,
                CaseEditRequestWatch.MaximumHold,
                linked.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (OperationCanceledException)
        {
            view = await editScopeWatch.WaitAsync(
                EditScopeKind.ImageIntake, id, actor, null, TimeSpan.Zero, CancellationToken.None);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }

        object? holder = null;
        if (view.HolderIsLive && view.Holder is { } holderSubject)
        {
            var isViewer = EditScopeAuthority.IsHolder(view.HolderKind, holderSubject, actor);
            var named = isViewer
                ? null
                : await describeEditAuthorityHolder.ExecuteAsync(view.HolderKind, holderSubject, actor, cancellationToken);
            holder = new
            {
                name = named is null ? null : EditModeDisplay.HolderName(named),
                isAi = view.HolderKind == ActorKind.Automation,
                isViewer
            };
        }

        object? request = null;
        if (view.Request is { } standing)
        {
            var isViewer = CaseEditAuthority.IsRequester(standing, actor);
            var named = isViewer
                ? null
                : await describeEditAuthorityHolder.ExecuteAsync(standing.RequesterKind, standing.Requester, actor, cancellationToken);
            request = new
            {
                id = standing.Id,
                requester = named is null ? null : EditModeDisplay.HolderName(named),
                isAi = standing.RequesterKind == ActorKind.Automation,
                isViewer,
                state = standing.Answer switch
                {
                    CaseEditRequestAnswer.Accepted => "accepted",
                    CaseEditRequestAnswer.Declined => "declined",
                    CaseEditRequestAnswer.Withdrawn => "withdrawn",
                    _ => view.RequestIsPending ? "pending" : "unanswered"
                },
                answerBy = standing.RequestedAtUtc + CaseEditAuthority.RequestAnswerWindow
            };
        }

        return new JsonResult(new { stamp = view.Stamp, version = view.Version, holder, request });
    }

    private async Task<string> EditConflictMessageAsync(
        Guid imageIntakeId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var active = await editScopes.GetActiveAsync(
            EditScopeKind.ImageIntake, imageIntakeId, actor, cancellationToken);
        if (active is null)
        {
            return "Another member of staff is editing this Vehicle images. Reload to try again.";
        }

        var isSelf = EditScopeAuthority.IsHolder(active.HolderKind, active.Holder, actor);
        var holder = isSelf
            ? CaseEditAuthorityHolder.Unnamed
            : await describeEditAuthorityHolder.ExecuteAsync(
                active.HolderKind,
                active.Holder,
                actor,
                cancellationToken);
        return EditModeDisplay.HeldBy(RecordName, holder, isSelf);
    }

    /// <summary>
    /// The release a leaving page beacons. It is not an operator action: it
    /// answers 204 whether or not a scope was still there to release, so a
    /// duplicate beacon and a beacon that lost a race with Cancel are both
    /// ordinary outcomes. Antiforgery is validated as it is for every post.
    /// </summary>
    public async Task<IActionResult> OnPostReleaseScopeBeaconAsync(
        Guid id,
        string? editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(editLeaseToken))
        {
            return new NoContentResult();
        }

        try
        {
            await editScopes.ReleaseAsync(
                new(
                    EditScopeKind.ImageIntake,
                    id,
                    actor,
                    $"image-intake-edit-beacon:{Guid.NewGuid():N}",
                    editLeaseToken),
                cancellationToken);
        }
        catch (Exception exception)
            when (exception is EditScopeExpiredException or EditScopeConflictException)
        {
            // The scope has already gone or has already been re-claimed by a
            // newer window of this operator's own session.
        }
        return new NoContentResult();
    }
}
