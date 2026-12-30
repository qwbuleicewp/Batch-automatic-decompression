using Microsoft.Win32;

namespace AutoUnzip.Kernel;

/// <summary>
/// [v4.2.0] 资源管理器右键菜单集成（仅写 HKCU，无需管理员权限）：
///   - 文件 / 文件夹 → 「添加到自动解压队列(Q)」：主窗口入队自动解压；
///   - 文件 / 文件夹 → 「添加到插件队列(W)」二级菜单：按已安装 mod/ 插件动态生成子项；
///   - 由「设置 → 常规」的 context_menu_enable 开关控制，关闭时清理全部注册表项。
/// 二级菜单采用 ExtendedSubCommandsKey（REG_SZ 值指向 HKCU\Software\Classes\AutoUnzipPluginMenu），
/// 子动词放在该键的 shell 子键下；注意 ExtendedSubCommandsKey 必须是「值」而不是「子键」，
/// 否则资源管理器只显示父项、不生成级联子菜单（已用 IContextMenu::QueryContextMenu 实测）。
/// </summary>
public static class ContextMenuManager
{
    private const string QuickKey = "AutoUnzipQuickQueue";
    private const string PluginKey = "AutoUnzipPluginQueue";
    private const string PluginMenuClass = "AutoUnzipPluginMenu";
    private const string LegacyVerbPrefix = "AutoUnzip.Plugin.";
    private const string PluginVerbPrefix = "AutoUnzipPlugin";
    private const string QuickText = "添加到自动解压队列(&Q)";
    private const string PluginText = "添加到插件队列(&W)";

    // [v4.3.2] 注册表根：默认 Software；验证测试可通过 AUTOUNZIP_REG_ROOT 指向隔离键，避免改动真实右键菜单
    private static string RegBase
    {
        get
        {
            var v = Environment.GetEnvironmentVariable("AUTOUNZIP_REG_ROOT");
            return string.IsNullOrWhiteSpace(v) ? "Software" : v!.Trim().TrimEnd('\\');
        }
    }
    private static string ShellRootStar => RegBase + @"\Classes\*\shell";
    private static string ShellRootDir => RegBase + @"\Classes\Directory\shell";
    private static string PluginMenuClassPath => RegBase + @"\Classes\" + PluginMenuClass;
    private static string CommandStoreRoot => RegBase + @"\Microsoft\Windows\CurrentVersion\Explorer\CommandStore\shell";

    /// <summary>按设置同步右键菜单；返回错误文本（空 = 成功）。</summary>
    public static string Sync(SettingsStore settings, string? exePath = null)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return "";
            // [v4.3.2] 隔离数据目录（AUTOUNZIP_DATA_DIR，调试/测试临时实例）绝不读写真实右键菜单注册表：
            // 防止临时副本（尤其 context_menu_enable=false 的验证实例）把当前用户正在使用的 Q/W 菜单项删掉。
            // 出厂后首次正常运行会写入 HKCU 并持久保留，软件退出/未启动时右键菜单始终可用。
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AUTOUNZIP_DATA_DIR"))) return "";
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
        // 级联菜单父项不能带 command 子键，子动词统一放在 PluginMenuClass\shell 下
        try { key.DeleteSubKeyTree("command", false); } catch (Exception) { }
        key.SetValue("ExtendedSubCommandsKey", PluginMenuClass);
    }

    /// <summary>在 HKCU\Software\Classes\AutoUnzipPluginMenu\shell 下写入每个插件的子动词。</summary>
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
