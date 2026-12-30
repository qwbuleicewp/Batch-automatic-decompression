using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AutoUnzip.Kernel;

/// <summary>
/// [新] 异主干分卷配对求解器：仅在同批拖入文件中寻找编号互补、位宽相同、主干不同、
/// 合并后编号从 1 连续的分卷，并用同盘硬链接 staging + 7z/bz 列目录试拼验证。
/// 全程只读用户分卷文件；候选数/试拼次数有上限；无外部 7z/bz 引擎时不做自动配对。
/// </summary>
public static class CrossStemVolumeResolver
{
    public const int MaxCandidateFiles = 128;
    public const int MaxCandidateGroups = 16;
    public const int MaxTrialProbes = 8;
    public const int MaxGroupVolumes = 20;
    public const int ProbeTimeoutMs = 8000;

    private static readonly Regex VolumesRe = new(@"^\s*Volumes\s*=\s*(?<n>\d+)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    // 7z l -slt 缺卷行：ERROR = Missing volume : 1111.z02
    private static readonly Regex MissingVolumeRe = new(@"Missing volume\s*:\s*(?<name>\S+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    /// <summary>直接由同批路径求解已验证的异主干分卷组（按编号升序）。</summary>
    public static List<List<string>> Resolve(IEnumerable<string> batchPaths,
        string? sevenZipExe, string? bandizipExe, Func<bool>? cancelled = null)
        => ResolveCandidates(FindCandidateGroups(batchPaths), sevenZipExe, bandizipExe, cancelled);

    /// <summary>枚举候选异主干组：编号 1..N 连续、位宽相同、主干互不相同、首卷像压缩包。</summary>
    public static List<List<string>> FindCandidateGroups(IEnumerable<string> batchPaths)
    {
        var raw = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in batchPaths)
        {
            string full;
            try { full = Path.GetFullPath(item); }
            catch (Exception) { continue; }
            if (!seen.Add(full)) continue;
            try { if (!File.Exists(full)) continue; }
            catch (Exception) { continue; }
            raw.Add(full);
            if (raw.Count >= MaxCandidateFiles) break;
        }
        raw.Sort(StringComparer.OrdinalIgnoreCase);

        var candidates = new List<Candidate>();
        foreach (var p in raw)
        {
            var part = VolumePrecheck.Parse(p);
            if (part == null || part.IsRarPart || part.IsZipDisk) continue;
            if (part.Width < 2 || part.Width > 4 || part.Number < 1 || part.Number > MaxGroupVolumes) continue;
            bool headerOk;
            try { headerOk = ArchiveSniff.HeaderIsArchiveOrPrefixed(p); }
            catch (Exception) { headerOk = false; }
            candidates.Add(new Candidate(part, p, headerOk));
        }
        if (candidates.Count < 2) return new List<List<string>>();

        // 同 stem 已自成完整组的卷不参与异主干配对，保持 v3.6.6 目录优先与既有分卷预检口径
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var grp in candidates.GroupBy(c => c.Part.GroupKey, StringComparer.OrdinalIgnoreCase))
        {
            var nums = grp.Select(c => c.Part.Number).Distinct().OrderBy(n => n).ToList();
            if (nums.Count >= 2 && nums[0] == 1 && nums[^1] == nums.Count && nums[^1] <= MaxGroupVolumes
                && nums.SequenceEqual(Enumerable.Range(1, nums.Count)))
                foreach (var c in grp) skip.Add(c.Path);
        }
        var pool = candidates.Where(c => !skip.Contains(c.Path)).ToList();
        var byWidthNum = new Dictionary<(int width, int num), List<Candidate>>();
        foreach (var c in pool)
        {
            var k = (c.Part.Width, c.Part.Number);
            if (!byWidthNum.TryGetValue(k, out var list)) byWidthNum[k] = list = new List<Candidate>();
            list.Add(c);
        }

        var results = new List<List<string>>();
        var seenGroup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lead in pool.Where(c => c.Part.Number == 1 && c.HeaderOk))
        {
            if (results.Count >= MaxCandidateGroups) break;
            var chosen = new List<Candidate> { lead };
            var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { lead.Part.Stem };

            void AddCandidate(List<Candidate> list)
            {
                if (list.Count < 2) return;
                var paths = list.OrderBy(c => c.Part.Number).Select(c => c.Path).ToList();
                var sig = string.Join("|", paths);
                if (seenGroup.Add(sig)) results.Add(paths);
            }

            void Expand(int nextNum)
            {
                if (results.Count >= MaxCandidateGroups || nextNum > MaxGroupVolumes) return;
                if (!byWidthNum.TryGetValue((lead.Part.Width, nextNum), out var options))
                {
                    AddCandidate(chosen);
                    return;
                }
                bool any = false;
                foreach (var opt in options.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase))
                {
                    if (!stems.Add(opt.Part.Stem)) continue;
                    any = true;
                    chosen.Add(opt);
                    Expand(nextNum + 1);
                    chosen.RemoveAt(chosen.Count - 1);
                    stems.Remove(opt.Part.Stem);
                    if (results.Count >= MaxCandidateGroups) break;
                }
                if (!any) AddCandidate(chosen);
            }
            Expand(2);
        }
        return results;
    }

    /// <summary>
    /// [zip 异主干] 枚举 zip 分卷的异主干组：主卷(.zip, 编号 0) + 分卷(.zNN, 编号 1..N 连续、位宽相同、
    /// 主干与主卷及彼此均不同)。同主干 zip 分卷由既有 CheckGroup / 引擎自动读分卷处理，不进此处。
    /// </summary>
    public static List<List<string>> FindZipDiskGroups(IEnumerable<string> batchPaths)
    {
        var raw = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in batchPaths)
        {
            string full;
            try { full = Path.GetFullPath(item); }
            catch (Exception) { continue; }
            if (!seen.Add(full)) continue;
            try { if (!File.Exists(full)) continue; }
            catch (Exception) { continue; }
            raw.Add(full);
            if (raw.Count >= MaxCandidateFiles) break;
        }
        raw.Sort(StringComparer.OrdinalIgnoreCase);

        var mains = new List<VolumePrecheck.PartInfo>();
        var disks = new List<VolumePrecheck.PartInfo>();
        foreach (var p in raw)
        {
            var main = VolumePrecheck.ParseZipMain(p);
            if (main != null)
            {
                // 主卷不查文件头：Bandizip 等工具的 zip 分卷主卷开头可能是续接的压缩数据而非 PK
                mains.Add(main);
                continue;
            }
            var part = VolumePrecheck.Parse(p);
            if (part == null || !part.IsZipDisk || part.Number < 1) continue;
            if (part.Width < 2 || part.Width > 3 || part.Number > MaxGroupVolumes) continue;
            disks.Add(part);
        }
        if (mains.Count == 0 || disks.Count == 0) return new List<List<string>>();

        var results = new List<List<string>>();
        var seenGroup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // [v4.2.8] 只在同一目录内配对：避免 root\Pictures.zip 抢走 sub\asdfgh.z01 / qwerty.z02，
        // 也避免把同批其它目录的普通 .zip 卷进分卷预检。
        var seenMainDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m0 in mains)
        {
            if (results.Count >= MaxCandidateGroups) break;
            var dirKey = VolumeDetect.NormalizeDirKey(Path.GetDirectoryName(m0.Path));
            if (!seenMainDirs.Add(dirKey)) continue;
            var dirMains = mains.Where(m =>
                string.Equals(VolumeDetect.NormalizeDirKey(Path.GetDirectoryName(m.Path)), dirKey,
                    StringComparison.OrdinalIgnoreCase)).ToList();
            var dirDisks = disks.Where(d =>
                string.Equals(VolumeDetect.NormalizeDirKey(Path.GetDirectoryName(d.Path)), dirKey,
                    StringComparison.OrdinalIgnoreCase)).ToList();
            if (dirMains.Count == 0 || dirDisks.Count == 0) continue;
            // 本目录内异主干证据：编号 1 的 .zNN 文件头是压缩格式，且本目录有主干不同的 .zip 主卷
            bool evidence = dirDisks.Any(d => d.Number == 1 && HeaderIsArchiveSafe(d.Path) &&
                dirMains.Any(m => !string.Equals(m.Stem, d.Stem, StringComparison.OrdinalIgnoreCase)));
            if (!evidence) continue;

            var byWidthNum = new Dictionary<(int width, int num), List<VolumePrecheck.PartInfo>>();
            foreach (var d in dirDisks)
            {
                var k = (d.Width, d.Number);
                if (!byWidthNum.TryGetValue(k, out var list)) byWidthNum[k] = list = new List<VolumePrecheck.PartInfo>();
                list.Add(d);
            }

            foreach (var lead in dirMains)
            {
                if (results.Count >= MaxCandidateGroups) break;
                var chosen = new List<VolumePrecheck.PartInfo> { lead };
                var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { lead.Stem };

                void AddCandidate(List<VolumePrecheck.PartInfo> list)
                {
                    if (list.Count < 2) return;
                    var paths = list.OrderBy(c => c.Number).Select(c => c.Path).ToList();
                    var sig = string.Join("|", paths);
                    if (seenGroup.Add(sig)) results.Add(paths);
                }

                foreach (var width in dirDisks.Select(d => d.Width).Distinct().OrderBy(w => w))
                {
                    void Expand(int nextNum)
                    {
                        if (results.Count >= MaxCandidateGroups || nextNum > MaxGroupVolumes) return;
                        if (!byWidthNum.TryGetValue((width, nextNum), out var options))
                        {
                            AddCandidate(chosen);
                            return;
                        }
                        bool any = false;
                        foreach (var opt in options.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase))
                        {
                            if (string.Equals(opt.Stem, lead.Stem, StringComparison.OrdinalIgnoreCase)) continue;
                            if (!stems.Add(opt.Stem)) continue;
                            any = true;
                            chosen.Add(opt);
                            Expand(nextNum + 1);
                            chosen.RemoveAt(chosen.Count - 1);
                            stems.Remove(opt.Stem);
                            if (results.Count >= MaxCandidateGroups) break;
                        }
                        if (!any) AddCandidate(chosen);
                    }
                    Expand(1);
                    if (results.Count >= MaxCandidateGroups) break;
                }
            }
        }
        return results;
    }

    private static bool HeaderIsArchiveSafe(string path)
    {
        try { return ArchiveSniff.HeaderIsArchive(path); }
        catch (Exception) { return false; }
    }

    private enum ZipProbeState { Rejected, Verified, Incomplete }

    /// <summary>
    /// 对候选组逐个做 staging 试拼；无外部引擎直接返回空列表。
    /// incompleteDetails 非空时：对「确认为分卷组但缺卷」的候选组成员写入不完整说明（供队列行显示）。
    /// </summary>
    public static List<List<string>> ResolveCandidates(IEnumerable<List<string>> candidates,
        string? sevenZipExe, string? bandizipExe, Func<bool>? cancelled = null,
        IDictionary<string, string>? incompleteDetails = null)
    {
        var verified = new List<List<string>>();
        if (string.IsNullOrEmpty(sevenZipExe) && string.IsNullOrEmpty(bandizipExe)) return verified;
        int probes = 0;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in candidates)
        {
            if (probes >= MaxTrialProbes || cancelled?.Invoke() == true) break;
            if (group.Count < 2 || group.Any(p => used.Contains(p))) continue;
            probes++;
            if (VerifyGroup(group, sevenZipExe, bandizipExe, out var incompleteDetail))
            {
                verified.Add(group);
                foreach (var p in group)
                {
                    used.Add(p);
                    incompleteDetails?.Remove(p);
                }
            }
            else if (!string.IsNullOrEmpty(incompleteDetail) && incompleteDetails != null)
            {
                foreach (var p in group)
                    if (!used.Contains(p)) incompleteDetails[p] = incompleteDetail!;
            }
        }
        // 已并入完整组的成员不再保留「不完整」标记（同一路径可能出现在多个候选组合里）
        if (incompleteDetails != null)
            foreach (var g in verified)
                foreach (var p in g) incompleteDetails.Remove(p);
        return verified;
    }

    private static bool VerifyGroup(List<string> group, string? sevenZipExe, string? bandizipExe,
        out string? incompleteDetail)
    {
        incompleteDetail = null;
        if (group.Count < 2) return false;
        // [zip 异主干] 首卷是 zip 主卷时走 zip 分卷试拼（统一成 stem.zip + stem.zNN）
        if (VolumePrecheck.ParseZipMain(group[0]) != null)
            return VerifyZipDiskGroup(group, sevenZipExe, out incompleteDetail);
        var leadPart = VolumePrecheck.Parse(group[0]);
        if (leadPart == null) return false;
        var stem = leadPart.Stem;
        var width = leadPart.Width;
        var leadDir = Path.GetDirectoryName(group[0]) ?? "";

        // 优先同盘硬链接（零大文件复制）；所有同盘位置都失败才回退 File.Copy
        var parents = new List<string>();
        void AddParent(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                var full = Path.GetFullPath(dir);
                if (!Directory.Exists(full)) return;
                if (!parents.Any(p => string.Equals(Normalize(p), Normalize(full), StringComparison.OrdinalIgnoreCase)))
                    parents.Add(full);
            }
            catch (Exception) { }
        }
        AddParent(Path.GetTempPath());
        AddParent(leadDir);

        // 只要某处同盘硬链接成功，试拼失败就是内容不匹配，无需再退化为 File.Copy 重复试拼
        bool anyMaterialized = false;
        foreach (var allowCopy in new[] { false, true })
        {
            if (allowCopy && anyMaterialized) break;
            foreach (var parent in parents)
            {
                var stage = FileOps.MakeStageDir(parent);
                if (stage == null) continue;
                try
                {
                    if (!Materialize(group, stem, width, stage, allowCopy)) continue;
                    anyMaterialized = true;
                    var first = Path.Combine(stage, $"{stem}.{leadPart.Number.ToString().PadLeft(width, '0')}");
                    if (ProbeStage(first, group.Count, sevenZipExe, bandizipExe)) return true;
                }
                catch (Exception) { }
                finally { FileOps.DeleteTreeForce(stage); }
            }
        }
        return false;
    }

    private static bool VerifyZipDiskGroup(List<string> group, string? sevenZipExe, out string? incompleteDetail)
    {
        incompleteDetail = null;
        var lead = VolumePrecheck.ParseZipMain(group[0]);
        if (lead == null) return false;
        var stem = lead.Stem;
        var leadDir = Path.GetDirectoryName(group[0]) ?? "";

        var parents = new List<string>();
        void AddParent(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                var full = Path.GetFullPath(dir);
                if (!Directory.Exists(full)) return;
                if (!parents.Any(p => string.Equals(Normalize(p), Normalize(full), StringComparison.OrdinalIgnoreCase)))
                    parents.Add(full);
            }
            catch (Exception) { }
        }
        AddParent(Path.GetTempPath());
        AddParent(leadDir);

        bool anyMaterialized = false;
        foreach (var allowCopy in new[] { false, true })
        {
            if (allowCopy && anyMaterialized) break;
            foreach (var parent in parents)
            {
                var stage = FileOps.MakeStageDir(parent);
                if (stage == null) continue;
                try
                {
                    if (!MaterializeZipDisk(group, stem, stage, allowCopy)) continue;
                    anyMaterialized = true;
                    var first = Path.Combine(stage, $"{stem}.zip");
                    var state = ProbeZipStage(first, group, sevenZipExe, out var detail);
                    if (state == ZipProbeState.Verified) return true;
                    if (state == ZipProbeState.Incomplete)
                    {
                        // 已确认是 zip 分卷组，只是缺卷：无需再换目录/复制方式重试
                        incompleteDetail = detail;
                        return false;
                    }
                }
                catch (Exception) { }
                finally { FileOps.DeleteTreeForce(stage); }
            }
        }
        return false;
    }

    /// <summary>
    /// [v4.2.8] zip 分卷组的严格试拼校验：
    ///   · 用 7z l -slt 读取总卷数 Volumes；只有窗口内全部卷被真正引用、且 Volumes == 候选卷数才通过；
    ///     普通单包 zip 即使旁边放了无关 .z01/.z02，7z 也只当单卷（无 Volumes 或 Volumes=1）→ 拒绝配对；
    ///   · 7z 明确报 Missing volume / 总卷数大于候选数 → 判定「是分卷但缺卷」，返回缺卷说明；
    ///   · 没有 7z 时不做 zip 分卷配对（bz l 不提供卷数，无法区分普通 zip 与分卷主卷）。
    /// </summary>
    private static ZipProbeState ProbeZipStage(string first, List<string> group, string? sevenZipExe,
        out string? incompleteDetail)
    {
        incompleteDetail = null;
        if (string.IsNullOrEmpty(sevenZipExe) || !File.Exists(sevenZipExe))
            return ZipProbeState.Rejected;
        var (rc, output) = RunList(sevenZipExe, new[] { "l", "-slt", "-p", "-sccUTF-8", first });
        var vm = VolumesRe.Match(output);
        int? volumes = vm.Success && int.TryParse(vm.Groups["n"].Value, out var n) ? n : null;
        bool ok = rc == 0 && SpacePrecheck.ParseSevenZipSlt(output).ok;
        if (ok)
        {
            if (volumes.HasValue && volumes.Value == group.Count) return ZipProbeState.Verified;
            if (volumes.HasValue && volumes.Value > group.Count)
            {
                incompleteDetail = BuildZipIncompleteDetail(group, volumes.Value, null);
                return ZipProbeState.Incomplete;
            }
            return ZipProbeState.Rejected;
        }
        var mm = MissingVolumeRe.Match(output);
        string? missingName = mm.Success ? mm.Groups["name"].Value.Trim() : null;
        bool missing = missingName != null ||
                       output.IndexOf("Missing volume", StringComparison.OrdinalIgnoreCase) >= 0;
        if (missing || (volumes.HasValue && volumes.Value > group.Count))
        {
            incompleteDetail = BuildZipIncompleteDetail(group, volumes, missingName);
            return ZipProbeState.Incomplete;
        }
        return ZipProbeState.Rejected;
    }

    private static string BuildZipIncompleteDetail(List<string> group, int? totalVolumes, string? missingName)
    {
        var lead = VolumePrecheck.ParseZipMain(group[0]);
        var stem = lead?.Stem ?? Path.GetFileNameWithoutExtension(group[0]);
        int width = 2;
        var present = new HashSet<int> { 0 };
        foreach (var member in group.Skip(1))
        {
            var part = VolumePrecheck.Parse(member);
            if (part == null) continue;
            present.Add(part.Number);
            width = part.Width;
        }
        string Num(int n) => n.ToString().PadLeft(width, '0');

        var missing = new List<string>();
        if (totalVolumes.HasValue && totalVolumes.Value > 0)
        {
            for (int i = 0; i < totalVolumes.Value; i++)
            {
                if (present.Contains(i)) continue;
                missing.Add(i == 0 ? stem + ".zip" : ".z" + Num(i));
            }
        }
        if (missing.Count == 0 && !string.IsNullOrEmpty(missingName))
        {
            var m = Regex.Match(missingName, @"^(?:.*\.)?(z\d+)$", RegexOptions.IgnoreCase);
            missing.Add(m.Success ? "." + m.Groups[1].Value.ToLowerInvariant() : Path.GetFileName(missingName));
        }
        if (missing.Count == 0) missing.Add("后续分卷");

        var maxPresent = present.Max();
        var prefix = $"分卷不完整（{stem}.zip / .z{Num(1)}…）：";
        var foundDesc = $"已找到 {group.Count} 卷（{Num(0)}–{Num(maxPresent)}）";
        var expectDesc = totalVolumes.HasValue ? $"，应为 {totalVolumes.Value} 卷" : "";
        return prefix + "缺少 " + string.Join("、", missing) + $"；{foundDesc}{expectDesc}";
    }

    private static bool MaterializeZipDisk(List<string> group, string stem, string stage, bool allowCopy)
    {
        foreach (var member in group)
        {
            var std = VolumePrecheck.ZipVolumeStdName(member, stem);
            if (std == null) return false;
            var dst = Path.Combine(stage, std);
            bool linked = false;
            try { linked = CreateHardLinkW(dst, member, IntPtr.Zero); }
            catch (Exception) { linked = false; }
            if (!linked)
            {
                if (!allowCopy) return false;
                try { File.Copy(member, dst); }
                catch (Exception) { return false; }
            }
        }
        return true;
    }

    private static bool Materialize(List<string> group, string stem, int width, string stage, bool allowCopy)
    {
        foreach (var member in group)
        {
            var part = VolumePrecheck.Parse(member);
            if (part == null) return false;
            var std = $"{stem}.{part.Number.ToString().PadLeft(width, '0')}";
            var dst = Path.Combine(stage, std);
            bool header;
            try { header = ArchiveSniff.HeaderIsArchive(member); }
            catch (Exception) { header = false; }
            if (!header)
            {
                PrefixStripResult loc;
                try { loc = PrefixStripLocator.Inspect(member); }
                catch (Exception) { loc = PrefixStripResult.NoMatch("定位异常"); }
                if (loc.Matched && loc.Offset > 0)
                {
                    if (!PrefixStripLocator.WriteBody(member, loc.Offset, dst, null, out _)) return false;
                    continue;
                }
            }
            bool linked = false;
            try { linked = CreateHardLinkW(dst, member, IntPtr.Zero); }
            catch (Exception) { linked = false; }
            if (!linked)
            {
                if (!allowCopy) return false;
                try { File.Copy(member, dst); }
                catch (Exception) { return false; }
            }
        }
        return true;
    }

    private static bool ProbeStage(string first, int expectedVolumes, string? sevenZipExe, string? bandizipExe)
    {
        string? sevenOutput = null;
        if (!string.IsNullOrEmpty(sevenZipExe) && File.Exists(sevenZipExe))
        {
            var (rc, output) = RunList(sevenZipExe, new[] { "l", "-slt", "-ba", "-p", "-sccUTF-8", first });
            sevenOutput = output;
            // 7z 成功且 Volumes 未超预期：总卷数已复核通过
            if (rc == 0 && SpacePrecheck.ParseSevenZipSlt(output).ok && !TailMissing(output, expectedVolumes))
                return true;
        }
        if (!string.IsNullOrEmpty(bandizipExe) && File.Exists(bandizipExe))
        {
            var (rc, output) = RunList(bandizipExe, new[] { "l", "-p:", first });
            if (rc == 0 && !HasBandizipError(output) && SpacePrecheck.ParseBandizipList(output).ok)
            {
                // [Bandizip 主引擎] bz l 不输出 Volumes=N；7z 可用时追加总卷数复核，
                // 只有明确报缺尾卷 / Unexpected end 才否决，避免 7z 不支持格式时误拒 Bandizip 能解的包。
                if (sevenOutput != null && SevenZipSignalsTailMissing(sevenOutput, expectedVolumes))
                    return false;
                return true;
            }
        }
        return false;
    }

    private static bool HasBandizipError(string output) =>
        output.IndexOf("ERROR:", StringComparison.OrdinalIgnoreCase) >= 0 ||
        output.IndexOf("Cannot open archive", StringComparison.OrdinalIgnoreCase) >= 0 ||
        output.IndexOf("Unexpected end of archive", StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool SevenZipSignalsTailMissing(string output, int expectedVolumes) =>
        TailMissing(output, expectedVolumes) ||
        output.IndexOf("Unexpected end of archive", StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool TailMissing(string output, int expectedVolumes)
    {
        var m = VolumesRe.Match(output);
        return m.Success && int.TryParse(m.Groups["n"].Value, out var n) && n > expectedVolumes;
    }

    private static (int rc, string output) RunList(string exe, string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start()) return (-1, "");
            try { proc.StandardInput.Close(); } catch (Exception) { }
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(ProbeTimeoutMs))
            {
                try { proc.Kill(true); } catch (Exception) { }
                try { Task.WaitAll(new[] { outTask, errTask }, 1000); } catch (Exception) { }
                return (-1, "超时");
            }
            return (proc.ExitCode, outTask.Result + "\n" + errTask.Result);
        }
        catch (Exception)
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch (Exception) { }
            return (-1, "");
        }
    }

    /// <summary>「纯净文件夹」：目录内只放候选组自己的分卷/残卷，没有其它包或杂文件（忽略 stage 临时目录）。</summary>
    public static bool IsPureVolumeFolder(string dir, IReadOnlyCollection<string> groupPaths)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            var files = Directory.GetFiles(dir);
            if (files.Length == 0) return false;
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in groupPaths)
                try { allowed.Add(Path.GetFullPath(p)); } catch (Exception) { allowed.Add(p); }
            foreach (var f in files)
            {
                string full;
                try { full = Path.GetFullPath(f); } catch (Exception) { full = f; }
                if (!allowed.Contains(full)) return false;
            }
            foreach (var d in Directory.GetDirectories(dir))
                if (!Path.GetFileName(d).StartsWith(FileOps.StagePrefix, StringComparison.OrdinalIgnoreCase))
                    return false;
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>分卷所在文件夹相对拖入根的路径（如 a\1、b）；直接位于拖入根时返回空。</summary>
    public static string RelativeFolderLabel(string path, string? dropRoot)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
            if (dir.Length == 0) return "";
            if (!string.IsNullOrWhiteSpace(dropRoot) && Directory.Exists(dropRoot))
            {
                var root = Path.GetFullPath(dropRoot!).TrimEnd('\\', '/');
                var fullDir = dir.TrimEnd('\\', '/');
                if (string.Equals(fullDir, root, StringComparison.OrdinalIgnoreCase)) return "";
                if (fullDir.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    return fullDir[(root.Length + 1)..].Replace('/', '\\');
            }
            return Path.GetFileName(dir) ?? "";
        }
        catch (Exception) { return ""; }
    }

    private static string Normalize(string dir) => dir.TrimEnd('\\', '/').ToLowerInvariant();

    private sealed record Candidate(VolumePrecheck.PartInfo Part, string Path, bool HeaderOk);
}
