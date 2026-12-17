using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;

namespace AutoUnzip;

/// <summary>Windows 互操作：单实例、窗口置前、标题栏变色、任务栏闪烁、拖放。</summary>
public static class Win32
{
    // ---- 单实例 ----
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

    // ---- 窗口置前 ----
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

    // ---- 标题栏变色 ----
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

    // ---- 任务栏闪烁 ----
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
                dwFlags = 0x00000001 | 0x00000002, // FLASHW_CAPTION | FLASHW_TRAY
                uCount = (uint)Math.Max(1, times) * 2,
            };
            return FlashWindowEx(ref info);
        }
        catch (Exception) { return false; }
    }

    // ---- 拖放（WM_DROPFILES）----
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

    // ---- 磁盘符 / 目录查询 ----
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
}
