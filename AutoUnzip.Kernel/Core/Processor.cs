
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

    public string? LastOutput { get; private set; }

    // 最近一次解压尝试的记录，供「坏包结果.txt」使用
    private List<string> _lastTried = new();
    private string _lastMatched = "";
    private string _lastReason = "";
    private List<string> _namePasswords = new();

    public Processor(IExtractEngine engine, SettingsStore settings, Action<string> log,
        Func<bool> abort, Func<List<string>> passwordProvider,
        Action<string>? onPasswordSuccess = null)
    {
        _engine = engine;
        _settings = settings;
        _log = log;
        _abort = abort;
        _passwordProvider = passwordProvider;
        _onPasswordSuccess = onPasswordSuccess;
    }

    public FileReport ProcessOne(string path, IEnumerable<string>? batchPaths = null, string placeMode = "archive",
        string? extractRoot = null)
    {
        _lastTried = new List<string>();
        _lastMatched = "";
        _lastReason = "";
        // [v3.0.0+] 移除坏包结果 txt 生成：失败信息只在队列/日志显示，不再在包旁写「包名结果.txt」
        return ProcessOneImpl(path, batchPaths, placeMode, extractRoot);
    }

    private FileReport ProcessOneImpl(string path, IEnumerable<string>? batchPaths, string placeMode, string? extractRoot)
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

            // 1) 先找分卷组证据
            var group = VolumeDetect.FindVolumeGroup(path, batchPaths);
            if (group.Count > 0)
            {
                var first = group[0];
                _log($"  · 识别为分卷组：{group.Count} 卷，首卷 {System.IO.Path.GetFileName(first)}");
                if (!ArchiveSniff.HeaderIsArchive(first))
                {
                    _log("  · 首卷文件头不是压缩格式，不是有效分卷");
                }
                else
                {
                    var report = ProcessVolumeGroup(group, path, placeMode, extractRoot);
                    if (report.Status == "success") return report;
                    _log("  · 按分卷解压未成功，改按单个文件尝试");
                }
            }

            // 2) 按单个文件尝试
            var target = VolumeDetect.ResolveArchivePath(path);
            if (target != path)
                _log($"  · 解析到主卷：{System.IO.Path.GetFileName(target)}");
            if (ArchiveSniff.IsProbablyArchive(target))
            {
                var report = ProcessArchive(target, path, placeMode, extractRoot);
                if (report.Status == "success") return report;
                if (!_settings.StrongMode) return report;
            }

            // 3) 强转 / 跳过
            if (!_settings.StrongMode)
            {
                _log("  · 跳过：不是可解压文件（强转模式未开启）");
                return new FileReport(path, "skipped", "非压缩文件，强转模式未开启");
            }

            return ProcessStrong(path, placeMode, extractRoot);
        }
        catch (Exception ex)
        {
            _log("  ! 处理异常：\n" + ex);
            return new FileReport(path, "failed", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private FileReport ProcessVolumeGroup(List<string> group, string display, string placeMode, string? extractRoot = null)
    {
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
                var info = VolumeDetect.SplitVolumeInfo(member);
                var number = info?.number ?? counter.ToString().PadLeft(3, '0');
                var width = number.Length;
                var stdName = $"{stemText}.{int.Parse(number).ToString().PadLeft(width, '0')}";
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

            var report = ProcessArchive(finalPaths[0], display, placeMode, extractRoot);
            succeeded = report.Status == "success";
            return report;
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

    private FileReport ProcessArchive(string archive, string display, string placeMode, string? extractRoot = null)
    {
        var (ok, _, detail) = ExtractAndFinish(archive, placeMode, System.IO.Path.GetFileName(display),
            System.IO.Path.GetFileName(display), extractRoot: extractRoot);
        if (ok)
            return new FileReport(display, "success", detail, LastOutput, _lastMatched);
        _log($"  · 跳过该文件：{detail}");
        return new FileReport(display, "failed", detail);
    }

    private FileReport ProcessStrong(string path, string placeMode, string? extractRoot = null)
    {
        var kind = ArchiveSniff.SniffKindDeep(path);
        if (kind.Length == 0)
        {
            _log("  · 文件头和尾部都没有压缩格式特征，强转模式跳过（不试后缀和密码）");
            return new FileReport(path, "skipped", "不是压缩包（文件头不匹配）");
        }
        _log($"  · 识别为 {kind}（按文件头 / 尾部特征）");

        var order = new List<string>();
        if (FileTypes.KindSuffix.TryGetValue(kind, out var ks)) order.Add(ks);
        foreach (var s in FileTypes.StrongSuffixes)
            if (!order.Contains(s)) order.Add(s);

        foreach (var suffix in order)
        {
            if (_abort()) return new FileReport(path, "cancelled", "已取消");
            var candidate = path + suffix;
            if (File.Exists(candidate))
            {
                _log($"  · 尝试 {suffix}：同名文件已存在，跳过该后缀");
                continue;
            }
            try { File.Move(path, candidate); }
            catch (Exception ex)
            {
                _log($"  · 尝试 {suffix}：改名失败（{ex.Message}）");
                continue;
            }

            _log($"  · 按 {suffix} 解析（{System.IO.Path.GetFileName(candidate)}）");

            bool ok;
            string detail;
            try
            {
                // [v3.2.7+] 强转重命名不再带伪装后缀：用「去掉伪装后缀的原主干」作命名基准。
                // 旧实现把 f.mp4 改成 f.mp4.zip 后，PlaceExtracted 用 ArchiveStem 只剥 .zip，
                // 残留伪装后缀 .mp4 → 产物 f.mp4.txt / 文件夹 f.mp4；这里显式传 f 覆盖。
                // [v3.6.0+] 原主干里的括号密码段同样去掉（成功后删除文件名中的括号）。
                var strongStem = FileOps.StripPasswordBrackets(System.IO.Path.GetFileNameWithoutExtension(path));
                if (strongStem.Length == 0) strongStem = System.IO.Path.GetFileNameWithoutExtension(path);
                (ok, _, detail) = ExtractAndFinish(candidate, placeMode,
                    strongStem, System.IO.Path.GetFileName(path), stemOverride: strongStem, extractRoot: extractRoot);
            }
            catch (Exception ex)
            {
                ok = false;
                detail = $"{ex.GetType().Name}: {ex.Message}";
            }

            var moveFailed = detail.StartsWith("移动失败：");

            if (File.Exists(candidate))
            {
                try { File.Move(candidate, path); }
                catch (Exception ex)
                {
                    _log($"  ! 无法还原文件名：{ex.Message}");
                    return new FileReport(path, "failed", $"无法还原文件名：{ex.Message}");
                }
            }

            if (ok) return new FileReport(path, "success", detail, LastOutput, _lastMatched);
            if (detail.Contains("密码"))
            {
                _log("  · 密码不对，换后缀同样打不开，停止尝试其它后缀");
                return new FileReport(path, "failed", detail);
            }
            if (moveFailed)
            {
                _log("  · 解压成功但移动失败，停止尝试其它后缀");
                return new FileReport(path, "failed", detail);
            }
        }

        _log("  · 各后缀均尝试失败，已跳过（文件名已还原）");
        return new FileReport(path, "skipped", "各后缀尝试均失败");
    }

    // [v3.2.7+] stemOverride：强转时传入「去掉伪装后缀的原主干」，覆盖 ArchiveStem 的推导结果
    // [v3.6.4+] extractRoot：拖入文件夹本身（到底模式 bottom_root 用它作整理落点，并写进临时目录的上下文标记）
    private (bool ok, bool warning, string detail) ExtractAndFinish(string archive,
        string placeMode, string avoidName, string originalName, string? stemOverride = null, string? extractRoot = null)
    {
        var parent = System.IO.Path.GetDirectoryName(archive) ?? "";
        LastOutput = null;
        var stage = FileOps.MakeStageDir(parent);
        if (stage == null)
            return (false, false, $"无法在 {parent} 创建临时目录（可能无写权限）");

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
        var preTriedEmpty = emptyIndex > 0;
        (bool ok, bool warning, string message)? emptyProbe = null;
        if (preTriedEmpty)
        {
            if (_abort())
            {
                TryDeleteDir(stage);
                return (false, false, "已取消");
            }
            var probe = _engine.Extract(archive, stage, "");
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

        foreach (var password in candidates)
        {
            if (found) break;
            triedIndex++;
            if (_abort())
            {
                TryDeleteDir(stage);
                return (false, false, "已取消");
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

        var deleteError = "";
        var keepArchive = warning && _settings.KeepOnWarning;
        if (keepArchive)
        {
            _log("  · 解压工具报告警告，压缩包已保留");
        }
        else
        {
            deleteError = DeleteArchive(archive);
            if (deleteError.Length > 0) _log($"  ! 删除压缩包失败：{deleteError}");
            else _log("  · 已删除压缩包");
        }

        if (placeMode == "bottom_root")
        {
            // [v3.6.4+] 在临时解压目录里写上下文标记：原拖入文件夹路径 + 名字。
            // 整理/命名时以标记里的原文件夹名为准（不再靠 placeMode / 路径比较去猜）。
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
        }

        var (placed, detail) = PlaceExtracted(stage, archive, placeMode, avoidName, stemOverride, extractRoot);
        if (!placed)
        {
            var failedDir = FileOps.RenameFailedStage(stage, parent);
            _log($"  ! 整理/移动到目标文件夹失败：{detail}");
            _log($"  · 解压出的内容已保留在：{System.IO.Path.GetFileName(failedDir)}");
            return (false, false, $"移动失败：{detail}（内容保留在 {System.IO.Path.GetFileName(failedDir)}）");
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

    // [v3.2.7+] stemOverride：强转时指定命名主干，避免残留伪装后缀
    // [v3.6.4+] extractRoot：到底模式 bottom_root 的拖入文件夹（无标记时的兜底落点）
    private (bool placed, string detail) PlaceExtracted(string stage, string archive, string placeMode, string avoidName,
        string? stemOverride = null, string? extractRoot = null)
    {
        var parent = System.IO.Path.GetDirectoryName(archive) ?? "";
        LastOutput = null;

        // [v3.6.4+] 先读取并删除临时目录里的上下文标记（原拖入文件夹路径/名字）
        var context = FileOps.ReadContextMarker(stage);
        if (placeMode == "bottom_root")
            return PlaceBottomRoot(stage, parent, extractRoot, context?.rootPath, context?.rootName);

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

        // [v3.0.0+] 成功后容器名去掉密码括号（()/（）及混用）
        // [v3.6.0+] 改为始终去掉括号段（开头/结尾/中间、中英文 4 组合、仅前半/仅后半都识别）
        // [v3.2.7+] 强转时改用调用方传入的「去掉伪装后缀的原主干」
        var rawStem = !string.IsNullOrEmpty(stemOverride)
            ? stemOverride
            : (FileOps.ArchiveStem(archive, false) ?? "解压结果");
        var stem = FileOps.StripPasswordBrackets(rawStem).Trim();
        if (stem.Length == 0) stem = "解压结果";

        // ---- 单包直铺 ----
        if (placeMode is "into_parent" or "into_root")
        {
            var containers = items.Where(e =>
                Directory.Exists(e) && string.Equals(System.IO.Path.GetFileName(e), stem, StringComparison.OrdinalIgnoreCase)).ToList();
            if (containers.Count > 0)
            {
                var (moved, error) = MergeContainersInto(stage, parent, containers);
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
                    var (moved, error) = FlattenTopInto(top, parent);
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
                        var error = FileOps.MoveInto(top, parent, _settings.Overwrite);
                        if (error != null) return (false, error);
                        TryDeleteDir(stage);
                        _log($"  · 已放到：{System.IO.Path.GetFileName(parent)}\\{System.IO.Path.GetFileName(top)}");
                    }
                    else
                    {
                        var (moved, error) = FlattenTopInto(top, parent);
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
                    var error = DumpInto(stage, parent);
                    if (error != null) return (false, error);
                    _log($"  · 解压结果已摊入文件夹：{System.IO.Path.GetFileName(parent)}");
                }
            }

            if (placeMode == "into_root")
            {
                var hoistedTo = HoistSingleFileOut(parent);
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
                newName = System.IO.Path.GetFileName(onlyFile);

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
            var error = FileOps.MoveInto(source, parent, _settings.Overwrite);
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
            var error = FileOps.MoveInto(top, parent, _settings.Overwrite);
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
                var error = FileOps.MoveInto(top, parent, _settings.Overwrite);
                if (error != null) return (false, error);
                TryDeleteDir(stage);
                _log($"  · 已放到：{System.IO.Path.GetFileName(top)}");
                LastOutput = System.IO.Path.Combine(parent, System.IO.Path.GetFileName(top));
                return (true, "");
            }
            var (moved, err2) = FlattenTopInto(top, System.IO.Path.Combine(parent, container));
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
            var (moved, error) = MergeContainersInto(stage, System.IO.Path.Combine(parent, stem), containers2);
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
        string? markerRoot, string? markerName)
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
            var (moved, error) = FlattenTopInto(top, targetRoot);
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
                var error = FileOps.MoveInto(entry, targetRoot, _settings.Overwrite);
                if (error != null) return (false, error);
            }
            TryDeleteDir(stage);
            _log(entries.Count == 0
                ? $"  · 解压结果为空（可能已被过滤）：{rawName}"
                : $"  · 解压结果已摊入：{rawName}");
        }

        if (hadFiles)
        {
            // 平铺后 a 里只剩一个文件 → 改名为「原文件夹名+后缀」放到上一层并删除 a（a\666.mp4 → a.mp4）
            var hoisted = HoistSingleFileOut(targetRoot, rawName);
            if (hoisted != null)
            {
                LastOutput = hoisted;
                return (true, "");
            }
        }
        LastOutput = targetRoot;
        return (true, "");
    }

    private string? HoistSingleFileOut(string folder, string? rootName = null)
    {
        var remaining = ArchiveSniff.IterFiles(folder, 2).ToList();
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

    private (int moved, string? error) MergeContainersInto(string stage, string target, List<string> folders)
    {
        try { Directory.CreateDirectory(target); }
        catch (Exception ex) { return (0, ex.Message); }

        int moved = 0;
        foreach (var folder in folders)
        {
            var (count, error) = FileOps.FlattenFilesInto(folder, target);
            moved += count;
            if (error != null) return (moved, error);
            FileOps.PruneEmptyDirs(folder);
            if (_settings.KeepShell && !string.Equals(System.IO.Path.GetFileName(folder), System.IO.Path.GetFileName(target), StringComparison.OrdinalIgnoreCase))
            {
                var err = FileOps.MoveInto(folder, target, _settings.Overwrite);
                if (err != null) return (moved, err);
            }
            else
            {
                TryDeleteDir(folder);
            }
        }

        foreach (var entry in FileOps.ListEntries(stage))
        {
            var err = FileOps.MoveInto(entry, target, _settings.Overwrite);
            if (err != null) return (moved, err);
        }
        TryDeleteDir(stage);
        return (moved, null);
    }

    private (int moved, string? error) FlattenTopInto(string top, string target)
    {
        try { Directory.CreateDirectory(target); }
        catch (Exception ex) { return (0, ex.Message); }
        var (moved, error) = FileOps.FlattenFilesInto(top, target);
        if (error != null) return (moved, error);
        FileOps.PruneEmptyDirs(top);
        if (_settings.KeepShell)
        {
            var err = FileOps.MoveInto(top, target, _settings.Overwrite);
            if (err != null) return (moved, err);
        }
        else
        {
            TryDeleteDir(top);
        }
        return (moved, null);
    }

    private string? DumpInto(string stage, string targetDir)
    {
        foreach (var entry in FileOps.ListEntries(stage))
        {
            var error = FileOps.MoveInto(entry, targetDir, _settings.Overwrite);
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

        var errors = new List<string>();
        foreach (var item in unique)
        {
            var error = ShellInterop.DeleteFile(item, _settings.RecycleBin);
            if (error.Length > 0) errors.Add($"{System.IO.Path.GetFileName(item)}: {error}");
        }
        return string.Join("; ", errors);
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

    private static void TryDeleteDir(string path)
    {
        try { Directory.Delete(path, true); } catch (Exception) { }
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
