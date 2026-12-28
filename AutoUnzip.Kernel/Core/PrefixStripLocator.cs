using System.Buffers.Binary;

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
    public string PrefixKind = "";    // 前缀完整文件类型（jpg / png / pdf / mp4 / gif / bmp / webp）
    public bool IsEncrypted;          // ZIP 加密标志（本地头/中央目录 general purpose bit 0）
    public bool Ok => Matched;

    public static PrefixStripResult NoMatch(string reason) =>
        new() { Matched = false, Reason = reason };
}

/// <summary>
/// [v4.2.0] 只读定位器：从字节流中找出真正压缩包（ZIP / 7z / RAR）的起始位置 L。
///   - 原文件全程只读、零改写；不把整个文件读进内存（最多读尾部 1MB + 前缀 ≤ 1MB）。
///   - L=0：普通压缩包（后缀错了/丢了）；L&gt;0：copy /b 类简单前缀伪装。
///   - 校验：ZIP EOCD + 中央目录 + 本地文件头；7z StartHeader CRC + NextHeader 范围/CRC；
///     RAR 主头类型 + 头部 CRC；L&gt;0 时额外要求前缀是完整文件（jpg 以 FF D9 收尾、pdf 含 %%EOF、
///     mp4 含 ftyp+moov 等），并限制前缀上限 1MB，避免误剥普通文件里内嵌的压缩包字节。
/// </summary>
public static class PrefixStripLocator
{
    public const int MaxPrefixBytes = 1024 * 1024;   // 前缀上限 1MB
    public const int HeadScanBytes = 64 * 1024;      // 7z / RAR 头部扫描窗口 64KB
    public const int TailScanBytes = 1024 * 1024;    // ZIP EOCD 尾部扫描窗口 1MB
    private const long MaxNextHeaderCrcBytes = 64L * 1024 * 1024;

    private static readonly byte[] ZipLocalSig = { 0x50, 0x4B, 0x03, 0x04 };
    private static readonly byte[] ZipCentralSig = { 0x50, 0x4B, 0x01, 0x02 };
    private static readonly byte[] ZipEocdSig = { 0x50, 0x4B, 0x05, 0x06 };
    private static readonly byte[] SevenZipSig = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C };
    private static readonly byte[] Rar4Sig = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 };
    private static readonly byte[] Rar5Sig = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 };
    private static readonly byte[] PngSig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] PngIend = { 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };

    public static PrefixStripResult Inspect(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return PrefixStripResult.NoMatch("文件不存在");
            long fileLen;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                fileLen = fs.Length;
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

            if (candidates.Count == 0) return PrefixStripResult.NoMatch("未找到通过校验的 ZIP / 7z / RAR 结构");
            return candidates
                .OrderBy(c => c.Offset)
                .ThenByDescending(c => c.Confidence)
                .First();
        }
        catch (Exception ex)
        {
            return PrefixStripResult.NoMatch("定位异常：" + ex.Message);
        }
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
            long L = pos;
            if (L > MaxPrefixBytes || L + 32 > fileLen) continue;
            var sh = new byte[32];
            if (!ReadAt(fs, L, sh)) continue;
            uint startHeaderCrc = BinaryPrimitives.ReadUInt32LittleEndian(sh.AsSpan(8, 4));
            if (Hashing.Crc32(sh.AsSpan(12, 20)) != startHeaderCrc) continue;
            ulong nextOff = BinaryPrimitives.ReadUInt64LittleEndian(sh.AsSpan(12, 8));
            ulong nextSize = BinaryPrimitives.ReadUInt64LittleEndian(sh.AsSpan(20, 8));
            uint nextCrc = BinaryPrimitives.ReadUInt32LittleEndian(sh.AsSpan(28, 4));
            bool isVolume = VolumeDetect.SplitVolumeInfo(path) != null;
            if (nextSize == 0) continue;
            // 分卷首卷的 NextHeader 在后续卷里，偏移可以大于本卷长度；单文件必须落在本文件内
            if (!isVolume && nextOff > (ulong)fileLen) continue;

            long nextStart;
            bool nextInFile;
            try
            {
                nextStart = checked(L + 32 + (long)nextOff);
                nextInFile = nextStart >= 0 && nextStart <= fileLen && nextSize <= (ulong)(fileLen - nextStart);
            }
            catch (Exception) { continue; }

            double confidence;
            string nextNote;
            if (nextInFile)
            {
                if (nextSize <= (ulong)MaxNextHeaderCrcBytes)
                {
                    if (Crc32File(fs, nextStart, (long)nextSize) != nextCrc) continue;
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
            else continue;

            string prefixKind = "";
            if (L > 0 && !ValidatePrefix(fs, L, out prefixKind)) continue;
            string prefixNote = L > 0 ? $"前缀=完整 {prefixKind}；" : "无前缀；";
            return new PrefixStripResult
            {
                Matched = true,
                Kind = "7z",
                Offset = L,
                BodyLength = fileLen - L,
                Confidence = confidence,
                PrefixKind = prefixKind,
                Reason = $"7z 签名+StartHeader CRC/{nextNote}，L={L}（{prefixNote}包体 {fileLen - L} 字节）",
            };
        }
        return PrefixStripResult.NoMatch("7z 结构校验失败");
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
            long L = pos;
            if (L > MaxPrefixBytes) continue;
            bool ok = rar5 ? ValidateRar5(fs, L, fileLen, out string note) : ValidateRar4(fs, L, fileLen, out note);
            if (!ok) continue;
            string prefixKind = "";
            if (L > 0 && !ValidatePrefix(fs, L, out prefixKind)) continue;
            string prefixNote = L > 0 ? $"前缀=完整 {prefixKind}；" : "无前缀；";
            return new PrefixStripResult
            {
                Matched = true,
                Kind = "rar",
                Offset = L,
                BodyLength = fileLen - L,
                Confidence = L == 0 ? 1.0 : 0.94,
                PrefixKind = prefixKind,
                Reason = $"RAR{(rar5 ? "5" : "4")} {note}，L={L}（{prefixNote}包体 {fileLen - L} 字节）",
            };
        }
        return PrefixStripResult.NoMatch("RAR 结构校验失败");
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

    // ==================== 前缀合理性校验 ====================

    private static bool ValidatePrefix(FileStream fs, long L, out string prefixKind)
    {
        prefixKind = "";
        if (L <= 0) return true;
        if (L > MaxPrefixBytes) return false;
        var buf = new byte[L];
        if (!ReadAt(fs, 0, buf)) return false;

        // JPEG：SOI 开头 + EOI 收尾（部分封面文件 EOI 后还有少量尾随字节，允许最后 4KB 内出现 FFD9）
        if (buf.Length >= 4 && buf[0] == 0xFF && buf[1] == 0xD8)
        {
            bool eoi = buf[^2] == 0xFF && buf[^1] == 0xD9;
            if (!eoi)
            {
                int from = Math.Max(2, buf.Length - 4096);
                for (int i = buf.Length - 2; i >= from; i--)
                    if (buf[i] == 0xFF && buf[i + 1] == 0xD9) { eoi = true; break; }
            }
            if (eoi) { prefixKind = "jpg"; return true; }
        }
        // PNG：签名 + IEND 收尾
        if (buf.Length >= PngSig.Length + PngIend.Length
            && buf.AsSpan(0, PngSig.Length).SequenceEqual(PngSig)
            && buf.AsSpan(buf.Length - PngIend.Length).SequenceEqual(PngIend))
        {
            prefixKind = "png";
            return true;
        }
        // PDF：%PDF- 开头 + 尾部含 %%EOF
        if (StartsWithAscii(buf, "%PDF-") && ContainsAscii(buf, "%%EOF", Math.Max(0, buf.Length - 2048)))
        {
            prefixKind = "pdf";
            return true;
        }
        // MP4 / MOV：ftyp 盒 + 前缀内出现 moov 盒
        if (buf.Length >= 12 && AsciiAt(buf, 4, "ftyp") && ContainsAscii(buf, "moov", 0))
        {
            prefixKind = "mp4";
            return true;
        }
        // GIF：GIF87a/GIF89a 开头 + 0x3B 收尾
        if (buf.Length >= 7 && (StartsWithAscii(buf, "GIF87a") || StartsWithAscii(buf, "GIF89a"))
            && buf[^1] == 0x3B)
        {
            prefixKind = "gif";
            return true;
        }
        // WEBP：RIFF....WEBP 且 RIFF 长度 + 8 == L
        if (buf.Length >= 12 && StartsWithAscii(buf, "RIFF") && AsciiAt(buf, 8, "WEBP")
            && BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4)) + 8L == L)
        {
            prefixKind = "webp";
            return true;
        }
        // BMP：BM 开头且文件头声明大小 == L
        if (buf.Length >= 6 && buf[0] == (byte)'B' && buf[1] == (byte)'M'
            && BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(2, 4)) == L)
        {
            prefixKind = "bmp";
            return true;
        }
        return false;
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

    private static bool ReadAt(FileStream fs, long offset, byte[] buffer)
    {
        try
        {
            if (offset < 0 || offset + buffer.Length > fs.Length) return false;
            fs.Position = offset;
            int total = 0;
            while (total < buffer.Length)
            {
                int n = fs.Read(buffer, total, buffer.Length - total);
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
