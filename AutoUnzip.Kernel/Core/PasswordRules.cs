using System.IO;
using System.Text;
using System.Text.RegularExpressions;
namespace AutoUnzip.Kernel;
public static class PasswordRules
{
    public static List<string> LoadPasswordFile(string path)
    {
        if (!File.Exists(path)) return new List<string>();
        byte[] raw;
        try { raw = File.ReadAllBytes(path); }
        catch (Exception) { return new List<string>(); }
        var text = DecodeText(raw);
        var passwords = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var item = line.Trim().TrimStart('\uFEFF');
            if (item.Length == 0 || item.StartsWith('#')) continue;
            if (seen.Add(item)) passwords.Add(item);
        }
        return passwords;
    }
    public static string DecodeText(byte[] raw)
    {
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
                if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
                return text;
            }
            catch (DecoderFallbackException) { continue; }
        }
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
    public static List<(string cond, string password)> LoadPriorityRules(string path)
    {
        if (!File.Exists(path)) return new List<(string, string)>();
        byte[] raw;
        try { raw = File.ReadAllBytes(path); }
        catch (Exception) { return new List<(string, string)>(); }
        var text = DecodeText(raw);
        var rules = new List<(string, string)>();
        var seen = new HashSet<(string, string)>();
        void AddRule(string cond, string password)
        {
            if (seen.Add((cond, password))) rules.Add((cond, password));
        }
        foreach (var line in text.Split('\n'))
        {
            var item = line.Trim().TrimStart('\uFEFF').Replace('：', ':');
            if (item.Length == 0 || item.StartsWith('#')) continue;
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
    private static readonly HashSet<string> DisguiseImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".jfif",
    };
    private static bool IsVolumePart(string ext) =>
        ext.Length == 3 && ext.All(c => c is >= '0' and <= '9');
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
            var want = lowValue.StartsWith('.') ? lowValue[1..] : lowValue;
            var exts = CandidateExtensions(name);
            foreach (var ext in exts)
                if (ext == want) return true;
            if (IsVolumePart(want) && exts.Any(IsVolumePart)) return true;
            return false;
        }
        if (op is "name" or "文件名" or "文件名通配")
        {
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
            foreach (Match m in Regex.Matches(text, @"[（(]([^（）()]{1,64})[）)]"))
                AddValue(m.Groups[1].Value);
            foreach (Match m in Regex.Matches(text, @"[（(]([^（）()]{1,64})"))
            {
                var val = m.Groups[1].Value.Split('.')[0];
                AddValue(val);
            }
            var headClose = Regex.Match(text, @"^([^（）()]{1,64})[）)]");
            if (headClose.Success)
                AddValue(headClose.Groups[1].Value.Split('.')[0]);
        }
        FromText(name);
        if (parentName.Length > 0) FromText(parentName);
        found.Reverse();
        return found;
    }
    public static List<string> BuildCandidates(IEnumerable<string> passwords, IEnumerable<string> known,
        IEnumerable<string>? priority = null, bool lastSuccessFirst = false,
        IReadOnlyDictionary<string, int>? usageCounts = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        foreach (var item in priority ?? Array.Empty<string>())
            AddIfNew(item, seen, ordered);
        if (!seen.Contains("")) { seen.Add(""); ordered.Add(""); }
        var group = passwords.ToList();
        var last = known.FirstOrDefault(k => !string.IsNullOrEmpty(k)) ?? "";
        if (usageCounts != null)
        {
            if (last.Length > 0) AddIfNew(last, seen, ordered);
            var sorted = group
                .Select((pwd, index) => (pwd, index, count: usageCounts.TryGetValue(pwd, out var c) ? c : 0))
                .OrderByDescending(x => x.count)
                .ThenBy(x => x.index);
            foreach (var (pwd, _, _) in sorted)
                AddIfNew(pwd, seen, ordered);
            return ordered;
        }
        var start = lastSuccessFirst && last.Length > 0 ? group.IndexOf(last) : -1;
        if (start >= 0)
        {
            for (var k = 0; k < group.Count; k++)
                AddIfNew(group[(start + k) % group.Count], seen, ordered);
        }
        else
        {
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
