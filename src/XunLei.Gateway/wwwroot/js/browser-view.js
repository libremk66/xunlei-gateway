(() => {
    const view = document.querySelector("[data-browser-view]");
    if (!view) {
        return;
    }

    const frameUrl = view.dataset.frameUrl;
    const inputUrl = view.dataset.inputUrl;
    const stateUrl = view.dataset.stateUrl;
    const screen = view.querySelector("#browser-screen");
    const img = view.querySelector("#browser-frame");
    const status = view.querySelector("#browser-status");
    const textInput = view.querySelector("#browser-text");
    const tokenInput = view.querySelector('input[name="__RequestVerificationToken"]');
    const token = tokenInput ? tokenInput.value : "";

    let frameSeq = 0;
    let stopped = false;

    function setStatus(text) {
        if (status) {
            status.textContent = text;
        }
    }

    async function sendInput(payload) {
        try {
            await fetch(inputUrl, {
                method: "POST",
                credentials: "same-origin",
                headers: {
                    "Content-Type": "application/json",
                    "RequestVerificationToken": token,
                },
                body: JSON.stringify(payload),
            });
        } catch {
            // 网络抖动时忽略，下一次操作会重试。
        }
    }

    function screenPoint(event) {
        const rect = img.getBoundingClientRect();
        const width = img.naturalWidth || 1280;
        const height = img.naturalHeight || 800;
        return {
            x: Math.round((event.clientX - rect.left) * width / rect.width),
            y: Math.round((event.clientY - rect.top) * height / rect.height),
        };
    }

    let dragStart = null;

    screen.addEventListener("pointerdown", (event) => {
        if (!img.complete || !img.naturalWidth) {
            return;
        }
        event.preventDefault();
        screen.setPointerCapture(event.pointerId);
        dragStart = screenPoint(event);
    });

    screen.addEventListener("pointerup", async (event) => {
        if (!dragStart) {
            return;
        }
        const start = dragStart;
        dragStart = null;
        const end = screenPoint(event);
        const rect = img.getBoundingClientRect();
        const scale = (img.naturalWidth || 1280) / rect.width;
        const distance = Math.hypot(end.x - start.x, end.y - start.y) * scale;
        if (distance < 6) {
            await sendInput({ type: "click", x: end.x, y: end.y });
        } else {
            await sendInput({ type: "drag", x1: start.x, y1: start.y, x2: end.x, y2: end.y });
        }
    });

    screen.addEventListener("wheel", (event) => {
        event.preventDefault();
        const point = screenPoint(event);
        sendInput({ type: "wheel", x: point.x, y: point.y, dy: event.deltaY });
    }, { passive: false });

    function sendText() {
        const text = textInput.value;
        if (!text) {
            return;
        }
        sendInput({ type: "text", text });
        textInput.value = "";
    }

    view.querySelector("#browser-send").addEventListener("click", sendText);
    textInput.addEventListener("keydown", (event) => {
        if (event.key === "Enter") {
            event.preventDefault();
            sendText();
            sendInput({ type: "key", key: "Enter" });
        }
    });
    view.querySelectorAll("[data-key]").forEach((button) => {
        button.addEventListener("click", () => sendInput({ type: "key", key: button.dataset.key }));
    });

    async function pollFrames() {
        while (!stopped) {
            try {
                const response = await fetch(`${frameUrl}&after=${frameSeq}&wait=2`, {
                    credentials: "same-origin",
                    cache: "no-store",
                });
                if (response.status === 204 || response.status === 404) {
                    setStatus("画面暂无更新，等待登录结果…");
                } else if (response.ok) {
                    const nextSeq = response.headers.get("X-Frame-Seq") || String(frameSeq + 1);
                    const blob = await response.blob();
                    const url = URL.createObjectURL(blob);
                    const next = new Image();
                    next.onload = () => {
                        img.src = url;
                        URL.revokeObjectURL(url);
                    };
                    next.src = url;
                    frameSeq = Number(nextSeq) || frameSeq;
                    setStatus("");
                } else {
                    setStatus("画面加载失败，稍后重试…");
                }
            } catch {
                setStatus("连接中断，重试中…");
            }
            await new Promise((resolve) => setTimeout(resolve, 150));
        }
    }

    async function pollState() {
        while (!stopped) {
            try {
                const response = await fetch(stateUrl, {
                    credentials: "same-origin",
                    cache: "no-store",
                });
                if (response.ok) {
                    const state = await response.json();
                    if (state.status && state.status !== "waiting_manual") {
                        stopped = true;
                        location.reload();
                        return;
                    }
                }
            } catch {
                // 网络抖动时等下个周期。
            }
            await new Promise((resolve) => setTimeout(resolve, 2500));
        }
    }

    pollFrames();
    pollState();
})();
