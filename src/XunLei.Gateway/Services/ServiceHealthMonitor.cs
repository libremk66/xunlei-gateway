using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace XunLei.Gateway.Services;

/// <summary>
/// 检查登录 worker 和飞书 sidecar 的本地健康端点；状态变化时发一次飞书提醒。
/// 网关自身宕机需要外部 watchdog/Docker restart policy 兜底。
/// </summary>
public sealed class ServiceHealthMonitor : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly NotificationStore _store;
    private readonly FeishuService _feishu;
    private readonly ILogger<ServiceHealthMonitor> _logger;
    private readonly string _workerHealthUrl;
    private readonly string _feishuHealthUrl;
    private bool? _workerHealthy;
    private bool? _feishuHealthy;

    public ServiceHealthMonitor(
        IHttpClientFactory httpClientFactory,
        NotificationStore store,
        FeishuService feishu,
        ILogger<ServiceHealthMonitor> logger)
    {
        _httpClientFactory = httpClientFactory;
        _store = store;
        _feishu = feishu;
        _logger = logger;
        var workerUrl = (Environment.GetEnvironmentVariable("WORKER_URL") ?? "http://127.0.0.1:18082")
            .TrimEnd('/');
        _workerHealthUrl = workerUrl + "/healthz";
        var healthPort = (Environment.GetEnvironmentVariable("FEISHU_HEALTH_PORT") ?? "18084").Trim();
        _feishuHealthUrl = $"http://127.0.0.1:{healthPort}/healthz";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var enabled = await _store.GetFlagAsync("health_notify_enabled", true);
                    _workerHealthy = await UpdateStateAsync(
                        "登录 worker",
                        await IsHealthyAsync(_workerHealthUrl),
                        _workerHealthy,
                        enabled);
                    if (await _feishu.IsConfiguredAsync())
                    {
                        _feishuHealthy = await UpdateStateAsync(
                            "飞书 sidecar",
                            await IsHealthyAsync(_feishuHealthUrl),
                            _feishuHealthy,
                            enabled);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "service health check failed");
                }

                await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 正常停机。
        }
    }

    private async Task<bool> IsHealthyAsync(string url)
    {
        using var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(5);
        try
        {
            using var response = await client.GetAsync(url);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool?> UpdateStateAsync(
        string label,
        bool healthy,
        bool? previous,
        bool enabled)
    {
        if (previous == healthy)
        {
            return previous;
        }

        // 网关刚启动时只知道当前健康，不把“首次健康”误报成恢复。
        if (previous is null && healthy)
        {
            return true;
        }

        if (!enabled || !await _feishu.IsConfiguredAsync())
        {
            return healthy;
        }

        var text = healthy
            ? $"迅雷网关服务恢复：{label}。"
            : $"迅雷网关服务异常：{label}不可达。";
        try
        {
            await _feishu.SendTextAsync(text, "health " + label);
            _logger.LogInformation(
                "service health alert: {Service} healthy={Healthy}",
                label,
                healthy);
            return healthy;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "service health alert failed: {Service}", label);
            return previous;
        }
    }
}
