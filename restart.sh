#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"

./stop.sh || true
sleep 1
setsid nohup ./start.sh > gateway.log 2>&1 < /dev/null &
sleep 1
pgrep -f 'XunLei.Gateway.dll' | tail -1 > gateway.pid
echo "started $(cat gateway.pid)"
