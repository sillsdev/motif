using System;
using System.Threading;
using System.Threading.Tasks;

namespace SIL.Motif.Worker;

/// <summary>Waits until the worker has been inactive for its configured idle period.</summary>
public sealed class WorkerLifetime
{
    private readonly TimeProvider _clock;

    /// <summary>Creates a lifetime monitor using the system UTC clock when no clock is supplied.</summary>
    public WorkerLifetime(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    /// <summary>The clock every wait of this lifetime, and of the runner retiring on it, runs on.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>Completes when shutdown is requested or an idle period elapses.</summary>
    /// <param name="hasActiveWork">
    /// Answers "is there queued, running, or waiting work right now", freshly, each time it is called —
    /// callers must not cache the result across calls.
    /// </param>
    public async Task RunUntilIdleAsync(
        TimeSpan idleTimeout, Func<bool> hasActiveWork, CancellationToken shutdown)
    {
        if (idleTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        if (hasActiveWork is null)
            throw new ArgumentNullException(nameof(hasActiveWork));

        var idleSince = _clock.GetTimestamp();
        var wasBusy = hasActiveWork();
        while (!shutdown.IsCancellationRequested)
        {
            var now = _clock.GetTimestamp();
            if (hasActiveWork())
            {
                idleSince = now;
                wasBusy = true;
            }
            else if (wasBusy)
            {
                idleSince = now;
                wasBusy = false;
            }
            else if (_clock.GetElapsedTime(idleSince, now) >= idleTimeout)
            {
                return;
            }

            var remaining = idleTimeout - _clock.GetElapsedTime(idleSince, now);
            try { await Task.Delay(remaining, _clock, shutdown).ConfigureAwait(false); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
