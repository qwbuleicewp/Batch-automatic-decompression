using System.IO;
using System.Text;
namespace AutoUnzip.Kernel;
public sealed class LaunchCommand
{
    public string Mode { get; set; } = "queue";   // queue / plugin
    public string Plugin { get; set; } = "";      // 插件 id 或显示名
    public List<string> Paths { get; set; } = new();
    public bool IsPlugin => string.Equals(Mode, "plugin", StringComparison.OrdinalIgnoreCase);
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
                if (i + 1 < list.Count) cmd.Plugin = (list[++i] ?? "").Trim();
                continue;
            }
            if (string.Equals(a, "--queue", StringComparison.OrdinalIgnoreCase)) continue;
            if (a.StartsWith("-")) continue;
            var p = ArchiveSniff.CleanPathText(a);
            if (p.Length > 0 && (File.Exists(p) || Directory.Exists(p))) cmd.Paths.Add(p);
        }
        return cmd;
    }
}
public static class LaunchCommandQueue
{
    public static string Dir => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AutoUnzip_launch_queue");
    public static bool Enqueue(LaunchCommand cmd)
    {
        try
        {
            if (cmd == null || cmd.Paths.Count == 0) return false;
            Directory.CreateDirectory(Dir);
            var lines = new List<string> { cmd.IsPlugin ? "plugin" : "queue", cmd.IsPlugin ? (cmd.Plugin ?? "") : "" };
            lines.AddRange(cmd.Paths);
            var name = $"{DateTime.UtcNow.Ticks:D19}_{Guid.NewGuid():N}.req";
            var tmp = System.IO.Path.Combine(Dir, name + ".tmp");
            var fin = System.IO.Path.Combine(Dir, name);
            File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
            File.Move(tmp, fin, overwrite: true);
            return true;
        }
        catch (Exception) { return false; }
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
                    if (lines.Length < 3) continue;
                    var cmd = new LaunchCommand
                    {
                        Mode = lines[0].Trim().ToLowerInvariant() == "plugin" ? "plugin" : "queue",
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
