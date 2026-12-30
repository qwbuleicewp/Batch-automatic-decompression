
namespace AutoUnzip.Kernel;

/// <summary>单个文件从"判断 → 试密码 → 解压 → 合并 → 删源"的完整流程（对应 Processor）。</summary>
public class Processor
{
    private readonly IExtractEngine _engine;
    private readonly SettingsStore _settings;
    private readonly Action<string> _log;
    private readonly Func<bool> _abort;
    private readonly Func<List<string>> _passwordProvider;
    private readonly Action<string>? _onPasswordSuccess;
    // [新想法1] 当前在跑的批量解压任务数（由 AppController 注入）；并行试解按此缩减线程预算
    private readonly Func<int>? _activeTasksProvider;
    // [新想法1] 并行度测试覆盖（仅验证工程使用；正常为 null，跟随设置与 CPU）
    private readonly int? _parallelLimitOverride;
    // [新想法1] 在途并行试解引擎登记：暂停/终止/关闭时立即 Kill 全部子进程
    private readonly object _activeLock = new();
    private readonly List<IExtractEngine> _activeTrialEngines = new();

    public string? LastOutput { get; private set; }
    /// <summary>最近一次处理是否走了「运行内存加速（Ring Buffer）」路径（诊断/验证用）。</summary>
    public bool LastUsedMemoryAccel { get; private set; }

    // [暂停修复] 引擎返回中断标记或 _abort() 为真时置位：停止试密码/降级/落点，绝不删原包
    private volatile bool _cancelled;
    private bool Aborted => _cancelled || _abort();
    private static FileReport CancelledReport(string path) => new(path, "cancelled", "已中断（暂停）");

    // 最近一次解压尝试的记录，供「坏包结果.txt」使用
    private List<string> _lastTried = new();
    private string _lastMatched = "";
    private string _lastReason = "";
    private List<string> _namePasswords = new();

    public Processor(IExtractEngine engine, SettingsStore settings, Action<string> log,
        Func<bool> abort, Func<List<string>> passwordProvider,
        Action<string>? onPasswordSuccess = null,
        Func<int>? activeTasksProvider = null,
        int? parallelLimitOverride = null)
    {
        _engine = engine;
        _settings = settings;
        _log = log;
        _abort = abort;
        _passwordProvider = passwordProvider;
        _onPasswordSuccess = onPasswordSuccess;
        _activeTasksProvider = activeTasksProvider;
        _parallelLimitOverride = parallelLimitOverride;
    }

    /// <summary>
    /// [新想法1] 立即中断主引擎与所有在途并行试解引擎（暂停 / StopAll / Shutdown 共用）。
    /// 绝不等待当前密码跑完；CliEngine 的取消代次把结果标为 CancelledMarker。
    /// </summary>
    public void CancelActive()
    {
        List<IExtractEngine> snapshot;
        lock (_activeLock) snapshot = new List<IExtractEngine>(_activeTrialEngines);
        foreach (var eng in snapshot)
        {
            try { eng.Cancel(); } catch (Exception) { }
        }
        try { _engine.Cancel(); } catch (Exception) { }
    }

    private void RegisterTrialEngine(IExtractEngine eng)
    {
        lock (_activeLock) _activeTrialEngines.Add(eng);
    }

    private void UnregisterTrialEngine(IExtractEngine eng)
    {
        lock (_activeLock) _activeTrialEngines.Remove(eng);
    }

    // [v4.0.0 自适应快速碰撞密码] 按实时空余物理内存 + CPU + 在跑任务数 + 解压后总大小计算并发度。
    // 解压后大小未知时传 0（不按大小限流）；内存查询失败由 AdaptiveParallel.Resolve 保守处理。
    // [v4.0.10] memAccelActive 表示本条是否真的走内存加速：只有内存加速实际生效时才按解压后大小压并发，
    // 避免 7z/RAR/加密包等走不到内存加速的格式被“开”误限流（与关闭时行为一致）。
    private AdaptiveParallelPlan ResolveParallelDegree(double uncompressedSizeMB, bool memAccelActive)
    {
        int configured = _parallelLimitOverride.HasValue
            ? Math.Clamp(_parallelLimitOverride.Value, 1, AdaptiveParallel.MaxDegree)
            : _settings.PasswordParallel;
        int activeTasks = Math.Max(1, _activeTasksProvider?.Invoke() ?? 1);
        return AdaptiveParallel.Resolve(configured, activeTasks, memAccelActive, uncompressedSizeMB);
    }

    /// <summary>
    /// [v4.1.2] 校验模式（只验密码不落盘）的并发度：轻量 CPU 任务，按 CPU 核数自适应（保留 2 核给系统/主程序，
    /// 上限 8 路：12 核 → 8 路），并扣除在跑批量任务数；可用物理内存 &lt; 1GB 时强制 1 路。
    /// 不再受外部引擎整包试解用的 password_parallel（默认 2、上限 4）限制。
    /// </summary>
    private int ResolveVerifyDegree()
    {
        if (!_settings.PasswordParallelEnabled) return 1;
        int activeTasks = Math.Max(1, _activeTasksProvider?.Invoke() ?? 1);
        int cpuCap = Math.Clamp(Environment.ProcessorCount - 2, 1, AdaptiveParallel.VerifyMaxDegree);
        int degree = Math.Max(1, cpuCap - (activeTasks - 1));
        if (_parallelLimitOverride.HasValue)
            degree = Math.Min(degree, Math.Clamp(_parallelLimitOverride.Value, 1, AdaptiveParallel.VerifyMaxDegree));
        try
        {
            var avail = MemoryStatus.AvailablePhysicalMemoryBytes();
            if (avail.HasValue && avail.Value > 0 && avail.Value < 1024L * 1024 * 1024) degree = 1;
        }
        catch (Exception) { degree = 1; }
        return Math.Max(1, degree);
    }

    /// <summary>输出自适应并发度决策明细，便于用户核对限流原因。</summary>
    private void LogParallelDecision(AdaptiveParallelPlan plan, string prefix, string memAccelLabel)
    {
        _log($"{prefix}并发上限 {plan.Degree}（CPU {Environment.ProcessorCount} 核 / 设置 {plan.Configured} / " +
             $"可用内存 {plan.AvailMB:0.#} MB / 预算 {plan.MemBudgetMB:0.#} MB / " +
             $"解压后约 {plan.UncompressedSizeMB:0.#} MB / 内存加速：{memAccelLabel} / " +
             $"在跑任务 {plan.ActiveTasks} / 限流：{plan.LimitReason}）");
    }

    public FileReport ProcessOne(string path, IEnumerable<string>? batchPaths = null, string placeMode = "archive",
        string? extractRoot = null, string? outputDir = null, string? customTargetDir = null,
        List<string>? forcedVolumeGroup = null)
    {
        _lastTried = new List<string>();
        _lastMatched = "";
        _lastReason = "";
        _cancelled = false;
        LastUsedMemoryAccel = false;
        if (Aborted) return CancelledReport(path);
        // [v3.0.0+] 移除坏包结果 txt 生成：失败信息只在队列/日志显示，不再在包旁写「包名结果.txt」
        return ProcessOneImpl(path, batchPaths, placeMode, extractRoot, outputDir, customTargetDir, forcedVolumeGroup);
    }

    private FileReport ProcessOneImpl(string path, IEnumerable<string>? batchPaths, string placeMode,
        string? extractRoot, string? outputDir, string? customTargetDir, List<string>? forcedVolumeGroup = null)
    {
        try
        {
            if (!File.Exists(path))
            {
                _log($"  · 跳过：文件不存在 -> {path}");
                return new FileReport(path, "skipped", "文件不存在");
            }

            var suffix = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (FileTypes.SkipByDefaultExts.Contains(suffix) && !_settings.ExtractAndroid)
            {
                _log($"  · 安卓安装包 / 驱动（{suffix}），默认跳过（设置里勾选「解压安装包」可放开）");
                return new FileReport(path, "skipped", "安卓安装包/驱动（默认跳过）");
            }

            var size = ArchiveSniff.HumanSize(new FileInfo(path).Length);
            _log($"■ {System.IO.Path.GetFileName(path)}  ({size})");

            // 1) 先找分卷组证据（异主干试拼已验证的组显式透传，避免退回按同 stem 过滤而漏组）
            var group = forcedVolumeGroup != null && forcedVolumeGroup.Count > 0
                ? forcedVolumeGroup
                : VolumeDetect.FindVolumeGroup(path, batchPaths);
            if (group.Count > 0)
            {
                var first = group[0];
                _log($"  · 识别为分卷组：{group.Count} 卷，首卷 {System.IO.Path.GetFileName(first)}");
                if (!ArchiveSniff.HeaderIsArchive(first))
                {
                    // [zip 异主干] forcedGroup 首卷是 zip 主卷时直接走分卷改名解压（zip 分卷主卷文件头可能非 PK）
                    if (forcedVolumeGroup != null && VolumePrecheck.ParseZipMain(first) != null)
                    {
                        var zipReport = ProcessVolumeGroup(group, path, placeMode, extractRoot, outputDir, customTargetDir);
                        if (Aborted) return CancelledReport(path);
                        if (zipReport.Status == "success") return zipReport;
                        if (zipReport.StatusLabel == SpacePrecheck.FailStatusLabel) return zipReport;
                        _log("  · 按 zip 分卷解压未成功，改按单个文件尝试");
                    }
                    else
                    {
                        // [v4.2.0] 首卷头不是压缩格式：先按字节定位器找前缀伪装（copy /b a.mp4+b.7z.001）
                        var locFirst = PrefixStripLocator.Inspect(first);
                        if (locFirst.Matched && locFirst.Offset > 0)
                        {
                            _log($"  · 首卷前缀伪装：{locFirst.Reason}");
                            var prefixedReport = ProcessPrefixedVolumeGroup(group, path, locFirst, placeMode,
                                extractRoot, outputDir, customTargetDir);
                            if (Aborted) return CancelledReport(path);
                            if (prefixedReport.Status == "success") return prefixedReport;
                            if (prefixedReport.StatusLabel == SpacePrecheck.FailStatusLabel) return prefixedReport;
                            _log("  · 按前缀分卷解压未成功，改按单个文件尝试");
                        }
                        else
                        {
                            _log("  · 首卷文件头不是压缩格式，不是有效分卷");
                        }
                    }
                }
                else
                {
                    var report = ProcessVolumeGroup(group, path, placeMode, extractRoot, outputDir, customTargetDir);
                    if (Aborted) return CancelledReport(path);
                    if (report.Status == "success") return report;
                    // [v3.7.7+] 空间预检已明确判失败：不再按单个文件重复尝试，直接保留分卷原名与失败原因
                    if (report.StatusLabel == SpacePrecheck.FailStatusLabel) return report;
                    _log("  · 按分卷解压未成功，改按单个文件尝试");
                }
            }
            if (Aborted) return CancelledReport(path);

            // 2) 按单个文件尝试
            var target = VolumeDetect.ResolveArchivePath(path);
            if (target != path)
                _log($"  · 解析到主卷：{System.IO.Path.GetFileName(target)}");
            if (ArchiveSniff.IsProbablyArchive(target))
            {
                var report = ProcessArchive(target, path, placeMode, extractRoot, outputDir, customTargetDir);
                if (Aborted) return CancelledReport(path);
                if (report.Status == "success") return report;
                if (report.StatusLabel == SpacePrecheck.FailStatusLabel) return report;
                // [v4.2.0] 后缀像压缩包但直接解失败：若字节定位发现前缀伪装（L>0），用去前缀副本再试一次
                var locA = PrefixStripLocator.Inspect(target);
                if (locA.Matched && locA.Offset > 0)
                {
                    var located = ProcessLocated(target, path, locA, placeMode, extractRoot, outputDir, customTargetDir);
                    if (Aborted) return CancelledReport(path);
                    if (located.Status == "success") return located;
                    if (located.StatusLabel == SpacePrecheck.FailStatusLabel) return located;
                    return located;
                }
                return report;
            }
            if (Aborted) return CancelledReport(path);

            // 3) 非标准后缀 / 无后缀 / 前缀伪装：默认正常模式也按字节定位（L=0 后缀错/丢；L>0 copy /b 前缀）
            if (!_settings.StrongMode)
            {
                var locN = PrefixStripLocator.Inspect(target);
                if (locN.Matched)
                {
                    var located = ProcessLocated(target, path, locN, placeMode, extractRoot, outputDir, customTargetDir);
                    if (Aborted) return CancelledReport(path);
                    return located;
                }
                _log("  · 跳过：不是可解压文件（强转模式未开启）");
                return new FileReport(path, "skipped", "非压缩文件，强转模式未开启");
            }

            return ProcessStrong(path, placeMode, extractRoot, outputDir, customTargetDir);
        }
        catch (Exception ex)
        {
            _log("  ! 处理异常：\n" + ex);
            return new FileReport(path, "failed", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private FileReport ProcessVolumeGroup(List<string> group, string display, string placeMode,
        string? extractRoot = null, string? outputDir = null, string? customTargetDir = null)
    {
        if (Aborted) return CancelledReport(display);
        if (group.Count == 0) return new FileReport(display, "failed", "空分卷组");

        var firstInfo = VolumeDetect.SplitVolumeInfo(group[0]);
        var stemText = firstInfo?.stem ?? System.IO.Path.GetFileNameWithoutExtension(group[0]);
        // [v3.0.6+] 跨文件夹分卷：拼合与落点用拖入根（extractRoot），避免产物套在首卷子文件夹里
        var folder = !string.IsNullOrEmpty(extractRoot) && Directory.Exists(extractRoot)
            ? extractRoot
            : System.IO.Path.GetDirectoryName(group[0]) ?? "";
        var renamed = new List<(string renamed, string original)>();
        // [v3.2.6+] 跨文件夹分卷：记录各分卷的原始父目录（拼合时 File.Move 到 folder，
        // 成功后源子目录会变空）。仅清理「分卷确实被移走且已空」的源目录，不碰 folder 本身。
        var sourceDirs = group
            .Select(g => System.IO.Path.GetDirectoryName(g) ?? "")
            .Where(d => d.Length > 0 && !string.Equals(d, folder, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        bool succeeded = false;

        try
        {
            var prepared = new List<(string tmp, string original, string stdName)>();
            int counter = 0;
            foreach (var member in group)
            {
                counter++;
                // [zip 异主干] zip 分卷组按统一主干命名（主卷 .zip / 分卷 .zNN）；其余走数字分卷命名
                var zipStd = VolumePrecheck.ZipVolumeStdName(member, stemText);
                string stdName;
                if (zipStd != null)
                {
                    stdName = zipStd;
                }
                else
                {
                    var info = VolumeDetect.SplitVolumeInfo(member);
                    var number = info?.number ?? counter.ToString().PadLeft(3, '0');
                    var width = number.Length;
                    stdName = $"{stemText}.{int.Parse(number).ToString().PadLeft(width, '0')}";
                }
                var tmpName = $"{stdName}.__tmp{FileOps.NextStageCounter()}";
                var tmpPath = System.IO.Path.Combine(folder, tmpName);
                File.Move(member, tmpPath);
                renamed.Add((tmpPath, member));
                prepared.Add((tmpPath, member, stdName));
            }

            var finalPaths = new List<string>();
            foreach (var (tmpPath, original, stdName) in prepared)
            {
                var final = System.IO.Path.Combine(folder, stdName);
                File.Move(tmpPath, final);
                finalPaths.Add(final);
                renamed.RemoveAll(r => r.renamed == tmpPath);
                renamed.Add((final, original));
            }

            var report = ProcessArchive(finalPaths[0], display, placeMode, extractRoot, outputDir, customTargetDir);
            // 中断时 finally 负责把分卷改回原名，不进入后续落点/删包
            succeeded = !Aborted && report.Status == "success";
            return Aborted ? CancelledReport(display) : report;
        }
        catch (Exception ex)
        {
            return new FileReport(display, "failed", $"分卷改名失败：{ex.Message}");
        }
        finally
        {
            for (int i = renamed.Count - 1; i >= 0; i--)
            {
                var (renamedPath, original) = renamed[i];
                if (File.Exists(renamedPath) && !File.Exists(original))
                {
                    try { File.Move(renamedPath, original); }
                    catch (Exception) { }
                }
            }
            // [v3.2.6+] 成功后清理被搬空的源子目录（非空则 Directory.Delete 抛异常被吞，绝不误删其它文件）。
            // 放在 finally 末尾、移回逻辑之后：失败路径上面已把分卷移回原目录（非空），这里删不掉是预期行为。
            if (succeeded)
                foreach (var dir in sourceDirs)
                {
                    try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
                    catch (Exception) { }
                }
        }
    }

    private FileReport ProcessArchive(string archive, string display, string placeMode,
        string? extractRoot = null, string? outputDir = null, string? customTargetDir = null)
    {
        var (ok, _, detail) = ExtractAndFinish(archive, placeMode, System.IO.Path.GetFileName(display),
            System.IO.Path.GetFileName(display), null, extractRoot, outputDir, out var statusLabel, customTargetDir);
        if (Aborted) return CancelledReport(display);
        if (ok)
            return new FileReport(display, "success", detail, LastOutput, _lastMatched);
        _log($"  · 跳过该文件：{detail}");
        return new FileReport(display, "failed", detail) { StatusLabel = statusLabel };
    }

    private FileReport ProcessStrong(string path, string placeMode, string? extractRoot = null, string? outputDir = null,
        string? customTargetDir = null)
    {
        if (Aborted) return CancelledReport(path);
        // [v4.2.0] 强转一次结构定位 → 生成 [L:] 副本并补真实后缀 → 走现有 ExtractAndFinish
        var loc = PrefixStripLocator.Inspect(path);
        if (loc.Matched)
        {
            _log($"  · 强转模式结构定位：{loc.Reason}");
            return ProcessLocated(path, path, loc, placeMode, extractRoot, outputDir, customTargetDir);
        }
        // [v4.2.3] 结构定位未命中：排除 apate/restoreab 伪装后，追加 .zip/.rar/.7z 后缀逐一碰撞解压（兜底）。
        // 简易拼接（copy /b）与后缀错/丢的压缩包已由上面的结构定位命中，走不到这里。
        if (LooksLikeApateOrRestoreab(path))
        {
            _log("  · 强转模式：识别为 apate/restoreab 伪装（非压缩包），加后缀碰撞不适用，跳过");
            return new FileReport(path, "skipped", "apate/restoreab 伪装（需到底模式/插件解除）");
        }
        // [v4.2.4] 内容本身是明确的非压缩格式（视频/图片/PDF/文本/程序等）：不是「后缀丢了的压缩包」，
        // 不再复制整个大文件做 3 次后缀碰撞（几百 MB 的视频会白复制 3 份且必然失败）。
        var headKind = PeekHeadKind(path);
        if (headKind.Length > 0 && !IsArchiveHeadKind(headKind))
        {
            _log($"  · 强转模式：内容为 {headKind}（非压缩格式），加后缀碰撞不适用，跳过");
            return new FileReport(path, "skipped", $"不是压缩包（内容为 {headKind}）");
        }
        // [v4.2.6] 只复制一次源文件到无后缀临时副本，后续每个后缀仅 File.Move 改名复用，避免大文件重复复制。
        var parent = System.IO.Path.GetDirectoryName(path) ?? "";
        var baseCopy = System.IO.Path.Combine(parent, $".__auto_unzip_suffix_{Guid.NewGuid():N}");
        try
        {
            try
            {
                File.Copy(path, baseCopy, overwrite: false);
            }
            catch (Exception ex)
            {
                _log($"  ! 复制源文件用于加后缀碰撞失败：{ex.Message}");
                return new FileReport(path, "failed", $"复制源文件失败：{ex.Message}");
            }
            foreach (var ext in FileTypes.StrongSuffixes)
            {
                if (Aborted) return CancelledReport(path);
                var report = TrySuffixCollision(path, path, baseCopy, ext, placeMode, extractRoot, outputDir, customTargetDir);
                if (report.Status == "success") return report;
            }
            _log("  · 强转模式：结构定位与加后缀碰撞（.zip/.rar/.7z）均未命中，跳过");
            return new FileReport(path, "skipped", "不是压缩包（结构定位与加后缀碰撞均未命中）");
        }
        finally
        {
            // [v4.2.6] 兜底：无论成功/失败/取消/异常，若无后缀临时副本仍存在则清理，避免泄漏。
            if (File.Exists(baseCopy)) TryDeleteFile(baseCopy);
        }
    }

    /// <summary>
    /// [v4.2.0] 结构定位解压：把 source 的 [L:] 流式写到同目录临时副本（补真实后缀），
    /// 交给现有 ExtractAndFinish；原文件全程只读。成功则按设置删除伪装源文件（回收站/彻底删），
    /// 失败/取消/警告保留时只删临时副本，原文件原名原样保留。
    /// </summary>
    private FileReport ProcessLocated(string source, string display, PrefixStripResult loc, string placeMode,
        string? extractRoot = null, string? outputDir = null, string? customTargetDir = null)
    {
        if (Aborted) return CancelledReport(display);
        var parent = System.IO.Path.GetDirectoryName(source) ?? "";
        var realExt = FileTypes.KindExt.TryGetValue(loc.Kind, out var ext) ? ext : "." + loc.Kind;
        var copy = System.IO.Path.Combine(parent, $".__auto_unzip_locate_{Guid.NewGuid():N}{realExt}");
        try
        {
            _log($"  · 结构定位：{loc.Reason}");
            if (!PrefixStripLocator.WriteBody(source, loc.Offset, copy, () => Aborted, out var writeErr))
            {
                if (Aborted) return CancelledReport(display);
                _log($"  ! 生成定位副本失败：{writeErr}");
                return new FileReport(display, "failed", "生成定位副本失败：" + writeErr);
            }
            var displayName = System.IO.Path.GetFileName(display);
            var stem = FileOps.RestoredArchiveStem(display);
            if (stem.Length == 0) stem = FileOps.StripPasswordBrackets(System.IO.Path.GetFileNameWithoutExtension(display));
            var (ok, warning, detail) = ExtractAndFinish(copy, placeMode, displayName, displayName, stem,
                extractRoot, outputDir, out var statusLabel, customTargetDir, new[] { source });
            if (Aborted)
            {
                TryDeleteFile(copy);
                return CancelledReport(display);
            }
            if (!ok)
            {
                TryDeleteFile(copy);
                _log($"  · 结构定位解压未成功：{detail}");
                return new FileReport(display, "failed", detail) { StatusLabel = statusLabel };
            }
            bool keepArchive = warning && _settings.KeepOnWarning;
            if (keepArchive)
            {
                TryDeleteFile(copy);
                _log("  · 解压工具报告警告，伪装源文件已保留");
                return new FileReport(display, "success", detail, LastOutput, _lastMatched);
            }
            TryDeleteFile(copy);
            var err = ShellInterop.DeleteFile(source, _settings.RecycleBin);
            if (err.Length > 0)
            {
                _log($"  ! 删除伪装源文件失败：{err}");
                return new FileReport(display, "success", $"解压完成，但删除伪装源文件失败：{err}", LastOutput, _lastMatched);
            }
            _log("  · 已删除伪装源文件");
            var tag = loc.Offset > 0 ? $"前缀伪装 {loc.Kind}（L={loc.Offset}）" : $"后缀修正 {loc.Kind}";
            return new FileReport(display, "success", $"解压完成（结构定位：{tag}，已删除伪装源文件）", LastOutput, _lastMatched);
        }
        catch (Exception ex)
        {
            TryDeleteFile(copy);
            _log($"  ! 结构定位解压异常：\n{ex}");
            return new FileReport(display, "failed", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>[v4.2.4] 读取文件头 560 字节判断内容类型（ApateSniff.HeadKind 的轻量封装）。</summary>
    private static string PeekHeadKind(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var head = new byte[560];
            int n = fs.Read(head, 0, head.Length);
            if (n <= 0) return "";
            if (n < head.Length) Array.Resize(ref head, n);
            return ApateSniff.HeadKind(head);
        }
        catch (Exception) { return ""; }
    }

    private static bool IsArchiveHeadKind(string kind) =>
        kind is "zip" or "rar" or "7z" or "gz" or "bz2" or "xz" or "zstd" or "cab" or "tar";

    /// <summary>[v4.2.3] 判断是否为 apate/restoreab 伪装文件（只读、无副作用），强转加后缀碰撞前排除它们。</summary>
    private static bool LooksLikeApateOrRestoreab(string path)
    {
        try
        {
            if (ApateSniff.IsApateFile(path)) return true;
            if (RestoreabSniff.IsMergedArchive(path, deepForImages: false)) return true;
            return false;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// [v4.2.6] 加后缀碰撞：接收已复制好的无后缀 baseCopy，用 File.Move 追加候选后缀（.zip/.rar/.7z）
    /// 复用同一份副本，交给现有 ExtractAndFinish 逐一尝试。原文件全程只读；成功按设置清理原文件，
    /// 失败/异常把副本移回无后缀状态供下一轮复用（由外层 finally 兜底清理）。
    /// </summary>
    private FileReport TrySuffixCollision(string source, string display, string baseCopy, string ext, string placeMode,
        string? extractRoot, string? outputDir, string? customTargetDir)
    {
        // [v4.2.6] 同目录纯改名追加后缀（零 IO 复制），baseCopy 已被 ProcessStrong 提前复制好。
        var copy = baseCopy + ext;
        try
        {
            var displayName = System.IO.Path.GetFileName(display);
            var stem = FileOps.RestoredArchiveStem(display);
            if (stem.Length == 0) stem = FileOps.StripPasswordBrackets(System.IO.Path.GetFileNameWithoutExtension(display));
            File.Move(baseCopy, copy);
            var (ok, warning, detail) = ExtractAndFinish(copy, placeMode, displayName, displayName, stem,
                extractRoot, outputDir, out var statusLabel, customTargetDir, new[] { source });
            if (Aborted)
            {
                TryDeleteFile(copy);
                return CancelledReport(display);
            }
            if (!ok)
            {
                // [v4.2.6] 失败回滚：把带后缀副本移回无后缀 baseCopy，供下一轮后缀复用；move 失败也不删源文件、最多泄漏临时副本。
                try { File.Move(copy, baseCopy); } catch (Exception) { }
                _log($"  · 加后缀 {ext} 解压未成功：{detail}");
                return new FileReport(display, "failed", detail) { StatusLabel = statusLabel };
            }
            bool keepArchive = warning && _settings.KeepOnWarning;
            if (keepArchive)
            {
                TryDeleteFile(copy);
                _log("  · 解压工具报告警告，源文件已保留");
                return new FileReport(display, "success", detail, LastOutput, _lastMatched);
            }
            TryDeleteFile(copy);
            var err = ShellInterop.DeleteFile(source, _settings.RecycleBin);
            if (err.Length > 0)
            {
                _log($"  ! 删除源文件失败：{err}");
                return new FileReport(display, "success", $"解压完成，但删除源文件失败：{err}", LastOutput, _lastMatched);
            }
            _log("  · 已删除源文件");
            return new FileReport(display, "success", $"解压完成（加后缀 {ext} 碰撞命中，已删除源文件）", LastOutput, _lastMatched);
        }
        catch (Exception ex)
        {
            // [v4.2.6] 异常回滚：副本移回 baseCopy 交给外层 finally 兜底；移回失败则直接删副本，避免泄漏。
            try
            {
                if (File.Exists(copy) && !File.Exists(baseCopy)) File.Move(copy, baseCopy);
                else TryDeleteFile(copy);
            }
            catch (Exception) { }
            return new FileReport(display, "failed", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// [v4.2.0] 前缀伪装分卷：原首卷临时改名备份，在原名位置写入 [L:] 剥离副本，
    /// 其余卷原样交给 ProcessVolumeGroup；结束恢复原首卷（成功且不保留时按设置清理）。
    /// </summary>
    private FileReport ProcessPrefixedVolumeGroup(List<string> group, string display, PrefixStripResult loc,
        string placeMode, string? extractRoot, string? outputDir, string? customTargetDir)
    {
        var first = group[0];
        var parent = System.IO.Path.GetDirectoryName(first) ?? "";
        var backup = System.IO.Path.Combine(parent, $".__auto_unzip_prefix_bak_{Guid.NewGuid():N}__{System.IO.Path.GetFileName(first)}");
        bool movedOriginal = false;
        try
        {
            File.Move(first, backup);
            movedOriginal = true;
            if (!PrefixStripLocator.WriteBody(backup, loc.Offset, first, () => Aborted, out var writeErr))
            {
                if (Aborted) return CancelledReport(display);
                return new FileReport(display, "failed", "生成前缀分卷副本失败：" + writeErr);
            }
            var report = ProcessVolumeGroup(group, display, placeMode, extractRoot, outputDir, customTargetDir);
            if (Aborted) return CancelledReport(display);
            bool keepArchive = report.Status == "success" && report.Detail.Contains("压缩包保留");
            if (report.Status == "success" && !keepArchive)
            {
                var err = ShellInterop.DeleteFile(backup, _settings.RecycleBin);
                if (err.Length > 0)
                {
                    _log($"  ! 删除伪装源分卷失败：{err}");
                    if (!File.Exists(first))
                    {
                        try { File.Move(backup, first); } catch (Exception) { }
                    }
                    return new FileReport(display, "success", $"解压完成，但删除伪装源文件失败：{err}", report.OutputPath, report.MatchedPassword);
                }
                _log("  · 已删除伪装源分卷");
                return new FileReport(display, "success",
                    $"解压完成（结构定位：前缀伪装 {loc.Kind}，L={loc.Offset}，已删除伪装源分卷）",
                    report.OutputPath, report.MatchedPassword);
            }
            return report;
        }
        catch (Exception ex)
        {
            return new FileReport(display, "failed", $"前缀分卷处理异常：{ex.Message}");
        }
        finally
        {
            if (movedOriginal && File.Exists(backup))
            {
                if (File.Exists(first)) TryDeleteFile(first);
                try { File.Move(backup, first); } catch (Exception) { }
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) FileOps.DeleteTreeForce(path); } catch (Exception) { }
    }

    // [v3.2.7+] stemOverride：强转时传入「去掉伪装后缀的原主干」，覆盖 ArchiveStem 的推导结果
    // [v3.6.4+] extractRoot：拖入文件夹本身（到底模式 bottom_root 用它作整理落点，并写进临时目录的上下文标记）
    private (bool ok, bool warning, string detail) ExtractAndFinish(string archive,
        string placeMode, string avoidName, string originalName, string? stemOverride,
        string? extractRoot, string? outputDir, out string? statusLabel, string? customTargetDir = null,
        IEnumerable<string>? extraSourcePaths = null)
    {
        statusLabel = null;
        if (Aborted) return (false, false, CliEngine.CancelledMarker);
        var parent = System.IO.Path.GetDirectoryName(archive) ?? "";
        LastOutput = null;

        if (_abort()) return (false, false, "已取消");

        // [第四节 新想法 3] 自定义输出目录优先级最高：不存在时自动创建，失败则回退原文件夹输出并写明日志
        var customDir = ResolveLandingDir(outputDir);
        // [v3.7.7+] 创建 .auto_unzip_* 临时目录、启动解压子进程与试密码之前先做磁盘空间预检。
        // stage 与最终落点（自定义输出目录或到底模式的原拖入文件夹）分盘检查；不足则直接判失败并保留原包。
        var finalDir = customDir ?? (placeMode == "bottom_root"
            ? (!string.IsNullOrEmpty(extractRoot) && Directory.Exists(extractRoot) ? extractRoot! : parent)
            : parent);
        var space = SpacePrecheck.Check(archive, parent, finalDir, _engine, _log);
        if (space.Block)
        {
            statusLabel = SpacePrecheck.FailStatusLabel;
            return (false, false, space.Message);
        }

        var stage = FileOps.MakeStageDir(parent);
        if (stage == null)
            return (false, false, $"无法在 {parent} 创建临时目录（可能无写权限）");

        // [新想法 2] 运行内存加速解压（环形缓冲）：仅对满足保守条件的 ZIP/TAR 启用。
        // 不满足条件 → 完整回退常规引擎；中途异常 → 清理 stage 后回退常规引擎；
        // 取消 → 立即清理并退回队首；非法路径 → 拦截并保原包。后续 PlaceExtracted / 删包逻辑完全共用。
        LastUsedMemoryAccel = false;
        var accel = MemoryAccelExtractor.TryExtract(archive, stage, _settings, () => Aborted, _log);
        if (accel.Outcome == MemoryAccelOutcome.Cancelled)
        {
            TryDeleteDir(stage);
            _cancelled = true;
            return (false, false, CliEngine.CancelledMarker);
        }
        if (accel.Outcome == MemoryAccelOutcome.UnsafePath)
        {
            TryDeleteDir(stage);
            return (false, false, accel.Detail);
        }
        bool accelSuccess = accel.Outcome == MemoryAccelOutcome.Success;
        if (accelSuccess)
        {
            LastUsedMemoryAccel = true;
            if (Aborted)
            {
                TryDeleteDir(stage);
                _cancelled = true;
                return (false, false, CliEngine.CancelledMarker);
            }
        }
        else if (accel.Outcome == MemoryAccelOutcome.Failed)
        {
            TryDeleteDir(stage);
            stage = FileOps.MakeStageDir(parent);
            if (stage == null)
                return (false, false, $"无法在 {parent} 创建临时目录（可能无写权限）");
        }
        else if (accel.Outcome == MemoryAccelOutcome.NeedsPassword)
        {
            // [v4.1.0] 加密包：先走多线程密码碰撞（内置解码校验），命中后再用内存加速正式解压
            _log("  · " + accel.Detail);
        }
        else if (_settings.MemAccelEnable)
        {
            // [v4.0.10] 只在开关打开时说明本条为何没走内存加速；开关关闭由启动日志统一说明，不再逐条刷屏。
            _log("  · 内存加速不适用，本条走常规引擎：" + accel.Detail);
        }
        bool accelNeedsPassword = accel.Outcome == MemoryAccelOutcome.NeedsPassword;

        if (accelSuccess)
        {
            _log("  · 解压成功（无密码，内存加速）");
            _lastMatched = "";
            return FinishExtraction(stage, archive, placeMode, avoidName, originalName,
                stemOverride, extractRoot, "", false, new List<string>(), customDir, out statusLabel, customTargetDir, extraSourcePaths);
        }

        var matchPath = originalName.Length > 0
            ? System.IO.Path.Combine(parent, originalName)
            : archive;

        _namePasswords = new List<string>();
        if (_settings.Data.TryGetValue("name_password", out var np) && np is true)
        {
            _namePasswords = PasswordRules.ExtractNamePasswords(matchPath);
            if (_namePasswords.Count > 0)
                _log($"  · 文件名提取密码：{_namePasswords.Count} 个 -> " +
                     string.Join("、", _namePasswords.Select(PasswordRules.DisplayPassword)));
        }

        var priority = new List<string>();
        if (_settings.Data.TryGetValue("priority_rules", out var pr) && pr is true)
        {
            var rules = PasswordRules.LoadPriorityRules(_settings.PriorityRulesFile);
            priority = PasswordRules.MatchPriorityPasswords(rules, matchPath);
            if (priority.Count > 0)
                _log($"  · 优先规则命中：{priority.Count} 个密码 -> " +
                     string.Join("、", priority.Select(PasswordRules.DisplayPassword)));
        }

        // [v3.3.0+] 候选顺序：规则命中(优先规则+默认括号规则) → 无密码 → 上次成功(勾选时) → 密码组。
        // [v3.6.0+] 开启「密码使用次数优化」时改为：规则命中 → 无密码 → 上次密码 → 其余密码按成功使用次数降序
        //（次数相同按密码本顺序）；规则命中/上次密码/空密码不参与次数排序。未开启时保持旧逻辑。
        var lastFirst = _settings.Data.TryGetValue("last_password_first", out var lpf) && lpf is true;
        var usageEnabled = _settings.PasswordUsageEnabled;
        var usageCounts = usageEnabled ? _settings.GetPasswordUsage() : null;
        var candidates = PasswordRules.BuildCandidates(
            _passwordProvider(), _settings.KnownPasswords,
            priority.Concat(_namePasswords), lastFirst, usageCounts);
        _log(usageEnabled
            ? $"  · 候选密码 {candidates.Count} 个（规则命中 → 无密码 → 上次密码 → 常用密码优先 → 密码组）"
            : $"  · 候选密码 {candidates.Count} 个（规则命中 → 无密码{(lastFirst ? " → 上次成功" : "")} → 密码组 1~20）");
        _lastTried = new List<string>(candidates);
        _lastMatched = "";
        _lastReason = "";

        bool found = false;
        bool warning = false;
        string successPassword = "";
        string message = "";
        var reasons = new List<string>();
        int triedIndex = 0;

        // [v3.4.1+] 修复「无密码压缩包被显示成规则命中密码」：
        // 规则命中 / 文件名提取密码排在「无密码」之前时，部分解压工具（Bandizip / 7-Zip 等）
        // 对未加密压缩包会直接忽略传入的密码并返回成功，旧实现就把第一个候选（规则密码）
        // 当成真正命中的密码，写进队列「密码」列、记住密码列表甚至密码组。
        // 这里先悄悄用空密码试一次：能解开 = 压缩包本身没加密，按「无密码」处理；
        // 失败则缓存结果，循环到「无密码」候选时直接复用（不重复调用引擎）并按原顺序补记日志，
        // 保持「规则命中 → 无密码 → 密码组」的日志与候选顺序不变。
        var emptyIndex = candidates.IndexOf("");
        var preTriedEmpty = !accelNeedsPassword && emptyIndex > 0;
        (bool ok, bool warning, string message)? emptyProbe = null;
        if (preTriedEmpty)
        {
            if (Aborted)
            {
                TryDeleteDir(stage);
                _cancelled = true;
                return (false, false, CliEngine.CancelledMarker);
            }
            var probe = _engine.Extract(archive, stage, "");
            if (CliEngine.IsCancelled(probe.message))
            {
                TryDeleteDir(stage);
                _cancelled = true;
                return (false, false, CliEngine.CancelledMarker);
            }
            emptyProbe = probe;
            if (probe.ok)
            {
                found = true;
                warning = probe.warning;
                successPassword = "";
                message = probe.message;
            }
            else
            {
                message = probe.message;
                FileOps.ClearDir(stage);
            }
        }

        // [v4.0.0 自适应快速碰撞密码] 解压后总大小由空间预检的 NeededBytes 折算（除以安全系数），
        // 未知时传 0；并行试解按实时内存动态决定并发度，并在途按滑动窗口补发候选消除批间空等。
        // 同批多个命中时以顺序靠前者为准；命中后立即取消顺序更靠后的线程，等待靠前者结束以保证确定性。
        // 全部失败或并行异常 → 自动回退单线程串行重试一次，绝不因并行引入假失败。
        double uncompressedSizeMB = space.NeededBytes is long neededBytes && neededBytes > 0
            ? neededBytes / SpacePrecheck.SafetyFactor / (1024.0 * 1024.0)
            : 0;
        // [v4.0.10] 走到这里说明本条没有走成内存加速（成功时上方已直接返回），并行试解不再按
        // 「内存加速解压后大小」压并发，否则 7z/RAR/加密包开启内存加速反而比关闭更慢。
        var plan = ResolveParallelDegree(uncompressedSizeMB, false);
        int degree = plan.Degree;
        // [v4.1.0] 加密且内置解码支持的包：多线程只做密码校验（不落盘），命中后再走内存加速解压。
        bool accelVerifyMode = accelNeedsPassword && !found && !Aborted && candidates.Count >= 1;
        // [v4.1.2] 校验模式并发度独立计算：只验证密码、不落盘、每线程占用极小，按 CPU 自适应（12 核→8 路），
        // 不再被面向「外部引擎整包试解」的 password_parallel 默认 2 卡住。
        int verifyDegree = accelVerifyMode ? ResolveVerifyDegree() : 0;
        bool tryParallel = accelVerifyMode || (!found && !Aborted && degree >= 2
            && candidates.Count >= 2 && _engine is not BuiltinEngine);
        // 无论是否启动并行，都输出一次自适应决策明细，便于用户核对限流原因
        if (!found && !Aborted)
        {
            if (accelVerifyMode)
            {
                var activeNow = Math.Max(1, _activeTasksProvider?.Invoke() ?? 1);
                _log($"  · 并行碰撞密码：并发上限 {verifyDegree}（校验模式：内置解码只验密码不落盘，按 CPU {Environment.ProcessorCount} 核自适应，" +
                     $"不受 password_parallel 限制 / 在跑任务 {activeNow}）");
            }
            else
            {
                LogParallelDecision(plan, tryParallel ? "  · 并行试解启动：" : "  · 并行试解评估：",
                    _settings.MemAccelEnable ? "开·本条不适用" : "关");
            }
        }
        if (tryParallel)
        {
            TryDeleteDir(stage);
            Func<IExtractEngine>? trialFactory = accelVerifyMode
                ? () => new PasswordVerifyEngine(() => Aborted)
                : null;
            Func<int>? degreeProvider = accelVerifyMode ? ResolveVerifyDegree : null;
            var parallel = TryPasswordParallel(archive, parent, candidates, preTriedEmpty, emptyProbe,
                uncompressedSizeMB, reasons, ref triedIndex, trialFactory, degreeProvider);
            if (parallel.Cancelled || Aborted)
            {
                _cancelled = true;
                return (false, false, CliEngine.CancelledMarker);
            }
            if (parallel.Winner != null)
            {
                var winPwd = parallel.Winner.Password;
                if (!accelVerifyMode)
                {
                    found = true;
                    warning = parallel.Winner.Result!.Warning;
                    successPassword = winPwd;
                    message = parallel.Winner.Result.Message;
                    stage = parallel.Winner.Stage!;
                }
                else
                {
                    // [v4.1.0] 密码命中后：用内存加速正式解压一次（不再让外部引擎重复解压）
                    successPassword = winPwd;
                    TryDeleteDir(parallel.Winner.Stage!);
                    stage = FileOps.MakeStageDir(parent);
                    if (stage == null)
                        return (false, false, $"无法在 {parent} 创建临时目录（可能无写权限）");
                    var acc2 = MemoryAccelExtractor.TryExtractWithPassword(archive, stage, winPwd,
                        _settings, () => Aborted, _log);
                    if (acc2.Outcome == MemoryAccelOutcome.Cancelled)
                    {
                        TryDeleteDir(stage);
                        _cancelled = true;
                        return (false, false, CliEngine.CancelledMarker);
                    }
                    if (acc2.Outcome == MemoryAccelOutcome.UnsafePath)
                    {
                        TryDeleteDir(stage);
                        return (false, false, acc2.Detail);
                    }
                    if (acc2.Outcome == MemoryAccelOutcome.Success)
                    {
                        LastUsedMemoryAccel = true;
                        found = true;
                        warning = false;
                        message = "内存加速解压成功";
                    }
                    else
                    {
                        // 内存门槛不满足 / 内置解码器不支持该算法等：密码已知道，回退常规引擎直接解压一次
                        _log("  · 内存加速未生效（" + acc2.Detail + "），改用常规引擎（密码已命中）");
                        TryDeleteDir(stage);
                        stage = FileOps.MakeStageDir(parent);
                        if (stage == null)
                            return (false, false, $"无法在 {parent} 创建临时目录（可能无写权限）");
                        var (okEx, warnEx, msgEx) = _engine.Extract(archive, stage, winPwd);
                        if (CliEngine.IsCancelled(msgEx) || Aborted)
                        {
                            TryDeleteDir(stage);
                            _cancelled = true;
                            return (false, false, CliEngine.CancelledMarker);
                        }
                        if (okEx)
                        {
                            found = true;
                            warning = warnEx;
                            message = msgEx;
                        }
                        else
                        {
                            message = msgEx;
                            reasons.Add(ClassifyFailure(msgEx));
                            _log($"  ! 已命中密码但解压失败：{message}，回退常规流程");
                            stage = FileOps.MakeStageDir(parent);
                            if (stage == null)
                                return (false, false, $"无法在 {parent} 创建临时目录（可能无写权限）");
                        }
                    }
                }
            }
            else
            {
                _log(accelVerifyMode
                    ? $"  · 内置解码密码校验全部未命中（已尝试 {parallel.TriedCount} 个密码），回退常规引擎重试"
                    : $"  · 并行试解未命中（已尝试 {parallel.TriedCount} 个密码" +
                      (parallel.Fatal.Length > 0 ? $"，{parallel.Fatal}" : "") + "），回退单线程串行重试一次");
                reasons.Clear();
                triedIndex = 0;
                stage = FileOps.MakeStageDir(parent);
                if (stage == null)
                    return (false, false, $"无法在 {parent} 创建临时目录（可能无写权限）");
            }
        }

        foreach (var password in candidates)
        {
            if (found) break;
            triedIndex++;
            if (Aborted)
            {
                TryDeleteDir(stage);
                _cancelled = true;
                return (false, false, CliEngine.CancelledMarker);
            }

            // 空密码已预试过：直接复用预试结果，只照常记一条失败日志，不再调用引擎
            if (preTriedEmpty && password.Length == 0 && emptyProbe.HasValue)
            {
                message = emptyProbe.Value.message;
                var probeReason = ClassifyFailure(message);
                reasons.Add(probeReason);
                _log($"    - 第 {triedIndex} 个密码（{PasswordRules.DisplayPassword(password)}）失败：{probeReason}");
                if (IsStructuralError(probeReason))
                {
                    _log("    - 结构性错误，停止尝试其余密码");
                    break;
                }
                continue;
            }

            var (ok, warn, msg) = _engine.Extract(archive, stage, password);
            // 子进程被暂停/终止中断：清理 stage，按取消退出，绝不记为一次密码失败
            if (CliEngine.IsCancelled(msg))
            {
                TryDeleteDir(stage);
                _cancelled = true;
                return (false, false, CliEngine.CancelledMarker);
            }
            if (ok)
            {
                found = true;
                warning = warn;
                successPassword = password;
                message = msg;
                break;
            }
            message = msg;
            var reason = ClassifyFailure(msg);
            reasons.Add(reason);
            _log($"    - 第 {triedIndex} 个密码（{PasswordRules.DisplayPassword(password)}）失败：{reason}");
            FileOps.ClearDir(stage);

            if (IsStructuralError(reason))
            {
                _log("    - 结构性错误，停止尝试其余密码");
                break;
            }
        }

        if (Aborted)
        {
            TryDeleteDir(stage);
            _cancelled = true;
            return (false, false, CliEngine.CancelledMarker);
        }
        if (!found)
        {
            TryDeleteDir(stage);
            string? reason = null;
            foreach (var key in new[] { "密码错误", "需要密码", "不是有效的压缩包",
                "无法读取压缩包数据", "不支持的压缩/加密算法", "CRC 校验失败" })
            {
                if (reasons.Any(r => r.Contains(key))) { reason = key; break; }
            }
            reason ??= reasons.Count > 0 ? reasons[^1] : "所有候选密码均失败";
            var triedCount = reasons.Count > 0 ? triedIndex : 0;
            _lastReason = reason;
            return (false, false, $"{reason}（已尝试 {triedCount} 个密码）");
        }

        // 解压成功但用户刚好点了暂停：不记密码、不落点、不删原包，直接退回队列重来
        if (Aborted)
        {
            TryDeleteDir(stage);
            _cancelled = true;
            return (false, false, CliEngine.CancelledMarker);
        }

        return FinishExtraction(stage, archive, placeMode, avoidName, originalName,
            stemOverride, extractRoot, successPassword, warning, priority, customDir, out statusLabel, customTargetDir, extraSourcePaths);
    }

    /// <summary>解压成功后的统一后置流程：过滤 → 到底标记 → PlaceExtracted → 删原包（v3.7.6 先落点后删包）。</summary>
    private (bool ok, bool warning, string detail) FinishExtraction(string stage, string archive,
        string placeMode, string avoidName, string originalName, string? stemOverride, string? extractRoot,
        string successPassword, bool warning, List<string> priority, string? customDir, out string? statusLabel,
        string? customTargetDir = null, IEnumerable<string>? extraSourcePaths = null)
    {
        statusLabel = null;
        var parent = System.IO.Path.GetDirectoryName(archive) ?? "";

        if (successPassword.Length > 0)
            _log($"  · 解压成功（密码：{PasswordRules.DisplayPassword(successPassword)}）");
        else
            _log("  · 解压成功（无密码）");
        _lastMatched = successPassword;
        if (successPassword.Length > 0) _onPasswordSuccess?.Invoke(successPassword);

        // [v3.6.0+] 成功后一律清理输出容器名中的括号段（文件或文件夹名字含 () 成功解压后删除这个 ()）。
        // 另外：优先规则命中的密码若不在密码组里，成功后直接加入密码组（使用次数由 _onPasswordSuccess 统一 +1）。
        if (successPassword.Length > 0 && priority.Contains(successPassword))
        {
            if (_settings.AppendPasswordFile(successPassword))
                _log($"  · 已把规则命中的密码加入密码组：{PasswordRules.DisplayPassword(successPassword)}");
        }
        // 命中文件名提取的密码：成功后按设置加入密码组（使用次数同样由 _onPasswordSuccess 统一 +1）
        if (successPassword.Length > 0 && _namePasswords.Contains(successPassword) &&
            _settings.Data.TryGetValue("name_password_add", out var npa) && npa is true)
        {
            if (_settings.AppendPasswordFile(successPassword))
                _log($"  · 已把文件名提取的密码加入密码组：{PasswordRules.DisplayPassword(successPassword)}");
        }

        if (_settings.FilterDelete)
            FilterByHash(stage);

        // [v3.6.4+] 在临时解压目录里写上下文标记：原拖入文件夹路径 + 名字。
        // 整理/命名时以标记里的原文件夹名为准（不再靠 placeMode / 路径比较去猜）。
        // [v4.0.5] 提前到压缩之前写：指定输出文件夹时要用标记里的名字计算压缩输出文件夹（D:\B\包名）。
        string? contextRootPath = null, contextRootName = null;
        if (placeMode == "bottom_root")
        {
            var markerRoot = !string.IsNullOrEmpty(extractRoot) && Directory.Exists(extractRoot) ? extractRoot! : parent;
            string rootFull = markerRoot;
            string rootName = "";
            try
            {
                rootFull = System.IO.Path.GetFullPath(markerRoot).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                rootName = System.IO.Path.GetFileName(rootFull);
            }
            catch (Exception)
            {
                rootName = System.IO.Path.GetFileName(markerRoot);
            }
            FileOps.WriteContextMarker(stage, rootFull, rootName);
            contextRootPath = rootFull;
            contextRootName = rootName;
        }

        // [v4.0.5] 指定输出文件夹（如 D:\B）时，图片压缩的输出文件夹就用该指定文件夹下的目标文件夹
        // （D:\B\123\，与 PlaceIntoCustomFolder 的落点规则完全一致）；未指定输出文件夹时为空（随解压产物写回原文件夹）。
        string? caesiumOutputDir = null;
        if (customDir != null)
        {
            caesiumOutputDir = !string.IsNullOrEmpty(customTargetDir)
                ? customTargetDir
                : ResolveCustomTargetDir(customDir, archive, placeMode, extractRoot, contextRootPath, contextRootName);
        }

        // [v4.0.4+] 设置 → 压缩图片：在 stage（压缩包同目录，通常为 SSD）内先压缩图片再整理落点，
        // 减少后续搬运写入量；失败/未找到 caesiumclt.exe 时保留原图继续解压，不阻断流程。
        // [v4.0.5] 先做内容识别：非图片、以及图片头后追加 ZIP 的简单伪装图片（imgzip 封面伪装文件等）
        // 一律排除、原样保留；压缩结果随解压产物写入最终输出文件夹（指定输出文件夹时即 D:\B\123\）。
        if (_settings.CaesiumEnable)
        {
            var caesiumResult = CaesiumCompressor.CompressStage(stage, _settings, _log, () => Aborted, caesiumOutputDir);
            if (caesiumResult.Message.Length > 0) _log("  · 图片压缩：" + caesiumResult.Message);
            if (!string.IsNullOrEmpty(caesiumResult.OutputDir) && caesiumResult.Compressed > 0)
                _log($"  · 图片压缩：输出到指定文件夹 {caesiumResult.OutputDir}");
            if (caesiumResult.Aborted || Aborted)
            {
                TryDeleteDir(stage);
                _cancelled = true;
                return (false, false, CliEngine.CancelledMarker);
            }
        }

        var keepArchive = warning && _settings.KeepOnWarning;
        if (keepArchive)
            _log("  · 解压工具报告警告，压缩包已保留");

        if (Aborted)
        {
            TryDeleteDir(stage);
            _cancelled = true;
            return (false, false, CliEngine.CancelledMarker);
        }
        // [v4.0.2 回归修复] 删包在 PlaceExtracted 之后，整理落点判断「是否只剩一个产物」时
        // 必须排除本次原包与分卷；keepArchive 时不传，避免误把已保留的原包一起删掉。
        var sourceArchives = keepArchive ? null : DeleteTargets(archive);
        if (sourceArchives != null && extraSourcePaths != null)
        {
            foreach (var extra in extraSourcePaths)
            {
                if (string.IsNullOrEmpty(extra)) continue;
                if (!sourceArchives.Any(x => string.Equals(x, extra, StringComparison.OrdinalIgnoreCase)))
                    sourceArchives.Add(extra);
            }
        }
        var (placed, detail) = PlaceExtracted(stage, archive, placeMode, avoidName, stemOverride,
            extractRoot, customDir, sourceArchives, customTargetDir);
        if (!placed)
        {
            var failedDir = FileOps.RenameFailedStage(stage, parent);
            _log($"  ! 整理/移动到目标文件夹失败：{detail}");
            _log($"  · 解压出的内容已保留在：{System.IO.Path.GetFileName(failedDir)}");
            _log("  · 原压缩包已保留，可直接重试");
            return (false, false, $"移动失败：{detail}（内容保留在 {System.IO.Path.GetFileName(failedDir)}）");
        }

        // [v3.7.6+] 先确认整理落点成功，再删原包：避免移动失败时原包已在回收站（分卷组因卷已改名更难回滚）
        // [暂停修复] 中断时绝不提前删包，保住 v3.7.6 不变式
        var deleteError = "";
        if (!keepArchive && !Aborted)
        {
            deleteError = DeleteArchive(archive);
            if (deleteError.Length > 0) _log($"  ! 删除压缩包失败：{deleteError}");
            else _log("  · 已删除压缩包");
        }

        if (deleteError.Length > 0)
            return (true, false, $"解压完成，但删除压缩包失败：{deleteError}");
        if (keepArchive)
            return (true, true, "解压完成（有警告，压缩包保留）");
        return (true, false, "解压完成，已删除压缩包");
    }

    private string ResolveContainerName(string reference, string topName)
    {
        if (!_settings.LongNameRule) return reference;
        if (!NameSimilar.AreSimilar(reference, topName)) return reference;
        var longer = NameSimilar.PickLongerName(reference, topName);
        if (!string.Equals(longer, reference, StringComparison.OrdinalIgnoreCase))
            _log($"  · 名字相似（{reference} ↔ {topName}），改用长名字：{longer}");
        return longer;
    }

    /// <summary>[第四节 新想法 3] 校验并按需创建自定义输出目录；无效或失败一律回退原文件夹输出。</summary>
    private string? ResolveLandingDir(string? outputDir)
    {
        if (string.IsNullOrWhiteSpace(outputDir)) return null;
        try
        {
            if (!System.IO.Path.IsPathRooted(outputDir)) return null;
            var full = System.IO.Path.GetFullPath(outputDir)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            if (File.Exists(full))
            {
                _log($"  · 自定义输出文件夹指向文件（{full}），已回退原文件夹输出");
                return null;
            }
            if (!Directory.Exists(full))
            {
                Directory.CreateDirectory(full);
                _log($"  · 已自动创建自定义输出文件夹：{full}");
            }
            return full;
        }
        catch (Exception ex)
        {
            _log($"  · 自定义输出文件夹不可用（{ex.Message}），已回退原文件夹输出：{outputDir}");
            return null;
        }
    }

    /// <summary>[v4.0.2+] 自定义输出下，按原拖入文件夹名在输出目录内建子目录名（去掉密码括号段）。</summary>
    private static string? CustomSubFolderName(string? preferred, string? fallback)
    {
        var raw = !string.IsNullOrWhiteSpace(preferred) ? preferred!.Trim() : fallback?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        try
        {
            raw = System.IO.Path.GetFileName(raw.TrimEnd(System.IO.Path.DirectorySeparatorChar,
                System.IO.Path.AltDirectorySeparatorChar));
        }
        catch (Exception) { }
        if (string.IsNullOrEmpty(raw)) return null;
        var sub = FileOps.StripPasswordBrackets(raw).Trim();
        return sub.Length > 0 ? sub : raw;
    }

    /// <summary>规范化目录完整路径（统一 / 与 \、尾斜杠、大小写比较由调用方处理）；失败返回 null。</summary>
    internal static string? NormalizeDirPath(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        try
        {
            return System.IO.Path.GetFullPath(dir)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }
        catch (Exception) { return null; }
    }

    /// <summary>按规范化完整路径判断两个目录是否相同（Windows 大小写不敏感）。</summary>
    internal static bool SameDir(string? a, string? b)
    {
        var x = NormalizeDirPath(a);
        var y = NormalizeDirPath(b);
        return x != null && y != null && string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// [v4.0.2+] 计算自定义输出下「同一拖入批次」的唯一归档容器（输出目录\来源名）。
    /// 输出目录本身就是源拖入文件夹时直接返回输出目录，避免 a\a 自嵌套；
    /// 递归调用复用顶层算出的容器，避免内层压缩包按自身主干名散落到输出目录根。
    /// </summary>
    internal static string? ResolveCustomTargetDir(string? customDir, string archive, string placeMode,
        string? extractRoot, string? contextRootPath = null, string? contextRootName = null)
    {
        var fullCustom = NormalizeDirPath(customDir);
        if (fullCustom == null) return null;
        var sourceRoot = !string.IsNullOrEmpty(contextRootPath) ? contextRootPath
            : !string.IsNullOrEmpty(extractRoot) ? extractRoot
            : placeMode is "into_root" or "bottom_root" ? System.IO.Path.GetDirectoryName(archive) : null;
        if (SameDir(fullCustom, sourceRoot)) return fullCustom;

        string? folderName = null;
        if (placeMode is "into_root" or "bottom_root")
            folderName = placeMode == "bottom_root" && !string.IsNullOrEmpty(contextRootName)
                ? CustomSubFolderName(contextRootName, null)
                : CustomSubFolderName(extractRoot, System.IO.Path.GetDirectoryName(archive));
        if (string.IsNullOrEmpty(folderName)) folderName = CustomSubFolderName(FileOps.ArchiveStem(archive, false), null);
        if (string.IsNullOrEmpty(folderName)) folderName = "解压结果";
        return System.IO.Path.Combine(fullCustom, folderName!);
    }

    // [v3.2.7+] stemOverride：强转时指定命名主干，避免残留伪装后缀
    // [v3.6.4+] extractRoot：到底模式 bottom_root 的拖入文件夹（无标记时的兜底落点）
    // [第四节 新想法 3] customDir：自定义输出目录；非空时所有落点以它为根
    // [v4.0.2+] 自定义输出时一律在输出目录下按「拖入文件夹名 / 压缩包名」建子文件夹，不散放、不外移
    private (bool placed, string detail) PlaceExtracted(string stage, string archive, string placeMode, string avoidName,
        string? stemOverride = null, string? extractRoot = null, string? customDir = null,
        List<string>? sourceArchives = null, string? customTargetDir = null)
    {
        var parent = customDir ?? (System.IO.Path.GetDirectoryName(archive) ?? "");
        LastOutput = null;

        // [v3.6.4+] 先读取并删除临时目录里的上下文标记（原拖入文件夹路径/名字）
        var context = FileOps.ReadContextMarker(stage);

        // [v3.0.0+] 成功后容器名去掉密码括号（()/（）及混用）
        // [v3.6.0+] 改为始终去掉括号段（开头/结尾/中间、中英文 4 组合、仅前半/仅后半都识别）
        // [v3.2.7+] 强转时改用调用方传入的「去掉伪装后缀的原主干」
        var rawStem = !string.IsNullOrEmpty(stemOverride)
            ? stemOverride
            : (FileOps.ArchiveStem(archive, false) ?? "解压结果");
        var stem = FileOps.StripPasswordBrackets(rawStem).Trim();
        if (stem.Length == 0) stem = "解压结果";

        if (customDir != null)
        {
            // [v4.0.2+] 自定义输出目录：输出目录\<来源名> 作为唯一容器，绝不散放到输出目录根
            //   · 拖入文件夹且仅 1 个包（into_root / bottom_root）→ 原拖入文件夹名
            //   · 直接拖压缩包 / 拖入文件夹内有多个包（archive / wrap）→ 各压缩包主干名
            //   · 输出目录 == 源拖入文件夹 → 直接落在输出目录本身，不拼子目录（避免 a\a）
            //   · customTargetDir：到底模式递归时沿用顶层批次容器，不按内层包名散落
            var target = !string.IsNullOrEmpty(customTargetDir) ? customTargetDir!
                : ResolveCustomTargetDir(customDir, archive, placeMode, extractRoot,
                    context?.rootPath, context?.rootName);
            if (string.IsNullOrEmpty(target)) target = System.IO.Path.Combine(customDir, stem);
            var folderLabel = System.IO.Path.GetFileName(target!.TrimEnd(System.IO.Path.DirectorySeparatorChar,
                System.IO.Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(folderLabel)) folderLabel = target;
            _log($"  · 自定义输出：按名称整理 -> {folderLabel}");
            return PlaceIntoCustomFolder(stage, target!, archive);
        }

        if (placeMode == "bottom_root")
            return PlaceBottomRoot(stage, System.IO.Path.GetDirectoryName(archive) ?? "", extractRoot,
                context?.rootPath, context?.rootName, sourceArchives, archive);

        var flattened = FileOps.FlattenSameNameNesting(stage);
        if (flattened > 0)
            _log($"  · 省略套娃：合并同名文件夹 {flattened} 层");

        var items = FileOps.ListEntries(stage);

        if (items.Count == 0)
        {
            TryDeleteDir(stage);
            _log("  · 压缩包里没有文件，未生成文件夹");
            return (true, "");
        }

        // ---- 单包直铺 ----
        if (placeMode is "into_parent" or "into_root")
        {
            var containers = items.Where(e =>
                Directory.Exists(e) && string.Equals(System.IO.Path.GetFileName(e), stem, StringComparison.OrdinalIgnoreCase)).ToList();
            if (containers.Count > 0)
            {
                var (moved, error) = MergeContainersInto(stage, parent, containers, archive);
                if (error != null) return (false, error);
                var note = _settings.KeepShell ? $"，保留空壳 {System.IO.Path.GetFileName(containers[0])}" : "";
                _log($"  · 内容已摊入：{System.IO.Path.GetFileName(parent)}（{moved} 个文件{note}）");
            }
            else
            {
                var top = items.Count == 1 && Directory.Exists(items[0]) ? items[0] : null;
                if (top != null && placeMode == "into_root")
                {
                    // [v3.6.2+] 拖入文件夹解出单个顶层文件夹：一律把内容摊入拖入文件夹（去掉内层文件夹，
                    // 同名也摊平避免 a\a 套娃）；之后若只剩一个文件，由下方 HoistSingleFileOut
                    // 改名为「拖入文件夹名+后缀」并删除该文件夹（如 a\v\666.mp4 → a.mp4）。
                    var (moved, error) = FlattenTopInto(top, parent, archive);
                    if (error != null) return (false, error);
                    TryDeleteDir(stage);
                    var note = _settings.KeepShell ? $"，保留空壳 {System.IO.Path.GetFileName(top)}" : "";
                    _log($"  · 内容已摊入：{System.IO.Path.GetFileName(parent)}（{moved} 个文件{note}）");
                }
                else if (top != null && !string.Equals(System.IO.Path.GetFileName(top), System.IO.Path.GetFileName(parent), StringComparison.OrdinalIgnoreCase))
                {
                    var container = ResolveContainerName(System.IO.Path.GetFileName(parent), System.IO.Path.GetFileName(top));
                    if (string.Equals(container, System.IO.Path.GetFileName(top), StringComparison.OrdinalIgnoreCase))
                    {
                        var hoisted = FileOps.HoistSingleFileChildren(top);
                        if (hoisted > 0) _log($"  · 省套娃：从 {hoisted} 个子文件夹里提出文件");
                        var collapsed = FileOps.CollapseSingleChain(top);
                        if (collapsed > 0) _log($"  · 省套娃：向上合并 {collapsed} 层目录");
                        var error = MoveIntoPlaced(top, parent, archive);
                        if (error != null) return (false, error);
                        TryDeleteDir(stage);
                        _log($"  · 已放到：{System.IO.Path.GetFileName(parent)}\\{System.IO.Path.GetFileName(top)}");
                    }
                    else
                    {
                        var (moved, error) = FlattenTopInto(top, parent, archive);
                        if (error != null) return (false, error);
                        TryDeleteDir(stage);
                        var note = _settings.KeepShell ? $"，保留空壳 {System.IO.Path.GetFileName(top)}" : "";
                        _log($"  · 内容已摊入：{System.IO.Path.GetFileName(parent)}（{moved} 个文件{note}）");
                    }
                }
                else
                {
                    var hoisted = FileOps.HoistSingleFileChildren(stage);
                    if (hoisted > 0) _log($"  · 省套娃：把 {hoisted} 个文件夹里的文件提到上层");
                    var error = DumpInto(stage, parent, archive);
                    if (error != null) return (false, error);
                    _log($"  · 解压结果已摊入文件夹：{System.IO.Path.GetFileName(parent)}");
                }
            }

            // [第四节 新想法 3] 自定义输出时绝不把单文件外移出用户指定目录（外移会删除该目录）
            // [v4.0.2+] keep_shell=true 时跳过单文件外移：保留容器与空壳 v（外移会删除容器并绕过空壳语义）
            if (placeMode == "into_root" && customDir == null && !_settings.KeepShell)
            {
                var hoistedTo = HoistSingleFileOut(parent, null, sourceArchives);
                if (hoistedTo != null)
                {
                    LastOutput = hoistedTo;
                    return (true, "");
                }
            }
            LastOutput = parent;
            return (true, "");
        }

        // ---- 只有一个文件 ----
        var onlyFile = FileOps.SingleFilePayload(stage);
        if (onlyFile != null && items.Count == 1 && Directory.Exists(items[0]) &&
            System.IO.Path.GetFileName(items[0]) == stem && Directory.Exists(System.IO.Path.Combine(parent, stem)))
        {
            onlyFile = null;
        }
        if (onlyFile != null)
        {
            var onlySuffix = System.IO.Path.GetExtension(onlyFile);
            var newName = onlySuffix.Length > 0 ? stem + onlySuffix : stem;
            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                System.IO.Path.GetFileName(avoidName.Length > 0 ? avoidName : archive),
                System.IO.Path.GetFileName(archive),
            };
            if (blocked.Contains(newName))
            {
                // [v4.0.10] 新名字与原包/待处理文件同名（多层嵌套时内层包与当前包同名）：
                // 旧实现回退成内层原名（1.zip → 再下一层变 1.mp4）；改为在目标目录取唯一名（a.zip → a(2).zip），
                // 括号段在后续命名时会被 StripPasswordBrackets 去掉，最终仍按原文件夹名/原包名定名。
                newName = System.IO.Path.GetFileName(FileOps.UniqueTarget(parent, newName));
            }

            var source = onlyFile;
            if (System.IO.Path.GetFileName(onlyFile) != newName)
            {
                try
                {
                    var renamed = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(onlyFile)!, newName);
                    File.Move(onlyFile, renamed);
                    source = renamed;
                }
                catch (Exception ex)
                {
                    _log($"  · 单文件改名失败（保留原名）：{ex.Message}");
                    source = onlyFile;
                }
            }
            var error = MoveIntoPlaced(source, parent, archive);
            if (error != null) return (false, error);
            TryDeleteDir(stage);
            _log($"  · 压缩包里只有一个文件，直接改名为：{System.IO.Path.GetFileName(source)}");
            LastOutput = System.IO.Path.Combine(parent, System.IO.Path.GetFileName(source));
            return (true, "");
        }

        // ---- 只有一个顶层文件夹、且名字就是目标名 ----
        if (items.Count == 1 && Directory.Exists(items[0]) &&
            string.Equals(System.IO.Path.GetFileName(items[0]), stem, StringComparison.OrdinalIgnoreCase))
        {
            var top = items[0];
            var hoisted = FileOps.HoistSingleFileChildren(top);
            if (hoisted > 0) _log($"  · 省套娃：从 {hoisted} 个子文件夹里提出文件");
            var collapsed = FileOps.CollapseSingleChain(top);
            if (collapsed > 0) _log($"  · 省套娃：向上合并 {collapsed} 层目录");
            if (Directory.Exists(System.IO.Path.Combine(parent, System.IO.Path.GetFileName(top))))
                _log($"  · 目标已存在同名文件夹，合并进：{System.IO.Path.GetFileName(top)}");
            var error = MoveIntoPlaced(top, parent, archive);
            if (error != null) return (false, error);
            TryDeleteDir(stage);
            _log($"  · 已放到：{System.IO.Path.GetFileName(top)}");
            LastOutput = System.IO.Path.Combine(parent, System.IO.Path.GetFileName(top));
            return (true, "");
        }

        // ---- 只有一个顶层文件夹、但名字与包名不同 ----
        if (items.Count == 1 && Directory.Exists(items[0]) &&
            !string.Equals(System.IO.Path.GetFileName(items[0]), stem, StringComparison.OrdinalIgnoreCase))
        {
            var top = items[0];
            var container = ResolveContainerName(stem, System.IO.Path.GetFileName(top));
            if (string.Equals(container, System.IO.Path.GetFileName(top), StringComparison.OrdinalIgnoreCase))
            {
                var hoisted = FileOps.HoistSingleFileChildren(top);
                if (hoisted > 0) _log($"  · 省套娃：从 {hoisted} 个子文件夹里提出文件");
                var collapsed = FileOps.CollapseSingleChain(top);
                if (collapsed > 0) _log($"  · 省套娃：向上合并 {collapsed} 层目录");
                if (Directory.Exists(System.IO.Path.Combine(parent, System.IO.Path.GetFileName(top))))
                    _log($"  · 目标已存在同名文件夹，合并进：{System.IO.Path.GetFileName(top)}");
                var error = MoveIntoPlaced(top, parent, archive);
                if (error != null) return (false, error);
                TryDeleteDir(stage);
                _log($"  · 已放到：{System.IO.Path.GetFileName(top)}");
                LastOutput = System.IO.Path.Combine(parent, System.IO.Path.GetFileName(top));
                return (true, "");
            }
            var (moved, err2) = FlattenTopInto(top, System.IO.Path.Combine(parent, container), archive);
            if (err2 != null) return (false, err2);
            TryDeleteDir(stage);
            var note2 = _settings.KeepShell ? $"，保留空壳 {System.IO.Path.GetFileName(top)}" : "";
            _log($"  · 内容已摊入：{container}（{moved} 个文件{note2}）");
            LastOutput = System.IO.Path.Combine(parent, container);
            return (true, "");
        }

        // ---- 同名文件夹 + 其它文件/文件夹 ----
        var containers2 = items.Where(e =>
            Directory.Exists(e) && string.Equals(System.IO.Path.GetFileName(e), stem, StringComparison.OrdinalIgnoreCase)).ToList();
        if (containers2.Count > 0)
        {
            var (moved, error) = MergeContainersInto(stage, System.IO.Path.Combine(parent, stem), containers2, archive);
            if (error != null) return (false, error);
            var note = _settings.KeepShell ? $"，保留空壳 {System.IO.Path.GetFileName(containers2[0])}" : "";
            _log($"  · 内容已摊入：{stem}（{moved} 个文件{note}）");
            LastOutput = System.IO.Path.Combine(parent, stem);
            return (true, "");
        }

        // ---- 其余：整体放进同名文件夹 ----
        var hoistedAll = FileOps.HoistSingleFileChildren(stage);
        if (hoistedAll > 0) _log($"  · 省套娃：把 {hoistedAll} 个文件夹里的文件提到上层");
        var targetDir = System.IO.Path.Combine(parent, stem);
        if (Directory.Exists(targetDir))
            _log($"  · 目标已存在同名文件夹，合并进：{stem}");
        var err3 = FileOps.MoveDirAs(stage, targetDir, _settings.Overwrite);
        if (err3 != null) return (false, err3);
        _log($"  · 解压结果已整理为文件夹：{stem}");
        LastOutput = targetDir;
        return (true, "");
    }

    /// <summary>
    /// [v3.6.4+] 到底模式专用落点：把本次解压产出的内容摊入原拖入文件夹 a（不再让解压包里的文件夹 v 留在 a 里）。
    /// 规则（按原拖入文件夹名命名，名字来自临时目录里的上下文标记）：
    ///   · 顶层只有文件夹 v：把 v 的内容平铺进 a（a\v\666.mp4、v\667.mp4 → a\666.mp4、a\667.mp4），不再套 v；
    ///   · 平铺后 a 里只剩一个文件：改名为「原文件夹名 + 后缀」（如 a\666.mp4 → a.mp4）放到 a 上一层并删除 a；
    ///   · 平铺后还有多个文件：保留 a 文件夹，文件直接放在 a 下。
    /// </summary>
    private (bool placed, string detail) PlaceBottomRoot(string stage, string archiveParent, string? extractRoot,
        string? markerRoot, string? markerName, List<string>? sourceArchives = null, string? protectPath = null)
    {
        LastOutput = null;
        var targetRoot = "";
        if (!string.IsNullOrEmpty(markerRoot) && Directory.Exists(markerRoot)) targetRoot = markerRoot!;
        else if (!string.IsNullOrEmpty(extractRoot) && Directory.Exists(extractRoot)) targetRoot = extractRoot!;
        else targetRoot = archiveParent;
        if (string.IsNullOrEmpty(targetRoot)) return (false, "找不到原拖入文件夹");
        try
        {
            targetRoot = System.IO.Path.GetFullPath(targetRoot)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }
        catch (Exception) { }
        if (!Directory.Exists(targetRoot))
        {
            try { Directory.CreateDirectory(targetRoot); }
            catch (Exception ex) { return (false, ex.Message); }
        }

        var rawName = !string.IsNullOrEmpty(markerName) ? markerName! : System.IO.Path.GetFileName(targetRoot);
        if (rawName.Length == 0) rawName = System.IO.Path.GetFileName(targetRoot);
        _log($"  · 到底模式：按原文件夹名整理 -> {rawName}（{targetRoot}）");

        var flattenedNest = FileOps.FlattenSameNameNesting(stage);
        if (flattenedNest > 0) _log($"  · 省略套娃：合并同名文件夹 {flattenedNest} 层");

        var entries = FileOps.ListEntries(stage);
        // 本次解压是否真的产出了文件（全部被过滤时为空，此时不做单文件外移，避免误动原文件夹里已有的文件）
        bool hadFiles = entries.Any(e => File.Exists(e)) ||
            entries.Any(e => Directory.Exists(e) && ArchiveSniff.IterFiles(e, 1).Any());

        if (entries.Count == 1 && Directory.Exists(entries[0]))
        {
            // 解压出的唯一顶层文件夹（如 v）：把内容摊入拖入文件夹 a，去掉内层 v
            var top = entries[0];
            var (moved, error) = FlattenTopInto(top, targetRoot, protectPath);
            if (error != null) return (false, error);
            TryDeleteDir(stage);
            var note = _settings.KeepShell ? $"，保留空壳 {System.IO.Path.GetFileName(top)}" : "";
            _log($"  · 内容已摊入：{rawName}（{moved} 个文件{note}）");
        }
        else
        {
            // 单文件 / 多个顶层项：整体移到拖入文件夹 a 下
            foreach (var entry in entries)
            {
                var error = MoveIntoPlaced(entry, targetRoot, protectPath);
                if (error != null) return (false, error);
            }
            TryDeleteDir(stage);
            _log(entries.Count == 0
                ? $"  · 解压结果为空（可能已被过滤）：{rawName}"
                : $"  · 解压结果已摊入：{rawName}");
        }

        if (hadFiles && !_settings.KeepShell)
        {
            // 平铺后 a 里只剩一个文件 → 改名为「原文件夹名+后缀」放到上一层并删除 a（a\666.mp4 → a.mp4）
            var hoisted = HoistSingleFileOut(targetRoot, rawName, sourceArchives);
            if (hoisted != null)
            {
                LastOutput = hoisted;
                return (true, "");
            }
        }
        LastOutput = targetRoot;
        return (true, "");
    }

    /// <summary>
    /// [v4.0.2+] 自定义输出目录专用落点：把本次解压内容统一摊入「输出目录\来源名」，
    /// 来源名 = 单包拖入文件夹的原文件夹名，或压缩包主干名（多包文件夹按各包名）。
    /// 即使只有一个文件也保留该容器文件夹，绝不散放到输出目录根、绝不外移删除容器。
    /// </summary>
    private (bool placed, string detail) PlaceIntoCustomFolder(string stage, string target, string? protectPath = null)
    {
        if (string.IsNullOrEmpty(target)) return (false, "找不到输出目录");

        var flattened = FileOps.FlattenSameNameNesting(stage);
        if (flattened > 0) _log($"  · 省略套娃：合并同名文件夹 {flattened} 层");

        var entries = FileOps.ListEntries(stage);
        // [v4.0.2+] 空包 / 全过滤 / 只有空文件夹时不创建目标容器：
        // 必须在确认真的有产物后才建目录，否则输出目录会留下空的 输出目录\来源名（且绝不删用户预存在的目录）
        if (entries.Count == 0 || !ArchiveSniff.IterFiles(stage, 1).Any())
        {
            TryDeleteDir(stage);
            _log("  · 压缩包里没有文件，未生成文件夹");
            return (true, "");
        }

        try { Directory.CreateDirectory(target); }
        catch (Exception ex) { return (false, ex.Message); }

        if (entries.Count == 1 && Directory.Exists(entries[0]))
        {
            // 包内唯一顶层文件夹：内容摊入 输出目录\<来源名>，不再多套一层
            var top = entries[0];
            var (moved, error) = FlattenTopInto(top, target, protectPath);
            if (error != null) return (false, error);
            TryDeleteDir(stage);
            var note = _settings.KeepShell ? $"，保留空壳 {System.IO.Path.GetFileName(top)}" : "";
            _log($"  · 内容已摊入：{System.IO.Path.GetFileName(target)}（{moved} 个文件{note}）");
        }
        else
        {
            var hoisted = FileOps.HoistSingleFileChildren(stage);
            if (hoisted > 0) _log($"  · 省套娃：把 {hoisted} 个文件夹里的文件提到上层");
            var error = DumpInto(stage, target, protectPath);
            if (error != null) return (false, error);
            _log($"  · 解压结果已摊入：{System.IO.Path.GetFileName(target)}");
        }
        LastOutput = target;
        return (true, "");
    }

    private string? HoistSingleFileOut(string folder, string? rootName = null, List<string>? sourceArchives = null)
    {
        // [v4.0.2 回归修复] 删包发生在 PlaceExtracted 之后：判断「是否只剩一个产物文件」时排除
        // 本次原包及其分卷兄弟。IterFiles 第二参数是文件数量上限，取「排除数 + 2」即可保证
        // 过滤后结果精确区分 0 / 1 / ≥2 个产物，不会因上限过早截断而漏看用户留在文件夹里的其它文件。
        var excluded = FullPathSet(sourceArchives);
        var scanned = ArchiveSniff.IterFiles(folder, excluded.Count + 2).ToList();
        var remaining = excluded.Count == 0
            ? scanned
            : scanned.Where(f => !excluded.Contains(FullPathKey(f) ?? f)).ToList();
        if (remaining.Count != 1) return null;
        var source = remaining[0];
        var suffix = System.IO.Path.GetExtension(source);
        // [v3.6.0+] 文件夹名单文件外移改名时同样去掉括号密码段（xxx(密码) → xxx）
        // [v3.6.4+] rootName：到底模式传入上下文标记里的原拖入文件夹名（不依赖 folder 当前名字）
        var folderName = !string.IsNullOrWhiteSpace(rootName) ? rootName! : System.IO.Path.GetFileName(folder);
        var baseName = FileOps.StripPasswordBrackets(folderName);
        if (baseName.Length == 0) baseName = "解压结果";
        var name = suffix.Length > 0 ? baseName + suffix : baseName;
        try
        {
            var destination = FileOps.UniqueTarget(System.IO.Path.GetDirectoryName(folder)!, name);
            File.Move(source, destination);
            // 先走正常删包路径（尊重回收站设置）清理排除掉的原包/分卷，避免被下方 Directory.Delete
            // 递归删除而绕过回收站；此处失败不报错，随后的 DeleteArchive 会重试并给出最终删除结果。
            if (sourceArchives != null)
                foreach (var item in sourceArchives)
                {
                    if (File.Exists(item)) ShellInterop.DeleteFile(item, _settings.RecycleBin);
                }
            try
            {
                Directory.Delete(folder, true);
                _log($"  · 只剩一个文件，已改名为 {destination} 放到上一层，已删除该文件夹");
            }
            catch (Exception ex)
            {
                _log($"  · 只剩一个文件，已改名为 {destination} 放到上一层，但文件夹删不掉（{ex.Message}）");
            }
            return destination;
        }
        catch (Exception ex)
        {
            _log($"  · 单文件外移失败（留在原文件夹）：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// [v4.0.10] 落点移动时保护「当前正在处理的压缩包」不被解压产物覆盖：
    /// 例如 a\1.zip 内只含一个也叫 1.zip 的内层包，自定义输出目录 == a 时旧实现会把内层包写回 a\1.zip、
    /// 随后删原包把刚写出的新产物一并删掉（产物丢失）。同名冲突时改用唯一名（1(2).zip）。
    /// </summary>
    private string? MoveIntoPlaced(string entry, string targetDir, string? protectPath)
    {
        try
        {
            if (!string.IsNullOrEmpty(protectPath) && File.Exists(entry))
            {
                var dest = System.IO.Path.Combine(targetDir, System.IO.Path.GetFileName(entry));
                if (SameFullPath(dest, protectPath!))
                {
                    Directory.CreateDirectory(targetDir);
                    var alt = FileOps.UniqueTarget(targetDir, System.IO.Path.GetFileName(entry));
                    File.Move(entry, alt);
                    return null;
                }
            }
        }
        catch (Exception ex) { return ex.Message; }
        return FileOps.MoveInto(entry, targetDir, _settings.Overwrite);
    }

    private (int moved, string? error) FlattenFilesIntoPlaced(string sourceDir, string targetDir, string? protectPath)
    {
        int moved = 0;
        foreach (var item in ArchiveSniff.IterFiles(sourceDir))
        {
            var error = MoveIntoPlaced(item, targetDir, protectPath);
            if (error != null) return (moved, error);
            moved++;
        }
        return (moved, null);
    }

    private static bool SameFullPath(string a, string b)
    {
        try
        {
            return string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    private (int moved, string? error) MergeContainersInto(string stage, string target, List<string> folders,
        string? protectPath = null)
    {
        try { Directory.CreateDirectory(target); }
        catch (Exception ex) { return (0, ex.Message); }

        int moved = 0;
        foreach (var folder in folders)
        {
            var (count, error) = FlattenFilesIntoPlaced(folder, target, protectPath);
            moved += count;
            if (error != null) return (moved, error);
            FileOps.PruneEmptyDirs(folder);
            if (_settings.KeepShell && !string.Equals(System.IO.Path.GetFileName(folder), System.IO.Path.GetFileName(target), StringComparison.OrdinalIgnoreCase))
            {
                var err = MoveIntoPlaced(folder, target, protectPath);
                if (err != null) return (moved, err);
            }
            else
            {
                TryDeleteDir(folder);
            }
        }

        foreach (var entry in FileOps.ListEntries(stage))
        {
            var err = MoveIntoPlaced(entry, target, protectPath);
            if (err != null) return (moved, err);
        }
        TryDeleteDir(stage);
        return (moved, null);
    }

    private (int moved, string? error) FlattenTopInto(string top, string target, string? protectPath = null)
    {
        try { Directory.CreateDirectory(target); }
        catch (Exception ex) { return (0, ex.Message); }
        var (moved, error) = FlattenFilesIntoPlaced(top, target, protectPath);
        if (error != null) return (moved, error);
        FileOps.PruneEmptyDirs(top);
        if (_settings.KeepShell)
        {
            var err = MoveIntoPlaced(top, target, protectPath);
            if (err != null) return (moved, err);
        }
        else
        {
            TryDeleteDir(top);
        }
        return (moved, null);
    }

    private string? DumpInto(string stage, string targetDir, string? protectPath = null)
    {
        foreach (var entry in FileOps.ListEntries(stage))
        {
            var error = MoveIntoPlaced(entry, targetDir, protectPath);
            if (error != null) return error;
        }
        TryDeleteDir(stage);
        return null;
    }

    // [v3.0.0+] WriteBadReport 已删除：坏包不再生成「包名结果.txt」

    private int FilterByHash(string stage)
    {
        var known = new HashSet<string>(_settings.FilterHashes, StringComparer.OrdinalIgnoreCase);
        if (known.Count == 0) return 0;
        int removed = 0;
        foreach (var item in ArchiveSniff.IterFiles(stage))
        {
            var digest = FileOps.FileSha256(item);
            if (digest.Length == 0 || !known.Contains(digest)) continue;
            var error = ShellInterop.RecyclePaths(new[] { item });
            if (error != null)
            {
                _log($"    - 哈希命中但回收站删除失败：{System.IO.Path.GetFileName(item)}（{error}）");
                continue;
            }
            removed++;
            _log($"    - 哈希命中，已移到回收站：{System.IO.Path.GetFileName(item)}");
        }
        return removed;
    }

    private string DeleteArchive(string archive)
    {
        var errors = new List<string>();
        foreach (var item in DeleteTargets(archive))
        {
            var error = ShellInterop.DeleteFile(item, _settings.RecycleBin);
            if (error.Length > 0) errors.Add($"{System.IO.Path.GetFileName(item)}: {error}");
        }
        return string.Join("; ", errors);
    }

    /// <summary>本次需要删除的原包与分卷兄弟（去重），供删包与单文件外移时的排除判断共用。</summary>
    private static List<string> DeleteTargets(string archive)
    {
        var targets = new List<string> { archive };
        targets.AddRange(VolumeSiblings(archive));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<string>();
        foreach (var item in targets)
        {
            if (seen.Contains(item)) continue;
            seen.Add(item);
            unique.Add(item);
        }
        return unique;
    }

    private static string? FullPathKey(string path)
    {
        try { return System.IO.Path.GetFullPath(path); }
        catch (Exception) { return null; }
    }

    private static HashSet<string> FullPathSet(IEnumerable<string>? paths)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (paths == null) return set;
        foreach (var p in paths)
        {
            var full = FullPathKey(p);
            if (full != null) set.Add(full);
        }
        return set;
    }

    private static List<string> VolumeSiblings(string archive)
    {
        var name = System.IO.Path.GetFileName(archive);
        var folder = System.IO.Path.GetDirectoryName(archive) ?? "";
        var found = new List<string>();

        var group = VolumeDetect.FindVolumeGroup(archive);
        if (group.Count > 0)
        {
            found.AddRange(group.Where(item => item != archive));
            return found;
        }

        var ext = System.IO.Path.GetExtension(archive).ToLowerInvariant();
        if (ext is ".zip" or ".7z")
        {
            var stem = System.IO.Path.GetFileNameWithoutExtension(archive);
            int number = 1;
            while (number < 10000)
            {
                var sibling = System.IO.Path.Combine(folder, $"{stem}.z{number:D2}");
                if (File.Exists(sibling)) { found.Add(sibling); number++; continue; }
                break;
            }
            return found;
        }

        var m = System.Text.RegularExpressions.Regex.Match(name, @"^(?<stem>.+)\.part(?<num>\d+)\.rar$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (m.Success)
        {
            var stem = m.Groups["stem"].Value;
            var width = m.Groups["num"].Value.Length;
            int number = 1;
            while (number < 10000)
            {
                var sibling = System.IO.Path.Combine(folder, $"{stem}.part{number.ToString().PadLeft(width, '0')}.rar");
                if (File.Exists(sibling))
                {
                    if (sibling != archive) found.Add(sibling);
                    number++;
                    continue;
                }
                break;
            }
            return found;
        }

        return found;
    }

    // ---- [新想法1] 多线程并行碰撞密码 ----

    private sealed class TrialResult
    {
        public bool Ok;
        public bool Warning;
        public string Message = "";
        public bool Cancelled;
    }

    /// <summary>
    /// [v4.1.0] 并行碰撞阶段的「只校验密码」引擎：用 SharpCompress 打开压缩包并读第一个加密条目的一小段，
    /// 不落盘、不真正解压（正确密码随后由 MemoryAccelExtractor.TryExtractWithPassword 走内存加速解压一次）。
    /// </summary>
    private sealed class PasswordVerifyEngine : IExtractEngine
    {
        private readonly Func<bool> _abort;
        public PasswordVerifyEngine(Func<bool> abort) { _abort = abort; }
        public string Name => "MemoryAccelVerify";
        public IExtractEngine Clone() => new PasswordVerifyEngine(_abort);
        public void Cancel() { }
        public (bool ok, bool warning, string message) Extract(string archive, string outDir, string password)
        {
            if (_abort()) return (false, false, CliEngine.CancelledMarker);
            return MemoryAccelExtractor.VerifyPassword(archive, password, _abort)
                ? (true, false, "密码校验通过")
                : (false, false, "密码错误");
        }
    }

    private sealed class TrialSlot
    {
        public int Index;
        public string Password = "";
        public IExtractEngine? Engine;
        public string? Stage;
        public Thread? Thread;
        public TrialResult? Result;
    }

    private sealed class ParallelTrialOutcome
    {
        public bool Cancelled;
        public TrialSlot? Winner;
        public int TriedCount;
        public string Fatal = "";
    }

    /// <summary>
    /// [v4.0.0] 有上限滑动窗口并行试解：每轮派发前实时重算并发度，在途线程数始终 ≤ degree；
    /// 任一槽位完成即刻补发下一个候选，消除分批屏障空等。每个候选独占 EngineFactory.BuildIndependent(_engine)
    /// 与 FileOps.MakeStageDir(parent)。候选顺序语义由「按 Index 升序收集结果」保证；
    /// 命中后取消所有 Index &gt; 命中者 的在途线程，等待 Index ≤ 命中者 的在途线程结束再收集。
    /// </summary>
    private ParallelTrialOutcome TryPasswordParallel(string archive, string parent, List<string> candidates,
        bool preTriedEmpty, (bool ok, bool warning, string message)? emptyProbe,
        double uncompressedSizeMB, List<string> reasons, ref int triedIndex,
        Func<IExtractEngine>? trialEngineFactory = null, Func<int>? degreeProvider = null)
    {
        var outcome = new ParallelTrialOutcome();
        var window = new List<TrialSlot>(); // 按 Index 升序：已派发但尚未收集/清理的槽位
        int nextIndex = 0;
        int lastDegree = 0;
        var lastDegreeLog = DateTime.MinValue;
        try
        {
            while (true)
            {
                if (Aborted)
                {
                    CancelSlots(window);
                    WaitSlots(window);
                    CleanupSlots(window, null);
                    _cancelled = true;
                    outcome.Cancelled = true;
                    return outcome;
                }

                // 每轮派发前按实时内存重算并发度；仅在档位变化时写一行简短日志并限频，避免内存抖动刷屏
                // 并行试解阶段内存加速对本条不生效（见上方说明），固定 false；校验模式改用轻量 CPU 自适应并发。
                int degree = Math.Max(1, degreeProvider != null
                    ? degreeProvider()
                    : ResolveParallelDegree(uncompressedSizeMB, false).Degree);
                if (lastDegree != 0 && degree != lastDegree)
                {
                    var now = DateTime.UtcNow;
                    if (now - lastDegreeLog >= TimeSpan.FromSeconds(1) || (degree == 1 && lastDegree > 1))
                    {
                        _log($"  · 并行试解并发度实时调整为 {degree}（在途 " +
                             $"{window.Count(s => s.Thread?.IsAlive == true)} / 已派发 {nextIndex}）");
                        lastDegreeLog = now;
                    }
                }
                lastDegree = degree;

                // 任一命中：取消 Index > 命中者 的线程，等待 Index ≤ 命中者 结束，按索引升序收集
                var hit = window.Where(s => s.Result?.Ok == true).OrderBy(s => s.Index).FirstOrDefault();
                if (hit != null)
                {
                    foreach (var s in window)
                        if (s.Index > hit.Index) TryCancelEngine(s.Engine);
                    foreach (var s in window)
                        if (s.Index <= hit.Index) WaitSlot(s);
                    if (Aborted)
                    {
                        CancelSlots(window);
                        WaitSlots(window);
                        CleanupSlots(window, null);
                        _cancelled = true;
                        outcome.Cancelled = true;
                        return outcome;
                    }
                    var prefix = window.Where(s => s.Index <= hit.Index).OrderBy(s => s.Index).ToList();
                    // 同时在途多个命中时，只取索引最靠前者为胜者，其余命中仅计数不覆盖结果
                    var winner = prefix.FirstOrDefault(s => s.Result?.Ok == true);
                    foreach (var s in prefix)
                        CollectSlot(s, reasons, ref triedIndex, outcome, ReferenceEquals(s, winner));
                    CancelSlots(window);
                    WaitSlots(window);
                    CleanupSlots(window, winner);
                    if (winner != null)
                        _log($"  · 并行试解命中第 {winner.Index + 1} 个密码，已取消其余试解线程并清理临时目录");
                    outcome.Winner = winner;
                    return outcome;
                }

                // 按索引升序收集已完成前缀；已收集的非胜者立刻清理，不积压 stage
                bool structural = false;
                for (int k = 0; k < window.Count; )
                {
                    var slot = window[k];
                    if (slot.Result == null)
                    {
                        if (slot.Thread?.IsAlive == true) break;
                        WaitSlot(slot);
                    }
                    window.RemoveAt(k);
                    if (CollectSlot(slot, reasons, ref triedIndex, outcome))
                    {
                        CancelSlots(window);
                        WaitSlots(window);
                        CleanupSlots(window, slot);
                        _log($"  · 并行试解命中第 {slot.Index + 1} 个密码，已取消其余试解线程并清理临时目录");
                        outcome.Winner = slot;
                        return outcome;
                    }
                    var r = slot.Result;
                    bool isStructural = r != null && !r.Cancelled && !CliEngine.IsCancelled(r.Message)
                        && IsStructuralError(ClassifyFailure(r.Message));
                    CleanupSlots(new[] { slot }, null);
                    if (isStructural) { structural = true; break; }
                }
                if (structural)
                {
                    CancelSlots(window);
                    WaitSlots(window);
                    CleanupSlots(window, null);
                    _log("    - 结构性错误，停止尝试其余密码");
                    return outcome;
                }

                // 滑动窗口补发：在途试解线程数始终 ≤ 当前实时 degree；
                // 同时限制 window 总槽位数，避免小索引候选长时间卡住时积压大量已结束槽位与空 stage 目录
                int running = window.Count(s => s.Thread?.IsAlive == true);
                while (running < degree && window.Count < degree + AdaptiveParallel.MaxDegree
                       && nextIndex < candidates.Count)
                {
                    int index = nextIndex++;
                    var slot = CreateTrialSlot(archive, parent, candidates[index], index,
                        preTriedEmpty, emptyProbe, trialEngineFactory);
                    window.Add(slot);
                    if (slot.Thread?.IsAlive == true) running++;
                }

                if (nextIndex >= candidates.Count && window.Count == 0) break;
                Thread.Sleep(10);
            }
        }
        catch (Exception ex)
        {
            outcome.Fatal = $"{ex.GetType().Name}: {ex.Message}";
            _log($"  ! 并行试解异常：{outcome.Fatal}");
            CancelSlots(window);
            WaitSlots(window);
            CleanupSlots(window, null);
        }
        return outcome;
    }

    /// <summary>构造单个试解槽位：空密码预试结果直接复用（不占线程），否则独占 Engine 与 stage 启动线程。</summary>
    private TrialSlot CreateTrialSlot(string archive, string parent, string password, int index,
        bool preTriedEmpty, (bool ok, bool warning, string message)? emptyProbe,
        Func<IExtractEngine>? trialEngineFactory = null)
    {
        var slot = new TrialSlot { Index = index, Password = password };
        // 空密码预试结果复用：不占线程、不重复调用引擎，日志/顺序仍按候选位置输出
        if (preTriedEmpty && password.Length == 0 && emptyProbe.HasValue)
        {
            slot.Result = new TrialResult
            {
                Ok = emptyProbe.Value.ok,
                Warning = emptyProbe.Value.warning,
                Message = emptyProbe.Value.message,
            };
            return slot;
        }
        IExtractEngine engine;
        string? trialStage;
        try
        {
            // 必须按同配置构造独立实例：CliEngine._proc 共享单字段不可跨线程复用
            engine = trialEngineFactory != null ? trialEngineFactory() : EngineFactory.BuildIndependent(_engine);
            trialStage = FileOps.MakeStageDir(parent);
        }
        catch (Exception ex)
        {
            slot.Result = new TrialResult { Message = $"{ex.GetType().Name}: {ex.Message}" };
            return slot;
        }
        if (trialStage == null)
        {
            slot.Result = new TrialResult { Message = $"无法在 {parent} 创建临时目录（可能无写权限）" };
            return slot;
        }
        slot.Engine = engine;
        slot.Stage = trialStage;
        RegisterTrialEngine(engine);
        var captured = slot;
        slot.Thread = new Thread(() =>
        {
            try
            {
                var (ok, warn, msg) = engine.Extract(archive, trialStage, password);
                bool cancelled = CliEngine.IsCancelled(msg) || Aborted;
                captured.Result = new TrialResult
                {
                    Ok = ok && !cancelled,
                    Warning = warn,
                    Message = msg,
                    Cancelled = cancelled,
                };
            }
            catch (Exception ex)
            {
                captured.Result = new TrialResult
                {
                    Message = $"{ex.GetType().Name}: {ex.Message}",
                    Cancelled = Aborted,
                };
            }
        })
        { IsBackground = true, Name = $"pwd-try-{index + 1}" };
        slot.Thread.Start();
        return slot;
    }

    /// <summary>按候选顺序收集一个已结束槽位的结果；返回 true 表示该槽位命中。</summary>
    private bool CollectSlot(TrialSlot slot, List<string> reasons, ref int triedIndex,
        ParallelTrialOutcome outcome, bool logHit = true)
    {
        triedIndex++;
        outcome.TriedCount++;
        var r = slot.Result;
        if (r == null) return false;
        if (r.Cancelled || CliEngine.IsCancelled(r.Message))
        {
            if (Aborted)
            {
                _cancelled = true;
                outcome.Cancelled = true;
            }
            return false; // 命中后主动取消的败者，不记为密码失败
        }
        if (r.Ok)
        {
            if (logHit)
                _log($"    - 第 {triedIndex} 个密码（{PasswordRules.DisplayPassword(slot.Password)}）命中（并行试解）");
            return true;
        }
        var reason = ClassifyFailure(r.Message);
        reasons.Add(reason);
        _log($"    - 第 {triedIndex} 个密码（{PasswordRules.DisplayPassword(slot.Password)}）失败：{reason}");
        return false;
    }

    private static void TryCancelEngine(IExtractEngine? engine)
    {
        if (engine == null) return;
        try { engine.Cancel(); } catch (Exception) { }
    }

    private static void CancelSlots(IEnumerable<TrialSlot?> slots)
    {
        foreach (var slot in slots)
            if (slot != null) TryCancelEngine(slot.Engine);
    }

    private static void WaitSlot(TrialSlot slot)
    {
        var thread = slot.Thread;
        if (thread == null) return;
        try { if (thread.IsAlive) thread.Join(5000); } catch (Exception) { }
    }

    private static void WaitSlots(IEnumerable<TrialSlot?> slots)
    {
        foreach (var slot in slots)
            if (slot != null) WaitSlot(slot);
    }

    private void CleanupSlots(IEnumerable<TrialSlot?> slots, TrialSlot? keepWinner)
    {
        foreach (var slot in slots)
        {
            if (slot == null) continue;
            if (!ReferenceEquals(slot, keepWinner))
            {
                TryCancelEngine(slot.Engine);
                WaitSlot(slot);
                if (slot.Stage != null) TryDeleteDir(slot.Stage);
            }
            if (slot.Engine != null) UnregisterTrialEngine(slot.Engine);
        }
    }

    private static void TryDeleteDir(string path)
    {
        // [v4.1.6] 用强制删除（先清只读属性），避免含只读文件的临时目录删不掉而残留
        FileOps.DeleteTreeForce(path);
    }

    public static string ClassifyFailure(string? text)
    {
        var low = (text ?? "").ToLowerInvariant();
        if (low.Contains("invalid password") || low.Contains("wrong password") || (text ?? "").Contains("密码错误"))
            return "密码错误";
        if (low.Contains("password is needed"))
            return "需要密码（当前试的是空密码）";
        if (low.Contains("unknown archive") || low.Contains("cannot open the file as archive") ||
            low.Contains("can not open the file as archive"))
            return "不是有效的压缩包（或文件已损坏）";
        if (low.Contains("cannot read archive data"))
            return "无法读取压缩包数据（可能缺少分卷）";
        if (low.Contains("crc") && low.Contains("error"))
            return "CRC 校验失败（密码错误或文件损坏）";
        if (low.Contains("data error"))
            return "数据错误（密码错误或文件损坏）";
        if (low.Contains("unsupported method") || low.Contains("unsupported"))
            return "不支持的压缩/加密算法";
        if (low.Contains("headers error"))
            return "文件头错误（可能密码错误或已损坏）";
        return "解压失败";
    }

    public static bool IsStructuralError(string reason) => reason is
        "不是有效的压缩包（或文件已损坏）" or
        "无法读取压缩包数据（可能缺少分卷）" or
        "不支持的压缩/加密算法";
}
