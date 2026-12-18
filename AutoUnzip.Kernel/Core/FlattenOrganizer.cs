using System.Text.RegularExpressions;

namespace AutoUnzip.Kernel;

/// <summary>平摊整理结果统计（三模式共用）。</summary>
public sealed class FlattenReport
{
    public int Moved;         // 移入外层的文件数（模式一/二）
    public int Renamed;        // 就地重命名的外层文件数（加标记）
    public int DupRecycled;    // 纯重复文件移入回收站
    public int DirRecycled;    // 搬空的子文件夹移入回收站
    public int Restored;       // 模式三：恢复原名
    public int Failed;
    public List<string> Logs { get; } = new();
    public string? Error;

    public string Summary =>
        $"移动 {Moved} 个、重命名 {Renamed} 个、重复进回收站 {DupRecycled} 个" +
        (DirRecycled > 0 ? $"、空文件夹进回收站 {DirRecycled} 个" : "") +
        (Restored > 0 ? $"、恢复 {Restored} 个" : "") +
        (Failed > 0 ? $"、失败 {Failed} 个" : "");
}

/// <summary>
/// [v3.1.0+] 批量文件夹平摊整理（三模式）核心算法（三-四）。
/// 纯逻辑、无 UI 依赖；直接操作用户原目录（需求明确「直接整理拖入目录、结果落回原目录」，
/// 不走插件临时副本模式，由主程序专属流程在后台线程调用）。
///
/// 标记约定（模式一/二产出、模式三识别）：
///   -_x      同名不同内容（x 为同名序号，从 1 起；同名且哈希不同的文件全部加）
///   !_-_x_   不同名但内容相同（x 为组号，从 1 起；组内所有文件统一加前缀）
///
/// 哈希并行有上限（4 线程），不单核吃满；回收站批量分块调用，全部可还原。
/// </summary>
public static class FlattenOrganizer
{
    private const int HashWorkers = 4;
    private const int RecycleChunk = 32;
    private static readonly Regex PrefixRe = new(@"^!_-_(\d+)_", RegexOptions.Compiled);
    private static readonly Regex SuffixRe = new(@"_-_(\d+)$", RegexOptions.Compiled);

    // ---------------- 模式一：正常平摊（名字不改） ----------------
    public static FlattenReport RunMode1(string root) => RunFlatten(root, renameToSubdir: false);

    // ---------------- 模式二：重命名平摊（文件名改为子文件夹名） ----------------
    public static FlattenReport RunMode2(string root) => RunFlatten(root, renameToSubdir: true);

    // ---------------- 模式三：检查恢复 ----------------
    public static FlattenReport RunMode3(IEnumerable<string> paths)
    {
        var report = new FlattenReport();
        try
        {
            var universe = new List<string>();
            foreach (var raw in paths)
            {
                if (File.Exists(raw)) universe.Add(Path.GetFullPath(raw));
                else if (Directory.Exists(raw))
                {
                    try { universe.AddRange(Directory.EnumerateFiles(raw, "*", SearchOption.AllDirectories)); }
                    catch (Exception ex) { report.Failed++; report.Logs.Add($"遍历失败：{raw} - {ex.Message}"); }
                }
            }
            if (universe.Count == 0)
            {
                report.Logs.Add("没有找到可检查的文件");
                return report;
            }
            report.Logs.Add($"检查恢复：共 {universe.Count} 个文件（只动带 -_x / !_-_x_ 标记的文件）");

            // 1) !_-_x_ 前缀：本次拖入里该组号只剩 1 个文件时，删掉前缀恢复原名
            var prefixGroups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var file in universe)
            {
                var m = PrefixRe.Match(FileName(file));
                if (!m.Success) continue;
                var key = m.Groups[1].Value;
                if (!prefixGroups.TryGetValue(key, out var list)) prefixGroups[key] = list = new();
                list.Add(file);
            }
            foreach (var members in prefixGroups.Values)
            {
                if (members.Count != 1) continue;
                var file = members[0];
                var name = FileName(file);
                var target = name[PrefixRe.Match(name).Length..];
                if (target.Length == 0) continue;
                var dest = Combine(DirName(file), target);
                if (File.Exists(dest)) { report.Logs.Add($"跳过恢复：{name} → 目标名已存在（{target}）"); continue; }
                try { File.Move(file, dest); report.Restored++; report.Logs.Add($"恢复前缀：{name} → {target}"); }
                catch (Exception ex) { report.Failed++; report.Logs.Add($"恢复失败：{name} - {ex.Message}"); }
            }

            // 2) -_x 后缀：去掉后缀后基础名已无重复时，删掉后缀恢复原名
            int EffectBase(string file)
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                var pm = PrefixRe.Match(stem);
                if (pm.Success) stem = stem[pm.Length..];
                var sm = SuffixRe.Match(stem);
                if (sm.Success) stem = stem[..sm.Index];
                return stem.GetHashCode(StringComparison.OrdinalIgnoreCase);
            }
            var baseCounts = new Dictionary<int, int>();
            foreach (var file in universe)
            {
                var b = EffectBase(file);
                baseCounts[b] = baseCounts.GetValueOrDefault(b) + 1;
            }
            foreach (var file in universe)
            {
                var name = FileName(file);
                var stem = Path.GetFileNameWithoutExtension(file);
                var sm = SuffixRe.Match(stem);
                if (!sm.Success) continue;
                var restoredStem = stem[..sm.Index];
                if (restoredStem.Length == 0) continue;
                if (baseCounts.GetValueOrDefault(EffectBase(file)) > 1) continue; // 基础名仍有重复
                var target = restoredStem + Path.GetExtension(name);
                var dest = Combine(DirName(file), target);
                if (File.Exists(dest)) { report.Logs.Add($"跳过恢复：{name} → 目标名已存在（{target}）"); continue; }
                try { File.Move(file, dest); report.Restored++; report.Logs.Add($"恢复后缀：{name} → {target}"); }
                catch (Exception ex) { report.Failed++; report.Logs.Add($"恢复失败：{name} - {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            report.Error = ex.Message;
            report.Failed++;
            report.Logs.Add($"异常：{ex.Message}");
        }
        return report;
    }

    // ---------------- 模式一/二共用平摊实现 ----------------
    private static FlattenReport RunFlatten(string root, bool renameToSubdir)
    {
        var report = new FlattenReport();
        try
        {
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(root))
            {
                report.Error = "输入不是文件夹";
                report.Failed++;
                return report;
            }
            var subdirs = Directory.EnumerateDirectories(root)
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
            if (subdirs.Count == 0)
            {
                report.Logs.Add($"没有子文件夹可平摊：{FileName(root)}");
                return report;
            }
            report.Logs.Add($"{(renameToSubdir ? "模式二·重命名平摊" : "模式一·正常平摊")}：{FileName(root)}，子文件夹 {subdirs.Count} 个");

            // 收集：外层已有文件 + 各子文件夹里的全部文件（递归）
            var outer = Directory.EnumerateFiles(root).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            var candidates = new List<string>();
            foreach (var sub in subdirs)
            {
                try { candidates.AddRange(Directory.EnumerateFiles(sub, "*", SearchOption.AllDirectories)); }
                catch (Exception ex) { report.Logs.Add($"遍历子文件夹失败：{FileName(sub)} - {ex.Message}"); }
            }
            candidates.Sort(StringComparer.OrdinalIgnoreCase);
            var candidateSet = candidates.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (candidates.Count == 0 && outer.Count == 0)
                report.Logs.Add("子文件夹里没有文件");

            // 哈希（外层 + 候选，按位置并行，上限 4 线程；哈希失败的文件视为互不相同）
            var all = outer.Concat(candidates).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var hashArr = new string[all.Count];
            Parallel.For(0, all.Count, new ParallelOptions { MaxDegreeOfParallelism = HashWorkers }, i =>
            {
                var h = FileOps.FileSha256(all[i]);
                hashArr[i] = h.Length > 0 ? h : Guid.NewGuid().ToString("N");
            });
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < all.Count; i++) hashes[all[i]] = hashArr[i];

            // 目标名：模式一 = 原名；模式二 = 所在子文件夹名（多个文件加 -_x 序号，从 1 起）
            var finalName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (renameToSubdir)
            {
                foreach (var sub in subdirs)
                {
                    var prefix = sub + Path.DirectorySeparatorChar;
                    var members = candidates.Where(c => c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
                    var baseName = FileName(sub);
                    var seq = 0;
                    foreach (var file in members)
                        finalName[file] = members.Count == 1
                            ? baseName + Path.GetExtension(file)
                            : $"{baseName}_-_{++seq}{Path.GetExtension(file)}";
                }
            }
            foreach (var file in outer) finalName[file] = FileName(file);
            foreach (var file in candidates)
                if (!finalName.ContainsKey(file)) finalName[file] = FileName(file);

            // ① 名字分组（外层在前、候选按序）→ 纯重复回收；同名不同内容 → 全部加 -_x
            var nameGroups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in outer.Concat(candidates))
            {
                var n = finalName[file];
                if (!nameGroups.TryGetValue(n, out var list)) nameGroups[n] = list = new();
                list.Add(file);
            }
            var dups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var members in nameGroups.Values)
            {
                var byHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var kept = new List<string>();
                foreach (var file in members)
                {
                    var h = hashes[file];
                    if (byHash.TryGetValue(h, out var first))
                    {
                        // 名字+哈希都一致 → 后移的那个移入回收站（外层文件永远算“先到”，不会被回收）
                        if (candidateSet.Contains(file))
                        {
                            dups.Add(file);
                            report.Logs.Add($"纯重复：{FileName(file)} 与 {FileName(first)} 相同，移入回收站");
                        }
                        else kept.Add(file);
                        continue;
                    }
                    byHash[h] = file;
                    kept.Add(file);
                }
                if (kept.Count >= 2)
                {
                    var seq = 0;
                    foreach (var file in kept)
                    {
                        var old = finalName[file];
                        var stem = Path.GetFileNameWithoutExtension(old);
                        var ext = Path.GetExtension(old);
                        finalName[file] = $"{stem}_-_{++seq}{ext}";
                        report.Logs.Add(candidateSet.Contains(file)
                            ? $"同名不同内容：{old} → {finalName[file]}"
                            : $"外层重名改标记：{old} → {finalName[file]}");
                    }
                }
            }

            // ② 哈希分组（去重后的外层 + 候选一起）→ 名字不同但内容一致 → 全组加前缀 !_-_x_
            var hashGroups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in outer.Concat(candidates))
            {
                if (dups.Contains(file)) continue;
                if (!hashGroups.TryGetValue(hashes[file], out var list)) hashGroups[hashes[file]] = list = new();
                list.Add(file);
            }
            var groupNo = 0;
            foreach (var list in hashGroups.Values.Where(l => l.Count >= 2))
            {
                groupNo++;
                foreach (var file in list) finalName[file] = $"!_-_{groupNo}_{finalName[file]}";
                report.Logs.Add($"内容相同（第 {groupNo} 组）：{list.Count} 个文件统一加前缀 !_-_{groupNo}_");
            }

            // ③ 执行：回收纯重复 → 外层就地改名 → 候选移入外层 → 搬空子文件夹回收
            RecycleChunks(dups.ToList(), report, isDir: false);
            foreach (var file in outer)
            {
                if (dups.Contains(file)) continue;
                var want = Combine(root, finalName[file]);
                if (string.Equals(want, file, StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Move(file, want); report.Renamed++; report.Logs.Add($"重命名：{FileName(file)} → {finalName[file]}"); }
                catch (Exception ex) { report.Failed++; report.Logs.Add($"重命名失败：{FileName(file)} - {ex.Message}"); }
            }
            foreach (var file in candidates)
            {
                if (dups.Contains(file)) continue;
                var want = Combine(root, finalName[file]);
                if (File.Exists(want) || Directory.Exists(want))
                {
                    want = FileOps.UniqueTarget(root, finalName[file]); // 理论上不冲突；保险避让
                    report.Logs.Add($"目标名已存在，已自动避让：{FileName(file)} → {FileName(want)}");
                }
                try
                {
                    File.Move(file, want);
                    report.Moved++;
                    report.Logs.Add($"移动：{GetRelative(root, file)} → {FileName(want)}");
                }
                catch (Exception ex) { report.Failed++; report.Logs.Add($"移动失败：{GetRelative(root, file)} - {ex.Message}"); }
            }

            // ④ 搬空的子文件夹 → 回收站（还有文件残留的保留）
            var emptied = new List<string>();
            foreach (var sub in subdirs)
            {
                bool hasFile;
                try { hasFile = Directory.EnumerateFiles(sub, "*", SearchOption.AllDirectories).Any(); }
                catch (Exception) { hasFile = true; }
                if (hasFile) { report.Logs.Add($"子文件夹未搬空，已保留：{FileName(sub)}"); continue; }
                emptied.Add(sub);
            }
            RecycleChunks(emptied, report, isDir: true);
            if (emptied.Count > 0)
                report.Logs.Add($"搬空的子文件夹 {emptied.Count} 个已移入回收站（可还原）");
        }
        catch (Exception ex)
        {
            report.Error = ex.Message;
            report.Failed++;
            report.Logs.Add($"异常：{ex.Message}");
        }
        return report;
    }

    /// <summary>分块移入回收站（SHFileOperation 单次路径长度有限，分块防超限）；只对成功块计数。</summary>
    private static void RecycleChunks(List<string> paths, FlattenReport report, bool isDir)
    {
        for (var i = 0; i < paths.Count; i += RecycleChunk)
        {
            var chunk = paths.Skip(i).Take(RecycleChunk).ToList();
            var err = ShellInterop.RecyclePaths(chunk);
            if (err != null)
            {
                report.Failed += chunk.Count;
                foreach (var p in chunk) report.Logs.Add($"移入回收站失败：{FileName(p)} - {err}");
            }
            else if (isDir) report.DirRecycled += chunk.Count;
            else report.DupRecycled += chunk.Count;
        }
    }

    private static string FileName(string path) => Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    private static string DirName(string path) => Path.GetDirectoryName(path) ?? path;
    private static string Combine(string dir, string name) => Path.Combine(dir, name);
    private static string GetRelative(string root, string file)
    {
        try { var rel = Path.GetRelativePath(root, file); return rel; }
        catch (Exception) { return FileName(file); }
    }
}
