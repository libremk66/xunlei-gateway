using System.Collections.Concurrent;

namespace XunLei.Gateway.Services;

public sealed record CachedAnalysis(
    string Id,
    string Target,
    string Url,
    string? InfoHash,
    int FileCount,
    List<AnalyzedFile> Files,
    DateTimeOffset ExpiresAt);

public sealed class AnalysisCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, CachedAnalysis> _items = new();

    public CachedAnalysis Add(string target, string url, AnalysisResult result)
    {
        Cleanup();
        var id = Guid.NewGuid().ToString("N");
        var entry = new CachedAnalysis(
            id,
            target,
            url,
            result.InfoHash,
            result.FileCount,
            result.Files,
            DateTimeOffset.UtcNow.Add(Lifetime));
        _items[id] = entry;
        return entry;
    }

    public CachedAnalysis? Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || !_items.TryGetValue(id, out var entry))
        {
            return null;
        }

        if (entry.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _items.TryRemove(id, out _);
            return null;
        }

        return entry;
    }

    public void Remove(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            _items.TryRemove(id, out _);
        }
    }

    private void Cleanup()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _items)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                _items.TryRemove(pair.Key, out _);
            }
        }
    }
}
