#!/usr/bin/env bash
#
# 在宿主机本地终端运行；密码不回显。
#
set -euo pipefail
cd "$(dirname "$0")"

no_restart=0
[[ "${1:-}" == "--no-restart" ]] && no_restart=1

# 接受 JSON 数组或 algorithms.ts 里的 JS 对象字面量，统一成 SDK 需要的 JSON
normalize_algorithms() {
  python3 - "$1" <<'PY'
import json, re, sys

raw = sys.argv[1].strip()
try:
    arr = json.loads(raw)
except json.JSONDecodeError:
    salts = re.findall(r'salt\s*:\s*["\']([^"\']+)["\']', raw)
    arr = [{"salt": s} for s in salts]

if not isinstance(arr, list) or not arr:
    sys.exit(1)
if not all(isinstance(x, dict) and isinstance(x.get("salt"), str) for x in arr):
    sys.exit(1)

print(json.dumps([{"salt": x["salt"]} for x in arr], ensure_ascii=False, separators=(",", ":")))
PY
}

read -rp "XUNLEI_ACCOUNT_CLIENT_ID [默认 Yd0uSVGrNJhCC2oE]: " account_client_id
account_client_id="${account_client_id:-Yd0uSVGrNJhCC2oE}"

read -rp "XUNLEI_LOGIN_NAME (+86...): " login_name
read -rsp "XUNLEI_LOGIN_PASSWORD: " login_password; echo

current_device_id="$(grep -E '^XUNLEI_DEVICE_ID=' .env 2>/dev/null | head -1 | cut -d= -f2- || true)"
read -rp "XUNLEI_DEVICE_ID [${current_device_id:-留空自动生成}]: " device_id
device_id="${device_id:-$current_device_id}"
if [[ -z "$device_id" ]]; then
  device_id="$(openssl rand -hex 16)"
  echo "XUNLEI_DEVICE_ID=$device_id"
fi

current_algorithms="$(grep -E '^XUNLEI_ALGORITHMS=' .env 2>/dev/null | head -1 | cut -d= -f2- || true)"
while true; do
  read -rp "XUNLEI_ALGORITHMS [${current_algorithms:+已存在，回车保留}]: " algorithms
  algorithms="${algorithms:-$current_algorithms}"
  if [[ -z "$algorithms" ]]; then
    echo "必填：yc/home 的 algorithms.ts 盐链。"
    continue
  fi
  if normalized="$(normalize_algorithms "$algorithms")"; then
    algorithms="$normalized"
    break
  fi
  echo "格式无法识别：请粘贴 JSON 数组，或 [{alg:\"md5\",salt:\"...\"}] 片段。"
done

current_api_key="$(grep -E '^GATEWAY_API_KEY=' .env 2>/dev/null | head -1 | cut -d= -f2- || true)"
read -rsp "GATEWAY_API_KEY [${current_api_key:+已存在，回车保留}]: " api_key; echo
api_key="${api_key:-$current_api_key}"

if [[ -z "$api_key" ]]; then
  api_key="$(openssl rand -hex 24)"
  echo "GATEWAY_API_KEY=$api_key"
fi

tmp="$(mktemp)"
chmod 600 "$tmp"
{
  printf 'XUNLEI_AUTH_MODE=password\n'
  printf 'XUNLEI_ACCOUNT_CLIENT_ID=%s\n' "$account_client_id"
  printf 'XUNLEI_LOGIN_NAME=%s\n' "$login_name"
  printf 'XUNLEI_LOGIN_PASSWORD=%s\n' "$login_password"
  printf 'XUNLEI_DEVICE_ID=%s\n' "$device_id"
  printf 'XUNLEI_ALGORITHMS=%s\n' "$algorithms"
  printf 'GATEWAY_API_KEY=%s\n' "$api_key"
} > "$tmp"

python3 - "$tmp" <<'PY'
import pathlib, sys

updates = {}
for line in pathlib.Path(sys.argv[1]).read_text().splitlines():
    if "=" in line and not line.startswith("#"):
        k, v = line.split("=", 1)
        updates[k] = v

env = pathlib.Path(".env")
lines = env.read_text().splitlines() if env.exists() else []
seen = set()
out = []
for line in lines:
    if "=" in line and not line.startswith("#"):
        k = line.split("=", 1)[0]
        if k in updates:
            out.append(f"{k}={updates[k]}")
            seen.add(k)
            continue
    out.append(line)
for k, v in updates.items():
    if k not in seen:
        out.append(f"{k}={v}")
env.write_text("\n".join(out) + "\n")
PY

rm -f "$tmp"
chmod 600 .env
unset login_password api_key

if [[ "$no_restart" == "1" ]]; then
  echo ".env 已更新（--no-restart，未重启）。"
elif pgrep -f 'XunLei.Gateway.dll' >/dev/null 2>&1; then
  ./restart.sh
elif command -v docker >/dev/null 2>&1 && docker compose ps --all --quiet 2>/dev/null | grep -q .; then
  docker compose up -d
else
  echo ".env 已更新；未检测到运行中的网关，请手动启动："
  echo "  docker compose up -d --build    # Docker 部署"
  echo "  ./start.sh                      # 本地二进制"
fi
