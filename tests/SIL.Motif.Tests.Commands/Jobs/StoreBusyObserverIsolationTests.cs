using SIL.Motif.Commands;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>
/// The store-busy observer a test sets follows that test's own flow, so tests in different collections that run side by
/// side (#1508) cannot replace or clear one another's.
/// </summary>
public sealed class StoreBusyObserverIsolationTests
{
    [Fact]
    public async Task AnObserverSetInOneFlowSurvivesAnotherFlowSettingAndClearingItsOwn()
    {
        var firstSet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? seenByFirst = null;
        Action mine = () => { };

        var first = Task.Run(async () =>
        {
            using var observer = Contention.ObserveStoreBusy(mine);
            firstSet.SetResult();
            await secondDone.Task;
            seenByFirst = Contention.CurrentBusyObserver();
        });
        var second = Task.Run(async () =>
        {
            await firstSet.Task;
            using (Contention.ObserveStoreBusy(() => { })) { }
            secondDone.SetResult();
        });
        await Task.WhenAll(first, second);

        Assert.Same(mine, seenByFirst);
    }
}
