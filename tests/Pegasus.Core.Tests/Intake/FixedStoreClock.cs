using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>The store's clock held at one instant, for the sweeps that judge the escape window on it.</summary>
internal sealed class FixedStoreClock(DateTimeOffset now) : IIntakeStoreClock
{
    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken cancellationToken) => Task.FromResult(now);
}
