using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace XunLei.Gateway.Services;

public sealed record LoginStatus(
    string SessionId,
    string Status,
    string? Error,
    string? ExpiresAt,
    bool HasToken);

public sealed record LoginOutcome(
    string SessionId,
    string Status,
    string? Error,
    DateTimeOffset At);

public sealed class LoginUnavailableException : Exception
{
    public LoginUnavailableException(string message) : base(message)
    {
    }
}

/// <summary>
/// 调用本地 Playwright 登录 worker，轮询状态，成功后将 token 写入加密存储。
/// </summary>
public sealed class LoginService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly XunleiSecretStore _secrets;
    private readonly FeishuService _feishu;
    private readonly XunleiRuntimeConfig _runtimeConfig;
    private readonly ILogger<LoginService> _logger;
    private readonly string _workerUrl;
    private readonly string _workerToken;
    private readonly ConcurrentDictionary<string, byte> _saved = new();
    private readonly ConcurrentDictionary<string, byte> _feishuNotified = new();
    private readonly ConcurrentDictionary<string, byte> _monitors = new();
    private readonly object _outcomeLock = new();
    private string _activeSmsSessionId = "";
    private LoginOutcome? _lastOutcome;

    public LoginService(
        IHttpClientFactory httpClientFactory,
        XunleiSecretStore secrets,
        FeishuService feishu,
        XunleiRuntimeConfig runtimeConfig,
        ILogger<LoginService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _secrets = secrets;
        _feishu = feishu;
        _runtimeConfig = runtimeConfig;
        _logger = logger;
        _workerUrl = (Environment.GetEnvironmentVariable("WORKER_URL") ?? "http://127.0.0.1:18082").TrimEnd('/');
        _workerToken = Environment.GetEnvironmentVariable("WORKER_TOKEN")?.Trim() ?? "";
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_workerToken) &&
        !string.IsNullOrWhiteSpace(_workerUrl) &&
        _secrets.IsConfigured;

    public async Task<string> StartAsync(bool interactive)
    {
        EnsureConfigured();
        _logger.LogInformation("login start requested: interactive={Interactive}", interactive);

        XunleiCredentials? credentials = null;
        if (!interactive)
        {
            try
            {
                credentials = await _secrets.GetCredentialsAsync();
            }
            catch (SecretStoreException ex)
            {
                throw new LoginUnavailableException(ex.Message);
            }

            if (credentials is null || string.IsNullOrWhiteSpace(credentials.Username))
            {
                throw new LoginUnavailableException("请先保存迅雷账号密码。");
            }
        }

        using var client = CreateClient(TimeSpan.FromSeconds(120));
        using var request = new HttpRequestMessage(HttpMethod.Post, _workerUrl + "/sessions");
        request.Headers.Add("X-Worker-Token", _workerToken);
        request.Content = JsonBody(new
        {
            username = credentials?.Username ?? "",
            password = credentials?.Password ?? "",
            interactive,
        });

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new LoginUnavailableException(WorkerError(response, body));
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var sessionId = doc.RootElement.GetProperty("session_id").GetString() ?? "";
            if (string.IsNullOrEmpty(sessionId))
            {
                throw new LoginUnavailableException("登录 worker 没有返回 session_id。");
            }

            _logger.LogInformation("login session started: {SessionId}", sessionId);
            if (_monitors.TryAdd(sessionId, 0))
            {
                _ = MonitorAsync(sessionId);
            }

            return sessionId;
        }
        catch (JsonException)
        {
            throw new LoginUnavailableException("登录 worker 返回内容无法解析。");
        }
    }

    public async Task<LoginStatus> RefreshAsync(string sessionId)
    {
        EnsureConfigured();
        using var client = CreateClient(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            _workerUrl + "/sessions/" + Uri.EscapeDataString(sessionId));
        request.Headers.Add("X-Worker-Token", _workerToken);

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            const string notFound = "登录会话不存在或已过期。";
            RecordOutcome(sessionId, "failed", notFound);
            return new LoginStatus(sessionId, "failed", notFound, null, false);
        }

        if (!response.IsSuccessStatusCode)
        {
            var workerError = WorkerError(response, body);
            RecordOutcome(sessionId, "failed", workerError);
            return new LoginStatus(sessionId, "failed", workerError, null, false);
        }

        var (status, error, token, refreshToken, deviceId, expiresAt) = Parse(body);

        if (status == "sms_requested")
        {
            Volatile.Write(ref _activeSmsSessionId, sessionId);

            if (await _feishu.IsConfiguredAsync() && _feishuNotified.TryAdd(sessionId, 0))
            {
                // 飞书接口慢时不阻塞 WebUI 轮询；提示失败仍可在 WebUI 输码。
                _ = SendFeishuPromptAsync(sessionId);
            }
        }
        else if (IsTerminal(status) &&
                 string.Equals(Volatile.Read(ref _activeSmsSessionId), sessionId, StringComparison.Ordinal))
        {
            Volatile.Write(ref _activeSmsSessionId, "");
        }

        var saved = false;

        if (status == "success" && !string.IsNullOrWhiteSpace(token))
        {
            if (_saved.TryAdd(sessionId, 0))
            {
                try
                {
                    await _secrets.SaveTokenAsync(new XunleiTokenRecord(token, deviceId, expiresAt, refreshToken));
                    _runtimeConfig.Invalidate();
                    saved = true;
                    _logger.LogInformation("login token saved: {SessionId}", sessionId);
                }
                catch (SecretStoreException ex)
                {
                    _saved.TryRemove(sessionId, out _);
                    RecordOutcome(sessionId, "failed", ex.Message);
                    return new LoginStatus(sessionId, "failed", ex.Message, null, false);
                }
            }
            else
            {
                saved = true;
            }
        }

        var loginStatus = new LoginStatus(sessionId, status, error, expiresAt, saved);
        RecordOutcome(sessionId, status, error);
        return loginStatus;
    }

    private async Task SendFeishuPromptAsync(string sessionId)
    {
        try
        {
            await _feishu.SendSmsPromptAsync(sessionId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "feishu sms prompt failed: {SessionId}", sessionId);
        }
    }

    /// <summary>当前等待短信码的会话；只有单个账号/单个 worker，最多一个。</summary>
    public string GetActiveSmsSessionId() => Volatile.Read(ref _activeSmsSessionId);

    public LoginOutcome? GetLastLoginOutcome()
    {
        lock (_outcomeLock)
        {
            return _lastOutcome;
        }
    }

    private void RecordOutcome(string sessionId, string status, string? error)
    {
        if (!IsTerminal(status))
        {
            return;
        }

        lock (_outcomeLock)
        {
            if (_lastOutcome is not null &&
                string.Equals(_lastOutcome.SessionId, sessionId, StringComparison.Ordinal) &&
                string.Equals(_lastOutcome.Status, status, StringComparison.Ordinal))
            {
                return;
            }

            _lastOutcome = new LoginOutcome(sessionId, status, error, DateTimeOffset.UtcNow);
        }
    }

    private static bool IsTerminal(string status) =>
        status is "success" or "failed" or "expired" or "cancelled" or "manual_required";

    /// <summary>
    /// 后台轮询登录会话：WebUI 页面不打开时也能及时发飞书提示、保存 token。
    /// </summary>
    private async Task MonitorAsync(string sessionId)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(11);
        try
        {
            while (DateTimeOffset.UtcNow < deadline)
            {
                try
                {
                    var status = await RefreshAsync(sessionId);
                    if (IsTerminal(status.Status))
                    {
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "login monitor failed: {SessionId}", sessionId);
                }

                await Task.Delay(2000);
            }
        }
        finally
        {
            _monitors.TryRemove(sessionId, out _);
        }
    }

    public async Task<LoginStatus> WaitForCompletionAsync(string sessionId, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        LoginStatus status;
        do
        {
            status = await RefreshAsync(sessionId);
            if (status.Status is "success" or "failed" or "expired" or "cancelled" or "manual_required")
            {
                return status;
            }

            await Task.Delay(500);
        }
        while (DateTimeOffset.UtcNow < deadline);

        return status;
    }

    public async Task<LoginStatus> SubmitSmsAsync(string sessionId, string code)
    {
        EnsureConfigured();
        using var client = CreateClient(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            _workerUrl + "/sessions/" + Uri.EscapeDataString(sessionId) + "/sms");
        request.Headers.Add("X-Worker-Token", _workerToken);
        request.Content = JsonBody(new { code });

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new LoginUnavailableException(WorkerError(response, body));
        }

        var (status, error, _, _, _, expiresAt) = Parse(body);
        return new LoginStatus(sessionId, status, error, expiresAt, false);
    }

    /// <summary>页面内浏览器的当前画面（JPEG）。after 表示客户端已持有的帧序号；wait 为长轮询秒数。</summary>
    public async Task<(byte[]? Data, string Seq, string? Error)> GetFrameAsync(
        string sessionId, int after, double wait)
    {
        EnsureConfigured();
        using var client = CreateClient(TimeSpan.FromSeconds(Math.Max(5, wait + 5)));
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            _workerUrl + "/sessions/" + Uri.EscapeDataString(sessionId) +
            $"/frame?after={after}&wait={wait.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        request.Headers.Add("X-Worker-Token", _workerToken);

        using var response = await client.SendAsync(request);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return (null, "", "no_frame");
        }

        if (!response.IsSuccessStatusCode)
        {
            return (null, "", WorkerError(response, await response.Content.ReadAsStringAsync()));
        }

        var data = await response.Content.ReadAsByteArrayAsync();
        var seq = response.Headers.TryGetValues("X-Frame-Seq", out var values)
            ? values.FirstOrDefault() ?? "0"
            : "0";
        return (data, seq, null);
    }

    /// <summary>把页面内浏览器的输入（click/drag/wheel/text/key）转发给登录 worker。</summary>
    public async Task SendInputAsync(string sessionId, object payload)
    {
        EnsureConfigured();
        using var client = CreateClient(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            _workerUrl + "/sessions/" + Uri.EscapeDataString(sessionId) + "/input");
        request.Headers.Add("X-Worker-Token", _workerToken);
        request.Content = JsonBody(payload);

        using var response = await client.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            throw new LoginUnavailableException(
                WorkerError(response, await response.Content.ReadAsStringAsync()));
        }
    }

    public async Task CancelAsync(string sessionId)
    {
        if (!IsConfigured)
        {
            return;
        }

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(10));
            using var request = new HttpRequestMessage(
                HttpMethod.Delete,
                _workerUrl + "/sessions/" + Uri.EscapeDataString(sessionId));
            request.Headers.Add("X-Worker-Token", _workerToken);
            using var _ = await client.SendAsync(request);
        }
        catch
        {
            // 取消失败不影响主流程；worker 会在超时后清理。
        }
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured)
        {
            throw new LoginUnavailableException(
                "项目内登录未配置：需要 CREDENTIAL_MASTER_KEY、WORKER_URL、WORKER_TOKEN，并启动登录 worker。");
        }
    }

    private static StringContent JsonBody(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private HttpClient CreateClient(TimeSpan timeout)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = timeout;
        return client;
    }

    private static (
        string Status,
        string? Error,
        string Token,
        string RefreshToken,
        string DeviceId,
        string? ExpiresAt) Parse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return (
                root.TryGetProperty("status", out var status) ? status.GetString() ?? "" : "",
                root.TryGetProperty("error", out var error) ? error.GetString() : null,
                root.TryGetProperty("token", out var token) ? token.GetString() ?? "" : "",
                root.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() ?? "" : "",
                root.TryGetProperty("device_id", out var device) ? device.GetString() ?? "" : "",
                root.TryGetProperty("expires_at", out var expires) ? expires.GetString() : null);
        }
        catch (JsonException)
        {
            return ("failed", "登录 worker 返回内容无法解析。", "", "", "", null);
        }
    }

    private static string WorkerError(HttpResponseMessage response, string body)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            return "登录 worker 认证失败；检查 WORKER_TOKEN。";
        }

        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            return "已有登录会话在运行；先取消或等待完成。";
        }

        // 不把 worker body 原样吐给页面，避免意外信息。
        return $"登录 worker 请求失败（HTTP {(int)response.StatusCode}）。";
    }
}
