using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Documents;

/// <summary>
/// An immutable document version or retained intake asset in its authorized context.
/// The reader resolves custody/cache addresses internally; callers never supply storage keys.
/// <paramref name="Seekable"/> asks for content read only in the ranges a
/// byte-range request seeks to, from a cache copy verified when it was
/// published (a video preview). A reader that cannot serve ranges
/// returns verified content as for any other read.
/// </summary>
public sealed record ReadLogicalDocumentVersionRequest(
    ActionActor Actor, Guid? DocumentId, Guid? VersionId, Guid? IntakeAssetId, Guid? CaseId,
    Guid? IntakeReceiptId, string ExpectedSha256, long ExpectedContentLength, bool Seekable = false);

public sealed record LogicalDocumentContent(
    Stream Content, Guid? DocumentId, Guid? VersionId, Guid? IntakeAssetId, string Sha256,
    long ContentLength, string FileName, string MediaType) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

public interface IReadLogicalDocumentVersion
{
    Task<LogicalDocumentContent> OpenAsync(
        ReadLogicalDocumentVersionRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// The lookups for several versions of one Case, made together; the bytes
    /// are still read one at a time. A caller that reads many versions of one
    /// Case in turn (a report's pinned images) asks once, then opens each handle
    /// when it needs that version, so it holds one source at a time and pays the
    /// lookups once instead of once for each version.
    /// </summary>
    /// <remarks>
    /// The default prepares nothing: each handle is the single read. A reader
    /// that can share its lookups overrides it. Either way a handle answers
    /// exactly as <see cref="OpenAsync"/> does for the same request, including
    /// how an unavailable version fails, and it fails when it is opened, not
    /// when it is prepared.
    /// </remarks>
    Task<IReadOnlyList<PreparedLogicalDocumentRead>> PrepareAsync(
        ActionActor actor,
        Guid caseId,
        IReadOnlyList<LogicalDocumentVersionRead> versions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(versions);
        return Task.FromResult<IReadOnlyList<PreparedLogicalDocumentRead>>(
            [.. versions.Select(version => new PreparedLogicalDocumentRead(
                token => OpenAsync(
                    new ReadLogicalDocumentVersionRequest(
                        actor,
                        version.DocumentId,
                        version.VersionId,
                        IntakeAssetId: null,
                        caseId,
                        IntakeReceiptId: null,
                        version.ExpectedSha256,
                        version.ExpectedContentLength),
                    token)))]);
    }
}

/// <summary>One document version of a Case to read, and the hash and length it must have.</summary>
public sealed record LogicalDocumentVersionRead(
    Guid DocumentId, Guid VersionId, string ExpectedSha256, long ExpectedContentLength);

/// <summary>
/// One version whose lookups are done. <see cref="OpenAsync"/> reads its bytes,
/// verified against the hash and length it was prepared with, and may be
/// called each time the bytes are needed.
/// </summary>
public sealed class PreparedLogicalDocumentRead
{
    private readonly Func<CancellationToken, Task<LogicalDocumentContent>> open;

    public PreparedLogicalDocumentRead(Func<CancellationToken, Task<LogicalDocumentContent>> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        this.open = open;
    }

    public Task<LogicalDocumentContent> OpenAsync(CancellationToken cancellationToken) =>
        open(cancellationToken);
}

public enum DocumentSemanticRole
{
    OriginalSource,
    Instruction,
    Image,
    Correspondence,
    EngineerReport,
    AuditReport,

    /// <summary>
    /// An estimate Collision Engineers produced: a Glass's session's XML
    /// export, calculation sheet and rejected export (operator, 22 October
    /// 2026), or one staff type so.
    /// </summary>
    CeEstimate,

    /// <summary>
    /// A repairer's or another provider's estimate: the estimate import's
    /// stored file, in any format, or one staff type so.
    /// </summary>
    ExternalEstimate,

    /// <summary>
    /// The repairer's invoice for the repair, typed by staff or the
    /// Automation Actor.
    /// </summary>
    RepairInvoice,

    /// <summary>
    /// A guide valuation report, or market research findings produced outside
    /// Pegasus, filed against the Case: evidence beside the valuation, never
    /// read as a value (operator, 22 October 2026).
    /// </summary>
    ValuationEvidence,
    Other
}

public enum DocumentSource
{
    Intake,
    StaffUpload,
    ExternalCorrespondence,
    Generated,
    Automation
}

public enum DocumentCustodyStatus
{
    Pending,
    Confirmed,
    Failed
}

/// <param name="IsRecognisedEstimate">
/// Whether the Worker, reading this version once after it was filed, found it
/// to be an estimate (<see cref="Pegasus.Core.Assessment.EstimateFormats"/>);
/// null until it has been read.
/// </param>
/// <param name="RecognisedEstimateProvider">
/// The format a recognised estimate was read in, as its parser names it
/// (<see cref="Pegasus.Core.Assessment.ParsedEstimate.ProviderName"/>, such as
/// <see cref="Pegasus.Core.Assessment.EstimateFormats.AudatexProvider"/>).
/// Null until it has been read, or when the version is not an estimate; empty
/// when the version was recognised before the format was kept and reading it
/// again could not determine it.
/// </param>
public sealed record DocumentVersion(
    Guid Id,
    Guid DocumentId,
    int Version,
    string FileName,
    string MediaType,
    long ContentLength,
    string Sha256,
    DocumentCustodyStatus CustodyStatus,
    DateTimeOffset CreatedAtUtc,
    string CreatedBy,
    bool IsCurrent,
    bool IsLogicallyRemoved,
    string? RemovalReason,
    bool? IsRecognisedEstimate = null,
    string? RecognisedEstimateProvider = null);

public sealed record DocumentOccurrence(
    Guid Id,
    Guid CaseId,
    Guid DocumentId,
    Guid VersionId,
    DocumentSemanticRole SemanticRole,
    DocumentSource Source,
    string SourceOccurrenceIdentity,
    DateTimeOffset RecordedAtUtc,
    IReadOnlyList<ImageTagAssignment> Tags,
    int Ordinal = 0);

public sealed record CaseDocument(
    Guid Id,
    Guid CaseId,
    IReadOnlyList<DocumentOccurrence> Occurrences,
    IReadOnlyList<DocumentVersion> Versions);

/// <summary>
/// A case file as the operator sees it: one occurrence and the single version it
/// names, once that version is the current one and has not been logically
/// removed. <see cref="CaseFiles.Live"/> narrows that to confirmed custody;
/// <see cref="CaseFiles.Current"/> keeps a version whose custody is still in
/// flight or has failed, so a surface can show the operator that it is there.
/// </summary>
public sealed record CaseFile(DocumentOccurrence Occurrence, DocumentVersion Version);

/// <summary>
/// The one owner of "which of a case's documents are live files".
/// </summary>
/// <remarks>
/// The rule — join an occurrence to the version it names, then require current,
/// not logically removed, custody confirmed — was written out separately in the
/// evidence gallery, the case export, the report projection and a custody guard
/// before this existed, and the Evidence tab was about to make a fifth copy. It
/// is the operator's own rule: "if they show here, they should be on box."
///
/// Giving it one owner is also what keeps the Evidence tab's count and its rows
/// agreeing. They disagreed while the count read the raw document list: removing
/// a file — the very action this surface offers — left the tab saying one and
/// the panel showing none.
/// </remarks>
public static class CaseFiles
{
    /// <summary>
    /// Every file the Case currently has, whatever its custody has reached:
    /// the occurrence joined to the current, not logically removed version it
    /// names. This is what an operator surface lists, because a file that is
    /// still being stored or whose storage failed is on the Case and the
    /// operator must see it rather than have the tab silently omit it. Each
    /// entry carries <see cref="DocumentVersion.CustodyStatus"/>, so the
    /// surface says which state it is in.
    /// </summary>
    public static IReadOnlyList<CaseFile> Current(IEnumerable<CaseDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        return
        [
            .. documents.SelectMany(document => document.Occurrences
                .Select(occurrence => new
                {
                    Occurrence = occurrence,
                    Version = document.Versions.FirstOrDefault(version =>
                        version.Id == occurrence.VersionId
                        && version.IsCurrent
                        && !version.IsLogicallyRemoved)
                }))
                .Where(entry => entry.Version is not null)
                .Select(entry => new CaseFile(entry.Occurrence, entry.Version!))
        ];
    }

    /// <summary>
    /// The subset whose bytes are durably held: what may be read, sent, or
    /// projected into a report. "If they show here, they should be on box."
    /// </summary>
    public static IReadOnlyList<CaseFile> Live(IEnumerable<CaseDocument> documents) =>
    [
        .. Current(documents)
            .Where(file => file.Version.CustodyStatus == DocumentCustodyStatus.Confirmed)
    ];
}

public sealed record AddCaseDocumentCommand(
    Guid CaseId,
    string FileName,
    string MediaType,
    ReadOnlyMemory<byte> Content,
    DocumentSemanticRole SemanticRole,
    DocumentSource Source,
    string SourceOccurrenceIdentity,
    ActionActor Actor,
    string OperationKey,
    long ExpectedCaseVersion,
    string EditLeaseToken);

public sealed record AddCaseDocumentResult(
    DocumentOccurrence Occurrence,
    DocumentVersion Version,
    bool IsReplay);

public sealed record DownloadCaseDocumentQuery(
    Guid CaseId,
    Guid OccurrenceId,
    Guid VersionId,
    ActionActor Actor,
    string OperationKey);

public sealed record GetCaseDocumentMetadataQuery(
    Guid CaseId,
    Guid OccurrenceId,
    Guid VersionId,
    ActionActor Actor);

public sealed record CaseDocumentMetadata(
    Guid CaseId,
    Guid OccurrenceId,
    Guid DocumentId,
    Guid VersionId,
    string FileName,
    string MediaType,
    long ContentLength,
    string Sha256);

public sealed class DocumentDownload(
    Stream content,
    string fileName,
    string mediaType,
    long contentLength,
    string sha256) : IAsyncDisposable
{
    public Stream Content { get; } = content ?? throw new ArgumentNullException(nameof(content));

    public string FileName { get; } = fileName;

    public string MediaType { get; } = mediaType;

    public long ContentLength { get; } = contentLength;

    public string Sha256 { get; } = sha256;

    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

public sealed record LogicallyRemoveDocumentCommand(
    Guid CaseId,
    Guid OccurrenceId,
    ActionActor Actor,
    string Reason,
    string OperationKey,
    long ExpectedCaseVersion,
    string EditLeaseToken);

public sealed record MarkAsOriginalReportCommand(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string EditLeaseToken,
    Guid DocumentOccurrenceId,
    Guid DocumentVersionId);

public sealed record OriginalReportRecorded(
    Guid CaseId,
    Guid DocumentOccurrenceId,
    string FileName,
    long CaseVersion,
    // The Inspection date the report's date replaced (yyyy-MM-dd); null when
    // it replaced none. A save prepared before the fill may still post it.
    string? ReplacedInspectionDate = null);

public interface IAddCaseDocument
{
    Task<AddCaseDocumentResult> ExecuteAsync(
        AddCaseDocumentCommand command,
        CancellationToken cancellationToken = default);
}

public interface IDownloadCaseDocument
{
    Task<DocumentDownload?> ExecuteAsync(
        DownloadCaseDocumentQuery query,
        CancellationToken cancellationToken = default);
}

public interface IGetCaseDocumentMetadata
{
    Task<CaseDocumentMetadata?> ExecuteAsync(
        GetCaseDocumentMetadataQuery query,
        CancellationToken cancellationToken = default);
}

public interface ILogicallyRemoveDocument
{
    Task ExecuteAsync(
        LogicallyRemoveDocumentCommand command,
        CancellationToken cancellationToken = default);
}

public interface IMarkAsOriginalReportStore
{
    /// <summary>
    /// Records the role and fills the Original report cells from
    /// <paramref name="reading"/> in the same transaction; a null reading
    /// still records the role.
    /// </summary>
    Task<OriginalReportRecorded> MarkAsOriginalReportAsync(
        MarkAsOriginalReportCommand command,
        OriginalReportReading? reading,
        CancellationToken cancellationToken = default);
}

/// <summary>A file an intake receipt filed on a Case, as the Case's document.</summary>
public sealed record FiledOriginalReportCandidate(
    Guid IntakeAssetId,
    Guid DocumentOccurrenceId,
    Guid DocumentVersionId);

/// <summary>A receipt's file to look for on the Case: its asset and the hash of its bytes.</summary>
public sealed record FiledOriginalReportLookup(Guid IntakeAssetId, string Sha256);

/// <summary>
/// Whether the Case is an open Audit awaiting its report, and which of the
/// asked-for files are filed on it. The two are told apart so a caller can
/// wait for a filing that has not happened yet rather than give up.
/// </summary>
public sealed record FiledOriginalReportCandidates(
    bool CaseAwaitsReport,
    IReadOnlyList<FiledOriginalReportCandidate> Filed);

public sealed record RecordRecognisedOriginalReport(
    Guid CaseId,
    Guid IntakeReceiptId,
    Guid DocumentOccurrenceId,
    Guid DocumentVersionId,
    ActionActor Actor,
    string OperationKey);

/// <summary>
/// The Case side of recognising a filed original report: which of a
/// receipt's files are on a Case that awaits its report, and the recording
/// of the one recognised, as the system, under the same rules as a staff Mark.
/// </summary>
public interface IRecogniseOriginalReportStore
{
    /// <summary>
    /// Which of <paramref name="assets"/> are filed on the Case as current,
    /// non-image documents, found by the hash of their bytes whichever route
    /// filed them, and whether the Case is an open Audit whose original report
    /// is missing at all.
    /// </summary>
    Task<FiledOriginalReportCandidates> FindAwaitingCandidatesAsync(
        Guid caseId,
        Guid receiptId,
        IReadOnlyCollection<FiledOriginalReportLookup> assets,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the role and fills the Original report cells from
    /// <paramref name="reading"/>. Null when the Case no longer awaits its
    /// report or the document changed; a live staff edit defers it with
    /// <see cref="Pegasus.Core.Intake.IntakeDependencyUnavailableException"/>.
    /// </summary>
    Task<OriginalReportRecorded?> RecordRecognisedAsync(
        RecordRecognisedOriginalReport command,
        OriginalReportReading reading,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Durable content storage for managed case document versions, keyed by the
/// immutable case and document-version identities. Implementations verify the
/// SHA-256 and length on both write and read, and treat a store of identical
/// content as a successful replay rather than a conflict.
/// </summary>
public interface IDocumentContentStore
{
    Task StoreAsync(
        Guid caseId,
        string caseReference,
        Guid versionId,
        ReadOnlyMemory<byte> content,
        string expectedSha256,
        CancellationToken cancellationToken);

    Task<Stream> OpenReadAsync(
        Guid caseId,
        string caseReference,
        Guid versionId,
        string expectedSha256,
        long expectedLength,
        CancellationToken cancellationToken);

    Task DeleteAsync(
        Guid caseId,
        string caseReference,
        Guid versionId,
        CancellationToken cancellationToken);

    async Task<DocumentContentWriteResult> StoreVersionAsync(
        ManagedDocumentContentAddress address,
        ReadOnlyMemory<byte> content,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        await StoreAsync(
            address.CaseId,
            address.CaseReference,
            address.VersionId,
            content,
            expectedSha256,
            cancellationToken);
        return new(DocumentContentWriteDisposition.Created, null);
    }

    /// <summary>
    /// Stores one managed version from a caller-owned stream. The stream has
    /// exactly <paramref name="contentLength"/> bytes and remains owned by the
    /// caller; an implementation verifies that length and
    /// <paramref name="expectedSha256"/> without retaining the document in
    /// process memory.
    /// </summary>
    Task<DocumentContentWriteResult> StoreVersionAsync(
        ManagedDocumentContentAddress address,
        Stream content,
        long contentLength,
        string expectedSha256,
        CancellationToken cancellationToken);

    Task<Stream> OpenReadVersionAsync(
        ManagedDocumentContentAddress address,
        string expectedSha256,
        long expectedLength,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        return OpenReadAsync(
            address.CaseId,
            address.CaseReference,
            address.VersionId,
            expectedSha256,
            expectedLength,
            cancellationToken);
    }

    /// <summary>
    /// The folder named <paramref name="name"/> inside a Case's folder, made
    /// when it is not there yet and found when it is; its identity is the
    /// root of every address filed in it. A store that keeps content by
    /// version and has no folders makes nothing and names the place.
    /// </summary>
    Task<string> EnsureCaseSubfolderAsync(
        string caseRootRemoteId,
        string name,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caseRootRemoteId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Task.FromResult($"{caseRootRemoteId}/{name}");
    }
}

/// <summary>
/// One version to read: the address plus the custody hash and length it must
/// verify against — the three arguments of a single managed read.
/// </summary>
public sealed record ManagedDocumentContentRead(
    ManagedDocumentContentAddress Address,
    string ExpectedSha256,
    long ExpectedLength);

/// <summary>
/// A managed version read through the document content cache first: a warm
/// version costs one cached-object read, and a cold one is read from Box once
/// and cached for the next time. The export and the report read their
/// photographs this way when the cache is composed, one image per call.
/// </summary>
public interface IReadCachedDocumentVersions
{
    /// <summary>
    /// The version's content, verified against its custody hash and length,
    /// exactly as <see cref="IDocumentContentStore.OpenReadVersionAsync"/>
    /// returns it. The bytes are held in memory, so this is for a caller that
    /// wants them — an archive entry — and not for one that streams a version
    /// straight to its destination under a size bound. That caller keeps
    /// <see cref="IDocumentContentStore.OpenReadVersionAsync"/>.
    /// </summary>
    Task<ReadOnlyMemory<byte>> ReadVersionAsync(
        ManagedDocumentContentRead read,
        CancellationToken cancellationToken);
}

/// <summary>
/// What one read-cache copy is kept under: a document version or a retained
/// intake asset, never both. The cache is keyed by the same identity a read
/// asks for, so a copy is found by the caller that filed it.
/// </summary>
public sealed record DocumentContentCacheKey(Guid? DocumentVersionId, Guid? IntakeAssetId)
{
    public static DocumentContentCacheKey ForVersion(Guid documentVersionId) =>
        new(documentVersionId, null);

    public static DocumentContentCacheKey ForIntakeAsset(Guid intakeAssetId) =>
        new(null, intakeAssetId);
}

/// <summary>
/// Writes the read-cache copy of content a caller holds and has just filed to
/// custody, so the first read of it is a cache hit instead of a Box read.
/// </summary>
/// <remarks>
/// The copy is an optimisation and never the record. A publish that fails, or
/// takes longer than five seconds, is logged and forgotten: it never throws
/// to the caller, so it can never fail the filing it follows, and it never
/// holds it for longer than that. Once one publish has failed or timed out, the
/// publisher's remaining publishes are skipped. The publisher is scoped: one
/// request, one queued work item, or one whole run of the Worker's
/// reconciliation timer, which can file up to 50 pending versions. So a store
/// that is down costs that scope one wait and not one for each file. The next
/// read of a file that was not published then misses and publishes as it
/// always did.
///
/// A caller publishes only after custody has confirmed the file and its own
/// transaction has committed, because the cache row refers to the version or
/// asset row. Each call uses its own database context, so several may run at
/// the same time.
/// </remarks>
public interface IDocumentContentCachePublisher
{
    /// <summary>
    /// Publishes <paramref name="content"/>, which must be a readable, seekable
    /// stream of exactly <paramref name="contentLength"/> bytes whose SHA-256 is
    /// <paramref name="sha256"/>. The publisher checks both itself and refuses
    /// to publish bytes that differ. The stream stays the caller's.
    /// </summary>
    Task PublishAsync(
        DocumentContentCacheKey key,
        Stream content,
        string sha256,
        long contentLength,
        CancellationToken cancellationToken);

    /// <summary>
    /// Publishes the copy of an artifact intake retained under
    /// <paramref name="storageKey"/>, for a caller that filed the file without
    /// holding its bytes: a custody adapter read them from the retained copy and
    /// the version they belong to was only recorded afterwards. The publisher
    /// reads the retained copy itself and checks it exactly as
    /// <see cref="PublishAsync(DocumentContentCacheKey, Stream, string, long, CancellationToken)"/>
    /// does. Box is not read.
    /// </summary>
    Task PublishRetainedIntakeCopyAsync(
        DocumentContentCacheKey key,
        string storageKey,
        string sha256,
        long contentLength,
        CancellationToken cancellationToken);
}

public static class DocumentContentCachePublisherExtensions
{
    /// <summary>Publishes bytes a caller holds in memory.</summary>
    public static async Task PublishAsync(
        this IDocumentContentCachePublisher publisher,
        DocumentContentCacheKey key,
        ReadOnlyMemory<byte> content,
        string sha256,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publisher);
        await using var stream = StreamOf(content);
        await publisher.PublishAsync(key, stream, sha256, content.Length, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// A read-only stream over bytes held in memory. It shares the array when the
    /// memory is one, so the bytes are not copied.
    /// </summary>
    public static MemoryStream StreamOf(ReadOnlyMemory<byte> content) =>
        System.Runtime.InteropServices.MemoryMarshal.TryGetArray(content, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(content.ToArray(), writable: false);

    /// <summary>
    /// The bytes as an array for an API that takes only <c>byte[]</c>. It is the
    /// backing array itself when the memory is exactly one, so nothing is
    /// copied; a slice of a larger buffer is copied out. The caller must not
    /// write to the result.
    /// </summary>
    public static byte[] ArrayOf(ReadOnlyMemory<byte> content) =>
        System.Runtime.InteropServices.MemoryMarshal.TryGetArray(content, out var segment)
            && segment is { Array: { } array, Offset: 0 }
            && segment.Count == array.Length
                ? array
                : content.ToArray();
}

/// <param name="BoxFileId">The Box file this version is filed as; set once it is filed.</param>
/// <param name="BoxVersionId">The Box version this version is filed as; set once it is filed.</param>
/// <param name="SeriesBoxFileId">
/// For a version not yet filed: the Box file of the earlier document it
/// replaces. The version goes into Box as that file's next version, keeping
/// its name; null files it as a file of its own.
/// </param>
public sealed record ManagedDocumentContentAddress(
    Guid CaseId,
    string CaseReference,
    string? CaseRootRemoteId,
    Guid OccurrenceId,
    int OccurrenceOrdinal,
    Guid DocumentId,
    Guid VersionId,
    int Version,
    string FileName,
    string MediaType,
    string? BoxFileId = null,
    string? BoxVersionId = null,
    string? SeriesBoxFileId = null);

public enum DocumentContentWriteDisposition
{
    Created,
    Replay,

    /// <summary>
    /// The store could not file the bytes now and created nothing, so the
    /// result carries no identities; the version stays pending for
    /// reconciliation. Box answers it when the series file took another
    /// version during the upload twice over.
    /// </summary>
    Deferred
}

public sealed record DocumentContentWriteResult(
    DocumentContentWriteDisposition Disposition,
    string? RemoteId,
    string? BoxVersionId = null);
