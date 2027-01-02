using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Records one request a resident <c>serve</c> process answered (a word to parse, forms to generate, a pattern to match), in the
/// same store and shape as a process run: label <c>warm-&lt;op&gt;</c>, subcommand <c>serve-request</c>, the process's argv, one input
/// (<c>request:&lt;op&gt;</c>, the request line's size and SHA-256, never its payload), wall seconds, status, stop reason, and the
/// <see cref="PanGlossInvocation.ServeProcessId"/> of the process that answered. Begin on the caller's flow, end when the reply is read.
/// The write is off the request path: the record is queued and a background writer appends every queued record of a scope in one
/// file rewrite, so a request pays for a hash and a queue push only.
/// </summary>
internal sealed class PanGlossServeRequestRecord
{
    private readonly PanGlossInvocationStore.Frame _frame;
    private readonly string _label;
    private readonly string _startedUtc = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly string[] _argv;
    private readonly string? _version;
    private readonly int _processId;
    private PanGlossInvocationInput? _input;

    private PanGlossServeRequestRecord(PanGlossInvocationStore.Frame frame, string label, string[] argv, string? version, int processId)
    {
        _frame = frame; _label = label; _argv = argv; _version = version; _processId = processId;
    }

    /// <summary>Starts a record for a request of <paramref name="label"/>; call <see cref="Sent"/> once the line is built.</summary>
    internal static PanGlossServeRequestRecord Begin(PanGlossInvocationStore.Frame frame, string label, string[] argv, string? version, int processId) =>
        new(frame, label, argv, version, processId);

    /// <summary>Notes the size and digest of the request line that was sent.</summary>
    internal void Sent(byte[] lineBytes) =>
        _input = new PanGlossInvocationInput("request:" + _label["warm-".Length..], lineBytes.Length,
            "sha256:" + Convert.ToHexStringLower(SHA256.HashData(lineBytes)));

    /// <summary>The record outcome for a request that threw: a cancellation is <c>cancelled</c>, anything else <c>failed</c>.</summary>
    internal static (string Status, string? Stop, string? Detail) OutcomeOf(Exception exception) =>
        exception is OperationCanceledException
            ? ("cancelled", "cancelled", null)
            : ("failed", "failure", exception.GetType().Name + ": " + exception.Message);

    /// <summary>Queues the finished record.</summary>
    internal void End(string status, string? stop, string? detail)
    {
        if (detail is { Length: > 500 }) detail = detail[..500] + "...";
        PanGlossServeRequestWriter.Enqueue(_frame, new PanGlossInvocation(0, _label, "serve-request", _argv,
            MachineScope.CurrentDirectory, _input is null ? [] : [_input], _version, _startedUtc,
            Math.Round(_clock.Elapsed.TotalSeconds, 6), null, status, stop, detail, null, _processId));
    }
}

/// <summary>Appends queued serve-request records to the store in batches, off the request path.</summary>
internal static class PanGlossServeRequestWriter
{
    private static readonly ConcurrentQueue<(PanGlossInvocationStore.Frame Frame, PanGlossInvocation Record)> Pending = new();
    private static readonly object Gate = new();
    private static int _scheduled;

    static PanGlossServeRequestWriter() => AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush(FlushWait, exiting: true);

    internal static void Enqueue(PanGlossInvocationStore.Frame frame, PanGlossInvocation record)
    {
        if (frame.IsSuppressed) return;
        Pending.Enqueue((frame, record));
        if (Interlocked.Exchange(ref _scheduled, 1) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(_ => { Interlocked.Exchange(ref _scheduled, 0); Flush(); }, null);
    }

    /// <summary>Writes every queued record now; a pool calls it when it is disposed so a short-lived process loses none.</summary>
    internal static void Flush() => Flush(FlushWait);

    /// <summary>The longest a flush waits for a write already in progress; disposing a pool or exiting never hangs longer.</summary>
    internal static readonly TimeSpan FlushWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Writes every queued record now, waiting at most <paramref name="wait"/> for a write already in progress (each write
    /// itself waits at most 5 s for the file lock; once the gate is held, the remaining scope groups stop at <paramref name="wait"/>
    /// in total). A live process keeps the unwritten records queued, traces <c>pangloss-invocations.flush-timeout</c> and schedules
    /// another flush. When <paramref name="exiting"/> nothing can retry, so the unwritten records are counted as dropped instead.
    /// </summary>
    internal static void Flush(TimeSpan wait, bool exiting = false)
    {
        var deadline = Stopwatch.StartNew();
        if (!Monitor.TryEnter(Gate, wait))
        {
            Trace.TraceWarning("pangloss-invocations.flush-timeout: a serve-request flush gave up after {0} seconds; {1} record(s) still queued",
                wait.TotalSeconds, Pending.Count);
            if (exiting) DropQueued(); else Rearm();
            return;
        }
        try
        {
            var batch = new List<(PanGlossInvocationStore.Frame Frame, PanGlossInvocation Record)>();
            while (Pending.TryDequeue(out var item)) batch.Add(item);
            var groups = batch.GroupBy(item => item.Frame.Key).ToList();
            for (var i = 0; i < groups.Count; i++)
            {
                if (i > 0 && deadline.Elapsed >= wait)
                {
                    // Stuck scopes would otherwise hold the gate for groups x 5 s; hand the rest back for the next flush.
                    var rest = groups.Skip(i).SelectMany(group => group).ToList();
                    Trace.TraceWarning("pangloss-invocations.flush-timeout: a serve-request flush stopped after {0} seconds with the gate held; {1} record(s) {2}",
                        wait.TotalSeconds, rest.Count, exiting ? "dropped" : "still queued");
                    foreach (var item in rest) Pending.Enqueue(item);
                    if (exiting) DropQueued(); else Rearm();
                    return;
                }
                groups[i].First().Frame.AppendRange(groups[i].Select(item => item.Record).ToList());
            }
        }
        finally { Monitor.Exit(Gate); }
    }

    private static void DropQueued()
    {
        var lost = new List<(PanGlossInvocationStore.Frame Frame, PanGlossInvocation Record)>();
        while (Pending.TryDequeue(out var item)) lost.Add(item);
        foreach (var group in lost.GroupBy(item => item.Frame.Key))
            group.First().Frame.CountUnwritten(group.Count(), "the process was exiting and the flush could not finish");
    }

    /// <summary>Schedules one more flush shortly, so a live process retries records a bounded flush handed back.</summary>
    internal static int Rearms;

    private static void Rearm()
    {
        Interlocked.Increment(ref Rearms);
        if (Interlocked.Exchange(ref _scheduled, 1) != 0) return;
        var delay = RetryDelay.Value ?? TimeSpan.FromSeconds(1);
        RealLane.Instance.After(delay, () => { Interlocked.Exchange(ref _scheduled, 0); Flush(); });
    }

    /// <summary>How long to wait before retrying; read where the retry is requested, since the timer runs outside the caller's flow.</summary>
    internal static readonly TestHook<TimeSpan?> RetryDelay = new();
}
