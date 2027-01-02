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

    /// <summary>A resident process started; its requests are recorded by <see cref="PanGlossServeRequestRecord"/> under <paramref name="processId"/>.</summary>
    internal void Resident(int processId, string? detail = null)
    {
        _processId = processId;
        Write("completed", null, null, detail ?? "resident process started; each request it answers is recorded as a serve-request with this process id");
    }

    /// <summary>A resident process timed out while loading and was stopped.</summary>
    internal void LoadTimedOut(int processId, string detail)
    {
        _processId = processId;
        Write("timed-out", "deadline", null, detail);
    }

    /// <summary>A resident process started but failed before becoming ready.</summary>
    internal void LoadFailed(int processId, string detail)
    {
        _processId = processId;
        Write("unavailable", "failure", null, detail);
    }

    /// <summary>A resident process start was abandoned because the session was retired.</summary>
    internal void Cancelled(int processId, string detail)
    {
        _processId = processId;
        Write("cancelled", "cancelled", null, detail);
    }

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
