using SIL.Motif.Host.PanGloss;
using SIL.Motif.Scripture;
using SIL.LCModel;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Affected;

/// <summary>What one computation of a Proposal's Affected Set made of the universe, for a read and for a Trial alike.</summary>
/// <param name="Set">The set.</param>
/// <param name="Universe">Every word of the Texts and the corpus, NFC.</param>
/// <param name="Screen">The screen's answer; null when the marks sent no query or the set is the whole corpus by another reason.</param>
/// <param name="MarksSent">The marked queries sent, once per side.</param>
/// <param name="TracedAgainst">The grammar the after side was read from.</param>
/// <param name="BuiltFrom">How that grammar was built.</param>
internal sealed record AffectedRun(AffectedSetResult Set, IReadOnlyList<UniverseWord> Universe, MarkedScreenRun? Screen, int MarksSent,
    string TracedAgainst, string BuiltFrom)
{
    /// <summary>Recomputes <see cref="Set"/> from the Baseline rows as they are now saved, with the same screen answers.</summary>
    public required Func<AffectedSetResult> Remeasure { get; init; }

    /// <summary>The change class seen by this run (<c>lexical</c> or <c>grammar</c>); null when not determined.</summary>
    public string? ScreenClass { get; init; }
}

/// <summary>The one computation of an Affected Set: <c>query affected</c> reads it and a Trial freezes it.</summary>
internal static class AffectedRunner
{
    /// <summary>The reason the set is the whole corpus when no saved Baseline parse exists to vouch for any word's budget.</summary>
    internal const string BaselineRowsMissing = "baseline-rows-missing";

    /// <summary>The words of every Active corpus, word-list and non-word Source, each under its Source id; none when the project declares none.</summary>
    internal static CommandOutcome<IReadOnlyList<SourceWords>> SourcesOf(string projectPath,
        Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>>? read = null)
    {
        var sourceWords = new List<SourceWords>();
        // Listed once, so a refused listing cannot pass for a project that has no Sources.
        var entries = (read ?? ProjectSources.Entries)(projectPath);
        // A project with no Baseline has no Sources to list.
        if (!entries.Succeeded)
            return entries.Refusal!.Code == RefusalCodes.BaselineMissing
                ? CommandOutcome<IReadOnlyList<SourceWords>>.Success(sourceWords)
                : CommandOutcome<IReadOnlyList<SourceWords>>.Refused(entries.Refusal);
        CommandOutcome<IReadOnlyList<SourceListEntry>> Listed(string _) => entries;
        if (!ProjectSources.Declares(projectPath, Listed, universe: true)) return CommandOutcome<IReadOnlyList<SourceWords>>.Success(sourceWords);
        var declared = ProjectSources.ResolveUniverse(projectPath, Listed);
        if (!declared.Succeeded) return CommandOutcome<IReadOnlyList<SourceWords>>.Refused(declared.Refusal!);
        foreach (var part in declared.Value!.Parts!)
        {
            try
            {
                var forms = CorpusWordList.LoadMany(CorpusWordList.SplitSources(part.Path),
                    FieldWorksWordSplitter.For(projectPath, new CorpusOptions()), out _).Words.Select(word => word.Form).ToArray();
                sourceWords.Add(new SourceWords(part.Id, part.Kind == SIL.Motif.Scripture.SourceKind.NonWord ? AffectedSet.NonWord : AffectedSet.Corpus, forms));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
            {
                return CommandOutcome<IReadOnlyList<SourceWords>>.Refused(new Refusal(RefusalCodes.QueryCorpusUnreadable, FailureReason.InvalidArgument,
                    $"Source '{part.Id}': {exception.Message}"));
            }
        }
        return CommandOutcome<IReadOnlyList<SourceWords>>.Success(sourceWords);
    }

    /// <summary>The corpus words: every wordform of the Texts and every word of the Sources.</summary>
    internal static IReadOnlyList<UniverseWord> CorpusWordsOf(LcmCache cache, IReadOnlyList<SourceWords> sources) =>
        AffectedSet.UniverseOf(LcmWordformCorpus.ExtractForms(cache), sources);

    /// <summary>The kinds a Baseline parse is saved under, measured against the limits a Trial runs under: the frozen ones of a Trial, never re-resolved.</summary>
    internal static IReadOnlyDictionary<string, BaselineWordBudget> BaselineBudgetOf(MotifDatabase database,
        SIL.Motif.Contract.Baselines.BaselineToken token, TrialLimits? limits)
    {
        var repository = new AssessmentRepository(database);
        return BaselineBudget.Read(
            repository,
            [AssessmentKind.Coverage.ToStoredKind(), AssessmentKind.Correctness.ToStoredKind()],
            limits is null ? null : new TrialBudget(limits.PerWordParserWorkLimit.Work, limits.PerWordLimit?.TotalMilliseconds),
            System.Text.Json.JsonSerializer.Serialize(token, SIL.Motif.Contract.MotifJson.CreateOptions()));
    }

    /// <summary>
    /// Computes the set of one Proposal against the current Baseline.
    /// </summary>
    /// <param name="database">The project store.</param>
    /// <param name="project">The project.</param>
    /// <param name="baseline">The current Baseline.</param>
    /// <param name="proposalId">The Proposal.</param>
    /// <param name="corpus">The words of every Active Source.</param>
    /// <param name="cancellationToken">Cancels the screens.</param>
    /// <param name="budget">The one time budget of the computation: the slot wait, both screen sides and the read of their rows spend it.</param>
    /// <param name="limits">The per-word limits the budget rules measure against: a Trial passes its frozen ones.</param>
    /// <param name="parseLeaseHeld">True when the caller already holds the project's parse admission, as a queued Trial does.</param>
    /// <param name="scope">One of <see cref="TrialUniverse.Scopes"/>: <c>auto</c> screens only when it pays, <c>all</c> never.</param>
    /// <param name="requireBaselineRows">True makes a project with no saved Baseline parse at all the whole corpus, since no word's budget can then be vouched for.</param>
    /// <param name="onProgress">Optional progress callback that receives screen and slot-wait notices.</param>
    internal static CommandOutcome<AffectedRun> Compute(MotifDatabase database, ProjectLocator project, BaselineRecord baseline,
        string proposalId, IReadOnlyList<SourceWords> corpus, TrialLimits? limits, AffectedBudget budget, bool parseLeaseHeld, bool requireBaselineRows,
        CancellationToken cancellationToken, string scope = TrialUniverse.ScopeAuto, Action<string>? onProgress = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);

        IReadOnlyList<OperationEnvelope> operations;
        IReadOnlyList<UniverseWord> universe;
        Dictionary<string, string> lowered;
        BatchParseImpact batchImpact;
        AffectedMarks marks;
        string tracedAgainst = "after Proposal " + proposalId;
        string builtFrom;
        MarkedScreenRun? screen = null;
        var marksSent = 0;
        ProposalAfterGrammar? afterGrammar = null;
        IMarkedScreenSource? reusableSource = null;
        try
        {
        using (var before = BaselineReadScope.Open(baseline.FwDataPath))
        {
            universe = CorpusWordsOf(before.Cache, corpus);
            lowered = LowercasedForms(universe, LowercasePass.ForCache(before.Cache));

            // Short-circuit 1: scope:all never needs the after-grammar or a screen.
            if (scope == TrialUniverse.ScopeAll)
            {
                screen = new MarkedScreenRun([], [], TrialAffectedFreeze.ScopeAll, "none needed", 0);
                return CommandOutcome<AffectedRun>.Success(BuildRun(database, baseline, limits, universe, lowered,
                    AffectedMarks.None, screen, 0, tracedAgainst, "skipped (scope:all)", requireBaselineRows));
            }

            var opsOutcome = OperationsOf(database, proposalId, before.Cache);
            if (!opsOutcome.Succeeded)
                return CommandOutcome<AffectedRun>.Refused(opsOutcome.Refusal!);
            operations = opsOutcome.Value!;
            batchImpact = ParseImpactRegistry.ClassifyBatch(operations, before.Cache);

            // Short-circuit 2: all operations provably parse-inert pre-apply (including safe senses & strata-free names).
            if (batchImpact.AllInert)
            {
                marks = BuildStaticMarks(batchImpact);
                return CommandOutcome<AffectedRun>.Success(BuildRun(database, baseline, limits, universe, lowered,
                    marks, null, 0, tracedAgainst, "skipped (parse-neutral)", requireBaselineRows, batchImpact.UnambiguousScreenClass));
            }

            // Short-circuit 3: any operation is statically unmarkable (wins over ListedStemGuessesRefused and cost skip).
            if (batchImpact.FirstUnmarkable is not null)
            {
                marks = BuildStaticMarks(batchImpact);
                return CommandOutcome<AffectedRun>.Success(BuildRun(database, baseline, limits, universe, lowered,
                    marks, null, 0, tracedAgainst, "skipped (unmarkable)", requireBaselineRows, batchImpact.UnambiguousScreenClass));
            }

            // Short-circuit 4: empty universe with no direct-word operations skips the after-grammar and screen.
            if (universe.Count == 0 && !batchImpact.Impacts.Any(impact =>
                !impact.IsInert && impact.MarkAction is GrammarMarkAction.DirectWords or GrammarMarkAction.AppendedText or GrammarMarkAction.SourceApproval))
            {
                marks = BuildStaticMarks(batchImpact);
                return CommandOutcome<AffectedRun>.Success(BuildRun(database, baseline, limits, universe, lowered,
                    marks, null, 0, tracedAgainst, "skipped (empty universe)", requireBaselineRows, batchImpact.UnambiguousScreenClass));
            }

            var maySendQueries = batchImpact.Impacts.Any(impact =>
                !impact.IsInert && impact.MarkAction is GrammarMarkAction.Follow or GrammarMarkAction.RuleOrder);
            var canPreSkipScreen = universe.Count > 0 && maySendQueries && !batchImpact.MayHaveWalkTimeInert;

            // Short-circuit 5: listed stem guesses refused skips the after-grammar and screen.
            if (canPreSkipScreen && ListedStemGuesses.RefusedFor(project.FullFwDataPath))
            {
                marks = BuildStaticMarks(batchImpact);
                screen = new MarkedScreenRun([], [], AffectedFallbacks.ListedStemGuessesRefused, NoMarkedScreenSource.Name, 0);
                return CommandOutcome<AffectedRun>.Success(BuildRun(database, baseline, limits, universe, lowered,
                    marks, screen, 0, tracedAgainst, "skipped (listed-stem-guesses-refused)", requireBaselineRows, batchImpact.UnambiguousScreenClass));
            }

            // Short-circuit 6: --scope auto cost check before building the after-grammar.
            if (canPreSkipScreen && scope == TrialUniverse.ScopeAuto)
            {
                var probe = AffectedSubject.OpenSource();
                if (probe is ICostedScreenSource costedProbe)
                {
                    var forms = universe.Select(word => word.Form).ToArray();
                    if (ScreenCostRule.TrySkipBeforeBuild(costedProbe, forms, batchImpact.UnambiguousScreenClass,
                            database, limits) is { } costSkipped)
                    {
                        (probe as IDisposable)?.Dispose();
                        marks = BuildStaticMarks(batchImpact);
                        return CommandOutcome<AffectedRun>.Success(BuildRun(database, baseline, limits, universe, lowered,
                            marks, costSkipped, 0, tracedAgainst, "skipped (cost)", requireBaselineRows, batchImpact.UnambiguousScreenClass));
                    }
                }
                reusableSource = probe;
            }

            CommandOutcome<ProposalAfterGrammar> resolved;
            try { resolved = ProposalAfterGrammar.Resolve(database, project, baseline, proposalId, linked.Token, keepOpen: true); }
            catch (OperationCanceledException) when (budget.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return CommandOutcome<AffectedRun>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                    $"The time budget ({budget.Total}) ran out building the after grammar; raise --budget-ms or set affected-budget-ms."));
            }
            if (!resolved.Succeeded) return CommandOutcome<AffectedRun>.Refused(resolved.Refusal!);
            afterGrammar = resolved.Value!;
            tracedAgainst = afterGrammar.TracedAgainst;
            builtFrom = afterGrammar.BuiltFrom;
            var (afterCache, afterOwnership) = afterGrammar.BorrowRead();
            using (afterOwnership)
            {
                marks = AffectedMarks.Compute(operations, before.Cache, afterCache);
            }
            afterGrammar.Close();
        }
        // The waits below have no known end, so no loaded project may outlive the read above.
        BaselineReadScope.ReleaseActiveCache();

        if (universe.Count > 0 && marks.Queries.Any() && marks.Unmarkable.FirstOrDefault() is null)
        {
            ProjectParseLease? parseLease = null;
            Refusal? leaseRefusal = null;
            try
            {
                if (!parseLeaseHeld && !budget.Exhausted)
                {
                    var leaseWait = Contention.AwaitParseLease(
                        database,
                        Contention.Budgets.ProjectParseQueued(),
                        linked.Token,
                        onCancelled: () =>
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            return ProjectParseLease.BusyRefusal();
                        });
                    if (leaseWait is ContentionWait<ProjectParseLease>.Held held) parseLease = held.Lease;
                    else leaseRefusal = ((ContentionWait<ProjectParseLease>.Refused)leaseWait).Refusal;
                }
            }
            catch (OperationCanceledException) when (budget.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
            using var heldLease = parseLease;
            var spent = budget.Exhausted || budget.Token.IsCancellationRequested;
            if (!parseLeaseHeld && parseLease is null && !spent)
                return CommandOutcome<AffectedRun>.Refused(leaseRefusal ?? ProjectParseLease.BusyRefusal());
            var noSlot = !parseLeaseHeld && parseLease is null;
            if (noSlot)
            {
                budget.MarkExceeded("setup");
                screen = new MarkedScreenRun([], [], AffectedBudget.TotalReason, "none (time budget)", 0);
            }
            var backend = noSlot ? null : reusableSource ?? AffectedSubject.OpenSource();
            reusableSource = null;
            try
            {
                if (backend is not null)
                {
                    var input = new MarkedScreenInput(baseline.FwDataPath, afterGrammar!.FwDataPath, marks,
                        [.. universe.Select(word => word.Form)], project.FullFwDataPath) { Budget = budget };
                    screen = ListedStemGuesses.RefusedFor(project.FullFwDataPath)
                        ? new MarkedScreenRun([], [], AffectedFallbacks.ListedStemGuessesRefused, NoMarkedScreenSource.Name, 0)
                        : scope == TrialUniverse.ScopeAuto && backend is ICostedScreenSource costed
                        ? ScreenCostRule.Run(costed, input, database, limits, cancellationToken, onProgress)
                        : backend.Screen(input, onProgress ?? (_ => { }), cancellationToken);
                    if (screen.WholeCorpusReason is not (AffectedFallbacks.ScreenSkippedCost or AffectedFallbacks.ListedStemGuessesRefused))
                        marksSent = screen.MarksSent ?? marks.Queries.Count() * 2;
                }
            }
            catch (AffectedScratchException exception)
            {
                return CommandOutcome<AffectedRun>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused, exception.Message));
            }
            finally { (backend as IDisposable)?.Dispose(); }
        }
        return CommandOutcome<AffectedRun>.Success(BuildRun(database, baseline, limits, universe, lowered,
            marks, screen, marksSent, tracedAgainst, builtFrom, requireBaselineRows,
            marks.Queries.Any() ? ScreenCostRule.ClassOf(marks) : batchImpact.UnambiguousScreenClass));
        }
        finally
        {
            (reusableSource as IDisposable)?.Dispose();
            afterGrammar?.Dispose();
        }
    }

    private static AffectedRun BuildRun(MotifDatabase database, BaselineRecord baseline, TrialLimits? limits,
        IReadOnlyList<UniverseWord> universe, Dictionary<string, string> lowered, AffectedMarks marks,
        MarkedScreenRun? screen, int marksSent, string tracedAgainst, string builtFrom, bool requireBaselineRows,
        string? screenClass = null)
    {
        var baselineBudget = screen is null ? null : BaselineBudgetOf(database, baseline.Token, limits);
        var forced = requireBaselineRows && baselineBudget is { Count: 0 } && screen is { WholeCorpusReason: null } && universe.Count > 0
            ? BaselineRowsMissing : null;
        Func<string, string?>? lowercaseOf = screen is null ? null : form => lowered.GetValueOrDefault(form);
        var set = AffectedSet.Compute(universe, marks, screen, baselineBudget, lowercaseOf, forced);
        return new AffectedRun(set, universe, screen, marksSent, tracedAgainst, builtFrom)
        {
            Remeasure = () => AffectedSet.Compute(universe, marks, screen,
                screen is null ? null : BaselineBudgetOf(database, baseline.Token, limits), lowercaseOf),
            ScreenClass = screenClass,
        };
    }

    private static AffectedMarks BuildStaticMarks(BatchParseImpact batchImpact)
    {
        var list = new OperationMarks[batchImpact.Operations.Count];
        for (var i = 0; i < batchImpact.Operations.Count; i++)
        {
            var op = batchImpact.Operations[i];
            var impact = batchImpact.Impacts[i];
            var disposition = impact.IsInert ? OperationDisposition.Inert
                : impact.MarkAction == GrammarMarkAction.Unmarkable ? OperationDisposition.Unmarkable
                : impact.MarkAction is GrammarMarkAction.DirectWords or GrammarMarkAction.AppendedText or GrammarMarkAction.SourceApproval
                    ? OperationDisposition.DirectWords
                : OperationDisposition.Marked;
            list[i] = new OperationMarks(op.OperationId.Value, op.Kind, disposition, impact.Reason, null, []);
        }
        return new AffectedMarks(list);
    }

    private static Dictionary<string, string> LowercasedForms(IReadOnlyList<UniverseWord> universe, LowercasePass pass)
    {
        var lowered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in universe)
            if (pass.LowercaseOf(word.Form) is { } form) lowered[word.Form] = form;
        return lowered;
    }

    // Unapplied prerequisites first, then the Proposal, in run order.
    internal static CommandOutcome<IReadOnlyList<OperationEnvelope>> OperationsOf(MotifDatabase database, string proposalId, LcmCache baseline)
    {
        try
        {
            var repository = new ProposalRepository(database);
            var normalized = ProposalCommands.NormalizeId(proposalId);
            var record = repository.Get(CanonicalId.Parse(normalized));
            if (record.DraftName is null) (record, _) = repository.GetFinalized(CanonicalId.Parse(normalized));
            var proposal = ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record));
            var applied = ProjectAppliedLog.ReadAll(baseline).Select(entry => entry.ProposalId).ToArray();
            var plan = PrerequisiteExecutionPlan.CreateFromFrozen(proposal,
                repository.FreezePrerequisites(proposal).Select(item => item.Validate()).ToArray(), applied);
            return CommandOutcome<IReadOnlyList<OperationEnvelope>>.Success(
                [.. plan.Prerequisites.SelectMany(item => item.Operations), .. plan.Requested.Operations]);
        }
        catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException and not OperationCanceledException)
        {
            return CommandOutcome<IReadOnlyList<OperationEnvelope>>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
        }
    }
}
