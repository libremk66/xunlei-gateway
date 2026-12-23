#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"

# 安全读取 .env：不经过 shell 解析，保留 JSON 里的双引号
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

if [[ -n "${DOTNET_ROOT:-}" ]]; then
  export PATH="$DOTNET_ROOT:$PATH"
fi
export ASPNETCORE_URLS="${ASPNETCORE_URLS:-http://127.0.0.1:18080}"

command -v dotnet >/dev/null || {
  echo "找不到 dotnet；请把 .NET 8 加入 PATH 或设置 DOTNET_ROOT" >&2
  exit 1
}

exec dotnet src/XunLei.Gateway/bin/Release/net8.0/XunLei.Gateway.dll
