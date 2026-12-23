using Microsoft.AspNetCore.Mvc.RazorPages;
using XunLei.Cloud.IServices;
using XunLei.Cloud.Models;
using XunLei.Gateway.Services;

namespace XunLei.Gateway.Pages;

public sealed class IndexModel : PageModel
{
    private readonly IAccountService _account;
    private readonly IRemoteManageService _remote;
    private readonly XunleiSecretStore _secrets;

    public IndexModel(
        IAccountService account,
        IRemoteManageService remote,
        XunleiSecretStore secrets)
    {
        _account = account;
        _remote = remote;
        _secrets = secrets;
    }

    public string AuthMode { get; private set; } = "";
    public string? TokenExpiresAt { get; private set; }
    public string? AccountName { get; private set; }
    public string? AccountError { get; private set; }
    public string? DeviceError { get; private set; }
    public int DeviceCount { get; private set; }
    public int RunningCount { get; private set; }
    public int ErrorCount { get; private set; }
    public List<RemoteClient> Devices { get; } = new();

    public async Task OnGetAsync()
    {
        AuthMode = ReadAuthMode();
        TokenExpiresAt = await ReadTokenExpiryAsync();

        try
        {
            var user = await _account.GetLoginUser();
            AccountName = user.UserName;
        }
        catch (Exception ex)
        {
            AccountError = Friendly(ex);
        }

        try
        {
            var clients = await _remote.GetClientList();
            Devices.AddRange(clients);
            DeviceCount = clients.Count;
            RunningCount = clients.Count(c => c.Phase == "PHASE_TYPE_RUNNING");
            ErrorCount = clients.Count(c => c.Phase == "PHASE_TYPE_ERROR");
        }
        catch (Exception ex)
        {
            DeviceError = Friendly(ex);
        }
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

    public static string Friendly(Exception ex) =>
        ex is XunleiTokenException ? ex.Message : "上游请求失败，请查看网关日志。";

    public static string FormatExpiry(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "未设置";
        }

        DateTimeOffset parsed;
        if (long.TryParse(value, out var unix))
        {
            parsed = DateTimeOffset.FromUnixTimeSeconds(unix);
        }
        else if (!DateTimeOffset.TryParse(value, out parsed))
        {
            return value;
        }

        var local = parsed.ToLocalTime();
        var text = local.ToString("yyyy-MM-dd HH:mm");
        return local < DateTimeOffset.Now ? text + "（已过期）" : text;
    }

    public static string FormatBytes(long size) => size switch
    {
        >= 1L << 30 => $"{size / 1073741824d:F2} GiB",
        >= 1L << 20 => $"{size / 1048576d:F1} MiB",
        >= 1024 => $"{size / 1024d:F1} KiB",
        _ => $"{size} B",
    };

    public static string ReadAuthMode()
    {
        var mode = (Environment.GetEnvironmentVariable("XUNLEI_AUTH_MODE") ?? "").Trim().ToLowerInvariant();
        if (mode is "token" or "password")
        {
            return mode;
        }

        return string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("XUNLEI_ACCESS_TOKEN"))
            ? "password"
            : "token";
    }
}
