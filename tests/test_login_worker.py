import importlib.util
import os
import unittest
from pathlib import Path

os.environ.setdefault("WORKER_TOKEN", "test-token")

WORKER_PATH = Path(__file__).resolve().parents[1] / "scripts" / "xunlei-login-worker.py"
spec = importlib.util.spec_from_file_location("xunlei_login_worker", WORKER_PATH)
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class LoginWorkerTest(unittest.TestCase):
    def test_apply_login_data_keeps_refresh_token(self):
        session = worker.Session("0123456789ab")
        ok = worker.apply_login_data(
            session,
            {
                "token": "access",
                "refreshToken": "refresh",
                "deviceId": "d" * 32,
                "expiresAt": "2030-01-01T00:00:00Z",
            },
        )
        self.assertTrue(ok)
        data = session.to_dict(include_token=True)
        self.assertEqual(data["token"], "access")
        self.assertEqual(data["refresh_token"], "refresh")
        self.assertEqual(data["device_id"], "d" * 32)
        self.assertEqual(session.status, "success")

    def test_login_js_captures_refresh_token(self):
        self.assertIn("refreshToken", worker.LOGIN_DATA_JS)
        self.assertIn("refresh_token", worker.LOGIN_DATA_JS)

    def test_input_command_is_sanitized(self):
        self.assertNotIn("Control", worker.ALLOWED_KEYS)
        self.assertIn("Enter", worker.ALLOWED_KEYS)
        self.assertIn("Backspace", worker.ALLOWED_KEYS)

    def test_wait_for_frame_returns_latest(self):
        session = worker.Session("abcdef123456")
        worker.publish_frame(session, b"a")
        data, seq = worker.wait_for_frame(session, 0, 0)
        self.assertEqual(data, b"a")
        self.assertEqual(seq, 1)

    def test_session_dict_exposes_viewport(self):
        session = worker.Session("abcdef123456")
        data = session.to_dict()
        self.assertEqual(data["viewport"], {"width": 1280, "height": 800})


if __name__ == "__main__":
    unittest.main()
