using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Back2Earth.LoadBalancer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Back2Earth.LoadBalancer.Tests;

/// <summary>A tiny stand-in for the companion server that says who answered.</summary>
internal sealed class FakeBackend : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeBackend(string name, WebApplication app, string url)
    {
        Name = name;
        _app = app;
        Url = url;
    }

    public string Name { get; }
    public string Url { get; }
    public bool Stopped { get; private set; }

    public static async Task<FakeBackend> StartAsync(string name)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.Run(async context =>
        {
            var request = context.Request;
            context.Response.Headers["X-Served-By"] = name;
            context.Response.Headers["X-Seen-Client"] = request.Headers["CF-Connecting-IP"].ToString();
            context.Response.Headers["X-Seen-Auth"] = request.Headers.Authorization.ToString();
            context.Response.Headers["Connection"] = "close"; // like Python's HTTP/1.0 server

            if (request.Path == "/health")
            {
                await context.Response.WriteAsync("""{"ok":true}""");
            }
            else if (HttpMethods.IsOptions(request.Method))
            {
                // Mirrors companion_server.py, which answers preflight with 204 *and* a "{}" body.
                // Kestrel won't let us write that body, but the header shape is what matters.
                context.Response.StatusCode = 204;
                context.Response.Headers.AccessControlAllowOrigin = "*";
            }
            else if (request.Path == "/fail")
            {
                context.Response.StatusCode = 502;
                await context.Response.WriteAsync("""{"error":"model_failed"}""");
            }
            else if (HttpMethods.IsPost(request.Method))
            {
                context.Response.ContentType = request.ContentType;
                await request.Body.CopyToAsync(context.Response.Body);
            }
            else
            {
                await context.Response.WriteAsync($"{name}{request.Path}{request.QueryString}");
            }
        });
        await app.StartAsync();
        return new FakeBackend(name, app, app.Urls.First());
    }

    public async Task StopAsync()
    {
        if (Stopped) return;
        Stopped = true;
        await _app.StopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>Two fake backends behind a real load balancer, all on loopback.</summary>
internal sealed class Cluster : IAsyncDisposable
{
    private Cluster(WebApplication lb, FakeBackend a, FakeBackend b, string url, int adminPort)
    {
        Lb = lb;
        A = a;
        B = b;
        Url = url;
        AdminUrl = $"http://127.0.0.1:{adminPort}";
        Http = new HttpClient { BaseAddress = new Uri(url) };
    }

    public WebApplication Lb { get; }
    public FakeBackend A { get; }
    public FakeBackend B { get; }
    public string Url { get; }
    public string AdminUrl { get; }
    public HttpClient Http { get; }
    public IBalancingStrategy Strategy => Lb.Services.GetRequiredService<IBalancingStrategy>();
    public BackendPool Pool => Lb.Services.GetRequiredService<BackendPool>();

    public static async Task<Cluster> StartAsync(Action<LoadBalancerOptions>? configure = null)
    {
        var a = await FakeBackend.StartAsync("a");
        var b = await FakeBackend.StartAsync("b");
        var adminPort = FreePort();
        var options = new LoadBalancerOptions
        {
            ListenUrl = "http://127.0.0.1:0",
            AdminPort = adminPort,
            Backends =
            [
                new BackendOptions { Name = "a", Url = a.Url },
                new BackendOptions { Name = "b", Url = b.Url },
            ],
            HealthCheck = new HealthCheckOptions { Enabled = false }, // tests drive health by hand
        };
        configure?.Invoke(options);

        var lb = LoadBalancerApp.Create([], options);
        await lb.StartAsync();
        var url = lb.Urls.First(u => !u.EndsWith($":{adminPort}", StringComparison.Ordinal));
        return new Cluster(lb, a, b, url, adminPort);
    }

    /// <summary>A client IP whose first choice is the named backend.</summary>
    public string ClientPreferring(string backend) =>
        Enumerable.Range(1, 1000).Select(i => $"198.51.100.{i % 250}-{i}")
            .First(ip => Strategy.Rank(ip).First().Name == backend);

    public Task<HttpResponseMessage> GetAsync(string path, string clientIp)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("CF-Connecting-IP", clientIp);
        return Http.SendAsync(request);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await Lb.StopAsync();
        await Lb.DisposeAsync();
        await A.DisposeAsync();
        await B.DisposeAsync();
    }
}

public class ProxyIntegrationTests
{
    private static string ServedBy(HttpResponseMessage response) => response.Headers.GetValues("X-Served-By").Single();

    [Fact]
    public async Task SamePlayerAlwaysReachesSameBackend()
    {
        await using var cluster = await Cluster.StartAsync();
        var used = new HashSet<string>();
        for (var player = 0; player < 20; player++)
        {
            var ip = $"203.0.113.{player}";
            var first = ServedBy(await cluster.GetAsync("/leaderboard", ip));
            for (var i = 0; i < 4; i++)
                Assert.Equal(first, ServedBy(await cluster.GetAsync("/leaderboard", ip)));
            used.Add(first);
        }
        Assert.Equal(2, used.Count); // and players are spread over both
    }

    [Fact]
    public async Task ForwardsPathQueryBodyAndHeaders()
    {
        await using var cluster = await Cluster.StartAsync();

        var get = await cluster.GetAsync("/leaderboard?limit=5", "203.0.113.7");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.EndsWith("/leaderboard?limit=5", await get.Content.ReadAsStringAsync());
        Assert.Equal("203.0.113.7", get.Headers.GetValues("X-Seen-Client").Single());

        var post = new HttpRequestMessage(HttpMethod.Post, "/npc/talk")
        {
            Content = new StringContent("""{"npc_id":"aaron","message":"lift the locker"}""", Encoding.UTF8, "application/json"),
        };
        post.Headers.Add("Authorization", "Bearer abc123");
        var reply = await cluster.Http.SendAsync(post);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal("""{"npc_id":"aaron","message":"lift the locker"}""", await reply.Content.ReadAsStringAsync());
        Assert.Equal("application/json; charset=utf-8", reply.Content.Headers.ContentType?.ToString());
        Assert.Equal("Bearer abc123", reply.Headers.GetValues("X-Seen-Auth").Single());
    }

    [Fact]
    public async Task UntrustedClientHeaderIsReplacedWithRealAddress()
    {
        await using var cluster = await Cluster.StartAsync(o => o.TrustCloudflareHeader = false);
        var response = await cluster.GetAsync("/x", "1.2.3.4");
        Assert.Equal("127.0.0.1", response.Headers.GetValues("X-Seen-Client").Single());
    }

    [Fact]
    public async Task CorsPreflightPassesThrough()
    {
        await using var cluster = await Cluster.StartAsync();
        var response = await cluster.Http.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/companion"));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task BackendErrorsArePassedOnWithoutEjectingTheBackend()
    {
        await using var cluster = await Cluster.StartAsync(o => o.PassiveFailureThreshold = 1);
        var response = await cluster.GetAsync("/fail", "203.0.113.1");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("model_failed", await response.Content.ReadAsStringAsync());
        Assert.All(cluster.Pool.All, b => Assert.True(b.IsHealthy));
    }

    [Fact]
    public async Task FailsOverWhenPreferredBackendIsDown()
    {
        await using var cluster = await Cluster.StartAsync();
        var player = cluster.ClientPreferring("a");
        await cluster.A.StopAsync();

        // A POST too: the connection was refused, so the request never ran on "a" and retrying is safe.
        var get = await cluster.GetAsync("/leaderboard", player);
        Assert.Equal("b", ServedBy(get));
        var post = new HttpRequestMessage(HttpMethod.Post, "/runs/end") { Content = new StringContent("{}") };
        post.Headers.Add("CF-Connecting-IP", player);
        Assert.Equal("b", ServedBy(await cluster.Http.SendAsync(post)));

        Assert.True(cluster.Pool.All.Single(b => b.Name == "a").TotalFailures >= 2);
    }

    [Fact]
    public async Task EjectedBackendIsSkippedWithoutBeingTried()
    {
        await using var cluster = await Cluster.StartAsync();
        var a = cluster.Pool.All.Single(b => b.Name == "a");
        a.ReportFailure("test", threshold: 1);
        var player = cluster.ClientPreferring("a");
        Assert.Equal("b", ServedBy(await cluster.GetAsync("/x", player)));
        Assert.Equal(0, a.TotalRequests);
    }

    [Fact]
    public async Task NoHealthyBackendGives503()
    {
        await using var cluster = await Cluster.StartAsync();
        foreach (var backend in cluster.Pool.All)
            backend.ReportFailure("test", threshold: 1);
        var response = await cluster.GetAsync("/x", "203.0.113.1");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("no_healthy_backend", await response.Content.ReadAsStringAsync());
        Assert.NotNull(response.Headers.RetryAfter);
    }

    [Fact]
    public async Task AllBackendsRefusingGives502()
    {
        await using var cluster = await Cluster.StartAsync();
        await cluster.A.StopAsync();
        await cluster.B.StopAsync();
        var response = await cluster.GetAsync("/x", "203.0.113.1");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [Fact]
    public async Task OversizedBodyIsRejected()
    {
        await using var cluster = await Cluster.StartAsync(o => o.MaxRequestBodyBytes = 100);
        var response = await cluster.Http.PostAsync("/save", new StringContent(new string('x', 1000)));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task StatusIsOnlyOnTheAdminPort()
    {
        await using var cluster = await Cluster.StartAsync();

        // On the public port, /lb/status is just another path for the backend.
        var proxied = await cluster.GetAsync("/lb/status", "203.0.113.1");
        Assert.True(proxied.Headers.Contains("X-Served-By"));

        using var admin = new HttpClient();
        var json = await admin.GetStringAsync(cluster.AdminUrl + "/lb/status");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("ConsistentHash", doc.RootElement.GetProperty("strategy").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("backends").GetArrayLength());

        var health = await admin.GetAsync(cluster.AdminUrl + "/lb/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task HealthCheckerTakesOutDeadBackend()
    {
        await using var cluster = await Cluster.StartAsync();
        var options = cluster.Lb.Services.GetRequiredService<LoadBalancerOptions>();
        options.HealthCheck.UnhealthyThreshold = 1;
        options.HealthCheck.HealthyThreshold = 1;
        using var checker = new HealthChecker(cluster.Pool, options,
            cluster.Lb.Services.GetRequiredService<ILogger<HealthChecker>>());
        var a = cluster.Pool.All.Single(b => b.Name == "a");

        await checker.ProbeAsync(a, CancellationToken.None);
        Assert.True(a.IsHealthy);

        await cluster.A.StopAsync();
        await checker.ProbeAsync(a, CancellationToken.None);
        Assert.False(a.IsHealthy);
        Assert.Contains("health check", a.LastError);
    }
}
