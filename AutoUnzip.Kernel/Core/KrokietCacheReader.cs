using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
namespace AutoUnzip.Kernel;
public sealed class KrokietCacheEntry
{
    public string Path { get; set; } = "";
    public long ModifiedDate { get; set; }
    public long Size { get; set; }
    public string Hash { get; set; } = "";
}
public static class KrokietCacheReader
{
    public const string CacheDirEnv = "CZKAWKA_CACHE_PATH";
    public const string DuplicatePrefix = "cache_duplicates_Blake3_";
    public const int CurrentDuplicateVersion = 120;
    public static string DefaultCacheDir()
    {
        var env = Environment.GetEnvironmentVariable(CacheDirEnv);
        if (!string.IsNullOrWhiteSpace(env)) return env;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return System.IO.Path.Combine(local, "Qarmin", "Czkawka", "cache");
    }
    public static string? FindFullHashCache(string? dir = null)
    {
        dir ??= DefaultCacheDir();
        if (!Directory.Exists(dir)) return null;
        var candidates = new List<(int version, int kindRank, string path)>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, DuplicatePrefix + "*"))
            {
                var name = System.IO.Path.GetFileName(file);
                var ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
                if (ext != ".bin" && ext != ".json") continue;
                if (name.Contains("prehash", StringComparison.OrdinalIgnoreCase)) continue;
                var middle = name[..^ext.Length];
                var suffix = middle.StartsWith(DuplicatePrefix, StringComparison.OrdinalIgnoreCase)
                    ? middle[DuplicatePrefix.Length..]
                    : "";
                int version = 0;
                if (!int.TryParse(suffix, out version)) version = suffix.Length > 0 ? 0 : -1;
                int rank = version == CurrentDuplicateVersion ? 0 : 1;
                int kindRank = ext == ".bin" ? 0 : 1;
                candidates.Add((rank == 0 ? -1000 + kindRank : -version * 2 + kindRank, 0, file));
            }
        }
        catch (Exception)
        {
            return null;
        }
        if (candidates.Count == 0) return null;
        return candidates.OrderBy(c => c.version).ThenBy(c => c.path, StringComparer.OrdinalIgnoreCase).First().path;
    }
    public static List<KrokietCacheEntry> Read(string file)
    {
        try
        {
            byte[] raw;
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var ms = new MemoryStream())
            {
                fs.CopyTo(ms);
                raw = ms.ToArray();
            }
            var ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
            return ext == ".json" ? ParseJson(Encoding.UTF8.GetString(raw)) : ParseBin(raw);
        }
        catch (Exception)
        {
            return new List<KrokietCacheEntry>();
        }
    }
    public static List<KrokietCacheEntry> ParseBin(byte[] data)
    {
        var list = new List<KrokietCacheEntry>();
        int pos = 0;
        var count = ReadVarInt(data, ref pos);
        if (count > 50_000_000) throw new InvalidDataException("Krokiet 缓存条数异常");
        for (ulong i = 0; i < count; i++)
        {
            var pathEntry = new KrokietCacheEntry();
            var pathLen = ReadVarInt(data, ref pos);
            if (pathLen > (ulong)(data.Length - pos)) throw new InvalidDataException("Krokiet 缓存 path 越界");
            pathEntry.Path = Encoding.UTF8.GetString(data, pos, (int)pathLen);
            pos += (int)pathLen;
            pathEntry.ModifiedDate = unchecked((long)ReadVarInt(data, ref pos));
            pathEntry.Size = unchecked((long)ReadVarInt(data, ref pos));
            var hashLen = ReadVarInt(data, ref pos);
            if (hashLen > (ulong)(data.Length - pos)) throw new InvalidDataException("Krokiet 缓存 hash 越界");
            pathEntry.Hash = Encoding.ASCII.GetString(data, pos, (int)hashLen).ToLowerInvariant();
            pos += (int)hashLen;
            list.Add(pathEntry);
        }
        return list;
    }
    private static ulong ReadVarInt(byte[] data, ref int pos)
    {
        if (pos >= data.Length) throw new InvalidDataException("Krokiet 缓存数据提前结束");
        byte b = data[pos++];
        if (b < 251) return b;
        if (b == 251)
        {
            if (pos + 2 > data.Length) throw new InvalidDataException("Krokiet 缓存 varint 越界");
            var v = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos, 2));
            pos += 2;
            return v;
        }
        if (b == 252)
        {
            if (pos + 4 > data.Length) throw new InvalidDataException("Krokiet 缓存 varint 越界");
            var v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            return v;
        }
        if (b == 253)
        {
            if (pos + 8 > data.Length) throw new InvalidDataException("Krokiet 缓存 varint 越界");
            var v = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(pos, 8));
            pos += 8;
            return v;
        }
        throw new InvalidDataException("Krokiet 缓存 varint 标记非法");
    }
    public static byte[] WriteBin(IEnumerable<KrokietCacheEntry> entries)
    {
        var sorted = entries.OrderBy(e => e.Path ?? "", Utf8PathComparer.Instance).ToList();
        using var ms = new MemoryStream();
        WriteVarInt(ms, (ulong)sorted.Count);
        foreach (var entry in sorted)
        {
            var pathBytes = Encoding.UTF8.GetBytes(entry.Path ?? "");
            WriteVarInt(ms, (ulong)pathBytes.Length);
            ms.Write(pathBytes, 0, pathBytes.Length);
            WriteVarInt(ms, unchecked((ulong)Math.Max(0, entry.ModifiedDate)));
            WriteVarInt(ms, unchecked((ulong)Math.Max(0, entry.Size)));
            var hashBytes = Encoding.ASCII.GetBytes((entry.Hash ?? "").ToLowerInvariant());
            WriteVarInt(ms, (ulong)hashBytes.Length);
            ms.Write(hashBytes, 0, hashBytes.Length);
        }
        return ms.ToArray();
    }
    private static void WriteVarInt(Stream stream, ulong value)
    {
        if (value < 251)
        {
            stream.WriteByte((byte)value);
        }
        else if (value <= ushort.MaxValue)
        {
            stream.WriteByte(251);
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(buf, (ushort)value);
            stream.Write(buf);
        }
        else if (value <= uint.MaxValue)
        {
            stream.WriteByte(252);
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)value);
            stream.Write(buf);
        }
        else
        {
            stream.WriteByte(253);
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
            stream.Write(buf);
        }
    }
    private sealed class Utf8PathComparer : IComparer<string>
    {
        public static readonly Utf8PathComparer Instance = new();
        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;
            var a = Encoding.UTF8.GetBytes(x);
            var b = Encoding.UTF8.GetBytes(y);
            return a.AsSpan().SequenceCompareTo(b);
        }
    }
    public static List<KrokietCacheEntry> ParseJson(string json)
    {
        var list = new List<KrokietCacheEntry>();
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
                var entry = new KrokietCacheEntry
                {
                    Path = GetString(el, "path") ?? "",
                    ModifiedDate = GetLong(el, "modified_date", "modifiedDate"),
                    Size = GetLong(el, "size", "Size"),
                    Hash = (GetString(el, "hash") ?? GetString(el, "blake3") ?? "").ToLowerInvariant(),
                };
                if (entry.Path.Length == 0) continue;
                list.Add(entry);
            }
        }
        catch (Exception)
        {
        }
        return list;
    }
    private static string? GetString(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (prop.Value.ValueKind == JsonValueKind.String) return prop.Value.GetString();
            if (prop.Value.ValueKind == JsonValueKind.Number) return prop.Value.GetRawText();
        }
        return null;
    }
    private static long GetLong(JsonElement obj, string name, string alt)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(prop.Name, alt, StringComparison.OrdinalIgnoreCase)) continue;
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out var v)) return v;
            if (prop.Value.ValueKind == JsonValueKind.String && long.TryParse(prop.Value.GetString(), out var s)) return s;
        }
        return 0;
    }
    public static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };
    public static string BuildJson(IEnumerable<KrokietCacheEntry> entries)
    {
        var list = entries.OrderBy(e => e.Path ?? "", Utf8PathComparer.Instance)
            .Select(e => new Dictionary<string, object?>
            {
                ["path"] = e.Path ?? "",
                ["modified_date"] = e.ModifiedDate,
                ["size"] = e.Size,
                ["hash"] = e.Hash ?? "",
            }).ToList();
        return JsonSerializer.Serialize(list, JsonWriteOptions);
    }
}
