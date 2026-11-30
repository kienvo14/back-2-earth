# Load test results

This file records what the load balancer and Redis cost in latency, and what they buy in uptime.

`tools/loadtest.sh` runs the test, and the **Load test** workflow runs it on GitHub. Each run sends 200 simulated players for 90 s at full load. Each player has their own IP and plays at the game's pace:
- reads the leaderboard every second
- asks ECHO for a line every 6 s
- chats with the crew twice every 14 s
- starts and reports a run every 10 s

40 s in, one backend is stopped for 30 s. Requests time out after 5 s, as the game's own calls do.

Two setups run on the same runner, one after the other, each on a fresh database:
- **Baseline:** one backend reached directly, with no balancer and no Redis.
- **Full stack:** balancer, three backends and Redis.

The backends run in mock AI mode, so the numbers cover our own stack (balancer, backends, Redis, Postgres), not Gemini or ElevenLabs. Everything runs on one shared GitHub runner. Read the numbers as a baseline to compare future changes against, not as production capacity.

## Latest: run [46342583565](https://github.com/kienvo14/back-2-earth/actions/runs/46342583565), commit `ab03e69`

| | Baseline | Full stack | Difference |
|---|---|---|---|
| Requests completed | 23,016 | **31,072** | Baseline completed **8,056 fewer (26%)** |
| Failed, whole run | 4.86% | **0.00%** | |
| Failed during the outage¹ | **28.69%** (1,119 of 3,900) | **0.00%** (0 of 11,983) | |
| Requests served during the outage¹ | 2,781 | **11,983** | Full stack served **4.3×** as many |
| Latency p50 | 1.3 ms | 2.0 ms | +0.7 ms |
| Latency p95, normal operation | 9.7 ms | 11.6 ms | +1.9 ms |

¹ The outage window is the 30 s the backend is down plus 10 s while it rejoins.

**What the balancer and Redis buy: the game stays up through a backend failure.**
- **Baseline:** losing its only backend broke the game for everyone. During the outage window 28.7% of requests failed. Players spent so long waiting on 5 s timeouts that they could only attempt a third as many requests as normal.
- **Full stack:** the balancer moved the affected players to the two healthy backends. None of the 31,072 requests failed, during the outage or at any other time.

**What they cost: about 1.5 ms per request.** Each request takes one extra network hop (the balancer) and one Redis round trip (the shared rate limit). That is invisible next to an AI reply, which takes hundreds of milliseconds to seconds.

**Throughput is not a capacity result.** Paced players set the request rate. The lower baseline figure (198.7/s versus 268.0/s) comes from the outage, not from what either setup could handle. Finding the maximum needs a stress test that raises the arrival rate until latency breaks.

### Per endpoint, p95

| Endpoint | Baseline | Full stack | Difference |
|---|---|---|---|
| `leaderboard` | 2.9 ms | 4.6 ms | +1.7 ms |
| `companion` (ECHO) | 0.7 ms | 2.3 ms | +1.6 ms |
| `npc_talk` | 0.7 ms | 2.3 ms | +1.6 ms |
| `escape_talk` | 0.8 ms | 2.4 ms | +1.6 ms |
| `run_start` | 3.3 ms | 4.7 ms | +1.4 ms |
| `run_end` | 21.3 ms | 20.1 ms | about the same |

The overhead is a near-constant 1.4–1.7 ms on every endpoint, which is the hop plus the Redis check. `run_end` is the slowest endpoint in both setups. It updates the run and inserts 20 events into the TimescaleDB hypertable, and that database work outweighs the routing cost.

## Earlier runs

| Run | Commit | What it showed |
|---|---|---|
| [46341076397](https://github.com/kienvo14/back-2-earth/actions/runs/46341076397) | `b633309` | First comparison. Full stack 0.00% failed; baseline completed 29% fewer requests. The baseline's outage was undercounted (1.10% failed): k6 started late while its image downloaded, so the outage window was mistimed, and with k6's 60 s default timeout, stuck requests went missing instead of failing. Both are fixed in `ab03e69`. |
| [46340462334](https://github.com/kienvo14/back-2-earth/actions/runs/46340462334) | `b6bd5df` | Full stack only: 30,913 requests, 0.00% failed, p95 21.4 ms. The balancer retried 3 refused connections on the stopped backend, so players saw none of them. `run_start`/`run_end` p95 were 110/167 ms in this run only; later runs measured 3–5 and about 20 ms, so this was a slow first run on a shared runner. |

## Where to optimise next

1. **`run_end` (about 20 ms p95, 4–9× any other endpoint).** The test only reports lost runs, so the leaderboard lookup isn't part of this: the cost is the run update plus the 20-event insert, each committed on its own. Options: one transaction for both, or writing events in the background.
2. **The leaderboard view.** `GET /leaderboard` is the most frequent call and recomputes a window query over every winning run each time. Caching the result in Redis for a second or two would remove most of that load as the runs table grows.
3. **A stress test** (k6 `ramping-arrival-rate`) to find the real capacity of one backend versus three, which the paced test above can't show.
