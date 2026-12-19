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
    // [v3.4.0+] 分卷预检补全首卷后同步占位行显示名
    public sealed record QueueSrc(string Iid, string Path) : UiMessage;

    // 插件相关
    public sealed record PluginButton(string Name, string Text) : UiMessage;
    public sealed record PluginLog(string Name, string Text) : UiMessage;
    public sealed record AddPluginArchive(string Path) : UiMessage;
    public sealed record PluginRowStatus(string Name, string Iid, string Value, string Detail) : UiMessage;
    public sealed record PluginRowOutput(string Name, string Iid, string Path) : UiMessage;
    // [v3.2.0+] 插件页取消日志区，改为队列行内显示；worker 通过此消息告知当前处理行
    public sealed record PluginActiveRow(string Name, string Iid) : UiMessage;
    public sealed record DragDone(string Dest, List<(string src, string dst, string action)> Results, List<string> Errors) : UiMessage;
    // [v3.1.0+] bil 进度改由 PollPluginStatus 在 UI 线程直接轮询 status_file 并刷新，
    // 原预留的 BilStatus / BilStatusData 消息类型删除（从未有生产端与消费端）。
}

/// <summary>任务队列项（对应 queue_q 的元素）。</summary>
public sealed record WorkItem(string Iid, string Path, List<string> Batch, string Mode, string? RootDir = null);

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

    private readonly object _queueLock = new();
    private readonly HashSet<string> _activePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _volumeGroups = new(StringComparer.OrdinalIgnoreCase);
    private int _pending;
    // [v3.4.0+] 分卷完整性后台预检：有上限线程池，待检组计数归零时收尾批次
    private int _pendingChecks;
    private static readonly int PrecheckMaxParallel = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));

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
        // [v3.0.7+] 启动时自动清理密码组/优先规则中的历史重复行（含重复注释与规则块）
        TextDedup.CleanFile(Settings.PasswordFile);
        TextDedup.CleanFile(Settings.PriorityRulesFile);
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
                "# [v3.3.0+] 命中规则的密码排在最前，先于「无密码」和「密码组」尝试；多条命中按本文件从上到下顺序。\n" +
                "# 需要在设置面板勾选「启用优先规则」才生效。\n" +
                "#\n" +
                "# 部位（写中文）：\n" +
                "#   文件名结尾    形式写 ~ 等，例：结尾:~:123\n" +
                "#   文件名开头    例：开头:报告:123456\n" +
                "#   文件名包含    例：包含:加密:abc\n" +
                "#   后缀名        例：后缀:zip:111（写 *.zip 或 .zip 也行；分卷 xxx.7z.001 不算 .7z）\n" +
                "#   文件名        完整文件名，支持 * ? 通配，例：文件名:*.rar:***\n" +
                "#   全部          匹配所有文件，例：全部:*:888888\n" +
                "#\n" +
                "# 示例（去掉行首 # 即可直接使用）：\n" +
                "# 结尾:~:123\n" +
                "# 后缀:rar:456\n" +
                "# 后缀:zip:111\n" +
                "# 后缀:7z:0000\n" +
                "# 后缀:001:369\n",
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
            lock (_queueLock) _pending = Math.Max(0, _pending - 1);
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

    // [v3.3.0+] 只返回纯密码组原文；known（记住的成功密码）改由 Processor 在
    // BuildCandidates 里用 last_password_first 统一决定位置，避免旧版在此嵌套 BuildCandidates
    // 把 known 混进「密码组」参数导致顺序错乱与重复。
    private List<string> PasswordCandidates() =>
        PasswordRules.LoadPasswordFile(Settings.PasswordFile);

    private void RememberPassword(string password) => Settings.RememberPassword(password);

    private void ThreadLog(string text) => UiQueue.Enqueue(new UiMessage.Log(text));

    // ---- 拖入展开（对应 _expand_dropped）----
    // [v3.0.5+] 展开项携带完整 batch（同组跨目录分卷的全部成员），供 Processor 拼合
    // [v3.0.6+] RootDir：跨目录分卷组的落点根（拖入文件夹），避免套娃
    public sealed record DropItem(string Path, string Mode, List<string> Batch, string? RootDir = null);

    public List<DropItem> ExpandDropped(IEnumerable<string> paths, Action<string>? log = null)
    {
        var result = new List<DropItem>();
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
                result.Add(new DropItem(path, "archive", new List<string> { path }));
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

            // [v3.0.5+] 对每个代表卷，用 found 全集找它的完整跨目录组，作为 batch 附加
            // [v3.0.6+] 跨目录分卷组：落点固定到拖入根（RootDir=path, mode=into_root），避免产物套在首卷子文件夹
            var batchFor = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var rootFor = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var member in picked)
            {
                var grp = VolumeDetect.FindVolumeGroup(member, found);
                batchFor[member] = grp.Count > 0 ? grp : new List<string> { member };
                bool crossDir = grp.Count > 1 &&
                    grp.Select(g => System.IO.Path.GetDirectoryName(g)).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
                if (crossDir)
                {
                    // into_parent：摊入落点根 a 后停住，不用 into_root（后者会把唯一文件再提出一层、甚至删掉 a）
                    rootFor[member] = path;
                    modes[member] = "into_parent";
                }
            }
            var tail = strong ? "（强转模式：非压缩文件也一并尝试）" : "";
            log?.Invoke($"展开文件夹：{System.IO.Path.GetFileName(path)} → {picked.Count} 个待处理文件{tail}");
            foreach (var member in picked)
                result.Add(new DropItem(member, modes[member], batchFor[member], rootFor.TryGetValue(member, out var rd) ? rd : null));
        }
        return result;
    }

    // [v3.4.0+] 一个待后台预检的分卷组（同组多卷共用一行、一次校验）
    private sealed record PrecheckJob(string Iid, string Path, string Key, string Mode, string? RootDir);

    /// <summary>添加文件到主队列。</summary>
    public int AddPaths(IEnumerable<string> paths)
    {
        var list = paths.Select(ArchiveSniff.CleanPathText).ToList();
        if (list.Count > 0 && Settings.Data.TryGetValue("plugin_enable", out var pe) && pe is true)
            EnsureModDir();

        int added = 0;
        bool cleared = false;
        var drops = ExpandDropped(list, s => UiQueue.Enqueue(new UiMessage.Log(s)));
        var batch = new List<string>();
        foreach (var drop in drops)
        {
            // [v3.0.5+] 把该卷的完整跨目录分卷组并入 batch（去重），确保 Processor 能拼合
            foreach (var b in drop.Batch)
                if (!batch.Contains(b, StringComparer.OrdinalIgnoreCase)) batch.Add(b);
            if (!batch.Contains(drop.Path, StringComparer.OrdinalIgnoreCase)) batch.Add(drop.Path);
        }

        var jobs = new List<PrecheckJob>();
        lock (_queueLock)
        {
            foreach (var drop in drops)
            {
                var path = drop.Path;
                var mode = drop.Mode;
                string key;
                try { key = System.IO.Path.GetFullPath(path).ToLowerInvariant(); }
                catch (Exception) { key = path.ToLowerInvariant(); }

                if (_activePaths.Contains(key))
                {
                    UiQueue.Enqueue(new UiMessage.Log($"忽略：重复文件（正在队列中）-> {System.IO.Path.GetFileName(path)}"));
                    continue;
                }

                // [v3.4.0+] 第四节任务 4：识别为分卷 → 先建「校验中」占位行，
                // 后台线程池补找同批/同目录分卷并校验完整性，完整才真正入解压队列
                var part = VolumePrecheck.Parse(path);
                if (part != null && VolumePrecheck.NeedsPrecheck(path, batch))
                {
                    if (_volumeGroups.ContainsKey(part.GroupKey))
                    {
                        UiQueue.Enqueue(new UiMessage.Log($"忽略：同组分卷（已用 {_volumeGroups[part.GroupKey]}）-> {System.IO.Path.GetFileName(path)}"));
                        continue;
                    }
                    if (!cleared && Settings.Data.TryGetValue("auto_clear_on_drop", out var ac0) && ac0 is true)
                        cleared = true;
                    _activePaths.Add(key);
                    _volumeGroups[part.GroupKey] = System.IO.Path.GetFileName(path);
                    _counter++;
                    var pid = $"row{_counter}";
                    RowInfo[pid] = new RowData { Src = path, Status = "校验中" };
                    _pending++;
                    Interlocked.Increment(ref _pendingChecks);
                    UiQueue.Enqueue(new UiMessage.QueueAdded(pid, path));
                    UiQueue.Enqueue(new UiMessage.Status(pid, "校验中…", "后台校验分卷完整性"));
                    jobs.Add(new PrecheckJob(pid, path, part.GroupKey, mode, drop.RootDir));
                    added++;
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
                _queue.Add(new WorkItem(iid, path, new List<string>(batch), mode, drop.RootDir));
                // [v3.0.0+] 通知 UI 建行（这是队列能显示的关键，旧版缺失）
                UiQueue.Enqueue(new UiMessage.QueueAdded(iid, path));
                added++;
            }
        }

        if (jobs.Count > 0)
        {
            UiQueue.Enqueue(new UiMessage.Busy(true));
            StartPrecheckBatch(jobs, batch);
        }
        if (added > 0)
            UiQueue.Enqueue(new UiMessage.Log(jobs.Count > 0
                ? $"已加入队列：{added} 个文件（其中 {jobs.Count} 组分卷后台校验中）"
                : $"已加入队列：{added} 个文件"));
        return added;
    }

    // ---- [v3.4.0+] 分卷完整性后台预检 ----
    private void StartPrecheckBatch(List<PrecheckJob> jobs, List<string> batch)
    {
        var seven = EngineFactory.Find7z(Settings.Data.TryGetValue("engine_7z", out var s) ? s?.ToString() ?? "" : "");
        Task.Run(() =>
        {
            int workers = Math.Min(PrecheckMaxParallel, jobs.Count);
            void Work(PrecheckJob job)
            {
                try
                {
                    // 仅扫描该组代表卷所在目录（含有限深度子目录）+ 同批拖入文件，
                    // 不把同批其它目录扩散成扫描根，避免误捞无关目录的同名分卷
                    var pool = VolumePrecheck.BuildSearchPool(new[] { job.Path }, batch);
                    RunPrecheckJob(job, pool, seven);
                }
                catch (Exception ex)
                {
                    FinishPrecheckWithError(job, "分卷预检异常：" + ex.Message);
                }
            }
            if (workers <= 1)
            {
                foreach (var job in jobs) Work(job);
            }
            else
            {
                Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = workers }, Work);
            }
        });
    }

    private void RunPrecheckJob(PrecheckJob job, List<string> pool, string? seven)
    {
        try
        {
            var result = VolumePrecheck.CheckGroup(job.Path, pool, seven);
            if (result.Complete)
            {
                // 完整：复用占位行正式进入解压队列，并把补找到的同组全部分卷交给 Processor
                string? changeTo = null;
                lock (_queueLock)
                {
                    if (!string.Equals(result.Representative, job.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        RowInfo[job.Iid].Src = result.Representative;
                        changeTo = result.Representative;
                    }
                    _queue.Add(new WorkItem(job.Iid, result.Representative,
                        new List<string>(result.Members), job.Mode, job.RootDir));
                }
                if (changeTo != null) UiQueue.Enqueue(new UiMessage.QueueSrc(job.Iid, changeTo));
                UiQueue.Enqueue(new UiMessage.Status(job.Iid, "排队中", $"分卷完整：{result.Members.Count} 卷"));
                UiQueue.Enqueue(new UiMessage.Log($"分卷校验通过：{System.IO.Path.GetFileName(result.Representative)}（{result.Members.Count} 卷，完整）"));
            }
            else
            {
                UiQueue.Enqueue(new UiMessage.Log($"分卷不完整：{System.IO.Path.GetFileName(job.Path)} — {result.Detail}"));
                UiQueue.Enqueue(new UiMessage.Done(job.Iid,
                    new FileReport(job.Path, "failed", result.Detail) { StatusLabel = "分卷不完整" }));
                ReleasePrecheckPath(job);
            }
        }
        catch (Exception ex)
        {
            UiQueue.Enqueue(new UiMessage.Done(job.Iid,
                new FileReport(job.Path, "failed", "分卷预检异常：" + ex.Message) { StatusLabel = "分卷不完整" }));
            ReleasePrecheckPath(job);
        }
        finally
        {
            int left = Interlocked.Decrement(ref _pendingChecks);
            bool noPending;
            lock (_queueLock) noPending = _pending <= 0;
            if (left == 0 && noPending && !_shutdown)
                UiQueue.Enqueue(new UiMessage.Busy(false));
        }
    }

    private void FinishPrecheckWithError(PrecheckJob job, string detail)
    {
        UiQueue.Enqueue(new UiMessage.Done(job.Iid,
            new FileReport(job.Path, "failed", detail) { StatusLabel = "分卷不完整" }));
        ReleasePrecheckPath(job);
        int left = Interlocked.Decrement(ref _pendingChecks);
        bool noPending;
        lock (_queueLock) noPending = _pending <= 0;
        if (left == 0 && noPending && !_shutdown)
            UiQueue.Enqueue(new UiMessage.Busy(false));
    }

    private void ReleasePrecheckPath(PrecheckJob job)
    {
        lock (_queueLock)
        {
            ReleasePathLocked(job.Path);
            _volumeGroups.Remove(job.Key);
        }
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

    private void ReleasePathLocked(string path)
    {
        try { _activePaths.Remove(System.IO.Path.GetFullPath(path).ToLowerInvariant()); }
        catch (Exception) { _activePaths.Remove(path.ToLowerInvariant()); }
        var group = VolumeDetect.VolumeGroupKey(path);
        if (group != null) _volumeGroups.Remove(group);
        var pk = VolumePrecheck.Parse(path)?.GroupKey;
        if (pk != null) _volumeGroups.Remove(pk);
    }

    private void ReleasePath(string path)
    {
        lock (_queueLock) ReleasePathLocked(path);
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
                var report = Processor.ProcessOne(item.Path, item.Batch, placeMode: item.Mode, extractRoot: item.RootDir);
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
        lock (_queueLock)
        {
            _pending = Math.Max(0, _pending - 1);
            ReleasePathLocked(report.Path);
        }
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
        lock (_queueLock)
        {
            if (RowInfo.TryGetValue(iid, out var info)) info.Status = "cancelled";
            _pending = Math.Max(0, _pending - 1);
        }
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
            bool noPending;
            lock (_queueLock) noPending = _pending <= 0;
            if (noPending)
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
        // [v3.2.5+] 旧实现 `var counts = _batchCounts;` 是引用别名（同一字典），
        // 紧接着清零 _batchCounts 把 counts 也清成全 0 → success/failed/mixed 判定永远走 failed，
        // 表现就是「成功后悬浮球仍红叉/标题栏仍红」。改为快照拷贝，清零后判定读的是本批真实计数。
        var counts = new Dictionary<string, int>(_batchCounts);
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
            // [v3.0.7+] 修根因：旧实现 item.Split(':', 2) 最多返回 2 段，
            // 却判断 parts.Length == 3（恒为 false）→ 每次启动都重复追加 restoreab 规则块。
            // 改为 Split(':', 3) 并复用 TextDedup 归一化，已存在则直接返回。
            foreach (var line in lines)
            {
                var item = TextDedup.NormalizeLine(line);
                var parts = item.Split(':', 3);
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
            // [v3.0.7+] 同 EnsureRestoreabRule 的根因修复：Split(':', 2) → Split(':', 3)，
            // 旧实现恒读不到 restoreab 密码，专属页密码框永远是空的。
            foreach (var line in File.ReadAllLines(path, System.Text.Encoding.UTF8))
            {
                var item = TextDedup.NormalizeLine(line);
                var parts = item.Split(':', 3);
                if (parts.Length == 3 && parts[0] == "文件" && parts[1] == "restoreab")
                    return parts[2].Trim();
            }
        }
        catch (Exception) { }
        return "";
    }

    /// <summary>
    /// [v3.1.0+] 三-二 待补齐 ①：restoreab 密码回写 priority_rules.txt。
    /// 更新「文件:restoreab:<密码>」行（没有则连同注释块追加），去重后原子写回。
    /// 成功返回空字符串，失败返回错误信息。
    /// </summary>
    public string WriteRestoreabPassword(string pwd)
    {
        var path = Settings.PriorityRulesFile;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var lines = File.Exists(path)
                ? File.ReadAllLines(path, System.Text.Encoding.UTF8).ToList()
                : new List<string>();
            var rule = $"文件:restoreab:{pwd.Trim()}";
            var replaced = false;
            for (var i = 0; i < lines.Count; i++)
            {
                var item = TextDedup.NormalizeLine(lines[i]);
                var parts = item.Split(':', 3);
                if (parts.Length == 3 && parts[0] == "文件" && parts[1] == "restoreab")
                {
                    lines[i] = rule;
                    replaced = true;
                    break;
                }
            }
            if (!replaced)
            {
                if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
                lines.Add("# restoreab 插件专用密码（可在插件面板修改）");
                lines.Add(rule);
            }
            var clean = TextDedup.CleanText(string.Join("\n", lines) + "\n");
            File.WriteAllText(path, clean, new System.Text.UTF8Encoding(false));
            return "";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    // ---- 队列拖出：同盘移动 / 跨盘复制（对应 Python 的 transfer_paths）----
    /// <summary>
    /// 把文件/文件夹搬到目标目录：同盘移动、跨盘复制（Windows 资源管理器规则）。
    /// 批量搬运分散到有上限的线程池，单项失败不影响其它项。
    /// 返回 (结果列表, 错误列表)，结果元素为 (源, 目标, 动作)。
    /// </summary>
    public (List<(string src, string dst, string action)> results, List<string> errors) TransferPaths(
        IEnumerable<string> paths, string targetDir)
    {
        var dest = System.IO.Path.GetFullPath(targetDir);
        try { Directory.CreateDirectory(dest); } catch (Exception) { }

        var jobs = new List<(string src, string dst, bool move)>();
        foreach (var raw in paths)
        {
            string src;
            try { src = System.IO.Path.GetFullPath(raw); }
            catch (Exception) { continue; }
            if (!File.Exists(src) && !Directory.Exists(src)) continue;

            var name = System.IO.Path.GetFileName(src);
            var stem = System.IO.Path.GetFileNameWithoutExtension(src);
            var suffix = System.IO.Path.GetExtension(src);
            var target = System.IO.Path.Combine(dest, name);
            int n = 1;
            while (File.Exists(target) || Directory.Exists(target))
            {
                target = System.IO.Path.Combine(dest, $"{stem} ({n}){suffix}");
                n++;
            }
            bool same = string.Equals(Win32.DriveOf(src), Win32.DriveOf(dest), StringComparison.OrdinalIgnoreCase);
            jobs.Add((src, target, same));
        }

        var results = new List<(string src, string dst, string action)>();
        var errors = new List<string>();
        if (jobs.Count == 0) return (results, errors);

        (string src, string dst, string action) One((string src, string dst, bool move) job)
        {
            var (src, dst, move) = job;
            if (move)
            {
                if (Directory.Exists(src)) Directory.Move(src, dst);
                else File.Move(src, dst);
                return (src, dst, "移动");
            }
            if (Directory.Exists(src)) FileOps.CopyDirectory(src, dst);
            else File.Copy(src, dst, true);
            return (src, dst, "复制");
        }

        int workers = Math.Max(1, Math.Min(4, Math.Max(1, Environment.ProcessorCount / 2)));
        workers = Math.Min(workers, jobs.Count);
        if (workers <= 1)
        {
            foreach (var job in jobs)
            {
                try { results.Add(One(job)); }
                catch (Exception ex) { errors.Add($"{System.IO.Path.GetFileName(job.src)}: {ex.Message}"); }
            }
        }
        else
        {
            var lockObj = new object();
            Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = workers }, job =>
            {
                try
                {
                    var r = One(job);
                    lock (lockObj) results.Add(r);
                }
                catch (Exception ex)
                {
                    lock (lockObj) errors.Add($"{System.IO.Path.GetFileName(job.src)}: {ex.Message}");
                }
            });
        }
        return (results, errors);
    }

    // ---- 拖出完成：队列行落点同步（对应 Python 的 drag_done 分支）----
    /// <summary>
    /// 移动项不删行，把行的 Src/Output 同步到新落点，双击仍能在新位置打开。
    /// 返回同步的行数。
    /// </summary>
    public int SyncRowsAfterDrag(List<(string src, string dst, string action)> results)
    {
        var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (src, dst, action) in results)
            if (action == "移动")
                updates[src] = dst;

        int changed = 0;
        foreach (var (iid, info) in RowInfo)
        {
            string? hit = null;
            foreach (var key in new[] { "src", "output" })
            {
                var value = key == "src" ? info.Src : info.Output;
                if (!string.IsNullOrEmpty(value) && updates.TryGetValue(value, out _))
                {
                    hit = key;
                    break;
                }
            }
            if (hit == null) continue;
            string old = hit == "src" ? info.Src! : info.Output!;
            string @new = updates[old];
            if (hit == "src")
            {
                ReleasePath(old);
                info.Src = @new;
                // 旧 output 若已随移动失效，清空
                if (!string.IsNullOrEmpty(info.Output) && !updates.ContainsKey(info.Output)
                    && !File.Exists(info.Output) && !Directory.Exists(info.Output))
                    info.Output = null;
            }
            else
            {
                info.Output = @new;
            }
            changed++;
        }
        return changed;
    }

    // ---- 通用：转交文件到已有实例 ----
    public static List<string> ParseCommandLinePaths(string[] args)
    {
        return args.Where(a => !a.StartsWith("-") && (File.Exists(a) || Directory.Exists(a))).ToList();
    }
}
