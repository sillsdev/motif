using System.Globalization;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Processes;

namespace SIL.Motif.Host.PanGloss;

internal static class PanGlossProbe
{
    internal static async Task<PanGlossOutcome> RunAsync(string executable, string argument,
        PanGlossContainmentJob containment, TimeSpan cap, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var outcome = await new ChildProcesses(containment)
            .RunAsync(new ProcessSpec(executable, [argument]) { Deadline = cap }, cancellationToken).ConfigureAwait(false);
        switch (outcome)
        {
            case ProcessOutcome.FailedToStart failed:
                return new PanGlossOutcome.Unavailable($"could not start {argument}: {failed.Message}");
            case ProcessOutcome.TerminationUnconfirmed:
                return new PanGlossOutcome.Incomplete(
                    "Parser termination could not be confirmed after requesting cancellation.", string.Empty)
                { Cause = PanGlossIncompleteCause.Infrastructure };
            case ProcessOutcome.Cancelled:
                cancellationToken.ThrowIfCancellationRequested();
                throw new OperationCanceledException(cancellationToken);
            case ProcessOutcome.TimedOut:
                var seconds = cap.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                var unit = cap == TimeSpan.FromSeconds(1) ? "second" : "seconds";
                return new PanGlossOutcome.TimedOut(cap, $"{argument} did not finish within {seconds} {unit}.");
            case ProcessOutcome.MemoryKilled killed:
                return new PanGlossOutcome.MemoryLimit(killed.Kill) { Containment = containment.Report };
            case ProcessOutcome.Exited exited:
                return exited.ExitCode != 0 || exited.Signal is not null
                    ? new PanGlossOutcome.Refused(exited.ExitCode, exited.StandardError, exited.StandardOutput,
                        $"{argument} exited {exited.ExitCode}: {exited.StandardError.Trim()}")
                        { TerminationSignal = exited.Signal, Containment = containment.Report }
                    : new PanGlossOutcome.Completed(exited.StandardOutput, exited.StandardError, exited.Elapsed)
                        { Containment = containment.Report };
            default:
                throw new InvalidOperationException("Unhandled process outcome " + outcome.GetType().Name);
        }
    }

    internal static PanGlossOutcome? FatalFailure(PanGlossOutcome outcome) => outcome switch
    {
        PanGlossOutcome.MemoryLimit => outcome,
        PanGlossOutcome.Incomplete { Cause: PanGlossIncompleteCause.Infrastructure } => outcome,
        PanGlossOutcome.Refused { FailureCategory: JobFailureCategory.ParserKilled or JobFailureCategory.OutOfMemory }
            => outcome,
        _ => null,
    };
}
