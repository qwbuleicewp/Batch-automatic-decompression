using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoUnzip.Kernel;

/// <summary>密码与优先规则（对应 load_password_file / load_priority_rules / build_candidates 等）。</summary>
public static class PasswordRules
{
    /// <summary>读取密码 txt（一行一个；空行与 # 开头的行忽略），自动兼容 UTF-8/GBK/UTF-16。</summary>
    public static List<string> LoadPasswordFile(string path)
    {
        if (!File.Exists(path)) return new List<string>();
        byte[] raw;
        try { raw = File.ReadAllBytes(path); }
        catch (Exception) { return new List<string>(); }

        var text = DecodeText(raw);
        var passwords = new List<string>();
        // [v3.0.7+] 读取时按行去重（兜底；文件本身在启动/保存时也会被 TextDedup 清理）
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var item = line.Trim().TrimStart('\uFEFF');
            if (item.Length == 0 || item.StartsWith('#')) continue;
            if (seen.Add(item)) passwords.Add(item);
        }
        return passwords;
    }

    /// <summary>自动识别编码解码（utf-8-sig / gb18030 / utf-16）。</summary>
    /// [v3.0.0+] 修复：旧实现两个错误——
    ///   ① new UTF8Encoding(true) 的 throwOnInvalidBytes 为 false，GBK 字节不会抛异常，
    ///      导致永远走第一个分支返回乱码，后面 GB18030/UTF-16 回退是死代码；
    ///   ② Encoding.GetEncoding("gb18030") 在未注册 CodePagesEncodingProvider 的环境
    ///      （.NET 8 默认即如此）构造数组时就抛 ArgumentException，直接打断整个解码。
    /// 新实现：用严格 UTF-8 探测（失败抛 DecoderFallbackException），逐个编码尝试，
    /// 每个编码都在 try 内惰性构造并吞掉"不支持该编码"的异常；注册提供程序放在 App 启动处。
    public static string DecodeText(byte[] raw)
    {
        // 依次尝试：严格 UTF-8（去 BOM）→ GB18030 → UTF-16LE → UTF-16BE
        var candidates = new List<Func<Encoding>>
        {
            () => new UTF8Encoding(false, true),   // 严格：非法字节抛异常
            () => Encoding.GetEncoding("gb18030"),
            () => new UnicodeEncoding(false, true, true),
            () => new UnicodeEncoding(true, true, true),
        };
        foreach (var make in candidates)
        {
            Encoding enc;
            try { enc = make(); }
            catch (Exception) { continue; }   // 该编码在本环境不可用
            try
            {
                var text = enc.GetString(raw);
                // UTF-8 BOM (EF BB BF) 去掉
                if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
                return text;
            }
            catch (DecoderFallbackException) { continue; }
        }
        // 所有严格解码都失败：用替换字符兜底，绝不抛异常打断流程
        return new UTF8Encoding(false, false).GetString(raw).TrimStart('\uFEFF');
    }

    private static readonly Dictionary<string, string> RulePartOps = new()
    {
        ["文件名结尾"] = "endswith", ["文件名末尾"] = "endswith", ["结尾"] = "endswith",
        ["文件名开头"] = "startswith", ["开头"] = "startswith",
        ["文件名包含"] = "contains", ["包含"] = "contains",
        ["后缀名"] = "ext", ["后缀"] = "ext", ["扩展名"] = "ext",
        ["文件"] = "name", ["文件名"] = "name", ["文件名通配"] = "name", ["全名"] = "name",
        ["全部"] = "*", ["任意"] = "*", ["所有"] = "*", ["所有文件"] = "*", ["*"] = "*",
    };

    /// <summary>读取优先规则 txt，返回 [(条件表达式, 密码)] 列表。</summary>
    public static List<(string cond, string password)> LoadPriorityRules(string path)
    {
        if (!File.Exists(path)) return new List<(string, string)>();
        byte[] raw;
        try { raw = File.ReadAllBytes(path); }
        catch (Exception) { return new List<(string, string)>(); }

        var text = DecodeText(raw);
        var rules = new List<(string, string)>();
        // [v3.0.7+] 解析出的规则按 (条件, 密码) 去重，保序保留首次
        var seen = new HashSet<(string, string)>();
        void AddRule(string cond, string password)
        {
            if (seen.Add((cond, password))) rules.Add((cond, password));
        }
        foreach (var line in text.Split('\n'))
        {
            var item = line.Trim().TrimStart('\uFEFF').Replace('：', ':');
            if (item.Length == 0 || item.StartsWith('#')) continue;

            // 新格式：部位:形式:密码（maxsplit=2）
            var idx1 = item.IndexOf(':');
            if (idx1 >= 0)
            {
                var idx2 = item.IndexOf(':', idx1 + 1);
                if (idx2 >= 0)
                {
                    var part = item[..idx1].Trim();
                    var form = item[(idx1 + 1)..idx2].Trim();
                    var password = item[(idx2 + 1)..].Trim();
                    if (RulePartOps.TryGetValue(part, out var op) && form.Length > 0 && password.Length > 0)
                    {
                        if (op == "ext") form = form.TrimStart('*').TrimStart('.');
                        var cond = op == "*" ? "*" : $"{op}:{form}";
                        AddRule(cond, password);
                        continue;
                    }
                }
            }

            // 兼容旧格式：条件::密码
            if (item.Contains("::"))
            {
                var i = item.IndexOf("::", StringComparison.Ordinal);
                var cond = item[..i].Trim();
                var password = item[(i + 2)..].Trim();
                if (cond.Length > 0 && password.Length > 0)
                    AddRule(cond, password);
            }
        }
        return rules;
    }

    // [v3.3.0+] 简单图片伪装后缀：xxx.7z.001.jpg 末尾的 .jpg 只是伪装头，
    // 剥掉一层后按真实末后缀（.001）匹配优先规则。只剥一层，且仅限图片类，避免误伤真实媒体文件。
    private static readonly HashSet<string> DisguiseImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".jfif",
    };

    // [v3.3.0+] 三位纯数字后缀视为分卷号（001/002/…），同组分卷共用一条优先规则
    private static bool IsVolumePart(string ext) =>
        ext.Length == 3 && ext.All(c => c is >= '0' and <= '9');

    /// <summary>[v3.3.0+] 返回可用于「后缀」规则匹配的后缀集合（不含点，小写，保序去重）：
    /// 末后缀优先，若为图片伪装则再补剥掉一层后的真实后缀。</summary>
    private static List<string> CandidateExtensions(string fileName)
    {
        var result = new List<string>();
        void Add(string ext)
        {
            ext = ext.TrimStart('.').ToLowerInvariant();
            if (ext.Length > 0 && !result.Contains(ext)) result.Add(ext);
        }
        var last = System.IO.Path.GetExtension(fileName);
        Add(last);
        if (DisguiseImageExts.Contains(last))
        {
            var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
            Add(System.IO.Path.GetExtension(stem));
        }
        return result;
    }

    private static bool MatchOneRule(string cond, string path)
    {
        var bare = cond.Trim().Trim('\'', '"').ToLowerInvariant();
        if (bare is "*" or "all" or "全部" or "任意") return true;
        if (!cond.Contains(':')) return false;
        var idx = cond.IndexOf(':');
        var op = cond[..idx].Trim().ToLowerInvariant();
        var value = cond[(idx + 1)..].Trim().Trim('\'', '"');
        if (value.Length == 0) return false;

        var name = System.IO.Path.GetFileName(path);
        var lowName = name.ToLowerInvariant();
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        var lowStem = stem.ToLowerInvariant();
        var lowValue = value.ToLowerInvariant();

        if (op is "endswith" or "suffix" or "结尾")
            return lowName.EndsWith(lowValue) || lowStem.EndsWith(lowValue);
        if (op is "startswith" or "prefix" or "开头")
            return lowName.StartsWith(lowValue) || lowStem.StartsWith(lowValue);
        if (op is "contains" or "包含" or "has")
            return lowName.Contains(lowValue);
        if (op is "ext" or "extension" or "后缀" or "扩展名")
        {
            // [v3.3.0+] 复合后缀/简单伪装支持：规则「后缀:001」要命中 d.7z.001.jpg
            // （末尾 .jpg 是简单图片伪装，剥掉后末后缀是 .001）；「后缀:7z」只认末后缀，
            // 所以分卷 d.7z.001 不会命中（满足默认规则「.7z 后缀不包括分卷」）。
            // 仅剥一层图片伪装后缀，避免把 .mp4 等真实媒体后缀误当伪装。
            var want = lowValue.StartsWith('.') ? lowValue[1..] : lowValue;
            var exts = CandidateExtensions(name);
            foreach (var ext in exts)
                if (ext == want) return true;
            // [v3.3.0+] 分卷号通配：规则写「后缀:001」时，同一分卷组的 .001/.002/… 都命中同一密码
            // （验收例 d.7z.001.jpg 与 d.7z.002 都用 369）。仅三位纯数字后缀参与，不影响 .7z 规则。
            if (IsVolumePart(want) && exts.Any(IsVolumePart)) return true;
            return false;
        }
        if (op is "name" or "文件名" or "文件名通配")
        {
            // 支持 * 与 ? 通配
            var pattern = "^" + Regex.Escape(lowValue).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return Regex.IsMatch(lowName, pattern, RegexOptions.IgnoreCase);
        }
        if (op is "*" or "all" or "全部" or "任意") return true;
        return false;
    }

    public static List<string> MatchPriorityPasswords(IEnumerable<(string cond, string password)> rules, string path)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (cond, password) in rules)
        {
            if (seen.Contains(password)) continue;
            if (MatchOneRule(cond, path))
            {
                seen.Add(password);
                result.Add(password);
            }
        }
        return result;
    }

    /// <summary>
    /// 默认规则：从文件名及父文件夹名里提取括号密码。
    /// [v3.6.0+] 覆盖共 6 种情形（括号紧邻名字开头/结尾）：
    ///   ① 结尾 ()  ② 结尾 （）  ③ 结尾 (）  ④ 结尾 （)  （中英文四种组合，开头/结尾均识别）
    ///   ⑤ 结尾只有前半括号，如 xxx(密码         ⑥ 开头只有后半括号，如 密码)xxx
    /// 另外保留原有通用提取（名字中间成对括号 / 未闭合前半括号），结果按原逻辑从后往前排列。
    /// </summary>
    public static List<string> ExtractNamePasswords(string path)
    {
        var found = new List<string>();
        var name = System.IO.Path.GetFileName(path);
        var parentName = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) ?? "";

        void AddValue(string raw)
        {
            var val = raw.Trim();
            if (val.Length > 0 && val.Length <= 64 && !found.Contains(val)) found.Add(val);
        }

        void FromText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            // 成对括号：中文 (（) 英文 () 及两种混用共 4 种组合，名字任意位置（含开头/结尾）
            foreach (Match m in Regex.Matches(text, @"[（(]([^（）()]{1,64})[）)]"))
                AddValue(m.Groups[1].Value);
            // 只有前半括号：xxx(密码 / xxx（密码，到扩展名点号或结尾为止
            foreach (Match m in Regex.Matches(text, @"[（(]([^（）()]{1,64})"))
            {
                var val = m.Groups[1].Value.Split('.')[0];
                AddValue(val);
            }
            // [v3.6.0+] 第 6 种：开头只有后半括号，如 密码)xxx / 密码）xxx
            var headClose = Regex.Match(text, @"^([^（）()]{1,64})[）)]");
            if (headClose.Success)
                AddValue(headClose.Groups[1].Value.Split('.')[0]);
        }

        FromText(name);
        if (parentName.Length > 0) FromText(parentName);
        found.Reverse();
        return found;
    }

    /// <summary>
    /// 候选密码顺序：
    /// [v3.6.0+] 开启使用次数优化（usageCounts != null）时：
    ///   优先规则命中 → 无密码 → 上次密码 → 其余密码按成功使用次数从多到少（次数相同按密码本原顺序）。
    ///   规则命中密码、上次密码、空密码不参与后面的次数排序（去重）。
    /// 未开启优化时保持旧逻辑：
    ///   优先规则命中 → 无密码 →（勾选上次优先时以上次成功密码为起点循环）→ 密码组 1~20。
    /// </summary>
    /// <param name="passwords">密码组（passwords.txt，按文件顺序）。</param>
    /// <param name="known">已记住的成功密码（最近在前）；第一项即「上一次成功的密码」。</param>
    /// <param name="priority">规则命中密码（优先规则 + 默认括号规则，已按顺序），排在最前。</param>
    /// <param name="lastSuccessFirst">未开启次数优化时：勾选「优先尝试上一次解压的密码」。</param>
    /// <param name="usageCounts">[v3.6.0+] 开启次数优化时传入 密码→成功使用次数；为 null 表示未开启。</param>
    public static List<string> BuildCandidates(IEnumerable<string> passwords, IEnumerable<string> known,
        IEnumerable<string>? priority = null, bool lastSuccessFirst = false,
        IReadOnlyDictionary<string, int>? usageCounts = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        // 1) 规则命中（优先规则按文件顺序，其后默认括号规则）
        foreach (var item in priority ?? Array.Empty<string>())
            AddIfNew(item, seen, ordered);
        // 2) 无密码（空串）显式排在第二位；用单独插入而非 AddIfNew（后者会跳过空串）
        if (!seen.Contains("")) { seen.Add(""); ordered.Add(""); }
        var group = passwords.ToList();
        var last = known.FirstOrDefault(k => !string.IsNullOrEmpty(k)) ?? "";

        if (usageCounts != null)
        {
            // 3) 上次密码固定排在无密码之后（已在规则里则不重复）
            if (last.Length > 0) AddIfNew(last, seen, ordered);
            // 4) 其余密码按记录的成功使用次数降序；次数相同保持密码本原顺序（OrderByDescending 为稳定排序）
            var sorted = group
                .Select((pwd, index) => (pwd, index, count: usageCounts.TryGetValue(pwd, out var c) ? c : 0))
                .OrderByDescending(x => x.count)
                .ThenBy(x => x.index);
            foreach (var (pwd, _, _) in sorted)
                AddIfNew(pwd, seen, ordered);
            return ordered;
        }

        // 旧逻辑：默认 1~20 原序；勾选时以上次成功密码为起点，往后循环（末尾绕回头）
        var start = lastSuccessFirst && last.Length > 0 ? group.IndexOf(last) : -1;
        if (start >= 0)
        {
            for (var k = 0; k < group.Count; k++)
                AddIfNew(group[(start + k) % group.Count], seen, ordered);
        }
        else
        {
            // 未勾选，或上次成功密码不在密码组里：原序；若勾选且不在组内则把上次成功密码补到最前
            if (lastSuccessFirst && last.Length > 0) AddIfNew(last, seen, ordered);
            foreach (var item in group)
                AddIfNew(item, seen, ordered);
        }
        return ordered;
    }

    private static void AddIfNew(string item, HashSet<string> seen, List<string> ordered)
    {
        if (string.IsNullOrEmpty(item) || seen.Contains(item)) return;
        seen.Add(item);
        ordered.Add(item);
    }

    public static string DisplayPassword(string password) => string.IsNullOrEmpty(password) ? "空密码" : password;
}
