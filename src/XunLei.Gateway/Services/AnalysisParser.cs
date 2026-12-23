using Newtonsoft.Json.Linq;

namespace XunLei.Gateway.Services;

public sealed record AnalyzedFile(int Index, string Name, long Size, string Path);

public sealed record AnalysisResult(string? InfoHash, int FileCount, List<AnalyzedFile> Files);

public static class AnalysisParser
{
    public static AnalysisResult Parse(JToken? root)
    {
        var resources = root?.SelectToken("list.resources") as JArray ?? new JArray();
        var files = new List<AnalyzedFile>();
        var seen = new HashSet<int>();
        var counter = 0;
        string? infoHash = null;
        var fileCount = 0;

        void Walk(JToken node, string prefix)
        {
            var name = node.Value<string>("name") ?? "";
            var isDir = node.Value<bool?>("is_dir") == true;
            var index = node.Value<int?>("file_index") ?? counter++;
            infoHash ??= node.SelectToken("meta.bt_infohash")?.Value<string>();

            if (isDir)
            {
                var count = node.Value<int?>("file_count") ?? 0;
                fileCount = Math.Max(fileCount, count);
                var children = node.SelectToken("dir.resources") as JArray;
                if (children is not null)
                {
                    foreach (var child in children.OfType<JToken>())
                    {
                        Walk(child, prefix + name + "/");
                    }
                }
                return;
            }

            var size = long.TryParse(node.Value<string>("file_size"), out var parsed) ? parsed : 0;
            if (seen.Add(index))
            {
                files.Add(new AnalyzedFile(index, name, size, prefix + name));
            }
        }

        foreach (var resource in resources.OfType<JToken>())
        {
            Walk(resource, "");
        }

        if (fileCount == 0)
        {
            fileCount = files.Count;
        }

        return new AnalysisResult(infoHash, fileCount, files);
    }
}
