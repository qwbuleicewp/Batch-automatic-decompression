namespace AutoUnzip.Kernel;

/// <summary>单个文件处理结果（对应 FileReport dataclass）。</summary>
public class FileReport
{
    public string Path { get; set; } = "";
    /// <summary>success / skipped / failed / cancelled</summary>
    public string Status { get; set; } = "";
    public string Detail { get; set; } = "";
    /// <summary>解压成功的最终落点。</summary>
    public string? OutputPath { get; set; }
    /// <summary>解压成功时命中的密码（空 = 无密码）。供队列「密码」列明文显示。</summary>
    public string MatchedPassword { get; set; } = "";

    /// <summary>[v3.4.0+] 队列「状态」列覆盖文案（如「分卷不完整」），空则取 StatusText。</summary>
    public string? StatusLabel { get; set; }

    public FileReport(string path, string status, string detail = "", string? outputPath = null, string matchedPassword = "")
    {
        Path = path;
        Status = status;
        Detail = detail;
        OutputPath = outputPath;
        MatchedPassword = matchedPassword;
    }

    public string StatusText => Status switch
    {
        "success" => "成功",
        "skipped" => "跳过",
        "failed" => "失败",
        "cancelled" => "已取消",
        _ => Status,
    };
}
