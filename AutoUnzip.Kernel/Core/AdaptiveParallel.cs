namespace AutoUnzip.Kernel;
public sealed record AdaptiveParallelPlan(
    int Degree,
    int Configured,
    int CpuCap,
    int MemCap,
    int ActiveTasks,
    double AvailMB,
    double MemBudgetMB,
    double UncompressedSizeMB,
    bool MemAccelEnabled,
    string LimitReason);
public static class AdaptiveParallel
{
    public const int MaxDegree = 4;
    public const int VerifyMaxDegree = 8;
    public const double AvailableMemoryRatio = 0.80;
    public const double ReservedMemoryMB = 512.0;
    public const double PerTrialMB = 120.0;
    public const double LowMemoryGuardMB = 1024.0;
    public static AdaptiveParallelPlan Evaluate(
        int configured,
        int processorCount,
        int activeTasks,
        double availMB,
        bool memAccelEnabled,
        double uncompressedSizeMB)
    {
        int cfg = Math.Clamp(configured, 1, MaxDegree);
        int cpuCap = Math.Clamp(processorCount / 2, 1, MaxDegree);
        int active = Math.Max(1, activeTasks);
        double avail = double.IsNaN(availMB) ? 0.0 : Math.Max(0.0, availMB);
        double budget = avail * AvailableMemoryRatio - ReservedMemoryMB;
        int trialCap = 1;
        if (budget > 0)
        {
            trialCap = (int)Math.Clamp(Math.Floor(budget / PerTrialMB), 1.0, MaxDegree);
        }
        int memCap = trialCap;
        double sizeMB = double.IsNaN(uncompressedSizeMB) || uncompressedSizeMB < 0 ? 0.0 : uncompressedSizeMB;
        bool sizeLimited = false;
        if (memAccelEnabled && sizeMB > 0 && budget > 0)
        {
            int sizeCap = (int)Math.Clamp(
                Math.Floor(budget / Math.Max(sizeMB, PerTrialMB)), 1.0, MaxDegree);
            if (sizeCap < memCap) sizeLimited = true;
            memCap = Math.Min(memCap, Math.Max(1, sizeCap));
        }
        if (avail < LowMemoryGuardMB)
            memCap = 1;
        int baseCap = Math.Min(cfg, Math.Min(cpuCap, memCap));
        int degree = Math.Max(1, baseCap - (active - 1));
        string reason = BuildReason(cfg, cpuCap, memCap, baseCap, degree, active,
            avail, memAccelEnabled && sizeMB > 0 && sizeLimited);
        return new AdaptiveParallelPlan(
            degree, cfg, cpuCap, memCap, active, avail, budget,
            sizeMB, memAccelEnabled, reason);
    }
    public static AdaptiveParallelPlan Resolve(
        int configured,
        int activeTasks,
        bool memAccelEnabled,
        double uncompressedSizeMB,
        int? processorCountOverride = null)
    {
        long? bytes = MemoryStatus.AvailablePhysicalMemoryBytes();
        double availMB = bytes.HasValue && bytes.Value > 0
            ? bytes.Value / (1024.0 * 1024.0)
            : 0.0;
        int cpu = processorCountOverride ?? Environment.ProcessorCount;
        return Evaluate(configured, cpu, activeTasks, availMB, memAccelEnabled, uncompressedSizeMB);
    }
    private static string BuildReason(
        int cfg, int cpuCap, int memCap, int baseCap, int degree, int active,
        double avail, bool sizeLimited)
    {
        if (avail < LowMemoryGuardMB)
            return "低内存硬保护(<1GB)→并发1";
        var parts = new List<string>(3);
        if (memCap == baseCap && memCap < MaxDegree)
            parts.Add(sizeLimited ? "内存预算/解压后大小限流" : "内存预算限流");
        if (cpuCap == baseCap && cpuCap < MaxDegree)
            parts.Add("CPU 上限");
        if (cfg == baseCap && cfg < MaxDegree)
            parts.Add("设置上限");
        string reason = parts.Count == 0 ? "无限制(上限4)" : string.Join(" + ", parts);
        if (active > 1 && degree < baseCap)
            reason += "；在跑任务缩减";
        return reason;
    }
}
