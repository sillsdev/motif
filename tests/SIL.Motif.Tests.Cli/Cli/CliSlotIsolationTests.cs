using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class CliSlotIsolationTests
{
    private static IReadOnlyList<string> SlotsOf(string scope, string root)
    {
        using var environment = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.MachineScope] = scope, [MotifSettings.WorkerRoot] = root,
        });
        return MachinePanGlossQueue.GetDefaultSlotNames(MachineScope.SlotScope);
    }

    [Fact]
    public void CliRunsOnDifferentWorkerRootsShareNoSlotSoNoOtherTestMakesThemWait()
    {
        var first = CliProcess.CreateStartInfo("root-a", null, false);
        var second = CliProcess.CreateStartInfo("root-b", null, false);

        Assert.NotEqual(
            SlotsOf(Environment.GetEnvironmentVariable(MotifSettings.MachineScope)!, first.Environment[MotifSettings.WorkerRoot]!),
            SlotsOf(Environment.GetEnvironmentVariable(MotifSettings.MachineScope)!, second.Environment[MotifSettings.WorkerRoot]!));
    }

    [Fact]
    public void ACliKeepsTheTestProcessScopeSoItsWorkerInheritsTheSameSlotsAndLocks()
    {
        var cli = CliProcess.CreateStartInfo("root-same", null, false);

        Assert.Equal(Environment.GetEnvironmentVariable(MotifSettings.MachineScope),
            cli.Environment.TryGetValue(MotifSettings.MachineScope, out var scope) ? scope : null);
    }
}
