using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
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
        Assert.All(bursts, burst => Assert.Empty(burst.LinkedCaseIds));
        Assert.All(bursts.SelectMany(burst => burst.Images), image => Assert.StartsWith("whatsapp-staging/", image.StagedBlobKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ABurstWaitsWhileItIsNotQuietOrAFileHasNotComeAndAFileLongMissingIsLeftOut()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Image("old-ok", At),
            Image("old-missing", At.AddSeconds(200)),
            Image("recent-missing", At.AddMinutes(100)),
            Image("recent-ok", At.AddMinutes(100).AddSeconds(200)));
        await ReadyAsync(database, wanted: true);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = NULL WHERE ProviderMessageId IN (N'old-missing', N'recent-missing')");
        var store = StoreOf(database);

        var early = await store.ListSettledAsync(At.AddMinutes(100).AddSeconds(230), 10, CancellationToken.None);
        Assert.Equal(["old-ok", "recent-ok"], (await Task.WhenAll(early.Select(burst => NamesAsync(database, burst)))));

        // Not yet quiet: 90 seconds after the last image.
        Assert.Empty(await store.ListSettledAsync(At.AddSeconds(50), 10, CancellationToken.None));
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

    private static async Task ApplyAsync(LocalDbTestDatabase database, params WhatsAppMessageInput[] messages) =>
        await new EfWhatsAppStore(new PooledDbContextFactory<PegasusDbContext>(
                new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options))
            .ApplyBatchAsync(
                new(
                    Guid.NewGuid(), false, At,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                    null,
                    [new WhatsAppChatInput(ChatJid, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                    null,
                    messages,
                    null,
                    null,
                    null),
                WhatsAppOwnNumbers.None,
                At,
                CancellationToken.None);

    private static WhatsAppMessageInput Image(string id, DateTimeOffset at) =>
        new(
            id, null, ChatJid, false, Author, null, null, at, "image", null, null, false, null, null, null,
            "image/jpeg", 1000, null, false, null, null, null, null, null, null, null, null, null);
}
