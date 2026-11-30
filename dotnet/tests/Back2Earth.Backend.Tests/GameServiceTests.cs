using System.Text.Json.Nodes;
using Back2Earth.Backend.Game;

namespace Back2Earth.Backend.Tests;

public class GameServiceTests
{
    private readonly InMemoryGameStore _store = new();
    private readonly GameService _svc;

    public GameServiceTests() => _svc = new GameService(_store);

    internal static JsonObject EndBody(string runToken, string outcome = "won") => Fixtures.Obj($$"""
        {"run_token": "{{runToken}}", "outcome": "{{outcome}}", "time_left_s": 120.5, "debris_hits": 2,
         "boots_uses": 4, "npc_messages": 1, "objectives_done": 6,
         "events": [{"t": 3.5, "event": "debris_hit", "room": "cargo", "objective": "open_compartment"}]}
        """);

    private Task<Reply> Register(string name = "Kien", string password = "password123") =>
        _svc.RegisterAsync(new JsonObject { ["username"] = name, ["password"] = password });

    private async Task<string> Token(string name = "Kien") => (string)(await Register(name)).Body["token"]!;

    private async Task<string> StartRun(string json = "{}", string token = "") =>
        (string)(await _svc.StartRunAsync(Fixtures.Obj(json), token)).Body["run_token"]!;

    private static List<(string Player, double Seconds)> Entries(Reply board) =>
        board.Body["entries"]!.AsArray().Select(e => ((string)e!["player"]!, (double)e["seconds"]!)).ToList();

    [Fact]
    public async Task RegisterAndLogin()
    {
        var reply = await Register();
        Assert.Equal((200, "Kien"), (reply.Status, (string)reply.Body["username"]!));
        Assert.False(string.IsNullOrEmpty((string?)reply.Body["token"]));
        Assert.Equal(409, (await Register("kien")).Status); // case-insensitive unique
        Assert.Equal(400, (await Register("ok_name", "short")).Status);

        var login = await _svc.LoginAsync(Fixtures.Obj("""{"username": "KIEN", "password": "password123"}"""));
        Assert.Equal((200, "Kien"), (login.Status, (string)login.Body["username"]!));
        Assert.Equal(401, (await _svc.LoginAsync(Fixtures.Obj("""{"username": "Kien", "password": "nope-nope"}"""))).Status);
        Assert.Equal(401, (await _svc.LoginAsync(Fixtures.Obj("""{"username": "nobody", "password": "password123"}"""))).Status);
    }

    [Fact]
    public async Task LoginLockout()
    {
        var now = 0.0;
        var svc = new GameService(_store, () => now);
        await svc.RegisterAsync(Fixtures.Obj("""{"username": "Kien", "password": "password123"}"""));
        for (var i = 0; i < GameRules.LoginMaxFails; i++)
            Assert.Equal(401, (await svc.LoginAsync(Fixtures.Obj("""{"username": "Kien", "password": "wrong-pass"}"""))).Status);
        var locked = await svc.LoginAsync(Fixtures.Obj("""{"username": "Kien", "password": "password123"}"""));
        Assert.Equal(429, locked.Status); // locked even with the right password
        Assert.True((int)locked.Body["retry_after"]! > 0);
        now += GameRules.LoginLockSeconds + 1;
        Assert.Equal(200, (await svc.LoginAsync(Fixtures.Obj("""{"username": "Kien", "password": "password123"}"""))).Status);
    }

    [Fact]
    public async Task GuestWinThenClaim()
    {
        var start = await _svc.StartRunAsync(Fixtures.Obj("""{"suit": "hazard", "client": "web", "guest_id": "a3f9c2d1e0"}"""), "");
        Assert.Equal("GuestA3F9", (string)start.Body["player"]!);
        var rt = (string)start.Body["run_token"]!;
        _store.Clock += 95;
        var end = await _svc.EndRunAsync(EndBody(rt));
        Assert.Equal(200, end.Status);
        Assert.Equal((95.0, false, "GuestA3F9"), ((double)end.Body["duration_s"]!, (bool)end.Body["saved_to_account"]!, (string)end.Body["player"]!));
        Assert.Equal(new[] { ("GuestA3F9", 95.0) }, Entries(await _svc.LeaderboardAsync(10, "")));

        var token = await Token();
        var claim = await _svc.ClaimRunAsync(Fixtures.Obj($$"""{"run_token": "{{rt}}"}"""), token);
        Assert.Equal(200, claim.Status);
        Assert.Equal("""{"rank":1,"seconds":95,"player":"Kien"}""", claim.Body["best"]!.ToJsonString());
        Assert.Equal(409, (await _svc.ClaimRunAsync(Fixtures.Obj($$"""{"run_token": "{{rt}}"}"""), token)).Status); // claim once

        var board = await _svc.LeaderboardAsync(10, token);
        Assert.Equal(new[] { ("Kien", 95.0) }, Entries(board)); // moved to the username
        Assert.Equal(1, (long)board.Body["me"]!["best"]!["rank"]!);
    }

    [Fact]
    public async Task GuestBestTimePerDevice()
    {
        foreach (var secs in new[] { 120, 90, 200 })
        {
            var rt = await StartRun("""{"guest_id": "beef0001"}""");
            _store.Clock += secs;
            await _svc.EndRunAsync(EndBody(rt));
        }
        var other = await StartRun("""{"guest_id": "cafe0002"}""");
        _store.Clock += 100;
        await _svc.EndRunAsync(EndBody(other));
        var anonymous = await StartRun(); // no guest id at all: stats only
        _store.Clock += 50;
        Assert.Null((await _svc.EndRunAsync(EndBody(anonymous))).Body["best"]);

        Assert.Equal(new[] { ("GuestBEEF", 90.0), ("GuestCAFE", 100.0) }, Entries(await _svc.LeaderboardAsync(10, "")));
    }

    [Fact]
    public async Task BadGuestId() =>
        Assert.Equal(400, (await _svc.StartRunAsync(Fixtures.Obj("""{"guest_id": "BAD ID!"}"""), "")).Status);

    [Fact]
    public async Task LoggedInRunsKeepOneBestTimePerPlayer()
    {
        var a = await Token("Alice");
        var b = await Token("Bob_2");
        foreach (var (token, secs) in new[] { (a, 120), (b, 80), (a, 70), (a, 300) })
        {
            var rt = await StartRun("{}", token);
            _store.Clock += secs;
            Assert.Equal(200, (await _svc.EndRunAsync(EndBody(rt))).Status);
        }
        Assert.Equal(new[] { ("Alice", 70.0), ("Bob_2", 80.0) }, Entries(await _svc.LeaderboardAsync(10, "")));
    }

    [Fact]
    public async Task AntiCheat()
    {
        var rt = await StartRun();
        _store.Clock += 5;
        Assert.Equal("implausible", (string)(await _svc.EndRunAsync(EndBody(rt))).Body["error"]!); // a 5 s win
        Assert.Equal(200, (await _svc.EndRunAsync(EndBody(rt, "lost"))).Status);              // losing fast is fine
        Assert.Equal(409, (await _svc.EndRunAsync(EndBody(rt))).Status);                       // a run ends once
        Assert.Equal(404, (await _svc.EndRunAsync(EndBody(new string('x', 32)))).Status);      // unknown run
    }

    [Fact]
    public async Task FastRealRunIsAccepted()
    {
        var rt = await StartRun("""{"guest_id": "speed001"}""");
        _store.Clock += 22;
        var end = await _svc.EndRunAsync(EndBody(rt));
        Assert.Equal((200, 22.0, "GuestSPEE"), (end.Status, (double)end.Body["duration_s"]!, (string)end.Body["player"]!));
    }

    [Fact]
    public async Task TimeComesFromTheServerClock()
    {
        var rt = await StartRun();
        _store.Clock += 200;
        var body = EndBody(rt);
        body["duration_s"] = 1;
        body["time_left_s"] = 359;
        Assert.Equal(200.0, (double)(await _svc.EndRunAsync(body)).Body["duration_s"]!);
    }

    [Fact]
    public async Task ClaimNeedsLoginAndAFinishedRun()
    {
        var rt = await StartRun();
        var token = await Token();
        var claim = Fixtures.Obj($$"""{"run_token": "{{rt}}"}""");
        Assert.Equal(401, (await _svc.ClaimRunAsync(claim, "")).Status);
        Assert.Equal(409, (await _svc.ClaimRunAsync(claim, token)).Status);
    }

    [Fact]
    public async Task Logout()
    {
        var token = await Token();
        Assert.Equal(200, (await _svc.MeAsync(token)).Status);
        await _svc.LogoutAsync(token);
        Assert.Equal(401, (await _svc.MeAsync(token)).Status);
    }

    [Fact]
    public async Task SaveRevisionMustBeAnIntegerLiteral()
    {
        var token = await Token();
        var reply = await _svc.WriteSaveAsync(Fixtures.Obj("""{"snapshot": null, "revision": 1.0}"""), token, delete: true);
        Assert.Equal("invalid_revision", (string)reply.Body["error"]!); // as in Python: isinstance(revision, int)
    }
}
