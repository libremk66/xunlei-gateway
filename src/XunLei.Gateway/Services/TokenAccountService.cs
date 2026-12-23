using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XunLei.Cloud;
using XunLei.Cloud.IServices;
using XunLei.Cloud.Models;

namespace XunLei.Gateway.Services;

/// <summary>
/// 用浏览器登录/项目内登录得到的 access_token 代替账号密码登录。
/// token 优先从加密的 XunleiSecretStore 读取，未配置时回退 .env。
/// SDK 的 RequestClient 实际只调用 GetLoginUser()，这里补齐 UserID/UserName 供 captcha 签名。
/// </summary>
public sealed class TokenAccountService : IAccountService
{
    private readonly HttpClient _httpClient;
    private readonly XunLeiOptions _options;
    private readonly ILogger<TokenAccountService> _logger;
    private readonly XunleiSecretStore _secrets;
    private readonly string _envToken;
    private readonly string _envDeviceId;
    private readonly DateTimeOffset? _envExpiresAt;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _cachedToken;
    private AccountUser? _user;

    public TokenAccountService(
        IHttpClientFactory httpClientFactory,
        IOptions<XunLeiOptions> options,
        XunleiSecretStore secrets,
        ILogger<TokenAccountService> logger)
    {
        _options = options.Value;
        _logger = logger;
        _secrets = secrets;
        _envToken = Environment.GetEnvironmentVariable("XUNLEI_ACCESS_TOKEN")?.Trim() ?? "";
        _envDeviceId = _options.DeviceID;
        _envExpiresAt = TokenExpiry.Resolve(
            _envToken,
            Environment.GetEnvironmentVariable("XUNLEI_TOKEN_EXPIRES_AT"));
        _httpClient = httpClientFactory.CreateClient();
        _httpClient.DefaultRequestHeaders.Add("user-agent", _options.UserAgent);
    }

    public async Task<string> GetUserAccessToken()
    {
        var snapshot = await ResolveTokenAsync();
        EnsureNotExpired(snapshot.ExpiresAt);
        return snapshot.Token;
    }

    public async Task<AccountUser> GetLoginUser()
    {
        var snapshot = await ResolveTokenAsync();
        EnsureNotExpired(snapshot.ExpiresAt);

        if (_user is not null && string.Equals(_cachedToken, snapshot.Token, StringComparison.Ordinal))
        {
            return _user;
        }

        await _gate.WaitAsync();
        try
        {
            snapshot = await ResolveTokenAsync();
            EnsureNotExpired(snapshot.ExpiresAt);

            if (_user is not null && string.Equals(_cachedToken, snapshot.Token, StringComparison.Ordinal))
            {
                return _user;
            }

            var user = await FetchLoginUser(snapshot.Token);
            _user = user;
            _cachedToken = snapshot.Token;
            _logger.LogInformation(
                "token 认证成功: user_id={UserId}, user_name={UserName}",
                user.UserID,
                user.UserName);
            return user;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<TokenSnapshot> ResolveTokenAsync()
    {
        try
        {
            var record = await _secrets.GetTokenAsync();
            if (record is { AccessToken.Length: > 0 })
            {
                var deviceId = string.IsNullOrWhiteSpace(record.DeviceId)
                    ? _envDeviceId
                    : record.DeviceId;
                ApplyDeviceId(deviceId);
                return new TokenSnapshot(
                    record.AccessToken,
                    TokenExpiry.Resolve(record.AccessToken, record.ExpiresAt));
            }
        }
        catch (SecretStoreException)
        {
            // 主密钥未配置/更换时回退 env；WebUI 登录页会提示 P1 不可用。
        }

        ApplyDeviceId(_envDeviceId);
        return new TokenSnapshot(_envToken, _envExpiresAt);
    }

    private void ApplyDeviceId(string deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            // RequestClient 使用同一个 XunLeiOptions 实例生成 x-device-id / captcha_sign。
            _options.DeviceID = deviceId;
        }
    }

    private async Task<AccountUser> FetchLoginUser(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new XunleiTokenException("未配置迅雷 token；请在 WebUI 登录或运行 token-configure.sh");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            _options.ApiDomain.AccountDomain + "/v1/user/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _httpClient.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            throw new XunleiTokenException(
                $"迅雷 token 校验失败（HTTP {(int)response.StatusCode}），请重新登录");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var userId = root.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "";
            var userName = root.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "";

            if (string.IsNullOrEmpty(userId))
            {
                throw new XunleiTokenException("迅雷 token 校验失败：/v1/user/me 未返回用户 ID");
            }

            return new AccountUser
            {
                UserAccessToken = token,
                UserID = userId,
                UserName = userName,
            };
        }
        catch (JsonException)
        {
            throw new XunleiTokenException("迅雷 token 校验失败：/v1/user/me 返回内容无法解析");
        }
    }

    private static void EnsureNotExpired(DateTimeOffset? expiry)
    {
        if (expiry is { } value && value <= DateTimeOffset.UtcNow.AddSeconds(30))
        {
            throw new XunleiTokenException(
                $"迅雷 token 已于 {value:yyyy-MM-dd HH:mm:ss} 过期，请重新登录");
        }
    }

    private sealed record TokenSnapshot(string Token, DateTimeOffset? ExpiresAt);
}

public sealed class XunleiTokenException : Exception
{
    public XunleiTokenException(string message) : base(message)
    {
    }
}
