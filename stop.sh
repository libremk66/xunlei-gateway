#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"

if [[ -f gateway.pid ]]; then
  pid="$(cat gateway.pid)"
  kill "$pid" 2>/dev/null || true
  rm -f gateway.pid
  echo "stopped $pid"
else
  echo "no gateway.pid"
fi
