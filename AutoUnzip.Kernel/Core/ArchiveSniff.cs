using System.IO;
using System.Text.RegularExpressions;

namespace AutoUnzip.Kernel;

/// <summary>文件类型识别（对应 sniff_kind / header_is_archive / is_probably_archive 等）。</summary>
public static class ArchiveSniff
{
    /// <summary>按文件头识别真实格式，返回 zip/rar/7z/gzip/bzip2/xz/cab/zstd/tar/""。</summary>
    public static string SniffKind(string path)
    {
        byte[] head;
        try
        {
            using var fp = File.OpenRead(path);
            head = new byte[560];
            var n = fp.Read(head, 0, head.Length);
            if (n < head.Length) Array.Resize(ref head, n);
        }
        catch (Exception)
        {
            return "";
        }

        if (StartsWith(head, "PK\x03\x04") || StartsWith(head, "PK\x05\x06") || StartsWith(head, "PK\x07\x08")) return "zip";
        if (StartsWith(head, "Rar!\x1a\x07\x01\x00") || StartsWith(head, "Rar!\x1a\x07\x00")) return "rar";
        if (StartsWith(head, "7z\xbc\xaf\x27\x1c")) return "7z";
        if (StartsWith(head, "\x1f\x8b")) return "gzip";
        if (StartsWith(head, "BZh")) return "bzip2";
        if (StartsWith(head, "\xfd" + "7zXZ\x00")) return "xz";
        if (StartsWith(head, "MSCF")) return "cab";
        if (StartsWith(head, "\x28\xb5\x2f\xfd")) return "zstd";
        if (head.Length >= 262 && head[257] == (byte)'u' && head[258] == (byte)'s' && head[259] == (byte)'t' && head[260] == (byte)'a' && head[261] == (byte)'r') return "tar";
        return "";
    }

    private static bool StartsWith(byte[] data, string sig)
    {
        if (data.Length < sig.Length) return false;
        for (int i = 0; i < sig.Length; i++)
            if (data[i] != (byte)sig[i]) return false;
        return true;
    }

    /// <summary>识别"双格式"文件：文件头是视频/图片，尾部还挂着 zip 目录。</summary>
    public static string SniffKindDeep(string path)
    {
        var kind = SniffKind(path);
        if (kind.Length > 0) return kind;
        try
        {
            var size = new FileInfo(path).Length;
            using var fp = File.OpenRead(path);
            var seek = Math.Max(0, size - 262144);
            fp.Seek(seek, SeekOrigin.Begin);
            var tail = new byte[Math.Min(size - seek, 262144)];
            fp.Read(tail, 0, tail.Length);
            if (Contains(tail, "PK\x05\x06") || Contains(tail, "PK\x03\x04") || Contains(tail, "PK\x07\x08"))
                return "zip";
        }
        catch (Exception) { }
        return "";
    }

    private static bool Contains(byte[] data, string sig)
    {
        if (data.Length < sig.Length) return false;
        for (int i = 0; i <= data.Length - sig.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < sig.Length; j++)
                if (data[i + j] != (byte)sig[j]) { ok = false; break; }
            if (ok) return true;
        }
        return false;
    }

    public static string KindFromExt(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".zip" => "zip",
            ".rar" => "rar",
            ".7z" => "7z",
            ".tar" => "tar",
            ".gz" or ".tgz" => "gzip",
            ".bz2" or ".tbz" or ".tbz2" => "bzip2",
            ".xz" or ".txz" => "xz",
            ".cab" => "cab",
            ".zst" => "zstd",
            _ => "",
        };
    }

    public static bool HeaderIsArchive(string path) => SniffKind(path).Length > 0;

    /// <summary>按后缀判断是否压缩包（含带编号的分卷名）。</summary>
    public static bool IsProbablyArchive(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return FileTypes.ArchiveExts.Contains(ext) || VolumeDetect.SplitVolumeInfo(path) != null;
    }

    public static bool IsSplitVolume(string path)
    {
        if (VolumeDetect.FindVolumeGroup(path).Count == 0) return false;
        return HeaderIsArchive(path);
    }

    public static string HumanSize(long num)
    {
        double value = num;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        foreach (var unit in units)
        {
            if (value < 1024 || unit == "TB")
                return unit == "B" ? $"{value:F0} B" : $"{value:F1} {unit}";
            value /= 1024;
        }
        return $"{num} B";
    }

    /// <summary>把用户给的路径洗干净：去空白、去首尾引号（中英文引号都处理）。</summary>
    public static string CleanPathText(string text)
    {
        var pairs = new Dictionary<char, char>
        {
            ['"'] = '"', ['\''] = '\'', ['“'] = '”', ['‘'] = '’', ['「'] = '」', ['『'] = '』',
        };
        var value = (text ?? "").Trim();
        bool changed = true;
        while (changed && value.Length >= 2)
        {
            changed = false;
            if (pairs.TryGetValue(value[0], out var close) && value[^1] == close)
            {
                value = value[1..^1].Trim();
                changed = true;
            }
        }
        return value;
    }

    /// <summary>递归列出文件（跳过 STAGE_PREFIX 前缀目录），上限 limit。</summary>
    public static IEnumerable<string> IterFiles(string root, int limit = 20000)
    {
        int count = 0;
        foreach (var file in SafeWalk(root))
        {
            if (count >= limit) yield break;
            count++;
            yield return file;
        }
    }

    private static IEnumerable<string> SafeWalk(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] dirs;
            string[] files;
            try
            {
                dirs = Directory.GetDirectories(dir);
                files = Directory.GetFiles(dir);
            }
            catch (Exception) { continue; }

            foreach (var f in files) yield return f;

            foreach (var d in dirs)
            {
                var name = System.IO.Path.GetFileName(d);
                if (name.StartsWith(FileOps.StagePrefix, StringComparison.Ordinal)) continue;
                stack.Push(d);
            }
        }
    }

    /// <summary>在一个文件夹里（含子文件夹）找出所有压缩包。</summary>
    public static List<string> CollectArchives(string folder, int limit = 20000)
    {
        var found = new List<string>();
        var root = folder;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0 && found.Count < limit)
        {
            var dir = stack.Pop();
            string[] dirs, files;
            try { dirs = Directory.GetDirectories(dir); files = Directory.GetFiles(dir); }
            catch (Exception) { continue; }

            // 同目录编号同名统计
            var stemCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in files)
            {
                var info = VolumeDetect.SplitVolumeInfo(name);
                if (info != null)
                    stemCounts[info.Value.stem] = stemCounts.GetValueOrDefault(info.Value.stem) + 1;
            }

            foreach (var name in files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var ext = System.IO.Path.GetExtension(name).ToLowerInvariant();
                if (FileTypes.ArchiveExts.Contains(ext))
                {
                    found.Add(name);
                }
                else
                {
                    var info = VolumeDetect.SplitVolumeInfo(name);
                    if (info != null && stemCounts.GetValueOrDefault(info.Value.stem) >= 2 && HeaderIsArchive(name))
                        found.Add(name);
                }
                if (found.Count >= limit) return found;
            }

            foreach (var d in dirs)
                if (!System.IO.Path.GetFileName(d).StartsWith(FileOps.StagePrefix, StringComparison.Ordinal))
                    stack.Push(d);
        }
        return found;
    }

    /// <summary>列出拖入文件夹里"要处理"的文件（含子文件夹）。</summary>
    /// [v3.0.5+] 改为"先跨子目录全量收集 → 全局按 stem 统计 → 再过滤"，
    /// 使分散在多个子文件夹、或带伪装后缀（2.7z.003.jpg）的分卷也能被识别收集。
    public static List<string> CollectFolderJobs(string folder, bool includeOthers = false,
        int limit = 20000, IEnumerable<string>? skipExts = null)
    {
        var skip = new HashSet<string>(skipExts ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        // 第一遍：跨所有子目录收集全部文件（排除 stage 临时目录）
        var allFiles = new List<string>();
        var stack = new Stack<string>();
        stack.Push(folder);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] dirs, files;
            try { dirs = Directory.GetDirectories(dir); files = Directory.GetFiles(dir); }
            catch (Exception) { continue; }
            allFiles.AddRange(files);
            foreach (var d in dirs)
                if (!System.IO.Path.GetFileName(d).StartsWith(FileOps.StagePrefix, StringComparison.Ordinal))
                    stack.Push(d);
        }

        // 第二遍：全局（而非单目录）按 stem + 位宽统计，识别跨文件夹分卷组
        var stemCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in allFiles)
        {
            var info = VolumeDetect.SplitVolumeInfo(name);
            if (info != null)
            {
                var key = info.Value.stem.ToLowerInvariant() + "|" + info.Value.number.Length;
                stemCounts[key] = stemCounts.GetValueOrDefault(key) + 1;
            }
        }

        // 第三遍：过滤。分卷只要"同 stem+位宽的组内有 ≥2 卷，且组内至少一卷头部是压缩格式"即收集，
        // 这样非首卷（纯数据、伪装后缀）也能通过所属组被带上。
        var found = new List<string>();
        var groupHasArchiveHeader = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in allFiles)
        {
            var info = VolumeDetect.SplitVolumeInfo(name);
            if (info == null) continue;
            var key = info.Value.stem.ToLowerInvariant() + "|" + info.Value.number.Length;
            if (HeaderIsArchive(name))
                groupHasArchiveHeader[key] = true;
            else if (!groupHasArchiveHeader.ContainsKey(key))
                groupHasArchiveHeader[key] = false;
        }

        foreach (var name in allFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var ext = System.IO.Path.GetExtension(name).ToLowerInvariant();
            if (skip.Contains(ext)) continue;
            if (FileTypes.ArchiveExts.Contains(ext))
            {
                found.Add(name);
            }
            else
            {
                var info = VolumeDetect.SplitVolumeInfo(name);
                if (info != null)
                {
                    var key = info.Value.stem.ToLowerInvariant() + "|" + info.Value.number.Length;
                    bool isVolume = stemCounts.GetValueOrDefault(key) >= 2 &&
                                    groupHasArchiveHeader.GetValueOrDefault(key);
                    if (isVolume) { found.Add(name); continue; }
                }
                if (includeOthers) found.Add(name);
            }
            if (found.Count >= limit) return found;
        }
        return found;
    }

    /// <summary>同一组分卷只保留编号最小的那一卷。</summary>
    public static List<string> PickFirstVolumes(IEnumerable<string> paths)
    {
        var buckets = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var key = VolumeDetect.VolumeGroupKey(path);
            if (key == null) continue;
            if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = new List<string>();
            list.Add(path);
        }

        var drop = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var members in buckets.Values)
        {
            if (members.Count < 2) continue;
            if (!members.Any(HeaderIsArchive)) continue;
            members.Sort((a, b) =>
            {
                var ia = VolumeDetect.SplitVolumeInfo(a);
                var ib = VolumeDetect.SplitVolumeInfo(b);
                var na = ia?.number ?? "";
                var nb = ib?.number ?? "";
                var cmp = string.Compare(na, nb, StringComparison.Ordinal);
                if (cmp != 0) return cmp;
                return string.Compare(System.IO.Path.GetFileName(a), System.IO.Path.GetFileName(b), StringComparison.OrdinalIgnoreCase);
            });
            for (int i = 1; i < members.Count; i++) drop.Add(members[i]);
        }
        return paths.Where(p => !drop.Contains(p)).ToList();
    }
}
