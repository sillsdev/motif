using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Processes;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>An outcome other than Exited is reported only after the root process and every group member are gone.</summary>
public sealed class ChildProcessesContractTests : IDisposable
{
    private static readonly TimeSpan BoundedWait = TimeSpan.FromSeconds(60);
    private const ulong MemoryLimitBytes = 256UL * 1024 * 1024;
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "motif-childproc-" + Guid.NewGuid().ToString("N"));

    public ChildProcessesContractTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // The shell and its grandchild both ignore the termination signals, so only an unstoppable kill ends them.
    private ProcessSpec StubbornTree(out string grandchildPidPath, TimeSpan? deadline = null)
    {
        grandchildPidPath = Path.Combine(_directory, "grandchild.pid");
        const string script =
            "trap '' TERM INT HUP; (trap '' TERM INT HUP; sleep 120) & printf '%s' $! > \"$1\"; wait";
        return new ProcessSpec("/bin/sh", ["-c", script, "contract-test", grandchildPidPath]) { Deadline = deadline };
    }

    private static bool IsGone(int processId)
    {
        if (!UnixProcessIdentity.ProcessExists(processId)) return true;
        if (!OperatingSystem.IsLinux()) return false;
        try { return File.ReadAllText($"/proc/{processId}/stat").Contains(") Z ", StringComparison.Ordinal); }
        catch (IOException) { return true; }
    }

    private async Task<int> GrandchildAsync(string path)
    {
        await Wait.UntilAsync(() => File.Exists(path) && new FileInfo(path).Length > 0, timeout: BoundedWait);
        return int.Parse(await File.ReadAllTextAsync(path), CultureInfo.InvariantCulture);
    }

    [RequiresUnixFact]
    public async Task CancelIsReportedOnlyAfterTheRootAndAGrandchildThatIgnoredTheFirstSignalAreGone()
    {
        var spec = StubbornTree(out var grandchildPath);
        var rootId = 0;
        spec = spec with { Started = id => rootId = id };
        using var job = PanGlossContainment.CreateJob(MemoryLimitBytes);
        using var cancel = new CancellationTokenSource();

        var run = new ChildProcesses(job).RunAsync(spec, cancel.Token);
        var grandchildId = await GrandchildAsync(grandchildPath);
        await cancel.CancelAsync();
        var outcome = await run.WaitAsync(BoundedWait);

        Assert.IsType<ProcessOutcome.Cancelled>(outcome);
        Assert.True(IsGone(rootId), "the root was still running when Cancelled was reported");
        Assert.True(IsGone(grandchildId), "the grandchild was still running when Cancelled was reported");
    }

    [RequiresUnixFact]
    public async Task TimeoutIsReportedOnlyAfterTheRootAndAGrandchildThatIgnoredTheFirstSignalAreGone()
    {
        var spec = StubbornTree(out var grandchildPath, deadline: TimeSpan.FromSeconds(3));
        var rootId = 0;
        spec = spec with { Started = id => rootId = id };
        using var job = PanGlossContainment.CreateJob(MemoryLimitBytes);

        var outcome = await new ChildProcesses(job).RunAsync(spec, CancellationToken.None).WaitAsync(BoundedWait);

        Assert.IsType<ProcessOutcome.TimedOut>(outcome);
        var grandchildId = int.Parse(await File.ReadAllTextAsync(grandchildPath), CultureInfo.InvariantCulture);
        Assert.True(IsGone(rootId), "the root was still running when TimedOut was reported");
        Assert.True(IsGone(grandchildId), "the grandchild was still running when TimedOut was reported");
    }

    [RequiresLinuxFact]
    public async Task MemoryKilledIsReportedOnlyAfterTheRootIsGone()
    {
        const long allocation = 400L * 1024 * 1024;
        using var job = UnixPanGlossJob.WithoutCgroup(MemoryLimitBytes, linux: true);
        var rootId = 0;
        var spec = new ProcessSpec(FakeParser.ExecutablePath, ["--allocate-memory", allocation.ToString(CultureInfo.InvariantCulture), "30000"])
        {
            Started = id => rootId = id,
        };

        var outcome = await new ChildProcesses(job).RunAsync(spec, CancellationToken.None).WaitAsync(BoundedWait);

        var killed = Assert.IsType<ProcessOutcome.MemoryKilled>(outcome);
        Assert.Equal(MemoryLimitBytes, killed.Kill.LimitBytes);
        Assert.True(IsGone(rootId), "the root was still running when MemoryKilled was reported");
    }

    [Fact]
    public async Task AGroupThatCannotBeShownGoneIsTerminationUnconfirmedNotCancelled()
    {
        var child = new StuckChild();
        using var job = new StuckJob(child);
        var scope = new PanGlossCleanupScope();
        scope.SetDeadline(Stopwatch.GetTimestamp() + Stopwatch.Frequency / 5);
        using var cleanup = PanGlossCleanupScope.Use(scope);
        using var cancel = new CancellationTokenSource();

        var run = new ChildProcesses(job).RunAsync(new ProcessSpec("stuck", []), cancel.Token);
        await cancel.CancelAsync();
        var outcome = await run.WaitAsync(BoundedWait);

        Assert.IsType<ProcessOutcome.TerminationUnconfirmed>(outcome);
        Assert.True(scope.Unconfirmed);
        // Every child the scope started is remembered, so the queue's proof still sees this one.
        await Assert.ThrowsAsync<ParserTerminationUnconfirmedException>(job.ConfirmNoneRunningAsync);
    }

    [Fact]
    public async Task AFailedStartIsAnOutcomeNotAnException()
    {
        using var job = new StuckJob(null);

        var outcome = await new ChildProcesses(job).RunAsync(new ProcessSpec("missing", []), CancellationToken.None);

        Assert.IsType<ProcessOutcome.FailedToStart>(outcome);
    }

    private sealed class StuckJob(StuckChild? child) : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) =>
            child is null ? throw new InvalidOperationException("no such parser") : new PanGlossChildProcess(child);

        public override void Terminate(PanGlossChildProcess process) { }

        internal override Task WaitForTerminatedDescendantsAsync(int processId, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);

        public override void Dispose() { }
    }

    private sealed class StuckChild : IPanGlossChildProcess
    {
        public int Id => 4242;
        public int ExitCode => 0;
        public bool HasExited => false;
        public PanGlossMemoryKill? MemoryKill => null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }
}
