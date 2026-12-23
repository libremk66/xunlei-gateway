// 在 https://pan.xunlei.com/yc/home/ 的 DevTools Console 里粘贴运行。
// 运行后 JSON 会尝试复制到剪贴板；如果浏览器禁止自动复制，会在页面顶部
// 显示一个文本框，手动 Ctrl+C 即可。
(async () => {
  const credKey = Object.keys(localStorage).find((k) =>
    k.startsWith("credentials_")
  );
  const cred = credKey ? JSON.parse(localStorage.getItem(credKey)) : {};

  // deviceid 是 device sign，取第一个 . 后面的 32 位就是 x-device-id
  const sign = (localStorage.getItem("deviceid") || "").replace(/['"]/g, "");
  const dot = sign.indexOf(".");
  const deviceId = dot >= 0 ? sign.substr(dot + 1, 32) : "";

  async function copyText(text) {
    try {
      await navigator.clipboard.writeText(text);
      console.log("已复制到剪贴板");
      return;
    } catch (e) {
      // 某些浏览器/上下文禁止自动复制，走 textarea 兜底
    }

    document.querySelectorAll("textarea[data-xl-auth]").forEach((e) => e.remove());
    const ta = document.createElement("textarea");
    ta.dataset.xlAuth = "1";
    ta.value = text;
    ta.style.position = "fixed";
    ta.style.top = "10px";
    ta.style.left = "10px";
    ta.style.width = "90%";
    ta.style.height = "140px";
    ta.style.zIndex = "999999";
    ta.style.background = "#fff";
    ta.style.color = "#000";
    document.body.appendChild(ta);
    ta.focus();
    ta.select();

    let ok = false;
    try {
      ok = document.execCommand("copy");
    } catch (e) {
      // 继续保留文本框供手动复制
    }
    if (ok) {
      ta.remove();
      console.log("已复制到剪贴板");
    } else {
      console.log("自动复制失败：JSON 已放在页面顶部文本框，请手动 Ctrl+C");
    }
  }

  // 从页面已加载的同源脚本里找 algorithms.ts 的 md5 盐链
  let algorithms = [];
  console.log("正在扫描同源脚本找盐链...");
  const urls = [...new Set([...document.scripts].map((s) => s.src).filter(Boolean))]
    .filter((u) => {
      try {
        return new URL(u, location.href).origin === location.origin;
      } catch (e) {
        return false;
      }
    });

  for (const url of urls) {
    try {
      const text = await (await fetch(url)).text();
      const chain = text.match(
        /\[\{alg\s*:\s*"md5"\s*,\s*salt\s*:\s*"[^"]+"\}(?:,\{alg\s*:\s*"md5"\s*,\s*salt\s*:\s*"[^"]+"\})+\]/
      );
      if (!chain) continue;
      algorithms = [...chain[0].matchAll(/salt\s*:\s*"([^"]+)"/g)].map((m) => ({
        salt: m[1],
      }));
      break;
    } catch (e) {
      // 非文本/被 CSP 拦的同源脚本，跳过
    }
  }

  const payload = {
    token: cred.access_token || "",
    deviceId,
    clientId: "Yd0uSVGrNJhCC2oE",
    expiresAt: cred.expires_at || "",
    algorithms,
  };

  console.log(
    "结果：token=" +
      !!payload.token +
      " deviceId=" +
      !!payload.deviceId +
      " algorithms=" +
      algorithms.length
  );
  await copyText(JSON.stringify(payload));
})();
