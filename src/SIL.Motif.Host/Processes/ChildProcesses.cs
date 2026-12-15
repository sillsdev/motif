using System.ComponentModel;
using System.Diagnostics;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Processes;

/// <summary>
/// Starts, contains, waits on, stops and reports the children of one admitted unit. Every child is remembered by
/// the unit, so the queue can prove none still runs before it reports the unit finished.
/// </summary>
internal sealed class ChildProcesses(PanGlossContainmentJob job)
{
    /// <summary>Runs the child to its end; the task completes only after the root, every group member and both streams are done.</summary>
    internal async Task<ProcessOutcome> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
    {
        PanGlossChildProcess process;
        try { process = Launch(spec.Describe(redirectInput: false)); }
        catch (Exception exception) when (IsStartFailure(exception))
        {
            return new ProcessOutcome.FailedToStart(exception.Message);
        }
        using (process)
        using (PanGlossChildren.Track(process))
        {
            spec.Started?.Invoke(process.Id);
            var clock = Stopwatch.StartNew();
            var error = process.ReadStandardErrorAsync();
            var output = process.ReadStandardOutputAsync();
            var drained = Task.WhenAll(output, error);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (spec.Deadline is { } allowance) deadline.CancelAfter(allowance);
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                await job.WaitForTerminatedDescendantsAsync(process.Id, deadline.Token).ConfigureAwait(false);
                await process.WaitForContainmentAsync(deadline.Token).ConfigureAwait(false);
                await drained.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { await job.TerminateAndConfirmAsync(process, drained).ConfigureAwait(false); }
                catch (Exception exception) when (exception is OperationCanceledException or Win32Exception or IOException)
                {
                    return new ProcessOutcome.TerminationUnconfirmed(
                        "Termination could not be confirmed after requesting cancellation.");
                }
                return cancellationToken.IsCancellationRequested
                    ? new ProcessOutcome.Cancelled()
                    : new ProcessOutcome.TimedOut(spec.Deadline!.Value);
            }
            var standardOutput = await output.ConfigureAwait(false);
            var standardError = await error.ConfigureAwait(false);
            if (process.ExitCode != 0 && process.MemoryKill is { } kill) return new ProcessOutcome.MemoryKilled(kill, process.ExitCode);
            return new ProcessOutcome.Exited(process.ExitCode, process.TerminationSignal, standardOutput, standardError,
                clock.Elapsed);
        }
    }

    /// <summary>Starts a resident child that talks over its input and output until it is stopped.</summary>
    /// <exception cref="ProcessStartFailedException">The child could not be started.</exception>
    internal ResidentChild Start(ProcessSpec spec)
    {
        try { return new ResidentChild(job, Launch(spec.Describe(redirectInput: true))); }
        catch (Exception exception) when (IsStartFailure(exception))
        {
            throw new ProcessStartFailedException(exception.Message, exception);
        }
    }

    private PanGlossChildProcess Launch(ProcessStartInfo startInfo)
    {
        var process = job.Start(startInfo);
        job.Remember(process);
        return process;
    }

    private static bool IsStartFailure(Exception exception) =>
        exception is Win32Exception or InvalidOperationException or ArgumentException or IOException
            or UnauthorizedAccessException;
}

/// <summary>A child could not be started.</summary>
internal sealed class ProcessStartFailedException(string message, Exception inner) : Exception(message, inner);
