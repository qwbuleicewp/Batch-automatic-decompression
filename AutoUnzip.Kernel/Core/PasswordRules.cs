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
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            var want = lowValue.StartsWith('.') ? lowValue : "." + lowValue;
            return ext == want;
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

    /// <summary>从文件名及父文件夹名里提取密码：() / （）里的内容。</summary>
    public static List<string> ExtractNamePasswords(string path)
    {
        var found = new List<string>();
        var name = System.IO.Path.GetFileName(path);
        var parentName = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) ?? "";

        void FromText(string text)
        {
            foreach (Match m in Regex.Matches(text, @"[（(]([^（）()]{1,64})[）)]"))
            {
                var val = m.Groups[1].Value.Trim();
                if (val.Length > 0 && !found.Contains(val)) found.Add(val);
            }
            foreach (Match m in Regex.Matches(text, @"[（(]([^（）()]{1,64})"))
            {
                var val = m.Groups[1].Value.Split('.')[0].Trim();
                if (val.Length > 0 && !found.Contains(val)) found.Add(val);
            }
        }

        FromText(name);
        if (parentName.Length > 0) FromText(parentName);
        found.Reverse();
        return found;
    }

    /// <summary>候选密码顺序：空密码 > 优先规则 > 上次成功 > 已记住的成功密码 > 密码组。</summary>
    public static List<string> BuildCandidates(IEnumerable<string> passwords, IEnumerable<string> known,
        IEnumerable<string>? priority = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { "" };
        var ordered = new List<string> { "" };
        foreach (var item in priority ?? Array.Empty<string>())
            AddIfNew(item, seen, ordered);
        foreach (var item in known)
            AddIfNew(item, seen, ordered);
        foreach (var item in passwords)
            AddIfNew(item, seen, ordered);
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
