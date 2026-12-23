using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace XunLei.Gateway.Services;

/// <summary>
/// 发飞书私聊提示。只使用 tenant_access_token，不记录 app_secret/token。
/// 配置支持设置页保存到数据库，未保存时回退环境变量。
/// </summary>
public sealed class FeishuService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly FeishuConfig _config;
    private readonly ILogger<FeishuService> _logger;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string _tenantToken = "";
    private string _tenantCacheKey = "";
    private DateTimeOffset _tenantExpiresAt = DateTimeOffset.MinValue;

    public FeishuService(
        IHttpClientFactory httpClientFactory,
        FeishuConfig config,
        ILogger<FeishuService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _logger = logger;
    }

    public async Task<bool> IsConfiguredAsync()
    {
        var config = await _config.ResolveAsync();
        return config.IsConfigured;
    }

    public Task SendSmsPromptAsync(string sessionId)
    {
        var text = $"迅雷登录需要短信验证码。会话 XL-{sessionId}。请在 5 分钟内回复：XL-{sessionId} 你的短信码";
        return SendTextAsync(text, "sms prompt " + sessionId);
    }

    /// <summary>发送纯文本私聊；不记录正文。</summary>
    public async Task SendTextAsync(string text, string? logContext = null)
    {
        var config = await _config.ResolveAsync();
        if (!config.IsConfigured || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var tenantToken = await GetTenantTokenAsync(config);
        using var client = CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            config.ApiBase + "/open-apis/im/v1/messages?receive_id_type=open_id");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tenantToken);
        request.Content = JsonContent.Create(new
        {
            receive_id = config.AllowedOpenId,
            msg_type = "text",
            content = JsonSerializer.Serialize(new { text }),
        });

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "feishu message failed: HTTP {Status} {Body}",
                (int)response.StatusCode,
                body.Length > 300 ? body[..300] : body);
            throw new InvalidOperationException("飞书消息发送失败。");
        }

        // 飞书 Open API 常见错误仍返回 HTTP 200，需要看 body.code。
        try
        {
            using var doc = JsonDocument.Parse(body);
            var code = doc.RootElement.TryGetProperty("code", out var codeValue) &&
                       codeValue.TryGetInt32(out var codeNumber)
                ? codeNumber
                : -1;
            if (code != 0)
            {
                var message = doc.RootElement.TryGetProperty("msg", out var msgValue)
                    ? msgValue.GetString() ?? ""
                    : "";
                if (message.Length > 200)
                {
                    message = message[..200];
                }

                _logger.LogWarning("feishu message rejected: code={Code} msg={Message}", code, message);
                throw new InvalidOperationException("飞书消息发送失败。");
            }
        }
        catch (JsonException)
        {
            _logger.LogWarning("feishu message response is not json");
            throw new InvalidOperationException("飞书消息发送失败。");
        }

        _logger.LogInformation("feishu message sent: {Context}", logContext ?? "notification");
    }

    private async Task<string> GetTenantTokenAsync(EffectiveFeishuConfig config)
    {
        if (!string.IsNullOrEmpty(_tenantToken) &&
            _tenantCacheKey == config.Version &&
            _tenantExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            return _tenantToken;
        }

        await _tokenGate.WaitAsync();
        try
        {
            if (!string.IsNullOrEmpty(_tenantToken) &&
                _tenantCacheKey == config.Version &&
                _tenantExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
            {
                return _tenantToken;
            }

            using var client = CreateClient();
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                config.ApiBase + "/open-apis/auth/v3/tenant_access_token/internal");
            request.Content = JsonContent.Create(new
            {
                app_id = config.AppId,
                app_secret = config.AppSecret,
            });

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"飞书 tenant token 请求失败（HTTP {(int)response.StatusCode}）。");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var token = root.TryGetProperty("tenant_access_token", out var value)
                ? value.GetString() ?? ""
                : "";
            var expire = root.TryGetProperty("expire", out var exp) && exp.TryGetInt32(out var seconds)
                ? seconds
                : 7200;

            if (string.IsNullOrEmpty(token))
            {
                throw new InvalidOperationException("飞书 tenant token 响应缺少 tenant_access_token。");
            }

            _tenantToken = token;
            _tenantCacheKey = config.Version;
            _tenantExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expire - 60));
            return _tenantToken;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private HttpClient CreateClient()
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(20);
        return client;
    }
}
