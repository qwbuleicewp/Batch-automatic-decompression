using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
namespace AutoUnzip.Kernel;
public sealed class CaesiumOptions
{
    public bool Enabled = false;
    public bool Lossless = false;
    public int JpegQuality = 50;
    public string JpegChroma = "auto";
    public bool JpegProgressive = true;
    public int PngQuality = 50;
    public int PngOptLevel = 6;
    public int WebpQuality = 50;
    public bool KeepMetadata = false;
    public string ResizeMode = "keep";
    public int ResizeValue = 1920;
    public bool KeepDates = true;
    public bool KeepCreatedTime = true;
    public string Format = "original";
    public string Suffix = "";
    public bool SkipBigger = true;
    public bool KeepStructure = true;
    public bool SameFolder = true;
    public string OutputDir = "";
    public string MoveOriginal = "delete";
    public int Threads = 0;
    public static CaesiumOptions FromSettings(SettingsStore settings)
    {
        var data = settings?.Data ?? new Dictionary<string, object?>();
        return new CaesiumOptions
        {
            Enabled = ReadBool(data, "caesium_enable", false),
            Lossless = ReadBool(data, "caesium_lossless", false),
            JpegQuality = Math.Clamp(ReadInt(data, "caesium_jpeg_quality", 50), 0, 100),
            JpegChroma = NormalizeChroma(ReadString(data, "caesium_jpeg_chroma", "auto")),
            JpegProgressive = ReadBool(data, "caesium_jpeg_progressive", true),
            PngQuality = Math.Clamp(ReadInt(data, "caesium_png_quality", 50), 0, 100),
            PngOptLevel = Math.Clamp(ReadInt(data, "caesium_png_opt_level", 6), 0, 6),
            WebpQuality = Math.Clamp(ReadInt(data, "caesium_webp_quality", 50), 0, 100),
            KeepMetadata = ReadBool(data, "caesium_keep_metadata", false),
            ResizeMode = NormalizeResizeMode(ReadString(data, "caesium_resize_mode", "keep")),
            ResizeValue = Math.Clamp(ReadInt(data, "caesium_resize_value", 1920), 0, 100000),
            KeepDates = ReadBool(data, "caesium_keep_time_modified", true) || ReadBool(data, "caesium_keep_time_accessed", true),
            KeepCreatedTime = ReadBool(data, "caesium_keep_time_created", true),
            Format = NormalizeFormat(ReadString(data, "caesium_format", "original")),
            Suffix = (ReadString(data, "caesium_suffix", "") ?? "").Trim(),
            SkipBigger = ReadBool(data, "caesium_skip_bigger", true),
            KeepStructure = ReadBool(data, "caesium_keep_structure", true),
            SameFolder = ReadBool(data, "caesium_same_folder", true),
            OutputDir = (ReadString(data, "caesium_out_dir", "") ?? "").Trim(),
            MoveOriginal = NormalizeMove(ReadString(data, "caesium_move_original", "delete")),
            Threads = Math.Clamp(ReadInt(data, "caesium_threads", 0), 0, 256),
        };
    }
    internal static string NormalizeChroma(string? raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        return v is "auto" or "4:4:4" or "4:2:2" or "4:2:0" or "4:1:1" ? v : "auto";
    }
    private static string NormalizeResizeMode(string? raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        return v is "keep" or "width" or "height" or "long" or "short" ? v : "keep";
    }
    private static string NormalizeFormat(string? raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        return v is "original" or "jpeg" or "png" or "webp" ? v : "original";
    }
    private static string NormalizeMove(string? raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        if (v.Length == 0) return "";
        return v == "recycle" ? "recycle" : "delete";
    }
    private static bool ReadBool(Dictionary<string, object?> data, string key, bool def)
    {
        if (!data.TryGetValue(key, out var v) || v == null) return def;
        switch (v)
        {
            case bool b: return b;
            case int i: return i != 0;
            case long l: return l != 0;
            case double d: return Math.Abs(d) > double.Epsilon;
            case JsonElement je:
                if (je.ValueKind == JsonValueKind.True) return true;
                if (je.ValueKind == JsonValueKind.False) return false;
                if (je.ValueKind == JsonValueKind.Number && je.TryGetInt64(out var jn)) return jn != 0;
                if (je.ValueKind == JsonValueKind.String) return ParseBoolText(je.GetString(), def);
                return def;
            case string s: return ParseBoolText(s, def);
            default: return ParseBoolText(v.ToString(), def);
        }
    }
    private static bool ParseBoolText(string? text, bool def)
    {
        var s = (text ?? "").Trim();
        if (bool.TryParse(s, out var b)) return b;
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n != 0;
        return def;
    }
    private static int ReadInt(Dictionary<string, object?> data, string key, int def)
    {
        if (!data.TryGetValue(key, out var v) || v == null) return def;
        switch (v)
        {
            case int i: return i;
            case long l: return l > int.MaxValue ? int.MaxValue : l < int.MinValue ? int.MinValue : (int)l;
            case double d: return double.IsNaN(d) || double.IsInfinity(d) ? def : (int)Math.Round(d);
            case bool b: return b ? 1 : 0;
            case JsonElement je:
                if (je.ValueKind == JsonValueKind.Number)
                {
                    if (je.TryGetInt32(out var ji)) return ji;
                    if (je.TryGetInt64(out var jl)) return jl > int.MaxValue ? int.MaxValue : jl < int.MinValue ? int.MinValue : (int)jl;
                    if (je.TryGetDouble(out var jd) && !double.IsNaN(jd) && !double.IsInfinity(jd)) return (int)Math.Round(jd);
                    return def;
                }
                if (je.ValueKind == JsonValueKind.String) return ParseIntText(je.GetString(), def);
                return def;
            case string s: return ParseIntText(s, def);
            default: return ParseIntText(v.ToString(), def);
        }
    }
    private static int ParseIntText(string? text, int def)
    {
        var s = (text ?? "").Trim();
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && !double.IsNaN(d) && !double.IsInfinity(d))
            return (int)Math.Round(d);
        return def;
    }
    private static string ReadString(Dictionary<string, object?> data, string key, string def)
    {
        if (!data.TryGetValue(key, out var v) || v == null) return def;
        switch (v)
        {
            case string s: return s;
            case JsonElement je:
                if (je.ValueKind == JsonValueKind.String) return je.GetString() ?? def;
                if (je.ValueKind == JsonValueKind.Number) return je.GetRawText();
                if (je.ValueKind == JsonValueKind.Null || je.ValueKind == JsonValueKind.Undefined) return def;
                return je.ToString();
            default: return v.ToString() ?? def;
        }
    }
}
public enum CaesiumImageKind
{
    Compressible,
    Unsupported,
    NonImage,
    Disguised,
}
public sealed class CaesiumCompressResult
{
    public bool Aborted;
    public string Message = "";
    public int Files;
    public int Compressed;
    public int Skipped;
    public int Failed;
    public int Disguised;
    public int NotImage;
    public string OutputDir = "";
    public long BytesBefore;
    public long BytesAfter;
    public string? ExePath;
}
public sealed class CaesiumProcessResult
{
    public int ExitCode;
    public string StdOut = "";
    public string StdErr = "";
    public bool Cancelled;
}
public static class CaesiumCompressor
{
    public const string ExeName = "caesiumclt.exe";
    public const string MissingExeMessage = "未找到 caesiumclt.exe（应放在 mod/caesiumclt/caesiumclt.exe）";
    private const int MaxBatchFiles = 100;
    private const long MaxBatchBytes = 128L * 1024 * 1024;
    private const int DefaultTimeoutMs = 30 * 60 * 1000;
    private const int GifQuality = 80;
    public static Func<string, IReadOnlyList<string>, int, Func<bool>, CaesiumProcessResult>? ProcessRunnerOverride { get; set; }
    private static string GroupOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "jpg",
        ".png" => "png",
        ".webp" => "webp",
        ".gif" => "gif",
        _ => "",
    };
    private static bool IsSupportedExt(string path) => GroupOf(path).Length > 0;
    private static string OutputExt(string source, string format) => format switch
    {
        "jpeg" => ".jpg",
        "png" => ".png",
        "webp" => ".webp",
        _ => Path.GetExtension(source),
    };
    private static int QualityFor(CaesiumOptions opt, string group) => group switch
    {
        "jpg" => opt.JpegQuality,
        "png" => opt.PngQuality,
        "webp" => opt.WebpQuality,
        "gif" => GifQuality,
        _ => opt.JpegQuality,
    };
    private static int ResolveThreads(CaesiumOptions opt)
    {
        if (opt.Threads > 0) return opt.Threads;
        return Math.Min(4, Math.Max(1, Environment.ProcessorCount / 2));
    }
    public static CaesiumImageKind ClassifyImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return CaesiumImageKind.Unsupported;
        string group;
        try { group = GroupOf(path!); } catch (Exception) { group = ""; }
        if (group.Length == 0) return CaesiumImageKind.Unsupported;
        try
        {
            if (!File.Exists(path)) return CaesiumImageKind.NonImage;
            long len = TryLen(path!);
            if (len < MinImageHeaderLen(group)) return CaesiumImageKind.NonImage;
            var head = ReadAt(path!, 0, 16);
            if (!HeaderMatches(group, head)) return CaesiumImageKind.NonImage;
            if (HasAppendedZip(path!, len)) return CaesiumImageKind.Disguised;
            return CaesiumImageKind.Compressible;
        }
        catch (Exception)
        {
            return CaesiumImageKind.NonImage;
        }
    }
    private static int MinImageHeaderLen(string group) => group switch
    {
        "jpg" => 3,
        "gif" => 6,
        "png" => 8,
        _ => 12, // webp: RIFF....WEBP
    };
    private static bool HeaderMatches(string group, byte[] h)
    {
        switch (group)
        {
            case "jpg":
                return h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF;
            case "png":
                return h.Length >= 8 && h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47
                    && h[4] == 0x0D && h[5] == 0x0A && h[6] == 0x1A && h[7] == 0x0A;
            case "gif":
                if (h.Length < 6) return false;
                bool gif87 = h[0] == (byte)'G' && h[1] == (byte)'I' && h[2] == (byte)'F' && h[3] == (byte)'8'
                    && h[4] == (byte)'7' && h[5] == (byte)'a';
                bool gif89 = h[0] == (byte)'G' && h[1] == (byte)'I' && h[2] == (byte)'F' && h[3] == (byte)'8'
                    && h[4] == (byte)'9' && h[5] == (byte)'a';
                return gif87 || gif89;
            case "webp":
                return h.Length >= 12
                    && h[0] == (byte)'R' && h[1] == (byte)'I' && h[2] == (byte)'F' && h[3] == (byte)'F'
                    && h[8] == (byte)'W' && h[9] == (byte)'E' && h[10] == (byte)'B' && h[11] == (byte)'P';
            default:
                return false;
        }
    }
    private static bool HasAppendedZip(string path, long fileLen)
    {
        const int eocdSize = 22;
        const int maxComment = 65535;
        if (fileLen <= eocdSize + 4) return false;
        int tailLen = (int)Math.Min(fileLen, eocdSize + maxComment);
        long tailStart = fileLen - tailLen;
        byte[] tail = ReadAt(path, tailStart, tailLen);
        if (tail.Length < eocdSize) return false;
        for (int i = tail.Length - eocdSize; i >= 0; i--)
        {
            if (tail[i] != 0x50 || tail[i + 1] != 0x4B || tail[i + 2] != 0x05 || tail[i + 3] != 0x06) continue;
            long eocdAbs = tailStart + i;
            int commentLen = tail[i + 20] | (tail[i + 21] << 8);
            if (eocdAbs + eocdSize + commentLen != fileLen) continue;
            if (!TryGetZipLayout(path, tail, i, eocdAbs, out long zipStart, out ulong entries)) continue;
            if (zipStart <= 0 || zipStart >= fileLen) continue;
            if (entries > 0)
            {
                var sig = ReadAt(path, zipStart, 4);
                if (sig.Length < 4 || sig[0] != 0x50 || sig[1] != 0x4B || sig[2] != 0x03 || sig[3] != 0x04) continue;
            }
            else
            {
                if (zipStart != eocdAbs) continue;
            }
            return true;
        }
        return false;
    }
    private static bool TryGetZipLayout(string path, byte[] tail, int eocdIdx, long eocdAbs,
        out long zipStart, out ulong entries)
    {
        zipStart = 0;
        entries = 0;
        if (eocdIdx < 0 || eocdIdx + 22 > tail.Length) return false;
        entries = ReadU16(tail, eocdIdx + 10);
        ulong cdSize = ReadU32(tail, eocdIdx + 12);
        ulong cdOffset = ReadU32(tail, eocdIdx + 16);
        long cdEnd = eocdAbs; // 普通 zip：中央目录紧贴 EOCD 结束
        if (entries == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF)
        {
            long locAbs = eocdAbs - 20;
            if (locAbs < 0) return false;
            var loc = ReadAt(path, locAbs, 20);
            if (loc.Length < 20 || loc[0] != 0x50 || loc[1] != 0x4B || loc[2] != 0x06 || loc[3] != 0x07) return false;
            long recAbs = -1;
            long searchStart = Math.Max(0, locAbs - 65536);
            int searchLen = (int)(locAbs - searchStart);
            if (searchLen < 56) return false;
            var area = ReadAt(path, searchStart, searchLen);
            for (int k = area.Length - 56; k >= 0; k--)
            {
                if (area[k] != 0x50 || area[k + 1] != 0x4B || area[k + 2] != 0x06 || area[k + 3] != 0x06) continue;
                ulong recSize = ReadU64(area, k + 4);
                if (recSize < 44) continue;
                if ((long)recSize > locAbs - (searchStart + k)) continue;
                if (searchStart + k + 12 + (long)recSize != locAbs) continue;
                recAbs = searchStart + k;
                break;
            }
            if (recAbs < 0) return false;
            var rec = ReadAt(path, recAbs, 56);
            if (rec.Length < 56) return false;
            entries = ReadU64(rec, 32);
            cdSize = ReadU64(rec, 40);
            cdOffset = ReadU64(rec, 48);
            cdEnd = recAbs;
        }
        if (cdSize > (ulong)cdEnd) return false;
        long cdAbs = cdEnd - (long)cdSize;
        if (cdAbs < 0) return false;
        if (entries > 0)
        {
            var cdSig = ReadAt(path, cdAbs, 4);
            if (cdSig.Length < 4 || cdSig[0] != 0x50 || cdSig[1] != 0x4B || cdSig[2] != 0x01 || cdSig[3] != 0x02) return false;
        }
        if (cdOffset > (ulong)cdAbs) return false;
        zipStart = cdAbs - (long)cdOffset;
        return true;
    }
    private static byte[] ReadAt(string path, long offset, int count)
    {
        if (offset < 0 || count <= 0) return Array.Empty<byte>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (offset >= fs.Length) return Array.Empty<byte>();
            int want = (int)Math.Min(count, fs.Length - offset);
            var buf = new byte[want];
            fs.Seek(offset, SeekOrigin.Begin);
            int got = 0;
            while (got < want)
            {
                int n = fs.Read(buf, got, want - got);
                if (n <= 0) break;
                got += n;
            }
            return got == want ? buf : buf[..got];
        }
        catch (Exception)
        {
            return Array.Empty<byte>();
        }
    }
    private static ushort ReadU16(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));
    private static uint ReadU32(byte[] b, int o) =>
        (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
    private static ulong ReadU64(byte[] b, int o) =>
        (ulong)b[o] | ((ulong)b[o + 1] << 8) | ((ulong)b[o + 2] << 16) | ((ulong)b[o + 3] << 24)
        | ((ulong)b[o + 4] << 32) | ((ulong)b[o + 5] << 40) | ((ulong)b[o + 6] << 48) | ((ulong)b[o + 7] << 56);
    public static string? LocateExe(SettingsStore? settings = null)
    {
        if (settings != null && settings.Data.TryGetValue("caesium_exe", out var raw) && raw != null)
        {
            var configured = (raw.ToString() ?? "").Trim().Trim('"');
            if (configured.Length > 0)
            {
                try { if (File.Exists(configured)) return Path.GetFullPath(configured); }
                catch (Exception) { }
            }
        }
        var env = (Environment.GetEnvironmentVariable("AUTOUNZIP_CAESIUM_EXE") ?? "").Trim().Trim('"');
        if (env.Length > 0)
        {
            try { if (File.Exists(env)) return Path.GetFullPath(env); }
            catch (Exception) { }
        }
        var candidates = new List<string>();
        try { candidates.Add(Path.Combine(AppPaths.PickDataDir(), ExeName)); } catch (Exception) { }
        try { candidates.Add(Path.Combine(AppPaths.PickDataDir(), "mod", "caesiumclt", ExeName)); } catch (Exception) { }
        try { candidates.Add(Path.Combine(AppPaths.AppRoot(), "mod", "caesiumclt", ExeName)); } catch (Exception) { }
        try { candidates.Add(Path.Combine(AppPaths.AppRoot(), "tools", "caesiumclt", ExeName)); } catch (Exception) { }
        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return Path.GetFullPath(c); }
            catch (Exception) { }
        }
        return null;
    }
    public static CaesiumCompressResult CompressStage(string stageDir, SettingsStore settings, Action<string>? log = null,
        Func<bool>? abort = null, string? outputDir = null)
    {
        var result = new CaesiumCompressResult { OutputDir = outputDir ?? "" };
        if (string.IsNullOrWhiteSpace(stageDir) || !Directory.Exists(stageDir)) return result;
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(stageDir, "*", SearchOption.AllDirectories)
                .Where(IsSupportedExt)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception)
        {
            return result;
        }
        if (files.Count == 0) return result;
        var candidates = new List<string>(files.Count);
        foreach (var f in files)
        {
            switch (ClassifyImage(f))
            {
                case CaesiumImageKind.Compressible:
                    candidates.Add(f);
                    break;
                case CaesiumImageKind.Disguised:
                    result.Disguised++;
                    log?.Invoke($"  · 图片压缩：跳过伪装图片（图片内嵌压缩包）：{Path.GetFileName(f)}");
                    break;
                case CaesiumImageKind.NonImage:
                    result.NotImage++;
                    break;
                default:
                    break;
            }
        }
        result.Files = candidates.Count;
        if (candidates.Count == 0)
        {
            result.Message = BuildSummary(result, null);
            return result;
        }
        var opt = CaesiumOptions.FromSettings(settings);
        var exe = LocateExe(settings);
        if (exe == null)
        {
            result.Message = MissingExeMessage;
            return result;
        }
        result.ExePath = exe;
        string fullStage;
        try
        {
            fullStage = Path.GetFullPath(stageDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            fullStage = stageDir;
        }
        var parent = Path.GetDirectoryName(fullStage) ?? fullStage;
        var tmpRoot = Path.Combine(parent, "caesium_tmp_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpRoot);
        }
        catch (Exception ex)
        {
            result.Message = "无法创建临时目录：" + ex.Message;
            return result;
        }
        var jobs = new List<Job>(candidates.Count);
        foreach (var f in candidates)
        {
            string full;
            try { full = Path.GetFullPath(f); } catch (Exception) { full = f; }
            var dir = Path.GetDirectoryName(full) ?? fullStage;
            jobs.Add(new Job { Source = full, SourceDir = dir, TargetDir = dir, Group = GroupOf(full) });
        }
        try
        {
            RunJobs(exe, jobs, opt, tmpRoot, DestMode.Stage, abort, log, result, out var firstError);
            if (!result.Aborted) result.Message = BuildSummary(result, firstError);
        }
        finally
        {
            TryDeleteDir(tmpRoot);
        }
        return result;
    }
    public static string? CompressCoverImage(string coverImagePath, SettingsStore settings, string workDir, Action<string>? log = null)
    {
        string? tmpDir = null;
        try
        {
            if (string.IsNullOrWhiteSpace(coverImagePath) || string.IsNullOrWhiteSpace(workDir)) return null;
            if (!File.Exists(coverImagePath)) return null;
            if (ClassifyImage(coverImagePath) != CaesiumImageKind.Compressible) return null;
            var exe = LocateExe(settings);
            if (exe == null) return null;
            var src = Path.GetFullPath(coverImagePath);
            var origExt = Path.GetExtension(src);
            long origLen = TryLen(src);
            if (origLen <= 0) return null;
            var opt = CaesiumOptions.FromSettings(settings);
            Directory.CreateDirectory(workDir);
            tmpDir = Path.Combine(workDir, "cover_caesium_" + Guid.NewGuid().ToString("N"));
            var outDir = Path.Combine(tmpDir, "out");
            Directory.CreateDirectory(outDir);
            var group = GroupOf(src);
            var args = BuildArgs(opt, group, outDir, new[] { src }, ResolveThreads(opt), includeOutputOptions: false);
            CaesiumProcessResult pr;
            try
            {
                Func<bool> abort = () => false;
                pr = ProcessRunnerOverride != null
                    ? ProcessRunnerOverride(exe, args, DefaultTimeoutMs, abort)
                    : RunProcess(exe, args, DefaultTimeoutMs, abort);
            }
            catch (Exception ex)
            {
                log?.Invoke($"  · 封面预压缩失败：{ex.Message}");
                return null;
            }
            if (pr.Cancelled) return null;
            string? outPath = null;
            var map = ParseJsonFiles(pr.StdOut);
            if (map != null && map.TryGetValue(NormKey(src), out var entry))
            {
                var status = (entry.Status ?? "").Trim().ToLowerInvariant();
                if (status == "success" && !string.IsNullOrWhiteSpace(entry.OutputPath))
                {
                    var p = entry.OutputPath!.Trim().Trim('"');
                    try { if (!Path.IsPathRooted(p)) p = Path.Combine(outDir, p.Replace('/', Path.DirectorySeparatorChar)); }
                    catch (Exception) { p = entry.OutputPath!.Trim(); }
                    if (File.Exists(p)) outPath = p;
                }
            }
            else if (map == null && pr.ExitCode == 0)
            {
                var guess = Path.Combine(outDir, Path.GetFileNameWithoutExtension(src) + origExt);
                if (File.Exists(guess)) outPath = guess;
            }
            if (outPath == null || !File.Exists(outPath)) return null;
            long outLen = TryLen(outPath);
            if (outLen <= 0 || outLen >= origLen) return null;
            var kept = Path.Combine(workDir, "cover_compressed_" + Guid.NewGuid().ToString("N") + origExt.ToLowerInvariant());
            File.Move(outPath, kept, overwrite: true);
            log?.Invoke($"  · 封面预压缩：{ArchiveSniff.HumanSize(origLen)} → {ArchiveSniff.HumanSize(outLen)}");
            return kept;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (tmpDir != null) TryDeleteDir(tmpDir);
        }
    }
    public static CaesiumCompressResult CompressFiles(IReadOnlyList<string> files, SettingsStore settings, Action<string>? log = null, Func<bool>? abort = null)
    {
        var result = new CaesiumCompressResult();
        if (files == null || files.Count == 0) return result;
        var opt = CaesiumOptions.FromSettings(settings);
        var supported = new List<string>();
        foreach (var raw in files)
        {
            result.Files++;
            if (string.IsNullOrWhiteSpace(raw)) { result.Skipped++; continue; }
            string full;
            try { full = Path.GetFullPath(raw.Trim().Trim('"')); }
            catch (Exception) { result.Failed++; continue; }
            if (!File.Exists(full))
            {
                result.Skipped++;
                log?.Invoke($"  · 跳过不存在的文件：{raw}");
                continue;
            }
            if (!IsSupportedExt(full))
            {
                result.Skipped++;
                log?.Invoke($"  · 跳过不支持的格式（仅 JPG/PNG/WebP/GIF）：{Path.GetFileName(full)}");
                continue;
            }
            var kind = ClassifyImage(full);
            if (kind == CaesiumImageKind.Disguised)
            {
                result.Skipped++;
                result.Disguised++;
                log?.Invoke($"  · 跳过伪装图片（图片内嵌压缩包）：{Path.GetFileName(full)}");
                continue;
            }
            if (kind != CaesiumImageKind.Compressible)
            {
                result.Skipped++;
                result.NotImage++;
                log?.Invoke($"  · 跳过非图片文件（内容不是有效图片）：{Path.GetFileName(full)}");
                continue;
            }
            supported.Add(full);
        }
        if (supported.Count == 0) return result;
        if (SafeAbort(abort)) { result.Aborted = true; return result; }
        var exe = LocateExe(settings);
        if (exe == null)
        {
            result.Message = MissingExeMessage;
            return result;
        }
        result.ExePath = exe;
        string outRoot = "";
        if (!opt.SameFolder)
        {
            var dir = (opt.OutputDir ?? "").Trim().Trim('"');
            if (dir.Length == 0)
            {
                result.Message = "未设置输出文件夹（手动压缩已取消）";
                return result;
            }
            if (!Path.IsPathRooted(dir))
            {
                result.Message = "输出文件夹需填写完整路径（含盘符），手动压缩已取消";
                return result;
            }
            try
            {
                outRoot = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (File.Exists(outRoot))
                {
                    result.Message = "输出文件夹指向的是文件而非文件夹：" + outRoot;
                    return result;
                }
                Directory.CreateDirectory(outRoot);
            }
            catch (Exception ex)
            {
                result.Message = "无法创建/访问输出文件夹：" + ex.Message;
                return result;
            }
        }
        string? commonRoot = null;
        if (!opt.SameFolder && opt.KeepStructure && supported.Count > 1)
        {
            var dirs = supported.Select(f => Path.GetDirectoryName(f) ?? "").Where(d => d.Length > 0).ToList();
            commonRoot = CommonRootDir(dirs);
        }
        var jobs = new List<Job>(supported.Count);
        foreach (var f in supported)
        {
            var srcDir = Path.GetDirectoryName(f) ?? "";
            string targetDir;
            if (opt.SameFolder) targetDir = srcDir;
            else if (commonRoot != null && IsSameOrUnder(srcDir, commonRoot))
            {
                var rel = Path.GetRelativePath(commonRoot, srcDir);
                targetDir = rel == "." || rel.Length == 0 ? outRoot : Path.Combine(outRoot, rel);
            }
            else targetDir = outRoot;
            jobs.Add(new Job { Source = f, SourceDir = srcDir, TargetDir = targetDir, Group = GroupOf(f) });
        }
        var tempBase = opt.SameFolder ? (jobs[0].SourceDir.Length > 0 ? jobs[0].SourceDir : outRoot) : outRoot;
        var tmpRoot = Path.Combine(tempBase, "caesium_tmp_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpRoot);
        }
        catch (Exception)
        {
            try
            {
                tmpRoot = Path.Combine(Path.GetTempPath(), "AutoUnzip_caesium_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tmpRoot);
            }
            catch (Exception ex)
            {
                result.Message = "无法创建临时输出目录：" + ex.Message;
                return result;
            }
        }
        var mode = opt.SameFolder ? DestMode.ManualSameFolder : DestMode.ManualOutputDir;
        try
        {
            RunJobs(exe, jobs, opt, tmpRoot, mode, abort, log, result, out var firstError);
            if (!result.Aborted) result.Message = BuildSummary(result, firstError);
        }
        finally
        {
            TryDeleteDir(tmpRoot);
        }
        return result;
    }
    private static string? CommonRootDir(IReadOnlyList<string> dirs)
    {
        if (dirs.Count == 0) return null;
        string common;
        try { common = Path.GetFullPath(dirs[0]).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception) { return null; }
        for (int i = 1; i < dirs.Count; i++)
        {
            string cur;
            try { cur = Path.GetFullPath(dirs[i]).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch (Exception) { return null; }
            while (!IsSameOrUnder(cur, common))
            {
                var up = Path.GetDirectoryName(common);
                if (string.IsNullOrEmpty(up) || up.Length >= common.Length) return null;
                common = up.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (common.Length == 0) return null;
            }
        }
        return common;
    }
    private static bool IsSameOrUnder(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return true;
        var r = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }
    private enum DestMode
    {
        Stage,
        ManualSameFolder,
        ManualOutputDir,
    }
    private sealed class Job
    {
        public string Source = "";
        public string SourceDir = "";
        public string TargetDir = "";
        public string Group = "";
    }
    private sealed class JsonFileEntry
    {
        public string? OutputPath;
        public string? Status;
        public string? Message;
    }
    private static void RunJobs(string exe, List<Job> jobs, CaesiumOptions opt, string tmpRoot, DestMode mode,
        Func<bool>? abort, Action<string>? log, CaesiumCompressResult result, out string? firstError)
    {
        firstError = null;
        int outIndex = 0;
        int threads = ResolveThreads(opt);
        var groups = new List<(string Group, List<Job> Jobs)>();
        var groupIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var j in jobs)
        {
            var key = j.Group + "\u0001" + j.SourceDir.ToLowerInvariant();
            if (!groupIndex.TryGetValue(key, out var gi))
            {
                gi = groups.Count;
                groupIndex[key] = gi;
                groups.Add((j.Group, new List<Job>()));
            }
            groups[gi].Jobs.Add(j);
        }
        foreach (var g in groups)
        {
            var batches = new List<List<Job>>();
            var batch = new List<Job>();
            long batchBytes = 0;
            foreach (var j in g.Jobs)
            {
                long len = TryLen(j.Source);
                if (batch.Count > 0 && (batch.Count >= MaxBatchFiles || batchBytes + len > MaxBatchBytes))
                {
                    batches.Add(batch);
                    batch = new List<Job>();
                    batchBytes = 0;
                }
                batch.Add(j);
                batchBytes += Math.Max(0, len);
            }
            if (batch.Count > 0) batches.Add(batch);
            foreach (var chunk in batches)
            {
                if (SafeAbort(abort)) { result.Aborted = true; return; }
                var outDir = Path.Combine(tmpRoot, "out_" + outIndex.ToString(CultureInfo.InvariantCulture));
                outIndex++;
                try
                {
                    Directory.CreateDirectory(outDir);
                }
                catch (Exception ex)
                {
                    result.Failed += chunk.Count;
                    firstError ??= ex.Message;
                    continue;
                }
                var inputs = chunk.Select(j => j.Source).ToList();
                var args = BuildArgs(opt, g.Group, outDir, inputs, threads, includeOutputOptions: true);
                CaesiumProcessResult pr;
                try
                {
                    Func<bool> abortFunc = abort ?? (() => false);
                    pr = ProcessRunnerOverride != null
                        ? ProcessRunnerOverride(exe, args, DefaultTimeoutMs, abortFunc)
                        : RunProcess(exe, args, DefaultTimeoutMs, abortFunc);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"  · 图片压缩：调用 caesiumclt 失败（{ex.Message}）");
                    result.Failed += chunk.Count;
                    firstError ??= ex.Message;
                    continue;
                }
                if (pr.Cancelled || SafeAbort(abort))
                {
                    result.Aborted = true;
                    return;
                }
                var map = ParseJsonFiles(pr.StdOut);
                int failedBefore = result.Failed;
                foreach (var job in chunk)
                {
                    if (SafeAbort(abort))
                    {
                        result.Aborted = true;
                        return;
                    }
                    long origLen = TryLen(job.Source);
                    string? outPath = null;
                    bool isError = false;
                    string errMsg = "";
                    if (map != null)
                    {
                        if (map.TryGetValue(NormKey(job.Source), out var entry))
                        {
                            var status = (entry.Status ?? "").Trim().ToLowerInvariant();
                            if (status == "error")
                            {
                                isError = true;
                                errMsg = entry.Message ?? "";
                            }
                            else if (status == "skipped")
                            {
                            }
                            else
                            {
                                outPath = ResolveOutputPath(entry.OutputPath, outDir, job.Source, opt);
                            }
                        }
                        else
                        {
                            var guess = GuessOutput(outDir, job.Source, opt);
                            if (File.Exists(guess)) outPath = guess;
                            else if (pr.ExitCode != 0)
                            {
                                isError = true;
                                errMsg = "CLI 未返回该文件结果";
                            }
                        }
                    }
                    else if (pr.ExitCode != 0)
                    {
                        isError = true;
                        errMsg = ExtractErrorText(pr.StdErr, pr.StdOut);
                    }
                    else
                    {
                        var guess = GuessOutput(outDir, job.Source, opt);
                        if (File.Exists(guess)) outPath = guess;
                    }
                    if (isError)
                    {
                        result.Failed++;
                        if (firstError == null && errMsg.Length > 0) firstError = errMsg;
                        continue;
                    }
                    if (outPath == null || !File.Exists(outPath))
                    {
                        result.Skipped++;
                        continue;
                    }
                    long outLen = TryLen(outPath);
                    if (outLen <= 0 || outLen >= origLen)
                    {
                        result.Skipped++;
                        continue;
                    }
                    try
                    {
                        ApplyOutput(job, outPath, opt, mode);
                        result.Compressed++;
                        result.BytesBefore += origLen;
                        result.BytesAfter += outLen;
                    }
                    catch (Exception ex)
                    {
                        result.Failed++;
                        firstError ??= ex.Message;
                    }
                }
                int newlyFailed = result.Failed - failedBefore;
                if (newlyFailed > 0)
                    log?.Invoke($"  · 图片压缩：部分失败（{newlyFailed} 张）…");
            }
        }
    }
    private static List<string> BuildArgs(CaesiumOptions opt, string group, string outDir,
        IReadOnlyList<string> files, int threads, bool includeOutputOptions)
    {
        var args = new List<string> { "--json", "-q", QualityFor(opt, group).ToString(CultureInfo.InvariantCulture) };
        if (opt.Lossless && group != "gif") args.Add("--lossless");
        if (group == "jpg")
        {
            var chroma = CaesiumOptions.NormalizeChroma(opt.JpegChroma);
            args.Add("--jpeg-chroma-subsampling");
            args.Add(chroma);
            if (!opt.JpegProgressive) args.Add("--jpeg-baseline");
        }
        else if (group == "png")
        {
            args.Add("--png-opt-level");
            args.Add(Math.Clamp(opt.PngOptLevel, 0, 6).ToString(CultureInfo.InvariantCulture));
        }
        if (opt.KeepMetadata)
        {
            args.Add("-e");
            args.Add("--keep-orientation");
        }
        if (opt.KeepDates) args.Add("--keep-dates");
        if (opt.ResizeMode != "keep" && opt.ResizeValue > 0)
        {
            string? flag = opt.ResizeMode switch
            {
                "width" => "--width",
                "height" => "--height",
                "long" => "--long-edge",
                "short" => "--short-edge",
                _ => null,
            };
            if (flag != null)
            {
                args.Add(flag);
                args.Add(opt.ResizeValue.ToString(CultureInfo.InvariantCulture));
                args.Add("--no-upscale");
            }
        }
        if (includeOutputOptions)
        {
            if (opt.Format != "original")
            {
                args.Add("--format");
                args.Add(opt.Format);
            }
            if (!string.IsNullOrEmpty(opt.Suffix))
            {
                args.Add("--suffix");
                args.Add(opt.Suffix);
            }
        }
        if (opt.SkipBigger)
        {
            args.Add("--min-savings");
            args.Add("10%");
        }
        args.Add("--threads");
        args.Add(threads.ToString(CultureInfo.InvariantCulture));
        args.Add("-o");
        args.Add(outDir);
        args.AddRange(files);
        return args;
    }
    private static string GuessOutput(string outDir, string source, CaesiumOptions opt)
    {
        var stem = Path.GetFileNameWithoutExtension(source);
        var ext = OutputExt(source, opt.Format);
        return Path.Combine(outDir, stem + opt.Suffix + ext);
    }
    private static string? ResolveOutputPath(string? raw, string outDir, string source, CaesiumOptions opt)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var p = raw.Trim().Trim('"');
            try
            {
                if (!Path.IsPathRooted(p)) p = Path.Combine(outDir, p.Replace('/', Path.DirectorySeparatorChar));
            }
            catch (Exception)
            {
                p = raw.Trim();
            }
            return p;
        }
        return GuessOutput(outDir, source, opt);
    }
    private static void ApplyOutput(Job job, string outPath, CaesiumOptions opt, DestMode mode)
    {
        var src = job.Source;
        var stem = Path.GetFileNameWithoutExtension(src);
        var ext = OutputExt(src, opt.Format);
        var name = stem + opt.Suffix + ext;
        var targetDir = mode == DestMode.ManualOutputDir
            ? job.TargetDir
            : (Path.GetDirectoryName(src) ?? job.TargetDir);
        if (targetDir.Length == 0) throw new IOException("无法确定目标目录");
        if (string.IsNullOrEmpty(outPath)) throw new IOException("输出文件路径为空");
        Directory.CreateDirectory(targetDir);
        var target = Path.Combine(targetDir, name);
        var inPlace = PathsEqual(target, src);
        bool wantTimes = opt.KeepCreatedTime || opt.KeepDates;
        bool haveTimes = false;
        DateTime created = default, write = default, access = default;
        if (wantTimes)
        {
            try
            {
                var fi = new FileInfo(src);
                if (fi.Exists)
                {
                    created = fi.CreationTimeUtc;
                    write = fi.LastWriteTimeUtc;
                    access = fi.LastAccessTimeUtc;
                    haveTimes = true;
                }
            }
            catch (Exception)
            {
                haveTimes = false;
            }
        }
        if (!inPlace)
        {
            if (File.Exists(target) || Directory.Exists(target)) target = FileOps.UniqueTarget(targetDir, name);
            if (PathsEqual(target, src))
            {
                inPlace = true;
            }
            else
            {
                MoveFileSafe(outPath, target);
                if (mode == DestMode.Stage)
                {
                    File.Delete(src);
                }
                else if (mode == DestMode.ManualOutputDir)
                {
                    if (opt.MoveOriginal == "recycle")
                    {
                        ShellInterop.RecyclePaths(new[] { src });
                    }
                    else if (opt.MoveOriginal == "delete")
                    {
                        File.Delete(src);
                    }
                }
            }
        }
        if (inPlace)
        {
            MoveFileSafe(outPath, src);
        }
        if (haveTimes) RestoreTimes(target, created, write, access, opt);
    }
    private static void MoveFileSafe(string source, string target)
    {
        try
        {
            File.Move(source, target, overwrite: true);
        }
        catch (IOException)
        {
            File.Copy(source, target, overwrite: true);
            File.Delete(source);
        }
    }
    private static void RestoreTimes(string target, DateTime created, DateTime write, DateTime access, CaesiumOptions opt)
    {
        if (opt.KeepCreatedTime)
        {
            try { File.SetCreationTimeUtc(target, created); } catch (Exception) { }
        }
        if (opt.KeepDates)
        {
            try { File.SetLastWriteTimeUtc(target, write); } catch (Exception) { }
            try { File.SetLastAccessTimeUtc(target, access); } catch (Exception) { }
        }
    }
    private static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
    private static string NormKey(string path)
    {
        try
        {
            var p = path.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar);
            return Path.GetFullPath(p);
        }
        catch (Exception)
        {
            return path.Trim();
        }
    }
    private static Dictionary<string, JsonFileEntry>? ParseJsonFiles(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        var start = stdout.IndexOf('{');
        var end = stdout.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        var json = stdout.Substring(start, end - start + 1);
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return null;
            var map = new Dictionary<string, JsonFileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object) continue;
                var orig = GetStrProp(f, "original_path");
                if (string.IsNullOrEmpty(orig)) continue;
                map[NormKey(orig)] = new JsonFileEntry
                {
                    OutputPath = GetStrProp(f, "output_path"),
                    Status = GetStrProp(f, "status"),
                    Message = GetStrProp(f, "message"),
                };
            }
            return map;
        }
        catch (Exception)
        {
            return null;
        }
    }
    private static string? GetStrProp(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => v.ToString(),
        };
    }
    private static string ExtractErrorText(string stderr, string stdout)
    {
        var text = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        if (string.IsNullOrWhiteSpace(text)) return "";
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        if (line.Length == 0) return "";
        return line.Length > 90 ? line[..90] + "…" : line;
    }
    private static CaesiumProcessResult RunProcess(string exe, IReadOnlyList<string> args, int timeoutMs, Func<bool> abort)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start())
                return new CaesiumProcessResult { ExitCode = -1, StdErr = "无法启动 caesiumclt.exe" };
        }
        catch (Exception ex)
        {
            return new CaesiumProcessResult { ExitCode = -1, StdErr = ex.Message };
        }
        try { proc.StandardInput.Close(); } catch (Exception) { }
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        long deadline = Environment.TickCount64 + Math.Max(1000, timeoutMs);
        bool cancelled = false;
        bool timedOut = false;
        while (true)
        {
            if (proc.WaitForExit(100)) break;
            if (SafeAbort(abort)) { cancelled = true; break; }
            if (Environment.TickCount64 > deadline) { timedOut = true; break; }
        }
        if (cancelled || timedOut)
        {
            try { proc.Kill(entireProcessTree: true); } catch (Exception) { }
            try { proc.WaitForExit(3000); } catch (Exception) { }
            if (cancelled)
                return new CaesiumProcessResult { ExitCode = -1, StdErr = "已取消", Cancelled = true };
            return new CaesiumProcessResult { ExitCode = -1, StdErr = "caesiumclt 压缩超时（30 分钟），已终止" };
        }
        string stdOut = "", stdErr = "";
        try
        {
            Task.WaitAll(new Task[] { outTask, errTask }, 10000);
            if (outTask.IsCompleted) stdOut = outTask.Result ?? "";
            if (errTask.IsCompleted) stdErr = errTask.Result ?? "";
        }
        catch (Exception) { }
        int exitCode;
        try { exitCode = proc.ExitCode; } catch (Exception) { exitCode = -1; }
        return new CaesiumProcessResult { ExitCode = exitCode, StdOut = stdOut, StdErr = stdErr };
    }
    private static string BuildSummary(CaesiumCompressResult r, string? firstError)
    {
        var parts = new List<string>();
        if (r.Compressed > 0)
            parts.Add($"压缩 {r.Compressed} 张（{ArchiveSniff.HumanSize(r.BytesBefore)} → {ArchiveSniff.HumanSize(r.BytesAfter)}）");
        if (r.Skipped > 0) parts.Add($"跳过 {r.Skipped} 张");
        if (r.Failed > 0)
        {
            var err = string.IsNullOrWhiteSpace(firstError) ? "" : "：" + firstError!.Trim();
            parts.Add($"部分失败（{r.Failed} 张）{err}");
        }
        if (r.Disguised > 0) parts.Add($"排除伪装图片 {r.Disguised} 张");
        if (r.NotImage > 0) parts.Add($"排除非图片 {r.NotImage} 个");
        return parts.Count == 0 ? "" : string.Join("，", parts);
    }
    private static bool SafeAbort(Func<bool>? abort)
    {
        if (abort == null) return false;
        try { return abort(); }
        catch (Exception) { return false; }
    }
    private static long TryLen(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.Length : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }
    private static void TryDeleteDir(string dir)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                return;
            }
            catch (Exception)
            {
                Thread.Sleep(80);
            }
        }
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { }
    }
}
