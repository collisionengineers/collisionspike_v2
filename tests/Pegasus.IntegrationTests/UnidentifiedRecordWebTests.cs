using System.Net;
using System.Text.Encodings.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.AiWork;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// v26 Unidentified record (received file D2, D5): the record hosts what the
/// removed received-file page did. Close with reason moves the item under the
/// Cases list's Closed filter with its reason; Reopen brings it back; the page
/// links to no receipt page.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class UnidentifiedRecordWebTests
{
    [Fact]
    public async Task TheRecordLinksToNoReceiptPage()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (receiptId, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.DoesNotContain("data-record-kind", html, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-state=\"open\"", html, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-action=\"close\"", html, StringComparison.Ordinal);
        // Back to Cases opens Unassigned Images on its open Unidentified items.
        Assert.Contains("href=\"/Cases?tab=unassigned&amp;show=unidentified\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"href=\"/Received/{receiptId:D}/Source\"", html, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-source-unavailable", html, StringComparison.Ordinal);
        Assert.DoesNotContain("View file", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CloseWithReasonListsTheItemUnderClosedAndReopenBringsItBack()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, reference) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);
        const string reason = "The claim numbers do not match; PCH asked to reissue the instruction";

        using var closed = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Close", new()
        {
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = reason
        });
        Assert.Equal(HttpStatusCode.Redirect, closed.StatusCode);

        var record = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-state=\"closed\"", record, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-action=\"reopen\"", record, StringComparison.Ordinal);
        Assert.Contains("href=\"/Cases?tab=unassigned&amp;show=closed\"", record, StringComparison.Ordinal);
        Assert.Contains(reason, WebUtility.HtmlDecode(record), StringComparison.Ordinal);
        Assert.DoesNotContain("data-unidentified-action=\"close\"", record, StringComparison.Ordinal);

        var open = await IntakeWebDriver.GetHtmlAsync(client, "/Cases?tab=unassigned&show=unidentified");
        Assert.DoesNotContain($">{reference}</a>", open, StringComparison.Ordinal);
        var closedList = await IntakeWebDriver.GetHtmlAsync(client, "/Cases?tab=unassigned&show=closed");
        Assert.Contains($">{reference}</a>", closedList, StringComparison.Ordinal);
        Assert.Contains($"Closed · {reason}", WebUtility.HtmlDecode(closedList), StringComparison.Ordinal);

        using var reopened = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Reopen", new()
        {
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "PCH reissued the instruction under the same claim."
        });
        Assert.Equal(HttpStatusCode.Redirect, reopened.StatusCode);

        var back = await IntakeWebDriver.GetHtmlAsync(client, "/Cases?tab=unassigned&show=unidentified");
        Assert.Contains($">{reference}</a>", back, StringComparison.Ordinal);
        // The reopen begins a new occurrence, so a Work Centre dismissal before it no longer hides the row.
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var reopenedAt = (await store.HistoryAsync(itemId, CancellationToken.None)).Max(entry => entry.OccurredAtUtc);
        var row = Assert.Single(await store.ListQueueAsync(null, CancellationToken.None), item => item.Id == itemId);
        Assert.Equal(reopenedAt, row.OpenedAtUtc);
    }

    [Fact]
    public async Task ACloseWithoutAReasonIsRefusedAndTheItemStaysOpen()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Close", new()
        {
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = " "
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().GetAsync(itemId, CancellationToken.None);
        Assert.Equal(UnidentifiedState.Open, item!.State);
    }

    /// <summary>
    /// Operator, 12 October 2026: material that came in an e-mail offers Reply
    /// to that e-mail once the item is closed, when a mailbox can send.
    /// While it is open, Request again is that same reply, so Reply is not
    /// offered beside it.
    /// </summary>
    [Fact]
    public async Task AClosedItemFromAnEmailOffersReplyWhereAnOpenOneOffersRequestAgain()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var messageId = await SeedSourceMessageAsync(factory, sendReady: true);
        var (_, itemId, _) = await SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent, sourceMessageId: messageId);

        var open = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains(
            $"href=\"/Inbox?open={messageId:D}&amp;compose=reply\" data-unidentified-action=\"request-again\"",
            open,
            StringComparison.Ordinal);
        Assert.DoesNotContain("data-unidentified-action=\"reply\"", open, StringComparison.Ordinal);

        await CloseAsync(factory, client, itemId);

        var record = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-state=\"closed\"", record, StringComparison.Ordinal);
        Assert.Contains(
            $"href=\"/Inbox?open={messageId:D}&amp;compose=reply\" data-unidentified-action=\"reply\"",
            record,
            StringComparison.Ordinal);
        Assert.DoesNotContain("data-unidentified-action=\"request-again\"", record, StringComparison.Ordinal);
    }

    /// <summary>A closed item offers no Reply while no mailbox can send, the one its e-mail arrived in included.</summary>
    [Fact]
    public async Task AClosedItemOffersNoReplyWhileNoMailboxCanSend()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var messageId = await SeedSourceMessageAsync(factory, sendReady: false);
        var (_, itemId, _) = await SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent, sourceMessageId: messageId);

        await CloseAsync(factory, client, itemId);

        var record = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-state=\"closed\"", record, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Inbox?open={messageId:D}\" data-unidentified-action=\"open-message\"", record, StringComparison.Ordinal);
        Assert.DoesNotContain("data-unidentified-action=\"reply\"", record, StringComparison.Ordinal);
        Assert.DoesNotContain("compose=reply", record, StringComparison.Ordinal);
    }

    /// <summary>A stored original that opens through Open message never reads "Original file unavailable".</summary>
    [Fact]
    public async Task AStoredEmailSourceDoesNotReadUnavailable()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var messageId = await SeedSourceMessageAsync(factory, sendReady: false);
        IntakeAssetRecord[] stored =
        [
            new(
                Guid.NewGuid(), "uploaded source", "unreadable-document.pdf", "application/pdf",
                IntakeAssetKind.Source, IntakeAssetDisposition.Source, 2048,
                "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                "test-source-key", null, null, null, null, IncomingArtifactCustodyState.Confirmed)
        ];
        var (_, itemId, _) = await SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent, stored, sourceMessageId: messageId);

        var record = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.Contains("data-unidentified-action=\"open-message\"", record, StringComparison.Ordinal);
        Assert.DoesNotContain("data-unidentified-source-unavailable", record, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACouldNotBeReadItemSaysSo()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.CouldNotBeRead);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.Contains("data-unidentified-unreadable", html, StringComparison.Ordinal);
        Assert.Contains("Could not be read", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APdfWithSelectedPhotographsShowsOnlyThosePhotographsAndTheirCustodyState()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        const string sourceHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var source = new IntakeAssetRecord(
            Guid.NewGuid(), "uploaded source", "vehicle-images.pdf", "application/pdf",
            IntakeAssetKind.Source, IntakeAssetDisposition.Source, 2048, sourceHash,
            "test-source-key", null, null, null, null);
        var firstPhoto = new IntakeAssetRecord(
            Guid.NewGuid(), "vehicle-images.pdf, page 1, image 2", "damage-one.jpg", "image/jpeg",
            IntakeAssetKind.EmbeddedImage, IntakeAssetDisposition.Embedded, 121_652,
            "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", "test-photo-one-key",
            1, null, 547, 650, IncomingArtifactCustodyState.Confirmed);
        var secondPhoto = new IntakeAssetRecord(
            Guid.NewGuid(), "vehicle-images.pdf, page 1, image 3", "damage-two.jpg", "image/jpeg",
            IntakeAssetKind.EmbeddedImage, IntakeAssetDisposition.Embedded, 125_101,
            "DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD", "test-photo-two-key",
            1, null, 552, 650, IncomingArtifactCustodyState.Confirmed);
        var (receiptId, itemId, _) = await SeedOpenItemAsync(
            factory,
            UnidentifiedReasonCode.NoUsableIdentification,
            [source, firstPhoto, secondPhoto]);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.Contains("2 photographs extracted from the retained file.", html, StringComparison.Ordinal);
        Assert.Contains($"/Received/{receiptId:D}/Asset/{firstPhoto.Id:D}", html, StringComparison.Ordinal);
        Assert.Contains($"/Received/{receiptId:D}/Asset/{secondPhoto.Id:D}", html, StringComparison.Ordinal);
        Assert.Contains("Storage status unknown", html, StringComparison.Ordinal);
        Assert.Contains("Original file", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGroupOfProcessedPdfReceiptsShowsEachOriginalAndSelectedPhotograph()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, first, second) = await SeedGroupedPdfItemAsync(factory);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.Contains(first.Source.FileName, html, StringComparison.Ordinal);
        Assert.Contains(second.Source.FileName, html, StringComparison.Ordinal);
        Assert.Contains($"/Received/{first.ReceiptId:D}/Asset/{first.Photo.Id:D}", html, StringComparison.Ordinal);
        Assert.Contains($"/Received/{second.ReceiptId:D}/Asset/{second.Photo.Id:D}", html, StringComparison.Ordinal);
        Assert.Contains("2 photographs extracted from the retained files.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGroupItemListsEveryMembersReadingsInMemberOrder()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, _, _, readingIdsInMemberOrder) = await SeedGroupedReadingsAsync(factory);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        // The first member's two readings come before the second member's, though
        // the second member's was read earliest.
        var positions = readingIdsInMemberOrder
            .Select(readingId => html.IndexOf($"data-unidentified-reading=\"{readingId:D}\"", StringComparison.Ordinal))
            .ToArray();
        Assert.All(positions, position => Assert.True(position >= 0));
        Assert.Equal(positions.Order(), positions);
    }

    [Fact]
    public async Task AGroupItemPageReadsItsMemberReceiptsOnce()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: false, commandInterceptor: counter);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, first, second) = await SeedGroupedPdfItemAsync(factory);

        counter.Reset();
        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.Contains(first.Source.FileName, html, StringComparison.Ordinal);
        Assert.Contains(second.Source.FileName, html, StringComparison.Ordinal);
        // A whole-receipt read is a receipt statement and an Assets statement:
        // count the receipt statements. The context reads the members once and
        // the page draws from that read.
        Assert.Equal(
            1,
            counter.CountContaining(
                "[IntakeReceipts]",
                "[InstructionDrafts]",
                "[IntakeMailRouteDecisions]",
                "[IntakeManualAssociations]")
            - counter.CountContaining(
                "[IntakeReceipts]",
                "[IntakeAssets]",
                "[InstructionDrafts]",
                "[IntakeMailRouteDecisions]",
                "[IntakeManualAssociations]"));
        // The members' readings are one set read, which the page draws from.
        Assert.Equal(1, counter.CountContaining("[ImageVrmSuggestions]"));
    }

    [Fact]
    public async Task ListingSeveralReceiptsReadsTheirSuggestionsInOneCommand()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: false, commandInterceptor: counter);
        var (_, firstReceiptId, secondReceiptId, _) = await SeedGroupedReadingsAsync(factory);
        var unknownReceiptId = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>();

        counter.Reset();
        var byReceipt = await store.ListForReceiptsAsync(
            [firstReceiptId, secondReceiptId, unknownReceiptId, firstReceiptId],
            CancellationToken.None);
        Assert.True(
            counter.CountMentioning("[ImageVrmSuggestions]") == 1,
            "The suggestions were not read in exactly one command." + Environment.NewLine + counter.Describe());

        Assert.Equal(3, byReceipt.Count);
        Assert.Empty(byReceipt[unknownReceiptId]);
        foreach (var receiptId in new[] { firstReceiptId, secondReceiptId, unknownReceiptId })
        {
            Assert.Equal(await store.ListForReceiptAsync(receiptId, CancellationToken.None), byReceipt[receiptId]);
        }
        Assert.Equal(2, byReceipt[firstReceiptId].Count);
        Assert.Single(byReceipt[secondReceiptId]);

        counter.Reset();
        Assert.Empty(await store.ListForReceiptsAsync([], CancellationToken.None));
        Assert.True(
            counter.CountMentioning("[ImageVrmSuggestions]") == 0,
            "An empty request sent a command." + Environment.NewLine + counter.Describe());
    }

    [Fact]
    public async Task SendToAiQueuesOneUnidentifiedResolutionJobForTheItem()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, reference) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.NoUsableIdentification);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-action=\"send-to-ai\"", html, StringComparison.Ordinal);
        Assert.Contains("Send Unidentified to AI", html, StringComparison.Ordinal);

        using var sent = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=SendToAi", new()
        {
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });

        Assert.Equal(HttpStatusCode.Redirect, sent.StatusCode);
        Assert.Equal($"/Unidentified/{itemId:D}", sent.Headers.Location?.OriginalString);
        await using var scope = factory.Services.CreateAsyncScope();
        var job = Assert.Single(await scope.ServiceProvider
            .GetRequiredService<IAiJobQueries>()
            .ListOpenAsync(CancellationToken.None));
        // The job's input is the U reference alone, started by staff.
        Assert.Equal(AiJobKind.UnidentifiedResolution, job.Kind);
        Assert.Equal(itemId, job.SubjectId);
        Assert.Equal(reference, job.SubjectReference);
        Assert.Equal(ActorKind.Staff, job.CreatedByKind);
        Assert.False(string.IsNullOrWhiteSpace(job.Instruction));

        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("The Unidentified item was sent to AI.", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendToAiSurfacesTheAdministratorSwitchAndCreatesNoJob()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.NoUsableIdentification);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISendToAiControl>().SetEnabledAsync(
                false,
                ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                "Paused for the test.",
                Guid.NewGuid().ToString("N"),
                CancellationToken.None);
        }

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=SendToAi", new()
        {
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("AI work is not accepting new jobs.", after, StringComparison.Ordinal);
        await using var verify = factory.Services.CreateAsyncScope();
        Assert.Empty(await verify.ServiceProvider
            .GetRequiredService<IAiJobQueries>()
            .ListOpenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AClosedItemOffersNoSendToAiAndRefusesIt()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.NoUsableIdentification);
        using var closed = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Close", new()
        {
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "Not one of ours."
        });
        Assert.Equal(HttpStatusCode.Redirect, closed.StatusCode);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.DoesNotContain("data-unidentified-action=\"send-to-ai\"", html, StringComparison.Ordinal);

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=SendToAi", new()
        {
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider
            .GetRequiredService<IAiJobQueries>()
            .ListOpenAsync(CancellationToken.None));
    }

    /// <summary>
    /// Dismiss is offered only on a pending, suggested reading of an open item
    /// with a file of its own, and its handler follows that same rule.
    /// </summary>
    [Fact]
    public async Task DismissOnAPendingSuggestedReadingDismissesIt()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE", confidence: 0.5));
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, reading) = await UploadUnidentifiedImageAsync(factory, client);
        Assert.Equal(VrmRecognitionOutcomeKind.Suggested, reading.Outcome);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains($"id=\"dismiss-reason-{reading.Id:D}\"", html, StringComparison.Ordinal);

        using var dismissed = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=DismissReading", new()
        {
            ["suggestionId"] = reading.Id.ToString("D"),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "Not this vehicle."
        });

        Assert.Equal(HttpStatusCode.Redirect, dismissed.StatusCode);
        Assert.Equal(ImageVrmSuggestionDisposition.Dismissed, (await ReadingAsync(factory, reading)).Disposition);
        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("The registration reading was dismissed.", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DismissOnAReadingThatIsNotASuggestionIsRefusedAndTheReadingStaysPending()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, reading) = await UploadUnidentifiedImageAsync(factory, client);
        Assert.Equal(VrmRecognitionOutcomeKind.NoReadableResult, reading.Outcome);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains($"data-unidentified-reading=\"{reading.Id:D}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"id=\"dismiss-reason-{reading.Id:D}\"", html, StringComparison.Ordinal);

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=DismissReading", new()
        {
            ["suggestionId"] = reading.Id.ToString("D"),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "No plate is visible."
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Equal(ImageVrmSuggestionDisposition.Pending, (await ReadingAsync(factory, reading)).Disposition);
        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains(HtmlEncoder.Default.Encode(OperatorLabels.ActionNotApplied), after, StringComparison.Ordinal);
    }

    /// <summary>A lone uploaded image no confident read identified: its open item and its one reading.</summary>
    private static async Task<(Guid ItemId, ImageVrmSuggestion Reading)> UploadUnidentifiedImageAsync(
        IntakeWebApplicationFactory factory,
        HttpClient client)
    {
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        await using var scope = factory.Services.CreateAsyncScope();
        var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
            .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None);
        var open = Assert.IsType<UnidentifiedItem>(item);
        Assert.Equal(UnidentifiedState.Open, open.State);
        var reading = Assert.Single(await scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>()
            .ListForReceiptAsync(receiptId, CancellationToken.None));
        return (open.Id, reading);
    }

    private static async Task<ImageVrmSuggestion> ReadingAsync(
        IntakeWebApplicationFactory factory,
        ImageVrmSuggestion reading)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return Assert.Single(
            await scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>()
                .ListForReceiptAsync(reading.IntakeReceiptId, CancellationToken.None),
            candidate => candidate.Id == reading.Id);
    }

    private static async Task<(Guid ReceiptId, Guid ItemId, string Reference)> SeedOpenItemAsync(
        IntakeWebApplicationFactory factory,
        UnidentifiedReasonCode reasonCode,
        IReadOnlyList<IntakeAssetRecord>? assets = null,
        Guid? sourceMessageId = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receivedAt = services.GetRequiredService<TimeProvider>().GetUtcNow();
        const string sourceHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        assets ??=
        [
            new(
                Guid.NewGuid(), "uploaded source", "unreadable-document.pdf", "application/pdf",
                IntakeAssetKind.Source, IntakeAssetDisposition.Source, 2048, sourceHash,
                "test-source-key", null, null, null, null)
        ];
        var receipt = await services.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
            new IntakeReceiptDraft(
                "unreadable-document.pdf",
                "application/pdf",
                2048,
                sourceHash,
                new IntakeSourceIdentity(IntakeSourceChannel.ManualUpload, Guid.NewGuid().ToString("N")),
                receivedAt,
                receivedAt,
                "test-actor",
                IntakeDecision.NeedsSorting,
                "test decision reason",
                [],
                [],
                null,
                [],
                null,
                null,
                "test-reader",
                "1",
                null,
                null,
                Assets: assets),
            CancellationToken.None);
        var confirmedAssetIds = assets
            .Where(asset => asset.CustodyState == IncomingArtifactCustodyState.Confirmed)
            .Select(asset => asset.Id)
            .ToArray();
        if (confirmedAssetIds.Length != 0)
        {
            // StoreAsync records receipt metadata; custody confirmation is a
            // separate persisted fact, so make the synthetic fixture honest.
            await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
            await context.IntakeAssets
                .Where(asset => confirmedAssetIds.Contains(asset.Id))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(asset => asset.CustodyStatus, "confirmed"));
        }
        var registered = await services.GetRequiredService<IRegisterUnidentified>().ExecuteAsync(
            new(
                UnidentifiedOrigin.Receipt(receipt.Id),
                reasonCode,
                "The document could not be read.",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-record-test:{Guid.NewGuid():N}",
                receivedAt)
            {
                SourceMessageId = sourceMessageId
            },
            CancellationToken.None);
        return (receipt.Id, registered.Item.Id, registered.Item.Reference);
    }

    private static async Task<(Guid ItemId, (Guid ReceiptId, IntakeAssetRecord Source, IntakeAssetRecord Photo) First, (Guid ReceiptId, IntakeAssetRecord Source, IntakeAssetRecord Photo) Second)> SeedGroupedPdfItemAsync(
        IntakeWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receivedAt = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var groupId = Guid.NewGuid();
        var groupToken = Guid.NewGuid().ToString("N");
        var groupStore = services.GetRequiredService<IIntakeSubmissionGroupStore>();
        await groupStore.GetOrCreateAsync(
            groupId,
            IntakeSourceChannel.ManualUpload,
            groupToken,
            2,
            "test-actor",
            receivedAt,
            null,
            CancellationToken.None);

        var first = await StoreGroupedPdfReceiptAsync(0, "damage-report-one.pdf");
        var second = await StoreGroupedPdfReceiptAsync(1, "damage-report-two.pdf");
        var registered = await services.GetRequiredService<IRegisterUnidentified>().ExecuteAsync(
            new(
                UnidentifiedOrigin.SubmissionGroup(groupId),
                UnidentifiedReasonCode.NoUsableIdentification,
                "No readable registration was found in the photographs.",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-group-pdf-test:{Guid.NewGuid():N}",
                receivedAt),
            CancellationToken.None);
        return (registered.Item.Id, first, second);

        async Task<(Guid ReceiptId, IntakeAssetRecord Source, IntakeAssetRecord Photo)> StoreGroupedPdfReceiptAsync(
            int ordinal,
            string sourceFileName)
        {
            var sourceHash = ordinal == 0
                ? "1111111111111111111111111111111111111111111111111111111111111111"
                : "2222222222222222222222222222222222222222222222222222222222222222";
            var source = new IntakeAssetRecord(
                Guid.NewGuid(), "uploaded source", sourceFileName, "application/pdf",
                IntakeAssetKind.Source, IntakeAssetDisposition.Source, 2048, sourceHash,
                $"group-pdf-source-{ordinal}", null, null, null, null);
            var photo = new IntakeAssetRecord(
                Guid.NewGuid(), $"{sourceFileName}, page 1, image 1", $"damage-{ordinal + 1}.jpg", "image/jpeg",
                IntakeAssetKind.EmbeddedImage, IntakeAssetDisposition.Embedded, 121_652,
                ordinal == 0
                    ? "3333333333333333333333333333333333333333333333333333333333333333"
                    : "4444444444444444444444444444444444444444444444444444444444444444",
                $"group-pdf-photo-{ordinal}", 1, null, 547, 650,
                IncomingArtifactCustodyState.Confirmed);
            var sourceIdentity = new IntakeSourceIdentity(
                IntakeSourceChannel.ManualUpload,
                GroupedIntakeMemberToken.Create(groupToken, ordinal));
            var receipt = await services.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
                new IntakeReceiptDraft(
                    sourceFileName,
                    "application/pdf",
                    source.ContentLength,
                    sourceHash,
                    sourceIdentity,
                    receivedAt,
                    receivedAt,
                    "test-actor",
                    IntakeDecision.NeedsSorting,
                    "test decision reason",
                    [], [], null, [], null, null, "test-reader", "1", null, null,
                    Assets: [source, photo]),
                CancellationToken.None);
            await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
            {
                await context.IntakeAssets
                    .Where(asset => asset.Id == photo.Id)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(asset => asset.CustodyStatus, "confirmed"));
            }
            var staged = new IntakeStagedReceipt(
                Guid.NewGuid(), sourceFileName, "application/pdf", source.ContentLength, sourceHash,
                sourceIdentity, receivedAt, "test-actor", $"group-pdf-staged-{ordinal}", receivedAt);
            var workStore = services.GetRequiredService<IIntakeWorkStore>();
            var received = await workStore.ReceiveAsync(
                staged,
                $"group-pdf-work:{ordinal}:{Guid.NewGuid():N}",
                CancellationToken.None);
            await groupStore.AddMemberAsync(groupId, ordinal, received, CancellationToken.None);
            // Processing claims follow the same durable dispatch transition
            // as the Worker path rather than claiming a newly received item.
            var dispatch = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
                staged.Id, receivedAt, TimeSpan.FromMinutes(1), CancellationToken.None));
            await workStore.MarkDispatchedAsync(
                dispatch.Id, dispatch.LeaseToken!, receivedAt, CancellationToken.None);
            var claimed = await workStore.ClaimProcessingAsync(
                staged.Id, receivedAt, TimeSpan.FromMinutes(1), CancellationToken.None)
                ?? throw new InvalidOperationException("The test work item was not claimable.");
            await workStore.RecordEvaluationAsync(
                claimed.WorkItem.Id, claimed.WorkItem.LeaseToken!, receipt.Id, receivedAt, false, CancellationToken.None);
            await workStore.CompleteProcessingAsync(
                claimed.WorkItem.Id, claimed.WorkItem.LeaseToken!, receivedAt, CancellationToken.None);
            return (receipt.Id, source, photo);
        }
    }

    /// <summary>
    /// A grouped item whose first member holds two readings and whose second
    /// member holds one, read before either of the first member's. The reading
    /// ids come back in member order, each member's in time order.
    /// </summary>
    private static async Task<(Guid ItemId, Guid FirstReceiptId, Guid SecondReceiptId, Guid[] ReadingIdsInMemberOrder)> SeedGroupedReadingsAsync(
        IntakeWebApplicationFactory factory)
    {
        var (itemId, first, second) = await SeedGroupedPdfItemAsync(factory);
        var readAt = IntakeWebApplicationFactory.FixedUtcNow;
        var firstEarlier = await RecordReadingAsync(factory, first, "AB12CDE", readAt.AddMinutes(2));
        var firstLater = await RecordReadingAsync(factory, first, "CD34EFG", readAt.AddMinutes(3));
        var secondOnly = await RecordReadingAsync(factory, second, "EF56GHJ", readAt.AddMinutes(1));
        return (itemId, first.ReceiptId, second.ReceiptId, [firstEarlier, firstLater, secondOnly]);
    }

    private static async Task<Guid> RecordReadingAsync(
        IntakeWebApplicationFactory factory,
        (Guid ReceiptId, IntakeAssetRecord Source, IntakeAssetRecord Photo) member,
        string registration,
        DateTimeOffset occurredAtUtc)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var suggestion = await scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>().RecordAsync(
            new ImageVrmSuggestionDraft(
                member.ReceiptId,
                member.Photo.Id,
                member.Photo.StorageKey,
                member.Photo.ContentHash,
                "test-engine",
                "1",
                "test-models",
                VrmRecognitionOutcomeKind.Suggested,
                registration,
                0.95,
                null,
                null,
                $"unidentified-reading-test:{Guid.NewGuid():N}"),
            CancellationToken.None);
        // The factory's clock is fixed, so each reading is given its own time.
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        await context.ImageVrmSuggestions
            .Where(item => item.Id == suggestion.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.OccurredAtUtc, occurredAtUtc));
        return suggestion.Id;
    }

    private static async Task CloseAsync(IntakeWebApplicationFactory factory, HttpClient client, Guid itemId)
    {
        using var closed = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Close", new()
        {
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "Not our instruction"
        });
        Assert.Equal(HttpStatusCode.Redirect, closed.StatusCode);
    }

    /// <summary>
    /// A retained e-mail the material came in, in an approved mailbox that is
    /// Outgoing and send-ready, or Incoming only.
    /// </summary>
    private static async Task<Guid> SeedSourceMessageAsync(IntakeWebApplicationFactory factory, bool sendReady)
    {
        const string graphId = "unidentified-source";
        const string address = "desk@collisionengineers.co.uk";
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var nowUtc = services.GetRequiredService<TimeProvider>().GetUtcNow();
        Guid mailboxId;
        await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            mailboxId = await TestMailboxId.EnsureApprovedAsync(context, graphId, address, nowUtc.AddDays(-1));
            await context.SaveChangesAsync();
            var mailbox = await context.ApprovedMailboxes.SingleAsync(item => item.Id == mailboxId);
            mailbox.AllowOutgoing = sendReady;
            mailbox.SentFolderIdentity = "sent-items";
            mailbox.MailboxGeneration = Math.Max(1, mailbox.MailboxGeneration);
            await context.SaveChangesAsync();
        }

        var immutableId = $"{graphId}-{Guid.NewGuid():N}";
        await services.GetRequiredService<EfRetainedMailboxMessageStore>().RetainAsync(
            new(
                mailboxId,
                address,
                immutableId,
                $"{graphId.Length}:{graphId}{immutableId}",
                nowUtc.AddMinutes(-5),
                1024,
                new string('A', 64),
                new(
                    "inbox",
                    $"conversation-{immutableId}",
                    $"<{immutableId}@example.invalid>",
                    [],
                    "sender@example.invalid",
                    "A Sender",
                    [address],
                    [],
                    [],
                    "Unreadable instruction",
                    "Please see the attached file.",
                    [],
                    IsRead: false),
                nowUtc),
            CancellationToken.None);

        await using var readContext = await (await factory.DatabaseAsync).CreateContextAsync();
        return await readContext.RetainedMailboxMessages
            .Where(item => item.ImmutableMessageId == immutableId)
            .Select(item => item.Id)
            .SingleAsync();
    }

    private static async Task<long> VersionAsync(IntakeWebApplicationFactory factory, Guid itemId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().GetAsync(itemId, CancellationToken.None);
        return item!.Version;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, Dictionary<string, string> fields)
    {
        fields["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        return await client.PostAsync(path, new FormUrlEncodedContent(fields));
    }
}
