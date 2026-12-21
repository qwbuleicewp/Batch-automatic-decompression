using System.Diagnostics;
using System.IO;

namespace AutoUnzip.Kernel;

/// <summary>[v3.7.0+] 合并查重条目的在线状态。</summary>
public enum DupEntryStatus
{
    Online,
    Cold,
    Invalid,
    NewFile,
}

/// <summary>[v3.7.0+] 合并查重条目（Krokiet 缓存 / 本软件解压记录 / 扫描到的新文件）。</summary>
public sealed class DupEntry
{
    public string Path { get; set; } = "";
    public string Name => System.IO.Path.GetFileName(Path);
    public long Size { get; set; }
    public long ModifiedDate { get; set; }
    public string Blake3 { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Crc32 { get; set; } = "";
    /// <summary>来源：Krokiet / 解压记录 / Krokiet+解压记录 / 新文件。</summary>
    public string Source { get; set; } = "";
    public DupEntryStatus Status { get; set; } = DupEntryStatus.Invalid;
    /// <summary>按冷盘/在线清理策略后是否保留在记录集合里（false = 已清理的失效/冷盘记录，仅用于展示）。</summary>
    public bool Retained { get; set; } = true;
    public string Note { get; set; } = "";
    public bool Exists { get; set; }

    public string StatusLabel => Status switch
    {
        DupEntryStatus.Online => "在线",
        DupEntryStatus.Cold => "冷盘",
        DupEntryStatus.Invalid => "失效",
        DupEntryStatus.NewFile => "新文件",
        _ => "?",
    };

    public string DisplayStatus => Retained ? StatusLabel : StatusLabel + "（已清理）";
}

/// <summary>[v3.7.0+] 哈希重复组。</summary>
public sealed class DupGroup
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public bool ByHash { get; set; }
    /// <summary>[v3.7.2+] true = Blake3 + SHA256 双表均命中的「确认重复」；false = 仅 Blake3 单表命中的「疑似重复」。</summary>
    public bool Confirmed { get; set; } = true;
    public List<DupEntry> Entries { get; set; } = new();
    public int RetainedCount => Entries.Count(e => e.Retained);
    public int RemovedCount => Entries.Count(e => !e.Retained);
}

/// <summary>[v3.7.0+] 查重分析结果。</summary>
public sealed class DupAnalysisResult
{
    /// <summary>[v3.7.2+] 确认重复组（双表 AND）。</summary>
    public List<DupGroup> Groups { get; set; } = new();
    /// <summary>[v3.7.2+] 疑似重复组（仅 Blake3 单表命中，例如 Krokiet 缓存来源）。</summary>
    public List<DupGroup> SuspiciousGroups { get; set; } = new();
    public List<DupEntry> AllEntries { get; set; } = new();
    public List<DupEntry> NewFiles { get; set; } = new();
    public List<DupEntry> NamePairs { get; set; } = new();
    public int OnlineCount { get; set; }
    public int ColdCount { get; set; }
    public int InvalidCount { get; set; }
    public int RemovedCount { get; set; }
    public int CacheEntries { get; set; }
    public int RecordEntries { get; set; }
    public string CacheFile { get; set; } = "";
    public bool EverythingAvailable { get; set; }
    /// <summary>[v3.7.2+] Everything 来源：SDK / es.exe / 无。</summary>
    public string EverythingMode { get; set; } = "无";

    public string Summary
    {
        get
        {
            var parts = new List<string>
            {
                $"Krokiet 缓存 {CacheEntries} 条",
                $"解压记录 {RecordEntries} 条",
                $"在线 {OnlineCount}",
                $"冷盘 {ColdCount}",
                $"失效 {InvalidCount}",
                $"确认重复组 {Groups.Count}",
                $"疑似重复组 {SuspiciousGroups.Count}",
                $"清理记录 {RemovedCount}",
                $"新文件 {NewFiles.Count}",
                $"新文件同名配对 {NamePairs.Count}",
            };
            return string.Join(" ｜ ", parts);
        }
    }
}

/// <summary>
/// [v3.7.0+] 查重分析核心：
/// ① 按盘符在线状态 + 文件是否存在 标注 在线/冷盘/失效；
/// ② 同一 Blake3 的重复组按 3 条清理策略标记「记录是否保留」（只清理记录，不动物理文件）：
///   · 整盘符离线且在线盘符均无该文件名 → 判为冷盘备份，删除组内除冷盘备份外的失效记录；
///   · 重复项全部位于冷盘 → 全部保留；
///   · 重复项在线盘存在（组内有在线记录，或在线盘按名字能找到同名文件）→ 删除冷盘那份记录（在线优先）。
/// ③ 所选排查文件夹里扫描到的文件：路径不在缓存/记录中 → 新文件，仅按文件名配对提示。
/// </summary>
public static class DupAnalyzer
{
    public const string SourceKrokiet = "Krokiet";
    public const string SourceRecord = "解压记录";
    public const string SourceNewFile = "新文件";

    public static List<DupEntry> MergeEntries(IEnumerable<KrokietCacheEntry> krokiet, IEnumerable<HashRecord> records)
    {
        var map = new Dictionary<string, DupEntry>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var k in krokiet)
        {
            var path = (k.Path ?? "").Trim();
            if (path.Length == 0) continue;
            var key = PathKey(path);
            if (!map.ContainsKey(key)) order.Add(key);
            map[key] = new DupEntry
            {
                Path = path,
                Size = k.Size,
                ModifiedDate = k.ModifiedDate,
                Blake3 = (k.Hash ?? "").ToLowerInvariant(),
                Source = SourceKrokiet,
            };
        }
        foreach (var r in records)
        {
            var path = (r.Path ?? "").Trim();
            if (path.Length == 0) continue;
            var key = PathKey(path);
            if (map.TryGetValue(key, out var existing))
            {
                existing.Sha256 = r.Sha256 ?? "";
                existing.Crc32 = r.Crc32 ?? "";
                var recBlake3 = r.Blake3 ?? "";
                if (recBlake3.Length > 0) existing.Blake3 = recBlake3.ToLowerInvariant();
                if (existing.Size == 0) existing.Size = r.Size;
                existing.Source = SourceKrokiet + "+" + SourceRecord;
            }
            else
            {
                order.Add(key);
                map[key] = new DupEntry
                {
                    Path = path,
                    Size = r.Size,
                    ModifiedDate = r.ModifiedDate,
                    Blake3 = (r.Blake3 ?? "").ToLowerInvariant(),
                    Sha256 = (r.Sha256 ?? "").ToLowerInvariant(),
                    Crc32 = (r.Crc32 ?? "").ToLowerInvariant(),
                    Source = SourceRecord,
                };
            }
        }
        return order.Select(k => map[k]).ToList();
    }

    private static string PathKey(string path)
    {
        try { return System.IO.Path.GetFullPath(path).ToLowerInvariant(); }
        catch (Exception) { return path.ToLowerInvariant(); }
    }

    /// <summary>
    /// 分析入口。
    /// entries：已合并的缓存/解压记录（会被就地写入状态/保留标记）；
    /// isDriveOnline：传入盘符根（如 "D:\"）返回该盘是否在线；
    /// findOnlinePathsByName：按文件名粗筛返回候选路径（Everything 或内部索引；可为 null）；
    /// scanFiles：用户选择排查文件夹里枚举出的文件全路径（用于「新文件」仅名字配对；可为 null）。
    /// </summary>
    public static DupAnalysisResult Analyze(
        IReadOnlyList<DupEntry> entries,
        Func<string, bool> isDriveOnline,
        Func<string, IReadOnlyList<string>>? findOnlinePathsByName = null,
        IEnumerable<string>? scanFiles = null,
        Action<string>? progress = null,
        EverythingBridge.EverythingIndex? everything = null)
    {
        var result = new DupAnalysisResult { AllEntries = entries.ToList() };
        var driveCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        bool DriveOnline(string path)
        {
            string root;
            try { root = System.IO.Path.GetPathRoot(path) ?? ""; }
            catch (Exception) { root = ""; }
            if (root.Length == 0) return false;
            if (driveCache.TryGetValue(root, out var known)) return known;
            bool online;
            try { online = isDriveOnline(root); }
            catch (Exception) { online = false; }
            driveCache[root] = online;
            return online;
        }

        var lookupCache = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> Lookup(string name)
        {
            if (string.IsNullOrEmpty(name)) return Array.Empty<string>();
            if (lookupCache.TryGetValue(name, out var cached)) return cached;
            IReadOnlyList<string> found;
            try { found = findOnlinePathsByName?.Invoke(name) ?? Array.Empty<string>(); }
            catch (Exception) { found = Array.Empty<string>(); }
            lookupCache[name] = found;
            return found;
        }

        // 在线盘按名字找同名文件（Everything 一次全盘索引优先；粗筛后再做权威校验：盘在线 + 文件真实存在）
        bool OnlineNameExists(string name)
        {
            var candidates = everything != null ? everything.ByName(name) : Lookup(name);
            if (candidates.Count == 0 && everything == null) candidates = Lookup(name);
            foreach (var p in candidates)
            {
                if (string.IsNullOrEmpty(p)) continue;
                if (!DriveOnline(p)) continue;
                try { if (File.Exists(p)) return true; } catch (Exception) { }
            }
            return false;
        }

        // ---- 1) 初始状态标注 ----
        progress?.Invoke("标注在线 / 冷盘 / 失效状态…");
        foreach (var entry in entries)
        {
            if (entry.Source == SourceNewFile)
            {
                entry.Status = DupEntryStatus.NewFile;
                entry.Exists = true;
                entry.Retained = true;
                continue;
            }
            if (!DriveOnline(entry.Path))
            {
                entry.Status = DupEntryStatus.Cold;
                entry.Exists = false;
            }
            else if ((everything != null && everything.ContainsPath(entry.Path)) || SafeFileExists(entry.Path))
            {
                entry.Status = DupEntryStatus.Online;
                entry.Exists = true;
            }
            else
            {
                entry.Status = DupEntryStatus.Invalid;
                entry.Exists = false;
            }
        }

        // ---- 2) 按 Blake3 分重复组并应用清理策略 ----
        progress?.Invoke("按哈希分组并应用在线 / 冷盘清理策略…");
        var hashGroups = entries
            .Where(e => e.Source != SourceNewFile && !string.IsNullOrEmpty(e.Blake3))
            .GroupBy(e => e.Blake3.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= 2)
            .ToList();

        foreach (var group in hashGroups)
        {
            var list = group.ToList();
            bool hasOnline = list.Any(e => e.Status == DupEntryStatus.Online);
            if (hasOnline)
            {
                // 规则 3：重复项在线盘存在 → 删除冷盘记录（在线优先）；失效记录一并清理
                foreach (var e in list)
                {
                    if (e.Status == DupEntryStatus.Online)
                    {
                        e.Retained = true;
                        e.Note = "在线副本";
                    }
                    else if (e.Status == DupEntryStatus.Cold)
                    {
                        e.Retained = false;
                        e.Note = "删除：已有在线副本（在线优先）";
                    }
                    else
                    {
                        e.Retained = false;
                        e.Note = "删除：失效记录（已有在线副本）";
                    }
                }
            }
            else if (list.Any(e => e.Status == DupEntryStatus.Cold))
            {
                // 组里没有在线副本：再看在线盘能否按文件名粗筛到同名文件
                bool onlineByName = list.Any(e => OnlineNameExists(e.Name));
                if (onlineByName)
                {
                    // 规则 3 的另一情形：在线盘存在同名文件 → 删除冷盘那份记录（在线优先）
                    foreach (var e in list)
                    {
                        e.Retained = false;
                        e.Note = e.Status == DupEntryStatus.Cold
                            ? "删除：在线盘已有同名文件（在线优先）"
                            : "删除：失效记录（在线盘已有同名文件）";
                    }
                }
                else
                {
                    // 规则 1 / 规则 2：整盘离线且在线盘无同名 → 冷盘备份；保留全部冷盘、删除其余失效记录
                    bool allCold = list.All(e => e.Status == DupEntryStatus.Cold);
                    foreach (var e in list)
                    {
                        if (e.Status == DupEntryStatus.Cold)
                        {
                            e.Retained = true;
                            e.Note = allCold ? "冷盘备份（重复项全部在冷盘，全部保留）" : "冷盘备份（在线盘无同名文件）";
                        }
                        else
                        {
                            e.Retained = false;
                            e.Note = "删除：失效记录（保留冷盘备份）";
                        }
                    }
                }
            }
            else
            {
                // 无在线、无冷盘：全是失效记录 → 全部清理
                foreach (var e in list)
                {
                    e.Retained = false;
                    e.Note = "删除：失效记录（文件已不存在）";
                }
            }

            // [v3.7.2+] 按 SHA256 二次细分：仅 Blake3 + SHA256 都相同才算「确认重复」；
            // 只有 Blake3 命中（典型：Krokiet 缓存来源无 SHA256）单列「疑似重复」。
            var bySha = list.GroupBy(e => (e.Sha256 ?? "").Trim().ToLowerInvariant(), StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var sGroup in bySha)
            {
                var sub = sGroup.ToList();
                if (sGroup.Key.Length > 0 && sub.Count >= 2)
                {
                    result.Groups.Add(new DupGroup
                    {
                        Key = group.Key,
                        Name = sub[0].Name,
                        ByHash = true,
                        Confirmed = true,
                        Entries = sub,
                    });
                }
            }
            var withoutSha = list.Where(e => string.IsNullOrEmpty((e.Sha256 ?? "").Trim())).ToList();
            if (withoutSha.Count >= 2)
            {
                result.SuspiciousGroups.Add(new DupGroup
                {
                    Key = group.Key,
                    Name = withoutSha[0].Name,
                    ByHash = true,
                    Confirmed = false,
                    Entries = withoutSha,
                });
            }
            else if (withoutSha.Count == 1 && list.Count >= 2)
            {
                withoutSha[0].Note = (withoutSha[0].Note.Length > 0 ? withoutSha[0].Note + "；" : "") + "疑似重复：仅 Blake3 命中，缺 SHA256";
                result.SuspiciousGroups.Add(new DupGroup
                {
                    Key = group.Key,
                    Name = withoutSha[0].Name,
                    ByHash = true,
                    Confirmed = false,
                    Entries = withoutSha,
                });
            }
        }

        // ---- 3) 所选文件夹扫描：路径不在缓存/记录中的视为「新文件」，仅按文件名配对 ----
        if (scanFiles != null)
        {
            progress?.Invoke("扫描所选文件夹（新文件仅名字配对）…");
            var knownPaths = new HashSet<string>(entries
                .Where(e => e.Source != SourceNewFile)
                .Select(e => PathKey(e.Path)), StringComparer.OrdinalIgnoreCase);
            var existingByName = entries
                .Where(e => e.Source != SourceNewFile)
                .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    StringComparer.OrdinalIgnoreCase);
            var newByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in scanFiles)
            {
                if (string.IsNullOrWhiteSpace(file)) continue;
                var name = System.IO.Path.GetFileName(file);
                if (name.Length == 0) continue;
                var key = PathKey(file);
                if (knownPaths.Contains(key)) continue; // 缓存/记录里已有该路径
                knownPaths.Add(key);

                var entry = new DupEntry
                {
                    Path = file,
                    Source = SourceNewFile,
                    Status = DupEntryStatus.NewFile,
                    Exists = true,
                    Retained = true,
                };
                var pairs = new List<string>();
                if (existingByName.TryGetValue(name, out var cachedPaths))
                    pairs.AddRange(cachedPaths);
                if (newByName.TryGetValue(name, out var newPaths))
                    pairs.AddRange(newPaths);
                if (pairs.Count > 0)
                {
                    entry.Note = "新文件（缓存无此路径）；仅名字相同：" + string.Join("、", pairs.Take(3)) +
                                 (pairs.Count > 3 ? $" 等 {pairs.Count} 个" : "");
                    result.NamePairs.Add(entry);
                }
                else
                {
                    entry.Note = "新文件（缓存与记录中均无此路径）";
                }
                if (!newByName.TryGetValue(name, out var list)) newByName[name] = list = new List<string>();
                list.Add(file);
                result.NewFiles.Add(entry);
            }
        }

        // ---- 4) 统计 ----
        result.OnlineCount = entries.Count(e => e.Source != SourceNewFile && e.Status == DupEntryStatus.Online);
        result.ColdCount = entries.Count(e => e.Source != SourceNewFile && e.Status == DupEntryStatus.Cold);
        result.InvalidCount = entries.Count(e => e.Source != SourceNewFile && e.Status == DupEntryStatus.Invalid);
        result.RemovedCount = entries.Count(e => e.Source != SourceNewFile && !e.Retained);
        progress?.Invoke("分析完成");
        return result;
    }

    private static bool SafeFileExists(string path)
    {
        try { return File.Exists(path); }
        catch (Exception) { return false; }
    }

    /// <summary>给 UI 生成扁平展示行（最多 maxRows 行）。</summary>
    public static List<(string Name, string Status, string Detail)> BuildDisplayRows(DupAnalysisResult result, int maxRows = 600)
    {
        var rows = new List<(string, string, string)>();
        foreach (var group in result.Groups)
        {
            if (rows.Count >= maxRows) break;
            var summary = $"确认重复组 {group.Key[..Math.Min(12, group.Key.Length)]}… 共 {group.Entries.Count} 条，保留 {group.RetainedCount}，清理 {group.RemovedCount}";
            rows.Add(($"[{group.Name}]", "确认重复", summary));
            foreach (var e in group.Entries)
            {
                if (rows.Count >= maxRows) break;
                var detail = e.Path;
                if (e.Note.Length > 0) detail += "  —  " + e.Note;
                rows.Add((e.Name, e.DisplayStatus, detail));
            }
        }
        foreach (var group in result.SuspiciousGroups)
        {
            if (rows.Count >= maxRows) break;
            rows.Add(($"[{group.Name}]", "疑似重复", $"仅 Blake3 命中（缺 SHA256）共 {group.Entries.Count} 条"));
            foreach (var e in group.Entries)
            {
                if (rows.Count >= maxRows) break;
                var detail = e.Path;
                if (e.Note.Length > 0) detail += "  —  " + e.Note;
                rows.Add((e.Name, e.DisplayStatus, detail));
            }
        }
        foreach (var e in result.NewFiles)
        {
            if (rows.Count >= maxRows) break;
            var isPair = result.NamePairs.Contains(e);
            rows.Add((e.Name, isPair ? "新文件·同名" : "新文件", e.Path + "  —  " + e.Note));
        }
        return rows;
    }
}

/// <summary>[v3.7.0+] 解压完成即时名字配对：文件夹名匹配且内部文件名命中 ≥ 阈值（默认 75%）。</summary>
public sealed class DupNameIndex
{
    private readonly object _lock = new();
    // 文件夹名（小写）→ 候选文件夹完整路径集合
    private readonly Dictionary<string, HashSet<string>> _parentsByFolder = new(StringComparer.OrdinalIgnoreCase);
    // 文件夹完整路径（小写）→ 内部文件名集合（小写）
    private readonly Dictionary<string, HashSet<string>> _filesByParent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _displayPath = new(StringComparer.OrdinalIgnoreCase);

    public int Count { get { lock (_lock) return _filesByParent.Count; } }

    public void AddPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string full;
        try { full = System.IO.Path.GetFullPath(filePath!); }
        catch (Exception) { return; }
        var parent = System.IO.Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(parent)) return;
        var fileName = System.IO.Path.GetFileName(full);
        var folderName = System.IO.Path.GetFileName(parent);
        if (fileName.Length == 0 || folderName.Length == 0) return;
        lock (_lock)
        {
            if (!_filesByParent.TryGetValue(parent, out var files))
            {
                files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _filesByParent[parent] = files;
                _displayPath[parent] = parent;
                if (!_parentsByFolder.TryGetValue(folderName, out var parents))
                    _parentsByFolder[folderName] = parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                parents.Add(parent);
            }
            files.Add(fileName);
        }
    }

    public void AddPaths(IEnumerable<string>? paths)
    {
        if (paths == null) return;
        foreach (var p in paths) AddPath(p);
    }

    /// <summary>
    /// 给本次解压落点找「可能重复」候选：产物是文件夹，文件夹名相同且内部文件名命中比例 ≥ thresholdPercent。
    /// 返回提示文本或 null。
    /// </summary>
    public string? FindHint(string? outputPath, int thresholdPercent = DupReminder.DefaultNameThreshold)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) return null;
        string full;
        try { full = System.IO.Path.GetFullPath(outputPath!).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar); }
        catch (Exception) { return null; }
        if (!Directory.Exists(full)) return null; // 只有文件夹产物做「文件夹名 + 内部文件名」配对
        var folderName = System.IO.Path.GetFileName(full);
        if (folderName.Length == 0) return null;

        List<string> currentFiles;
        try { currentFiles = ArchiveSniff.IterFiles(full, 2000).Select(System.IO.Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).ToList()!; }
        catch (Exception) { return null; }
        if (currentFiles.Count == 0) return null;
        var currentSet = new HashSet<string>(currentFiles!, StringComparer.OrdinalIgnoreCase);

        var threshold = Math.Clamp(thresholdPercent, 1, 100);
        string? bestParent = null;
        string? bestDisplay = null;
        int bestHits = 0;
        double bestRatio = -1;

        lock (_lock)
        {
            if (!_parentsByFolder.TryGetValue(folderName, out var parents)) return null;
            foreach (var parent in parents)
            {
                if (string.Equals(parent, full, StringComparison.OrdinalIgnoreCase)) continue;
                if (!_filesByParent.TryGetValue(parent, out var candidateFiles)) continue;
                int hits = 0;
                foreach (var n in currentSet)
                    if (candidateFiles.Contains(n)) hits++;
                double ratio = (double)hits / currentSet.Count;
                if (hits <= 0 || ratio * 100.0 < threshold) continue;
                if (ratio > bestRatio || (Math.Abs(ratio - bestRatio) < 1e-9 && string.CompareOrdinal(parent, bestParent) < 0))
                {
                    bestRatio = ratio;
                    bestHits = hits;
                    bestParent = parent;
                    bestDisplay = _displayPath.TryGetValue(parent, out var d) ? d : parent;
                }
            }
        }
        if (bestParent == null) return null;
        int pct = (int)Math.Round(bestRatio * 100);
        return $"可能重复：{bestDisplay}（文件夹名 {folderName}，内部文件名命中 {bestHits}/{currentSet.Count} = {pct}%）";
    }
}

/// <summary>[v3.7.0+] 即时提醒阈值与常量。</summary>
public static class DupReminder
{
    public const int DefaultNameThreshold = 75;

    /// <summary>从设置值解析阈值（1~100，非法退回 75）。</summary>
    public static int ParseThreshold(object? value)
    {
        if (value == null) return DefaultNameThreshold;
        int n;
        if (value is int i) n = i;
        else if (!int.TryParse(value.ToString(), out n)) return DefaultNameThreshold;
        return Math.Clamp(n, 1, 100);
    }
}

/// <summary>
/// [v3.7.0+] Everything 可选加速：本机没装 es.exe（Everything 官方 CLI）时自动回退内部名字索引，
/// 不影响查重正确性（Everything 仅作在线/名字粗筛，最终以文件存在 + 哈希为准）。
/// </summary>
public static class EverythingBridge
{
    /// <summary>[v3.7.2+] Everything 一次全盘扫描得到的在线路径/名字索引，仅用于存在性校准与名字粗筛。</summary>
    public sealed class EverythingIndex
    {
        private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _byName = new(StringComparer.OrdinalIgnoreCase);

        public int Count { get { lock (_paths) return _paths.Count; } }

        public void Add(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            lock (_paths)
            {
                if (!_paths.Add(path)) return;
                string name;
                try { name = System.IO.Path.GetFileName(path); } catch (Exception) { return; }
                if (name.Length == 0) return;
                if (!_byName.TryGetValue(name, out var list)) _byName[name] = list = new List<string>();
                list.Add(path);
            }
        }

        public bool ContainsPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            lock (_paths) return _paths.Contains(path);
        }

        public IReadOnlyList<string> ByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return Array.Empty<string>();
            lock (_paths)
                return _byName.TryGetValue(name, out var list) ? list.ToArray() : Array.Empty<string>();
        }
    }

    /// <summary>
    /// [v3.7.2+] 是否可直连本机 Everything（优先官方 SDK，其次 es.exe）。
    /// SDK 路径：本机 Everything 在后台运行即可，无需 es.exe/DLL 外置。
    /// </summary>
    public static bool IsAvailable(string? configuredEsExe = null)
    {
        if (EverythingSdk.IsAvailable()) return true;
        return FindEsExe(configuredEsExe) != null;
    }

    /// <summary>是否由官方 SDK 直连（供 UI 显示来源）。</summary>
    public static bool IsSdkAvailable() => EverythingSdk.IsAvailable();

    /// <summary>
    /// [v3.7.2+] 扫描一遍 Everything 建立在线路径/名字索引（SDK 优先，es.exe 回退）。
    /// 用于确认记录文件是否仍在线。返回 null = 无可用 Everything（调用方回退 File.Exists）。
    /// </summary>
    public static EverythingIndex? BuildIndexAuto(string? configuredEsExe = null, int maxLines = 3_000_000)
    {
        if (EverythingSdk.IsAvailable()) return EverythingSdk.BuildIndex(maxLines);
        var es = FindEsExe(configuredEsExe);
        return es != null ? BuildIndex(es, maxLines: maxLines) : null;
    }

    /// <summary>
    /// [v3.7.2+] 按文件名查询完整路径（SDK 优先，es.exe 回退）；全部不可用时返回空。
    /// </summary>
    public static List<string> QueryByNameAuto(string? configuredEsExe, string fileName, int maxResults = 200)
    {
        if (EverythingSdk.IsAvailable()) return EverythingSdk.QueryByName(fileName, maxResults);
        var es = FindEsExe(configuredEsExe);
        return es != null ? QueryByName(es, fileName) : new List<string>();
    }

    /// <summary>
    /// [v3.7.2+] 整体扫描一遍 Everything 索引（es.exe -no-header -p *），建立在线路径/名字索引，
    /// 用于确认记录文件是否仍在线。超时/异常时返回已读到的部分索引或 null（调用方回退 File.Exists）。
    /// </summary>
    public static EverythingIndex? BuildIndex(string? esExe, int timeoutMs = 60000, int maxLines = 3_000_000)
    {
        if (string.IsNullOrWhiteSpace(esExe) || !File.Exists(esExe)) return null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = esExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            psi.ArgumentList.Add("-no-header");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add("*");
            using var proc = Process.Start(psi);
            if (proc == null) return null;
            var index = new EverythingIndex();
            var readTask = Task.Run(() =>
            {
                int lines = 0;
                string? line;
                while (lines < maxLines && (line = proc.StandardOutput.ReadLine()) != null)
                {
                    var p = line.Trim();
                    if (p.Length > 0) index.Add(p);
                    lines++;
                }
            });
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!readTask.Wait(timeoutMs))
            {
                try { proc.Kill(true); } catch (Exception) { }
                return index.Count > 0 ? index : null;
            }
            try { proc.WaitForExit(2000); } catch (Exception) { }
            return index.Count > 0 ? index : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string? FindEsExe(string? configured = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured!.Trim().Trim('"'));
        var envPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in envPath.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { candidates.Add(System.IO.Path.Combine(dir.Trim().Trim('"'), "es.exe")); } catch (Exception) { }
        }
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                 })
        {
            if (string.IsNullOrEmpty(root)) continue;
            candidates.Add(System.IO.Path.Combine(root, "Everything", "es.exe"));
        }
        foreach (var c in candidates)
        {
            try { if (c.Length > 0 && File.Exists(c)) return c; } catch (Exception) { }
        }
        return null;
    }

    /// <summary>用 es.exe 按文件名粗筛（返回完整路径行）；不可用/超时返回空。</summary>
    public static List<string> QueryByName(string esExe, string fileName, int timeoutMs = 4000)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(esExe) || !File.Exists(esExe) || string.IsNullOrWhiteSpace(fileName))
            return results;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = esExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            // es.exe 官方参数：-no-header 去表头，-p 输出完整路径
            psi.ArgumentList.Add("-no-header");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(fileName);
            using var proc = Process.Start(psi);
            if (proc == null) return results;
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(true); } catch (Exception) { }
                return results;
            }
            if (proc.ExitCode != 0) return results;
            var text = stdoutTask.Result;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                // 只保留文件名完全相同的候选（Everything 默认是子串匹配，粗筛后再收紧）
                string name;
                try { name = System.IO.Path.GetFileName(line); } catch (Exception) { continue; }
                if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
                    results.Add(line);
            }
        }
        catch (Exception)
        {
            // es.exe 不可用/异常：返回空，由内部索引兜底
        }
        return results;
    }
}

/// <summary>
/// [v3.7.0+] 内置查重插件页的后台扫描服务：独立线程 + 暂停/继续/终止。
/// 流程：读 Krokiet 全哈希缓存（.bin 优先 / .json 回退）+ 本软件解压记录 → 合并条目 →
/// 扫描所选排查文件夹 → Everything（可用时）或内部索引按名字粗筛 → DupAnalyzer 分析。
/// </summary>
public sealed class DupCheckService
{
    public sealed class Options
    {
        public string DataDir { get; set; } = "";
        public string CacheDir { get; set; } = "";
        public IReadOnlyList<HashRecord>? Records { get; set; }
        public List<string> ScanFolders { get; set; } = new();
        public int Threshold { get; set; } = DupReminder.DefaultNameThreshold;
        public string? EsExe { get; set; }
        public int MaxScanFilesPerFolder { get; set; } = 20000;
        /// <summary>[v3.7.2+] 传入主程序持有的双表存储；后台并行算出的新文件会实时追加落盘。</summary>
        public HashRecordStore? Store { get; set; }
    }

    public event Action<string>? Progress;
    public event Action<DupAnalysisResult>? Finished;
    public event Action<string>? Failed;
    public event Action? Cancelled;

    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _paused;
    private readonly ManualResetEventSlim _resume = new(true);
    private readonly object _lock = new();

    public bool IsRunning
    {
        get { lock (_lock) return _thread != null && _thread.IsAlive; }
    }

    public bool IsPaused => _paused;

    public bool Start(Options options)
    {
        lock (_lock)
        {
            if (_thread != null && _thread.IsAlive) return false;
            _stop = false;
            _paused = false;
            _resume.Set();
            _thread = new Thread(() => Run(options)) { IsBackground = true, Name = "dup-check" };
            _thread.Start();
            return true;
        }
    }

    public void TogglePause()
    {
        if (!IsRunning) return;
        _paused = !_paused;
        if (_paused)
        {
            _resume.Reset();
            Progress?.Invoke("已暂停");
        }
        else
        {
            _resume.Set();
            Progress?.Invoke("继续…");
        }
    }

    public void Stop()
    {
        _stop = true;
        _paused = false;
        _resume.Set();
    }

    private void Run(Options o)
    {
        try
        {
            Progress?.Invoke("读取本软件解压记录…");
            var records = o.Records != null
                ? o.Records.ToList()
                : new HashRecordStore(string.IsNullOrWhiteSpace(o.DataDir) ? AppPaths.PickDataDir() : o.DataDir).Snapshot();
            if (WaitIfNeeded()) { Cancelled?.Invoke(); return; }

            Progress?.Invoke("读取 Krokiet 全哈希缓存（.bin 优先，.json 回退，不用 prehash）…");
            var cacheFile = KrokietCacheReader.FindFullHashCache(o.CacheDir);
            var krokiet = cacheFile != null ? KrokietCacheReader.Read(cacheFile) : new List<KrokietCacheEntry>();
            if (WaitIfNeeded()) { Cancelled?.Invoke(); return; }

            var entries = DupAnalyzer.MergeEntries(krokiet, records);
            if (WaitIfNeeded()) { Cancelled?.Invoke(); return; }

            Progress?.Invoke("枚举排查文件夹（新文件仅名字配对）…");
            var scanFiles = new List<string>();
            foreach (var folder in o.ScanFolders ?? new List<string>())
            {
                if (_stop) break;
                if (!Directory.Exists(folder)) continue;
                try
                {
                    foreach (var f in ArchiveSniff.IterFiles(folder, o.MaxScanFilesPerFolder))
                    {
                        if (_stop) break;
                        scanFiles.Add(f);
                    }
                }
                catch (Exception) { }
            }
            if (WaitIfNeeded()) { Cancelled?.Invoke(); return; }

            // [v3.7.2+] Everything 直连（官方 SDK / es.exe）：扫描一遍建立在线路径索引，
            // 用「盘符在线 + 文件真实存在」权威校准，而非仅靠记录里的旧状态。
            // 没有可用 Everything → 不更新在线状态变动，只按记录值配对（不传 everything 索引）。
            EverythingBridge.EverythingIndex? everything = null;
            Func<string, IReadOnlyList<string>>? lookupByName = null;
            bool sdk = EverythingBridge.IsSdkAvailable();
            var esExe = sdk ? null : EverythingBridge.FindEsExe(o.EsExe);
            if (sdk || esExe != null)
            {
                Progress?.Invoke(sdk ? "Everything 官方 SDK 直连：扫描一遍建立在线索引…" : "Everything(es.exe)：扫描一遍建立在线索引…");
                everything = EverythingBridge.BuildIndexAuto(o.EsExe);
                var lookupCache = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                lookupByName = name =>
                {
                    if (lookupCache.TryGetValue(name, out var cached)) return cached;
                    var list = everything?.ByName(name) ?? EverythingBridge.QueryByNameAuto(o.EsExe, name);
                    lookupCache[name] = list;
                    return list;
                };
            }
            else
            {
                Progress?.Invoke("未找到可用 Everything：仅按记录值配对，不更新在线状态变动");
            }

            if (WaitIfNeeded()) { Cancelled?.Invoke(); return; }
            var analysis = DupAnalyzer.Analyze(entries, IsDriveOnline, lookupByName, scanFiles, Progress, everything);
            analysis.CacheEntries = krokiet.Count;
            analysis.RecordEntries = records.Count;
            analysis.CacheFile = cacheFile ?? "";
            analysis.EverythingAvailable = everything != null;
            analysis.EverythingMode = sdk ? "SDK" : (esExe != null ? "es.exe" : "无");

            if (_stop)
            {
                Progress?.Invoke("已终止");
                Cancelled?.Invoke();
                return;
            }
            Finished?.Invoke(analysis);
        }
        catch (Exception ex)
        {
            if (!_stop) Failed?.Invoke(ex.Message);
        }
    }

    private bool WaitIfNeeded()
    {
        if (_paused && !_stop) _resume.Wait();
        return _stop;
    }

    /// <summary>盘符是否在线：盘存在且就绪。</summary>
    public static bool IsDriveOnline(string driveRoot)
    {
        try
        {
            var info = new DriveInfo(driveRoot);
            return info.IsReady;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
