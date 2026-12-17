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
    // Stepped time, shorter than the helpers' default guard, so only an honoured deadline fires.
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(1);
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "motif-helper-deadline-" + Guid.NewGuid().ToString("N"));

    public TestChildHelperDeadlineTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string ReadyPath => Path.Combine(_directory, "ready");

    private string GrandchildPath => Path.Combine(_directory, "grandchild.pid");

    // The shell writes a marker, starts a grandchild off the pipes, signals, and waits for ever.
    private ProcessStartInfo HoldingTree() => new("/bin/sh")
    {
        ArgumentList =
        {
            "-c", "echo held-output-marker; sleep 300 >/dev/null 2>&1 & printf '%s' $! > \"$1\"; : > \"$2\"; wait", "helper-test",
            GrandchildPath, ReadyPath,
        },
    };

    // A blocking helper gets its own thread, so a busy pool cannot starve the stepped wake-up it waits for.
    private static Task Blocking(Action call) => Task.Factory.StartNew(call, TaskCreationOptions.LongRunning);

    private static bool IsGone(int processId)
    {
        if (!UnixProcessIdentity.ProcessExists(processId)) return true;
        // kill(0) succeeds for an unreaped zombie, which is gone here.
        var state = ToolProcess.Run(new ProcessStartInfo("ps", ["-o", "stat=", "-p", processId.ToString(CultureInfo.InvariantCulture)]))
            .Output.Trim();
        return state.Length == 0 || state.StartsWith('Z');
    }

    // The expected TimeoutException is returned as text so Wait.Bound reports only a hang.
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
        // The helper arms its deadline timer after the child starts, so stepping earlier would pass it by.
        await lane.Clock.WaitForTimersAsync(1);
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
        AssertFailsAtTheDeadlineAsync("CliProcess.Run", () => Blocking(() => CliProcess.Run(HoldingTree(), Deadline)));

    [RequiresUnixFact]
    public Task ToolProcessRunFailsAtItsDeadlineAndLeavesNoGroupMember() =>
        AssertFailsAtTheDeadlineAsync("ToolProcess.Run", () => Blocking(() => ToolProcess.Run(HoldingTree(), null, Deadline)));
}
