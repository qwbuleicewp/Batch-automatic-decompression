using System.IO;
using System.Text;

namespace AutoUnzip.Kernel;

/// <summary>
/// [v3.7.1+] 在本次解压文件夹里生成「重复.bat」：双击跳转到重复文件当前所在的文件夹。
/// 定位优先用 Everything（es.exe）按重复文件名搜索现路径（排除本次刚解压出来的新副本）；
/// 没有 Everything 或搜不到时回退到解压记录里的原文件夹（文件大概率已被移动）。
/// 最终解压结果为单个文件时跳过（不生成 bat）。
/// </summary>
public static class DuplicateBat
{
    public const string FileName = "重复.bat";
    public const int MaxFolders = 10;
    private const int MaxQueries = 20;

    public sealed class Result
    {
        public bool Created { get; set; }
        public string BatPath { get; set; } = "";
        public List<string> Folders { get; set; } = new();
    }

    /// <summary>
    /// 为重复记录解析可跳转的文件夹：
    /// ① 有 Everything（es.exe）时按重复文件名搜索现路径，排除本次解压目录里的新副本，取所在文件夹；
    /// ② 搜不到或没有 es.exe（跳过名字搜索）时，回退到解压记录里的原文件夹
    ///    （即使当前盘离线也写入，双击运行时再检查是否存在）。
    /// </summary>
    public static List<string> ResolveFolders(
        IEnumerable<string> duplicatePaths,
        string? currentOutputDir,
        string? esExe,
        Func<string, IReadOnlyList<string>>? lookupByName = null,
        int maxFolders = MaxFolders)
    {
        var folders = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string cur = "";
        try
        {
            if (!string.IsNullOrEmpty(currentOutputDir))
                cur = CanonicalDir(currentOutputDir!);
        }
        catch (Exception) { }

        // [v3.7.2+] SDK 直连优先：本机 Everything 在后台运行即可，无需 es.exe
        bool sdkAvailable = EverythingSdk.IsAvailable();
        bool useEverything = lookupByName != null || sdkAvailable || (!string.IsNullOrEmpty(esExe) && File.Exists(esExe));
        var queryCache = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        int queries = 0;

        foreach (var dup in duplicatePaths)
        {
            if (folders.Count >= maxFolders) break;
            if (string.IsNullOrWhiteSpace(dup)) continue;
            string name;
            try { name = Path.GetFileName(dup); } catch (Exception) { continue; }
            if (name.Length == 0) continue;

            string? folder = null;
            if (useEverything)
            {
                if (!queryCache.TryGetValue(name, out var hits))
                {
                    if (queries < MaxQueries)
                    {
                        try
                        {
                            if (lookupByName != null) hits = lookupByName(name);
                            else if (sdkAvailable) hits = EverythingSdk.QueryByName(name);
                            else hits = EverythingBridge.QueryByName(esExe!, name);
                        }
                        catch (Exception) { hits = Array.Empty<string>(); }
                        queries++;
                    }
                    else
                    {
                        hits = Array.Empty<string>();
                    }
                    queryCache[name] = hits;
                }
                foreach (var hit in hits ?? Array.Empty<string>())
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(hit) || !File.Exists(hit)) continue;
                        var f = Path.GetDirectoryName(hit);
                        if (string.IsNullOrEmpty(f)) continue;
                        var cf = CanonicalDir(f!);
                        // 排除本次解压目录里的新副本（Everything 也会搜到它），否则会跳回当前文件夹
                        if (cur.Length > 0 && (string.Equals(cf, cur, StringComparison.OrdinalIgnoreCase) || IsUnder(cf, cur)))
                            continue;
                        if (!Directory.Exists(f)) continue;
                        folder = f;
                        break;
                    }
                    catch (Exception) { }
                }
            }
            if (folder == null)
            {
                try
                {
                    var f = Path.GetDirectoryName(dup);
                    if (!string.IsNullOrEmpty(f)) folder = f;
                }
                catch (Exception) { }
            }
            if (folder == null) continue;
            string key;
            try { key = CanonicalDir(folder); } catch (Exception) { key = folder; }
            if (seen.Add(key)) folders.Add(folder);
        }
        return folders;
    }

    /// <summary>
    /// 在 outputPath（必须是文件夹；单文件结果直接跳过）里写 重复.bat。
    /// esExe 为空/不存在时跳过 Everything 名字搜索，直接用记录路径回退。
    /// </summary>
    public static Result Create(
        string? outputPath,
        IEnumerable<string> duplicatePaths,
        string? esExe,
        Func<string, IReadOnlyList<string>>? lookupByName = null)
    {
        var result = new Result();
        if (string.IsNullOrWhiteSpace(outputPath)) return result;
        string outDir;
        try { outDir = Path.GetFullPath(outputPath!); } catch (Exception) { return result; }
        // 最终落点是单个文件 → 跳过（不在它旁边生成 重复.bat）
        if (!Directory.Exists(outDir)) return result;

        var dups = duplicatePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        result.Folders = ResolveFolders(dups, outDir, esExe, lookupByName);
        var content = BuildContent(result.Folders, dups);
        var batPath = Path.Combine(outDir, FileName);
        File.WriteAllText(batPath, content, new UTF8Encoding(false));
        result.Created = true;
        result.BatPath = batPath;
        return result;
    }

    /// <summary>生成 重复.bat 内容（UTF-8 无 BOM + CRLF；脚本首行切 65001 中文路径正常）。</summary>
    public static string BuildContent(IReadOnlyList<string> folders, IReadOnlyList<string> duplicatePaths)
    {
        var sb = new StringBuilder();
        sb.Append("@echo off\r\n");
        sb.Append("chcp 65001 >nul\r\n");
        sb.Append("setlocal\r\n");

        if (folders.Count == 0)
        {
            sb.Append("echo 未找到重复文件所在文件夹（Everything 未搜到，原路径可能已移动或所在盘离线）。\r\n");
            if (duplicatePaths.Count > 0)
            {
                sb.Append("echo 记录中的重复文件位置：\r\n");
                foreach (var p in duplicatePaths.Take(MaxFolders))
                    sb.Append("echo   \"").Append(EscapeBatch(p)).Append("\"\r\n");
            }
            sb.Append("pause\r\n");
            sb.Append("exit /b 1\r\n");
            return sb.ToString();
        }

        if (folders.Count == 1)
        {
            var target = EscapeBatch(folders[0]);
            sb.Append("if not exist \"").Append(target).Append("\" goto missing\r\n");
            sb.Append("start \"\" explorer.exe \"").Append(target).Append("\"\r\n");
            sb.Append("exit /b 0\r\n");
            sb.Append(":missing\r\n");
            sb.Append("echo 未找到重复文件所在文件夹：\"").Append(target).Append("\"\r\n");
            sb.Append("echo 可能已被移动或所在磁盘未连接。\r\n");
            sb.Append("pause\r\n");
            sb.Append("exit /b 1\r\n");
            return sb.ToString();
        }

        // 多个目标文件夹：列出序号选择，直接回车打开第 1 个
        sb.Append("echo 找到多个重复文件所在文件夹（输入序号后回车；直接回车 = 1）：\r\n");
        for (int i = 0; i < folders.Count; i++)
            sb.Append("echo   [").Append(i + 1).Append("] \"").Append(EscapeBatch(folders[i])).Append("\"\r\n");
        sb.Append("set \"c=\"\r\n");
        sb.Append("set /p \"c=请输入序号：\"\r\n");
        for (int i = 1; i < folders.Count; i++)
            sb.Append("if \"%c%\"==\"").Append(i + 1).Append("\" goto open").Append(i + 1).Append("\r\n");
        sb.Append("goto open1\r\n");
        for (int i = 0; i < folders.Count; i++)
        {
            var target = EscapeBatch(folders[i]);
            var n = i + 1;
            sb.Append(":open").Append(n).Append("\r\n");
            sb.Append("if not exist \"").Append(target).Append("\" goto miss").Append(n).Append("\r\n");
            sb.Append("start \"\" explorer.exe \"").Append(target).Append("\"\r\n");
            sb.Append("exit /b 0\r\n");
            sb.Append(":miss").Append(n).Append("\r\n");
            sb.Append("echo 未找到重复文件所在文件夹：\"").Append(target).Append("\"\r\n");
            sb.Append("pause\r\n");
            sb.Append("exit /b 1\r\n");
        }
        return sb.ToString();
    }

    /// <summary>批处理文件里的路径转义：% 需写成 %%（引号内的 &amp; ( ) ! 无需处理）。</summary>
    public static string EscapeBatch(string text) => (text ?? "").Replace("%", "%%");

    private static string CanonicalDir(string dir)
    {
        var full = Path.GetFullPath(dir.Trim().Trim('"'));
        if (full.Length > 3) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    private static bool IsUnder(string path, string root)
    {
        if (path.Length <= root.Length) return false;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
        return path[root.Length] == Path.DirectorySeparatorChar || path[root.Length] == Path.AltDirectorySeparatorChar;
    }
}
