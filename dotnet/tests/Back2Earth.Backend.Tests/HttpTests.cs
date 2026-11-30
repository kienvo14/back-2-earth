using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Back2Earth.Backend;
using Back2Earth.Backend.Game;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Back2Earth.Backend.Tests;

/// <summary>The real app on a loopback port, with an in-memory database and a fake model.</summary>
internal sealed class TestServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TestServer(WebApplication app, BackendOptions options, InMemoryGameStore? store, FakeGenerator generator, FakeVoice voice)
    {
        _app = app;
        Options = options;
        Store = store;
        Generator = generator;
        Voice = voice;
        Http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    }

    public BackendOptions Options { get; }
    public InMemoryGameStore? Store { get; }
    public FakeGenerator Generator { get; }
    public FakeVoice Voice { get; }
    public HttpClient Http { get; }
    public GameService? Game => _app.Services.GetRequiredService<GameHost>().Game;

    public static async Task<TestServer> StartAsync(bool database = true, BackendOptions? options = null)
    {
        options ??= new BackendOptions { ForceMock = true };
        options.Host = "127.0.0.1";
        options.Port = 0;
        var store = database ? new InMemoryGameStore() : null;
        var generator = new FakeGenerator();
        var voice = new FakeVoice();
        var app = BackendApp.Create([], options, services =>
        {
            services.AddSingleton<ITextGenerator>(generator);
            services.AddSingleton<IVoiceSynthesizer>(voice);
            services.AddSingleton(new GameHost(store is null ? null : new GameService(store)));
        });
        await app.StartAsync();
        return new TestServer(app, options, store, generator, voice);
    }

    /// <summary>Like the Python tests' call(): POST when there's a body, else GET.</summary>
    public async Task<(int Status, JsonNode? Body)> CallAsync(string path, JsonNode? body = null, string token = "", string? client = null)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        if (token.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (client is not null)
            request.Headers.Add("CF-Connecting-IP", client);
        using var response = await Http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.Length > 0 ? JsonNode.Parse(text) : null);
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public class HttpTests
{
    private static JsonObject O(string json) => Fixtures.Obj(json);

    [Fact]
    public async Task HealthSaysWhichImplementation()
    {
        await using var server = await TestServer.StartAsync();
        var (status, body) = await server.CallAsync("/health");
        Assert.Equal(200, status);
        Assert.True((bool)body!["ok"]!);
        Assert.Equal("mock", (string)body["mode"]!);
        Assert.Equal("dotnet", (string)body["implementation"]!);
    }

    [Fact]
    public async Task MockEchoReplyEchoesIds()
    {
        await using var server = await TestServer.StartAsync();
        var (status, body) = await server.CallAsync("/companion", O(CompanionValidationTests.Valid));
        Assert.Equal(200, status);
        Assert.Equal((1042L, 3L, "help#4"), ((long)body!["run_id"]!, (long)body["state_version"]!, (string)body["event_id"]!));
        Assert.Equal("mock", (string)body["source"]!);
        Assert.InRange(((string)body["line"]!).Length, 1, 180);
    }

    [Fact]
    public async Task NpcMockReplyAndValidation()
    {
        await using var server = await TestServer.StartAsync();
        var (status, body) = await server.CallAsync("/npc/talk", O(CompanionValidationTests.NpcValid));
        Assert.Equal(200, status);
        Assert.Equal(("crewmate", "mock"), ((string)body!["npc_id"]!, (string)body["source"]!));
        Assert.Null(body["audio_url"]);
        Assert.Contains("cockpit terminal", (string)body["line"]!);

        var bad = O(CompanionValidationTests.NpcValid);
        bad["npc_id"] = "pirate";
        var (code, error) = await server.CallAsync("/npc/talk", bad);
        Assert.Equal((400, "unknown npc_id"), (code, (string)error!["error"]!));
    }

    [Fact]
    public async Task NpcRateLimitIs429WithRetryAfter()
    {
        await using var server = await TestServer.StartAsync();
        var codes = new List<int>();
        for (var i = 0; i < 8; i++)
            codes.Add((await server.CallAsync("/npc/talk", O(CompanionValidationTests.NpcValid))).Status);
        Assert.Equal(200, codes[0]);
        Assert.Equal(429, codes[^1]);
        // A different player (as the load balancer passes it on) has their own bucket.
        Assert.Equal(200, (await server.CallAsync("/npc/talk", O(CompanionValidationTests.NpcValid), client: "203.0.113.5")).Status);
    }

    [Fact]
    public async Task BadRequestsAre400Or404()
    {
        await using var server = await TestServer.StartAsync();
        var invalid = await server.Http.PostAsync("/companion", new StringContent("{not json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var (status, body) = await server.CallAsync("/companion", O("""{"run_id": 1}"""));
        Assert.Equal(400, status);
        Assert.Contains("missing", (string)body!["error"]!);

        Assert.Equal(404, (await server.CallAsync("/npc/audio/" + new string('a', 20) + ".mp3")).Status);
        Assert.Equal(404, (await server.CallAsync("/nope", O("{}"))).Status);
        Assert.Equal(404, (await server.CallAsync("/companion?x=1", O(CompanionValidationTests.Valid))).Status); // exact path, as in Python
    }

    [Fact]
    public async Task ModelFailureIs502NotAFakeLine()
    {
        // The real model client, pointed at a port nothing listens on.
        var options = new BackendOptions { AnthropicKey = "test", AnthropicUrl = "http://127.0.0.1:9/v1/messages", ModelTimeoutSeconds = 2 };
        options.Host = "127.0.0.1";
        options.Port = 0;
        var app = BackendApp.Create([], options);
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            var response = await http.PostAsync("/companion", new StringContent(CompanionValidationTests.Valid, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.DoesNotContain("line", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task CorsPreflightAllowsAuthorization()
    {
        await using var server = await TestServer.StartAsync();
        var response = await server.Http.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/leaderboard"));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains("Authorization", response.Headers.GetValues("Access-Control-Allow-Headers").Single());
    }

    [Fact]
    public async Task VoiceLinesAreServedOnceSynthesized()
    {
        var options = new BackendOptions { GeminiKeys = ["k"], ElevenLabsKey = "voice-key" };
        await using var server = await TestServer.StartAsync(options: options);
        server.Generator.Answer = (_, _) => "Use the terminal.";
        var (status, body) = await server.CallAsync("/npc/talk", O(CompanionValidationTests.NpcValid));
        Assert.Equal(200, status);
        var url = (string)body!["audio_url"]!;
        Assert.Matches("^/npc/audio/[0-9a-f]{20}\\.mp3$", url);
        Assert.Empty(server.Voice.Spoken); // nothing is paid for until the game asks

        var audio = await server.Http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, audio.StatusCode);
        Assert.Equal("audio/mpeg", audio.Content.Headers.ContentType!.MediaType);
        Assert.Contains("immutable", audio.Headers.CacheControl!.ToString());
        await server.Http.GetAsync(url);
        Assert.Equal(new[] { "Use the terminal." }, server.Voice.Spoken);
    }

    [Fact]
    public async Task FullFlowOverHttp()
    {
        await using var server = await TestServer.StartAsync();
        var (code, run) = await server.CallAsync("/runs/start", O("""{"suit": "mint", "client": "web"}"""));
        Assert.Equal(200, code);
        server.Store!.Clock += 61;
        var runToken = (string)run!["run_token"]!;
        Assert.Equal(200, (await server.CallAsync("/runs/end", GameServiceTests.EndBody(runToken))).Status);
        var (_, account) = await server.CallAsync("/auth/register", O("""{"username": "Kien", "password": "password123"}"""));
        var token = (string)account!["token"]!;
        Assert.Equal(200, (await server.CallAsync("/runs/claim", O($$"""{"run_token": "{{runToken}}"}"""), token)).Status);

        var (status, board) = await server.CallAsync("/leaderboard?limit=5", token: token);
        Assert.Equal((200, "Kien", 61.0), (status, (string)board!["entries"]![0]!["player"]!, (double)board["me"]!["best"]!["seconds"]!));
        Assert.Equal("Kien", (string)(await server.CallAsync("/auth/me", token: token)).Body!["username"]!);
        Assert.Equal(200, (await server.CallAsync("/auth/logout", O("{}"), token)).Status);
        Assert.Equal(401, (await server.CallAsync("/auth/me", token: token)).Status);
    }

    [Fact]
    public async Task CheckpointAuthIsolationConflictsAndDeletion()
    {
        await using var server = await TestServer.StartAsync();
        var checkpoint = Fixtures.Load("checkpoint.json");
        JsonObject Save(long revision) => new() { ["snapshot"] = checkpoint.DeepClone(), ["revision"] = revision };
        var alice = (string)(await server.CallAsync("/auth/register", O("""{"username": "SaveAlice", "password": "password123"}"""))).Body!["token"]!;
        var bob = (string)(await server.CallAsync("/auth/register", O("""{"username": "SaveBob", "password": "password123"}"""))).Body!["token"]!;

        Assert.Equal(401, (await server.CallAsync("/save")).Status);
        Assert.Equal(401, (await server.CallAsync("/save", Save(0))).Status);
        Assert.Equal(200, (await server.CallAsync("/save", Save(0), alice)).Status);
        var saved = (await server.CallAsync("/save", token: alice)).Body!;
        Assert.True(JsonNode.DeepEquals(checkpoint, saved["snapshot"]));
        Assert.Equal(1, (long)saved["revision"]!);
        Assert.Null((await server.CallAsync("/save", token: bob)).Body!["snapshot"]);
        Assert.Equal(409, (await server.CallAsync("/save", Save(0), alice)).Status);
        Assert.Equal(409, (await server.CallAsync("/save/delete", O("""{"revision": 0}"""), alice)).Status);
        Assert.Equal(200, (await server.CallAsync("/save/delete", O("""{"revision": 1}"""), alice)).Status);
        Assert.Null((await server.CallAsync("/save", token: alice)).Body!["snapshot"]);
        Assert.Equal(409, (await server.CallAsync("/save", Save(1), alice)).Status); // a stale offline device can't resurrect it
        Assert.Equal(200, (await server.CallAsync("/save", Save(2), alice)).Status);
        Assert.Equal(200, (await server.CallAsync("/auth/me", token: alice)).Status); // deleting progress keeps the account
    }

    [Fact]
    public async Task DeleteAccountNeedsPasswordAndRemovesOnlyOwnedData()
    {
        await using var server = await TestServer.StartAsync();
        var store = server.Store!;
        var game = server.Game!;
        var checkpoint = Fixtures.Load("checkpoint.json");
        var alice = (string)(await server.CallAsync("/auth/register", O("""{"username": "DeleteAlice", "password": "password123"}"""))).Body!["token"]!;
        var bob = (string)(await server.CallAsync("/auth/register", O("""{"username": "KeepBob", "password": "password123"}"""))).Body!["token"]!;
        var secondSession = await store.CreateSessionAsync(1);
        foreach (var token in new[] { alice, bob })
        {
            Assert.Equal(200, (await server.CallAsync("/save", new JsonObject { ["snapshot"] = checkpoint.DeepClone(), ["revision"] = 0 }, token)).Status);
            var run = (string)(await game.StartRunAsync(new JsonObject(), token)).Body["run_token"]!;
            store.Clock += 90;
            Assert.Equal(200, (await game.EndRunAsync(GameServiceTests.EndBody(run))).Status);
        }
        await store.NpcRememberAsync("a1", "mara", [new MemoryRow("note", null, "Alice memory")]);
        await store.NpcRememberAsync("a2", "mara", [new MemoryRow("note", null, "Bob memory")]);
        await store.NpcRememberAsync("g0123abcd", "ivo", [new MemoryRow("note", null, "Guest memory")]);

        var body = O("""{"password": "password123", "confirm": true, "account_id": 2}""");
        Assert.Equal(401, (await server.CallAsync("/auth/delete", body)).Status);
        Assert.Equal(400, (await server.CallAsync("/auth/delete", O("""{"password": "password123"}"""), alice)).Status);
        Assert.Equal(401, (await server.CallAsync("/auth/delete", O("""{"password": "incorrect", "confirm": true}"""), alice)).Status);
        var deleted = await server.CallAsync("/auth/delete", body, alice);
        Assert.Equal(200, deleted.Status);
        Assert.Equal("""{"ok":true}""", deleted.Body!.ToJsonString());

        Assert.Equal(401, (await server.CallAsync("/save", token: secondSession)).Status); // every session is gone
        Assert.Equal(401, (await game.LoginAsync(O("""{"username": "DeleteAlice", "password": "password123"}"""))).Status);
        Assert.DoesNotContain(1L, store.SaveOwners);
        Assert.DoesNotContain(1L, store.AccountIds);
        Assert.DoesNotContain(1L, store.RunOwners);
        Assert.All(store.EventRunTokens, t => Assert.Contains(t, store.RunTokens));
        Assert.NotNull((await server.CallAsync("/save", token: bob)).Body!["snapshot"]);
        Assert.Equal(new[] { "KeepBob" }, (await store.LeaderboardAsync(10)).Select(e => e.Player));
        Assert.True(store.MemoryKeys.ToHashSet().SetEquals(["a2", "g0123abcd"]));
    }

    [Fact]
    public async Task FullSizeRunReportFits()
    {
        await using var server = await TestServer.StartAsync();
        var (_, run) = await server.CallAsync("/runs/start", O("""{"suit": "mint", "client": "web", "guest_id": "0123abcd"}"""));
        server.Store!.Clock += 240;
        var body = GameServiceTests.EndBody((string)run!["run_token"]!);
        body["events"] = new JsonArray(Enumerable.Range(0, GameRules.MaxEvents)
            .Select(i => (JsonNode?)new JsonObject { ["t"] = i * 0.8, ["event"] = "enter_room", ["room"] = "engineering", ["objective"] = "open_compartment" })
            .ToArray());
        Assert.True(body.ToJsonString().Length > 8192);
        var (status, data) = await server.CallAsync("/runs/end", body);
        Assert.Equal((200, "Guest0123", 1L), (status, (string)data!["player"]!, (long)data["best"]!["rank"]!));
        Assert.Equal(GameRules.MaxEvents, server.Store.EventRunTokens.Count);
    }

    [Fact]
    public async Task EachCrewmateHasItsOwnMemory()
    {
        var options = new BackendOptions { GeminiKeys = ["k"] }; // live mode, no voice
        await using var server = await TestServer.StartAsync(options: options);
        server.Generator.Answer = (_, turns) =>
        {
            var said = JsonNode.Parse(turns[^1].Text.Split("Johnny says: ")[^1])!.GetValue<string>();
            var note = said.Contains("samples") ? ", \"remember\": \"Johnny wants to save the samples\"" : "";
            return $"{{\"line\": {JsonValue.Create("Copy that: " + said).ToJsonString()}, \"action\": \"none\"{note}}}";
        };

        async Task Talk(string npc, string message, string guest = "beef0001")
        {
            var body = new JsonObject
            {
                ["npc_id"] = npc, ["state_version"] = 1, ["message"] = message, ["objective"] = "Clear the doorway.",
                ["flags"] = new JsonObject(), ["history"] = new JsonArray(), ["guest_id"] = guest,
                ["available_actions"] = O("""{"none": "Answer.", "light_on": "Turn on your flashlight."}"""),
            };
            var (status, data) = await server.CallAsync("/escape/talk", body, client: guest); // separate rate-limit buckets
            Assert.Equal(200, status);
            Assert.Null(data!["_remember"]); // the internal field never reaches the game
        }

        string Seen(int call) => string.Join(" ", server.Generator.Calls[call].Turns.Select(t => t.Text));

        await Talk("mara", "I want to save the samples");
        await Talk("ivo", "turn your flashlight on");
        await Talk("mara", "what do you remember?");
        Assert.Contains("I want to save the samples", Seen(2));        // Aaron remembers his own conversation
        Assert.DoesNotContain("turn your flashlight on", Seen(2));     // ...but not what Johnny told Dhan
        Assert.Contains("Johnny wants to save the samples", server.Generator.Calls[2].Turns[^1].Text);
        await Talk("ivo", "what do you remember?");
        Assert.Contains("turn your flashlight on", Seen(3));
        Assert.DoesNotContain("samples", Seen(3));                     // Dhan doesn't know Aaron's notes
        await Talk("mara", "hello", guest: "cafe0002");
        Assert.DoesNotContain("samples", Seen(4));                     // another player starts fresh
    }

    [Fact]
    public async Task SavedMemoryIsAuthoritativeAndNeverWrittenSeparately()
    {
        var options = new BackendOptions { GeminiKeys = ["k"] };
        await using var server = await TestServer.StartAsync(options: options);
        server.Generator.Answer = (_, _) => """{"line": "Understood.", "action": "none", "remember": "Johnny prefers repairs"}""";
        // Even an older playthrough under the same identity can't leak in.
        await server.Store!.NpcRememberAsync("gbeef0001", "mara", [new MemoryRow("note", null, "OLD GAME SECRET")]);
        var rowsBefore = server.Store.MemoryRowCount;

        var body = O("""
            {"npc_id": "mara", "state_version": 1, "message": "What do you remember?", "objective": "Clear the doorway.",
             "flags": {}, "guest_id": "beef0001", "history": [], "memory_notes": [], "available_actions": {"none": "Answer."}}
            """);
        var (status, result) = await server.CallAsync("/escape/talk", body.DeepClone());
        Assert.Equal(200, status);
        Assert.Equal("Johnny prefers repairs", (string)result!["memory_note"]!);
        Assert.DoesNotContain("OLD GAME SECRET", string.Join(" ", server.Generator.Calls[^1].Turns.Select(t => t.Text)));

        body["memory_notes"] = new JsonArray("Johnny prefers repairs");
        body["history"] = JsonNode.Parse("""[{"role": "player", "text": "Please repair engineering"}]""");
        Assert.Equal(200, (await server.CallAsync("/escape/talk", body.DeepClone())).Status);
        var seen = string.Join(" ", server.Generator.Calls[^1].Turns.Select(t => t.Text));
        Assert.Contains("Johnny prefers repairs", seen);
        Assert.Contains("Please repair engineering", seen);

        body["memory_notes"] = new JsonArray();
        body["history"] = new JsonArray();
        Assert.Equal(200, (await server.CallAsync("/escape/talk", body.DeepClone())).Status);
        Assert.DoesNotContain("Johnny prefers repairs", string.Join(" ", server.Generator.Calls[^1].Turns.Select(t => t.Text)));

        body["memory_notes"] = new JsonArray(new string('x', 121));
        Assert.Equal(400, (await server.CallAsync("/escape/talk", body.DeepClone())).Status);
        Assert.Equal(rowsBefore, server.Store.MemoryRowCount); // replies never wrote memory on their own
    }

    [Fact]
    public async Task OfflineDatabaseIs503()
    {
        await using var server = await TestServer.StartAsync(database: false);
        var (status, body) = await server.CallAsync("/leaderboard");
        Assert.Equal((503, "db_unavailable"), (status, (string)body!["error"]!));
    }

    [Fact]
    public async Task AuthIsRateLimited()
    {
        await using var server = await TestServer.StartAsync();
        var codes = new List<int>();
        for (var i = 0; i < 8; i++)
            codes.Add((await server.CallAsync("/auth/login", O("""{"username": "x_y_z", "password": "password123"}"""))).Status);
        Assert.Contains(429, codes);
    }
}
