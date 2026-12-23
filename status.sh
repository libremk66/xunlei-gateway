#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"

GW="${GATEWAY_URL:-http://127.0.0.1:18080}"
curl -fsS --max-time 3 "$GW/healthz"
echo
