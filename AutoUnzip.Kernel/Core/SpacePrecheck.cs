using System.IO.Compression;
using System.Text.RegularExpressions;

namespace AutoUnzip.Kernel;

/// <summary>
/// [v3.7.7+] 大包磁盘空间预检（第四节任务 5）。
/// 真正创建 <c>.auto_unzip_*</c> 临时目录并启动解压子进程之前，先估算解压后所需空间，
/// 与 stage 所在盘、最终落点所在盘的可用空间比较；明显不足时直接判失败并保留原包。
/// 估算手段按引擎能力与优先级：7z l -slt / Bandizip bz l（均有短超时）或 ZIP 中央目录（零外部进程）。
/// 解析失败 / 超时 / 未知格式 / 无法查询盘余量一律放行，宁可漏拦、绝不误拦原本能解压的包。
/// </summary>
public static class SpacePrecheck
{
    /// <summary>队列行「状态」列覆盖文案。</summary>
    public const string FailStatusLabel = "空间不足";
    /// <summary>外部列表探测的默认超时（毫秒）。</summary>
    public const int DefaultTimeoutMs = 9000;
    /// <summary>安全系数：在解压后大小上留 10% 余量，避免临界值误判。</summary>
    public const double SafetyFactor = 1.10;
    /// <summary>单包估算上限（8 TiB），超出视为异常解析并放行。</summary>
    public const long MaxEstimateBytes = 8L * 1024 * 1024 * 1024 * 1024;
    private const int CacheLimit = 128;

    private static readonly Regex ListErrorRe = new(
        @"^[ \t]*(?:ERRORS?:|Cannot open|Wrong password|Unexpected end of archive|Headers Error|Is not archive)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private static readonly Regex KvRe = new(
        @"^\s*(?<key>[A-Za-z][A-Za-z0-9 _-]*)\s*=\s*(?<val>.*)$",
        RegexOptions.Compiled);

    private static readonly Regex SizeLineRe = new(
        @"^\s*(?<key>Size|Uncompressed)\s*=\s*(?<n>\d+)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Bandizip bz l：日期 时间 4 位属性 解压后大小 压缩后大小 名称（属性位排除汇总行）
    private static readonly Regex BandizipEntryRe = new(
        @"^\s*\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}\s+[ADSHR_]{4}\s+(?<size>\d+)\s+\d+\s+\S",
        RegexOptions.Compiled);

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, long> EstimateCache = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>未命中缓存、真正执行估算的次数（诊断/验证用）。</summary>
    public static long ProbeCount;

    /// <summary>测试注入：按盘根路径返回可用字节数；null 表示未知（放行）。</summary>
    public static Func<string, long?>? DriveFreeSpaceOverride { get; set; }

    /// <summary>测试注入：替代全部外部/内置估算；返回 ok=false 用于验证超时或解析失败时的放行。</summary>
    public static Func<string, int, (bool ok, long bytes, string note)>? UncompressedEstimatorOverride { get; set; }

    public sealed record CheckResult(bool Block, long? NeededBytes, long? FreeBytes, string Message, string Diagnostic);

    /// <summary>清空同包估算缓存（测试与设置变更后使用）。</summary>
    public static void ClearCache()
    {
        lock (CacheLock) EstimateCache.Clear();
    }

    /// <summary>
    /// 预检主入口。stageParent 为 <c>FileOps.MakeStageDir</c> 的父目录；finalDir 为最终落点目录
    /// （到底模式可能是原拖入文件夹，与 stage 可能不同盘）。同盘只查一次。
    /// </summary>
    public static CheckResult Check(string archive, string stageParent, string? finalDir = null,
        IExtractEngine? engine = null, Action<string>? log = null, int timeoutMs = DefaultTimeoutMs)
    {
        string diag;
        if (!TryEstimate(archive, engine, timeoutMs, out var rawBytes, out diag))
        {
            log?.Invoke($"  · 空间预检跳过：{diag}");
            return new CheckResult(false, null, null, "", diag);
        }

        var needed = SafeMultiply(rawBytes, SafetyFactor);
        if (needed <= 0 || needed > MaxEstimateBytes)
        {
            diag = $"估算值超出合理范围（{rawBytes} B），放行继续解压";
            log?.Invoke($"  · 空间预检跳过：{diag}");
            return new CheckResult(false, null, null, "", diag);
        }

        var dirs = new List<string>();
        AddDriveDir(dirs, stageParent);
        AddDriveDir(dirs, finalDir);
        var roots = dirs.Select(DriveRootOf)
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (roots.Count == 0)
        {
            diag = "无法确定目标盘符，放行继续解压";
            log?.Invoke($"  · 空间预检跳过：{diag}");
            return new CheckResult(false, needed, null, "", diag);
        }

        var freeByRoot = new List<(string root, long free)>();
        foreach (var root in roots)
        {
            var free = QueryFreeBytes(root);
            if (free == null)
            {
                diag = $"无法查询 {root} 可用空间，放行继续解压";
                log?.Invoke($"  · 空间预检跳过：{diag}");
                return new CheckResult(false, needed, null, "", diag);
            }
            if (needed > free.Value)
            {
                var msg = $"磁盘空间不足：需要约 {ArchiveSniff.HumanSize(needed)}，"
                        + $"可用 {ArchiveSniff.HumanSize(free.Value)}（{root}）";
                diag = $"原始估算 {rawBytes} B × {SafetyFactor:0.00}，{root} 可用 {free.Value} B";
                log?.Invoke($"  · {msg}（{diag}）");
                return new CheckResult(true, needed, free.Value, msg, diag);
            }
            freeByRoot.Add((root, free.Value));
        }

        diag = $"空间预检通过：需要约 {ArchiveSniff.HumanSize(needed)}；"
             + string.Join("、", freeByRoot.Select(x => $"{x.root} 可用 {ArchiveSniff.HumanSize(x.free)}"));
        log?.Invoke("  · " + diag);
        return new CheckResult(false, needed, freeByRoot.Min(x => x.free), "", diag);
    }

    private static bool TryEstimate(string archive, IExtractEngine? engine, int timeoutMs,
        out long bytes, out string note)
    {
        bytes = 0;
        note = "";
        if (UncompressedEstimatorOverride != null)
        {
            var r = UncompressedEstimatorOverride(archive, timeoutMs);
            bytes = r.bytes;
            note = r.note;
            return r.ok;
        }

        string key;
        try
        {
            var fi = new FileInfo(archive);
            if (!fi.Exists) { note = "压缩包不存在"; return false; }
            key = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{timeoutMs}";
            lock (CacheLock)
            {
                if (EstimateCache.TryGetValue(key, out var cached))
                {
                    bytes = cached;
                    note = "命中同包估算缓存";
                    return true;
                }
            }
        }
        catch (Exception ex) { note = "读取压缩包信息失败：" + ex.Message; return false; }

        if (!EstimateCore(archive, engine, timeoutMs, out bytes, out note)) return false;

        // 只缓存成功估算，避免一次瞬时超时把该包永久排除在预检之外
        lock (CacheLock)
        {
            if (EstimateCache.Count >= CacheLimit) EstimateCache.Clear();
            EstimateCache[key] = bytes;
        }
        return true;
    }

    private static bool EstimateCore(string archive, IExtractEngine? engine, int timeoutMs,
        out long bytes, out string note)
    {
        Interlocked.Increment(ref ProbeCount);
        bytes = 0;
        var notes = new List<string>();

        // 内置引擎：直接读 ZIP 中央目录，零外部进程
        if (engine is BuiltinEngine && TryEstimateZipCentralDirectory(archive, out bytes, out note))
            return true;

        // 首选当前引擎自身的列表探测（7z l -slt / bz l）
        if (engine is IUncompressedSizeProbe probe)
        {
            var r = probe.TryGetUncompressedSize(archive, timeoutMs);
            if (r.ok) { bytes = r.bytes; note = r.note; return true; }
            if (r.note.Length > 0) notes.Add(r.note);
        }

        // 普通 zip 中央目录零进程回退（含外部工具未找到、或自定义引擎场景）
        if (IsPlainZipPath(archive) && TryEstimateZipCentralDirectory(archive, out bytes, out note))
            return true;

        // 外部工具回退：7-Zip → Bandizip，跳过已失败的当前引擎
        var seven = EngineFactory.Find7z();
        if (!string.IsNullOrEmpty(seven) && engine is not SevenZipEngine)
        {
            var r = new SevenZipEngine(seven).TryGetUncompressedSize(archive, timeoutMs);
            if (r.ok) { bytes = r.bytes; note = r.note; return true; }
            if (r.note.Length > 0) notes.Add(r.note);
        }
        var bz = EngineFactory.FindBandizip();
        if (!string.IsNullOrEmpty(bz) && engine is not BandizipEngine)
        {
            var r = new BandizipEngine(bz).TryGetUncompressedSize(archive, timeoutMs);
            if (r.ok) { bytes = r.bytes; note = r.note; return true; }
            if (r.note.Length > 0) notes.Add(r.note);
        }

        note = notes.Count > 0 ? string.Join("；", notes.Distinct()) : "未知格式或无法读取目录列表";
        return false;
    }

    private static bool IsPlainZipPath(string archive) =>
        System.IO.Path.GetExtension(archive).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    /// <summary>读 ZIP Central Directory 的 UncompressedSize 汇总（零外部进程）。</summary>
    public static bool TryEstimateZipCentralDirectory(string archive, out long bytes, out string note)
    {
        bytes = 0;
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            long sum = 0;
            int count = 0;
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                    entry.FullName.EndsWith("\\", StringComparison.Ordinal)) continue;
                var size = entry.Length; // ZipArchiveEntry.Length = 解压后大小（UncompressedSize）
                if (size < 0 || sum > MaxEstimateBytes - size)
                {
                    note = "ZIP 中央目录条目大小无效或超出上限";
                    return false;
                }
                sum += size;
                count++;
            }
            bytes = sum;
            note = $"ZIP 中央目录汇总（{count} 项）";
            return true;
        }
        catch (Exception ex)
        {
            note = "ZIP 中央目录读取失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>解析 7z l -slt（-ba）输出：逐条目 Size / Uncompressed 汇总，兼容独立 Uncompressed 汇总行。</summary>
    public static (bool ok, long bytes, string note) ParseSevenZipSlt(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return (false, 0, "7z l -slt 无输出");
        if (ListErrorRe.IsMatch(output)) return (false, 0, "7z l -slt 报告错误（加密头/缺卷/坏包）");

        long sum = 0;
        long explicitTotal = 0;
        int count = 0;
        string path = "";
        long entrySize = -1;
        bool isEntry = false;
        bool isFolder = false;

        void Flush()
        {
            if (path.Length > 0 && isEntry && !isFolder && entrySize >= 0)
            {
                if (sum > MaxEstimateBytes - entrySize) sum = long.MaxValue;
                else sum += entrySize;
                count++;
            }
            path = "";
            entrySize = -1;
            isEntry = false;
            isFolder = false;
        }

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var sm = SizeLineRe.Match(line);
            if (sm.Success)
            {
                if (!long.TryParse(sm.Groups["n"].Value, out var n)) continue;
                if (path.Length == 0 && sm.Groups["key"].Value.Equals("Uncompressed", StringComparison.OrdinalIgnoreCase))
                    explicitTotal = Math.Max(explicitTotal, n);
                else if (entrySize < 0)
                    entrySize = n;
                continue;
            }
            var kv = KvRe.Match(line);
            if (!kv.Success) continue;
            var key = kv.Groups["key"].Value.Trim();
            var val = kv.Groups["val"].Value.Trim();
            if (key.Equals("Path", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                path = val;
            }
            else if (key.Equals("Folder", StringComparison.OrdinalIgnoreCase) && val == "+")
                isFolder = true;
            else if (key is "Attributes" or "CRC" or "Method" or "Encrypted" or "Packed Size"
                     or "Block" or "Volume Index" or "Folder")
                isEntry = true;
            else if (key.Equals("Type", StringComparison.OrdinalIgnoreCase) && path.Length == 0)
                Flush();
        }
        Flush();

        if (count > 0)
            return sum <= MaxEstimateBytes
                ? (true, sum, $"7z l -slt 解析 {count} 项")
                : (false, 0, "7z l -slt 汇总超出上限");
        if (explicitTotal > 0 && explicitTotal <= MaxEstimateBytes)
            return (true, explicitTotal, "7z l -slt Uncompressed 汇总");
        return (false, 0, "7z l -slt 未解析到有效文件条目");
    }

    /// <summary>解析 Bandizip bz l 输出的 Size 列汇总。</summary>
    public static (bool ok, long bytes, string note) ParseBandizipList(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return (false, 0, "bz l 无输出");
        if (ListErrorRe.IsMatch(output)) return (false, 0, "bz l 报告错误（密码/坏包/缺卷）");

        long sum = 0;
        int count = 0;
        foreach (var raw in output.Split('\n'))
        {
            var m = BandizipEntryRe.Match(raw.TrimEnd('\r'));
            if (!m.Success) continue;
            if (!long.TryParse(m.Groups["size"].Value, out var n)) continue;
            if (sum > MaxEstimateBytes - n)
                return (false, 0, "bz l 汇总超出上限");
            sum += n;
            count++;
        }
        return count > 0
            ? (true, sum, $"bz l 解析 {count} 项")
            : (false, 0, "bz l 未解析到有效文件条目");
    }

    private static long SafeMultiply(long bytes, double factor)
    {
        var v = bytes * factor;
        if (double.IsNaN(v) || double.IsInfinity(v) || v >= 9.0e18) return long.MaxValue;
        return (long)Math.Ceiling(v);
    }

    private static void AddDriveDir(List<string> dirs, string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        try { dirs.Add(System.IO.Path.GetFullPath(dir)); }
        catch (Exception) { }
    }

    private static string DriveRootOf(string dir)
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(dir) ?? "";
            return root.Length > 3
                ? root.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
                : root;
        }
        catch (Exception) { return ""; }
    }

    private static long? QueryFreeBytes(string root)
    {
        if (DriveFreeSpaceOverride != null) return DriveFreeSpaceOverride(root);
        try
        {
            var drive = new DriveInfo(root);
            // 网络盘/未知类型盘的 AvailableFreeSpace 可能恒为 0 或不可靠，放行避免误拦
            if (!drive.IsReady || drive.DriveType is DriveType.Network or DriveType.Unknown) return null;
            return drive.AvailableFreeSpace;
        }
        catch (Exception) { return null; }
    }
}
