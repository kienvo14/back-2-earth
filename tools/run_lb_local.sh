#!/usr/bin/env bash
# Run the C# load balancer in front of several companion servers, all on this machine.
#
#   tools/run_lb_local.sh          # 3 backends in mock mode (no keys, no cost)
#   BACKENDS=4 tools/run_lb_local.sh
#
# Env vars override appsettings.json by index, so with fewer than its 3 backends
# the extra entries stay configured, fail their health checks and get no traffic.
#
# The game's backend URL stays http://127.0.0.1:8787: that's now the balancer.
# Backends listen on 8801, 8802, ...; status at http://127.0.0.1:8790/lb/status.
# Stop one backend (kill its PID, printed below) to watch players fail over.
#
# Needs: Python 3 and the .NET 10 SDK. Live mode: export the same keys as for
# companion_server.py and set COMPANION_MOCK=0.
set -euo pipefail
cd "$(dirname "$0")/.."

PYTHON="${PYTHON:-$(command -v python3 || command -v python)}"
BACKENDS="${BACKENDS:-3}"
export COMPANION_MOCK="${COMPANION_MOCK:-1}"

pids=()
cleanup() { kill "${pids[@]}" 2>/dev/null || true; }
trap cleanup EXIT INT TERM

for i in $(seq 1 "$BACKENDS"); do
  port=$((8800 + i))
  COMPANION_PORT=$port "$PYTHON" server/companion_server.py &
  pids+=($!)
  echo "companion-$i on :$port (pid $!)"
  export "LoadBalancer__Backends__$((i - 1))__Name=companion-$i"
  export "LoadBalancer__Backends__$((i - 1))__Url=http://127.0.0.1:$port"
done

dotnet run --project dotnet/src/Back2Earth.LoadBalancer -c Release
