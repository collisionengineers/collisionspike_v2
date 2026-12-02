using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// What one backfill pass found and did, by count.
/// </summary>
/// <param name="MissingBefore">Non-Triage Cases with no index row when the pass began.</param>
/// <param name="Inserted">Rows the pass added.</param>
/// <param name="MissingAfter">Non-Triage Cases with no index row when it ended: Cases with no Principal code recorded, which have no row to give, and any a concurrent write or a failure left.</param>
internal sealed record CaseMatchIndexBackfillResult(int MissingBefore, int Inserted, int MissingAfter);

/// <summary>
/// The Worker's pass that gives every non-Triage Case an index row. A Case
/// gets its row when a writer next saves it, so a Case written before its
/// Principal's matching rules existed, and never edited since, has none, and
/// the existing-Case refusal, the registration match and the claim-token
/// lookup cannot see it. The pass derives the missing rows from each Case's
/// current case data through the same projector the writers use, so a row it
/// adds is the one the next save would have made.
/// </summary>
/// <remarks>
/// It only adds: a Case that has a row is never read, so a row a writer made
/// is never overwritten, and running it again changes nothing. It works in
/// keyed batches, so a large directory never loads whole. A batch another
/// writer raced is retried one Case at a time and a Case that still cannot be
/// written is logged and skipped. It runs at every Worker start and logs the
/// missing count before and after.
/// </remarks>
internal sealed partial class CaseMatchIndexBackfill(
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    ILogger<CaseMatchIndexBackfill> logger) : BackgroundService
{
    internal const int BatchSize = 200;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Every hosted service finishes starting before this runs.
        await Task.Yield();
        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            {
                await started.Task.WaitAsync(stoppingToken);
            }

            var result = await RunAsync(stoppingToken);
            LogPassCompleted(logger, result.MissingBefore, result.Inserted, result.MissingAfter);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping; the next start runs the pass again.
        }
        catch (Exception exception)
        {
            LogPassFailed(logger, exception);
        }
    }

    internal async Task<CaseMatchIndexBackfillResult> RunAsync(CancellationToken cancellationToken)
    {
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var policies = services.GetRequiredService<IEnumerable<IPrincipalCaseMatchPolicy>>().ToArray();
        int missingBefore;
        await using (var context = await contextFactory.CreateDbContextAsync(cancellationToken))
        {
            missingBefore = await Missing(context).CountAsync(cancellationToken);
        }

        // A Case that cannot get a row (no Principal code recorded) stays
        // missing, so it is set aside rather than read again.
        var inserted = 0;
        var setAside = new HashSet<Guid>();
        while (true)
        {
            Guid[] batch;
            await using (var context = await contextFactory.CreateDbContextAsync(cancellationToken))
            {
                var aside = setAside.ToArray();
                batch = await Missing(context)
                    .Where(item => !aside.Contains(item.Id))
                    .Select(item => item.Id)
                    .Take(BatchSize)
                    .ToArrayAsync(cancellationToken);
            }

            if (batch.Length == 0)
            {
                break;
            }

            var written = await WriteAsync(contextFactory, policies, batch, cancellationToken);
            inserted += written.Count;
            setAside.UnionWith(batch.Except(written));
        }

        int missingAfter;
        await using (var context = await contextFactory.CreateDbContextAsync(cancellationToken))
        {
            missingAfter = await Missing(context).CountAsync(cancellationToken);
        }

        return new(missingBefore, inserted, missingAfter);
    }

    // A Triage Case is never an intake match target, so it has no row to miss.
    private static IQueryable<CaseEntity> Missing(PegasusDbContext context) =>
        context.Cases.AsNoTracking().Where(item =>
            item.Type != CaseTypeCodes.Triage
            && !context.CaseMatchIndex.Any(row => row.CaseId == item.Id));

    private async Task<IReadOnlyCollection<Guid>> WriteAsync(
        IDbContextFactory<PegasusDbContext> contextFactory,
        IReadOnlyList<IPrincipalCaseMatchPolicy> policies,
        Guid[] caseIds,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            var added = await StageAsync(context, policies, caseIds, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return added;
        }
        catch (DbUpdateException)
        {
            // A writer indexed one of these Cases since it was read; the rest
            // are written one at a time and that one is left as the writer made it.
        }

        var written = new List<Guid>();
        foreach (var caseId in caseIds)
        {
            try
            {
                await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
                var added = await StageAsync(context, policies, [caseId], cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
                written.AddRange(added);
            }
            catch (DbUpdateException exception)
            {
                LogCaseSkipped(logger, caseId, exception);
            }
        }

        return written;
    }

    private async Task<IReadOnlyList<Guid>> StageAsync(
        PegasusDbContext context,
        IReadOnlyList<IPrincipalCaseMatchPolicy> policies,
        Guid[] caseIds,
        CancellationToken cancellationToken)
    {
        // Tracked, so a row's Case navigation names the Case it already is.
        var cases = await context.Cases
            .Where(item => caseIds.Contains(item.Id) && item.Type != CaseTypeCodes.Triage)
            .ToListAsync(cancellationToken);
        // A Case's index is derived from its primary work's data, whose id is the Case's.
        var fields = (await context.CaseDataFields.AsNoTracking()
                .Where(item => caseIds.Contains(item.WorkId))
                .ToListAsync(cancellationToken))
            .ToLookup(item => item.WorkId);
        var now = timeProvider.GetUtcNow();
        var added = new List<Guid>();
        foreach (var item in cases)
        {
            var projected = CaseMatchIndexProjector.Project(item, [.. fields[item.Id]], policies, now);
            if (projected is null)
            {
                continue;
            }

            CaseMatchIndexProjector.Apply(context, existing: null, projected);
            added.Add(item.Id);
        }

        return added;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The case-match index backfill found {MissingBefore} Cases without a row, added {Inserted} and left {MissingAfter} without one.")]
    private static partial void LogPassCompleted(ILogger logger, int missingBefore, int inserted, int missingAfter);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The case-match index backfill could not write the row for Case {CaseId}; it is tried again at the next start.")]
    private static partial void LogCaseSkipped(ILogger logger, Guid caseId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The case-match index backfill could not run; it runs again at the next start.")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
