using SIL.Motif.Host;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Processes;
using SIL.Motif.Host.Timing;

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

/// <summary>Settings of the resident parsers, with the owner-decided defaults.</summary>
public sealed record WarmPanGlossOptions
{
    /// <summary>The memory ceiling for the life of a session (3 GB, ADR 0019).</summary>
    public ulong MemoryCeilingBytes { get; init; } = 3UL * 1024 * 1024 * 1024;
    /// <summary>After a failure a word takes the cold path for this long before the session is tried again.</summary>
    public TimeSpan RetryCooldown { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>How long a kill waits for the parser to be gone, so a caller can delete its files; exceeding it is logged.</summary>
    public TimeSpan KillWait { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// One resident <c>pangloss serve</c> per open project, so a word costs a parse instead of a load. The
/// process lives in its own containment job with the memory ceiling for its whole life. One caller uses a session at
/// a time and the others wait their turn on it, with no slots and no queue. The parser work limit travels with each
/// request, and a session closes after sitting idle. A cancel or a hang kills the process; ordinary session failures
/// fall back to the cold path for that word. Fatal probe outcomes remain failures.
/// </summary>
public sealed class WarmPanGlossPool : IDisposable
{
    /// <summary>The <c>pangloss.serve</c> schema version Motif speaks.</summary>
    public const int ServeSchemaVersion = PanGlossInterfaceVersions.ServeSchemaVersion;

    /// <summary>A session unused this long is closed.</summary>
    internal static readonly TimeSpan IdleClose = TimeSpan.FromMinutes(10);

    /// <summary>The one wall-clock stop for a hang: a load or a request unanswered this long kills the session.</summary>
    internal static readonly TimeSpan HangStop = TimeSpan.FromMinutes(5);

    /// <summary>Initial load plus one replacement after a load-timeout.</summary>
    private const int MaxLoadAttempts = 2;

    /// <summary>The maximum length of the sanitized last progress/stderr snippet recorded on a load-timeout.</summary>
    internal const int MaxDiagnosticSnippetLength = 200;

    private readonly string? _executable;
    private readonly WarmPanGlossOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _closing = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PanGlossSurfaceCheck> _surfaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly ITimingLane _lane = TimingLanes.Current;
    private bool _disposed;
    private long _nextId;

    public WarmPanGlossPool(string? executablePath, WarmPanGlossOptions? options = null)
    {
        _executable = executablePath;
        _options = options ?? new WarmPanGlossOptions();
    }

    /// <summary>Raised off the caller's thread when any project's state changes.</summary>
    public event EventHandler<WarmSessionStateChangedEventArgs>? StateChanged;

    /// <summary>The state of a project's session; <see cref="WarmSessionState.Idle"/> when it has none.</summary>
    public WarmSessionState GetState(string projectKey)
    {
        lock (_gate)
            return _sessions.TryGetValue(Normalize(projectKey), out var session) ? session.State : WarmSessionState.Idle;
    }

    /// <summary>
    /// Starts loading <paramref name="grammarPath"/> in the background and returns at once. Idempotent: while the
    /// project is loading or ready it returns the same task. The task completes with <see cref="WarmSessionPhase.Ready"/>
    /// or <see cref="WarmSessionPhase.Failed"/> (with code and message) and never faults. A Failed session is retried.
    /// A different <paramref name="stateToken"/> or grammar replaces the session.
    /// </summary>
    public Task<WarmSessionState> Prewarm(string projectKey, string stateToken, string grammarPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        return Acquire(projectKey, stateToken, grammarPath, retryFailed: true).Loaded;
    }

    /// <summary>
    /// Parses a word on the project's resident parser. Waits for a load in progress (honoring
    /// <paramref name="cancellationToken"/>, which then abandons only the wait), starts one if there is none, and
    /// returns <see cref="WarmParseResult.Fallback"/> when the session failed, the parser answered the word with an error,
    /// or a reply line was malformed or unterminated, so the caller runs the cold path.
    /// <paramref name="parserWorkLimit"/> is sent with this request only; null means the parser's own default.
    /// Cancelling during a parse kills the process.
    /// </summary>
    public async Task<WarmParseResult> TryWordAsync(string projectKey, string stateToken, string grammarPath,
        string word, bool traceDetails, CancellationToken cancellationToken, ParserWorkLimit? parserWorkLimit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        ArgumentException.ThrowIfNullOrEmpty(word);
        var session = Acquire(projectKey, stateToken, grammarPath, retryFailed: false, reserveWord: true);
        try
        {
            if (session.CoolingDown(_options.RetryCooldown) is { } cooling) return cooling;
            var state = await session.Loaded.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (state.Phase != WarmSessionPhase.Ready)
                return new WarmParseResult.Fallback(state.FailureCode ?? "session-unavailable",
                    state.FailureMessage ?? "The resident parser is not available.") { ProbeFailure = state.ProbeFailure };
            return await session.ParseAsync(word, traceDetails, parserWorkLimit, cancellationToken).ConfigureAwait(false);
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
        var session = Acquire(projectKey, stateToken, grammarPath, retryFailed: false, reserveWord: true);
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
        var session = Acquire(projectKey, stateToken, grammarPath, retryFailed: false, reserveWord: true);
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
        var session = Acquire(projectKey, stateToken, grammarPath, retryFailed: false, reserveWord: true);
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
        var session = Acquire(projectKey, stateToken, grammarPath, retryFailed: false, reserveWord: true);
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

    /// <summary>Lists compiled templates and affix rules through the resident parser's <c>templates</c> op.</summary>
    public async Task<WarmMatchResult> TryTemplatesAsync(string projectKey, string stateToken, string grammarPath,
        bool includeDerivation, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        var session = Acquire(projectKey, stateToken, grammarPath, retryFailed: false, reserveWord: true);
        try
        {
            if (session.CoolingDown(_options.RetryCooldown) is { } cooling)
                return new WarmMatchResult.Failed(cooling.Code, cooling.Message) { ProbeFailure = cooling.ProbeFailure };
            var state = await session.Loaded.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (state.Phase != WarmSessionPhase.Ready)
                return new WarmMatchResult.Failed(state.FailureCode ?? "session-unavailable",
                    state.FailureMessage ?? "The resident parser is not available.") { ProbeFailure = state.ProbeFailure };
            if (includeDerivation && session.Capabilities?.ServeTemplatesRefusal() is { } incapable)
                return new WarmMatchResult.Unsupported(incapable);
            return await session.TemplatesAsync(includeDerivation, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Kills and drops the project's session, so nothing holds its Baseline files open. Idempotent. Returns only after the parsers are gone; never call it from the UI thread.</summary>
    public void Evict(string projectKey) => EvictAsync(projectKey).GetAwaiter().GetResult();

    /// <summary>
    /// Drops every session of the project at once, so a new session for it starts clean, and kills their processes on the
    /// thread pool. The task completes when the parsers are gone, or when the kill wait has passed and logged a warning.
    /// </summary>
    public Task EvictAsync(string projectKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        var project = Normalize(projectKey);
        Session? evicted;
        Task closing;
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            _sessions.Remove(project, out evicted);
            // An idle close already under way has left the table but its parser may still be running.
            closing = _closing.TryGetValue(project, out var inFlight) ? inFlight : Task.CompletedTask;
        }
        if (evicted is null) return closing;
        Raise(project, WarmSessionState.Idle);
        return Task.Run(async () =>
        {
            // Nobody observes this task from the UI, so a failing kill must not vanish silently.
            try { evicted.Kill(WarmSessionState.Idle, raise: false); }
            catch (Exception exception)
            {
                Trace.TraceWarning("Stopping the resident parser of session '{0}' failed: {1}", evicted.Key, exception.Message);
            }
            await closing.ConfigureAwait(false);
        });
    }

    public void Dispose()
    {
        Session[] all;
        Task[] closing;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            all = _sessions.Values.ToArray();
            _sessions.Clear();
            closing = _closing.Values.ToArray();
        }
        foreach (var session in all) session.Kill(WarmSessionState.Idle, raise: false);
        Task.WaitAll(closing);
        PanGlossServeRequestWriter.Flush();
    }

    /// <summary>Stops the process, then waits for it to be gone, because a caller that deletes the parser copy next would meet "access denied". Logs when it outlives the wait.</summary>
    internal static bool StopAndWait(ResidentChild child, TimeSpan wait, string projectKey, string sessionKey)
    {
        if (child.StopAsync(wait).GetAwaiter().GetResult()) return true;
        Trace.TraceWarning("The resident parser (pid {0}) of session '{1}' for project '{2}' was still running {3} seconds after it was killed.",
            child.Id, sessionKey, projectKey, wait.TotalSeconds);
        return false;
    }

    internal static string? SanitizeDiagnosticSnippet(string? text, int maxLength = MaxDiagnosticSnippetLength)
    {
        if (string.IsNullOrWhiteSpace(text) || maxLength <= 0) return null;
        var lines = text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var builder = new StringBuilder(lines[i].Length);
            var previousSpace = false;
            foreach (var ch in lines[i])
            {
                if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                {
                    if (!previousSpace && builder.Length > 0)
                    {
                        builder.Append(' ');
                        previousSpace = true;
                    }
                }
                else
                {
                    builder.Append(ch);
                    previousSpace = false;
                }
            }
            var sanitized = builder.ToString().Trim();
            if (sanitized.Length == 0) continue;
            if (sanitized.Length <= maxLength) return sanitized;
            return maxLength <= 3 ? sanitized[^maxLength..] : "..." + sanitized[^(maxLength - 3)..];
        }
        return null;
    }

    private static string Normalize(string projectKey) => MachineScope.FullPath(projectKey);

    /// <summary>PanGloss's own per-word guard for a parse without a limit: 50,000,000 attempts times 100.</summary>
    private const long ParserDefaultWork = 5_000_000_000;

    private Session Acquire(string projectKey, string token, string grammarPath, bool retryFailed, bool reserveWord = false)
    {
        var key = Normalize(projectKey);
        // A resident parser takes the option when it starts, so a changed setting replaces it.
        var refused = ListedStemGuesses.RefusedFor(projectKey);
        Session? stale = null;
        Session session;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sessions.TryGetValue(key, out var existing) &&
                (existing.Token != token || existing.GrammarPath != grammarPath || existing.Refused != refused))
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
                existing = new Session(this, key, token, grammarPath) { Refused = refused };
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

    private sealed class Session(WarmPanGlossPool pool, string projectKey, string token, string grammarPath)
    {
        private readonly object _lock = new();
        private readonly TaskCompletionSource<WarmSessionState> _loaded =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _requests = new(1, 1);
        private PanGlossContainmentJob? _job;
        private ResidentChild? _child;
        private TerminatedLineReader? _reader;
        private Task<string>? _stderr;
        private WarmSessionState _state = WarmSessionState.Loading;
        private DateTimeOffset _failedUtc;
        private int _pendingWords;
        private IDisposable? _idleTimer;
        private long _idleGeneration;
        private string[] _serveArgv = [];
        private string? _serveVersion;
        private bool _started;
        private bool _retired;

        public string Key => ProjectKey;
        public string ProjectKey { get; } = projectKey;
        public string Token { get; } = token;
        public string GrammarPath { get; } = grammarPath;

        /// <summary>Whether the resident parser starts with the listed-stem guess option.</summary>
        public bool Refused { get; init; }
        public Task<WarmSessionState> Loaded => _loaded.Task;

        /// <summary>What the parser's <c>--describe</c> declared when the session loaded; null before then.</summary>
        internal PanGlossCapabilities? Capabilities { get; private set; }
        public WarmSessionState State { get { lock (_lock) return _state; } }

        public WarmParseResult.Fallback? CoolingDown(TimeSpan cooldown)
        {
            lock (_lock)
                return _state.Phase == WarmSessionPhase.Failed && pool._lane.Clock.GetUtcNow() - _failedUtc < cooldown
                    ? new WarmParseResult.Fallback(_state.FailureCode!, _state.FailureMessage!)
                        { ProbeFailure = _state.ProbeFailure } : null;
        }

        public void ReserveWord()
        {
            lock (_lock)
            {
                _pendingWords++;
                CancelIdleTimerLocked();
            }
        }

        public void ReleaseWord()
        {
            lock (_lock)
            {
                _pendingWords--;
                ArmIdleTimerLocked();
            }
        }

        // One timer per session, armed only while it is Ready and unused, so no pool-wide sweep decides who is idle.
        private void ArmIdleTimerLocked()
        {
            if (_retired || _pendingWords != 0 || _state.Phase != WarmSessionPhase.Ready) return;
            _idleTimer?.Dispose();
            var generation = ++_idleGeneration;
            _idleTimer = pool._lane.After(IdleClose, () => CloseIfIdle(generation));
        }

        private void CancelIdleTimerLocked()
        {
            _idleGeneration++;
            _idleTimer?.Dispose();
            _idleTimer = null;
        }

        private void CloseIfIdle(long generation)
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pool._gate)
            {
                if (pool._disposed) return;
                lock (_lock)
                {
                    if (generation != _idleGeneration || _pendingWords != 0 || _retired || _state.Phase != WarmSessionPhase.Ready) return;
                    _retired = true;
                }
                if (pool._sessions.TryGetValue(Key, out var current) && ReferenceEquals(current, this))
                    pool._sessions.Remove(Key);
                pool._closing[Key] = closed.Task;
            }
            // Shutdown waits for the parser to exit, so it uses the lane's blocking call (inline when stepped).
            _ = pool._lane.Block("idle-close", () =>
            {
                try { Shutdown(); }
                finally
                {
                    lock (pool._gate)
                        if (pool._closing.TryGetValue(Key, out var held) && ReferenceEquals(held, closed.Task)) pool._closing.Remove(Key);
                    closed.TrySetResult();
                }
            });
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
            try
            {
                if (pool._executable is null)
                {
                    Fail("parser-unavailable", PanGlossExecutable.NotFoundMessage);
                    return;
                }
                LoadTimeoutDiagnostic? previousTimeout = null;
                for (var attempt = 1; attempt <= MaxLoadAttempts; attempt++)
                {
                    if (IsRetired) return;
                    using var timeout = new Deadline(pool._lane, HangStop);
                    var result = await StartAndAwaitReadyAsync(timeout.Token, frame, attempt, previousTimeout?.ProcessId).ConfigureAwait(false);
                    if (result.Kind != LoadAttemptKind.TimedOut) return;
                    if (IsRetired) return;
                    if (result.Timeout is null)
                    {
                        Fail("load-timeout",
                            $"The parser did not finish loading within {HangStop.TotalSeconds:0.#} seconds.");
                        return;
                    }
                    if (attempt < MaxLoadAttempts)
                    {
                        previousTimeout = result.Timeout;
                        continue;
                    }
                    Fail("load-timeout", FormatFinalLoadTimeoutMessage(previousTimeout, result.Timeout));
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                Fail("load-timeout",
                    $"The parser did not finish loading within {HangStop.TotalSeconds:0.#} seconds.");
            }
            catch (Exception exception)
            {
                Fail("load-failed", exception.Message);
            }
        }

        private bool IsRetired { get { lock (_lock) return _retired; } }

        private static string FormatFinalLoadTimeoutMessage(LoadTimeoutDiagnostic? first, LoadTimeoutDiagnostic second)
        {
            var limit = HangStop.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            if (first is null)
                return $"The parser did not finish loading within {limit} seconds. {second.FormatSummary()}.";
            return $"The parser did not finish loading within {limit} seconds after {MaxLoadAttempts} attempts. " +
                   $"Attempt 1: {first.FormatSummary()}. Attempt 2: {second.FormatSummary()}.";
        }

        private enum LoadAttemptKind { Ready, Failed, TimedOut }

        private readonly record struct LoadAttemptResult(LoadAttemptKind Kind, LoadTimeoutDiagnostic? Timeout = null)
        {
            public static readonly LoadAttemptResult Ready = new(LoadAttemptKind.Ready);
            public static readonly LoadAttemptResult Failed = new(LoadAttemptKind.Failed);
            public static LoadAttemptResult TimedOut(LoadTimeoutDiagnostic? diagnostic = null) => new(LoadAttemptKind.TimedOut, diagnostic);
        }

        private sealed record LoadTimeoutDiagnostic(int ProcessId, TimeSpan Age, string? LastStderr, int Attempt, int MaxAttempts)
        {
            public string FormatSummary()
            {
                var ageSeconds = Math.Max(0, Age.TotalSeconds).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                var stderr = LastStderr ?? "none";
                return $"pid={ProcessId}, age={ageSeconds}s, stderr={stderr}";
            }

            public string FormatForLog(bool retired, bool willReplace)
            {
                if (retired)
                    return $"load-timeout (attempt {Attempt}/{MaxAttempts}): {FormatSummary()}; session retired while loading";
                return willReplace
                    ? $"load-timeout (attempt {Attempt}/{MaxAttempts}): {FormatSummary()}; killed and replacing once"
                    : $"load-timeout (attempt {Attempt}/{MaxAttempts}): {FormatSummary()}; replacement also timed out, giving up";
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

        private async Task<LoadAttemptResult> StartAndAwaitReadyAsync(CancellationToken token, PanGlossInvocationStore.Frame frame,
            int attempt, int? replacedProcessId)
        {
            var executable = pool._executable!;
            var job = PanGlossContainment.CreateJob(pool._options.MemoryCeilingBytes);
            lock (_lock)
            {
                if (_retired) { job.Dispose(); return LoadAttemptResult.Failed; }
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
                return LoadAttemptResult.Failed;
            }
            if (!surface.IsValid)
            {
                Fail("serve-unsupported", surface.Message);
                return LoadAttemptResult.Failed;
            }
            if (surface.Capabilities is null || !surface.Capabilities.Commands.TryGetValue("serve", out var serve) ||
                serve.Hidden || surface.Capabilities.ServeSchemaVersion != ServeSchemaVersion)
            {
                Fail("serve-unsupported", "This parser has no resident-session mode (serve schema version " +
                    $"{ServeSchemaVersion}), so words run one process each.");
                return LoadAttemptResult.Failed;
            }

            Capabilities = surface.Capabilities;
            // Each parse sends its own limit, which can only tighten the server's, so the server's is lifted.
            List<string> serveArguments = ["serve", "--project", GrammarPath, "--work-cap", "unbounded"];
            PanGlossRequest.AddListedStemRefusal(serveArguments, Refused && ListedStemGuesses.GuessesRoots(GrammarPath));
            var spec = new ProcessSpec(executable, serveArguments);
            ResidentChild child;
            using var record = PanGlossSpawnRecord.Begin("serve", "serve", spec.ToStartInfo(), frame);
            var startedTimestamp = pool._lane.Clock.GetTimestamp();
            try { child = new ChildProcesses(job).Start(spec); }
            catch (ProcessStartFailedException exception)
            {
                record.NotStarted(exception.Message);
                Fail("serve-start-failed", $"Could not start '{executable}': {exception.Message}");
                return LoadAttemptResult.Failed;
            }
            CostTally.CountParserProcess();
            _serveArgv = serveArguments.Prepend(executable).ToArray();
            _serveVersion = ParserExecutableIdentity.CachedVersion(executable);
            var reader = new TerminatedLineReader(child.Output, PanGlossProcessEnvironment.StreamEncoding);
            Task<string> stderrTask;
            lock (_lock)
            {
                if (_retired)
                {
                    record.Cancelled(child.Id, "session retired while starting");
                    child.Dispose();
                    return LoadAttemptResult.Failed;
                }
                _child = child;
                _reader = reader;
                stderrTask = child.ReadStandardErrorAsync();
                _stderr = stderrTask;
            }
            _ = RealLane.Instance.Block("exit-watch", () =>
            {
                try { child.Exited.GetAwaiter().GetResult(); }
                catch (Exception) { }
                OnExited(child);
            });
            // Stop the child on timeout to unblock ReadLineAsync, keeping handles open until stderr is drained.
            var stopCompleted = 0;
            using var registration = token.Register(() =>
            {
                try
                {
                    if (StopAndWait(child, pool._options.KillWait, ProjectKey, Key))
                        Interlocked.Exchange(ref stopCompleted, 1);
                    else
                        DisposeAttemptHandles(child, job);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException
                    or AggregateException or System.ComponentModel.Win32Exception)
                {
                    Trace.TraceWarning("Stopping the timed-out resident parser (pid {0}) failed: {1}", child.Id, exception.Message);
                    DisposeAttemptHandles(child, job);
                }
            });
            string? line;
            try { line = await reader.ReadLineAsync().ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                line = null;
            }
            // The load limit is disarmed before Ready is published, so it cannot kill a session that words may use.
            registration.Dispose();
            if (token.IsCancellationRequested)
            {
                var age = pool._lane.Clock.GetElapsedTime(startedTimestamp);
                if (age < TimeSpan.Zero) age = TimeSpan.Zero;
                var lastStderr = Volatile.Read(ref stopCompleted) == 1
                    ? DrainDiagnosticStderr(stderrTask, TimeSpan.FromSeconds(2))
                    : null;
                DisposeAttemptHandles(child, job);
                var diagnostic = new LoadTimeoutDiagnostic(child.Id, age, lastStderr, attempt, MaxLoadAttempts);
                var retired = IsRetired;
                var willReplace = attempt < MaxLoadAttempts && !retired;
                var logDetail = diagnostic.FormatForLog(retired, willReplace);
                record.LoadTimedOut(child.Id, logDetail);
                Trace.TraceWarning("WarmPanGlossPool project '{0}': {1}", ProjectKey, logDetail);
                return LoadAttemptResult.TimedOut(diagnostic);
            }
            if (line is null)
            {
                var died = Died();
                if (IsRetired) record.Cancelled(child.Id, "session retired while loading");
                else record.LoadFailed(child.Id, $"{died.Code}: {died.Message}");
                Fail(died.Code, died.Message);
                return LoadAttemptResult.Failed;
            }
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "fatal")
                {
                    var code = root.TryGetProperty("code", out var c) ? c.GetString() ?? "fatal" : "fatal";
                    var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "The parser failed to load." : "The parser failed to load.";
                    record.LoadFailed(child.Id, $"{code}: {message}");
                    Fail(code, message);
                    return LoadAttemptResult.Failed;
                }
                if (type == "ready" && root.TryGetProperty("schema", out var schema) &&
                    schema.ValueKind == JsonValueKind.String && schema.GetString() == PanGlossInterfaceVersions.ServeSchemaId &&
                    root.TryGetProperty("schemaVersion", out var p) && p.TryGetInt32(out var version) &&
                    version == ServeSchemaVersion)
                {
                    var loadElapsed = pool._lane.Clock.GetElapsedTime(startedTimestamp);
                    if (loadElapsed < TimeSpan.Zero) loadElapsed = TimeSpan.Zero;
                    var loadSeconds = loadElapsed.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                    var detail = replacedProcessId is { } replaced
                        ? $"resident process started after replacing timed-out pid {replaced}; loaded in {loadSeconds}s; each request it answers is recorded as a serve-request with this process id"
                        : $"resident process started; loaded in {loadSeconds}s; each request it answers is recorded as a serve-request with this process id";
                    record.Resident(child.Id, detail);
                    SetState(WarmSessionState.Ready);
                    lock (_lock) ArmIdleTimerLocked();
                    _loaded.TrySetResult(WarmSessionState.Ready);
                    return LoadAttemptResult.Ready;
                }
                var protocolMessage = $"The parser's first line was not a {PanGlossInterfaceVersions.ServeSchemaId} ready line of schema version {ServeSchemaVersion}.";
                record.LoadFailed(child.Id, "serve-protocol: " + protocolMessage);
                Fail("serve-protocol", protocolMessage);
            }
            catch (JsonException)
            {
                const string protocolMessage = "The parser's first line was not JSON.";
                record.LoadFailed(child.Id, "serve-protocol: " + protocolMessage);
                Fail("serve-protocol", protocolMessage);
            }
            return LoadAttemptResult.Failed;
        }

        private void DisposeAttemptHandles(ResidentChild child, PanGlossContainmentJob job)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_child, child))
                {
                    _child = null;
                    _reader = null;
                    _stderr = null;
                }
                if (ReferenceEquals(_job, job)) _job = null;
            }
            try
            {
                job.Dispose();
                child.Dispose();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                or AggregateException or System.ComponentModel.Win32Exception)
            {
                Trace.TraceWarning("Disposing the timed-out resident parser (pid {0}) failed: {1}", child.Id, exception.Message);
            }
        }

        private static string? DrainDiagnosticStderr(Task<string> stderr, TimeSpan wait)
        {
            try
            {
                if (stderr.Wait(wait)) return SanitizeDiagnosticSnippet(stderr.Result);
            }
            catch (Exception exception) when (exception is AggregateException or InvalidOperationException or IOException or ObjectDisposedException) { }
            return null;
        }

        public Task<WarmParseResult> ParseAsync(string word, bool traceDetails, ParserWorkLimit? limit,
            CancellationToken cancellationToken) =>
            ExchangeAsync("warm-parse", id => ParseLine(id, word, traceDetails, limit),
                ReadParseReply, (code, message) => new WarmParseResult.Fallback(code, message),
                () => new WarmParseResult.Cancelled(), cancellationToken);

        // The limit rides on the request: none names the parser's own default and unbounded sends no limit at all.
        private static string ParseLine(string id, string word, bool traceDetails, ParserWorkLimit? limit)
        {
            var work = limit is null ? ParserDefaultWork : limit.Work;
            return work is { } steps
                ? JsonSerializer.Serialize(new { id, op = "parse", word, traceDetails, morphOccurrences = traceDetails, maxWork = steps })
                : JsonSerializer.Serialize(new { id, op = "parse", word, traceDetails, morphOccurrences = traceDetails });
        }

        public Task<WarmGenerateResult> GenerateAsync(ServeGenerateRequest request, CancellationToken cancellationToken) =>
            ExchangeAsync("warm-generate", request.ToLine, ReadGenerateReply,
                (code, message) => new WarmGenerateResult.Failed(code, message),
                () => new WarmGenerateResult.Cancelled(), cancellationToken);

        public Task<WarmMatchResult> MatchAsync(ServeMatchRequest request, CancellationToken cancellationToken) =>
            ExchangeAsync("warm-match", request.ToLine, ReadMatchReply,
                (code, message) => new WarmMatchResult.Failed(code, message),
                () => new WarmMatchResult.Cancelled(), cancellationToken, request.Timeout(HangStop));

        public Task<WarmEffectsResult> EffectsAsync(ServeEffectsRequest request, CancellationToken cancellationToken) =>
            ExchangeAsync("warm-effects", request.ToLine, ReadEffectsReply,
                (code, message) => new WarmEffectsResult.Failed(code, message),
                () => new WarmEffectsResult.Cancelled(), cancellationToken, request.Timeout(HangStop));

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

        public Task<WarmMatchResult> TemplatesAsync(bool includeDerivation, CancellationToken cancellationToken) =>
            ExchangeAsync("warm-templates", id => ServeTemplatesRequest.ToLine(id, includeDerivation), ReadMatchReply,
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

        // One request and its reply on the resident process; callers take turns on the session.
        private async Task<T> ExchangeAsync<T>(string label, Func<string, string> requestLine,
            Func<JsonElement, TimeSpan, T> read, Func<string, string, T> failed, Func<T> cancelled,
            CancellationToken cancellationToken, TimeSpan? timeout = null)
        {
            var frame = PanGlossInvocationStore.Capture();
            // The one caller using the session runs; every other waits here, honouring its own cancel.
            await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await RequestAsync(label, frame, requestLine, read, failed, cancelled, cancellationToken,
                    timeout ?? HangStop).ConfigureAwait(false);
            }
            finally
            {
                _requests.Release();
            }
        }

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
            lock (_lock) processId = _child?.Id ?? 0;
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
                outcome = PanGlossServeRequestRecord.OutcomeOf(exception);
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
            ResidentChild? child;
            TerminatedLineReader? reader;
            lock (_lock) { child = _child; reader = _reader; }
            if (State.Phase != WarmSessionPhase.Ready || child is null || reader is null)
                return failed("session-ended", "The resident parser is no longer running.");
            var id = Interlocked.Increment(ref pool._nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var clock = Stopwatch.StartNew();
            using var registration = token.Register(() => Kill(WarmSessionState.Idle, raise: true));
            var timedOut = false;
            using var deadline = new Deadline(TimingLanes.Current, limit);
            using var deadlineRegistration = deadline.Token.Register(() =>
            {
                timedOut = true;
                Fail(ParseTimedOut.Code, ParseTimedOut.Message(limit));
            });
            try
            {
                var bytes = PanGlossProcessEnvironment.StreamEncoding.GetBytes(requestLine(id) + "\n");
                await child.Input.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                await child.Input.FlushAsync(CancellationToken.None).ConfigureAwait(false);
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
            ResidentChild? child;
            Task<string>? stderr;
            lock (_lock) { child = _child; stderr = _stderr; }
            try
            {
                if (child is not null)
                {
                    child.Exited.Wait(TimeSpan.FromSeconds(5));
                    if (child.MemoryKill is { } kill) return ("memory-ceiling", kill.Describe());
                }
            }
            catch (Exception exception) when (exception is AggregateException or InvalidOperationException or IOException) { }
            string detail = string.Empty;
            try { if (stderr is not null && stderr.Wait(TimeSpan.FromSeconds(2))) detail = stderr.Result.Trim(); }
            catch (AggregateException) { }
            return ("process-exited", "The resident parser stopped unexpectedly." +
                (detail.Length == 0 ? string.Empty : " " + detail));
        }

        private void OnExited(ResidentChild child)
        {
            lock (_lock)
            {
                if (_retired || !ReferenceEquals(_child, child) || _state.Phase != WarmSessionPhase.Ready) return;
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
                if (state.Phase == WarmSessionPhase.Failed) _failedUtc = pool._lane.Clock.GetUtcNow();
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
            ResidentChild? child;
            lock (_lock)
            {
                job = _job;
                child = _child;
                if (state is not null)
                {
                    CancelIdleTimerLocked();
                    if (_state.Phase == WarmSessionPhase.Failed && state.Phase == WarmSessionPhase.Idle) { }
                    else
                    {
                        _state = state;
                        if (state.Phase == WarmSessionPhase.Failed) _failedUtc = pool._lane.Clock.GetUtcNow();
                    }
                    if (state.Phase == WarmSessionPhase.Idle) _retired = true;
                }
            }
            try
            {
                if (child is not null) StopAndWait(child, pool._options.KillWait, ProjectKey, Key);
                job?.Dispose();
                child?.Dispose();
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
            ResidentChild? child;
            lock (_lock) { child = _child; _retired = true; _state = WarmSessionState.Idle; CancelIdleTimerLocked(); }
            try { child?.Input.Dispose(); child?.Exited.Wait(TimeSpan.FromSeconds(2)); }
            catch (Exception exception) when (exception is AggregateException or IOException or ObjectDisposedException) { }
            Kill(null, raise: false);
            pool.Raise(ProjectKey, WarmSessionState.Idle);
        }
    }
}
