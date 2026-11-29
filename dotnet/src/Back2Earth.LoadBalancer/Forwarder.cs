using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Primitives;

namespace Back2Earth.LoadBalancer;

/// <summary>Reverse-proxies one request to a backend chosen by the strategy, failing over on refused connections.</summary>
public sealed class Forwarder : IDisposable
{
    private const string ClientIpHeader = "CF-Connecting-IP";

    // Per-connection headers (RFC 9110 §7.6.1) that must not be passed on, plus
    // Host (set for the backend) and Content-Length (recomputed from the buffered body).
    private static readonly HashSet<string> SkippedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host", "Content-Length",
    };

    private readonly IBalancingStrategy _strategy;
    private readonly LoadBalancerOptions _options;
    private readonly ILogger<Forwarder> _log;
    private readonly HttpMessageInvoker _invoker;
    private readonly TimeSpan _timeout;

    public Forwarder(IBalancingStrategy strategy, LoadBalancerOptions options, ILogger<Forwarder> log)
    {
        _strategy = strategy;
        _options = options;
        _log = log;
        _timeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
        // HttpMessageInvoker, not HttpClient: no default timeout or base address to fight with.
        _invoker = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None, // pass bytes through untouched
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        });
    }

    public async Task ForwardAsync(HttpContext context)
    {
        byte[]? body;
        try
        {
            body = await ReadBodyAsync(context.Request, context.RequestAborted);
        }
        catch (BadHttpRequestException ex) // over MaxRequestBodySize, or a malformed body
        {
            await WriteErrorAsync(context, ex.StatusCode, ex.StatusCode == 413 ? "body_too_large" : "bad_request");
            return;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        var clientKey = ClientKey(context);
        var attempts = 0;
        foreach (var backend in _strategy.Rank(clientKey))
        {
            if (!backend.IsHealthy)
                continue;
            if (attempts++ >= _options.MaxAttempts)
                break;
            if (await TryForwardAsync(context, backend, body, clientKey))
                return;
        }

        if (attempts == 0)
        {
            _log.LogError("No healthy backend for {Method} {Path}", context.Request.Method, context.Request.Path);
            context.Response.Headers.RetryAfter = "5";
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "no_healthy_backend");
        }
        else
        {
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "bad_gateway");
        }
    }

    /// <summary>
    /// Sends to one backend. Returns false only when the connection could not be
    /// opened, so the request never reached the backend and is safe to send to
    /// another one, even a POST. Everything else is final.
    /// </summary>
    private async Task<bool> TryForwardAsync(HttpContext context, Backend backend, byte[]? body, string clientKey)
    {
        using var request = BuildRequest(context, backend, body, clientKey);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        cts.CancelAfter(_timeout);

        backend.BeginRequest();
        try
        {
            HttpResponseMessage response;
            try
            {
                response = await _invoker.SendAsync(request, cts.Token);
            }
            catch (HttpRequestException ex) when (NeverReachedBackend(ex, context.Request.Method))
            {
                Fail(backend, ex.Message);
                return false;
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return true; // player went away; nothing to answer
            }
            catch (OperationCanceledException) when (!cts.IsCancellationRequested)
            {
                // Neither the player nor our request timeout cancelled it, so it was the
                // handler's ConnectTimeout: no connection, so trying the next backend is safe.
                Fail(backend, "connect timed out");
                return false;
            }
            catch (OperationCanceledException)
            {
                Fail(backend, $"timed out after {_timeout.TotalSeconds:0.#}s");
                await WriteErrorAsync(context, StatusCodes.Status504GatewayTimeout, "gateway_timeout");
                return true;
            }
            catch (HttpRequestException ex)
            {
                // Connected, then broke: the backend may have acted on it, so no retry.
                Fail(backend, ex.Message);
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "bad_gateway");
                return true;
            }

            using (response)
            {
                // Any answer, 5xx included, means the process is up. The companion
                // server returns 502 on purpose when the AI model fails, and the
                // game shows a fallback line, so that must not eject the backend.
                backend.ReportSuccess();
                await CopyResponseAsync(context, response, cts.Token);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or HttpRequestException)
        {
            // Failed mid-response: the status line is already out, so all we can do is drop the connection.
            if (!context.RequestAborted.IsCancellationRequested)
                _log.LogWarning("Response from {Backend} broke off: {Error}", backend.Name, ex.Message);
            context.Abort();
            return true;
        }
        finally
        {
            backend.EndRequest();
        }
    }

    /// <summary>
    /// True when the TCP connection was never made (refused, unreachable, DNS),
    /// so retrying elsewhere cannot run the request twice. For idempotent methods
    /// any connection-level error qualifies.
    /// </summary>
    internal static bool NeverReachedBackend(HttpRequestException ex, string method)
    {
        if (ex.HttpRequestError == HttpRequestError.NameResolutionError)
            return true;
        if (ex.HttpRequestError != HttpRequestError.ConnectionError)
            return false;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
            return true;
        if (ex.InnerException is TimeoutException) // ConnectTimeout, on runtimes that report it this way
            return true;
        return ex.InnerException is SocketException
        {
            SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostUnreachable
                or SocketError.NetworkUnreachable or SocketError.HostNotFound
        };
    }

    private void Fail(Backend backend, string error)
    {
        _log.LogWarning("Backend {Backend} failed: {Error}", backend.Name, error);
        if (backend.ReportFailure(error, _options.PassiveFailureThreshold))
            _log.LogError("Backend {Backend} taken out after {Count} failures in a row; health checks will bring it back",
                backend.Name, _options.PassiveFailureThreshold);
    }

    /// <summary>The player's identity for stickiness, also passed to the backend for its per-IP rate limits.</summary>
    internal string ClientKey(HttpContext context)
    {
        if (_options.TrustCloudflareHeader
            && context.Request.Headers.TryGetValue(ClientIpHeader, out var cf)
            && !StringValues.IsNullOrEmpty(cf))
        {
            var value = cf.ToString().Trim();
            return value.Length <= 64 ? value : value[..64];
        }
        return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        var hasBody = request.ContentLength > 0 || request.Headers.ContainsKey("Transfer-Encoding");
        if (!hasBody)
            return null;
        // Buffered (bounded by Kestrel's MaxRequestBodySize) so a retry can resend it.
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private HttpRequestMessage BuildRequest(HttpContext context, Backend backend, byte[]? body, string clientKey)
    {
        var incoming = context.Request;
        // Concatenate instead of new Uri(base, path): a path like "//evil.example/x"
        // would otherwise be read as a different host.
        var target = new Uri(backend.Authority + incoming.Path.ToUriComponent() + incoming.QueryString.ToUriComponent());
        var request = new HttpRequestMessage(new HttpMethod(incoming.Method), target)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (body is not null)
            request.Content = new ByteArrayContent(body);
        else if (HttpMethods.IsPost(incoming.Method) || HttpMethods.IsPut(incoming.Method) || HttpMethods.IsPatch(incoming.Method))
            request.Content = new ByteArrayContent([]); // explicit Content-Length: 0

        foreach (var (name, values) in incoming.Headers)
        {
            if (SkippedHeaders.Contains(name)
                || name.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase)
                || name.Equals(ClientIpHeader, StringComparison.OrdinalIgnoreCase))
                continue;
            var array = values.ToArray();
            if (!request.Headers.TryAddWithoutValidation(name, array))
                request.Content?.Headers.TryAddWithoutValidation(name, array);
        }

        // The backend rate-limits per CF-Connecting-IP. Always set it to the identity
        // we balanced on, so it is right even without Cloudflare (local runs) and a
        // client can't spoof it when the header isn't trusted.
        request.Headers.TryAddWithoutValidation(ClientIpHeader, clientKey);

        var remote = context.Connection.RemoteIpAddress?.ToString();
        var forwardedFor = incoming.Headers["X-Forwarded-For"].ToString();
        if (remote is not null)
            forwardedFor = forwardedFor.Length > 0 ? $"{forwardedFor}, {remote}" : remote;
        if (forwardedFor.Length > 0)
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        if (!incoming.Headers.ContainsKey("X-Forwarded-Proto"))
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", incoming.Scheme);

        return request;
    }

    private static async Task CopyResponseAsync(HttpContext context, HttpResponseMessage response, CancellationToken ct)
    {
        var outgoing = context.Response;
        var status = (int)response.StatusCode;
        outgoing.StatusCode = status;

        foreach (var (name, values) in response.Headers)
        {
            if (!SkippedHeaders.Contains(name))
                outgoing.Headers[name] = values.ToArray();
        }
        foreach (var (name, values) in response.Content.Headers)
            outgoing.Headers[name] = values.ToArray();

        // 204/304 and HEAD must not carry a body. The Python server writes "{}" on
        // its 204 CORS preflight answer, which Kestrel would reject, so drop it.
        if (status is StatusCodes.Status204NoContent or StatusCodes.Status304NotModified
            || HttpMethods.IsHead(context.Request.Method))
        {
            outgoing.Headers.ContentLength = null;
            return;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await stream.CopyToAsync(outgoing.Body, ct);
    }

    /// <summary>JSON error in the backend's own shape, with CORS so the web build can read it.</summary>
    internal static async Task WriteErrorAsync(HttpContext context, int status, string error)
    {
        if (context.Response.HasStarted)
            return;
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.AccessControlAllowOrigin = "*";
        await context.Response.WriteAsync($$"""{"error":"{{error}}"}""");
    }

    public void Dispose() => _invoker.Dispose();
}
