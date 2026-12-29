using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A wait for a parser slot that names no limit of its own still ends.</summary>
public sealed class SlotWaitLimitTests : IDisposable
{
    private readonly SteppedWaitLane _lane = new();
    private readonly string _slot = "Local\\MotifSlotLimitTests-" + Guid.NewGuid().ToString("N");
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        _release.TrySetResult();
        _lane.Dispose();
    }

    [Fact]
    public async Task ACommandsWaitEndsAfterThirtyMinutesAndNamesTheHolder()
    {
        using var holder = await HoldAsync();
        using var queue = SteppedQueue();
        var run = Run(queue, "check");
        await Wait.Bound(_waiting.Task, "the run to wait for the slot");

        _lane.Advance(TimeSpan.FromMinutes(29));
        await _lane.LookedAgainAsync(run);
        Assert.False(run.IsCompleted);
        _lane.Advance(TimeSpan.FromMinutes(2));

        var busy = await Assert.ThrowsAsync<PanGlossSlotsBusyException>(() => Wait.Bound(run, "the wait to end"));
        Assert.Contains($"pid {Environment.ProcessId}", busy.Message);
        Assert.Contains("Retry when it finishes.", busy.Message);
        Assert.DoesNotContain("--wait-timeout-ms", busy.Message);
    }

    [Fact]
    public async Task ACallersOwnLimitCountsItsWaitingAndNotTheParsingBeforeIt()
    {
        using var queue = SteppedQueue();
        using var limit = PanGlossSlotWait.Begin("trial before-assess", "/work/a.fwdata", TimeSpan.FromMinutes(90));
        await Wait.Bound(queue.RunAsync("first side", (_, _) =>
        {
            _lane.Advance(TimeSpan.FromMinutes(120));
            return Task.FromResult(1);
        }, CancellationToken.None), "the first side to parse for longer than the limit");
        using var holder = await HoldAsync();

        var run = Run(queue, "second side");
        await Wait.Bound(_waiting.Task, "the second side to wait for the slot");
        _lane.Advance(TimeSpan.FromMinutes(89));
        await _lane.LookedAgainAsync(run);
        Assert.False(run.IsCompleted);
        _lane.Advance(TimeSpan.FromMinutes(2));

        var busy = await Assert.ThrowsAsync<PanGlossSlotsBusyException>(() => Wait.Bound(run, "the wait to end"));
        Assert.Contains("raise --wait-timeout-ms", busy.Message);
    }

    [Fact]
    public async Task AnMcpCallsWaitEndsAfterTwoMinutesAndSaysNothingIsWrong()
    {
        using var holder = await HoldAsync();
        using var queue = SteppedQueue();
        Task<int> run;
        using (PanGlossSlotWait.WaitAsMcpCall())
            run = Run(queue, "check");
        await Wait.Bound(_waiting.Task, "the run to wait for the slot");

        _lane.Advance(TimeSpan.FromSeconds(121));

        var busy = await Assert.ThrowsAsync<PanGlossSlotsBusyException>(() => Wait.Bound(run, "the wait to end"));
        Assert.Contains("Nothing is wrong: the parser is in use. Try again later.", busy.Message);
    }

    [Fact]
    public async Task AJobsWaitOutlastsTheCommandLimitAndEndsAfterSixHours()
    {
        using var holder = await HoldAsync();
        using var queue = SteppedQueue();
        Task<int> run;
        using (PanGlossSlotWait.WaitAsJob())
            run = Run(queue, "parsimony");
        await Wait.Bound(_waiting.Task, "the run to wait for the slot");

        _lane.Advance(TimeSpan.FromMinutes(359));
        await _lane.LookedAgainAsync(run);
        Assert.False(run.IsCompleted);
        _lane.Advance(TimeSpan.FromMinutes(2));

        await Assert.ThrowsAsync<PanGlossSlotsBusyException>(() => Wait.Bound(run, "the wait to end"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnMcpCallsTrialWaitsAsTheCallDoes(bool relabelledByItsScreen)
    {
        using var holder = await HoldAsync();
        using var queue = SteppedQueue();
        Task<int> run;
        using (PanGlossSlotWait.WaitAsMcpCall())
        using (PanGlossSlotWait.Begin("trial before-assess", "/work/a.fwdata"))
        using (relabelledByItsScreen
                   ? PanGlossSlotWait.BeginPreservingDeadline("affected screen", "/work/a.fwdata") : null)
            run = Run(queue, "assess:batch");
        await Wait.Bound(_waiting.Task, "the run to wait for the slot");

        _lane.Advance(TimeSpan.FromSeconds(121));

        var busy = await Assert.ThrowsAsync<PanGlossSlotsBusyException>(() => Wait.Bound(run, "the wait to end"));
        Assert.Contains("Try again later.", busy.Message);
    }

    private Task<int> Run(MachinePanGlossQueue queue, string owner) =>
        queue.RunAsync(owner, (_, _) => Task.FromResult(1), CancellationToken.None);

    private MachinePanGlossQueue SteppedQueue()
    {
        using var lane = TimingLanes.Use(_lane);
        var queue = new MachinePanGlossQueue([_slot]);
        queue.SlotWaitStarted = _ => _waiting.TrySetResult();
        return queue;
    }

    private async Task<MachinePanGlossQueue> HoldAsync()
    {
        var holder = new MachinePanGlossQueue([_slot]);
        _ = holder.RunAsync("holder", async (_, _) =>
        {
            _held.SetResult();
            await _release.Task;
            return 0;
        }, CancellationToken.None);
        await Wait.Bound(_held.Task, "the other run to hold the slot");
        return holder;
    }
}
