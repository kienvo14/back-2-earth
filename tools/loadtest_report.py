#!/usr/bin/env python3
"""Turn a k6 run (tools/loadtest.sh) into a short Markdown report.

    python3 tools/loadtest_report.py loadtest/results

Writes <results>/report.md and prints it. On GitHub Actions it also adds the
report to the job summary and the headline numbers as notices, which show on the
run page.
"""
import json
import os
import sys
from pathlib import Path

ENDPOINTS = ["leaderboard", "companion", "npc_talk", "escape_talk", "run_start", "run_end"]


def load(path: Path) -> dict:
    try:
        return json.loads(path.read_text())
    except (OSError, ValueError):
        return {}


def main() -> int:
    results = Path(sys.argv[1] if len(sys.argv) > 1 else "loadtest/results")
    data = load(results / "summary.json")
    metrics = data.get("metrics", {})
    if not metrics:
        print(f"No k6 summary in {results}", file=sys.stderr)
        return 1

    def value(metric: str, stat: str) -> float | None:
        return metrics.get(metric, {}).get("values", {}).get(stat)

    def ms(v: float | None) -> str:
        return "-" if v is None else f"{v:.1f} ms"

    players = os.environ.get("PLAYERS", "?")
    reqs, rate = value("http_reqs", "count"), value("http_reqs", "rate")
    failed = value("http_req_failed", "rate") or 0.0
    p50, p95, p99 = (value("http_req_duration", s) for s in ("med", "p(95)", "p(99)"))
    p99 = p99 if p99 is not None else value("http_req_duration", "max")
    thresholds_ok = all(
        not t.get("ok") is False
        for m in metrics.values() for t in (m.get("thresholds") or {}).values()
    )

    lines = [
        f"## Load test: {players} players through the load balancer",
        "",
        "| | |",
        "|---|---|",
        f"| Requests | {int(reqs or 0):,} ({(rate or 0):.1f}/s) |",
        f"| Failed | {failed * 100:.2f}% |",
        f"| Latency p50 / p95 | {ms(p50)} / {ms(p95)} |",
        f"| Thresholds | {'passed' if thresholds_ok else 'FAILED'} |",
        "",
        "| Endpoint | p95 |",
        "|---|---|",
    ]
    for name in ENDPOINTS:
        lines.append(f"| `{name}` | {ms(value(f'http_req_duration{{name:{name}}}', 'p(95)'))} |")

    during = load(results / "lb-status-during.json")
    after = load(results / "lb-status-after.json")
    if during.get("backends"):
        down = [b["name"] for b in during["backends"] if not b.get("healthy")]
        lines += ["", f"Mid-test, backend-2 was stopped: the balancer saw **{', '.join(down) or 'none'}** down "
                      f"({during.get('healthy')}/{during.get('total')} healthy) and players failed over."]
    if after.get("backends"):
        lines += ["", "| Backend | Requests | Failures | Healthy at end |", "|---|---|---|---|"]
        for b in after["backends"]:
            lines.append(f"| {b['name']} | {b.get('totalRequests', 0):,} | {b.get('totalFailures', 0)} | {b.get('healthy')} |")
    lines += ["", "Mock AI mode: this measures the balancer, backends, Redis and Postgres, not Gemini or ElevenLabs."]

    report = "\n".join(lines) + "\n"
    (results / "report.md").write_text(report)
    print(report)

    if os.environ.get("GITHUB_ACTIONS") == "true":
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a") as f:
                f.write(report)
        print(f"::notice title=Load test ({players} players)::{int(reqs or 0):,} requests at {(rate or 0):.1f}/s, "
              f"{failed * 100:.2f}% failed, p50 {ms(p50)}, p95 {ms(p95)}")
        for name in ENDPOINTS:
            print(f"::notice title=p95 {name}::{ms(value(f'http_req_duration{{name:{name}}}', 'p(95)'))}")
        if after.get("backends"):
            per = ", ".join(f"{b['name']} {b.get('totalRequests', 0)} req / {b.get('totalFailures', 0)} failed"
                            for b in after["backends"])
            print(f"::notice title=Backends after failover::{per}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
