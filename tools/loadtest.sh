#!/usr/bin/env bash
# Load-test the whole stack (compose.yaml) and kill a backend in the middle of it.
#
#   tools/loadtest.sh                         # 200 players for 90 s, backend-2 down from 40 s to 70 s
#   PLAYERS=500 DURATION=2m tools/loadtest.sh
#   FAILOVER=0 tools/loadtest.sh              # steady state only
#
# Needs Docker with Compose. Results: loadtest/results/ (summary.json, lb-status-*.json,
# report.md). Exit code is k6's: non-zero if a threshold (errors, p95) failed.
set -euo pipefail
cd "$(dirname "$0")/.."

export PLAYERS="${PLAYERS:-200}" DURATION="${DURATION:-90s}"
FAILOVER="${FAILOVER:-1}"
DOWN_AT="${DOWN_AT:-40}"        # seconds into the test
DOWN_FOR="${DOWN_FOR:-30}"
RESULTS=loadtest/results
mkdir -p "$RESULTS"
rm -f "$RESULTS"/*.json "$RESULTS"/report.md

lb_status() { curl -fsS http://127.0.0.1:8790/lb/status > "$RESULTS/lb-status-$1.json" || echo "{}" > "$RESULTS/lb-status-$1.json"; }

echo "== Starting the stack"
docker compose up -d --build
for _ in $(seq 1 60); do
  if curl -fsS http://127.0.0.1:8787/health > /dev/null 2>&1; then break; fi
  sleep 2
done
curl -fsS http://127.0.0.1:8787/health; echo
# Wait until the balancer sees every backend healthy, so the test starts from a full pool.
for _ in $(seq 1 30); do
  if curl -fsS http://127.0.0.1:8790/lb/health 2>/dev/null | grep -q '"healthy": 3'; then break; fi
  sleep 1
done
lb_status before

echo "== Load test: $PLAYERS players for $DURATION (failover: $FAILOVER)"
docker compose --profile loadtest run --rm k6 &
k6_pid=$!

if [ "$FAILOVER" = 1 ]; then
  sleep "$((DOWN_AT + 15))"     # + the 15 s ramp-up
  echo "== $(date +%T) stopping backend-2"
  docker compose stop backend-2
  sleep 3
  lb_status during
  sleep "$((DOWN_FOR - 3))"
  echo "== $(date +%T) starting backend-2 again"
  docker compose start backend-2
fi

set +e
wait "$k6_pid"
status=$?
set -e
lb_status after

[ -n "${GITHUB_ACTIONS:-}" ] || python3 tools/loadtest_report.py "$RESULTS" || true   # CI runs it as its own step
exit "$status"
