using System.Diagnostics;
using Back2Earth.Backend.Game;

namespace Back2Earth.Backend.Tests;

public class LeaderboardCacheTests
{
    private static readonly IReadOnlyList<BestTime> Board = [new BestTime(1, "GuestBEEF", 90.5)];

    [Fact]
    public async Task ServesFromCacheUntilItExpires()
    {
        long now = 0;
        var cache = new LocalLeaderboardCache(TimeSpan.FromSeconds(2), () => now);
        var loads = 0;
        Task<IReadOnlyList<BestTime>> Load() { loads++; return Task.FromResult(Board); }

        await cache.GetAsync(Load);
        await cache.GetAsync(Load);
        Assert.Equal(1, loads);
        now += 3 * Stopwatch.Frequency;
        await cache.GetAsync(Load);
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task ConcurrentMissesShareOneQuery()
    {
        var cache = new LocalLeaderboardCache(TimeSpan.Zero); // what GameService uses when given no cache
        var gate = new TaskCompletionSource<IReadOnlyList<BestTime>>();
        var loads = 0;
        var readers = Enumerable.Range(0, 50).Select(_ => cache.GetAsync(() => { Interlocked.Increment(ref loads); return gate.Task; })).ToList();
        gate.SetResult(Board);
        await Task.WhenAll(readers);
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task ALoadThatStartedBeforeInvalidationIsNotKept()
    {
        var cache = new LocalLeaderboardCache(TimeSpan.FromMinutes(1));
        var slow = new TaskCompletionSource<IReadOnlyList<BestTime>>();
        var stale = cache.GetAsync(() => slow.Task);
        await cache.InvalidateAsync();
        slow.SetResult([new BestTime(1, "Old", 100)]);
        await stale;

        IReadOnlyList<BestTime> fresh = [new BestTime(1, "New", 50)];
        Assert.Equal(fresh, await cache.GetAsync(() => Task.FromResult(fresh)));
    }

    [Fact]
    public async Task AFailedLoadIsRetried()
    {
        var cache = new LocalLeaderboardCache(TimeSpan.FromMinutes(1));
        await Assert.ThrowsAsync<GameDbException>(() => cache.GetAsync(() => throw new GameDbException("down")));
        Assert.Equal(Board, await cache.GetAsync(() => Task.FromResult(Board)));
    }

    [Fact]
    public async Task AWinShowsOnTheCachedBoardAtOnce()
    {
        var store = new InMemoryGameStore();
        var svc = new GameService(store, board: new LocalLeaderboardCache(TimeSpan.FromMinutes(1)));
        Assert.Empty((await svc.LeaderboardAsync(10, "")).Body["entries"]!.AsArray()); // cached empty board

        var rt = (string)(await svc.StartRunAsync(Fixtures.Obj("""{"guest_id": "beef0001"}"""), "")).Body["run_token"]!;
        store.Clock += 90;
        Assert.Equal(200, (await svc.EndRunAsync(GameServiceTests.EndBody(rt))).Status);
        var entries = (await svc.LeaderboardAsync(10, "")).Body["entries"]!.AsArray();
        Assert.Equal("GuestBEEF", (string)entries.Single()!["player"]!);
    }

    [Fact]
    public async Task LimitIsAppliedToTheCachedTop20()
    {
        var store = new InMemoryGameStore();
        var svc = new GameService(store, board: new LocalLeaderboardCache(TimeSpan.FromMinutes(1)));
        for (var i = 0; i < 3; i++)
        {
            var rt = (string)(await svc.StartRunAsync(Fixtures.Obj($$"""{"guest_id": "beef000{{i}}"}"""), "")).Body["run_token"]!;
            store.Clock += 60 + i;
            await svc.EndRunAsync(GameServiceTests.EndBody(rt));
        }
        Assert.Equal(3, (await svc.LeaderboardAsync(10, "")).Body["entries"]!.AsArray().Count);
        Assert.Single((await svc.LeaderboardAsync(1, "")).Body["entries"]!.AsArray());
    }
}
