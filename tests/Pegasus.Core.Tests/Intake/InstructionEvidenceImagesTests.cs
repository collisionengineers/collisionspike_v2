using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Tests.Intake.ThirdPartyReports;

namespace Pegasus.Core.Tests.Intake;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class InstructionEvidenceImagesTests
{
    [Fact]
    public void SelectsEveryRetainedPhotographAndNoDocument()
    {
        // Retention already applied the photograph rule, so every retained
        // JPEG or PNG is selected, inline ones included; documents are not.
        var attachedPhoto = Asset(IntakeAssetKind.Attachment, "image/jpeg", 90_000, "AA", "a-damage.jpg");
        var attachedPdf = Asset(IntakeAssetKind.Attachment, "application/pdf", 90_000, "BB", "b-report.pdf");
        var embeddedPhoto = Asset(IntakeAssetKind.EmbeddedImage, "image/jpeg", 60_000, "CC", "c-page-1-image-1.jpg");
        var inlinePhoto = Asset(IntakeAssetKind.InlineImage, "image/png", 90_000, "EE", "d-image001.png");
        var source = Asset(IntakeAssetKind.Source, "message/rfc822", 90_000, "FF");

        var selected = InstructionEvidenceImages.Select(
            [source, inlinePhoto, embeddedPhoto, attachedPdf, attachedPhoto]);

        Assert.Equal([attachedPhoto.Id, embeddedPhoto.Id, inlinePhoto.Id], selected.Select(item => item.Id));
    }

    [Fact]
    public void DirectImageSourcesAndPdfPhotographsAreSelectedWithoutTheirPdfSource()
    {
        var directPhoto = Asset(IntakeAssetKind.Source, "image/jpeg", 90_000, "direct", "vehicle.jpg");
        var pdfSource = Asset(IntakeAssetKind.Source, "application/pdf", 90_000, "pdf", "images.pdf");
        var embeddedPhoto = Asset(IntakeAssetKind.EmbeddedImage, "image/jpeg", 90_000, "photo", "page-1-image-2.jpg");

        var selected = InstructionEvidenceImages.Select([directPhoto, pdfSource, embeddedPhoto]);

        Assert.Equal([directPhoto.Id, embeddedPhoto.Id], selected.Select(item => item.Id));
    }

    /// <summary>
    /// Operator, 26 October 2026: attached, inline and embedded images are
    /// judged by one rule, so a small attached logo is dropped and a phone
    /// photograph sent inline is kept. A document attachment is always kept.
    /// An inline image meets the stricter bar, so the same 540x302
    /// advert is a photograph attached and signature art inline.
    /// </summary>
    [Theory]
    [InlineData("pdf", IntakeAssetKind.Attachment, "application/pdf", null, null, true)]
    [InlineData("attached photo", IntakeAssetKind.Attachment, "image/jpeg", 4032, 3024, true)]
    [InlineData("attached logo", IntakeAssetKind.Attachment, "image/png", 20, 20, false)]
    [InlineData("inline photo", IntakeAssetKind.InlineImage, "image/jpeg", 4080, 3060, true)]
    [InlineData("inline logo", IntakeAssetKind.InlineImage, "image/png", 90, 63, false)]
    [InlineData("inline phone photo", IntakeAssetKind.InlineImage, "image/jpeg", 1200, 1600, true)]
    [InlineData("inline small photo", IntakeAssetKind.InlineImage, "image/jpeg", 480, 640, true)]
    [InlineData("inline phone screenshot", IntakeAssetKind.InlineImage, "image/png", 1179, 2556, true)]
    [InlineData("inline signature logo", IntakeAssetKind.InlineImage, "image/jpeg", 200, 200, false)]
    [InlineData("inline signature banner", IntakeAssetKind.InlineImage, "image/jpeg", 400, 200, false)]
    [InlineData("inline signature advert", IntakeAssetKind.InlineImage, "image/jpeg", 540, 302, false)]
    [InlineData("inline wide banner", IntakeAssetKind.InlineImage, "image/jpeg", 3319, 1181, false)]
    [InlineData("attached advert", IntakeAssetKind.Attachment, "image/jpeg", 540, 302, true)]
    [InlineData("inline document", IntakeAssetKind.InlineImage, "application/pdf", null, null, false)]
    [InlineData("embedded photo", IntakeAssetKind.EmbeddedImage, "image/jpeg", 547, 650, true)]
    [InlineData("embedded banner", IntakeAssetKind.EmbeddedImage, "image/png", 1990, 437, false)]
    [InlineData("embedded document", IntakeAssetKind.EmbeddedImage, "application/pdf", null, null, false)]
    public void EveryImageIsJudgedByTheSamePhotographRule(
        string shape,
        IntakeAssetKind kind,
        string mediaType,
        int? width,
        int? height,
        bool retained)
    {
        _ = shape;
        var candidate = Candidate(kind, mediaType, 30_000, width, height);

        Assert.Equal(retained, InstructionEvidenceImages.IsRetentionCandidate(candidate));
    }

    /// <summary>
    /// An image inline in an e-mail body is
    /// held to a stricter bar, because signature art is sent inline. U74's
    /// body-shop banners measured 400x200 and 540x302, and the narrowest
    /// genuine inline photograph on the test instance 480x640.
    /// </summary>
    [Fact]
    public void AnInlineImageHasItsOwnBoundaries()
    {
        Assert.True(InstructionEvidenceImages.IsRetentionCandidate(
            Candidate(IntakeAssetKind.InlineImage, "image/jpeg", 30_000, 400, 999)));
        Assert.False(InstructionEvidenceImages.IsRetentionCandidate(
            Candidate(IntakeAssetKind.InlineImage, "image/jpeg", 30_000, 399, 532)));
        Assert.True(InstructionEvidenceImages.IsRetentionCandidate(
            Candidate(IntakeAssetKind.InlineImage, "image/jpeg", 30_000, 1000, 2499)));
        Assert.False(InstructionEvidenceImages.IsRetentionCandidate(
            Candidate(IntakeAssetKind.InlineImage, "image/jpeg", 30_000, 1000, 2500)));
        Assert.True(InstructionEvidenceImages.IsRetentionCandidate(
            Candidate(IntakeAssetKind.InlineImage, "image/jpeg", 30_000, null, null)));
    }

    /// <summary>
    /// U74 on the test instance, "M500ULD" (9 November 2026): a body shop's
    /// chaser whose only images are its signature, sent inline at these
    /// sizes. Retention keeps none, so the e-mail is not image material and
    /// waits in No Case Found rather than becoming Unidentified.
    /// </summary>
    [Fact]
    public void ASignatureSentInlineRetainsNoPhotograph()
    {
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [],
            [],
            [],
            false,
            Assets:
            [
                Candidate(IntakeAssetKind.InlineImage, "image/png", 9_542, 420, 174),
                Candidate(IntakeAssetKind.InlineImage, "image/png", 10_806, 150, 78),
                Candidate(IntakeAssetKind.InlineImage, "image/jpeg", 16_139, 540, 189),
                Candidate(IntakeAssetKind.InlineImage, "image/jpeg", 32_903, 540, 302),
                Candidate(IntakeAssetKind.InlineImage, "image/jpeg", 19_276, 400, 200)
            ]);

        Assert.Empty(RetentionCandidates(read));
    }

    [Fact]
    public void TheShortestSideIsABoundaryNotAGuess()
    {
        var atFloor = Candidate(IntakeAssetKind.EmbeddedImage, "image/jpeg", 9_000, 200, 267);
        var underFloor = Candidate(IntakeAssetKind.EmbeddedImage, "image/jpeg", 9_000, 199, 265);

        Assert.True(InstructionEvidenceImages.IsRetentionCandidate(atFloor));
        Assert.False(InstructionEvidenceImages.IsRetentionCandidate(underFloor));
    }

    /// <summary>
    /// a.QDOS26120's "1_Images-V1.pdf", at its measured sizes: five 576x768
    /// damage photographs of 22–33 KB across three pages, which a 40 KB floor
    /// dropped, beside banners and a logo placed on every page.
    /// </summary>
    [Fact]
    public void SmallFilePhotographsInAnImagesPdfAreKeptAndItsArtIsNot()
    {
        const string pdfLabel = "1_Images-V1.pdf";
        var banner = new byte[27_000];
        var logo = new byte[10_000];
        int[] photographBytes = [29_131, 27_345, 22_160, 33_078, 30_575];
        var art = Enumerable.Range(1, 3).SelectMany(page => new[]
        {
            PdfImage(pdfLabel, page, 1, banner, 2481, 480),
            PdfImage(pdfLabel, page, 2, logo, 320, 214)
        });
        var photographs = photographBytes
            .Select((bytes, index) => PdfImage(pdfLabel, (index / 2) + 1, (index % 2) + 3, new byte[bytes], 576, 768))
            .ToArray();
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [],
            [],
            [],
            false,
            Assets: [.. art, .. photographs],
            Pdfs: [new(pdfLabel, IsRoot: true, 3, HasTextLayer: true)]);

        Assert.Equal(photographs, RetentionCandidates(read));
    }

    [Fact]
    public void RetentionIsTheOneGateSoSelectionKeepsWhatItRetained()
    {
        // Selection does not judge size or shape a second time: whatever
        // retention stored as a photograph is shown.
        var retainedEarlier = Asset(
            IntakeAssetKind.EmbeddedImage, "image/jpeg", 30_236, "AA", "page-3-image-1.jpg", width: 2400, height: 800);

        var only = Assert.Single(InstructionEvidenceImages.Select([retainedEarlier]));
        Assert.Equal(retainedEarlier.Id, only.Id);
    }

    [Fact]
    public void ACapturePdfKeepsEveryPhotographOnItsImagesPageAndNoPageFurniture()
    {
        var mail = VehicleCaptureSamples.Mail();

        var retained = RetentionCandidates(mail);

        // The 1016x565 logo is photograph-sized but is not on the images page;
        // the 70x65 icon on the images page is under the photograph floor.
        Assert.Equal(
            [
                VehicleCaptureSamples.PdfLabel,
                VehicleCaptureSamples.ImageLabel(3, 1),
                VehicleCaptureSamples.ImageLabel(3, 2),
                VehicleCaptureSamples.ImageLabel(3, 3)
            ],
            retained.Select(candidate => candidate.SourceLabel));
    }

    [Fact]
    public void APdfThatIsNotACaptureKeepsTheGenericRule()
    {
        var mail = VehicleCaptureSamples.Mail();
        var notCapture = mail with
        {
            Content = [.. mail.Content.Where(fragment => !fragment.SourceLabel.EndsWith(", page 3", StringComparison.Ordinal))]
        };

        var retained = RetentionCandidates(notCapture);

        Assert.Equal(
            [
                VehicleCaptureSamples.PdfLabel,
                VehicleCaptureSamples.ImageLabel(1, 1),
                VehicleCaptureSamples.ImageLabel(3, 1),
                VehicleCaptureSamples.ImageLabel(3, 2),
                VehicleCaptureSamples.ImageLabel(3, 3)
            ],
            retained.Select(candidate => candidate.SourceLabel));
    }

    [Fact]
    public void AWidePhotographInACapturePdfIsNotRetained()
    {
        // The capture page restriction sits on top of the photograph rule, so
        // a banner-shaped image is never stored only to be hidden later.
        var mail = VehicleCaptureSamples.Mail();
        var wide = mail with
        {
            Assets = [.. mail.AssetCandidates.Select(candidate =>
                candidate.SourceLabel == VehicleCaptureSamples.ImageLabel(3, 1)
                    ? candidate with { WidthPixels = 2400, HeightPixels = 800 }
                    : candidate)]
        };

        var retained = RetentionCandidates(wide);

        Assert.DoesNotContain(retained, candidate => candidate.SourceLabel == VehicleCaptureSamples.ImageLabel(3, 1));
    }

    /// <summary>
    /// Operator, 22 October 2026: an image on every page of a PDF of two or
    /// more pages is letterhead art, beside the photograph size and shape.
    /// The 898x437 logo passes both. A photograph on one page of the same PDF
    /// is kept, and a PDF whose page count was not stated keeps its images.
    /// </summary>
    [Theory]
    [InlineData("two-page", 2, new[] { 1, 2 }, false)]
    [InlineData("ten-page", 10, new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, false)]
    [InlineData("nine-of-ten", 10, new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, true)]
    [InlineData("one-of-ten", 10, new[] { 4 }, true)]
    [InlineData("single-page", 1, new[] { 1 }, true)]
    [InlineData("unknown-count", 0, new[] { 1, 2 }, true)]
    public void AnImageOnEveryPageOfAPdfIsLetterheadArt(
        string shape,
        int pageCount,
        int[] pages,
        bool retained)
    {
        _ = shape;
        const string pdfLabel = "uploaded report.pdf";
        var logo = new byte[60_000];
        var placements = pages.Select(page => new IntakeAssetCandidate(
            $"{pdfLabel}, page {page}, image 1",
            $"page-{page}-image-1.png",
            "image/png",
            logo,
            IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded,
            page,
            WidthPixels: 898,
            HeightPixels: 437));
        var photograph = new IntakeAssetCandidate(
            $"{pdfLabel}, page 1, image 2",
            "page-1-image-2.jpg",
            "image/jpeg",
            new byte[90_000],
            IntakeAssetKind.EmbeddedImage,
            IntakeAssetDisposition.Embedded,
            1,
            WidthPixels: 547,
            HeightPixels: 650);
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [],
            [],
            [],
            false,
            Assets: [.. placements, photograph],
            Pdfs: pageCount == 0 ? [] : [new(pdfLabel, IsRoot: true, pageCount, HasTextLayer: true)]);

        var kept = RetentionCandidates(read);

        Assert.Contains(photograph, kept);
        Assert.Equal(retained ? pages.Length + 1 : 1, kept.Length);
    }

    /// <summary>
    /// U76 on the hosted test instance: an
    /// instruction letter sent as a .docx whose header lays a 1112x1414
    /// letterhead behind the text. The size rule keeps that shape, so where
    /// the document places it decides: a picture in a header or footer is
    /// letterhead art, and the same picture in the body is judged by its
    /// shape and kept.
    /// </summary>
    [Fact]
    public void APictureInAWordHeaderOrFooterIsLetterheadArt()
    {
        const string wordLabel = "uploaded mail.eml, attachment 2: Instructing_Repairer.docx";
        var letterhead = WordImage(wordLabel, 1, 1112, 1414, inHeaderOrFooter: true);
        var footerBanner = WordImage(wordLabel, 2, 800, 600, inHeaderOrFooter: true);
        var bodyPhotograph = WordImage(wordLabel, 3, 1112, 1414, inHeaderOrFooter: false);
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [],
            [],
            [],
            false,
            Assets: [letterhead, footerBanner, bodyPhotograph],
            CarriesWordDocument: true);

        Assert.Same(bodyPhotograph, Assert.Single(RetentionCandidates(read)));
    }

    [Fact]
    public void OnePhotographCarriedTwiceAppearsOncePreferringTheAttachedCopy()
    {
        var attached = Asset(IntakeAssetKind.Attachment, "image/jpeg", 90_000, "AA", "damage.jpg");
        var embeddedCopy = Asset(IntakeAssetKind.EmbeddedImage, "image/jpeg", 90_000, "aa", "page-1-image-1.jpg");
        var repeatedAcrossPages = Asset(IntakeAssetKind.EmbeddedImage, "image/jpeg", 90_000, "aa", "page-2-image-1.jpg");

        var selected = InstructionEvidenceImages.Select(
            [embeddedCopy, repeatedAcrossPages, attached]);

        var only = Assert.Single(selected);
        Assert.Equal(attached.Id, only.Id);
    }

    [Fact]
    public void QdosTwentySixZeroZeroEightsLetterheadBannersAreNotEvidence()
    {
        // Measured from production. The operator reported the first two
        // images as signatures/logos. These are those two, at their real
        // sizes and dimensions, beside one of the nine genuine photographs
        // from the same receipt. Both banners are large files and one of them
        // is a JPEG, so neither size nor format tells them apart; the shape does.
        var pngBanner = Candidate(IntakeAssetKind.EmbeddedImage, "image/png", 110_783, 1990, 437);
        var jpegBanner = Candidate(IntakeAssetKind.EmbeddedImage, "image/jpeg", 77_972, 2214, 248);
        var photograph = Candidate(IntakeAssetKind.EmbeddedImage, "image/jpeg", 156_740, 709, 646);

        Assert.False(InstructionEvidenceImages.IsRetentionCandidate(pngBanner));
        Assert.False(InstructionEvidenceImages.IsRetentionCandidate(jpegBanner));
        Assert.True(InstructionEvidenceImages.IsRetentionCandidate(photograph));
    }

    [Fact]
    public void OnlyAConfirmedPhotographIsServed()
    {
        // The receipt carried it, so completeness sees it; the tile has nothing
        // behind it until custody confirms the bytes, so the gallery does not.
        var confirmed = Asset(IntakeAssetKind.Attachment, "image/jpeg", 90_000, "aa", "one.jpg")
            with { CustodyState = IncomingArtifactCustodyState.Confirmed };
        var pending = Asset(IntakeAssetKind.Attachment, "image/jpeg", 90_000, "bb", "two.jpg")
            with { CustodyState = IncomingArtifactCustodyState.Pending };
        var refused = Asset(IntakeAssetKind.Attachment, "image/jpeg", 90_000, "cc", "three.jpg")
            with { CustodyState = IncomingArtifactCustodyState.Failed };
        var unknown = Asset(IntakeAssetKind.Attachment, "image/jpeg", 90_000, "dd", "four.jpg");

        var all = InstructionEvidenceImages.Select([confirmed, pending, refused, unknown]);
        var servable = InstructionEvidenceImages.Servable([confirmed, pending, refused, unknown]);

        Assert.Equal(4, all.Count);
        Assert.Equal(["one.jpg"], servable.Select(asset => asset.FileName));
    }

    [Fact]
    public void AnImageWithNoRecordedDimensionsIsStillAdmitted()
    {
        // Failing open is deliberate: losing a genuine photograph is the
        // worse of the two errors. The reader measures every image that decodes.
        var unmeasured = Candidate(IntakeAssetKind.Attachment, "image/jpeg", 90_000);

        Assert.True(InstructionEvidenceImages.IsRetentionCandidate(unmeasured));
    }

    [Fact]
    public void SvgAndOtherUnsupportedImageMediaNeverBecomeEvidencePhotographs()
    {
        var svg = Asset(IntakeAssetKind.Attachment, "image/svg+xml", 90_000, "svg");
        var gif = Asset(IntakeAssetKind.EmbeddedImage, "image/gif", 90_000, "gif");
        var photograph = Asset(IntakeAssetKind.Attachment, "image/jpeg", 90_000, "jpeg");

        var selected = InstructionEvidenceImages.Select([svg, gif, photograph]);

        Assert.Equal([photograph.Id], selected.Select(asset => asset.Id));
        Assert.False(InstructionEvidenceImages.IsImage("image/svg+xml"));
        Assert.False(InstructionEvidenceImages.IsImage("image/gif"));
    }

    // ---- A05: exact metadata and authorization at the stream boundary ----

    /// <summary>
    /// A connector is told exactly what it is about to fetch — identity, size,
    /// hash, and which receipt version the answer belongs to — and is told none
    /// of it without the right to read the bytes themselves.
    /// </summary>
    [Fact]
    public async Task SourceMetadataNamesTheExactFileAndCarriesNoStorageKey()
    {
        var harness = new DownloadHarness();

        var metadata = (await new GetIntakeSourceMetadata(harness.Receipts).ExecuteAsync(
            new(harness.Receipt.Id, StaffActor)))?.Metadata;

        Assert.NotNull(metadata);
        Assert.Equal(harness.Receipt.Id, metadata!.ReceiptId);
        Assert.Equal(harness.Receipt.Version, metadata.ReceiptVersion);
        Assert.Equal(harness.SourceAsset.Id, metadata.AssetId);
        Assert.Equal("instruction.pdf", metadata.FileName);
        Assert.Equal("application/pdf", metadata.MediaType);
        Assert.Equal(DownloadHarness.SourceBytes.Length, metadata.ContentLength);
        Assert.Equal(DownloadHarness.SourceHash, metadata.Sha256);
        Assert.Equal(0, metadata.Occurrence);

        // Nothing on the record names a storage location: a connector holding
        // one could read the artifact store outside every check on this
        // boundary, and keep reading it after the receipt moved on.
        Assert.DoesNotContain(
            "storage",
            System.Text.Json.JsonSerializer.Serialize(metadata),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MetadataAndBytesRefuseTheSameActorsAtTheSameBoundary()
    {
        var harness = new DownloadHarness();
        ActionActor[] forbidden =
        [
            ActionActor.SystemWorker("intake-processing"),
            ActionActor.Principal(Guid.NewGuid())
        ];

        foreach (var actor in forbidden)
        {
            await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
                new GetIntakeSourceMetadata(harness.Receipts).ExecuteAsync(
                    new(harness.Receipt.Id, actor)));
            await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
                harness.Download().ExecuteAsync(
                    new(harness.Receipt.Id, harness.SourceAsset.Id, actor)));
        }
    }

    /// <summary>
    /// The Automation Actor is the connector's identity. The architecture (docs/architecture.md) grants it the
    /// ordinary operational casework surface, which is exactly this boundary.
    /// </summary>
    [Fact]
    public async Task TheAutomationActorMayReadMetadataAndBytes()
    {
        var harness = new DownloadHarness();
        var connector = ActionActor.Automation("intake-connector");

        Assert.NotNull(await new GetIntakeSourceMetadata(harness.Receipts).ExecuteAsync(
            new(harness.Receipt.Id, connector)));
        var download = await harness.Download().ExecuteAsync(
            new(harness.Receipt.Id, harness.SourceAsset.Id, connector));
        Assert.Equal(DownloadHarness.SourceHash, download!.Sha256);
    }

    /// <summary>
    /// An inline download reads the metadata first. The bytes are then served
    /// from the receipt that read returned, so the receipt graph is read once.
    /// </summary>
    [Fact]
    public async Task AnAuthorizedSourceIsServedWithoutReadingTheReceiptAgain()
    {
        var harness = new DownloadHarness();
        var reader = new RecordingLogicalReader();

        var authorized = await new GetIntakeSourceMetadata(harness.Receipts).ExecuteAsync(
            new(harness.Receipt.Id, StaffActor));
        var download = await new DownloadIntakeSource(harness.Receipts, reader)
            .ExecuteAsync(authorized!, StaffActor);

        Assert.Equal(1, harness.Receipts.ReceiptReads);
        Assert.Equal(DownloadHarness.SourceHash, download.Sha256);
        Assert.Equal(authorized!.Metadata.Sha256, download.Sha256, ignoreCase: true);
        var request = Assert.Single(reader.Requests);
        Assert.Equal(harness.SourceAsset.Id, request.IntakeAssetId);
        Assert.Equal(harness.Receipt.Id, request.IntakeReceiptId);
    }

    [Fact]
    public async Task AnAuthorizedSourceIsRefusedToAnActorWithoutTheRight()
    {
        var harness = new DownloadHarness();
        var authorized = await new GetIntakeSourceMetadata(harness.Receipts).ExecuteAsync(
            new(harness.Receipt.Id, StaffActor));

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new DownloadIntakeSource(harness.Receipts, new RecordingLogicalReader())
                .ExecuteAsync(authorized!, ActionActor.Principal(Guid.NewGuid())));
    }

    [Fact]
    public async Task BytesAreServedThroughTheLogicalReaderWhenItIsComposed()
    {
        var harness = new DownloadHarness();
        var reader = new RecordingLogicalReader();

        var download = await harness.Download(reader).ExecuteAsync(
            new(harness.Receipt.Id, harness.SourceAsset.Id, StaffActor));

        Assert.Equal(DownloadHarness.SourceHash, download!.Sha256);
        Assert.Equal(0, harness.Artifacts.Reads);
        var request = Assert.Single(reader.Requests);
        Assert.Equal(harness.SourceAsset.Id, request.IntakeAssetId);
        Assert.Equal(harness.Receipt.Id, request.IntakeReceiptId);
        Assert.Equal(DownloadHarness.SourceHash, request.ExpectedSha256);
        Assert.Equal(DownloadHarness.SourceBytes.Length, request.ExpectedContentLength);
    }

    [Fact]
    public async Task ContentThatDoesNotMatchTheRecordedHashIsRefused()
    {
        var harness = new DownloadHarness();
        harness.Artifacts.Corrupt = true;

        await Assert.ThrowsAsync<IntakeArtifactIntegrityException>(() =>
            harness.Download().ExecuteAsync(
                new(harness.Receipt.Id, harness.SourceAsset.Id, StaffActor)));
    }

    [Fact]
    public async Task AnAssetOfAnotherReceiptIsNeverServedUnderThisOne()
    {
        var harness = new DownloadHarness();

        Assert.Null(await harness.Download().ExecuteAsync(
            new(harness.Receipt.Id, Guid.NewGuid(), StaffActor)));
        Assert.Null(await harness.Download().ExecuteAsync(
            new(Guid.NewGuid(), harness.SourceAsset.Id, StaffActor)));
    }

    /// <summary>
    /// One asset is read on its own: the receipt's whole aggregate (drafts,
    /// decisions and evidence) is not loaded to find it.
    /// </summary>
    [Fact]
    public async Task OneAssetIsReadWithoutLoadingTheReceiptAggregate()
    {
        var harness = new DownloadHarness();

        var artifactRead = await harness.Download().ExecuteAsync(
            new(harness.Receipt.Id, harness.SourceAsset.Id, StaffActor));
        var logicalRead = await harness.Download(new RecordingLogicalReader()).ExecuteAsync(
            new(harness.Receipt.Id, harness.SourceAsset.Id, StaffActor));

        Assert.Equal(DownloadHarness.SourceHash, artifactRead!.Sha256);
        Assert.Equal(DownloadHarness.SourceHash, logicalRead!.Sha256);
        Assert.Equal(2, harness.Receipts.AssetReads);
        Assert.Equal(0, harness.Receipts.ReceiptReads);
    }

    /// <summary>
    /// The read fills one array sized from the recorded length and hands that
    /// array on, so the answer is not a second copy of the file.
    /// </summary>
    [Fact]
    public async Task ThroughTheLogicalReaderTheBytesAreTheOneArrayTheReadFilled()
    {
        var harness = new DownloadHarness();

        var download = await harness.Download(new RecordingLogicalReader()).ExecuteAsync(
            new(harness.Receipt.Id, harness.SourceAsset.Id, StaffActor));

        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(download!.Content, out var segment));
        Assert.Equal(0, segment.Offset);
        Assert.Equal(DownloadHarness.SourceBytes.Length, segment.Array!.Length);
        Assert.Equal(DownloadHarness.SourceBytes.Length, download.ContentLength);
        Assert.Equal(DownloadHarness.SourceBytes, download.Content.ToArray());
    }

    [Fact]
    public async Task ALogicalReadOfAnotherLengthThanRecordedIsRefused()
    {
        var harness = new DownloadHarness();

        await Assert.ThrowsAsync<IntakeArtifactIntegrityException>(() =>
            harness.Download(new RecordingLogicalReader(Encoding.UTF8.GetBytes("QDOS")))
                .ExecuteAsync(new(harness.Receipt.Id, harness.SourceAsset.Id, StaffActor)));
        await Assert.ThrowsAsync<IntakeArtifactIntegrityException>(() =>
            harness.Download(new RecordingLogicalReader([.. DownloadHarness.SourceBytes, .. DownloadHarness.SourceBytes]))
                .ExecuteAsync(new(harness.Receipt.Id, harness.SourceAsset.Id, StaffActor)));
    }

    private static readonly ActionActor StaffActor =
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

    private sealed class DownloadHarness
    {
        public static readonly byte[] SourceBytes = Encoding.UTF8.GetBytes("QDOS instruction");
        public static readonly string SourceHash =
            Convert.ToHexString(SHA256.HashData(SourceBytes));
        private static readonly byte[] AttachmentBytes = Encoding.UTF8.GetBytes("photo");
        private static readonly string AttachmentHash =
            Convert.ToHexString(SHA256.HashData(AttachmentBytes));

        public DownloadHarness()
        {
            SourceAsset = new(
                Guid.NewGuid(),
                "uploaded instruction.pdf",
                "instruction.pdf",
                "application/pdf",
                IntakeAssetKind.Source,
                IntakeAssetDisposition.Source,
                SourceBytes.Length,
                SourceHash,
                "storage/source",
                null, null, null, null);
            AttachmentAsset = new(
                Guid.NewGuid(),
                "uploaded instruction.pdf, attachment 1: photo.jpg",
                "photo.jpg",
                "image/jpeg",
                IntakeAssetKind.Attachment,
                IntakeAssetDisposition.Attachment,
                AttachmentBytes.Length,
                AttachmentHash,
                "storage/photo",
                null, null, null, null);
            Receipt = BuildReceipt([SourceAsset, AttachmentAsset]);
            Receipts = new FakeReceiptQueries(Receipt);
            Artifacts = new FakeArtifactStore(new()
            {
                ["storage/source"] = SourceBytes,
                ["storage/photo"] = AttachmentBytes
            });
        }

        public IntakeAssetRecord SourceAsset { get; }

        public IntakeAssetRecord AttachmentAsset { get; }

        public IntakeReceipt Receipt { get; }

        public FakeReceiptQueries Receipts { get; }

        public FakeArtifactStore Artifacts { get; }

        public DownloadIntakeAsset Download(IReadLogicalDocumentVersion? reader = null) =>
            new(Receipts, Artifacts, reader);

        private static IntakeReceipt BuildReceipt(IntakeAssetRecord[] assets) =>
            new(
                Guid.NewGuid(),
                "instruction.pdf",
                "application/pdf",
                SourceBytes.Length,
                SourceHash,
                new IntakeSourceIdentity(
                    IntakeSourceChannel.ManualUpload,
                    Guid.NewGuid().ToString("N")),
                DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch,
                IntakeDecision.NeedsSorting,
                "Recorded by the pipeline.",
                [], [], null, [], null, null, false,
                "intake_source_reader", "1", null, null,
                assets,
                Version: 7);
    }

    /// <param name="served">
    /// What the reader streams; the recorded source bytes unless a test says
    /// the store answered with something else.
    /// </param>
    private sealed class RecordingLogicalReader(byte[]? served = null) : IReadLogicalDocumentVersion
    {
        public List<ReadLogicalDocumentVersionRequest> Requests { get; } = [];

        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new LogicalDocumentContent(
                new MemoryStream(served ?? DownloadHarness.SourceBytes, writable: false),
                null,
                null,
                request.IntakeAssetId,
                DownloadHarness.SourceHash,
                DownloadHarness.SourceBytes.Length,
                "instruction.pdf",
                "application/pdf"));
        }
    }

    private sealed class FakeArtifactStore(Dictionary<string, byte[]> content) : IIntakeArtifactStore
    {
        public bool Corrupt { get; set; }

        public int Reads { get; private set; }

        public Task<string> StoreAsync(
            string contentHash,
            ReadOnlyMemory<byte> value,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(
            string storageKey,
            CancellationToken cancellationToken)
        {
            Reads++;
            if (!content.TryGetValue(storageKey, out var bytes))
            {
                return Task.FromResult<ReadOnlyMemory<byte>?>(null);
            }

            return Task.FromResult<ReadOnlyMemory<byte>?>(
                Corrupt ? Encoding.UTF8.GetBytes("tampered") : bytes);
        }

        public Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId,
            string contentHash,
            Stream content,
            long contentLength,
            DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");
    }

    private sealed class FakeReceiptQueries(IntakeReceipt receipt) : IIntakeReceiptQueries
    {
        /// <summary>How many times the whole receipt aggregate was read.</summary>
        public int ReceiptReads { get; private set; }

        /// <summary>How many times one asset was read on its own.</summary>
        public int AssetReads { get; private set; }

        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken)
        {
            ReceiptReads++;
            return Task.FromResult(id == receipt.Id ? receipt : null);
        }

        public Task<IntakeAssetRecord?> GetAssetAsync(
            Guid receiptId,
            Guid assetId,
            CancellationToken cancellationToken)
        {
            AssetReads++;
            return Task.FromResult(
                receiptId == receipt.Id
                    ? receipt.AssetRecords.SingleOrDefault(asset => asset.Id == assetId)
                    : null);
        }
    }

    private static IntakeAssetRecord Asset(
        IntakeAssetKind kind,
        string mediaType,
        long contentLength,
        string hash,
        string fileName = "asset.bin",
        int? width = null,
        int? height = null) => new(
        Guid.NewGuid(),
        "test",
        fileName,
        mediaType,
        kind,
        kind switch
        {
            IntakeAssetKind.Source => IntakeAssetDisposition.Source,
            IntakeAssetKind.Attachment => IntakeAssetDisposition.Attachment,
            IntakeAssetKind.InlineImage => IntakeAssetDisposition.Inline,
            _ => IntakeAssetDisposition.Embedded
        },
        contentLength,
        hash,
        $"storage/{hash}",
        null,
        null,
        width,
        height);

    /// <summary>Retention over a reading, with the capture designation intake computes once for it.</summary>
    private static IntakeAssetCandidate[] RetentionCandidates(IntakeSourceReadResult read) =>
        InstructionEvidenceImages.RetentionCandidates(read, VehicleCaptureImages.Designate(read)).ToArray();

    private static IntakeAssetCandidate Candidate(
        IntakeAssetKind kind,
        string mediaType,
        int contentLength,
        int? width = null,
        int? height = null) => new(
        "test",
        "asset.bin",
        mediaType,
        new byte[contentLength],
        kind,
        kind switch
        {
            IntakeAssetKind.Attachment => IntakeAssetDisposition.Attachment,
            IntakeAssetKind.InlineImage => IntakeAssetDisposition.Inline,
            _ => IntakeAssetDisposition.Embedded
        },
        WidthPixels: width,
        HeightPixels: height);

    private static IntakeAssetCandidate WordImage(
        string wordLabel,
        int image,
        int width,
        int height,
        bool inHeaderOrFooter) => new(
        $"{wordLabel}, embedded image {image}",
        $"image{image}.png",
        "image/png",
        new byte[60_000 + image],
        IntakeAssetKind.EmbeddedImage,
        IntakeAssetDisposition.Embedded,
        WidthPixels: width,
        HeightPixels: height,
        InHeaderOrFooter: inHeaderOrFooter);

    private static IntakeAssetCandidate PdfImage(
        string pdfLabel,
        int page,
        int image,
        byte[] content,
        int width,
        int height) => new(
        $"{pdfLabel}, page {page}, image {image}",
        $"page-{page}-image-{image}.jpg",
        "image/jpeg",
        content,
        IntakeAssetKind.EmbeddedImage,
        IntakeAssetDisposition.Embedded,
        page,
        WidthPixels: width,
        HeightPixels: height);
}
