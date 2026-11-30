using System.Text;
using System.Text.Json.Nodes;
using Back2Earth.Backend;
using Back2Earth.Backend.Game;

namespace Back2Earth.Backend.Tests;

public class ScryptTests
{
    [Fact]
    public void MatchesRfc7914Vectors()
    {
        Assert.Equal(
            "fdbabe1c9d3472007856e7190d01e9fe7c6ad7cbc8237830e77376634b3731622eaf30d92e22a3886ff109279d9830dac727afb94a83ee6d8360cbdfa2cc0640",
            Convert.ToHexStringLower(Scrypt.DeriveKey("password"u8.ToArray(), "NaCl"u8.ToArray(), 1024, 8, 16, 64)));
        Assert.Equal(
            "77d6576238657b203b19ca42c18a0497f16b4844e3074ae8dfdffa3fede21442fcd0069ded0948f8326a753a0fc81f17e8d3e0fb2e0d3628cf35e20c38d18906",
            Convert.ToHexStringLower(Scrypt.DeriveKey([], [], 16, 1, 1, 64)));
    }

    // Hashes written by Python's hashlib.scrypt with the server's parameters: accounts
    // created by the Python backend must still log in on this one.
    [Theory]
    [InlineData("correct horse", "scrypt$16384$8$1$MDEyMzQ1Njc4OWFiY2RlZg==$0LupyHkzAIgDr9UDsriAAf87vMbCbcaUfDvFOAHk0D0=")]
    [InlineData("pässwörd 🚀", "scrypt$16384$8$1$c2FsdHNhbHRzYWx0c2FsdA==$+PIcWwEtowyt8e466mK/upWqDk5fnFqDucY1Wn+bwNw=")]
    public void VerifiesHashesWrittenByPython(string password, string stored)
    {
        Assert.True(GameRules.VerifyPassword(password, stored));
        Assert.False(GameRules.VerifyPassword(password + "x", stored));
    }

    [Fact]
    public void HashRoundTripIsSaltedAndNeverStoresThePassword()
    {
        var stored = GameRules.HashPassword("correct horse");
        Assert.StartsWith("scrypt$16384$8$1$", stored);
        Assert.DoesNotContain("correct horse", stored);
        Assert.True(GameRules.VerifyPassword("correct horse", stored));
        Assert.False(GameRules.VerifyPassword("wrong horse", stored));
        Assert.NotEqual(stored, GameRules.HashPassword("correct horse"));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("bcrypt$1$2$3$AAAA$AAAA")]
    [InlineData("scrypt$16384$8$1$not-base64!$AAAA")]
    [InlineData("scrypt$1048577$8$1$AAAA$AAAA")]     // N too large: refused, not computed
    [InlineData("scrypt$16384$9999$1$AAAA$AAAA")]    // would need gigabytes
    public void BadStoredHashesNeverVerify(string stored) => Assert.False(GameRules.VerifyPassword("x", stored));
}

public class GameRulesTests
{
    [Theory]
    [InlineData("Kien")]
    [InlineData("kien_vo")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAA")]
    public void AcceptsGoodUsernames(string name) => Assert.Equal("", GameRules.CheckUsername(name));

    [Theory]
    [InlineData("ab")]
    [InlineData("aaaaaaaaaaaaaaaaa")]
    [InlineData("has space")]
    [InlineData("émile")]
    [InlineData("")]
    [InlineData("admin")]
    [InlineData("Guest")]
    [InlineData("xXfuckXx")]
    [InlineData("abc\n")]
    public void RefusesBadUsernames(string name) => Assert.NotEqual("", GameRules.CheckUsername(name));

    [Fact]
    public void RefusesNonStringUsernames()
    {
        Assert.NotEqual("", GameRules.CheckUsername(null));
        Assert.NotEqual("", GameRules.CheckUsername(5));
    }

    [Fact]
    public void Passwords()
    {
        Assert.Equal("", GameRules.CheckPassword("longenough"));
        foreach (var bad in new JsonNode?[] { "short", "", null, new string('x', 129) })
            Assert.NotEqual("", GameRules.CheckPassword(bad));
        // Length is in characters (code points), as in Python, not UTF-16 units.
        Assert.Equal("", GameRules.CheckPassword(string.Concat(Enumerable.Repeat("🚀", 128))));
    }

    private static JsonObject EndBody(string token, string outcome = "won") => Fixtures.Obj($$"""
        {"run_token": "{{token}}", "outcome": "{{outcome}}", "time_left_s": 120.5, "debris_hits": 2, "boots_uses": 4,
         "npc_messages": 1, "objectives_done": 6,
         "events": [{"t": 3.5, "event": "debris_hit", "room": "cargo", "objective": "open_compartment"}]}
        """);

    [Fact]
    public void ValidatesRunEnd()
    {
        var (run, reason) = GameRules.ValidateRunEnd(EndBody(new string('t', 32)));
        Assert.True(run is not null, reason);
        Assert.Equal(new[] { new RunEvent(3.5, "debris_hit", "cargo", "open_compartment") }, run!.Events);

        var cases = new (string Key, JsonNode? Value)[]
        {
            ("run_token", "short"), ("outcome", "cheated"), ("debris_hits", -1), ("debris_hits", 1.5),
            ("time_left_s", 9999), ("events", "x"), ("events", JsonNode.Parse("""[{"t": 1, "event": "DROP TABLE"}]""")),
            ("events", new JsonArray(Enumerable.Range(0, 301).Select(_ => (JsonNode?)new JsonObject { ["event"] = "x" }).ToArray())),
        };
        foreach (var (key, value) in cases)
        {
            var body = EndBody(new string('t', 32));
            body[key] = value;
            Assert.True(GameRules.ValidateRunEnd(body).Run is null, key);
        }
    }

    [Fact]
    public void GuestNamesAndPlayerKeysMatchTheLeaderboardView()
    {
        Assert.Equal("GuestA3F9", GameRules.GuestName("a3f9c2d1e0"));
        Assert.Equal("a7", GameRules.PlayerKey(7, "ignored"));
        Assert.Equal("gbeef0001", GameRules.PlayerKey(null, "beef0001"));
        Assert.Null(GameRules.PlayerKey(null, null));
    }

    [Fact]
    public void TokensLookLikePythonsTokenUrlsafe()
    {
        Assert.Matches("^[A-Za-z0-9_-]{43}$", GameRules.NewToken(32));
        Assert.Matches("^[A-Za-z0-9_-]{32}$", GameRules.NewToken(24));
        Assert.Matches(GameRules.RunTokenRe(), GameRules.NewToken(24));
    }
}

public class PythonJsonTests
{
    [Fact]
    public void FormatsLikePythonJsonDumps()
    {
        var node = JsonNode.Parse("""{"b": [1, 2.5, true, null], "a": "x\"y", "c": {"z": 1e20, "y": 3.0}}""");
        Assert.Equal("""{"b": [1, 2.5, true, null], "a": "x\"y", "c": {"z": 1e+20, "y": 3.0}}""", PythonJson.Dumps(node));
        Assert.Equal("""{"a": "x\"y", "b": [1, 2.5, true, null], "c": {"y": 3.0, "z": 1e+20}}""", PythonJson.Dumps(node, sortKeys: true));
    }

    [Fact]
    public void EscapesLikePython()
    {
        Assert.Equal("\"caf\\u00e9 \\ud83d\\ude80 \\n\\u0001\"", PythonJson.Dumps("café 🚀 \n\u0001"));
        Assert.Equal("\"café 🚀 \\n\\u0001\"", PythonJson.Dumps("café 🚀 \n\u0001", ensureAscii: false));
        Assert.Equal(Encoding.UTF8.GetByteCount("\"🚀\""), PythonJson.Utf8Length(JsonValue.Create("🚀")));
    }

    [Fact]
    public void LengthsCountCodePointsLikePython()
    {
        Assert.Equal(3, J.Len("a🚀b"));
        Assert.Equal("a🚀", J.Head("a🚀b", 2));
    }

    [Fact]
    public void NumbersFollowPythonTypeRules()
    {
        Assert.True(J.IsWhole(JsonNode.Parse("3.0")));
        Assert.False(J.IsWhole(JsonNode.Parse("1.5")));
        Assert.False(J.IsWhole(JsonNode.Parse("true")), "a bool is not a number");
        Assert.False(J.IsNumber(JsonNode.Parse("\"3\""), out _));
    }
}
