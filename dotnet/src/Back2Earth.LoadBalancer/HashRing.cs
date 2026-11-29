using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Back2Earth.LoadBalancer;

/// <summary>
/// Consistent hash ring. Each node is placed at many pseudo-random points
/// ("virtual nodes"); a key belongs to the first node clockwise from the key's own
/// hash. Adding or removing a node only moves the keys that land on its points,
/// about 1/N of them, instead of reshuffling everyone as hash(key) % N would.
/// Immutable, so lookups need no locks.
/// </summary>
public sealed class HashRing<T> where T : notnull
{
    private readonly ulong[] _points;
    private readonly T[] _owners;
    private readonly int _nodeCount;

    /// <param name="nodes">Each node with a stable id (hashed) and a weight (multiplies its points).</param>
    /// <param name="virtualNodesPerWeight">Points per unit of weight.</param>
    public HashRing(IEnumerable<(T Node, string Id, int Weight)> nodes, int virtualNodesPerWeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(virtualNodesPerWeight, 1);
        var entries = new List<(ulong Point, T Owner)>();
        var count = 0;
        foreach (var (node, id, weight) in nodes)
        {
            count++;
            var points = Math.Max(1, weight) * virtualNodesPerWeight;
            for (var i = 0; i < points; i++)
                entries.Add((Hash($"{id}#{i}"), node));
        }

        // Sort by point; ties (astronomically rare with 64-bit hashes) broken by insertion order.
        entries.Sort((a, b) => a.Point.CompareTo(b.Point));
        _points = entries.Select(e => e.Point).ToArray();
        _owners = entries.Select(e => e.Owner).ToArray();
        _nodeCount = count;
    }

    public int NodeCount => _nodeCount;

    /// <summary>
    /// Every node once, in the order the key prefers them: its owner first, then
    /// the next distinct nodes clockwise. Callers skip unhealthy nodes, so a down
    /// node's keys spread over the others while everyone else stays put.
    /// </summary>
    public IEnumerable<T> Walk(string key)
    {
        if (_points.Length == 0)
            yield break;

        var start = Array.BinarySearch(_points, Hash(key));
        if (start < 0) start = ~start;          // index of the next point clockwise
        if (start == _points.Length) start = 0; // wrap around

        var seen = new HashSet<T>();
        for (var i = 0; i < _points.Length && seen.Count < _nodeCount; i++)
        {
            var owner = _owners[(start + i) % _points.Length];
            if (seen.Add(owner))
                yield return owner;
        }
    }

    /// <summary>
    /// First 8 bytes of SHA-256. Cryptographic strength isn't needed, but it is
    /// well distributed, built in, and the same on every machine and run (unlike
    /// string.GetHashCode), so players keep their backend across restarts.
    /// </summary>
    internal static ulong Hash(string value)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(value), digest);
        return BinaryPrimitives.ReadUInt64BigEndian(digest);
    }
}
