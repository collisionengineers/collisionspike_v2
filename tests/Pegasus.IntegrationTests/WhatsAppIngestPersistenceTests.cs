using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.WhatsApp;

namespace Pegasus.IntegrationTests;

/// <summary>
/// What the reader's batches do to the WhatsApp tables, and what the hourly
/// purge may delete from them, against a real database.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppIngestPersistenceTests
{
    private const string GroupJid = "120363043077428456@g.us";
    private const string OtherChatJid = "447700900009@s.whatsapp.net";
    private const string MemberOne = "447700900001@s.whatsapp.net";
    private const string MemberTwo = "447700900002@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    private static readonly WhatsAppOwnNumbers OwnNumbers = new("07700 900123;07700 900124".Split(';'));

    [Fact]
    public async Task ABatchStoresItsDirectoryMessagesReceiptsAndRosterAndTheSameBatchAgainStoresNothingNew()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var batch = Batch(
            chats: [Chat(GroupJid, "Garage group", isGroup: true), Chat(OtherChatJid, "Garage owner")],
            participants: [Roster(GroupJid, replace: true, MemberOne, MemberTwo)],
            messages:
            [
                Message("m-1", GroupJid, fromMe: true, at: At.AddMinutes(-3)),
                Message("m-2", GroupJid, senderPhone: "447700900123", at: At.AddMinutes(-2)),
                Message("m-3", OtherChatJid, senderPhone: "447700900555", at: At.AddMinutes(-1))
            ],
            receipts: [new("m-1", MemberOne, "Member", At.AddMinutes(-2), null, null)],
            identities: [new("1234@lid", "447700900001@s.whatsapp.net", "447700900001", "Member", null, null, true)]);

        var first = await store.ApplyBatchAsync(batch, OwnNumbers, At, CancellationToken.None);
        Assert.Equal(new WhatsAppApplyResult(3, 0), first);
        var replay = await store.ApplyBatchAsync(batch, OwnNumbers, At.AddMinutes(1), CancellationToken.None);
        Assert.Equal(new WhatsAppApplyResult(0, 0), replay);

        Assert.Equal(3, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppChats"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppGroupParticipants"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageReceipts"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppIdentityMappings"));
        // The message the office account sent, and the one from a configured number, are Collision Engineers'.
        Assert.Equal(2, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IsCollisionEngineersSender = 1"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IsCollisionEngineersSender = 0 AND ProviderMessageId = N'm-3'"));
        // The replay changed nothing it had stored: versions stay at 1.
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE Version <> 1"));
    }

    [Fact]
    public async Task APictureAPlaceAPollAnEventAndAReceiversNameAreKeptAndAReplayOrALaterBatchWithoutThemClearsNone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
        var picture = Message("m-picture", GroupJid, type: "image") with { InlineThumbnailBase64 = Convert.ToBase64String(jpeg) };
        var batch = Batch(
            messages:
            [
                picture,
                Message("m-bad", GroupJid, type: "image") with { InlineThumbnailBase64 = "not base64!" },
                Message("m-place", GroupJid, type: "location") with { LocationText = "Unit 4, Example Road", Latitude = 51.5, Longitude = -0.12 },
                Message("m-poll", GroupJid, type: "poll_creation") with { PollName = "Which day?" },
                Message("m-event", GroupJid, type: "event_creation") with { EventName = new string('e', 301) }
            ],
            receipts: [new("m-picture", MemberOne, "Member", At, null, null)]);

        Assert.Equal(new WhatsAppApplyResult(5, 0), await store.ApplyBatchAsync(batch, OwnNumbers, At, CancellationToken.None));
        Assert.Equal(
            new WhatsAppApplyResult(0, 0),
            await store.ApplyBatchAsync(batch, OwnNumbers, At.AddMinutes(1), CancellationToken.None));
        await store.ApplyBatchAsync(
            Batch(
                messages:
                [
                    picture with { InlineThumbnailBase64 = null },
                    Message("m-place", GroupJid, type: "location") with { Latitude = 91, Longitude = 0 },
                    Message("m-poll", GroupJid, type: "poll_creation"),
                    Message("m-event", GroupJid, type: "event_creation")
                ],
                receipts: [new("m-picture", MemberOne, null, At, At.AddMinutes(1), null)]),
            OwnNumbers, At.AddMinutes(2), CancellationToken.None);

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE Version <> 1"));
        Assert.Equal(jpeg, await database.ScalarAsync<byte[]>(
            "SELECT Thumbnail FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'm-picture'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'm-bad' AND Thumbnail IS NULL"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE LocationText = N'Unit 4, Example Road' AND Latitude = 51.5 AND Longitude = -0.12"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE PollName = N'Which day?'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'm-event' AND LEN(EventName) = 300"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM WhatsAppMessageReceipts WHERE ReceiverDisplayName = N'Member' AND ReadAtUtc IS NOT NULL"));
    }

    [Fact]
    public async Task ProviderIdsAndJidsAreComparedByteForByte()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);

        var applied = await store.ApplyBatchAsync(
            Batch(
                chats: [Chat("ABC@g.us", "Upper"), Chat("abc@g.us", "Lower")],
                messages: [Message("Msg-A", "ABC@g.us"), Message("msg-a", "abc@g.us")]),
            OwnNumbers,
            At,
            CancellationToken.None);

        Assert.Equal(new WhatsAppApplyResult(2, 0), applied);
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppChats"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages"));
    }

    [Fact]
    public async Task AnAckAnEditAReactionAndARevocationUpdateTheMessageAndARevocationIsNeverCleared()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        await store.ApplyBatchAsync(
            Batch(chats: [Chat(GroupJid, "Garage group", isGroup: true)], messages: [Message("m-1", GroupJid, ack: 1)]),
            OwnNumbers, At, CancellationToken.None);

        var edited = Message(
            "m-1", GroupJid, body: "Corrected text", ack: 3, editedAt: At.AddMinutes(2),
            reactions: [new WhatsAppReactionInput(MemberOne, "👍", At.AddMinutes(3))]);
        var updated = await store.ApplyBatchAsync(Batch(messages: [edited]), OwnNumbers, At.AddMinutes(4), CancellationToken.None);
        Assert.Equal(new WhatsAppApplyResult(0, 1), updated);
        await using (var reading = await database.CreateContextAsync())
        {
            var stored = await reading.Set<RetainedWhatsAppMessageEntity>().AsNoTracking().SingleAsync();
            Assert.Equal("Corrected text", stored.Body);
            Assert.Equal(At.AddMinutes(2), stored.LatestEditTimestampUtc);
            using var reactionList = JsonDocument.Parse(stored.ReactionsJson!);
            var reaction = Assert.Single(reactionList.RootElement.EnumerateArray());
            Assert.Equal("👍", reaction.GetProperty("emoji").GetString());
        }

        var revoked = Message("m-1", GroupJid, body: null, ack: 3, editedAt: null, revokedAt: At.AddMinutes(5));
        await store.ApplyBatchAsync(Batch(messages: [revoked]), OwnNumbers, At.AddMinutes(6), CancellationToken.None);
        // A later batch that says nothing of the revocation or the edit does not undo either.
        await store.ApplyBatchAsync(
            Batch(messages: [Message("m-1", GroupJid, body: null, ack: 3)]), OwnNumbers, At.AddMinutes(7), CancellationToken.None);

        await using var context = await database.CreateContextAsync();
        var message = await context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking().SingleAsync();
        Assert.Equal(3, message.AckStatus);
        Assert.Null(message.Body);
        Assert.Equal(At.AddMinutes(2), message.LatestEditTimestampUtc);
        Assert.Equal(At.AddMinutes(5), message.RevokedAtUtc);
        Assert.True(message.Version > 1);
    }

    [Fact]
    public async Task AReplacedRosterDropsTheMembersItDoesNotListAndAnotherChatKeepsItsMembers()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        await store.ApplyBatchAsync(
            Batch(participants: [Roster(GroupJid, replace: true, MemberOne, MemberTwo), Roster(OtherChatJid, replace: true, MemberOne)]),
            OwnNumbers, At, CancellationToken.None);

        await store.ApplyBatchAsync(
            Batch(participants: [Roster(GroupJid, replace: true, MemberOne)]), OwnNumbers, At, CancellationToken.None);
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WhatsAppGroupParticipants p JOIN WhatsAppChats c ON c.Id = p.ChatId WHERE c.ChatJid = N'{GroupJid}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WhatsAppGroupParticipants p JOIN WhatsAppChats c ON c.Id = p.ChatId WHERE c.ChatJid = N'{OtherChatJid}'"));

        // A roster that does not replace only adds and updates.
        await store.ApplyBatchAsync(
            Batch(participants: [Roster(GroupJid, replace: false, MemberTwo)]), OwnNumbers, At, CancellationToken.None);
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WhatsAppGroupParticipants p JOIN WhatsAppChats c ON c.Id = p.ChatId WHERE c.ChatJid = N'{GroupJid}'"));
    }

    [Fact]
    public async Task ACachedFileFlagReachesEveryMessageWithThatHashAndIsNotUnset()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        await store.ApplyBatchAsync(
            Batch(messages:
            [
                Message("img-1", GroupJid, type: "image", fileHash: "aGFzaC1vbmU="),
                Message("img-2", GroupJid, type: "image", fileHash: "aGFzaC1vbmU="),
                Message("img-3", GroupJid, type: "image", fileHash: "aGFzaC10d28=")
            ]),
            OwnNumbers, At, CancellationToken.None);

        await store.ApplyBatchAsync(
            Batch(mediaCached: [new("aGFzaC1vbmU=", At, 1024)]), OwnNumbers, At, CancellationToken.None);
        Assert.Equal(2, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IsMediaLocallyCachedOnHost = 1"));

        // The same messages sent again without the flag stay marked.
        await store.ApplyBatchAsync(
            Batch(messages: [Message("img-1", GroupJid, type: "image", fileHash: "aGFzaC1vbmU=")]),
            OwnNumbers, At, CancellationToken.None);
        Assert.Equal(2, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IsMediaLocallyCachedOnHost = 1"));
    }

    [Fact]
    public async Task OnlyChatsWithAConfirmedLinkOrAnOverrideAreWantedAndNoFileIsAskedForWithoutACaseLink()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        await store.ApplyBatchAsync(
            Batch(
                chats: [Chat(GroupJid, "Confirmed"), Chat(OtherChatJid, "Suggested only"), Chat("111@g.us", "Override on"), Chat("222@g.us", "Override off")],
                messages: [Message("img-1", GroupJid, type: "image", fileHash: "aGFzaA==", cached: true)]),
            OwnNumbers, At, CancellationToken.None);
        await LinkAsync(database, GroupJid, "Confirmed");
        await LinkAsync(database, OtherChatJid, "Suggested");
        await LinkAsync(database, "222@g.us", "Confirmed");
        await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 1 WHERE ChatJid = N'111@g.us'");
        await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0 WHERE ChatJid = N'222@g.us'");

        var instructions = await store.GetInstructionsAsync(CancellationToken.None);
        Assert.Equal(14, instructions.RetentionDays);
        var wanted = instructions.MediaEligibleChatJids.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(2, wanted.Count);
        Assert.Equal("111@g.us", wanted[0]);
        Assert.Equal(GroupJid, wanted[1]);
        Assert.Empty(instructions.RequestedMedia);

        var key = WhatsAppMediaKeys.KeyOf(new string('C', 64));
        Assert.True(await store.RecordStagedMediaAsync("img-1", key, new string('C', 64), At, CancellationToken.None));
        Assert.Empty((await store.GetInstructionsAsync(CancellationToken.None)).RequestedMedia);
        Assert.False(await store.RecordStagedMediaAsync("nope", key, new string('C', 64), At, CancellationToken.None));

        // With the setting off, a confirmed link alone no longer makes a chat wanted; an override still does.
        await database.ExecuteAsync("UPDATE WorkflowConfigurations SET WhatsAppAutoIngestLinkedChatImages = 0");
        var off = await store.GetInstructionsAsync(CancellationToken.None);
        Assert.Equal("111@g.us", Assert.Single(off.MediaEligibleChatJids));
        var target = await store.FindMediaTargetAsync("img-1", CancellationToken.None);
        Assert.NotNull(target);
        Assert.False(target.ChatWantsMedia);
        Assert.Equal("aGFzaA==", target.FileHash);
        Assert.Null(await store.FindMediaTargetAsync("nope", CancellationToken.None));
    }

    [Fact]
    public async Task ThePurgeDeletesOnlyOldMessagesNoCaseLinkAndNoIntakeItemNamesOldestFirstInBatches()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var cutoff = At.AddDays(-14);
        var sharedKey = WhatsAppMediaKeys.KeyOf(new string('A', 64));
        var lonelyKey = WhatsAppMediaKeys.KeyOf(new string('B', 64));
        await store.ApplyBatchAsync(
            Batch(
                chats: [Chat(GroupJid, "Garage group", isGroup: true)],
                messages:
                [
                    Message("old-shared", GroupJid, at: At.AddDays(-20)),
                    Message("old-lonely", GroupJid, at: At.AddDays(-19)),
                    Message("old-linked", GroupJid, at: At.AddDays(-30)),
                    Message("old-intake", GroupJid, at: At.AddDays(-30)),
                    Message("new-shared", GroupJid, at: At.AddDays(-1)),
                    Message("edge", GroupJid, at: cutoff)
                ],
                receipts: [new("old-lonely", MemberOne, null, At.AddDays(-19), null, null)]),
            OwnNumbers, At, CancellationToken.None);
        await database.ExecuteAsync(
            $"""
            UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'{sharedKey}' WHERE ProviderMessageId IN (N'old-shared', N'new-shared');
            UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'{lonelyKey}' WHERE ProviderMessageId = N'old-lonely';
            """);
        var (caseId, receiptId) = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            var linked = await context.Set<RetainedWhatsAppMessageEntity>().SingleAsync(item => item.ProviderMessageId == "old-linked");
            context.Add(new WhatsAppMessageCaseLinkEntity
            {
                Id = Guid.NewGuid(), MessageId = linked.Id, CaseId = caseId, LinkedByActor = "test", LinkedAtUtc = At,
                LinkReason = "test", OperationKey = "purge-test"
            });
            var intake = await context.Set<RetainedWhatsAppMessageEntity>().SingleAsync(item => item.ProviderMessageId == "old-intake");
            intake.IntakeReceiptId = receiptId;
            await context.SaveChangesAsync();
        }

        // One at a time, the oldest unlinked first. Its file is still named by a newer message.
        var first = await store.PurgeExpiredAsync(cutoff, 1, CancellationToken.None);
        Assert.Equal(1, first.DeletedMessages);
        Assert.Empty(first.UnreferencedMediaKeys);
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'old-shared'"));

        var second = await store.PurgeExpiredAsync(cutoff, 500, CancellationToken.None);
        Assert.Equal(1, second.DeletedMessages);
        Assert.Equal(lonelyKey, Assert.Single(second.UnreferencedMediaKeys));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageReceipts"));

        var third = await store.PurgeExpiredAsync(cutoff, 500, CancellationToken.None);
        Assert.Equal(0, third.DeletedMessages);

        // Kept: the one linked to a Case, the one an intake item names, the new one and the one exactly at the cutoff.
        Assert.Equal(
            "edge,new-shared,old-intake,old-linked",
            await database.ScalarAsync<string>(
                "SELECT STRING_AGG(ProviderMessageId, N',') WITHIN GROUP (ORDER BY ProviderMessageId) FROM RetainedWhatsAppMessages"));
    }

    [Fact]
    public async Task TheRetentionDaysAreTheStoredSetting()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        Assert.Equal(14, await store.GetRetentionDaysAsync(CancellationToken.None));

        await database.ExecuteAsync("UPDATE WorkflowConfigurations SET WhatsAppRetentionDays = 3");
        Assert.Equal(3, await store.GetRetentionDaysAsync(CancellationToken.None));
    }

    [Fact]
    public async Task StagedFilesAreKeptOnceByContentReadBackAndDeletedWithoutError()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            var staging = new FileSystemWhatsAppMediaStaging(root);
            var hash = new string('D', 64);
            var key = await staging.StoreAsync(hash, "first"u8.ToArray(), "image/png", CancellationToken.None);
            Assert.Equal("whatsapp-staging/" + hash, key);
            // Content is named by its hash, so a second write of the name leaves the first.
            Assert.Equal(key, await staging.StoreAsync(hash, "second"u8.ToArray(), "image/png", CancellationToken.None));
            Assert.Equal("first"u8.ToArray(), (await staging.ReadAsync(key, CancellationToken.None))!.Value.ToArray());

            await staging.DeleteAsync(key, CancellationToken.None);
            Assert.Null(await staging.ReadAsync(key, CancellationToken.None));
            await staging.DeleteAsync(key, CancellationToken.None);

            await Assert.ThrowsAsync<ArgumentException>(
                () => staging.ReadAsync("whatsapp-staging/../outside", CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(
                () => staging.StoreAsync("not-a-hash", "x"u8.ToArray(), "image/png", CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static EfWhatsAppStore StoreOf(LocalDbTestDatabase database) =>
        new(new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options));

    private static WhatsAppIngestBatch Batch(
        IReadOnlyList<WhatsAppIdentityInput>? identities = null,
        IReadOnlyList<WhatsAppChatInput>? chats = null,
        IReadOnlyList<WhatsAppRosterInput>? participants = null,
        IReadOnlyList<WhatsAppMessageInput>? messages = null,
        IReadOnlyList<WhatsAppReceiptInput>? receipts = null,
        IReadOnlyList<WhatsAppMediaCachedInput>? mediaCached = null) =>
        new(
            Guid.NewGuid(), false, At,
            new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
            identities, chats, participants, messages, receipts, mediaCached, null);

    private static WhatsAppChatInput Chat(string jid, string name, bool isGroup = false) =>
        new(jid, name, isGroup, null, null, null, null, null, false, At, 0, 0, null, false, false);

    private static WhatsAppRosterInput Roster(string groupJid, bool replace, params string[] members) =>
        new(groupJid, replace, [.. members.Select(jid => new WhatsAppParticipantInput(jid, jid, null, false, false))]);

    private static WhatsAppMessageInput Message(
        string id,
        string chatJid,
        bool fromMe = false,
        DateTimeOffset? at = null,
        string? body = "hello",
        string type = "chat",
        string? senderPhone = null,
        int? ack = null,
        string? fileHash = null,
        bool cached = false,
        DateTimeOffset? revokedAt = null,
        DateTimeOffset? editedAt = null,
        IReadOnlyList<WhatsAppReactionInput>? reactions = null) =>
        new(
            id, null, chatJid, fromMe, null, null, senderPhone, at ?? At, type, null, ack, false, body, null, null,
            null, null, fileHash, cached, null, null, null, null, null, null, reactions, editedAt, revokedAt);

    private static async Task LinkAsync(LocalDbTestDatabase database, string chatJid, string state)
    {
        await using var context = await database.CreateContextAsync();
        var chatId = await context.Set<WhatsAppChatEntity>().Where(chat => chat.ChatJid == chatJid).Select(chat => chat.Id).SingleAsync();
        var organizationId = Guid.NewGuid();
        context.Add(new OrganizationEntity { Role = "repairer", Id = organizationId, Name = "WhatsApp ingest " + chatJid, Version = 0 });
        context.Add(new WhatsAppChatContactLinkEntity
        {
            Id = Guid.NewGuid(), ChatId = chatId, OrganizationId = organizationId, State = state,
            EvidenceKind = "test", CreatedAtUtc = At, OperationKey = "ingest-" + chatId.ToString("N")
        });
        await context.SaveChangesAsync();
    }

    private static async Task<(Guid CaseId, Guid ReceiptId)> SeedCaseAsync(LocalDbTestDatabase database)
    {
        await using var context = await database.CreateContextAsync();
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        const string reference = "WA-1";
        context.AddRange(
            new OrganizationEntity { Role = "principal", Id = organizationId, Name = "WhatsApp purge test", Version = 0 },
            new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = At },
            new PrincipalEntity
            {
                Id = principalId, OrganizationId = organizationId, SequenceLineageId = lineageId,
                Code = reference, IsActive = true, Version = 0
            },
            new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "whatsapp-purge.pdf",
                MediaType = "application/pdf",
                SourceLength = 1,
                SourceHash = new string('0', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = "whatsapp-purge:" + receiptId.ToString("N"),
                ReceivedAtUtc = At,
                ProcessedAtUtc = At,
                SourceReaderKey = "whatsapp-purge-test",
                SourceReaderVersion = "1",
                Version = 0,
                Decision = "case_created",
                DecisionReason = "WhatsApp purge test",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            },
            new CaseEntity
            {
                Id = caseId, PrincipalId = principalId, SequenceLineageId = lineageId, Year = 2031, Sequence = 1,
                Reference = reference, Type = "inspection", InitialState = "NotReady", CustodyState = "confirmed",
                OriginIntakeReceiptId = receiptId, CreatedAtUtc = At, Version = 1, ConcurrencyToken = Guid.NewGuid()
            });
        await context.SaveChangesAsync();
        return (caseId, receiptId);
    }
}
