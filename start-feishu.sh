#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"

# 安全读取 .env；保留 JSON 盐链里的引号和值里的 $。
if [[ -f .env ]]; then
  while IFS= read -r line || [[ -n "$line" ]]; do
    line="${line%$'\r'}"
    [[ -z "${line//[[:space:]]/}" ]] && continue
    [[ "$line" =~ ^[[:space:]]*# ]] && continue
    [[ "$line" == *=* ]] || continue
    key="${line%%=*}"
    value="${line#*=}"
    [[ "$key" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] || continue
    if [[ ${#value} -ge 2 ]]; then
      case "$value" in
        \'*\') value="${value:1:${#value}-2}" ;;
        \"*\") value="${value:1:${#value}-2}" ;;
      esac
    fi
    export "$key=$value"
  done < .env
fi

if [[ "${1:-}" == "--discover-open-id" ]]; then
  required=(FEISHU_APP_ID FEISHU_APP_SECRET)
else
  # 应用配置可以由设置页保存到网关；bridge token 仍是 sidecar 的启动凭据。
  required=(FEISHU_BRIDGE_TOKEN)
fi

for key in "${required[@]}"; do
  if [[ -z "${!key:-}" ]]; then
    echo "$key 未配置；请先在 .env 或设置页填写飞书配置。" >&2
    exit 1
  fi
done

export PYTHONUNBUFFERED=1

if [[ "${1:-}" == "--check" || "${1:-}" == "--discover-open-id" ]]; then
  exec python3 scripts/feishu-bridge.py "$@"
fi

while true; do
  set +e
  python3 scripts/feishu-bridge.py "$@"
  status=$?
  set -e
  if [[ $status -ne 3 ]]; then
    exit $status
  fi
  echo "飞书 sidecar 配置已变化，2 秒后重启..." >&2
  sleep 2
done
