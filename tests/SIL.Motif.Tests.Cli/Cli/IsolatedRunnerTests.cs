using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class IsolatedRunnerTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-launched-runners-");

    [Fact]
    public void ALiveLaunchedRunnerThatOwnsNothingYetStillFailsTheWaitByName()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "runner-logs")).FullName;
        File.WriteAllText(Path.Combine(folder, "runner-spare.log"),
            "2000-01-01T00:00:00.000Z start pid " + Environment.ProcessId + " root " + _root + "\n");

        var failure = Record.Exception(() =>
            IsolatedRunner.WaitUntilEveryLaunchExited(_root, TimeSpan.FromMilliseconds(100)));

        Assert.NotNull(failure);
        Assert.Contains("pid " + Environment.ProcessId + ", start log ", failure.Message);
    }

    [Fact]
    public void ALaunchWithNoStartLogYetFailsTheWait()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "runner-logs")).FullName;
        var unwritten = Path.Combine(folder, "runner-unwritten.log");
        File.WriteAllText(Path.Combine(folder, "latest"), unwritten);

        var failure = Record.Exception(() =>
            IsolatedRunner.WaitUntilEveryLaunchExited(_root, TimeSpan.FromMilliseconds(100)));

        Assert.NotNull(failure);
        Assert.Contains("not started yet, start log " + unwritten, failure.Message);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
