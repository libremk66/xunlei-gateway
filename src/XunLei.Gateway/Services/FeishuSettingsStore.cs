using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace XunLei.Gateway.Services;

public sealed record FeishuAppConfig(string AppId, string AppSecret, string AllowedOpenId, string ApiBase);

/// <summary>
/// 飞书应用配置的本地存储。App Secret 用 DataProtection 加密后写入 gateway.db。
/// Bridge Token 不在这里，仍由部署环境管理。
/// </summary>
public sealed class FeishuSettingsStore
{
    private const string Table = "feishu_settings";
    private readonly string _connectionString;
    private readonly IDataProtector _protector;

    public FeishuSettingsStore(string dataDir, IDataProtectionProvider protectionProvider)
    {
        Directory.CreateDirectory(dataDir);
        DatabasePath = Path.Combine(dataDir, "gateway.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString();
        _protector = protectionProvider.CreateProtector("xunlei-gateway/feishu/v1");
        EnsureSchema();
    }

    public string DatabasePath { get; }

    public async Task<FeishuAppConfig?> GetAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT payload FROM {Table} WHERE id = 1 LIMIT 1;";
        var value = await command.ExecuteScalarAsync();
        if (value is not string payload)
        {
            return null;
        }

        try
        {
            var json = _protector.Unprotect(payload);
            return JsonSerializer.Deserialize<FeishuAppConfig>(json);
        }
        catch (CryptographicException)
        {
            throw new SecretStoreException("飞书配置解密失败；请在设置页重新保存飞书设置。");
        }
        catch (JsonException)
        {
            throw new SecretStoreException("飞书配置格式损坏；请在设置页重新保存飞书设置。");
        }
    }

    public async Task<DateTimeOffset?> GetUpdatedAtAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT updated_at FROM {Table} WHERE id = 1 LIMIT 1;";
        var value = await command.ExecuteScalarAsync();
        return value is string text && DateTimeOffset.TryParse(text, out var parsed)
            ? parsed
            : null;
    }

    public async Task SaveAsync(FeishuAppConfig config)
    {
        var payload = _protector.Protect(JsonSerializer.Serialize(config));
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {Table} (id, payload, updated_at)
            VALUES (1, $payload, $updatedAt)
            ON CONFLICT(id) DO UPDATE SET
                payload = excluded.payload,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$payload", payload);
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    public async Task ClearAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {Table} WHERE id = 1;";
        await command.ExecuteNonQueryAsync();
    }

    private void EnsureSchema()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {Table} (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                payload TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
        TrySetMode(DatabasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
            // 文件系统不支持时忽略；权限由部署层保证。
        }
    }
}
