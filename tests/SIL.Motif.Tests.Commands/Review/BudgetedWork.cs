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
    private readonly long _before;

    public BudgetedWork(long headroomBytes)
    {
        _before = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        MemoryBudget.SetHardLimitForTest(Math.Max(GC.GetTotalMemory(true), GC.GetGCMemoryInfo().TotalCommittedBytes) + headroomBytes);
    }

    public void Dispose()
    {
        GC.Collect();
        MemoryBudget.SetHardLimitForTest(_before);
    }
}
