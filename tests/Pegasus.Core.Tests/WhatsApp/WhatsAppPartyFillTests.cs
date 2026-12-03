using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>When a chat's contact fills a Case's empty party, and how the sweep walks the Cases.</summary>
public sealed class WhatsAppPartyFillTests
{
    private static readonly DateTimeOffset Now = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly Guid CaseA = new("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid CaseB = new("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid Garage = new("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid OtherGarage = new("00000000-0000-0000-0000-0000000000c2");
    private static readonly Guid Insurer = new("00000000-0000-0000-0000-0000000000d1");

    [Fact]
    public void OneContactOfATypeFillsThatPartyAndNoOtherDoes()
    {
        var fills = WhatsAppPartyFillPolicy.Decide(new(CaseA, [Insurer], [Garage, Garage]));

        Assert.Equal(
            new WhatsAppPartyFill[]
            {
                new(CaseA, WhatsAppPartyRole.ClaimSource, Insurer),
                new(CaseA, WhatsAppPartyRole.Repairer, Garage)
            },
            fills.ToArray());
    }

    [Fact]
    public void TwoDifferentContactsOfATypeLeaveThatPartyForStaff()
    {
        var fills = WhatsAppPartyFillPolicy.Decide(new(CaseA, [], [Garage, OtherGarage]));

        Assert.Empty(fills);
    }

    [Fact]
    public void NoEvidenceFillsNothing()
    {
        Assert.Empty(WhatsAppPartyFillPolicy.Decide(new(CaseA, [], [])));
    }

    [Fact]
    public async Task TheSweepFillsWhatThePolicyDecidesAndResumesWhereItStopped()
    {
        var store = new RecordingStore();
        store.Pages.Enqueue([CaseA, CaseB]);
        store.Pages.Enqueue([CaseB]);
        store.Evidence[CaseA] = new(CaseA, [Insurer], []);
        store.Evidence[CaseB] = new(CaseB, [], [Garage, OtherGarage]);
        var cursor = new WhatsAppPartyFillCursor();
        var sweep = new FillCasePartiesFromWhatsApp(store, cursor, new FixedTimeProvider(Now));

        var first = await sweep.ExecuteAsync(2, CancellationToken.None);
        var cursorAfterFirst = cursor.After;
        var second = await sweep.ExecuteAsync(2, CancellationToken.None);

        Assert.Equal(new WhatsAppPartyFillSummary(2, 1), first);
        Assert.Equal(CaseB, cursorAfterFirst);
        Assert.Equal(new WhatsAppPartyFillSummary(1, 0), second);
        Assert.Null(cursor.After);
        Assert.Equal(new Guid?[] { null, CaseB }, store.Afters.ToArray());
        var filled = Assert.Single(store.Filled);
        Assert.Equal(new WhatsAppPartyFill(CaseA, WhatsAppPartyRole.ClaimSource, Insurer), filled.Fill);
        Assert.Equal(Now, filled.At);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingStore : IWhatsAppPartyFillStore
    {
        public Queue<IReadOnlyList<Guid>> Pages { get; } = new();
        public List<Guid?> Afters { get; } = [];
        public Dictionary<Guid, WhatsAppPartyEvidence> Evidence { get; } = new();
        public List<(WhatsAppPartyFill Fill, DateTimeOffset At)> Filled { get; } = [];

        public Task<IReadOnlyList<Guid>> ListCasesAsync(
            Guid? afterCaseId, int maximum, CancellationToken cancellationToken)
        {
            Afters.Add(afterCaseId);
            return Task.FromResult(Pages.Dequeue());
        }

        public Task<WhatsAppPartyEvidence?> ReadEvidenceAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult(Evidence.TryGetValue(caseId, out var evidence) ? evidence : null);

        public Task<bool> FillAsync(WhatsAppPartyFill fill, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Filled.Add((fill, nowUtc));
            return Task.FromResult(true);
        }
    }
}
