using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A cancelled grammar check says who cancelled it, so a Trial's "not checked" reason is actionable.</summary>
public sealed class GrammarCheckCancellationTests
{
    private sealed class CancellingInvoker(bool honourToken) : IPanGlossInvoker
    {
        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken,
            TimeSpan? wallClockCap = null)
        {
            if (honourToken)
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                catch (OperationCanceledException) { }
            return new PanGlossOutcome.Cancelled();
        }
    }

    private static Task<(SIL.Motif.Contract.Responses.GrammarCheckResponse? Candidate, SIL.Motif.Contract.Responses.DroppedGrammar Result)>
        Check(IPanGlossInvoker invoker, CancellationToken token) =>
        DroppedGrammarCheck.CheckAsync(
            (path, name, wait, stage) => TrialGrammarCheck.RunAsync(invoker, "label", StoredAnalysisComparison.Budget, path, name, stage, wait),
            null!, null!, "baseline.fwdata", "candidate.fwdata", "project", null!, null, token);

    [Fact]
    public async Task ACheckCancelledByTheParserQueueClosingNamesTheQueueNotATimeLimit()
    {
        var (_, result) = await Check(new CancellingInvoker(honourToken: false), CancellationToken.None);

        Assert.False(result.Checked);
        Assert.Contains("parser queue closing", result.NotCheckedReason, StringComparison.Ordinal);
        Assert.Contains("worker was stopping or restarting", result.NotCheckedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStageTimeoutReportsSlotWaitAndActiveRunSplit()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var steppedTime = TimingLanes.Use(lane);

        var (_, stopped) = await StageBound.RunAsync<int>("grammar check", _ =>
        {
            lane.Advance(TimeSpan.FromSeconds(5));
            PanGlossSlotWait.CurrentWaitObserver?.Invoke(true);
            lane.Advance(TimeSpan.FromSeconds(45));
            PanGlossSlotWait.CurrentWaitObserver?.Invoke(false);
            lane.Advance(TimeSpan.FromSeconds(20));
            return Task.FromException<int>(new TimeoutException("did not finish."));
        }, CancellationToken.None);

        Assert.NotNull(stopped);
        Assert.Contains("Waited 45 s for a parser slot, ran 25 s.", stopped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStageCancelledWhileWaitingReportsSlotWaitAndActiveRunSplit()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var steppedTime = TimingLanes.Use(lane);

        var (_, stopped) = await StageBound.RunAsync<int>("grammar check", _ =>
        {
            lane.Advance(TimeSpan.FromSeconds(3));
            PanGlossSlotWait.CurrentWaitObserver?.Invoke(true);
            lane.Advance(TimeSpan.FromSeconds(90));
            return Task.FromException<int>(new OperationCanceledException());
        }, CancellationToken.None);

        Assert.NotNull(stopped);
        Assert.Contains("parser queue closing", stopped, StringComparison.Ordinal);
        Assert.Contains("Waited 90 s for a parser slot, ran 3 s.", stopped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AJobCancelStopsTheCheckInsteadOfRecordingAnUncheckedGrammar()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Check(new CancellingInvoker(honourToken: true), cancel.Token));
    }
}
