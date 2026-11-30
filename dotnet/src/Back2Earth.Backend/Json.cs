using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Back2Earth.Backend;

/// <summary>
/// Type checks with the Python server's rules, so both backends accept and refuse
/// the same requests: numbers may arrive as 3.0 from Godot, booleans are never numbers.
/// </summary>
public static class J
{
    public static bool IsObject(JsonNode? node, out JsonObject obj)
    {
        obj = node as JsonObject ?? null!;
        return node is JsonObject;
    }

    public static bool IsString(JsonNode? node, out string value)
    {
        value = "";
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.TryGetValue(out string? s))
        {
            value = s;
            return true;
        }
        return false;
    }

    public static bool IsString(JsonNode? node) => IsString(node, out _);

    public static bool IsBool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is not JsonValue v) return false;
        var kind = v.GetValueKind();
        value = kind == JsonValueKind.True;
        return kind is JsonValueKind.True or JsonValueKind.False;
    }

    public static bool IsBool(JsonNode? node) => IsBool(node, out _);

    /// <summary>A finite JSON number (Python: int or float, not bool).</summary>
    public static bool IsNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
            return false;
        // Read the JSON text rather than TryGetValue<double>: that refuses nodes built
        // from an int or long in code, while parsed and built nodes must behave the same.
        return double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               && double.IsFinite(value);
    }

    /// <summary>An integer literal (Python's isinstance(x, int)): 3 yes, 3.0 no.</summary>
    public static bool IsIntegerLiteral(JsonNode? node, out long value)
    {
        value = 0;
        return node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
               && long.TryParse(v.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>A number with no fractional part: 3 and 3.0 both count.</summary>
    public static bool IsWhole(JsonNode? node, out long value)
    {
        value = 0;
        if (!IsNumber(node, out var d) || d != Math.Floor(d) || Math.Abs(d) > 9.007199254740992E15)
            return false;
        value = (long)d;
        return true;
    }

    public static bool IsWhole(JsonNode? node) => IsWhole(node, out _);

    /// <summary>Whole number in one of the allowed values (save_games.whole).</summary>
    public static bool IsWholeIn(JsonNode? node, params long[] options) =>
        IsWhole(node, out var v) && options.Contains(v);

    public static string? Str(JsonObject obj, string key) => IsString(obj[key], out var s) ? s : null;

    /// <summary>
    /// Python's len(str): code points, not UTF-16 units, so "🚀" is 1 (string.Length says 2).
    /// Every length limit shared with the Python server is measured this way.
    /// </summary>
    public static int Len(string s)
    {
        var count = 0;
        foreach (var _ in s.EnumerateRunes()) count++;
        return count;
    }

    /// <summary>Python's s[:n] on code points.</summary>
    public static string Head(string s, int n)
    {
        if (s.Length <= n) return s;
        var end = 0;
        var taken = 0;
        foreach (var rune in s.EnumerateRunes())
        {
            if (taken == n) break;
            end += rune.Utf16SequenceLength;
            taken++;
        }
        return s[..end];
    }

    /// <summary>
    /// Parses a request body. Duplicate keys and other oddities are surfaced here,
    /// not later during validation, by walking the whole tree once.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> utf8, out JsonNode? node)
    {
        node = null;
        try
        {
            node = JsonNode.Parse(utf8, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
            Touch(node);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            node = null;
            return false;
        }
    }

    private static void Touch(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (_, child) in o) Touch(child);
                break;
            case JsonArray a:
                foreach (var child in a) Touch(child);
                break;
        }
    }
}

/// <summary>
/// json.dumps with Python's default output: ", " and ": " separators, optional
/// sort_keys and ensure_ascii. Prompts and size limits are defined in terms of it.
/// </summary>
public static class PythonJson
{
    public static string Dumps(JsonNode? node, bool sortKeys = false, bool ensureAscii = true)
    {
        var sb = new StringBuilder();
        Write(sb, node, sortKeys, ensureAscii);
        return sb.ToString();
    }

    public static string Dumps(string value, bool ensureAscii = true)
    {
        var sb = new StringBuilder();
        WriteString(sb, value, ensureAscii);
        return sb.ToString();
    }

    /// <summary>len(json.dumps(x, ensure_ascii=False).encode()): UTF-8 bytes.</summary>
    public static int Utf8Length(JsonNode? node) => Encoding.UTF8.GetByteCount(Dumps(node, ensureAscii: false));

    private static void Write(StringBuilder sb, JsonNode? node, bool sortKeys, bool ensureAscii)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                break;
            case JsonObject obj:
            {
                sb.Append('{');
                IEnumerable<KeyValuePair<string, JsonNode?>> items = obj;
                if (sortKeys)
                    items = items.OrderBy(kv => kv.Key, StringComparer.Ordinal);
                var first = true;
                foreach (var (key, value) in items)
                {
                    if (!first) sb.Append(", ");
                    first = false;
                    WriteString(sb, key, ensureAscii);
                    sb.Append(": ");
                    Write(sb, value, sortKeys, ensureAscii);
                }
                sb.Append('}');
                break;
            }
            case JsonArray arr:
            {
                sb.Append('[');
                for (var i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    Write(sb, arr[i], sortKeys, ensureAscii);
                }
                sb.Append(']');
                break;
            }
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String:
                        WriteString(sb, value.GetValue<string>(), ensureAscii);
                        break;
                    case JsonValueKind.True:
                        sb.Append("true");
                        break;
                    case JsonValueKind.False:
                        sb.Append("false");
                        break;
                    case JsonValueKind.Number:
                        WriteNumber(sb, value);
                        break;
                    default:
                        sb.Append("null");
                        break;
                }
                break;
        }
    }

    private static void WriteNumber(StringBuilder sb, JsonValue value)
    {
        // Integers as integers; anything else the way Python's repr(float) prints it.
        var raw = value.ToJsonString();
        if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
        {
            sb.Append(whole.ToString(CultureInfo.InvariantCulture));
            return;
        }
        var d = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        if (text.Contains('E'))
        {
            // 1E+20 -> 1e+20, 1E-05 -> 1e-05
            var parts = text.Split('E');
            var exp = int.Parse(parts[1], CultureInfo.InvariantCulture);
            text = $"{parts[0]}e{(exp < 0 ? "-" : "+")}{Math.Abs(exp):00}";
        }
        else if (!text.Contains('.'))
        {
            text += ".0";
        }
        sb.Append(text);
    }

    private static void WriteString(StringBuilder sb, string s, bool ensureAscii)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    // UTF-16 code units, so astral characters become surrogate pairs, as in Python.
                    if (c < 0x20 || (ensureAscii && c > 0x7e))
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}
