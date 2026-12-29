using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
namespace AutoUnzip.Kernel;
public enum MemoryAccelOutcome
{
    NotApplicable,
    Success,
    Failed,
    Cancelled,
    NeedsPassword,
    UnsafePath,
}
public sealed record MemoryAccelResult(
    MemoryAccelOutcome Outcome,
    string Detail,
    RingBufferStats? Stats = null,
    long? EstimatedBytes = null,
    long? AvailableBytes = null,
    long? ThresholdBytes = null);
public static class MemoryAccelExtractor
{
    public const double AvailableMemoryRatio = 0.80;
    private const int MaxCentralDirectoryBytes = 64 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public static Func<long?>? AvailableMemoryOverride
    {
        get => MemoryStatus.AvailablePhysicalMemoryOverride;
        set => MemoryStatus.AvailablePhysicalMemoryOverride = value;
    }
    public static Func<string, Exception?>? InjectDecodeError { get; set; }
    public static Func<string, Exception?>? InjectWriteError { get; set; }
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
        if (!volume && ext == ".zip" && kind == "zip")
        {
            if (!TryInspectZip(archive, stage, out var zipEntries, out var estimated, out var note))
            {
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
    public static bool VerifyPassword(string archive, string password, Func<bool> abort) =>
        SharpMemoryAccel.VerifyPassword(archive, password, abort);
    public static MemoryAccelResult TryExtractWithPassword(string archive, string stage, string password,
        SettingsStore settings, Func<bool> abort, Action<string> log) =>
        SharpMemoryAccel.TryExtractWithPassword(archive, stage, password, settings, abort, log);
    private static void CheckCancelled(Func<bool> abort)
    {
        if (abort()) throw new OperationCanceledException();
    }
    internal static MemoryAccelResult Skip(string reason, long? estimated = null,
        long? avail = null, long? threshold = null)
    {
        Interlocked.Increment(ref RingBufferWriter.FallbackCount);
        return new MemoryAccelResult(MemoryAccelOutcome.NotApplicable, reason, null, estimated, avail, threshold);
    }
    internal static MemoryAccelResult SkipMemoryGate(string reason, long? estimated = null,
        long? avail = null, long? threshold = null)
    {
        Interlocked.Increment(ref RingBufferWriter.FallbackCount);
        return new MemoryAccelResult(MemoryAccelOutcome.NotApplicable, reason, null, estimated, avail, threshold);
    }
    internal static string Mb(long bytes) => $"{(bytes / (1024.0 * 1024.0)):0.##}";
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
