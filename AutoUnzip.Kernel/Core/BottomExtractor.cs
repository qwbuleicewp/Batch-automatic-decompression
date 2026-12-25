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
        string? extractRoot = null, string? outputDir = null)
    {
        _outputDir = outputDir;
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

        // 1) 非压缩包头：先静默尝试 at(apate) → re(restoreab) 解除伪装
        if (!ArchiveSniff.HeaderIsArchive(path))
        {
            if (_apate != null && ApateSniff.IsApateFile(path))
            {
                _log($"  · 识别为 apate 伪装，调用 at 插件解除伪装：{System.IO.Path.GetFileName(path)}");
                var rev = RevealApate(path);
                if (rev.Ok)
                {
                    var handled = HandleRevealedSeeds(path, rev.Files);
                    if (handled.Ok && !_cancelled) DeleteDisguiseSource(path, "apate");
                    return handled;
                }
                if (_cancelled) return EntryResult.Fail("已取消");
                _log($"  · at 插件解除伪装失败：{rev.Error}（继续按普通流程处理）");
            }
            else if (_restoreab != null && !ArchiveSniff.IsProbablyArchive(path) && ArchiveSniff.MayContainArchive(path))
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
            }
        }

        // 2) 普通压缩包 / 强转候选 / 跳过
        var archiveLike = ArchiveSniff.IsProbablyArchive(path) || ArchiveSniff.HeaderIsArchive(path);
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

        var report = _processor.ProcessOne(path, pool, placeMode, extractRoot, outputDir);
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

        var produced = DiffScopes(scopes, before, report.OutputPath);
        if (produced.Count > 0)
            _log($"  · 本次解压产出 {produced.Count} 个文件");
        Expand(produced);
        if (_cancelled) return EntryResult.Fail("已取消");
        return EntryResult.Success(report.OutputPath);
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
            if (ArchiveSniff.HeaderIsArchive(seed) || ArchiveSniff.IsProbablyArchive(seed))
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
            // 先排除可被插件解除伪装的“假媒体”文件（如 apate 伪装成 .mp4 / restoreab 合并的 .jpg），
            // 它们解出来后仍需走解除伪装，不应计入到底媒体数
            var judgeFiles = (_apate != null || _restoreab != null)
                ? produced.Where(f => !LooksLikeDisguiseCandidate(f)).ToList()
                : produced;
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

    private bool LooksLikeDisguiseCandidate(string file)
    {
        try
        {
            if (_apate != null && ApateSniff.IsApateFile(file)) return true;
            if (_restoreab != null && !ArchiveSniff.IsProbablyArchive(file) && ArchiveSniff.MayContainArchive(file)) return true;
        }
        catch (Exception) { }
        return false;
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
        try
        {
            for (int round = 0; round < rounds; round++)
            {
                if (_abort()) { _cancelled = true; return RevealResult.Fail("已取消"); }
                _log($"    [at] 第 {round + 1}/{rounds} 轮解除伪装…");
                var result = _pluginRunner.RunOnCopy(info.Name, current, "", null);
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

                if (result.Intermediate)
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
        PluginResult? last = null;
        foreach (var pwd in candidates)
        {
            if (_abort()) { _cancelled = true; return RevealResult.Fail("已取消"); }
            _log($"    [re] 尝试密码：{PasswordRules.DisplayPassword(pwd)}");
            var result = _pluginRunner.RunOnCopy(info.Name, source, pwd);
            try
            {
                if (!result.Ok)
                {
                    last = result;
                    continue;
                }
                var produced = result.Files.Where(File.Exists).ToList();
                if (produced.Count == 0)
                {
                    last = new PluginResult { Ok = false, Error = "插件未返回产物" };
                    continue;
                }
                var seeds = new List<string>();
                if (produced.Count == 1)
                {
                    var dest = FileOps.UniqueTarget(sourceDir, System.IO.Path.GetFileName(produced[0]));
                    File.Move(produced[0], dest);
                    seeds.Add(dest);
                }
                else
                {
                    var baseDir = System.IO.Path.Combine(sourceDir, $"{System.IO.Path.GetFileNameWithoutExtension(source)}_还原");
                    var target = baseDir;
                    int n = 1;
                    while (Directory.Exists(target)) target = $"{baseDir}({n++})";
                    Directory.CreateDirectory(target);
                    foreach (var item in produced)
                    {
                        var dest = System.IO.Path.Combine(target, System.IO.Path.GetFileName(item));
                        File.Move(item, dest);
                        seeds.Add(dest);
                    }
                }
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

    /// <summary>re 插件密码候选：规则(restoreab 专用密码 + 命中该文件的优先规则) → 无密码 → 上次密码 → 常用密码优先。</summary>
    private List<string> BuildRestoreabCandidates(string source)
    {
        var group = PasswordRules.LoadPasswordFile(_settings.PasswordFile);
        var priority = new List<string>();
        var pluginPwd = ReadRestoreabRulePassword();
        if (pluginPwd.Length > 0) priority.Add(pluginPwd);
        if (_settings.Data.TryGetValue("priority_rules", out var pr) && pr is true)
        {
            var rules = PasswordRules.LoadPriorityRules(_settings.PriorityRulesFile);
            foreach (var pwd in PasswordRules.MatchPriorityPasswords(rules, source))
                if (!priority.Contains(pwd)) priority.Add(pwd);
        }
        var usageEnabled = _settings.PasswordUsageEnabled;
        var counts = usageEnabled ? _settings.GetPasswordUsage() : null;
        return PasswordRules.BuildCandidates(group, _settings.KnownPasswords, priority,
            lastSuccessFirst: false, usageCounts: counts);
    }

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
