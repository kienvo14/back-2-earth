using System.Diagnostics;

namespace Back2Earth.Backend;

/// <summary>
/// Rate limits and daily spend caps. In memory (<see cref="Limits"/>) they are per
/// process; with Redis (<see cref="RedisLimits"/>) every backend instance shares them.
/// </summary>
public interface ILimits
{
    /// <summary>0 if allowed (and a token is spent), else seconds to wait.</summary>
    ValueTask<double> AllowAsync(string bucket, string client);
    ValueTask<bool> SpendTextCallAsync();
    ValueTask<bool> SpendTtsAsync(int chars);
}

/// <summary>Per-client token buckets plus global daily spend caps, in this process. Thread-safe.</summary>
public sealed class Limits : ILimits
{
    /// <summary>name -> (burst, seconds per token). Same numbers as the Python server.</summary>
    public static readonly IReadOnlyDictionary<string, (int Burst, double Per)> DefaultBuckets =
        new Dictionary<string, (int, double)>
        {
            ["companion"] = (6, 5.0),
            ["npc"] = (5, 6.0),
            ["audio"] = (10, 3.0),
            ["auth"] = (6, 10.0),
            ["runs"] = (12, 2.0),
            ["board"] = (30, 1.0),
        };

    private readonly object _gate = new();
    private readonly Dictionary<(string, string), (double Tokens, double Last)> _buckets = [];
    private readonly Func<double> _now;
    private readonly Func<DateTime> _utcNow;
    private readonly int _textCallsPerDay;
    private readonly int _ttsCharsPerDay;
    private string _day = "";

    public Limits(int textCallsPerDay, int ttsCharsPerDay,
        IReadOnlyDictionary<string, (int Burst, double Per)>? buckets = null,
        Func<double>? monotonicSeconds = null, Func<DateTime>? utcNow = null)
    {
        _textCallsPerDay = textCallsPerDay;
        _ttsCharsPerDay = ttsCharsPerDay;
        Buckets = buckets ?? DefaultBuckets;
        _now = monotonicSeconds ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public IReadOnlyDictionary<string, (int Burst, double Per)> Buckets { get; }
    public int TextCalls { get; private set; }
    public int TtsChars { get; private set; }

    /// <summary>0 if allowed (and a token is spent), else seconds to wait.</summary>
    public double Allow(string bucket, string client)
    {
        var (burst, per) = Buckets[bucket];
        var now = _now();
        lock (_gate)
        {
            if (_buckets.Count > 5000)
                _buckets.Clear(); // crude memory cap, as in the Python server
            var (tokens, last) = _buckets.TryGetValue((bucket, client), out var state) ? state : (burst, now);
            tokens = Math.Min(burst, tokens + (now - last) / per);
            if (tokens < 1.0)
            {
                _buckets[(bucket, client)] = (tokens, now);
                return (1.0 - tokens) * per;
            }
            _buckets[(bucket, client)] = (tokens - 1.0, now);
            return 0.0;
        }
    }

    public bool SpendTextCall()
    {
        lock (_gate)
        {
            RollDay();
            if (TextCalls >= _textCallsPerDay) return false;
            TextCalls++;
            return true;
        }
    }

    public bool SpendTts(int chars)
    {
        lock (_gate)
        {
            RollDay();
            if (TtsChars + chars > _ttsCharsPerDay) return false;
            TtsChars += chars;
            return true;
        }
    }

    public ValueTask<double> AllowAsync(string bucket, string client) => ValueTask.FromResult(Allow(bucket, client));
    public ValueTask<bool> SpendTextCallAsync() => ValueTask.FromResult(SpendTextCall());
    public ValueTask<bool> SpendTtsAsync(int chars) => ValueTask.FromResult(SpendTts(chars));

    private void RollDay()
    {
        var today = _utcNow().ToString("yyyy-MM-dd");
        if (today == _day) return;
        _day = today;
        TextCalls = 0;
        TtsChars = 0;
    }
}
