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

if [[ -z "${WORKER_TOKEN:-}" ]]; then
  echo "WORKER_TOKEN 未配置；请先运行 token-configure.sh 或手动写入 .env" >&2
  exit 1
fi

export PYTHONUNBUFFERED=1
exec python3 scripts/xunlei-login-worker.py
