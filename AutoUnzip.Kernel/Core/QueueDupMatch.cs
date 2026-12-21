using System.IO;

namespace AutoUnzip.Kernel;

/// <summary>[v3.7.1+] 主界面队列「查重」列匹配结果。</summary>
public sealed class QueueDupAnalysis
{
    public int Total { get; set; }
    /// <summary>同名同哈希：最终解压文件确实解压过（同名同内容）。</summary>
    public int SameNameSameHash { get; set; }
    /// <summary>异名同哈希：内容相同但文件名不同。</summary>
    public int SameHashOtherName { get; set; }
    /// <summary>同名异哈希：记录中有同名文件但内容不同（不算解压过该文件）。</summary>
    public int SameNameOtherHash { get; set; }
    /// <summary>未找到任何记录的纯新文件。</summary>
    public int NewFiles { get; set; }
    /// <summary>哈希相同的记录对（file=本次产物，other=已有记录或本次前面的产物），供说明列与 重复.bat 使用。</summary>
    public List<(string File, string Other)> Hints { get; set; } = new();
    public string ColumnText { get; set; } = "";
    public string ToolTip { get; set; } = "";
}

/// <summary>
/// [v3.7.1+] 队列查重匹配：用「最终解压的文件」的名字 + 哈希值去匹配本软件解压记录
/// （同批已算出的产物也参与），判断每个文件是否解压过。
/// </summary>
public static class QueueDupMatcher
{
    public static QueueDupAnalysis Analyze(IReadOnlyList<HashRecord> current, IReadOnlyList<HashRecord> existing)
    {
        var result = new QueueDupAnalysis { Total = current.Count };
        if (current.Count == 0)
        {
            result.ColumnText = "未查重（无产物）";
            return result;
        }

        var tipLines = new List<string>();
        var hintSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < current.Count; i++)
        {
            var rec = current[i];
            var recPath = rec.Path ?? "";
            var recName = SafeName(recPath);
            var matches = new List<HashRecord>();

            // 已有记录：严格双表 AND（Blake3 与 SHA256 均相同才算确认重复）。
            // [v3.7.4] 不再排除同一路径：快照在本次写入之前取得，同路径同哈希说明该位置以前就解压过
            //（同包重复解压到同一目录也应命中「已解压过」，原实现会误判为新文件）。
            foreach (var r in existing)
            {
                if (HashSame(rec, r)) matches.Add(r);
            }
            // 本次同批前面刚算出的产物也参与匹配
            for (int j = 0; j < i; j++)
            {
                var prev = current[j];
                if (SamePath(prev.Path ?? "", recPath)) continue;
                if (HashSame(rec, prev)) matches.Add(prev);
            }

            var exact = new List<HashRecord>();
            var otherName = new List<HashRecord>();
            foreach (var m in matches)
            {
                if (NameSame(recName, SafeName(m.Path))) exact.Add(m);
                else otherName.Add(m);
            }

            foreach (var m in matches)
            {
                var otherPath = m.Path ?? "";
                var key = recPath + "|" + otherPath;
                if (hintSeen.Add(key)) result.Hints.Add((recPath, otherPath));
            }

            if (exact.Count > 0)
            {
                result.SameNameSameHash++;
                tipLines.Add($"{recName}：已解压过（同名同哈希）→ {exact[0].Path}");
                continue;
            }
            if (otherName.Count > 0)
            {
                result.SameHashOtherName++;
                tipLines.Add($"{recName}：有重复（同哈希异名）→ {otherName[0].Path}");
                continue;
            }

            // 没有哈希相同：再看有没有同名记录（同名字不同内容，不算解压过该文件）
            string? sameNamePath = null;
            foreach (var r in existing)
            {
                if (SamePath(r.Path ?? "", recPath)) continue;
                if (NameSame(recName, SafeName(r.Path ?? ""))) { sameNamePath = r.Path ?? ""; break; }
            }
            if (sameNamePath != null)
            {
                result.SameNameOtherHash++;
                tipLines.Add($"{recName}：未解压过（同名异哈希；记录：{sameNamePath}）");
            }
            else
            {
                result.NewFiles++;
                tipLines.Add($"{recName}：未解压过（新文件）");
            }
        }

        result.ColumnText = BuildColumnText(result);
        result.ToolTip = BuildToolTip(result, tipLines);
        return result;
    }

    private static string BuildColumnText(QueueDupAnalysis a)
    {
        var total = a.Total;
        if (total <= 0) return "未查重（无产物）";

        if (a.SameNameSameHash == total)
            return $"已解压过（同名同哈希 {total}/{total}）";

        if (a.SameNameSameHash > 0)
        {
            var s = $"部分已解压过（同名同哈希 {a.SameNameSameHash}/{total}";
            if (a.SameHashOtherName > 0) s += $"，异名同哈希 {a.SameHashOtherName}";
            if (a.SameNameOtherHash > 0) s += $"，同名异哈希 {a.SameNameOtherHash}";
            if (a.NewFiles > 0) s += $"，新文件 {a.NewFiles}";
            return s + "）";
        }

        if (a.SameHashOtherName > 0)
        {
            var s = $"有重复（同哈希异名 {a.SameHashOtherName}/{total}";
            if (a.SameNameOtherHash > 0) s += $"，同名异哈希 {a.SameNameOtherHash}";
            if (a.NewFiles > 0) s += $"，新文件 {a.NewFiles}";
            return s + "）";
        }

        if (a.SameNameOtherHash > 0)
        {
            var s = $"未解压过（同名异哈希 {a.SameNameOtherHash}/{total}";
            if (a.NewFiles > 0) s += $"，新文件 {a.NewFiles}";
            return s + "）";
        }

        return $"未解压过（新文件 {total} 个）";
    }

    private static string BuildToolTip(QueueDupAnalysis a, List<string> lines)
    {
        var text = "查重（用最终解压文件的名字 + 哈希值匹配解压记录）\n" + a.ColumnText;
        if (lines.Count == 0) return text;
        var show = lines.Take(20).ToList();
        text += "\n" + string.Join("\n", show);
        if (lines.Count > show.Count) text += $"\n… 共 {lines.Count} 个文件";
        return text;
    }

    private static string SafeName(string path)
    {
        try { return Path.GetFileName(path ?? ""); } catch (Exception) { return path ?? ""; }
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a ?? ""), Path.GetFullPath(b ?? ""), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool NameSame(string a, string b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

    /// <summary>[v3.7.2+] 严格双表 AND：Blake3 与 SHA256 都必须非空且同时相等，才算确认重复。</summary>
    private static bool HashSame(HashRecord a, HashRecord b)
    {
        var ab = (a.Blake3 ?? "").Trim();
        var bb = (b.Blake3 ?? "").Trim();
        var as2 = (a.Sha256 ?? "").Trim();
        var bs = (b.Sha256 ?? "").Trim();
        if (ab.Length == 0 || as2.Length == 0 || bb.Length == 0 || bs.Length == 0) return false;
        return string.Equals(ab, bb, StringComparison.OrdinalIgnoreCase)
            && string.Equals(as2, bs, StringComparison.OrdinalIgnoreCase);
    }
}
