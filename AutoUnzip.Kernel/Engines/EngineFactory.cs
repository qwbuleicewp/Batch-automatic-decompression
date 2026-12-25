using Microsoft.Win32;

namespace AutoUnzip.Kernel;

/// <summary>引擎选择（Bandizip 优先，其次 7-Zip，最后内置）。</summary>
public static class EngineFactory
{
    public static IExtractEngine Build(SettingsStore settings)
    {
        var bz = FindBandizip(settings.Data.TryGetValue("engine_bandizip", out var b) ? b?.ToString() ?? "" : "");
        if (bz != null) return new BandizipEngine(bz);
        var seven = Find7z(settings.Data.TryGetValue("engine_7z", out var s) ? s?.ToString() ?? "" : "");
        if (seven != null) return new SevenZipEngine(seven);
        return new BuiltinEngine();
    }

    /// <summary>[新想法1] 按同配置构造独立引擎实例，供并行密码试解线程独占（避免共享 CliEngine._proc）。</summary>
    public static IExtractEngine BuildIndependent(IExtractEngine template) => template.Clone();

    public static string? FindBandizip(string custom = "")
    {
        var candidates = new List<string>();
        if (custom.Length > 0) candidates.Add(custom);

        var root = AppPaths.AppRoot();
        candidates.Add(System.IO.Path.Combine(root, "bandizip", "bz.exe"));
        candidates.Add(System.IO.Path.Combine(root, "bz.exe"));

        // 注册表
        try
        {
            foreach (var sub in new[] { @"SOFTWARE\Bandizip", @"SOFTWARE\WOW6432Node\Bandizip" })
            {
                AddFromRegistry(candidates, Registry.LocalMachine, sub,
                    new[] { "ProgramFolder", "InstallPath", "ProgramPath" });
            }
            AddFromRegistry(candidates, Registry.CurrentUser, @"SOFTWARE\Bandizip",
                new[] { "ProgramFolder", "InstallPath", "ProgramPath" });

            foreach (var sub in new[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
            })
            {
                using var key = Registry.LocalMachine.OpenSubKey(sub);
                if (key == null) continue;
                foreach (var itemName in key.GetSubKeyNames())
                {
                    using var item = key.OpenSubKey(itemName);
                    if (item == null) continue;
                    var display = item.GetValue("DisplayName")?.ToString() ?? "";
                    if (!display.ToLowerInvariant().Contains("bandizip")) continue;
                    var location = item.GetValue("InstallLocation")?.ToString();
                    if (!string.IsNullOrEmpty(location))
                        candidates.Add(System.IO.Path.Combine(location, "bz.exe"));
                }
            }
        }
        catch (Exception) { }

        foreach (var env in new[] { "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "LOCALAPPDATA" })
        {
            var baseDir = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrEmpty(baseDir))
                candidates.Add(System.IO.Path.Combine(baseDir, "Bandizip", "bz.exe"));
        }
        candidates.Add(System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bandizip", "bz.exe"));

        foreach (var item in candidates)
        {
            try { if (File.Exists(item)) return item; }
            catch (Exception) { }
        }
        return null;
    }

    private static void AddFromRegistry(List<string> candidates, RegistryKey hive, string sub, string[] valueNames)
    {
        try
        {
            using var key = hive.OpenSubKey(sub);
            if (key == null) return;
            foreach (var name in valueNames)
            {
                var value = key.GetValue(name)?.ToString();
                if (string.IsNullOrEmpty(value)) continue;
                candidates.Add(System.IO.Path.GetExtension(value).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                    ? value
                    : System.IO.Path.Combine(value, "bz.exe"));
            }
        }
        catch (Exception) { }
    }

    public static string? Find7z(string custom = "")
    {
        var candidates = new List<string>();
        if (custom.Length > 0) candidates.Add(custom);
        var root = AppPaths.AppRoot();
        candidates.Add(System.IO.Path.Combine(root, "7zip", "7z.exe"));
        candidates.Add(System.IO.Path.Combine(root, "7zip", "7za.exe"));
        candidates.Add(System.IO.Path.Combine(root, "7z.exe"));
        candidates.Add(System.IO.Path.Combine(root, "7za.exe"));

        foreach (var env in new[] { "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432" })
        {
            var baseDir = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrEmpty(baseDir))
            {
                candidates.Add(System.IO.Path.Combine(baseDir, "7-Zip", "7z.exe"));
                candidates.Add(System.IO.Path.Combine(baseDir, "NanaZip", "7z.exe"));
            }
        }

        foreach (var item in candidates)
        {
            try
            {
                if (!File.Exists(item)) continue;
                var name = System.IO.Path.GetFileName(item).ToLowerInvariant();
                if (name is "7za.exe" or "7zr.exe") return item;
                if (File.Exists(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(item)!, "7z.dll")))
                    return item;
            }
            catch (Exception) { }
        }
        return null;
    }
}
