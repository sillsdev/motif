using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;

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
        if (cancellationToken.IsCancellationRequested) return new ProcessOutcome.Cancelled();
        PanGlossChildProcess process;
        try { process = Launch(spec.Describe(redirectInput: false)); }
        catch (Exception exception) when (IsStartFailure(exception))
        {
            return new ProcessOutcome.FailedToStart(exception.Message);
        }
        using (process)
        using (PanGlossChildren.Track(process))
        {
            Task? drained = null;
            Task<string>? output = null, error = null;
            using var deadline = new Deadline(job.Lane, spec.Deadline ?? Timeout.InfiniteTimeSpan, cancellationToken);
            try
            {
                spec.Started?.Invoke(process.Id);
                var clock = Stopwatch.StartNew();
                error = process.ReadStandardErrorAsync();
                output = process.ReadStandardOutputAsync();
                drained = Task.WhenAll(output, error);
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                if (spec.WaitForGroup)
                    await job.WaitForTerminatedDescendantsAsync(process.Id, deadline.Token).ConfigureAwait(false);
                if (spec.WaitForGroup)
                    await process.WaitForContainmentAsync(deadline.Token).ConfigureAwait(false);
                else job.LeaveDescendantsOnDispose();
                await drained.WaitAsync(deadline.Token).ConfigureAwait(false);
                var standardOutput = await output.ConfigureAwait(false);
                var standardError = await error.ConfigureAwait(false);
                if (process.ExitCode != 0 && process.MemoryKill is { } kill)
                    return new ProcessOutcome.MemoryKilled(kill, process.ExitCode);
                return new ProcessOutcome.Exited(process.ExitCode, process.TerminationSignal, standardOutput, standardError,
                    clock.Elapsed);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                if (await ConfirmGoneAsync(process, drained).ConfigureAwait(false) is { } reason)
                    return new ProcessOutcome.TerminationUnconfirmed(
                        $"Termination could not be confirmed after requesting cancellation ({reason}).");
                return cancellationToken.IsCancellationRequested
                    ? new ProcessOutcome.Cancelled()
                    : new ProcessOutcome.TimedOut(spec.Deadline!.Value)
                    {
                        StandardOutput = await PartialAsync(output).ConfigureAwait(false),
                        StandardError = await PartialAsync(error).ConfigureAwait(false),
                    };
            }
            catch (Exception failure)
            {
                // The child must not outlive this call, so a fault is rethrown only once the group is shown gone.
                if (await ConfirmGoneAsync(process, drained).ConfigureAwait(false) is { } reason)
                    return new ProcessOutcome.TerminationUnconfirmed(
                        $"Termination could not be confirmed after {failure.GetType().Name}: {failure.Message} ({reason})");
                ExceptionDispatchInfo.Capture(failure).Throw();
                throw;
            }
        }
    }

    // The group is gone by now, so the streams end; a stream that still does not is reported empty.
    private async Task<string> PartialAsync(Task<string>? stream)
    {
        if (stream is null) return string.Empty;
        using var wait = new Deadline(job.Lane, TimeSpan.FromSeconds(2));
        try { return await stream.WaitAsync(wait.Token).ConfigureAwait(false); }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    private async Task<string?> ConfirmGoneAsync(PanGlossChildProcess process, Task? drained)
    {
        try
        {
            await job.TerminateAndConfirmAsync(process, drained).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is OperationCanceledException or Win32Exception or IOException)
        {
            var step = exception.Data[PanGlossContainmentJob.TerminationStepDataKey] as string;
            return step is null ? $"{exception.GetType().Name}: {exception.Message}" : $"step={step}, {exception.GetType().Name}: {exception.Message}";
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
