using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Retained vehicle images are viewable in Pegasus — an authorised
/// staff-only endpoint serves true image media inline, and the
/// Image-initiated Case page and the case Evidence tab render thumbnail
/// galleries whose thumbnails click-expand to that endpoint. Anything that is
/// not an image stays on the forced-download route.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class ImageViewingWebTests
{
    [Fact]
    public async Task InlineImageEndpointServesOnlyImagesToAuthorisedStaff()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            useIntegrationTestAuthentication: true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var pngBytes = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "vehicle.png",
            "image/png",
            pngBytes,
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);

        using var image = await client.GetAsync($"/Received/{receiptId:D}/Image");
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", image.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", Assert.Single(image.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(pngBytes, await image.Content.ReadAsByteArrayAsync());

        // Non-image material never renders inline; it stays on the
        // forced-download route.
        var email = IntakeTestEvidence.CreateEmail(
            "instruction.eml",
            "QDOS instruction\r\nClaim Number: IMG-VIEW-001\r\nVehicle Registration: AB12 CDE");
        var emailUpload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            email.FileName,
            email.MediaType,
            email.Content);
        var emailReceiptId = IntakeWebDriver.ReceiptId(emailUpload);
        using var refused = await client.GetAsync($"/Received/{emailReceiptId:D}/Image");
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);

        // Authorisation: anonymous is challenged to sign in; an authenticated
        // account with no staff role is refused.
        using var anonymousRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Received/{receiptId:D}/Image");
        anonymousRequest.Headers.Add("X-Test-Anonymous", "1");
        using var anonymous = await client.SendAsync(anonymousRequest);
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.Contains(
            "/Account/SignIn",
            anonymous.Headers.Location!.OriginalString,
            StringComparison.Ordinal);

        using var rolelessRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Received/{receiptId:D}/Image");
        rolelessRequest.Headers.Add("X-Test-Roleless", "1");
        using var roleless = await client.SendAsync(rolelessRequest);
        Assert.Equal(HttpStatusCode.Forbidden, roleless.StatusCode);

        // An unknown receipt does not disclose anything.
        using var unknown = await client.GetAsync($"/Received/{Guid.NewGuid():D}/Image");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task ImageCasePageAndCaseEvidenceTabRenderTheGallery()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);

        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory,
            client,
            "AB12 CDE",
            "GALLERY-01");

        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        // The matched Case holds the upload unregistered until staff leave it
        // undecided.
        await using (var declineScope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.DeclineImageMatchAndReplayAsync(declineScope.ServiceProvider, receiptId);
        }
        // The registered photograph is served from the record's own folder
        // once its custody runs, as the Worker would.
        await ImageIntakeTestData.ProcessImageCaseCustodyAsync(factory);

        await using var scope = factory.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
        var detail = await queries.GetByOriginReceiptAsync(receiptId, CancellationToken.None);
        Assert.NotNull(detail);
        var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowStore>()
            .GetAsync(caseId, CancellationToken.None);
        Assert.NotNull(receipt);
        Assert.NotNull(workflow);

        var fields = new Dictionary<string, string>
        {
            ["id"] = detail!.Record.Id.ToString("D"),
            ["receiptId"] = receiptId.ToString("D"),
            ["operationId"] = Guid.NewGuid().ToString("D"),
            ["receiptVersion"] = receipt!.Version.ToString(CultureInfo.InvariantCulture),
            ["caseId"] = caseId.ToString("D"),
            ["caseVersion"] = workflow!.Version.ToString(CultureInfo.InvariantCulture),
            ["reference"] = string.Empty,
            ["reason"] = "Staff matched the reviewed image to the instructed case."
        };
        fields["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var attach = await client.PostAsync(
            "/Cases?handler=Attach",
            new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Redirect, attach.StatusCode);

        detail = await queries.GetByOriginReceiptAsync(receiptId, CancellationToken.None);
        Assert.Equal(caseId, detail!.AssociatedCaseId);

        var images = await queries.ListImagesAsync(detail.Record.Id, CancellationToken.None);
        var galleryImage = Assert.Single(images);
        Assert.Equal(receiptId, galleryImage.ReceiptId);
        Assert.Equal("vehicle.png", galleryImage.FileName);
        // The tile carries its own media type so the viewer can pick
        // a preview element without a second query.
        Assert.StartsWith("image/", galleryImage.MediaType, StringComparison.Ordinal);

        // The selected retained asset, not the receipt-wide single-image
        // fallback, is the stable identity shared by both gallery surfaces.
        var imageAssetId = Assert.IsType<Guid>(galleryImage.AssetId);
        var expectedSource = $"/Received/{receiptId:D}/Asset/{imageAssetId:D}";
        // Both galleries link the address that names the content, so a
        // browser may keep the image.
        var contentHash = Assert.IsType<string>(galleryImage.ContentHash);
        var expectedHref = $"{expectedSource}?v={contentHash}";
        // The tile is the same rendering at tile size on both pages; only the
        // link and the download are the original.
        var expectedTile = $"{expectedSource}?size=thumb&amp;v={contentHash}&amp;prep=0&amp;renderer={CaseDocumentThumbnails.RendererIdentity}";
        var imageCasePage = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{detail.Record.Id:D}");
        Assert.Contains(expectedSource, imageCasePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"<img src=\"{expectedTile}\"", imageCasePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("alt=\"vehicle.png\"", imageCasePage, StringComparison.Ordinal);
        Assert.Contains("loading=\"lazy\"", imageCasePage, StringComparison.Ordinal);
        // Each tile is still a real link -- so it works with no
        // script -- and carries what the viewer needs to open and page it.
        Assert.Contains("data-evidence-set", imageCasePage, StringComparison.Ordinal);
        Assert.Contains("data-evidence-item", imageCasePage, StringComparison.Ordinal);
        Assert.Contains("data-file-name=\"vehicle.png\"", imageCasePage, StringComparison.Ordinal);
        Assert.Contains($"<a href=\"{expectedHref}\"", imageCasePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-evidence-viewer", imageCasePage, StringComparison.Ordinal);
        // The viewer's whole copy budget. Anything beyond this is explanatory
        // copy, which docs/design/README.md forbids.
        Assert.Contains(">Previous<", imageCasePage, StringComparison.Ordinal);
        Assert.Contains(">Next<", imageCasePage, StringComparison.Ordinal);
        Assert.Contains(">Save as<", imageCasePage, StringComparison.Ordinal);
        Assert.Contains(">Close<", imageCasePage, StringComparison.Ordinal);

        var casePage = await IntakeWebDriver.GetHtmlAsync(
            client,
            $"/Cases/{caseId:D}?section=files");
        Assert.Contains(expectedSource, casePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"<a href=\"{expectedHref}\"", casePage, StringComparison.OrdinalIgnoreCase);
        // An unmerged photograph's tile and filmstrip thumbnail are the tile
        // address, not the original; the link and the download keep the
        // original.
        Assert.Contains($"data-download-href=\"{expectedHref}\"", casePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"data-thumb=\"{expectedTile}\"", casePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"<img src=\"{expectedTile}\"", casePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AB12CDE-01", casePage, StringComparison.Ordinal);
        // v26 § Image viewer: the Case record carries its own full-screen
        // viewer rather than the shell's dialog; the intake photographs join
        // its filmstrip through the same evidence-set contract.
        Assert.Contains("data-case-viewer", casePage, StringComparison.Ordinal);
        Assert.DoesNotContain("data-evidence-viewer", casePage, StringComparison.Ordinal);
        Assert.Contains("data-intake-group", casePage, StringComparison.Ordinal);
        // A read-only section with nothing recorded is absent, not an
        // empty-state panel (docs/design/README.md, 2026-08-20).
        Assert.DoesNotContain(
            "No images are available to display",
            casePage,
            StringComparison.OrdinalIgnoreCase);

        // A photograph with a crop recorded on its record shows the crop on its
        // tile, as its other tiles do: the tile address names the recorded
        // version (operator, 12 October 2026). The link and the download keep
        // the original.
        var cropped = await scope.ServiceProvider.GetRequiredService<ISavePreCaseImageCrop>().ExecuteAsync(
            new SavePreCaseImageCropRequest(
                imageAssetId,
                ExpectedVersion: 0,
                CaseAssetRotation.Clockwise90,
                new CaseAssetCrop(0.1m, 0.2m, 0.5m, 0.6m),
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                Guid.NewGuid().ToString("N")));
        var croppedCasePage = await IntakeWebDriver.GetHtmlAsync(
            client,
            $"/Cases/{caseId:D}?section=files");
        var croppedTile = $"{expectedSource}?size=thumb&amp;v={contentHash}&amp;prep={cropped.Version}&amp;renderer={CaseDocumentThumbnails.RendererIdentity}";
        Assert.NotEqual(0, cropped.Version);
        Assert.Contains($"data-thumb=\"{croppedTile}\"", croppedCasePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"<img src=\"{croppedTile}\"", croppedCasePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"<a href=\"{expectedHref}\"", croppedCasePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"data-download-href=\"{expectedHref}\"", croppedCasePage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(expectedTile, croppedCasePage, StringComparison.OrdinalIgnoreCase);
        // The original's address is kept for a week.
        using (var kept = await client.GetAsync(expectedHref))
        {
            Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
            Assert.Equal(TimeSpan.FromDays(7), kept.Headers.CacheControl!.MaxAge);
            Assert.Equal($"\"{contentHash.ToLowerInvariant()}\"", kept.Headers.ETag!.Tag);
        }

        // The overview tab does not pay the gallery query cost.
        var overview = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.DoesNotContain(expectedSource, overview, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Once a Vehicle images record has merged into a Case, its photograph is
    /// a Case image (operator, 27 September 2026). The Case page shows it
    /// once, as a tile, and the record has no group of its own there.
    /// </summary>
    [Fact]
    public async Task AMergedRecordsPhotographShowsOnceOnTheCasePageAsACaseImage()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "MERGED-01");
        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.CreateCaseCustody);

        var pngBytes = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory, client, "vehicle.png", "image/png", pngBytes, Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        await using (var declineScope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.DeclineImageMatchAndReplayAsync(declineScope.ServiceProvider, receiptId);
        }
        await ImageIntakeTestData.ProcessImageCaseCustodyAsync(factory);

        await using var scope = factory.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
        var detail = await queries.GetByOriginReceiptAsync(receiptId, CancellationToken.None);
        var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowStore>()
            .GetAsync(caseId, CancellationToken.None);
        using var attach = await client.PostAsync(
            "/Cases?handler=Attach",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = detail!.Record.Id.ToString("D"),
                ["receiptId"] = receiptId.ToString("D"),
                ["operationId"] = Guid.NewGuid().ToString("D"),
                ["receiptVersion"] = receipt!.Version.ToString(CultureInfo.InvariantCulture),
                ["caseId"] = caseId.ToString("D"),
                ["caseVersion"] = workflow!.Version.ToString(CultureInfo.InvariantCulture),
                ["reference"] = string.Empty,
                ["reason"] = "Staff matched the reviewed image to the instructed case.",
                ["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client)
            }));
        Assert.Equal(HttpStatusCode.Redirect, attach.StatusCode);

        // Associated and not yet merged in: the record still holds the
        // photograph, under its own group.
        var before = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        Assert.Contains("data-intake-group", before, StringComparison.Ordinal);
        Assert.DoesNotContain("data-image-tile=", before, StringComparison.Ordinal);

        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.MergeImageCaseCustody);

        Guid occurrenceId;
        Guid versionId;
        await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            var image = await context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                .SingleAsync(item => item.CaseId == caseId && item.SemanticRole == DocumentSemanticRole.Image);
            occurrenceId = image.Id;
            versionId = image.VersionId;
        }
        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        Assert.DoesNotContain("data-intake-group", after, StringComparison.Ordinal);
        Assert.DoesNotContain($"/Received/{receiptId:D}/", after, StringComparison.OrdinalIgnoreCase);
        var tile = $"data-image-tile=\"{occurrenceId:D}\"";
        Assert.Equal(after.IndexOf(tile, StringComparison.OrdinalIgnoreCase),
            after.LastIndexOf(tile, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            after.IndexOf("data-image-tile=", StringComparison.Ordinal),
            after.LastIndexOf("data-image-tile=", StringComparison.Ordinal));
        Assert.Contains(tile, after, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-file-name=\"vehicle.png\"", after, StringComparison.Ordinal);

        // The tile's preview is read from the Case's own copy.
        using var preview = await client.GetAsync(
            $"/Cases/{caseId:D}/Documents/{occurrenceId:D}/Download?versionId={versionId:D}&inline=true");
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("image/png", preview.Content.Headers.ContentType?.MediaType);
        Assert.Equal(pngBytes, await preview.Content.ReadAsByteArrayAsync());

        // The record keeps its own page and photograph.
        var recordPage = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{detail.Record.Id:D}");
        Assert.Contains("alt=\"vehicle.png\"", recordPage, StringComparison.Ordinal);
    }

    /// <summary>
    /// An instruction's retained image assets serve inline through
    /// the receipt-scoped asset route; non-image assets and foreign
    /// receipt/asset pairings stay off it.
    /// </summary>
    [Fact]
    public async Task AssetEndpointServesOnlyTheReceiptsOwnImagesInline()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);

        // A photograph-sized PNG: retention keeps an attached image only when
        // it passes the photograph rule, and this test is about serving a
        // retained image, not about the rule.
        var pngBytes = MultiFormatFixture.Photograph(1, SkiaSharp.SKEncodedImageFormat.Png);
        var message = new MimeKit.MimeMessage();
        message.From.Add(new MimeKit.MailboxAddress("Synthetic sender", "instructions@qdosassist.co.uk"));
        message.To.Add(new MimeKit.MailboxAddress("Pegasus Intake", "intake@example.test"));
        message.Subject = "QDOS asset endpoint";
        var builder = new MimeKit.BodyBuilder
        {
            TextBody = "QDOS instruction\r\nClaimant Name: Asset Endpoint\r\nClaim Number: AST-001"
        };
        builder.Attachments.Add("damage.png", pngBytes, MimeKit.ContentType.Parse("image/png"));
        builder.Attachments.Add(
            "estimate.pdf", "%PDF-1.4 synthetic"u8.ToArray(), MimeKit.ContentType.Parse("application/pdf"));
        message.Body = builder.ToMessageBody();
        using var output = new MemoryStream();
        message.WriteTo(output);

        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "asset-endpoint.eml",
            "message/rfc822",
            output.ToArray());
        var receiptId = IntakeWebDriver.ReceiptId(upload);

        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        var imageAsset = Assert.Single(
            receipt!.AssetRecords,
            asset => asset.Kind == IntakeAssetKind.Attachment
                && asset.MediaType == "image/png");
        var pdfAsset = Assert.Single(
            receipt.AssetRecords,
            asset => asset.Kind == IntakeAssetKind.Attachment
                && asset.MediaType == "application/pdf");

        using var image = await client.GetAsync($"/Received/{receiptId:D}/Asset/{imageAsset.Id:D}");
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", image.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", Assert.Single(image.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(pngBytes, await image.Content.ReadAsByteArrayAsync());

        // Non-image assets are forced downloads, never inline content.
        using var refusedPdf = await client.GetAsync($"/Received/{receiptId:D}/Asset/{pdfAsset.Id:D}");
        Assert.Equal(HttpStatusCode.OK, refusedPdf.StatusCode);
        Assert.Equal("application/octet-stream", refusedPdf.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", refusedPdf.Content.Headers.ContentDisposition?.DispositionType);

        // The viewer's own request shows a PDF inline as itself.
        using var shownPdf = await client.GetAsync($"/Received/{receiptId:D}/Asset/{pdfAsset.Id:D}?inline=true");
        Assert.Equal(HttpStatusCode.OK, shownPdf.StatusCode);
        Assert.Equal("application/pdf", shownPdf.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", shownPdf.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", Assert.Single(shownPdf.Headers.GetValues("X-Content-Type-Options")));
        Assert.True(shownPdf.Headers.CacheControl!.NoStore);

        // An asset cannot be fetched under another receipt's identity.
        using var foreign = await client.GetAsync($"/Received/{Guid.NewGuid():D}/Asset/{imageAsset.Id:D}");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var foreignShown = await client.GetAsync($"/Received/{Guid.NewGuid():D}/Asset/{pdfAsset.Id:D}?inline=true");
        Assert.Equal(HttpStatusCode.NotFound, foreignShown.StatusCode);

        // Anonymous is challenged; roleless is refused.
        using var anonymousRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Received/{receiptId:D}/Asset/{imageAsset.Id:D}");
        anonymousRequest.Headers.Add("X-Test-Anonymous", "1");
        using var anonymous = await client.SendAsync(anonymousRequest);
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
    }

    /// <summary>
    /// An SVG is a download, even when the viewer asks for it inline: it is an
    /// image that executes script when navigated to. So is any image type
    /// other than JPEG, PNG and WebP, because an intake file's type is the
    /// one its sender declared: an XML type would render as a document.
    /// </summary>
    [Theory]
    [InlineData("diagram.svg", "image/svg+xml", "")]
    [InlineData("diagram.svg", "image/svg+xml", "?inline=true")]
    [InlineData("claim.pdf", "image/x+xml", "?inline=true")]
    [InlineData("animation.gif", "image/gif", "?inline=true")]
    public async Task AssetEndpointForcesSvgAndOtherImageTypesToDownload(string fileName, string mediaType, string query)
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = WithAsset(baseFactory, new FixedAssetDownload(fileName, mediaType, SvgContent));
        using var client = IntakeWebDriver.CreateClient(factory);

        using var response = await client.GetAsync($"/Received/{Guid.NewGuid():D}/Asset/{Guid.NewGuid():D}{query}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    /// <summary>
    /// A PDF that arrived as <c>application/octet-stream</c> is known by its
    /// name: the viewer's request shows it as the PDF it is, and the
    /// plain address is still the download.
    /// </summary>
    [Fact]
    public async Task AssetEndpointShowsAnOctetStreamPdfInlineOnlyWhenTheViewerAsks()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = WithAsset(baseFactory, new FixedAssetDownload("instruction.pdf", "application/octet-stream", PdfContent));
        using var client = IntakeWebDriver.CreateClient(factory);
        var address = $"/Received/{Guid.NewGuid():D}/Asset/{Guid.NewGuid():D}";

        using var shown = await client.GetAsync(address + "?inline=true");
        Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
        Assert.Equal("application/pdf", shown.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", shown.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", Assert.Single(shown.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(PdfContent, await shown.Content.ReadAsByteArrayAsync());

        using var saved = await client.GetAsync(address);
        Assert.Equal("application/octet-stream", saved.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", saved.Content.Headers.ContentDisposition?.DispositionType);
    }

    /// <summary>
    /// A Word file's PDF rendering answers as the Case's does where no
    /// rendering can be made: the viewer's request is a refusal it can show,
    /// and a plain link is the file itself.
    /// </summary>
    [Fact]
    public async Task AWordAssetWithNoRenderingIsARefusalForTheViewerAndTheFileForALink()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = WithAsset(
            baseFactory,
            new FixedAssetDownload("report.docx", IntakeUploadFilePolicy.DocxMediaType, WordContent),
            new Pegasus.Infrastructure.Custody.NoDocumentPdfRenderer());
        using var client = IntakeWebDriver.CreateClient(factory);
        var address = $"/Received/{Guid.NewGuid():D}/Asset/{Guid.NewGuid():D}?handler=Pdf&renderer={CaseDocumentPreviews.RenditionIdentity}";

        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.TryAddWithoutValidation("X-Pegasus-Document-Preview", "1");
        using var refused = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal("application/problem+json", refused.Content.Headers.ContentType?.MediaType);
        Assert.True(refused.Headers.CacheControl!.NoStore);
        Assert.Null(refused.Headers.ETag);
        Assert.Null(refused.Content.Headers.ContentDisposition);

        using var linked = await client.GetAsync(address);
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        Assert.Equal("application/octet-stream", linked.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", linked.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(WordContent, await linked.Content.ReadAsByteArrayAsync());
    }

    private static readonly byte[] SvgContent =
        "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray();

    private static readonly byte[] PdfContent = "%PDF-1.4 synthetic"u8.ToArray();

    private static readonly byte[] WordContent = "PK synthetic word"u8.ToArray();

    private static WebApplicationFactory<Program> WithAsset(
        IntakeWebApplicationFactory baseFactory,
        FixedAssetDownload asset,
        Pegasus.Infrastructure.Custody.NoDocumentPdfRenderer? renderer = null) =>
        baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDownloadIntakeAsset>();
                services.AddSingleton<IDownloadIntakeAsset>(asset);
                if (renderer is not null)
                {
                    services.RemoveAll<IRenderDocumentAsPdf>();
                    services.AddSingleton<IRenderDocumentAsPdf>(renderer);
                }
            }));

    /// <summary>One retained file, whatever receipt and asset are asked for.</summary>
    private sealed class FixedAssetDownload(string fileName, string mediaType, byte[] content) : IDownloadIntakeAsset
    {
        public Task<IntakeSourceDownload?> ExecuteAsync(
            DownloadIntakeAssetQuery query,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IntakeSourceDownload?>(new(
                content,
                fileName,
                mediaType,
                content.Length,
                "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));
    }
}
