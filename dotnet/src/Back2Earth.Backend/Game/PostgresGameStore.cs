using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace Back2Earth.Backend.Game;

/// <summary>
/// All SQL lives here (schema: server/schema.sql, shared with the Python server).
/// Uses Npgsql's connection pool, so requests no longer queue behind one shared
/// connection as they did in Python; a broken pooled connection is retried once.
/// </summary>
public sealed class PostgresGameStore : IGameStore, IAsyncDisposable
{
    private const string ClaimWindow = "1 hour";
    private readonly NpgsqlDataSource _db;

    public PostgresGameStore(string databaseUrl)
    {
        _db = NpgsqlDataSource.Create(ToConnectionString(databaseUrl));
    }

    /// <summary>
    /// postgres://user:pass@host:port/db?sslmode=require (what Tiger Cloud hands out)
    /// to Npgsql's keyword form. Keyword strings pass through unchanged.
    /// </summary>
    public static string ToConnectionString(string url)
    {
        if (!url.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
            return url;

        var uri = new Uri(url);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
            Timeout = 5,          // like psycopg's connect_timeout=5
            CommandTimeout = 15,
        };
        if (uri.UserInfo.Length > 0)
        {
            var colon = uri.UserInfo.IndexOf(':');
            builder.Username = Uri.UnescapeDataString(colon < 0 ? uri.UserInfo : uri.UserInfo[..colon]);
            if (colon >= 0)
                builder.Password = Uri.UnescapeDataString(uri.UserInfo[(colon + 1)..]);
        }
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0) continue;
            var key = Uri.UnescapeDataString(pair[..eq]);
            var value = Uri.UnescapeDataString(pair[(eq + 1)..]);
            if (key == "sslmode")
            {
                builder.SslMode = value switch
                {
                    "disable" => SslMode.Disable,
                    "allow" => SslMode.Allow,
                    "prefer" => SslMode.Prefer,
                    "require" => SslMode.Require,
                    "verify-ca" => SslMode.VerifyCA,
                    "verify-full" => SslMode.VerifyFull,
                    _ => throw new ArgumentException($"unknown sslmode '{value}'"),
                };
            }
        }
        return builder.ConnectionString;
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();

    // --- Plumbing ------------------------------------------------------------------------

    private async Task<T> RunAsync<T>(Func<NpgsqlConnection, Task<T>> work)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var conn = await _db.OpenConnectionAsync();
                return await work(conn);
            }
            catch (NpgsqlException ex) when (ex.IsTransient && attempt == 1)
            {
                // A pooled connection the server dropped: one more try on a fresh one.
            }
            catch (NpgsqlException ex)
            {
                throw new GameDbException(ex.Message, ex);
            }
            catch (TimeoutException ex)
            {
                throw new GameDbException(ex.Message, ex);
            }
        }
    }

    private Task RunAsync(Func<NpgsqlConnection, Task> work) =>
        RunAsync<bool>(async conn => { await work(conn); return true; });

    private static NpgsqlCommand Cmd(NpgsqlConnection conn, string sql, params object?[] args)
    {
        var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args)
            cmd.Parameters.Add(arg is NpgsqlParameter p ? p : new NpgsqlParameter { Value = arg ?? DBNull.Value });
        return cmd;
    }

    /// <summary>A typed parameter, needed when the value may be null.</summary>
    private static NpgsqlParameter P(NpgsqlDbType type, object? value) =>
        new() { NpgsqlDbType = type, Value = value ?? DBNull.Value };

    private static async Task<int> ExecAsync(NpgsqlConnection conn, string sql, params object?[] args)
    {
        await using var cmd = Cmd(conn, sql, args);
        return await cmd.ExecuteNonQueryAsync();
    }

    // --- Accounts and sessions -----------------------------------------------------------

    public Task<long?> CreateAccountAsync(string username, string passwordHash) => RunAsync<long?>(async conn =>
    {
        try
        {
            await using var cmd = Cmd(conn, "INSERT INTO accounts (username, password_hash) VALUES ($1, $2) RETURNING id",
                username, passwordHash);
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return null;
        }
    });

    public Task<AccountRow?> AccountByNameAsync(string username) => RunAsync<AccountRow?>(async conn =>
    {
        await using var cmd = Cmd(conn, "SELECT id, username, password_hash FROM accounts WHERE lower(username) = lower($1)", username);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new AccountRow(r.GetInt64(0), r.GetString(1), r.GetString(2)) : null;
    });

    public Task<string> CreateSessionAsync(long accountId) => RunAsync(async conn =>
    {
        var token = GameRules.NewToken(32);
        await ExecAsync(conn, "INSERT INTO sessions (token_hash, account_id, expires_at) VALUES ($1, $2, now() + make_interval(days => $3))",
            GameRules.TokenHash(token), accountId, GameRules.SessionDays);
        return token;
    });

    public Task<Account?> AccountByTokenAsync(string token) => RunAsync<Account?>(async conn =>
    {
        await using var cmd = Cmd(conn, "SELECT a.id, a.username FROM sessions s JOIN accounts a ON a.id = s.account_id " +
                                        "WHERE s.token_hash = $1 AND s.expires_at > now()", GameRules.TokenHash(token));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new Account(r.GetInt64(0), r.GetString(1)) : null;
    });

    public Task DeleteSessionAsync(string token) =>
        RunAsync(conn => ExecAsync(conn, "DELETE FROM sessions WHERE token_hash = $1", GameRules.TokenHash(token)));

    public Task DeleteAccountAsync(long accountId) => RunAsync(async conn =>
    {
        await using var tx = await conn.BeginTransactionAsync();
        // Lock the account row first, to serialize against inserts that reference it.
        await ExecAsync(conn, "SELECT id FROM accounts WHERE id = $1 FOR UPDATE", accountId);
        await ExecAsync(conn, "DELETE FROM events WHERE run_token IN (SELECT run_token FROM runs WHERE account_id = $1)", accountId);
        await ExecAsync(conn, "DELETE FROM runs WHERE account_id = $1", accountId);
        await ExecAsync(conn, "DELETE FROM npc_memory WHERE player_key = $1", GameRules.PlayerKey(accountId, null));
        await ExecAsync(conn, "DELETE FROM accounts WHERE id = $1", accountId); // sessions and saves cascade
        await tx.CommitAsync();
    });

    // --- Cloud saves ---------------------------------------------------------------------

    public Task<JsonObject> LoadSaveAsync(long accountId) => RunAsync(async conn =>
    {
        await using var cmd = Cmd(conn, "SELECT snapshot::text, revision, extract(epoch FROM updated_at)::float8 FROM game_saves WHERE account_id = $1", accountId);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync())
            return new JsonObject { ["snapshot"] = null, ["revision"] = 0L, ["updated_at"] = null };
        return new JsonObject
        {
            ["snapshot"] = r.IsDBNull(0) ? null : JsonNode.Parse(r.GetString(0)),
            ["revision"] = r.GetInt64(1),
            ["updated_at"] = r.GetDouble(2),
        };
    });

    public Task<JsonObject?> WriteSaveAsync(long accountId, JsonNode? snapshot, long revision) => RunAsync<JsonObject?>(async conn =>
    {
        // Revision 0 creates; otherwise the stored revision must match. Tombstones (NULL
        // snapshots) keep their revision, so a stale offline device can't resurrect a deleted save.
        await using var cmd = Cmd(conn,
            "INSERT INTO game_saves (account_id, snapshot, revision) SELECT $1, $2::jsonb, 1 " +
            "WHERE $3 = 0 OR EXISTS (SELECT 1 FROM game_saves WHERE account_id = $1) " +
            "ON CONFLICT (account_id) DO UPDATE SET snapshot = EXCLUDED.snapshot, revision = game_saves.revision + 1, updated_at = now() " +
            "WHERE game_saves.revision = $3 RETURNING revision, extract(epoch FROM updated_at)::float8",
            accountId, P(NpgsqlDbType.Text, snapshot?.ToJsonString()), revision);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new JsonObject { ["revision"] = r.GetInt64(0), ["updated_at"] = r.GetDouble(1) } : null;
    });

    // --- Runs ----------------------------------------------------------------------------

    public Task StartRunAsync(string runToken, long? accountId, string? guestId, string suit, string client) =>
        RunAsync(conn => ExecAsync(conn,
            "INSERT INTO runs (run_token, account_id, guest_id, suit, client) VALUES ($1, $2, $3, $4, $5)",
            runToken, P(NpgsqlDbType.Bigint, accountId), P(NpgsqlDbType.Text, guestId),
            P(NpgsqlDbType.Text, suit.Length > 0 ? suit : null), P(NpgsqlDbType.Text, client.Length > 0 ? client : null)));

    public Task<RunInfo?> RunInfoAsync(string runToken) => RunAsync<RunInfo?>(async conn =>
    {
        await using var cmd = Cmd(conn, "SELECT extract(epoch FROM now() - started_at)::float8, ended_at IS NOT NULL, " +
                                        "account_id, guest_id FROM runs WHERE run_token = $1", runToken);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync())
            return null;
        return new RunInfo(r.GetDouble(0), r.GetBoolean(1),
            r.IsDBNull(2) ? null : r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3));
    });

    /// <summary>
    /// One transaction and one commit for the whole report, in two round trips (the
    /// batch, with BEGIN in front, then COMMIT). Before, it took two transactions and
    /// one INSERT per event. The batch runs three statements:
    ///   1. lock the run while it is still open, so a second /runs/end for the same
    ///      run waits here and then finds it ended;
    ///   2. insert all events in one statement (unnest over arrays), only if the run
    ///      is still open, timed from its start;
    ///   3. end the run. Its row count says whether this call ended it.
    /// If the run was already ended, 2 and 3 touch nothing.
    /// </summary>
    public Task<bool> FinishRunAsync(RunEnd run, double durationSeconds) => RunAsync(async conn =>
    {
        await using var tx = await conn.BeginTransactionAsync();
        await using var batch = new NpgsqlBatch(conn, tx);

        var lockRun = new NpgsqlBatchCommand("SELECT 1 FROM runs WHERE run_token = $1 AND ended_at IS NULL FOR UPDATE");
        lockRun.Parameters.Add(new NpgsqlParameter { Value = run.RunToken });
        batch.BatchCommands.Add(lockRun);

        if (run.Events.Count > 0)
        {
            var events = new NpgsqlBatchCommand(
                "INSERT INTO events (time, run_token, event, room, objective) " +
                "SELECT r.started_at + make_interval(secs => e.t), r.run_token, e.event, e.room, e.objective " +
                "FROM runs r CROSS JOIN unnest($2::float8[], $3::text[], $4::text[], $5::text[]) AS e(t, event, room, objective) " +
                "WHERE r.run_token = $1 AND r.ended_at IS NULL");
            events.Parameters.Add(new NpgsqlParameter { Value = run.RunToken });
            events.Parameters.Add(new NpgsqlParameter<double[]>
                { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Double, TypedValue = [.. run.Events.Select(e => e.T)] });
            events.Parameters.Add(TextArray(run.Events.Select(e => (string?)e.Event)));
            events.Parameters.Add(TextArray(run.Events.Select(e => e.Room)));
            events.Parameters.Add(TextArray(run.Events.Select(e => e.Objective)));
            batch.BatchCommands.Add(events);
        }

        var end = new NpgsqlBatchCommand(
            "UPDATE runs SET ended_at = now(), outcome = $1, duration_s = $2, time_left_s = $3, debris_hits = $4, " +
            "boots_uses = $5, npc_messages = $6, objectives_done = $7 WHERE run_token = $8 AND ended_at IS NULL");
        foreach (var value in new object[] { run.Outcome, durationSeconds, run.TimeLeftS, (int)run.DebrisHits,
                     (int)run.BootsUses, (int)run.NpcMessages, (int)run.ObjectivesDone, run.RunToken })
            end.Parameters.Add(new NpgsqlParameter { Value = value });
        batch.BatchCommands.Add(end);

        await batch.ExecuteNonQueryAsync();
        var ended = end.RecordsAffected == 1;
        await tx.CommitAsync();
        return ended;
    });

    /// <summary>A text[] parameter; null elements are sent as SQL NULL.</summary>
    private static NpgsqlParameter TextArray(IEnumerable<string?> values) =>
        new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = values.ToArray() };

    public Task<bool> ClaimRunAsync(string runToken, long accountId) => RunAsync(async conn =>
        await ExecAsync(conn,
            "UPDATE runs SET account_id = $1 WHERE run_token = $2 AND account_id IS NULL " +
            $"AND ended_at IS NOT NULL AND ended_at > now() - interval '{ClaimWindow}'",
            accountId, runToken) == 1);

    // --- Leaderboard ---------------------------------------------------------------------

    public Task<IReadOnlyList<BestTime>> LeaderboardAsync(int limit) => RunAsync<IReadOnlyList<BestTime>>(async conn =>
    {
        await using var cmd = Cmd(conn, "SELECT rank, player, seconds::float8 FROM leaderboard ORDER BY rank LIMIT $1", limit);
        await using var r = await cmd.ExecuteReaderAsync();
        var rows = new List<BestTime>();
        while (await r.ReadAsync())
            rows.Add(new BestTime(r.GetInt64(0), r.GetString(1), r.GetDouble(2)));
        return rows;
    });

    public Task<BestTime?> BestForAsync(string? playerKey)
    {
        if (playerKey is null)
            return Task.FromResult<BestTime?>(null);
        return RunAsync<BestTime?>(async conn =>
        {
            await using var cmd = Cmd(conn, "SELECT rank, player, seconds::float8 FROM leaderboard WHERE player_key = $1", playerKey);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? new BestTime(r.GetInt64(0), r.GetString(1), r.GetDouble(2)) : null;
        });
    }

    // --- Crew memory (one crewmate, one player) ------------------------------------------

    public Task<EscapeDialogue.Memory> NpcMemoryAsync(string playerKey, string npcId,
        int turns = GameRules.MemoryTurns, int notes = GameRules.MemoryNotes) => RunAsync(async conn =>
    {
        var turnRows = new List<(string Role, string Text)>();
        await using (var cmd = Cmd(conn, "SELECT role, text FROM npc_memory WHERE player_key = $1 AND npc_id = $2 AND kind = 'turn' " +
                                         "ORDER BY created_at DESC, id DESC LIMIT $3", playerKey, npcId, turns))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                turnRows.Add((r.IsDBNull(0) ? "npc" : r.GetString(0), r.GetString(1)));

        var noteRows = new List<string>();
        await using (var cmd = Cmd(conn, "SELECT text FROM npc_memory WHERE player_key = $1 AND npc_id = $2 AND kind = 'note' " +
                                         "ORDER BY created_at DESC, id DESC LIMIT $3", playerKey, npcId, notes))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                noteRows.Add(r.GetString(0));

        turnRows.Reverse(); // oldest first
        noteRows.Reverse();
        return new EscapeDialogue.Memory(turnRows, noteRows);
    });

    public Task NpcRememberAsync(string playerKey, string npcId, IReadOnlyList<MemoryRow> rows)
    {
        if (rows.Count == 0)
            return Task.CompletedTask;
        return RunAsync(async conn =>
        {
            await using var batch = new NpgsqlBatch(conn);
            foreach (var row in rows)
            {
                var insert = new NpgsqlBatchCommand("INSERT INTO npc_memory (player_key, npc_id, kind, role, text) VALUES ($1, $2, $3, $4, $5)");
                insert.Parameters.Add(new NpgsqlParameter { Value = playerKey });
                insert.Parameters.Add(new NpgsqlParameter { Value = npcId });
                insert.Parameters.Add(new NpgsqlParameter { Value = row.Kind });
                insert.Parameters.Add(P(NpgsqlDbType.Text, row.Role));
                insert.Parameters.Add(new NpgsqlParameter { Value = J.Head(row.Text, 500) });
                batch.BatchCommands.Add(insert);
            }
            // Keep only the newest turns and notes per player + crewmate.
            foreach (var (kind, keep) in new[] { ("turn", GameRules.MemoryKeepTurns), ("note", GameRules.MemoryKeepNotes) })
            {
                var trim = new NpgsqlBatchCommand(
                    "DELETE FROM npc_memory WHERE id IN (SELECT id FROM npc_memory WHERE player_key = $1 AND " +
                    "npc_id = $2 AND kind = $3 ORDER BY created_at DESC, id DESC OFFSET $4)");
                trim.Parameters.Add(new NpgsqlParameter { Value = playerKey });
                trim.Parameters.Add(new NpgsqlParameter { Value = npcId });
                trim.Parameters.Add(new NpgsqlParameter { Value = kind });
                trim.Parameters.Add(new NpgsqlParameter { Value = keep });
                batch.BatchCommands.Add(trim);
            }
            await batch.ExecuteNonQueryAsync();
        });
    }
}
