using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
namespace AutoUnzip.Kernel;
public class PluginResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public List<string> Files { get; set; } = new();
    public string Output { get; set; } = "";
    public bool Changed { get; set; }
    public bool Intermediate { get; set; }
    public bool Archive { get; set; }
    public string Reason { get; set; } = "";
    public List<string> Log { get; set; } = new();
    public bool PasswordError { get; set; }
    public string Workdir { get; set; } = "";
    public string SourceCopy { get; set; } = "";
}
public class PluginRunner
{
    private readonly SettingsStore _settings;
    public PluginRunner(SettingsStore settings)
    {
        _settings = settings;
    }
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
                entry = FindEntryFile(adapterDir, info.EntryPoint) ?? FindEntryFile(adapterDir, "adapter.py");
            }
            else if (File.Exists(adapter) && System.IO.Path.GetExtension(adapter).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                     System.IO.Path.GetDirectoryName(adapter) == System.IO.Path.Combine(_settings.Dir, "mod"))
            {
                var dest = System.IO.Path.Combine(adapterDir, System.IO.Path.GetFileName(adapter));
                File.Copy(adapter, dest, true);
                entry = dest;
            }
            else
            {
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
