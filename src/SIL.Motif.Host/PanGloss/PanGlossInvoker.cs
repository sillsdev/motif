using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Host;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Processes;
using SIL.Motif.Host.Timing;

using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Runs the <c>pangloss</c> executable under a machine-wide capacity lease and one containment job, drains both
/// streams, applies the relevant wall-clock deadline, and returns an outcome for whatever happened.
/// </summary>
/// <remarks>
/// <para>
/// The default cap is the parser's own ratified execution limit rather than a number Motif chose. A batch
/// without a per-word time limit has no wall-clock deadline and remains cancellable. The per-word limit is a
/// <see cref="PanGlossRequest.Batch"/> argument and bounds a word, not the process, so a batch with one is allowed
/// the default cap plus that limit for every word it names: a large word list is never killed for its size.
/// </para>
/// </remarks>
public sealed partial class PanGlossInvoker : IPanGlossInvoker, IDisposable
{
    private static bool IsFwData(string path) =>
        string.Equals(Path.GetExtension(path), ".fwdata", StringComparison.OrdinalIgnoreCase);

    // A project's identity includes its writing-system LDML; a backup or snapshot is one self-contained file.
    internal static string SourceDigest(string path) =>
        IsFwData(path) ? BatchInvocationEvidence.DigestSource(path) : BatchInvocationEvidence.DigestFile(path);

    private static void CopySource(string from, string to, bool isFwData)
    {
        if (isFwData) AssessmentSourceFolders.Copy(from, to);
        else File.Copy(from, to, overwrite: false);
    }

    /// <summary>The parser's ratified execution limit for invocations that need a default deadline.</summary>
    public static readonly TimeSpan DefaultWallClockCap = TimeSpan.FromMinutes(10);

    private readonly string? _executable;
    private readonly MachinePanGlossQueue _queue;
    private readonly SemaphoreSlim _surfaceGate = new(1, 1);
    private readonly Dictionary<string, PanGlossSurfaceCheck> _surfaceChecks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Locates the executable and competes for the machine's real parser slots.</summary>
    public PanGlossInvoker() : this(PanGlossExecutable.TryLocate(), new MachinePanGlossQueue())
    {
    }

    /// <summary>Uses an explicitly selected parser path, or reports that the parser is unavailable.</summary>
    public PanGlossInvoker(string? executablePath) : this(executablePath, new MachinePanGlossQueue())
    {
    }

    /// <summary>An explicit executable (or none) and an explicit queue, so a test can isolate both.</summary>
    internal PanGlossInvoker(string? executablePath, MachinePanGlossQueue queue)
    {
        _executable = executablePath;
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
    }

    // The project whose setting these parses follow; none for an invoker that parses no words.
    private string? _project;

    /// <summary>
    /// An invoker for one project's parses, on the same parser and queue, following that project's
    /// <see cref="ListedStemGuesses"/> setting.
    /// </summary>
    public PanGlossInvoker ForProject(string fwDataPath) => new(_executable, _queue) { _project = fwDataPath };

    // Set to reproduce saved answers under the setting they were made with, whatever the project says now.
    private bool? _refusal;

    internal PanGlossInvoker WithListedStemRefusal(bool refused) => new(_executable, _queue) { _refusal = refused };

    /// <inheritdoc />
    public bool RefusesListedStemGuesses =>
        _refusal ?? (_project is { } project && ListedStemGuesses.RefusedFor(project));

    /// <inheritdoc />
    public bool ExecutableMissing => _executable is null;

    /// <inheritdoc />
    public string? ExecutableSha256
    {
        get
        {
            if (_executable is null) return null;
            try
            {
                return File.Exists(_executable)
                    ? ListedStemGuesses.ParserKeyOfFile(_executable, RefusesListedStemGuesses)
                    : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <inheritdoc />
    public string? ExecutablePath => _executable is null ? null : MachineScope.FullPath(_executable);

    /// <inheritdoc />
    public string? ReadExecutableVersion()
    {
        if (_executable is null) return null;
        try
        {
            if (!File.Exists(_executable)) return null;
            var version = ParserExecutableIdentity.CheckVersion(_executable, fresh: false).Version;
            return version == "unavailable" ? null : version;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The most words a word-set Batch may name to queue in the small lane when no command's own list admits it,
    /// as for a Trial's batches.
    /// </summary>
    internal const int SmallBatchWordLimit = 500;

    /// <summary>The most such a Batch's words times its per-word limit may come to.</summary>
    internal static readonly TimeSpan SmallBatchTimeLimit = TimeSpan.FromMinutes(90);

    /// <summary>Reads of the grammar or of a few words are small; parsing a corpus is batch work.</summary>
    /// <remarks>
    /// Batch work is a large word-set Batch, every screen, a grammar check that compares all stored analyses, and a
    /// generation of more than <see cref="SmallBatchWordLimit"/> lines, as each of those grows with the corpus.
    /// A word-set Batch is small only when its caller records admissions, so the overlap is never silent, and either
    /// the command's own word list is short (<see cref="PanGlossSlotWait.CollectForWords"/>) or the batch is within
    /// <see cref="SmallBatchWordLimit"/> and <see cref="SmallBatchTimeLimit"/>. How long it then holds the lane is
    /// bounded by <see cref="MachinePanGlossQueue.SmallLaneBound"/>, not by these.
    /// </remarks>
    internal static PanGlossJobClass JobClassFor(PanGlossRequest request) => request switch
    {
        PanGlossRequest.Batch batch when PanGlossSlotWait.CurrentLog is { } log &&
            (log.SmallByList || batch.PerWordLimit is { } limit && batch.Words.Count <= SmallBatchWordLimit &&
                limit.TotalMilliseconds * batch.Words.Count <= SmallBatchTimeLimit.TotalMilliseconds) =>
            PanGlossJobClass.Small,
        PanGlossRequest.Trace or PanGlossRequest.RejectionTrace or PanGlossRequest.WhyNot => PanGlossJobClass.Diagnostic,
        PanGlossRequest.ImportDigest or PanGlossRequest.PhonologyExamples => PanGlossJobClass.Small,
        PanGlossRequest.GrammarHealth { StoredAnalyses: not StoredAnalysisComparison.All } => PanGlossJobClass.Small,
        PanGlossRequest.GenerateRequests { Lines.Count: <= SmallBatchWordLimit } => PanGlossJobClass.Small,
        _ => PanGlossJobClass.Batch,
    };

    /// <summary>
    /// Holds the batch slots acquired by the first batch request in this async flow until disposed,
    /// preventing tail phases of the same assessment from losing their slots between calls.
    /// </summary>
    internal IAsyncDisposable BeginBatchLeaseScope() => _queue.BeginBatchLeaseScope();

    /// <inheritdoc />
    public async Task<PanGlossOutcome> RunAsync(
        PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
    {
        var early = Prepare(ref request, label, wallClockCap, out var cap);
        if (early is not null) return early;
        var jobClass = JobClassFor(request);
        // A small batch on a kept slot runs as a whole-corpus one does, so it counts toward the turn and gives way.
        if (request is PanGlossRequest.Batch batch)
            return jobClass == PanGlossJobClass.Small && _queue.HeldTurn() is null
                ? await RunSmallBatchAsync(batch, label, cap, wallClockCap, cancellationToken).ConfigureAwait(false)
                : await AdmitBatchAsync(batch, label, cap, cancellationToken).ConfigureAwait(false);
        var ran = false;
        var outcome = await AdmitAsync(request, label, cap, jobClass, cancellationToken, onParserRan: () => ran = true)
            .ConfigureAwait(false);
        // A big grammar can need more than the small lane allows; these have no finished words to keep.
        if (jobClass == PanGlossJobClass.Small && request is PanGlossRequest.GrammarHealth or PanGlossRequest.ImportDigest
                or PanGlossRequest.PhonologyExamples or PanGlossRequest.GenerateRequests &&
            // As for a batch, a probe that ran out of memory first is the run's failure, not the lane's.
            LeftSmallLane(outcome, boundReached: false, dispatched: ran) is { } why)
        {
            Tell($"motif: the parser run {why}, so it runs again in the whole-corpus lane.");
            return await AdmitAsync(request, label, cap, PanGlossJobClass.Batch, cancellationToken).ConfigureAwait(false);
        }
        return outcome;
    }

    private async Task<PanGlossOutcome> AdmitAsync(PanGlossRequest request, string label, TimeSpan cap,
        PanGlossJobClass jobClass, CancellationToken cancellationToken, Action? onSmallLane = null,
        Action? onParserRan = null)
    {
        var cleanup = PanGlossCleanupScope.Current;
        var frame = PanGlossInvocationStore.Capture();
        try
        {
            return await _queue.RunAsync(label,
                (containment, token) => ExecuteAsync(request, label, cleanup, frame, containment, cap, token, onParserRan),
                cancellationToken, request.OnAdmissionWait, jobClass,
                (request as PanGlossRequest.Batch)?.Words.Count ?? 0, onSmallLane).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new PanGlossOutcome.Cancelled();
        }
        catch (PanGlossSlotsBusyException busy)
        {
            return new PanGlossOutcome.Unavailable(busy.Message) { SlotsBusy = true };
        }
        catch (ParserTerminationUnconfirmedException unconfirmed)
        {
            return new PanGlossOutcome.Incomplete(unconfirmed.Message, string.Empty)
                { Cause = PanGlossIncompleteCause.Infrastructure, TerminationUnconfirmed = true };
        }
    }

    /// <summary>
    /// Runs small requests one after another under a single machine-slot admission, so a caller that needs two answers
    /// (such as both sides of a comparison) waits behind other jobs once. Stops at the first outcome that is not
    /// <see cref="PanGlossOutcome.Completed"/>; later requests then have no outcome.
    /// </summary>
    public async Task<IReadOnlyList<PanGlossOutcome>> RunAllAsync(
        IReadOnlyList<(PanGlossRequest Request, string Label)> requests, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0) return [];
        var prepared = new List<(PanGlossRequest Request, TimeSpan Cap, PanGlossJobClass JobClass)>();
        foreach (var (item, label) in requests)
        {
            var request = item;
            if (Prepare(ref request, label, null, out var cap) is { } early) return [early];
            var jobClass = JobClassFor(request);
            if (jobClass is not (PanGlossJobClass.Small or PanGlossJobClass.Diagnostic))
                throw new ArgumentException("Only small requests share one admission.", nameof(requests));
            prepared.Add((request, cap, jobClass));
        }
        var laneClass = prepared.All(item => item.JobClass == PanGlossJobClass.Diagnostic)
            ? PanGlossJobClass.Diagnostic : PanGlossJobClass.Small;
        var labels = requests.Select(item => item.Label).ToArray();
        var cleanup = PanGlossCleanupScope.Current;
        var frame = PanGlossInvocationStore.Capture();
        try
        {
            return await _queue.RunAsync(string.Join("+", requests.Select(item => item.Label)),
                async (containment, token) =>
                {
                    var outcomes = new List<PanGlossOutcome>();
                    for (var index = 0; index < prepared.Count; index++)
                    {
                        var (request, cap, _) = prepared[index];
                        var outcome = await ExecuteAsync(request, labels[index], cleanup, frame, containment, cap, token).ConfigureAwait(false);
                        outcomes.Add(outcome);
                        if (outcome is not PanGlossOutcome.Completed) break;
                    }
                    return (IReadOnlyList<PanGlossOutcome>)outcomes;
                },
                cancellationToken, prepared[0].Request.OnAdmissionWait, laneClass, 0).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return [new PanGlossOutcome.Cancelled()];
        }
        catch (PanGlossSlotsBusyException busy)
        {
            return [new PanGlossOutcome.Unavailable(busy.Message) { SlotsBusy = true }];
        }
        catch (ParserTerminationUnconfirmedException unconfirmed)
        {
            return [new PanGlossOutcome.Incomplete(unconfirmed.Message, string.Empty)
                { Cause = PanGlossIncompleteCause.Infrastructure, TerminationUnconfirmed = true }];
        }
    }

    /// <summary>
    /// Runs one request at once, contained and recorded as <see cref="RunAsync"/> does, but takes no machine slot and
    /// does not read the parser's <c>--describe</c>. It is for the parse index and grammar digest reads, so that a query
    /// or a committed Apply does not wait behind a running Trial or Assess; the caller checks the parser's version.
    /// </summary>
    internal static async Task<PanGlossOutcome> RunUnadmittedAsync(string executable, PanGlossRequest request, string label,
        CancellationToken cancellationToken, TimeSpan wallClockCap)
    {
        request.Validate();
        // PanGloss fails the option on a grammar that does not guess, such as a copy older than the live project.
        if (request.ParsedGrammar is { } grammar && request.RefuseListedStemGuesses && !ListedStemGuesses.GuessesRoots(grammar))
            request = request with { RefuseListedStemGuesses = false };
        OpenProjects.WatchedForTests.Value?.AtParserWait(label);
        var frame = PanGlossInvocationStore.Capture();
        PanGlossContainmentJob job;
        try { job = PanGlossContainment.CreateJob(PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Small)); }
        catch (PanGlossMemoryLimitSettingException exception) { return new PanGlossOutcome.Unavailable(exception.Message); }
        using var containment = job;
        var note = new PanGlossInvocationNote { Version = ParserExecutableIdentity.CachedVersion(executable) };
        PanGlossOutcome outcome;
        try
        {
            outcome = await LaunchAsync(executable, request, containment, wallClockCap, cancellationToken, note: note)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = new PanGlossOutcome.Cancelled();
        }
        catch (Exception exception)
        {
            frame.Append(Unfinished(note, label, request, exception));
            throw;
        }
        frame.Append(note.ToRecord(label, request, outcome));
        return outcome;
    }

    /// <summary>Validates and freezes a request; returns an outcome when it cannot run at all.</summary>
    private PanGlossOutcome? Prepare(ref PanGlossRequest request, string label, TimeSpan? wallClockCap, out TimeSpan cap)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(label)) throw new ArgumentException("Required.", nameof(label));
        if (request is PanGlossRequest.PhonologyExamples phonology)
            request = PhonologyInvocationInputs.Freeze(phonology);
        cap = ResolveWallClockCap(request, wallClockCap);
        if (cap != Timeout.InfiniteTimeSpan && cap <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(wallClockCap), "A cap must be positive or infinite.");
        if (request is not PanGlossRequest.PhonologyExamples) request.Validate();

        if (_executable is null)
            return new PanGlossOutcome.Unavailable(MissingExecutableMessage) { ExecutableMissing = true };
        try { _ = PanGlossMemoryLimit.FromEnvironment(); }
        catch (PanGlossMemoryLimitSettingException exception) { return new PanGlossOutcome.Unavailable(exception.Message); }
        return null;
    }

    /// <summary>Runs one request and leaves one invocation record, whatever its subcommand.</summary>
    private async Task<PanGlossOutcome> ExecuteAsync(PanGlossRequest request, string label, PanGlossCleanupScope? cleanup,
        PanGlossInvocationStore.Frame frame, PanGlossContainmentJob containment, TimeSpan cap, CancellationToken token,
        Action? onParserRan = null)
    {
        var note = new PanGlossInvocationNote();
        PanGlossOutcome outcome;
        try { outcome = await ExecuteCoreAsync(request, cleanup, containment, cap, token, note).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            frame.Append(note.ToRecord(label, request, new PanGlossOutcome.Cancelled()));
            throw;
        }
        catch (Exception exception)
        {
            frame.Append(Unfinished(note, label, request, exception));
            throw;
        }
        frame.Append(note.ToRecord(label, request, outcome));
        // Only the requested command sets an exit code; the probes before it set none.
        if (note.ExitCode is not null) onParserRan?.Invoke();
        return outcome;
    }

    private static PanGlossInvocation Unfinished(PanGlossInvocationNote note, string label, PanGlossRequest request,
        Exception exception) => note.ToRecord(label, request.Subcommand, "incomplete", "failure", exception.Message,
        (request as PanGlossRequest.Screen)?.KeptScratch);

    private async Task<PanGlossOutcome> ExecuteCoreAsync(PanGlossRequest request, PanGlossCleanupScope? cleanup,
        PanGlossContainmentJob containment, TimeSpan cap, CancellationToken token, PanGlossInvocationNote note)
    {
        var executable = _executable!;
        note.Version = ParserExecutableIdentity.CachedVersion(executable);
        using var cleanupScope = PanGlossCleanupScope.Use(cleanup);
        try
        {
            var surface = await VerifySurfaceAsync(executable, containment, token).ConfigureAwait(false);
            // PanGloss fails the option on a grammar that does not guess, such as a copy older than the live project.
            if (request.ParsedGrammar is { } grammar)
                request = request with
                {
                    RefuseListedStemGuesses = RefusesListedStemGuesses && ListedStemGuesses.GuessesRoots(grammar),
                };
            var effectiveRequest = request is PanGlossRequest.Batch batch &&
                surface.Capabilities?.Commands.TryGetValue("batch", out var batchCommand) == true
                    ? batch with
                    {
                        WorkColumns = surface.Capabilities.BatchTsv >= PanGlossInterfaceVersions.BatchTsvWorkColumnsVersion &&
                            batchCommand.Flags.ContainsKey("--work-columns"),
                        // PanGloss fails --screen-first together with the option, so the whole list is parsed.
                        ScreenFirst = batch.ScreenFirst && !batch.RefuseListedStemGuesses &&
                            batchCommand.Flags.ContainsKey("--screen-first"),
                    }
                    : request;
            if (request is PanGlossRequest.WhyNot whyNot && surface.IsValid && surface.Capabilities is { } described)
            {
                if (described.WhyNotRefusal() is { } incapable)
                    return new PanGlossOutcome.Unavailable(
                        $"The installed PanGloss ('{executable}') cannot answer why-not: {incapable}.")
                        { Containment = containment.Report, MissingCapability = "why-not" };
                if (described.GuidChoiceRefusal(whyNot.Candidates) is { } noGuidChoices)
                    return new PanGlossOutcome.Unavailable(
                        $"The installed PanGloss ('{executable}') cannot read a choice named by guid alone: {noGuidChoices}.")
                        { Containment = containment.Report, MissingCapability = "why-not-guid-choices" };
                effectiveRequest = whyNot with { AnswerableKinds = described.WhyNot!.Kinds };
            }
            if (request is PanGlossRequest.RejectionTrace describedTrace && surface.IsValid &&
                surface.Capabilities is { DiagnosticRejectReasons: { } reasons })
                effectiveRequest = describedTrace with { DescribedRejectReasons = reasons };
            var admission = PanGlossSurface.CheckRequest(executable, effectiveRequest, surface);
            if (admission.Failure is { } probeFailure)
                return probeFailure with { Containment = containment.Report };
            if (!admission.IsValid)
                return new PanGlossOutcome.Unavailable(admission.Message)
                    { Containment = containment.Report };
            if (request is PanGlossRequest.Batch)
            {
                var version = await ParserExecutableIdentity.ReadVersionAsync(executable, containment, token).ConfigureAwait(false);
                // A failed probe is left to the check after the run, which reports it.
                if (PanGlossInterfaceVersions.BatchVersionRefusal(version.Version) is { } tooOld)
                    return new PanGlossOutcome.Unavailable(tooOld) { Containment = containment.Report };
            }
            var outcome = await LaunchWhereItFitsAsync(executable, effectiveRequest, containment, cap, token, note)
                .ConfigureAwait(false);
            return outcome with { Containment = containment.Report };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new PanGlossOutcome.Cancelled() { Containment = containment.Report };
        }
    }

    // A discarded batch runs in memory only when its words are few enough for it, and no batch is launched twice.
    private static async Task<PanGlossOutcome> LaunchWhereItFitsAsync(string executable, PanGlossRequest request,
        PanGlossContainmentJob containment, TimeSpan cap, CancellationToken token, PanGlossInvocationNote note)
    {
        if (request is not PanGlossRequest.Batch { Discarded: true, ArtifactDirectory: { } onDisk } batch ||
            RamScratch.TryLendForBatch(batch.Words.Count) is not { } memory)
            return await LaunchAsync(executable, request, containment, cap, token, note: note).ConfigureAwait(false);
        var kept = false;
        try
        {
            var inMemory = batch with { ArtifactDirectory = Path.Combine(memory.Path, Path.GetFileName(onDisk)) };
            var outcome = await LaunchAsync(executable, inMemory, containment, cap, token, note: note)
                .ConfigureAwait(false);
            if (outcome is PanGlossOutcome.Completed { ArtifactLease: { } lease })
            {
                lease.Folder = memory;
                kept = true;
            }
            return outcome;
        }
        finally
        {
            if (!kept) memory.Dispose();
        }
    }

    internal static TimeSpan ResolveWallClockCap(PanGlossRequest request, TimeSpan? wallClockCap) =>
        wallClockCap ?? request switch
        {
            PanGlossRequest.Batch { PerWordLimit: null } => Timeout.InfiniteTimeSpan,
            PanGlossRequest.Batch { PerWordLimit: { } limit } batch => BatchDeadline(batch.Words.Count, limit),
            PanGlossRequest.PhonologyExamples phonology => DefaultWallClockCap + TimeSpan.FromMilliseconds(phonology.Limits.TimeoutMs),
            _ => DefaultWallClockCap,
        };

    // Every word reaching its limit on one thread, plus the default for loading; past what a timer holds, none.
    private static TimeSpan BatchDeadline(int words, TimeSpan perWordLimit)
    {
        var ticks = (decimal)perWordLimit.Ticks * words + DefaultWallClockCap.Ticks;
        return ticks > LongestTimerDeadline.Ticks ? Timeout.InfiniteTimeSpan : TimeSpan.FromTicks((long)ticks);
    }

    private static readonly TimeSpan LongestTimerDeadline = TimeSpan.FromMilliseconds(int.MaxValue - 1);

    /// <summary>Releases the queue; a run still in flight completes or cancels on its own terms.</summary>
    public void Dispose()
    {
        _queue.Dispose();
    }

    private async Task<PanGlossSurfaceCheck> VerifySurfaceAsync(
        string executable, PanGlossContainmentJob containment, CancellationToken cancellationToken)
    {
        var path = MachineScope.FullPath(executable);
        await _surfaceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_surfaceChecks.TryGetValue(path, out var cached)) return cached;
            var check = await PanGlossSurface.CheckAsync(path, containment, cancellationToken).ConfigureAwait(false);
            if (check.Failure is null) _surfaceChecks[path] = check;
            return check;
        }
        finally
        {
            _surfaceGate.Release();
        }
    }

    /// <summary>
    /// The launch itself, after admission, under the supplied platform-specific containment job.
    /// </summary>
    internal static async Task<PanGlossOutcome> LaunchAsync(
        string executable, PanGlossRequest request, PanGlossContainmentJob containment, TimeSpan cap,
        CancellationToken cancellationToken, Action<int>? onStarted = null, PanGlossInvocationNote? note = null)
    {
        var outcome = await LaunchOnceAsync(executable, request, containment, cap, cancellationToken, onStarted, note,
            factsInMemory: true).ConfigureAwait(false);
        // The room estimate was short and memory filled while the facts were written, so they go to disk.
        if (request is PanGlossRequest.GrammarHealth { FactsContextJson: not null } &&
            outcome is PanGlossOutcome.Refused refused && PanGlossOutcome.RanOutOfRoom(refused.StandardError))
            return await LaunchOnceAsync(executable, request, containment, cap, cancellationToken, onStarted, note,
                factsInMemory: false).ConfigureAwait(false);
        return outcome;
    }

    private static async Task<PanGlossOutcome> LaunchOnceAsync(
        string executable, PanGlossRequest request, PanGlossContainmentJob containment, TimeSpan cap,
        CancellationToken cancellationToken, Action<int>? onStarted, PanGlossInvocationNote? note, bool factsInMemory)
    {
        if (request is PanGlossRequest.Import) CostTally.CountGrammarExport();
        var scratch = MachineScope.Scratch("SIL.Motif.PanGloss", Guid.NewGuid().ToString("N"));
        var retained = request is PanGlossRequest.Batch { ArtifactDirectory: not null } or PanGlossRequest.Facts or PanGlossRequest.GrammarHealth { FactsContextJson: not null };
        var created = false;
        var published = false;
        string? sourceDigest = null;
        string? executableDigest = null;
        string? wordsDigest = null;
        WorkerMutexOwner? sharedLease = null;
        ScratchFolder? factsFolder = null;
        var callersFolder = (request as PanGlossRequest.Batch)?.WorkDirectory;
        if (callersFolder is not null)
            scratch = MachineScope.FullPath(callersFolder);
        if (request is PanGlossRequest.Batch { ArtifactDirectory: { } artifactDirectory })
            scratch = MachineScope.FullPath(artifactDirectory);
        if (request is PanGlossRequest.Facts { ArtifactDirectory: { } factsArtifactDirectory })
            scratch = MachineScope.FullPath(factsArtifactDirectory);
        try
        {
            try
            {
                if (factsInMemory && request is PanGlossRequest.GrammarHealth { FactsContextJson: not null, GrammarPath: var factsSource } &&
                    (factsFolder = RamScratch.TryLendForFacts(factsSource)) is not null)
                    scratch = Path.Combine(factsFolder.Path, "facts");
                if (retained && Directory.Exists(scratch))
                    return new PanGlossOutcome.Unavailable($"The artifact directory already exists: '{scratch}'.");
                Directory.CreateDirectory(scratch);
                created = true;
                if (retained && request is PanGlossRequest.Batch batch)
                {
                    var stagedSource = batch.Discarded ? MachineScope.FullPath(batch.ProjectFilePath)
                        : Path.Combine(scratch, "source" + Path.GetExtension(batch.ProjectFilePath));
                    var isFwData = string.Equals(Path.GetExtension(batch.ProjectFilePath), ".fwdata", StringComparison.OrdinalIgnoreCase);
                    if (batch.SharedArtifactDirectory is { } sharedDirectory)
                    {
                        Directory.CreateDirectory(sharedDirectory);
                        sharedLease = AssessmentRunLock.CreateSharedSourceLock(sharedDirectory, exclusive: false);
                        while (!sharedLease.TryAcquire())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            cancellationToken.WaitHandle.WaitOne(AssessmentRunLock.RetryInterval);
                        }
                        try
                        {
                            stagedSource = isFwData ? AssessmentSourceFolders.Publish(sharedDirectory, batch.ProjectFilePath)
                                : SharedAssessmentArtifacts.Publish(sharedDirectory, batch.ProjectFilePath);
                            var publishedKey = isFwData
                                ? Path.GetFileName(Path.GetDirectoryName(stagedSource)!)
                                : Path.GetFileNameWithoutExtension(stagedSource);
                            if (isFwData) batch.OnSourcePublished?.Invoke(publishedKey);
                            batch.OnSharedArtifactPublished?.Invoke(publishedKey);
                        }
                        catch (InvalidDataException) { CopySource(batch.ProjectFilePath, stagedSource, isFwData); }
                    }
                    else if (!batch.Discarded) CopySource(batch.ProjectFilePath, stagedSource, isFwData);
                    var importedSnapshot = batch.ImportedSnapshot;
                    if (importedSnapshot is not null)
                    {
                        if (!importedSnapshot.Matches(stagedSource))
                            return new PanGlossOutcome.Incomplete("The imported snapshot's project changed before staging.", string.Empty);
                        if (!importedSnapshot.Ephemeral)
                        {
                            var stagedSnapshot = Path.Combine(scratch, "grammar-snapshot.json");
                            if (batch.SharedArtifactDirectory is { } snapshotDirectory)
                            {
                                try
                                {
                                    stagedSnapshot = SharedAssessmentArtifacts.Publish(snapshotDirectory, importedSnapshot.Path,
                                        importedSnapshot.TransferOwnership);
                                    batch.OnSharedArtifactPublished?.Invoke(Path.GetFileNameWithoutExtension(stagedSnapshot));
                                }
                                catch (InvalidDataException) { File.Copy(importedSnapshot.Path, stagedSnapshot, overwrite: false); }
                            }
                            else File.Copy(importedSnapshot.Path, stagedSnapshot, overwrite: false);
                            importedSnapshot = importedSnapshot with { Path = stagedSnapshot };
                            if (!importedSnapshot.Matches(stagedSource))
                                return new PanGlossOutcome.Incomplete("The imported snapshot changed while staging.", string.Empty);
                        }
                    }
                    request = batch with { ProjectFilePath = stagedSource, ImportedSnapshot = importedSnapshot };
                    sourceDigest = SourceDigest(stagedSource);
                    executableDigest = ListedStemGuesses.ParserKeyOfFile(executable, batch.RefuseListedStemGuesses);
                    if (batch.KeepStoppedRowsIn is not null)
                        request = (PanGlossRequest.Batch)request with
                        {
                            ResumeKey = ParseResumeStore.Key(importedSnapshot?.SnapshotSha256 ?? sourceDigest,
                                executableDigest, batch),
                        };
                    if (((PanGlossRequest.Batch)request).ResumeKey is { } resumable) batch.OnResumeKey?.Invoke(resumable);
                }
                if (request is PanGlossRequest.Batch laneBatch && (laneBatch.WordsFor ?? (object?)laneBatch.WordsIfStale) is not null)
                {
                    var inputs = executableDigest is null
                        ? ParseInputs.TryRead(executable, laneBatch, laneBatch.RefuseListedStemGuesses)
                        : ParseInputs.Of(laneBatch.ImportedSnapshot?.SnapshotSha256 ?? sourceDigest!, executableDigest,
                            laneBatch);
                    request = laneBatch with
                    {
                        Words = laneBatch.WordsFor is { } wordsFor
                            ? wordsFor(inputs)
                            : laneBatch.WordsIfStale!(inputs) ?? laneBatch.Words,
                    };
                }
                if (retained && request is PanGlossRequest.Facts facts)
                    sourceDigest = BatchInvocationEvidence.DigestFile(facts.SnapshotPath);
                if (request is PanGlossRequest.GrammarHealth health &&
                    (health.SnapshotPath is not null || health.FactsContextJson is not null))
                    sourceDigest = BatchInvocationEvidence.DigestFile(health.GrammarPath);
                if (request is PanGlossRequest.PhonologyExamples phonology)
                    request = await PhonologyInvocationInputs.PrepareAsync(phonology, scratch, executable, cancellationToken)
                        .ConfigureAwait(false);
                await request.PrepareAsync(scratch, cancellationToken).ConfigureAwait(false);
                if (retained && request is PanGlossRequest.Batch)
                    wordsDigest = BatchInvocationEvidence.DigestFile(Path.Combine(scratch, "words.txt"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Staging failed before any process existed: an environment fault, reported like an absent parser.
                return new PanGlossOutcome.Unavailable(
                    $"Could not stage the parser's inputs under '{scratch}': {exception.Message}");
            }


            using var progressStop = new CancellationTokenSource();
            var progressTask = Task.CompletedTask;
            using var stalling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                (request as PanGlossRequest.Batch)?.LaneBound ?? CancellationToken.None);
            var stall = request is PanGlossRequest.Batch { StallWindow: { } window } watched
                ? new BatchStallWatch(containment.Lane.Clock, window, Path.Combine(scratch, "out.tsv"),
                    Path.Combine(scratch, "analyses.jsonl"), watched.Words, stalling)
                : null;
            var stallTask = Task.CompletedTask;
            var checkpointer = request is PanGlossRequest.Batch
                { KeepStoppedRowsIn: { } resumeFolder, ResumeKey: { } resumeKey, CollectAnalyses: true } checkpointed
                ? new BatchResumeCheckpointer(containment.Lane.Clock, resumeFolder, resumeKey, scratch,
                    checkpointed.Words, executableVersion: note?.Version,
                    executablePath: MachineScope.FullPath(executable))
                : null;
            var checkpointTask = Task.CompletedTask;
            var turnTask = Task.CompletedTask;
            var startInfo = new ProcessStartInfo(executable);
            request.AddArguments(startInfo, scratch);
            if (request.ParsedGrammar is not null)
                PanGlossRequest.AddListedStemRefusal(startInfo.ArgumentList, request.RefuseListedStemGuesses);
            var spec = new ProcessSpec(executable, [.. startInfo.ArgumentList])
            {
                WorkingDirectory = MachineScope.CurrentDirectory,
                EnvironmentSet = request.EnvironmentSet,
                Deadline = cap,
                Started = processId =>
                {
                    onStarted?.Invoke(processId);
                    if (stall is not null)
                        stallTask = containment.Lane.Watch("batchstall", BatchStallWatch.CheckEvery, stall.Check, progressStop.Token);
                    if (checkpointer is not null)
                        checkpointTask = containment.Lane.Watch("batchckpt", BatchResumeCheckpointer.DefaultCheckEvery,
                            checkpointer.Check, progressStop.Token);
                    if (request is PanGlossRequest.Batch dispatched)
                        dispatched.OnDispatched?.Invoke(dispatched.Words, executableDigest);
                    if (request is PanGlossRequest.Batch { WhileRunning: { } running } timed)
                        turnTask = (timed.WatchLane ?? containment.Lane).Watch("batchturn", TurnCheck,
                            () => running(scratch), progressStop.Token);
                    if (request is PanGlossRequest.Batch { OnProgress: not null } progressing)
                        progressTask = MonitorBatchProgressAsync(progressing, Path.Combine(scratch, "out.tsv"), progressStop.Token);
                },
            };
            note?.Started(spec.ToStartInfo());

            async Task StopWatchesAsync()
            {
                progressStop.Cancel();
                await progressTask.ConfigureAwait(false);
                await stallTask.ConfigureAwait(false);
                await checkpointTask.ConfigureAwait(false);
                await turnTask.ConfigureAwait(false);
            }

            try
            {
                var run = await new ChildProcesses(containment).RunAsync(spec, stalling.Token).ConfigureAwait(false);
                await StopWatchesAsync().ConfigureAwait(false);
                switch (run)
                {
                    case ProcessOutcome.FailedToStart failed:
                        return new PanGlossOutcome.Unavailable($"Could not start '{executable}': {failed.Message}")
                            { StartFailure = failed.Message };
                    case ProcessOutcome.TerminationUnconfirmed:
                        return new PanGlossOutcome.Incomplete(
                            "Parser termination could not be confirmed after requesting cancellation.", string.Empty)
                        { Cause = PanGlossIncompleteCause.Infrastructure, TerminationUnconfirmed = true };
                    case ProcessOutcome.Cancelled when stall?.Stalled is { } silence && !cancellationToken.IsCancellationRequested:
                        var hung = (PanGlossRequest.Batch)request;
                        PublishPartial(hung, scratch, executablePath: MachineScope.FullPath(executable));
                        return new PanGlossOutcome.TimedOut(hung.StallWindow!.Value,
                            $"pangloss batch produced no output for {silence.Silent.TotalSeconds:0} s after {silence.Completed} of {hung.Words.Count} words, " +
                            "so it was stopped as hung and wrote no result.");
                    case ProcessOutcome.Cancelled:
                        if (request is PanGlossRequest.Batch interrupted)
                        {
                            PublishPartial(interrupted, scratch, executablePath: MachineScope.FullPath(executable));
                            interrupted.OnLaneStop?.Invoke(scratch);
                        }
                        return new PanGlossOutcome.Cancelled();
                    case ProcessOutcome.TimedOut:
                        if (request is PanGlossRequest.Batch timedOut)
                            PublishPartial(timedOut, scratch, executablePath: MachineScope.FullPath(executable));
                        return new PanGlossOutcome.TimedOut(cap,
                            $"pangloss {request.Subcommand} did not finish within {cap.TotalMinutes:0.#} minutes and was stopped.");
                    case ProcessOutcome.MemoryKilled killed:
                        if (note is not null) note.ExitCode = killed.ExitCode;
                        if (request is PanGlossRequest.Batch killedBatch)
                        {
                            PublishPartial(killedBatch, scratch, executablePath: MachineScope.FullPath(executable));
                            killedBatch.OnLaneStop?.Invoke(scratch);
                        }
                        return new PanGlossOutcome.MemoryLimit(killed.Kill);
                }
                var exited = (ProcessOutcome.Exited)run;
                if (note is not null) note.ExitCode = exited.ExitCode;
                var standardError = exited.StandardError;
                var standardOutput = exited.StandardOutput;
                var clock = exited.Elapsed;
                if (exited.ExitCode != 0 &&
                    (PanGlossOutcome.Refused.Classify(exited.ExitCode, standardError, exited.Signal) is
                        JobFailureCategory.ParserKilled or JobFailureCategory.OutOfMemory ||
                     !request.AcceptsNonzeroExit(standardOutput)))
                {
                    if (request is PanGlossRequest.Batch interrupted)
                    {
                        PublishPartial(interrupted, scratch, executablePath: MachineScope.FullPath(executable),
                            grammarWarnings: BatchInvocationEvidence.ExtractWarnings(standardError),
                            warningsKnown: true);
                        interrupted.OnLaneStop?.Invoke(scratch);
                    }
                    return new PanGlossOutcome.Refused(exited.ExitCode, StandardError: standardError,
                        StandardOutput: standardOutput,
                        Detail: PanGlossCompileError.TryRead(standardError)?.Describe(request.Subcommand, exited.ExitCode) ??
                            PanGlossError.TryRead(standardOutput)?.Describe(request.Subcommand, exited.ExitCode) ??
                            $"pangloss {request.Subcommand} exited {exited.ExitCode}" +
                                (PanGlossError.DescribeExit(exited.ExitCode) is { } meaning ? $" ({meaning})" : string.Empty) +
                                ":" + Environment.NewLine + standardError.Trim()) { TerminationSignal = exited.Signal };
                }
                if (request is PanGlossRequest.PhonologyExamples { Inputs: { } inputs } && !inputs.Unchanged(executable))
                    return new PanGlossOutcome.Incomplete("The staged phonology inputs or executable changed during invocation.", standardError);
                var outcome = request.Finish(scratch, standardOutput, standardError, clock,
                    out var batchFileDigests);
                if (request is PanGlossRequest.Batch checkedBatch && outcome is PanGlossOutcome.Completed)
                {
                    var unparsedCount = BatchNotParsed.Count(
                        Path.Combine(scratch, "out.tsv"),
                        checkedBatch.CollectAnalyses ? Path.Combine(scratch, "analyses.jsonl") : null);
                    if (unparsedCount > 0)
                    {
                        if (checkedBatch is { KeepStoppedRowsIn: { } unparsedResumeFolder, ResumeKey: { } unparsedResumeKey })
                            ParseResumeStore.Remove(unparsedResumeFolder, unparsedResumeKey);
                        var unparsedVersion = await ParserExecutableIdentity.ReadVersionAsync(executable, containment, cancellationToken)
                            .ConfigureAwait(false);
                        return new PanGlossOutcome.Incomplete(
                            PanGlossInterfaceVersions.BatchNotParsedRefusal(unparsedCount, unparsedVersion.Version),
                            standardError)
                        { WordsUnparsed = true };
                    }
                }
                if (outcome is not PanGlossOutcome.Completed && request is PanGlossRequest.Batch incompleteBatch)
                    PublishPartial(incompleteBatch, scratch, executablePath: MachineScope.FullPath(executable),
                        grammarWarnings: BatchInvocationEvidence.ExtractWarnings(standardError),
                        warningsKnown: true);
                if (exited.ExitCode != 0 && outcome is not PanGlossOutcome.Completed)
                    return new PanGlossOutcome.Refused(exited.ExitCode, standardError, standardOutput,
                        $"pangloss {request.Subcommand} exited {exited.ExitCode}; {outcome.Message}" +
                        (string.IsNullOrWhiteSpace(standardError) ? string.Empty : Environment.NewLine + standardError.Trim()))
                    { TerminationSignal = exited.Signal };
                if (request is PanGlossRequest.GrammarHealth healthRequest &&
                    (healthRequest.SnapshotPath is not null || healthRequest.FactsContextJson is not null) &&
                    sourceDigest != BatchInvocationEvidence.DigestFile(healthRequest.GrammarPath))
                    return new PanGlossOutcome.Incomplete("The project changed while grammar-health was running.", standardError);
                if (!retained || outcome is not PanGlossOutcome.Completed completed)
                    return outcome;
                if (request is PanGlossRequest.GrammarHealth { FactsContextJson: not null } healthFacts)
                {
                    if (completed.FactsArtifact is not { } artifact || (healthFacts.SnapshotPath is { } exported &&
                        artifact.SourceSha256 != BatchInvocationEvidence.DigestFile(exported)))
                        return new PanGlossOutcome.Incomplete("The grammar-health snapshot changed while facts were read.", standardError);
                    published = true;
                    var lease = new Assess.AssessmentArtifactLease(scratch) { Folder = factsFolder };
                    return completed with { ArtifactLease = lease, FactsArtifactLease = lease };
                }
                if (request is PanGlossRequest.Facts factsRequest)
                {
                    var factsArtifact = completed.FactsArtifact;
                    if (factsArtifact is null || sourceDigest != BatchInvocationEvidence.DigestFile(factsRequest.SnapshotPath) ||
                        factsArtifact.SourceSha256 != sourceDigest)
                        return new PanGlossOutcome.Incomplete(
                            "The Snapshot source changed while the facts artifact was being built.", standardError);
                    published = true;
                    var lease = new Assess.AssessmentArtifactLease(scratch);
                    return completed with { ArtifactLease = lease, FactsArtifactLease = lease };
                }
                var capturedBatch = (PanGlossRequest.Batch)request;
                if (capturedBatch.ImportedSnapshot is { } batchSnapshot && !batchSnapshot.Matches(capturedBatch.ProjectFilePath))
                    return new PanGlossOutcome.Incomplete("The imported snapshot changed during the batch.", standardError);
                if (sourceDigest != SourceDigest(capturedBatch.ProjectFilePath) ||
                    executableDigest != ListedStemGuesses.ParserKeyOfFile(executable, capturedBatch.RefuseListedStemGuesses) ||
                    wordsDigest != BatchInvocationEvidence.DigestFile(Path.Combine(scratch, "words.txt")))
                    return new PanGlossOutcome.Incomplete(
                        "The grammar source, word list, or parser executable changed during the invocation.", standardError);
                var wordsPath = Path.Combine(scratch, "words.txt");
                var tsvPath = Path.Combine(scratch, "out.tsv");
                if (!File.Exists(tsvPath))
                    return new PanGlossOutcome.Incomplete("The batch wrote no TSV evidence.", standardError);
                var stderrPath = Path.Combine(scratch, "stderr.txt");
                var tsvDigest = BatchInvocationEvidence.DigestFile(tsvPath);
                var stderrDigest = BatchInvocationEvidence.DigestText(standardError, includePreamble: false);
                try
                {
                    await File.WriteAllTextAsync(stderrPath, standardError, cancellationToken).ConfigureAwait(false);
                }
                // Nothing reads a discarded batch's copy, so a full folder must not cost the finished parse.
                catch (Exception exception) when (capturedBatch.Discarded &&
                    exception is IOException or UnauthorizedAccessException) { }
                var analysesPath = capturedBatch.CollectAnalyses ? Path.Combine(scratch, "analyses.jsonl") : null;
                var analysesDigest = analysesPath is null ? null : BatchInvocationEvidence.DigestFile(analysesPath);
                if (batchFileDigests?.TsvSha256 != tsvDigest ||
                    batchFileDigests.AnalysesSha256 != analysesDigest)
                    return new PanGlossOutcome.Incomplete("The batch artifacts changed while being retained.", standardError);
                var version = await ParserExecutableIdentity.ReadVersionAsync(executable, containment, cancellationToken)
                    .ConfigureAwait(false);
                if (version.Failure is { } probeFailure)
                {
                    PublishPartial(capturedBatch, scratch, executablePath: MachineScope.FullPath(executable),
                        grammarWarnings: BatchInvocationEvidence.ExtractWarnings(standardError),
                        warningsKnown: true);
                    return probeFailure;
                }
                if (capturedBatch is { KeepStoppedRowsIn: { } keepFolder, ResumeKey: { } keepKey, CollectAnalyses: true } &&
                    (capturedBatch.Discarded || checkpointer?.HasFlushed == true ||
                     File.Exists(ParseResumeStore.PathFor(keepFolder, keepKey))))
                    ParseResumeStore.Keep(keepFolder, keepKey, scratch, capturedBatch.Words,
                        preferExisting: true,
                        executableVersion: string.Equals(version.Version, "unavailable", StringComparison.OrdinalIgnoreCase)
                            ? null : version.Version,
                        executablePath: MachineScope.FullPath(executable),
                        grammarWarnings: BatchInvocationEvidence.ExtractWarnings(standardError),
                        warningsKnown: true);
                var evidence = new BatchInvocationEvidence(
                    Path.GetFileName(scratch), capturedBatch.ProjectFilePath, sourceDigest!, executableDigest!,
                    wordsPath, wordsDigest!,
                    tsvPath, tsvDigest,
                    stderrPath, stderrDigest,
                    capturedBatch.PerWordLimit is { } timeLimit
                        ? (int)timeLimit.TotalMilliseconds : null,
                    capturedBatch.PerWordParserWorkLimit ?? ParserWorkLimit.Default,
                    capturedBatch.ThreadCount)
                {
                    GrammarExportFormat = GrammarExportFormats.ForPath(capturedBatch.ProjectFilePath),
                    AnalysesPath = analysesPath,
                    AnalysesSha256 = analysesDigest,
                    ImportedSnapshotPath = capturedBatch.ImportedSnapshot is { Ephemeral: false } kept ? kept.Path : null,
                    ImportedSnapshotSha256 = capturedBatch.ImportedSnapshot is { Ephemeral: false } keptSha ? keptSha.SnapshotSha256 : null,
                    ExecutableVersion = version.Version,
                    ExecutablePath = MachineScope.FullPath(executable),
                };
                published = true;
                var batchLease = new Assess.AssessmentArtifactLease(scratch, sharedLease);
                sharedLease = null;
                return completed with
                {
                    BatchEvidence = evidence,
                    ArtifactLease = batchLease
                };
            }
            finally
            {
                await StopWatchesAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new PanGlossOutcome.Incomplete($"Could not retain invocation evidence: {exception.Message}", string.Empty)
            { Cause = PanGlossIncompleteCause.Infrastructure };
        }
        finally
        {
            sharedLease?.Dispose();
            // Best effort: a leaked scratch directory must not turn a completed run into a failure.
            try { if (created && !published && callersFolder is null) Directory.Delete(scratch, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (!published) factsFolder?.Dispose();
        }
    }

    // Its own thread: on a busy thread pool a timer-driven loop sampled once a second and skipped whole words.
    private static Task MonitorBatchProgressAsync(PanGlossRequest.Batch batch, string path,
        CancellationToken cancellationToken)
    {
        var output = InvocationOutput.Capture();
        var progressReader = new BatchProgressReader(batch.Words);
        TrialWordProgress? previous = null;
        void Publish(TrialWordProgress? current)
        {
            if (current is null || previous is { } last && current.Completed == last.Completed &&
                current.CurrentWord == last.CurrentWord && current.StoppedWords.Count == last.StoppedWords.Count) return;
            using var scope = InvocationOutput.Reinstate(output);
            try
            {
                batch.OnProgress!(current);
                previous = current;
            }
            // A progress-store failure must not turn a completed parser run into an Assessment failure.
            catch (Exception) { }
        }
        return RealLane.Instance.Watch("batchprog", TimeSpan.FromMilliseconds(100), () =>
        {
            Publish(progressReader.Read(path));
            return true;
        }, cancellationToken, last: () => Publish(progressReader.Read(path)));
    }

    private static string MissingExecutableMessage => PanGlossExecutable.NotFoundMessage;

    internal static void PublishPartial(PanGlossRequest.Batch batch, string scratch,
        string? executableVersion = null, string? executablePath = null,
        string? grammarWarnings = null, bool warningsKnown = false)
    {
        if (batch.OnPartial is null && batch.KeepStoppedRowsIn is null) return;
        var path = Path.Combine(scratch, "analyses.jsonl");
        try
        {
            if (!File.Exists(path)) return;
            // A batch whose parser ignored --max-words all must never leak partial rows before failing.
            if (BatchNotParsed.Count(Path.Combine(scratch, "out.tsv"), null) > 0) return;
            if (batch is { KeepStoppedRowsIn: { } folder, ResumeKey: { } key })
                ParseResumeStore.Keep(folder, key, scratch, batch.Words,
                    executableVersion: executableVersion, executablePath: executablePath,
                    grammarWarnings: grammarWarnings, warningsKnown: warningsKnown);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return;
        }
        if (batch.OnPartial is null) return;
        var rows = new Dictionary<int, SIL.Motif.Contract.Responses.ParseWordEvidence>();
        var duplicates = new HashSet<int>();
        var guidPool = new Dictionary<string, string>(StringComparer.Ordinal);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (ReadTerminatedLine(reader) is { } raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                var line = raw.TrimStart('\uFEFF');
                if (BatchNotParsed.TryReadNotParsedLine(line, out _)) return;
                var row = SIL.Motif.Host.Parser.ParseMorphEvidence.Deserialize(line);
                if (row is null || row.Index < 0 || row.Index >= batch.Words.Count || WordTypeKey.Of(row.Word) != WordTypeKey.Of(batch.Words[row.Index])) continue;
                row = SIL.Motif.Host.Parser.ParseMorphEvidence.ValidateAndInternRow(row, row.Index, row.Word, guidPool);
                if (!rows.TryAdd(row.Index, row)) duplicates.Add(row.Index);
            }
            catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidDataException or NotSupportedException) { }
        }
        foreach (var index in duplicates) rows.Remove(index);
        // The analysis row calls a memory stop capped; only the result row tells the two apart.
        foreach (var index in MemoryCappedRows(Path.Combine(scratch, "out.tsv"), batch.Words))
            if (rows.TryGetValue(index, out var row)) rows[index] = row with { MemoryCapped = true };
        if (rows.Count != 0) batch.OnPartial(rows.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray());
    }

    private static IEnumerable<int> MemoryCappedRows(string tsvPath, IReadOnlyList<string> words)
    {
        if (!File.Exists(tsvPath)) yield break;
        using var stream = new FileStream(tsvPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (ReadTerminatedLine(reader) is { } line)
        {
            var cells = line.TrimEnd('\r').Split('\t');
            if (cells.Length > PanGlossInterfaceVersions.BatchTsvStatusColumn &&
                cells[PanGlossInterfaceVersions.BatchTsvStatusColumn] == "MEMCAP" &&
                int.TryParse(cells[0], out var index) && index >= 0 && index < words.Count &&
                cells[PanGlossInterfaceVersions.BatchTsvWordColumn] == words[index].Trim())
                yield return index;
        }
    }

    // Only newline-terminated lines are complete; a trailing partial line from a killed process is skipped.
    private static string? ReadTerminatedLine(StreamReader reader)
    {
        var buffer = new System.Text.StringBuilder();
        while (true)
        {
            var ch = reader.Read();
            if (ch < 0) return null;
            if (ch == '\n') return buffer.ToString();
            if (ch != '\r') buffer.Append((char)ch);
        }
    }
}
