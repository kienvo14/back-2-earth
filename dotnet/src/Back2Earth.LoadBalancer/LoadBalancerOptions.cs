namespace Back2Earth.LoadBalancer;

/// <summary>How the balancer picks a backend for a request.</summary>
public enum BalancingStrategyKind
{
    /// <summary>
    /// Pin each player (by IP) to one backend. The default, because the companion
    /// server keeps per-player state in memory: a voice line registered by
    /// POST /npc/talk can only be fetched from the same process, and the per-IP
    /// rate limits are only accurate if one process sees all of a player's calls.
    /// </summary>
    ConsistentHash,

    /// <summary>Rotate through backends. Only safe for stateless backends.</summary>
    RoundRobin,

    /// <summary>Send to the backend with the fewest in-flight requests (per unit of weight).</summary>
    LeastConnections,
}

/// <summary>Settings bound from the "LoadBalancer" section of appsettings.json.</summary>
public sealed class LoadBalancerOptions
{
    public const string Section = "LoadBalancer";

    /// <summary>Public address the game (through Caddy) talks to.</summary>
    public string ListenUrl { get; set; } = "http://127.0.0.1:8787";

    /// <summary>Port for GET /lb/status and /lb/health. 0 turns it off.</summary>
    public int AdminPort { get; set; } = 8790;

    /// <summary>
    /// Address the admin port binds to. Loopback by default so it is never public;
    /// in a container it must be 0.0.0.0, with the port published to the host's loopback only.
    /// </summary>
    public string AdminListenAddress { get; set; } = "127.0.0.1";

    public BalancingStrategyKind Strategy { get; set; } = BalancingStrategyKind.ConsistentHash;

    public List<BackendOptions> Backends { get; set; } = [];

    /// <summary>Points on the hash ring per unit of backend weight. More points, more even spread.</summary>
    public int VirtualNodesPerWeight { get; set; } = 160;

    /// <summary>How many backends to try when a connection cannot be opened.</summary>
    public int MaxAttempts { get; set; } = 2;

    /// <summary>Whole-request budget. Voice synthesis can take ~10 s, so keep this generous.</summary>
    public double RequestTimeoutSeconds { get; set; } = 30;

    /// <summary>Request bodies are buffered so a refused connection can be retried elsewhere.</summary>
    public int MaxRequestBodyBytes { get; set; } = 1 << 20;

    /// <summary>Consecutive proxy failures before a backend is taken out without waiting for a health check.</summary>
    public int PassiveFailureThreshold { get; set; } = 3;

    /// <summary>
    /// Use the CF-Connecting-IP header as the player's identity. Only safe while the
    /// firewall lets nothing but Cloudflare reach the server (true in production).
    /// </summary>
    public bool TrustCloudflareHeader { get; set; } = true;

    public HealthCheckOptions HealthCheck { get; set; } = new();

    /// <summary>Throws with every problem found, so a bad config fails at startup, not at first request.</summary>
    public void Validate()
    {
        var errors = new List<string>();
        if (Backends.Count == 0)
            errors.Add("LoadBalancer:Backends needs at least one backend.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var backend in Backends)
        {
            if (string.IsNullOrWhiteSpace(backend.Name))
                errors.Add("Every backend needs a Name.");
            else if (!names.Add(backend.Name))
                errors.Add($"Backend name '{backend.Name}' is used twice.");

            if (!Uri.TryCreate(backend.Url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                errors.Add($"Backend '{backend.Name}': Url '{backend.Url}' must be an absolute http(s) URL.");
            else if (uri.AbsolutePath != "/" || uri.Query.Length > 0)
                errors.Add($"Backend '{backend.Name}': Url '{backend.Url}' must not have a path or query.");

            if (backend.Weight is < 1 or > 100)
                errors.Add($"Backend '{backend.Name}': Weight must be 1-100.");
        }

        if (MaxAttempts < 1) errors.Add("MaxAttempts must be at least 1.");
        if (RequestTimeoutSeconds <= 0) errors.Add("RequestTimeoutSeconds must be positive.");
        if (MaxRequestBodyBytes < 1) errors.Add("MaxRequestBodyBytes must be positive.");
        if (PassiveFailureThreshold < 1) errors.Add("PassiveFailureThreshold must be at least 1.");
        if (VirtualNodesPerWeight is < 1 or > 1000) errors.Add("VirtualNodesPerWeight must be 1-1000.");
        if (AdminPort is < 0 or > 65535) errors.Add("AdminPort must be 0-65535.");
        if (!System.Net.IPAddress.TryParse(AdminListenAddress, out _)) errors.Add("AdminListenAddress must be an IP address.");
        if (!Uri.TryCreate(ListenUrl, UriKind.Absolute, out var listen))
            errors.Add($"ListenUrl '{ListenUrl}' is not a URL.");
        else if (AdminPort != 0 && listen.Port == AdminPort)
            errors.Add("AdminPort must differ from the ListenUrl port.");

        var hc = HealthCheck;
        if (hc.IntervalSeconds <= 0 || hc.TimeoutSeconds <= 0) errors.Add("HealthCheck interval and timeout must be positive.");
        if (hc.HealthyThreshold < 1 || hc.UnhealthyThreshold < 1) errors.Add("HealthCheck thresholds must be at least 1.");
        if (!hc.Path.StartsWith('/')) errors.Add("HealthCheck:Path must start with '/'.");

        if (errors.Count > 0)
            throw new InvalidOperationException("Invalid load balancer config:\n  " + string.Join("\n  ", errors));
    }
}

public sealed class BackendOptions
{
    /// <summary>Stable id. The hash ring uses it, so changing a backend's port keeps players where they are.</summary>
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public int Weight { get; set; } = 1;
}

public sealed class HealthCheckOptions
{
    public bool Enabled { get; set; } = true;
    public string Path { get; set; } = "/health";
    public double IntervalSeconds { get; set; } = 5;
    public double TimeoutSeconds { get; set; } = 2;
    /// <summary>Passing probes in a row before a down backend gets traffic again.</summary>
    public int HealthyThreshold { get; set; } = 2;
    /// <summary>Failing probes in a row before a backend is taken out.</summary>
    public int UnhealthyThreshold { get; set; } = 2;
}
