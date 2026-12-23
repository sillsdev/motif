using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Review;

/// <summary>The shared verdict over a Trial's captured facts, independent of retained detail pages.</summary>
public static class TrialGateEvaluation
{
    /// <summary>Ends a gate reason that no declared expected loss can clear.</summary>
    public const string NoLossWaiverRemedy = "then run a fresh Trial.";

    /// <summary>Identifies reports that cannot determine whether an approved word gained an unapproved second Reading.</summary>
    public const string HoldIdentityUnavailable = "reading-hold-identity-unavailable";

    /// <summary>Identifies reports where an approved word keeps no Baseline Reading and gains more; every Reading has an exact identity.</summary>
    public const string BaselineReplaced = "reading-baseline-replaced";

    /// <summary>Named losses and Baseline-parsed words whose candidate search stopped.</summary>
    public sealed record GateWords(IReadOnlyList<string>? LostWords, IReadOnlyList<string>? StoppedWords)
    {
        /// <summary>Canary words that had an analysis in the Baseline and changed it.</summary>
        public IReadOnlyList<string> ChangedCanaryWords { get; init; } = [];
    }

    /// <summary>The most changed canary words the gate reason names.</summary>
    public const int MaxNamedCanaryWords = 5;

    private static string CanaryReason(IReadOnlyList<string> changed)
    {
        var named = changed.Order(StringComparer.Ordinal).Take(MaxNamedCanaryWords).ToArray();
        var more = changed.Count - named.Length;
        return changed.Count + " canary word(s) changed their analyses: " + string.Join(", ", named) +
               (more > 0 ? " and " + more + " more (the canary-changed Alerts of `motif proposal trial --json`)" : "") +
               ". The Affected Set said this change could not touch them, so other words outside it may have changed unmeasured. " +
               "Run `motif trial --project <fwdata> <proposalId> --scope all --wait`, which parses every word, " + NoLossWaiverRemedy;
    }

    /// <summary>
    /// The gate of a report. <c>loss</c> when a measured word lost its analysis or a confirmed reading and is not in
    /// <paramref name="expectedLosses"/>; otherwise <c>unmeasured</c> when evidence is incomplete, no words were
    /// measured, the Texts and corpus hold no words, a canary word changed, a word that had a Baseline analysis
    /// stopped before it finished, or an approved word has a confirmed or unresolved hold for an unapproved second Reading. Otherwise the gate is <c>green</c>.
    /// </summary>
    /// <param name="result">The report to judge.</param>
    /// <param name="expectedLosses">Words the author intends to lose.</param>
    /// <param name="words">The rows behind the flags, when the report can list them.</param>
    public static TrialGate GateOf(AvailableTrialResult result, IReadOnlyCollection<string> expectedLosses, GateWords words)
    {
        var gate = JudgeOf(result, expectedLosses, words);
        // The stored gate names only the first stopped words, so it does not grow with them.
        return gate.StoppedWords.Count <= ReportView.StoppedWordsShown ? gate : gate with
        {
            StoppedWords = [.. gate.StoppedWords.Take(ReportView.StoppedWordsShown)], StoppedWordsTotal = gate.StoppedWords.Count,
        };
    }

    private static TrialGate JudgeOf(AvailableTrialResult result, IReadOnlyCollection<string> expectedLosses, GateWords words)
    {
        ArgumentNullException.ThrowIfNull(result);
        var summary = result.Report.Summary;
        long Flagged(ReviewFlagId id) => summary.Flags.Where(flag => flag.Id == id).Sum(flag => flag.WordCount ?? 0);
        var flaggedCount = result.Report.Losses is not null ? 0 : Math.Max(Flagged(ReviewFlagId.NewWordFailures), Flagged(ReviewFlagId.ConfirmedReadingsLost));
        var lost = (result.Report.Losses?.Words ?? words.LostWords)?.Distinct(StringComparer.Ordinal).ToArray();
        var lostCount = lost is { } named && named.Length >= flaggedCount ? named.Length : flaggedCount;
        var stopped = (words.StoppedWords ?? []).Order(StringComparer.Ordinal).ToArray();
        // Stopped words that cannot be listed are assumed to matter: an unlisted stop must not look green.
        var stoppedUnknown = words.StoppedWords is null &&
            ((summary.Incomplete.Before.Stopped ?? 0) + (summary.Incomplete.After.Stopped ?? 0)) > 0;
        var expected = expectedLosses.Select(Key).ToHashSet(StringComparer.Ordinal);
        // A loss the report cannot name stays unexpected: only a listed word is excused.
        var listed = lost is { } all && all.Length >= flaggedCount ? all : null;
        var matched = listed?.Where(word => expected.Contains(Key(word))).Order(StringComparer.Ordinal).ToArray() ?? [];
        var unexpected = listed?.Where(word => !expected.Contains(Key(word))).Order(StringComparer.Ordinal).ToArray() ?? [];
        var unexpectedCount = lostCount == 0 ? 0 : listed is null ? lostCount : unexpected.Length;
        if (lostCount > 0 && listed is null)
            return new TrialGate(TrialGateState.Unmeasured,
                "Exact named losses are unavailable. Refresh the report from retained evidence or rerun the Trial.",
                lostCount, [], [], stopped);
        if (unexpectedCount > 0)
            return new TrialGate(TrialGateState.Loss,
                unexpectedCount + " measured word(s) lost their analysis or a confirmed reading and were not listed as expected losses.",
                lostCount, matched, unexpected, stopped);
        if (result.Report.Affected is { UniverseWords: 0 })
            return new TrialGate(TrialGateState.Unmeasured,
                "No text was measured: the project's Texts and corpus hold no words, so a lost word outside the declared sets " +
                "would not be seen. Add words to the registered Source (`motif source list --project <fwdata>`), " + NoLossWaiverRemedy,
                lostCount, matched, [], stopped);
        if (result.Report.Affected is { NoBaselineRow: > 0 } gap)
            return new TrialGate(TrialGateState.Unmeasured,
                gap.NoBaselineRow + " word(s) have no saved Baseline parse and were not measured. " + (gap.UnmeasuredReason ??
                    "Parse every corpus word on the current Baseline, then rerun the Trial. Run: " +
                    "`motif assess <fwdata> --words <corpus-words-file> --all-wordforms --no-background`"),
                lostCount, matched, [], stopped);
        if (UnusableReason(result) is { } unusable)
            return new TrialGate(TrialGateState.Unmeasured, unusable, lostCount, matched, unexpected, stopped);
        if (words.ChangedCanaryWords.Count > 0)
            return new TrialGate(TrialGateState.Unmeasured, CanaryReason(words.ChangedCanaryWords), lostCount, matched, [], stopped);
        if (stopped.Length > 0 || stoppedUnknown)
            return new TrialGate(TrialGateState.Unmeasured,
                (stopped.Length > 0 ? stopped.Length + " word(s)" : "Some words") +
                " that had an analysis in the Baseline were stopped before they finished, so their loss is not measured." +
                (result.Report.StoppedWords?.Any(word => word.Reasons.Count > 0 &&
                    word.Reasons.All(reason => reason is "work-limit" or "memory-limit")) == true
                    ? " Declare an intended stop on a parser budget with " +
                      "`motif proposal trial --refresh-report --expect-capped <file>`, which parses nothing again." : ""),
                lostCount, matched, [], stopped);
        if (result.Report.HeldWords is { Count: > 0 } held)
            return new TrialGate(TrialGateState.Unmeasured,
                HeldReason(held), lostCount, matched, [], stopped);
        if (result.Report.Limitations.FirstOrDefault(limitation => limitation.Code == HoldIdentityUnavailable) is { } unmeasuredHold)
            return new TrialGate(TrialGateState.Unmeasured, unmeasuredHold.Text, lostCount, matched, [], stopped);
        if (result.Report.Limitations.FirstOrDefault(limitation => limitation.Code == BaselineReplaced) is { } replaced)
            return new TrialGate(TrialGateState.Unmeasured, replaced.Text, lostCount, matched, [], stopped);
        return new TrialGate(TrialGateState.Green, null, lostCount, matched, [], []);
    }

    /// <summary>The most held words the gate reason names; the rest are counted and read from the report.</summary>
    public const int MaxNamedHeldWords = 20;

    /// <summary>The gate reason for held words: names up to <see cref="MaxNamedHeldWords"/> of them, then counts the rest.</summary>
    /// <param name="held">The held words of the report, each a word with a new competing reading.</param>
    public static string HeldReason(IReadOnlyList<string> held)
    {
        ArgumentNullException.ThrowIfNull(held);
        var named = held.Order(StringComparer.Ordinal).Take(MaxNamedHeldWords).ToArray();
        var more = held.Count - named.Length;
        return held.Count + " approved word(s) have a new competing reading held for review: " + string.Join(", ", named) +
               (more > 0 ? " and " + more + " more (read all in heldWords of `motif proposal trial --json`)" : "") +
               ". Declare a deliberate one with --expect-gold-doubled <file> (word<TAB>reason lines): on this finished Trial with " +
               "`motif proposal trial --refresh-report --expect-gold-doubled <file>`, which parses nothing again.";
    }

    private static string Key(string word) => Dispositions.WordTypeKey.Of(word);

    /// <summary>
    /// Why a finished Trial's report cannot gate a script as a pass, or <see langword="null"/> when it measured
    /// words and every required case finished: nothing was requested, or evidence is incomplete or interrupted.
    /// </summary>
    public static string? UnusableReason(TrialReviewResult result)
    {
        if (result is not AvailableTrialResult { Report.Summary: { } summary }) return null;
        if (summary.Wordforms.Requested == 0) return "The Trial measured no words.";
        var notMeasured = (summary.Incomplete.Before.NotMeasured ?? 0) + (summary.Incomplete.After.NotMeasured ?? 0);
        if (summary.Incomplete.RunInterruptions.Count > 0 || notMeasured > 0)
            return "The Trial finished with incomplete evidence: " + notMeasured +
                   " required case(s) were not measured" +
                   (summary.Incomplete.RunInterruptions.Count > 0 ? ", and the run was interrupted." : ".");
        return null;
    }

}
