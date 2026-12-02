using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
    /// A colleague holds a live scope that an authorised editor may take over. The viewer's own
    /// scope is never taken over: Edit simply claims it back.
    /// </summary>
    public bool CanTakeOverEdit { get; private set; }

    /// <summary>
    /// The viewer holds a live scope from another window; Edit replaces it without a takeover.
    /// </summary>
    public bool ViewerHoldsEditScope { get; private set; }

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
        var activeScopeRead = !IsEditing && hasActor
            && StaffAuthorization.IsAuthorized(actor!, StaffAccessRight.PerformCasework)
                ? reads.Start(token => editScopes.GetActiveAsync(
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
        if (activeScopeRead is not null && await activeScopeRead is { } active)
        {
            ViewerHoldsEditScope = EditScopeAuthority.IsHolder(active.HolderKind, active.Holder, actor!);
            CanTakeOverEdit = !ViewerHoldsEditScope;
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
        catch (EditScopeExpiredException)
        {
            return new ConflictObjectResult("Editing this Vehicle images record has ended. Reload it before making further changes.");
        }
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
