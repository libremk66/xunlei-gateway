using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using XunLei.Cloud;

namespace XunLei.Gateway.Services;

/// <summary>
/// 定期检查加密存储里的迅雷 token，在 7 天 / 24 小时 / 1 小时阈值
/// 通过飞书提醒重新登录；同一 token、同一阈值只发一次。
/// </summary>
public sealed class TokenExpiryMonitor : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30);
    private readonly XunleiSecretStore _secrets;
    private readonly FeishuService _feishu;
    private readonly TokenRefreshService _refresh;
    private readonly TokenAlertState _state;
    private readonly ILogger<TokenExpiryMonitor> _logger;

    public TokenExpiryMonitor(
        XunleiSecretStore secrets,
        FeishuService feishu,
        TokenRefreshService refresh,
        TokenAlertState state,
        ILogger<TokenExpiryMonitor> logger)
    {
        _secrets = secrets;
        _feishu = feishu;
        _refresh = refresh;
        _state = state;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("token expiry monitor started: interval={Interval}", CheckInterval);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await CheckAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "token expiry check failed");
                }

                await Task.Delay(CheckInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 正常停机。
        }
    }

    private async Task CheckAsync()
    {
        XunleiTokenRecord? record;
        try
        {
            record = await _secrets.GetTokenAsync();
        }
        catch (SecretStoreException ex)
        {
            _logger.LogWarning(ex, "token expiry check skipped: secret store unavailable");
            return;
        }

        if (record is null || string.IsNullOrWhiteSpace(record.AccessToken))
        {
            return;
        }

        DateTimeOffset? expiry;
        try
        {
            expiry = TokenExpiry.Resolve(record.AccessToken, record.ExpiresAt);
        }
        catch (XunleiTokenException ex)
        {
            _logger.LogWarning(ex, "token expiry check skipped: invalid expires_at");
            return;
        }

        if (expiry is null)
        {
            return;
        }

        var remainingSeconds = (expiry.Value - DateTimeOffset.UtcNow).TotalSeconds;
        var hasRefreshToken = !string.IsNullOrWhiteSpace(record.RefreshToken);

        // 有 refresh_token：剩 2 小时内先自动续期；续期成功后新 token 又是 12 小时。
        // 续期失败时不要在 7 天/24 小时阈值刷屏，等到 1 小时/过期再提醒。
        if (hasRefreshToken && remainingSeconds <= 7200)
        {
            if (await _refresh.TryRefreshAsync())
            {
                return;
            }
        }

        if (hasRefreshToken && remainingSeconds > 3600)
        {
            return;
        }

        var threshold = remainingSeconds switch
        {
            <= 0 => "expired",
            <= 3600 => "1h",
            <= 86400 => "1d",
            <= 604800 => "7d",
            _ => "",
        };

        if (threshold.Length == 0)
        {
            return;
        }

        var key = string.IsNullOrWhiteSpace(record.ExpiresAt)
            ? expiry.Value.ToString("O")
            : record.ExpiresAt;
        if (_state.HasSent(key, threshold))
        {
            return;
        }

        if (!await _feishu.IsConfiguredAsync())
        {
            return;
        }

        var description = threshold switch
        {
            "expired" => "已过期",
            "1h" => "将在 1 小时内过期",
            "1d" => "将在 24 小时内过期",
            _ => "将在 7 天内过期",
        };
        var localTime = expiry.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        var text = $"迅雷 token {description}（{localTime}）。请在 WebUI → 迅雷账号 重新登录。";

        await _feishu.SendTextAsync(text, "token expiry " + threshold);
        _state.MarkSent(key, threshold);
        _logger.LogInformation("token expiry alert sent: {Threshold}", threshold);
    }
}
