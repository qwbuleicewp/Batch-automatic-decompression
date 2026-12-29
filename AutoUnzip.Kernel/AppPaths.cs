using System.IO;
namespace AutoUnzip.Kernel;
public static class AppPaths
{
    public static string AppRoot()
    {
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe))
            return System.IO.Path.GetDirectoryName(exe) ?? Directory.GetCurrentDirectory();
        return Directory.GetCurrentDirectory();
    }
    public static string PickDataDir()
    {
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
