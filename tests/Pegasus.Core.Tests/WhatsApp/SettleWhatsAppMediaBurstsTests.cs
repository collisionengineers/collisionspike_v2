using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>Quiet bursts from chats whose files Pegasus wants are filed as one intake submission.</summary>
public sealed class SettleWhatsAppMediaBurstsTests
{
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly Guid ChatId = new("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid CaseA = new("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid CaseB = new("00000000-0000-0000-0000-00000000000b");
    private static readonly byte[] Bytes = [1, 2, 3];

    [Fact]
    public void ABurstFilesToTheOneCaseEveryMessageOfItIsLinkedToAndToNoneOtherwise()
    {
        Assert.Equal(CaseA, WhatsAppBurstIntake.DeclaredCase([[CaseA], [CaseA, CaseA]]));
        Assert.Equal(CaseA, WhatsAppBurstIntake.DeclaredCase([[CaseA, CaseB], [CaseA]]));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([[CaseA, CaseB], [CaseA, CaseB]]));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([[CaseA], [CaseB]]));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([[CaseA], []]));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([[], []]));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([]));
    }

    [Fact]
    public void TheBurstsTokensAreNamedByItsFirstMessageAndFollowTheGroupMemberShape()
    {
        var first = new Guid("00000000-0000-0000-0000-0000000000f1");

        Assert.Equal("wa-" + first.ToString("N"), WhatsAppBurstIntake.GroupToken(first));
        Assert.Equal(WhatsAppBurstIntake.GroupToken(first), WhatsAppBurstIntake.MemberToken(first, 0));
        Assert.Equal(WhatsAppBurstIntake.GroupToken(first) + ":2", WhatsAppBurstIntake.MemberToken(first, 2));
        Assert.Equal(TimeSpan.FromMinutes(5), WhatsAppBurstIntake.UncachedFileWait);
        Assert.Equal(TimeSpan.FromHours(1), WhatsAppBurstIntake.FileWait);
        Assert.True(WhatsAppBurstIntake.Quiet < WhatsAppBurstIntake.UncachedFileWait);
    }

    [Fact]
    public async Task AQuietBurstIsSubmittedAsOneWhatsAppGroupInTimeOrderAndEachMessageIsMarked()
    {
        var first = Image(1, At);
        var second = Image(2, At.AddSeconds(5));
        var store = new FakeStore(Burst(first.MessageId, [second, first], CaseA));
        var group = new FakeGroupSubmission();
        var settle = new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)));

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(new WhatsAppBurstSummary(1, 2, 3, 0), summary);
        var request = Assert.Single(group.Requests);
        Assert.Equal(IntakeSourceChannel.WhatsApp, request.Channel);
        Assert.Equal(WhatsAppBurstIntake.GroupToken(first.MessageId), request.SubmissionToken);
        Assert.Equal(IntakeActorIdentity.WhatsAppBurst, request.Actor);
        Assert.Equal(CaseA, request.DeclaredCaseId);
        Assert.Equal([0, 1], request.Files.Select(file => file.Ordinal).ToArray());
        Assert.Equal(
            [WhatsAppBurstIntake.MemberToken(first.MessageId, 0), WhatsAppBurstIntake.MemberToken(first.MessageId, 1)],
            request.Files.Select(file => file.Source.SourceIdentity.ExternalReceiptToken).ToArray());
        Assert.All(request.Files, file => Assert.Equal(IntakeSourceChannel.WhatsApp, file.Source.SourceIdentity.Channel));
        Assert.Equal(first.FileName, request.Files[0].Source.FileName);
        Assert.Equal(Bytes.Length, request.Files[0].Source.ContentLength);
        Assert.Equal(
            [first.MessageId, second.MessageId],
            store.Marked.Select(member => member.MessageId).ToArray());
        Assert.Equal(At.AddMinutes(5), store.MarkedAt);
    }

    [Fact]
    public async Task AFileThatCannotBeReadIsSetAsideForGoodAndTheOthersAreFiledWithoutIt()
    {
        var kept = Image(1, At);
        var lost = Image(2, At.AddSeconds(5));
        var store = new FakeStore(Burst(kept.MessageId, [kept, lost]));
        var group = new FakeGroupSubmission();
        var staging = new FakeStaging(Bytes) { Missing = { lost.StagedBlobKey } };
        var settle = new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(5)));

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        var request = Assert.Single(group.Requests);
        Assert.Single(request.Files);
        Assert.Null(request.DeclaredCaseId);
        Assert.Equal(new WhatsAppBurstSummary(1, 1, 3, 1), summary);
        Assert.Equal(
            [(kept.MessageId, WhatsAppBurstIntake.GroupToken(kept.MessageId)), (lost.MessageId, WhatsAppBurstIntake.SkippedKey)],
            store.Marked.Select(member => (member.MessageId, member.MemberToken)).OrderBy(member => member.MessageId).ToArray());
    }

    [Fact]
    public async Task ABurstWithNoReadableFileIsSetAsideSoItNeverHoldsBackNewerBursts()
    {
        var empty = Image(1, At);
        var huge = Image(2, At.AddMinutes(1));
        var store = new FakeStore(Burst(empty.MessageId, [empty]), Burst(huge.MessageId, [huge]));
        var group = new FakeGroupSubmission();
        var staging = new FakeStaging(Bytes)
        {
            Missing = { empty.StagedBlobKey },
            Oversized = { huge.StagedBlobKey }
        };
        var settle = new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(5)));

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        Assert.Empty(group.Requests);
        Assert.Equal(new WhatsAppBurstSummary(0, 0, 3, 2), summary);
        Assert.All(store.Marked, member => Assert.Equal(WhatsAppBurstIntake.SkippedKey, member.MemberToken));
        Assert.Equal(2, store.Marked.Count);
    }

    [Fact]
    public async Task ABurstWhoseEarlierSubmissionNoLongerMatchesIsSetAsideAndDoesNotStopTheOthers()
    {
        var bad = Image(1, At);
        var good = Image(2, At.AddMinutes(1));
        var store = new FakeStore(Burst(bad.MessageId, [bad]), Burst(good.MessageId, [good]));
        var group = new FakeGroupSubmission { ConflictFor = WhatsAppBurstIntake.GroupToken(bad.MessageId) };
        var settle = new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)));

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(new WhatsAppBurstSummary(1, 1, 3, 1), summary);
        Assert.Equal(
            [(bad.MessageId, WhatsAppBurstIntake.SkippedKey), (good.MessageId, WhatsAppBurstIntake.GroupToken(good.MessageId))],
            store.Marked.Select(member => (member.MessageId, member.MemberToken)).OrderBy(member => member.MessageId).ToArray());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => settle.ExecuteAsync(0, CancellationToken.None));
    }

    [Fact]
    public async Task AnImageLinkedToAnotherCaseThanItsSiblingsMakesTheBurstReadLikeAnyOther()
    {
        var one = Image(1, At);
        var two = Image(2, At.AddSeconds(5));
        var store = new FakeStore(new WhatsAppBurst(
            one.MessageId,
            ChatId,
            [one, two],
            new Dictionary<Guid, IReadOnlyList<Guid>> { [one.MessageId] = [CaseA], [two.MessageId] = [] }));
        var group = new FakeGroupSubmission();
        var settle = new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)));

        await settle.ExecuteAsync(5, CancellationToken.None);

        Assert.Null(Assert.Single(group.Requests).DeclaredCaseId);
    }

    [Fact]
    public void AFileNameTheDocumentStoreWouldRefuseIsNotUsableAndOneAtTheLimitIs()
    {
        Assert.Equal("Front.jpg", WhatsAppFileNames.Usable("  Front.jpg "));
        Assert.Equal(new string('n', 251) + ".jpg", WhatsAppFileNames.Usable(new string('n', 251) + ".jpg"));
        Assert.Null(WhatsAppFileNames.Usable(new string('n', 252) + ".jpg"));
        Assert.Null(WhatsAppFileNames.Usable("a/b.jpg"));
        Assert.Null(WhatsAppFileNames.Usable("a\\b.jpg"));
        Assert.Null(WhatsAppFileNames.Usable(".."));
        Assert.Null(WhatsAppFileNames.Usable("."));
        Assert.Null(WhatsAppFileNames.Usable("bad\u0007.jpg"));
        Assert.Null(WhatsAppFileNames.Usable("   "));
        Assert.Null(WhatsAppFileNames.Usable(null));
    }

    private static WhatsAppBurst Burst(Guid first, WhatsAppBurstImage[] images, Guid? linkedCase = null) =>
        new(
            first,
            ChatId,
            images,
            images.ToDictionary(
                image => image.MessageId,
                image => (IReadOnlyList<Guid>)(linkedCase is { } kase ? [kase] : [])));

    private static WhatsAppBurstImage Image(int number, DateTimeOffset at) =>
        new(
            new Guid($"00000000-0000-0000-0000-{number:D12}"),
            at,
            "whatsapp-staging/" + new string((char)('A' + number), 64),
            "image/jpeg",
            $"shot-{number}.jpg");

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeStore(params WhatsAppBurst[] bursts) : IWhatsAppBurstStore
    {
        public List<WhatsAppBurstMember> Marked { get; } = [];
        public DateTimeOffset? MarkedAt { get; private set; }

        public Task<IReadOnlyList<WhatsAppBurst>> ListSettledAsync(
            DateTimeOffset nowUtc, int maximumBursts, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WhatsAppBurst>>(bursts);

        public Task MarkSubmittedAsync(
            IReadOnlyList<WhatsAppBurstMember> members, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Marked.AddRange(members);
            MarkedAt = nowUtc;
            return Task.CompletedTask;
        }

        public Task<int> LinkReceiptsAsync(int maximum, CancellationToken cancellationToken) => Task.FromResult(3);
    }

    private sealed class FakeStaging(byte[] content) : IWhatsAppMediaStaging
    {
        public HashSet<string> Missing { get; } = [];
        public HashSet<string> Oversized { get; } = [];

        public Task<string> StoreAsync(
            string sha256, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult(Missing.Contains(storageKey)
                ? default(ReadOnlyMemory<byte>?)
                : Oversized.Contains(storageKey)
                    ? new ReadOnlyMemory<byte>(new byte[IntakeEnvelopeLimits.MaximumContentLength + 1])
                    : new ReadOnlyMemory<byte>(content));

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeGroupSubmission : IGroupedIntakeSubmission
    {
        public List<StreamedGroupedIntakeSubmissionRequest> Requests { get; } = [];
        public string? ConflictFor { get; init; }

        public Task<GroupedIntakeSubmissionResult> ExecuteStreamedAsync(
            StreamedGroupedIntakeSubmissionRequest request, CancellationToken cancellationToken = default)
        {
            if (request.SubmissionToken == ConflictFor)
            {
                throw new InvalidDataException("The submission group is missing a file member.");
            }

            Requests.Add(request);
            return Task.FromResult<GroupedIntakeSubmissionResult>(null!);
        }
    }
}
