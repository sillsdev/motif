using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// The turn to build one Trial's report, held across processes. Whoever wants the report while another process builds
/// it takes the turn after that process and reads what it stored. A process that dies gives the turn up.
/// </summary>
public static class TrialReportTurn
{
    /// <summary>Waits for the turn; null when <paramref name="limit"/> ran out first.</summary>
    /// <param name="storePath">The project's Motif store.</param>
    /// <param name="jobId">The Trial job.</param>
    /// <param name="limit">The longest wait, or null to wait until the turn is free.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <param name="onWait">Told once, when the turn is not free at once.</param>
    public static IDisposable? TryTake(string storePath, string jobId, TimeSpan? limit,
        CancellationToken cancellationToken = default, Action? onWait = null)
    {
        var turn = MachineScope.Lock(LockKind.TrialReport, storePath, jobId);
        var taken = false;
        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!(taken = turn.TryAcquire()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (limit is { } longest && System.Diagnostics.Stopwatch.GetElapsedTime(started) >= longest) break;
                onWait?.Invoke();
                onWait = null;
                cancellationToken.WaitHandle.WaitOne(AssessmentRunLock.RetryInterval);
            }
            return taken ? turn : null;
        }
        finally
        {
            if (!taken) turn.Dispose();
        }
    }
}
