using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Which images of a chat whose files Pegasus wants are ready to be filed as
/// one burst, and what a settled message keeps, against a real database.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppBurstPersistenceTests
{
    private const string ChatJid = "447700900300@s.whatsapp.net";
    private const string Author = "447700900300@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task OneSendersQuietImagesAreOneBurstAndAGapStartsTheNextOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Image("a-1", At),
            Image("a-2", At.AddSeconds(60)),
            Image("b-1", At.AddSeconds(300)),
            Image("c-1", At.AddSeconds(310)) with { AuthorJid = "447700900999@s.whatsapp.net" });
        await ReadyAsync(database, wanted: true);

        var bursts = await StoreOf(database).ListSettledAsync(At.AddMinutes(30), 10, CancellationToken.None);

        Assert.Equal(
            ["a-1,a-2", "b-1", "c-1"],
            await Task.WhenAll(bursts.Select(burst => NamesAsync(database, burst))));
        Assert.All(bursts.SelectMany(burst => burst.LinkedCaseIds.Values), cases => Assert.Empty(cases));
        Assert.All(bursts.SelectMany(burst => burst.Images), image => Assert.StartsWith("whatsapp-staging/", image.StagedBlobKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ABurstWaitsFiveMinutesFromRetentionForAnUncachedFileAndAnHourFromMessageTimeForACachedOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        const string otherAuthor = "447700900998@s.whatsapp.net";
        // Catch-up messages sent 3 hours earlier are retained at At + 3h, alongside a live cached burst.
        await ApplyAtAsync(
            database,
            At.AddHours(3),
            Image("catchup-ok", At),
            Image("catchup-missing", At.AddSeconds(60)),
            Image("cached-missing", At.AddHours(3)) with { AuthorJid = otherAuthor, IsMediaLocallyCached = true },
            Image("cached-ok", At.AddHours(3).AddSeconds(60)) with { AuthorJid = otherAuthor });
        await ReadyAsync(database, wanted: true);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = NULL WHERE ProviderMessageId IN (N'catchup-missing', N'cached-missing')");
        var store = StoreOf(database);

        // 4 minutes after retention: catchup-missing is 3 hours old by message time, but still gets its 5-minute retention wait,
        // and keeps that wait when the office PC caches it during those 5 minutes.
        Assert.Empty(await store.ListSettledAsync(At.AddHours(3).AddMinutes(4), 10, CancellationToken.None));
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET IsMediaLocallyCachedOnHost = 1 WHERE ProviderMessageId = N'catchup-missing'");
        Assert.Empty(await store.ListSettledAsync(At.AddHours(3).AddMinutes(4), 10, CancellationToken.None));

        // 20 minutes after retention: catchup-missing (>5m from retention and >1h from message time) is left out so catchup-ok settles;
        // cached-missing (<1h from message time) still waits.
        var afterUncachedWait = await store.ListSettledAsync(At.AddHours(3).AddMinutes(20), 10, CancellationToken.None);
        Assert.Equal(["catchup-ok"], await Task.WhenAll(afterUncachedWait.Select(burst => NamesAsync(database, burst))));

        // Past an hour from message time: cached-missing is left out too and cached-ok settles.
        var afterCachedWait = await store.ListSettledAsync(At.AddHours(4).AddMinutes(2), 10, CancellationToken.None);
        Assert.Equal(["catchup-ok", "cached-ok"], await Task.WhenAll(afterCachedWait.Select(burst => NamesAsync(database, burst))));

        // Once catchup-ok is marked submitted, a late-arriving file for catchup-missing settles as its own burst.
        var settledFirst = afterUncachedWait[0];
        await store.MarkSubmittedAsync([new(settledFirst.FirstMessageId, WhatsAppBurstIntake.GroupToken(settledFirst.FirstMessageId))], At.AddHours(4).AddMinutes(2), CancellationToken.None);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'c', 64) WHERE ProviderMessageId = N'catchup-missing'");
        var lateBurst = await store.ListSettledAsync(At.AddHours(4).AddMinutes(3), 10, CancellationToken.None);
        Assert.Equal(["catchup-missing", "cached-ok"], await Task.WhenAll(lateBurst.Select(burst => NamesAsync(database, burst))));
    }

    [Fact]
    public async Task OnlyReceivedJpegAndPngImagesOfAChatWhoseFilesAreWantedCount()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Image("ok", At),
            Image("sent", At.AddMinutes(5)) with { FromMe = true },
            Image("sticker", At.AddMinutes(10)) with { MessageType = "sticker" },
            Image("doc", At.AddMinutes(15)) with { MimeType = "application/pdf" },
            Image("revoked", At.AddMinutes(20)) with { RevokedAtUtc = At.AddMinutes(21) },
            Image("png", At.AddMinutes(25)) with { MimeType = "image/png" });
        await ReadyAsync(database, wanted: true);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'e', 64)");
        var store = StoreOf(database);

        var bursts = await store.ListSettledAsync(At.AddHours(3), 10, CancellationToken.None);

        Assert.Equal(["ok", "png"], (await Task.WhenAll(bursts.Select(burst => NamesAsync(database, burst)))));
        Assert.Equal("whatsapp-" + At.AddMinutes(25).UtcDateTime.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture), bursts[1].Images[0].FileName[..24]);
        Assert.EndsWith(".png", bursts[1].Images[0].FileName, StringComparison.Ordinal);

        await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0");
        Assert.Empty(await store.ListSettledAsync(At.AddHours(3), 10, CancellationToken.None));
    }

    [Fact]
    public async Task AMarkedMessageIsNotListedAgainAndItsReceiptIsKeptOnceThereIsOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("m-1", At), Image("m-2", At.AddSeconds(10)));
        await ReadyAsync(database, wanted: true);
        var store = StoreOf(database);
        var burst = Assert.Single(await store.ListSettledAsync(At.AddMinutes(30), 10, CancellationToken.None));
        var token = WhatsAppBurstIntake.GroupToken(burst.FirstMessageId);

        await store.MarkSubmittedAsync(
            [.. burst.Images.Select((image, ordinal) => new WhatsAppBurstMember(image.MessageId, WhatsAppBurstIntake.MemberToken(burst.FirstMessageId, ordinal)))],
            At.AddMinutes(30),
            CancellationToken.None);

        Assert.Empty(await store.ListSettledAsync(At.AddMinutes(31), 10, CancellationToken.None));
        Assert.Equal(0, await store.LinkReceiptsAsync(10, CancellationToken.None));
        Assert.Equal(
            $"{token},{token}:1",
            await database.ScalarAsync<string>(
                "SELECT STRING_AGG(MediaBurstKey, N',') WITHIN GROUP (ORDER BY TimestampUtc) FROM RetainedWhatsAppMessages"));
    }

    [Fact]
    public async Task AMessageNamesTheCasesItStandsLinkedToAndTheBurstReadsThemByMessage()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var kase = await SeedCaseAsync(database, 61);
        await ApplyAsync(database, Image("l-1", At), Image("l-2", At.AddSeconds(10)), Image("l-3", At.AddMinutes(10)));
        await ReadyAsync(database, wanted: true);
        await LinkAsync(database, kase, "l-1");
        await LinkAsync(database, kase, "l-3");
        await LinkAsync(database, kase, "l-2", ended: true);

        var bursts = await StoreOf(database).ListSettledAsync(At.AddHours(1), 10, CancellationToken.None);

        var first = bursts[0];
        Assert.Equal(["l-1", "l-2"], await Task.WhenAll(first.Images.Select(image => ProviderIdAsync(database, image.MessageId))));
        Assert.Equal(kase, Assert.Single(first.LinkedCaseIds[first.Images[0].MessageId]));
        Assert.Empty(first.LinkedCaseIds[first.Images[1].MessageId]);
        Assert.Equal(kase, Assert.Single(Assert.Single(bursts[1].LinkedCaseIds.Values)));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([.. first.LinkedCaseIds.Values]));
        Assert.Equal(kase, WhatsAppBurstIntake.DeclaredCase([.. bursts[1].LinkedCaseIds.Values]));
    }

    [Fact]
    public async Task AMessageKeepsTheReceiptItsTokenNamesOnceThatReceiptExistsAndNeverAnotherChannelsOrASkippedOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("r-1", At), Image("r-2", At.AddSeconds(10)), Image("r-3", At.AddMinutes(10)));
        await ReadyAsync(database, wanted: true);
        var store = StoreOf(database);
        var bursts = await store.ListSettledAsync(At.AddHours(1), 10, CancellationToken.None);
        var burst = bursts[0];
        var token = WhatsAppBurstIntake.GroupToken(burst.FirstMessageId);
        await store.MarkSubmittedAsync(
            [
                new(burst.Images[0].MessageId, token),
                new(burst.Images[1].MessageId, token + ":1"),
                new(bursts[1].Images[0].MessageId, WhatsAppBurstIntake.SkippedKey)
            ],
            At.AddHours(1),
            CancellationToken.None);
        Assert.Equal(0, await store.LinkReceiptsAsync(10, CancellationToken.None));

        await AddReceiptAsync(database, "whatsapp", token);
        await AddReceiptAsync(database, "manual_upload", token + ":1");
        Assert.Equal(1, await store.LinkReceiptsAsync(10, CancellationToken.None));
        await AddReceiptAsync(database, "whatsapp", token + ":1");
        Assert.Equal(1, await store.LinkReceiptsAsync(10, CancellationToken.None));
        Assert.Equal(0, await store.LinkReceiptsAsync(10, CancellationToken.None));

        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IntakeReceiptId IS NOT NULL AND MediaBurstKey IN (N'" + token + "', N'" + token + ":1')"));
        Assert.Equal(
            token,
            await database.ScalarAsync<string>(
                "SELECT TOP 1 r.ExternalReceiptToken FROM RetainedWhatsAppMessages m JOIN IntakeReceipts r ON r.Id = m.IntakeReceiptId WHERE m.ProviderMessageId = N'r-1'"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'" + WhatsAppBurstIntake.SkippedKey + "' AND IntakeReceiptId IS NULL"));
        Assert.Empty(await store.ListSettledAsync(At.AddHours(2), 10, CancellationToken.None));
    }

    private static async Task AddReceiptAsync(LocalDbTestDatabase database, string channel, string token)
    {
        await using var context = await database.CreateContextAsync();
        var id = Guid.NewGuid();
        context.IntakeReceipts.Add(new IntakeReceiptEntity
        {
            Id = id,
            SourceFileName = "shot.jpg",
            MediaType = "image/jpeg",
            SourceLength = 3,
            SourceHash = $"{id:N}{id:N}",
            SourceChannel = channel,
            ExternalReceiptToken = token,
            ReceivedAtUtc = At,
            ProcessedAtUtc = At,
            SourceReaderKey = "test",
            SourceReaderVersion = "1",
            Version = 1,
            Decision = "needs_sorting",
            DecisionReason = "test",
            EvidenceJson = EfIntakeReceiptStore.SerializeEvidence([]),
            FieldsJson = EfIntakeReceiptStore.SerializeFields([]),
            OcrCandidatesJson = EfIntakeReceiptStore.SerializeEnvelope<IReadOnlyList<ScannedPdfOcrCandidate>>([])
        });
        await context.SaveChangesAsync();
    }

    private static Task<string> ProviderIdAsync(LocalDbTestDatabase database, Guid messageId) =>
        database.ScalarAsync<string>($"SELECT ProviderMessageId FROM RetainedWhatsAppMessages WHERE Id = '{messageId:D}'");

    private static async Task LinkAsync(LocalDbTestDatabase database, Guid caseId, string providerMessageId, bool ended = false)
    {
        var messageId = await database.ScalarAsync<Guid>(
            $"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppMessageCaseLinkEntity
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            CaseId = caseId,
            LinkedByActor = "staff-1",
            LinkedAtUtc = At,
            LinkReason = "staff",
            OperationKey = "key-" + providerMessageId,
            UnlinkedAtUtc = ended ? At.AddMinutes(5) : null,
            UnlinkedByActor = ended ? "staff-1" : null,
            UnlinkReason = ended ? "wrong Case" : null
        });
        await context.SaveChangesAsync();
    }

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

    private static async Task<string> NamesAsync(LocalDbTestDatabase database, WhatsAppBurst burst)
    {
        var ids = burst.Images.OrderBy(image => image.TimestampUtc).Select(image => image.MessageId).ToList();
        await using var context = await database.CreateContextAsync();
        var names = new List<string>();
        foreach (var id in ids)
        {
            names.Add(await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => item.Id == id)
                .Select(item => item.ProviderMessageId)
                .SingleAsync());
        }

        return string.Join(',', names);
    }

    private static EfWhatsAppBurstStore StoreOf(LocalDbTestDatabase database) =>
        new(new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options));

    /// <summary>The chat's files are wanted (its own override is on) and every image has a staged file.</summary>
    private static async Task ReadyAsync(LocalDbTestDatabase database, bool wanted)
    {
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AutoIngestImagesOverride = {(wanted ? 1 : 0)}");
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'd', 64) WHERE MimeType IS NOT NULL");
    }

    private static Task ApplyAsync(LocalDbTestDatabase database, params WhatsAppMessageInput[] messages) =>
        ApplyAtAsync(database, At, messages);

    private static async Task ApplyAtAsync(
        LocalDbTestDatabase database,
        DateTimeOffset retainedAt,
        params WhatsAppMessageInput[] messages) =>
        await new EfWhatsAppStore(new PooledDbContextFactory<PegasusDbContext>(
                new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options))
            .ApplyBatchAsync(
                new(
                    Guid.NewGuid(), false, retainedAt,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, retainedAt, 1),
                    null,
                    [new WhatsAppChatInput(ChatJid, "A garage", false, null, null, null, null, null, false, retainedAt, 0, 0, null, false, false)],
                    null,
                    messages,
                    null,
                    null,
                    null),
                WhatsAppOwnNumbers.None,
                retainedAt,
                CancellationToken.None);

    private static WhatsAppMessageInput Image(string id, DateTimeOffset at) =>
        new(
            id, null, ChatJid, false, Author, null, null, at, "image", null, null, false, null, null, null,
            "image/jpeg", 1000, null, false, null, null, null, null, null, null, null, null, null);
}
