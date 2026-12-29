using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
namespace AutoUnzip.Kernel;
public class SettingsStore
{
    public const string DefaultFilterFileName = "filter_hashes.txt";
    private static readonly string[] LegacyRemovedKeys =
    {
        "external_tool_enable", "external_tool_path", "external_tool_args",
    };
    private const string FilterFileHeader =
        "# 过滤删除记录：一行一个 SHA-256 哈希（可选 TAB + 原文件名）；# 开头为注释行\n" +
        "# 与 passwords.txt 一样独立存放在程序目录，更新/重置 settings.json 不会丢失；可在「设置 → 过滤」中增删。\n";
    private readonly object _filterLock = new();
    private readonly object _usageLock = new();
    private readonly object _saveLock = new();
    public string Dir { get; }
    public string Path { get; }
    public Dictionary<string, object?> Data { get; private set; }
    public SettingsStore(string? directory = null)
    {
        Dir = directory ?? AppPaths.PickDataDir();
        Path = System.IO.Path.Combine(Dir, "settings.json");
        Data = DefaultSettings.Create();
        Load();
    }
    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };
    public void Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                var raw = File.ReadAllText(Path, System.Text.Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(raw);
                if (loaded != null)
                {
                    foreach (var kv in loaded)
                    {
                        var val = Normalize(kv.Value);
                        if (val != null) Data[kv.Key] = val;
                    }
                }
            }
        }
        catch (Exception)
        {
        }
        DropLegacyKeys();
        Data["known_passwords"] = AsObjectList(Data["known_passwords"]);
        Data["filter_hashes"] = AsObjectList(Data["filter_hashes"]);
        Data["dup_check_folders"] = AsObjectList(Data.TryGetValue("dup_check_folders", out var dcf) ? dcf : null);
        var seenPasswords = new HashSet<string>(StringComparer.Ordinal);
        var cleanPasswords = new List<object>();
        foreach (var item in (List<object>)Data["known_passwords"]!)
        {
            var s = item is JsonElement je && je.ValueKind == JsonValueKind.String
                ? je.GetString() ?? ""
                : item?.ToString() ?? "";
            if (s.Length == 0 || !seenPasswords.Add(s)) continue;
            cleanPasswords.Add(item!);
        }
        Data["known_passwords"] = cleanPasswords;
        Data["password_usage"] = NormalizeUsage(Data.TryGetValue("password_usage", out var usageRaw) ? usageRaw : null);
        var legacyHashes = new List<object>();
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in (List<object>)Data["filter_hashes"]!)
        {
            if (!TryParseFilterEntry(item, out var digest, out var name)) continue;
            if (!seenHashes.Add(digest)) continue;
            legacyHashes.Add(NewFilterEntry(digest, name));
            if (legacyHashes.Count >= 1000) break;
        }
        var filterPath = FilterFile;
        if (File.Exists(filterPath))
        {
            Data["filter_hashes"] = ReadFilterFile(filterPath).Cast<object>().ToList();
        }
        else
        {
            Data["filter_hashes"] = legacyHashes;
            WriteFilterFileLocked((List<object>)Data["filter_hashes"]!);
        }
        Data["log_mode"] = ClampLogMode(Data["log_mode"]);
        if (Data.TryGetValue("restoreab_priority_suffixes", out var rpsVal) && rpsVal is string rpsStr)
        {
            var norm = rpsStr.Trim().ToLowerInvariant();
            if (norm.Length > 0 && norm == BottomExtractor.RestoreabPrioritySuffixesLegacyDefault.Trim().ToLowerInvariant())
                Data["restoreab_priority_suffixes"] = ".pdf";
        }
    }
    private static object? Normalize(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => NormalizeNumber(el),
        JsonValueKind.Array => ToObjectList(el),
        JsonValueKind.Object => ToObjectDict(el),
        _ => null,
    };
    private static object NormalizeNumber(JsonElement el)
    {
        if (el.TryGetInt32(out var i)) return i;
        if (el.TryGetInt64(out var l)) return l;
        return el.GetDouble();
    }
    private static List<object> ToObjectList(JsonElement el)
    {
        var list = new List<object>();
        foreach (var item in el.EnumerateArray())
        {
            var v = Normalize(item);
            if (v != null) list.Add(v);
        }
        return list;
    }
    private static Dictionary<string, object?> ToObjectDict(JsonElement el)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in el.EnumerateObject())
            dict[prop.Name] = Normalize(prop.Value);
        return dict;
    }
    private static List<object> AsObjectList(object? value)
    {
        if (value is List<object> list) return list;
        if (value is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
            return je.EnumerateArray().Cast<object>().ToList();
        return new List<object>();
    }
    public static bool IsValidSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (var c in value)
        {
            var hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }
    private static Dictionary<string, object?> NewFilterEntry(string hash, string name) =>
        new() { ["h"] = hash, ["n"] = name ?? "" };
    private static string SanitizeFilterName(string? name) =>
        (name ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
    private static bool TryParseFilterEntry(object? item, out string hash, out string name)
    {
        hash = "";
        name = "";
        string? rawHash = null;
        string? rawName = null;
        if (item is Dictionary<string, object?> dict)
        {
            if (dict.TryGetValue("h", out var hv) && hv is not null) rawHash = hv.ToString();
            if (dict.TryGetValue("n", out var nv) && nv is not null) rawName = nv.ToString();
        }
        else if (item is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Object)
            {
                if (je.TryGetProperty("h", out var hp) && hp.ValueKind == JsonValueKind.String)
                    rawHash = hp.GetString();
                if (je.TryGetProperty("n", out var np) && np.ValueKind == JsonValueKind.String)
                    rawName = np.GetString();
            }
            else if (je.ValueKind == JsonValueKind.String)
            {
                rawHash = je.GetString();
            }
        }
        else if (item is string s)
        {
            rawHash = s;
        }
        if (rawHash is null) return false;
        var normalized = rawHash.Trim().ToLowerInvariant();
        if (!IsValidSha256(normalized)) return false;
        hash = normalized;
        name = SanitizeFilterName(rawName);
        return true;
    }
    private static List<Dictionary<string, object?>> ReadFilterFile(string path)
    {
        var entries = new List<Dictionary<string, object?>>();
        byte[] raw;
        try { raw = File.ReadAllBytes(path); }
        catch (Exception) { return entries; }
        var text = PasswordRules.DecodeText(raw);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            string hashPart;
            string namePart = "";
            var tab = line.IndexOf('\t');
            if (tab >= 0)
            {
                hashPart = line[..tab].Trim();
                namePart = line[(tab + 1)..].Trim();
            }
            else
            {
                var sp = line.IndexOf(' ');
                if (sp >= 0)
                {
                    hashPart = line[..sp].Trim();
                    namePart = line[(sp + 1)..].Trim();
                }
                else
                {
                    hashPart = line;
                }
            }
            var hash = hashPart.ToLowerInvariant();
            if (!IsValidSha256(hash) || !seen.Add(hash)) continue;
            entries.Add(NewFilterEntry(hash, namePart));
            if (entries.Count >= 1000) break;
        }
        return entries;
    }
    private void WriteFilterFileLocked(List<object>? entries = null)
    {
        try
        {
            var path = FilterFile;
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            entries ??= AsObjectList(Data.TryGetValue("filter_hashes", out var v) ? v : null);
            var sb = new StringBuilder();
            sb.Append(FilterFileHeader);
            foreach (var item in entries)
            {
                if (!TryParseFilterEntry(item, out var digest, out var name)) continue;
                sb.Append(digest);
                if (name.Length > 0) sb.Append('\t').Append(name);
                sb.Append('\n');
            }
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception)
        {
        }
    }
    public string FilterFile
    {
        get
        {
            var raw = GetStr("filter_file", DefaultFilterFileName).Trim();
            if (raw.Length == 0) raw = DefaultFilterFileName;
            return System.IO.Path.IsPathRooted(raw) ? raw : System.IO.Path.Combine(Dir, raw);
        }
    }
    public void Save()
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                DropLegacyKeys();
                var tmp = Path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Data, WriteOpts), new System.Text.UTF8Encoding(false));
                File.Move(tmp, Path, overwrite: true);
            }
            catch (Exception)
            {
            }
        }
    }
    private void DropLegacyKeys()
    {
        foreach (var key in LegacyRemovedKeys) Data.Remove(key);
    }
    public static int ClampLogMode(object? value)
    {
        if (value == null) return 0;
        if (value is int i) return i is 0 or 1 or 2 ? i : 0;
        if (int.TryParse(value.ToString(), out var n)) return n is 0 or 1 or 2 ? n : 0;
        return 0;
    }
    private bool GetBool(string key, bool def = false) =>
        Data.TryGetValue(key, out var v) && v != null && v is bool b ? b : def;
    private string GetStr(string key, string def = "") =>
        Data.TryGetValue(key, out var v) && v != null ? v.ToString() ?? def : def;
    public static int ClampExtractParallel(object? value)
    {
        if (value is int i) return i is 1 or 2 or 4 ? i : 4;
        if (value != null && int.TryParse(value.ToString(), out var n)) return n is 1 or 2 or 4 ? n : 4;
        return 4;
    }
    public bool StrongMode => GetBool("strong_mode");
    public bool BottomMode => GetBool("bottom_mode");
    public bool PasswordUsageEnabled => GetBool("password_usage_count", true);
    public bool RecycleBin => GetBool("recycle_bin", true);
    public bool Overwrite => GetBool("overwrite", true);
    public bool KeepOnWarning => GetBool("keep_on_warning", true);
    public bool ExtractAndroid => GetBool("extract_android");
    public bool KeepShell => GetBool("keep_shell");
    public bool BadReport => GetBool("bad_report", false);
    public bool LongNameRule => GetBool("long_name_rule", true);
    public bool FilterDelete => GetBool("filter_delete");
    public int LogMode => ClampLogMode(Data["log_mode"]);
    public bool ExtractParallelEnabled => GetBool("extract_parallel_enable", true);
    public int ExtractParallel => ExtractParallelEnabled
        ? ClampExtractParallel(Data.TryGetValue("extract_parallel", out var v) ? v : null)
        : 1;
    public void SetExtractParallel(int value)
    {
        Data["extract_parallel"] = ClampExtractParallel(value);
        Save();
    }
    public bool PasswordParallelEnabled => GetBool("password_parallel_enable", true);
    public int PasswordParallel
    {
        get
        {
            if (!PasswordParallelEnabled) return 1;
            int configured = Data.TryGetValue("password_parallel", out var v) && v is int i && i > 0 ? i : 2;
            int cpuCap = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
            return Math.Clamp(configured, 1, cpuCap);
        }
    }
    public bool MemAccelEnable => GetBool("mem_accel_enable", true);
    public bool ContextMenuEnabled => GetBool("context_menu_enable", true);
    public static string? ValidateOutputDirText(string? raw, out string note)
    {
        note = "";
        var text = (raw ?? "").Trim();
        if (text.Length == 0)
        {
            note = "未填写输出文件夹，将按原文件夹输出。";
            return null;
        }
        if (!System.IO.Path.IsPathRooted(text))
        {
            note = "输出文件夹需填写完整路径（含盘符），将按原文件夹输出。";
            return null;
        }
        try
        {
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var full = System.IO.Path.GetFullPath(text);
            var root = System.IO.Path.GetPathRoot(full) ?? "";
            var rest = full.Substring(root.Length);
            foreach (var part in rest.Split(new[] { System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.IndexOfAny(invalid) >= 0)
                {
                    note = $"输出文件夹路径含非法字符，将按原文件夹输出：{text}";
                    return null;
                }
            }
            if (File.Exists(full))
            {
                note = $"输出文件夹指向的是文件而非文件夹，将按原文件夹输出：{full}";
                return null;
            }
            if (!Directory.Exists(full))
                note = $"输出文件夹不存在，解压时将自动创建：{full}";
            return full.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            note = $"输出文件夹路径无效（{ex.Message}），将按原文件夹输出：{text}";
            return null;
        }
    }
    public string? ResolveOutputDir(out string note)
    {
        note = "";
        if (OutputOriginalDir) return null;
        var full = ValidateOutputDirText(OutputCustomDir, out note);
        if (full == null) return null;
        try
        {
            if (!Directory.Exists(full))
            {
                Directory.CreateDirectory(full);
                note = $"已自动创建输出文件夹：{full}";
            }
            else if (note.Length > 0)
            {
                note = "";
            }
            return full;
        }
        catch (Exception ex)
        {
            note = $"无法创建/访问输出文件夹（{ex.Message}），已回退原文件夹输出：{full}";
            return null;
        }
    }
    public bool OutputOriginalDir => GetBool("output_original_dir", true);
    public string OutputCustomDir => GetStr("output_custom_dir", "").Trim();
    public bool HashRecordEnabled => GetBool("hash_record_enable", false);
    public bool HashRecordDualFormat => GetBool("hash_record_dual_format", true);
    public string RecordDirectory
    {
        get
        {
            var raw = GetStr("hash_record_dir", "").Trim();
            if (raw.Length == 0) return Dir;
            return System.IO.Path.IsPathRooted(raw) ? raw : System.IO.Path.Combine(Dir, raw);
        }
    }
    public int DupNameThreshold => DupReminder.ParseThreshold(Data.TryGetValue("dup_name_threshold", out var v) ? v : null);
    public bool BuiltinDupDeleted => GetBool("dup_builtin_deleted", false);
    public string EverythingEsPath => GetStr("everything_es_path", "").Trim();
    public bool DupJumpBatEnabled => GetBool("dup_jump_bat_enable", false);
    public bool QueueDupCheckEnabled
    {
        get
        {
            if (!HashRecordEnabled) return false;
            if (Data.TryGetValue("queue_dup_check_enable", out var v) && v is bool b) return b;
            return false;
        }
    }
    public bool CaesiumEnable => GetBool("caesium_enable", false);
    public void SetQueueDupCheckEnabled(bool enabled)
    {
        Data["queue_dup_check_enable"] = enabled;
        Save();
    }
    public List<string> DupCheckFolders
    {
        get
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in AsObjectList(Data.TryGetValue("dup_check_folders", out var v) ? v : null))
            {
                var s = item?.ToString() ?? "";
                if (s.Trim().Length == 0) continue;
                if (seen.Add(s.Trim())) result.Add(s.Trim());
            }
            return result;
        }
    }
    public void SetDupCheckFolders(IEnumerable<string> folders)
    {
        var list = folders.Select(f => f?.Trim() ?? "")
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<object>().ToList();
        Data["dup_check_folders"] = list;
        Save();
    }
    public List<string> FilterHashes
    {
        get
        {
            var result = new List<string>();
            lock (_filterLock)
            {
                var raw = AsObjectList(Data.TryGetValue("filter_hashes", out var v) ? v : null);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in raw)
                {
                    if (!TryParseFilterEntry(item, out var digest, out _)) continue;
                    if (seen.Add(digest)) result.Add(digest);
                }
            }
            return result;
        }
    }
    public List<(string Hash, string Name)> GetFilterEntries()
    {
        var result = new List<(string, string)>();
        lock (_filterLock)
        {
            var raw = AsObjectList(Data.TryGetValue("filter_hashes", out var v) ? v : null);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in raw)
            {
                if (!TryParseFilterEntry(item, out var digest, out var name)) continue;
                if (!seen.Add(digest)) continue;
                result.Add((digest, name));
            }
        }
        return result;
    }
    public bool AddFilterHash(string digest, string name = "")
    {
        digest = (digest ?? "").Trim().ToLowerInvariant();
        if (!IsValidSha256(digest)) return false;
        lock (_filterLock)
        {
            var values = AsObjectList(Data.TryGetValue("filter_hashes", out var v) ? v : null);
            var kept = new List<object>();
            var exists = false;
            foreach (var item in values)
            {
                if (!TryParseFilterEntry(item, out var existing, out var existingName)) continue;
                if (string.Equals(existing, digest, StringComparison.OrdinalIgnoreCase)) exists = true;
                kept.Add(NewFilterEntry(existing, existingName));
            }
            if (exists) return false;
            kept.Insert(0, NewFilterEntry(digest, SanitizeFilterName(name)));
            if (kept.Count > 1000) kept.RemoveRange(1000, kept.Count - 1000);
            Data["filter_hashes"] = kept;
            WriteFilterFileLocked(kept);
            Save();
            return true;
        }
    }
    public int RemoveFilterHashes(IEnumerable<string> digests)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in digests ?? Enumerable.Empty<string>())
        {
            var t = (d ?? "").Trim().ToLowerInvariant();
            if (IsValidSha256(t)) targets.Add(t);
        }
        if (targets.Count == 0) return 0;
        lock (_filterLock)
        {
            var values = AsObjectList(Data.TryGetValue("filter_hashes", out var v) ? v : null);
            var kept = new List<object>();
            int removed = 0;
            foreach (var item in values)
            {
                if (!TryParseFilterEntry(item, out var hash, out var name)) continue;
                if (targets.Contains(hash)) { removed++; continue; }
                kept.Add(NewFilterEntry(hash, name));
            }
            if (removed == 0) return 0;
            Data["filter_hashes"] = kept;
            WriteFilterFileLocked(kept);
            Save();
            return removed;
        }
    }
    public void ClearFilterHashes()
    {
        lock (_filterLock)
        {
            var empty = new List<object>();
            Data["filter_hashes"] = empty;
            WriteFilterFileLocked(empty);
            Save();
        }
    }
    public List<string> KnownPasswords
    {
        get
        {
            var result = new List<string>();
            var raw = (Data["known_passwords"] as List<object>) ?? new List<object>();
            foreach (var item in raw)
                if (item is JsonElement je && je.ValueKind == JsonValueKind.String)
                    result.Add(je.GetString() ?? "");
                else if (item != null && !string.IsNullOrEmpty(item.ToString()))
                    result.Add(item.ToString()!);
            return result.Distinct(StringComparer.Ordinal).ToList();
        }
    }
    public string PasswordFile
    {
        get
        {
            var raw = GetStr("password_file", "passwords.txt");
            return System.IO.Path.IsPathRooted(raw) ? raw : System.IO.Path.Combine(Dir, raw);
        }
    }
    public string PriorityRulesFile
    {
        get
        {
            var raw = GetStr("priority_rules_file", "priority_rules.txt");
            return System.IO.Path.IsPathRooted(raw) ? raw : System.IO.Path.Combine(Dir, raw);
        }
    }
    public void RememberPassword(string password)
    {
        if (string.IsNullOrEmpty(password)) return;
        var known = KnownPasswords.Where(p => p != password).ToList();
        known.Insert(0, password);
        if (known.Count > 30) known = known.Take(30).ToList();
        Data["known_passwords"] = known.Cast<object>().ToList();
        Save();
    }
    private static int ParseUsageCount(object? value)
    {
        if (value == null) return 0;
        if (value is int i) return Math.Max(0, i);
        if (value is long l) return l > int.MaxValue ? int.MaxValue : (int)Math.Max(0, l);
        if (value is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out var n)) return Math.Max(0, n);
            if (je.ValueKind == JsonValueKind.String && int.TryParse(je.GetString(), out var s)) return Math.Max(0, s);
            return 0;
        }
        return int.TryParse(value.ToString(), out var parsed) ? Math.Max(0, parsed) : 0;
    }
    private static Dictionary<string, object?> NormalizeUsage(object? raw)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (raw is Dictionary<string, object?> dict)
        {
            foreach (var (key, val) in dict)
            {
                if (string.IsNullOrEmpty(key)) continue;
                var count = ParseUsageCount(val);
                if (count > 0) result[key] = count;
            }
        }
        else if (raw is JsonElement je && je.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in je.EnumerateObject())
            {
                if (string.IsNullOrEmpty(prop.Name)) continue;
                var count = ParseUsageCount(prop.Value);
                if (count > 0) result[prop.Name] = count;
            }
        }
        return result;
    }
    public Dictionary<string, int> GetPasswordUsage()
    {
        lock (_usageLock)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            var normalized = NormalizeUsage(Data.TryGetValue("password_usage", out var raw) ? raw : null);
            foreach (var (key, val) in normalized) result[key] = ParseUsageCount(val);
            return result;
        }
    }
    public int GetPasswordUsageCount(string password)
    {
        if (string.IsNullOrEmpty(password)) return 0;
        lock (_usageLock)
        {
            var normalized = NormalizeUsage(Data.TryGetValue("password_usage", out var raw) ? raw : null);
            return normalized.TryGetValue(password, out var val) ? ParseUsageCount(val) : 0;
        }
    }
    public void RecordPasswordSuccess(string password)
    {
        if (string.IsNullOrEmpty(password)) return;
        lock (_usageLock)
        {
            var known = KnownPasswords.Where(p => p != password).ToList();
            known.Insert(0, password);
            if (known.Count > 30) known = known.Take(30).ToList();
            Data["known_passwords"] = known.Cast<object>().ToList();
            if (PasswordUsageEnabled)
            {
                var usage = NormalizeUsage(Data.TryGetValue("password_usage", out var raw) ? raw : null);
                var count = usage.TryGetValue(password, out var existing) ? ParseUsageCount(existing) : 0;
                usage[password] = count + 1;
                Data["password_usage"] = usage;
            }
            Save();
        }
    }
    public bool AppendPasswordFile(string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        var existing = PasswordRules.LoadPasswordFile(PasswordFile);
        if (existing.Contains(password)) return false;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(PasswordFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var old = File.Exists(PasswordFile)
                ? File.ReadAllText(PasswordFile, System.Text.Encoding.UTF8)
                : "";
            if (old.Length > 0 && !old.EndsWith("\n")) old += "\n";
            File.WriteAllText(PasswordFile, old + password + "\n", new System.Text.UTF8Encoding(false));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
