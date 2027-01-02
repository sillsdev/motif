using SIL.Motif.Scripture;
using System.Collections.Concurrent;
using SIL.Motif.Host;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.LCModel;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Timing;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;
using SIL.Motif.Host.Output;

using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Worker.Jobs;

/// <summary>The Texts a default-Selection Trial measured and the Texts it kept out, frozen when it was queued.</summary>
/// <param name="TextIds">The Texts measured: those named less those excluded, or every Text but the excluded.</param>
/// <param name="ExcludedTextIds">The Texts the default Selection kept out; excluded Texts' words are on neither side.</param>
public sealed record FrozenDefaultSelection(
    [property: JsonPropertyName("textIds")] IReadOnlyList<Guid> TextIds,
    [property: JsonPropertyName("excludedTextIds")] IReadOnlyList<Guid> ExcludedTextIds);

/// <summary>
/// The closed wire shape a Trial job's <c>InputJson</c> carries. Written by the CLI when it enqueues a
/// Trial and read back by <see cref="TrialJobHandler"/> — the two never share the proposal JSON any other
/// way, since they run in different processes.
/// </summary>
/// <param name="Proposal">
/// The Proposal content to try, named; its content is read through <see cref="Load"/>. Null only in the input of an
/// older build, which cannot be run or read.
/// </param>
/// <param name="Scope">The declared Assessment scope to use, or <c>null</c> for the project's default.</param>
/// <param name="Limits">Optional per-word limits copied from the earlier Assessment being compared.</param>
/// <param name="WordList">
/// The named words stored beside the project's store instead of in <c>words</c>, when inline they would carry the
/// input past its structured JSON bound.
/// </param>
public sealed record TrialJobInput(
    [property: JsonPropertyName("proposal")] ProposalRevisionReference? Proposal,
    [property: JsonPropertyName("scope")] string? Scope,
    [property: JsonPropertyName("words")] IReadOnlyList<string>? Words = null,
    [property: JsonPropertyName("allWords")] bool AllWords = false,
    [property: JsonPropertyName("prerequisites")] IReadOnlyList<ProposalRevisionReference>? Prerequisites = null,
    [property: JsonPropertyName("limits")] TrialLimits? Limits = null,
    [property: JsonPropertyName("baselineAssessmentIds")] IReadOnlyList<string>? BaselineAssessmentIds = null,
    [property: JsonPropertyName("negativeWords")] IReadOnlyList<string>? NegativeWords = null,
    [property: JsonPropertyName("wordList")] JobWordList? WordList = null,
    [property: JsonPropertyName("reviewInputs")] ReviewInputReference? ReviewInputs = null,
    [property: JsonPropertyName("reviewBaselines")] IReadOnlyList<ReviewBaselinePartition>? ReviewBaselines = null,
    [property: JsonPropertyName("reviewBeforeStopCode")] string? ReviewBeforeStopCode = null,
    [property: JsonPropertyName("reviewBeforePartial")] string? ReviewBeforePartial = null,
    [property: JsonPropertyName("reviewRevision")] string? ReviewRevision = null,
    [property: JsonPropertyName("reviewCounterSemantics")] int? ReviewCounterSemantics = null)
{
    /// <summary>Why a Source could not be read when an all-words Trial was queued, so it does not count for Apply.</summary>
    [JsonPropertyName("unreadSource")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnreadSource { get; init; }

    /// <summary>
    /// The named words hold every wordform and every word of the Sources; false for chosen words, when a Source could
    /// not be read and for inputs saved without the field.
    /// </summary>
    [JsonPropertyName("wholeCorpus"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WholeCorpus { get; init; }

    /// <summary>
    /// The default Selection a Trial measured, as it stood when the Trial was queued; null when the Trial named its own
    /// words. Its <see cref="Words"/> are the words both sides measure, so a later change to the default moves neither.
    /// </summary>
    [JsonPropertyName("defaultSelection"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FrozenDefaultSelection? DefaultSelection { get; init; }

    /// <summary>True when the Trial was queued foreground-only: no other job is queued while it runs.</summary>
    [JsonPropertyName("noBackground")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoBackground { get; init; }

    /// <summary>The sample kind recorded when the Trial was queued; null for a Trial queued before it was recorded.</summary>
    [JsonPropertyName("sample"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sample { get; init; }

    /// <summary>The distinct words of a working-set Trial's list; null for any other Trial.</summary>
    [JsonPropertyName("sampleWords"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SampleWords { get; init; }

    /// <summary>The digest of a working-set Trial's word list; null for any other Trial.</summary>
    [JsonPropertyName("wordListDigest"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WordListDigest { get; init; }

    /// <summary>The expected losses frozen when this Trial was queued.</summary>
    [JsonPropertyName("expectedLosses")]
    public IReadOnlyList<string>? ExpectedLosses { get; init; }

    /// <summary>The gold words the author allows to gain a Reading, each as the word, a tab and the reason, frozen when this Trial was queued.</summary>
    [JsonPropertyName("expectedGoldDoubled"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ExpectedGoldDoubled { get; init; }

    [JsonPropertyName("expectedOpen"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ExpectedOpen { get; init; }

    /// <summary>Why a rise in parser work above the limit is meant.</summary>
    [JsonPropertyName("expectedWork"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedWork { get; init; }

    /// <summary>Why new second readings that split a listed word are accepted on this Trial.</summary>
    [JsonPropertyName("expectedSplitListed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedSplitListed { get; init; }

    /// <summary>The words the author expects to stop on a parser budget (work or memory limit), frozen when this Trial was queued.</summary>
    [JsonPropertyName("expectedLostReadings"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ExpectedLostReadings { get; init; }

    [JsonPropertyName("expectedCapped"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ExpectedCapped { get; init; }

    /// <summary>The words the author expects the Trial to gain, frozen when this Trial was queued.</summary>
    [JsonPropertyName("expectedGain"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ExpectedGain { get; init; }

    /// <summary>The frozen revision of the measured Proposal or Draft, for durable export.</summary>
    [JsonPropertyName("exportRevision"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExportRevision { get; init; }

    /// <summary>The phases the CLI timed before it queued this Trial, for the receipt.</summary>
    [JsonPropertyName("cliPhases"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialPhase>? CliPhases { get; init; }

    /// <summary>Before-side reused versus parsed word counts and any reuse-refused reason.</summary>
    [JsonPropertyName("reviewBeforeReuse"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SideReuseCounts? ReviewBeforeReuse { get; init; }

    /// <summary>The Affected Set this Trial froze before it measured, and the universe it parsed; null for a Trial that measured a caller's own list.</summary>
    [JsonPropertyName("affected"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialAffected? Affected { get; init; }

    /// <summary>The canary sample this Trial measured from outside its Affected Set; null when it drew none.</summary>
    [JsonPropertyName("canary"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialCanary? Canary { get; init; }

    /// <summary>The time limit the caller gave; null reads the Default Selection's when the Trial runs.</summary>
    [JsonPropertyName("budgetSeconds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BudgetSeconds { get; init; }

    /// <summary>The builds that queued this Trial, so a runner of another build stops early. Apply reads the runner's own record.</summary>
    [JsonPropertyName("build"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialBuild? Build { get; init; }

    /// <summary>The canary's words, stored beside the project's store; null when it drew none.</summary>
    [JsonPropertyName("canaryList"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JobWordList? CanaryList { get; init; }

    /// <summary>The audited Affected Set's words, stored beside the project's store; null when no audit set was bounded.</summary>
    [JsonPropertyName("auditSetList"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JobWordList? AuditSetList { get; init; }

    /// <summary>The exact input references for Baseline batches whose dispatch was observed.</summary>
    [JsonPropertyName("reviewBeforeDispatches"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialBeforeDispatch>? ReviewBeforeDispatches { get; init; }

    /// <exception cref="InvalidOperationException">The input is not a well-formed Trial job input.</exception>
    public static TrialJobInput Parse(string inputJson) =>
        JsonSerializer.Deserialize<TrialJobInput>(inputJson, MotifJson.CreateOptions())
        ?? throw new InvalidOperationException("A Trial job's input could not be read.");

    /// <summary>The Proposal tried, by its digests, without reading its content.</summary>
    /// <exception cref="ProposalContentUnavailableException">An older build queued the Trial.</exception>
    public ProposalRevisionReference RequireProposal() =>
        Proposal ?? throw ProposalContentUnavailableException.AnotherBuild();

    /// <summary>Reads the Proposal content and prerequisites the Trial was queued with.</summary>
    /// <exception cref="ProposalContentUnavailableException">Their content is missing or damaged.</exception>
    public JobProposalContent Load(MotifDatabase database) =>
        new(ProposalContentStore.Read(database, RequireProposal()),
            (Prerequisites ?? []).Select(item => ProposalContentStore.Read(database, item)).ToArray());
}

/// <summary>Identifies the words and parser for one observed Baseline batch dispatch.</summary>
public sealed record TrialBeforeDispatch(string? WritingSystemId, string? ExecutableSha256, JobWordList? WordList = null)
{
    /// <summary>The observed callback words, before the producer stores them with the job's input lists.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string>? Words { get; init; }
}

/// <summary>
/// Runs a Trial: one throwaway, writable copy of the published Baseline, opened once, that a Proposal is
/// applied to and read back as a Dry Run, then saved and handed to an Assessor for the candidate's
/// Assessments — all from that same copy.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this cannot reuse <see cref="DryRunJobHandler"/>'s in-place open.</b> A plain Dry Run opens the
/// published Baseline's <c>.fwdata</c> directly (<c>BaselineScratchFactory.OpenSingleUse</c>) and never
/// saves it, because saving an in-place candidate would overwrite the immutable published directory. A
/// Trial's candidate must be saved — an Assessor reads bytes on disk, not an open cache — so it is opened
/// through a private, disposable file copy instead (<c>ScratchCacheFactory.CreateFromFileCopy</c>), which
/// still costs exactly one Baseline load. Saving that copy in place and pointing the Assessor at its own
/// folder needs no second copy.
/// </para>
/// <para>
/// A published Dry Run remains available when Assessment fails. Parser termination and memory exhaustion
/// produce a failed Job with a failure category, pinned by `AKilledParserFailsTheTrialEvenWhenItWroteACompleteBatch`
/// and `ReviewKeepsAnEarlierPartitionWhenTheNextBatchRunsOutOfMemory`. Other Assessment failures after
/// publication use <see cref="JobStatus.CompletedWithAssessmentFailure"/>.
/// </para>
/// </remarks>
internal sealed class TrialJobHandler
{
    internal static readonly AsyncLocal<CancellationToken?> BudgetStopForTests = new();
    internal static readonly AsyncLocal<TimeSpan?> BudgetDurationForTests = new();
    /// <summary>The durable job kind this handler drives.</summary>
    internal const string TrialKind = "trial";

    private readonly BaselineRepository _baselines;
    private readonly ProjectLaneRegistry _lanes;
    private readonly IProjectConfigurationReader _configuration;
    private readonly IAssessorCatalog _assessors;
    private readonly IAssessmentRepository _assessments;
    private readonly string _workerRoot;
    // The parser this runner measures with, which its environment may not name.
    private readonly string _parserPath;
    private readonly Func<string, string, CancellationToken,
        Task<(IReadOnlyCollection<Guid> AppliedProposalIds, DryRunScratch? Scratch)>> _openScratch;
    private readonly Func<DryRunScratch?, PrerequisiteExecutionPlan, CancellationToken, Task<DryRunModel>> _runDryRun;
    private readonly Func<LcmCache?, CancellationToken, Task<string>> _prepareForAssessment;
    // The parser and settings a stored Baseline grammar check must share to be reused; null reuses none.
    private readonly Func<BaselineCheckIdentityResult>? _baselineCheckIdentity;
    private readonly Func<string, string, Action<bool>?, CancellationToken, Task<GrammarCheckResponse?>>? _grammarHealth;
    private readonly Func<string, string, string, Action<bool>?, CancellationToken, Task<GrammarCheckResponse?>>? _grammarHealthWithSnapshot;

    /// <param name="baselines">This project's published-Baseline store.</param>
    /// <param name="proposals">
    /// This project's Proposal store, used only to resolve prerequisites (<see cref="ProposalRepository.PlanPrerequisites"/>)
    /// — never to read the requested Proposal itself, which the job's own <c>InputJson</c> already carries.
    /// </param>
    /// <param name="lanes">Serializes Baseline-dependent work per project.</param>
    /// <param name="configuration">Reads the project's declared Assessment scopes and policy.</param>
    /// <param name="assessors">Resolves the scope's named Assessor.</param>
    /// <param name="assessments">Where produced Assessments are recorded.</param>
    /// <param name="openScratch">
    /// Opens the one private, writable copy of the published Baseline this Trial measures against — a
    /// single Baseline load — and reads which Proposals are already applied in it.
    /// </param>
    /// <param name="runDryRun">Runs the resolved plan against the scratch <paramref name="openScratch"/> opened.</param>
    /// <param name="prepareForAssessment">
    /// Saves the mutated scratch in place and returns the directory an Assessor can read it from. Never
    /// opens the Baseline again.
    /// </param>
    internal TrialJobHandler(BaselineRepository baselines, ProposalRepository proposals,
        ProjectLaneRegistry lanes, IProjectConfigurationReader configuration, IAssessorCatalog assessors,
        IAssessmentRepository assessments,
        Func<string, string, CancellationToken,
            Task<(IReadOnlyCollection<Guid> AppliedProposalIds, DryRunScratch? Scratch)>> openScratch,
        Func<DryRunScratch?, PrerequisiteExecutionPlan, CancellationToken, Task<DryRunModel>> runDryRun,
        Func<LcmCache?, CancellationToken, Task<string>> prepareForAssessment, string workerRoot, string parserPath,
        Func<string, string, Action<bool>?, CancellationToken, Task<GrammarCheckResponse?>>? grammarHealth = null,
        Func<string, string, string, Action<bool>?, CancellationToken, Task<GrammarCheckResponse?>>? grammarHealthWithSnapshot = null,
        Func<BaselineCheckIdentityResult>? baselineCheckIdentity = null)
    {
        _baselines = baselines ?? throw new ArgumentNullException(nameof(baselines));
        ArgumentNullException.ThrowIfNull(proposals);
        _lanes = lanes ?? throw new ArgumentNullException(nameof(lanes));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _assessors = assessors ?? throw new ArgumentNullException(nameof(assessors));
        _assessments = assessments ?? throw new ArgumentNullException(nameof(assessments));
        ArgumentException.ThrowIfNullOrWhiteSpace(workerRoot);
        _workerRoot = workerRoot;
        ArgumentException.ThrowIfNullOrWhiteSpace(parserPath);
        _parserPath = parserPath;
        _openScratch = openScratch ?? throw new ArgumentNullException(nameof(openScratch));
        _runDryRun = runDryRun ?? throw new ArgumentNullException(nameof(runDryRun));
        _prepareForAssessment = prepareForAssessment ?? throw new ArgumentNullException(nameof(prepareForAssessment));
        _grammarHealth = grammarHealth;
        _grammarHealthWithSnapshot = grammarHealthWithSnapshot;
        _baselineCheckIdentity = baselineCheckIdentity;
    }

    /// <summary>The parse admission the caller already holds, which the handler then releases.</summary>
    internal Func<SIL.Motif.Host.Store.ProjectParseLease?>? TakeHeldParseLease { get; set; }

    /// <summary>Compares the candidate's Parsimony with the Baseline's; null compares nothing.</summary>
    internal TrialParsimonyRun? Parsimony { get; set; }

    /// <summary>Runs candidate grammar health with both snapshot and light grammar facts in one invocation.</summary>
    internal Func<string, string, string, string, Action<bool>?, CancellationToken,
        Task<TrialGrammarCheckResult>>? GrammarHealthWithSnapshotAndFacts { get; set; }

    /// <summary>Called when a Trial stops early with an in-memory review ledger before the job is marked terminal.</summary>
    internal Action<TrialReviewLedger>? AfterInterrupted { get; set; }

    /// <summary>Called when post-commit review publication fails so follow-on hooks avoid repeating an OOM.</summary>
    internal Action<string, Exception>? AfterPublishFailed { get; set; }

    /// <summary>Runs one claimed Trial job through to a terminal outcome, or parks it waiting for a Baseline.</summary>
    internal async Task<JobOutcome?> RunAsync(ClaimedJob claim, ProjectLocator project, CancellationToken cancellationToken)
    {
        var input = TrialJobInput.Parse(claim.Job.InputJson);
        // Read before the Trial runs, so a parser replaced while it runs is not recorded as its maker.
        var runner = TrialBuildIdentity.Running(_parserPath);
        // A runner left over from another build stops here rather than spend a whole Trial.
        if (input.Build is { } queued && !queued.IsSameMotifAs(runner))
            return new JobOutcome(JobStatus.Failed, JobFailureCategory.Unknown, JsonSerializer.Serialize(new
            {
                detail = $"This runner is {runner.Describe()}, and the Trial was queued by " +
                    $"{queued.Describe()}. Stop it with `motif worker stop`, then run the Trial again.",
            }));
        ReviewEvidenceState? review = null;
        if (input.ReviewInputs is { } reference)
        {
            var artifact = ReviewInputArtifacts.Read(claim.Database, reference);
            var frozen = artifact.Inputs;
            var ledger = new TrialReviewLedger(claim.JobId, reference, [], [], []);
            if (input.ReviewBeforePartial is { } partial)
            {
                var observations = TrialReviewEvidence.ReadBefore(claim.Database, partial);
                ledger = ledger with { Before = observations };
            }
            foreach (var partition in input.ReviewBaselines ?? [])
            {
                var records = LoadDistinctWordSetRecords(partition.AssessmentIds);
                var words = DistinctWords(records);
                var observed = TrialReviewEvidence.Observe(frozen,
                    ReviewInputPartitions.ResolveCaseKeys(frozen, partition.WritingSystemId, partition.CaseKeys), words);
                ledger = ledger with
                {
                    Before = ledger.Before.Count == 0
                        ? observed
                        : ledger.Before.Concat(observed).GroupBy(item => item.CaseKey, StringComparer.Ordinal)
                            .Select(group => group.Last()).ToArray(),
                };
            }
            if (input.ReviewBeforeStopCode is { } beforeStop)
                ledger = TrialReviewEvidence.Interrupt(ledger, frozen, "before", beforeStop);
            review = new ReviewEvidenceState(frozen, ledger);
        }
        var seconds = input.BudgetSeconds ?? new NamedSelectionRepository(claim.Database).GetDefault()?.Limits.AssessBudgetSeconds
            ?? SIL.Motif.Contract.Requests.SelectionParsingLimits.DefaultAssessBudgetSeconds;
        var limit = BudgetDurationForTests.Value ?? TimeSpan.FromSeconds(seconds);
        using var budget = new PausableBudget(limit, claim.ClaimElapsed);
        using var slotWaitBudget = PanGlossSlotWait.ObserveAdmissionWaits(budget.ObserveAdmissionWait);
        using var forcedBudget = BudgetStopForTests.Value?.Register(budget.Cancel);
        using var slotLabel = PanGlossSlotWait.BeginRenewingDeadline("trial after-assess", project.FullFwDataPath);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        var progress = new BudgetProgress(TimingLanes.Current.Clock, () => budget.WaitElapsed)
        {
            Total = review?.Inputs.Cases.Count ?? 0,
            PaceWarning = new ParseBudgetPaceWarning(limit, TimingLanes.Current.Clock, claim.ClaimElapsed,
                retryCommand: "motif trial --max-seconds", excludedWait: () => budget.WaitElapsed),
        };
        string CancellationCode() => cancellationToken.IsCancellationRequested ? "cancelled" : RefusalCodes.AssessmentStoppedByBudget;
        try
        {
            return await RunBudgetedAsync(claim, project, runner, budget, progress, review, CancellationCode, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (review is not null)
            {
                review.Interrupt(CancellationCode());
                review.FreezeReadings();
                AfterInterrupted?.Invoke(review.Ledger);
            }
            if (!budget.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                return new JobOutcome(JobStatus.Cancelled, JobFailureCategory.Cancellation);
            var completed = Volatile.Read(ref progress.Done);
            var unfinished = Math.Max(0, Volatile.Read(ref progress.Total) - completed);
            var parsing = progress.ParsingTime;
            var message = TimeLimitStop.Message(limit, completed, Volatile.Read(ref progress.Total), parsing,
                Volatile.Read(ref progress.PastFirstPass), input.Limits?.SecondPass is not null);
            var baseline = _baselines.GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            return new JobOutcome(JobStatus.StoppedByBudget, ResultJson: JsonSerializer.Serialize(new
            {
                code = RefusalCodes.AssessmentStoppedByBudget, message, wordsDone = completed, wordsNotDone = parsing is null ? (int?)null : unfinished,
                baselineToken = baseline?.Token,
            }, MotifJson.CreateOptions()));
        }
    }

    private sealed class BudgetProgress(TimeProvider clock, Func<TimeSpan>? slotWait = null)
    {
        public int Done;
        public int Total;
        public bool PastFirstPass;
        public ParseBudgetPaceWarning? PaceWarning { get; init; }
        private long? _parseStarted;
        private TimeSpan _parseStartedWait;

        public void ParserStarted()
        {
            if (_parseStarted is not null) return;
            _parseStarted = clock.GetTimestamp();
            _parseStartedWait = slotWait?.Invoke() ?? TimeSpan.Zero;
        }

        public TimeSpan? ParsingTime
        {
            get
            {
                if (_parseStarted is not { } started) return null;
                var waited = (slotWait?.Invoke() ?? TimeSpan.Zero) - _parseStartedWait;
                var active = clock.GetElapsedTime(started) - (waited > TimeSpan.Zero ? waited : TimeSpan.Zero);
                return active > TimeSpan.Zero ? active : TimeSpan.Zero;
            }
        }
    }

    private sealed class ReviewEvidenceState(Contract.Review.FrozenReviewInputs inputs, TrialReviewLedger ledger)
    {
        public Contract.Review.FrozenReviewInputs Inputs { get; } = inputs;
        public TrialReviewLedger Ledger { get; private set; } = ledger;
        public string? BaselinePath { get; set; }
        public string? CandidatePath { get; private set; }
        public IReadOnlyDictionary<(string? WritingSystemId, string Word), ParseWordEvidence>? FrozenAfterByWord { get; private set; }
        private bool _interrupted;

        public void FreezeReadings()
        {
            var after = Ledger.After;
            Ledger = TrialReviewEvidence.FreezeLedgerReadings(Ledger, Inputs, BaselinePath, CandidatePath);
            if (!ReferenceEquals(Ledger.After, after))
            {
                var wsByCase = Inputs.Cases.ToDictionary(c => c.CaseKey, c => c.WritingSystemId, StringComparer.Ordinal);
                var updated = new Dictionary<(string? WritingSystemId, string Word), ParseWordEvidence>();
                foreach (var obs in Ledger.After)
                    if (obs.Morphology is not null)
                        updated[(wsByCase.GetValueOrDefault(obs.CaseKey), obs.Word)] = obs.Morphology;
                FrozenAfterByWord = updated;
            }
        }

        public void Add(IReadOnlyCollection<string> keys, IEnumerable<AssessedWord> words)
        {
            var observed = TrialReviewEvidence.Observe(Inputs, keys, words);
            Ledger = Ledger with
            {
                After = Ledger.After.Count == 0
                    ? observed
                    : Ledger.After.Concat(observed).GroupBy(item => item.CaseKey, StringComparer.Ordinal)
                        .Select(group => group.Last()).ToArray(),
            };
        }
        public void SetWarnings(GrammarCheckResponse before, GrammarCheckResponse after) =>
            Ledger = Ledger with { BeforeWarnings = before.Findings.ToArray(), AfterWarnings = after.Findings.ToArray(),
                ShadowedAlternates = after.ShadowedAlternates };
        public void SetGdrSync(GdrCheckResponse? check, IReadOnlyList<GdrClaimScope>? claimScopes = null)
        {
            if (check is null) return;
            Ledger = Ledger with { GdrSync = check, GdrClaimScopes = claimScopes };
        }
        public void BindCandidate(string path)
        {
            CandidatePath = path;
            if (!File.Exists(path)) return;
            using var stream = SIL.Motif.Host.LinkedFiles.OpenRead(path);
            Ledger = Ledger with { CandidateFileDigest = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream)) };
        }
        public void BindEntryMerges(IEnumerable<SIL.Motif.Model.Effects.ExpectedEffect> effects)
        {
            var merges = TrialReviewEvidence.EntryMergesIn(effects);
            if (merges.Length > 0)
                Ledger = Ledger with { EntryMerges = merges };
        }
        public void Interrupt(string code, string? detail = null)
        {
            if (_interrupted) return;
            _interrupted = true;
            Ledger = TrialReviewEvidence.Interrupt(Ledger, Inputs, "after", code);
        }
    }

    private async Task<JobOutcome?> RunBudgetedAsync(ClaimedJob claim, ProjectLocator project, TrialBuild runner,
        PausableBudget budget, BudgetProgress progress, ReviewEvidenceState? review, Func<string> cancellationCode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(claim);
        if (claim.Job.Status != JobStatus.Running)
            throw new InvalidOperationException("A Trial must already be claimed by a runner.");
        var phases = new TrialPhaseLog();
        phases.AddRange(TrialJobInput.Parse(claim.Job.InputJson).CliPhases);
        phases.Add(TrialPhaseNames.QueueWait, (DateTimeOffset.UtcNow - DateTimeOffset.Parse(claim.Job.CreatedUtc,
            System.Globalization.CultureInfo.InvariantCulture)).TotalSeconds);
        var setupStarted = Stopwatch.GetTimestamp();
        var heldLease = TakeHeldParseLease?.Invoke();
        if (heldLease is null)
        {
            var leaseWait = Contention.AwaitParseLease(
                claim.Database,
                Contention.Budgets.ProjectParseHandover(),
                CancellationToken.None);
            if (leaseWait is ContentionWait<SIL.Motif.Host.Store.ProjectParseLease>.Refused refused)
                return new JobOutcome(JobStatus.Failed, JobFailureCategory.Unknown,
                    JsonSerializer.Serialize(new { detail = refused.Refusal.Message }));
            heldLease = ((ContentionWait<SIL.Motif.Host.Store.ProjectParseLease>.Held)leaseWait).Lease;
        }
        using var parseLease = heldLease;
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        if (!StringComparer.Ordinal.Equals(claim.Job.Kind, TrialKind) ||
            !StringComparer.Ordinal.Equals(claim.Job.ProjectKey, workspaceKey))
            throw new InvalidOperationException("The job does not address this project's Trial.");

        var baseline = _baselines.GetCurrentPublished(workspaceKey);
        if (baseline is null)
        {
            claim.Transition(JobStatus.WaitingForBaseline);
            return null;
        }

        var input = TrialJobInput.Parse(claim.Job.InputJson);
        var reviewArtifact = input.ReviewInputs is { } reviewInputs
            ? ReviewInputArtifacts.Read(claim.Database, reviewInputs) : null;
        if (reviewArtifact is not null && reviewArtifact.Baseline != baseline.Token)
            throw new InvalidOperationException("The Trial's captured review Baseline is no longer current.");
        if (review is not null) review.BaselinePath = baseline.FwDataPath;
        progress.Total = review?.Inputs.Cases.Count ?? input.Words?.Count ?? 0;
        JobProposalContent content;
        try
        {
            content = input.Load(claim.Database);
        }
        catch (ProposalContentUnavailableException exception)
        {
            return new JobOutcome(JobStatus.Failed, JobFailureCategory.Semantic,
                JsonSerializer.Serialize(new { code = exception.Code, detail = exception.Message }));
        }
        var proposal = content.Proposal.Validate();
        var scopeConfiguration = reviewArtifact?.Scope ?? ResolveScope(_configuration.Read(project), input.Scope);
        var assessor = _assessors.Resolve(scopeConfiguration.Assessor);
        var lane = _lanes.GetOrCreate(workspaceKey);

        // Reported while queued behind the lane; the lane's own dispatch resumes this directly into Running.
        claim.Transition(JobStatus.WaitingForBaseline);

        var scratchRoot = TrialScratchPath.ForJob(claim.Job.JobId);
        using var scratchLease = TrialScratchRetention.Lock(scratchRoot);
        while (!scratchLease.TryAcquire())
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        AllocateScratchRoot(claim.Job.JobId, workspaceKey);
        CandidateRun? created = null;
        CandidateRun candidate;
        try
        {
            var words = input.WordList is { } list ? JobWordLists.Read(claim.Database, list) : input.Words;
            candidate = created = await RunCandidateAsync(claim, lane, proposal, content.Prerequisites,
                scopeConfiguration, words, input.AllWords, input.Limits, baseline.Token, baseline.FwDataPath,
                input.BaselineAssessmentIds, scratchRoot,
                reviewArtifact is null ? null : ReviewInputPartitions.Create(reviewArtifact.Inputs),
                // A working-set Trial measured only a chosen word list, so it says nothing about the grammar.
                Parsimony is not null && !TrialSampleKind.IsWorkingSet(input.Sample),
                cancellationToken).ConfigureAwait(false);
            phases.Add(TrialPhaseNames.Setup, Math.Max(0, TrialPhaseLog.Since(setupStarted) - candidate.PrepareSeconds));
            phases.Add(TrialPhaseNames.ScratchPrepare, candidate.PrepareSeconds);
            var bindStarted = Stopwatch.GetTimestamp();
            review?.BindCandidate(candidate.GrammarPath);
            review?.BindEntryMerges(candidate.DryRun.ExpectedEffects);
            // Until the candidate is parsed, a report can only say the Guide's example words are not measured.
            review?.SetGdrSync(candidate.GuidePlan is { } unjudged
                ? GdrSyncAdvisory(claim.JobId, () => unjudged.Judge(NoExamples.Instance, NoExamples.Instance)) : null,
                candidate.GdrClaimScopes);
            phases.Add(TrialPhaseNames.Report, TrialPhaseLog.Since(bindStarted));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var code = JobFailureDetail.Code(exception) ?? RefusalCodes.AssessUnavailable;
            if (review is not null)
            {
                review.Interrupt(code, exception.Message);
                review.FreezeReadings();
                AfterInterrupted?.Invoke(review.Ledger);
            }
            created?.Scratch?.Release();
            TryDeleteDirectory(scratchRoot);
            var detail = JobFailureDetail.Serialize(exception, trial: true);
            // A successful terminal status may not carry a failure category, so only Failed gets one here.
            if (JobFailureDetail.Category(exception) is { } category)
                return new JobOutcome(JobStatus.Failed, category, detail);
            return claim.Job.DryRunPublished
                ? new JobOutcome(JobStatus.CompletedWithAssessmentFailure, JobFailureCategory.None, detail)
                : new JobOutcome(JobStatus.Failed, JobFailureCategory.Unknown, detail);
        }
        catch (OperationCanceledException)
        {
            created?.Scratch?.Release();
            TryDeleteDirectory(scratchRoot);
            throw;
        }

        // The run already happened; cancellation now must still stop it from becoming durable further.
        if (cancellationToken.IsCancellationRequested)
        {
            candidate.Scratch?.Release();
            TryDeleteDirectory(scratchRoot);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var committed = false;
        long cleanupStarted = 0;
        var cleanupExcluded = 0.0;
        // Released by the last cleanup below too: a cancel or a failure can leave before the parse that releases it.
        RamScratch.Snapshot? ramSnapshot = null;
        try
        {
            // Parser rows, case variants included: the unit progress counts done words in.
            progress.Total = candidate.Partitions.SelectMany(partition => partition.Scope.ParsedWords)
                .Distinct(StringComparer.Ordinal).Count();
            string? grammarCheckWarning = null;
            PanGlossImportedSnapshot? importedSnapshot = null;
            string? ephemeralSnapshotPath = null;
            DroppedGrammar droppedGrammar;
            Host.Parsimony.PrefetchedParsimonyFacts? prefetchedCandidateFacts = null;
            AssessmentArtifactLease? prefetchedCandidateFactsLease = null;
            var skipCandidateFacts = candidate.GrammarUnchanged && candidate.Rulings is { Unreadable: null } &&
                TrialParsimonyRun.SameRulings(candidate.Rulings.Saved, candidate.Rulings.Candidate);
            var wantCandidateFacts = Parsimony is not null && candidate.Rulings is { Unreadable: null } &&
                !skipCandidateFacts && GrammarHealthWithSnapshotAndFacts is not null;
            TrialParsimonyResult? parsimony = null;
            try
            {
            if (_grammarHealth is not null)
            {
                var grammarBlockStarted = Stopwatch.GetTimestamp();
                var grammarChecksWall = 0.0;
                var grammarPhase = new JobStageProgress("grammar-health", 1, 2, "grammar-health");
                claim.PublishStageProgress(grammarPhase);
                // Each check waits for its own slot, and one scope reports only one wait.
                using var grammarBudgetWait = budget.CreateWaitScope();
                ParserWaitProgress? grammarWait = null;
                void ObserveGrammarWait(bool waiting)
                {
                    if (waiting) candidate.Scratch?.Release();
                    grammarBudgetWait.Observe(waiting);
                    if (waiting) grammarWait = claim.ObserveParserWait(grammarPhase);
                    grammarWait?.Observe(waiting);
                }
                ramSnapshot = RamScratch.ForSnapshot(candidate.GrammarPath,
                    Path.Combine(scratchRoot, "grammar-snapshot.json"));
                var snapshotPath = ramSnapshot.FilePath;
                ephemeralSnapshotPath = snapshotPath;
                GrammarCheckResponse? pairedBaseline = null;
                async Task<GrammarCheckResponse?> Check(string path, string name, Action<bool>? wait, CancellationToken token)
                {
                    var checkStarted = Stopwatch.GetTimestamp();
                    var checkWait = new SlotWaitTimer();
                    using var checkCost = CostTally.Start(mergeIntoOuter: true);
                    using var observeCheckWait = PanGlossSlotWait.ObserveAdmissionWaits(checkWait.Observe);
                    void ObserveWait(bool waiting)
                    {
                        checkWait.Observe(waiting);
                        wait?.Invoke(waiting);
                    }
                    try { return await CheckTimed(path, name, ObserveWait, token).ConfigureAwait(false); }
                    finally
                    {
                        var elapsed = TrialPhaseLog.Since(checkStarted);
                        grammarChecksWall += elapsed;
                        var waited = checkWait.ElapsedSeconds;
                        var isBaseline = path == baseline.FwDataPath;
                        var checkPhase = isBaseline ? TrialPhaseNames.GrammarHealthBaseline
                            : TrialPhaseNames.GrammarHealthCandidate;
                        phases.Add(checkPhase, Math.Max(0, elapsed - waited));
                        if (checkCost.SnapshotParserCounts() is { } checkCounts)
                            foreach (var (key, value) in checkCounts)
                                phases.AddCount(checkPhase, key, value);
                        if (waited > 0)
                            phases.Add(TrialPhaseNames.ParserSlotWait, waited, checkPhase);
                    }
                }
                async Task<GrammarCheckResponse?> CheckTimed(string path, string name, Action<bool>? wait, CancellationToken token)
                {
                    GrammarCheckResponse? response;
                    if (_grammarHealthWithSnapshot is null || path != candidate.GrammarPath || assessor is not PanGlossAssessor)
                        response = await _grammarHealth(path, name, wait, token).ConfigureAwait(false);
                    else if (wantCandidateFacts)
                    {
                        var fused = await GrammarHealthWithSnapshotAndFacts!(path, name, snapshotPath,
                            Host.Parsimony.ParsimonyFactsContext.ForBaseline(baseline.Token), wait, token)
                            .ConfigureAwait(false);
                        response = fused.Response;
                        prefetchedCandidateFactsLease?.Dispose();
                        prefetchedCandidateFactsLease = fused.FactsLease;
                        prefetchedCandidateFacts = fused.Facts is { } facts
                            ? new Host.Parsimony.PrefetchedParsimonyFacts(facts, fused.ReadInPart)
                            : null;
                        if (response is not null) importedSnapshot = PanGlossImportedSnapshot.Capture(path, snapshotPath)
                            with { TransferOwnership = false, Ephemeral = true };
                    }
                    else
                    {
                        response = await _grammarHealthWithSnapshot(path, name, snapshotPath, wait, token).ConfigureAwait(false);
                        if (response is not null) importedSnapshot = PanGlossImportedSnapshot.Capture(path, snapshotPath)
                            with { TransferOwnership = false, Ephemeral = true };
                    }
                    if (path == baseline.FwDataPath) pairedBaseline = response;
                    return response;
                }
                var baselineIdentity = _baselineCheckIdentity?.Invoke();
                var (grammarCheck, dropped) = await DroppedGrammarCheck.CheckAsync(Check, claim.Database,
                    baseline.Token, baseline.FwDataPath, candidate.GrammarPath, project.FieldWorksProjectIdentity,
                    proposal, ObserveGrammarWait, cancellationToken,
                    baselineIdentity is null ? null : baselineIdentity.Identity ?? string.Empty,
                    reused =>
                    {
                        pairedBaseline = reused;
                        phases.Add(TrialPhaseNames.GrammarHealthBaseline, 0, TrialPhaseNames.Reused);
                    }).ConfigureAwait(false);
                droppedGrammar = dropped;
                grammarCheckWarning = baselineIdentity?.ReuseOffReason;
                if (pairedBaseline is not null && grammarCheck is not null)
                    review?.SetWarnings(pairedBaseline, grammarCheck);
                if (grammarCheck is not null)
                    new TrialGrammarCheckRepository(claim.Database).Save(baseline.Token,
                        proposal.ProposalId, IntentDigest.Compute(proposal), candidate.Selection.Sha256,
                        grammarCheck, baseline.SourceLastWriteUtc);
                else
                    grammarCheckWarning = string.Join(" ", new[] { grammarCheckWarning, dropped.NotCheckedReason }
                        .Where(text => !string.IsNullOrEmpty(text)));
                phases.Add(TrialPhaseNames.Report, Math.Max(0, TrialPhaseLog.Since(grammarBlockStarted) - grammarChecksWall));
            }
            else
            {
                droppedGrammar = DroppedGrammar.NotChecked("No grammar check is configured for this Trial.");
            }
            // Without the snapshot, finished words are keyed by the candidate file, which each run rebuilds.
            if (assessor is PanGlossAssessor && importedSnapshot is null)
            {
                ReportRerunParsesAll();
                grammarCheckWarning = string.Join(" ", new[] { grammarCheckWarning, NoSnapshotWarning }
                    .Where(text => !string.IsNullOrEmpty(text)));
            }
            if (candidate.Rulings is { } rulings)
            {
                var parsimonyStarted = Stopwatch.GetTimestamp();
                using var parsimonyCost = CostTally.Start(mergeIntoOuter: true);
                parsimony = rulings.Unreadable is { } unreadable
                    ? new TrialParsimonyResult(TrialParsimonyRun.NotAvailable(unreadable), null)
                    : await Parsimony!.RunAsync(claim.JobId, new TrialParsimonySides(baseline.FwDataPath,
                        baseline.Token, rulings.Saved!, candidate.GrammarPath, rulings.Candidate!),
                        baseline.SourceLastWriteUtc.UtcTicks, cancellationToken,
                        prefetchedCandidateFacts: prefetchedCandidateFacts,
                        candidateGrammarUnchanged: skipCandidateFacts).ConfigureAwait(false);
                phases.Add(TrialPhaseNames.Parsimony, TrialPhaseLog.Since(parsimonyStarted));
                if (parsimonyCost.SnapshotParserCounts() is { } parsimonyCounts)
                    foreach (var (key, value) in parsimonyCounts)
                        phases.AddCount(TrialPhaseNames.Parsimony, key, value);
            }
            }
            finally
            {
                prefetchedCandidateFactsLease?.Dispose();
            }
            var preReuseStarted = Stopwatch.GetTimestamp();
            var limitMs = candidate.Scope.PerWordLimit is { } limit ? (int?)limit.TotalMilliseconds : null;
            var totalWords = progress.Total;
            var initialProgress = new TrialWordProgress(0, totalWords, null)
                { PerWordLimitMs = limitMs };
            claim.PublishTrialProgress(initialProgress);
            var batchPhase = new JobStageProgress("batch", _grammarHealth is null ? 1 : 2,
                _grammarHealth is null ? 1 : 2, "assessment");
            var batchWait = claim.ObserveParserWait(batchPhase);
            using var admissions = SIL.Motif.Host.PanGloss.PanGlossSlotWait.Collect();
            phases.Add(TrialPhaseNames.Report, TrialPhaseLog.Since(preReuseStarted));
            var artifactLeases = new List<AssessmentArtifactLease>();
            var groups = new List<(CandidatePartition Partition, IReadOnlyList<NewAssessmentRecord> Records)>();
            var resumeKeysToRemove = new Dictionary<(string Directory, string Key), HashSet<string>>();
            var resumedInvocationIds = new HashSet<string>(StringComparer.Ordinal);
            var resumedAfterWords = 0;
            SideReuseCounts? afterReuse = null;
            var published = false;
            var preserveArtifacts = false;
            try
            {
                var completedEarlier = 0;
                TrialStoredParses.Found? earlier = null;
                string? candidateGrammarDigest = null;
                var reuseCheckStarted = Stopwatch.GetTimestamp();
                var postParseStarted = 0L;
                var reuseGateFromBaseline = candidate.GrammarUnchanged &&
                    input.Affected is { Universe: TrialUniverse.Affected, Count: 0, NoBaselineRow: 0 };
                var rejectedBaselineRuns = reuseGateFromBaseline
                    ? new HashSet<string>(RejectedBeforeRuns.Read(claim.Database, baseline.Token.SemanticIdentity), StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                string? reuseExpectedParserHash = null;
                string? reuseExpectedParserVersion = null;
                GrammarExportFormat? reuseExpectedExportFormat = null;
                TrialLimits? reuseLimits = null;
                if (reuseGateFromBaseline && assessor is PanGlossAssessor)
                {
                    if (!File.Exists(_parserPath) || !File.Exists(candidate.GrammarPath))
                    {
                        reuseGateFromBaseline = false;
                    }
                    else
                    {
                        reuseExpectedParserVersion = new PanGlossInvoker(_parserPath)
                            .ForProject(claim.Database.Project.FullFwDataPath)
                            .ReadExecutableVersion();
                        if (reuseExpectedParserVersion is null)
                        {
                            reuseGateFromBaseline = false;
                        }
                        else
                        {
                            reuseExpectedParserHash = ListedStemGuesses.ParserKeyFor(claim.Database.Project.FullFwDataPath, _parserPath);
                            reuseExpectedExportFormat = GrammarExportFormats.ForPath(candidate.GrammarPath);
                            reuseLimits = new TrialLimits(candidate.Scope.PerWordLimit, candidate.Scope.PerWordParserWorkLimit)
                            {
                                SecondPass = candidate.Scope.SecondPass,
                            };
                        }
                    }
                }
                var canaryWords = reuseGateFromBaseline && input.CanaryList is { } canaryList
                    ? JobWordLists.Read(claim.Database, canaryList)
                        .Select(word => word.Normalize(NormalizationForm.FormD))
                        .ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                var parseNeutralReusedWords = new HashSet<string>(StringComparer.Ordinal);
                var parseNeutralParsedWords = new HashSet<string>(StringComparer.Ordinal);
                string? parseNeutralRefused = null;
                var canaryDisagreed = false;
                var unverifiedReusedAssessmentIds = new HashSet<string>(StringComparer.Ordinal);
                var allBaselineRowsForVerify = new Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)>(StringComparer.Ordinal);
                var allBaselineByKindByPartition = new Dictionary<CandidatePartition, (AssessmentRecord[] Records,
                    Dictionary<string, Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)>> ByKind,
                    Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)> Any,
                    List<string> ToParse, HashSet<string> ReusedKeys)>();
                try
                {
                    using var sharedParses = SharedParses.Begin();
                    var parsedEarlier = new HashSet<string>(StringComparer.Ordinal);
                    if (!reuseGateFromBaseline && assessor is PanGlossAssessor)
                        earlier = await TrialStoredParses.FindAsync(claim.Database, claim.JobId,
                            proposal.ProposalId.Value, candidate.Scope,
                            candidate.Partitions.SelectMany(partition => partition.Scope.ParsedWords)
                                .ToHashSet(StringComparer.Ordinal),
                            candidate.GrammarPath, _parserPath,
                            async () => candidateGrammarDigest = await PanGlossGrammarDigest.ReadAsync(_parserPath,
                                candidate.GrammarPath, "trial-after-grammar-digest", cancellationToken)
                                .ConfigureAwait(false),
                            candidate.Partitions.SelectMany(partition => BaselineHeadersForPartition(input, partition))
                                .DistinctBy(header => header.AssessmentId).ToArray(),
                            baseline.FwDataPath,
                            () => PanGlossGrammarDigest.ReadAsync(_parserPath, baseline.FwDataPath,
                                "trial-before-grammar-digest", cancellationToken),
                            baseline.Token.SemanticIdentity, cancellationToken).ConfigureAwait(false);
                    var stored = earlier?.Parses;
                    // A partition that parses goes first, so the sample is compared before any takes every word.
                    var ordered = stored is null ? candidate.Partitions : candidate.Partitions
                        .OrderByDescending(partition => stored.CountFromOtherFile(partition.Scope.ParsedWords))
                        .ThenBy(partition => partition.Scope.ParsedWords.All(stored.Offers)).ToArray();
                    if (reuseGateFromBaseline)
                    {
                        foreach (var partition in ordered)
                        {
                            var baseHeaders = BaselineHeadersForPartition(input, partition);
                            var eligibleHeaders = baseHeaders.Where(header =>
                            {
                                if (header.Invocation is { } inv && rejectedBaselineRuns.Contains(inv.InvocationId))
                                    return false;
                                if (assessor is PanGlossAssessor)
                                {
                                    return header.Invocation is { } run &&
                                        StoredParseRules.HeaderRefusal(ReuseInvocationFacts.Of(run),
                                            reuseExpectedParserHash!, reuseExpectedParserVersion!, reuseExpectedExportFormat,
                                            partition.Scope.Collect, reuseLimits!, expectedApprovedExpectationsSha256: null,
                                            wordByWord: true) is null;
                                }
                                return true;
                            }).ToArray();
                            var baseRecords = LoadDistinctWordSetRecords(eligibleHeaders.Select(h => h.AssessmentId).ToArray());
                            var (byKind, any) = IndexUsableBaselineRows(baseRecords,
                                assessor is PanGlossAssessor ? reuseLimits : null);
                            foreach (var (key, entry) in any)
                                allBaselineRowsForVerify.TryAdd(key, entry);
                            var (toParse, reused) = SplitParseNeutralPartition(partition.Scope, canaryWords, any);
                            allBaselineByKindByPartition[partition] = (baseRecords, byKind, any, toParse, reused);
                        }
                        // Run partitions that parse canaries first so any disagreement prevents gate reuse.
                        ordered = ordered
                            .OrderByDescending(partition => allBaselineByKindByPartition[partition].ToParse.Count > 0)
                            .ToArray();
                    }
                    phases.Add(TrialPhaseNames.ReuseCheck, TrialPhaseLog.Since(reuseCheckStarted));
                    var batchPrepStarted = Stopwatch.GetTimestamp();
                    var trialBatchLease = (assessor as PanGlossAssessor)?.BeginBatchLeaseScope();
                    try
                    {
                    foreach (var partition in ordered)
                    {
                        var freshWords = partition.Scope.ParsedWords.Count(word => !parsedEarlier.Contains(word));
                        var scopeToParse = partition.Scope;
                        Dictionary<string, Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)>>? baselineByKind = null;
                        Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)>? anyBaselineRow = null;
                        AssessmentRecord[]? partitionBaseRecords = null;
                        HashSet<string>? reusedKeys = null;
                        var skipParseForReuse = false;
                        if (reuseGateFromBaseline)
                        {
                            var planEntry = allBaselineByKindByPartition[partition];
                            partitionBaseRecords = planEntry.Records;
                            baselineByKind = planEntry.ByKind;
                            anyBaselineRow = planEntry.Any;
                            reusedKeys = canaryDisagreed ? new HashSet<string>(StringComparer.Ordinal) : planEntry.ReusedKeys;
                            var toParse = canaryDisagreed ? partition.Scope.WordForms.ToList() : planEntry.ToParse;
                            if (partition.Scope.WordForms.Count == 0)
                            {
                                groups.Add((partition, []));
                                completedEarlier += freshWords;
                                parsedEarlier.UnionWith(partition.Scope.ParsedWords);
                                continue;
                            }
                            if (!canaryDisagreed && toParse.Count == 0 && reusedKeys.Count > 0)
                            {
                                skipParseForReuse = true;
                            }
                            else if (toParse.Count > 0)
                            {
                                scopeToParse = new AssessmentScope.Words(toParse, partition.Scope.Collect,
                                    partition.Scope.PerWordLimit, partition.Scope.PerWordParserWorkLimit)
                                {
                                    Casing = partition.Scope.Casing,
                                    SecondPass = partition.Scope.SecondPass,
                                };
                            }
                        }
                        if (skipParseForReuse)
                        {
                            if (batchPrepStarted != 0)
                            {
                                phases.Add(TrialPhaseNames.Report, TrialPhaseLog.Since(batchPrepStarted));
                                batchPrepStarted = 0;
                            }
                            var reusedReportStarted = Stopwatch.GetTimestamp();
                            var copied = BuildReusedRecords(partition, partitionBaseRecords!, baselineByKind!,
                                anyBaselineRow!, reusedKeys!, proposal, candidate.DryRun, scopeConfiguration,
                                assessor.Name, baseline.Token, candidate.GrammarPath);
                            foreach (var record in copied)
                                unverifiedReusedAssessmentIds.Add(record.AssessmentId);
                            groups.Add((partition, copied));
                            if (review is not null)
                                review.Add(partition.CaseKeys, DistinctWords(copied));
                            parseNeutralReusedWords.UnionWith(reusedKeys!);
                            completedEarlier += freshWords;
                            parsedEarlier.UnionWith(partition.Scope.ParsedWords);
                            phases.Add(TrialPhaseNames.Report, TrialPhaseLog.Since(reusedReportStarted));
                            batchPrepStarted = Stopwatch.GetTimestamp();
                            continue;
                        }
                        void WordProgress(TrialWordProgress wordProgress)
                        {
                            progress.ParserStarted();
                            if (wordProgress.SecondPass)
                            {
                                // The first pass is done, so only the second pass's words are left in this partition.
                                Interlocked.Exchange(ref progress.Done,
                                    completedEarlier + freshWords - (wordProgress.Total - wordProgress.Completed));
                                Volatile.Write(ref progress.PastFirstPass, true);
                                claim.PublishTrialProgress(wordProgress);
                                return;
                            }
                            var completed = completedEarlier + wordProgress.Completed;
                            Interlocked.Exchange(ref progress.Done, completed);
                            progress.PaceWarning?.ObserveAndNotice(completed, totalWords);
                            // The second pass reports no words, so a finished partition is the last sign of where the run is.
                            Volatile.Write(ref progress.PastFirstPass, input.Limits?.SecondPass is not null &&
                                wordProgress.Completed >= freshWords);
                            claim.PublishTrialProgress(wordProgress with { Completed = completed, Total = totalWords, PerWordLimitMs = limitMs });
                        }
                        if (batchPrepStarted != 0)
                        {
                            phases.Add(TrialPhaseNames.Report, TrialPhaseLog.Since(batchPrepStarted));
                            batchPrepStarted = 0;
                        }
                        var produceStarted = Stopwatch.GetTimestamp();
                        using var parseAfterCost = CostTally.Start(mergeIntoOuter: true);
                        long? parserStarted = null;
                        double? waitBeforeDispatch = null;
                        var stoodAside = TimeSpan.Zero;
                        var asideBeforeDispatch = TimeSpan.Zero;
                        long asideSinceTicks = 0;
                        var partitionWait = new SlotWaitTimer(() => Interlocked.Read(ref asideSinceTicks) != 0);
                        using var observePartitionWait = PanGlossSlotWait.ObserveAdmissionWaits(partitionWait.Observe);
                        using var batchBudgetWait = budget.CreateWaitScope();
                        void ObserveBatchWait(bool waiting)
                        {
                            if (waiting) candidate.Scratch?.Release();
                            partitionWait.Observe(waiting);
                            batchBudgetWait.Observe(waiting);
                            batchWait.Observe(waiting);
                        }
                        using var givingWay = PanGlossSlotWait.ObserveGiveWay(away =>
                        {
                            if (away) Interlocked.Exchange(ref asideSinceTicks, Stopwatch.GetTimestamp());
                            else
                            {
                                var since = Interlocked.Exchange(ref asideSinceTicks, 0);
                                if (since != 0) stoodAside += Stopwatch.GetElapsedTime(since);
                            }
                        });
                        var produced = assessor is PanGlossAssessor panGloss
                            ? await panGloss.ProduceAsync(scopeToParse, candidate.ExportedDirectory, WordProgress,
                                ObserveBatchWait, cancellationToken, importedSnapshot, rows =>
                                {
                                    if (review is null) return;
                                    var partial = rows.Select(TrialReviewEvidence.PartialWord).ToArray();
                                    review.Add(partition.CaseKeys, partial);
                                }, (forms, executable) =>
                                {
                                    if (parserStarted is null)
                                    {
                                        waitBeforeDispatch = partitionWait.ElapsedSeconds;
                                        asideBeforeDispatch = stoodAside;
                                        parserStarted = Stopwatch.GetTimestamp();
                                    }
                                    progress.ParserStarted();
                                }, stored,
                                candidate.Scratch is null ? null : candidate.Scratch.TryBorrow)
                                .ConfigureAwait(false)
                            : await assessor.ProduceAsync(scopeToParse, candidate.ExportedDirectory, WordProgress,
                                ObserveBatchWait, cancellationToken).ConfigureAwait(false);
                        var produceEnded = Stopwatch.GetTimestamp();
                        var totalWait = partitionWait.ElapsedSeconds;
                        var exportWait = parserStarted is not null ? Math.Min(totalWait, waitBeforeDispatch ?? 0) : totalWait;
                        var parseAfterWait = parserStarted is not null ? Math.Max(0, totalWait - exportWait) : totalWait;
                        // Work phases exclude slot waits and stand-aside time.
                        phases.Add(TrialPhaseNames.Export, parserStarted is { } started
                            ? Math.Max(0, Stopwatch.GetElapsedTime(produceStarted, started).TotalSeconds - exportWait - asideBeforeDispatch.TotalSeconds) : 0);
                        phases.Add(TrialPhaseNames.ParseAfter,
                            Math.Max(0, (Stopwatch.GetElapsedTime(parserStarted ?? produceStarted, produceEnded) - (stoodAside - asideBeforeDispatch)).TotalSeconds - parseAfterWait));
                        if (parseAfterCost.SnapshotParserCounts() is { } parseAfterCounts)
                            foreach (var (key, value) in parseAfterCounts)
                                phases.AddCount(TrialPhaseNames.ParseAfter, key, value);
                        if (totalWait > 0)
                            phases.Add(TrialPhaseNames.ParserSlotWait, totalWait);
                        if (stoodAside > TimeSpan.Zero)
                            phases.Add(TrialPhaseNames.ParserStoodAside, stoodAside.TotalSeconds);
                        if (BatchInvocationEvidence.SecondPassOf(produced.Select(item => item.Invocation)) is { } second)
                            phases.Add(TrialPhaseNames.SecondPassAfter, second.Seconds, words: second.Words);
                        var reportStarted = Stopwatch.GetTimestamp();
                        var fallbackParseElapsed = TimeSpan.Zero;
                        artifactLeases.AddRange(produced.Select(item => item.ArtifactLease).OfType<AssessmentArtifactLease>()
                            .Where(lease => !artifactLeases.Contains(lease)));
                        foreach (var item in produced)
                        {
                            if (item.Invocation is { ResumedWords: > 0 } inv && resumedInvocationIds.Add(inv.InvocationId))
                                resumedAfterWords += inv.ResumedWords;
                            if (item is { ParseResumeDirectory: not null, ParseResumeKey: not null, ParseResumeWords: not null })
                                foreach (var key in item.ResumeKeys)
                                {
                                    var resumeId = (item.ParseResumeDirectory, key);
                                    if (!resumeKeysToRemove.TryGetValue(resumeId, out var words))
                                        resumeKeysToRemove[resumeId] = words = new HashSet<string>(StringComparer.Ordinal);
                                    words.UnionWith(item.ParseResumeWords);
                                }
                        }
                        var measured = PrepareAll(produced, proposal, candidate.DryRun, partition.Selection, partition.Scope,
                            scopeConfiguration, assessor.Name, baseline.Token, candidate.ProjectStandings);
                        if (reuseGateFromBaseline)
                        {
                            if (!canaryDisagreed && allBaselineRowsForVerify.Count > 0)
                            {
                                var (disagreements, offendingRuns) = FindBaselineDisagreements(measured, allBaselineRowsForVerify);
                                if (disagreements > 0)
                                {
                                    canaryDisagreed = true;
                                    if (offendingRuns.Count > 0)
                                    {
                                        RejectedBeforeRuns.Reject(claim.Database, offendingRuns, baseline.Token.SemanticIdentity);
                                        rejectedBaselineRuns.UnionWith(offendingRuns);
                                    }
                                    parseNeutralRefused = $"{disagreements:N0} canary word(s) disagreed with stored Baseline parses";
                                    if (reusedKeys is { Count: > 0 })
                                    {
                                        var fallbackStarted = Stopwatch.GetTimestamp();
                                        var fallbackWaitBefore = partitionWait.ElapsedSeconds;
                                        var fallbackAsideBefore = stoodAside;
                                        var fallbackProduced = assessor is PanGlossAssessor fallbackPanGloss
                                            ? await fallbackPanGloss.ProduceAsync(partition.Scope, candidate.ExportedDirectory, WordProgress,
                                                ObserveBatchWait, cancellationToken, importedSnapshot, rows =>
                                                {
                                                    if (review is null) return;
                                                    review.Add(partition.CaseKeys, rows.Select(TrialReviewEvidence.PartialWord).ToArray());
                                                }, null, null, candidate.Scratch is null ? null : candidate.Scratch.TryBorrow)
                                                .ConfigureAwait(false)
                                            : await assessor.ProduceAsync(partition.Scope, candidate.ExportedDirectory, WordProgress,
                                                ObserveBatchWait, cancellationToken).ConfigureAwait(false);
                                        var fallbackElapsed = Stopwatch.GetElapsedTime(fallbackStarted);
                                        var fallbackWaited = Math.Max(0, partitionWait.ElapsedSeconds - fallbackWaitBefore);
                                        var fallbackAside = stoodAside - fallbackAsideBefore;
                                        fallbackParseElapsed += fallbackElapsed;
                                        phases.Add(TrialPhaseNames.ParseAfter,
                                            Math.Max(0, (fallbackElapsed - fallbackAside).TotalSeconds - fallbackWaited));
                                        if (fallbackWaited > 0)
                                            phases.Add(TrialPhaseNames.ParserSlotWait, fallbackWaited);
                                        if (fallbackAside > TimeSpan.Zero)
                                            phases.Add(TrialPhaseNames.ParserStoodAside, fallbackAside.TotalSeconds);
                                        artifactLeases.AddRange(fallbackProduced.Select(item => item.ArtifactLease).OfType<AssessmentArtifactLease>()
                                            .Where(lease => !artifactLeases.Contains(lease)));
                                        measured = PrepareAll(fallbackProduced, proposal, candidate.DryRun, partition.Selection, partition.Scope,
                                            scopeConfiguration, assessor.Name, baseline.Token, candidate.ProjectStandings);
                                        parseNeutralParsedWords.UnionWith(partition.Scope.ParsedWords);
                                    }
                                    else
                                    {
                                        parseNeutralParsedWords.UnionWith(scopeToParse.ParsedWords);
                                    }
                                }
                                else if (reusedKeys is { Count: > 0 })
                                {
                                    measured = MergeReusedRows(measured, baselineByKind!, anyBaselineRow!, reusedKeys);
                                    parseNeutralReusedWords.UnionWith(reusedKeys);
                                    parseNeutralParsedWords.UnionWith(scopeToParse.ParsedWords);
                                }
                                else
                                {
                                    parseNeutralParsedWords.UnionWith(scopeToParse.ParsedWords);
                                }
                            }
                            else if (!canaryDisagreed && reusedKeys is { Count: > 0 })
                            {
                                measured = MergeReusedRows(measured, baselineByKind!, anyBaselineRow!, reusedKeys);
                                parseNeutralReusedWords.UnionWith(reusedKeys);
                                parseNeutralParsedWords.UnionWith(scopeToParse.ParsedWords);
                            }
                            else
                            {
                                parseNeutralParsedWords.UnionWith(scopeToParse.ParsedWords);
                            }
                        }
                        groups.Add((partition, measured));
                        if (review is not null)
                        {
                            var measuredWords = DistinctWords(measured);
                            review.Add(partition.CaseKeys, measuredWords);
                        }
                        sharedParses.Commit();
                        completedEarlier += freshWords;
                        parsedEarlier.UnionWith(partition.Scope.ParsedWords);
                        phases.Add(TrialPhaseNames.Report,
                            Math.Max(0, TrialPhaseLog.Since(reportStarted) - fallbackParseElapsed.TotalSeconds));
                        batchPrepStarted = Stopwatch.GetTimestamp();
                    }
                    postParseStarted = batchPrepStarted != 0 ? batchPrepStarted : Stopwatch.GetTimestamp();
                    }
                    finally
                    {
                        if (trialBatchLease is not null) await trialBatchLease.DisposeAsync().ConfigureAwait(false);
                    }
                    if (reuseGateFromBaseline && (parseNeutralReusedWords.Count > 0 || parseNeutralParsedWords.Count > 0))
                    {
                        parseNeutralReusedWords.ExceptWith(parseNeutralParsedWords);
                        var parseNeutralReused = parseNeutralReusedWords.Count;
                        var parseNeutralParsed = parseNeutralParsedWords.Count;
                        phases.Add(TrialPhaseNames.ParseAfter, 0, parseNeutralParsed == 0 ? TrialPhaseNames.Reused : null,
                            $"parse-neutral: {parseNeutralReused:N0} taken from before, {parseNeutralParsed:N0} parsed" +
                            (parseNeutralRefused is { } refused ? "; " + refused : ""));
                        afterReuse = new SideReuseCounts(parseNeutralReused, parseNeutralParsed)
                        {
                            ReuseRefusedReason = parseNeutralRefused,
                        };
                    }
                    else
                    {
                        if (stored is not null &&
                            (stored.TakenFromBefore > 0 || stored.Compared > 0 || stored.TooFewCompared is not null))
                        {
                            var parsedNow = Math.Max(0, totalWords - stored.Taken);
                            phases.Add(TrialPhaseNames.ParseAfter, 0, parsedNow == 0 ? TrialPhaseNames.Reused : null,
                                $"{parsedNow:N0} parsed, {stored.Compared:N0} of them sampled; {stored.Taken:N0} taken, " +
                                $"{stored.TakenFromBefore:N0} from before" +
                                (stored.TooFewCompared is { } few ? "; " + few : ""));
                        }
                        var afterReused = Math.Min(totalWords, (stored?.Taken ?? 0) + resumedAfterWords);
                        var afterParsed = Math.Max(0, totalWords - afterReused);
                        var afterRefused = earlier switch
                        {
                            { EarlierUnreadable: true } => "the earlier Trial's words could not be read",
                            { Parses.Differences: > 0 } diff => $"{diff.Parses.Differences:N0} sampled word(s) disagreed with stored parses",
                            { Parses.TooFewCompared: { } tooFew } => tooFew,
                            _ => null,
                        };
                        afterReuse = new SideReuseCounts(afterReused, afterParsed)
                            { ReuseRefusedReason = afterRefused };
                    }
                }
                finally
                {
                    candidate?.Scratch?.Release();
                    if (ephemeralSnapshotPath is not null) TryDeleteFile(ephemeralSnapshotPath);
                    ramSnapshot?.Dispose();
                    importedSnapshot = null;
                }
                foreach (var admission in admissions.Entries)
                {
                    var runNote = $"{admission.JobClass.ToString().ToLowerInvariant()} job={admission.JobId} words={admission.Words}";
                    // Wait duration is tracked by SlotWaitTimer; keep per-run note only.
                    if (admission.Waited > TimeSpan.Zero)
                        phases.Add(TrialPhaseNames.ParserSlotWait, 0, runNote);
                    if (admission.Overlapped > TimeSpan.Zero)
                        phases.Add(TrialPhaseNames.ParserOverlap, admission.Overlapped.TotalSeconds, runNote);
                }
                if (postParseStarted != 0)
                    phases.Add(TrialPhaseNames.Report, TrialPhaseLog.Since(postParseStarted));
                cancellationToken.ThrowIfCancellationRequested();
                var finishStarted = Stopwatch.GetTimestamp();
                review?.FreezeReadings();
                var expectedParserBytes = groups.SelectMany(group => group.Records)
                    .FirstOrDefault(record => record.Invocation is not null)?.Invocation?.ExecutableBytesSha256;
                var candidateGuessRootsOff = File.Exists(candidate.GrammarPath) &&
                    !ListedStemGuesses.GuessesRoots(candidate.GrammarPath);
                var candidateRefused = ListedStemGuesses.RefusedFor(claim.Database.Project.FullFwDataPath) &&
                    !candidateGuessRootsOff;
                var parserDigestBefore = assessor is PanGlossAssessor &&
                    expectedParserBytes is not null &&
                    File.Exists(candidate.GrammarPath) && File.Exists(_parserPath)
                    ? ListedStemGuesses.ParserKeyOfFile(_parserPath, candidateRefused) : null;
                var afterGrammarDigest = parserDigestBefore is not null &&
                    string.Equals(parserDigestBefore, expectedParserBytes, StringComparison.Ordinal)
                    ? candidateGrammarDigest ?? await PanGlossGrammarDigest.ReadAsync(_parserPath,
                        candidate.GrammarPath, "trial-after-grammar-digest", cancellationToken).ConfigureAwait(false)
                    : null;
                var coverageIdentity = assessor is PanGlossAssessor && File.Exists(_parserPath)
                    ? await CoverageIdentityAsync(claim.Database.Project.FullFwDataPath, baseline, expectedParserBytes, afterGrammarDigest ?? candidateGrammarDigest,
                        candidate, cancellationToken).ConfigureAwait(false)
                    : null;
                var records = new List<NewAssessmentRecord>();
                var exampleRows = new List<TrialExampleRows>();
                var beforeAssessments = new List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)>();
                var reviewAfter = new List<ReviewAfterPartition>();
                var frozenAfter = review?.FrozenAfterByWord;
                foreach (var group in groups)
                {
                    var baseHeaders = BaselineHeadersForPartition(input, group.Partition);
                    beforeAssessments.Add((group.Partition.WritingSystemId,
                        baseHeaders.Select(header => header.AssessmentId).ToArray()));
                    var part = group.Records.Select(record =>
                    {
                        var updated = record;
                        if (afterGrammarDigest is not null && !unverifiedReusedAssessmentIds.Contains(updated.AssessmentId) &&
                            updated.Invocation is { } afterInvocation &&
                            string.Equals(parserDigestBefore, afterInvocation.ExecutableBytesSha256, StringComparison.Ordinal))
                            updated = updated with
                            {
                                Material = updated.RequireWordMaterial() with
                                {
                                    Invocation = afterInvocation with
                                    {
                                        GrammarDigest = afterGrammarDigest,
                                        GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
                                    },
                                },
                            };
                        if (frozenAfter is { Count: > 0 })
                        {
                            var material = updated.RequireWordMaterial();
                            updated = updated with
                            {
                                Material = material with
                                {
                                    Rows = material.Rows.Select(word =>
                                        frozenAfter.TryGetValue((group.Partition.WritingSystemId, word.Word), out var frozenMorph)
                                            ? word with { Morphology = frozenMorph } : word).ToArray(),
                                },
                            };
                        }
                        var matchingBases = baseHeaders.Where(h => string.Equals(h.Kind, updated.Kind, StringComparison.Ordinal)).ToArray();
                        // A before side from several runs has one record holding most words; a base must hold no other word.
                        var measured = updated.RequireWordMaterial().Rows.Select(row => row.Word).ToHashSet(StringComparer.Ordinal);
                        var baseRecord = matchingBases.Length == 1 ? matchingBases[0]
                            : matchingBases.Where(h => h.Selection.Words.All(measured.Contains))
                                .MaxBy(h => h.Selection.Words.Count);
                        // An unparsed base word counts as unmeasured only without an Affected Set.
                        return baseRecord is not null
                            ? updated with
                            {
                                BaseAssessmentId = baseRecord.AssessmentId,
                                FullUnlessBaseCovered = input.Affected is null,
                                NewWordsMayReadLast = matchingBases.Length > 1,
                            }
                            : updated;
                    }).ToArray();
                    records.AddRange(part);
                    exampleRows.AddRange(part.Select(record =>
                        new TrialExampleRows(group.Partition.WritingSystemId, record.AssessmentId, record.Words)));
                    reviewAfter.Add(new(group.Partition.WritingSystemId, [],
                        part.Select(record => record.AssessmentId).ToArray()));
                }
                groups.Clear();
                if (review is not null && candidate.GuidePlan is { } guide)
                {
                    var before = new TrialBaselineExampleEvidence(claim.Database, beforeAssessments, guide.DefaultWritingSystem);
                    // Under an Affected Set a word the candidate did not parse again keeps its Baseline answer.
                    var after = new TrialExampleEvidence(exampleRows, guide.DefaultWritingSystem,
                        input.Affected is null ? null : before);
                    review.SetGdrSync(GdrSyncAdvisory(claim.JobId, () => guide.Judge(after, before)),
                        candidate.GdrClaimScopes);
                }
                var hermitCrabDrops = candidate.HermitCrabDrops;
                candidate = null!;
                var hasReview = reviewArtifact is not null;
                reviewArtifact = null;
                var assessmentIds = records.Select(record => record.AssessmentId).ToArray();
                phases.Add(TrialPhaseNames.Report, TrialPhaseLog.Since(finishStarted));
                var commitStarted = Stopwatch.GetTimestamp();
                var completionJson = JsonSerializer.Serialize(
                    new TrialCompletion(baseline.Token, assessmentIds, input.AllWords, grammarCheckWarning,
                        droppedGrammar, hasReview ? reviewAfter : null,
                        hasReview ? PanGlossInterfaceVersions.StatsCounterSemanticsVersion : null)
                        {
                            HermitCrabDrops = hermitCrabDrops,
                            Phases = phases.Snapshot(),
                            TakenOver = earlier?.TakenOver(project.FullFwDataPath),
                            Build = runner,
                            ReviewBeforeWarnings = review?.Ledger.BeforeWarnings,
                            ReviewAfterWarnings = review?.Ledger.AfterWarnings,
                            ReviewCandidateFileDigest = review?.Ledger.CandidateFileDigest,
                            ReviewShadowedAlternates = review?.Ledger.ShadowedAlternates,
                            ReviewGdrSync = review?.Ledger.GdrSync,
                            ReviewGdrClaimScopes = review?.Ledger.GdrClaimScopes,
                            ReviewEntryMerges = review?.Ledger.EntryMerges,
                            ReviewAfterReuse = afterReuse,
                            Coverage = coverageIdentity,
                            Parsimony = parsimony?.Comparison,
                            CandidateGuessRootsOff = candidateGuessRootsOff ? true : null,
                        },
                    MotifJson.CreateOptions());
                // Held from before the job reads as completed, so a waiting command reads this report and builds none.
                using var reportTurn = review is null ? null
                    : Runtime.Review.TrialReportTurn.TryTakeOrGoOn(claim.Database.FullPath, claim.JobId, null,
                        exception => ReportTrialMaintenanceFailure(claim.JobId, "hold the report turn", exception),
                        cancellationToken);
                try
                {
                    _assessments.RecordBatchForClaim(records, claim.JobId, claim.CapturedClaimToken!, completionJson);
                }
                catch (TrialPublicationOutcomeUnknownException exception)
                {
                    preserveArtifacts = true;
                    foreach (var lease in artifactLeases)
                    {
                        try { lease.Retain(); }
                        catch (Exception retainException)
                        {
                            ReportTrialMaintenanceFailure(claim.JobId, "retain uncertain Assessment artifacts", retainException);
                        }
                    }
                    if (review is not null)
                    {
                        review.Interrupt(RefusalCodes.AssessUnavailable, exception.Message);
                        AfterInterrupted?.Invoke(review.Ledger);
                    }
                    ReportTrialMaintenanceFailure(claim.JobId, "confirm publication", exception);
                    ReleaseSettledTrialParseLease(parseLease, claim.JobId);
                    return new JobOutcome(JobStatus.CompletedWithAssessmentFailure, JobFailureCategory.None,
                        JsonSerializer.Serialize(new { detail = exception.Message }));
                }

                published = true;
                committed = true;
                phases.Add(TrialPhaseNames.Commit, TrialPhaseLog.Since(commitStarted));
                cleanupStarted = Stopwatch.GetTimestamp();
                foreach (var ((resumeDir, resumeKey), consumedWords) in resumeKeysToRemove)
                    ParseResumeStore.RemoveConsumed(resumeDir, resumeKey, consumedWords);
                if (parsimony?.QueryRows is { } queryRows) PublishQueryRows(claim.Database, claim.JobId, queryRows);
                records = null!;
                completionJson = null!;
                if (claim.StopHeartbeatAsync is { } stopHeartbeat)
                    await stopHeartbeat().ConfigureAwait(false);
                var retainRunArtifacts = assessor is not PanGlossAssessor panGlossAssessor || panGlossAssessor.RetainArtifacts;
                foreach (var lease in artifactLeases)
                {
                    try
                    {
                        if (retainRunArtifacts) lease.Retain();
                        else lease.Dispose();
                    }
                    catch (Exception exception)
                    {
                        preserveArtifacts = true;
                        ReportTrialMaintenanceFailure(claim.JobId,
                            retainRunArtifacts ? "retain Assessment artifacts" : "discard candidate Assessment artifacts", exception);
                    }
                }

                // The new Trial has replaced the earlier ones; release what only they held, while the lease is ours.
                try { SupersededTrialRetention.Run(claim.Database, parseLease, _workerRoot, cancellationToken); }
                catch (Exception exception) { ReportTrialMaintenanceFailure(claim.JobId, "release superseded Trials", exception); }
                ReleaseSettledTrialParseLease(parseLease, claim.JobId);
                try { SupersededTrialRetention.SweepSources(claim.Database, _workerRoot, cancellationToken); }
                catch (Exception exception) { ReportTrialMaintenanceFailure(claim.JobId, "sweep source copies", exception); }
                var afterCommitStarted = Stopwatch.GetTimestamp();
                var publishPhases = new TrialPhaseLog();
                double publishSeconds = 0;
                if (review is not null)
                {
                    try
                    {
                        await new Runtime.Review.TrialReviewPublisher(claim.Database)
                            {
                                Phases = publishPhases,
                                CandidateFile = review.CandidatePath,
                            }
                            .PublishAsync(new Runtime.Review.ReviewPublishRequest(claim.JobId), review.Ledger, CancellationToken.None)
                            .ConfigureAwait(false);
                        publishSeconds = TrialPhaseLog.Since(afterCommitStarted);
                        StoreCompaction.TryCheckpointAndIncrementalVacuum(claim.Database);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        if (publishSeconds == 0) publishSeconds = TrialPhaseLog.Since(afterCommitStarted);
                        AfterPublishFailed?.Invoke(claim.JobId, exception);
                        ReportTrialMaintenanceFailure(claim.JobId, "publish Trial review report", exception);
                    }
                }
                var cleanedSeconds = Math.Max(0, TrialPhaseLog.Since(cleanupStarted) - publishSeconds);
                phases.Add(TrialPhaseNames.ReportPublish, publishSeconds);
                phases.SetDetails(TrialPhaseNames.ReportPublish,
                    publishPhases.SnapshotStages(TrialPhaseNames.Refresh),
                    publishPhases.SnapshotCounts(TrialPhaseNames.ReportPublish));
                phases.Add(TrialPhaseNames.Cleanup, cleanedSeconds);
                // Recorded before the turn ends, so a command waiting for the report reads these times.
                RecordCommittedPhases(claim, phases);
                reportTurn?.Dispose();
                cleanupExcluded = publishSeconds + cleanedSeconds;
                return null;
            }
            finally
            {
                if (ephemeralSnapshotPath is not null) TryDeleteFile(ephemeralSnapshotPath);
                ramSnapshot?.Dispose();
                if (!published && !preserveArtifacts)
                {
                    foreach (var lease in artifactLeases)
                    {
                        try { lease.Dispose(); }
                        catch (Exception exception)
                        {
                            ReportTrialMaintenanceFailure(claim.JobId, "discard unpublished Assessment artifacts", exception);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (review is not null)
            {
                review.Interrupt(cancellationCode());
                review.FreezeReadings();
            }
            throw;
        }
        catch (Exception exception)
        {
            var code = JobFailureDetail.Code(exception) ?? RefusalCodes.AssessUnavailable;
            if (review is not null)
            {
                review.Interrupt(code, exception.Message);
                review.FreezeReadings();
                AfterInterrupted?.Invoke(review.Ledger);
            }
            var detail = JobFailureDetail.Serialize(exception, trial: true);
            if (JobFailureDetail.Category(exception) is { } category)
                return new JobOutcome(JobStatus.Failed, category, detail);
            return new JobOutcome(JobStatus.CompletedWithAssessmentFailure, JobFailureCategory.None, detail);
        }
        finally
        {
            created?.Scratch?.Release();
            ramSnapshot?.Dispose();
            if (TrialScratchRetention.IsMarkedForDeletion(scratchRoot)) TryDeleteDirectory(scratchRoot);
            scratchLease.Release();
            try { TrialScratchRetention.PruneProject(claim.Database, workspaceKey, claim.JobId); }
            catch (Exception exception)
            {
                ReportTrialMaintenanceFailure(claim.JobId, "prune Trial copies", exception);
            }
            if (committed)
            {
                // The result is already committed, so the cleanup that followed it is added to the committed phases.
                phases.Add(TrialPhaseNames.Cleanup, TrialPhaseLog.Since(cleanupStarted) - cleanupExcluded);
                RecordCommittedPhases(claim, phases);
            }
        }
    }

    // A Baseline file never changes, so one parser build reads its grammar once.
    private static readonly ConcurrentDictionary<(string Bundle, string Parser), string> BaselineDigests = new();

    // Null, never a failed Trial, when a digest could not be read: the Apply then records no coverage and says why.
    private async Task<TrialCoverageIdentity?> CoverageIdentityAsync(string fwDataPath, BaselineRecord baseline, string? parserSha,
        string? after, CandidateRun candidate, CancellationToken cancellationToken)
    {
        if (after is null) return null;
        try
        {
            var parser = parserSha ?? ListedStemGuesses.ParserKeyFor(fwDataPath, _parserPath);
            if (!BaselineDigests.TryGetValue((baseline.Token.BundleDigest, parser), out var before))
            {
                before = await PanGlossGrammarDigest.ReadAsync(_parserPath, baseline.FwDataPath,
                    "trial-coverage-grammar-digest", cancellationToken).ConfigureAwait(false);
                if (before is null) return null;
                BaselineDigests[(baseline.Token.BundleDigest, parser)] = before;
            }
            return new TrialCoverageIdentity(before, after, parser, candidate.Scope.PerWordParserWorkLimit.Work,
                candidate.Scope.PerWordLimit is { } limit ? (int)limit.TotalMilliseconds : null)
            { Sources = candidate.Sources };
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.TraceWarning("The Baseline's grammar digest could not be read: {0}", exception.Message);
            return null;
        }
    }

    // What one attempt on a throwaway copy produces; assembled on the lane, read off it.
    private sealed record CandidatePartition(string? WritingSystemId, IReadOnlyList<string> CaseKeys,
        AssessmentScope.Words Scope, Selection Selection);

    private sealed class BorrowableCandidateScratch(DryRunScratch scratch, string grammarPath)
    {
        private readonly object _gate = new();
        private DryRunScratch? _scratch = scratch;
        private int _borrows;
        private bool _releasePending;

        public (LcmCache Cache, IDisposable? Release)? TryBorrow(string sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath)) return null;
            var full = MachineScope.FullPath(sourcePath);
            if (!string.Equals(full, grammarPath, SIL.Motif.Host.Platform.HostPaths.Comparison)) return null;
            lock (_gate)
            {
                if (_scratch is null || _releasePending) return null;
                _borrows++;
                return (_scratch.PeekCache(), new BorrowRelease(this));
            }
        }

        public void Release()
        {
            DryRunScratch? toDispose = null;
            lock (_gate)
            {
                _releasePending = true;
                if (_borrows == 0 && _scratch is not null)
                {
                    toDispose = _scratch;
                    _scratch = null;
                }
            }
            toDispose?.Dispose();
        }

        private void ReturnBorrow()
        {
            DryRunScratch? toDispose = null;
            lock (_gate)
            {
                _borrows--;
                if (_borrows == 0 && _releasePending && _scratch is not null)
                {
                    toDispose = _scratch;
                    _scratch = null;
                }
            }
            toDispose?.Dispose();
        }

        private sealed class BorrowRelease(BorrowableCandidateScratch owner) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.ReturnBorrow();
            }
        }
    }

    private sealed record CandidateRun(DryRunModel DryRun, AssessmentScope.Words Scope, Selection Selection,
        string ExportedDirectory, string GrammarPath, IReadOnlyDictionary<string, string> ProjectStandings,
        IReadOnlyList<CandidatePartition> Partitions, GdrSyncPlan? GuidePlan = null, double PrepareSeconds = 0,
        IReadOnlyList<GdrClaimScope>? GdrClaimScopes = null, CandidateRulings? Rulings = null,
        BorrowableCandidateScratch? Scratch = null, bool GrammarUnchanged = false,
        IReadOnlyList<TrialSource>? Sources = null)
    {
        public HermitCrabDrops? HermitCrabDrops { get; init; }
    }

    private static IReadOnlyList<TrialSource>? ReadSources(LcmCache? cache) => cache is null ? null :
        [.. SourceList.Read(cache).Select(entry => new TrialSource(entry.Id, entry.Kind.ToString(), entry.Status.ToString(),
            entry.Error, entry.Path))];

    // True only with no prerequisites and every Dry Run effect outside PanGloss's Snapshot.
    internal static bool IsGrammarUnchanged(DryRunModel dryRun, LcmCache? cache, bool hasPrerequisites) =>
        ParseImpactRegistry.AreEffectsOutsideGrammar(dryRun.ExpectedEffects, cache, hasPrerequisites);

    private static (Dictionary<string, Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)>> ByKind,
        Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)> Any)
        IndexUsableBaselineRows(AssessmentRecord[] baseRecords, TrialLimits? limits)
    {
        var byKind = new Dictionary<string, Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)>>(StringComparer.Ordinal);
        var any = new Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)>(StringComparer.Ordinal);
        foreach (var record in baseRecords)
        {
            if (record.Words is not { } words) continue;
            var run = record.Invocation;
            if (!byKind.TryGetValue(record.Kind, out var map))
                byKind[record.Kind] = map = new Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)>(StringComparer.Ordinal);
            foreach (var word in words)
            {
                if (!word.Outcome.TryParseStoredOutcome(out _)) continue;
                if (word.IsIncomplete || ParseEnding.Of(word.Outcome, word.Morphology).Stopped) continue;
                if (limits is not null && (run is null ||
                    !StoredParseRules.WordServes(run, limits, word.Morphology?.ElapsedMs ?? word.ElapsedMs, word.ParserWork)))
                    continue;
                var key = word.Word.Normalize(NormalizationForm.FormD);
                map.TryAdd(key, (word, run));
                any.TryAdd(key, (word, run));
            }
        }
        return (byKind, any);
    }

    private static (List<string> ToParse, HashSet<string> ReusedKeys) SplitParseNeutralPartition(
        AssessmentScope.Words scope,
        HashSet<string> canaryWords,
        Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)> anyBaselineRow)
    {
        var toParse = new List<string>();
        var toParseKeys = new HashSet<string>(StringComparer.Ordinal);
        var reusedKeys = new HashSet<string>(StringComparer.Ordinal);
        var casing = scope.Casing;

        foreach (var rawWord in scope.WordForms)
        {
            var key = rawWord.Normalize(NormalizationForm.FormD);
            var lower = casing?.LowercaseOf(key)?.Normalize(NormalizationForm.FormD);
            var mustParse = canaryWords.Contains(key) ||
                (lower is not null && canaryWords.Contains(lower)) ||
                !anyBaselineRow.ContainsKey(key) ||
                (lower is not null && !anyBaselineRow.ContainsKey(lower));
            if (mustParse)
            {
                toParse.Add(rawWord);
                toParseKeys.Add(key);
                if (lower is not null) toParseKeys.Add(lower);
            }
            else
            {
                reusedKeys.Add(key);
                if (lower is not null) reusedKeys.Add(lower);
            }
        }
        reusedKeys.ExceptWith(toParseKeys);
        return (toParse, reusedKeys);
    }

    private static (int Disagreements, HashSet<string> OffendingRunIds) FindBaselineDisagreements(
        IReadOnlyList<NewAssessmentRecord> parsed,
        Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)> anyBaselineRow)
    {
        var disagreements = 0;
        var offending = new HashSet<string>(StringComparer.Ordinal);
        var checkedWords = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in parsed)
        {
            foreach (var fresh in record.Words)
            {
                var key = fresh.Word.Normalize(NormalizationForm.FormD);
                if (!checkedWords.Add(key)) continue;
                if (!anyBaselineRow.TryGetValue(key, out var baselineEntry)) continue;
                if (!fresh.Outcome.TryParseStoredOutcome(out var freshOutcome) ||
                    freshOutcome is WordOutcome.TimedOut or WordOutcome.MemoryCapped)
                    continue;
                if (fresh.Morphology is { InvalidShape: true }) continue;
                if (baselineEntry.Row.Outcome == fresh.Outcome &&
                    ReadingsOf(baselineEntry.Row).SetEquals(ReadingsOf(fresh)))
                    continue;
                disagreements++;
                if (baselineEntry.Run is { } run) offending.Add(run.InvocationId);
            }
        }
        return (disagreements, offending);
    }

    private static HashSet<string> ReadingsOf(AssessedWord row) => (row.Morphology?.Analyses ?? [])
        .Select(analysis => string.Join('\u001e', analysis.Morphs.Select(morph =>
            string.Join('\u001f', morph.Form, morph.Msa, morph.InflType, morph.GuessedString))))
        .ToHashSet(StringComparer.Ordinal);

    private static IReadOnlyList<NewAssessmentRecord> MergeReusedRows(
        IReadOnlyList<NewAssessmentRecord> produced,
        Dictionary<string, Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)>> baselineByKind,
        Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)> anyBaselineRow,
        HashSet<string> reusedKeys)
    {
        var merged = new List<NewAssessmentRecord>(produced.Count);
        foreach (var record in produced)
        {
            var material = record.RequireWordMaterial();
            var existing = material.Rows.Select(r => r.Word.Normalize(NormalizationForm.FormD))
                .ToHashSet(StringComparer.Ordinal);
            var map = baselineByKind.TryGetValue(record.Kind, out var kindMap) ? kindMap : anyBaselineRow;
            var added = new List<AssessedWord>(material.Rows.Count + reusedKeys.Count);
            added.AddRange(material.Rows);
            foreach (var key in reusedKeys.Order(StringComparer.Ordinal))
            {
                if (existing.Contains(key)) continue;
                if (map.TryGetValue(key, out var entry) || anyBaselineRow.TryGetValue(key, out entry))
                    added.Add(entry.Row);
            }
            merged.Add(record with { Material = material with { Rows = added } });
        }
        return merged;
    }

    private static IReadOnlyList<NewAssessmentRecord> BuildReusedRecords(
        CandidatePartition partition,
        AssessmentRecord[] baseRecords,
        Dictionary<string, Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)>> baselineByKind,
        Dictionary<string, (AssessedWord Row, BatchInvocationEvidence? Run)> anyBaselineRow,
        HashSet<string> reusedKeys,
        Contract.Model.Proposal proposal,
        DryRunModel dryRun,
        AssessmentScopeConfiguration scopeConfiguration,
        string assessorName,
        BaselineToken baselineToken,
        string candidateGrammarPath)
    {
        var scopeJson = ScopeCodec.Write(new StoredScope.Trial(
            scopeConfiguration.Query, partition.Scope.WordForms, partition.Scope.Collect,
            partition.Scope.PerWordLimit, partition.Scope.PerWordParserWorkLimit));
        var scopeDigest = AssessmentMaterial.Digest(scopeJson);
        var baselineTokenJson = JsonSerializer.Serialize(baselineToken, MotifJson.CreateOptions());
        var subject = new AssessmentSubject.Words(partition.Selection, "none", "1");
        var mintedInvocationIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var grammarSha = File.Exists(candidateGrammarPath)
            ? BatchInvocationEvidence.DigestSource(candidateGrammarPath)
            : baseRecords[0].GrammarSourceSha256;
        var records = new List<NewAssessmentRecord>();
        var seenKinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var baseRecord in baseRecords)
        {
            if (!seenKinds.Add(baseRecord.Kind)) continue;
            var map = baselineByKind.TryGetValue(baseRecord.Kind, out var kindMap) ? kindMap : anyBaselineRow;
            var rows = new List<AssessedWord>(reusedKeys.Count);
            foreach (var key in reusedKeys.Order(StringComparer.Ordinal))
            {
                if (map.TryGetValue(key, out var entry) || anyBaselineRow.TryGetValue(key, out entry))
                    rows.Add(entry.Row);
            }
            BatchInvocationEvidence? invocation = null;
            if (baseRecord.Invocation is { } baseInv)
            {
                if (!mintedInvocationIds.TryGetValue(baseInv.InvocationId, out var mappedId))
                    mintedInvocationIds[baseInv.InvocationId] = mappedId = Guid.NewGuid().ToString("N");
                invocation = baseInv with
                {
                    InvocationId = mappedId,
                    SourcePath = null,
                    WordsPath = null,
                    TsvPath = null,
                    StandardErrorPath = null,
                    AnalysesPath = null,
                    AnalysesSha256 = null,
                    ImportedSnapshotPath = null,
                    ImportedSnapshotSha256 = null,
                    StoppedWordRetry = null,
                    SecondPassScreen = null,
                    TakenOver = null,
                    GrammarDigest = null,
                    GrammarDigestSemantics = null,
                    ResumedWords = 0,
                };
            }
            records.Add(new NewAssessmentRecord(
                AssessmentId: CanonicalId.Mint("assessment/").Value,
                ProposalId: proposal.ProposalId,
                ProposalIntentDigest: dryRun.IntentDigest,
                Assessor: assessorName,
                Kind: baseRecord.Kind,
                ScopeJson: scopeJson,
                ScopeDigest: scopeDigest,
                Subject: subject,
                BaselineToken: baselineTokenJson,
                OutcomeDigest: null,
                SemanticDigest: null,
                GrammarSourceSha256: grammarSha,
                ModelFingerprint: baseRecord.ModelFingerprint,
                Pipeline: baseRecord.Pipeline,
                DiagnosticCount: null,
                Material: new AssessmentRecordMaterial.Words(rows, invocation)));
        }
        return records;
    }

    private sealed record CandidateRulings(HumanJudgmentLineageProjection? Saved,
        HumanJudgmentLineageProjection? Candidate, string? Unreadable)
    {
        public CandidateRulings With(CandidateRulings after) =>
            new(Saved, after.Saved, Unreadable ?? after.Unreadable);
    }

    private static CandidateRulings ReadRulings(LcmCache? cache)
    {
        if (cache is null) return new CandidateRulings(null, null, "The Trial has no project to read rulings from.");
        try { return new CandidateRulings(JudgmentLineageResolver.Resolve(HumanJudgmentReader.Read(cache)), null, null); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new CandidateRulings(null, null, "The project's rulings could not be read: " + exception.Message);
        }
    }

    // The rows are a convenience for query forms; the Trial is already committed.
    private static void PublishQueryRows(MotifDatabase database, string jobId, QuerySnapshotStore.Stored rows)
    {
        try
        {
            using var connection = database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            QuerySnapshotStore.ReplaceIfNewer(connection, transaction, rows);
            transaction.Commit();
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or
                                              InvalidDataException)
        {
            ReportTrialMaintenanceFailure(jobId, "keep the rows query forms reads", exception);
        }
    }

    private async Task<CandidateRun> RunCandidateAsync(ClaimedJob claim, ProjectLane lane,
        Contract.Model.Proposal proposal, IReadOnlyList<FrozenProposalRevision> frozenPrerequisites,
        AssessmentScopeConfiguration scopeConfiguration,
        IReadOnlyList<string>? requestedWords, bool allWords, TrialLimits? limits, BaselineToken baselineToken,
        string baselineFwDataPath, IReadOnlyList<string>? baselineAssessmentIds,
        string scratchRoot, IReadOnlyList<ReviewParsePartition>? reviewPartitions, bool readRulings,
        CancellationToken cancellationToken)
    {
        CandidateRun? candidate = null;
        await lane.EnqueueAsync(ProjectWorkItem.CandidateExport(async (_, laneToken) =>
        {
            claim.Transition(JobStatus.Running);
            var prepareStarted = Stopwatch.GetTimestamp();
            var (appliedProposalIds, scratch) = await _openScratch(baselineFwDataPath, scratchRoot, laneToken)
                .ConfigureAwait(false);
            var transferred = false;
            try
            {
                var plan = PrerequisiteExecutionPlan.CreateFromFrozen(proposal,
                    frozenPrerequisites.Select(item => item.Validate()).ToArray(), appliedProposalIds);
                // Read on both sides of the Dry Run, while the project is open.
                var saved = readRulings ? ReadRulings(scratch?.PeekCache()) : null;
                var unreadableBefore = scratch?.PeekCache() is { } unchanged
                    ? HermitCrabUnreadableForms.Read(unchanged) : null;
                var preApplyOps = plan.Prerequisites.SelectMany(p => p.Operations).Concat(plan.Requested.Operations).ToArray();
                var preApplyImpact = ParseImpactRegistry.ClassifyBatch(
                    preApplyOps, scratch?.PeekCache(), hasPrerequisites: plan.Prerequisites.Count > 0);
                var stratumBefore = preApplyImpact.HasStratumGuardedName && scratch?.PeekCache() is { } beforeStratum
                    ? StratumNames.Capture(beforeStratum) : null;
                var dryRun = await _runDryRun(scratch, plan, laneToken).ConfigureAwait(false);
                var rulings = saved is null ? null : saved.With(ReadRulings(scratch?.PeekCache()));
                if (!claim.Job.DryRunPublished)
                    claim.PublishDryRun(SIL.Motif.Model.DryRun.PublishedDryRunCodec.WritePublished(dryRun));
                else
                    VerifyReclaimedDryRun(claim, dryRun, baselineToken, baselineAssessmentIds);

                var cache = scratch?.PeekCache();
                // The parser is asked about the same NFD spelling an Assess asks about, and a Selection stores.
                IEnumerable<string> chosen = requestedWords is not null
                    ? requestedWords
                    : cache is null ? [] : WordQueryResolver.Resolve(
                        allWords ? WordQueryResolver.AllWordformsQueryText : scopeConfiguration.Query, cache);
                var words = chosen.Select(word => word.Normalize(NormalizationForm.FormD))
                    .Distinct(StringComparer.Ordinal).ToArray();
                var scope = new AssessmentScope.Words(words, ParseCollect(scopeConfiguration.Collect),
                    limits is { } selectedLimits ? selectedLimits.PerWordLimit : scopeConfiguration.PerWordLimit,
                    limits?.PerWordParserWorkLimit ?? scopeConfiguration.PerWordParserWorkLimit)
                    { Casing = cache is null ? null : LowercasePass.ForCache(cache), SecondPass = limits?.SecondPass };
                var partitions = reviewPartitions is null || reviewPartitions.Count == 0
                    ? [new CandidatePartition(null, [], scope, Selection.Create(scopeConfiguration.Name, words))]
                    : reviewPartitions.Select(partition =>
                    {
                        var partitionScope = new AssessmentScope.Words(partition.Words, scope.Collect,
                            scope.PerWordLimit, scope.PerWordParserWorkLimit)
                        {
                            Casing = cache is null ? null : LowercasePass.ForCache(cache, partition.WritingSystemId),
                            SecondPass = scope.SecondPass,
                        };
                        return new CandidatePartition(partition.WritingSystemId, partition.CaseKeys,
                            partitionScope, Selection.Create(scopeConfiguration.Name, partition.Words));
                    }).ToArray();
                var projectStandings = ReadProjectStandings(cache,
                    partitions.SelectMany(partition => partition.Scope.ParsedWords).Distinct(StringComparer.Ordinal).ToArray());
                var exportedDirectory = await _prepareForAssessment(cache, laneToken).ConfigureAwait(false);
                var grammarPath = MachineScope.FullPath(cache?.ProjectId.Path
                    ?? throw new InvalidOperationException("A Trial requires a scratch project for grammar health."));
                var heldScratch = scratch is not null ? new BorrowableCandidateScratch(scratch, grammarPath) : null;
                if (heldScratch is not null) transferred = true;
                candidate = new CandidateRun(dryRun, scope, Selection.Create(scopeConfiguration.Name, words),
                    exportedDirectory, grammarPath,
                    projectStandings, partitions, ReadGuidePlan(claim.JobId, claim.Database, cache, plan),
                    GdrClaimScopes: GdrClaimScopesAdvisory(claim.JobId, cache), Rulings: rulings, Sources: ReadSources(cache),
                    Scratch: heldScratch,
                    GrammarUnchanged: preApplyImpact.AllParseNeutral &&
                        ParseImpactRegistry.IsUnchangedAfterApply(preApplyImpact, dryRun.ExpectedEffects, stratumBefore, cache));
                if (cache is not null && unreadableBefore is not null)
                    candidate = candidate with
                    {
                        HermitCrabDrops = HermitCrabUnreadableForms.Compare(unreadableBefore,
                            HermitCrabUnreadableForms.Read(cache)),
                    };
                candidate = candidate with { PrepareSeconds = TrialPhaseLog.Since(prepareStarted) };
            }
            finally
            {
                if (!transferred) scratch?.Dispose();
            }
        }), cancellationToken).ConfigureAwait(false);

        // The lane either runs the work item to completion or rethrows, so this is set by here.
        return candidate ?? throw new InvalidOperationException("The lane produced no candidate.");
    }

    private static void VerifyReclaimedDryRun(ClaimedJob claim, DryRunModel dryRun,
        BaselineToken currentBaseline, IReadOnlyList<string>? baselineAssessmentIds)
    {
        if (claim.Job.DryRunJson is not { } publishedJson)
            throw new InvalidDataException("The reclaimed Trial has a published Dry Run flag without Dry Run JSON.");
        SIL.Motif.Model.DryRun.PublishedDryRunCodec.VerifyReconstructed(publishedJson, dryRun);
        if (baselineAssessmentIds is not { Count: > 0 }) return;
        var assessments = new AssessmentRepository(claim.Database);
        var bindings = new BeforeAssessmentBindingRepository(claim.Database);
        foreach (var id in baselineAssessmentIds)
        {
            var header = assessments.GetHeader(id);
            if (header is null || !bindings.MatchesBaseline(header, currentBaseline))
                throw new InvalidDataException(
                    $"The current Baseline changed after Dry Run publication; Baseline Assessment '{id}' no longer matches it.");
        }
    }

    // Read while the candidate project is open; its examples are judged once the candidate is parsed.
    private static GdrSyncPlan? ReadGuidePlan(string jobId, MotifDatabase database, LcmCache? cache,
        PrerequisiteExecutionPlan plan)
    {
        if (cache is null) return null;
        try
        {
            var pending = plan.Prerequisites.Append(plan.Requested)
                .Select(item => new GdrStaleSectionAdvice.PendingProposal(item.ProposalId.Value, item.Operations))
                .ToArray();
            return GdrSyncChecker.ReadFull(cache, database, pending);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportTrialMaintenanceFailure(jobId, "run the advisory Guide check", exception);
            return null;
        }
    }

    private static IReadOnlyList<GdrClaimScope>? GdrClaimScopesAdvisory(string jobId, LcmCache? cache)
    {
        if (cache is null) return null;
        try { return GdrClaimTouches.Scopes(GdrSyncChecker.ReadClaimBlocks(cache)); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportTrialMaintenanceFailure(jobId, "read the Guide's claims", exception);
            return null;
        }
    }

    // ADR 0005: advisory only, so a failed check is logged and leaves the report without it.
    internal static GdrCheckResponse? GdrSyncAdvisory(string jobId, Func<GdrCheckResponse?> check)
    {
        try { return check(); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportTrialMaintenanceFailure(jobId, "run the advisory Guide check", exception);
            return null;
        }
    }

    private IReadOnlyList<NewAssessmentRecord> PrepareAll(IReadOnlyList<ProducedAssessment> produced,
        Contract.Model.Proposal proposal,
        DryRunModel dryRun, Selection selection, AssessmentScope.Words scope,
        AssessmentScopeConfiguration scopeConfiguration, string assessorName, BaselineToken baselineToken,
        IReadOnlyDictionary<string, string> projectStandings)
    {
        // The query is what the scope was told to do; the words are only what it resolved to on this run.
        var scopeJson = ScopeCodec.Write(new StoredScope.Trial(
            scopeConfiguration.Query, scope.WordForms, scope.Collect, scope.PerWordLimit, scope.PerWordParserWorkLimit));
        var scopeDigest = AssessmentMaterial.Digest(scopeJson);
        var baselineTokenJson = JsonSerializer.Serialize(baselineToken, MotifJson.CreateOptions());

        var records = new List<NewAssessmentRecord>();
        var rowsByRaw = new Dictionary<AssessmentRaw, IReadOnlyList<AssessedWord>>(ReferenceEqualityComparer.Instance);
        foreach (var item in produced)
        {
            var assessmentId = CanonicalId.Mint("assessment/").Value;
            if (!rowsByRaw.TryGetValue(item.Raw, out var rows))
            {
                var sourceRows = AssessmentMaterial.From(item.Raw);
                var standingRows = new AssessedWord[sourceRows.Count];
                for (var i = 0; i < sourceRows.Count; i++)
                {
                    var word = sourceRows[i];
                    standingRows[i] = projectStandings.TryGetValue(
                        word.Word.Normalize(System.Text.NormalizationForm.FormD), out var standing)
                        ? word with { ProjectStanding = standing }
                        : word;
                }
                rows = standingRows;
                rowsByRaw[item.Raw] = rows;
            }
            records.Add(AssessmentMaterial.ToWordRecord(item, assessmentId, proposal.ProposalId,
                dryRun.IntentDigest, assessorName, scopeJson, scopeDigest, baselineTokenJson,
                new AssessmentSubject.Words(selection, "none", "1"), rows));
        }
        return records;
    }

    private IReadOnlyList<AssessmentRecord> BaselineHeadersForPartition(TrialJobInput input, CandidatePartition partition)
    {
        if (_assessments is not AssessmentRepository repo) return [];
        IReadOnlyList<string>? ids = null;
        if (input.ReviewBaselines is { Count: > 0 } baselines)
        {
            var match = baselines.FirstOrDefault(b => string.Equals(b.WritingSystemId, partition.WritingSystemId, StringComparison.Ordinal));
            if (match is not null) ids = match.AssessmentIds;
            else if (partition.WritingSystemId is null && baselines.Count == 1) ids = baselines[0].AssessmentIds;
        }
        ids ??= input.BaselineAssessmentIds;
        if (ids is null || ids.Count == 0) return [];
        var headers = new List<AssessmentRecord>(ids.Count);
        foreach (var id in ids)
        {
            if (repo.GetHeader(id) is { Subject: AssessmentSubject.Words } header)
                headers.Add(header);
        }
        return headers;
    }

    private AssessmentRecord[] LoadDistinctWordSetRecords(IReadOnlyList<string> assessmentIds)
    {
        if (assessmentIds.Count == 0) return [];
        if (_assessments is not AssessmentRepository repo)
            return assessmentIds.Select(id => _assessments.Get(id)).ToArray();

        var records = new AssessmentRecord[assessmentIds.Count];
        var byOwner = new Dictionary<string, AssessmentRecord>(StringComparer.Ordinal);
        for (var i = 0; i < assessmentIds.Count; i++)
        {
            var id = assessmentIds[i];
            var owner = repo.WordSetOwnerOf(id);
            if (byOwner.TryGetValue(owner, out var shared))
            {
                var header = repo.GetHeader(id) ?? throw new KeyNotFoundException($"Assessment '{id}' was not found.");
                var details = shared.Details is AssessmentRecordDetails.Words words
                    ? new AssessmentRecordDetails.Words(words.Rows, header.Invocation)
                    : shared.Details;
                records[i] = header with { Details = details };
            }
            else
            {
                var loaded = repo.GetForTrialBefore(id);
                byOwner[owner] = loaded;
                records[i] = loaded;
            }
        }
        return records;
    }

    private static IEnumerable<AssessedWord> DistinctWords(IEnumerable<AssessmentRecord> records)
    {
        var seen = new HashSet<IReadOnlyList<AssessedWord>>(ReferenceEqualityComparer.Instance);
        var lists = new List<IReadOnlyList<AssessedWord>>();
        foreach (var record in records)
            if (record.Words is { } words && seen.Add(words)) lists.Add(words);
        return lists.Count == 1 ? lists[0] : lists.SelectMany(list => list);
    }

    private static IEnumerable<AssessedWord> DistinctWords(IReadOnlyList<NewAssessmentRecord> records)
    {
        var seen = new HashSet<IReadOnlyList<AssessedWord>>(ReferenceEqualityComparer.Instance);
        var lists = new List<IReadOnlyList<AssessedWord>>();
        foreach (var record in records)
            if (seen.Add(record.Words)) lists.Add(record.Words);
        return lists.Count == 1 ? lists[0] : lists.SelectMany(list => list);
    }

    private static void RecordCommittedPhases(ClaimedJob claim, TrialPhaseLog phases)
    {
        try
        {
            new JobRepository(claim.Database).AppendCompletedTrialPhases(claim.JobId,
                JsonSerializer.Serialize(phases.Snapshot(), MotifJson.CreateOptions()));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportTrialMaintenanceFailure(claim.JobId, "record Trial cleanup time", exception);
        }
    }

    private static void ReportTrialMaintenanceFailure(string jobId, string action, Exception exception)
    {
        try { InvocationOutput.Notice(NoticeKinds.Warning, $"warning: Trial '{jobId}' could not {action}: {exception}"); }
        catch (Exception) { }
    }

    internal const string NoSnapshotWarning = "Reuse is off: the grammar check left no grammar snapshot, " +
        "so running this Trial again would parse all words again.";

    private static void ReportRerunParsesAll()
    {
        try { InvocationOutput.Notice(NoticeKinds.Warning, "warning: " + NoSnapshotWarning); }
        catch (Exception) { }
    }

    private static void ReleaseSettledTrialParseLease(SIL.Motif.Host.Store.ProjectParseLease parseLease,
        string jobId)
    {
        try { parseLease.Dispose(); }
        catch (Exception exception)
        {
            ReportTrialMaintenanceFailure(jobId, "release project parse admission", exception);
        }
    }

    private static IReadOnlyDictionary<string, string> ReadProjectStandings(LcmCache? cache,
        IReadOnlyList<string> words)
    {
        if (cache is null) throw new InvalidOperationException("A Trial requires its scratch project to be open.");
        var approved = ApprovedMorphologyReader.Read(cache);
        var candidates = ApprovedMorphologyReader.ReadCandidates(cache);
        var rejected = ApprovedMorphologyReader.ReadDisapproved(cache);
        var incorrect = ApprovedMorphologyReader.ReadIncorrectSpellings(cache)
            .Select(word => word.Normalize(System.Text.NormalizationForm.FormD)).ToHashSet(StringComparer.Ordinal);
        return words.Select(word => word.Normalize(System.Text.NormalizationForm.FormD))
            .Distinct(StringComparer.Ordinal).ToDictionary(word => word,
            word => incorrect.Contains(word)
                ? ProjectStanding.IncorrectSpelling
                : approved.GetValueOrDefault(word)?.Count > 0
                    ? ProjectStanding.Approved
                    : candidates.GetValueOrDefault(word)?.Count > 0
                        ? ProjectStanding.Candidate
                        : rejected.GetValueOrDefault(word)?.Count > 0
                            ? ProjectStanding.Rejected
                            : ProjectStanding.NotPresent,
            StringComparer.Ordinal);
    }

    private static AssessmentScopeConfiguration ResolveScope(ProjectConfiguration configuration, string? requestedName)
    {
        if (requestedName is not null)
        {
            foreach (var candidate in configuration.Scopes)
            {
                if (string.Equals(candidate.Name, requestedName, StringComparison.Ordinal)) return candidate;
            }
            throw new InvalidOperationException($"No Assessment scope named '{requestedName}' is declared.");
        }

        foreach (var candidate in configuration.Scopes)
        {
            if (string.Equals(candidate.Name, AssessmentScopeConfiguration.DefaultName, StringComparison.Ordinal))
                return candidate;
        }
        return configuration.Scopes[0];
    }

    private static IReadOnlyList<AssessmentKind> ParseCollect(IReadOnlyList<string> collect)
    {
        if (collect.Count == 0) return Array.Empty<AssessmentKind>();
        var kinds = new List<AssessmentKind>(collect.Count);
        foreach (var name in collect)
        {
            if (!Enum.TryParse<AssessmentKind>(name, ignoreCase: true, out var kind))
                throw new InvalidOperationException($"'{name}' does not name a known Assessment kind.");
            kinds.Add(kind);
        }
        return kinds;
    }

    private static string AllocateScratchRoot(string jobId, string workspaceKey)
    {
        var path = TrialScratchPath.ForJob(jobId);
        TryDeleteDirectory(path);
        Directory.CreateDirectory(path);
        TrialScratchPath.Claim(path, workspaceKey);
        return path;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Best effort: a leaked temp directory must not fail a Trial that already succeeded or already failed.
    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static TrialCompletion? TryParseCompletionReview(string resultJson)
    {
        try { return JsonSerializer.Deserialize<TrialCompletion>(resultJson, MotifJson.CreateOptions()); }
        catch (JsonException) { return null; }
    }

    internal sealed record TrialCompletion(
        [property: JsonPropertyName("baselineToken")] BaselineToken BaselineToken,
        [property: JsonPropertyName("assessmentIds")] IReadOnlyList<string> AssessmentIds,
        [property: JsonPropertyName("allWords")] bool AllWords,
        [property: JsonPropertyName("grammarCheckWarning")] string? GrammarCheckWarning = null,
        [property: JsonPropertyName("droppedGrammar")] DroppedGrammar? DroppedGrammar = null,
        [property: JsonPropertyName("reviewAfter"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<ReviewAfterPartition>? ReviewAfter = null,
        [property: JsonPropertyName("reviewCounterSemantics"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? ReviewCounterSemantics = null)
    {
        [JsonPropertyName("phases"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<TrialPhase>? Phases { get; init; }
        [JsonPropertyName("hermitCrabDrops"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public HermitCrabDrops? HermitCrabDrops { get; init; }
        [JsonPropertyName("takenOver"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TrialTakenOver? TakenOver { get; init; }
        /// <summary>The builds of the process that made this Trial, which Apply compares with its own.</summary>
        [JsonPropertyName("build"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TrialBuild? Build { get; init; }
        [JsonPropertyName("reviewBeforeWarnings"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<GrammarWarning>? ReviewBeforeWarnings { get; init; }
        [JsonPropertyName("reviewAfterWarnings"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<GrammarWarning>? ReviewAfterWarnings { get; init; }
        [JsonPropertyName("reviewCandidateFileDigest"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReviewCandidateFileDigest { get; init; }
        [JsonPropertyName("reviewShadowedAlternates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ShadowedAlternatesReport? ReviewShadowedAlternates { get; init; }
        [JsonPropertyName("reviewGdrSync"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public GdrCheckResponse? ReviewGdrSync { get; init; }
        [JsonPropertyName("reviewGdrClaimScopes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<GdrClaimScope>? ReviewGdrClaimScopes { get; init; }
        [JsonPropertyName("reviewEntryMerges"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<Contract.Review.EntryMergeStep>? ReviewEntryMerges { get; init; }
        [JsonPropertyName("reviewAfterReuse"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SideReuseCounts? ReviewAfterReuse { get; init; }
        /// <summary>What the Trial measured under; null when a grammar digest could not be read.</summary>
        [JsonPropertyName("coverage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TrialCoverageIdentity? Coverage { get; init; }
        [JsonPropertyName("parsimony"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TrialParsimony? Parsimony { get; init; }
        [JsonPropertyName("candidateGuessRootsOff"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? CandidateGuessRootsOff { get; init; }
        [JsonPropertyName("affectedAudit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TrialAffectedAudit? AffectedAudit { get; init; }
    }
}
