using System.Diagnostics;

namespace AutoUnzip.Kernel;

/// <summary>解压引擎公共接口（对应 CliEngine / PythonEngine 的统一抽象）。</summary>
public interface IExtractEngine
{
    string Name { get; }
    /// <summary>中断当前解压。</summary>
    void Cancel();
    /// <summary>解压。返回 (成功, 是否带警告, 消息)。</summary>
    (bool ok, bool warning, string message) Extract(string archive, string outDir, string password);
}

/// <summary>命令行解压引擎公共部分（进程管理 / 取消 / 隐藏窗口）。</summary>
public abstract class CliEngine : IExtractEngine
{
    public abstract string Name { get; }
    public string Exe { get; }
    private readonly object _lock = new();
    private Process? _proc;

    protected CliEngine(string exe)
    {
        Exe = exe;
    }

    public void Cancel()
    {
        Process? proc;
        lock (_lock) proc = _proc;
        if (proc != null && !proc.HasExited)
        {
            try { proc.Kill(true); } catch (Exception) { }
        }
    }

    protected (int rc, string output) Run(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        var proc = new Process { StartInfo = psi };
        lock (_lock) _proc = proc;
        string output;
        try
        {
            proc.Start();
            proc.StandardInput.Close();
            // 同时读 stdout 和 stderr，避免管道堵塞
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            proc.WaitForExit();
            output = outTask.Result + "\n" + errTask.Result;
        }
        finally
        {
            lock (_lock) _proc = null;
        }
        return (proc.ExitCode, output);
    }

    public abstract (bool ok, bool warning, string message) Extract(string archive, string outDir, string password);

    protected static string Tail(string? text, int limit = 600)
    {
        text = (text ?? "").Trim();
        if (text.Length <= limit) return text;
        return "…" + text[^limit..];
    }
}

/// <summary>Bandizip 引擎（bz.exe）。</summary>
public class BandizipEngine : CliEngine
{
    public override string Name => "Bandizip";
    private static readonly HashSet<int> PasswordCodes = new() { 2, 14 };

    public BandizipEngine(string exe) : base(exe) { }

    public override (bool ok, bool warning, string message) Extract(string archive, string outDir, string password)
    {
        if (password.Contains('"'))
            return (false, false, "密码包含英文双引号，Bandizip 无法接收，已跳过该密码");

        var args = new List<string>
        {
            "x", $"-p:{password}", "-y", "-aoa", $"-o:{outDir}", archive,
        };
        var (rc, output) = Run(args);
        var message = Tail(output);
        if (rc == 0) return (true, false, message);

        var low = message.ToLowerInvariant();
        if (PasswordCodes.Contains(rc) || low.Contains("invalid password") || low.Contains("password is needed"))
            return (false, false, message.Length > 0 ? message : $"Bandizip 退出码 {rc}");

        if (HasExtractedContent(outDir))
            return (true, true, message);
        return (false, false, message.Length > 0 ? message : $"Bandizip 退出码 {rc}");
    }

    private static bool HasExtractedContent(string directory)
    {
        try { return Directory.EnumerateFileSystemEntries(directory).Any(); }
        catch (Exception) { return false; }
    }
}

/// <summary>7-Zip 引擎（7z.exe）。</summary>
public class SevenZipEngine : CliEngine
{
    public override string Name => "7-Zip";

    public SevenZipEngine(string exe) : base(exe) { }

    public override (bool ok, bool warning, string message) Extract(string archive, string outDir, string password)
    {
        var args = new List<string> { "x", archive, "-o" + outDir, "-y", "-aoa", "-bd", "-sccUTF-8" };
        if (password.Length > 0) args.Add("-p" + password);
        var (rc, output) = Run(args);
        var message = Tail(output);
        if (rc == 0) return (true, false, message);
        if (rc == 1) return (true, true, message);
        return (false, false, message.Length > 0 ? message : $"7-Zip 退出码 {rc}");
    }
}
