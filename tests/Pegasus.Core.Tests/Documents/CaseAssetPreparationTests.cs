using Pegasus.Core.Documents;

namespace Pegasus.Core.Tests.Documents;

public sealed class CaseAssetPreparationTests
{
    private static readonly Guid CaseId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly IReadOnlyDictionary<Guid, DocumentVersion> NoConfirmedSources =
        new Dictionary<Guid, DocumentVersion>();

    private static CaseAssetPreparation Item(
        Guid? occurrenceId = null,
        Guid? documentId = null,
        Guid? versionId = null,
        Guid? caseId = null,
        bool inReport = false,
        IReadOnlyList<Guid>? tags = null,
        int? order = null,
        CaseAssetRotation rotation = CaseAssetRotation.None,
        CaseAssetCrop? crop = null,
        string sha256 = "recorded-sha",
        string contentType = "image/jpeg",
        int sourceVersion = 1,
        long preparationVersion = 0,
        bool fullPage = false,
        DateTimeOffset? recordedAtUtc = null,
        string fileName = "image.jpg",
        bool canPrint = true,
        CaseAssetStoryPlace? story = null) =>
        new(
            caseId ?? CaseId,
            occurrenceId ?? Guid.NewGuid(),
            documentId ?? Guid.NewGuid(),
            versionId ?? Guid.NewGuid(),
            sourceVersion,
            sha256,
            contentType,
            inReport,
            order,
            rotation,
            crop ?? CaseAssetCrop.Full,
            preparationVersion,
            null,
            null,
            fullPage)
        {
            TagIds = tags ?? [],
            SourceFileName = fileName,
            RecordedAtUtc = recordedAtUtc ?? Now,
            CanPrint = canPrint,
            Story = story
        };

    private static DocumentVersion Confirmed(
        CaseAssetPreparation item,
        string? sha256 = null,
        string? mediaType = null,
        bool isCurrent = true,
        bool isRemoved = false,
        DocumentCustodyStatus status = DocumentCustodyStatus.Confirmed) =>
        new(
            item.VersionId,
            item.DocumentId,
            item.SourceVersion,
            "file.jpg",
            mediaType ?? item.SourceContentType,
            1,
            sha256 ?? item.SourceSha256,
            status,
            Now,
            "Staff:test",
            isCurrent,
            isRemoved,
            null);

    /// <summary>
    /// More than one image may carry the Overview or Close-up tag (operator,
    /// 26 September 2026): the save accepts it, and the report takes the first.
    /// </summary>
    [Fact]
    public void TwoImagesTaggedOverviewSaveAndTheFirstInOrderPrintsAsTheOverview()
    {
        var first = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId], order: 1);
        var second = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId], order: 2);

        var saved = CaseAssetPreparationPolicy.ValidateSet(CaseId, [second, first], NoConfirmedSources);
        var report = CaseAssetPreparationPolicy.ForReport(saved);

        Assert.Equal(2, saved.Count);
        Assert.Equal(
            [(first.OccurrenceId, CaseAssetReportRole.Overview), (second.OccurrenceId, CaseAssetReportRole.Supporting)],
            report.Select(image => (image.OccurrenceId, image.Role)).ToArray());
    }

    [Fact]
    public void AReportWithoutTaggedImagesIsNotASaveBlock()
    {
        var untagged = new[] { Item(inReport: true, order: 1) };

        var result = CaseAssetPreparationPolicy.ValidateSet(CaseId, untagged, NoConfirmedSources);

        Assert.True(Assert.Single(result).InReport);
        Assert.All(
            CaseAssetPreparationPolicy.ForReport(result),
            image => Assert.Equal(CaseAssetReportRole.Supporting, image.Role));
    }
    [Theory]
    [InlineData(-0.1, 0, 0.5, 0.5)]
    [InlineData(0, -0.1, 0.5, 0.5)]
    [InlineData(0, 0, 0, 0.5)]
    [InlineData(0, 0, 0.5, 0)]
    [InlineData(0.6, 0, 0.6, 0.5)]
    [InlineData(0, 0.6, 0.5, 0.6)]
    [InlineData(1.1, 0, 0.5, 0.5)]
    public void InvalidOrOutOfRangeCropFailsClosed(double left, double top, double width, double height)
    {
        var crop = new CaseAssetCrop((decimal)left, (decimal)top, (decimal)width, (decimal)height);
        Assert.Throws<ArgumentOutOfRangeException>(crop.Validate);
    }

    [Fact]
    public void EmptyZeroAreaCropFailsClosed()
    {
        var crop = new CaseAssetCrop(0.2m, 0.2m, 0m, 0m);
        Assert.Throws<ArgumentOutOfRangeException>(crop.Validate);
    }

    [Fact]
    public void CropWithMoreThanSevenDecimalPlacesFailsClosed()
    {
        var crop = new CaseAssetCrop(0.123456789m, 0m, 0.5m, 0.5m);
        Assert.Throws<ArgumentOutOfRangeException>(crop.Validate);
    }

    [Fact]
    public void FullCropValidatesCleanlyAndIsRecognizedAsFull()
    {
        CaseAssetCrop.Full.Validate();
        Assert.True(CaseAssetCrop.Full.IsFull);
        Assert.False(new CaseAssetCrop(0.1m, 0.1m, 0.5m, 0.5m).IsFull);
    }

    [Theory]
    [InlineData(CaseAssetRotation.None)]
    [InlineData(CaseAssetRotation.Clockwise90)]
    [InlineData(CaseAssetRotation.Half)]
    [InlineData(CaseAssetRotation.Clockwise270)]
    public void EachDefinedRotationIsAccepted(CaseAssetRotation rotation)
    {
        var item = Item(inReport: true, rotation: rotation);

        var result = CaseAssetPreparationPolicy.ValidateSet(CaseId, [item], NoConfirmedSources);

        Assert.Equal(rotation, Assert.Single(result).Rotation);
    }

    [Fact]
    public void AnUndefinedRotationFailsClosed()
    {
        var item = Item(inReport: true, rotation: (CaseAssetRotation)45);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CaseAssetPreparationPolicy.ValidateSet(CaseId, [item], NoConfirmedSources));
    }

    [Fact]
    public void CropFractionsAreCarriedThroughUnchangedWhenRotationChanges()
    {
        // The crop convention is fractions of the already-rotated source: the
        // policy never re-derives the crop for a different rotation, so
        // saving the same crop values under two different rotations keeps
        // them byte-identical.
        var crop = new CaseAssetCrop(0.1m, 0.1m, 0.5m, 0.5m);
        var rotated = Item(inReport: true, rotation: CaseAssetRotation.Clockwise90, crop: crop);

        var validated = Assert.Single(
            CaseAssetPreparationPolicy.ValidateSet(CaseId, [rotated], NoConfirmedSources));

        Assert.Equal(crop, validated.Crop);
        Assert.Equal(CaseAssetRotation.Clockwise90, validated.Rotation);
    }

    /// <summary>
    /// The save numbers the images in the report by their places (operator,
    /// 7 October 2026): the Overview 1 and the Close-up 2 whatever order they
    /// were given, then the rest in staff order.
    /// </summary>
    [Fact]
    public void ReorderingTheImagesInTheReportRenormalizesToTheirPlaces()
    {
        var a = Item(inReport: true, order: 1);
        var b = Item(inReport: true, tags: [ImageTagVocabulary.CloseUpId], order: 2);
        var c = Item(inReport: true, order: 9);
        var overview = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId], order: 7);
        var unordered = Item(inReport: true);

        var result = CaseAssetPreparationPolicy.ValidateSet(CaseId, [a, unordered, b, c, overview], NoConfirmedSources);

        Assert.Equal(
            [overview.OccurrenceId, b.OccurrenceId, a.OccurrenceId, c.OccurrenceId, unordered.OccurrenceId],
            result.OrderBy(item => item.Order).Select(item => item.OccurrenceId).ToArray());
        Assert.Equal([1, 2, 3, 4, 5], result.OrderBy(item => item.Order).Select(item => item.Order).ToArray());
    }

    [Fact]
    public void ReplayingAnAlreadyNormalizedSetIsIdempotent()
    {
        var a = Item(inReport: true, order: 5);
        var b = Item(inReport: true, order: 2);

        var first = CaseAssetPreparationPolicy.ValidateSet(CaseId, [a, b], NoConfirmedSources);
        var second = CaseAssetPreparationPolicy.ValidateSet(CaseId, first, NoConfirmedSources);

        Assert.Equal(
            first.OrderBy(item => item.OccurrenceId).Select(item => (item.OccurrenceId, item.Order)),
            second.OrderBy(item => item.OccurrenceId).Select(item => (item.OccurrenceId, item.Order)));
    }

    [Fact]
    public void AnImageOutOfTheReportClaimsNoPageOfItsOwn()
    {
        var item = Item(inReport: false, rotation: CaseAssetRotation.Half, fullPage: true);

        var result = Assert.Single(CaseAssetPreparationPolicy.ValidateSet(CaseId, [item], NoConfirmedSources));

        Assert.False(result.InReport);
        Assert.Null(result.Order);
        Assert.False(result.FullPage);
        Assert.Equal(CaseAssetRotation.Half, result.Rotation);
    }

    [Fact]
    public void AnImageOutOfTheReportCannotCarryAnOrder()
    {
        var item = Item(inReport: false, order: 1);
        Assert.Throws<InvalidOperationException>(() =>
            CaseAssetPreparationPolicy.ValidateSet(CaseId, [item], NoConfirmedSources));
    }

    [Fact]
    public void UnsupportedMediaFailsClosedOnlyInTheReport()
    {
        var inReport = Item(inReport: true, contentType: "application/pdf");
        Assert.Throws<InvalidOperationException>(() =>
            CaseAssetPreparationPolicy.ValidateSet(CaseId, [inReport], NoConfirmedSources));

        var outOfReport = Item(inReport: false, contentType: "application/pdf");
        Assert.Single(CaseAssetPreparationPolicy.ValidateSet(CaseId, [outOfReport], NoConfirmedSources));
    }
    [Fact]
    public void HashMismatchAgainstTheCurrentConfirmedSourceFailsClosed()
    {
        var item = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId], sha256: "recorded-hash");
        var confirmed = Confirmed(item, sha256: "different-hash");

        Assert.Throws<InvalidOperationException>(() =>
            CaseAssetPreparationPolicy.ValidateSet(
                CaseId,
                [item],
                new Dictionary<Guid, DocumentVersion> { [item.OccurrenceId] = confirmed }));
    }

    [Fact]
    public void ASupersededNoLongerCurrentSourceFailsClosed()
    {
        var item = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId]);
        var confirmed = Confirmed(item, isCurrent: false);

        Assert.Throws<InvalidOperationException>(() =>
            CaseAssetPreparationPolicy.ValidateSet(
                CaseId,
                [item],
                new Dictionary<Guid, DocumentVersion> { [item.OccurrenceId] = confirmed }));
    }

    [Fact]
    public void ALogicallyRemovedSourceFailsClosed()
    {
        var item = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId]);
        var confirmed = Confirmed(item, isRemoved: true);

        Assert.Throws<InvalidOperationException>(() =>
            CaseAssetPreparationPolicy.ValidateSet(
                CaseId,
                [item],
                new Dictionary<Guid, DocumentVersion> { [item.OccurrenceId] = confirmed }));
    }

    [Fact]
    public void ANotYetConfirmedSourceFailsClosed()
    {
        var item = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId]);
        var confirmed = Confirmed(item, status: DocumentCustodyStatus.Pending);

        Assert.Throws<InvalidOperationException>(() =>
            CaseAssetPreparationPolicy.ValidateSet(
                CaseId,
                [item],
                new Dictionary<Guid, DocumentVersion> { [item.OccurrenceId] = confirmed }));
    }

    [Fact]
    public void ACrossCaseAssetIsRejected()
    {
        var otherCase = Item(caseId: Guid.NewGuid(), inReport: true, order: 1);
        Assert.Throws<InvalidOperationException>(() =>
            CaseAssetPreparationPolicy.ValidateSet(CaseId, [otherCase], NoConfirmedSources));
    }

    /// <summary>
    /// The tag decides how an image in the report prints (operator, 7 October
    /// 2026): the first image tagged Overview at place 1, then the first other
    /// one tagged Close-up at place 2, then the rest in order as Supporting.
    /// An image out of the report never prints, whatever it is tagged.
    /// </summary>
    [Fact]
    public void ForReportPrintsTheTaggedOverviewThenCloseUpThenTheRestInOrder()
    {
        var closeUp = Item(inReport: true, tags: [ImageTagVocabulary.CloseUpId], order: 3, fullPage: true);
        var overview = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId], order: 4);
        var supportingTwo = Item(inReport: true, order: 2);
        var supportingOne = Item(inReport: true, order: 1);
        var outOfReport = Item(inReport: false, tags: [ImageTagVocabulary.CloseUpId]);

        var report = CaseAssetPreparationPolicy.ForReport(
            [supportingTwo, closeUp, outOfReport, overview, supportingOne]);

        Assert.Equal(
            [
                (overview.OccurrenceId, CaseAssetReportRole.Overview, (int?)1),
                (closeUp.OccurrenceId, CaseAssetReportRole.CloseUp, (int?)2),
                (supportingOne.OccurrenceId, CaseAssetReportRole.Supporting, (int?)3),
                (supportingTwo.OccurrenceId, CaseAssetReportRole.Supporting, (int?)4),
            ],
            report.Select(item => (item.OccurrenceId, item.Role, item.Order)).ToArray());
        Assert.True(report[1].FullPage);
    }

    /// <summary>
    /// Only an image that can print counts (operator, 26 September 2026): one
    /// still being stored, superseded or removed is not one of the report's
    /// images, whatever it is tagged, and the next one tagged the same prints.
    /// </summary>
    [Fact]
    public void AnImageThatCannotPrintIsNotOneOfTheReportsImages()
    {
        var arriving = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId], order: 1, canPrint: false);
        var overview = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId], order: 2);
        var supporting = Item(inReport: true, order: 3);

        var report = CaseAssetPreparationPolicy.ForReport([arriving, overview, supporting]);

        Assert.Equal(
            [
                (overview.OccurrenceId, CaseAssetReportRole.Overview, (int?)1),
                (supporting.OccurrenceId, CaseAssetReportRole.Supporting, (int?)2),
            ],
            report.Select(item => (item.OccurrenceId, item.Role, item.Order)).ToArray());
    }

    /// <summary>
    /// Images nobody has ordered follow the order they arrived, then their
    /// file names, never their identifiers: the gallery, the supporting
    /// images and the first image tagged Overview all read this order, and
    /// the save numbers them by place, the Overview first.
    /// </summary>
    [Fact]
    public void ImagesWithNoOrderFollowArrivalThenFileName()
    {
        // Identifiers run against arrival, so an identifier order would fail.
        var firstIn = Item(
            occurrenceId: Guid.Parse("f0000000-0000-0000-0000-000000000000"),
            inReport: true, tags: [ImageTagVocabulary.OverviewId], recordedAtUtc: Now, fileName: "b.jpg");
        var sameMomentEarlierName = Item(
            occurrenceId: Guid.Parse("e0000000-0000-0000-0000-000000000000"),
            inReport: true, recordedAtUtc: Now.AddMinutes(1), fileName: "img_0001.jpg");
        var sameMomentLaterName = Item(
            occurrenceId: Guid.Parse("d0000000-0000-0000-0000-000000000000"),
            inReport: true, tags: [ImageTagVocabulary.OverviewId], recordedAtUtc: Now.AddMinutes(1), fileName: "IMG_0002.jpg");
        var lastIn = Item(
            occurrenceId: Guid.Parse("a0000000-0000-0000-0000-000000000000"),
            inReport: true, recordedAtUtc: Now.AddMinutes(2), fileName: "a.jpg");
        var ordered = Item(inReport: true, order: 1, recordedAtUtc: Now.AddMinutes(3), fileName: "z.jpg");

        var report = CaseAssetPreparationPolicy.ForReport(
            [lastIn, sameMomentLaterName, ordered, sameMomentEarlierName, firstIn]);

        Assert.Equal(
            [
                (firstIn.OccurrenceId, CaseAssetReportRole.Overview),
                (ordered.OccurrenceId, CaseAssetReportRole.Supporting),
                (sameMomentEarlierName.OccurrenceId, CaseAssetReportRole.Supporting),
                (sameMomentLaterName.OccurrenceId, CaseAssetReportRole.Supporting),
                (lastIn.OccurrenceId, CaseAssetReportRole.Supporting),
            ],
            report.Select(item => (item.OccurrenceId, item.Role)).ToArray());

        var saved = CaseAssetPreparationPolicy.ValidateSet(
            CaseId, [lastIn, sameMomentLaterName, ordered, sameMomentEarlierName, firstIn], NoConfirmedSources);
        Assert.Equal(
            [
                firstIn.OccurrenceId, ordered.OccurrenceId, sameMomentEarlierName.OccurrenceId,
                sameMomentLaterName.OccurrenceId, lastIn.OccurrenceId,
            ],
            saved.OrderBy(item => item.Order).Select(item => item.OccurrenceId).ToArray());
    }

    /// <summary>
    /// A photo link's photos nobody has ordered follow its story (batch,
    /// group, sequence, ordinal), whatever order their uploads arrived in.
    /// </summary>
    [Fact]
    public void AnUnorderedPhotoLinkFollowsItsStory()
    {
        var capture = Guid.NewGuid();
        var dashboard = Item(inReport: true, recordedAtUtc: Now, story: Story(capture, group: 16, sequence: 1));
        var secondOverview = Item(inReport: true, recordedAtUtc: Now.AddMinutes(1), story: Story(capture, group: 1, sequence: 2));
        var laterBatch = Item(inReport: true, recordedAtUtc: Now.AddMinutes(2), story: Story(capture, group: 1, sequence: 1, batch: 2));
        var firstOverview = Item(inReport: true, recordedAtUtc: Now.AddMinutes(3), story: Story(capture, group: 1, sequence: 1));

        Assert.Equal(
            [firstOverview.OccurrenceId, secondOverview.OccurrenceId, dashboard.OccurrenceId, laterBatch.OccurrenceId],
            ReportOrder([dashboard, secondOverview, laterBatch, firstOverview]));
    }

    /// <summary>
    /// An order an engineer set is never changed: an ordered photo
    /// keeps its place ahead of the unordered ones, and is not pulled into
    /// its link's story block.
    /// </summary>
    [Fact]
    public void AnEngineersOrderIsKeptAheadOfTheStory()
    {
        var capture = Guid.NewGuid();
        var orderedLast = Item(inReport: true, order: 1, recordedAtUtc: Now, story: Story(capture, group: 16, sequence: 1));
        var orderedFirst = Item(inReport: true, order: 2, recordedAtUtc: Now, story: Story(capture, group: 1, sequence: 1));
        var unorderedPlate = Item(inReport: true, recordedAtUtc: Now.AddMinutes(1), story: Story(capture, group: 14, sequence: 1));
        var unorderedOverview = Item(inReport: true, recordedAtUtc: Now.AddMinutes(2), story: Story(capture, group: 1, sequence: 2));

        Assert.Equal(
            [orderedLast.OccurrenceId, orderedFirst.OccurrenceId, unorderedOverview.OccurrenceId, unorderedPlate.OccurrenceId],
            ReportOrder([unorderedPlate, orderedFirst, unorderedOverview, orderedLast]));
    }

    /// <summary>
    /// Other channels keep arrival order: the link's photos stand as
    /// one block where its first photo arrived among them.
    /// </summary>
    [Fact]
    public void OtherChannelsKeepArrivalOrderAroundTheStoryBlock()
    {
        var capture = Guid.NewGuid();
        var firstMail = Item(inReport: true, recordedAtUtc: Now, fileName: "mail-1.jpg");
        var secondStory = Item(inReport: true, recordedAtUtc: Now.AddMinutes(1), story: Story(capture, group: 1, sequence: 2));
        var secondMail = Item(inReport: true, recordedAtUtc: Now.AddMinutes(2), fileName: "mail-2.jpg");
        var firstStory = Item(inReport: true, recordedAtUtc: Now.AddMinutes(3), story: Story(capture, group: 1, sequence: 1));
        var thirdMail = Item(inReport: true, recordedAtUtc: Now.AddMinutes(4), fileName: "mail-3.jpg");

        Assert.Equal(
            [firstMail.OccurrenceId, firstStory.OccurrenceId, secondStory.OccurrenceId, secondMail.OccurrenceId, thirdMail.OccurrenceId],
            ReportOrder([thirdMail, firstStory, secondMail, secondStory, firstMail]));
    }

    /// <summary>Two photo links are two blocks, each where its own first photo arrived.</summary>
    [Fact]
    public void TwoPhotoLinksAreTwoBlocks()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var firstLate = Item(inReport: true, recordedAtUtc: Now, story: Story(first, group: 1, sequence: 2));
        var secondLate = Item(inReport: true, recordedAtUtc: Now.AddMinutes(1), story: Story(second, group: 1, sequence: 2));
        var firstEarly = Item(inReport: true, recordedAtUtc: Now.AddMinutes(2), story: Story(first, group: 1, sequence: 1));
        var secondEarly = Item(inReport: true, recordedAtUtc: Now.AddMinutes(3), story: Story(second, group: 1, sequence: 1));

        Assert.Equal(
            [firstEarly.OccurrenceId, firstLate.OccurrenceId, secondEarly.OccurrenceId, secondLate.OccurrenceId],
            ReportOrder([secondEarly, firstEarly, secondLate, firstLate]));
    }

    /// <summary>
    /// The tags still fix the first two places (operator, 7 October 2026):
    /// a story photo tagged Overview prints first, and the rest of the story
    /// follows in order.
    /// </summary>
    [Fact]
    public void TheTaggedPlacesStandOverTheStory()
    {
        var capture = Guid.NewGuid();
        var firstOverview = Item(inReport: true, recordedAtUtc: Now, story: Story(capture, group: 1, sequence: 1));
        var plate = Item(inReport: true, recordedAtUtc: Now.AddMinutes(1), story: Story(capture, group: 14, sequence: 1));
        var tagged = Item(
            inReport: true, tags: [ImageTagVocabulary.OverviewId], recordedAtUtc: Now.AddMinutes(2),
            story: Story(capture, group: 16, sequence: 1));

        var report = CaseAssetPreparationPolicy.ForReport([plate, tagged, firstOverview]);

        Assert.Equal(
            [
                (tagged.OccurrenceId, CaseAssetReportRole.Overview),
                (firstOverview.OccurrenceId, CaseAssetReportRole.Supporting),
                (plate.OccurrenceId, CaseAssetReportRole.Supporting),
            ],
            report.Select(item => (item.OccurrenceId, item.Role)).ToArray());
    }

    private static CaseAssetStoryPlace Story(Guid captureId, int group, int sequence, int batch = 1) =>
        new(captureId, batch, group, sequence, Ordinal: sequence);

    private static Guid[] ReportOrder(IReadOnlyList<CaseAssetPreparation> items) =>
        [.. CaseAssetPreparationPolicy.ForReport(items).Select(image => image.OccurrenceId)];

    /// <summary>One image tagged both Overview and Close-up takes the Overview's place alone.</summary>
    [Fact]
    public void AnImageTaggedOverviewAndCloseUpPrintsOnceAsTheOverview()
    {
        var both = Item(inReport: true, tags: [ImageTagVocabulary.OverviewId, ImageTagVocabulary.CloseUpId], order: 1);

        var image = Assert.Single(CaseAssetPreparationPolicy.ForReport([both]));

        Assert.Equal(CaseAssetReportRole.Overview, image.Role);
    }

    [Theory]
    [InlineData("00000000-0000-4000-8000-0000000017a3", true)]
    [InlineData("00000000-0000-4000-8000-0000000017a4", true)]
    [InlineData("00000000-0000-4000-8000-0000000017a1", false)]
    [InlineData("00000000-0000-4000-8000-0000000017a2", false)]
    public void ThirdPartyAndReflectionTakeAnImageOutOfTheReport(string tagId, bool takesOut)
    {
        Assert.Equal(takesOut, ImageTagVocabulary.TakesImageOutOfReport(Guid.Parse(tagId)));
    }
}