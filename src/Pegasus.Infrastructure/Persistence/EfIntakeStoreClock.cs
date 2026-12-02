using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The database server's UTC clock, the one the intake escape window is
/// judged on: an image group is read with the same clock in its own statement
/// (<c>SYSUTCDATETIME()</c>), and the replay, thread re-decision and photo
/// capture settle read it here before they list by window start.
/// </summary>
internal sealed class EfIntakeStoreClock(
    IDbContextFactory<PegasusDbContext> contextFactory) : IIntakeStoreClock
{
    public async Task<DateTimeOffset> GetUtcNowAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var serverUtc = await context.Database
            .SqlQuery<DateTime>($"SELECT SYSUTCDATETIME() AS [Value]")
            .SingleAsync(cancellationToken);
        return new DateTimeOffset(DateTime.SpecifyKind(serverUtc, DateTimeKind.Utc));
    }
}
