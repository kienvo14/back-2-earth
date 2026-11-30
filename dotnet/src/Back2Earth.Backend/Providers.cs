using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Back2Earth.Backend;

/// <summary>One turn of conversation for the model. Role is "user" or "model".</summary>
public readonly record struct Turn(string Role, string Text);

/// <summary>Writes text with a language model. Throws on any failure; callers turn that into a fallback status.</summary>
public interface ITextGenerator
{
    Task<string> GenerateAsync(string system, IReadOnlyList<Turn> turns, int maxTokens, TimeSpan timeout,
        CancellationToken ct = default);
}

/// <summary>Speaks a line. Throws on any failure.</summary>
public interface IVoiceSynthesizer
{
    Task<byte[]> SynthesizeAsync(string text, string voiceId, CancellationToken ct = default);
}

/// <summary>A provider answered with an HTTP error.</summary>
public sealed class ProviderHttpException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// Gemini (preferred) or Anthropic. Gemini keys take turns, and a key that hits
/// its rate limit (HTTP 429) rests for a while; the next key answers instead.
/// </summary>
public sealed class ModelClient : ITextGenerator
{
    private readonly HttpClient _http;
    private readonly BackendOptions _options;
    private readonly ILimits _limits;
    private readonly ILogger<ModelClient> _log;
    private readonly Func<DateTime> _clock;
    private readonly object _keyGate = new();
    private readonly Dictionary<string, DateTime> _resting = [];
    private int _nextKey;

    public ModelClient(HttpClient http, BackendOptions options, ILimits limits, ILogger<ModelClient> log,
        Func<DateTime>? clock = null)
    {
        _http = http;
        _options = options;
        _limits = limits;
        _log = log;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public async Task<string> GenerateAsync(string system, IReadOnlyList<Turn> turns, int maxTokens, TimeSpan timeout,
        CancellationToken ct = default)
    {
        if (!await _limits.SpendTextCallAsync())
            throw new InvalidOperationException("daily text budget used up");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        string text;
        if (_options.Provider == "gemini")
        {
            var contents = new JsonArray();
            JsonObject? previous = null;
            foreach (var (role, turnText) in turns)
            {
                if (previous is not null && (string?)previous["role"] == role)
                {
                    // Gemini wants alternating roles: merge same-role turns.
                    var part = previous["parts"]![0]!.AsObject();
                    part["text"] = (string?)part["text"] + "\n" + turnText;
                    continue;
                }
                previous = new JsonObject { ["role"] = role, ["parts"] = new JsonArray(new JsonObject { ["text"] = turnText }) };
                contents.Add(previous);
            }
            var body = new JsonObject
            {
                ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) },
                ["contents"] = contents,
                ["generationConfig"] = new JsonObject { ["maxOutputTokens"] = maxTokens, ["temperature"] = 0.9 },
            };
            var payload = await GeminiPostAsync(_options.GeminiUrl.Replace("{model}", _options.GeminiModel), body, cts.Token);
            var candidates = payload["candidates"] as JsonArray;
            if (candidates is null || candidates.Count == 0)
                throw new InvalidOperationException($"no candidates (blocked?): {Truncate(payload["promptFeedback"]?.ToJsonString(), 120)}");
            var parts = candidates[0]?["content"]?["parts"] as JsonArray ?? [];
            text = string.Join(" ", parts
                .Where(p => p?["thought"] is not JsonValue t || !J.IsBool(t, out var thought) || !thought)
                .Select(p => J.IsString(p?["text"], out var s) ? s : ""));
        }
        else
        {
            var messages = new JsonArray();
            foreach (var (role, turnText) in turns)
                messages.Add(new JsonObject { ["role"] = role == "user" ? "user" : "assistant", ["content"] = turnText });
            var body = new JsonObject
            {
                ["model"] = _options.AnthropicModel,
                ["max_tokens"] = maxTokens,
                ["system"] = system,
                ["messages"] = messages,
            };
            var payload = await PostJsonAsync(_options.AnthropicUrl, body,
                new() { ["x-api-key"] = _options.AnthropicKey, ["anthropic-version"] = _options.AnthropicVersion }, cts.Token);
            var blocks = payload["content"] as JsonArray ?? [];
            text = string.Join(" ", blocks
                .Where(b => (string?)b?["type"] == "text")
                .Select(b => J.IsString(b?["text"], out var s) ? s : ""));
        }

        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("model returned no text");
        return text;
    }

    /// <summary>POST with the next available key; on a 429, rest that key and try the others.</summary>
    internal async Task<JsonObject> GeminiPostAsync(string url, JsonObject body, CancellationToken ct)
    {
        var keys = _options.GeminiKeys;
        int start;
        lock (_keyGate)
        {
            start = _nextKey;
            _nextKey = (_nextKey + 1) % Math.Max(1, keys.Count);
        }

        Exception? last = null;
        for (var i = 0; i < keys.Count; i++)
        {
            var index = (start + i) % keys.Count;
            var key = keys[index];
            lock (_keyGate)
            {
                if (_resting.TryGetValue(key, out var until) && until > _clock())
                    continue;
            }
            try
            {
                return await PostJsonAsync(url, body, new() { ["x-goog-api-key"] = key }, ct);
            }
            catch (ProviderHttpException ex) when (ex.Status == HttpStatusCode.TooManyRequests)
            {
                last = ex;
                lock (_keyGate)
                    _resting[key] = _clock().AddSeconds(_options.GeminiKeyCooldownSeconds);
                _log.LogWarning("Gemini key #{Index} rate-limited; trying the next", index + 1);
            }
        }
        throw last ?? new InvalidOperationException("every Gemini key is resting after a rate limit");
    }

    private async Task<JsonObject> PostJsonAsync(string url, JsonObject body, Dictionary<string, string> headers,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        using var response = await _http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new ProviderHttpException(response.StatusCode, $"HTTP {(int)response.StatusCode}: {Truncate(text, 200)}");
        return JsonNode.Parse(text) as JsonObject ?? throw new InvalidOperationException("provider reply is not an object");
    }

    private static string Truncate(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max];
}

/// <summary>ElevenLabs text to speech, under the daily character cap.</summary>
public sealed class ElevenLabsVoice(HttpClient http, BackendOptions options, ILimits limits) : IVoiceSynthesizer
{
    public async Task<byte[]> SynthesizeAsync(string text, string voiceId, CancellationToken ct = default)
    {
        if (options.ElevenLabsKey.Length == 0)
            throw new InvalidOperationException("no ELEVENLABS_API_KEY");
        if (!await limits.SpendTtsAsync(text.Length))
            throw new InvalidOperationException("daily voice budget used up");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(options.TtsTimeoutSeconds));
        var url = $"{options.ElevenLabsUrl}/v1/text-to-speech/{Uri.EscapeDataString(voiceId)}?output_format={Uri.EscapeDataString(options.ElevenLabsFormat)}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                new JsonObject { ["text"] = text, ["model_id"] = options.ElevenLabsModel }.ToJsonString(),
                Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("xi-api-key", options.ElevenLabsKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("audio/mpeg"));
        using var response = await http.SendAsync(request, cts.Token);
        if (!response.IsSuccessStatusCode)
            throw new ProviderHttpException(response.StatusCode, $"voice HTTP {(int)response.StatusCode}");
        var data = await response.Content.ReadAsByteArrayAsync(cts.Token);
        if (data.Length < 200)
            throw new InvalidOperationException("voice reply too short");
        return data;
    }
}
