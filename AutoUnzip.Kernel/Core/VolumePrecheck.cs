using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
namespace AutoUnzip.Kernel;
public static class VolumePrecheck
{
    private static readonly HashSet<string> DisguiseImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".jfif",
    };
    private static readonly Regex RarPartRe = new(@"^(?<stem>.+)\.part(?<num>\d{1,4})\.rar$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ZipDiskRe = new(@"^(?<stem>.+)\.z(?<num>\d{2,3})$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex VolumesRe = new(@"^\s*Volumes\s*=\s*(?<n>\d+)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);
    public sealed record PartInfo(
        string GroupKey,
        string Stem,
        int Number,
        int Width,
        string Path,
        bool IsRarPart = false,
        bool IsZipDisk = false);
    public sealed record GroupCheck(
        string Key,
        string Representative,
        List<string> Members,
        List<int> Missing,
        int Width,
        bool IsZipDisk,
        string Stem,
        bool TailMissing,
        string Detail)
    {
        public bool Complete => Missing.Count == 0 && !TailMissing;
    }
    public static PartInfo? Parse(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        if (name.Length == 0) return null;
        var rar = RarPartRe.Match(name);
        if (rar.Success && int.TryParse(rar.Groups["num"].Value, out var rnum))
        {
            var w = rar.Groups["num"].Value.Length;
            var stem = rar.Groups["stem"].Value;
            return new PartInfo($"rar|{stem.ToLowerInvariant()}|{w}", stem, rnum, w, path, IsRarPart: true);
        }
        var zd = ZipDiskRe.Match(name);
        if (zd.Success && int.TryParse(zd.Groups["num"].Value, out var znum))
        {
            var w = zd.Groups["num"].Value.Length;
            var stem = zd.Groups["stem"].Value;
            return new PartInfo($"zdisk|{stem.ToLowerInvariant()}|{w}", stem, znum, w, path, IsZipDisk: true);
        }
        var info = VolumeDetect.SplitVolumeInfo(path);
        if (info == null || !int.TryParse(info.Value.number, out var num)) return null;
        return new PartInfo(
            VolumeDetect.VolumeGroupKey(path) ?? "",
            info.Value.stem,
            num,
            info.Value.number.Length,
            path);
    }
    public static string GroupScopeKey(string path, IEnumerable<string>? pool = null)
    {
        var part = Parse(path);
        if (part == null) return "";
        var dir = Path.GetDirectoryName(path) ?? "";
        var dirKey = VolumeDetect.NormalizeDirKey(dir);
        var sameDir = new List<string>();
        try
        {
            if (Directory.Exists(dir))
                foreach (var f in Directory.GetFiles(dir))
                {
                    var p = Parse(f);
                    if (p != null && p.GroupKey == part.GroupKey) sameDir.Add(f);
                }
        }
        catch (Exception) { }
        if (pool != null)
            foreach (var item in pool)
            {
                var p = Parse(item);
                if (p == null || p.GroupKey != part.GroupKey) continue;
                var itemDir = VolumeDetect.NormalizeDirKey(Path.GetDirectoryName(item));
                if (string.Equals(itemDir, dirKey, StringComparison.OrdinalIgnoreCase) &&
                    !sameDir.Contains(item, StringComparer.OrdinalIgnoreCase))
                    sameDir.Add(item);
            }
        if (!sameDir.Contains(path, StringComparer.OrdinalIgnoreCase)) sameDir.Add(path);
        bool complete = VolumeDetect.IsCompleteDirectoryGroup(sameDir);
        return complete ? $"dir|{dirKey}|{part.GroupKey}" : $"xdir|{part.GroupKey}";
    }
    public static string ScopeKeyFromMembers(string path, IEnumerable<string> members)
    {
        var baseKey = Parse(path)?.GroupKey ?? VolumeDetect.VolumeGroupKey(path) ?? "";
        if (baseKey.Length == 0) return "";
        var dirKey = VolumeDetect.NormalizeDirKey(Path.GetDirectoryName(path));
        var list = members.ToList();
        bool sameDirAll = list.Count >= 2 && list.All(m =>
            string.Equals(VolumeDetect.NormalizeDirKey(Path.GetDirectoryName(m)), dirKey, StringComparison.OrdinalIgnoreCase));
        return sameDirAll ? $"dir|{dirKey}|{baseKey}" : $"xdir|{baseKey}";
    }
    public static bool NeedsPrecheck(string path, IEnumerable<string>? pool = null)
    {
        var part = Parse(path);
        if (part == null) return false;
        if (part.IsRarPart || part.IsZipDisk) return true;
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ext.Length >= 3 && ext[1..].All(c => c is >= '0' and <= '9'))
        {
            if (part.Width <= 3) return true;
            return (pool != null && HasPeer(part, pool)) || ArchiveSniff.HeaderIsArchiveOrPrefixed(path);
        }
        if (DisguiseImageExts.Contains(ext) && part.Width == 3) return true;
        if (pool != null && HasPeer(part, pool)) return true;
        return ArchiveSniff.HeaderIsArchiveOrPrefixed(path);
    }
    private static bool HasPeer(PartInfo part, IEnumerable<string> pool)
    {
        foreach (var item in pool)
        {
            var other = Parse(item);
            if (other != null && other.GroupKey == part.GroupKey && other.Number != part.Number)
                return true;
        }
        return false;
    }
    public static List<string> BuildSearchPool(IEnumerable<string> directPaths,
        IEnumerable<string>? batchPaths = null, int limit = 20000, int maxSubDepth = 3)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirs = new List<string>();
        void AddFile(string p)
        {
            try { if (File.Exists(p)) files.Add(Path.GetFullPath(p)); }
            catch (Exception) { }
        }
        void AddRoot(string p)
        {
            try
            {
                if (!File.Exists(p)) return;
                var full = Path.GetFullPath(p);
                files.Add(full);
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir) && !dirs.Contains(dir, StringComparer.OrdinalIgnoreCase))
                    dirs.Add(dir);
            }
            catch (Exception) { }
        }
        foreach (var p in directPaths) AddRoot(p);
        if (batchPaths != null)
            foreach (var p in batchPaths) AddFile(p);
        foreach (var dir in dirs.ToList())
        {
            if (files.Count >= limit) return files.ToList();
            try
            {
                foreach (var f in Directory.GetFiles(dir)) AddFile(f);
            }
            catch (Exception) { }
        }
        var seenDirs = new HashSet<string>(dirs, StringComparer.OrdinalIgnoreCase);
        var frontier = dirs.ToList();
        for (int depth = 1; depth <= maxSubDepth && frontier.Count > 0 && files.Count < limit; depth++)
        {
            var next = new List<string>();
            foreach (var dir in frontier)
            {
                if (files.Count >= limit) break;
                string[] subs;
                try { subs = Directory.GetDirectories(dir); }
                catch (Exception) { continue; }
                foreach (var sub in subs)
                {
                    if (files.Count >= limit) break;
                    var name = Path.GetFileName(sub);
                    if (name.StartsWith(FileOps.StagePrefix, StringComparison.Ordinal)) continue;
                    if (!seenDirs.Add(sub)) continue;
                    next.Add(sub);
                    try
                    {
                        foreach (var f in Directory.GetFiles(sub)) AddFile(f);
                    }
                    catch (Exception) { }
                }
            }
            frontier = next;
        }
        return files.ToList();
    }
    public static GroupCheck CheckGroup(string representative,
        IEnumerable<string> pool, string? sevenZipExe = null)
    {
        var repPart = Parse(representative)
            ?? throw new ArgumentException("不是已知分卷命名", nameof(representative));
        var key = repPart.GroupKey;
        var repDir = Path.GetDirectoryName(representative) ?? "";
        var sameKey = new List<string>();
        foreach (var p in pool)
        {
            var part0 = Parse(p);
            if (part0 != null && part0.GroupKey == key) sameKey.Add(p);
        }
        var byDir = sameKey.GroupBy(p => Path.GetDirectoryName(p) ?? "", StringComparer.OrdinalIgnoreCase).ToList();
        var completeDirs = byDir.Where(g => VolumeDetect.IsCompleteDirectoryGroup(g)).Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool repDirComplete = completeDirs.Contains(repDir);
        var members = new Dictionary<int, string>();
        foreach (var p in sameKey)
        {
            var pDir = Path.GetDirectoryName(p) ?? "";
            if (repDirComplete)
            {
                if (!string.Equals(pDir, repDir, StringComparison.OrdinalIgnoreCase)) continue;
            }
            else if (!string.Equals(pDir, repDir, StringComparison.OrdinalIgnoreCase) && completeDirs.Contains(pDir))
            {
                continue;
            }
            var part = Parse(p);
            if (part == null) continue;
            if (members.TryGetValue(part.Number, out var existing))
            {
                bool better = string.Equals(pDir, repDir, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(Path.GetDirectoryName(existing), repDir, StringComparison.OrdinalIgnoreCase);
                if (!better) continue;
            }
            members[part.Number] = p;
        }
        members.TryAdd(repPart.Number, representative);
        string? zipMainPath = null;
        int startAt = repPart.IsZipDisk ? 0 : 1;
        if (repPart.IsZipDisk)
        {
            var dir = Path.GetDirectoryName(representative) ?? "";
            foreach (var ext in new[] { ".zip", ".7z" })
            {
                var main = Path.Combine(dir, repPart.Stem + ext);
                if (File.Exists(main)) { zipMainPath = main; members[0] = main; break; }
            }
            if (zipMainPath == null)
                foreach (var p in pool)
                {
                    var fn = Path.GetFileNameWithoutExtension(p);
                    if (string.Equals(fn, repPart.Stem, StringComparison.OrdinalIgnoreCase)
                        && Path.GetExtension(p).Equals(".zip", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(p))
                    { zipMainPath = p; members[0] = p; break; }
                }
        }
        var found = members.Keys.OrderBy(n => n).ToList();
        int max = found.Count > 0 ? found.Max() : repPart.Number;
        var missing = new List<int>();
        for (int n = startAt; n <= max; n++)
            if (!members.ContainsKey(n)) missing.Add(n);
        var orderedPaths = found.Select(n => members[n]).ToList();
        string lead = orderedPaths.FirstOrDefault() ?? representative;
        bool tailMissing = false;
        int? expectedTotal = null;
        bool sameDir = orderedPaths.Count > 0 &&
            orderedPaths.All(p => string.Equals(Path.GetDirectoryName(p),
                Path.GetDirectoryName(lead), StringComparison.OrdinalIgnoreCase));
        if (missing.Count == 0 && sameDir && !string.IsNullOrEmpty(sevenZipExe) && File.Exists(sevenZipExe))
        {
            var (volumes, unexpectedEnd) = ProbeExpectedVolumes(lead, sevenZipExe);
            expectedTotal = volumes;
            if (volumes.HasValue && volumes.Value > orderedPaths.Count)
            {
                int firstTail = max + 1;
                int lastTail = repPart.IsZipDisk ? volumes.Value - 1 : volumes.Value;
                for (int n = firstTail; n <= lastTail; n++)
                    if (!members.ContainsKey(n)) missing.Add(n);
            }
            else if (unexpectedEnd)
            {
                tailMissing = true;
            }
        }
        var sortedMembers = found.Select(n => members[n]).ToList();
        var detail = BuildDetail(repPart, members, missing, tailMissing, expectedTotal);
        return new GroupCheck(key, lead, sortedMembers, missing, repPart.Width,
            repPart.IsZipDisk, repPart.Stem, tailMissing, detail);
    }
    private static string BuildDetail(PartInfo part, Dictionary<int, string> members,
        List<int> missing, bool tailMissing, int? expectedTotal)
    {
        var w = part.Width;
        string Num(int n) => n.ToString().PadLeft(w, '0');
        var prefix = part.IsZipDisk
            ? $"分卷不完整（{part.Stem}.zip / .z{Num(1)}…）："
            : $"分卷不完整（{part.Stem}.{Num(1)}…）：";
        var parts = new List<string>();
        if (missing.Count > 0)
        {
            var names = missing.Select(n => part.IsZipDisk
                ? (n == 0 ? part.Stem + ".zip" : ".z" + Num(n))
                : "." + Num(n)).ToList();
            if (names.Count > 0) parts.Add("缺少 " + string.Join("、", names));
        }
        if (tailMissing) parts.Add("缺少后续分卷（无法读取完整目录）");
        if (parts.Count == 0) return prefix + "分卷不完整";
        var found = members.Keys.OrderBy(n => n).ToList();
        var foundDesc = found.Count > 0
            ? $"已找到 {found.Count} 卷（{Num(found[0])}–{Num(found[^1])}）"
            : "未找到任何分卷";
        var expectDesc = expectedTotal.HasValue ? $"，应为 {expectedTotal.Value} 卷" : "";
        return prefix + string.Join("；", parts) + $"；{foundDesc}{expectDesc}";
    }
    private static (int? volumes, bool unexpectedEnd) ProbeExpectedVolumes(string firstVolume, string sevenZipExe)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = sevenZipExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            psi.ArgumentList.Add("l");
            psi.ArgumentList.Add("-slt");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(firstVolume);
            using var proc = new Process { StartInfo = psi };
            if (!proc.Start()) return (null, false);
            proc.StandardInput.Close();
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(6000))
            {
                try { proc.Kill(true); } catch (Exception) { }
                return (null, false);
            }
            var text = outTask.Result + "\n" + errTask.Result;
            var m = VolumesRe.Match(text);
            int? volumes = m.Success && int.TryParse(m.Groups["n"].Value, out var n) ? n : null;
            bool unexpectedEnd = text.IndexOf("Unexpected end of archive", StringComparison.OrdinalIgnoreCase) >= 0;
            return (volumes, unexpectedEnd);
        }
        catch (Exception) { return (null, false); }
    }
}
