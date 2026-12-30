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
    public sealed record Cancelled(string Iid) : UiMessage;
    public sealed record Busy(bool Value) : UiMessage;
    public sealed record Dnd(List<string> Paths) : UiMessage;
    public sealed record Activate(List<string> Paths) : UiMessage;
    // [v3.0.0+] 新增行消息：AddPaths 接受文件后通知 UI 建队列行。
    // 旧实现只有 Controller.RowInfo 入库、UI 的 _queueRows 从不新增，导致队列永远空白。
    public sealed record QueueAdded(string Iid, string Path) : UiMessage;
    // [v3.4.0+] 分卷预检补全首卷后同步占位行显示名
    public sealed record QueueSrc(string Iid, string Path) : UiMessage;
    // [v3.6.0+] 文件夹名去掉括号后重命名：同步队列行的 Src / Output 新路径
    public sealed record QueuePathUpdated(string Iid, string? Src, string? Output) : UiMessage;
    // [v3.7.0+] 解压记录后台线程查明确重复后，给队列行「说明」列追加提醒
    public sealed record QueueHint(string Iid, string Text) : UiMessage;
    // [v3.7.1+] 队列「查重」列结果：最终解压文件的名字 + 哈希值匹配解压记录（是否解压过）
    public sealed record QueueDupResult(string Iid, string Text, string Tip) : UiMessage;
    // [v3.7.7+] 拖入展开后台进行中：轻量 UI 提示，与 Busy 解耦，避免 Busy(true/false) 不配对
    public sealed record Expanding(bool Value) : UiMessage;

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
public sealed record WorkItem(string Iid, string Path, List<string> Batch, string Mode, string? RootDir = null,
    string? OutputDir = null, List<string>? ForcedVolumeGroup = null);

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
    // [v3.6.0+] 到底模式执行器（静默插件解除伪装 + 递归解压到底）
    public BottomExtractor BottomRunner { get; }
    // [v3.7.0+] 解压哈希记录（Blake3 + SHA256 + CRC32，Krokiet 风格双格式）
    public HashRecordStore HashRecords { get; private set; }

    private readonly BlockingCollection<WorkItem> _queue = new();
    // [v3.7.0+] 解压记录后台哈希线程（独立线程 + 队列，不阻塞解压 worker）
    private readonly BlockingCollection<HashJob> _hashJobs = new();
    private Thread? _hashWorker;
    private sealed record HashJob(string Iid, string OutputPath, bool SaveRecord, bool DupCheck, bool RecheckOnly = false);
    private DupNameIndex? _nameIndex;
    private readonly object _nameIndexLock = new();
    public ConcurrentQueue<UiMessage> UiQueue { get; } = new();

    private volatile bool _stop;
    private volatile bool _pause;
    // [4.0.0] 暂停请求代次：极快「暂停→继续」时仍能识别当前项曾被暂停中断，必须退回队首而非误判 Done/Cancelled
    private long _pauseEpoch;
    private volatile bool _shutdown;
    private volatile bool _stopPending;
    // [不同盘并行] 调度状态全部由 _queueLock 统一保护并 Monitor.Wait/PulseAll 唤醒：
    //   _held = 暂停中断后退回队首的项（恢复后优先）；_staged = 盘忙碌时暂存项；_busyDrives = 当前在跑的盘。
    //   相同盘符严格串行，不同盘符可由不同工作线程并行；_singleThreadFallback = Engine 异常后单线程降级。
    private readonly List<WorkItem> _held = new();
    private readonly Dictionary<string, List<WorkItem>> _stagedByDrive = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _busyDrives = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _singleThreadFallback;
    // [暂停修复] busy 消息配对计数：快速「暂停/继续」时不会出现早到的 Busy(false) 把新任务误判为空闲
    private int _activeRuns;
    private readonly List<WorkerState> _workers = new();
    private readonly object _passwordLock = new();
    // 测试注入：盘判定委托（默认按最终落点盘根）；Engine 工厂（默认按每工作线程独立实例）。
    public static Func<WorkItem, string>? DriveKeyOverride { get; set; }
    public static Func<SettingsStore, IExtractEngine>? EngineFactoryOverride { get; set; }
    // 测试注入：异主干试拼所用的外部引擎路径（null,null = 模拟无 7z/bz 引擎）
    public static (string? Seven, string? Bandizip)? CrossStemEngineOverride { get; set; }

    /// <summary>每个工作线程独占的 Engine / Processor / BottomExtractor，严禁跨线程复用。</summary>
    private sealed class WorkerState
    {
        public readonly int Index;
        public Thread? Thread;
        public IExtractEngine? Engine;
        public Processor? Processor;
        public BottomExtractor? BottomRunner;
        public readonly object CancelLock = new();
        public IExtractEngine? ActiveEngine;

        public WorkerState(int index) { Index = index; }

        public void CancelCurrent()
        {
            IExtractEngine? engine;
            Processor? proc;
            lock (CancelLock) { engine = ActiveEngine; proc = Processor; }
            try { engine?.Cancel(); } catch (Exception) { }
            // [新想法1] 同时杀掉该线程上并行密码试解的子进程
            try { proc?.CancelActive(); } catch (Exception) { }
        }
    }

    public volatile bool Busy;

    private int _counter;
    public Dictionary<string, int> Stats { get; } = new()
    {
        ["success"] = 0, ["skipped"] = 0, ["failed"] = 0, ["cancelled"] = 0,
    };

    private readonly object _queueLock = new();
    // [v3.6.0+] 文件夹名去括号重命名：候选目录（拖入的含括号文件夹）与成功标记；批次结束后统一改名
    private readonly object _stripLock = new();
    private readonly HashSet<string> _stripFolderCandidates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _stripFolderSuccess = new(StringComparer.OrdinalIgnoreCase);
    // [v4.0.2+] 自定义输出模式下成功后清理变空的原拖入文件夹：候选 + 成功标记
    private readonly HashSet<string> _emptyFolderCandidates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _emptyFolderSuccess = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _volumeGroups = new(StringComparer.OrdinalIgnoreCase);
    // [v4.1.6] path(全路径小写) -> 入队时使用的分卷组键：释放时精确移除对应作用域键
    private readonly Dictionary<string, string> _volumeGroupKeyByPath = new(StringComparer.OrdinalIgnoreCase);
    private int _pending;
    // [v3.4.0+] 分卷完整性后台预检：有上限线程池，待检组计数归零时收尾批次
    private int _pendingChecks;
    private bool _busyFalseQueued;
    // [v3.7.6+] 终止/关闭代次 + 在途预检登记：StopAll 时原子取消「校验中」占位行，
    // 阻止后台预检完成后继续入队解压，也保证 _pending / _pendingChecks / Busy 正确收尾
    private long _stopEpoch;
    private readonly Dictionary<string, PrecheckJob> _precheckJobs = new(StringComparer.Ordinal);
    private static readonly int PrecheckMaxParallel = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
    // [v3.7.7+] 拖入展开单飞队列：任意时刻最多 1 个后台展开任务，按拖入顺序串行消费，
    // 避免多次拖入导致线程池任务失控或展开结果乱序覆盖
    private readonly object _expandLock = new();
    private readonly Queue<PendingExpand> _pendingExpands = new();
    private bool _expandRunning;
    // 展开专用代次：再次拖入/同步 AddPaths 递增它使旧展开作废，但不干扰 _stopEpoch 下的分卷预检登记
    private long _expandEpoch;
    private static readonly int ExpandMaxParallel = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
    private sealed record PendingExpand(
        string[] Paths, ExpandOptions Options, long StopEpochValue, long ExpandEpochValue,
        Action<int>? OnAdded, Action<Action> PostToUi);

    public Dictionary<string, RowData> RowInfo { get; } = new();

    private readonly HashSet<string> _refreshFolders = new(StringComparer.OrdinalIgnoreCase);
    private bool _batchHadSuccess;
    private readonly Dictionary<string, int> _batchCounts = new()
    {
        ["success"] = 0, ["skipped"] = 0, ["failed"] = 0, ["cancelled"] = 0,
    };

    /// <summary>一批处理完的回调（正常模式闪标题 / 悬浮球换图标 / 托盘图标闪烁）。</summary>
    public event Action<string>? BatchFinished;

    /// <summary>[v4.3.0] 新任务已入队（UI 泵在托盘后台可能处于休眠态，用此事件唤醒）。</summary>
    public event Action? WorkStarted;

    /// <summary>[v4.3.0] 是否仍有待处理/在跑的解压或预检/展开任务（托盘后台据此决定是否休眠 UI 泵）。</summary>
    public bool HasPendingWork
    {
        get
        {
            lock (_queueLock)
            {
                if (_pending > 0 || _pendingChecks > 0 || Volatile.Read(ref _activeRuns) > 0 || Busy || _stopPending) return true;
            }
            lock (_expandLock)
            {
                if (_expandRunning || _pendingExpands.Count > 0) return true;
            }
            return false;
        }
    }

    public AppController(SettingsStore? settings = null, IExtractEngine? engine = null)
    {
        Settings = settings ?? new SettingsStore();
        Logger = new RunLogger(Settings.Dir, Settings.LogMode);
        // engine 可选注入：正常启动为 null（沿用引擎自动探测），便于离线验证落点链路
        Engine = engine ?? EngineFactory.Build(Settings);
        // [暂停修复] 暂停时 _pause 也进入 abort 判据：Processor / BottomExtractor 在密码循环、
        // 引擎降级、分卷改名、落点等边界安全退出，绝不继续跑完当前包
        Func<bool> abort = () => _stop || _pause;
        // [新想法1] 把当前在跑的批量解压任务数交给 Processor：任务越多，本包密码并行度自动越低（最低 1）
        Processor = new Processor(Engine, Settings, ThreadLog, abort,
            PasswordCandidates, RememberPassword, () => Volatile.Read(ref _activeRuns));
        PluginRunner = new PluginRunner(Settings);
        BottomRunner = new BottomExtractor(Processor, PluginRunner, Settings, ThreadLog, abort);
        HashRecords = new HashRecordStore(Settings.RecordDirectory, Settings.HashRecordDualFormat);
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
        int workers = Math.Max(1, Settings.ExtractParallel);
        List<WorkerState> states;
        lock (_queueLock)
        {
            if (_workers.Count > 0) return;
            for (int i = 0; i < workers; i++) _workers.Add(new WorkerState(i));
            states = _workers.ToList();
        }
        foreach (var st in states)
        {
            st.Thread = new Thread(() => WorkerLoop(st))
            {
                Name = $"unzip-worker-{st.Index}", IsBackground = true
            };
            st.Thread.Start();
        }
        // [v3.7.0+] 解压记录哈希后台线程（独立线程，串行消费，不抢主解压 worker）
        _hashWorker = new Thread(HashWorkerLoop) { Name = "hash-record-worker", IsBackground = true };
        _hashWorker.Start();
        ThreadLog(Settings.MemAccelEnable
            ? "  · 运行内存加速：已启用（未加密/加密 ZIP、RAR、7Z、分卷 及 TAR 均可走环形缓冲；加密包先并行碰撞密码，命中后内存加速解压；解压后总大小 ≤ 空余物理内存 80% 时启用，超限或内置解码不支持时回退常规引擎）"
            : "  · 运行内存加速：已关闭（mem_accel_enable=false）");
        ThreadLog("  · 并行碰撞密码：自适应（外部引擎整包试解上限由 password_parallel 设置；加密包内置校验阶段只验密码不落盘，按 CPU 核数自动并发，上限 8 路（12 核→8 路）、扣除在跑任务数，可用物理内存 <1GB 强制 1 路）");
    }

    public void Shutdown()
    {
        lock (_queueLock)
        {
            _stopEpoch++;
            _pause = false;
            _stop = true;
            Monitor.PulseAll(_queueLock);
        }
        _shutdown = true;
        CancelAllEngines();
        try { Engine.Cancel(); } catch (Exception) { }
        try { _hashJobs.CompleteAdding(); } catch (Exception) { }
    }

    /// <summary>取消所有在跑工作线程各自的子进程（每个 Engine 只属于一个线程）。</summary>
    private void CancelAllEngines()
    {
        List<WorkerState> states;
        lock (_queueLock) states = _workers.ToList();
        foreach (var st in states) st.CancelCurrent();
    }

    /// <summary>Engine 构造或执行异常时安全降级为单线程：其余工作线程退出，主工作线程顺序消费。</summary>
    private void EnterSingleThreadFallback()
    {
        lock (_queueLock)
        {
            if (_singleThreadFallback) return;
            _singleThreadFallback = true;
            Monitor.PulseAll(_queueLock);
        }
    }

    public bool IsShutdown => _shutdown;

    // ---- 队列 ----
    public bool Paused => _pause;
    public bool Stopping => _stop;

    /// <summary>
    /// [暂停修复] 暂停 = 立即中断当前 bz/7z 子进程，当前项退回队列前面保持「排队中」，
    /// 不删原包、不记成功/失败、不产生错误日志；「继续」时重新处理该项。
    /// 与 StopAll（取消全部 + 清队列）语义严格区分。
    /// </summary>
    public void TogglePause()
    {
        if (_shutdown || _stop || _stopPending) return;
        bool wasPaused;
        lock (_queueLock)
        {
            wasPaused = _pause;
            _pause = !wasPaused;
            if (!wasPaused) Interlocked.Increment(ref _pauseEpoch);
            Monitor.PulseAll(_queueLock);
        }
        if (wasPaused)
        {
            UiQueue.Enqueue(new UiMessage.Log("已继续处理"));
            return;
        }
        // 先置 _pause 再 Cancel：所有在跑工作线程的 Engine 均中断各自子进程，
        // CancelCurrent 同时调用 Processor.CancelActive() 杀掉并行密码试解子进程，
        // CliEngine 的取消代次保证后续回收结果被识别为「中断」而非密码错误
        try { CancelAllEngines(); }
        catch (Exception ex) { UiQueue.Enqueue(new UiMessage.Log($"  ! 中断当前解压失败：{ex.Message}")); }
        UiQueue.Enqueue(new UiMessage.Log(Busy || Volatile.Read(ref _activeRuns) > 0
            ? "已暂停：已中断当前项并退回队列（点「▶ 继续」恢复，将重新处理该项）"
            : "已暂停：队列暂时不走（点「▶ 继续」恢复）"));
    }

    public void StopAll()
    {
        int dropped = 0;
        var droppedItems = new List<WorkItem>();
        // 原子停派 + 清 _queue / _staged / _held，避免工作线程在终止瞬间又领走新项
        lock (_queueLock)
        {
            while (_queue.TryTake(out var item)) droppedItems.Add(item);
            foreach (var q in _stagedByDrive.Values) droppedItems.AddRange(q);
            _stagedByDrive.Clear();
            droppedItems.AddRange(_held);
            _held.Clear();
            _pause = false;
            _stop = true;
            _stopEpoch++;
            Monitor.PulseAll(_queueLock);
        }
        foreach (var item in droppedItems)
        {
            dropped++;
            lock (_queueLock)
            {
                _pending = Math.Max(0, _pending - 1);
                ReleasePathLocked(item.Path);
                _batchCounts["cancelled"] = _batchCounts.GetValueOrDefault("cancelled") + 1;
                Stats["cancelled"] = Stats.GetValueOrDefault("cancelled") + 1;
                if (RowInfo.TryGetValue(item.Iid, out var info)) info.Status = "cancelled";
            }
            UiQueue.Enqueue(new UiMessage.Cancelled(item.Iid));
        }

        // [v3.7.6+] 分卷占位行不在 _queue 中，必须单独原子取消：递增代次后注销在途预检，
        // 后台预检完成时看到代次不符即安静退出，不再入队解压、不再重复减 _pending。
        lock (_queueLock)
        {
            foreach (var job in _precheckJobs.Values.ToList())
            {
                _precheckJobs.Remove(job.Iid);
                if (RowInfo.TryGetValue(job.Iid, out var info)) info.Status = "cancelled";
                _pending = Math.Max(0, _pending - 1);
                ReleasePathLocked(job.Path);
                _volumeGroups.Remove(job.Key);
                _batchCounts["cancelled"] = _batchCounts.GetValueOrDefault("cancelled") + 1;
                Stats["cancelled"] = Stats.GetValueOrDefault("cancelled") + 1;
                UiQueue.Enqueue(new UiMessage.Cancelled(job.Iid));
                dropped++;
            }
        }

        bool hadActive;
        lock (_queueLock)
        {
            hadActive = Busy || _activeRuns > 0;
            if (hadActive) _stopPending = true;
            else _stop = false; // 没有在跑项时立即复位 _stop（Busy(false) 不会再来）
        }
        if (hadActive)
        {
            try { CancelAllEngines(); }
            catch (Exception ex) { UiQueue.Enqueue(new UiMessage.Log($"  ! 中断当前解压失败：{ex.Message}")); }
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

    // [v3.6.0+] 记住上次密码 + 成功使用次数 +1（开启次数优化时）一次保存
    private void RememberPassword(string password) => Settings.RecordPasswordSuccess(password);

    private void ThreadLog(string text) => UiQueue.Enqueue(new UiMessage.Log(text));

    // ---- [v3.7.0+] 解压哈希记录 / Krokiet 缓存联动查重 ----

    /// <summary>设置页改了记录目录或双格式开关后重新加载记录。</summary>
    public void ReloadHashRecords()
    {
        HashRecords = new HashRecordStore(Settings.RecordDirectory, Settings.HashRecordDualFormat);
        lock (_nameIndexLock) _nameIndex = null;
    }

    /// <summary>名字配对索引（懒加载）：解压记录路径 + Krokiet 全哈希缓存路径（文件名 → 所属文件夹名）。</summary>
    private DupNameIndex GetNameIndex()
    {
        lock (_nameIndexLock)
        {
            if (_nameIndex != null) return _nameIndex;
            var index = new DupNameIndex();
            try { index.AddPaths(HashRecords.Snapshot().Select(r => r.Path)); } catch (Exception) { }
            try
            {
                var cacheFile = KrokietCacheReader.FindFullHashCache();
                if (cacheFile != null)
                    index.AddPaths(KrokietCacheReader.Read(cacheFile).Select(e => e.Path));
            }
            catch (Exception) { }
            _nameIndex = index;
            return index;
        }
    }

    /// <summary>解压记录后台线程：算 Blake3+SHA256+CRC32 → 与已有解压记录按哈希查重 → 写回记录文件。</summary>
    private void HashWorkerLoop()
    {
        foreach (var job in _hashJobs.GetConsumingEnumerable())
        {
            if (_shutdown) return;
            try { ProcessHashJob(job); }
            catch (Exception ex)
            {
                UiQueue.Enqueue(new UiMessage.Log("  ! 解压记录哈希失败：" + ex.Message));
            }
        }
    }

    private void ProcessHashJob(HashJob job)
    {
        var files = new List<string>();
        try
        {
            if (Directory.Exists(job.OutputPath)) files.AddRange(ArchiveSniff.IterFiles(job.OutputPath, 20000));
            else if (File.Exists(job.OutputPath)) files.Add(job.OutputPath);
        }
        catch (Exception) { }
        if (files.Count == 0)
        {
            if (job.DupCheck) UiQueue.Enqueue(new UiMessage.QueueDupResult(job.Iid, "未查重（无产物）", ""));
            return;
        }

        var store = HashRecords;
        var index = GetNameIndex();
        var records = new List<HashRecord>();
        foreach (var file in files)
        {
            if (_shutdown) return;
            FileInfo info;
            try { info = new FileInfo(file); } catch (Exception) { continue; }
            if (!info.Exists) continue;
            var triple = Hashing.ComputeFile(file);
            if (triple.Blake3.Length == 0) continue;
            var rec = new HashRecord
            {
                Path = info.FullName,
                Size = info.Length,
                ModifiedDate = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds(),
                Blake3 = triple.Blake3,
                Sha256 = triple.Sha256,
                Crc32 = triple.Crc32,
            };
            records.Add(rec);
            if (job.SaveRecord) index.AddPath(rec.Path);
        }
        if (records.Count == 0)
        {
            if (job.DupCheck) UiQueue.Enqueue(new UiMessage.QueueDupResult(job.Iid, "未查重（无法读取产物）", ""));
            return;
        }

        // [v3.7.1+] 队列「查重」列：最终解压文件的名字 + 哈希值匹配解压记录（先取快照，避免被本次写入污染）
        QueueDupAnalysis? analysis = null;
        if (job.DupCheck)
        {
            var existing = store.Snapshot();
            analysis = QueueDupMatcher.Analyze(records, existing);
        }

        if (job.SaveRecord)
        {
            foreach (var rec in records) store.Upsert(rec, save: false);
            store.Save();
            // [v3.7.4] 开启查重后补匹配已完成行时不再重复刷「已记录解压哈希」日志
            if (!job.RecheckOnly)
                UiQueue.Enqueue(new UiMessage.Log(
                    $"  · 已记录解压哈希：{records.Count} 个文件（Blake3 + SHA256 双表 + CRC32 辅助）"));
        }

        if (job.DupCheck && analysis != null)
        {
            // [v3.7.4] RecheckOnly（主页面开启查重后补匹配已解压文件）：只回填查重列，
            // 不再追加说明列提醒 / 不重新生成 重复.bat，避免开关一次就改动旧文件夹。
            if (!job.RecheckOnly)
            {
                var hints = analysis.Hints;
                if (hints.Count > 0)
                {
                    var text = "确认重复：" + string.Join("；", hints.Take(3).Select(h =>
                        $"{System.IO.Path.GetFileName(h.File)} 与 {System.IO.Path.GetFileName(h.Other)}（{h.Other}）哈希相同"));
                    if (hints.Count > 3) text += $" 等 {hints.Count} 处";
                    // [v3.7.1+] 有记录重复：按设置将在解压文件夹生成 重复.bat（单文件结果跳过；Everything 定位 + 记录路径回退）
                    if (Settings.DupJumpBatEnabled)
                    {
                        try
                        {
                            var esExe = EverythingBridge.FindEsExe(Settings.EverythingEsPath);
                            var bat = DuplicateBat.Create(job.OutputPath, hints.Select(h => h.Other), esExe);
                            if (bat.Created)
                            {
                                var jump = bat.Folders.Count > 0
                                    ? $"跳转到：{string.Join(" / ", bat.Folders.Take(2))}" + (bat.Folders.Count > 2 ? $" 等 {bat.Folders.Count} 个" : "")
                                    : "未定位到重复文件现文件夹（原路径可能已移动或所在盘离线）";
                                text += $"；已在解压文件夹生成 {DuplicateBat.FileName}（{jump}）";
                                UiQueue.Enqueue(new UiMessage.Log($"  · 已生成重复跳转脚本：{bat.BatPath}（{jump}）"));
                            }
                        }
                        catch (Exception ex)
                        {
                            UiQueue.Enqueue(new UiMessage.Log("  ! 生成 重复.bat 失败：" + ex.Message));
                        }
                    }
                    UiQueue.Enqueue(new UiMessage.QueueHint(job.Iid, text));
                    UiQueue.Enqueue(new UiMessage.Log("  · " + text));
                }
            }
            // 查重列结果最后发送：保证消费端看到它时 QueueHint 已先入队
            UiQueue.Enqueue(new UiMessage.QueueDupResult(job.Iid, analysis.ColumnText, analysis.ToolTip));
        }
    }

    /// <summary>
    /// [v3.7.4] 主页面开启查重后，把队列里已解压成功的产物补送去匹配双表（blake3/sha256）。
    /// 只更新队列「查重」列，不生成 重复.bat / 不追加说明列提醒；SaveRecord 按当前记录开关决定。
    /// </summary>
    public void EnqueueDupRecheck(string iid, string outputPath, bool saveRecord)
    {
        if (string.IsNullOrEmpty(outputPath)) return;
        try
        {
            if (!_hashJobs.IsAddingCompleted)
                _hashJobs.Add(new HashJob(iid, outputPath, saveRecord, DupCheck: true, RecheckOnly: true));
        }
        catch (Exception) { }
    }

    /// <summary>设置页「记录」用：当前记录库路径信息。</summary>
    public string HashRecordSummary()
    {
        var store = HashRecords;
        return $"解压记录 {store.Count} 条 ｜ {store.JsonPath}" + (store.DualFormat ? $" ｜ {store.BinPath}" : "");
    }

    // ---- 拖入展开（对应 _expand_dropped）----
    // [v3.0.5+] 展开项携带完整 batch（同组跨目录分卷的全部成员），供 Processor 拼合
    // [v3.0.6+] RootDir：跨目录分卷组的落点根（拖入文件夹），避免套娃
    // [第四节 新想法 3] OutputDir：全局自定义输出落点（null = 按原文件夹输出），透传至 WorkItem / Processor
    public sealed record DropItem(string Path, string Mode, List<string> Batch, string? RootDir = null,
        string? OutputDir = null);

    // [v3.7.7+] 拖入展开的只读快照：在 UI 线程采集一次，后台线程全程只读，避免与设置面板交互竞争
    // [第四节 新想法 3] 同时快照生效的输出目录与提示，避免展开过程中用户改设置造成同批落点不一致
    public sealed record ExpandOptions(bool Strong, bool Bottom, bool ExtractAndroid,
        string? OutputDir = null, string? OutputNote = null);
    // [v3.7.7+] 后台展开产物：DropItem + 日志，回 UI 后按代次一次性提交
    public sealed record DropExpansion(List<DropItem> Items, List<string> Logs);
    // [v3.7.7+] 展开 + 分卷/预检判定的完整计划（全部只读计算，无共享状态变更）
    public sealed record DropPlanItem(DropItem Drop, string? PrecheckGroupKey, string? VolumeGroup);
    public sealed record DropPlan(List<DropPlanItem> Items, List<string> Logs, List<string> Batch,
        bool BottomMode = false);

    public ExpandOptions ExpandOptionsSnapshot()
    {
        var outputDir = Settings.ResolveOutputDir(out var note);
        return new ExpandOptions(Settings.StrongMode, Settings.BottomMode, Settings.ExtractAndroid, outputDir, note);
    }

    public List<DropItem> ExpandDropped(IEnumerable<string> paths, Action<string>? log = null)
    {
        var exp = ExpandDroppedDetailed(paths, ExpandOptionsSnapshot());
        if (log != null) foreach (var s in exp.Logs) log(s);
        return exp.Items;
    }

    /// <summary>[v3.7.7+] 纯只读展开：可在线程池调用；cancelled 返回 true 时立即中止并返回空结果。</summary>
    public DropExpansion ExpandDroppedDetailed(IEnumerable<string> paths, ExpandOptions? options = null,
        Func<bool>? cancelled = null)
    {
        var opt = options ?? ExpandOptionsSnapshot();
        var list = paths.ToList();
        var slots = new DropExpansion[list.Count];
        int workers = Math.Min(ExpandMaxParallel, list.Count);
        void Work(int i)
        {
            slots[i] = cancelled?.Invoke() == true
                ? new DropExpansion(new List<DropItem>(), new List<string>())
                : ExpandOne(list[i], opt, cancelled);
        }
        if (workers <= 1)
        {
            for (int i = 0; i < list.Count; i++) Work(i);
        }
        else
        {
            Parallel.For(0, list.Count, new ParallelOptions { MaxDegreeOfParallelism = workers }, Work);
        }
        var items = new List<DropItem>();
        var logs = new List<string>();
        foreach (var slot in slots)
        {
            if (slot == null) continue;
            items.AddRange(slot.Items);
            logs.AddRange(slot.Logs);
        }
        if (cancelled?.Invoke() == true) return new DropExpansion(new List<DropItem>(), new List<string>());
        return new DropExpansion(items, logs);
    }

    private DropExpansion ExpandOne(string item, ExpandOptions opt, Func<bool>? cancelled)
    {
        var result = new DropExpansion(new List<DropItem>(), new List<string>());
        void Log(string s) => result.Logs.Add(s);
        if (cancelled?.Invoke() == true) return result;
        var strong = opt.Strong;
        var bottom = opt.Bottom;
        var path = ArchiveSniff.CleanPathText(item);
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            Log($"忽略：路径不存在 -> {path}");
            return result;
        }
        if (!Directory.Exists(path))
        {
            result.Items.Add(new DropItem(path, "archive", new List<string> { path }, null, opt.OutputDir));
            return result;
        }
        // [v3.6.3+] 统一目录写法（去掉末尾分隔符、把 / 规整为 \），否则拖入路径带尾斜杠或正斜杠时
        // 下面 dir == path 比较失败，会被误判成 into_parent，单文件外移 / 单包直铺命名就失效。
        path = NormalizeDir(path);

        var skipExts = opt.ExtractAndroid ? (IEnumerable<string>)Array.Empty<string>() : FileTypes.SkipByDefaultExts;
        var found = ArchiveSniff.CollectFolderJobs(path, includeOthers: strong || bottom, skipExts: skipExts);
        if (cancelled?.Invoke() == true) return new DropExpansion(new List<DropItem>(), new List<string>());
        // [v3.6.0+] 到底模式且未开强转：只保留压缩包 / 伪装候选（apate 伪装、含压缩包签名的合并文件），
        // 避免把文件夹里普通图片文本也全部入队；有 apate/restoreab 插件时伪装文件才能被静默解除。
        if (bottom && !strong && found.Count > 0)
        {
            found = found.Where(f => ShouldQueueInBottomMode(f)).ToList();
        }
        if (found.Count == 0)
        {
            Log($"文件夹里没有找到压缩包 -> {System.IO.Path.GetFileName(path)}");
            return result;
        }
        if (cancelled?.Invoke() == true) return new DropExpansion(new List<DropItem>(), new List<string>());
        var picked = ArchiveSniff.PickFirstVolumes(found);

        // [v3.6.6+] 落点按「分卷组/包」而非一律拖入根：
        //   1) 分卷组先经 VolumeDetect.FindVolumeGroup 按目录优先分组（同目录已完整不跨目录串组）；
        //   2) 跨目录分卷组的落点 = 该组所有卷所在目录的最长公共父目录（如 分开\1+分开\2 → 分开），
        //      不再固定回拖入根 path，避免互相覆盖或套出 样例压缩包\样例压缩包；
        //   3) 同一落点目录只有一个包/分卷组时按拖入文件夹名整理（into_root / bottom_root），
        //      同一落点有多个包时各自建同名文件夹（wrap），避免到底模式把多个包摊到一起互相覆盖。
        var batchFor = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var rootFor = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var landFor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // [v3.7.6+] 同目录只枚举一次，避免每个分卷包都 Directory.GetFiles 整目录
        var dirFilesCache = BuildDirectoryFilesCache(found);
        foreach (var member in picked)
        {
            if (cancelled?.Invoke() == true) return new DropExpansion(new List<DropItem>(), new List<string>());
            var grp = VolumeDetect.FindVolumeGroup(member, found, dirFilesCache, batchPathsVerified: true);
            batchFor[member] = grp.Count > 0 ? grp : new List<string> { member };
            var lca = CommonAncestorDir(grp.Count > 0 ? grp : new List<string> { member }, path);
            landFor[member] = lca ?? (System.IO.Path.GetDirectoryName(member) ?? path);
        }
        var tasksByLand = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var land in landFor.Values)
            tasksByLand[land] = tasksByLand.GetValueOrDefault(land) + 1;
        // [v4.0.10] 只有真正的压缩包 / 分卷 / 可解除伪装的包才参与「同落点是否多个包」判定：
        // 强转/到底模式会把文件夹里的普通图片、文本等其它文件也收进队列，旧实现把它们一起计数，
        // 导致「1 个压缩包 + 1 个封面/说明文件」被误判成同落点多包 → 压缩包降级为 wrap，
        // 到底模式的单文件规则失效（产物按压缩包名变成 1.mp4 之类的内层名）。
        var packagesByLand = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in picked)
            if (IsPackageMember(member))
            {
                var land = landFor[member];
                packagesByLand[land] = packagesByLand.GetValueOrDefault(land) + 1;
            }

        var modes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // [v4.0.10] 整个拖入文件夹只有 1 个包时，到底模式一律按「拖入文件夹名」整理（即使包在子目录里），
        // 与单包拖入文件夹的既有命名规则一致（a\sub\pack.zip → a.mp4，而不是 sub.mp4）。
        bool singlePackageInFolder = packagesByLand.Values.Sum() == 1;
        foreach (var member in picked)
        {
            var land = landFor[member];
            bool isPackage = IsPackageMember(member);
            bool singleTaskAtLand = (isPackage
                    ? packagesByLand.GetValueOrDefault(land) == 1
                    : tasksByLand[land] == 1) &&
                IsPathUnderDir(land, path);
            if (singleTaskAtLand)
            {
                rootFor[member] = bottom && isPackage && singlePackageInFolder ? path : land;
                modes[member] = bottom ? "bottom_root" : "into_root";
            }
            else
            {
                modes[member] = "wrap";
            }
        }
        var tail = bottom ? "（到底模式：解压到底，自动解除伪装）"
            : strong ? "（强转模式：非压缩文件也一并尝试）" : "";
        Log($"展开文件夹：{System.IO.Path.GetFileName(path)} → {picked.Count} 个待处理文件{tail}");
        foreach (var member in picked)
            result.Items.Add(new DropItem(member, modes[member], batchFor[member],
                rootFor.TryGetValue(member, out var rd) ? rd : null, opt.OutputDir));
        return result;
    }

    /// <summary>[v3.7.6+] 同批文件按目录只枚举一次，供 FindVolumeGroup 复用，避免 O(包数 × 目录项)。</summary>
    private static Dictionary<string, string[]> BuildDirectoryFilesCache(IEnumerable<string> files)
    {
        var cache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in files.Select(f => System.IO.Path.GetDirectoryName(f))
                     .Where(d => !string.IsNullOrEmpty(d))
                     .Select(VolumeDetect.NormalizeDirKey)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.Exists(dir)) cache[dir] = Directory.GetFiles(dir);
            }
            catch (Exception) { }
        }
        return cache;
    }

    /// <summary>[v3.6.6+] 求一组文件所在目录在 boundary 内的最长公共父目录（分卷组落点）。</summary>
    private static string CommonAncestorDir(List<string> files, string boundary)
    {
        var bound = NormalizeDir(boundary);
        var dirs = files.Select(f => System.IO.Path.GetDirectoryName(f) ?? "").ToList();
        if (dirs.Count == 0) return bound;
        var current = NormalizeDir(dirs[0]);
        while (true)
        {
            if (IsPathUnderDir(current, bound) && dirs.All(d => IsPathUnderDir(d, current)))
                return current;
            if (string.Equals(current, bound, StringComparison.OrdinalIgnoreCase)) return bound;
            var parent = System.IO.Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent)) return bound;
            current = NormalizeDir(parent);
        }
    }

    /// <summary>该文件是否属于「包」：压缩包 / 分卷 / apate 伪装 / 含压缩包签名的伪装候选。</summary>
    private static bool IsPackageMember(string file) => ShouldQueueInBottomMode(file);

    /// <summary>[v3.6.0+] 到底模式（未开强转）收集文件夹时保留的文件：压缩包 / 分卷 / apate 伪装 / 可能含压缩包的合并文件。</summary>
    private static bool ShouldQueueInBottomMode(string file)
    {
        try
        {
            if (FileTypes.ArchiveExts.Contains(System.IO.Path.GetExtension(file).ToLowerInvariant())) return true;
            if (VolumeDetect.SplitVolumeInfo(file) != null) return true;
            if (ArchiveSniff.HeaderIsArchive(file)) return true;
            if (ApateSniff.IsApateFile(file)) return true;
            // [v4.1.3/4.1.4] 后缀疑似 apate 伪装（.7z.mp4、.zip.mp4、.mp4.mp4.mp4 等）保留入队
            if (ApateSniff.IsApateSuspectedName(file)) return true;
            if (ArchiveSniff.MayContainArchive(file)) return true;
        }
        catch (Exception) { }
        return false;
    }

    // [v3.4.0+] 一个待后台预检的分卷组（同组多卷共用一行、一次校验）
    // [v3.7.6+] Epoch 记录入队时的批次代次，StopAll/Shutdown 递增后代次不符的预检结果一律丢弃
    private sealed record PrecheckJob(string Iid, string Path, string Key, string Mode, string? RootDir, long Epoch,
        string? OutputDir = null, List<string>? ForcedVolumeGroup = null, bool Merged = false,
        string? MergedInto = null);

    /// <summary>[v3.7.7+] 纯只读地计算展开 + 分卷/预检判定，全程不上 UI 线程。</summary>
    public DropPlan PrepareDropBatch(List<string> list, ExpandOptions? options = null, Func<bool>? cancelled = null)
    {
        var opt = options ?? ExpandOptionsSnapshot();
        var exp = ExpandDroppedDetailed(list, opt, cancelled);
        if (cancelled?.Invoke() == true)
            return new DropPlan(new List<DropPlanItem>(), new List<string>(), new List<string>());
        var drops = exp.Items;
        var batch = new List<string>();
        foreach (var drop in drops)
        {
            // [v3.0.5+] 把该卷的完整跨目录分卷组并入 batch（去重），确保 Processor 能拼合
            foreach (var b in drop.Batch)
                if (!batch.Contains(b, StringComparer.OrdinalIgnoreCase)) batch.Add(b);
            if (!batch.Contains(drop.Path, StringComparer.OrdinalIgnoreCase)) batch.Add(drop.Path);
        }
        var batchDirCache = BuildDirectoryFilesCache(batch);
        var items = new List<DropPlanItem>(drops.Count);
        foreach (var drop in drops)
        {
            if (cancelled?.Invoke() == true)
                return new DropPlan(new List<DropPlanItem>(), new List<string>(), new List<string>());
            var path = drop.Path;
            var part = VolumePrecheck.Parse(path);
            bool needsPrecheck = VolumePrecheck.NeedsPrecheck(path, batch, batchDirCache);
            string? precheckKey = null;
            string? group = null;
            if (part != null && needsPrecheck)
            {
                // [v4.1.6] 作用域键：不同目录各自的完整同名分卷组（正常\001+002 与 分开\1\001+分开\2\002）不再互相去重
                precheckKey = VolumePrecheck.GroupScopeKey(path, batch);
            }
            else if (needsPrecheck)
            {
                // [zip 异主干] .zip 主卷（Parse 为 null 但同批存在异主干 .zNN 分卷）：单独建作用域键
                precheckKey = VolumePrecheck.ZipMainScopeKey(path);
            }
            else
            {
                group = VolumeDetect.VolumeGroupKey(path);
                if (group != null)
                {
                    var peers = VolumeDetect.FindVolumeGroup(path, batch, batchDirCache, batchPathsVerified: true);
                    if (peers.Count < 2 || !ArchiveSniff.HeaderIsArchiveOrPrefixed(peers[0]))
                        group = null;
                    else
                        group = VolumePrecheck.ScopeKeyFromMembers(path, peers);
                }
            }
            items.Add(new DropPlanItem(drop, precheckKey, group));
        }
        var logs = new List<string>(exp.Logs);
        // [第四节 新想法 3] 自动创建 / 空路径 / 无效路径回退提示，统一随本批日志输出一次
        if (!string.IsNullOrEmpty(opt.OutputNote)) logs.Insert(0, "输出位置：" + opt.OutputNote);
        return new DropPlan(items, logs, batch, opt.Bottom);
    }

    private long SnapshotEpoch()
    {
        lock (_queueLock) return _stopEpoch;
    }

    private bool IsExpandEpochInvalid(long stopEpochValue, long expandEpochValue)
    {
        // 统一锁序：_expandLock → _queueLock
        lock (_expandLock)
        {
            lock (_queueLock)
                return _stop || _shutdown || stopEpochValue != _stopEpoch || expandEpochValue != _expandEpoch;
        }
    }

    private static Action<Action> CaptureUiPoster()
    {
        var disp = System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread);
        return disp != null ? a => disp.BeginInvoke(a) : a => a();
    }

    /// <summary>
    /// [v3.7.7+] 异步拖入入口：目录枚举、头/尾 sniff、分卷分组与 Precheck 判定全部在后台单飞任务中完成，
    /// 算好后一次性回到调用方 UI 线程入队。onAdded 在 UI 线程回调（BallWindow 用它切 busy 态）。
    /// </summary>
    public void AddPathsAsync(IEnumerable<string> paths, Action<int>? onAdded = null, Action<Action>? postToUi = null)
    {
        var list = paths.Select(ArchiveSniff.CleanPathText).Where(p => p.Length > 0).ToList();
        if (list.Count == 0) return; // 空拖入不误报 Busy、不启动展开
        if (_shutdown) return;
        var opt = ExpandOptionsSnapshot();
        var post = postToUi ?? CaptureUiPoster();
        bool start;
        lock (_expandLock)
        {
            long stopEpochValue = SnapshotEpoch(); // 锁序：_expandLock → _queueLock
            long expandEpochValue = ++_expandEpoch;
            // [v3.7.7+] 再次拖入使在途旧展开作废：只保留最新一次拖入的结果
            while (_pendingExpands.Count > 0)
            {
                var stale = _pendingExpands.Dequeue();
                try { stale.PostToUi(() => stale.OnAdded?.Invoke(0)); } catch (Exception) { }
            }
            _pendingExpands.Enqueue(new PendingExpand(
                list.ToArray(), opt, stopEpochValue, expandEpochValue, onAdded, post));
            start = !_expandRunning;
            if (start) _expandRunning = true;
        }
        if (start) Task.Run(DrainExpands);
    }

    private void DrainExpands()
    {
        while (true)
        {
            PendingExpand req;
            lock (_expandLock)
            {
                if (_pendingExpands.Count == 0) { _expandRunning = false; return; }
                req = _pendingExpands.Dequeue();
            }
            try
            {
                if (IsExpandEpochInvalid(req.StopEpochValue, req.ExpandEpochValue))
                {
                    try { req.PostToUi(() => req.OnAdded?.Invoke(0)); } catch (Exception) { }
                    continue;
                }
                UiQueue.Enqueue(new UiMessage.Expanding(true));
                DropPlan plan;
                try
                {
                    plan = PrepareDropBatch(req.Paths.ToList(), req.Options,
                        () => IsExpandEpochInvalid(req.StopEpochValue, req.ExpandEpochValue));
                }
                catch (Exception ex)
                {
                    // 展开异常不卡死：给一条恢复日志，回 UI 时按代次提交空计划
                    plan = new DropPlan(new List<DropPlanItem>(),
                        new List<string> { "展开拖入项失败：" + ex.Message }, new List<string>());
                }
                req.PostToUi(() =>
                {
                    try
                    {
                        int added = CommitDropPlan(plan, req.Paths, req.StopEpochValue, req.ExpandEpochValue);
                        req.OnAdded?.Invoke(added);
                    }
                    catch (Exception ex)
                    {
                        UiQueue.Enqueue(new UiMessage.Log("入队拖入项失败：" + ex.Message));
                        req.OnAdded?.Invoke(0);
                    }
                    finally
                    {
                        UiQueue.Enqueue(new UiMessage.Expanding(false));
                    }
                });
            }
            catch (Exception)
            {
                // PostToUi 失败（例如窗口已关闭）时保证单飞标志最终仍会复位
                UiQueue.Enqueue(new UiMessage.Expanding(false));
            }
        }
    }

    /// <summary>添加文件到主队列（同步入口，供命令行/插件产物/内部调用使用）。</summary>
    public int AddPaths(IEnumerable<string> paths)
    {
        var list = paths.Select(ArchiveSniff.CleanPathText).ToList();
        long stopEpochValue, expandEpochValue;
        lock (_expandLock)
        {
            stopEpochValue = SnapshotEpoch();
            expandEpochValue = ++_expandEpoch; // 作废在途的异步展开，避免旧结果后到覆盖
        }
        var plan = PrepareDropBatch(list, ExpandOptionsSnapshot());
        return CommitDropPlan(plan, list, stopEpochValue, expandEpochValue);
    }

    /// <summary>[v3.7.7+] 唯一写入队列的提交点：必须在 UI 线程调用，并再次核对双代次。</summary>
    private int CommitDropPlan(DropPlan plan, IReadOnlyList<string> list, long stopEpochValue, long expandEpochValue)
    {
        int added = 0;
        var jobs = new List<PrecheckJob>();
        lock (_expandLock)
        {
            lock (_queueLock)
            {
                // [v3.7.7+] 提交前再次核对代次：展开期间「终止」或再次拖入导致的旧结果一律丢弃
                if (_stop || _shutdown || stopEpochValue != _stopEpoch || expandEpochValue != _expandEpoch) return 0;
                // [v3.6.0+] 记录名字含括号的拖入文件夹：批次内成功解压后把文件夹名里的括号段删掉
                foreach (var item in list)
                    if (Directory.Exists(item)) RegisterStripFolderCandidate(item);
                // [v4.0.2+] 自定义输出模式：登记拖入文件夹，批次结束若已完全变空则清理（不留空文件夹）
                if (plan.Items.Any(i => i.Drop.OutputDir != null))
                    foreach (var item in list)
                        if (Directory.Exists(item)) RegisterEmptyFolderCandidate(item);
                if (list.Count > 0 && Settings.Data.TryGetValue("plugin_enable", out var pe) && pe is true)
                    EnsureModDir();
                foreach (var s in plan.Logs) UiQueue.Enqueue(new UiMessage.Log(s));

                bool cleared = false;
                foreach (var item in plan.Items)
                {
                    var drop = item.Drop;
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
                    if (item.PrecheckGroupKey != null)
                    {
                        var keyGroup = item.PrecheckGroupKey;
                        if (_volumeGroups.ContainsKey(keyGroup))
                        {
                            UiQueue.Enqueue(new UiMessage.Log($"忽略：同组分卷（已用 {_volumeGroups[keyGroup]}）-> {System.IO.Path.GetFileName(path)}"));
                            continue;
                        }
                        if (!cleared && Settings.Data.TryGetValue("auto_clear_on_drop", out var ac0) && ac0 is true)
                            cleared = true;
                        _activePaths.Add(key);
                        _volumeGroups[keyGroup] = System.IO.Path.GetFileName(path);
                        _volumeGroupKeyByPath[key] = keyGroup;
                        _counter++;
                        var pid = $"row{_counter}";
                        RowInfo[pid] = new RowData { Src = path, Status = "校验中" };
                        _pending++;
                        Interlocked.Increment(ref _pendingChecks);
                        var pjob = new PrecheckJob(pid, path, keyGroup, mode, drop.RootDir, _stopEpoch, drop.OutputDir);
                        _precheckJobs[pid] = pjob;
                        UiQueue.Enqueue(new UiMessage.QueueAdded(pid, path));
                        UiQueue.Enqueue(new UiMessage.Status(pid, "校验中…", "后台校验分卷完整性"));
                        jobs.Add(pjob);
                        added++;
                        continue;
                    }

                    var group = item.VolumeGroup;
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
                    if (!string.IsNullOrEmpty(drop.RootDir)) RegisterStripFolderCandidate(drop.RootDir);

                    _activePaths.Add(key);
                    if (group != null)
                    {
                        _volumeGroups[group] = System.IO.Path.GetFileName(path);
                        _volumeGroupKeyByPath[key] = group;
                    }

                    _counter++;
                    var iid = $"row{_counter}";
                    RowInfo[iid] = new RowData { Src = path };
                    _pending++;
                    _queue.Add(new WorkItem(iid, path, new List<string>(plan.Batch), mode, drop.RootDir, drop.OutputDir));
                    // [v3.0.0+] 通知 UI 建行（这是队列能显示的关键，旧版缺失）
                    UiQueue.Enqueue(new UiMessage.QueueAdded(iid, path));
                    added++;
                }
            }
        } // lock (_expandLock)

        if (jobs.Count > 0)
        {
            EnqueueBusy(true);
            StartPrecheckBatch(jobs, plan.Batch, list, plan.Items.Select(i => i.Drop.Path).ToList(), plan.BottomMode);
        }
        if (added > 0)
        {
            lock (_queueLock) Monitor.PulseAll(_queueLock);
            UiQueue.Enqueue(new UiMessage.Log(jobs.Count > 0
                ? $"已加入队列：{added} 个文件（其中 {jobs.Count} 组分卷后台校验中）"
                : $"已加入队列：{added} 个文件"));
            try { WorkStarted?.Invoke(); } catch (Exception) { }
        }
        return added;
    }

    // ---- [v3.4.0+] 分卷完整性后台预检 ----
    private void StartPrecheckBatch(List<PrecheckJob> jobs, List<string> batch, IReadOnlyList<string> dropPaths,
        IReadOnlyList<string> planItemPaths, bool bottomMode)
    {
        // [v3.7.7+] 引擎探测（注册表/文件检查）也移入后台，提交点不再占用 UI 线程
        Task.Run(() =>
        {
            var seven = EngineFactory.Find7z(Settings.Data.TryGetValue("engine_7z", out var s) ? s?.ToString() ?? "" : "");
            var bz = EngineFactory.FindBandizip(Settings.Data.TryGetValue("engine_bandizip", out var b) ? b?.ToString() ?? "" : "");
            if (CrossStemEngineOverride is { } ov) { seven = ov.Seven; bz = ov.Bandizip; }

            // [异主干配对] 仅在本次已建立预检行的同批文件内求解；候选与试拼均有上限。
            // 无外部 7z/bz 引擎时不试拼、不自动配对，仅用候选集合决定缺卷时的「纯净文件夹」提示。
            var precheckPaths = jobs.Select(j => j.Path).ToList();
            var candidates = CrossStemVolumeResolver.FindCandidateGroups(precheckPaths);
            // [zip 异主干] 追加 zip 分卷（主卷 .zip + 分卷 .zNN）的异主干候选组
            candidates.AddRange(CrossStemVolumeResolver.FindZipDiskGroups(precheckPaths));
            var pairCandidates = new HashSet<string>(candidates.SelectMany(g => g), StringComparer.OrdinalIgnoreCase);
            var candidateGroupByPath = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in candidates)
                foreach (var p in g) candidateGroupByPath[p] = g;
            bool PairCancelled()
            {
                lock (_queueLock) return _stop || _shutdown;
            }
            // [v4.2.8] 确认是分卷组但缺卷的成员 → 缺卷说明（队列行显示「分卷不完整」）
            var incompleteByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var verified = CrossStemVolumeResolver.ResolveCandidates(candidates, seven, bz, PairCancelled,
                incompleteByPath);
            var groupByPath = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in verified)
                foreach (var p in g) groupByPath[p] = g;

            // [v4.2.10] 异主干/异名分卷组配对成功后，按「合并后的整组 = 一个包」重新计算落点与模式：
            // 展开阶段跨名分卷会被当成多个独立包（同一目录多包 → wrap；跨目录各算各的 land），
            // 配对成功后若仍沿用旧落点，会在原目录里套出 1111\、25874125842\、1\ 之类的多余文件夹。
            string FullKey(string p)
            {
                try { return System.IO.Path.GetFullPath(p); }
                catch (Exception) { return p; }
            }
            var verifiedMemberKeys = new HashSet<string>(
                verified.SelectMany(g => g).Select(FullKey), StringComparer.OrdinalIgnoreCase);
            var planKeys = planItemPaths.Select(FullKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            int logicalPackages = verified.Count + planKeys.Count(k => !verifiedMemberKeys.Contains(k));
            var placementByLead = new Dictionary<string, (string Mode, string? RootDir)>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in verified)
            {
                if (g.Count == 0) continue;
                string? boundary = null;
                foreach (var d in dropPaths)
                {
                    if (!Directory.Exists(d)) continue;
                    if (!g.All(m => IsPathUnderDir(m, d))) continue;
                    if (boundary == null || d.Length > boundary.Length) boundary = d;
                }
                if (boundary == null) continue; // 直接拖入散文件：保持原有 archive 落点
                var land = CommonAncestorDir(g, boundary);
                if (string.IsNullOrEmpty(land)) continue;
                var landKey = NormalizeDir(land);
                int otherAtLand = planKeys.Count(k => !verifiedMemberKeys.Contains(k) &&
                    string.Equals(NormalizeDir(System.IO.Path.GetDirectoryName(k) ?? ""), landKey,
                        StringComparison.OrdinalIgnoreCase));
                // 同落点还有别的独立包 → 各包仍按包名 wrap，避免互相覆盖；否则整组按单包规则摊入
                // （到底模式 bottom_root；普通模式 into_root）。整个拖入只有这一个包时按拖入根摊平。
                var placement = otherAtLand > 0
                    ? ("wrap", (string?)null)
                    : bottomMode
                        ? ("bottom_root", logicalPackages == 1 ? NormalizeDir(boundary) : land)
                        : ("into_root", land);
                placementByLead[FullKey(g[0])] = placement;
            }

            string? DropRootFor(string path)
            {
                string? best = null;
                foreach (var d in dropPaths)
                {
                    if (!Directory.Exists(d)) continue;
                    if (IsPathUnderDir(path, d) && (best == null || d.Length > best.Length)) best = d;
                }
                return best;
            }

            int workers = Math.Min(PrecheckMaxParallel, jobs.Count);
            void Work(PrecheckJob job)
            {
                try
                {
                    // [v3.7.6+] 已被 StopAll/Shutdown 取消的代次直接跳过，不再做目录扫描或 7z 调用
                    bool cancelled;
                    lock (_queueLock)
                    {
                        cancelled = _stop || _shutdown || job.Epoch != _stopEpoch;
                        if (cancelled) _precheckJobs.Remove(job.Iid);
                    }
                    if (cancelled) { EndPrecheck(); return; }
                    var group = groupByPath.TryGetValue(job.Path, out var g) ? g : null;
                    if (group != null && !string.Equals(job.Path, group[0], StringComparison.OrdinalIgnoreCase))
                    {
                        FinishMergedPrecheckJob(job, group[0]);
                        return;
                    }
                    if (group != null && placementByLead.TryGetValue(FullKey(job.Path), out var placement))
                        job = job with { Mode = placement.Mode, RootDir = placement.RootDir };
                    // 已确认属于某个分卷组但该组缺卷：直接标记「分卷不完整」，不进入解压
                    if (incompleteByPath.TryGetValue(job.Path, out var incompleteDetail))
                    {
                        FinishPrecheckWithError(job, incompleteDetail);
                        return;
                    }
                    // 仅扫描该组代表卷所在目录（含有限深度子目录）+ 同批拖入文件，
                    // 不把同批其它目录扩散成扫描根，避免误捞无关目录的同名分卷
                    var pool = VolumePrecheck.BuildSearchPool(new[] { job.Path }, batch);
                    candidateGroupByPath.TryGetValue(job.Path, out var candidateGroup);
                    RunPrecheckJob(job, pool, seven, group, pairCandidates, DropRootFor(job.Path), candidateGroup);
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

    /// <summary>已并入异主干完整分卷组的成员行：不再重复解压，标记「已并入」。</summary>
    private void FinishMergedPrecheckJob(PrecheckJob job, string leadPath)
    {
        try
        {
            lock (_queueLock)
            {
                if (!AcceptPrecheck(job)) return;
                UiQueue.Enqueue(new UiMessage.Done(job.Iid,
                    new FileReport(job.Path, "skipped", $"已并入 {System.IO.Path.GetFileName(leadPath)}（分卷组完整）")
                    { StatusLabel = "已并入" }));
                ReleasePathLocked(job.Path);
            }
        }
        finally { EndPrecheck(); }
    }

    /// <summary>在 _queueLock 内调用：确认预检仍属当前批次并注销登记。</summary>
    private bool AcceptPrecheck(PrecheckJob job)
    {
        bool ok = !_stop && !_shutdown && job.Epoch == _stopEpoch;
        _precheckJobs.Remove(job.Iid);
        return ok;
    }

    /// <summary>每个预检任务恰好调用一次：计数归零且无待处理项时收尾批次。</summary>
    private void EndPrecheck()
    {
        int left = Interlocked.Decrement(ref _pendingChecks);
        bool noPending;
        lock (_queueLock) noPending = _pending <= 0;
        if (left == 0 && noPending && !_shutdown && Volatile.Read(ref _activeRuns) == 0)
            EnqueueBusy(false);
    }

    /// <summary>合并 Busy(false) 收尾：预检与工作线程可能同时满足空闲条件，避免重复消息触发两次 FinishBatch。</summary>
    private void EnqueueBusy(bool value)
    {
        lock (_queueLock)
        {
            if (value) _busyFalseQueued = false;
            else
            {
                if (_busyFalseQueued) return;
                _busyFalseQueued = true;
            }
        }
        UiQueue.Enqueue(new UiMessage.Busy(value));
    }

    private void RunPrecheckJob(PrecheckJob job, List<string> pool, string? seven,
        List<string>? forcedGroup = null, HashSet<string>? pairCandidates = null, string? dropRoot = null,
        List<string>? candidateGroup = null)
    {
        try
        {
            // [v4.2.8] 防御性兜底：被带进预检但不是分卷命名、也没被异主干配对验证为分卷（如普通 .zip），
            // 绝不报「分卷预检异常」，直接按普通文件进入解压队列。
            if (forcedGroup == null && VolumePrecheck.Parse(job.Path) == null)
            {
                lock (_queueLock)
                {
                    if (!AcceptPrecheck(job)) return;
                    _queue.Add(new WorkItem(job.Iid, job.Path, new List<string> { job.Path }, job.Mode, job.RootDir, job.OutputDir));
                    Monitor.PulseAll(_queueLock);
                    UiQueue.Enqueue(new UiMessage.Status(job.Iid, "排队中", "普通压缩包（非分卷）"));
                }
                UiQueue.Enqueue(new UiMessage.Log($"非分卷，直接解压：{System.IO.Path.GetFileName(job.Path)}"));
                return;
            }
            var result = forcedGroup == null ? VolumePrecheck.CheckGroup(job.Path, pool, seven) : null;
            // 参与异主干候选配对但试拼未通过时，孤立的 .001 不能因「自身编号从 1 起连续」被误判为完整单卷
            bool loneCandidate = forcedGroup == null && pairCandidates != null && pairCandidates.Contains(job.Path)
                && result!.Complete && result.Members.Count < 2;
            bool complete = forcedGroup != null || (result!.Complete && !loneCandidate);
            if (complete)
            {
                // 完整：复用占位行正式进入解压队列，并把补找到的同组全部分卷交给 Processor
                var rep = forcedGroup != null ? forcedGroup[0] : result!.Representative;
                var members = forcedGroup ?? result!.Members;
                string? changeTo = null;
                lock (_queueLock)
                {
                    if (!AcceptPrecheck(job)) return;
                    if (!string.Equals(rep, job.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        RowInfo[job.Iid].Src = rep;
                        changeTo = rep;
                        // [v4.1.6] 代表卷换成补找到的首卷后，作用域键映射随队列项路径一起迁移
                        try
                        {
                            var oldKey = System.IO.Path.GetFullPath(job.Path).ToLowerInvariant();
                            var newKey = System.IO.Path.GetFullPath(rep).ToLowerInvariant();
                            if (_volumeGroupKeyByPath.Remove(oldKey, out var mapped))
                                _volumeGroupKeyByPath[newKey] = mapped;
                        }
                        catch (Exception) { }
                    }
                    _queue.Add(new WorkItem(job.Iid, rep,
                        new List<string>(members), job.Mode, job.RootDir, job.OutputDir, forcedGroup));
                    Monitor.PulseAll(_queueLock);
                    UiQueue.Enqueue(new UiMessage.Status(job.Iid, "排队中", $"分卷完整：{members.Count} 卷"));
                }
                if (changeTo != null) UiQueue.Enqueue(new UiMessage.QueueSrc(job.Iid, changeTo));
                UiQueue.Enqueue(new UiMessage.Log($"分卷校验通过：{System.IO.Path.GetFileName(rep)}（{members.Count} 卷，完整）"));
            }
            else
            {
                var detail = result!.Detail;
                if (loneCandidate)
                {
                    var part = VolumePrecheck.Parse(job.Path);
                    var num = part != null ? part.Number.ToString().PadLeft(part.Width, '0') : "001";
                    var stem = part?.Stem ?? System.IO.Path.GetFileNameWithoutExtension(job.Path);
                    detail = $"分卷不完整（{stem}.{num}…）：缺少后续分卷";
                }
                var label = "分卷不完整";
                // [异主干配对] 参与候选配对但试拼失败（或无外部引擎）时：
                // 纯净文件夹（仅装同组分卷/残卷）显示「缺卷」+ 相对拖入根的文件夹名；
                // 混装其它包/文件的文件夹沿用既有「分卷不完整（...）：缺少 ...」文案。
                if (pairCandidates != null && pairCandidates.Contains(job.Path))
                {
                    var folderLabel = CrossStemVolumeResolver.RelativeFolderLabel(job.Path, dropRoot);
                    var dir = System.IO.Path.GetDirectoryName(job.Path) ?? "";
                    if (folderLabel.Length > 0 && CrossStemVolumeResolver.IsPureVolumeFolder(dir, candidateGroup!))
                    {
                        label = "缺卷";
                        detail = folderLabel;
                    }
                }
                lock (_queueLock)
                {
                    if (!AcceptPrecheck(job)) return;
                    UiQueue.Enqueue(new UiMessage.Log($"分卷不完整：{System.IO.Path.GetFileName(job.Path)} — {detail}"));
                    UiQueue.Enqueue(new UiMessage.Done(job.Iid,
                        new FileReport(job.Path, "failed", detail) { StatusLabel = label }));
                    ReleasePathLocked(job.Path);
                    _volumeGroups.Remove(job.Key);
                }
            }
        }
        catch (Exception ex)
        {
            lock (_queueLock)
            {
                if (!AcceptPrecheck(job)) return;
                UiQueue.Enqueue(new UiMessage.Done(job.Iid,
                    new FileReport(job.Path, "failed", "分卷预检异常：" + ex.Message) { StatusLabel = "分卷不完整" }));
                ReleasePathLocked(job.Path);
                _volumeGroups.Remove(job.Key);
            }
        }
        finally
        {
            EndPrecheck();
        }
    }

    private void FinishPrecheckWithError(PrecheckJob job, string detail)
    {
        lock (_queueLock)
        {
            if (AcceptPrecheck(job))
            {
                if (detail.StartsWith("分卷不完整", StringComparison.Ordinal))
                    UiQueue.Enqueue(new UiMessage.Log($"分卷不完整：{System.IO.Path.GetFileName(job.Path)} — {detail}"));
                UiQueue.Enqueue(new UiMessage.Done(job.Iid,
                    new FileReport(job.Path, "failed", detail) { StatusLabel = "分卷不完整" }));
                ReleasePathLocked(job.Path);
                _volumeGroups.Remove(job.Key);
            }
        }
        EndPrecheck();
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
        // [v4.1.6] 按入队时记录的映射精确移除作用域键（完整目录组 / 跨目录组），避免键残留挡住后续同名组
        try
        {
            var fullKey = System.IO.Path.GetFullPath(path).ToLowerInvariant();
            if (_volumeGroupKeyByPath.Remove(fullKey, out var scopedKey))
                _volumeGroups.Remove(scopedKey);
        }
        catch (Exception) { }
    }

    private void ReleasePath(string path)
    {
        lock (_queueLock) ReleasePathLocked(path);
    }

    // ---- 工作线程（不同盘并行、同盘严格串行）----

    /// <summary>工作项最终落点目录：与 SpacePrecheck 的 finalDir / Processor 的落点口径一致。
    /// 预留自定义输出目录 extract_root（若其它需求启用则优先）。</summary>
    public string ResolveFinalDir(WorkItem item)
    {
        // [第四节 新想法 3] 与输出位置落点透传对齐：同批固定落点优先，其次按当前自定义输出设置校验
        if (!string.IsNullOrEmpty(item.OutputDir)) return item.OutputDir!;
        if (!Settings.OutputOriginalDir)
        {
            var validated = SettingsStore.ValidateOutputDirText(Settings.OutputCustomDir, out _);
            if (!string.IsNullOrEmpty(validated)) return validated!;
        }
        var parent = System.IO.Path.GetDirectoryName(item.Path) ?? "";
        if (item.Mode == "bottom_root" && !string.IsNullOrEmpty(item.RootDir) && Directory.Exists(item.RootDir))
            return item.RootDir;
        return parent;
    }

    private static string DriveRootOf(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "";
        try
        {
            var full = System.IO.Path.GetFullPath(dir);
            var root = System.IO.Path.GetPathRoot(full) ?? "";
            return root.Length > 0
                ? root.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar).ToUpperInvariant()
                : "";
        }
        catch (Exception) { return ""; }
    }

    /// <summary>并发键：最终落点所在盘根；无法判定盘符时落入单一键保守串行。</summary>
    public string DriveKeyFor(WorkItem item)
    {
        if (DriveKeyOverride != null) return DriveKeyOverride(item);
        var root = DriveRootOf(ResolveFinalDir(item));
        return root.Length > 0 ? root : "\0UNKNOWN";
    }

    private void StageLocked(string driveKey, WorkItem item)
    {
        if (!_stagedByDrive.TryGetValue(driveKey, out var list))
        {
            list = new List<WorkItem>();
            _stagedByDrive[driveKey] = list;
        }
        list.Add(item);
    }

    /// <summary>为工作线程构造独占 Engine / Processor / BottomExtractor。失败则安全降级单线程。</summary>
    private bool EnsureEngine(WorkerState st)
    {
        if (st.Engine != null) return true;
        IExtractEngine engine;
        try
        {
            engine = (EngineFactoryOverride ?? EngineFactory.Build)(Settings);
        }
        catch (Exception ex)
        {
            UiQueue.Enqueue(new UiMessage.Log($"  ! 工作线程引擎初始化失败，自动降级单线程：{ex.Message}"));
            EnterSingleThreadFallback();
            if (st.Index != 0) return false;
            // 单线程降级兜底：仅主工作线程运行，复用构造期 Engine 不会跨线程共享
            engine = Engine;
        }
        Func<bool> abort = () => _stop || _pause || _shutdown;
        var proc = new Processor(engine, Settings, ThreadLog, abort,
            () => { lock (_passwordLock) return PasswordCandidates(); },
            pwd => { lock (_passwordLock) RememberPassword(pwd); },
            () => Volatile.Read(ref _activeRuns));
        st.Engine = engine;
        st.Processor = proc;
        st.BottomRunner = new BottomExtractor(proc, PluginRunner, Settings, ThreadLog, abort);
        return true;
    }

    /// <summary>领取一项：优先暂停退回项，其次同盘暂存项，最后从主队列按序取；
    /// 盘忙碌的项暂存到 _stagedByDrive 而不阻塞工作线程，保证其它盘不被饿死。</summary>
    private WorkItem? TryClaim(WorkerState st, out string driveKey, out long epoch)
    {
        driveKey = "";
        epoch = 0;
        lock (_queueLock)
        {
            if (_shutdown || _stop || _pause) return null;
            if (_singleThreadFallback && st.Index != 0) return null;

            WorkItem? item = null;
            for (int i = 0; i < _held.Count; i++)
            {
                var dk = DriveKeyFor(_held[i]);
                if (_busyDrives.Contains(dk)) continue;
                item = _held[i];
                _held.RemoveAt(i);
                driveKey = dk;
                break;
            }
            if (item == null)
            {
                foreach (var kv in _stagedByDrive)
                {
                    if (_busyDrives.Contains(kv.Key) || kv.Value.Count == 0) continue;
                    item = kv.Value[0];
                    kv.Value.RemoveAt(0);
                    if (kv.Value.Count == 0) _stagedByDrive.Remove(kv.Key);
                    driveKey = kv.Key;
                    break;
                }
            }
            while (item == null && _queue.TryTake(out var next))
            {
                var dk = DriveKeyFor(next);
                if (_busyDrives.Contains(dk))
                {
                    StageLocked(dk, next);
                    continue;
                }
                item = next;
                driveKey = dk;
            }
            if (item == null) return null;

            _busyDrives.Add(driveKey);
            epoch = Interlocked.Read(ref _stopEpoch);
            UiQueue.Enqueue(new UiMessage.Status(item.Iid, "处理中…", ""));
            if (Interlocked.Increment(ref _activeRuns) == 1)
                EnqueueBusy(true);
            return item;
        }
    }

    private void ReturnHeld(WorkItem item)
    {
        lock (_queueLock)
        {
            _held.Add(item);
            if (RowInfo.TryGetValue(item.Iid, out var info)) info.Status = "排队中";
            Monitor.PulseAll(_queueLock);
        }
        UiQueue.Enqueue(new UiMessage.Status(item.Iid, "排队中", "已中断，继续后重新处理"));
    }

    private void EmitCancelled(WorkItem item)
    {
        lock (_queueLock)
        {
            if (RowInfo.TryGetValue(item.Iid, out var info)) info.Status = "cancelled";
        }
        UiQueue.Enqueue(new UiMessage.Cancelled(item.Iid));
    }

    private void WorkerLoop(WorkerState st)
    {
        while (!_shutdown)
        {
            if (!EnsureEngine(st)) return;
            var item = TryClaim(st, out var driveKey, out var epoch);
            long pauseEpoch = Interlocked.Read(ref _pauseEpoch);
            if (item == null)
            {
                if (_shutdown || (_singleThreadFallback && st.Index != 0)) return;
                // [v4.3.0] 空闲/暂停/终止等待统一进入 Monitor.Wait（500ms 安全超时，状态变化均会 PulseAll 立即唤醒）：
                // 旧实现暂停/终止态不 Wait 会空转占 CPU，托盘后台低功耗要求空闲时不忙等
                lock (_queueLock)
                {
                    if (!_shutdown) Monitor.Wait(_queueLock, 500);
                }
                continue;
            }

            try
            {
                lock (st.CancelLock) st.ActiveEngine = st.Engine;
                FileReport report;
                bool pausedNow, stopNow;
                try
                {
                    report = Settings.BottomMode
                        ? st.BottomRunner!.Process(item.Path, item.Batch, placeMode: item.Mode,
                            extractRoot: item.RootDir, outputDir: item.OutputDir,
                            forcedVolumeGroup: item.ForcedVolumeGroup)
                        : st.Processor!.ProcessOne(item.Path, item.Batch, placeMode: item.Mode,
                            extractRoot: item.RootDir, outputDir: item.OutputDir,
                            forcedVolumeGroup: item.ForcedVolumeGroup);
                    lock (_queueLock)
                    {
                        pausedNow = (_pause || pauseEpoch != Interlocked.Read(ref _pauseEpoch)) && !_stop && !_shutdown;
                        stopNow = _stop || _shutdown || Interlocked.Read(ref _stopEpoch) != epoch;
                    }
                }
                catch (Exception ex)
                {
                    // Engine / 执行期基础设施异常：降级单线程，当前项按安全状态收尾绝不丢项
                    UiQueue.Enqueue(new UiMessage.Log($"  ! 工作线程执行异常，自动降级单线程：{ex.Message}"));
                    EnterSingleThreadFallback();
                    lock (_queueLock)
                    {
                        pausedNow = (_pause || pauseEpoch != Interlocked.Read(ref _pauseEpoch)) && !_stop && !_shutdown;
                        stopNow = _stop || _shutdown || Interlocked.Read(ref _stopEpoch) != epoch;
                    }
                    report = pausedNow ? new FileReport(item.Path, "cancelled", "已中断（暂停）")
                        : new FileReport(item.Path, "failed", "内部错误：" + ex);
                }

                if (pausedNow)
                {
                    // [暂停修复] 子进程已被中断并安全退出：当前项退回队首保持「排队中」，
                    // 不减 _pending、不发 Done/Cancelled、不记统计、不触后续整理/删包流程。
                    ReturnHeld(item);
                    continue;
                }
                if (stopNow || report.Status == "cancelled")
                {
                    // StopAll 路径：当前项按取消收尾；_stopPending 在 OnBusy(false) 中复位
                    EmitCancelled(item);
                    continue;
                }

                // [v3.7.0+] 解压成功且开启记录：先做「文件夹名 + 内部文件名」名字配对即时提醒；
                // 同时交给独立线程按「哈希 + 名字」比对本软件解压记录缓存（查明确重复后再补提醒）。
                // [v3.7.1+] 主界面「查重」开关：解压成功后额外在线程里用最终解压文件的名字 + 哈希值
                // 匹配解压记录（是否解压过），结果写队列「查重」列；开关关闭时不查重也不提醒/不生成重复.bat。
                bool enqueueHash = false;
                bool recordOn = false, dupCheckOn = false;
                string? hashOutput = null;
                if (report.Status == "success" && !string.IsNullOrEmpty(report.OutputPath))
                {
                    recordOn = Settings.HashRecordEnabled;
                    dupCheckOn = Settings.QueueDupCheckEnabled;
                    if (dupCheckOn)
                    {
                        try
                        {
                            var hint = GetNameIndex().FindHint(report.OutputPath, Settings.DupNameThreshold);
                            if (!string.IsNullOrEmpty(hint))
                            {
                                report.Detail = string.IsNullOrEmpty(report.Detail) ? hint : report.Detail + "；" + hint;
                                UiQueue.Enqueue(new UiMessage.Log("  · " + hint));
                            }
                        }
                        catch (Exception) { }
                    }
                    if (recordOn || dupCheckOn)
                    {
                        enqueueHash = true;
                        hashOutput = report.OutputPath;
                    }
                }
                // [v3.7.4] 先把 Done 入队再派哈希任务：保证 UI 先看到「成功」再收 QueueHint/QueueDupResult，
                // 避免后台线程瞬间算完导致说明列提醒被 Done 覆盖（FIFO 顺序）。
                UiQueue.Enqueue(new UiMessage.Done(item.Iid, report));
                if (enqueueHash && hashOutput != null)
                {
                    try
                    {
                        if (!_hashJobs.IsAddingCompleted)
                            _hashJobs.Add(new HashJob(item.Iid, hashOutput, recordOn, dupCheckOn));
                    }
                    catch (Exception) { }
                }
            }
            finally
            {
                lock (st.CancelLock) st.ActiveEngine = null;
                lock (_queueLock)
                {
                    _busyDrives.Remove(driveKey);
                    Monitor.PulseAll(_queueLock);
                }
                if (Interlocked.Decrement(ref _activeRuns) == 0)
                    EnqueueBusy(false);
            }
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
            Stats[report.Status] = Stats.GetValueOrDefault(report.Status) + 1;
            _batchCounts[report.Status] = _batchCounts.GetValueOrDefault(report.Status) + 1;
            if (report.Status == "success")
            {
                _batchHadSuccess = true;
                _refreshFolders.Add(System.IO.Path.GetDirectoryName(report.Path) ?? "");
            }
            if (RowInfo.TryGetValue(iid, out var info))
            {
                info.Status = report.Status;
                info.Output = report.OutputPath;
            }
        }
        if (report.Status == "success")
        {
            Logger.WriteSuccess(System.IO.Path.GetFileName(report.Path));
            if (AutoRefreshMode() == 1)
                ShellInterop.RefreshExplorer(System.IO.Path.GetDirectoryName(report.Path));
            MarkStripFolderSuccess(report.Path, report.OutputPath);
        }
        CheckIdleAfterDone();
    }

    public void OnCancelled(string iid)
    {
        lock (_queueLock)
        {
            if (RowInfo.TryGetValue(iid, out var info)) info.Status = "cancelled";
            _pending = Math.Max(0, _pending - 1);
            Stats["cancelled"] = Stats.GetValueOrDefault("cancelled") + 1;
            _batchCounts["cancelled"] = _batchCounts.GetValueOrDefault("cancelled") + 1;
        }
        CheckIdleAfterDone();
    }

    /// <summary>预检全部失败时 EndPrecheck 可能早于 UI 处理最后一条 Done，此处兜底收尾 Busy(false)。</summary>
    private void CheckIdleAfterDone()
    {
        bool idle;
        lock (_queueLock)
            idle = _pending <= 0 && Volatile.Read(ref _pendingChecks) == 0 &&
                   Volatile.Read(ref _activeRuns) == 0 && !_shutdown;
        if (idle) EnqueueBusy(false);
    }

    public void OnBusy(bool busy)
    {
        Busy = busy;
        if (!busy)
        {
            bool noPending;
            List<string>? folders = null;
            lock (_queueLock)
            {
                if (_stopPending)
                {
                    _stopPending = false;
                    _stop = false;
                    Monitor.PulseAll(_queueLock);
                }
                noPending = _pending <= 0;
                if (noPending && _batchHadSuccess)
                {
                    folders = _refreshFolders.ToList();
                    _refreshFolders.Clear();
                    _batchHadSuccess = false;
                }
            }
            if (noPending)
            {
                if (folders != null && AutoRefreshMode() == 2)
                    foreach (var folder in folders) ShellInterop.RefreshExplorer(folder);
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
        // [v4.0.2+] 自定义输出模式：先清理已完全变空的原拖入文件夹（避免留下空文件夹）
        TryRemoveEmptyDroppedFolders();
        // [v3.6.0+] 批次结束：把成功过的含括号拖入文件夹改名去掉括号（需先于批次结束回调，保证队列路径已同步）
        TryStripBracketFolders();
        // [v3.2.5+] 旧实现 `var counts = _batchCounts;` 是引用别名（同一字典），
        // 紧接着清零 _batchCounts 把 counts 也清成全 0 → success/failed/mixed 判定永远走 failed，
        // 表现就是「成功后悬浮球仍红叉/标题栏仍红」。改为快照拷贝，清零后判定读的是本批真实计数。
        Dictionary<string, int> counts;
        lock (_queueLock)
        {
            counts = new Dictionary<string, int>(_batchCounts);
            _batchCounts["success"] = 0;
            _batchCounts["skipped"] = 0;
            _batchCounts["failed"] = 0;
            _batchCounts["cancelled"] = 0;
        }
        int total = counts.Values.Sum();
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

    // ---- [v3.6.0+] 文件夹名去掉括号（成功解压后删除文件夹名里的 () 段） ----

    private static string NormalizeDir(string dir)
    {
        try
        {
            return System.IO.Path.GetFullPath(dir).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return dir.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }
    }

    private static bool IsPathUnderDir(string? path, string dir)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch (Exception) { return false; }
        var root = NormalizeDir(dir);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return true;
        return full.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(root + System.IO.Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string RebasePath(string path, string oldDir, string newDir)
    {
        var root = NormalizeDir(oldDir);
        var full = System.IO.Path.GetFullPath(path);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return newDir;
        if (full.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return System.IO.Path.Combine(newDir, full[(root.Length + 1)..]);
        if (full.StartsWith(root + System.IO.Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return System.IO.Path.Combine(newDir, full[(root.Length + 1)..]);
        return path;
    }

    private void RegisterStripFolderCandidate(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        string full;
        try { full = NormalizeDir(dir); }
        catch (Exception) { return; }
        var name = System.IO.Path.GetFileName(full);
        if (name.Length == 0) return;
        var stripped = FileOps.StripPasswordBrackets(name);
        if (stripped.Length == 0 || string.Equals(stripped, name, StringComparison.Ordinal)) return;
        lock (_stripLock) _stripFolderCandidates.Add(full);
    }

    private void RegisterEmptyFolderCandidate(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        try
        {
            var full = NormalizeDir(dir);
            if (System.IO.Path.GetFileName(full).Length == 0) return;
            lock (_stripLock) _emptyFolderCandidates.Add(full);
        }
        catch (Exception) { }
    }

    private void MarkStripFolderSuccess(string? sourcePath, string? outputPath)
    {
        lock (_stripLock)
        {
            foreach (var dir in _stripFolderCandidates)
            {
                if (IsPathUnderDir(sourcePath, dir) || IsPathUnderDir(outputPath, dir))
                    _stripFolderSuccess.Add(dir);
            }
            foreach (var dir in _emptyFolderCandidates)
            {
                if (IsPathUnderDir(sourcePath, dir) || IsPathUnderDir(outputPath, dir))
                    _emptyFolderSuccess.Add(dir);
            }
        }
    }

    /// <summary>[v4.0.2+] 批次结束：自定义输出模式下，删除已成功且完全变空的原拖入文件夹。</summary>
    private void TryRemoveEmptyDroppedFolders()
    {
        List<string> candidates;
        HashSet<string> success;
        lock (_stripLock)
        {
            if (_emptyFolderCandidates.Count == 0) return;
            candidates = _emptyFolderCandidates.ToList();
            success = new HashSet<string>(_emptyFolderSuccess, StringComparer.OrdinalIgnoreCase);
            _emptyFolderCandidates.Clear();
            _emptyFolderSuccess.Clear();
        }

        foreach (var dirRaw in candidates)
        {
            if (!success.Contains(dirRaw)) continue;
            var dir = NormalizeDir(dirRaw);
            if (!Directory.Exists(dir)) continue;
            // [v4.0.3+] 输出目录恰好等于拖入文件夹时绝不清理它（空包/全过滤场景下它本身就是用户指定的输出目录）
            var outNote = "";
            var outDir = Settings.ResolveOutputDir(out outNote);
            if (!string.IsNullOrEmpty(outDir))
            {
                try
                {
                    var outFull = NormalizeDir(outDir!);
                    if (string.Equals(dir, outFull, StringComparison.OrdinalIgnoreCase)) continue;
                }
                catch (Exception) { }
            }
            bool active;
            lock (_queueLock) active = _activePaths.Any(k => IsPathUnderDir(k, dir));
            if (active) continue;
            try
            {
                // 只删确认完全为空的目录，避免误删用户原有的其它文件或子目录
                if (Directory.EnumerateFileSystemEntries(dir).Any()) continue;
                var recycle = Settings.Data.TryGetValue("recycle_bin", out var rb) && rb is true;
                var err = ShellInterop.DeleteFile(dir, recycle);
                if (err.Length > 0)
                {
                    UiQueue.Enqueue(new UiMessage.Log($"  · 删除空拖入文件夹失败：{System.IO.Path.GetFileName(dir)}（{err}）"));
                    continue;
                }
                UiQueue.Enqueue(new UiMessage.Log($"  · 已清理变空的拖入文件夹：{System.IO.Path.GetFileName(dir)}"));
                ShellInterop.RefreshExplorer(System.IO.Path.GetDirectoryName(dir) ?? "");
            }
            catch (Exception ex)
            {
                UiQueue.Enqueue(new UiMessage.Log($"  · 删除空拖入文件夹失败：{System.IO.Path.GetFileName(dir)}（{ex.Message}）"));
            }
        }
    }

    private void TryStripBracketFolders()
    {
        List<string> candidates;
        HashSet<string> success;
        lock (_stripLock)
        {
            if (_stripFolderCandidates.Count == 0) return;
            candidates = _stripFolderCandidates.ToList();
            success = new HashSet<string>(_stripFolderSuccess, StringComparer.OrdinalIgnoreCase);
            _stripFolderCandidates.Clear();
            _stripFolderSuccess.Clear();
        }

        foreach (var dirRaw in candidates)
        {
            if (!success.Contains(dirRaw)) continue;
            var dir = NormalizeDir(dirRaw);
            if (!Directory.Exists(dir)) continue;

            // 还有其它队列项位于该文件夹下时不急着改（通常此时已无，留作保险）
            bool active;
            lock (_queueLock) active = _activePaths.Any(k => IsPathUnderDir(k, dir));
            if (active) continue;

            var name = System.IO.Path.GetFileName(dir);
            var stripped = FileOps.StripPasswordBrackets(name);
            if (stripped.Length == 0 || string.Equals(stripped, name, StringComparison.Ordinal)) continue;
            var parent = System.IO.Path.GetDirectoryName(dir) ?? "";
            if (parent.Length == 0) continue;
            var target = System.IO.Path.Combine(parent, stripped);
            if (File.Exists(target) || Directory.Exists(target))
            {
                UiQueue.Enqueue(new UiMessage.Log($"  · 文件夹名去掉括号跳过：{name}（已存在同名 {stripped}）"));
                continue;
            }
            try
            {
                Directory.Move(dir, target);
                UiQueue.Enqueue(new UiMessage.Log($"  · 已识别并删除文件夹名中的括号：{name} → {stripped}"));
                UpdateRowsAfterFolderRename(dir, target);
            }
            catch (Exception ex)
            {
                UiQueue.Enqueue(new UiMessage.Log($"  ! 文件夹名去掉括号失败：{name}（{ex.Message}）"));
            }
        }
    }

    private void UpdateRowsAfterFolderRename(string oldDir, string newDir)
    {
        List<KeyValuePair<string, RowData>> rows;
        lock (_queueLock) rows = RowInfo.ToList();
        foreach (var (iid, info) in rows)
        {
            string? newSrc = null, newOutput = null;
            if (!string.IsNullOrEmpty(info.Src) && IsPathUnderDir(info.Src, oldDir))
            {
                newSrc = RebasePath(info.Src, oldDir, newDir);
                info.Src = newSrc;
            }
            if (!string.IsNullOrEmpty(info.Output) && IsPathUnderDir(info.Output, oldDir))
            {
                newOutput = RebasePath(info.Output, oldDir, newDir);
                info.Output = newOutput;
            }
            if (newSrc != null || newOutput != null)
                UiQueue.Enqueue(new UiMessage.QueuePathUpdated(iid, newSrc, newOutput));
        }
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
        List<KeyValuePair<string, RowData>> rows;
        lock (_queueLock) rows = RowInfo.ToList();
        foreach (var (iid, info) in rows)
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
