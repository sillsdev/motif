using System.Runtime.Versioning;
using SIL.Motif.Commands;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Covers the trace of a kicked runner that dies before it can log anything itself.</summary>
public sealed class RunnerStartLogLaunchTests
{
    [UnsupportedOSPlatform("windows")]
    [RequiresUnixFact]
    public void AChildThatDiesBeforeItsOwnLoggingStillLeavesItsStderrInItsStartLog()
    {
        using var temp = TestTempDirectory.Create("runner-launch-");
        var root = Launch(temp, "dying", "could not load assembly SIL.Motif.Missing");

        Wait.Until(() => RunnerStartLog.DescribeLatestLaunch(root)?.Contains("SIL.Motif.Missing") ?? false,
            "The dying child's stderr did not reach its start log");
        Assert.StartsWith(Path.Combine(root, "runner-logs"), RunnerStartLog.DescribeLatestLaunch(root)!, StringComparison.Ordinal);
    }

    [UnsupportedOSPlatform("windows")]
    [RequiresUnixFact]
    public void TwoLaunchersWithDifferentRootsEachDescribeTheirOwnStartLog()
    {
        using var temp = TestTempDirectory.Create("runner-launch-");
        var first = Launch(temp, "first", "first runner died");
        var second = Launch(temp, "second", "second runner died");

        Wait.Until(() => (RunnerStartLog.DescribeLatestLaunch(first)?.Contains("first runner died") ?? false) &&
            (RunnerStartLog.DescribeLatestLaunch(second)?.Contains("second runner died") ?? false),
            "The children's stderr did not reach their start logs");

        var one = RunnerStartLog.DescribeLatestLaunch(first)!;
        var two = RunnerStartLog.DescribeLatestLaunch(second)!;
        Assert.DoesNotContain("second runner died", one);
        Assert.DoesNotContain("first runner died", two);
    }

    [UnsupportedOSPlatform("windows")]
    private static string Launch(TestTempDirectory temp, string name, string message)
    {
        var script = Path.Combine(temp.FullName, name + "-runner");
        File.WriteAllText(script, $"#!/bin/sh\necho '{message}' >&2\nexit 7\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var root = Path.Combine(temp.FullName, name + "-root");
        new ProcessRunnerLauncher(new JobRunnerLaunchOptions(root, null) { WorkerExecutable = script })
            .Start(Path.Combine(temp.FullName, name + ".fwdata"));
        return root;
    }
}
