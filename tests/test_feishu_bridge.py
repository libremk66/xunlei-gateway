import importlib.util
import json
import os
import time
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

BRIDGE_PATH = Path(__file__).resolve().parents[1] / "scripts" / "feishu-bridge.py"
spec = importlib.util.spec_from_file_location("feishu_bridge", BRIDGE_PATH)
bridge = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bridge)

VALID_ENV = {
    "FEISHU_APP_ID": "cli_test",
    "FEISHU_APP_SECRET": "secret",
    "FEISHU_ALLOWED_OPEN_ID": "ou_test",
    "FEISHU_BRIDGE_TOKEN": "bridge-token",
}


def load_env_config(env):
    with mock.patch.dict(os.environ, env, clear=True), \
         mock.patch.object(bridge, "fetch_gateway_config", return_value=None):
        return bridge.load_config()


class ParseCodeTextTest(unittest.TestCase):
    def test_valid_formats(self):
        self.assertEqual(
            bridge.parse_code_text("XL-0123abcdef45 123456"),
            ("0123abcdef45", "123456"),
        )
        self.assertEqual(
            bridge.parse_code_text("  xl-ABCDEF012345   1234  "),
            ("abcdef012345", "1234"),
        )

    def test_invalid_formats(self):
        for text in (
            "XL-0123abcdef45",
            "XL-0123abcdef45 123",
            "XL-0123abcdef45 abcdef",
            "XL-0123abcdef45 123456 后面还有字",
            "123456",
            "",
        ):
            self.assertIsNone(bridge.parse_code_text(text), text)

    def test_bare_code(self):
        self.assertEqual(bridge.parse_bare_code("123456"), "123456")
        self.assertEqual(bridge.parse_bare_code(" 1234 "), "1234")
        for text in ("123", "123456789", "12345x", "XL-0123abcdef45 123456"):
            self.assertIsNone(bridge.parse_bare_code(text), text)

    def test_dedupe_by_message_id(self):
        bridge._seen.clear()
        self.assertTrue(bridge.mark_seen("m1"))
        self.assertFalse(bridge.mark_seen("m1"))
        self.assertFalse(bridge.mark_seen(""))
        self.assertTrue(bridge.mark_seen("m2"))

    def test_short_error_keeps_one_line(self):
        self.assertEqual(bridge._short_error({"error": "a\nb"}), "a b")
        self.assertEqual(bridge._short_error({"error": "x" * 200}), "x" * 120)
        self.assertEqual(bridge._short_error({}), "")


def make_event(text, *, open_id="ou_test", chat_type="p2p",
               sender_type="user", message_type="text", message_id="m1"):
    message = SimpleNamespace(
        message_id=message_id,
        chat_type=chat_type,
        message_type=message_type,
        content=json.dumps({"text": text}, ensure_ascii=False),
    )
    sender = SimpleNamespace(
        sender_type=sender_type,
        sender_id=SimpleNamespace(open_id=open_id),
    )
    return SimpleNamespace(event=SimpleNamespace(message=message, sender=sender))


class HandleMessageTest(unittest.TestCase):
    def setUp(self):
        bridge._seen.clear()
        with bridge._inflight_lock:
            bridge._inflight.clear()
        self.cfg = load_env_config(VALID_ENV)

    def tearDown(self):
        with bridge._inflight_lock:
            bridge._inflight.clear()

    def _wait(self, predicate, timeout=2.0):
        deadline = time.time() + timeout
        while time.time() < deadline:
            if predicate():
                return
            time.sleep(0.01)
        self.fail("condition not met within timeout")

    def test_valid_code_is_forwarded(self):
        replies = []
        posted = []
        with mock.patch.object(bridge, "reply_text", lambda c, m, t: replies.append(t)), \
             mock.patch.object(
                 bridge,
                 "post_gateway",
                 side_effect=lambda cfg, session, code: posted.append((session, code))
                 or (200, {"ok": True, "status": "success"}),
             ):
            bridge.handle_message(
                object(), self.cfg, make_event("XL-0123abcdef45 123456")
            )
            self._wait(lambda: len(replies) == 2 and not bridge._inflight)
        self.assertEqual(posted, [("0123abcdef45", "123456")])
        self.assertIn("已收到", replies[0])
        self.assertIn("成功", replies[1])

    def test_bare_code_is_forwarded_with_auto_session(self):
        replies = []
        posted = []
        with mock.patch.object(bridge, "reply_text", lambda c, m, t: replies.append(t)), \
             mock.patch.object(
                 bridge,
                 "post_gateway",
                 side_effect=lambda cfg, session, code: posted.append((session, code))
                 or (200, {"ok": True, "status": "success"}),
             ):
            bridge.handle_message(object(), self.cfg, make_event("123456"))
            self._wait(lambda: len(replies) == 2 and not bridge._inflight)
        self.assertEqual(posted, [("", "123456")])
        self.assertIn("成功", replies[1])

    def test_wrong_sender_is_ignored(self):
        with mock.patch.object(bridge, "reply_text") as reply, \
             mock.patch.object(bridge, "post_gateway") as post:
            bridge.handle_message(
                object(), self.cfg, make_event("XL-0123abcdef45 123456", open_id="ou_other")
            )
        reply.assert_not_called()
        post.assert_not_called()

    def test_group_and_bot_messages_are_ignored(self):
        with mock.patch.object(bridge, "reply_text") as reply, \
             mock.patch.object(bridge, "post_gateway") as post:
            bridge.handle_message(
                object(), self.cfg, make_event("XL-0123abcdef45 123456", chat_type="group")
            )
            bridge.handle_message(
                object(), self.cfg, make_event("XL-0123abcdef45 123456", sender_type="app")
            )
        reply.assert_not_called()
        post.assert_not_called()

    def test_malformed_xl_gets_a_hint(self):
        replies = []
        with mock.patch.object(bridge, "reply_text", lambda c, m, t: replies.append(t)), \
             mock.patch.object(bridge, "post_gateway") as post:
            bridge.handle_message(object(), self.cfg, make_event("XL-0123abcdef45"))
            self._wait(lambda: len(replies) == 1)
        post.assert_not_called()
        self.assertIn("格式", replies[0])


class LoadConfigTest(unittest.TestCase):
    def test_missing_required(self):
        with mock.patch.dict(os.environ, {}, clear=True), \
             mock.patch.object(bridge, "fetch_gateway_config", return_value=None):
            with self.assertRaises(bridge.ConfigError):
                bridge.load_config()

    def test_rejects_non_loopback_gateway(self):
        env = dict(VALID_ENV, FEISHU_GATEWAY_URL="http://192.0.2.10:18080")
        with mock.patch.dict(os.environ, env, clear=True), \
             mock.patch.object(bridge, "fetch_gateway_config", return_value=None):
            with self.assertRaises(bridge.ConfigError):
                bridge.load_config()

    def test_rejects_open_id_with_label_prefix(self):
        env = dict(VALID_ENV, FEISHU_ALLOWED_OPEN_ID="open_id=ou_test")
        with mock.patch.dict(os.environ, env, clear=True), \
             mock.patch.object(bridge, "fetch_gateway_config", return_value=None):
            with self.assertRaises(bridge.ConfigError):
                bridge.load_config()

    def test_defaults(self):
        cfg = load_env_config(VALID_ENV)
        self.assertEqual(cfg["gateway_url"], "http://127.0.0.1:18080")
        self.assertEqual(cfg["api_base"], "https://open.feishu.cn")
        self.assertEqual(cfg["source"], "env")

    def test_gateway_config_overrides_env(self):
        payload = {
            "configured": True,
            "app_id": "cli_gateway",
            "app_secret": "gateway-secret",
            "allowed_open_id": "ou_gateway",
            "api_base": "https://open.feishu.cn",
            "version": "abc123",
        }
        with mock.patch.dict(os.environ, VALID_ENV, clear=True), \
             mock.patch.object(bridge, "fetch_gateway_config", return_value=payload):
            cfg = bridge.load_config()
        self.assertEqual(cfg["app_id"], "cli_gateway")
        self.assertEqual(cfg["app_secret"], "gateway-secret")
        self.assertEqual(cfg["allowed_open_id"], "ou_gateway")
        self.assertEqual(cfg["source"], "gateway")
        self.assertEqual(cfg["version"], "abc123")

    def test_gateway_config_falls_back_to_env(self):
        with mock.patch.dict(os.environ, VALID_ENV, clear=True), \
             mock.patch.object(bridge, "fetch_gateway_config", return_value=None):
            cfg = bridge.load_config()
        self.assertEqual(cfg["app_id"], "cli_test")
        self.assertEqual(cfg["source"], "env")

    def test_config_changed_detects_version_change(self):
        cfg = dict(load_env_config(VALID_ENV))
        cfg = bridge.apply_gateway_config(cfg, {
            "configured": True,
            "app_id": "cli_test",
            "app_secret": "secret",
            "allowed_open_id": "ou_test",
            "api_base": "https://open.feishu.cn",
            "version": "v1",
        })
        same = {
            "configured": True,
            "app_id": "cli_test",
            "app_secret": "secret",
            "allowed_open_id": "ou_test",
            "api_base": "https://open.feishu.cn",
            "version": "v1",
        }
        changed = dict(same, version="v2")
        self.assertFalse(bridge.config_changed(cfg, same))
        self.assertTrue(bridge.config_changed(cfg, changed))
        self.assertFalse(bridge.config_changed(cfg, {"configured": False}))



class HealthHandlerTest(unittest.TestCase):
    def test_healthz_returns_ok(self):
        import threading
        import urllib.request
        from http.server import ThreadingHTTPServer

        server = ThreadingHTTPServer(("127.0.0.1", 0), bridge.HealthHandler)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            port = server.server_address[1]
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/healthz", timeout=5) as response:
                self.assertEqual(response.status, 200)
                payload = json.loads(response.read().decode("utf-8"))
            self.assertEqual(payload.get("status"), "ok")
        finally:
            server.shutdown()
            server.server_close()


if __name__ == "__main__":
    unittest.main()
