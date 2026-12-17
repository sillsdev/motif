using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A child that never exits and holds its output open fails the helper's caller at the deadline, naming the command and what it wrote, and leaves no group member behind.</summary>
public sealed class TestChildHelperDeadlineTests : IDisposable
{
    // Stepped time, so the deadline passes the instant the test says and no real wait is involved.
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(10);
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "motif-helper-deadline-" + Guid.NewGuid().ToString("N"));

    public TestChildHelperDeadlineTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string ReadyPath => Path.Combine(_directory, "ready");

    private string GrandchildPath => Path.Combine(_directory, "grandchild.pid");

    // The shell prints a marker, starts a grandchild that inherits the output pipes, then signals it is up and never exits.
    private ProcessStartInfo HoldingTree() => new("/bin/sh")
    {
        ArgumentList =
        {
            "-c", "echo held-output-marker; sleep 300 & printf '%s' $! > \"$1\"; : > \"$2\"; wait", "helper-test",
            GrandchildPath, ReadyPath,
        },
    };

    private static bool IsGone(int processId)
    {
        if (!UnixProcessIdentity.ProcessExists(processId)) return true;
        // kill(0) succeeds for an unreaped zombie, which is gone here.
        var state = ToolProcess.Run(new ProcessStartInfo("ps", ["-o", "stat=", "-p", processId.ToString(CultureInfo.InvariantCulture)]))
            .Output.Trim();
        return state.Length == 0 || state.StartsWith('Z');
    }

    // The helper's TimeoutException is the expected result, so it is returned as text; Wait.Bound then only ever reports a helper that never returned.
    private static async Task<string> TimeoutMessageAsync(Func<Task> call)
    {
        try { await call(); }
        catch (TimeoutException exception) { return exception.Message; }
        return "the helper returned without throwing";
    }

    private async Task AssertFailsAtTheDeadlineAsync(string helper, Func<Task> call)
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var run = Task.Run(() => TimeoutMessageAsync(call));
        await Wait.UntilAsync(() => File.Exists(ReadyPath), helper + "'s child to start and write its output");
        lane.Advance(Deadline);
        var message = await Wait.Bound(run, helper + " to fail at its stepped deadline");

        Assert.Contains("held-output-marker", message);
        Assert.Contains("/bin/sh", message);
        var grandchild = int.Parse(File.ReadAllText(GrandchildPath), CultureInfo.InvariantCulture);
        await Wait.UntilAsync(() => IsGone(grandchild), "the grandchild that held the output to be killed with its group");
    }

    [RequiresUnixFact]
    public Task CliProcessRunAsyncFailsAtItsDeadlineAndLeavesNoGroupMember() =>
        AssertFailsAtTheDeadlineAsync("CliProcess.RunAsync", () => CliProcess.RunAsync(HoldingTree(), Deadline));

    [RequiresUnixFact]
    public Task CliProcessRunFailsAtItsDeadlineAndLeavesNoGroupMember() =>
        AssertFailsAtTheDeadlineAsync("CliProcess.Run", () => Task.Run(() => CliProcess.Run(HoldingTree(), Deadline)));

    [RequiresUnixFact]
    public Task ToolProcessRunFailsAtItsDeadlineAndLeavesNoGroupMember() =>
        AssertFailsAtTheDeadlineAsync("ToolProcess.Run", () => Task.Run(() => ToolProcess.Run(HoldingTree(), null, Deadline)));
}
