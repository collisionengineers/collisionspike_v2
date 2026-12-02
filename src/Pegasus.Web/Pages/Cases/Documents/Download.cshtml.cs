using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;

namespace Pegasus.Web.Pages.Cases.Documents;

/// <summary>
/// One authorised read of one Case document: the saved download, and the
/// preview a gallery tile or the viewer displays.
/// </summary>
/// <remarks>
/// The two are different reads, not one read with a different
/// header. A download is a custody act: it goes through
/// <see cref="IDownloadCaseDocument"/>, which records it, and it is never
/// cached. A preview is a page element: it resolves the occurrence through
/// <see cref="IReadCaseDocumentPreview"/> and reads the bytes through
/// <see cref="IReadLogicalDocumentVersion"/>, which verifies the same custody
/// hash and writes no history row, because sixty tiles are one page view and
/// not sixty downloads.
///
/// A version's content never changes, so a preview is cacheable by its
/// SHA-256 and answers <c>If-None-Match</c> with 304 rather than sending the
/// bytes again. That, and <c>size=thumb</c>, are what stopped a fresh
/// sixty-image Case from asking Box for sixty full photographs on every visit
/// — the load that produced the broken tiles this route now avoids: a
/// throttled or unavailable read is a 503 with <c>Retry-After</c>, which the
/// page retries, instead of a 404, which the browser draws as a broken image.
///
/// A Word document is never served inline itself. Its preview is a PDF
/// rendering of the stored version (<see cref="IRenderDocumentAsPdf"/>), a
/// view like any other preview; the saved download stays the Word document.
/// </remarks>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
public sealed partial class DownloadModel(
    IDownloadCaseDocument downloadCaseDocument,
    IReadCaseDocumentPreview readCaseDocumentPreview,
    IReadLogicalDocumentVersion readLogicalDocumentVersion,
    IReadCaseDocumentThumbnail readCaseDocumentThumbnail,
    IRenderDocumentAsPdf renderDocumentAsPdf,
    ICaseAssetPreparationQueries assetPreparations,
    ILogger<DownloadModel> logger) : StaffPageModel, Pegasus.Web.Presentation.IShellFreeGet
{
    /// <summary>
    /// How long a browser may keep one preview. The content of a document
    /// version is immutable, so the only bound is how long a cached copy of an
    /// authorised private response is acceptable at all.
    /// </summary>
    private const int PreviewCacheSeconds = 604_800;

    /// <summary>
    /// How long a caller waits before retrying a read Box refused for now.
    /// </summary>
    private const int TransientRetrySeconds = 5;

    /// <summary>
    /// What the viewer's script sends with a preview it fetches, so a refusal
    /// is an answer it can show rather than a file it did not ask to save.
    /// </summary>
    internal const string DocumentPreviewHeader = "X-Pegasus-Document-Preview";

    public async Task<IActionResult> OnGetAsync(
        Guid caseId,
        Guid occurrenceId,
        Guid versionId,
        CancellationToken cancellationToken,
        bool inline = false,
        string? size = null,
        string? prep = null,
        string? renderer = null)
    {
        if (caseId == Guid.Empty || occurrenceId == Guid.Empty || versionId == Guid.Empty)
        {
            return NotFound();
        }
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        return inline
            ? await PreviewAsync(caseId, occurrenceId, versionId, actor, size, prep, renderer, cancellationToken)
            : await SaveAsync(caseId, occurrenceId, versionId, actor, cancellationToken);
    }

    /// <summary>
    /// The audited download: the same read this route has always made, with a
    /// transient content-store failure now told apart from a missing file.
    /// </summary>
    private async Task<IActionResult> SaveAsync(
        Guid caseId,
        Guid occurrenceId,
        Guid versionId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        try
        {
            var download = await downloadCaseDocument.ExecuteAsync(
                new(
                    caseId,
                    occurrenceId,
                    versionId,
                    actor,
                    $"web-download:{Guid.NewGuid():N}"),
                cancellationToken);
            if (download is null)
            {
                return NotFound();
            }
            if (!TryValidateResponse(
                download.FileName,
                download.MediaType,
                download.ContentLength,
                download.Sha256,
                out var fileName,
                out var mediaType,
                out var sha256))
            {
                await download.DisposeAsync();
                LogUnsafeDocumentResponse(logger, caseId, occurrenceId, versionId);
                return NotFound();
            }

            Response.Headers.CacheControl = "private, no-store";
            Response.Headers.XContentTypeOptions = "nosniff";
            Response.Headers["X-Content-SHA256"] = sha256;
            Response.ContentLength = download.ContentLength;
            return File(download.Content, mediaType, fileName);
        }
        catch (RetainedVersionUnavailableException exception)
        {
            LogDocumentDownloadDenied(logger, caseId, occurrenceId, versionId, exception);
            return RetainedVersionUnavailable(Request, Response, exception);
        }
        catch (Exception exception) when (IsMissing(exception))
        {
            LogDocumentDownloadDenied(logger, caseId, occurrenceId, versionId, exception);
            return NotFound();
        }
        catch (Exception exception) when (IsTransient(exception))
        {
            LogTransientDocumentRead(logger, caseId, occurrenceId, versionId, exception);
            return TransientlyUnavailable();
        }
    }

    /// <summary>
    /// The preview: no history row, cacheable by content hash, and answered
    /// with the derived thumbnail when <c>size=thumb</c> asks for one.
    /// </summary>
    private async Task<IActionResult> PreviewAsync(
        Guid caseId,
        Guid occurrenceId,
        Guid versionId,
        ActionActor actor,
        string? size,
        string? prep,
        string? renderer,
        CancellationToken cancellationToken)
    {
        using var previewActivity = DocumentReadTelemetry.Start("document.preview");
        CaseDocumentPreview? preview;
        try
        {
            preview = await readCaseDocumentPreview.ExecuteAsync(
                new(caseId, occurrenceId, versionId, actor), cancellationToken);
        }
        catch (Exception exception) when (IsMissing(exception))
        {
            LogDocumentDownloadDenied(logger, caseId, occurrenceId, versionId, exception);
            return NotFound();
        }
        if (preview is null)
        {
            return NotFound();
        }
        if (!TryValidateResponse(
            preview.FileName,
            preview.MediaType,
            preview.ContentLength,
            preview.Sha256,
            out var fileName,
            out var mediaType,
            out var sha256))
        {
            LogUnsafeDocumentResponse(logger, caseId, occurrenceId, versionId);
            return NotFound();
        }
        var kind = CaseDocumentPreviews.KindOf(mediaType, fileName);
        if (kind == CaseDocumentPreviewKind.None)
        {
            // Never displayed from this origin, so an inline request for it is
            // the saved download it always was — audit row included.
            return await SaveAsync(caseId, occurrenceId, versionId, actor, cancellationToken);
        }
        if (preview.CustodyStatus != DocumentCustodyStatus.Confirmed)
        {
            // A Case opened while custody is still in flight. The
            // file exists and is arriving, which is a wait, not a 404 — the
            // gallery draws it as a placeholder and comes back for it.
            return preview.CustodyStatus == DocumentCustodyStatus.Pending
                ? TransientlyUnavailable()
                : NotFound();
        }
        if (kind == CaseDocumentPreviewKind.WordAsPdf)
        {
            return await PdfRenditionAsync(
                preview with { Sha256 = sha256 }, fileName, actor, renderer, cancellationToken);
        }
        // A PDF stored as application/octet-stream is drawn as the PDF
        // it is named as; the saved download keeps the stored media type.
        mediaType = CaseDocumentPreviews.ShownMediaType(mediaType, fileName);

        var wantsThumbnail = string.Equals(
                size, CaseDocumentThumbnails.ThumbSizeToken, StringComparison.OrdinalIgnoreCase)
            && CaseDocumentThumbnails.IsThumbnailable(mediaType);
        // v26 crop and tag: a tile shows the occurrence's prepared region
        // (rotation, then the crop of the rotated source); the full preview
        // and the download stay the original. The variant names the region,
        // so an edited crop is a new representation rather than a stale hit.
        var variant = DocumentThumbnailCacheVariant.Plain;
        var thumbnailAddressIsCurrent = !wantsThumbnail;
        if (wantsThumbnail)
        {
            // Model binding maps both a missing key and ?prep= to null.
            // An omitted version supports uncached reads; an empty supplied
            // version is malformed and must stop before reading content.
            var preparationWasSupplied = Request.Query.ContainsKey("prep");
            if (preparationWasSupplied && string.IsNullOrEmpty(prep))
            {
                return InvalidThumbnailPreparation();
            }
            if (!TryParsePreparationVersion(prep, out var requestedPreparationVersion))
            {
                return InvalidThumbnailPreparation();
            }

            CaseAssetPreparation? preparation;
            using (DocumentReadTelemetry.Start("document.preparation.lookup"))
            {
                preparation = await assetPreparations.GetForOccurrenceAsync(
                    caseId, occurrenceId, cancellationToken);
            }
            if (preparation is not null)
            {
                variant = new(preparation.Rotation, preparation.Crop);
            }
            var currentPreparationVersion = preparation?.PreparationVersion ?? 0;
            // A thumbnail URL is cacheable only when it explicitly names the
            // snapshot and renderer it rendered. In particular, a hand-written
            // or retained old URL without prep= or the current renderer must
            // not become the cacheable version-zero representation merely
            // because no preparation exists yet.
            thumbnailAddressIsCurrent = preparationWasSupplied
                && requestedPreparationVersion == currentPreparationVersion
                && string.Equals(
                    renderer,
                    CaseDocumentThumbnails.RendererIdentity,
                    StringComparison.Ordinal);
        }
        if (thumbnailAddressIsCurrent
            && HoldsRepresentation(Request, wantsThumbnail ? ThumbnailETag(sha256, variant) : ContentETag(sha256)))
        {
            // The bytes are already held. Restate the caching terms, because a
            // 304 refreshes them, and send nothing else.
            SetPreviewCaching(
                wantsThumbnail ? ThumbnailETag(sha256, variant) : ContentETag(sha256), cacheable: true);
            return StatusCode(StatusCodes.Status304NotModified);
        }

        try
        {
            var thumbnailUnavailable = false;
            if (wantsThumbnail)
            {
                CaseDocumentThumbnail? thumbnail;
                using (DocumentReadTelemetry.Start("document.thumbnail.open"))
                {
                    thumbnail = await readCaseDocumentThumbnail.OpenAsync(
                        new(
                            actor,
                            caseId,
                            preview.DocumentId,
                            versionId,
                            sha256,
                            preview.ContentLength,
                            mediaType,
                            variant.Rotation,
                            variant.Crop),
                        cancellationToken);
                }
                if (thumbnail is not null)
                {
                    // The rendering is derived, so the custody hash of the
                    // source is not the hash of these bytes and is not claimed
                    // as one; the ETag says which source and region it was
                    // derived from.
                    SetPreviewCaching(
                        ThumbnailETag(sha256, variant), cacheable: thumbnailAddressIsCurrent);
                    Response.ContentLength = thumbnail.ContentLength;
                    SetInlineDisposition(fileName);
                    return File(thumbnail.Content, thumbnail.MediaType);
                }
                // No rendering could be produced. The full image is the answer
                // for this one request only, and is not cached: a rendering
                // failure can be transient — the renderer was busy, the source
                // read did not complete — and a cached full image on a tile's
                // thumbnail URL would keep serving those bytes for a week
                // after the rendering started working again.
                thumbnailUnavailable = true;
            }

            LogicalDocumentContent content;
            using (DocumentReadTelemetry.Start("document.original.open"))
            {
                content = await readLogicalDocumentVersion.OpenAsync(
                    new(
                        Actor: actor,
                        DocumentId: preview.DocumentId,
                        VersionId: versionId,
                        IntakeAssetId: null,
                        CaseId: caseId,
                        IntakeReceiptId: null,
                        ExpectedSha256: sha256,
                        ExpectedContentLength: preview.ContentLength,
                        // A seek in a video costs its slice.
                        Seekable: VideoSnapshotPolicy.IsSupportedVideoMediaType(mediaType)),
                    cancellationToken);
            }
            SetPreviewCaching(
                ContentETag(sha256),
                IsCacheablePreview(mediaType)
                && !thumbnailUnavailable
                && thumbnailAddressIsCurrent);
            Response.Headers["X-Content-SHA256"] = sha256;
            SetInlineDisposition(fileName);
            if (VideoSnapshotPolicy.IsSupportedVideoMediaType(mediaType) && content.Content.CanSeek)
            {
                var videoResult = File(content.Content, mediaType);
                videoResult.EntityTag = new EntityTagHeaderValue(ContentETag(sha256));
                videoResult.EnableRangeProcessing = true;
                return videoResult;
            }

            Response.ContentLength = content.ContentLength;
            return File(content.Content, mediaType);
        }
        catch (RetainedVersionUnavailableException exception)
        {
            LogDocumentDownloadDenied(logger, caseId, occurrenceId, versionId, exception);
            return RetainedVersionUnavailable(Request, Response, exception);
        }
        catch (Exception exception) when (IsMissing(exception))
        {
            LogDocumentDownloadDenied(logger, caseId, occurrenceId, versionId, exception);
            return NotFound();
        }
        catch (Exception exception) when (IsTransient(exception))
        {
            LogTransientDocumentRead(logger, caseId, occurrenceId, versionId, exception);
            return TransientlyUnavailable();
        }
    }

    /// <summary>
    /// The viewer's PDF rendering of a Word document. It is derived, so the
    /// custody hash of the source is not claimed for these bytes; the ETag
    /// says which source and which rendering. Like a thumbnail, it is kept by
    /// the browser only when the address names the current rendering.
    /// </summary>
    private async Task<IActionResult> PdfRenditionAsync(
        CaseDocumentPreview preview,
        string fileName,
        ActionActor actor,
        string? renderer,
        CancellationToken cancellationToken)
    {
        var etag = $"\"{preview.Sha256}-{CaseDocumentPreviews.RenditionVariant}\"";
        var addressIsCurrent = string.Equals(
            renderer, CaseDocumentPreviews.RenditionIdentity, StringComparison.Ordinal);
        if (addressIsCurrent && HoldsRepresentation(Request, etag))
        {
            SetPreviewCaching(etag, cacheable: true);
            return StatusCode(StatusCodes.Status304NotModified);
        }

        try
        {
            byte[]? rendering;
            using (DocumentReadTelemetry.Start("document.rendition.open"))
            {
                rendering = await renderDocumentAsPdf.RenderAsync(actor, preview, cancellationToken);
            }
            if (rendering is null)
            {
                if (!Request.Headers.ContainsKey(DocumentPreviewHeader))
                {
                    // A plain link, with no script to show a refusal: it gives
                    // the file, as it did before there was a rendering.
                    return await SaveAsync(
                        preview.CaseId, preview.OccurrenceId, preview.VersionId, actor, cancellationToken);
                }
                Response.Headers.CacheControl = "private, no-store";
                var refusal = new ObjectResult(new ProblemDetails
                {
                    Status = StatusCodes.Status422UnprocessableEntity,
                })
                {
                    StatusCode = StatusCodes.Status422UnprocessableEntity,
                };
                refusal.ContentTypes.Add("application/problem+json");
                return refusal;
            }

            SetPreviewCaching(etag, cacheable: addressIsCurrent);
            Response.ContentLength = rendering.LongLength;
            // Named as what these bytes are, so a copy saved from the browser's
            // own viewer opens; the Word document is the saved download.
            SetInlineDisposition(Path.ChangeExtension(fileName, ".pdf"));
            return File(rendering, CaseDocumentPreviews.RenditionMediaType);
        }
        catch (Exception exception) when (IsMissing(exception))
        {
            LogDocumentDownloadDenied(
                logger, preview.CaseId, preview.OccurrenceId, preview.VersionId, exception);
            return NotFound();
        }
        catch (Exception exception) when (IsTransient(exception))
        {
            LogTransientDocumentRead(
                logger, preview.CaseId, preview.OccurrenceId, preview.VersionId, exception);
            return TransientlyUnavailable();
        }
    }

    /// <summary>
    /// The same authorised read, dispositioned for a preview rather
    /// than a save. Naming the file to <c>File(...)</c> is what forces
    /// <c>attachment</c>, so the inline branch sets the header itself and
    /// passes no name — the idiom the retained-asset routes use.
    /// </summary>
    private void SetInlineDisposition(string fileName)
    {
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentDisposition =
            new ContentDispositionHeaderValue("inline") { FileName = fileName }.ToString();
    }

    private void SetPreviewCaching(string etag, bool cacheable)
    {
        Response.Headers.CacheControl = cacheable
            ? $"private, max-age={PreviewCacheSeconds}, immutable"
            : "private, no-store";
        if (cacheable)
        {
            Response.Headers.ETag = etag;
        }
    }

    /// <summary>
    /// The thumbnail URL carries the preparation version the page rendered.
    /// An omitted value remains a valid uncached read, while malformed values
    /// must not become a cacheable representation. The current renderer
    /// identity is checked with the same rule by <see cref="PreviewAsync"/>.
    /// </summary>
    private static bool TryParsePreparationVersion(string? value, out long preparationVersion)
    {
        if (value is null)
        {
            preparationVersion = 0;
            return true;
        }

        return long.TryParse(
            value,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out preparationVersion)
            && preparationVersion >= 0;
    }

    private BadRequestResult InvalidThumbnailPreparation()
    {
        Response.Headers.CacheControl = "private, no-store";
        return BadRequest();
    }

    /// <summary>
    /// Which previews a browser may keep: an image (a tile, and the viewer's
    /// own copy of it) and a PDF the viewer shows. The URL names the version
    /// and the ETag is its SHA-256, so a kept copy is never a stale one.
    /// </summary>
    private static bool IsCacheablePreview(string mediaType) =>
        MediaTypeHeaderValue.TryParse(mediaType, out var parsed)
        && (parsed.Type.Equals("image", StringComparison.OrdinalIgnoreCase)
            || parsed.MediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A strong validator, because the bytes are exactly what the hash names.
    /// </summary>
    private static string ContentETag(string sha256) => $"\"{sha256}\"";

    private static string ThumbnailETag(string sha256, DocumentThumbnailCacheVariant variant) =>
        $"\"{sha256}-{variant.Token}\"";

    /// <summary>
    /// Whether the caller already holds this representation. Each URL accepts
    /// only its own validator: a thumbnail request is answered 304 only for a
    /// thumbnail, because the full image the route falls back to when no
    /// rendering can be produced is served uncached for that one request and
    /// must not become the tile's permanent answer.
    /// </summary>
    internal static bool HoldsRepresentation(HttpRequest request, string expected)
    {
        foreach (var header in request.Headers.IfNoneMatch)
        {
            foreach (var candidate in (header ?? string.Empty).Split(','))
            {
                var value = candidate.Trim();
                if (value.StartsWith("W/", StringComparison.Ordinal))
                {
                    value = value[2..];
                }
                if (string.Equals(expected, value, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// The sentence saying Box no longer holds the version: the viewer's fetch
    /// reads it from a problem, and a plain link shows it as text.
    /// </summary>
    internal static IActionResult RetainedVersionUnavailable(
        HttpRequest request,
        HttpResponse response,
        RetainedVersionUnavailableException exception)
    {
        response.Headers.CacheControl = "private, no-store";
        if (!request.Headers.ContainsKey(DocumentPreviewHeader))
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status422UnprocessableEntity,
                Content = exception.Message,
                ContentType = "text/plain; charset=utf-8"
            };
        }
        var refusal = new ObjectResult(new ProblemDetails
        {
            Status = StatusCodes.Status422UnprocessableEntity,
            Detail = exception.Message,
        })
        {
            StatusCode = StatusCodes.Status422UnprocessableEntity,
        };
        refusal.ContentTypes.Add("application/problem+json");
        return refusal;
    }

    private StatusCodeResult TransientlyUnavailable()
    {
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.RetryAfter = TransientRetrySeconds.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        return StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>
    /// The file is not there, or this reader may not have it. A missing Box
    /// object arrives as <see cref="FileNotFoundException"/>, which is an
    /// <see cref="IOException"/>, so it is classified before the transient
    /// rule below claims it.
    /// </summary>
    internal static bool IsMissing(Exception exception) =>
        exception is ArgumentException
            or InvalidOperationException
            or InvalidDataException
            or UnauthorizedAccessException
            or FileNotFoundException
            or DirectoryNotFoundException;

    /// <summary>
    /// Box or the cache said "later": the rate limit, a provider failure, or a
    /// read that did not complete.
    /// </summary>
    internal static bool IsTransient(Exception exception) =>
        exception is IOException or TimeoutException
        || exception is HttpRequestException http
            && (http.StatusCode == System.Net.HttpStatusCode.TooManyRequests
                || (int?)http.StatusCode >= 500)
        || exception is Azure.RequestFailedException { Status: 429 or >= 500 };

    private static bool TryValidateResponse(
        string candidateFileName,
        string candidateMediaType,
        long contentLength,
        string candidateSha256,
        out string fileName,
        out string mediaType,
        out string sha256)
    {
        fileName = Path.GetFileName(candidateFileName);
        mediaType = candidateMediaType;
        sha256 = candidateSha256.ToLowerInvariant();
        return IsSafeFileName(candidateFileName, fileName)
            && MediaTypeHeaderValue.TryParse(mediaType, out _)
            && contentLength >= 0
            && sha256.Length == 64
            && sha256.All(char.IsAsciiHexDigit);
    }

    private static bool IsSafeFileName(string original, string fileName) =>
        !string.IsNullOrWhiteSpace(fileName)
        && fileName.Length <= 255
        && fileName is not "." and not ".."
        && string.Equals(fileName, original, StringComparison.Ordinal)
        && !fileName.Contains('/', StringComparison.Ordinal)
        && !fileName.Contains('\\', StringComparison.Ordinal)
        && !fileName.Any(char.IsControl);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Case document download was denied for case {CaseId}, occurrence {OccurrenceId}, version {VersionId}.")]
    private static partial void LogDocumentDownloadDenied(
        ILogger logger,
        Guid caseId,
        Guid occurrenceId,
        Guid versionId,
        Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Case document content was temporarily unavailable for case {CaseId}, occurrence {OccurrenceId}, version {VersionId}.")]
    private static partial void LogTransientDocumentRead(
        ILogger logger,
        Guid caseId,
        Guid occurrenceId,
        Guid versionId,
        Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Case document download returned unsafe metadata for case {CaseId}, occurrence {OccurrenceId}, version {VersionId}.")]
    private static partial void LogUnsafeDocumentResponse(
        ILogger logger,
        Guid caseId,
        Guid occurrenceId,
        Guid versionId);
}

/// <summary>
/// Which thumbnail representation a tile asks for: the plain gallery
/// rendering or the occurrence's prepared region. The token is the cache and
/// validator key both sides share (<see cref="CaseDocumentThumbnails.VariantToken"/>).
/// </summary>
public sealed record DocumentThumbnailCacheVariant(CaseAssetRotation Rotation, CaseAssetCrop? Crop)
{
    public static readonly DocumentThumbnailCacheVariant Plain = new(CaseAssetRotation.None, null);

    public string Token => CaseDocumentThumbnails.VariantToken(Rotation, Crop);
}
