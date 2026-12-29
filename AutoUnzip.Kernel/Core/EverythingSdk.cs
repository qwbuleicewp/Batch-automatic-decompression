using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
namespace AutoUnzip.Kernel;
public static class EverythingSdk
{
    private const string DllName = "Everything64.dll";
    private static readonly object _gate = new();
    private static string? _loadedPath;
    private static IntPtr _lib = IntPtr.Zero;
    private static bool _initTried;
    private static bool _available;
    private const int EVERYTHING_OK = 0;
    private const uint REQUEST_FULL_PATH_AND_FILE_NAME = 0x00000004;
    private const uint REQUEST_SIZE = 0x00000010;
    private const uint SORT_NAME_ASCENDING = 1;
    static EverythingSdk()
    {
        try { NativeLibrary.SetDllImportResolver(typeof(EverythingSdk).Assembly, Resolve); }
        catch (Exception) { /* 已注册过则忽略 */ }
    }
    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
        lock (_gate)
            return _lib;
    }
    public static bool IsAvailable()
    {
        lock (_gate)
        {
            if (_initTried) return _available;
            _initTried = true;
            try
            {
                var dir = AppPaths.PickDataDir();
                var target = Path.Combine(dir, DllName);
                byte[] bytes;
                using (var s = typeof(EverythingSdk).Assembly.GetManifestResourceStream("AutoUnzip.Kernel.Everything64.dll"))
                {
                    if (s == null) { _available = false; return false; }
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    bytes = ms.ToArray();
                }
                if (!File.Exists(target) || new FileInfo(target).Length != bytes.Length)
                    File.WriteAllBytes(target, bytes);
                _lib = NativeLibrary.Load(target);
                _loadedPath = target;
                SetRequestFlags(REQUEST_FULL_PATH_AND_FILE_NAME | REQUEST_SIZE);
                SetSort(SORT_NAME_ASCENDING);
                _available = IsDbLoaded() && GetMajorVersion() >= 1;
            }
            catch (Exception)
            {
                _available = false;
                try { if (_lib != IntPtr.Zero) NativeLibrary.Free(_lib); } catch (Exception) { }
                _lib = IntPtr.Zero;
            }
            return _available;
        }
    }
    public static string LoadedPath => _loadedPath ?? "";
    public static List<string> QueryByName(string fileName, int maxResults = 200)
    {
        var result = new List<string>();
        if (!IsAvailable() || string.IsNullOrWhiteSpace(fileName)) return result;
        lock (_gate)
        {
            try
            {
                Reset();
                SetMatchWholeWord(true);
                SetMatchPath(false);
                SetMax((uint)Math.Max(1, maxResults));
                SetSearch("file:" + fileName); // 只要文件，排除同名文件夹
                if (!Query(true)) return result;
                uint n = GetNumResults();
                var buf = new StringBuilder(1024);
                for (uint i = 0; i < n && result.Count < maxResults; i++)
                {
                    buf.Clear();
                    GetResultFullPathName(i, buf, (uint)buf.Capacity);
                    var p = buf.ToString();
                    if (p.Length > 0 && IsFileResult(i)) result.Add(p);
                }
            }
            catch (Exception) { }
        }
        return result;
    }
    public static EverythingBridge.EverythingIndex? BuildIndex(int maxResults = 3_000_000)
    {
        if (!IsAvailable()) return null;
        var index = new EverythingBridge.EverythingIndex();
        lock (_gate)
        {
            try
            {
                Reset();
                SetMatchWholeWord(false);
                SetMatchPath(false);
                SetMax((uint)Math.Max(1, maxResults));
                SetSearch("file:*"); // 只索引文件，排除文件夹（存在性校准只关心文件）
                if (!Query(true)) return index.Count > 0 ? index : null;
                uint n = GetNumResults();
                var buf = new StringBuilder(1024);
                for (uint i = 0; i < n && i < maxResults; i++)
                {
                    buf.Clear();
                    GetResultFullPathName(i, buf, (uint)buf.Capacity);
                    var p = buf.ToString();
                    if (p.Length > 0 && IsFileResult(i)) index.Add(p);
                }
            }
            catch (Exception) { }
        }
        return index.Count > 0 ? index : null;
    }
    [DllImport(DllName, CharSet = CharSet.Unicode)]
    private static extern void Everything_SetSearchW(string searchString);
    [DllImport(DllName)]
    private static extern void Everything_Reset();
    [DllImport(DllName)]
    private static extern void Everything_SetMatchWholeWord(bool enable);
    [DllImport(DllName)]
    private static extern void Everything_SetMatchPath(bool enable);
    [DllImport(DllName)]
    private static extern void Everything_SetMax(uint max);
    [DllImport(DllName)]
    private static extern void Everything_SetRequestFlags(uint flags);
    [DllImport(DllName)]
    private static extern void Everything_SetSort(uint sort);
    [DllImport(DllName)]
    private static extern bool Everything_QueryW(bool wait);
    [DllImport(DllName)]
    private static extern uint Everything_GetNumResults();
    [DllImport(DllName)]
    private static extern bool Everything_IsFileResult(uint index);
    [DllImport(DllName, CharSet = CharSet.Unicode)]
    private static extern uint Everything_GetResultFullPathNameW(uint index, StringBuilder buf, uint bufSize);
    [DllImport(DllName)]
    private static extern bool Everything_IsDBLoaded();
    [DllImport(DllName)]
    private static extern uint Everything_GetMajorVersion();
    [DllImport(DllName)]
    private static extern uint Everything_GetLastError();
    private static void SetSearch(string s) => Everything_SetSearchW(s);
    private static void Reset() => Everything_Reset();
    private static void SetMatchWholeWord(bool b) => Everything_SetMatchWholeWord(b);
    private static void SetMatchPath(bool b) => Everything_SetMatchPath(b);
    private static void SetMax(uint n) => Everything_SetMax(n);
    private static void SetRequestFlags(uint f) => Everything_SetRequestFlags(f);
    private static void SetSort(uint s) => Everything_SetSort(s);
    private static bool Query(bool wait) => Everything_QueryW(wait);
    private static uint GetNumResults() => Everything_GetNumResults();
    private static bool IsFileResult(uint i) => Everything_IsFileResult(i);
    private static uint GetResultFullPathName(uint i, StringBuilder b, uint n) => Everything_GetResultFullPathNameW(i, b, n);
    private static bool IsDbLoaded() => Everything_IsDBLoaded();
    private static uint GetMajorVersion() => Everything_GetMajorVersion();
}
