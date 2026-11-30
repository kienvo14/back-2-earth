using System.Globalization;

namespace Back2Earth.Backend;

/// <summary>
/// Settings, read from the same environment variables as server/companion_server.py
/// so this backend is a drop-in replacement using the existing
/// /etc/back2earth/companion.env. Keys never leave the server.
/// </summary>
public sealed class BackendOptions
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 8787;

    // Text model: Google Gemini (preferred) or Anthropic.
    public List<string> GeminiKeys { get; set; } = [];
    public double GeminiKeyCooldownSeconds { get; set; } = 30;
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";
    public string GeminiUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent";
    public string AnthropicKey { get; set; } = "";
    public string AnthropicModel { get; set; } = "claude-haiku-5-5";
    public string AnthropicUrl { get; set; } = "https://api.anthropic.com/v1/messages";
    public string AnthropicVersion { get; set; } = "2026-10-21";
    public bool ForceMock { get; set; }

    /// <summary>ECHO: the game gives up after 3 s, so the model gets a little less.</summary>
    public double ModelTimeoutSeconds { get; set; } = 2.5;
    /// <summary>Crewmate chat: the player is waiting on purpose, so allow longer.</summary>
    public double NpcModelTimeoutSeconds { get; set; } = 6;

    // Voice: ElevenLabs.
    public string ElevenLabsKey { get; set; } = "";
    public string ElevenLabsUrl { get; set; } = "https://api.elevenlabs.io";
    public string NpcVoiceId { get; set; } = "HXrznjtuwc7KlmunddH7";
    public string AaronVoiceId { get; set; } = "HhZz3hiP5lrqMIJOxTVX";
    public string DhanVoiceId { get; set; } = "WRgZjkmNCCNsWdUJ7QSt";
    public string ElevenLabsModel { get; set; } = "eleven_flash_v2_5";
    public string ElevenLabsFormat { get; set; } = "mp3_44100_64";
    public double TtsTimeoutSeconds { get; set; } = 10;

    public string DatabaseUrl { get; set; } = "";

    /// <summary>Optional. With it, rate limits, spend caps and voice lines are shared by all instances.</summary>
    public string RedisUrl { get; set; } = "";
    /// <summary>Key prefix, so several deployments (or tests) can share one Redis.</summary>
    public string RedisPrefix { get; set; } = "b2e:";
    /// <summary>
    /// How long the leaderboard's top 20 is cached (0 turns caching off). Wins clear it
    /// at once, so this only bounds staleness from writers that don't (Python instances).
    /// </summary>
    public double LeaderboardCacheSeconds { get; set; } = 2;

    // Spend caps (the endpoints are public and the keys cost money).
    public int TextCallsPerDay { get; set; } = 3000;
    public int TtsCharsPerDay { get; set; } = 40000;
    public int AudioCacheSize { get; set; } = 300;

    public string Provider => GeminiKeys.Count > 0 ? "gemini" : AnthropicKey.Length > 0 ? "anthropic" : "";
    public bool Mock => ForceMock || Provider == "";
    public bool Voice => ElevenLabsKey.Length > 0 && !Mock;
    public string ActiveModel => Provider == "gemini" ? GeminiModel : AnthropicModel;

    public string CrewVoice(string? npcId) => npcId == "ivo" ? DhanVoiceId : AaronVoiceId;

    public static BackendOptions FromConfiguration(IConfiguration c)
    {
        string S(string key, string fallback) => c[key] is { Length: > 0 } v ? v : fallback;
        double D(string key, double fallback) =>
            double.TryParse(c[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        int I(string key, int fallback) =>
            int.TryParse(c[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

        var d = new BackendOptions();
        var primary = S("GEMINI_API_KEY", S("GOOGLE_API_KEY", ""));
        // GEMINI_API_KEYS: extra comma-separated keys that take turns; duplicates dropped, order kept.
        var keys = new[] { primary }.Concat((c["GEMINI_API_KEYS"] ?? "").Split(','))
            .Select(k => k.Trim()).Where(k => k.Length > 0).Distinct().ToList();

        return new BackendOptions
        {
            Host = S("COMPANION_HOST", d.Host),
            Port = I("COMPANION_PORT", d.Port),
            GeminiKeys = keys,
            GeminiKeyCooldownSeconds = D("GEMINI_KEY_COOLDOWN", d.GeminiKeyCooldownSeconds),
            GeminiModel = S("GEMINI_MODEL", d.GeminiModel),
            GeminiUrl = S("GEMINI_URL", d.GeminiUrl),
            AnthropicKey = S("ANTHROPIC_API_KEY", ""),
            AnthropicModel = S("COMPANION_MODEL", d.AnthropicModel),
            AnthropicUrl = S("COMPANION_API_URL", d.AnthropicUrl),
            AnthropicVersion = S("ANTHROPIC_VERSION", d.AnthropicVersion),
            ForceMock = c["COMPANION_MOCK"] == "1",
            ModelTimeoutSeconds = D("COMPANION_MODEL_TIMEOUT", d.ModelTimeoutSeconds),
            NpcModelTimeoutSeconds = D("NPC_MODEL_TIMEOUT", d.NpcModelTimeoutSeconds),
            ElevenLabsKey = S("ELEVENLABS_API_KEY", ""),
            ElevenLabsUrl = S("ELEVENLABS_URL", d.ElevenLabsUrl),
            NpcVoiceId = S("NPC_VOICE_ID", d.NpcVoiceId),
            AaronVoiceId = S("AARON_VOICE_ID", d.AaronVoiceId),
            DhanVoiceId = S("DHAN_VOICE_ID", d.DhanVoiceId),
            ElevenLabsModel = S("ELEVENLABS_MODEL", d.ElevenLabsModel),
            ElevenLabsFormat = S("ELEVENLABS_FORMAT", d.ElevenLabsFormat),
            TtsTimeoutSeconds = D("TTS_TIMEOUT", d.TtsTimeoutSeconds),
            DatabaseUrl = S("DATABASE_URL", ""),
            RedisUrl = S("REDIS_URL", ""),
            RedisPrefix = S("REDIS_PREFIX", d.RedisPrefix),
            LeaderboardCacheSeconds = Math.Max(0, D("LEADERBOARD_CACHE_SECONDS", d.LeaderboardCacheSeconds)),
            TextCallsPerDay = I("TEXT_CALLS_PER_DAY", d.TextCallsPerDay),
            TtsCharsPerDay = I("TTS_CHARS_PER_DAY", d.TtsCharsPerDay),
        };
    }
}
