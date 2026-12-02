using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>Who may mark WhatsApp chatter as needing no Case, and what is asked of the store.</summary>
public sealed class MarkWhatsAppMessagesNoCaseTests
{
    private static readonly Guid First = new("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Second = new("00000000-0000-0000-0000-0000000000a2");
    private static readonly DateTimeOffset Now = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task StaffAndAutomationMarkAndAnyoneElseIsRefused()
    {
        var store = new RecordingStore();
        var mark = new MarkWhatsAppMessagesNoCase(store, new FixedTime(Now));

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => mark.ExecuteAsync(
            Request(ActionActor.Principal(Guid.NewGuid()), [First]), CancellationToken.None));
        Assert.Null(store.Request);

        await mark.ExecuteAsync(Request(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), [First]), CancellationToken.None);
        Assert.NotNull(store.Request);
        store.Request = null;
        await mark.ExecuteAsync(Request(ActionActor.Automation("grant-1"), [First]), CancellationToken.None);
        Assert.NotNull(store.Request);
    }

    [Fact]
    public async Task TheRequestIsCheckedAndTidiedBeforeTheStoreSeesIt()
    {
        var store = new RecordingStore();
        var mark = new MarkWhatsAppMessagesNoCase(store, new FixedTime(Now));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await mark.ExecuteAsync(
            new(staff, [First, Second, First], WhatsAppTriageDecision.PrePegasusCase, "  Old job.  ", "  key-1  "),
            CancellationToken.None);

        Assert.Equal([First, Second], store.Request!.MessageIds);
        Assert.Equal("Old job.", store.Request.Reason);
        Assert.Equal("key-1", store.Request.OperationKey);
        Assert.Equal(Now, store.At);

        await mark.ExecuteAsync(
            new(staff, [First], WhatsAppTriageDecision.NoCaseNeeded, new string('r', 3000), "key-2"),
            CancellationToken.None);
        Assert.Equal(1000, store.Request.Reason!.Length);

        foreach (var bad in new[]
        {
            Request(staff, []),
            Request(staff, [Guid.Empty]),
            Request(staff, [.. Enumerable.Range(0, 101).Select(_ => Guid.NewGuid())]),
            Request(staff, [First]) with { OperationKey = " " },
            Request(staff, [First]) with { OperationKey = new string('k', 101) },
            Request(staff, [First]) with { Decision = (WhatsAppTriageDecision)9 }
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => mark.ExecuteAsync(bad, CancellationToken.None));
        }
    }

    private static WhatsAppMarkNoCase Request(ActionActor actor, IReadOnlyList<Guid> ids) =>
        new(actor, ids, WhatsAppTriageDecision.NoCaseNeeded, null, "key");

    private sealed class RecordingStore : IWhatsAppTriageStore
    {
        public WhatsAppMarkNoCase? Request { get; set; }
        public DateTimeOffset? At { get; private set; }

        public Task<IReadOnlyList<WhatsAppMarkedMessage>> MarkAsync(
            WhatsAppMarkNoCase request, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Request = request;
            At = nowUtc;
            return Task.FromResult<IReadOnlyList<WhatsAppMarkedMessage>>(
                [.. request.MessageIds.Select(id => new WhatsAppMarkedMessage(id, WhatsAppMarkOutcome.Marked))]);
        }
    }

    private sealed class FixedTime(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
