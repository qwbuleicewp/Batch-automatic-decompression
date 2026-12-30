using System.IO;
using System.Text;

namespace AutoUnzip.Kernel;

/// <summary>
/// [v3.4.5+] apate 伪装文件识别（只读，算法与 mod/apate_reveal/adapter.py 的 _inspect 保持一致）。
/// 伪装结构：[面具数据 M 字节][原始文件头逆序 L 字节][int32 小端 M]，L = min(M, 原始文件长度)。
/// 需要同时满足：尾部长度标记合理、开头是已知面具文件头、逆序还原出的原始文件头可识别。
/// </summary>
public static class ApateSniff
{
    /// <summary>与上游 apate 的 maximumMaskLength 一致（2147483647 / 7 ≈ 292.6MB）。</summary>
    public const int MaxMaskLength = int.MaxValue / 7;

    private const int HeadSample = 560;   // tar 需要 262 字节
    private const int MaskSample = 64;

    private static readonly HashSet<string> ArchiveKinds = new(StringComparer.Ordinal)
    {
        "zip", "rar", "7z", "gz", "bz2", "xz", "zstd", "cab", "tar",
    };

    private static readonly (byte[] Magic, string Kind)[] Signatures =
    {
        (new byte[] { 0x50, 0x4B, 0x03, 0x04 }, "zip"),
        (new byte[] { 0x50, 0x4B, 0x05, 0x06 }, "zip"),
        (new byte[] { 0x50, 0x4B, 0x07, 0x08 }, "zip"),
        (new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07 }, "rar"),
        (new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }, "7z"),
        (new byte[] { 0x1F, 0x8B }, "gz"),
        (new byte[] { 0x42, 0x5A, 0x68 }, "bz2"),
        (new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 }, "xz"),
        (new byte[] { 0x28, 0xB5, 0x2F, 0xFD }, "zstd"),
        (new byte[] { 0x4D, 0x53, 0x43, 0x46 }, "cab"),
        (new byte[] { 0xFF, 0xD8, 0xFF }, "jpg"),
        (new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "png"),
        (new byte[] { 0x47, 0x49, 0x46, 0x38, 0x37, 0x61 }, "gif"),
        (new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, "gif"),
        (new byte[] { 0x42, 0x4D }, "bmp"),
        (new byte[] { 0x49, 0x49, 0x2A, 0x00 }, "tiff"),
        (new byte[] { 0x4D, 0x4D, 0x00, 0x2A }, "tiff"),
        (new byte[] { 0x00, 0x00, 0x01, 0x00 }, "ico"),
        (new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D }, "pdf"),
        (new byte[] { 0x49, 0x44, 0x33 }, "mp3"),
        (new byte[] { 0x66, 0x4C, 0x61, 0x43 }, "flac"),
        (new byte[] { 0x4F, 0x67, 0x67, 0x53 }, "ogg"),
        (new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }, "mkv"),
        (new byte[] { 0x6D, 0x6F, 0x6F, 0x76 }, "mov"), // [v4.1.5] apate mov 面具头 "moov"（4 字节）
        (new byte[] { 0x46, 0x4C, 0x56 }, "flv"),
        (new byte[] { 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11 }, "wmv"),
        (new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }, "ole"),
        (new byte[] { 0x4D, 0x5A }, "exe"),
        (new byte[] { 0x7F, 0x45, 0x4C, 0x46 }, "elf"),
    };

    public sealed class Info
    {
        public bool Matched { get; init; }
        public int MaskLength { get; init; }
        public long OriginalLength { get; init; }
        public string MaskKind { get; init; } = "";
        public string OriginalKind { get; init; } = "";
        public string Reason { get; init; } = "";
        public bool OriginalIsArchive => Matched && ArchiveKinds.Contains(OriginalKind);
    }

    /// <summary>是否为 apate 伪装文件（只读检测，不修改文件）。</summary>
    public static bool IsApateFile(string path) => Inspect(path).Matched;

    // [v4.1.3] 「压缩包扩展名 + 媒体/图片后缀」双重后缀（如 xxx.7z.mp4、xxx.zip.mp4）：
    // 这类命名 85%+ 是 apate 伪装，即使结构识别失败也应优先尝试 apate 解除伪装。
    private static readonly HashSet<string> ChainArchiveExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".cab",
    };

    private static readonly HashSet<string> ChainOuterExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".m4v", ".ts", ".mpg", ".mpeg", ".webm",
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".pdf", ".mp3", ".wav", ".flac",
    };

    /// <summary>
    /// [v4.1.3] 文件名是否为「压缩包后缀 + 媒体/图片后缀」的双重后缀（如 a.7z.mp4）：大概率是 apate 伪装。
    /// 仅做命名判断，不读文件内容。
    /// </summary>
    public static bool IsArchiveChainDisguise(string path)
    {
        try
        {
            var name = System.IO.Path.GetFileName(path);
            if (string.IsNullOrEmpty(name)) return false;
            int lastDot = name.LastIndexOf('.');
            if (lastDot <= 0) return false;
            var outerExt = name[lastDot..];
            if (!ChainOuterExts.Contains(outerExt)) return false;
            var stem = name[..lastDot];
            int prevDot = stem.LastIndexOf('.');
            if (prevDot < 0) return false;
            var innerExt = stem[prevDot..];
            return ChainArchiveExts.Contains(innerExt) && prevDot > 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// [v4.1.3/4.1.4] 到底模式下应优先尝试 apate 的命名特征：
    ///   ① 压缩包后缀 + 媒体/图片后缀（如 a.7z.mp4、a.zip.mp4）；
    ///   ② 重复媒体/图片后缀链（如 a.mp4.mp4、a.mp4.mp4.mp4，apate 多次伪装常见命名）。
    /// 仅用于到底模式自动判定；插件页不受影响，仍对任意文件通用。
    /// </summary>
    public static bool IsApateSuspectedName(string path)
    {
        try
        {
            if (IsArchiveChainDisguise(path)) return true;
            var name = System.IO.Path.GetFileName(path);
            if (string.IsNullOrEmpty(name)) return false;
            int mediaTrail = 0;
            var cur = name;
            while (true)
            {
                int dot = cur.LastIndexOf('.');
                if (dot <= 0) break;
                var ext = cur[dot..];
                if (!ChainOuterExts.Contains(ext)) break;
                mediaTrail++;
                cur = cur[..dot];
            }
            return mediaTrail >= 2;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// [v4.1.5] 去掉文件名末尾连续的媒体/图片/PDF 伪装后缀（如 a.mp4.mp4.mp4 → a、a.jpg.jpg → a）。
    /// 仅用于 apate 还原后的命名主干推导，不改原文件；至少保留一个非空字符。
    /// </summary>
    public static string StripTrailingDisguiseSuffixes(string name)
    {
        var cur = name ?? "";
        for (int i = 0; i < 8; i++)
        {
            int dot = cur.LastIndexOf('.');
            if (dot <= 0) break;
            var ext = cur[dot..];
            if (!ChainOuterExts.Contains(ext)) break;
            var next = cur[..dot];
            if (next.Length == 0) break;
            cur = next;
        }
        return cur;
    }

    /// <summary>按 apate 伪装结构校验文件；失败时 Reason 说明原因。</summary>
    public static Info Inspect(string path)
    {
        try
        {
            if (!File.Exists(path)) return Fail("文件不存在");
            long size = new FileInfo(path).Length;
            if (size < 9) return Fail("文件太短，不是 apate 伪装文件");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(size - 4, SeekOrigin.Begin);
            var lenBuf = new byte[4];
            if (ReadFull(fs, lenBuf) != 4) return Fail("无法读取尾部长度标记");
            int maskLen = BitConverter.ToInt32(lenBuf, 0);
            if (maskLen < 1 || maskLen > MaxMaskLength || maskLen > size - 5) return Fail("尾部长度标记不合理");
            // [v4.2.8] 真实 apate 面具是完整文件（最短的 mov/jpg 面具也 ≥4 字节）；
            // 仅 1~3 字节的“面具”没有可识别格式，只能靠文本兜底误判。
            // 已实证：Bandizip zip 分卷尾段 1111.zip 恰好以 01 00 00 00 结尾（被读成 maskLen=1），
            // 首字节与逆序末字节又都像单字节文本，被误判成 apate 伪装，导致到底模式把有效分卷主卷当伪装剥壳。
            if (maskLen < 4) return Fail("尾部长度标记过短（<4 字节），不是有效 apate 面具");
            long origLen = size - 4 - maskLen;
            if (origLen < 1) return Fail("尾部长度标记不合理");
            long headLen = Math.Min(maskLen, origLen);
            // 逆序原始头所在区间 [base, base + headLen)：
            //   maskLen <= origLen：[面具 M][剩余原文件][逆序原始头 M][M]  → base = size-4-M
            //   maskLen >  origLen：[面具 M][逆序原始头 origLen][M]        → base = M
            long basePos = maskLen <= origLen ? size - 4 - maskLen : maskLen;
            // 原始头开头在逆序区间末尾：只读末尾 take 字节再反转
            int take = (int)Math.Min(HeadSample, headLen);
            fs.Seek(basePos + headLen - take, SeekOrigin.Begin);
            var tail = new byte[take];
            if (ReadFull(fs, tail) != take) return Fail("文件内容不完整");
            Array.Reverse(tail);
            fs.Seek(0, SeekOrigin.Begin);
            var maskHead = new byte[Math.Min(MaskSample, maskLen)];
            if (ReadFull(fs, maskHead) != maskHead.Length) return Fail("文件内容不完整");

            string maskKind = HeadKind(maskHead);
            if (maskKind.Length == 0) return Fail("开头不是已知面具文件头");
            string origKind = HeadKind(tail);
            if (origKind.Length == 0) return Fail("还原出的原始文件头不可识别");
            return new Info
            {
                Matched = true,
                MaskLength = maskLen,
                OriginalLength = origLen,
                MaskKind = maskKind,
                OriginalKind = origKind,
                Reason = "apate 尾部长度标记 + 面具头与原文件头均有效",
            };
        }
        catch (Exception ex)
        {
            return Fail("读取失败：" + ex.Message);
        }
    }

    /// <summary>按还原文件的内容猜一个常见扩展名（仅当目标名没有扩展名时用）。</summary>
    public static string GuessExtension(string restoredPath)
    {
        try
        {
            using var fs = File.OpenRead(restoredPath);
            var head = new byte[HeadSample];
            int n = fs.Read(head, 0, head.Length);
            if (n < head.Length) Array.Resize(ref head, n);
            return ExtByKind(HeadKind(head));
        }
        catch (Exception)
        {
            return "";
        }
    }

    public static string ExtByKind(string kind) => kind switch
    {
        "txt" => ".txt", "jpg" => ".jpg", "png" => ".png", "gif" => ".gif", "bmp" => ".bmp",
        "tiff" => ".tif", "ico" => ".ico", "pdf" => ".pdf", "mp4" => ".mp4", "mov" => ".mov",
        "mkv" => ".mkv", "webp" => ".webp", "avi" => ".avi", "wav" => ".wav", "flac" => ".flac",
        "ogg" => ".ogg", "mp3" => ".mp3", "flv" => ".flv", "wmv" => ".wmv", "exe" => ".exe",
        "ole" => ".doc",
        "zip" => ".zip", "rar" => ".rar", "7z" => ".7z", "gz" => ".gz", "bz2" => ".bz2",
        "xz" => ".xz", "zstd" => ".zst", "cab" => ".cab", "tar" => ".tar",
        _ => "",
    };

    private static Info Fail(string reason) => new() { Matched = false, Reason = reason };

    private static int ReadFull(Stream s, byte[] buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>识别文件头类型：已知魔数 / 常见容器 / 文本；都不像则返回空字符串。</summary>
    public static string HeadKind(byte[] sample)
    {
        if (sample == null || sample.Length == 0) return "";
        foreach (var (magic, kind) in Signatures)
            if (StartsWith(sample, magic)) return kind;
        if (sample.Length >= 262 && sample[257] == (byte)'u' && sample[258] == (byte)'s' &&
            sample[259] == (byte)'t' && sample[260] == (byte)'a' && sample[261] == (byte)'r')
            return "tar";
        if (sample.Length >= 12 && sample[4] == (byte)'f' && sample[5] == (byte)'t' &&
            sample[6] == (byte)'y' && sample[7] == (byte)'p')
        {
            int box = (sample[0] << 24) | (sample[1] << 16) | (sample[2] << 8) | sample[3];
            if (box >= 8 && box <= 4096 && sample[8] >= 0x20 && sample[11] >= 0x20)
                return sample[8] == (byte)'q' && sample[9] == (byte)'t' ? "mov" : "mp4";
        }
        if (sample.Length >= 12 && sample[0] == (byte)'R' && sample[1] == (byte)'I' &&
            sample[2] == (byte)'F' && sample[3] == (byte)'F')
        {
            if (sample[8] == (byte)'W' && sample[9] == (byte)'E' && sample[10] == (byte)'B' && sample[11] == (byte)'P') return "webp";
            if (sample[8] == (byte)'A' && sample[9] == (byte)'V' && sample[10] == (byte)'I' && sample[11] == (byte)' ') return "avi";
            if (sample[8] == (byte)'W' && sample[9] == (byte)'A' && sample[10] == (byte)'V' && sample[11] == (byte)'E') return "wav";
        }
        // 原始头很短（简易伪装只藏几字节）时，允许是某个已知魔数的前缀
        if (sample.Length >= 2)
        {
            foreach (var (magic, kind) in Signatures)
            {
                if (sample.Length >= magic.Length) continue;
                bool prefix = true;
                for (int i = 0; i < sample.Length; i++)
                    if (sample[i] != magic[i]) { prefix = false; break; }
                if (prefix) return kind;
            }
        }
        if (LooksText(sample)) return "txt";
        return "";
    }

    private static bool LooksText(byte[] sample)
    {
        // 单字节样本无法证明是文本（任何 ASCII 字母或 GBK 前导字节都会被判 txt），
        // 必须至少 2 字节，避免与极短伪装面具/原始头组合出误判。
        if (sample.Length < 2) return false;
        if (sample.Length >= 2 && ((sample[0] == 0xFF && sample[1] == 0xFE) || (sample[0] == 0xFE && sample[1] == 0xFF)))
            return true; // UTF-16 BOM
        foreach (var b in sample)
        {
            if (b == 0) return false;
            if (b < 0x09 || (b >= 0x0E && b < 0x20) || b == 0x7F) return false;
        }
        // UTF-8（采样末尾可能是被截断的多字节字符，最多回退 3 字节）
        var utf8 = new UTF8Encoding(false, true);
        for (int cut = 0; cut <= 3; cut++)
        {
            int len = sample.Length - cut;
            if (len <= 0) break;
            string text;
            try { text = utf8.GetString(sample, 0, len); }
            catch (DecoderFallbackException) { continue; }
            int printable = 0;
            foreach (var ch in text)
                if (!char.IsControl(ch) || ch == '\r' || ch == '\n' || ch == '\t') printable++;
            return text.Length > 0 && printable * 10 >= text.Length * 9;
        }
        // 非 UTF-8：按 GBK 结构校验（末字节可能是被截断的汉字）
        for (int i = 0; i < sample.Length;)
        {
            byte b = sample[i];
            if (b < 0x80) { i++; continue; }
            if (b < 0x81 || b > 0xFE) return false;
            if (i + 1 >= sample.Length) return true;
            byte t = sample[i + 1];
            if (!(t >= 0x40 && t <= 0xFE && t != 0x7F)) return false;
            i += 2;
        }
        return true;
    }

    private static bool StartsWith(byte[] data, byte[] magic)
    {
        if (data.Length < magic.Length) return false;
        for (int i = 0; i < magic.Length; i++)
            if (data[i] != magic[i]) return false;
        return true;
    }
}
