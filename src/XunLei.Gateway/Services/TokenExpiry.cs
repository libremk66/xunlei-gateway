using System.Text;
using System.Text.Json;
using XunLei.Cloud;

namespace XunLei.Gateway.Services;

/// <summary>解析迅雷 token 的过期时间：Unix 秒、ISO 8601，或 JWT exp。</summary>
public static class TokenExpiry
{
    public static DateTimeOffset? Resolve(string token, string? rawExpiresAt)
    {
        rawExpiresAt = rawExpiresAt?.Trim();
        if (!string.IsNullOrEmpty(rawExpiresAt))
        {
            if (long.TryParse(rawExpiresAt, out var unix))
            {
                return DateTimeOffset.FromUnixTimeSeconds(unix);
            }

            if (DateTimeOffset.TryParse(rawExpiresAt, out var parsed))
            {
                return parsed;
            }

            throw new XunleiTokenException(
                "XUNLEI_TOKEN_EXPIRES_AT 格式无效：应为 Unix 秒或 ISO 8601 时间");
        }

        // 迅雷 token 不保证是 JWT；是的话顺手读出 exp，提前给出明确提示。
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            if (doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var unix))
            {
                return DateTimeOffset.FromUnixTimeSeconds(unix);
            }
        }
        catch
        {
            // 非 JWT / 非标准 exp：不做本地过期判断，交给 /v1/user/me 的结果。
        }

        return null;
    }
}
