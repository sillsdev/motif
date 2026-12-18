using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Host.Processes;

/// <summary>A child that stays up between requests, such as <c>pangloss serve</c>.</summary>
internal sealed class ResidentChild : IDisposable
{
    private readonly PanGlossContainmentJob _job;
    private readonly PanGlossChildProcess _process;
    private readonly IDisposable _tracked;
    private readonly object _gate = new();
    private Task<bool>? _stop;
    private Task? _exited;
    private int _unconfirmed;
    private bool _disposed;
    private static readonly TimeSpan ContainmentWait = TimeSpan.FromSeconds(5);

    internal ResidentChild(PanGlossContainmentJob job, PanGlossChildProcess process)
    {
        _job = job;
        _process = process;
        _tracked = PanGlossChildren.Track(process);
    }

    internal int Id => _process.Id;

    /// <summary>The raw exit code; meaningful once <see cref="Exited"/> has completed.</summary>
    internal int ExitCode => _process.ExitCode;

    /// <summary>Whether the operating system reports the root process gone.</summary>
    internal bool HasExited => _process.HasExited;

    internal Stream Input => _process.InteractiveInput!;

    internal Stream Output => _process.InteractiveOutput!;

    internal Task<string> ReadStandardErrorAsync() => _process.ReadStandardErrorAsync();

    /// <summary>
    /// Completes when the root has exited and the rest of its group is shown gone, or the bounded confirmation ran out;
    /// <see cref="GroupConfirmedGone"/> tells which.
    /// </summary>
    internal Task Exited
    {
        get { lock (_gate) return _exited ??= StartExited(); }
    }

    /// <summary>False when a group member could not be shown gone after the root exited; read it after <see cref="Exited"/>.</summary>
    internal bool GroupConfirmedGone => Volatile.Read(ref _unconfirmed) == 0;

    // The confirmation keeps its own budget, not the cleanup scope ambient when the session started.
    private Task StartExited()
    {
        using (PanGlossCleanupScope.Use(null)) return ExitedCoreAsync();
    }

    private async Task ExitedCoreAsync()
    {
        try
        {
            await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            using (var containment = new Deadline(_job.Lane, ContainmentWait))
                await _process.WaitForContainmentAsync(containment.Token).ConfigureAwait(false);
            // A survivor would hold a job-wide wait open forever, so the group is ended and confirmed within the budget.
            await _job.TerminateAndConfirmAsync(_process).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException
            or System.ComponentModel.Win32Exception or ObjectDisposedException)
        {
            Interlocked.Exchange(ref _unconfirmed, 1);
        }
    }

    /// <summary>What the memory ceiling did to the child, read after it exits.</summary>
    internal PanGlossMemoryKill? MemoryKill => _process.MemoryKill;

    /// <summary>Stops the child and its group, then waits up to <paramref name="grace"/> for the root and the group to be gone; false when either outlived the wait. Repeated calls share one stop.</summary>
    internal Task<bool> StopAsync(TimeSpan grace)
    {
        lock (_gate) return _stop ??= StopCoreAsync(grace);
    }

    private async Task<bool> StopCoreAsync(TimeSpan grace)
    {
        _job.Terminate(_process);
        using var deadline = new Deadline(_job.Lane, grace);
        try
        {
            await Exited.WaitAsync(deadline.Token).ConfigureAwait(false);
            return GroupConfirmedGone;
        }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>Sends an interrupt signal (<c>SIGINT</c> on Unix, <c>Ctrl+Break</c> on Windows) to the running child; returns false when already exited or disposed.</summary>
    internal bool Interrupt()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            try
            {
                if (_process.HasExited) return false;
                return _job.Interrupt(_process);
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException
                or System.ComponentModel.Win32Exception or IOException)
            {
                return false;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _tracked.Dispose();
        _process.Dispose();
    }
}
