using System.Formats.Tar;
using System.IO.Compression;

namespace AutoUnzip.Kernel;

/// <summary>内置 .NET 引擎（zip / tar / gz / bz2 / xz，对应 PythonEngine）。</summary>
public class BuiltinEngine : IExtractEngine
{
    public string Name => "内置 .NET 引擎";

    public IExtractEngine Clone() => new BuiltinEngine();

    public void Cancel() { }

    public (bool ok, bool warning, string message) Extract(string archive, string outDir, string password)
    {
        var kind = ArchiveSniff.SniffKind(archive);
        if (kind.Length == 0) kind = ArchiveSniff.KindFromExt(archive);
        try
        {
            switch (kind)
            {
                case "zip": return ExtractZip(archive, outDir, password);
                case "tar": return ExtractTar(archive, outDir);
                case "gzip": return ExtractSingleGzip(archive, outDir, ".gz");
                case "bzip2":
                    // .NET 8 无内置 bzip2 流；交由 tar 分支处理 .tbz/.tbz2，纯 .bz2 单文件需 7-Zip
                    return (false, false, "内置引擎不支持独立 .bz2 单文件，请安装 7-Zip");
                case "xz": return ExtractSingleGzip(archive, outDir, ".xz");
                case "7z":
                    return (false, false, "内置引擎不支持 7z，请安装 7-Zip");
                case "rar":
                    return (false, false, "内置引擎不支持 RAR，请安装 7-Zip");
                default:
                    return (false, false, $"内置引擎不支持该格式（{(kind.Length > 0 ? kind : "未知")}），请安装 7-Zip");
            }
        }
        catch (Exception ex)
        {
            return (false, false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private (bool, bool, string) ExtractZip(string archive, string outDir, string password)
    {
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries)
            {
                var destPath = System.IO.Path.Combine(outDir, entry.FullName);
                // 防止 zip 路径穿越
                var fullOut = System.IO.Path.GetFullPath(outDir);
                var fullDest = System.IO.Path.GetFullPath(destPath);
                if (!fullDest.StartsWith(fullOut, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\"))
                {
                    Directory.CreateDirectory(fullDest);
                    continue;
                }
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullDest)!);
                entry.ExtractToFile(fullDest, overwrite: true);
            }
            return (true, false, "");
        }
        catch (InvalidDataException ex)
        {
            return (false, false, $"ZIP 解压失败：{ex.Message}");
        }
        catch (Exception ex)
        {
            return (false, false, $"ZIP 解压失败：{ex.Message}");
        }
    }

    private (bool, bool, string) ExtractTar(string archive, string outDir)
    {
        try
        {
            using var stream = File.OpenRead(archive);
            using var reader = new TarReader(stream);
            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) != null)
            {
                var fullOut = System.IO.Path.GetFullPath(outDir);
                var destPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(outDir, entry.Name));
                if (!destPath.StartsWith(fullOut, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (entry.EntryType == TarEntryType.Directory)
                {
                    Directory.CreateDirectory(destPath);
                    continue;
                }
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
            }
            return (true, false, "");
        }
        catch (Exception ex)
        {
            return (false, false, $"TAR 解压失败：{ex.Message}");
        }
    }

    private (bool, bool, string) ExtractSingleGzip(string archive, string outDir, string suffix)
    {
        try
        {
            var name = System.IO.Path.GetFileName(archive);
            foreach (var s in new[] { ".gz", ".xz", ".tgz", ".txz" })
            {
                if (name.ToLowerInvariant().EndsWith(s)) { name = name[..^s.Length]; break; }
            }
            var target = System.IO.Path.Combine(outDir, name.Length > 0 ? name : System.IO.Path.GetFileNameWithoutExtension(archive) + ".out");
            Directory.CreateDirectory(outDir);
            using var src = File.OpenRead(archive);
            using var gz = new GZipStream(src, CompressionMode.Decompress);
            using var dst = File.Create(target);
            gz.CopyTo(dst);
            return (true, false, "");
        }
        catch (Exception ex)
        {
            return (false, false, $"{suffix.TrimStart('.')} 解压失败：{ex.Message}");
        }
    }
}
