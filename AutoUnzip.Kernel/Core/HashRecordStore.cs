using System.IO;
using System.Text;
using System.Text.Json;

namespace AutoUnzip.Kernel;

/// <summary>[v3.7.2+] 本软件解压记录单条（Krokiet 风格字段 + SHA256 / CRC32）。</summary>
public sealed class HashRecord
{
    public string Path { get; set; } = "";
    /// <summary>文件修改时间（Unix 秒，与 Krokiet modified_date 一致）。</summary>
    public long ModifiedDate { get; set; }
    public long Size { get; set; }
    /// <summary>Blake3 64 位小写 hex（JSON 里字段名为 hash，兼容 Krokiet）。</summary>
    public string Blake3 { get; set; } = "";
    public string Sha256 { get; set; } = "";
    /// <summary>CRC32 8 位小写 hex（仅作辅助显示，不参与判重）。</summary>
    public string Crc32 { get; set; } = "";

    public string Name => System.IO.Path.GetFileName(Path);

    public HashRecord Clone() => new()
    {
        Path = Path, ModifiedDate = ModifiedDate, Size = Size,
        Blake3 = Blake3, Sha256 = Sha256, Crc32 = Crc32,
    };
}

/// <summary>
/// [v3.7.2+] 解压记录双表独立存储：
/// <list type="bullet">
/// <item><c>blake3_records.json</c>：按 Blake3 排序的数组，元素 path/modified_date/size/hash(=Blake3)；</item>
/// <item><c>sha256_records.json</c>：按 SHA256 排序的数组，元素 path/modified_date/size/hash(=SHA256)。</item>
/// </list>
/// 两表按路径一一对应；CRC32 不进表、不参与判重。两张「哈希 → 路径列表」只读索引可在后台线程共享，
/// 严格判定重复要求 Blake3 与 SHA256 两表都对得上。<br/>
/// [v3.7.2+] 兼容迁移：若目录里只有旧版 <c>unzip_records.json</c> / <c>unzip_records.bin</c>，
/// 首次加载自动导入双表（旧文件保留不删）。
/// </summary>
public sealed class HashRecordStore
{
    public const string Blake3FileName = "blake3_records.json";
    public const string Sha256FileName = "sha256_records.json";
    /// <summary>v3.7.0/3.7.1 旧格式文件名（只用于一次性迁移）。</summary>
    public const string JsonFileName = "unzip_records.json";
    public const string BinFileName = "unzip_records.bin";

    private readonly object _lock = new();
    private Dictionary<string, HashRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<string>> _blake3Index = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<string>> _sha256Index = new(StringComparer.OrdinalIgnoreCase);

    public string Dir { get; }
    public string Blake3Path => System.IO.Path.Combine(Dir, Blake3FileName);
    public string Sha256Path => System.IO.Path.Combine(Dir, Sha256FileName);
    public string JsonPath => Blake3Path;
    public string BinPath => Sha256Path;
    /// <summary>保留兼容属性：v3.7.2 起恒为 true（双表独立存储）。</summary>
    public bool DualFormat { get; set; } = true;

    public HashRecordStore(string dir, bool dualFormat = true)
    {
        Dir = string.IsNullOrWhiteSpace(dir) ? AppPaths.PickDataDir() : dir;
        DualFormat = true;
        Load();
    }

    public int Count
    {
        get { lock (_lock) return _records.Count; }
    }

    /// <summary>取两张只读索引快照，供后台线程无锁共享（构建完成后不可变）。</summary>
    public (IReadOnlyDictionary<string, IReadOnlyList<string>> Blake3,
            IReadOnlyDictionary<string, IReadOnlyList<string>> Sha256) GetIndexSnapshot()
    {
        lock (_lock)
            return (Freeze(_blake3Index), Freeze(_sha256Index));
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Freeze(Dictionary<string, List<string>> src)
    {
        var dst = new Dictionary<string, IReadOnlyList<string>>(src.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in src) dst[kv.Key] = kv.Value.ToArray();
        return dst;
    }

    // ---- 读 ----

    public void Load()
    {
        var loaded = new Dictionary<string, HashRecord>(StringComparer.OrdinalIgnoreCase);
        try
        {
            bool hasBlake3 = File.Exists(Blake3Path);
            bool hasSha256 = File.Exists(Sha256Path);
            if (hasBlake3 || hasSha256)
            {
                // 双表按路径对齐合并
                foreach (var rec in ParseTable(hasBlake3 ? ReadAllTextShared(Blake3Path) : "", isSha256: false, withPath: true))
                    AddTo(loaded, rec);
                foreach (var rec in ParseTable(hasSha256 ? ReadAllTextShared(Sha256Path) : "", isSha256: true, withPath: true))
                {
                    var key = NormalizePath(rec.Path);
                    if (key.Length == 0) continue;
                    if (loaded.TryGetValue(key, out var existing))
                    {
                        existing.Sha256 = rec.Sha256;
                        if (existing.Size == 0) existing.Size = rec.Size;
                        if (existing.ModifiedDate == 0) existing.ModifiedDate = rec.ModifiedDate;
                    }
                    else AddTo(loaded, rec);
                }
            }
            else
            {
                // 一次性迁移旧格式
                var oldJson = System.IO.Path.Combine(Dir, JsonFileName);
                var oldBin = System.IO.Path.Combine(Dir, BinFileName);
                if (File.Exists(oldJson))
                {
                    foreach (var rec in ParseJson(ReadAllTextShared(oldJson))) AddTo(loaded, rec);
                }
                else if (File.Exists(oldBin))
                {
                    foreach (var e in KrokietCacheReader.ParseBin(ReadAllBytesShared(oldBin)))
                        AddTo(loaded, new HashRecord
                        {
                            Path = e.Path, ModifiedDate = e.ModifiedDate, Size = e.Size, Blake3 = e.Hash,
                        });
                }
                if (loaded.Count > 0) SaveFrom(loaded.Values);
            }
        }
        catch (Exception)
        {
            // 读坏退回空记录，不阻断启动
        }
        lock (_lock)
        {
            _records = loaded;
            RebuildIndexes(loaded);
        }
    }

    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8, true);
        return reader.ReadToEnd();
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static void AddTo(Dictionary<string, HashRecord> map, HashRecord rec)
    {
        if (string.IsNullOrWhiteSpace(rec.Path)) return;
        rec.Path = NormalizePath(rec.Path);
        if (rec.Path.Length == 0) return;
        map[rec.Path] = rec;
    }

    private static string NormalizePath(string path)
    {
        var p = (path ?? "").Trim().Trim('"');
        if (p.Length == 0) return "";
        try { return System.IO.Path.GetFullPath(p); }
        catch (Exception) { return p; }
    }

    /// <summary>解析完整记录 JSON（含三哈希，用于旧格式迁移与通用读取）。</summary>
    public static List<HashRecord> ParseJson(string json)
    {
        var list = new List<HashRecord>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement array;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                array = doc.RootElement;
            else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                     doc.RootElement.TryGetProperty("entries", out var entries) &&
                     entries.ValueKind == JsonValueKind.Array)
                array = entries;
            else
                return list;

            foreach (var el in array.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var rec = new HashRecord
                {
                    Path = GetStr(el, "path") ?? "",
                    ModifiedDate = GetLong(el, "modified_date", "modifiedDate"),
                    Size = GetLong(el, "size"),
                    Blake3 = (GetStr(el, "hash") ?? GetStr(el, "blake3") ?? "").ToLowerInvariant(),
                    Sha256 = (GetStr(el, "sha256") ?? "").ToLowerInvariant(),
                    Crc32 = (GetStr(el, "crc32") ?? "").ToLowerInvariant(),
                };
                if (rec.Path.Length == 0) continue;
                list.Add(rec);
            }
        }
        catch (Exception) { }
        return list;
    }

    /// <summary>解析单张哈希对照表：有 path 字段时原样返回；兼容「哈希 → 路径数组」形态。</summary>
    public static List<HashRecord> ParseTable(string json, bool isSha256, bool withPath = false)
    {
        var list = new List<HashRecord>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var hash = (GetStr(el, "hash") ?? "").ToLowerInvariant();
                if (hash.Length == 0) continue;
                var path = GetStr(el, "path") ?? "";
                var size = GetLong(el, "size");
                var mdate = GetLong(el, "modified_date", "modifiedDate");
                if (path.Length > 0)
                {
                    list.Add(new HashRecord
                    {
                        Path = path, Size = size, ModifiedDate = mdate,
                        Blake3 = isSha256 ? "" : hash,
                        Sha256 = isSha256 ? hash : "",
                    });
                }
                else if (!withPath)
                {
                    foreach (var prop in el.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                        foreach (var p in prop.Value.EnumerateArray())
                        {
                            var s = p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                            if (string.IsNullOrWhiteSpace(s)) continue;
                            list.Add(new HashRecord
                            {
                                Path = s!, Size = size, ModifiedDate = mdate,
                                Blake3 = isSha256 ? "" : hash,
                                Sha256 = isSha256 ? hash : "",
                            });
                        }
                    }
                }
            }
        }
        catch (Exception) { }
        return list;
    }

    private static string? GetStr(JsonElement obj, string name, string? alt = null)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) &&
                (alt == null || !string.Equals(prop.Name, alt, StringComparison.OrdinalIgnoreCase))) continue;
            if (prop.Value.ValueKind == JsonValueKind.String) return prop.Value.GetString();
            if (prop.Value.ValueKind == JsonValueKind.Number) return prop.Value.GetRawText();
        }
        return null;
    }

    private static long GetLong(JsonElement obj, string name, string? alt = null)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) &&
                (alt == null || !string.Equals(prop.Name, alt, StringComparison.OrdinalIgnoreCase))) continue;
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out var v)) return v;
            if (prop.Value.ValueKind == JsonValueKind.String && long.TryParse(prop.Value.GetString(), out var s)) return s;
        }
        return 0;
    }

    // ---- 写 ----

    public void Save()
    {
        List<HashRecord> snapshot;
        lock (_lock) snapshot = _records.Values.Select(r => r.Clone()).ToList();
        SaveFrom(snapshot);
    }

    private void SaveFrom(IEnumerable<HashRecord> snapshot)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            AtomicWriteText(Blake3Path, BuildTableJson(snapshot, isSha256: false));
            AtomicWriteText(Sha256Path, BuildTableJson(snapshot, isSha256: true));
        }
        catch (Exception)
        {
            // 静默忽略写入失败，内存记录仍然有效
        }
    }

    private static void AtomicWriteText(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>生成单张哈希对照表：按对应哈希升序，字段 path/modified_date/size/hash。</summary>
    public static string BuildTableJson(IEnumerable<HashRecord> records, bool isSha256)
    {
        var list = records
            .Where(r => (isSha256 ? r.Sha256 : r.Blake3) is { Length: > 0 })
            .OrderBy(r => isSha256 ? r.Sha256 : r.Blake3, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Path ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(r => new Dictionary<string, object?>
            {
                ["path"] = r.Path ?? "",
                ["modified_date"] = r.ModifiedDate,
                ["size"] = r.Size,
                ["hash"] = (isSha256 ? r.Sha256 : r.Blake3) ?? "",
            }).ToList();
        return JsonSerializer.Serialize(list, KrokietCacheReader.JsonWriteOptions);
    }

    /// <summary>完整三哈希 JSON（仅用于旧格式兼容/调试，正常写双表）。</summary>
    public static string BuildJson(IEnumerable<HashRecord> records)
    {
        var list = records
            .OrderBy(r => r.Path ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(r => new Dictionary<string, object?>
            {
                ["path"] = r.Path ?? "",
                ["modified_date"] = r.ModifiedDate,
                ["size"] = r.Size,
                ["hash"] = r.Blake3 ?? "",
                ["sha256"] = r.Sha256 ?? "",
                ["crc32"] = r.Crc32 ?? "",
            }).ToList();
        return JsonSerializer.Serialize(list, KrokietCacheReader.JsonWriteOptions);
    }

    // ---- 查询 / 增删 ----

    public List<HashRecord> Snapshot()
    {
        lock (_lock) return _records.Values.Select(r => r.Clone()).ToList();
    }

    /// <summary>新增或更新一条记录（按路径去重，并同步重建双索引）；返回是否为新路径。</summary>
    public bool Upsert(HashRecord record, bool save = true) => UpsertMany(new[] { record }, save) > 0;

    /// <summary>批量新增或更新，只写盘一次；返回新增路径数。</summary>
    public int UpsertMany(IEnumerable<HashRecord> records, bool save = true)
    {
        int added = 0;
        lock (_lock)
        {
            foreach (var raw in records)
            {
                raw.Path = NormalizePath(raw.Path);
                if (raw.Path.Length == 0) continue;
                if (!_records.ContainsKey(raw.Path)) added++;
                _records[raw.Path] = raw.Clone();
            }
            if (added > 0 || save) RebuildIndexes(_records);
        }
        if (save) Save();
        return added;
    }

    public void RemovePaths(IEnumerable<string> paths)
    {
        bool changed = false;
        lock (_lock)
        {
            foreach (var raw in paths)
            {
                var p = NormalizePath(raw);
                if (p.Length > 0 && _records.Remove(p)) changed = true;
            }
            if (changed) RebuildIndexes(_records);
        }
        if (changed) Save();
    }

    /// <summary>输出/移动文件后同步双表路径（oldPath → newPath），保留原哈希值。</summary>
    public int MovePaths(IReadOnlyDictionary<string, string> oldToNew, bool save = true)
    {
        int moved = 0;
        lock (_lock)
        {
            foreach (var kv in oldToNew)
            {
                var oldKey = NormalizePath(kv.Key);
                var newKey = NormalizePath(kv.Value);
                if (oldKey.Length == 0 || newKey.Length == 0 || oldKey == newKey) continue;
                if (!_records.Remove(oldKey, out var rec)) continue;
                rec.Path = newKey;
                _records[newKey] = rec;
                moved++;
            }
            if (moved > 0) RebuildIndexes(_records);
        }
        if (moved > 0 && save) Save();
        return moved;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _records.Clear();
            RebuildIndexes(_records);
        }
        Save();
    }

    /// <summary>
    /// 严格双表 AND 查重：Blake3 与 SHA256 均提供且两者都对应同一路径才算确认重复。
    /// 只命中单表不算（请用 FindCandidatesByBlake3 作「疑似重复」）。
    /// </summary>
    public List<HashRecord> FindByHash(string? blake3, string? sha256, string? excludePath = null, string? excludeSha256 = null)
    {
        var b = (blake3 ?? "").Trim().ToLowerInvariant();
        var s = (sha256 ?? "").Trim().ToLowerInvariant();
        var ex = string.IsNullOrEmpty(excludePath) ? "" : NormalizePath(excludePath!);
        var result = new List<HashRecord>();
        if (b.Length == 0 || s.Length == 0) return result;
        lock (_lock)
        {
            _blake3Index.TryGetValue(b, out var bPaths);
            _sha256Index.TryGetValue(s, out var sPaths);
            if (bPaths == null || sPaths == null) return result;
            var common = new HashSet<string>(bPaths, StringComparer.OrdinalIgnoreCase);
            common.IntersectWith(sPaths);
            foreach (var path in common)
            {
                if (ex.Length > 0 && string.Equals(path, ex, StringComparison.OrdinalIgnoreCase)) continue;
                if (_records.TryGetValue(path, out var rec)) result.Add(rec.Clone());
            }
        }
        return result;
    }

    /// <summary>仅按 Blake3 单表查候选（供 Krokiet 来源或单哈希命中的「疑似重复」展示，不作确认判定）。</summary>
    public List<HashRecord> FindCandidatesByBlake3(string? blake3, string? excludePath = null)
    {
        var b = (blake3 ?? "").Trim().ToLowerInvariant();
        var ex = string.IsNullOrEmpty(excludePath) ? "" : NormalizePath(excludePath!);
        var result = new List<HashRecord>();
        if (b.Length == 0) return result;
        lock (_lock)
        {
            if (!_blake3Index.TryGetValue(b, out var paths)) return result;
            foreach (var path in paths)
            {
                if (ex.Length > 0 && string.Equals(path, ex, StringComparison.OrdinalIgnoreCase)) continue;
                if (_records.TryGetValue(path, out var rec)) result.Add(rec.Clone());
            }
        }
        return result;
    }

    private void RebuildIndexes(Dictionary<string, HashRecord> records)
    {
        var b3 = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var s2 = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in records.Values)
        {
            if (rec.Blake3 is { Length: > 0 })
            {
                var k = rec.Blake3.ToLowerInvariant();
                if (!b3.TryGetValue(k, out var list)) b3[k] = list = new List<string>();
                list.Add(rec.Path);
            }
            if (rec.Sha256 is { Length: > 0 })
            {
                var k = rec.Sha256.ToLowerInvariant();
                if (!s2.TryGetValue(k, out var list)) s2[k] = list = new List<string>();
                list.Add(rec.Path);
            }
        }
        _blake3Index = b3;
        _sha256Index = s2;
    }
}
