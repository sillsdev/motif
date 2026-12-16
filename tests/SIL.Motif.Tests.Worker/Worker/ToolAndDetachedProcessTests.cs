using SIL.Motif.Host.Platform;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Processes;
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
        const string held = "MOTIF_TEST_HELD_BACK";
        Environment.SetEnvironmentVariable(held, "secret");
        try
        {
            var spec = Echo($"${{{held}:-absent}}|${{MOTIF_TEST_GIVEN:-absent}}") with
            {
                EnvironmentSet = new Dictionary<string, string> { ["MOTIF_TEST_GIVEN"] = "given" },
            };
            var outcome = Assert.IsType<ProcessOutcome.Exited>(ToolRun.Run(spec));
            Assert.Equal("absent|given", outcome.StandardOutput);
        }
        finally { Environment.SetEnvironmentVariable(held, null); }
    }

    [RequiresUnixFact]
    public void AnInheritedEnvironmentKeepsEverythingExceptWhatIsRemoved()
    {
        Environment.SetEnvironmentVariable("MOTIF_TEST_KEPT", "kept");
        Environment.SetEnvironmentVariable("MOTIF_TEST_DROPPED", "dropped");
        try
        {
            var spec = Echo("${MOTIF_TEST_KEPT:-absent}|${MOTIF_TEST_DROPPED:-absent}") with
            {
                Environment = ProcessEnvironment.Inherit, EnvironmentRemove = ["MOTIF_TEST_DROPPED"],
            };
            Assert.Equal("kept|absent", Assert.IsType<ProcessOutcome.Exited>(ToolRun.Run(spec)).StandardOutput);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MOTIF_TEST_KEPT", null);
            Environment.SetEnvironmentVariable("MOTIF_TEST_DROPPED", null);
        }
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
    public void AToolPastItsDeadlineIsStoppedWithItsGrandchildAndReportedAsTimedOut()
    {
        var pidPath = Path.Combine(Path.GetTempPath(), "motif-tool-" + Guid.NewGuid().ToString("N"));
        try
        {
            var spec = new ProcessSpec("/bin/sh", ["-c", "sleep 120 & printf '%s' $! > \"$1\"; wait", "tool", pidPath])
            {
                Deadline = TimeSpan.FromSeconds(2),
            };
            Assert.IsType<ProcessOutcome.TimedOut>(ToolRun.Run(spec));
            var grandchild = int.Parse(File.ReadAllText(pidPath));
            Assert.False(UnixProcessIdentity.ProcessExists(grandchild) && !IsZombie(grandchild),
                "the grandchild outlived the timed-out tool");
        }
        finally { File.Delete(pidPath); }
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
        var failure = DetachedChild.Start(new ProcessSpec(Path.Combine(Path.GetTempPath(), "motif-no-such-program"), [])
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
        using var ps = Process.Start(new ProcessStartInfo("ps", arguments) { RedirectStandardOutput = true })!;
        var output = ps.StandardOutput.ReadToEnd().Trim();
        ps.WaitForExit();
        return output;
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
