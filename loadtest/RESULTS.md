# Load test results

This file records what the load balancer and Redis cost in latency, and what they buy in uptime.

`tools/loadtest.sh` runs the test, and the **Load test** workflow runs it on GitHub. Each run sends 200 simulated players for 90 s at full load. Each player has their own IP and plays at the game's pace:
- reads the leaderboard every second
- asks ECHO for a line every 6 s
- chats with the crew twice every 14 s
- starts and reports a run every 10 s

40 s in, one backend is stopped for 30 s. The backends run in mock AI mode, so these numbers cover our own stack (balancer, backends, Redis, Postgres), not Gemini or ElevenLabs. Everything runs on one shared GitHub runner. Read the numbers as a baseline to compare future changes against, not as production capacity.

## Baseline vs full stack (run [46341076397](https://github.com/kienvo14/back-2-earth/actions/runs/46341076397), commit `b633309`)

Both setups ran on the same runner, one after the other, each on a fresh database:
- **Baseline:** one backend reached directly, with no balancer and no Redis.
- **Full stack:** balancer, three backends and Redis.

| | Baseline | Full stack | Difference |
|---|---|---|---|
| Requests completed | 22,041 | **31,126** | Baseline completed **9,085 fewer (29%)** |
| Failed requests | 1.10% | **0.00%** | Full stack had **no failures**, through the outage too |
| Latency p50 | 1.0 ms | 1.6 ms | +0.6 ms |
| Latency p95, normal operation | 5.3 ms | 6.9 ms | +1.6 ms |
| Latency p95, whole run | 5.5 ms | 7.0 ms | +1.5 ms |

**What the balancer and Redis buy: the game stays up.** When the only backend stopped, every player hung for the 30 s outage. That is why the baseline completed 9,085 fewer requests, roughly 30 s of all 200 players frozen. With the full stack, the balancer moved the affected players to the other two backends, and none of the 31,126 requests failed.

**What they cost: about 1.5 ms per request.** Each request takes one extra network hop (the balancer) and one Redis round trip (the shared rate limit). That is invisible next to an AI reply, which takes hundreds of milliseconds to seconds.

**Throughput is not a capacity result.** Paced players set the request rate, so 190.6/s versus 268.7/s only reflects the baseline's stalled requests, not what either setup could handle. Finding the maximum needs a stress test that raises the arrival rate until latency breaks.

### Per endpoint, p95

| Endpoint | Baseline | Full stack, this run | Full stack, previous run (`b6bd5df`) |
|---|---|---|---|
| `leaderboard` | 1.8 ms | 3.5 ms | 7.3 ms |
| `companion` (ECHO) | 0.4 ms | 1.8 ms | 3.0 ms |
| `npc_talk` | 0.4 ms | not reported* | 3.3 ms |
| `escape_talk` | 0.5 ms | not reported* | 3.5 ms |
| `run_start` | 3.6 ms | not reported* | **110 ms** |
| `run_end` | 11.8 ms | not reported* | **167 ms** |

\* GitHub shows at most 10 notices per step and the report printed more, so these were cut off. The report now prints two lines per setup.

## Full stack only (run [46340462334](https://github.com/kienvo14/back-2-earth/actions/runs/46340462334), commit `b6bd5df`)

- **Requests:** 30,913 at 267.1/s, **0.00% failed** with `backend-2` stopped for 30 s.
- **Latency:** p50 2.3 ms, p95 21.4 ms.
- **Traffic per backend:** backend-1 11,597, backend-2 7,113 (it was down for 30 s), backend-3 12,208.
- **Failover:** the balancer saw 3 refused connections on `backend-2` and retried each one on another backend. Players saw none of them.

## Measurement issues found, and fixed for the next run

1. **The outage window was mistimed.** The baseline run first downloaded the k6 image, so k6 started 10–20 s later than the script assumed. The outage landed in what k6 labelled `before`, and both runs reported "0 failed during the outage", which is wrong for the baseline. Fix: the script now picks the outage at fixed clock times, passes them to k6 (`OUTAGE_FROM`/`OUTAGE_TO`), and pulls the k6 image before starting.
2. **Stuck requests weren't counted as failures.** k6 waited up to 60 s on a dead backend, so the outage showed up as missing requests instead of errors. Fix: requests now time out after 5 s, closer to the game's own short timeouts. The baseline's outage will now show as failed requests.
3. **Endpoint notices were cut off.** See the footnote above. Fixed.

## Where to optimise next

1. **Postgres writes** (`run_start`, `run_end`). They are the slowest endpoints in every run: 110 and 167 ms p95 in the full stack's first run, and 3.6 and 11.8 ms in the baseline. The gap between runs needs a closer look. One likely cause is three backends' connection pools competing for one Postgres on a shared runner. Others are a commit per insert, 20-event batches into the TimescaleDB hypertable, and the leaderboard view being recomputed on every win.
2. **The leaderboard view** is computed on every `GET /leaderboard`, the most frequent call. Caching it in Redis for a second or two would remove most of that load.
3. **A stress test** (k6 `ramping-arrival-rate`) to find the real capacity of one backend versus three.
