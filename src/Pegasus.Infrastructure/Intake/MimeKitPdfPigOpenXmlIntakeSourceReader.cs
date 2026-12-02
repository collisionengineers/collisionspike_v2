using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Reports;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using MimeKit;
using SkiaSharp;
using System.Globalization;
using UglyToad.PdfPig;
using UglyToad.PdfPig.AcroForms;
using UglyToad.PdfPig.AcroForms.Fields;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Geometry;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Images;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Pegasus.Infrastructure.Intake;

public sealed partial class MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider timeProvider) : IIntakeSourceReader
{
    private const string ReaderKey = "mimekit_pdfpig_openxml";
    private const string ReaderVersion =
        "mimekit-4.17.0;pdfpig-0.1.15;openxml-3.5.1;collisiondocnet-doc-msg-0.1;" + ScanPageClassifier.Version
        + ";" + PdfPageRasteriser.Version + ";" + ImageMeasurement.Version;
    private const int MinimumReadablePdfCharacters = 80;
    private const double ScannedPageImageCoverage = 0.8;
    private const int MaximumPdfTextCharacters = 5 * 1024 * 1024;
    private const int MaximumPdfImageObjects = 512;
    private const long MaximumPdfImageSamplePixels = 100_000_000;
    private const long MaximumPdfExtractedImageBytes = 25L * 1024 * 1024;
    private static readonly TimeSpan MaximumPdfProcessingDuration = TimeSpan.FromSeconds(30);
    private const int MaximumNestedEmailDepth = 8;
    private const int MaximumMimeEntities = 128;
    private const long MaximumDecodedMimeBytes = 25L * 1024 * 1024;
    private const int MaximumDocxPackageEntries = 512;
    private const int MaximumDocxTableCells = 4096;
    private const int MaximumPdfFormFields = 1024;
    private const long MaximumDocxUncompressedBytes = 50L * 1024 * 1024;
    private const long MaximumDocxXmlPartBytes = 10L * 1024 * 1024;
    private const long MaximumDocxImageBytes = 25L * 1024 * 1024;
    private const string StaffTransportDomain = "collisionengineers.co.uk";

    public async Task<IntakeSourceReadResult> ReadAsync(
        IntakeSource source,
        CancellationToken cancellationToken)
    {
        var result = new ReadAccumulator(
            [
                new(IntakeEvidenceSource.FileName, source.FileName),
                new(IntakeEvidenceSource.MimeType, source.MediaType)
            ],
            timeProvider);

        var outcome = await DispatchAsync(
            source.Content,
            source.FileName,
            source.MediaType,
            SourceLabel(source.FileName),
            result,
            cancellationToken,
            isRoot: true);

        return outcome switch
        {
            ReadOutcome.Unsupported => result.ToResult(
                IntakeSourceReadStatus.Unsupported,
                result.FailureCode ?? "unsupported_file_type",
                result.FailureReason ?? "This file type is not supported by this intake path."),
            ReadOutcome.TechnicalFailure => result.ToResult(
                IntakeSourceReadStatus.TechnicalFailure,
                result.FailureCode ?? "source_read_failure",
                result.FailureReason ?? "The source could not be read because of a technical failure."),
            _ => result.ToResult(IntakeSourceReadStatus.Readable)
        };
    }

    private static async Task<ReadOutcome> DispatchAsync(
        ReadOnlyMemory<byte> bytes,
        string fileName,
        string mediaType,
        string sourceLabel,
        ReadAccumulator result,
        CancellationToken cancellationToken,
        bool isRoot = false,
        IntakeSenderIdentityKind? emailSenderIdentityKind = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var format = DetectFormat(fileName, mediaType);
        switch (format)
        {
            case SourceFormat.Pdf:
                return ReadPdf(bytes, sourceLabel, result, isRoot, cancellationToken);
            case SourceFormat.Email:
                return await ReadEmailAsync(
                    bytes,
                    sourceLabel,
                    result,
                    emailSenderIdentityKind
                        ?? (isRoot ? IntakeSenderIdentityKind.Transport : null),
                    isRoot,
                    cancellationToken);
            case SourceFormat.Docx:
                result.CarriesWordDocument |= !isRoot;
                return ReadDocx(bytes, sourceLabel, result, isRoot);
            case SourceFormat.Image:
                if (isRoot)
                {
                    result.Issues.Add(new(
                        "image-review-required",
                        "The image is retained for operator review.",
                        IntakeEvidenceSource.ImageContent));
                }

                return ReadOutcome.Readable;
            case SourceFormat.Video:
                if (isRoot)
                {
                    result.Issues.Add(new(
                        "video-review-required",
                        "The video is retained for operator review; it is not extracted or sent to OCR.",
                        IntakeEvidenceSource.FileName));
                }

                return ReadOutcome.Readable;
            case SourceFormat.Doc:
                result.CarriesWordDocument |= !isRoot;
                return ReadDoc(bytes, sourceLabel, result, cancellationToken);
            case SourceFormat.Msg:
                return await ReadMsgAsync(
                    bytes,
                    sourceLabel,
                    result,
                    emailSenderIdentityKind
                        ?? (isRoot ? IntakeSenderIdentityKind.Transport : null),
                    cancellationToken);
            default:
                if (isRoot)
                {
                    result.FailureCode = "unsupported_file_type";
                    result.FailureReason = "Supported sources are .eml, .msg, .pdf, .doc, .docx, .jpg, .jpeg, .png.";
                    return ReadOutcome.Unsupported;
                }

                return ReadOutcome.Readable;
        }
    }

    private static ReadOutcome ReadPdf(
        ReadOnlyMemory<byte> bytes,
        string sourceLabel,
        ReadAccumulator result,
        bool isRoot,
        CancellationToken cancellationToken)
    {
        // Stated before it is opened, so a PDF that cannot be opened, or whose
        // read a limit stops, is still a PDF the source carries.
        result.Pdfs.Add(new(sourceLabel, isRoot, PageCount: 0, HasTextLayer: false));
        PdfResult pdf;
        try
        {
            pdf = ExtractPdf(bytes, sourceLabel, result, result.PdfLimits, cancellationToken);
        }
        catch (PdfLimitExceededException exception)
        {
            result.IsIncomplete = true;
            result.Issues.Add(new(
                "intake_limit_exceeded",
                $"{sourceLabel} {exception.Message}",
                IntakeEvidenceSource.PdfContent));
            return ReadOutcome.Readable;
        }
        catch (Exception exception) when (
            exception is PdfDocumentFormatException
                or PdfDocumentStackDepthException
                or PdfDocumentEncryptedException)
        {
            if (isRoot)
            {
                result.FailureCode = "unreadable_pdf";
                result.FailureReason = "The PDF is corrupt, encrypted, or otherwise unreadable.";
                return ReadOutcome.Unsupported;
            }

            result.Issues.Add(new(
                "unreadable-pdf-attachment",
                $"{sourceLabel} is corrupt, encrypted, or otherwise unreadable.",
                IntakeEvidenceSource.PdfContent));
            return ReadOutcome.Readable;
        }

        result.Issues.Add(new(
            "pdf-engine",
            $"{sourceLabel} embedded text and discrete images were read.",
            IntakeEvidenceSource.PdfContent));

        foreach (var page in pdf.Pages)
        {
            if (!string.IsNullOrWhiteSpace(page.Text))
            {
                result.Content.Add(new(
                    IntakeEvidenceSource.PdfContent,
                    $"{sourceLabel}, page {page.Number}",
                    page.Text,
                    IntakeSourceLocator.ForPage(page.Number)));
            }

            if (page.RequiresOcr)
            {
                result.OcrCandidates.Add(new(sourceLabel, page.Number));
                result.Issues.Add(new(
                    "scanned-pdf-page",
                    $"{sourceLabel}, page {page.Number} has little embedded text and a dominant raster image, so that page requires text review.",
                    IntakeEvidenceSource.PdfContent));
            }
            else if (page.HasInsufficientText && !page.IsPhotographPage)
            {
                result.Issues.Add(new(
                    "insufficient-embedded-text",
                    $"{sourceLabel}, page {page.Number} has little embedded text but is not an image-led scanned page; it requires operator review.",
                    IntakeEvidenceSource.PdfContent));
            }
        }

        // A filled form field is the one place a PDF states a field's identity
        // itself. Each becomes its own fragment so extraction binds by the
        // field's name rather than by whatever text happens to be printed beside
        // it once the page is flattened.
        foreach (var field in pdf.FormFields)
        {
            result.Content.Add(new(
                IntakeEvidenceSource.PdfContent,
                $"{sourceLabel}, form field {field.Name}",
                field.Value,
                IntakeSourceLocator.ForFormField(field.Name, field.Page, field.Region)));
        }

        return ReadOutcome.Readable;
    }

    /// <summary>
    /// The filled text-bearing form fields of a PDF, in the order the form
    /// declares them. A field with no name has no identity to bind to and is
    /// skipped rather than numbered into one.
    /// </summary>
    private static List<PdfFormFieldResult> ExtractPdfFormFields(
        PdfDocument document,
        string sourceLabel,
        ReadAccumulator result)
    {
        var fields = new List<PdfFormFieldResult>();
        AcroForm? form;
        try
        {
            if (!document.TryGetForm(out form) || form is null)
            {
                return fields;
            }
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            result.Issues.Add(new(
                "pdf-form-read-failure",
                $"{sourceLabel} declares an interactive form that could not be read.",
                IntakeEvidenceSource.PdfContent));
            return fields;
        }

        foreach (var field in form.GetFields())
        {
            if (fields.Count >= MaximumPdfFormFields)
            {
                result.IsIncomplete = true;
                result.Issues.Add(new(
                    "intake_limit_exceeded",
                    $"{sourceLabel} declares more than {MaximumPdfFormFields} form fields; the rest were not read.",
                    IntakeEvidenceSource.PdfContent));
                break;
            }

            var name = field.Information.PartialName ?? field.Information.AlternateName;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            // Text fields only. A checkbox or a radio group states a choice, not
            // a printed value, and deciding what a tick MEANS is a provider
            // policy question rather than a reader one.
            if (field is not AcroTextField { Value: { } value } || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            fields.Add(new(
                name.Trim(),
                value,
                field.PageNumber,
                field.Bounds is { } bounds
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $"{bounds.Left:F2},{bounds.Bottom:F2},{bounds.Right:F2},{bounds.Top:F2}")
                    : null));
        }

        return fields;
    }

    private static PdfResult ExtractPdf(
        ReadOnlyMemory<byte> bytes,
        string sourceLabel,
        ReadAccumulator result,
        PdfLimitState limits,
        CancellationToken cancellationToken)
    {
        limits.ThrowIfProcessingDeadlineExceeded();
        cancellationToken.ThrowIfCancellationRequested();
        using var document = PdfDocument.Open(bytes);
        var reading = result.Pdfs.Count - 1;
        result.Pdfs[reading] = result.Pdfs[reading] with { PageCount = document.NumberOfPages };
        var pages = new List<PdfPageResult>();
        var chargedImageObjects = new HashSet<string>(StringComparer.Ordinal);
        var conversions = new Dictionary<string, PdfImageConversion>(StringComparer.Ordinal);
        for (var pageNumber = 1; pageNumber <= document.NumberOfPages; pageNumber++)
        {
            limits.ThrowIfProcessingDeadlineExceeded();
            cancellationToken.ThrowIfCancellationRequested();
            var page = document.GetPage(pageNumber);
            limits.ThrowIfProcessingDeadlineExceeded();
            var text = ContentOrderTextExtractor.GetText(page);
            limits.ThrowIfProcessingDeadlineExceeded();
            limits.AddTextCharacters(text.Length);
            var readableCharacters = text.Count(character => !char.IsWhiteSpace(character));
            // Once an image budget is spent no further image is extracted,
            // but every page's text is still read.
            IPdfImage[] images = [];
            if (!limits.ImagesStopped)
            {
                try
                {
                    images = page.GetImages().Take(limits.RemainingImageObjects + 1).ToArray();
                }
                catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
                {
                    result.Issues.Add(new(
                        "pdf-image-read-failure",
                        $"{sourceLabel}, page {page.Number} contains an image stream that could not be read.",
                        IntakeEvidenceSource.ImageContent));
                }

                if (!limits.TryAddImageObjects(images.Length, sourceLabel, result))
                {
                    images = [];
                }
            }

            var hasDominantRaster = images.Any(image => Coverage(
                image.BoundingBox, page.CropBox.GetVisibleBounds(page.Rotation)) >= ScannedPageImageCoverage);
            var hasInsufficientText = readableCharacters < MinimumReadablePdfCharacters;
            if (!hasInsufficientText && !result.Pdfs[reading].HasTextLayer)
            {
                result.Pdfs[reading] = result.Pdfs[reading] with { HasTextLayer = true };
            }

            // A full-page raster on a page with almost no text is either a
            // scanned document page or a photograph that fills the page. The
            // geometry cannot tell them apart; the raster's colour can. A
            // document page keeps no image — its raster IS the page, and OCR
            // reads it — while a photograph page is an ordinary image page.
            PdfImageRead? dominantRead = null;
            ScanPageClassification? fullPageRaster = hasInsufficientText && hasDominantRaster
                ? ClassifyFullPageRaster(
                    bytes, page, images, sourceLabel, result, limits, chargedImageObjects, out dominantRead)
                : null;
            var isDocumentPage = fullPageRaster?.Kind == ScanPageKind.Document;
            IPdfImage[] pageImages = isDocumentPage ? [] : images;

            var imageNumber = 0;
            foreach (var image in pageImages)
            {
                limits.ThrowIfProcessingDeadlineExceeded();
                cancellationToken.ThrowIfCancellationRequested();
                imageNumber++;
                PdfImageRead? carried = dominantRead is { } read && ReferenceEquals(read.Image, image) ? read : null;
                // Each distinct image object is charged once, when it is first
                // reached and before it is decoded: a letterhead placed on
                // every page costs its pixels once. A drawn page's raster
                // carries the key its classification already computed.
                var objectKey = carried?.ObjectKey ?? ImageObjectKey(image);
                if (chargedImageObjects.Add(objectKey)
                    && !limits.TryAddImageSamplePixels(
                        image.WidthInSamples,
                        image.HeightInSamples,
                        sourceLabel,
                        result))
                {
                    break;
                }

                var extracted = false;
                ReadOnlyMemory<byte> imageBytes = default;
                var mediaType = string.Empty;
                var extension = string.Empty;
                var (width, height) = (image.WidthInSamples, image.HeightInSamples);
                if (carried is { ObjectKey: not null } kept)
                {
                    // The classification drew this raster's page.
                    (extracted, imageBytes, mediaType, extension, width, height) =
                        (true, kept.Bytes, kept.MediaType, kept.Extension, kept.Width, kept.Height);
                }
                else
                {
                    try
                    {
                        if (carried is { } classified)
                        {
                            // The classification already converted this raster; a kept
                            // candidate joins the shared conversions so a later placement
                            // of the object reuses it. Only kept candidates are held.
                            conversions.TryAdd(
                                objectKey,
                                new(true, classified.Bytes, classified.MediaType, classified.Extension));
                        }

                        extracted = TryReadPdfImageOnce(
                            image, objectKey, conversions, out imageBytes, out mediaType, out extension);
                    }
                    catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
                    {
                        // Keep processing the page. The issue below makes the missing image explicit.
                    }
                }

                if (!extracted)
                {
                    result.Issues.Add(new(
                        "pdf-image-decode-failure",
                        $"{sourceLabel}, page {page.Number}, image {imageNumber} could not be converted to a reviewable image stream.",
                        IntakeEvidenceSource.ImageContent));
                    continue;
                }

                if (!limits.TryAddExtractedImageBytes(imageBytes.Length, sourceLabel, result))
                {
                    break;
                }

                result.Assets.Add(new(
                    $"{sourceLabel}, page {page.Number}, image {imageNumber}",
                    $"page-{page.Number}-image-{imageNumber}{extension}",
                    mediaType,
                    imageBytes,
                    IntakeAssetKind.EmbeddedImage,
                    IntakeAssetDisposition.Embedded,
                    page.Number,
                    new(
                        image.BoundingBox.Left,
                        image.BoundingBox.Bottom,
                        image.BoundingBox.Right,
                        image.BoundingBox.Top),
                    width,
                    height));
            }

            pages.Add(new(
                page.Number,
                readableCharacters == 0 ? null : text,
                hasInsufficientText,
                RequiresOcr: isDocumentPage,
                IsPhotographPage: fullPageRaster?.Kind == ScanPageKind.Photograph));
            limits.ThrowIfProcessingDeadlineExceeded();
        }

        return new(pages, ExtractPdfFormFields(document, sourceLabel, result));
    }

    /// <summary>
    /// One image object within a PDF: its encoded bytes and sample
    /// dimensions, so every placement of the same object shares a key.
    /// </summary>
    private static string ImageObjectKey(IPdfImage image) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Convert.ToHexString(SHA256.HashData(image.RawMemory.Span))}:{image.WidthInSamples}x{image.HeightInSamples}");

    /// <summary>
    /// Reads the dominant raster of a full-page-raster page and says what the
    /// page is. A raster the reader cannot hand over is drawn as its page
    /// instead. A raster that can be neither read nor drawn is a
    /// document page: it goes to OCR and never to a gallery. The verdict and
    /// its measurement are issues on the receipt, so a wrong call is visible
    /// rather than silent.
    /// </summary>
    private static ScanPageClassification ClassifyFullPageRaster(
        ReadOnlyMemory<byte> pdf,
        Page page,
        IReadOnlyList<IPdfImage> images,
        string sourceLabel,
        ReadAccumulator result,
        PdfLimitState limits,
        IReadOnlySet<string> chargedImageObjects,
        out PdfImageRead? dominantRead)
    {
        dominantRead = null;
        var visible = page.CropBox.GetVisibleBounds(page.Rotation);
        var dominant = images.MaxBy(image => Coverage(image.BoundingBox, visible))!;
        var classification = new ScanPageClassification(ScanPageKind.Document, null);
        try
        {
            if (TryReadPdfImage(dominant, out var bytes, out var dominantMediaType, out var dominantExtension))
            {
                dominantRead = new(
                    dominant,
                    bytes,
                    dominantMediaType,
                    dominantExtension,
                    dominant.WidthInSamples,
                    dominant.HeightInSamples);
                classification = ScanPageClassifier.Classify(bytes.Span);
            }
            else if (CanRenderPageOf(dominant))
            {
                classification = ClassifyRenderedPage(
                    pdf, page.Number - 1, visible, images, dominant, limits, chargedImageObjects, out dominantRead);
            }
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            // An unreadable raster is a document page; the issue below says so.
        }

        var measured = classification.NearWhiteFraction is { } fraction
            ? string.Create(CultureInfo.InvariantCulture, $"near-white {fraction:P0}")
            : "raster not decodable, read as a document page";
        result.Issues.Add(classification.Kind == ScanPageKind.Document
            ? new(
                "scan-page-document",
                $"{sourceLabel}, page {page.Number} is a full-page raster read as a scanned document page ({measured}); it keeps no image and goes to OCR.",
                IntakeEvidenceSource.PdfContent)
            : new(
                "scan-page-photograph",
                $"{sourceLabel}, page {page.Number} is a full-page raster read as a photograph ({measured}); it is kept as an image and not sent to OCR.",
                IntakeEvidenceSource.PdfContent));
        return classification;
    }

    /// <summary>
    /// The page around a raster the reader cannot hand over is
    /// drawn small and classified first, so a scanned page costs one small
    /// drawing; only a photograph is drawn again at the raster's own size and
    /// kept as a JPEG at the report-photo quality. A page that draws nothing
    /// stays an unmeasured document page. A photograph the page loop's
    /// sample-pixel budget stops before it is kept keeps its verdict and is
    /// not drawn again: the loop would drop that drawing.
    /// </summary>
    private static ScanPageClassification ClassifyRenderedPage(
        ReadOnlyMemory<byte> pdf,
        int pageIndex,
        PdfRectangle visible,
        IReadOnlyList<IPdfImage> images,
        IPdfImage dominant,
        PdfLimitState limits,
        IReadOnlySet<string> chargedImageObjects,
        out PdfImageRead? rendered)
    {
        rendered = null;
        var undecodable = new ScanPageClassification(ScanPageKind.Document, null);
        var sampleScale = ScanPageClassifier.SampleLongestSide / Math.Max(visible.Width, visible.Height);
        var sample = PdfPageRasteriser.RenderSample(
            pdf,
            pageIndex,
            Math.Max(1, (int)Math.Round(visible.Width * sampleScale)),
            Math.Max(1, (int)Math.Round(visible.Height * sampleScale)));
        if (sample is null)
        {
            return undecodable;
        }

        var verdict = ScanPageClassifier.Classify(sample);
        if (verdict.Kind == ScanPageKind.Document)
        {
            return verdict;
        }

        var (dominantKey, samplePixels) = SamplePixelsChargedThrough(images, dominant, chargedImageObjects);
        if (samplePixels > limits.RemainingImageSamplePixels)
        {
            return verdict;
        }

        var (width, height) = RenderedSize(visible, dominant);
        var jpeg = PdfPageRasteriser.RenderJpeg(pdf, pageIndex, width, height, ReportPhotoPreparation.PhotoJpegQuality);
        if (jpeg is null)
        {
            return undecodable;
        }

        rendered = new(dominant, jpeg, "image/jpeg", ".jpg", width, height, dominantKey);
        return verdict;
    }

    /// <summary>
    /// The sample pixels the page loop charges on this page up to and
    /// including the dominant raster, by the loop's own rule (each distinct
    /// object once, none already charged on an earlier page), with the
    /// dominant raster's object key. The loop stops at the first object over
    /// the budget, so the raster is kept only when these fit what is left.
    /// </summary>
    private static (string DominantKey, long Pixels) SamplePixelsChargedThrough(
        IReadOnlyList<IPdfImage> images,
        IPdfImage dominant,
        IReadOnlySet<string> chargedImageObjects)
    {
        var counted = new HashSet<string>(StringComparer.Ordinal);
        long pixels = 0;
        var key = string.Empty;
        foreach (var image in images)
        {
            key = ImageObjectKey(image);
            if (!chargedImageObjects.Contains(key) && counted.Add(key))
            {
                pixels += (long)image.WidthInSamples * image.HeightInSamples;
            }

            if (ReferenceEquals(image, dominant))
            {
                break;
            }
        }

        return (key, pixels);
    }

    /// <summary>
    /// The size a photograph page is drawn at: the raster's own samples across
    /// the visible page, so a raster that fills the page comes out at its
    /// declared size, turned with the page and scaled down to stay inside the
    /// thumbnail renderer's decode bound.
    /// </summary>
    private static (int Width, int Height) RenderedSize(PdfRectangle visible, IPdfImage dominant)
    {
        var bounds = dominant.BoundingBox.Normalise();
        var turned = bounds.Width >= bounds.Height != dominant.WidthInSamples >= dominant.HeightInSamples;
        var (across, down) = turned
            ? (dominant.HeightInSamples, dominant.WidthInSamples)
            : (dominant.WidthInSamples, dominant.HeightInSamples);
        var width = visible.Width * across / bounds.Width;
        var height = visible.Height * down / bounds.Height;
        var scale = Math.Min(1, Math.Sqrt(ImageThumbnailRendering.MaximumDecodedPixels / (width * height)));
        return (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
    }

    /// <summary>
    /// Whether PDFium may draw the page around this raster: within the same
    /// declared-pixel bound as the reader's own decode. PDFium decodes a
    /// JPEG 2000 stream at the size and colour count its own header declares,
    /// whatever the image dictionary says, so that header must declare the
    /// dictionary's width, height and colour components. PDFium decodes every
    /// region a JBIG2 stream declares, at the region's own size, so a stream
    /// of a few kilobytes holds one drawing for longer than the read's
    /// deadline: a JBIG2 stream is not given to it.
    /// </summary>
    private static bool CanRenderPageOf(IPdfImage image)
    {
        if ((long)image.WidthInSamples * image.HeightInSamples > MaximumPdfImageSamplePixels)
        {
            return false;
        }

        var filters = DefaultFilterProvider.Instance.GetFilters(image.ImageDictionary);
        if (filters.Any(filter => filter is Jbig2DecodeFilter))
        {
            return false;
        }

        if (!filters.Any(filter => filter is JpxDecodeFilter))
        {
            return true;
        }

        return filters is [JpxDecodeFilter]
            && image.ColorSpaceDetails is { } colourSpace
            && JpxDeclaredSize(image.RawMemory.Span) is { } declared
            && declared == (image.WidthInSamples, image.HeightInSamples, colourSpace.NumberOfColorComponents);
    }

    /// <summary>
    /// The width, height and component count in a JPEG 2000 stream's SIZ
    /// marker, read from a bare codestream or from a JP2 file's codestream
    /// box; null when there is none.
    /// </summary>
    private static (long Width, long Height, int Components)? JpxDeclaredSize(ReadOnlySpan<byte> stream)
    {
        var codestream = stream;
        while (!codestream.StartsWith((ReadOnlySpan<byte>)[0xff, 0x4f]) && codestream.Length >= 8)
        {
            // A JP2 box: its length (0 runs to the end), its type, its payload.
            long length = BinaryPrimitives.ReadUInt32BigEndian(codestream);
            var end = length == 0 ? codestream.Length : (int)Math.Clamp(length, 8, codestream.Length);
            codestream = codestream[4..8].SequenceEqual("jp2c"u8) ? codestream[8..end] : codestream[end..];
        }

        // SOC, then SIZ: Lsiz, Rsiz, Xsiz, Ysiz, XOsiz, YOsiz, the tile grid, Csiz.
        if (codestream.Length < 42 || !codestream.StartsWith((ReadOnlySpan<byte>)[0xff, 0x4f, 0xff, 0x51]))
        {
            return null;
        }

        var siz = codestream[4..];
        return (
            (long)BinaryPrimitives.ReadUInt32BigEndian(siz[4..]) - BinaryPrimitives.ReadUInt32BigEndian(siz[12..]),
            (long)BinaryPrimitives.ReadUInt32BigEndian(siz[8..]) - BinaryPrimitives.ReadUInt32BigEndian(siz[16..]),
            BinaryPrimitives.ReadUInt16BigEndian(siz[36..]));
    }

    internal static double Coverage(PdfRectangle imageBounds, PdfRectangle visiblePage)
    {
        var pageArea = visiblePage.Area;
        if (pageArea <= 0)
        {
            return 0;
        }

        // PdfPig renders images into rotated display space; CropBox.Bounds
        // remains unrotated. Rectangle edge properties are also undefined for
        // a rotated rectangle, so normalize before clipping to visible space.
        var intersection = imageBounds.Normalise().Intersect(visiblePage);
        return (intersection?.Area ?? 0) / pageArea;
    }

    /// <summary>
    /// A PDF image already extracted or drawn, with the media type, extension
    /// and size it was kept as, and its object key when drawing it needed one.
    /// </summary>
    private readonly record struct PdfImageRead(
        IPdfImage Image,
        ReadOnlyMemory<byte> Bytes,
        string MediaType,
        string Extension,
        int Width,
        int Height,
        string? ObjectKey = null);

    /// <summary>
    /// One image object is converted once however many times it is placed:
    /// every placement shares the one converted buffer, so retention hashes
    /// and stores it once. A conversion that failed is not tried again.
    /// </summary>
    private static bool TryReadPdfImageOnce(
        IPdfImage image,
        string objectKey,
        Dictionary<string, PdfImageConversion> conversions,
        out ReadOnlyMemory<byte> bytes,
        out string mediaType,
        out string extension)
    {
        if (!conversions.TryGetValue(objectKey, out var conversion))
        {
            var extracted = TryReadPdfImage(image, out bytes, out mediaType, out extension);
            conversion = new(extracted, bytes, mediaType, extension);
            conversions.Add(objectKey, conversion);
        }

        (bytes, mediaType, extension) = (conversion.Bytes, conversion.MediaType, conversion.Extension);
        return conversion.Extracted;
    }

    private readonly record struct PdfImageConversion(
        bool Extracted,
        ReadOnlyMemory<byte> Bytes,
        string MediaType,
        string Extension);

    private static bool TryReadPdfImage(
        IPdfImage image,
        out ReadOnlyMemory<byte> bytes,
        out string mediaType,
        out string extension)
    {
        var encoded = image.RawMemory;
        if (encoded.Span is [0xff, 0xd8, ..])
        {
            bytes = encoded;
            mediaType = "image/jpeg";
            extension = ".jpg";
            return true;
        }

        // TryGetPng may convert PdfPig's own memory in place, and the refused
        // path below decodes the encoded bytes afresh, so they are copied first.
        var raw = encoded.ToArray();
        if (image.TryGetPng(out var png))
        {
            bytes = png;
            mediaType = "image/png";
            extension = ".png";
            return true;
        }

        if ((long)image.WidthInSamples * image.HeightInSamples <= MaximumPdfImageSamplePixels
            && TryReadRefusedPdfImage(image, raw, out var refused, out var isJpeg))
        {
            bytes = refused;
            mediaType = isJpeg ? "image/jpeg" : "image/png";
            extension = isJpeg ? ".jpg" : ".png";
            return true;
        }

        bytes = ReadOnlyMemory<byte>.Empty;
        mediaType = string.Empty;
        extension = string.Empty;
        return false;
    }

    /// <summary>
    /// An image PdfPig hands over as neither a JPEG nor a PNG, read again from
    /// its encoded bytes with PdfPig's own filters. A JPEG behind other
    /// filters has no samples, because PdfPig does not decode DCT: undoing the
    /// filters in front of it leaves the JPEG. Samples that run past the
    /// declared size are refused whole: the declared width by height, read in
    /// the image's colour space and bits per component as grey or RGB, becomes
    /// a PNG. The samples are decoded afresh because PdfPig's own PNG attempt
    /// may have converted its copy in place. JPEG 2000, JBIG2 and any other
    /// colour stay unread.
    /// </summary>
    private static bool TryReadRefusedPdfImage(
        IPdfImage image,
        byte[] raw,
        out byte[] read,
        out bool isJpeg)
    {
        read = [];
        var filterProvider = DefaultFilterProvider.Instance;
        var filters = filterProvider.GetFilters(image.ImageDictionary);
        var decodable = filters.TakeWhile(filter => filter.IsSupported).Count();
        isJpeg = decodable > 0 && decodable < filters.Count && filters[decodable] is DctDecodeFilter;
        if (isJpeg)
        {
            var jpeg = DecodeFilters();
            read = jpeg.Span is [0xff, 0xd8, ..] ? jpeg.ToArray() : [];
            return read.Length > 0;
        }

        if (decodable < filters.Count
            || image.ColorSpaceDetails is not { } colourSpace
            || colourSpace is UnsupportedColorSpaceDetails
            || colourSpace.BaseNumberOfColorComponents is not (1 or 3))
        {
            return false;
        }

        var width = image.WidthInSamples;
        var height = image.HeightInSamples;
        var components = colourSpace.BaseNumberOfColorComponents;
        var pixels = ColorSpaceDetailsByteConverter.Convert(
            colourSpace, DecodeFilters().Span, image.BitsPerComponent, width, height, image.Decode);
        var count = width * height;
        if (pixels.Length < count * components)
        {
            return false;
        }

        using var bitmap = new SKBitmap(
            width,
            height,
            components == 1 ? SKColorType.Gray8 : SKColorType.Rgba8888,
            SKAlphaType.Opaque);
        var target = bitmap.GetPixelSpan();
        if (components == 1)
        {
            pixels[..count].CopyTo(target);
        }
        else
        {
            for (var pixel = 0; pixel < count; pixel++)
            {
                pixels.Slice(pixel * 3, 3).CopyTo(target.Slice(pixel * 4, 3));
                target[(pixel * 4) + 3] = 0xff;
            }
        }

        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        read = encoded?.ToArray() ?? [];
        return read.Length > 0;

        Memory<byte> DecodeFilters()
        {
            Memory<byte> data = raw;
            for (var index = 0; index < decodable; index++)
            {
                data = filters[index].Decode(data, image.ImageDictionary, filterProvider, index);
            }

            return data;
        }
    }

    private static ReadOutcome ReadDocx(
        ReadOnlyMemory<byte> bytes,
        string sourceLabel,
        ReadAccumulator result,
        bool isRoot)
    {
        try
        {
            using var stream = DocumentContentCachePublisherExtensions.StreamOf(bytes);
            ValidateDocxPackage(stream);
            using var document = WordprocessingDocument.Open(
                stream,
                false,
                new OpenSettings
                {
                    AutoSave = false,
                    MaxCharactersInPart = MaximumDocxXmlPartBytes
                });
            var mainPart = document.MainDocumentPart;
            if (mainPart?.Document is null)
            {
                throw new FileFormatException("The DOCX does not contain a main document part.");
            }

            var contentRoots = new List<DocxContentRoot> { new(mainPart, mainPart.Document) };
            contentRoots.AddRange(
                mainPart.HeaderParts
                    .Where(part => part.Header is not null)
                    .Select(part => new DocxContentRoot(part, part.Header!)));
            contentRoots.AddRange(
                mainPart.FooterParts
                    .Where(part => part.Footer is not null)
                    .Select(part => new DocxContentRoot(part, part.Footer!)));
            if (mainPart.FootnotesPart?.Footnotes is not null)
            {
                contentRoots.Add(new(mainPart.FootnotesPart, mainPart.FootnotesPart.Footnotes));
            }

            if (mainPart.EndnotesPart?.Endnotes is not null)
            {
                contentRoots.Add(new(mainPart.EndnotesPart, mainPart.EndnotesPart.Endnotes));
            }

            var text = string.Join(
                Environment.NewLine,
                contentRoots
                    .SelectMany(contentRoot => contentRoot.Root
                        .Descendants<Paragraph>()
                        .Select(paragraph => string.Concat(paragraph.Descendants<Text>().Select(item => item.Text))))
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
            if (!string.IsNullOrWhiteSpace(text))
            {
                result.Content.Add(new(IntakeEvidenceSource.DocumentContent, sourceLabel, text));
            }

            AddDocxTableCells(contentRoots, sourceLabel, result);

            long totalImageBytes = 0;
            var imageContentByPart = new Dictionary<Uri, ReadOnlyMemory<byte>>();
            foreach (var placement in EnumerateImagePlacements(contentRoots))
            {
                var imagePart = placement.Part;
                if (!imageContentByPart.TryGetValue(imagePart.Uri, out var content))
                {
                    using var imageStream = imagePart.GetStream(FileMode.Open, FileAccess.Read);
                    if (imageStream.CanSeek
                        && imageStream.Length > MaximumDocxImageBytes - totalImageBytes)
                    {
                        throw new DocxLimitExceededException();
                    }

                    int? imageCapacity = imageStream.CanSeek ? (int)imageStream.Length : null;
                    using var imageBytes = new MemoryStream(imageCapacity ?? 0);
                    imageStream.CopyTo(imageBytes);
                    totalImageBytes += imageBytes.Length;
                    if (totalImageBytes > MaximumDocxImageBytes)
                    {
                        throw new DocxLimitExceededException();
                    }

                    content = ContentOf(imageBytes, imageCapacity);
                    imageContentByPart.Add(imagePart.Uri, content);
                }

                var fileName = Path.GetFileName(imagePart.Uri.OriginalString);
                result.Assets.Add(new(
                    $"{sourceLabel}, embedded image {placement.Number}",
                    string.IsNullOrWhiteSpace(fileName) ? $"embedded-image-{placement.Number}" : fileName,
                    imagePart.ContentType,
                    content,
                    IntakeAssetKind.EmbeddedImage,
                    IntakeAssetDisposition.Embedded,
                    InHeaderOrFooter: placement.InHeaderOrFooter));
            }

            result.Issues.Add(new(
                "openxml-engine",
                $"{sourceLabel} text and internal images were read; external links were not opened.",
                IntakeEvidenceSource.DocumentContent));
            return ReadOutcome.Readable;
        }
        catch (DocxLimitExceededException)
        {
            if (isRoot)
            {
                result.FailureCode = "docx_limit_exceeded";
                result.FailureReason = "The DOCX exceeds the safe package, part, or extracted-image processing limits.";
                return ReadOutcome.Unsupported;
            }

            result.IsIncomplete = true;
            result.Issues.Add(new(
                "intake_limit_exceeded",
                $"{sourceLabel} exceeds the safe DOCX package, part, or extracted-image processing limits.",
                IntakeEvidenceSource.DocumentContent));
            return ReadOutcome.Readable;
        }
        catch (Exception exception) when (
            exception is FileFormatException
                or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException
                or InvalidDataException)
        {
            if (isRoot)
            {
                result.FailureCode = "unreadable_docx";
                result.FailureReason = "The DOCX is corrupt or otherwise unreadable.";
                return ReadOutcome.Unsupported;
            }

            result.Issues.Add(new(
                "unreadable-docx-attachment",
                $"{sourceLabel} is corrupt or otherwise unreadable.",
                IntakeEvidenceSource.DocumentContent));
            return ReadOutcome.Readable;
        }
    }

    /// <summary>
    /// Every table cell of the document, each as its own fragment carrying its
    /// table, row and column. The flattened paragraph text above stays exactly
    /// as it was — this adds the layout the flattening loses, so a label in one
    /// cell can be bound to the value in the cell beside or beneath it instead
    /// of to whatever text follows it on a flattened line.
    /// </summary>
    private static void AddDocxTableCells(
        IReadOnlyList<DocxContentRoot> contentRoots,
        string sourceLabel,
        ReadAccumulator result)
    {
        var tableNumber = 0;
        var cellCount = 0;
        foreach (var contentRoot in contentRoots)
        {
            // Top-level tables only: a nested table is read as part of the cell
            // that contains it, which is where its own layout is meaningful.
            foreach (var table in contentRoot.Root.Descendants<Table>()
                .Where(table => table.Ancestors<Table>().Any() == false))
            {
                tableNumber++;
                var rowNumber = 0;
                foreach (var row in table.Elements<TableRow>())
                {
                    rowNumber++;
                    var columnNumber = 0;
                    foreach (var cell in row.Elements<TableCell>())
                    {
                        columnNumber++;
                        if (cellCount >= MaximumDocxTableCells)
                        {
                            result.IsIncomplete = true;
                            result.Issues.Add(new(
                                "intake_limit_exceeded",
                                $"{sourceLabel} contains more than {MaximumDocxTableCells} table cells; the rest were not read as cells.",
                                IntakeEvidenceSource.DocumentContent));
                            return;
                        }

                        cellCount++;
                        var cellText = string.Join(
                            Environment.NewLine,
                            cell.Descendants<Paragraph>()
                                .Select(paragraph => string.Concat(
                                    paragraph.Descendants<Text>().Select(item => item.Text)))
                                .Where(value => !string.IsNullOrWhiteSpace(value)));
                        if (string.IsNullOrWhiteSpace(cellText))
                        {
                            continue;
                        }

                        result.Content.Add(new(
                            IntakeEvidenceSource.DocumentContent,
                            $"{sourceLabel}, table {tableNumber} row {rowNumber} column {columnNumber}",
                            cellText,
                            IntakeSourceLocator.ForCell(tableNumber, rowNumber, columnNumber)));
                    }
                }
            }
        }
    }

    private static void ValidateDocxPackage(MemoryStream stream)
    {
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count > MaximumDocxPackageEntries)
            {
                throw new DocxLimitExceededException();
            }

            long totalUncompressedBytes = 0;
            foreach (var entry in archive.Entries)
            {
                if (entry.Length > MaximumDocxUncompressedBytes - totalUncompressedBytes)
                {
                    throw new DocxLimitExceededException();
                }

                totalUncompressedBytes += entry.Length;
                if ((entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                     || entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                    && entry.Length > MaximumDocxXmlPartBytes)
                {
                    throw new DocxLimitExceededException();
                }
            }
        }
        finally
        {
            stream.Position = 0;
        }
    }

    private static IEnumerable<DocxImagePlacement> EnumerateImagePlacements(
        IEnumerable<DocxContentRoot> contentRoots)
    {
        var placementNumber = 0;
        foreach (var contentRoot in contentRoots)
        {
            foreach (var element in contentRoot.Root.Descendants())
            {
                var relationshipId = element switch
                {
                    DocumentFormat.OpenXml.Drawing.Blip blip => blip.Embed?.Value,
                    DocumentFormat.OpenXml.Vml.ImageData imageData => imageData.RelationshipId?.Value,
                    _ => null
                };
                if (string.IsNullOrWhiteSpace(relationshipId))
                {
                    continue;
                }

                if (!contentRoot.Part.TryGetPartById(relationshipId, out var relatedPart)
                    || relatedPart is not ImagePart imagePart)
                {
                    throw new FileFormatException(
                        "The DOCX contains an invalid embedded-image relationship.");
                }

                yield return new(
                    imagePart,
                    ++placementNumber,
                    contentRoot.Part is HeaderPart or FooterPart);
            }
        }
    }

    private static async Task<ReadOutcome> ReadEmailAsync(
        ReadOnlyMemory<byte> bytes,
        string sourceLabel,
        ReadAccumulator result,
        IntakeSenderIdentityKind? senderIdentityKind,
        bool isRoot,
        CancellationToken cancellationToken)
    {
        MimeMessage message;
        try
        {
            await using var stream = DocumentContentCachePublisherExtensions.StreamOf(bytes);
            message = await MimeMessage.LoadAsync(stream, cancellationToken);
        }
        catch (Exception exception) when (exception is FormatException or ParseException)
        {
            if (isRoot)
            {
                result.FailureCode = "unreadable_email";
                result.FailureReason = "The email file is corrupt or is not a valid MIME message.";
                return ReadOutcome.Unsupported;
            }

            result.Issues.Add(new(
                "unreadable-email-attachment",
                $"{sourceLabel} is corrupt or is not a valid MIME message.",
                IntakeEvidenceSource.EmailBody));
            return ReadOutcome.Readable;
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            if (isRoot)
            {
                result.FailureCode = "email_read_failure";
                result.FailureReason = "The email could not be read because of a technical failure.";
                return ReadOutcome.TechnicalFailure;
            }

            result.Issues.Add(new(
                "email-attachment-read-failure",
                $"{sourceLabel} could not be read because of a technical failure.",
                IntakeEvidenceSource.EmailBody));
            return ReadOutcome.Readable;
        }

        var limits = result.MimeLimits ??= new MimeLimitState();
        await ReadMessageAsync(
            message,
            sourceLabel,
            result,
            limits,
            0,
            senderIdentityKind,
            cancellationToken);
        if (isRoot)
        {
            // The submitted message as correspondence, read from the message
            // already parsed here so an uploaded email is retained the way a
            // polled one is.
            result.RootEmail = ReadRootEmail(message, result.DecodedLengths);
        }

        return ReadOutcome.Readable;
    }

    private static async Task ReadMessageAsync(
        MimeMessage message,
        string sourceLabel,
        ReadAccumulator result,
        MimeLimitState limits,
        int nestedDepth,
        IntakeSenderIdentityKind? senderIdentityKind,
        CancellationToken cancellationToken)
    {
        if (senderIdentityKind is { } identityKind)
        {
            foreach (var mailbox in message.From.Mailboxes)
            {
                AddSenderTransportEvidence(
                    mailbox.Address,
                    identityKind,
                    sourceLabel,
                    result);
            }

            AddSenderTransportEvidence(
                message.Sender?.Address,
                identityKind,
                sourceLabel,
                result);

            if (identityKind == IntakeSenderIdentityKind.Transport
                && !string.IsNullOrWhiteSpace(message.Subject))
            {
                result.Transport.Add(new(
                    IntakeEvidenceSource.Subject,
                    message.Subject,
                    SourceLabel: sourceLabel));
            }
        }

        var body = message.TextBody;
        if (string.IsNullOrWhiteSpace(body) && !string.IsNullOrWhiteSpace(message.HtmlBody))
        {
            body = HtmlMailText.ToText(message.HtmlBody);
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            // The retained body is kept whole and first, exactly as it was: it
            // is the evidence, and bounding it here would change what every
            // existing reading of it sees. What is added is the boundary — the
            // current message is the region above the first quoted header, and
            // the history beneath it becomes its own fragment. An operator, and
            // a profile, can then tell what this sender wrote from what an
            // earlier sender wrote.
            AddMessageBodyFragments(body, sourceLabel, result);

            if (senderIdentityKind == IntakeSenderIdentityKind.Transport
                && HasSingleStaffTransportSender(message)
                && TryReadInlineForwardedOriginalSender(body, out var forwardedSender))
            {
                AddSenderTransportEvidence(
                    forwardedSender,
                    IntakeSenderIdentityKind.InlineForwardedOriginal,
                    $"{sourceLabel}, inline forwarded-message header",
                    result);
            }
        }

        if (message.Body is not null)
        {
            await ReadMimeEntityAsync(
                message.Body,
                sourceLabel,
                result,
                limits,
                nestedDepth,
                senderIdentityKind == IntakeSenderIdentityKind.Transport,
                cancellationToken);
        }
    }

    private static void AddMessageBodyFragments(
        string body,
        string sourceLabel,
        ReadAccumulator result)
    {
        var current = StaffForwardBodyCleaner.FreshBody(body, isStaffForward: false);
        var hasQuotedHistory = current.Length < body.Length;
        var quotedStart = current.Length;
        while (hasQuotedHistory
            && quotedStart < body.Length
            && (body[quotedStart] == '\r' || body[quotedStart] == '\n'))
        {
            quotedStart++;
        }

        result.Content.Add(new(
            IntakeEvidenceSource.EmailBody,
            $"{sourceLabel}, message body",
            current,
            IntakeSourceLocator.ForMessagePart(
                IntakeMessagePart.CurrentBody,
                hasQuotedHistory
                    ? string.Create(CultureInfo.InvariantCulture, $"chars 0-{current.Length}")
                    : null)));
        if (hasQuotedHistory)
        {
            result.Content.Add(new(
                IntakeEvidenceSource.EmailBody,
                $"{sourceLabel}, quoted history",
                body[quotedStart..],
                IntakeSourceLocator.ForMessagePart(
                    IntakeMessagePart.QuotedHistory,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"chars {quotedStart}-{body.Length}"))));
        }
    }

    private static void AddSenderTransportEvidence(
        string? address,
        IntakeSenderIdentityKind senderIdentityKind,
        string sourceLabel,
        ReadAccumulator result)
    {
        if (!string.IsNullOrWhiteSpace(address))
        {
            result.Transport.Add(new(
                IntakeEvidenceSource.Sender,
                address,
                senderIdentityKind,
                sourceLabel));
        }
    }

    private static bool HasSingleStaffTransportSender(MimeMessage message)
    {
        var addresses = message.From.Mailboxes
            .Select(mailbox => mailbox.Address)
            .Append(message.Sender?.Address)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => address!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return addresses.Length == 1
            && TryGetMailboxDomain(addresses[0], out var domain)
            && string.Equals(domain, StaffTransportDomain, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadInlineForwardedOriginalSender(string body, out string sender)
    {
        sender = string.Empty;
        // MAIL-011: Core owns the forwarded-header shape. Route evidence keeps
        // its own bar on top of it — exactly one forwarded block, carrying
        // exactly one address — because an ambiguous body must not prove a
        // route. The shape and the bar are different rules.
        var matches = StaffForwardBodyCleaner.ForwardedHeaderPattern.Matches(body);
        if (matches.Count != 1)
        {
            return false;
        }

        var fromValue = matches[0].Groups["from"].Value.Trim();
        var mailboxes = StaffForwardBodyCleaner.HeaderAddresses(fromValue);
        if (mailboxes.Count != 1 || !TryGetMailboxDomain(mailboxes[0], out _))
        {
            return false;
        }

        sender = mailboxes[0];
        return true;
    }

    private static bool TryGetMailboxDomain(string address, out string domain)
    {
        domain = string.Empty;
        var separator = address.IndexOf('@');
        if (separator <= 0
            || separator != address.LastIndexOf('@')
            || separator == address.Length - 1
            || address.Any(char.IsWhiteSpace)
            || address.Contains('<')
            || address.Contains('>'))
        {
            return false;
        }

        domain = address[(separator + 1)..];
        return true;
    }

    private static async Task ReadMimeEntityAsync(
        MimeEntity entity,
        string sourceLabel,
        ReadAccumulator result,
        MimeLimitState limits,
        int nestedDepth,
        bool allowAttachedOriginal,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        limits.EntityCount++;
        if (limits.EntityCount > MaximumMimeEntities)
        {
            limits.AddExceededIssueOnce(result, "The email contains more than 128 MIME entities; remaining parts were retained only where already decoded.");
            return;
        }

        if (entity is Multipart multipart)
        {
            foreach (var child in multipart)
            {
                await ReadMimeEntityAsync(
                    child,
                    sourceLabel,
                    result,
                    limits,
                    nestedDepth,
                    allowAttachedOriginal,
                    cancellationToken);
                if (limits.EntityCount > MaximumMimeEntities || limits.DecodedBytes > MaximumDecodedMimeBytes)
                {
                    break;
                }
            }

            return;
        }

        if (entity is MessagePart messagePart)
        {
            if (nestedDepth >= MaximumNestedEmailDepth)
            {
                limits.AddExceededIssueOnce(result, "The email nesting depth exceeds 8; deeper attached messages were not opened.");
                return;
            }

            if (messagePart.Message is null)
            {
                result.Issues.Add(new(
                    "unreadable-email-attachment",
                    $"{sourceLabel} contains an attached email with no readable message body.",
                    IntakeEvidenceSource.EmailBody));
                return;
            }

            await using var nestedBytes = new MemoryStream();
            await messagePart.Message.WriteToAsync(nestedBytes, cancellationToken);
            var nestedPayload = nestedBytes.ToArray();
            result.DecodedLengths[messagePart] = nestedPayload.Length;
            if (!limits.TryAddBytes(nestedPayload.Length, result))
            {
                return;
            }

            var nestedNumber = ++limits.NestedMessageCount;
            var nestedLabel = $"{sourceLabel}, attached email {nestedNumber}";
            var nestedFileName = messagePart.ContentDisposition?.FileName
                ?? messagePart.ContentType.Name
                ?? $"attached-email-{nestedNumber}.eml";
            result.Attachments.Add(new(
                nestedFileName,
                "message/rfc822",
                nestedPayload.Length,
                result.Attachments.Count,
                nestedLabel));
            result.Assets.Add(new(
                nestedLabel,
                nestedFileName,
                "message/rfc822",
                nestedPayload,
                IntakeAssetKind.Attachment,
                IntakeAssetDisposition.Attachment));
            try
            {
                await ReadMessageAsync(
                    messagePart.Message,
                    nestedLabel,
                    result,
                    limits,
                    nestedDepth + 1,
                    allowAttachedOriginal && nestedDepth == 0
                        ? IntakeSenderIdentityKind.AttachedOriginal
                        : null,
                    cancellationToken);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                result.IsIncomplete = true;
                result.Issues.Add(new(
                    "attachment-processing-failure",
                    $"{nestedLabel} could not be completely processed and requires manual sorting.",
                    IntakeEvidenceSource.EmailBody));
            }
            return;
        }

        if (entity is not MimePart part
            || (entity is TextPart && !entity.IsAttachment))
        {
            return;
        }

        var fileName = part.FileName ?? InferFileName(part, limits);
        var format = DetectFormat(fileName, part.ContentType.MimeType);
        var isExplicitAttachment = part.ContentDisposition?.IsAttachment == true;
        var isInlineImage = format == SourceFormat.Image
            && !isExplicitAttachment
            && (part.ContentDisposition?.Disposition.Equals("inline", StringComparison.OrdinalIgnoreCase) == true
                || !string.IsNullOrWhiteSpace(part.ContentId));
        var descriptorOrdinal = result.Attachments.Count;
        var shouldRetain = format is SourceFormat.Pdf
            or SourceFormat.Email
            or SourceFormat.Docx
            or SourceFormat.Image
            or SourceFormat.Doc
            or SourceFormat.Msg;
        if (!shouldRetain || part.Content is null)
        {
            if (!isInlineImage)
            {
                result.Attachments.Add(new(
                    fileName,
                    part.ContentType.MimeType,
                    part.Content?.Stream?.CanSeek == true ? part.Content.Stream.Length : null,
                    descriptorOrdinal));
            }
            return;
        }

        var attachmentNumber = ++limits.AttachmentCount;
        var attachmentLabel = $"{sourceLabel}, attachment {attachmentNumber}: {fileName}";
        if (!isInlineImage)
        {
            result.Attachments.Add(new(
                fileName,
                part.ContentType.MimeType,
                part.Content.Stream?.CanSeek == true ? part.Content.Stream.Length : null,
                descriptorOrdinal,
                attachmentLabel));
        }

        // Decoding never lengthens content: base64 yields three bytes for every
        // four it reads, and the other encodings no more than they read. The
        // size is capped at the decoded-byte limit, which larger content
        // outgrows and then fails.
        int? decodedCapacity = part.Content.Stream is { CanSeek: true } encoded
            ? (int)Math.Min(
                part.Content.Encoding == ContentEncoding.Base64 ? encoded.Length * 3 / 4 : encoded.Length,
                MaximumDecodedMimeBytes)
            : null;
        await using var decoded = new MemoryStream(decodedCapacity ?? 0);
        try
        {
            await part.Content.DecodeToAsync(decoded, cancellationToken);
        }
        catch (Exception exception) when (exception is FormatException or ParseException)
        {
            result.Issues.Add(new(
                "attachment-decode-failure",
                $"{sourceLabel}, attachment {fileName} could not be decoded.",
                IntakeEvidenceSource.FileName));
            return;
        }

        var payload = ContentOf(decoded, decodedCapacity);
        result.DecodedLengths[part] = payload.Length;
        if (!limits.TryAddBytes(payload.Length, result))
        {
            return;
        }

        result.Assets.Add(new(
            attachmentLabel,
            fileName,
            format == SourceFormat.Image
                ? NormalizeImageMediaType(fileName, part.ContentType.MimeType)
                : part.ContentType.MimeType,
            payload,
            isInlineImage ? IntakeAssetKind.InlineImage : IntakeAssetKind.Attachment,
            isInlineImage ? IntakeAssetDisposition.Inline : IntakeAssetDisposition.Attachment));

        try
        {
            await DispatchAsync(
                payload,
                fileName,
                part.ContentType.MimeType,
                attachmentLabel,
                result,
                cancellationToken,
                emailSenderIdentityKind: allowAttachedOriginal && nestedDepth == 0
                    ? IntakeSenderIdentityKind.AttachedOriginal
                    : null);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            result.IsIncomplete = true;
            result.Issues.Add(new(
                "attachment-processing-failure",
                $"{attachmentLabel} could not be completely processed and requires manual sorting.",
                IntakeEvidenceSource.FileName));
        }
    }

    /// <summary>
    /// What was written to <paramref name="buffer"/>. A buffer created at
    /// <paramref name="sizedTo"/> bytes that the content did not outgrow holds
    /// little beyond the content, so the asset is a slice of it and nothing is
    /// copied. A buffer that grew while it was written also holds its growth
    /// slack, which a slice would keep alive with the asset, so it is copied out
    /// at its exact length instead.
    /// </summary>
    private static ReadOnlyMemory<byte> ContentOf(MemoryStream buffer, int? sizedTo) =>
        buffer.Capacity == sizedTo
            ? buffer.GetBuffer().AsMemory(0, (int)buffer.Length)
            : buffer.ToArray();

    private static string InferFileName(MimePart part, MimeLimitState limits)
    {
        var extension = IntakeUploadFilePolicy.ExtensionFor(part.ContentType.MimeType);
        return $"unnamed-part-{limits.EntityCount}{extension}";
    }

    /// <summary>
    /// The display view of the root message: the same reader the local inbox
    /// source uses, so an upload and a polled message retain identical
    /// sender, recipient, body and attachment facts.
    /// </summary>
    private static IntakeEmailSummary ReadRootEmail(
        MimeMessage message,
        IReadOnlyDictionary<MimeEntity, long> decodedLengths)
    {
        var display = LocalEmailDisplayReader.Read(message, decodedLengths);
        return new IntakeEmailSummary(
            display.SenderAddress,
            display.SenderDisplayName,
            display.ToAddresses ?? [],
            display.CcAddresses ?? [],
            display.ReplyToAddresses,
            string.IsNullOrWhiteSpace(display.Subject) ? null : display.Subject,
            string.IsNullOrWhiteSpace(display.Body) ? null : display.Body,
            display.Attachments ?? [],
            display.ThreadIdentity,
            message.Date == DateTimeOffset.MinValue ? null : message.Date,
            ReplyIdentities(message, display.InReplyToIdentities),
            display.HasHtmlBody);
    }

    /// <summary>
    /// The reply identities the classifier reads. A message that carries
    /// In-Reply-To or References but none the display reader could keep (a
    /// malformed or over-long value is dropped) reports null, "could not
    /// tell", never an empty list that would read as carrying neither header.
    /// </summary>
    private static IReadOnlyList<string>? ReplyIdentities(MimeMessage message, IReadOnlyList<string>? identities) =>
        identities is { Count: > 0 } ? identities
        : message.Headers.Contains(HeaderId.InReplyTo) || message.Headers.Contains(HeaderId.References) ? null
        : [];

    private static SourceFormat DetectFormat(string fileName, string mediaType)
    {
        var extension = Path.GetExtension(fileName);
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            return SourceFormat.Pdf;
        }

        if (EmailSourceFormat.IsEmail(fileName, mediaType))
        {
            return SourceFormat.Email;
        }

        if (extension.Equals(".docx", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/vnd.openxmlformats-officedocument.wordprocessingml.document", StringComparison.OrdinalIgnoreCase))
        {
            return SourceFormat.Docx;
        }

        if (extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase))
        {
            return SourceFormat.Image;
        }

        if (extension.Equals(".doc", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/msword", StringComparison.OrdinalIgnoreCase))
        {
            return SourceFormat.Doc;
        }

        if (extension.Equals(".msg", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/vnd.ms-outlook", StringComparison.OrdinalIgnoreCase))
        {
            return SourceFormat.Msg;
        }

        if (extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".mov", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("video/mp4", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("video/quicktime", StringComparison.OrdinalIgnoreCase))
        {
            return SourceFormat.Video;
        }

        return SourceFormat.Unsupported;
    }

    private static string NormalizeImageMediaType(string fileName, string mediaType)
    {
        if (mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(fileName).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(fileName).Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return "image/jpeg";
        }

        return "image/png";
    }

    private static string SourceLabel(string fileName) => $"uploaded {Path.GetFileName(fileName)}";

    private enum SourceFormat
    {
        Unsupported,
        Pdf,
        Email,
        Docx,
        Image,
        Doc,
        Msg,
        Video
    }

    private enum ReadOutcome
    {
        Readable,
        Unsupported,
        TechnicalFailure
    }

    private sealed class ReadAccumulator(
        IReadOnlyList<IntakeTransportEvidence> transport,
        TimeProvider timeProvider)
    {
        public List<IntakeContentFragment> Content { get; } = [];

        public List<IntakeTransportEvidence> Transport { get; } = [.. transport];

        public List<IntakeSourceIssue> Issues { get; } = [];

        public List<IntakeAssetCandidate> Assets { get; } = [];

        public List<IntakeAttachmentDescriptor> Attachments { get; } = [];

        public List<ScannedPdfOcrCandidate> OcrCandidates { get; } = [];

        public List<IntakePdfReading> Pdfs { get; } = [];

        /// <summary>
        /// Set when the walk reaches a Word document the source carries,
        /// before it is opened, as a carried PDF is stated before it is read.
        /// </summary>
        public bool CarriesWordDocument { get; set; }

        public MimeLimitState? MimeLimits { get; set; }

        public PdfLimitState PdfLimits { get; } = new(timeProvider);

        public string? FailureCode { get; set; }

        public string? FailureReason { get; set; }

        public bool IsIncomplete { get; set; }

        public IntakeEmailSummary? RootEmail { get; set; }

        /// <summary>
        /// The decoded length of each attachment part the walk has already
        /// decoded, so the root email's display view does not decode it again.
        /// </summary>
        public Dictionary<MimeEntity, long> DecodedLengths { get; } = [];

        public IntakeSourceReadResult ToResult(
            IntakeSourceReadStatus status,
            string? failureCode = null,
            string? failureReason = null) => new(
                status,
                Content,
                Transport,
                Issues,
                OcrCandidates.Count > 0,
                failureCode,
                failureReason,
                ImageMeasurement.Complete(Assets),
                OcrCandidates,
                IsIncomplete,
                ReaderKey,
                ReaderVersion,
                Attachments,
                RootEmail: RootEmail,
                Pdfs: Pdfs,
                CarriesWordDocument: CarriesWordDocument);
    }

    private sealed class MimeLimitState
    {
        private bool limitIssueAdded;

        public int EntityCount { get; set; }

        public long DecodedBytes { get; private set; }

        public int AttachmentCount { get; set; }

        public int NestedMessageCount { get; set; }

        public bool TryAddBytes(long count, ReadAccumulator result)
        {
            if (DecodedBytes + count > MaximumDecodedMimeBytes)
            {
                DecodedBytes = MaximumDecodedMimeBytes + 1;
                AddExceededIssueOnce(result, "Decoded email attachments exceed 25 MB; remaining parts were not opened.");
                return false;
            }

            DecodedBytes += count;
            return true;
        }

        public void AddExceededIssueOnce(ReadAccumulator result, string reason)
        {
            result.IsIncomplete = true;
            if (limitIssueAdded)
            {
                return;
            }

            limitIssueAdded = true;
            result.Issues.Add(new("intake_limit_exceeded", reason, IntakeEvidenceSource.FileName));
        }
    }

    private sealed record PdfResult(
        IReadOnlyList<PdfPageResult> Pages,
        IReadOnlyList<PdfFormFieldResult> FormFields);

    private sealed record PdfFormFieldResult(
        string Name,
        string Value,
        int? Page,
        string? Region);

    /// <param name="RequiresOcr">The page is a scanned document page: its text comes from OCR.</param>
    /// <param name="IsPhotographPage">The page is a photograph that fills the page: an image page, not a text page.</param>
    private sealed record PdfPageResult(
        int Number,
        string? Text,
        bool HasInsufficientText,
        bool RequiresOcr,
        bool IsPhotographPage);

    private sealed class PdfLimitState(TimeProvider timeProvider)
    {
        private long extractedTextCharacters;
        private int imageObjects;
        private long imageSamplePixels;
        private long extractedImageBytes;
        private long? processingStartedTimestamp;

        public int RemainingImageObjects => MaximumPdfImageObjects - imageObjects;

        public long RemainingImageSamplePixels => MaximumPdfImageSamplePixels - imageSamplePixels;

        /// <summary>An image budget is spent: no further image is extracted from this intake.</summary>
        public bool ImagesStopped { get; private set; }

        public void ThrowIfProcessingDeadlineExceeded()
        {
            var now = timeProvider.GetTimestamp();
            if (processingStartedTimestamp is null)
            {
                processingStartedTimestamp = now;
                return;
            }

            if (timeProvider.GetElapsedTime(processingStartedTimestamp.Value, now) > MaximumPdfProcessingDuration)
            {
                throw new PdfLimitExceededException(
                    "exceeds the safe PDF processing time limit.");
            }
        }

        public void AddTextCharacters(int count)
        {
            if (count > MaximumPdfTextCharacters - extractedTextCharacters)
            {
                throw new PdfLimitExceededException(
                    "expands beyond the safe extracted-text processing limit.");
            }

            extractedTextCharacters += count;
        }

        public bool TryAddImageObjects(int count, string sourceLabel, ReadAccumulator result)
        {
            if (count > MaximumPdfImageObjects - imageObjects)
            {
                StopImages(result, sourceLabel, "contains more than 512 discrete image objects.");
                return false;
            }

            imageObjects += count;
            return true;
        }

        public bool TryAddImageSamplePixels(int width, int height, string sourceLabel, ReadAccumulator result)
        {
            var count = (long)width * height;
            if (count > MaximumPdfImageSamplePixels - imageSamplePixels)
            {
                StopImages(result, sourceLabel, "expands beyond the safe decoded-image pixel limit.");
                return false;
            }

            imageSamplePixels += count;
            return true;
        }

        public bool TryAddExtractedImageBytes(int count, string sourceLabel, ReadAccumulator result)
        {
            if (count > MaximumPdfExtractedImageBytes - extractedImageBytes)
            {
                StopImages(result, sourceLabel, "expands beyond the safe extracted-image processing limit.");
                return false;
            }

            extractedImageBytes += count;
            return true;
        }

        /// <summary>
        /// An image budget stops image extraction only. The text of every
        /// page is still read, and the intake is incomplete, so it never
        /// enters image automation.
        /// </summary>
        private void StopImages(ReadAccumulator result, string sourceLabel, string message)
        {
            result.IsIncomplete = true;
            if (ImagesStopped)
            {
                return;
            }

            ImagesStopped = true;
            result.Issues.Add(new(
                "intake_limit_exceeded",
                $"{sourceLabel} {message}",
                IntakeEvidenceSource.PdfContent));
        }
    }

    private readonly record struct DocxContentRoot(OpenXmlPart Part, OpenXmlElement Root);
    private readonly record struct DocxImagePlacement(ImagePart Part, int Number, bool InHeaderOrFooter);

    private sealed class DocxLimitExceededException : Exception
    {
    }

    private sealed class PdfLimitExceededException(string message) : Exception(message)
    {
    }
}
