using System.IO;

namespace AutoUnzip.Kernel;

/// <summary>程序路径工具（对应 _app_root / _res_root / _pick_data_dir）。</summary>
public static class AppPaths
{
    /// <summary>程序自身所在目录（exe 所在目录）。</summary>
    public static string AppRoot()
    {
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe))
            return System.IO.Path.GetDirectoryName(exe) ?? Directory.GetCurrentDirectory();
        return Directory.GetCurrentDirectory();
    }

    /// <summary>配置目录：优先程序目录（绿色便携），不可写时退回 %APPDATA%。</summary>
    public static string PickDataDir()
    {
        // 调试/测试用：允许通过环境变量指定数据目录（不影响正常使用）
        var overrideDir = Environment.GetEnvironmentVariable("AUTOUNZIP_DATA_DIR");
        if (!string.IsNullOrEmpty(overrideDir) && Directory.Exists(overrideDir)) return overrideDir;
        var root = AppRoot();
        try
        {
            var probe = System.IO.Path.Combine(root, ".write_probe");
            File.WriteAllBytes(probe, new byte[] { 0 });
            File.Delete(probe);
            return root;
        }
        catch (Exception)
        {
            // 不可写，退回 APPDATA
        }
        var appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var baseDir = System.IO.Path.Combine(appdata, AppInfo.AppName);
        try
        {
            Directory.CreateDirectory(baseDir);
            return baseDir;
        }
        catch (Exception)
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
    }
}
