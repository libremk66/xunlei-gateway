namespace XunLei.Gateway.Models;

public sealed class AddDownloadRequest
{
    /// <summary>目标客户端编号，从 /api/v1/clients 的 Target 字段取。</summary>
    public string Target { get; set; } = "";

    /// <summary>下载地址：HTTP/HTTPS、磁力链或种子 URL。</summary>
    public string Url { get; set; } = "";

    /// <summary>保存目录 ID，可留空使用默认目录。</summary>
    public string? FolderId { get; set; }

    /// <summary>多文件任务的序号范围，例如 "1,3-5"，可留空。</summary>
    public string? FileRange { get; set; }

    /// <summary>选中的文件索引（来自 /api/v1/analyze 的 files[].index）。</summary>
    public int[]? FileIndices { get; set; }

    /// <summary>只做重复检查/参数整理，不创建任务。</summary>
    public bool DryRun { get; set; }
}

public sealed class TaskActionRequest
{
    public string Target { get; set; } = "";

    /// <summary>可选；不传时从任务列表读取。</summary>
    public string? TaskType { get; set; }
}

public sealed class ClientPathRequest
{
    public string Target { get; set; } = "";

    public string? ParentId { get; set; }
}


public sealed class AnalyzeRequest
{
    /// <summary>目标客户端编号；用于绑定校验。</summary>
    public string Target { get; set; } = "";

    /// <summary>magnet / HTTP / BT 地址。</summary>
    public string Url { get; set; } = "";

    /// <summary>最多解析多少个文件，默认 2000。</summary>
    public int? MaxCount { get; set; }
}

public sealed class FeishuSmsRequest
{
    /// <summary>登录会话；留空时由网关选择当前等待中的会话。</summary>
    public string SessionId { get; set; } = "";

    public string Code { get; set; } = "";
}
