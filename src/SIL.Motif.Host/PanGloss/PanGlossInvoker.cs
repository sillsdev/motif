using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Parser;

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
public sealed class PanGlossInvoker : IPanGlossInvoker, IDisposable
{
    private static bool IsFwData(string path) =>
        string.Equals(Path.GetExtension(path), ".fwdata", StringComparison.OrdinalIgnoreCase);

    // A project's identity includes its writing-system LDML; a backup or snapshot is one self-contained file.
    private static string SourceDigest(string path) =>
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

    /// <inheritdoc />
    public bool ExecutableMissing => _executable is null;

    /// <summary>The most words a Batch may name and still queue in the small lane (the small working-set size).</summary>
    internal const int SmallBatchWordLimit = 500;

    /// <summary>Single-word reads and word-set batches up to <see cref="SmallBatchWordLimit"/> are small; the rest are batch work.</summary>
    /// <remarks>
    /// A word-set Batch is small only when its caller records admissions (so the overlap is never silent) and it has a
    /// per-word limit (so the small lane is never held without bound).
    /// </remarks>
    internal static PanGlossJobClass JobClassForWords(int words) =>
        words <= SmallBatchWordLimit ? PanGlossJobClass.Small : PanGlossJobClass.Batch;

    internal static PanGlossJobClass JobClassFor(PanGlossRequest request) => request switch
    {
        PanGlossRequest.Batch { PerWordLimit: not null } batch when batch.Words.Count <= SmallBatchWordLimit &&
            PanGlossSlotWait.CurrentLog is not null => PanGlossJobClass.Small,
        PanGlossRequest.Trace or PanGlossRequest.RuleCosts or PanGlossRequest.RejectionTrace or PanGlossRequest.WhyNot => PanGlossJobClass.Small,
        _ => PanGlossJobClass.Batch,
    };

    /// <inheritdoc />
    public async Task<PanGlossOutcome> RunAsync(
        PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
    {
        var early = Prepare(ref request, label, wallClockCap, out var cap);
        if (early is not null) return early;
        var cleanup = PanGlossCleanupScope.Current;
        var frame = PanGlossInvocationStore.Capture();
        try
        {
            return await _queue.RunAsync(label,
                (containment, token) => ExecuteAsync(request, label, cleanup, frame, containment, cap, token),
                cancellationToken, request.OnAdmissionWait, JobClassFor(request),
                (request as PanGlossRequest.Batch)?.Words.Count ?? 0).ConfigureAwait(false);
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
                { Cause = PanGlossIncompleteCause.Infrastructure };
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
        var prepared = new List<(PanGlossRequest Request, TimeSpan Cap)>();
        foreach (var (item, label) in requests)
        {
            var request = item;
            if (Prepare(ref request, label, null, out var cap) is { } early) return [early];
            if (JobClassFor(request) != PanGlossJobClass.Small)
                throw new ArgumentException("Only small requests share one admission.", nameof(requests));
            prepared.Add((request, cap));
        }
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
                        var (request, cap) = prepared[index];
                        var outcome = await ExecuteAsync(request, labels[index], cleanup, frame, containment, cap, token).ConfigureAwait(false);
                        outcomes.Add(outcome);
                        if (outcome is not PanGlossOutcome.Completed) break;
                    }
                    return (IReadOnlyList<PanGlossOutcome>)outcomes;
                },
                cancellationToken, prepared[0].Request.OnAdmissionWait, PanGlossJobClass.Small, 0).ConfigureAwait(false);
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
                { Cause = PanGlossIncompleteCause.Infrastructure }];
        }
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
        PanGlossInvocationStore.Frame frame, PanGlossContainmentJob containment, TimeSpan cap, CancellationToken token)
    {
        var note = new PanGlossInvocationNote();
        PanGlossOutcome outcome;
        try { outcome = await ExecuteCoreAsync(request, cleanup, containment, cap, token, note).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            frame.Append(note.ToRecord(label, request, new PanGlossOutcome.Cancelled()));
            throw;
        }
        frame.Append(note.ToRecord(label, request, outcome));
        return outcome;
    }

    private async Task<PanGlossOutcome> ExecuteCoreAsync(PanGlossRequest request, PanGlossCleanupScope? cleanup,
        PanGlossContainmentJob containment, TimeSpan cap, CancellationToken token, PanGlossInvocationNote note)
    {
        var executable = _executable!;
        note.Version = ParserExecutableIdentity.CachedVersion(executable);
        using var cleanupScope = PanGlossCleanupScope.Use(cleanup);
        try
        {
            var surface = await VerifySurfaceAsync(executable, containment, token).ConfigureAwait(false);
            var effectiveRequest = request is PanGlossRequest.Batch batch &&
                surface.Capabilities?.BatchTsv >= PanGlossInterfaceVersions.BatchTsvWorkColumnsVersion &&
                surface.Capabilities.Commands.TryGetValue("batch", out var batchCommand) &&
                batchCommand.Flags.ContainsKey("--work-columns")
                    ? batch with { WorkColumns = true } : request;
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
            var outcome = await LaunchAsync(executable, effectiveRequest, containment, cap, token, note: note).ConfigureAwait(false);
            return outcome with { Containment = containment.Report };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new PanGlossOutcome.Cancelled() { Containment = containment.Report };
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
        var path = Path.GetFullPath(executable);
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
        CancellationToken cancellationToken, Action<PanGlossChildProcess>? onStarted = null, PanGlossInvocationNote? note = null)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "SIL.Motif.PanGloss", Guid.NewGuid().ToString("N"));
        var retained = request is PanGlossRequest.Batch { ArtifactDirectory: not null } or PanGlossRequest.Facts or PanGlossRequest.GrammarHealth { FactsContextJson: not null };
        var created = false;
        var published = false;
        string? sourceDigest = null;
        string? executableDigest = null;
        string? wordsDigest = null;
        WorkerMutexOwner? sharedLease = null;
        if (request is PanGlossRequest.Batch { ArtifactDirectory: { } artifactDirectory })
            scratch = Path.GetFullPath(artifactDirectory);
        if (request is PanGlossRequest.Facts { ArtifactDirectory: { } factsArtifactDirectory })
            scratch = Path.GetFullPath(factsArtifactDirectory);
        try
        {
            try
            {
                if (retained && Directory.Exists(scratch))
                    return new PanGlossOutcome.Unavailable($"The artifact directory already exists: '{scratch}'.");
                Directory.CreateDirectory(scratch);
                created = true;
                if (retained && request is PanGlossRequest.Batch batch)
                {
                    var stagedSource = Path.Combine(scratch, "source" + Path.GetExtension(batch.ProjectFilePath));
                    var isFwData = string.Equals(Path.GetExtension(batch.ProjectFilePath), ".fwdata", StringComparison.OrdinalIgnoreCase);
                    if (batch.SharedArtifactDirectory is { } sharedDirectory)
                    {
                        Directory.CreateDirectory(sharedDirectory);
                        sharedLease = StatsCacheLock.CreateSharedSourceLock(sharedDirectory, exclusive: false);
                        while (!sharedLease.TryAcquire())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            cancellationToken.WaitHandle.WaitOne(StatsCacheLock.RetryInterval);
                        }
                        try
                        {
                            stagedSource = isFwData ? AssessmentSourceFolders.Publish(sharedDirectory, batch.ProjectFilePath)
                                : SharedAssessmentArtifacts.Publish(sharedDirectory, batch.ProjectFilePath);
                            if (isFwData) batch.OnSourcePublished?.Invoke(Path.GetFileName(Path.GetDirectoryName(stagedSource)!));
                        }
                        catch (InvalidDataException) { CopySource(batch.ProjectFilePath, stagedSource, isFwData); }
                    }
                    else CopySource(batch.ProjectFilePath, stagedSource, isFwData);
                    var importedSnapshot = batch.ImportedSnapshot;
                    if (importedSnapshot is not null)
                    {
                        if (!importedSnapshot.Matches(stagedSource))
                            return new PanGlossOutcome.Incomplete("The imported snapshot's project changed before staging.", string.Empty);
                        var stagedSnapshot = Path.Combine(scratch, "grammar-snapshot.json");
                        if (batch.SharedArtifactDirectory is { } snapshotDirectory)
                        {
                            try { stagedSnapshot = SharedAssessmentArtifacts.Publish(snapshotDirectory, importedSnapshot.Path,
                                importedSnapshot.TransferOwnership); }
                            catch (InvalidDataException) { File.Copy(importedSnapshot.Path, stagedSnapshot, overwrite: false); }
                        }
                        else File.Copy(importedSnapshot.Path, stagedSnapshot, overwrite: false);
                        importedSnapshot = importedSnapshot with { Path = stagedSnapshot };
                        if (!importedSnapshot.Matches(stagedSource))
                            return new PanGlossOutcome.Incomplete("The imported snapshot changed while staging.", string.Empty);
                    }
                    request = batch with { ProjectFilePath = stagedSource, ImportedSnapshot = importedSnapshot };
                    sourceDigest = SourceDigest(stagedSource);
                    executableDigest = BatchInvocationEvidence.DigestFile(executable);
                }
                if (retained && request is PanGlossRequest.Facts facts)
                    sourceDigest = BatchInvocationEvidence.DigestFile(facts.SnapshotPath);
                if (request is PanGlossRequest.GrammarHealth { SnapshotPath: not null } health)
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


            var startInfo = new ProcessStartInfo(executable)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            PanGlossProcessEnvironment.Configure(startInfo);
            request.AddArguments(startInfo, scratch);
            note?.Started(startInfo);

            PanGlossChildProcess? process;
            try
            {
                process = containment.Start(startInfo);
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
            {
                return new PanGlossOutcome.Unavailable($"Could not start '{executable}': {exception.Message}");
            }
            if (process is null) return new PanGlossOutcome.Unavailable($"Could not start '{executable}'.");
            containment.Remember(process);

            using (process)
            using (PanGlossChildren.Track(process))
            {
                onStarted?.Invoke(process);
                if (request is PanGlossRequest.Batch dispatched)
                    dispatched.OnDispatched?.Invoke(dispatched.Words, executableDigest);
                using var progressStop = new CancellationTokenSource();
                var progressTask = request is PanGlossRequest.Batch { OnProgress: not null } batch
                    ? MonitorBatchProgressAsync(batch, Path.Combine(scratch, "out.tsv"), progressStop.Token)
                    : Task.CompletedTask;
                try
                {
                var clock = Stopwatch.StartNew();

                var stdErrTask = process.ReadStandardErrorAsync();
                var stdOutTask = process.ReadStandardOutputAsync();

                var outputDrained = Task.WhenAll(stdOutTask, stdErrTask);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(cap);
                try
                {
                    await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                    await containment.WaitForTerminatedDescendantsAsync(process.Id, deadline.Token).ConfigureAwait(false);
                    await process.WaitForContainmentAsync(deadline.Token).ConfigureAwait(false);
                    await outputDrained.WaitAsync(deadline.Token).ConfigureAwait(false);
                    if (note is not null) note.ExitCode = process.ExitCode;
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        await containment.TerminateAndConfirmAsync(process, outputDrained).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is OperationCanceledException or Win32Exception or IOException)
                    {
                        return new PanGlossOutcome.Incomplete(
                            "Parser termination could not be confirmed after requesting cancellation.", string.Empty)
                        { Cause = PanGlossIncompleteCause.Infrastructure };
                    }
                    if (request is PanGlossRequest.Batch interrupted) PublishPartial(interrupted, scratch);
                    return cancellationToken.IsCancellationRequested
                        ? new PanGlossOutcome.Cancelled()
                        : new PanGlossOutcome.TimedOut(cap,
                            $"pangloss {request.Subcommand} did not finish within {cap.TotalMinutes:0.#} minutes and was stopped.");
                }

                var standardError = await stdErrTask.ConfigureAwait(false);
                var standardOutput = await stdOutTask.ConfigureAwait(false);
                if (process.ExitCode != 0 && process.MemoryKill is { } memoryKill)
                {
                    if (request is PanGlossRequest.Batch interrupted) PublishPartial(interrupted, scratch);
                    return new PanGlossOutcome.MemoryLimit(memoryKill);
                }
                if (process.ExitCode != 0 &&
                    (PanGlossOutcome.Refused.Classify(process.ExitCode, standardError, process.TerminationSignal) is
                        JobFailureCategory.ParserKilled or JobFailureCategory.OutOfMemory ||
                     !request.AcceptsNonzeroExit(standardOutput)))
                {
                    if (request is PanGlossRequest.Batch interrupted) PublishPartial(interrupted, scratch);
                    return new PanGlossOutcome.Refused(process.ExitCode, StandardError: standardError,
                        StandardOutput: standardOutput,
                        Detail: PanGlossCompileError.TryRead(standardError)?.Describe(request.Subcommand, process.ExitCode) ??
                            PanGlossError.TryRead(standardOutput)?.Describe(request.Subcommand, process.ExitCode) ??
                            $"pangloss {request.Subcommand} exited {process.ExitCode}" +
                                (PanGlossError.DescribeExit(process.ExitCode) is { } meaning ? $" ({meaning})" : string.Empty) +
                                ":" + Environment.NewLine + standardError.Trim()) { TerminationSignal = process.TerminationSignal };
                }
                if (request is PanGlossRequest.PhonologyExamples { Inputs: { } inputs } && !inputs.Unchanged(executable))
                    return new PanGlossOutcome.Incomplete("The staged phonology inputs or executable changed during invocation.", standardError);
                var outcome = request.Finish(scratch, standardOutput, standardError, clock.Elapsed,
                    out var batchFileDigests);
                if (outcome is not PanGlossOutcome.Completed && request is PanGlossRequest.Batch incompleteBatch)
                    PublishPartial(incompleteBatch, scratch);
                if (process.ExitCode != 0 && outcome is not PanGlossOutcome.Completed)
                    return new PanGlossOutcome.Refused(process.ExitCode, standardError, standardOutput,
                        $"pangloss {request.Subcommand} exited {process.ExitCode}; {outcome.Message}" +
                        (string.IsNullOrWhiteSpace(standardError) ? string.Empty : Environment.NewLine + standardError.Trim()))
                    { TerminationSignal = process.TerminationSignal };
                if (request is PanGlossRequest.GrammarHealth { SnapshotPath: not null } healthRequest &&
                    sourceDigest != BatchInvocationEvidence.DigestFile(healthRequest.GrammarPath))
                    return new PanGlossOutcome.Incomplete("The project changed while grammar-health was running.", standardError);
                if (!retained || outcome is not PanGlossOutcome.Completed completed)
                    return outcome;
                if (request is PanGlossRequest.GrammarHealth { FactsContextJson: not null } healthFacts)
                {
                    if (completed.FactsArtifact is not { } artifact ||
                        artifact.SourceSha256 != BatchInvocationEvidence.DigestFile(healthFacts.SnapshotPath!))
                        return new PanGlossOutcome.Incomplete("The grammar-health snapshot changed while facts were read.", standardError);
                    published = true;
                    var lease = new Assess.AssessmentArtifactLease(scratch);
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
                    executableDigest != BatchInvocationEvidence.DigestFile(executable) ||
                    wordsDigest != BatchInvocationEvidence.DigestFile(Path.Combine(scratch, "words.txt")))
                    return new PanGlossOutcome.Incomplete(
                        "The grammar source, word list, or parser executable changed during the invocation.", standardError);
                var wordsPath = Path.Combine(scratch, "words.txt");
                var tsvPath = Path.Combine(scratch, "out.tsv");
                if (!File.Exists(tsvPath))
                    return new PanGlossOutcome.Incomplete("The batch wrote no TSV evidence.", standardError);
                var stderrPath = Path.Combine(scratch, "stderr.txt");
                var tsvDigest = BatchInvocationEvidence.DigestFile(tsvPath);
                await File.WriteAllTextAsync(stderrPath, standardError, cancellationToken).ConfigureAwait(false);
                var analysesPath = capturedBatch.CollectAnalyses ? Path.Combine(scratch, "analyses.jsonl") : null;
                var analysesDigest = analysesPath is null ? null : BatchInvocationEvidence.DigestFile(analysesPath);
                if (batchFileDigests?.TsvSha256 != tsvDigest ||
                    batchFileDigests.AnalysesSha256 != analysesDigest)
                    return new PanGlossOutcome.Incomplete("The batch artifacts changed while being retained.", standardError);
                var version = await ParserExecutableIdentity.ReadVersionAsync(executable, containment, cancellationToken)
                    .ConfigureAwait(false);
                if (version.Failure is { } probeFailure)
                {
                    PublishPartial(capturedBatch, scratch);
                    return probeFailure;
                }
                var evidence = new BatchInvocationEvidence(
                    Path.GetFileName(scratch), capturedBatch.ProjectFilePath, sourceDigest!, executableDigest!,
                    wordsPath, wordsDigest!,
                    tsvPath, tsvDigest,
                    stderrPath, BatchInvocationEvidence.DigestFile(stderrPath),
                    capturedBatch.PerWordLimit is { } timeLimit
                        ? (int)timeLimit.TotalMilliseconds : null,
                    capturedBatch.PerWordParserWorkLimit ?? ParserWorkLimit.Default,
                    capturedBatch.ThreadCount, capturedBatch.StatsCachePath is not null)
                {
                    GrammarExportFormat = GrammarExportFormats.ForPath(capturedBatch.ProjectFilePath),
                    AnalysesPath = analysesPath,
                    AnalysesSha256 = analysesDigest,
                    ImportedSnapshotPath = capturedBatch.ImportedSnapshot?.Path,
                    ImportedSnapshotSha256 = capturedBatch.ImportedSnapshot?.SnapshotSha256,
                    ExecutableVersion = version.Version,
                    ExecutablePath = Path.GetFullPath(executable),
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
                    progressStop.Cancel();
                    await progressTask.ConfigureAwait(false);
                }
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
            try { if (created && !published) Directory.Delete(scratch, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Its own thread: on a busy thread pool a timer-driven loop sampled once a second and skipped whole words.
    private static Task MonitorBatchProgressAsync(PanGlossRequest.Batch batch, string path,
        CancellationToken cancellationToken) =>
        Task.Factory.StartNew(() => MonitorBatchProgress(batch, path, cancellationToken), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void MonitorBatchProgress(PanGlossRequest.Batch batch, string path,
        CancellationToken cancellationToken)
    {
        var progressReader = new BatchProgressReader(batch.Words);
        TrialWordProgress? previous = null;
        void Publish(TrialWordProgress? current)
        {
            if (current is null || previous is { } last && current.Completed == last.Completed &&
                current.CurrentWord == last.CurrentWord && current.StoppedWords.Count == last.StoppedWords.Count) return;
            try
            {
                batch.OnProgress!(current);
                previous = current;
            }
            // A progress-store failure must not turn a completed parser run into an Assessment failure.
            catch (Exception) { }
        }
        do Publish(progressReader.Read(path));
        while (!cancellationToken.WaitHandle.WaitOne(100));
        Publish(progressReader.Read(path));
    }

    private static string MissingExecutableMessage => PanGlossExecutable.NotFoundMessage;

    internal static void PublishPartial(PanGlossRequest.Batch batch, string scratch)
    {
        if (batch.OnPartial is null) return;
        var path = Path.Combine(scratch, "analyses.jsonl");
        if (!File.Exists(path)) return;
        var text = File.ReadAllText(path);
        var end = text.LastIndexOf('\n');
        if (end < 0) return;
        var rows = new Dictionary<int, SIL.Motif.Contract.Responses.ParseWordEvidence>();
        var duplicates = new HashSet<int>();
        foreach (var raw in text[..end].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var line = raw.TrimStart('\uFEFF');
                var row = System.Text.Json.JsonSerializer.Deserialize<SIL.Motif.Contract.Responses.ParseWordEvidence>(line,
                    SIL.Motif.Host.Parser.ParseMorphEvidence.JsonOptions);
                if (row is null || row.Index < 0 || row.Index >= batch.Words.Count || row.Word != batch.Words[row.Index]) continue;
                var normalized = System.Text.Json.JsonSerializer.Serialize(row with { Index = 0 }, SIL.Motif.Host.Parser.ParseMorphEvidence.JsonOptions);
                _ = SIL.Motif.Host.Parser.ParseMorphEvidence.Read(normalized, [row.Word]);
                if (!rows.TryAdd(row.Index, row)) duplicates.Add(row.Index);
            }
            catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidDataException or NotSupportedException) { }
        }
        foreach (var index in duplicates) rows.Remove(index);
        if (rows.Count != 0) batch.OnPartial(rows.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray());
    }
}
