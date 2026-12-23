using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace XunLei.Gateway.Services;

/// <summary>
/// 单管理员账户存储。密码用 PBKDF2-SHA256 加盐哈希，不保存明文。
/// </summary>
public sealed class AdminStore
{
    private const int Iterations = 210_000;
    private readonly string _connectionString;

    public AdminStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        TrySetMode(dataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        DatabasePath = Path.Combine(dataDir, "gateway.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
        }.ToString();

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS admin (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                username TEXT NOT NULL,
                password_hash TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();

        TrySetMode(DatabasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public string DatabasePath { get; }

    public async Task<bool> HasAdminAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM admin WHERE id = 1 LIMIT 1;";
        return await command.ExecuteScalarAsync() is not null;
    }

    public async Task<bool> CreateAdminAsync(string username, string password)
    {
        username = username.Trim();
        if (username.Length is < 1 or > 64 || password.Length < 8)
        {
            return false;
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO admin (id, username, password_hash, created_at)
            VALUES (1, $username, $hash, $createdAt);
            """;
        command.Parameters.AddWithValue("$username", username);
        command.Parameters.AddWithValue("$hash", HashPassword(password));
        command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));

        try
        {
            return await command.ExecuteNonQueryAsync() == 1;
        }
        catch (SqliteException)
        {
            // 已存在管理员（主键冲突），保持首次设置结果不变。
            return false;
        }
    }

    public async Task<bool> VerifyAsync(string username, string password)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT username, password_hash FROM admin WHERE id = 1 LIMIT 1;";

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return false;
        }

        var storedUser = reader.GetString(0);
        var storedHash = reader.GetString(1);
        return string.Equals(storedUser, username.Trim(), StringComparison.Ordinal) &&
               VerifyHash(password, storedHash);
    }

    public async Task<bool> ChangePasswordAsync(string username, string currentPassword, string newPassword)
    {
        if (newPassword.Length < 8 || !await VerifyAsync(username, currentPassword))
        {
            return false;
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE admin SET password_hash = $hash WHERE id = 1;";
        command.Parameters.AddWithValue("$hash", HashPassword(newPassword));
        return await command.ExecuteNonQueryAsync() == 1;
    }

    private static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static bool VerifyHash(string password, string encoded)
    {
        var parts = encoded.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations))
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expected.Length);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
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
