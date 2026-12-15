using System.Diagnostics;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class CliSlotIsolationTests
{
    private static string? ProcessNamespace => Environment.GetEnvironmentVariable(MotifSettings.MachineScope);

    [Fact]
    public void EachCliRunGetsItsOwnSlotNamespaceSoNoOtherTestMakesItWait()
    {
        var first = CliProcess.CreateStartInfo("root-a", null, false);
        var second = CliProcess.CreateStartInfo("root-b", null, false);
        var raw = new ProcessStartInfo(BuildOutput.Cli);
        CliProcess.IsolateSlots(raw);

        var names = new[] { first, second, raw }.Select(s => s.Environment[MotifSettings.MachineScope]).ToArray();

        Assert.Equal(3, names.Distinct().Count());
        Assert.All(names, name => Assert.StartsWith(ProcessNamespace + "-", name, StringComparison.Ordinal));
    }

    [Fact]
    public void RunsOnOneRootShareAScopeSoACliAndItsLaterRunsMeetOnEveryLock()
    {
        var first = CliProcess.CreateStartInfo("root-same", null, false);
        var second = CliProcess.CreateStartInfo("root-same", null, false);

        Assert.Equal(first.Environment[MotifSettings.MachineScope], second.Environment[MotifSettings.MachineScope]);
    }

    [Fact]
    public void ANamespaceTheTestChoseIsKept()
    {
        var start = new ProcessStartInfo(BuildOutput.Cli);
        start.Environment[MotifSettings.MachineScope] = "chosen";

        CliProcess.IsolateSlots(start);

        Assert.Equal("chosen", start.Environment[MotifSettings.MachineScope]);
    }
}
