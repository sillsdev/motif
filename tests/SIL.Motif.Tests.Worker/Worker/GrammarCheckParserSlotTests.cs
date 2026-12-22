using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>The grammar check's time limit runs from when its parser run has a slot, not while it queues for one.</summary>
public sealed class GrammarCheckParserSlotTests : IDisposable
{
    private static readonly TimeSpan PastTheLimit = PanGlossInvoker.DefaultWallClockCap + TimeSpan.FromSeconds(1);

    private readonly string _root = MachineScope.UniqueScratch("motif-check-slot-");
    private readonly SteppedLane _lane = new(DateTimeOffset.UnixEpoch);
    private readonly string _slot = "Local\\MotifCheckSlotTests-" + Guid.NewGuid().ToString("N");
    private readonly TaskCompletionSource _releaseSlot = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _slotHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public GrammarCheckParserSlotTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _releaseSlot.TrySetResult();
        _lane.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ACheckGrantedASlotAfterMoreThanTheLimitStillRunsAndReports()
    {
        using var holder = await HoldTheSlotAsync();
        // The queue polls on the real clock; only the caller's time limits are on the stepped one.
        using var queue = new MachinePanGlossQueue([_slot]);
        var waiting = Signal();
        queue.SlotWaitStarted = _ => waiting.TrySetResult();
        using var steppedTime = TimingLanes.Use(_lane);
        var check = CheckAsync(queue, CancellationToken.None);
        await Wait.Bound(waiting.Task, "the check to wait for a parser slot");

        _lane.Advance(PastTheLimit);
        _releaseSlot.SetResult();
        var (candidate, result) = await Wait.Bound(check, "the check to report");

        Assert.NotNull(candidate);
        Assert.True(result.Checked, result.NotCheckedReason);
    }

    [Fact]
    public async Task ACheckThatOverrunsTheLimitWhileItHoldsASlotIsStopped()
    {
        var started = Path.Combine(_root, "started");
        FakeParser.Behave(_root, new { startedPath = started, holdUntilPath = Path.Combine(_root, "never") });
        using var steppedTime = TimingLanes.Use(_lane);
        using var queue = new MachinePanGlossQueue([_slot]);
        var check = CheckAsync(queue, CancellationToken.None);
        await Wait.UntilAsync(() => File.Exists(started) || check.IsCompleted, "the check's parser run to start");

        _lane.Advance(PastTheLimit);
        var (candidate, result) = await Wait.Bound(check, "the overrunning check to be stopped");

        Assert.Null(candidate);
        Assert.False(result.Checked);
        Assert.Contains("did not finish within 10 minutes", result.NotCheckedReason, StringComparison.Ordinal);
        Assert.Contains("not the wait for one", result.NotCheckedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AJobCancelEndsTheWaitForASlot()
    {
        using var holder = await HoldTheSlotAsync();
        using var queue = new MachinePanGlossQueue([_slot]);
        var waiting = Signal();
        queue.SlotWaitStarted = _ => waiting.TrySetResult();
        using var cancel = new CancellationTokenSource();
        var check = CheckAsync(queue, cancel.Token);
        await Wait.Bound(waiting.Task, "the check to wait for a parser slot");

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait.Bound(check, "the cancelled wait to end"));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Called before any stepped lane is installed, so the holder's own run stays on the real clock.
    private async Task<MachinePanGlossQueue> HoldTheSlotAsync()
    {
        var holder = new MachinePanGlossQueue([_slot]);
        _ = holder.RunAsync("holder", async (_, _) =>
        {
            _slotHeld.SetResult();
            await _releaseSlot.Task;
            return 0;
        }, CancellationToken.None);
        await Wait.Bound(_slotHeld.Task, "the other run to hold the parser slot");
        return holder;
    }

    private async Task<(GrammarCheckResponse? Candidate, DroppedGrammar Result)> CheckAsync(
        MachinePanGlossQueue queue, CancellationToken cancellationToken)
    {
        var candidate = Path.Combine(_root, "candidate.fwdata");
        var baseline = Path.Combine(_root, "baseline.fwdata");
        File.WriteAllText(candidate, "<languageproject />");
        File.WriteAllText(baseline, "<languageproject />");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "check.db"),
            new ProjectLocator(baseline, "baseline"), MotifSchema.CurrentSchema, new Version(1, 0));
        var token = new BaselineToken("check", "sha256:" + new string('a', 64), "1", "2026-08-29T00:00:00Z",
            "sha256:" + new string('b', 64));
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, []);
        using var invoker = new PanGlossInvoker(FakeParser.ExecutablePath, queue);
        return await DroppedGrammarCheck.CheckAsync(
            (path, name, wait, stage) => TrialGrammarCheck.RunAsync(invoker, "trial-grammar:test",
                StoredAnalysisComparison.Budget, path, name, stage, wait),
            database, token, baseline, candidate, "project", proposal, null, cancellationToken);
    }
}
