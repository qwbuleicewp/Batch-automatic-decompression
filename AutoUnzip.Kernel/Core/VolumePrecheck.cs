using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace AutoUnzip.Kernel;

/// <summary>
/// [v3.4.0+] 分卷完整性后台预检（第四节任务 4）。
/// 复用 <see cref="VolumeDetect"/> 的识别/分组逻辑，并补齐：
/// 1) 同批拖入文件 / 同目录（含有限深度子目录）补找同组其他分卷；
/// 2) 判断编号是否从 1 连续无缺口，必要时用 7z l 探测真实总卷数，发现缺尾卷；
/// 3) 输出缺失卷号，供队列行直接显示「分卷不完整」而不进入解压。
/// 纯计算 + 只读取文件，不修改任何用户文件，可在线程池安全调用。
/// </summary>
public static class VolumePrecheck
{
    // 与 PasswordRules 的简单图片伪装后缀保持一致：xxx.7z.001.jpg 末尾 .jpg 只是伪装头
    private static readonly HashSet<string> DisguiseImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".jfif",
    };

    private static readonly Regex RarPartRe = new(@"^(?<stem>.+)\.part(?<num>\d{1,4})\.rar$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ZipDiskRe = new(@"^(?<stem>.+)\.z(?<num>\d{2,3})$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // [zip 异主干] zip 主卷：xxx.zip（编号 0，与 .zNN 分卷配套）
    private static readonly Regex ZipMainRe = new(@"^(?<stem>.+)\.zip$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex VolumesRe = new(@"^\s*Volumes\s*=\s*(?<n>\d+)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    /// <summary>单个分卷的解析结果。</summary>
    public sealed record PartInfo(
        string GroupKey,
        string Stem,
        int Number,
        int Width,
        string Path,
        bool IsRarPart = false,
        bool IsZipDisk = false);

    /// <summary>一组分卷的完整性校验结果。</summary>
    public sealed record GroupCheck(
        string Key,
        string Representative,
        List<string> Members,
        List<int> Missing,
        int Width,
        bool IsZipDisk,
        string Stem,
        bool TailMissing,
        string Detail)
    {
        public bool Complete => Missing.Count == 0 && !TailMissing;
    }

    /// <summary>解析文件名是否为已知分卷命名（含 .partN.rar、.zNN、xxx.NNN.ext、图片伪装）。</summary>
    public static PartInfo? Parse(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        if (name.Length == 0) return null;

        var rar = RarPartRe.Match(name);
        if (rar.Success && int.TryParse(rar.Groups["num"].Value, out var rnum))
        {
            var w = rar.Groups["num"].Value.Length;
            var stem = rar.Groups["stem"].Value;
            return new PartInfo($"rar|{stem.ToLowerInvariant()}|{w}", stem, rnum, w, path, IsRarPart: true);
        }

        var zd = ZipDiskRe.Match(name);
        if (zd.Success && int.TryParse(zd.Groups["num"].Value, out var znum))
        {
            var w = zd.Groups["num"].Value.Length;
            var stem = zd.Groups["stem"].Value;
            return new PartInfo($"zdisk|{stem.ToLowerInvariant()}|{w}", stem, znum, w, path, IsZipDisk: true);
        }

        var info = VolumeDetect.SplitVolumeInfo(path);
        if (info == null || !int.TryParse(info.Value.number, out var num)) return null;
        return new PartInfo(
            VolumeDetect.VolumeGroupKey(path) ?? "",
            info.Value.stem,
            num,
            info.Value.number.Length,
            path);
    }

    /// <summary>解析 zip 主卷（xxx.zip）为编号 0 的分卷主卷；非 .zip 返回 null。</summary>
    public static PartInfo? ParseZipMain(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        var m = ZipMainRe.Match(name);
        if (!m.Success) return null;
        var stem = m.Groups["stem"].Value;
        return new PartInfo($"zmain|{stem.ToLowerInvariant()}", stem, 0, 2, path, IsZipDisk: true);
    }

    /// <summary>
    /// [zip 异主干] 把 zip 分卷组成员映射成统一主干后的标准名：主卷 → stem.zip，分卷 → stem.zNN。
    /// 不是 zip 分卷组成员时返回 null。unifiedStem 为统一主干（不带扩展名）。
    /// </summary>
    public static string? ZipVolumeStdName(string path, string unifiedStem)
    {
        var main = ParseZipMain(path);
        if (main != null) return $"{unifiedStem}.zip";
        var part = Parse(path);
        if (part != null && part.IsZipDisk)
            return $"{unifiedStem}.z{part.Number.ToString().PadLeft(part.Width, '0')}";
        return null;
    }

    /// <summary>
    /// [zip 异主干] path 是否为「有同目录异主干分卷同伙」的 zip 主卷候选。
    /// 只在同目录存在编号 1 的 `.zNN` 分卷（文件头是压缩格式）且其主干与本 .zip 不同时才返回 true；
    /// 避免整批拖入时把无关目录/无关普通 .zip 全部拖进分卷预检。
    /// 主卷自身不查文件头：Bandizip 等工具的 zip 分卷主卷开头可能是续接的压缩数据而非 PK。
    /// </summary>
    public static bool IsCrossStemZipMain(string path, IEnumerable<string>? pool,
        IReadOnlyDictionary<string, string[]>? directoryFiles = null)
    {
        var main = ParseZipMain(path);
        if (main == null) return false;
        var dirKey = VolumeDetect.NormalizeDirKey(System.IO.Path.GetDirectoryName(path));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool IsPeer(string f)
        {
            if (string.Equals(f, path, StringComparison.OrdinalIgnoreCase)) return false;
            if (!seen.Add(f)) return false;
            try
            {
                if (!string.Equals(VolumeDetect.NormalizeDirKey(System.IO.Path.GetDirectoryName(f)), dirKey,
                        StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch (Exception) { return false; }
            var p = Parse(f);
            if (p == null || !p.IsZipDisk || p.Number != 1) return false;
            if (string.Equals(p.Stem, main.Stem, StringComparison.OrdinalIgnoreCase)) return false;
            try { return ArchiveSniff.HeaderIsArchive(f); }
            catch (Exception) { return false; }
        }
        if (pool != null)
            foreach (var f in pool)
                if (IsPeer(f)) return true;
        if (directoryFiles != null && directoryFiles.TryGetValue(dirKey, out var cached))
        {
            foreach (var f in cached)
                if (IsPeer(f)) return true;
        }
        return false;
    }

    /// <summary>
    /// [zip 异主干] 同批是否存在「同目录异主干 zip 分卷组」证据：
    /// 编号 1 的 .zNN 分卷文件头是 zip 分卷标记，且同目录存在主干不同的 .zip 主卷。
    /// 中间/末尾分卷（.z02…）文件头可能是续接的压缩数据（非 PK），故只以编号 1 卷的文件头为证据。
    /// </summary>
    public static bool HasCrossStemZipGroup(IEnumerable<string> pool)
    {
        var list = pool.ToList();
        foreach (var f in list)
        {
            var p = Parse(f);
            if (p == null || !p.IsZipDisk || p.Number != 1) continue;
            bool header;
            try { header = ArchiveSniff.HeaderIsArchive(f); }
            catch (Exception) { header = false; }
            if (!header) continue;
            var dirKey = VolumeDetect.NormalizeDirKey(System.IO.Path.GetDirectoryName(f));
            foreach (var m in list)
            {
                if (string.Equals(m, f, StringComparison.OrdinalIgnoreCase)) continue;
                var mm = ParseZipMain(m);
                if (mm == null) continue;
                if (!string.Equals(VolumeDetect.NormalizeDirKey(System.IO.Path.GetDirectoryName(m)), dirKey,
                        StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(mm.Stem, p.Stem, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    /// <summary>[zip 异主干] zip 主卷的预检作用域键（目录 + 主干），与 .zNN 分卷的键区分开。</summary>
    public static string ZipMainScopeKey(string path)
    {
        var main = ParseZipMain(path);
        if (main == null) return "";
        var dirKey = VolumeDetect.NormalizeDirKey(System.IO.Path.GetDirectoryName(path));
        return $"zmain|{dirKey}|{main.Stem.ToLowerInvariant()}";
    }

    /// <summary>
    /// [v4.1.6] 入队去重用的「分卷组作用域键」：
    ///   · 代表卷所在目录自身已是完整连续分卷组 → dir|目录|stem|位宽（不同目录的同名完整分卷组互不冲突，
    ///     如 正常\(001,002) 与 分开\1\(001)+分开\2\(002) 可同时入队）；
    ///   · 目录内不完整、需要跨子目录拼合 → xdir|stem|位宽（沿用跨目录同组语义）。
    /// 与 CheckGroup 的「目录优先」分组口径保持一致。
    /// </summary>
    public static string GroupScopeKey(string path, IEnumerable<string>? pool = null)
    {
        var part = Parse(path);
        if (part == null) return "";
        var dir = Path.GetDirectoryName(path) ?? "";
        var dirKey = VolumeDetect.NormalizeDirKey(dir);
        var sameDir = new List<string>();
        try
        {
            if (Directory.Exists(dir))
                foreach (var f in Directory.GetFiles(dir))
                {
                    var p = Parse(f);
                    if (p != null && p.GroupKey == part.GroupKey) sameDir.Add(f);
                }
        }
        catch (Exception) { }
        if (pool != null)
            foreach (var item in pool)
            {
                var p = Parse(item);
                if (p == null || p.GroupKey != part.GroupKey) continue;
                var itemDir = VolumeDetect.NormalizeDirKey(Path.GetDirectoryName(item));
                if (string.Equals(itemDir, dirKey, StringComparison.OrdinalIgnoreCase) &&
                    !sameDir.Contains(item, StringComparer.OrdinalIgnoreCase))
                    sameDir.Add(item);
            }
        if (!sameDir.Contains(path, StringComparer.OrdinalIgnoreCase)) sameDir.Add(path);
        bool complete = VolumeDetect.IsCompleteDirectoryGroup(sameDir);
        return complete ? $"dir|{dirKey}|{part.GroupKey}" : $"xdir|{part.GroupKey}";
    }

    /// <summary>判断 path 所在的分卷组是否按单一目录自成一组（供非预检分支生成作用域键）。</summary>
    public static string ScopeKeyFromMembers(string path, IEnumerable<string> members)
    {
        var baseKey = Parse(path)?.GroupKey ?? VolumeDetect.VolumeGroupKey(path) ?? "";
        if (baseKey.Length == 0) return "";
        var dirKey = VolumeDetect.NormalizeDirKey(Path.GetDirectoryName(path));
        var list = members.ToList();
        bool sameDirAll = list.Count >= 2 && list.All(m =>
            string.Equals(VolumeDetect.NormalizeDirKey(Path.GetDirectoryName(m)), dirKey, StringComparison.OrdinalIgnoreCase));
        return sameDirAll ? $"dir|{dirKey}|{baseKey}" : $"xdir|{baseKey}";
    }

    /// <summary>
    /// 这段拖入是否需要进入分卷预检（确定不是分卷的普通压缩包直接放行，立即解压，零额外延迟）。
    /// directoryFiles 为同批目录枚举缓存，用于判断 .zip 同目录是否存在异主干 .z01 分卷。
    /// </summary>
    public static bool NeedsPrecheck(string path, IEnumerable<string>? pool = null,
        IReadOnlyDictionary<string, string[]>? directoryFiles = null)
    {
        var part = Parse(path);
        if (part == null)
            // [zip 异主干] .zip 主卷：仅当同目录存在异主干 .zNN 分卷时才进预检（可能构成跨名 zip 分卷组）
            return IsCrossStemZipMain(path, pool, directoryFiles);
        if (part.IsRarPart || part.IsZipDisk) return true;

        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        // xxxx.7z.001 / xxxx.001：末后缀是纯数字（2~3 位肯定为分卷号；4 位需旁证）
        if (ext.Length >= 3 && ext[1..].All(c => c is >= '0' and <= '9'))
        {
            if (part.Width <= 3) return true;
            return (pool != null && HasPeer(part, pool)) || ArchiveSniff.HeaderIsArchiveOrPrefixed(path);
        }
        // xxxx.7z.001.jpg：简单图片伪装 + 三位分卷号（与 PasswordRules 口径一致）
        if (DisguiseImageExts.Contains(ext) && part.Width == 3) return true;

        // 其它尾巴（如 xxxx.001.7z）只有同批存在同组其他卷、或文件头是压缩格式才视为分卷，
        // 避免误伤 photo.2024.jpg / report.2024 等普通文件
        if (pool != null && HasPeer(part, pool)) return true;
        return ArchiveSniff.HeaderIsArchiveOrPrefixed(path);
    }

    private static bool HasPeer(PartInfo part, IEnumerable<string> pool)
    {
        foreach (var item in pool)
        {
            var other = Parse(item);
            if (other != null && other.GroupKey == part.GroupKey && other.Number != part.Number)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 构建补找池：同组代表卷所在目录（含有限深度子目录）+ 同批拖入的所有文件。
    /// 只从 directPaths 推导扫描目录（代表卷所在目录），batchPaths 仅作为同批候选加入，
    /// 避免同批里其它目录的文件把扫描范围扩散到无关目录。
    /// 全程在后台线程调用，带文件数上限，避免大目录卡住。
    /// </summary>
    public static List<string> BuildSearchPool(IEnumerable<string> directPaths,
        IEnumerable<string>? batchPaths = null, int limit = 20000, int maxSubDepth = 3)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirs = new List<string>();
        void AddFile(string p)
        {
            try { if (File.Exists(p)) files.Add(Path.GetFullPath(p)); }
            catch (Exception) { }
        }
        void AddRoot(string p)
        {
            try
            {
                if (!File.Exists(p)) return;
                var full = Path.GetFullPath(p);
                files.Add(full);
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir) && !dirs.Contains(dir, StringComparer.OrdinalIgnoreCase))
                    dirs.Add(dir);
            }
            catch (Exception) { }
        }

        foreach (var p in directPaths) AddRoot(p);
        if (batchPaths != null)
            foreach (var p in batchPaths) AddFile(p);

        // 1) 同目录直接列举（覆盖「拖入部分分卷，其余在同文件夹」）
        foreach (var dir in dirs.ToList())
        {
            if (files.Count >= limit) return files.ToList();
            try
            {
                foreach (var f in Directory.GetFiles(dir)) AddFile(f);
            }
            catch (Exception) { }
        }

        // 2) 有限深度子目录（覆盖「跨子目录分散分卷」），跳过 __stage 临时目录
        var seenDirs = new HashSet<string>(dirs, StringComparer.OrdinalIgnoreCase);
        var frontier = dirs.ToList();
        for (int depth = 1; depth <= maxSubDepth && frontier.Count > 0 && files.Count < limit; depth++)
        {
            var next = new List<string>();
            foreach (var dir in frontier)
            {
                if (files.Count >= limit) break;
                string[] subs;
                try { subs = Directory.GetDirectories(dir); }
                catch (Exception) { continue; }
                foreach (var sub in subs)
                {
                    if (files.Count >= limit) break;
                    var name = Path.GetFileName(sub);
                    if (name.StartsWith(FileOps.StagePrefix, StringComparison.Ordinal)) continue;
                    if (!seenDirs.Add(sub)) continue;
                    next.Add(sub);
                    try
                    {
                        foreach (var f in Directory.GetFiles(sub)) AddFile(f);
                    }
                    catch (Exception) { }
                }
            }
            frontier = next;
        }
        return files.ToList();
    }

    /// <summary>
    /// 检查 representative 所在分卷组的完整性；pool 为同批 + 同目录补找候选。
    /// sevenZipExe 非空时额外用 7z l 探测真实总卷数（可发现「连尾卷都未在磁盘出现」的情况）。
    /// </summary>
    public static GroupCheck CheckGroup(string representative,
        IEnumerable<string> pool, string? sevenZipExe = null)
    {
        var repPart = Parse(representative)
            ?? throw new ArgumentException("不是已知分卷命名", nameof(representative));
        var key = repPart.GroupKey;

        // [v3.6.6+] 目录优先：同目录已自成完整分卷组时，不与其它目录的同名分卷混算，
        //   避免 正常\(001,002) 与 分开\(001,002) 预检时串成一组。
        var repDir = Path.GetDirectoryName(representative) ?? "";
        var sameKey = new List<string>();
        foreach (var p in pool)
        {
            var part0 = Parse(p);
            if (part0 != null && part0.GroupKey == key) sameKey.Add(p);
        }
        var byDir = sameKey.GroupBy(p => Path.GetDirectoryName(p) ?? "", StringComparer.OrdinalIgnoreCase).ToList();
        var completeDirs = byDir.Where(g => VolumeDetect.IsCompleteDirectoryGroup(g)).Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool repDirComplete = completeDirs.Contains(repDir);

        // 同编号优先取同目录 / 同批中先出现的路径
        var members = new Dictionary<int, string>();
        foreach (var p in sameKey)
        {
            var pDir = Path.GetDirectoryName(p) ?? "";
            if (repDirComplete)
            {
                if (!string.Equals(pDir, repDir, StringComparison.OrdinalIgnoreCase)) continue;
            }
            else if (!string.Equals(pDir, repDir, StringComparison.OrdinalIgnoreCase) && completeDirs.Contains(pDir))
            {
                continue;
            }
            var part = Parse(p);
            if (part == null) continue;
            if (members.TryGetValue(part.Number, out var existing))
            {
                bool better = string.Equals(pDir, repDir, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(Path.GetDirectoryName(existing), repDir, StringComparison.OrdinalIgnoreCase);
                if (!better) continue;
            }
            members[part.Number] = p;
        }
        // 兜底：确保代表卷自身 participation
        members.TryAdd(repPart.Number, representative);

        string? zipMainPath = null;
        int startAt = repPart.IsZipDisk ? 0 : 1;
        if (repPart.IsZipDisk)
        {
            var dir = Path.GetDirectoryName(representative) ?? "";
            foreach (var ext in new[] { ".zip", ".7z" })
            {
                var main = Path.Combine(dir, repPart.Stem + ext);
                if (File.Exists(main)) { zipMainPath = main; members[0] = main; break; }
            }
            if (zipMainPath == null)
                foreach (var p in pool)
                {
                    var fn = Path.GetFileNameWithoutExtension(p);
                    if (string.Equals(fn, repPart.Stem, StringComparison.OrdinalIgnoreCase)
                        && Path.GetExtension(p).Equals(".zip", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(p))
                    { zipMainPath = p; members[0] = p; break; }
                }
        }

        var found = members.Keys.OrderBy(n => n).ToList();
        int max = found.Count > 0 ? found.Max() : repPart.Number;
        var missing = new List<int>();
        for (int n = startAt; n <= max; n++)
            if (!members.ContainsKey(n)) missing.Add(n);

        var orderedPaths = found.Select(n => members[n]).ToList();
        string lead = orderedPaths.FirstOrDefault() ?? representative;
        bool tailMissing = false;
        int? expectedTotal = null;

        // 编号连续、且所有卷都在同一目录时才用 7z l 复核总卷数：
        // 1) 有缺口时 7z 打不开，白跑一次进程；
        // 2) 跨子目录分卷由 Processor 拼合到同一目录后再解压，7z 直接查首卷必然报
        //    Unexpected end of archive，不能据此误判为缺卷。
        bool sameDir = orderedPaths.Count > 0 &&
            orderedPaths.All(p => string.Equals(Path.GetDirectoryName(p),
                Path.GetDirectoryName(lead), StringComparison.OrdinalIgnoreCase));
        if (missing.Count == 0 && sameDir && !string.IsNullOrEmpty(sevenZipExe) && File.Exists(sevenZipExe))
        {
            var (volumes, unexpectedEnd) = ProbeExpectedVolumes(lead, sevenZipExe);
            expectedTotal = volumes;
            if (volumes.HasValue && volumes.Value > orderedPaths.Count)
            {
                // 7z 的 Volumes 统计的是总卷数（zip 分卷包含主卷 .zip，编号 0..N-1）
                int firstTail = max + 1;
                int lastTail = repPart.IsZipDisk ? volumes.Value - 1 : volumes.Value;
                for (int n = firstTail; n <= lastTail; n++)
                    if (!members.ContainsKey(n)) missing.Add(n);
            }
            else if (unexpectedEnd)
            {
                // 7z 明确报告「Unexpected end of archive」，但拿不到总卷数：
                // 说明缺少后续分卷（或首卷损坏），不进入解压
                tailMissing = true;
            }
        }

        var sortedMembers = found.Select(n => members[n]).ToList();
        var detail = BuildDetail(repPart, members, missing, tailMissing, expectedTotal);
        return new GroupCheck(key, lead, sortedMembers, missing, repPart.Width,
            repPart.IsZipDisk, repPart.Stem, tailMissing, detail);
    }

    /// <summary>把缺失卷号格式化成中文说明（队列行「说明」列直接显示）。</summary>
    private static string BuildDetail(PartInfo part, Dictionary<int, string> members,
        List<int> missing, bool tailMissing, int? expectedTotal)
    {
        var w = part.Width;
        string Num(int n) => n.ToString().PadLeft(w, '0');
        var prefix = part.IsZipDisk
            ? $"分卷不完整（{part.Stem}.zip / .z{Num(1)}…）："
            : $"分卷不完整（{part.Stem}.{Num(1)}…）：";

        var parts = new List<string>();
        if (missing.Count > 0)
        {
            var names = missing.Select(n => part.IsZipDisk
                ? (n == 0 ? part.Stem + ".zip" : ".z" + Num(n))
                : "." + Num(n)).ToList();
            if (names.Count > 0) parts.Add("缺少 " + string.Join("、", names));
        }
        if (tailMissing) parts.Add("缺少后续分卷（无法读取完整目录）");
        if (parts.Count == 0) return prefix + "分卷不完整";

        var found = members.Keys.OrderBy(n => n).ToList();
        var foundDesc = found.Count > 0
            ? $"已找到 {found.Count} 卷（{Num(found[0])}–{Num(found[^1])}）"
            : "未找到任何分卷";
        var expectDesc = expectedTotal.HasValue ? $"，应为 {expectedTotal.Value} 卷" : "";
        return prefix + string.Join("；", parts) + $"；{foundDesc}{expectDesc}";
    }

    /// <summary>用 7z l 探测分卷总数；返回 (总卷数, 是否 Unexpected end of archive)。</summary>
    private static (int? volumes, bool unexpectedEnd) ProbeExpectedVolumes(string firstVolume, string sevenZipExe)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = sevenZipExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            // 空密码防加密头弹窗卡住；-slt 输出含 Volumes = N
            psi.ArgumentList.Add("l");
            psi.ArgumentList.Add("-slt");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(firstVolume);

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start()) return (null, false);
            proc.StandardInput.Close();
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(6000))
            {
                try { proc.Kill(true); } catch (Exception) { }
                return (null, false);
            }
            var text = outTask.Result + "\n" + errTask.Result;
            var m = VolumesRe.Match(text);
            int? volumes = m.Success && int.TryParse(m.Groups["n"].Value, out var n) ? n : null;
            bool unexpectedEnd = text.IndexOf("Unexpected end of archive", StringComparison.OrdinalIgnoreCase) >= 0;
            return (volumes, unexpectedEnd);
        }
        catch (Exception) { return (null, false); }
    }
}
