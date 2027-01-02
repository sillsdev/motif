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

    /// <summary>The limitation saying stored Baseline rows disagree with a fresh parse.</summary>
    public const string BaselineRowsDisagree = "baseline-rows-disagree";

    /// <summary>Named losses and words that had a Reading or finished in the Baseline whose candidate search stopped.</summary>
    public sealed record GateWords(IReadOnlyList<string>? LostWords, IReadOnlyList<string>? StoppedWords)
    {
        /// <summary>Canary words that had an analysis in the Baseline and changed it.</summary>
        public IReadOnlyList<string> ChangedCanaryWords { get; init; } = [];

        /// <summary>Canary words that had an analysis in the Baseline and could not be compared with it.</summary>
        public IReadOnlyList<string> UncomparableCanaryWords { get; init; } = [];

        /// <summary>Approved or gold words with no reading whose parse, before or after the change, did not finish.</summary>
        public IReadOnlyList<string> UnjudgedOpenWords { get; init; } = [];

        /// <summary>Gold words that lost a reading no declaration covers.</summary>
        public IReadOnlyList<string> LostReadingWords { get; init; } = [];

        /// <summary>Words whose every lost reading is declared by cause; their lost approved readings need no other declaration.</summary>
        public IReadOnlyList<string> DeclaredReadingWords { get; init; } = [];

        /// <summary>Why the project's declared gate sets or gate policy hold the Trial; named ahead of words with no reading.</summary>
        public string? PolicyReason { get; init; }

        /// <summary>Words that caused a declared gate-policy hold (such as newly accepted never-forms).</summary>
        public IReadOnlyList<string> PolicyWords { get; init; } = [];

        /// <summary>Every word stopped at the compound depth; null reads the report's own list, which is cut short.</summary>
        public IReadOnlySet<string>? DepthStoppedWords { get; init; }

        /// <summary>Whether any stop is one a declaration excuses; null reads the report's own list.</summary>
        public bool? HasBudgetStop { get; init; }
    }

    /// <summary>The most changed canary words the gate reason names.</summary>
    public const int MaxNamedCanaryWords = 5;

    /// <summary>How the reason of a canary hold ends: the whole-project Trial has no canary, so nothing else is needed.</summary>
    public const string CanaryRemedy =
        "Run `motif trial --project <fwdata> <proposalId> --scope all`, which parses every word and draws no canary; " +
        "Apply reads that Trial.";

    private const string NothingMeasured = "No text was measured:";

    private const string LimitedTrialPrefix = "Limited Trial (max-words ";

    private const string ChangedCanary = " canary word(s) changed their analyses: ";

    private const string UncomparableCanary = " canary word(s) could not be compared with their Baseline analyses: ";

    /// <summary>
    /// Whether a gate holds the Trial for what was or was not measured: no words at all, a canary word, or a limited
    /// max-words run that the reason explains. Expected rows and limits on readings say nothing about any of them, so a
    /// check cannot pass over such a gate.
    /// </summary>
    public static bool HoldsOnMeasurement(TrialGate? gate)
    {
        if (gate?.Holds is { } holds)
            return holds.Any(hold => hold.Kind is TrialHoldKind.NoCorpusWords or TrialHoldKind.ChangedCanaryWords
                       or TrialHoldKind.UncomparableCanaryWords) ||
                   holds.Where(hold => Precedence.Contains(hold.Kind)).MinBy(hold => Rank(hold.Kind))?.Kind ==
                   TrialHoldKind.MaxWords;
        // A report saved without typed holds has only its sentence to go by.
        return gate?.Reason is { } reason &&
            (reason.Contains(NothingMeasured, StringComparison.Ordinal) || reason.Contains(LimitedTrialPrefix, StringComparison.Ordinal) ||
             reason.Contains(ChangedCanary, StringComparison.Ordinal) || reason.Contains(UncomparableCanary, StringComparison.Ordinal));
    }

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

    private const string RefreshReport = "motif proposal trial --project <fwdata> <proposalId> --refresh-report";

    // One hold and the sentence that explains it, when the reason has one.
    private sealed record Found(TrialHold Hold, string? Sentence);

    // Which hold the reason explains when a report has several: the first of these that it has.
    private static readonly TrialHoldKind[] Precedence =
    [
        TrialHoldKind.UnnamedLostWords, TrialHoldKind.LostWords, TrialHoldKind.NoCorpusWords, TrialHoldKind.NoBaselineParse,
        TrialHoldKind.MaxWords, TrialHoldKind.NoMeasuredWords, TrialHoldKind.NotMeasuredCases, TrialHoldKind.RunInterrupted,
        TrialHoldKind.ChangedCanaryWords, TrialHoldKind.StoppedWords, TrialHoldKind.StoppedCases,
        TrialHoldKind.UncomparableCanaryWords, TrialHoldKind.LostGoldReadings, TrialHoldKind.HeldWords, TrialHoldKind.UnidentifiedReading,
        TrialHoldKind.GatePolicy, TrialHoldKind.UnjudgedOpenWords, TrialHoldKind.OpenWords,
        TrialHoldKind.DoubledWords, TrialHoldKind.SplitListedWords, TrialHoldKind.ParserWork,
    ];

    // These holds are in no report list, so the reason explains them whichever hold comes first.
    private static readonly TrialHoldKind[] AlwaysExplained =
    [
        TrialHoldKind.GatePolicy, TrialHoldKind.UnjudgedOpenWords, TrialHoldKind.UncomparableCanaryWords,
        TrialHoldKind.ChangedCanaryWords, TrialHoldKind.NoCorpusWords, TrialHoldKind.LostGoldReadings,
    ];

    // The entry a hold has in the reason's list.
    private static string Entry(TrialHold hold) => hold.Count + hold.Kind switch
    {
        TrialHoldKind.LostWords => " unexpected lost word(s) (report.gate.unexpectedLosses)",
        TrialHoldKind.UnnamedLostWords => " lost word(s) that cannot be named (report.summary.flags)",
        TrialHoldKind.NoCorpusWords => " words in the Texts and corpus (report.affected.universeWords)",
        TrialHoldKind.NoBaselineParse => " word(s) with no saved Baseline parse (report.affected.noBaselineRow)",
        TrialHoldKind.MaxWords => " word(s) not parsed due to max-words limit (report.affected.maxWords)",
        TrialHoldKind.NoMeasuredWords => " measured words (report.summary.wordforms)",
        TrialHoldKind.NotMeasuredCases => " required case(s) not measured (report.summary.incomplete)",
        TrialHoldKind.RunInterrupted => " run interruption(s) (report.summary.incomplete)",
        TrialHoldKind.ChangedCanaryWords => " changed canary word(s) (named below)",
        TrialHoldKind.StoppedWords => " stopped word(s) (report.gate.stoppedWords)",
        TrialHoldKind.StoppedCases => " stopped case(s) (report.summary.incomplete)",
        TrialHoldKind.UncomparableCanaryWords => " uncomparable canary word(s) (named below)",
        TrialHoldKind.LostGoldReadings => " gold word(s) that lost a reading (report.losses.lostGoldReadings)",
        TrialHoldKind.HeldWords => " word(s) with a new second reading (report.heldWords)",
        TrialHoldKind.DoubledWords => " word(s) outside the approved words with a new double reading (report.doubledWords)",
        TrialHoldKind.SplitListedWords => " word(s) with a new second reading that splits a listed word (report.splitListedWords)",
        TrialHoldKind.UnidentifiedReading =>
            " word(s) with an unidentified second reading (report.limitations, " + HoldIdentityUnavailable + ")",
        TrialHoldKind.GatePolicy => " declared word set or gate policy hold (named below)",
        TrialHoldKind.UnjudgedOpenWords => " word(s) with no reading whose parse did not finish (named below)",
        TrialHoldKind.OpenWords => " approved or gold word(s) with no reading (report.openWords)",
        TrialHoldKind.ParserWork => " rise in parser work above the limit (report.summary.parserWork)",
        TrialHoldKind.DroppedGrammar => " dropped grammar finding(s) (report.droppedGrammar)",
        TrialHoldKind.UncheckedGrammar => " grammar that was not checked (report.droppedGrammar)",
        _ => throw new ArgumentOutOfRangeException(nameof(hold), hold.Kind, null),
    };

    private static IReadOnlyList<string> Sample(IEnumerable<string> words) =>
        words.Order(StringComparer.Ordinal).Take(MaxNamedHeldWords).ToArray();

    /// <summary>The hold for approved words with a new competing reading.</summary>
    public static TrialHold HeldHold(IReadOnlyList<string> words) => new(TrialHoldKind.HeldWords, words.Count, Sample(words),
        "Declare the deliberate ones: `" + RefreshReport + " --expect-gold-doubled <file>`, or narrow the change.",
        "--expect-gold-doubled");

    /// <summary>The hold for words outside the approved words with a new double reading.</summary>
    public static TrialHold DoubledHold(IReadOnlyList<string> words) => HeldHold(words) with { Kind = TrialHoldKind.DoubledWords };

    /// <summary>The hold for words whose every new second reading splits a listed word.</summary>
    public static TrialHold SplitListedHold(IReadOnlyList<string> words) => new(TrialHoldKind.SplitListedWords, words.Count, Sample(words),
        "Check that the splits are intended, then declare them together: `" + RefreshReport +
        " --expect-split-listed \"<reason>\"`, or narrow the change.",
        "--expect-split-listed");

    /// <summary>The hold for approved words whose possible new second reading cannot be identified.</summary>
    public static TrialHold UnidentifiedHold(IReadOnlyList<string> words) => new(TrialHoldKind.UnidentifiedReading, words.Count,
        Sample(words), "Approve the added reading, then run a fresh Trial.", null);

    /// <summary>The most causes of lost readings the gate reason names; the report lists them all.</summary>
    public const int MaxNamedLostCauses = 10;

    /// <summary>
    /// The hold for gold words that keep a reading but lost another that no declaration covers. It carries the first
    /// <see cref="MaxNamedLostCauses"/> causes; the report's losses list them all.
    /// </summary>
    public static TrialHold LostReadingsHold(IReadOnlyList<TrialLostCause> causes, IReadOnlyList<string> words) =>
        new(TrialHoldKind.LostGoldReadings, words.Count, Sample(words),
            "Fix the change, or declare what the lost readings have in common: `" + RefreshReport + " --expect-lost-reading <file>`.",
            "--expect-lost-reading") { Causes = [.. causes.Take(MaxNamedLostCauses)] };

    /// <summary>The gate reason for lost readings of gold words: each cause with its words and the line that declares it.</summary>
    /// <param name="causes">The causes no declaration covers.</param>
    /// <param name="words">The words that lost a reading.</param>
    /// <param name="most">The most causes named; a caller with no report to list the rest names them all.</param>
    public static string LostReadingsReason(IReadOnlyList<TrialLostCause> causes, IReadOnlyList<string> words,
        int most = MaxNamedLostCauses)
    {
        var named = causes.Take(most).Select(group => string.Create(CultureInfo.InvariantCulture,
            $"{group.WordCount} word(s), ") + (group.ApprovedWordCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $"APPROVED reading lost on {group.ApprovedWordCount}")
                : "no approved reading lost") + " (" + string.Join(", ", group.Words.Take(3)) + "), declare with the line \"" +
            group.DeclarationLine(LostReadingCauses.ReasonPlaceholder) + "\"");
        var more = causes.Count - most;
        return words.Count + " gold word(s) lost a reading: " + string.Join("; ", named) +
            (more > 0 ? "; and " + more + " more cause(s)" : "") +
            ". Fix the change, or put those lines in a file and run `" + RefreshReport +
            " --expect-lost-reading <file>`, which parses nothing again.";
    }

    /// <summary>The hold for parser work above the limit.</summary>
    public static TrialHold WorkHold() => new(TrialHoldKind.ParserWork, 1, [],
        "Use an equally good form of the rule that costs less, or keep the rule and declare the rise: `" + RefreshReport + " --expect-work \"<reason>\"`.", "--expect-work");

    // Every hold the report has, in the order the reason lists them.
    private static IEnumerable<Found> Find(AvailableTrialResult result, GateWords words, TrialGate gate)
    {
        var report = result.Report;
        const string FreshTrial = "Change the Proposal and run a fresh Trial.";
        static TrialHold Hold(TrialHoldKind kind, long count, string remedy, IReadOnlyList<string>? named = null,
            string? waiver = null) => new(kind, count, named ?? [], remedy, waiver);
        if (gate.UnexpectedLosses.Count > 0)
            yield return new(Hold(TrialHoldKind.LostWords, gate.UnexpectedLosses.Count,
                    "Fix the change, or declare the intended losses: `" + RefreshReport + " --expect-loss <file>`.",
                    Sample(gate.UnexpectedLosses), "--expect-loss"),
                gate.UnexpectedLosses.Count + " measured word(s) lost their analysis or a confirmed reading and were not listed as expected losses.");
        else if (gate.LostWords > 0 && gate.ExpectedLosses.Count == 0 && words.DeclaredReadingWords.Count == 0)
            yield return new(Hold(TrialHoldKind.UnnamedLostWords, gate.LostWords, "Refresh the report or rerun the Trial."),
                "Exact named losses are unavailable. Refresh the report from retained evidence or rerun the Trial.");
        if (report.Affected is { UniverseWords: 0 })
            yield return new(Hold(TrialHoldKind.NoCorpusWords, 0, "Add words to the registered Source, then run a fresh Trial."),
                NothingMeasuredReason(result));
        if (report.Affected is { NoBaselineRow: > 0 } gap)
            yield return new(Hold(TrialHoldKind.NoBaselineParse, gap.NoBaselineRow,
                    "Parse every corpus word on the current Baseline, then rerun the Trial."),
                gap.NoBaselineRow + " word(s) have no saved Baseline parse and were not measured. " + (gap.UnmeasuredReason ??
                    "Parse every corpus word on the current Baseline, then rerun the Trial. Run: " +
                    "`motif assess <fwdata> --words <corpus-words-file> --all-wordforms --no-background`"));
        if (report.Affected?.MaxWords is { Limited: true } limited)
            yield return new(Hold(TrialHoldKind.MaxWords, limited.NotParsed,
                    "`motif trial --project <fwdata> <proposalId> --max-words all`"),
                LimitedTrialPrefix + limited.Limit + "; seed " + limited.Seed + "): " + limited.NotParsed + " of " + limited.Total +
                " word(s) were not parsed, so this Trial cannot authorize an Apply. " +
                "Run `motif trial --project <fwdata> <proposalId> --max-words all` over its Affected Set; Apply reads that Trial.");
        if (report.Summary is { } summary)
        {
            var notMeasured = (summary.Incomplete.Before.NotMeasured ?? 0) + (summary.Incomplete.After.NotMeasured ?? 0);
            if (summary.Wordforms.Requested == 0)
                yield return new(Hold(TrialHoldKind.NoMeasuredWords, 0, FreshTrial), UnusableReason(result));
            else if (notMeasured > 0)
                yield return new(Hold(TrialHoldKind.NotMeasuredCases, notMeasured, "Rerun the Trial."), UnusableReason(result));
            if (summary.Incomplete.RunInterruptions.Count > 0)
                yield return new(Hold(TrialHoldKind.RunInterrupted, summary.Incomplete.RunInterruptions.Count, "Rerun the Trial."),
                    UnusableReason(result));
        }
        if (words.ChangedCanaryWords.Count > 0)
            yield return new(Hold(TrialHoldKind.ChangedCanaryWords, words.ChangedCanaryWords.Count, CanaryRemedy,
                Sample(words.ChangedCanaryWords)), CanaryReason(words.ChangedCanaryWords, ChangedCanary));
        var budget = words.HasBudgetStop ?? report.StoppedWords?.Any(word => IsBudgetStop(word.Reasons)) == true;
        var atDepth = words.DepthStoppedWords ?? DepthStoppedWords(report);
        var stoppedList = words.StoppedWords ?? (report.StoppedWords ?? []).Select(word => word.Word).ToArray();
        var declare = "Declare an intended budget stop: `" + RefreshReport + " --expect-capped <file>`";
        var stoppedRemedy = stoppedList.Count > 0 && stoppedList.All(atDepth.Contains)
            ? (budget ? declare + ". " : "Change the Proposal. ") + Responses.ParseEnding.DepthWayOut
            : (budget
                ? declare + ", or rerun with a larger limit."
                : "Rerun the Trial with a larger limit, or change the Proposal.") +
              (atDepth.Count > 0 ? " " + Responses.ParseEnding.DepthWayOut : "");
        string StoppedSentence() =>
            (gate.StoppedWords.Count > 0 ? gate.StoppedWords.Count + " word(s)" : "Some words") +
            " that had a Reading or finished in the Baseline were stopped before they finished, so their outcome is not measured." +
            (budget ? " Declare an intended stop on a parser budget with " +
                      $"`motif proposal trial --project <fwdata> {report.Pins.ProposalId} --refresh-report --expect-capped <file>`, " +
                "which parses nothing again." : "");
        var stoppedCases = report.Summary is { } counted
            ? (counted.Incomplete.Before.Stopped ?? 0) + (counted.Incomplete.After.Stopped ?? 0) : 0;
        if (gate.StoppedWords.Count > 0)
            yield return new(Hold(TrialHoldKind.StoppedWords, gate.StoppedWords.Count, stoppedRemedy,
                Sample(gate.StoppedWords), budget ? "--expect-capped" : null), StoppedSentence());
        else if (words.StoppedWords is null && stoppedCases > 0)
            yield return new(Hold(TrialHoldKind.StoppedCases, stoppedCases, stoppedRemedy, null,
                budget ? "--expect-capped" : null), StoppedSentence());
        if (words.UncomparableCanaryWords.Count > 0)
            yield return new(Hold(TrialHoldKind.UncomparableCanaryWords, words.UncomparableCanaryWords.Count, CanaryRemedy,
                Sample(words.UncomparableCanaryWords)), CanaryReason(words.UncomparableCanaryWords, UncomparableCanary));
        if (report.Losses?.LostGoldReadings?.Where(group => group.Reason is null).ToArray() is { Length: > 0 } causes)
            yield return new(LostReadingsHold(causes, words.LostReadingWords), LostReadingsReason(causes, words.LostReadingWords));
        if (report.HeldWords is { Count: > 0 } held)
            yield return new(HeldHold(held), HeldReason(held));
        if (report.DoubledWords is { Count: > 0 } doubled)
            yield return new(DoubledHold(doubled), DoubledReason(doubled));
        if (report.SplitListedWords is { Count: > 0 } splitListed && string.IsNullOrWhiteSpace(report.ExpectedSplitListedReason))
            yield return new(SplitListedHold(splitListed), SplitListedReason(splitListed));
        foreach (var limitation in report.Limitations.Where(item => item.Code == HoldIdentityUnavailable))
            yield return new(UnidentifiedHold(limitation.EvidenceRefs), limitation.Text);
        if (words.PolicyReason is { } policy)
            yield return new(Hold(TrialHoldKind.GatePolicy, 1,
                "Change the Proposal, the declared word sets or the gate policy, then run a fresh Trial.",
                Sample(words.PolicyWords)), policy);
        if (words.UnjudgedOpenWords.Count > 0)
            yield return new(Hold(TrialHoldKind.UnjudgedOpenWords, words.UnjudgedOpenWords.Count,
                    words.UnjudgedOpenWords.All(atDepth.Contains)
                        ? Responses.ParseEnding.DepthWayOut + " Then run a fresh Trial."
                        : "Declare an intended budget stop with --expect-capped, or parse them with a larger limit, then run a fresh Trial." +
                          (words.UnjudgedOpenWords.Any(atDepth.Contains) ? " " + Responses.ParseEnding.DepthWayOut : ""),
                    Sample(words.UnjudgedOpenWords), "--expect-capped"),
                UnjudgedOpenReason(words.UnjudgedOpenWords, atDepth));
        if (report.OpenWords is { Count: > 0 } open)
            yield return new(Hold(TrialHoldKind.OpenWords, open.Count,
                    "Give each a reading, or declare it: `" + RefreshReport + " --expect-open <file>`.", Sample(open),
                    "--expect-open"),
                OpenReason(open));
        if (UndeclaredWorkRise(report) is { } rise)
            yield return new(WorkHold(), WorkReason(rise));
    }

    /// <summary>The rise in parser work above the limit that no reason declares, or null.</summary>
    public static ParserWorkChange? UndeclaredWorkRise(ReportView report) =>
        report.Summary?.ParserWork is { OverLimit: true } work && report.ExpectedWorkReason is null ? work : null;

    private static int Rank(TrialHoldKind kind) => Array.IndexOf(Precedence, kind);

    private static string ReasonOf(IReadOnlyList<Found> found, Found first)
    {
        var reason = first.Sentence!;
        foreach (var kind in AlwaysExplained)
            if (found.FirstOrDefault(item => item.Hold.Kind == kind)?.Sentence is { } sentence &&
                !reason.Contains(sentence, StringComparison.Ordinal))
                reason += " " + sentence;
        return HoldList + string.Join("; ", found.Select(item => Entry(item.Hold))) + ". " + reason;
    }

    private static bool EndsWithRemedy(string reason) =>
        reason.EndsWith(NoLossWaiverRemedy, StringComparison.Ordinal) || reason.EndsWith(CanaryRemedy, StringComparison.Ordinal);

    /// <summary>
    /// Whether a Trial gate was completely measured and holds only for review or declaration, so a script can tell a
    /// normal held answer (exit <see cref="FailureEnvelope.TrialHeldExitCode"/>) from an unmeasured run or refusal
    /// (exit 2). Reports saved without typed holds return false.
    /// </summary>
    public static bool IsHeldForReview(TrialGate gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return gate.State == TrialGateState.Unmeasured && gate.Holds is { Count: > 0 } holds &&
               holds.All(hold => IsReviewHold(hold.Kind));
    }

    private static bool IsReviewHold(TrialHoldKind kind) => kind is
        TrialHoldKind.LostGoldReadings or
        TrialHoldKind.HeldWords or
        TrialHoldKind.DoubledWords or
        TrialHoldKind.SplitListedWords or
        TrialHoldKind.OpenWords or
        TrialHoldKind.ParserWork;

    /// <summary>Whether the reason already ends by saying what clears the gate, so nothing need follow it.</summary>
    public static bool ReasonGivesItsRemedy(TrialGate gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        // A report saved without typed holds has only its sentence to go by.
        return gate.ReasonEndsWithRemedy ?? (gate.Reason is { } reason && EndsWithRemedy(reason));
    }

    /// <summary>
    /// The gate of a report that has one more hold, named ahead of the others in the reason, which
    /// <paramref name="detail"/> ends.
    /// </summary>
    public static TrialGate AlsoHolds(TrialGate gate, TrialHold hold, string detail)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(hold);
        // A green gate has no holds; any other gate saved without them stays without.
        var green = gate.State == TrialGateState.Green;
        var reason = green ? null : gate.Reason;
        var entry = Entry(hold);
        return gate with
        {
            Reason = reason is null ? HoldList + entry + ". " + detail
                : reason.StartsWith(HoldList, StringComparison.Ordinal)
                    ? HoldList + entry + "; " + reason[HoldList.Length..] + " " + detail
                    : reason + " Also holds: " + entry + ". " + detail,
            Holds = green ? [hold] : gate.Holds is { } holds ? [hold, .. holds] : null,
            ReasonEndsWithRemedy = green || gate.ReasonEndsWithRemedy is not null ? EndsWithRemedy(detail) : null,
        };
    }

    /// <summary>
    /// The gate of a report, built from its typed holds. It is <c>loss</c> when a measured word lost its analysis or a
    /// confirmed reading and is not in <paramref name="expectedLosses"/>, <c>unmeasured</c> when it has any other hold,
    /// and <c>green</c> when it has none.
    /// </summary>
    /// <param name="result">The report to judge.</param>
    /// <param name="expectedLosses">Words the author intends to lose.</param>
    /// <param name="words">The rows behind the flags, when the report can list them.</param>
    public static TrialGate GateOf(AvailableTrialResult result, IReadOnlyCollection<string> expectedLosses, GateWords words)
    {
        var counted = Count(result, expectedLosses, words);
        var found = Find(result, words, counted).ToArray();
        TrialGate gate;
        if (found.Length == 0)
            gate = counted with { State = TrialGateState.Green, StoppedWords = [], Holds = [], ReasonEndsWithRemedy = false };
        else
        {
            var first = found.MinBy(item => Rank(item.Hold.Kind))!;
            var reason = ReasonOf(found, first);
            gate = counted with
            {
                State = first.Hold.Kind == TrialHoldKind.LostWords ? TrialGateState.Loss : TrialGateState.Unmeasured,
                Reason = reason,
                Holds = found.Select(item => item.Hold).ToArray(),
                ReasonEndsWithRemedy = EndsWithRemedy(reason),
            };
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

    private static TrialGate Count(AvailableTrialResult result, IReadOnlyCollection<string> expectedLosses, GateWords words)
    {
        ArgumentNullException.ThrowIfNull(result);
        var summary = result.Report.Summary;
        long Flagged(ReviewFlagId id) => summary.Flags.Where(flag => flag.Id == id).Sum(flag => flag.WordCount ?? 0);
        var flaggedCount = result.Report.Losses is not null ? 0 : Math.Max(Flagged(ReviewFlagId.NewWordFailures), Flagged(ReviewFlagId.ConfirmedReadingsLost));
        var lost = (result.Report.Losses?.Words ?? words.LostWords)?.Distinct(StringComparer.Ordinal).ToArray();
        var lostCount = lost is { } named && named.Length >= flaggedCount ? named.Length : flaggedCount;
        var stopped = (words.StoppedWords ?? []).Order(StringComparer.Ordinal).ToArray();
        var expected = expectedLosses.Select(Key).ToHashSet(StringComparer.Ordinal);
        // A loss the report cannot name stays unexpected: only a listed word is excused.
        var listed = lost is { } all && all.Length >= flaggedCount ? all : null;
        var matched = listed?.Where(word => expected.Contains(Key(word))).Order(StringComparer.Ordinal).ToArray() ?? [];
        var declared = words.DeclaredReadingWords.Select(Key).ToHashSet(StringComparer.Ordinal);
        var unexpected = listed?.Where(word => !expected.Contains(Key(word)) && !declared.Contains(Key(word)))
            .Order(StringComparer.Ordinal).ToArray() ?? [];
        // The state and reason come from the holds.
        return new TrialGate(TrialGateState.Green, null, lostCount, matched, unexpected, stopped);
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
               "`motif proposal trial --project <fwdata> <proposalId> --refresh-report --expect-gold-doubled <file>`, " +
        "which parses nothing again.";
    }

    /// <summary>The gate reason for doubled words outside the approved words: names the first ones and says what to do.</summary>
    /// <param name="doubled">The doubled words of the report.</param>
    public static string DoubledReason(IReadOnlyList<string> doubled) =>
        doubled.Count + " word(s) outside the approved words have a new double reading: " + Named(doubled) +
        " (read all in row.report.doubledWords of `motif proposal trial --project <fwdata> <proposalId> --out <file.jsonl> --select report`). " +
        "Narrow the change so they gain none, or declare the deliberate ones with --expect-gold-doubled <file> (word<TAB>reason lines): " +
        "on this finished Trial with `motif proposal trial --project <fwdata> <proposalId> --refresh-report --expect-gold-doubled <file>`, " +
        "which parses nothing again.";

    /// <summary>The gate reason for words whose every new second reading splits a listed word.</summary>
    /// <param name="words">The words in the splits-a-listed-word group.</param>
    public static string SplitListedReason(IReadOnlyList<string> words) =>
        words.Count + " word(s) have a new second reading that splits a listed word: " + Named(words) +
        " (read all in row.report.splitListedWords of `motif proposal trial --project <fwdata> <proposalId> --out <file.jsonl> --select report`). " +
        "Check that those splits are intended (the mark does not mean a split is right); declare the group together with " +
        "--expect-split-listed \"<reason>\": on this finished Trial with `" + RefreshReport +
        " --expect-split-listed \"<reason>\"`, which parses nothing again.";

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
        WorkRise(work) + " If another form of the rule describes the language just as well with less work, use it; if not, keep the rule and declare the rise with --expect-work \"<reason>\": " +
        "on this finished Trial with `motif proposal trial --project <fwdata> <proposalId> --refresh-report --expect-work \"<reason>\"`, " +
        "which parses nothing again.";

    private static string Named(IReadOnlyList<string> words)
    {
        var named = words.Order(StringComparer.Ordinal).Take(MaxNamedHeldWords).ToArray();
        var more = words.Count - named.Length;
        return string.Join(", ", named) + (more > 0 ? " and " + more + " more" : "");
    }

    private const string UnjudgedOpen = " parse of each did not finish, so they are not judged and cannot be declared open: ";

    private static string UnjudgedOpenReason(IReadOnlyList<string> words, IReadOnlySet<string> atDepth) =>
        words.Count + " approved or gold word(s) have no reading and a Baseline or changed" + UnjudgedOpen +
        Named(words) + ". " + (words.All(atDepth.Contains)
            ? Responses.ParseEnding.DepthWayOut + " "
            : (words.Any(atDepth.Contains) ? Responses.ParseEnding.DepthWayOut + " For the others: " : "") +
              "Declare an intended budget stop with --expect-capped, or parse them with a larger limit, ") +
        NoLossWaiverRemedy;

    /// <summary>Whether a stopped side's reasons are all ones that <c>--expect-capped</c> excuses.</summary>
    public static bool IsBudgetStop(IReadOnlyList<string> reasons) => reasons.Count > 0 &&
        reasons.All(reason => reason is "work-limit" or "memory-limit" or Responses.ParseEnding.Depth);

    private static IReadOnlySet<string> DepthStoppedWords(ReportView report) =>
        (report.StoppedWords ?? []).Where(word => word.Reasons.Contains(Responses.ParseEnding.Depth))
            .Select(word => word.Word).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether a gate holds words with no reading whose parse did not finish.</summary>
    public static bool HoldsOnUnjudgedOpenWords(TrialGate? gate) =>
        gate?.Holds is { } holds
            ? holds.Any(hold => hold.Kind == TrialHoldKind.UnjudgedOpenWords)
            // A report saved without typed holds has only its sentence to go by.
            : gate?.Reason?.Contains(UnjudgedOpen, StringComparison.Ordinal) == true;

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
