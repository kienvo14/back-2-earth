using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Back2Earth.Backend;
using Back2Earth.Backend.Game;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Back2Earth.Backend.Tests;

/// <summary>Runs only when TEST_REDIS_URL points at a Redis (CI starts one).</summary>
public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEST_REDIS_URL")))
            Skip = "TEST_REDIS_URL is not set";
    }
}

/// <summary>A voice that takes a while and counts how often it was paid for.</summary>
internal sealed class SlowVoice : IVoiceSynthesizer
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);

    public async Task<byte[]> SynthesizeAsync(string text, string voiceId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _calls);
        await Task.Delay(300, ct);
        return Encoding.UTF8.GetBytes("ID3" + text + new string(' ', 300));
    }
}

public class RedisTests : IDisposable
{
    private static readonly string Url = Environment.GetEnvironmentVariable("TEST_REDIS_URL") ?? "";
    // A fresh key prefix per test, so tests (and CI runs) never see each other's keys.
    private readonly BackendOptions _options = new()
    {
        RedisUrl = Url, RedisPrefix = $"test:{Guid.NewGuid():N}:", TextCallsPerDay = 3, TtsCharsPerDay = 10,
    };
    private readonly List<SharedState> _connections = [];

    /// <summary>One "backend instance": its own Redis connection, its own in-process fallback.</summary>
    private SharedState Instance()
    {
        var shared = SharedState.Connect(_options);
        _connections.Add(shared);
        return shared;
    }

    private RedisLimits Limits(SharedState shared) =>
        new(shared, new Limits(_options.TextCallsPerDay, _options.TtsCharsPerDay), _options, NullLogger<RedisLimits>.Instance);

    private RedisAudioStore Audio(SharedState shared, IVoiceSynthesizer voice) =>
        new(shared, new AudioStore(10, voice, _options.ElevenLabsModel), voice, _options, NullLogger<RedisAudioStore>.Instance);

    public void Dispose()
    {
        foreach (var c in _connections) c.Dispose();
    }

    [Fact]
    public void ParsesRedisUrls()
    {
        var config = SharedState.ToConfiguration("rediss://default:p%40ss@cache.example.com:6380/2");
        Assert.True(config.Ssl);
        Assert.Equal(("default", "p@ss", 2), (config.User, config.Password, config.DefaultDatabase));
        Assert.Equal("cache.example.com:6380", config.EndPoints.Single().ToString()!.Replace("Unspecified/", ""));
        Assert.False(config.AbortOnConnectFail); // start even if Redis is down
    }

    [RedisFact]
    public async Task RateLimitIsSharedBetweenInstances()
    {
        var a = Limits(Instance());
        var b = Limits(Instance());
        var burst = Backend.Limits.DefaultBuckets["npc"].Burst;
        for (var i = 0; i < burst; i++)
            Assert.Equal(0.0, await (i % 2 == 0 ? a : b).AllowAsync("npc", "1.2.3.4")); // alternating instances
        Assert.True(await a.AllowAsync("npc", "1.2.3.4") > 0);  // the bucket is empty on every instance
        Assert.True(await b.AllowAsync("npc", "1.2.3.4") > 0);
        Assert.Equal(0.0, await b.AllowAsync("npc", "5.6.7.8")); // other players are separate
    }

    [RedisFact]
    public async Task DailyCapsAreSharedSoNInstancesDontMeanNTimesTheSpend()
    {
        var a = Limits(Instance());
        var b = Limits(Instance());
        Assert.True(await a.SpendTextCallAsync());
        Assert.True(await b.SpendTextCallAsync());
        Assert.True(await a.SpendTextCallAsync());
        Assert.False(await b.SpendTextCallAsync()); // cap of 3 reached across both
        Assert.True(await a.SpendTtsAsync(10));
        Assert.False(await b.SpendTtsAsync(1));
    }

    [RedisFact]
    public async Task AnyInstanceServesALineAnotherWroteAndPaysOnce()
    {
        var voice = new SlowVoice();
        var a = Audio(Instance(), voice);
        var b = Audio(Instance(), voice);
        var id = await a.RegisterAsync("voice", "Lift on three.");

        // Both instances asked at the same moment: one synthesizes, the other waits for it.
        var results = await Task.WhenAll(a.GetMp3Async(id), b.GetMp3Async(id));
        Assert.All(results, mp3 => Assert.StartsWith("ID3Lift on three.", Encoding.UTF8.GetString(mp3!)));
        Assert.Equal(1, voice.Calls);
        Assert.NotNull(await b.GetMp3Async(id));
        Assert.Equal(1, voice.Calls); // cached in Redis
        Assert.Null(await b.GetMp3Async(new string('0', 20)));
    }

    [Fact]
    public async Task FallsBackToLocalStateWhenRedisIsDown()
    {
        // Nothing listens on port 1: the backend must keep working on its own state.
        _options.RedisUrl = "127.0.0.1:1";
        var shared = Instance();
        Assert.Equal("redis-down", shared.Mode);

        var limits = Limits(shared);
        Assert.Equal(0.0, await limits.AllowAsync("npc", "1.2.3.4"));
        Assert.True(await limits.SpendTextCallAsync());

        var voice = new SlowVoice();
        var audio = Audio(shared, voice);
        var id = await audio.RegisterAsync("voice", "Still here.");
        Assert.NotNull(await audio.GetMp3Async(id));
        Assert.Equal(1, voice.Calls);
    }

    private RedisLeaderboardCache Board(SharedState shared) =>
        new(shared, TimeSpan.FromMinutes(1), NullLogger<RedisLeaderboardCache>.Instance);

    [RedisFact]
    public async Task LeaderboardCacheIsSharedAndAWinClearsItEverywhere()
    {
        var a = Board(Instance());
        var b = Board(Instance());
        var loads = 0;
        IReadOnlyList<BestTime> board = [new BestTime(1, "GuestBEEF", 90.5)];
        Task<IReadOnlyList<BestTime>> Load() { Interlocked.Increment(ref loads); return Task.FromResult(board); }

        Assert.Equal(board, await a.GetAsync(Load));
        Assert.Equal(board, await b.GetAsync(Load)); // B reads what A cached
        Assert.Equal(1, loads);

        board = [new BestTime(1, "Kien", 80.0), new BestTime(2, "GuestBEEF", 90.5)];
        await a.InvalidateAsync(); // a win on A...
        Assert.Equal(board, await b.GetAsync(Load)); // ...and B shows it at once
        Assert.Equal(2, loads);
    }

    [RedisFact]
    public async Task LeaderboardLoadThatStartedBeforeAWinIsNotCached()
    {
        var cache = Board(Instance());
        var slow = new TaskCompletionSource<IReadOnlyList<BestTime>>();
        var started = new TaskCompletionSource();
        var stale = cache.GetAsync(() => { started.SetResult(); return slow.Task; }); // reads the board before the win commits
        await started.Task;
        await cache.InvalidateAsync(); // the win
        slow.SetResult([new BestTime(1, "Old", 100)]);
        await stale;

        IReadOnlyList<BestTime> fresh = [new BestTime(1, "New", 50)];
        Assert.Equal(fresh, await cache.GetAsync(() => Task.FromResult(fresh)));
    }

    [RedisFact]
    public async Task TwoBackendsBehindTheBalancerShareVoiceLines()
    {
        // Instance A writes the line; instance B serves its audio. Without Redis this
        // only worked because the load balancer pinned each player to one backend.
        var voice = new SlowVoice();
        async Task<(WebApplication App, HttpClient Http)> Start()
        {
            var options = new BackendOptions
            {
                Host = "127.0.0.1", Port = 0, GeminiKeys = ["k"], ElevenLabsKey = "voice-key",
                RedisUrl = Url, RedisPrefix = _options.RedisPrefix,
            };
            var app = BackendApp.Create([], options, services =>
            {
                services.AddSingleton<ITextGenerator>(new FakeGenerator((_, _) => "Use the terminal."));
                services.AddSingleton<IVoiceSynthesizer>(voice);
            });
            await app.StartAsync();
            return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }

        var (appA, a) = await Start();
        var (appB, b) = await Start();
        try
        {
            var health = JsonNode.Parse(await b.GetStringAsync("/health"))!;
            Assert.Equal("redis", (string)health["shared_state"]!);

            var talk = await a.PostAsync("/npc/talk", new StringContent(CompanionValidationTests.NpcValid, Encoding.UTF8, "application/json"));
            var url = (string)JsonNode.Parse(await talk.Content.ReadAsStringAsync())!["audio_url"]!;
            var audio = await b.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, audio.StatusCode);
            Assert.Equal(1, voice.Calls);
        }
        finally
        {
            a.Dispose();
            b.Dispose();
            await appA.DisposeAsync();
            await appB.DisposeAsync();
        }
    }
}
