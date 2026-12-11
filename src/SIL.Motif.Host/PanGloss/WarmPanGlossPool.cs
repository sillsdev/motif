using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.PanGloss;

/// <summary>Where one project's resident parser is.</summary>
public enum WarmSessionPhase
{
    /// <summary>No process: never started, evicted after sitting idle, or stopped by a cancel.</summary>
    Idle,
    /// <summary>The process is starting or the project is loading.</summary>
    Loading,
    /// <summary>The project is loaded and a word costs a parse, not a load.</summary>
    Ready,
    /// <summary>The last load or session failed; see the code and message. Words use the cold path.</summary>
    Failed,
}

/// <summary>A resident parser's state, with the reason when it is <see cref="WarmSessionPhase.Failed"/>.</summary>
public sealed record WarmSessionState(WarmSessionPhase Phase, string? FailureCode = null, string? FailureMessage = null)
{
    internal PanGlossOutcome? ProbeFailure { get; init; }

    public static readonly WarmSessionState Idle = new(WarmSessionPhase.Idle);
    public static readonly WarmSessionState Loading = new(WarmSessionPhase.Loading);
    public static readonly WarmSessionState Ready = new(WarmSessionPhase.Ready);
}

/// <summary>Raised, on a thread-pool thread, when a project's <see cref="WarmSessionState"/> changes.</summary>
public sealed class WarmSessionStateChangedEventArgs(string projectKey, WarmSessionState state) : EventArgs
{
    public string ProjectKey { get; } = projectKey;
    public WarmSessionState State { get; } = state;
}

/// <summary>What asking a resident parser for a word came to.</summary>
public abstract record WarmParseResult
{
    private WarmParseResult() { }

    /// <summary>
    /// The parser's reply: <paramref name="Json"/> is exactly the JSON a cold <c>parse --trace --json --trace-details</c> prints
    /// and <paramref name="ExitCode"/> the cold command's exit code, to be read as if from the cold process.
    /// </summary>
    public sealed record Completed(string Json, int ExitCode, TimeSpan Elapsed) : WarmParseResult
    {
        /// <summary>The parser status from the serve envelope, when supplied.</summary>
        public string? Status { get; init; }

        /// <summary>The total parser work reported by the result envelope, if present.</summary>
        public long? ParserWork { get; init; }
    }

    /// <summary>The caller cancelled; the resident process was killed and the next call restarts it.</summary>
    public sealed record Cancelled : WarmParseResult;

    /// <summary>The resident parser could not answer; a fatal probe outcome prevents a cold retry.</summary>
    public sealed record Fallback(string Code, string Message) : WarmParseResult
    {
        internal PanGlossOutcome? ProbeFailure { get; init; }
    }
}

/// <summary>What asking a resident parser to generate a word's forms with a rule trace came to.</summary>
public abstract record WarmGenerateResult
{
    private WarmGenerateResult() { }

    /// <summary>The parser's <c>result</c> object, exactly as it wrote it, for the caller to read.</summary>
    public sealed record Completed(string Json) : WarmGenerateResult;

    /// <summary>The installed parser's <c>--describe</c> does not declare a traced <c>generate</c> op; nothing was sent.</summary>
    public sealed record Unsupported(string Detail) : WarmGenerateResult;

    /// <summary>The parser answered the request with a typed error, such as <c>unknown_entry</c>; the session is still usable.</summary>
    public sealed record Rejected(string Code, string Message) : WarmGenerateResult;

    /// <summary>The session could not answer: it failed to load, died, timed out or sent a line Motif cannot read.</summary>
    public sealed record Failed(string Code, string Message) : WarmGenerateResult
    {
        internal PanGlossOutcome? ProbeFailure { get; init; }
    }

    /// <summary>The caller cancelled; the resident process was killed and the next call restarts it.</summary>
    public sealed record Cancelled : WarmGenerateResult;
}

/// <summary>What asking a resident parser which phonological rules may change a morpheme came to.</summary>
public abstract record WarmEffectsResult
{
    private WarmEffectsResult() { }

    /// <summary>The parser's whole <c>result</c> line, exactly as it wrote it, for <see cref="EffectsResult.Read"/>.</summary>
    public sealed record Completed(string Json) : WarmEffectsResult;

    /// <summary>The installed parser's <c>--describe</c> does not declare an <c>effects</c> op; nothing was sent.</summary>
    public sealed record Unsupported(string Detail) : WarmEffectsResult;

    /// <summary>The parser refused the request with a typed error such as <c>unknown_morpheme</c> or <c>authored_identity_unavailable</c>; the session is still usable.</summary>
    public sealed record Rejected(string Code, string Message, string Json) : WarmEffectsResult;

    /// <summary>The session could not answer: it failed to load, died, timed out or sent a line Motif cannot read.</summary>
    public sealed record Failed(string Code, string Message) : WarmEffectsResult
    {
        internal PanGlossOutcome? ProbeFailure { get; init; }
    }

    /// <summary>The caller cancelled; the resident process was killed and the next call restarts it.</summary>
    public sealed record Cancelled : WarmEffectsResult;
}

/// <summary>What asking a resident parser to match pattern text over a word list, or to list its grammar's inventory, came to.</summary>
public abstract record WarmMatchResult
{
    private WarmMatchResult() { }

    /// <summary>The parser's whole <c>result</c> line, exactly as it wrote it, for the caller to read.</summary>
    public sealed record Completed(string Json) : WarmMatchResult;

    /// <summary>The installed parser's <c>--describe</c> does not declare a <c>match</c> op; nothing was sent.</summary>
    public sealed record Unsupported(string Detail) : WarmMatchResult;

    /// <summary>The parser refused the request with a typed error, such as <c>pattern_parse</c>; <paramref name="Json"/> is its whole <c>error</c> line.</summary>
    public sealed record Rejected(string Code, string Message, string Json) : WarmMatchResult;

    /// <summary>The session could not answer: it failed to load, died, timed out or sent a line Motif cannot read.</summary>
    public sealed record Failed(string Code, string Message) : WarmMatchResult
    {
        internal PanGlossOutcome? ProbeFailure { get; init; }
    }

    /// <summary>The caller cancelled; the resident process was killed and the next call restarts it.</summary>
    public sealed record Cancelled : WarmMatchResult;
}

/// <summary>Limits of the resident parsers, with the owner-decided defaults.</summary>
public sealed record WarmPanGlossOptions
{
    /// <summary>The memory ceiling for the life of a session (3 GB, ADR 0019).</summary>
    public ulong MemoryCeilingBytes { get; init; } = 3UL * 1024 * 1024 * 1024;
    /// <summary>
    /// A session unused this long is stopped. Submitted words keep it in use while waiting or parsing.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>A load still not ready after this long becomes Failed.</summary>
    public TimeSpan LoadTimeout { get; init; } = TimeSpan.FromSeconds(120);
    /// <summary>A word still unanswered after this long kills the session and takes the cold path; infinite waits forever.</summary>
    public TimeSpan ParseTimeout { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>After a failure a word takes the cold path for this long before the session is tried again.</summary>
    public TimeSpan RetryCooldown { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>How long a kill waits for the parser to be gone, so a caller can delete its files; exceeding it is logged.</summary>
    public TimeSpan KillWait { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Resident <c>pangloss serve</c> processes, one per project, so a word costs a parse instead of a load (ADR 0019,
/// long-lived parser session). Each request takes machine-queue admission; the process lives in its own containment
/// job with the memory ceiling for its whole life. Requests to one session run one at a time, in order.
/// A cancel kills the process; ordinary session failures fall back to the cold path for that word. Fatal probe
/// outcomes remain failures. A session is keyed by project and
/// by the parser work limit it was started with, because <c>serve</c> applies its caps to every request.
/// </summary>
public sealed class WarmPanGlossPool : IDisposable
{
    /// <summary>The <c>pangloss.serve</c> schema version Motif speaks.</summary>
    public const int ServeSchemaVersion = PanGlossInterfaceVersions.ServeSchemaVersion;

    private readonly string? _executable;
    private readonly MachinePanGlossQueue _queue;
    private readonly bool _ownsQueue;
    private readonly WarmPanGlossOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PanGlossSurfaceCheck> _surfaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _sweeper;
    private bool _disposed;
    private long _nextId;

    public WarmPanGlossPool(string? executablePath, WarmPanGlossOptions? options = null)
        : this(executablePath, new MachinePanGlossQueue(), ownsQueue: true, options)
    {
    }

    internal WarmPanGlossPool(string? executablePath, MachinePanGlossQueue queue, bool ownsQueue,
        WarmPanGlossOptions? options = null)
    {
        _executable = executablePath;
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _ownsQueue = ownsQueue;
        _options = options ?? new WarmPanGlossOptions();
        var period = TimeSpan.FromMilliseconds(Math.Clamp(_options.IdleTimeout.TotalMilliseconds / 4, 25, 30_000));
        _sweeper = new Timer(_ => SweepIdle(DateTime.UtcNow), null, period, period);
    }

    /// <summary>Raised off the caller's thread when any project's state changes.</summary>
    public event EventHandler<WarmSessionStateChangedEventArgs>? StateChanged;

    /// <summary>Allows a test to pause a selected word before it enters the session request queue.</summary>
    internal Func<CancellationToken, Task>? BeforeRequestAdmission { get; set; }

    /// <summary>The state of a project's session; <see cref="WarmSessionState.Idle"/> when it has none.</summary>
    public WarmSessionState GetState(string projectKey, ParserWorkLimit? parserWorkLimit = null)
    {
        lock (_gate)
            return _sessions.TryGetValue(SessionKey(projectKey, parserWorkLimit), out var session) ? session.State : WarmSessionState.Idle;
    }

    /// <summary>
    /// Starts loading <paramref name="grammarPath"/> in the background and returns at once. Idempotent: while the
    /// project is loading or ready it returns the same task. The task completes with <see cref="WarmSessionPhase.Ready"/>
    /// or <see cref="WarmSessionPhase.Failed"/> (with code and message) and never faults. A Failed session is retried.
    /// A different <paramref name="stateToken"/> or grammar replaces the session.
    /// </summary>
    public Task<WarmSessionState> Prewarm(string projectKey, string stateToken, string grammarPath, ParserWorkLimit? parserWorkLimit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        return Acquire(projectKey, stateToken, grammarPath, parserWorkLimit, retryFailed: true).Loaded;
    }

    /// <summary>
    /// Parses a word on the project's resident parser. Waits for a load in progress (honoring
    /// <paramref name="cancellationToken"/>, which then abandons only the wait), starts one if there is none, and
    /// returns <see cref="WarmParseResult.Fallback"/> when the session failed, the parser answered the word with an error,
    /// or a reply line was malformed or unterminated, so the caller runs the cold path.
    /// <paramref name="parserWorkLimit"/> is passed to <c>serve</c> as <c>--work-cap</c> and is part of the session key.
    /// Cancelling during a parse kills the process.
    /// </summary>
    public async Task<WarmParseResult> TryWordAsync(string projectKey, string stateToken, string grammarPath,
        string word, bool traceDetails, CancellationToken cancellationToken, ParserWorkLimit? parserWorkLimit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        ArgumentException.ThrowIfNullOrEmpty(word);
        var session = Acquire(projectKey, stateToken, grammarPath, parserWorkLimit, retryFailed: false, reserveWord: true);
        try
        {
            if (session.CoolingDown(_options.RetryCooldown) is { } cooling) return cooling;
            var state = await session.Loaded.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (state.Phase != WarmSessionPhase.Ready)
                return new WarmParseResult.Fallback(state.FailureCode ?? "session-unavailable",
                    state.FailureMessage ?? "The resident parser is not available.") { ProbeFailure = state.ProbeFailure };
            if (BeforeRequestAdmission is { } beforeAdmission)
                await beforeAdmission(cancellationToken).ConfigureAwait(false);
            return await session.ParseAsync(word, traceDetails, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new WarmParseResult.Cancelled();
        }
        finally
        {
            session.ReleaseWord();
        }
    }

    /// <summary>Generates every form of <paramref name="request"/> on the project's resident parser, with rule steps.</summary>
    public async Task<WarmGenerateResult> TryGenerateAsync(string projectKey, string stateToken, string grammarPath,
        ServeGenerateRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        ArgumentNullException.ThrowIfNull(request);
        var session = Acquire(projectKey, stateToken, grammarPath, parserWorkLimit: null, retryFailed: false, reserveWord: true);
        try
        {
            if (session.CoolingDown(_options.RetryCooldown) is { } cooling)
                return new WarmGenerateResult.Failed(cooling.Code, cooling.Message) { ProbeFailure = cooling.ProbeFailure };
            var state = await session.Loaded.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (state.Phase != WarmSessionPhase.Ready)
                return new WarmGenerateResult.Failed(state.FailureCode ?? "session-unavailable",
                    state.FailureMessage ?? "The resident parser is not available.") { ProbeFailure = state.ProbeFailure };
            if (session.Capabilities?.ServeGenerateRefusal() is { } incapable)
                return new WarmGenerateResult.Unsupported(incapable);
            return await session.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new WarmGenerateResult.Cancelled();
        }
        finally
        {
            session.ReleaseWord();
        }
    }

    /// <summary>Asks the project's resident parser which phonological rules may change a morpheme, once for all its allomorphs.</summary>
    public async Task<WarmEffectsResult> TryEffectsAsync(string projectKey, string stateToken, string grammarPath,
        ServeEffectsRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        ArgumentNullException.ThrowIfNull(request);
        var session = Acquire(projectKey, stateToken, grammarPath, parserWorkLimit: null, retryFailed: false, reserveWord: true);
        try
        {
            if (session.CoolingDown(_options.RetryCooldown) is { } cooling)
                return new WarmEffectsResult.Failed(cooling.Code, cooling.Message) { ProbeFailure = cooling.ProbeFailure };
            var state = await session.Loaded.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (state.Phase != WarmSessionPhase.Ready)
                return new WarmEffectsResult.Failed(state.FailureCode ?? "session-unavailable",
                    state.FailureMessage ?? "The resident parser is not available.") { ProbeFailure = state.ProbeFailure };
            if (session.Capabilities?.ServeEffectsRefusal() is { } incapable)
                return new WarmEffectsResult.Unsupported(incapable);
            return await session.EffectsAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new WarmEffectsResult.Cancelled();
        }
        finally
        {
            session.ReleaseWord();
        }
    }

    /// <summary>Matches pattern text over a word list on the project's resident parser.</summary>
    public async Task<WarmMatchResult> TryMatchAsync(string projectKey, string stateToken, string grammarPath,
        ServeMatchRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        ArgumentNullException.ThrowIfNull(request);
        var session = Acquire(projectKey, stateToken, grammarPath, parserWorkLimit: null, retryFailed: false, reserveWord: true);
        try
        {
            if (session.CoolingDown(_options.RetryCooldown) is { } cooling)
                return new WarmMatchResult.Failed(cooling.Code, cooling.Message) { ProbeFailure = cooling.ProbeFailure };
            var state = await session.Loaded.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (state.Phase != WarmSessionPhase.Ready)
                return new WarmMatchResult.Failed(state.FailureCode ?? "session-unavailable",
                    state.FailureMessage ?? "The resident parser is not available.") { ProbeFailure = state.ProbeFailure };
            if (session.Capabilities?.ServeMatchRefusal(request.Requires, request.SegmentTest) is { } incapable)
                return new WarmMatchResult.Unsupported(incapable);
            return await session.MatchAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new WarmMatchResult.Cancelled();
        }
        finally
        {
            session.ReleaseWord();
        }
    }

    /// <summary>Lists the grammar's natural classes and features through the resident parser's <c>inventory</c> op.</summary>
    public async Task<WarmMatchResult> TryInventoryAsync(string projectKey, string stateToken, string grammarPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        var session = Acquire(projectKey, stateToken, grammarPath, parserWorkLimit: null, retryFailed: false, reserveWord: true);
        try
        {
            if (session.CoolingDown(_options.RetryCooldown) is { } cooling)
                return new WarmMatchResult.Failed(cooling.Code, cooling.Message) { ProbeFailure = cooling.ProbeFailure };
            var state = await session.Loaded.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (state.Phase != WarmSessionPhase.Ready)
                return new WarmMatchResult.Failed(state.FailureCode ?? "session-unavailable",
                    state.FailureMessage ?? "The resident parser is not available.") { ProbeFailure = state.ProbeFailure };
            if (session.Capabilities?.ServeInventoryRefusal() is { } incapable)
                return new WarmMatchResult.Unsupported(incapable);
            return await session.InventoryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new WarmMatchResult.Cancelled();
        }
        finally
        {
            session.ReleaseWord();
        }
    }

    /// <summary>Kills and drops every session of the project, whatever its caps, so nothing holds its Baseline files open. Idempotent. Returns only after the parsers are gone; never call it from the UI thread.</summary>
    public void Evict(string projectKey) => EvictAsync(projectKey).GetAwaiter().GetResult();

    /// <summary>
    /// Drops every session of the project at once, so a new session for it starts clean, and kills their processes on the
    /// thread pool. The task completes when the parsers are gone, or when the kill wait has passed and logged a warning.
    /// </summary>
    public Task EvictAsync(string projectKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        var project = Normalize(projectKey);
        List<Session> evicted;
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            evicted = _sessions.Values.Where(session => string.Equals(session.ProjectKey, project,
                StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var session in evicted) _sessions.Remove(session.Key);
        }
        if (evicted.Count == 0) return Task.CompletedTask;
        Raise(project, WarmSessionState.Idle);
        return Task.Run(() =>
        {
            // Nobody observes this task from the UI, so one failing kill must neither skip the rest nor vanish silently.
            foreach (var session in evicted)
            {
                try { session.Kill(WarmSessionState.Idle, raise: false); }
                catch (Exception exception)
                {
                    Trace.TraceWarning("Stopping the resident parser of session '{0}' for project '{1}' failed: {2}",
                        session.Key, session.ProjectKey, exception.Message);
                }
            }
        });
    }

    public void Dispose()
    {
        Session[] all;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            all = _sessions.Values.ToArray();
            _sessions.Clear();
        }
        _sweeper.Dispose();
        foreach (var session in all) session.Kill(WarmSessionState.Idle, raise: false);
        PanGlossServeRequestWriter.Flush();
        if (_ownsQueue) _queue.Dispose();
    }

    /// <summary>Stops the process, then waits for it to be gone, because a caller that deletes the parser copy next would meet "access denied". Logs when it outlives the wait.</summary>
    internal static bool TerminateAndWait(PanGlossContainmentJob job, PanGlossChildProcess process, TimeSpan wait,
        string projectKey, string sessionKey)
    {
        job.Terminate(process);
        if (process.WaitForExitAsync().Wait(wait)) return true;
        Trace.TraceWarning("The resident parser (pid {0}) of session '{1}' for project '{2}' was still running {3} seconds after it was killed.",
            process.Id, sessionKey, projectKey, wait.TotalSeconds);
        return false;
    }

    private static string Normalize(string projectKey) => Path.GetFullPath(projectKey);

    /// <summary>PanGloss's own per-word guard for a parse without a cap: 50,000,000 attempts times 100.</summary>
    private const long ParserDefaultWork = 5_000_000_000;

    /// <summary>No cap and the parser's default cap share a session; any other cap has its own.</summary>
    private static string SessionKey(string projectKey, ParserWorkLimit? parserWorkLimit) =>
        Normalize(projectKey) + "\n" + (parserWorkLimit is null || parserWorkLimit.Work == ParserDefaultWork
            ? string.Empty : parserWorkLimit.ToArgument());

    private Session Acquire(string projectKey, string token, string grammarPath, ParserWorkLimit? parserWorkLimit,
        bool retryFailed, bool reserveWord = false)
    {
        var key = SessionKey(projectKey, parserWorkLimit);
        Session? stale = null;
        Session session;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sessions.TryGetValue(key, out var existing) &&
                (existing.Token != token || existing.GrammarPath != grammarPath))
            {
                stale = existing;
                _sessions.Remove(key);
                existing = null;
            }
            else if (existing is not null && existing.State.Phase == WarmSessionPhase.Failed &&
                     (retryFailed || existing.CoolingDown(_options.RetryCooldown) is null))
            {
                stale = existing;
                _sessions.Remove(key);
                existing = null;
            }
            else if (existing is not null && existing.State.Phase == WarmSessionPhase.Idle)
            {
                _sessions.Remove(key);
                existing = null;
            }
            if (existing is null)
            {
                existing = new Session(this, key, Normalize(projectKey), token, grammarPath, parserWorkLimit?.ToArgument());
                _sessions[key] = existing;
            }
            session = existing;
            // Reserve while the pool lock still prevents idle eviction of the selected session.
            if (reserveWord) session.ReserveWord();
        }
        try
        {
            stale?.Kill(WarmSessionState.Idle, raise: false);
            session.StartLoadOnce();
            return session;
        }
        catch when (reserveWord)
        {
            session.ReleaseWord();
            throw;
        }
    }

    internal void SweepIdle(DateTime utcNow)
    {
        List<Session> idle = [];
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var session in _sessions.Values)
                if (session.IsIdleFor(_options.IdleTimeout, utcNow)) idle.Add(session);
            foreach (var session in idle) _sessions.Remove(session.Key);
        }
        foreach (var session in idle) session.Shutdown();
    }

    private void Raise(string key, WarmSessionState state)
    {
        var handler = StateChanged;
        if (handler is null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { handler(this, new WarmSessionStateChangedEventArgs(key, state)); }
            catch (Exception exception) { Trace.TraceWarning("A warm-session state handler failed: {0}", exception.Message); }
        });
    }

    private static class ParseTimedOut
    {
        public const string Code = "parse-timeout";

        public static string Message(TimeSpan limit) =>
            $"The resident parser did not answer within {limit.TotalSeconds:0.#} seconds and was stopped.";

        public static WarmParseResult.Fallback Result(TimeSpan limit) => new(Code, Message(limit));
    }

    private sealed class Session(WarmPanGlossPool pool, string key, string projectKey, string token, string grammarPath,
        string? parserWorkLimitArgument)
    {
        private readonly object _lock = new();
        private readonly TaskCompletionSource<WarmSessionState> _loaded =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _requests = new(1, 1);
        private PanGlossContainmentJob? _job;
        private PanGlossChildProcess? _process;
        private TerminatedLineReader? _reader;
        private Task<string>? _stderr;
        private WarmSessionState _state = WarmSessionState.Loading;
        private DateTime _lastUsedUtc = DateTime.UtcNow;
        private DateTime _failedUtc;
        private int _pendingWords;
        private string[] _serveArgv = [];
        private string? _serveVersion;
        private bool _started;
        private bool _retired;

        public string Key { get; } = key;
        public string ProjectKey { get; } = projectKey;
        public string Token { get; } = token;
        public string GrammarPath { get; } = grammarPath;
        public Task<WarmSessionState> Loaded => _loaded.Task;

        /// <summary>What the parser's <c>--describe</c> declared when the session loaded; null before then.</summary>
        internal PanGlossCapabilities? Capabilities { get; private set; }
        public WarmSessionState State { get { lock (_lock) return _state; } }

        public WarmParseResult.Fallback? CoolingDown(TimeSpan cooldown)
        {
            lock (_lock)
                return _state.Phase == WarmSessionPhase.Failed && DateTime.UtcNow - _failedUtc < cooldown
                    ? new WarmParseResult.Fallback(_state.FailureCode!, _state.FailureMessage!)
                        { ProbeFailure = _state.ProbeFailure } : null;
        }

        public bool IsIdleFor(TimeSpan idle, DateTime utcNow)
        {
            lock (_lock)
                return _state.Phase == WarmSessionPhase.Ready && _pendingWords == 0 && utcNow - _lastUsedUtc >= idle;
        }

        public void ReserveWord()
        {
            lock (_lock) _pendingWords++;
        }

        public void ReleaseWord()
        {
            lock (_lock)
            {
                _lastUsedUtc = DateTime.UtcNow;
                _pendingWords--;
            }
        }

        public void StartLoadOnce()
        {
            lock (_lock)
            {
                if (_started) return;
                _started = true;
            }
            pool.Raise(ProjectKey, WarmSessionState.Loading);
            var frame = PanGlossInvocationStore.Capture();
            _ = Task.Run(() => LoadAsync(frame));
        }

        private async Task LoadAsync(PanGlossInvocationStore.Frame frame)
        {
            using var timeout = new CancellationTokenSource(pool._options.LoadTimeout);
            try
            {
                if (pool._executable is null)
                {
                    Fail("parser-unavailable", PanGlossExecutable.NotFoundMessage);
                    return;
                }
                await pool._queue.RunAsync("warm-load:" + Path.GetFileName(GrammarPath),
                    (_, token) => StartAndAwaitReadyAsync(token, frame), timeout.Token,
                    jobClass: PanGlossJobClass.Small).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Fail("load-timeout",
                    $"The parser did not finish loading within {pool._options.LoadTimeout.TotalSeconds:0.#} seconds.");
            }
            catch (Exception exception)
            {
                Fail("load-failed", exception.Message);
            }
        }

        /// <summary>Each fatal probe outcome keeps its own code: a ceiling stop is memory-ceiling, as in serve.</summary>
        internal static string ProbeFailureCode(PanGlossOutcome failure) => failure switch
        {
            PanGlossOutcome.MemoryLimit => "memory-ceiling",
            PanGlossOutcome.Refused refused => JobFailureCategoryJson.ToWire(refused.FailureCategory),
            _ => JobFailureCategoryJson.ToWire(JobFailureCategory.Infrastructure),
        };

        /// <summary>The probe's message with its outcome type, exit code, signal and first stderr lines, for a CI log.</summary>
        internal static string ProbeFailureDetail(PanGlossOutcome failure)
        {
            var detail = new System.Text.StringBuilder(failure.Message).Append(" [probe outcome ").Append(failure.GetType().Name);
            if (failure is PanGlossOutcome.Refused refused)
            {
                detail.Append(", exit ").Append(refused.ExitCode);
                if (refused.TerminationSignal is { } signal) detail.Append(", signal ").Append(signal);
                var lines = refused.StandardError.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length > 0) detail.Append(", stderr: ").Append(string.Join(" | ", lines.Take(3)));
            }
            return detail.Append(']').ToString();
        }

        private async Task<bool> StartAndAwaitReadyAsync(CancellationToken token, PanGlossInvocationStore.Frame frame)
        {
            var executable = pool._executable!;
            var job = PanGlossContainment.CreateJob(pool._options.MemoryCeilingBytes);
            lock (_lock)
            {
                if (_retired) { job.Dispose(); return false; }
                _job = job;
            }
            if (!pool._surfaces.TryGetValue(executable, out var surface))
            {
                surface = await PanGlossSurface.CheckAsync(executable, job, token).ConfigureAwait(false);
                if (surface.Failure is null) pool._surfaces[executable] = surface;
            }
            if (surface.Failure is { } probeFailure)
            {
                Fail(ProbeFailureCode(probeFailure), ProbeFailureDetail(probeFailure), probeFailure);
                return false;
            }
            if (!surface.IsValid)
            {
                Fail("serve-unsupported", surface.Message);
                return false;
            }
            if (surface.Capabilities is null || !surface.Capabilities.Commands.TryGetValue("serve", out var serve) ||
                serve.Hidden || surface.Capabilities.ServeSchemaVersion != ServeSchemaVersion)
            {
                Fail("serve-unsupported", "This parser has no resident-session mode (serve schema version " +
                    $"{ServeSchemaVersion}), so words run one process each.");
                return false;
            }

            Capabilities = surface.Capabilities;
            var start = new ProcessStartInfo(executable)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            PanGlossProcessEnvironment.Configure(start);
            start.ArgumentList.Add("serve");
            start.ArgumentList.Add("--project");
            start.ArgumentList.Add(GrammarPath);
            if (parserWorkLimitArgument is not null)
            {
                var limit = ParserWorkLimit.Parse(parserWorkLimitArgument);
                start.ArgumentList.Add("--work-cap");
                start.ArgumentList.Add(limit.ToWorkCapArgument());
            }
            PanGlossChildProcess process;
            using var record = PanGlossSpawnRecord.Begin("serve", "serve", start, frame);
            try { process = job.Start(start); }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException
                                                  or IOException or UnauthorizedAccessException)
            {
                record.NotStarted(exception.Message);
                Fail("serve-start-failed", $"Could not start '{executable}': {exception.Message}");
                return false;
            }
            record.Resident(process.Id);
            _serveArgv = start.ArgumentList.Prepend(start.FileName).ToArray();
            _serveVersion = ParserExecutableIdentity.CachedVersion(start.FileName);
            var reader = new TerminatedLineReader(process.InteractiveOutput!, PanGlossProcessEnvironment.StreamEncoding);
            lock (_lock)
            {
                if (_retired) { process.Dispose(); return false; }
                _process = process;
                _reader = reader;
                _stderr = process.ReadStandardErrorAsync();
            }
            _ = process.WaitForExitAsync(CancellationToken.None).ContinueWith(_ => OnExited(process), TaskScheduler.Default);
            using var registration = token.Register(() => Kill(null, raise: false));
            string? line;
            try { line = await reader.ReadLineAsync().ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                line = null;
            }
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            if (line is null)
            {
                Fail(Died().Code, Died().Message);
                return false;
            }
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "fatal")
                {
                    Fail(root.TryGetProperty("code", out var c) ? c.GetString() ?? "fatal" : "fatal",
                        root.TryGetProperty("message", out var m) ? m.GetString() ?? "The parser failed to load." : "The parser failed to load.");
                    return false;
                }
                if (type == "ready" && root.TryGetProperty("schema", out var schema) &&
                    schema.ValueKind == JsonValueKind.String && schema.GetString() == PanGlossInterfaceVersions.ServeSchemaId &&
                    root.TryGetProperty("schemaVersion", out var p) && p.TryGetInt32(out var version) &&
                    version == ServeSchemaVersion)
                {
                    lock (_lock) _lastUsedUtc = DateTime.UtcNow;
                    SetState(WarmSessionState.Ready);
                    _loaded.TrySetResult(WarmSessionState.Ready);
                    return true;
                }
                Fail("serve-protocol", $"The parser's first line was not a {PanGlossInterfaceVersions.ServeSchemaId} ready line of schema version {ServeSchemaVersion}.");
            }
            catch (JsonException)
            {
                Fail("serve-protocol", "The parser's first line was not JSON.");
            }
            return false;
        }

        public Task<WarmParseResult> ParseAsync(string word, bool traceDetails, CancellationToken cancellationToken) =>
            ExchangeAsync("warm-parse:" + word,
                id => JsonSerializer.Serialize(new { id, op = "parse", word, traceDetails }),
                ReadParseReply, (code, message) => new WarmParseResult.Fallback(code, message),
                () => new WarmParseResult.Cancelled(), cancellationToken);

        public Task<WarmGenerateResult> GenerateAsync(ServeGenerateRequest request, CancellationToken cancellationToken) =>
            ExchangeAsync("warm-generate", request.ToLine, ReadGenerateReply,
                (code, message) => new WarmGenerateResult.Failed(code, message),
                () => new WarmGenerateResult.Cancelled(), cancellationToken);

        public Task<WarmMatchResult> MatchAsync(ServeMatchRequest request, CancellationToken cancellationToken) =>
            ExchangeAsync("warm-match", request.ToLine, ReadMatchReply,
                (code, message) => new WarmMatchResult.Failed(code, message),
                () => new WarmMatchResult.Cancelled(), cancellationToken, request.Timeout(pool._options.ParseTimeout),
                request.Words.Count);

        public Task<WarmEffectsResult> EffectsAsync(ServeEffectsRequest request, CancellationToken cancellationToken) =>
            ExchangeAsync("warm-effects", request.ToLine, ReadEffectsReply,
                (code, message) => new WarmEffectsResult.Failed(code, message),
                () => new WarmEffectsResult.Cancelled(), cancellationToken, request.Timeout(pool._options.ParseTimeout));

        private static WarmEffectsResult ReadEffectsReply(JsonElement root, TimeSpan elapsed)
        {
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "result") return new WarmEffectsResult.Completed(root.GetRawText());
            var code = root.TryGetProperty("code", out var c) ? c.GetString() ?? "error" : "error";
            var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            return new WarmEffectsResult.Rejected(code, message, root.GetRawText());
        }

        public Task<WarmMatchResult> InventoryAsync(CancellationToken cancellationToken) =>
            ExchangeAsync("warm-inventory", id => ServeInventoryRequest.ToLine(id), ReadMatchReply,
                (code, message) => new WarmMatchResult.Failed(code, message),
                () => new WarmMatchResult.Cancelled(), cancellationToken);

        private static WarmMatchResult ReadMatchReply(JsonElement root, TimeSpan elapsed)
        {
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "result") return new WarmMatchResult.Completed(root.GetRawText());
            var code = root.TryGetProperty("code", out var c) ? c.GetString() ?? "error" : "error";
            var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            return new WarmMatchResult.Rejected(code, message, root.GetRawText());
        }

        private static WarmParseResult ReadParseReply(JsonElement root, TimeSpan elapsed)
        {
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "result" && root.TryGetProperty("result", out var result))
            {
                if (!root.TryGetProperty("exitCode", out var exit) || !exit.TryGetInt32(out var exitCode))
                    return new WarmParseResult.Fallback("serve-protocol", "A result line carried no exit code.");
                return new WarmParseResult.Completed(result.GetRawText(), exitCode, elapsed)
                {
                    ParserWork = ReadOptionalCount(root, "workSteps"),
                    Status = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
                        ? status.GetString() : null,
                };
            }
            var code = root.TryGetProperty("code", out var c) ? c.GetString() ?? "error" : "error";
            var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            return new WarmParseResult.Fallback(code, message);
        }

        private static WarmGenerateResult ReadGenerateReply(JsonElement root, TimeSpan elapsed)
        {
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "result") return new WarmGenerateResult.Completed(root.GetRawText());
            var code = root.TryGetProperty("code", out var c) ? c.GetString() ?? "error" : "error";
            var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            return new WarmGenerateResult.Rejected(code, message);
        }

        // One request and its reply on the resident process, after queue admission and in order with the others.
        private async Task<T> ExchangeAsync<T>(string label, Func<string, string> requestLine,
            Func<JsonElement, TimeSpan, T> read, Func<string, string, T> failed, Func<T> cancelled,
            CancellationToken cancellationToken, TimeSpan? timeout = null, int words = 1)
        {
            // The queue lane may run the request on another async flow, so the job scope is captured here.
            var frame = PanGlossInvocationStore.Capture();
            await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await pool._queue.RunAsync(label,
                    (_, token) => RequestAsync(RecordedLabel(label), frame, requestLine, read, failed, cancelled, token, timeout ?? pool._options.ParseTimeout), cancellationToken,
                    jobClass: PanGlossInvoker.JobClassForWords(words),
                    words: words)
                    .ConfigureAwait(false);
            }
            finally
            {
                _requests.Release();
            }
        }

        // "warm-parse:word" is the queue's label; the record keeps the op only, never the word.
        private static string RecordedLabel(string label) => label.Contains(':') ? label[..label.IndexOf(':')] : label;

        private static (string Status, string? Stop, string? Detail) Classify(object? result) => result switch
        {
            WarmParseResult.Completed => ("completed", null, null),
            WarmGenerateResult.Completed or WarmEffectsResult.Completed or WarmMatchResult.Completed => ("completed", null, null),
            WarmParseResult.Cancelled or WarmGenerateResult.Cancelled or WarmEffectsResult.Cancelled or WarmMatchResult.Cancelled =>
                ("cancelled", "cancelled", null),
            WarmParseResult.Fallback f => FailureOf(f.Code, f.Message),
            WarmGenerateResult.Failed f => FailureOf(f.Code, f.Message),
            WarmEffectsResult.Failed f => FailureOf(f.Code, f.Message),
            WarmMatchResult.Failed f => FailureOf(f.Code, f.Message),
            WarmGenerateResult.Rejected r => ("refused", "failure", r.Code + ": " + r.Message),
            WarmEffectsResult.Rejected r => ("refused", "failure", r.Code + ": " + r.Message),
            WarmMatchResult.Rejected r => ("refused", "failure", r.Code + ": " + r.Message),
            _ => ("incomplete", "failure", null),
        };

        private static (string Status, string? Stop, string? Detail) FailureOf(string code, string message) =>
            code == ParseTimedOut.Code ? ("timed-out", "deadline", message) : ("unavailable", "failure", code + ": " + message);

        private async Task<T> RequestAsync<T>(string recordLabel, PanGlossInvocationStore.Frame frame, Func<string, string> requestLine,
            Func<JsonElement, TimeSpan, T> read, Func<string, string, T> failed, Func<T> cancelled, CancellationToken token, TimeSpan limit)
        {
            int processId;
            lock (_lock) processId = _process?.Id ?? 0;
            var record = PanGlossServeRequestRecord.Begin(frame, recordLabel, _serveArgv, _serveVersion, processId);
            (string Status, string? Stop, string? Detail) outcome = ("failed", "failure", "the request ended without an answer");
            try
            {
                var result = await ExchangeOnceAsync(id =>
                {
                    var line = requestLine(id);
                    record.Sent(PanGlossProcessEnvironment.StreamEncoding.GetBytes(line));
                    return line;
                }, read, failed, cancelled, token, limit).ConfigureAwait(false);
                outcome = Classify(result);
                return result;
            }
            catch (Exception exception)
            {
                outcome = ("failed", "failure", exception.GetType().Name + ": " + exception.Message);
                throw;
            }
            finally
            {
                record.End(outcome.Status, outcome.Stop, outcome.Detail);
            }
        }

        private async Task<T> ExchangeOnceAsync<T>(Func<string, string> requestLine,
            Func<JsonElement, TimeSpan, T> read, Func<string, string, T> failed, Func<T> cancelled, CancellationToken token, TimeSpan limit)
        {
            PanGlossChildProcess? process;
            TerminatedLineReader? reader;
            lock (_lock) { process = _process; reader = _reader; }
            if (State.Phase != WarmSessionPhase.Ready || process is null || reader is null)
                return failed("session-ended", "The resident parser is no longer running.");
            var id = Interlocked.Increment(ref pool._nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var clock = Stopwatch.StartNew();
            using var registration = token.Register(() => Kill(WarmSessionState.Idle, raise: true));
            var timedOut = false;
            using var deadline = new CancellationTokenSource(limit);
            using var deadlineRegistration = deadline.Token.Register(() =>
            {
                timedOut = true;
                Fail(ParseTimedOut.Code, ParseTimedOut.Message(limit));
            });
            try
            {
                var bytes = PanGlossProcessEnvironment.StreamEncoding.GetBytes(requestLine(id) + "\n");
                await process.InteractiveInput!.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                await process.InteractiveInput.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                while (true)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (token.IsCancellationRequested) return cancelled();
                    if (Volatile.Read(ref timedOut))
                        return failed(ParseTimedOut.Code, ParseTimedOut.Message(limit));
                    if (line is null)
                    {
                        var died = Died();
                        Fail(died.Code, died.Message);
                        return failed(died.Code, died.Message);
                    }
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (!root.TryGetProperty("id", out var replyId) || replyId.GetString() != id) continue;
                    return read(root, clock.Elapsed);
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or JsonException)
            {
                if (token.IsCancellationRequested) return cancelled();
                if (Volatile.Read(ref timedOut))
                    return failed(ParseTimedOut.Code, ParseTimedOut.Message(limit));
                var died = Died();
                Fail(died.Code, died.Message);
                return failed(died.Code, died.Message);
            }
        }

        private static long? ReadOptionalCount(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var count) && count >= 0 ? count : null;

        private (string Code, string Message) Died()
        {
            PanGlossChildProcess? process;
            Task<string>? stderr;
            lock (_lock) { process = _process; stderr = _stderr; }
            try
            {
                if (process is not null)
                {
                    process.WaitForExitAsync().Wait(TimeSpan.FromSeconds(5));
                    if (process.MemoryKill is { } kill) return ("memory-ceiling", kill.Describe());
                }
            }
            catch (Exception exception) when (exception is AggregateException or InvalidOperationException or IOException) { }
            string detail = string.Empty;
            try { if (stderr is not null && stderr.Wait(TimeSpan.FromSeconds(2))) detail = stderr.Result.Trim(); }
            catch (AggregateException) { }
            return ("process-exited", "The resident parser stopped unexpectedly." +
                (detail.Length == 0 ? string.Empty : " " + detail));
        }

        private void OnExited(PanGlossChildProcess process)
        {
            lock (_lock)
            {
                if (_retired || !ReferenceEquals(_process, process) || _state.Phase != WarmSessionPhase.Ready) return;
            }
            var died = Died();
            Fail(died.Code, died.Message);
        }

        private void SetState(WarmSessionState state)
        {
            lock (_lock)
            {
                if (_state == state) return;
                _state = state;
                if (state.Phase == WarmSessionPhase.Failed) _failedUtc = DateTime.UtcNow;
            }
            pool.Raise(ProjectKey, state);
        }

        private void Fail(string code, string message, PanGlossOutcome? probeFailure = null)
        {
            var state = new WarmSessionState(WarmSessionPhase.Failed, code, message) { ProbeFailure = probeFailure };
            Kill(state, raise: true);
            _loaded.TrySetResult(state);
        }

        /// <summary>Kills the process and its job. With a state, records it (and, when Idle, retires the session).</summary>
        public void Kill(WarmSessionState? state, bool raise)
        {
            PanGlossContainmentJob? job;
            PanGlossChildProcess? process;
            lock (_lock)
            {
                job = _job;
                process = _process;
                if (state is not null)
                {
                    if (_state.Phase == WarmSessionPhase.Failed && state.Phase == WarmSessionPhase.Idle) { }
                    else
                    {
                        _state = state;
                        if (state.Phase == WarmSessionPhase.Failed) _failedUtc = DateTime.UtcNow;
                    }
                    if (state.Phase == WarmSessionPhase.Idle) _retired = true;
                }
            }
            try
            {
                if (job is not null && process is not null)
                {
                    TerminateAndWait(job, process, pool._options.KillWait, ProjectKey, Key);
                }
                job?.Dispose();
                process?.Dispose();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or AggregateException)
            {
                Trace.TraceWarning("Stopping the resident parser failed: {0}", exception.Message);
            }
            if (state is not null && state.Phase == WarmSessionPhase.Idle)
            {
                lock (pool._gate)
                    if (pool._sessions.TryGetValue(Key, out var current) && ReferenceEquals(current, this))
                        pool._sessions.Remove(Key);
                _loaded.TrySetResult(state);
            }
            if (raise && state is not null) pool.Raise(ProjectKey, state);
        }

        /// <summary>Ends an idle session politely: close its input, then kill whatever is left.</summary>
        public void Shutdown()
        {
            PanGlossChildProcess? process;
            lock (_lock) { process = _process; _retired = true; _state = WarmSessionState.Idle; }
            try { process?.InteractiveInput?.Dispose(); process?.WaitForExitAsync().Wait(TimeSpan.FromSeconds(2)); }
            catch (Exception exception) when (exception is AggregateException or IOException or ObjectDisposedException) { }
            Kill(null, raise: false);
            pool.Raise(ProjectKey, WarmSessionState.Idle);
        }
    }
}
