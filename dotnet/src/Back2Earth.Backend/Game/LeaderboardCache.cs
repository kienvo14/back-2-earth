using System.Diagnostics;
using System.Text.Json;
using StackExchange.Redis;
using static Back2Earth.Backend.FallbackLog;

namespace Back2Earth.Backend.Game;

/// <summary>
/// Caches the top of the leaderboard, the most frequent request (the menu and win
/// screen poll it), so it no longer runs the window query over every winning run
/// each time. Anything that can change the board (a win, a claimed run, a deleted
/// account) calls <see cref="InvalidateAsync"/>, so a new best time shows at once;
/// the short TTL only bounds staleness from writers that don't (the Python server).
/// </summary>
public interface ILeaderboardCache
{
    /// <summary>Most entries anyone can ask for (GET /leaderboard?limit is clamped to 1..20).</summary>
    const int Top = 20;

    /// <summary>The top <see cref="Top"/> entries, from the cache or from <paramref name="load"/>.</summary>
    Task<IReadOnlyList<BestTime>> GetAsync(Func<Task<IReadOnlyList<BestTime>>> load);

    Task InvalidateAsync();
}

/// <summary>
/// In this process. Concurrent misses share one load (no stampede on the database
/// when the entry expires), and a load that started before an invalidation is
/// never cached.
/// </summary>
public sealed class LocalLeaderboardCache(TimeSpan ttl, Func<long>? ticks = null) : ILeaderboardCache
{
    private readonly object _gate = new();
    private readonly Func<long> _ticks = ticks ?? Stopwatch.GetTimestamp;
    private readonly long _ttlTicks = (long)(ttl.TotalSeconds * Stopwatch.Frequency);
    private Task<IReadOnlyList<BestTime>>? _entry;
    private long _version; // bumped by every new load and every invalidation
    private long _loadedAt;

    public Task<IReadOnlyList<BestTime>> GetAsync(Func<Task<IReadOnlyList<BestTime>>> load)
    {
        lock (_gate)
        {
            // An in-flight load is shared; a finished one is reused until it expires.
            if (_entry is { } entry && (!entry.IsCompleted || (entry.IsCompletedSuccessfully && _ticks() - _loadedAt < _ttlTicks)))
                return entry;
            var task = LoadAsync(load, ++_version);
            _entry = task;
            return task;
        }
    }

    private async Task<IReadOnlyList<BestTime>> LoadAsync(Func<Task<IReadOnlyList<BestTime>>> load, long version)
    {
        await Task.Yield(); // run outside the lock
        try
        {
            var rows = await load();
            lock (_gate)
                if (_version == version) _loadedAt = _ticks();
            return rows;
        }
        catch
        {
            lock (_gate)
                if (_version == version) _entry = null; // don't keep a failure; the next request retries
            throw;
        }
    }

    public Task InvalidateAsync()
    {
        lock (_gate)
        {
            _entry = null;
            _version++;
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// Shared by every backend instance, so a win on one instance clears the board for
/// all of them. A generation counter stops a slow load that began before an
/// invalidation from writing the old board back. (A rare race across instances can
/// still keep an old board, but only until the TTL ends.) If Redis is down, this
/// process's own cache takes over.
/// </summary>
public sealed class RedisLeaderboardCache : ILeaderboardCache
{
    // Store the board only if nobody invalidated it since we read the generation.
    private const string SetIfCurrentScript = """
        if (redis.call('GET', KEYS[2]) or '0') == ARGV[2] then
          redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[3])
        end
        return 1
        """;

    // Bump the generation and drop the board together.
    private const string InvalidateScript = """
        redis.call('INCR', KEYS[2])
        redis.call('DEL', KEYS[1])
        return 1
        """;

    private readonly IDatabase _db;
    private readonly RedisKey _board;
    private readonly RedisKey _generation;
    private readonly TimeSpan _ttl;
    private readonly LocalLeaderboardCache _local;
    private readonly LocalLeaderboardCache _singleFlight = new(TimeSpan.Zero);
    private readonly FallbackLog _fallback;

    public RedisLeaderboardCache(SharedState shared, TimeSpan ttl, ILogger<RedisLeaderboardCache> log)
    {
        _db = shared.Redis?.GetDatabase() ?? throw new ArgumentException("Redis is not configured", nameof(shared));
        _board = $"{shared.Prefix}board:top";
        _generation = $"{shared.Prefix}board:gen";
        _ttl = ttl;
        _local = new LocalLeaderboardCache(ttl);
        _fallback = new FallbackLog(log);
    }

    public async Task<IReadOnlyList<BestTime>> GetAsync(Func<Task<IReadOnlyList<BestTime>>> load)
    {
        RedisValue[] cached;
        try
        {
            cached = await _db.StringGetAsync(new RedisKey[] { _board, _generation });
        }
        catch (Exception ex) when (IsRedisDown(ex))
        {
            _fallback.Warn("the leaderboard cache", ex);
            return await _local.GetAsync(load);
        }
        if (!cached[0].IsNull && Deserialize(cached[0]) is { } hit)
            return hit;

        // A miss: one load per process at a time, then share the result.
        var generation = cached[1].IsNull ? "0" : cached[1].ToString();
        var rows = await _singleFlight.GetAsync(load);
        try
        {
            await _db.ScriptEvaluateAsync(SetIfCurrentScript, [_board, _generation],
                [JsonSerializer.Serialize(rows), generation, (long)_ttl.TotalMilliseconds]);
        }
        catch (Exception ex) when (IsRedisDown(ex))
        {
            _fallback.Warn("the leaderboard cache", ex);
        }
        return rows;
    }

    public async Task InvalidateAsync()
    {
        await _local.InvalidateAsync();
        await _singleFlight.InvalidateAsync();
        try
        {
            await _db.ScriptEvaluateAsync(InvalidateScript, [_board, _generation]);
        }
        catch (Exception ex) when (IsRedisDown(ex))
        {
            // The entry expires on its own within the TTL.
            _fallback.Warn("the leaderboard cache", ex);
        }
    }

    private static List<BestTime>? Deserialize(RedisValue value)
    {
        try
        {
            return JsonSerializer.Deserialize<List<BestTime>>(value.ToString());
        }
        catch (JsonException)
        {
            return null; // written by an incompatible version: treat as a miss
        }
    }
}
