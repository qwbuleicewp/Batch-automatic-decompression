using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AutoUnzip.Kernel;

/// <summary>settings.json 读写（原子写入）。对应 Python 的 SettingsStore。</summary>
public class SettingsStore
{
    public const string DefaultFilterFileName = "filter_hashes.txt";

    // 已删除的历史死配置（无任何读取点）：加载旧 settings.json 时丢弃，保存时自动清理残留键
    private static readonly string[] LegacyRemovedKeys =
    {
        "external_tool_enable", "external_tool_path", "external_tool_args",
    };

    // [v3.4.1+] 过滤哈希外部文件（与 passwords.txt 同风格：UTF-8 纯文本，一行一条，# 开头为注释）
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

        // 丢弃旧 settings.json 中残留的历史死配置，避免加载后出现幽灵设置项
        DropLegacyKeys();

        // [v3.0.7+] System.Text.Json 反序列化到 object 时，JSON 数组会得到 JsonElement 而非
        // List<object>；旧实现直接判 `is not List<object>` 就重置为空列表，导致 settings.json 里
        // 已保存的 known_passwords / filter_hashes 每次启动都被清空。先统一还原为 List<object>。
        Data["known_passwords"] = AsObjectList(Data["known_passwords"]);
        Data["filter_hashes"] = AsObjectList(Data["filter_hashes"]);
        // [v3.7.0+] 排查文件夹列表（新文件名字配对）
        Data["dup_check_folders"] = AsObjectList(Data.TryGetValue("dup_check_folders", out var dcf) ? dcf : null);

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

        // [v3.6.0+] 密码使用次数：归一化为「密码 → 正整数次数」，丢弃空键/非法值
        Data["password_usage"] = NormalizeUsage(Data.TryGetValue("password_usage", out var usageRaw) ? usageRaw : null);

        // [v3.4.1+] 修复过滤哈希被重置的根因：
        // v3.2.1 起 Normalize 已经把 JSON 对象转成 Dictionary<string, object?>，但旧去重逻辑只认
        // JsonElement 对象，Dictionary 落到 else 分支被 `item.ToString()` 变成类型名
        // "system.collections.generic.dictionary`2[system.string,system.object]"，于是每次启动
        // 所有有效哈希都被这一条脏数据替换，随后任何一次 Save 又把它写回 settings.json。
        // 现在统一交给 TryParseFilterEntry：兼容 Dictionary / JsonElement / 纯哈希字符串，
        // 并只接受合法的 64 位十六进制 SHA-256，脏数据直接丢弃。
        var legacyHashes = new List<object>();
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in (List<object>)Data["filter_hashes"]!)
        {
            if (!TryParseFilterEntry(item, out var digest, out var name)) continue;
            if (!seenHashes.Add(digest)) continue;
            legacyHashes.Add(NewFilterEntry(digest, name));
            if (legacyHashes.Count >= 1000) break;
        }

        // [v3.4.1+] 过滤哈希外部化（像密码组 passwords.txt 一样独立记录，避免更新/重置丢数据）：
        //   外部文件存在 → 以它为准恢复（即使 settings.json 被覆盖或改坏也能找回）；
        //   外部文件不存在 → 首次升级，把 settings.json 里仍有效的旧哈希迁移写入外部文件。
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

        // [v4.1.3] RE 合并文件目前只会是 .pdf：旧版默认「RE 优先后缀」列表（含 .mp4/.jpg 等一长串）自动收窄为 .pdf，
        // 其余后缀的伪装文件交给 apate 或强转模式（改后缀）处理，避免把普通视频/图片误送 re 插件反复起进程。
        if (Data.TryGetValue("restoreab_priority_suffixes", out var rpsVal) && rpsVal is string rpsStr)
        {
            var norm = rpsStr.Trim().ToLowerInvariant();
            if (norm.Length > 0 && norm == BottomExtractor.RestoreabPrioritySuffixesLegacyDefault.Trim().ToLowerInvariant())
                Data["restoreab_priority_suffixes"] = ".pdf";
        }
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

    // ---- 过滤哈希记录（[v3.4.1+] 外部文件 + settings.json 镜像）----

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

    /// <summary>解析单条过滤记录（Dictionary / JsonElement 对象 / 纯哈希字符串），非法返回 false。</summary>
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

    /// <summary>读取外部过滤哈希文件；跳过注释/空行/非法哈希，按首次出现去重并保序。</summary>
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

            // 标准写法：哈希[TAB文件名]；同时兼容手工编辑时的「哈希 空格 文件名」或仅哈希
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

    /// <summary>把当前过滤记录原子写入外部文件（调用方需持有 _filterLock，或处于启动单线程阶段）。</summary>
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
            // 静默忽略（与 Save 一致）；内存与 settings.json 镜像仍可用
        }
    }

    /// <summary>过滤哈希外部记录文件路径（默认程序目录下 filter_hashes.txt，可在 settings.json 用 filter_file 改）。</summary>
    public string FilterFile
    {
        get
        {
            var raw = GetStr("filter_file", DefaultFilterFileName).Trim();
            if (raw.Length == 0) raw = DefaultFilterFileName;
            return System.IO.Path.IsPathRooted(raw) ? raw : System.IO.Path.Combine(Dir, raw);
        }
    }

    // ---- 写 ----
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
                // 静默忽略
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

    // [不同盘并行] 解压工作线程上限：仅接受 1 / 2 / 4，其余回落保守默认 4
    public static int ClampExtractParallel(object? value)
    {
        if (value is int i) return i is 1 or 2 or 4 ? i : 4;
        if (value != null && int.TryParse(value.ToString(), out var n)) return n is 1 or 2 or 4 ? n : 4;
        return 4;
    }

    // ---- 便捷属性 ----
    public bool StrongMode => GetBool("strong_mode");
    // [v3.6.0+] 直接解压到底模式
    public bool BottomMode => GetBool("bottom_mode");
    // [v3.6.0+] 是否启用密码使用次数优化（默认开）
    public bool PasswordUsageEnabled => GetBool("password_usage_count", true);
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

    // [不同盘并行] 工作线程上限（1/2/4，默认 4；同盘仍严格串行）。
    // [v4.2.0] 不同盘并发解压开关（默认开；关闭时强制单线程，重启后生效）
    public bool ExtractParallelEnabled => GetBool("extract_parallel_enable", true);
    public int ExtractParallel => ExtractParallelEnabled
        ? ClampExtractParallel(Data.TryGetValue("extract_parallel", out var v) ? v : null)
        : 1;
    public void SetExtractParallel(int value)
    {
        Data["extract_parallel"] = ClampExtractParallel(value);
        Save();
    }

    // [v4.2.0] 多线程并行碰撞密码开关（默认开；关闭时强制单线程，具体并发仍由自适应算法识别）
    public bool PasswordParallelEnabled => GetBool("password_parallel_enable", true);

    /// <summary>[新想法1] 并行密码试解的线程上限（1~4，按 CPU 核数夹取；由在跑任务数进一步缩减）。</summary>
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

    /// <summary>[新想法 2] 运行内存加速解压（环形缓冲）总开关，默认开；满足保守条件才自动启用。</summary>
    public bool MemAccelEnable => GetBool("mem_accel_enable", true);

    /// <summary>[v4.2.0] 资源管理器右键菜单集成开关（设置 → 常规控制），默认开。</summary>
    public bool ContextMenuEnabled => GetBool("context_menu_enable", true);

    /// <summary>
    /// [第四节 新想法 3] 只做语法/存在性校验（不创建目录），供界面即时提示使用。
    /// 返回规范化完整路径；path 为 null 表示应回退原文件夹输出，note 为面向用户的清晰原因。
    /// </summary>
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

    /// <summary>
    /// [第四节 新想法 3] 解析本次拖入生效的自定义输出目录：
    /// 勾选「原文件夹输出」时返回 null；未勾选且路径有效时自动创建目录并返回完整路径；
    /// 空/非法/创建失败均回退 null，并通过 note 给出清晰提示（不抛异常）。
    /// </summary>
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

    // [第四节 新想法 3] 输出位置：默认勾选「原文件夹输出」；取消勾选后使用自定义输出文件夹
    public bool OutputOriginalDir => GetBool("output_original_dir", true);
    public string OutputCustomDir => GetStr("output_custom_dir", "").Trim();

    // ---- [v3.7.0+] 解压哈希记录 / Krokiet 查重设置 ----
    /// <summary>解压成功后是否记录哈希并查重提醒（默认关，需在设置里手动开启）。</summary>
    public bool HashRecordEnabled => GetBool("hash_record_enable", false);
    /// <summary>是否同时保存 .json + Krokiet 同构 .bin 双格式（默认开）。</summary>
    public bool HashRecordDualFormat => GetBool("hash_record_dual_format", true);
    /// <summary>解压记录存放目录：设置留空 = 程序数据目录。</summary>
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
    /// <summary>[v3.7.2+] 查明确重复时在解压文件夹生成 重复.bat（可选，默认关；改用插件页点击跳转）。</summary>
    public bool DupJumpBatEnabled => GetBool("dup_jump_bat_enable", false);

    /// <summary>
    /// [v3.7.1+] 主界面「查重」开关：解压成功后在后台线程用最终解压文件的名字 + 哈希值
    /// 匹配解压记录（是否解压过），结果显示在队列「查重」列。
    /// 未显式保存过时默认关闭（与「保存」页的记录开关默认关保持一致）；用户点过按钮后写入
    /// queue_dup_check_enable 持久化，与其余常规设置一起存在 settings.json，更新软件不会丢失。
    /// [v3.7.3] 哈希记录总开关关闭时一律按关闭处理（主界面按钮与队列查重列随总开关隐藏）。
    /// </summary>
    public bool QueueDupCheckEnabled
    {
        get
        {
            if (!HashRecordEnabled) return false;
            if (Data.TryGetValue("queue_dup_check_enable", out var v) && v is bool b) return b;
            return false;
        }
    }

    // ---- [v4.0.4+] 设置 → 压缩图片（CaesiumCLT）：解压出的图片先压缩再落盘（默认关） ----
    /// <summary>解压后是否自动压缩图片（默认关；开启且找到 caesiumclt.exe 时生效）。</summary>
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

    /// <summary>[v3.4.1+] 过滤页列表数据（校验后的完整哈希 + 原文件名，按记录顺序）。</summary>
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

    /// <summary>[v3.4.1+] 按完整 SHA-256 删除过滤记录，返回删除条数；同步写回外部文件与 settings 镜像。</summary>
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

    /// <summary>[v3.4.1+] 清空全部过滤记录（外部文件保留说明头，写入空记录）。</summary>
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

    // ---- [v3.6.0+] 密码使用次数记录 ----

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

    /// <summary>[v3.6.0+] 当前记录的密码使用次数快照（密码 → 成功解压次数）。</summary>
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

    /// <summary>[v3.6.0+] 某密码已记录的成功使用次数（未记录返回 0）。</summary>
    public int GetPasswordUsageCount(string password)
    {
        if (string.IsNullOrEmpty(password)) return 0;
        lock (_usageLock)
        {
            var normalized = NormalizeUsage(Data.TryGetValue("password_usage", out var raw) ? raw : null);
            return normalized.TryGetValue(password, out var val) ? ParseUsageCount(val) : 0;
        }
    }

    /// <summary>[v3.6.0+] 密码成功解压后：记住上次密码，并在开启次数统计时把该密码使用次数 +1（一次保存）。</summary>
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
