using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// What the Case page and the WhatsApp page read, against a real database:
/// the messages linked to a Case, the ones a contact's chats said, their
/// pages and chips, and which file may be opened.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppReadsPersistenceTests
{
    private const string ContactChat = "447700900301@s.whatsapp.net";
    private const string OtherChat = "447700900302@s.whatsapp.net";
    private const string GroupChat = "120363043077428456@g.us";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task ACasesMessagesArePagedNewestFirstWithTheirChipsAndAnEndedLinkIsNotOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 51);
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "first") with { FreshRegistrations = ["AB12 CDE"] },
            Message("a2", ContactChat, At.AddMinutes(1), "second"),
            Message("b1", OtherChat, At.AddMinutes(2), "third"));
        await LinkAsync(database, caseId, "a1", automatic: true);
        await LinkAsync(database, caseId, "b1", automatic: false);
        await LinkAsync(database, caseId, "a2", automatic: false, ended: true);
        var reads = new EfWhatsAppReads(Factory(database));

        Assert.Equal(2, await reads.CountForCaseAsync(caseId, CancellationToken.None));
        Assert.Equal(0, await reads.CountForCaseAsync(Guid.NewGuid(), CancellationToken.None));
        var all = await reads.ListForCaseAsync(caseId, new(null, null, 10), CancellationToken.None);

        Assert.Equal(2, all.Count);
        Assert.Equal("third", all[0].Body);
        Assert.Equal("first", all[1].Body);
        Assert.Equal("Other garage", all[0].ChatName);
        Assert.Equal("A garage", all[1].ChatName);
        var chip = Assert.Single(all[1].Cases);
        Assert.Equal("QDOS31051", chip.CaseReference);
        Assert.True(chip.LinkedBySystem);
        Assert.False(Assert.Single(all[0].Cases).LinkedBySystem);
        Assert.Equal("AB12 CDE", Assert.Single(all[1].Registrations));

        var firstPage = await reads.ListForCaseAsync(caseId, new(null, null, 1), CancellationToken.None);
        var next = await reads.ListForCaseAsync(
            caseId, new(firstPage[0].TimestampUtc, firstPage[0].MessageId, 1), CancellationToken.None);
        Assert.Equal("third", Assert.Single(firstPage).Body);
        Assert.Equal("first", Assert.Single(next).Body);
        Assert.Empty(await reads.ListForCaseAsync(
            caseId, new(next[0].TimestampUtc, next[0].MessageId, 1), CancellationToken.None));
    }

    [Fact]
    public async Task AContactsFeedHoldsEveryMessageOfItsConfirmedChatsAndOnlyThose()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 52);
        var confirmed = await AddContactAsync(database, "Oakwood Repairs");
        var dismissed = await AddContactAsync(database, "Elsewhere Ltd");
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "first"),
            Message("a2", ContactChat, At.AddMinutes(1), "second"),
            Message("b1", OtherChat, At.AddMinutes(2), "elsewhere"));
        await ConfirmChatAsync(database, ContactChat, confirmed, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, dismissed, WhatsAppLinkStates.Dismissed);
        await LinkAsync(database, caseId, "a1", automatic: false);
        var reads = new EfWhatsAppReads(Factory(database));

        var feed = await reads.ListFromContactAsync(confirmed, WhatsAppContactFeedFilter.None, new(null, null, 10), CancellationToken.None);

        Assert.Equal(2, feed.Count);
        Assert.Equal("second", feed[0].Body);
        Assert.Equal("first", feed[1].Body);
        Assert.Empty(feed[0].Cases);
        Assert.Single(feed[1].Cases);
        Assert.Empty(await reads.ListFromContactAsync(dismissed, WhatsAppContactFeedFilter.None, new(null, null, 10), CancellationToken.None));
    }

    [Fact]
    public async Task OnlyAKeptFileOfAMessageThatIsNotRevokedCanBeOpened()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("kept", ContactChat, At, null) with { MessageType = "image", FileHash = new string('A', 64), MimeType = "image/jpeg", FileName = "plate.jpg" },
            Message("not-kept", ContactChat, At.AddMinutes(1), null) with { MessageType = "image", FileHash = new string('B', 64) },
            Message("revoked", ContactChat, At.AddMinutes(2), null) with { MessageType = "image", FileHash = new string('C', 64), RevokedAtUtc = At.AddMinutes(3) });
        var store = new EfWhatsAppStore(Factory(database));
        await store.RecordStagedMediaAsync("kept", WhatsAppMediaKeys.KeyOf(new string('A', 64)), new string('A', 64), At, CancellationToken.None);
        await store.RecordStagedMediaAsync("revoked", WhatsAppMediaKeys.KeyOf(new string('C', 64)), new string('C', 64), At, CancellationToken.None);
        var reads = new EfWhatsAppReads(Factory(database));

        var reference = await reads.FindMediaAsync(await MessageIdAsync(database, "kept"), CancellationToken.None);

        Assert.Equal("image/jpeg", reference!.MimeType);
        Assert.Equal("plate.jpg", reference.FileName);
        Assert.Equal(WhatsAppMediaKeys.KeyOf(new string('A', 64)), reference.StorageKey);
        Assert.Null(await reads.FindMediaAsync(await MessageIdAsync(database, "not-kept"), CancellationToken.None));
        Assert.Null(await reads.FindMediaAsync(await MessageIdAsync(database, "revoked"), CancellationToken.None));
        Assert.Null(await reads.FindMediaAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task TheChatListIsFilteredByScopeAndSearchAndCarriesCountsLastMessageAndContacts()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 53);
        var contact = await AddContactAsync(database, "Oakwood Repairs");
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "the plate is AB12 CDE"),
            Message("b1", OtherChat, At.AddMinutes(2), "elsewhere") with { FromMe = true },
            Message("b2", OtherChat, At.AddMinutes(3), "and again"),
            Message("g1", GroupChat, At.AddMinutes(4), "group words"));
        await LinkAsync(database, caseId, "a1", automatic: true);
        await ConfirmChatAsync(database, OtherChat, contact, WhatsAppLinkStates.Suggested);
        var reads = new EfWhatsAppReads(Factory(database));

        async Task<IReadOnlyList<WhatsAppChatRow>> Chats(WhatsAppChatScope scope, string? search = null) =>
            (await reads.ListChatsAsync(new WhatsAppChatQuery(scope, search, 0, 50), CancellationToken.None)).Chats;

        Assert.Equal(3, (await Chats(WhatsAppChatScope.All)).Count);
        Assert.Equal("Oakwood group", Assert.Single(await Chats(WhatsAppChatScope.Groups)).Name);
        Assert.Equal(2, (await Chats(WhatsAppChatScope.Direct)).Count);
        var suggested = Assert.Single(await Chats(WhatsAppChatScope.SuggestedLinks));
        Assert.Equal("Other garage", suggested.Name);
        var chip = Assert.Single(suggested.Contacts);
        Assert.Equal("Oakwood Repairs", chip.ContactName);
        Assert.Equal(WhatsAppLinkStates.Suggested, chip.State);
        Assert.Equal(2, (await Chats(WhatsAppChatScope.NeedsCase)).Count);
        Assert.Equal("A garage", Assert.Single(await Chats(WhatsAppChatScope.All, "AB12")).Name);
        Assert.Equal(2, (await Chats(WhatsAppChatScope.All, "garage")).Count);

        var other = Assert.Single(await Chats(WhatsAppChatScope.All, "elsewhere"));
        Assert.Equal(2, other.MessageCount);
        Assert.Equal(2, other.NeedsCaseCount);
        Assert.Equal("and again", other.LastMessageText);
        Assert.False(other.LastMessageFromMe);
        Assert.Equal(At.AddMinutes(3), other.LastMessageAtUtc);
        var linked = Assert.Single(await Chats(WhatsAppChatScope.All, "AB12"));
        Assert.Equal(1, linked.MessageCount);
        Assert.Equal(0, linked.NeedsCaseCount);
        var skipped = await reads.ListChatsAsync(new(WhatsAppChatScope.All, null, 2, 50), CancellationToken.None);
        Assert.Single(skipped.Chats);
        Assert.Equal(3, skipped.Total);
    }

    [Fact]
    public async Task TheChatListIsSearchedByPhoneByRegistrationAndByContactName()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var suggested = await AddContactAsync(database, "Brindle Autos");
        var dismissed = await AddContactAsync(database, "Quarry Motors");
        const string lidJid = "112233445566778@lid";
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "here it is") with { FreshRegistrations = ["AB12 CDE"] },
            Message("b1", OtherChat, At.AddMinutes(1), "which one") with { QuotedRegistrations = ["XY34FGH"] });
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync(
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                [new WhatsAppIdentityInput(lidJid, null, "447700900355", null, null, null, false)],
                [new WhatsAppChatInput(ContactChat, "A garage", false, "447700900301", null, null, null, null, false, At, 0, 0, null, false, false)],
                [
                    new WhatsAppRosterInput(
                        GroupChat,
                        true,
                        [
                            new WhatsAppParticipantInput("447700900333@s.whatsapp.net", "Member", "447700900333", false, false),
                            new WhatsAppParticipantInput(lidJid, "Lid member", null, false, false)
                        ])
                ],
                null, null, null, null),
            WhatsAppOwnNumbers.None, At, CancellationToken.None);
        await ConfirmChatAsync(database, OtherChat, suggested, WhatsAppLinkStates.Suggested);
        await ConfirmChatAsync(database, OtherChat, dismissed, WhatsAppLinkStates.Dismissed);
        var reads = new EfWhatsAppReads(Factory(database));

        async Task<string[]> Names(string search) =>
            [.. (await reads.ListChatsAsync(new WhatsAppChatQuery(WhatsAppChatScope.All, search, 0, 50), CancellationToken.None))
                .Chats.Select(chat => chat.Name)];

        foreach (var phone in new[] { "447700900301", "+44 7700 900301", "07700 900 301", "0044 7700-900301", "900301" })
        {
            Assert.Equal("A garage", Assert.Single(await Names(phone)));
        }

        Assert.Equal("Oakwood group", Assert.Single(await Names("07700 900333")));
        Assert.Equal("Oakwood group", Assert.Single(await Names("07700 900355")));
        Assert.Empty(await Names("07700 900399"));
        Assert.Equal("A garage", Assert.Single(await Names("ab12cde")));
        Assert.Equal("A garage", Assert.Single(await Names("AB12-CDE")));
        Assert.Equal("Other garage", Assert.Single(await Names("XY34 FGH")));
        Assert.Equal("Other garage", Assert.Single(await Names("brindle")));
        Assert.Empty(await Names("Quarry"));
    }

    [Fact]
    public async Task AThreadHoldsItsHeaderItsMessagesAndTheReceiptsOfWhatWeSentAndSearchFindsTextAcrossChats()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("sent", OtherChat, At, "we sent this") with { FromMe = true },
            Message("said", OtherChat, At.AddMinutes(1), "they said the plate") with { QuotedStanzaId = "sent" },
            Message("elsewhere", ContactChat, At.AddMinutes(2), "another plate"));
        var sentId = await MessageIdAsync(database, "sent");
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(new WhatsAppMessageReceiptEntity
            {
                MessageId = sentId, ReceiverJid = "447700900302@s.whatsapp.net", ReceiverDisplayName = "Other garage",
                DeliveredAtUtc = At.AddSeconds(5), ReadAtUtc = At.AddSeconds(30)
            });
            await context.SaveChangesAsync();
        }

        var reads = new EfWhatsAppReads(Factory(database));
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{OtherChat}'");

        var header = await reads.ReadChatAsync(chatId, CancellationToken.None);
        Assert.Equal("Other garage", header!.Chat.Name);
        Assert.Equal(2, header.Chat.MessageCount);
        Assert.Null(await reads.ReadChatAsync(Guid.NewGuid(), CancellationToken.None));

        var thread = await reads.ListThreadAsync(chatId, new(null, null, 10), CancellationToken.None);
        Assert.Equal(2, thread.Count);
        Assert.Equal("they said the plate", thread[0].Message.Body);
        Assert.Equal("sent", thread[0].Message.QuotedStanzaId);
        Assert.Empty(thread[0].Receipts);
        var receipt = Assert.Single(thread[1].Receipts);
        Assert.Equal("Other garage", receipt.ReceiverName);
        Assert.Equal(At.AddSeconds(30), receipt.ReadAtUtc);
        Assert.Null(receipt.PlayedAtUtc);

        var found = await reads.SearchMessagesAsync("plate", new(null, null, 10), CancellationToken.None);
        Assert.Equal(2, found.Count);
        Assert.Equal("another plate", found[0].Body);
        Assert.Equal("they said the plate", found[1].Body);
    }

    [Fact]
    public async Task TheChatListCanBeNarrowedToUnreadByTheContactItHasAndByCategoryAndCountsAllThatMatch()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var repairer = await AddContactAsync(database, "Oakwood Repairs");
        var source = await AddContactAsync(database, "Claims Co", "claim_source");
        var suggestedOnly = await AddContactAsync(database, "Maybe Ltd");
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "one"),
            Message("b1", OtherChat, At.AddMinutes(1), "two"),
            Message("g1", GroupChat, At.AddMinutes(2), "three"));
        await ConfirmChatAsync(database, ContactChat, repairer, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, suggestedOnly, WhatsAppLinkStates.Suggested);
        await ConfirmChatAsync(database, GroupChat, source, WhatsAppLinkStates.Confirmed);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE WhatsAppChats SET UnreadCount = 4 WHERE ChatJid = {OtherChat}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE WhatsAppChats SET AuditSeedCategory = N'Business' WHERE ChatJid = {GroupChat}");
        }

        var reads = new EfWhatsAppReads(Factory(database));

        async Task<WhatsAppChatPage> Page(WhatsAppChatScope scope, WhatsAppContactFilter contact, string? category = null, int take = 50) =>
            await reads.ListChatsAsync(new WhatsAppChatQuery(scope, null, 0, take, contact, category), CancellationToken.None);

        Assert.Equal("Other garage", Assert.Single((await Page(WhatsAppChatScope.Unread, WhatsAppContactFilter.Any)).Chats).Name);
        Assert.Equal("A garage", Assert.Single((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.Repairer)).Chats).Name);
        Assert.Equal("Oakwood group", Assert.Single((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.ClaimSource)).Chats).Name);
        Assert.Empty((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.Principal)).Chats);
        Assert.Equal("Other garage", Assert.Single((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.Suggested)).Chats).Name);
        Assert.Empty((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.NoContact)).Chats);
        Assert.Equal("Oakwood group", Assert.Single((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.Any, "Business")).Chats).Name);
        var firstOfThree = await Page(WhatsAppChatScope.All, WhatsAppContactFilter.Any, take: 1);
        Assert.Single(firstOfThree.Chats);
        Assert.Equal(3, firstOfThree.Total);

        // A chat marked unread on the office PC reads -1.
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET UnreadCount = -1 WHERE ChatJid = N'{OtherChat}'");
        Assert.Equal("Other garage", Assert.Single((await Page(WhatsAppChatScope.Unread, WhatsAppContactFilter.Any)).Chats).Name);
    }

    [Fact]
    public async Task AContactsFeedCanBeNarrowedBySinceTextAndTheCaseItIsNotOn()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 54);
        var contact = await AddContactAsync(database, "Oakwood Repairs");
        await ApplyAsync(
            database,
            Message("old", ContactChat, At, "old news"),
            Message("plate", ContactChat, At.AddHours(1), "ours is AB12 CDE") with { FreshRegistrations = ["AB12 CDE"] },
            Message("filed", ContactChat, At.AddHours(2), "already filed"),
            Message("compact", ContactChat, At.AddHours(3), "pic") with { FreshRegistrations = ["XY34ZZZ"] });
        await ConfirmChatAsync(database, ContactChat, contact, WhatsAppLinkStates.Confirmed);
        await LinkAsync(database, caseId, "filed", automatic: false);
        var reads = new EfWhatsAppReads(Factory(database));
        var page = new WhatsAppPage(null, null, 10);

        var since = await reads.ListFromContactAsync(
            contact, new WhatsAppContactFeedFilter(At.AddMinutes(30), null, null), page, CancellationToken.None);
        var text = await reads.ListFromContactAsync(
            contact, new WhatsAppContactFeedFilter(null, "AB12", null), page, CancellationToken.None);
        var notOn = await reads.ListFromContactAsync(
            contact, new WhatsAppContactFeedFilter(null, null, caseId), page, CancellationToken.None);

        Assert.Equal(3, since.Count);
        Assert.Equal("plate", since[2].ProviderMessageId);
        Assert.Equal("plate", Assert.Single(text).ProviderMessageId);
        Assert.Equal(3, notOn.Count);
        Assert.DoesNotContain(notOn, row => row.ProviderMessageId == "filed");

        var spacedForCompact = await reads.ListFromContactAsync(
            contact, new WhatsAppContactFeedFilter(null, "XY34 ZZZ", null), page, CancellationToken.None);
        var compactForSpaced = await reads.ListFromContactAsync(
            contact, new WhatsAppContactFeedFilter(null, "ab12cde", null), page, CancellationToken.None);
        Assert.Equal("compact", Assert.Single(spacedForCompact).ProviderMessageId);
        Assert.Equal("plate", Assert.Single(compactForSpaced).ProviderMessageId);
    }

    [Fact]
    public async Task MessagesAtTheSameTimeAreOrderedAndPagedByTheDatabasesOrderOfTheirIds()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Message("seed", ContactChat, At.AddDays(-1), "seed"));
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        // SQL Server orders a uniqueidentifier by its last six bytes first, .NET by its first four: these disagree.
        var first = new Guid("00000001-0000-0000-0000-000000000003");
        var second = new Guid("00000002-0000-0000-0000-000000000002");
        var third = new Guid("00000003-0000-0000-0000-000000000001");
        await using (var context = await database.CreateContextAsync())
        {
            foreach (var (id, key) in new[] { (first, "burst-1"), (second, "burst-2"), (third, "burst-3") })
            {
                context.Add(new RetainedWhatsAppMessageEntity
                {
                    Id = id,
                    ChatId = chatId,
                    ProviderMessageId = key,
                    TimestampUtc = At,
                    MessageType = "image",
                    TriageDisposition = "Undecided",
                    RetainedAtUtc = At,
                    UpdatedAtUtc = At,
                    Version = 1
                });
            }

            await context.SaveChangesAsync();
        }

        var reads = new EfWhatsAppReads(Factory(database));
        var newest = await reads.ListThreadAsync(chatId, new(null, null, 2), CancellationToken.None);
        var last = newest[^1].Message;
        var rest = await reads.ListThreadAsync(chatId, new(last.TimestampUtc, last.MessageId, 2), CancellationToken.None);

        Assert.Equal(2, newest.Count);
        Assert.Equal(2, rest.Count);
        var order = newest.Concat(rest).Select(item => item.Message.ProviderMessageId).ToList();
        Assert.Equal("burst-1", order[0]);
        Assert.Equal("burst-2", order[1]);
        Assert.Equal("burst-3", order[2]);
        Assert.Equal("seed", order[3]);
    }

    [Fact]
    public async Task ARowCarriesWhetherTheFileWasAskedForTheLinksIdsAndTheLinksThatEnded()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 55);
        var otherCaseId = await SeedCaseAsync(database, 56);
        await ApplyAsync(database, Message("m1", ContactChat, At, "hello"));
        await LinkAsync(database, caseId, "m1", automatic: false, promotedDocument: Guid.NewGuid());
        await LinkAsync(database, otherCaseId, "m1", automatic: false, ended: true);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlAsync($"UPDATE RetainedWhatsAppMessages SET MediaFetchRequested = 1");
            await context.Database.ExecuteSqlAsync($"UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0");
        }

        var reads = new EfWhatsAppReads(Factory(database));
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");

        var row = Assert.Single(await reads.ListForCaseAsync(caseId, new(null, null, 10), CancellationToken.None));
        Assert.True(row.MediaFetchRequested);
        Assert.False(row.ChatHasConfirmedContact);
        Assert.False(row.ChatCollectsFiles);
        Assert.NotNull(Assert.Single(row.Cases).PromotedCaseDocumentId);
        var ended = Assert.Single(row.EndedLinks);
        Assert.Equal("QDOS31056", ended.CaseReference);
        Assert.Equal("wrong Case", ended.UnlinkReason);
        var header = await reads.ReadChatAsync(chatId, CancellationToken.None);
        Assert.False(header!.AutoIngestImagesOverride);
        Assert.True(header.Version > 0);

        var contact = await AddContactAsync(database, "Oakwood Repairs");
        await ConfirmChatAsync(database, ContactChat, contact, WhatsAppLinkStates.Confirmed);
        Assert.True(Assert.Single(await reads.ListForCaseAsync(caseId, new(null, null, 10), CancellationToken.None)).ChatHasConfirmedContact);
    }

    [Fact]
    public async Task AMessageThatStandsLinkedToACaseAsksForItsFileUntilItIsUnlinkedOrTheFileIsHeld()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 61);
        await ApplyAsync(
            database,
            FileMessage("asked", At, "image/jpeg"),
            FileMessage("linked", At.AddMinutes(-9), "image/png"),
            FileMessage("video", At.AddMinutes(-8), "video/mp4"),
            FileMessage("large", At.AddMinutes(-7), "application/pdf") with { FileSize = StageWhatsAppMedia.MaximumBytes + 1 },
            FileMessage("uncached", At.AddMinutes(-6), "image/jpeg") with { IsMediaLocallyCached = false },
            FileMessage("ended", At.AddMinutes(-5), "image/jpeg"),
            FileMessage("revoked", At.AddMinutes(-4), "image/jpeg") with { RevokedAtUtc = At },
            FileMessage("unlinked", At.AddMinutes(-3), "image/jpeg"));
        foreach (var id in new[] { "linked", "video", "large", "uncached", "revoked" })
        {
            await LinkAsync(database, caseId, id, automatic: id == "linked");
        }

        await LinkAsync(database, caseId, "ended", automatic: false, ended: true);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET MediaFetchRequested = 1 WHERE ProviderMessageId = N'asked'");
        var store = new EfWhatsAppStore(Factory(database));
        var reads = new EfWhatsAppReads(Factory(database));

        async Task<string[]> Requested() =>
            [.. (await store.GetInstructionsAsync(CancellationToken.None)).RequestedMedia.Select(item => item.ProviderMessageId)];
        async Task<bool> Accepts(string id) =>
            (await store.FindMediaTargetAsync(id, CancellationToken.None))!.FileRequested;

        // What staff asked for comes first, whatever its time.
        Assert.Equal(["asked", "linked"], await Requested());
        Assert.True(await Accepts("asked"));
        Assert.True(await Accepts("linked"));
        Assert.False(await Accepts("ended"));
        Assert.False(await Accepts("revoked"));
        Assert.False(await Accepts("unlinked"));
        var rows = await reads.ListForCaseAsync(caseId, new(null, null, 10), CancellationToken.None);
        Assert.Equal("linked", Assert.Single(rows, row => row.MediaFetchRequested).ProviderMessageId);

        // A file cached after the link is asked for then; one that is held, or whose link ends, no longer is.
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET IsMediaLocallyCachedOnHost = 1 WHERE ProviderMessageId = N'uncached'");
        Assert.Equal(["asked", "linked", "uncached"], await Requested());
        await store.RecordStagedMediaAsync(
            "linked", WhatsAppMediaKeys.KeyOf(new string('D', 64)), new string('D', 64), At, CancellationToken.None);
        Assert.Equal(["asked", "uncached"], await Requested());
        await database.ExecuteAsync("UPDATE WhatsAppMessageCaseLinks SET UnlinkedAtUtc = LinkedAtUtc WHERE OperationKey = N'key-uncached'");
        Assert.Equal(["asked"], await Requested());
    }

    [Fact]
    public async Task ARowSaysWhatItCarriesAndARevokedMessageCarriesNeitherAPictureNorAPlace()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
        var picture = Message("picture", ContactChat, At, null) with
        {
            MessageType = "image",
            MimeType = "image/jpeg",
            InlineThumbnailBase64 = Convert.ToBase64String(jpeg),
            LocationText = "Unit 4, Example Road",
            Latitude = 51.5,
            Longitude = -0.12,
            PollName = "Which day?",
            EventName = "Site visit"
        };
        await ApplyAsync(
            database,
            picture,
            picture with { ProviderMessageId = "revoked", TimestampUtc = At.AddMinutes(1), RevokedAtUtc = At.AddMinutes(2) },
            FileMessage("video", At.AddMinutes(2), "video/mp4") with { MessageType = "video" });
        var reads = new EfWhatsAppReads(Factory(database));
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");

        var rows = (await reads.ListThreadAsync(chatId, new(null, null, 10), CancellationToken.None))
            .ToDictionary(item => item.Message.ProviderMessageId, item => item.Message, StringComparer.Ordinal);
        var held = rows["picture"];
        Assert.True(held.HasThumbnail);
        Assert.True(held.FileCanBeRequested);
        Assert.Equal("Unit 4, Example Road", held.LocationText);
        Assert.Equal(51.5, held.Latitude);
        Assert.Equal(-0.12, held.Longitude);
        Assert.Equal("Which day?", held.PollName);
        Assert.Equal("Site visit", held.EventName);
        var revoked = rows["revoked"];
        Assert.False(revoked.HasThumbnail);
        Assert.Null(revoked.LocationText);
        Assert.Null(revoked.Latitude);
        Assert.Null(revoked.Longitude);
        Assert.Null(revoked.PollName);
        Assert.Null(revoked.EventName);
        Assert.False(rows["video"].HasThumbnail);
        Assert.False(rows["video"].FileCanBeRequested);

        Assert.Equal(jpeg, await reads.FindThumbnailAsync(held.MessageId, CancellationToken.None));
        Assert.Null(await reads.FindThumbnailAsync(revoked.MessageId, CancellationToken.None));
        Assert.Null(await reads.FindThumbnailAsync(rows["video"].MessageId, CancellationToken.None));
        Assert.Null(await reads.FindThumbnailAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task AFileTheReaderNeverSendsCannotBeAskedForAndOneAlreadyAskedForIsNoLongerListed()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            FileMessage("archive", At, "application/zip"),
            FileMessage("sticker", At.AddMinutes(1), "image/webp") with { MessageType = "sticker" },
            FileMessage("photo", At.AddMinutes(2), "image/jpeg"));
        var commands = new EfWhatsAppChatCommands(Factory(database));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        foreach (var id in new[] { "archive", "sticker" })
        {
            Assert.Equal(
                WhatsAppMediaRequestOutcome.NotRequestable,
                await commands.RequestAsync(staff, await MessageIdAsync(database, id), At, CancellationToken.None));
        }

        Assert.Equal(
            WhatsAppMediaRequestOutcome.Requested,
            await commands.RequestAsync(staff, await MessageIdAsync(database, "photo"), At, CancellationToken.None));

        // Asked for before the rule: neither listed for the reader nor shown as on its way.
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET MediaFetchRequested = 1");
        var instructions = await new EfWhatsAppStore(Factory(database)).GetInstructionsAsync(CancellationToken.None);
        Assert.Equal("photo", Assert.Single(instructions.RequestedMedia).ProviderMessageId);
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        var thread = await new EfWhatsAppReads(Factory(database)).ListThreadAsync(chatId, new(null, null, 10), CancellationToken.None);
        Assert.Equal("photo", Assert.Single(thread, item => item.Message.MediaFetchRequested).Message.ProviderMessageId);
    }

    private static WhatsAppMessageInput FileMessage(string id, DateTimeOffset at, string mimeType) =>
        Message(id, ContactChat, at, null) with
        {
            MessageType = "document",
            FileName = id,
            MimeType = mimeType,
            FileSize = 1024,
            FileHash = "hash-" + id,
            IsMediaLocallyCached = true
        };

    [Fact]
    public async Task AskingForAFileIsGuardedAndRecordedOnceAndACollectionSettingMovesTheChatFromItsVersion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("cached", ContactChat, At, null) with { FileHash = new string('A', 64), IsMediaLocallyCached = true },
            Message("uncached", ContactChat, At.AddMinutes(1), null) with { FileHash = new string('B', 64) },
            Message("kept", ContactChat, At.AddMinutes(2), null) with { FileHash = new string('C', 64), IsMediaLocallyCached = true });
        await new EfWhatsAppStore(Factory(database)).RecordStagedMediaAsync(
            "kept", WhatsAppMediaKeys.KeyOf(new string('C', 64)), new string('C', 64), At, CancellationToken.None);
        var commands = new EfWhatsAppChatCommands(Factory(database));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        Assert.Equal(
            WhatsAppMediaRequestOutcome.MessageNotFound,
            await commands.RequestAsync(staff, Guid.NewGuid(), At, CancellationToken.None));
        Assert.Equal(
            WhatsAppMediaRequestOutcome.NotRequestable,
            await commands.RequestAsync(staff, await MessageIdAsync(database, "uncached"), At, CancellationToken.None));
        Assert.Equal(
            WhatsAppMediaRequestOutcome.NotRequestable,
            await commands.RequestAsync(staff, await MessageIdAsync(database, "kept"), At, CancellationToken.None));
        var cachedId = await MessageIdAsync(database, "cached");
        Assert.Equal(WhatsAppMediaRequestOutcome.Requested, await commands.RequestAsync(staff, cachedId, At, CancellationToken.None));
        Assert.Equal(WhatsAppMediaRequestOutcome.AlreadyRequested, await commands.RequestAsync(staff, cachedId, At, CancellationToken.None));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaFetchRequested = 1"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_media_requested'"));

        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        var version = await database.ScalarAsync<long>($"SELECT Version FROM WhatsAppChats WHERE Id = '{chatId:D}'");
        var off = await commands.SetAsync(new(administrator, chatId, false, version, "collect-1"), At, CancellationToken.None);
        Assert.False(off.Collect);
        Assert.Equal(version + 1, off.Version);
        var replay = await commands.SetAsync(new(administrator, chatId, false, version, "collect-1"), At, CancellationToken.None);
        Assert.True(replay.Replayed);
        Assert.Equal(off.Version, replay.Version);
        Assert.Equal(
            WhatsAppLinkError.OperationConflict,
            await ErrorAsync(() => commands.SetAsync(new(administrator, chatId, true, version, "collect-1"), At, CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.StaleVersion,
            await ErrorAsync(() => commands.SetAsync(new(administrator, chatId, true, version, "collect-2"), At, CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.ChatNotFound,
            await ErrorAsync(() => commands.SetAsync(new(administrator, Guid.NewGuid(), true, 1, "collect-3"), At, CancellationToken.None)));
        var cleared = await commands.SetAsync(new(administrator, chatId, null, off.Version, "collect-4"), At, CancellationToken.None);
        Assert.Null(cleared.Collect);
        var clearedReplay = await commands.SetAsync(new(administrator, chatId, null, off.Version, "collect-4"), At, CancellationToken.None);
        Assert.True(clearedReplay.Replayed);
        Assert.Equal(1, await database.ScalarAsync<int>($"SELECT COUNT(*) FROM WhatsAppChats WHERE Id = '{chatId:D}' AND AutoIngestImagesOverride IS NULL"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_chat_file_collection_set'"));
    }

    [Fact]
    public async Task AFilingIsKeptOnTheStandingLinkOnceAndAnEndedOrMissingLinkRefusesIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 57);
        await ApplyAsync(
            database,
            Message("shot", ContactChat, At, null) with { FileHash = new string('A', 64), IsMediaLocallyCached = true },
            Message("gone", ContactChat, At.AddMinutes(1), "ended"),
            Message("loose", ContactChat, At.AddMinutes(2), "never linked"));
        await new EfWhatsAppStore(Factory(database)).RecordStagedMediaAsync(
            "shot", WhatsAppMediaKeys.KeyOf(new string('A', 64)), new string('A', 64), At, CancellationToken.None);
        await LinkAsync(database, caseId, "shot", automatic: false);
        await LinkAsync(database, caseId, "gone", automatic: false, ended: true);
        var links = new EfWhatsAppCaseActionLinks(Factory(database));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var shot = await MessageIdAsync(database, "shot");
        var occurrence = Guid.NewGuid();

        var read = await links.ReadAsync(caseId, shot, CancellationToken.None);
        Assert.NotNull(read!.StagedBlobKey);
        Assert.Null(read.PromotedCaseDocumentId);
        Assert.False(read.Revoked);
        Assert.Null(await links.ReadAsync(caseId, await MessageIdAsync(database, "gone"), CancellationToken.None));
        Assert.Null(await links.ReadAsync(caseId, await MessageIdAsync(database, "loose"), CancellationToken.None));
        Assert.Null(await links.ReadAsync(Guid.NewGuid(), shot, CancellationToken.None));

        await links.RecordFiledAsync(staff, caseId, shot, occurrence, "file-1", At, CancellationToken.None);
        await links.RecordFiledAsync(staff, caseId, shot, occurrence, "file-1", At, CancellationToken.None);
        Assert.Equal(occurrence, (await links.ReadAsync(caseId, shot, CancellationToken.None))!.PromotedCaseDocumentId);
        Assert.Equal(
            WhatsAppCaseLinkError.AlreadyRecorded,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => links.RecordFiledAsync(
                staff, caseId, shot, Guid.NewGuid(), "file-2", At, CancellationToken.None))).Error);
        var goneId = await MessageIdAsync(database, "gone");
        Assert.Equal(
            WhatsAppCaseLinkError.LinkNotFound,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => links.RecordFiledAsync(
                staff, caseId, goneId, occurrence, "file-3", At, CancellationToken.None))).Error);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_media_filed'"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => links.RecordChaseAsync(
            staff, caseId, shot, "no-such-chase", At, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => links.RecordQueryAsync(
            staff, caseId, shot, Guid.NewGuid(), At, CancellationToken.None));
    }

    [Fact]
    public async Task TheDefaultChatListLeavesOutPrivateAndCeInternalChatsAndAnAskedForCategoryShowsThem()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "one"),
            Message("b1", OtherChat, At.AddMinutes(1), "two"),
            Message("g1", GroupChat, At.AddMinutes(2), "three"));
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = N'Private' WHERE ChatJid = N'{ContactChat}'");
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = N'CE internal' WHERE ChatJid = N'{OtherChat}'");
        var reads = new EfWhatsAppReads(Factory(database));

        async Task<string[]> Names(string? category) =>
            [.. (await reads.ListChatsAsync(
                    new WhatsAppChatQuery(WhatsAppChatScope.All, null, 0, 50, WhatsAppContactFilter.Any, category),
                    CancellationToken.None)).Chats.Select(chat => chat.Name).Order(StringComparer.Ordinal)];

        Assert.Equal(["Oakwood group"], await Names(null));
        Assert.Equal(["A garage"], await Names("Private"));
        Assert.Equal(["Other garage"], await Names("CE internal"));
        Assert.Empty(await Names("Business"));
        Assert.Equal(["A garage", "Oakwood group", "Other garage"], await Names("All"));
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = N'Business' WHERE ChatJid = N'{GroupChat}'");
        Assert.Equal(["Oakwood group"], await Names(null));
        Assert.Equal(["Oakwood group"], await Names("Business"));
    }

    [Fact]
    public async Task AContactsFeedCanBeNarrowedByRegistrationAndTheRegistrationIsAndedWithTheText()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var contact = await AddContactAsync(database, "Oakwood Repairs");
        await ApplyAsync(
            database,
            Message("fresh", ContactChat, At, "ours is the red one") with { FreshRegistrations = ["AB12 CDE"] },
            Message("quoted", ContactChat, At.AddHours(1), "and this") with { QuotedRegistrations = ["ab12-cde"] },
            Message("other", ContactChat, At.AddHours(2), "red one again") with { FreshRegistrations = ["XY34ZZZ"] },
            Message("none", ContactChat, At.AddHours(3), "red one, no plate"));
        await ConfirmChatAsync(database, ContactChat, contact, WhatsAppLinkStates.Confirmed);
        var reads = new EfWhatsAppReads(Factory(database));
        var page = new WhatsAppPage(null, null, 10);

        async Task<string[]> Ids(WhatsAppContactFeedFilter filter) =>
            [.. (await reads.ListFromContactAsync(contact, filter, page, CancellationToken.None))
                .Select(row => row.ProviderMessageId).Order(StringComparer.Ordinal)];

        Assert.Equal(["fresh", "quoted"], await Ids(new(null, null, null, "ab12 cde")));
        Assert.Equal(["fresh", "quoted"], await Ids(new(null, null, null, "AB12CDE")));
        Assert.Equal(["fresh"], await Ids(new(null, "red one", null, "ab12cde")));
        Assert.Equal(["other"], await Ids(new(null, null, null, "xy34")));
        Assert.Empty(await Ids(new(null, "no plate", null, "ab12cde")));
        Assert.Empty(await Ids(new(null, null, null, "ZZ99")));
        Assert.Equal(4, (await Ids(new(null, null, null, null))).Length);
    }

    [Fact]
    public async Task ACasesContactsAreItsPrincipalsOrganisationAndTheClaimSourceAndRepairerItNames()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 59);
        var source = await AddContactAsync(database, "Claims Co", "claim_source");
        var repairer = await AddContactAsync(database, "Oakwood Repairs");
        Guid principalOrganization;
        await using (var context = await database.CreateContextAsync())
        {
            principalOrganization = (await SeededPrincipals.QdosAsync(context)).OrganizationId;
            context.Add(new CaseDataSnapshotEntity
            {
                WorkId = caseId,
                CompletenessPolicyKey = "case_completeness",
                CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = false,
                AcceptedAtUtc = At,
                Fields =
                [
                    Field(caseId, CaseDataFieldNames.ClaimSourceId, source),
                    Field(caseId, CaseDataFieldNames.RepairerId, repairer)
                ]
            });
            await context.SaveChangesAsync();
        }

        var reads = new EfWhatsAppReads(Factory(database));
        // Only a contact with a confirmed chat has a feed to read.
        Assert.Empty(await reads.ListCaseContactsAsync(caseId, CancellationToken.None));
        await ApplyAsync(database, Message("m1", ContactChat, At, "hello"));
        await ConfirmChatAsync(database, GroupChat, source, WhatsAppLinkStates.Suggested);
        await ConfirmChatAsync(database, ContactChat, repairer, WhatsAppLinkStates.Confirmed);
        Assert.Equal(repairer, Assert.Single(await reads.ListCaseContactsAsync(caseId, CancellationToken.None)).OrganizationId);
        await database.ExecuteAsync("UPDATE WhatsAppChatContactLinks SET State = N'Confirmed'");
        await ConfirmChatAsync(database, OtherChat, principalOrganization, WhatsAppLinkStates.Confirmed);
        var contacts = await reads.ListCaseContactsAsync(caseId, CancellationToken.None);

        Assert.Equal(["principal", "claim_source", "repairer"], contacts.Select(item => item.Role).ToArray());
        Assert.Equal([principalOrganization, source, repairer], contacts.Select(item => item.OrganizationId).ToArray());
        Assert.Equal(["Claims Co", "Oakwood Repairs"], contacts.Skip(1).Select(item => item.Name).ToArray());
        Assert.Empty(await reads.ListCaseContactsAsync(Guid.NewGuid(), CancellationToken.None));

        var bare = await SeedCaseAsync(database, 60);
        Assert.Equal("principal", Assert.Single(await reads.ListCaseContactsAsync(bare, CancellationToken.None)).Role);
    }

    private static CaseDataFieldEntity Field(Guid workId, string name, Guid organizationId) => new()
    {
        WorkId = workId,
        FieldName = name,
        ValueKind = "fact",
        ValueType = "text",
        Value = organizationId.ToString("D"),
        SourceKind = "intake_evidence",
        SourceIdentity = "whatsapp-test",
        SourceLabel = "Test",
        PolicyKey = "test",
        PolicyVersion = 1
    };

    [Fact]
    public async Task AChaseAndAQueryAreKeptOnTheStandingLinkOnceReplayedAndRefusedOnAnEndedOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 58);
        await ApplyAsync(
            database,
            Message("talk", ContactChat, At, "the garage chased"),
            Message("gone", ContactChat, At.AddMinutes(1), "ended"));
        await LinkAsync(database, caseId, "talk", automatic: false);
        await LinkAsync(database, caseId, "gone", automatic: false, ended: true);
        var (chase, otherChase, query, otherQuery) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using (var context = await database.CreateContextAsync())
        {
            var workflow = new CaseWorkflowEntity
            {
                CaseId = caseId, State = "NotReady", Version = 0, ConcurrencyToken = Guid.NewGuid()
            };
            var due = new CaseDueWorkEntity
            {
                CaseId = caseId, Workflow = workflow, MissingMaterialReason = "Waiting for images",
                State = nameof(CaseDueWorkState.Scheduled), Version = 0
            };
            context.AddRange(
                workflow,
                due,
                ChaseRow(chase, caseId, due, "chase-1"),
                ChaseRow(otherChase, caseId, due, "chase-2"),
                QueryRow(query, caseId),
                QueryRow(otherQuery, caseId));
            await context.SaveChangesAsync();
        }

        var links = new EfWhatsAppCaseActionLinks(Factory(database));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var talk = await MessageIdAsync(database, "talk");
        var gone = await MessageIdAsync(database, "gone");

        await links.RecordChaseAsync(staff, caseId, talk, "chase-1", At, CancellationToken.None);
        await links.RecordChaseAsync(staff, caseId, talk, "chase-1", At, CancellationToken.None);
        await links.RecordQueryAsync(staff, caseId, talk, query, At, CancellationToken.None);
        await links.RecordQueryAsync(staff, caseId, talk, query, At, CancellationToken.None);

        var read = await links.ReadAsync(caseId, talk, CancellationToken.None);
        Assert.Equal(chase, read!.CaseManualChaseId);
        Assert.Equal(query, read.CaseQueryId);
        Assert.Equal(
            WhatsAppCaseLinkError.AlreadyRecorded,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => links.RecordChaseAsync(
                staff, caseId, talk, "chase-2", At, CancellationToken.None))).Error);
        Assert.Equal(
            WhatsAppCaseLinkError.AlreadyRecorded,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => links.RecordQueryAsync(
                staff, caseId, talk, otherQuery, At, CancellationToken.None))).Error);
        Assert.Equal(
            WhatsAppCaseLinkError.LinkNotFound,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => links.RecordChaseAsync(
                staff, caseId, gone, "chase-2", At, CancellationToken.None))).Error);
        Assert.Equal(
            WhatsAppCaseLinkError.LinkNotFound,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => links.RecordQueryAsync(
                staff, caseId, gone, otherQuery, At, CancellationToken.None))).Error);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_chase_recorded'"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_query_opened'"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM WhatsAppMessageCaseLinks WHERE CaseManualChaseId IS NOT NULL AND CaseQueryId IS NOT NULL"));
    }

    [Fact]
    public async Task AChatsContactChipsAreConfirmedFirstThenByEvidenceThenByName()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Message("o1", OtherChat, At, "hello"));
        await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Zed Confirmed"), WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Zulu Mail"), WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=mail");
        await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Alpha Name"), WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=name_only");
        await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Mike Messages"), WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=messages");
        await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Bravo Details"), WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=contact_details");
        var reads = new EfWhatsAppReads(Factory(database));

        var chat = Assert.Single(
            (await reads.ListChatsAsync(new WhatsAppChatQuery(WhatsAppChatScope.All, null, 0, 50), CancellationToken.None)).Chats,
            item => item.Name == "Other garage");

        Assert.Equal(
            ["Zed Confirmed", "Bravo Details", "Zulu Mail", "Mike Messages", "Alpha Name"],
            chat.Contacts.Select(item => item.ContactName).ToArray());
    }

    private static CaseManualChaseEntity ChaseRow(Guid id, Guid caseId, CaseDueWorkEntity due, string operationKey) => new()
    {
        Id = id,
        CaseId = caseId,
        DueWork = due,
        OperationKey = operationKey,
        RequestHash = new string('a', 64),
        ActorKind = "Staff",
        ActorSubjectId = "staff-1",
        ActorRolesJson = "[]",
        Channel = "WhatsApp",
        TargetPartyOrAddress = "Oakwood Repairs",
        AttemptedAtUtc = At,
        Outcome = "Answered",
        ResultingVersion = 1
    };

    private static CaseQueryEntity QueryRow(Guid id, Guid caseId) => new()
    {
        Id = id,
        CaseId = caseId,
        Source = "Staff",
        Channel = "WhatsApp",
        Details = "Asked about the estimate",
        RaisedAtUtc = At,
        RaisedByKind = "Staff",
        RaisedBySubjectId = "staff-1",
        RaisedOperationKey = $"query:{id:N}"
    };

    [Fact]
    public async Task AWindowIsTheMessageAndItsNeighboursInItsOwnChatOldestFirst()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("w1", ContactChat, At, "one"),
            Message("w2", ContactChat, At.AddMinutes(1), "two"),
            Message("w3", ContactChat, At.AddMinutes(2), "three"),
            Message("w4", ContactChat, At.AddMinutes(3), "four"),
            Message("w5", ContactChat, At.AddMinutes(4), "five"),
            Message("x1", OtherChat, At.AddMinutes(2), "elsewhere"));
        var reads = new EfWhatsAppReads(Factory(database));
        var middle = await MessageIdAsync(database, "w3");

        var window = await reads.ReadWindowAsync(middle, 2, 1, CancellationToken.None);

        Assert.Equal(middle, window!.TargetMessageId);
        Assert.Equal("A garage", window.ChatName);
        Assert.Equal(4, window.Messages.Count);
        Assert.Equal(
            window.Messages.OrderBy(item => item.Message.TimestampUtc).Select(item => item.Message.MessageId).ToArray(),
            window.Messages.Select(item => item.Message.MessageId).ToArray());
        Assert.Contains(window.Messages, item => item.Message.MessageId == middle);
        Assert.Equal(
            ["one", "two", "three", "four"],
            window.Messages.Select(item => item.Message.Body!).ToArray());

        var alone = await reads.ReadWindowAsync(middle, 0, 0, CancellationToken.None);
        Assert.Equal(middle, Assert.Single(alone!.Messages).Message.MessageId);
        var wide = await reads.ReadWindowAsync(middle, 20, 20, CancellationToken.None);
        Assert.Equal(5, wide!.Messages.Count);
        Assert.Equal("one", wide.Messages[0].Message.Body);
        Assert.Equal("five", wide.Messages[^1].Message.Body);
        Assert.Null(await reads.ReadWindowAsync(Guid.NewGuid(), 5, 5, CancellationToken.None));
    }

    [Fact]
    public async Task OnlyAnUndecidedUnlinkedMessageIsMarkedAndADecisionIsNeverOverwritten()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 52);
        await ApplyAsync(
            database,
            Message("t1", ContactChat, At, "Morning"),
            Message("t2", ContactChat, At.AddMinutes(1), "Cheers"),
            Message("t3", ContactChat, At.AddMinutes(2), "About the Fiesta"));
        await LinkAsync(database, caseId, "t3", automatic: false);
        var store = new EfWhatsAppTriageStore(Factory(database));
        var ids = new[]
        {
            await MessageIdAsync(database, "t1"),
            await MessageIdAsync(database, "t2"),
            await MessageIdAsync(database, "t3"),
            Guid.NewGuid()
        };
        var actor = ActionActor.Automation("grant-1");

        var first = await store.MarkAsync(
            new(actor, ids, WhatsAppTriageDecision.NoCaseNeeded, "Chatter.", "mcp:mark-1"),
            At.AddHours(1),
            CancellationToken.None);

        Assert.Equal(
            [
                WhatsAppMarkOutcome.Marked,
                WhatsAppMarkOutcome.Marked,
                WhatsAppMarkOutcome.StandsLinked,
                WhatsAppMarkOutcome.NotFound
            ],
            first.Select(item => item.Outcome).ToArray());
        Assert.Equal(
            ["NoCaseNeeded", "NoCaseNeeded", "Undecided"],
            await Task.WhenAll(ids.Take(3).Select(id => database.ScalarAsync<string>(
                $"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{id:D}'"))));
        Assert.Equal(
            "grant-1",
            await database.ScalarAsync<string>(
                $"SELECT TriageDecidedByActor FROM RetainedWhatsAppMessages WHERE Id = '{ids[0]:D}'"));
        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'whatsapp_message' AND EventKind = N'whatsapp_message_marked' AND CorrelationId = N'mcp:mark-1'"));

        // Again the same way changes nothing; the other way never overwrites.
        var same = await store.MarkAsync(
            new(actor, [ids[0]], WhatsAppTriageDecision.NoCaseNeeded, null, "mcp:mark-2"), At.AddHours(2), CancellationToken.None);
        Assert.Equal(WhatsAppMarkOutcome.AlreadyMarked, Assert.Single(same).Outcome);
        var other = await store.MarkAsync(
            new(actor, [ids[0]], WhatsAppTriageDecision.PrePegasusCase, null, "mcp:mark-3"), At.AddHours(2), CancellationToken.None);
        Assert.Equal(WhatsAppMarkOutcome.AlreadyDecided, Assert.Single(other).Outcome);
        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'whatsapp_message' AND EventKind = N'whatsapp_message_marked'"));

        // A message whose link staff ended is undecided with no standing link: it may be marked.
        await using (var context = await database.CreateContextAsync())
        {
            var link = await context.Set<WhatsAppMessageCaseLinkEntity>().SingleAsync();
            link.UnlinkedAtUtc = At.AddHours(3);
            link.UnlinkedByActor = "staff-1";
            await context.SaveChangesAsync();
        }

        var afterUnlink = await store.MarkAsync(
            new(actor, [ids[2]], WhatsAppTriageDecision.PrePegasusCase, null, "mcp:mark-4"), At.AddHours(4), CancellationToken.None);
        Assert.Equal(WhatsAppMarkOutcome.Marked, Assert.Single(afterUnlink).Outcome);

        // Marked chatter is no longer a message that needs a Case, and the sweep skips it.
        var reads = new EfWhatsAppReads(Factory(database));
        Assert.Equal(0, (await reads.ListChatsAsync(
            new(WhatsAppChatScope.NeedsCase, null, 0, 10), CancellationToken.None)).Total);
        Assert.Empty(await new EfWhatsAppCaseAssociationStore(Factory(database)).ListUnlinkedAsync(null, 10, CancellationToken.None));
    }

    private static async Task<WhatsAppLinkError> ErrorAsync(Func<Task> action) =>
        (await Assert.ThrowsAsync<WhatsAppLinkException>(action)).Error;

    private static PooledDbContextFactory<PegasusDbContext> Factory(LocalDbTestDatabase database) =>
        new(new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);

    private static async Task ApplyAsync(LocalDbTestDatabase database, params WhatsAppMessageInput[] messages) =>
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync(
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [
                    new WhatsAppChatInput(ContactChat, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false),
                    new WhatsAppChatInput(OtherChat, "Other garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false),
                    new WhatsAppChatInput(GroupChat, "Oakwood group", true, null, null, null, null, null, false, At, 0, 0, null, false, false)
                ],
                null,
                messages,
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);

    private static WhatsAppMessageInput Message(string id, string chatJid, DateTimeOffset at, string? body) =>
        new(
            id, null, chatJid, false, null, null, null, at, "chat", null, null, false, body, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static Task<Guid> MessageIdAsync(LocalDbTestDatabase database, string providerMessageId) =>
        database.ScalarAsync<Guid>($"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");

    private static async Task LinkAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        string providerMessageId,
        bool automatic,
        bool ended = false,
        Guid? promotedDocument = null)
    {
        var messageId = await MessageIdAsync(database, providerMessageId);
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppMessageCaseLinkEntity
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            CaseId = caseId,
            LinkedByActor = automatic ? EfWhatsAppCaseAssociationStore.SystemActorId : "staff-1",
            LinkedAtUtc = At,
            LinkReason = "staff",
            OperationKey = "key-" + providerMessageId,
            UnlinkedAtUtc = ended ? At.AddMinutes(5) : null,
            UnlinkedByActor = ended ? "staff-1" : null,
            UnlinkReason = ended ? "wrong Case" : null,
            PromotedCaseDocumentId = promotedDocument
        });
        await context.SaveChangesAsync();
    }

    private static async Task<Guid> AddContactAsync(LocalDbTestDatabase database, string name, string role = "repairer")
    {
        await using var context = await database.CreateContextAsync();
        var id = Guid.NewGuid();
        context.Add(new OrganizationEntity { Role = role, Id = id, Name = name, Active = true, Version = 0 });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task ConfirmChatAsync(
        LocalDbTestDatabase database,
        string chatJid,
        Guid organizationId,
        string state,
        string evidenceKind = WhatsAppLinkEvidence.Staff,
        string? evidenceSummary = null)
    {
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{chatJid}'");
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppChatContactLinkEntity
        {
            Id = Guid.NewGuid(),
            ChatId = chatId,
            OrganizationId = organizationId,
            State = state,
            EvidenceKind = evidenceKind,
            EvidenceSummary = evidenceSummary,
            CreatedAtUtc = At,
            OperationKey = "chat-" + chatJid + "-" + organizationId.ToString("N"),
            Version = 1
        });
        await context.SaveChangesAsync();
    }

    /// <summary>A QDOS Case with no workflow: enough to be named on a link.</summary>
    private static async Task<Guid> SeedCaseAsync(LocalDbTestDatabase database, int sequence)
    {
        await using var context = await database.CreateContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        var id = Guid.NewGuid();
        context.Add(new CaseEntity
        {
            Id = id,
            PrincipalId = principal.Id,
            SequenceLineageId = principal.SequenceLineageId,
            Year = 2031,
            Sequence = sequence,
            Reference = $"QDOS31{sequence:000}",
            Type = "inspection",
            InitialState = "NotReady",
            CustodyState = "confirmed",
            CreatedAtUtc = At,
            ConcurrencyToken = Guid.NewGuid()
        });
        await context.SaveChangesAsync();
        return id;
    }
}
