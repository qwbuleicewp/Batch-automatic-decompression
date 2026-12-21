using System.Runtime.InteropServices;

namespace AutoUnzip.Kernel;

/// <summary>Shell 互操作：回收站删除、文件属性、刷新资源管理器、打开文件。</summary>
public static class ShellInterop
{
    private const int FO_DELETE = 3;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT lpFileOp);

    /// <summary>删除到回收站。成功返回 null，失败返回错误描述。</summary>
    public static string? RecyclePaths(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        if (list.Count == 0) return null;
        var payload = string.Join("\0", list) + "\0\0";
        var op = new SHFILEOPSTRUCT
        {
            hwnd = IntPtr.Zero,
            wFunc = FO_DELETE,
            pFrom = payload,
            pTo = null,
            fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI),
        };
        int result;
        try { result = SHFileOperationW(ref op); }
        catch (Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; }
        if (result != 0) return $"SHFileOperation 返回 {result}";
        if (op.fAnyOperationsAborted != 0) return "删除被中止";
        return null;
    }

    /// <summary>删除单个文件，返回错误描述（成功为空字符串）。</summary>
    public static string DeleteFile(string path, bool recycle)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return "";
        }
        catch (Exception) { return ""; }
        if (recycle)
        {
            var error = RecyclePaths(new[] { path });
            if (error == null) return "";
        }
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else File.Delete(path);
            return "";
        }
        catch (Exception ex) { return ex.Message; }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ShellExecuteW(IntPtr hwnd, string lpOperation, string lpFile,
        string? lpParameters, string? lpDirectory, int nShowCmd);

    /// <summary>显示文件属性对话框。</summary>
    public static bool ShowProperties(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return false;
        try
        {
            var result = ShellExecuteW(IntPtr.Zero, "properties", path, null, null, 5);
            return result.ToInt64() > 32;
        }
        catch (Exception) { return false; }
    }

    /// <summary>[v3.7.2+] 在资源管理器中定位并选中文件（explorer /select,）；失败退回打开所在文件夹。</summary>
    public static bool SelectInFolder(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                var args = "/select,\"" + path + "\"";
                var ret = ShellExecuteW(IntPtr.Zero, "open", "explorer.exe", args, null, 1);
                if (ret.ToInt64() > 32) return true;
            }
        }
        catch (Exception) { }
        try
        {
            var dir = File.Exists(path) ? System.IO.Path.GetDirectoryName(path) : path;
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                ShellExecuteW(IntPtr.Zero, "open", dir!, null, null, 1);
                return true;
            }
        }
        catch (Exception) { }
        return false;
    }

    /// <summary>用系统默认方式打开文件或文件夹。</summary>
    public static bool OpenPath(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return false;
            ShellExecuteW(IntPtr.Zero, "open", path, null, null, 1);
            return true;
        }
        catch (Exception) { return false; }
    }

    private const long SHCNE_ASSOCCHANGED = 0x08000000;
    private const long SHCNE_UPDATEDIR = 0x00001000;
    private const uint SHCNF_IDLIST = 0x0000;
    private const uint SHCNF_PATHW = 0x0005;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(long wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    /// <summary>通知 Windows Shell 刷新资源管理器窗口。</summary>
    public static bool RefreshExplorer(string? folder = null)
    {
        try
        {
            if (folder != null)
            {
                var path = System.IO.Path.GetFullPath(folder);
                var ptr = Marshal.StringToHGlobalUni(path);
                try { SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW, ptr, IntPtr.Zero); }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            else
            {
                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
            }
            return true;
        }
        catch (Exception) { return false; }
    }
}
