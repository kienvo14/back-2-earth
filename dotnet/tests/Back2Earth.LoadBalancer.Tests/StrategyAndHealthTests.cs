using Back2Earth.LoadBalancer;

namespace Back2Earth.LoadBalancer.Tests;

public class StrategyTests
{
    private static BackendPool Pool(params (string Name, int Weight)[] backends) => new(new LoadBalancerOptions
    {
        Backends = backends
            .Select((b, i) => new BackendOptions { Name = b.Name, Url = $"http://127.0.0.1:{9000 + i}", Weight = b.Weight })
            .ToList(),
    });

    [Fact]
    public void RoundRobinCyclesThroughBackends()
    {
        var strategy = new RoundRobinStrategy(Pool(("a", 1), ("b", 1), ("c", 1)));
        var firsts = Enumerable.Range(0, 6).Select(_ => strategy.Rank("x").First().Name).ToList();
        Assert.Equal(new[] { "a", "b", "c", "a", "b", "c" }, firsts);
    }

    [Fact]
    public void RoundRobinHonoursWeight()
    {
        var strategy = new RoundRobinStrategy(Pool(("a", 2), ("b", 1)));
        var firsts = Enumerable.Range(0, 30).Select(_ => strategy.Rank("x").First().Name).ToList();
        Assert.Equal(20, firsts.Count(n => n == "a"));
        Assert.Equal(10, firsts.Count(n => n == "b"));
    }

    [Fact]
    public void RoundRobinRankStillListsEveryBackendOnce()
    {
        var strategy = new RoundRobinStrategy(Pool(("a", 3), ("b", 1)));
        for (var i = 0; i < 10; i++)
            Assert.Equal(2, strategy.Rank("x").Distinct().Count());
    }

    [Fact]
    public void LeastConnectionsPrefersIdleBackend()
    {
        var pool = Pool(("busy", 1), ("idle", 1));
        pool.All[0].BeginRequest();
        pool.All[0].BeginRequest();
        var strategy = new LeastConnectionsStrategy(pool);
        Assert.Equal("idle", strategy.Rank("x").First().Name);
    }

    [Fact]
    public void ConsistentHashIsStickyPerClient()
    {
        var strategy = new ConsistentHashStrategy(Pool(("a", 1), ("b", 1), ("c", 1)), 160);
        Assert.Equal(strategy.Rank("203.0.113.9").First(), strategy.Rank("203.0.113.9").First());
    }

    [Fact]
    public void FactoryBuildsConfiguredStrategy()
    {
        var options = new LoadBalancerOptions
        {
            Strategy = BalancingStrategyKind.LeastConnections,
            Backends = [new BackendOptions { Name = "a", Url = "http://127.0.0.1:9000" }],
        };
        Assert.IsType<LeastConnectionsStrategy>(BalancingStrategies.Create(options, new BackendPool(options)));
    }
}

public class BackendHealthTests
{
    private static readonly HealthCheckOptions Checks = new() { HealthyThreshold = 2, UnhealthyThreshold = 2 };

    private static Backend NewBackend() => new("a", new Uri("http://127.0.0.1:9000"));

    [Fact]
    public void StartsHealthy() => Assert.True(NewBackend().IsHealthy);

    [Fact]
    public void FailedProbesTakeItOutAfterThreshold()
    {
        var b = NewBackend();
        Assert.False(b.ReportProbe(false, "down", Checks));
        Assert.True(b.IsHealthy);
        Assert.True(b.ReportProbe(false, "down", Checks));
        Assert.False(b.IsHealthy);
        Assert.Equal("down", b.LastError);
    }

    [Fact]
    public void PassingProbesBringItBackAfterThreshold()
    {
        var b = NewBackend();
        b.ReportProbe(false, "down", Checks);
        b.ReportProbe(false, "down", Checks);
        Assert.False(b.ReportProbe(true, null, Checks));
        Assert.False(b.IsHealthy);
        Assert.True(b.ReportProbe(true, null, Checks));
        Assert.True(b.IsHealthy);
        Assert.Null(b.LastError);
    }

    [Fact]
    public void AFailureBetweenProbesResetsRecovery()
    {
        var b = NewBackend();
        b.ReportProbe(false, "down", Checks);
        b.ReportProbe(false, "down", Checks);
        b.ReportProbe(true, null, Checks);
        b.ReportProbe(false, "flapping", Checks);
        b.ReportProbe(true, null, Checks);
        Assert.False(b.IsHealthy); // needs two passes in a row
    }

    [Fact]
    public void PassiveFailuresEjectAndSuccessResetsTheStreak()
    {
        var b = NewBackend();
        b.ReportFailure("refused", threshold: 3);
        b.ReportFailure("refused", threshold: 3);
        b.ReportSuccess();
        b.ReportFailure("refused", threshold: 3);
        b.ReportFailure("refused", threshold: 3);
        Assert.True(b.IsHealthy);
        Assert.True(b.ReportFailure("refused", threshold: 3));
        Assert.False(b.IsHealthy);
        Assert.Equal(5, b.TotalFailures);
    }

    [Fact]
    public void ActiveRequestCountTracksInFlight()
    {
        var b = NewBackend();
        b.BeginRequest();
        b.BeginRequest();
        b.EndRequest();
        Assert.Equal(1, b.ActiveRequests);
        Assert.Equal(2, b.TotalRequests);
    }
}

public class OptionsValidationTests
{
    [Fact]
    public void DefaultsWithABackendAreValid()
    {
        new LoadBalancerOptions { Backends = [new BackendOptions { Name = "a", Url = "http://127.0.0.1:8801" }] }.Validate();
    }

    [Theory]
    [InlineData("", "http://127.0.0.1:8801", "Name")]
    [InlineData("a", "not a url", "absolute")]
    [InlineData("a", "ftp://127.0.0.1:21", "absolute")]
    [InlineData("a", "http://127.0.0.1:8801/api", "path")]
    public void RejectsBadBackend(string name, string url, string expected)
    {
        var options = new LoadBalancerOptions { Backends = [new BackendOptions { Name = name, Url = url }] };
        var ex = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void RejectsNoBackendsAndDuplicateNames()
    {
        Assert.Throws<InvalidOperationException>(new LoadBalancerOptions().Validate);
        var dup = new LoadBalancerOptions
        {
            Backends =
            [
                new BackendOptions { Name = "a", Url = "http://127.0.0.1:8801" },
                new BackendOptions { Name = "A", Url = "http://127.0.0.1:8802" },
            ],
        };
        Assert.Contains("twice", Assert.Throws<InvalidOperationException>(dup.Validate).Message);
    }

    [Fact]
    public void RejectsAdminPortClashingWithListenPort()
    {
        var options = new LoadBalancerOptions
        {
            ListenUrl = "http://127.0.0.1:8790",
            AdminPort = 8790,
            Backends = [new BackendOptions { Name = "a", Url = "http://127.0.0.1:8801" }],
        };
        Assert.Throws<InvalidOperationException>(options.Validate);
    }
}
