using System.Globalization;
using System.Runtime;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.Output;

namespace SIL.Motif.Host;

/// <summary>
/// What a Motif process may use for its own work: <see cref="DefaultBudgetBytes"/> plus what the first open of each distinct project added.
/// A large project adds its measured heap; a small one adds <see cref="SmallProjectAllowance"/>, so it costs no forced collection.
/// Going over throws <see cref="OutOfMemoryException"/>, which the command or job boundary turns into <see cref="Refusal"/>.
/// </summary>
public sealed class MemoryBudgetLedger
{
    /// <summary>The smallest budget accepted; the runtime cannot keep running below it.</summary>
    public const long MinimumBudgetBytes = 32L << 20;

    /// <summary>The budget before any project is opened: 1 GB.</summary>
    public const long DefaultBudgetBytes = 1L << 30;

    /// <summary>A project file below this size is not measured. FieldWorks grammars are larger and keep the exact measurement.</summary>
    public const long SmallProjectBytes = 4L << 20;

    /// <summary>Above measured first opens: 0.7 MB for a 49 KB file, 2.4 MB for 1 MB.</summary>
    private const long SmallProjectFloorBytes = 4L << 20;
    private const long SmallProjectBytesPerFileByte = 4;

    /// <summary>A process's first open also loads what later opens share: about 20 MB.</summary>
    private const long FirstSmallOpenExtraBytes = 32L << 20;

    private readonly object _gate = new();
    private readonly HashSet<string> _opened = new(StringComparer.Ordinal);
    private readonly long _baseBytes;
    private long _limitBytes;

    /// <summary>Starts a ledger whose budget is <paramref name="baseBytes"/>.</summary>
    public MemoryBudgetLedger(long baseBytes) => _limitBytes = _baseBytes = baseBytes;

    /// <summary>The budget now: the base plus what every distinct first open added.</summary>
    public long LimitBytes { get { lock (_gate) return _limitBytes; } }

    /// <summary>The budget before any project was opened.</summary>
    public long BaseBytes => _baseBytes;

    /// <summary>True the first time <paramref name="projectKey"/> is seen, so only that open may raise the budget.</summary>
    public bool IsFirstOpen(string projectKey) { lock (_gate) return !_opened.Contains(projectKey); }

    /// <summary>
    /// The bytes a first open of a small project adds to the budget, computed from its file size; more when no project has
    /// been opened yet. Null when the file is <see cref="SmallProjectBytes"/> or more, so that open has to be measured.
    /// </summary>
    public long? SmallProjectAllowance(long fileBytes)
    {
        if (fileBytes >= SmallProjectBytes) return null;
        lock (_gate)
            return SmallProjectFloorBytes + SmallProjectBytesPerFileByte * fileBytes + (_opened.Count == 0 ? FirstSmallOpenExtraBytes : 0);
    }

    /// <summary>Records the first open of a project and raises the budget by what it added; a repeat open adds nothing.</summary>
    public long RecordOpen(string projectKey, long addedBytes)
    {
        lock (_gate)
        {
            if (_opened.Add(projectKey) && addedBytes > 0) _limitBytes += addedBytes;
            return _limitBytes;
        }
    }

    /// <summary>Reads <c>MOTIF_MEMORY_BUDGET</c>: a byte count, or a count with K, M or G (optionally followed by iB or B); null when unset or blank.</summary>
    public static long? ParseBudget(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        var end = trimmed.Length;
        while (end > 0 && (trimmed[end - 1] is 'B' or 'b' or 'i' or 'I')) end--;
        var scale = 1L;
        if (end > 0 && char.ToUpperInvariant(trimmed[end - 1]) is 'K' or 'M' or 'G')
        {
            scale = char.ToUpperInvariant(trimmed[end - 1]) switch { 'K' => 1L << 10, 'M' => 1L << 20, _ => 1L << 30 };
            end--;
        }
        if (!long.TryParse(trimmed.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0 ||
            count > long.MaxValue / scale)
            throw new ArgumentException($"{MotifSettings.MemoryBudget.Name} must be a size such as 2G, 512M or a byte count; it was '{text}'.");
        if (count * scale < MinimumBudgetBytes)
            throw new ArgumentException($"{MotifSettings.MemoryBudget.Name} must be at least 32M, because the runtime cannot run below it; it was '{text}'.");
        return count * scale;
    }

    /// <summary>The refusal text: the command, the operation in progress and the memory in use against the budget.</summary>
    public string Refusal(string command, string operation, long inUseBytes)
    {
        var advice = LimitBytes < (2L << 30)
            ? "to diagnose, set MOTIF_MEMORY_BUDGET to a larger size such as 2G."
            : $"to diagnose, set MOTIF_MEMORY_BUDGET to a larger size (for example, {((LimitBytes + (1L << 30) - 1) >> 30) * 2}G).";
        return $"'{command}' stopped while {operation}: {inUseBytes >> 20} MB of managed memory in use against a budget of {LimitBytes >> 20} MB " +
               $"(native memory is not counted). The command did not finish. Repeat with fewer words or a smaller selection; {advice}";
    }
}

/// <summary>The process-wide memory budget: a GC hard limit at start, raised after the first open of each distinct project.</summary>
public static class MemoryBudget
{
    private static MemoryBudgetLedger _ledger = new(MemoryBudgetLedger.DefaultBudgetBytes);
    private static readonly AsyncLocal<Flow?> CurrentFlow = new();
    private static readonly object FirstOpenGate = new();
    private static string _processCommand = "motif";
    private static readonly TestHook<Func<long, bool>> ApplierHook = new();
    private static readonly TestHook<Action<string>> WarnHook = new();
    private static readonly TestHook<Func<long>> MeasureHook = new();
    private static int _observing;

    private static long _hostAvailableMemoryBytes;

    /// <summary>Memory available to this process before <see cref="Start"/> applies <c>GCHeapHardLimit</c>, so child-process limits see host/cgroup RAM rather than Motif's own GC cap.</summary>
    internal static long? HostAvailableMemoryBytes =>
        Volatile.Read(ref _hostAvailableMemoryBytes) is > 0 and var bytes ? bytes : null;

    private static void CaptureHostAvailableMemory()
    {
        if (Volatile.Read(ref _hostAvailableMemoryBytes) > 0) return;
        var available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (available > 0) Interlocked.CompareExchange(ref _hostAvailableMemoryBytes, available, 0);
    }

    /// <summary>One command, tool call or job, with the out-of-memory failure last thrown inside it.</summary>
    private sealed class Flow(string command)
    {
        public readonly string Command = command;
        public string? Operation;
        public OutOfMemoryException? SeenException;
        public string? SeenOperation;
        public long SeenBytes;
    }

    /// <summary>Sets the hard limit for this process from <c>MOTIF_MEMORY_BUDGET</c> or 1 GB; call once at the start of main. Returns the refusal text when the setting is unusable, else null.</summary>
    public static string? Start(string command)
    {
        _processCommand = command;
        long? setting;
        try { setting = MemoryBudgetLedger.ParseBudget(MotifSettings.Text(MotifSettings.MemoryBudget)); }
        catch (ArgumentException exception)
        {
            return exception.Message;
        }
        _ledger = new MemoryBudgetLedger(setting ?? MemoryBudgetLedger.DefaultBudgetBytes);
        CaptureHostAvailableMemory();
        Apply(_ledger.LimitBytes);
        // Said only when an operator asked for a budget, so the default never adds a notice to every command.
        if (setting is not null)
        {
            GC.GetConfigurationVariables().TryGetValue("GCHeapHardLimit", out var applied);
            if (applied is null || Convert.ToUInt64(applied, CultureInfo.InvariantCulture) != (ulong)_ledger.LimitBytes)
                _startupNotice = $"The runtime reports a heap limit of {applied ?? "none"} bytes after the budget was set to {_ledger.LimitBytes} bytes, so this system does not enforce the memory budget." +
                    (_applyFailure is null ? string.Empty : " The runtime said: " + _applyFailure);
        }
        CurrentFlow.Value = new Flow(command);
        ObserveOutOfMemory();
        return null;
    }

    /// <summary>Notes, on the thread that throws, what was running when an out-of-memory failure was thrown, because the scopes are gone by the time it is caught.</summary>
    public static void ObserveOutOfMemory()
    {
        if (Interlocked.Exchange(ref _observing, 1) == 1) return;
        // Memory may be gone here, so this only copies into fields that already exist.
        AppDomain.CurrentDomain.FirstChanceException += (_, args) =>
        {
            if (args.Exception is not OutOfMemoryException exception || CurrentFlow.Value is not { } flow) return;
            flow.SeenException = exception;
            flow.SeenOperation = flow.Operation;
            flow.SeenBytes = GC.GetTotalMemory(false);
        };
    }

    private static string? _startupNotice;

    /// <summary>Raises the warning found at start-up, once, inside the invocation that is open now, so a <c>--json</c> call carries it in its envelope instead of ahead of it.</summary>
    public static void ReportStartup()
    {
        if (Interlocked.Exchange(ref _startupNotice, null) is { } text) Warn(text);
    }

    /// <summary>The budget now, in bytes.</summary>
    public static long LimitBytes => _ledger.LimitBytes;

    /// <summary>The configured starting budget before any project is opened, in bytes.</summary>
    public static long BaseBytes => _ledger.BaseBytes;

    /// <summary>Names the command this flow runs, so a refusal can say which one went over; also the point where a limit that could not be lowered is tried again.</summary>
    public static IDisposable Command(string command)
    {
        ReportStartup();
        RetryPendingLower();
        var previous = CurrentFlow.Value;
        CurrentFlow.Value = new Flow(command);
        return new Restore(previous);
    }

    /// <summary>Names the operation in progress, so a refusal can say what was running.</summary>
    public static IDisposable Doing(string operation)
    {
        var flow = CurrentFlow.Value ??= new Flow(_processCommand);
        var previous = flow.Operation;
        flow.Operation = operation;
        return new Restore(flow, previous);
    }

    private static long _pendingLowerSince;

    /// <summary>
    /// Runs the first open of a project outside the budget and raises the budget by the live heap it added, or by
    /// <see cref="MemoryBudgetLedger.SmallProjectAllowance"/> for a small project file; a repeat open of the
    /// same project runs inside the budget and adds nothing. First opens run one at a time, so one never lowers the limit under
    /// another that is still loading and never counts another's memory as its own.
    /// </summary>
    public static T Open<T>(string projectPath, Func<T> open)
    {
        var key = Key(projectPath);
        if (!_ledger.IsFirstOpen(key)) return open();
        lock (FirstOpenGate)
        {
            var ledger = _ledger;
            if (!ledger.IsFirstOpen(key)) return open();
            RetryPendingLower();
            var allowance = FileBytes(projectPath) is { } bytes ? ledger.SmallProjectAllowance(bytes) : null;
            var before = allowance is null ? LiveHeapBytes() : 0;
            Apply(ledger.LimitBytes + AllowanceForFirstOpen());
            T opened;
            try { opened = open(); }
            catch { Lower(ledger.LimitBytes); throw; }
            var added = allowance ?? LiveHeapBytes() - before;
            Lower(ledger.RecordOpen(key, added));
            return opened;
        }
    }

    /// <summary>Whether a limit that could not be lowered after a first open is still waiting to be lowered.</summary>
    internal static bool LowerPending => Volatile.Read(ref _pendingLowerSince) != 0;

    /// <summary>The refusal text for an out-of-memory failure; names what the flow that threw it was doing, then forgets the record.</summary>
    public static string Refusal(OutOfMemoryException exception)
    {
        var flow = CurrentFlow.Value;
        if (flow is not null && ReferenceEquals(flow.SeenException, exception))
        {
            var operation = flow.SeenOperation ?? "running";
            var inUse = flow.SeenBytes;
            flow.SeenException = null;
            flow.SeenOperation = null;
            return _ledger.Refusal(flow.Command, operation, inUse);
        }
        return _ledger.Refusal(flow?.Command ?? _processCommand, flow?.Operation ?? "running", GC.GetTotalMemory(false));
    }

    // A missing or unreadable file counts as large, so its open is measured.
    private static long? FileBytes(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    // Forces blocking full collections, which is why small projects are not measured.
    private static long LiveHeapBytes() => MeasureHook.Value is { } measure ? measure() : GC.GetTotalMemory(true);

    /// <summary>
    /// Points the budget at a ledger, a limit setter and optionally a live-heap reader for the returned scope, so a test
    /// controls the order and outcome of limit changes and sees which opens are measured.
    /// </summary>
    internal static IDisposable ConfigureForTest(MemoryBudgetLedger ledger, Func<long, bool> applier, Action<string> warn,
        Func<long>? measure = null)
    {
        var previous = _ledger;
        _ledger = ledger;
        Volatile.Write(ref _pendingLowerSince, 0);
        var applierScope = ApplierHook.Set(applier);
        var warnScope = WarnHook.Set(warn);
        var measureScope = MeasureHook.Set(measure);
        return new ConfigureScope(() =>
        {
            measureScope.Dispose();
            warnScope.Dispose();
            applierScope.Dispose();
            _ledger = previous;
            Volatile.Write(ref _pendingLowerSince, 0);
        });
    }

    private sealed class ConfigureScope(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    private static bool Apply(long bytes) => (ApplierHook.Value ?? ApplyToRuntime)(bytes);

    private static void Warn(string text)
    {
        if (WarnHook.Value is { } warn) warn(text);
        else InvocationOutput.Notice(NoticeKinds.Warning, text);
    }

    /// <summary>Holds the process to a small limit for scale checks.</summary>
    internal static void SetHardLimitForTest(long bytes)
    {
        if (!ApplyToRuntime(bytes)) throw new InvalidOperationException($"The runtime would not set a {bytes >> 20} MB limit.");
    }

    /// <summary>The key of a first open: the full normalised path, so two projects that share a file name are two projects.</summary>
    internal static string Key(string projectPath)
    {
        return SIL.Motif.Host.Platform.HostPaths.Key(MachineScope.FullPath(projectPath));
    }

    /// <summary>Room a project's first open may use beyond the budget before its cost is known.</summary>
    private static long AllowanceForFirstOpen() =>
        Math.Max(0, (HostAvailableMemoryBytes ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) / 2);

    /// <summary>Lowers the limit to the budget; if that fails it stays pending and is reported.</summary>
    private static void Lower(long target)
    {
        if (Apply(target) || CollectAndApply(target)) { Volatile.Write(ref _pendingLowerSince, 0); return; }
        if (Interlocked.Exchange(ref _pendingLowerSince, Environment.TickCount64 | 1) == 0)
            Warn($"The memory budget could not be lowered to {target >> 20} MB after a project opened, because {GC.GetTotalMemory(false) >> 20} MB of managed memory is still in use; " +
                  "it is tried again at the next command and the next first project open, and until then the limit stays above the budget.");
    }

    /// <summary>Collects and retries: uncollected garbage can make the runtime refuse.</summary>
    private static bool CollectAndApply(long target)
    {
        GC.Collect();
        return Apply(target);
    }

    /// <summary>Retries a limit that could not be lowered.</summary>
    private static void RetryPendingLower()
    {
        if (!LowerPending) return;
        if (Apply(_ledger.LimitBytes)) Volatile.Write(ref _pendingLowerSince, 0);
    }

    private static bool ApplyToRuntime(long bytes)
    {
        CaptureHostAvailableMemory();
        AppContext.SetData("GCHeapHardLimit", (ulong)bytes);
        try { GC.RefreshMemoryLimit(); return true; }
        catch (InvalidOperationException exception) { _applyFailure = exception.Message; return false; }
    }

    private static string? _applyFailure;

    private sealed class Restore : IDisposable
    {
        private readonly Flow? _flow;
        private readonly Flow? _previousFlow;
        private readonly string? _previousOperation;

        public Restore(Flow? previousFlow) => _previousFlow = previousFlow;

        public Restore(Flow flow, string? previousOperation)
        {
            _flow = flow;
            _previousOperation = previousOperation;
        }

        public void Dispose()
        {
            if (_flow is null)
            {
                CurrentFlow.Value = _previousFlow;
                RecentDocuments.ReleaseAll();
            }
            else _flow.Operation = _previousOperation;
        }
    }
}
