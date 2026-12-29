using System.IO;
using System.Security.Cryptography;
namespace AutoUnzip.Kernel;
public static class FileOps
{
    public const string StagePrefix = ".auto_unzip_";
    public const string MoveFailedDirName = "移动失败";
    public const string ContextMarkerName = ".auto_unzip_context.txt";
    private static int _stageCounter = 0;
    public static void WriteContextMarker(string stageDir, string rootPath, string rootName)
    {
        try
        {
            var marker = Path.Combine(stageDir, ContextMarkerName);
            File.WriteAllLines(marker, new[] { rootPath ?? "", rootName ?? "" }, new System.Text.UTF8Encoding(false));
        }
        catch (Exception) { }
    }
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
    public static int NextStageCounter() => Interlocked.Increment(ref _stageCounter);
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
    public static string StripPasswordBrackets(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var result = System.Text.RegularExpressions.Regex.Replace(text, @"[（(][^（）()]{1,64}[）)]", "");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"^[^（）()]{1,64}[）)]", "");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"[（(][^（）()]{1,64}$", "");
        return result.Trim();
    }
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
    public static string RestoredArchiveStem(string sourcePath)
    {
        var raw = System.IO.Path.GetFileNameWithoutExtension(sourcePath) ?? "";
        var name = raw;
        var extList = FileTypes.ArchiveExts.OrderByDescending(e => e.Length).ToList();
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
