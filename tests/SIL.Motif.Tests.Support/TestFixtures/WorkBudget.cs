using System.Collections;
using Xunit;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Proves work by count, not by clock: allocated bytes, growth between two sizes, and elements read.</summary>
public static class WorkBudget
{
    /// <summary>Allocation every call may make before its first item, for first-use costs.</summary>
    public const long FixedBytes = 1_000_000;

    /// <summary>Runs the work and returns its result with the bytes this thread allocated; other threads are not counted, so the figure is a floor.</summary>
    public static (T Result, long AllocatedBytes) Measure<T>(Func<T> work)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = work();
        return (result, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>Runs the work and returns the bytes this thread allocated.</summary>
    public static long Measure(Action work) => Measure(() => { work(); return 0; }).AllocatedBytes;

    /// <summary>Fails when the work allocated more than the per-item bound, beyond the fixed slack.</summary>
    public static void AssertLinear(long allocatedBytes, long items, long maxBytesPerItem, string what)
    {
        allocatedBytes = Math.Max(0, allocatedBytes - FixedBytes);
        Assert.True(items > 0, "a work budget needs a non-empty input");
        var perItem = allocatedBytes / items;
        Assert.True(perItem <= maxBytesPerItem,
            $"{what} allocated {allocatedBytes:N0} bytes for {items:N0} items, {perItem:N0} per item; the linear budget is {maxBytesPerItem:N0}.");
    }

    /// <summary>Fails when bytes grow more than the slack times faster than the input between two sizes; a quadratic grows by the square.</summary>
    public static void AssertGrowth(long smallBytes, long smallItems, long largeBytes, long largeItems, string what, double slack = 1.5)
    {
        Assert.True(largeItems > smallItems && smallItems > 0, "growth needs two sizes");
        var growth = (double)largeBytes / Math.Max(1, smallBytes);
        var allowed = slack * largeItems / smallItems;
        Assert.True(growth <= allowed,
            $"{what} allocated {smallBytes:N0} bytes for {smallItems:N0} items and {largeBytes:N0} for {largeItems:N0}: {growth:0.0}x for {(double)largeItems / smallItems:0.0}x the input; linear allows {allowed:0.0}x.");
    }

    /// <summary>Fails when the elements read for each item grow by more than the slack between two sizes.</summary>
    /// <remarks><paramref name="lookAt"/> names the file or method a failure should send the reader to.</remarks>
    public static void AssertReadGrowth(ReadCounter small, long smallItems, ReadCounter large, long largeItems, string what,
        double slack = 1.5, string? lookAt = null)
    {
        Assert.True(largeItems > smallItems && smallItems > 0, "growth needs two sizes");
        Assert.True(small.Count > 0 && large.Count > 0, $"{what} read nothing from the counted input, so the count proves nothing.");
        var allowed = slack * small.Count * largeItems / smallItems;
        Assert.True(large.Count <= allowed,
            $"{what}: read {small.Count:N0} elements at {smallItems:N0} items and {large.Count:N0} at {largeItems:N0}; allowed {allowed:N0} at {largeItems:N0}." +
            (lookAt is null ? "" : $" Look at {lookAt}."));
    }

    /// <summary>Fails when the elements read from a counted input exceed the passes the code is allowed.</summary>
    public static void AssertReads(ReadCounter reads, long items, double maxPasses, string what)
    {
        Assert.True(reads.Count > 0, $"{what} read nothing from the counted input, so the count proves nothing.");
        Assert.True(reads.Count <= items * maxPasses,
            $"{what} read {reads.Count:N0} elements of {items:N0}; the budget is {maxPasses:0.#} pass(es).");
    }
}

/// <summary>The number of elements code has read from the counted inputs that share it.</summary>
public sealed class ReadCounter
{
    /// <summary>Elements read so far.</summary>
    public long Count { get; internal set; }
}

/// <summary>A list that counts every element handed out, so a test can bound rows read.</summary>
public sealed class CountedList<T>(IReadOnlyList<T> inner, ReadCounter reads) : IReadOnlyList<T>
{
    /// <inheritdoc />
    public int Count => inner.Count;

    /// <inheritdoc />
    public T this[int index]
    {
        get { reads.Count++; return inner[index]; }
    }

    /// <inheritdoc />
    public IEnumerator<T> GetEnumerator()
    {
        foreach (var item in inner) { reads.Count++; yield return item; }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
