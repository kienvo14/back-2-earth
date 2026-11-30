#!/usr/bin/env python3
"""Turn tools/loadtest.sh results into a Markdown report.

    python3 tools/loadtest_report.py loadtest/results

Reads <results>/full/ and/or <results>/baseline/ (k6 summary.json, balancer
status), writes <results>/report.md and prints it. With both, it adds a
side-by-side table: what the balancer + Redis cost and what they buy. On GitHub
Actions it also fills the job summary and prints the headline numbers as notices.
"""
import json
import os
import sys
from pathlib import Path

ENDPOINTS = ["leaderboard", "companion", "npc_talk", "escape_talk", "run_start", "run_end"]
PHASES = ["before", "outage", "after"]
LABELS = {
    "baseline": "Baseline: 1 backend, no balancer, no Redis",
    "full": "Full stack: balancer + 3 backends + Redis",
}


def load(path: Path) -> dict:
    try:
        return json.loads(path.read_text())
    except (OSError, ValueError):
        return {}


class Run:
    def __init__(self, folder: Path):
        self.folder = folder
        self.metrics = load(folder / "summary.json").get("metrics", {})

    def value(self, metric: str, stat: str) -> float | None:
        return self.metrics.get(metric, {}).get("values", {}).get(stat)

    @property
    def ok(self) -> bool:
        return bool(self.metrics)

    @property
    def rate(self) -> float:
        return self.value("http_reqs", "rate") or 0.0

    @property
    def count(self) -> int:
        return int(self.value("http_reqs", "count") or 0)

    def failed(self, phase: str | None = None) -> float | None:
        return self.value(f"http_req_failed{{phase:{phase}}}" if phase else "http_req_failed", "rate")

    def failed_count(self, phase: str) -> int:
        reqs, rate = self.value(f"http_reqs{{phase:{phase}}}", "count"), self.failed(phase)
        return round((reqs or 0) * (rate or 0))

    def latency(self, stat: str, phase: str | None = None, name: str | None = None) -> float | None:
        tag = f"{{phase:{phase}}}" if phase else f"{{name:{name}}}" if name else ""
        return self.value(f"http_req_duration{tag}", stat)

    @property
    def thresholds_passed(self) -> bool:
        return all(t.get("ok") is not False
                   for m in self.metrics.values() for t in (m.get("thresholds") or {}).values())


def ms(v: float | None) -> str:
    return "-" if v is None else f"{v:.1f} ms"


def pct(v: float | None) -> str:
    return "-" if v is None else f"{v * 100:.2f}%"


def section(mode: str, run: Run) -> list[str]:
    lines = [
        f"### {LABELS[mode]}",
        "",
        "| | |",
        "|---|---|",
        f"| Requests | {run.count:,} ({run.rate:.1f}/s) |",
        f"| Failed (whole run) | {pct(run.failed())} |",
        f"| Latency p50 / p95 / p99 | {ms(run.latency('med'))} / {ms(run.latency('p(95)'))} / {ms(run.latency('p(99)'))} |",
        f"| Thresholds | {'passed' if run.thresholds_passed else 'missed'} |",
        "",
        "| Phase | Requests | Failed | p95 |",
        "|---|---|---|---|",
    ]
    for phase in PHASES:
        reqs = run.value(f"http_reqs{{phase:{phase}}}", "count")
        if reqs is not None:
            lines.append(f"| {phase} | {int(reqs):,} | {pct(run.failed(phase))} ({run.failed_count(phase):,}) "
                         f"| {ms(run.latency('p(95)', phase=phase))} |")
    lines += ["", "| Endpoint | p95 |", "|---|---|"]
    lines += [f"| `{n}` | {ms(run.latency('p(95)', name=n))} |" for n in ENDPOINTS]

    after = load(run.folder / "lb-status-after.json")
    if after.get("backends"):
        lines += ["", "| Backend | Requests | Failures seen by the balancer |", "|---|---|---|"]
        lines += [f"| {b['name']} | {b.get('totalRequests', 0):,} | {b.get('totalFailures', 0)} |" for b in after["backends"]]
    return lines + [""]


def change(base: float | None, full: float | None, lower_is_better: bool) -> str:
    if base is None or full is None:
        return "-"
    if base == 0:
        return "same" if full == 0 else "new"
    delta = (full - base) / base * 100
    better = (delta < 0) == lower_is_better
    return f"{delta:+.0f}% ({'better' if better or abs(delta) < 0.5 else 'worse'})"


def comparison(base: Run, full: Run) -> list[str]:
    rows = [
        ("Throughput", f"{base.rate:.1f}/s", f"{full.rate:.1f}/s", change(base.rate, full.rate, False)),
        ("p50 latency", ms(base.latency("med")), ms(full.latency("med")),
         change(base.latency("med"), full.latency("med"), True)),
        ("p95 latency, normal operation", ms(base.latency("p(95)", phase="before")), ms(full.latency("p(95)", phase="before")),
         change(base.latency("p(95)", phase="before"), full.latency("p(95)", phase="before"), True)),
        ("Failed requests, whole run", pct(base.failed()), pct(full.failed()), change(base.failed(), full.failed(), True)),
        ("Failed requests, during the outage", f"{pct(base.failed('outage'))} ({base.failed_count('outage'):,})",
         f"{pct(full.failed('outage'))} ({full.failed_count('outage'):,})",
         change(base.failed("outage"), full.failed("outage"), True)),
    ]
    lines = [
        "## Baseline vs full stack",
        "",
        "Same players, same machine, same outage, fresh database for each.",
        "",
        "| | Baseline | Full stack | Change |",
        "|---|---|---|---|",
    ]
    lines += [f"| {a} | {b} | {c} | {d} |" for a, b, c, d in rows]
    lines += ["", "Throughput is set by how often the simulated players act, so it is about equal by design: "
                  "it shows both setups kept up, not how much either could take. Failures during the outage "
                  "and latency are the meaningful differences."]
    return lines + [""]


def main() -> int:
    results = Path(sys.argv[1] if len(sys.argv) > 1 else "loadtest/results")
    runs = {mode: Run(results / mode) for mode in ("baseline", "full")}
    runs = {mode: run for mode, run in runs.items() if run.ok}
    if not runs:
        print(f"No k6 results in {results}/baseline or {results}/full", file=sys.stderr)
        return 1

    players = os.environ.get("PLAYERS", "?")
    down_at, down_for = os.environ.get("DOWN_AT", "40"), os.environ.get("DOWN_FOR", "30")
    lines = [f"# Load test: {players} players, one backend stopped {down_at}s in for {down_for}s", ""]
    if len(runs) == 2:
        lines += comparison(runs["baseline"], runs["full"])
    for mode, run in runs.items():
        lines += section(mode, run)
    lines += ["Mock AI mode on one shared GitHub runner: this measures our stack (balancer, backends, Redis, "
              "Postgres), not Gemini or ElevenLabs, and not production capacity."]

    report = "\n".join(lines) + "\n"
    (results / "report.md").write_text(report)
    print(report)

    if os.environ.get("GITHUB_ACTIONS") == "true":
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a") as f:
                f.write(report)
        # GitHub shows at most 10 notices per step, so two lines per setup.
        for mode, run in runs.items():
            print(f"::notice title={LABELS[mode]}::{run.count:,} requests at {run.rate:.1f}/s; "
                  f"p50 {ms(run.latency('med'))}, p95 {ms(run.latency('p(95)'))}, p95 normal {ms(run.latency('p(95)', phase='before'))}; "
                  f"failed {pct(run.failed())} overall, {pct(run.failed('outage'))} during the outage "
                  f"({run.failed_count('outage'):,} of {int(run.value('http_reqs{phase:outage}', 'count') or 0):,} requests)")
            print(f"::notice title=[{mode}] p95 per endpoint::" +
                  ", ".join(f"{n} {ms(run.latency('p(95)', name=n))}" for n in ENDPOINTS))
    return 0


if __name__ == "__main__":
    sys.exit(main())
