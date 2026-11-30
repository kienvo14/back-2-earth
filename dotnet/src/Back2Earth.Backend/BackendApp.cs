using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Back2Earth.Backend.Game;

namespace Back2Earth.Backend;

/// <summary>Holds the game service, or null when no database is configured (the endpoints then answer 503).</summary>
public sealed class GameHost(GameService? game)
{
    public GameService? Game { get; } = game;
}

/// <summary>
/// Builds the backend host. Same routes, status codes, rate limits and CORS as
/// server/companion_server.py, so the game, Caddy and the load balancer can't tell
/// them apart. Tests pass their own options and swap services (model, voice, store).
/// </summary>
public static class BackendApp
{
    public static WebApplication Create(string[] args, BackendOptions? options = null,
        Action<IServiceCollection>? overrides = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        options ??= BackendOptions.FromConfiguration(builder.Configuration);
        builder.WebHost.UseUrls($"http://{options.Host}:{options.Port}");
        builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);

        var services = builder.Services;
        services.AddSingleton(options);
        // Shared state: in Redis when REDIS_URL is set, else in this process.
        services.AddSingleton(_ => SharedState.Connect(options));
        services.AddSingleton(_ => new Limits(options.TextCallsPerDay, options.TtsCharsPerDay));
        services.AddSingleton<ILimits>(sp => sp.GetRequiredService<SharedState>().Redis is null
            ? sp.GetRequiredService<Limits>()
            : ActivatorUtilities.CreateInstance<RedisLimits>(sp));
        services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = Timeout.InfiniteTimeSpan, // each call sets its own deadline
        });
        services.AddSingleton<ITextGenerator, ModelClient>();
        services.AddSingleton<IVoiceSynthesizer, ElevenLabsVoice>();
        services.AddSingleton(sp => new AudioStore(options.AudioCacheSize, sp.GetRequiredService<IVoiceSynthesizer>(), options.ElevenLabsModel));
        services.AddSingleton<IAudioStore>(sp => sp.GetRequiredService<SharedState>().Redis is null
            ? sp.GetRequiredService<AudioStore>()
            : ActivatorUtilities.CreateInstance<RedisAudioStore>(sp));
        services.AddSingleton<Companion>();
        services.AddSingleton<EscapeDialogue>();
        services.AddSingleton<ILeaderboardCache>(sp =>
        {
            var ttl = TimeSpan.FromSeconds(options.LeaderboardCacheSeconds);
            var shared = sp.GetRequiredService<SharedState>();
            return shared.Redis is null || ttl == TimeSpan.Zero
                ? new LocalLeaderboardCache(ttl)
                : new RedisLeaderboardCache(shared, ttl, sp.GetRequiredService<ILogger<RedisLeaderboardCache>>());
        });
        services.AddSingleton(sp => new GameHost(CreateGame(options, builder.Configuration, sp.GetRequiredService<ILeaderboardCache>())));
        services.AddSingleton<Api>();
        overrides?.Invoke(services);

        var app = builder.Build();
        var api = app.Services.GetRequiredService<Api>();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Back2Earth.Backend");
        var game = app.Services.GetRequiredService<GameHost>().Game;
        var shared = app.Services.GetRequiredService<SharedState>();
        log.LogInformation("Back2Earth backend (.NET) on http://{Host}:{Port} — {Mode}; crewmate {Voice}; {Db}; shared state: {Shared}",
            options.Host, options.Port,
            options.Mock ? "MOCK (canned lines)" : $"LIVE ({options.Provider}: {options.ActiveModel})",
            options.ElevenLabsKey.Length > 0 ? $"voice via {options.ElevenLabsModel}" : "no voice (no ELEVENLABS_API_KEY)",
            game is null ? "leaderboard off (no DATABASE_URL)" : "leaderboard on",
            shared.Redis is null ? "this process only (no REDIS_URL)" : $"Redis ({shared.Mode})");

        app.Run(api.HandleAsync);
        return app;
    }

    private static GameService? CreateGame(BackendOptions options, IConfiguration config, ILeaderboardCache board)
    {
        if (options.DatabaseUrl.Length > 0)
            return new GameService(new PostgresGameStore(options.DatabaseUrl), board: board);
        // Local client testing without Postgres (replaces server/dev_save_server.py). Data vanishes on exit.
        if (config["B2E_IN_MEMORY_DB"] == "1")
            return new GameService(new InMemoryGameStore(), board: board);
        return null;
    }
}

/// <summary>Routes requests, applies rate limits and writes JSON the way the Python handler does.</summary>
public sealed partial class Api(
    BackendOptions options, ILimits limits, Companion companion, EscapeDialogue escape, IAudioStore audio, SharedState shared,
    GameHost gameHost, ILogger<Api> log)
{
    /// <summary>A full run report is ~90 bytes per event, up to 300 events.</summary>
    public const int MaxBody = 65536;

    [GeneratedRegex(@"^/npc/audio/([0-9a-f]{20})\.mp3\z")]
    private static partial Regex AudioPath();

    private delegate Task<Reply> GameCall(GameService game, JsonNode? data, string token);

    private static readonly Dictionary<string, (string Bucket, GameCall Call)> GamePosts = new()
    {
        ["/save"] = ("runs", (g, d, t) => g.WriteSaveAsync(d, t)),
        ["/save/delete"] = ("runs", (g, d, t) => g.WriteSaveAsync(d, t, delete: true)),
        ["/auth/register"] = ("auth", (g, d, _) => g.RegisterAsync(d)),
        ["/auth/login"] = ("auth", (g, d, _) => g.LoginAsync(d)),
        ["/auth/logout"] = ("auth", (g, _, t) => g.LogoutAsync(t)),
        ["/auth/delete"] = ("auth", (g, d, t) => g.DeleteAccountAsync(d, t)),
        ["/runs/start"] = ("runs", (g, d, t) => g.StartRunAsync(d, t)),
        ["/runs/end"] = ("runs", (g, d, _) => g.EndRunAsync(d)),
        ["/runs/claim"] = ("runs", (g, d, t) => g.ClaimRunAsync(d, t)),
    };

    public async Task HandleAsync(HttpContext context)
    {
        try
        {
            switch (context.Request.Method)
            {
                case "OPTIONS":
                    Cors(context.Response);
                    context.Response.StatusCode = 204;
                    return;
                case "GET":
                    await GetAsync(context);
                    return;
                case "POST":
                    await PostAsync(context);
                    return;
                default:
                    await SendAsync(context, Reply.Error(501, "unsupported_method"));
                    return;
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // client went away
        }
    }

    // Python matched self.path, which includes the query string; keep that exactness.
    private static string RawPath(HttpContext context) => context.Request.Path.Value + context.Request.QueryString.Value;

    private async Task GetAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var game = gameHost.Game;
        switch (path)
        {
            case "/health":
                await SendAsync(context, Reply.Ok(new JsonObject
                {
                    ["ok"] = true,
                    ["mode"] = options.Mock ? "mock" : "live",
                    ["model"] = options.Mock ? null : options.ActiveModel,
                    ["npc_voice"] = options.Voice,
                    ["database"] = game is not null,
                    ["shared_state"] = shared.Mode,
                    ["implementation"] = "dotnet",
                }));
                return;
            case "/leaderboard":
                var limit = int.TryParse(context.Request.Query["limit"].FirstOrDefault() ?? "10",
                    NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 10;
                await GameAsync(context, "board", g => g.LeaderboardAsync(limit, Token(context)));
                return;
            case "/save":
                await GameAsync(context, "runs", g => g.LoadSaveAsync(Token(context)));
                return;
            case "/auth/me":
                await GameAsync(context, "board", g => g.MeAsync(Token(context)));
                return;
        }

        var match = AudioPath().Match(RawPath(context));
        if (!match.Success)
        {
            await SendAsync(context, Reply.Error(404, "not_found"));
            return;
        }
        if (await LimitedAsync(context, "audio"))
            return;
        byte[]? mp3;
        try
        {
            mp3 = await audio.GetMp3Async(match.Groups[1].Value, context.RequestAborted);
        }
        catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
        {
            log.LogWarning("[npc] voice failed: {Error}", ex.Message);
            await SendAsync(context, Reply.Error(502, "voice_unavailable"));
            return;
        }
        if (mp3 is null)
        {
            await SendAsync(context, Reply.Error(404, "unknown_line"));
            return;
        }
        var response = context.Response;
        response.StatusCode = 200;
        response.ContentType = "audio/mpeg";
        response.ContentLength = mp3.Length;
        response.Headers.CacheControl = "public, max-age=86400, immutable"; // same text, same audio, forever
        Cors(response);
        await response.Body.WriteAsync(mp3, context.RequestAborted);
    }

    private async Task PostAsync(HttpContext context)
    {
        var path = RawPath(context);
        if (path is not ("/companion" or "/npc/talk" or "/escape/talk") && !GamePosts.ContainsKey(path))
        {
            await SendAsync(context, Reply.Error(404, "not_found"));
            return;
        }

        var (data, error) = await ReadJsonAsync(context);
        if (error is not null)
        {
            await SendAsync(context, Reply.Error(400, error, $"Content-Length {context.Request.Headers.ContentLength?.ToString(CultureInfo.InvariantCulture) ?? "None"}"));
            return;
        }

        if (GamePosts.TryGetValue(path, out var route))
        {
            await GameAsync(context, route.Bucket, g => route.Call(g, data, Token(context)));
            return;
        }

        switch (path)
        {
            case "/escape/talk":
                await EscapeTalkAsync(context, data);
                return;
            case "/companion":
            {
                var (snapshot, reason) = Companion.ValidateSnapshot(data);
                if (snapshot is null)
                {
                    await SendAsync(context, Reply.Error(400, reason));
                    return;
                }
                if (await LimitedAsync(context, "companion"))
                    return;
                await SendAsync(context, await companion.EchoAsync(snapshot, context.RequestAborted));
                return;
            }
            default: // /npc/talk
            {
                var (request, reason) = Companion.ValidateNpcRequest(data);
                if (request is null)
                {
                    await SendAsync(context, Reply.Error(400, reason));
                    return;
                }
                if (await LimitedAsync(context, "npc"))
                    return;
                await SendAsync(context, await companion.CrewmateAsync(request, context.RequestAborted));
                return;
            }
        }
    }

    private async Task EscapeTalkAsync(HttpContext context, JsonNode? data)
    {
        if (await LimitedAsync(context, "npc"))
            return;
        var obj = data as JsonObject;
        var npcId = obj is not null && J.IsString(obj["npc_id"], out var id) ? id : null;
        var voiceId = options.CrewVoice(npcId);
        var game = gameHost.Game;

        // Current clients save each crewmate's memory with mission progress (memory_notes).
        // The separate database memory is only for older web builds that don't.
        var savedMemory = obj is not null && obj.ContainsKey("memory_notes");
        string? key = null;
        EscapeDialogue.Memory? memory = null;
        if (!savedMemory && game is not null && npcId is not null && EscapeDialogue.Personas.ContainsKey(npcId))
        {
            try
            {
                key = await game.NpcPlayerKeyAsync(Token(context), obj!["guest_id"]);
                memory = key is null ? null : await game.Store.NpcMemoryAsync(key, npcId);
            }
            catch (GameDbException ex)
            {
                log.LogWarning("[memory] load failed: {Error}", ex.Message);
            }
        }

        var (reply, remember) = await escape.ReplyAsync(data, options.Mock,
            options.ElevenLabsKey.Length > 0 ? audio.RegisterAsync : null, voiceId, memory, context.RequestAborted);
        var live = reply.Status == 200 && (string?)reply.Body["source"] == "live";

        if (savedMemory && live)
        {
            // No separate write: the game commits this fact with the accepted reply and
            // world state in one versioned checkpoint.
            reply.Body["memory_note"] = remember;
        }
        if (live && key is not null && memory is not null)
        {
            var message = obj is not null && J.IsString(obj["message"], out var m) ? m : obj?["message"]?.ToJsonString() ?? "";
            var rows = new List<MemoryRow>
            {
                new("turn", "player", message.Trim()),
                new("turn", "npc", (string)reply.Body["line"]!),
            };
            if (remember is not null)
                rows.Add(new MemoryRow("note", null, remember));
            try
            {
                await game!.Store.NpcRememberAsync(key, npcId!, rows);
            }
            catch (GameDbException ex)
            {
                log.LogWarning("[memory] save failed: {Error}", ex.Message);
            }
        }
        await SendAsync(context, reply);
    }

    /// <summary>Run a game call with rate limiting and database-error handling.</summary>
    private async Task GameAsync(HttpContext context, string bucket, Func<GameService, Task<Reply>> call)
    {
        var game = gameHost.Game;
        if (game is null)
        {
            await SendAsync(context, Reply.Error(503, "db_unavailable", "Leaderboard is offline"));
            return;
        }
        if (await LimitedAsync(context, bucket))
            return;
        Reply reply;
        try
        {
            reply = await call(game);
        }
        catch (GameDbException ex)
        {
            log.LogError("[db] {Error}", ex.Message);
            reply = Reply.Error(503, "db_unavailable", "Leaderboard is offline");
        }
        await SendAsync(context, reply);
    }

    // --- Request helpers -----------------------------------------------------------------

    /// <summary>Behind Cloudflare (and the load balancer, which sets this header); else the socket address.</summary>
    private static string Client(HttpContext context) =>
        context.Request.Headers["CF-Connecting-IP"].FirstOrDefault() is { Length: > 0 } cf
            ? cf
            : context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static string Token(HttpContext context)
    {
        var auth = context.Request.Headers.Authorization.ToString();
        var token = auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..].Trim() : "";
        return token.Length is > 0 and <= 100 ? token : "";
    }

    private async Task<bool> LimitedAsync(HttpContext context, string bucket)
    {
        var wait = await limits.AllowAsync(bucket, Client(context));
        if (wait <= 0)
            return false;
        var reply = Reply.Error(429, "rate_limited");
        reply.Body["retry_after"] = Math.Round(wait, 1);
        await SendAsync(context, reply, wait);
        return true;
    }

    private static async Task<(JsonNode? Data, string? Error)> ReadJsonAsync(HttpContext context)
    {
        var length = context.Request.ContentLength ?? 0;
        if (length <= 0 || length > MaxBody)
            return (null, "bad_length");
        var buffer = new byte[length];
        var read = await context.Request.Body.ReadAtLeastAsync(buffer, (int)length, throwOnEndOfStream: false, context.RequestAborted);
        var body = read == buffer.Length ? buffer : buffer[..read];
        try
        {
            new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(body);
        }
        catch (DecoderFallbackException)
        {
            return (null, "invalid_json");
        }
        return J.TryParse(body, out var node) ? (node, null) : (null, "invalid_json");
    }

    // --- Response helpers ----------------------------------------------------------------

    private static void Cors(HttpResponse response)
    {
        // CORS so the browser (web export) build can call us.
        response.Headers.AccessControlAllowOrigin = "*";
        response.Headers.AccessControlAllowHeaders = "Content-Type, Authorization";
        response.Headers.AccessControlAllowMethods = "POST, GET, OPTIONS";
    }

    private async Task SendAsync(HttpContext context, Reply reply, double retryAfter = 0)
    {
        if (reply.Status >= 400 && reply.Status != 404)
        {
            // Why a request was refused (never includes passwords or tokens).
            var message = (string?)reply.Body["message"] ?? "";
            log.LogWarning("[refused] {Path} -> {Status} {Error}: {Message}", context.Request.Path.Value,
                reply.Status, (string?)reply.Body["error"], message.Length > 120 ? message[..120] : message);
        }
        var response = context.Response;
        var data = Encoding.UTF8.GetBytes(reply.Body.ToJsonString());
        response.StatusCode = reply.Status;
        response.ContentType = "application/json";
        response.ContentLength = data.Length;
        response.Headers.CacheControl = "no-store";
        if (retryAfter > 0)
            response.Headers.RetryAfter = ((int)retryAfter + 1).ToString(CultureInfo.InvariantCulture);
        Cors(response);
        await response.Body.WriteAsync(data, context.RequestAborted);
    }
}
