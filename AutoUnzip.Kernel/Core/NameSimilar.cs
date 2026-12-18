namespace AutoUnzip.Kernel;

/// <summary>名字相似度（长名字规则，对应 names_are_similar / pick_longer_name）。</summary>
public static class NameSimilar
{
    public const double Threshold = 0.50;

    private static string Norm(string text) => (text ?? "").Trim().ToLowerInvariant();

    public static bool AreSimilar(string a, string b, double threshold = Threshold)
    {
        var left = Norm(a);
        var right = Norm(b);
        if (left.Length == 0 || right.Length == 0) return false;
        if (left == right) return true;
        if (left.Contains(right) || right.Contains(left)) return true;
        try
        {
            return SequenceRatio(left, right) >= threshold;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>difflib.SequenceMatcher.ratio 的等价实现（最长公共子序列比例）。</summary>
    private static double SequenceRatio(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0) return 1.0;
        var matches = LongestCommonSubsequenceLength(a, b);
        return 2.0 * matches / (a.Length + b.Length);
    }

    private static int LongestCommonSubsequenceLength(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                curr[j] = a[i - 1] == b[j - 1] ? prev[j - 1] + 1 : Math.Max(prev[j], curr[j - 1]);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
    }

    public static string PickLongerName(string a, string b)
    {
        var aa = a ?? "";
        var bb = b ?? "";
        return aa.Length >= bb.Length ? aa : bb;
    }
}
