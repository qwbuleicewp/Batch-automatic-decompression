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

    private static readonly string[] EmbedArchiveSignatures =
    {
        "PK\x03\x04", "PK\x05\x06", "PK\x07\x08", "Rar!\x1a\x07", "7z\xbc\xaf\x27\x1c",
    };

    /// <summary>
    /// [v3.6.0+] 粗略判断文件头/尾部是否嵌有压缩包签名（ZIP/RAR/7z），
    /// 供到底模式在调用 restoreab 插件前做廉价预筛，避免对普通图片/文本反复起插件进程。
    /// 扫描文件开头 64KB 与末尾 1MB（restoreab 查找 ZIP EOCD 的范围也是末尾 1MB）。
    /// </summary>
    /// <summary>
    /// [v4.0.9] 全文分块扫描是否含 ZIP/RAR/7z 签名。用于「后缀优先交给 re」时绕过
    /// MayContainArchive 只扫头 64KB + 尾 1MB 的局限：内层是 RAR/7z 且体积较大时，
    /// 其起始签名位于文件中部，尾 1MB 里没有 PK EOCD，会被廉价预筛漏掉。
    /// </summary>
    public static bool ContainsEmbeddedArchiveDeep(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            const int chunk = 1024 * 1024;
            const int overlap = 8;
            var buf = new byte[chunk + overlap];
            int carry = 0;
            while (true)
            {
                int read = fs.Read(buf, carry, chunk);
                if (read <= 0) break;
                int total = carry + read;
                if (Contains(buf.AsSpan(0, total).ToArray(), EmbedArchiveSignatures)) return true;
                carry = Math.Min(overlap, total);
                Buffer.BlockCopy(buf, total - carry, buf, 0, carry);
            }
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool Contains(byte[] data, string[] sigs)
    {
        foreach (var sig in sigs)
            if (Contains(data, sig)) return true;
        return false;
    }

    public static bool MayContainArchive(string path, int tailBytes = 1024 * 1024, int headBytes = 64 * 1024)
    {
        try
        {
            using var fs = File.OpenRead(path);
            long size = fs.Length;
            if (size <= 0) return false;
            int headLen = (int)Math.Min(size, Math.Max(0, headBytes));
            if (headLen > 0)
            {
                var head = new byte[headLen];
                int n = fs.Read(head, 0, headLen);
                if (n > 0)
                {
                    if (n < head.Length) Array.Resize(ref head, n);
                    foreach (var sig in EmbedArchiveSignatures)
                        if (Contains(head, sig)) return true;
                }
            }
            if (size > headLen)
            {
                long start = Math.Max(headLen, size - Math.Max(0, tailBytes));
                long tailLen = size - start;
                if (tailLen > 0 && tailLen <= int.MaxValue)
                {
                    fs.Seek(start, SeekOrigin.Begin);
                    var tail = new byte[(int)tailLen];
                    int total = 0;
                    while (total < tail.Length)
                    {
                        int n = fs.Read(tail, total, tail.Length - total);
                        if (n <= 0) break;
                        total += n;
                    }
                    if (total < tail.Length) Array.Resize(ref tail, total);
                    foreach (var sig in EmbedArchiveSignatures)
                        if (Contains(tail, sig)) return true;
                }
            }
            return false;
        }
        catch (Exception)
        {
            return false;
        }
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

    /// <summary>[v4.2.0] 文件头是压缩格式，或字节定位器发现带前缀的压缩包（copy /b 伪装）。</summary>
    public static bool HeaderIsArchiveOrPrefixed(string path)
    {
        if (HeaderIsArchive(path)) return true;
        try { return PrefixStripLocator.Inspect(path).Matched; }
        catch (Exception) { return false; }
    }

    private static bool IsFirstVolumeNumber(string number) =>
        int.TryParse(number, out var n) && n == 1;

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
                    if (info != null && stemCounts.GetValueOrDefault(info.Value.stem) >= 2
                        && (HeaderIsArchive(name) || (IsFirstVolumeNumber(info.Value.number) && PrefixStripLocator.Inspect(name).Matched)))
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
            if (HeaderIsArchive(name) || (IsFirstVolumeNumber(info.Value.number) && PrefixStripLocator.Inspect(name).Matched))
                groupHasArchiveHeader[key] = true;
            else if (!groupHasArchiveHeader.ContainsKey(key))
                groupHasArchiveHeader[key] = false;
        }

        // [异主干配对] 按 (位宽, 编号) 索引，用于识别「孤立卷存在编号互补的异主干伙伴」
        var byWidthNum = new Dictionary<(int width, int num), List<(string stem, string path)>>();
        foreach (var name in allFiles)
        {
            var i0 = VolumeDetect.SplitVolumeInfo(name);
            if (i0 == null || !int.TryParse(i0.Value.number, out var n0)) continue;
            var k0 = (i0.Value.number.Length, n0);
            if (!byWidthNum.TryGetValue(k0, out var l0)) byWidthNum[k0] = l0 = new List<(string, string)>();
            l0.Add((i0.Value.stem, name));
        }

        // [zip 异主干] 异主干 zip 分卷组证据（编号 1 分卷文件头 + 异主干 .zip 主卷）
        bool hasZipGroup = VolumePrecheck.HasCrossStemZipGroup(allFiles);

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
                    // 仅当同批（拖入文件夹内）存在编号互补、位宽相同、主干不同的伙伴时才收录孤立编号卷，
                    // 避免把 photo.2024.jpg 等普通文件误收进队列；最终是否配对仍由试拼验证决定。
                    if (HasCrossStemComplement(name, info.Value, byWidthNum)) { found.Add(name); continue; }
                }
                // [zip 异主干] .zNN 分卷：存在异主干 zip 分卷组证据时收集（中间分卷文件头可能是续接数据）
                if (hasZipGroup)
                {
                    var zp = VolumePrecheck.Parse(name);
                    if (zp != null && zp.IsZipDisk && zp.Number >= 1) { found.Add(name); continue; }
                }
                if (includeOthers) found.Add(name);
            }
            if (found.Count >= limit) return found;
        }
        return found;
    }

    /// <summary>孤立编号卷是否有编号从 1 连续、位宽相同、主干不同的同批伙伴（且首卷像压缩包）。</summary>
    private static bool HasCrossStemComplement(string name, (string stem, string number, string tail) info,
        Dictionary<(int width, int num), List<(string stem, string path)>> byWidthNum)
    {
        if (!int.TryParse(info.number, out var num) || num < 1 || num > CrossStemVolumeResolver.MaxGroupVolumes)
            return false;
        var width = info.number.Length;
        foreach (var (key, list) in byWidthNum)
        {
            var (w, n) = key;
            if (w != width || n == num || n > CrossStemVolumeResolver.MaxGroupVolumes) continue;
            if (Math.Min(num, n) != 1) continue;
            // 候选链要求 1..max 每个编号都在同批出现，且存在与首卷主干不同的伙伴
            bool continuous = true;
            for (int k = 1; k <= Math.Max(num, n); k++)
                if (!byWidthNum.ContainsKey((width, k))) { continuous = false; break; }
            if (!continuous) continue;
            foreach (var item in list)
            {
                if (string.Equals(item.stem, info.stem, StringComparison.OrdinalIgnoreCase)) continue;
                var leadPath = n == 1 ? item.path : name;
                if (HeaderIsArchive(leadPath) || PrefixStripLocator.Inspect(leadPath).Matched) return true;
            }
        }
        return false;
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
            // [v3.6.6+] 目录优先：同一目录内已成完整组的分卷各自独立保留代表卷，
            //   不因与其它目录同名分卷同 stem 而被误删（正常\(001,002) 与 分开\(001,002) 都要入队）。
            var byDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in members)
            {
                var dir = System.IO.Path.GetDirectoryName(m) ?? "";
                if (!byDir.TryGetValue(dir, out var list)) byDir[dir] = list = new List<string>();
                list.Add(m);
            }
            var pools = new List<List<string>>();
            var incomplete = new List<string>();
            foreach (var (_, local) in byDir)
            {
                if (VolumeDetect.IsCompleteDirectoryGroup(local)) pools.Add(local);
                else incomplete.AddRange(local);
            }
            if (incomplete.Count > 0) pools.Add(incomplete);

            foreach (var pool in pools)
            {
                if (pool.Count < 2 || !pool.Any(HeaderIsArchiveOrPrefixed)) continue;
                pool.Sort((a, b) =>
                {
                    var ia = VolumeDetect.SplitVolumeInfo(a);
                    var ib = VolumeDetect.SplitVolumeInfo(b);
                    var na = ia?.number ?? "";
                    var nb = ib?.number ?? "";
                    var cmp = string.Compare(na, nb, StringComparison.Ordinal);
                    if (cmp != 0) return cmp;
                    return string.Compare(System.IO.Path.GetFileName(a), System.IO.Path.GetFileName(b), StringComparison.OrdinalIgnoreCase);
                });
                for (int i = 1; i < pool.Count; i++) drop.Add(pool[i]);
            }
        }
        return paths.Where(p => !drop.Contains(p)).ToList();
    }
}
