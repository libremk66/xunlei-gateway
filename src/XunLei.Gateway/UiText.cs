using System.Reflection;

namespace XunLei.Gateway;

/// <summary>界面文案映射：避免把 SDK 的 PHASE_TYPE_* 原样露给用户。</summary>
public static class UiText
{
    public const string RepositoryUrl = "https://github.com/libremk66/xunlei-gateway";

    public static string AppVersion { get; } =
        (typeof(UiText).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
         ?? "dev").Split('+')[0];

    public static string PhaseLabel(string? phase) => phase switch
    {
        "PHASE_TYPE_RUNNING" => "运行中",
        "PHASE_TYPE_COMPLETE" => "已完成",
        "PHASE_TYPE_PAUSED" => "已暂停",
        "PHASE_TYPE_ERROR" => "失败",
        "PHASE_TYPE_PENDING" => "等待中",
        _ => string.IsNullOrWhiteSpace(phase) ? "未知" : phase,
    };

    public static string PhaseClass(string? phase) => phase switch
    {
        "PHASE_TYPE_RUNNING" => "running",
        "PHASE_TYPE_COMPLETE" => "complete",
        "PHASE_TYPE_PAUSED" => "paused",
        "PHASE_TYPE_ERROR" => "error",
        "PHASE_TYPE_PENDING" => "pending",
        _ => "",
    };

    public static string AuthModeLabel(string? mode) => mode switch
    {
        "token" => "Token",
        "password" => "账号密码",
        _ => string.IsNullOrWhiteSpace(mode) ? "未知" : mode,
    };

    public static string ShortId(string? value, int head = 10, int tail = 6)
    {
        value = (value ?? "").Trim();
        if (value.Length <= head + tail + 1)
        {
            return value.Length == 0 ? "—" : value;
        }

        return $"{value[..head]}…{value[^tail..]}";
    }
}
