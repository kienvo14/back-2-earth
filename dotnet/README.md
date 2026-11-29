# Back2Earth C# services

ASP.NET Core (.NET 10) services for the Back2Earth backend. Godot ignores this folder (`.gdignore`).

| Project | What it is |
|---|---|
| `src/Back2Earth.LoadBalancer` | Reverse proxy that spreads players over several companion-server processes |
| `tests/Back2Earth.LoadBalancer.Tests` | xUnit unit and end-to-end tests |

The C# port of the companion server (`server/companion_server.py`) comes next.

## Load balancer

```
browser ── Cloudflare ── Caddy ── load balancer :8787 ─┬─ companion-1 :8801
                                    admin :8790 (local) ├─ companion-2 :8802
                                                        └─ companion-3 :8803
```

It takes the companion server's old place on `127.0.0.1:8787`, so neither Caddy nor the game needs to change.

### Why consistent hashing by default

The companion server keeps per-player state in memory:

- **Voice lines.** `POST /npc/talk` returns `audio_url: /npc/audio/<id>.mp3`. That id is only registered in the process that wrote the line, so the MP3 fetch must reach the same process.
- **Rate limits.** The per-IP token buckets are only accurate if one process sees all of a player's calls.

Round-robin breaks both. The balancer therefore puts each player (keyed on `CF-Connecting-IP`) on a consistent hash ring, with 160 virtual nodes per unit of weight. Each player always reaches the same backend. When a backend goes down, only its players move, about 1/N of them, and they return when it recovers. `RoundRobin` and `LeastConnections` are also available for stateless backends.

### Failure handling

- **Active health checks:** `GET /health` every 5 s. A backend is taken out after 2 failures in a row and comes back after 2 passes.
- **Passive ejection:** a backend is taken out after 3 proxy failures in a row, without waiting for the next probe.
- **Safe retries:** a request moves to the next backend on the ring only if the TCP connection was never opened (refused, unreachable or connect timeout). Such a request never ran, so retrying a `POST` such as `/runs/end` cannot double-count it. Once connected, a failure is final (502 or 504).
- **Upstream 5xx passes through.** The companion server returns 502 on purpose when the AI model fails, and the game then shows a fallback line. That is not a sick backend, so it does not count against it.
- **No healthy backend:** `503 {"error":"no_healthy_backend"}` with `Retry-After`.

### Proxying details

- **Request bodies** are buffered, up to 1 MB, so a refused request can be resent to another backend.
- **Headers:** hop-by-hop headers are stripped. `X-Forwarded-For` and `X-Forwarded-Proto` are added.
- **`CF-Connecting-IP`** is always set to the identity used for balancing. The backend's rate limits therefore work without Cloudflare too, and clients cannot spoof it when `TrustCloudflareHeader` is off.
- **Bodiless responses:** 204, 304 and HEAD responses are sent without a body. The Python server writes `{}` on its 204 preflight answer, which Kestrel would otherwise reject.
- **Target URLs** are built by concatenation, so a path such as `//evil.example/x` cannot redirect the proxy to another host.

### Status

The status endpoints listen on loopback only and are never reachable through the public port:

```sh
curl http://127.0.0.1:8790/lb/status   # per-backend health, in-flight, totals, last error
curl http://127.0.0.1:8790/lb/health   # 200 if any backend is healthy
```

## Run

```sh
tools/run_lb_local.sh          # 3 mock companion servers + the balancer
dotnet test dotnet/Back2Earth.Server.slnx
```

Settings are in [appsettings.json](src/Back2Earth.LoadBalancer/appsettings.json). Any of them can be overridden with environment variables, for example `LoadBalancer__Strategy=LeastConnections` or `LoadBalancer__Backends__0__Url=http://10.0.0.5:8801`.

## Known limits

- **Daily spend caps are per process.** `TEXT_CALLS_PER_DAY` and `TTS_CHARS_PER_DAY` are counted in each companion server's memory, so N backends allow N times the cap. Divide the caps by N when running several backends, until the C# backend keeps the counters in Postgres.
- **A failover drops pending voice lines.** A player who moves to another backend loses any voice lines not yet fetched from the old one. The game already falls back to text when audio fails.
