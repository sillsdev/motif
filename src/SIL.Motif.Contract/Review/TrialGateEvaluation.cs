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

        /// <summary>Canary words that had an analysis in the Baseline and could not be compared with it.</summary>
        public IReadOnlyList<string> UncomparableCanaryWords { get; init; } = [];

        /// <summary>Approved or gold words with no reading whose parse, before or after the change, did not finish.</summary>
        public IReadOnlyList<string> UnjudgedOpenWords { get; init; } = [];

        /// <summary>Why the project's declared gate sets or gate policy hold the Trial; named ahead of words with no reading.</summary>
        public string? PolicyReason { get; init; }
    }

    /// <summary>The most changed canary words the gate reason names.</summary>
    public const int MaxNamedCanaryWords = 5;

    /// <summary>How the reason of a canary hold ends: the whole-project Trial has no canary, so nothing else is needed.</summary>
    public const string CanaryRemedy =
        "Run `motif trial --project <fwdata> <proposalId> --scope all --wait`, which parses every word and draws no canary; " +
        "Apply reads that Trial.";

    private const string NothingMeasured = "No text was measured:";

    private const string ChangedCanary = " canary word(s) changed their analyses: ";

    private const string UncomparableCanary = " canary word(s) could not be compared with their Baseline analyses: ";

    /// <summary>
    /// Whether a gate reason holds the Trial for what was or was not measured: no words at all, or a canary word.
    /// Expected rows and limits on readings say nothing about either, so a check cannot pass over such a gate.
    /// </summary>
    /// <param name="reason">The reason of a gate made by <see cref="GateOf"/>.</param>
    public static bool HoldsOnMeasurement(string? reason) => reason is not null &&
        (reason.Contains(NothingMeasured, StringComparison.Ordinal) || reason.Contains(ChangedCanary, StringComparison.Ordinal) ||
         reason.Contains(UncomparableCanary, StringComparison.Ordinal));

    private static string CanaryReason(IReadOnlyList<string> words, string what)
    {
        var named = words.Order(StringComparer.Ordinal).Take(MaxNamedCanaryWords).ToArray();
        var more = words.Count - named.Length;
        return words.Count + what + string.Join(", ", named) +
               (more > 0 ? " and " + more + " more (the canary-changed Alerts of `motif proposal trial --json`)" : "") +
               ". The Affected Set said this change could not touch them, so other words outside it may have changed unmeasured. " +
               CanaryRemedy;
    }

    private static string? NothingMeasuredReason(AvailableTrialResult result) =>
        result.Report.Affected is { UniverseWords: 0 }
            ? NothingMeasured + " the project's Texts and corpus hold no words, so a lost word outside the declared sets " +
              "would not be seen. Add words to the registered Source (`motif source list --project <fwdata>`), " + NoLossWaiverRemedy
            : null;

    /// <summary>
    /// The gate of a report. <c>loss</c> when a measured word lost its analysis or a confirmed reading and is not in
    /// <paramref name="expectedLosses"/>; otherwise <c>unmeasured</c> when evidence is incomplete, no words were
    /// measured, the Texts and corpus hold no words, a canary word changed or could not be compared, a word that had a Baseline
    /// analysis stopped before it finished, an approved word has a confirmed or unresolved hold for an unapproved second Reading,
    /// the declared gate sets or policy hold it, or an approved or gold word has no reading and is not declared open.
    /// Otherwise the gate is <c>green</c>.
    /// </summary>
    /// <param name="result">The report to judge.</param>
    /// <param name="expectedLosses">Words the author intends to lose.</param>
    /// <param name="words">The rows behind the flags, when the report can list them.</param>
    public static TrialGate GateOf(AvailableTrialResult result, IReadOnlyCollection<string> expectedLosses, GateWords words)
    {
        var gate = JudgeOf(result, expectedLosses, words);
        // A loss or a stop is named first; a measurement hold behind it is still named, so no later reading misses it.
        if (gate.State != TrialGateState.Green && !HoldsOnMeasurement(gate.Reason) &&
            (NothingMeasuredReason(result) ?? (words.ChangedCanaryWords.Count > 0
                ? CanaryReason(words.ChangedCanaryWords, ChangedCanary)
                : words.UncomparableCanaryWords.Count > 0
                    ? CanaryReason(words.UncomparableCanaryWords, UncomparableCanary)
                    : words.UnjudgedOpenWords.Count > 0 && !HoldsOnUnjudgedOpenWords(gate.Reason)
                        ? UnjudgedOpenReason(words.UnjudgedOpenWords) : null)) is { } alsoHeld)
            gate = gate with { Reason = gate.Reason + " " + alsoHeld };
        // The stored gate names only the first stopped words, so it does not grow with them.
        return gate.StoppedWords.Count <= ReportView.StoppedWordsShown ? gate : gate with
        {
            StoppedWords = [.. gate.StoppedWords.Take(ReportView.StoppedWordsShown)], StoppedWordsTotal = gate.StoppedWords.Count,
        };
    }

    /// <summary>
    /// Why the words' own readings hold a result that lost nothing, or null when none does. A Trial's gate and
    /// <c>check</c> both ask this, in this order.
    /// </summary>
    /// <param name="held">Approved words with a new competing reading that is not declared.</param>
    /// <param name="identityUnavailable">The reason for words whose possible new reading cannot be identified.</param>
    /// <param name="baselineReplaced">The reason for approved words that keep no Baseline reading and gain more.</param>
    /// <param name="unjudgedOpen">Words with no reading whose parse did not finish.</param>
    /// <param name="open">Words with no reading before or after that are not declared open.</param>
    public static string? WordHoldReason(IReadOnlyList<string>? held, string? identityUnavailable, string? baselineReplaced,
        IReadOnlyList<string> unjudgedOpen, IReadOnlyList<string>? open) =>
        held is { Count: > 0 } ? HeldReason(held)
        : identityUnavailable ?? baselineReplaced
          ?? (unjudgedOpen.Count > 0 ? UnjudgedOpenReason(unjudgedOpen)
              : open is { Count: > 0 } ? OpenReason(open) : null);

    /// <summary>The reason for words whose possible new second reading cannot be identified.</summary>
    public static string IdentityUnavailableReason(IReadOnlyList<string> words) =>
        "Reading identity is unavailable for a possible new second reading on " + words.Count + " approved word(s): " +
        string.Join(", ", words) + ". Approve the added reading, then run a fresh Trial.";

    /// <summary>The reason for approved words that keep no Baseline reading and gain more.</summary>
    public static string BaselineReplacedReason(IReadOnlyList<string> words) =>
        "Approved word(s) keep no Baseline reading and gain more: " + words.Count + " (" + string.Join(", ", words) +
        "). Keep a Baseline reading, drop the word from its gold set, or approve the replacing reading and run a fresh Trial.";

    private static TrialGate JudgeOf(AvailableTrialResult result, IReadOnlyCollection<string> expectedLosses, GateWords words)
    {
        string? Text(string code) => result.Report.Limitations.FirstOrDefault(limitation => limitation.Code == code)?.Text;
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
        if (NothingMeasuredReason(result) is { } nothing)
            return new TrialGate(TrialGateState.Unmeasured, nothing, lostCount, matched, [], stopped);
        if (result.Report.Affected is { NoBaselineRow: > 0 } gap)
            return new TrialGate(TrialGateState.Unmeasured,
                gap.NoBaselineRow + " word(s) have no saved Baseline parse and were not measured. " + (gap.UnmeasuredReason ??
                    "Parse every corpus word on the current Baseline, then rerun the Trial. Run: " +
                    "`motif assess <fwdata> --words <corpus-words-file> --all-wordforms --no-background`"),
                lostCount, matched, [], stopped);
        if (UnusableReason(result) is { } unusable)
            return new TrialGate(TrialGateState.Unmeasured, unusable, lostCount, matched, unexpected, stopped);
        if (words.ChangedCanaryWords.Count > 0)
            return new TrialGate(TrialGateState.Unmeasured, CanaryReason(words.ChangedCanaryWords, ChangedCanary),
                lostCount, matched, [], stopped);
        if (stopped.Length > 0 || stoppedUnknown)
            return new TrialGate(TrialGateState.Unmeasured,
                (stopped.Length > 0 ? stopped.Length + " word(s)" : "Some words") +
                " that had an analysis in the Baseline were stopped before they finished, so their loss is not measured." +
                (result.Report.StoppedWords?.Any(word => word.Reasons.Count > 0 &&
                    word.Reasons.All(reason => reason is "work-limit" or "memory-limit")) == true
                    ? " Declare an intended stop on a parser budget with " +
                      "`motif proposal trial --refresh-report --expect-capped <file>`, which parses nothing again." : ""),
                lostCount, matched, [], stopped);
        if (words.UncomparableCanaryWords.Count > 0)
            return new TrialGate(TrialGateState.Unmeasured, CanaryReason(words.UncomparableCanaryWords, UncomparableCanary),
                lostCount, matched, [], stopped);
        if (WordHoldReason(result.Report.HeldWords, Text(HoldIdentityUnavailable), Text(BaselineReplaced), [], null) is { } hold)
            return new TrialGate(TrialGateState.Unmeasured, hold, lostCount, matched, [], stopped);
        // A policy hold says why the sets cannot pass, so it comes before the words that merely have no reading.
        if (words.PolicyReason is { } policy)
            return new TrialGate(TrialGateState.Unmeasured, policy, lostCount, matched, [], stopped);
        if (WordHoldReason(null, null, null, words.UnjudgedOpenWords, result.Report.OpenWords) is { } unread)
            return new TrialGate(TrialGateState.Unmeasured, unread, lostCount, matched, [], stopped);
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

    private static string Named(IReadOnlyList<string> words)
    {
        var named = words.Order(StringComparer.Ordinal).Take(MaxNamedHeldWords).ToArray();
        var more = words.Count - named.Length;
        return string.Join(", ", named) + (more > 0 ? " and " + more + " more" : "");
    }

    private const string UnjudgedOpen = " parse of each did not finish, so they are not judged and cannot be declared open: ";

    private static string UnjudgedOpenReason(IReadOnlyList<string> words) =>
        words.Count + " approved or gold word(s) have no reading and a Baseline or changed" + UnjudgedOpen +
        Named(words) + ". Declare an intended budget stop with --expect-capped, or parse them with a larger limit, " +
        NoLossWaiverRemedy;

    /// <summary>Whether a gate reason names words with no reading whose parse did not finish.</summary>
    /// <param name="reason">The reason of a gate made by <see cref="GateOf"/>.</param>
    public static bool HoldsOnUnjudgedOpenWords(string? reason) =>
        reason is not null && reason.Contains(UnjudgedOpen, StringComparison.Ordinal);

    /// <summary>The gate reason for words with no reading: names them and the two commands that clear the hold.</summary>
    /// <param name="open">The open words of the report.</param>
    public static string OpenReason(IReadOnlyList<string> open) =>
        open.Count + " approved or gold word(s) have no reading after this change: " + Named(open) +
        ". Give each a reading, or declare those meant to stay without one with --expect-open <file> (word<TAB>reason lines). " +
        "`motif proposal trial --project <fwdata> <proposalId> --out <file> --select open` writes them all in that form; then " +
        "`motif proposal trial --project <fwdata> <proposalId> --refresh-report --expect-open <file>` parses nothing again.";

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
