using System.IO;
using System.Text.RegularExpressions;

namespace AutoUnzip.Kernel;

/// <summary>分卷识别（对应 split_volume_info / find_volume_group / resolve_archive_path 等）。</summary>
public static class VolumeDetect
{
    // 带编号的文件名：stem.NNN+任意尾巴（NNN 为 2~4 位数字）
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
        return FolderKey(path) + "|" + info.Value.stem.ToLowerInvariant() + "|" + info.Value.number.Length;
    }

    /// <summary>找出 path 所在的分卷组（至少 2 个不同编号），按编号排序返回。</summary>
    public static List<string> FindVolumeGroup(string path, IEnumerable<string>? batchPaths = null)
    {
        var info = SplitVolumeInfo(path);
        if (info == null) return new List<string>();
        var stem = info.Value.stem;
        var number = info.Value.number;
        var width = number.Length;
        var folder = FolderKey(path);

        var members = new Dictionary<string, string>(StringComparer.Ordinal) { [number] = path };
        var pool = new List<string>();
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                pool.AddRange(Directory.GetFiles(dir));
        }
        catch (Exception) { }
        if (batchPaths != null)
            foreach (var item in batchPaths)
            {
                var p = ArchiveSniff.CleanPathText(item);
                if (File.Exists(p) && FolderKey(p) == folder) pool.Add(p);
            }

        foreach (var candidate in pool)
        {
            if (FolderKey(candidate) != folder) continue;
            var other = SplitVolumeInfo(candidate);
            if (other == null) continue;
            if (!string.Equals(other.Value.stem, stem, StringComparison.OrdinalIgnoreCase)) continue;
            if (other.Value.number.Length != width) continue;
            if (other.Value.number == number) continue;
            members.TryAdd(other.Value.number, candidate);
        }

        if (members.Count < 2) return new List<string>();
        return members.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value).ToList();
    }

    /// <summary>把分卷的任意一卷，解析成"应当交给解压工具的那一卷"。</summary>
    public static string ResolveArchivePath(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        var low = name.ToLowerInvariant();

        // xxxx.z01 / xxxx.z02 ... -> xxxx.zip / xxxx.7z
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

        // xxxx.part1.rar / xxxx.part01.rar -> 就是这一卷
        if (Regex.IsMatch(low, @"^.+\.rar$"))
        {
            // [v3.0.0+] 修复：原正则用 Python 命名组语法 (?P<name>...)，.NET 不认，
            // 任何 .rar 走到这里都会抛 RegexParseException，导致所有 rar 解压失败。改为 (?<name>...)。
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

        // 带编号文件：用组里编号最小的那一卷
        var group = FindVolumeGroup(path);
        if (group.Count > 0) return group[0];
        return path;
    }
}
