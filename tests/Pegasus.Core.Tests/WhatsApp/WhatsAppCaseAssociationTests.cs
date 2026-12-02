using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>
/// Which Case a message belongs to, how the sweep walks the messages that
/// have none, and who may link and unlink by hand.
/// </summary>
public sealed class WhatsAppCaseAssociationTests
{
    private static readonly DateTimeOffset Now = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly Guid CaseA = new("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid CaseB = new("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid MessageId = new("00000000-0000-0000-0000-0000000000f1");
    private static readonly Guid[] None = [];

    [Fact]
    public void ASignalAloneLinksWhenItNamesExactlyOneCase()
    {
        var target = WhatsAppCaseAssociationPolicy.SelectTarget(Evidence(registration: [CaseA]));

        Assert.NotNull(target);
        Assert.Equal(CaseA, target.CaseId);
        Assert.Equal("vehicle_registration", target.Reason);
    }

    [Fact]
    public void NoSignalLinksNothingAndTwoCasesLeaveTheMessageForStaff()
    {
        Assert.Null(WhatsAppCaseAssociationPolicy.SelectTarget(Evidence()));
        Assert.Null(WhatsAppCaseAssociationPolicy.SelectTarget(Evidence(registration: [CaseA, CaseB])));
        Assert.Null(WhatsAppCaseAssociationPolicy.SelectTarget(Evidence(sibling: [CaseA], registration: [CaseB])));
    }

    [Fact]
    public void SignalsThatOfferSomethingAreIntersectedSoANarrowerOneSettlesABroaderOne()
    {
        var target = WhatsAppCaseAssociationPolicy.SelectTarget(
            Evidence(quoted: [CaseA, CaseB], reference: [CaseB], registration: [CaseA, CaseB]));

        Assert.NotNull(target);
        Assert.Equal(CaseB, target.CaseId);
        Assert.Equal("quoted_reply,case_or_claim_reference,vehicle_registration", target.Reason);
        Assert.Equal(
            "quoted_reply,burst_or_album_sibling",
            WhatsAppCaseAssociationPolicy.SelectTarget(Evidence(quoted: [CaseA], sibling: [CaseA]))!.Reason);
    }

    [Fact]
    public async Task TheSweepReadsAPageLinksWhatItCanAndResumesAfterTheLastMessageUntilThePageIsShort()
    {
        var first = new WhatsAppAssociationPosition(Now, Guid.NewGuid());
        var second = new WhatsAppAssociationPosition(Now.AddSeconds(1), Guid.NewGuid());
        var store = new RecordingStore();
        store.Pages.Enqueue([first, second]);
        store.Pages.Enqueue([]);
        store.Evidence[first.MessageId] = Evidence(first.MessageId, registration: [CaseA]);
        var cursor = new WhatsAppAssociationSweepCursor();
        var sweep = new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(Now));

        var full = await sweep.ExecuteAsync(2, CancellationToken.None);

        Assert.Equal(new WhatsAppAssociationSummary(2, 1), full);
        Assert.Equal(second, cursor.After);
        Assert.Equal(first.MessageId, Assert.Single(store.Linked));
        var end = await sweep.ExecuteAsync(2, CancellationToken.None);
        Assert.Equal(new WhatsAppAssociationSummary(0, 0), end);
        Assert.Null(cursor.After);
        Assert.Equal(2, store.Afters.Count);
        Assert.Null(store.Afters[0]);
        Assert.Equal(second, store.Afters[1]);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sweep.ExecuteAsync(0, CancellationToken.None));
    }

    [Fact]
    public async Task NewlyRetainedMessagesRunInTimeOrderAheadOfTheOldestQueueWithoutReadingAnyMessageTwice()
    {
        var old = new WhatsAppAssociationPosition(Now.AddHours(-2), Guid.NewGuid());
        var parent = new WhatsAppAssociationPosition(Now.AddSeconds(10), Guid.NewGuid());
        var reply = new WhatsAppAssociationPosition(Now.AddSeconds(20), Guid.NewGuid());
        var store = new RecordingStore();
        // The store returns recent messages newest first; the sweep walks them in time order.
        store.RecentPages.Enqueue([reply, parent]);
        store.Pages.Enqueue([old, parent]);
        store.Pages.Enqueue([]);
        store.Evidence[parent.MessageId] = Evidence(parent.MessageId, registration: [CaseA]);
        store.Evidence[reply.MessageId] = Evidence(reply.MessageId, quoted: [CaseA]);
        var cursor = new WhatsAppAssociationSweepCursor();

        var firstTick = await new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(Now))
            .ExecuteAsync(2, CancellationToken.None);

        Assert.Equal(new WhatsAppAssociationSummary(3, 2), firstTick);
        Assert.Equal([parent.MessageId, reply.MessageId, old.MessageId], store.ReadOrder);
        Assert.Equal([parent.MessageId, reply.MessageId], store.Linked);
        Assert.Equal(parent, cursor.After);
        Assert.Equal(Now, cursor.LastRunUtc);

        var secondTick = await new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(Now.AddMinutes(1)))
            .ExecuteAsync(2, CancellationToken.None);

        Assert.Equal(new WhatsAppAssociationSummary(0, 0), secondTick);
        Assert.Equal(TimeSpan.FromMinutes(3), WhatsAppCaseAssociationPolicy.RecentWindowOverlap);
        Assert.Equal([null, Now - WhatsAppCaseAssociationPolicy.RecentWindowOverlap], store.Sinces);
        Assert.Equal(Now.AddMinutes(1), cursor.LastRunUtc);
        Assert.Null(cursor.After);
    }

    [Fact]
    public async Task OnlyStaffWhoDoCaseworkLinkAndUnlinkAndTheRequestIsChecked()
    {
        var store = new RecordingStore();
        var link = new LinkWhatsAppMessagesToCase(store, new FixedTimeProvider(Now));
        var unlink = new UnlinkWhatsAppMessageFromCase(store, new FixedTimeProvider(Now));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var principal = ActionActor.Principal(Guid.NewGuid());

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => link.ExecuteAsync(Request(principal, [MessageId], "k"), CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => unlink.ExecuteAsync(new(principal, CaseA, MessageId, null, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => link.ExecuteAsync(Request(staff, [], "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => link.ExecuteAsync(Request(staff, [Guid.Empty], "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => link.ExecuteAsync(Request(staff, [MessageId], new string('k', 61)), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => link.ExecuteAsync(
                Request(staff, [.. Enumerable.Range(0, LinkWhatsAppMessagesToCase.MaximumMessages + 1).Select(_ => Guid.NewGuid())], "k"),
                CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => unlink.ExecuteAsync(new(staff, CaseA, Guid.Empty, null, "k"), CancellationToken.None));
        Assert.Null(store.ManualLink);

        await link.ExecuteAsync(Request(staff, [MessageId, MessageId], " key ", "  asked by phone "), CancellationToken.None);
        Assert.Equal(MessageId, Assert.Single(store.ManualLink!.MessageIds));
        Assert.Equal("key", store.ManualLink.OperationKey);
        Assert.Equal("asked by phone", store.ManualLink.Reason);
        await unlink.ExecuteAsync(new(staff, CaseA, MessageId, "  ", " key-2 "), CancellationToken.None);
        Assert.Equal("key-2", store.ManualUnlink!.OperationKey);
        Assert.Null(store.ManualUnlink.Reason);
    }

    private static WhatsAppAssociationEvidence Evidence(
        Guid? messageId = null,
        Guid[]? quoted = null,
        Guid[]? sibling = null,
        Guid[]? reference = null,
        Guid[]? registration = null) =>
        new(messageId ?? MessageId, quoted ?? None, sibling ?? None, reference ?? None, registration ?? None);

    private static WhatsAppManualCaseLink Request(
        ActionActor actor, IReadOnlyList<Guid> messages, string key, string? reason = null) =>
        new(actor, CaseA, messages, reason, key);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingStore : IWhatsAppCaseAssociationStore
    {
        public Queue<IReadOnlyList<WhatsAppAssociationPosition>> RecentPages { get; } = new();
        public Queue<IReadOnlyList<WhatsAppAssociationPosition>> Pages { get; } = new();
        public List<DateTimeOffset?> Sinces { get; } = [];
        public List<WhatsAppAssociationPosition?> Afters { get; } = [];
        public List<Guid> ReadOrder { get; } = [];
        public Dictionary<Guid, WhatsAppAssociationEvidence> Evidence { get; } = new();
        public List<Guid> Linked { get; } = [];
        public WhatsAppManualCaseLink? ManualLink { get; private set; }
        public WhatsAppManualCaseUnlink? ManualUnlink { get; private set; }

        public Task<IReadOnlyList<WhatsAppAssociationPosition>> ListRetainedSinceAsync(
            DateTimeOffset? sinceUtc, int maximum, CancellationToken cancellationToken)
        {
            Sinces.Add(sinceUtc);
            return Task.FromResult<IReadOnlyList<WhatsAppAssociationPosition>>(
                RecentPages.Count > 0 ? RecentPages.Dequeue() : []);
        }

        public Task<IReadOnlyList<WhatsAppAssociationPosition>> ListUnlinkedAsync(
            WhatsAppAssociationPosition? after, int maximum, CancellationToken cancellationToken) =>
            Task.FromResult(Next(after));

        private IReadOnlyList<WhatsAppAssociationPosition> Next(WhatsAppAssociationPosition? after)
        {
            Afters.Add(after);
            return Pages.Dequeue();
        }

        public Task<WhatsAppAssociationEvidence?> ReadEvidenceAsync(Guid messageId, CancellationToken cancellationToken)
        {
            ReadOrder.Add(messageId);
            return Task.FromResult(Evidence.TryGetValue(messageId, out var evidence) ? evidence : null);
        }

        public Task<bool> LinkAutomaticallyAsync(
            Guid messageId, WhatsAppAssociationTarget target, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Linked.Add(messageId);
            return Task.FromResult(true);
        }

        public Task<WhatsAppLinkMessagesResult> LinkAsync(
            WhatsAppManualCaseLink request, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            ManualLink = request;
            return Task.FromResult(new WhatsAppLinkMessagesResult(request.MessageIds.Count, 0));
        }

        public Task<WhatsAppUnlinkResult> UnlinkAsync(
            WhatsAppManualCaseUnlink request, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            ManualUnlink = request;
            return Task.FromResult(new WhatsAppUnlinkResult(false));
        }
    }
}
