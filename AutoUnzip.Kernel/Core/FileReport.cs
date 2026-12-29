namespace AutoUnzip.Kernel;
public class FileReport
{
    public string Path { get; set; } = "";
    public string Status { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? OutputPath { get; set; }
    public string MatchedPassword { get; set; } = "";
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
