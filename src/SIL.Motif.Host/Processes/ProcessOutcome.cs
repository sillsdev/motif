using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Processes;

/// <summary>
/// How a child ended. TimedOut, Cancelled and MemoryKilled are reported only once the root process and every group
/// member are gone; when that cannot be shown the outcome is TerminationUnconfirmed.
/// </summary>
internal abstract record ProcessOutcome
{
    private protected ProcessOutcome() { }

    /// <summary>The child ran to its own end; the exit code is raw, its meaning belongs to the caller.</summary>
    internal sealed record Exited(int ExitCode, int? Signal, string StandardOutput, string StandardError, TimeSpan Elapsed)
        : ProcessOutcome;

    internal sealed record TimedOut(TimeSpan Deadline) : ProcessOutcome;

    internal sealed record Cancelled : ProcessOutcome;

    /// <summary>The memory ceiling stopped the child.</summary>
    internal sealed record MemoryKilled(PanGlossMemoryKill Kill, int ExitCode) : ProcessOutcome;

    internal sealed record FailedToStart(string Message) : ProcessOutcome;

    /// <summary>A stop was requested and the group was still not shown to be gone.</summary>
    internal sealed record TerminationUnconfirmed(string Message) : ProcessOutcome;
}
