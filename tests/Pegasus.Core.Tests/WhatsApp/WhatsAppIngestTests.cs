using System.Security.Cryptography;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>
/// What a batch may carry, how a file is checked before it is kept, who the
/// office's own numbers are and what the hourly purge asks of its store.
/// </summary>
public sealed class WhatsAppIngestTests
{
    private static readonly DateTimeOffset Now = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly byte[] Picture = "the picture bytes"u8.ToArray();
    private static readonly string[] TwoIds = ["7", "8"];
    private static readonly string[] LongId = ["long-key-id"];
    private static readonly string[] KeyIds = ["4", "5"];

    [Theory]
    [InlineData("07700 900123", "447700900123", "uk-local")]
    [InlineData("+44 7700 900123", "447700900123", "plus")]
    [InlineData("0044 7700 900123", "447700900123", "double-zero")]
    [InlineData("447700900123@s.whatsapp.net", "447700900123", "jid")]
    [InlineData("none", "", "no-digit")]
    public void APhoneNumberHasOneShapeWhateverWasConfiguredOrSent(string text, string expected, string name)
    {
        Assert.False(string.IsNullOrEmpty(name));
        Assert.Equal(expected, WhatsAppIngestPolicy.NormalizePhone(text));
    }

    [Fact]
    public void AMessageIsCollisionEngineersWhenTheOfficeAccountSentItOrAConfiguredNumberDid()
    {
        var own = new WhatsAppOwnNumbers("07700 900123;none".Split(';'));

        Assert.True(own.IsCollisionEngineers(fromMe: true, senderPhone: null));
        Assert.True(own.IsCollisionEngineers(fromMe: false, senderPhone: "447700900123"));
        Assert.False(own.IsCollisionEngineers(fromMe: false, senderPhone: "447700900999"));
        Assert.False(own.IsCollisionEngineers(fromMe: false, senderPhone: null));
        Assert.False(WhatsAppOwnNumbers.None.IsCollisionEngineers(fromMe: false, senderPhone: "447700900123"));
    }

    [Fact]
    public void ABatchOverTheLimitsOrWithoutItsKeysIsRefusedWhole()
    {
        var ok = Message("m-1", "chat@g.us");
        WhatsAppIngestPolicy.Validate(Batch(messages: [ok]));

        Assert.Throws<ArgumentException>(() => WhatsAppIngestPolicy.Validate(Batch(batchId: Guid.Empty)));
        Assert.Throws<ArgumentException>(() => WhatsAppIngestPolicy.Validate(
            Batch(messages: [.. Enumerable.Range(0, WhatsAppIngestPolicy.MaximumMessagesPerBatch + 1)
                .Select(index => Message("m-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture), "chat@g.us"))])));
        Assert.Throws<ArgumentException>(() => WhatsAppIngestPolicy.Validate(Batch(messages: [ok with { ProviderMessageId = " " }])));
        Assert.Throws<ArgumentException>(() => WhatsAppIngestPolicy.Validate(Batch(messages: [ok with { ChatJid = null }])));
        Assert.Throws<ArgumentException>(() => WhatsAppIngestPolicy.Validate(
            Batch(messages: [ok with { ProviderMessageId = new string('x', WhatsAppIngestPolicy.ProviderMessageIdLength + 1) }])));
        Assert.Throws<ArgumentException>(() => WhatsAppIngestPolicy.Validate(Batch(messages: [ok with { TimestampUtc = default }])));
        Assert.Throws<ArgumentException>(() => WhatsAppIngestPolicy.Validate(
            Batch(directory: Enumerable.Range(0, WhatsAppIngestPolicy.MaximumDirectoryItemsPerBatch + 1)
                .Select(index => new WhatsAppIdentityInput(
                    "lid-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture), null, null, null, null, null, false))
                .ToList())));
    }

    [Fact]
    public void TextIsCutToItsColumnAndAListThatDoesNotFitLosesItsLastItems()
    {
        Assert.Null(WhatsAppIngestPolicy.Clip("  ", 10));
        Assert.Equal("abc", WhatsAppIngestPolicy.Clip("abcdef", 3));
        Assert.Null(WhatsAppIngestPolicy.JsonList([], 50));
        Assert.Equal("[\"7\",\"8\"]", WhatsAppIngestPolicy.JsonList(TwoIds, 50));
        Assert.Equal("[\"7\"]", WhatsAppIngestPolicy.JsonList(TwoIds, 6));
        Assert.Null(WhatsAppIngestPolicy.JsonList(LongId, 4));
    }

    [Fact]
    public void AnInlinePictureIsAJpegOfABoundedSize()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
        var largest = new byte[WhatsAppIngestPolicy.MaximumThumbnailBytes];
        jpeg.CopyTo(largest, 0);
        var tooLarge = new byte[WhatsAppIngestPolicy.MaximumThumbnailBytes + 1];
        jpeg.CopyTo(tooLarge, 0);

        Assert.Equal(jpeg, WhatsAppIngestPolicy.Thumbnail(Convert.ToBase64String(jpeg)));
        Assert.Equal(largest, WhatsAppIngestPolicy.Thumbnail(Convert.ToBase64String(largest)));
        Assert.Null(WhatsAppIngestPolicy.Thumbnail(Convert.ToBase64String(tooLarge)));
        Assert.Null(WhatsAppIngestPolicy.Thumbnail(Convert.ToBase64String("not a picture"u8)));
        Assert.Null(WhatsAppIngestPolicy.Thumbnail("not base64!"));
        Assert.Null(WhatsAppIngestPolicy.Thumbnail(" "));
        Assert.Null(WhatsAppIngestPolicy.Thumbnail(null));
    }

    [Theory]
    [InlineData("image", "image/jpeg", 1L, true)]
    [InlineData("document", "APPLICATION/PDF", StageWhatsAppMedia.MaximumBytes, true)]
    [InlineData("document", null, null, true)]
    [InlineData("document", "application/pdf", StageWhatsAppMedia.MaximumBytes + 1, false)]
    [InlineData("document", "application/zip", 1L, false)]
    [InlineData("video", "video/mp4", 1L, false)]
    [InlineData("audio", null, 1L, false)]
    [InlineData("ptt", null, 1L, false)]
    [InlineData("sticker", "image/webp", 1L, false)]
    public void AFileOfAKindOrSizeTheReaderNeverSendsCannotBeAskedFor(
        string messageType, string? mimeType, long? fileSize, bool expected) =>
        Assert.Equal(expected, StageWhatsAppMedia.CanBeRequested(messageType, mimeType, fileSize));

    [Fact]
    public async Task AFileIsKeptOnlyWhenItsContentMatchesItsHashAndItsChatOrItselfIsWanted()
    {
        var digest = SHA256.HashData(Picture);
        var hash = Convert.ToBase64String(digest);
        var hex = Convert.ToHexString(digest);
        var store = new RecordingStore { Target = new WhatsAppMediaTarget(ChatWantsMedia: true, FileRequested: false, FileHash: hash) };
        var staging = new RecordingStaging();
        var stage = new StageWhatsAppMedia(store, staging, new FixedTimeProvider(Now));

        var stored = await stage.ExecuteAsync("m-1", "image/jpeg; charset=binary", hash, hex.ToLowerInvariant(), Picture, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.Stored, stored.Outcome);
        Assert.Equal("whatsapp-staging/" + hex, stored.StorageKey);
        Assert.Equal(hex, staging.StoredHash);
        Assert.Equal("image/jpeg", staging.StoredType);
        Assert.Equal("m-1", store.Recorded!.Value.Id);
        Assert.Equal("whatsapp-staging/" + hex, store.Recorded.Value.Key);
        Assert.Equal(hex, store.Recorded.Value.Sha256);

        var wrongHash = await stage.ExecuteAsync("m-1", "image/jpeg", Convert.ToBase64String(SHA256.HashData("other"u8)), null, Picture, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.HashMismatch, wrongHash.Outcome);
        var wrongHex = await stage.ExecuteAsync("m-1", "image/jpeg", hash, new string('A', 64), Picture, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.HashMismatch, wrongHex.Outcome);
        var noHash = await stage.ExecuteAsync("m-1", "image/jpeg", null, null, Picture, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.HashMismatch, noHash.Outcome);
        var empty = await stage.ExecuteAsync("m-1", "image/jpeg", hash, null, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.HashMismatch, empty.Outcome);
        var notAPicture = await stage.ExecuteAsync("m-1", "text/plain", hash, null, Picture, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.UnsupportedType, notAPicture.Outcome);

        store.Target = new WhatsAppMediaTarget(false, false, hash);
        Assert.Equal(WhatsAppMediaOutcome.NotWanted, (await stage.ExecuteAsync("m-1", "image/png", hash, null, Picture, CancellationToken.None)).Outcome);
        store.Target = new WhatsAppMediaTarget(false, true, hash);
        Assert.Equal(WhatsAppMediaOutcome.Stored, (await stage.ExecuteAsync("m-1", "application/pdf", hash, null, Picture, CancellationToken.None)).Outcome);
        store.Target = new WhatsAppMediaTarget(true, false, new string('Q', 44));
        Assert.Equal(WhatsAppMediaOutcome.HashMismatch, (await stage.ExecuteAsync("m-1", "image/png", hash, null, Picture, CancellationToken.None)).Outcome);
        store.Target = null;
        Assert.Equal(WhatsAppMediaOutcome.UnknownMessage, (await stage.ExecuteAsync("m-1", "image/png", hash, null, Picture, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task ABatchRecordsTheReaderAsAcceptedAndAHeartbeatDoesNot()
    {
        var store = new RecordingStore();
        var states = new RecordingStates();
        var health = new WhatsAppHealthInput("OFFICE-PC", true, 7, 1, 12, 0, 0, 0, KeyIds, false, Now, 100);

        var answer = await new IngestWhatsAppBatch(store, states, WhatsAppOwnNumbers.None, new FixedTimeProvider(Now))
            .ExecuteAsync(Batch(health: health), CancellationToken.None);
        Assert.Equal(14, answer.RetentionDays);
        Assert.True(states.Last.BatchAccepted);
        Assert.Equal("[\"4\",\"5\"]", states.Last.Report.UnresolvedKeyIdsJson);

        await new RecordWhatsAppHeartbeat(store, states, new FixedTimeProvider(Now)).ExecuteAsync(health, CancellationToken.None);
        Assert.False(states.Last.BatchAccepted);

        await Assert.ThrowsAsync<ArgumentException>(
            () => new IngestWhatsAppBatch(store, states, WhatsAppOwnNumbers.None, new FixedTimeProvider(Now))
                .ExecuteAsync(Batch(health: null), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => new RecordWhatsAppHeartbeat(store, states, new FixedTimeProvider(Now)).ExecuteAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task ThePurgeAsksForMessagesOlderThanTheRetentionDaysInBatchesOf500AndDeletesTheFilesNothingNames()
    {
        var store = new RecordingStore
        {
            RetentionDays = 3,
            Purged = new WhatsAppPurgeResult(2, [WhatsAppMediaKeys.KeyOf(new string('A', 64)), WhatsAppMediaKeys.KeyOf(new string('B', 64))])
        };
        var staging = new RecordingStaging();

        var summary = await new PurgeExpiredWhatsAppData(store, staging, new FixedTimeProvider(Now))
            .ExecuteAsync(CancellationToken.None);

        Assert.Equal(new WhatsAppPurgeSummary(2, 2), summary);
        Assert.Equal(Now.AddDays(-3), store.PurgeAsked!.Value.Cutoff);
        Assert.Equal(500, store.PurgeAsked.Value.Maximum);
        Assert.Equal(2, staging.Deleted.Count);
        Assert.Equal("whatsapp-staging/" + new string('A', 64), staging.Deleted[0]);
    }

    [Fact]
    public void OnlyKeysTheStoreWroteAreStagedFileKeys()
    {
        var key = WhatsAppMediaKeys.KeyOf(new string('0', 64));

        Assert.True(WhatsAppMediaKeys.IsKey(key));
        Assert.False(WhatsAppMediaKeys.IsKey(null));
        Assert.False(WhatsAppMediaKeys.IsKey("whatsapp-staging/../" + new string('0', 64)));
        Assert.False(WhatsAppMediaKeys.IsKey("staging/" + new string('0', 64)));
        Assert.False(WhatsAppMediaKeys.IsKey("whatsapp-staging/" + new string('a', 64)));
        Assert.False(WhatsAppMediaKeys.IsKey("whatsapp-staging/" + new string('0', 63)));
    }

    private static WhatsAppIngestBatch Batch(
        Guid? batchId = null,
        WhatsAppHealthInput? health = null,
        IReadOnlyList<WhatsAppMessageInput>? messages = null,
        IReadOnlyList<WhatsAppIdentityInput>? directory = null) =>
        new(
            batchId ?? Guid.NewGuid(), false, Now, health, directory, null, null, messages, null, null, null);

    private static WhatsAppMessageInput Message(string id, string chatJid) =>
        new(
            id, null, chatJid, false, null, null, null, Now, "chat", null, null, false, "hello", null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingStore : IWhatsAppStore
    {
        public WhatsAppMediaTarget? Target { get; set; }
        public int RetentionDays { get; set; } = 14;
        public WhatsAppPurgeResult Purged { get; set; } = new(0, []);
        public (string Id, string Key, string Sha256)? Recorded { get; private set; }
        public (DateTimeOffset Cutoff, int Maximum)? PurgeAsked { get; private set; }

        public Task<WhatsAppApplyResult> ApplyBatchAsync(
            WhatsAppIngestBatch batch, WhatsAppOwnNumbers ownNumbers, DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => Task.FromResult(new WhatsAppApplyResult(0, 0));

        public Task<WhatsAppBridgeInstructions> GetInstructionsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new WhatsAppBridgeInstructions(RetentionDays, [], []));

        public Task<WhatsAppMediaTarget?> FindMediaTargetAsync(string providerMessageId, CancellationToken cancellationToken) =>
            Task.FromResult(Target);

        public Task<bool> RecordStagedMediaAsync(
            string providerMessageId, string storageKey, string sha256, DateTimeOffset nowUtc,
            CancellationToken cancellationToken)
        {
            Recorded = (providerMessageId, storageKey, sha256);
            return Task.FromResult(true);
        }

        public Task<int> GetRetentionDaysAsync(CancellationToken cancellationToken) => Task.FromResult(RetentionDays);

        public Task<WhatsAppPurgeResult> PurgeExpiredAsync(
            DateTimeOffset cutoffUtc, int maximumMessages, CancellationToken cancellationToken)
        {
            PurgeAsked = (cutoffUtc, maximumMessages);
            return Task.FromResult(Purged);
        }
    }

    private sealed class RecordingStaging : IWhatsAppMediaStaging
    {
        public string? StoredHash { get; private set; }
        public string? StoredType { get; private set; }
        public List<string> Deleted { get; } = [];

        public Task<string> StoreAsync(
            string sha256, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken)
        {
            StoredHash = sha256;
            StoredType = contentType;
            return Task.FromResult(WhatsAppMediaKeys.KeyOf(sha256));
        }

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken)
        {
            Deleted.Add(storageKey);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingStates : IWhatsAppBridgeStates
    {
        public (WhatsAppBridgeHealthReport Report, bool BatchAccepted) Last { get; private set; }

        public Task<WhatsAppBridgeState?> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult<WhatsAppBridgeState?>(null);

        public Task RecordAsync(
            WhatsAppBridgeHealthReport report, bool batchAccepted, DateTimeOffset nowUtc,
            CancellationToken cancellationToken)
        {
            Last = (report, batchAccepted);
            return Task.CompletedTask;
        }
    }
}
