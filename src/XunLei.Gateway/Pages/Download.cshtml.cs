using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using XunLei.Cloud.IServices;
using Newtonsoft.Json.Linq;
using XunLei.Cloud.Models;
using XunLei.Cloud.Models.RemoteManage;
using XunLei.Gateway.Services;

namespace XunLei.Gateway.Pages;

public sealed class DownloadModel : PageModel
{
    private readonly IRemoteManageService _remote;
    private readonly AnalysisCache _analysisCache;

    public DownloadModel(IRemoteManageService remote, AnalysisCache analysisCache)
    {
        _remote = remote;
        _analysisCache = analysisCache;
    }

    [BindProperty]
    public string Target { get; set; } = "";

    [BindProperty]
    public string DownloadUrl { get; set; } = "";

    [BindProperty]
    public IFormFile? TorrentFile { get; set; }

    [BindProperty]
    public string? FolderId { get; set; }

    [BindProperty]
    public string? AnalysisId { get; set; }

    [BindProperty]
    public int[] SelectedIndices { get; set; } = Array.Empty<int>();

    public List<RemoteClient> Clients { get; } = new();
    public List<AnalyzedFile> Files { get; private set; } = new();
    public string? InfoHash { get; private set; }
    public int FileCount { get; private set; }
    public string? Error { get; private set; }
    public string? Message { get; private set; }

    private bool IsPartial => Request.Query["partial"] == "1";

    private IActionResult Render() =>
        IsPartial ? Partial("_DownloadForm", this) : Page();

    public async Task<IActionResult> OnGetAsync(string? target = null)
    {
        Target = target ?? "";
        await LoadClientsAsync();

        if (string.IsNullOrWhiteSpace(Target))
        {
            Target = Clients.FirstOrDefault(c => c.Phase == "PHASE_TYPE_RUNNING")?.Target
                     ?? Clients.FirstOrDefault()?.Target
                     ?? "";
        }

        return IsPartial ? Partial("_DownloadForm", this) : Page();
    }

    public async Task<IActionResult> OnPostAnalyzeAsync()
    {
        await LoadClientsAsync();
        if (string.IsNullOrWhiteSpace(Target))
        {
            Error = "请选择目标设备。";
            return Render();
        }

        if (TorrentFile is not null && TorrentFile.Length > 0)
        {
            try
            {
                using var stream = new MemoryStream();
                await TorrentFile.CopyToAsync(stream);
                var torrent = TorrentParser.Parse(stream.ToArray());
                DownloadUrl = torrent.Magnet;
            }
            catch (TorrentParseException ex)
            {
                Error = ex.Message;
                return Render();
            }
        }
        else if (string.IsNullOrWhiteSpace(DownloadUrl))
        {
            Error = "请填写下载地址或选择 .torrent 文件。";
            return Render();
        }

        try
        {
            var result = await _remote.AnalysisDownloadUrl(Target, DownloadUrl.Trim(), 2000);
            var parsed = AnalysisParser.Parse(result);
            if (parsed.Files.Count == 0)
            {
                Error = "没有解析到可下载文件；请检查链接或稍后重试。";
                return Render();
            }

            var entry = _analysisCache.Add(Target, DownloadUrl.Trim(), parsed);
            AnalysisId = entry.Id;
            Files = entry.Files;
            InfoHash = entry.InfoHash;
            FileCount = entry.FileCount;
            Message = $"解析到 {entry.Files.Count} 个文件；勾选后提交。";
            return Render();
        }
        catch (Exception ex)
        {
            Error = IndexModel.Friendly(ex);
            return Render();
        }
    }

    public async Task<IActionResult> OnPostSubmitAsync()
    {
        var entry = _analysisCache.Get(AnalysisId);
        if (entry is null)
        {
            Error = "分析结果已过期，请重新分析。";
            await LoadClientsAsync();
            return Render();
        }

        Target = entry.Target;
        DownloadUrl = entry.Url;
        Files = entry.Files;
        InfoHash = entry.InfoHash;
        FileCount = entry.FileCount;

        await LoadClientsAsync();

        var selected = SelectedIndices.Distinct().OrderBy(index => index).ToArray();
        if (selected.Length == 0)
        {
            Error = "请至少选择一个文件。";
            return Render();
        }

        var known = Files.Select(file => file.Index).ToHashSet();
        if (selected.Any(index => !known.Contains(index)))
        {
            Error = "选中的文件索引不在分析结果里，请重新分析。";
            return Render();
        }

        try
        {
            if (await FindDuplicateAsync(entry.Target, entry.Url) is not null)
            {
                Error = "NAS 已存在相同 infohash 的任务；请到任务页核对，避免重复下载。";
                return Render();
            }

            var fileRange = BuildFileRange(selected);
            await _remote.AddDownloadTask(
                entry.Target,
                entry.Url,
                FolderId?.Trim() ?? "",
                fileRange);

            _analysisCache.Remove(entry.Id);
            TempData["Message"] = "任务已提交；稍后到任务页看进度。";
            if (IsPartial)
            {
                return new JsonResult(new
                {
                    ok = true,
                    redirect = Url.Page("/Tasks", new { target = entry.Target }),
                });
            }

            return RedirectToPage("/Tasks", new { target = entry.Target });
        }
        catch (Exception ex)
        {
            Error = ex is XunleiTokenException || ex.Message.Contains("资源不存在", StringComparison.Ordinal)
                ? ex.Message
                : "提交失败，请查看网关日志。";
            return Render();
        }
    }

    private async Task LoadClientsAsync()
    {
        try
        {
            Clients.AddRange(await _remote.GetClientList());
        }
        catch (Exception ex)
        {
            Error ??= IndexModel.Friendly(ex);
        }
    }

    private async Task<JObject?> FindDuplicateAsync(string target, string url)
    {
        var match = Regex.Match(url, @"xt=urn:btih:([0-9a-fA-F]{40})", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return null;
        }

        var hash = match.Groups[1].Value.ToLowerInvariant();
        try
        {
            var all = await _remote.GetClientTaskList(target, AllFilter());
            foreach (var task in (all["tasks"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var taskHash = (task.SelectToken("params.info_hash")?.Value<string>() ?? "").ToLowerInvariant();
                if (taskHash.Length == 0)
                {
                    var taskUrl = task.SelectToken("params.url")?.Value<string>() ?? "";
                    var taskMatch = Regex.Match(taskUrl, @"xt=urn:btih:([0-9a-fA-F]{40})", RegexOptions.IgnoreCase);
                    taskHash = taskMatch.Success ? taskMatch.Groups[1].Value.ToLowerInvariant() : "";
                }

                if (string.Equals(taskHash, hash, StringComparison.Ordinal))
                {
                    return task;
                }
            }
        }
        catch
        {
            // 列表读取失败时不阻塞；最终仍由迅雷服务端去重。
        }

        return null;
    }

    private static FilterTask AllFilter() => new()
    {
        DownloadPhase = new List<string>
        {
            "PHASE_TYPE_PENDING", "PHASE_TYPE_RUNNING", "PHASE_TYPE_PAUSED",
            "PHASE_TYPE_ERROR", "PHASE_TYPE_COMPLETE",
        },
        DownloadType = new List<string> { "user#download-url", "user#download", "user#upload" },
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
}
