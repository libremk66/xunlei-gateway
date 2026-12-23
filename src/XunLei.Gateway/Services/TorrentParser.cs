using System.Security.Cryptography;
using System.Text;

namespace XunLei.Gateway.Services;

public sealed record TorrentInfo(string InfoHash, string? Name, string Magnet);

public sealed class TorrentParseException : Exception
{
    public TorrentParseException(string message) : base(message)
    {
    }
}

/// <summary>
/// 本地解析 .torrent 文件：读取 bencode 的 info 字典原始字节并计算 SHA1 得到 infohash，
/// 拼成 magnet 链接（与迅雷网页端「添加 BT 文件」的做法一致）。
/// 不依赖第三方组件，不把种子内容发往任何地方。
/// </summary>
public static class TorrentParser
{
    public const int MaxFileBytes = 5 * 1024 * 1024;
    private const int MaxDepth = 32;

    public static TorrentInfo Parse(byte[] data)
    {
        if (data is null || data.Length == 0)
        {
            throw new TorrentParseException("种子文件为空。");
        }

        if (data.Length > MaxFileBytes)
        {
            throw new TorrentParseException("种子文件过大（上限 5 MB）。");
        }

        if (data[0] != (byte)'d')
        {
            throw new TorrentParseException("不是有效的 .torrent 文件。");
        }

        try
        {
            var index = 0;
            var top = ReadDict(data, ref index, 0, out var topEnd);
            if (topEnd != data.Length)
            {
                // 尾部可能有空白/填充；只要顶层字典完整即可。
                while (index < data.Length && data[index] is (byte)'\n' or (byte)'\r' or (byte)' ' or (byte)'\t')
                {
                    index++;
                }

                if (index != data.Length)
                {
                    throw new TorrentParseException("不是有效的 .torrent 文件。");
                }
            }

            if (!top.TryGetValue("info", out var infoRange))
            {
                throw new TorrentParseException("种子文件缺少 info 字典。");
            }

            var infoBytes = data.AsSpan(infoRange.Start, infoRange.End - infoRange.Start).ToArray();
            var infoHash = Convert.ToHexString(SHA1.HashData(infoBytes)).ToLowerInvariant();

            var name = ExtractName(data, infoRange.Start, infoRange.End);
            var magnet = $"magnet:?xt=urn:btih:{infoHash}";
            if (!string.IsNullOrWhiteSpace(name))
            {
                magnet += "&dn=" + Uri.EscapeDataString(name);
            }

            return new TorrentInfo(infoHash, name, magnet);
        }
        catch (TorrentParseException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new TorrentParseException("不是有效的 .torrent 文件。");
        }
    }

    private readonly record struct Range(int Start, int End);

    // 解析一个 bencode 值；返回它的起止偏移。
    private static Range SkipValue(byte[] data, ref int index, int depth)
    {
        if (depth > MaxDepth || index >= data.Length)
        {
            throw new TorrentParseException("不是有效的 .torrent 文件。");
        }

        var start = index;
        var c = data[index];
        if (c == (byte)'i')
        {
            var end = Array.IndexOf(data, (byte)'e', index + 1);
            if (end < 0)
            {
                throw new TorrentParseException("不是有效的 .torrent 文件。");
            }

            index = end + 1;
            return new Range(start, index);
        }

        if (c == (byte)'l')
        {
            index++;
            while (index < data.Length && data[index] != (byte)'e')
            {
                SkipValue(data, ref index, depth + 1);
            }

            if (index >= data.Length)
            {
                throw new TorrentParseException("不是有效的 .torrent 文件。");
            }

            index++;
            return new Range(start, index);
        }

        if (c == (byte)'d')
        {
            var dict = ReadDict(data, ref index, depth + 1, out _);
            _ = dict;
            return new Range(start, index);
        }

        if (c is >= (byte)'0' and <= (byte)'9')
        {
            var colon = Array.IndexOf(data, (byte)':', index);
            if (colon < 0 || colon - index > 10)
            {
                throw new TorrentParseException("不是有效的 .torrent 文件。");
            }

            var lengthText = Encoding.ASCII.GetString(data, index, colon - index);
            if (!int.TryParse(lengthText, out var length) || length < 0 || colon + 1 + length > data.Length)
            {
                throw new TorrentParseException("不是有效的 .torrent 文件。");
            }

            index = colon + 1 + length;
            return new Range(start, index);
        }

        throw new TorrentParseException("不是有效的 .torrent 文件。");
    }

    private static Dictionary<string, Range> ReadDict(byte[] data, ref int index, int depth, out int end)
    {
        if (depth > MaxDepth || index >= data.Length || data[index] != (byte)'d')
        {
            throw new TorrentParseException("不是有效的 .torrent 文件。");
        }

        index++;
        var dict = new Dictionary<string, Range>(StringComparer.Ordinal);
        while (index < data.Length && data[index] != (byte)'e')
        {
            var key = ReadString(data, ref index);
            var valueStart = index;
            SkipValue(data, ref index, depth + 1);
            dict[key] = new Range(valueStart, index);
        }

        if (index >= data.Length)
        {
            throw new TorrentParseException("不是有效的 .torrent 文件。");
        }

        index++;
        end = index;
        return dict;
    }

    private static string ReadString(byte[] data, ref int index)
    {
        var colon = Array.IndexOf(data, (byte)':', index);
        if (colon < 0 || colon - index > 10)
        {
            throw new TorrentParseException("不是有效的 .torrent 文件。");
        }

        var lengthText = Encoding.ASCII.GetString(data, index, colon - index);
        if (!int.TryParse(lengthText, out var length) || length < 0 || colon + 1 + length > data.Length)
        {
            throw new TorrentParseException("不是有效的 .torrent 文件。");
        }

        var bytes = data.AsSpan(colon + 1, length).ToArray();
        index = colon + 1 + length;
        return Encoding.UTF8.GetString(bytes);
    }

    private static string? ExtractName(byte[] data, int start, int end)
    {
        if (start >= end || data[start] != (byte)'d')
        {
            return null;
        }

        var index = start + 1;
        var dict = new Dictionary<string, Range>(StringComparer.Ordinal);
        try
        {
            while (index < end && data[index] != (byte)'e')
            {
                var key = ReadString(data, ref index);
                var valueStart = index;
                SkipValue(data, ref index, 1);
                dict[key] = new Range(valueStart, index);
            }
        }
        catch (TorrentParseException)
        {
            return null;
        }

        foreach (var key in new[] { "name.utf-8", "name" })
        {
            if (!dict.TryGetValue(key, out var range))
            {
                continue;
            }

            try
            {
                var pos = range.Start;
                var name = ReadString(data, ref pos);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name.Trim();
                }
            }
            catch (TorrentParseException)
            {
                // 尝试下一个候选键。
            }
        }

        return null;
    }
}
