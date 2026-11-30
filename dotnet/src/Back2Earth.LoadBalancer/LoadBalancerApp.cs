using System.Text.Json;

namespace Back2Earth.LoadBalancer;

/// <summary>Builds the load balancer host. Split from Program so tests can start it with their own options.</summary>
public static class LoadBalancerApp
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <param name="options">Use these instead of the "LoadBalancer" config section (tests).</param>
    public static WebApplication Create(string[] args, LoadBalancerOptions? options = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        options ??= builder.Configuration.GetSection(LoadBalancerOptions.Section).Get<LoadBalancerOptions>()
                    ?? new LoadBalancerOptions();
        options.Validate();

        var urls = new List<string> { options.ListenUrl };
        if (options.AdminPort > 0)
            urls.Add($"http://{options.AdminListenAddress}:{options.AdminPort}"); // loopback by default: never public
        builder.WebHost.UseUrls([.. urls]);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false; // the backend's own Server header passes through
            kestrel.Limits.MaxRequestBodySize = options.MaxRequestBodyBytes;
        });

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<BackendPool>();
        builder.Services.AddSingleton(sp => BalancingStrategies.Create(options, sp.GetRequiredService<BackendPool>()));
        builder.Services.AddSingleton<Forwarder>();
        builder.Services.AddHostedService<HealthChecker>();

        var app = builder.Build();
        var forwarder = app.Services.GetRequiredService<Forwarder>();
        var pool = app.Services.GetRequiredService<BackendPool>();
        var strategy = app.Services.GetRequiredService<IBalancingStrategy>();

        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Back2Earth.LoadBalancer");
        log.LogInformation("Balancing {Listen} over {Count} backends ({Strategy}): {Backends}",
            options.ListenUrl, pool.All.Count, strategy.Name,
            string.Join(", ", pool.All.Select(b => $"{b.Name}={b.BaseUri}")));

        // One terminal handler, no routing: the admin port answers status, every
        // other request on the public port is proxied as-is (including /lb/... paths).
        app.Run(context =>
            options.AdminPort > 0 && context.Connection.LocalPort == options.AdminPort
                ? HandleAdminAsync(context, pool, strategy)
                : forwarder.ForwardAsync(context));

        return app;
    }

    private static async Task HandleAdminAsync(HttpContext context, BackendPool pool, IBalancingStrategy strategy)
    {
        var path = context.Request.Path.Value;
        var healthy = pool.All.Count(b => b.IsHealthy);
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";

        if (path == "/lb/health")
        {
            context.Response.StatusCode = healthy > 0 ? 200 : 503;
            await context.Response.WriteAsync(JsonSerializer.Serialize(new { ok = healthy > 0, healthy, total = pool.All.Count }, Json));
            return;
        }

        if (path == "/lb/status")
        {
            var status = new
            {
                strategy = strategy.Name,
                healthy,
                total = pool.All.Count,
                backends = pool.All.Select(b => new
                {
                    name = b.Name,
                    url = b.BaseUri.ToString(),
                    weight = b.Weight,
                    healthy = b.IsHealthy,
                    activeRequests = b.ActiveRequests,
                    totalRequests = b.TotalRequests,
                    totalFailures = b.TotalFailures,
                    lastError = b.LastError,
                    lastProbe = b.LastProbe,
                }),
            };
            await context.Response.WriteAsync(JsonSerializer.Serialize(status, Json));
            return;
        }

        context.Response.StatusCode = 404;
        await context.Response.WriteAsync("""{"error":"not_found"}""");
    }
}
