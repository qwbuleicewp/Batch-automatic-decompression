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
        // [v3.0.5+] 去掉目录部分：跨子文件夹的同 stem/同位宽分卷视为同一组。
        // 旧版把目录拼进 key，导致 文件夹1/2.7z.001 与 文件夹2/2.7z.002 被当成两组。
        return info.Value.stem.ToLowerInvariant() + "|" + info.Value.number.Length;
    }

    /// <summary>判断同一目录内的一组分卷文件是否自成完整组（供分组/预检复用）。</summary>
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

    /// <summary>规范化目录写法，用于同目录判断与调用方目录缓存键。</summary>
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

    /// <summary>
    /// 判断同一目录内的一组编号是否自成完整分卷组：编号连续、从最小号起、最大号等于成员数，
    /// 且首卷的文件头是有效压缩包。这样 正常\(001,002) 与 分开\1\(001)+分开\2\(002) 不会被串成一组。
    /// </summary>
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

    /// <summary>找出 path 所在的分卷组（至少 2 个不同编号），按编号排序返回。</summary>
    /// [v3.0.5+] 支持跨子文件夹：同 stem + 同位宽的分卷（不论目录）都算同组；
    /// [v3.6.6+] 目录优先：同一目录内已构成完整连续分卷组时不再与其它目录同名分卷串组，
    ///   避免「正常\(001,002)」与「分开\1\(001)+分开\2\(002)」互相污染；
    ///   只有目录内分卷不完整时，才在其它「不完整目录组」里按编号补全（仍支持真正跨目录分卷）。
    ///   伪装名（如 2.7z.003.jpg）由 SplitVolumeInfo 解析出 stem=2.7z/num=003 即可命中。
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
                // [v3.7.6+] 命中调用方按目录缓存时不再重复 Directory.GetFiles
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

        // 按目录组织候选：dir -> (number -> path)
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

        // 同一次调用里按目录缓存自包含判定，避免同目录文件头被反复读
        var selfContained = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool IsSelfContainedCached(string dir, Dictionary<string, string> local)
        {
            if (!selfContained.TryGetValue(dir, out var ok))
                selfContained[dir] = ok = IsSelfContainedGroup(local);
            return ok;
        }

        // 1) path 所在目录自身已完整：直接返回，绝不跨目录串组
        if (IsSelfContainedCached(pathDir, ownDir))
            return ownDir.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value).ToList();

        // 2) 目录内不完整：排除其它「已自成完整组」的目录，避免把两套完整分卷混拼
        var incomplete = new List<Dictionary<string, string>>();
        foreach (var kv in byDir)
        {
            if (kv.Key == pathDir) continue;
            if (!IsSelfContainedCached(kv.Key, kv.Value)) incomplete.Add(kv.Value);
        }
        // 先放 path 所在目录的卷（同编号冲突时以 path 所在目录优先），再补其它不完整目录
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var local in new[] { ownDir }.Concat(incomplete))
            foreach (var kv in local)
                members.TryAdd(kv.Key, kv.Value);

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
