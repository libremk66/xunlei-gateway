using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using XunLei.Cloud;
using XunLei.Cloud.Models;

namespace XunLei.Gateway.Services;

public sealed record XunleiConfigStatus(
    bool Configured,
    IReadOnlyList<string> Missing,
    string AuthMode,
    string AlgorithmsSource);

/// <summary>
/// 迅雷运行配置：签名盐链可在 WebUI 保存到 app_setting，token/device 由 WebUI 登录写入加密存储。
/// 健康检查和 /api/v1 的 configured 状态按当前有效配置动态计算。
/// </summary>
public sealed class XunleiRuntimeConfig
{
    public const string AlgorithmsKey = "xunlei_algorithms";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(2);
    private static readonly string[] PasswordRequired =
    {
        "XUNLEI_ACCOUNT_CLIENT_ID",
        "XUNLEI_LOGIN_NAME",
        "XUNLEI_LOGIN_PASSWORD",
        "XUNLEI_DEVICE_ID",
    };

    private readonly string _authMode;
    private readonly NotificationStore _store;
    private readonly XunleiSecretStore _secrets;
    private readonly XunLeiOptions _options;
    private readonly ILogger<XunleiRuntimeConfig> _logger;
    private readonly string _envAlgorithms;
    private readonly string _envToken;
    private readonly string _envDeviceId;
    private readonly string _clientId;
    private XunleiConfigStatus? _cache;
    private DateTimeOffset _cacheAt;

    public XunleiRuntimeConfig(
        string authMode,
        NotificationStore store,
        XunleiSecretStore secrets,
        IOptions<XunLeiOptions> options,
        ILogger<XunleiRuntimeConfig> logger)
    {
        _authMode = authMode;
        _store = store;
        _secrets = secrets;
        _options = options.Value;
        _logger = logger;
        _envAlgorithms = Env("XUNLEI_ALGORITHMS");
        _envToken = Env("XUNLEI_ACCESS_TOKEN");
        _envDeviceId = Env("XUNLEI_DEVICE_ID");
        _clientId = FirstNonEmpty(Env("XUNLEI_CLIENT_ID"), "Yd0uSVGrNJhCC2oE");
    }

    public async Task ApplyAtStartupAsync()
    {
        try
        {
            var algorithms = await GetAlgorithmsAsync();
            if (!string.IsNullOrWhiteSpace(algorithms))
            {
                _options.Algorithms = algorithms;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "load stored xunlei algorithms failed");
        }
    }

    public async Task<string> GetAlgorithmsAsync()
    {
        var stored = await ReadStoredAlgorithmsAsync();
        return FirstNonEmpty(stored, _envAlgorithms);
    }

    public async Task<string> GetAlgorithmsSourceAsync()
    {
        var stored = await ReadStoredAlgorithmsAsync();
        if (!string.IsNullOrWhiteSpace(stored))
        {
            return "db";
        }

        return string.IsNullOrWhiteSpace(_envAlgorithms) ? "none" : "env";
    }

    public async Task SaveAlgorithmsAsync(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0)
        {
            await _store.DeleteValueAsync(AlgorithmsKey);
        }
        else
        {
            if (!IsValidAlgorithms(text))
            {
                throw new ArgumentException("盐链必须是包含 salt 的 JSON 数组。");
            }

            await _store.SetValueAsync(AlgorithmsKey, text);
        }

        _options.Algorithms = await GetAlgorithmsAsync();
        Invalidate();
    }

    public async Task<XunleiConfigStatus> GetStatusAsync()
    {
        var now = DateTimeOffset.UtcNow;
        if (_cache is not null && now - _cacheAt < CacheTtl)
        {
            return _cache;
        }

        var missing = new List<string>();
        var algorithms = await GetAlgorithmsAsync();
        if (string.IsNullOrWhiteSpace(algorithms))
        {
            missing.Add("XUNLEI_ALGORITHMS");
        }

        if (string.IsNullOrWhiteSpace(_clientId))
        {
            missing.Add("XUNLEI_CLIENT_ID");
        }

        if (string.Equals(_authMode, "token", StringComparison.Ordinal))
        {
            XunleiTokenRecord? record = null;
            try
            {
                record = await _secrets.GetTokenAsync();
            }
            catch (SecretStoreException)
            {
                missing.Add("CREDENTIAL_MASTER_KEY");
            }

            var token = FirstNonEmpty(record?.AccessToken, _envToken);
            var deviceId = FirstNonEmpty(record?.DeviceId, _envDeviceId);
            if (string.IsNullOrWhiteSpace(token))
            {
                missing.Add("XUNLEI_ACCESS_TOKEN");
            }

            if (string.IsNullOrWhiteSpace(deviceId))
            {
                missing.Add("XUNLEI_DEVICE_ID");
            }
        }
        else
        {
            missing.AddRange(PasswordRequired.Where(name => string.IsNullOrWhiteSpace(Env(name))));
        }

        var status = new XunleiConfigStatus(
            missing.Count == 0,
            missing,
            _authMode,
            await GetAlgorithmsSourceAsync());
        _cache = status;
        _cacheAt = DateTimeOffset.UtcNow;
        return status;
    }

    public void Invalidate()
    {
        _cache = null;
        _cacheAt = default;
    }

    public static bool IsValidAlgorithms(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            var array = JArray.Parse(value);
            return array.Count > 0 &&
                   array.All(item => item is JObject obj &&
                                     !string.IsNullOrWhiteSpace(obj.Value<string>("salt")));
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> ReadStoredAlgorithmsAsync()
    {
        try
        {
            return (await _store.GetValueAsync(AlgorithmsKey) ?? "").Trim();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "read stored xunlei algorithms failed");
            return "";
        }
    }

    private static string Env(string name) =>
        (Environment.GetEnvironmentVariable(name) ?? "").Trim();

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";
}
