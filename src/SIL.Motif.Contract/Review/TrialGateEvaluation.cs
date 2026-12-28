using System.Globalization;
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

    /// <summary>Named losses and words that finished in the Baseline whose candidate search stopped.</summary>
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

    private const string LimitedTrialPrefix = "Limited Trial (max-words ";

    private const string ChangedCanary = " canary word(s) changed their analyses: ";

    private const string UncomparableCanary = " canary word(s) could not be compared with their Baseline analyses: ";

    /// <summary>
    /// Whether a gate reason holds the Trial for what was or was not measured: no words at all, a limited max-words run, or a canary word.
    /// Expected rows and limits on readings say nothing about any of them, so a check cannot pass over such a gate.
    /// </summary>
    /// <param name="reason">The reason of a gate made by <see cref="GateOf"/>.</param>
    public static bool HoldsOnMeasurement(string? reason) => reason is not null &&
        (reason.Contains(NothingMeasured, StringComparison.Ordinal) || reason.Contains(LimitedTrialPrefix, StringComparison.Ordinal) ||
         reason.Contains(ChangedCanary, StringComparison.Ordinal) || reason.Contains(UncomparableCanary, StringComparison.Ordinal));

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

    /// <summary>Starts a gate reason, ahead of its list of every kind of hold.</summary>
    private const string HoldList = "Holds: ";

    /// <summary>
    /// The reason of a gate with one more kind of hold: <paramref name="kind"/> (a count and where its words are)
    /// joins the list and <paramref name="detail"/> ends the reason.
    /// </summary>
    public static string AlsoHolds(string? reason, string kind, string detail) =>
        reason is null ? HoldList + kind + ". " + detail
        : reason.StartsWith(HoldList, StringComparison.Ordinal) ? HoldList + kind + "; " + reason[HoldList.Length..] + " " + detail
        : reason + " Also holds: " + kind + ". " + detail;

    // Every kind of hold the report has, not only the one whose remedy the reason gives.
    private static IEnumerable<string> Holds(AvailableTrialResult result, GateWords words, TrialGate gate)
    {
        var report = result.Report;
        if (gate.UnexpectedLosses.Count > 0)
            yield return gate.UnexpectedLosses.Count + " unexpected lost word(s) (report.gate.unexpectedLosses)";
        else if (gate.LostWords > 0 && gate.ExpectedLosses.Count == 0)
            yield return gate.LostWords + " lost word(s) that cannot be named (report.summary.flags)";
        if (report.Affected is { UniverseWords: 0 })
            yield return "0 words in the Texts and corpus (report.affected.universeWords)";
        if (report.Affected is { NoBaselineRow: > 0 } gap)
            yield return gap.NoBaselineRow + " word(s) with no saved Baseline parse (report.affected.noBaselineRow)";
        if (report.Affected?.MaxWords is { Limited: true } limited)
            yield return limited.NotParsed + " word(s) not parsed due to max-words limit (report.affected.maxWords)";
        if (report.Summary is { } summary)
        {
            var notMeasured = (summary.Incomplete.Before.NotMeasured ?? 0) + (summary.Incomplete.After.NotMeasured ?? 0);
            if (summary.Wordforms.Requested == 0)
                yield return "0 measured words (report.summary.wordforms)";
            else if (notMeasured > 0)
                yield return notMeasured + " required case(s) not measured (report.summary.incomplete)";
            if (summary.Incomplete.RunInterruptions.Count > 0)
                yield return summary.Incomplete.RunInterruptions.Count + " run interruption(s) (report.summary.incomplete)";
        }
        if (words.ChangedCanaryWords.Count > 0)
            yield return words.ChangedCanaryWords.Count + " changed canary word(s) (named below)";
        if (gate.StoppedWords.Count > 0)
            yield return gate.StoppedWords.Count + " stopped word(s) (report.gate.stoppedWords)";
        else if (words.StoppedWords is null && report.Summary is { } counted &&
                 (counted.Incomplete.Before.Stopped ?? 0) + (counted.Incomplete.After.Stopped ?? 0) > 0)
            yield return (counted.Incomplete.Before.Stopped ?? 0) + (counted.Incomplete.After.Stopped ?? 0) +
                         " stopped case(s) (report.summary.incomplete)";
        if (words.UncomparableCanaryWords.Count > 0)
            yield return words.UncomparableCanaryWords.Count + " uncomparable canary word(s) (named below)";
        if (report.HeldWords is { Count: > 0 } held)
            yield return held.Count + " word(s) with a new second reading (report.heldWords)";
        if (report.DoubledWords is { Count: > 0 } doubled)
            yield return doubled.Count + " word(s) outside the approved words with a new double reading (report.doubledWords)";
        foreach (var limitation in report.Limitations.Where(item => item.Code is HoldIdentityUnavailable or BaselineReplaced))
            yield return limitation.EvidenceRefs.Count +
                         (limitation.Code == BaselineReplaced ? " word(s) whose Baseline reading was replaced"
                             : " word(s) with an unidentified second reading") +
                         " (report.limitations, " + limitation.Code + ")";
        if (words.PolicyReason is not null)
            yield return "1 declared word set or gate policy hold (named below)";
        if (words.UnjudgedOpenWords.Count > 0)
            yield return words.UnjudgedOpenWords.Count + " word(s) with no reading whose parse did not finish (named below)";
        if (report.OpenWords is { Count: > 0 } open)
            yield return open.Count + " approved or gold word(s) with no reading (report.openWords)";
        if (UndeclaredWorkRise(report) is not null)
            yield return "1 rise in parser work above the limit (report.summary.parserWork)";
    }

    /// <summary>The rise in parser work above the limit that no reason declares, or null.</summary>
    public static ParserWorkChange? UndeclaredWorkRise(ReportView report) =>
        report.Summary?.ParserWork is { OverLimit: true } work && report.ExpectedWorkReason is null ? work : null;

    // No report list holds these words, and a check reads measurement holds from here.
    private static IEnumerable<string> UnlistedDetails(AvailableTrialResult result, GateWords words)
    {
        if (words.PolicyReason is { } policy) yield return policy;
        if (words.UnjudgedOpenWords.Count > 0) yield return UnjudgedOpenReason(words.UnjudgedOpenWords);
        if (words.UncomparableCanaryWords.Count > 0)
            yield return CanaryReason(words.UncomparableCanaryWords, UncomparableCanary);
        if (words.ChangedCanaryWords.Count > 0) yield return CanaryReason(words.ChangedCanaryWords, ChangedCanary);
        if (NothingMeasuredReason(result) is { } nothing) yield return nothing;
    }

    /// <summary>
    /// The gate of a report. <c>loss</c> when a measured word lost its analysis or a confirmed reading and is not in
    /// <paramref name="expectedLosses"/>; otherwise <c>unmeasured</c> when evidence is incomplete, no words were
    /// measured, the Texts and corpus hold no words, a canary word changed or could not be compared, a word that finished in the Baseline
    /// stopped before it finished, an approved word has a confirmed or unresolved hold for an unapproved second Reading,
    /// the declared gate sets or policy hold it, or an approved or gold word has no reading and is not declared open.
    /// Otherwise the gate is <c>green</c>.
    /// </summary>
    /// <param name="result">The report to judge.</param>
    /// <param name="expectedLosses">Words the author intends to lose.</param>
    /// <param name="words">The rows behind the flags, when the report can list them.</param>
    public static TrialGate GateOf(AvailableTrialResult result, IReadOnlyCollection<string> expectedLosses, GateWords words)
    {
        var gate = JudgeOf(result, expectedLosses, words);
        if (gate is { State: not TrialGateState.Green, Reason: { } first })
        {
            var reason = first;
            foreach (var detail in UnlistedDetails(result, words))
                if (!reason.Contains(detail, StringComparison.Ordinal)) reason += " " + detail;
            var kinds = string.Join("; ", Holds(result, words, gate));
            gate = gate with { Reason = kinds.Length == 0 ? reason : HoldList + kinds + ". " + reason };
        }
        // The stored gate names only the first stopped words, so it does not grow with them.
        return gate.StoppedWords.Count <= ReportView.StoppedWordsShown ? gate : gate with
        {
            StoppedWords = [.. gate.StoppedWords.Take(ReportView.StoppedWordsShown)], StoppedWordsTotal = gate.StoppedWords.Count,
        };
    }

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
        if (result.Report.Affected?.MaxWords is { Limited: true } limited)
            return new TrialGate(TrialGateState.Unmeasured,
                LimitedTrialPrefix + limited.Limit + "; seed " + limited.Seed + "): " + limited.NotParsed + " of " + limited.Total +
                " word(s) were not parsed, so this Trial cannot authorize an Apply. " +
                "Run `motif trial --project <fwdata> <proposalId> --max-words all --wait` over its Affected Set; Apply reads that Trial.",
                lostCount, matched, [], stopped);
        if (UnusableReason(result) is { } unusable)
            return new TrialGate(TrialGateState.Unmeasured, unusable, lostCount, matched, unexpected, stopped);
        if (words.ChangedCanaryWords.Count > 0)
            return new TrialGate(TrialGateState.Unmeasured, CanaryReason(words.ChangedCanaryWords, ChangedCanary),
                lostCount, matched, [], stopped);
        if (stopped.Length > 0 || stoppedUnknown)
            return new TrialGate(TrialGateState.Unmeasured,
                (stopped.Length > 0 ? stopped.Length + " word(s)" : "Some words") +
                " that finished in the Baseline were stopped before they finished, so their outcome is not measured." +
                (result.Report.StoppedWords?.Any(word => word.Reasons.Count > 0 &&
                    word.Reasons.All(reason => reason is "work-limit" or "memory-limit")) == true
                    ? " Declare an intended stop on a parser budget with " +
                      "`motif proposal trial --refresh-report --expect-capped <file>`, which parses nothing again." : ""),
                lostCount, matched, [], stopped);
        if (words.UncomparableCanaryWords.Count > 0)
            return new TrialGate(TrialGateState.Unmeasured, CanaryReason(words.UncomparableCanaryWords, UncomparableCanary),
                lostCount, matched, [], stopped);
        if (result.Report.HeldWords is { Count: > 0 } held)
            return new TrialGate(TrialGateState.Unmeasured,
                HeldReason(held), lostCount, matched, [], stopped);
        if (result.Report.Limitations.FirstOrDefault(limitation => limitation.Code == HoldIdentityUnavailable) is { } unmeasuredHold)
            return new TrialGate(TrialGateState.Unmeasured, unmeasuredHold.Text, lostCount, matched, [], stopped);
        if (result.Report.Limitations.FirstOrDefault(limitation => limitation.Code == BaselineReplaced) is { } replaced)
            return new TrialGate(TrialGateState.Unmeasured, replaced.Text, lostCount, matched, [], stopped);
        // A policy hold says why the sets cannot pass, so it comes before the words that merely have no reading.
        if (words.PolicyReason is { } policy)
            return new TrialGate(TrialGateState.Unmeasured, policy, lostCount, matched, [], stopped);
        if (words.UnjudgedOpenWords.Count > 0)
            return new TrialGate(TrialGateState.Unmeasured, UnjudgedOpenReason(words.UnjudgedOpenWords),
                lostCount, matched, [], stopped);
        if (result.Report.OpenWords is { Count: > 0 } open)
            return new TrialGate(TrialGateState.Unmeasured, OpenReason(open), lostCount, matched, [], stopped);
        if (result.Report.DoubledWords is { Count: > 0 } doubled)
            return new TrialGate(TrialGateState.Unmeasured, DoubledReason(doubled), lostCount, matched, [], stopped);
        if (UndeclaredWorkRise(result.Report) is { } rise)
            return new TrialGate(TrialGateState.Unmeasured, WorkReason(rise), lostCount, matched, [], stopped);
        return new TrialGate(TrialGateState.Green, null, lostCount, matched, [], []);
    }

    /// <summary>The longest reason <c>--expect-work</c> takes, in characters.</summary>
    public const int MaxWorkReasonLength = 2000;

    /// <summary>Why <paramref name="reason"/> cannot declare a rise in parser work, naming the input, or null.</summary>
    public static string? WorkReasonProblem(string? reason, string input = "--expect-work") => reason switch
    {
        null => null,
        _ when string.IsNullOrWhiteSpace(reason) => $"{input} needs a reason.",
        _ when reason.Length > MaxWorkReasonLength => $"The {input} reason can be at most {MaxWorkReasonLength} characters.",
        _ => null,
    };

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

    /// <summary>The gate reason for doubled words outside the approved words: names the first ones and says what to do.</summary>
    /// <param name="doubled">The doubled words of the report.</param>
    public static string DoubledReason(IReadOnlyList<string> doubled) =>
        doubled.Count + " word(s) outside the approved words have a new double reading: " + Named(doubled) +
        " (read all in row.report.doubledWords of `motif proposal trial --project <fwdata> <proposalId> --out <file.jsonl> --select report`). " +
        "Narrow the change so they gain none, or declare the deliberate ones with --expect-gold-doubled <file> (word<TAB>reason lines): " +
        "on this finished Trial with `motif proposal trial --project <fwdata> <proposalId> --refresh-report --expect-gold-doubled <file>`, " +
        "which parses nothing again.";

    /// <summary>How far parser work rose past the limit: the ratio, the sums and the words with the largest increases.</summary>
    /// <param name="work">A sum whose <see cref="ParserWorkChange.OverLimit"/> is true.</param>
    public static string WorkRise(ParserWorkChange work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return string.Create(CultureInfo.InvariantCulture,
            $"Parser work rose to {work.Ratio:0.00##}x ({work.WorkBefore} -> {work.WorkAfter} over {work.WordsCompared} word(s)), above the limit of {work.LimitRatio}x. Largest increases: ") +
            string.Join(", ", work.LargestIncreases.Select(word =>
                string.Create(CultureInfo.InvariantCulture, $"{word.Word} {word.Before} -> {word.After}"))) + ".";
    }

    /// <summary>The gate reason for parser work above the limit: how far it rose and both ways to go on.</summary>
    /// <param name="work">A sum whose <see cref="ParserWorkChange.OverLimit"/> is true.</param>
    public static string WorkReason(ParserWorkChange work) =>
        WorkRise(work) + " Change the rule so the parser does less work, or declare the rise with --expect-work \"<reason>\": " +
        "on this finished Trial with `motif proposal trial --project <fwdata> <proposalId> --refresh-report --expect-work \"<reason>\"`, " +
        "which parses nothing again.";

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
