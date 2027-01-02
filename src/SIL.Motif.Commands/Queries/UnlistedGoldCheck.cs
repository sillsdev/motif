using SIL.LCModel;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Selects and evaluates gold or approved words that the caller did not list in <c>--words</c>, so <c>check</c> can
/// warn about a lost gold-word reading before a Trial runs.
/// </summary>
internal static class UnlistedGoldCheck
{
    /// <summary>Most unlisted gold/approved words parsed when the Affected Set cannot narrow them.</summary>
    internal const int MaxUnboundedWords = 100;

    /// <summary>Time cap for the marked screen inside <c>check</c>.</summary>
    internal static readonly TimeSpan ScreenBudget = TimeSpan.FromSeconds(30);

    internal const string KindStoppedParsing = "stopped-parsing";
    internal const string KindLostApproved = "lost-approved";
    internal const string KindLostReading = "lost-reading";

    internal const string SelectionAffectedSet = "affected-set";
    internal const string SelectionDirectWords = "direct-words";
    internal const string SelectionAllBounded = "all-bounded";
    internal const string SelectionSkippedUnbounded = "skipped-unbounded";
    internal const string SelectionSkippedLimit = "skipped-limit";

    internal sealed record Selection(
        IReadOnlyList<string> Words,
        int TotalUnlisted,
        int Skipped,
        string Kind,
        string? Note);

    /// <summary>
    /// Chooses which unlisted gold/approved words to parse using the Affected Set, falling back cleanly when the
    /// Affected Set is unbounded or unavailable so <c>check</c> stays fast and predictable.
    /// </summary>
    /// <returns>Null when there are no unlisted gold/approved words or the Draft changes nothing the parser reads.</returns>
    internal static Selection? Select(
        IReadOnlyList<string> unlistedGoldWords,
        bool grammarUnchanged,
        BatchParseImpact preApplyImpact,
        bool hasPrerequisites,
        IReadOnlyList<OperationEnvelope> allOperations,
        string beforeFwDataPath,
        string? baselineLockPath,
        LcmCache afterCache,
        string afterFwDataPath,
        ProjectLocator project,
        IPanGlossInvoker invoker,
        string? parserPath,
        LowercasePass casing,
        IReadOnlySet<string> listedForms,
        int room,
        CancellationToken cancellationToken)
    {
        if (unlistedGoldWords.Count == 0 || grammarUnchanged)
            return null;

        if (room <= 0)
            return new Selection([], unlistedGoldWords.Count, unlistedGoldWords.Count, SelectionSkippedLimit,
                $"Check's {CheckCommand.MaxWords:N0}-word limit left no room for {unlistedGoldWords.Count:N0} unlisted gold/approved word(s); pass --words or run a Trial.");

        Selection Unbounded(string reason)
        {
            var cap = Math.Min(MaxUnboundedWords, room);
            var requiredForms = CountNewExpandedForms(unlistedGoldWords, casing, listedForms);
            if (requiredForms <= cap)
            {
                return new Selection(unlistedGoldWords, unlistedGoldWords.Count, 0, SelectionAllBounded,
                    $"Affected Set was unbounded ({reason}); checked all {unlistedGoldWords.Count:N0} unlisted gold/approved word(s).");
            }
            return new Selection([], unlistedGoldWords.Count, unlistedGoldWords.Count, SelectionSkippedUnbounded,
                $"Affected Set was unbounded ({reason}), and {unlistedGoldWords.Count:N0} unlisted gold/approved word(s) ({requiredForms:N0} forms) exceed the {cap:N0}-form fallback cap; pass --words or run a Trial.");
        }

        if (!hasPrerequisites && preApplyImpact.FirstUnmarkable is { } staticUnmarkable)
            return Unbounded($"{AffectedFallbacks.Unmarkable}:{staticUnmarkable.Kind}");

        AffectedMarks marks;
        try
        {
            using var beforeScope = BaselineReadScope.Open(beforeFwDataPath);
            marks = AffectedMarks.Compute(allOperations, beforeScope.Cache, afterCache);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Unbounded("before-unreadable");
        }

        if (marks.Unmarkable.FirstOrDefault() is { } unmarkable)
            return Unbounded($"{AffectedFallbacks.Unmarkable}:{unmarkable.WholeCorpusKind ?? unmarkable.Kind}");

        var goldSet = unlistedGoldWords.ToHashSet(StringComparer.Ordinal);
        var direct = marks.DirectWords
            .Select(AffectedSet.Normalize)
            .Where(goldSet.Contains)
            .ToHashSet(StringComparer.Ordinal);

        if (!marks.Queries.Any())
        {
            var (chosen, skipped) = CapToRoom(direct.Order(StringComparer.Ordinal).ToArray(), casing, listedForms, room);
            var note = skipped > 0
                ? $"Check's {CheckCommand.MaxWords:N0}-word limit left {skipped:N0} affected unlisted gold/approved word(s) unchecked; pass --words or run a Trial."
                : null;
            return new Selection(chosen, unlistedGoldWords.Count, skipped, SelectionDirectWords, note);
        }

        if (ListedStemGuesses.RefusedFor(project.FullFwDataPath))
            return Unbounded(AffectedFallbacks.ListedStemGuessesRefused);

        var screenWords = casing.Expand(unlistedGoldWords).Words
            .Select(AffectedSet.Normalize)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Release any cached before-project copy before running the screen or waiting on its lock/slot.
        BaselineReadScope.ReleaseActiveCache();

        MarkedScreenRun screen;
        IMarkedScreenSource? source = null;
        try
        {
            source = AffectedSubject.Source.Value is { } hook
                ? hook()
                : new MarkedScreenSource(invoker, ownsInvoker: false, parserPath: parserPath);
            using var budget = new AffectedBudget(ScreenBudget, boundSlotWait: true);
            using var baselineLease = baselineLockPath is null
                ? null
                : AssessmentRunLock.AcquireForBaseline(baselineLockPath, cancellationToken);
            screen = source.Screen(
                new MarkedScreenInput(beforeFwDataPath, afterFwDataPath, marks, screenWords, project.FullFwDataPath)
                {
                    Budget = budget,
                },
                _ => { },
                cancellationToken);
        }
        catch (AffectedScratchException)
        {
            return Unbounded(AffectedFallbacks.ScreenUnavailable);
        }
        finally
        {
            (source as IDisposable)?.Dispose();
        }

        if (screen.WholeCorpusReason is not null || screen.Fallbacks.Count > 0)
            return Unbounded(screen.WholeCorpusReason ?? AffectedFallbacks.QueryRefused);

        var answers = screen.Words.ToDictionary(
            word => AffectedSet.Normalize(word.Form),
            word => word.Verdict,
            StringComparer.Ordinal);
        bool MaybeAffected(string form) => !answers.TryGetValue(form, out var verdict) || verdict != "no";

        var affected = unlistedGoldWords
            .Where(word =>
                direct.Contains(word) ||
                MaybeAffected(AffectedSet.Normalize(word)) ||
                (casing.LowercaseOf(word) is { } lower && MaybeAffected(AffectedSet.Normalize(lower))))
            .ToArray();

        var (bounded, omitted) = CapToRoom(affected, casing, listedForms, room);
        var limitNote = omitted > 0
            ? $"Check's {CheckCommand.MaxWords:N0}-word limit left {omitted:N0} affected unlisted gold/approved word(s) unchecked; pass --words or run a Trial."
            : null;
        return new Selection(bounded, unlistedGoldWords.Count, omitted, SelectionAffectedSet, limitNote);
    }

    private static int CountNewExpandedForms(
        IReadOnlyList<string> words, LowercasePass casing, IReadOnlySet<string> listedForms)
    {
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in words)
        {
            foreach (var form in casing.Expand([word]).Words)
            {
                if (!listedForms.Contains(form))
                    added.Add(form);
            }
        }
        return added.Count;
    }

    internal static (IReadOnlyList<string> Chosen, int Skipped) CapToRoom(
        IReadOnlyList<string> orderedWords, LowercasePass casing, IReadOnlySet<string> listedForms, int room)
    {
        var chosen = new List<string>(Math.Min(orderedWords.Count, room));
        var expandedForms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in orderedWords)
        {
            var expanded = casing.Expand([word]).Words;
            var added = expanded.Count(form => !listedForms.Contains(form) && !expandedForms.Contains(form));
            if (expandedForms.Count + added > room)
                continue;
            chosen.Add(word);
            foreach (var form in expanded)
            {
                if (!listedForms.Contains(form))
                    expandedForms.Add(form);
            }
        }
        return (chosen, orderedWords.Count - chosen.Count);
    }

    /// <summary>
    /// Evaluates the selected unlisted gold/approved cases with the Trial gate's own classifier and lost-reading cause
    /// grouping.
    /// </summary>
    internal static CheckUnlistedGold Evaluate(
        Selection selection,
        IReadOnlyList<ReviewPlannedCase> selectedCases,
        LowercasePass casing,
        IReadOnlyDictionary<string, CheckCommand.Answer> before,
        IReadOnlyDictionary<string, CheckCommand.Answer> after,
        IReadOnlySet<string>? declaredSets,
        DeclaredRetargets? retargets,
        EntryMergeMap merges)
    {
        if (selection.Words.Count == 0 || selectedCases.Count == 0)
        {
            return new CheckUnlistedGold(
                selection.TotalUnlisted, selection.Words.Count, selection.Skipped, selection.Kind, [], [])
            {
                Note = selection.Note,
            };
        }

        CheckCommand.Answer Of(IReadOnlyDictionary<string, CheckCommand.Answer> side, string word)
        {
            var (read, lowered) = casing.AnswersFor(word, form => side.GetValueOrDefault(form),
                answer => answer.Readings.Count > 0);
            var own = read ?? new CheckCommand.Answer([], "no-answer", null);
            if (lowered is null) return own;
            var unfinished = own.Unknown is "capped" or "timed-out" or "rule-not-loaded" ? own.Unknown : null;
            return lowered.Readings.Count > 0
                ? lowered with { Unknown = unfinished ?? lowered.Unknown }
                : own with
                {
                    Unknown = own.Unknown is null or "not-segmentable" ? lowered.Unknown ?? own.Unknown : own.Unknown,
                };
        }

        var gate = new TrialGateEvidence { Merges = merges };
        var lostExpected = new Dictionary<string, List<ApprovedMorphology>>(StringComparer.Ordinal);
        var negativeOnly = new HashSet<string>(StringComparer.Ordinal);
        var unmeasured = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in selectedCases)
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
            var lower = casing.Expand([item.Word]).Words.ElementAtOrDefault(1);
            TrialReviewObservation? Observed(IReadOnlyDictionary<string, CheckCommand.Answer> answers, string form) =>
                answers.GetValueOrDefault(form)?.Evidence is { } evidence
                    ? new TrialReviewObservation(item.CaseKey, form, "", evidence) : null;
            TrialReviewObservation?[] Lowered(IReadOnlyDictionary<string, CheckCommand.Answer> answers) =>
                lower is null ? [] : [Observed(answers, lower)];
            var sides = LostReadingSides.Both(item.Assertions, Observed(before, item.Word), Lowered(before),
                Observed(after, item.Word), Lowered(after));
            if (sides.Unmeasured && WordTrialVerdict.MeantToParse(delta))
            {
                unmeasured.Add(item.Word);
                delta = delta with { After = delta.After with { Completion = Completion.Unavailable, Parsed = null } };
            }
            if (ReviewCaseClassifier.IsNegativeOnly(delta)) negativeOnly.Add(item.Word);
            gate.Add(delta, declaredSets, WordTrialVerdict.MeantToParse(delta) ? (sides.Before, sides.After) : null);
            var ids = delta.ReadingLosses.SelectMany(loss => loss.AssertionIds).ToHashSet(StringComparer.Ordinal);
            if (ids.Count == 0) continue;
            if (!lostExpected.TryGetValue(item.Word, out var expected)) lostExpected[item.Word] = expected = [];
            expected.AddRange(item.Assertions.Where(assertion => ids.Contains(assertion.Id))
                .Select(assertion => assertion.Morphology).OfType<ApprovedMorphology>());
        }

        foreach (var word in selection.Words)
        {
            if (negativeOnly.Contains(word)) continue;
            var lowercaseStopped =
                before.GetValueOrDefault(word) is { Unknown: "not-segmentable" } &&
                casing.Expand([word]).Words.ElementAtOrDefault(1) is { } lower &&
                before.GetValueOrDefault(lower) is { Unknown: null, Readings.Count: > 0 } &&
                after.GetValueOrDefault(lower) is { Unknown: null, Readings.Count: 0 };
            if (lowercaseStopped)
                gate.AddLostForm(word);
        }

        var stoppedParsing = gate.Losses.NewNoParseWords.ToHashSet(StringComparer.Ordinal);
        var lostCauses = gate.LostCauses([]);
        var lostReadingHeld = lostCauses.Held.ToHashSet(StringComparer.Ordinal);
        var losses = new List<CheckUnlistedGoldLoss>();
        foreach (var word in selection.Words)
        {
            var (old, now) = (Of(before, word), Of(after, word));
            if (stoppedParsing.Contains(word))
            {
                losses.Add(new CheckUnlistedGoldLoss(
                    word, KindStoppedParsing, old.Readings.Select(r => r.Text).ToArray(), []));
                continue;
            }
            if (unmeasured.Contains(word)) continue;
            var goneReadings = old.Readings.ExceptBy(now.Readings.Select(r => r.Key), r => r.Key).ToList();
            if (lostExpected.TryGetValue(word, out var morphologies))
            {
                var approved = goneReadings
                    .Where(reading => morphologies.Any(expected => AnalysisMorphologyMatcher.Matches(reading.Analysis!, expected)))
                    .Select(reading => reading.Text)
                    .ToArray();
                losses.Add(new CheckUnlistedGoldLoss(
                    word, KindLostApproved, approved, now.Readings.Select(r => r.Text).ToArray()));
                continue;
            }
            if (lostReadingHeld.Contains(word))
            {
                var lostTexts = goneReadings.Select(r => r.Text).ToArray();
                losses.Add(new CheckUnlistedGoldLoss(
                    word, KindLostReading, lostTexts, now.Readings.Select(r => r.Text).ToArray()));
            }
        }

        return new CheckUnlistedGold(
            selection.TotalUnlisted,
            selection.Words.Count,
            selection.Skipped,
            selection.Kind,
            losses,
            lostCauses.Causes)
        {
            Note = selection.Note,
        };
    }
}
