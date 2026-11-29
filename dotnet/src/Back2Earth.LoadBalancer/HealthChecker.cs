namespace Back2Earth.LoadBalancer;

/// <summary>Probes every backend's /health on a timer and flips it in or out of rotation.</summary>
public sealed class HealthChecker : BackgroundService
{
    private readonly BackendPool _pool;
    private readonly HealthCheckOptions _options;
    private readonly ILogger<HealthChecker> _log;
    private readonly HttpClient _client;

    public HealthChecker(BackendPool pool, LoadBalancerOptions options, ILogger<HealthChecker> log)
    {
        _pool = pool;
        _options = options.HealthCheck;
        _log = log;
        _client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds),
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
            return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.IntervalSeconds));
        try
        {
            do
            {
                await Task.WhenAll(_pool.All.Select(b => ProbeAsync(b, stoppingToken)));
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    internal async Task ProbeAsync(Backend backend, CancellationToken ct)
    {
        bool ok;
        string? error = null;
        try
        {
            using var response = await _client.GetAsync(new Uri(backend.BaseUri, _options.Path), ct);
            ok = response.IsSuccessStatusCode;
            if (!ok)
                error = $"health check returned HTTP {(int)response.StatusCode}";
        }
        catch (HttpRequestException ex)
        {
            ok = false;
            error = $"health check failed: {ex.Message}";
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            ok = false;
            error = $"health check timed out after {_options.TimeoutSeconds:0.#}s";
        }

        if (backend.ReportProbe(ok, error, _options))
        {
            if (ok)
                _log.LogInformation("Backend {Backend} is back in rotation", backend.Name);
            else
                _log.LogError("Backend {Backend} taken out of rotation: {Error}", backend.Name, error);
        }
    }

    public override void Dispose()
    {
        _client.Dispose();
        base.Dispose();
    }
}
