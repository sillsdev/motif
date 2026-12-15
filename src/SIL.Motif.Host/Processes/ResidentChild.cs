using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Processes;

/// <summary>A child that stays up between requests, such as <c>pangloss serve</c>.</summary>
internal sealed class ResidentChild : IDisposable
{
    private readonly PanGlossContainmentJob _job;
    private readonly PanGlossChildProcess _process;
    private readonly IDisposable _tracked;
    private readonly object _gate = new();
    private Task<bool>? _stop;

    internal ResidentChild(PanGlossContainmentJob job, PanGlossChildProcess process)
    {
        _job = job;
        _process = process;
        _tracked = PanGlossChildren.Track(process);
    }

    internal int Id => _process.Id;

    internal Stream Input => _process.InteractiveInput!;

    internal Stream Output => _process.InteractiveOutput!;

    internal Task<string> ReadStandardErrorAsync() => _process.ReadStandardErrorAsync();

    /// <summary>Completes when the root process has exited.</summary>
    internal Task Exited => _process.WaitForExitAsync(CancellationToken.None);

    /// <summary>What the memory ceiling did to the child, read after it exits.</summary>
    internal PanGlossMemoryKill? MemoryKill => _process.MemoryKill;

    /// <summary>Stops the child and its group, then waits up to <paramref name="grace"/> for the root to be gone; false when it outlived the wait. Repeated calls share one stop.</summary>
    internal Task<bool> StopAsync(TimeSpan grace)
    {
        lock (_gate) return _stop ??= StopCoreAsync(grace);
    }

    private async Task<bool> StopCoreAsync(TimeSpan grace)
    {
        _job.Terminate(_process);
        try
        {
            await Exited.WaitAsync(grace).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    public void Dispose()
    {
        _tracked.Dispose();
        _process.Dispose();
    }
}
