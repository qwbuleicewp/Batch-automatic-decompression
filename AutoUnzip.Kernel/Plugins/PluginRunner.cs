using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AutoUnzip.Kernel;

/// <summary>插件执行结果。</summary>
public class PluginResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public List<string> Files { get; set; } = new();
    public string Output { get; set; } = "";
    public bool Changed { get; set; }
    // [v3.4.5+] apate 插件响应字段：intermediate=还原结果仍是伪装层（继续下一轮）；archive=还原结果是压缩包
    public bool Intermediate { get; set; }
    public bool Archive { get; set; }
    public string Reason { get; set; } = "";
    public List<string> Log { get; set; } = new();
    // [v4.2.3] 插件明确回报「失败原因是密码错误/需要密码」（restoreab 插件：password_error=true）；
    // 只有这类失败才值得继续换下一个候选密码（结构/环境错误换密码也没用）。
    public bool PasswordError { get; set; }
    public string Workdir { get; set; } = "";
    public string SourceCopy { get; set; } = "";
}

/// <summary>插件调用器（对应 _run_plugin_on_copy 等）。兼容 .py 与 .exe 双模插件。</summary>
public class PluginRunner
{
    private readonly SettingsStore _settings;

    public PluginRunner(SettingsStore settings)
    {
        _settings = settings;
    }

    /// <summary>按插件显示名找入口文件。目录/zip 返回入口，裸 exe 返回自身。
    /// [v3.1.0+] 优先 manifest 的 entrypoint（双模 exe，整机免 Python，交接文档第 3 节
    /// 「entrypoint 是权威入口」），adapter.py 仅作无 exe 的老插件回退；旧实现优先
    /// adapter.py，导致自带 exe 的插件仍依赖本机 Python。</summary>
    public string? FindAdapter(PluginInfo info)
    {
        var path = info.Path;
        var entryName = info.EntryPoint;
        if (Directory.Exists(path))
        {
            return FindEntryFile(path, entryName) ?? FindEntryFile(path, "adapter.py");
        }
        if (System.IO.Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }
        if (File.Exists(path) && System.IO.Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }
        return null;
    }

    private static string? FindEntryFile(string root, string entryName)
    {
        var candidates = new List<string> { System.IO.Path.Combine(root, entryName) };
        try
        {
            foreach (var child in Directory.EnumerateDirectories(root))
                candidates.Add(System.IO.Path.Combine(child, entryName));
        }
        catch (Exception) { }
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>插件只处理临时副本，绝不改动原文件。返回执行结果。</summary>
    public PluginResult RunOnCopy(string pluginName, string source, string password = "",
        Dictionary<string, object?>? options = null, Action<string>? onWorkdir = null)
    {
        var infos = PluginScanner.Scan(_settings);
        var info = infos.FirstOrDefault(i => i.Name == pluginName);
        if (info == null)
            return new PluginResult { Ok = false, Error = $"未找到插件：{pluginName}" };

        var adapter = FindAdapter(info);
        if (adapter == null)
            return new PluginResult { Ok = false, Error = $"未找到插件适配器：{pluginName}" };

        var timeout = info.TimeoutMs;

        var tmpRoot = System.IO.Path.Combine(_settings.Dir, "tmp");
        Directory.CreateDirectory(tmpRoot);
        var work = System.IO.Path.Combine(tmpRoot, $"plugin_work_{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        onWorkdir?.Invoke(work);

        try
        {
            // 复制源文件
            var srcCopy = System.IO.Path.Combine(work, System.IO.Path.GetFileName(source));
            if (Directory.Exists(source))
                CopyDirectory(source, srcCopy);
            else
                File.Copy(source, srcCopy, true);

            var adapterDir = System.IO.Path.Combine(work, "plugin");
            Directory.CreateDirectory(adapterDir);

            string? entry;
            if (System.IO.Path.GetExtension(adapter).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ZipFile.ExtractToDirectory(adapter, adapterDir);
                // [v3.1.0+] 同 FindAdapter：优先 entrypoint（双模 exe），adapter.py 回退
                entry = FindEntryFile(adapterDir, info.EntryPoint) ?? FindEntryFile(adapterDir, "adapter.py");
            }
            else if (File.Exists(adapter) && System.IO.Path.GetExtension(adapter).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                     System.IO.Path.GetDirectoryName(adapter) == System.IO.Path.Combine(_settings.Dir, "mod"))
            {
                // 裸 exe 直接放 mod 下：复制该 exe 作为插件入口
                var dest = System.IO.Path.Combine(adapterDir, System.IO.Path.GetFileName(adapter));
                File.Copy(adapter, dest, true);
                entry = dest;
            }
            else
            {
                // 目录形态插件：整目录带过去
                var pluginDir = System.IO.Path.GetDirectoryName(adapter)!;
                foreach (var item in Directory.EnumerateFileSystemEntries(pluginDir))
                {
                    if (System.IO.Path.GetFileName(item) == "__pycache__") continue;
                    var dest = System.IO.Path.Combine(adapterDir, System.IO.Path.GetFileName(item));
                    if (Directory.Exists(item))
                        CopyDirectory(item, dest);
                    else
                        CopyPluginFile(item, dest); // [v3.1.0+] 大文件优先硬链接（见方法注释）
                }
                entry = FindEntryFile(adapterDir, info.EntryPoint) ?? FindEntryFile(adapterDir, "adapter.py");
            }

            if (entry == null || !File.Exists(entry))
                return new PluginResult { Ok = false, Error = $"插件包缺少入口：{info.EntryPoint}", Workdir = work };

            // %WORKDIR% 替换
            var resolved = new Dictionary<string, object?>();
            foreach (var (key, value) in options ?? new Dictionary<string, object?>())
            {
                if (value is string s) resolved[key] = s.Replace("%WORKDIR%", work);
                else resolved[key] = value;
            }

            var req = PluginProtocol.BuildRequest("reveal", srcCopy, System.IO.Path.Combine(work, "output"), password, resolved);

            string stdout, stderr;
            bool timedOut;
            var isPythonEntry = System.IO.Path.GetExtension(entry).Equals(".py", StringComparison.OrdinalIgnoreCase);
            if (isPythonEntry)
            {
                (stdout, stderr, timedOut) = RunServeProcess(FindPython(), new[] { "-X", "utf8", entry, "--serve" }, req, timeout);
            }
            else
            {
                string? launchError = null;
                try
                {
                    (stdout, stderr, timedOut) = RunServeProcess(entry, new[] { "--serve" }, req, timeout);
                }
                catch (Exception ex)
                {
                    stdout = "";
                    stderr = "";
                    timedOut = false;
                    launchError = ex.Message;
                }
                // [v4.0.8] 兜底：exe 插件启动失败（Win32 异常）或启动期就报错退出（stdout 为空，例如
                // PyInstaller bootloader 打印 "[PYI-...:ERROR] Could not ..."）时，若插件目录自带
                // adapter.py 且本机装有 Python，则改用 Python 运行 adapter.py --serve，避免整个插件不可用。
                if (!timedOut && stdout.Trim().Length == 0)
                {
                    var pyAdapter = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(entry) ?? "", "adapter.py");
                    if (File.Exists(pyAdapter))
                    {
                        try
                        {
                            var fb = RunServeProcess(FindPython(), new[] { "-X", "utf8", pyAdapter, "--serve" }, req, timeout);
                            if (fb.TimedOut) timedOut = true;
                            else if (fb.StdOut.Trim().Length > 0)
                            {
                                stdout = fb.StdOut;
                                stderr = fb.StdErr;
                                launchError = null;
                            }
                        }
                        catch (Exception) { }
                    }
                }
                if (!timedOut && stdout.Trim().Length == 0 && launchError != null)
                    return new PluginResult { Ok = false, Error = launchError, Workdir = work, SourceCopy = srcCopy };
            }
            if (timedOut)
                return new PluginResult { Ok = false, Error = "插件执行超时", Workdir = work, SourceCopy = srcCopy };

            var resp = PluginProtocol.ParseResponse(stdout, stderr);
            var result = new PluginResult { Workdir = work, SourceCopy = srcCopy };
            if (resp.TryGetValue("ok", out var okEl)) result.Ok = okEl.ValueKind == JsonValueKind.True;
            if (resp.TryGetValue("error", out var errEl)) result.Error = errEl.GetString() ?? "";
            if (resp.TryGetValue("output", out var outEl)) result.Output = outEl.GetString() ?? "";
            if (resp.TryGetValue("changed", out var chEl)) result.Changed = chEl.ValueKind == JsonValueKind.True;
            if (resp.TryGetValue("password_error", out var peEl)) result.PasswordError = peEl.ValueKind == JsonValueKind.True;
            if (resp.TryGetValue("intermediate", out var imEl)) result.Intermediate = imEl.ValueKind == JsonValueKind.True;
            if (resp.TryGetValue("archive", out var arEl)) result.Archive = arEl.ValueKind == JsonValueKind.True;
            if (resp.TryGetValue("reason", out var rEl)) result.Reason = rEl.GetString() ?? "";
            if (resp.TryGetValue("files", out var fEl) && fEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in fEl.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String) result.Files.Add(e.GetString() ?? "");
            }
            if (resp.TryGetValue("log", out var lEl) && lEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in lEl.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String) result.Log.Add(e.GetString() ?? "");
            }
            return result;
        }
        catch (Exception ex)
        {
            return new PluginResult { Ok = false, Error = ex.Message, Workdir = work };
        }
    }

    /// <summary>用 --serve 协议跑一次插件入口：stdin 写请求，读 stdout/stderr；超时终止进程树。</summary>
    private static (string StdOut, string StdErr, bool TimedOut) RunServeProcess(
        string fileName, IEnumerable<string> args, string request, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.FileName = fileName;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        proc.StandardInput.Write(request);
        proc.StandardInput.Close();
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(true); } catch (Exception) { }
            return ("", "", true);
        }
        return (outTask.Result, errTask.Result, false);
    }

    private static string FindPython()
    {
        // 依次找 py / python
        foreach (var name in new[] { "py", "python", "python3" })
        {
            try
            {
                var psi = new ProcessStartInfo("where", name)
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var proc = Process.Start(psi);
                if (proc == null) continue;
                var output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                var first = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                if (!string.IsNullOrEmpty(first) && File.Exists(first)) return first;
            }
            catch (Exception) { }
        }
        return Environment.ProcessPath ?? "python";
    }

    public static void CleanupPluginWork(string workdir)
    {
        if (string.IsNullOrEmpty(workdir)) return;
        for (int i = 0; i < 3; i++)
        {
            try { Directory.Delete(workdir, true); }
            catch (Exception) { }
            if (!Directory.Exists(workdir)) return;
            Thread.Sleep(200);
        }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var dir in Directory.EnumerateDirectories(src, "*", SearchOption.AllDirectories))
        {
            var rel = System.IO.Path.GetRelativePath(src, dir);
            Directory.CreateDirectory(System.IO.Path.Combine(dst, rel));
        }
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = System.IO.Path.GetRelativePath(src, file);
            File.Copy(file, System.IO.Path.Combine(dst, rel), true);
        }
    }

    // ---- [v3.1.0+] 插件目录大文件优先硬链接 ----
    // 目录形态插件整目录带去临时 work/plugin/ 时，bil 这类插件自带 ffmpeg.exe（约 100MB）+
    // bil.exe（约 32MB），每次调用全量复制会拖慢数秒到数十秒。插件自带文件在执行期只读，
    // 硬链接安全；失败自动回退复制。**源文件副本绝不能硬链接**：适配器会就地修改副本，
    // 硬链接会把改动穿透回用户原文件——所以只有插件目录复制走这里，源复制仍用 File.Copy。
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static void CopyPluginFile(string src, string dst)
    {
        const long hardlinkMinBytes = 16L * 1024 * 1024;
        long size = 0;
        try { size = new FileInfo(src).Length; }
        catch (Exception) { }
        if (size >= hardlinkMinBytes)
        {
            try
            {
                if (CreateHardLinkW(dst, src, IntPtr.Zero)) return;
            }
            catch (Exception) { }
        }
        File.Copy(src, dst, true);
    }

    /// <summary>批量文件搬运分散到多个线程（最多 4）。</summary>
    public static List<T> ParallelIo<T>(IEnumerable<T> items, Func<T, T> fn, int? limit = null)
    {
        var list = items.ToList();
        if (list.Count == 0) return new List<T>();
        var workers = limit ?? Math.Min(4, Math.Max(1, Environment.ProcessorCount / 2));
        if (workers == 1 || list.Count == 1)
            return list.Select(fn).ToList();

        var results = new T[list.Count];
        Parallel.For(0, list.Count, new ParallelOptions { MaxDegreeOfParallelism = workers },
            i => results[i] = fn(list[i]));
        return results.ToList();
    }
}
