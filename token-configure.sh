#!/usr/bin/env bash
#
# 用浏览器登录得到的 access_token 配置网关（token 模式）。
#
# 推荐（一次粘贴）：
#   浏览器 Console 运行 scripts/browser-token-copy.js 的代码 → 剪贴板得到 JSON
#   ./token-configure.sh --from-json        # 粘贴一次，回车
#
# 也可以把 JSON 存成文件（权限 600）后：
#   ./token-configure.sh --from-json-file /path/to/auth.json
#
# 保留原来的逐项交互模式（不带参数运行）。
# 可选 --no-restart：只写 .env，不重启。
#
set -euo pipefail
cd "$(dirname "$0")"

no_restart=0
from_json=0
json_file=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --no-restart)
      no_restart=1
      shift
      ;;
    --from-json)
      from_json=1
      shift
      ;;
    --from-json-file)
      from_json=1
      json_file="${2:-}"
      if [[ -z "$json_file" ]]; then
        echo "--from-json-file 需要文件路径" >&2
        exit 2
      fi
      shift 2
      ;;
    -h|--help)
      sed -n '2,16p' "$0"
      exit 0
      ;;
    *)
      echo "未知参数: $1" >&2
      exit 2
      ;;
  esac
done

ACCOUNT_DOMAIN="${XUNLEI_ACCOUNT_DOMAIN:-https://xluser-ssl.xunlei.com}"

# 读取已有 .env 作为默认值。
# 不能用 source：XUNLEI_ALGORITHMS 是含双引号的 JSON，shell 会把双引号吃掉。
env_get() {
  grep -E "^$1=" .env 2>/dev/null | head -1 | cut -d= -f2- || true
}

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

access_token=""
device_id=""
client_id=""
algorithms=""
api_key=""
token_expires_at=""

if [[ "$from_json" == "1" ]]; then
  if [[ -n "$json_file" ]]; then
    [[ -r "$json_file" ]] || { echo "读不到文件：$json_file" >&2; exit 1; }
    auth_json="$(cat "$json_file")"
    perm="$(stat -c '%a' "$json_file" 2>/dev/null || echo '?')"
    if [[ "$perm" != "600" && "$perm" != "400" ]]; then
      echo "提示：$json_file 权限是 $perm，建议 chmod 600" >&2
    fi
  else
    echo "把浏览器 Console 复制的一整段 JSON 粘贴到这里，然后回车。"
    read -rp "JSON: " auth_json
  fi
  [[ -n "$auth_json" ]] || { echo "JSON 为空，已取消。" >&2; exit 1; }

  json_tmp="$(mktemp)"
  chmod 600 "$json_tmp"
  printf '%s' "$auth_json" > "$json_tmp"

  parsed="$(mktemp)"
  chmod 600 "$parsed"
  if ! python3 - "$json_tmp" "$parsed" <<'PY'
import json, re, shlex, sys

try:
    with open(sys.argv[1]) as fh:
        data = json.load(fh)
except Exception as exc:
    sys.exit(f"JSON 解析失败: {exc}")

token = (data.get("token") or data.get("access_token") or "").strip()
device_id = (data.get("deviceId") or data.get("device_id") or "").strip()
client_id = (data.get("clientId") or "").strip()
expires_at = (data.get("expiresAt") or data.get("expires_at") or "").strip()
algorithms = data.get("algorithms")

if not token:
    sys.exit("JSON 缺少 token")
if not device_id:
    sys.exit("JSON 缺少 deviceId")

if not algorithms:
    # 刷新 token 时可以省略，脚本会回退到 .env 里已有的盐链
    normalized = ""
else:
    if isinstance(algorithms, str):
        raw = algorithms.strip()
        try:
            arr = json.loads(raw)
        except json.JSONDecodeError:
            salts = re.findall(r'salt\s*:\s*["\']([^"\']+)["\']', raw)
            arr = [{"salt": s} for s in salts]
    elif isinstance(algorithms, list):
        arr = algorithms
    else:
        arr = None

    if (not isinstance(arr, list) or not arr or
            not all(isinstance(x, dict) and isinstance(x.get("salt"), str) for x in arr)):
        sys.exit("JSON 里的 algorithms 格式无效")

    normalized = json.dumps(
        [{"salt": x["salt"]} for x in arr],
        ensure_ascii=False,
        separators=(",", ":"),
    )

with open(sys.argv[2], "w") as f:
    f.write(f"access_token={shlex.quote(token)}\n")
    f.write(f"device_id={shlex.quote(device_id)}\n")
    f.write(f"client_id={shlex.quote(client_id)}\n")
    f.write(f"algorithms={shlex.quote(normalized)}\n")
    f.write(f"expires_at={shlex.quote(expires_at)}\n")
PY
  then
    rm -f "$json_tmp" "$parsed"
    echo "JSON 内容不完整，已取消。" >&2
    exit 1
  fi

  # shellcheck disable=SC1090
  . "$parsed"
  rm -f "$json_tmp" "$parsed"

  current_client_id="$(env_get XUNLEI_CLIENT_ID)"
  client_id="${client_id:-${current_client_id:-Yd0uSVGrNJhCC2oE}}"

  # 刷新 token 时可以不带 algorithms，沿用 .env 或本地已提取的盐链
  algorithms="${algorithms:-$(env_get XUNLEI_ALGORITHMS)}"
  if [[ -z "$algorithms" && -f algorithms.local.json ]]; then
    algorithms="$(cat algorithms.local.json)"
  fi
  if [[ -z "$algorithms" ]]; then
    echo "JSON、.env 和 algorithms.local.json 都没有 algorithms；请用完整浏览器脚本或手动补。" >&2
    exit 1
  fi

  current_api_key="$(env_get GATEWAY_API_KEY)"
  api_key="${current_api_key:-${GATEWAY_API_KEY:-}}"
  if [[ -z "$api_key" ]]; then
    api_key="$(openssl rand -hex 24)"
    echo "GATEWAY_API_KEY=$api_key"
  fi

  token_expires_at="${expires_at:-}"
else
  cat <<'EOF'
获取 token：
  1. 浏览器登录 https://pan.xunlei.com/yc/home/
  2. F12 → Console，运行 scripts/browser-token-copy.js 的代码
  3. 更省事的做法：直接运行 ./token-configure.sh --from-json，粘贴一次
EOF

  read -rsp "XUNLEI_ACCESS_TOKEN: " access_token; echo
  if [[ -z "$access_token" ]]; then
    echo "token 为空，已取消。" >&2
    exit 1
  fi

  current_device_id="$(env_get XUNLEI_DEVICE_ID)"
  current_device_id="${current_device_id:-${XUNLEI_DEVICE_ID:-}}"
  while true; do
    read -rp "XUNLEI_DEVICE_ID [${current_device_id:-必填}]: " device_id
    device_id="${device_id:-$current_device_id}"
    if [[ -n "$device_id" ]]; then
      break
    fi
    echo "必填：填浏览器同一个 api-pan 请求的 x-device-id，不要随便生成。"
  done

  current_client_id="$(env_get XUNLEI_CLIENT_ID)"
  current_client_id="${current_client_id:-${XUNLEI_CLIENT_ID:-Yd0uSVGrNJhCC2oE}}"
  read -rp "XUNLEI_CLIENT_ID [${current_client_id}]: " client_id
  client_id="${client_id:-$current_client_id}"

  current_algorithms="$(env_get XUNLEI_ALGORITHMS)"
  current_algorithms="${current_algorithms:-${XUNLEI_ALGORITHMS:-}}"
  if [[ -z "$current_algorithms" && -f algorithms.local.json ]]; then
    current_algorithms="$(cat algorithms.local.json)"
  fi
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

  current_api_key="$(env_get GATEWAY_API_KEY)"
  current_api_key="${current_api_key:-${GATEWAY_API_KEY:-}}"
  read -rsp "GATEWAY_API_KEY [留空保留/自动生成]: " api_key; echo
  api_key="${api_key:-$current_api_key}"
  if [[ -z "$api_key" ]]; then
    api_key="$(openssl rand -hex 24)"
    echo "GATEWAY_API_KEY=$api_key"
  fi

  token_expires_at=""
fi

echo
echo "正在校验 token（调用 /v1/user/me）..."
me_json="$(
  printf 'silent\nshow-error\nheader = "Authorization: Bearer %s"\nurl = "%s/v1/user/me"\nmax-time = 15\n' \
    "$access_token" "$ACCOUNT_DOMAIN" | curl -K - 2>/dev/null || true
)"

user_id=""
user_name=""
if [[ -n "$me_json" ]]; then
  user_id="$(python3 -c 'import json,sys; print(json.load(sys.stdin).get("id") or "")' <<<"$me_json" 2>/dev/null || true)"
  user_name="$(python3 -c 'import json,sys; print(json.load(sys.stdin).get("name") or "")' <<<"$me_json" 2>/dev/null || true)"
fi

if [[ -n "$user_id" ]]; then
  echo "token 有效：user_id=${user_id} user_name=${user_name}"
else
  echo "⚠️ token 校验未通过（网络不可达或 token 已失效）。"
  read -rp "仍然写入并重启？[y/N]: " force
  if [[ ! "$force" =~ ^[Yy]$ ]]; then
    echo "已取消，.env 未修改。"
    exit 1
  fi
fi

tmp="$(mktemp)"
chmod 600 "$tmp"
{
  printf 'XUNLEI_AUTH_MODE=token\n'
  printf 'XUNLEI_ACCESS_TOKEN=%s\n' "$access_token"
  printf 'XUNLEI_CLIENT_ID=%s\n' "$client_id"
  printf 'XUNLEI_DEVICE_ID=%s\n' "$device_id"
  printf 'XUNLEI_ALGORITHMS=%s\n' "$algorithms"
  printf 'XUNLEI_TOKEN_EXPIRES_AT=%s\n' "$token_expires_at"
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
unset access_token api_key me_json auth_json

echo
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

echo "完成。验证："
echo "  curl -s http://127.0.0.1:18080/healthz"
echo "  curl -s -H \"X-API-Key: <KEY>\" http://127.0.0.1:18080/api/v1/account"
