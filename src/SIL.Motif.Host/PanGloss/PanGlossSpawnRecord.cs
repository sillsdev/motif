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
    private readonly PanGlossInvocationStore.Frame _frame = PanGlossInvocationStore.Capture();
    private readonly string _label;
    private readonly string _subcommand;
    private bool _written;

    private PanGlossSpawnRecord(string label, string subcommand) { _label = label; _subcommand = subcommand; }

    /// <summary>Notes the command line and input digests of <paramref name="start"/> before the process starts.</summary>
    internal static PanGlossSpawnRecord Begin(string label, string subcommand, ProcessStartInfo start)
    {
        var record = new PanGlossSpawnRecord(label, subcommand);
        record._note.Started(start);
        record._note.Version = ParserExecutableIdentity.CachedVersion(start.FileName);
        return record;
    }

    /// <summary>The process ended with <paramref name="exitCode"/>.</summary>
    internal void Ended(int exitCode, string? detail = null) =>
        Write(exitCode == 0 ? "completed" : "refused", exitCode == 0 ? null : "failure", exitCode, detail);

    /// <summary>A resident process started; its later work is not recorded one by one.</summary>
    internal void Resident() => Write("completed", null, null, "resident process started; the words it answers are not recorded one by one");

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
        _frame.Append(_note.ToRecord(_label, _subcommand, status, stop, detail, null));
    }

    public void Dispose() => Write("incomplete", "failure", null, "the caller ended without reporting how the process stopped");
}
