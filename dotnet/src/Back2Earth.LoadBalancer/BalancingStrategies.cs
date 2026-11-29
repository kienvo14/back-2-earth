namespace Back2Earth.LoadBalancer;

/// <summary>Ranks backends for one request. The forwarder skips unhealthy ones and tries the rest in order.</summary>
public interface IBalancingStrategy
{
    string Name { get; }

    /// <summary>All backends, most preferred first.</summary>
    IEnumerable<Backend> Rank(string clientKey);
}

public static class BalancingStrategies
{
    public static IBalancingStrategy Create(LoadBalancerOptions options, BackendPool pool) => options.Strategy switch
    {
        BalancingStrategyKind.ConsistentHash => new ConsistentHashStrategy(pool, options.VirtualNodesPerWeight),
        BalancingStrategyKind.RoundRobin => new RoundRobinStrategy(pool),
        BalancingStrategyKind.LeastConnections => new LeastConnectionsStrategy(pool),
        _ => throw new ArgumentOutOfRangeException(nameof(options), options.Strategy, "Unknown strategy"),
    };
}

/// <summary>Same player, same backend, until that backend goes down. See <see cref="BalancingStrategyKind.ConsistentHash"/>.</summary>
public sealed class ConsistentHashStrategy(BackendPool pool, int virtualNodesPerWeight) : IBalancingStrategy
{
    // Ring over every configured backend, healthy or not: health changes don't
    // rebuild it, the forwarder just walks past down nodes.
    private readonly HashRing<Backend> _ring =
        new(pool.All.Select(b => (b, b.Name, b.Weight)), virtualNodesPerWeight);

    public string Name => "ConsistentHash";

    public IEnumerable<Backend> Rank(string clientKey) => _ring.Walk(clientKey);
}

/// <summary>Weighted rotation: a backend with weight 2 appears twice per cycle.</summary>
public sealed class RoundRobinStrategy : IBalancingStrategy
{
    private readonly Backend[] _slots;
    private readonly int _distinct;
    private int _next = -1;

    public RoundRobinStrategy(BackendPool pool)
    {
        // Interleave weights (a,b,a,b,a rather than a,a,a,b,b) so heavy backends don't get bursts.
        var maxWeight = pool.All.Count == 0 ? 0 : pool.All.Max(b => b.Weight);
        var slots = new List<Backend>();
        for (var round = 0; round < maxWeight; round++)
            slots.AddRange(pool.All.Where(b => b.Weight > round));
        _slots = [.. slots];
        _distinct = pool.All.Count;
    }

    public string Name => "RoundRobin";

    public IEnumerable<Backend> Rank(string clientKey)
    {
        if (_slots.Length == 0)
            return [];
        var start = (int)((uint)Interlocked.Increment(ref _next) % (uint)_slots.Length);
        return Walk(start);
    }

    private IEnumerable<Backend> Walk(int start)
    {
        var seen = new HashSet<Backend>();
        for (var i = 0; i < _slots.Length && seen.Count < _distinct; i++)
        {
            var backend = _slots[(start + i) % _slots.Length];
            if (seen.Add(backend))
                yield return backend;
        }
    }
}

/// <summary>Fewest in-flight requests per unit of weight; ties broken at random so idle pools still spread.</summary>
public sealed class LeastConnectionsStrategy(BackendPool pool) : IBalancingStrategy
{
    public string Name => "LeastConnections";

    public IEnumerable<Backend> Rank(string clientKey) => pool.All
        .Select(b => (Backend: b, Load: (double)b.ActiveRequests / b.Weight, Tie: Random.Shared.Next()))
        .OrderBy(x => x.Load)
        .ThenBy(x => x.Tie)
        .Select(x => x.Backend)
        .ToArray();
}
