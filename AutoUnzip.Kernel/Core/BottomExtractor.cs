using System.IO;

namespace AutoUnzip.Kernel;

/// <summary>
/// [v3.6.0+] 直接解压到底模式：
///   1) 自动、静默调用 apate(AT) / restoreab(RE) 插件解除伪装（有插件才用，不显示插件界面）；
///   2) 解除伪装后正常走解压流程（密码规则、强转模式等沿用主流程）；
///   3) 每次解压成功后、进入下一个队列项之前：
///      - 强转模式开启：先判断本次解压出的文件是否「到底」——
///          · 媒体格式 ≥ 2 种（JPG 与视频，或不同视频格式）且媒体文件数 &gt; 5；
///          · 或仅单一媒体格式且媒体文件数 &gt; 10；
///        达到即判定到底，停止递归、继续下一个队列项；未达到则把本次解压出的每个文件再走一遍强转流程；
///      - 强转模式关闭：遇到非压缩包（且不是可解除伪装的插件文件）直接跳过，只递归解压压缩包。
///   4) 递归在当前队列项内完成，不再二次入队；按「解压前/后目录快照差异」只递归本次新产生/变更的文件，
///      并记录已访问路径，避免二次/多次套娃。
/// </summary>
public sealed class BottomExtractor
{
    private readonly Processor _processor;
    private readonly PluginRunner _pluginRunner;
    private readonly SettingsStore _settings;
    private readonly Action<string> _log;
    private readonly Func<bool> _abort;

    private PluginInfo? _apate;
    private PluginInfo? _restoreab;
    private readonly HashSet<string> _visited = new(StringComparer.OrdinalIgnoreCase);
    private string _matchedPassword = "";
    private int _extractCount;
    private string? _topOutput;
    private bool _bottomReached;
    private bool _cancelled;
    // [第四节 新想法 3] 全局自定义输出目录：到底模式递归时保持同一落点
    private string? _outputDir;
    // [v4.0.2+] 本批次固定归档容器（输出目录\来源名；自定义输出时由顶层固定，递归全程复用）
    private string? _customTargetDir;
    // [v4.0.10] 到底模式拖入的原始文件夹（顶层 bottom_root 的 extractRoot）及处理前已有文件：
    // 递归解压内层压缩包时 placeMode 会退化为 archive、丢失 bottom_root 上下文，
    // 导致最终只剩一个文件时仍保留内层名（如 1.mp4）；全部递归结束后按原文件夹名统一收尾。
    private string? _bottomRoot;
    private readonly HashSet<string> _bottomRootInitialFiles = new(StringComparer.OrdinalIgnoreCase);
    // [v4.1.0] 直接拖入单个文件（含 apate/restoreab 伪装链）：记录源文件与所在目录处理前快照，
    // 全部递归结束后若本次只产出 1 个文件，则摊平中间文件夹并改名为「原文件名主干 + 实际后缀」。
    private string? _directSourcePath;
    private string? _directSourceDir;
    private Dictionary<string, (long Size, long Ticks)>? _directBefore;
    private HashSet<string>? _directInitialDirs;
    // [异主干配对] 已试拼验证的完整分卷组，透传给 Processor.ProcessOne
    private List<string>? _forcedVolumeGroup;

    private static readonly HashSet<string> JpgExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif",
    };

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".mpg", ".mpeg", ".mpe",
        ".rmvb", ".rm", ".ts", ".m2ts", ".mts", ".3gp", ".3g2", ".f4v", ".vob", ".asf", ".ogv", ".divx",
    };

    public BottomExtractor(Processor processor, PluginRunner pluginRunner, SettingsStore settings,
        Action<string> log, Func<bool> abort)
    {
        _processor = processor;
        _pluginRunner = pluginRunner;
        _settings = settings;
        _log = log;
        _abort = abort;
    }

    // ==================== 到底判定 ====================

    /// <summary>媒体格式分类：JPG 归为一类 "jpg"；视频按扩展名各自一类；其余返回空串。</summary>
    private static string MediaKind(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        if (JpgExts.Contains(ext)) return "jpg";
        if (VideoExts.Contains(ext)) return ext.ToLowerInvariant();
        return "";
    }

    /// <summary>
    /// 判断一组解压产物是否已经「到底」：
    ///   ① 媒体格式 ≥ 2 种 且 媒体文件总数 &gt; 5；
    ///   ② 单一媒体格式 且 媒体文件总数 &gt; 10。
    /// </summary>
    public static bool IsBottomReached(IEnumerable<string> files, out int mediaCount, out int kinds)
    {
        var kindSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        mediaCount = 0;
        foreach (var file in files)
        {
            var kind = MediaKind(file);
            if (kind.Length == 0) continue;
            mediaCount++;
            kindSet.Add(kind);
        }
        kinds = kindSet.Count;
        return (kinds >= 2 && mediaCount > 5) || (kinds == 1 && mediaCount > 10);
    }

    // ==================== 入口 ====================

    public FileReport Process(string path, IEnumerable<string>? batchPaths = null, string placeMode = "archive",
        string? extractRoot = null, string? outputDir = null, List<string>? forcedVolumeGroup = null)
    {
        _outputDir = outputDir;
        _forcedVolumeGroup = forcedVolumeGroup;
        // 顶层固定唯一归档容器：拖入文件夹→原文件夹名、直接拖包/多包→包主干名、输出目录==源目录→输出目录本身
        _customTargetDir = Processor.ResolveCustomTargetDir(outputDir, path, placeMode, extractRoot);
        _bottomRoot = null;
        _bottomRootInitialFiles.Clear();
        _directSourcePath = null;
        _directSourceDir = null;
        _directBefore = null;
        _directInitialDirs = null;
        if (placeMode == "bottom_root" && !string.IsNullOrEmpty(extractRoot) && Directory.Exists(extractRoot))
        {
            try
            {
                _bottomRoot = Path.GetFullPath(extractRoot)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                foreach (var f in Directory.EnumerateFiles(_bottomRoot, "*", SearchOption.AllDirectories))
                {
                    try { _bottomRootInitialFiles.Add(Path.GetFullPath(f)); }
                    catch (Exception) { }
                }
            }
            catch (Exception) { _bottomRoot = null; }
        }
        else if (placeMode == "archive" && string.IsNullOrEmpty(outputDir) && string.IsNullOrEmpty(_outputDir)
                 && File.Exists(path))
        {
            try
            {
                var fullSource = Path.GetFullPath(path);
                var dir = Path.GetDirectoryName(fullSource);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    _directSourcePath = fullSource;
                    _directSourceDir = dir;
                    _directBefore = SnapshotDir(dir, true);
                    _directInitialDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories))
                    {
                        try { _directInitialDirs.Add(Path.GetFullPath(d)); }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception)
            {
                _directSourcePath = null; _directSourceDir = null; _directBefore = null; _directInitialDirs = null;
            }
        }
        _visited.Clear();
        _matchedPassword = "";
        _extractCount = 0;
        _topOutput = null;
        _bottomReached = false;
        _cancelled = false;
        _apate = null;
        _restoreab = null;

        // 每次处理都重新扫描 mod/（插件可随时增删）；到底模式不依赖「启用插件」开关，也不打开插件界面
        try
        {
            var infos = PluginScanner.Scan(_settings);
            _apate = infos.FirstOrDefault(IsApatePlugin);
            _restoreab = infos.FirstOrDefault(IsRestoreabPlugin);
        }
        catch (Exception) { }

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
        _log($"■ {System.IO.Path.GetFileName(path)}  ({size})  [到底模式]");
        if (_apate != null || _restoreab != null)
        {
            var names = new List<string>();
            if (_apate != null) names.Add($"apate(AT)");
            if (_restoreab != null) names.Add($"restoreab(RE)");
            _log($"  · 到底模式可用解除伪装插件：{string.Join(" + ", names)}");
        }
        else
        {
            _log("  · 到底模式：未发现 apate(AT) / restoreab(RE) 插件，不执行解除伪装");
        }

        EntryResult res;
        try
        {
            res = ProcessFile(path, placeMode, extractRoot, batchPaths?.ToList(), topLevel: true, outputDir);
        }
        catch (Exception ex)
        {
            _log("  ! 到底模式处理异常：\n" + ex);
            return new FileReport(path, "failed", $"{ex.GetType().Name}: {ex.Message}");
        }

        if (_cancelled || _abort())
            return new FileReport(path, "cancelled", "已取消");
        if (res.Skipped)
            return new FileReport(path, "skipped", res.Detail.Length > 0 ? res.Detail : "非压缩包，已跳过");
        if (!res.Ok)
            return new FileReport(path, "failed", res.Detail.Length > 0 ? res.Detail : "处理失败");

        // [v4.0.10] 递归全部结束后统一收尾：原拖入文件夹只剩本次解压产出的单个文件时，
        // 按「原文件夹名 + 后缀」改名放到上一层并删除该文件夹（与 PlaceBottomRoot 单文件规则一致）。
        TryFinalizeBottomSingleFile(res);
        // [v4.1.0] 直接拖入单个文件（含伪装还原链）：本次只产出 1 个文件时摊平中间文件夹并改名为原文件名
        TryFinalizeDirectFileSingle(res);
        // [v4.1.3] 收尾补充判定：部分路径（RE 直接还原出多个普通媒体文件、多层内层包逐层产出、
        // 或单次 Expand 产物被伪装候选过滤后剩余不足）不会在 Expand 里触发到底，
        // 但本次最终产物已经满足到底条件——这里按最终产物再判一次，确保每个队列项都如实显示「已到底」。
        if (!_bottomReached) TryMarkBottomFromFinals(res);

        var layers = _extractCount > 0 ? $"共解压 {_extractCount} 次" : "已处理";
        var tail = _bottomReached ? "，已到底" : "";
        var summary = _extractCount == 0 && res.Detail.Length > 0
            ? $"到底模式：{res.Detail}"
            : $"到底模式：解压完成（{layers}{tail}）";
        return new FileReport(path, "success", summary, _topOutput ?? res.Output, _matchedPassword);
    }

    private sealed class EntryResult
    {
        public bool Ok;
        public bool Skipped;
        public string Detail = "";
        public string? Output;

        public static EntryResult Success(string? output, string detail = "") =>
            new() { Ok = true, Output = output, Detail = detail };
        public static EntryResult Fail(string detail) =>
            new() { Ok = false, Detail = detail };
        public static EntryResult Skip(string detail) =>
            new() { Ok = false, Skipped = true, Detail = detail };
    }

    private sealed class RevealResult
    {
        public bool Ok;
        public string Error = "";
        public List<string> Files = new();

        public static RevealResult Success(List<string> files) =>
            new() { Ok = true, Files = files };
        public static RevealResult Fail(string error) =>
            new() { Ok = false, Error = error };
    }

    private static bool IsApatePlugin(PluginInfo info) =>
        info.Id.Contains("apate", StringComparison.OrdinalIgnoreCase) ||
        info.Name.Contains("apate", StringComparison.OrdinalIgnoreCase);

    private static bool IsRestoreabPlugin(PluginInfo info) =>
        info.Id.Contains("restoreab", StringComparison.OrdinalIgnoreCase) ||
        info.Name.Contains("restoreab", StringComparison.OrdinalIgnoreCase);

    private static string SafeFull(string path)
    {
        try { return System.IO.Path.GetFullPath(path); }
        catch (Exception) { return path; }
    }

    // ==================== 单文件处理（压缩包 / 伪装 / 非压缩包） ====================

    private EntryResult ProcessFile(string path, string placeMode, string? extractRoot, List<string>? pool,
        bool topLevel, string? outputDir = null)
    {
        outputDir ??= _outputDir;
        if (_abort()) { _cancelled = true; return EntryResult.Fail("已取消"); }
        if (!File.Exists(path)) return EntryResult.Skip("文件不存在");

        var full = SafeFull(path);
        if (!_visited.Add(full))
        {
            _log($"  · 跳过（已处理过，避免重复套娃）：{System.IO.Path.GetFileName(path)}");
            return EntryResult.Skip("已处理过");
        }

        // 1) 非压缩包头：按格式特征判断并静默调用 at(apate) / re(restoreab) 解除伪装。
        // [v4.1.5] 识别顺序改为「结构强特征优先，命名可疑兜底」：
        //   ① apate 结构命中（apate 文件内部也含压缩包字节，必须先于 RE 判定）；
        //   ② RE 结构命中（PDF/图片前缀 + 合法内嵌容器，不再依赖 .pdf 后缀）；
        //   ③ apate 命名可疑（.7z.mp4 / .mp4.mp4.mp4）最后尝试，失败继续常规流程。
        // [v4.2.8] 已由分卷预检验证的异名 zip 分卷主卷（如 1111.zip，文件头可能是续接压缩数据而非 PK）
        // 必须直接交给 Processor 按分卷组处理，不能先走 apate/restoreab 伪装识别（否则会被误当伪装剥壳）。
        bool isForcedVolumeMember = _forcedVolumeGroup != null && _forcedVolumeGroup.Count > 0 &&
            _forcedVolumeGroup.Any(p => string.Equals(SafeFull(p), full, StringComparison.OrdinalIgnoreCase));
        if (!isForcedVolumeMember && !ArchiveSniff.HeaderIsArchive(path))
        {
            if (_apate != null && ApateSniff.IsApateFile(path))
            {
                var handled = TryApatePath(path, structural: true);
                if (handled != null) return handled;
            }
            if (_restoreab != null && IsRestoreabCandidate(path))
            {
                // [v4.2.0] 简单「完整前缀 + 未加密 ZIP」与 copy /b 同形：统一交给结构定位；
                // RE 插件专注偏移异常（绝对/混合偏移）与加密包
                var simpleLoc = PrefixStripLocator.Inspect(path);
                bool locatorHandles = simpleLoc.Matched && simpleLoc.Offset > 0 && !simpleLoc.IsEncrypted;
                if (!locatorHandles)
                {
                    var forced = TryRevealWithRestoreab(path);
                    if (forced != null) return forced;
                }
            }
            if (_apate != null && ApateSniff.IsApateSuspectedName(path))
            {
                var handled = TryApatePath(path, structural: false);
                if (handled != null) return handled;
            }
        }

        // 2) 普通压缩包 / 结构定位候选 / 强转候选 / 跳过
        var archiveLike = ArchiveSniff.IsProbablyArchive(path) || ArchiveSniff.HeaderIsArchive(path);
        if (!archiveLike)
        {
            // [v4.2.0] 默认正常模式也支持 copy /b 前缀伪装与后缀错/丢：先按字节定位
            var located = PrefixStripLocator.Inspect(path);
            if (located.Matched)
            {
                _log($"  · 结构定位：{located.Reason}");
                archiveLike = true;
            }
        }
        if (!archiveLike)
        {
            if (!_settings.StrongMode)
            {
                _log($"  · 跳过非压缩包：{System.IO.Path.GetFileName(path)}");
                return EntryResult.Skip("非压缩包，已跳过");
            }
            if (ArchiveSniff.SniffKindDeep(path).Length == 0)
            {
                _log($"  · 跳过非压缩包（文件头和尾部都没有压缩格式特征）：{System.IO.Path.GetFileName(path)}");
                return EntryResult.Skip("非压缩包，已跳过");
            }
        }

        // 解压前快照（只针对可能产生输出的目录），成功后用差异精确找出本次新产生/变更的文件
        var scopes = BuildSnapScopes(path, placeMode, extractRoot, topLevel, outputDir);
        var before = SnapshotScopes(scopes);
        if (_abort()) { _cancelled = true; return EntryResult.Fail("已取消"); }

        var report = _processor.ProcessOne(path, pool, placeMode, extractRoot, outputDir, _customTargetDir, _forcedVolumeGroup);
        if (_abort()) { _cancelled = true; return EntryResult.Fail("已取消"); }
        if (report.Status != "success")
        {
            var detail = report.Detail.Length > 0 ? report.Detail : "解压失败";
            return EntryResult.Fail(detail);
        }

        _extractCount++;
        if (_matchedPassword.Length == 0 && !string.IsNullOrEmpty(report.MatchedPassword))
            _matchedPassword = report.MatchedPassword;
        if (_topOutput == null && !string.IsNullOrEmpty(report.OutputPath))
            _topOutput = report.OutputPath;
        // [v4.2.4] 顶层产物若是伪装文件（如 PDF/视频前缀拼接），解除伪装后源文件被删除、目录被替换，
        // 旧 _topOutput 指向已不存在的路径，导致收尾复核（TryMarkBottomFromFinals）与结果输出路径失效。
        else if (!string.IsNullOrEmpty(_topOutput) && !File.Exists(_topOutput) && !Directory.Exists(_topOutput)
                 && !string.IsNullOrEmpty(report.OutputPath))
            _topOutput = report.OutputPath;

        var produced = DiffScopes(scopes, before, report.OutputPath);
        if (produced.Count > 0)
            _log($"  · 本次解压产出 {produced.Count} 个文件");
        Expand(produced);
        if (_cancelled) return EntryResult.Fail("已取消");
        return EntryResult.Success(report.OutputPath);
    }

    /// <summary>[v4.1.5] 到底模式调用 at 插件解除 apate 伪装；失败返回 null 让调用方继续常规流程。</summary>
    private EntryResult? TryApatePath(string path, bool structural)
    {
        var name = System.IO.Path.GetFileName(path);
        _log(structural
            ? $"  · 识别为 apate 伪装，调用 at 插件解除伪装：{name}"
            : $"  · 后缀疑似 apate 伪装（如 .7z.mp4 / .mp4.mp4.mp4），优先调用 at 插件解除伪装：{name}");
        var rev = RevealApate(path);
        if (rev.Ok)
        {
            var handled = HandleRevealedSeeds(path, rev.Files);
            if (handled.Ok && !_cancelled) DeleteDisguiseSource(path, "apate");
            return handled;
        }
        if (_cancelled) return EntryResult.Fail("已取消");
        _log($"  · at 插件解除伪装失败：{rev.Error}（继续按普通流程处理）");
        return null;
    }

    /// <summary>
    /// [v4.1.5] RE 伪装候选：优先按内容结构识别（PDF/图片前缀 + 合法 ZIP EOCD/中央目录或 RAR/7z 容器）；
    /// 结构未命中时再兼容用户配置的「RE 优先」后缀 + 全文压缩包签名兜底。
    /// </summary>
    private bool IsRestoreabCandidate(string path)
    {
        try
        {
            if (RestoreabSniff.IsMergedArchive(path, deepForImages: false)) return true;
            return IsRestoreabPrioritySuffix(path) && ArchiveSniff.ContainsEmbeddedArchiveDeep(path);
        }
        catch (Exception) { return false; }
    }

    /// <summary>解除伪装后对插件产物依次处理：压缩包正常解压并递归；普通文件直接作为最终产物。</summary>
    private EntryResult HandleRevealedSeeds(string source, List<string> seeds)
    {
        if (seeds.Count == 0) return EntryResult.Fail("插件未返回产物");
        string? firstOutput = null;
        var details = new List<string>();
        foreach (var seed in seeds)
        {
            if (_abort()) { _cancelled = true; return EntryResult.Fail("已取消"); }
            if (!File.Exists(seed)) continue;
            if (ArchiveSniff.HeaderIsArchive(seed) || ArchiveSniff.IsProbablyArchive(seed) || PrefixStripLocator.Inspect(seed).Matched)
            {
                var r = ProcessFile(seed, "archive", null, seeds, topLevel: false);
                if (_cancelled) return EntryResult.Fail("已取消");
                if (!r.Ok)
                {
                    details.Add(r.Detail);
                    continue;
                }
                firstOutput ??= r.Output;
            }
            else if (LooksLikeDisguiseCandidate(seed))
            {
                // [v4.0.6] 还原出的文件本身还是可解除伪装的伪装文件（如 B 层里再套一层 RE/AT 伪装）：
                // 继续走静默解除 + 解压，而不是当普通文件停在这里。
                _log($"  · 还原产物仍是伪装文件，继续解除：{System.IO.Path.GetFileName(seed)}");
                var r = ProcessFile(seed, "archive", null, seeds, topLevel: false);
                if (_cancelled) return EntryResult.Fail("已取消");
                if (!r.Ok)
                {
                    details.Add(r.Detail);
                    continue;
                }
                firstOutput ??= r.Output;
            }
            else
            {
                // 普通文件（非压缩包）：解除伪装的结果本身就是最终产物
                _visited.Add(SafeFull(seed));
                _topOutput ??= seed;
                firstOutput ??= seed;
                _log($"  · 已解除伪装得到普通文件：{System.IO.Path.GetFileName(seed)}");
            }
        }
        if (details.Count > 0) return EntryResult.Fail(details[0]);
        firstOutput ??= seeds.FirstOrDefault(File.Exists);
        if (firstOutput != null) _topOutput ??= firstOutput;
        return EntryResult.Success(firstOutput, "已解除伪装");
    }

    /// <summary>解压成功后按强转开关处理本次产物：到底判定 / 逐文件强转递归 / 非压缩包跳过。</summary>
    private void Expand(List<string> produced)
    {
        if (produced.Count == 0) return;
        if (_abort()) { _cancelled = true; return; }

        if (_settings.StrongMode)
        {
            // 先排除可被插件/结构定位解除伪装的“假媒体”文件（apate 伪装成 .mp4、restoreab 合并的 .jpg、
            // [v4.2.4] 简单拼接的视频/图片 + ZIP/RAR/7z），它们解出来后仍需继续走解除伪装/解压，不应计入到底媒体数
            var judgeFiles = produced.Where(f => !LooksLikeDisguiseCandidate(f)).ToList();
            if (IsBottomReached(judgeFiles, out var media, out var kinds))
            {
                _bottomReached = true;
                _log($"  · 判定到底：媒体文件 {media} 个（{kinds} 种格式），停止继续解压，走下一个队列项");
                return;
            }
            var pool = new List<string>(produced);
            foreach (var file in produced)
            {
                if (_abort()) { _cancelled = true; return; }
                if (!File.Exists(file)) continue;
                // 每个文件都再走一遍（含强转的）解压流程
                ProcessFile(file, "archive", null, pool, topLevel: false);
                if (_cancelled) return;
            }
            return;
        }

        // 强转模式关闭：只递归压缩包 / 可解除伪装的插件文件；其余非压缩包直接跳过
        var pool2 = new List<string>(produced);
        foreach (var file in produced)
        {
            if (_abort()) { _cancelled = true; return; }
            if (!File.Exists(file)) continue;
            bool archiveLike = ArchiveSniff.HeaderIsArchive(file) || ArchiveSniff.IsProbablyArchive(file);
            if (!archiveLike)
            {
                try { archiveLike = PrefixStripLocator.Inspect(file).Matched; } catch (Exception) { }
            }
            bool disguiseLike = !archiveLike && LooksLikeDisguiseCandidate(file);
            if (archiveLike || disguiseLike)
            {
                ProcessFile(file, "archive", null, pool2, topLevel: false);
                if (_cancelled) return;
            }
            else
            {
                _visited.Add(SafeFull(file));
                _log($"  · 跳过非压缩包：{System.IO.Path.GetFileName(file)}");
            }
        }
    }

    /// <summary>
    /// [v4.1.3] 按本次最终产物复核是否已到底（只看本次新产出的文件；排除拖入前已有文件与直接拖入的源文件）。
    /// 只要最终产物满足 IsBottomReached 条件即标记 _bottomReached 并记录日志。
    /// </summary>
    private void TryMarkBottomFromFinals(EntryResult res)
    {
        List<string> files;
        try
        {
            var target = _topOutput ?? res.Output;
            if (!string.IsNullOrEmpty(target) && Directory.Exists(target))
            {
                files = ArchiveSniff.IterFiles(target, 5000).ToList();
            }
            else if (!string.IsNullOrEmpty(target) && File.Exists(target))
            {
                // 产物是单个文件（如 RE 直接还原出的普通文件）：只有存在快照可排除已有文件时才统计所在目录，否则只看该文件
                if (_bottomRoot != null && Directory.Exists(_bottomRoot))
                    files = ArchiveSniff.IterFiles(_bottomRoot, 5000).ToList();
                else if (_directBefore != null && _directSourceDir != null && Directory.Exists(_directSourceDir))
                    files = ArchiveSniff.IterFiles(_directSourceDir, 5000).ToList();
                else
                    files = new List<string> { target };
            }
            else if (_bottomRoot != null && Directory.Exists(_bottomRoot))
            {
                files = ArchiveSniff.IterFiles(_bottomRoot, 5000).ToList();
            }
            else
            {
                return;
            }
            if (_bottomRoot != null && _bottomRootInitialFiles.Count > 0)
            {
                files = files.Where(f => !_bottomRootInitialFiles.Contains(SafeFull(f))).ToList();
            }
            if (_directBefore != null)
            {
                files = files.Where(f => !_directBefore.ContainsKey(SafeFull(f))).ToList();
            }
            if (_directSourcePath != null)
            {
                var srcFull = SafeFull(_directSourcePath);
                files = files.Where(f => !string.Equals(SafeFull(f), srcFull, StringComparison.OrdinalIgnoreCase)).ToList();
            }
        }
        catch (Exception) { return; }
        if (files.Count == 0) return;
        if (IsBottomReached(files, out var media, out var kinds))
        {
            _bottomReached = true;
            _log($"  · 判定到底：最终产物媒体文件 {media} 个（{kinds} 种格式），停止继续解压，走下一个队列项");
        }
    }

    private bool LooksLikeDisguiseCandidate(string file)
    {
        try
        {
            if (_apate != null && (ApateSniff.IsApateFile(file) || ApateSniff.IsApateSuspectedName(file))) return true;
            // [v4.1.5] re 按格式特征识别（PDF/图片前缀 + 内嵌容器），不再只认 .pdf 后缀。
            if (_restoreab != null && !ArchiveSniff.HeaderIsArchive(file) && IsRestoreabCandidate(file)) return true;
            // [v4.2.4] 简单拼接（copy /b 视频/图片 + ZIP/RAR/7z）：扩展名是媒体、内容其实是压缩包，
            // 不应计入「到底」媒体数，交给结构定位解压后继续递归。
            if (!ArchiveSniff.HeaderIsArchive(file) && !ArchiveSniff.IsProbablyArchive(file)
                && PrefixStripLocator.Inspect(file).Matched) return true;
        }
        catch (Exception) { }
        return false;
    }

    /// <summary>尝试用 re 插件解除伪装并处理产物；返回 null 表示没成功（调用方继续后续流程）。</summary>
    private EntryResult? TryRevealWithRestoreab(string path)
    {
        _log($"  · 尝试调用 re 插件解除伪装：{System.IO.Path.GetFileName(path)}");
        var rev = RevealRestoreab(path);
        if (rev.Ok)
        {
            var handled = HandleRevealedSeeds(path, rev.Files);
            if (handled.Ok && !_cancelled) DeleteDisguiseSource(path, "restoreab");
            return handled;
        }
        if (_cancelled) return EntryResult.Fail("已取消");
        _log($"  · re 插件未还原出内容：{rev.Error}");
        return null;
    }

    /// <summary>
    /// [v4.0.9] 默认「RE 优先」文件后缀；[v4.1.3] re 解密的合并文件目前只会伪装成 .pdf，
    /// 因此默认只保留 .pdf（历史上的一长串后缀见 Legacy 常量，仅用于 settings.json 自动迁移）。
    /// </summary>
    public const string RestoreabPrioritySuffixesDefault = ".pdf";

    /// <summary>[v4.0.9~v4.1.2] 旧版默认后缀列表：加载旧 settings.json 时自动替换为只含 .pdf 的新默认。</summary>
    public const string RestoreabPrioritySuffixesLegacyDefault =
        ".pdf;.png;.jpg;.jpeg;.webp;.bmp;.gif;.tif;.tiff;.mp4;.mkv;.avi;.mov;.wmv;.flv;.m4v;.mp3;.flac;.wav;.txt;.doc;.docx;.xls;.xlsx;.ppt;.pptx";

    /// <summary>读取「RE 优先」后缀列表（settings.json 的 restoreab_priority_suffixes；留空=禁用该规则）。</summary>
    public List<string> RestoreabPrioritySuffixes()
    {
        var raw = RestoreabPrioritySuffixesDefault;
        try
        {
            if (_settings.Data.TryGetValue("restoreab_priority_suffixes", out var v) && v is string s)
                raw = s;
        }
        catch (Exception) { }
        var list = new List<string>();
        foreach (var part in raw.Split(new[] { ';', ',', '，', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var ext = part.Trim().ToLowerInvariant();
            if (ext.Length == 0) continue;
            if (!ext.StartsWith(".")) ext = "." + ext;
            if (!list.Contains(ext)) list.Add(ext);
        }
        return list;
    }

    /// <summary>文件后缀是否命中「RE 优先」规则。</summary>
    public bool IsRestoreabPrioritySuffix(string path)
    {
        try
        {
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ext.Length == 0) return false;
            return RestoreabPrioritySuffixes().Contains(ext);
        }
        catch (Exception) { return false; }
    }

    // ==================== 插件静默解除伪装 ====================

    private RevealResult RevealApate(string source)
    {
        var info = _apate!;
        int rounds = 5;
        if (_settings.Data.TryGetValue("apate_rounds", out var ar) && int.TryParse(ar?.ToString(), out var rv))
            rounds = Math.Clamp(rv, 1, 10);
        var sourceDir = System.IO.Path.GetDirectoryName(source) ?? "";
        var current = source;
        var workdirs = new List<string>();
        // [v4.1.5] 插件默认只接受还原出压缩包的结果；多层 apate 的中间层（仍是 mp4 壳）会被直接拒绝。
        // 必须传 allow_non_archive=true 让插件把还原结果交出来，再由主程序按内容结构判断是否还有下一层。
        var revealOptions = new Dictionary<string, object?> { ["allow_non_archive"] = true };
        bool sourceStructural = ApateSniff.IsApateFile(source);
        try
        {
            for (int round = 0; round < rounds; round++)
            {
                if (_abort()) { _cancelled = true; return RevealResult.Fail("已取消"); }
                _log($"    [at] 第 {round + 1}/{rounds} 轮解除伪装…");
                var result = _pluginRunner.RunOnCopy(info.Name, current, "", revealOptions);
                if (result.Workdir.Length > 0) workdirs.Add(result.Workdir);
                if (!result.Ok)
                    return RevealResult.Fail(result.Error.Length > 0 ? result.Error : "插件执行失败");
                var restored = result.Output;
                if (restored.Length == 0 || !File.Exists(restored))
                    return RevealResult.Fail("插件未返回还原结果");

                if (ArchiveSniff.HeaderIsArchive(restored))
                {
                    var ext = FileTypes.KindExt.GetValueOrDefault(ArchiveSniff.SniffKind(restored), System.IO.Path.GetExtension(restored));
                    if (ext.Length == 0) ext = System.IO.Path.GetExtension(restored);
                    if (ext.Length == 0) ext = ".zip";
                    var stem = FileOps.RestoredArchiveStem(source);
                    var dest = FileOps.UniqueTarget(sourceDir, $"{stem}{ext}");
                    File.Move(restored, dest);
                    _log($"    [at] 已还原为压缩包：{System.IO.Path.GetFileName(dest)}");
                    return RevealResult.Success(new List<string> { dest });
                }

                // [v4.1.5] 插件的 intermediate 标志在 allow_non_archive=true 下只要还原结果不是压缩包就会为真
                // （普通文本/doc 伪装也会被标 intermediate），不能据此判断是否还有下一层 apate。
                // 改为按内容结构判断：还原产物仍满足 apate 尾部标记 + 面具头 + 逆序原始头结构 → 继续剥下一层。
                if (ApateSniff.IsApateFile(restored))
                {
                    if (round < rounds - 1)
                    {
                        var work = result.Workdir.Length > 0 ? result.Workdir : System.IO.Path.GetDirectoryName(restored)!;
                        var mid = System.IO.Path.Combine(work, $"mid_{round + 1}.bin");
                        File.Copy(restored, mid, true);
                        current = mid;
                        continue;
                    }
                    return RevealResult.Fail("达到最大轮数仍未解除完伪装");
                }

                // 非压缩包结果：只有源文件结构上确实是 apate 伪装才接受为普通文件（如 txt 被套壳）；
                // 仅靠命名疑似、结构未命中的文件若还原出非压缩包内容则放弃，避免误判产出垃圾。
                if (!sourceStructural)
                    return RevealResult.Fail("还原结果不是压缩包且源文件不是有效 apate 伪装，已放弃");

                var plainStem = FileOps.RestoredArchiveStem(source);
                if (System.IO.Path.GetExtension(plainStem).Length == 0)
                    plainStem += ApateSniff.GuessExtension(restored);
                var destPlain = FileOps.UniqueTarget(sourceDir, plainStem);
                File.Move(restored, destPlain);
                _log($"    [at] 已解除伪装（非压缩包）：{System.IO.Path.GetFileName(destPlain)}");
                return RevealResult.Success(new List<string> { destPlain });
            }
            return RevealResult.Fail("解除次数用尽");
        }
        catch (Exception ex)
        {
            return RevealResult.Fail(ex.Message);
        }
        finally
        {
            foreach (var w in workdirs) PluginRunner.CleanupPluginWork(w);
        }
    }

    private RevealResult RevealRestoreab(string source)
    {
        var info = _restoreab!;
        var sourceDir = System.IO.Path.GetDirectoryName(source) ?? "";
        var candidates = BuildRestoreabCandidates(source);
        var options = BuildRestoreabOptions();
        // [v4.2.3] 空密码是快速路径的最后一个候选；从它之后都是兜底候选（优先规则/括号/已知密码/密码组），
        // 只有插件确认是密码问题时才值得继续尝试，结构类错误直接结束避免大文件空转几十次。
        var fallbackStart = candidates.IndexOf("") + 1;
        if (fallbackStart <= 0) fallbackStart = Math.Min(candidates.Count, 2);
        PluginResult? last = null;
        for (int ci = 0; ci < candidates.Count; ci++)
        {
            var pwd = candidates[ci];
            if (_abort()) { _cancelled = true; return RevealResult.Fail("已取消"); }
            _log($"    [re] 尝试密码：{PasswordRules.DisplayPassword(pwd)}");
            // [v4.0.6] 传 app_dir / bz_path：adapter 处理 WinZip AES 等 zipfile 不支持的加密包时
            // 需要找到本机 Bandizip(bz.exe) 切出容器解压；不传时插件在临时工作目录里找不到 bz.exe。
            var result = _pluginRunner.RunOnCopy(info.Name, source, pwd, options);
            try
            {
                if (!result.Ok)
                {
                    last = result;
                    // 快速路径（规则密码/coop/空密码）总是走完；之后是否继续兜底候选取决于本次失败是否为密码问题
                    // （结构损坏/缺引擎/超时等换密码也没用，直接结束避免大文件空转几十次）
                    if (ci + 1 >= fallbackStart && !IsRestoreabPasswordProblem(result)) break;
                    continue;
                }
                var produced = result.Files.Where(File.Exists).ToList();
                if (produced.Count == 0)
                {
                    last = new PluginResult { Ok = false, Error = "插件未返回产物" };
                    continue;
                }
                var seeds = DeliverRestoreabFiles(source, sourceDir, result, produced);
                _log($"    [re] 还原成功：{produced.Count} 个文件（密码：{PasswordRules.DisplayPassword(pwd)}）");
                return RevealResult.Success(seeds);
            }
            catch (Exception ex)
            {
                last = new PluginResult { Ok = false, Error = ex.Message };
            }
            finally
            {
                PluginRunner.CleanupPluginWork(result.Workdir);
            }
        }
        return RevealResult.Fail(last?.Error is { Length: > 0 } err ? err : "所有密码均失败");
    }

    /// <summary>
    /// [v4.2.3] 插件失败是否属于「密码不对/需要密码」：新版插件用 password_error=true 明确回报；
    /// 旧版插件（无该字段）按错误文案兜底识别。只有这类失败才值得继续换下一个候选密码。
    /// </summary>
    private static bool IsRestoreabPasswordProblem(PluginResult result)
    {
        if (result.PasswordError) return true;
        var err = result.Error ?? "";
        return err.Contains("密码错误", StringComparison.Ordinal)
            || err.Contains("Bad password", StringComparison.OrdinalIgnoreCase)
            || err.Contains("Invalid Password", StringComparison.OrdinalIgnoreCase)
            || err.Contains("password required", StringComparison.OrdinalIgnoreCase)
            || err.Contains("requires a password", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>re 插件请求选项：app_dir（主程序目录）+ 本机 Bandizip bz.exe 路径（处理 AES 等加密 ZIP 用）。</summary>
    private Dictionary<string, object?> BuildRestoreabOptions()
    {
        var opts = new Dictionary<string, object?> { ["app_dir"] = AppPaths.AppRoot() };
        try
        {
            var configured = _settings.Data.TryGetValue("engine_bandizip", out var b) ? b?.ToString() ?? "" : "";
            var bz = EngineFactory.FindBandizip(configured);
            if (!string.IsNullOrEmpty(bz)) opts["bz_path"] = bz;
        }
        catch (Exception) { }
        return opts;
    }

    /// <summary>
    /// 把 re 插件还原出的文件搬到源文件旁：单个文件放源旁；多个文件放「&lt;原名&gt;_还原\」目录，
    /// [v4.0.6] 保留压缩包内相对目录结构（a/x.txt、b/x.txt 不再因重名互相覆盖导致整个还原失败），
    /// 重名时用 UniqueTarget 避让。
    /// </summary>
    private static List<string> DeliverRestoreabFiles(string source, string sourceDir, PluginResult result, List<string> produced)
    {
        var seeds = new List<string>();
        if (produced.Count == 1)
        {
            var dest = FileOps.UniqueTarget(sourceDir, System.IO.Path.GetFileName(produced[0]));
            File.Move(produced[0], dest);
            seeds.Add(dest);
            return seeds;
        }

        var baseDir = System.IO.Path.Combine(sourceDir, $"{System.IO.Path.GetFileNameWithoutExtension(source)}_还原");
        var target = baseDir;
        int n = 1;
        while (Directory.Exists(target)) target = $"{baseDir}({n++})";
        Directory.CreateDirectory(target);

        string outRoot = "";
        try
        {
            if (!string.IsNullOrEmpty(result.Output) && Directory.Exists(result.Output))
                outRoot = System.IO.Path.GetFullPath(result.Output).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }
        catch (Exception) { outRoot = ""; }
        var rootPrefix = outRoot.Length > 0 ? outRoot + System.IO.Path.DirectorySeparatorChar : "";

        foreach (var item in produced)
        {
            string rel = System.IO.Path.GetFileName(item);
            if (rootPrefix.Length > 0)
            {
                try
                {
                    var full = System.IO.Path.GetFullPath(item);
                    if (full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        var cand = full[rootPrefix.Length..].Replace('/', System.IO.Path.DirectorySeparatorChar);
                        if (cand.Length > 0 && !cand.Contains("..")) rel = cand;
                    }
                }
                catch (Exception) { }
            }
            var dest = System.IO.Path.Combine(target, rel);
            var destDir = System.IO.Path.GetDirectoryName(dest) ?? target;
            Directory.CreateDirectory(destDir);
            if (File.Exists(dest) || Directory.Exists(dest))
                dest = FileOps.UniqueTarget(destDir, System.IO.Path.GetFileName(dest));
            File.Move(item, dest);
            seeds.Add(dest);
        }
        return seeds;
    }

    /// <summary>
    /// [v4.2.3] re 插件密码候选：先走快速路径「规则密码（插件页 / 文件:restoreab:…）→ coop → 空密码」，
    /// 与 v4.1.3 起的顺序一致（95%+ 的 RE 包前两次就命中）。
    /// 都失败时再按普通解压同款来源兜底，兼容少数非 coop 密码的 RE 包：
    /// 优先规则命中 → 文件名/父文件夹括号密码 → 记住的密码（known_passwords，上次密码在最前）→ 密码组（使用次数优化）。
    /// </summary>
    private List<string> BuildRestoreabCandidates(string source)
    {
        var list = new List<string>();
        void Add(string? pwd)
        {
            var item = pwd ?? "";
            if (item.Length == 0 || list.Contains(item, StringComparer.Ordinal)) return;
            list.Add(item);
        }

        var rulePwd = ReadRestoreabRulePassword();
        if (rulePwd.Length > 0) Add(rulePwd);
        Add(RestoreabDefaultPassword);
        // 空密码固定第 3 位（规则密码已是 coop 时只在第 1 位出现一次）；快速路径最后一项
        if (!list.Contains("")) list.Add("");

        // ---- 兜底候选：coop / 空密码均失败（插件回报密码问题）后才轮到 ----
        try
        {
            if (_settings.Data.TryGetValue("priority_rules", out var pr) && pr is true)
            {
                foreach (var p in PasswordRules.MatchPriorityPasswords(
                             PasswordRules.LoadPriorityRules(_settings.PriorityRulesFile), source))
                    Add(p);
            }
        }
        catch (Exception) { }
        try
        {
            if (_settings.Data.TryGetValue("name_password", out var np) && np is true)
            {
                foreach (var p in PasswordRules.ExtractNamePasswords(source)) Add(p);
            }
        }
        catch (Exception) { }
        try
        {
            // known_passwords[0] 即上次成功密码，其余为历史记住的密码（按新→旧）
            foreach (var p in _settings.KnownPasswords) Add(p);
        }
        catch (Exception) { }
        try
        {
            var group = PasswordRules.LoadPasswordFile(_settings.PasswordFile);
            if (_settings.PasswordUsageEnabled)
            {
                var usage = _settings.GetPasswordUsage();
                foreach (var p in group
                             .Select((pwd, index) => (pwd, index, count: usage.TryGetValue(pwd, out var c) ? c : 0))
                             .OrderByDescending(x => x.count).ThenBy(x => x.index)
                             .Select(x => x.pwd))
                    Add(p);
            }
            else
            {
                foreach (var p in group) Add(p);
            }
        }
        catch (Exception) { }
        return list;
    }

    /// <summary>re 插件默认解压密码（优先规则文件缺少「文件:restoreab:…」时的兜底）。</summary>
    public const string RestoreabDefaultPassword = "coop";

    private string ReadRestoreabRulePassword()
    {
        var path = _settings.PriorityRulesFile;
        try
        {
            if (!File.Exists(path)) return "";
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

    private void DeleteDisguiseSource(string source, string pluginLabel)
    {
        try
        {
            if (!File.Exists(source)) return;
            var err = ShellInterop.DeleteFile(source, _settings.RecycleBin);
            if (err.Length > 0) _log($"  ! 删除伪装源文件失败（{pluginLabel}）：{err}");
            else _log($"  · 已删除伪装源文件（{pluginLabel}）：{System.IO.Path.GetFileName(source)}");
        }
        catch (Exception ex)
        {
            _log($"  ! 删除伪装源文件异常：{ex.Message}");
        }
    }

    /// <summary>
    /// [v4.0.10] 到底模式最终产物收尾：递归解压内层压缩包时 PlaceBottomRoot 不参与（内层按 archive 落点），
    /// 且文件夹里可能原本就有封面/说明/系统隐藏文件。按「本次新产出的文件」判定：
    ///   · 本次只产出 1 个文件且文件夹里再无其它文件 → 按「原文件夹名 + 后缀」改名到上一层并删除文件夹；
    ///   · 本次只产出 1 个文件但文件夹里还有原有文件 → 保留文件夹，把该文件改名为「原文件夹名 + 后缀」放到文件夹内；
    ///   · 产出 0 个或 ≥2 个、KeepShell、自定义输出模式 → 不改名不移动。
    /// </summary>
    private void TryFinalizeBottomSingleFile(EntryResult res)
    {
        // 自定义输出目录模式：规则是按来源名保留同名容器文件夹（单个文件也不外移），不参与单文件外移改名
        if (!string.IsNullOrEmpty(_outputDir)) return;
        if (_bottomRoot == null || _settings.KeepShell) return;
        if (!Directory.Exists(_bottomRoot)) return;
        List<string> files;
        try { files = Directory.EnumerateFiles(_bottomRoot, "*", SearchOption.AllDirectories).ToList(); }
        catch (Exception) { return; }
        string rootFull;
        try
        {
            rootFull = Path.GetFullPath(_bottomRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception) { return; }

        var produced = new List<string>();
        foreach (var f in files)
        {
            string full;
            try { full = Path.GetFullPath(f); }
            catch (Exception) { continue; }
            if (_bottomRootInitialFiles.Contains(full)) continue; // 原本就在文件夹里的文件不算本次产出
            if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            produced.Add(full);
        }
        if (produced.Count != 1) return;
        var onlyFull = produced[0];

        var folderName = Path.GetFileName(rootFull);
        if (folderName.Length == 0) return;
        var suffix = Path.GetExtension(onlyFull);
        var baseName = FileOps.StripPasswordBrackets(folderName);
        if (baseName.Length == 0) baseName = "解压结果";
        // [v4.1.5] 原文件名本身带扩展名（如 x.txt.mp4 还原为 x.txt）时不再重复拼接后缀（避免 x.txt.txt）
        var name = suffix.Length > 0
            ? (baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? baseName : baseName + suffix)
            : baseName;

        if (files.Count > 1)
        {
            // 文件夹里还有原有文件（说明/封面/隐藏文件等）：不能删文件夹，只在文件夹内把本次单文件改名
            try
            {
                var desired = Path.Combine(rootFull, name);
                if (string.Equals(onlyFull, desired, StringComparison.OrdinalIgnoreCase)) return;
                var destination = FileOps.UniqueTarget(rootFull, name);
                File.Move(onlyFull, destination);
                TryPruneEmptyParents(Path.GetDirectoryName(onlyFull), rootFull);
                _log($"  · 到底模式收尾：解压出的单文件已改名为 {destination}（文件夹内还有原有文件，保留文件夹）");
                _topOutput = destination;
                res.Output = destination;
            }
            catch (Exception ex)
            {
                _log($"  · 到底模式收尾：单文件改名失败（保留原名）：{ex.Message}");
            }
            return;
        }

        var parent = Path.GetDirectoryName(rootFull);
        if (string.IsNullOrEmpty(parent)) return;
        try
        {
            var destination = FileOps.UniqueTarget(parent, name);
            File.Move(onlyFull, destination);
            try
            {
                Directory.Delete(rootFull, true);
                _log($"  · 到底模式收尾：只剩一个文件，已改名为 {destination} 放到上一层，已删除该文件夹");
            }
            catch (Exception ex)
            {
                _log($"  · 到底模式收尾：只剩一个文件，已改名为 {destination} 放到上一层，但文件夹删不掉（{ex.Message}）");
            }
            _topOutput = destination;
            res.Output = destination;
        }
        catch (Exception ex)
        {
            _log($"  · 到底模式收尾：单文件外移失败（保留原名）：{ex.Message}");
        }
    }

    /// <summary>
    /// [v4.1.0] 直接拖入单个文件（含 apate/restoreab 伪装还原出的中间压缩包链）的收尾：
    /// 递归全部结束后，如果本次只在源文件所在目录新产出 1 个文件（可能套在 1589 之类中间文件夹里、
    /// 名字是内层的 123.mp4），把它摊平到源文件所在目录并改名为「原文件名主干 + 实际后缀」，
    /// 如 拖入 45678.mp4 → 还原出 1589\123.mp4 ⇒ 45678.mp4（不再留下套娃文件夹/内层名）。
    /// 多文件产物、自定义输出、KeepShell、源文件仍保留（警告保留）时不动。
    /// </summary>
    private void TryFinalizeDirectFileSingle(EntryResult res)
    {
        if (_directSourcePath == null || _directSourceDir == null || _directBefore == null) return;
        if (_settings.KeepShell) return;
        if (File.Exists(_directSourcePath)) return;
        Dictionary<string, (long Size, long Ticks)> after;
        try { after = SnapshotDir(_directSourceDir, true); }
        catch (Exception) { return; }
        var produced = new List<string>();
        foreach (var kv in after)
        {
            if (!_directBefore.TryGetValue(kv.Key, out var oldMeta) ||
                oldMeta.Size != kv.Value.Size || oldMeta.Ticks != kv.Value.Ticks)
                produced.Add(kv.Key);
        }
        if (produced.Count == 0) return;
        var baseName = FileOps.RestoredArchiveStem(_directSourcePath);
        if (baseName.Length == 0) baseName = Path.GetFileNameWithoutExtension(_directSourcePath);
        if (baseName.Length == 0) baseName = "解压结果";
        // [v4.1.1] 多文件产物：套娃中间文件夹摊平 / 归到「原文件名主干」文件夹，保留原文件各自名字
        if (produced.Count >= 2)
        {
            TryNormalizeDirectMultiFile(produced, baseName, res);
            return;
        }
        var only = produced[0];
        if (!File.Exists(only)) return;
        var suffix = Path.GetExtension(only);
        // [v4.1.5] 原文件名已含真实后缀（x.txt.mp4 → x.txt）时避免拼成 x.txt.txt
        var desiredName = suffix.Length > 0
            ? (baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? baseName : baseName + suffix)
            : baseName;
        string onlyFull, desired;
        try
        {
            onlyFull = Path.GetFullPath(only);
            desired = Path.Combine(_directSourceDir, desiredName);
        }
        catch (Exception) { return; }
        if (string.Equals(onlyFull, Path.GetFullPath(desired), StringComparison.OrdinalIgnoreCase)) return;
        var desiredFull = Path.GetFullPath(desired);
        try
        {
            var moving = onlyFull;
            // 目标路径被本次解压产生的同名文件夹占着（如伪装包原名 45678.mp4 被解成 45678.mp4\123.mp4）：
            // 先把单文件挪到临时名、清掉空文件夹，再落到原文件名。
            if (Directory.Exists(desired) &&
                (_directInitialDirs == null || !_directInitialDirs.Contains(desiredFull)))
            {
                var temp = FileOps.UniqueTarget(_directSourceDir, ".__au_tmp__" + suffix);
                File.Move(onlyFull, temp);
                TryPruneEmptyParents(Path.GetDirectoryName(onlyFull), _directSourceDir, _directInitialDirs);
                moving = temp;
            }
            var dest = (File.Exists(desired) || Directory.Exists(desired))
                ? FileOps.UniqueTarget(_directSourceDir, desiredName)
                : desired;
            if (!string.Equals(moving, dest, StringComparison.OrdinalIgnoreCase))
                File.Move(moving, dest);
            TryPruneEmptyParents(Path.GetDirectoryName(onlyFull), _directSourceDir, _directInitialDirs);
            if (!string.IsNullOrEmpty(Path.GetDirectoryName(moving)) &&
                !string.Equals(Path.GetDirectoryName(moving), _directSourceDir, StringComparison.OrdinalIgnoreCase))
                TryPruneEmptyParents(Path.GetDirectoryName(moving), _directSourceDir, _directInitialDirs);
            _log($"  · 到底模式收尾：单文件已摊平并改名为 {dest}（按原文件名，去掉套娃文件夹）");
            _topOutput = dest;
            res.Output = dest;
        }
        catch (Exception ex)
        {
            _log($"  · 到底模式收尾：单文件摊平改名失败（保留原名）：{ex.Message}");
        }
    }

    /// <summary>
    /// [v4.1.1] 直接拖入单个文件解出多个文件时的整理：
    ///   · 若产物都落在同一个中间文件夹（如伪装链的 1589\、原名_还原\、原名.mp4\）里，
    ///     去掉这层套娃文件夹，按原文件名主干建文件夹（45678\），产物直接放进去（文件保留原名）；
    ///   · 若产物已在「原文件名主干」文件夹里，保持不动（原有正常归档规则）；
    ///   · 零散/多根产物则归拢到「原文件名主干」文件夹并保持相对路径。
    /// </summary>
    private void TryNormalizeDirectMultiFile(List<string> produced, string baseName, EntryResult res)
    {
        var srcDir = _directSourceDir!;
        string srcFull;
        try { srcFull = Path.GetFullPath(srcDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception) { return; }
        var rels = new List<(string Full, string Rel, string Top)>();
        foreach (var f in produced)
        {
            string full, rel;
            try
            {
                full = Path.GetFullPath(f);
                if (!full.StartsWith(srcFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
                rel = Path.GetRelativePath(srcFull, full);
            }
            catch (Exception) { return; }
            var top = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            rels.Add((full, rel, top));
        }
        var topSegs = rels.Select(r => r.Top).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // 产物已经在原名文件夹里：保持原有内部结构，不动
        if (topSegs.Any(t => string.Equals(t, baseName, StringComparison.OrdinalIgnoreCase))) return;

        var target = Path.Combine(srcDir, baseName);
        try
        {
            if (File.Exists(target)) target = FileOps.UniqueTarget(srcDir, baseName);
            Directory.CreateDirectory(target);
        }
        catch (Exception ex)
        {
            _log($"  · 到底模式收尾：多文件整理创建文件夹失败（保留原状）：{ex.Message}");
            return;
        }

        if (topSegs.Count == 1)
        {
            // 所有产物都在同一个中间套娃文件夹里：去掉套娃层放进原名文件夹，
            // [v4.1.5] 保留套娃文件夹内的相对子目录结构（如 sub/a.bin），不再全部拍平到根目录。
            var wrapper = Path.Combine(srcDir, topSegs[0]);
            try
            {
                foreach (var (full, rel, top) in rels)
                {
                    if (!File.Exists(full)) continue;
                    var relSub = rel.Length > top.Length
                        ? rel[top.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        : "";
                    if (relSub.Length == 0) relSub = Path.GetFileName(full);
                    var dest = Path.Combine(target, relSub);
                    var destDir = Path.GetDirectoryName(dest) ?? target;
                    Directory.CreateDirectory(destDir);
                    if (File.Exists(dest) || Directory.Exists(dest))
                        dest = FileOps.UniqueTarget(destDir, Path.GetFileName(dest));
                    File.Move(full, dest);
                }
                TryRemoveEmptyDirsUnder(wrapper, srcFull);
                if (Directory.Exists(wrapper) && !IsInitialDir(wrapper) && !Directory.EnumerateFileSystemEntries(wrapper).Any())
                    Directory.Delete(wrapper);
                _log($"  · 到底模式收尾：多文件已摊平到 {target}（按原文件名，去掉套娃文件夹）");
                _topOutput = target;
                res.Output = target;
            }
            catch (Exception ex)
            {
                _log($"  · 到底模式收尾：多文件摊平失败（保留原状）：{ex.Message}");
            }
            return;
        }

        // 多根/零散产物：归到原名文件夹并保持相对路径
        try
        {
            foreach (var (full, rel, top) in rels)
            {
                if (!File.Exists(full)) continue;
                var dest = Path.Combine(target, rel);
                var destDir = Path.GetDirectoryName(dest)!;
                Directory.CreateDirectory(destDir);
                if (File.Exists(dest) || Directory.Exists(dest))
                    dest = FileOps.UniqueTarget(destDir, Path.GetFileName(dest));
                File.Move(full, dest);
                TryPruneEmptyParents(Path.GetDirectoryName(full), srcFull, _directInitialDirs);
            }
            _log($"  · 到底模式收尾：多文件已归拢到 {target}（按原文件名）");
            _topOutput = target;
            res.Output = target;
        }
        catch (Exception ex)
        {
            _log($"  · 到底模式收尾：多文件归拢失败（保留原状）：{ex.Message}");
        }
    }

    private bool IsInitialDir(string path)
    {
        try { return _directInitialDirs != null && _directInitialDirs.Contains(Path.GetFullPath(path)); }
        catch (Exception) { return false; }
    }

    private static void TryRemoveEmptyDirsUnder(string root, string stopRoot)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var d in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(x => x.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
    }

    private static void TryPruneEmptyParents(string? dir, string stopRoot, HashSet<string>? preserve = null)
    {
        try
        {
            var stop = Path.GetFullPath(stopRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            while (!string.IsNullOrEmpty(dir))
            {
                var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, stop, StringComparison.OrdinalIgnoreCase)) break;
                if (!full.StartsWith(stop + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) break;
                if (preserve != null && preserve.Contains(full)) break;
                if (!Directory.Exists(full) || Directory.EnumerateFileSystemEntries(full).Any()) break;
                Directory.Delete(full);
                dir = Path.GetDirectoryName(full);
            }
        }
        catch (Exception) { }
    }

    // ==================== 解压前后快照（只找出本次新产生/变更的文件） ====================

    private List<(string Dir, bool Recursive)> BuildSnapScopes(string path, string placeMode, string? extractRoot,
        bool topLevel, string? outputDir = null)
    {
        var scopes = new List<(string Dir, bool Recursive)>();
        void Add(string? dir, bool recursive)
        {
            if (string.IsNullOrEmpty(dir)) return;
            string full;
            try { full = System.IO.Path.GetFullPath(dir); }
            catch (Exception) { return; }
            for (int i = 0; i < scopes.Count; i++)
            {
                if (string.Equals(scopes[i].Dir, full, StringComparison.OrdinalIgnoreCase))
                {
                    if (recursive && !scopes[i].Recursive) scopes[i] = (full, true);
                    return;
                }
            }
            scopes.Add((full, recursive));
        }

        var dir = System.IO.Path.GetDirectoryName(SafeFull(path)) ?? "";
        Add(dir, true);
        if (topLevel)
        {
            if (placeMode is "into_root" or "into_parent" or "bottom_root")
            {
                var trimmed = dir.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                Add(System.IO.Path.GetDirectoryName(trimmed), false);
            }
            if (!string.IsNullOrEmpty(extractRoot) && Directory.Exists(extractRoot))
            {
                Add(extractRoot, true);
                var trimmed = System.IO.Path.GetFullPath(extractRoot).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                Add(System.IO.Path.GetDirectoryName(trimmed), false);
            }
            // [第四节 新想法 3] 自定义输出目录与源包不同盘时也必须纳入快照，才能发现到底模式递归产物
            if (!string.IsNullOrEmpty(outputDir) && Directory.Exists(outputDir)) Add(outputDir, true);
        }
        return scopes;
    }

    private static List<Dictionary<string, (long Size, long Ticks)>> SnapshotScopes(List<(string Dir, bool Recursive)> scopes)
    {
        var result = new List<Dictionary<string, (long, long)>>();
        foreach (var (dir, recursive) in scopes) result.Add(SnapshotDir(dir, recursive));
        return result;
    }

    private static Dictionary<string, (long Size, long Ticks)> SnapshotDir(string dir, bool recursive)
    {
        var map = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir)) return map;
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(current);
                dirs = Directory.GetDirectories(current);
            }
            catch (Exception) { continue; }
            foreach (var file in files)
            {
                try
                {
                    var fi = new FileInfo(file);
                    map[fi.FullName] = (fi.Length, fi.LastWriteTimeUtc.Ticks);
                }
                catch (Exception) { }
            }
            if (!recursive) continue;
            foreach (var child in dirs)
            {
                var name = System.IO.Path.GetFileName(child);
                if (name.StartsWith(FileOps.StagePrefix, StringComparison.Ordinal)) continue;
                stack.Push(child);
            }
        }
        return map;
    }

    private static List<string> DiffScopes(List<(string Dir, bool Recursive)> scopes,
        List<Dictionary<string, (long Size, long Ticks)>> before, string? outputPath)
    {
        var produced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < scopes.Count; i++)
        {
            var after = SnapshotDir(scopes[i].Dir, scopes[i].Recursive);
            foreach (var (file, meta) in after)
            {
                if (!before[i].TryGetValue(file, out var oldMeta) || oldMeta.Size != meta.Size || oldMeta.Ticks != meta.Ticks)
                    produced.Add(file);
            }
        }
        var list = produced.Where(File.Exists).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0 && !string.IsNullOrEmpty(outputPath))
        {
            // 兜底（极端情况下时间戳/大小未变化导致差异为空）：按落点补齐
            if (File.Exists(outputPath)) list.Add(outputPath);
            else if (Directory.Exists(outputPath)) list = ArchiveSniff.IterFiles(outputPath, 20000).ToList();
        }
        return list;
    }
}
