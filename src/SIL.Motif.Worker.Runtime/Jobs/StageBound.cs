using System.Globalization;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Worker.Jobs;

/// <summary>Runs one parser stage of a job and says why it stopped when the job did not ask it to.</summary>
/// <remarks>
/// The stage adds no time limit of its own: the parser run's limit starts when the run has a parser slot, so a wait for
/// one ends only when the job is cancelled or the parser queue closes.
/// </remarks>
internal static class StageBound
{
    /// <summary>Runs one parser stage; a stop the job did not ask for is reported, not thrown.</summary>
    /// <returns>The stage's value, or why it did not finish.</returns>
    internal static async Task<(T? Value, string? Stopped)> RunAsync<T>(string stage,
        Func<CancellationToken, Task<T>> run, CancellationToken cancellationToken, string subject = "Trial")
    {
        using var budget = new PausableBudget(Timeout.InfiniteTimeSpan, lane: TimingLanes.Current);
        using var waitScope = budget.CreateWaitScope();
        using var observeWaits = PanGlossSlotWait.ObserveAdmissionWaits(waitScope.Observe);
        try
        {
            return (await run(cancellationToken).ConfigureAwait(false), null);
        }
        catch (TimeoutException exception)
        {
            return (default, $"The {stage} was stopped: {exception.Message} That limit counts time holding a parser slot, " +
                $"not the wait for one. {FormatWaitRunSplit(budget.WaitElapsed, budget.ActiveElapsed)} " +
                $"Words this {subject} parsed are unaffected.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (default, $"The {stage} was cancelled by the parser queue closing, not by a job cancel or a time limit, " +
                $"so the worker was stopping or restarting. {FormatWaitRunSplit(budget.WaitElapsed, budget.ActiveElapsed)} " +
                $"Words this {subject} parsed are unaffected.");
        }
    }

    private static string FormatWaitRunSplit(TimeSpan waited, TimeSpan active) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Waited {waited.TotalSeconds:0.###} s for a parser slot, ran {active.TotalSeconds:0.###} s.");
}
