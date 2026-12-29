using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;
namespace AutoUnzip;
public static class Win32
{
    private const string MutexName = @"Local\AutoUnzip_SingleInstance_v1";
    private const string MsgName = "AutoUnzip_BringToFront_v1";
    private static Mutex? _singleInstanceMutex;
    public static bool AcquireSingleInstance()
    {
        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        return createdNew;
    }
    public static void NotifyExistingInstance(IEnumerable<string>? paths = null)
    {
        try
        {
            var msg = RegisterWindowMessage(MsgName);
            if (msg == 0) return;
            var payload = string.Join("\n", (paths ?? Array.Empty<string>()).Where(p => !string.IsNullOrEmpty(p)));
            if (payload.Length > 0)
            {
                var cds = new COPYDATASTRUCT
                {
                    dwData = new IntPtr(1),
                    cbData = payload.Length * 2,
                    lpData = Marshal.StringToHGlobalUni(payload),
                };
                try
                {
                    SendMessageTimeout(new IntPtr(0xFFFF), msg, IntPtr.Zero, ref cds, 0x0002, 1500, out _);
                }
                finally { Marshal.FreeHGlobal(cds.lpData); }
            }
            else
            {
                PostMessage(new IntPtr(0xFFFF), msg, IntPtr.Zero, IntPtr.Zero);
            }
        }
        catch (Exception) { }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam,
        ref COPYDATASTRUCT lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    public static void BringToFront(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                ShowWindow(hwnd, 9); // SW_RESTORE
                SetForegroundWindow(hwnd);
            }
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }
        catch (Exception) { }
    }
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    public static bool SetTitlebarColor(IntPtr hwnd, string? color)
    {
        try
        {
            int value;
            if (color != null)
            {
                var rgb = ParseRgb(color);
                if (rgb == null) return false;
                var (r, g, b) = rgb.Value;
                value = r | (g << 8) | (b << 16);
            }
            else
            {
                value = unchecked((int)0xFFFFFFFF); // DWMWA_COLOR_DEFAULT
            }
            return DwmSetWindowAttribute(hwnd, 35, ref value, sizeof(int)) == 0;
        }
        catch (Exception) { return false; }
    }
    private static (int r, int g, int b)? ParseRgb(string color)
    {
        var text = (color ?? "").TrimStart('#');
        if (text.Length != 6) return null;
        try
        {
            return (Convert.ToInt32(text[..2], 16), Convert.ToInt32(text[2..4], 16), Convert.ToInt32(text[4..6], 16));
        }
        catch (Exception) { return null; }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }
    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);
    public static bool FlashTaskbar(IntPtr hwnd, int times = 3)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            var info = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = hwnd,
                dwFlags = 0x00000002, // FLASHW_TRAY
                uCount = (uint)Math.Max(1, times) * 2,
            };
            return FlashWindowEx(ref info);
        }
        catch (Exception) { return false; }
    }
    public const int WM_DROPFILES = 0x0233;
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void DragAcceptFiles(IntPtr hWnd, bool fAccept);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(IntPtr hDrop, uint iFile, char[]? lpszFile, uint cch);
    [DllImport("shell32.dll")]
    private static extern void DragFinish(IntPtr hDrop);
    public static void EnableFileDrop(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero) DragAcceptFiles(hwnd, true);
        }
        catch (Exception) { }
    }
    public static List<string> GetDroppedFiles(IntPtr hDrop)
    {
        var paths = new List<string>();
        try
        {
            uint count = DragQueryFile(hDrop, 0xFFFFFFFF, null, 0);
            for (uint i = 0; i < count; i++)
            {
                uint length = DragQueryFile(hDrop, i, null, 0);
                var buf = new char[length + 1];
                DragQueryFile(hDrop, i, buf, length + 1);
                var s = new string(buf).TrimEnd('\0');
                if (s.Length > 0) paths.Add(s);
            }
            DragFinish(hDrop);
        }
        catch (Exception) { }
        return paths;
    }
    public static string DriveOf(string path)
    {
        try
        {
            var full = System.IO.Path.GetFullPath(path);
            var root = System.IO.Path.GetPathRoot(full);
            return (root ?? "").ToUpperInvariant();
        }
        catch (Exception)
        {
            return "";
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, char[] lpClassName, int nMaxCount);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetFolderPathW(IntPtr hwndOwner, int nFolder, IntPtr hToken, uint dwFlags, char[] pszPath);
    private const int CSIDL_DESKTOPDIRECTORY = 0x0010;
    public static (IntPtr hwnd, string className) DropHit(int x, int y)
    {
        try
        {
            var hwnd = WindowFromPoint(new POINT { x = x, y = y });
            if (hwnd == IntPtr.Zero) return (IntPtr.Zero, "");
            var top = GetAncestor(hwnd, 2); // GA_ROOT
            if (top == IntPtr.Zero) top = hwnd;
            var buf = new char[256];
            GetClassNameW(top, buf, buf.Length);
            return (top, new string(buf).TrimEnd('\0'));
        }
        catch (Exception)
        {
            return (IntPtr.Zero, "");
        }
    }
    public static string DesktopDirectory()
    {
        try
        {
            var buf = new char[1024];
            if (SHGetFolderPathW(IntPtr.Zero, CSIDL_DESKTOPDIRECTORY, IntPtr.Zero, 0, buf) == 0)
            {
                var s = new string(buf).TrimEnd('\0');
                if (s.Length > 0) return s;
            }
        }
        catch (Exception) { }
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return System.IO.Path.Combine(home, "Desktop");
        }
        catch (Exception)
        {
            return "";
        }
    }
    private const string PsListExplorerWindows =
        "$ErrorActionPreference = 'SilentlyContinue'\n" +
        "$shell = New-Object -ComObject Shell.Application\n" +
        "foreach ($w in $shell.Windows()) {\n" +
        "    $p = $w.Document.Folder.Self.Path\n" +
        "    if ($p) { Write-Output (\"$($w.HWND)|$p\") }\n" +
        "}";
    public static string? ExplorerDirectoryForHwnd(IntPtr hwnd)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                Arguments = "-NoProfile -NonInteractive -Command " + PsListExplorerWindows,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return null;
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(10000)) { try { proc.Kill(true); } catch (Exception) { } return null; }
            foreach (var line in output.Split('\n'))
            {
                var text = line.Trim();
                if (!text.Contains('|')) continue;
                var idx = text.IndexOf('|');
                var handle = text[..idx].Trim();
                var path = text[(idx + 1)..].Trim();
                if (handle == hwnd.ToString() && path.Length > 0)
                    return path;
            }
        }
        catch (Exception) { }
        return null;
    }
    public static string? DropTargetDirAt(int x, int y, Dictionary<IntPtr, string?> cache)
    {
        var (top, cls) = DropHit(x, y);
        if (top == IntPtr.Zero) return null;
        if (cache.TryGetValue(top, out var cached)) return cached;
        string? folder = null;
        if (cls is "Progman" or "WorkerW")
            folder = DesktopDirectory();
        else if (cls is "CabinetWClass" or "ExploreWClass")
            folder = ExplorerDirectoryForHwnd(top);
        cache[top] = folder;
        return folder;
    }
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    public static bool HasExternalWindowContaining(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return false;
        var me = (uint)Environment.ProcessId;
        var found = false;
        EnumWindows((hwnd, _) =>
        {
            if (found || !IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == me) return true;
            var sb = new System.Text.StringBuilder(512);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            if (sb.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase)) found = true;
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
