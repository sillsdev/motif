using SIL.Motif.Host.Platform;
using System.Diagnostics;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Host.PanGloss;

/// <summary>Describes the limits and process-tree controls applied to one PanGloss invocation.</summary>
public sealed record PanGlossContainmentReport(
    int? CpuRateBasisPoints,
    ulong? MemoryLimitBytes,
    bool AggregateMemoryLimit,
    string Cpu,
    string Memory,
    string ProcessTree,
    IReadOnlyList<string> Limitations);

/// <summary>Owns the operating-system controls for one admitted PanGloss job.</summary>
public abstract class PanGlossContainmentJob : IDisposable
{
    protected PanGlossContainmentJob(PanGlossContainmentReport report) => Report = report;

    /// <summary>How this invocation is limited and what its process-tree controls can guarantee.</summary>
    public PanGlossContainmentReport Report { get; protected set; }

    /// <summary>Starts a process under this job's platform-specific containment controls.</summary>
    public abstract PanGlossChildProcess Start(ProcessStartInfo startInfo);

    /// <summary>Stops the process and the descendants covered by this job's controls.</summary>
    public abstract void Terminate(PanGlossChildProcess process);

    /// <summary>Sends a soft interrupt signal (<c>SIGINT</c> on Unix, <c>Ctrl+Break</c> on Windows) to <paramref name="process"/>.</summary>
    internal virtual bool Interrupt(PanGlossChildProcess process) => false;

    /// <summary>Where this job's deadlines run; a test steps its own lane.</summary>
    internal ITimingLane Lane { get; set; } = TimingLanes.Current;

    /// <summary>How long the runner waits for a kill it just issued to show; it does not depend on the waiter's own deadline.</summary>
    internal TimeSpan KillConfirmBudget { get; set; } = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan PostKillGrace = TimeSpan.FromSeconds(1);

    internal const string TerminationStepDataKey = "MotifTerminationStep";

    private readonly List<(PanGlossChildProcess Process, int Id)> _started = [];

    /// <summary>Records a process this job started, so the queue can prove none still runs before it reports the job finished.</summary>
    internal void Remember(PanGlossChildProcess process)
    {
        lock (_started) _started.Add((process, process.Id));
    }

    /// <summary>Stops and waits out every remembered process still running, so a cancel that skipped its own wait cannot outrun the exit.</summary>
    /// <exception cref="ParserTerminationUnconfirmedException">A process outlived the bounded wait.</exception>
    internal async Task ConfirmNoneRunningAsync()
    {
        (PanGlossChildProcess Process, int Id)[] snapshot;
        lock (_started) snapshot = [.. _started];
        foreach (var (process, processId) in snapshot)
        {
            if (await IsGoneNowAsync(process, processId).ConfigureAwait(false)) continue;
            using var deadline = new Deadline(Lane, KillConfirmBudget);
            try
            {
                Terminate(process);
                await WaitForTerminatedDescendantsAsync(processId, deadline.Token)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or System.ComponentModel.Win32Exception)
            {
                // A spent budget is not proof of a survivor, so read the state before giving up.
                if (exception is OperationCanceledException && await IsGoneNowAsync(process, processId).ConfigureAwait(false)) continue;
                PanGlossCleanupScope.Current?.MarkUnconfirmed();
                throw new ParserTerminationUnconfirmedException(exception);
            }
        }
    }

    /// <summary>Reads, without waiting, whether the root and every member of its group are gone.</summary>
    private async Task<bool> IsGoneNowAsync(PanGlossChildProcess process, int processId)
    {
        // A disposed handle whose exit was never observed cannot say, so the group count decides.
        try { if (!process.HasExited) return false; }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException) { }
        try
        {
            await WaitForTerminatedDescendantsAsync(processId, new CancellationToken(canceled: true)).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException
            or System.ComponentModel.Win32Exception or ObjectDisposedException)
        {
            // A state that cannot be read is not proof of absence.
            return false;
        }
    }

    internal async Task TerminateAndConfirmAsync(PanGlossChildProcess process, Task? outputDrained = null)
    {
        var scope = PanGlossCleanupScope.Current;
        using var deadline = new Deadline(Lane, KillConfirmBudget);
        var step = "terminate";
        try
        {
            Terminate(process);
            step = "wait-exit";
            await process.WaitForExitAsync(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            step = "wait-descendants";
            await WaitForTerminatedDescendantsAsync(process.Id, deadline.Token)
                .WaitAsync(deadline.Token).ConfigureAwait(false);
            step = "stop-monitoring";
            await process.StopContainmentMonitoringAsync().WaitAsync(deadline.Token).ConfigureAwait(false);
            step = "confirm-exited";
            // A wait that returned is not proof: the caller reports Cancelled or TimedOut only for a process that is gone.
            if (!process.HasExited)
                throw new IOException($"The parser (pid {process.Id}) was still running after termination was requested.");
            if (outputDrained is not null)
            {
                step = "drain-output";
                await DrainBestEffortAsync(outputDrained, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
        {
            // The wait may have run out of budget after the process was already stopped.
            if (await IsGoneNowAsync(process, process.Id).ConfigureAwait(false))
            {
                using var grace = new Deadline(Lane, PostKillGrace);
                try
                {
                    step = "post-kill-stop-monitoring";
                    await process.StopContainmentMonitoringAsync().WaitAsync(grace.Token).ConfigureAwait(false);
                    if (outputDrained is not null)
                    {
                        step = "post-kill-drain-output";
                        await DrainBestEffortAsync(outputDrained, grace.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception graceException)
                {
                    graceException.Data[TerminationStepDataKey] = step;
                    scope?.MarkUnconfirmed();
                    throw;
                }
                return;
            }
            exception.Data[TerminationStepDataKey] = step;
            scope?.MarkUnconfirmed();
            throw;
        }
        catch (Exception exception)
        {
            exception.Data[TerminationStepDataKey] = step;
            scope?.MarkUnconfirmed();
            throw;
        }
    }

    // The root and every descendant are already gone; a stalled or faulted drain must not unconfirm termination.
    private static async Task DrainBestEffortAsync(Task outputDrained, CancellationToken cancellationToken)
    {
        try { await outputDrained.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !outputDrained.IsCompleted)
        {
            _ = ObserveFaultsAsync(outputDrained);
        }
        catch (Exception drainException) when (drainException is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private static async Task ObserveFaultsAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { }
    }

    internal virtual Task WaitForTerminatedDescendantsAsync(int processId, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>After this, disposing the job leaves processes that outlived their root alone.</summary>
    internal virtual void LeaveDescendantsOnDispose()
    {
    }

    /// <inheritdoc />
    public abstract void Dispose();
}

/// <summary>A parser process was still running after termination was requested and the bounded wait ended.</summary>
internal sealed class ParserTerminationUnconfirmedException(Exception inner)
    : IOException("Parser termination could not be confirmed after requesting cancellation.", inner);

/// <summary>One process started by a <see cref="PanGlossContainmentJob"/>.</summary>
public sealed class PanGlossChildProcess : IDisposable
{
    private readonly IPanGlossChildProcess _process;

    internal PanGlossChildProcess(IPanGlossChildProcess process) =>
        _process = process ?? throw new ArgumentNullException(nameof(process));

    /// <summary>The operating-system process identifier, which remains stable across an exec.</summary>
    public int Id => _process.Id;

    /// <summary>The diagnostic exit number, including 128 plus the signal for a Unix signal stop.</summary>
    public int ExitCode => _process.ExitCode;

    /// <summary>The Unix terminating signal; null for a normal exit or when the launcher cannot distinguish it.</summary>
    public int? TerminationSignal => _process.TerminationSignal;

    /// <summary>Waits for the process to exit, without changing its containment group.</summary>
    public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
        _process.WaitForExitAsync(cancellationToken);

    /// <summary>Reads all text written to standard output after the process exits.</summary>
    public Task<string> ReadStandardOutputAsync() => _process.ReadStandardOutputAsync();

    /// <summary>Reads all text written to standard error after the process exits.</summary>
    public Task<string> ReadStandardErrorAsync() => _process.ReadStandardErrorAsync();

    /// <summary>The pipe a resident parser reads requests from; null unless started with redirected standard input.</summary>
    public Stream? InteractiveInput => _process.InteractiveInput;

    /// <summary>The pipe a resident parser writes replies to; null unless started with redirected standard input.</summary>
    public Stream? InteractiveOutput => _process.InteractiveOutput;

    internal void KillProcessTree() => _process.KillProcessTree();

    /// <summary>Whether the operating system reports the root process gone, read fresh each time.</summary>
    internal bool HasExited => _process.HasExited;

    /// <summary>The memory stop that ended this process, once it has exited; null when none did.</summary>
    internal PanGlossMemoryKill? MemoryKill => _process.MemoryKill;

    internal Task WaitForContainmentAsync(CancellationToken cancellationToken) =>
        _process is UnixPanGlossChildProcess unixProcess
            ? unixProcess.WaitForContainmentAsync(cancellationToken)
            : Task.CompletedTask;

    internal Task StopContainmentMonitoringAsync() => _process is UnixPanGlossChildProcess unixProcess
        ? unixProcess.StopContainmentMonitoringAsync()
        : Task.CompletedTask;

    /// <inheritdoc />
    public void Dispose() => _process.Dispose();
}

internal interface IPanGlossChildProcess : IDisposable
{
    int Id { get; }
    int ExitCode { get; }
    /// <summary>The signal from native wait status, or null when absent or unavailable.</summary>
    int? TerminationSignal => null;
    Stream? InteractiveInput => null;
    Stream? InteractiveOutput => null;
    Task WaitForExitAsync(CancellationToken cancellationToken);
    Task<string> ReadStandardOutputAsync();
    Task<string> ReadStandardErrorAsync();
    void KillProcessTree();

    /// <summary>Whether the operating system reports the process gone, read fresh each time.</summary>
    bool HasExited { get; }

    /// <summary>What the memory ceiling did to this process, read after it exits; null when nothing.</summary>
    PanGlossMemoryKill? MemoryKill { get; }
}

internal static class PanGlossContainment
{
    /// <summary>A job held to the ceiling the environment asks for; throws when that setting is invalid.</summary>
    internal static PanGlossContainmentJob CreateJob() => CreateJob(PanGlossMemoryLimit.FromEnvironment());

    /// <summary>A job held to <paramref name="memoryLimitBytes"/>, or to no memory ceiling when null.</summary>
    internal static PanGlossContainmentJob CreateJob(ulong? memoryLimitBytes)
    {
        if (HostPlatform.IsWindows) return new WindowsCpuJob(memoryLimitBytes);
        if (HostPlatform.IsLinux) return new LinuxPanGlossJob(memoryLimitBytes);
        if (HostPlatform.IsMacOS) return new MacPanGlossJob(memoryLimitBytes);
        throw new PlatformNotSupportedException("PanGloss containment supports Windows, Linux and macOS.");
    }
}
