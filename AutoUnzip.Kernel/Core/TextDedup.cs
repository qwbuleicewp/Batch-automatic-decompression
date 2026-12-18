using System.IO;
using System.Text;

namespace AutoUnzip.Kernel;

/// <summary>
/// [v3.0.7+] 密码组 / 优先规则文本自动去重（启动时与设置页保存时调用）。
/// 旧实现：没有通用去重；restoreab 规则靠 AppController.EnsureRestoreabRule 的
/// Split(':', 2) + parts.Length == 3 判断（恒为 false），每次启动都重复追加规则块。
/// 去重规则（保序，保留首次出现）：
///   1. 行归一化：去首尾空白与 BOM、全角冒号「：」→ 半角 ':'；
///   2. 连续空行合并为 1 个，文件末尾不留多余空行；
///   3. 注释行（# 开头）归一化后完全相同 → 只保留首次；
///   4. 数据行（密码行 / 规则行）归一化后完全相同 → 只保留首次，保留原文写法；
///   5. 重复块里的「专属注释 + 规则」会因 3、4 一起被清理；
///   6. 仅当确有变化才原子写回（UTF-8 无 BOM），保留原换行符风格。
/// </summary>
public static class TextDedup
{
    /// <summary>归一化一行，用作重复判定键（不做大小写折叠：密码大小写敏感）。</summary>
    public static string NormalizeLine(string line) =>
        line.Trim().TrimStart('\uFEFF').Replace('：', ':');

    /// <summary>对文本去重，返回清理后的文本；总是以换行结尾（空文本返回 ""）。</summary>
    public static string CleanText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<string>();
        bool prevBlank = true;   // 开头不额外留空行

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var key = NormalizeLine(line);
            if (key.Length == 0)
            {
                if (!prevBlank)
                {
                    lines.Add("");
                    prevBlank = true;
                }
                continue;
            }
            if (!seen.Add(key)) continue;
            lines.Add(line);
            prevBlank = false;
        }

        // 去掉末尾空行
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines.Count > 0 ? string.Join(nl, lines) + nl : "";
    }

    /// <summary>对磁盘文件原子去重；返回 true 表示文件内容被修改。</summary>
    public static bool CleanFile(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            var text = PasswordRules.DecodeText(File.ReadAllBytes(path));
            var cleaned = CleanText(text);
            if (cleaned == text) return false;
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".dedup.tmp";
            File.WriteAllText(tmp, cleaned, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
