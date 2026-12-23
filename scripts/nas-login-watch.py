#!/usr/bin/env python3
"""在宿主机桌面开一个 Chromium，等用户登录迅雷，自动抓 token/deviceId。

用法:
  DISPLAY=:1 python3 scripts/nas-login-watch.py

浏览器会出现在桌面（本机屏幕或远程桌面）。用户登录后，脚本把
token/deviceId/expiresAt 写入 /tmp/xunlei-auth.json（0600），不打印 token。
"""

import argparse
import json
import os
import sys
import time

from playwright.sync_api import sync_playwright

CLIENT_ID = "Yd0uSVGrNJhCC2oE"
JS = """
(arg) => {
  const k = Object.keys(localStorage).find(k => k.startsWith('credentials_'));
  const c = k ? JSON.parse(localStorage.getItem(k)) : {};
  const s = (localStorage.getItem('deviceid') || '').replace(/['"]/g, '');
  const i = s.indexOf('.');
  return {
    token: c.access_token || '',
    deviceId: i >= 0 ? s.substr(i + 1, 32) : '',
    clientId: arg,
    expiresAt: c.expires_at || ''
  };
}
"""


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument(
        "--profile",
        default=os.path.expanduser("~/.xunlei-browser-profile"),
        help="持久化浏览器档案（登录态会保留）",
    )
    ap.add_argument("--out", default="/tmp/xunlei-auth.json")
    ap.add_argument("--shot", default="/tmp/xunlei-nas-login.png")
    ap.add_argument("--timeout", type=int, default=1800)
    args = ap.parse_args()

    os.makedirs(args.profile, mode=0o700, exist_ok=True)

    with sync_playwright() as p:
        ctx = p.chromium.launch_persistent_context(
            args.profile,
            headless=False,
            no_viewport=True,
            args=[
                "--no-sandbox",
                "--disable-gpu",
                "--disable-dev-shm-usage",
                "--start-maximized",
            ],
        )
        page = ctx.pages[0] if ctx.pages else ctx.new_page()
        page.goto(
            "https://pan.xunlei.com/yc/home/",
            wait_until="domcontentloaded",
            timeout=60000,
        )
        page.wait_for_timeout(3000)

        try:
            page.screenshot(path=args.shot, full_page=False)
            print(f"SHOT {args.shot}", flush=True)
        except Exception as exc:  # noqa: BLE001
            print(f"SHOT_FAIL {type(exc).__name__}: {exc}", flush=True)

        print(
            "WAITING 请在宿主机桌面（本机或远程桌面）的 Chromium 里登录迅雷",
            flush=True,
        )

        deadline = time.time() + args.timeout
        while time.time() < deadline:
            try:
                data = page.evaluate(JS, CLIENT_ID)
            except Exception:
                data = {}

            if data.get("token") and data.get("deviceId"):
                tmp = args.out + ".tmp"
                fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
                with os.fdopen(fd, "w") as fh:
                    json.dump(data, fh, ensure_ascii=False)
                os.chmod(tmp, 0o600)
                os.replace(tmp, args.out)
                print(f"DONE {args.out}", flush=True)
                print(
                    "token=ok deviceId=ok expiresAt="
                    + (data.get("expiresAt") or "(unknown)"),
                    flush=True,
                )
                time.sleep(3)
                ctx.close()
                return 0

            time.sleep(2)

        print("TIMEOUT 没等到登录", file=sys.stderr, flush=True)
        ctx.close()
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
