using System.Globalization;
using StackExchange.Redis;
using static Back2Earth.Backend.FallbackLog;

namespace Back2Earth.Backend;

/// <summary>
/// The optional Redis connection (REDIS_URL). With it, rate limits, daily spend caps
/// and voice lines are shared by every backend instance behind the load balancer;
/// without it, each process keeps its own. Losing Redis never takes the game down:
/// each call falls back to the process's in-memory state and logs a warning.
/// </summary>
public sealed class SharedState(IConnectionMultiplexer? redis, string prefix) : IDisposable
{
    public IConnectionMultiplexer? Redis { get; } = redis;
    public string Prefix { get; } = prefix;

    /// <summary>"local" (no Redis), "redis", or "redis-down" (configured but unreachable: falling back).</summary>
    public string Mode => Redis is null ? "local" : Redis.IsConnected ? "redis" : "redis-down";

    public static SharedState Connect(BackendOptions options)
    {
        if (options.RedisUrl.Length == 0)
            return new SharedState(null, options.RedisPrefix);
        // abortConnect=false: start even if Redis is down; the client keeps retrying in the background.
        return new SharedState(ConnectionMultiplexer.Connect(ToConfiguration(options.RedisUrl)), options.RedisPrefix);
    }

    /// <summary>redis://[user:pass@]host[:port][/db], rediss:// for TLS, or StackExchange.Redis's own "host:port,password=..." form.</summary>
    public static ConfigurationOptions ToConfiguration(string url)
    {
        ConfigurationOptions config;
        if (url.StartsWith("redis://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(url);
            config = new ConfigurationOptions { Ssl = uri.Scheme.Equals("rediss", StringComparison.OrdinalIgnoreCase) };
            config.EndPoints.Add(uri.Host, uri.Port > 0 ? uri.Port : 6379);
            if (uri.UserInfo.Length > 0)
            {
                var colon = uri.UserInfo.IndexOf(':');
                var user = Uri.UnescapeDataString(colon < 0 ? "" : uri.UserInfo[..colon]);
                config.Password = Uri.UnescapeDataString(colon < 0 ? uri.UserInfo : uri.UserInfo[(colon + 1)..]);
                if (user.Length > 0) config.User = user;
            }
            if (int.TryParse(uri.AbsolutePath.Trim('/'), NumberStyles.None, CultureInfo.InvariantCulture, out var db))
                config.DefaultDatabase = db;
        }
        else
        {
            config = ConfigurationOptions.Parse(url);
        }
        config.AbortOnConnectFail = false;
        config.ConnectTimeout = 2000;
        config.SyncTimeout = config.AsyncTimeout = 1000; // a slow Redis must not stall the game: fall back instead
        // While disconnected, fail at once (and fall back) instead of queueing commands until they time out.
        config.BacklogPolicy = BacklogPolicy.FailFast;
        config.ClientName = "back2earth";
        return config;
    }

    public void Dispose() => Redis?.Dispose();
}

/// <summary>Logs "Redis is down" at most every 30 s, however many requests fall back.</summary>
internal sealed class FallbackLog(ILogger log)
{
    /// <summary>
    /// Connection failures and timeouts. RedisTimeoutException derives from
    /// TimeoutException, not RedisException, so both are listed.
    /// </summary>
    public static bool IsRedisDown(Exception ex) => ex is RedisException or RedisTimeoutException;

    private long _lastTicks;

    public void Warn(string what, Exception ex)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastTicks);
        if (now - last < 30_000 || Interlocked.CompareExchange(ref _lastTicks, now, last) != last)
            return;
        log.LogWarning("Redis unavailable for {What}; using this process's own state: {Error}", what, ex.Message);
    }
}

/// <summary>Rate limits and daily caps shared by all backend instances.</summary>
public sealed class RedisLimits : ILimits
{
    // Token bucket with the Python server's semantics, made atomic. The clock is
    // Redis's own TIME, so instances with drifting clocks still agree. Returns the
    // wait as a string because Lua numbers come back from Redis as integers.
    private const string BucketScript = """
        local burst = tonumber(ARGV[1])
        local per = tonumber(ARGV[2])
        local t = redis.call('TIME')
        local now = tonumber(t[1]) + tonumber(t[2]) / 1000000
        local state = redis.call('HMGET', KEYS[1], 'tokens', 'last')
        local tokens = tonumber(state[1]) or burst
        local last = tonumber(state[2]) or now
        tokens = math.min(burst, tokens + math.max(0, now - last) / per)
        local wait = 0
        if tokens < 1 then
          wait = (1 - tokens) * per
        else
          tokens = tokens - 1
        end
        redis.call('HSET', KEYS[1], 'tokens', tostring(tokens), 'last', tostring(now))
        redis.call('EXPIRE', KEYS[1], math.ceil(burst * per) + 60)
        return tostring(wait)
        """;

    // Spend `amount` from today's counter unless that would pass the cap.
    private const string CapScript = """
        local amount = tonumber(ARGV[1])
        local used = redis.call('INCRBY', KEYS[1], amount)
        if used == amount then redis.call('EXPIRE', KEYS[1], 172800) end
        if used > tonumber(ARGV[2]) then
          redis.call('DECRBY', KEYS[1], amount)
          return 0
        end
        return 1
        """;

    private readonly IDatabase _db;
    private readonly string _prefix;
    private readonly Limits _local;
    private readonly BackendOptions _options;
    private readonly Func<DateTime> _utcNow;
    private readonly FallbackLog _fallback;

    public RedisLimits(SharedState shared, Limits local, BackendOptions options, ILogger<RedisLimits> log,
        Func<DateTime>? utcNow = null)
    {
        _db = shared.Redis?.GetDatabase() ?? throw new ArgumentException("Redis is not configured", nameof(shared));
        _prefix = shared.Prefix;
        _local = local;
        _options = options;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _fallback = new FallbackLog(log);
    }

    public async ValueTask<double> AllowAsync(string bucket, string client)
    {
        var (burst, per) = _local.Buckets[bucket];
        try
        {
            var result = await _db.ScriptEvaluateAsync(BucketScript,
                [(RedisKey)$"{_prefix}rl:{bucket}:{client}"],
                [burst, per.ToString(CultureInfo.InvariantCulture)]);
            return double.Parse((string)result!, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (IsRedisDown(ex))
        {
            _fallback.Warn("rate limits", ex);
            return _local.Allow(bucket, client);
        }
    }

    public ValueTask<bool> SpendTextCallAsync() => SpendAsync("text", 1, _options.TextCallsPerDay, _local.SpendTextCall);

    public ValueTask<bool> SpendTtsAsync(int chars) => SpendAsync("tts", chars, _options.TtsCharsPerDay, () => _local.SpendTts(chars));

    private async ValueTask<bool> SpendAsync(string kind, int amount, int cap, Func<bool> localFallback)
    {
        var day = _utcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        try
        {
            var result = await _db.ScriptEvaluateAsync(CapScript,
                [(RedisKey)$"{_prefix}cap:{kind}:{day}"], [amount, cap]);
            return (int)result == 1;
        }
        catch (Exception ex) when (IsRedisDown(ex))
        {
            _fallback.Warn("spend caps", ex);
            return localFallback();
        }
    }
}

/// <summary>
/// Voice lines in Redis, so any instance can serve a line another one wrote (no
/// sticky routing needed, and failover keeps audio). A Redis lock makes sure
/// each line is synthesized, and paid for, once across all instances.
/// </summary>
public sealed class RedisAudioStore : IAudioStore
{
    /// <summary>Matches the Cache-Control the game gets: a line's audio never changes.</summary>
    private static readonly TimeSpan Keep = TimeSpan.FromDays(1);

    private readonly IDatabase _db;
    private readonly string _prefix;
    private readonly AudioStore _local;
    private readonly IVoiceSynthesizer _voice;
    private readonly BackendOptions _options;
    private readonly FallbackLog _fallback;
    private readonly string _owner = Guid.NewGuid().ToString("N");

    public RedisAudioStore(SharedState shared, AudioStore local, IVoiceSynthesizer voice, BackendOptions options,
        ILogger<RedisAudioStore> log)
    {
        _db = shared.Redis?.GetDatabase() ?? throw new ArgumentException("Redis is not configured", nameof(shared));
        _prefix = shared.Prefix;
        _local = local;
        _voice = voice;
        _options = options;
        _fallback = new FallbackLog(log);
    }

    private RedisKey LineKey(string id) => $"{_prefix}line:{id}";
    private RedisKey Mp3Key(string id) => $"{_prefix}mp3:{id}";
    private RedisKey LockKey(string id) => $"{_prefix}lock:{id}";

    public async Task<string> RegisterAsync(string voiceId, string text)
    {
        var id = AudioStore.LineId(_options.ElevenLabsModel, voiceId, text);
        try
        {
            var batch = _db.CreateBatch();
            var set = batch.HashSetAsync(LineKey(id), [new("voice", voiceId), new("text", text)]);
            var expire = batch.KeyExpireAsync(LineKey(id), Keep);
            batch.Execute();
            await Task.WhenAll(set, expire);
            return id;
        }
        catch (Exception ex) when (IsRedisDown(ex))
        {
            _fallback.Warn("voice lines", ex);
            return _local.Register(voiceId, text);
        }
    }

    public async Task<byte[]?> GetMp3Async(string key, CancellationToken ct = default)
    {
        try
        {
            var shared = await GetSharedAsync(key, ct);
            // Not in Redis: it may have been registered here while Redis was down.
            return shared ?? await _local.GetMp3Async(key, ct);
        }
        catch (Exception ex) when (IsRedisDown(ex))
        {
            _fallback.Warn("voice lines", ex);
            return await _local.GetMp3Async(key, ct);
        }
    }

    private async Task<byte[]?> GetSharedAsync(string id, CancellationToken ct)
    {
        byte[]? cached = await _db.StringGetAsync(Mp3Key(id));
        if (cached is not null)
            return cached;
        var line = await _db.HashGetAllAsync(LineKey(id));
        if (line.Length == 0)
            return null;
        var fields = line.ToDictionary(e => (string)e.Name!, e => (string)e.Value!);

        // Whoever holds the lock synthesizes; everyone else waits for the MP3 to appear.
        var deadline = DateTime.UtcNow.AddSeconds(_options.TtsTimeoutSeconds + 2);
        var lockTime = TimeSpan.FromSeconds(_options.TtsTimeoutSeconds + 5);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await _db.LockTakeAsync(LockKey(id), _owner, lockTime))
            {
                try
                {
                    cached = await _db.StringGetAsync(Mp3Key(id)); // finished while we were waiting for the lock?
                    if (cached is not null)
                        return cached;
                    var mp3 = await _voice.SynthesizeAsync(fields["text"], fields["voice"], ct);
                    await _db.StringSetAsync(Mp3Key(id), mp3, Keep);
                    return mp3;
                }
                finally
                {
                    await _db.LockReleaseAsync(LockKey(id), _owner);
                }
            }
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("another instance is still synthesizing this line");
            await Task.Delay(100, ct);
            cached = await _db.StringGetAsync(Mp3Key(id));
            if (cached is not null)
                return cached;
        }
    }
}
