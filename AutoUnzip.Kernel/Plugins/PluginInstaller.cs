using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoUnzip.Kernel;

/// <summary>[v3.4.4+] 拖入 *.exe 自动安装插件的安装结果。</summary>
public class PluginInstallResult
{
    public bool Ok { get; set; }
    public string ExePath { get; set; } = "";
    public string PluginDir { get; set; } = "";
    public string EntryPath { get; set; } = "";
    public string ManifestPath { get; set; } = "";
    public string PluginId { get; set; } = "";
    public string PluginName { get; set; } = "";
    /// <summary>清单是否来自 exe 内置的 --serve manifest 应答。</summary>
    public bool FromExeManifest { get; set; }
    /// <summary>目标目录已有 plugin.json，本次保留并补全其字段。</summary>
    public bool ReusedExistingManifest { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>
/// [v3.4.4+] 插件安装器：把带插件接口的 *.exe 复制到 mod/&lt;exe名&gt;/，并在同目录生成 / 补全 plugin.json。
/// 生成 plugin.json 时优先读取 exe 自带清单（--serve + {"action":"manifest"}），
/// 读不到则按 exe 文件名生成默认清单（entrypoint = exe 文件名，插件 id = 目录名）。
/// 已存在的插件目录不覆盖原 plugin.json 的既有字段（避免更新 exe 时丢失手工配置），只补缺失字段并修正入口。
/// </summary>
public static class PluginInstaller
{
    private static readonly JsonSerializerOptions ManifestWriteOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static PluginInstallResult InstallExe(SettingsStore settings, string exePath, int probeTimeoutMs = 8000)
    {
        var result = new PluginInstallResult();
        try
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                result.Message = "安装失败：文件不存在";
                return result;
            }
            var fileName = System.IO.Path.GetFileName(exePath);
            if (!System.IO.Path.GetExtension(fileName).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                result.Message = $"只支持 *.exe 插件：{fileName}";
                return result;
            }

            var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
            var folder = SanitizeFolderName(stem);
            var modDir = PluginScanner.ModDir(settings);
            Directory.CreateDirectory(modDir);
            var pluginDir = System.IO.Path.Combine(modDir, folder);
            Directory.CreateDirectory(pluginDir);

            var srcFull = System.IO.Path.GetFullPath(exePath);
            var destExe = System.IO.Path.Combine(pluginDir, fileName);
            var dstFull = System.IO.Path.GetFullPath(destExe);
            if (!string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
                File.Copy(srcFull, dstFull, overwrite: true);

            var manifestPath = System.IO.Path.Combine(pluginDir, "plugin.json");
            JsonObject? existing = null;
            if (File.Exists(manifestPath))
            {
                try
                {
                    existing = JsonValueToObject(File.ReadAllText(manifestPath, Encoding.UTF8));
                }
                catch (Exception) { }
            }

            JsonObject? probed = null;
            JsonObject? sidecar = null;
            bool protocolResponded = false;
            if (existing == null)
            {
                // 新建清单（或已有清单损坏）：尝试从 exe 内置的 --serve manifest 读取真实清单
                (protocolResponded, probed) = ProbeManifest(srcFull, probeTimeoutMs);
                if (probed == null)
                {
                    // 兼容 exe 未内置清单、但源目录带着配套 plugin.json 的插件（如 apate.exe / restoreab.exe）
                    try
                    {
                        var srcManifest = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(srcFull) ?? "", "plugin.json");
                        if (File.Exists(srcManifest) &&
                            !string.Equals(System.IO.Path.GetFullPath(srcManifest), System.IO.Path.GetFullPath(manifestPath), StringComparison.OrdinalIgnoreCase))
                        {
                            var candidate = JsonValueToObject(File.ReadAllText(srcManifest, Encoding.UTF8));
                            var ep = JsonString(candidate?["entrypoint"]);
                            if (candidate != null && (ep.Length == 0 || ep.Equals(fileName, StringComparison.OrdinalIgnoreCase)))
                                sidecar = candidate;
                        }
                    }
                    catch (Exception) { }
                }
            }

            var manifest = existing != null
                ? (JsonObject)existing.DeepClone()
                : probed != null ? (JsonObject)probed.DeepClone()
                : sidecar != null ? (JsonObject)sidecar.DeepClone()
                : new JsonObject();
            result.ReusedExistingManifest = existing != null;
            result.FromExeManifest = probed != null || sidecar != null;

            // 补全缺失字段（已有字段原样保留）
            Ensure(manifest, "id", JsonValue.Create(folder));
            Ensure(manifest, "name", JsonValue.Create(stem));
            Ensure(manifest, "version", JsonValue.Create("1.0.0"));
            Ensure(manifest, "author", JsonValue.Create("local"));
            Ensure(manifest, "license", JsonValue.Create("private-use"));
            Ensure(manifest, "min_app_version", JsonValue.Create(AppInfo.AppVersion));
            Ensure(manifest, "visibility", JsonValue.Create("private"));
            Ensure(manifest, "enabled_default", JsonValue.Create(false));
            Ensure(manifest, "capabilities", new JsonArray());
            Ensure(manifest, "timeout_ms", JsonValue.Create(600000));
            Ensure(manifest, "max_size_mb", JsonValue.Create(8192));

            // entrypoint 必须是本目录里真实存在的文件：缺失 / 指向不存在的 adapter.py 时改为 exe 文件名
            var entryName = JsonString(manifest["entrypoint"]);
            if (entryName.Length == 0 || !File.Exists(System.IO.Path.Combine(pluginDir, entryName)))
            {
                entryName = fileName;
                manifest["entrypoint"] = JsonValue.Create(entryName);
            }

            // 新建目录的插件 id 若与 mod 下其它插件冲突，退用目录名并保证唯一，避免被扫描器去重隐藏
            var id = JsonString(manifest["id"]);
            if (string.IsNullOrWhiteSpace(id)) id = folder;
            if (!result.ReusedExistingManifest)
            {
                var existingIds = CollectOtherPluginIds(modDir, pluginDir);
                if (existingIds.Contains(id))
                {
                    id = folder;
                    for (var n = 2; existingIds.Contains(id); n++) id = $"{folder}-{n}";
                    manifest["id"] = JsonValue.Create(id);
                }
            }

            var json = manifest.ToJsonString(ManifestWriteOpts) + "\n";
            var tmp = manifestPath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, manifestPath, overwrite: true);

            result.Ok = true;
            result.ExePath = dstFull;
            result.PluginDir = pluginDir;
            result.EntryPath = System.IO.Path.Combine(pluginDir, entryName);
            result.ManifestPath = manifestPath;
            result.PluginId = id;
            result.PluginName = JsonString(manifest["name"]) is { Length: > 0 } name ? name : stem;

            var sourceNote = result.ReusedExistingManifest
                ? "保留已有 plugin.json 并补全"
                : probed != null
                    ? "已读取 exe 内置清单生成 plugin.json"
                    : sidecar != null
                        ? "已读取 exe 同目录清单生成 plugin.json"
                        : protocolResponded
                            ? "exe 未内置清单，已生成默认 plugin.json"
                            : "未读取到内置清单，已按文件名生成默认 plugin.json";
            result.Message = $"已安装插件：{result.PluginName}（{result.PluginId}）→ mod/{System.IO.Path.GetFileName(pluginDir)}/（{sourceNote}）";
            return result;
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Message = "安装失败：" + ex.Message;
            return result;
        }
    }

    private static void Ensure(JsonObject obj, string key, JsonNode? value)
    {
        if (!obj.ContainsKey(key) || obj[key] is null) obj[key] = value;
    }

    private static string JsonString(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s ?? "";
        return node?.ToString() ?? "";
    }

    private static JsonObject? JsonValueToObject(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (Exception) { return null; }
    }

    /// <summary>把 exe 文件名清理成合法的插件文件夹名（去除非法字符、保留中文，兜底 plugin）。</summary>
    public static string SanitizeFolderName(string stem)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in (stem ?? "").Trim())
        {
            if (c < 32 || Array.IndexOf(invalid, c) >= 0) sb.Append('_');
            else sb.Append(c);
        }
        var name = sb.ToString().Trim().TrimEnd('.');
        if (name.Length == 0) name = "plugin";
        if (ReservedNames.Contains(name)) name = "_" + name;
        if (name.Length > 80) name = name[..80].TrimEnd(' ', '.');
        return name.Length == 0 ? "plugin" : name;
    }

    private static HashSet<string> CollectOtherPluginIds(string modDir, string selfDir)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var selfFull = System.IO.Path.GetFullPath(selfDir);
            foreach (var dir in Directory.EnumerateDirectories(modDir))
            {
                if (string.Equals(System.IO.Path.GetFullPath(dir), selfFull, StringComparison.OrdinalIgnoreCase)) continue;
                var mp = System.IO.Path.Combine(dir, "plugin.json");
                if (!File.Exists(mp)) continue;
                var obj = JsonValueToObject(File.ReadAllText(mp, Encoding.UTF8));
                var id = JsonString(obj?["id"]);
                if (id.Length > 0) ids.Add(id);
            }
        }
        catch (Exception) { }
        return ids;
    }

    /// <summary>
    /// 以从机模式（--serve）向 exe 发送 manifest 请求。
    /// 返回：exe 是否按插件协议回了合法 JSON（responded）；以及其中的 manifest 对象（若有）。
    /// </summary>
    private static (bool responded, JsonObject? manifest) ProbeManifest(string exePath, int timeoutMs)
    {
        try
        {
            var req = PluginProtocol.BuildRequest("manifest", "", "", "", new Dictionary<string, object?>());
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = System.IO.Path.GetDirectoryName(exePath) ?? "",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("--serve");

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            try
            {
                proc.StandardInput.Write(req);
                proc.StandardInput.Close();
            }
            catch (Exception) { }

            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(Math.Max(500, timeoutMs)))
            {
                try { proc.Kill(true); } catch (Exception) { }
                try { proc.WaitForExit(1000); } catch (Exception) { }
                return (false, null);
            }
            var stdout = outTask.GetAwaiter().GetResult();
            _ = errTask.GetAwaiter().GetResult();

            // 兼容单行 JSON 或最后一行 JSON；多条输出时取最后一条可解析的对象
            foreach (var rawLine in stdout.Split('\n').Reverse())
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                JsonObject? root;
                try { root = JsonNode.Parse(line) as JsonObject; }
                catch (Exception) { continue; }
                if (root == null) continue;

                if (root["ok"] is JsonValue okNode && okNode.TryGetValue<bool>(out var ok))
                {
                    if (ok && root["manifest"] is JsonObject man)
                        return (true, (JsonObject)man.DeepClone());
                    return (true, null);
                }
                // 少数实现可能直接返回 manifest 对象本身（无 {ok,manifest} 包装）
                if (root.ContainsKey("entrypoint") || root.ContainsKey("id"))
                    return (true, (JsonObject)root.DeepClone());
            }
            return (false, null);
        }
        catch (Exception)
        {
            // 非 PE 可执行文件 / 无权限 / 无法启动：按无内置清单处理
            return (false, null);
        }
    }
}
