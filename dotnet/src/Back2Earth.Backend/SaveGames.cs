using System.Text.Json.Nodes;

namespace Back2Earth.Backend;

/// <summary>
/// Bounded, versioned escape checkpoints (server/save_games.py). Mirrors
/// SaveGame.compatible() in scripts/core/save_game.gd: a save the game writes must
/// pass here, and anything else is refused. Saves never grant leaderboard results.
/// </summary>
public static class SaveGames
{
    private static readonly HashSet<string> FlagsV1 =
    [
        .. "locker_ready locker_clear assessed isolated fuse_taken fuse_installed fault_found aux_off engineering_power case_requested case_arrived samples_saved battery_out battery_loaded battery_taken battery_connected clamps departed".Split(' '),
    ];
    private static readonly string[] TasksV1 = ["", "help_locker", "load_battery", "fetch_case"];

    // Schema 2: the story in docs/Game Design.md.
    private static readonly HashSet<string> FlagsV2 =
    [
        .. ("dhan_free locker_clear isolated code_read fuse_installed fault_found aux_off engineering_power freezer_off " +
            "battery_out battery_loaded battery_taken battery_connected case_requested case_arrived samples_saved " +
            "samples_wrong splint_taken dhan_treated dhan_dead vial_given vial_wrong dhan_aboard clamps aaron_aboard departed").Split(' '),
    ];
    private static readonly string[] CarryV2 =
        ["", "fuse_A", "fuse_B", "fuse_C", "splint", "battery cart", "vial_0", "vial_1", "vial_2", "splint_vial_0", "splint_vial_1", "splint_vial_2"];
    private static readonly string[] TasksV2 =
        ["", "lift_locker", "stay_with_dhan", "fetch_fuse", "fetch_case", "lift_battery", "carry_dhan", "release_clamps", "hold_breaker"];
    private static readonly string[] Poses = ["stand", "pinned", "straining", "sit", "carried", "dead"];
    private static readonly string[] Fails = ["F1", "F2", "F3", "F4", "F5"];
    private static readonly string[] Questions = ["stage3_dhan_question", "freezer_question"];
    private static readonly string[] FuseBoxes = ["", "A", "B", "C"];
    private static readonly HashSet<string> Crew = ["mara", "ivo"];

    /// <summary>Facts one crewmate remembers from this saved mission.</summary>
    public static bool ValidNotes(JsonNode? notes) =>
        notes is JsonArray list && list.Count <= 12
        && list.All(n => J.IsString(n, out var s) && J.Len(s) is > 0 and <= 120);

    public static bool Valid(JsonNode? snapshot)
    {
        if (snapshot is JsonObject obj && J.IsNumber(obj["schema"], out var schema) && schema == 2)
            return ValidV2(obj);
        return ValidV1(snapshot);
    }

    // --- Helpers (save_games.number / vector / strings / whole) ---------------------------

    private static bool Number(JsonNode? value, double high = 1_000_000) =>
        J.IsNumber(value, out var d) && d >= 0 && d <= high;

    private static bool Vector(JsonNode? value, bool signed = false) =>
        value is JsonArray a && a.Count == 2
        && a.All(x => J.IsNumber(x, out var d) && d >= (signed ? -1 : 0) && d <= (signed ? 1 : 10000));

    private static bool Strings(JsonNode? value, int longest, int most) =>
        value is JsonArray a && a.Count <= most && a.All(x => J.IsString(x, out var s) && J.Len(s) is > 0 && J.Len(s) <= longest);

    private static bool OneOf(JsonNode? value, string[] options) => J.IsString(value, out var s) && options.Contains(s);

    private static bool Whole(JsonNode? value, params long[] options) => J.IsWholeIn(value, options);

    private static JsonNode? GetOr(JsonObject obj, string key, JsonNode fallback) =>
        obj.ContainsKey(key) ? obj[key] : fallback;

    private static bool Flags(JsonNode? value, HashSet<string> allowed) =>
        value is JsonObject flags
        && flags.All(kv => allowed.Contains(kv.Key) && J.IsBool(kv.Value))
        && !(J.IsBool(flags["departed"], out var departed) && departed); // a finished escape can't be resumed

    // --- Schema 2 ------------------------------------------------------------------------

    private static bool ValidPuzzle(JsonNode? node)
    {
        if (node is not JsonObject p)
            return false;
        var keys = p.Select(kv => kv.Key).ToHashSet();
        string[] baseKeys = ["code", "fuse_for", "aux", "toggle_for", "selector"];
        var isBase = keys.SetEquals(baseKeys);
        var isWithVials = keys.SetEquals([.. baseKeys, "vials", "painkiller"]);
        if (!isBase && !isWithVials)
            return false;
        if (isWithVials && (p["vials"] is not JsonArray vials || vials.Count != 3
                || vials.Any(v => !J.IsString(v, out var s) || J.Len(s) is 0 or > 16)
                || !Whole(p["painkiller"], 0, 1, 2)))
            return false;
        if (!Whole(p["code"], 3, 6, 9) || !Whole(p["aux"], 1, 2, 3) || !Whole(p["selector"], 0, 1, 2))
            return false;

        if (p["fuse_for"] is not JsonObject fuse || !fuse.Select(kv => kv.Key).ToHashSet().SetEquals(["3", "6", "9"]))
            return false;
        var boxes = new List<string>();
        foreach (var (_, v) in fuse)
        {
            if (!J.IsString(v, out var s)) return false;
            boxes.Add(s);
        }
        boxes.Sort(StringComparer.Ordinal);
        if (!boxes.SequenceEqual(["A", "B", "C"]))
            return false; // each code maps to a different fuse box

        if (p["toggle_for"] is not JsonObject toggle || !toggle.Select(kv => kv.Key).ToHashSet().SetEquals(["1", "2", "3"]))
            return false;
        var positions = new List<long>();
        foreach (var (_, v) in toggle)
        {
            if (!J.IsWhole(v, out var n) || n is < 0 or > 2) return false;
            positions.Add(n);
        }
        positions.Sort();
        return positions.SequenceEqual([0L, 1L, 2L]);
    }

    private static bool ValidV2(JsonObject snapshot)
    {
        if (!OneOf(snapshot["map"], ["escape-v2"]))
            return false;
        if (snapshot["state"] is not JsonObject state)
            return false;
        if (!Flags(state["flags"], FlagsV2))
            return false;
        if (!OneOf(state["carrying"], CarryV2) || !OneOf(state["fuse_at_cabinet"], FuseBoxes) || !OneOf(state["fuse_task"], FuseBoxes))
            return false;
        if (!Strings(state["learned"], 80, 40) || !Strings(state["fails"], 5, 4)
            || state["fails"]!.AsArray().Any(f => !OneOf(f, Fails)))
            return false;
        if (!Number(state["vitality"], 100) || !Whole(state["selector"], 0, 1, 2) || !ValidPuzzle(state["puzzle"]))
            return false;
        if (state["promises"] is not JsonObject promises
            || promises.Any(kv => !Questions.Contains(kv.Key) || !J.IsString(kv.Value, out var s) || J.Len(s) > 100))
            return false;
        if (!Strings(snapshot["said"], 120, 60))
            return false;
        return Common(snapshot, actor =>
            OneOf(actor["task"], TasksV2) && OneOf(actor["pose"], Poses) && J.IsBool(actor["visible"]));
    }

    // --- Schema 1 ------------------------------------------------------------------------

    private static bool ValidV1(JsonNode? node)
    {
        if (node is not JsonObject snapshot || !J.IsNumber(snapshot["schema"], out var schema) || schema != 1
            || !OneOf(snapshot["map"], ["escape-v1"]))
            return false;
        if (GetOr(snapshot, "state", new JsonObject()) is not JsonObject state)
            return false;
        if (!OneOf(state["route"], ["", "engineering", "battery"]) || !OneOf(state["carrying"], ["", "fuse", "battery cart"]))
            return false;
        if (!Flags(state["flags"], FlagsV1))
            return false;
        return Common(snapshot, actor => OneOf(actor["task"], TasksV1));
    }

    // --- Shared by both schemas (save_games._common) ---------------------------------------

    private static bool Common(JsonObject snapshot, Func<JsonObject, bool> crewOk)
    {
        if (PythonJson.Utf8Length(snapshot) > 24000)
            return false;

        if (GetOr(snapshot, "state", new JsonObject()) is not JsonObject state
            || !Number(state["version"]) || !J.IsWhole(state["version"]))
            return false;
        if (state["journal"] is not JsonArray journal || journal.Count > 40
            || journal.Any(x => !J.IsString(x, out var s) || J.Len(s) > 500))
            return false;
        if (!Number(snapshot["elapsed"], 31_536_000) || !J.IsBool(snapshot["flashlight"]))
            return false;
        if (snapshot["player"] is not JsonObject player || !Vector(player["position"]))
            return false;

        if (snapshot["crew"] is not JsonObject crew || !crew.Select(kv => kv.Key).ToHashSet().SetEquals(Crew))
            return false;
        foreach (var (_, actorNode) in crew)
        {
            if (actorNode is not JsonObject actor || !Vector(actor["position"]) || !Vector(actor["facing"], signed: true))
                return false;
            if (new[] { "following", "light_on", "cargo" }.Any(k => !J.IsBool(actor[k])) || !crewOk(actor))
                return false;
            if (actor["path"] is not JsonArray path || path.Count > 300 || path.Any(p => !Vector(p)))
                return false;
        }

        if (GetOr(snapshot, "history", new JsonObject()) is not JsonObject history || history.Any(kv => !Crew.Contains(kv.Key)))
            return false;
        foreach (var (_, turnsNode) in history)
        {
            if (turnsNode is not JsonArray turns || turns.Count > 6)
                return false;
            if (turns.Any(t => t is not JsonObject turn || !OneOf(turn["role"], ["player", "npc"])
                               || !J.IsString(turn["text"], out var text) || J.Len(text) > 420))
                return false;
        }

        return GetOr(snapshot, "memory_notes", new JsonObject()) is JsonObject notes
               && notes.All(kv => Crew.Contains(kv.Key) && ValidNotes(kv.Value));
    }
}
