using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Documents;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The one authorised document route, in its two capacities.
///
/// A preview is a page element: it is cacheable by the content hash it names,
/// answers a held copy with 304, offers a derived rendering at
/// <c>size=thumb</c>, and never reaches <see cref="IDownloadCaseDocument"/> —
/// which is where the custody <c>ActionHistory</c> row is written, so not
/// reaching it is what "no history row for a preview" means here. A save is a
/// custody act: it goes through that port, is never cached, and arrives as an
/// attachment.
///
/// A read Box refused for now is a 503 with <c>Retry-After</c> rather than the
/// 404 the browser drew as a broken image.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseDocumentDownloadWebTests
{
    private static readonly Guid CaseId = Guid.Parse("6a3c1f52-9a20-4c11-9a2f-4a21c9d18c01");
    private static readonly Guid OccurrenceId = Guid.Parse("6a3c1f52-9a20-4c11-9a2f-4a21c9d18c02");
    private static readonly Guid DocumentId = Guid.Parse("6a3c1f52-9a20-4c11-9a2f-4a21c9d18c03");
    private static readonly Guid VersionId = Guid.Parse("6a3c1f52-9a20-4c11-9a2f-4a21c9d18c04");
    private const string Sha256 = "1b2c3d4e5f60718293a4b5c6d7e8f9001122334455667788990011223344556f";

    /// <summary>
    /// The plain thumbnail's validator: the source and current renderer
    /// variant, so a changed renderer or prepared region is a different
    /// representation from the gallery rendering.
    /// </summary>
    private static readonly string ThumbnailValidator =
        $"\"{Sha256}-{CaseDocumentThumbnails.VariantToken(CaseAssetRotation.None, null)}\"";
    private const string FileName = "evidence.jpg";
    private const string MediaType = "image/jpeg";

    private static readonly byte[] FullContent = Encoding.UTF8.GetBytes("the full photograph");
    private static readonly byte[] ThumbnailContent = Encoding.UTF8.GetBytes("the rendering");

    private const string DocxMediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private const string WordFileName = "letter.docx";
    private const string DocumentPreviewHeader = "X-Pegasus-Document-Preview";
    private static readonly byte[] RenderingContent = Encoding.UTF8.GetBytes("%PDF-1.7 the PDF rendering");

    /// <summary>
    /// A Word document's PDF rendering is validated as the source and the
    /// rendering it was made by, never as the source's own hash.
    /// </summary>
    private static readonly string RenditionValidator = $"\"{Sha256}-{CaseDocumentPreviews.RenditionVariant}\"";

    [Fact]
    public async Task AnInlinePreviewIsCacheableByContentHashAndIsNotAnAuditedDownload()
    {
        var ports = new DocumentPorts();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(PreviewRoute());
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(FullContent, body);
        Assert.Equal(MediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("inline", response.Content.Headers.ContentDisposition!.DispositionType);
        var caching = response.Headers.CacheControl!;
        Assert.True(caching.Private);
        Assert.Equal(TimeSpan.FromDays(7), caching.MaxAge);
        Assert.Contains(caching.Extensions, directive => directive.Name == "immutable");
        Assert.Equal($"\"{Sha256}\"", response.Headers.ETag!.Tag);
        Assert.False(response.Headers.ETag.IsWeak);
        Assert.Equal(1, ports.LogicalReads);
        Assert.Equal(0, ports.AuditedDownloads);
    }

    /// <summary>
    /// A PDF the viewer shows is kept like an image: the URL names the
    /// version and the ETag is its SHA-256, so a kept copy is never stale.
    /// A PDF stored as <c>application/octet-stream</c>, as AX's mailed
    /// instructions arrive, is served as the PDF it is named as.
    /// </summary>
    [Theory]
    [InlineData("application/pdf")]
    [InlineData("application/octet-stream")]
    public async Task APdfPreviewIsCacheableByContentHash(string storedMediaType)
    {
        var ports = new DocumentPorts { PreviewMediaType = storedMediaType, PreviewFileName = "estimate.pdf" };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(PreviewRoute());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("inline", response.Content.Headers.ContentDisposition!.DispositionType);
        var caching = response.Headers.CacheControl!;
        Assert.True(caching.Private);
        Assert.Equal(TimeSpan.FromDays(7), caching.MaxAge);
        Assert.Contains(caching.Extensions, directive => directive.Name == "immutable");
        Assert.Equal($"\"{Sha256}\"", response.Headers.ETag!.Tag);
        Assert.Equal(1, ports.LogicalReads);
        Assert.Equal(0, ports.AuditedDownloads);
    }

    [Theory]
    [InlineData("video/mp4", "walkaround.mp4")]
    [InlineData("video/quicktime", "walkaround.mov")]
    public async Task AVideoPreviewAnswersByteRangeRequestsWithoutRecordingAnAuditedDownload(
        string videoMediaType,
        string videoFileName)
    {
        var ports = new DocumentPorts { PreviewMediaType = videoMediaType, PreviewFileName = videoFileName };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, PreviewRoute());
        request.Headers.Range = new RangeHeaderValue(0, 7);
        using var response = await client.SendAsync(request);
        var slice = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(FullContent[..8], slice);
        Assert.Equal(videoMediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("bytes", response.Headers.AcceptRanges);
        Assert.Equal(0, response.Content.Headers.ContentRange!.From);
        Assert.Equal(7, response.Content.Headers.ContentRange.To);
        Assert.Equal(FullContent.LongLength, response.Content.Headers.ContentRange.Length);
        Assert.Equal($"\"{Sha256}\"", response.Headers.ETag!.Tag);
        Assert.Equal(1, ports.LogicalReads);
        Assert.Equal(0, ports.AuditedDownloads);
    }

    [Fact]
    public async Task APreviewTheBrowserAlreadyHoldsIsAnsweredWithNotModified()
    {
        var ports = new DocumentPorts();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, PreviewRoute());
        request.Headers.TryAddWithoutValidation("If-None-Match", $"\"{Sha256}\"");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        Assert.Equal($"\"{Sha256}\"", response.Headers.ETag!.Tag);
        Assert.True(response.Headers.CacheControl!.Private);
        // Nothing was read: the point of the validator is that Box is not asked.
        Assert.Equal(0, ports.LogicalReads);
        Assert.Equal(0, ports.AuditedDownloads);
    }

    [Fact]
    public async Task TheThumbnailVariantServesTheDerivedRenderingUnderItsOwnValidator()
    {
        var ports = new DocumentPorts();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(PreviewRoute(thumbnail: true, prep: "0"));
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ThumbnailContent, body);
        Assert.Equal(
            CaseDocumentThumbnails.MediaType,
            response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(ThumbnailValidator, response.Headers.ETag!.Tag);
        Assert.Equal(TimeSpan.FromDays(7), response.Headers.CacheControl!.MaxAge);
        Assert.Equal(1, ports.ThumbnailReads);
        // The tile never asked for the full photograph, which is the whole
        // point of the variant.
        Assert.Equal(0, ports.LogicalReads);
        Assert.Equal(0, ports.AuditedDownloads);
    }

    /// <summary>
    /// The fallback answers the request and nothing more. A rendering failure
    /// can be transient, so the full image it sends instead is not cached and
    /// carries no validator: the next visit asks for the rendering again rather
    /// than a browser holding the full photograph on the tile's URL for a week.
    /// </summary>
    [Fact]
    public async Task AThumbnailThatCannotBeRenderedFallsBackToTheFullImageWithoutCachingIt()
    {
        var ports = new DocumentPorts { Thumbnail = null };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(PreviewRoute(thumbnail: true));
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(FullContent, body);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.CacheControl.MaxAge);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(1, ports.LogicalReads);
    }

    /// <summary>
    /// Each URL keeps its own representation. The full image's validator, which
    /// the viewer and the download hold, does not satisfy the tile's thumbnail
    /// request — that is what let one fallback pin the full image on the tile.
    /// </summary>
    [Fact]
    public async Task AThumbnailRequestIsNotSatisfiedByTheFullImageValidator()
    {
        var ports = new DocumentPorts();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, PreviewRoute(thumbnail: true, prep: "0"));
        request.Headers.TryAddWithoutValidation("If-None-Match", $"\"{Sha256}\"");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ThumbnailContent, body);
        Assert.Equal(ThumbnailValidator, response.Headers.ETag!.Tag);
        Assert.Equal(1, ports.ThumbnailReads);
    }

    [Fact]
    public async Task AThumbnailTheBrowserAlreadyHoldsIsAnsweredWithNotModified()
    {
        var ports = new DocumentPorts();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, PreviewRoute(thumbnail: true, prep: "0"));
        request.Headers.TryAddWithoutValidation("If-None-Match", ThumbnailValidator);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        Assert.Equal(ThumbnailValidator, response.Headers.ETag!.Tag);
        Assert.True(response.Headers.CacheControl!.Private);
        Assert.Equal(TimeSpan.FromDays(7), response.Headers.CacheControl.MaxAge);
        Assert.Equal(1, ports.PreparationReads);
        Assert.Equal(0, ports.ThumbnailReads);
        Assert.Equal(0, ports.LogicalReads);
    }

    [Fact]
    public async Task AThumbnailWithTheCurrentPreparationVersionIsCacheableUnderThePreparedVariant()
    {
        var crop = new CaseAssetCrop(0.1m, 0.2m, 0.7m, 0.6m);
        var ports = new DocumentPorts
        {
            Preparation = PreparationFor(7, CaseAssetRotation.Clockwise90, crop)
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(PreviewRoute(thumbnail: true, prep: "7"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            ThumbnailValidatorFor(CaseAssetRotation.Clockwise90, crop),
            response.Headers.ETag!.Tag);
        Assert.Equal(TimeSpan.FromDays(7), response.Headers.CacheControl!.MaxAge);
        Assert.Equal(1, ports.PreparationReads);
        var request = Assert.Single(ports.ThumbnailRequests);
        Assert.Equal(CaseAssetRotation.Clockwise90, request.Rotation);
        Assert.Equal(crop, request.Crop);
    }

    [Fact]
    public async Task AStaleThumbnailAddressServesTheCurrentRepresentationWithoutCachingOrNotModified()
    {
        var crop = new CaseAssetCrop(0.1m, 0.2m, 0.7m, 0.6m);
        var ports = new DocumentPorts
        {
            Preparation = PreparationFor(7, CaseAssetRotation.Clockwise90, crop)
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, PreviewRoute(thumbnail: true, prep: "6"));
        request.Headers.TryAddWithoutValidation(
            "If-None-Match",
            ThumbnailValidatorFor(CaseAssetRotation.Clockwise90, crop));
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(1, ports.ThumbnailReads);
        Assert.Equal(0, ports.LogicalReads);
        var thumbnailRequest = Assert.Single(ports.ThumbnailRequests);
        Assert.Equal(CaseAssetRotation.Clockwise90, thumbnailRequest.Rotation);
        Assert.Equal(crop, thumbnailRequest.Crop);
    }

    [Fact]
    public async Task AThumbnailWithoutTheCurrentPreparationVersionIsNotCacheable()
    {
        var ports = new DocumentPorts
        {
            Preparation = PreparationFor(1, CaseAssetRotation.Half, CaseAssetCrop.Full)
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(PreviewRoute(thumbnail: true, prep: "0"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(1, ports.ThumbnailReads);
    }

    [Fact]
    public async Task AThumbnailWithoutAPreparationAddressIsNeverCacheableOrNotModified()
    {
        var ports = new DocumentPorts();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, PreviewRoute(thumbnail: true));
        request.Headers.TryAddWithoutValidation("If-None-Match", ThumbnailValidator);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(1, ports.PreparationReads);
        Assert.Equal(1, ports.ThumbnailReads);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("r1")]
    public async Task MissingOrOldThumbnailRendererIdentitiesAreNeverCacheableOrNotModified(string? renderer)
    {
        var ports = new DocumentPorts();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            PreviewRoute(thumbnail: true, prep: "0", renderer: renderer));
        request.Headers.TryAddWithoutValidation("If-None-Match", ThumbnailValidator);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(1, ports.PreparationReads);
        Assert.Equal(1, ports.ThumbnailReads);
        Assert.Equal(0, ports.LogicalReads);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("not-a-version")]
    [InlineData("")]
    public async Task MalformedOrNegativeThumbnailPreparationValuesAreRejectedWithoutReadingContent(string prep)
    {
        var ports = new DocumentPorts();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(PreviewRoute(thumbnail: true, prep: prep));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(0, ports.PreparationReads);
        Assert.Equal(0, ports.ThumbnailReads);
        Assert.Equal(0, ports.LogicalReads);
    }

    [Fact]
    public async Task AThrottledContentReadIsRetriableRatherThanMissing()
    {
        var ports = new DocumentPorts
        {
            ReadFailure = new HttpRequestException(
                "Box version download returned 429.", null, HttpStatusCode.TooManyRequests)
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(PreviewRoute());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter!.Delta);
        Assert.Null(response.Headers.ETag);
    }

    [Fact]
    public async Task AVersionStillReachingCustodyIsRetriableRatherThanMissing()
    {
        var ports = new DocumentPorts { CustodyStatus = DocumentCustodyStatus.Pending };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(PreviewRoute());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter!.Delta);
        Assert.Equal(0, ports.LogicalReads);
    }

    [Fact]
    public async Task AnUnknownOccurrenceIsStillMissing()
    {
        var ports = new DocumentPorts { Preview = false };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(PreviewRoute());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task SavingADocumentStaysTheAuditedReadAndIsNeverCached()
    {
        var ports = new DocumentPorts();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(DownloadRoute());
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(FullContent, body);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(FileName, response.Content.Headers.ContentDisposition.FileName);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        // One audited read, which is the ActionHistory row.
        Assert.Equal(1, ports.AuditedDownloads);
        Assert.Equal(0, ports.LogicalReads);
    }

    /// <summary>
    /// A version Box no longer holds is refused with its sentence, on the saved
    /// download and the preview: text for a plain link, a problem for the
    /// viewer's fetch.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AVersionBoxNoLongerHoldsIsRefusedWithItsSentence(bool preview, bool viewerFetch)
    {
        var ports = new DocumentPorts { ReadFailure = new RetainedVersionUnavailableException(3) };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);
        using var request = new HttpRequestMessage(HttpMethod.Get, preview ? PreviewRoute() : DownloadRoute());
        if (viewerFetch)
        {
            request.Headers.Add("X-Pegasus-Document-Preview", "1");
        }

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(
            viewerFetch ? "application/problem+json" : "text/plain",
            response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Contains(
            "This generation can no longer be opened: Box no longer holds version 3 of this file.",
            await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AThrottledSaveIsRetriableRatherThanMissing()
    {
        var ports = new DocumentPorts
        {
            ReadFailure = new HttpRequestException(
                "Box version download returned 503.", null, HttpStatusCode.ServiceUnavailable)
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(DownloadRoute());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter!.Delta);
    }

    /// <summary>
    /// A Word document's View is a PDF rendering of its stored version, served
    /// inline under its own name with a .pdf extension. It is a view, so it
    /// never reaches the audited download, and the source hash is not claimed
    /// for the rendered bytes.
    /// </summary>
    [Theory]
    [InlineData("application/msword", "letter.doc", "letter.pdf")]
    [InlineData(DocxMediaType, "letter.docx", "letter.pdf")]
    [InlineData("application/octet-stream", "report.docx", "report.pdf")]
    public async Task AWordDocumentViewIsAPdfRenderingAndNotAnAuditedDownload(
        string mediaType,
        string fileName,
        string renderedFileName)
    {
        var ports = new DocumentPorts { PreviewMediaType = mediaType, PreviewFileName = fileName };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, WordViewRoute());
        request.Headers.TryAddWithoutValidation(DocumentPreviewHeader, "1");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RenderingContent, body);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("inline", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(renderedFileName, response.Content.Headers.ContentDisposition.FileName);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.False(response.Headers.Contains("X-Content-SHA256"));
        var caching = response.Headers.CacheControl!;
        Assert.True(caching.Private);
        Assert.Equal(TimeSpan.FromDays(7), caching.MaxAge);
        Assert.Contains(caching.Extensions, directive => directive.Name == "immutable");
        Assert.Equal(RenditionValidator, response.Headers.ETag!.Tag);
        var rendered = Assert.Single(ports.RenderedPreviews);
        Assert.Equal(VersionId, rendered.VersionId);
        Assert.Equal(DocumentId, rendered.DocumentId);
        Assert.Equal(Sha256, rendered.Sha256);
        Assert.Equal(0, ports.AuditedDownloads);
        Assert.Equal(0, ports.LogicalReads);
        Assert.Equal(0, ports.ThumbnailReads);
    }

    /// <summary>
    /// Without a script the View link is still a real link, and it shows the
    /// same rendering.
    /// </summary>
    [Fact]
    public async Task AWordDocumentViewFromAPlainLinkIsTheSameRendering()
    {
        var ports = new DocumentPorts { PreviewMediaType = DocxMediaType, PreviewFileName = WordFileName };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(WordViewRoute());
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RenderingContent, body);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("inline", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(1, ports.Renderings);
        Assert.Equal(0, ports.AuditedDownloads);
    }

    /// <summary>
    /// Like a thumbnail, a rendering is kept by the browser only when its
    /// address names the current rendering: an address without it, or naming
    /// an earlier one, is answered afresh and kept by nobody, even when the
    /// browser offers the current validator.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("p0")]
    public async Task AWordDocumentViewWithoutTheCurrentRenditionIsNeverCacheableOrNotModified(string? renderer)
    {
        var ports = new DocumentPorts { PreviewMediaType = DocxMediaType, PreviewFileName = WordFileName };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, WordViewRoute(renderer));
        request.Headers.TryAddWithoutValidation("If-None-Match", RenditionValidator);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RenderingContent, body);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.Private);
        Assert.True(response.Headers.CacheControl.NoStore);
        Assert.Null(response.Headers.CacheControl.MaxAge);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(1, ports.Renderings);
        Assert.Equal(0, ports.AuditedDownloads);
    }

    [Fact]
    public async Task AWordDocumentRenditionTheBrowserAlreadyHoldsIsAnsweredWithNotModifiedWithoutRendering()
    {
        var ports = new DocumentPorts { PreviewMediaType = DocxMediaType, PreviewFileName = WordFileName };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, WordViewRoute());
        request.Headers.TryAddWithoutValidation("If-None-Match", RenditionValidator);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        Assert.Equal(RenditionValidator, response.Headers.ETag!.Tag);
        Assert.True(response.Headers.CacheControl!.Private);
        Assert.Equal(TimeSpan.FromDays(7), response.Headers.CacheControl.MaxAge);
        // Nothing was rendered or read: the validator is the whole answer.
        Assert.Equal(0, ports.Renderings);
        Assert.Equal(0, ports.LogicalReads);
        Assert.Equal(0, ports.AuditedDownloads);
    }

    /// <summary>
    /// The source's own validator is not the rendering's: a browser holding
    /// the Word document's hash is sent the rendering.
    /// </summary>
    [Fact]
    public async Task AWordDocumentRenditionIsNotSatisfiedByTheSourceValidator()
    {
        var ports = new DocumentPorts { PreviewMediaType = DocxMediaType, PreviewFileName = WordFileName };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, WordViewRoute());
        request.Headers.TryAddWithoutValidation("If-None-Match", $"\"{Sha256}\"");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RenditionValidator, response.Headers.ETag!.Tag);
        Assert.Equal(1, ports.Renderings);
    }

    /// <summary>
    /// A rendering still being made, or a read Box refused for now, is a wait
    /// the viewer retries, never a missing file and never a download.
    /// </summary>
    [Theory]
    [InlineData("timeout")]
    [InlineData("io")]
    [InlineData("throttled")]
    [InlineData("unavailable")]
    public async Task AWordDocumentRenditionThatIsNotReadyYetIsRetriable(string failure)
    {
        var ports = new DocumentPorts
        {
            PreviewMediaType = DocxMediaType,
            PreviewFileName = WordFileName,
            RenderFailure = failure switch
            {
                "timeout" => new TimeoutException("The rendering is still being made."),
                "io" => new IOException("The rendering read did not complete."),
                "throttled" => new HttpRequestException(
                    "Box representation returned 429.", null, HttpStatusCode.TooManyRequests),
                _ => new HttpRequestException(
                    "Box representation returned 503.", null, HttpStatusCode.ServiceUnavailable)
            }
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, WordViewRoute());
        request.Headers.TryAddWithoutValidation(DocumentPreviewHeader, "1");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter!.Delta);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(1, ports.Renderings);
        Assert.Equal(0, ports.AuditedDownloads);
    }

    /// <summary>
    /// The viewer's script asks with its header, so a document no rendering
    /// can be made of is a refusal it can show rather than a file it did not
    /// ask to save.
    /// </summary>
    [Fact]
    public async Task AWordDocumentThatCannotBeRenderedIsARefusalForTheViewer()
    {
        var ports = new DocumentPorts
        {
            PreviewMediaType = DocxMediaType,
            PreviewFileName = WordFileName,
            Rendering = null
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, WordViewRoute());
        request.Headers.TryAddWithoutValidation(DocumentPreviewHeader, "1");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        Assert.Null(response.Content.Headers.ContentDisposition);
        Assert.Equal(1, ports.Renderings);
        Assert.Equal(0, ports.AuditedDownloads);
        Assert.Equal(0, ports.LogicalReads);
    }

    /// <summary>
    /// A plain link has no script to show a refusal, so a document no
    /// rendering can be made of is the file itself: the audited saved
    /// download, history row included.
    /// </summary>
    [Fact]
    public async Task AWordDocumentThatCannotBeRenderedIsTheAuditedSaveForAPlainLink()
    {
        var ports = new DocumentPorts
        {
            PreviewMediaType = DocxMediaType,
            PreviewFileName = WordFileName,
            Rendering = null
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(WordViewRoute());
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(FullContent, body);
        Assert.Equal(DocxMediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(WordFileName, response.Content.Headers.ContentDisposition.FileName);
        Assert.Equal(Sha256, Assert.Single(response.Headers.GetValues("X-Content-SHA256")));
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(1, ports.Renderings);
        // One audited read, which is the ActionHistory row.
        Assert.Equal(1, ports.AuditedDownloads);
        Assert.Equal(0, ports.LogicalReads);
    }

    /// <summary>
    /// A Word document still reaching custody is a wait, and one whose custody
    /// failed is missing; neither asks for a rendering.
    /// </summary>
    [Theory]
    [InlineData(DocumentCustodyStatus.Pending, HttpStatusCode.ServiceUnavailable)]
    [InlineData(DocumentCustodyStatus.Failed, HttpStatusCode.NotFound)]
    public async Task AWordDocumentNotYetInCustodyIsNeverRendered(
        DocumentCustodyStatus custody,
        HttpStatusCode expected)
    {
        var ports = new DocumentPorts
        {
            PreviewMediaType = DocxMediaType,
            PreviewFileName = WordFileName,
            CustodyStatus = custody
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, WordViewRoute());
        request.Headers.TryAddWithoutValidation(DocumentPreviewHeader, "1");
        using var response = await client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(0, ports.Renderings);
        Assert.Equal(0, ports.AuditedDownloads);
        Assert.Equal(0, ports.LogicalReads);
    }

    /// <summary>
    /// Save as of a Word document is unchanged: the audited read of the Word
    /// document itself, never cached, and nothing is rendered.
    /// </summary>
    [Fact]
    public async Task SavingAWordDocumentStaysTheAuditedReadOfTheDocumentItself()
    {
        var ports = new DocumentPorts { PreviewMediaType = DocxMediaType, PreviewFileName = WordFileName };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(DownloadRoute());
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(FullContent, body);
        Assert.Equal(DocxMediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(WordFileName, response.Content.Headers.ContentDisposition.FileName);
        Assert.Equal(Sha256, Assert.Single(response.Headers.GetValues("X-Content-SHA256")));
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(1, ports.AuditedDownloads);
        Assert.Equal(0, ports.Renderings);
        Assert.Equal(0, ports.LogicalReads);
    }

    /// <summary>
    /// A file the viewer does not show is never displayed from this origin:
    /// an inline request for it is the audited download it always was, and it
    /// is not offered to the renderer.
    /// </summary>
    [Fact]
    public async Task AnInlineRequestForAPlainTextFileIsStillTheAuditedDownload()
    {
        var ports = new DocumentPorts { PreviewMediaType = "text/plain", PreviewFileName = "notes.txt" };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = CreateFactory(baseFactory, ports);
        using var client = CreateClient(factory);

        using var request = new HttpRequestMessage(HttpMethod.Get, WordViewRoute());
        request.Headers.TryAddWithoutValidation(DocumentPreviewHeader, "1");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(FullContent, body);
        Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("notes.txt", response.Content.Headers.ContentDisposition.FileName);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.ETag);
        Assert.Equal(1, ports.AuditedDownloads);
        Assert.Equal(0, ports.Renderings);
        Assert.Equal(0, ports.LogicalReads);
    }

    private static string DownloadRoute() =>
        $"/Cases/{CaseId:D}/Documents/{OccurrenceId:D}/Download?versionId={VersionId:D}";

    /// <summary>The Word View's address: the preview naming the current rendering, as the page writes it.</summary>
    private static string WordViewRoute(string? renderer = CaseDocumentPreviews.RenditionIdentity) =>
        DownloadRoute()
        + "&inline=true"
        + (renderer is null ? string.Empty : $"&renderer={Uri.EscapeDataString(renderer)}");

    private static string PreviewRoute(
        bool thumbnail = false,
        string? prep = null,
        string? renderer = CaseDocumentThumbnails.RendererIdentity) =>
        DownloadRoute()
        + "&inline=true"
        + (thumbnail ? $"&size={CaseDocumentThumbnails.ThumbSizeToken}" : string.Empty)
        + (prep is null ? string.Empty : $"&prep={Uri.EscapeDataString(prep)}")
        + (thumbnail && renderer is not null ? $"&renderer={Uri.EscapeDataString(renderer)}" : string.Empty);

    private static string ThumbnailValidatorFor(CaseAssetRotation rotation, CaseAssetCrop? crop) =>
        $"\"{Sha256}-{CaseDocumentThumbnails.VariantToken(rotation, crop)}\"";

    private static CaseAssetPreparation PreparationFor(
        long preparationVersion,
        CaseAssetRotation rotation,
        CaseAssetCrop crop) =>
        new(
            CaseId,
            OccurrenceId,
            DocumentId,
            VersionId,
            1,
            Sha256,
            MediaType,
            false,
            null,
            rotation,
            crop,
            preparationVersion,
            "staff",
            new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero))
        {
            SourceFileName = "image.jpg",
            RecordedAtUtc = new DateTimeOffset(2031, 5, 6, 8, 0, 0, TimeSpan.Zero),
            CanPrint = true
        };

    private static WebApplicationFactory<Program> CreateFactory(
        IntakeWebApplicationFactory baseFactory,
        DocumentPorts ports) =>
        baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IReadCaseDocumentPreview>(services, ports);
                Substitute<IReadLogicalDocumentVersion>(services, ports);
                Substitute<IReadCaseDocumentThumbnail>(services, ports);
                Substitute<IRenderDocumentAsPdf>(services, ports);
                Substitute<IDownloadCaseDocument>(services, ports);
                Substitute<ICaseAssetPreparationQueries>(services, ports);
            }));

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

    private static void Substitute<T>(IServiceCollection services, T instance)
        where T : class
    {
        services.RemoveAll<T>();
        services.AddSingleton(instance);
    }

    /// <summary>
    /// Every port the route reaches, in one recorder: which read was made
    /// matters as much as what came back.
    /// </summary>
    private sealed class DocumentPorts :
        IReadCaseDocumentPreview,
        IReadLogicalDocumentVersion,
        IReadCaseDocumentThumbnail,
        IRenderDocumentAsPdf,
        IDownloadCaseDocument,
        ICaseAssetPreparationQueries
    {
        private int logicalReads;
        private int thumbnailReads;
        private int auditedDownloads;
        private int preparationReads;
        private int renderings;
        private readonly List<CaseDocumentThumbnailRequest> thumbnailRequests = [];
        private readonly List<CaseDocumentPreview> renderedPreviews = [];

        public DocumentCustodyStatus CustodyStatus { get; init; } =
            DocumentCustodyStatus.Confirmed;

        public byte[]? Thumbnail { get; init; } = ThumbnailContent;

        public Exception? ReadFailure { get; init; }

        public bool Preview { get; init; } = true;

        public CaseAssetPreparation? Preparation { get; init; }

        public string PreviewMediaType { get; init; } = MediaType;

        public string PreviewFileName { get; init; } = FileName;

        /// <summary>The PDF rendering of a Word document; null when none can be made.</summary>
        public byte[]? Rendering { get; init; } = RenderingContent;

        public Exception? RenderFailure { get; init; }

        public int LogicalReads => Volatile.Read(ref logicalReads);

        public int Renderings => Volatile.Read(ref renderings);

        public IReadOnlyList<CaseDocumentPreview> RenderedPreviews => renderedPreviews;

        public int ThumbnailReads => Volatile.Read(ref thumbnailReads);

        public int AuditedDownloads => Volatile.Read(ref auditedDownloads);

        public int PreparationReads => Volatile.Read(ref preparationReads);

        public IReadOnlyList<CaseDocumentThumbnailRequest> ThumbnailRequests => thumbnailRequests;

        Task<CaseAssetPreparation?> ICaseAssetPreparationQueries.GetForOccurrenceAsync(
            Guid caseId,
            Guid occurrenceId,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref preparationReads);
            Assert.Equal(CaseId, caseId);
            Assert.Equal(OccurrenceId, occurrenceId);
            return Task.FromResult(Preparation);
        }

        Task<IReadOnlyList<CaseAssetPreparation>> ICaseAssetPreparationQueries.ListForCaseAsync(
            Guid caseId,
            CancellationToken cancellationToken)
        {
            Assert.Equal(CaseId, caseId);
            return Task.FromResult<IReadOnlyList<CaseAssetPreparation>>(
                Preparation is null ? [] : [Preparation]);
        }

        Task<CaseDocumentPreview?> IReadCaseDocumentPreview.ExecuteAsync(
            CaseDocumentPreviewQuery query,
            CancellationToken cancellationToken)
        {
            Assert.Equal(CaseId, query.CaseId);
            Assert.Equal(OccurrenceId, query.OccurrenceId);
            Assert.Equal(VersionId, query.VersionId);
            return Task.FromResult(Preview
                ? new CaseDocumentPreview(
                    CaseId,
                    OccurrenceId,
                    DocumentId,
                    VersionId,
                    PreviewFileName,
                    PreviewMediaType,
                    FullContent.LongLength,
                    Sha256,
                    CustodyStatus)
                : null);
        }

        Task<LogicalDocumentContent> IReadLogicalDocumentVersion.OpenAsync(
            ReadLogicalDocumentVersionRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref logicalReads);
            if (ReadFailure is not null)
            {
                throw ReadFailure;
            }
            Assert.Equal(DocumentId, request.DocumentId);
            Assert.Equal(VersionId, request.VersionId);
            Assert.Equal(Sha256, request.ExpectedSha256);
            return Task.FromResult(new LogicalDocumentContent(
                new MemoryStream(FullContent, writable: false),
                DocumentId,
                VersionId,
                null,
                Sha256,
                FullContent.LongLength,
                PreviewFileName,
                PreviewMediaType));
        }

        Task<CaseDocumentThumbnail?> IReadCaseDocumentThumbnail.OpenAsync(
            CaseDocumentThumbnailRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref thumbnailReads);
            thumbnailRequests.Add(request);
            if (ReadFailure is not null)
            {
                throw ReadFailure;
            }
            Assert.Equal(Sha256, request.Sha256);
            return Task.FromResult(Thumbnail is null
                ? null
                : new CaseDocumentThumbnail(
                    new MemoryStream(Thumbnail, writable: false),
                    CaseDocumentThumbnails.MediaType,
                    Thumbnail.LongLength,
                    Sha256));
        }

        Task<byte[]?> IRenderDocumentAsPdf.RenderAsync(
            Pegasus.Core.Identity.ActionActor actor,
            CaseDocumentPreview preview,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref renderings);
            renderedPreviews.Add(preview);
            if (RenderFailure is not null)
            {
                throw RenderFailure;
            }
            return Task.FromResult(Rendering);
        }

        // The Case route never renders an intake file.
        Task<byte[]?> IRenderDocumentAsPdf.RenderIntakeAssetAsync(
            Pegasus.Core.Identity.ActionActor actor,
            IntakeAssetPreview asset,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The Case route rendered an intake file.");

        Task<DocumentDownload?> IDownloadCaseDocument.ExecuteAsync(
            DownloadCaseDocumentQuery query,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref auditedDownloads);
            if (ReadFailure is not null)
            {
                throw ReadFailure;
            }
            Assert.Equal(CaseId, query.CaseId);
            Assert.False(string.IsNullOrWhiteSpace(query.OperationKey));
            return Task.FromResult<DocumentDownload?>(new(
                new MemoryStream(FullContent, writable: false),
                PreviewFileName,
                PreviewMediaType,
                FullContent.LongLength,
                Sha256));
        }
    }
}
