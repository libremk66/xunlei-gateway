using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace XunLei.Gateway.Services;

public sealed record EffectiveFeishuConfig(
    string AppId,
    string AppSecret,
    string AllowedOpenId,
    string ApiBase,
    string Source,
    string Version)
{
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(AppId) &&
        !string.IsNullOrWhiteSpace(AppSecret) &&
        AllowedOpenId.StartsWith("ou_", StringComparison.Ordinal) &&
        IsValidApiBase(ApiBase);

    public string MaskedAppId =>
        string.IsNullOrWhiteSpace(AppId)
            ? "—"
            : AppId.Length <= 10 ? AppId : AppId[..7] + "…" + AppId[^4..];

    public static bool IsValidAppId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().StartsWith("cli_", StringComparison.Ordinal);

    public static bool IsValidOpenId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().StartsWith("ou_", StringComparison.Ordinal);

    public static bool IsValidApiBase(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
}

/// <summary>
/// 飞书配置解析：数据库优先，未保存时回退环境变量。数据库保存后立即生效。
/// </summary>
public sealed class FeishuConfig
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private readonly FeishuSettingsStore _store;
    private readonly ILogger<FeishuConfig> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private EffectiveFeishuConfig? _cache;
    private DateTimeOffset _cacheAt;

    public FeishuConfig(FeishuSettingsStore store, ILogger<FeishuConfig> logger)
    {
        _store = store;
        _logger = logger;
    }

    public string BridgeToken =>
        (Environment.GetEnvironmentVariable("FEISHU_BRIDGE_TOKEN") ?? "").Trim();

    public async Task<EffectiveFeishuConfig> ResolveAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var cached = _cache;
        if (cached is not null && now - _cacheAt < CacheTtl)
        {
            return cached;
        }

        await _gate.WaitAsync();
        try
        {
            cached = _cache;
            if (cached is not null && DateTimeOffset.UtcNow - _cacheAt < CacheTtl)
            {
                return cached;
            }

            FeishuAppConfig? stored = null;
            try
            {
                stored = await _store.GetAsync();
            }
            catch (SecretStoreException ex)
            {
                _logger.LogWarning(ex, "feishu settings unavailable; falling back to environment");
            }

            var appId = FirstNonEmpty(stored?.AppId, Env("FEISHU_APP_ID"));
            var appSecret = FirstNonEmpty(stored?.AppSecret, Env("FEISHU_APP_SECRET"));
            var openId = FirstNonEmpty(stored?.AllowedOpenId, Env("FEISHU_ALLOWED_OPEN_ID"));
            var apiBase = NormalizeApiBase(FirstNonEmpty(stored?.ApiBase, Env("FEISHU_API_BASE")));
            var source = stored is not null ? "db" : "env";
            if (string.IsNullOrWhiteSpace(appId) && string.IsNullOrWhiteSpace(appSecret) &&
                string.IsNullOrWhiteSpace(openId))
            {
                source = "none";
            }

            var result = new EffectiveFeishuConfig(
                appId, appSecret, openId, apiBase, source, ComputeVersion(appId, appSecret, openId, apiBase));
            _cache = result;
            _cacheAt = DateTimeOffset.UtcNow;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate()
    {
        _cache = null;
        _cacheAt = default;
    }

    public static string NormalizeApiBase(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0)
        {
            return "https://open.feishu.cn";
        }

        return text.TrimEnd('/');
    }

    private static string ComputeVersion(params string[] values)
    {
        var raw = string.Join("", values);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    private static string Env(string name) =>
        (Environment.GetEnvironmentVariable(name) ?? "").Trim();

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";
}
