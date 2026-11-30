# Load test results

This file records what the load balancer and Redis cost in latency and what they buy in uptime, and it measures backend optimisations as they land.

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

## Latest: run [46455029152](https://github.com/kienvo14/back-2-earth/actions/runs/46455029152), commit `2873b5d`

| | Baseline | Full stack | Difference |
|---|---|---|---|
| Requests completed | 22,949 | **31,165** | Baseline completed **8,216 fewer (26%)** |
| Failed, whole run | 5.67% | **0.00%** | |
| Failed during the outage¹ | **34.68%** (1,302 of 3,754) | **0.00%** (0 of 12,037) | |
| Requests served during the outage¹ | 2,452 | **12,037** | Full stack served **4.9×** as many |
| Latency p50 | 0.3 ms | 0.9 ms | +0.6 ms |
| Latency p95, normal operation | 3.3 ms | 3.7 ms | +0.4 ms |

¹ The outage window is the 30 s the backend is down plus 10 s while it rejoins.

**What the balancer and Redis buy: the game stays up through a backend failure.**
- **Baseline:** losing its only backend broke the game for everyone. During the outage window about a third of requests failed (28.7% to 34.7% across three runs). Players spent so long waiting on 5 s timeouts that they could attempt only a fraction of their normal requests.
- **Full stack:** the balancer moved the affected players to the two healthy backends. None of the 31,165 requests failed, during the outage or at any other time. Every full-stack run so far has had zero failures.

**What they cost: under 1 ms per request at p95.** Each request takes one extra network hop (the balancer) and one Redis round trip (the shared rate limit). That is invisible next to an AI reply, which takes hundreds of milliseconds to seconds.

**Throughput is not a capacity result.** Paced players set the request rate. The lower baseline figure (198.4/s versus 268.8/s) comes from the outage, not from what either setup could handle. Finding the maximum needs a stress test that raises the arrival rate until latency breaks.

## Optimisation: faster `run_end` and a leaderboard cache (`2873b5d`)

Two changes to the C# backend:
- **`run_end`** now ends the run and writes its 20 events in one transaction and one commit. All the events go in a single `INSERT … SELECT FROM unnest(…)`. Before, it took two transactions and one `INSERT` per event.
- **The leaderboard's top 20** is cached for 2 s: in Redis for the full stack, and in each process for the baseline. A win clears it at once, and concurrent misses share one query.

The same code ran twice before the change, and those two runs varied a lot on the shared runner: `run_end` p95 measured 20.1 ms in one run and 12.8 ms in the other. The table compares against both, so the gain doesn't depend on picking the slower run.

p95, full stack:

| | Before (`ab03e69`) | Before (`ab5ed8d`, same code) | After (`2873b5d`) | Change vs the faster before |
|---|---|---|---|---|
| `run_end` | 20.1 ms | 12.8 ms | **7.0 ms** | **−45%** |
| `leaderboard` | 4.6 ms | 3.6 ms | **2.2 ms** | **−39%** |
| All requests, normal operation | 11.6 ms | 6.6 ms | **3.7 ms** | **−44%** |
| Latency p50 | 2.0 ms | 1.7 ms | **0.9 ms** | **−47%** |

p95, baseline:

| | Before (`ab03e69`) | Before (`ab5ed8d`, same code) | After (`2873b5d`) | Change vs the faster before |
|---|---|---|---|---|
| `run_end` | 21.3 ms | 14.7 ms | **8.0 ms** | **−46%** |
| `leaderboard` | 2.9 ms | 2.4 ms | **1.5 ms** | **−38%** |
| All requests, normal operation | 9.7 ms | 5.9 ms | **3.3 ms** | **−44%** |

- **`run_end` is about 2× faster** in both setups. It does one commit (one disk flush) instead of two, and one insert statement instead of 20.
- **`leaderboard` is about 40% faster.** Most requests are served from the cache instead of running the window query over every winning run. The gain grows as the runs table grows, since a cache hit costs the same however many runs exist.
- **Overall p95 dropped by about 44%.** Leaderboard reads are the most common request, and `run_end` set the tail.
- **The other endpoints didn't change**, as expected: `companion`, `npc_talk`, `escape_talk` and `run_start` stayed at 1–4 ms.

### Per endpoint, p95 (latest)

| Endpoint | Baseline | Full stack | Difference |
|---|---|---|---|
| `leaderboard` | 1.5 ms | 2.2 ms | +0.7 ms |
| `companion` (ECHO) | 1.1 ms | 1.6 ms | +0.5 ms |
| `npc_talk` | 0.8 ms | 1.7 ms | +0.9 ms |
| `escape_talk` | 1.5 ms | 1.6 ms | +0.1 ms |
| `run_start` | 3.5 ms | 3.8 ms | +0.3 ms |
| `run_end` | 8.0 ms | 7.0 ms | about the same |

## Earlier runs

| Run | Commit | What it showed |
|---|---|---|
| [46445492671](https://github.com/kienvo14/back-2-earth/actions/runs/46445492671) | `ab5ed8d` | Same code as `ab03e69` (that commit only changed this file). Full stack: 0.00% failed, p95 7.2 ms. Baseline: 34.00% failed during the outage. `run_end` p95 12.8 ms (full) and 14.7 ms (baseline). Used as a second "before" run above. |
| [46342583565](https://github.com/kienvo14/back-2-earth/actions/runs/46342583565) | `ab03e69` | First run with the measurement fixes. Full stack: 31,072 requests, 0.00% failed. Baseline: 28.69% failed during the outage (1,119 of 3,900). p95 in normal operation was 11.6 ms (full) and 9.7 ms (baseline), and `run_end` was about 20 ms in both. |
| [46341076397](https://github.com/kienvo14/back-2-earth/actions/runs/46341076397) | `b633309` | First comparison. Full stack 0.00% failed; baseline completed 29% fewer requests. The baseline's outage was undercounted (1.10% failed) for two reasons: k6 started late while its image downloaded, so the outage window was mistimed, and k6's 60 s default timeout made stuck requests go missing instead of failing. Both were fixed in `ab03e69`. |
| [46340462334](https://github.com/kienvo14/back-2-earth/actions/runs/46340462334) | `b6bd5df` | Full stack only: 30,913 requests, 0.00% failed, p95 21.4 ms. The balancer retried 3 refused connections on the stopped backend, so players saw none of them. `run_start`/`run_end` p95 were 110/167 ms in this run only. Later runs measured 3–5 ms and 13–20 ms, so this was a slow first run on a shared runner. |

## Where to optimise next

1. **A stress test** (k6 `ramping-arrival-rate`) to find the real capacity of one backend versus three, which the paced test can't show. Every endpoint is now under 10 ms at this load, so the next useful number is where it breaks.
2. **`run_end` in one round trip.** The server still reads the run first, to tell "unknown", "already ended" and "too fast" apart, and then sends the write batch. The checks could move into the write itself. That saves about one round trip, around 1 ms here.
3. **Run the test more than once per change.** Two runs of the same code differed by up to 40% on the shared runner. Repeating each setup two or three times and reporting the median would make smaller gains measurable.
