using System.IO;
using System.Text;
using System.Text.Json;
namespace AutoUnzip.Kernel;
public sealed class HashRecord
{
    public string Path { get; set; } = "";
    public long ModifiedDate { get; set; }
    public long Size { get; set; }
    public string Blake3 { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Crc32 { get; set; } = "";
    public string Name => System.IO.Path.GetFileName(Path);
    public HashRecord Clone() => new()
    {
        Path = Path, ModifiedDate = ModifiedDate, Size = Size,
        Blake3 = Blake3, Sha256 = Sha256, Crc32 = Crc32,
    };
}
public sealed class HashRecordStore
{
    public const string Blake3FileName = "blake3_records.json";
    public const string Sha256FileName = "sha256_records.json";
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
    public void Load()
    {
        var loaded = new Dictionary<string, HashRecord>(StringComparer.OrdinalIgnoreCase);
        try
        {
            bool hasBlake3 = File.Exists(Blake3Path);
            bool hasSha256 = File.Exists(Sha256Path);
            if (hasBlake3 || hasSha256)
            {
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
        }
    }
    private static void AtomicWriteText(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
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
    public List<HashRecord> Snapshot()
    {
        lock (_lock) return _records.Values.Select(r => r.Clone()).ToList();
    }
    public bool Upsert(HashRecord record, bool save = true) => UpsertMany(new[] { record }, save) > 0;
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
