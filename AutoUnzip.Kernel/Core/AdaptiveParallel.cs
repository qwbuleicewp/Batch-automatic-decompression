namespace AutoUnzip.Kernel;

/// <summary>
/// [v4.0.0 自适应快速碰撞密码] 实时并发度计算结果，供日志与 Processor 调度使用。
/// </summary>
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

/// <summary>
/// [v4.0.0 自适应快速碰撞密码] 纯计算的实时并发度评估：
/// 综合设置上限、CPU 核数、实时空余物理内存、内存加速解压后大小及在跑任务数。
/// 不产生任何副作用，不读写文件或状态（<see cref="Resolve"/> 仅读取实时内存快照）。
/// </summary>
public static class AdaptiveParallel
{
    public const int MaxDegree = 4;
    /// <summary>[v4.1.2] 内置解码「只校验密码不落盘」阶段的并发上限（轻量 CPU 任务，不再受外部试解上限 4 约束）。</summary>
    public const int VerifyMaxDegree = 8;
    public const double AvailableMemoryRatio = 0.80;
    public const double ReservedMemoryMB = 512.0;
    public const double PerTrialMB = 120.0;
    public const double LowMemoryGuardMB = 1024.0;

    /// <summary>按给定参数纯计算自适应并发度（无副作用）。</summary>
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

        // 未知/非法内存按保守处理（memCap=1），非有限数同样归一
        double avail = double.IsNaN(availMB) ? 0.0 : Math.Max(0.0, availMB);
        double budget = avail * AvailableMemoryRatio - ReservedMemoryMB;

        int trialCap = 1;
        if (budget > 0)
        {
            // 先以 double 夹取再转 int，避免极端值溢出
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

        // 低内存硬保护：强制并发 1，避免系统分页抖动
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

    /// <summary>读取 <see cref="MemoryStatus"/> 实时空余物理内存并评估并发度；查不到时按 0 保守处理。</summary>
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
