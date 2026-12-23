#!/usr/bin/env python3
"""飞书长连接 sidecar：接收短信验证码，转发给本机网关。

只处理白名单用户的一对一私聊；验证码不落盘、不写日志。
网关侧接口要求回环来源 + X-Bridge-Token。
"""

import hashlib
import json
import logging
import os
import re
import sys
import threading
import time
import urllib.error
import urllib.request
from collections import OrderedDict
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

try:
    import lark_oapi as lark
    from lark_oapi.api.im.v1 import (
        P2ImMessageReceiveV1,
        ReplyMessageRequest,
        ReplyMessageRequestBody,
    )
except ImportError:  # pragma: no cover - 依赖缺失时给出明确指引
    print(
        "缺少 lark-oapi。安装：python3 -m pip install --user -r requirements-feishu.txt",
        file=sys.stderr,
    )
    sys.exit(1)

LOG = logging.getLogger("feishu-bridge")
CONFIG_SOURCE = "env"


class HealthHandler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path.split("?", 1)[0] != "/healthz":
            self.send_response(404)
            self.end_headers()
            return

        body = json.dumps({
            "status": "ok",
            "service": "feishu-bridge",
            "config_source": CONFIG_SOURCE,
        }).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, fmt, *args):
        # 健康检查不写访问日志。
        pass


def start_health_server():
    host = env("FEISHU_HEALTH_HOST", "127.0.0.1")
    try:
        port = int(env("FEISHU_HEALTH_PORT", "18084"))
    except ValueError:
        port = 18084

    try:
        server = ThreadingHTTPServer((host, port), HealthHandler)
    except OSError as exc:
        LOG.warning("health listener failed: %s", type(exc).__name__)
        return

    threading.Thread(target=server.serve_forever, daemon=True).start()
    LOG.info("health listener on %s:%s", host, port)

# 登录会话 id 由 worker 生成：uuid4().hex[:12]
PROMPT_RE = re.compile(r"^XL-([0-9a-fA-F]{12})\s+(\d{4,8})$", re.IGNORECASE)
BARE_CODE_RE = re.compile(r"^\d{4,8}$")
SEEN_LIMIT = 500
GATEWAY_TIMEOUT = 120

_seen = OrderedDict()
_seen_lock = threading.Lock()
_inflight = set()
_inflight_lock = threading.Lock()


class ConfigError(Exception):
    pass


def env(name, default=""):
    return (os.environ.get(name) or default).strip()


def read_secret_file(name):
    """零配置部署：从网关数据目录读取自动生成的 bridge token。"""
    candidates = [
        env("FEISHU_BRIDGE_TOKEN_FILE"),
        "/data/secrets/" + name,
        os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "data", "secrets", name),
    ]
    for path in candidates:
        if path and os.path.isfile(path):
            try:
                value = open(path, encoding="utf-8").read().strip()
                if value:
                    return value
            except OSError:
                pass
    return ""


def env_config():
    return {
        "app_id": env("FEISHU_APP_ID"),
        "app_secret": env("FEISHU_APP_SECRET"),
        "allowed_open_id": env("FEISHU_ALLOWED_OPEN_ID"),
        "bridge_token": env("FEISHU_BRIDGE_TOKEN") or read_secret_file("feishu_bridge_token"),
        "gateway_url": env("FEISHU_GATEWAY_URL", "http://127.0.0.1:18080").rstrip("/"),
        "api_base": env("FEISHU_API_BASE", "https://open.feishu.cn").rstrip("/"),
        "source": "env",
        "version": "",
    }


def fetch_gateway_config(gateway_url, bridge_token):
    """从网关拉取设置页保存的飞书配置；失败返回 None，继续用 env。"""
    if not gateway_url or not bridge_token:
        return None

    request = urllib.request.Request(
        gateway_url.rstrip("/") + "/internal/feishu/config",
        headers={"X-Bridge-Token": bridge_token},
    )
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(request, timeout=3) as response:
            payload = _read_json(response)
    except Exception as exc:
        LOG.info("gateway feishu config unavailable: %s", type(exc).__name__)
        return None

    return payload if isinstance(payload, dict) else None


def apply_gateway_config(cfg, payload):
    if not isinstance(payload, dict) or not payload.get("configured"):
        return cfg

    updated = dict(cfg)
    updated.update({
        "app_id": str(payload.get("app_id") or "").strip(),
        "app_secret": str(payload.get("app_secret") or "").strip(),
        "allowed_open_id": str(payload.get("allowed_open_id") or "").strip(),
        "api_base": str(payload.get("api_base") or "https://open.feishu.cn").strip().rstrip("/"),
        "source": "gateway",
        "version": str(payload.get("version") or ""),
    })
    return updated


def config_fingerprint(cfg):
    version = str(cfg.get("version") or "").strip()
    if version:
        return version
    raw = "\x1f".join(str(cfg.get(key) or "") for key in (
        "app_id", "app_secret", "allowed_open_id", "api_base"))
    return hashlib.sha256(raw.encode("utf-8")).hexdigest()[:16]


def config_changed(cfg, payload):
    if not isinstance(payload, dict) or not payload.get("configured"):
        return False
    return config_fingerprint(apply_gateway_config(cfg, payload)) != config_fingerprint(cfg)


def watch_config(cfg):
    """配置变化时退出进程，交由 Docker restart / start-feishu.sh 重新拉起。"""
    try:
        interval = max(3, int(env("FEISHU_CONFIG_POLL_SECONDS", "10") or "10"))
    except ValueError:
        interval = 10

    while True:
        time.sleep(interval)
        payload = fetch_gateway_config(cfg["gateway_url"], cfg["bridge_token"])
        if config_changed(cfg, payload):
            LOG.info("feishu config changed; exiting for restart")
            os._exit(3)


def app_configured(cfg):
    """飞书应用凭据（App ID/Secret/Open ID）是否已配置。"""
    return bool(cfg.get("app_id") and cfg.get("app_secret") and cfg.get("allowed_open_id"))


def load_config():
    cfg = env_config()
    payload = fetch_gateway_config(cfg["gateway_url"], cfg["bridge_token"])
    if payload is not None:
        cfg = apply_gateway_config(cfg, payload)

    if not cfg["bridge_token"]:
        raise ConfigError("缺少飞书配置：FEISHU_BRIDGE_TOKEN")

    if not cfg.get("api_base", "").startswith(("http://", "https://")):
        raise ConfigError("FEISHU_API_BASE 必须是 http:// 或 https:// 地址。")

    if not cfg["gateway_url"].startswith(("http://127.0.0.1", "http://localhost", "http://gateway", "http://xunlei-gateway")):
        raise ConfigError("FEISHU_GATEWAY_URL 必须指向本机回环地址或内部网关地址。")

    if cfg.get("allowed_open_id") and not cfg["allowed_open_id"].startswith("ou_"):
        raise ConfigError("FEISHU_ALLOWED_OPEN_ID 应以 ou_ 开头，不要带 open_id= 前缀。")

    if app_configured(cfg) and not cfg.get("api_base", "").startswith(("http://", "https://")):
        raise ConfigError("FEISHU_API_BASE 必须是 http:// 或 https:// 地址。")

    return cfg


def wait_for_app_config(cfg):
    """零配置部署：设置页尚未保存飞书 App 配置时等待，而不是退出。"""
    if app_configured(cfg):
        return cfg
    LOG.info("feishu app config not set yet; waiting for WebUI settings")
    while not app_configured(cfg):
        time.sleep(10)
        try:
            cfg = load_config()
        except ConfigError as exc:
            LOG.warning("feishu config not ready: %s", exc)
    return cfg


def parse_code_text(text):
    """返回 (session_id, code)；不匹配返回 None。"""
    match = PROMPT_RE.match((text or "").strip())
    if not match:
        return None
    return match.group(1).lower(), match.group(2)


def parse_bare_code(text):
    """只有验证码时返回 code；由网关按当前唯一等待会话解析。"""
    value = (text or "").strip()
    return value if BARE_CODE_RE.fullmatch(value) else None


def mark_seen(message_id):
    if not message_id:
        return False
    with _seen_lock:
        if message_id in _seen:
            return False
        _seen[message_id] = True
        while len(_seen) > SEEN_LIMIT:
            _seen.popitem(last=False)
    return True


def reply_text(client, message_id, text):
    body = (
        ReplyMessageRequestBody.builder()
        .content(json.dumps({"text": text}, ensure_ascii=False))
        .msg_type("text")
        .build()
    )
    request = (
        ReplyMessageRequest.builder()
        .message_id(message_id)
        .request_body(body)
        .build()
    )
    try:
        response = client.im.v1.message.reply(request)
        if not response.success():
            LOG.warning(
                "feishu reply failed: code=%s message_id=%s",
                getattr(response, "code", "?"),
                message_id,
            )
    except Exception as exc:
        LOG.warning("feishu reply error: %s message_id=%s", type(exc).__name__, message_id)


def reply_async(client, message_id, text):
    """事件回调里不直接发网络请求，避免拖慢长连接的事件确认。"""
    threading.Thread(
        target=reply_text,
        args=(client, message_id, text),
        daemon=True,
    ).start()


def post_gateway(cfg, session_id, code):
    url = cfg["gateway_url"] + "/internal/feishu/sms"
    body = json.dumps({"sessionId": session_id, "code": code}).encode("utf-8")
    request = urllib.request.Request(
        url,
        data=body,
        method="POST",
        headers={
            "Content-Type": "application/json",
            "X-Bridge-Token": cfg["bridge_token"],
        },
    )
    # 内部回环请求不走系统代理。
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(request, timeout=GATEWAY_TIMEOUT) as response:
            return response.status, _read_json(response)
    except urllib.error.HTTPError as exc:
        return exc.code, _read_json(exc)
    except Exception as exc:
        LOG.warning("gateway request failed: %s", type(exc).__name__)
        return 0, {}


def _read_json(response):
    try:
        raw = response.read()
        return json.loads(raw.decode("utf-8")) if raw else {}
    except Exception:
        return {}


def _short_error(payload):
    error = payload.get("error") if isinstance(payload, dict) else ""
    if not isinstance(error, str):
        return ""
    return " ".join(error.split())[:120]


def submit(client, cfg, message_id, session_id, code):
    label = session_id or "auto"
    try:
        reply_text(client, message_id, "已收到验证码，正在提交…")

        status_code, payload = post_gateway(cfg, session_id, code)
        status = payload.get("status") if isinstance(payload, dict) else ""
        error = _short_error(payload)

        if status_code == 200 and payload.get("ok"):
            LOG.info("login succeeded: session=%s", label)
            reply_text(client, message_id, "✅ 迅雷登录成功，token 已保存。")
        elif status_code == 200:
            LOG.info("login not completed: session=%s status=%s", label, status)
            detail = f"（{status}）" if status else ""
            suffix = f"：{error}" if error else ""
            reply_text(client, message_id, f"❌ 登录未完成{detail}{suffix}")
        elif status_code == 401:
            LOG.error("gateway rejected bridge token")
            reply_text(client, message_id, "❌ 内部认证失败，请检查 FEISHU_BRIDGE_TOKEN。")
        elif status_code == 503:
            LOG.error("gateway bridge endpoint not configured")
            reply_text(client, message_id, "❌ 网关未启用飞书桥（缺少 FEISHU_BRIDGE_TOKEN）。")
        elif status_code == 400:
            LOG.info("gateway rejected sms submission: session=%s", label)
            if error == "no_active_session":
                reply_text(
                    client,
                    message_id,
                    "❌ 当前没有等待验证码的登录会话，请先在 WebUI 开始短信登录。",
                )
            else:
                suffix = f"：{error}" if error else ""
                reply_text(client, message_id, f"❌ 验证码未接受{suffix}")
        else:
            LOG.warning("gateway unavailable: status=%s session=%s", status_code, label)
            reply_text(client, message_id, "❌ 网关暂时不可用，请在 WebUI 查看登录状态。")
    except Exception as exc:
        LOG.warning("sms submission failed: %s session=%s", type(exc).__name__, label)
    finally:
        with _inflight_lock:
            _inflight.discard(label)


def handle_message(client, cfg, data: P2ImMessageReceiveV1):
    event = data.event
    message = getattr(event, "message", None)
    sender = getattr(event, "sender", None)
    if message is None or sender is None:
        return

    # 忽略机器人/应用消息，避免与自己的回复形成循环。
    if getattr(sender, "sender_type", "") != "user":
        return

    sender_id = getattr(sender, "sender_id", None)
    open_id = getattr(sender_id, "open_id", "") if sender_id else ""
    if open_id != cfg["allowed_open_id"]:
        LOG.warning("ignored message from non-allowed sender")
        return

    if getattr(message, "chat_type", "") != "p2p":
        return

    if getattr(message, "message_type", "") != "text":
        return

    message_id = getattr(message, "message_id", "")
    if not mark_seen(message_id):
        return

    try:
        text = json.loads(getattr(message, "content", "") or "").get("text", "")
    except Exception:
        return

    if not isinstance(text, str):
        return

    parsed = parse_code_text(text)
    if parsed is None:
        bare = parse_bare_code(text)
        if bare is not None:
            # 只有一个等待中的会话时，允许只回复验证码。
            parsed = ("", bare)

    if parsed is None:
        if text.strip().upper().startswith("XL-"):
            reply_async(
                client,
                message_id,
                "格式不对：请回复「XL-<会话> <短信码>」，会话和码以提示消息为准。",
            )
        return

    session_id, code = parsed
    key = session_id or "auto"
    with _inflight_lock:
        duplicate = key in _inflight
        if not duplicate:
            _inflight.add(key)

    if duplicate:
        reply_async(client, message_id, "该登录会话已在提交验证码，请稍候。")
        return

    LOG.info("sms code received: session=%s", key)
    # 立即返回，避免阻塞长连接的事件确认；提交/等待在后台线程完成。
    try:
        threading.Thread(
            target=submit,
            args=(client, cfg, message_id, session_id, code),
            daemon=True,
        ).start()
    except Exception as exc:
        with _inflight_lock:
            _inflight.discard(key)
        LOG.warning("cannot start submit thread: %s", type(exc).__name__)


def build_handler(client, cfg):
    def on_message(data: P2ImMessageReceiveV1) -> None:
        try:
            event = getattr(data, "event", None)
            message = getattr(event, "message", None)
            sender = getattr(event, "sender", None)
            sender_id = getattr(sender, "sender_id", None) if sender else None
            open_id = getattr(sender_id, "open_id", "") if sender_id else ""
            LOG.info(
                "event received: message_id=%s sender_type=%s chat_type=%s "
                "msg_type=%s sender_match=%s",
                getattr(message, "message_id", "") if message else "",
                getattr(sender, "sender_type", "") if sender else "",
                getattr(message, "chat_type", "") if message else "",
                getattr(message, "message_type", "") if message else "",
                open_id == cfg["allowed_open_id"],
            )
            handle_message(client, cfg, data)
        except Exception as exc:
            # 不输出消息正文或验证码。
            LOG.warning("message handling failed: %s", type(exc).__name__)

    return on_message


def build_discovery_handler():
    """首次配置用：打印私聊发送者的 open_id，然后退出。"""

    def on_message(data: P2ImMessageReceiveV1) -> None:
        event = getattr(data, "event", None)
        message = getattr(event, "message", None)
        sender = getattr(event, "sender", None)
        if message is None or sender is None:
            return
        if getattr(sender, "sender_type", "") != "user":
            return
        if getattr(message, "chat_type", "") != "p2p":
            return
        sender_id = getattr(sender, "sender_id", None)
        open_id = getattr(sender_id, "open_id", "") if sender_id else ""
        if open_id:
            print(f"open_id={open_id}", flush=True)
            os._exit(0)

    return on_message


def main():
    global CONFIG_SOURCE
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s %(message)s",
    )

    discover = "--discover-open-id" in sys.argv
    try:
        if discover:
            # 发现模式只需要应用凭据，不要求 open_id / bridge token。
            app_id = env("FEISHU_APP_ID")
            app_secret = env("FEISHU_APP_SECRET")
            if not app_id or not app_secret:
                raise ConfigError("缺少环境变量：FEISHU_APP_ID, FEISHU_APP_SECRET")
            cfg = {
                "app_id": app_id,
                "app_secret": app_secret,
                "api_base": env("FEISHU_API_BASE", "https://open.feishu.cn").rstrip("/"),
            }
        else:
            cfg = load_config()
    except ConfigError as exc:
        print(str(exc), file=sys.stderr)
        return 2

    if "--check" in sys.argv:
        target = cfg.get("gateway_url", "-")
        print(
            "feishu-bridge config ok: "
            f"api_base={cfg['api_base']} gateway={target} source={cfg.get('source', 'env')}"
        )
        return 0

    if discover:
        callback = build_discovery_handler()
        print("请用飞书私聊机器人发送任意一条消息；收到后打印 open_id 并退出。", flush=True)
    else:
        cfg = wait_for_app_config(cfg)
        client = (
            lark.Client.builder()
            .app_id(cfg["app_id"])
            .app_secret(cfg["app_secret"])
            .domain(cfg["api_base"])
            .log_level(lark.LogLevel.WARNING)
            .build()
        )
        callback = build_handler(client, cfg)

    handler = (
        lark.EventDispatcherHandler.builder("", "")
        .register_p2_im_message_receive_v1(callback)
        .build()
    )
    ws_client = lark.ws.Client(
        cfg["app_id"],
        cfg["app_secret"],
        event_handler=handler,
        log_level=lark.LogLevel.WARNING,
        domain=cfg["api_base"],
    )

    if not discover:
        CONFIG_SOURCE = cfg.get("source", "env")
        start_health_server()
        LOG.info("feishu bridge starting: gateway=%s source=%s", cfg["gateway_url"], CONFIG_SOURCE)
        threading.Thread(target=watch_config, args=(cfg,), daemon=True).start()

    ws_client.start()
    return 0


if __name__ == "__main__":
    sys.exit(main())
