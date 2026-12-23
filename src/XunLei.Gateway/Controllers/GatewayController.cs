using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using XunLei.Cloud.IServices;
using XunLei.Cloud.Models.RemoteManage;
using XunLei.Gateway.Models;
using XunLei.Gateway.Services;

namespace XunLei.Gateway.Controllers;

[ApiController]
[Route("api/v1")]
public sealed class GatewayController : ControllerBase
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

    private readonly IRemoteManageService _remoteManageService;
    private readonly IManageService _manageService;
    private readonly IAccountService _accountService;
    private readonly ILogger<GatewayController> _logger;

    public GatewayController(
        IRemoteManageService remoteManageService,
        IManageService manageService,
        IAccountService accountService,
        ILogger<GatewayController> logger)
    {
        _remoteManageService = remoteManageService;
        _manageService = manageService;
        _accountService = accountService;
        _logger = logger;
    }

    // SDK 返回的是 Newtonsoft JToken；用 System.Text.Json 直接序列化会变成嵌套空数组。
    private static ContentResult JsonToken(JToken token) => new()
    {
        Content = token.ToString(Formatting.None),
        ContentType = "application/json; charset=utf-8",
        StatusCode = StatusCodes.Status200OK,
    };

    [HttpGet("account")]
    public async Task<IActionResult> GetAccount()
    {
        var user = await _accountService.GetLoginUser();
        return Ok(new { userId = user.UserID, userName = user.UserName });
    }

    [HttpGet("clients")]
    public async Task<IActionResult> GetClients()
    {
        var result = await _remoteManageService.GetClientList();
        return Ok(result);
    }

    /// <summary>
    /// 任务列表。status: downloading（默认）/ completed / all。
    /// </summary>
    [HttpGet("tasks")]
    public async Task<IActionResult> GetTasks(
        [FromQuery] string target,
        [FromQuery] string? status = null)
    {
        var invalid = await ValidateTargetAsync(target, requireRunning: false);
        if (invalid is not null)
        {
            return invalid;
        }

        var filter = (status ?? "downloading").Trim().ToLowerInvariant() switch
        {
            "downloading" or "" => FilterConstant.FilterDownloading,
            "completed" => FilterConstant.FilterDownloadFinish,
            "all" => AllFilter(),
            _ => null,
        };

        if (filter is null)
        {
            return BadRequest(new { error = "status must be downloading, completed or all" });
        }

        var result = await _remoteManageService.GetClientTaskList(target, filter);
        return JsonToken(result);
    }

    /// <summary>
    /// 只解析下载地址，返回资源/文件列表；不创建任务。
    /// </summary>
    [HttpPost("analyze")]
    public async Task<IActionResult> Analyze([FromBody] AnalyzeRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Target))
        {
            return BadRequest(new { error = "target is required" });
        }

        if (string.IsNullOrWhiteSpace(request.Url))
        {
            return BadRequest(new { error = "url is required" });
        }

        var invalid = await ValidateTargetAsync(request.Target, requireRunning: false);
        if (invalid is not null)
        {
            return invalid;
        }

        var result = await _remoteManageService.AnalysisDownloadUrl(
            request.Target,
            request.Url,
            request.MaxCount is > 0 ? request.MaxCount.Value : 2000);

        var parsed = AnalysisParser.Parse(result);
        var files = new JArray(parsed.Files.Select(file => new JObject
        {
            ["index"] = file.Index,
            ["name"] = file.Name,
            ["size"] = file.Size,
            ["path"] = file.Path,
        }));

        var payload = new JObject
        {
            ["raw"] = result,
            ["infoHash"] = parsed.InfoHash ?? "",
            ["fileCount"] = parsed.FileCount,
            ["files"] = files,
        };

        return JsonToken(payload);
    }

    [HttpPost("client-path")]
    public async Task<IActionResult> GetClientPath([FromBody] ClientPathRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Target))
        {
            return BadRequest(new { error = "target is required" });
        }

        var invalid = await ValidateTargetAsync(request.Target, requireRunning: false);
        if (invalid is not null)
        {
            return invalid;
        }

        var apis = await _remoteManageService.GetClientApi(request.Target);
        var api = apis.FirstOrDefault();
        if (api is null)
        {
            return NotFound(new { error = "no api domain for target" });
        }

        var result = await _manageService.GetClientPath(
            api,
            request.Target,
            request.ParentId ?? "");

        return JsonToken(result);
    }

    /// <summary>
    /// 添加下载任务。可通过 fileIndices（来自 /analyze）选择文件；dryRun 只做检查不创建。
    /// </summary>
    [HttpPost("downloads")]
    public async Task<IActionResult> AddDownload([FromBody] AddDownloadRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Target))
        {
            return BadRequest(new { error = "target is required" });
        }

        if (string.IsNullOrWhiteSpace(request.Url))
        {
            return BadRequest(new { error = "url is required" });
        }

        var invalid = await ValidateTargetAsync(request.Target, requireRunning: true);
        if (invalid is not null)
        {
            return invalid;
        }

        if (request.FileIndices?.Any(index => index < 0) == true)
        {
            return BadRequest(new { error = "fileIndices must be non-negative" });
        }

        var indices = request.FileIndices?
            .Distinct()
            .OrderBy(index => index)
            .ToList() ?? new List<int>();

        if (indices.Count > 0 && !string.IsNullOrWhiteSpace(request.FileRange))
        {
            return BadRequest(new { error = "use fileIndices or fileRange, not both" });
        }

        var fileRange = indices.Count > 0
            ? BuildFileRange(indices)
            : (request.FileRange ?? "").Trim();

        var duplicate = await FindDuplicateAsync(request.Target, request.Url, indices);
        if (duplicate is not null)
        {
            if (request.DryRun)
            {
                return Ok(new
                {
                    dryRun = true,
                    duplicate = true,
                    taskId = (string?)duplicate["id"],
                    taskName = (string?)duplicate["name"],
                    fileRange,
                    selected = indices,
                });
            }

            return Conflict(new
            {
                error = "duplicate_task",
                taskId = (string?)duplicate["id"],
                taskName = (string?)duplicate["name"],
            });
        }

        if (request.DryRun)
        {
            return Ok(new
            {
                dryRun = true,
                duplicate = false,
                fileRange,
                selected = indices,
            });
        }

        var result = await _remoteManageService.AddDownloadTask(
            request.Target,
            request.Url,
            request.FolderId ?? "",
            fileRange);

        return JsonToken(result);
    }

    [HttpPost("tasks/{taskId}/pause")]
    public Task<IActionResult> PauseTask(
        [FromRoute] string taskId,
        [FromBody] TaskActionRequest request) =>
        ChangePhaseAsync(taskId, request, "pause");

    [HttpPost("tasks/{taskId}/resume")]
    public Task<IActionResult> ResumeTask(
        [FromRoute] string taskId,
        [FromBody] TaskActionRequest request) =>
        ChangePhaseAsync(taskId, request, "running");

    /// <summary>
    /// deleteFiles=true 会连文件一起删；默认只移除任务。
    /// </summary>
    [HttpDelete("tasks/{taskId}")]
    public async Task<IActionResult> DeleteTask(
        [FromRoute] string taskId,
        [FromQuery] string target,
        [FromQuery] bool deleteFiles = false)
    {
        var invalid = await ValidateTargetAsync(target, requireRunning: false);
        if (invalid is not null)
        {
            return invalid;
        }

        if (deleteFiles)
        {
            var task = await FindTaskAsync(target, taskId);
            if (task is null)
            {
                return NotFound(new { error = "task_not_found" });
            }

            var type = (string?)task["type"] ?? "";
            if (string.IsNullOrWhiteSpace(type))
            {
                return BadRequest(new { error = "task type is empty" });
            }

            var action = await _remoteManageService.ActionClientTask(
                target,
                new ActionTask
                {
                    TaskID = taskId,
                    TaskType = type,
                    ActionStatus = "delete",
                });
            return JsonToken(action);
        }

        var result = await _remoteManageService.RemoveClientTask(target, taskId);
        return JsonToken(result);
    }

    private async Task<IActionResult> ChangePhaseAsync(
        string taskId,
        TaskActionRequest request,
        string phase)
    {
        if (string.IsNullOrWhiteSpace(request.Target))
        {
            return BadRequest(new { error = "target is required" });
        }

        var invalid = await ValidateTargetAsync(request.Target, requireRunning: false);
        if (invalid is not null)
        {
            return invalid;
        }

        var task = await FindTaskAsync(request.Target, taskId);
        if (task is null)
        {
            return NotFound(new { error = "task_not_found" });
        }

        var type = string.IsNullOrWhiteSpace(request.TaskType)
            ? (string?)task["type"] ?? ""
            : request.TaskType;
        if (string.IsNullOrWhiteSpace(type))
        {
            return BadRequest(new { error = "task type is empty" });
        }

        var result = await _remoteManageService.ActionClientTask(
            request.Target,
            new ActionTask
            {
                TaskID = taskId,
                TaskType = type,
                ActionStatus = phase,
            });

        return JsonToken(result);
    }

    private async Task<IActionResult?> ValidateTargetAsync(string target, bool requireRunning)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return BadRequest(new { error = "target is required" });
        }

        var expected = Environment.GetEnvironmentVariable("XUNLEI_EXPECTED_TARGET")?.Trim();
        if (!string.IsNullOrEmpty(expected) &&
            !string.Equals(expected, target, StringComparison.Ordinal))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "target_not_allowed" });
        }

        var clients = await _remoteManageService.GetClientList();
        var client = clients.FirstOrDefault(item =>
            string.Equals(item.Target, target, StringComparison.Ordinal));

        if (client is null)
        {
            return NotFound(new { error = "target_not_found" });
        }

        if (requireRunning && !string.Equals(client.Phase, "PHASE_TYPE_RUNNING", StringComparison.Ordinal))
        {
            return Conflict(new { error = "target_not_running", phase = client.Phase });
        }

        return null;
    }

    private async Task<JObject?> FindTaskAsync(string target, string taskId)
    {
        var result = await _remoteManageService.GetClientTaskList(target, AllFilter());
        return (result["tasks"] as JArray)?
            .OfType<JObject>()
            .FirstOrDefault(task => string.Equals((string?)task["id"], taskId, StringComparison.Ordinal));
    }

    private async Task<JObject?> FindDuplicateAsync(string target, string url, IReadOnlyCollection<int> selectedIndices)
    {
        var hash = ExtractInfohash(url);
        if (string.IsNullOrEmpty(hash))
        {
            return null;
        }

        try
        {
            var result = await _remoteManageService.GetClientTaskList(target, AllFilter());
            foreach (var task in (result["tasks"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var taskHash = (task.SelectToken("params.info_hash")?.Value<string>() ?? "").ToLowerInvariant();
                if (taskHash.Length == 0)
                {
                    taskHash = ExtractInfohash(task.SelectToken("params.url")?.Value<string>() ?? "");
                }

                if (!string.Equals(taskHash, hash, StringComparison.Ordinal))
                {
                    continue;
                }

                var existing = ParseIndices(task.SelectToken("params.sub_file_index")?.Value<string>());
                if (selectedIndices.Count == 0 || existing is null || existing.Overlaps(selectedIndices))
                {
                    return task;
                }
            }
        }
        catch (Exception ex)
        {
            // 重复检查是保护性逻辑；列表暂时失败时不阻塞本次添加。
            _logger.LogWarning(ex, "duplicate check failed for {Target}", target);
        }

        return null;
    }

    private static FilterTask AllFilter() => new()
    {
        DownloadPhase = AllPhases.ToList(),
        DownloadType = DownloadTypes.ToList(),
    };

    private static string BuildFileRange(IReadOnlyList<int> indices)
    {
        var parts = new List<string>();
        var start = indices[0];
        var previous = start;

        for (var i = 1; i < indices.Count; i++)
        {
            var current = indices[i];
            if (current == previous + 1)
            {
                previous = current;
                continue;
            }

            parts.Add(start == previous ? start.ToString() : $"{start}-{previous}");
            start = previous = current;
        }

        parts.Add(start == previous ? start.ToString() : $"{start}-{previous}");
        return string.Join(",", parts);
    }

    private static string ExtractInfohash(string url)
    {
        var match = Regex.Match(url, @"xt=urn:btih:([0-9a-fA-F]{40})", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : "";
    }

    /// <summary>返回 null 表示“全部文件”；解析失败也按全部处理，偏保守。</summary>
    private static HashSet<int>? ParseIndices(string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value) || value == "--1")
        {
            return null;
        }

        var indices = new HashSet<int>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bounds = part.Split('-', 2);
            if (bounds.Length == 1)
            {
                if (!int.TryParse(bounds[0], out var single) || single < 0)
                {
                    return null;
                }
                indices.Add(single);
                continue;
            }

            if (!int.TryParse(bounds[0], out var low) ||
                !int.TryParse(bounds[1], out var high) ||
                low < 0 || high < low || high - low > 100_000)
            {
                return null;
            }

            for (var index = low; index <= high; index++)
            {
                indices.Add(index);
            }
        }

        return indices;
    }
}
