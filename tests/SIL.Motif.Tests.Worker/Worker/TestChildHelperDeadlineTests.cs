using SIL.Motif.Host.PanGloss;
using System.Globalization;
using System.Diagnostics;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A child that never exits and holds its output open fails the helper's caller at the deadline, naming the command and what it wrote, and leaves no group member behind.</summary>
public sealed class TestChildHelperDeadlineTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "motif-helper-deadline-" + Guid.NewGuid().ToString("N"));

    public TestChildHelperDeadlineTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // The shell never exits and its grandchild inherits the output pipes, so both hold them open.
    private ProcessStartInfo HoldingTree(out string grandchildPidPath)
    {
        grandchildPidPath = Path.Combine(_directory, "grandchild.pid");
        return new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "echo held-output-marker; sleep 300 & printf '%s' $! > \"$1\"; wait", "helper-test", grandchildPidPath },
        };
    }

    private static bool IsGone(int processId)
    {
        if (!UnixProcessIdentity.ProcessExists(processId)) return true;
        // kill(0) succeeds for an unreaped zombie, which is gone here.
        var state = ToolProcess.Run(new ProcessStartInfo("ps", ["-o", "stat=", "-p", processId.ToString(CultureInfo.InvariantCulture)])
            { RedirectStandardOutput = true }).Output.Trim();
        return state.Length == 0 || state.StartsWith('Z');
    }

    private static async Task AssertGroupGoneAsync(string grandchildPidPath, string message)
    {
        Assert.Contains("held-output-marker", message);
        Assert.Contains("/bin/sh", message);
        var grandchild = int.Parse(File.ReadAllText(grandchildPidPath), CultureInfo.InvariantCulture);
        await Wait.UntilAsync(() => IsGone(grandchild), timeout: TimeSpan.FromSeconds(30));
    }

    [RequiresUnixFact]
    public async Task CliProcessRunAsyncFailsAtItsDeadlineAndLeavesNoGroupMember()
    {
        var start = HoldingTree(out var path);
        var exception = await Assert.ThrowsAsync<TimeoutException>(() => CliProcess.RunAsync(start, Deadline));
        await AssertGroupGoneAsync(path, exception.Message);
    }

    [RequiresUnixFact]
    public async Task CliProcessRunFailsAtItsDeadlineAndLeavesNoGroupMember()
    {
        var start = HoldingTree(out var path);
        var exception = Assert.Throws<TimeoutException>(() => CliProcess.Run(start, Deadline));
        await AssertGroupGoneAsync(path, exception.Message);
    }

    [RequiresUnixFact]
    public async Task ToolProcessRunFailsAtItsDeadlineAndLeavesNoGroupMember()
    {
        var start = HoldingTree(out var path);
        var exception = Assert.Throws<TimeoutException>(() => ToolProcess.Run(start, null, Deadline));
        await AssertGroupGoneAsync(path, exception.Message);
    }
}
