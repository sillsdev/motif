using SIL.Motif.Host;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Parsimony;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// One typed request for a PanGloss subcommand. Command availability is checked per request so an older
/// executable can still run supported commands, pinned by `MissingProducerAndOldCapabilityPreserveOrdinaryRequests`.
/// </summary>
public abstract record PanGlossRequest
{
    public const long DefaultPerWordParserWorkLimit = ParserWorkLimit.DefaultWork;

    private PanGlossRequest() { }

    /// <summary>Receives whether this request is waiting for machine parser capacity.</summary>
    [JsonIgnore]
    public Action<bool>? OnAdmissionWait { get; init; }

    /// <summary>Variables set for the child over the parser's allowlisted environment.</summary>
    internal IReadOnlyDictionary<string, string>? EnvironmentSet { get; init; }

    /// <summary>
    /// Whether this parse runs with the project's listed-stem guess option. The invoker sets it from the project's setting;
    /// it reaches the command line only of a request that parses words.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RefuseListedStemGuesses { get; init; }

    /// <summary>The grammar this request parses words against, or null when it parses none and takes no parse option.</summary>
    internal virtual string? ParsedGrammar => null;

    /// <summary>Appends the option the project's setting becomes, for the one-shot and the resident parser alike.</summary>
    internal static void AddListedStemRefusal(ICollection<string> arguments, bool refused)
    {
        if (refused) arguments.Add(ListedStemGuesses.Option);
    }

    /// <summary>The subcommand this request runs, as the binary spells it.</summary>
    public abstract string Subcommand { get; }

    /// <summary>Whether a nonzero exit that wrote <paramref name="standardOutput"/> still produced a usable result.</summary>
    internal virtual bool AcceptsNonzeroExit(string standardOutput) => false;

    /// <summary>Throws for a request a caller has built wrongly; this is programmer error, not an outcome.</summary>
    internal abstract void Validate();

    /// <summary>Writes whatever the subcommand must read from disk into the invocation's scratch directory.</summary>
    internal virtual Task PrepareAsync(string scratch, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Appends the subcommand and its arguments, one item each so paths need no quoting.</summary>
    internal abstract void AddArguments(ProcessStartInfo startInfo, string scratch);

    /// <summary>Turns process output into the request's outcome.</summary>
    internal abstract PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
        TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests);

    /// <summary>Measures explicit phonology examples under one request-wide resource ceiling.</summary>
    public sealed record PhonologyExamples(string GrammarPath, IReadOnlyList<PhonologyExample> Examples,
        PhonologyLimits Limits) : PanGlossRequest
    {
        internal PhonologyInvocationInputs? Inputs { get; init; }
        public override string Subcommand => "phonology-examples";
        internal override void Validate() => PhonologyInvocationInputs.Freeze(this);
        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            startInfo.ArgumentList.Add(Subcommand);
            startInfo.ArgumentList.Add(GrammarPath);
            startInfo.ArgumentList.Add(Path.Combine(scratch, "request.json"));
            startInfo.ArgumentList.Add("--out");
            startInfo.ArgumentList.Add(Path.Combine(scratch, "result.json"));
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            try
            {
                var bytes = PhonologyInvocationInputs.ReadBounded(Path.Combine(scratch, "result.json"));
                var measurement = PhonologyExamplesReader.Read(bytes, Examples, Limits,
                    Inputs ?? throw new InvalidOperationException("Phonology inputs were not prepared."));
                return new PanGlossOutcome.Completed(string.Empty, standardError, elapsed) { Phonology = measurement };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                ArgumentException or InvalidOperationException or FormatException or OverflowException)
            {
                return new PanGlossOutcome.Incomplete("Invalid phonology evidence: " + exception.Message, standardError);
            }
        }
    }

    /// <summary>
    /// <c>pangloss batch</c> over a word list, a thread budget derived from half the machine's processor count
    /// with a minimum of one, and a per-word limit. The queue
    /// admits one job machine-wide; operating-system CPU rate limits apply where available.
    /// </summary>
    public sealed record Batch(
        string ProjectFilePath, IReadOnlyList<string> Words, TimeSpan? PerWordLimit,
        ParserWorkLimit? PerWordParserWorkLimit = null, string? ArtifactDirectory = null)
        : PanGlossRequest
    {
        public bool CollectAnalyses { get; init; }

        /// <summary>Asks each analysis for its morphs' spans and the rules that fired (<c>--morph-spans --rules-fired</c>).</summary>
        internal bool CollectMorphSpans { get; init; }

        /// <summary>
        /// The caller's own folder for the batch's files. The outputs stay there unread and nothing is staged, hashed or
        /// deleted; the caller removes the folder. Not with <see cref="ArtifactDirectory"/>.
        /// </summary>
        internal string? WorkDirectory { get; init; }

        /// <summary>
        /// How long the batch may write nothing before it is stopped as hung and reported as
        /// <see cref="PanGlossOutcome.TimedOut"/>; its total time is not limited by this.
        /// </summary>
        internal TimeSpan? StallWindow { get; init; }

        /// <summary>A snapshot produced from this run's project, bound to both files' exact bytes.</summary>
        public PanGlossImportedSnapshot? ImportedSnapshot { get; init; }

        internal string? SharedArtifactDirectory { get; init; }

        /// <summary>
        /// Asked once the run's inputs are known and before the parser starts, with null when they cannot be read;
        /// answers the words to parse.
        /// </summary>
        internal Func<ParseInputs?, IReadOnlyList<string>>? WordsFor { get; init; }

        /// <summary>
        /// Asked as <see cref="WordsFor"/> is, and only when that is unset: answers, once, every word to parse instead
        /// when rows the result was to join are no longer of these inputs, and otherwise null.
        /// </summary>
        internal Func<ParseInputs?, IReadOnlyList<string>?>? WordsIfStale { get; init; }

        /// <summary>Called about once a second while the parser runs, with the run's folder, until it answers false.</summary>
        internal Func<string, bool>? WhileRunning { get; init; }

        /// <summary>Where <see cref="WhileRunning"/> is called from, when not on the job's own lane.</summary>
        internal Timing.ITimingLane? WatchLane { get; init; }

        /// <summary>Receives <see cref="ResumeKey"/> once it is known.</summary>
        internal Action<string>? OnResumeKey { get; init; }

        /// <summary>Set while the batch holds the small lane: stops the parser when the lane's time is up.</summary>
        internal CancellationToken LaneBound { get; init; }

        /// <summary>
        /// Receives the run's folder, before it is deleted, when the parser was stopped or failed without a result.
        /// </summary>
        internal Action<string>? OnLaneStop { get; init; }

        /// <summary>Where an interrupted batch's finished words are kept; needs <see cref="ArtifactDirectory"/>.</summary>
        internal string? KeepStoppedRowsIn { get; init; }

        /// <summary>Supplies a fresh artifact directory when a moved or retried run cannot reuse its first one.</summary>
        internal Func<string>? FreshArtifactDirectory { get; init; }

        /// <summary>The key those words are kept under, set when the batch's inputs are staged.</summary>
        internal string? ResumeKey { get; init; }

        /// <summary>Receives the folder name (the source's sha256) when this batch published a shared source folder.</summary>
        internal Action<string>? OnSourcePublished { get; init; }

        /// <summary>Receives the digest key when this batch publishes or reuses any shared source or snapshot artifact.</summary>
        internal Action<string>? OnSharedArtifactPublished { get; init; }

        internal bool WorkColumns { get; init; }

        /// <summary>Passes <c>--screen-first skip</c> so words rejected by the sound screen are not parsed.</summary>
        internal bool ScreenFirst { get; init; }

        /// <summary>When true and <see cref="ArtifactDirectory"/> is set, hashes output files by streaming without loading whole-file strings into memory.</summary>
        internal bool StreamOutputs { get; init; }

        /// <summary>
        /// The run's files are deleted once their rows are committed: the parser reads the project where it is, and
        /// its files go to memory while they fit (<see cref="RamScratch"/>), else to <see cref="ArtifactDirectory"/>.
        /// </summary>
        internal bool Discarded { get; init; }


        /// <summary>PanGloss worker threads for this batch, populated from the machine CPU budget.</summary>
        internal int ThreadCount { get; init; } = PanGlossCpuBudget.DefaultBatchThreadCount;

        /// <summary>Receives progress from the batch's flushed word rows.</summary>
        public Action<TrialWordProgress>? OnProgress { get; init; }

        /// <summary>Receives validated, attributable morphology rows from an interrupted batch.</summary>
        public Action<IReadOnlyList<SIL.Motif.Contract.Responses.ParseWordEvidence>>? OnPartial { get; init; }

        /// <summary>Receives the exact words and any available executable digest when the batch child starts.</summary>
        public Action<IReadOnlyList<string>, string?>? OnDispatched { get; init; }

        public override string Subcommand => "batch";

        internal override string? ParsedGrammar => ProjectFilePath;

        internal override void Validate()
        {
            if (string.IsNullOrWhiteSpace(ProjectFilePath)) throw new ArgumentException("Required.", nameof(ProjectFilePath));
            ArgumentNullException.ThrowIfNull(Words);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ThreadCount);
            if (WorkDirectory is not null && ArtifactDirectory is not null)
                throw new ArgumentException("A batch has a work folder or an artifact folder, not both.", nameof(WorkDirectory));
            if (PerWordLimit is { } timeLimit && timeLimit <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(PerWordLimit), "A per-word limit must be positive.");
            if (!File.Exists(ProjectFilePath))
                throw new FileNotFoundException("The project file the parser must read does not exist.", ProjectFilePath);
            if (ImportedSnapshot is { } snapshot && !snapshot.Matches(ProjectFilePath))
                throw new InvalidDataException("The imported snapshot or its project changed.");
        }

        internal override Task PrepareAsync(string scratch, CancellationToken cancellationToken) =>
            File.WriteAllLinesAsync(Path.Combine(scratch, "words.txt"), Words, cancellationToken);

        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            startInfo.ArgumentList.Add("batch");
            startInfo.ArgumentList.Add(ImportedSnapshot?.Path ?? ProjectFilePath);
            startInfo.ArgumentList.Add(Path.Combine(scratch, "words.txt"));
            startInfo.ArgumentList.Add("--out");
            startInfo.ArgumentList.Add(Path.Combine(scratch, "out.tsv"));
            if (PerWordLimit is { } timeLimit)
            {
                startInfo.ArgumentList.Add("--word-timeout-ms");
                startInfo.ArgumentList.Add(((int)timeLimit.TotalMilliseconds).ToString(CultureInfo.InvariantCulture));
            }
            startInfo.ArgumentList.Add("--work-cap");
            startInfo.ArgumentList.Add((PerWordParserWorkLimit ?? ParserWorkLimit.Default).ToWorkCapArgument());
            // PanGloss limits a batch that names no number; Motif selects its words itself, so it asks for every one.
            startInfo.ArgumentList.Add("--max-words");
            startInfo.ArgumentList.Add("all");
            if (WorkColumns) startInfo.ArgumentList.Add("--work-columns");
            if (ScreenFirst)
            {
                startInfo.ArgumentList.Add("--screen-first");
                startInfo.ArgumentList.Add("skip");
            }
            startInfo.ArgumentList.Add("--threads");
            startInfo.ArgumentList.Add(ThreadCount.ToString(CultureInfo.InvariantCulture));
            if (CollectAnalyses)
            {
                // Without this a repeated ending is named once, so what a person reads is short of what was parsed.
                startInfo.ArgumentList.Add("--morph-occurrences");
                startInfo.ArgumentList.Add("--analyses");
                startInfo.ArgumentList.Add(Path.Combine(scratch, "analyses.jsonl"));
            }
            if (CollectMorphSpans)
            {
                startInfo.ArgumentList.Add("--morph-spans");
                startInfo.ArgumentList.Add("--rules-fired");
            }
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            var outPath = Path.Combine(scratch, "out.tsv");
            var analysesPath = Path.Combine(scratch, "analyses.jsonl");
            if (CollectAnalyses && !File.Exists(analysesPath))
                return new PanGlossOutcome.Incomplete("The batch wrote no requested morphology evidence.", standardError);

            if (WorkDirectory is not null) return new PanGlossOutcome.Completed(string.Empty, standardError, elapsed);

            if (ArtifactDirectory is not null && StreamOutputs)
            {
                var tsvDigest = File.Exists(outPath) ? BatchInvocationEvidence.DigestFile(outPath) : null;
                var analysesDigest = CollectAnalyses ? BatchInvocationEvidence.DigestFile(analysesPath) : null;
                batchFileDigests = new BatchInvocationEvidence.BatchFileDigests(tsvDigest, analysesDigest);
                return new PanGlossOutcome.Completed(string.Empty, standardError, elapsed);
            }

            BatchInvocationEvidence.TextSnapshot? tsvSnapshot = null;
            var tsv = string.Empty;
            if (File.Exists(outPath))
            {
                if (ArtifactDirectory is null) tsv = File.ReadAllText(outPath);
                else
                {
                    tsvSnapshot = BatchInvocationEvidence.ReadTextWithDigest(outPath);
                    tsv = tsvSnapshot.Text.TrimStart('\uFEFF');
                }
            }
            BatchInvocationEvidence.TextSnapshot? analysesSnapshot = null;
            string? morphology = null;
            if (CollectAnalyses)
            {
                if (ArtifactDirectory is null) morphology = File.ReadAllText(analysesPath);
                else
                {
                    analysesSnapshot = BatchInvocationEvidence.ReadTextWithDigest(analysesPath);
                    morphology = analysesSnapshot.Text.TrimStart('\uFEFF');
                }
            }
            if (ArtifactDirectory is not null)
                batchFileDigests = new BatchInvocationEvidence.BatchFileDigests(
                    tsvSnapshot?.Sha256, analysesSnapshot?.Sha256);
            return new PanGlossOutcome.Completed(tsv, standardError, elapsed)
            {
                MorphologyOutput = morphology,
            };
        }
    }

    /// <summary>
    /// <c>pangloss parse &lt;grammar&gt; &lt;word&gt; --trace --json --trace-details</c>: one word,
    /// traced and unmerged, written as one JSON document holding the tree, the search state and the effort by
    /// kind of grammar object. The only subcommand that can trace at all — <c>batch</c> carries no
    /// <c>--trace</c> flag, and tracing runs unmerged deliberately, so this must stay a single-word request
    /// rather than growing a word list. Needs PanGloss 0.3.3 or later.
    /// </summary>
    /// <remarks>PanGloss 0.36 exits 0 for a parse that stopped at its work cap, timed out or had an invalid shape,
    /// and reports the stop in the document; any nonzero exit is a refusal.
    /// </remarks>
    public sealed record Trace(string GrammarPath, string Word) : PanGlossRequest
    {
        /// <summary>The parser's parser work limit for this word; <see langword="null"/> passes none and keeps PanGloss's own
        /// runaway guard.</summary>
        public ParserWorkLimit? ParserWorkLimit { get; init; }

        public override string Subcommand => "parse";

        internal override string? ParsedGrammar => GrammarPath;

        internal override void Validate()
        {
            if (string.IsNullOrWhiteSpace(GrammarPath)) throw new ArgumentException("Required.", nameof(GrammarPath));
            if (string.IsNullOrEmpty(Word)) throw new ArgumentException("Required.", nameof(Word));
            if (!File.Exists(GrammarPath))
                throw new FileNotFoundException("The grammar the parser must read does not exist.", GrammarPath);
        }

        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            // PanGloss's built-in 50,000,000-step runaway guard is kept for Try a Word by owner choice.
            startInfo.ArgumentList.Add("parse");
            startInfo.ArgumentList.Add(GrammarPath);
            startInfo.ArgumentList.Add(Word);
            startInfo.ArgumentList.Add("--trace");
            startInfo.ArgumentList.Add("--json");
            startInfo.ArgumentList.Add("--trace-details");
            startInfo.ArgumentList.Add("--morph-occurrences");
            if (ParserWorkLimit is null) return;
            startInfo.ArgumentList.Add("--work-cap");
            startInfo.ArgumentList.Add(ParserWorkLimit.ToWorkCapArgument());
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            return new PanGlossOutcome.Completed(standardOutput, standardError, elapsed);
        }
    }

    /// <summary>
    /// <c>pangloss parse &lt;grammar&gt; &lt;word&gt; --trace-rejections &lt;file&gt; --trace-max-paths &lt;n&gt;</c>: one
    /// word parsed by the same engine that answers an ordinary parse, with PanGloss's bounded rejection witnesses written
    /// as <c>pangloss.diagnostic</c> JSON lines. Motif never runs a second tracing parser; this is the only source of
    /// first-rejection evidence. Needs the pinned PanGloss, which advertises <c>interfaces.diagnostic</c>.
    /// </summary>
    /// <param name="GrammarPath">The grammar, or saved project, PanGloss parses against.</param>
    /// <param name="Word">The single spelling to parse, exactly as written.</param>
    /// <param name="MaxPaths">How many terminal path witnesses PanGloss may keep, 1 through 64.</param>
    public sealed record RejectionTrace(string GrammarPath, string Word, int MaxPaths) : PanGlossRequest
    {
        /// <summary>The largest capture PanGloss may write; it is also the most Motif will read back.</summary>
        public const int MaxCaptureBytes = 16 * 1024 * 1024;

        /// <summary>The scratch file name PanGloss writes the JSON lines to.</summary>
        public const string ArtifactName = "rejections.jsonl";

        /// <summary>The rejection reasons the parser's description lists; set by the invoker, never by a caller.</summary>
        internal IReadOnlyList<string>? DescribedRejectReasons { get; init; }

        /// <summary>The per-word work limit to pass; null leaves the parser's own default.</summary>
        public ParserWorkLimit? WorkLimit { get; init; }

        /// <summary>The wall-clock limit in milliseconds for the word; null leaves the parser's own default.</summary>
        public int? WordTimeoutMs { get; init; }

        public override string Subcommand => "parse";

        internal override string? ParsedGrammar => GrammarPath;

        internal override void Validate()
        {
            if (string.IsNullOrWhiteSpace(GrammarPath)) throw new ArgumentException("Required.", nameof(GrammarPath));
            if (string.IsNullOrEmpty(Word)) throw new ArgumentException("Required.", nameof(Word));
            if (MaxPaths is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(MaxPaths), "Must be 1 through 64.");
            if (WordTimeoutMs is <= 0) throw new ArgumentOutOfRangeException(nameof(WordTimeoutMs), "Must be positive.");
            if (!File.Exists(GrammarPath))
                throw new FileNotFoundException("The grammar the parser must read does not exist.", GrammarPath);
        }

        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            startInfo.ArgumentList.Add("parse");
            startInfo.ArgumentList.Add(GrammarPath);
            startInfo.ArgumentList.Add(Word);
            startInfo.ArgumentList.Add("--trace-rejections");
            startInfo.ArgumentList.Add(Path.Combine(scratch, ArtifactName));
            startInfo.ArgumentList.Add("--trace-max-paths");
            startInfo.ArgumentList.Add(MaxPaths.ToString(CultureInfo.InvariantCulture));
            if (WorkLimit is not null)
            {
                startInfo.ArgumentList.Add("--work-cap");
                startInfo.ArgumentList.Add(WorkLimit.ToWorkCapArgument());
            }
            if (WordTimeoutMs is not { } timeout) return;
            startInfo.ArgumentList.Add("--word-timeout-ms");
            startInfo.ArgumentList.Add(timeout.ToString(CultureInfo.InvariantCulture));
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            var path = Path.Combine(scratch, ArtifactName);
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    return new PanGlossOutcome.Incomplete("PanGloss wrote no rejection trace.", standardError);
                if (info.Length > MaxCaptureBytes + 4096 + 3072)
                    return new PanGlossOutcome.Incomplete(
                        $"The rejection trace is {info.Length} bytes, over Motif's {MaxCaptureBytes}-byte capture limit.",
                        standardError);
                return new PanGlossOutcome.Completed(File.ReadAllText(path), standardError, elapsed)
                    { DescribedRejectReasons = DescribedRejectReasons };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new PanGlossOutcome.Incomplete("The rejection trace could not be read: " + exception.Message,
                    standardError);
            }
        }
    }

    /// <summary>
    /// <c>pangloss why-not &lt;grammar&gt; &lt;word&gt; --expect-json &lt;file&gt; --json</c>: whether the word parses along
    /// each expected morph sequence and, where it does not, the first failing constraint as a
    /// <c>pangloss.whynot</c> report on standard output. A choice named by guid alone is written as a
    /// <c>guid</c>-only JSON choice, so id and guid candidates share one call. Needs a PanGloss whose <c>--describe</c> declares
    /// <c>interfaces.whyNot</c>.
    /// </summary>
    /// <param name="GrammarPath">The grammar, or saved project, PanGloss answers against.</param>
    /// <param name="Word">The single spelling the candidates were expected to parse.</param>
    /// <param name="Candidates">The expected morph sequences, one to <see cref="MaxCandidates"/>.</param>
    public sealed record WhyNot(string GrammarPath, string Word, IReadOnlyList<WhyNotCandidate> Candidates) : PanGlossRequest
    {
        /// <summary>The most candidates one call may judge.</summary>
        public const int MaxCandidates = 16;

        /// <summary>The largest report Motif reads back from standard output.</summary>
        public const int MaxReportBytes = 1024 * 1024;

        /// <summary>The time PanGloss may spend on each concrete morph sequence before it answers unknown.</summary>
        public const int SequenceTimeoutMs = 30_000;

        /// <summary>The per-word work limit the why-not runs under.</summary>
        public static ParserWorkLimit WorkLimit => ParserWorkLimit.Default;

        /// <summary>The scratch file name the candidates are written to.</summary>
        public const string ExpectArtifactName = "expect.json";

        /// <summary>The failure kinds the parser's description says it answers; set by the invoker, never by a caller.</summary>
        internal IReadOnlyList<string> AnswerableKinds { get; init; } = [];

        public override string Subcommand => "why-not";

        internal override void Validate()
        {
            if (string.IsNullOrWhiteSpace(GrammarPath)) throw new ArgumentException("Required.", nameof(GrammarPath));
            if (string.IsNullOrEmpty(Word) || Word.StartsWith('-')) throw new ArgumentException("Required.", nameof(Word));
            if (Candidates.Count is < 1 or > MaxCandidates)
                throw new ArgumentOutOfRangeException(nameof(Candidates), $"Must be 1 through {MaxCandidates}.");
            if (WhyNotInput.Problem(Candidates) is { } problem) throw new ArgumentException(problem, nameof(Candidates));
            if (!File.Exists(GrammarPath))
                throw new FileNotFoundException("The grammar the parser must read does not exist.", GrammarPath);
        }

        internal override async Task PrepareAsync(string scratch, CancellationToken cancellationToken)
        {
            await File.WriteAllTextAsync(Path.Combine(scratch, ExpectArtifactName), WhyNotInput.ToJson(Candidates),
                cancellationToken).ConfigureAwait(false);
        }

        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            startInfo.ArgumentList.Add(Subcommand);
            startInfo.ArgumentList.Add(GrammarPath);
            startInfo.ArgumentList.Add(Word);
            startInfo.ArgumentList.Add("--expect-json");
            startInfo.ArgumentList.Add(Path.Combine(scratch, ExpectArtifactName));
            startInfo.ArgumentList.Add("--json");
            startInfo.ArgumentList.Add("--work-cap");
            startInfo.ArgumentList.Add(WorkLimit.ToWorkCapArgument());
            startInfo.ArgumentList.Add("--word-timeout-ms");
            startInfo.ArgumentList.Add(SequenceTimeoutMs.ToString(CultureInfo.InvariantCulture));
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            if (string.IsNullOrWhiteSpace(standardOutput))
                return new PanGlossOutcome.Incomplete("PanGloss wrote no why-not report.", standardError);
            if (System.Text.Encoding.UTF8.GetByteCount(standardOutput) > MaxReportBytes)
                return new PanGlossOutcome.Incomplete(
                    $"The why-not report is over Motif's {MaxReportBytes}-byte limit.", standardError);
            return new PanGlossOutcome.Completed(standardOutput, standardError, elapsed) { WhyNotKinds = AnswerableKinds };
        }
    }

    /// <summary>
    /// <c>pangloss grammar-health &lt;grammar&gt; --fw-project &lt;project&gt; --stored-analyses &lt;mode&gt;</c>: a JSON
    /// grammar-health report on standard output. Omitting its optional output path keeps the report available
    /// when PanGloss exits nonzero to signal error-level diagnostics.
    /// </summary>
    /// <remarks>PanGloss can exit nonzero after writing an error report; that report remains usable. A nonzero exit
    /// without a report is refused.</remarks>
    /// <param name="GrammarPath">The grammar, or saved project, PanGloss checks.</param>
    /// <param name="FieldWorksProjectName">The FieldWorks project name PanGloss puts in its deep links.</param>
    /// <param name="StoredAnalyses">How much of the stored-analysis comparison PanGloss runs.</param>
    public sealed record GrammarHealth(string GrammarPath, string FieldWorksProjectName,
        StoredAnalysisComparison StoredAnalyses = StoredAnalysisComparison.Budget) : PanGlossRequest
    {
        /// <summary>The current run's snapshot output, or null when only a report is needed.</summary>
        public string? SnapshotPath { get; init; }

        /// <summary>The frozen facts context; requires a snapshot output and retains the facts under a lease.</summary>
        public string? FactsContextJson { get; init; }

        /// <summary>Whether facts omit the sections no Parsimony measure reads.</summary>
        public bool FactsLight { get; init; }

        /// <summary>
        /// Whether the report includes the shadowed-alternates section (<c>--shadowed</c>). The invoker drops it, rather
        /// than refusing, when the installed PanGloss does not declare the flag.
        /// </summary>
        public bool Shadowed { get; init; }

        public override string Subcommand => "grammar-health";
        internal override bool AcceptsNonzeroExit(string standardOutput) => PanGlossError.TryRead(standardOutput) is null;

        internal override void Validate()
        {
            if (string.IsNullOrWhiteSpace(GrammarPath)) throw new ArgumentException("Required.", nameof(GrammarPath));
            if (string.IsNullOrWhiteSpace(FieldWorksProjectName))
                throw new ArgumentException("Required.", nameof(FieldWorksProjectName));
            if (!Enum.IsDefined(StoredAnalyses)) throw new ArgumentException("Unknown mode.", nameof(StoredAnalyses));
            if (FactsLight && FactsContextJson is null)
                throw new ArgumentException("Light facts require a facts context.", nameof(FactsLight));
            if (SnapshotPath is not null && string.IsNullOrWhiteSpace(SnapshotPath))
                throw new ArgumentException("Required.", nameof(SnapshotPath));
            if ((SnapshotPath is not null || FactsContextJson is not null) &&
                Path.GetExtension(GrammarPath).ToLowerInvariant() is not (".fwdata" or ".fwbackup"))
                throw new ArgumentException("Snapshot and facts output require a FieldWorks project input.",
                    nameof(GrammarPath));
            if (!File.Exists(GrammarPath))
                throw new FileNotFoundException("The grammar the parser must read does not exist.", GrammarPath);
        }

        internal override Task PrepareAsync(string scratch, CancellationToken cancellationToken) =>
            FactsContextJson is null ? Task.CompletedTask :
                File.WriteAllTextAsync(Path.Combine(scratch, "facts-context.json"), FactsContextJson, cancellationToken);

        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            startInfo.ArgumentList.Add("grammar-health");
            startInfo.ArgumentList.Add(GrammarPath);
            startInfo.ArgumentList.Add("--fw-project");
            startInfo.ArgumentList.Add(FieldWorksProjectName);
            startInfo.ArgumentList.Add("--stored-analyses");
            startInfo.ArgumentList.Add(StoredAnalyses switch
            {
                StoredAnalysisComparison.Budget => "bounded",
                StoredAnalysisComparison.All => "all",
                _ => "off",
            });
            if (Shadowed) startInfo.ArgumentList.Add("--shadowed");
            if (SnapshotPath is not null)
            {
                startInfo.ArgumentList.Add("--snapshot-out");
                startInfo.ArgumentList.Add(MachineScope.FullPath(SnapshotPath));
            }
            if (FactsContextJson is not null)
            {
                startInfo.ArgumentList.Add("--facts-out");
                startInfo.ArgumentList.Add(Path.Combine(scratch, "grammar-facts.sqlite"));
                startInfo.ArgumentList.Add("--facts-context");
                startInfo.ArgumentList.Add(Path.Combine(scratch, "facts-context.json"));
                if (FactsLight) startInfo.ArgumentList.Add("--facts-light");
            }
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            if (string.IsNullOrWhiteSpace(standardOutput))
                return new PanGlossOutcome.Incomplete(
                    "pangloss grammar-health exited 0 but wrote no findings to standard output.", standardError);
            if (SnapshotPath is not null && !File.Exists(SnapshotPath))
                return new PanGlossOutcome.Incomplete("pangloss grammar-health wrote no requested snapshot.", standardError);
            var completed = new PanGlossOutcome.Completed(standardOutput, standardError, elapsed);
            if (FactsContextJson is null) return completed;
            try
            {
                var artifact = GrammarFactsReader.ReadProduced(Path.Combine(scratch, "grammar-facts.sqlite"), SnapshotPath);
                return completed with
                {
                    FactsArtifact = artifact,
                    Facts = new PanGlossFactsArtifact(artifact.Path, artifact.SchemaVersion,
                        artifact.SourceSha256, artifact.ModelFingerprint, artifact.OutputBytes, artifact.OutputSha256),
                };
            }
            catch (InvalidDataException exception)
            {
                return new PanGlossOutcome.Incomplete(
                    $"pangloss grammar-health wrote invalid facts: {exception.Message}", standardError);
            }
        }
    }

    /// <summary>
    /// <c>pangloss generate &lt;grammar&gt; --requests &lt;rows.jsonl&gt; --out &lt;rows&gt;</c>: one exact-synthesis row per
    /// input line, every row written to <paramref name="OutPath"/> and only a bounded summary on standard output. The
    /// project loads once for the whole batch.
    /// </summary>
    /// <param name="GrammarPath">The saved project or snapshot PanGloss generates from.</param>
    /// <param name="Lines">The request lines in input order; PanGloss numbers its rows by position, and a blank line keeps its number.</param>
    /// <param name="OutPath">Where PanGloss writes the rows; replaced if present.</param>
    public sealed record GenerateRequests(string GrammarPath, IReadOnlyList<string> Lines, string OutPath) : PanGlossRequest
    {
        private const string RequestsFileName = "requests.jsonl";

        public override string Subcommand => "generate";

        internal override void Validate()
        {
            if (string.IsNullOrWhiteSpace(GrammarPath)) throw new ArgumentException("Required.", nameof(GrammarPath));
            if (string.IsNullOrWhiteSpace(OutPath)) throw new ArgumentException("Required.", nameof(OutPath));
            ArgumentNullException.ThrowIfNull(Lines);
            if (!File.Exists(GrammarPath))
                throw new FileNotFoundException("The project file the parser must read does not exist.", GrammarPath);
        }

        internal override Task PrepareAsync(string scratch, CancellationToken cancellationToken) =>
            File.WriteAllLinesAsync(Path.Combine(scratch, RequestsFileName), Lines, cancellationToken);

        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            startInfo.ArgumentList.Add("generate");
            startInfo.ArgumentList.Add(GrammarPath);
            startInfo.ArgumentList.Add("--requests");
            startInfo.ArgumentList.Add(Path.Combine(scratch, RequestsFileName));
            startInfo.ArgumentList.Add("--out");
            startInfo.ArgumentList.Add(OutPath);
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            return File.Exists(OutPath)
                ? new PanGlossOutcome.Completed(standardOutput, standardError, elapsed)
                : new PanGlossOutcome.Incomplete($"pangloss generate exited 0 but wrote no rows to '{OutPath}'.", standardError);
        }
    }

    /// <summary>
    /// <c>pangloss screen</c>: the FST's answer for every word, and with <paramref name="QueriesPath"/> for every marked query, written where
    /// the caller says. Without queries it is the plain screen: one yes, no or undecided row per word, where a no is sound.
    /// <paramref name="DeadlineMs"/>, when set, is PanGloss's own wall-clock budget for the build and the run (<c>--deadline-ms</c>): at it
    /// the screen stops cleanly, keeps the rows it has and says so in the summary's <c>stopReason</c> and <c>wordforms.done</c>.
    /// <paramref name="CacheDir"/>, when non-empty, enables PanGloss's bounded disk cache for compiled cascade layers (<c>--cache-dir</c>).
    /// </summary>
    public sealed record Screen(string GrammarPath, string WordsPath, string? QueriesPath, string RowsPath, string SummaryPath,
        long? DeadlineMs = null, string? CacheDir = null) : PanGlossRequest
    {
        public override string Subcommand => "screen";

        /// <summary>The scratch folder the caller is keeping for hand-off (it holds the inputs and rows); recorded with the run, never read.</summary>
        [JsonIgnore]
        public string? KeptScratch { get; init; }

        internal override void Validate()
        {
            foreach (var (name, value) in new[] { (nameof(WordsPath), WordsPath), (nameof(RowsPath), RowsPath),
                (nameof(SummaryPath), SummaryPath), (nameof(GrammarPath), GrammarPath) })
                if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Required.", name);
            if (QueriesPath is not null && string.IsNullOrWhiteSpace(QueriesPath)) throw new ArgumentException("Required.", nameof(QueriesPath));
            if (DeadlineMs is <= 0) throw new ArgumentOutOfRangeException(nameof(DeadlineMs), "A deadline must be positive.");
            if (!File.Exists(GrammarPath))
                throw new FileNotFoundException("The project file the parser must read does not exist.", GrammarPath);
        }

        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            startInfo.ArgumentList.Add("screen");
            startInfo.ArgumentList.Add(GrammarPath);
            startInfo.ArgumentList.Add(WordsPath);
            if (QueriesPath is not null)
            {
                startInfo.ArgumentList.Add("--query");
                startInfo.ArgumentList.Add(QueriesPath);
            }
            startInfo.ArgumentList.Add("--out");
            startInfo.ArgumentList.Add(RowsPath);
            startInfo.ArgumentList.Add("--summary-out");
            startInfo.ArgumentList.Add(SummaryPath);
            if (DeadlineMs is { } deadline)
            {
                startInfo.ArgumentList.Add("--deadline-ms");
                startInfo.ArgumentList.Add(deadline.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrWhiteSpace(CacheDir))
            {
                startInfo.ArgumentList.Add("--cache-dir");
                startInfo.ArgumentList.Add(CacheDir);
            }
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            return File.Exists(SummaryPath) && File.Exists(RowsPath)
                ? new PanGlossOutcome.Completed(standardOutput, standardError, elapsed)
                : new PanGlossOutcome.Incomplete($"pangloss screen exited 0 but wrote no rows or summary under '{Path.GetDirectoryName(SummaryPath)}'.", standardError);
        }
    }

    /// <summary><c>pangloss import</c>: the grammar snapshot of a saved <c>.fwdata</c>, written where the caller says.</summary>
    public sealed record Import(string FwDataPath, string GrammarJsonPath) : PanGlossRequest
    {
        public override string Subcommand => "import";

        internal override void Validate()
        {
            if (string.IsNullOrWhiteSpace(FwDataPath)) throw new ArgumentException("Required.", nameof(FwDataPath));
            if (string.IsNullOrWhiteSpace(GrammarJsonPath)) throw new ArgumentException("Required.", nameof(GrammarJsonPath));
            if (!File.Exists(FwDataPath))
                throw new FileNotFoundException("The project file the parser must read does not exist.", FwDataPath);
        }

        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            startInfo.ArgumentList.Add("import");
            startInfo.ArgumentList.Add(FwDataPath);
            startInfo.ArgumentList.Add("--out");
            startInfo.ArgumentList.Add(GrammarJsonPath);
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            return File.Exists(GrammarJsonPath)
                ? new PanGlossOutcome.Completed(string.Empty, standardError, elapsed)
                : new PanGlossOutcome.Incomplete(
                    $"pangloss import exited 0 but wrote no grammar to '{GrammarJsonPath}'.", standardError);
        }
    }

    /// <summary>
    /// <c>pangloss import --digest</c>: the identity of the grammar in a project, backup or snapshot, printed without writing the snapshot.
    /// </summary>
    public sealed record ImportDigest(string GrammarPath) : PanGlossRequest
    {
        public override string Subcommand => "import";

        internal override void Validate()
        {
            if (string.IsNullOrWhiteSpace(GrammarPath)) throw new ArgumentException("Required.", nameof(GrammarPath));
            if (!File.Exists(GrammarPath))
                throw new FileNotFoundException("The grammar file the parser must read does not exist.", GrammarPath);
        }

        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            startInfo.ArgumentList.Add("import");
            startInfo.ArgumentList.Add(GrammarPath);
            startInfo.ArgumentList.Add("--digest");
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            return string.IsNullOrWhiteSpace(standardOutput)
                ? new PanGlossOutcome.Incomplete("pangloss import exited 0 but printed no grammar digest.", standardError)
                : new PanGlossOutcome.Completed(standardOutput, standardError, elapsed);
        }
    }

    /// <summary>Builds a retained grammar-facts database from one Snapshot and its frozen evidence context.</summary>
    /// <param name="SnapshotPath">The exact current pg-snapshot JSON input.</param>
    /// <param name="ContextJson">The versioned facts context passed to PanGloss.</param>
    /// <param name="ArtifactDirectory">An optional new directory to own the database and its invocation inputs.</param>
    /// <param name="Light">Whether to pass <c>--light</c>, which leaves out the tables and rows no Parsimony measure reads
    /// and marks the sections they narrow <c>partial</c> with reason <c>light</c>.</param>
    public sealed record Facts(string SnapshotPath, string ContextJson, string? ArtifactDirectory = null,
        bool Light = false)
        : PanGlossRequest
    {
        public override string Subcommand => "facts";

        internal override bool AcceptsNonzeroExit(string standardOutput) =>
            GrammarFactsReader.ReportsCompileRefusal(standardOutput);

        internal override void Validate()
        {
            if (string.IsNullOrWhiteSpace(SnapshotPath)) throw new ArgumentException("Required.", nameof(SnapshotPath));
            ArgumentNullException.ThrowIfNull(ContextJson);
            if (Path.GetExtension(SnapshotPath) != ".json")
                throw new ArgumentException("Facts input must be a pg-snapshot JSON file.", nameof(SnapshotPath));
            if (!File.Exists(SnapshotPath))
                throw new FileNotFoundException("The Snapshot the parser must read does not exist.", SnapshotPath);
            if (ArtifactDirectory is not null && string.IsNullOrWhiteSpace(ArtifactDirectory))
                throw new ArgumentException("A supplied artifact directory must not be empty.", nameof(ArtifactDirectory));
        }

        internal override Task PrepareAsync(string scratch, CancellationToken cancellationToken) =>
            File.WriteAllTextAsync(Path.Combine(scratch, "facts-context.json"), ContextJson, cancellationToken);

        internal override void AddArguments(ProcessStartInfo startInfo, string scratch)
        {
            startInfo.ArgumentList.Add("facts");
            startInfo.ArgumentList.Add(MachineScope.FullPath(SnapshotPath));
            startInfo.ArgumentList.Add("--out");
            startInfo.ArgumentList.Add(Path.Combine(scratch, "grammar-facts.sqlite"));
            startInfo.ArgumentList.Add("--context");
            startInfo.ArgumentList.Add(Path.Combine(scratch, "facts-context.json"));
            if (Light) startInfo.ArgumentList.Add("--light");
            startInfo.ArgumentList.Add("--json");
        }

        internal override PanGlossOutcome Finish(string scratch, string standardOutput, string standardError,
            TimeSpan elapsed, out BatchInvocationEvidence.BatchFileDigests? batchFileDigests)
        {
            batchFileDigests = null;
            var path = Path.Combine(scratch, "grammar-facts.sqlite");
            if (!File.Exists(path))
                return new PanGlossOutcome.Incomplete("pangloss facts exited 0 but wrote no facts database.", standardError);
            try
            {
                var artifact = GrammarFactsReader.Read(path, standardOutput, SnapshotPath);
                return new PanGlossOutcome.Completed(standardOutput, standardError, elapsed)
                {
                    FactsArtifact = artifact,
                    Facts = new PanGlossFactsArtifact(artifact.Path, artifact.SchemaVersion,
                        artifact.SourceSha256, artifact.ModelFingerprint, artifact.OutputBytes, artifact.OutputSha256),
                };
            }
            catch (InvalidDataException exception)
            {
                return new PanGlossOutcome.Incomplete(
                    $"pangloss facts wrote an invalid facts artifact: {exception.Message}", standardError);
            }
        }
    }
}
