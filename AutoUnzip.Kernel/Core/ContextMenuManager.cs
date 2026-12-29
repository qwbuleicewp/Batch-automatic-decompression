using Microsoft.Win32;
namespace AutoUnzip.Kernel;
public static class ContextMenuManager
{
    private const string ShellRootStar = @"Software\Classes\*\shell";
    private const string ShellRootDir = @"Software\Classes\Directory\shell";
    private const string QuickKey = "AutoUnzipQuickQueue";
    private const string PluginKey = "AutoUnzipPluginQueue";
    private const string PluginMenuClass = "AutoUnzipPluginMenu";
    private const string PluginMenuClassPath = @"Software\Classes\" + PluginMenuClass;
    private const string CommandStoreRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\CommandStore\shell";
    private const string LegacyVerbPrefix = "AutoUnzip.Plugin.";
    private const string PluginVerbPrefix = "AutoUnzipPlugin";
    private const string QuickText = "添加到自动解压队列(&Q)";
    private const string PluginText = "添加到插件队列(&W)";
    public static string Sync(SettingsStore settings, string? exePath = null)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return "";
            bool enabled = settings.ContextMenuEnabled;
            RemoveAll();
            if (!enabled) return "";
            var exe = !string.IsNullOrWhiteSpace(exePath) ? exePath!.Trim().Trim('"') : (Environment.ProcessPath ?? "");
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                return "未找到程序 exe 路径";
            var plugins = new List<PluginInfo>();
            try { plugins = PluginScanner.Scan(settings); } catch (Exception) { }
            if (plugins.Count > 0) WritePluginVerbs(exe, plugins);
            foreach (var root in new[] { ShellRootStar, ShellRootDir })
            {
                WriteQuick(root, exe);
                if (plugins.Count > 0) WritePluginMenu(root, exe);
            }
            return "";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
    private static void WriteQuick(string shellRoot, string exe)
    {
        var path = $@"{shellRoot}\{QuickKey}";
        using var key = Registry.CurrentUser.CreateSubKey(path);
        if (key == null) return;
        key.SetValue("", "");
        key.SetValue("MUIVerb", QuickText);
        key.SetValue("Icon", $"\"{exe}\",0");
        key.SetValue("MultiSelectModel", "Player");
        using var cmd = key.CreateSubKey("command");
        cmd?.SetValue(null, $"\"{exe}\" --queue \"%1\"");
    }
    private static void WritePluginMenu(string shellRoot, string exe)
    {
        var path = $@"{shellRoot}\{PluginKey}";
        using var key = Registry.CurrentUser.CreateSubKey(path);
        if (key == null) return;
        key.SetValue("", "");
        key.SetValue("MUIVerb", PluginText);
        key.SetValue("Icon", $"\"{exe}\",0");
        key.SetValue("MultiSelectModel", "Player");
        try { key.DeleteSubKeyTree("command", false); } catch (Exception) { }
        key.SetValue("ExtendedSubCommandsKey", PluginMenuClass);
    }
    private static void WritePluginVerbs(string exe, List<PluginInfo> plugins)
    {
        using var cls = Registry.CurrentUser.CreateSubKey(PluginMenuClassPath);
        if (cls == null) return;
        using var shell = cls.CreateSubKey("shell");
        if (shell == null) return;
        for (int i = 0; i < plugins.Count; i++)
        {
            var p = plugins[i];
            using var sk = shell.CreateSubKey(PluginVerbPrefix + i);
            if (sk == null) continue;
            var name = string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name;
            sk.SetValue("", "");
            sk.SetValue("MUIVerb", name);
            sk.SetValue("Icon", $"\"{exe}\",0");
            sk.SetValue("MultiSelectModel", "Player");
            using var cmd = sk.CreateSubKey("command");
            cmd?.SetValue(null, $"\"{exe}\" --plugin-queue \"{p.Id}\" \"%1\"");
        }
    }
    private static void RemoveAll()
    {
        foreach (var root in new[] { ShellRootStar, ShellRootDir })
        {
            DeleteTree($@"{root}\{QuickKey}");
            DeleteTree($@"{root}\{PluginKey}");
        }
        DeleteTree(PluginMenuClassPath);
        try
        {
            using var store = Registry.CurrentUser.OpenSubKey(CommandStoreRoot, writable: true);
            if (store == null) return;
            foreach (var name in store.GetSubKeyNames())
                if (name.StartsWith(LegacyVerbPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    try { store.DeleteSubKeyTree(name, false); } catch (Exception) { }
                }
        }
        catch (Exception) { }
    }
    private static void DeleteTree(string path)
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(path, false); } catch (Exception) { }
    }
}
