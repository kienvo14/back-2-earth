using System.Text.Json.Nodes;

namespace Back2Earth.Backend.Game;

/// <summary>
/// Everything the game rules need from storage. <see cref="PostgresGameStore"/> is
/// the real one; <see cref="InMemoryGameStore"/> backs tests and the local dev API.
/// Methods may throw <see cref="GameDbException"/>.
/// </summary>
public interface IGameStore
{
    /// <summary>New account id, or null if the username is taken (case-insensitive).</summary>
    Task<long?> CreateAccountAsync(string username, string passwordHash);
    Task<AccountRow?> AccountByNameAsync(string username);
    Task<string> CreateSessionAsync(long accountId);
    /// <summary>The account for a live session, or null.</summary>
    Task<Account?> AccountByTokenAsync(string token);
    Task DeleteSessionAsync(string token);
    /// <summary>Removes runs, their events, crew memory, saves, sessions and the account, atomically.</summary>
    Task DeleteAccountAsync(long accountId);

    /// <summary>{"snapshot", "revision", "updated_at"}; revision 0 and null snapshot if none.</summary>
    Task<JsonObject> LoadSaveAsync(long accountId);
    /// <summary>{"revision", "updated_at"}, or null on a revision conflict. A null snapshot is a deletion tombstone.</summary>
    Task<JsonObject?> WriteSaveAsync(long accountId, JsonNode? snapshot, long revision);

    Task StartRunAsync(string runToken, long? accountId, string? guestId, string suit, string client);
    /// <summary>Age by the server clock, whether it ended, and who played it; null if unknown.</summary>
    Task<RunInfo?> RunInfoAsync(string runToken);
    /// <summary>True if this call ended the run (each run ends once).</summary>
    Task<bool> FinishRunAsync(RunEnd run, double durationSeconds);
    Task AddEventsAsync(string runToken, IReadOnlyList<RunEvent> events);
    /// <summary>Moves a guest run finished within the last hour to the account. True if it did.</summary>
    Task<bool> ClaimRunAsync(string runToken, long accountId);

    Task<IReadOnlyList<BestTime>> LeaderboardAsync(int limit);
    /// <summary>A player's best time and rank, or null if not in the top 100.</summary>
    Task<BestTime?> BestForAsync(string? playerKey);

    Task<EscapeDialogue.Memory> NpcMemoryAsync(string playerKey, string npcId,
        int turns = GameRules.MemoryTurns, int notes = GameRules.MemoryNotes);
    Task NpcRememberAsync(string playerKey, string npcId, IReadOnlyList<MemoryRow> rows);
}

/// <summary>Same behaviour as the Postgres store, in memory. <see cref="Clock"/> is the server time in seconds.</summary>
public sealed class InMemoryGameStore : IGameStore
{
    private sealed class Run
    {
        public long? AccountId;
        public string? GuestId;
        public double Start;
        public double? End;
        public string? Outcome;
        public double? Duration;
    }

    private readonly object _gate = new();
    private readonly Dictionary<long, (string Username, string Hash)> _accounts = [];
    private readonly Dictionary<string, long> _sessions = [];
    private readonly Dictionary<string, Run> _runs = [];
    private readonly List<(string RunToken, RunEvent Event)> _events = [];
    private readonly Dictionary<long, (JsonNode? Snapshot, long Revision, double UpdatedAt)> _saves = [];
    private readonly List<(string Key, string NpcId, MemoryRow Row)> _memory = [];

    public double Clock { get; set; } = 1000.0;

    // Read-only views for tests.
    public IReadOnlyCollection<long> AccountIds { get { lock (_gate) return [.. _accounts.Keys]; } }
    public IReadOnlyCollection<long> SaveOwners { get { lock (_gate) return [.. _saves.Keys]; } }
    public IReadOnlyList<string> EventRunTokens { get { lock (_gate) return [.. _events.Select(e => e.RunToken)]; } }
    public IReadOnlyList<long?> RunOwners { get { lock (_gate) return [.. _runs.Values.Select(r => r.AccountId)]; } }
    public IReadOnlyCollection<string> RunTokens { get { lock (_gate) return [.. _runs.Keys]; } }
    public IReadOnlyCollection<string> MemoryKeys { get { lock (_gate) return [.. _memory.Select(m => m.Key).Distinct()]; } }
    public int MemoryRowCount { get { lock (_gate) return _memory.Count; } }

    public Task<long?> CreateAccountAsync(string username, string passwordHash)
    {
        lock (_gate)
        {
            if (_accounts.Values.Any(a => a.Username.Equals(username, StringComparison.OrdinalIgnoreCase)))
                return Task.FromResult<long?>(null);
            var id = _accounts.Count == 0 ? 1 : _accounts.Keys.Max() + 1;
            _accounts[id] = (username, passwordHash);
            return Task.FromResult<long?>(id);
        }
    }

    public Task<AccountRow?> AccountByNameAsync(string username)
    {
        lock (_gate)
        {
            foreach (var (id, a) in _accounts)
                if (a.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<AccountRow?>(new AccountRow(id, a.Username, a.Hash));
            return Task.FromResult<AccountRow?>(null);
        }
    }

    public Task<string> CreateSessionAsync(long accountId)
    {
        var token = GameRules.NewToken(32);
        lock (_gate) _sessions[token] = accountId;
        return Task.FromResult(token);
    }

    public Task<Account?> AccountByTokenAsync(string token)
    {
        lock (_gate)
        {
            return Task.FromResult(_sessions.TryGetValue(token, out var id) && _accounts.TryGetValue(id, out var a)
                ? new Account(id, a.Username)
                : null);
        }
    }

    public Task DeleteSessionAsync(string token)
    {
        lock (_gate) _sessions.Remove(token);
        return Task.CompletedTask;
    }

    public Task DeleteAccountAsync(long accountId)
    {
        lock (_gate)
        {
            var owned = _runs.Where(kv => kv.Value.AccountId == accountId).Select(kv => kv.Key).ToHashSet();
            _events.RemoveAll(e => owned.Contains(e.RunToken));
            foreach (var token in owned) _runs.Remove(token);
            var key = GameRules.PlayerKey(accountId, null);
            _memory.RemoveAll(m => m.Key == key);
            _saves.Remove(accountId);
            foreach (var token in _sessions.Where(kv => kv.Value == accountId).Select(kv => kv.Key).ToList())
                _sessions.Remove(token);
            _accounts.Remove(accountId);
        }
        return Task.CompletedTask;
    }

    public Task<JsonObject> LoadSaveAsync(long accountId)
    {
        lock (_gate)
        {
            if (!_saves.TryGetValue(accountId, out var save))
                return Task.FromResult(new JsonObject { ["snapshot"] = null, ["revision"] = 0L, ["updated_at"] = null });
            return Task.FromResult(new JsonObject
            {
                ["snapshot"] = save.Snapshot?.DeepClone(),
                ["revision"] = save.Revision,
                ["updated_at"] = save.UpdatedAt,
            });
        }
    }

    public Task<JsonObject?> WriteSaveAsync(long accountId, JsonNode? snapshot, long revision)
    {
        lock (_gate)
        {
            var current = _saves.TryGetValue(accountId, out var save) ? save.Revision : 0;
            if (current != revision)
                return Task.FromResult<JsonObject?>(null);
            _saves[accountId] = (snapshot?.DeepClone(), revision + 1, Clock);
            return Task.FromResult<JsonObject?>(new JsonObject { ["revision"] = revision + 1, ["updated_at"] = Clock });
        }
    }

    public Task StartRunAsync(string runToken, long? accountId, string? guestId, string suit, string client)
    {
        lock (_gate) _runs[runToken] = new Run { AccountId = accountId, GuestId = guestId, Start = Clock };
        return Task.CompletedTask;
    }

    public Task<RunInfo?> RunInfoAsync(string runToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_runs.TryGetValue(runToken, out var r)
                ? new RunInfo(Clock - r.Start, r.End is not null, r.AccountId, r.GuestId)
                : null);
        }
    }

    public Task<bool> FinishRunAsync(RunEnd run, double durationSeconds)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(run.RunToken, out var r) || r.End is not null)
                return Task.FromResult(false);
            r.End = Clock;
            r.Outcome = run.Outcome;
            r.Duration = durationSeconds;
            return Task.FromResult(true);
        }
    }

    public Task AddEventsAsync(string runToken, IReadOnlyList<RunEvent> events)
    {
        lock (_gate) _events.AddRange(events.Select(e => (runToken, e)));
        return Task.CompletedTask;
    }

    public Task<bool> ClaimRunAsync(string runToken, long accountId)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(runToken, out var r) || r.AccountId is not null || r.End is null || Clock - r.End > 3600)
                return Task.FromResult(false);
            r.AccountId = accountId;
            return Task.FromResult(true);
        }
    }

    private List<(string Key, BestTime Best)> Board()
    {
        var best = new Dictionary<string, (double Duration, string Name)>();
        foreach (var r in _runs.Values)
        {
            var key = GameRules.PlayerKey(r.AccountId, r.GuestId);
            if (r.Outcome != "won" || key is null || r.Duration is not { } duration)
                continue;
            var name = r.AccountId is { } id ? _accounts[id].Username : GameRules.GuestName(r.GuestId!);
            if (!best.TryGetValue(key, out var current) || duration < current.Duration)
                best[key] = (duration, name);
        }
        return best.OrderBy(kv => kv.Value.Duration)
            .Select((kv, i) => (kv.Key, new BestTime(i + 1, kv.Value.Name, Math.Round(kv.Value.Duration, 1))))
            .ToList();
    }

    public Task<IReadOnlyList<BestTime>> LeaderboardAsync(int limit)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<BestTime>>(Board().Take(limit).Select(b => b.Best).ToList());
    }

    public Task<BestTime?> BestForAsync(string? playerKey)
    {
        lock (_gate)
        {
            if (playerKey is null) return Task.FromResult<BestTime?>(null);
            foreach (var (key, best) in Board())
                if (key == playerKey) return Task.FromResult<BestTime?>(best);
            return Task.FromResult<BestTime?>(null);
        }
    }

    public Task<EscapeDialogue.Memory> NpcMemoryAsync(string playerKey, string npcId,
        int turns = GameRules.MemoryTurns, int notes = GameRules.MemoryNotes)
    {
        lock (_gate)
        {
            var rows = _memory.Where(m => m.Key == playerKey && m.NpcId == npcId).Select(m => m.Row).ToList();
            var t = rows.Where(r => r.Kind == "turn").Select(r => (r.Role!, r.Text)).TakeLast(turns).ToList();
            var n = rows.Where(r => r.Kind == "note").Select(r => r.Text).TakeLast(notes).ToList();
            return Task.FromResult(new EscapeDialogue.Memory(t, n));
        }
    }

    public Task NpcRememberAsync(string playerKey, string npcId, IReadOnlyList<MemoryRow> rows)
    {
        lock (_gate) _memory.AddRange(rows.Select(r => (playerKey, npcId, r)));
        return Task.CompletedTask;
    }
}
