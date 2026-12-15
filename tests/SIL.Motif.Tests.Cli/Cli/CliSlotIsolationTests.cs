using System.Diagnostics;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class CliSlotIsolationTests
{
    private static string? ProcessNamespace => Environment.GetEnvironmentVariable(MotifSettings.TestPanGlossSlotNamespace);

    [Fact]
    public void EachCliRunGetsItsOwnSlotNamespaceSoNoOtherTestMakesItWait()
    {
        var first = CliProcess.CreateStartInfo("root", null, false);
        var second = CliProcess.CreateStartInfo("root", null, false);
        var raw = new ProcessStartInfo(BuildOutput.Cli);
        CliProcess.IsolateSlots(raw);

        var names = new[] { first, second, raw }.Select(s => s.Environment[MotifSettings.TestPanGlossSlotNamespace]).ToArray();

        Assert.Equal(3, names.Distinct().Count());
        Assert.All(names, name => Assert.StartsWith(ProcessNamespace + "-", name, StringComparison.Ordinal));
    }

    [Fact]
    public void ANamespaceTheTestChoseIsKept()
    {
        var start = new ProcessStartInfo(BuildOutput.Cli);
        start.Environment[MotifSettings.TestPanGlossSlotNamespace] = "chosen";

        CliProcess.IsolateSlots(start);

        Assert.Equal("chosen", start.Environment[MotifSettings.TestPanGlossSlotNamespace]);
    }
}
