using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Back2Earth.Backend.Game;

/// <summary>
/// The account, run, save and leaderboard endpoints (server/game_db.py Service).
/// Each method returns a <see cref="Reply"/>; storage failures surface as
/// <see cref="GameDbException"/> and the HTTP layer answers 503.
/// </summary>
public sealed class GameService(IGameStore store, Func<double>? monotonicSeconds = null, ILeaderboardCache? board = null)
{
    private readonly object _gate = new();
    // Without a cache given (tests), concurrent reads still share one query but nothing is kept.
    private readonly ILeaderboardCache _board = board ?? new LocalLeaderboardCache(TimeSpan.Zero);
    private readonly Dictionary<string, (int Fails, double Until)> _fails = []; // lower(username) -> lockout state
    private readonly Func<double> _now = monotonicSeconds ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);

    public IGameStore Store => store;

    // --- Login lockout (per username, in this process) ------------------------------------

    private double LockedFor(string key)
    {
        lock (_gate)
            return _fails.TryGetValue(key, out var state) ? Math.Max(0, state.Until - _now()) : 0;
    }

    private void NoteFail(string key)
    {
        lock (_gate)
        {
            if (_fails.Count > 10000)
                _fails.Clear();
            var (fails, until) = _fails.GetValueOrDefault(key);
            fails++;
            _fails[key] = fails >= GameRules.LoginMaxFails ? (0, _now() + GameRules.LoginLockSeconds) : (fails, until);
        }
    }

    private void ClearFails(string key)
    {
        lock (_gate) _fails.Remove(key);
    }

    private Task<Account?> AccountAsync(string token) =>
        token.Length > 0 ? store.AccountByTokenAsync(token) : Task.FromResult<Account?>(null);

    private static JsonObject? Best(BestTime? best) => best?.ToJson();

    /// <summary>Whose memory a crew chat uses: the logged-in account, else the device's guest id.</summary>
    public async Task<string?> NpcPlayerKeyAsync(string token, JsonNode? guestId)
    {
        if (await AccountAsync(token) is { } account)
            return GameRules.PlayerKey(account.Id, null);
        return J.IsString(guestId, out var g) && GameRules.GuestRe().IsMatch(g) ? GameRules.PlayerKey(null, g) : null;
    }

    // --- Endpoints -----------------------------------------------------------------------

    public async Task<Reply> RegisterAsync(JsonNode? data)
    {
        if (data is not JsonObject obj)
            return Reply.Error(400, "invalid", "Bad request");
        var problem = GameRules.CheckUsername(obj["username"]);
        if (problem.Length == 0) problem = GameRules.CheckPassword(obj["password"]);
        if (problem.Length > 0)
            return Reply.Error(400, "invalid", problem);
        var username = (string)obj["username"]!;
        var id = await store.CreateAccountAsync(username, GameRules.HashPassword((string)obj["password"]!));
        if (id is null)
            return Reply.Error(409, "taken", "That username is taken");
        return Reply.Ok(new JsonObject { ["username"] = username, ["token"] = await store.CreateSessionAsync(id.Value) });
    }

    public async Task<Reply> LoginAsync(JsonNode? data)
    {
        if (data is not JsonObject obj || !J.IsString(obj["username"], out var rawName)
            || !J.IsString(obj["password"], out var password) || J.Len(password) > GameRules.MaxPassword)
            return Reply.Error(400, "invalid", "Enter a username and password");
        var username = rawName.Trim();
        var key = username.ToLowerInvariant();
        var wait = LockedFor(key);
        if (wait > 0)
        {
            var reply = Reply.Error(429, "locked", $"Too many tries. Wait {(int)wait + 1} s");
            reply.Body["retry_after"] = (int)wait + 1;
            return reply;
        }
        var row = GameRules.UsernameRe().IsMatch(username) ? await store.AccountByNameAsync(username) : null;
        // Always run scrypt, so an unknown name takes as long as a wrong password.
        var ok = GameRules.VerifyPassword(password, row?.PasswordHash ?? GameRules.DummyHash.Value) && row is not null;
        if (!ok)
        {
            NoteFail(key);
            return Reply.Error(401, "wrong", "Wrong username or password");
        }
        ClearFails(key);
        return Reply.Ok(new JsonObject { ["username"] = row!.Username, ["token"] = await store.CreateSessionAsync(row.Id) });
    }

    public async Task<Reply> LogoutAsync(string token)
    {
        if (token.Length > 0)
            await store.DeleteSessionAsync(token);
        return Reply.Ok(new JsonObject { ["ok"] = true });
    }

    public async Task<Reply> DeleteAccountAsync(JsonNode? data, string token)
    {
        var account = await AccountAsync(token);
        if (account is null)
            return Reply.Error(401, "not_logged_in", "Sign in again to delete your account.");
        if (data is not JsonObject obj || !J.IsBool(obj["confirm"], out var confirm) || !confirm
            || !J.IsString(obj["password"], out var password) || J.Len(password) is < 8 or > GameRules.MaxPassword)
            return Reply.Error(400, "invalid", "Enter your password to confirm permanent deletion.");
        var key = account.Username.ToLowerInvariant();
        var wait = LockedFor(key);
        if (wait > 0)
            return Reply.Error(429, "locked", $"Too many tries. Wait {(int)wait + 1} s");
        var row = await store.AccountByNameAsync(account.Username);
        if (row is null || row.Id != account.Id || !GameRules.VerifyPassword(password, row.PasswordHash))
        {
            NoteFail(key);
            return Reply.Error(401, "wrong", "Incorrect password. Your account has not been deleted.");
        }
        await store.DeleteAccountAsync(account.Id);
        await _board.InvalidateAsync();
        ClearFails(key);
        return Reply.Ok(new JsonObject { ["ok"] = true });
    }

    public async Task<Reply> MeAsync(string token)
    {
        var account = await AccountAsync(token);
        if (account is null)
            return Reply.Error(401, "not_logged_in");
        return Reply.Ok(new JsonObject
        {
            ["username"] = account.Username,
            ["best"] = Best(await store.BestForAsync(GameRules.PlayerKey(account.Id, null))),
        });
    }

    public async Task<Reply> LoadSaveAsync(string token)
    {
        var account = await AccountAsync(token);
        if (account is null)
            return Reply.Error(401, "not_logged_in", "Sign in to load your cloud save.");
        return Reply.Ok(await store.LoadSaveAsync(account.Id));
    }

    public async Task<Reply> WriteSaveAsync(JsonNode? data, string token, bool delete = false)
    {
        var account = await AccountAsync(token);
        if (account is null)
            return Reply.Error(401, "not_logged_in", "Sign in to save your game.");
        if (data is not JsonObject obj)
            return Reply.Error(400, "invalid_save");
        // Python: isinstance(revision, int), so 1.0 is refused here (unlike most fields).
        if (!J.IsIntegerLiteral(obj["revision"], out var revision) || revision is < 0 or > 9007199254740992L)
            return Reply.Error(400, "invalid_revision");
        var snapshot = delete ? null : obj["snapshot"];
        if (!delete && !SaveGames.Valid(snapshot))
            return Reply.Error(400, "invalid_save", "This checkpoint is not compatible with the game.");
        var result = await store.WriteSaveAsync(account.Id, snapshot, revision);
        if (result is null)
            return Reply.Error(409, "save_conflict", "The cloud save changed on another device.");
        result["ok"] = true;
        return Reply.Ok(result);
    }

    public async Task<Reply> StartRunAsync(JsonNode? data, string token)
    {
        var obj = data as JsonObject ?? new JsonObject();
        var suit = GameRules.Short(obj, "suit");
        var client = GameRules.Short(obj, "client");
        if (suit is null || client is null)
            return Reply.Error(400, "invalid", "bad suit or client");
        string? guestId = null;
        if (obj["guest_id"] is not null)
        {
            if (!J.IsString(obj["guest_id"], out var g) || !GameRules.GuestRe().IsMatch(g))
                return Reply.Error(400, "invalid", "bad guest_id");
            guestId = g;
        }
        var account = await AccountAsync(token);
        var runToken = GameRules.NewToken(24);
        await store.StartRunAsync(runToken, account?.Id, guestId, suit, client);
        var name = account?.Username ?? (guestId is null ? null : GameRules.GuestName(guestId));
        return Reply.Ok(new JsonObject { ["run_token"] = runToken, ["username"] = account?.Username, ["player"] = name });
    }

    public async Task<Reply> EndRunAsync(JsonNode? data)
    {
        var (run, reason) = GameRules.ValidateRunEnd(data);
        if (run is null)
            return Reply.Error(400, "invalid", reason);
        var info = await store.RunInfoAsync(run.RunToken);
        if (info is null)
            return Reply.Error(404, "unknown_run");
        if (info.Ended)
            return Reply.Error(409, "already_ended");
        // Time comes from the server clock (start -> end); the client can't send its own.
        if (info.AgeSeconds > GameRules.MaxRunSeconds)
            return Reply.Error(400, "too_old");
        if (run.Outcome == "won" && info.AgeSeconds < GameRules.MinWinSeconds)
            return Reply.Error(400, "implausible", "That was faster than possible");
        if (!await store.FinishRunAsync(run, Math.Round(info.AgeSeconds, 2)))
            return Reply.Error(409, "already_ended");
        BestTime? best = null;
        if (run.Outcome == "won")
        {
            await _board.InvalidateAsync(); // only wins can change the board
            best = await store.BestForAsync(GameRules.PlayerKey(info.AccountId, info.GuestId));
        }
        return Reply.Ok(new JsonObject
        {
            ["outcome"] = run.Outcome,
            ["duration_s"] = Math.Round(info.AgeSeconds, 1),
            ["saved_to_account"] = info.AccountId is not null,
            ["best"] = Best(best),
            ["player"] = best?.Player,
        });
    }

    public async Task<Reply> ClaimRunAsync(JsonNode? data, string token)
    {
        var account = await AccountAsync(token);
        if (account is null)
            return Reply.Error(401, "not_logged_in");
        if (data is not JsonObject obj || !J.IsString(obj["run_token"], out var runToken) || !GameRules.RunTokenRe().IsMatch(runToken))
            return Reply.Error(400, "invalid", "bad run_token");
        if (!await store.ClaimRunAsync(runToken, account.Id))
            return Reply.Error(409, "cannot_claim", "This run can't be saved any more");
        await _board.InvalidateAsync(); // a claimed win moves from the guest name to the username
        return Reply.Ok(new JsonObject
        {
            ["username"] = account.Username,
            ["best"] = Best(await store.BestForAsync(GameRules.PlayerKey(account.Id, null))),
        });
    }

    public async Task<Reply> LeaderboardAsync(int limit, string token)
    {
        var top = await _board.GetAsync(() => store.LeaderboardAsync(ILeaderboardCache.Top));
        var entries = top.Take(Math.Clamp(limit, 1, ILeaderboardCache.Top));
        JsonObject? me = null;
        if (await AccountAsync(token) is { } account)
        {
            me = new JsonObject
            {
                ["username"] = account.Username,
                ["best"] = Best(await store.BestForAsync(GameRules.PlayerKey(account.Id, null))),
            };
        }
        var list = new JsonArray();
        foreach (var e in entries)
            list.Add(new JsonObject { ["rank"] = e.Rank, ["player"] = e.Player, ["seconds"] = e.Seconds });
        return Reply.Ok(new JsonObject { ["entries"] = list, ["me"] = me });
    }
}
