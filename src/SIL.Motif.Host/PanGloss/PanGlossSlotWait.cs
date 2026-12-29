using System.Globalization;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host.PanGloss;

/// <summary>Who is waiting for the parser, which decides how long the wait may last.</summary>
internal enum PanGlossWaiter { Command, McpCall, Job }

/// <summary>
/// What a caller tells the machine-wide slot queue about the work it queues on its behalf: the purpose and project
/// recorded for whoever waits behind it, and how long it will wait for the slots itself.
/// </summary>
public static class PanGlossSlotWait
{
    private static readonly AsyncLocal<Scope?> Ambient = new();

    /// <summary>What is left of a caller's limit on waiting, shared by every copy of its scope.</summary>
    internal sealed class SlotAllowance(TimeSpan limit)
    {
        private long _left = limit.Ticks;

        internal TimeSpan Left => TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _left)));

        internal void Spend(TimeSpan waited) => Interlocked.Add(ref _left, -waited.Ticks);
    }

    /// <summary>The caller's purpose and project, and the one allowance for all its slot waits.</summary>
    /// <remarks>A null purpose keeps each run's own label and adds only the project.</remarks>
    internal sealed record Scope(string? Purpose, string ProjectPath, TimeSpan? Timeout, SlotAllowance? Allowance = null);

    private static readonly AsyncLocal<PanGlossAdmissionLog?> AmbientLog = new();
    private static readonly AsyncLocal<Action<bool>?> AmbientWaitObserver = new();

    /// <summary>The log open in this async flow, or null when no caller records admissions.</summary>
    internal static PanGlossAdmissionLog? CurrentLog => AmbientLog.Value;

    /// <summary>The ambient admission-wait observer for this async flow, or null when none is set.</summary>
    internal static Action<bool>? CurrentWaitObserver { get => AmbientWaitObserver.Value; }

    /// <summary>
    /// Observes actual parser-slot waits for every queued PanGloss run in this async flow until disposed.
    /// Nested <see cref="Begin"/> calls keep this observer active.
    /// </summary>
    internal static IDisposable ObserveAdmissionWaits(Action<bool> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var previous = AmbientWaitObserver.Value;
        AmbientWaitObserver.Value = previous is null ? observer : waiting =>
        {
            Exception? first = null;
            try { previous(waiting); }
            catch (Exception exception) { first = exception; }
            observer(waiting);
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
        };
        return new RestoreWaitObserver(previous);
    }

    /// <summary>
    /// <see cref="Collect"/> for a command whose own word list is a normal run or less, so every batch of it starts in
    /// the small lane; null, so its batches queue as whole-corpus work, for a longer list or inside a caller's collection.
    /// </summary>
    internal static PanGlossAdmissionLog? CollectForWords(int words)
    {
        if (CurrentLog is not null || words > MaxWordsLimit.DefaultCount) return null;
        var log = Collect();
        log.SmallByList = true;
        return log;
    }

    /// <summary>
    /// Collects one entry per PanGloss run queued from this async flow until the returned log is disposed: how long each
    /// waited for a slot and how long it ran beside another job.
    /// </summary>
    public static PanGlossAdmissionLog Collect()
    {
        var log = new PanGlossAdmissionLog(AmbientLog.Value);
        AmbientLog.Value = log;
        return log;
    }

    internal static void Reinstate(PanGlossAdmissionLog? previous) => AmbientLog.Value = previous;

    internal static Scope? Current => Ambient.Value;

    /// <summary>How long a command on the command line, or an unattended run, waits for the parser.</summary>
    internal static readonly TimeSpan CommandPatience = TimeSpan.FromMinutes(30);

    /// <summary>The same for an MCP call, because its client gives up.</summary>
    internal static readonly TimeSpan McpPatience = TimeSpan.FromMinutes(2);

    /// <summary>The same for a job the background runner runs, and for a command's own Trial.</summary>
    internal static readonly TimeSpan JobPatience = TimeSpan.FromHours(6);

    private static readonly AsyncLocal<PanGlossWaiter> AmbientWaiter = new();

    /// <summary>Who waits for the parser in this async flow, whatever kind of work it waits for.</summary>
    internal static PanGlossWaiter Waiter => AmbientWaiter.Value;

    internal static TimeSpan Patience => PatienceOf(Waiter);

    internal static TimeSpan PatienceOf(PanGlossWaiter waiter) => waiter switch
    {
        PanGlossWaiter.McpCall => McpPatience,
        PanGlossWaiter.Job => JobPatience,
        _ => CommandPatience,
    };

    private static readonly AsyncLocal<Action<bool>?> AmbientGiveWayObserver = new();

    /// <summary>Told true when a run in this async flow gives its slot up, and false when it parses again.</summary>
    internal static Action<bool>? GiveWayObserver() => AmbientGiveWayObserver.Value;

    /// <summary>Observes every run in this async flow that gives way, beside any observer already there.</summary>
    internal static IDisposable ObserveGiveWay(Action<bool> observer)
    {
        var previous = AmbientGiveWayObserver.Value;
        AmbientGiveWayObserver.Value = previous is null ? observer : away =>
        {
            previous(away);
            observer(away);
        };
        return new RestoreGiveWayObserver(previous);
    }

    private static readonly AsyncLocal<bool> AmbientRejoining = new();

    /// <summary>Whether this flow waits to get back a slot it gave up.</summary>
    internal static bool IsRejoining => AmbientRejoining.Value;

    /// <summary>
    /// For the wait to get a slot back after giving way, until disposed: a job's patience whoever the caller is, and no
    /// limit of the caller's, so that having given way does not end the run.
    /// </summary>
    internal static IDisposable Rejoin()
    {
        var previous = Ambient.Value;
        var waiter = WaitAsJob();
        AmbientRejoining.Value = true;
        Ambient.Value = previous is null ? null : previous with { Allowance = null };
        return new RestoreRejoin(previous, waiter);
    }

    private sealed class RestoreRejoin(Scope? previous, IDisposable waiter) : IDisposable
    {
        public void Dispose()
        {
            Ambient.Value = previous;
            AmbientRejoining.Value = false;
            waiter.Dispose();
        }
    }

    private sealed class RestoreGiveWayObserver(Action<bool>? previous) : IDisposable
    {
        public void Dispose() => AmbientGiveWayObserver.Value = previous;
    }

    /// <summary>Gives waits begun in this async flow a job's patience until disposed.</summary>
    internal static IDisposable WaitAsJob() => WaitAs(PanGlossWaiter.Job);

    /// <summary>Gives waits begun in this async flow an MCP call's patience until disposed.</summary>
    internal static IDisposable WaitAsMcpCall() => WaitAs(PanGlossWaiter.McpCall);

    private static IDisposable WaitAs(PanGlossWaiter waiter)
    {
        var previous = AmbientWaiter.Value;
        AmbientWaiter.Value = waiter;
        return new RestoreWaiter(previous);
    }

    /// <summary>
    /// Labels every PanGloss run queued from this async flow until the returned scope is disposed.
    /// </summary>
    /// <param name="purpose">The verb or purpose to record, such as "trial before-assess".</param>
    /// <param name="projectPath">The project the work is for.</param>
    /// <param name="timeout">
    /// The longest to wait for the slots, adding up every slot wait in the scope and nothing else, or null to wait
    /// as long as the caller's patience.
    /// </param>
    public static IDisposable Begin(string purpose, string projectPath, TimeSpan? timeout = null)
    {
        var previous = Ambient.Value;
        Ambient.Value = new Scope(purpose, projectPath, timeout,
            timeout is { } limit ? new SlotAllowance(limit) : null);
        return new Restore(previous);
    }

    /// <summary>Labels queued runs while keeping any ambient slot-wait limit, and what is left of it.</summary>
    internal static IDisposable BeginPreservingDeadline(string purpose, string projectPath)
    {
        var previous = Ambient.Value;
        Ambient.Value = new Scope(purpose, projectPath, previous?.Timeout, previous?.Allowance);
        return new Restore(previous);
    }

    /// <summary>Labels queued runs unless a caller has already named its purpose, keeping any ambient limit.</summary>
    internal static IDisposable BeginUnlessLabelled(string purpose, string projectPath) =>
        Ambient.Value?.Purpose is null ? BeginPreservingDeadline(purpose, projectPath) : new Restore(Ambient.Value);

    /// <summary>Gives queued runs a project to record when no enclosing scope has one.</summary>
    internal static IDisposable NameProject(string projectPath)
    {
        var previous = Ambient.Value;
        Ambient.Value = previous ?? new Scope(null, projectPath, null);
        return new Restore(previous);
    }

    /// <summary>
    /// <see cref="BeginPreservingDeadline"/>, except that any ambient timeout starts again, so an earlier stage
    /// cannot use up a later stage's wait.
    /// </summary>
    internal static IDisposable BeginRenewingDeadline(string purpose, string projectPath) =>
        Ambient.Value?.Timeout is { } timeout
            ? Begin(purpose, projectPath, timeout)
            : BeginPreservingDeadline(purpose, projectPath);

    /// <summary>One line naming the holder of a slot set for <paramref name="projectPath"/>, or null when none is recorded.</summary>
    internal static string? DescribeProjectHolder(string projectPath, IReadOnlyList<string>? slotNames = null)
    {
        var slots = slotNames ?? MachinePanGlossQueue.GetDefaultSlotNames(MachineScope.SlotScope);
        foreach (var names in new[] { slots, [MachineScope.PanGlossSmallLane(slots)], [MachineScope.PanGlossDiagnosticLane(slots)] })
        {
            if (PanGlossSlotHolder.Read(PanGlossSlotHolder.PathFor(names)) is { ProjectPath.Length: > 0 } holder &&
                string.Equals(MachineScope.FullPath(holder.ProjectPath), MachineScope.FullPath(projectPath),
                    HostPaths.Comparison))
                return holder.Describe(DateTime.UtcNow);
        }
        return null;
    }

    /// <summary>One line naming whoever holds the slots now, or null when no live holder is recorded.</summary>
    public static string? DescribeCurrentHolder() =>
        DescribeHolder(MachinePanGlossQueue.GetDefaultSlotNames(MachineScope.SlotScope));

    /// <summary>One line naming whoever holds the given slot set, or null when no live holder is recorded.</summary>
    internal static string? DescribeHolder(IReadOnlyList<string> slotNames) =>
        PanGlossSlotHolder.ReadAny(PanGlossSlotHolder.PathsFor(slotNames))?.Describe(DateTime.UtcNow);

    private sealed class Restore(Scope? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }

    private sealed class RestoreWaiter(PanGlossWaiter previous) : IDisposable
    {
        public void Dispose() => AmbientWaiter.Value = previous;
    }

    private sealed class RestoreWaitObserver(Action<bool>? previous) : IDisposable
    {
        public void Dispose() => AmbientWaitObserver.Value = previous;
    }
}

/// <summary>
/// Decides when a waiter prints a line about the slot holder: after a delay, then when the holder changes and every few
/// minutes while it does not.
/// </summary>
internal sealed class SlotWaitReporter
{
    private readonly TimeSpan _delay;
    private readonly TimeSpan _repeat;
    private string? _lastKey;
    private TimeSpan _lastAt;

    /// <summary>The longest a waiter stays silent behind one holder.</summary>
    internal static readonly TimeSpan StillWaiting = TimeSpan.FromMinutes(3);

    internal SlotWaitReporter(TimeSpan delay, TimeSpan repeat)
    {
        _delay = delay;
        _repeat = repeat;
    }

    /// <summary>The line to print now, or null when nothing should be printed.</summary>
    internal string? Observe(TimeSpan waited, PanGlossSlotHolder? holder, DateTime nowUtc,
        PanGlossJobClass lane = PanGlossJobClass.Batch)
    {
        if (waited < _delay) return null;
        var key = holder is null ? "unknown"
            : string.Create(CultureInfo.InvariantCulture, $"{holder.Pid}/{holder.ProcessStartUtc.Ticks}");
        if (_lastKey is not null && waited - _lastAt < (key == _lastKey ? StillWaiting : _repeat)) return null;
        _lastKey = key;
        _lastAt = waited;
        return NoticeText(holder, nowUtc, lane, waited);
    }

    internal static string NoticeText(PanGlossSlotHolder? holder, DateTime nowUtc,
        PanGlossJobClass lane = PanGlossJobClass.Batch, TimeSpan? waited = null)
    {
        var prefix = lane switch
        {
            PanGlossJobClass.Small => "motif: waiting for the machine's small PanGloss parser lane",
            PanGlossJobClass.Diagnostic => "motif: waiting for the machine's diagnostic PanGloss parser lane",
            _ => "motif: waiting for the machine's PanGloss parser slots (whole-corpus lane)",
        };
        if (waited is not { } elapsed)
            return prefix + "; holder: " + (holder?.Describe(nowUtc) ?? UnknownHolder);
        var waitedSeconds = Math.Max(0, (long)elapsed.TotalSeconds);
        if (holder is null)
            return string.Create(CultureInfo.InvariantCulture,
                $"{prefix}; waited {waitedSeconds} s; holder: {UnknownHolder}");
        return string.Create(CultureInfo.InvariantCulture,
            $"{prefix}; waited {waitedSeconds} s (holder running {holder.HeldSeconds(nowUtc)} s); holder: {holder.DescribeIdentity()}");
    }

    internal const string UnknownHolder = "unknown holder (an older Motif, or not Motif)";
}

/// <summary>The caller's bounded wait for the machine's PanGloss slots ran out.</summary>
internal sealed class PanGlossSlotsBusyException(string message) : Exception(message)
{
    internal static string MessageFor(TimeSpan waited, PanGlossSlotHolder? holder, DateTime nowUtc, bool callerSetTheWait,
        PanGlossWaiter waiter) =>
        string.Create(CultureInfo.InvariantCulture,
            $"The machine's PanGloss parser slots stayed busy for {(long)waited.TotalMilliseconds} ms; holder: ") +
        (holder?.Describe(nowUtc) ?? SlotWaitReporter.UnknownHolder) +
        ". " + Advice(callerSetTheWait, waiter);

    /// <summary>What to tell someone whose wait for the parser ran out.</summary>
    internal static string Advice(bool callerSetTheWait, PanGlossWaiter waiter) =>
        callerSetTheWait ? "Retry when it finishes or raise --wait-timeout-ms."
        : waiter == PanGlossWaiter.McpCall ? "Nothing is wrong: the parser is in use. Try again later."
        : "Retry when it finishes.";
}
