using System.IO;
using System.Text;

namespace AutoUnzip.Kernel;

/// <summary>磁盘日志，按档位决定写什么（0 不保存 / 1 简易 / 2 完整）。</summary>
public class RunLogger
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private readonly object _lock = new();
    public string Dir { get; }
    public string FullPath { get; }
    public string SimplePath { get; }
    public int Mode { get; private set; }

    public RunLogger(string directory, int mode = 0)
    {
        Dir = directory;
        FullPath = System.IO.Path.Combine(Dir, AppInfo.LogFileName);
        SimplePath = System.IO.Path.Combine(Dir, AppInfo.SimpleLogName);
        Mode = SettingsStore.ClampLogMode(mode);
        Trim(FullPath);
        Trim(SimplePath);
    }

    private static void Trim(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                File.WriteAllText(path, "", Encoding.UTF8);
        }
        catch (Exception) { }
    }

    private static void Append(string path, string line)
    {
        try
        {
            File.AppendAllText(path, line, new UTF8Encoding(false));
        }
        catch (Exception) { }
    }

    public string ModeText => AppInfo.LogModeLabels[Mode];

    public void SetMode(int mode)
    {
        lock (_lock) Mode = SettingsStore.ClampLogMode(mode);
    }

    /// <summary>完整日志（仅 2 档）。</summary>
    public void Write(string text)
    {
        if (Mode != 2) return;
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}\n";
        lock (_lock) Append(FullPath, line);
    }

    /// <summary>简易日志（仅 1 档）：一行 = 时间 + 成功解压的文件。</summary>
    public void WriteSuccess(string name)
    {
        if (Mode != 1) return;
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {name}\n";
        lock (_lock) Append(SimplePath, line);
    }

    public void Clear()
    {
        lock (_lock)
        {
            foreach (var path in new[] { FullPath, SimplePath })
            {
                try { if (File.Exists(path)) File.WriteAllText(path, "", Encoding.UTF8); }
                catch (Exception) { }
            }
        }
    }
}
