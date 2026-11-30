# Back2Earth C# services

ASP.NET Core (.NET 10) services for the Back2Earth backend. Godot ignores this folder (`.gdignore`).

| Project | What it is |
|---|---|
| `src/Back2Earth.Backend` | The game backend in C#: a drop-in replacement for `server/companion_server.py` |
| `src/Back2Earth.LoadBalancer` | Reverse proxy that spreads players over several backend processes |
| `tests/Back2Earth.Backend.Tests` | The Python test suite ported to xUnit, plus Postgres integration tests |
| `tests/Back2Earth.LoadBalancer.Tests` | xUnit unit and end-to-end tests |

## Backend

A port of the Python backend (`companion_server.py`, `escape_dialogue.py`, `game_db.py`, `save_games.py`). It does everything the Python version does:

- **ECHO and crewmate chat** through Google Gemini, with key rotation and a rest period for rate-limited keys, or through Anthropic.
- **Voice lines** from ElevenLabs, generated only when the game asks for them and cached by line id.
- **Escape crew dialogue.** The model's chosen action is checked against an allowlist, and Aaron and Dhan keep separate memories.
- **Accounts, runs and the leaderboard** in Postgres/TimescaleDB, with anti-cheat run timing and a login lockout.
- **Versioned cloud saves**, using the same checkpoint validation as `SaveGame.compatible()` in Godot.

### Drop-in compatibility

- **Configuration:** the same environment variables (`COMPANION_PORT`, `GEMINI_API_KEY(S)`, `ELEVENLABS_API_KEY`, `DATABASE_URL`, `TEXT_CALLS_PER_DAY`, …), so it runs from the existing `/etc/back2earth/companion.env`.
- **API:** the same routes, status codes, error strings, rate-limit buckets and CORS headers. Path matching is exact, query strings included, as in the Python handler.
- **Data:** the same database schema (`server/schema.sql`).
- **Passwords:** scrypt hashes in the same `scrypt$N$r$p$salt$hash` format, so existing accounts keep logging in. .NET has no scrypt, so it is implemented here (RFC 7914) and tested against the RFC vectors and against hashes produced by Python's `hashlib.scrypt`.
- **Voice line ids:** the same `/npc/audio/<id>.mp3` scheme.
- **Python's rules for types and lengths.** `3.0` counts as an integer, `true` is never a number, and lengths are counted in code points, not UTF-16 units (an emoji is 1 character, as in Python). Prompts and size limits use a `json.dumps`-compatible writer, so the model sees exactly the same text.
- **Identifying it:** `GET /health` adds `"implementation": "dotnet"`.

### Differences from the Python version

- **Database connections:** Npgsql's connection pool replaces Python's single shared connection behind a lock, so database calls no longer queue. A dropped pooled connection is retried once.
- **Run event reports:** a run's report of up to 300 events is written in one batched round trip.
- **Local dev store:** `B2E_IN_MEMORY_DB=1` gives a throwaway in-memory accounts and leaderboard store. It replaces `server/dev_save_server.py`.

### Shared state in Redis

With `REDIS_URL` set (for example `redis://localhost:6379`, or `rediss://` for TLS), every backend instance shares three things:

| What | How |
|---|---|
| Per-player rate limits | An atomic token bucket in a Lua script. It uses Redis's own clock (`TIME`), so instances whose clocks drift still agree. |
| Daily AI spend caps | One counter per UTC day, so 3 instances spend 1× the cap, not 3×. |
| Voice lines | Line text and MP3s are kept for a day. A Redis lock (`LockTake`) makes sure each line is synthesized, and paid for, once across all instances. The others wait for the result. |

Any instance can then serve a voice line another one wrote. Sticky routing in the load balancer becomes an optimisation rather than a requirement, and a failover no longer loses pending audio.

If Redis goes down, the game keeps working:
- The client fails fast (`BacklogPolicy.FailFast`, 1 s timeouts) instead of making players wait.
- Each call falls back to that process's in-memory state.
- One warning is logged every 30 s at most.

`GET /health` reports `"shared_state"` as `local`, `redis` or `redis-down`. `REDIS_PREFIX` (default `b2e:`) lets several deployments share one Redis. This needs Redis 5 or later.

### Switching over

Because both backends behave the same, the load balancer can run Python and C# instances side by side. `IMPL=mixed tools/run_lb_local.sh` shows this. The C# instances can take more of the traffic until the Python ones are retired, with no change to the game or Caddy.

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
tools/run_lb_local.sh                 # 3 mock Python backends + the balancer
IMPL=dotnet tools/run_lb_local.sh     # 3 C# backends
IMPL=mixed tools/run_lb_local.sh      # Python and C# side by side
dotnet run --project dotnet/src/Back2Earth.Backend   # one backend on :8787, like companion_server.py
dotnet test dotnet/Back2Earth.Server.slnx
```

The Postgres tests run when `TEST_DATABASE_URL` points at a disposable Postgres with TimescaleDB. CI starts one. Without it they are skipped.

Settings are in [appsettings.json](src/Back2Earth.LoadBalancer/appsettings.json). Any of them can be overridden with environment variables, for example `LoadBalancer__Strategy=LeastConnections` or `LoadBalancer__Backends__0__Url=http://10.0.0.5:8801`.

## Known limits

- **Python backends keep per-process state.** Only the C# backend uses Redis. While Python instances are still in the pool, their rate limits and spend caps are counted separately, and their voice lines still need sticky routing, which the load balancer's default consistent hashing provides.
- **A failover drops pending voice lines.** A player who moves to another backend loses any voice lines not yet fetched from the old one. The game already falls back to text when audio fails.
