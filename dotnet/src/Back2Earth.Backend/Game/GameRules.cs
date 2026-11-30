using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Back2Earth.Backend.Game;

/// <summary>The database is unreachable or refused the query. The HTTP layer answers 503.</summary>
public sealed class GameDbException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record Account(long Id, string Username);
public sealed record AccountRow(long Id, string Username, string PasswordHash);
public sealed record RunInfo(double AgeSeconds, bool Ended, long? AccountId, string? GuestId);
public sealed record RunEvent(double T, string Event, string? Room, string? Objective);
public sealed record RunEnd(string RunToken, string Outcome, long DebrisHits, long BootsUses, long NpcMessages,
    long ObjectivesDone, double TimeLeftS, IReadOnlyList<RunEvent> Events);
public sealed record BestTime(long Rank, string Player, double Seconds)
{
    public JsonObject ToJson() => new() { ["rank"] = Rank, ["seconds"] = Seconds, ["player"] = Player };
}
public sealed record MemoryRow(string Kind, string? Role, string Text);

/// <summary>
/// Pure rules from server/game_db.py. Playing needs no account; guest wins show as
/// "Guest" + 4 characters. Passwords are scrypt hashes in the same format Python
/// writes, so existing accounts keep working.
/// </summary>
public static partial class GameRules
{
    public const int MinPassword = 8, MaxPassword = 128;
    /// <summary>A real win crosses four rooms and waits for a DOWN surge; fast players can do it in ~20 s.</summary>
    public const double MinWinSeconds = 12.0;
    public const double MaxRunSeconds = 3 * 3600.0;
    public const int SessionDays = 30;
    public const int MaxEvents = 300;
    public const int LoginMaxFails = 5;
    public const double LoginLockSeconds = 300;
    public const int MemoryTurns = 8, MemoryNotes = 12;
    public const int MemoryKeepTurns = 60, MemoryKeepNotes = 20;
    public static readonly string[] Outcomes = ["won", "lost", "quit"];

    private static readonly HashSet<string> Reserved =
        ["admin", "administrator", "guest", "anonymous", "echo", "crewmate", "system", "moderator", "root", "back2earth"];
    // Shown publicly on the leaderboard, so refuse names containing these.
    private static readonly string[] BlockedParts =
        ["fuck", "shit", "bitch", "cunt", "nigg", "fag", "rape", "nazi", "hitler", "whore",
         "slut", "porn", "dick", "pussy", "cock", "penis", "vagina", "retard", "kys"];

    private const int ScryptN = 1 << 14, ScryptR = 8, ScryptP = 1;

    [GeneratedRegex(@"^[A-Za-z0-9_]{3,16}\z")] public static partial Regex UsernameRe();
    [GeneratedRegex(@"^[a-z0-9_]{1,32}\z")] private static partial Regex EventRe();
    [GeneratedRegex(@"^[a-z0-9_]{0,32}\z")] private static partial Regex ShortRe();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{20,64}\z")] public static partial Regex RunTokenRe();
    [GeneratedRegex(@"^[a-z0-9]{8,32}\z")] public static partial Regex GuestRe();

    /// <summary>Checked when the username doesn't exist, so a wrong name takes as long as a wrong password.</summary>
    public static readonly Lazy<string> DummyHash = new(() => HashPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(8))));

    /// <summary>"" if allowed, else a message for the player.</summary>
    public static string CheckUsername(JsonNode? name)
    {
        if (!J.IsString(name, out var s) || !UsernameRe().IsMatch(s))
            return "Username: 3-16 letters, numbers or _";
        var low = s.ToLowerInvariant();
        if (Reserved.Contains(low) || BlockedParts.Any(low.Contains))
            return "That username isn't allowed";
        return "";
    }

    public static string CheckPassword(JsonNode? password) =>
        J.IsString(password, out var s) && J.Len(s) is >= MinPassword and <= MaxPassword
            ? ""
            : $"Password: at least {MinPassword} characters";

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var digest = Scrypt.DeriveKey(Encoding.UTF8.GetBytes(password), salt, ScryptN, ScryptR, ScryptP, 32);
        return string.Create(CultureInfo.InvariantCulture,
            $"scrypt${ScryptN}${ScryptR}${ScryptP}${Convert.ToBase64String(salt)}${Convert.ToBase64String(digest)}");
    }

    public static bool VerifyPassword(string password, string stored)
    {
        try
        {
            var parts = stored.Split('$');
            if (parts.Length != 6 || parts[0] != "scrypt")
                return false;
            var n = int.Parse(parts[1], CultureInfo.InvariantCulture);
            var r = int.Parse(parts[2], CultureInfo.InvariantCulture);
            var p = int.Parse(parts[3], CultureInfo.InvariantCulture);
            var salt = Convert.FromBase64String(parts[4]);
            var expected = Convert.FromBase64String(parts[5]);
            var got = Scrypt.DeriveKey(Encoding.UTF8.GetBytes(password), salt, n, r, p, expected.Length);
            return CryptographicOperations.FixedTimeEquals(got, expected);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>secrets.token_urlsafe(n): n random bytes, base64url without padding.</summary>
    public static string NewToken(int bytes) => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(bytes));

    public static string TokenHash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Matches the leaderboard view: Guest + first 4 characters, upper case.</summary>
    public static string GuestName(string guestId) => "Guest" + guestId[..Math.Min(4, guestId.Length)].ToUpperInvariant();

    /// <summary>Matches the leaderboard view's player_key.</summary>
    public static string? PlayerKey(long? accountId, string? guestId) =>
        accountId is { } id ? $"a{id}" : string.IsNullOrEmpty(guestId) ? null : $"g{guestId}";

    /// <summary>save_games/_short: missing -> default, else a short lowercase id, else invalid (null).</summary>
    public static string? Short(JsonObject obj, string key, string fallback = "")
    {
        if (!obj.ContainsKey(key) || obj[key] is null)
            return fallback;
        return J.IsString(obj[key], out var s) && ShortRe().IsMatch(s) ? s : null;
    }

    private static JsonNode? GetOr(JsonObject obj, string key, JsonNode fallback) => obj.ContainsKey(key) ? obj[key] : fallback;

    /// <summary>Cleaned /runs/end body, or the reason it was refused.</summary>
    public static (RunEnd? Run, string Reason) ValidateRunEnd(JsonNode? data)
    {
        if (data is not JsonObject obj)
            return (null, "body must be a JSON object");
        if (!J.IsString(obj["run_token"], out var runToken) || !RunTokenRe().IsMatch(runToken))
            return (null, "bad run_token");
        if (!J.IsString(obj["outcome"], out var outcome) || !Outcomes.Contains(outcome))
            return (null, "outcome must be won, lost or quit");

        var counts = new Dictionary<string, long>();
        foreach (var key in new[] { "debris_hits", "boots_uses", "npc_messages", "objectives_done" })
        {
            if (!J.IsWhole(GetOr(obj, key, 0), out var value) || value is < 0 or > 100000)
                return (null, $"{key} must be a whole number");
            counts[key] = value;
        }
        if (!J.IsNumber(GetOr(obj, "time_left_s", 0), out var timeLeft) || timeLeft is < 0 or > 3600)
            return (null, "time_left_s out of range");

        var rawEvents = GetOr(obj, "events", new JsonArray());
        if (rawEvents is not JsonArray events || events.Count > MaxEvents)
            return (null, $"events must be a list of at most {MaxEvents}");
        var clean = new List<RunEvent>();
        foreach (var e in events)
        {
            if (e is not JsonObject ev)
                return (null, "bad event");
            var room = Short(ev, "room");
            var objective = Short(ev, "objective");
            if (!J.IsNumber(ev["t"], out var t) || t is < 0 or > MaxRunSeconds
                || !J.IsString(ev["event"], out var name) || !EventRe().IsMatch(name)
                || room is null || objective is null)
                return (null, "bad event");
            clean.Add(new RunEvent(t, name, room.Length > 0 ? room : null, objective.Length > 0 ? objective : null));
        }
        return (new RunEnd(runToken, outcome, counts["debris_hits"], counts["boots_uses"], counts["npc_messages"],
            counts["objectives_done"], timeLeft, clean), "");
    }
}
