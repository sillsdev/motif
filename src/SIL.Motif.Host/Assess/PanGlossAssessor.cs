using System.Globalization;
using System.Text;
using System.Security.Cryptography;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Platform;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Assess;

/// <summary>Resolves the owned directory for one invocation's immutable artifacts.</summary>
/// <remarks>
/// Declared here, in the Host layer that only knows Assessors, and implemented by
/// <c>SIL.Motif.Worker.Assess.AssessmentRunStore</c>, which is the layer that knows the worker root and its
/// ownership rules. <see cref="PanGlossAssessor"/> must not know either of those things itself.
/// </remarks>
public interface IAssessorCachePathResolver
{
    /// <summary>
    /// Returns the same directory for the same invocation id and distinct directories for distinct ids.
    /// May create its parent, but never creates the final directory: publication owns that creation.
    /// </summary>
    string DirectoryFor(string invocationId);

    /// <summary>Directory for shared immutable inputs, or null to retain inputs with each invocation.</summary>
    string? SharedArtifactDirectory => null;

    /// <summary>Where a stopped parse keeps its finished words, or null to keep none.</summary>
    string? ParseResumeDirectory => null;

    /// <summary>
    /// Releases the shared source folder with this sha256 when no live store names it; the caller holds no source lease.
    /// </summary>
    void ReleaseUnretainedSource(string sourceSha256) { }

    /// <summary>Drops the run's owner marker once the run folder is gone, so a discarded run leaves nothing behind.</summary>
    void DiscardRunMarker(string directory) { }

    /// <summary>Records this project's store as an owner of a shared source entry under <c>assessment-sources/</c>.</summary>
    void RecordSharedSourceOwner(string key) { }
}

/// <summary>Produces the parse results and approved morphology comparisons of one batch invocation.</summary>
public sealed class PanGlossAssessor : IAssessor
{
    public const string AssessorName = "pangloss";
    private static readonly IReadOnlyList<AssessmentKind> WordDefaults =
        [AssessmentKind.Coverage, AssessmentKind.Correctness];
    private static readonly IReadOnlyList<AssessmentKind> Supported =
        [.. WordDefaults, AssessmentKind.PhonologyExamples];
    private readonly IAssessorCachePathResolver _paths;
    private readonly IPanGlossInvoker _invoker;
    private readonly Func<string, string> _sourceDigest;
    private readonly Func<string, IReadOnlyList<string>, LowercasePassLookup> _lowercasePass;

    private readonly Action<string> _report;
    private readonly bool _retainArtifacts;

    /// <summary>Whether completed invocations keep their run directory and shared source/snapshot copies.</summary>
    internal bool RetainArtifacts => _retainArtifacts;

    /// <param name="report">
    /// Receives a line for each best-effort cleanup that failed; none when null, because standard error may carry a
    /// command's JSON answer.
    /// </param>
    /// <param name="retainArtifacts">False for Proposal Trials, which commit everything to SQLite and discard run files.</param>
    public PanGlossAssessor(IAssessorCachePathResolver paths, IPanGlossInvoker invoker, Action<string>? report = null,
        bool retainArtifacts = true)
        : this(paths, invoker, BatchInvocationEvidence.DigestSource, retainArtifacts: retainArtifacts)
    {
        _report = report ?? (_ => { });
    }

    internal PanGlossAssessor(IAssessorCachePathResolver paths, IPanGlossInvoker invoker,
        Func<string, string> sourceDigest,
        Func<string, IReadOnlyList<string>, LowercasePassLookup>? lowercasePass = null,
        bool retainArtifacts = true)
    {
        _lowercasePass = lowercasePass ?? ((source, words) => LowercasePass.TryForOwnCopyIfNeeded(source, words));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
        _sourceDigest = sourceDigest ?? throw new ArgumentNullException(nameof(sourceDigest));
        _report = _ => { };
        _retainArtifacts = retainArtifacts;
    }

    public string Name => AssessorName;
    public IReadOnlyList<AssessmentKind> SupportedKinds => Supported;

    public async Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
        AssessmentScope scope, string exportedCandidate, CancellationToken cancellationToken)
        => await ProduceAsync(scope, exportedCandidate, null, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Holds the batch slot acquired by the first batch request in this async flow until disposed, so paired
    /// partitions and retries of one Trial keep their reservation unless give-way explicitly yields it.
    /// </summary>
    internal IAsyncDisposable? BeginBatchLeaseScope() => (_invoker as PanGlossInvoker)?.BeginBatchLeaseScope();

    /// <summary>Runs the batch and reports each flushed word row while it is in progress.</summary>
    public async Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
        AssessmentScope scope, string exportedCandidate, Action<TrialWordProgress>? onProgress,
        CancellationToken cancellationToken)
        => await ProduceAsync(scope, exportedCandidate, onProgress, null, cancellationToken).ConfigureAwait(false);

    /// <summary>Runs the batch with word progress and machine-capacity wait callbacks.</summary>
    /// <param name="scope">The words and measurements requested.</param>
    /// <param name="exportedCandidate">A directory holding exactly the grammar to measure.</param>
    /// <param name="onProgress">Receives word results as the batch flushes them.</param>
    /// <param name="onAdmissionWait">Receives true while waiting for capacity and false when the wait ends.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The produced Assessments.</returns>
    public async Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
        AssessmentScope scope, string exportedCandidate, Action<TrialWordProgress>? onProgress,
        Action<bool>? onAdmissionWait, CancellationToken cancellationToken)
        => await ProduceAsync(scope, exportedCandidate, onProgress, onAdmissionWait, cancellationToken, null).ConfigureAwait(false);

    /// <summary>Measures this run's imported snapshot while retaining the original project as Assessment evidence.</summary>
    public async Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
        AssessmentScope scope, string exportedCandidate, Action<TrialWordProgress>? onProgress,
        Action<bool>? onAdmissionWait, CancellationToken cancellationToken, PanGlossImportedSnapshot? importedSnapshot,
        Action<IReadOnlyList<SIL.Motif.Contract.Responses.ParseWordEvidence>>? onPartial = null,
        Action<IReadOnlyList<string>, string?>? onDispatched = null, StoredParses? stored = null,
        Func<string, (SIL.LCModel.LcmCache Cache, IDisposable? Release)?>? borrowSourceCache = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope is AssessmentScope.PhonologyExamples examples)
        {
            var phonologySources = Directory.GetFiles(exportedCandidate, "*.fwdata", SearchOption.AllDirectories);
            if (phonologySources.Length != 1)
                throw new InvalidDataException("The phonology source must contain exactly one .fwdata file.");
            var outcome = await _invoker.RunAsync(new PanGlossRequest.PhonologyExamples(
                phonologySources[0], examples.Examples, examples.Limits), "assess:phonology-examples", cancellationToken)
                .ConfigureAwait(false);
            // A busy parser checked nothing, so there is no outcome to record.
            if (outcome is PanGlossOutcome.Unavailable { SlotsBusy: true })
                throw new AssessorUnavailableException(AssessorName, outcome.Message) { SlotsBusyDetail = outcome.Message };
            return [new ProducedAssessment(AssessmentKind.PhonologyExamples,
                BatchInvocationEvidence.DigestFile(phonologySources[0]), null, null, null, null, null,
                new AssessmentRaw.PhonologyExamples(PhonologyAssessmentOutcome.From(outcome)))];
        }
        var wordsScope = scope as AssessmentScope.Words ?? throw new ArgumentOutOfRangeException(nameof(scope));
        var wanted = wordsScope.Collect.Count == 0 ? WordDefaults : wordsScope.Collect;
        foreach (var kind in wanted)
        {
            if (!WordDefaults.Contains(kind))
                throw new AssessorRefusalException(AssessorName, kind,
                    "the supported batch route does not produce this measurement.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var requestedWords = wordsScope.WordForms.ToArray();
        var sources = Directory.GetFiles(exportedCandidate, "*.fwdata", SearchOption.AllDirectories);
        if (sources.Length != 1)
            throw new AssessorUnavailableException(AssessorName,
                $"The candidate must contain exactly one .fwdata source; found {sources.Length}.");
        // The one seam for Assess and Trial: appended lowercase wordforms parse in the same batch (ADR 0019).
        var casingLookup = wordsScope.Casing is { } given
            ? new LowercasePassLookup.Resolved(given)
            : _lowercasePass(sources[0], requestedWords);
        if (casingLookup is LowercasePassLookup.Unavailable unavailable)
            throw new AssessorUnavailableException(AssessorName,
                $"Could not read the project's lowercase rules from '{Path.GetFileName(sources[0])}': {unavailable.Reason}");
        var casing = ((LowercasePassLookup.Resolved)casingLookup).Pass;
        var profile = casing is { WritingSystemId: { } writingSystem, ProfileProjectPath: { } profilePath } &&
            Path.IsPathFullyQualified(profilePath)
            ? new BatchInputProfile(writingSystem, WritingSystemProfileDigest.Read(profilePath), BatchInputProfile.WholeWordLowercase)
            : null;
        var (parsedWords, lowercaseOrigin) = casing.Expand(requestedWords);
        requestedWords = parsedWords.ToArray();
        var shared = SharedParses.Current;
        var held = new Dictionary<string, SharedParses.Parsed>(
            shared?.Find(requestedWords, _sourceDigest(sources[0]), wordsScope) ??
                new Dictionary<string, SharedParses.Parsed>(), StringComparer.Ordinal);
        void Show(IReadOnlyCollection<string> words)
        {
            if (words.Count == 0) return;
            onPartial?.Invoke(words.Select(word => Kept(held[word].Row.Morphology!, held[word].Row.Outcome)).ToArray());
            foreach (var group in words.GroupBy(word => held[word].Evidence.ExecutableBytesSha256))
                onDispatched?.Invoke(group.ToArray(), group.Key);
        }
        Show(requestedWords.Where(held.ContainsKey).ToArray());
        var sharedCount = held.Count;
        var offered = requestedWords.Where(word => !held.ContainsKey(word) && stored?.Offers(word) == true).ToArray();
        // Only rows from another file are sampled when no batch runs for other words.
        var sample = offered.Length > 0
            ? stored!.Sample(offered, stored.BatchRunsAnyway || offered.Length + sharedCount < requestedWords.Length)
            : [];
        var taken = offered.Except(sample, StringComparer.Ordinal).ToArray();
        foreach (var word in taken) held[word] = stored!.Parsed(word);
        string[] Unheld() => requestedWords.Where(word => !held.ContainsKey(word)).ToArray();
        var toParse = Unheld();
        ParsedBatch? parsed = null;
        var takenFirst = stored?.Take(taken) ?? [];
        var newlyTaken = takenFirst.Count;
        Action<TrialWordProgress>? parseProgress = newlyTaken > 0 && onProgress is not null
            // A second pass counts only the words it parses again, none of which were taken.
            ? wp => onProgress(wp.SecondPass ? wp
                : wp with { Completed = newlyTaken + wp.Completed, Total = newlyTaken + wp.Total })
            : onProgress;
        // An empty list still runs its own batch; only a list wholly answered earlier runs none.
        var firstResumedWords = 0;
        if (toParse.Length > 0 || held.Count == 0)
            parsed = await ParseAsync(wordsScope, toParse, sources[0], parseProgress, onAdmissionWait, importedSnapshot,
                onPartial, onDispatched, cancellationToken).ConfigureAwait(false);
        else if (taken.Length > 0)
        {
            onProgress?.Invoke(new TrialWordProgress(newlyTaken, newlyTaken, null));
            parsed = await WithoutParsingAsync(wordsScope, sources[0], importedSnapshot,
                held[taken[0]].Evidence, onProgress, onAdmissionWait, cancellationToken).ConfigureAwait(false);
        }
        if (sample.Count > 0)
        {
            var sampled = sample.ToHashSet(StringComparer.Ordinal);
            var comparedEarlier = stored!.Compared;
            var fromSample = parsed!.Rows.Where(row => sampled.Contains(row.Word)).ToArray();
            stored.Compare(fromSample);
            // A sample stopped to its last word confirms nothing, so this list takes nothing either.
            var dropped = stored.Compared == comparedEarlier
                ? taken : taken.Where(word => !stored.Offers(word)).ToArray();
            if (dropped.Length > 0)
            {
                stored.Return(takenFirst.Intersect(dropped, StringComparer.Ordinal));
                foreach (var word in dropped) held.Remove(word);
                // The sample's fresh answers stand, so only the dropped words and those never parsed are left.
                firstResumedWords = parsed.Evidence.ResumedWords;
                var earlierRows = parsed.Rows.ToArray();
                for (var index = 0; index < toParse.Length; index++)
                    held[toParse[index]] = new(earlierRows[index], parsed.Evidence);
                if (parsed.ArtifactLease is { } rejected) rejected.Dispose();
                else DiscardBestEffort(parsed.PublishedSource, parsed.Directory);
                var answered = toParse.Length;
                toParse = Unheld();
                parsed = await ParseAsync(wordsScope, toParse, sources[0], onProgress is null ? null
                        : wp => onProgress(wp.SecondPass ? wp
                            : wp with { Completed = answered + wp.Completed, Total = answered + wp.Total }),
                    onAdmissionWait, importedSnapshot, onPartial, onDispatched, cancellationToken).ConfigureAwait(false);
                if (firstResumedWords > 0)
                    parsed = parsed with
                    {
                        Evidence = parsed.Evidence with { ResumedWords = parsed.Evidence.ResumedWords + firstResumedWords },
                    };
            }
        }
        var takenOver = taken.Where(held.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
        Show(takenOver);
        var artifactLease = parsed?.ArtifactLease;
        var publishedSource = parsed?.PublishedSource;
        var directory = parsed?.Directory;
        try
        {
            // With nothing left to parse, this list stands on the earlier batch under an invocation of its own.
            var evidence = parsed?.Evidence ?? shared!.Evidence! with { InvocationId = Guid.NewGuid().ToString("N"), ResumedWords = 0 };
            var fresh = 0;
            var rows = new WordAnalysis[requestedWords.Length];
            for (var i = 0; i < rows.Length; i++)
            {
                var word = requestedWords[i];
                var earlier = held.GetValueOrDefault(word);
                var row = earlier?.Row ?? parsed!.Rows[fresh++];
                rows[i] = row with { Index = i, LowercaseOf = lowercaseOrigin.GetValueOrDefault(word) };
                // A word tried again in this run keeps the record of it, which reuse reads to leave retried evidence alone.
                if (earlier is { Row.WasRetried: true })
                    evidence = evidence with
                    {
                        StoppedWordRetry = evidence.StoppedWordRetry ?? earlier.Evidence.StoppedWordRetry,
                        SecondPassScreen = evidence.SecondPassScreen ?? earlier.Evidence.SecondPassScreen,
                    };
            }
            if (parsed is not null)
                shared?.Keep(evidence, wordsScope, parsed.Rows.Select(row => new SharedParses.Parsed(row, evidence)));
            evidence = evidence with { TakenOver = stored?.Record(takenOver) };
            try
            {
                if (held.Count > 0) evidence = WithOwnWords(evidence, requestedWords);
                var collectCorrectness = wanted.Contains(AssessmentKind.Correctness);
                if (collectCorrectness || rows.Any(row => row.Morphology!.Analyses.Count > 0))
                {
                    var originalSource = sources[0];
                    var candidateBorrow = borrowSourceCache?.Invoke(originalSource);
                    using var candidateRelease = candidateBorrow?.Release;
                    using var borrowed = candidateBorrow is null
                        ? BaselineReadScope.TryBorrowActive(originalSource)
                        : null;
                    using var sourceScratch = candidateBorrow is null && borrowed is null
                        ? AssessmentSourceScratch.Create(evidence.SourcePath!, evidence.SourceBytesSha256)
                        : null;
                    using var loadedCache = candidateBorrow is null && borrowed is null
                        ? new FwDataProjectLoader().LoadScratchCache(sourceScratch!.Copy)
                        : null;
                    var cache = candidateBorrow?.Cache ?? borrowed?.Cache ?? loadedCache!;
                    var signatures = new ReadingSignatureReader(cache);
                    var expected = collectCorrectness
                        ? ApprovedMorphologyReader.Read(cache, ApprovedMorphologyReader.FormsOf(rows.Select(row => row.Word)))
                        : null;
                    if (expected is not null)
                        evidence = evidence with { ApprovedExpectationsSha256 = ApprovedExpectationsDigest.Compute(expected) };
                    for (var i = 0; i < rows.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = rows[i];
                        var item = row.Morphology!;
                        if (item.Analyses.Count > 0)
                        {
                            var signed = new ParseAnalysis[item.Analyses.Count];
                            for (var a = 0; a < signed.Length; a++)
                                signed[a] = signatures.CaptureVerified(item.Analyses[a]);
                            item = item with { Analyses = signed };
                        }
                        rows[i] = row with
                        {
                            Morphology = item,
                            Correctness = expected is null ? null : MorphologyCorrectness.Compare(item,
                                expected.TryGetValue(row.Word, out var approved) ? approved : []),
                        };
                    }
                    if (_sourceDigest(evidence.SourcePath!) != evidence.SourceBytesSha256)
                        throw new InvalidDataException("The source changed while reading Assessment identity.");
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new AssessorUnavailableException(AssessorName, exception.Message);
            }
            var analysis = new BatchAnalysis(rows, evidence.PerWordTimeoutMs, evidence.SourcePath!, evidence.GrammarWarningLines)
            {
                PerWordParserWorkLimit = evidence.PerWordParserWorkLimit,
            };
            var recorded = _retainArtifacts
                ? evidence with { InputProfile = profile }
                : evidence with
                {
                    InputProfile = profile,
                    SourcePath = null,
                    WordsPath = null,
                    TsvPath = null,
                    StandardErrorPath = null,
                    AnalysesPath = null,
                    AnalysesSha256 = null,
                    ImportedSnapshotPath = null,
                    ImportedSnapshotSha256 = null,
                };
            var results = new List<ProducedAssessment>();
            if (wanted.Contains(AssessmentKind.Coverage))
                results.Add(Produced(AssessmentKind.Coverage, new AssessmentRaw.Batch(analysis), recorded));
            if (wanted.Contains(AssessmentKind.Correctness))
                results.Add(Produced(AssessmentKind.Correctness, new AssessmentRaw.Batch(analysis), recorded));
            cancellationToken.ThrowIfCancellationRequested();
            return results.Select(result => result with
            {
                ArtifactLease = artifactLease,
                ParseResumeDirectory = parsed?.ResumeDirectory,
                ParseResumeKey = parsed?.ResumeKey,
                SecondPassResumeKey = parsed?.SecondPassResumeKey,
                ParseResumeWords = parsed?.ResumeWords,
            }).ToArray();
        }
        catch
        {
            if (artifactLease is not null) artifactLease.Dispose();
            else if (directory is not null) DiscardBestEffort(publishedSource, directory);
            throw;
        }
    }

    // The words evidence names this list, not the batch: grammar coverage reads it as the Selection.
    private BatchInvocationEvidence WithOwnWords(BatchInvocationEvidence evidence, IReadOnlyList<string> words)
    {
        var encoding = new UTF8Encoding(false);
        var bytes = encoding.GetBytes(string.Concat(words.Select(word => word + Environment.NewLine)));
        var path = evidence.WordsPath;
        if (_retainArtifacts && path is not null)
        {
            path = Path.Combine(Path.GetDirectoryName(path)!, "words-" + evidence.InvocationId + ".txt");
            File.WriteAllBytes(path, bytes);
        }
        return evidence with
        {
            WordsPath = path,
            WordsSha256 = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
        };
    }

    private sealed record ParsedBatch(BatchInvocationEvidence Evidence, WordAnalysis[] Rows,
        AssessmentArtifactLease? ArtifactLease, string? PublishedSource, string Directory,
        string? ResumeDirectory = null, string? ResumeKey = null, IReadOnlyList<string>? ResumeWords = null,
        string? SecondPassResumeKey = null);

    // One batch over these words: its evidence, and one row for each with the parser's morphology.
    private async Task<ParsedBatch> ParseAsync(AssessmentScope.Words wordsScope, string[] requestedWords, string source,
        Action<TrialWordProgress>? onProgress, Action<bool>? onAdmissionWait, PanGlossImportedSnapshot? importedSnapshot,
        Action<IReadOnlyList<SIL.Motif.Contract.Responses.ParseWordEvidence>>? onPartial,
        Action<IReadOnlyList<string>, string?>? onDispatched, CancellationToken cancellationToken)
    {
        if (ParseRunStatus.Current is { } runStatus)
        {
            var told = onProgress;
            var side = ParseRunStatus.SideOf(PanGlossSlotWait.Current?.Purpose);
            onProgress = progress =>
            {
                runStatus.Words(progress.Completed, progress.Total, side);
                told?.Invoke(progress);
            };
        }
        var invocationId = Guid.NewGuid().ToString("N");
        var directory = _paths.DirectoryFor(invocationId);
        AssessmentArtifactLease? artifactLease = null;
        string? publishedSource = null;
        try
        {
            var resumeDir = _paths.ParseResumeDirectory;
            string? resumeKey = null;
            string? executableDigest = null;
            string? expectedFwDataDigest = null;
            var loaded = new LoadedResume(new Dictionary<string, ResumedParse>(StringComparer.Ordinal));
            ParseInputs? loadedUnder = null;
            if (requestedWords.Length > 0 && ParseResumeStore.HasFiles(resumeDir))
                (loadedUnder, resumeKey, executableDigest, expectedFwDataDigest, loaded) = TryLoadResumed(
                    resumeDir!, wordsScope, requestedWords, source, importedSnapshot);
            var resumed = loaded.Rows;
            var remaining = resumed.Count > 0
                ? requestedWords.Where(word => !resumed.ContainsKey(word)).ToArray()
                : requestedWords;
            var resumedCount = requestedWords.Length - remaining.Length;
            var resolvedVersion = remaining.Length == 0 && resumedCount > 0
                ? (_invoker.ReadExecutableVersion() ?? loaded.ExecutableVersion)
                : null;
            var resolvedPath = remaining.Length == 0 && resumedCount > 0
                ? (_invoker.ExecutablePath ?? loaded.ExecutablePath)
                : null;
            var canFullResume = remaining.Length == 0 && resumedCount > 0 &&
                executableDigest is not null && resumeKey is not null &&
                expectedFwDataDigest is not null &&
                loaded.WarningsKnown &&
                !string.IsNullOrEmpty(resolvedVersion) &&
                !string.Equals(resolvedVersion, "unavailable", StringComparison.OrdinalIgnoreCase);
            if (remaining.Length == 0 && resumedCount > 0 && !canFullResume)
            {
                // Cannot prove grammar warnings or parser version without running PanGloss: parse all words.
                remaining = requestedWords;
                resumedCount = 0;
            }
            if (resumedCount > 0)
                onPartial?.Invoke(requestedWords.Where(resumed.ContainsKey)
                    .Select(word => Kept(resumed[word].Morphology, resumed[word].Row.Outcome)).ToArray());

            using var cacheLock = AssessmentRunLock.Create(directory);
            while (!cacheLock.TryAcquire())
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);

            if (canFullResume)
            {
                onDispatched?.Invoke(requestedWords, executableDigest);
                onProgress?.Invoke(new TrialWordProgress(resumedCount, requestedWords.Length, null));
                return await AssembleFullyResumedAsync(
                    invocationId, directory, wordsScope, requestedWords, source, importedSnapshot,
                    resumeDir!, resumeKey!, executableDigest!, expectedFwDataDigest!,
                    resolvedVersion!, resolvedPath, loaded, onProgress, onAdmissionWait, cancellationToken)
                    .ConfigureAwait(false);
            }

            Action<TrialWordProgress>? batchProgress = resumedCount > 0 && onProgress is not null
                ? wp => onProgress(wp with { Completed = resumedCount + wp.Completed, Total = requestedWords.Length })
                : onProgress;
            var batch = new PanGlossRequest.Batch(
                source, remaining, wordsScope.PerWordLimit, wordsScope.PerWordParserWorkLimit, directory)
                { CollectAnalyses = true, ScreenFirst = true, StreamOutputs = true, Discarded = !_retainArtifacts, OnProgress = batchProgress, OnPartial = onPartial, OnDispatched = onDispatched,
                    OnAdmissionWait = onAdmissionWait,
                    ImportedSnapshot = importedSnapshot,
                    KeepStoppedRowsIn = resumeDir,
                    SharedArtifactDirectory = _retainArtifacts ? _paths.SharedArtifactDirectory : null,
                    FreshArtifactDirectory = () =>
                    {
                        var nextId = Guid.NewGuid().ToString("N");
                        var nextDirectory = _paths.DirectoryFor(nextId);
                        invocationId = nextId;
                        directory = nextDirectory;
                        return nextDirectory;
                    },
                    OnSourcePublished = digest => publishedSource = digest,
                    OnSharedArtifactPublished = key => _paths.RecordSharedSourceOwner(key) };
            TimeSpan? deadline = null;
            if (resumedCount > 0)
            {
                // The deadline allows for every word, as the kept rows may have to be parsed again.
                deadline = PanGlossInvoker.ResolveWallClockCap(batch with { Words = requestedWords }, null);
                var output = InvocationOutput.Capture();
                batch = batch with
                {
                    WordsIfStale = inputs =>
                    {
                        if (resumedCount == 0 || inputs == loadedUnder) return null;
                        resumedCount = 0;
                        using var scope = InvocationOutput.Reinstate(output);
                        PanGlossInvoker.TellDropped(requestedWords.Length);
                        return requestedWords;
                    },
                };
            }
            // Hold acquired batch slots across the first pass, screen, and retry phases.
            await using var batchLease = (_invoker as PanGlossInvoker)?.BeginBatchLeaseScope();
            var outcome = await _invoker.RunAsync(batch,
                "assess:batch", cancellationToken, deadline).ConfigureAwait(false);
            artifactLease = (outcome as PanGlossOutcome.Completed)?.ArtifactLease;
            if (artifactLease is not null)
                artifactLease.OnDiscarded = () =>
                {
                    DiscardBestEffort(publishedSource, directory);
                };
            if (outcome is PanGlossOutcome.Cancelled)
                throw new OperationCanceledException(cancellationToken);
            if (outcome is not PanGlossOutcome.Completed { BatchEvidence: { } evidence } completed)
                throw new AssessorUnavailableException(AssessorName,
                    outcome is PanGlossOutcome.Completed ? "The invocation returned no retained evidence." : outcome.Message)
                {
                    ExecutableMissing = outcome is PanGlossOutcome.Unavailable { ExecutableMissing: true },
                    SlotsBusyDetail = outcome is PanGlossOutcome.Unavailable { SlotsBusy: true } ? outcome.Message : null,
                    ParserRefusal = outcome as PanGlossOutcome.Refused,
                    MemoryKill = (outcome as PanGlossOutcome.MemoryLimit)?.Kill,
                };
            var shared = _retainArtifacts ? _paths.SharedArtifactDirectory : null;
            var expectedSource = shared is null
                ? Path.Combine(MachineScope.FullPath(directory), "source.fwdata")
                : Path.Combine(MachineScope.FullPath(shared), evidence.SourceBytesSha256.Replace("sha256:", "", StringComparison.Ordinal),
                    AssessmentSourceFolders.FwDataName);
            var comparison = HostPaths.Comparison;
            var actualSource = MachineScope.FullPath(evidence.SourcePath!);
            var matchingArtifacts = evidence.InvocationId == invocationId &&
                (string.Equals(actualSource, expectedSource, comparison) ||
                 string.Equals(actualSource, Path.Combine(MachineScope.FullPath(directory), "source.fwdata"), comparison) ||
                 batch.Discarded && string.Equals(actualSource, MachineScope.FullPath(source), comparison));
            if (!matchingArtifacts || evidence.PerWordParserWorkLimit != wordsScope.PerWordParserWorkLimit ||
                evidence.PerWordTimeoutMs != (wordsScope.PerWordLimit is { } timeLimit
                    ? (int)timeLimit.TotalMilliseconds : null) ||
                evidence.Threads != batch.ThreadCount)
                throw new AssessorUnavailableException(AssessorName, "The invocation evidence does not match the requested scope.");
            try
            {
                if (BatchInvocationEvidence.DigestFile(evidence.TsvPath!) != evidence.TsvSha256)
                    throw new InvalidDataException("The retained TSV artifact changed.");
                if (!string.IsNullOrEmpty(completed.Output) &&
                    !BatchInvocationEvidence.TextMatchesDigest(completed.Output, evidence.TsvSha256))
                    throw new InvalidDataException("The completed TSV payload does not match retained evidence.");
                if (completed.MorphologyOutput is not null && evidence.AnalysesSha256 is not null &&
                    !BatchInvocationEvidence.TextMatchesDigest(completed.MorphologyOutput, evidence.AnalysesSha256))
                    throw new InvalidDataException("The completed morphology payload does not match retained evidence.");
                if (evidence.AnalysesPath is not null && evidence.AnalysesSha256 is not null &&
                    BatchInvocationEvidence.DigestFile(evidence.AnalysesPath) != evidence.AnalysesSha256)
                    throw new InvalidDataException("The retained morphology artifact changed.");
                if (resumedCount > 0 && evidence.AnalysesPath is not null)
                {
                    var wordsPath = _retainArtifacts ? evidence.WordsPath : null;
                    MergeResumedIntoFiles(evidence.TsvPath!, evidence.AnalysesPath, wordsPath, requestedWords, remaining, resumed);
                    var wordsBytes = new UTF8Encoding(false).GetBytes(string.Concat(requestedWords.Select(word => word + Environment.NewLine)));
                    var wordsSha = wordsPath is not null
                        ? BatchInvocationEvidence.DigestFile(wordsPath)
                        : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(wordsBytes));
                    evidence = evidence with
                    {
                        WordsSha256 = wordsSha,
                        TsvSha256 = BatchInvocationEvidence.DigestFile(evidence.TsvPath!),
                        AnalysesSha256 = BatchInvocationEvidence.DigestFile(evidence.AnalysesPath),
                        ResumedWords = resumedCount,
                    };
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new AssessorUnavailableException(AssessorName, exception.Message);
            }
            var extractedWarnings = BatchInvocationEvidence.ExtractWarnings(completed.StandardError);
            var mergedWarnings = resumedCount > 0
                ? ParseResumeStore.MergeWarnings(loaded.GrammarWarnings, extractedWarnings)
                : extractedWarnings;
            evidence = evidence with { GrammarWarnings = mergedWarnings };
            var retryFirstBatch = batch with { Words = requestedWords };
            StoppedWordRetryRunner.Outcome? retried = null;
            // Stopped words run again under a longer limit, or the second-pass limits; the record names each.
            if (evidence.AnalysesPath is not null && evidence.AnalysesSha256 is not null)
            {
                try
                {
                    retried = await StoppedWordRetryRunner.RunAsync(_invoker, _paths, retryFirstBatch, evidence,
                        onAdmissionWait, cancellationToken, wordsScope.SecondPass, onProgress).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
                {
                    throw new AssessorUnavailableException(AssessorName, exception.Message);
                }
                if (retried is not null)
                    evidence = retried.Evidence;
            }
            // Named from what parsed: kept rows that were dropped had another key.
            if (resumeDir is not null)
                resumeKey = ParseResumeStore.Key(
                    importedSnapshot?.SnapshotSha256 ?? evidence.SourceBytesSha256,
                    evidence.ExecutableBytesSha256, batch);
            var rows = ReadAndValidateRows(requestedWords, evidence, retried);
            return new ParsedBatch(evidence, rows, artifactLease, publishedSource, directory, resumeDir, resumeKey, requestedWords,
                retried?.ResumeKey);
        }
        catch
        {
            if (artifactLease is not null) artifactLease.Dispose();
            else DiscardBestEffort(publishedSource, directory);
            throw;
        }
    }

    // Evidence for this source over no words, so a list answered wholly from stored rows loads no grammar.
    private async Task<ParsedBatch> WithoutParsingAsync(AssessmentScope.Words wordsScope, string source,
        PanGlossImportedSnapshot? importedSnapshot, BatchInvocationEvidence earlier,
        Action<TrialWordProgress>? onProgress, Action<bool>? onAdmissionWait, CancellationToken cancellationToken)
    {
        var invocationId = Guid.NewGuid().ToString("N");
        var directory = _paths.DirectoryFor(invocationId);
        using var cacheLock = AssessmentRunLock.Create(directory);
        while (!cacheLock.TryAcquire())
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        var loaded = new LoadedResume(new Dictionary<string, ResumedParse>(StringComparer.Ordinal),
            GrammarWarnings: earlier.GrammarWarnings, WarningsKnown: true);
        return await AssembleFullyResumedAsync(invocationId, directory, wordsScope, [], source, importedSnapshot,
            _paths.ParseResumeDirectory, null, earlier.ExecutableBytesSha256, _sourceDigest(source),
            earlier.ExecutableVersion!, _invoker.ExecutablePath ?? earlier.ExecutablePath, loaded, onProgress, onAdmissionWait,
            cancellationToken).ConfigureAwait(false);
    }

    private (ParseInputs? Inputs, string? Key, string? ExecutableDigest, string? SourceDigest, LoadedResume Loaded) TryLoadResumed(
        string resumeDir, AssessmentScope.Words wordsScope, string[] requestedWords, string source,
        PanGlossImportedSnapshot? importedSnapshot)
    {
        var empty = new LoadedResume(new Dictionary<string, ResumedParse>(StringComparer.Ordinal));
        string? executableDigest;
        string fwDataDigest;
        try
        {
            executableDigest = _invoker.ExecutableSha256;
            if (executableDigest is null) return (null, null, null, null, empty);
            if (_invoker.RefusesListedStemGuesses && !ListedStemGuesses.GuessesRoots(source) &&
                _invoker.ExecutablePath is { } executablePath && File.Exists(executablePath))
                executableDigest = ListedStemGuesses.ParserKeyOfFile(executablePath, false);
            fwDataDigest = _sourceDigest(source);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, null, null, null, empty);
        }
        var keySourceDigest = importedSnapshot?.SnapshotSha256 ?? fwDataDigest;
        var probeBatch = new PanGlossRequest.Batch(
            source, requestedWords, wordsScope.PerWordLimit, wordsScope.PerWordParserWorkLimit)
            { ScreenFirst = true };
        var inputs = ParseInputs.Of(keySourceDigest, executableDigest, probeBatch);
        return (inputs, inputs.Key, executableDigest, fwDataDigest,
            ParseResumeStore.TryLoad(resumeDir, inputs.Key, requestedWords));
    }

    private async Task<ParsedBatch> AssembleFullyResumedAsync(
        string invocationId, string directory, AssessmentScope.Words wordsScope, string[] requestedWords,
        string source, PanGlossImportedSnapshot? importedSnapshot, string? resumeDir, string? resumeKey,
        string executableDigest, string expectedFwDataDigest, string executableVersion, string? executablePath,
        LoadedResume loaded, Action<TrialWordProgress>? onProgress, Action<bool>? onAdmissionWait,
        CancellationToken cancellationToken)
    {
        var resumed = loaded.Rows;
        string? publishedSource = null;
        WorkerMutexOwner? sharedLease = null;
        AssessmentArtifactLease? batchLease = null;
        var createdDirectory = false;
        try
        {
            Directory.CreateDirectory(directory);
            createdDirectory = true;
            var sourcePath = _retainArtifacts
                ? StageSourceForResumed(source, directory, cancellationToken, out publishedSource, out sharedLease)
                : MachineScope.FullPath(source);
            var actualSourceDigest = _sourceDigest(sourcePath);
            if (!string.Equals(actualSourceDigest, expectedFwDataDigest, StringComparison.Ordinal))
                throw new AssessorUnavailableException(AssessorName,
                    "The grammar source changed while resuming the parse.");
            if (importedSnapshot is not null && !importedSnapshot.Matches(sourcePath))
                throw new AssessorUnavailableException(AssessorName,
                    "The imported snapshot or its project changed while resuming the parse.");
            var utf8 = new UTF8Encoding(false);
            var wordsPath = Path.Combine(directory, "words.txt");
            var tsvPath = Path.Combine(directory, "out.tsv");
            var analysesPath = Path.Combine(directory, "analyses.jsonl");
            var stderrPath = Path.Combine(directory, "stderr.txt");
            var stderrText = loaded.GrammarWarnings ?? string.Empty;
            File.WriteAllText(wordsPath, string.Concat(requestedWords.Select(word => word + Environment.NewLine)), utf8);
            File.WriteAllText(stderrPath, stderrText, utf8);
            using (var tsvWriter = new StreamWriter(tsvPath, append: false, utf8) { NewLine = "\n" })
            using (var analysesWriter = new StreamWriter(analysesPath, append: false, utf8) { NewLine = "\n" })
            {
                for (var i = 0; i < requestedWords.Length; i++)
                {
                    var item = resumed[requestedWords[i]];
                    tsvWriter.WriteLine(ParseResumeStore.FormatTsvLine(i, item.Row));
                    analysesWriter.WriteLine(ParseResumeStore.RewriteAnalysisIndex(item.AnalysisJson, i));
                }
            }
            var evidence = new BatchInvocationEvidence(
                invocationId,
                sourcePath,
                actualSourceDigest,
                executableDigest,
                wordsPath,
                BatchInvocationEvidence.DigestFile(wordsPath),
                tsvPath,
                BatchInvocationEvidence.DigestFile(tsvPath),
                stderrPath,
                BatchInvocationEvidence.DigestText(stderrText, includePreamble: false),
                wordsScope.PerWordLimit is { } timeLimit ? (int)timeLimit.TotalMilliseconds : null,
                wordsScope.PerWordParserWorkLimit,
                PanGlossCpuBudget.DefaultBatchThreadCount)
            {
                GrammarExportFormat = GrammarExportFormats.ForPath(sourcePath),
                ExecutableVersion = executableVersion,
                ExecutablePath = executablePath,
                AnalysesPath = analysesPath,
                AnalysesSha256 = BatchInvocationEvidence.DigestFile(analysesPath),
                ImportedSnapshotPath = importedSnapshot is { Ephemeral: false } kept ? kept.Path : null,
                ImportedSnapshotSha256 = importedSnapshot is { Ephemeral: false } keptSha ? keptSha.SnapshotSha256 : null,
                GrammarWarnings = loaded.GrammarWarnings,
                ResumedWords = requestedWords.Length,
            };
            var retryBatch = new PanGlossRequest.Batch(
                sourcePath, requestedWords, wordsScope.PerWordLimit, wordsScope.PerWordParserWorkLimit, directory)
            {
                CollectAnalyses = true,
                ScreenFirst = true,
                StreamOutputs = true,
                Discarded = !_retainArtifacts,
                ImportedSnapshot = importedSnapshot,
                KeepStoppedRowsIn = resumeDir,
                SharedArtifactDirectory = _retainArtifacts ? _paths.SharedArtifactDirectory : null,
                OnSourcePublished = digest => publishedSource = digest,
                OnSharedArtifactPublished = key => _paths.RecordSharedSourceOwner(key),
                OnAdmissionWait = onAdmissionWait,
            };
            StoppedWordRetryRunner.Outcome? retried;
            try
            {
                await using var slotLease = (_invoker as PanGlossInvoker)?.BeginBatchLeaseScope();
                retried = await StoppedWordRetryRunner.RunAsync(_invoker, _paths, retryBatch, evidence,
                    onAdmissionWait, cancellationToken, wordsScope.SecondPass, onProgress).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
            {
                throw new AssessorUnavailableException(AssessorName, exception.Message);
            }
            if (retried is not null)
                evidence = retried.Evidence;
            var rows = ReadAndValidateRows(requestedWords, evidence, retried);
            if (_retainArtifacts)
            {
                batchLease = new AssessmentArtifactLease(directory, sharedLease);
                sharedLease = null;
                var capturedPublished = publishedSource;
                batchLease.OnDiscarded = () => DiscardBestEffort(capturedPublished, directory);
            }
            return new ParsedBatch(evidence, rows, batchLease, publishedSource, directory, resumeDir, resumeKey, requestedWords,
                retried?.ResumeKey);
        }
        catch
        {
            if (batchLease is not null)
            {
                batchLease.Dispose();
                batchLease = null;
            }
            else
            {
                sharedLease?.Dispose();
                sharedLease = null;
                if (createdDirectory) TryDeleteDirectory(directory);
                DiscardBestEffort(publishedSource, directory);
            }
            throw;
        }
        finally
        {
            sharedLease?.Dispose();
            if (createdDirectory && !_retainArtifacts)
            {
                TryDeleteDirectory(directory);
                try { _paths.DiscardRunMarker(directory); }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Trace($"could not drop the run marker of '{directory}'", exception);
                }
            }
        }
    }

    private string StageSourceForResumed(string source, string directory, CancellationToken cancellationToken,
        out string? publishedSource, out WorkerMutexOwner? sharedLease)
    {
        publishedSource = null;
        sharedLease = null;
        var stagedSource = Path.Combine(MachineScope.FullPath(directory), "source" + Path.GetExtension(source));
        var isFwData = string.Equals(Path.GetExtension(source), ".fwdata", StringComparison.OrdinalIgnoreCase);
        if (_paths.SharedArtifactDirectory is { } sharedDirectory)
        {
            Directory.CreateDirectory(sharedDirectory);
            var lease = AssessmentRunLock.CreateSharedSourceLock(sharedDirectory, exclusive: false);
            while (!lease.TryAcquire())
            {
                cancellationToken.ThrowIfCancellationRequested();
                cancellationToken.WaitHandle.WaitOne(AssessmentRunLock.RetryInterval);
            }
            try
            {
                stagedSource = isFwData
                    ? AssessmentSourceFolders.Publish(sharedDirectory, source)
                    : SharedAssessmentArtifacts.Publish(sharedDirectory, source);
                var publishedKey = isFwData
                    ? Path.GetFileName(Path.GetDirectoryName(stagedSource)!)
                    : Path.GetFileNameWithoutExtension(stagedSource);
                if (isFwData) publishedSource = publishedKey;
                _paths.RecordSharedSourceOwner(publishedKey);
                sharedLease = lease;
                return stagedSource;
            }
            catch (InvalidDataException)
            {
                lease.Dispose();
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        if (isFwData) AssessmentSourceFolders.Copy(source, stagedSource);
        else File.Copy(source, stagedSource, overwrite: false);
        return stagedSource;
    }

    internal static void MergeResumedIntoFiles(
        string tsvPath, string analysesPath, string? wordsPath,
        string[] requestedWords, string[] remaining, IReadOnlyDictionary<string, ResumedParse> resumed)
    {
        var utf8 = new UTF8Encoding(false);
        var tsvTemp = tsvPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var analysesTemp = analysesPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var wordsTemp = wordsPath is null ? null : wordsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var freshTsvReader = new StreamReader(tsvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            using (var freshAnalysesReader = new StreamReader(analysesPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            using (var tsvWriter = new StreamWriter(tsvTemp, append: false, utf8) { NewLine = "\n" })
            using (var analysesWriter = new StreamWriter(analysesTemp, append: false, utf8) { NewLine = "\n" })
            {
                var freshCursor = 0;
                for (var i = 0; i < requestedWords.Length; i++)
                {
                    var word = requestedWords[i];
                    if (resumed.TryGetValue(word, out var kept))
                    {
                        tsvWriter.WriteLine(ParseResumeStore.FormatTsvLine(i, kept.Row));
                        analysesWriter.WriteLine(ParseResumeStore.RewriteAnalysisIndex(kept.AnalysisJson, i));
                    }
                    else
                    {
                        if (freshCursor >= remaining.Length)
                            throw new InvalidDataException("The merged batch ran out of fresh rows.");
                        var freshTsvLine = ReadNextFreshTsvLine(freshTsvReader, freshCursor, remaining[freshCursor]);
                        var freshAnalysisLine = ReadNextFreshAnalysisLine(freshAnalysesReader)
                            ?? throw new InvalidDataException("The batch did not return one morphology row for every remaining word.");
                        var columns = freshTsvLine.Split('\t');
                        columns[0] = i.ToString(CultureInfo.InvariantCulture);
                        tsvWriter.WriteLine(string.Join('\t', columns));
                        analysesWriter.WriteLine(ParseResumeStore.RewriteAnalysisIndex(freshAnalysisLine, i));
                        freshCursor++;
                    }
                }
                if (freshCursor != remaining.Length)
                    throw new InvalidDataException("The merged batch did not consume every fresh row.");
                if (TryReadNextResultTsvLine(freshTsvReader) is not null)
                    throw new InvalidDataException("The batch returned extra TSV rows beyond the remaining words.");
                if (ReadNextFreshAnalysisLine(freshAnalysesReader) is not null)
                    throw new InvalidDataException("The batch returned extra morphology rows beyond the remaining words.");
            }
            if (wordsTemp is not null)
                File.WriteAllText(wordsTemp, string.Concat(requestedWords.Select(word => word + Environment.NewLine)), utf8);
            File.Move(tsvTemp, tsvPath, overwrite: true);
            File.Move(analysesTemp, analysesPath, overwrite: true);
            if (wordsTemp is not null && wordsPath is not null)
                File.Move(wordsTemp, wordsPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tsvTemp);
            TryDeleteFile(analysesTemp);
            if (wordsTemp is not null) TryDeleteFile(wordsTemp);
        }
    }

    private static string ReadNextFreshTsvLine(StreamReader reader, int expectedIndex, string expectedWord)
    {
        var line = TryReadNextResultTsvLine(reader)
            ?? throw new InvalidDataException("The batch did not return one ordered result for every remaining word.");
        var columns = line.Split('\t');
        if (!int.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ||
            index != expectedIndex ||
            !string.Equals(columns[1], expectedWord, StringComparison.Ordinal))
            throw new InvalidDataException("The batch did not return one ordered result for every remaining word.");
        return line;
    }

    private static string? TryReadNextResultTsvLine(StreamReader reader)
    {
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var columns = line.Split('\t');
            if (columns.Length < 5 ||
                !int.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ||
                !int.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                continue;
            return line;
        }
        return null;
    }

    private static string? ReadNextFreshAnalysisLine(StreamReader reader)
    {
        while (reader.ReadLine() is { } raw)
            if (!string.IsNullOrWhiteSpace(raw)) return raw;
        return null;
    }

    private WordAnalysis[] ReadAndValidateRows(
        string[] requestedWords, BatchInvocationEvidence evidence, StoppedWordRetryRunner.Outcome? retried)
    {
        var rows = new WordAnalysis[requestedWords.Length];
        var rowCount = 0;
        try
        {
            foreach (var row in BatchTsvParser.ReadFile(evidence.TsvPath!))
            {
                if (rowCount >= requestedWords.Length || row.Index != rowCount ||
                    !string.Equals(row.Word, requestedWords[rowCount], StringComparison.Ordinal))
                    throw new AssessorUnavailableException(AssessorName,
                        "The batch did not return exactly one ordered result for every requested word.");
                rows[rowCount++] = row;
            }
        }
        catch (InvalidOperationException exception)
        {
            throw new AssessorUnavailableException(AssessorName, exception.Message);
        }
        if (rowCount != requestedWords.Length)
            throw new AssessorUnavailableException(AssessorName,
                "The batch did not return exactly one ordered result for every requested word.");
        var unavailableWarnings =
            BatchInvocationEvidence.UnsupportedGrammarWarnings(evidence.FirstPassGrammarWarningLines);
        var retryWarnings = BatchInvocationEvidence.UnsupportedGrammarWarnings(
            evidence.StoppedWordRetry?.GrammarWarningLines ?? []);
        var retriedWarnings = unavailableWarnings.Concat(retryWarnings).Distinct(StringComparer.Ordinal).ToArray();
        if (evidence.AnalysesPath is null || evidence.AnalysesSha256 is null)
            throw new AssessorUnavailableException(AssessorName, "The invocation returned no retained morphology evidence.");
        try
        {
            if (BatchInvocationEvidence.DigestFile(evidence.AnalysesPath) != evidence.AnalysesSha256)
                throw new InvalidDataException("The retained morphology artifact changed.");
            var rowIndex = 0;
            foreach (var parsedItem in ParseMorphEvidence.ReadFile(evidence.AnalysesPath, requestedWords))
            {
                var row = rows[rowIndex];
                var item = parsedItem;
                var expectedOutcome = item.InvalidShape ? WordOutcome.Skipped : item.TimedOut ? WordOutcome.TimedOut
                    : item.Capped ? WordOutcome.Capped : item.Analyses.Count + item.Unavailable.Count > 0
                        ? WordOutcome.Analysed : WordOutcome.NoAnalysis;
                if (row.ElapsedMs != item.ElapsedMs || row.Screened != item.Screened ||
                    row.Outcome != expectedOutcome && !(row.Outcome == WordOutcome.MemoryCapped && expectedOutcome == WordOutcome.Capped))
                    throw new InvalidDataException("TSV and morphology evidence describe different search outcomes.");
                var retry = retried?.RetriedIndices.Contains(row.Index) == true ? retried : null;
                item = BatchInvocationEvidence.WithUnsupportedGrammar(item,
                    retry is not null ? retriedWarnings : unavailableWarnings);
                rows[rowIndex] = retry is null
                    ? row with { Morphology = item }
                    : row with { Morphology = item, WasRetried = true };
                rowIndex++;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new AssessorUnavailableException(AssessorName, exception.Message);
        }
        return rows;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    // Cleanup never replaces the failure that caused it.
    private void DiscardBestEffort(string? sourceSha256, string directory)
    {
        if (sourceSha256 is not null)
            try { _paths.ReleaseUnretainedSource(sourceSha256); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Trace($"could not release the unretained source '{sourceSha256}'", exception);
            }
        try { _paths.DiscardRunMarker(directory); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Trace($"could not drop the run marker of '{directory}'", exception);
        }
    }

    private void Trace(string what, Exception exception)
    {
        try { _report($"warning: {what}: {exception.GetType().Name}: {exception.Message}"); }
        catch (Exception reportFailure) when (reportFailure is not OutOfMemoryException) { }
    }

    private static ProducedAssessment Produced(
        AssessmentKind kind, AssessmentRaw raw, BatchInvocationEvidence evidence) =>
        new(kind, evidence.SourceBytesSha256, null, null, null, null, null, raw) { Invocation = evidence };

    // A partial list carries no outcome, so a kept row has to say that its cap was the memory limit.
    private static SIL.Motif.Contract.Responses.ParseWordEvidence Kept(
        SIL.Motif.Contract.Responses.ParseWordEvidence row, WordOutcome outcome) =>
        outcome == WordOutcome.MemoryCapped ? row with { MemoryCapped = true } : row;
}
