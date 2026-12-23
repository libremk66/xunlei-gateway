using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Newtonsoft.Json.Linq;
using XunLei.Cloud.IServices;
using XunLei.Cloud.Models;
using XunLei.Cloud.Models.RemoteManage;

namespace XunLei.Gateway.Pages;

public sealed class TasksModel : PageModel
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

    public TasksModel(IRemoteManageService remote)
    {
        _remote = remote;
    }

    [BindProperty(SupportsGet = true)]
    public string? Target { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; } = "downloading";

    public List<RemoteClient> Clients { get; } = new();
    public List<TaskRow> Tasks { get; } = new();
    public string? Error { get; private set; }

    public async Task OnGetAsync()
    {
        Status = NormalizeStatus(Status);
        try
        {
            Clients.AddRange(await _remote.GetClientList());
        }
        catch (Exception ex)
        {
            Error = IndexModel.Friendly(ex);
            return;
        }

        if (string.IsNullOrWhiteSpace(Target))
        {
            Target = Clients.FirstOrDefault(c => c.Phase == "PHASE_TYPE_RUNNING")?.Target
                     ?? Clients.FirstOrDefault()?.Target;
        }

        if (string.IsNullOrWhiteSpace(Target))
        {
            return;
        }

        try
        {
            var token = await _remote.GetClientTaskList(Target, FilterFor(Status));
            Tasks.AddRange(Parse(token));
        }
        catch (Exception ex)
        {
            Error = IndexModel.Friendly(ex);
        }
    }

    public async Task<IActionResult> OnPostActionAsync(string target, string taskId, string action, bool deleteFiles = false)
    {
        Status = NormalizeStatus(Status);
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(taskId))
        {
            TempData["Message"] = "缺少 target 或 taskId。";
            return RedirectToPage("/Tasks", new { target, status = Status });
        }

        try
        {
            var all = await _remote.GetClientTaskList(target, AllFilter());
            var task = (all["tasks"] as JArray)?
                .OfType<JObject>()
                .FirstOrDefault(item => string.Equals((string?)item["id"], taskId, StringComparison.Ordinal));

            if (task is null)
            {
                TempData["Message"] = "任务不存在，可能已刷新。";
                return RedirectToPage("/Tasks", new { target, status = Status });
            }

            var type = (string?)task["type"] ?? "";
            string successMessage;
            string? expectedPhase;

            switch ((action ?? "").ToLowerInvariant())
            {
                case "pause":
                    await _remote.ActionClientTask(target, new ActionTask
                    {
                        TaskID = taskId,
                        TaskType = type,
                        ActionStatus = "pause",
                    });
                    successMessage = "任务已暂停。";
                    expectedPhase = "PHASE_TYPE_PAUSED";
                    break;
                case "resume":
                    await _remote.ActionClientTask(target, new ActionTask
                    {
                        TaskID = taskId,
                        TaskType = type,
                        ActionStatus = "running",
                    });
                    successMessage = "任务已继续。";
                    expectedPhase = "PHASE_TYPE_RUNNING";
                    break;
                case "delete":
                    if (deleteFiles)
                    {
                        if (string.IsNullOrWhiteSpace(type))
                        {
                            TempData["Message"] = "任务类型为空，未执行删除文件。";
                            return RedirectToPage("/Tasks", new { target, status = Status });
                        }

                        await _remote.ActionClientTask(target, new ActionTask
                        {
                            TaskID = taskId,
                            TaskType = type,
                            ActionStatus = "delete",
                        });
                        successMessage = "任务和文件已删除。";
                    }
                    else
                    {
                        await _remote.RemoveClientTask(target, taskId);
                        successMessage = "任务已删除（未删除文件）。";
                    }
                    expectedPhase = null;
                    break;
                default:
                    TempData["Message"] = "不支持的任务操作。";
                    return RedirectToPage("/Tasks", new { target, status = Status });
            }

            var confirmed = await WaitForPhaseAsync(target, taskId, expectedPhase);
            TempData["Message"] = confirmed
                ? successMessage
                : successMessage + " 状态同步中，可稍后点刷新。";
        }
        catch (Exception ex)
        {
            TempData["Message"] = "操作失败：" + IndexModel.Friendly(ex);
        }

        return RedirectToPage("/Tasks", new { target, status = Status });
    }

    private async Task<bool> WaitForPhaseAsync(string target, string taskId, string? expectedPhase)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                var all = await _remote.GetClientTaskList(target, AllFilter());
                var task = (all["tasks"] as JArray)?
                    .OfType<JObject>()
                    .FirstOrDefault(item => string.Equals((string?)item["id"], taskId, StringComparison.Ordinal));

                if (expectedPhase is null)
                {
                    if (task is null)
                    {
                        return true;
                    }
                }
                else if (task is not null &&
                         string.Equals((string?)task["phase"], expectedPhase, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch
            {
                // 同步查询偶发失败；继续轮询，超时后由页面提示手动刷新。
            }

            await Task.Delay(500);
        }

        return false;
    }

    private static string NormalizeStatus(string? status) =>
        (status ?? "").Trim().ToLowerInvariant() switch
        {
            "completed" => "completed",
            "all" => "all",
            _ => "downloading",
        };

    private static FilterTask FilterFor(string status) => status switch
    {
        "completed" => FilterConstant.FilterDownloadFinish,
        "all" => AllFilter(),
        _ => FilterConstant.FilterDownloading,
    };

    private static FilterTask AllFilter() => new()
    {
        DownloadPhase = AllPhases.ToList(),
        DownloadType = DownloadTypes.ToList(),
    };

    private static IEnumerable<TaskRow> Parse(JToken token)
    {
        if (token["tasks"] is not JArray tasks)
        {
            yield break;
        }

        foreach (var task in tasks.OfType<JToken>())
        {
            var id = task.Value<string>("id") ?? "";
            var name = task.Value<string>("name")
                       ?? task.Value<string>("file_name")
                       ?? "(未命名)";
            var phase = task.Value<string>("phase") ?? "";
            var progress = ParseProgress(task["progress"]);
            var size = long.TryParse(task.Value<string>("file_size"), out var parsedSize)
                ? parsedSize
                : 0;
            var infoHash = task.SelectToken("params.info_hash")?.Value<string>() ?? "";

            yield return new TaskRow(id, name, phase, progress, size, infoHash);
        }
    }

    private static int ParseProgress(JToken? token)
    {
        if (token is null)
        {
            return 0;
        }

        if (token.Type is JTokenType.Integer or JTokenType.Float)
        {
            return Math.Clamp((int)token.Value<double>(), 0, 100);
        }

        return int.TryParse(token.ToString(), out var value)
            ? Math.Clamp(value, 0, 100)
            : 0;
    }

    public sealed record TaskRow(
        string Id,
        string Name,
        string Phase,
        int Progress,
        long Size,
        string InfoHash)
    {
        public string SizeText => Size switch
        {
            >= 1L << 30 => $"{Size / 1073741824d:F2} GiB",
            >= 1L << 20 => $"{Size / 1048576d:F1} MiB",
            >= 1024 => $"{Size / 1024d:F1} KiB",
            _ => $"{Size} B",
        };
    }
}
