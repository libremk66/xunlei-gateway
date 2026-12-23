using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using XunLei.Gateway.Services;

namespace XunLei.Gateway.Pages;

public sealed class SettingsModel : PageModel
{
    private readonly AdminStore _admins;
    private readonly FeishuSettingsStore _feishuSettings;
    private readonly FeishuConfig _feishuConfig;
    private readonly XunleiRuntimeConfig _xunleiConfig;
    private readonly NotificationStore _notifications;
    private readonly XunleiSecretStore _secrets;

    public SettingsModel(
        AdminStore admins,
        FeishuSettingsStore feishuSettings,
        FeishuConfig feishuConfig,
        XunleiRuntimeConfig xunleiConfig,
        NotificationStore notifications,
        XunleiSecretStore secrets)
    {
        _admins = admins;
        _feishuSettings = feishuSettings;
        _feishuConfig = feishuConfig;
        _xunleiConfig = xunleiConfig;
        _notifications = notifications;
        _secrets = secrets;
    }

    [BindProperty]
    public string? CurrentPassword { get; set; }

    [BindProperty]
    public string? NewPassword { get; set; }

    [BindProperty]
    public string? ConfirmPassword { get; set; }

    [BindProperty]
    public bool TaskNotifyEnabled { get; set; } = true;

    [BindProperty]
    public bool HealthNotifyEnabled { get; set; } = true;

    [BindProperty]
    public string? FeishuAppId { get; set; }

    [BindProperty]
    public string? FeishuAppSecret { get; set; }

    [BindProperty]
    public string? FeishuAllowedOpenId { get; set; }

    [BindProperty]
    public string? FeishuApiBase { get; set; }

    [BindProperty]
    public bool FeishuClear { get; set; }

    [BindProperty]
    public string? XunleiAlgorithms { get; set; }

    public string XunleiAlgorithmsSource { get; private set; } = "none";
    public string? XunleiError { get; private set; }
    public string? FeishuError { get; private set; }

    public string AuthMode { get; private set; } = "";
    public string? TokenExpiresAt { get; private set; }
    public bool ApiKeyEnabled { get; private set; }
    public string ClientVersion { get; private set; } = "";
    public string DatabasePath { get; private set; } = "";
    public bool FeishuSecretSet { get; private set; }
    public string FeishuSource { get; private set; } = "none";
    public DateTimeOffset? FeishuUpdatedAt { get; private set; }
    public bool FeishuBridgeConfigured { get; private set; }

    public string FeishuSourceLabel => FeishuSource switch
    {
        "db" => "数据库",
        "env" => "环境变量",
        _ => "未配置",
    };

    public async Task OnGetAsync()
    {
        AuthMode = IndexModel.ReadAuthMode();
        TokenExpiresAt = await ReadTokenExpiryAsync();
        ApiKeyEnabled = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GATEWAY_API_KEY"));
        ClientVersion = Environment.GetEnvironmentVariable("XUNLEI_CLIENT_VERSION") ?? "2.9.0";
        DatabasePath = _admins.DatabasePath;

        var effective = await _feishuConfig.ResolveAsync();
        FeishuAppId = effective.AppId;
        FeishuAppSecret = "";
        FeishuAllowedOpenId = effective.AllowedOpenId;
        FeishuApiBase = effective.ApiBase;
        FeishuSecretSet = !string.IsNullOrWhiteSpace(effective.AppSecret);
        FeishuSource = effective.Source;
        FeishuUpdatedAt = await _feishuSettings.GetUpdatedAtAsync();
        FeishuBridgeConfigured = !string.IsNullOrWhiteSpace(_feishuConfig.BridgeToken);

        XunleiAlgorithms = await _xunleiConfig.GetAlgorithmsAsync();
        XunleiAlgorithmsSource = await _xunleiConfig.GetAlgorithmsSourceAsync();

        TaskNotifyEnabled = await _notifications.GetFlagAsync("task_notify_enabled", true);
        HealthNotifyEnabled = await _notifications.GetFlagAsync("health_notify_enabled", true);
    }

    private async Task<string?> ReadTokenExpiryAsync()
    {
        try
        {
            var token = await _secrets.GetTokenAsync();
            if (!string.IsNullOrWhiteSpace(token?.ExpiresAt))
            {
                return token.ExpiresAt;
            }
        }
        catch (SecretStoreException)
        {
            // 主密钥未配置/损坏时回退 env。
        }

        return Environment.GetEnvironmentVariable("XUNLEI_TOKEN_EXPIRES_AT");
    }

    public async Task<IActionResult> OnPostChangePasswordAsync()
    {
        await OnGetAsync();

        if (string.IsNullOrEmpty(CurrentPassword) || string.IsNullOrEmpty(NewPassword))
        {
            ModelState.AddModelError(string.Empty, "请填写当前密码和新密码。");
        }
        else if (NewPassword!.Length < 8)
        {
            ModelState.AddModelError(string.Empty, "新密码至少 8 位。");
        }
        else if (!string.Equals(NewPassword, ConfirmPassword, StringComparison.Ordinal))
        {
            ModelState.AddModelError(string.Empty, "两次输入的新密码不一致。");
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var username = User.Identity?.Name ?? "";
        if (!await _admins.ChangePasswordAsync(username, CurrentPassword!, NewPassword!))
        {
            ModelState.AddModelError(string.Empty, "当前密码不正确，或密码更新失败。");
            return Page();
        }

        TempData["Message"] = "管理员密码已更新。";
        return RedirectToPage("/Settings");
    }

    public async Task<IActionResult> OnPostNotificationsAsync()
    {
        await _notifications.SetFlagAsync("task_notify_enabled", TaskNotifyEnabled);
        await _notifications.SetFlagAsync("health_notify_enabled", HealthNotifyEnabled);
        TempData["Message"] = "通知设置已保存。";
        return RedirectToPage("/Settings");
    }

    public async Task<IActionResult> OnPostXunleiAsync()
    {
        var text = (XunleiAlgorithms ?? "").Trim();
        if (text.Length > 0 && !XunleiRuntimeConfig.IsValidAlgorithms(text))
        {
            await OnGetAsync();
            XunleiAlgorithms = text;
            XunleiError = "盐链必须是包含 salt 的 JSON 数组，例如 [{\"salt\":\"...\"}]。";
            return Page();
        }

        try
        {
            await _xunleiConfig.SaveAlgorithmsAsync(text);
            TempData["Message"] = text.Length == 0
                ? "已清除数据库盐链，改回环境变量（如已设置）。"
                : "迅雷签名盐链已保存；下一次 API 请求立即生效。";
            return RedirectToPage();
        }
        catch (Exception ex)
        {
            await OnGetAsync();
            XunleiAlgorithms = text;
            XunleiError = ex.Message;
            return Page();
        }
    }

    public async Task<IActionResult> OnPostFeishuAsync()
    {
        try
        {
            if (FeishuClear)
            {
                await _feishuSettings.ClearAsync();
                _feishuConfig.Invalidate();
                TempData["Message"] = "飞书数据库配置已清除，已改回使用部署环境变量。";
                return RedirectToPage();
            }

            var existing = await _feishuSettings.GetAsync();
            var effective = await _feishuConfig.ResolveAsync();
            var appId = (FeishuAppId ?? "").Trim();
            var openId = (FeishuAllowedOpenId ?? "").Trim();
            var apiBase = FeishuConfig.NormalizeApiBase(FeishuApiBase);
            var secret = string.IsNullOrWhiteSpace(FeishuAppSecret)
                ? (existing?.AppSecret ?? effective.AppSecret)
                : FeishuAppSecret!.Trim();

            var errors = new List<string>();
            if (!EffectiveFeishuConfig.IsValidAppId(appId))
            {
                errors.Add("App ID 应以 cli_ 开头。");
            }

            if (!EffectiveFeishuConfig.IsValidOpenId(openId))
            {
                errors.Add("Allowed Open ID 应以 ou_ 开头。");
            }

            if (!EffectiveFeishuConfig.IsValidApiBase(apiBase))
            {
                errors.Add("API Base 必须是 http:// 或 https:// 地址。");
            }

            if (string.IsNullOrWhiteSpace(secret))
            {
                errors.Add("请填写 App Secret。");
            }

            if (errors.Count > 0)
            {
                await OnGetAsync();
                FeishuAppId = appId;
                FeishuAllowedOpenId = openId;
                FeishuApiBase = apiBase;
                FeishuAppSecret = "";
                FeishuError = string.Join("；", errors);
                return Page();
            }

            await _feishuSettings.SaveAsync(new FeishuAppConfig(appId, secret, openId, apiBase));
            _feishuConfig.Invalidate();
            TempData["Message"] = "飞书设置已保存；网关立即生效，飞书 sidecar 约 10–30 秒内自动重连。";
            return RedirectToPage();
        }
        catch (SecretStoreException ex)
        {
            await OnGetAsync();
            FeishuError = ex.Message;
            return Page();
        }
    }
}
