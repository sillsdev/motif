using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Processes;
using SIL.Motif.Tests.TestFixtures;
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
            var outcome = Assert.IsType<ProcessOutcome.Exited>(ToolProcess.Run(spec));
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
            Assert.Equal("kept|absent", Assert.IsType<ProcessOutcome.Exited>(ToolProcess.Run(spec)).StandardOutput);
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
        Assert.Equal("done", Assert.IsType<ProcessOutcome.Exited>(ToolProcess.Run(spec)).StandardOutput);
    }

    [RequiresUnixFact]
    public void AToolThatExitsNonZeroThrowsWithItsLabelAndExitCode()
    {
        var spec = new ProcessSpec("/bin/sh", ["-c", "echo broke >&2; exit 3"]) { Deadline = TimeSpan.FromSeconds(30) };
        var failure = Assert.Throws<IOException>(() => ToolProcess.RunToSuccess("sh probe", spec));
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
            Assert.IsType<ProcessOutcome.TimedOut>(ToolProcess.Run(spec));
            var grandchild = int.Parse(File.ReadAllText(pidPath));
            Assert.False(UnixProcessIdentity.ProcessExists(grandchild) && !IsZombie(grandchild),
                "the grandchild outlived the timed-out tool");
        }
        finally { File.Delete(pidPath); }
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
}
