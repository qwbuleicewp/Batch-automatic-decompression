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

    // ---- [v4.3.0] 后台低内存：进入托盘/后台完成后压缩工作集 ----
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    /// <summary>把进程工作集尽量换出物理内存（SetProcessWorkingSetSize(-1,-1)），降低托盘后台驻留内存占用。</summary>
    public static void TrimWorkingSet()
    {
        try { SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1)); }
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
                // [v3.2.2+] 旧实现带 FLASHW_CAPTION，Windows 会用系统主题色（红/橙）强制闪标题栏，
                // 覆盖掉 FlashTitlebar 用 DWMWA_CAPTION_COLOR 设的绿/黄成功色，导致「显示成功却闪红」。
                // 只保留 FLASHW_TRAY 闪任务栏按钮，标题栏颜色完全由自定义色控制。
                dwFlags = 0x00000002, // FLASHW_TRAY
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

    // ---- 队列拖出：落点解析（对应 Python 的 _drop_hit / _drop_target_dir_at / _desktop_dir / _explorer_dir_for_hwnd）----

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

    /// <summary>返回鼠标落点的顶层窗口句柄与窗口类名（对应 _drop_hit）。</summary>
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

    /// <summary>系统桌面目录（考虑 OneDrive 重定向，对应 _desktop_dir）。</summary>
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

    // PowerShell Shell COM：列出已打开的资源管理器窗口（HWND -> 当前目录），对应 _PS_LIST_EXPLORER_WINDOWS
    private const string PsListExplorerWindows =
        "$ErrorActionPreference = 'SilentlyContinue'\n" +
        "$shell = New-Object -ComObject Shell.Application\n" +
        "foreach ($w in $shell.Windows()) {\n" +
        "    $p = $w.Document.Folder.Self.Path\n" +
        "    if ($p) { Write-Output (\"$($w.HWND)|$p\") }\n" +
        "}";

    /// <summary>查该资源管理器窗口当前显示的目录（对应 _explorer_dir_for_hwnd）。</summary>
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

    /// <summary>落点目录：桌面 / 已打开的资源管理器窗口；识别不到返回 null（对应 _drop_target_dir_at）。</summary>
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

    // ---- [v3.2.0+] 顶层窗口标题扫描（imgzip「打开伪装包」自动检测关闭） ----
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    /// <summary>
    /// 是否存在「标题包含 keyword」的其它进程可见顶层窗口（v3.2.0）。
    /// 排除本进程窗口，避免插件自身 UI 上的状态文字造成误匹配。
    /// </summary>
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
