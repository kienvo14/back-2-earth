using System.Net;
using System.Text.Json.Nodes;
using Back2Earth.Backend;
using Microsoft.Extensions.Logging.Abstractions;

namespace Back2Earth.Backend.Tests;

public class CompanionValidationTests
{
    internal const string Valid = """
        {"run_id": 1042, "state_version": 3, "event_id": "help#4", "room_id": "cargo",
         "objective_id": "open_compartment", "time_band": "ok", "inventory": [],
         "recent_event": "help", "boots_use_count": 2,
         "canonical_hint": "Wait for a DOWN surge to slide it onto the pressure plate."}
        """;

    internal const string NpcValid = """
        {"npc_id": "crewmate", "run_id": 1042, "message": "  do you have any   instructions? ",
         "history": [{"role": "player", "text": "hi"}, {"role": "npc", "text": "Hey. Stay close."}],
         "objective_id": "start_evacuation", "canonical_hint": "Use the cockpit terminal (E).",
         "room_id": "cockpit", "time_band": "not_started"}
        """;

    private static JsonObject With(string json, string key, JsonNode? value)
    {
        var obj = Fixtures.Obj(json);
        obj[key] = value;
        return obj;
    }

    [Fact]
    public void AcceptsValidSnapshotAndFloatIdsFromGodot()
    {
        Assert.NotNull(Companion.ValidateSnapshot(Fixtures.Obj(Valid)).Snapshot);
        Assert.NotNull(Companion.ValidateSnapshot(With(Valid, "run_id", 1042.0)).Snapshot);
    }

    [Fact]
    public void RejectsMissingFieldsWrongTypesAndNonObjects()
    {
        var missing = Fixtures.Obj(Valid);
        missing.Remove("canonical_hint");
        Assert.Equal("missing field: canonical_hint", Companion.ValidateSnapshot(missing).Reason);

        foreach (var (key, value) in new (string, JsonNode?)[]
                 { ("run_id", "x"), ("run_id", 1.5), ("run_id", true), ("inventory", "core"), ("inventory", new JsonArray(1)), ("event_id", 3) })
            Assert.True(Companion.ValidateSnapshot(With(Valid, key, value)).Snapshot is null, key);

        Assert.Null(Companion.ValidateSnapshot(new JsonArray(1, 2)).Snapshot);
    }

    [Fact]
    public void CleanLineStripsMarkupAndQuotes() =>
        Assert.Equal("Hello there you", Companion.CleanLine("  \"**Hello**  [b]there[/b] <i>you</i>\"  "));

    [Fact]
    public void CleanLineCapsLengthOnAWordBoundary()
    {
        var line = Companion.CleanLine(string.Concat(Enumerable.Repeat("word ", 100)));
        Assert.True(line.Length <= Companion.MaxLine);
        Assert.EndsWith("…", line);
    }

    [Fact]
    public void NpcRequestIsTrimmed()
    {
        var (request, reason) = Companion.ValidateNpcRequest(Fixtures.Obj(NpcValid));
        Assert.True(request is not null, reason);
        Assert.Equal("do you have any instructions?", request!.Message);
    }

    [Fact]
    public void RejectsBadNpcRequests()
    {
        var cases = new (string, JsonNode?)[]
        {
            ("npc_id", "pirate"), ("run_id", "1"), ("message", ""), ("message", new string('x', 201)), ("message", 5),
            ("history", "hi"), ("history", JsonNode.Parse("""[{"role": "system", "text": "x"}]""")),
            ("history", new JsonArray(Enumerable.Range(0, 9).Select(_ => (JsonNode?)Fixtures.Obj("""{"role": "player", "text": "x"}""")).ToArray())),
        };
        foreach (var (key, value) in cases)
            Assert.True(Companion.ValidateNpcRequest(With(NpcValid, key, value)).Request is null, key);
    }
}

public class LimitsTests
{
    [Fact]
    public void DailyCaps()
    {
        var limits = new Limits(textCallsPerDay: 1, ttsCharsPerDay: 10);
        Assert.True(limits.SpendTextCall());
        Assert.False(limits.SpendTextCall());
        Assert.True(limits.SpendTts(10));
        Assert.False(limits.SpendTts(1));
    }

    [Fact]
    public void CapsResetAtUtcMidnight()
    {
        var day = new DateTime(2026, 11, 29, 23, 59, 0, DateTimeKind.Utc);
        var limits = new Limits(1, 10, utcNow: () => day);
        Assert.True(limits.SpendTextCall());
        Assert.False(limits.SpendTextCall());
        day = day.AddMinutes(2);
        Assert.True(limits.SpendTextCall());
    }

    [Fact]
    public void TokenBucketPerClientRefillsOverTime()
    {
        var now = 0.0;
        var limits = new Limits(10, 10, monotonicSeconds: () => now);
        var burst = Limits.DefaultBuckets["npc"].Burst;
        for (var i = 0; i < burst; i++)
            Assert.Equal(0.0, limits.Allow("npc", "1.2.3.4"));
        Assert.True(limits.Allow("npc", "1.2.3.4") > 0);
        Assert.Equal(0.0, limits.Allow("npc", "5.6.7.8")); // other clients are separate
        now += Limits.DefaultBuckets["npc"].Per;
        Assert.Equal(0.0, limits.Allow("npc", "1.2.3.4")); // one token back
    }
}

public class ModelClientTests
{
    private static ModelClient Client(StubHandler handler, params string[] keys) => new(
        new HttpClient(handler),
        new BackendOptions { GeminiKeys = [.. keys] },
        new Limits(100, 100),
        NullLogger<ModelClient>.Instance);

    [Fact]
    public async Task GeminiRequestShape()
    {
        var handler = new StubHandler((_, _) => StubHandler.Json(HttpStatusCode.OK,
            """{"candidates": [{"content": {"parts": [{"text": "thinking...", "thought": true}, {"text": "Terminal first, then power."}]}}]}"""));
        var text = await Client(handler, "test-key").GenerateAsync("sys",
            [new("user", "a"), new("user", "b"), new("model", "c"), new("user", "d")], 50, TimeSpan.FromSeconds(1));

        Assert.Equal("Terminal first, then power.", text); // thought parts are dropped
        var (request, body) = handler.Requests.Single();
        Assert.Contains("gemini-3.5-flash-lite", request.RequestUri!.ToString());
        Assert.Equal("test-key", request.Headers.GetValues("x-goog-api-key").Single());
        var sent = JsonNode.Parse(body)!;
        var roles = sent["contents"]!.AsArray().Select(c => (string)c!["role"]!).ToList();
        Assert.Equal(new[] { "user", "model", "user" }, roles); // same-role turns are merged
        Assert.Equal("a\nb", (string)sent["contents"]![0]!["parts"]![0]!["text"]!);
        Assert.Equal("sys", (string)sent["systemInstruction"]!["parts"]![0]!["text"]!);
    }

    [Fact]
    public async Task KeysTakeTurnsAndRateLimitedKeysRest()
    {
        var used = new List<string>();
        var handler = new StubHandler((request, _) =>
        {
            var key = request.Headers.GetValues("x-goog-api-key").Single();
            used.Add(key);
            return key == "k2"
                ? StubHandler.Json(HttpStatusCode.TooManyRequests, "{}")
                : StubHandler.Json(HttpStatusCode.OK, $$"""{"ok": "{{key}}"}""");
        });
        var client = Client(handler, "k1", "k2", "k3");
        async Task<string> Post() => (string)(await client.GeminiPostAsync("http://x/", new JsonObject(), default))["ok"]!;

        Assert.Equal("k1", await Post());
        Assert.Equal("k3", await Post()); // k2 is rate-limited: the next key answers
        Assert.Equal("k3", await Post());
        used.Clear();
        Assert.Equal("k1", await Post());
        Assert.DoesNotContain("k2", used); // a resting key isn't tried again straight away
    }

    [Fact]
    public async Task AllKeysLimitedThrows()
    {
        var handler = new StubHandler((_, _) => StubHandler.Json(HttpStatusCode.TooManyRequests, "{}"));
        var ex = await Assert.ThrowsAsync<ProviderHttpException>(() => Client(handler, "k1", "k2").GeminiPostAsync("http://x/", new JsonObject(), default));
        Assert.Equal(HttpStatusCode.TooManyRequests, ex.Status);
    }

    [Fact]
    public async Task DailyBudgetStopsCallsBeforeTheyCostMoney()
    {
        var handler = new StubHandler((_, _) => throw new Xunit.Sdk.XunitException("should not be called"));
        var client = new ModelClient(new HttpClient(handler), new BackendOptions { GeminiKeys = ["k"] }, new Limits(0, 0),
            NullLogger<ModelClient>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GenerateAsync("s", [new("user", "x")], 10, TimeSpan.FromSeconds(1)));
    }
}

public class AudioStoreTests
{
    [Fact]
    public async Task SynthesizesOnceAndEvictsTheOldest()
    {
        var voice = new FakeVoice();
        var store = new AudioStore(2, voice, "eleven_flash_v2_5");
        var key = store.Register("voice", "Hello there.");
        Assert.Matches("^[0-9a-f]{20}$", key);
        Assert.Equal("ID3"u8.ToArray(), (await store.GetMp3Async(key))![..3]);
        await store.GetMp3Async(key);
        Assert.Equal(new[] { "Hello there." }, voice.Spoken); // cached after the first request
        Assert.Null(await store.GetMp3Async(new string('0', 20))); // unknown ids are refused
        store.Register("voice", "b");
        store.Register("voice", "c");
        Assert.Null(await store.GetMp3Async(key)); // oldest line evicted
    }

    [Fact]
    public void LineIdsMatchThePythonServer()
    {
        // sha256("voice|eleven_flash_v2_5|Hello there.")[:20], as companion_server.py computes it.
        var store = new AudioStore(2, new FakeVoice(), "eleven_flash_v2_5");
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            "voice|eleven_flash_v2_5|Hello there."u8))[..20];
        Assert.Equal(expected, store.LineId("voice", "Hello there."));
    }
}
