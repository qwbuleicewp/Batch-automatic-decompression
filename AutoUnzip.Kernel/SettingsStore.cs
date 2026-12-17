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
                var loaded = JsonSerializer.Deserialize<Dictionary<string, object?>>(raw);
                if (loaded != null)
                {
                    foreach (var key in DefaultSettings.Create().Keys)
                    {
                        if (loaded.TryGetValue(key, out var value))
                            Data[key] = value;
                    }
                }
            }
        }
        catch (Exception)
        {
            // 读坏就退回默认，不阻断启动
        }

        if (Data["known_passwords"] is not List<object>) Data["known_passwords"] = new List<object>();
        if (Data["filter_hashes"] is not List<object>) Data["filter_hashes"] = new List<object>();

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
            return result;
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
