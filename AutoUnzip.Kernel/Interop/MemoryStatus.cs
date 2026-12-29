using System.Runtime.InteropServices;
namespace AutoUnzip.Kernel;
public static class MemoryStatus
{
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
