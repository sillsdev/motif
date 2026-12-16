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
        var script = Path.Combine(temp.FullName, "dying-runner");
        File.WriteAllText(script, "#!/bin/sh\necho 'could not load assembly SIL.Motif.Missing' >&2\nexit 7\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var root = Path.Combine(temp.FullName, "root");
        var launcher = new ProcessRunnerLauncher(new JobRunnerLaunchOptions(root, null) { WorkerExecutable = script });

        launcher.Start(Path.Combine(temp.FullName, "project.fwdata"));

        var log = ProcessRunnerLauncher.LastStartLog!;
        Assert.StartsWith(Path.Combine(root, "runner-logs"), log, StringComparison.Ordinal);
        Wait.Until(() => File.Exists(log) && File.ReadAllText(log).Contains("SIL.Motif.Missing"),
            "The dying child's stderr did not reach its start log", detail: () => RunnerStartLog.Describe(log));
        Assert.Contains("could not load assembly SIL.Motif.Missing", QueueBlocker.For([], "job-none", null).Describe());
    }
}
