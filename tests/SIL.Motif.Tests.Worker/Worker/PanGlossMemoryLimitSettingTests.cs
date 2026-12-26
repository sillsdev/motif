using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>Serializes tests that mutate process-wide <c>GCHeapHardLimit</c> so concurrent callers cannot overwrite or observe each other's cap.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GcHeapHardLimitCollection
{
    public const string Name = "GC heap hard limit (serialized: its tests mutate process-wide GCHeapHardLimit)";

    /// <summary>Restores <c>GCHeapHardLimit</c> and refreshes the runtime limit, uncapping to host RAM if the prior cap was unset or below live heap.</summary>
    public static void Restore(object? previousLimit)
    {
        GC.Collect();
        AppContext.SetData("GCHeapHardLimit", previousLimit ?? 0UL);
        try
        {
            GC.RefreshMemoryLimit();
        }
        catch (InvalidOperationException) when (previousLimit is not null)
        {
            // Uncap if the prior limit is below live heap, rather than masking a failure.
            AppContext.SetData("GCHeapHardLimit", 0UL);
            GC.RefreshMemoryLimit();
        }
    }
}

[Collection(GcHeapHardLimitCollection.Name)]
public sealed class PanGlossMemoryLimitSettingTests
{
    private const ulong GiB = 1024UL * 1024 * 1024;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void UnsetDefaultsToThreeQuartersOfPhysicalMemory(string? setting)
    {
        Assert.Equal(12 * GiB, PanGlossMemoryLimit.Resolve(setting, 16 * GiB));
    }

    [Fact]
    public void BatchAndSmallDefaultsLeaveHeadroomTogether()
    {
        Assert.True(PanGlossMemoryLimit.DefaultFraction + PanGlossMemoryLimit.SmallFraction <= 0.90);
        Assert.Equal((ulong)(16 * GiB * PanGlossMemoryLimit.SmallFraction),
            PanGlossMemoryLimit.Resolve(null, 16 * GiB, PanGlossMemoryLimit.SmallFraction));
        Assert.Equal(6 * GiB, PanGlossMemoryLimit.Resolve("6GiB", 16 * GiB, PanGlossMemoryLimit.SmallFraction));
        using var env = MotifSettings.Push((MotifSettings.ParserMemoryLimit, null));
        var physical = PanGlossMemoryLimit.PhysicalMemoryBytes();
        Assert.Equal(PanGlossMemoryLimit.Resolve(null, physical, PanGlossMemoryLimit.SmallFraction),
            PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Small));
        Assert.Equal(PanGlossMemoryLimit.Resolve(null, physical, PanGlossMemoryLimit.DefaultFraction),
            PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Batch));
    }

    [Fact]
    public void AByteCountIsTakenAsGiven()
    {
        Assert.Equal(12884901888UL, PanGlossMemoryLimit.Resolve("12884901888", 16 * GiB));
    }

    [Theory]
    [InlineData("12GiB", 12UL * GiB)]
    [InlineData("12gib", 12UL * GiB)]
    [InlineData("512MiB", 512UL * 1024 * 1024)]
    [InlineData("64KiB", 64UL * 1024)]
    [InlineData("1TiB", 1024UL * GiB)]
    [InlineData(" 3GiB ", 3UL * GiB)]
    public void ABinarySuffixScalesTheCount(string setting, ulong expected)
    {
        Assert.Equal(expected, PanGlossMemoryLimit.Resolve(setting, 16 * GiB));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("NONE")]
    [InlineData(" None ")]
    public void NoneMeansNoCeilingAtAll(string setting)
    {
        Assert.Null(PanGlossMemoryLimit.Resolve(setting, 16 * GiB));
    }

    [Theory]
    [InlineData("lots")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("12GB")]
    [InlineData("1.5GiB")]
    [InlineData("GiB")]
    [InlineData("99999999999999TiB")]
    [InlineData("18446744073709551616")]
    public void AnInvalidValueIsRefusedNamingTheVariableTheValueAndTheAcceptedForms(string setting)
    {
        var refusal = Assert.Throws<PanGlossMemoryLimitSettingException>(() =>
            PanGlossMemoryLimit.Resolve(setting, 16 * GiB));

        Assert.Contains("MOTIF_PARSER_MEMORY_LIMIT", refusal.Message, StringComparison.Ordinal);
        Assert.Contains($"'{setting}'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("none", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("GiB", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PhysicalMemoryIsReportedAndTheDefaultIsAQuarterBelowIt()
    {
        var physical = PanGlossMemoryLimit.PhysicalMemoryBytes();

        Assert.True(physical > 0);
        Assert.Equal(physical / 4 * 3, PanGlossMemoryLimit.Resolve(null, physical));
    }

    [Fact]
    public void DefaultLimitIsUnaffectedAfterMemoryBudgetLowersGcHeapHardLimit()
    {
        using var env = MotifSettings.Push(
            (MotifSettings.ParserMemoryLimit, null),
            (MotifSettings.MemoryBudget, null));
        var previousLimit = AppContext.GetData("GCHeapHardLimit");
        var beforeStart = (ulong)Math.Max(1, MemoryBudget.HostAvailableMemoryBytes ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        try
        {
            MemoryBudget.SetHardLimitForTest(MemoryBudgetLedger.DefaultBudgetBytes);
            Assert.Equal(beforeStart, PanGlossMemoryLimit.PhysicalMemoryBytes());
            Assert.Equal(
                PanGlossMemoryLimit.Resolve(null, beforeStart),
                PanGlossMemoryLimit.FromEnvironment());
            if (beforeStart > (ulong)MemoryBudgetLedger.DefaultBudgetBytes)
            {
                // macOS does not lower the GC figure, so check the lowering only where it moved.
                if (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes < (long)beforeStart)
                    Assert.True(
                        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes <= MemoryBudgetLedger.DefaultBudgetBytes,
                        "Expected MemoryBudget to lower GCHeapHardLimit.");
                Assert.True(
                    PanGlossMemoryLimit.FromEnvironment() > (ulong)MemoryBudgetLedger.DefaultBudgetBytes,
                    "PanGloss default ceiling must not be shadowed by Motif's 1 GiB GC heap cap.");
            }
        }
        finally
        {
            GcHeapHardLimitCollection.Restore(previousLimit);
        }
    }

    [Fact]
    public void ALimitIsDescribedInGibibytes()
    {
        Assert.Equal("12 GiB", PanGlossMemoryLimit.Format(12 * GiB));
        Assert.Equal("1.5 GiB", PanGlossMemoryLimit.Format(GiB + GiB / 2));
    }
}
