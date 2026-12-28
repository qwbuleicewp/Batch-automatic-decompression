using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace AutoUnzip.Kernel;

public enum MemoryAccelOutcome
{
    /// <summary>不满足保守条件，完整回退常规外部引擎流程。</summary>
    NotApplicable,
    /// <summary>内存加速解压成功，可进入原有整理/落点流程。</summary>
    Success,
    /// <summary>内存加速中途异常（解码/CRC/落盘），已清理 stage，可回退常规流程。</summary>
    Failed,
    /// <summary>用户暂停/终止，两线程立即退出。</summary>
    Cancelled,
    /// <summary>检测到加密压缩包：先由 Processor 并行碰撞密码，命中后再走内存加速解压。</summary>
    NeedsPassword,
    /// <summary>检测到路径穿越等非法条目，拦截并保原包（不回退可能写出目录外的外部引擎）。</summary>
    UnsafePath,
}

public sealed record MemoryAccelResult(
    MemoryAccelOutcome Outcome,
    string Detail,
    RingBufferStats? Stats = null,
    long? EstimatedBytes = null,
    long? AvailableBytes = null,
    long? ThresholdBytes = null);

/// <summary>
/// [新想法 2 / 运行内存加速解压] 保守准入 + 托管解码直写 RingBuffer。
///
/// 准入条件（全部满足才启用，否则 NotApplicable 完整回退常规流程）：
///  1) 设置 mem_accel_enable = true；
///  2) 普通 .zip / .tar（文件头匹配、非分卷组、无强转伪装）；
///  3) ZIP 中央目录可完整解析：无加密、仅 Store/Deflate、无 ZIP64、条目路径全部合法；
///     TAR 头可完整解析：仅普通文件/目录、路径全部合法；
///  4) 解压后总大小 &gt; 0 且 ≤ 当前空余物理内存 × 80%（GlobalMemoryStatusEx.ullAvailPhys）；
///  5) 本地可随机读 FileStream。
/// </summary>
public static class MemoryAccelExtractor
{
    /// <summary>与 80% 阈值对应的比例常量。</summary>
    public const double AvailableMemoryRatio = 0.80;
    /// <summary>中央目录单次读取上限（64 MiB），避免异常 ZIP 造成大内存分配。</summary>
    private const int MaxCentralDirectoryBytes = 64 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>测试注入：覆盖空余物理内存（字节）；null = 真实 Win32 查询。</summary>
    public static Func<long?>? AvailableMemoryOverride
    {
        get => MemoryStatus.AvailablePhysicalMemoryOverride;
        set => MemoryStatus.AvailablePhysicalMemoryOverride = value;
    }
    /// <summary>测试注入：在解码每个条目时注入异常；返回 null 表示正常。</summary>
    public static Func<string, Exception?>? InjectDecodeError { get; set; }
    /// <summary>测试注入：在落盘每个条目时注入异常；返回 null 表示正常。</summary>
    public static Func<string, Exception?>? InjectWriteError { get; set; }

    /// <summary>
    /// 集中判定内存加速的 80% 内存门槛：解压后总大小 ≤ 可用物理内存 × 80%，
    /// 等价于「空余物理内存 ≥ 1.25 × 解压后总大小」。
    /// availableBytes 为 null 时实时查询 Win32（仍受 AvailableMemoryOverride 注入）。
    /// </summary>
    public static (bool Allowed, long ThresholdBytes, long AvailableBytes, string Reason)
        EvaluateAdmission(long estimatedBytes, long? availableBytes = null)
    {
        var avail = availableBytes ?? MemoryStatus.AvailablePhysicalMemoryBytes();
        if (avail == null || avail.Value <= 0)
            return (false, 0, 0, "无法查询空余物理内存");

        var threshold = (long)(avail.Value * AvailableMemoryRatio);
        double rawRequired = estimatedBytes > 0 ? estimatedBytes / AvailableMemoryRatio : 0;
        var required = rawRequired >= long.MaxValue ? long.MaxValue : (long)Math.Ceiling(rawRequired);
        var note = $"可用 {Mb(avail.Value)} MB（需空余 ≥ 1.25×，即 ≥ {Mb(required)} MB）";
        if (estimatedBytes <= 0)
            return (false, threshold, avail.Value, $"解压后大小未知/为空：{note}");
        if (estimatedBytes > threshold)
            return (false, threshold, avail.Value,
                $"解压后约 {Mb(estimatedBytes)} MB > 可用内存 80%（阈值 {Mb(threshold)} MB），{note}");
        return (true, threshold, avail.Value,
            $"解压后约 {Mb(estimatedBytes)} MB ≤ 可用内存 80%（阈值 {Mb(threshold)} MB），{note}");
    }

    private sealed record ZipEntryInfo(string Name, long Size, uint Crc32, bool IsDirectory, bool IsUnsafe);

    /// <summary>
    /// 尝试对 archive 执行内存加速解压，结果写入 stage 目录。
    /// 本方法不负责删除原包，也不做 PlaceExtracted；由 Processor 统一复用原有后置流程。
    /// </summary>
    public static MemoryAccelResult TryExtract(string archive, string stage, SettingsStore settings,
        Func<bool> abort, Action<string> log)
    {
        if (!settings.MemAccelEnable)
            return Skip("设置 mem_accel_enable=false");

        if (abort()) return new MemoryAccelResult(MemoryAccelOutcome.Cancelled, "已中断（暂停）");

        var ext = Path.GetExtension(archive).ToLowerInvariant();
        var kind = ArchiveSniff.SniffKind(archive);
        if (ext is ".zip" or ".tar" && kind != ext.TrimStart('.'))
            return Skip("文件头与扩展名不匹配（可能是伪装/强转包）");

        bool volume;
        try
        {
            var group = VolumeDetect.FindVolumeGroup(archive);
            volume = group.Count > 1 ||
                !string.Equals(VolumeDetect.ResolveArchivePath(archive), archive, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return Skip("分卷组检测异常"); }

        // 未加密、非分卷的 ZIP / TAR：沿用原生 .NET 解码 + 环形缓冲（路径最成熟、测试覆盖最全）
        if (!volume && ext == ".zip" && kind == "zip")
        {
            if (!TryInspectZip(archive, stage, out var zipEntries, out var estimated, out var note))
            {
                // [v4.1.0] 加密 ZIP 交给 SharpCompress 路径（无密码时返回 NeedsPassword）
                if (note.Contains("加密", StringComparison.Ordinal))
                    return SharpMemoryAccel.TryExtractNoPassword(archive, stage, settings, abort, log);
                return Skip("ZIP 中央目录不可靠：" + note);
            }
            if (zipEntries.Any(e => e.IsUnsafe))
                return new MemoryAccelResult(MemoryAccelOutcome.UnsafePath,
                    "压缩包含非法路径，已拦截并保留原包");
            return ExtractNativeZip(archive, stage, zipEntries, estimated, abort, log);
        }

        if (!volume && ext == ".tar" && kind == "tar")
        {
            if (!TryInspectTar(archive, stage, out var tarEntries, out var estimated, out var note))
                return Skip("TAR 目录不可靠：" + note);
            return ExtractNativeTar(archive, stage, tarEntries, estimated, abort, log);
        }

        // [v4.1.0] 7Z / RAR / 加密 ZIP / ZIP·TAR 分卷：SharpCompress 解码 + 环形缓冲
        if (SharpMemoryAccel.IsSupportedKind(kind))
            return SharpMemoryAccel.TryExtractNoPassword(archive, stage, settings, abort, log);

        return Skip(volume ? "仅支持 ZIP/TAR/7Z/RAR 分卷" : "仅支持 ZIP/TAR/7Z/RAR");
    }

    private static MemoryAccelResult ExtractNativeZip(string archive, string stage, List<ZipEntryInfo> zipEntries,
        long estimated, Func<bool> abort, Action<string> log)
    {
        var admission = EvaluateAdmission(estimated);
        if (!admission.Allowed)
            return SkipMemoryGate(admission.Reason, estimated, admission.AvailableBytes, admission.ThresholdBytes);
        var avail = admission.AvailableBytes;
        var threshold = admission.ThresholdBytes;
        var blocks = RingBufferWriter.DefaultBlockCount;
        var blockSize = RingBufferWriter.DefaultBlockSize;
        log($"  · 内存加速：解压后约 {Mb(estimated)} MB ≤ 可用内存 80%" +
            $"（可用 {Mb(avail)} MB），环形缓冲 {blocks} × {Mb(blockSize)} MB");
        try
        {
            using var writer = new RingBufferWriter(stage, blocks, blockSize, abort, InjectWriteError);
            using var zip = ZipFile.OpenRead(archive);
            for (int i = 0; i < zipEntries.Count; i++)
            {
                var info = zipEntries[i];
                CheckCancelled(abort);
                var decodeErr = InjectDecodeError?.Invoke(info.Name);
                if (decodeErr != null) throw decodeErr;
                var entry = zip.Entries[i];
                if (info.IsDirectory || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                {
                    var dirPath = FileOps.SafePathUnder(stage, info.Name.TrimEnd('/', '\\'));
                    if (dirPath == null)
                        return new MemoryAccelResult(MemoryAccelOutcome.UnsafePath,
                            "压缩包含非法路径，已拦截并保留原包");
                    Directory.CreateDirectory(dirPath);
                    continue;
                }
                if (!string.Equals(entry.FullName, info.Name, StringComparison.Ordinal))
                    throw new InvalidDataException("ZIP 中央目录与条目顺序不一致");

                var id = writer.RegisterEntry(info.Name);
                using var src = entry.Open();
                var (bytes, crc32) = writer.WriteEntryAsync(id, src, CancellationToken.None)
                    .GetAwaiter().GetResult();
                if (bytes != info.Size || crc32 != info.Crc32)
                    throw new InvalidDataException($"条目 CRC/长度校验失败：{info.Name}");
            }
            var stats = writer.CompleteAsync(CancellationToken.None).GetAwaiter().GetResult();
            log($"  · 内存加速落盘完成：{stats.FileCount} 个文件，{Mb(stats.TotalBytes)} MB，" +
                $"{stats.BlockWrites} 个块，耗时 {stats.ElapsedMs} ms");
            return new MemoryAccelResult(MemoryAccelOutcome.Success,
                "内存加速解压成功", stats, estimated, avail, threshold);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref RingBufferWriter.FallbackCount);
            return new MemoryAccelResult(MemoryAccelOutcome.Cancelled, "已中断（暂停）");
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref RingBufferWriter.FallbackCount);
            log($"  ! 内存加速失败：{ex.GetType().Name}: {ex.Message}，回退常规解压流程");
            return new MemoryAccelResult(MemoryAccelOutcome.Failed, ex.Message);
        }
    }

    private static MemoryAccelResult ExtractNativeTar(string archive, string stage, List<(string Name, long Size)> tarEntries,
        long estimated, Func<bool> abort, Action<string> log)
    {
        var admission = EvaluateAdmission(estimated);
        if (!admission.Allowed)
            return SkipMemoryGate(admission.Reason, estimated, admission.AvailableBytes, admission.ThresholdBytes);
        var avail = admission.AvailableBytes;
        var threshold = admission.ThresholdBytes;
        var blocks = RingBufferWriter.DefaultBlockCount;
        var blockSize = RingBufferWriter.DefaultBlockSize;
        log($"  · 内存加速：解压后约 {Mb(estimated)} MB ≤ 可用内存 80%" +
            $"（可用 {Mb(avail)} MB），环形缓冲 {blocks} × {Mb(blockSize)} MB");
        try
        {
            using var writer = new RingBufferWriter(stage, blocks, blockSize, abort, InjectWriteError);
            using var fs = File.OpenRead(archive);
            using var reader = new TarReader(fs);
            int index = 0;
            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) != null)
            {
                CheckCancelled(abort);
                var info = tarEntries[index++];
                var decodeErr = InjectDecodeError?.Invoke(entry.Name);
                if (decodeErr != null) throw decodeErr;
                if (entry.EntryType == TarEntryType.Directory)
                {
                    var dirPath = FileOps.SafePathUnder(stage, entry.Name.TrimEnd('/', '\\'));
                    if (dirPath == null)
                        return new MemoryAccelResult(MemoryAccelOutcome.UnsafePath,
                            "压缩包含非法路径，已拦截并保留原包");
                    Directory.CreateDirectory(dirPath);
                    continue;
                }
                if (entry.EntryType != TarEntryType.RegularFile &&
                    entry.EntryType != TarEntryType.ContiguousFile) continue;
                var id = writer.RegisterEntry(entry.Name);
                using var src = entry.DataStream!;
                var (bytes, _) = writer.WriteEntryAsync(id, src, CancellationToken.None)
                    .GetAwaiter().GetResult();
                if (bytes != info.Size)
                    throw new InvalidDataException($"TAR 条目长度校验失败：{entry.Name}");
            }
            if (index != tarEntries.Count)
                throw new InvalidDataException("TAR 条目数量与预检不一致");
            var stats = writer.CompleteAsync(CancellationToken.None).GetAwaiter().GetResult();
            log($"  · 内存加速落盘完成：{stats.FileCount} 个文件，{Mb(stats.TotalBytes)} MB，" +
                $"{stats.BlockWrites} 个块，耗时 {stats.ElapsedMs} ms");
            return new MemoryAccelResult(MemoryAccelOutcome.Success,
                "内存加速解压成功", stats, estimated, avail, threshold);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref RingBufferWriter.FallbackCount);
            return new MemoryAccelResult(MemoryAccelOutcome.Cancelled, "已中断（暂停）");
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref RingBufferWriter.FallbackCount);
            log($"  ! 内存加速失败：{ex.GetType().Name}: {ex.Message}，回退常规解压流程");
            return new MemoryAccelResult(MemoryAccelOutcome.Failed, ex.Message);
        }
    }

    /// <summary>[v4.1.0] 密码校验（供并行碰撞）：只读第一个加密条目的一小段触发解密校验，不落盘。</summary>
    public static bool VerifyPassword(string archive, string password, Func<bool> abort) =>
        SharpMemoryAccel.VerifyPassword(archive, password, abort);

    /// <summary>[v4.1.0] 密码命中后按「内存加速」正式解压（SharpCompress 解码 + 环形缓冲）。</summary>
    public static MemoryAccelResult TryExtractWithPassword(string archive, string stage, string password,
        SettingsStore settings, Func<bool> abort, Action<string> log) =>
        SharpMemoryAccel.TryExtractWithPassword(archive, stage, password, settings, abort, log);

    private static void CheckCancelled(Func<bool> abort)
    {
        if (abort()) throw new OperationCanceledException();
    }

    /// <summary>格式/加密/分卷/ZIP64 等准入条件不满足，完整回退常规流程。</summary>
    internal static MemoryAccelResult Skip(string reason, long? estimated = null,
        long? avail = null, long? threshold = null)
    {
        Interlocked.Increment(ref RingBufferWriter.FallbackCount);
        return new MemoryAccelResult(MemoryAccelOutcome.NotApplicable, reason, null, estimated, avail, threshold);
    }

    /// <summary>80% 内存门槛不满足（总大小超阈值 / 无法查询可用内存），完整回退常规流程。</summary>
    internal static MemoryAccelResult SkipMemoryGate(string reason, long? estimated = null,
        long? avail = null, long? threshold = null)
    {
        Interlocked.Increment(ref RingBufferWriter.FallbackCount);
        return new MemoryAccelResult(MemoryAccelOutcome.NotApplicable, reason, null, estimated, avail, threshold);
    }

    internal static string Mb(long bytes) => $"{(bytes / (1024.0 * 1024.0)):0.##}";

    // ---- ZIP 中央目录预检 ----
    private static bool TryInspectZip(string archive, string stage, out List<ZipEntryInfo> entries,
        out long totalUncompressed, out string note)
    {
        entries = new List<ZipEntryInfo>();
        totalUncompressed = 0;
        note = "";
        try
        {
            using var fs = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (!fs.CanSeek) { note = "流不支持随机读"; return false; }
            long len = fs.Length;
            int tailLen = (int)Math.Min(len, 65557);
            if (tailLen < 22) { note = "文件过短"; return false; }
            fs.Seek(-tailLen, SeekOrigin.End);
            var tail = new byte[tailLen];
            fs.ReadExactly(tail);

            int eocd = -1;
            for (int i = tail.Length - 22; i >= 0; i--)
            {
                if (tail[i] == 0x50 && tail[i + 1] == 0x4b && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
                { eocd = i; break; }
            }
            if (eocd < 0) { note = "找不到 EOCD"; return false; }
            int total = U16(tail, eocd + 10);
            uint cdSize = U32(tail, eocd + 12);
            uint cdOffset = U32(tail, eocd + 16);
            if (total == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF || total == 0)
            { note = "ZIP64 或空目录"; return false; }
            if (cdSize > MaxCentralDirectoryBytes || cdOffset + cdSize > len)
            { note = "中央目录长度异常"; return false; }

            fs.Seek(cdOffset, SeekOrigin.Begin);
            var cd = new byte[cdSize];
            fs.ReadExactly(cd);

            int pos = 0;
            for (int i = 0; i < total; i++)
            {
                if (pos + 46 > cd.Length || U32(cd, pos) != 0x02014b50)
                { note = "中央目录签名异常"; return false; }
                ushort flags = U16(cd, pos + 8);
                ushort method = U16(cd, pos + 10);
                uint crc = U32(cd, pos + 16);
                uint compSize = U32(cd, pos + 20);
                uint uncompSize = U32(cd, pos + 24);
                ushort nameLen = U16(cd, pos + 28);
                ushort extraLen = U16(cd, pos + 30);
                ushort commentLen = U16(cd, pos + 32);
                uint localOffset = U32(cd, pos + 42);
                if (pos + 46 + nameLen + extraLen + commentLen > cd.Length)
                { note = "中央目录条目越界"; return false; }
                var name = StrictUtf8.GetString(cd, pos + 46, nameLen);
                pos += 46 + nameLen + extraLen + commentLen;

                // 加密 / 强加密 / 中央目录加密 / ZIP64 / 不支持算法 → 保守回退常规流程
                if ((flags & 0x0001) != 0 || (flags & 0x0040) != 0 || (flags & 0x2000) != 0)
                { note = "加密条目"; return false; }
                if (method is not (0 or 8)) { note = $"不支持的压缩方法 {method}"; return false; }
                if (compSize == 0xFFFFFFFF || uncompSize == 0xFFFFFFFF || localOffset == 0xFFFFFFFF)
                { note = "ZIP64 条目"; return false; }
                if (uncompSize > SpacePrecheck.MaxEstimateBytes - totalUncompressed)
                { note = "解压后大小超出上限"; return false; }

                bool isDir = name.EndsWith('/') || name.EndsWith('\\');
                var checkName = isDir ? name.TrimEnd('/', '\\') : name;
                bool unsafePath = FileOps.SafePathUnder(stage, checkName) == null;
                entries.Add(new ZipEntryInfo(name, uncompSize, crc, isDir, unsafePath));
                if (!isDir) totalUncompressed += uncompSize;
            }
            if (pos != cd.Length) { note = "中央目录尾部有残留"; return false; }
            note = $"ZIP 中央目录 {total} 项";
            return true;
        }
        catch (Exception ex) { note = ex.Message; return false; }
    }

    // ---- TAR 头预检 ----
    private static bool TryInspectTar(string archive, string stage, out List<(string Name, long Size)> entries,
        out long totalUncompressed, out string note)
    {
        entries = new List<(string, long)>();
        totalUncompressed = 0;
        note = "";
        try
        {
            using var fs = File.OpenRead(archive);
            if (!fs.CanSeek) { note = "流不支持随机读"; return false; }
            using var reader = new TarReader(fs);
            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) != null)
            {
                if (entry.EntryType == TarEntryType.Directory)
                {
                    if (FileOps.SafePathUnder(stage, entry.Name.TrimEnd('/', '\\')) == null)
                    { note = "非法目录路径"; return false; }
                    continue;
                }
                if (entry.EntryType != TarEntryType.RegularFile &&
                    entry.EntryType != TarEntryType.ContiguousFile)
                { note = $"不支持的 TAR 条目类型 {entry.EntryType}"; return false; }
                if (FileOps.SafePathUnder(stage, entry.Name) == null)
                { note = "非法文件路径"; return false; }
                var size = entry.DataStream?.Length ?? -1;
                if (size < 0 || size > SpacePrecheck.MaxEstimateBytes - totalUncompressed)
                { note = "条目长度异常"; return false; }
                totalUncompressed += size;
                entries.Add((entry.Name, size));
            }
            if (entries.Count == 0) { note = "空 TAR"; return false; }
            note = $"TAR 头 {entries.Count} 项";
            return true;
        }
        catch (Exception ex) { note = ex.Message; return false; }
    }

    private static ushort U16(byte[] buf, int off) =>
        (ushort)(buf[off] | (buf[off + 1] << 8));

    private static uint U32(byte[] buf, int off) =>
        (uint)(buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24));
}
