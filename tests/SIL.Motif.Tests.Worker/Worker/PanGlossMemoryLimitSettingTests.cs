using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class PanGlossMemoryLimitSettingTests
{
    private const ulong GiB = 1024UL * 1024 * 1024;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void UnsetDefaultsToSeventyPercentOfPhysicalMemory(string? setting)
    {
        Assert.Equal((ulong)(16 * GiB * PanGlossMemoryLimit.DefaultFraction),
            PanGlossMemoryLimit.Resolve(setting, 16 * GiB));
    }

    [Fact]
    public void BatchSmallAndDiagnosticDefaultsLeaveHeadroomTogether()
    {
        Assert.True(PanGlossMemoryLimit.DefaultFraction + PanGlossMemoryLimit.SmallFraction +
            PanGlossMemoryLimit.DiagnosticFraction <= 0.90);
        Assert.Equal((ulong)(16 * GiB * PanGlossMemoryLimit.SmallFraction),
            PanGlossMemoryLimit.Resolve(null, 16 * GiB, PanGlossMemoryLimit.SmallFraction));
        Assert.Equal((ulong)(16 * GiB * PanGlossMemoryLimit.DiagnosticFraction),
            PanGlossMemoryLimit.Resolve(null, 16 * GiB, PanGlossMemoryLimit.DiagnosticFraction));
        Assert.Equal(6 * GiB, PanGlossMemoryLimit.Resolve("6GiB", 16 * GiB, PanGlossMemoryLimit.SmallFraction));
        using var env = MotifSettings.Push((MotifSettings.ParserMemoryLimit, null));
        var physical = PanGlossMemoryLimit.PhysicalMemoryBytes();
        Assert.Equal(PanGlossMemoryLimit.Resolve(null, physical, PanGlossMemoryLimit.SmallFraction),
            PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Small));
        Assert.Equal(PanGlossMemoryLimit.Resolve(null, physical, PanGlossMemoryLimit.DiagnosticFraction),
            PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Diagnostic));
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
    public void PhysicalMemoryIsReportedAndTheDefaultLeavesRoomBelowIt()
    {
        var physical = PanGlossMemoryLimit.PhysicalMemoryBytes();

        Assert.True(physical > 0);
        Assert.Equal((ulong)(physical * PanGlossMemoryLimit.DefaultFraction),
            PanGlossMemoryLimit.Resolve(null, physical));
    }

    [Fact]
    public void DefaultLimitIsUnaffectedAfterMemoryBudgetLowersGcHeapHardLimit()
    {
        // In its own process, so that this process's heap cannot decide whether the limit can be set.
        var result = MachineScope.UniqueScratch("motif-memory-limit-");
        var start = new ProcessStartInfo(BuildOutput.TestHelper);
        start.ArgumentList.Add("memory-limit");
        start.ArgumentList.Add(MemoryBudgetLedger.DefaultBudgetBytes.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(result);
        var run = ToolProcess.Run(start, new Dictionary<string, string?>
        {
            [MotifSettings.ParserMemoryLimit] = null,
            [MotifSettings.MemoryBudget] = null,
        });
        Assert.True(run.ExitCode == 0, run.Error);
        var figures = File.ReadAllText(result).Split(' ').Select(text => ulong.Parse(text, CultureInfo.InvariantCulture)).ToArray();
        File.Delete(result);
        var (before, after, ceiling, gcAvailable) = (figures[0], figures[1], figures[2], figures[3]);

        Assert.Equal(before, after);
        Assert.Equal(PanGlossMemoryLimit.Resolve(null, before), ceiling);
        if (before > (ulong)MemoryBudgetLedger.DefaultBudgetBytes)
        {
            // macOS does not lower the GC figure, so check the lowering only where it moved.
            if (gcAvailable < before)
                Assert.True(gcAvailable <= (ulong)MemoryBudgetLedger.DefaultBudgetBytes, "Expected MemoryBudget to lower GCHeapHardLimit.");
            Assert.True(ceiling > (ulong)MemoryBudgetLedger.DefaultBudgetBytes,
                "PanGloss default ceiling must not be shadowed by Motif's 1 GiB GC heap cap.");
        }
    }

    [Fact]
    public void ALimitIsDescribedInGibibytes()
    {
        Assert.Equal("12 GiB", PanGlossMemoryLimit.Format(12 * GiB));
        Assert.Equal("1.5 GiB", PanGlossMemoryLimit.Format(GiB + GiB / 2));
    }
}
