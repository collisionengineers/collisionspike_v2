using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Pegasus.Core.Actors;
using Pegasus.Core.AiWork;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Email;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Mail;

/// <summary>
/// One retained message.
/// </summary>
/// <remarks>
/// Reads one retained message and invokes the existing Core commands for its
/// classification, Case association and post-report AI job. The Inbox opens it
/// in a dialog over the list, fetched from the <c>Dialog</c> handler; this page
/// is the same record for a new tab and for no script.
/// </remarks>
/// <summary>The next action a message's classification offers.</summary>
public enum MessageOffer
{
    CreateCase,
    OpenTriage,
    RegisterImages
}

public sealed class MessageModel(
    GetRetainedMail getRetainedMail,
    StartQueryResponse startQueryResponse,
    IAiJobQueries aiJobQueries,
    IAiJobStore aiJobStore,
    ISendToAiControl sendToAiControl,
    TimeProvider clock,
    CorrectRetainedMailClassification correctClassification,
    ISearchCases searchCases,
    IGetCaseHeader getCaseHeader,
    Pegasus.Core.Triage.IGetTriage getTriage,
    IIntakeAssociationDestinationQueries destinations,
    IStaffMailSend staffMailSend,
    IStaffMailAttachmentResolver attachmentResolver,
    IApprovedMailboxStore approvedMailboxes,
    ICaseInstructionEmailQueries caseSendFrom,
    IGetIntake getIntake,
    OneCommandEditAuthority editAuthority,
    ILinkIntake linkIntake,
    IReverseIntakeLink reverseIntakeLink,
    IOpenCaseQuery openCaseQuery,
    IMarkCaseQueryDone markCaseQueryDone,
    DismissRetainedMail dismissRetainedMail,
    RestoreRetainedMail restoreRetainedMail,
    IGetRetainedMailOutcome messageOutcome,
    IRenderMailAsSent asSentRenderer,
    GetIntakeOfferedActions offeredActions,
    Pegasus.Web.Intake.StaffIntakeActions intakeActions,
    RenderCaseRejectionEmail renderCaseRejection,
    ILogger<MessageModel> logger) : StaffPageModel
{
    /// <summary>
    /// The message's outcome in operator words (message planning, 13 September):
    /// Case created, Linked to Case, Unidentified, Vehicle images, Could not be
    /// read (with the reason) or Processing failed. Said once, as a chip beside
    /// the Case in the head (v54 D12); it links only to an Image Intake or
    /// Unidentified record, because the Case is linked beside it.
    /// </summary>
    public sealed record MailOutcome(
        string Label,
        string Tone,
        string? Href = null,
        string? LinkText = null,
        string? Reason = null);

    /// <summary>The head's outcome chip; null where there is nothing to state beyond what Type says.</summary>
    public MailOutcome? Outcome { get; private set; }

    /// <summary>
    /// One file of a conversation message: its Type word, its glyph, and what
    /// its row offers (v54 D10). A file with a retained asset
    /// has its download; an image or a PDF is also viewed inline, and a Word
    /// file Box holds as its PDF rendering. A file with no asset is a plain row.
    /// </summary>
    /// <param name="DownloadHref">The retained file itself; null where the message's files were not retained as assets.</param>
    /// <param name="ViewHref">The inline address the viewer draws; null where it draws nothing of the file's own.</param>
    /// <param name="ViewMediaType">What the viewer draws <paramref name="ViewHref"/> as.</param>
    /// <param name="PdfHref">The PDF rendering of a Word file Box holds.</param>
    public sealed record ConversationFile(
        RetainedMailAttachment Attachment,
        string? TypeLabel,
        string Glyph,
        string? DownloadHref = null,
        string? ViewHref = null,
        string? ViewMediaType = null,
        string? PdfHref = null);

    /// <summary>
    /// One message of the dialog's stack (v54 D1 to D4): who sent it, its
    /// direction, its recipients line, its time, its text and its files.
    /// </summary>
    /// <param name="Key">The message's id, or <c>quoted-N</c> for a quoted message Pegasus does not keep.</param>
    /// <param name="DirectionCode">received, sent or quoted.</param>
    /// <param name="TimeAttribute">The <c>datetime</c> value of its time; null where the time is the header's own text or absent.</param>
    /// <param name="Body">The presented text; null when it has none.</param>
    /// <param name="AsSentId">The kept message whose view as sent the row offers (v54 D5, D6); null when it offers none.</param>
    /// <param name="AsSentVersion">The kept original's version, which names the view's address; null when not known.</param>
    public sealed record ConversationRow(
        string Key,
        string DirectionCode,
        string DirectionLabel,
        string Who,
        string? Address,
        IReadOnlyList<string> RouteParts,
        string? TimeAttribute,
        string? TimeText,
        string Excerpt,
        MailBodyPresentation.Presented? Body,
        IReadOnlyList<ConversationFile> Files,
        bool IsOpened,
        Guid? AsSentId = null,
        string? AsSentVersion = null);

    private IReadOnlyList<ConversationRow>? conversationRows;

    /// <summary>
    /// The conversation, oldest first, as the dialog stacks it. A message read
    /// without its conversation is one row of its own.
    /// </summary>
    public IReadOnlyList<ConversationRow> ConversationRows => conversationRows ??= BuildConversationRows();

    /// <summary>The list this message was opened from was the Dismissed scope.</summary>
    public bool ListDismissed { get; private set; }

    public bool IsDismissed => Detail.Summary.DismissedAtUtc is not null;

    /// <summary>
    /// The record is drawn for the Inbox dialog: its forms carry <c>dialog</c>,
    /// so a write lands back on the Inbox with this message open (v41 I2).
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "dialog")]
    public bool InDialog { get; set; }

    /// <summary>
    /// The keys a link post that could not settle its edit authority keeps on
    /// the redrawn form, so the retry is the same confirmation.
    /// </summary>
    public string? RetainedLeaseOperationKey { get; private set; }

    public string? RetainedOperationKey { get; private set; }

    public IReadOnlyList<MailClassificationSelection.SelectionOption> ClassificationOptions =>
        MailClassificationSelection.TypeSelectOptionsFor(Detail.Summary.CaseId is not null);

    /// <summary>
    /// The list scope this message was opened from, carried through untouched so
    /// Back reconstructs the exact position the operator left.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "mailbox")]
    public string? MailboxFilter { get; set; }

    [BindProperty(SupportsGet = true, Name = "folder")]
    public string? FolderFilter { get; set; }

    [BindProperty(SupportsGet = true, Name = "pageNumber")]
    public int? PageNumber { get; set; }

    [BindProperty(SupportsGet = true, Name = "search")]
    public string? SearchTerm { get; set; }

    [BindProperty(SupportsGet = true, Name = "queue")]
    public string? QueueFilter { get; set; }

    /// <summary>The list's sort toggle state this message was opened from.</summary>
    [BindProperty(SupportsGet = true, Name = "sort")]
    public string? SortOrder { get; set; }

    public bool OldestFirst { get; private set; }

    private bool NoCaseFoundFilter { get; set; }

    [BindProperty]
    public int ExpectedClassificationVersion { get; set; }

    [BindProperty]
    public string? ClassificationKey { get; set; }

    [BindProperty]
    public string? CorrectionReason { get; set; }

    [BindProperty]
    public string? WorkType { get; set; }

    [BindProperty(SupportsGet = true, Name = "compose")]
    public string? CorrespondenceMode { get; set; }

    [BindProperty(SupportsGet = true, Name = "mailOperationId")]
    public Guid? CorrespondenceOperationId { get; set; }

    /// <summary>
    /// The reply composer's Mark query done tick: the replied message's own
    /// open query is marked done when the Sent item is observed. Pre-ticked
    /// when the composer was reached from Answer query or an AI draft on that
    /// message.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "markQueryDone")]
    public bool MarkQueryDone { get; set; }

    /// <summary>
    /// The reply composer's Delete case correspondence tick, offered exactly
    /// where Mark query done is: once the
    /// Sent item is observed, the Worker moves the Case's received e-mails to
    /// Deleted Items. Never set by a link and never drawn from what was
    /// posted, so it is unticked on every open and after a refused send.
    /// </summary>
    [BindProperty]
    public bool DeleteCaseCorrespondence { get; set; }

    /// <summary>Whether this message holds an open query on its linked Case.</summary>
    public bool MessageHoldsOpenQuery { get; private set; }

    /// <summary>
    /// The Draft ready Query response job the composer was opened on:
    /// its text prefills Message, and the send carries the job so an accepted
    /// send completes it. Cleared when the job is no longer that draft.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "aiJob")]
    public Guid? AiJobId { get; set; }

    /// <summary>
    /// The template a reply's composer first opens on. Only the Case rejection
    /// is one, named by Close case's landing; any other value pre-fills
    /// nothing.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "template")]
    public string? Template { get; set; }

    /// <summary>The draft the composer holds, for its one AI line; null when none applied.</summary>
    public AiJobRecord? AiDraft { get; private set; }

    /// <summary>
    /// The live Query response job for this message, which the record bar
    /// draws in place of **Draft reply with AI**: pending while Queued or
    /// Taken, **Reply with AI draft** once Draft ready.
    /// </summary>
    public QueryDraft? QueryResponseJob { get; private set; }

    /// <summary>
    /// The Case page the dialog was opened from: the Case whose
    /// Correspondence or Queries list holds the message. A write made in the
    /// dialog returns there with the message open, and the dialog states no
    /// list scope. Honoured only as <see cref="ReturnCase"/>, once it is the
    /// message's own Case; any other id is ignored.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "returnCase")]
    public Guid? ReturnCaseId { get; set; }

    /// <summary>The Case page's list the dialog was opened from: <c>files</c> (Correspondence) or <c>queries</c>.</summary>
    [BindProperty(SupportsGet = true, Name = "returnSection")]
    public string? ReturnSection { get; set; }

    /// <summary>The checked return Case: <see cref="ReturnCaseId"/> when it is the message's own Case, else null.</summary>
    public Guid? ReturnCase { get; private set; }

    /// <summary>The return Case's Case/PO, for the record page's way back to it.</summary>
    public string? ReturnCaseReference { get; private set; }

    /// <summary>The return Case is a Triage Case, whose Correspondence is under its Files tab.</summary>
    private bool returnCaseIsTriage;

    /// <summary>The return list as every form and link carries it; null without a return Case.</summary>
    public string? ReturnSectionRouteValue => ReturnCase is null
        ? null
        : string.Equals(ReturnSection, "queries", StringComparison.Ordinal) ? "queries" : "files";

    /// <summary>
    /// The return Case page's <c>section</c>, as its own section links name
    /// it; a Triage Case has no sections.
    /// </summary>
    public string? ReturnCaseSection => returnCaseIsTriage ? null : ReturnSectionRouteValue;

    /// <summary>
    /// The tab the return list is under, as the Files tabs remember it in the
    /// address (<c>#case-files-correspondence</c>, a Triage Case's
    /// <c>#triage-files-correspondence</c>); Queries is a section of its own.
    /// </summary>
    public string? ReturnCaseFragment => ReturnSectionRouteValue switch
    {
        "files" => returnCaseIsTriage ? "triage-files-correspondence" : "case-files-correspondence",
        _ => null
    };

    /// <summary>Whether the reply form offers the tick: a reply or reply-all to a message that holds an open query.</summary>
    public bool OffersMarkQueryDone =>
        CorrespondenceMode is "reply" or "reply-all" && MessageHoldsOpenQuery;

    /// <summary>
    /// The one Case / PO field of the Reply/Forward composer: it searches as
    /// staff type and takes a typed reference as it is. Choosing a Case from
    /// its list fixes that Case and its version.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "correspondenceCaseReference")]
    public string? CorrespondenceCaseReference { get; set; }

    /// <summary>The reference whose version <see cref="ExpectedCorrespondenceCaseVersion"/> fixed; null when none was chosen.</summary>
    [BindProperty]
    public string? FixedCorrespondenceCaseReference { get; set; }

    [BindProperty]
    public string? SelectedCorrespondenceCaseReference { get; set; }

    [BindProperty]
    public long ExpectedCorrespondenceCaseVersion { get; set; }

    /// <summary>
    /// One box per address, which staff change before sending on every mode:
    /// a Reply starts on the original's
    /// reply targets, Reply all on all its recipients, a Forward empty.
    /// </summary>
    [BindProperty]
    public List<string> CorrespondenceTo { get; set; } = [];

    /// <summary>The mailbox staff chose for Reply or Reply all; none leaves from the default.</summary>
    [BindProperty]
    public Guid? CorrespondenceFromMailboxId { get; set; }

    [BindProperty]
    public List<string> CorrespondenceCc { get; set; } = [];

    [BindProperty]
    public string? CorrespondenceSubject { get; set; }

    [BindProperty]
    public string? CorrespondenceBody { get; set; }

    [BindProperty]
    public List<string> SelectedAttachments { get; set; } = [];

    // Nullable on purpose: a non-nullable bound string is implicitly required,
    // and every post from this page that is not the compose form (a correction,
    // a dismissal) omits it. Send validates it itself below.
    [BindProperty]
    public string? CorrespondenceOperationKey { get; set; } = NewOperationKey();

    [TempData]
    public string? ClassificationNotice { get; set; }

    [TempData]
    public string? AssociationNotice { get; set; }

    [TempData]
    public string? QueryResponseNotice { get; set; }

    [TempData]
    public string? CorrespondenceNotice { get; set; }

    /// <summary>
    /// The line a reply composed on an AI draft returns when its send left the
    /// job as it was, kept across the redirect to its send status.
    /// </summary>
    [TempData]
    public string? AiJobNotCompletedNotice { get; set; }

    public RetainedMailDetail Detail { get; private set; } = null!;

    public IReadOnlyList<AiJobRecord> AiJobs { get; private set; } = [];

    public bool IsQueryResponseSource { get; private set; }

    public string? QueryResponseCondition { get; private set; }

    public bool QueryResponseEnabled =>
        IsQueryResponseSource && QueryResponseCondition is null;

    public IntakeReceipt? AssociationReceipt { get; private set; }

    /// <summary>What the message's receipt offers right now; none once a Case holds it.</summary>
    public IntakeOfferedActions Offers { get; private set; } = IntakeOfferedActions.None;

    /// <summary>
    /// The one next action the current classification calls for (operator,
    /// 1 October 2026): staff press it; nothing runs on its own. Absent when
    /// the classification names none, the receipt no longer qualifies, or a
    /// Case already holds the message.
    /// </summary>
    public MessageOffer? Offer =>
        AssociationReceipt is not { CurrentCaseId: null }
            ? null
            : Detail.Classification?.Current is { IsClassified: true, Category: { } category }
                ? category switch
                {
                    MailCategory.NewInstruction when Offers.CanCreateCase => MessageOffer.CreateCase,
                    MailCategory.TriageRequest when Offers.CanOpenTriage => MessageOffer.OpenTriage,
                    _ => null
                }
                : Offers.CanRegisterImages ? MessageOffer.RegisterImages : null;

    public CaseHeader? CurrentCase { get; private set; }

    /// <summary>
    /// The Case the message is linked to, of either kind, in the shape of a
    /// link destination: the version its link authority is checked against
    /// and, for a Triage Case, its Triage state. A Triage Case has no Case
    /// workflow, so <see cref="CurrentCase"/> is null for it.
    /// </summary>
    public IntakeAssociationDestination? CurrentDestination { get; private set; }

    /// <summary>
    /// Whether Link to Case is drawn, with its reason dialog and the Case / PO
    /// picker: the message is not linked and its decision leaves a Case to link
    /// it to (Core's <see cref="IntakeAssociationDestinationPolicy.CanOffer"/>).
    /// </summary>
    public bool OffersLinkToCase =>
        AssociationReceipt is { } receipt
        && IntakeAssociationDestinationPolicy.CanOffer(receipt);

    /// <summary>
    /// Whether Change linked Case is drawn: the message is linked and its
    /// decision leaves a Case to link it to (Core's
    /// <see cref="IntakeAssociationDestinationPolicy.CanOfferToChange"/>).
    /// </summary>
    public bool OffersChangeLinkedCase =>
        CurrentDestination is not null
        && !ReturnCaseIsBeingEdited
        && AssociationReceipt is { } receipt
        && IntakeAssociationDestinationPolicy.CanOfferToChange(receipt);

    /// <summary>Whether Unlink is drawn, with its reason dialog: the message is linked.</summary>
    public bool OffersUnlink => CurrentDestination is not null && !ReturnCaseIsBeingEdited;

    /// <summary>
    /// The Case page the dialog was opened from is in this member of staff's
    /// edit session: its edit lease is theirs, and the lease refuses a link
    /// write, so Change and Unlink are not drawn for it.
    /// </summary>
    private bool ReturnCaseIsBeingEdited =>
        ReturnCase is { } returnCaseId
        && CurrentCase is { ActiveEditLease: { } lease } linked
        && linked.Summary.CaseId == returnCaseId
        && TryGetActor(out var actor)
        && CaseEditAuthority.IsHolder(lease.HolderKind, lease.Holder, actor);

    public MailFolderScope ListFolder { get; private set; } = MailFolderScope.Inbox;

    /// <summary>
    /// True where the message is no longer inside the list scope it was opened
    /// from. It still renders; the screen states the mismatch and offers the way
    /// back rather than replacing the message with a not-found.
    /// </summary>
    public bool OutsideListScope { get; private set; }

    /// <summary>The send-ready mailbox that holds the message, which Forward sends as.</summary>
    public ApprovedMailbox? CorrespondenceMailbox { get; private set; }

    /// <summary>Which mailboxes Reply and Reply all may leave from, and the default (<see cref="StaffMailAnswer"/>).</summary>
    public StaffMailAnswer ReplyAnswer { get; private set; } = StaffMailAnswer.None;

    public CaseHeader? CorrespondenceCase { get; private set; }

    private bool correspondenceMailboxResolved;

    private bool correspondenceCaseResolved;

    private bool attachmentOptionsRead;

    private bool retainedOperationRead;

    private bool aiDraftApplied;

    public IReadOnlyList<StaffMailAttachmentOption> AvailableAttachments { get; private set; } = [];

    public bool StaffMailAvailable => staffMailSend is not UnavailableStaffMailSend;

    public StaffMailOperation? CorrespondenceOperation { get; private set; }

    public bool CanCorrespond => CanForward || CanReply;

    /// <summary>
    /// The dialog draws only its composer: the subject alone in its head, and
    /// neither the context bar nor the conversation.
    /// </summary>
    public bool DialogComposing => InDialog && CanCorrespond && CorrespondenceMode is not null;

    public bool CanForward => StaffMailAvailable && CorrespondenceMailbox is not null;

    public bool CanReply => StaffMailAvailable && ReplyAnswer.CanSend && StaffMailReplyRecipients.Reply(Detail).To.Length > 0;

    /// <summary>The mailbox a send in <paramref name="mode"/> leaves from; none when it cannot be sent.</summary>
    private ApprovedMailbox? SenderFor(StaffMailComposeMode mode) => mode == StaffMailComposeMode.Forward
        ? CorrespondenceMailbox
        : ReplyAnswer.Sender(CorrespondenceFromMailboxId);

    public Task<IActionResult> OnGetAsync(
        Guid id,
        CancellationToken cancellationToken) =>
        ShowAsync(id, inDialog: false, cancellationToken);

    /// <summary>
    /// The record as the Inbox's message dialog, fetched on open: the same read,
    /// actor and refusals as the page, and like it a read that changes nothing.
    /// One reader serves the page and the dialog.
    /// </summary>
    public Task<IActionResult> OnGetDialogAsync(
        Guid id,
        CancellationToken cancellationToken) =>
        ShowAsync(id, inDialog: true, cancellationToken);

    private async Task<IActionResult> ShowAsync(
        Guid id,
        bool inDialog,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!TryParseListContext(out var listFolder))
        {
            return NotFound();
        }
        if (CorrespondenceMode is not null
            && !TryComposeMode(CorrespondenceMode, out _))
        {
            return NotFound();
        }

        InDialog = inDialog;
        ListFolder = listFolder;
        MailboxFilter = string.IsNullOrWhiteSpace(MailboxFilter) ? null : MailboxFilter.Trim();

        RetainedMailDetail? detail;
        try
        {
            // The dialog's composer stands alone, so only a read that draws
            // the record reads the conversation it stacks.
            detail = await getRetainedMail.ExecuteAsync(
                actor, id, SearchTerm, withConversation: !(inDialog && CorrespondenceMode is not null), cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException)
        {
            return NotFound();
        }

        if (detail is null)
        {
            return NotFound();
        }

        Detail = detail;
        await AcceptReturnCaseAsync(actor, detail.Summary, cancellationToken);
        OutsideListScope = IsOutsideListScope(detail, listFolder);
        await LoadAssociationSafelyAsync(actor, cancellationToken);
        await LoadAiJobContextAsync(cancellationToken);
        if (StaffMailAvailable)
        {
            await LoadRetainedOperationAsync(actor, cancellationToken);
            if (!await LoadCorrespondenceContextAsync(actor, initializeForm: true, cancellationToken))
            {
                CorrespondenceMode = null;
            }
        }
        else
        {
            CorrespondenceMode = null;
        }
        if (!DialogComposing)
        {
            await LoadOutcomeAsync(actor, cancellationToken);
        }
        if (inDialog)
        {
            return Partial("Shared/_MessageDialog", this);
        }
        return Page();
    }

    /// <summary>
    /// Takes the return Case once the Case page names one that lists the
    /// message: its own Case, or the Case whose Correspondence holds
    /// it, as a Sent item of a send made for the Case is held without being
    /// linked. Any other id is ignored, so a write never returns to a Case the
    /// query string names alone. Only a named Case that is not the message's
    /// own costs a read: the Case's Correspondence, as its page lists it.
    /// </summary>
    private async Task AcceptReturnCaseAsync(
        ActionActor actor,
        RetainedMailSummary summary,
        CancellationToken cancellationToken)
    {
        if (ReturnCase is not null || ReturnCaseId is not { } candidate || candidate == Guid.Empty)
        {
            return;
        }
        if (candidate == summary.CaseId)
        {
            ReturnCase = candidate;
            ReturnCaseReference = summary.CaseReference;
            returnCaseIsTriage = summary.IsTriageCase;
            return;
        }
        if (await CorrespondenceListsAsync(actor, candidate, summary.Id, cancellationToken) is { } listing)
        {
            ReturnCase = candidate;
            ReturnCaseReference = listing.Reference;
            returnCaseIsTriage = listing.IsTriage;
        }
    }

    /// <summary>
    /// Whether <paramref name="caseId"/>'s Correspondence lists the message,
    /// read as the Case page reads it: the Files section's list for a Case, the
    /// Triage record's for a Triage Case. The Case's reference and kind when
    /// it lists it; null when it does not (or the Case cannot be read).
    /// </summary>
    private async Task<(string Reference, bool IsTriage)?> CorrespondenceListsAsync(
        ActionActor actor,
        Guid caseId,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        try
        {
            // The documents are not read: only the Correspondence is wanted.
            var files = await HttpContext.RequestServices.GetRequiredService<IGetCaseFilesSection>()
                .ExecuteAsync(
                    new GetCaseSectionQuery(caseId, actor, Documents: Array.Empty<Pegasus.Core.Documents.CaseDocument>()),
                    cancellationToken);
            if (files is not null)
            {
                return files.CorrespondenceEmails.Any(email => email.RetainedMessageId == messageId)
                    ? (files.Frame.Summary.Reference, false)
                    : null;
            }
            var triage = await getTriage.ExecuteAsync(new(caseId, actor), cancellationToken);
            return triage is not null && triage.Correspondence.Any(email => email.RetainedMessageId == messageId)
                ? (triage.Record.Reference, true)
                : null;
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException or StaffAuthorizationException)
        {
            return null;
        }
    }

    /// <summary>
    /// <see cref="AcceptReturnCaseAsync(ActionActor, RetainedMailSummary, CancellationToken)"/>
    /// for a write that has not read the message: it is read only when a
    /// return Case is named, and before the write, so an Unlink still returns
    /// to the Case it unlinked from.
    /// </summary>
    private async Task AcceptReturnCaseAsync(ActionActor actor, Guid id, CancellationToken cancellationToken)
    {
        if (ReturnCase is not null || ReturnCaseId is not { } candidate || candidate == Guid.Empty)
        {
            return;
        }
        RetainedMailDetail? detail;
        try
        {
            detail = await getRetainedMail.ExecuteAsync(actor, id, cancellationToken);
        }
        catch (Exception exception) when (exception is ArgumentException or StaffAuthorizationException)
        {
            // The write refuses the same message and actor itself.
            return;
        }
        if (detail is not null)
        {
            await AcceptReturnCaseAsync(actor, detail.Summary, cancellationToken);
        }
    }

    /// <summary>A message's recipients line: its forwarder and its To and Cc recipients.</summary>
    private static List<string> RouteParts(RetainedMailDetail detail) =>
        RouteParts(IndexModel.ForwarderLine(detail.Summary), detail.ToAddresses, detail.CcAddresses);

    private static List<string> RouteParts(
        string? forwarder,
        IReadOnlyList<string> toAddresses,
        IReadOnlyList<string> ccAddresses)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(forwarder))
        {
            parts.Add($"Forwarded by {forwarder}");
        }
        if (toAddresses.Count > 0)
        {
            parts.Add($"To {string.Join(", ", toAddresses)}");
        }
        if (ccAddresses.Count > 0)
        {
            parts.Add($"Cc {string.Join(", ", ccAddresses)}");
        }
        return parts;
    }

    /// <summary>The longest a folded message's one line of text runs before it is cut.</summary>
    private const int ExcerptLength = 120;

    private const string SenderNotRecorded = "Sender not recorded";

    private List<ConversationRow> BuildConversationRows()
    {
        var summary = Detail.Summary;
        var openedId = summary.Id;
        // The opened message names its sender as the record always has: the
        // proven original sender of a staff forward, whose forwarder is on
        // its recipients line.
        var openedName = IndexModel.ForwarderLine(summary) is null ? summary.SenderDisplayName : null;
        var openedAddress = summary.EffectiveSenderAddress ?? summary.SenderAddress;
        if (Detail.Conversation is not { Count: > 0 } conversation)
        {
            return
            [
                Row(
                    openedId.ToString("D"),
                    Detail.Folder == MailFolderScope.Sent ? RetainedMailDirection.Sent : RetainedMailDirection.Received,
                    openedName,
                    openedAddress,
                    RouteParts(Detail),
                    summary.ReceivedAtUtc,
                    quotedSentLocal: null,
                    quotedSentText: null,
                    Detail.BodyPlainText,
                    Detail.Attachments,
                    summary.IntakeReceiptId,
                    isOpened: true)
            ];
        }

        var rows = new List<ConversationRow>(conversation.Count);
        var quoted = 0;
        foreach (var message in conversation)
        {
            var isOpened = message.Id == openedId;
            rows.Add(Row(
                message.Id is { } id ? id.ToString("D") : $"quoted-{++quoted}",
                message.Direction,
                // A staff forward's row names its original sender where the forwarded
                // header gave a name: the record itself knows only the address.
                isOpened ? openedName ?? message.SenderDisplayName : message.SenderDisplayName,
                isOpened ? openedAddress : message.SenderAddress,
                // The opened message's line is the record's own, as it always read.
                isOpened
                    ? RouteParts(Detail)
                    : RouteParts(message.ForwardedByAddress, message.ToAddresses, message.CcAddresses),
                message.ReceivedAtUtc,
                message.QuotedSentLocal,
                message.QuotedSentText,
                message.Text,
                // A quoted message has no files of its own.
                message.Direction == RetainedMailDirection.Quoted ? [] : message.Attachments,
                message.IntakeReceiptId,
                isOpened) with
            {
                // Only a kept message offers its view as sent (v54 D5, D6).
                AsSentId = message.OffersAsSent ? message.Id : null,
                // The address names the original and the rules it was rendered by, so a
                // browser's kept copy is never one made under older rules.
                AsSentVersion = message.OffersAsSent && !string.IsNullOrWhiteSpace(message.AsSentVersion)
                    ? GetMailAsSent.VersionOf(message.AsSentVersion, asSentRenderer.Version)
                    : null
            });
        }
        return rows;
    }

    private static ConversationRow Row(
        string key,
        RetainedMailDirection direction,
        string? senderDisplayName,
        string? senderAddress,
        IReadOnlyList<string> routeParts,
        DateTimeOffset? receivedAtUtc,
        DateTime? quotedSentLocal,
        string? quotedSentText,
        string? text,
        IReadOnlyList<RetainedMailAttachment> attachments,
        Guid? intakeReceiptId,
        bool isOpened)
    {
        var name = string.IsNullOrWhiteSpace(senderDisplayName) ? null : senderDisplayName.Trim();
        var address = string.IsNullOrWhiteSpace(senderAddress) ? null : senderAddress.Trim();
        var (timeAttribute, timeText) = (receivedAtUtc, quotedSentLocal) switch
        {
            ({ } received, _) => (received.ToString("O", CultureInfo.InvariantCulture), OperatorLabels.OfficeTime(received)),
            // A quoted header's time is the wall-clock time it wrote, in no zone.
            (null, { } local) => (
                local.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture),
                local.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture)),
            _ => ((string?)null, string.IsNullOrWhiteSpace(quotedSentText) ? null : quotedSentText.Trim())
        };
        return new(
            key,
            direction switch
            {
                RetainedMailDirection.Sent => "sent",
                RetainedMailDirection.Quoted => "quoted",
                _ => "received"
            },
            OperatorLabels.Inbox.Direction(direction),
            name ?? address ?? SenderNotRecorded,
            address,
            routeParts,
            timeAttribute,
            timeText,
            Excerpt(text),
            string.IsNullOrWhiteSpace(text) ? null : MailBodyPresentation.Present(text),
            attachments.Select(attachment => ConversationFileOf(attachment, intakeReceiptId)).ToArray(),
            isOpened);
    }

    private static ConversationFile ConversationFileOf(RetainedMailAttachment attachment, Guid? intakeReceiptId)
    {
        var kind = Pegasus.Core.Documents.CaseDocumentPreviews.KindOf(attachment.MediaType, attachment.FileName);
        var typeLabel = OperatorLabels.Inbox.FileType(kind);
        var glyph = kind switch
        {
            Pegasus.Core.Documents.CaseDocumentPreviewKind.Pdf => "icon-file-text",
            Pegasus.Core.Documents.CaseDocumentPreviewKind.Image => "icon-file-image",
            _ => "icon-file"
        };
        if (intakeReceiptId is not { } receiptId || attachment.IntakeAssetId is not { } assetId)
        {
            return new(attachment, typeLabel, glyph);
        }
        // The viewer draws a PDF or an admitted image itself, before a Case
        // as after; a Word file only as the rendering Box makes of
        // its copy. Another image type is the download the route answers.
        var drawn = kind == Pegasus.Core.Documents.CaseDocumentPreviewKind.Pdf
            || (kind == Pegasus.Core.Documents.CaseDocumentPreviewKind.Image
                && Pegasus.Core.Documents.CaseDocumentPreviews.IsInlineIntakeImage(attachment.MediaType));
        return new(
            attachment,
            typeLabel,
            glyph,
            DownloadHref: IntakeImageAddress.Asset(receiptId, assetId, contentHash: null),
            ViewHref: drawn ? IntakeImageAddress.AssetView(receiptId, assetId) : null,
            ViewMediaType: drawn
                ? Pegasus.Core.Documents.CaseDocumentPreviews.ShownMediaType(attachment.MediaType, attachment.FileName)
                : null,
            PdfHref: kind == Pegasus.Core.Documents.CaseDocumentPreviewKind.WordAsPdf && attachment.IsHeldInBox
                ? IntakeImageAddress.AssetPdf(receiptId, assetId)
                : null);
    }

    /// <summary>A folded message's one line: its text with the whitespace collapsed, cut near <see cref="ExcerptLength"/>.</summary>
    private static string Excerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= ExcerptLength
            ? collapsed
            : string.Concat(collapsed.AsSpan(0, ExcerptLength).TrimEnd(), "…");
    }

    /// <summary>
    /// Dismiss on the record: always allowed; an open Unidentified item stays open
    /// (Inbox, 13 September). From the dialog, <paramref name="next"/> is the
    /// message the list reads after this one, and the Inbox opens it (v41 I10).
    /// </summary>
    public Task<IActionResult> OnPostDismissAsync(
        Guid id, string? operationKey, Guid? next, CancellationToken cancellationToken) =>
        ChangeDismissalAsync(
            id,
            actor => dismissRetainedMail.ExecuteAsync(
                new(id, actor, string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey),
                cancellationToken),
            OperatorLabels.Inbox.DismissedNotice,
            next,
            cancellationToken);

    /// <summary>Restore on the record of a dismissed message.</summary>
    public Task<IActionResult> OnPostRestoreAsync(
        Guid id, string? operationKey, Guid? next, CancellationToken cancellationToken) =>
        ChangeDismissalAsync(
            id,
            actor => restoreRetainedMail.ExecuteAsync(
                new(id, actor, string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey),
                cancellationToken),
            OperatorLabels.Inbox.RestoredNotice,
            next,
            cancellationToken);

    private async Task<IActionResult> ChangeDismissalAsync(
        Guid id,
        Func<ActionActor, Task<RetainedMailDismissal?>> change,
        string notice,
        Guid? next,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!TryParseListContext(out _))
        {
            return NotFound();
        }
        await AcceptReturnCaseAsync(actor, id, cancellationToken);

        try
        {
            if (await change(actor) is null)
            {
                return NotFound();
            }
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException)
        {
            return NotFound();
        }

        TempData["Confirmation"] = notice;
        // From the dialog the message has left its list: the Inbox, or the Case
        // page it was opened from, opens the one that followed it, else the one
        // before it, else shows the list (v41 I10).
        if (ReturnCase is { } returnCaseId)
        {
            return LandOnCase(returnCaseId, InDialog ? next : id, null, null);
        }
        return InDialog ? LandOnInbox(next, null, null) : LandOnRecord(id);
    }

    /// <summary>
    /// The message's one outcome, decided by Core from its receipt (the one
    /// the record already read is passed, to spare a second read). A message
    /// with no receipt has nothing to state beyond its Type, and neither has
    /// one whose receipt reached no destination of its own.
    /// </summary>
    private async Task LoadOutcomeAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        if (Detail.Summary.IntakeReceiptId is null)
        {
            Outcome = null;
            return;
        }

        var receipt = AssociationReceipt;
        var outcome = receipt is null
            ? null
            : await messageOutcome.ExecuteAsync(actor, receipt.Id, receipt, cancellationToken);
        Outcome = outcome is { Kind: AttachmentOutcomeKind.NoDestination }
            ? null
            : Describe(outcome, receipt);
    }

    /// <summary>The message's outcome in operator words, with the Image Intake or Unidentified record it opens.</summary>
    private MailOutcome Describe(RetainedMailOutcome? outcome, IntakeReceipt? receipt)
    {
        if (outcome is null)
        {
            return new("Not yet processed", "neutral");
        }

        // The Case is linked beside the chip, so the chip itself links nowhere.
        var href = outcome.Record is { } record
            ? record.Kind switch
            {
                AttachmentOutcomeRecordKind.ImageIntake => $"/VehicleImages/{record.Id:D}",
                AttachmentOutcomeRecordKind.Unidentified => $"/Unidentified/{record.Id:D}",
                _ => null
            }
            : null;
        var linkText = href is null ? null : outcome.Record?.Reference;
        return outcome.Kind switch
        {
            AttachmentOutcomeKind.CaseCreated => new("Case created", "green", href, linkText),
            AttachmentOutcomeKind.LinkedToCase => new("Linked to Case", "green", href, linkText),
            AttachmentOutcomeKind.VehicleImages => new("Vehicle images", "green", href, linkText),
            AttachmentOutcomeKind.CouldNotBeRead => new(
                "Could not be read",
                "amber",
                href,
                linkText,
                outcome.Reason ?? (receipt is null ? null : OperatorLabels.IntakeCannotBecomeCaseReason(receipt.Decision))),
            AttachmentOutcomeKind.ProcessingFailed => new(
                "Processing failed",
                "red",
                href,
                linkText,
                outcome.Reason ?? OperatorLabels.IntakeFailure(receipt?.FailureCode)),
            AttachmentOutcomeKind.Triage => new("Triage", "navy"),
            AttachmentOutcomeKind.Unidentified => new("Unidentified", "amber", href, linkText),
            AttachmentOutcomeKind.NotYetProcessed => new("Not yet processed", "neutral"),
            _ => new(OutcomeLabel(Detail.Summary), "neutral")
        };
    }

    public Task<IActionResult> OnPostReplyAsync(Guid id, CancellationToken cancellationToken) =>
        SendCorrespondenceAsync(id, StaffMailComposeMode.Reply, cancellationToken);

    public Task<IActionResult> OnPostReplyAllAsync(Guid id, CancellationToken cancellationToken) =>
        SendCorrespondenceAsync(id, StaffMailComposeMode.ReplyAll, cancellationToken);

    public Task<IActionResult> OnPostForwardAsync(Guid id, CancellationToken cancellationToken) =>
        SendCorrespondenceAsync(id, StaffMailComposeMode.Forward, cancellationToken);

    private const string CaseOptionsView = "/Pages/Shared/_CaseOptions.cshtml";

    /// <summary>
    /// The Case / PO field's option list for Reply/Forward, fetched as staff
    /// type. On the record page choosing an option posts
    /// <c>SelectCorrespondenceCase</c>; the dialog's picker only fills the
    /// field, so a reply never leaves the dialog for the record page.
    /// </summary>
    public async Task<IActionResult> OnGetCorrespondenceCaseOptionsAsync(
        Guid id,
        string? q,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        if (!StaffMailAvailable) return NotFound();
        return Partial(
            CaseOptionsView,
            new Pegasus.Web.Presentation.CaseOptions(
                (await SearchCasesAsync(actor, q, cancellationToken))
                    .Select(item => new CaseOption(item.Reference, item.Registration, item.Claimant))
                    .ToList(),
                "message-case-option",
                Url.Page("/Mail/Message", "SelectCorrespondenceCase", new { id })!,
                nameof(SelectedCorrespondenceCaseReference)));
    }

    public async Task<IActionResult> OnPostSelectCorrespondenceCaseAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        if (!StaffMailAvailable || !TryParseListContext(out _)) return NotFound();
        CorrespondenceCaseReference = SelectedCorrespondenceCaseReference;
        var result = await ReloadAsync(actor, id, cancellationToken);
        if (CorrespondenceCase is null)
        {
            ModelState.AddModelError(nameof(CorrespondenceCaseReference), ChooseOneCaseMessage);
            return result;
        }
        ModelState.Remove(nameof(CorrespondenceCaseReference));
        ModelState.Remove(nameof(FixedCorrespondenceCaseReference));
        ModelState.Remove(nameof(ExpectedCorrespondenceCaseVersion));
        FixedCorrespondenceCaseReference = CorrespondenceCase.Summary.Reference;
        ExpectedCorrespondenceCaseVersion = CorrespondenceCase.Workflow.Version;
        return result;
    }

    /// <summary>
    /// Whether the Case the composer resolved is the one a selection fixed,
    /// so its fixed version applies. A reference typed in full was never
    /// fixed and sends against the Case as it is now.
    /// </summary>
    private bool IsFixedCorrespondenceCase(CaseHeader details) =>
        !string.IsNullOrWhiteSpace(FixedCorrespondenceCaseReference)
        && string.Equals(
            details.Summary.Reference,
            FixedCorrespondenceCaseReference.Trim(),
            StringComparison.OrdinalIgnoreCase);

    public async Task<IActionResult> OnPostCreateQueryResponseAsync(
        Guid id,
        string operationKey,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!TryParseListContext(out _))
        {
            return NotFound();
        }
        await AcceptReturnCaseAsync(actor, id, cancellationToken);

        try
        {
            // One owner with the Case's Queries row and pegasus_ai_job_create.
            await startQueryResponse.ExecuteAsync(new(actor, id, operationKey), cancellationToken);
            QueryResponseNotice = OperatorLabels.QueryResponseJobs.Created;
            return LandOn(id);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await ReloadAsync(actor, id, cancellationToken);
        }
    }

    /// <summary>
    /// Link to Case: one step (v41 I13). The Case / PO the operator named and
    /// the reason arrive together; this claims the Case's edit authority through
    /// <see cref="OneCommandEditAuthority"/>, runs the link under it and releases or
    /// compensates on every way out. Staff linking reaches every Case and every
    /// Triage Case in any state (operator, 24 September 2026); the destination
    /// owner refuses only an archived Case.
    /// </summary>
    public Task<IActionResult> OnPostLinkCaseAsync(
        Guid id,
        string? caseReference,
        long expectedIntakeVersion,
        string leaseOperationKey,
        string operationKey,
        string Reason,
        CancellationToken cancellationToken) =>
        AssociationWriteAsync(id, async actor =>
        {
            RequireAssociationConfirmation(operationKey, leaseOperationKey, Reason);
            var binding = await GetExactAssociationAsync(actor, id, cancellationToken);
            if (binding is null)
            {
                return NotFound();
            }
            if (binding.Version != expectedIntakeVersion
                || binding.CurrentCaseId is not null)
            {
                throw new IntakeVersionConflictException();
            }

            // A message the policy does not let be linked is refused before any
            // Case is searched or claimed.
            if (!IntakeAssociationDestinationPolicy.CanOffer(binding))
            {
                ModelState.AddModelError(
                    string.Empty, OperatorLabels.IntakeCannotBecomeCaseReason(binding.Decision));
                return await ReloadAsync(actor, id, cancellationToken);
            }

            // Only the destination's authority row is read: the claim needs its
            // version and the post shows none of its facts.
            var targetCaseId = await ResolveCaseIdAsync(actor, caseReference, cancellationToken);
            var destination = targetCaseId is { } caseId
                ? await destinations.GetAuthorityAsync(caseId, actor, cancellationToken)
                : null;
            if (destination is null)
            {
                ModelState.AddModelError(string.Empty, ChooseOneCaseMessage);
                return await ReloadAsync(actor, id, cancellationToken);
            }

            var failure = await LinkStepAsync(
                actor, binding, destination, leaseOperationKey, operationKey, Reason, cancellationToken);
            if (failure is not null)
            {
                return await RefuseAssociationAsync(
                    actor, id, failure, leaseOperationKey, operationKey, cancellationToken);
            }

            AssociationNotice = LinkedNotice;
            return LandOn(id);
        }, cancellationToken);

    /// <summary>
    /// Unlink: one step (v41 I13), through the reason dialog. Where the message's
    /// own acceptance created the Case, the dialog said unlinking cancels it.
    /// </summary>
    public Task<IActionResult> OnPostUnlinkCaseAsync(
        Guid id,
        Guid caseId,
        long expectedIntakeVersion,
        string leaseOperationKey,
        string operationKey,
        string Reason,
        CancellationToken cancellationToken) =>
        AssociationWriteAsync(id, async actor =>
        {
            RequireAssociationConfirmation(operationKey, leaseOperationKey, Reason);
            var binding = await GetExactAssociationAsync(actor, id, cancellationToken);
            if (binding is null)
            {
                return NotFound();
            }
            if (binding.Version != expectedIntakeVersion
                || binding.CurrentCaseId != caseId)
            {
                throw new IntakeVersionConflictException();
            }

            // Only the linked Case's authority row is read: the claim needs its
            // version and the post shows none of its facts.
            var current = await destinations.GetAuthorityAsync(caseId, actor, cancellationToken);
            if (current is null)
            {
                throw new IntakeVersionConflictException();
            }

            var failure = await UnlinkStepAsync(
                actor, binding, caseId, current, leaseOperationKey, operationKey, Reason, cancellationToken);
            if (failure is not null)
            {
                return await RefuseAssociationAsync(
                    actor, id, failure, leaseOperationKey, operationKey, cancellationToken);
            }

            AssociationNotice = "Message unlinked from the confirmed case.";
            return LandOn(id);
        }, cancellationToken);

    /// <summary>
    /// Change linked Case (v41 I9, I13): the existing Unlink and the existing
    /// Link to Case in one post, with the one reason for both, each under its
    /// own edit authority and each keeping its own history entry (Unlinked,
    /// Relinked with a reason). The new Case is found and its authority claimed
    /// before anything is unlinked, so a refused target leaves the message linked.
    /// </summary>
    public Task<IActionResult> OnPostChangeLinkedCaseAsync(
        Guid id,
        string? caseReference,
        long expectedIntakeVersion,
        string leaseOperationKey,
        string operationKey,
        string linkLeaseOperationKey,
        string linkOperationKey,
        string Reason,
        CancellationToken cancellationToken) =>
        AssociationWriteAsync(id, async actor =>
        {
            RequireAssociationConfirmation(operationKey, leaseOperationKey, Reason);
            RequireAssociationConfirmation(linkOperationKey, linkLeaseOperationKey, Reason);
            var binding = await GetExactAssociationAsync(actor, id, cancellationToken);
            if (binding is null)
            {
                return NotFound();
            }
            if (binding.Version != expectedIntakeVersion
                || binding.CurrentCaseId is not { } currentCaseId)
            {
                throw new IntakeVersionConflictException();
            }

            // The unlink is made first and the link then needs a message the
            // policy lets be linked, so a message it does not is refused before
            // anything is claimed or unlinked.
            if (!IntakeAssociationDestinationPolicy.CanOfferToChange(binding))
            {
                ModelState.AddModelError(
                    string.Empty, OperatorLabels.IntakeCannotBecomeCaseReason(binding.Decision));
                return await ReloadAsync(actor, id, cancellationToken);
            }

            var targetCaseId = await ResolveCaseIdAsync(actor, caseReference, cancellationToken);
            var target = targetCaseId is { } newCaseId && newCaseId != currentCaseId
                ? await destinations.GetAuthorityAsync(newCaseId, actor, cancellationToken)
                : null;
            if (target is null)
            {
                ModelState.AddModelError(string.Empty, ChooseOneCaseMessage);
                return await ReloadAsync(actor, id, cancellationToken);
            }

            var current = await destinations.GetAuthorityAsync(currentCaseId, actor, cancellationToken);
            if (current is null)
            {
                throw new IntakeVersionConflictException();
            }

            // The new Case's authority is claimed before anything is unlinked: a
            // Case a colleague is editing refuses here, with nothing written.
            var (claim, claimFailure) = await ClaimAuthorityAsync(
                actor, target, linkLeaseOperationKey, cancellationToken);
            if (claim is null)
            {
                return await RefuseAssociationAsync(
                    actor, id, claimFailure!, linkLeaseOperationKey, linkOperationKey, cancellationToken);
            }

            // The link command consumes the claim when it runs; until then every
            // way out gives it back.
            var claimHandedOn = false;
            try
            {
                var unlinkFailure = await UnlinkStepAsync(
                    actor, binding, currentCaseId, current, leaseOperationKey, operationKey, Reason, cancellationToken);
                if (unlinkFailure is not null)
                {
                    return await RefuseAssociationAsync(
                        actor, id, unlinkFailure, leaseOperationKey, operationKey, cancellationToken);
                }

                // The unlink advanced the receipt: the link is made against it as it now stands.
                var unlinked = await getIntake.ExecuteAsync(new(binding.Id, actor), cancellationToken)
                    ?? throw new IntakeVersionConflictException();

                claimHandedOn = true;
                var linkFailure = await RunClaimedAsync(
                    actor,
                    claim,
                    LinkCommand(actor, unlinked, target.CaseId, linkOperationKey, Reason, cancellationToken),
                    cancellationToken);
                if (linkFailure is not null)
                {
                    return await RefuseAssociationAsync(
                        actor, id, linkFailure, linkLeaseOperationKey, linkOperationKey, cancellationToken);
                }
            }
            finally
            {
                if (!claimHandedOn)
                {
                    await ReleaseClaimAsync(actor, claim);
                }
            }

            AssociationNotice = LinkedNotice;
            return LandOn(id);
        }, cancellationToken);

    private static readonly string LinkedNotice =
        $"Message linked to the confirmed case. {OperatorLabels.Upload.AppearUnderFiles}";

    /// <summary>
    /// What the three association writes share: staff and list context are
    /// checked, <paramref name="write"/> runs, a staff refusal is Forbid and any
    /// other recoverable failure redraws the record with its sentence.
    /// </summary>
    private async Task<IActionResult> AssociationWriteAsync(
        Guid id,
        Func<ActionActor, Task<IActionResult>> write,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!TryParseListContext(out _))
        {
            return NotFound();
        }
        // Read before the write: an Unlink or a Change returns to the Case it
        // was opened from, which the message no longer names afterwards.
        await AcceptReturnCaseAsync(actor, id, cancellationToken);

        try
        {
            return await write(actor);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            ModelState.AddModelError(string.Empty, AssociationPreparationFailureMessage(exception));
            return await ReloadAsync(actor, id, cancellationToken);
        }
    }

    /// <summary>The link command, run under the destination's claimed authority, against the receipt as it stands.</summary>
    private Task<AssociationFailure?> LinkStepAsync(
        ActionActor actor,
        IntakeReceipt binding,
        IntakeAssociationDestination destination,
        string leaseOperationKey,
        string operationKey,
        string reason,
        CancellationToken cancellationToken) =>
        TryAssociateAsync(
            actor,
            destination,
            leaseOperationKey,
            LinkCommand(actor, binding, destination.CaseId, operationKey, reason, cancellationToken),
            cancellationToken);

    private Func<OneCommandEditClaim, Task> LinkCommand(
        ActionActor actor,
        IntakeReceipt binding,
        Guid caseId,
        string operationKey,
        string reason,
        CancellationToken cancellationToken) =>
        claim => linkIntake.ExecuteAsync(
            new(
                binding.Id,
                caseId,
                binding.Version,
                claim.Version,
                claim.Token,
                actor,
                operationKey,
                reason),
            cancellationToken);

    /// <summary>The unlink command, run under the linked Case's claimed authority, against the receipt as it stands.</summary>
    private Task<AssociationFailure?> UnlinkStepAsync(
        ActionActor actor,
        IntakeReceipt binding,
        Guid caseId,
        IntakeAssociationDestination current,
        string leaseOperationKey,
        string operationKey,
        string reason,
        CancellationToken cancellationToken) =>
        TryAssociateAsync(
            actor,
            current,
            leaseOperationKey,
            claim => reverseIntakeLink.ExecuteAsync(
                new(
                    binding.Id,
                    caseId,
                    binding.Version,
                    claim.Version,
                    claim.Token,
                    actor,
                    operationKey,
                    reason),
                cancellationToken),
            cancellationToken);

    /// <summary>
    /// The Case / PO options as staff type: the Cases and Triage Cases the
    /// message's receipt may be linked to, or, for a linked message, changed to.
    /// Choosing one fills the Case / PO field; nothing is written until the
    /// reason dialog is confirmed.
    /// </summary>
    public async Task<IActionResult> OnGetLinkCaseOptionsAsync(
        Guid id,
        string? q,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var binding = await GetExactAssociationAsync(actor, id, cancellationToken);
            if (binding is null || !TryNormalizeCaseQueryValue(q, out var term))
            {
                return NotFound();
            }

            // Choosing an option only fills the Case / PO field.
            var found = binding.CurrentCaseId is null
                ? await destinations.SearchAsync(binding, term!, actor, cancellationToken)
                : await destinations.SearchToChangeAsync(binding, term!, actor, cancellationToken);
            return Partial(
                CaseOptionsView,
                new Pegasus.Web.Presentation.CaseOptions(
                    found.Select(item => new CaseOption(item.Reference, item.Registration, item.Claimant)).ToList(),
                    "mail-link-option"));
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException)
        {
            return NotFound();
        }
    }

    public async Task<IActionResult> OnPostCorrectClassificationAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!TryParseListContext(out _))
        {
            return NotFound();
        }
        await AcceptReturnCaseAsync(actor, id, cancellationToken);
        RefuseInvalidCorrection(
            ModelState, ClassificationKey, WorkType, CorrectionReason, out var category, out var workType);
        if (!ModelState.IsValid)
        {
            return await ReloadAsync(actor, id, cancellationToken);
        }

        try
        {
            var result = await correctClassification.ExecuteAsync(
                actor,
                new(id, ExpectedClassificationVersion, category, CorrectionReason!, workType),
                cancellationToken);
            if (result is null)
            {
                return NotFound();
            }
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (MailClassificationConcurrencyException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await ReloadAsync(actor, id, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await ReloadAsync(actor, id, cancellationToken);
        }

        ClassificationNotice = "Type corrected. The previous decision and evidence remain in permanent history.";
        return LandOn(id);
    }

    public async Task<IActionResult> OnPostOpenQueryAsync(
        Guid id,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!TryParseListContext(out _))
        {
            return NotFound();
        }

        try
        {
            var detail = await getRetainedMail.ExecuteAsync(actor, id, cancellationToken);
            if (detail?.Summary.CaseId is not { } caseId || detail.Summary.IsTriageCase)
            {
                return NotFound();
            }
            await AcceptReturnCaseAsync(actor, detail.Summary, cancellationToken);

            await openCaseQuery.ExecuteAsync(
                new(caseId, actor, string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey, id, null, null),
                cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await ReloadAsync(actor, id, cancellationToken);
        }

        return LandOn(id);
    }

    public async Task<IActionResult> OnPostMarkQueryDoneAsync(
        Guid id,
        Guid queryId,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!TryParseListContext(out _) || queryId == Guid.Empty)
        {
            return NotFound();
        }
        await AcceptReturnCaseAsync(actor, id, cancellationToken);

        try
        {
            await markCaseQueryDone.ExecuteAsync(
                new(queryId, actor, string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey),
                cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await ReloadAsync(actor, id, cancellationToken);
        }

        return LandOn(id);
    }

    /// <summary>
    /// Place on Hold, as the Case page offers it: Core allows the hold and no
    /// colleague holds the edit lease.
    /// </summary>
    public bool OffersPlaceOnHold =>
        CurrentCase is { } header
        && CaseLifecycleRules.CanBeHeld(header.Workflow.State)
        && !ColleagueHoldsLease(header);

    /// <summary>
    /// Close case, as the Case page offers an adverse close: Core allows closure
    /// and no colleague holds the edit lease.
    /// </summary>
    public bool OffersCloseCase =>
        CurrentCase is { } header
        && ClosureIsAllowed(header.Workflow)
        && !ColleagueHoldsLease(header);

    private bool ColleagueHoldsLease(CaseHeader header) =>
        header.ActiveEditLease is { Holder: { } holder }
        && !string.Equals(holder, ActorSubjectId, StringComparison.OrdinalIgnoreCase);

    private string? ActorSubjectId =>
        TryGetActor(out var actor) ? actor.SubjectId : null;

    private static bool ClosureIsAllowed(CaseWorkflowRecord workflow)
    {
        try
        {
            CaseLifecycleRules.RequireClosureIsAllowed(workflow.State);
            return workflow.Archive is null;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public Task<IActionResult> OnPostOpenTriageAsync(
        Guid id,
        string? vehicleRegistration,
        string operationKey,
        CancellationToken cancellationToken) =>
        RunOfferedActionAsync(
            id,
            async (actor, receipt) =>
            {
                await intakeActions.OpenTriageAsync(actor, receipt, vehicleRegistration, operationKey, cancellationToken);
                return "The Triage was opened.";
            },
            cancellationToken);

    public Task<IActionResult> OnPostRegisterImagesAsync(
        Guid id,
        string? vehicleRegistration,
        string reason,
        string operationKey,
        CancellationToken cancellationToken) =>
        RunOfferedActionAsync(
            id,
            async (actor, receipt) =>
            {
                var record = await intakeActions.RegisterImagesAsync(
                    actor, receipt, vehicleRegistration, reason, operationKey, cancellationToken);
                return OperatorLabels.RegisterImages.Registered(record.ImageIntakeReference);
            },
            cancellationToken);

    // The offered next action runs against the message's own receipt. A
    // refusal reloads the record with the reason, as a correction does.
    private async Task<IActionResult> RunOfferedActionAsync(
        Guid id,
        Func<ActionActor, IntakeReceipt, Task<string>> run,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!TryParseListContext(out _))
        {
            return NotFound();
        }
        await AcceptReturnCaseAsync(actor, id, cancellationToken);

        try
        {
            var receipt = await GetExactAssociationAsync(actor, id, cancellationToken);
            if (receipt is null)
            {
                return NotFound();
            }
            ClassificationNotice = await run(actor, receipt);
            return LandOn(id);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
            || IntakeExceptionPolicy.IsRecoverable(exception))
        {
            ModelState.AddModelError(
                string.Empty,
                exception is ArgumentException argument
                    ? argument.Message
                    : OperatorLabels.ActionNotApplied);
            return await ReloadAsync(actor, id, cancellationToken);
        }
    }

    private async Task<IActionResult> ReloadAsync(
        ActionActor actor,
        Guid id,
        CancellationToken cancellationToken)
    {
        if (!TryParseListContext(out var listFolder))
        {
            return NotFound();
        }
        // A refused write redraws the record page, wherever it was posted from:
        // the refusal shows on the record, where the operator reads it.
        InDialog = false;
        ListFolder = listFolder;
        RetainedMailDetail? detail;
        try
        {
            // The record page draws the conversation, whatever else it shows.
            detail = await getRetainedMail.ExecuteAsync(actor, id, SearchTerm, withConversation: true, cancellationToken);
        }
        catch (ArgumentException)
        {
            return NotFound();
        }
        if (detail is null)
        {
            return NotFound();
        }
        Detail = detail;
        conversationRows = null;
        // The record page keeps the Case it was reached from, so its way back
        // and the next write return there.
        await AcceptReturnCaseAsync(actor, detail.Summary, cancellationToken);
        OutsideListScope = IsOutsideListScope(detail, listFolder);
        await LoadAssociationSafelyAsync(actor, cancellationToken);
        await LoadOutcomeAsync(actor, cancellationToken);
        await LoadAiJobContextAsync(cancellationToken);
        // A refused send read the message's latest operation earlier in this
        // request, and it has written none since.
        if (!retainedOperationRead)
        {
            await LoadRetainedOperationAsync(actor, cancellationToken);
        }
        await LoadCorrespondenceContextAsync(actor, initializeForm: false, cancellationToken);
        return Page();
    }

    private async Task<IActionResult> SendCorrespondenceAsync(
        Guid id,
        StaffMailComposeMode mode,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
            return Forbid();
        if (!TryParseListContext(out _))
            return NotFound();
        if (!StaffMailAvailable)
            return NotFound();

        CorrespondenceMode = ModeCode(mode);
        try
        {
            StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        RetainedMailDetail? detail;
        try
        {
            detail = await getRetainedMail.ExecuteAsync(actor, id, SearchTerm, cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException)
        {
            return NotFound();
        }
        if (detail is null)
            return NotFound();
        Detail = detail;
        await AcceptReturnCaseAsync(actor, detail.Summary, cancellationToken);

        // The durable send boundary owns idempotency: a same-key replay
        // returns its operation, and a fresh key is a further reply.
        await LoadRetainedOperationAsync(actor, cancellationToken);
        retainedOperationRead = true;

        // Every refusal reloads the context, which lists the options; the
        // send itself never renders them.
        if (!await LoadCorrespondenceContextAsync(
                actor, initializeForm: false, cancellationToken, listAttachments: false))
        {
            ModelState.AddModelError(string.Empty, "Correspondence is unavailable for this message.");
            return await ReloadAsync(actor, id, cancellationToken);
        }

        if (CorrespondenceCase is null)
        {
            ModelState.AddModelError(
                nameof(CorrespondenceCaseReference),
                ChooseOneCaseMessage);
        }
        else if (IsFixedCorrespondenceCase(CorrespondenceCase)
            && (ExpectedCorrespondenceCaseVersion < 0
                || CorrespondenceCase.Workflow.Version != ExpectedCorrespondenceCaseVersion))
        {
            ModelState.AddModelError(
                string.Empty,
                "The Case changed after this correspondence was selected. Select it again before sending.");
        }
        if (string.IsNullOrWhiteSpace(CorrespondenceSubject))
            ModelState.AddModelError(nameof(CorrespondenceSubject), "A subject is required.");
        if (string.IsNullOrWhiteSpace(CorrespondenceBody))
            ModelState.AddModelError(nameof(CorrespondenceBody), "A message is required.");
        if (!IsRetainedOperationKey(CorrespondenceOperationKey, detail.Summary.Id))
        {
            ModelState.AddModelError(
                nameof(CorrespondenceOperationKey),
                "The send operation has expired. Reload the message and try again.");
        }

        // What staff left in the boxes is sent, on every mode; each
        // box is read as typed, so an address that is not one is refused.
        var to = StaffMailReplyRecipients.Parse(string.Join("; ", CorrespondenceTo));
        var cc = StaffMailReplyRecipients.Parse(string.Join("; ", CorrespondenceCc));
        var sender = SenderFor(mode);
        if (sender is null)
            ModelState.AddModelError(nameof(CorrespondenceFromMailboxId), new CaseMailSenderRequiredException().Message);
        if (to.Length == 0)
            ModelState.AddModelError(nameof(CorrespondenceTo), "At least one recipient is required.");
        if (to.Concat(cc).Any(recipient => !StaffMailReplyRecipients.IsMailboxAddress(recipient.Address)))
            ModelState.AddModelError(nameof(CorrespondenceTo), "Enter valid recipient addresses.");

        // The Case's files are read only when some are selected, and that one
        // read also serves the options a refusal redraws.
        IReadOnlyList<StaffMailAttachment> attachments = [];
        if (CorrespondenceCase is not null && SelectedAttachments.Count > 0)
        {
            var selection = await attachmentResolver.SelectCaseAsync(
                actor, CorrespondenceCase.Summary.CaseId, SelectedAttachments,
                cancellationToken);
            AvailableAttachments = selection.Options;
            attachmentOptionsRead = true;
            attachments = selection.Attachments;
            if (selection.SelectionError is { } selectionError)
            {
                ModelState.AddModelError(nameof(SelectedAttachments), selectionError);
            }
        }

        if (!ModelState.IsValid)
            return await ReloadAsync(actor, id, cancellationToken);

        var original = new StaffMailOriginalMessage(
            detail.Summary.Id,
            detail.Summary.MailboxId,
            detail.ImmutableMessageId,
            detail.InternetMessageId,
            detail.ConversationId);
        try
        {
            var operation = await staffMailSend.SendAsync(
                new(
                    actor,
                    sender!.Id,
                    sender.Generation,
                    StaffMailPurpose.GeneralCorrespondence,
                    CorrespondenceCase!.Summary.CaseId,
                    CorrespondenceCase.Workflow.Version,
                    mode,
                    original,
                    to,
                    cc,
                    CorrespondenceSubject!.Trim(),
                    CorrespondenceBody!.Trim(),
                    attachments,
                    CorrespondenceOperationKey!.Trim(),
                    MarksQueryDone: MarkQueryDone && OffersMarkQueryDone,
                    AiJobId: AiJobId is { } aiJobId && aiJobId != Guid.Empty ? aiJobId : null,
                    TidiesCaseCorrespondence: DeleteCaseCorrespondence && OffersMarkQueryDone),
                cancellationToken);
            CorrespondenceOperation = operation;
            if (operation.State == StaffMailState.Sent)
                CorrespondenceNotice = "Correspondence sent.";
            else if (operation.State == StaffMailState.Failed)
                StaffMailSendLog.Refused(logger, operation.Id, sender!.Id, operation.FailureCode);
            if (operation.AiJobRefusal is { } refusal)
                AiJobNotCompletedNotice = OperatorLabels.QueryResponseJobs.NotCompleted(refusal);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException exception)
        {
            // The send may have written its operation before it refused.
            retainedOperationRead = false;
            ModelState.AddModelError(string.Empty, exception.Message);
            return await ReloadAsync(actor, id, cancellationToken);
        }
        catch (StaffMailOutcomeUnknownException exception)
        {
            // The provider's answer was ambiguous and the send is recorded
            // Unknown: staff stay on this page with the sentence and the
            // send's status. The composer keeps this operation key,
            // so sending it again replays the Unknown send.
            StaffMailSendLog.OutcomeUnknown(logger, exception.Operation.Id, sender!.Id, exception);
            CorrespondenceOperation = exception.Operation;
            CorrespondenceOperationId = exception.Operation.Id;
            ModelState.AddModelError(string.Empty, CaseWorkspaceLabels.ReportDelivery.SendUnknown);
            return await ReloadAsync(actor, id, cancellationToken);
        }

        return LandOn(id, ModeCode(mode), CorrespondenceOperation?.Id);
    }

    private async Task ResolveCorrespondenceSendersAsync(CancellationToken cancellationToken) =>
        (CorrespondenceMailbox, ReplyAnswer) = await StaffMailAnswer.ForMessageAsync(Detail, approvedMailboxes, cancellationToken);

    private async Task<bool> LoadCorrespondenceContextAsync(
        ActionActor actor,
        bool initializeForm,
        CancellationToken cancellationToken,
        bool listAttachments = true)
    {
        // A refused send reloads this context in the same request, and the
        // mailbox it resolved stands.
        if (!correspondenceMailboxResolved)
        {
            await ResolveCorrespondenceSendersAsync(cancellationToken);
            correspondenceMailboxResolved = true;
        }
        if (!CanCorrespond)
            return false;

        var mode = StaffMailComposeMode.New;
        if (CorrespondenceMode is not null
            && !TryComposeMode(CorrespondenceMode, out mode))
        {
            return false;
        }
        if (CorrespondenceMode is not null
            && (mode == StaffMailComposeMode.Forward ? !CanForward : !ReplyAnswer.CanSend))
        {
            return false;
        }
        // With no default mailbox that can send, a reply starts on the
        // Principal's Send from.
        if (CorrespondenceMode is not null && mode != StaffMailComposeMode.Forward)
        {
            ReplyAnswer = await ReplyAnswer.OrSendFromAsync(caseSendFrom, Detail.Summary.CaseId, cancellationToken);
        }
        if (mode is StaffMailComposeMode.Reply or StaffMailComposeMode.ReplyAll
            && StaffMailReplyRecipients.Reply(Detail).To.Length == 0)
        {
            return false;
        }

        // The message's Case is the default, unless it is a Triage Case: the
        // composer resolves an instruction Case by its Case/PO, and a Triage's
        // t. reference never resolves, so staff choose the Case themselves.
        if (string.IsNullOrWhiteSpace(CorrespondenceCaseReference)
            && !Detail.Summary.IsTriageCase)
        {
            CorrespondenceCaseReference = Detail.Summary.CaseReference;
            // The message's own Case is not a reference staff typed, so a
            // send against it holds to the version the page showed.
            if (!initializeForm)
            {
                FixedCorrespondenceCaseReference = Detail.Summary.CaseReference;
            }
        }
        // Only the composer and the posts it makes read the Case and its
        // attachments; a plain view of the message renders neither. A refused
        // send reloads this context in the same request, and the Case it
        // resolved and the options it read stand.
        if (CorrespondenceMode is not null && !correspondenceCaseResolved)
        {
            CorrespondenceCase = await ResolveCaseAsync(
                actor, CorrespondenceCaseReference, cancellationToken);
            correspondenceCaseResolved = true;
            MessageHoldsOpenQuery = await MessageHoldsOpenQueryAsync(cancellationToken);
        }
        if (CorrespondenceCase is not null)
        {
            CorrespondenceCaseReference = CorrespondenceCase.Summary.Reference;
            if (initializeForm)
            {
                FixedCorrespondenceCaseReference = CorrespondenceCase.Summary.Reference;
                ExpectedCorrespondenceCaseVersion = CorrespondenceCase.Workflow.Version;
            }
            if (listAttachments && !attachmentOptionsRead)
            {
                AvailableAttachments = await attachmentResolver.ListCaseAsync(
                    actor, CorrespondenceCase.Summary.CaseId, cancellationToken);
            }
        }

        if (CorrespondenceMode is not null)
        {
            var recipients = mode switch
            {
                StaffMailComposeMode.Reply => StaffMailReplyRecipients.Reply(Detail),
                StaffMailComposeMode.ReplyAll => StaffMailReplyRecipients.ReplyAll(Detail, SenderFor(mode)?.Address),
                _ => ([], [])
            };
            // The boxes start on the reply's recipients when the composer is
            // first drawn; a refused send redraws what staff left in them.
            if (initializeForm && mode is StaffMailComposeMode.Reply or StaffMailComposeMode.ReplyAll)
            {
                CorrespondenceTo = [.. recipients.Item1.Select(item => item.Address)];
                CorrespondenceCc = [.. recipients.Item2.Select(item => item.Address)];
            }
            if (initializeForm)
            {
                CorrespondenceOperationKey = NewRetainedOperationKey(Detail.Summary.Id);
                CorrespondenceSubject = SubjectFor(mode, Detail.Summary);
            }
            await ApplyAiDraftAsync(mode, prefill: initializeForm, cancellationToken);
            if (initializeForm)
            {
                await ApplyRejectionTemplateAsync(actor, mode, cancellationToken);
            }
        }
        return true;
    }

    /// <summary>
    /// A reply opened from Close case on the Case rejection template: when the
    /// form is first drawn, Message is the template rendered for the composer's
    /// Case, which must stand closed as Collision Engineers rejected. To, From,
    /// the subject and the send are the reply's own. Anything else (another
    /// mode, another Case, an AI draft, another template name) pre-fills
    /// nothing.
    /// </summary>
    private async Task ApplyRejectionTemplateAsync(
        ActionActor actor, StaffMailComposeMode mode, CancellationToken cancellationToken)
    {
        if (mode != StaffMailComposeMode.Reply
            || AiDraft is not null
            || CorrespondenceCase is not { } rejected
            || !string.Equals(Template, nameof(EmailTemplatePurpose.CaseRejection), StringComparison.Ordinal)
            || !StaffAuthorization.IsAuthorized(actor, StaffAccessRight.PerformCasework))
        {
            return;
        }
        if (await renderCaseRejection.ExecuteAsync(actor, rejected, cancellationToken) is { } rejection)
        {
            CorrespondenceBody = rejection.Body;
        }
    }

    /// <summary>
    /// A composer opened on an AI draft: the named job must
    /// still be the Draft ready reply to this message on the composer's Case.
    /// When the form is first drawn its text becomes Message and the tick
    /// starts ticked, as from the Case's Resolve query Next action; a reload
    /// after a refused post keeps what staff typed and only redraws the AI
    /// line. Any other job prefills nothing and is forgotten, so the send
    /// completes nothing.
    /// </summary>
    private async Task ApplyAiDraftAsync(
        StaffMailComposeMode mode, bool prefill, CancellationToken cancellationToken)
    {
        // A refused send redraws the same context in this request, and the
        // draft it settled on stands.
        if (aiDraftApplied)
        {
            return;
        }
        aiDraftApplied = true;
        if (AiJobId is not { } jobId || jobId == Guid.Empty)
        {
            AiJobId = null;
            return;
        }
        var job = mode is StaffMailComposeMode.Reply or StaffMailComposeMode.ReplyAll
            && CorrespondenceCase is { } correspondenceCase
                ? await aiJobStore.GetAsync(jobId, cancellationToken)
                : null;
        if (job is null
            || !AiJobPolicy.IsDraftReplyFor(job, Detail.Summary.Id, CorrespondenceCase!.Summary.CaseId, clock.GetUtcNow()))
        {
            AiJobId = null;
            return;
        }
        AiDraft = job;
        if (prefill)
        {
            CorrespondenceBody = job.ResultText;
            MarkQueryDone = OffersMarkQueryDone;
        }
    }

    private async Task<bool> MessageHoldsOpenQueryAsync(CancellationToken cancellationToken)
    {
        if (CorrespondenceCase is not { Workflow.HasOpenQuery: true }
            || CorrespondenceMode is not ("reply" or "reply-all"))
        {
            return false;
        }

        var queries = HttpContext.RequestServices.GetRequiredService<ICaseQueryStore>();
        return await CaseQueryRules.HoldsOpenQueryAsync(
            queries, CorrespondenceCase.Summary.CaseId, Detail.Summary.Id, cancellationToken);
    }

    private Task<CaseHeader?> ResolveCaseAsync(
        ActionActor actor,
        string? reference,
        CancellationToken cancellationToken)
    {
        // The Case this message is linked to was read for CurrentCase moments
        // ago; naming it again needs no second search and header read.
        if (CurrentCase is { } linked
            && TryNormalizeCaseReference(reference, out var value)
            && string.Equals(linked.Summary.Reference, value, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<CaseHeader?>(linked);
        }

        return ResolveCaseByReferenceAsync(actor, reference, cancellationToken);
    }

    /// <summary>The Case a typed Case / PO reference names exactly; null when it names none.</summary>
    private async Task<CaseHeader?> ResolveCaseByReferenceAsync(
        ActionActor actor,
        string? reference,
        CancellationToken cancellationToken)
    {
        var match = await FindCaseByReferenceAsync(actor, reference, includeTriage: false, cancellationToken);
        return match is null
            ? null
            : await getCaseHeader.ExecuteAsync(new(match.CaseId, actor), cancellationToken);
    }

    /// <summary>
    /// The Case, and with <paramref name="includeTriage"/> the Triage Case, a typed
    /// Case / PO reference names exactly; null when it names none. Nothing is
    /// claimed or written.
    /// </summary>
    private async Task<CaseSearchItem?> FindCaseByReferenceAsync(
        ActionActor actor,
        string? reference,
        bool includeTriage,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeCaseReference(reference, out var value))
        {
            return null;
        }

        var matches = await searchCases.ExecuteAsync(
            new(actor, new CaseSearchFilters(CaseReference: value, IncludeTriage: includeTriage), PageSize: 10),
            cancellationToken);
        return matches.Items.SingleOrDefault(item =>
            string.Equals(item.Reference, value, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryNormalizeCaseReference(string? value, out string? normalized)
    {
        normalized = value?.Trim();
        return !string.IsNullOrWhiteSpace(normalized) && normalized.Length <= 100;
    }

    private async Task<IReadOnlyList<CaseSearchItem>> SearchCasesAsync(
        ActionActor actor,
        string? query,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeCaseQueryValue(query, out var value))
        {
            return [];
        }

        return (await searchCases.ExecuteAsync(
            new(actor, new CaseSearchFilters(Query: value), PageSize: 10), cancellationToken)).Items;
    }

    private static bool TryNormalizeCaseQueryValue(string? value, out string? normalized)
    {
        normalized = value?.Trim();
        return !string.IsNullOrWhiteSpace(normalized) && normalized.Length <= 300;
    }

    private static string SubjectFor(StaffMailComposeMode mode, RetainedMailSummary summary)
    {
        var value = summary.Subject?.Trim() ?? string.Empty;
        return mode switch
        {
            // Only a staff forward held in instructions@ drops its "FW:" here.
            StaffMailComposeMode.Reply or StaffMailComposeMode.ReplyAll
                when StaffMailAnswer.OriginalSender(summary.MailboxAddress, summary.SenderAddress, summary.EffectiveSenderAddress) is not null =>
                StaffMailReplySubject.For(summary.Subject, summary.SenderAddress, summary.EffectiveSenderAddress),
            StaffMailComposeMode.Reply or StaffMailComposeMode.ReplyAll
                when value.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) => value,
            StaffMailComposeMode.Reply or StaffMailComposeMode.ReplyAll => $"Re: {value}".TrimEnd(),
            StaffMailComposeMode.Forward when value.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase) => value,
            StaffMailComposeMode.Forward => $"Fwd: {value}".TrimEnd(),
            _ => value
        };
    }

    private static bool TryComposeMode(string value, out StaffMailComposeMode mode)
    {
        mode = value switch
        {
            "reply" => StaffMailComposeMode.Reply,
            "reply-all" => StaffMailComposeMode.ReplyAll,
            "forward" => StaffMailComposeMode.Forward,
            _ => StaffMailComposeMode.New
        };
        return mode != StaffMailComposeMode.New;
    }

    private static string ModeCode(StaffMailComposeMode mode) => mode switch
    {
        StaffMailComposeMode.Reply => "reply",
        StaffMailComposeMode.ReplyAll => "reply-all",
        StaffMailComposeMode.Forward => "forward",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private async Task LoadRetainedOperationAsync(
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        CorrespondenceOperation = await staffMailSend.GetLatestForOriginalAsync(
            actor,
            Detail.Summary.Id,
            cancellationToken);
        CorrespondenceOperationId = CorrespondenceOperation?.Id;
    }

    private static string NewRetainedOperationKey(Guid retainedMessageId) =>
        $"retained:{retainedMessageId:N}:{Guid.NewGuid():N}";

    private static bool IsRetainedOperationKey(string? value, Guid retainedMessageId)
    {
        var prefix = $"retained:{retainedMessageId:N}:";
        return value is not null
            && value.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(value[prefix.Length..], "N", out _);
    }

    private async Task LoadAiJobContextAsync(CancellationToken cancellationToken)
    {
        IsQueryResponseSource = AiJobPolicy.IsQueryResponseSource(Detail);
        if (IsQueryResponseSource)
        {
            QueryResponseCondition = await QueryResponseAvailability.ConditionAsync(
                CurrentCase?.Workflow, sendToAiControl, cancellationToken);
        }

        // The foot needs the Case's jobs for the live Query response job
        // whenever the message is a query source.
        if (IsQueryResponseSource && CurrentCase is { } currentCase)
        {
            AiJobs = await aiJobQueries.ListOpenForSubjectAsync(
                currentCase.Summary.CaseId,
                cancellationToken);
            if (IsQueryResponseSource)
            {
                QueryResponseJob = QueryDraft.For(AiJobs, Detail.Summary.Id, clock.GetUtcNow());
            }
        }
    }

    private async Task LoadAssociationSafelyAsync(
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        try
        {
            await LoadAssociationAsync(actor, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
        }
    }

    private async Task LoadAssociationAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        if (Detail.Summary.IntakeReceiptId is not { } receiptId)
        {
            return;
        }

        AssociationReceipt = await getIntake.ExecuteAsync(new(receiptId, actor), cancellationToken);
        if (AssociationReceipt is null)
        {
            return;
        }
        Offers = AssociationReceipt.CurrentCaseId is null
            ? await offeredActions.ExecuteAsync(actor, AssociationReceipt, cancellationToken)
            : IntakeOfferedActions.None;

        if (AssociationReceipt.CurrentCaseId is { } currentCaseId)
        {
            (CurrentDestination, CurrentCase) = await GetCurrentDestinationAsync(
                currentCaseId, actor, cancellationToken);
        }
    }

    /// <summary>
    /// The Case a receipt is linked to, in the shape the link authority takes.
    /// The destination query answers only a receipt with no Case, so the linked
    /// Case is read from its own owner: a Case through its workflow, or a
    /// Triage Case — which has none — through its Triage record.
    /// </summary>
    private async Task<(IntakeAssociationDestination? Destination, CaseHeader? Case)> GetCurrentDestinationAsync(
        Guid caseId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var linkedCase = await getCaseHeader.ExecuteAsync(new(caseId, actor), cancellationToken);
        if (linkedCase is not null)
        {
            return (
                new IntakeAssociationDestination(
                    linkedCase.Summary.CaseId,
                    linkedCase.Summary.Reference,
                    linkedCase.Summary.Registration,
                    linkedCase.Summary.Claimant,
                    linkedCase.Workflow.State,
                    linkedCase.Workflow.Version),
                linkedCase);
        }

        var triage = await getTriage.ExecuteAsync(new(caseId, actor), cancellationToken);
        if (triage is null)
        {
            return (null, null);
        }

        return (
            new IntakeAssociationDestination(
                triage.Record.CaseId,
                triage.Record.Reference,
                triage.Record.NormalizedVehicleRegistration,
                null,
                null,
                triage.Record.Version)
            {
                TriageState = triage.Record.State
            },
            null);
    }

    /// <summary>
    /// The receipt the message became, as it stands: only the message's receipt
    /// identifier is read, then the receipt itself.
    /// </summary>
    private async Task<IntakeReceipt?> GetExactAssociationAsync(
        ActionActor actor,
        Guid messageId,
        CancellationToken cancellationToken) =>
        await getRetainedMail.FindReceiptIdAsync(actor, messageId, cancellationToken) is { } receiptId
            ? await getIntake.ExecuteAsync(new(receiptId, actor), cancellationToken)
            : null;

    /// <summary>
    /// Where a write lands. The dialog's writes return to the Inbox with this
    /// message open, so the list behind it shows the change; the page's return to
    /// the page. Opened from a Case page, every write returns to that Case
    /// with this message open.
    /// </summary>
    private RedirectToPageResult LandOn(Guid id, string? compose = null, Guid? mailOperationId = null) =>
        ReturnCase is { } returnCaseId
            ? LandOnCase(returnCaseId, id, compose, mailOperationId)
            : InDialog ? LandOnInbox(id, compose, mailOperationId) : LandOnRecord(id, compose, mailOperationId);

    /// <summary>
    /// The Case page the dialog was opened from, at the list it was opened
    /// from (the Files section's Correspondence tab, or Queries), with
    /// <paramref name="open"/> opened by script; with none, the page alone.
    /// A Triage Case's Correspondence is under its Files tab.
    /// </summary>
    private RedirectToPageResult LandOnCase(Guid caseId, Guid? open, string? compose, Guid? mailOperationId) =>
        RedirectToPage(
            "/Cases/Details",
            pageHandler: null,
            routeValues: new
            {
                id = caseId,
                section = ReturnCaseSection,
                open,
                compose,
                mailOperationId
            },
            fragment: ReturnCaseFragment);

    private RedirectToPageResult LandOnRecord(Guid id, string? compose = null, Guid? mailOperationId = null) =>
        RedirectToPage(new
        {
            id,
            mailbox = MailboxFilter,
            folder = FolderFilter,
            pageNumber = PageRouteValue,
            search = SearchTerm,
            queue = QueueFilter,
            sort = OldestFirst ? "oldest" : null,
            compose,
            mailOperationId
        });

    /// <summary>
    /// The Inbox as the operator left it, with <paramref name="open"/> marked
    /// and opened by script; with none, the list alone.
    /// </summary>
    private RedirectToPageResult LandOnInbox(Guid? open, string? compose, Guid? mailOperationId) =>
        RedirectToPage("/Mail/Index", new
        {
            mailbox = MailboxFilter,
            folder = FolderFilter,
            search = SearchTerm,
            queue = QueueFilter,
            sort = OldestFirst ? "oldest" : null,
            pageNumber = PageRouteValue,
            selected = open,
            open,
            compose,
            mailOperationId
        });

    /// <summary>The Case or Triage Case a typed Case / PO reference names exactly; null when it names none.</summary>
    private async Task<Guid?> ResolveCaseIdAsync(
        ActionActor actor,
        string? reference,
        CancellationToken cancellationToken) =>
        (await FindCaseByReferenceAsync(actor, reference, includeTriage: true, cancellationToken))?.CaseId;

    /// <summary>One link step that did not complete: what the operator reads, and whether its confirmation is kept.</summary>
    private sealed record AssociationFailure(string Message, bool KeepConfirmation);

    /// <summary>
    /// One association step (v41 I13): claims the destination's edit authority
    /// through <see cref="OneCommandEditAuthority.ClaimAsync"/> (a Triage Case's Triage
    /// edit scope, a Case's edit lease), runs <paramref name="command"/> under
    /// it, and gives the authority back when the command did not complete. The
    /// command consumes the authority itself when it commits. Null on success.
    /// </summary>
    private async Task<AssociationFailure?> TryAssociateAsync(
        ActionActor actor,
        IntakeAssociationDestination destination,
        string leaseOperationKey,
        Func<OneCommandEditClaim, Task> command,
        CancellationToken cancellationToken)
    {
        var (claim, failure) = await ClaimAuthorityAsync(actor, destination, leaseOperationKey, cancellationToken);
        return claim is null
            ? failure
            : await RunClaimedAsync(actor, claim, command, cancellationToken);
    }

    /// <summary>The destination's edit authority, or why it was refused (nothing is written either way).</summary>
    private async Task<(OneCommandEditClaim? Claim, AssociationFailure? Failure)> ClaimAuthorityAsync(
        ActionActor actor,
        IntakeAssociationDestination destination,
        string leaseOperationKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var claim = await editAuthority.ClaimAsync(
                destination.CaseId,
                destination.IsTriageCase,
                destination.Version,
                actor,
                leaseOperationKey,
                cancellationToken);
            return (claim, null);
        }
        catch (StaffAuthorizationException)
        {
            throw;
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return (null, new(AssociationPreparationFailureMessage(exception), false));
        }
    }

    /// <summary>Runs <paramref name="command"/> under a claimed authority and gives it back when the command did not complete.</summary>
    private async Task<AssociationFailure?> RunClaimedAsync(
        ActionActor actor,
        OneCommandEditClaim claim,
        Func<OneCommandEditClaim, Task> command,
        CancellationToken cancellationToken)
    {
        try
        {
            await command(claim);
            return null;
        }
        catch (StaffAuthorizationException)
        {
            throw;
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            // A failure that leaves the result unknown releases nothing; one that
            // failed for good gives the authority back, and when that cannot be
            // done the form keeps its confirmation so the same confirmation retries.
            var releasePending = exception is not IntakeOperationConflictException
                && IsDefinitiveAssociationFailure(exception)
                && await ReleaseClaimAsync(actor, claim);
            return new(
                releasePending ? AssociationReleaseFailureMessage : AssociationFailureMessage(exception),
                releasePending || !IsDefinitiveAssociationFailure(exception));
        }
    }

    /// <summary>Gives a claimed authority back; true when it could not be (it then lapses on its own).</summary>
    private async Task<bool> ReleaseClaimAsync(ActionActor actor, OneCommandEditClaim claim)
    {
        try
        {
            await editAuthority.ReleaseAsync(
                claim,
                actor,
                $"mail-association-release:{Guid.NewGuid():N}",
                CancellationToken.None);
        }
        catch (Exception releaseException) when (IsDefinitiveAssociationFailure(releaseException))
        {
            return false;
        }
        catch (Exception releaseException) when (IntakeExceptionPolicy.IsRecoverable(releaseException))
        {
            return true;
        }

        return false;
    }

    /// <summary>A step that did not complete: its refusal on the record, and the confirmation kept where it must be retried.</summary>
    private Task<IActionResult> RefuseAssociationAsync(
        ActionActor actor,
        Guid id,
        AssociationFailure failure,
        string leaseOperationKey,
        string operationKey,
        CancellationToken cancellationToken)
    {
        ModelState.AddModelError(string.Empty, failure.Message);
        if (failure.KeepConfirmation)
        {
            RetainedLeaseOperationKey = leaseOperationKey;
            RetainedOperationKey = operationKey;
        }
        return ReloadAsync(actor, id, cancellationToken);
    }

    private static bool IsDefinitiveAssociationFailure(Exception exception) => exception is
        ArgumentException
        or InvalidOperationException
        or InvalidDataException
        or KeyNotFoundException
        or IntakeOperationConflictException
        or IntakeVersionConflictException
        or IntakeAssociationConflictException;

    private static string AssociationFailureMessage(Exception exception) => exception switch
    {
        IntakeOperationConflictException =>
            "This confirmation identity was already used with different details. Reload and review the action again.",
        _ when IsDefinitiveAssociationFailure(exception) =>
            "The message or case changed. Reload it, review the current target, and try again.",
        _ => "The association result could not be confirmed. Retry this same confirmation."
    };

    /// <summary>The refusal for a Case / PO that names no Case: the composer's existing sentence.</summary>
    private const string ChooseOneCaseMessage = "Choose one Case by its Case / PO reference.";

    private const string AssociationReleaseFailureMessage =
        "The association was not applied, but edit authority could not be released. Retry this same confirmation.";

    private static string AssociationPreparationFailureMessage(Exception exception) => exception switch
    {
        CaseEditLeaseConflictException or EditScopeConflictException =>
            "This case is currently being edited. Reload and try again later.",
        _ => "The message or case changed. Reload it, review the current target, and try again."
    };

    private static void RequireAssociationConfirmation(
        string operationKey,
        string leaseOperationKey,
        string reason)
    {
        if (!Guid.TryParseExact(operationKey, "D", out _))
        {
            throw new ArgumentException("The association confirmation has expired.", nameof(operationKey));
        }
        if (!Guid.TryParseExact(leaseOperationKey, "N", out _))
        {
            throw new ArgumentException("The case edit confirmation has expired.", nameof(leaseOperationKey));
        }
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500)
        {
            throw new ArgumentException("A reason of no more than 500 characters is required.", nameof(reason));
        }
    }

    // Opened from the Case page that lists it, the message was in no Inbox
    // list, so nothing is stated. Run after the return Case is taken.
    private bool IsOutsideListScope(RetainedMailDetail detail, MailFolderScope listFolder) =>
        ReturnCase is null
        && (ListDismissed != (detail.Summary.DismissedAtUtc is not null)
            || detail.Folder != listFolder
            || (MailboxFilter is { } mailbox
                && !string.Equals(mailbox, detail.Summary.MailboxId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            || (SearchTerm is not null && detail.Summary.Matches.Count == 0)
            || !MatchesQueue(detail.Summary));

    private bool TryParseListContext(out MailFolderScope listFolder)
    {
        if (!IndexModel.TryParseFolder(FolderFilter, out listFolder, out var dismissed)
            || !ParseQueueFilter()
            || !IndexModel.TryParseSort(SortOrder, out var oldestFirst))
        {
            return false;
        }

        ListDismissed = dismissed;
        OldestFirst = oldestFirst;
        return true;
    }

    private bool ParseQueueFilter()
    {
        if (!IndexModel.TryParseQueue(QueueFilter, out var normalized, out var noCaseFound))
        {
            return false;
        }
        QueueFilter = normalized;
        NoCaseFoundFilter = noCaseFound;
        return true;
    }

    private bool MatchesQueue(RetainedMailSummary summary)
    {
        if (NoCaseFoundFilter)
        {
            // The same membership the store lists (ApplyWorkspaceFilter): no
            // Case, and not decided to be a Pre-Pegasus case, which leaves the
            // scope the moment it is set.
            return summary.IntakeReceiptId is not null
                && summary.CaseId is null
                && summary.Classification?.Is(MailCategory.PrePegasusCase) != true;
        }
        return true;
    }

    /// <summary>
    /// What a classification correction refuses before any message is touched:
    /// a category the picker does not offer, a New instruction with no case
    /// type, and no reason. The message record and the list's ticked rows
    /// refuse with the same words, under the same field names.
    /// </summary>
    internal static void RefuseInvalidCorrection(
        ModelStateDictionary modelState,
        string? classificationKey,
        string? workTypeValue,
        string? correctionReason,
        out MailCategory? category,
        out CaseType? workType)
    {
        if (!MailClassificationSelection.TryParseSelection(
                classificationKey, workTypeValue, out category, out workType))
        {
            modelState.AddModelError(nameof(ClassificationKey), MailClassificationSelection.UnknownSelectionMessage);
        }
        if (string.IsNullOrWhiteSpace(correctionReason))
        {
            modelState.AddModelError(nameof(CorrectionReason), OperatorLabels.Inbox.CorrectionReasonRequired);
        }
    }

    public string? FolderRouteValue => IndexModel.ListFolderCode(ListFolder, ListDismissed);

    public int? PageRouteValue => PageNumber is > 1 ? PageNumber : null;

    /// <summary>The message's Type: its category, or with none, what no category reads for its link state.</summary>
    public static string DecisionLabel(MailClassificationResult? result, bool linked) =>
        result is { IsClassified: true, Category: { } category }
            ? category == MailCategory.NewInstruction && result.CaseType is { } caseType
                ? MailClassificationSelection.TypeSelectOptions
                    .First(option => option.Value == MailClassificationSelection.Combined(category, caseType)).Label
                : DecisionLabel(category)
            : MailClassificationSelection.NoCategoryLabel(linked);

    public static string DecisionLabel(MailCategory category) =>
        OperatorLabels.MailClassification(category);

    /// <summary>
    /// The one label for a message's Case cell when it has no Case, so every
    /// place that draws the cell says the same word.
    /// </summary>
    public static string AssociationLabel(string? caseReference) =>
        caseReference ?? OperatorLabels.Inbox.NoCase;

    public static string OutcomeLabel(RetainedMailSummary summary) => summary switch
    {
        // A Triage Case is the message's Case, but the chip names what it
        // is: a Triage, not an instruction Case created.
        { IsTriageCase: true } => OperatorLabels.Inbox.Triage,
        { CaseId: not null } => "Case created",
        { AllocationState.Status: IntakeAllocationProjectionStatus.Pending } => "Creating case",
        { AllocationState.Status: IntakeAllocationProjectionStatus.FailedRecoverable
            or IntakeAllocationProjectionStatus.FailedBlocked } => "Case not created",
        // A Triage request shares the NeedsSorting decision with mail that
        // found no Case, because both are pre-case, but they are not the same thing
        // and this column must not call one the other: the operator reported
        // this defect from this screen, which labelled a Triage request as
        // though a case were coming. The word is the Triage destination's
        // own (OperatorLabels.Inbox.Triage), not a new one.
        { Classification.IsTriageRequest: true } => OperatorLabels.Inbox.Triage,
        // A Pre-Pegasus case has left No Case Found by decision, so the chip
        // names the category rather than the scope it is no longer in.
        { Classification: { } decision } when decision.Is(MailCategory.PrePegasusCase)
            => OperatorLabels.MailClassification(MailCategory.PrePegasusCase),
        _ => OutcomeLabel(summary.ProcessingOutcome)
    };

    private static string OutcomeLabel(IntakeDecision? decision) => decision switch
    {
        IntakeDecision.CaseCreated => "Ready for case allocation",
        IntakeDecision.NeedsSorting => OperatorLabels.Inbox.NoCaseFound,
        IntakeDecision.OcrRequired => "Document text required",
        IntakeDecision.TechnicalFailure => "Technical failure",
        IntakeDecision.Unsupported => "Unsupported",
        IntakeDecision.ImageIntakeRegistered => "Vehicle images registered",
        _ => "Not yet processed"
    };
}
