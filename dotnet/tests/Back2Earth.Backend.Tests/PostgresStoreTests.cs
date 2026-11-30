using System.Text.Json.Nodes;
using Back2Earth.Backend.Game;
using Npgsql;

namespace Back2Earth.Backend.Tests;

/// <summary>Runs only when TEST_DATABASE_URL points at a disposable Postgres + TimescaleDB (CI starts one).</summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEST_DATABASE_URL")))
            Skip = "TEST_DATABASE_URL is not set";
    }
}

/// <summary>Applies server/schema.sql once, the same file production uses.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public PostgresGameStore? Store { get; private set; }
    public string Url { get; } = Environment.GetEnvironmentVariable("TEST_DATABASE_URL") ?? "";

    public async Task InitializeAsync()
    {
        if (Url.Length == 0) return;
        await using var conn = new NpgsqlConnection(PostgresGameStore.ToConnectionString(Url));
        await conn.OpenAsync();
        await using (var ext = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS timescaledb", conn))
            await ext.ExecuteNonQueryAsync();
        var schema = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "sql", "schema.sql"));
        await using (var cmd = new NpgsqlCommand(schema, conn))
            await cmd.ExecuteNonQueryAsync();
        Store = new PostgresGameStore(Url);
    }

    public async Task DisposeAsync()
    {
        if (Store is not null) await Store.DisposeAsync();
    }
}

public class PostgresStoreTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private PostgresGameStore Store => db.Store!;

    // Every test uses fresh names so runs never collide with each other or earlier CI runs.
    private static string Name() => "t" + Guid.NewGuid().ToString("N")[..12];
    private static string Guest() => Guid.NewGuid().ToString("N")[..12];

    private async Task BackdateRunAsync(string runToken, double seconds)
    {
        await using var conn = new NpgsqlConnection(PostgresGameStore.ToConnectionString(db.Url));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("UPDATE runs SET started_at = now() - make_interval(secs => $1) WHERE run_token = $2", conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = seconds });
        cmd.Parameters.Add(new NpgsqlParameter { Value = runToken });
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> EventCountAsync(string runToken)
    {
        await using var conn = new NpgsqlConnection(PostgresGameStore.ToConnectionString(db.Url));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM events WHERE run_token = $1", conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = runToken });
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [PostgresFact]
    public async Task ConcurrentReportsEndARunOnceWithOneSetOfEvents()
    {
        var token = GameRules.NewToken(24);
        await Store.StartRunAsync(token, null, Guest(), "", "");
        var events = Enumerable.Range(0, 20).Select(i => new RunEvent(i * 0.25, "enter_room", i % 2 == 0 ? "cargo" : null, null)).ToList();
        var run = new RunEnd(token, "lost", 0, 0, 0, 0, 10, events);
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Store.FinishRunAsync(run, 30)));
        Assert.Single(results, ended => ended);
        Assert.Equal(20, await EventCountAsync(token));
    }

    [Fact]
    public void ConvertsDatabaseUrls()
    {
        var cs = new NpgsqlConnectionStringBuilder(PostgresGameStore.ToConnectionString(
            "postgres://tsdbadmin:p%40ss@db.example.com:31234/tsdb?sslmode=require"));
        Assert.Equal(("db.example.com", 31234, "tsdb", "tsdbadmin", "p@ss", SslMode.Require),
            (cs.Host, cs.Port, cs.Database, cs.Username, cs.Password, cs.SslMode));
        Assert.Equal("Host=x", PostgresGameStore.ToConnectionString("Host=x"));
    }

    [PostgresFact]
    public async Task AccountsAreCaseInsensitiveUniqueAndSessionsWork()
    {
        var name = Name();
        var id = await Store.CreateAccountAsync(name, "hash");
        Assert.NotNull(id);
        Assert.Null(await Store.CreateAccountAsync(name.ToUpperInvariant(), "hash"));
        Assert.Equal(id, (await Store.AccountByNameAsync(name.ToUpperInvariant()))!.Id);

        var token = await Store.CreateSessionAsync(id!.Value);
        Assert.Equal(new Account(id.Value, name), await Store.AccountByTokenAsync(token));
        await Store.DeleteSessionAsync(token);
        Assert.Null(await Store.AccountByTokenAsync(token));
    }

    [PostgresFact]
    public async Task RunsFeedTheLeaderboardViewWithGuestNames()
    {
        var guest = Guest();
        var token = GameRules.NewToken(24);
        await Store.StartRunAsync(token, null, guest, "mint", "web");
        await BackdateRunAsync(token, 0.5); // the leaderboard keeps the top 100, so be fast enough to place

        var info = await Store.RunInfoAsync(token);
        Assert.False(info!.Ended);
        Assert.Equal(guest, info.GuestId);
        var run = new RunEnd(token, "won", 1, 2, 3, 4, 100,
            [new RunEvent(1.5, "enter_room", "engineering", null), new RunEvent(2.0, "debris_hit", null, "x")]);
        Assert.True(await Store.FinishRunAsync(run, 0.5));
        Assert.Equal(2, await EventCountAsync(token));
        Assert.False(await Store.FinishRunAsync(run, 0.5)); // each run ends once...
        Assert.Equal(2, await EventCountAsync(token));      // ...and a second report adds no events

        var best = await Store.BestForAsync(GameRules.PlayerKey(null, guest));
        Assert.NotNull(best);
        Assert.Equal(GameRules.GuestName(guest), best!.Player);
        Assert.Equal(0.5, best.Seconds);
        Assert.Contains(await Store.LeaderboardAsync(100), e => e.Player == best.Player);
    }

    [PostgresFact]
    public async Task GuestRunsCanBeClaimedOnceAfterFinishing()
    {
        var id = (await Store.CreateAccountAsync(Name(), "hash"))!.Value;
        var token = GameRules.NewToken(24);
        await Store.StartRunAsync(token, null, Guest(), "", "");
        Assert.False(await Store.ClaimRunAsync(token, id)); // not finished yet
        await Store.FinishRunAsync(new RunEnd(token, "lost", 0, 0, 0, 0, 0, []), 30);
        Assert.True(await Store.ClaimRunAsync(token, id));
        Assert.False(await Store.ClaimRunAsync(token, id));
        Assert.Equal(id, (await Store.RunInfoAsync(token))!.AccountId);
    }

    [PostgresFact]
    public async Task SaveRevisionsAndTombstones()
    {
        var id = (await Store.CreateAccountAsync(Name(), "hash"))!.Value;
        var snapshot = Fixtures.Load("checkpoint.json");
        Assert.Equal(0, (long)(await Store.LoadSaveAsync(id))["revision"]!);

        var first = await Store.WriteSaveAsync(id, snapshot, 0);
        Assert.Equal(1, (long)first!["revision"]!);
        Assert.Null(await Store.WriteSaveAsync(id, snapshot, 0)); // stale revision
        var loaded = await Store.LoadSaveAsync(id);
        Assert.True(JsonNode.DeepEquals(snapshot, loaded["snapshot"]));

        Assert.Equal(2, (long)(await Store.WriteSaveAsync(id, null, 1))!["revision"]!); // delete = tombstone
        Assert.Null((await Store.LoadSaveAsync(id))["snapshot"]);
        Assert.Null(await Store.WriteSaveAsync(id, snapshot, 1)); // can't resurrect from an old revision
        Assert.NotNull(await Store.WriteSaveAsync(id, snapshot, 2));
    }

    [PostgresFact]
    public async Task CrewMemoryIsOldestFirstAndTrimmed()
    {
        var key = "g" + Guest();
        var rows = Enumerable.Range(0, GameRules.MemoryKeepTurns + 5)
            .Select(i => new MemoryRow("turn", i % 2 == 0 ? "player" : "npc", $"turn {i}"))
            .Append(new MemoryRow("note", null, "Johnny wants to save the samples"))
            .ToList();
        await Store.NpcRememberAsync(key, "mara", rows);

        var memory = await Store.NpcMemoryAsync(key, "mara");
        Assert.Equal(GameRules.MemoryTurns, memory.Turns.Count);
        Assert.Equal($"turn {GameRules.MemoryKeepTurns + 4}", memory.Turns[^1].Text); // newest last
        Assert.Equal(new[] { "Johnny wants to save the samples" }, memory.Notes);
        Assert.Empty((await Store.NpcMemoryAsync(key, "ivo")).Turns); // crewmates don't share

        var all = await Store.NpcMemoryAsync(key, "mara", turns: 1000);
        Assert.Equal(GameRules.MemoryKeepTurns, all.Turns.Count); // older turns were trimmed
    }

    [PostgresFact]
    public async Task DeletingAnAccountRemovesItsDataOnly()
    {
        var id = (await Store.CreateAccountAsync(Name(), "hash"))!.Value;
        var session = await Store.CreateSessionAsync(id);
        await Store.WriteSaveAsync(id, Fixtures.Load("checkpoint.json"), 0);
        var token = GameRules.NewToken(24);
        await Store.StartRunAsync(token, id, null, "", "");
        await Store.NpcRememberAsync(GameRules.PlayerKey(id, null)!, "mara", [new MemoryRow("note", null, "secret")]);
        var otherKey = "g" + Guest();
        await Store.NpcRememberAsync(otherKey, "mara", [new MemoryRow("note", null, "keep me")]);

        await Store.DeleteAccountAsync(id);

        Assert.Null(await Store.AccountByTokenAsync(session));
        Assert.Null(await Store.RunInfoAsync(token));
        Assert.Equal(0, (long)(await Store.LoadSaveAsync(id))["revision"]!);
        Assert.Empty((await Store.NpcMemoryAsync(GameRules.PlayerKey(id, null)!, "mara")).Notes);
        Assert.Single((await Store.NpcMemoryAsync(otherKey, "mara")).Notes);
    }

    [PostgresFact]
    public async Task ServiceRunsEndToEndOnPostgres()
    {
        var svc = new GameService(Store);
        var name = Name();
        var register = await svc.RegisterAsync(new JsonObject { ["username"] = name, ["password"] = "password123" });
        Assert.Equal(200, register.Status);
        var login = await svc.LoginAsync(new JsonObject { ["username"] = name.ToUpperInvariant(), ["password"] = "password123" });
        Assert.Equal(200, login.Status);
        Assert.Equal(name, (string)(await svc.MeAsync((string)login.Body["token"]!)).Body["username"]!);
    }
}
