using System.IO;
using System.Text.RegularExpressions;
namespace AutoUnzip.Kernel;
public static class VolumeDetect
{
    private static readonly Regex NumberedRe = new(@"^(?<stem>.+?)\.(?<num>\d{2,4})(?<tail>.*)$", RegexOptions.Compiled);
    public static (string stem, string number, string tail)? SplitVolumeInfo(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        var m = NumberedRe.Match(name);
        if (!m.Success) return null;
        return (m.Groups["stem"].Value, m.Groups["num"].Value, m.Groups["tail"].Value ?? "");
    }
    private static string FolderKey(string path)
    {
        try { return System.IO.Path.GetDirectoryName(Path.GetFullPath(path))?.ToLowerInvariant() ?? ""; }
        catch (Exception) { return System.IO.Path.GetDirectoryName(path)?.ToLowerInvariant() ?? ""; }
    }
    public static string? VolumeGroupKey(string path)
    {
        var info = SplitVolumeInfo(path);
        if (info == null) return null;
        return info.Value.stem.ToLowerInvariant() + "|" + info.Value.number.Length;
    }
    public static bool IsCompleteDirectoryGroup(IEnumerable<string> paths)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in paths)
        {
            var info = SplitVolumeInfo(p);
            if (info != null) map.TryAdd(info.Value.number, p);
        }
        return IsSelfContainedGroup(map);
    }
    public static string NormalizeDirKey(string? dir) => NormalizeDir(dir);
    private static string NormalizeDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return "";
        try
        {
            return Path.GetFullPath(dir!)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToLowerInvariant();
        }
        catch (Exception)
        {
            return dir!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToLowerInvariant();
        }
    }
    private static bool IsSelfContainedGroup(Dictionary<string, string> local)
    {
        if (local.Count < 2) return false;
        var nums = local.Keys.Select(int.Parse).OrderBy(n => n).ToList();
        int min = nums[0];
        if (min > 1) return false;
        if (nums[^1] - min + 1 != nums.Count) return false;
        for (int i = 1; i < nums.Count; i++)
            if (nums[i] != nums[i - 1] + 1) return false;
        try
        {
            var first = local.OrderBy(kv => int.Parse(kv.Key)).Select(kv => kv.Value).First();
            return ArchiveSniff.HeaderIsArchive(first) || PrefixStripLocator.Inspect(first).Matched;
        }
        catch (Exception) { return false; }
    }
    public static List<string> FindVolumeGroup(string path, IEnumerable<string>? batchPaths = null,
        IReadOnlyDictionary<string, string[]>? directoryFiles = null, bool batchPathsVerified = false)
    {
        var info = SplitVolumeInfo(path);
        if (info == null) return new List<string>();
        var stem = info.Value.stem;
        var number = info.Value.number;
        var width = number.Length;
        var pathDir = NormalizeDir(System.IO.Path.GetDirectoryName(path));
        var pool = new List<string>();
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                if (directoryFiles != null && directoryFiles.TryGetValue(NormalizeDir(dir), out var cached))
                    pool.AddRange(cached);
                else if (Directory.Exists(dir))
                    pool.AddRange(Directory.GetFiles(dir));
            }
        }
        catch (Exception) { }
        if (batchPaths != null)
            foreach (var item in batchPaths)
            {
                var p = ArchiveSniff.CleanPathText(item);
                if (batchPathsVerified || File.Exists(p)) pool.Add(p);
            }
        var byDir = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in pool)
        {
            var other = SplitVolumeInfo(candidate);
            if (other == null) continue;
            if (!string.Equals(other.Value.stem, stem, StringComparison.OrdinalIgnoreCase)) continue;
            if (other.Value.number.Length != width) continue;
            var dir = NormalizeDir(System.IO.Path.GetDirectoryName(candidate));
            if (!byDir.TryGetValue(dir, out var local)) byDir[dir] = local = new Dictionary<string, string>(StringComparer.Ordinal);
            local.TryAdd(other.Value.number, candidate);
        }
        if (!byDir.TryGetValue(pathDir, out var ownDir)) ownDir = new Dictionary<string, string>(StringComparer.Ordinal);
        ownDir.TryAdd(number, path);
        var selfContained = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool IsSelfContainedCached(string dir, Dictionary<string, string> local)
        {
            if (!selfContained.TryGetValue(dir, out var ok))
                selfContained[dir] = ok = IsSelfContainedGroup(local);
            return ok;
        }
        if (IsSelfContainedCached(pathDir, ownDir))
            return ownDir.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value).ToList();
        var incomplete = new List<Dictionary<string, string>>();
        foreach (var kv in byDir)
        {
            if (kv.Key == pathDir) continue;
            if (!IsSelfContainedCached(kv.Key, kv.Value)) incomplete.Add(kv.Value);
        }
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var local in new[] { ownDir }.Concat(incomplete))
            foreach (var kv in local)
                members.TryAdd(kv.Key, kv.Value);
        if (members.Count < 2) return new List<string>();
        return members.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value).ToList();
    }
    public static string ResolveArchivePath(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        var low = name.ToLowerInvariant();
        var mz = Regex.Match(low, @"^(?<stem>.+)\.z\d{2,3}$");
        if (mz.Success)
        {
            var stem = name[..mz.Groups["stem"].Value.Length];
            var dir = System.IO.Path.GetDirectoryName(path) ?? "";
            foreach (var ext in new[] { ".zip", ".7z" })
            {
                var main = System.IO.Path.Combine(dir, stem + ext);
                if (File.Exists(main)) return main;
            }
            return path;
        }
        if (Regex.IsMatch(low, @"^.+\.rar$"))
        {
            var part = Regex.Match(name, @"^(?<base>.+)\.part\d+\.rar$", RegexOptions.IgnoreCase);
            if (part.Success)
            {
                var total = Regex.Match(name, @"^(?<stem>.+)\.part(?<num>\d+)\.rar$", RegexOptions.IgnoreCase);
                if (total.Success && total.Groups["num"].Value is not ("1" or "01" or "001"))
                {
                    var firstNum = total.Groups["num"].Value;
                    var w = firstNum.Length;
                    var dir = System.IO.Path.GetDirectoryName(path) ?? "";
                    var first = System.IO.Path.Combine(dir, $"{total.Groups["stem"].Value}.part{1.ToString().PadLeft(w, '0')}.rar");
                    if (File.Exists(first)) return first;
                }
            }
            return path;
        }
        var group = FindVolumeGroup(path);
        if (group.Count > 0) return group[0];
        return path;
    }
}
