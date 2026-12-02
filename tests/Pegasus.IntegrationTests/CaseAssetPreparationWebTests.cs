using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.IntegrationTests.Reports;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// B06 phase 2: report-image preparation on the one Case workspace. The Files
/// section states each image's role, order, rotation and crop and — in edit
/// mode — offers the controls that change them; the Report section carries no
/// image surface, so the tests assert that Files is the single presentation home.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseAssetPreparationWebTests
{
    /// <summary>
    /// Read-only view: the Files section's Images tab names every image of the
    /// case and offers nothing that could change one while this browser holds
    /// no edit lease. Report composition is not here at all — it is stated
    /// once, on the Report section (issue 6).
    /// </summary>
    [Fact]
    public async Task TheImagesTabNamesEveryImageAndOffersNoControlWithoutTheLease()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
                Substitute<ICaseAssetPreparationQueries>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=files");
        var grid = ImageGrid(html);

        foreach (var fileName in new[]
        {
            CloseUpFileName, OverviewFileName, FirstSupportingFileName, SecondSupportingFileName, UnusedFileName
        })
        {
            Assert.Contains(fileName, grid, StringComparison.Ordinal);
        }
        // The tile asks for the derived rendering, and the viewer link keeps
        // the full image.
        Assert.Contains("size=thumb", grid, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-evidence-item", grid, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", grid, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<button", grid, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-preparation-", grid, StringComparison.Ordinal);
        Assert.DoesNotContain("report-images-title", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FilesImagesWithoutPreparationUseVersionZeroThumbnailAddresses()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store();
        store.Preparations = [];
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
                Substitute<ICaseAssetPreparationQueries>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var files = ImageGrid(await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=files"));

        foreach (var occurrenceId in new[]
        {
            fixture.CloseUpOccurrenceId,
            fixture.OverviewOccurrenceId,
            fixture.FirstSupportingOccurrenceId,
            fixture.SecondSupportingOccurrenceId,
            fixture.UnusedOccurrenceId
        })
        {
            var tile = Assert.Single(
                Tiles(files),
                candidate => candidate.Contains(
                    $"data-image-tile=\"{occurrenceId:D}\"",
                    StringComparison.Ordinal));
            Assert.Contains(
                $"&amp;prep=0&amp;renderer={CaseDocumentThumbnails.RendererIdentity}\"",
                tile,
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Custody does not decide whether the operator can see their own file. An
    /// image whose bytes have not reached durable custody is on the Case, so
    /// the tab shows it as the placeholder the other galleries draw — its name
    /// and its custody state, with nothing that would read content that cannot
    /// be read. The tab built from confirmed files only showed no sign of it.
    /// </summary>
    [Fact]
    public async Task TheImagesTabShowsAnImageStillReachingCustodyAsAPlaceholder()
    {
        var storedOccurrenceId = Guid.NewGuid();
        var storingOccurrenceId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            CaseDocuments =
            [
                Document(
                    storedOccurrenceId,
                    Guid.NewGuid(),
                    OverviewFileName,
                    "image/jpeg",
                    DocumentSemanticRole.Image),
                Document(
                    storingOccurrenceId,
                    Guid.NewGuid(),
                    UnusedFileName,
                    "image/jpeg",
                    DocumentSemanticRole.Image,
                    custody: DocumentCustodyStatus.Pending)
            ]
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
                Substitute<ICaseAssetPreparationQueries>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var grid = ImageGrid(await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=files"));
        var tiles = Tiles(grid);

        Assert.Equal(2, tiles.Length);
        var stored = Assert.Single(tiles, tile => tile.Contains(OverviewFileName, StringComparison.Ordinal));
        var storing = Assert.Single(tiles, tile => tile.Contains(UnusedFileName, StringComparison.Ordinal));

        Assert.Contains("size=thumb", stored, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-gallery-placeholder", stored, StringComparison.Ordinal);

        // The placeholder names the file and states where its storage has
        // reached, and offers no thumbnail, no viewer link and no download.
        Assert.Contains("data-gallery-placeholder", storing, StringComparison.Ordinal);
        Assert.Contains(
            Pegasus.Web.Presentation.OperatorLabels.CustodyState(DocumentCustodyStatus.Pending),
            WebUtility.HtmlDecode(storing),
            StringComparison.Ordinal);
        Assert.DoesNotContain("<img", storing, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<a", storing, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-evidence-item", storing, StringComparison.Ordinal);
    }

    /// <summary>
    /// U5a: Crop follows the Case edit lease. A Review-state case — where
    /// CanEditEngineering is false and Crop used to be nowhere — offers it on
    /// every image tile. The reader without the lease is the test above, which
    /// finds no preparation hook at all.
    /// </summary>
    [Fact]
    public async Task CropIsOfferedOnTheImagesTabWheneverTheCaseEditLeaseIsHeld()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store(CaseLifecycleState.Review);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseAssetPreparationQueries>(services, store);
        });

        var leased = await workspace.GetWorkspaceAsync();
        var grid = ImageGrid(await GetFilesFragmentAsync(workspace, leased));

        Assert.Contains("data-preparation-crop", grid, StringComparison.Ordinal);
        Assert.Contains("<noscript>", grid, StringComparison.Ordinal);
        // The image tag decides how an image prints: there is no role to post
        // (operator, 26 September 2026), and In report is its own form.
        Assert.DoesNotContain("preparationEdits[0].Role", grid, StringComparison.Ordinal);
        Assert.Contains("name=\"preparationEdits[0].Order\"", grid, StringComparison.Ordinal);
        Assert.Contains("name=\"preparationEdits[0].Rotation\"", grid, StringComparison.Ordinal);
        Assert.Contains("name=\"preparationEdits[0].FullPage\"", grid, StringComparison.Ordinal);
        Assert.Contains("handler=SetImageInReport", grid, StringComparison.Ordinal);
        Assert.Contains(
            $"data-preparation-occurrence=\"{fixture.OverviewOccurrenceId:D}\"",
            grid,
            StringComparison.Ordinal);
        // The viewer's own Crop button needs the occurrence on the item it is
        // paging over.
        Assert.Contains(
            $"data-evidence-preparation-occurrence=\"{fixture.OverviewOccurrenceId:D}\"",
            grid,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Nothing on the Case page follows the account type (operator, 1 October
    /// 2026): a User editing a Case in Review, before any Engineer has it,
    /// gets the tile's whole tool panel — In report and its order, Tag, Crop,
    /// Rotate, Full page and the drag handle.
    /// </summary>
    [Fact]
    public async Task AUserEditingAReviewCaseGetsEveryImageTool()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store(CaseLifecycleState.Review);
        using var workspace = await EnterEngineerEditModeAsync(
            store,
            services => Substitute<ICaseAssetPreparationQueries>(services, store),
            StaffRole.User);

        var leased = await workspace.GetWorkspaceAsync();
        var card = Card(ImageGrid(await GetFilesFragmentAsync(workspace, leased)), fixture.FirstSupportingOccurrenceId);

        Assert.Contains("image-tile-panel", card, StringComparison.Ordinal);
        Assert.Contains("handler=SetImageInReport", card, StringComparison.Ordinal);
        Assert.Contains("data-preparation-order", card, StringComparison.Ordinal);
        Assert.Contains("data-tag-picker", card, StringComparison.Ordinal);
        Assert.Contains("data-preparation-crop-occurrence", card, StringComparison.Ordinal);
        Assert.Contains("data-preparation-rotate", card, StringComparison.Ordinal);
        Assert.Contains("data-image-full-page", card, StringComparison.Ordinal);
        Assert.Contains("class=\"grip\"", card, StringComparison.Ordinal);
        Assert.DoesNotContain("data-image-report-read", card, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Case with photo link photos draws them in the links' story (docs/product/photo-capture.md), and the story block is the one ordering scope the grid otherwise
    /// is (docs/product/case-workspace.md Files): a movable story tile carries the grip and its order
    /// box, a tagged one holds its place and has no grip.
    /// </summary>
    [Fact]
    public async Task AStoryTileCarriesTheGripAndTheStoryBlockIsTheDragScope()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store(CaseLifecycleState.Review);
        var now = new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);
        var overviewAsset = Guid.NewGuid();
        var closeUpAsset = Guid.NewGuid();
        static CaseDocument FiledFrom(CaseDocument document, Guid assetId) =>
            document with { Occurrences = [document.Occurrences[0] with { SourceOccurrenceIdentity = assetId.ToString("N") }] };
        store.CaseDocuments =
        [
            .. store.CaseDocuments.Select(document =>
                document.Occurrences[0].Id == fixture.FirstSupportingOccurrenceId ? FiledFrom(document, overviewAsset)
                : document.Occurrences[0].Id == fixture.CloseUpOccurrenceId ? FiledFrom(document, closeUpAsset)
                : document)
        ];
        var capture = new Pegasus.Core.PhotoCapture.PhotoCapture(
            Guid.NewGuid(), PhotoCaptureOrigin.CaseLink, null, null, store.CaseId, "Q26-0001", null,
            PhotoCaptureDestination.Case, null, "AB12CDE", null, "Sam Taylor", "07700 900123", null,
            new PhotoCaptureDetails(InspectionLocation: "Home", Roadworthy: "Yes", Outcome: "Repair", InHire: "No", Airbags: "None", DamageAreas: FrontDriverCorner, NoKeys: true), null, PhotoCaptureMode.Guided, null, true, true, null,
            now.AddHours(-1), now.AddDays(7), null, now.AddMinutes(-50), now.AddMinutes(-40), now.AddMinutes(-30),
            now.AddMinutes(-20), null, 0, 2, 2048, 0, null, null, 1);
        PhotoCaptureItem Item(Guid assetId, PhotoCaptureItemKind kind, string? area, PhotoCaptureStage? stage, int position, int ordinal)
        {
            var group = PhotoCaptureStory.Group(kind, area, capture.Details.MarkedAreas);
            var sequence = PhotoCaptureStory.Sequence(kind, stage, position);
            return new(
                Guid.NewGuid(), capture.Id, Guid.NewGuid(), kind, area, stage, position, 1, ordinal, group, sequence,
                PhotoCaptureStory.FileName(kind, area, stage, position, group, sequence, "image/jpeg"),
                "image/jpeg", null, true, true, new string('a', 64), 1024, Guid.NewGuid(), Guid.NewGuid(), assetId, false, now);
        }
        var story = new CasePhotoCaptureStory(
            capture,
            [
                Item(overviewAsset, PhotoCaptureItemKind.Overview, null, null, 1, 0),
                Item(closeUpAsset, PhotoCaptureItemKind.Damage, "fd", PhotoCaptureStage.CloseUp, 1, 1)
            ],
            null,
            StandingLinkIsRepairer: false,
            HandedOn: false);
        using var workspace = await EnterEngineerEditModeAsync(
            store,
            services =>
            {
                Substitute<ICaseAssetPreparationQueries>(services, store);
                Substitute<IPhotoCaptureQueries>(services, new StoryOnly(story));
            },
            StaffRole.User,
            configureHost: builder => builder.UseSetting(Pegasus.Web.PhotoCapture.PhotoCaptureSurface.FeatureFlag, "true"));

        var leased = await workspace.GetWorkspaceAsync();
        var html = await GetFilesFragmentAsync(workspace, leased);

        var block = html.IndexOf("data-image-story", StringComparison.Ordinal);
        Assert.True(block >= 0, "The Images tab draws no story block.");
        Assert.DoesNotContain("data-image-grid>", html, StringComparison.Ordinal);
        var storyBlock = html[block..];
        // One gallery with no story headings (v51 H), led by the link's bar.
        Assert.DoesNotContain("Overview all the way round", storyBlock, StringComparison.Ordinal);
        Assert.Contains("data-photo-link-bar", html, StringComparison.Ordinal);
        // Five answers and a skipped dashboard: the bar keeps four, the skip among them.
        var decoded = System.Net.WebUtility.HtmlDecode(html);
        Assert.Contains("Dashboard: <strong>Skipped – no keys available</strong>", decoded, StringComparison.Ordinal);
        Assert.Contains("Outcome: <strong>Repair</strong>", decoded, StringComparison.Ordinal);
        Assert.DoesNotContain("In hire: <strong>", decoded, StringComparison.Ordinal);
        var movable = Card(storyBlock, fixture.FirstSupportingOccurrenceId);
        Assert.Contains("class=\"grip\"", movable, StringComparison.Ordinal);
        Assert.Contains("data-preparation-order=\"3\"", movable, StringComparison.Ordinal);
        var pinned = Card(storyBlock, fixture.CloseUpOccurrenceId);
        Assert.DoesNotContain("class=\"grip\"", pinned, StringComparison.Ordinal);
        Assert.Contains("data-preparation-fixed=\"true\"", pinned, StringComparison.Ordinal);
        // The images the story does not hold follow in the same grid.
        Assert.Contains("class=\"grip\"", Card(storyBlock, fixture.SecondSupportingOccurrenceId), StringComparison.Ordinal);
    }

    private static readonly string[] FrontDriverCorner = ["fd"];

    /// <summary>The photo link reads of a host whose one Case has one capture story.</summary>
    private sealed class StoryOnly(CasePhotoCaptureStory story) : IPhotoCaptureQueries
    {
        public Task<PhotoCaptureListPage> ListAsync(PhotoCaptureListFilter filter, CancellationToken cancellationToken) =>
            Task.FromResult(new PhotoCaptureListPage([], 0, new Dictionary<PhotoCaptureScope, int>()));

        public Task<PhotoCaptureListRow?> GetRowAsync(Guid captureId, CancellationToken cancellationToken) =>
            Task.FromResult<PhotoCaptureListRow?>(null);

        public Task<IReadOnlyList<CasePhotoCaptureStory>> ListForCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CasePhotoCaptureStory>>(caseId == story.Capture.CaseId ? [story] : []);

        public Task<IReadOnlyList<CasePhotoCaptureStory>> ListForImageIntakeAsync(Guid imageIntakeId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CasePhotoCaptureStory>>([]);

        public Task<IReadOnlyList<PhotoLinkAct>> ListHistoryAsync(Guid captureId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PhotoLinkAct>>([]);

        public Task<IReadOnlyList<StandingPhotoLinkListing>> ListStandingLinksAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StandingPhotoLinkListing>>([]);

        public Task<int> CountAwaitingAsync(CancellationToken cancellationToken) => Task.FromResult(0);
    }

    /// <summary>
    /// Each tile's order is the place its image prints, shown at once for an
    /// image nobody has ordered. The Overview holds place 1 and the Close-up
    /// place 2 by their tags (operator, 7 October 2026), so their order is
    /// read-only and they have no drag handle.
    /// </summary>
    [Fact]
    public async Task EachTileShowsThePlaceItPrintsAndTheTaggedPlacesAreFixed()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store();
        store.Preparations = [.. store.Preparations.Select(item => item with { Order = null })];
        using var workspace = await EnterEngineerEditModeAsync(
            store,
            services => Substitute<ICaseAssetPreparationQueries>(services, store));

        var leased = await workspace.GetWorkspaceAsync();
        var grid = ImageGrid(await GetFilesFragmentAsync(workspace, leased));

        static string OrderInput(string card) =>
            Regex.Match(card, "<input[^>]*data-preparation-order[^>]*>").Value;
        var overview = Card(grid, fixture.OverviewOccurrenceId);
        var closeUp = Card(grid, fixture.CloseUpOccurrenceId);
        Assert.Contains("data-preparation-order=\"1\"", overview, StringComparison.Ordinal);
        Assert.Contains("value=\"1\"", OrderInput(overview), StringComparison.Ordinal);
        Assert.Contains("readonly", OrderInput(overview), StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"grip\"", overview, StringComparison.Ordinal);
        Assert.Contains("data-preparation-order=\"2\"", closeUp, StringComparison.Ordinal);
        Assert.Contains("readonly", OrderInput(closeUp), StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"grip\"", closeUp, StringComparison.Ordinal);
        string[] supportingPlaces =
        [
            .. new[] { fixture.FirstSupportingOccurrenceId, fixture.SecondSupportingOccurrenceId }
                .Select(occurrenceId => Card(grid, occurrenceId))
                .Select(card =>
                {
                    Assert.DoesNotContain("readonly", OrderInput(card), StringComparison.Ordinal);
                    Assert.Contains("class=\"grip\"", card, StringComparison.Ordinal);
                    return Regex.Match(card, "data-preparation-order=\"(\\d+)\"").Groups[1].Value;
                })
                .Order(StringComparer.Ordinal),
        ];
        Assert.Equal(["3", "4"], supportingPlaces);
    }

    /// <summary>
    /// U5: preparation is staged with the record and the one global Case Save
    /// carries the resulting edit under the Case lease and version.
    /// </summary>
    [Fact]
    public async Task SavingTheCaseCarriesTheStagedImagePreparationEdit()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store(CaseLifecycleState.ReportPreparation);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseAssetPreparationQueries>(services, store);
            Substitute<ISaveCaseWorkspace>(services, store);
        });
        const string operationKey = "0a0b0c0d0e0f01020304050607080900";

        var leased = await workspace.GetWorkspaceAsync();
        Assert.Equal(1, Occurrences(leased, "id=\"case-edit-form\""));
        Assert.DoesNotContain("handler=SaveAssetPreparation", leased, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=ResetAssetPreparation", leased, StringComparison.Ordinal);
        // A missing closing quote used to swallow the preview URL into the
        // crop-height attribute, leaving the browser crop editor without a
        // source. The metadata is the tile's own since v28 P50, so the guard
        // reads the Files fragment the tile is rendered in.
        Assert.Matches(
            "data-preparation-crop-height=\"[0-9.]+\"\\s+data-preparation-full-page=\"(true|false)\"\\s+data-preparation-preview=\"/Cases/",
            await GetFilesFragmentAsync(workspace, leased));

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(
                operationKey,
                "Prepared report image.",
                ("preparationEdits[0].occurrenceId", fixture.OverviewOccurrenceId.ToString("D")),
                ("preparationEdits[0].expectedPreparationVersion", "4"),
                ("preparationEdits[0].order", "3"),
                ("preparationEdits[0].rotation", "180"),
                ("preparationEdits[0].cropLeft", "0.05"),
                ("preparationEdits[0].cropTop", "0.1"),
                ("preparationEdits[0].cropWidth", "0.5"),
                ("preparationEdits[0].cropHeight", "0.6"),
                ("preparationEdits[0].fullPage", "true")));

        AssertPrg(response, store.CaseId);
        var preparation = Assert.Single(store.Saves).ImagePreparation;
        Assert.NotNull(preparation);
        Assert.NotNull(preparation.Edits);
        var edit = Assert.Single(preparation.Edits);
        Assert.Equal(
            new CaseAssetPreparationEdit(
                fixture.OverviewOccurrenceId,
                4,
                3,
                CaseAssetRotation.Half,
                new(0.05m, 0.1m, 0.5m, 0.6m),
                true),
            edit);
    }

    /// <summary>
    /// In report posts at once through the custody handler tags already use
    /// (operator, 26 September 2026): no Case save, the edit session carries
    /// on, and the next read shows what readiness now reads.
    /// </summary>
    [Fact]
    public async Task InReportPostsAtOnceThroughTheCustodyHandlerAndKeepsEditing()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store(CaseLifecycleState.ReportPreparation);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseAssetPreparationQueries>(services, store);
            Substitute<ISetCaseImageInReport>(services, store);
            Substitute<ISaveCaseWorkspace>(services, store);
        });
        var leased = await workspace.GetWorkspaceAsync();
        var card = Card(ImageGrid(await GetFilesFragmentAsync(workspace, leased)), fixture.OverviewOccurrenceId);
        var form = Regex.Match(card, "<form[^>]*handler=SetImageInReport[^>]*>.*?</form>", RegexOptions.Singleline);
        Assert.True(form.Success, "An image in the report offers In report on its tile.");
        Assert.Contains("name=\"inReport\" value=\"false\"", form.Value, StringComparison.Ordinal);
        Assert.Contains("aria-pressed=\"true\"", form.Value, StringComparison.Ordinal);

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}/Custody?handler=SetImageInReport",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("occurrenceId", fixture.OverviewOccurrenceId.ToString("D")),
                ("inReport", "false"),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", "0a0b0c0d0e0f01020304050607080903"),
                ("editLeaseToken", store.LeaseToken)));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var command = Assert.Single(store.ImagesSetInReport);
        Assert.Equal(fixture.OverviewOccurrenceId, command.OccurrenceId);
        Assert.False(command.InReport);
        Assert.Equal(store.LeaseToken, command.EditLeaseToken);
        Assert.Empty(store.Saves);
        Assert.Contains("data-case-editing=\"true\"", await workspace.GetWorkspaceAsync(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Tagging works while the Case is being edited (operator, 28 September
    /// 2026). Proves two things: the tag, In report and New tag forms carry
    /// <c>data-document-action</c>, and the server tags, untags and creates a
    /// tag on the lease the editing session holds without saving the Case.
    /// It does not run case-workspace.js. The in-place submit, the lease and
    /// version carry into the Save form and the tile redraw are unverified
    /// until the live browser walk: edit a field, tag, untag, New tag, then
    /// Save.
    /// </summary>
    [Fact]
    public async Task ImageTagsPostAtOnceWhileEditingWithoutSavingTheCase()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store(
            CaseLifecycleState.ReportPreparation,
            overviewTags: [new(ImageTagVocabulary.OverviewId, "Overview", ImageTagColour.Blue, true, new DateTimeOffset(2031, 5, 5, 9, 0, 0, TimeSpan.Zero))]);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseAssetPreparationQueries>(services, store);
            Substitute<ITagCaseImage>(services, store);
            Substitute<IUntagCaseImage>(services, store);
            Substitute<ICreateImageTag>(services, store);
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<IReadImageTagVocabulary>(services, new FixedVocabulary());
        });
        var leased = await workspace.GetWorkspaceAsync();
        var card = Card(ImageGrid(await GetFilesFragmentAsync(workspace, leased)), fixture.OverviewOccurrenceId);

        foreach (var handler in new[] { "TagImage", "CreateImageTag", "SetImageInReport" })
        {
            var forms = Regex.Matches(card, $"<form[^>]*handler={handler}[^>]*>", RegexOptions.CultureInvariant);
            Assert.NotEmpty(forms);
            Assert.All(forms, form => Assert.Contains("data-document-action", form.Value, StringComparison.Ordinal));
        }

        // One form holds every tag row of the tile: each row is a button whose
        // value is the tag, an applied row removing it by its own formaction.
        Assert.Single(Regex.Matches(card, "<form[^>]*handler=TagImage[^>]*>", RegexOptions.CultureInvariant));
        Assert.Equal(2, Regex.Count(card, "<button[^>]*name=\"tagId\"[^>]*>", RegexOptions.CultureInvariant));
        // Each row is busy on its own, so pressing one does not hold the others.
        Assert.Equal(2, Regex.Count(card, "<button[^>]*name=\"tagId\"[^>]*data-busy-solo", RegexOptions.CultureInvariant));
        // The Overview tag is applied: its row is pressed and removes it, the
        // other row is neither pressed nor carries a formaction of its own.
        Assert.Equal(1, Regex.Count(card, "<button[^>]*name=\"tagId\"[^>]*aria-pressed=\"true\"", RegexOptions.CultureInvariant));
        Assert.Equal(1, Regex.Count(card, "<button[^>]*name=\"tagId\"[^>]*formaction=\"[^\"]*handler=UntagImage", RegexOptions.CultureInvariant));
        Assert.Matches(
            $"<button[^>]*name=\"tagId\" value=\"{ImageTagVocabulary.OverviewId:D}\"[^>]*formaction=\"[^\"]*handler=UntagImage[^>]*aria-pressed=\"true\"",
            card);
        Assert.Matches(
            $"<button[^>]*name=\"tagId\" value=\"{ImageTagVocabulary.ThirdPartyId:D}\"(?![^>]*formaction)[^>]*aria-pressed=\"false\"",
            card);

        // The picker holds two forms, the tag rows and the new tag, each with
        // its one antiforgery token: six hidden inputs for the first (not a
        // set for every tag) and four for the second.
        var picker = Regex.Match(card, "<details class=\"tag-picker\".*?</details>", RegexOptions.CultureInvariant | RegexOptions.Singleline).Value;
        var pickerForms = Regex.Matches(picker, "<form.*?</form>", RegexOptions.CultureInvariant | RegexOptions.Singleline);
        Assert.Equal(2, pickerForms.Count);
        Assert.All(pickerForms, form => Assert.Equal(1, Regex.Count(form.Value, "name=\"__RequestVerificationToken\"", RegexOptions.CultureInvariant)));
        const string hiddenInput = "<input(?![^>]*__RequestVerificationToken)[^>]*type=\"hidden\"";
        Assert.Equal(6, Regex.Count(pickerForms[0].Value, hiddenInput, RegexOptions.CultureInvariant));
        Assert.Equal(4, Regex.Count(pickerForms[1].Value, hiddenInput, RegexOptions.CultureInvariant));

        var occurrence = fixture.OverviewOccurrenceId.ToString("D");
        var version = store.CaseVersion.ToString(CultureInfo.InvariantCulture);
        using var tagged = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}/Custody?handler=TagImage",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("occurrenceId", occurrence),
                ("tagId", ImageTagVocabulary.ThirdPartyId.ToString("D")),
                ("expectedVersion", version),
                ("operationKey", "0a0b0c0d0e0f01020304050607080911"),
                ("editLeaseToken", store.LeaseToken)));
        using var untagged = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}/Custody?handler=UntagImage",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("occurrenceId", occurrence),
                ("tagId", ImageTagVocabulary.ThirdPartyId.ToString("D")),
                ("expectedVersion", version),
                ("operationKey", "0a0b0c0d0e0f01020304050607080912"),
                ("editLeaseToken", store.LeaseToken)));
        using var created = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}/Custody?handler=CreateImageTag",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("name", "Underside"),
                ("colour", "Grey"),
                ("operationKey", "0a0b0c0d0e0f01020304050607080913"),
                ("editLeaseToken", store.LeaseToken)));

        foreach (var response in new[] { tagged, untagged, created })
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var location = response.Headers.Location?.OriginalString ?? string.Empty;
            Assert.Contains("section=files", location, StringComparison.Ordinal);
        }
        Assert.Equal(occurrence, Assert.Single(store.ImageTagsApplied).OccurrenceId.ToString("D"));
        Assert.Equal(store.LeaseToken, store.ImageTagsApplied[0].EditLeaseToken);
        // The tile's rows share one key, so each tag records it with its own id.
        Assert.Equal(
            $"0a0b0c0d0e0f01020304050607080911:{ImageTagVocabulary.ThirdPartyId:N}",
            store.ImageTagsApplied[0].OperationKey);
        Assert.Equal(occurrence, Assert.Single(store.ImageTagsRemoved).OccurrenceId.ToString("D"));
        Assert.Equal(store.LeaseToken, store.ImageTagsRemoved[0].EditLeaseToken);
        Assert.Equal("Underside", Assert.Single(store.ImageTagsCreated).Name);
        Assert.Empty(store.Saves);

        // What the script swaps in: the same page, still editing, with the
        // tile and its picker drawn from the lease the session now holds.
        var next = await GetHtmlAsync(
            workspace.Client,
            $"/Cases/{store.CaseId:D}?section=files");
        Assert.Contains("data-case-editing=\"true\"", next, StringComparison.Ordinal);
        Assert.Equal(store.LeaseToken, InputValue(next, "editLeaseToken"));
        var tile = Card(ImageGrid(next), fixture.OverviewOccurrenceId);
        Assert.Contains("tag-picker", tile, StringComparison.Ordinal);
        Assert.Contains("data-document-action", tile, StringComparison.Ordinal);
    }

    private sealed class FixedVocabulary : IReadImageTagVocabulary
    {
        public Task<IReadOnlyList<ImageTag>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ImageTag>>(
            [
                new(ImageTagVocabulary.OverviewId, "Overview",ImageTagColour.Blue, true, 1),
                new(ImageTagVocabulary.ThirdPartyId, "Third party",ImageTagColour.Amber, true, 1)
            ]);
    }

    [Fact]
    public async Task ACropIsSavedOnAReviewStateCase()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store(CaseLifecycleState.Review);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseAssetPreparationQueries>(services, store);
            Substitute<ISaveCaseWorkspace>(services, store);
        });

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(
                "0a0b0c0d0e0f01020304050607080901",
                "Cropped a report image.",
                CropFields(fixture.OverviewOccurrenceId)));

        AssertPrg(response, store.CaseId);
        var preparation = Assert.Single(store.Saves).ImagePreparation;
        Assert.NotNull(preparation);
        Assert.NotNull(preparation.Edits);
        var edit = Assert.Single(preparation.Edits);
        Assert.Equal(fixture.OverviewOccurrenceId, edit.OccurrenceId);
        Assert.Equal(new CaseAssetCrop(0.05m, 0.1m, 0.5m, 0.6m), edit.Crop);
    }

    /// <summary>
    /// The read-only end of the Case is still read-only. A Report sent Case is
    /// editable (operator, 11 October 2026); once the Case is archived nothing
    /// about the record is edited, preparation included, and the refusal is
    /// the page's — the store never sees the save.
    /// </summary>
    [Fact]
    public async Task ACropIsRefusedOnceTheCaseIsArchived()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store();
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseAssetPreparationQueries>(services, store);
            Substitute<ISaveCaseWorkspace>(services, store);
        });
        store.State = CaseLifecycleState.PrincipalCancelled;
        store.Archive = new(
            DateTimeOffset.UtcNow,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
            "Retention period reached");

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(
                "0a0b0c0d0e0f01020304050607080902",
                "Cropped a report image.",
                CropFields(fixture.OverviewOccurrenceId)));

        AssertPrg(response, store.CaseId);
        Assert.Empty(store.Saves);
        Assert.Contains(
            "role=\"alert\"",
            await workspace.GetWorkspaceAsync(),
            StringComparison.Ordinal);
    }

    /// <summary>One staged crop, as the workspace script posts it.</summary>
    private static (string Name, string Value)[] CropFields(Guid occurrenceId) =>
    [
        ("preparationEdits[0].occurrenceId", occurrenceId.ToString("D")),
        ("preparationEdits[0].expectedPreparationVersion", "4"),
        ("preparationEdits[0].rotation", "0"),
        ("preparationEdits[0].cropLeft", "0.05"),
        ("preparationEdits[0].cropTop", "0.1"),
        ("preparationEdits[0].cropWidth", "0.5"),
        ("preparationEdits[0].cropHeight", "0.6")
    ];
    /// <summary>
    /// v28 P50: an image has one place. Whether the report uses it, its order
    /// and the tools that change them are on its tile under Files, with the
    /// count of what the report uses beneath the grid; the Report section
    /// carries no image surface at all. The tile has no role (operator, 26
    /// September 2026): its tag decides how it prints.
    /// </summary>
    [Fact]
    public async Task TheImageTileCarriesInReportAndTheReportSectionCarriesNoImages()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store();
        store.CaseDocuments =
        [
            store.CaseDocuments[0],
            store.CaseDocuments[1],
            store.CaseDocuments[3],
            store.CaseDocuments[2],
            store.CaseDocuments[4]
        ];
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseAssetPreparationQueries>(services, store);
        });

        var html = await workspace.GetWorkspaceAsync();
        var panel = Section(html, "section-report-title");
        Assert.DoesNotContain("data-report-images", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-preparation", panel, StringComparison.Ordinal);
        Assert.DoesNotContain(CloseUpFileName, panel, StringComparison.Ordinal);

        var files = await GetFilesFragmentAsync(workspace, html);
        var tiles = ImageGrid(files);
        // Every readable image is a tile, including the one out of the
        // report, with In report and the appropriate report controls.
        foreach (var fileName in new[]
        {
            CloseUpFileName, OverviewFileName, FirstSupportingFileName, SecondSupportingFileName, UnusedFileName
        })
        {
            Assert.Contains(fileName, tiles, StringComparison.Ordinal);
        }
        var tileOrder = Tiles(tiles)
            .Select(tile => new[]
            {
                CloseUpFileName, OverviewFileName, FirstSupportingFileName,
                SecondSupportingFileName, UnusedFileName
            }.Single(fileName => tile.Contains(fileName, StringComparison.Ordinal)))
            .ToArray();
        // The Overview holds place 1 and the Close-up place 2 by their tags
        // (operator, 7 October 2026), whatever order they were given.
        Assert.Equal(
            new[] { OverviewFileName, CloseUpFileName, FirstSupportingFileName, SecondSupportingFileName, UnusedFileName },
            tileOrder);
        Assert.DoesNotContain("data-preparation-role", tiles, StringComparison.Ordinal);
        Assert.DoesNotContain("data-image-remove", tiles, StringComparison.Ordinal);
        Assert.Equal(5, Regex.Count(tiles, "data-image-in-report>"));
        Assert.Equal(5, Regex.Count(tiles, "data-image-full-page"));
        Assert.Equal(5, Regex.Count(tiles, "data-preparation-full-page="));
        foreach (var occurrenceId in new[]
        {
            fixture.CloseUpOccurrenceId,
            fixture.OverviewOccurrenceId,
            fixture.FirstSupportingOccurrenceId,
            fixture.SecondSupportingOccurrenceId
        })
        {
            AssertImageActionVisibility(Card(tiles, occurrenceId), visible: true);
        }
        AssertImageActionVisibility(Card(tiles, fixture.UnusedOccurrenceId), visible: false);
        Assert.Contains("data-image-report-count>4 of 5 in report<", files, StringComparison.Ordinal);
    }

    /// <summary>
    /// Only an image that can print counts (operator, 26 September 2026): one
    /// still being stored draws its placeholder tile and is left out of both
    /// numbers, though it is in the report and joins when it confirms.
    /// </summary>
    [Fact]
    public async Task TheImageCountLeavesOutAnImageStillBeingStored()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store();
        var pendingOccurrenceId = Guid.NewGuid();
        store.CaseDocuments =
        [
            .. store.CaseDocuments,
            Document(
                pendingOccurrenceId,
                Guid.NewGuid(),
                "pending.jpg",
                "image/jpeg",
                DocumentSemanticRole.Image,
                custody: DocumentCustodyStatus.Pending)
        ];
        store.Preparations =
        [
            .. store.Preparations,
            store.Preparations[0] with
            {
                OccurrenceId = pendingOccurrenceId,
                TagIds = [],
                Order = null,
                SourceFileName = "pending.jpg",
                CanPrint = false
            }
        ];
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseAssetPreparationQueries>(services, store);
        });

        var html = await workspace.GetWorkspaceAsync();
        var files = await GetFilesFragmentAsync(workspace, html);

        Assert.Contains("data-gallery-placeholder", files, StringComparison.Ordinal);
        Assert.Contains("pending.jpg", files, StringComparison.Ordinal);
        Assert.Contains("data-image-report-count>4 of 5 in report<", files, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheInitialCaseResponseLoadsReportImageOfferWhileFilesIsDeferred()
    {
        var store = new PreparedImages().Store();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ICaseAssetPreparationQueries>(services, store);
            Substitute<ICaseReportSnapshotSource>(services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(
                    AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });

        var html = await workspace.GetWorkspaceAsync();

        Assert.Contains("data-lazy=\"files\"", html, StringComparison.Ordinal);
        Assert.Contains("data-report-preview-images", html, StringComparison.Ordinal);
    }
    /// <summary>
    /// Without the Case's edit lease a tile states the report role it holds
    /// and offers nothing that would change it: no select, no tool, no form.
    /// </summary>
    [Fact]
    public async Task TheImageTilesCarryNoReportControlWithoutTheLease()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
                Substitute<ICaseAssetPreparationQueries>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=files");
        var tiles = ImageGrid(html);

        Assert.Contains("data-image-report-read", tiles, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=SetImageInReport", tiles, StringComparison.Ordinal);
        Assert.DoesNotContain("data-image-full-page", tiles, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=SaveAssetPreparation", tiles, StringComparison.Ordinal);

        var panel = Section(html, "section-report-title");
        Assert.DoesNotContain("data-report-images", panel, StringComparison.Ordinal);
    }

    /// <summary>
    /// U5: each editable card supplies the state the workspace script stages
    /// into the one Case Save form. The cards deliberately contain no local
    /// post shape or command because crop, reset, rotation and role changes
    /// are all saved with the Case.
    /// </summary>
    [Fact]
    public async Task TheEditableTilesStagePreparationForTheSingleCaseSave()
    {
        var fixture = new PreparedImages();
        var store = fixture.Store();
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseAssetPreparationQueries>(services, store);
        });

        var leased = await workspace.GetWorkspaceAsync();
        var files = await GetFilesFragmentAsync(workspace, leased);
        // MapStaticAssets fingerprints the served file name, so the assertion
        // names the asset rather than the exact path the tag helper writes.
        Assert.Contains("js/case-workspace", leased, StringComparison.Ordinal);

        // The Files section stages through the image tiles themselves: the
        // same occurrence, version and crop the Report card carries, so a crop
        // taken on either lands in the one Case form.
        var tiles = ImageGrid(files);
        foreach (var hook in new[]
        {
            "data-preparation-card",
            "data-preparation-occurrence=",
            "data-preparation-version=",
            "data-preparation-crop-left=",
            "data-preparation-crop-top=",
            "data-preparation-crop-width=",
            "data-preparation-crop-height=",
            "data-preparation-preview=",
            "data-preparation-crop"
        })
        {
            Assert.Contains(hook, tiles, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("handler=SaveAssetPreparation", tiles, StringComparison.Ordinal);

        foreach (var panel in new[] { tiles })
        {
            Assert.Contains("data-preparation-card", panel, StringComparison.Ordinal);
            foreach (var occurrenceId in new[]
            {
                fixture.CloseUpOccurrenceId,
                fixture.OverviewOccurrenceId,
                fixture.FirstSupportingOccurrenceId, fixture.SecondSupportingOccurrenceId
            })
            {
                var card = Card(panel, occurrenceId);
                foreach (var hook in new[]
                {
                    "data-preparation-card",
                    "data-preparation-occurrence=",
                    "data-preparation-version=",
                    "data-preparation-in-report=\"true\"",
                    "data-preparation-rotation=",
                    "data-preparation-crop-left=",
                    "data-preparation-crop-top=",
                    "data-preparation-crop-width=",
                    "data-preparation-crop-height=",
                    "data-preparation-order",
                    "data-preparation-rotate",
                    "data-image-full-page",
                    "data-image-in-report",
                    "data-preparation-crop"
                })
                {
                    Assert.Contains(hook, card, StringComparison.Ordinal);
                }
                Assert.DoesNotContain("handler=SaveAssetPreparation", card, StringComparison.Ordinal);
                Assert.DoesNotContain("handler=ResetAssetPreparation", card, StringComparison.Ordinal);
                Assert.DoesNotContain("name=\"edits[", card, StringComparison.Ordinal);
            }

            foreach (var occurrenceId in new[]
            {
                fixture.FirstSupportingOccurrenceId,
                fixture.SecondSupportingOccurrenceId
            })
            {
                Assert.Contains("data-preparation-order=", Card(panel, occurrenceId), StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// The Files section's image grid and nothing around it, so an assertion
    /// about the tiles is never answered by the document rows or the upload
    /// requests beside them.
    /// </summary>
    private static string ImageGrid(string html)
    {
        var marker = html.IndexOf("data-image-grid>", StringComparison.Ordinal);
        Assert.True(marker >= 0, "The Images tab grid is not rendered.");
        var start = html.LastIndexOf("<ul", marker, StringComparison.Ordinal);
        var end = html.IndexOf("</ul>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The Images tab grid is not closed.");
        return html[start..end];
    }

    /// <summary>
    /// The grid's tiles, one string each, so an assertion about one tile is
    /// never answered by its neighbour. Tiles do not nest.
    /// </summary>
    private static string[] Tiles(string grid) =>
    [
        .. grid.Split("<li", StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
    ];

    /// <summary>
    /// One occurrence's tile within a section. v28 P50 moved the report role
    /// and its tools onto the image tile itself, so a card is the tile's own
    /// list item.
    /// </summary>
    private static string Card(string panel, Guid occurrenceId)
    {
        var marker = panel.IndexOf($"data-preparation-occurrence=\"{occurrenceId:D}\"", StringComparison.Ordinal);
        Assert.True(marker >= 0, $"The card for '{occurrenceId:D}' is not rendered.");
        var start = panel.LastIndexOf("<li", marker, StringComparison.Ordinal);
        var end = panel.IndexOf("</li>", marker, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"The card for '{occurrenceId:D}' is not closed.");
        return panel[start..(end + "</li>".Length)];
    }

    private static void AssertImageActionVisibility(string card, bool visible)
    {
        var fullPage = Regex.Match(card, "<button[^>]*data-image-full-page[^>]*>", RegexOptions.CultureInvariant);
        var inReport = Regex.Match(card, "<button[^>]*data-image-in-report[^>]*>", RegexOptions.CultureInvariant);
        Assert.True(fullPage.Success, "The Full page action is not rendered.");
        Assert.True(inReport.Success, "In report is not rendered.");
        Assert.Contains($"aria-pressed=\"{(visible ? "true" : "false")}\"", inReport.Value, StringComparison.Ordinal);
        if (visible)
        {
            Assert.DoesNotContain("hidden", fullPage.Value, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("hidden", fullPage.Value, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The report-preparation queries the workspace reads. The query answers
    /// in the order the persisted store answers — role, then supporting order
    /// — so the page is exercised against the shape it really receives.
    /// </summary>


    [Fact]
    public async Task TheLazyFilesFragmentOffersImagePreparationFromWritableCaseFields()
    {
        var writable = new PreparedImages().Store(CaseLifecycleState.NotReady);
        using var writableWorkspace = await EnterEditModeAsync(writable, services =>
            Substitute<ICaseAssetPreparationQueries>(services, writable));
        using var writableRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Cases/{writable.CaseId:D}/Section?section=files");
        writableRequest.Headers.Add("X-Pegasus-Edit-Lease", writable.LeaseToken);

        using var writableResponse = await writableWorkspace.Client.SendAsync(writableRequest);
        writableResponse.EnsureSuccessStatusCode();
        var writableFragment = await writableResponse.Content.ReadAsStringAsync();

        Assert.Contains("image-tile", writableFragment, StringComparison.Ordinal);
        Assert.Contains("data-preparation-crop", writableFragment, StringComparison.Ordinal);
        Assert.DoesNotContain("report-images", writableFragment, StringComparison.Ordinal);

        // A Held Case: In report and Tag stay under the lease, while Case-save image preparation is absent.
        var held = new PreparedImages().Store(CaseLifecycleState.Held);
        using var heldWorkspace = await EnterEditModeAsync(held, services =>
            Substitute<ICaseAssetPreparationQueries>(services, held));
        using var heldRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Cases/{held.CaseId:D}/Section?section=files");
        heldRequest.Headers.Add("X-Pegasus-Edit-Lease", held.LeaseToken);

        using var heldResponse = await heldWorkspace.Client.SendAsync(heldRequest);
        heldResponse.EnsureSuccessStatusCode();
        var heldFragment = await heldResponse.Content.ReadAsStringAsync();

        Assert.Contains("data-image-in-report", heldFragment, StringComparison.Ordinal);
        Assert.Contains("data-tag-picker", heldFragment, StringComparison.Ordinal);
        Assert.DoesNotContain("data-preparation-crop", heldFragment, StringComparison.Ordinal);
        Assert.DoesNotContain("data-preparation-rotate", heldFragment, StringComparison.Ordinal);
        Assert.DoesNotContain("data-image-full-page", heldFragment, StringComparison.Ordinal);
        Assert.DoesNotContain("data-preparation-order", heldFragment, StringComparison.Ordinal);
    }

    /// <summary>
    /// The case history table shows the resolved actor name, never the
    /// raw actor subject id (docs/design/README.md "Enforced presentation rules",
    /// "No raw identifiers") — a Staff row shows its username and an Automation row shows
    /// the client label, not either GUID.
    /// </summary>
}
