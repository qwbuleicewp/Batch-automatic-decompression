using System.Runtime.InteropServices;

namespace AutoUnzip;

/// <summary>剪贴板文件操作（CF_HDROP，对应 _set_clipboard_files / _get_clipboard_files）。</summary>
public static class ClipboardFiles
{
    private const int CF_HDROP = 15;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    private const uint GMEM_MOVEABLE = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct DROPFILES
    {
        public uint pFiles;
        public int ptX;
        public int ptY;
        public int fNC;
        public int fWide;
    }

    public static bool SetClipboardFiles(IEnumerable<string> paths, bool cut = false)
    {
        var list = paths.Select(p => System.IO.Path.GetFullPath(p)).ToList();
        if (list.Count == 0) return false;
        try
        {
            var payload = string.Join("\0", list) + "\0";
            var raw = System.Text.Encoding.Unicode.GetBytes(payload);

            var df = new DROPFILES { pFiles = (uint)Marshal.SizeOf<DROPFILES>(), fWide = 1 };
            int size = Marshal.SizeOf<DROPFILES>() + raw.Length;
            var hg = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)size);
            if (hg == IntPtr.Zero) return false;
            var ptr = GlobalLock(hg);
            if (ptr == IntPtr.Zero) { GlobalFree(hg); return false; }
            try
            {
                Marshal.StructureToPtr(df, ptr, false);
                Marshal.Copy(raw, 0, IntPtr.Add(ptr, Marshal.SizeOf<DROPFILES>()), raw.Length);
            }
            finally { GlobalUnlock(hg); }

            if (!OpenClipboard(IntPtr.Zero)) { GlobalFree(hg); return false; }
            try
            {
                EmptyClipboard();
                if (SetClipboardData(CF_HDROP, hg) == IntPtr.Zero)
                {
                    GlobalFree(hg);
                    return false;
                }
                var effectFmt = RegisterClipboardFormat("Preferred DropEffect");
                if (effectFmt != 0)
                {
                    var dropEffect = cut ? 2 : 1;
                    var eh = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)4);
                    if (eh != IntPtr.Zero)
                    {
                        var ep = GlobalLock(eh);
                        if (ep != IntPtr.Zero)
                        {
                            Marshal.WriteInt32(ep, dropEffect);
                            GlobalUnlock(eh);
                            SetClipboardData(effectFmt, eh);
                        }
                    }
                }
                return true;
            }
            finally { CloseClipboard(); }
        }
        catch (Exception) { return false; }
    }

    public static List<string> GetClipboardFiles()
    {
        try
        {
            if (!IsClipboardFormatAvailable(CF_HDROP)) return new List<string>();
            if (!OpenClipboard(IntPtr.Zero)) return new List<string>();
            try
            {
                var hg = GetClipboardData(CF_HDROP);
                if (hg == IntPtr.Zero) return new List<string>();
                var ptr = GlobalLock(hg);
                if (ptr == IntPtr.Zero) return new List<string>();
                try
                {
                    var df = Marshal.PtrToStructure<DROPFILES>(ptr);
                    var total = (int)GlobalSize(hg);
                    var start = (int)df.pFiles;
                    var len = total - start;
                    var raw = new byte[len];
                    Marshal.Copy(IntPtr.Add(ptr, start), raw, 0, len);
                    var text = System.Text.Encoding.Unicode.GetString(raw);
                    var parts = text.Split('\0');
                    var result = new List<string>();
                    foreach (var part in parts)
                    {
                        if (part.Length > 0) result.Add(part);
                        else if (result.Count > 0) break;
                    }
                    return result;
                }
                finally { GlobalUnlock(hg); }
            }
            finally { CloseClipboard(); }
        }
        catch (Exception) { return new List<string>(); }
    }

    public static bool ClipboardIsCut()
    {
        try
        {
            var fmt = RegisterClipboardFormat("Preferred DropEffect");
            if (fmt == 0 || !IsClipboardFormatAvailable(fmt)) return false;
            if (!OpenClipboard(IntPtr.Zero)) return false;
            try
            {
                var hg = GetClipboardData(fmt);
                if (hg == IntPtr.Zero) return false;
                var ptr = GlobalLock(hg);
                if (ptr == IntPtr.Zero) return false;
                var effect = Marshal.ReadInt32(ptr);
                GlobalUnlock(hg);
                return effect == 2;
            }
            finally { CloseClipboard(); }
        }
        catch (Exception) { return false; }
    }

    public static void ClearSystemClipboard()
    {
        try
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                EmptyClipboard();
                CloseClipboard();
            }
        }
        catch (Exception) { }
    }
}
