using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace XunLei.Gateway.Services;

/// <summary>
/// 用登录时捕获的 refresh_token 调迅雷 /v1/auth/token 续期。
/// 只记录状态/过期时间，不记录 access_token/refresh_token。
/// </summary>
public sealed class TokenRefreshService
{
    // 网页 OAuth/Auth 接口在 xluser-ssl；drive API 才是 api-pan。
    private const string DefaultAuthApi = "https://xluser-ssl.xunlei.com";
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly XunleiSecretStore _secrets;
    private readonly ILogger<TokenRefreshService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _apiBase;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly string _clientVersion;

    public TokenRefreshService(
        IHttpClientFactory httpClientFactory,
        XunleiSecretStore secrets,
        ILogger<TokenRefreshService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _secrets = secrets;
        _logger = logger;
        _apiBase = (Environment.GetEnvironmentVariable("XUNLEI_ACCOUNT_DOMAIN") ?? DefaultAuthApi)
            .TrimEnd('/');
        _clientId = (Environment.GetEnvironmentVariable("XUNLEI_CLIENT_ID") ?? "").Trim();
        _clientSecret = (Environment.GetEnvironmentVariable("XUNLEI_WEB_CLIENT_SECRET") ?? "").Trim();
        _clientVersion = (Environment.GetEnvironmentVariable("XUNLEI_CLIENT_VERSION") ?? "2.9.0").Trim();
    }

    public async Task<bool> TryRefreshAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var record = await _secrets.GetTokenAsync();
            if (record is null || string.IsNullOrWhiteSpace(record.AccessToken) ||
                string.IsNullOrWhiteSpace(record.RefreshToken))
            {
                return false;
            }

            var payload = new Dictionary<string, object>
            {
                ["client_id"] = _clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = record.RefreshToken,
            };
            if (!string.IsNullOrWhiteSpace(_clientSecret))
            {
                payload["client_secret"] = _clientSecret;
            }

            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(20);
            using var request = new HttpRequestMessage(HttpMethod.Post, _apiBase + "/v1/auth/token");
            request.Headers.Add("x-client-id", _clientId);
            request.Headers.Add("x-sdk-version", "3.4.20");
            request.Headers.Add("x-protocol-version", "301");
            request.Headers.Add("x-action", "401");
            request.Headers.Add("x-client-version", _clientVersion);
            if (!string.IsNullOrWhiteSpace(record.DeviceId))
            {
                request.Headers.Add("x-device-id", record.DeviceId);
            }

            request.Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json");

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                // 不记录响应正文，避免上游错误回显 token。
                _logger.LogWarning("token refresh failed: HTTP {Status}", (int)response.StatusCode);
                return false;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                root = data;
            }

            var code = root.TryGetProperty("code", out var codeValue) &&
                       codeValue.TryGetInt32(out var codeNumber)
                ? codeNumber
                : 0;
            if (code != 0)
            {
                var message = root.TryGetProperty("msg", out var msgValue)
                    ? msgValue.GetString() ?? ""
                    : "";
                _logger.LogWarning("token refresh rejected: code={Code} msg={Message}", code, message);
                return false;
            }

            var accessToken = root.TryGetProperty("access_token", out var access)
                ? access.GetString() ?? ""
                : "";
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                _logger.LogWarning("token refresh returned no access_token");
                return false;
            }

            var refreshToken = root.TryGetProperty("refresh_token", out var refresh)
                ? refresh.GetString() ?? ""
                : "";
            if (string.IsNullOrWhiteSpace(refreshToken))
            {
                refreshToken = record.RefreshToken;
            }

            var expiresAt = ReadExpiry(root) ?? record.ExpiresAt;
            await _secrets.SaveTokenAsync(new XunleiTokenRecord(
                accessToken,
                record.DeviceId,
                expiresAt,
                refreshToken));

            _logger.LogInformation("token refreshed: expires_at={ExpiresAt}", expiresAt);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "token refresh failed");
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string? ReadExpiry(JsonElement root)
    {
        if (root.TryGetProperty("expires_at", out var expiresAt))
        {
            return expiresAt.ValueKind switch
            {
                JsonValueKind.String => expiresAt.GetString(),
                JsonValueKind.Number when expiresAt.TryGetInt64(out var unix) =>
                    DateTimeOffset.FromUnixTimeSeconds(unix).ToString("O"),
                _ => null,
            };
        }

        if (root.TryGetProperty("expires_in", out var expiresIn) &&
            expiresIn.TryGetInt64(out var seconds) && seconds > 0)
        {
            return DateTimeOffset.UtcNow.AddSeconds(seconds).ToString("O");
        }

        return null;
    }
}
