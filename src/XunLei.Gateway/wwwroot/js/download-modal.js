(() => {
    const dialog = document.getElementById("download-dialog");
    if (!dialog) {
        return;
    }

    const body = dialog.querySelector("[data-download-body]");
    if (!body) {
        return;
    }

    const withPartial = (url) => url + (url.includes("?") ? "&" : "?") + "partial=1";

    async function openFor(url) {
        if (!dialog.open) {
            dialog.showModal();
        }
        body.innerHTML = '<p class="muted">加载中…</p>';

        try {
            const response = await fetch(withPartial(url), {
                credentials: "same-origin",
                headers: { "X-Requested-With": "fetch" },
            });
            if (!response.ok) {
                throw new Error("HTTP " + response.status);
            }

            body.innerHTML = await response.text();
            body.scrollTop = 0;
        } catch {
            body.innerHTML = '<div class="alert alert-error">加载加任务表单失败，请刷新页面重试。</div>';
        }
    }

    document.addEventListener("click", (event) => {
        const trigger = event.target.closest("[data-add-task]");
        if (trigger) {
            event.preventDefault();
            openFor(trigger.getAttribute("href") || trigger.href);
            return;
        }

        if (event.target.closest("[data-download-close]") && dialog.open) {
            dialog.close();
        }
    });

    // 点击遮罩关闭；表单本身不触发。
    dialog.addEventListener("click", (event) => {
        if (event.target === dialog) {
            dialog.close();
        }
    });

    dialog.addEventListener("submit", async (event) => {
        const form = event.target;
        if (!(form instanceof HTMLFormElement)) {
            return;
        }

        event.preventDefault();
        const action = form.getAttribute("action") || window.location.pathname;

        try {
            const response = await fetch(withPartial(action), {
                method: "POST",
                body: new FormData(form),
                credentials: "same-origin",
                headers: { "X-Requested-With": "fetch" },
            });

            const contentType = response.headers.get("content-type") || "";
            if (contentType.includes("application/json")) {
                const data = await response.json();
                if (data && data.redirect) {
                    window.location.href = data.redirect;
                    return;
                }
            }

            const html = await response.text();
            if (html.trimStart().startsWith("<!DOCTYPE")) {
                window.location.href = action;
                return;
            }

            body.innerHTML = html;
            body.scrollTop = 0;
        } catch {
            body.insertAdjacentHTML(
                "afterbegin",
                '<div class="alert alert-error">提交失败，请重试。</div>');
        }
    });
})();
