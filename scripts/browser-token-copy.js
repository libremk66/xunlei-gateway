// 在 https://pan.xunlei.com/yc/home/ 的 DevTools Console 里粘贴运行。
// 只取 token / deviceId / expiresAt；algorithms 由 NAS 上的
// algorithms.local.json 兜底（token-configure.sh 会自动使用）。
// 运行后会尝试复制 JSON；失败会在页面顶部显示文本框，手动 Ctrl+C。
(async () => {
  const credKey = Object.keys(localStorage).find((k) =>
    k.startsWith("credentials_")
  );
  const cred = credKey ? JSON.parse(localStorage.getItem(credKey)) : {};

  // deviceid 是 device sign，取第一个 . 后面的 32 位就是 x-device-id
  const sign = (localStorage.getItem("deviceid") || "").replace(/['"]/g, "");
  const dot = sign.indexOf(".");
  const deviceId = dot >= 0 ? sign.substr(dot + 1, 32) : "";

  const payload = {
    token: cred.access_token || "",
    deviceId,
    clientId: "Yd0uSVGrNJhCC2oE",
    expiresAt: cred.expires_at || "",
  };

  console.log(
    "结果：token=" + !!payload.token + " deviceId=" + !!payload.deviceId
  );

  const text = JSON.stringify(payload);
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
    console.log("自动复制失败：JSON 已在页面顶部文本框，请手动 Ctrl+C");
  }
})();
