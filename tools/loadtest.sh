#!/usr/bin/env bash
# Load-test the server side and kill a backend in the middle of it.
#
#   tools/loadtest.sh                       # both setups below, one after the other
#   MODE=full tools/loadtest.sh             # balancer + 3 backends + Redis (compose.yaml)
#   MODE=baseline tools/loadtest.sh         # one backend, reached directly, no balancer, no Redis
#   PLAYERS=500 DURATION=2m FAILOVER=0 ...  # more players, longer, no outage
#   TEST=stress tools/loadtest.sh           # stress test instead (loadtest/stress.js): raise
#                                           # the request rate in steps until each setup breaks
#
# Each setup gets the same players and the same outage (a backend stopped DOWN_AT
# seconds into full load, for DOWN_FOR seconds), on a fresh database, so the two
# reports compare like for like. Results: loadtest/results/<mode>/ and
# loadtest/results/report.md. Exits non-zero if the full stack misses its thresholds;
# the baseline is expected to fail them during its outage, so it never fails the run.
set -euo pipefail
cd "$(dirname "$0")/.."

export PLAYERS="${PLAYERS:-200}" DURATION="${DURATION:-90s}" P95_MS="${P95_MS:-300}"
export DOWN_AT="${DOWN_AT:-40}" DOWN_FOR="${DOWN_FOR:-30}"
MODE="${MODE:-both}"
TEST="${TEST:-load}"
FAILOVER="${FAILOVER:-1}"
RESULTS=loadtest/results
case "$TEST" in
  load) SCRIPT=/scripts/players.js ;;
  stress) SCRIPT=/scripts/stress.js; RESULTS=loadtest/results/stress; FAILOVER=0 ;; # no outage: find the limit
  *) echo "TEST must be load or stress" >&2; exit 2 ;;
esac

sleep_until() { # epoch seconds; returns at once if already past
  local wait=$(($1 - $(date +%s)))
  if [ "$wait" -gt 0 ]; then sleep "$wait"; fi
}

wait_for() { # url, what
  for _ in $(seq 1 90); do
    if curl -fsS "$1" > /dev/null 2>&1; then return 0; fi
    sleep 2
  done
  echo "Timed out waiting for $2 ($1)" >&2
  return 1
}

run_mode() { # full | baseline
  local mode=$1 target health victim
  if [ "$mode" = full ]; then
    target=http://loadbalancer:8787; health=http://127.0.0.1:8787/health; victim=backend-2
  else
    target=http://backend-solo:8080; health=http://127.0.0.1:8081/health; victim=backend-solo
  fi
  local out="$RESULTS/$mode"
  rm -rf "$out"; mkdir -p "$out"

  echo "== [$mode] starting on a fresh database"
  docker compose --profile baseline --profile loadtest down -v --remove-orphans > /dev/null 2>&1 || true
  if [ "$mode" = full ]; then
    docker compose up -d --build loadbalancer
  else
    docker compose --profile baseline up -d --build backend-solo
  fi
  wait_for "$health" "$mode stack"
  curl -fsS "$health"; echo
  if [ "$mode" = full ]; then
    # Start from a full pool: every backend healthy in the balancer's eyes.
    for _ in $(seq 1 30); do
      if curl -fsS http://127.0.0.1:8790/lb/health 2>/dev/null | grep -q '"healthy": 3'; then break; fi
      sleep 1
    done
    curl -fsS http://127.0.0.1:8790/lb/status > "$out/lb-status-before.json" || true
  fi

  if [ "$TEST" = stress ]; then
    echo "== [$mode] stress test: steps ${STEPS:-default} iterations/s"
  else
    echo "== [$mode] $PLAYERS players for $DURATION; $victim down at ${DOWN_AT}s for ${DOWN_FOR}s (failover: $FAILOVER)"
  fi
  # The outage happens at fixed wall-clock times, passed to k6 so its phase tags
  # match what really happened (k6 may take a few seconds to start).
  local start_s outage_from outage_to
  start_s=$(date +%s)
  outage_from=$((start_s + 15 + DOWN_AT))   # 15 s ramp-up
  outage_to=$((outage_from + DOWN_FOR))
  MODE=$mode docker compose --profile loadtest run --rm --no-deps -e BASE_URL="$target"     -e RESULTS_DIR="/scripts/${RESULTS#loadtest/}/$mode" -e STEPS="${STEPS:-}" -e STEP_S="${STEP_S:-}"     -e OUTAGE_FROM="$((outage_from * 1000))" -e OUTAGE_TO="$((outage_to * 1000))" k6 run "$SCRIPT" &
  local k6_pid=$!

  if [ "$FAILOVER" = 1 ]; then
    sleep_until "$outage_from"
    echo "== [$mode] $(date +%T) stopping $victim"
    docker compose stop "$victim"
    if [ "$mode" = full ]; then
      sleep 3
      curl -fsS http://127.0.0.1:8790/lb/status > "$out/lb-status-during.json" || true
    fi
    sleep_until "$outage_to"
    echo "== [$mode] $(date +%T) starting $victim again"
    docker compose start "$victim"
  fi

  set +e
  wait "$k6_pid"
  local status=$?
  set -e
  if [ "$mode" = full ]; then
    curl -fsS http://127.0.0.1:8790/lb/status > "$out/lb-status-after.json" || true
  fi
  echo "== [$mode] k6 exit code $status"
  return "$status"
}

mkdir -p "$RESULTS"
rm -f "$RESULTS/report.md"
docker compose --profile loadtest pull -q k6   # so pulling the image doesn't eat into the first run
full_status=0
case "$MODE" in
  full) run_mode full || full_status=$? ;;
  baseline) run_mode baseline || true ;;
  both)
    run_mode baseline || true
    run_mode full || full_status=$?
    ;;
  *) echo "MODE must be full, baseline or both" >&2; exit 2 ;;
esac

# CI runs the report as its own step (so it appears even if this script fails).
if [ "$TEST" = stress ]; then
  [ -n "${GITHUB_ACTIONS:-}" ] || python3 tools/stress_report.py "$RESULTS" || true
  exit 0   # breaking is the point of a stress test; only the report says how far each setup got
fi
[ -n "${GITHUB_ACTIONS:-}" ] || python3 tools/loadtest_report.py "$RESULTS" || true
exit "$full_status"
