using System.Text.Json;

namespace XunLei.Gateway.Services;

/// <summary>
/// 记录某个 token 已经发过哪些到期提醒，避免每 30 分钟重复发。
/// 只保存 expires_at 和阈值，不保存 token。
/// </summary>
public sealed class TokenAlertState
{
    private readonly string _path;
    private readonly object _lock = new();
    private State _state;

    public TokenAlertState(string dataDir)
    {
        _path = Path.Combine(dataDir, "token-alert.json");
        _state = Load(_path);
    }

    public bool HasSent(string expiresKey, string threshold)
    {
        lock (_lock)
        {
            return string.Equals(_state.ExpiresAt, expiresKey, StringComparison.Ordinal) &&
                   _state.Sent.Contains(threshold, StringComparer.Ordinal);
        }
    }

    public void MarkSent(string expiresKey, string threshold)
    {
        lock (_lock)
        {
            if (!string.Equals(_state.ExpiresAt, expiresKey, StringComparison.Ordinal))
            {
                _state = new State { ExpiresAt = expiresKey };
            }

            if (!_state.Sent.Contains(threshold, StringComparer.Ordinal))
            {
                _state.Sent.Add(threshold);
            }

            Save(_path, _state);
        }
    }

    private static State Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new State();
            }

            return JsonSerializer.Deserialize<State>(File.ReadAllText(path)) ?? new State();
        }
        catch
        {
            return new State();
        }
    }

    private static void Save(string path, State state)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, JsonSerializer.Serialize(state));
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // 文件系统不支持时忽略；data 目录本身是 700。
            }
        }
    }

    private sealed class State
    {
        public string ExpiresAt { get; set; } = "";
        public List<string> Sent { get; set; } = new();
    }
}
