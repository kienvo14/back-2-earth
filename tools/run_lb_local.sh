#!/usr/bin/env bash
# Run the C# load balancer in front of several backends, all on this machine.
#
#   tools/run_lb_local.sh                 # 3 Python backends in mock mode (no keys, no cost)
#   IMPL=dotnet tools/run_lb_local.sh     # 3 C# backends
#   IMPL=mixed tools/run_lb_local.sh      # alternate Python and C#: how a live switch-over looks
#   BACKENDS=4 tools/run_lb_local.sh
#
# Env vars override appsettings.json by index, so with fewer than its 3 backends
# the extra entries stay configured, fail their health checks and get no traffic.
#
# The game's backend URL stays http://127.0.0.1:8787: that's now the balancer.
# Backends listen on 8801, 8802, ...; status at http://127.0.0.1:8790/lb/status
# (GET /health on a backend says "implementation": "dotnet" for the C# one).
# Stop one backend (kill its PID, printed below) to watch players fail over.
#
# Needs: Python 3 and the .NET 10 SDK. Live mode: export the same keys as for
# companion_server.py and set COMPANION_MOCK=0. B2E_IN_MEMORY_DB=1 gives the C#
# backends a throwaway accounts/leaderboard store without Postgres.
set -euo pipefail
cd "$(dirname "$0")/.."

PYTHON="${PYTHON:-$(command -v python3 || command -v python)}"
BACKENDS="${BACKENDS:-3}"
IMPL="${IMPL:-python}"
export COMPANION_MOCK="${COMPANION_MOCK:-1}"

pids=()
cleanup() { kill "${pids[@]}" 2>/dev/null || true; }
trap cleanup EXIT INT TERM

if [ "$IMPL" != python ]; then
  dotnet build dotnet/src/Back2Earth.Backend -c Release -v quiet
fi

for i in $(seq 1 "$BACKENDS"); do
  port=$((8800 + i))
  kind="$IMPL"
  if [ "$IMPL" = mixed ]; then kind=$([ $((i % 2)) -eq 1 ] && echo python || echo dotnet); fi
  if [ "$kind" = dotnet ]; then
    COMPANION_PORT=$port dotnet run --project dotnet/src/Back2Earth.Backend -c Release --no-build &
  else
    COMPANION_PORT=$port "$PYTHON" server/companion_server.py &
  fi
  pids+=($!)
  echo "companion-$i ($kind) on :$port (pid $!)"
  export "LoadBalancer__Backends__$((i - 1))__Name=companion-$i"
  export "LoadBalancer__Backends__$((i - 1))__Url=http://127.0.0.1:$port"
done

dotnet run --project dotnet/src/Back2Earth.LoadBalancer -c Release
