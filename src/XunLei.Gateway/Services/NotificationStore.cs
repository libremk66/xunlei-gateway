using Microsoft.Data.Sqlite;

namespace XunLei.Gateway.Services;

public sealed record TaskNotifyState(string TaskId, string Phase, string Name);

/// <summary>
/// 通知开关与任务状态基线。与 AdminStore/SecretStore 共用 gateway.db。
/// </summary>
public sealed class NotificationStore
{
    private readonly string _connectionString;

    public NotificationStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        DatabasePath = Path.Combine(dataDir, "gateway.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString();

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS app_setting (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS task_notify_state (
                task_id TEXT PRIMARY KEY,
                phase TEXT NOT NULL,
                name TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
        TrySetMode(DatabasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public string DatabasePath { get; }

    public async Task<bool> GetFlagAsync(string key, bool defaultValue)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM app_setting WHERE key = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", key);
        var value = await command.ExecuteScalarAsync();
        return value is string text && text == "1" || value is null && defaultValue;
    }

    public async Task SetFlagAsync(string key, bool value)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_setting (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value ? "1" : "0");
        await command.ExecuteNonQueryAsync();
    }

    public async Task<string?> GetValueAsync(string key)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM app_setting WHERE key = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync() as string;
    }

    public async Task SetValueAsync(string key, string value)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_setting (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeleteValueAsync(string key)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM app_setting WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> IsTaskBaselineDoneAsync() =>
        await GetFlagAsync("task_notify_baseline", false);

    public async Task MarkTaskBaselineDoneAsync() =>
        await SetFlagAsync("task_notify_baseline", true);

    public async Task<Dictionary<string, string>> GetTaskPhasesAsync()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT task_id, phase FROM task_notify_state;";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    public async Task UpsertTaskStatesAsync(IEnumerable<TaskNotifyState> states)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var now = DateTimeOffset.UtcNow.ToString("O");
        foreach (var state in states)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                INSERT INTO task_notify_state (task_id, phase, name, updated_at)
                VALUES ($id, $phase, $name, $updatedAt)
                ON CONFLICT(task_id) DO UPDATE SET
                    phase = excluded.phase,
                    name = excluded.name,
                    updated_at = excluded.updated_at;
                """;
            command.Parameters.AddWithValue("$id", state.TaskId);
            command.Parameters.AddWithValue("$phase", state.Phase);
            command.Parameters.AddWithValue("$name", state.Name);
            command.Parameters.AddWithValue("$updatedAt", now);
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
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
            // 文件系统不支持时忽略；data 目录权限由部署层保证。
        }
    }
}
