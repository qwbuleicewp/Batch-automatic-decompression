using System.Diagnostics;
namespace AutoUnzip.Kernel;
public interface IExtractEngine
{
    string Name { get; }
    IExtractEngine Clone();
    void Cancel();
    (bool ok, bool warning, string message) Extract(string archive, string outDir, string password);
}
public interface IUncompressedSizeProbe
{
    (bool ok, long bytes, string note) TryGetUncompressedSize(string archive, int timeoutMs);
}
public abstract class CliEngine : IExtractEngine, IUncompressedSizeProbe
{
    private const int ProcessTimeoutMs = 60 * 60 * 1000;
    public const string CancelledMarker = "\u0001AUTOUNZIP_CANCELLED\u0001";
    public static bool IsCancelled(string? message) =>
        message != null && message.Contains(CancelledMarker, StringComparison.Ordinal);
    public abstract string Name { get; }
    public abstract IExtractEngine Clone();
    public string Exe { get; }
    private readonly object _lock = new();
    private Process? _proc;
    private long _cancelEpoch;
    protected CliEngine(string exe)
    {
        Exe = exe;
    }
    public void Cancel()
    {
        Process? proc;
        lock (_lock)
        {
            _cancelEpoch++;
            proc = _proc;
        }
        if (proc != null)
        {
            try { proc.Kill(true); } catch (Exception) { }
        }
    }
    protected (int rc, string output, bool cancelled) Run(IEnumerable<string> args)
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
        long epoch;
        lock (_lock) epoch = _cancelEpoch;
        var proc = new Process { StartInfo = psi };
        var outTask = Task.FromResult("");
        Task<string>? errTask = null;
        bool started = false;
        bool cancelled = false;
        int rc = -1;
        string output = "";
        try
        {
            proc.Start();
            started = true;
            lock (_lock)
            {
                cancelled = _cancelEpoch != epoch;
                if (!cancelled) _proc = proc;
            }
            if (!cancelled)
            {
                try { proc.StandardInput.Close(); } catch (Exception) { }
                outTask = proc.StandardOutput.ReadToEndAsync();
                errTask = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(ProcessTimeoutMs))
                {
                    try { proc.Kill(true); } catch (Exception) { }
                    try { proc.WaitForExit(5000); } catch (Exception) { }
                    try { Task.WaitAll(new[] { outTask, errTask }, 3000); } catch (Exception) { }
                    lock (_lock) cancelled = _cancelEpoch != epoch;
                    return cancelled
                        ? (-1, CancelledMarker, true)
                        : (-1, $"解压进程超时（>{ProcessTimeoutMs / 60000} 分钟），已强制结束", false);
                }
                output = outTask.Result + "\n" + errTask.Result;
                rc = proc.ExitCode;
            }
            lock (_lock) cancelled = _cancelEpoch != epoch;
        }
        catch (Exception)
        {
            lock (_lock) cancelled = _cancelEpoch != epoch;
            if (!cancelled) throw;
        }
        finally
        {
            lock (_lock) { if (ReferenceEquals(_proc, proc)) _proc = null; }
            try { proc.Dispose(); } catch (Exception) { }
        }
        if (cancelled)
        {
            if (started)
            {
                try { if (!proc.HasExited) proc.Kill(true); } catch (Exception) { }
            }
            if (errTask != null)
            {
                try { Task.WaitAll(new[] { outTask, errTask }, 1000); } catch (Exception) { }
            }
            return (-1, CancelledMarker, true);
        }
        return (rc, output, false);
    }
    protected (int rc, string output) RunList(IEnumerable<string> args, int timeoutMs)
    {
        if (timeoutMs <= 0) timeoutMs = SpacePrecheck.DefaultTimeoutMs;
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
        long epoch;
        lock (_lock) epoch = _cancelEpoch;
        var proc = new Process { StartInfo = psi };
        string output = "";
        int exitCode = -1;
        bool cancelled = false;
        bool started = false;
        try
        {
            proc.Start();
            started = true;
            lock (_lock)
            {
                cancelled = _cancelEpoch != epoch;
                if (!cancelled) _proc = proc;
            }
            if (cancelled)
            {
                try { proc.Kill(true); } catch (Exception) { }
                return (-1, CancelledMarker);
            }
            proc.StandardInput.Close();
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(true); } catch (Exception) { }
                try { proc.WaitForExit(2000); } catch (Exception) { }
                try { Task.WaitAll(new[] { outTask, errTask }, 1000); } catch (Exception) { }
                lock (_lock) cancelled = _cancelEpoch != epoch;
                return cancelled
                    ? (-1, CancelledMarker)
                    : (-1, $"列表探测超时（>{timeoutMs / 1000.0:0.#} 秒），已强制结束");
            }
            output = outTask.Result + "\n" + errTask.Result;
            exitCode = proc.ExitCode; // 必须在 finally 的 Dispose 之前读取
            lock (_lock) cancelled = _cancelEpoch != epoch;
        }
        catch (Exception)
        {
            lock (_lock) cancelled = _cancelEpoch != epoch;
            if (!cancelled) throw;
        }
        finally
        {
            lock (_lock) { if (ReferenceEquals(_proc, proc)) _proc = null; }
            try { proc.Dispose(); } catch (Exception) { }
        }
        if (cancelled)
        {
            if (started)
            {
                try { if (!proc.HasExited) proc.Kill(true); } catch (Exception) { }
            }
            return (-1, CancelledMarker);
        }
        return (exitCode, output);
    }
    public virtual (bool ok, long bytes, string note) TryGetUncompressedSize(string archive, int timeoutMs)
        => (false, 0, $"{Name} 不支持目录列表探测");
    public abstract (bool ok, bool warning, string message) Extract(string archive, string outDir, string password);
    protected static string Tail(string? text, int limit = 600)
    {
        text = (text ?? "").Trim();
        if (text.Length <= limit) return text;
        return "…" + text[^limit..];
    }
}
public class BandizipEngine : CliEngine
{
    public override string Name => "Bandizip";
    private static readonly HashSet<int> PasswordCodes = new() { 2, 14 };
    public BandizipEngine(string exe) : base(exe) { }
    public override IExtractEngine Clone() => new BandizipEngine(Exe);
    public override (bool ok, long bytes, string note) TryGetUncompressedSize(string archive, int timeoutMs)
    {
        try
        {
            var (rc, output) = RunList(new[] { "l", "-p:", archive }, timeoutMs);
            if (IsCancelled(output)) return (false, 0, CancelledMarker);
            if (rc < 0 && output.Contains("超时", StringComparison.Ordinal))
                return (false, 0, output);
            return SpacePrecheck.ParseBandizipList(output);
        }
        catch (Exception ex) { return (false, 0, "Bandizip 列表探测异常：" + ex.Message); }
    }
    public override (bool ok, bool warning, string message) Extract(string archive, string outDir, string password)
    {
        if (password.Contains('"'))
            return (false, false, "密码包含英文双引号，Bandizip 无法接收，已跳过该密码");
        var args = new List<string>
        {
            "x", $"-p:{password}", "-y", "-aoa", $"-o:{outDir}", archive,
        };
        var (rc, output, cancelled) = Run(args);
        if (cancelled) return (false, false, CancelledMarker);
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
public class SevenZipEngine : CliEngine
{
    public override string Name => "7-Zip";
    public SevenZipEngine(string exe) : base(exe) { }
    public override IExtractEngine Clone() => new SevenZipEngine(Exe);
    public override (bool ok, long bytes, string note) TryGetUncompressedSize(string archive, int timeoutMs)
    {
        try
        {
            var (rc, output) = RunList(new[] { "l", "-slt", "-ba", "-p", "-sccUTF-8", archive }, timeoutMs);
            if (IsCancelled(output)) return (false, 0, CancelledMarker);
            if (rc < 0 && output.Contains("超时", StringComparison.Ordinal))
                return (false, 0, output);
            return SpacePrecheck.ParseSevenZipSlt(output);
        }
        catch (Exception ex) { return (false, 0, "7z 列表探测异常：" + ex.Message); }
    }
    public override (bool ok, bool warning, string message) Extract(string archive, string outDir, string password)
    {
        var args = new List<string> { "x", archive, "-o" + outDir, "-y", "-aoa", "-bd", "-sccUTF-8" };
        if (password.Length > 0) args.Add("-p" + password);
        var (rc, output, cancelled) = Run(args);
        if (cancelled) return (false, false, CancelledMarker);
        var message = Tail(output);
        if (rc == 0) return (true, false, message);
        if (rc == 1) return (true, true, message);
        return (false, false, message.Length > 0 ? message : $"7-Zip 退出码 {rc}");
    }
}
