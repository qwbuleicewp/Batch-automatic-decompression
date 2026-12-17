using System.Collections.Concurrent;
using System.IO;
using AutoUnzip.Kernel;

namespace AutoUnzip;

/// <summary>UI 消息（对应 ui_q 的各类消息）。</summary>
public abstract record UiMessage
{
    public sealed record Log(string Text) : UiMessage;
    public sealed record Status(string Iid, string Text, string Detail) : UiMessage;
    public sealed record Done(string Iid, FileReport Report) : UiMessage;
    public sealed record RowStatus(string Iid, string Value) : UiMessage;
    public sealed record Cancelled(string Iid) : UiMessage;
    public sealed record Busy(bool Value) : UiMessage;
    public sealed record Dnd(List<string> Paths) : UiMessage;
    public sealed record Activate(List<string> Paths) : UiMessage;
    // [v3.0.0+] 新增行消息：AddPaths 接受文件后通知 UI 建队列行。
    // 旧实现只有 Controller.RowInfo 入库、UI 的 _queueRows 从不新增，导致队列永远空白。
    public sealed record QueueAdded(string Iid, string Path) : UiMessage;

    // 插件相关
    public sealed record PluginButton(string Name, string Text) : UiMessage;
    public sealed record PluginLog(string Name, string Text) : UiMessage;
    public sealed record AddPluginArchive(string Path) : UiMessage;
    public sealed record PluginRowStatus(string Name, string Iid, string Value, string Detail) : UiMessage;
    public sealed record PluginRowOutput(string Name, string Iid, string Path) : UiMessage;
    public sealed record DragDone(string Dest, List<(string src, string dst, string action)> Results, List<string> Errors) : UiMessage;
    public sealed record BilStatusData(string Name, Dictionary<string, System.Text.Json.JsonElement> Data) : UiMessage;
    public sealed record BilStatus(string Text, int Value) : UiMessage;
}

/// <summary>任务队列项（对应 queue_q 的元素）。</summary>
public sealed record WorkItem(string Iid, string Path, List<string> Batch, string Mode);

/// <summary>队列行数据（主界面与插件队列共用）。</summary>
public sealed class RowData
{
    public string Src { get; set; } = "";
    public string? Output { get; set; }
    public string Status { get; set; } = "pending";
}

/// <summary>
/// 调度中枢：双队列 + 后台 worker + 状态事件（对应 Python 的 App 非 UI 部分）。
/// UI 层通过 <see cref="UiQueue"/> 取消息、通过公开方法驱动。
/// </summary>
public class AppController
{
    public SettingsStore Settings { get; }
    public RunLogger Logger { get; }
    public IExtractEngine Engine { get; }
    public Processor Processor { get; }
    public PluginRunner PluginRunner { get; }

    private readonly BlockingCollection<WorkItem> _queue = new();
    public ConcurrentQueue<UiMessage> UiQueue { get; } = new();

    private volatile bool _stop;
    private volatile bool _pause;
    private volatile bool _shutdown;
    private volatile bool _stopPending;
    private WorkItem? _held;
    private Thread? _worker;

    public volatile bool Busy;

    private int _counter;
    public Dictionary<string, int> Stats { get; } = new()
    {
        ["success"] = 0, ["skipped"] = 0, ["failed"] = 0, ["cancelled"] = 0,
    };

    private readonly HashSet<string> _activePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _volumeGroups = new(StringComparer.OrdinalIgnoreCase);
    private int _pending;

    public Dictionary<string, RowData> RowInfo { get; } = new();

    private readonly HashSet<string> _refreshFolders = new(StringComparer.OrdinalIgnoreCase);
    private bool _batchHadSuccess;
    private readonly Dictionary<string, int> _batchCounts = new()
    {
        ["success"] = 0, ["skipped"] = 0, ["failed"] = 0, ["cancelled"] = 0,
    };

    /// <summary>一批处理完的回调（正常模式闪标题 / 悬浮球换图标）。</summary>
    public event Action<string>? BatchFinished;

    public AppController(SettingsStore? settings = null)
    {
        Settings = settings ?? new SettingsStore();
        Logger = new RunLogger(Settings.Dir, Settings.LogMode);
        Engine = EngineFactory.Build(Settings);
        Processor = new Processor(Engine, Settings, ThreadLog, () => _stop,
            PasswordCandidates, RememberPassword);
        PluginRunner = new PluginRunner(Settings);
        EnsureDefaultPasswordFile();
        EnsureDefaultPriorityRules();
        EnsureRestoreabRule();
    }

    private void EnsureDefaultPasswordFile()
    {
        var path = Settings.PasswordFile;
        if (File.Exists(path)) return;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path,
                "# 一行一个密码；# 开头为注释行；空行会被忽略\n" +
                "# 请在下方逐行填写你自己的密码，保存后立即生效。\n",
                new System.Text.UTF8Encoding(false));
        }
        catch (Exception) { }
    }

    private void EnsureDefaultPriorityRules()
    {
        var path = Settings.PriorityRulesFile;
        if (File.Exists(path)) return;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path,
                "# 优先规则：一行一条「部位:形式:密码」；# 开头为注释\n" +
                "# 从上到下优先级由高到低；命中后该密码在「空密码」之后优先尝试。\n" +
                "# 需要在设置面板勾选「启用优先规则」才生效。\n" +
                "#\n" +
                "# 部位（写中文）：\n" +
                "#   文件名结尾    形式写 ~ 等，例：文件名结尾:~:888888\n" +
                "#   文件名开头    例：文件名开头:报告:123456\n" +
                "#   文件名包含    例：文件名包含:加密:abc\n" +
                "#   后缀名        例：后缀名:zip:123456（写 *.zip 或 .zip 也行）\n" +
                "#   文件名        完整文件名，支持 * ? 通配，例：文件名:*.rar:***\n" +
                "#   全部          匹配所有文件，例：全部:*:888888\n" +
                "#\n" +
                "# 示例（去掉行首 # 即可启用）：\n" +
                "# 文件名结尾:~:888888\n" +
                "# 后缀名:zip:123456\n",
                new System.Text.UTF8Encoding(false));
        }
        catch (Exception) { }
    }

    // ---- 启动 / 停止 ----
    public void Start()
    {
        _worker = new Thread(WorkerLoop) { Name = "unzip-worker", IsBackground = true };
        _worker.Start();
    }

    public void Shutdown()
    {
        _shutdown = true;
        _pause = false;
        _stop = true;
        try { Engine.Cancel(); } catch (Exception) { }
    }

    public bool IsShutdown => _shutdown;

    // ---- 队列 ----
    public bool Paused => _pause;
    public bool Stopping => _stop;

    public void TogglePause()
    {
        if (_pause) { _pause = false; UiQueue.Enqueue(new UiMessage.Log("已继续处理")); }
        else
        {
            _pause = true;
            UiQueue.Enqueue(new UiMessage.Log(Busy
                ? "已暂停：当前文件处理完就停下（点「▶ 继续」恢复）"
                : "已暂停：队列暂时不走（点「▶ 继续」恢复）"));
        }
    }

    public void StopAll()
    {
        int dropped = 0;
        while (_queue.TryTake(out var item))
        {
            dropped++;
            _pending = Math.Max(0, _pending - 1);
            _batchCounts["cancelled"] = _batchCounts.GetValueOrDefault("cancelled") + 1;
            Stats["cancelled"] = Stats.GetValueOrDefault("cancelled") + 1;
            ReleasePath(item.Path);
            UiQueue.Enqueue(new UiMessage.Cancelled(item.Iid));
        }
        _pause = false;

        if (Busy)
        {
            _stop = true;
            _stopPending = true;
            try { Engine.Cancel(); } catch (Exception ex) { UiQueue.Enqueue(new UiMessage.Log($"  ! 中断当前解压失败：{ex.Message}")); }
            UiQueue.Enqueue(new UiMessage.Log($"已终止：中断当前解压，队列清除 {dropped} 个"));
        }
        else
        {
            if (dropped > 0) UiQueue.Enqueue(new UiMessage.Log($"已终止：队列清除 {dropped} 个"));
            else UiQueue.Enqueue(new UiMessage.Log("已终止：当前没有任务"));
        }
    }

    private List<string> PasswordCandidates() =>
        PasswordRules.BuildCandidates(
            PasswordRules.LoadPasswordFile(Settings.PasswordFile),
            Settings.KnownPasswords);

    private void RememberPassword(string password) => Settings.RememberPassword(password);

    private void ThreadLog(string text) => UiQueue.Enqueue(new UiMessage.Log(text));

    // ---- 拖入展开（对应 _expand_dropped）----
    public List<(string path, string mode)> ExpandDropped(IEnumerable<string> paths, Action<string>? log = null)
    {
        var result = new List<(string, string)>();
        var strong = Settings.StrongMode;
        foreach (var item in paths)
        {
            var path = ArchiveSniff.CleanPathText(item);
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                log?.Invoke($"忽略：路径不存在 -> {path}");
                continue;
            }
            if (!Directory.Exists(path))
            {
                result.Add((path, "archive"));
                continue;
            }

            var skipExts = Settings.ExtractAndroid ? (IEnumerable<string>)Array.Empty<string>() : FileTypes.SkipByDefaultExts;
            var found = ArchiveSniff.CollectFolderJobs(path, includeOthers: strong, skipExts: skipExts);
            if (found.Count == 0)
            {
                log?.Invoke($"文件夹里没有找到压缩包 -> {System.IO.Path.GetFileName(path)}");
                continue;
            }
            var picked = ArchiveSniff.PickFirstVolumes(found);

            var byDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var member in picked)
            {
                var dir = System.IO.Path.GetDirectoryName(member) ?? "";
                if (!byDir.TryGetValue(dir, out var list)) byDir[dir] = list = new List<string>();
                list.Add(member);
            }
            var modes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var members in byDir.Values)
            {
                var real = members.Where(m =>
                    ArchiveSniff.IsProbablyArchive(m) || ArchiveSniff.HeaderIsArchive(m)).ToList();
                if (real.Count == 1)
                    modes[real[0]] = System.IO.Path.GetDirectoryName(real[0]) == path ? "into_root" : "into_parent";
                foreach (var member in members)
                    modes.TryAdd(member, "wrap");
            }
            var tail = strong ? "（强转模式：非压缩文件也一并尝试）" : "";
            log?.Invoke($"展开文件夹：{System.IO.Path.GetFileName(path)} → {picked.Count} 个待处理文件{tail}");
            foreach (var member in picked)
                result.Add((member, modes[member]));
        }
        return result;
    }

    /// <summary>添加文件到主队列。</summary>
    public int AddPaths(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        if (list.Count > 0 && Settings.Data.TryGetValue("plugin_enable", out var pe) && pe is true)
            EnsureModDir();

        int added = 0;
        bool cleared = false;
        var batch = new List<string>();
        foreach (var (path, mode) in ExpandDropped(list, s => UiQueue.Enqueue(new UiMessage.Log(s))))
        {
            batch.Add(path);
            string key;
            try { key = System.IO.Path.GetFullPath(path).ToLowerInvariant(); }
            catch (Exception) { key = path.ToLowerInvariant(); }

            if (_activePaths.Contains(key))
            {
                UiQueue.Enqueue(new UiMessage.Log($"忽略：重复文件（正在队列中）-> {System.IO.Path.GetFileName(path)}"));
                continue;
            }

            var group = VolumeDetect.VolumeGroupKey(path);
            if (group != null)
            {
                var peers = VolumeDetect.FindVolumeGroup(path, batch);
                if (peers.Count < 2 || !ArchiveSniff.HeaderIsArchive(peers[0]))
                    group = null;
            }
            if (group != null && _volumeGroups.ContainsKey(group))
            {
                UiQueue.Enqueue(new UiMessage.Log($"忽略：同组分卷（已用 {_volumeGroups[group]}）-> {System.IO.Path.GetFileName(path)}"));
                continue;
            }

            if (!cleared && Settings.Data.TryGetValue("auto_clear_on_drop", out var ac) && ac is true)
            {
                // 清除已完成行由 UI 层处理；这里只记录
                cleared = true;
            }

            _activePaths.Add(key);
            if (group != null) _volumeGroups[group] = System.IO.Path.GetFileName(path);

            _counter++;
            var iid = $"row{_counter}";
            RowInfo[iid] = new RowData { Src = path };
            _pending++;
            _queue.Add(new WorkItem(iid, path, new List<string>(batch), mode));
            // [v3.0.0+] 通知 UI 建行（这是队列能显示的关键，旧版缺失）
            UiQueue.Enqueue(new UiMessage.QueueAdded(iid, path));
            added++;
        }

        if (added > 0) UiQueue.Enqueue(new UiMessage.Log($"已加入队列：{added} 个文件"));
        return added;
    }

    private void EnsureModDir()
    {
        var folder = System.IO.Path.Combine(Settings.Dir, "mod");
        try
        {
            if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
        }
        catch (Exception) { }
    }

    private void ReleasePath(string path)
    {
        try { _activePaths.Remove(System.IO.Path.GetFullPath(path).ToLowerInvariant()); }
        catch (Exception) { _activePaths.Remove(path.ToLowerInvariant()); }
        var group = VolumeDetect.VolumeGroupKey(path);
        if (group != null) _volumeGroups.Remove(group);
    }

    // ---- 工作线程 ----
    private void WorkerLoop()
    {
        while (!_shutdown)
        {
            WorkItem? item;
            if (_held == null)
            {
                if (_pause && !_stop) { Thread.Sleep(100); continue; }
                if (!_queue.TryTake(out item, 200)) continue;
            }
            else
            {
                item = _held;
            }

            if (_shutdown) return;
            if (_pause && !_stop)
            {
                _held = item;
                Thread.Sleep(50);
                continue;
            }
            _held = null;

            if (_stop)
            {
                UiQueue.Enqueue(new UiMessage.Cancelled(item.Iid));
                continue;
            }

            UiQueue.Enqueue(new UiMessage.Status(item.Iid, "处理中…", ""));
            UiQueue.Enqueue(new UiMessage.RowStatus(item.Iid, "processing"));
            UiQueue.Enqueue(new UiMessage.Busy(true));
            try
            {
                var report = Processor.ProcessOne(item.Path, item.Batch, placeMode: item.Mode);
                UiQueue.Enqueue(new UiMessage.Done(item.Iid, report));
            }
            catch (Exception ex)
            {
                UiQueue.Enqueue(new UiMessage.Done(item.Iid,
                    new FileReport(item.Path, "failed", "内部错误：" + ex)));
            }
            UiQueue.Enqueue(new UiMessage.Busy(false));
        }
    }

    // ---- UI 泵由 UI 层驱动，这里提供消息处理结果回调 ----
    /// <summary>处理 Done 消息，更新统计，返回是否触发批次结束。</summary>
    public void OnDone(string iid, FileReport report)
    {
        _pending = Math.Max(0, _pending - 1);
        ReleasePath(report.Path);
        Stats[report.Status] = Stats.GetValueOrDefault(report.Status) + 1;
        _batchCounts[report.Status] = _batchCounts.GetValueOrDefault(report.Status) + 1;

        if (report.Status == "success")
        {
            _batchHadSuccess = true;
            Logger.WriteSuccess(System.IO.Path.GetFileName(report.Path));
            _refreshFolders.Add(System.IO.Path.GetDirectoryName(report.Path) ?? "");
            if (AutoRefreshMode() == 1)
                ShellInterop.RefreshExplorer(System.IO.Path.GetDirectoryName(report.Path));
        }
        if (RowInfo.TryGetValue(iid, out var info))
        {
            info.Status = report.Status;
            info.Output = report.OutputPath;
        }
    }

    public void OnCancelled(string iid)
    {
        if (RowInfo.TryGetValue(iid, out var info)) info.Status = "cancelled";
        _pending = Math.Max(0, _pending - 1);
        Stats["cancelled"] = Stats.GetValueOrDefault("cancelled") + 1;
        _batchCounts["cancelled"] = _batchCounts.GetValueOrDefault("cancelled") + 1;
    }

    public void OnBusy(bool busy)
    {
        Busy = busy;
        if (!busy)
        {
            if (_stopPending)
            {
                _stopPending = false;
                _stop = false;
            }
            if (_pending <= 0)
            {
                if (_batchHadSuccess)
                {
                    if (AutoRefreshMode() == 2)
                        foreach (var folder in _refreshFolders) ShellInterop.RefreshExplorer(folder);
                    _refreshFolders.Clear();
                    _batchHadSuccess = false;
                }
                FinishBatch();
            }
        }
    }

    private int AutoRefreshMode()
    {
        if (Settings.Data.TryGetValue("auto_refresh", out var v) && int.TryParse(v?.ToString(), out var n))
            return n is 0 or 1 or 2 ? n : 1;
        return 1;
    }

    private void FinishBatch()
    {
        var counts = _batchCounts;
        int total = counts.Values.Sum();
        _batchCounts["success"] = 0;
        _batchCounts["skipped"] = 0;
        _batchCounts["failed"] = 0;
        _batchCounts["cancelled"] = 0;
        if (total <= 0) return;

        int success = counts["success"];
        int notSuccess = counts["failed"] + counts["skipped"];
        string result;
        if (success > 0 && notSuccess == 0) result = "success";
        else if (success == 0)
        {
            if (counts["cancelled"] > 0 && notSuccess == 0) return;
            result = "failed";
        }
        else result = "mixed";

        BatchFinished?.Invoke(result);
    }

    // ---- restoreab 规则联动 ----
    public bool RestoreabInstalled() =>
        PluginScanner.Scan(Settings).Any(i => i.Id.ToLowerInvariant().Contains("restoreab"));

    private void EnsureRestoreabRule()
    {
        if (!RestoreabInstalled()) return;
        var path = Settings.PriorityRulesFile;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var text = File.Exists(path) ? File.ReadAllText(path, System.Text.Encoding.UTF8) : "";
            var lines = text.Split('\n').ToList();
            foreach (var line in lines)
            {
                var item = line.Trim().TrimStart('\uFEFF').Replace('：', ':');
                var parts = item.Split(':', 2);
                if (parts.Length == 3 && parts[0] == "文件" && parts[1] == "restoreab") return;
            }
            if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
            lines.Add("# restoreab 插件专用密码（可在插件面板修改）");
            lines.Add("文件:restoreab:coop");
            File.WriteAllText(path, string.Join("\n", lines) + "\n", new System.Text.UTF8Encoding(false));
        }
        catch (Exception) { }
    }

    public string ReadRestoreabPassword()
    {
        var path = Settings.PriorityRulesFile;
        try
        {
            if (!File.Exists(path)) return "";
            foreach (var line in File.ReadAllLines(path, System.Text.Encoding.UTF8))
            {
                var item = line.Trim().TrimStart('\uFEFF').Replace('：', ':');
                var parts = item.Split(':', 2);
                if (parts.Length == 3 && parts[0] == "文件" && parts[1] == "restoreab")
                    return parts[2].Trim();
            }
        }
        catch (Exception) { }
        return "";
    }

    // ---- 通用：转交文件到已有实例 ----
    public static List<string> ParseCommandLinePaths(string[] args)
    {
        return args.Where(a => !a.StartsWith("-") && (File.Exists(a) || Directory.Exists(a))).ToList();
    }
}
