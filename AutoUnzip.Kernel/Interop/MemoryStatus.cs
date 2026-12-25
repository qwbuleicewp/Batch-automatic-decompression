using System.Runtime.InteropServices;

namespace AutoUnzip.Kernel;

/// <summary>
/// [新想法 2 / 内存加速] Windows 物理内存查询：GlobalMemoryStatusEx 的 ullAvailPhys。
/// 放在 Kernel 内供 Processor 使用（不依赖 WPF 主程序）。查询失败返回 null，绝不猜测。
/// </summary>
public static class MemoryStatus
{
    /// <summary>测试注入：覆盖空余物理内存字节数；null 表示走真实 Win32 API。</summary>
    public static Func<long?>? AvailablePhysicalMemoryOverride { get; set; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    /// <summary>返回当前空余物理内存（字节）；不可查询返回 null。</summary>
    public static long? AvailablePhysicalMemoryBytes()
    {
        if (AvailablePhysicalMemoryOverride != null)
        {
            try { return AvailablePhysicalMemoryOverride(); }
            catch (Exception) { return null; }
        }
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref status)) return null;
            if (status.ullAvailPhys == 0 || status.ullAvailPhys > long.MaxValue) return null;
            return (long)status.ullAvailPhys;
        }
        catch (Exception) { return null; }
    }
}
