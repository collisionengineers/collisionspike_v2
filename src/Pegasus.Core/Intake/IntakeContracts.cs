using System.Data.Common;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Intake;

public static class IntakeEnvelopeLimits
{
    /// <summary>
    /// One file uploaded through the staff form, which arrives inside one
    /// bounded multipart HTTP request.
    /// </summary>
    /// <remarks>
    /// Exactly 100 MB (100,000,000 bytes), the single per-file cap the manual
    /// and Automation intake channels use: a decimal megabyte, the unit the
    /// operator reads (operator, 26 September 2026; C07 item 5 had set
    /// 100 MiB). This class is the one owner of that figure: host and ingress
    /// limits may tighten it and may never raise it.
    ///
    /// The Principal API does not follow this cap. Its files arrive inline as
    /// base64 in one request body, so they are bounded by
    /// <see cref="MaximumPrincipalApiFileLength"/> instead.
    /// </remarks>
    public const int MaximumContentLength = 100_000_000;

    /// <summary>
    /// One received mailbox message, envelope and every attachment together.
    /// </summary>
    /// <remarks>
    /// A received instruction is not an uploaded file. The staff form takes
    /// one file, so <see cref="MaximumContentLength"/> bounds one file; an
    /// instruction email carries the covering message plus the 2–20+ documents
    /// and photographs of the job, and applying the one-file figure to the
    /// whole envelope refused real QDOS instructions outright — a 16.69 MB
    /// forward was rejected as <c>message_too_large</c> on 2026-08-05, against
    /// the 10 MiB one-file bound then in force, without ever being read.
    ///
    /// This bound is Exchange Online's largest message, 150 MiB
    /// (157,286,400 bytes; operator, 15 October 2026); a larger message is
    /// quarantined as <c>message_too_large</c>. The reader still enforces its
    /// own nesting, entity and decoded-byte limits, and the poll
    /// materializes a message in memory — so the practical ceiling can be
    /// lower and is set by the Worker instance, not by this number. It
    /// exists so that a genuine instruction is read and decided rather than
    /// refused at the door.
    /// </remarks>
    public const long MaximumMailboxContentLength = 150L * 1024 * 1024;

    /// <summary>
    /// The most files one staff Upload submission may select as a single
    /// group. Mirrors the 2–20+ documents a real QDOS instruction envelope
    /// carries (see <see cref="MaximumMailboxContentLength"/>), so a staff
    /// member reproducing that job manually is not capped below it.
    ///
    /// C07 item 5 retained 20 unchanged while the per-file
    /// cap rose, so the file count and the byte budget are now independent
    /// facts rather than two halves of one multiplication.
    /// </summary>
    public const int MaximumBatchFileCount = 20;

    /// <summary>
    /// One Principal API submission, decoded: every attached file together.
    ///
    /// It is not the mailbox bound, because the whole envelope arrives inline
    /// as base64 in one request body and is held in memory to be decoded. It
    /// is not the manual per-file bound either, because a real instruction
    /// carries the documents and photographs of a job: the mailbox note above
    /// records a genuine 16.69 MB QDOS instruction, so this is set comfortably
    /// above that. C07 item 5 left it unchanged.
    /// </summary>
    public const int MaximumPrincipalApiEnvelopeLength = 30 * 1024 * 1024;

    /// <summary>
    /// One file inside a Principal API submission.
    /// </summary>
    /// <remarks>
    /// Each Principal file is limited to 10 MiB while the decoded envelope
    /// can hold up to 30 MiB across files. This is separate from the larger
    /// staff Upload per-file bound.
    /// </remarks>
    public const int MaximumPrincipalApiFileLength = 10 * 1024 * 1024;

    /// <summary>
    /// The request body that carries it. Base64 costs a third again, plus the
    /// declared fields and JSON structure around them.
    /// </summary>
    public const int MaximumPrincipalApiRequestLength = 42 * 1024 * 1024;

    /// <summary>
    /// The aggregate file content in one staff Upload submission, excluding
    /// multipart boundaries and non-file form fields.
    /// </summary>
    /// <remarks>
    /// Pinned at exactly 200 MB (200,000,000 bytes; operator, 26 September
    /// 2026, where C07 item 5 had set 200 MiB). Every file may be at its
    /// individual cap; the batch as a whole may not.
    /// </remarks>
    public const long MaximumBatchFileContentLength = 200_000_000L;

    /// <summary>
    /// The multipart request body budget for one whole Upload submission.
    /// </summary>
    /// <remarks>
    /// The body budget adds fixed multipart overhead to the independently
    /// pinned file-content budget; it is deliberately not derived from
    /// <see cref="MaximumBatchFileCount"/> times
    /// <see cref="MaximumContentLength"/>: raising the per-file cap while
    /// deriving this figure would hand one request a body budget far past what
    /// the Web instance can hold. Every file may be at its individual cap; the
    /// batch as a whole may not, and is refused by this budget first.
    /// </remarks>
    public const long MaximumBatchContentLength =
        MaximumBatchFileContentLength + MultipartOverhead;

    /// <summary>
    /// Fixed slack for multipart boundaries and non-file form fields,
    /// independent of how many files are in the batch.
    /// </summary>
    public const long MultipartOverhead = 64 * 1024;

}

/// <summary>
/// What processing did with a received source.
/// </summary>
/// <remarks>
/// There is no decision meaning "a human has not pressed the button yet".
/// The requirements are explicit that definitive authorised intake
/// creates exactly one instructed Case idempotently and that the allocation
/// decision adds no universal manual acceptance gate, and the operator notes
/// send only ambiguous Principal, instruction-type or case evidence — and any
/// unidentified e-mail — to <see cref="NeedsSorting"/>. So a definitive
/// instruction is <see cref="CaseCreated"/> with the reference already
/// allocated, ambiguity is <see cref="NeedsSorting"/>. Only image material
/// becomes an Unidentified item, and a reasoned refusal of it closes that
/// item; an e-mail is refused by Dismiss, and a manual-upload document that
/// cannot become a Case is refused by its upload.
///
/// <see cref="CaseCreated"/> is a processing decision — the instruction is
/// definitive enough to allocate on — not proof that a Case exists. The
/// allocation/link projection alone says whether one does.
/// </remarks>
public enum IntakeDecision
{
    CaseCreated,
    NeedsSorting,
    Unsupported,
    OcrRequired,
    TechnicalFailure,
    ImageIntakeRegistered
}

public enum IntakeEvidenceSource
{
    EmailBody,
    PdfContent,
    DocumentContent,
    ImageContent,
    Sender,
    Subject,
    FileName,
    MimeType,
    StaffCorrection,
    SystemDefault,

    /// <summary>
    /// A value the authenticated Principal stated over the Principal API.
    /// It is neither something a document said nor something a person
    /// here keyed, and the case record must not report it as either.
    /// </summary>
    PrincipalDeclaration
}

public enum IntakeEvidenceStrength
{
    Strong,
    Weak
}

public enum IntakeEvidenceFinding
{
    SupportsPrincipal,
    ContradictsTransport,
    ExtractedField,
    ConflictingField,
    MissingField,
    Information,
    AcceptedTriageMatch
}

/// <summary>
/// Stable policy signals retained with an intake assessment. They are facts
/// established by Core policy rather than text copied from the incoming file.
/// </summary>
public static class IntakeEvidenceSignals
{
    public const string RecognizedNonImageDocument =
        "recognized-non-image-document";

    public const string AmbiguousInstructionSelection =
        "ambiguous-instruction-selection";

    public const string ConflictingInstructionSelection =
        "conflicting-instruction-selection";

    /// <summary>
    /// The reader could not complete the source within its safe limits. An
    /// incomplete read never enters image automation.
    /// </summary>
    public const string IncompleteRead = "incomplete-read";

    /// <summary>
    /// The member of staff who uploaded the file declared its Case before the
    /// upload (Add evidence on a Case page): no identification ran.
    /// </summary>
    public const string DeclaredDestination = "declared-destination";
}

/// <summary>
/// The one owner of the actor string an upload is staged under. The Upload
/// page writes it and processing reads the staff subject back out of it when
/// a declared destination is linked in that member of staff's name.
/// </summary>
public static class IntakeActorIdentity
{
    private const string StaffPrefix = "staff:";
    private const string PhotoCapturePrefix = "photo-capture:";

    /// <summary>The actor a photo link's receipts carry: the capture, not a person.</summary>
    public static string PhotoCapture(Guid captureId) =>
        PhotoCapturePrefix + captureId.ToString("N");

    public static bool TryParsePhotoCapture(string? actor, out Guid captureId)
    {
        if (actor is not null
            && actor.StartsWith(PhotoCapturePrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(actor[PhotoCapturePrefix.Length..], "N", out captureId))
        {
            return true;
        }

        captureId = Guid.Empty;
        return false;
    }

    /// <summary>The actor a settled WhatsApp burst's receipts carry: the settling pass, not a person.</summary>
    public const string WhatsAppBurst = "whatsapp-burst";

    public static string Staff(string subjectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        return StaffPrefix + subjectId;
    }

    public static bool TryParseStaff(string? actor, out string subjectId)
    {
        if (actor is not null
            && actor.StartsWith(StaffPrefix, StringComparison.Ordinal)
            && actor.Length > StaffPrefix.Length)
        {
            subjectId = actor[StaffPrefix.Length..];
            return true;
        }

        subjectId = string.Empty;
        return false;
    }
}

public enum IntakeSourceReadStatus
{
    Readable,
    Unsupported,
    TechnicalFailure
}

public enum IntakeSourceChannel
{
    ManualUpload,
    Mailbox,
    Automation,
    PrincipalApi,

    /// <summary>
    /// A photo, document or video a photo link received from a customer's or
    /// an AMC's or bodyshop's phone. Each item is its own receipt;
    /// its capture decides where it files.
    /// </summary>
    PhotoCapture,

    /// <summary>
    /// A burst of images from a WhatsApp chat linked to a contact, filed by
    /// the Worker once the burst is quiet. The burst is one submission group;
    /// where it files is decided by the Case its messages are linked to or by
    /// the registration its photographs read.
    /// </summary>
    WhatsApp
}

public enum InstructionPolicyApplicability
{
    Applicable,
    NotApplicable,
    Indeterminate
}

public enum MailRouteDisposition
{
    Accepted,
    NoMatch,
    NeedsSorting
}

public enum MailRouteKind
{
    DirectPrincipal,
    Intermediary
}

public sealed record MailRoutePredicateResult(
    string Key,
    bool Matched,
    string Detail);
public sealed record MailRouteIdentity(
    string Address,
    string SourceLabel);


public sealed record MailRouteSelection(
    string RouteOwnerCode,
    MailRouteKind Kind,
    string PrincipalCode);

public sealed record MailRouteEvaluationResult(
    MailRouteDisposition Disposition,
    MailRouteSelection? SelectedRoute,
    IReadOnlyList<MailRoutePredicateResult> Predicates,
    string Reason,
    string PolicyKey,
    int PolicyVersion,
    IReadOnlyList<MailRouteIdentity> TransportIdentities,
    IReadOnlyList<MailRouteIdentity> OriginalIdentities,
    MailRouteIdentity? EffectiveSender);

public interface IMailRoutePolicy
{
    MailRouteEvaluationResult Evaluate(
        IntakeSourceReadResult readResult,
        InstructionPolicySelection? instruction = null,
        IntermediaryDomains? intermediaries = null);
}

public sealed record IntakeSourceIdentity(
    IntakeSourceChannel Channel,
    string ExternalReceiptToken);

public sealed class IntakeSourceIdentityConflictException : Exception
{
    public IntakeSourceIdentityConflictException()
        : base("The source identity is already associated with different content.")
    {
    }

    public IntakeSourceIdentityConflictException(
        string existingSourceHash,
        string presentedSourceHash)
        : this()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(existingSourceHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(presentedSourceHash);
        ExistingSourceHash = existingSourceHash;
        PresentedSourceHash = presentedSourceHash;
    }

    public string? ExistingSourceHash { get; }

    public string? PresentedSourceHash { get; }
}

public sealed class IntakeArtifactRetentionException : Exception
{
    public IntakeArtifactRetentionException(Exception innerException)
        : base("The intake source could not be retained.", innerException)
    {
    }
}

/// <param name="DeclaredCaseId">
/// The Case a member of staff chose before uploading (Add evidence on a Case
/// page). Processing links the file to it as that member of staff's
/// decision and runs no identification. Null for every other route.
/// </param>
/// <param name="DeclaredDocumentType">
/// The type the member of staff chose for this file as they uploaded it to
/// the declared Case (one choice per file). Null when none was
/// chosen, so the file is filed as Other; never set without
/// <paramref name="DeclaredCaseId"/>.
/// </param>
public sealed record IntakeSource(
    string FileName,
    string MediaType,
    ReadOnlyMemory<byte> Content,
    DateTimeOffset ReceivedAtUtc,
    string Actor,
    IntakeSourceIdentity SourceIdentity,
    Guid? DeclaredCaseId = null,
    DocumentSemanticRole? DeclaredDocumentType = null);

/// <param name="ContentSha256">
/// The SHA-256 of exactly the bytes <paramref name="OpenContentAsync"/>
/// returns, when the caller has already read them through to compute it, so
/// they are not read again only to hash them. The staging copy still hashes
/// what it keeps and refuses bytes that differ from it. Null to hash here.
/// </param>
public sealed record StreamedIntakeSource(
    string FileName, string MediaType, long ContentLength,
    Func<CancellationToken, ValueTask<Stream>> OpenContentAsync,
    DateTimeOffset ReceivedAtUtc, string Actor, IntakeSourceIdentity SourceIdentity,
    Guid? DeclaredCaseId = null,
    DocumentSemanticRole? DeclaredDocumentType = null,
    string? ContentSha256 = null);

/// <summary>One uploaded source whose immutable bytes can be reopened without materialising them in Web memory.</summary>

/// <summary>
/// What kind of place in a source a locator names. One enumeration, because a
/// candidate is read from exactly one kind of place: a whole document, a page,
/// a table cell, a PDF form field, a bounded text region, or a part of an
/// e-mail message.
/// </summary>
public enum IntakeLocatorKind
{
    Document,
    Page,
    TableCell,
    FormField,
    Region,
    MessagePart
}

/// <summary>
/// Which part of a transported message a fragment came from. An outer
/// transport envelope, the message a sender actually wrote, the history quoted
/// beneath it and an attachment are four different pieces of evidence about
/// four possibly different senders, and collapsing them is how a forwarding
/// desk comes to be recorded as the instructing party.
/// </summary>
public enum IntakeMessagePart
{
    None,
    OuterTransport,
    CurrentBody,
    QuotedHistory,
    Attachment
}

/// <summary>
/// The smallest useful statement of WHERE in a source something was read.
///
/// One locator serves every shape the intake pipeline actually meets — page,
/// table cell, PDF form field, bounded text region and message part — because a
/// second document model is exactly what the stream is forbidden to grow. The
/// fields a given kind does not use stay null; nothing infers a page from a
/// cell or a cell from a label.
/// </summary>
/// <param name="Table">
/// The table's own identity within its source (its ordinal, as the reader met
/// it). Paired with <paramref name="Row"/> and <paramref name="Column"/> it
/// makes <see cref="Cell"/>, the frozen projection's cell string.
/// </param>
/// <param name="Region">
/// A bounded region of the source text or page, written as the reader chose to
/// bound it. Never a global positional line number: a region is meaningful only
/// against the source it names.
/// </param>
/// <param name="Occurrence">
/// Which repetition of the same evidence this is within its source, counted
/// from zero. Identical bytes are evidence twice when a document says a thing
/// twice.
/// </param>
public sealed record IntakeSourceLocator(
    IntakeLocatorKind Kind,
    int? Page = null,
    int? Table = null,
    int? Row = null,
    int? Column = null,
    string? FormField = null,
    string? Region = null,
    IntakeMessagePart MessagePart = IntakeMessagePart.None,
    int Occurrence = 0,
    string? Sha256 = null,
    string? DocumentRole = null)
{
    /// <summary>
    /// The cell string the frozen <see cref="SourceFieldCandidate"/> projection
    /// carries, or null when this locator does not name a cell. Written in one
    /// place so a store and a page cannot spell it differently.
    /// </summary>
    public string? Cell => Table is null || Row is null || Column is null
        ? null
        : $"T{Table}R{Row}C{Column}";

    public static IntakeSourceLocator ForPage(int page, int occurrence = 0) =>
        new(IntakeLocatorKind.Page, Page: page, Occurrence: occurrence);

    public static IntakeSourceLocator ForCell(
        int table,
        int row,
        int column,
        int? page = null,
        int occurrence = 0) =>
        new(
            IntakeLocatorKind.TableCell,
            Page: page,
            Table: table,
            Row: row,
            Column: column,
            Occurrence: occurrence);

    public static IntakeSourceLocator ForFormField(
        string formField,
        int? page = null,
        string? region = null,
        int occurrence = 0) =>
        new(
            IntakeLocatorKind.FormField,
            Page: page,
            FormField: formField,
            Region: region,
            Occurrence: occurrence);

    public static IntakeSourceLocator ForMessagePart(
        IntakeMessagePart messagePart,
        string? region = null,
        int occurrence = 0) =>
        new(
            IntakeLocatorKind.MessagePart,
            Region: region,
            MessagePart: messagePart,
            Occurrence: occurrence);
}

/// <param name="Locator">
/// Where in the source the fragment was read. Null when the reader could offer
/// nothing better than the whole source, which is honest rather than guessed.
/// </param>
public sealed record IntakeContentFragment(
    IntakeEvidenceSource Source,
    string SourceLabel,
    string Text,
    IntakeSourceLocator? Locator = null);

public enum IntakeSenderIdentityKind
{
    Transport,
    AttachedOriginal,
    InlineForwardedOriginal
}

public sealed record IntakeTransportEvidence(
    IntakeEvidenceSource Source,
    string Value,
    IntakeSenderIdentityKind SenderIdentityKind = IntakeSenderIdentityKind.Transport,
    string? SourceLabel = null);

public sealed record IntakeSourceIssue(
    string Code,
    string Reason,
    IntakeEvidenceSource Source);

public enum IntakeAssetKind
{
    Source,
    Attachment,
    InlineImage,
    EmbeddedImage
}

public enum IntakeAssetDisposition
{
    Source,
    Attachment,
    Inline,
    Embedded
}

public sealed record IntakeAssetBounds(
    double Left,
    double Bottom,
    double Right,
    double Top);

/// <param name="Fingerprint">
/// The image's difference hash, which <see cref="KnownGraphics"/> matches.
/// The reader records it for every JPEG and PNG that decodes; it is used
/// before storage and never persisted.
/// </param>
/// <param name="InHeaderOrFooter">
/// Whether a Word document places the image in a header or footer. The reader
/// states where the image sits and <see cref="InstructionEvidenceImages"/>
/// decides what that means; like the fingerprint it is never persisted.
/// </param>
public sealed record IntakeAssetCandidate(
    string SourceLabel,
    string FileName,
    string MediaType,
    ReadOnlyMemory<byte> Content,
    IntakeAssetKind Kind,
    IntakeAssetDisposition Disposition,
    int? PageNumber = null,
    IntakeAssetBounds? Bounds = null,
    int? WidthPixels = null,
    int? HeightPixels = null,
    ulong? Fingerprint = null,
    bool InHeaderOrFooter = false);

public sealed record ScannedPdfOcrCandidate(
    string SourceLabel,
    int PageNumber);

/// <summary>
/// One PDF the reader opened: the label its pages and images carry, whether
/// it is the source itself rather than a file the source carries, its page
/// count, and whether any page holds a readable text layer. A PDF the reader
/// could not open states no pages and no text.
/// </summary>
public sealed record IntakePdfReading(
    string SourceLabel,
    bool IsRoot,
    int PageCount,
    bool HasTextLayer);

/// <param name="CarriesWordDocument">
/// Whether the source carries a Word document (.doc or .docx) rather than
/// being one. The reader states it before it opens the file, so a Word
/// document it could not open, or whose read a limit stopped, is still one
/// the source carries.
/// </param>
public sealed record IntakeSourceReadResult(
    IntakeSourceReadStatus Status,
    IReadOnlyList<IntakeContentFragment> Content,
    IReadOnlyList<IntakeTransportEvidence> TransportEvidence,
    IReadOnlyList<IntakeSourceIssue> Issues,
    bool RequiresOcr,
    string? FailureCode = null,
    string? FailureReason = null,
    IReadOnlyList<IntakeAssetCandidate>? Assets = null,
    IReadOnlyList<ScannedPdfOcrCandidate>? OcrCandidates = null,
    bool IsIncomplete = false,
    string ReaderKey = "unspecified_reader",
    string ReaderVersion = "1",
    IReadOnlyList<IntakeAttachmentDescriptor>? Attachments = null,
    IReadOnlyList<IntakeContentFragment>? Companions = null,
    IntakeEmailSummary? RootEmail = null,
    IReadOnlyList<IntakePdfReading>? Pdfs = null,
    bool CarriesWordDocument = false)
{
    public IReadOnlyList<IntakeAssetCandidate> AssetCandidates => Assets ?? [];

    public IReadOnlyList<IntakePdfReading> PdfReadings => Pdfs ?? [];

    public IReadOnlyList<ScannedPdfOcrCandidate> ScannedPdfPages => OcrCandidates ?? [];

    public IReadOnlyList<IntakeAttachmentDescriptor> AttachmentRecords => Attachments ?? [];

    /// <summary>
    /// The current submission's other readable documents: the ones the
    /// instruction-document selector did not select, typically the
    /// third-party engineer report attached alongside the letter. No
    /// labelled instruction field is ever read from here — only a policy's
    /// own report-grammar pass reads it, so a companion can supply a fact
    /// the instruction itself never printed without being able to speak for
    /// the instruction.
    /// </summary>
    public IReadOnlyList<IntakeContentFragment> CompanionContent => Companions ?? [];
}

public sealed record IntakeAttachmentDescriptor(
    string FileName,
    string MediaType,
    long? ContentLength,
    int Ordinal = 0,
    string? SourceLabel = null);

/// <summary>
/// The submitted source as a message, when the source is an email: what the
/// Correspondence tab and the mail viewer show for a polled message, read once
/// by the reader so an uploaded <c>.eml</c> can be retained the same way.
/// <see cref="ReplyIdentities"/> holds the messages it answers, from its
/// In-Reply-To and References headers: empty when it carries neither, null
/// when the reader could not tell. <see cref="HasHtmlBody"/> is whether the
/// message has an HTML part, so it can be shown as it was sent.
/// </summary>
public sealed record IntakeEmailSummary(
    string? SenderAddress,
    string? SenderDisplayName,
    IReadOnlyList<string> ToAddresses,
    IReadOnlyList<string> CcAddresses,
    IReadOnlyList<string> ReplyToAddresses,
    string? Subject,
    string? BodyPlainText,
    IReadOnlyList<RetainedMailboxAttachment> Attachments,
    string? ThreadIdentity,
    DateTimeOffset? SentAtUtc,
    IReadOnlyList<string>? ReplyIdentities = null,
    bool? HasHtmlBody = null);

public sealed record IntakeAssetRecord(
    Guid Id,
    string SourceLabel,
    string FileName,
    string MediaType,
    IntakeAssetKind Kind,
    IntakeAssetDisposition Disposition,
    long ContentLength,
    string ContentHash,
    string StorageKey,
    int? PageNumber,
    IntakeAssetBounds? Bounds,
    int? WidthPixels,
    int? HeightPixels,
    IncomingArtifactCustodyState CustodyState = IncomingArtifactCustodyState.Unknown);

public sealed record IntakeEvidence(
    IntakeEvidenceSource Source,
    IntakeEvidenceStrength Strength,
    IntakeEvidenceFinding Finding,
    string Signal,
    string Detail,
    string? MatcherKey = null,
    int? MatcherVersion = null);

/// <param name="Value">
/// The value as the extraction engine bounded it — trimmed, with runs of
/// whitespace collapsed. It is not a normalized value: no field is
/// canonicalized here.
/// </param>
/// <param name="RawValue">
/// The source text exactly as it was printed, before the engine trimmed or
/// collapsed anything. Null when it is identical to <paramref name="Value"/>.
/// Normalization never destroys the source value, so the raw form is what an
/// operator reviewing a conflict is shown.
/// </param>
public sealed record InstructionFieldCandidate(
    string Value,
    IntakeEvidenceSource Source,
    string SourceLabel,
    IntakeSourceLocator? Locator = null,
    string? RawValue = null)
{
    /// <summary>The printed value: the raw text when one was kept, else the bounded value.</summary>
    public string SourceValue => RawValue ?? Value;
}

public sealed record InstructionReviewField(
    string Name,
    string? SuggestedValue,
    IReadOnlyList<InstructionFieldCandidate> Candidates,
    bool IsDefaulted,
    bool HasConflict)
{
    /// <summary>
    /// The existing case field this profile binds to its typed instruction
    /// draft. Printed names and source candidates remain unchanged. A method
    /// keeps this derived identity out of the persisted review-field JSON.
    /// </summary>
    public string? ToCaseDataFieldName() => InstructionDraftFields.CaseDataFieldName(Name);
}

public sealed record InstructionDraft(
    string? SuggestedPrincipalCode,
    string? ClaimantName,
    string? ClaimNumber,
    string? VehicleRegistration,
    string? VehicleMake,
    string? VehicleModel,
    long? VehicleMileage,
    string? AccidentCircumstances,
    DateOnly? DateOfIncident,
    string? InspectionAddress,
    DateOnly? InspectionDate = null,
    // Below here: optional fields. Some extraction profiles read them (VAT
    // status, the claimant's address and telephone), and a Principal that
    // declares its instruction over the API states them directly;
    // the draft is the one carrier every downstream owner already reads, so
    // they belong here rather than in a second pre-case record.
    string? VehicleMileageUnit = null,
    string? VatStatus = null,
    string? ClaimantAddress = null,
    string? ClaimantContactNumber = null,
    string? Notes = null);

public sealed record IntakeReceipt(
    Guid Id,
    string SourceFileName,
    string MediaType,
    long SourceLength,
    string SourceHash,
    IntakeSourceIdentity SourceIdentity,
    DateTimeOffset ReceivedAtUtc,
    DateTimeOffset ProcessedAtUtc,
    IntakeDecision Decision,
    string DecisionReason,
    IReadOnlyList<IntakeEvidence> Evidence,
    IReadOnlyList<InstructionReviewField> Fields,
    InstructionDraft? InstructionDraft,
    IReadOnlyList<string> MissingFields,
    string? FailureCode,
    string? FailureReason,
    bool IsDuplicate,
    string SourceReaderKey,
    string SourceReaderVersion,
    string? ExtractionPolicyKey,
    int? ExtractionPolicyVersion,
    IReadOnlyList<IntakeAssetRecord>? Assets = null,
    IReadOnlyList<ScannedPdfOcrCandidate>? OcrCandidates = null,
    MailRouteEvaluationResult? MailRouteDecision = null,
    long Version = 0,
    Guid? AcceptedCaseId = null,
    Guid? ManualLinkedCaseId = null,
    long? ManualAssociationVersion = null,
    MailClassificationResult? MailClassificationDecision = null,
    CaseMatchEvaluationResult? CaseMatchDecision = null,
    IntakeAllocationState? AllocationState = null,
    string? AcceptedCaseReference = null,
    string? ManualLinkedCaseReference = null,
    ActorKind? ManualAssociationActorKind = null,
    string? ManualAssociationOperationKey = null,
    Guid? DeclaredCaseId = null,
    int? MailClassificationVersion = null,
    DocumentSemanticRole? DeclaredDocumentType = null)
{
    /// <summary>
    /// Whether staff, or automation acting as staff, corrected the mail
    /// classification: the stored decision is then the accepted one, and a
    /// re-evaluation reads it instead of classifying the message again.
    /// </summary>
    public bool IsMailClassificationCorrected => MailClassificationVersion > 1;

    public IReadOnlyList<IntakeAssetRecord> AssetRecords => Assets ?? [];

    public IReadOnlyList<ScannedPdfOcrCandidate> ScannedPdfPages => OcrCandidates ?? [];

    /// <summary>
    /// The member of staff who uploaded this file chose its Case first (Add
    /// evidence on a Case page). Processing links it there in their name; no
    /// identification ran and no Unidentified item is made for it.
    /// </summary>
    public bool HasDeclaredDestination => DeclaredCaseId is not null;

    public Guid? CurrentCaseId =>
        ManualAssociationVersion is null ? AcceptedCaseId : ManualLinkedCaseId;

    /// <summary>
    /// Whether the current case association was an explicit staff decision
    /// rather than the pipeline's automatic one — the automatic paths record
    /// their association under a system-worker actor. Owned here, beside the
    /// rest of the association derivation, so no surface re-derives
    /// provenance from raw actor identity.
    /// </summary>
    public bool AssociationWasStaffDecision =>
        CurrentCaseId is not null && ManualAssociationActorKind == ActorKind.Staff;

    /// <summary>
    /// Whether unlinking this receipt cancels the case it is currently linked
    /// to. True when that case is the one this receipt's own acceptance
    /// created: unlinking then takes the case's only source away. A receipt
    /// since relinked to some other case is not that case's source, so
    /// unlinking it leaves that case alone. Derived here beside the rest of the
    /// association rules so no surface works it out again from raw fields.
    /// </summary>
    public bool UnlinkCancelsCase =>
        AcceptedCaseId is not null && AcceptedCaseId == CurrentCaseId;

    public string? CurrentCaseReference =>
        ManualAssociationVersion is null
            ? AcceptedCaseReference
            : ManualLinkedCaseReference ?? AcceptedCaseReference;
}

public sealed record IntakeReceiptDraft(
    string SourceFileName,
    string MediaType,
    long SourceLength,
    string SourceHash,
    IntakeSourceIdentity SourceIdentity,
    DateTimeOffset ReceivedAtUtc,
    DateTimeOffset ProcessedAtUtc,
    string Actor,
    IntakeDecision Decision,
    string DecisionReason,
    IReadOnlyList<IntakeEvidence> Evidence,
    IReadOnlyList<InstructionReviewField> Fields,
    InstructionDraft? InstructionDraft,
    IReadOnlyList<string> MissingFields,
    string? FailureCode,
    string? FailureReason,
    string SourceReaderKey,
    string SourceReaderVersion,
    string? ExtractionPolicyKey,
    int? ExtractionPolicyVersion,
    IReadOnlyList<IntakeAssetRecord>? Assets = null,
    IReadOnlyList<ScannedPdfOcrCandidate>? OcrCandidates = null,
    MailRouteEvaluationResult? MailRouteDecision = null,
    MailClassificationResult? MailClassificationDecision = null,
    CaseMatchEvaluationResult? CaseMatchDecision = null,
    IReadOnlyList<IntakeSearchDocument>? SearchDocuments = null,
    Guid? DeclaredCaseId = null,
    DocumentSemanticRole? DeclaredDocumentType = null)
{
    public IReadOnlyList<IntakeAssetRecord> AssetRecords => Assets ?? [];

    public IReadOnlyList<ScannedPdfOcrCandidate> ScannedPdfPages => OcrCandidates ?? [];

    public IReadOnlyList<IntakeSearchDocument> SearchDocumentRecords => SearchDocuments ?? [];
}

/// <summary>
/// One queryable projection of text the canonical intake reader already produced.
/// A null attachment name denotes the root message body; named rows are attachment
/// content. Empty text records that an attachment was retained but not searchable.
/// </summary>
public sealed record IntakeSearchDocument(
    string SourceLabel,
    string? AttachmentFileName,
    string? Text,
    int? AttachmentOrdinal = null)
{
    public bool IsSearchable => !string.IsNullOrWhiteSpace(Text);
}

/// <summary>
/// One row of the Inbox.
/// </summary>
/// <remarks>
/// Sender and subject are what an operator recognises a message by. The row
/// used to carry only <c>SourceFileName</c>, which for mailbox material was a
/// hex <c>.eml</c> name — an identifier, not a description; it is now the
/// subject (<see cref="EmailSourceFormat.RetainedMessageFileName"/>). Where a
/// manual upload genuinely has no sender or subject, the file name is what
/// there is, and the surface says "Manual upload" rather than inventing one.
///
/// <paramref name="CaseReference"/> is present when this message produced or
/// was linked to a case, so the row can say which one instead of leaving the
/// operator to open it and find out.
/// </remarks>
public sealed record IntakeReceiptSummary(
    Guid Id,
    string SourceFileName,
    DateTimeOffset ReceivedAtUtc,
    IntakeDecision Decision,
    string? FailureReason,
    string? Sender = null,
    string? Subject = null,
    Guid? CaseId = null,
    string? CaseReference = null,
    IntakeAllocationState? AllocationState = null);

public sealed record InstructionExtractionResult(
    InstructionPolicyApplicability Applicability,
    IReadOnlyList<IntakeEvidence> Evidence,
    IReadOnlyList<InstructionReviewField> Fields,
    InstructionDraft? InstructionDraft,
    IReadOnlyList<string> MissingFields,
    string PolicyKey,
    int PolicyVersion);

public sealed record EstablishedPrincipalContext(
    string PrincipalCode,
    string PolicyKey,
    int PolicyVersion);

public sealed record InstructionExtractionTiming(DateTimeOffset ReceivedAtUtc)
{
    public InstructionExtractionTiming(int year, int month, int day, int hour, int minute, int second, TimeSpan offset)
        : this(new DateTimeOffset(year, month, day, hour, minute, second, offset))
    {
    }

    public static implicit operator InstructionExtractionTiming(DateTimeOffset receivedAtUtc) =>
        new(receivedAtUtc);
}

public interface IInstructionExtractionPolicy
{
    string PrincipalCode { get; }

    InstructionExtractionResult Extract(
        IntakeSourceReadResult readResult,
        InstructionExtractionTiming timing,
        EstablishedPrincipalContext principalContext);
}
public interface IIntakeSourceReader
{
    Task<IntakeSourceReadResult> ReadAsync(IntakeSource source, CancellationToken cancellationToken);
}

public static class IntakeExceptionPolicy
{
    public static bool IsRecoverable(Exception exception) =>
        exception is not OperationCanceledException
            and not OutOfMemoryException
            and not AccessViolationException;

    /// <summary>
    /// Microsoft.Data.SqlClient 6.1.1 raises an exhausted connection pool as an
    /// <see cref="InvalidOperationException"/> ("...prior to obtaining a
    /// connection from the pool..."), not as a <see cref="DbException"/>, and
    /// Core cannot reference the SqlClient type, so Core matches the message.
    /// </summary>
    private const string PoolTimeoutMessageFragment = "obtaining a connection from the pool";

    /// <summary>
    /// Faults worth a bounded retry rather than an immediate terminal outcome:
    /// the named intake conflicts, the dependency-unavailable fault adapters
    /// translate to, raw I/O, timeout and database faults, and the connection
    /// pool timeout, including any of those wrapped by another exception, which
    /// is how EF surfaces a deadlock or dropped connection. Retryable
    /// processing must remain in processing rather than allocating a terminal
    /// decision or an Unidentified reference on the first attempt.
    /// </summary>
    public static bool IsTransientFailure(Exception exception) =>
        exception is IntakeArtifactRetentionException
            or IntakeOperationConflictException
            or IntakeVersionConflictException
            or IntakeDependencyUnavailableException
            or IOException
            or TimeoutException
            or DbException
        || (exception is InvalidOperationException
            && exception.Message.Contains(PoolTimeoutMessageFragment, StringComparison.Ordinal))
        || (exception.InnerException is { } inner && IsTransientFailure(inner));
}

public enum StagedArtifactDisposition
{
    Pending = 0,
    Completed = 1,
    Failed = 2,
    Unmatched = 3,
    Orphan = 4
}

public sealed record StagedArtifactInventoryItem(
    string StorageKey,
    string ContentHash,
    long ContentLength,
    DateTimeOffset FirstSeenAtUtc,
    StagedArtifactDisposition Disposition,
    string ConcurrencyToken);

/// <param name="NextContinuation">
/// Where the next page of the listing starts; null at the end of the listing.
/// </param>
public sealed record StagedArtifactInventoryPage(
    IReadOnlyList<StagedArtifactInventoryItem> Items,
    string? NextContinuation);

public sealed record IntakeQuarantineArtifact(
    string StorageKey,
    string ContentHash,
    long ContentLength);

public interface IIntakeQuarantineArtifactStore
{
    Task<IntakeQuarantineArtifact> StoreStreamAsync(
        Stream content,
        long contentLength,
        CancellationToken cancellationToken);

    Task VerifyAsync(
        IntakeQuarantineArtifact artifact,
        CancellationToken cancellationToken);

    /// <summary>
    /// The artifact this store already holds under <paramref name="storageKey"/>,
    /// without reading or writing anything: only the store's own
    /// content-addressed key for exactly <paramref name="sha256"/> is adopted.
    /// Null means the key is not one to adopt, and the caller stores the bytes.
    /// </summary>
    IntakeQuarantineArtifact? TryAdopt(string storageKey, string sha256, long contentLength) => null;
}

public interface IIntakeArtifactStore
{
    Task<string> StoreAsync(
        string contentHash,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken);

    Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId, string contentHash,
        Stream content, long contentLength, DateTimeOffset firstSeenAtUtc,
        CancellationToken cancellationToken);

    Task<ReadOnlyMemory<byte>?> ReadAsync(
        string storageKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// The durable content <see cref="StoreAsync"/> kept under
    /// <paramref name="contentHash"/>, or null when the store holds none. The
    /// store builds its own key, so a caller never does.
    /// </summary>
    Task<ReadOnlyMemory<byte>?> ReadByHashAsync(
        string contentHash,
        CancellationToken cancellationToken);

    async Task<StagedArtifactInventoryItem> StageAsync(
        Guid stagedReceiptId,
        string contentHash,
        ReadOnlyMemory<byte> content,
        DateTimeOffset firstSeenAtUtc,
        CancellationToken cancellationToken)
    {
        var storageKey = await StoreAsync(contentHash, content, cancellationToken);
        return new(
            storageKey,
            contentHash,
            content.Length,
            firstSeenAtUtc,
            StagedArtifactDisposition.Pending,
            string.Empty);
    }

    /// <summary>
    /// The content-addressed key <see cref="StoreAsync"/> returns for
    /// <paramref name="verifiedContent"/>, whose staged copy at
    /// <paramref name="stagingKey"/> the caller has just read and hashed. A
    /// store that can copy the staged bytes within itself does that; the
    /// default stores them.
    /// </summary>
    Task<string> PromoteStagedAsync(
        string stagingKey,
        string contentHash,
        ReadOnlyMemory<byte> verifiedContent,
        CancellationToken cancellationToken) =>
        StoreAsync(contentHash, verifiedContent, cancellationToken);

    Task<StagedArtifactInventoryItem?> GetStagedAsync(
        string storageKey,
        CancellationToken cancellationToken) =>
        Task.FromResult<StagedArtifactInventoryItem?>(null);

    /// <summary>
    /// At most <paramref name="maximumItems"/> staged artifacts, starting where
    /// <paramref name="continuation"/> left off, or at the start when it is null.
    /// </summary>
    Task<StagedArtifactInventoryPage> ListStagedAsync(
        int maximumItems,
        string? continuation,
        CancellationToken cancellationToken) =>
        Task.FromResult(new StagedArtifactInventoryPage([], null));

    /// <summary>
    /// Sets the staged artifact's disposition only while it still has
    /// <paramref name="expectedConcurrencyToken"/>. <paramref name="expectedDisposition"/>
    /// is the disposition the caller listed; the store's own tag wins where it
    /// disagrees, and the disagreement is logged.
    /// </summary>
    Task<StagedArtifactInventoryItem?> TrySetStagedDispositionAsync(
        string storageKey,
        string expectedConcurrencyToken,
        StagedArtifactDisposition expectedDisposition,
        StagedArtifactDisposition disposition,
        CancellationToken cancellationToken) =>
        Task.FromResult<StagedArtifactInventoryItem?>(null);

    /// <summary>
    /// Deletes the staged artifact only while it still has
    /// <paramref name="expectedConcurrencyToken"/> and
    /// <paramref name="expectedDisposition"/>; false otherwise.
    /// </summary>
    Task<bool> DeleteStagedAsync(
        string storageKey,
        string expectedConcurrencyToken,
        StagedArtifactDisposition expectedDisposition,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);

    /// <summary>
    /// Marks a durably completed item's staged artifact Completed and deletes
    /// it. False when it is already gone or changed meanwhile, in which case
    /// the reconciliation sweep finishes it.
    /// </summary>
    Task<bool> TryCompleteStagedAsync(
        string storageKey,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);
}

public sealed class IntakeArtifactIntegrityException()
    : Exception("The retained intake artifact failed integrity validation.");

public interface IIntakeReceiptStore
{
    Task<IntakeReceipt?> FindBySourceIdentityAsync(
        IntakeSourceIdentity sourceIdentity,
        CancellationToken cancellationToken);

    Task<IntakeReceipt> StoreAsync(IntakeReceiptDraft draft, CancellationToken cancellationToken);

    Task<IntakeReceipt> ReplaceEvaluationAsync(
        IntakeReceiptDraft draft,
        CancellationToken cancellationToken);
}

public interface IIntakeReceiptQueries
{
    Task<IntakeReceipt?> FindBySourceIdentityAsync(
        IntakeSourceIdentity sourceIdentity,
        CancellationToken cancellationToken) =>
        Task.FromResult<IntakeReceipt?>(null);

    /// <summary>
    /// One keyset page of received items, newest first: strictly after
    /// <paramref name="after"/> in (ReceivedAtUtc DESC, Id DESC) order, or from
    /// the newest row when it is null.
    ///
    /// Offset paging cannot be made stable for a caller that pages over time. A
    /// receipt arriving while a connector reads page after page shifts every
    /// later row by one, so a row is silently skipped; a receipt resolved out of
    /// the filter shifts them back and a row is delivered twice. The sort key
    /// plus the id names an exact row instead of a position in a list that
    /// moves.
    /// </summary>
    Task<KeysetPage<IntakeReceiptSummary>> ListByCursorAsync(
        IntakeDecision? decision,
        KeysetPosition? after,
        int limit,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "This intake receipt query does not support keyset continuation.");

    Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// The receipts for <paramref name="ids"/>, each once, in the order the
    /// ids first appear. An id with no receipt is left out. A store that can
    /// read them together overrides this; the default reads them one by one.
    /// </summary>
    async Task<IReadOnlyList<IntakeReceipt>> GetManyAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken)
    {
        var receipts = new List<IntakeReceipt>();
        foreach (var id in ids.Distinct())
        {
            if (await GetAsync(id, cancellationToken) is { } receipt)
            {
                receipts.Add(receipt);
            }
        }

        return receipts;
    }

    /// <summary>
    /// One retained asset of a receipt (the original report at standalone
    /// Audit acceptance reads it), or null when the receipt has no such asset.
    /// </summary>
    Task<IntakeAssetRecord?> GetAssetAsync(
        Guid receiptId,
        Guid assetId,
        CancellationToken cancellationToken) =>
        Task.FromResult<IntakeAssetRecord?>(null);
}

public sealed record GetIntakeQuery(Guid ReceiptId, ActionActor Actor);

public interface IGetIntake
{
    Task<IntakeReceipt?> ExecuteAsync(
        GetIntakeQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Several receipts for one actor, in the order the ids first appear;
    /// an id with no receipt is left out. <see cref="GetIntake"/> reads them
    /// together; the default asks for each one in turn.
    /// </summary>
    async Task<IReadOnlyList<IntakeReceipt>> ExecuteManyAsync(
        IReadOnlyCollection<Guid> receiptIds,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        var receipts = new List<IntakeReceipt>();
        foreach (var receiptId in receiptIds.Distinct())
        {
            if (await ExecuteAsync(new GetIntakeQuery(receiptId, actor), cancellationToken) is { } receipt)
            {
                receipts.Add(receipt);
            }
        }

        return receipts;
    }
}

public sealed record DownloadIntakeSourceQuery(Guid ReceiptId, ActionActor Actor);

/// <param name="ContentType">
/// The stored source media type. Presentation is each endpoint's decision:
/// the Source download forces an octet-stream attachment regardless, and the
/// image view serves only a true image type inline.
/// </param>
public sealed record IntakeSourceDownload(
    ReadOnlyMemory<byte> Content,
    string FileName,
    string ContentType,
    long ContentLength,
    string Sha256);

public interface IDownloadIntakeSource
{
    Task<IntakeSourceDownload?> ExecuteAsync(
        DownloadIntakeSourceQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Serves the source of a receipt <see cref="GetIntakeSourceMetadata"/>
    /// has already read and authorised, under the same right and checks,
    /// without reading the receipt graph again.
    /// </summary>
    Task<IntakeSourceDownload> ExecuteAsync(
        AuthorizedIntakeSource authorized,
        ActionActor actor,
        CancellationToken cancellationToken = default);
}

public enum IntakeResolutionKind
{
    CorrectDraft
}

public sealed record ResolveIntakeRequest(
    Guid ReceiptId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    IntakeResolutionKind Kind,
    InstructionDraft? CorrectedDraft);

public sealed record ReevaluateIntakeRequest(
    Guid ReceiptId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason);

public sealed record AcceptIntakeRequest(
    Guid ReceiptId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    CaseType CaseType,
    string PrincipalCode,
    CaseCompleteness Completeness,
    Guid? StandaloneAuditEvidenceId = null,
    DateOnly? AcceptedInspectionDeadline = null,
    Guid? AllocationAttemptId = null,
    DateTimeOffset? AllocationCompletedAtUtc = null);

/// <summary>
/// A staff link of one receipt to a Case. <paramref name="SettleUnidentified"/>
/// is true unless the caller links a submission group's members one by one:
/// when false, the link commits and files as before but does not synchronise
/// any Unidentified item, and the caller settles it once for the whole group
/// (the group, not the member, owns the item). The Worker's replay and the
/// sweep remain the backstop.
/// </summary>
public sealed record LinkIntakeRequest(
    Guid ReceiptId,
    Guid CaseId,
    long ExpectedIntakeVersion,
    long ExpectedCaseVersion,
    string EditLeaseToken,
    ActionActor Actor,
    string OperationKey,
    string? Reason,
    bool SettleUnidentified = true);

public sealed record ReverseIntakeLinkRequest(
    Guid ReceiptId,
    Guid CaseId,
    long ExpectedIntakeVersion,
    long ExpectedCaseVersion,
    string EditLeaseToken,
    ActionActor Actor,
    string OperationKey,
    string Reason);

/// <summary>
/// The pipeline's automatic Image-intake association: a system-worker actor,
/// no staff edit lease, and the same replay-protected association write as
/// the manual link. The store must enforce Image-intake
/// case eligibility inside the transaction.
/// </summary>
public sealed record AutomaticIntakeLinkRequest(
    Guid ReceiptId,
    Guid CaseId,
    long ExpectedCaseVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    long? ExpectedStaffOriginAssociationVersion = null);

public interface IIntakeMutationStore
{
    Task<IntakeReceipt> ResolveAsync(
        ResolveIntakeRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    Task<IntakeReceipt> ScheduleReevaluationAsync(
        ReevaluateIntakeRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records a staff OCR retry and returns the receipt's last OCR operation to
    /// pending external work. Refuses with <see cref="IntakeOcrRetryRefusedException"/>
    /// when there is no attempt or the last one did not fail
    /// (<see cref="IntakeOcrRetryPolicy"/>).
    /// </summary>
    Task<IntakeReceipt> ScheduleOcrRetryAsync(
        RetryIntakeOcrRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    Task LinkAsync(
        LinkIntakeRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    Task ReverseLinkAsync(
        ReverseIntakeLinkRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the Case version the link recorded, so the next member of a
    /// group links against it instead of reading the Case again.
    /// </summary>
    Task<long> AutoLinkAsync(
        AutomaticIntakeLinkRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records the association a member of staff declared before uploading
    /// (Add evidence on a Case page) as that member of staff's decision. It
    /// writes only the receipt's own association and history rows, never the
    /// Case row, and takes no edit lease, like automatic association. Replays
    /// by operation key. A prior association of any kind wins
    /// (<see cref="DeclaredDestinationLinkOutcome.Superseded"/>); a missing or
    /// archived Case yields <see cref="DeclaredDestinationLinkOutcome.CaseUnavailable"/>.
    /// </summary>
    Task<DeclaredDestinationLinkOutcome> LinkDeclaredDestinationAsync(
        DeclaredDestinationLinkRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Declared upload destinations are not supported by this store.");
}

/// <param name="Decider">
/// Whose decision the declared destination is: the member of staff who chose
/// the Case before uploading, the member of staff who issued a photo
/// link for it, or the system worker that routed a standing photo link's
/// capture to the one eligible Case. The association is recorded in
/// that actor's name and kind.
/// </param>
public sealed record DeclaredDestinationLinkRequest(
    Guid ReceiptId,
    Guid CaseId,
    ActionActor Decider,
    string OperationKey,
    string Reason);

public enum DeclaredDestinationLinkOutcome
{
    Linked,
    AlreadyLinked,
    Superseded,
    CaseUnavailable
}

public sealed class IntakeOperationConflictException()
    : Exception("The intake operation key was already used for different command details.");

public sealed class IntakeVersionConflictException()
    : Exception("The intake or case changed after it was loaded.");

public sealed class IntakeDependencyUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public sealed class IntakeAssociationConflictException(string message) : Exception(message);

// The store's refusals of a staff action on a received file, one type each so
// a caller tells them apart without reading the message. Each message is the
// sentence the Logs page shows for it, so logs and page agree. They are
// InvalidOperationException so callers that already catch it still do.

public sealed class IntakeReceiptBecameCaseException()
    : InvalidOperationException("This file has already become a Case and can no longer be changed here.");

public sealed class IntakeUnidentifiedClosedException()
    : InvalidOperationException("This file's Unidentified item is closed and can no longer be changed here.");

public sealed class IntakeAlreadyEvaluatingException()
    : InvalidOperationException("This file is already being re-evaluated.");

public sealed class IntakeOcrRetryRefusedException()
    : InvalidOperationException("OCR can be retried only after a failed attempt.");

public sealed class IntakeNeverEvaluatedException()
    : InvalidOperationException("This file was never evaluated, so there is nothing to re-evaluate.");

/// <summary>
/// A staff or Automation act that would sort a Principal API submission, or
/// place it under another Principal, refused by <see cref="IntakeChannelPolicy"/>.
/// </summary>
public sealed class PrincipalSubmissionNotSortableException()
    : InvalidOperationException("A Principal API submission is accepted or rejected when it arrives.");

/// <summary>
/// A Principal API submission is accepted or rejected when it arrives, and the
/// key that sent it names its Principal.
/// So no staff or Automation act sorts one: creating its Case, correcting its
/// draft, linking or unlinking it, opening its Triage and registering its
/// images are refused, and nothing offers them. Automatic processing (the
/// system worker), re-evaluation and the reasoned allocation retry keep the
/// key's Principal and stay open to it. The one owner of the rule: each of
/// those acts asks here.
/// </summary>
public static class IntakeChannelPolicy
{
    /// <summary>Whether staff or Automation may sort material from this source.</summary>
    public static bool IsStaffSortable(IntakeSourceIdentity sourceIdentity)
    {
        ArgumentNullException.ThrowIfNull(sourceIdentity);
        return sourceIdentity.Channel != IntakeSourceChannel.PrincipalApi;
    }

    /// <summary>
    /// Refuses <paramref name="actor"/>'s act on material from this source
    /// unless it may be sorted by hand. The system worker's automatic
    /// processing is not sorting by hand and is never refused here.
    /// </summary>
    public static void RequireSortableBy(ActionActor actor, IntakeSourceIdentity sourceIdentity)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.Kind != ActorKind.SystemWorker && !IsStaffSortable(sourceIdentity))
        {
            throw new PrincipalSubmissionNotSortableException();
        }
    }
}

/// <summary>
/// The Principal API is create-only: a declared Principal instruction whose identity facts
/// match existing Case work is refused rather than allocated or associated. The
/// envelope is still durably received — the refusal happens in processing, so
/// the submission terminates under this one code and no Case, PO, association
/// or Case mutation is produced. Updating an existing Case through the API
/// awaits a separate authorised contract (operator decision 2026-09-02).
/// </summary>
public sealed class PrincipalExistingCaseMatchException()
    : Exception("The Principal submission matches existing Case work; the Principal API cannot update it.")
{
    public const string FailureCode = "principal_existing_case_match";
}

public interface IReevaluateIntake
{
    Task<IntakeReceipt> ExecuteAsync(
        ReevaluateIntakeRequest request,
        CancellationToken cancellationToken = default);
}

public interface IAcceptIntake
{
    Task<CaseAcceptanceOutcome> ExecuteAsync(
        AcceptIntakeRequest request,
        CancellationToken cancellationToken);
}

public interface ILinkIntake
{
    Task ExecuteAsync(
        LinkIntakeRequest request,
        CancellationToken cancellationToken = default);
}

public interface IReverseIntakeLink
{
    Task ExecuteAsync(
        ReverseIntakeLinkRequest request,
        CancellationToken cancellationToken = default);
}

public enum SourceCandidateDisposition { Usable, Missing, Ambiguous, Conflicting }
public sealed record SourceFieldCandidate(
    Guid Id, Guid ReceiptId, Guid? DocumentId, Guid? DocumentVersionId, Guid? IntakeAssetId, string Sha256,
    int Occurrence, string DocumentRole, string PartyRole, string ReferenceRole,
    string Field, string? RawValue, string? NormalizedValue, string? Unit, string? Currency,
    string SourceLabel, int? Page, string? Cell, string? FormField, string? Region,
    string ReaderVersion, string PolicyVersion, SourceCandidateDisposition Disposition);
