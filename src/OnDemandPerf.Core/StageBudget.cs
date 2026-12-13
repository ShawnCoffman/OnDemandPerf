namespace OnDemandPerf.Core;

/// <summary>
/// A stage stops at its own safety budget or at the time left in the run, whichever comes first. A run that is going long
/// then ends the stage as TimedOut with its completed measurements, instead of the run deadline cutting it off mid-stage.
/// </summary>
public static class StageBudget
{
    /// <summary>Reserve time for the remaining stages of a full run, even after a slow baseline.</summary>
    public static TimeSpan Allocate(string stage, bool fullRun, TimeSpan remaining)
    {
        var (cap, reserve) = stage switch
        {
            "CPU" => (CpuBenchmark.BudgetSeconds, 28), // RAM 16 s and disk 12 s
            "RAM" => (MemoryBenchmark.BudgetSeconds, 12),
            "Disk" => (DiskBenchmark.BudgetSeconds, 0),
            _ => throw new ArgumentException("Unknown stage", nameof(stage))
        };
        return Limit(cap, remaining - TimeSpan.FromSeconds(fullRun ? reserve : 0));
    }

    /// <param name="budgetSeconds">The stage's own safety budget.</param>
    /// <param name="available">Time left for this stage in the run; null when the caller imposes no run deadline.</param>
    public static TimeSpan Limit(int budgetSeconds, TimeSpan? available)
    {
        var limit = TimeSpan.FromSeconds(budgetSeconds);
        if (available is not { } left || left >= limit) return limit;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }
}
