using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using XunLei.Cloud.IServices;
using XunLei.Cloud.Models.RemoteManage;

namespace XunLei.Gateway.Services;

/// <summary>
/// 轮询所有在线 NAS runner 的任务，在任务进入完成/失败时发一条飞书汇总。
/// 首次运行只建立基线，不通知历史任务；状态存在 gateway.db，重启不会重复。
/// </summary>
public sealed class TaskNotificationMonitor : BackgroundService
{
    private static readonly string[] AllPhases =
    {
        "PHASE_TYPE_PENDING",
        "PHASE_TYPE_RUNNING",
        "PHASE_TYPE_PAUSED",
        "PHASE_TYPE_ERROR",
        "PHASE_TYPE_COMPLETE",
    };

    private static readonly string[] DownloadTypes =
    {
        "user#download-url",
        "user#download",
        "user#upload",
    };

    private readonly IRemoteManageService _remote;
    private readonly NotificationStore _store;
    private readonly FeishuService _feishu;
    private readonly ILogger<TaskNotificationMonitor> _logger;

    public TaskNotificationMonitor(
        IRemoteManageService remote,
        NotificationStore store,
        FeishuService feishu,
        ILogger<TaskNotificationMonitor> logger)
    {
        _remote = remote;
        _store = store;
        _feishu = feishu;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await CheckAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "task notification check failed");
                }

                await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 正常停机。
        }
    }

    private async Task CheckAsync()
    {
        var clients = await _remote.GetClientList();
        var running = clients
            .Where(client => string.Equals(client.Phase, "PHASE_TYPE_RUNNING", StringComparison.Ordinal))
            .ToList();
        if (running.Count == 0)
        {
            return;
        }

        var states = new List<TaskNotifyState>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var allOk = true;

        foreach (var client in running)
        {
            try
            {
                var result = await _remote.GetClientTaskList(client.Target, AllFilter());
                foreach (var task in (result["tasks"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    var id = (string?)task["id"] ?? "";
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    var phase = (string?)task["phase"] ?? "";
                    var name = CleanName((string?)task["name"]);
                    states.Add(new TaskNotifyState(id, phase, name));
                    names[id] = $"{name}（{client.ClientName}）";
                }
            }
            catch (Exception ex)
            {
                allOk = false;
                _logger.LogWarning(ex, "task notification scan failed: client={Client}", client.ClientName);
            }
        }

        if (states.Count == 0)
        {
            return;
        }

        var existing = await _store.GetTaskPhasesAsync();
        var baselineDone = await _store.IsTaskBaselineDoneAsync();
        if (!baselineDone)
        {
            if (!allOk)
            {
                return;
            }

            await _store.UpsertTaskStatesAsync(states);
            await _store.MarkTaskBaselineDoneAsync();
            _logger.LogInformation("task notification baseline initialized: {Count} tasks", states.Count);
            return;
        }

        var completed = new List<string>();
        var failed = new List<string>();
        foreach (var state in states)
        {
            var terminal = state.Phase is "PHASE_TYPE_COMPLETE" or "PHASE_TYPE_ERROR";
            var previous = existing.TryGetValue(state.TaskId, out var phase) ? phase : null;
            if (!terminal)
            {
                continue;
            }

            if (previous is null || !string.Equals(previous, state.Phase, StringComparison.Ordinal))
            {
                var label = names.TryGetValue(state.TaskId, out var value) ? value : state.Name;
                if (state.Phase == "PHASE_TYPE_ERROR")
                {
                    failed.Add(label);
                }
                else
                {
                    completed.Add(label);
                }
            }
        }

        var enabled = await _store.GetFlagAsync("task_notify_enabled", true);
        if (enabled && await _feishu.IsConfiguredAsync() && (completed.Count > 0 || failed.Count > 0))
        {
            var entries = completed.Select(name => $"✅ 完成：{name}")
                .Concat(failed.Select(name => $"❌ 失败：{name}"))
                .ToList();
            var lines = new List<string> { "迅雷任务通知" };
            lines.AddRange(entries.Take(10));
            if (entries.Count > 10)
            {
                lines.Add($"……另有 {entries.Count - 10} 个任务");
            }

            try
            {
                await _feishu.SendTextAsync(string.Join("\n", lines), "task notifications");
            }
            catch (Exception ex)
            {
                // 发送失败时不写新状态，下一轮重试。
                _logger.LogWarning(ex, "task notification send failed");
                return;
            }
        }

        await _store.UpsertTaskStatesAsync(states);
        if (completed.Count + failed.Count > 0)
        {
            _logger.LogInformation(
                "task notifications: completed={Completed}, failed={Failed}",
                completed.Count,
                failed.Count);
        }
    }

    private static FilterTask AllFilter() => new()
    {
        DownloadPhase = AllPhases.ToList(),
        DownloadType = DownloadTypes.ToList(),
    };

    private static string CleanName(string? name)
    {
        var value = (name ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (value.Length == 0)
        {
            return "未命名任务";
        }

        return value.Length > 80 ? value[..80] + "…" : value;
    }
}
