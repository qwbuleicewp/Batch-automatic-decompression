using System.IO;
using System.Text;

namespace AutoUnzip.Kernel;

/// <summary>[v4.2.0] 启动/单实例转发命令：主队列（Q）或插件队列（W）；[v4.3.0] 增加 restore（恢复前台）。</summary>
public sealed class LaunchCommand
{
    public string Mode { get; set; } = "queue";   // queue / plugin / restore
    public string Plugin { get; set; } = "";      // 插件 id 或显示名
    public List<string> Paths { get; set; } = new();
    // [v4.3.0] 是否来自资源管理器右键命令（--queue / --plugin-queue）：开启系统托盘时据此决定后台静默启动
    public bool ExplicitCommand { get; set; }
    public bool IsPlugin => string.Equals(Mode, "plugin", StringComparison.OrdinalIgnoreCase);
    public bool IsRestore => string.Equals(Mode, "restore", StringComparison.OrdinalIgnoreCase);

    /// <summary>解析命令行：支持 --queue、--plugin-queue &lt;插件&gt;、--restore 与直接传入的文件/文件夹路径。</summary>
    public static LaunchCommand ParseArgs(IEnumerable<string>? args)
    {
        var cmd = new LaunchCommand();
        var list = (args ?? Array.Empty<string>()).ToList();
        for (int i = 0; i < list.Count; i++)
        {
            var a = list[i] ?? "";
            if (string.Equals(a, "--plugin-queue", StringComparison.OrdinalIgnoreCase))
            {
                cmd.Mode = "plugin";
                cmd.ExplicitCommand = true;
                if (i + 1 < list.Count) cmd.Plugin = (list[++i] ?? "").Trim();
                continue;
            }
            if (string.Equals(a, "--queue", StringComparison.OrdinalIgnoreCase))
            {
                cmd.ExplicitCommand = true;
                continue;
            }
            if (string.Equals(a, "--restore", StringComparison.OrdinalIgnoreCase))
            {
                cmd.Mode = "restore";
                continue;
            }
            if (a.StartsWith("-")) continue;
            var p = ArchiveSniff.CleanPathText(a);
            if (p.Length > 0 && (File.Exists(p) || Directory.Exists(p))) cmd.Paths.Add(p);
        }
        return cmd;
    }
}

/// <summary>
/// [v4.2.0] 单实例命令队列（临时目录 spool 文件）：右键菜单多选会为每个选中项各启动一次进程，
/// 后续实例把命令写成原子 .req 文件，由已运行主窗口轮询合并后一次性入队，避免丢路径/互相取消展开。
/// </summary>
public static class LaunchCommandQueue
{
    public static string Dir => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AutoUnzip_launch_queue");

    public static bool Enqueue(LaunchCommand cmd)
    {
        try
        {
            if (cmd == null) return false;
            if (cmd.IsRestore) return EnqueueRestore();
            if (cmd.Paths.Count == 0) return false;
            var lines = new List<string> { cmd.IsPlugin ? "plugin" : "queue", cmd.IsPlugin ? (cmd.Plugin ?? "") : "" };
            lines.AddRange(cmd.Paths);
            return WriteRequest(lines);
        }
        catch (Exception) { return false; }
    }

    /// <summary>[v4.3.0] 再次双击 exe：通知已运行实例退出托盘/悬浮球并恢复前台（不开新进程、不刷新队列）。</summary>
    public static bool EnqueueRestore()
    {
        try { return WriteRequest(new List<string> { "restore" }); }
        catch (Exception) { return false; }
    }

    private static bool WriteRequest(List<string> lines)
    {
        Directory.CreateDirectory(Dir);
        var name = $"{DateTime.UtcNow.Ticks:D19}_{Guid.NewGuid():N}.req";
        var tmp = System.IO.Path.Combine(Dir, name + ".tmp");
        var fin = System.IO.Path.Combine(Dir, name);
        File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
        File.Move(tmp, fin, overwrite: true);
        return true;
    }

    public static List<LaunchCommand> Drain()
    {
        var result = new List<LaunchCommand>();
        try
        {
            if (!Directory.Exists(Dir)) return result;
            foreach (var file in Directory.GetFiles(Dir, "*.req").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var lines = File.ReadAllLines(file, Encoding.UTF8);
                    File.Delete(file);
                    if (lines.Length == 0) continue;
                    var mode = lines[0].Trim().ToLowerInvariant();
                    if (mode == "restore")
                    {
                        result.Add(new LaunchCommand { Mode = "restore" });
                        continue;
                    }
                    if (lines.Length < 3) continue;
                    var cmd = new LaunchCommand
                    {
                        Mode = mode == "plugin" ? "plugin" : "queue",
                        Plugin = lines[1].Trim(),
                    };
                    for (int i = 2; i < lines.Length; i++)
                    {
                        var p = ArchiveSniff.CleanPathText(lines[i]);
                        if (p.Length > 0) cmd.Paths.Add(p);
                    }
                    if (cmd.Paths.Count > 0) result.Add(cmd);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        return result;
    }
}
