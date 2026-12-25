using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Processes;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>An outcome other than Exited is reported only after the root process and every group member are gone.</summary>
public sealed class ChildProcessesContractTests : IDisposable
{
    private static readonly TimeSpan BoundedWait = TimeSpan.FromSeconds(60);
    private const ulong MemoryLimitBytes = 256UL * 1024 * 1024;
    private readonly string _directory =
        MachineScope.UniqueScratch("motif-childproc-");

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
        if (HostPlatform.IsWindows)
        {
            try { using var process = Process.GetProcessById(processId); return process.HasExited; }
            catch (ArgumentException) { return true; }
        }
        if (!UnixProcessIdentity.ProcessExists(processId)) return true;
        // A zombie is gone here (ps shows Z); our own pid is listed too, so an empty ps fails.
        var own = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var target = processId.ToString(CultureInfo.InvariantCulture);
        var start = new ProcessStartInfo("ps", ["-o", "pid=,stat=", "-p", own + "," + target])
        {
            RedirectStandardOutput = true,
        };
        var table = ToolProcess.Run(start);
        var states = table.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0], parts => parts[1]);
        Assert.True(states.ContainsKey(own), $"ps did not list the test's own process, so its output cannot show a child gone (exit {table.ExitCode}): {table.Output}{table.Error}");
        return !states.TryGetValue(target, out var state) || state.StartsWith('Z');
    }

    [Fact]
    public async Task ATestChildsNonAsciiOutputAndErrorAreReadAsUtf8()
    {
        const string script = "$b = [byte[]](0xE0,0xAE,0xAA,0xE0,0xAF,0x81); " +
            "foreach ($s in @([Console]::OpenStandardOutput(), [Console]::OpenStandardError())) { $s.Write($b, 0, $b.Length); $s.Flush() }";
        var start = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) start.ArgumentList.Add(argument);

        var run = await TestChildren.RunAsync(start, Wait.Scaled(TimeSpan.FromMinutes(1)));

        Assert.Equal("\u0BAA\u0BC1", run.Output);
        Assert.Equal("\u0BAA\u0BC1", run.Error);
    }

    [Fact]
    public async Task ATestChildStartedWithKeepOutputStreamsUtf8LinesAndStopsWhileStreaming()
    {
        const string script =
            "$utf8 = [System.Text.UTF8Encoding]::new($false); " +
            "$w = [System.IO.StreamWriter]::new([Console]::OpenStandardOutput(), $utf8); " +
            "$w.WriteLine([System.Text.Encoding]::UTF8.GetString([byte[]](0xE0,0xAE,0xAA,0xE0,0xAF,0x81))); " +
            "$w.WriteLine('second'); $w.Flush(); Start-Sleep -Seconds 60";
        var start = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) start.ArgumentList.Add(argument);

        using var child = TestChildren.Start(start, keepOutput: true);
        var pid = child.Id;
        Assert.Equal("\u0BAA\u0BC1", await Wait.Bound(child.ReadOutputLineAsync(), "the first streamed line", BoundedWait));
        Assert.Equal("second", await Wait.Bound(child.ReadOutputLineAsync(), "the second streamed line", BoundedWait));
        Assert.Throws<InvalidOperationException>(() => { _ = child.Output; });
        Assert.Throws<InvalidOperationException>(() => _ = child.OutputStream);

        child.Dispose();
        Assert.True(IsGone(pid), "the streaming child was still running after Dispose");
    }

    [Fact]
    public async Task ATestChildStartedWithKeepOutputExposesRawOutputStreamAndRejectsMixedAccess()
    {
        var start = new ProcessStartInfo(FakeParser.ExecutablePath, ["0"]);
        using (var drained = TestChildren.Start(start))
        {
            Assert.Throws<InvalidOperationException>(() => _ = drained.OutputStream);
            await Assert.ThrowsAsync<InvalidOperationException>(() => drained.ReadOutputLineAsync());
            await Wait.Bound(drained.Exited, "the drained child exited", BoundedWait);
            _ = await drained.Output;
        }

        const string script = "[Console]::Out.Write('raw-ok'); [Console]::Out.Flush()";
        var rawStart = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) rawStart.ArgumentList.Add(argument);
        using var streaming = TestChildren.Start(rawStart, keepOutput: true);
        using var reader = new StreamReader(streaming.OutputStream, new System.Text.UTF8Encoding(false), leaveOpen: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => streaming.ReadOutputLineAsync());
        Assert.Equal("raw-ok", await Wait.Bound(reader.ReadToEndAsync(), "the raw output stream finished", BoundedWait));
        await Wait.Bound(streaming.Exited, "the streaming child exited", BoundedWait);
    }

    // A real parser process that holds for ten minutes unless something stops it.
    private static ProcessSpec HeldRoot() => new(FakeParser.ExecutablePath, ["--allocate-memory", "1048576", "600000"]);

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
        var outcome = await Wait.Bound(run, "the cancelled run ended after cancel", BoundedWait);

        Assert.IsType<ProcessOutcome.Cancelled>(outcome);
        Assert.True(IsGone(rootId), "the root was still running when Cancelled was reported");
        Assert.True(IsGone(grandchildId), "the grandchild was still running when Cancelled was reported");
    }

    [RequiresUnixFact]
    public async Task TimeoutIsReportedOnlyAfterTheGroupIsShownGoneAndTheGrandchildIsGoneAtOnce()
    {
        var spec = StubbornTree(out var grandchildPath, deadline: TimeSpan.FromHours(1));
        var rootId = 0;
        spec = spec with { Started = id => rootId = id };
        using var inner = PanGlossContainment.CreateJob(MemoryLimitBytes);
        var job = new GatedJob(inner);
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        job.Lane = lane;

        var run = new ChildProcesses(job).RunAsync(spec, CancellationToken.None);
        var grandchildId = await GrandchildAsync(grandchildPath);
        lane.Advance(TimeSpan.FromHours(1));
        await Wait.Bound(job.Blocked, "the run asked whether the group was gone after the deadline");
        lane.Advance(TimeSpan.FromSeconds(4));
        Assert.False(run.IsCompleted, "TimedOut was reported before the group was shown gone");
        job.Release();
        var outcome = await Wait.Bound(run, "the timed-out run ended after group release", BoundedWait);

        Assert.IsType<ProcessOutcome.TimedOut>(outcome);
        Assert.True(IsGone(rootId), "the root was still running when TimedOut was reported");
        Assert.True(IsGone(grandchildId), "the grandchild was still running when TimedOut was reported");
    }

    [Fact]
    public async Task ADeadlineStepsOnTheJobsLaneAndReportsTimedOutOnlyOnceTheRootIsGone()
    {
        var rootId = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spec = HeldRoot() with { Deadline = TimeSpan.FromHours(1), Started = id => { rootId = id; started.SetResult(); } };
        using var job = PanGlossContainment.CreateJob(MemoryLimitBytes);
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        job.Lane = lane;

        var run = new ChildProcesses(job).RunAsync(spec, CancellationToken.None);
        await Wait.Bound(started.Task, "the child process started", BoundedWait);
        lane.Advance(TimeSpan.FromMinutes(59));
        Assert.False(run.IsCompleted);
        lane.Advance(TimeSpan.FromMinutes(1));
        var outcome = await Wait.Bound(run, "the run timed out once the deadline elapsed", BoundedWait);

        Assert.Equal(TimeSpan.FromHours(1), Assert.IsType<ProcessOutcome.TimedOut>(outcome).Deadline);
        Assert.True(IsGone(rootId), "the root was still running when TimedOut was reported");
    }

    [Fact]
    public async Task ATimeoutWhoseGroupIsNeverShownGoneIsTerminationUnconfirmedNotTimedOut()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spec = HeldRoot() with { Deadline = TimeSpan.FromHours(1), Started = _ => started.TrySetResult() };
        using var inner = PanGlossContainment.CreateJob(MemoryLimitBytes);
        var job = new GatedJob(inner);
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        job.Lane = lane;
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);

        var run = new ChildProcesses(job).RunAsync(spec, CancellationToken.None);
        await Wait.Bound(started.Task, "the child process started", BoundedWait);
        lane.Advance(TimeSpan.FromHours(1));
        await Wait.Bound(job.Blocked, "the run asked whether the group was gone", BoundedWait);
        lane.Advance(TimeSpan.FromHours(1));
        var outcome = await Wait.Bound(run, "the run reported termination unconfirmed", BoundedWait);

        Assert.IsType<ProcessOutcome.TerminationUnconfirmed>(outcome);
        job.Release();
    }

    [Fact]
    public async Task CancelOfARealRootIsReportedOnlyAfterTheRootIsGone()
    {
        var rootId = 0;
        var spec = HeldRoot() with { Started = id => rootId = id };
        using var job = PanGlossContainment.CreateJob(MemoryLimitBytes);
        using var cancel = new CancellationTokenSource();

        var run = new ChildProcesses(job).RunAsync(spec, cancel.Token);
        await Wait.UntilAsync(() => rootId != 0, timeout: BoundedWait);
        await cancel.CancelAsync();
        var outcome = await Wait.Bound(run, "the cancelled run ended", BoundedWait);

        Assert.IsType<ProcessOutcome.Cancelled>(outcome);
        Assert.True(IsGone(rootId), "the root was still running when Cancelled was reported");
    }

    [RequiresUnixFact]
    public async Task AReapedProbesGroupIsNeverSignalledWhenALaterChildEndsTheJob()
    {
        var signalled = new List<int>();
        var probeId = 0;
        using var job = UnixPanGlossJob.WithoutCgroup(null, linux: HostPlatform.IsLinux);
        job.Signal = (target, signal) =>
        {
            if (signal != 0) lock (signalled) signalled.Add(-target);
            return UnixNative.Kill(target, signal);
        };
        var children = new ChildProcesses(job);

        var probe = await Wait.Bound(
            children.RunAsync(new ProcessSpec("/bin/sh", ["-c", "exit 0"]) { Started = id => probeId = id }, CancellationToken.None),
            "the probe process completed", BoundedWait);
        Assert.IsType<ProcessOutcome.Exited>(probe);
        var spec = HeldRoot();
        using var cancel = new CancellationTokenSource();
        var held = children.RunAsync(spec with { Started = _ => cancel.Cancel() }, cancel.Token);
        Assert.IsType<ProcessOutcome.Cancelled>(await Wait.Bound(held, "the held process ended after cancel", BoundedWait));

        lock (signalled) Assert.DoesNotContain(probeId, signalled);
    }

    [Fact]
    public async Task ATokenCancelledBeforeTheStartStartsNothing()
    {
        var started = false;
        using var job = PanGlossContainment.CreateJob(MemoryLimitBytes);

        var outcome = await new ChildProcesses(job).RunAsync(HeldRoot() with { Started = _ => started = true },
            new CancellationToken(canceled: true));

        Assert.IsType<ProcessOutcome.Cancelled>(outcome);
        Assert.False(started);
    }

    [Fact]
    public async Task AFaultInTheStartedCallbackStopsTheChildBeforeItIsRethrown()
    {
        var rootId = 0;
        var spec = HeldRoot() with
        {
            Started = id =>
            {
                rootId = id;
                throw new InvalidOperationException("callback failed");
            },
        };
        using var job = PanGlossContainment.CreateJob(MemoryLimitBytes);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Wait.Bound(new ChildProcesses(job).RunAsync(spec, CancellationToken.None),
                "the Started callback fault propagated", BoundedWait));

        Assert.True(IsGone(rootId), "the child was still running when the fault left RunAsync");
    }

    [Fact]
    public async Task AFaultInTheExitWaitStopsTheGroupBeforeItIsRethrown()
    {
        var child = new ScriptedChild(failFirstWait: true);
        using var job = new ScriptedJob(child);

        await Assert.ThrowsAsync<IOException>(
            () => Wait.Bound(new ChildProcesses(job).RunAsync(new ProcessSpec("scripted", []), CancellationToken.None),
                "the exit-wait fault propagated", BoundedWait));

        Assert.True(child.Terminated);
        Assert.True(child.HasExited);
    }

    [Fact]
    public async Task AFaultThatLeavesTheGroupUnconfirmedIsTerminationUnconfirmedNotAnException()
    {
        var child = new ScriptedChild(failFirstWait: true) { NeverExits = true };
        using var job = new ScriptedJob(child);
        var scope = new PanGlossCleanupScope();
        job.KillConfirmBudget = TimeSpan.FromMilliseconds(200);
        using var cleanup = PanGlossCleanupScope.Use(scope);

        var outcome = await Wait.Bound(
            new ChildProcesses(job).RunAsync(new ProcessSpec("scripted", []), CancellationToken.None),
            "the faulted run reported termination unconfirmed", BoundedWait);

        Assert.IsType<ProcessOutcome.TerminationUnconfirmed>(outcome);
    }

    [RequiresUnixFact]
    public async Task StoppingAResidentChildWaitsForAGrandchildThatIgnoredTheFirstSignal()
    {
        var spec = StubbornTree(out var grandchildPath);
        using var job = PanGlossContainment.CreateJob(MemoryLimitBytes);
        using var child = new ChildProcesses(job).Start(spec);
        var rootId = child.Id;
        var grandchildId = await GrandchildAsync(grandchildPath);

        var stopped = await Wait.Bound(child.StopAsync(TimeSpan.FromSeconds(30)),
            "stopping the resident child completed", BoundedWait);
        await Wait.Bound(child.Exited, "the stopped resident child reported exited", BoundedWait);

        Assert.True(stopped);
        Assert.True(IsGone(rootId), "the root was still running when the stop was confirmed");
        Assert.True(IsGone(grandchildId), "the grandchild was still running when the stop was confirmed");
    }

    [Fact]
    public async Task AResidentChildIsNotExitedOrStoppedWhileItsGroupIsStillHeldOpen()
    {
        using var inner = PanGlossContainment.CreateJob(MemoryLimitBytes);
        var job = new GatedJob(inner);
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        job.Lane = lane;
        using var child = new ChildProcesses(job).Start(HeldRoot());

        var stop = child.StopAsync(TimeSpan.FromSeconds(30));
        await Wait.Bound(job.Blocked, "the stop asked whether the group was gone");
        lane.Advance(TimeSpan.FromSeconds(4));
        Assert.False(stop.IsCompleted, "the stop was confirmed before the group was shown gone");
        Assert.False(child.Exited.IsCompleted, "the child reported exited while its group was still held open");
        job.Release();

        Assert.True(await Wait.Bound(stop, "the stop finished after the group was released"), "the stop was not confirmed once the group was gone");
        await Wait.Bound(child.Exited, "the child reported exited");
        Assert.True(IsGone(child.Id));
    }

    [Fact]
    public async Task AResidentChildWhoseGroupIsHeldPastTheKillBudgetIsReportedUnconfirmed()
    {
        using var inner = PanGlossContainment.CreateJob(MemoryLimitBytes);
        var job = new GatedJob(inner);
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        job.Lane = lane;
        using var child = new ChildProcesses(job).Start(HeldRoot());

        var stop = child.StopAsync(TimeSpan.FromSeconds(30));
        await Wait.Bound(job.Blocked, "the stop asked whether the group was gone");
        lane.Advance(TimeSpan.FromSeconds(6));

        Assert.False(await Wait.Bound(stop, "the stop gave up on the group after the kill budget"), "a group still held after the kill budget was reported stopped");
        Assert.False(child.GroupConfirmedGone, "the group was reported confirmed gone though it was never shown gone");
        job.Release();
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

        var outcome = await Wait.Bound(new ChildProcesses(job).RunAsync(spec, CancellationToken.None),
            "the memory-limited run completed", BoundedWait);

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
        job.KillConfirmBudget = TimeSpan.FromMilliseconds(200);
        using var cleanup = PanGlossCleanupScope.Use(scope);
        using var cancel = new CancellationTokenSource();

        var run = new ChildProcesses(job).RunAsync(new ProcessSpec("stuck", []), cancel.Token);
        await cancel.CancelAsync();
        var outcome = await Wait.Bound(run, "the stuck run ended after cancel", BoundedWait);

        Assert.IsType<ProcessOutcome.TerminationUnconfirmed>(outcome);
        Assert.True(scope.Unconfirmed);
        // Every child the scope started is remembered, so the queue's proof still sees this one.
        await Assert.ThrowsAsync<ParserTerminationUnconfirmedException>(job.ConfirmNoneRunningAsync);
    }

    [Fact]
    public async Task ALateExitAfterTheKillDoesNotMakeAStoppedChildUnconfirmed()
    {
        var child = new LaggingChild(exitsOnTerminate: true);
        using var job = new LaggingJob(child);
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);
        using var cancel = new CancellationTokenSource();

        var run = new ChildProcesses(job).RunAsync(new ProcessSpec("scripted", []), cancel.Token);
        await cancel.CancelAsync();
        var outcome = await Wait.Bound(run, "the lagging run ended after cancel", BoundedWait);

        Assert.IsType<ProcessOutcome.Cancelled>(outcome);
        Assert.True(child.Terminated);
        Assert.False(scope.Unconfirmed);
        await Wait.Bound(job.ConfirmNoneRunningAsync(), "confirming no running children completed", BoundedWait);
    }

    [Fact]
    public async Task AGoneProcessWhoseOutputDrainStallsIsStillConfirmedStopped()
    {
        var child = new StalledDrainChild();
        using var job = new StalledDrainJob(child) { KillConfirmBudget = TimeSpan.FromMilliseconds(200) };
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);

        var outcome = await Wait.Bound(
            new ChildProcesses(job).RunAsync(new ProcessSpec("stalled-drain", []) { Deadline = TimeSpan.FromMilliseconds(50) },
                CancellationToken.None),
            "the timed-out run with a stalled stream drain ended", BoundedWait);

        var timedOut = Assert.IsType<ProcessOutcome.TimedOut>(outcome);
        Assert.Equal(string.Empty, timedOut.StandardOutput);
        Assert.False(scope.Unconfirmed);
        await Wait.Bound(job.ConfirmNoneRunningAsync(), "confirming no running children completed", BoundedWait);
    }

    [Fact]
    public async Task AGoneProcessWhoseOutputDrainFaultsWithIoExceptionIsStillConfirmedStopped()
    {
        var child = new StalledDrainChild(immediateFault: new IOException("pipe broken"));
        using var job = new StalledDrainJob(child) { KillConfirmBudget = TimeSpan.FromMilliseconds(200) };
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);

        var outcome = await Wait.Bound(
            new ChildProcesses(job).RunAsync(new ProcessSpec("faulted-drain", []) { Deadline = TimeSpan.FromMilliseconds(50) },
                CancellationToken.None),
            "the timed-out run with a faulted stream drain ended", BoundedWait);

        var timedOut = Assert.IsType<ProcessOutcome.TimedOut>(outcome);
        Assert.Equal(string.Empty, timedOut.StandardOutput);
        Assert.False(scope.Unconfirmed);
        await Wait.Bound(job.ConfirmNoneRunningAsync(), "confirming no running children completed", BoundedWait);
    }

    [Fact]
    public async Task AChildThatIgnoresTerminationIsStillUnconfirmed()
    {
        var child = new LaggingChild(exitsOnTerminate: false);
        using var job = new LaggingJob(child) { KillConfirmBudget = TimeSpan.FromMilliseconds(200) };
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);
        using var cancel = new CancellationTokenSource();

        var run = new ChildProcesses(job).RunAsync(new ProcessSpec("scripted", []), cancel.Token);
        await cancel.CancelAsync();
        var outcome = await Wait.Bound(run, "the unyielding run reported termination unconfirmed", BoundedWait);

        Assert.IsType<ProcessOutcome.TerminationUnconfirmed>(outcome);
        Assert.True(scope.Unconfirmed);
    }

    [Fact]
    public async Task ADisposedHandleOfAGoneProcessIsNotCountedAsRunning()
    {
        using var job = new FixedJob(new DisposedHandleChild(), groupGone: true);
        using var started = job.Start(new ProcessStartInfo("gone"));
        job.Remember(started);
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);

        await Wait.Bound(job.ConfirmNoneRunningAsync(), "confirming the disposed handle is gone completed", BoundedWait);

        Assert.False(scope.Unconfirmed);
    }

    [Fact]
    public async Task ADisposedHandleWhoseGroupIsStillActiveIsUnconfirmed()
    {
        using var job = new FixedJob(new DisposedHandleChild(), groupGone: false) { KillConfirmBudget = TimeSpan.FromMilliseconds(200) };
        using var started = job.Start(new ProcessStartInfo("alive"));
        job.Remember(started);
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);

        await Assert.ThrowsAsync<ParserTerminationUnconfirmedException>(job.ConfirmNoneRunningAsync);

        Assert.True(scope.Unconfirmed);
    }

    [Fact]
    public async Task AKillThatTakesEffectAfterAStepStillConfirmsWithinTheRunnersOwnBudget()
    {
        var child = new SteppedExitChild();
        using var job = new SteppedExitJob(child);
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        job.Lane = lane;
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);
        using var cancel = new CancellationTokenSource();

        var run = new ChildProcesses(job).RunAsync(new ProcessSpec("stepped", []), cancel.Token);
        await cancel.CancelAsync();
        // The kill-confirm wait is armed on the lane only when the runner grants itself its own budget.
        await Wait.UntilAsync(() => lane.ArmedTimers > 0 || run.IsCompleted);
        if (!run.IsCompleted) child.Exit();
        var outcome = await Wait.Bound(run, "the stepped-exit run ended after cancel", BoundedWait);

        Assert.IsType<ProcessOutcome.Cancelled>(outcome);
        Assert.False(scope.Unconfirmed);
    }

    [Fact]
    public async Task AGroupQueryThatThrowsIsUnconfirmedNotAnEscape()
    {
        using var job = new FixedJob(new DisposedHandleChild(), groupGone: false, queryFails: true);
        using var started = job.Start(new ProcessStartInfo("unreadable"));
        job.Remember(started);
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);

        await Assert.ThrowsAsync<ParserTerminationUnconfirmedException>(job.ConfirmNoneRunningAsync);

        Assert.True(scope.Unconfirmed);
    }

    [Fact]
    public async Task ARootThatExitedWithLiveDescendantsIsUnconfirmedThroughTerminateAndConfirm()
    {
        using var job = new FixedJob(new ExitedRootChild(), groupGone: false) { KillConfirmBudget = TimeSpan.FromMilliseconds(200) };
        using var started = job.Start(new ProcessStartInfo("root"));
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);

        await Wait.Bound(Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.TerminateAndConfirmAsync(started)),
            "terminate-and-confirm completed", BoundedWait);

        Assert.True(scope.Unconfirmed);
    }

    [Fact]
    public async Task AFailedStartIsAnOutcomeNotAnException()
    {
        using var job = new StuckJob(null);

        var outcome = await new ChildProcesses(job).RunAsync(new ProcessSpec("missing", []), CancellationToken.None);

        Assert.IsType<ProcessOutcome.FailedToStart>(outcome);
    }

    [Fact]
    public async Task ADescendantThatOutlivesTheRootIsEndedSoExitedCompletesConfirmed()
    {
        var child = new ScriptedChild(failFirstWait: false);
        using var job = new SurvivorJob(child, survivorEndsOnTerminate: true);
        using var resident = new ChildProcesses(job).Start(new ProcessSpec("serve", []));
        child.Terminate();

        await Wait.Bound(resident.Exited, "the resident child reported exited", BoundedWait);

        Assert.True(resident.GroupConfirmedGone);
        Assert.True(job.SurvivorTerminated);
    }

    [Fact]
    public async Task ADescendantThatCannotBeEndedMakesExitedCompleteUnconfirmedAndTheStopFail()
    {
        var child = new ScriptedChild(failFirstWait: false);
        using var job = new SurvivorJob(child, survivorEndsOnTerminate: false);
        var scope = new PanGlossCleanupScope();
        job.KillConfirmBudget = TimeSpan.FromMilliseconds(200);
        using var cleanup = PanGlossCleanupScope.Use(scope);
        using var resident = new ChildProcesses(job).Start(new ProcessSpec("serve", []));
        child.Terminate();

        await Wait.Bound(resident.Exited,
            "the resident child with a surviving descendant reported exited", BoundedWait);

        Assert.False(resident.GroupConfirmedGone);
        Assert.False(await resident.StopAsync(BoundedWait));
    }

    [Fact]
    public async Task ExitedUsesItsOwnBudgetNotTheCleanupScopeAmbientAtSessionStart()
    {
        var child = new ScriptedChild(failFirstWait: false);
        using var job = new SurvivorJob(child, survivorEndsOnTerminate: true);
        var scope = new PanGlossCleanupScope();
        using var cleanup = PanGlossCleanupScope.Use(scope);
        using var resident = new ChildProcesses(job).Start(new ProcessSpec("serve", []));
        child.Terminate();

        await Wait.Bound(resident.Exited, "the resident child reported exited", BoundedWait);

        Assert.True(resident.GroupConfirmedGone);
        Assert.False(scope.Unconfirmed);
    }

    [Fact]
    public async Task InheritOutputRunsAndStopsWithoutCapturingStreams()
    {
        using var job = PanGlossContainment.CreateJob(MemoryLimitBytes);
        var spec = new ProcessSpec(FakeParser.ExecutablePath, ["0"]) { InheritOutput = true };

        var outcome = await Wait.Bound(new ChildProcesses(job).RunAsync(spec, CancellationToken.None),
            "the inherit-output run completed", BoundedWait);

        var exited = Assert.IsType<ProcessOutcome.Exited>(outcome);
        Assert.Equal(string.Empty, exited.StandardOutput);
        Assert.Equal(string.Empty, exited.StandardError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InheritOutputClearsStreamEncodingsUnderDefaultAllowlist(bool redirectInput)
    {
        var spec = new ProcessSpec(FakeParser.ExecutablePath, []) { InheritOutput = true };

        var startInfo = spec.Describe(redirectInput);

        Assert.False(startInfo.RedirectStandardOutput);
        Assert.False(startInfo.RedirectStandardError);
        Assert.Null(startInfo.StandardOutputEncoding);
        Assert.Null(startInfo.StandardErrorEncoding);
    }

    [RequiresUnixFact]
    public async Task ResidentChildInterruptDeliversSigintAndStopsAChildCleanly()
    {
        var ready = Path.Combine(_directory, "interrupt-ready");
        const string script =
            "trap 'printf \"got-int\\n\"; exit 0' INT; : > \"$1\"; while :; do sleep 1; done";
        var spec = new ProcessSpec("/bin/sh", ["-c", script, "contract-test", ready]) { Interruptible = true };
        using var job = PanGlossContainment.CreateJob(MemoryLimitBytes);
        using var child = new ChildProcesses(job).Start(spec);
        using var output = new StreamReader(child.Output, System.Text.Encoding.UTF8);
        var outputTask = output.ReadToEndAsync();
        await Wait.UntilAsync(() => File.Exists(ready), timeout: BoundedWait);

        Assert.True(child.Interrupt());
        await Wait.Bound(child.Exited, "the interrupted resident child exited", BoundedWait);

        Assert.True(child.HasExited);
        Assert.Equal(0, child.ExitCode);
        Assert.Equal("got-int\n", await Wait.Bound(outputTask, "the interrupted child output stream closed", BoundedWait));
        Assert.False(child.Interrupt());
        child.Dispose();
        Assert.False(child.Interrupt());
    }

    [Fact]
    public async Task ResidentChildInterruptAfterExitAndAfterDisposeIsANoop()
    {
        using var job = PanGlossContainment.CreateJob(MemoryLimitBytes);
        var child = new ChildProcesses(job).Start(new ProcessSpec(FakeParser.ExecutablePath, ["0"]) { Interruptible = true });

        await Wait.Bound(child.Exited, "the resident child exited", BoundedWait);

        Assert.False(child.Interrupt());
        child.Dispose();
        Assert.False(child.Interrupt());
    }

    // A job whose group holds a survivor after the root exits, as a Windows job object does.
    private sealed class SurvivorJob(ScriptedChild child, bool survivorEndsOnTerminate)
        : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        private readonly TaskCompletionSource _survivorGone = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool SurvivorTerminated { get; private set; }

        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => new(child);

        public override void Terminate(PanGlossChildProcess process)
        {
            child.Terminate();
            SurvivorTerminated = true;
            if (survivorEndsOnTerminate) _survivorGone.TrySetResult();
        }

        internal override Task WaitForTerminatedDescendantsAsync(int processId, CancellationToken cancellationToken) =>
            _survivorGone.Task.WaitAsync(cancellationToken);

        public override void Dispose() { }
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

    // Forwards to a real job, but holds the descendant wait open until released.
    private sealed class GatedJob(PanGlossContainmentJob inner) : PanGlossContainmentJob(inner.Report)
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Blocked => _blocked.Task;
        public void Release() => _gate.TrySetResult();

        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => inner.Start(startInfo);
        public override void Terminate(PanGlossChildProcess process) => inner.Terminate(process);
        internal override bool Interrupt(PanGlossChildProcess process) => inner.Interrupt(process);

        internal override async Task WaitForTerminatedDescendantsAsync(int processId, CancellationToken cancellationToken)
        {
            _blocked.TrySetResult();
            await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await inner.WaitForTerminatedDescendantsAsync(processId, cancellationToken).ConfigureAwait(false);
        }

        public override void Dispose() { }
    }

    private sealed class ScriptedJob(ScriptedChild child) : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => new(child);
        public override void Terminate(PanGlossChildProcess process) => child.Terminate();
        public override void Dispose() { }
    }

    // A job over one child whose group is reported gone or active as set; Terminate changes nothing.
    private sealed class FixedJob(IPanGlossChildProcess child, bool groupGone, bool queryFails = false)
        : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => new(child);
        public override void Terminate(PanGlossChildProcess process) { }

        internal override Task WaitForTerminatedDescendantsAsync(int processId, CancellationToken cancellationToken) =>
            queryFails ? throw new System.ComponentModel.Win32Exception(5, "job query failed")
            : groupGone ? Task.CompletedTask : Task.Delay(Timeout.Infinite, cancellationToken);

        public override void Dispose() { }
    }

    // The system reports the process gone once terminated, but the exit notification never reaches the waiter.
    private sealed class LaggingChild(bool exitsOnTerminate) : IPanGlossChildProcess
    {
        public bool Terminated { get; private set; }
        public int Id => 4245;
        public int ExitCode => 0;
        public bool HasExited => Terminated && exitsOnTerminate;
        public PanGlossMemoryKill? MemoryKill => null;
        public void Terminate() => Terminated = true;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }

    private sealed class LaggingJob(LaggingChild child) : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => new(child);
        public override void Terminate(PanGlossChildProcess process) => child.Terminate();
        public override void Dispose() { }
    }

    // Exits only when the test steps it, after the runner has already asked for the kill.
    private sealed class SteppedExitChild : IPanGlossChildProcess
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Exit() => _exit.TrySetResult();
        public int Id => 4246;
        public int ExitCode => 0;
        public bool HasExited => _exit.Task.IsCompleted;
        public PanGlossMemoryKill? MemoryKill => null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _exit.Task.WaitAsync(cancellationToken);
        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }

    private sealed class SteppedExitJob(SteppedExitChild child) : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => new(child);
        public override void Terminate(PanGlossChildProcess process) { }
        public override void Dispose() { }
    }

    private sealed class ExitedRootChild : IPanGlossChildProcess
    {
        public int Id => 4247;
        public int ExitCode => 0;
        public bool HasExited => true;
        public PanGlossMemoryKill? MemoryKill => null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }

    private sealed class StalledDrainJob(StalledDrainChild child) : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => new(child);
        public override void Terminate(PanGlossChildProcess process) => child.KillProcessTree();
        public override void Dispose() { }
    }

    // Exits on termination, while its output stream stalls and later faults on dispose.
    private sealed class StalledDrainChild(Exception? immediateFault = null) : IPanGlossChildProcess
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string> _stdout = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Id => 4248;
        public int ExitCode => 0;
        public bool HasExited => _exit.Task.IsCompleted;
        public PanGlossMemoryKill? MemoryKill => null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _exit.Task.WaitAsync(cancellationToken);
        public Task<string> ReadStandardOutputAsync() => _stdout.Task;
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree()
        {
            if (immediateFault is not null) _stdout.TrySetException(immediateFault);
            _exit.TrySetResult();
        }
        public void Dispose() => _stdout.TrySetException(new ObjectDisposedException("stdout"));
    }

    // Reads like a Windows Process whose handle was disposed before its exit was observed.
    private sealed class DisposedHandleChild : IPanGlossChildProcess
    {
        public int Id => 4244;
        public int ExitCode => 0;
        public bool HasExited => throw new InvalidOperationException("No process is associated with this object.");
        public PanGlossMemoryKill? MemoryKill => null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }

    // Its first wait throws; later waits finish once the child was terminated, unless it never exits.
    private sealed class ScriptedChild(bool failFirstWait) : IPanGlossChildProcess
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waits;

        public bool NeverExits { get; init; }
        public bool Terminated { get; private set; }
        public int Id => 4243;
        public int ExitCode => 0;
        public bool HasExited => _exited.Task.IsCompleted;
        public PanGlossMemoryKill? MemoryKill => null;

        public void Terminate()
        {
            Terminated = true;
            if (!NeverExits) _exited.TrySetResult();
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken) =>
            failFirstWait && Interlocked.Increment(ref _waits) == 1
                ? Task.FromException(new IOException("wait failed"))
                : _exited.Task.WaitAsync(cancellationToken);

        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }
}
