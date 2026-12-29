using System.IO;
using System.Text;
namespace AutoUnzip.Kernel;
public static class TextDedup
{
    public static string NormalizeLine(string line) =>
        line.Trim().TrimStart('\uFEFF').Replace('：', ':');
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
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines.Count > 0 ? string.Join(nl, lines) + nl : "";
    }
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
