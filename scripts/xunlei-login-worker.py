#!/usr/bin/env python3
"""迅雷登录 worker。

只绑 127.0.0.1，给网关提供：
  POST   /sessions                 {interactive, username, password} -> {session_id}
  GET    /sessions/{id}            -> status/error/token/refresh_token/device_id/expires_at
  POST   /sessions/{id}/sms        {code}
  POST   /sessions/{id}/input      {type, ...}  页面内浏览器的输入转发
  GET    /sessions/{id}/frame      ?after=N&wait=S 当前画面（JPEG）
  DELETE /sessions/{id}
  GET    /healthz
  GET    /sessions/{id}/screenshot

浏览器一律无头运行：交互式登录在网关页面里展示画面并转发点击/拖拽/输入。
认证：X-Worker-Token == WORKER_TOKEN。
不记录手机号/密码/短信码/token。
"""

import hmac
import json
import os
import queue
import re
import sys
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

try:
    from playwright.sync_api import sync_playwright
except ImportError:  # pragma: no cover
    print("缺少 playwright；请先 pip install playwright==1.62.0", file=sys.stderr)
    sys.exit(1)

def _load_token():
    token = (os.environ.get("WORKER_TOKEN") or "").strip()
    if token:
        return token
    # 零配置部署：网关首次启动会把自动生成的 token 写到数据目录 secrets/。
    for path in (
        os.environ.get("WORKER_TOKEN_FILE", ""),
        "/data/secrets/worker_token",
        os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "data", "secrets", "worker_token"),
    ):
        if path and os.path.isfile(path):
            try:
                value = open(path, encoding="utf-8").read().strip()
                if value:
                    return value
            except OSError:
                pass
    return ""


WORKER_TOKEN = _load_token()
HOST = os.environ.get("WORKER_HOST", "127.0.0.1")
PORT = int(os.environ.get("WORKER_PORT", "18082"))
LOGIN_URL = os.environ.get("XUNLEI_LOGIN_URL", "https://pan.xunlei.com/yc/home/")
SESSION_TIMEOUT = int(os.environ.get("WORKER_SESSION_TIMEOUT", "600"))
BROWSER_TIMEOUT_MS = 60_000

VIEWPORT_WIDTH = 1280
VIEWPORT_HEIGHT = 800
FRAME_INTERVAL = 0.2
FRAME_QUALITY = 70
MAX_TEXT_LENGTH = 4000
ALLOWED_KEYS = {
    "Enter", "Backspace", "Tab", "Escape", "Delete",
    "ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown",
    "Home", "End", "PageUp", "PageDown", "Space",
}

LOGIN_DATA_JS = """
() => {
  if (location.hostname !== 'pan.xunlei.com') return {};
  const k = Object.keys(localStorage).find(k => k.startsWith('credentials_'));
  const c = k ? JSON.parse(localStorage.getItem(k)) : {};
  const s = (localStorage.getItem('deviceid') || '').replace(/['"]/g, '');
  const i = s.indexOf('.');
  return {
    token: c.access_token || '',
    refreshToken: c.refresh_token || c.refreshToken || '',
    deviceId: i >= 0 ? s.substr(i + 1, 32) : '',
    expiresAt: c.expires_at || ''
  };
}
"""

if not WORKER_TOKEN:
    print("WORKER_TOKEN 未配置（环境变量或 data/secrets/worker_token 均不存在）；拒绝启动。", file=sys.stderr)
    sys.exit(1)

sessions = {}
sessions_lock = threading.Lock()
active_lock = threading.Lock()


class Session:
    def __init__(self, session_id):
        self.id = session_id
        self.status = "starting"
        self.error = ""
        self.token = ""
        self.refresh_token = ""
        self.device_id = ""
        self.expires_at = ""
        self.created_at = time.time()
        self.code = ""
        self.code_event = threading.Event()
        self.cancel_event = threading.Event()
        self.screenshot = ""
        self.frame = b""
        self.frame_seq = 0
        self.frame_cond = threading.Condition()
        self.commands = queue.Queue()
        self.lock = threading.Lock()

    def set_status(self, status, error=""):
        with self.lock:
            self.status = status
            if error:
                self.error = error
            print(f"[worker] {self.id} -> {status}", flush=True)

    def to_dict(self, include_token=False):
        with self.lock:
            data = {
                "session_id": self.id,
                "status": self.status,
                "error": self.error,
                "device_id": self.device_id if include_token else "",
                "expires_at": self.expires_at if include_token else "",
                "viewport": {"width": VIEWPORT_WIDTH, "height": VIEWPORT_HEIGHT},
            }
            if include_token:
                data["token"] = self.token
                data["refresh_token"] = self.refresh_token
            return data


def save_screenshot(page, session):
    path = f"/tmp/xunlei-login-{session.id}.png"
    try:
        page.screenshot(path=path, full_page=False)
        os.chmod(path, 0o600)
        session.screenshot = path
    except Exception:
        pass


def publish_frame(session, data):
    with session.frame_cond:
        session.frame = data
        session.frame_seq += 1
        session.frame_cond.notify_all()


def wait_for_frame(session, after, wait):
    """等待比 after 更新的画面；超时则返回当前画面。"""
    deadline = time.time() + max(0.0, min(wait, 5.0))
    with session.frame_cond:
        while session.frame_seq <= after and not session.cancel_event.is_set():
            remaining = deadline - time.time()
            if remaining <= 0:
                break
            session.frame_cond.wait(timeout=remaining)
        return session.frame, session.frame_seq


def _coord(value, limit):
    try:
        n = int(round(float(value)))
    except (TypeError, ValueError):
        n = 0
    return max(0, min(limit - 1, n))


def handle_command(page, cmd):
    """执行页面内浏览器的一条输入指令（只在登录线程调用）。"""
    if not isinstance(cmd, dict):
        return
    kind = cmd.get("type")
    if kind == "click":
        page.mouse.click(
            _coord(cmd.get("x"), VIEWPORT_WIDTH),
            _coord(cmd.get("y"), VIEWPORT_HEIGHT),
        )
    elif kind == "drag":
        x1 = _coord(cmd.get("x1"), VIEWPORT_WIDTH)
        y1 = _coord(cmd.get("y1"), VIEWPORT_HEIGHT)
        x2 = _coord(cmd.get("x2"), VIEWPORT_WIDTH)
        y2 = _coord(cmd.get("y2"), VIEWPORT_HEIGHT)
        try:
            steps = int(cmd.get("steps") or 12)
        except (TypeError, ValueError):
            steps = 12
        steps = max(1, min(60, steps))
        page.mouse.move(x1, y1)
        page.mouse.down()
        for i in range(1, steps + 1):
            page.mouse.move(x1 + (x2 - x1) * i // steps, y1 + (y2 - y1) * i // steps)
            time.sleep(0.012)
        page.mouse.up()
    elif kind == "wheel":
        page.mouse.move(
            _coord(cmd.get("x"), VIEWPORT_WIDTH),
            _coord(cmd.get("y"), VIEWPORT_HEIGHT),
        )
        try:
            dy = int(cmd.get("dy") or 0)
        except (TypeError, ValueError):
            dy = 0
        page.mouse.wheel(0, max(-3000, min(3000, dy)))
    elif kind == "text":
        text = str(cmd.get("text") or "")[:MAX_TEXT_LENGTH]
        if text:
            page.keyboard.insert_text(text)
    elif kind == "key":
        key = str(cmd.get("key") or "")
        if key in ALLOWED_KEYS:
            page.keyboard.press(key)


def drain_commands(page, session):
    while True:
        try:
            cmd = session.commands.get_nowait()
        except queue.Empty:
            return
        try:
            handle_command(page, cmd)
        except Exception as exc:  # noqa: BLE001
            print(f"[worker] input failed: {type(exc).__name__}", flush=True)


def read_login_data(page):
    try:
        data = page.evaluate(LOGIN_DATA_JS)
        return data if isinstance(data, dict) else {}
    except Exception:
        return {}


def interactive_wait(session, page, timeout, status_text):
    """交互式登录循环：持续发布画面、执行输入指令，直到读到 token 或超时。"""
    deadline = time.time() + timeout
    session.set_status("waiting_manual", status_text)
    last_frame = 0.0
    while time.time() < deadline:
        if session.cancel_event.is_set():
            return None, "cancelled"
        drain_commands(page, session)
        data = read_login_data(page)
        if data.get("token") and data.get("deviceId"):
            return data, None
        now = time.time()
        if now - last_frame >= FRAME_INTERVAL:
            try:
                publish_frame(session, page.screenshot(type="jpeg", quality=FRAME_QUALITY))
            except Exception:
                pass
            last_frame = now
        time.sleep(0.04)
    return None, "expired"


def run_captcha_interactive(page, session):
    """验证码挑战出现时切换到页面内浏览器：用户完成验证后继续短信流程。

    返回 (True, None) 表示验证已通过（继续后续流程）；(None, reason) 表示取消/超时。
    若在验证过程中就拿到 token/deviceId，返回 (data, None)。
    """
    session.set_status("waiting_manual", "请在页面内的浏览器中完成验证。")
    deadline = time.time() + SESSION_TIMEOUT
    last_frame = 0.0
    while time.time() < deadline:
        if session.cancel_event.is_set():
            return None, "cancelled"
        drain_commands(page, session)
        data = read_login_data(page)
        if data.get("token") and data.get("deviceId"):
            return data, None
        # 验证码消失 => 通过，继续短信流程。
        still_challenge = False
        for keyword in ("拖动滑块", "请完成验证", "安全验证", "请依次点击"):
            try:
                if page.get_by_text(keyword, exact=False).count() > 0:
                    still_challenge = True
                    break
            except Exception:
                still_challenge = True
                break
        if not still_challenge:
            # 等页面进入短信验证码界面（或已结束）。
            try:
                page.locator('input[placeholder="请输入验证码"]').wait_for(
                    state="visible", timeout=3_000)
                return True, None
            except Exception:
                continue
        now = time.time()
        if now - last_frame >= FRAME_INTERVAL:
            try:
                publish_frame(session, page.screenshot(type="jpeg", quality=FRAME_QUALITY))
            except Exception:
                pass
            last_frame = now
        time.sleep(0.04)
    return None, "expired"


def apply_login_data(session, data):
    if not data or not data.get("token") or not data.get("deviceId"):
        return False
    with session.lock:
        session.token = data["token"]
        session.refresh_token = data.get("refreshToken") or ""
        session.device_id = data["deviceId"]
        session.expires_at = data.get("expiresAt") or ""
    session.set_status("success")
    return True


def _login_flow(page, session, username, password, interactive):
    page.goto(LOGIN_URL, wait_until="domcontentloaded", timeout=BROWSER_TIMEOUT_MS)
    page.wait_for_timeout(1500)

    login_button = page.get_by_text("立即登录", exact=True)
    if login_button.count() > 0:
        login_button.first.click(timeout=10_000)
        page.wait_for_timeout(3000)

    if interactive:
        data, reason = interactive_wait(
            session, page, SESSION_TIMEOUT, "请在页面内的浏览器中完成登录。")
        if data is None:
            session.set_status(
                reason,
                "等待登录超时。" if reason == "expired" else "",
            )
            return
        apply_login_data(session, data)
        return

    phone = page.locator('input[placeholder="请输入手机号"]')
    phone.wait_for(state="visible", timeout=30_000)
    phone.fill(username)

    agreement = page.locator("input.xlucommon-login-checkbox")
    if agreement.count() > 0:
        try:
            agreement.first.check(force=True, timeout=5_000)
        except Exception:
            pass

    get_code = page.locator("span.xlubase-login-content__code")
    get_code.wait_for(state="visible", timeout=10_000)
    get_code.first.click(timeout=10_000)
    page.wait_for_timeout(1500)

    for keyword in ("拖动滑块", "请完成验证", "安全验证", "请依次点击"):
        if page.get_by_text(keyword, exact=False).count() > 0:
            # 遇到图片/滑块验证：切到页面内浏览器，由用户完成验证后继续短信登录。
            data, reason = run_captcha_interactive(page, session)
            if data is True:
                break
            if data is None:
                session.set_status(
                    reason,
                    "等待验证超时。" if reason == "expired" else "",
                )
                return
            apply_login_data(session, data)
            return

    session.set_status("sms_requested")
    if not session.code_event.wait(timeout=SESSION_TIMEOUT):
        save_screenshot(page, session)
        session.set_status("expired", "等待短信验证码超时。")
        return

    if session.cancel_event.is_set():
        session.set_status("cancelled")
        return

    code = session.code.strip()
    if not code:
        session.set_status("failed", "短信验证码为空。")
        return

    page.locator('input[placeholder="请输入验证码"]').fill(code)
    page.locator("button.xlucommon-login-button").click(timeout=10_000)
    session.set_status("submitting")

    page.wait_for_function(
        """() => location.hostname === 'pan.xunlei.com' &&
            Object.keys(localStorage).some(k => k.startsWith('credentials_'))""",
        timeout=60_000,
    )

    data = page.evaluate(
        """() => {
          const k = Object.keys(localStorage).find(k => k.startsWith('credentials_'));
          const c = k ? JSON.parse(localStorage.getItem(k)) : {};
          const s = (localStorage.getItem('deviceid') || '').replace(/['"]/g, '');
          const i = s.indexOf('.');
          return {
            token: c.access_token || '',
            refreshToken: c.refresh_token || c.refreshToken || '',
            deviceId: i >= 0 ? s.substr(i + 1, 32) : '',
            expiresAt: c.expires_at || ''
          };
        }"""
    )

    if not apply_login_data(session, data):
        save_screenshot(page, session)
        session.set_status("failed", "登录成功但没读到 token/deviceId。")


def run_login(session, username, password, interactive):
    try:
        with sync_playwright() as p:
            browser = p.chromium.launch(
                headless=True,
                args=["--no-sandbox", "--disable-gpu", "--disable-dev-shm-usage"],
            )
            try:
                context = browser.new_context(
                    viewport={"width": VIEWPORT_WIDTH, "height": VIEWPORT_HEIGHT},
                    locale="zh-CN",
                )
                page = context.new_page()
                page.set_default_timeout(30_000)
                _login_flow(page, session, username, password, interactive)
            finally:
                try:
                    browser.close()
                except Exception:
                    pass
    except Exception as exc:
        session.set_status("failed", f"登录失败：{type(exc).__name__}")
    finally:
        try:
            active_lock.release()
        except RuntimeError:
            pass


def start_session(username, password, interactive=False):
    if not active_lock.acquire(blocking=False):
        raise RuntimeError("已有登录会话在运行")

    session_id = uuid.uuid4().hex[:12]
    session = Session(session_id)
    with sessions_lock:
        sessions[session_id] = session

    thread = threading.Thread(
        target=run_login,
        args=(session, username, password, interactive),
        daemon=True,
    )
    thread.start()
    return session


class Handler(BaseHTTPRequestHandler):
    server_version = "xunlei-login-worker/1.0"

    def log_message(self, fmt, *args):
        # 不记录请求体（可能含密码/验证码）。
        print("[worker] " + (fmt % args), flush=True)

    def _json(self, status, payload):
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _auth(self):
        provided = self.headers.get("X-Worker-Token", "")
        return hmac.compare_digest(provided, WORKER_TOKEN)

    def _read_json(self):
        length = int(self.headers.get("Content-Length", "0") or 0)
        if length <= 0 or length > 64 * 1024:
            return None
        try:
            return json.loads(self.rfile.read(length).decode("utf-8"))
        except Exception:
            return None

    def _session_id(self):
        path = urlparse(self.path).path
        match = re.fullmatch(
            r"/sessions/([A-Za-z0-9_-]{1,64})(?:/sms|/screenshot|/frame|/input)?",
            path)
        return match.group(1) if match else ""

    def _get_session(self, session_id):
        with sessions_lock:
            return sessions.get(session_id)

    def _send_frame(self, session):
        query = parse_qs(urlparse(self.path).query)
        try:
            after = int((query.get("after") or ["0"])[0])
        except ValueError:
            after = 0
        try:
            wait = float((query.get("wait") or ["0"])[0])
        except ValueError:
            wait = 0.0
        data, seq = wait_for_frame(session, after, wait)
        if not data:
            self._json(404, {"error": "no frame"})
            return
        self.send_response(200)
        self.send_header("Content-Type", "image/jpeg")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("X-Frame-Seq", str(seq))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        path = urlparse(self.path).path
        if path == "/healthz":
            self._json(200, {"status": "ok", "worker": "xunlei-login"})
            return

        if not self._auth():
            self._json(401, {"error": "unauthorized"})
            return

        session_id = self._session_id()
        if not session_id:
            self._json(404, {"error": "not found"})
            return

        session = self._get_session(session_id)
        if session is None:
            self._json(404, {"error": "session not found"})
            return

        if path.endswith("/frame"):
            self._send_frame(session)
            return

        if path.endswith("/screenshot"):
            if not session.screenshot or not Path(session.screenshot).exists():
                self._json(404, {"error": "no screenshot"})
                return
            data = Path(session.screenshot).read_bytes()
            self.send_response(200)
            self.send_header("Content-Type", "image/png")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)
            return

        include_token = session.status == "success"
        self._json(200, session.to_dict(include_token=include_token))

    def do_POST(self):
        if not self._auth():
            self._json(401, {"error": "unauthorized"})
            return

        path = urlparse(self.path).path
        if path == "/sessions":
            data = self._read_json() or {}
            if "interactive" in data:
                interactive = bool(data["interactive"])
            else:
                interactive = bool(data.get("manual", False))
            print(
                f"[worker] session start: interactive={interactive} keys={sorted(data.keys())}",
                flush=True,
            )
            username = str(data.get("username") or "").strip()
            password = str(data.get("password") or "")
            if not interactive and (not username or not password):
                self._json(400, {"error": "username/password required"})
                return
            try:
                session = start_session(username, password, interactive)
            except RuntimeError as exc:
                self._json(409, {"error": str(exc)})
                return
            self._json(202, {"session_id": session.id, "status": session.status})
            return

        if path.endswith("/input"):
            session_id = self._session_id()
            session = self._get_session(session_id)
            if session is None:
                self._json(404, {"error": "session not found"})
                return
            data = self._read_json()
            if not isinstance(data, dict) or not data.get("type"):
                self._json(400, {"error": "invalid input"})
                return
            session.commands.put(data)
            self._json(200, {"ok": True})
            return

        if path.endswith("/sms"):
            session_id = self._session_id()
            session = self._get_session(session_id)
            if session is None:
                self._json(404, {"error": "session not found"})
                return
            data = self._read_json() or {}
            code = str(data.get("code") or "").strip()
            if not code:
                self._json(400, {"error": "code required"})
                return
            with session.lock:
                if session.status not in ("sms_requested", "waiting_sms"):
                    self._json(409, {"error": "session is not waiting for sms"})
                    return
                session.code = code
                session.status = "submitting"
            session.code_event.set()
            self._json(200, {"status": "submitting"})
            return

        self._json(404, {"error": "not found"})

    def do_DELETE(self):
        if not self._auth():
            self._json(401, {"error": "unauthorized"})
            return
        session_id = self._session_id()
        session = self._get_session(session_id)
        if session is None:
            self._json(404, {"error": "session not found"})
            return
        session.cancel_event.set()
        session.code_event.set()
        with session.frame_cond:
            session.frame_cond.notify_all()
        self._json(200, {"status": "cancelling"})


def main():
    server = ThreadingHTTPServer((HOST, PORT), Handler)
    print(f"[worker] listening on http://{HOST}:{PORT}", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
