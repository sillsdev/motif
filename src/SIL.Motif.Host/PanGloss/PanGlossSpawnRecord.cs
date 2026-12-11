using System.Diagnostics;
using SIL.Motif.Contract.Jobs;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Records a <c>pangloss</c> process some caller starts itself rather than through <see cref="PanGlossInvoker"/>: begin before the
/// start, then say how it ended. A record left unfinished is written as failed when the handle is disposed.
/// </summary>
internal sealed class PanGlossSpawnRecord : IDisposable
{
    private readonly PanGlossInvocationNote _note = new();
    private readonly PanGlossInvocationStore.Frame _frame;
    private readonly string _label;
    private readonly string _subcommand;
    private bool _written;
    private int? _processId;

    private PanGlossSpawnRecord(string label, string subcommand, PanGlossInvocationStore.Frame frame) { _label = label; _subcommand = subcommand; _frame = frame; }

    /// <summary>Notes the command line and input digests of <paramref name="start"/> before the process starts.</summary>
    internal static PanGlossSpawnRecord Begin(string label, string subcommand, ProcessStartInfo start,
        PanGlossInvocationStore.Frame? frame = null)
    {
        var record = new PanGlossSpawnRecord(label, subcommand, frame ?? PanGlossInvocationStore.Capture());
        record._note.Started(start);
        record._note.Version = ParserExecutableIdentity.CachedVersion(start.FileName);
        return record;
    }

    /// <summary>The process ended with <paramref name="exitCode"/>.</summary>
    internal void Ended(int exitCode, string? detail = null) =>
        Write(exitCode == 0 ? "completed" : "refused", exitCode == 0 ? null : "failure", exitCode, detail);

    /// <summary>A resident process started; its requests are recorded by <see cref="PanGlossServeRequestRecord"/> under <paramref name="processId"/>.</summary>
    internal void Resident(int processId)
    {
        _processId = processId;
        Write("completed", null, null, "resident process started; each request it answers is recorded as a serve-request with this process id");
    }

    /// <summary>The caller stopped the process.</summary>
    internal void Cancelled() => Write("cancelled", "cancelled", null, null);

    /// <summary>The wall-clock allowance ran out and the caller killed the process.</summary>
    internal void TimedOut() => Write("timed-out", "deadline", null, null);

    /// <summary>The process did not start.</summary>
    internal void NotStarted(string detail) => Write("unavailable", "failure", null, detail);

    private void Write(string status, string? stop, int? exitCode, string? detail)
    {
        if (_written) return;
        _written = true;
        _note.ExitCode = exitCode;
        _frame.Append(_note.ToRecord(_label, _subcommand, status, stop, detail, null) with { ServeProcessId = _processId });
    }

    public void Dispose() => Write("incomplete", "failure", null, "the caller ended without reporting how the process stopped");
}
