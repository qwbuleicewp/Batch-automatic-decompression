using System.IO.Compression;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace AutoUnzip.Kernel;

/// <summary>
/// [v4.1.0] 内存加速扩展路径：用 SharpCompress 解码 7Z / RAR / 加密 ZIP / 分卷（ZIP·TAR·7Z·RAR），
/// 解码字节同样经 RingBufferWriter（6×1MB 环形缓冲 + 独立落盘线程）写入 stage。
/// 未加密包在密码试解前直接走这里；加密包先由 Processor 并行碰撞密码（只做校验），命中后再走这里正式解压。
/// 无法解码（冷门算法/损坏/不支持）时返回 NotApplicable/Failed，由调用方回退原外部引擎流程。
/// </summary>
internal static class SharpMemoryAccel
{
    public static bool IsSupportedKind(string kind) => kind is "zip" or "rar" or "7z" or "tar";

    private static string Label(string kind) => kind switch
    {
        "zip" => "ZIP",
        "rar" => "RAR",
        "7z" => "7Z",
        "tar" => "TAR",
        _ => kind.ToUpperInvariant(),
    };

    private static string LabelOf(string archive)
    {
        try { return Label(ArchiveSniff.SniffKind(archive)); }
        catch (Exception) { return "压缩包"; }
    }

    private static List<FileInfo>? ResolveParts(string archive)
    {
        try
        {
            var group = VolumeDetect.FindVolumeGroup(archive);
            var list = group.Count > 1 ? group : new List<string> { archive };
            var infos = new List<FileInfo>(list.Count);
            foreach (var p in list)
            {
                if (!File.Exists(p)) return null;
                infos.Add(new FileInfo(p));
            }
            return infos.Count > 0 ? infos : null;
        }
        catch (Exception) { return null; }
    }

    private static ReaderOptions Options(string? password)
    {
        var opts = new ReaderOptions { LeaveStreamOpen = false };
        if (!string.IsNullOrEmpty(password)) opts.Password = password;
        return opts;
    }

    private static bool LooksPasswordRelated(Exception ex)
    {
        if (ex is SharpCompress.Common.CryptographicException) return true;
        for (var e = ex; e != null; e = e.InnerException)
        {
            var msg = e.Message ?? "";
            if (msg.Contains("password", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("encrypted", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("密码", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static MemoryAccelResult NeedsPassword(string archive)
    {
        var label = LabelOf(archive);
        return new MemoryAccelResult(MemoryAccelOutcome.NeedsPassword,
            $"检测到加密 {label}，先并行碰撞密码，命中后走内存加速");
    }

    /// <summary>无密码尝试：未加密直接内存加速解压；加密返回 NeedsPassword；不支持/损坏返回 NotApplicable 回退。</summary>
    public static MemoryAccelResult TryExtractNoPassword(string archive, string stage, SettingsStore settings,
        Func<bool> abort, Action<string> log)
    {
        if (!settings.MemAccelEnable) return MemoryAccelExtractor.Skip("设置 mem_accel_enable=false");
        if (abort()) return new MemoryAccelResult(MemoryAccelOutcome.Cancelled, "已中断（暂停）");
        var parts = ResolveParts(archive);
        if (parts == null) return MemoryAccelExtractor.Skip("分卷不完整或文件不存在");

        IArchive arc;
        try
        {
            arc = ArchiveFactory.OpenArchive(parts, Options(null));
        }
        catch (Exception ex) when (LooksPasswordRelated(ex))
        {
            return NeedsPassword(archive);
        }
        catch (Exception ex)
        {
            return MemoryAccelExtractor.Skip("内置解码器无法打开（" + ex.Message + "）");
        }

        using (arc)
        {
            List<IArchiveEntry> entries;
            try
            {
                entries = arc.Entries.ToList();
            }
            catch (Exception ex) when (LooksPasswordRelated(ex))
            {
                return NeedsPassword(archive);
            }
            catch (Exception ex)
            {
                return MemoryAccelExtractor.Skip("读取目录失败（" + ex.Message + "）");
            }
            // [v4.2.0 修订] IsEncrypted / IsDirectory 对损坏包可能惰性枚举再抛异常（如伪造 RAR 头触发
            // SharpCompress 内部 LINQ First 空序列异常），此处必须与读目录一样兜底回退，不能让异常穿透。
            bool encrypted;
            try
            {
                encrypted = arc.IsEncrypted || entries.Any(e => e.IsEncrypted);
            }
            catch (Exception ex)
            {
                return MemoryAccelExtractor.Skip("读取目录失败（" + ex.Message + "）");
            }
            if (encrypted)
                return NeedsPassword(archive);
            return ExtractCore(arc, entries, archive, stage, abort, log, "NoPassword");
        }
    }

    /// <summary>密码命中后的内存加速正式解压。</summary>
    public static MemoryAccelResult TryExtractWithPassword(string archive, string stage, string password,
        SettingsStore settings, Func<bool> abort, Action<string> log)
    {
        if (!settings.MemAccelEnable) return MemoryAccelExtractor.Skip("设置 mem_accel_enable=false");
        if (abort()) return new MemoryAccelResult(MemoryAccelOutcome.Cancelled, "已中断（暂停）");
        var parts = ResolveParts(archive);
        if (parts == null) return MemoryAccelExtractor.Skip("分卷不完整或文件不存在");

        IArchive arc;
        try
        {
            arc = ArchiveFactory.OpenArchive(parts, Options(password));
        }
        catch (Exception ex)
        {
            return MemoryAccelExtractor.Skip("内置解码器打开失败（" + ex.Message + "）");
        }

        using (arc)
        {
            List<IArchiveEntry> entries;
            try
            {
                entries = arc.Entries.ToList();
            }
            catch (Exception ex)
            {
                return MemoryAccelExtractor.Skip("读取目录失败（" + ex.Message + "）");
            }
            return ExtractCore(arc, entries, archive, stage, abort, log, "WithPassword");
        }
    }

    /// <summary>
    /// 并行碰撞阶段的密码校验：只打开压缩包并读第一个加密文件的一小段触发解密校验，不落盘。
    /// 返回 false 表示密码不对或该包无法用内置解码器处理（调用方最终可回退外部引擎）。
    /// </summary>
    public static bool VerifyPassword(string archive, string password, Func<bool> abort)
    {
        if (abort()) return false;
        var parts = ResolveParts(archive);
        if (parts == null) return false;
        try
        {
            using var arc = ArchiveFactory.OpenArchive(parts, Options(password));
            var entries = arc.Entries.ToList();
            IArchiveEntry? target;
            if (arc.IsSolid)
            {
                target = entries.FirstOrDefault(e => !e.IsDirectory && e.Size > 0)
                    ?? entries.FirstOrDefault(e => !e.IsDirectory);
            }
            else
            {
                target = entries.FirstOrDefault(e => !e.IsDirectory && e.IsEncrypted && e.Size > 0)
                    ?? entries.FirstOrDefault(e => !e.IsDirectory && e.Size > 0)
                    ?? entries.FirstOrDefault(e => !e.IsDirectory && e.IsEncrypted)
                    ?? entries.FirstOrDefault(e => !e.IsDirectory);
            }
            if (target == null) return true; // 只有目录/空包：打开成功即密码有效（加密头会在 OpenArchive 校验）
            if (abort()) return false;
            using var s = target.OpenEntryStream();
            var buf = new byte[4096];
            int read = s.Read(buf, 0, buf.Length);
            if (read == 0 && target.Size > 0)
            {
                // 个别流首次 Read 可能返回 0，再试一次
                read = s.Read(buf, 0, buf.Length);
            }
            return target.Size <= 0 || read > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string EntryName(string? key) => (key ?? "").Trim();

    private static MemoryAccelResult ExtractCore(IArchive arc, List<IArchiveEntry> entries, string archive,
        string stage, Func<bool> abort, Action<string> log, string modeTag)
    {
        long total = 0;
        var files = new List<(IArchiveEntry Entry, string Name)>();
        var dirs = new List<string>();
        foreach (var e in entries)
        {
            var raw = EntryName(e.Key);
            if (raw.Length == 0) continue;
            var isDir = e.IsDirectory || raw.EndsWith('/') || raw.EndsWith('\\');
            var check = isDir ? raw.TrimEnd('/', '\\') : raw;
            if (check.Length == 0) continue;
            var safe = FileOps.SafePathUnder(stage, check);
            if (safe == null)
                return new MemoryAccelResult(MemoryAccelOutcome.UnsafePath,
                    "压缩包含非法路径，已拦截并保留原包");
            if (!string.IsNullOrEmpty(e.LinkTarget))
                return MemoryAccelExtractor.Skip("包含链接条目，交由常规引擎处理");
            if (isDir)
            {
                dirs.Add(check);
                continue;
            }
            var size = e.Size;
            if (size < 0) size = 0;
            if (size > SpacePrecheck.MaxEstimateBytes - total)
                return MemoryAccelExtractor.Skip("解压后大小超出上限");
            total += size;
            files.Add((e, raw));
        }
        if (files.Count == 0)
            return MemoryAccelExtractor.Skip("空包/无文件");

        var admission = MemoryAccelExtractor.EvaluateAdmission(total);
        if (!admission.Allowed)
            return MemoryAccelExtractor.SkipMemoryGate(admission.Reason, total,
                admission.AvailableBytes, admission.ThresholdBytes);
        var avail = admission.AvailableBytes;
        var threshold = admission.ThresholdBytes;

        var kind = arc.Type.ToString();
        var label = kind switch
        {
            "Zip" => "ZIP",
            "Rar" => "RAR",
            "SevenZip" => "7Z",
            "Tar" => "TAR",
            _ => kind.ToUpperInvariant(),
        };
        if (modeTag == "WithPassword") label += "（加密）";
        var blocks = RingBufferWriter.DefaultBlockCount;
        var blockSize = RingBufferWriter.DefaultBlockSize;
        log($"  · 内存加速：{label} 解码，解压后约 {MemoryAccelExtractor.Mb(total)} MB ≤ 可用内存 80%" +
            $"（可用 {MemoryAccelExtractor.Mb(avail)} MB），环形缓冲 {blocks} × {MemoryAccelExtractor.Mb(blockSize)} MB");

        try
        {
            foreach (var d in dirs)
            {
                var safe = FileOps.SafePathUnder(stage, d);
                if (safe != null) Directory.CreateDirectory(safe);
            }
            // [v4.2.5] 顺序流式读取（ExtractAllEntries）：实体包（如加密 7Z）会被 SharpCompress 视为一个整体压缩块，
            // 旧实现逐条目 OpenEntryStream 每条目都从块头重新解码到本条目开头（O(n²)），文件一多就慢到「卡死」。
            // 改用前向 Reader 顺序解一次，边解边写环形缓冲；条目仍按预检计划核对路径/长度/CRC。
            var plan = new Dictionary<string, Queue<(long Size, uint Crc)>>(StringComparer.Ordinal);
            foreach (var (entry, name) in files)
            {
                if (!plan.TryGetValue(name, out var q))
                {
                    q = new Queue<(long, uint)>();
                    plan[name] = q;
                }
                q.Enqueue((entry.Size, unchecked((uint)entry.Crc)));
            }
            using var writer = new RingBufferWriter(stage, blocks, blockSize, abort, null);
            using var reader = arc.ExtractAllEntries();
            int processed = 0;
            while (reader.MoveToNextEntry())
            {
                if (abort()) throw new OperationCanceledException();
                var re = reader.Entry;
                var raw = EntryName(re.Key);
                if (raw.Length == 0) continue;
                if (re.IsDirectory || raw.EndsWith('/') || raw.EndsWith('\\')) continue;
                if (!plan.TryGetValue(raw, out var queue) || queue.Count == 0)
                    throw new InvalidDataException($"解压条目与目录预检不一致：{raw}");
                var expected = queue.Dequeue();
                var id = writer.RegisterEntry(raw);
                using var src = reader.OpenEntryStream();
                var (bytes, crc32) = writer.WriteEntryAsync(id, src, CancellationToken.None)
                    .GetAwaiter().GetResult();
                if (expected.Size >= 0 && bytes != expected.Size)
                    throw new InvalidDataException($"条目长度校验失败：{raw}");
                if (expected.Crc != 0 && expected.Crc != crc32)
                    throw new InvalidDataException($"条目 CRC 校验失败：{raw}");
                processed++;
            }
            if (processed != files.Count)
                throw new InvalidDataException($"解压条目数量与预检不一致（{processed}/{files.Count}）");
            var stats = writer.CompleteAsync(CancellationToken.None).GetAwaiter().GetResult();
            log($"  · 内存加速落盘完成：{stats.FileCount} 个文件，{MemoryAccelExtractor.Mb(stats.TotalBytes)} MB，" +
                $"{stats.BlockWrites} 个块，耗时 {stats.ElapsedMs} ms");
            return new MemoryAccelResult(MemoryAccelOutcome.Success,
                "内存加速解压成功", stats, total, avail, threshold);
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
}
