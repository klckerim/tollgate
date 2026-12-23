#!/usr/bin/env bash
# Runs load/overhead.js with the pinned k6 image (no local k6 install). Needs the AppHost running with a raised
# per-IP limit, and a tenant key in WEIR_KEY; see load/README.md.
#   WEIR_KEY=... load/run-overhead.sh            # 15 s warm-up, then 50 req/s for 60 s per phase
#   RATE=100 DURATION=120s WARMUP=30s WEIR_KEY=... load/run-overhead.sh
set -euo pipefail

: "${WEIR_KEY:?set WEIR_KEY to a tenant key with the mock alias}"
k6_image="grafana/k6:2.4.0@sha256:3d8e5c7f1d53ec59408c2ffbd9943602a0985ffcbd4a2430ec00f3ffca89796e"
here="$(cd "$(dirname "$0")" && pwd)"
results="$here/results"
mkdir -p "$results"

# The key goes in through the environment (-e NAME without a value copies it), never on the command line.
# --add-host: host.docker.internal isn't resolvable in every Docker setup; host-gateway maps it to the host.
rm -f "$results/summary.json"
status=0
WEIR_KEY="$WEIR_KEY" docker run --rm -i \
  --add-host=host.docker.internal:host-gateway \
  -e WEIR_KEY \
  -e RATE="${RATE:-50}" \
  -e DURATION="${DURATION:-60s}" \
  -e WARMUP="${WARMUP:-15s}" \
  -e GATEWAY_URL="${GATEWAY_URL:-http://host.docker.internal:5080}" \
  -e MOCK_URL="${MOCK_URL:-http://host.docker.internal:5090}" \
  -v "$here/overhead.js:/scripts/overhead.js:ro" \
  -v "$results:/home/k6/results" \
  -w /home/k6/results \
  "$k6_image" run /scripts/overhead.js || status=$?

# k6's exit code covers its thresholds: every request 200, no dropped iterations, gateway p95 under the budget
# (99 = a threshold failed). The verdict handleSummary wrote says which one, in words.
if [ "$status" -ne 0 ] || ! grep -q '"verdict": "PASS"' "$results/summary.json"; then
  echo "Overhead run failed (k6 exit $status); see the verdict above." >&2
  exit 1
fi
