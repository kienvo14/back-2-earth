using Back2Earth.LoadBalancer;

namespace Back2Earth.LoadBalancer.Tests;

public class HashRingTests
{
    private static HashRing<string> Ring(params string[] nodes) =>
        new(nodes.Select(n => (n, n, 1)), virtualNodesPerWeight: 160);

    private static IEnumerable<string> Keys(int count) =>
        Enumerable.Range(0, count).Select(i => $"10.{i / 65536 % 256}.{i / 256 % 256}.{i % 256}");

    [Fact]
    public void SameKeyAlwaysGetsSameOwner()
    {
        var ring = Ring("a", "b", "c");
        var again = Ring("a", "b", "c");
        foreach (var key in Keys(500))
        {
            Assert.Equal(ring.Walk(key).First(), ring.Walk(key).First());
            Assert.Equal(ring.Walk(key).First(), again.Walk(key).First()); // stable across instances/restarts
        }
    }

    [Fact]
    public void WalkVisitsEveryNodeExactlyOnce()
    {
        var ring = Ring("a", "b", "c", "d");
        foreach (var key in Keys(200))
        {
            var order = ring.Walk(key).ToList();
            Assert.Equal(4, order.Count);
            Assert.Equal(4, order.Distinct().Count());
        }
    }

    [Fact]
    public void KeysSpreadRoughlyEvenly()
    {
        var ring = Ring("a", "b", "c");
        var counts = Keys(30_000).GroupBy(k => ring.Walk(k).First()).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(3, counts.Count);
        foreach (var count in counts.Values)
            Assert.InRange(count, 8_000, 12_000); // ideal is 10 000 each
    }

    [Fact]
    public void AddingANodeOnlyMovesKeysToThatNode()
    {
        var before = Ring("a", "b", "c");
        var after = Ring("a", "b", "c", "d");
        var moved = 0;
        foreach (var key in Keys(20_000))
        {
            var oldOwner = before.Walk(key).First();
            var newOwner = after.Walk(key).First();
            if (newOwner == "d")
                moved++;
            else
                Assert.Equal(oldOwner, newOwner); // nobody is shuffled between existing nodes
        }
        Assert.InRange(moved, 3_000, 7_000); // about a quarter
    }

    [Fact]
    public void WeightScalesShare()
    {
        var ring = new HashRing<string>([("heavy", "heavy", 3), ("light", "light", 1)], 160);
        var heavy = Keys(20_000).Count(k => ring.Walk(k).First() == "heavy");
        Assert.InRange(heavy, 13_500, 16_500); // ideal is 15 000
    }

    [Fact]
    public void EmptyRingYieldsNothing()
    {
        Assert.Empty(new HashRing<string>([], 10).Walk("anyone"));
    }
}
