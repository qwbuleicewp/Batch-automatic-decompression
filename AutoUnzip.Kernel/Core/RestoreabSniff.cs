using System.IO;

namespace AutoUnzip.Kernel;

/// <summary>
/// [v4.1.5] RE（restoreab / merge_ab）合并文件识别：按格式特征只读判断，不依赖文件名后缀。
/// 与 mod/restoreab/adapter.py 的 detect/reveal 结构判定保持一致：
///   · A 层文件头是 PDF（%PDF-）或常见图片（jpg/png/gif/bmp/tiff/webp/ico）；
///   · B 层是合法 ZIP 容器：文件尾部 1MB 内存在 PK\x05\x06 EOCD，
///     total/cd_size 合理且 EOCD 往前 cd_size 字节处是 PK\x01\x02 中央目录签名
///     （偏移可为绝对/相对/混合，由插件按切片或物理重建还原）；
///   · 或 A 层之后嵌有 RAR / 7z 容器签名（旧版 PDF/图片 + 尾部容器拼接）。
/// </summary>
public static class RestoreabSniff
{
    private const int HeadSample = 560;
    private const int TailSearchBytes = 1024 * 1024 + 22;

    private static readonly HashSet<string> FrontKinds = new(StringComparer.Ordinal)
    {
        "pdf", "jpg", "png", "gif", "bmp", "tiff", "webp", "ico",
    };

    private static readonly byte[] SigEocd = { 0x50, 0x4B, 0x05, 0x06 };
    private static readonly byte[] SigCd = { 0x50, 0x4B, 0x01, 0x02 };
    private static readonly byte[] SigRar = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07 };
    private static readonly byte[] Sig7z = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C };

    public sealed record Info(bool Matched, string FrontKind, string ContainerKind, string Reason);

    public static bool IsMergedArchive(string path, bool deepForImages = false) =>
        Inspect(path, deepForImages).Matched;

    /// <summary>
    /// 检查文件是否为 RE 合并文件。deepForImages=false 时图片前缀只做尾部 ZIP 快速判定
    /// （避免对普通照片做全盘扫描）；PDF 前缀始终允许深扫 RAR/7z 尾部容器。
    /// </summary>
    public static Info Inspect(string path, bool deepForImages = false)
    {
        try
        {
            if (!File.Exists(path)) return Fail("文件不存在");
            long size = new FileInfo(path).Length;
            if (size < 22) return Fail("文件过短");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            int headLen = (int)Math.Min(HeadSample, size);
            var head = new byte[headLen];
            if (ReadFull(fs, head, headLen) != headLen) return Fail("读取文件头失败");

            var front = ApateSniff.HeadKind(head);
            if (!FrontKinds.Contains(front)) return Fail($"文件头不是 PDF/图片（{front}）");

            if (HasValidZipTail(fs, size, out _))
                return new Info(true, front, "zip", $"前缀 {front} + 合法 ZIP EOCD/中央目录");

            bool deep = front == "pdf" || deepForImages;
            if (deep && ScanRar7z(fs, size, out var kind))
                return new Info(true, front, kind, $"前缀 {front} + {kind} 容器签名");

            return new Info(false, front, "",
                deep ? "未发现内嵌 ZIP/RAR/7z 容器结构" : "未发现内嵌 ZIP 结构");
        }
        catch (Exception ex)
        {
            return Fail("识别失败：" + ex.Message);
        }
    }

    private static bool HasValidZipTail(FileStream fs, long size, out string reason)
    {
        reason = "";
        long tailLen = Math.Min(size, TailSearchBytes);
        if (tailLen < 22) { reason = "文件过短"; return false; }
        fs.Seek(size - tailLen, SeekOrigin.Begin);
        var tail = new byte[(int)tailLen];
        if (ReadFull(fs, tail, tail.Length) != tail.Length) { reason = "读取尾部失败"; return false; }

        for (int i = tail.Length - 22; i >= 0; i--)
        {
            if (tail[i] != SigEocd[0] || tail[i + 1] != SigEocd[1] ||
                tail[i + 2] != SigEocd[2] || tail[i + 3] != SigEocd[3]) continue;

            ushort total = U16(tail, i + 10);
            uint cdSize = U32(tail, i + 12);
            uint cdOff = U32(tail, i + 16);
            ushort commentLen = U16(tail, i + 20);
            if (total == 0xFFFF || cdSize == 0xFFFFFFFF || cdOff == 0xFFFFFFFF) continue;
            if (total == 0 || cdSize < 46) continue;
            long pos = size - tailLen + i;
            if (pos + 22L + commentLen > size) continue;
            if (cdSize > pos) continue;
            long cdStart = pos - cdSize;
            if (cdStart + 46 > size) continue;

            fs.Seek(cdStart, SeekOrigin.Begin);
            var cdHead = new byte[4];
            if (ReadFull(fs, cdHead, 4) == 4 &&
                cdHead[0] == SigCd[0] && cdHead[1] == SigCd[1] &&
                cdHead[2] == SigCd[2] && cdHead[3] == SigCd[3])
            {
                reason = "ZIP EOCD + 中央目录签名";
                return true;
            }
        }
        reason = "无有效 ZIP 尾部";
        return false;
    }

    private static bool ScanRar7z(FileStream fs, long size, out string kind)
    {
        kind = "";
        if (size <= 0) return false;
        const int chunk = 1024 * 1024;
        const int overlap = 8;
        var buf = new byte[chunk + overlap];
        long pos = 0;
        int carry = 0;
        fs.Seek(0, SeekOrigin.Begin);
        while (pos < size)
        {
            int read = fs.Read(buf, carry, chunk);
            if (read <= 0) break;
            int total = carry + read;
            long baseOffset = pos - carry;
            for (int i = 0; i <= total - Math.Max(SigRar.Length, Sig7z.Length); i++)
            {
                if (baseOffset + i <= 0) continue;
                if (Matches(buf, i, SigRar))
                {
                    kind = "rar";
                    return true;
                }
                if (Matches(buf, i, Sig7z))
                {
                    kind = "7z";
                    return true;
                }
            }
            int keep = Math.Min(overlap, total);
            Buffer.BlockCopy(buf, total - keep, buf, 0, keep);
            pos += read;
            carry = keep;
        }
        return false;
    }

    private static bool Matches(byte[] data, int offset, byte[] sig)
    {
        if (offset < 0 || offset + sig.Length > data.Length) return false;
        for (int i = 0; i < sig.Length; i++)
            if (data[offset + i] != sig[i]) return false;
        return true;
    }

    private static int ReadFull(Stream s, byte[] buf, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static ushort U16(byte[] buf, int off) =>
        (ushort)(buf[off] | (buf[off + 1] << 8));

    private static uint U32(byte[] buf, int off) =>
        (uint)(buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24));

    private static Info Fail(string reason) => new(false, "", "", reason);
}
