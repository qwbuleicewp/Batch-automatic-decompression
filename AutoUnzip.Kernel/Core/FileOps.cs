using System.IO;
using System.Security.Cryptography;

namespace AutoUnzip.Kernel;

/// <summary>文件系统操作（对应 make_stage_dir / merge_tree / 去壳整理 / 回收站 / 哈希等）。</summary>
public static class FileOps
{
    public const string StagePrefix = ".auto_unzip_";
    public const string MoveFailedDirName = "移动失败";
    // [v3.6.4+] 到底模式：临时解压目录里的上下文标记文件，记录原拖入文件夹的路径与名字（仅内部用，整理前删除）
    public const string ContextMarkerName = ".auto_unzip_context.txt";
    private static int _stageCounter = 0;

    /// <summary>
    /// [v3.6.4+] 到底模式：在本次临时解压目录里写一份上下文标记（原拖入文件夹的完整路径 + 原文件夹名）。
    /// 整理落点时以标记里的「原文件夹名」为准，不再靠 placeMode / 压缩包所在目录去猜，
    /// 从而稳定得到：a\v\666.mp4 → a\666.mp4（多文件）或 a.mp4（仅一个文件）。
    /// </summary>
    public static void WriteContextMarker(string stageDir, string rootPath, string rootName)
    {
        try
        {
            var marker = Path.Combine(stageDir, ContextMarkerName);
            File.WriteAllLines(marker, new[] { rootPath ?? "", rootName ?? "" }, new System.Text.UTF8Encoding(false));
        }
        catch (Exception) { }
    }

    /// <summary>读取并删除临时解压目录里的上下文标记；不存在或损坏返回 null。</summary>
    public static (string rootPath, string rootName)? ReadContextMarker(string stageDir)
    {
        try
        {
            var marker = Path.Combine(stageDir, ContextMarkerName);
            if (!File.Exists(marker)) return null;
            var lines = File.ReadAllLines(marker, System.Text.Encoding.UTF8);
            try { File.Delete(marker); } catch (Exception) { }
            if (lines.Length == 0) return null;
            var rootPath = lines[0].Trim();
            var rootName = lines.Length > 1 ? lines[1].Trim() : "";
            if (rootPath.Length == 0 && rootName.Length == 0) return null;
            if (rootName.Length == 0 && rootPath.Length > 0)
            {
                try { rootName = Path.GetFileName(rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)); }
                catch (Exception) { rootName = ""; }
            }
            return (rootPath, rootName);
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// [新想法 2] 严格校验压缩包内相对路径并解析到 outDir 下的安全绝对路径。
    /// 拦截：绝对路径、盘符、UNC、NTFS 数据流冒号、.. / .、非法文件名字符、Windows 末尾点/空格、
    /// 以及任何解析后逃出 outDir 的路径；任何异常或不合法返回 null。
    /// </summary>
    public static string? SafePathUnder(string outDir, string relativeName)
    {
        if (string.IsNullOrWhiteSpace(outDir) || string.IsNullOrWhiteSpace(relativeName)) return null;
        var name = relativeName.Replace('\\', '/');
        if (name.StartsWith('/') || name.Contains(':')) return null;
        var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        foreach (var part in parts)
        {
            if (part is "." or "..") return null;
            if (part.Length == 0 || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            if (part.EndsWith(' ') || part.EndsWith('.')) return null;
        }
        try
        {
            var fullRoot = Path.GetFullPath(outDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var prefix = fullRoot + Path.DirectorySeparatorChar;
            var fullDest = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(parts)));
            if (!fullDest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            return fullDest;
        }
        catch (Exception) { return null; }
    }

    /// <summary>取下一个临时名计数器（供分卷改名等临时命名用）。</summary>
    public static int NextStageCounter() => Interlocked.Increment(ref _stageCounter);

    /// <summary>把"解压成功但移动失败"的暂存目录改成易识别的名字。</summary>
    public static string RenameFailedStage(string stage, string parent)
    {
        var target = System.IO.Path.Combine(parent, MoveFailedDirName);
        int number = 2;
        while (Directory.Exists(target) || File.Exists(target))
        {
            target = System.IO.Path.Combine(parent, $"{MoveFailedDirName}({number})");
            number++;
        }
        try
        {
            Directory.Move(stage, target);
            return target;
        }
        catch (Exception)
        {
            return stage;
        }
    }

    /// <summary>在 parent 下建一个临时解压目录。</summary>
    public static string? MakeStageDir(string parent)
    {
        var stamp = $"{Environment.ProcessId}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        for (int i = 0; i < 50; i++)
        {
            var candidate = System.IO.Path.Combine(parent, $"{StagePrefix}{stamp}_{Interlocked.Increment(ref _stageCounter)}");
            try
            {
                Directory.CreateDirectory(candidate);
                return candidate;
            }
            catch (Exception)
            {
                continue;
            }
        }
        return null;
    }

    /// <summary>[v3.6.6+] 覆盖/删除前清掉只读属性（压缩包内带只读属性的文件会导致覆盖移动失败）。</summary>
    private static void ClearReadOnly(string file)
    {
        try
        {
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
        }
        catch (Exception) { }
    }

    /// <summary>
    /// [v4.1.6] 强制删除目录树：先递归清掉只读属性再删除。
    /// 压缩包内常带只读文件（如 -r--r--r-- 的 txt），并行试解取消后直接 Directory.Delete 会失败并残留 .auto_unzip_* 临时目录。
    /// </summary>
    public static bool DeleteTreeForce(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                ClearReadOnly(path);
                File.Delete(path);
                return true;
            }
            if (!Directory.Exists(path)) return true;
            foreach (var dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(dir);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
                }
                catch (Exception) { }
            }
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                ClearReadOnly(file);
            Directory.Delete(path, true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>清空目录内容（保留目录本身）。</summary>
    public static void ClearDir(string directory)
    {
        try
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                try
                {
                    if (Directory.Exists(child)) DeleteTreeForce(child);
                    else { ClearReadOnly(child); File.Delete(child); }
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
    }

    /// <summary>列出目录下的直接子项（失败返回空）。</summary>
    public static List<string> ListEntries(string directory)
    {
        try { return Directory.EnumerateFileSystemEntries(directory).ToList(); }
        catch (Exception) { return new List<string>(); }
    }

    public static bool IsSingleFileDir(string path)
    {
        if (!Directory.Exists(path)) return false;
        var entries = ListEntries(path);
        return entries.Count == 1 && File.Exists(entries[0]);
    }

    /// <summary>解压结果里"只有一个文件"时返回这个文件，否则返回 null。</summary>
    public static string? SingleFilePayload(string stage, int maxDepth = 8)
    {
        var current = stage;
        for (int i = 0; i < maxDepth; i++)
        {
            var entries = ListEntries(current);
            if (entries.Count != 1) return null;
            var only = entries[0];
            if (File.Exists(only)) return only;
            if (!Directory.Exists(only)) return null;
            current = only;
        }
        return null;
    }

    /// <summary>在 folder 下得到一个不冲突的名字：a.txt → a(2).txt → …</summary>
    public static string UniqueTarget(string folder, string name)
    {
        var target = System.IO.Path.Combine(folder, name);
        if (!File.Exists(target) && !Directory.Exists(target)) return target;
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        var suffix = System.IO.Path.GetExtension(name);
        int index = 2;
        while (index < 10000)
        {
            var candidate = System.IO.Path.Combine(folder, $"{stem}({index}){suffix}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            index++;
        }
        return System.IO.Path.Combine(folder, $"{stem}_{DateTime.UtcNow.Ticks}{suffix}");
    }

    /// <summary>把 src 下的内容合并进 dst。</summary>
    public static string? MergeTree(string src, string dst, bool overwrite)
    {
        try
        {
            foreach (var entry in ListEntries(src))
            {
                var target = System.IO.Path.Combine(dst, System.IO.Path.GetFileName(entry));
                if (Directory.Exists(entry))
                {
                    if ((File.Exists(target) || Directory.Exists(target)) && !Directory.Exists(target))
                    {
                        if (!overwrite) continue;
                        ClearReadOnly(target);
                        File.Delete(target);
                    }
                    Directory.CreateDirectory(target);
                    var error = MergeTree(entry, target, overwrite);
                    if (error != null) return error;
                    try { Directory.Delete(entry); } catch (Exception) { }
                }
                else
                {
                    if (File.Exists(target) || Directory.Exists(target))
                    {
                        if (!overwrite) continue;
                        if (Directory.Exists(target)) Directory.Delete(target, true);
                        else { ClearReadOnly(target); File.Delete(target); }
                    }
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                    File.Move(entry, target);
                }
            }
        }
        catch (Exception ex) { return ex.Message; }
        return null;
    }

    /// <summary>把 entry 移到 folder 下（同名按 overwrite 决定覆盖/改名）。</summary>
    public static string? MoveInto(string entry, string folder, bool overwrite)
    {
        var name = System.IO.Path.GetFileName(entry);
        var target = System.IO.Path.Combine(folder, name);
        try
        {
            if (File.Exists(target) || Directory.Exists(target))
            {
                if (!overwrite)
                {
                    target = UniqueTarget(folder, name);
                }
                else if (Directory.Exists(target) && Directory.Exists(entry))
                {
                    var error = MergeTree(entry, target, overwrite);
                    if (error != null) return error;
                    try { Directory.Delete(entry); } catch (Exception) { }
                    return null;
                }
                else
                {
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    else { ClearReadOnly(target); File.Delete(target); }
                }
            }
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
            if (Directory.Exists(entry))
            {
                // [第四节 新想法 3] 自定义输出目录可能在另一块盘：Directory.Move 跨卷失败时回退逐文件合并
                try { Directory.Move(entry, target); }
                catch (Exception)
                {
                    var mergeError = MergeTree(entry, target, overwrite);
                    if (mergeError != null) return mergeError;
                    try { Directory.Delete(entry, true); } catch (Exception) { }
                }
            }
            else File.Move(entry, target);
        }
        catch (Exception ex) { return ex.Message; }
        return null;
    }

    /// <summary>把目录 src 整个搬到 dst。</summary>
    public static string? MoveDirAs(string src, string dst, bool overwrite)
    {
        try
        {
            if ((File.Exists(dst) || Directory.Exists(dst)) && !Directory.Exists(dst))
            {
                if (overwrite) { ClearReadOnly(dst); File.Delete(dst); }
                else dst = UniqueTarget(System.IO.Path.GetDirectoryName(dst)!, System.IO.Path.GetFileName(dst));
            }
            if (!File.Exists(dst) && !Directory.Exists(dst))
            {
                try { Directory.Move(src, dst); return null; }
                catch (Exception) { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dst)!); Directory.Move(src, dst); return null; }
            }
        }
        catch (Exception ex) { return ex.Message; }

        var error = MergeTree(src, dst, overwrite);
        if (error != null) return error;
        try { Directory.Delete(src); }
        catch (Exception ex) { return ex.Message; }
        return null;
    }

    /// <summary>把"每个子文件夹里都只有一个文件"的文件提到 container 里。</summary>
    public static int HoistSingleFileChildren(string container)
    {
        var entries = ListEntries(container);
        if (entries.Count == 0) return 0;
        if (entries.Any(e => !Directory.Exists(e))) return 0;
        if (entries.Any(e => !IsSingleFileDir(e))) return 0;

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in entries)
        {
            var inner = ListEntries(folder);
            if (inner.Count > 0)
            {
                var key = System.IO.Path.GetFileName(inner[0]).ToLowerInvariant();
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }

        int moved = 0;
        foreach (var folder in entries)
        {
            var inner = ListEntries(folder);
            if (inner.Count == 0) continue;
            var source = inner[0];
            var name = System.IO.Path.GetFileName(source);
            bool duplicated = counts.GetValueOrDefault(name.ToLowerInvariant()) > 1;
            string target;
            if (duplicated || File.Exists(System.IO.Path.Combine(container, name)) || Directory.Exists(System.IO.Path.Combine(container, name)))
            {
                var suffix = System.IO.Path.GetExtension(source);
                var baseName = System.IO.Path.GetFileName(folder) ?? System.IO.Path.GetFileNameWithoutExtension(source);
                target = UniqueTarget(container, suffix.Length > 0 ? baseName + suffix : baseName);
            }
            else
            {
                target = System.IO.Path.Combine(container, name);
            }
            try { File.Move(source, target); moved++; }
            catch (Exception) { continue; }
            try { Directory.Delete(folder); } catch (Exception) { }
        }
        return moved;
    }

    /// <summary>省略套娃：只要 container 里"只有一个文件夹"，就把它的内容提到 container。</summary>
    public static int CollapseSingleChain(string container)
    {
        int layers = 0;
        while (true)
        {
            var entries = ListEntries(container);
            if (entries.Count != 1 || !Directory.Exists(entries[0])) return layers;
            var inner = entries[0];
            var children = ListEntries(inner);
            if (children.Count == 0)
            {
                try { Directory.Delete(inner); } catch (Exception) { return layers; }
                layers++;
                continue;
            }
            var error = MergeTree(inner, container, true);
            if (error != null) return layers;
            try { Directory.Delete(inner); } catch (Exception) { return layers; }
            layers++;
        }
    }

    /// <summary>把 inner 里的内容合并进 parent，同名不覆盖（冲突改名 xx(2)）。</summary>
    public static int MergeUpSafe(string inner, string parent)
    {
        int moved = 0;
        foreach (var entry in ListEntries(inner))
        {
            var name = System.IO.Path.GetFileName(entry);
            var target = System.IO.Path.Combine(parent, name);
            if (File.Exists(target) || Directory.Exists(target))
            {
                if (Directory.Exists(entry) && Directory.Exists(target))
                {
                    MergeUpSafe(entry, target);
                    try { Directory.Delete(entry); } catch (Exception) { }
                    continue;
                }
                target = UniqueTarget(parent, name);
            }
            try
            {
                if (Directory.Exists(entry)) Directory.Move(entry, target);
                else File.Move(entry, target);
                moved++;
            }
            catch (Exception) { continue; }
        }
        return moved;
    }

    /// <summary>省略"同名套娃"：任何目录里若还有同名的子目录，就把子目录内容合并上来。</summary>
    public static int FlattenSameNameNesting(string root, int maxDepth = 16)
    {
        int layers = 0;

        void Walk(string folder, int depth)
        {
            if (depth > maxDepth) return;
            foreach (var child in ListEntries(folder))
                if (Directory.Exists(child))
                    Walk(child, depth + 1);

            for (int i = 0; i < maxDepth; i++)
            {
                var same = ListEntries(folder)
                    .Where(item => Directory.Exists(item) &&
                        string.Equals(System.IO.Path.GetFileName(item), System.IO.Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (same.Count == 0) return;
                bool progressed = false;
                foreach (var inner in same)
                {
                    Walk(inner, depth + 1);
                    MergeUpSafe(inner, folder);
                    try { Directory.Delete(inner); } catch (Exception) { continue; }
                    layers++;
                    progressed = true;
                }
                if (!progressed) return;
            }
        }

        Walk(root, 0);
        return layers;
    }

    /// <summary>把 source 下所有文件摊到 target 根，目录只留空骨架；同名冲突按 overwrite 决定覆盖或改名。</summary>
    public static (int moved, string? error) FlattenFilesInto(string source, string target, bool overwrite = false)
    {
        int moved = 0;
        foreach (var item in ArchiveSniff.IterFiles(source))
        {
            var name = System.IO.Path.GetFileName(item);
            var destination = System.IO.Path.Combine(target, name);
            if (File.Exists(destination) || Directory.Exists(destination))
            {
                if (!overwrite)
                {
                    destination = UniqueTarget(target, name);
                }
                else
                {
                    try
                    {
                        if (Directory.Exists(destination)) Directory.Delete(destination, true);
                        else { ClearReadOnly(destination); File.Delete(destination); }
                    }
                    catch (Exception ex)
                    {
                        return (moved, ex.Message);
                    }
                }
            }
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
                File.Move(item, destination);
                moved++;
            }
            catch (Exception ex)
            {
                return (moved, ex.Message);
            }
        }
        return (moved, null);
    }

    /// <summary>删掉 root 内部所有空目录（root 自己保留）。</summary>
    public static void PruneEmptyDirs(string root)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
    }

    /// <summary>
    /// [v3.6.0+] 去掉名称中的括号密码段（与默认括号规则 6 种情形对应）：
    /// 成对括号 ()/（） 及混用、尾部只有前半括号（xxx(密码）、开头只有后半括号（密码)xxx）。
    /// </summary>
    public static string StripPasswordBrackets(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var result = System.Text.RegularExpressions.Regex.Replace(text, @"[（(][^（）()]{1,64}[）)]", "");
        // 开头只有后半括号：密码)xxx → xxx
        result = System.Text.RegularExpressions.Regex.Replace(result, @"^[^（）()]{1,64}[）)]", "");
        // 结尾只有前半括号：xxx(密码 → xxx
        result = System.Text.RegularExpressions.Regex.Replace(result, @"[（(][^（）()]{1,64}$", "");
        return result.Trim();
    }

    /// <summary>压缩包名去掉分卷号与压缩后缀，用作解压出来的文件夹名。</summary>
    /// [v3.0.0+] stripPasswordBracket：成功后清理名称中的密码括号（兼容 ()/（） 及混用）。
    /// [v3.6.0+] 括号清理统一走 <see cref="StripPasswordBrackets"/>（含开头只有后半括号等 6 种情形）。
    public static string ArchiveStem(string path, bool stripPasswordBracket = false)
    {
        var name = System.IO.Path.GetFileName(path);
        var info = VolumeDetect.SplitVolumeInfo(path);
        if (info != null) name = info.Value.stem;
        var exts = FileTypes.ArchiveExts.OrderByDescending(e => e.Length).ToList();
        for (int i = 0; i < 3; i++)
        {
            var low = name.ToLowerInvariant();
            bool stripped = false;
            foreach (var ext in exts)
            {
                if (low.EndsWith(ext) && name.Length > ext.Length)
                {
                    name = name[..^ext.Length];
                    stripped = true;
                    break;
                }
            }
            if (!stripped) break;
        }
        var result = name.Trim();
        if (stripPasswordBracket)
            result = StripPasswordBrackets(result);
        return result.Length > 0 ? result : System.IO.Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>
    /// [v3.4.2+] apate 还原产物（压缩包/文件夹）的主干名：先去掉最外层伪装后缀，再剥掉残留的压缩包后缀。
    /// 例：xxx.7Z.mp4 → xxx.7Z → xxx；abc.zip.mp4 → abc；普通单后缀 xxx.mp4 → xxx。
    /// 与 <see cref="ArchiveStem"/> 同口径（不区分大小写、最多连剥 3 层），但不读磁盘。
    /// [v3.6.0+] 同时去掉名称中的括号密码段（xxx(密码).7z.mp4 → xxx）。
    /// </summary>
    public static string RestoredArchiveStem(string sourcePath)
    {
        var raw = System.IO.Path.GetFileNameWithoutExtension(sourcePath) ?? "";
        var name = raw;
        var extList = FileTypes.ArchiveExts.OrderByDescending(e => e.Length).ToList();
        // [v4.1.5] 交替剥离「压缩包后缀」与「重复媒体/图片伪装后缀」（如 a.7z.mp4、a.mp4.mp4.mp4），
        // 直到都不再变化为止，避免多层 apate 常见命名在还原后残留 .mp4.mp4 到文件夹/文件名里。
        for (int guard = 0; guard < 8; guard++)
        {
            bool changed = false;
            foreach (var ext in extList)
            {
                if (name.Length > ext.Length && name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    name = name[..^ext.Length];
                    changed = true;
                    break;
                }
            }
            if (!changed)
            {
                var stripped = ApateSniff.StripTrailingDisguiseSuffixes(name);
                if (stripped.Length > 0 && stripped.Length < name.Length)
                {
                    name = stripped;
                    changed = true;
                }
            }
            if (!changed) break;
        }
        name = name.Trim();
        var noBracket = StripPasswordBrackets(name);
        if (noBracket.Length > 0) name = noBracket;
        return name.Length > 0 ? name : raw;
    }

    /// <summary>计算文件 SHA-256（失败返回空字符串）。</summary>
    public static string FileSha256(string path)
    {
        try
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>递归复制目录（对应 Python shutil.copytree；目标不存在才复制）。</summary>
    public static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var entry in ListEntries(src))
        {
            var target = System.IO.Path.Combine(dst, System.IO.Path.GetFileName(entry));
            if (Directory.Exists(entry))
                CopyDirectory(entry, target);
            else
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                File.Copy(entry, target, true);
            }
        }
    }
}
