using SIL.Motif.Host.Platform;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Processes;
using SIL.Motif.Host.Timing;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using System.Diagnostics;
using System.Runtime.Versioning;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>The environment policies, the tool run and the detached start of the child-process module.</summary>
public sealed class ToolAndDetachedProcessTests
{
    private static ProcessSpec Echo(string variables) =>
        new("/bin/sh", ["-c", $"printf '%s' \"{variables}\""]) { Deadline = TimeSpan.FromSeconds(30) };

    [RequiresUnixFact]
    public void AnAllowlistedChildDoesNotSeeAVariableThisProcessHasButGetsOneItIsGiven()
    {
        const string held = "TOOLRUN_TEST_HELD_BACK";
        using var process = TestProcessEnvironment.Set(held, "secret");
        var spec = Echo($"${{{held}:-absent}}|${{TOOLRUN_TEST_GIVEN:-absent}}") with
        {
            EnvironmentSet = new Dictionary<string, string> { ["TOOLRUN_TEST_GIVEN"] = "given" },
        };
        var outcome = Assert.IsType<ProcessOutcome.Exited>(ToolRun.Run(spec));
        Assert.Equal("absent|given", outcome.StandardOutput);
    }

    [RequiresUnixFact]
    public void AnInheritedEnvironmentKeepsEverythingExceptWhatIsRemoved()
    {
        using var kept = TestProcessEnvironment.Set("TOOLRUN_TEST_KEPT", "kept");
        using var dropped = TestProcessEnvironment.Set("TOOLRUN_TEST_DROPPED", "dropped");
        var spec = Echo("${TOOLRUN_TEST_KEPT:-absent}|${TOOLRUN_TEST_DROPPED:-absent}") with
        {
            Environment = ProcessEnvironment.Inherit, EnvironmentRemove = ["TOOLRUN_TEST_DROPPED"],
        };
        Assert.Equal("kept|absent", Assert.IsType<ProcessOutcome.Exited>(ToolRun.Run(spec)).StandardOutput);
    }

    [RequiresUnixFact]
    public void AToolThatReadsItsInputSeesItEndAtOnce()
    {
        var spec = new ProcessSpec("/bin/sh", ["-c", "cat; printf done"]) { Deadline = TimeSpan.FromSeconds(30) };
        Assert.Equal("done", Assert.IsType<ProcessOutcome.Exited>(ToolRun.Run(spec)).StandardOutput);
    }

    [RequiresUnixFact]
    public void AToolThatExitsNonZeroThrowsWithItsLabelAndExitCode()
    {
        var spec = new ProcessSpec("/bin/sh", ["-c", "echo broke >&2; exit 3"]) { Deadline = TimeSpan.FromSeconds(30) };
        var failure = Assert.Throws<IOException>(() => ToolRun.RunToSuccess("sh probe", spec));
        Assert.Equal("sh probe exited with 3: broke", failure.Message);
    }

    [RequiresUnixFact]
    public async Task AToolPastItsDeadlineIsStoppedWithItsGrandchildAndReportedAsTimedOut()
    {
        var pidPath = MachineScope.UniqueScratch("motif-tool-");
        using var lane = new SteppedLane(DateTimeOffset.UtcNow);
        using var installed = TimingLanes.Use(lane);
        Task<ProcessOutcome>? run = null;
        try
        {
            var spec = new ProcessSpec("/bin/sh", ["-c", "sleep 120 & printf '%s' $! > \"$1\"; wait", "tool", pidPath])
            {
                Deadline = TimeSpan.FromSeconds(2),
            };
            run = Task.Run(() => ToolRun.Run(spec));
            var ready = await Wait.ForAsync(() => (TryReadPid(pidPath) is not null && lane.ArmedTimers > 0) || run.IsCompleted,
                TimeSpan.FromSeconds(30));
            Assert.False(run.IsCompleted, "the tool exited before its grandchild started");
            Assert.True(ready, "timed out waiting for the grandchild pid and tool deadline");
            lane.Advance(TimeSpan.FromSeconds(2));
            var outcome = await Wait.Bound(run, "the timed-out tool run to stop", TimeSpan.FromSeconds(30));
            Assert.True(outcome is ProcessOutcome.TimedOut, $"expected TimedOut, got {outcome}");
            var grandchild = TryReadPid(pidPath)!.Value;
            Assert.False(UnixProcessIdentity.ProcessExists(grandchild) && !IsZombie(grandchild),
                "the grandchild outlived the timed-out tool");
        }
        finally
        {
            if (run is { IsCompleted: false })
            {
                for (var step = 0; step < 4 && !run.IsCompleted; step++)
                {
                    lane.Advance(TimeSpan.FromSeconds(5));
                    await Wait.ForAsync(() => run.IsCompleted, TimeSpan.FromSeconds(5));
                }
            }
            File.Delete(pidPath);
        }
    }

    private static int? TryReadPid(string path)
    {
        try { return int.TryParse(File.ReadAllText(path).Trim(), out var pid) ? pid : null; }
        catch (IOException) { return null; }
    }

    [RequiresUnixFact]
    public void AToolThatLeavesADetachedHelperAndExitsZeroIsNotWaitedOnForTheHelper()
    {
        var directory = Directory.CreateTempSubdirectory("tool-helper");
        var release = Path.Combine(directory.FullName, "release");
        var ready = Path.Combine(directory.FullName, "ready");
        // perl detaches the helper (no setsid on macOS, no job control in dash), which reports its pid, then blocks.
        const string script = "mkfifo \"$1\" \"$2\"; perl -MPOSIX -e 'POSIX::setsid(); exec @ARGV' sh -c 'echo $$ >\"$2\"; read _ <\"$1\"' sh \"$1\" \"$2\" "
            + ">/dev/null 2>&1 </dev/null & read helper <\"$2\"; echo $helper";
        var spec = new ProcessSpec("/bin/sh", ["-c", script, "sh", release, ready])
        {
            Deadline = TimeSpan.FromSeconds(20), WaitForGroup = false,
        };
        try
        {
            var outcome = ToolRun.Run(spec);
            Assert.True(outcome is ProcessOutcome.Exited, $"the tool did not exit: {outcome}");
            var exited = (ProcessOutcome.Exited)outcome;
            Assert.True(int.TryParse(exited.StandardOutput.Trim(), out var helper),
                $"the helper reported no pid: exit {exited.ExitCode}, output '{exited.StandardOutput}', error '{exited.StandardError}'");
            Assert.Equal(0, exited.ExitCode);
            Assert.True(UnixProcessIdentity.ProcessExists(helper) && !(HostPlatform.IsLinux && IsZombie(helper)),
                "the helper was killed with the tool");
            File.WriteAllText(release, "go");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static bool IsZombie(int processId)
    {
        try { return File.ReadAllText($"/proc/{processId}/stat").Contains(") Z "); }
        catch (IOException) { return true; }
    }

    [Fact]
    public void ADetachedChildThatCannotStartSaysWhy()
    {
        var failure = DetachedChild.Start(new ProcessSpec(MachineScope.Scratch("motif-no-such-program"), [])
        {
            Environment = ProcessEnvironment.Inherit,
        });
        Assert.NotNull(failure);
    }

    [RequiresNonWindowsFact]
    [UnsupportedOSPlatform("windows")]
    public void ADetachedChildLeadsAProcessGroupOfItsOwnAndItsOutputReachesTheLogFromItsFirstByte()
    {
        var directory = Directory.CreateTempSubdirectory("motif-detached-");
        try
        {
            var log = Path.Combine(directory.FullName, "start.log");
            var report = Path.Combine(directory.FullName, "session");
            var script = "echo out-first; echo err-first >&2; echo \"$$ $(ps -o pgid= -p $$)\" > '" + report + "'; exec sleep 30";
            Assert.Null(DetachedChild.Start(new ProcessSpec("/bin/sh", ["-c", script]) { Environment = ProcessEnvironment.Inherit }, log));
            Wait.UntilAsync(() => File.Exists(report) && File.ReadAllText(report).Contains('\n') && File.ReadAllText(log).Contains("err-first"), "The detached child ran").GetAwaiter().GetResult();
            var ids = File.ReadAllText(report).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(ids[0], ids[1]);
            var child = int.Parse(ids[0], System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                // Only the three descriptors the spawn set up reach the child.
                if (HostPlatform.IsLinux)
                    Wait.UntilAsync(() => string.Join(",", Directory.GetFileSystemEntries($"/proc/{child}/fd").Select(Path.GetFileName).Order()) == "0,1,2",
                        "The detached child inherited a descriptor").GetAwaiter().GetResult();
            }
            finally { Process.GetProcessById(child).Kill(); }
            Assert.NotEqual(RunPs("-o pgid= -p " + Environment.ProcessId), ids[1]);
            var text = File.ReadAllText(log);
            Assert.StartsWith("out-first", text);
            Assert.Contains("err-first", text);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static string RunPs(string arguments)
    {
        return ToolProcess.Run(new ProcessStartInfo("ps", arguments)).Output.Trim();
    }

    [RequiresNonWindowsFact]
    [UnsupportedOSPlatform("windows")]
    public void ADetachedChildThatIsNotExecutableSaysSoInsteadOfStartingTheWrapper()
    {
        var directory = Directory.CreateTempSubdirectory("motif-detached-");
        try
        {
            var file = Path.Combine(directory.FullName, "runner");
            File.WriteAllText(file, "#!/bin/sh\n");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var failure = DetachedChild.Start(new ProcessSpec(file, []) { Environment = ProcessEnvironment.Inherit });
            Assert.NotNull(failure);
            Assert.Contains("executable", failure);
        }
        finally { directory.Delete(recursive: true); }
    }
}
