using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>Tests that run under a small hard limit run alone, so no other test in the process meets it.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BudgetedWorkCollection
{
    public const string Name = "memory-budget-scale";
}

/// <summary>
/// Holds the process to what it uses now plus <c>headroom</c> for as long as it lives, the same limit <c>MOTIF_MEMORY_BUDGET</c> sets;
/// work that reads a whole set instead of a page goes over it and throws OutOfMemoryException.
/// </summary>
public sealed class BudgetedWork : IDisposable
{
    private static volatile bool _enforced = true;

    /// <summary>
    /// False while a hard limit is set that the runtime did not apply (macOS: <c>GC.RefreshMemoryLimit</c> leaves the available figure alone),
    /// so the GC is not forced to collect and a sampled heap includes garbage nobody has collected yet.
    /// </summary>
    public static bool RuntimeEnforcesLimit => _enforced;

    public BudgetedWork(long headroomBytes)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var limit = Math.Max(GC.GetTotalMemory(true), GC.GetGCMemoryInfo().TotalCommittedBytes) + headroomBytes;
        MemoryBudget.SetHardLimitForTest(limit);
        _enforced = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes <= limit;
    }

    public void Dispose()
    {
        GC.Collect();
        // Not the limit found on entry, which may be below what the process holds by now.
        MemoryBudget.SetHardLimitForTest(MemoryBudget.HostAvailableMemoryBytes!.Value);
        _enforced = true;
    }
}
