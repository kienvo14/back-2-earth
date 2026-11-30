#!/usr/bin/env python3
"""Turn TEST=stress tools/loadtest.sh results into a Markdown report.

    python3 tools/stress_report.py loadtest/results/stress

Reads <results>/baseline/ and/or <results>/full/ (k6 summary.json from
loadtest/stress.js), writes <results>/report.md and prints it. For each setup and
step: the scheduled and achieved rate, latency and failures, and whether the step
was sustained. A setup's capacity is the highest step it sustained, with every
lower step sustained too. On GitHub Actions it also fills the job summary and
prints the headline numbers as notices.
"""
import json
import os
import sys
from pathlib import Path

LABELS = {
    "baseline": "Baseline: 1 backend, no balancer, no Redis",
    "full": "Full stack: balancer + 3 backends + Redis",
}
STEP_S = int(os.environ.get("STEP_S") or 30)
RAMP_S = 5  # as in loadtest/stress.js
HOLD_S = STEP_S - RAMP_S
P95_MS = float(os.environ.get("STRESS_P95_MS") or 200)
MAX_FAILED = 0.01
MIN_ACHIEVED = 0.95


def load(path: Path) -> dict:
    try:
        return json.loads(path.read_text())
    except (OSError, ValueError):
        return {}


class Step:
    def __init__(self, rate: int, metrics: dict):
        def value(metric: str, stat: str):
            return metrics.get(f"{metric}{{step:{rate}}}", {}).get("values", {}).get(stat)

        self.rate = rate
        self.achieved = (value("completed_iterations", "count") or 0) / HOLD_S
        self.requests = (value("http_reqs", "count") or 0) / HOLD_S
        self.p50 = value("http_req_duration", "med")
        self.p95 = value("http_req_duration", "p(95)")
        self.failed = value("http_req_failed", "rate")
        self.ran = value("http_reqs", "count") is not None

    @property
    def problems(self) -> list[str]:
        if not self.ran:
            return ["did not run"]
        out = []
        if self.achieved < self.rate * MIN_ACHIEVED:
            out.append(f"only {self.achieved / self.rate:.0%} of iterations ran")
        if self.p95 is None or self.p95 >= P95_MS:
            out.append(f"p95 over {P95_MS:.0f} ms")
        if self.failed is None or self.failed >= MAX_FAILED:
            out.append(f"{(self.failed or 0):.1%} failed")
        return out


class Run:
    def __init__(self, folder: Path):
        metrics = load(folder / "summary.json").get("metrics", {})
        rates = sorted({int(k.split("step:")[1].rstrip("}")) for k in metrics
                        if k.startswith("completed_iterations{step:") and not k.endswith("ramp}")})
        self.steps = [Step(r, metrics) for r in rates]

    @property
    def ok(self) -> bool:
        return bool(self.steps)

    @property
    def capacity(self) -> Step | None:
        best = None
        for step in self.steps:
            if step.problems:
                break
            best = step
        return best

    @property
    def first_failure(self) -> Step | None:
        return next((s for s in self.steps if s.problems), None)


def ms(v: float | None) -> str:
    return "-" if v is None else f"{v:.1f} ms"


def pct(v: float | None) -> str:
    return "-" if v is None else f"{v * 100:.2f}%"


def capacity_text(run: Run) -> str:
    cap = run.capacity
    if cap is None:
        return "none of the steps"
    return f"{cap.rate:,} iterations/s (~{cap.requests:,.0f} requests/s, p95 {ms(cap.p95)})"


def section(mode: str, run: Run) -> list[str]:
    lines = [
        f"### {LABELS[mode]}",
        "",
        f"Sustained: **{capacity_text(run)}**.",
    ]
    if (fail := run.first_failure) is not None:
        lines[-1] += f" Broke at {fail.rate:,}/s: {', '.join(fail.problems)}."
    lines += [
        "",
        "| Scheduled | Ran | Requests | p50 | p95 | Failed | Sustained |",
        "|---|---|---|---|---|---|---|",
    ]
    for s in run.steps:
        lines.append(f"| {s.rate:,}/s | {s.achieved:,.0f}/s | {s.requests:,.0f}/s | {ms(s.p50)} | {ms(s.p95)} "
                     f"| {pct(s.failed)} | {'yes' if not s.problems else 'no: ' + ', '.join(s.problems)} |")
    return lines + [""]


def main() -> int:
    results = Path(sys.argv[1] if len(sys.argv) > 1 else "loadtest/results/stress")
    runs = {mode: Run(results / mode) for mode in ("baseline", "full")}
    runs = {mode: run for mode, run in runs.items() if run.ok}
    if not runs:
        print(f"No k6 results in {results}/baseline or {results}/full", file=sys.stderr)
        return 1

    lines = [
        "# Stress test: request rate raised in steps until each setup breaks",
        "",
        f"Each step is held for {HOLD_S} s after a {RAMP_S} s ramp. An iteration is one player action in the game's mix "
        f"(a run is two requests). A step is sustained if at least {MIN_ACHIEVED:.0%} of its iterations ran, p95 stayed "
        f"under {P95_MS:.0f} ms and under {MAX_FAILED:.0%} of requests failed.",
        "",
    ]
    if len(runs) == 2:
        base, full = runs["baseline"].capacity, runs["full"].capacity
        lines += ["## Capacity", "", "| | Sustained |", "|---|---|",
                  f"| Baseline | {capacity_text(runs['baseline'])} |",
                  f"| Full stack | {capacity_text(runs['full'])} |", ""]
        if base and full:
            lines += [f"The full stack sustained **{full.rate / base.rate:.1f}×** the baseline's rate.", ""]
    for mode, run in runs.items():
        lines += section(mode, run)
    lines += ["k6 runs on the same shared GitHub runner as every container, so it competes with them for CPU; "
              "mock AI mode, so this measures our stack, not Gemini or ElevenLabs."]

    report = "\n".join(lines) + "\n"
    (results / "report.md").write_text(report, encoding="utf-8")
    print(report)

    if os.environ.get("GITHUB_ACTIONS") == "true":
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as f:
                f.write(report)
        for mode, run in runs.items():
            print(f"::notice title={LABELS[mode]}::sustained {capacity_text(run)}")
            print(f"::notice title=[{mode}] per step::" + "; ".join(
                f"{s.rate}/s ran {s.achieved:.0f}/s p95 {ms(s.p95)} failed {pct(s.failed)}" for s in run.steps))
    return 0


if __name__ == "__main__":
    sys.exit(main())
