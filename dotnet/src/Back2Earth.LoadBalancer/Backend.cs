namespace Back2Earth.LoadBalancer;

/// <summary>One companion-server process and what the balancer knows about it. Thread-safe.</summary>
public sealed class Backend
{
    private readonly object _gate = new();
    private volatile bool _healthy = true;
    private int _active;
    private long _requests;
    private long _failures;
    // Guarded by _gate.
    private int _probeSuccesses;
    private int _probeFailures;
    private int _passiveFailures;
    private string? _lastError;
    private DateTimeOffset? _lastProbe;

    public Backend(string name, Uri baseUri, int weight = 1)
    {
        Name = name;
        BaseUri = baseUri;
        Weight = weight;
        Authority = baseUri.GetLeftPart(UriPartial.Authority);
    }

    public string Name { get; }
    public Uri BaseUri { get; }
    public int Weight { get; }

    /// <summary>"http://host:port", for building target URLs without Uri's relative-path rules.</summary>
    public string Authority { get; }

    /// <summary>Backends start healthy so the balancer serves traffic before the first probe.</summary>
    public bool IsHealthy => _healthy;
    public int ActiveRequests => Volatile.Read(ref _active);
    public long TotalRequests => Interlocked.Read(ref _requests);
    public long TotalFailures => Interlocked.Read(ref _failures);

    public string? LastError { get { lock (_gate) return _lastError; } }
    public DateTimeOffset? LastProbe { get { lock (_gate) return _lastProbe; } }

    public void BeginRequest()
    {
        Interlocked.Increment(ref _active);
        Interlocked.Increment(ref _requests);
    }

    public void EndRequest() => Interlocked.Decrement(ref _active);

    /// <summary>The backend answered (any status). Clears the passive failure streak.</summary>
    public void ReportSuccess()
    {
        lock (_gate) _passiveFailures = 0;
    }

    /// <summary>A proxied request could not reach the backend. Returns true if this took it out.</summary>
    public bool ReportFailure(string error, int threshold)
    {
        Interlocked.Increment(ref _failures);
        lock (_gate)
        {
            _lastError = error;
            _passiveFailures++;
            _probeSuccesses = 0; // a recovering backend must pass fresh probes
            if (_healthy && _passiveFailures >= threshold)
            {
                _healthy = false;
                return true;
            }
            return false;
        }
    }

    /// <summary>Result of an active health probe. Returns true if the healthy state flipped.</summary>
    public bool ReportProbe(bool ok, string? error, HealthCheckOptions options)
    {
        lock (_gate)
        {
            _lastProbe = DateTimeOffset.UtcNow;
            if (ok)
            {
                _probeFailures = 0;
                _probeSuccesses++;
                if (!_healthy && _probeSuccesses >= options.HealthyThreshold)
                {
                    _healthy = true;
                    _passiveFailures = 0;
                    _lastError = null;
                    return true;
                }
                return false;
            }

            _probeSuccesses = 0;
            _probeFailures++;
            _lastError = error;
            if (_healthy && _probeFailures >= options.UnhealthyThreshold)
            {
                _healthy = false;
                return true;
            }
            return false;
        }
    }
}

/// <summary>The configured backends, in config order.</summary>
public sealed class BackendPool
{
    public BackendPool(LoadBalancerOptions options)
    {
        All = options.Backends
            .Select(b => new Backend(b.Name, new Uri(b.Url), b.Weight))
            .ToArray();
    }

    public IReadOnlyList<Backend> All { get; }
}
