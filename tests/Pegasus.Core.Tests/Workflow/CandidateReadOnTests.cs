using Pegasus.Infrastructure.Persistence;

namespace Pegasus.Core.Tests.Workflow;

/// <summary>
/// A Worker run over Cases that may fail under their lock reads on from where
/// the last run stopped and round to the start, so a Case that keeps failing
/// never keeps the ones after it waiting.
/// </summary>
public sealed class CandidateReadOnTests
{
    private const int Pages = 2;
    private const int Limit = 2;

    // Ten candidates in a fixed order; only the last can move.
    private static readonly Guid[] Candidates =
        [.. Enumerable.Range(1, 10).Select(number => new Guid($"00000000-0000-0000-0000-{number:D12}"))];

    private static Task<IReadOnlyList<Guid>> Read(Guid? after, Guid? until, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>(
        [
            .. Candidates
                .Where(id => (after is null || id.CompareTo(after.Value) > 0)
                    && (until is null || id.CompareTo(until.Value) <= 0))
                .Take(Limit)
        ]);

    [Fact]
    public async Task AFailingCandidateNeverKeepsALaterOneWaitingForEver()
    {
        var movable = Candidates[^1];
        var visited = new List<Guid>();
        Task<bool> Move(Guid id, CancellationToken cancellationToken)
        {
            visited.Add(id);
            return Task.FromResult(id == movable);
        }

        Guid? cursor = null;
        var moved = 0;
        // The first run starts at the beginning, as the standard's does; each
        // later one reads on from where the last stopped.
        for (var run = 0; run < 3 && moved == 0; run++)
        {
            (moved, cursor) = await CaseReviewGate.ReadOnAsync(
                Read, Move, run == 0 ? null : cursor, Pages, Limit, CancellationToken.None);
        }

        Assert.Equal(1, moved);
        Assert.Equal(Candidates, visited.Distinct());
    }

    [Fact]
    public async Task ARunFromTheMiddleWrapsRoundAsFarAsWhereItBegan()
    {
        var visited = new List<Guid>();
        Task<bool> Move(Guid id, CancellationToken cancellationToken)
        {
            visited.Add(id);
            return Task.FromResult(false);
        }

        var (_, stopped) = await CaseReviewGate.ReadOnAsync(
            Read, Move, Candidates[7], pages: 4, Limit, CancellationToken.None);

        // 9 and 10, then the end, then round from 1 for the two pages left.
        Guid[] expected = [Candidates[8], Candidates[9], .. Candidates[..4]];
        Assert.Equal(expected, visited);
        Assert.Equal(Candidates[3], stopped);
    }

    [Fact]
    public async Task AFromTheStartRunThatReadsEverythingEndsWithNoCursor()
    {
        var (_, stopped) = await CaseReviewGate.ReadOnAsync(
            Read, (_, _) => Task.FromResult(false), start: null, pages: 10, Limit, CancellationToken.None);

        Assert.Null(stopped);
    }
}
