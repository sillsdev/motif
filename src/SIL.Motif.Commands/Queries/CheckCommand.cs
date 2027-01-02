using SIL.Motif.LiveHost.Baselines;
using System.Text.Json;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Review;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Texts;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Preferences;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// <c>check</c>: parses named words with and without a Draft and says what differs. The Draft is applied to a
/// <see cref="ProposedProject"/>, so the project is loaded once and nothing outlives the call.
/// </summary>
/// <remarks>The answer is advice to the writer of the Draft, never evidence: only a Trial's stored run is.</remarks>
public static class CheckCommand
{
    /// <summary>The most words and never-forms together.</summary>
    public const int MaxWords = 1000;

    /// <summary>Checks with the installed parser.</summary>
    public static CommandOutcome<CheckResponse> Run(CheckRequest request, CancellationToken cancellationToken = default) =>
        Run(request, PanGlossExecutable.TryLocate(), cancellationToken);

    internal static CommandOutcome<CheckResponse> Run(CheckRequest request, string? parserPath,
        CancellationToken cancellationToken, IPanGlossInvoker? invoker = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var words = Distinct(request.Words);
        var never = Distinct(request.Never ?? []);
        if (words.Count == 0 || words.Count + never.Count > MaxWords)
            return Refused(RefusalCodes.CheckWordsInvalid, FailureReason.InvalidArgument, words.Count == 0
                ? "check needs the words to compare: give --words with a file of one word per line, or a list such as " +
                  "--words word1,word2. A Draft holds no example words to use instead."
                : $"check takes at most {MaxWords:N0} words and never-forms together; {words.Count + never.Count:N0} were named.");

        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<CheckResponse>.Refused(new Refusal("proposal.not-found", FailureReason.NotFound,
                $"The project has no Motif store, so it has no Draft '{request.Draft}'.")),
            (database, project) =>
                Run(database, project, request.Draft, words, never, parserPath, invoker, cancellationToken));
    }

    private static CommandOutcome<CheckResponse> Run(MotifDatabase database, ProjectLocator project, string draft,
        IReadOnlyList<string> words, IReadOnlyList<string> never, string? parserPath, IPanGlossInvoker? given,
        CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var writtenBefore = BytesWritten();
        Contract.Model.Proposal proposal;
        IReadOnlyList<FrozenProposalRevision> prerequisites;
        try
        {
            var repository = new ProposalRepository(database);
            ProposalRecord record;
            if (CanonicalId.TryParse(draft, out var id, out _))
            {
                try { record = repository.Get(id); }
                catch (KeyNotFoundException) when (repository.DraftNameExists(draft))
                {
                    record = repository.GetDraft(draft);
                }
                if (record.DraftName is null) (record, _) = repository.GetFinalized(id);
            }
            else record = repository.GetDraft(draft);
            proposal = ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record));
            prerequisites = repository.FreezePrerequisites(proposal);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return CommandOutcome<CheckResponse>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
        }

        if (parserPath is null)
            return Refused(RefusalCodes.CheckParserUnavailable, FailureReason.Refused,
                "No PanGloss executable was found, so nothing was checked.");

        var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
        if (JobCommands.StaleBaselineRefusal(project, baseline, "check") is { } stale)
            return CommandOutcome<CheckResponse>.Refused(stale);
        var limits = JobCommands.ResolveTrialLimits(database, project, null, parserPath)?.Limits ?? DefaultLimits();
        ProjectConfiguration configuration;
        try { configuration = new ProjectConfigurationReader().Read(project); }
        catch (ProjectConfigurationException exception)
        {
            return CommandOutcome<CheckResponse>.Refused(ProjectWorkLimit.InvalidConfiguration(project, exception));
        }

        using var setting = ListedStemGuesses.Hold(project.FullFwDataPath);
        using var owned = given is null ? new PanGlossInvoker(parserPath).ForProject(project.FullFwDataPath) : null;
        var invoker = given ?? owned!;
        ProposedProject? opened = null;
        ProposedProject.BeforeSnapshot? beforeSnapshot = null;
        // A check starts in the small lane beside a whole-corpus job.
        using var admissions = PanGlossSlotWait.CollectForWords(words.Count + never.Count);
        using var slotWait = PanGlossSlotWait.Begin("check", project.FullFwDataPath);
        try
        {
            using (baseline is null ? null : AssessmentRunLock.AcquireForBaseline(baseline.FwDataPath))
                opened = ProposedProject.Open(baseline?.FwDataPath ?? project.FullFwDataPath, cancellationToken);
            var proposed = opened;
            // Read from the opened copy, the Baseline's when there is one, before the Draft goes in.
            var parserWarning = ActiveParserWarning.For(
                ProjectSummaryReader.ReadActiveParser(proposed.Cache), project.FullFwDataPath);
            var casing = LowercasePass.ForCache(proposed.Cache);
            var forms = casing.Expand(words).Words;

            // A Trial judges against the Baseline's approvals and gold sets, so they are read before the Draft goes in.
            var (cases, unlistedGoldCases, unreadSets, negativeSetsByWord) = Cases(database, project, configuration,
                proposed.Cache, proposal, words, baseline is not null);
            var unlistedGoldWords = unlistedGoldCases
                .Select(item => item.Word)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            var retargets = ProposalRetargets.Read(proposed.Cache, proposal);
            var loadSeconds = clock.Elapsed.TotalSeconds;

            var parseBeforeStart = clock.Elapsed.TotalSeconds;
            string? beforeReuseReason = null;
            var stored = baseline is null
                ? new Dictionary<string, Answer>(StringComparer.Ordinal)
                : Stored(database, baseline, words, casing, limits, proposed.Cache, parserPath, project, cancellationToken,
                    out beforeReuseReason);
            if (baseline is null) beforeReuseReason = "no baseline";
            var missingAfterStore = forms.Where(form => !stored.ContainsKey(form)).ToArray();
            var beforeCacheKey = missingAfterStore.Length > 0
                ? CheckBeforeCache.TryResolveKey(project.FullFwDataPath, proposed.FwDataPath,
                    parserPath, limits, casing, cancellationToken)
                : null;
            var cacheHits = 0;
            if (missingAfterStore.Length > 0 && beforeCacheKey is not null)
            {
                var cached = CheckBeforeCache.Read(beforeCacheKey, missingAfterStore);
                cacheHits = cached.Count;
                if (cached.Count > 0)
                {
                    var cacheNames = new ReadingNames(proposed.Cache, project);
                    foreach (var (form, entry) in cached)
                        stored[form] = cacheNames.Read(entry.Evidence, entry.ParserWork);
                }
            }
            var missing = forms.Where(form => !stored.ContainsKey(form)).ToArray();
            if (missing.Length == 0) beforeReuseReason = null;
            else if (baseline is not null && cacheHits > 0)
                beforeReuseReason = (beforeReuseReason is null ? "" : beforeReuseReason + "; ") +
                    $"{cacheHits} form(s) from check-before cache";
            var freshBefore = beforeCacheKey is null || missing.Length == 0
                ? null
                : new Dictionary<string, CheckBeforeCache.Entry>(StringComparer.Ordinal);
            var before = Parse(invoker, proposed, missing, limits, project, cancellationToken, beforeCacheKey, freshBefore);
            if (beforeCacheKey is not null && freshBefore is { Count: > 0 })
                CheckBeforeCache.Write(beforeCacheKey, freshBefore.Values);
            foreach (var (form, answer) in stored) before[form] = answer;
            var parseBeforeSeconds = clock.Elapsed.TotalSeconds - parseBeforeStart;

            var applyDraftStart = clock.Elapsed.TotalSeconds;
            EntryMergeMap merges;
            bool grammarUnchanged;
            string[] templateWarnings;
            HermitCrabDrops? hermitCrabDrops;
            IReadOnlyList<Model.Effects.ExpectedEffect> expectedEffects;
            var mayTouchMeanings = proposal.Operations.Any(op =>
                op.Kind is "lexical/lexSense/setGloss" or "lexical/lexSense/clearGloss"
                    or "lexical/lexEntry/remove" or "lexical/lexSense/remove"
                    or "lexical/lexSense/delete" or "lexical/lexSense/merge");
            Dictionary<string, int>? exampleWordCounts = mayTouchMeanings
                ? SIL.Motif.Host.Texts.ExampleWords.Count(proposed.Cache).Counts
                : null;
            BatchParseImpact preApplyImpact;
            IReadOnlyList<Contract.Model.OperationEnvelope> allOperations = [];
            try
            {
                var unreadableBefore = HermitCrabUnreadableForms.Read(proposed.Cache);
                preApplyImpact = ParseImpactRegistry.ClassifyBatch(proposal.Operations, proposed.Cache,
                    hasPrerequisites: prerequisites.Count > 0);
                if (unlistedGoldWords.Length > 0 && !preApplyImpact.AllParseNeutral)
                {
                    var appliedPrereqs = ProjectAppliedLog.ReadAll(proposed.Cache).Select(entry => entry.ProposalId).ToArray();
                    var execPlan = PrerequisiteExecutionPlan.CreateFromFrozen(proposal,
                        prerequisites.Select(item => item.Validate()).ToArray(), appliedPrereqs);
                    allOperations = [.. execPlan.Prerequisites.SelectMany(item => item.Operations), .. execPlan.Requested.Operations];
                    if (baseline is null)
                        beforeSnapshot = proposed.CopyBefore(cancellationToken);
                }
                var stratumBefore = preApplyImpact.HasStratumGuardedName ? StratumNames.Capture(proposed.Cache) : null;
                var applied = proposed.Apply(proposal, prerequisites, cancellationToken);
                expectedEffects = applied.ExpectedEffects;
                hermitCrabDrops = HermitCrabUnreadableForms.Compare(unreadableBefore,
                    HermitCrabUnreadableForms.Read(proposed.Cache));
                merges = EntryMergeMap.From(TrialReviewEvidence.EntryMergesIn(applied.ExpectedEffects));
                templateWarnings = SlotlessTemplateWarnings(applied.ExpectedEffects);
                // The Trial's own test for a change the parser does not read, evaluated pre-apply.
                grammarUnchanged = preApplyImpact.AllParseNeutral &&
                    ParseImpactRegistry.IsUnchangedAfterApply(preApplyImpact, applied.ExpectedEffects, stratumBefore, proposed.Cache);
            }
            catch (ProposalRefusalException exception)
            {
                return Refused(RefusalCodes.CheckDraftNotApplicable, FailureReason.Refused,
                    $"The Draft does not apply to a copy of the project ({exception.Code}): {exception.Message}");
            }

            IReadOnlyList<AlreadyBuiltWords.Added> Added() => AlreadyBuiltWords.Cap(
                AlreadyBuiltWords.Read(proposed.Cache, proposal), MaxWords - words.Count - never.Count);
            var added = Added();
            var missingValues = MissingFeatureValues.Read(proposed.Cache, proposal);
            var categoryMoveDrops = ReadCategoryMoveDrops(expectedEffects);
            var roomForGold = Math.Max(0, MaxWords - words.Count - never.Count - added.Count(word => word.NotJudged is null));
            var beforeFwDataPath = baseline?.FwDataPath ?? beforeSnapshot?.FwDataPath ?? project.FullFwDataPath;
            var listedForms = forms.ToHashSet(StringComparer.Ordinal);
            UnlistedGoldCheck.Selection? selectedGold;
            string[] goldForms;
            int goldParsedBefore, goldReusedBefore;
            using (BaselineReadScope.Begin())
            {
                selectedGold = UnlistedGoldCheck.Select(
                    unlistedGoldWords, grammarUnchanged, preApplyImpact, prerequisites.Count > 0, allOperations,
                    beforeFwDataPath, baseline?.FwDataPath, proposed.Cache, proposed.FwDataPath, project, invoker,
                    parserPath, casing, listedForms, roomForGold, cancellationToken);
                goldForms = selectedGold is { Words.Count: > 0 }
                    ? casing.Expand(selectedGold.Words).Words.Except(forms, StringComparer.Ordinal).ToArray()
                    : [];
                (goldParsedBefore, goldReusedBefore) = FillUnlistedGoldBefore(
                    database, project, baseline, beforeFwDataPath, selectedGold?.Words ?? [], goldForms,
                    casing, limits, parserPath, beforeCacheKey, invoker, proposed, before, cancellationToken);
            }
            var applyDraftSeconds = clock.Elapsed.TotalSeconds - applyDraftStart;

            var parseAfterStart = clock.Elapsed.TotalSeconds;
            var afterForms = forms.Union(casing.Expand(never).Words, StringComparer.Ordinal)
                .Union(casing.Expand(added.Where(word => word.NotJudged is null).Select(word => word.Form).ToArray()).Words, StringComparer.Ordinal)
                .Union(goldForms, StringComparer.Ordinal)
                .ToArray();
            var after = Parse(invoker, proposed, afterForms, limits, project, cancellationToken);
            // Read again: the parse may have closed the project the first list was read from.
            var (built, notTold) = AlreadyBuilt(proposed.Cache, casing, Added(), after);
            var parseAfterSeconds = clock.Elapsed.TotalSeconds - parseAfterStart;

            var grammarChecksStart = clock.Elapsed.TotalSeconds;
            var declaredSets = (configuration.GateWordSets ?? []).ToHashSet(StringComparer.Ordinal);
            var compared = Compare(words, never, casing, before, after, cases, declaredSets, retargets, merges,
                new PatternExcuses(database, ProjectWorkspaceKey.Compute(project)), negativeSetsByWord);
            CheckUnlistedGold? unlistedGold = null;
            if (selectedGold is not null)
            {
                var selectedGoldSet = selectedGold.Words.ToHashSet(StringComparer.Ordinal);
                var selectedGoldCases = unlistedGoldCases.Where(item => selectedGoldSet.Contains(item.Word)).ToArray();
                unlistedGold = UnlistedGoldCheck.Evaluate(
                    selectedGold, selectedGoldCases, casing, before, after, declaredSets, retargets, merges);
            }
            var meaningLosses = ComputeMeaningLosses(
                database, project, baseline, proposed.Cache, casing, expectedEffects, exampleWordCounts, before, after);
            var unmarkedVariants = BareListedFormReadings.Find(proposed.Cache, proposal, casing, after);
            var usesByWord = ReadUsesByWord(database, project, baseline, words);
            var (approvedMatches, surfaceEchoes, unsegmentable) = ComputeCheckDiagnostics(
                proposed.Cache, words, cases, casing, before, after, usesByWord);
            // Last, since it closes the copy: both parsers read files.
            var dropped = grammarUnchanged ? DroppedGrammar.NotNeeded("The Draft changes nothing the parser reads.")
                : baseline is null
                ? DroppedGrammar.NotChecked("The project has no Baseline, so there is no unchanged grammar to compare with.")
                : DroppedSince(database, project, baseline, proposed, proposal, invoker, parserPath, cancellationToken);
            var grammarChecksSeconds = clock.Elapsed.TotalSeconds - grammarChecksStart;
            var waitingSeconds = admissions?.Entries.Sum(entry => entry.Waited.TotalSeconds) ?? 0;
            static double RoundSec(double value) => Math.Round(Math.Max(0, value), 3);
            var phases = new TrialPhase[]
            {
                new(CheckPhaseNames.Load, RoundSec(loadSeconds)),
                new(CheckPhaseNames.ApplyDraft, RoundSec(applyDraftSeconds)),
                new(CheckPhaseNames.ParseBefore, RoundSec(parseBeforeSeconds)),
                new(CheckPhaseNames.ParseAfter, RoundSec(parseAfterSeconds)),
                new(CheckPhaseNames.GrammarChecks, RoundSec(grammarChecksSeconds)),
                new(CheckPhaseNames.Waiting, RoundSec(waitingSeconds)),
            };
            var response = compared with
            {
                DroppedGrammar = dropped,
                HermitCrabDrops = hermitCrabDrops,
                MeaningLosses = meaningLosses,
                UnlistedGold = unlistedGold,
                ApprovedMatches = approvedMatches,
                SurfaceEchoes = surfaceEchoes,
                Unsegmentable = unsegmentable,
                Draft = draft,
                ParserWarnings = parserWarning is null ? [.. templateWarnings, .. compared.ParserWarnings]
                    : [parserWarning, .. templateWarnings, .. compared.ParserWarnings],
                GateSetsNotRead = unreadSets,
                AlreadyBuilt = new(built.Count, built),
                AlreadyBuiltNotTold = new(notTold.Count, notTold),
                MissingValues = missingValues.Count == 0 ? null : new(missingValues.Count, missingValues),
                CategoryMoveDrops = categoryMoveDrops.Count == 0 ? null : new(categoryMoveDrops.Count, categoryMoveDrops),
                UnmarkedVariants = unmarkedVariants.Count == 0 ? null : Rows(unmarkedVariants),
                Revision = IntentDigest.Compute(proposal),
                ComparedWith = baseline is null ? "saved-project" : "baseline",
                BeforeFromStore = words.Count(word => casing.Expand([word]).Words.All(stored.ContainsKey)),
                WordsParsedBefore = missing.Length + goldParsedBefore,
                WordsReusedBefore = (forms.Count - missing.Length) + goldReusedBefore,
                WordsParsedAfter = afterForms.Length,
                BeforeReuseReason = beforeReuseReason,
                Phases = phases,
                Seconds = Math.Round(clock.Elapsed.TotalSeconds, 1),
                MegabytesWritten = BytesWritten() is { } now && writtenBefore is { } then
                    ? Math.Round((now - then) / 1e6, 2) : null,
            };
            admissions?.TellOverlap();
            response = response with { Page = CheckPage.Build(response, usesByWord) };
            return CommandOutcome<CheckResponse>.Success(response);
        }
        catch (ParserFailure failure)
        {
            return CommandOutcome<CheckResponse>.Refused(failure.Refusal);
        }
        catch (SavedProjectChangedException exception)
        {
            return Refused(RefusalCodes.ProjectSaving, FailureReason.Busy, exception.Message);
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or IOException
            or UnauthorizedAccessException or FormatException or JsonException)
        {
            return Refused(RefusalCodes.CheckFailed, FailureReason.Refused,
                $"check could not finish, so it says nothing about the Draft: {exception.Message}");
        }
        finally
        {
            beforeSnapshot?.Dispose();
            opened?.Dispose();
        }
    }

    private static IReadOnlyDictionary<string, long>? ReadUsesByWord(
        MotifDatabase database,
        ProjectLocator project,
        BaselineRecord? baseline,
        IReadOnlyList<string> words)
    {
        if (baseline is null || words.Count == 0) return null;
        try
        {
            if (new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project)) is not { } evidence ||
                !evidence.Baseline.Token.HasSameSemanticIdentity(baseline.Token) ||
                evidence.Summary.Texts.Count == 0)
                return null;
            var needed = words.Select(w => w.IsNormalized(NormalizationForm.FormD) ? w : w.Normalize(NormalizationForm.FormD))
                .ToHashSet(StringComparer.Ordinal);
            return evidence.Summary.TokensForWords(needed);
        }
        catch (Exception exception) when (exception is BaselineSummaryMissingException or JsonException or IOException)
        {
            return null;
        }
    }

    internal static (ApprovedAnalysisSummary? Approved, Contract.Diagnostics.SurfaceEchoSummary? Echoes,
        UnsegmentableAuditSummary? Unsegmentable) ComputeCheckDiagnostics(
        LcmCache afterCache,
        IReadOnlyList<string> words,
        IReadOnlyList<ReviewPlannedCase> cases,
        LowercasePass casing,
        IReadOnlyDictionary<string, Answer> before,
        IReadOnlyDictionary<string, Answer> after,
        IReadOnlyDictionary<string, long>? usesByWord)
    {
        ParseWordEvidence? EffectiveEvidence(IReadOnlyDictionary<string, Answer> side, string word)
        {
            var (read, lowered) = casing.AnswersFor(word, form => side.GetValueOrDefault(form),
                answer => answer.Readings.Count > 0);
            var own = read?.Evidence;
            if (lowered?.Evidence is not { } lowEv) return own;
            return lowered.Readings.Count > 0 ? lowEv : own ?? lowEv;
        }

        static bool IsMeasuredNoReading(ParseWordEvidence? ev) =>
            ev is { Capped: false, TimedOut: false, Refusal: null, Analyses.Count: 0 } && ev.Unavailable.Count == 0;

        // Approved-analysis match totals (separated strictly by person vs agent authority).
        ApprovedAnalysisSummary? approved = null;
        if (cases.Any(c => c.Assertions.Any(a => a.Approved && !a.WholeWordNegative && a.Eligible && a.Morphology is not null)))
        {
            var resolver = SurfaceEchoSweep.BuildEntryResolver(afterCache);
            var accumulator = new ApprovedAnalysisAccumulator(
                resolver, AnalysisMorphologyMatcher.Matches, ApprovedAuthorityTotals.CheckMismatchesKept);
            foreach (var item in cases)
            {
                var beforeEv = EffectiveEvidence(before, item.Word);
                var afterEv = EffectiveEvidence(after, item.Word);
                accumulator.Add(item.Word, item.Assertions, beforeEv, afterEv);
            }
            approved = accumulator.Build(usesByWord);
        }

        // Unsegmentable (invalid_shape) audit using PanGloss unsegmentableAt offsets and PhCode graphemes.
        var unsegObservations = new List<UnsegmentableWord>();
        foreach (var word in words)
        {
            var beforeEv = before.GetValueOrDefault(word)?.Evidence;
            var afterEv = after.GetValueOrDefault(word)?.Evidence;
            var invalidBefore = beforeEv is { InvalidShape: true, Screened: false };
            var invalidAfter = afterEv is { InvalidShape: true, Screened: false };
            if (!invalidBefore && !invalidAfter) continue;
            var pos = invalidAfter ? afterEv?.UnsegmentableAt : beforeEv?.UnsegmentableAt;
            unsegObservations.Add(new UnsegmentableWord(word, pos, invalidBefore, invalidAfter));
        }
        var unsegmentable = unsegObservations.Count == 0
            ? null
            : UnsegmentableAudit.Summarize(SurfaceEchoSweep.ReadPhCodeGraphemes(afterCache), unsegObservations, usesByWord);

        // Newly-read surface-echo gloss summary (only scan lexicon when at least one word became readable).
        Contract.Diagnostics.SurfaceEchoSummary? echoes = null;
        var newlyRead = new List<(string Word, ParseWordEvidence Evidence)>();
        foreach (var word in words)
        {
            var oldEv = EffectiveEvidence(before, word);
            var newEv = EffectiveEvidence(after, word);
            if (IsMeasuredNoReading(oldEv) && newEv is { Analyses.Count: > 0 })
                newlyRead.Add((word, newEv));
        }
        if (newlyRead.Count > 0)
        {
            var guidLookup = SurfaceEchoSweep.BuildGuidToEntryInfoLookup(afterCache);
            var parsedByEntry = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var readingUses = new List<Contract.Diagnostics.SurfaceEchoReadingUse>(newlyRead.Count);
            foreach (var (word, ev) in newlyRead)
            {
                var entryIds = SurfaceEchoSweep.EntryIdsOf(ev, guidLookup, out var stemEntryIds);
                foreach (var eid in stemEntryIds)
                {
                    if (!parsedByEntry.TryGetValue(eid, out var set))
                        parsedByEntry[eid] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(word);
                }
                readingUses.Add(new Contract.Diagnostics.SurfaceEchoReadingUse(
                    word, entryIds, SurfaceEchoSweep.LookupUses(usesByWord, word), IsNewlyRead: true));
            }
            var (entries, senses) = SurfaceEchoSweep.ReadFacts(afterCache,
                parsedByEntry.ToDictionary(p => p.Key, p => p.Value.ToList(), StringComparer.Ordinal));
            var index = Contract.Diagnostics.SurfaceEchoDetector.BuildIndex(entries, senses);
            echoes = Contract.Diagnostics.SurfaceEchoDetector.Summarize(
                index, readingUses, totalRunningWords: null, readingsAvailable: true, newlyReadOnly: true);
        }

        return (approved, echoes, unsegmentable);
    }

    private static MeaningLossSummary? ComputeMeaningLosses(
        MotifDatabase database,
        ProjectLocator project,
        BaselineRecord? baseline,
        LcmCache afterCache,
        LowercasePass casing,
        IReadOnlyList<Model.Effects.ExpectedEffect> expectedEffects,
        Dictionary<string, int>? exampleWordCounts,
        IReadOnlyDictionary<string, Answer> before,
        IReadOnlyDictionary<string, Answer> after)
    {
        var extracted = MeaningLossFinder.Extract(expectedEffects, beforeCache: null, afterCache: afterCache);
        var hasUncoveredRemoved = expectedEffects.Any(effect =>
            string.Equals(effect.Field, RemovedObjectViews.Field, StringComparison.Ordinal) &&
            effect.Before.Any(pair => pair.Value is "LexEntry" or "LexSense" &&
                (!CanonicalId.TryParse(pair.Key, out var id) ||
                 (!extracted.RemovedSenseIds.Contains(CanonicalId.FromGuid(id.ToGuid()).Value) &&
                  !extracted.RemovedEntryIds.Contains(CanonicalId.FromGuid(id.ToGuid()).Value)))));
        if (!extracted.HasAnyChange && !hasUncoveredRemoved) return null;

        // If cascade removal dropped a LexEntry/LexSense outside explicit previews, recover glosses from the Baseline.
        if (hasUncoveredRemoved && baseline is not null && File.Exists(baseline.FwDataPath))
        {
            try
            {
                using var beforeScope = BaselineReadScope.Open(baseline.FwDataPath);
                extracted = MeaningLossFinder.Extract(expectedEffects, beforeCache: beforeScope.Cache, afterCache: afterCache);
                exampleWordCounts ??= SIL.Motif.Host.Texts.ExampleWords.Count(beforeScope.Cache).Counts;
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException) { }
        }
        if (!extracted.HasAnyChange) return null;

        IReadOnlyList<ProjectTextSummary> texts = [];
        if (baseline is not null)
        {
            try
            {
                if (new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project)) is { } evidence &&
                    evidence.Baseline.Token.HasSameSemanticIdentity(baseline.Token))
                    texts = evidence.Summary.Texts;
            }
            catch (Exception exception) when (exception is BaselineSummaryMissingException or JsonException or IOException) { }
        }
        if (texts.Count == 0)
            texts = ProjectSummaryReader.Read(afterCache).Texts;
        exampleWordCounts ??= SIL.Motif.Host.Texts.ExampleWords.Count(afterCache).Counts;

        var afterSignatureReader = new ReadingSignatureReader(afterCache);
        BaselineReadLease? beforeScopeForSignatures = null;
        ReadingSignatureReader? beforeSignatureReader = null;
        ReadingSignatureReader? BeforeReader()
        {
            if (beforeSignatureReader is not null) return beforeSignatureReader;
            if (baseline is null || !File.Exists(baseline.FwDataPath)) return null;
            try
            {
                beforeScopeForSignatures = BaselineReadScope.Open(baseline.FwDataPath);
                return beforeSignatureReader = new ReadingSignatureReader(beforeScopeForSignatures.Cache);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        IReadOnlyList<Contract.HandAnalysis.ReadingSignature>? SignaturesOf(ParseWordEvidence? evidence, Func<ReadingSignatureReader?> getReader)
        {
            if (evidence is null || evidence.InvalidShape || evidence.Refusal is not null) return null;
            var list = new List<Contract.HandAnalysis.ReadingSignature>(evidence.Analyses.Count);
            foreach (var analysis in evidence.Analyses)
            {
                var sig = analysis.Signature ?? getReader()?.CaptureVerified(analysis).Signature;
                if (sig is not null) list.Add(sig);
            }
            return list;
        }

        try
        {
            var beforeByWord = new Dictionary<string, IReadOnlyList<Contract.HandAnalysis.ReadingSignature>>(StringComparer.Ordinal);
            var afterByWord = new Dictionary<string, IReadOnlyList<Contract.HandAnalysis.ReadingSignature>>(StringComparer.Ordinal);
            foreach (var (word, answer) in before)
            {
                if (SignaturesOf(answer.Evidence, BeforeReader) is { } sigs)
                    beforeByWord[word.Normalize(NormalizationForm.FormD)] = sigs;
            }
            foreach (var (word, answer) in after)
            {
                if (SignaturesOf(answer.Evidence, () => afterSignatureReader) is { } sigs)
                    afterByWord[word.Normalize(NormalizationForm.FormD)] = sigs;
            }

            // Only stream stored Baseline readings when ExpectedEffects actually has a removal or gloss drop.
            var wordTexts = MeaningLossFinder.BuildWordTexts(texts, exampleWordCounts);
            var needed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var word in wordTexts.Keys)
            {
                if (!beforeByWord.ContainsKey(word)) needed.Add(word);
                if (casing.LowercaseOf(word) is { } lower)
                {
                    var lowerKey = lower.Normalize(NormalizationForm.FormD);
                    if (!beforeByWord.ContainsKey(lowerKey)) needed.Add(lowerKey);
                }
            }
            if (baseline is not null && needed.Count > 0)
            {
                var assessments = new AssessmentRepository(database);
                var headers = assessments.ListRecentBaselineHeaders("Coverage", 20);
                foreach (var header in headers)
                {
                    if (needed.Count == 0) break;
                    Contract.Baselines.BaselineToken? token = null;
                    try { token = JsonSerializer.Deserialize<Contract.Baselines.BaselineToken>(header.BaselineToken, Contract.MotifJson.CreateOptions()); }
                    catch (JsonException) { continue; }
                    if (token is null || !baseline.Token.HasSameSemanticIdentity(token)) continue;
                    try
                    {
                        foreach (var row in assessments.StreamMorphology(header.AssessmentId, needed))
                        {
                            var key = row.Word.Normalize(NormalizationForm.FormD);
                            if (SignaturesOf(row.Morphology, BeforeReader) is { } sigs && beforeByWord.TryAdd(key, sigs))
                                needed.Remove(key);
                        }
                    }
                    catch (Exception exception) when (exception is KeyNotFoundException or InvalidDataException) { }
                }
            }

            IReadOnlyList<Contract.HandAnalysis.ReadingSignature>? Lookup(
                IReadOnlyDictionary<string, IReadOnlyList<Contract.HandAnalysis.ReadingSignature>> map, string word)
            {
                if (map.TryGetValue(word, out var direct) && direct.Count > 0) return direct;
                if (casing.LowercaseOf(word) is { } lower &&
                    map.TryGetValue(lower.Normalize(NormalizationForm.FormD), out var lowered) && lowered.Count > 0)
                    return lowered;
                return direct;
            }

            var hasReadings = beforeByWord.Count > 0;
            var sourceNote = baseline is null && hasReadings
                ? "No Baseline exists, so only the words parsed by check were checked for meaning loss."
                : baseline is not null && needed.Count > 0
                    ? "Some project Text words have no saved Baseline readings."
                    : null;
            var afterGlossLookup = MeaningLossFinder.CreateGlossPartLookup(afterCache);

            return MeaningLossFinder.Analyze(
                extracted,
                texts,
                exampleWordCounts,
                word => Lookup(beforeByWord, word),
                word =>
                {
                    if (Lookup(afterByWord, word) is { } measured)
                        return (measured, true);
                    var b = Lookup(beforeByWord, word);
                    if (b is null) return (null, false);
                    if (!extracted.HasStructuralRemoval) return (b, true);
                    return (MeaningLossFinder.FilterSurviving(b, extracted.RemovedSenseIds, extracted.RemovedEntryIds), false);
                },
                afterGlossLookup,
                readingsAvailable: hasReadings,
                MeaningLossSummary.CheckChangesKept,
                MeaningLossSummary.CheckWordsKept,
                sourceNote);
        }
        finally
        {
            beforeScopeForSignatures?.Dispose();
        }
    }

    private static string[] SlotlessTemplateWarnings(IReadOnlyList<Model.Effects.ExpectedEffect> effects) => effects
        .Select(effect => effect.Field == Model.Effects.ExpectedEffect.WarningField ? effect.After["warning"] : "")
        .Where(warning => warning.StartsWith(GrammarFindingCodes.TemplateHasNoSlots, StringComparison.Ordinal))
        .ToArray();

    private static List<CheckCategoryMoveDrop> ReadCategoryMoveDrops(IReadOnlyList<Model.Effects.ExpectedEffect> effects)
    {
        var drops = new List<CheckCategoryMoveDrop>();
        foreach (var effect in effects)
        {
            if (effect.Field != Model.Effects.ExpectedEffect.WarningField || effect.Preview is not { ValueKind: JsonValueKind.Object } preview)
                continue;
            if (!preview.TryGetProperty("dropped", out var dropped) || dropped.ValueKind != JsonValueKind.Array || dropped.GetArrayLength() == 0)
                continue;
            var analysisId = preview.TryGetProperty("analysis", out var analysisElement) && analysisElement.ValueKind == JsonValueKind.String
                ? analysisElement.GetString() ?? effect.CanonicalId.Value
                : effect.CanonicalId.Value;
            var stem = preview.TryGetProperty("stem", out var stemElement) && stemElement.ValueKind == JsonValueKind.String
                ? stemElement.GetString() ?? analysisId
                : analysisId;
            foreach (var item in dropped.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var kind = item.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() ?? "" : "";
                var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                var value = item.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                drops.Add(new CheckCategoryMoveDrop(analysisId, stem, kind, name, value));
            }
        }
        return drops;
    }

    // The Trial's comparison, over the copy with the Draft in; a Baseline check run here is not stored.
    private static DroppedGrammar DroppedSince(MotifDatabase database, ProjectLocator project, BaselineRecord baseline,
        ProposedProject proposed, Contract.Model.Proposal proposal, IPanGlossInvoker invoker, string parserPath,
        CancellationToken cancellationToken)
    {
        try
        {
            var storedAnalyses = FileDefaultProposalChecksStore.ForInstallation().StoredAnalyses;
            var identity = ProjectJobHandlers.BaselineCheckIdentity(parserPath, storedAnalyses).Identity;
            var candidate = proposed.FwDataPath;
            proposed.Close();
            var label = "check-grammar:" + ProjectWorkspaceKey.Compute(project);
            using var lease = AssessmentRunLock.AcquireForBaseline(baseline.FwDataPath, cancellationToken);
            return DroppedGrammarCheck.CheckAsync(
                    (path, name, onWait, token) => TrialGrammarCheck.RunAsync(invoker, label, storedAnalyses, path, name,
                        token, onWait),
                    database, baseline.Token, baseline.FwDataPath, candidate, project.FieldWorksProjectIdentity, proposal,
                    null, cancellationToken, identity ?? string.Empty, keepBaselineCheck: false,
                    baselineOnlyForDrops: true, run: "check")
                .GetAwaiter().GetResult().Result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return DroppedGrammar.NotChecked(DroppedGrammarClassifier.BoundMessage(exception.Message));
        }
    }

    // Advice only: the words compared and the verdict do not read these.
    private static (IReadOnlyList<CheckAlreadyBuilt> Built, IReadOnlyList<CheckUnknown> NotTold) AlreadyBuilt(
        LcmCache cache, LowercasePass casing, IReadOnlyList<AlreadyBuiltWords.Added> added,
        IReadOnlyDictionary<string, Answer> after)
    {
        var built = new List<CheckAlreadyBuilt>();
        var notTold = new List<CheckUnknown>();
        foreach (var word in added)
        {
            if (word.NotJudged is { } reason)
            {
                notTold.Add(new CheckUnknown(word.Form, "after", reason));
                continue;
            }
            var answers = casing.Expand([word.Form]).Words.Select(after.GetValueOrDefault).OfType<Answer>().ToArray();
            var readings = answers.SelectMany(answer => answer.Readings).ToArray();
            var (says, at) = AlreadyBuiltWords.Decide(cache, word, readings.Select(reading => reading.Analysis!).ToArray());
            if (says == AlreadyBuiltWords.Judgement.Built)
                built.Add(new CheckAlreadyBuilt(word.Form,
                    word.Components.Select(entry => entry.HeadWord.Text).ToArray(), readings[at].Text));
            else if (says != AlreadyBuiltWords.Judgement.NotBuilt)
                notTold.Add(new CheckUnknown(word.Form, "after", says == AlreadyBuiltWords.Judgement.CategoryUnknown
                    ? AlreadyBuiltWords.CategoryUnknown : AlreadyBuiltWords.RelatedCategory));
            else if (AlreadyBuiltWords.Unfinished(answers.Select(answer => answer.Unknown)) is { } why)
                notTold.Add(new CheckUnknown(word.Form, "after", why));
        }
        return (built, notTold);
    }

    // The frozen cases a Trial of these words would judge: identities, approvals and gold-set memberships.
    private static (IReadOnlyList<ReviewPlannedCase> Cases, IReadOnlyList<ReviewPlannedCase> UnlistedGoldCases,
        string[] UnreadSets, IReadOnlyDictionary<string, IReadOnlyList<string>> NegativeSetsByWord) Cases(
        MotifDatabase database, ProjectLocator project, ProjectConfiguration configuration, LcmCache cache,
        Contract.Model.Proposal proposal, IReadOnlyList<string> words, bool published)
    {
        var expectations = ReviewTrialCapture.ReadExpectations(database, cache, proposal.ProposalId.Value);
        var sets = new List<ReviewCaptureSet>();
        var declared = (configuration.GateWordSets ?? []).Order(StringComparer.Ordinal).ToArray();
        // A Selection is resolved against the Baseline's words, so without one only the manifest sets can be read.
        var unread = published ? [] : declared.Where(id => configuration.ReviewWordSets
            .Any(set => set.Id == id && set.Manifest is null)).ToArray();
        declared = declared.Except(unread).ToArray();
        ProjectSummarySnapshot? summary = null;
        if (published && (declared.Length > 0 ||
            configuration.ReviewWordSets.Any(set => set.Role == "negative" && set.Manifest is null)))
        {
            var evidence = CurrentEvidenceQuery.ReadCurrentEvidence(database, project,
                includeResolvedReadings: false, includeWordContext: false);
            if (!evidence.Succeeded)
            {
                if (declared.Length > 0) throw new InvalidOperationException(evidence.Refusal!.Message);
            }
            else summary = evidence.Value!.ProjectSummary;
        }
        if (declared.Length > 0)
            ReviewTrialCapture.ReadGateSets(database, project, configuration, summary, expectations, sets, [], [], [],
                declared);
        var negativeSetsByWord = DeclaredNegativeWords.ByWord(database, project, configuration, sets, summary, published);
        var named = words.ToHashSet(StringComparer.Ordinal);
        var approvedWordforms = expectations.Assertions
            .Where(a => a.Approved && !a.WholeWordNegative && a.Morphology?.SourceWordformGuid is not null)
            .Select(a => Guid.TryParse(a.Morphology!.SourceWordformGuid, out var guid)
                ? CanonicalId.FromGuid(guid).Value : null)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var approvedWords = approvedWordforms.Count == 0
            ? []
            : expectations.Identities
                .Where(id => approvedWordforms.Contains(id.WordformId))
                .Select(id => id.Word.Normalize(NormalizationForm.FormD))
                .Where(word => word.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        var touched = approvedWords.Length == 0
            ? words
            : words.Concat(approvedWords).Distinct(StringComparer.Ordinal).ToArray();
        var inputs = ReviewInputCapture.CaptureAsync(ProjectWorkspaceKey.Compute(project), proposal.ProposalId.Value,
            null, sets, declared, touched, expectations.Identities, expectations.Assertions, expectations.Negatives)
            .GetAwaiter().GetResult();
        var listedCases = inputs.Cases.Where(item => named.Contains(item.Word)).ToArray();
        var unlistedGoldCases = inputs.Cases
            .Where(item => !named.Contains(item.Word) && WordTrialVerdict.MeantToParse(item.Memberships, item.Assertions))
            .ToArray();
        return (listedCases, unlistedGoldCases, unread, negativeSetsByWord);
    }

    private static (int Parsed, int Reused) FillUnlistedGoldBefore(
        MotifDatabase database, ProjectLocator project, BaselineRecord? baseline, string beforeFwDataPath,
        IReadOnlyList<string> goldWords, IReadOnlyList<string> goldForms, LowercasePass casing,
        TrialLimits limits, string parserPath, CheckBeforeCache.ResolvedKey? existingCacheKey,
        IPanGlossInvoker invoker, ProposedProject proposed, Dictionary<string, Answer> before,
        CancellationToken cancellationToken)
    {
        var missing = goldForms.Where(form => !before.ContainsKey(form)).ToArray();
        if (missing.Length == 0) return (0, goldForms.Count);

        var reused = goldForms.Count - missing.Length;
        var cacheKey = existingCacheKey ?? CheckBeforeCache.TryResolveKey(
            project.FullFwDataPath, beforeFwDataPath, parserPath, limits, casing, cancellationToken);
        var cachedHits = cacheKey is null
            ? new Dictionary<string, CheckBeforeCache.Entry>(StringComparer.Ordinal)
            : CheckBeforeCache.Read(cacheKey, missing);

        var storedHits = new Dictionary<string, Answer>(StringComparer.Ordinal);
        if (baseline is not null || cachedHits.Count > 0)
        {
            using var beforeScope = BaselineReadScope.Open(beforeFwDataPath);
            if (baseline is not null)
            {
                var fromStore = Stored(database, baseline, goldWords, casing, limits, beforeScope.Cache,
                    parserPath, project, cancellationToken, out _);
                foreach (var (form, answer) in fromStore)
                    storedHits[form] = answer;
            }
            var cacheNames = new ReadingNames(beforeScope.Cache, project);
            foreach (var (form, entry) in cachedHits)
                storedHits.TryAdd(form, cacheNames.Read(entry.Evidence, entry.ParserWork));
        }

        foreach (var (form, answer) in storedHits)
            if (before.TryAdd(form, answer))
                reused++;

        var stillMissing = missing.Where(form => !before.ContainsKey(form)).ToArray();
        if (stillMissing.Length == 0) return (0, reused);

        var freshBefore = cacheKey is null
            ? null
            : new Dictionary<string, CheckBeforeCache.Entry>(StringComparer.Ordinal);
        BaselineReadScope.ReleaseActiveCache();
        Dictionary<string, (ParseWordEvidence Evidence, long? Work, int? ElapsedMs)> parsedRaw;
        using (baseline is null ? null : AssessmentRunLock.AcquireForBaseline(baseline.FwDataPath, cancellationToken))
        {
            parsedRaw = RunBatches(invoker, proposed, stillMissing, limits, cancellationToken, cacheKey, freshBefore, beforeFwDataPath);
        }
        if (cacheKey is not null && freshBefore is { Count: > 0 })
            CheckBeforeCache.Write(cacheKey, freshBefore.Values);

        using (var namesScope = BaselineReadScope.Open(beforeFwDataPath))
        {
            var names = new ReadingNames(namesScope.Cache, project);
            foreach (var (word, value) in parsedRaw)
                before[word] = names.Read(value.Evidence, value.Work);
        }
        return (stillMissing.Length, reused);
    }

    // Shape names what a reading is made of (entry, sense and category), whatever its morphemes are spelled like.
    internal sealed record Reading(string Key, string Text, string Shape = "", ParseAnalysis? Analysis = null);

    internal sealed record Answer(IReadOnlyList<Reading> Readings, string? Unknown, long? Work)
    {
        public ParseWordEvidence? Evidence { get; init; }

        public IReadOnlyList<string> Warnings { get; init; } = [];
    }

    private sealed class ParserFailure(Refusal refusal) : Exception
    {
        public Refusal Refusal { get; } = refusal;
    }

    /// <summary>A reading as the check prints it: every morph list it is shown as, each morph named by <paramref name="name"/>.</summary>
    internal static string ReadingText(ParseAnalysis analysis,
        Func<IReadOnlyList<ParseMorph>, IEnumerable<string>> name) => string.Join(" | ",
        ShownMorphs.Of(analysis.Morphs, analysis.Occurrences).Select(list => string.Join(" + ", name(list))));

    // Names are read from the copy as it stands, so each side is named before the copy changes.
    private sealed class ReadingNames(LcmCache cache, ProjectLocator project)
    {
        private readonly string _project = Path.GetFileNameWithoutExtension(project.FullFwDataPath);
        private readonly ReadingSignatureReader _signatures = new(cache);

        public Answer Read(ParseWordEvidence? evidence, long? work)
        {
            if (evidence is null) return new Answer([], "no-answer", work);
            var readings = evidence.Analyses
                .Select(analysis => new Reading(
                    string.Join('|', analysis.Morphs.Select(morph =>
                        $"{morph.Form},{morph.Msa},{morph.InflType},{morph.GuessedString}")),
                    ReadingText(analysis, list => ParserReadingReader.ReadMorphs(cache, _project, list)
                        .Select(morph => morph.Form + ":" + morph.Gloss)),
                    string.Join('|', analysis.Morphs.Select(Shape)), analysis))
                .DistinctBy(reading => reading.Key).ToArray();
            var warnings = BatchInvocationEvidence.UnsupportedGrammarWarnings(evidence.Unavailable);
            // Each side's readings are identified against the project that produced them, as a Trial freezes them.
            var identified = evidence with
            {
                Analyses = evidence.Analyses.Select(analysis => analysis.MorphemeAcceptance is null
                    ? _signatures.CaptureVerified(analysis) : analysis).ToArray(),
            };
            return new Answer(readings, UnknownOf(evidence), work) { Warnings = warnings, Evidence = identified };
        }

        private string Shape(ParseMorph morph)
        {
            var objects = cache.ServiceLocator.ObjectRepository;
            T? Find<T>(string? id) where T : class, ICmObject =>
                Guid.TryParse(id, out var guid) && objects.TryGetObject(guid, out var found) ? found as T : null;
            var msa = Find<IMoMorphSynAnalysis>(morph.Msa);
            var entry = Find<IMoForm>(morph.Form)?.Owner as ILexEntry ?? msa?.Owner as ILexEntry;
            // Without both objects nothing is known to be the same, so only the identical morpheme matches.
            if (msa is null || entry is null) return $"{morph.Form},{morph.Msa},{morph.GuessedString}";
            var senses = entry.AllSenses.Where(sense => sense.MorphoSyntaxAnalysisRA == msa)
                .Select(sense => sense.Guid).Order();
            ICmPossibility?[] categories = msa switch
            {
                IMoStemMsa stem => [stem.PartOfSpeechRA],
                IMoInflAffMsa inflection => [inflection.PartOfSpeechRA],
                IMoDerivAffMsa derivation => [derivation.FromPartOfSpeechRA, derivation.ToPartOfSpeechRA],
                IMoDerivStepMsa step => [step.PartOfSpeechRA],
                IMoUnclassifiedAffixMsa affix => [affix.PartOfSpeechRA],
                _ => [],
            };
            return $"{entry.Guid},{string.Join('+', senses)},{string.Join('+', categories.Select(item => item?.Guid))}," +
                morph.GuessedString;
        }
    }

    private static Dictionary<string, Answer> Stored(MotifDatabase database, BaselineRecord baseline,
        IReadOnlyList<string> words, LowercasePass casing, TrialLimits limits, LcmCache cache, string parserPath,
        ProjectLocator project, CancellationToken cancellationToken, out string? missReason)
    {
        var answers = new Dictionary<string, Answer>(StringComparer.Ordinal);
        string? reason = null;
        var assessments = new AssessmentRepository(database);
        var scope = new AssessmentScope.Words(words, [AssessmentKind.Coverage],
            limits.PerWordLimit, limits.PerWordParserWorkLimit) { Casing = casing, SecondPass = limits.SecondPass };
        if (BeforeAssessmentReuse.FindPartial(database, assessments, baseline.Token, scope, cache, parserPath,
                cancellationToken, morphologyOnly: true, onMiss: why => reason = why) is not { } reuse)
        {
            missReason = reason;
            return answers;
        }
        var names = new ReadingNames(cache, project);
        foreach (var assessment in reuse.AssessmentIds)
            foreach (var row in assessments.ReadWords(assessment, reuse.ServedWords))
                if (row.Morphology is { } evidence && reuse.ServedWords.Contains(row.Word))
                    answers.TryAdd(row.Word, names.Read(evidence, row.ParserWork));
        missReason = reason;
        return answers;
    }

    // Ids only, as naming readings is slow. A run a longer word list could decline says nothing here.
    internal static Dictionary<string, HashSet<string>> StoredReadingIds(MotifDatabase database, BaselineRecord baseline,
        IReadOnlyList<string> words, LowercasePass casing, IReadOnlyList<AssessmentKind> collect, TrialLimits limits,
        LcmCache cache, string parserPath, CancellationToken cancellationToken)
    {
        var ids = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var assessments = new AssessmentRepository(database);
        var scope = new AssessmentScope.Words(words, collect,
            limits.PerWordLimit, limits.PerWordParserWorkLimit) { Casing = casing, SecondPass = limits.SecondPass };
        if (BeforeAssessmentReuse.FindPartial(database, assessments, baseline.Token, scope, cache, parserPath,
                cancellationToken) is not { } reuse)
            return ids;
        var signatures = new ReadingSignatureReader(cache);
        var served = reuse.ServedWords.ToHashSet(StringComparer.Ordinal);
        var limit = (int?)limits.PerWordLimit?.TotalMilliseconds;
        foreach (var assessment in reuse.AssessmentIds.Where(id =>
                     !ParserTimeLimitRule.Shortens(assessments.GetHeader(id)?.Invocation?.PerWordTimeoutMs, limit)))
            foreach (var row in assessments.StreamMorphology(assessment, served))
                if (row.Morphology is { } evidence && UnknownOf(evidence) is null)
                    ids.TryAdd(row.Word, evidence.Analyses
                        .Select(analysis => (analysis.MorphemeAcceptance is null
                            ? signatures.CaptureVerified(analysis) : analysis).Signature?.Id)
                        .OfType<string>().ToHashSet(StringComparer.Ordinal));
        return ids;
    }

    // One batch of the words, and one more under the second-pass limits for those the first left unfinished.
    private static Dictionary<string, Answer> Parse(IPanGlossInvoker invoker, ProposedProject proposed,
        IReadOnlyList<string> forms, TrialLimits limits, ProjectLocator project, CancellationToken cancellationToken,
        CheckBeforeCache.ResolvedKey? cacheKey = null, Dictionary<string, CheckBeforeCache.Entry>? cacheOut = null)
    {
        if (forms.Count == 0) return new Dictionary<string, Answer>(StringComparer.Ordinal);
        var parsed = RunBatches(invoker, proposed, forms, limits, cancellationToken, cacheKey, cacheOut);
        // Names are read once, after both batches, so a project closed for a wait is loaded again only once.
        var names = new ReadingNames(proposed.Cache, project);
        return parsed.ToDictionary(row => row.Key, row => names.Read(row.Value.Evidence, row.Value.Work),
            StringComparer.Ordinal);
    }

    private static Dictionary<string, (ParseWordEvidence Evidence, long? Work, int? ElapsedMs)> RunBatches(
        IPanGlossInvoker invoker, ProposedProject proposed, IReadOnlyList<string> forms, TrialLimits limits,
        CancellationToken cancellationToken, CheckBeforeCache.ResolvedKey? cacheKey = null,
        Dictionary<string, CheckBeforeCache.Entry>? cacheOut = null, string? fwDataPath = null)
    {
        var parsed = new Dictionary<string, (ParseWordEvidence Evidence, long? Work, int? ElapsedMs)>(StringComparer.Ordinal);
        var (rows, warnings) = Batch(invoker, proposed, forms, limits, cancellationToken, fwDataPath);
        foreach (var (word, evidence, work, elapsedMs) in rows)
            parsed[word] = (BatchInvocationEvidence.WithUnsupportedGrammar(evidence, warnings), work, elapsedMs);
        var stopped = forms.Where(form => parsed.TryGetValue(form, out var row) &&
            UnknownOf(row.Evidence) is "capped" or "timed-out").ToArray();
        if (limits.SecondPass is { } second && stopped.Length > 0)
        {
            var (again, more) = Batch(invoker, proposed, stopped, second, cancellationToken, fwDataPath);
            var both = warnings.Union(more, StringComparer.Ordinal).ToArray();
            foreach (var (word, evidence, work, elapsedMs) in again)
                parsed[word] = (BatchInvocationEvidence.WithUnsupportedGrammar(evidence, both), work, elapsedMs);
        }
        if (cacheKey is not null && cacheOut is not null)
        {
            foreach (var (word, value) in parsed)
            {
                if (CheckBeforeCache.IsDeterministic(value.Evidence))
                    cacheOut[word] = new CheckBeforeCache.Entry(
                        word, value.Evidence, value.Work, value.ElapsedMs,
                        cacheKey.TimeoutMs, cacheKey.SecondPassWork, cacheKey.SecondPassTimeoutMs);
            }
        }
        return parsed;
    }

    // Why the search of a word says less than a finished one, or null when it finished.
    private static string? UnknownOf(ParseWordEvidence evidence) =>
        evidence.InvalidShape ? "not-segmentable"
        : BatchInvocationEvidence.UnsupportedGrammarWarnings(evidence.Unavailable).Length > 0 ? "rule-not-loaded"
        : evidence.Capped ? "capped" : evidence.TimedOut ? "timed-out"
        : evidence.Unavailable.Count > 0 ? "no-answer" : null;

    private static (IReadOnlyList<(string Word, ParseWordEvidence Evidence, long? Work, int? ElapsedMs)> Rows,
        IReadOnlyList<string> Warnings) Batch(IPanGlossInvoker invoker,
        ProposedProject proposed, IReadOnlyList<string> forms, TrialLimits limits, CancellationToken cancellationToken,
        string? fwDataPath = null)
    {
        var project = fwDataPath ?? proposed.FwDataPath;
        var folder = proposed.NewWorkDirectory();
        var request = new PanGlossRequest.Batch(project, forms, limits.PerWordLimit,
            limits.PerWordParserWorkLimit)
        {
            CollectAnalyses = true,
            ScreenFirst = true,
            WorkDirectory = folder,
            StallWindow = ParseRunLimits.BatchStallWindow((int?)limits.PerWordLimit?.TotalMilliseconds),
        };
        var outcome = proposed.RunParser(() => invoker.RunAsync(request, "check", cancellationToken));
        var warnings = Array.Empty<string>();
        switch (outcome)
        {
            case PanGlossOutcome.Completed completed when completed.ReadInPart:
                throw Failed(RefusalCodes.CheckParserRefused,
                    "pangloss could not read the project's writing systems, so its answers are not used.");
            case PanGlossOutcome.Completed completed:
                warnings = BatchInvocationEvidence.UnsupportedGrammarWarningsIn(completed.StandardError);
                break;
            case PanGlossOutcome.Cancelled:
                throw new OperationCanceledException(cancellationToken);
            case PanGlossOutcome.Refused refused:
                throw new ParserFailure(ParserExecutionRefusal.From(RefusalCodes.CheckParserRefused, project, refused));
            case PanGlossOutcome.MemoryLimit memory:
                throw new ParserFailure(ParserMemoryRefusal.From(project, memory.Kill));
            case PanGlossOutcome.Unavailable { SlotsBusy: true } busy:
                throw new ParserFailure(SlotsBusyRefusal.From(busy.Detail, project));
            case PanGlossOutcome.Unavailable unavailable:
                throw Failed(RefusalCodes.CheckParserUnavailable, unavailable.Message);
            default:
                throw Failed(RefusalCodes.CheckParserRefused, outcome.Message);
        }
        var tsv = BatchTsvParser.ReadFile(Path.Combine(folder, "out.tsv"))
            .ToDictionary(row => row.Index, row => (row.ParserWork, ElapsedMs: (int?)row.ElapsedMs, row.Outcome));
        var rows = ParseMorphEvidence.ReadFile(Path.Combine(folder, "analyses.jsonl"), forms)
            .Select(row =>
            {
                var hasStats = tsv.TryGetValue(row.Index, out var stats);
                var evidence = hasStats && stats.Outcome == WordOutcome.MemoryCapped
                    ? row with { MemoryCapped = true }
                    : row;
                return (evidence.Word, evidence, hasStats ? stats.ParserWork : null, hasStats ? stats.ElapsedMs : null);
            }).ToArray();
        Directory.Delete(folder, recursive: true);
        return (rows, warnings);
    }

    private static ParserFailure Failed(string code, string message) =>
        new(new Refusal(code, FailureReason.Refused, message));

    internal static CheckResponse Compare(IReadOnlyList<string> words, IReadOnlyList<string> never, LowercasePass casing,
        IReadOnlyDictionary<string, Answer> before, IReadOnlyDictionary<string, Answer> after,
        IReadOnlyList<ReviewPlannedCase>? cases = null, IReadOnlySet<string>? declaredSets = null,
        DeclaredRetargets? retargets = null, EntryMergeMap? merges = null, PatternExcuses? excuses = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? negativeSetIdsByWord = null)
    {
        merges ??= EntryMergeMap.Empty;
        // A word FieldWorks cannot parse as written is tried lowercased, and takes that row's answer.
        Answer Of(IReadOnlyDictionary<string, Answer> side, string word)
        {
            var (read, lowered) = casing.AnswersFor(word, form => side.GetValueOrDefault(form),
                answer => answer.Readings.Count > 0);
            var own = read ?? new Answer([], "no-answer", null);
            if (lowered is null) return own;
            // A search of the word as written that did not finish stays unfinished, whatever the lowercase form gave.
            var unfinished = own.Unknown is "capped" or "timed-out" or "rule-not-loaded" ? own.Unknown : null;
            return lowered.Readings.Count > 0
                ? lowered with { Unknown = unfinished ?? lowered.Unknown }
                : own with
                {
                    // Unreadable as written, the word is unfinished for whatever stopped its lowercase form.
                    Unknown = own.Unknown is null or "not-segmentable" ? lowered.Unknown ?? own.Unknown : own.Unknown,
                };
        }

        // The Trial's own classifier and gate facts decide what was lost and what holds.
        var gate = new TrialGateEvidence { Merges = merges };
        var unread = new SortedSet<string>(StringComparer.Ordinal);
        var lostExpected = new Dictionary<string, List<ApprovedMorphology>>(StringComparer.Ordinal);
        var negativeOnly = new HashSet<string>(StringComparer.Ordinal);
        var unmeasured = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in cases ?? [])
        {
            var (old, now) = (Of(before, item.Word), Of(after, item.Word));
            var first = new TrialReviewObservation(item.CaseKey, item.Word, "", old.Evidence is { } x
                ? x with { Word = item.Word } : null);
            var second = new TrialReviewObservation(item.CaseKey, item.Word, "", now.Evidence is { } y
                ? y with { Word = item.Word } : null);
            var delta = ReviewCaseClassifier.Compare(new ReviewCaseFacts(item.CaseKey, item.WordKey, item.Word,
                item.WritingSystemId, first.Morphology, second.Morphology, item.Assertions, item.Memberships)
            {
                IdentityAvailable = !string.IsNullOrWhiteSpace(item.WritingSystemId),
                Retargeted = TrialReviewPublisher.Retargeted(retargets, merges, item.Assertions),
            });
            delta = delta with
            {
                Readings = TrialReviewPublisher.Readings(item.Assertions, first, Side.Before)
                    .Concat(TrialReviewPublisher.Readings(item.Assertions, second, Side.After)).ToArray(),
            };
            // Lost readings are judged from each side's own answers, as a Trial judges them.
            var lower = casing.Expand([item.Word]).Words.ElementAtOrDefault(1);
            TrialReviewObservation? Observed(IReadOnlyDictionary<string, Answer> answers, string form) =>
                answers.GetValueOrDefault(form)?.Evidence is { } evidence
                    ? new TrialReviewObservation(item.CaseKey, form, "", evidence) : null;
            TrialReviewObservation?[] Lowered(IReadOnlyDictionary<string, Answer> answers) =>
                lower is null ? [] : [Observed(answers, lower)];
            var sides = LostReadingSides.Both(item.Assertions, Observed(before, item.Word), Lowered(before),
                Observed(after, item.Word), Lowered(after));
            if (sides.Unmeasured && WordTrialVerdict.MeantToParse(delta))
            {
                var reason = lower is null ? null : after.GetValueOrDefault(lower)?.Unknown;
                unmeasured[item.Word] = reason ?? "no-answer";
                delta = delta with { After = delta.After with { Completion = Completion.Unavailable, Parsed = null } };
            }
            if (ReviewCaseClassifier.IsNegativeOnly(delta)) negativeOnly.Add(item.Word);
            gate.Add(delta, declaredSets, WordTrialVerdict.MeantToParse(delta)
                ? (sides.Before, sides.After) : null,
                () => excuses?.For(item.Word, item.CaseKey, now.Evidence is { } shown ? shown with { Word = item.Word } : null));
            if (WordTrialVerdict.MeantToParse(delta) && delta.Before.Parsed == false && delta.After.Parsed == false)
                unread.Add(item.Word);
            var ids = delta.ReadingLosses.SelectMany(loss => loss.AssertionIds).ToHashSet(StringComparer.Ordinal);
            if (ids.Count == 0) continue;
            if (!lostExpected.TryGetValue(item.Word, out var expected)) lostExpected[item.Word] = expected = [];
            expected.AddRange(item.Assertions.Where(assertion => ids.Contains(assertion.Id))
                .Select(assertion => assertion.Morphology).OfType<ApprovedMorphology>());
        }
        // Rejected as written, a word parses through its lowercase form, so that form stopping loses it, as in a Trial.
        bool LowercaseStopped(string word) =>
            before.GetValueOrDefault(word) is { Unknown: "not-segmentable" } &&
            casing.Expand([word]).Words.ElementAtOrDefault(1) is { } lower &&
            before.GetValueOrDefault(lower) is { Unknown: null, Readings.Count: > 0 } &&
            after.GetValueOrDefault(lower) is { Unknown: null, Readings.Count: 0 };
        var lowercaseStopped = words.Where(word => !negativeOnly.Contains(word) && LowercaseStopped(word))
            .ToHashSet(StringComparer.Ordinal);
        // One lost word when both spellings are named: the lowercase one, as a Trial names it.
        foreach (var word in lowercaseStopped)
        {
            var lower = casing.Expand([word]).Words[1];
            gate.AddLostForm(words.Contains(lower) ? lower : word);
        }
        var losses = gate.Losses;
        var held = gate.HeldWords.Concat(gate.DoubledWords).Concat(gate.SplitListedWords).ToHashSet(StringComparer.Ordinal);
        var stoppedParsing = losses.NewNoParseWords.ToHashSet(StringComparer.Ordinal);
        var lostApproved = new List<CheckReadings>();
        var stoppedRows = new List<CheckReadings>();
        var same = new List<CheckReplaced>();
        var gained = new List<CheckGained>();
        var lost = new List<CheckReadings>();
        var doubled = new List<CheckDoubled>();
        var unknown = new List<CheckUnknown>();
        var sameText = 0;
        var silent = new List<string>();
        var open = new List<string>();
        var partialTally = new PartialLossTally();
        static SIL.Motif.Contract.HandAnalysis.ReadingSignature[]? SignaturesOf(Answer answer)
        {
            if (answer.Evidence?.Analyses is { Count: > 0 } analyses)
                return analyses.All(a => a.Signature is not null) ? [.. analyses.Select(a => a.Signature!)] : null;
            return answer.Readings.Count > 0 && answer.Readings.All(r => r.Analysis?.Signature is not null)
                ? [.. answer.Readings.Select(r => r.Analysis!.Signature!)]
                : null;
        }
        foreach (var word in words)
        {
            var (old, now) = (Of(before, word), Of(after, word));
            var goneReadings = old.Readings.ExceptBy(now.Readings.Select(r => r.Key), r => r.Key).ToList();
            var approved = !lostExpected.TryGetValue(word, out var morphologies) ? [] : goneReadings
                .Where(reading => morphologies.Any(expected => AnalysisMorphologyMatcher.Matches(reading.Analysis!, expected)))
                .ToList();
            if (lostExpected.ContainsKey(word))
                lostApproved.Add(new CheckReadings(word, approved.Select(reading => reading.Text).ToArray()));
            if (stoppedParsing.Contains(word))
                stoppedRows.Add(new CheckReadings(word, old.Readings.Select(reading => reading.Text).ToArray()));
            if (lowercaseStopped.Contains(word) && now.Readings.Count == 0) continue;
            // Its lowercase form cannot say whether it still has a reading the word had only through it.
            if (unmeasured.TryGetValue(word, out var cannotSay))
            {
                unknown.Add(new CheckUnknown(word, "after", cannotSay));
                continue;
            }
            // A word the old grammar could not segment is judged on its own after the Draft.
            if (old.Unknown == "not-segmentable" && now.Unknown is null)
            {
                if (now.Readings.Count > 0)
                {
                    gained.Add(new CheckGained(word, now.Readings.Select(r => r.Text).ToArray(), 0, now.Readings.Count)
                    {
                        Note = "before: could not be read",
                    });
                    if (held.Contains(word))
                        doubled.Add(new CheckDoubled(word, 0, now.Readings.Count));
                }
                else
                {
                    if (unread.Contains(word)) open.Add(word);
                    silent.Add(word);
                }
                continue;
            }
            // A gold or approved word that never had a reading is not the Draft's doing.
            if (unread.Contains(word) && old.Unknown is null or "not-segmentable" && now.Unknown is null or "not-segmentable")
            {
                open.Add(word);
                if (old.Unknown is not null || now.Unknown is not null) continue;
            }
            if (old.Unknown is not null || now.Unknown is not null)
            {
                unknown.Add(new CheckUnknown(word,
                    old.Unknown is null ? "after" : now.Unknown is null ? "before" : "both", now.Unknown ?? old.Unknown!));
                continue;
            }
            if (old.Readings.Count == 0 && now.Readings.Count == 0) silent.Add(word);
            if (SignaturesOf(old) is { } oldSigs && SignaturesOf(now) is { } nowSigs)
            {
                if (before.GetValueOrDefault(word) is not { Readings.Count: > 0 } &&
                    casing.LowercaseOf(word) is { } lowerForm &&
                    after.GetValueOrDefault(word) is { Readings.Count: > 0 } &&
                    after.GetValueOrDefault(lowerForm) is { Unknown: null, Readings.Count: > 0 } lowerAfter &&
                    SignaturesOf(lowerAfter) is { } lowerSigs)
                    nowSigs = [.. nowSigs, .. lowerSigs];
                partialTally.Add(word, WordComparisonEngine.PairReadings(oldSigs, nowSigs, merges));
            }
            var newReadings = now.Readings.ExceptBy(old.Readings.Select(r => r.Key), r => r.Key).ToList();
            // Lowercase readings belong to the lowercase wordform: one it still has is not gone.
            if (before.GetValueOrDefault(word) is not { Readings.Count: > 0 } && casing.LowercaseOf(word) is { } lowercase &&
                after.GetValueOrDefault(word) is { Readings.Count: > 0 } &&
                after.GetValueOrDefault(lowercase) is { } kept)
                goneReadings.RemoveAll(gone => !approved.Contains(gone) && kept.Readings.Any(r => r.Key == gone.Key));
            // One gone reading pairs with one new one, so a reading split in two still counts one gained.
            foreach (var gone in goneReadings.ToArray())
            {
                if (newReadings.FindIndex(reading => reading.Shape == gone.Shape) is not (>= 0 and var at)) continue;
                same.Add(new CheckReplaced(word, gone.Text, newReadings[at].Text));
                newReadings.RemoveAt(at);
                goneReadings.Remove(gone);
                approved.Remove(gone);
            }
            var added = newReadings.Select(r => r.Text).ToList();
            var removed = stoppedParsing.Contains(word) ? []
                : goneReadings.Except(approved).Select(r => r.Text).ToList();
            var renamed = 0;
            foreach (var text in removed.ToArray())
                if (added.Remove(text))
                {
                    removed.Remove(text);
                    renamed++;
                }
            if (renamed > 0) sameText++;
            if (added.Count > 0) gained.Add(new CheckGained(word, added, old.Readings.Count, now.Readings.Count));
            if (removed.Count > 0) lost.Add(new CheckReadings(word, removed));
            if (held.Contains(word))
                doubled.Add(new CheckDoubled(word, old.Readings.Count, now.Readings.Count));
        }

        var parsing = new List<CheckReadings>();
        var neverUnknown = new List<CheckUnknown>();
        var judged = 0;
        foreach (var form in never)
        {
            var now = Of(after, form);
            if (now.Readings.Count > 0) parsing.Add(new CheckReadings(form, now.Readings.Select(r => r.Text).ToArray()));
            if (now.Readings.Count > 0 || now.Unknown is null) judged++;
            else neverUnknown.Add(new CheckUnknown(form, "after", now.Unknown));
        }
        CheckUnkeptNeverForms? unkeptNever = null;
        if (never.Count > 0)
        {
            var activeSets = declaredSets ?? (IReadOnlySet<string>)new HashSet<string>(StringComparer.Ordinal);
            var unkept = never
                .Where(form => !(negativeSetIdsByWord is not null &&
                    negativeSetIdsByWord.TryGetValue(form, out var setIds) &&
                    setIds.Any(activeSets.Contains)))
                .Select(form => form.Normalize(NormalizationForm.FormC))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (unkept.Length > 0)
            {
                unkeptNever = new CheckUnkeptNeverForms(
                    unkept.Length,
                    unkept,
                    "motif config add-word-set --project <fwdata> --id <set-id> --name \"<Name>\" --role negative --words <file> --reason \"<why>\" --confirmed-by \"<who>\"");
            }
        }

        // A Trial's sum, so the two never differ for the same words.
        static ParserWorkSum.Side? SideOf(IReadOnlyDictionary<string, Answer> side, string form)
        {
            if (side.GetValueOrDefault(form) is not { } answer) return null;
            var evidence = answer.Evidence;
            // A rule that did not load is named ahead of a limit, so the limit is read from the evidence too.
            var stopped = answer.Unknown is "capped" or "timed-out" || evidence is { Capped: true } or { TimedOut: true };
            var noAnswer = !stopped && (evidence is null || !ReviewCaseClassifier.InventoryRejected(evidence, form) &&
                (evidence.InvalidShape || evidence.Refusal is not null ||
                 !evidence.Unavailable.All(BatchInvocationEvidence.IsUnsupportedGrammarWarning)));
            return new ParserWorkSum.Side(answer.Work, stopped, NoAnswer: noAnswer, InPart: answer.Warnings.Count > 0,
                Screened: evidence is { Screened: true });
        }
        var sum = ParserWorkSum.Of(casing.Expand(words).Words
            .Select(form => (form, SideOf(before, form), SideOf(after, form))));

        var negativeConflicts = negativeSetIdsByWord is { Count: > 0 }
            ? gained
                .Select(row => negativeSetIdsByWord.TryGetValue(row.Word, out var setIds) && setIds.Count > 0
                    ? new CheckNegativeConflict(row.Word, setIds, row.Readings)
                    : null)
                .OfType<CheckNegativeConflict>()
                .ToArray()
            : [];
        var refusedGuesses = words
            .Select(word =>
            {
                var now = Of(after, word);
                var evidence = now.Evidence;
                if (RefusedListedStemGuess.StemsOf(evidence?.RefusedListedStemGuesses).Count == 0 &&
                    after.GetValueOrDefault(word) is { Unknown: "not-segmentable" } &&
                    casing.Expand([word]).Words.ElementAtOrDefault(1) is { } lower)
                    evidence = after.GetValueOrDefault(lower)?.Evidence ?? evidence;
                var stems = RefusedListedStemGuess.StemsOf(evidence?.RefusedListedStemGuesses);
                return stems.Count == 0 ? null : new CheckRefusedGuess(word, stems) { NoReading = now.Readings.Count == 0 };
            })
            .OfType<CheckRefusedGuess>()
            .ToArray();

        var partialSummary = partialTally.Summary([]);
        return new CheckResponse("", "", "", words.Count, 0, Rows(gained), Rows(lost), sameText, Rows(doubled),
            new CheckNever(never.Count, judged, parsing, neverUnknown) { Unkept = unkeptNever }, Rows(unknown), Rows(silent),
            before.Values.Concat(after.Values).SelectMany(answer => answer.Warnings).Distinct(StringComparer.Ordinal)
                .ToArray(),
            new CheckParserWork(sum.WorkBefore, sum.WorkAfter, sum.WordsCompared, sum.LeftOut, sum.GrammarLoadedInPart), 0, null)
        {
            StoppedParsing = Rows(stoppedRows),
            LostApproved = Rows(lostApproved),
            SameReading = Rows(same),
            AllomorphChanges = partialSummary.AllomorphOnly is { Changes.Count: > 0 } allomorphOnly
                ? Rows(allomorphOnly.Changes) : null,
            SenseReduced = partialSummary.SenseReduced is { Changes.Count: > 0 } senseReduced
                ? Rows(senseReduced.Changes) : null,
            OpenWords = Rows(open),
            Hold = HoldsOf(gate, sum),
            NegativeSetConflicts = negativeConflicts.Length == 0 ? null : Rows(negativeConflicts),
            RefusedListedStemGuesses = refusedGuesses.Length == 0 ? null : Rows(refusedGuesses),
            PatternsNotRead = excuses?.Unavailable == true
                ? "The Baseline's ambiguity patterns or the project's opinions could not be read, so every double is listed."
                : null,
        };
    }

    // Each kind of hold, with its count: declaring one leaves the others.
    private static string? HoldsOf(TrialGateEvidence gate, ParserWorkChange work)
    {
        var holds = new List<TrialHold>();
        void Add(IReadOnlyList<string> words, Func<IReadOnlyList<string>, TrialHold> hold)
        {
            if (words.Count > 0) holds.Add(hold(words));
        }

        Add(gate.HeldWords, TrialGateEvaluation.HeldHold);
        Add(gate.DoubledWords, TrialGateEvaluation.DoubledHold);
        Add(gate.SplitListedWords, TrialGateEvaluation.SplitListedHold);
        Add(gate.HoldUndecidedWords, TrialGateEvaluation.UnidentifiedHold);
        var lostReadings = gate.LostCauses([]);
        if (lostReadings.Held.Count > 0) holds.Add(TrialGateEvaluation.LostReadingsHold(lostReadings.Causes, lostReadings.Held));
        if (work.OverLimit == true) holds.Add(TrialGateEvaluation.WorkHold());

        return WordComparisonEngine.FormatHolds(holds, lostReadings.Causes, lostReadings.Held, work);
    }

    private static CheckRows<T> Rows<T>(IReadOnlyList<T> rows) =>
        new(rows.Count, rows);

    internal static TrialLimits DefaultLimits()
    {
        var rate = ParserWorkLimitEstimator.TypicalMachineRate;
        var first = ParseRunLimits.Resolve(SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), rate);
        return first with
        {
            SecondPass = ParseRunLimits.SecondPass(rate, null, first.PerWordParserWorkLimit, first.PerWordLimit),
        };
    }

    // The parser reads the project's decomposed text, so a composed word would otherwise match nothing.
    private static IReadOnlyList<string> Distinct(IReadOnlyList<string> words) => words
        .Select(word => word.Trim().Normalize(NormalizationForm.FormD))
        .Where(word => word.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    // What Linux charges this process and the children it has waited for; files in memory are not charged.
    private static long? BytesWritten()
    {
        if (!Host.Platform.HostPlatform.IsLinux) return null;
        const string Label = "write_bytes:";
        var line = File.ReadLines("/proc/self/io").FirstOrDefault(row => row.StartsWith(Label, StringComparison.Ordinal));
        return line is null ? null : long.Parse(line.AsSpan(Label.Length).Trim(), CultureInfo.InvariantCulture);
    }

    private static CommandOutcome<CheckResponse> Refused(string code, FailureReason reason, string message) =>
        CommandOutcome<CheckResponse>.Refused(new Refusal(code, reason, message));
}
