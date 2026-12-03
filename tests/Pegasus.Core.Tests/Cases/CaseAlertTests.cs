using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Tests.Cases;

public sealed class CaseAlertTests
{
    [Fact]
    public async Task RaisingTrimsTheWordsAndNamesTheMemberOfStaff()
    {
        var staffId = Guid.NewGuid();
        var store = new RecordingStore();

        await new RaiseCaseAlert(store, TimeProvider.System).ExecuteAsync(
            new(Guid.NewGuid(), ActionActor.Staff(staffId, [StaffRole.User]), "key", "  Hold the figures.  "),
            CancellationToken.None);

        Assert.Equal("Hold the figures.", store.RaisedText);
        Assert.Equal(staffId, store.StaffId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public async Task WordsAreRequiredAndBounded(int length)
    {
        var store = new RecordingStore();

        await Assert.ThrowsAsync<ArgumentException>(() => new RaiseCaseAlert(store, TimeProvider.System).ExecuteAsync(
            new(Guid.NewGuid(), ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), "key", new string('a', length)),
            CancellationToken.None));

        Assert.Null(store.RaisedText);
    }

    private sealed class RecordingStore : ICaseAlertStore
    {
        public string? RaisedText { get; private set; }

        public Guid StaffId { get; private set; }

        public Task RaiseAsync(
            RaiseCaseAlertRequest request, Guid staffId, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken)
        {
            RaisedText = request.Text;
            StaffId = staffId;
            return Task.CompletedTask;
        }

        public Task AcknowledgeAsync(
            CaseAlertRequest request, Guid staffId, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CancelAsync(
            CaseAlertRequest request, Guid staffId, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseAlertList> ListAsync(Guid caseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
