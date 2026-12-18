using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AutoUnzip.Kernel;

/// <summary>settings.json 读写（原子写入）。对应 Python 的 SettingsStore。</summary>
public class SettingsStore
{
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

    // ---- 读 ----
    public void Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                var raw = File.ReadAllText(Path, System.Text.Encoding.UTF8);
                // [v3.2.1+] 旧实现反序列化成 Dictionary<string, object?>，JSON 值全部是 JsonElement；
                // 而全程序大量用 `v is true` / `v is string` / GetBool 的 `v is bool` 判断，
                // 导致从 settings.json 读回的设置全部失效，只有删掉文件让默认值（原生 CLR 类型）
                // 重建时才正常，关闭写回后下次又失效。这里统一递归归一化为原生 CLR 类型，
                // 使磁盘读回的数据与 DefaultSettings.Create() 完全同构；同时保留文件中的额外键。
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
            // 读坏就退回默认，不阻断启动
        }

        // [v3.0.7+] System.Text.Json 反序列化到 object 时，JSON 数组会得到 JsonElement 而非
        // List<object>；旧实现直接判 `is not List<object>` 就重置为空列表，导致 settings.json 里
        // 已保存的 known_passwords / filter_hashes 每次启动都被清空。先统一还原为 List<object>。
        Data["known_passwords"] = AsObjectList(Data["known_passwords"]);
        Data["filter_hashes"] = AsObjectList(Data["filter_hashes"]);

        // [v3.0.7+] 记住的成功密码去重（保序、去空），避免 settings.json 历史重复项越积越多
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

        // filter_hashes 按哈希值去重
        var rawHashes = (List<object>)Data["filter_hashes"]!;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new List<object>();
        foreach (var item in rawHashes)
        {
            string digest;
            if (item is JsonElement je && je.ValueKind == JsonValueKind.Object)
            {
                var d = je.TryGetProperty("h", out var h) ? h.ToString() : "";
                digest = d.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(digest) || seen.Contains(digest)) continue;
                seen.Add(digest);
                cleaned.Add(je);
            }
            else
            {
                digest = (item?.ToString() ?? "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(digest) || seen.Contains(digest)) continue;
                seen.Add(digest);
                cleaned.Add(new Dictionary<string, object?> { ["h"] = digest, ["n"] = "" });
            }
        }
        Data["filter_hashes"] = cleaned;
        Data["log_mode"] = ClampLogMode(Data["log_mode"]);
    }

    // [v3.2.1+] JsonElement → 原生 CLR 值（递归：bool / int / long / double / string / List / Dictionary）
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

    // 单独方法返回 object，避免 switch 表达式把 int/long/double 三分支推断提升为 double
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

    // [v3.0.7+] 兼容 List<object> 与 JSON 反序列化得到的 JsonElement 数组
    private static List<object> AsObjectList(object? value)
    {
        if (value is List<object> list) return list;
        if (value is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
            return je.EnumerateArray().Cast<object>().ToList();
        return new List<object>();
    }

    // ---- 写 ----
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var tmp = Path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Data, WriteOpts), new System.Text.UTF8Encoding(false));
            File.Move(tmp, Path, overwrite: true);
        }
        catch (Exception)
        {
            // 静默忽略
        }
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

    // ---- 便捷属性 ----
    public bool StrongMode => GetBool("strong_mode");
    public bool RecycleBin => GetBool("recycle_bin", true);
    public bool Overwrite => GetBool("overwrite", true);
    public bool KeepOnWarning => GetBool("keep_on_warning", true);
    // [v3.0.0+] 移除 BadReport 属性：坏包结果 txt 整项取消（设置界面与生成逻辑同步移除）
    public bool ExtractAndroid => GetBool("extract_android");
    public bool KeepShell => GetBool("keep_shell");
    public bool BadReport => GetBool("bad_report", false);
    public bool LongNameRule => GetBool("long_name_rule", true);
    public bool FilterDelete => GetBool("filter_delete");
    public int LogMode => ClampLogMode(Data["log_mode"]);

    public List<string> FilterHashes
    {
        get
        {
            var result = new List<string>();
            var raw = (Data["filter_hashes"] as List<object>) ?? new List<object>();
            foreach (var item in raw)
            {
                string? text = null;
                if (item is JsonElement je)
                {
                    text = je.TryGetProperty("h", out var h) ? h.ToString() : je.ToString();
                }
                else if (item is Dictionary<string, object?> d && d.TryGetValue("h", out var hv))
                {
                    text = hv?.ToString();
                }
                else
                {
                    text = item?.ToString();
                }
                var t = (text ?? "").Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(t)) result.Add(t);
            }
            return result;
        }
    }

    public bool AddFilterHash(string digest, string name = "")
    {
        digest = (digest ?? "").Trim().ToLowerInvariant();
        if (digest.Length == 0) return false;
        var values = (Data["filter_hashes"] as List<object>) ?? new List<object>();
        foreach (var item in values)
        {
            string? h = null;
            if (item is JsonElement je && je.TryGetProperty("h", out var hp)) h = hp.ToString();
            else if (item is Dictionary<string, object?> d && d.TryGetValue("h", out var hv)) h = hv?.ToString();
            if (string.Equals(h, digest, StringComparison.OrdinalIgnoreCase)) return false;
        }
        values.Insert(0, new Dictionary<string, object?> { ["h"] = digest, ["n"] = name ?? "" });
        if (values.Count > 1000) values.RemoveRange(1000, values.Count - 1000);
        Data["filter_hashes"] = values;
        Save();
        return true;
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
            // [v3.0.7+] 读取兜底去重（保序）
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
