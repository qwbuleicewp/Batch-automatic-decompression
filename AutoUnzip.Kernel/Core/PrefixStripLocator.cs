using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace AutoUnzip.Kernel;

/// <summary>[v4.2.0] 只读前缀定位结果：真正压缩包起始偏移 L、压缩包类型与校验说明。</summary>
public sealed class PrefixStripResult
{
    public bool Matched;
    public string Kind = "";          // zip / rar / 7z
    public long Offset;               // L：压缩包起始位置（0 = 无前缀）
    public long BodyLength;           // 文件长度 - L
    public double Confidence;         // 0~1
    public string Reason = "";
    public string PrefixKind = "";    // 前缀完整文件类型（jpg / png / pdf / mp4 / mkv / avi / flv / ts ...）
    public bool IsEncrypted;          // ZIP 加密标志（本地头/中央目录 general purpose bit 0）
    public bool Ok => Matched;

    public static PrefixStripResult NoMatch(string reason) =>
        new() { Matched = false, Reason = reason };
}

/// <summary>
/// [v4.2.0] 只读定位器：从字节流中找出真正压缩包（ZIP / 7z / RAR）的起始位置 L。
///   - 原文件全程只读、零改写；不把整个文件读进内存。
///   - L=0：普通压缩包（后缀错了/丢了）；L&gt;0：copy /b 类简单前缀伪装。
///   - 校验：ZIP EOCD + 中央目录 + 本地文件头；7z StartHeader CRC + NextHeader 范围/CRC；
///     RAR 主头类型 + 头部 CRC；L&gt;0 时额外要求前缀是完整媒体/图片/PDF 文件，避免误剥普通文件里内嵌的压缩包字节。
///   - [v4.2.4] 取消前缀 1MB 上限：真实视频（几百 MB）后拼接压缩包也能识别。
///     前缀校验改为只读头部/尾部样本；ZIP 仍由 EOCD 计算 L（O(1MB)），
///     7z/RAR 拼接在常见视频容器后时用「容器边界推算」直接得到 L（MP4/MOV 逐盒遍历、MKV/WebM EBML 长度、
///     AVI/WAV RIFF 长度、FLV 标签遍历、PNG 块遍历、BMP 头长度），不再全文扫描。
/// </summary>
public static class PrefixStripLocator
{
    public const long MaxPrefixBytes = 1L << 40;     // 前缀实际上限（1TB，仅防异常偏移）
    public const int HeadScanBytes = 64 * 1024;      // 7z / RAR 头部扫描窗口 64KB
    public const int TailScanBytes = 1024 * 1024;    // ZIP EOCD 尾部扫描窗口 1MB
    private const int PrefixHeadBytes = 64 * 1024;   // 前缀校验：头部样本
    private const int PrefixTailBytes = 16 * 1024;   // 前缀校验：尾部样本
    private const long SmallPrefixFullRead = 1024 * 1024;
    private const long MaxNextHeaderCrcBytes = 64L * 1024 * 1024;

    private static readonly byte[] ZipLocalSig = { 0x50, 0x4B, 0x03, 0x04 };
    private static readonly byte[] ZipCentralSig = { 0x50, 0x4B, 0x01, 0x02 };
    private static readonly byte[] ZipEocdSig = { 0x50, 0x4B, 0x05, 0x06 };
    private static readonly byte[] SevenZipSig = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C };
    private static readonly byte[] Rar4Sig = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 };
    private static readonly byte[] Rar5Sig = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 };
    private static readonly byte[] PngSig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] PngIend = { 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };

    // [v4.2.4] Inspect 在到底模式单个文件会被调用多次（Expand / ProcessFile / Processor / Sniff），
    // 缓存按 (路径, 长度, 修改时间) 校验，文件变化后自动失效。
    private static readonly ConcurrentDictionary<string, (long Len, long Ticks, PrefixStripResult Res)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static PrefixStripResult Inspect(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return PrefixStripResult.NoMatch("文件不存在");
            long fileLen;
            long ticks;
            try
            {
                var fi = new FileInfo(path);
                fileLen = fi.Length;
                ticks = fi.LastWriteTimeUtc.Ticks;
            }
            catch (Exception)
            {
                fileLen = 0;
                ticks = 0;
            }
            if (fileLen > 0 && Cache.TryGetValue(path, out var cached)
                && cached.Len == fileLen && cached.Ticks == ticks)
                return cached.Res;

            var res = InspectCore(path, fileLen);
            if (fileLen > 0)
            {
                if (Cache.Count > 512) Cache.Clear();
                Cache[path] = (fileLen, ticks, res);
            }
            return res;
        }
        catch (Exception ex)
        {
            return PrefixStripResult.NoMatch("定位异常：" + ex.Message);
        }
    }

    private static PrefixStripResult InspectCore(string path, long fileLen)
    {
        if (fileLen == 0)
        {
            try
            {
                using var fs0 = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fileLen = fs0.Length;
            }
            catch (Exception)
            {
                return PrefixStripResult.NoMatch("读取文件失败");
            }
        }
        if (fileLen < 22) return PrefixStripResult.NoMatch("文件过短");

        var candidates = new List<PrefixStripResult>();
        try
        {
            var zip = TryZip(path, fileLen);
            if (zip.Matched) candidates.Add(zip);
        }
        catch (Exception) { }
        try
        {
            var sz = Try7z(path, fileLen);
            if (sz.Matched) candidates.Add(sz);
        }
        catch (Exception) { }
        try
        {
            var rar = TryRar(path, fileLen);
            if (rar.Matched) candidates.Add(rar);
        }
        catch (Exception) { }
        // [v4.2.4] 7z/RAR 签名不在头 64KB（视频前缀很大）时：按媒体容器边界推算压缩包起点，再严格校验
        if (candidates.Count == 0)
        {
            try
            {
                var edge = TryContainerEndArchive(path, fileLen);
                if (edge != null) candidates.Add(edge);
            }
            catch (Exception) { }
        }

        if (candidates.Count == 0) return PrefixStripResult.NoMatch("未找到通过校验的 ZIP / 7z / RAR 结构");
        return candidates
            .OrderBy(c => c.Offset)
            .ThenByDescending(c => c.Confidence)
            .First();
    }

    /// <summary>把 source 的 [offset:] 流式复制到 dest（1MB 缓冲，大文件不整读入内存）；原文件只读。</summary>
    public static bool WriteBody(string source, long offset, string dest, Func<bool>? abort, out string error)
    {
        error = "";
        try
        {
            using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (offset < 0 || offset > src.Length)
            {
                error = $"偏移 {offset} 超出文件长度 {src.Length}";
                return false;
            }
            src.Position = offset;
            using (var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[1024 * 1024];
                while (true)
                {
                    if (abort?.Invoke() == true) { error = "已取消"; return false; }
                    int n = src.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    dst.Write(buf, 0, n);
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try { if (File.Exists(dest)) File.Delete(dest); } catch (Exception) { }
            return false;
        }
    }

    // ==================== ZIP ====================

    private static PrefixStripResult TryZip(string path, long fileLen)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int tailLen = (int)Math.Min(fileLen, TailScanBytes);
        long tailStart = fileLen - tailLen;
        var tail = new byte[tailLen];
        if (!ReadAt(fs, tailStart, tail)) return PrefixStripResult.NoMatch("读取 ZIP 尾部失败");

        for (int idx = tailLen - 22; idx >= 0; idx--)
        {
            if (tail[idx] != ZipEocdSig[0] || tail[idx + 1] != ZipEocdSig[1]
                || tail[idx + 2] != ZipEocdSig[2] || tail[idx + 3] != ZipEocdSig[3])
                continue;
            long eocdPos = tailStart + idx;
            int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(idx + 20, 2));
            if (eocdPos + 22 + commentLen != fileLen) continue; // EOCD 必须正好收尾
            int diskNo = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(idx + 4, 2));
            int cdDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(idx + 6, 2));
            int entriesDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(idx + 8, 2));
            int totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(idx + 10, 2));
            uint cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(idx + 12, 4));
            uint cdOff = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(idx + 16, 4));
            if (diskNo != 0 || cdDisk != 0 || entriesDisk != totalEntries) continue;
            if (totalEntries == 0 || cdSize == 0) continue;
            if (totalEntries == 0xFFFF || cdSize == 0xFFFFFFFF || cdOff == 0xFFFFFFFF) continue; // ZIP64 不在此处理

            long cdStart = eocdPos - cdSize;
            if (cdStart < 0) continue;
            long L = cdStart - cdOff;
            if (L < 0 || L > MaxPrefixBytes) continue;

            var sig = new byte[4];
            if (!ReadAt(fs, cdStart, sig) || !sig.AsSpan().SequenceEqual(ZipCentralSig)) continue;
            var cd = new byte[46];
            if (!ReadAt(fs, cdStart, cd) || cdStart + 46 > eocdPos) continue;
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(28, 2));
            int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(30, 2));
            int commentLenCd = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(32, 2));
            uint localOff = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(42, 4));
            if (cdStart + 46L + nameLen + extraLen + commentLenCd > eocdPos) continue;

            long actualLocal = L + localOff;
            if (!ReadAt(fs, actualLocal, sig) || !sig.AsSpan().SequenceEqual(ZipLocalSig)) continue;
            bool encrypted = false;
            try
            {
                var flags2 = new byte[2];
                if (ReadAt(fs, cdStart + 8, flags2))
                    encrypted = (flags2[0] & 0x01) != 0;
                if (!encrypted && ReadAt(fs, actualLocal + 6, flags2))
                    encrypted = (flags2[0] & 0x01) != 0;
            }
            catch (Exception) { }

            string prefixKind = "";
            if (L > 0 && !ValidatePrefix(fs, L, out prefixKind)) continue;
            string prefixNote = L > 0 ? $"前缀=完整 {prefixKind}；" : "无前缀；";
            return new PrefixStripResult
            {
                Matched = true,
                Kind = "zip",
                Offset = L,
                BodyLength = fileLen - L,
                Confidence = L == 0 ? 1.0 : 0.96,
                PrefixKind = prefixKind,
                IsEncrypted = encrypted,
                Reason = $"ZIP EOCD/中央目录/本地头校验通过，L={L}（{prefixNote}中央目录 {totalEntries} 项，包体 {fileLen - L} 字节{(encrypted ? "，加密" : "")}）",
            };
        }
        return PrefixStripResult.NoMatch("ZIP 结构校验失败");
    }

    // ==================== 7z ====================

    private static PrefixStripResult Try7z(string path, long fileLen)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int headLen = (int)Math.Min(fileLen, HeadScanBytes);
        var head = new byte[headLen];
        if (!ReadAt(fs, 0, head)) return PrefixStripResult.NoMatch("读取 7z 头部失败");

        for (int pos = 0; pos + SevenZipSig.Length <= headLen; pos++)
        {
            if (!head.AsSpan(pos, SevenZipSig.Length).SequenceEqual(SevenZipSig)) continue;
            if (TryBuild7z(fs, path, fileLen, pos, out var res)) return res;
        }
        return PrefixStripResult.NoMatch("7z 结构校验失败");
    }

    private static bool TryBuild7z(FileStream fs, string path, long fileLen, long L, out PrefixStripResult result)
    {
        result = null!;
        if (L < 0 || L > MaxPrefixBytes || L + 32 > fileLen) return false;
        var sh = new byte[32];
        if (!ReadAt(fs, L, sh)) return false;
        uint startHeaderCrc = BinaryPrimitives.ReadUInt32LittleEndian(sh.AsSpan(8, 4));
        if (Hashing.Crc32(sh.AsSpan(12, 20)) != startHeaderCrc) return false;
        ulong nextOff = BinaryPrimitives.ReadUInt64LittleEndian(sh.AsSpan(12, 8));
        ulong nextSize = BinaryPrimitives.ReadUInt64LittleEndian(sh.AsSpan(20, 8));
        uint nextCrc = BinaryPrimitives.ReadUInt32LittleEndian(sh.AsSpan(28, 4));
        bool isVolume = VolumeDetect.SplitVolumeInfo(path) != null;
        if (nextSize == 0) return false;
        // 分卷首卷的 NextHeader 在后续卷里，偏移可以大于本卷长度；单文件必须落在本文件内
        if (!isVolume && nextOff > (ulong)fileLen) return false;

        long nextStart;
        bool nextInFile;
        try
        {
            nextStart = checked(L + 32 + (long)nextOff);
            nextInFile = nextStart >= 0 && nextStart <= fileLen && nextSize <= (ulong)(fileLen - nextStart);
        }
        catch (Exception) { return false; }

        double confidence;
        string nextNote;
        if (nextInFile)
        {
            if (nextSize <= (ulong)MaxNextHeaderCrcBytes)
            {
                if (Crc32File(fs, nextStart, (long)nextSize) != nextCrc) return false;
                nextNote = "NextHeader 范围+CRC 通过";
            }
            else nextNote = "NextHeader 超出 CRC 校验上限（仅校验范围）";
            confidence = L == 0 ? 1.0 : 0.97;
        }
        else if (isVolume)
        {
            // 分卷首卷：NextHeader 可能落在后续卷里，本卷只校验 StartHeader CRC
            nextNote = "分卷首卷（NextHeader 在后续卷）";
            confidence = L == 0 ? 0.95 : 0.88;
        }
        else return false;

        string prefixKind = "";
        if (L > 0 && !ValidatePrefix(fs, L, out prefixKind)) return false;
        string prefixNote = L > 0 ? $"前缀=完整 {prefixKind}；" : "无前缀；";
        result = new PrefixStripResult
        {
            Matched = true,
            Kind = "7z",
            Offset = L,
            BodyLength = fileLen - L,
            Confidence = confidence,
            PrefixKind = prefixKind,
            Reason = $"7z 签名+StartHeader CRC/{nextNote}，L={L}（{prefixNote}包体 {fileLen - L} 字节）",
        };
        return true;
    }

    // ==================== RAR ====================

    private static PrefixStripResult TryRar(string path, long fileLen)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int headLen = (int)Math.Min(fileLen, HeadScanBytes);
        var head = new byte[headLen];
        if (!ReadAt(fs, 0, head)) return PrefixStripResult.NoMatch("读取 RAR 头部失败");

        // 收集所有 RAR4 / RAR5 签名位置，按偏移从小到大验证
        var spots = new List<(int pos, bool rar5)>();
        for (int pos = 0; pos < headLen; pos++)
        {
            if (pos + Rar4Sig.Length <= headLen && head.AsSpan(pos, Rar4Sig.Length).SequenceEqual(Rar4Sig))
            {
                spots.Add((pos, false));
                continue;
            }
            if (pos + Rar5Sig.Length <= headLen && head.AsSpan(pos, Rar5Sig.Length).SequenceEqual(Rar5Sig))
                spots.Add((pos, true));
        }
        foreach (var (pos, rar5) in spots)
        {
            if (TryBuildRar(fs, fileLen, pos, rar5, out var res)) return res;
        }
        return PrefixStripResult.NoMatch("RAR 结构校验失败");
    }

    private static bool TryBuildRar(FileStream fs, long fileLen, long L, bool rar5, out PrefixStripResult result)
    {
        result = null!;
        if (L < 0 || L > MaxPrefixBytes) return false;
        bool ok = rar5 ? ValidateRar5(fs, L, fileLen, out string note) : ValidateRar4(fs, L, fileLen, out note);
        if (!ok) return false;
        string prefixKind = "";
        if (L > 0 && !ValidatePrefix(fs, L, out prefixKind)) return false;
        string prefixNote = L > 0 ? $"前缀=完整 {prefixKind}；" : "无前缀；";
        result = new PrefixStripResult
        {
            Matched = true,
            Kind = "rar",
            Offset = L,
            BodyLength = fileLen - L,
            Confidence = L == 0 ? 1.0 : 0.94,
            PrefixKind = prefixKind,
            Reason = $"RAR{(rar5 ? "5" : "4")} {note}，L={L}（{prefixNote}包体 {fileLen - L} 字节）",
        };
        return true;
    }

    private static bool ValidateRar4(FileStream fs, long L, long fileLen, out string note)
    {
        note = "";
        long headerStart = L + Rar4Sig.Length;
        if (headerStart + 7 > fileLen) return false;
        var h = new byte[7];
        if (!ReadAt(fs, headerStart, h)) return false;
        ushort storedCrc = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0, 2));
        byte type = h[2];
        ushort headSize = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(5, 2));
        if (type != 0x73 || headSize < 7 || headerStart + headSize > fileLen) return false;
        var full = new byte[headSize];
        if (!ReadAt(fs, headerStart, full)) return false;
        uint crc = Hashing.Crc32(full.AsSpan(2, headSize - 2));
        if ((ushort)(crc & 0xFFFF) != storedCrc) return false;
        note = "主头类型+头部 CRC16 通过";
        return true;
    }

    private static bool ValidateRar5(FileStream fs, long L, long fileLen, out string note)
    {
        note = "";
        long headerStart = L + Rar5Sig.Length;
        if (headerStart + 6 > fileLen) return false;
        var prefix = new byte[4 + 10];
        if (!ReadAt(fs, headerStart, prefix)) return false;
        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(0, 4));
        long sizeFieldStart = headerStart + 4;
        if (!TryReadVint(fs, sizeFieldStart, fileLen, out ulong headSize, out int sizeFieldLen)) return false;
        if (headSize < 2 || headSize > 1024 * 1024) return false;
        long dataStart = sizeFieldStart + sizeFieldLen;
        long end = dataStart + (long)headSize;
        if (end > fileLen) return false;
        // Header type 紧跟 Header size
        if (!TryReadVint(fs, dataStart, fileLen, out ulong headType, out _)) return false;
        if (headType != 1) return false; // 1 = 主归档头

        // CRC32 覆盖范围按规范从 Header size 字段起，但不同实现/版本对 size 是否含自身有差异，两种都试
        bool crcOk = false;
        if (headSize <= 1024 * 1024)
        {
            var buf = new byte[(int)headSize + sizeFieldLen];
            if (ReadAt(fs, sizeFieldStart, buf))
            {
                crcOk = Hashing.Crc32(buf) == storedCrc;
                if (!crcOk && sizeFieldLen + (long)headSize <= buf.Length)
                    crcOk = Hashing.Crc32(buf.AsSpan(sizeFieldLen, (int)headSize)) == storedCrc;
            }
            if (!crcOk)
            {
                var data = new byte[headSize];
                if (ReadAt(fs, dataStart, data))
                    crcOk = Hashing.Crc32(data) == storedCrc;
            }
        }
        if (!crcOk) return false;
        note = "主归档头类型+头部 CRC32 通过";
        return true;
    }

    private static bool TryReadVint(FileStream fs, long offset, long fileLen, out ulong value, out int length)
    {
        value = 0;
        length = 0;
        var one = new byte[1];
        for (int i = 0; i < 10; i++)
        {
            if (offset + i >= fileLen) return false;
            if (!ReadAt(fs, offset + i, one)) return false;
            byte b = one[0];
            value |= (ulong)(b & 0x7F) << (7 * i);
            length = i + 1;
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }

    // ==================== [v4.2.4] 媒体容器边界推算（7z/RAR 拼接在视频尾部） ====================

    /// <summary>
    /// 逐盒/逐块推算常见媒体容器的自然结尾，若结尾之后紧跟着合法的 7z / RAR 容器则返回定位结果。
    /// 只做 O(盒数) 次小读取，不随文件体积线性扫描，避免对普通大视频造成读盘负担。
    /// </summary>
    private static PrefixStripResult? TryContainerEndArchive(string path, long fileLen)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var head = new byte[(int)Math.Min(fileLen, 64)];
        if (!ReadAt(fs, 0, head)) return null;

        long end = -1;
        try
        {
            if (LooksLikeMp4(head)) end = WalkMp4Boxes(fs, fileLen);
            else if (head.Length >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
                end = WalkMkv(fs, fileLen);
            else if (LooksLikeRiff(head)) end = WalkRiff(fs);
            else if (head.Length >= 4 && head[0] == (byte)'F' && head[1] == (byte)'L' && head[2] == (byte)'V' && head[3] == 0x01)
                end = WalkFlv(fs, fileLen);
            else if (head.Length >= 8 && head.AsSpan(0, 8).SequenceEqual(PngSig)) end = WalkPng(fs, fileLen);
            else if (head.Length >= 6 && head[0] == (byte)'B' && head[1] == (byte)'M')
            {
                long declared = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(2, 4));
                end = declared >= 26 ? declared : -1;
            }
        }
        catch (Exception) { end = -1; }
        if (end <= 0 || end >= fileLen) return null;

        var sig = new byte[8];
        if (!ReadAt(fs, end, sig)) return null;
        bool rar5 = sig.AsSpan(0, Rar5Sig.Length).SequenceEqual(Rar5Sig);
        bool rar4 = !rar5 && sig.AsSpan(0, Rar4Sig.Length).SequenceEqual(Rar4Sig);
        if (sig.AsSpan(0, SevenZipSig.Length).SequenceEqual(SevenZipSig))
        {
            if (TryBuild7z(fs, path, fileLen, end, out var r7)) return r7;
        }
        if (rar5 || rar4)
        {
            if (TryBuildRar(fs, fileLen, end, rar5, out var rr)) return rr;
        }
        return null;
    }

    private static bool LooksLikeMp4(byte[] head) =>
        head.Length >= 12 && head[4] == (byte)'f' && head[5] == (byte)'t' &&
        head[6] == (byte)'y' && head[7] == (byte)'p';

    private static bool LooksLikeRiff(byte[] head) =>
        head.Length >= 12 && head[0] == (byte)'R' && head[1] == (byte)'I' &&
        head[2] == (byte)'F' && head[3] == (byte)'F' &&
        ((head[8] == (byte)'A' && head[9] == (byte)'V' && head[10] == (byte)'I' && head[11] == (byte)' ')
         || (head[8] == (byte)'W' && head[9] == (byte)'A' && head[10] == (byte)'V' && head[11] == (byte)'E'));

    /// <summary>MP4/MOV：从 0 顺序遍历顶层 box，最后一个合法 box 的结尾即视频文件末尾。</summary>
    private static long WalkMp4Boxes(FileStream fs, long fileLen)
    {
        long pos = 0;
        var hdr = new byte[16];
        for (int guard = 0; guard < 100000 && pos + 8 <= fileLen; guard++)
        {
            if (!ReadAt(fs, pos, hdr.AsSpan(0, Math.Min(16, (int)Math.Min(fileLen - pos, 16)))))
                return pos > 0 ? pos : -1;
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
            long size = size32;
            if (size32 == 1)
            {
                if (pos + 16 > fileLen) return pos > 0 ? pos : -1;
                ulong big = BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(8, 8));
                if (big > (ulong)(fileLen - pos)) return pos > 0 ? pos : -1;
                size = (long)big;
            }
            else if (size32 == 0)
            {
                return -1; // 延伸到 EOF，无拼接边界
            }
            if (size < 8 || pos + size > fileLen) return pos > 0 ? pos : -1;
            pos += size;
        }
        return pos;
    }

    /// <summary>MKV/WebM：读 EBML 头 + Segment 长度，Segment 结束处即边界（长度未知时返回 -1）。</summary>
    private static long WalkMkv(FileStream fs, long fileLen)
    {
        long pos = 0;
        var buf = new byte[16];
        // EBML 头元素
        if (!ReadAt(fs, pos, buf.AsSpan(0, 12))) return -1;
        if (!(buf[0] == 0x1A && buf[1] == 0x45 && buf[2] == 0xDF && buf[3] == 0xA3)) return -1;
        if (!TryParseEbmlSize(buf, 4, out ulong ebmlSize, out int ebmlLen, out bool ebmlUnknown) || ebmlUnknown) return -1;
        pos = 4 + ebmlLen + (long)ebmlSize;
        // Segment 元素
        if (pos + 12 > fileLen) return -1;
        if (!ReadAt(fs, pos, buf.AsSpan(0, 12))) return -1;
        if (!(buf[0] == 0x18 && buf[1] == 0x53 && buf[2] == 0x80 && buf[3] == 0x67)) return -1;
        if (!TryParseEbmlSize(buf, 4, out ulong segSize, out int segLen, out bool segUnknown)) return -1;
        if (segUnknown) return -1;
        long end = pos + 4 + segLen + (long)segSize;
        return end <= fileLen ? end : -1;
    }

    private static bool TryParseEbmlSize(byte[] buf, int off, out ulong value, out int length, out bool unknown)
    {
        value = 0;
        length = 0;
        unknown = false;
        if (off >= buf.Length || buf[off] == 0) return false;
        byte first = buf[off];
        int len = 1;
        byte mask = 0x80;
        while (len <= 8 && (first & mask) == 0) { mask >>= 1; len++; }
        if (len > 8 || off + len > buf.Length) return false;
        length = len;
        byte valMask = (byte)(mask - 1);
        ulong v = (ulong)(first & valMask);
        bool allOnes = (first & valMask) == valMask;
        for (int i = 1; i < len; i++)
        {
            if (buf[off + i] != 0xFF) allOnes = false;
            v = (v << 8) | buf[off + i];
        }
        unknown = allOnes;
        value = v;
        return true;
    }

    private static long WalkRiff(FileStream fs)
    {
        var hdr = new byte[8];
        if (!ReadAt(fs, 0, hdr)) return -1;
        long riffSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
        return riffSize + 8;
    }

    private static long WalkFlv(FileStream fs, long fileLen)
    {
        var hdr = new byte[13];
        if (!ReadAt(fs, 0, hdr)) return -1;
        long dataOffset = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(5, 4));
        long pos = dataOffset + 4; // 跳过 PreviousTagSize0
        var tag = new byte[11];
        for (int guard = 0; guard < 2000000 && pos + 11 <= fileLen; guard++)
        {
            if (!ReadAt(fs, pos, tag)) return pos;
            byte type = tag[0];
            if (type != 8 && type != 9 && type != 18) return pos;
            long dataSize = ((long)tag[1] << 16) | ((long)tag[2] << 8) | tag[3];
            long next = pos + 11 + dataSize + 4;
            if (next > fileLen) return pos;
            pos = next;
        }
        return pos < fileLen ? pos : -1;
    }

    private static long WalkPng(FileStream fs, long fileLen)
    {
        long pos = 8;
        var hdr = new byte[8];
        for (int guard = 0; guard < 1000000 && pos + 12 <= fileLen; guard++)
        {
            if (!ReadAt(fs, pos, hdr)) return pos;
            uint len = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
            bool iend = hdr[4] == (byte)'I' && hdr[5] == (byte)'E' && hdr[6] == (byte)'N' && hdr[7] == (byte)'D';
            long next = pos + 12 + len;
            if (next > fileLen) return pos;
            pos = next;
            if (iend) return pos;
        }
        return pos < fileLen ? pos : -1;
    }

    // ==================== 前缀合理性校验 ====================

    /// <summary>
    /// [v4.2.4] 前缀完整性校验：不再整段读入内存，只读头部 64KB + 尾部 16KB 样本
    /// （MP4 在 1MB 内的小前缀仍全文找 moov，大前缀以 ftyp 盒为准，避免对大视频全量读）。
    /// </summary>
    private static bool ValidatePrefix(FileStream fs, long L, out string prefixKind)
    {
        prefixKind = "";
        if (L <= 0) return true;
        if (L > MaxPrefixBytes) return false;
        int headLen = (int)Math.Min(L, PrefixHeadBytes);
        var head = new byte[headLen];
        if (!ReadAt(fs, 0, head)) return false;
        int tailLen = (int)Math.Min(L, PrefixTailBytes);
        var tail = new byte[tailLen];
        if (!ReadAt(fs, L - tailLen, tail)) return false;

        // JPEG：SOI 开头 + EOI 收尾（部分封面文件 EOI 后还有少量尾随字节，允许最后 4KB 内出现 FFD9）
        if (headLen >= 4 && head[0] == 0xFF && head[1] == 0xD8)
        {
            bool eoi = tail[^2] == 0xFF && tail[^1] == 0xD9;
            if (!eoi)
            {
                int from = Math.Max(0, tail.Length - 4096);
                for (int i = tail.Length - 2; i >= from; i--)
                    if (tail[i] == 0xFF && tail[i + 1] == 0xD9) { eoi = true; break; }
            }
            if (eoi) { prefixKind = "jpg"; return true; }
        }
        // PNG：签名 + IEND 收尾
        if (headLen >= PngSig.Length && tailLen >= PngIend.Length
            && head.AsSpan(0, PngSig.Length).SequenceEqual(PngSig)
            && tail.AsSpan(tail.Length - PngIend.Length).SequenceEqual(PngIend))
        {
            prefixKind = "png";
            return true;
        }
        // PDF：%PDF- 开头 + 尾部含 %%EOF
        if (StartsWithAscii(head, "%PDF-") && ContainsAscii(tail, "%%EOF", Math.Max(0, tail.Length - 4096)))
        {
            prefixKind = "pdf";
            return true;
        }
        // MP4 / MOV：ftyp 盒开头；1MB 内小前缀仍要求前缀内出现 moov 盒，大视频前缀以 ftyp 盒为准
        if (Mp4HeadKind(head, out var ftypKind))
        {
            bool hasMoov = ContainsAscii(head, "moov", 0) || ContainsAscii(tail, "moov", 0);
            bool smallOk = hasMoov;
            if (!hasMoov && L <= SmallPrefixFullRead)
            {
                var whole = new byte[(int)L];
                if (ReadAt(fs, 0, whole)) smallOk = ContainsAscii(whole, "moov", 0);
            }
            if (smallOk || L > SmallPrefixFullRead)
            {
                prefixKind = ftypKind;
                return true;
            }
        }
        // GIF：GIF87a/GIF89a 开头 + 0x3B 收尾
        if (headLen >= 7 && (StartsWithAscii(head, "GIF87a") || StartsWithAscii(head, "GIF89a"))
            && tail[^1] == 0x3B)
        {
            prefixKind = "gif";
            return true;
        }
        // WEBP：RIFF....WEBP 且 RIFF 长度 + 8 == L
        if (headLen >= 12 && StartsWithAscii(head, "RIFF") && AsciiAt(head, 8, "WEBP")
            && BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4, 4)) + 8L == L)
        {
            prefixKind = "webp";
            return true;
        }
        // BMP：BM 开头且文件头声明大小 == L
        if (headLen >= 6 && head[0] == (byte)'B' && head[1] == (byte)'M'
            && BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(2, 4)) == L)
        {
            prefixKind = "bmp";
            return true;
        }
        // AVI / WAV：RIFF 长度 + 8 == L
        if (headLen >= 12 && StartsWithAscii(head, "RIFF")
            && BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4, 4)) + 8L == L)
        {
            if (AsciiAt(head, 8, "AVI ")) { prefixKind = "avi"; return true; }
            if (AsciiAt(head, 8, "WAVE")) { prefixKind = "wav"; return true; }
        }
        // MKV / WebM：EBML 头
        if (headLen >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
        {
            prefixKind = ContainsAscii(head, "webm", 0) ? "webm" : "mkv";
            return true;
        }
        // FLV
        if (headLen >= 4 && head[0] == (byte)'F' && head[1] == (byte)'L' && head[2] == (byte)'V' && head[3] == 0x01)
        {
            prefixKind = "flv";
            return true;
        }
        // ASF / WMV
        if (headLen >= 8 && head[0] == 0x30 && head[1] == 0x26 && head[2] == 0xB2 && head[3] == 0x75
            && head[4] == 0x8E && head[5] == 0x66 && head[6] == 0xCF && head[7] == 0x11)
        {
            prefixKind = "wmv";
            return true;
        }
        // MPEG-TS：连续 3 个 188 字节同步字节 0x47
        if (headLen >= 188 * 3 && head[0] == 0x47 && head[188] == 0x47 && head[376] == 0x47)
        {
            prefixKind = "ts";
            return true;
        }
        // MPEG-PS
        if (headLen >= 4 && head[0] == 0x00 && head[1] == 0x00 && head[2] == 0x01 && head[3] == 0xBA)
        {
            prefixKind = "mpg";
            return true;
        }
        // RealMedia
        if (headLen >= 4 && StartsWithAscii(head, ".RMF"))
        {
            prefixKind = "rm";
            return true;
        }
        // 音频：FLAC / OGG / MP3
        if (headLen >= 4 && StartsWithAscii(head, "fLaC")) { prefixKind = "flac"; return true; }
        if (headLen >= 4 && StartsWithAscii(head, "OggS")) { prefixKind = "ogg"; return true; }
        if (headLen >= 3 && (StartsWithAscii(head, "ID3") || (head[0] == 0xFF && (head[1] & 0xE0) == 0xE0)))
        {
            prefixKind = "mp3";
            return true;
        }
        return false;
    }

    private static bool Mp4HeadKind(byte[] head, out string kind)
    {
        kind = "";
        if (head.Length < 12 || !AsciiAt(head, 4, "ftyp")) return false;
        int box = (head[0] << 24) | (head[1] << 16) | (head[2] << 8) | head[3];
        if (box < 8 || box > 4096 || head[8] < 0x20 || head[11] < 0x20) return false;
        kind = head[8] == (byte)'q' && head[9] == (byte)'t' ? "mov" : "mp4";
        return true;
    }

    private static bool StartsWithAscii(byte[] data, string ascii)
    {
        if (data.Length < ascii.Length) return false;
        for (int i = 0; i < ascii.Length; i++)
            if (data[i] != (byte)ascii[i]) return false;
        return true;
    }

    private static bool AsciiAt(byte[] data, int offset, string ascii)
    {
        if (offset < 0 || offset + ascii.Length > data.Length) return false;
        for (int i = 0; i < ascii.Length; i++)
            if (data[offset + i] != (byte)ascii[i]) return false;
        return true;
    }

    private static bool ContainsAscii(byte[] data, string ascii, int start)
    {
        if (ascii.Length == 0) return true;
        int max = data.Length - ascii.Length;
        for (int i = Math.Max(0, start); i <= max; i++)
        {
            bool ok = true;
            for (int j = 0; j < ascii.Length; j++)
                if (data[i + j] != (byte)ascii[j]) { ok = false; break; }
            if (ok) return true;
        }
        return false;
    }

    // ==================== 底层读取 ====================

    private static bool ReadAt(FileStream fs, long offset, byte[] buffer) =>
        ReadAt(fs, offset, buffer.AsSpan());

    private static bool ReadAt(FileStream fs, long offset, Span<byte> buffer)
    {
        try
        {
            if (offset < 0 || offset + buffer.Length > fs.Length) return false;
            fs.Position = offset;
            int total = 0;
            while (total < buffer.Length)
            {
                int n = fs.Read(buffer[total..]);
                if (n <= 0) return false;
                total += n;
            }
            return true;
        }
        catch (Exception) { return false; }
    }

    private static uint Crc32File(FileStream fs, long offset, long count)
    {
        var hasher = new Crc32Hasher();
        var buf = new byte[1024 * 1024];
        fs.Position = offset;
        long remaining = count;
        while (remaining > 0)
        {
            int want = (int)Math.Min(buf.Length, remaining);
            int n = fs.Read(buf, 0, want);
            if (n <= 0) break;
            hasher.Append(buf.AsSpan(0, n));
            remaining -= n;
        }
        return hasher.Finish();
    }
}
