using Pegasus.Core.Intake;

namespace Pegasus.IntegrationTests.Support;

/// <summary>The store's clock held at one instant.</summary>
internal sealed class FixedStoreClock(DateTimeOffset now) : IIntakeStoreClock
{
    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken cancellationToken) => Task.FromResult(now);
}

/// <summary>
/// The store's clock read from a process clock: a test host that freezes
/// <see cref="TimeProvider"/> keeps its escape windows on the same frozen
/// time instead of the database server's.
/// </summary>
internal sealed class TimeProviderStoreClock(TimeProvider time) : IIntakeStoreClock
{
    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken cancellationToken) =>
        Task.FromResult(time.GetUtcNow());
}
