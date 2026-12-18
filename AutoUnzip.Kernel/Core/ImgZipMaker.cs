using System.IO.Compression;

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
///   - 拖入一个或多个文件夹；含压缩包或含子文件夹的文件夹直接跳过；
///   - 至少含一张图片（或视频等媒体）才处理，取文件名排序第一张图片作封面；
///   - 临时复制头张图片作封面，把**整个文件夹全部文件**单独打包成 zip；
///   - 简单伪装：封面字节 + zip 字节，落在源文件夹同目录 &lt;文件夹名&gt;&lt;封面后缀&gt;；
///   - 产物二次校验（总大小 + 封面偏移处的 ZIP 魔数）；
///   - 成功后按选项把原文件夹移入回收站（默认开，可还原）。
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

    public static ImgZipReport Make(string source, bool deleteSource, string tmpRoot)
    {
        if (!Directory.Exists(source))
            return new ImgZipReport { Status = "跳过", Detail = "请拖入文件夹；图片伪装的压缩包请拖到页面下半区打开" };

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
                var zipPath = Path.Combine(tmp, "payload.zip");
                ZipFile.CreateFromDirectory(baseDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);

                var parentDir = Path.GetDirectoryName(baseDir)!;
                var dest = FileOps.UniqueTarget(parentDir, Path.GetFileName(baseDir) + coverExt);
                long coverLen;
                using (var fs = new FileStream(dest, FileMode.Create))
                using (var cin = File.OpenRead(coverCopy))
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
                    Detail = $"已生成伪装图片：{Path.GetFileName(dest)}{extra}",
                };
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch (Exception) { }
            }
        }
        catch (Exception ex)
        {
            return new ImgZipReport { Status = "失败", Detail = ex.Message };
        }
    }
}
