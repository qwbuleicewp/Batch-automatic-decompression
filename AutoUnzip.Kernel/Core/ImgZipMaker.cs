using System.IO.Compression;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace AutoUnzip.Kernel;

/// <summary>imgzip 文件夹打包伪装结果（[v3.2.0+]）。Status = 成功 / 失败 / 跳过。</summary>
public sealed class ImgZipReport
{
    public string Status = "失败";
    public string Detail = "";
    public string? Output;
    public bool Ok => Status == "成功";
}

/// <summary>
/// [v3.2.0+] imgzip 文件夹打包伪装核心算法（主程序专属流程，不依赖外部压缩软件与 Python）。
/// 规则（项目进度说明 三-一~三-四之外的 imgzip 新需求）：
///   - 文件夹：不含压缩包、不含子文件夹；按文件名排序取第一张图片作封面，整个文件夹打包成 zip，
///     伪装为「封面 + zip」落在同目录 &lt;文件夹名&gt;&lt;封面后缀&gt;；
///   - 压缩包（zip/rar/7z）：按包内条目顺序取第一张可用图片作封面，伪装为「封面 + 原压缩包字节」
///     落在同目录 &lt;压缩包主干&gt;&lt;封面后缀&gt;，原压缩包内容保持不变；
///   - 封面内容校验（图片魔数，跳过 __MACOSX / ._ 资源叉与非图片内容）；
///   - 产物二次校验（总大小 + 封面偏移处原压缩包起始字节）；
///   - 成功后按选项把原文件夹 / 原压缩包移入回收站（默认开，可还原）。
/// </summary>
public static class ImgZipMaker
{
    public static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff",
    };
    public static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".avi", ".mkv", ".flv", ".webm", ".m4v", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg",
    };

    // [v4.0.4+] settings 可选参数：非空且开启 caesium_enable 时，先用 CaesiumCLT 预压缩封面再拼接（减小伪装图片体积）
    // [imgzip v1.3.0] 压缩包输入：封面条目上限（防止异常大条目占用内存/临时空间）
    private const long MaxCoverBytes = 128L * 1024 * 1024;

    public static ImgZipReport Make(string source, bool deleteSource, string tmpRoot, SettingsStore? settings = null)
    {
        if (File.Exists(source))
            return MakeFromArchive(source, deleteSource, tmpRoot, settings);
        if (!Directory.Exists(source))
            return new ImgZipReport { Status = "跳过", Detail = "请拖入含图片/视频的文件夹或图片压缩包（zip/rar/7z）" };

        var baseDir = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try
        {
            if (Directory.EnumerateDirectories(baseDir).Any())
                return new ImgZipReport { Status = "跳过", Detail = "含子文件夹，已跳过" };

            var files = Directory.EnumerateFiles(baseDir)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Any(f => FileTypes.ArchiveExts.Contains(Path.GetExtension(f)) || ArchiveSniff.HeaderIsArchive(f)))
                return new ImgZipReport { Status = "跳过", Detail = "含压缩包，已跳过" };
            if (!files.Any(f =>
                {
                    var ext = Path.GetExtension(f);
                    return ImageExts.Contains(ext) || VideoExts.Contains(ext);
                }))
                return new ImgZipReport { Status = "跳过", Detail = "文件夹里没有图片或视频，已跳过" };

            var images = files.Where(f => ImageExts.Contains(Path.GetExtension(f))).ToList();
            if (images.Count == 0)
                return new ImgZipReport { Status = "跳过", Detail = "未找到图片，无法取头张图片作封面，已跳过" };

            var cover = images[0];
            var coverExt = Path.GetExtension(cover).ToLowerInvariant();
            if (coverExt == ".jpeg") coverExt = ".jpg";

            Directory.CreateDirectory(tmpRoot);
            var tmp = Path.Combine(tmpRoot, "imgzip_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var coverCopy = Path.Combine(tmp, "cover" + coverExt);
                File.Copy(cover, coverCopy, true);
                // [v4.0.4+] 封面预压缩：仅当开启压缩图片且压缩结果确实更小时替换封面，否则沿用原图
                var coverFinal = coverCopy;
                bool coverCompressed = false;
                if (settings != null && settings.CaesiumEnable)
                {
                    var compressedCover = CaesiumCompressor.CompressCoverImage(coverCopy, settings, tmp);
                    if (!string.IsNullOrEmpty(compressedCover))
                    {
                        coverFinal = compressedCover!;
                        coverCompressed = true;
                    }
                }
                var zipPath = Path.Combine(tmp, "payload.zip");
                ZipFile.CreateFromDirectory(baseDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);

                var parentDir = Path.GetDirectoryName(baseDir)!;
                var dest = FileOps.UniqueTarget(parentDir, Path.GetFileName(baseDir) + coverExt);
                long coverLen;
                using (var fs = new FileStream(dest, FileMode.Create))
                using (var cin = File.OpenRead(coverFinal))
                using (var zin = File.OpenRead(zipPath))
                {
                    cin.CopyTo(fs);
                    coverLen = cin.Length;
                    zin.CopyTo(fs);
                }

                // 二次校验：体积 = 封面 + zip，且封面偏移处能看到 ZIP 魔数
                var expected = coverLen + new FileInfo(zipPath).Length;
                var magic = new byte[4];
                bool okSize = new FileInfo(dest).Length == expected;
                bool okMagic;
                using (var fs = File.OpenRead(dest))
                {
                    fs.Position = coverLen;
                    okMagic = fs.Read(magic, 0, 4) == 4 && magic.SequenceEqual("PK\x03\x04"u8.ToArray());
                }
                if (!okSize || !okMagic)
                {
                    try { File.Delete(dest); } catch (Exception) { }
                    return new ImgZipReport { Status = "失败", Detail = "伪装文件二次校验失败" };
                }

                string extra;
                if (deleteSource)
                {
                    var err = ShellInterop.RecyclePaths(new[] { baseDir });
                    extra = err == null ? "；原文件夹已移入回收站" : $"；原文件夹移入回收站失败（{err}）";
                }
                else extra = "；原文件夹已保留";

                return new ImgZipReport
                {
                    Status = "成功",
                    Output = dest,
                    Detail = $"已生成伪装图片：{Path.GetFileName(dest)}{(coverCompressed ? "（封面已预压缩）" : "")}{extra}",
                };
            }
            finally
            {
                FileOps.DeleteTreeForce(tmp);
            }
        }
        catch (Exception ex)
        {
            return new ImgZipReport { Status = "失败", Detail = ex.Message };
        }
    }


    /// <summary>[imgzip v1.3.0] 压缩包输入：取包内首张可用图片作封面，拼「封面 + 原压缩包字节」简单伪装。</summary>
    private static ImgZipReport MakeFromArchive(string archive, bool deleteSource, string tmpRoot, SettingsStore? settings)
    {
        var source = Path.GetFullPath(archive);
        try
        {
            var kind = ArchiveSniff.SniffKind(source);
            if (kind is not ("zip" or "rar" or "7z" or "tar"))
                return new ImgZipReport { Status = "跳过", Detail = "不是可识别的压缩包（支持 zip/rar/7z），已跳过" };

            Directory.CreateDirectory(tmpRoot);
            var tmp = Path.Combine(tmpRoot, "imgzip_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var (coverPath, coverName, error) = ExtractFirstImage(source, tmp);
                if (coverPath == null || error != null)
                    return new ImgZipReport { Status = "跳过", Detail = error ?? "压缩包里没有可用图片，无法取首张图片作封面，已跳过" };
                var coverExt = DetectImageExt(coverPath) ?? ".jpg";
                var coverCopy = Path.Combine(tmp, "cover" + coverExt);
                if (!string.Equals(Path.GetFullPath(coverPath), Path.GetFullPath(coverCopy), StringComparison.OrdinalIgnoreCase))
                    File.Move(coverPath, coverCopy, true);

                // 封面预压缩：与文件夹流程一致，仅当开启压缩图片且压缩结果确实更小时替换封面
                var coverFinal = coverCopy;
                bool coverCompressed = false;
                if (settings != null && settings.CaesiumEnable)
                {
                    var compressedCover = CaesiumCompressor.CompressCoverImage(coverCopy, settings, tmp);
                    if (!string.IsNullOrEmpty(compressedCover))
                    {
                        coverFinal = compressedCover!;
                        coverCompressed = true;
                    }
                }

                var parentDir = Path.GetDirectoryName(source)!;
                var stem = FileOps.RestoredArchiveStem(source);
                var dest = FileOps.UniqueTarget(parentDir, stem + coverExt);
                long coverLen;
                using (var fs = new FileStream(dest, FileMode.Create))
                using (var cin = File.OpenRead(coverFinal))
                using (var zin = File.OpenRead(source))
                {
                    cin.CopyTo(fs);
                    coverLen = cin.Length;
                    zin.CopyTo(fs);
                }

                // 二次校验：体积 = 封面 + 原压缩包，且封面偏移处就是原压缩包的起始字节
                long archiveLen = new FileInfo(source).Length;
                bool okSize = new FileInfo(dest).Length == coverLen + archiveLen;
                bool okHead = okSize;
                if (okHead)
                {
                    int probe = (int)Math.Min(8, archiveLen);
                    var a = new byte[probe];
                    var b = new byte[probe];
                    using (var fs = File.OpenRead(dest))
                    {
                        fs.Position = coverLen;
                        if (fs.Read(a, 0, probe) != probe) okHead = false;
                    }
                    using (var fs = File.OpenRead(source))
                    {
                        if (fs.Read(b, 0, probe) != probe) okHead = false;
                    }
                    if (okHead && !a.AsSpan().SequenceEqual(b)) okHead = false;
                }
                if (!okSize || !okHead)
                {
                    try { File.Delete(dest); } catch (Exception) { }
                    return new ImgZipReport { Status = "失败", Detail = "伪装文件二次校验失败" };
                }

                string extra;
                if (deleteSource)
                {
                    var err = ShellInterop.RecyclePaths(new[] { source });
                    extra = err == null ? "；原压缩包已移入回收站" : $"；原压缩包移入回收站失败（{err}）";
                }
                else extra = "；原压缩包已保留";

                return new ImgZipReport
                {
                    Status = "成功",
                    Output = dest,
                    Detail = $"已生成伪装图片：{Path.GetFileName(dest)}（封面取自 {coverName}{(coverCompressed ? "，已预压缩" : "")}，封面 + 原压缩包）{extra}",
                };
            }
            finally
            {
                FileOps.DeleteTreeForce(tmp);
            }
        }
        catch (Exception ex)
        {
            return new ImgZipReport { Status = "失败", Detail = ex.Message };
        }
    }

    /// <summary>按压缩包条目顺序取第一张内容确实是图片的条目（跳过 __MACOSX 与 ._ 资源叉），解到临时目录。</summary>
    private static (string? Cover, string Name, string? Error) ExtractFirstImage(string archive, string tmp)
    {
        IArchive arc;
        try
        {
            arc = ArchiveFactory.OpenArchive(new List<FileInfo> { new FileInfo(archive) },
                new ReaderOptions { LeaveStreamOpen = false });
        }
        catch (Exception ex)
        {
            return (null, "", $"读取压缩包失败：{ex.Message}");
        }

        using (arc)
        {
            List<IArchiveEntry> entries;
            try { entries = arc.Entries.ToList(); }
            catch (Exception ex) { return (null, "", $"读取压缩包目录失败：{ex.Message}"); }
            if (arc.IsEncrypted || entries.Any(e => e.IsEncrypted))
                return (null, "", "压缩包已加密，无法读取封面（请先解压或解除密码后再拖入）");

            int index = 0;
            foreach (var entry in entries)
            {
                var key = (entry.Key ?? "").Replace('\\', '/').Trim();
                if (key.Length == 0 || entry.IsDirectory || key.EndsWith('/')) continue;
                if (key.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("/__MACOSX/", StringComparison.OrdinalIgnoreCase)) continue;
                var leaf = Path.GetFileName(key);
                if (leaf.Length == 0 || leaf.StartsWith("._", StringComparison.Ordinal)) continue;
                var ext = Path.GetExtension(leaf);
                if (!ImageExts.Contains(ext)) continue;
                if (entry.Size > MaxCoverBytes) continue;

                index++;
                var cand = Path.Combine(tmp, "cover_try_" + index + ext.ToLowerInvariant());
                try
                {
                    long total = 0;
                    bool tooBig = false;
                    using (var src = entry.OpenEntryStream())
                    using (var dst = new FileStream(cand, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var buf = new byte[81920];
                        int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            total += n;
                            if (total > MaxCoverBytes) { tooBig = true; break; }
                            dst.Write(buf, 0, n);
                        }
                    }
                    if (!tooBig && total > 0 && DetectImageExt(cand) != null)
                        return (cand, key, null);
                }
                catch (Exception)
                {
                    // 单个条目读取失败（损坏/冷门算法/加密）：继续尝试下一张
                }
                try { if (File.Exists(cand)) File.Delete(cand); } catch (Exception) { }
            }
            return (null, "", "压缩包里没有可用图片（按扩展名未找到或内容不是图片），无法取首张图片作封面，已跳过");
        }
    }

    /// <summary>按文件头魔数识别真实图片格式，返回规范扩展名；不是图片返回 null。</summary>
    private static string? DetectImageExt(string path)
    {
        try
        {
            var head = new byte[16];
            using var fs = File.OpenRead(path);
            int n = fs.Read(head, 0, head.Length);
            if (n < 4) return null;
            if (n >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return ".jpg";
            if (n >= 8 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47
                && head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A) return ".png";
            if (n >= 6 && head[0] == (byte)'G' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'8'
                && (head[4] == (byte)'7' || head[4] == (byte)'9') && head[5] == (byte)'a') return ".gif";
            if (head[0] == (byte)'B' && head[1] == (byte)'M') return ".bmp";
            if (n >= 12 && head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F'
                && head[8] == (byte)'W' && head[9] == (byte)'E' && head[10] == (byte)'B' && head[11] == (byte)'P') return ".webp";
            if (n >= 4 && ((head[0] == (byte)'I' && head[1] == (byte)'I' && head[2] == 42 && head[3] == 0)
                || (head[0] == (byte)'M' && head[1] == (byte)'M' && head[2] == 0 && head[3] == 42))) return ".tif";
            return null;
        }
        catch (Exception) { return null; }
    }
}
