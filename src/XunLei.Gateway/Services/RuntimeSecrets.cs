using System.Security.Cryptography;

namespace XunLei.Gateway.Services;

/// <summary>
/// 首次启动自动生成部署密钥（主密钥、worker token、飞书 bridge token、API Key），
/// 写入 &lt;data-dir&gt;/secrets/ 并回填环境变量。环境变量已显式设置时优先使用环境变量。
/// worker / 飞书 sidecar 从同一数据目录读取自己的 token，无需手工配置。
/// </summary>
public static class RuntimeSecrets
{
    public static void Ensure(string dataDir)
    {
        var secretsDir = Path.Combine(dataDir, "secrets");
        Directory.CreateDirectory(secretsDir);
        TrySetMode(secretsDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        EnsureSecret(
            "CREDENTIAL_MASTER_KEY",
            Path.Combine(secretsDir, "master.key"),
            () => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        EnsureSecret(
            "WORKER_TOKEN",
            Path.Combine(secretsDir, "worker_token"),
            () => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());
        EnsureSecret(
            "FEISHU_BRIDGE_TOKEN",
            Path.Combine(secretsDir, "feishu_bridge_token"),
            () => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());
        EnsureSecret(
            "GATEWAY_API_KEY",
            Path.Combine(secretsDir, "api_key"),
            () => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant());
    }

    private static void EnsureSecret(string envName, string filePath, Func<string> generate)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(envName)))
        {
            return;
        }

        string value = "";
        if (File.Exists(filePath))
        {
            value = File.ReadAllText(filePath).Trim();
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            value = generate();
            File.WriteAllText(filePath, value + "\n");
            TrySetMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Environment.SetEnvironmentVariable(envName, value);
    }

    private static void TrySetMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch
        {
            // 文件系统不支持时忽略。
        }
    }
}
