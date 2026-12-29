using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// The turn to build one Trial's report, held across processes. Whoever wants the report while another process builds
/// it takes the turn after that process and reads what it stored. A process that dies gives the turn up.
/// </summary>
public static class TrialReportTurn
{
    /// <summary>Lets a test see that a caller found the turn taken.</summary>
    internal static readonly AsyncLocal<Action?> WaitingForTests = new();

    private static readonly TimeSpan Reminder = TimeSpan.FromMinutes(1);

    /// <summary>Waits for the turn; null when <paramref name="limit"/> ran out first.</summary>
    /// <param name="storePath">The project's Motif store.</param>
    /// <param name="jobId">The Trial job.</param>
    /// <param name="limit">The longest wait, or null to wait until the turn is free.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <param name="onWait">Told when the turn is not free at once, and about once a minute after that.</param>
    public static IDisposable? TryTake(string storePath, string jobId, TimeSpan? limit,
        CancellationToken cancellationToken = default, Action? onWait = null)
    {
        var turn = MachineScope.Lock(LockKind.TrialReport, storePath, jobId);
        var taken = false;
        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var told = TimeSpan.MinValue;
            while (!(taken = turn.TryAcquire()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var waited = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                if (limit is { } longest && waited >= longest) break;
                if (told == TimeSpan.MinValue || waited - told >= Reminder)
                {
                    told = waited;
                    onWait?.Invoke();
                    WaitingForTests.Value?.Invoke();
                }
                cancellationToken.WaitHandle.WaitOne(AssessmentRunLock.RetryInterval);
            }
            return taken ? turn : null;
        }
        finally
        {
            if (!taken) turn.Dispose();
        }
    }

    /// <summary>
    /// <see cref="TryTake"/> for a caller whose Trial has finished parsing: a lock file that cannot be used
    /// costs a second build at worst, so the caller is told and goes on without a turn.
    /// </summary>
    public static IDisposable? TryTakeOrGoOn(string storePath, string jobId, TimeSpan? limit, Action<Exception> onFailure,
        CancellationToken cancellationToken = default, Action? onWait = null)
    {
        try { return TryTake(storePath, jobId, limit, cancellationToken, onWait); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            onFailure(exception);
            return new NoTurn();
        }
    }

    private sealed class NoTurn : IDisposable
    {
        public void Dispose() { }
    }
}
