using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace XunLei.Gateway.Services;

public sealed record XunleiCredentials(string Username, string Password);

public sealed record XunleiTokenRecord(
    string AccessToken,
    string DeviceId,
    string? ExpiresAt,
    string? RefreshToken = null);

public sealed class SecretStoreException : Exception
{
    public SecretStoreException(string message) : base(message)
    {
    }
}

/// <summary>
/// 迅雷账号密码 / token 的加密存储。
/// 主密钥只从 CREDENTIAL_MASTER_KEY（base64 32 字节）读取，不落库。
/// </summary>
public sealed class XunleiSecretStore
{
    private const string AccountAad = "xunlei_account_v1";
    private const string TokenAad = "xunlei_token_v1";
    private readonly string _connectionString;

    public XunleiSecretStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        TrySetMode(dataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        DatabasePath = Path.Combine(dataDir, "gateway.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString();

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS xunlei_account (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                ciphertext BLOB NOT NULL,
                nonce BLOB NOT NULL,
                tag BLOB NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS xunlei_token (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                ciphertext BLOB NOT NULL,
                nonce BLOB NOT NULL,
                tag BLOB NOT NULL,
                updated_at TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
        TrySetMode(DatabasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public string DatabasePath { get; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CREDENTIAL_MASTER_KEY"));

    public async Task SaveCredentialsAsync(string username, string password)
    {
        var payload = JsonSerializer.Serialize(new { username, password });
        await SaveEncryptedAsync("xunlei_account", AccountAad, payload);
    }

    public async Task<XunleiCredentials?> GetCredentialsAsync()
    {
        var payload = await GetEncryptedAsync("xunlei_account", AccountAad);
        if (payload is null)
        {
            return null;
        }

        var doc = JsonSerializer.Deserialize<JsonElement>(payload);
        return new XunleiCredentials(
            doc.GetProperty("username").GetString() ?? "",
            doc.GetProperty("password").GetString() ?? "");
    }

    public async Task ClearCredentialsAsync()
    {
        await DeleteAsync("xunlei_account");
    }

    public async Task SaveTokenAsync(XunleiTokenRecord token)
    {
        var payload = JsonSerializer.Serialize(new
        {
            access_token = token.AccessToken,
            refresh_token = token.RefreshToken,
            device_id = token.DeviceId,
            expires_at = token.ExpiresAt,
        });
        await SaveEncryptedAsync("xunlei_token", TokenAad, payload);
    }

    public async Task<XunleiTokenRecord?> GetTokenAsync()
    {
        var payload = await GetEncryptedAsync("xunlei_token", TokenAad);
        if (payload is null)
        {
            return null;
        }

        var doc = JsonSerializer.Deserialize<JsonElement>(payload);
        return new XunleiTokenRecord(
            doc.GetProperty("access_token").GetString() ?? "",
            doc.GetProperty("device_id").GetString() ?? "",
            doc.TryGetProperty("expires_at", out var expires) ? expires.GetString() : null,
            doc.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() : null);
    }

    public async Task ClearTokenAsync()
    {
        await DeleteAsync("xunlei_token");
    }

    /// <summary>token 最近一次写入时间；用于 WebUI 提示“已刷新”。</summary>
    public async Task<DateTimeOffset?> GetTokenUpdatedAtAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT updated_at FROM xunlei_token WHERE id = 1 LIMIT 1;";
        var value = await command.ExecuteScalarAsync();
        return value is string text && DateTimeOffset.TryParse(text, out var at) ? at : null;
    }

    private async Task SaveEncryptedAsync(string table, string aad, string payload)
    {
        var key = GetKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plaintext = Encoding.UTF8.GetBytes(payload);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, tag.Length))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.UTF8.GetBytes(aad));
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {table} (id, ciphertext, nonce, tag, updated_at)
            VALUES (1, $ciphertext, $nonce, $tag, $updatedAt)
            ON CONFLICT(id) DO UPDATE SET
                ciphertext = excluded.ciphertext,
                nonce = excluded.nonce,
                tag = excluded.tag,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$ciphertext", ciphertext);
        command.Parameters.AddWithValue("$nonce", nonce);
        command.Parameters.AddWithValue("$tag", tag);
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string?> GetEncryptedAsync(string table, string aad)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT ciphertext, nonce, tag FROM {table} WHERE id = 1 LIMIT 1;";

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        var ciphertext = reader.GetFieldValue<byte[]>(0);
        var nonce = reader.GetFieldValue<byte[]>(1);
        var tag = reader.GetFieldValue<byte[]>(2);
        var plaintext = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(GetKey(), tag.Length);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, Encoding.UTF8.GetBytes(aad));
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (CryptographicException)
        {
            throw new SecretStoreException("凭据解密失败；检查 CREDENTIAL_MASTER_KEY 是否被更换。");
        }
    }

    private async Task DeleteAsync(string table)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {table} WHERE id = 1;";
        await command.ExecuteNonQueryAsync();
    }

    private static byte[] GetKey()
    {
        var raw = Environment.GetEnvironmentVariable("CREDENTIAL_MASTER_KEY")?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new SecretStoreException("未配置 CREDENTIAL_MASTER_KEY，项目内登录/凭据保存不可用。");
        }

        try
        {
            var key = Convert.FromBase64String(raw);
            if (key.Length == 32)
            {
                return key;
            }
        }
        catch (FormatException)
        {
            // 统一转成明确的配置错误。
        }

        throw new SecretStoreException("CREDENTIAL_MASTER_KEY 必须是 base64 编码的 32 字节密钥。");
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
            // 文件系统不支持时由部署层保证权限。
        }
    }
}
