using SIL.Motif.Host.Assess;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Records the Baseline side of a Trial: it assesses the Trial's words on the project as it stands, before the
/// Proposal is tried, so the Trial can later be compared with the human decisions FieldWorks holds.
/// </summary>
public static class TrialBaselines
{
    internal delegate CommandOutcome<AssessCommandResponse> BeforeAssessor(IReadOnlyList<string> words, TrialLimits? limits,
        string? writingSystemId, Action<IReadOnlyList<ParseWordEvidence>> onPartial, IReadOnlyCollection<string> protect,
        Action<IReadOnlyList<string>, string?> onDispatched);

    /// <summary>Lets a test split a Trial's Before measurement into writing-system partitions without a captured review.</summary>
    internal static readonly AsyncLocal<IReadOnlyList<ReviewParsePartition>?> PartitionsForTests = new();

    /// <summary>Assesses the words, or the project's default Selection when none are named.</summary>
    public static CommandOutcome<AssessCommandResponse> Assess(string projectPath, IReadOnlyList<string> words,
        string managedRoot, string? parserPath, CancellationToken cancellationToken, bool noBackground = false,
        string? maxWords = null, bool defaultToAll = true, bool noStore = false) =>
        Assess(projectPath, words, managedRoot, parserPath, cancellationToken, null, noBackground: noBackground,
            maxWords: maxWords ?? (defaultToAll ? "all" : null), noStore: noStore);

    /// <summary>Measures the before words under the deterministic limits chosen for their Trial.</summary>
    internal static CommandOutcome<AssessCommandResponse> Assess(string projectPath, IReadOnlyList<string> words,
        string managedRoot, string? parserPath, CancellationToken cancellationToken, TrialLimits? limits,
        ProjectParseLease? admission = null, string? writingSystemId = null,
        Action<IReadOnlyList<ParseWordEvidence>>? onPartial = null, IReadOnlyCollection<string>? alsoProtect = null,
        Action<IReadOnlyList<string>, string?>? onDispatched = null, bool requireExplicitRefresh = false,
        bool noBackground = false, bool includeWordRows = true, int? budgetSeconds = null, string? maxWords = "all",
        bool noStore = false) =>
        AssessCommand.AssessWithLimits(new AssessRequest(projectPath,
            words.Count == 0 ? null : new SelectionRequest(false, [], words, false, null), NoBackground: noBackground,
            BudgetSeconds: budgetSeconds, MaxWords: maxWords, NoStore: noStore),
            managedRoot, parserPath ?? PanGlossExecutable.TryLocate(), null, cancellationToken, limits, recordBudgetStop: false,
            admission: admission, reuseBefore: true, writingSystemId: writingSystemId, onPartial: onPartial,
            alsoProtect: alsoProtect, onDispatched: onDispatched, requireExplicitRefresh: requireExplicitRefresh,
            includeWordRows: includeWordRows, followScopeCollect: true);

    /// <summary>
    /// Parses words that have no saved Baseline parse under a Trial's limits and saves them as a standalone Assessment.
    /// Nothing is reused: stored evidence that could serve them leaves them without a row the budget rule reads.
    /// </summary>
    internal static CommandOutcome<AssessCommandResponse> MeasureMissingRows(EnqueueTrialRequest request,
        IReadOnlyList<string> words, string managedRoot, string? parserPath, TrialLimits? limits, ProjectParseLease? admission,
        BaselineToken screened, bool requireExplicitRefresh, CancellationToken cancellationToken) =>
        AssessCommand.AssessWithLimits(new AssessRequest(request.FwDataPath,
            new SelectionRequest(false, [], words, false, null), NoBackground: request.NoBackground,
            BudgetSeconds: request.BudgetSeconds, MaxWords: "all"),
            managedRoot, parserPath ?? PanGlossExecutable.TryLocate(), null, cancellationToken, limits, recordBudgetStop: false,
            admission: admission, requireExplicitRefresh: requireExplicitRefresh, includeWordRows: false,
            repair: new BaselineRowRepairRun(screened));

    /// <summary>
    /// Takes the project's parse admission for a Trial's before-side measurement, queuing behind a running parse for up to
    /// <see cref="Contention.Budgets.ProjectParseQueued"/> and saying so through <paramref name="onProgress"/>.
    /// <paramref name="enqueue"/> receives the admission (null when the Trial names its Baselines) and the milliseconds waited
    /// (null when it did not wait).
    /// </summary>
    internal static CommandOutcome<T> WithAdmission<T>(EnqueueTrialRequest request,
        Func<ProjectParseLease?, long?, CommandOutcome<T>> enqueue, Action? onAdmitted = null,
        Action<string>? onProgress = null, CancellationToken cancellationToken = default) where T : class?
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.BaselineAssessmentIds is not null) return enqueue(null, null);
        return ProjectStoreCommand.RunShared(request.FwDataPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            if (cancellationToken.IsCancellationRequested) return CommandOutcome<T>.Refused(WaitCancelled());
            var (admission, waitedMs, refusal) = Contention.AwaitQueuedParseLease(
                database,
                () => onProgress?.Invoke("Another parse is running for this project; waiting for it to finish before starting the Trial..."),
                WaitCancelled,
                cancellationToken,
                elapsed => ProjectParseLease.BusyRefusal(elapsed,
                    SIL.Motif.Host.PanGloss.PanGlossSlotWait.DescribeProjectHolder(request.FwDataPath), "Run the Trial again"));
            if (refusal is not null) return CommandOutcome<T>.Refused(refusal);
            using (admission!)
            {
                var outcome = enqueue(admission, waitedMs);
                // Started after the before-side Assessments are written, so its cold start cannot lock them out.
                if (outcome.Succeeded) onAdmitted?.Invoke();
                return outcome;
            }
        });
    }

    private static Refusal WaitCancelled() => new(RefusalCodes.AssessmentCancelled, FailureReason.Cancelled,
        "The Trial was cancelled while it waited for another parse of this project; nothing was queued.");

    internal static CommandOutcome<BaselineCaptureResponse> EnsureCurrentBaseline(EnqueueTrialRequest request,
        string managedRoot, bool requireExplicitRefresh = false, CancellationToken cancellationToken = default) =>
        ProjectStoreCommand.Run(request.FwDataPath, MotifProductVersion.CurrentText, (database, project) =>
            AssessCommand.EnsureBaseline(request.FwDataPath, managedRoot, project,
                ProjectWorkspaceKey.Compute(project), new SIL.Motif.Worker.Baselines.BaselineRepository(database),
                requireExplicitRefresh, request.NoBackground, cancellationToken));

    internal static Refusal? RequireDefault(EnqueueTrialRequest request)
    {
        var selection = ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
            new NamedSelectionRepository(database).GetDefault() is null
                ? CommandOutcome<SelectionPresent>.Refused(new Refusal("selection.default-missing", FailureReason.Refused,
                    WordPopulation.NoDefaultSelectionMessage(
                        "`--scope all` for the whole corpus, or `assess --words <file>`")))
                : CommandOutcome<SelectionPresent>.Success(new SelectionPresent()));
        return selection.Refusal;
    }

    /// <summary>
    /// Queues a Trial that carries its Baseline Assessments, so the Trial comparison has a before side.
    /// Words are resolved the way <see cref="JobCommands.EnqueueTrial"/> resolves them, then measured first.
    /// </summary>
    internal static CommandOutcome<JobEnqueuedResponse> EnqueueWithBaseline(EnqueueTrialRequest request,
        Func<IReadOnlyList<string>, CommandOutcome<AssessCommandResponse>> assess,
        string? expectedParserPath = null) =>
        EnqueueWithBaseline(request, (words, _) => assess(words), expectedParserPath);

    /// <summary>Passes one frozen limit policy to the before measurement and the queued Trial.</summary>
    internal static CommandOutcome<JobEnqueuedResponse> EnqueueWithBaseline(EnqueueTrialRequest request,
        Func<IReadOnlyList<string>, TrialLimits?, CommandOutcome<AssessCommandResponse>> assess,
        string? expectedParserPath = null, ProjectParseLease? admission = null, CancellationToken cancellationToken = default) =>
        EnqueueWithBaseline(request, (words, limits, _, _, _, _) => assess(words, limits), expectedParserPath, admission, cancellationToken);

    internal static CommandOutcome<JobEnqueuedResponse> EnqueueWithBaseline(EnqueueTrialRequest request,
        BeforeAssessor assess,
        string? expectedParserPath = null, ProjectParseLease? admission = null,
        CancellationToken cancellationToken = default, Action<string>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (JobCommands.InvalidTrialWords(request) is { } invalid)
            return CommandOutcome<JobEnqueuedResponse>.Refused(invalid);
        if (request.BaselineAssessmentIds is not null)
            return (BaselineMismatch(request) ?? UnmeasuredDeclared(request)) is { } unusable
                ? CommandOutcome<JobEnqueuedResponse>.Refused(unusable)
                : JobCommands.EnqueueTrialAdmitted(request, expectedParserPath, admission);
        return JobCommands.WithReviewInputLease(request, (leased, onPinned) => EnqueueWithBaselineGuarded(leased, assess,
            expectedParserPath, admission, cancellationToken, onPinned, onProgress));
    }

    /// <summary>Reruns a before-side assess while the store is busy; the wait holds the parse lease.</summary>
    // A busy attempt may leave an Assessment; the rerun reuses it or the prune drops it.
    private static CommandOutcome<AssessCommandResponse> AssessRetryingBusy(
        string fwDataPath, Func<CommandOutcome<AssessCommandResponse>> attempt, Action beforeRetry, CancellationToken cancellationToken) =>
        Contention.RunStoreOutcome(
            Contention.Budgets.TrialBeforeAssess,
            attempt,
            retryBusyOutcome: false,
            onBusyRetry: (exception, pause, retryNumber, retryCount) =>
                ProjectDiagnosticLog.AppendLine(fwDataPath,
                    $"Trial before side: the store is busy ({exception.Message}); retry {retryNumber} of {retryCount} in {pause.TotalSeconds:0.#} s."),
            beforeRetry: beforeRetry,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Why a Trial did not start: the cause's own refusal, with what repairs it where it does not say. A busy or
    /// cancelled start is returned as it is.
    /// </summary>
    internal static Refusal NotStarted(Refusal cause, string fwDataPath, bool capturing)
    {
        if (cause.Reason is FailureReason.Busy or FailureReason.Cancelled || cause.Code == RefusalCodes.ChangeRefreshRequired)
            return cause;
        var nonBaseline = cause.Code is RefusalCodes.AssessParserUnavailable or "selection.default-missing" or
            "config.invalid" or "project.not-found";
        var memoryKill = cause.Code is RefusalCodes.AssessParserMemoryLimit ||
            cause.Code == RefusalCodes.AssessOutOfMemory &&
            (cause.Facts.GetValueOrDefault("setting") == SIL.Motif.Contract.Settings.MotifSettings.ParserMemoryLimit ||
                cause.Message.Contains(SIL.Motif.Contract.Settings.MotifSettings.ParserMemoryLimit, StringComparison.Ordinal));
        var outOfTime = cause.Reason == FailureReason.StoppedByBudget;
        var next = cause.Code switch
        {
            "baseline.source-incomplete" => " Next: save the project and close it in FieldWorks, then rerun the Trial.",
            RefusalCodes.BaselineCopyUnloadable => $" Next: check that FieldWorks opens `{fwDataPath}`, then rerun the Trial.",
            RefusalCodes.AssessBaselineChanged => " Next: rerun the Trial so it captures and measures the current Baseline.",
            RefusalCodes.TrialBaselineUnavailable => " Next: resolve the parse failure and rerun the Trial.",
            // These name their own repair.
            RefusalCodes.AssessParserUnavailable or "selection.default-missing" or RefusalCodes.BaselineNewerLayout or
                "config.invalid" or "project.not-found" => "",
            _ when memoryKill || outOfTime => "",
            _ when capturing => $" Next: run `motif baseline capture --project \"{fwDataPath}\"` to see the full error.",
            _ => " Next: fix that, then rerun the Trial.",
        };
        var prefix = nonBaseline ? "Trial not started: " : "Trial not started: no usable Baseline. ";
        return new Refusal(cause.Code, cause.Reason, prefix + cause.Message + next, cause.Facts,
            cause.ParserDiagnostic);
    }

    /// <summary>Whether a Trial worked out which words its change reaches and found none, with none left unmeasured.</summary>
    internal static bool WorkedOutEmpty(TrialAffected? affected) =>
        affected is { Universe: TrialUniverse.Affected, Count: 0, NoBaselineRow: 0 };

    private static CommandOutcome<JobEnqueuedResponse> EnqueueWithBaselineGuarded(EnqueueTrialRequest request,
        BeforeAssessor assess,
        string? expectedParserPath, ProjectParseLease? admission,
        CancellationToken cancellationToken, Action<IDisposable>? onPinned = null, Action<string>? onProgress = null)
    {
        var proposal = JobCommands.FreezeTrialProposal(request);
        if (!proposal.Succeeded) return CommandOutcome<JobEnqueuedResponse>.Refused(proposal.Refusal!);
        request = proposal.Value!;
        var resolved = JobCommands.ResolveTrialWords(request);
        if (!resolved.Succeeded) return CommandOutcome<JobEnqueuedResponse>.Refused(resolved.Refusal!);
        var words = resolved.Value;
        // A Trial of the default Selection freezes the Texts it measures and the Texts it keeps out as it is queued.
        if (words is null && !request.AllWords && request.FrozenSelection is null)
        {
            request = request with { FrozenSelection = JobCommands.FreezeDefaultSelection(request.FwDataPath, request.ProductVersion) };
            if (request.FrozenSelection is null && request.ReviewInputs is null &&
                ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
                    JobCommands.UnresolvedExclusionRefusal(database) is { } unresolved
                        ? CommandOutcome<SelectionPresent>.Refused(unresolved)
                        : CommandOutcome<SelectionPresent>.Success(new SelectionPresent())).Refusal is { } excluded)
                return CommandOutcome<JobEnqueuedResponse>.Refused(excluded);
        }
        // Declared words join inside ReviewTrialCapture so it knows which words only declarations name.
        var frozen = JobCommands.FreezeTrialLimitsForReuse(request, expectedParserPath);
        if (!frozen.Succeeded) return CommandOutcome<JobEnqueuedResponse>.Refused(frozen.Refusal!);
        request = frozen.Value!;
        // The Baseline is copied and loaded once for the review capture and every Baseline measurement that follows.
        using var sharedBaselineRead = BaselineReadScope.Begin();
        var captured = CostTally.Time("review-capture", () => ReviewTrialCapture.Capture(request, words, expectedParserPath, onPinned));
        if (!captured.Succeeded) return CommandOutcome<JobEnqueuedResponse>.Refused(captured.Refusal!);
        request = captured.Value!;
        if (request.ReviewInputs is not null || request.Words is not null) words = request.Words;
        IReadOnlyList<ReviewParsePartition> partitions = PartitionsForTests.Value ?? (request.ReviewSnapshot is { } review
            ? ReviewInputPartitions.Create(review) : [new ReviewParsePartition(null, words ?? [], [])]);
        if (partitions.Count == 0) partitions = [new ReviewParsePartition(null, words ?? [], [])];
        // Declared sets repeat the text's spellings; the parser is asked each once for the whole side.
        using var sharedParses = SharedParses.Begin();
        var assessmentIds = new List<string>();
        var baselines = new List<ReviewBaselinePartition>();
        var measured = new List<(IReadOnlyList<string> CaseKeys, IReadOnlyList<string> AssessmentIds)>();
        var partialRows = new List<TrialReviewObservation>();
        var dispatched = new List<TrialBeforeDispatch>();
        var beforeStarted = 0L;
        var beforeSeconds = 0.0;
        var beforeWaitSeconds = 0.0;
        var (secondPassWords, secondPassSeconds) = (0, 0.0);
        var (beforeProcesses, beforeWordsParsed, beforeWordsScreened, beforeScreenQueries) = (0L, 0L, 0L, 0L);
        var allReused = true;
        var measuredAny = false;
        var reusedWords = 0;
        var parsedWords = 0;
        string? refusal = null;
        var reported = false;
        // Assess reads [] as the default Selection; a set not worked out keeps that fallback.
        var nothingAffected = words is { Count: 0 } && WorkedOutEmpty(request.Affected);
        foreach (var partition in partitions)
        {
            if (nothingAffected && partition.Words.Count == 0) continue;
            beforeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var partitionWait = new SlotWaitTimer();
            using var observeBeforeWait = PanGlossSlotWait.ObserveAdmissionWaits(partitionWait.Observe);
            var rowsBefore = partialRows.Count;
            var dispatchedBefore = dispatched.Count;
            var measuredAnyBefore = measuredAny;
            using var partitionCost = CostTally.Start(mergeIntoOuter: true);
            CommandOutcome<AssessCommandResponse> before;
            try { before = AssessRetryingBusy(request.FwDataPath, () => assess(partition.Words, request.Limits, partition.WritingSystemId, rows =>
            {
                measuredAny |= rows.Count > 0;
                if (request.ReviewSnapshot is not { } snapshot) return;
                var measuredWords = rows.Select(TrialReviewEvidence.PartialWord).ToArray();
                var observed = TrialReviewEvidence.Observe(snapshot, partition.CaseKeys, measuredWords)
                    .ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
                if (request.ReviewBeforeExpansions is { Count: > 0 } expansions)
                {
                    var byForm = rows.ToDictionary(row => row.Word, StringComparer.Ordinal);
                    var keys = partition.CaseKeys.ToHashSet(StringComparer.Ordinal);
                    foreach (var item in snapshot.Cases)
                    {
                        if (!keys.Contains(item.CaseKey) || !expansions.TryGetValue(item.CaseKey, out var form) ||
                            !byForm.TryGetValue(form, out var reading)) continue;
                        // A word shared from an earlier list arrives before its expansion does.
                        var original = observed.GetValueOrDefault(item.CaseKey) ??
                            partialRows.LastOrDefault(row => row.CaseKey == item.CaseKey) ??
                            new(item.CaseKey, item.Word, "not-measured", null);
                        observed[item.CaseKey] = original with { ExpandedForms = [reading] };
                    }
                }
                partialRows.AddRange(observed.Values);
            }, assessmentIds, (batchWords, executable) =>
                dispatched.Add(new(partition.WritingSystemId, executable) { Words = batchWords.ToArray() }))
                , () =>
                {
                    // Only this partition's failed attempt is dropped; earlier partitions' results and protected ids stay.
                    sharedParses.Discard();
                    partialRows.RemoveRange(rowsBefore, partialRows.Count - rowsBefore);
                    dispatched.RemoveRange(dispatchedBefore, dispatched.Count - dispatchedBefore);
                    measuredAny = measuredAnyBefore;
                }, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return CommandOutcome<JobEnqueuedResponse>.Refused(NotStarted(new Refusal(RefusalCodes.TrialBaselineUnavailable,
                    FailureReason.Refused, "The words could not be parsed: " + exception.Message), request.FwDataPath, capturing: false));
            }
            finally
            {
                beforeProcesses += partitionCost.ParserProcesses;
                beforeWordsParsed += partitionCost.WordsParsed;
                beforeWordsScreened += partitionCost.WordsScreened;
                beforeScreenQueries += partitionCost.ScreenQueries;
            }
            if (!before.Succeeded)
            {
                var cause = before.Refusal!;
                if (cause.Code is RefusalCodes.ChangeRefreshRequired or RefusalCodes.PanGlossSlotsBusy)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(cause);
                // A Trial with no words measures nothing on either side, so it needs no before side and is never green.
                if (partition.Words.Count == 0 && partition.CaseKeys.Count == 0 && cause.Code == "selection.default-missing" &&
                    (words is not null || request.ReviewSnapshot is not null))
                    return JobCommands.EnqueueTrialAdmitted(ReleasedRead(request), expectedParserPath, admission);
                var killed = cause.Code is RefusalCodes.AssessParserKilled or RefusalCodes.AssessOutOfMemory;
                var stopped = killed || cause.Reason == FailureReason.StoppedByBudget || request.ReviewSnapshot is not null &&
                    (cause.Reason == FailureReason.Cancelled || cause.Code == RefusalCodes.AssessParserMemoryLimit);
                // A stop is recorded as a Trial only once some word has a result to compare with.
                measuredAny |= assessmentIds.Count > 0 ||
                    cause.Facts.TryGetValue("wordsDone", out var done) && int.TryParse(done, out var count) && count > 0;
                return stopped && measuredAny
                    ? JobCommands.EnqueueStoppedTrial(ReleasedRead(RetainBefore(cause.Code) with { Words = words }), expectedParserPath, cause)
                    : CommandOutcome<JobEnqueuedResponse>.Refused(NotStarted(cause, request.FwDataPath, capturing: false));
            }
            sharedParses.Commit();
            var waitedThisPartition = partitionWait.ElapsedSeconds;
            beforeWaitSeconds += waitedThisPartition;
            beforeSeconds += Math.Max(0, System.Diagnostics.Stopwatch.GetElapsedTime(beforeStarted).TotalSeconds - waitedThisPartition);
            allReused &= before.Value!.ReusedEvidence;
            if (before.Value!.SecondPassTime is { } second)
                (secondPassWords, secondPassSeconds) = (secondPassWords + second.Words, secondPassSeconds + second.Seconds);
            if (before.Value!.ParseReuse is { } reuse)
            {
                reported = true;
                reusedWords += reuse.ReusedWords;
                parsedWords += reuse.ParsedWords;
                refusal ??= reuse.Refusal;
            }
            assessmentIds.AddRange(before.Value!.AssessmentIds);
            baselines.Add(new(partition.WritingSystemId, [], before.Value.AssessmentIds, before.Value.ServedAssessmentIds));
            measured.Add((partition.CaseKeys, [.. before.Value.AssessmentIds, .. before.Value.ServedAssessmentIds ?? []]));
        }
        // An Assessment counts every spelling it did not reuse, including one an earlier list on this side parsed.
        parsedWords -= Math.Min(parsedWords, sharedParses.SharedWords);
        var parsedAgain = parsedWords > 0 && refusal is not null &&
            Commands.Assess.BeforeAssessmentReuse.RefusesAKeptRun(refusal) ? refusal : null;
        if (parsedAgain is not null)
            onProgress?.Invoke($"The Before side was parsed again ({parsedWords:N0} words): {parsedAgain}");
        // Said before the changed grammar is parsed, so a caller can stop and declare the words.
        if (TrialOpenWords.Notice(request, measured) is { } openNotice)
        {
            if (request.OpenWords is { } kept) kept.Value = openNotice;
            onProgress?.Invoke(openNotice);
        }
        return JobCommands.EnqueueTrialAdmitted(ReleasedRead(request with
        {
            BeforeParsePhase = new TrialPhase(TrialPhaseNames.ParseBefore, Math.Round(beforeSeconds, 3))
                { Note = allReused && !nothingAffected ? TrialPhaseNames.Reused : null, Detail = BeforeParseDetail(request.AdoptedNetDetail,
                    reported ? new ParseReuseReport(reusedWords, parsedWords, refusal) : null),
                    Reason = parsedAgain,
                    Counts = CostTally.MakeParserCounts(beforeProcesses, beforeWordsParsed, beforeWordsScreened, beforeScreenQueries) },
            BeforeReuse = reported
                ? new SIL.Motif.Contract.Review.SideReuseCounts(reusedWords, parsedWords)
                    { ReuseRefusedReason = parsedAgain }
                : null,
            BeforeSecondPassPhase = secondPassWords == 0 ? null
                : new TrialPhase(TrialPhaseNames.SecondPassBefore, Math.Round(secondPassSeconds, 3)) { Words = secondPassWords },
            BeforeSlotWaitSeconds = beforeWaitSeconds > 0 ? Math.Round(beforeWaitSeconds, 3) : null,
            Words = request.ReviewSnapshot is null ? request.Words : words,
            BaselineAssessmentIds = assessmentIds,
            ReviewBaselines = request.ReviewSnapshot is null ? null : baselines,
            ReviewBeforeDispatches = dispatched.Count == 0 ? null : dispatched.ToArray(),
        }), expectedParserPath, admission);

        // The Baseline copy is released before the job is queued, so the worker never starts beside it.
        EnqueueTrialRequest ReleasedRead(EnqueueTrialRequest queued)
        {
            BaselineReadScope.ReleaseActiveCache();
            sharedBaselineRead.Dispose();
            return queued;
        }

        EnqueueTrialRequest RetainBefore(string code) => request.ReviewSnapshot is null ? request : request with
        {
            BaselineAssessmentIds = assessmentIds.ToArray(),
            ReviewBaselines = baselines.ToArray(),
            ReviewBeforeStopCode = code,
            ReviewBeforePartial = partialRows.ToArray(),
            ReviewBeforeDispatches = dispatched.ToArray(),
        };
    }

    /// <summary>Supplied Baseline Assessments must stand for the current Baseline, by the semantic identity reuse uses; null when each does.</summary>
    internal static Refusal? BaselineMismatch(EnqueueTrialRequest request)
    {
        const string Next = " Next: rerun the before side for the current Baseline, or omit the Baseline Assessment ids so the Trial measures it.";
        var checkedIds = ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            CommandOutcome<SelectionPresent> Refuse(string fact) => CommandOutcome<SelectionPresent>.Refused(
                new Refusal(RefusalCodes.JobBaselineAssessmentMismatch, FailureReason.Refused, fact + Next));
            var current = new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
            if (current is null) return Refuse("The project has no current Baseline, so the supplied Baseline Assessments cannot be matched to one.");
            var repository = new AssessmentRepository(database);
            var bindings = new SIL.Motif.Worker.Store.BeforeAssessmentBindingRepository(database);
            var stale = new List<string>();
            var rejected = SIL.Motif.Worker.Store.RejectedBeforeRuns.Read(database, current.Baseline.Token.SemanticIdentity);
            foreach (var id in request.BaselineAssessmentIds!)
            {
                AssessmentRecord record;
                try { record = repository.Get(id); }
                catch (KeyNotFoundException) { continue; }
                if (record.Invocation is { } run && rejected.Contains(run.InvocationId))
                    return Refuse($"The supplied Baseline Assessment {id} holds a row a fresh parse contradicted.");
                try { if (!bindings.MatchesBaseline(record, current.Baseline.Token)) stale.Add(id); }
                catch (Exception exception) when (exception is System.Text.Json.JsonException or ArgumentException) { stale.Add(id); }
            }
            return stale.Count == 0 ? CommandOutcome<SelectionPresent>.Success(new SelectionPresent())
                : Refuse("The supplied Baseline Assessment(s) " + string.Join(", ", stale.Take(10)) + (stale.Count > 10 ? ", ..." : "") +
                    " were not measured on the current Baseline's grammar, or their Baseline could not be read.");
        });
        return checkedIds.Refusal;
    }

    /// <summary>Supplied Baseline Assessments fix the before words, so a declared word they do not hold cannot be measured; null when each is held.</summary>
    internal static Refusal? UnmeasuredDeclared(EnqueueTrialRequest request)
    {
        var declared = TrialDeclaredWords.Of(request.ExpectedLosses, request.ExpectedGoldDoubled, request.ExpectedCapped, request.ExpectedGain, request.ExpectedOpen,
            request.ExpectedLostReadings);
        if (declared.Count == 0) return null;
        var held = ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var repository = new AssessmentRepository(database);
            var words = new HashSet<string>(StringComparer.Ordinal);
            var notFound = new List<string>();
            foreach (var id in request.BaselineAssessmentIds!)
            {
                try { words.UnionWith(repository.Get(id).Selection.Words.Select(word => word.Normalize(System.Text.NormalizationForm.FormD))); }
                catch (KeyNotFoundException) { notFound.Add(id); }
            }
            var missing = declared.Where(word => !words.Contains(word.Normalize(System.Text.NormalizationForm.FormD))).ToArray();
            return missing.Length == 0 ? CommandOutcome<SelectionPresent>.Success(new SelectionPresent())
                : CommandOutcome<SelectionPresent>.Refused(new Refusal(RefusalCodes.JobInvalidWords, FailureReason.InvalidArgument,
                    "The supplied Baseline Assessments fix the before words and do not hold " + missing.Length + " declared word(s): " +
                    string.Join(", ", missing.Take(10)) + (missing.Length > 10 ? ", ..." : "") +
                    (notFound.Count > 0 ? " (assessment not found: " + string.Join(", ", notFound) + ")" : "") +
                    ". Next: queue the Trial without supplied Baseline Assessments so it measures them, or drop those declarations."));
        });
        return held.Refusal;
    }

    private static string? BeforeParseDetail(string? adoptedNet, ParseReuseReport? reuse) =>
        adoptedNet is null ? reuse?.Describe() : reuse is null ? adoptedNet : adoptedNet + "; " + reuse.Describe();

    private sealed record SelectionPresent;
}
