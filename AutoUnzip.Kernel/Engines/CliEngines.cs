using System.Diagnostics;

namespace AutoUnzip.Kernel;

/// <summary>解压引擎公共接口（对应 CliEngine / PythonEngine 的统一抽象）。</summary>
public interface IExtractEngine
{
    string Name { get; }
    /// <summary>[新想法1] 构造同配置的独立引擎实例（并行试解必须每线程独占，CliEngine._proc 不可共享）。</summary>
    IExtractEngine Clone();
    /// <summary>中断当前解压。</summary>
    void Cancel();
    /// <summary>解压。返回 (成功, 是否带警告, 消息)。</summary>
    (bool ok, bool warning, string message) Extract(string archive, string outDir, string password);
}

/// <summary>[v3.7.7+] 可选能力：短超时读取压缩包目录，估算解压后总大小（供磁盘空间预检）。</summary>
public interface IUncompressedSizeProbe
{
    (bool ok, long bytes, string note) TryGetUncompressedSize(string archive, int timeoutMs);
}

/// <summary>命令行解压引擎公共部分（进程管理 / 取消 / 隐藏窗口）。</summary>
public abstract class CliEngine : IExtractEngine, IUncompressedSizeProbe
{
    // [v3.7.6+] 单进程保守上限：解压工具卡死时不能让主队列永久停摆（仍可随时点「终止」提前中断）
    private const int ProcessTimeoutMs = 60 * 60 * 1000;
    // [暂停修复] 中断标记：与正常失败/密码错误严格区分，供 Processor 安全退出并让 AppController 退回队列
    public const string CancelledMarker = "\u0001AUTOUNZIP_CANCELLED\u0001";
    public static bool IsCancelled(string? message) =>
        message != null && message.Contains(CancelledMarker, StringComparison.Ordinal);

    public abstract string Name { get; }
    /// <summary>[新想法1] 由子类按同一 Exe / 配置构造新实例，绝不复用 _proc 与取消代次。</summary>
    public abstract IExtractEngine Clone();
    public string Exe { get; }
    private readonly object _lock = new();
    private Process? _proc;
    // [暂停修复] 取消代次：即使 Cancel 发生在 proc.Start() 之前也不会丢失，
    // 避免「暂停瞬间杀掉旧进程后，新启动的进程无人取消而跑完」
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
        // Kill(true) 立即终止进程树；Run 的 WaitForExit 会随之返回并识别取消代次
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
                // 同时读 stdout 和 stderr，避免管道堵塞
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

    /// <summary>[v3.7.7+] 目录列表探测专用：短超时强杀，避免大包列表卡住队列（不复用 60 分钟解压超时）。</summary>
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

/// <summary>Bandizip 引擎（bz.exe）。</summary>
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
            // 空密码防加密头弹窗卡住；-p: 后输出表格含 Size 列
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

/// <summary>7-Zip 引擎（7z.exe）。</summary>
public class SevenZipEngine : CliEngine
{
    public override string Name => "7-Zip";

    public SevenZipEngine(string exe) : base(exe) { }

    public override IExtractEngine Clone() => new SevenZipEngine(Exe);

    public override (bool ok, long bytes, string note) TryGetUncompressedSize(string archive, int timeoutMs)
    {
        try
        {
            // -slt -ba 仅输出逐条目的 Size / Uncompressed（不含头信息里的伪条目）；空密码防加密头弹窗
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
