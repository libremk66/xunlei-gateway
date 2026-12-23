#!/usr/bin/env bash
#
# 只读 smoke test：健康检查 + 客户端列表。
# 添加任务请显式传 URL，并设置 TARGET：
#   TARGET='<Target>' ./scripts/smoke.sh 'magnet:?xt=...'
#
set -euo pipefail

GW="${GATEWAY_URL:-http://127.0.0.1:18080}"
KEY="${GATEWAY_API_KEY:-}"

headers=()
if [[ -n "$KEY" ]]; then
  headers=(-H "X-API-Key: $KEY")
fi

echo "== health =="
curl -fsS "$GW/healthz"
echo
echo "== clients =="
curl -fsS "${headers[@]}" "$GW/api/v1/clients"
echo

if [[ $# -ge 1 ]]; then
  : "${TARGET:?set TARGET to a Target from /clients}"
  echo "== add download =="
  curl -fsS -X POST "${headers[@]}" -H "Content-Type: application/json" \
    -d "{\"target\":\"${TARGET}\",\"url\":\"$1\"}" \
    "$GW/api/v1/downloads"
  echo
fi
