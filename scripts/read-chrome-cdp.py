#!/usr/bin/env python3
"""从已开启 --remote-debugging-port 的 Chrome 读取迅雷 token/deviceId。

用法:
  python3 scripts/read-chrome-cdp.py --cdp http://<pc-ip>:9222

默认写入 /tmp/xunlei-auth.json（0600），不打印 token。
之后运行:
  ./token-configure.sh --from-json-file /tmp/xunlei-auth.json
"""

import argparse
import json
import os
import sys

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
        "--cdp",
        default=os.environ.get("XUNLEI_CDP_URL", "http://127.0.0.1:9222"),
        help="Chrome CDP 地址，例如 http://<pc-ip>:9222",
    )
    ap.add_argument("--out", default="/tmp/xunlei-auth.json")
    ap.add_argument("--url-match", default="pan.xunlei.com")
    args = ap.parse_args()

    with sync_playwright() as pw:
        browser = pw.chromium.connect_over_cdp(args.cdp)
        pages = []
        for ctx in browser.contexts:
            pages.extend(ctx.pages)

        if not pages:
            print("没有打开的页面；请先在调试 Chrome 里登录迅雷。", file=sys.stderr)
            return 1

        page = next((p for p in pages if args.url_match in (p.url or "")), None)
        if page is None:
            print("没找到迅雷页面。当前页面：", file=sys.stderr)
            for p in pages:
                print(f"  {p.url}", file=sys.stderr)
            return 1

        try:
            page.wait_for_function(
                "() => Object.keys(localStorage).some(k => k.startsWith('credentials_'))",
                timeout=5000,
            )
        except Exception:
            pass

        data = page.evaluate(JS, CLIENT_ID)

        if not data.get("token"):
            print(
                "页面里没有 access_token：可能还没登录完成，请在调试 Chrome 里登录后再试。",
                file=sys.stderr,
            )
            return 1
        if not data.get("deviceId"):
            print(
                "页面里没有 deviceid：请在迅雷页面刷新后再试。",
                file=sys.stderr,
            )
            return 1

        out = os.path.abspath(args.out)
        tmp = out + ".tmp"
        fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, "w") as fh:
            json.dump(data, fh, ensure_ascii=False)
        os.chmod(tmp, 0o600)
        os.replace(tmp, out)

        print(f"已写入 {out}")
        print(
            "token=ok deviceId=ok expiresAt="
            + (data.get("expiresAt") or "(unknown)")
        )
        # 不调用 browser.close()，避免把用户正在用的 Chrome 关掉。
        return 0


if __name__ == "__main__":
    raise SystemExit(main())
