using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Web.Presentation;
using Labels = Pegasus.Web.Presentation.OperatorLabels.Upload;

namespace Pegasus.Web.Pages;

/// <summary>
/// A stored upload of one file (v30 Upload E): the same review surface as a
/// group of several, with its one decision on the right.
/// </summary>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
public sealed class UploadStatusModel(
    IQueuedIntakeStatusQueries queries,
    IUploadOutcomeQueries outcomeQueries,
    IUploadCaseDecision caseDecision,
    IGetIntake getIntake,
    ISearchCases searchCases,
    IIntakeSubmissionGroupStore submissionGroups,
    IDeclineImageMatch declineImageMatch,
    GetUnidentifiedItemContext unidentifiedContexts,
    TimeProvider timeProvider) : UploadReviewPageModel(caseDecision, unidentifiedContexts)
{
    public QueuedIntakeStatus Status { get; private set; } = null!;

    public bool IsDuplicate { get; private set; }

    /// <summary>
    /// The confirmation outcome, once processing has left Received/Processing.
    /// Built from the same status read this page already queries — no second
    /// endpoint, no second poll.
    /// </summary>
    public UploadOutcomeView? Outcome { get; private set; }

    /// <summary>The file's receipt, staged or processed, for its size, kind and image.</summary>
    public IntakeReceipt? Receipt { get; private set; }

    /// <summary>
    /// How long before this page reloads itself, or null once the file has
    /// stopped moving and there is nothing left to wait for.
    /// </summary>
    public int? AutomaticRefreshMilliseconds =>
        Status.Status is QueuedIntakeStatusKind.Received or QueuedIntakeStatusKind.Processing
            ? UploadStatusRefresh.DelayMilliseconds(Status, timeProvider.GetUtcNow())
            : UploadReviewFile.AwaitsCustody(Receipt)
                ? UploadStatusRefresh.MinimumMilliseconds
                : null;

    /// <summary>
    /// The terminal failure value when the authenticated principal has no
    /// usable staff actor and the richer outcome cannot be built.
    /// </summary>
    public string? FailureReason =>
        Status.Status == QueuedIntakeStatusKind.Failed && Outcome is null
            ? OperatorLabels.IntakeFailure(Status.FailureCode)
            : null;

    /// <summary>What the page draws.</summary>
    public UploadReviewView Review { get; private set; } = null!;

    private Guid _receiptId;

    protected override IReadOnlyList<Guid> SearchReceiptIds =>
        Outcome is { Attach: { } attach } ? [attach.ReceiptId] : [];

    /// <param name="duplicate">
    /// Carried on the URL so the duplicate value survives the page's own refreshes.
    /// </param>
    /// <param name="q">The Find term.</param>
    /// <param name="register">Opens Register images, for a browser without script.</param>
    public async Task<IActionResult> OnGetAsync(
        Guid id,
        bool duplicate,
        string? q,
        bool register,
        CancellationToken cancellationToken)
    {
        var status = await queries.GetAsync(id, cancellationToken);
        if (status is null)
        {
            return NotFound();
        }

        Status = status;
        IsDuplicate = duplicate;
        // The URL names the staged receipt; once processed, the receipt this
        // page shows is the processed one. This one derivation feeds the
        // receipt read, the outcome and the sibling-group check here, and the
        // retry guard (SurfaceContainsReceiptAsync) returns false unless the
        // posted receipt is exactly this id, so the two can never differ.
        _receiptId = status.ProcessedReceiptId ?? status.StagedReceiptId;

        if (TryGetActor(out var actor))
        {
            // One receipt read serves the sibling-group check, the outcome and
            // the page.
            Receipt = await getIntake.ExecuteAsync(new(_receiptId, actor), cancellationToken);
            if (await FindManualSiblingGroupAsync(Receipt, cancellationToken) is { } group)
            {
                return RedirectToPage("/UploadGroupStatus", new { id = group.Id });
            }

            if (status.Status is QueuedIntakeStatusKind.Complete or QueuedIntakeStatusKind.Failed)
            {
                Outcome = await outcomeQueries.BuildAsync(
                    status, Receipt, submissionGroupId: null, actor, cancellationToken);
            }

            await SearchAsync(q, actor, cancellationToken);
        }

        await BuildReviewAsync(id, register, cancellationToken);
        return Page();
    }

    /// <summary>
    /// What the page's script asks between reloads: whether the file is still
    /// moving, how long to wait before asking again, and its queue state. It
    /// reads the status, and the receipt only when the delay needs it, draws
    /// nothing and writes nothing.
    /// </summary>
    public async Task<IActionResult> OnGetStatusAsync(Guid id, CancellationToken cancellationToken)
    {
        var status = await queries.GetAsync(id, cancellationToken);
        if (status is null)
        {
            return NotFound();
        }

        Status = status;
        if (status.Status is not (QueuedIntakeStatusKind.Received or QueuedIntakeStatusKind.Processing)
            && TryGetActor(out var actor))
        {
            Receipt = await getIntake.ExecuteAsync(
                new(status.ProcessedReceiptId ?? status.StagedReceiptId, actor), cancellationToken);
        }

        return new JsonResult(UploadStatusAnswer.Of(
            AutomaticRefreshMilliseconds,
            [UploadStatusAnswerMember.Of(status.StagedReceiptId, status.Status)]));
    }

    /// <summary>
    /// Leave undecided. Where Leave declines the image match the
    /// decline is recorded; anywhere else nothing is written and the post
    /// returns to Upload, as the plain link the page then shows does.
    /// </summary>
    public async Task<IActionResult> OnPostLeaveAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        var status = await queries.GetAsync(id, cancellationToken);
        if (status is null)
        {
            return NotFound();
        }

        try
        {
            var receipt = await getIntake.ExecuteAsync(
                new(status.ProcessedReceiptId ?? status.StagedReceiptId, actor), cancellationToken);
            var group = receipt is null
                ? null
                : await submissionGroups.FindForMemberSourceAsync(receipt.SourceIdentity, cancellationToken);
            if (group is not null)
            {
                // The outcome as the page builds it, for the same rule the page offers Leave by.
                var outcome = status.Status is QueuedIntakeStatusKind.Complete or QueuedIntakeStatusKind.Failed
                    ? await outcomeQueries.BuildAsync(status, receipt, submissionGroupId: null, actor, cancellationToken)
                    : null;
                var awaitsDecision = AwaitsDecision(status, outcome);
                ImageMatchLeaveFile[] files = [LeaveFile(outcome, receipt)];
                // An upload already left is answered as done.
                if (group.ImageMatchDeclined is not null || ImageMatchLeave.IsOffered(awaitsDecision, files))
                {
                    await declineImageMatch.ExecuteAsync(group.Id, awaitsDecision, files, actor, cancellationToken);
                }
            }
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToPage("/Upload");
    }

    private async Task BuildReviewAsync(Guid id, bool register, CancellationToken cancellationToken)
    {
        var haveActor = TryGetActor(out var actor);
        var unreadable = Receipt is { Decision: IntakeDecision.Unsupported or IntakeDecision.TechnicalFailure }
            && Outcome is { Kind: UploadOutcomeKind.NeedsReview or UploadOutcomeKind.CannotBecomeCase };
        var phase = UploadReviewPhase.Report;
        UploadReviewReport? report = null;
        UploadReviewDestination? destination = null;
        UploadOutcomeAction? proposal = null;
        IReadOnlyList<UploadCaseSuggestion> suggestions = [];
        switch (Status.Status)
        {
            case QueuedIntakeStatusKind.Received or QueuedIntakeStatusKind.Processing:
                phase = UploadReviewPhase.Pending;
                break;
            case QueuedIntakeStatusKind.Failed:
                report = new(Labels.ReviewRequiredEyebrow, "The file could not be processed", Outcome?.Message ?? FailureReason, Outcome?.PrimaryAction);
                break;
            default:
                switch (Outcome)
                {
                    case null or { Kind: UploadOutcomeKind.Working }:
                        phase = UploadReviewPhase.Pending;
                        break;
                    case { Kind: UploadOutcomeKind.Attached } attached:
                        phase = UploadReviewPhase.Attached;
                        destination = haveActor
                            ? await UploadReviewDestinations.LookupAsync(searchCases, actor!, Receipt?.CurrentCaseReference, attached.PrimaryAction?.Url, cancellationToken)
                            : null;
                        break;
                    case { Attach: { } attach } open:
                        phase = UploadReviewPhase.Decision;
                        suggestions = attach.SuggestedDestinations;
                        proposal = open.Kind == UploadOutcomeKind.ReadyToCreate ? open.PrimaryAction : null;
                        break;
                    case { Kind: UploadOutcomeKind.ImageCaseRegistered } registered:
                        report = new(Labels.CompleteEyebrow, OperatorLabels.UploadDecision.VehicleImages, registered.Record is { } state ? $"{Labels.RegisteredAutomatically} · {state.State}" : registered.Message, registered.PrimaryAction);
                        break;
                    case { Kind: UploadOutcomeKind.Resolved } resolved:
                        report = new(Labels.CompleteEyebrow, resolved.StateLabel, resolved.Message, resolved.PrimaryAction);
                        break;
                    case { Kind: UploadOutcomeKind.NeedsReview } review:
                        report = new(
                            Labels.ReviewRequiredEyebrow,
                            unreadable ? Labels.UnreadableTitle : "This upload needs review",
                            unreadable ? Labels.UnreadableSentence : review.Message,
                            review.PrimaryAction is { } action ? action with { Label = Labels.OpenUnidentified } : null);
                        break;
                    case var other:
                        report = new(Labels.ReviewRequiredEyebrow, other.StateLabel, other.Message, other.PrimaryAction);
                        break;
                }

                break;
        }

        var attachReceiptId = Outcome?.Attach?.ReceiptId ?? UploadCaseConfirmation?.ReceiptId ?? UploadCaseDraft?.ReceiptId ?? _receiptId;
        var receiptVersion = UploadCaseConfirmation?.Input.ExpectedReceiptVersion
            ?? UploadCaseDraft?.ExpectedReceiptVersion
            ?? Outcome?.Attach?.ReceiptVersion
            ?? Receipt?.Version
            ?? 0;
        var registration = haveActor && phase is UploadReviewPhase.Decision or UploadReviewPhase.Report
            ? await RegistrationOfferAsync(Outcome?.UnidentifiedItemId, actor!, cancellationToken)
            : null;
        var known = suggestions.Concat(SearchResults);
        Review = new UploadReviewView(
            phase,
            Status.ReceivedAtUtc,
            [ReviewFile(unreadable)],
            0,
            $"/Upload/Status/{id:D}",
            "Attach",
            UploadCaseConfirmation?.Input.OperationId ?? UploadCaseDraft?.OperationId ?? Guid.NewGuid(),
            new Dictionary<Guid, long> { [attachReceiptId] = receiptVersion })
        {
            NowUtc = timeProvider.GetUtcNow(),
            AutoRefreshMilliseconds = AutomaticRefreshMilliseconds,
            StatusUrl = $"/Upload/Status/{id:D}?handler=Status",
            Error = TempData["UploadConfirmationError"] as string,
            IsDuplicate = IsDuplicate,
            Candidates = suggestions.Select(UploadReviewCandidate.From).ToArray(),
            SearchResults = SearchResults.Select(UploadReviewCandidate.From).ToArray(),
            SearchTerm = SearchTerm,
            SearchFailed = SearchFailed,
            Record = Outcome?.Record is { } record ? new UploadReviewRecord(record.Reference, $"{Labels.RegisteredAutomatically} · {record.State}", record.Url) : null,
            Proposal = proposal is null ? null : proposal with { Label = Labels.Proposal },
            Destination = destination,
            Report = report,
            Confirmation = ReviewConfirmation(UploadCaseConfirmation, known),
            CouldNotBeReadCount = unreadable ? 1 : 0,
            LeaveDeclinesImageMatch = ImageMatchLeave.IsOffered(
                phase == UploadReviewPhase.Decision, [LeaveFile(Outcome, Receipt)]),
            SingleReceiptId = attachReceiptId,
            Registration = registration,
            OpenRegister = register && registration is not null
        };
    }

    /// <summary>
    /// The file awaits its decision: processed, with an add-to-Case decision
    /// open, which is when the review below is in its Decision phase.
    /// </summary>
    private static bool AwaitsDecision(QueuedIntakeStatus status, UploadOutcomeView? outcome) =>
        status.Status == QueuedIntakeStatusKind.Complete
        && outcome is { Attach: not null }
        && outcome.Kind is not (UploadOutcomeKind.Working or UploadOutcomeKind.Attached);

    /// <summary>The file as Leave reads it: whether its outcome is a possible match, and its receipt.</summary>
    private static ImageMatchLeaveFile LeaveFile(UploadOutcomeView? outcome, IntakeReceipt? receipt) =>
        new(outcome is { Kind: UploadOutcomeKind.PossibleMatch }, receipt);

    private UploadReviewFile ReviewFile(bool unreadable)
    {
        var (label, tone) = (Status.Status, Outcome?.Kind) switch
        {
            (QueuedIntakeStatusKind.Received, _) => (Labels.StateReceived, "is-running"),
            (QueuedIntakeStatusKind.Processing, _) => (Labels.StateProcessing, "is-running"),
            (QueuedIntakeStatusKind.Failed, _) => (Labels.StateFailed, "is-error"),
            (_, null or UploadOutcomeKind.Working) => (Labels.StateProcessing, "is-running"),
            (_, UploadOutcomeKind.Attached) => (Labels.StateAdded, "is-done"),
            _ when unreadable => (Labels.StateCouldNotBeRead, "is-error"),
            _ => (Labels.StateReady, string.Empty)
        };
        // The staged file's media type is known before processing has read it.
        var mediaType = Receipt?.MediaType ?? Status.MediaType;
        return new UploadReviewFile(
            0,
            Status.StagedReceiptId,
            Status.SourceFileName,
            Receipt?.SourceLength,
            Labels.Kind(mediaType, Status.SourceFileName),
            UploadReviewFile.ImageUrlOf(Status.StagedReceiptId, mediaType, Status.SourceHash ?? Receipt?.SourceHash),
            Receipt is null ? null : $"/Received/{Receipt.Id:D}/Source",
            label,
            tone,
            unreadable)
        {
            Photographs = UploadReviewFile.PhotographsOf(Receipt)
        };
    }

    protected override IActionResult RedirectToSurface(Guid id) =>
        RedirectToPage("/UploadStatus", new { id });

    protected override Task<IActionResult> RenderSurfaceAsync(
        Guid surfaceId,
        CancellationToken cancellationToken) =>
        OnGetAsync(surfaceId, duplicate: false, q: null, register: false, cancellationToken: cancellationToken);

    /// <summary>
    /// The Unidentified item this file's outcome names, read afresh; none while
    /// the file is still moving or when it belongs to a group, whose own
    /// surface owns the decision.
    /// </summary>
    protected override async Task<Guid?> FindSurfaceUnidentifiedItemAsync(
        Guid surfaceId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var status = await queries.GetAsync(surfaceId, cancellationToken);
        if (status is not { Status: QueuedIntakeStatusKind.Complete })
        {
            return null;
        }

        var receipt = await getIntake.ExecuteAsync(
            new(status.ProcessedReceiptId ?? status.StagedReceiptId, actor), cancellationToken);
        if (await FindManualSiblingGroupAsync(receipt, cancellationToken) is not null)
        {
            return null;
        }

        var outcome = await outcomeQueries.BuildAsync(
            status, receipt, submissionGroupId: null, actor, cancellationToken);
        return outcome.UnidentifiedItemId;
    }

    protected override async Task<bool> SurfaceContainsReceiptAsync(
        Guid surfaceId,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        var status = await queries.GetAsync(surfaceId, cancellationToken);
        if (status is null || (status.ProcessedReceiptId ?? status.StagedReceiptId) != receiptId
            || !TryGetActor(out var actor))
        {
            return false;
        }

        var receipt = await getIntake.ExecuteAsync(new(receiptId, actor), cancellationToken);
        return await FindManualSiblingGroupAsync(receipt, cancellationToken) is null;
    }

    private async Task<IntakeSubmissionGroup?> FindManualSiblingGroupAsync(
        IntakeReceipt? receipt,
        CancellationToken cancellationToken)
    {
        if (receipt is null)
        {
            return null;
        }

        var group = await submissionGroups.FindForMemberSourceAsync(
            receipt.SourceIdentity, cancellationToken);
        return group is { Channel: IntakeSourceChannel.ManualUpload, HasSiblingMembers: true }
            ? group
            : null;
    }
}
