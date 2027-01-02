using SIL.Motif.Host.Baselines;
using SIL.Motif.Host;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Texts;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Timing;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Commands.Assess;

/// <summary>
/// Measures the current Baseline synchronously (design decision 4): ensures a Baseline of the saved project exists, composes a
/// Selection from whichever of the four agreed sources were asked for, runs the Assessor over it through the
/// PanGloss batch invocation, records every produced Assessment, and summarises the run.
/// </summary>
/// <remarks>
/// <para>
/// This command never wakes the durable job runner — it captures, measures, and returns within one call,
/// the same synchronous shape <see cref="BaselineCaptureCommand"/> already established. It prepares the full
/// response before recording and checks cancellation inside the transaction, so cancellation before commit
/// leaves no retained invocation or member Assessment behind.
/// </para>
/// <para>
/// Shares its interpretation of <c>ProducedAssessment</c> with <c>TrialJobHandler</c> through
/// <see cref="AssessmentMaterial"/> rather than forking it: two independent readings of the same raw shape
/// could silently drift apart.
/// </para>
/// </remarks>
public static partial class AssessCommand
{
    internal static readonly AsyncLocal<CancellationToken?> BudgetStopForTests = new();
    internal static readonly AsyncLocal<TimeSpan?> BudgetDurationForTests = new();

    // assess has no configured query text; SelectionComposer already resolved the words themselves.
    private const string ScopeQuery = "assess";

    private const string TokeniserName = "none";
    private const string TokeniserVersion = "1";

    /// <summary>Measures the project, resolving the managed root the real installation uses.</summary>
    public static CommandOutcome<AssessCommandResponse> Assess(
        AssessRequest request, Action<AssessmentProgress>? onProgress = null,
        CancellationToken cancellationToken = default) =>
        Assess(request, RunnerOptions.ResolveRoot(), onProgress, cancellationToken);

    /// <summary>
    /// Measures the project under an explicitly supplied managed root, with the parser the environment
    /// locates. The CLI calls the overload without a root; the window calls the one that also takes the
    /// parser; this one lets a test supply its own disposable root.
    /// </summary>
    public static CommandOutcome<AssessCommandResponse> Assess(
        AssessRequest request, string managedRoot, Action<AssessmentProgress>? onProgress = null,
        CancellationToken cancellationToken = default) =>
        Assess(request, managedRoot, PanGlossExecutable.TryLocate(), onProgress, cancellationToken);

    /// <summary>Measures a project under an explicit managed root with an explicitly selected parser.</summary>
    /// <param name="request">The project and Selection to measure.</param>
    /// <param name="managedRoot">The root holding this project's managed workspace.</param>
    /// <param name="parserPath">The parser to run, or <see langword="null"/> when none is available.</param>
    /// <param name="onProgress">Receives Assessment progress, when supplied.</param>
    /// <param name="cancellationToken">Cancels the measurement.</param>
    public static CommandOutcome<AssessCommandResponse> Assess(
        AssessRequest request, string managedRoot, string? parserPath,
        Action<AssessmentProgress>? onProgress, CancellationToken cancellationToken)
        => AssessWithLimits(request, managedRoot, parserPath, onProgress, cancellationToken, null);

    internal static CommandOutcome<AssessCommandResponse> AssessWithLimits(
        AssessRequest request, string managedRoot, string? parserPath,
        Action<AssessmentProgress>? onProgress, CancellationToken cancellationToken, TrialLimits? limits, bool recordBudgetStop = true,
        ProjectParseLease? admission = null, bool reuseBefore = false, string? writingSystemId = null,
        Action<IReadOnlyList<ParseWordEvidence>>? onPartial = null, IReadOnlyCollection<string>? alsoProtect = null,
        Action<IReadOnlyList<string>, string?>? onDispatched = null,
        bool requireExplicitRefresh = false, bool includeWordRows = true, BaselineRowRepairRun? repair = null,
        bool followScopeCollect = false)
    {
        if (request.NoStore)
        {
            var scratchRoot = MachineScope.UniqueScratch("motif-assess-no-store-");
            try
            {
                using var noStoreSetting = ListedStemGuesses.Hold(request.ProjectPath);
                using var noStoreInvoker = new PanGlossInvoker(parserPath).ForProject(request.ProjectPath);
                var noStoreAssessor = new LazyPanGlossAssessor(() => new PanGlossAssessor(
                    new EphemeralAssessorPaths(Path.Combine(scratchRoot, "runs")),
                    noStoreInvoker, _ => { }, retainArtifacts: false),
                    onPartial, onDispatched);
                return RunNoStore(request, noStoreAssessor, noStoreInvoker, onProgress, cancellationToken,
                    limits, writingSystemId, parserPath, includeWordRows, followScopeCollect, scratchRoot);
            }
            finally
            {
                TryDeleteScratch(scratchRoot);
            }
        }
        var ownership = WorkspaceOwnership.Bootstrap(managedRoot);
        using var setting = ListedStemGuesses.Hold(request.ProjectPath);
        using var invoker = new PanGlossInvoker(parserPath).ForProject(request.ProjectPath);
        var assessor = new LazyPanGlossAssessor(() => new PanGlossAssessor(
            new AssessmentRunStore(ownership, Path.ChangeExtension(MachineScope.FullPath(request.ProjectPath), ".motif.db"),
                line => ProjectDiagnosticLog.AppendLine(request.ProjectPath, line)),
            invoker, line => ProjectDiagnosticLog.AppendLine(request.ProjectPath, line)),
            onPartial, onDispatched);
        return RunCore(request, managedRoot, assessor, invoker, onProgress, cancellationToken, admission, limits, recordBudgetStop,
            reuseBefore ? parserPath : null, writingSystemId, alsoProtect, onDispatched, requireExplicitRefresh, parserPath,
            includeWordRows, repair, followScopeCollect);
    }

    /// <summary>
    /// Measures the project against explicitly supplied collaborators — a fake Assessor and a fake invoker
    /// stand in for a real PanGloss in tests. The project store admits one parse; the invoker provides
    /// machine admission and process containment.
    /// </summary>
    internal static CommandOutcome<AssessCommandResponse> Run(
        AssessRequest request, string managedRoot, IAssessor assessor, IPanGlossInvoker invoker,
        Action<AssessmentProgress>? onProgress, CancellationToken cancellationToken,
        bool includeWordRows = true) =>
        RunCore(request, managedRoot, assessor, invoker, onProgress, cancellationToken, null, includeWordRows: includeWordRows);

    /// <summary>Measures within a caller-owned admission for this project, shared with its later parsing.</summary>
    internal static CommandOutcome<AssessCommandResponse> RunAdmitted(
        AssessRequest request, string managedRoot, IAssessor assessor, IPanGlossInvoker invoker,
        Action<AssessmentProgress>? onProgress, CancellationToken cancellationToken, ProjectParseLease admission,
        string? limitParserPath = null, bool includeWordRows = true)
    {
        ArgumentNullException.ThrowIfNull(admission);
        return RunCore(request, managedRoot, assessor, invoker, onProgress, cancellationToken, admission,
            limitParserPath: limitParserPath, includeWordRows: includeWordRows);
    }

    private static CommandOutcome<AssessCommandResponse> RunCore(
        AssessRequest request, string managedRoot, IAssessor assessor, IPanGlossInvoker invoker,
        Action<AssessmentProgress>? onProgress, CancellationToken cancellationToken, ProjectParseLease? admission,
        TrialLimits? frozenLimits = null, bool recordBudgetStop = true, string? reuseParserPath = null, string? writingSystemId = null,
        IReadOnlyCollection<string>? alsoProtect = null, Action<IReadOnlyList<string>, string?>? onDispatched = null,
        bool requireExplicitRefresh = false, string? limitParserPath = null, bool includeWordRows = true, BaselineRowRepairRun? repair = null,
        bool followScopeCollect = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return RunMeasured(request, managedRoot, assessor, invoker, onProgress, cancellationToken, admission,
                frozenLimits, recordBudgetStop, reuseParserPath, writingSystemId, alsoProtect, onDispatched, requireExplicitRefresh,
                limitParserPath, includeWordRows, repair, followScopeCollect);
        }
        // Memory pressure is no corruption: nothing was saved, and a cheaper run is the cure.
        catch (OutOfMemoryException exception)
        {
            return CommandOutcome<AssessCommandResponse>.Refused(
                AssessOutOfMemoryRefusal.From(request.ProjectPath, request.Selection?.Words.Count, exception));
        }
    }

    private static CommandOutcome<AssessCommandResponse> RunMeasured(
        AssessRequest request, string managedRoot, IAssessor assessor, IPanGlossInvoker invoker,
        Action<AssessmentProgress>? onProgress, CancellationToken cancellationToken, ProjectParseLease? admission,
        TrialLimits? frozenLimits, bool recordBudgetStop, string? reuseParserPath, string? writingSystemId,
        IReadOnlyCollection<string>? alsoProtect, Action<IReadOnlyList<string>, string?>? onDispatched,
        bool requireExplicitRefresh, string? limitParserPath, bool includeWordRows, BaselineRowRepairRun? repair,
        bool followScopeCollect)
    {
        ArgumentNullException.ThrowIfNull(assessor);
        ArgumentNullException.ThrowIfNull(invoker);
        if (request.NoStore)
            return RunNoStore(request, assessor, invoker, onProgress, cancellationToken,
                frozenLimits, writingSystemId, limitParserPath, includeWordRows, followScopeCollect, scratchRoot: null);
        var clock = TimingLanes.Current.Clock;
        var started = clock.GetTimestamp();
        long? waitedMs = null;

        string? noSecondPass = null;
        var outcome = ProjectStoreCommand.Run(request.ProjectPath, ResolveProductVersion(), (database, project) =>
        {
            if (cancellationToken.IsCancellationRequested)
                return CommandOutcome<AssessCommandResponse>.Refused(Cancelled(request.ProjectPath));
            using var slotLabel = PanGlossSlotWait.BeginUnlessLabelled("assess", project.FullFwDataPath);
            ProjectParseLease? parseLease = null;
            if (admission is null)
            {
                var (lease, waited, refusal) = Contention.AwaitQueuedParseLease(
                    database,
                    () => onProgress?.Invoke(new AssessmentProgress(AssessmentStage.Capturing, 0, null,
                        "Another parse is running for this project; waiting for it to finish...")),
                    () => Cancelled(request.ProjectPath),
                    cancellationToken);
                if (refusal is not null) return CommandOutcome<AssessCommandResponse>.Refused(refusal);
                parseLease = lease;
                if (waited is not null)
                {
                    waitedMs = waited;
                    // The time limit counts the parse, not the wait.
                    started = clock.GetTimestamp();
                }
            }
            using var leaseHold = parseLease;
            PendingReleaseFinisher.Finish(database, project, admission ?? parseLease!, managedRoot, cancellationToken);
            if (request.PerWordLimitMs is <= 0)
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    "assess.invalid-limit", FailureReason.InvalidArgument, "A per-word time limit must be positive."));
            if (request.Collect is { Count: 0 })
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    "assess.collect-empty", FailureReason.InvalidArgument,
                    "Name at least one collector, or leave collect unset for the default."));
            if (invoker.ExecutableMissing)
            {
                var refusal = cancellationToken.IsCancellationRequested ? Cancelled(request.ProjectPath)
                    : ParserUnavailable(request.ProjectPath, PanGlossExecutable.NotFoundMessage, executableMissing: true);
                var current = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
                if (current is not null && refusal.Reason != FailureReason.Cancelled)
                    new ParserRefusalRepository(database).Save(current.Token, refusal);
                return CommandOutcome<AssessCommandResponse>.Refused(refusal);
            }
            AssessmentScopeConfiguration configured;
            ProjectConfiguration projectConfiguration;
            try
            {
                // The project's declared default scope sets the kinds and limits a run is held to, as `config show` reports.
                projectConfiguration = new ProjectConfigurationReader().Read(project);
                var scopes = projectConfiguration.Scopes;
                configured = scopes.FirstOrDefault(declared => declared.Name == AssessmentScopeConfiguration.DefaultName)
                    ?? scopes[0];
            }
            catch (ProjectConfigurationException exception)
            {
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    "config.invalid", FailureReason.Refused, exception.Message,
                    new Dictionary<string, string> { ["configPath"] = ProjectConfigurationReader.PathFor(project) }));
            }
            MaxWordsLimit maxWords;
            if (request.MaxWords is not null)
            {
                try { maxWords = MaxWordsLimit.Parse(request.MaxWords); }
                catch (Exception exception) when (exception is FormatException or ArgumentException)
                {
                    return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                        RefusalCodes.AssessInvalidLimit, FailureReason.InvalidArgument,
                        $"--max-words must be a positive whole number or 'all', not '{request.MaxWords}'."));
                }
            }
            else
            {
                maxWords = projectConfiguration.EffectiveMaxWords;
            }

            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var baselines = new BaselineRepository(database);
            var assessments = new AssessmentRepository(database);
            var retainedInvocations = new RetainedInvocationRepository(database);
            var namedSelections = new NamedSelectionRepository(database);
            var defaultLimits = namedSelections.GetDefault()?.Limits is { } savedDefault
                ? SelectionLimitPolicy.FollowingProject(savedDefault, configured.PerWordParserWorkLimit) : null;
            var seconds = request.BudgetSeconds ?? defaultLimits?.AssessBudgetSeconds ?? SelectionParsingLimits.DefaultAssessBudgetSeconds;
            if (seconds is < 60 or > 4294967)
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    RefusalCodes.AssessInvalidLimit, FailureReason.InvalidArgument,
                    "The Assessment time limit must be between 60 and 4294967 seconds."));
            var limit = BudgetDurationForTests.Value ?? TimeSpan.FromSeconds(seconds);
            using var budget = new PausableBudget(limit, clock.GetElapsedTime(started));
            using var slotWaitBudget = PanGlossSlotWait.ObserveAdmissionWaits(budget.ObserveAdmissionWait);
            using var forcedBudget = BudgetStopForTests.Value?.Register(budget.Cancel);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            var callerToken = cancellationToken;
            long? parsingStarted = null;
            var parsingStartedWait = TimeSpan.Zero;
            cancellationToken = linked.Token;
            var done = 0;
            var total = request.Selection?.Words.Count ?? 0;
            var hasSecondPass = frozenLimits?.SecondPass is not null;
            // Words the second pass has yet to finish, once it runs; the first pass's counts are complete by then.
            var secondPassLeft = -1;
            var originalProgress = onProgress;
            onProgress = progress =>
            {
                if (progress.Stage == AssessmentStage.Parsing && Volatile.Read(ref secondPassLeft) < 0)
                {
                    Interlocked.Exchange(ref done, progress.Completed);
                    if (progress.Total is { } count) Interlocked.Exchange(ref total, count);
                }
                originalProgress?.Invoke(progress);
            };
            Refusal Stop()
            {
                if (callerToken.IsCancellationRequested || !budget.IsCancellationRequested)
                    return Cancelled(request.ProjectPath);
                var left = Volatile.Read(ref secondPassLeft);
                var completed = left < 0 ? Volatile.Read(ref done) : Math.Max(0, Volatile.Read(ref total) - left);
                var unfinished = Math.Max(0, Volatile.Read(ref total) - completed);
                TimeSpan? activeParsing = null;
                if (parsingStarted is { } parserStart)
                {
                    var waitDuringParse = budget.WaitElapsed - parsingStartedWait;
                    var active = clock.GetElapsedTime(parserStart) - (waitDuringParse > TimeSpan.Zero ? waitDuringParse : TimeSpan.Zero);
                    activeParsing = active > TimeSpan.Zero ? active : TimeSpan.Zero;
                }
                // Only a Trial runs without recording its own stop, and only a Trial's message names the next limit.
                var message = recordBudgetStop
                    ? $"Parsing stopped at the time limit: {completed} words done, {unfinished} not done. No Assessment was saved."
                    : TimeLimitStop.Message(limit, completed, Volatile.Read(ref total),
                        activeParsing,
                        pastFirstPass: left >= 0, hasSecondPass);
                var jobId = CanonicalId.Mint("job/").Value;
                var resultJson = JsonSerializer.Serialize(new
                {
                    code = RefusalCodes.AssessmentStoppedByBudget, message, wordsDone = completed, wordsNotDone = unfinished,
                });
                if (recordBudgetStop)
                    new JobRepository(database).RecordBudgetStop(jobId, workspaceKey, "assess", "{}", resultJson,
                        JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
                return new Refusal(RefusalCodes.AssessmentStoppedByBudget, FailureReason.StoppedByBudget, message,
                    new Dictionary<string, string> { ["jobId"] = jobId, ["wordsDone"] = completed.ToString(), ["wordsNotDone"] = unfinished.ToString() });
            }

            onProgress?.Invoke(new AssessmentProgress(
                AssessmentStage.Capturing, 0, null, "Ensuring a current Baseline exists..."));
            var baselineOutcome = repair is null
                ? EnsureBaseline(request.ProjectPath, managedRoot, project, workspaceKey, baselines,
                    requireExplicitRefresh, request.NoBackground)
                : repair.ScreenedBaseline(project, baselines.GetCurrentPublished(workspaceKey));
            if (!baselineOutcome.Succeeded)
                return CommandOutcome<AssessCommandResponse>.Refused(baselineOutcome.Refusal!);
            var baseline = baselineOutcome.Value!;

            SelectionRequest selectionRequest;
            string? namedSelection = null;
            if (request.Selection is null)
            {
                var saved = namedSelections.GetDefault();
                if (saved is null)
                    return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                        "selection.default-missing", FailureReason.Refused,
                        WordPopulation.NoDefaultSelectionMessage(
                            "`--all-wordforms` for the wordform inventory, `--texts <guid,...>` or `--words <file>`")));
                namedSelection = saved.Name;
                // A saved limit equal to the default counts as unset, so the project's [parser] work-limit applies.
                defaultLimits = SelectionLimitPolicy.FollowingProject(saved.Limits, configured.PerWordParserWorkLimit);
                selectionRequest = new SelectionRequest(false, saved.TextIds, saved.AddedWords, false, null,
                    PerWordParserWorkLimit: defaultLimits.PerWordParserWorkLimit, ExcludedTextIds: saved.ExcludedTextIds);
            }
            else
            {
                selectionRequest = request.Selection;
            }

            onProgress?.Invoke(new AssessmentProgress(
                AssessmentStage.SelectingWords, 0, null, "Composing the Selection..."));
            SelectionComposition composition;
            // One copy of the Baseline serves both the Selection and the naming, and is released when the run ends.
            using var baselineReader = BaselineReadScope.Open(baseline.FwDataPath);
            {
                var cache = baselineReader.Cache;
                var composed = SelectionComposer.Compose(
                    cache, selectionRequest, assessments, JsonSerializer.Serialize(baseline.Token, MotifJson.CreateOptions()),
                    wordsAsSpelled: repair is not null);
                if (!composed.Succeeded)
                    return CommandOutcome<AssessCommandResponse>.Refused(composed.Refusal!);
                composition = composed.Value!;
                var selectionName = repair is not null
                    ? AssessmentRetention.BaselineRowRepairSelection
                    : namedSelection ?? (reuseParserPath is not null ? AssessmentRetention.TrialBeforeSelection : null);
                if (selectionName is not null)
                    composition = composition with { Selection = composition.Selection with { Name = selectionName } };
            }

            var population = WordPopulation.ForAssess(
                namedSelection, composition.Selection.Words.Count, composition.Projection.Provenance,
                composition.Descriptor.ExcludedTextIds);

            var budgetSeed = request.Seed ?? 0;
            AssessPlan? plan = null;
            WordBudgetSelection? budgetSelection = null;
            IReadOnlyList<string> notParsedWords = [];
            var isLimitedRun = false;
            var fullProjection = composition.Projection;
            var fullDescriptor = composition.Descriptor;

            if (request.ReplaceAssessmentId is { } replacedId)
            {
                AssessmentRecord? replaced;
                try { replaced = assessments.Get(replacedId); }
                catch (KeyNotFoundException) { replaced = null; }
                var tokenJson = JsonSerializer.Serialize(baseline.Token, MotifJson.CreateOptions());
                if (replaced is null || replaced.Kind != AssessmentKind.Coverage.ToStoredKind() ||
                    replaced.ProposalId is not null || replaced.ReplacesAssessmentId is not null ||
                    replaced.BaselineToken != tokenJson ||
                    composition.Selection.Words.Any(word => !replaced.Selection.Words.Contains(word, StringComparer.Ordinal)))
                    return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                        "assess.invalid-replacement", FailureReason.InvalidArgument,
                        "Parse these words again requires a complete Assessment of this Baseline containing every requested word."));
            }

            var selectedWords = composition.Selection.Words.Count;
            AssessmentScope.Words scope;
            IReadOnlyList<string> parsedWords = composition.Selection.Words;
            IReadOnlyList<string> servedIds = [];
            var servedRows = 0;
            IReadOnlyList<AssessedWord> limitedServedRows = [];
            var exportedCandidate = Path.GetDirectoryName(baseline.FwDataPath)!;
            IReadOnlyList<ProducedAssessment> produced;
            try
            {
                var supportedKinds = assessor.SupportedKinds.ToArray();
                var collectPlan = AssessPlanner.ResolveCollect(
                    request.Collect, configured.Collect, supportedKinds, followScopeCollect);
                if (collectPlan.Collect is null)
                {
                    var details = collectPlan.RefusalKind is { } kind
                        ? new Dictionary<string, string> { ["kind"] = kind }
                        : null;
                    return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                        collectPlan.RefusalCode!, FailureReason.Refused, collectPlan.RefusalMessage!, details));
                }
                var collected = collectPlan.Collect;
                var parserWorkLimit = request.PerWordParserWorkLimit ?? selectionRequest.PerWordParserWorkLimit ??
                    defaultLimits?.PerWordParserWorkLimit ?? configured.PerWordParserWorkLimit;
                var policy = defaultLimits is null
                    ? SelectionLimitPolicy.Estimated(parserWorkLimit)
                    : SelectionLimitPolicy.WithWorkLimit(defaultLimits, parserWorkLimit);
                AssessLimitPlan limitPlan;
                if (frozenLimits is not null || request.PerWordLimitMs is not null)
                {
                    limitPlan = AssessPlanner.PlanLimits(new AssessLimitInput(
                        frozenLimits, request.PerWordLimitMs, request.PerWordParserWorkLimit,
                        selectionRequest.PerWordParserWorkLimit, defaultLimits, configured.PerWordParserWorkLimit,
                        ParserWorkLimitEstimator.TypicalMachineRate, HasBaseline: false, collected, limitParserPath,
                        PanGlossAssessor.AssessorName, []));
                }
                else
                {
                    var adopted = ParseRunLimits.ForRun(database, ParseRunLimits.ReadRate(assessments), baseline.Token, policy,
                        limitParserPath, AssessPlanner.PrimaryKind(collected), collected);
                    limitPlan = new AssessLimitPlan(adopted.Limits, adopted.Detail,
                        adopted.Detail is null ? "policy" : "adopted-safety-net")
                        { ExplicitTime = policy.TimeMode == SelectionTimeLimitMode.Explicit };
                }
                // Frozen limits are a Trial's own, and are measured exactly as it froze them.
                if (frozenLimits is null)
                {
                    noSecondPass = ParseRunLimits.NoSecondPassReason(limitPlan.Limits,
                        projectConfiguration.SecondPassWorkLimit, limitPlan.ExplicitTime);
                    limitPlan = limitPlan with
                    {
                        Limits = ParseRunLimits.WithSecondPass(limitPlan.Limits, ParseRunLimits.ReadRate(assessments),
                            projectConfiguration.SecondPassWorkLimit, limitPlan.ExplicitTime),
                    };
                }
                var limits = limitPlan.Limits;
                hasSecondPass = limits.SecondPass is not null;
                var casing = LowercasePass.ForCache(baselineReader.Cache, writingSystemId, baseline.FwDataPath);
                scope = new AssessmentScope.Words(composition.Selection.Words, collected,
                    limits.PerWordLimit, limits.PerWordParserWorkLimit)
                { Casing = casing, SecondPass = limits.SecondPass };
                // The lowercase wordforms are rows of their own, so every per-word context and total covers them.
                parsedWords = scope.ParsedWords;
                Dictionary<string, IReadOnlyList<string>>? wordFormsByWord = null;
                if (reuseParserPath is not null || !maxWords.IsAll)
                {
                    foreach (var word in composition.Selection.Words)
                    {
                        if (casing.LowercaseOf(word) is not { } lower) continue;
                        wordFormsByWord ??= new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                        wordFormsByWord[word] = [word, lower];
                    }
                }
                var earlierSave = reuseParserPath is null ? null : new EarlierSave(baseline.FwDataPath, project, reuseParserPath);
                BeforeAssessmentReuse.PartialReuse? reusablePartial = null;
                var budgetInput = new AssessBudgetInput();
                if (repair is null && !maxWords.IsAll)
                {
                    var rawExplicit = CollectRawExplicitWords(composition, projectConfiguration, project, namedSelections);
                    IReadOnlySet<string>? ambiguousWords = null;
                    IReadOnlyDictionary<string, long>? wordFrequencies = null;
                    if (composition.Selection.Words.Count > maxWords.Count!.Value)
                    {
                        var tokenJsonNow = JsonSerializer.Serialize(baseline.Token, MotifJson.CreateOptions());
                        if (assessments.ReadLatestBaselineAssessment(AssessmentKind.Coverage.ToStoredKind(), tokenJsonNow)?.Words is { } priorWords)
                            ambiguousWords = priorWords
                                .Where(w => (w.Morphology?.Analyses.Count ?? 0) >= 2)
                                .Select(w => w.Word)
                                .ToHashSet(StringComparer.Ordinal);
                        var freqTextIds = composition.Descriptor.TextIds.Count > 0
                            ? composition.Descriptor.TextIds
                            : composition.Descriptor.AllWordforms
                                ? CountedTexts.All(baselineReader.Cache).Select(t => t.Guid).ToArray()
                                : [];
                        if (freqTextIds.Count > 0)
                            wordFrequencies = TextOccurrenceReader.Read(baselineReader.Cache, freqTextIds)
                                .OccurrencesByWord
                                .ToDictionary(pair => pair.Key, pair => (long)pair.Value, StringComparer.Ordinal);
                        // Valid stored Baseline rows cost nothing toward max-words.
                        if (reuseParserPath is not null)
                            reusablePartial = BeforeAssessmentReuse.FindPartial(database, assessments, baseline.Token, scope,
                                baselineReader.Cache, reuseParserPath, cancellationToken, earlierSave);
                    }
                    budgetInput = new AssessBudgetInput(
                        ExplicitWords: rawExplicit,
                        Ambiguous: ambiguousWords,
                        Frequencies: wordFrequencies);
                }
                var initialPartial = reusablePartial is null ? null
                    : new PartialReuseResult(reusablePartial.AssessmentIds, reusablePartial.ServedWords, reusablePartial.Refusal);
                var budgetPlan = AssessPlanner.PlanBudget(
                    composition.Selection.Words, maxWords, budgetSeed, budgetInput,
                    initialPartial, wordFormsByWord, repair is not null, request.ReplaceAssessmentId is not null);
                if (budgetPlan.RefusalCode is not null)
                    return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                        budgetPlan.RefusalCode, FailureReason.InvalidArgument, budgetPlan.RefusalMessage!));

                budgetSelection = budgetPlan.Selection;
                notParsedWords = budgetPlan.NotParsedWords;
                isLimitedRun = budgetPlan.IsLimited;

                FullReuseResult? fullReuse = null;
                if (reuseParserPath is not null && !isLimitedRun)
                {
                    var decision = BeforeAssessmentReuse.Find(database, assessments, baseline.Token,
                        composition.Selection, scope, baselineReader.Cache, reuseParserPath, cancellationToken, earlierSave);
                    fullReuse = new FullReuseResult(decision.AssessmentId, decision.Refusal);
                    if (fullReuse.AssessmentId is null && reusablePartial is null)
                    {
                        reusablePartial = BeforeAssessmentReuse.FindPartial(database, assessments, baseline.Token, scope,
                            baselineReader.Cache, reuseParserPath, cancellationToken, earlierSave);
                    }
                }
                var finalPartial = reusablePartial is null ? null
                    : new PartialReuseResult(reusablePartial.AssessmentIds, reusablePartial.ServedWords, reusablePartial.Refusal);
                plan = AssessPlanner.BuildExecutionPlan(
                    limitPlan, budgetPlan, collected, reuseParserPath is not null, repair is not null,
                    wordFormsByWord, fullReuse, finalPartial);

                servedIds = plan.ServedAssessmentIds;
                servedRows = plan.ServedRowCount;
                if (plan.Mode == AssessExecutionMode.FullReuse)
                {
                    var reused = plan.ReusedAssessmentId!;
                    if (plan.AllowCarryBindings) BeforeAssessmentReuse.Carry(database, assessments, [reused], baseline.Token);
                    try
                    {
                        var pruned = StorePruneCommand.RunHeld(database, project, admission ?? parseLease!,
                            AssessmentRetention.StandaloneRetainedPerKind, managedRoot, cancellationToken,
                            protectedAssessments: [reused, .. alsoProtect ?? []], releaseSupersededSources: true);
                        if (!pruned.Succeeded)
                            ProjectDiagnosticLog.Append(request.ProjectPath, "Assess reused evidence but could not prune old evidence.",
                                new InvalidOperationException(pruned.Refusal!.Message));
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        ProjectDiagnosticLog.Append(request.ProjectPath, "Assess reused evidence but could not prune old evidence.", exception);
                    }
                    if (onDispatched is not null && assessments.GetHeader(reused)?.Invocation is { } invocation &&
                        BatchInvocationEvidence.ReadVerifiedWords(invocation) is { } batchWords)
                        onDispatched(batchWords, invocation.ExecutableBytesSha256);
                    return CommandOutcome<AssessCommandResponse>.Success(new AssessCommandResponse(
                        baseline, composition.Projection, [reused], string.Empty)
                        {
                            Population = population,
                            ReusedEvidence = true,
                            ParseReuse = new ParseReuseReport(plan.ServedRowCount, 0, null),
                            PerWordTimeLimitMs = limits.PerWordLimit is { } reusedLimit ? (long)reusedLimit.TotalMilliseconds : null,
                            PerWordParserWorkLimit = limits.PerWordParserWorkLimit,
                            SecondPass = ReportSecondPass(limits.SecondPass, null),
                        });
                }
                if (plan.Mode == AssessExecutionMode.ServedOnlyLimited)
                {
                    limitedServedRows = ReadServedCoverageRows(assessments, servedIds, plan.ServedWordForms);
                    // Every selected word is already served free; return without re-parsing or saving a full Assessment.
                    var servedResults = BuildServedWordResults(limitedServedRows, includeWordRows, baselineReader.Cache,
                        project, baseline.Token, composition.Descriptor.TextIds, Path.GetFileNameWithoutExtension(request.ProjectPath));
                    var notParsedOnly = notParsedWords.Select(word => new AssessmentWordResult(
                        word, SIL.Motif.Contract.Query.Readings.ReadingStates.NotParsed,
                        IsIncomplete: false, "Not parsed (max-words limit)", null)).ToArray();
                    var combined = notParsedOnly.Length == 0 ? servedResults : [.. servedResults, .. notParsedOnly];
                    var summary = includeWordRows
                        ? AssessmentWordRows.CompletionSummary(combined)
                        : $"{SummarizeRecordedWords(limitedServedRows).CompletionSummary} {notParsedOnly.Length} not parsed.";
                    summary += $" Limited run (max-words {maxWords.ToArgument()}; seed {budgetSeed}); not saved as a Coverage Assessment.";
                    var correctness = includeWordRows
                        ? FormatCorrectnessStatus(servedResults.Any(word => word.Correctness is not null),
                            servedResults.Sum(word => word.Correctness?.Matched ?? 0),
                            servedResults.Sum(word => word.Correctness?.Expected ?? 0),
                            servedResults.Count(word => word.Correctness?.Status == "covered"),
                            servedResults.Count(word => word.Correctness?.Status == "unmatched"),
                            servedResults.Count(word => word.Correctness?.Unavailable.Count > 0 || word.Morphology?.InvalidShape == true),
                            servedResults.Count(word => word.Correctness?.Expected == 0))
                        : SummarizeRecordedWords(limitedServedRows).CorrectnessStatus;
                    return CommandOutcome<AssessCommandResponse>.Success(new AssessCommandResponse(
                        baseline, fullProjection, [], summary + Environment.NewLine)
                        {
                            Population = population,
                            ReusedEvidence = true,
                            ParseReuse = new ParseReuseReport(servedRows, 0, null),
                            Words = combined,
                            PerWordTimeLimitMs = limits.PerWordLimit is { } servedLimitedLimit ? (long)servedLimitedLimit.TotalMilliseconds : null,
                            PerWordParserWorkLimit = limits.PerWordParserWorkLimit,
                            SecondPass = ReportSecondPass(limits.SecondPass, null),
                            CompletionSummary = summary,
                            CorrectnessStatus = correctness,
                            SelectionDescriptor = fullDescriptor,
                            ParseLimit = budgetSelection?.ToReport(saved: false),
                        });
                }
                if (plan.Mode == AssessExecutionMode.ServedOnlyReuse)
                {
                    if (plan.AllowCarryBindings) BeforeAssessmentReuse.Carry(database, assessments, servedIds, baseline.Token);
                    try
                    {
                        var pruned = StorePruneCommand.RunHeld(database, project, admission ?? parseLease!,
                            AssessmentRetention.StandaloneRetainedPerKind, managedRoot, cancellationToken,
                            protectedAssessments: [.. servedIds, .. alsoProtect ?? []], releaseSupersededSources: true);
                        if (!pruned.Succeeded)
                            ProjectDiagnosticLog.Append(request.ProjectPath, "Assess reused evidence but could not prune old evidence.",
                                new InvalidOperationException(pruned.Refusal!.Message));
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        ProjectDiagnosticLog.Append(request.ProjectPath, "Assess reused evidence but could not prune old evidence.", exception);
                    }
                    if (onDispatched is not null)
                    {
                        var wantedForms = scope.ParsedWords.ToHashSet(StringComparer.Ordinal);
                        var seenInvocations = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var id in servedIds)
                        {
                            if (assessments.GetHeader(id)?.Invocation is not { } servedInvocation ||
                                !seenInvocations.Add(servedInvocation.InvocationId) ||
                                BatchInvocationEvidence.ReadVerifiedWords(servedInvocation) is not { } servedBatch)
                                continue;
                            var matching = servedBatch.Where(wantedForms.Contains).ToArray();
                            if (matching.Length > 0) onDispatched(matching, servedInvocation.ExecutableBytesSha256);
                        }
                    }
                    return CommandOutcome<AssessCommandResponse>.Success(new AssessCommandResponse(
                        baseline, composition.Projection, servedIds, string.Empty)
                        {
                            Population = population,
                            ServedAssessmentIds = servedIds,
                            ReusedEvidence = true,
                            ParseReuse = new ParseReuseReport(servedRows, 0, null),
                            PerWordTimeLimitMs = limits.PerWordLimit is { } servedLimit ? (long)servedLimit.TotalMilliseconds : null,
                            PerWordParserWorkLimit = limits.PerWordParserWorkLimit,
                            SecondPass = ReportSecondPass(limits.SecondPass, null),
                        });
                }
                if (plan.Mode == AssessExecutionMode.PartialReuseAndParse)
                {
                    if (plan.IsLimited)
                        limitedServedRows = ReadServedCoverageRows(assessments, servedIds, plan.ServedWordForms);
                    if (plan.AllowCarryBindings)
                        BeforeAssessmentReuse.Carry(database, assessments, servedIds, baseline.Token);
                }
                if (plan.Mode == AssessExecutionMode.PartialReuseAndParse || plan.IsLimited)
                {
                    composition = NarrowComposition(composition, plan.WordsToDispatch);
                    scope = new AssessmentScope.Words(plan.WordsToDispatch, collected, limits.PerWordLimit,
                        limits.PerWordParserWorkLimit) { Casing = casing, SecondPass = limits.SecondPass };
                    parsedWords = scope.ParsedWords;
                }
                var timeLimit = limits.PerWordLimit;
                baselineReader.Dispose();
                var latestWordProgress = new TrialWordProgress(0, parsedWords.Count, null);
                onProgress?.Invoke(new AssessmentProgress(
                    AssessmentStage.Parsing, 0, parsedWords.Count, "Parsing the Selection...")
                    { PerWordLimitMs = timeLimit is { } wordLimit ? (int)wordLimit.TotalMilliseconds : null });
                using var batchBudgetWait = budget.CreateWaitScope();
                void ObserveBatchWait(bool waiting)
                {
                    if (waiting) BaselineReadScope.ReleaseActiveCache();
                    batchBudgetWait.Observe(waiting);
                    if (onProgress is null) return;
                    var wordProgress = latestWordProgress;
                    onProgress(new AssessmentProgress(AssessmentStage.Parsing,
                        wordProgress.Completed, wordProgress.Total,
                        waiting ? "Waiting for parser capacity." : "Parser capacity wait ended.")
                    {
                        CurrentWord = wordProgress.CurrentWord,
                        PerWordLimitMs = scope.PerWordLimit is { } limit ? (int)limit.TotalMilliseconds : null,
                        StoppedWords = wordProgress.StoppedWords,
                        SlowestWord = wordProgress.SlowestWord,
                    });
                }
                parsingStarted = clock.GetTimestamp();
                parsingStartedWait = budget.WaitElapsed;
                var paceWarning = new ParseBudgetPaceWarning(
                    limit, clock, budget.ActiveElapsed,
                    retryCommand: recordBudgetStop ? "motif assess --max-seconds" : "motif trial --max-seconds",
                    excludedWait: () => budget.WaitElapsed);
                // By the whole Selection, so a large run's short retry batch does not enter the small lane.
                using var admissions = PanGlossSlotWait.CollectForWords(selectedWords);
                produced = assessor.ProduceAsync(scope, exportedCandidate, wordProgress =>
                {
                    latestWordProgress = wordProgress;
                    // The second pass's words are slower, so they say nothing about the first pass's pace.
                    if (wordProgress.SecondPass)
                        Volatile.Write(ref secondPassLeft, wordProgress.Total - wordProgress.Completed);
                    else
                        paceWarning.ObserveAndNotice(wordProgress.Completed, wordProgress.Total);
                    onProgress?.Invoke(new AssessmentProgress(AssessmentStage.Parsing,
                        wordProgress.Completed, wordProgress.Total,
                        wordProgress.SecondPass
                            ? $"Second pass {wordProgress.Completed} of {wordProgress.Total} words"
                            : wordProgress.CurrentWord is { } word ? $"Parsing {word}" : "Reading word results...")
                    {
                        CurrentWord = wordProgress.CurrentWord,
                        PerWordLimitMs = wordProgress.SecondPass ? wordProgress.PerWordLimitMs
                            : scope.PerWordLimit is { } limit ? (int)limit.TotalMilliseconds : null,
                        PerWordParserWorkLimit = wordProgress.PerWordParserWorkLimit,
                        StoppedWords = wordProgress.StoppedWords,
                        SlowestWord = wordProgress.SlowestWord,
                    });
                }, ObserveBatchWait, cancellationToken).GetAwaiter().GetResult();
                admissions?.TellOverlap();
            }
            catch (OperationCanceledException)
            {
                return CommandOutcome<AssessCommandResponse>.Refused(Stop());
            }
            catch (AssessorUnavailableException ex) when (ex.SlotsBusyDetail is not null)
            {
                // Nothing was measured and the parser is fine, so the project's record of parser refusals stays as it was.
                return CommandOutcome<AssessCommandResponse>.Refused(
                    Queries.SlotsBusyRefusal.From(ex.SlotsBusyDetail, request.ProjectPath));
            }
            catch (AssessorUnavailableException ex)
            {
                var refusal = ex.MemoryKill is { } memoryKill
                    ? ParserMemoryRefusal.From(request.ProjectPath, memoryKill)
                    : ex.ParserRefusal is { } failure
                        ? ParserExecutionRefusal.From(RefusalCodes.AssessParserUnavailable, request.ProjectPath, failure)
                        : ParserUnavailable(request.ProjectPath, ex.Message, ex.ExecutableMissing);
                new ParserRefusalRepository(database).Save(baseline.Token, refusal);
                return CommandOutcome<AssessCommandResponse>.Refused(refusal);
            }
            catch (AssessorRefusalException ex)
            {
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    "assess.unsupported-kind", FailureReason.Refused, ex.Message,
                    new Dictionary<string, string> { ["kind"] = ex.Kind.ToString() }));
            }

            if (produced is null)
            {
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    "assess.measurements-incomplete", FailureReason.StoreInconsistent,
                    "The Assessor returned no measurement collection."));
            }
            var artifactLeases = produced.Select(item => item.ArtifactLease).OfType<AssessmentArtifactLease>().Distinct().ToArray();
            var resumeTargets = produced
                .Where(item => item is { ParseResumeDirectory: not null, ParseResumeKey: not null, ParseResumeWords: not null })
                .SelectMany(item => item.ResumeKeys.Select(key => (item.ParseResumeDirectory, Key: key, item.ParseResumeWords)))
                .GroupBy(item => (item.ParseResumeDirectory!, item.Key))
                .Select(group => (group.Key.Item1, group.Key.Item2,
                    Words: (IReadOnlyCollection<string>)group.SelectMany(item => item.ParseResumeWords!).ToHashSet(StringComparer.Ordinal)))
                .ToArray();
            try
            {
                var expectedKinds = (scope.Collect.Count == 0
                    ? assessor.SupportedKinds.ToArray()
                    : scope.Collect).ToArray();
                if (produced is null || produced.Count != expectedKinds.Length ||
                    produced.Select(item => item.Kind).Distinct().Count() != produced.Count ||
                    expectedKinds.Except(produced.Select(item => item.Kind)).Any() ||
                    produced.Select(item => item.Kind).Except(expectedKinds).Any())
                {
                    return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                        "assess.measurements-incomplete", FailureReason.StoreInconsistent,
                        "The Assessor did not return exactly one measurement for every required kind."));
                }
                if (cancellationToken.IsCancellationRequested)
                    return CommandOutcome<AssessCommandResponse>.Refused(Stop());
                var scopeJson = ScopeCodec.Write(
                    new StoredScope.Trial(ScopeQuery, scope.WordForms, scope.Collect, scope.PerWordLimit, scope.PerWordParserWorkLimit));
                var scopeDigest = AssessmentMaterial.Digest(scopeJson);
                var baselineTokenJson = JsonSerializer.Serialize(baseline.Token, MotifJson.CreateOptions());
                var savedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

                var assessmentIds = new List<string>();
                var pendingRecords = new List<NewAssessmentRecord>();
                AssessmentRaw? sharedRaw = null;
                IReadOnlyList<AssessedWord>? sharedRows = null;
                foreach (var item in produced)
                {
                    var assessmentId = CanonicalId.Mint("assessment/").Value;
                    IReadOnlyList<AssessedWord> itemRows;
                    if (ReferenceEquals(item.Raw, sharedRaw))
                    {
                        itemRows = sharedRows!;
                    }
                    else
                    {
                        itemRows = AssessmentMaterial.From(item.Raw);
                        if (sharedRaw is null) { sharedRaw = item.Raw; sharedRows = itemRows; }
                    }
                    var record = AssessmentMaterial.ToWordRecord(item, assessmentId, proposalId: null,
                        proposalIntentDigest: null, assessor.Name, scopeJson, scopeDigest, baselineTokenJson,
                        new AssessmentSubject.Words(composition.Selection, TokeniserName, TokeniserVersion), itemRows) with
                    { SavedUtc = savedUtc, ReplacesAssessmentId = request.ReplaceAssessmentId };
                    pendingRecords.Add(record);
                    assessmentIds.Add(assessmentId);
                }
                produced = null!;
                sharedRaw = null;
                sharedRows = null;

                var invocations = pendingRecords.Select(record => record.RequireWordMaterial().Invocation).Distinct().ToArray();
                var invocationCandidates = invocations.OfType<BatchInvocationEvidence>().Distinct().ToArray();
                var invocation = invocationCandidates.Length == 1 ? invocationCandidates[0] : null;
                if (invocations.Any(item => item is null) ||
                    invocationCandidates.Length != 1 ||
                    invocation is null ||
                    pendingRecords.Any(record => record.GrammarSourceSha256 != invocation.SourceBytesSha256))
                {
                    return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                        "assess.invocation-inconsistent", FailureReason.Refused,
                        "The collected Assessments do not share one non-null invocation evidence record " +
                        "and its source-byte digest."));
                }

                if (cancellationToken.IsCancellationRequested)
                    return CommandOutcome<AssessCommandResponse>.Refused(Stop());
                if (plan.AllowSaveCoverage && limitParserPath is not null)
                    pendingRecords = WithGrammarDigest(pendingRecords, invocation, limitParserPath, cancellationToken);
                var parseWordCount = (pendingRecords
                    .FirstOrDefault(record => record.Kind == AssessmentKind.Coverage.ToStoredKind())
                    ?? pendingRecords.FirstOrDefault())?.Words.Count ?? 0;
                var finalizing = new FinalizingProgress(onProgress, parseWordCount);
                finalizing.Report(0);
                var grammarWarnings = invocation.GrammarWarningLines is { Count: > 0 } warningLines
                    ? warningLines : null;
                AssessmentWordResult[] words;
                AssessmentWordResult[] servedWordResults = [];
                string completionSummary;
                string correctnessStatus;
                using (var postBaselineReader = BaselineReadScope.Open(baseline.FwDataPath))
                {
                    var namingCache = postBaselineReader.Cache;
                    var projectName = Path.GetFileNameWithoutExtension(request.ProjectPath);
                    var judgments = WordJudgments.Read(namingCache, project, baseline.Token, parsedWords,
                        composition.Descriptor.TextIds, includeWordRows);
                    var (wordContext, navigation, storedContext) = (judgments.Context, judgments.Navigation, judgments.Stored);
                    try
                    {
                        var enrichedBySource = new Dictionary<IReadOnlyList<AssessedWord>, IReadOnlyList<AssessedWord>>(ReferenceEqualityComparer.Instance);
                        for (var recordIndex = 0; recordIndex < pendingRecords.Count; recordIndex++)
                        {
                            var record = pendingRecords[recordIndex];
                            var sourceRows = record.RequireWordMaterial().Rows;
                            if (!enrichedBySource.TryGetValue(sourceRows, out var updatedRows))
                            {
                                var built = new AssessedWord[sourceRows.Count];
                                for (var i = 0; i < sourceRows.Count; i++)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    var word = sourceRows[i];
                                    finalizing.FirstPassWordDone();
                                    if (!includeWordRows) finalizing.SecondPassWordDone();
                                    built[i] = judgments.Judge(word) with
                                    {
                                        OccurrenceCount = wordContext.HasTextSelection
                                            ? wordContext.OccurrencesByWord.GetValueOrDefault(word.Word) : null,
                                    };
                                }
                                updatedRows = built;
                                enrichedBySource[sourceRows] = updatedRows;
                            }
                            pendingRecords[recordIndex] = record with
                            {
                                Material = record.RequireWordMaterial() with { Rows = updatedRows },
                            };
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return CommandOutcome<AssessCommandResponse>.Refused(Stop());
                    }

                    var coverageRecord = pendingRecords.FirstOrDefault(record => record.Kind == AssessmentKind.Coverage.ToStoredKind())
                        ?? pendingRecords.FirstOrDefault();
                    var coverageWords = coverageRecord?.Words ?? [];
                    if (includeWordRows)
                    {
                        words = coverageWords.Select(AssessmentWordRows.FromRecorded).ToArray();
                        completionSummary = AssessmentWordRows.CompletionSummary(words);
                        if (words.Length > 0)
                        {
                            var origin = new WordMeasurementOrigin(
                                coverageRecord!.AssessmentId,
                                invocation.InvocationId,
                                DateTimeOffset.Parse(savedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                            var closedCategories = ParserReadingReader.ClosedCategories(namingCache);
                            try
                            {
                                for (var i = 0; i < words.Length; i++)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    var word = words[i];
                                    finalizing.SecondPassWordDone();
                                    var readings = word.Morphology is null ? null
                                        : ParserReadingReader.Read(namingCache, projectName, word.Morphology, navigation.LinkFor, closedCategories);
                                    var storedAnalyses = storedContext!.Analyses[word.Word];
                                    var row = word with
                                    {
                                        Origin = origin,
                                        Readings = readings,
                                        TryWordLink = storedContext.WordLinks.GetValueOrDefault(word.Word),
                                        HasNoWordform = !storedContext.PresentWords.Contains(word.Word),
                                        WordWritingSystem = storedContext.WordWritingSystems.GetValueOrDefault(word.Word),
                                        ScriptSpelling = storedContext.ScriptSpellings.GetValueOrDefault(word.Word),
                                        ExpectedAnalysis = AssessmentWordRows.ExpectedAnalysis(storedAnalyses),
                                        StoredAnalyses = storedAnalyses,
                                        StoredAnalysesAvailable = true,
                                    };
                                    words[i] = row with { FixFirst = AssessmentWordRows.FixFirst(row), Comparison = CompareSemantics.Compare(row) };
                                }
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                return CommandOutcome<AssessCommandResponse>.Refused(Stop());
                            }
                        }
                        correctnessStatus = FormatCorrectnessStatus(words.Any(word => word.Correctness is not null),
                            words.Sum(word => word.Correctness?.Matched ?? 0),
                            words.Sum(word => word.Correctness?.Expected ?? 0),
                            words.Count(word => word.Correctness?.Status == "covered"),
                            words.Count(word => word.Correctness?.Status == "unmatched"),
                            words.Count(word => word.Correctness?.Unavailable.Count > 0 || word.Morphology?.InvalidShape == true),
                            words.Count(word => word.Correctness?.Expected == 0));
                    }
                    else
                    {
                        words = Array.Empty<AssessmentWordResult>();
                        (completionSummary, correctnessStatus) = SummarizeRecordedWords(coverageWords);
                    }
                    if (limitedServedRows.Count > 0)
                        servedWordResults = BuildServedWordResults(limitedServedRows, includeWordRows,
                            namingCache, project, baseline.Token, composition.Descriptor.TextIds, projectName);
                }
                BaselineReadScope.ReleaseActiveCache();
                // Best-effort: a missing or malformed Baseline summary omits the warning and never fails a finished assess.
                string? corpusWarning = null;
                try
                {
                    if (baselines.GetCurrentEvidence(workspaceKey) is { } corpusEvidence)
                        corpusWarning = SIL.Motif.Host.Texts.CorpusWritingSystemWarning.Text(
                            corpusEvidence.Summary.WritingSystems
                                .FirstOrDefault(ws => ws.Kind == WritingSystemKind.Vernacular && ws.IsDefault)?.Id,
                            corpusEvidence.Summary.OtherWritingSystemOccurrencesByTag);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    corpusWarning = null;
                }
                var currentBaseline = baselines.GetCurrentPublished(workspaceKey);
                if (currentBaseline is null || currentBaseline.Token != baseline.Token)
                    return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                        "assess.baseline-changed", FailureReason.Refused,
                        "The Baseline changed while the Assessment was running."));
                var retained = new RetainedInvocationRecord(
                    invocation.InvocationId, workspaceKey, baseline.Token,
                    Path.GetDirectoryName(baseline.FwDataPath)!, baseline.FwDataPath,
                    currentBaseline.SourceLastWriteUtc, currentBaseline.PublishedUtc,
                    DateTimeOffset.ParseExact(savedUtc, "O", CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind),
                    composition.Descriptor, assessor.Name, scopeJson, scopeDigest, invocation.InvocationId,
                    pendingRecords.Select(record => new RetainedInvocationMember(record.Kind, record.AssessmentId))
                        .ToArray());
                var notParsedRows = notParsedWords.Count == 0 ? Array.Empty<AssessmentWordResult>() : notParsedWords
                    .Select(word => new AssessmentWordResult(
                        word, SIL.Motif.Contract.Query.Readings.ReadingStates.NotParsed,
                        IsIncomplete: false, "Not parsed (max-words limit)", null))
                    .ToArray();
                var measuredWords = servedWordResults.Length == 0 ? words : [.. servedWordResults, .. words];
                var allWords = notParsedRows.Length == 0 ? measuredWords : [.. measuredWords, .. notParsedRows];
                if (notParsedRows.Length > 0 || servedWordResults.Length > 0)
                {
                    if (notParsedRows.Length > 0)
                    {
                        completionSummary = includeWordRows
                            ? AssessmentWordRows.CompletionSummary(allWords)
                            : $"{SummarizeRecordedWords(limitedServedRows.Concat(pendingRecords.FirstOrDefault(record => record.Kind == AssessmentKind.Coverage.ToStoredKind())?.Words ?? []).ToArray()).CompletionSummary} {notParsedRows.Length} not parsed.";
                        completionSummary += $" Limited run (max-words {maxWords.ToArgument()}; seed {budgetSeed}); not saved as a Coverage Assessment.";
                    }
                    else if (includeWordRows)
                    {
                        completionSummary = AssessmentWordRows.CompletionSummary(allWords);
                    }
                    if (includeWordRows && servedWordResults.Length > 0)
                    {
                        correctnessStatus = FormatCorrectnessStatus(measuredWords.Any(word => word.Correctness is not null),
                            measuredWords.Sum(word => word.Correctness?.Matched ?? 0),
                            measuredWords.Sum(word => word.Correctness?.Expected ?? 0),
                            measuredWords.Count(word => word.Correctness?.Status == "covered"),
                            measuredWords.Count(word => word.Correctness?.Status == "unmatched"),
                            measuredWords.Count(word => word.Correctness?.Unavailable.Count > 0 || word.Morphology?.InvalidShape == true),
                            measuredWords.Count(word => word.Correctness?.Expected == 0));
                    }
                }
                var summaryMarkdown = completionSummary + Environment.NewLine;
                var maxWordsReport = budgetSelection?.ToReport(saved: !isLimitedRun);

                var response = new AssessCommandResponse(baseline,
                    isLimitedRun ? fullProjection : composition.Projection,
                    isLimitedRun ? [] : [.. assessmentIds, .. servedIds], summaryMarkdown)
                {
                    ServedAssessmentIds = isLimitedRun ? [] : servedIds,
                    ParseReuse = reuseParserPath is null ? null
                        : new ParseReuseReport(servedRows, parsedWords.Count, plan.ReuseRefusal),
                    Words = allWords,
                    PerWordTimeLimitMs = scope.PerWordLimit is { } timeLimit ? (long)timeLimit.TotalMilliseconds : null,
                    PerWordParserWorkLimit = scope.PerWordParserWorkLimit,
                    SecondPass = ReportSecondPass(scope.SecondPass, pendingRecords.Select(record =>
                        record.RequireWordMaterial().Invocation).FirstOrDefault()),
                    SecondPassTime = BatchInvocationEvidence.SecondPassOf(
                        pendingRecords.Select(record => record.RequireWordMaterial().Invocation)),
                    CompletionSummary = completionSummary,
                    GrammarWarnings = grammarWarnings,
                    CorpusWritingSystemWarning = corpusWarning,
                    CorrectnessStatus = correctnessStatus,
                    Measurements = isLimitedRun ? [] : pendingRecords.Select(record => new ProducedAssessmentReference(
                        record.AssessmentId, record.Kind,
                        record.RequireWordMaterial().Invocation?.InvocationId ?? throw new InvalidDataException(
                            "An Assessment is missing its invocation evidence."))).ToArray(),
                    InvocationId = isLimitedRun ? string.Empty : invocation.InvocationId,
                    SelectionDescriptor = isLimitedRun ? fullDescriptor : composition.Descriptor,
                    Population = population,
                    ParseLimit = maxWordsReport,
                };
                onProgress?.Invoke(new AssessmentProgress(
                    AssessmentStage.Complete, assessmentIds.Count, assessmentIds.Count, completionSummary));
                if (cancellationToken.IsCancellationRequested)
                    return CommandOutcome<AssessCommandResponse>.Refused(Stop());
                if (!plan.AllowUpdateBaselineRows)
                {
                    // A limited run MUST NEVER replace a full Coverage Assessment or make Baseline rows look complete.
                    return CommandOutcome<AssessCommandResponse>.Success(response);
                }
                try
                {
                    // A repair keeps its rows only: with no retained invocation, nothing holds its Baseline copy.
                    if (plan.AllowSaveCoverage) retainedInvocations.Record(retained, pendingRecords, cancellationToken);
                    else assessments.RecordBatch(pendingRecords);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return CommandOutcome<AssessCommandResponse>.Refused(Stop());
                }
                foreach (var (resumeDir, resumeKey, consumedWords) in resumeTargets)
                    ParseResumeStore.RemoveConsumed(resumeDir, resumeKey, consumedWords);
                // Retained before housekeeping, so a later failure keeps saved artifacts; a repair's go with its lease.
                if (plan.AllowSaveCoverage)
                    foreach (var lease in artifactLeases) lease.Retain();
                try
                {
                    var pruned = StorePruneCommand.RunHeld(database, project, admission ?? parseLease!,
                        AssessmentRetention.StandaloneRetainedPerKind, managedRoot, cancellationToken,
                        protectedAssessments: [.. assessmentIds, .. servedIds, .. alsoProtect ?? []],
                        releaseSupersededSources: true);
                    if (!pruned.Succeeded)
                        ProjectDiagnosticLog.Append(request.ProjectPath, "Assess saved its Assessment but could not prune old evidence.",
                            new InvalidOperationException(pruned.Refusal!.Message));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    ProjectDiagnosticLog.Append(request.ProjectPath, "Assess saved its Assessment but could not prune old evidence.", exception);
                }
                try
                {
                    ClearParserRefusal(database, request.ProjectPath, baseline.Token);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // The Assessment is saved and the next successful Assess clears the stale refusal again.
                    ProjectDiagnosticLog.Append(request.ProjectPath,
                        "Assess saved its Assessment but could not clear the stale parser refusal.", exception);
                }
                return CommandOutcome<AssessCommandResponse>.Success(response);
            }
            finally
            {
                foreach (var lease in artifactLeases) lease.Dispose();
            }
        });
        if (noSecondPass is not null)
            outcome = outcome.Map(response => response with
            {
                NoSecondPassReason = noSecondPass,
                CompletionSummary = $"{response.CompletionSummary} {noSecondPass}".TrimStart(),
            });
        return waitedMs is { } waited ? outcome.Map(response => response with
        {
            WaitedMs = waited,
            CompletionSummary = $"Waited {waited / 1000.0:0.#}s for another parse of this project. {response.CompletionSummary}".TrimEnd(),
        }) : outcome;
    }

    private static SecondPassReport? ReportSecondPass(TrialLimits? limits, BatchInvocationEvidence? invocation)
    {
        if (limits is null) return null;
        int? words = null, completed = null;
        if (invocation is not null)
        {
            var retry = invocation.StoppedWordRetry;
            var screen = invocation.SecondPassScreen;
            words = retry?.Stopped ?? screen?.Words ?? 0;
            completed = (screen?.Settled ?? 0) + (retry?.Recovered ?? 0);
        }
        return new SecondPassReport(limits.PerWordLimit is { } time ? (long)time.TotalMilliseconds : null,
            limits.PerWordParserWorkLimit, words, completed, words - completed);
    }

    private sealed class FinalizingProgress(Action<AssessmentProgress>? onProgress, int total)
    {
        private int _firstPass;
        private int _secondPass;
        private int _lastReported = -1;
        private readonly int _step = Math.Max(1, Math.Min(500, total / 100));

        public void FirstPassWordDone() { _firstPass++; Report(); }

        public void SecondPassWordDone() { _secondPass++; Report(); }

        private void Report()
        {
            // The two passes each cover the Selection once, so their average is the share of words finished.
            var completed = Math.Min(total, (_firstPass + _secondPass) / 2);
            if (completed - _lastReported >= _step) Report(completed);
        }

        public void Report(int completed)
        {
            _lastReported = completed;
            onProgress?.Invoke(new AssessmentProgress(AssessmentStage.Finalizing, completed, total,
                $"Preparing results: {completed:N0} of {total:N0} words"));
        }
    }

    private static void ClearParserRefusal(MotifDatabase database, string projectPath, SIL.Motif.Contract.Baselines.BaselineToken token)
    {
        if (TestPoints.ParserRefusalClearBusy.Value is { } busyFor &&
            string.Equals(MachineScope.FullPath(busyFor), MachineScope.FullPath(projectPath), HostPaths.Comparison))
            throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);
        new ParserRefusalRepository(database).Clear(token);
    }

    // No Baseline yet: capture and publish one. One already current: reuse it rather than recapturing.
    internal static CommandOutcome<BaselineCaptureResponse> EnsureBaseline(string projectPath, string managedRoot,
        ProjectLocator project, string workspaceKey, BaselineRepository baselines, bool requireExplicitRefresh = false,
        bool noBackground = false, CancellationToken cancellationToken = default)
    {
        var current = baselines.GetCurrentPublished(workspaceKey);
        if (requireExplicitRefresh && JobCommands.StaleBaselineRefusal(project, current, "Trial") is { } stale)
            return CommandOutcome<BaselineCaptureResponse>.Refused(stale);
        // A store that never saw an Apply cannot call its Baseline old; a different save time does.
        var savedSince = !requireExplicitRefresh && current is not null && File.Exists(project.FullFwDataPath) &&
            File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks != current.SourceLastWriteUtc.UtcDateTime.Ticks;
        if (current is null || savedSince)
            return BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath, noBackground), managedRoot,
                TimeProvider.System, cancellationToken);

        var held = File.Exists(project.FullFwDataPath + ".lock");
        return CommandOutcome<BaselineCaptureResponse>.Success(new BaselineCaptureResponse(
            current.Token, current.FwDataPath, current.SourceLastWriteUtc, held, ReusedExistingBytes: true));
    }

    private static Refusal ParserUnavailable(string projectPath, string message, bool executableMissing = false) => new(
        "assess.parser-unavailable", FailureReason.Refused, message,
        ParserNotFoundFact.Mark(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["projectPath"] = projectPath }, executableMissing));

    private static Refusal Cancelled(string projectPath) => new(
        "assessment.cancelled", FailureReason.Cancelled,
        "The Assessment run was cancelled; no Assessments were recorded.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["projectPath"] = projectPath });

    internal static ParserReading ReadStoredAnalysis(
        LcmCache cache, string projectName, ApprovedMorphology analysis, string opinion,
        Func<FieldWorksLinkTarget?, string?>? liveLink = null)
    {
        var morphs = analysis.Morphs.Select(morph =>
            new ParseMorph(morph.Form, morph.Msa, morph.InflType, GuessedString: null)).ToArray();
        var objects = cache.ServiceLocator.ObjectRepository;
        var stored = CanonicalId.TryParse(analysis.SourceAnalysisId, out var id) &&
            objects.TryGetObject(id.ToGuid(), out var found) ? found as IWfiAnalysis : null;
        return new ParserReading(ParserReadingReader.ReadMorphs(cache, projectName, morphs, liveLink))
        {
            StoredAnalysisId = analysis.SourceAnalysisId,
            StoredAnalysisOpinion = opinion,
            Identity = analysis,
            Signature = stored is null ? null : ReadingSignatureReader.Read(stored),
        };
    }

    private static (string CompletionSummary, string CorrectnessStatus) SummarizeRecordedWords(IReadOnlyList<AssessedWord> words)
    {
        var completedCount = 0;
        var incompleteCount = 0;
        var skippedCount = 0;
        var refusalOrder = new List<string>();
        var refusalCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var hasCorrectness = false;
        var matchedSum = 0;
        var expectedSum = 0;
        var coveredCount = 0;
        var unmatchedCount = 0;
        var unavailableCount = 0;
        var noExpectationsCount = 0;

        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var isIncomplete = word.IsIncomplete || AssessmentWordRows.IsIncomplete(word.Outcome, word.Morphology);
            var refusal = ParserRefusals.Of(word.Morphology, word.Outcome);
            if (isIncomplete) incompleteCount++;
            else if (refusal is null) completedCount++;
            if (refusal is not null)
            {
                skippedCount++;
                if (!refusalCounts.TryGetValue(refusal.Reason, out var existing))
                    refusalOrder.Add(refusal.Reason);
                refusalCounts[refusal.Reason] = existing + 1;
            }
            if (word.Correctness is { } correctness)
            {
                hasCorrectness = true;
                matchedSum += correctness.Matched;
                expectedSum += correctness.Expected;
                if (correctness.Status == "covered") coveredCount++;
                else if (correctness.Status == "unmatched") unmatchedCount++;
                if (correctness.Unavailable.Count > 0 || word.Morphology?.InvalidShape == true) unavailableCount++;
                if (correctness.Expected == 0) noExpectationsCount++;
            }
            else if (word.Morphology?.InvalidShape == true)
            {
                unavailableCount++;
            }
        }

        var summary = AssessmentWordRows.CompletionSummary(completedCount, incompleteCount, skippedCount);
        if (skippedCount > 0)
            summary += " " + string.Join(" ", refusalOrder.Select(reason =>
                $"{refusalCounts[reason]:N0} {(refusalCounts[reason] == 1 ? "word" : "words")}: {reason}"));
        var correctnessStatus = FormatCorrectnessStatus(hasCorrectness, matchedSum, expectedSum,
            coveredCount, unmatchedCount, unavailableCount, noExpectationsCount);
        return (summary, correctnessStatus);
    }

    private static string FormatCorrectnessStatus(bool hasCorrectness, int matchedSum, int expectedSum,
        int coveredCount, int unmatchedCount, int unavailableCount, int noExpectationsCount) =>
        hasCorrectness
            ? $"{matchedSum}/{expectedSum} approved readings matched; " +
              $"{coveredCount} words covered; {unmatchedCount} unmatched; " +
              $"{unavailableCount} with unavailable evidence; " +
              $"{noExpectationsCount} without approved expectations. " +
              "Search completion is reported separately for each word."
            : "Correctness unavailable: this Assessment did not collect approved morphology comparisons.";

    private static HashSet<string> CollectRawExplicitWords(
        SelectionComposition composition,
        ProjectConfiguration configuration,
        ProjectLocator project,
        NamedSelectionRepository? namedSelections)
    {
        var explicitWords = new HashSet<string>(StringComparer.Ordinal);
        // Any words pasted/listed via --words are explicit (tier (a)).
        foreach (var word in composition.Descriptor.PastedWords)
            explicitWords.Add(word);
        // Declared gate word sets are also explicit (tier (a)).
        explicitWords.UnionWith(DeclaredGateWords.Collect(configuration, project, namedSelections));
        return explicitWords;
    }

    private static SelectionComposition NarrowComposition(SelectionComposition composition, IReadOnlyList<string> words)
    {
        var narrowed = SIL.Motif.Host.Corpus.Selection.Create(
            composition.Selection.Name, words, composition.Selection.Provenance);
        var narrowedDescriptor = composition.Descriptor with
        {
            PastedWords = composition.Descriptor.PastedWords.Where(narrowed.Words.Contains).ToArray(),
            ResolvedWords = narrowed.Words,
            ResolvedSha256 = narrowed.Sha256,
        };
        return composition with
        {
            Selection = narrowed,
            Descriptor = narrowedDescriptor with
            {
                DescriptorSha256 = SIL.Motif.Contract.Canonicalization.SelectionDescriptorDigest.Compute(narrowedDescriptor),
            },
        };
    }

    private static IReadOnlyList<AssessedWord> ReadServedCoverageRows(
        AssessmentRepository assessments, IReadOnlyList<string> servedIds, IReadOnlySet<string> wantedForms)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<AssessedWord>(wantedForms.Count);
        foreach (var id in servedIds)
        {
            var header = assessments.GetHeader(id);
            if (header is null || header.Kind != AssessmentKind.Coverage.ToStoredKind()) continue;
            var record = assessments.Get(id);
            if (record.Words is null) continue;
            foreach (var word in record.Words)
                if (wantedForms.Contains(word.Word) && seen.Add(word.Word))
                    rows.Add(word);
        }
        return rows;
    }

    private static AssessmentWordResult[] BuildServedWordResults(
        IReadOnlyList<AssessedWord> servedRows, bool includeWordRows, LcmCache? postBaselineReaderCache,
        ProjectLocator project, SIL.Motif.Contract.Baselines.BaselineToken baselineToken,
        IReadOnlyList<Guid> textIds, string projectName, string? baselineFwDataPath = null)
    {
        if (!includeWordRows || servedRows.Count == 0) return [];
        if (postBaselineReaderCache is not null)
            return EnrichServedRows(servedRows, postBaselineReaderCache, project, baselineToken, textIds, projectName);
        if (baselineFwDataPath is null)
            return servedRows.Select(AssessmentWordRows.FromRecorded).ToArray();
        using var reader = BaselineReadScope.Open(baselineFwDataPath);
        return EnrichServedRows(servedRows, reader.Cache, project, baselineToken, textIds, projectName);
    }

    private static AssessmentWordResult[] EnrichServedRows(
        IReadOnlyList<AssessedWord> servedRows, LcmCache cache, ProjectLocator project,
        SIL.Motif.Contract.Baselines.BaselineToken baselineToken, IReadOnlyList<Guid> textIds, string projectName)
    {
        var words = servedRows.Select(AssessmentWordRows.FromRecorded).ToArray();
        var judgments = WordJudgments.Read(cache, project, baselineToken, servedRows.Select(r => r.Word).ToArray(), textIds, true);
        var closedCategories = ParserReadingReader.ClosedCategories(cache);
        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];
            var readings = word.Morphology is null ? null
                : ParserReadingReader.Read(cache, projectName, word.Morphology, judgments.Navigation.LinkFor, closedCategories);
            var storedAnalyses = judgments.Stored!.Analyses[word.Word];
            var row = word with
            {
                Readings = readings,
                TryWordLink = judgments.Stored.WordLinks.GetValueOrDefault(word.Word),
                HasNoWordform = !judgments.Stored.PresentWords.Contains(word.Word),
                WordWritingSystem = judgments.Stored.WordWritingSystems.GetValueOrDefault(word.Word),
                ScriptSpelling = judgments.Stored.ScriptSpellings.GetValueOrDefault(word.Word),
                ExpectedAnalysis = AssessmentWordRows.ExpectedAnalysis(storedAnalyses),
                StoredAnalyses = storedAnalyses,
                StoredAnalysesAvailable = true,
            };
            words[i] = row with { FixFirst = AssessmentWordRows.FixFirst(row), Comparison = CompareSemantics.Compare(row) };
        }
        return words;
    }

    private static string ResolveProductVersion() => MotifProductVersion.CurrentText;


    // A later Apply composes coverage on a measurement of the same grammar, whichever Baseline it ran on.
    private static List<NewAssessmentRecord> WithGrammarDigest(List<NewAssessmentRecord> records,
        BatchInvocationEvidence invocation, string parserPath, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(parserPath) || !File.Exists(invocation.SourcePath) ||
                !ListedStemGuesses.NamesFile(invocation.ExecutableBytesSha256, parserPath)) return records;
            var digest = ProposalCommands.ReadAppliedDigest(parserPath, invocation.SourcePath!, "assess-grammar-digest",
                cancellationToken);
            if (digest is null) return records;
            var stamped = invocation with
            {
                GrammarDigest = digest,
                GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
            };
            return [.. records.Select(record => record with
            {
                Material = record.RequireWordMaterial() with { Invocation = stamped },
            })];
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            System.Diagnostics.Trace.TraceWarning("The assessed grammar's digest could not be read: {0}", exception.Message);
            return records;
        }
    }
}

/// <summary>
/// Defers parser discovery until the command has validated the project and Selection. Callers must read
/// <see cref="SupportedKinds"/> or call <see cref="ProduceAsync(AssessmentScope, string, CancellationToken)"/> only after that validation. A discovery
/// failure is surfaced as <see cref="AssessorUnavailableException"/>.
/// </summary>
internal sealed class LazyPanGlossAssessor : IAssessor
{
    private readonly Func<IAssessor> _factory;
    private readonly Action<IReadOnlyList<ParseWordEvidence>>? _onPartial;
    private readonly Action<IReadOnlyList<string>, string?>? _onDispatched;
    private IAssessor? _built;

    public LazyPanGlossAssessor(Func<IAssessor> factory, Action<IReadOnlyList<ParseWordEvidence>>? onPartial = null,
        Action<IReadOnlyList<string>, string?>? onDispatched = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _onPartial = onPartial;
        _onDispatched = onDispatched;
    }

    /// <inheritdoc />
    public string Name => PanGlossAssessor.AssessorName;

    /// <inheritdoc />
    public IReadOnlyList<AssessmentKind> SupportedKinds => Resolve().SupportedKinds;

    /// <inheritdoc />
    public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
        AssessmentScope scope, string exportedCandidate, CancellationToken cancellationToken) =>
        Resolve().ProduceAsync(scope, exportedCandidate, cancellationToken);

    public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
        AssessmentScope scope, string exportedCandidate, Action<TrialWordProgress> onProgress,
        CancellationToken cancellationToken) =>
        Resolve().ProduceAsync(scope, exportedCandidate, onProgress, cancellationToken);

    public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
        AssessmentScope scope, string exportedCandidate, Action<TrialWordProgress> onProgress,
        Action<bool>? onAdmissionWait, CancellationToken cancellationToken) =>
        Resolve() is PanGlossAssessor parser && (_onPartial is not null || _onDispatched is not null)
            ? parser.ProduceAsync(scope, exportedCandidate, onProgress, onAdmissionWait, cancellationToken, null, _onPartial, _onDispatched)
            : Resolve().ProduceAsync(scope, exportedCandidate, onProgress, onAdmissionWait, cancellationToken);

    // A missing parser is the Assessor's own unavailability, not a fresh failure mode this wrapper invents.
    private IAssessor Resolve()
    {
        try
        {
            return _built ??= _factory();
        }
        catch (ParserUnavailableException exception)
        {
            throw new AssessorUnavailableException(Name, exception.Message)
            {
                ExecutableMissing = exception.ExecutableMissing,
            };
        }
    }
}
