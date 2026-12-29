using System.IO.Compression;
using System.Text;
using System.Text.Json;
namespace AutoUnzip.Kernel;
public class PluginInfo
{
    public string Path { get; set; } = "";
    public Dictionary<string, JsonElement> Manifest { get; set; } = new();
    public string Id => GetManifestString("id") ?? System.IO.Path.GetFileNameWithoutExtension(Path);
    public string Name => GetManifestString("name") ?? System.IO.Path.GetFileNameWithoutExtension(Path);
    public string EntryPoint => GetManifestString("entrypoint") ?? "adapter.py";
    public int TimeoutMs
    {
        get
        {
            if (int.TryParse(GetManifestString("timeout_ms") ?? "60000", out var v))
                return Math.Clamp(v, 1000, 3600000);
            return 60000;
        }
    }
    public string? GetManifestString(string key)
    {
        if (Manifest.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }
}
public static class PluginProtocol
{
    public static string BuildRequest(string action, string path, string output, string password,
        Dictionary<string, object?>? options = null)
    {
        var req = new Dictionary<string, object?>
        {
            ["action"] = action,
            ["path"] = path,
            ["output"] = output,
            ["password"] = password,
            ["options"] = options ?? new Dictionary<string, object?>(),
        };
        return JsonSerializer.Serialize(req);
    }
    public static Dictionary<string, JsonElement> ParseResponse(string stdout, string stderr)
    {
        try
        {
            var json = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(stdout.Trim());
            return json ?? new Dictionary<string, JsonElement>();
        }
        catch (Exception)
        {
            return new Dictionary<string, JsonElement>
            {
                ["ok"] = JsonDocument.Parse("false").RootElement,
                ["error"] = JsonSerializer.SerializeToElement(string.IsNullOrWhiteSpace(stderr) ? "插件返回格式错误" : stderr.Trim()),
            };
        }
    }
}
public static class PluginScanner
{
    public static string ModDir(SettingsStore settings) => System.IO.Path.Combine(settings.Dir, "mod");
    public static List<PluginInfo> Scan(SettingsStore settings)
    {
        var infos = new List<PluginInfo>();
        var modDir = ModDir(settings);
        if (!Directory.Exists(modDir)) return infos;
        foreach (var path in Directory.EnumerateFileSystemEntries(modDir)
                     .OrderBy(p => System.IO.Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
        {
            Dictionary<string, JsonElement>? manifest = null;
            try
            {
                if (Directory.Exists(path))
                {
                    var mpath = System.IO.Path.Combine(path, "plugin.json");
                    if (File.Exists(mpath))
                        manifest = ParseManifest(File.ReadAllText(mpath, Encoding.UTF8));
                }
                else if (System.IO.Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    using var zf = ZipFile.OpenRead(path);
                    foreach (var entry in zf.Entries)
                    {
                        if (entry.FullName.ToLowerInvariant().EndsWith("plugin.json"))
                        {
                            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                            manifest = ParseManifest(reader.ReadToEnd());
                            break;
                        }
                    }
                }
                else if (System.IO.Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    var stem = System.IO.Path.GetFileNameWithoutExtension(path);
                    manifest = new Dictionary<string, JsonElement>
                    {
                        ["id"] = JsonSerializer.SerializeToElement(stem),
                        ["name"] = JsonSerializer.SerializeToElement(stem),
                        ["version"] = JsonSerializer.SerializeToElement("0.0.0"),
                        ["entrypoint"] = JsonSerializer.SerializeToElement(System.IO.Path.GetFileName(path)),
                        ["capabilities"] = JsonSerializer.SerializeToElement(new List<string>()),
                    };
                }
            }
            catch (Exception)
            {
                manifest = null;
            }
            if (manifest != null)
                infos.Add(new PluginInfo { Path = path, Manifest = manifest });
        }
        var unique = new Dictionary<string, PluginInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in infos)
        {
            var ident = info.Id.ToLowerInvariant();
            if (!unique.TryGetValue(ident, out var old) ||
                (Directory.Exists(info.Path) && !Directory.Exists(old.Path)))
                unique[ident] = info;
        }
        return unique.Values.OrderBy(i => System.IO.Path.GetFileName(i.Path), StringComparer.OrdinalIgnoreCase).ToList();
    }
    private static Dictionary<string, JsonElement> ParseManifest(string text)
    {
        var json = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(text);
        return json ?? new Dictionary<string, JsonElement>();
    }
}
