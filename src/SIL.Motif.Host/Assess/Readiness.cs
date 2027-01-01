using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// Whether a Proposal has been measured well enough to apply (CONTEXT.md's Readiness): an Assessment
/// covers its current content, that Assessment measured the project state the apply would land on, and
/// applying it would show no regression. Computed from evidence, never granted by a caller — every caller
/// asks the same question, whether that is <c>apply</c> deciding to refuse or a future reader just showing
/// the answer.
/// </summary>
public static class Readiness
{
    /// <summary>Readiness reasons and the separate regression refusal signal.</summary>
    public sealed record Decision(
        IReadOnlyList<string> Reasons,
        bool IsRegression,
        bool CorrectnessAssessmentRequired = true,
        string? CorrectnessAssessmentExemptionReason = null,
        bool HasDroppedGrammar = false,
        string? DroppedGrammarReason = null,
        DroppedGrammar? Dropped = null)
    {
        /// <summary>The approved analyses whose bundles lack a Morph or MSA, one per analysis, when that is why evidence is incomplete.</summary>
        public IReadOnlyList<OrphanApproval> Orphans { get; init; } = [];

        /// <summary>The words stopped at a limit that are among the reasons.</summary>
        public IReadOnlyList<RefusedStop> RefusedStops { get; init; } = [];
    }

    /// <summary>A stopped word among the reasons, and whether declaring it expected-capped would excuse it.</summary>
    public sealed record RefusedStop(string Word, bool ExpectCappedExcuses, bool AtCompoundDepth = false);

    /// <summary>One approved analysis no parse can match, and what its bundles lack.</summary>
    /// <param name="Word">The word the analysis belongs to.</param>
    /// <param name="AnalysisId">The analysis' canonical id, or null when the Assessment did not freeze it.</param>
    /// <param name="Problem">Which bundle lacks what.</param>
    public sealed record OrphanApproval(string Word, string? AnalysisId, string Problem);

    /// <summary>The retiring route a refusal names for <see cref="OrphanApproval"/> rows.</summary>
    public const string RetireNext =
        "retire each listed analysis with compose-edit-analysis-decision " +
        "{\"decision\":\"unknown\",\"analysis\":\"<analysis id>\"} (person-only today: an agent is refused with " +
        "compose.approve-person-only), then apply with --force last, the person-only override";

    /// <summary>
    /// The reasons a Proposal is not ready to apply, in the same wording a refusal message quotes verbatim.
    /// Empty means ready. <paramref name="candidate"/> is the Assessment covering the content that would be
    /// applied, or <c>null</c> if none exists. <paramref name="current"/> is the project's current
    /// Assessment, already narrowed to <c>null</c> by the caller unless it is of
    /// <see cref="RegressionChecker.RequiredKind"/> — only that kind is comparable for a regression.
    /// <paramref name="currentBaselineToken"/> is the current Assessment's Baseline token regardless of its
    /// kind (or <c>null</c> if there is no current Assessment at all), since staleness is judged on any
    /// current Assessment, not only a <c>Correctness</c> one.
    /// </summary>
    public static IReadOnlyList<string> Assess(
        CorrectnessAssessment? candidate,
        CorrectnessAssessment? current,
        string? currentBaselineToken,
        string candidateBaselineToken,
        bool gateOnRegression,
        IReadOnlyCollection<string>? changedWords = null,
        Func<string, string?>? lowercaseOf = null) =>
        Evaluate(candidate, current, currentBaselineToken, candidateBaselineToken, gateOnRegression,
            changedWords, lowercaseOf: lowercaseOf).Reasons;

    /// <summary>Evaluates Readiness while retaining whether a regression caused the refusal.</summary>
    public static Decision Evaluate(
        CorrectnessAssessment? candidate,
        CorrectnessAssessment? current,
        string? currentBaselineToken,
        string candidateBaselineToken,
        bool gateOnRegression,
        IReadOnlyCollection<string>? changedWords = null,
        string? correctnessAssessmentExemptionReason = null,
        DroppedGrammar? droppedGrammar = null,
        Func<string, string?>? lowercaseOf = null,
        DeclaredRetargets? retargets = null,
        IReadOnlySet<string>? expectedCappedWords = null,
        bool gateJudgesWords = false,
        IReadOnlySet<string>? gateHeldWords = null,
        (string Assessor, IReadOnlyList<string> Words)? currentJoinCheckOnly = null)
    {
        if (!string.IsNullOrWhiteSpace(correctnessAssessmentExemptionReason))
            return new Decision([], false, false, correctnessAssessmentExemptionReason);

        if (candidate is null)
            return new Decision(["no Assessment covers its current content, so nothing has measured what it would do"], false);

        var reasons = new List<string>();
        if (changedWords is { Count: > 0 })
        {
            var selected = candidate.Selection.Words.Select(word =>
                word.Normalize(System.Text.NormalizationForm.FormD)).ToHashSet(StringComparer.Ordinal);
            var measured = candidate.Words.Select(word =>
                word.Word.Normalize(System.Text.NormalizationForm.FormD)).ToHashSet(StringComparer.Ordinal);
            var missing = changedWords.Select(word => word.Normalize(System.Text.NormalizationForm.FormD))
                .Where(word => !selected.Contains(word) || !measured.Contains(word))
                .Distinct(StringComparer.Ordinal).OrderBy(word => word, StringComparer.Ordinal).ToArray();
            if (missing.Length > 0) reasons.Add(DescribeUnmeasuredChangedWords(missing));
        }
        var lacking = candidate.Words.Where(Lacks).ToArray();
        // A capitalised word the parser cannot read as written is covered by its complete lowercase row (ADR 0019).
        if (lowercaseOf is not null && lacking.Any(word => word.Morphology is { InvalidShape: true }))
        {
            var completeWords = candidate.Words.Where(word => !Lacks(word))
                .Select(word => word.Word).ToHashSet(StringComparer.Ordinal);
            lacking = lacking.Where(word => !(word.Morphology is { InvalidShape: true } &&
                lowercaseOf(word.Word) is { } lower && completeWords.Contains(lower))).ToArray();
        }
        // A derived twin of invalid shape is left out; a twin the person typed is in the Selection and counts.
        if (lowercaseOf is not null && lacking.Any(word => word.Morphology is { InvalidShape: true }))
        {
            var typed = TypedWords(candidate.Selection.Words);
            var derived = typed.Select(word => lowercaseOf(word)).OfType<string>()
                .Where(lower => !typed.Contains(lower)).ToHashSet(StringComparer.Ordinal);
            lacking = lacking.Where(word => !(word.Morphology is { InvalidShape: true } &&
                derived.Contains(Nfd(word.Word)))).ToArray();
        }
        // A word invalid in the same way before and after cannot have been affected by the Proposal.
        if (current is not null && lacking.Any(word => word.Morphology is { InvalidShape: true }))
        {
            var before = current.Words.Where(word => word.Morphology is { InvalidShape: true })
                .GroupBy(word => Nfd(word.Word), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Morphology!, StringComparer.Ordinal);
            lacking = lacking.Where(word => !(word.Morphology is { InvalidShape: true } &&
                before.TryGetValue(Nfd(word.Word), out var earlier) && SameInvalidReason(earlier, word.Morphology))).ToArray();
        }
        var excusedCapped = expectedCappedWords is { Count: > 0 }
            ? expectedCappedWords.Select(Nfd).ToHashSet(StringComparer.Ordinal)
            : null;
        var beforeByWord = current?.Words.ToLookup(word => Nfd(word.Word), StringComparer.Ordinal);
        bool Excuses(AssessedWord word, IReadOnlySet<string> declared) => IsExpectedCapped(word, declared) &&
            (beforeByWord is null || beforeByWord[Nfd(word.Word)].All(BeforeAllowsExpectedCapped));
        if (excusedCapped is not null)
            lacking = lacking.Where(word => !Excuses(word, excusedCapped)).ToArray();
        // A stopped word the gate holds is named by its refusal, not a second time here.
        if (gateHeldWords is { Count: > 0 })
            lacking = lacking.Where(word => !(StoppedAtALimit(word) && gateHeldWords.Contains(Nfd(word.Word)))).ToArray();
        var unavailable = lacking.Length > 0;
        foreach (var cause in lacking.GroupBy(LackCause))
        {
            var names = cause.Select(word => word.Word).Distinct(StringComparer.Ordinal).ToArray();
            var shown = string.Join(", ", names.Take(5).Select(word => $"\"{word}\""));
            var more = names.Length > 5 ? $" and {names.Length - 5} more" : "";
            reasons.Add($"its per-word correctness evidence is incomplete or unavailable for {shown}{more}: {cause.Key}");
        }

        var orphans = lacking.Where(word => word.Correctness is not null && word.Morphology is
            { InvalidShape: false, Capped: false, TimedOut: false } && word.Outcome != "memory-capped")
            .SelectMany(Orphans).ToArray();
        if (orphans.Length > 0)
        {
            var shown = string.Join("; ", orphans.Take(10).Select(item =>
                $"\"{item.Word}\" analysis {item.AnalysisId ?? "(id not recorded)"}: {item.Problem}"));
            reasons.Add($"{orphans.Length} approved analysis(es) have a morph bundle no parse can match: {shown}" +
                (orphans.Length > 10 ? $"; and {orphans.Length - 10} more" : ""));
        }

        // Two Assessments only mean anything against each other when they measured the same project state.
        if (currentBaselineToken is not null &&
            !string.Equals(currentBaselineToken, candidateBaselineToken, StringComparison.Ordinal))
        {
            reasons.Add(
                "its Assessment was measured against a different project state than the current one, so it has " +
                "not been re-run since the project moved");
        }

        var isRegression = false;
        if (!unavailable && gateOnRegression && (current is not null || currentJoinCheckOnly is not null))
        {
            try
            {
                if (gateJudgesWords)
                {
                    // A declared gate judges lost readings itself; a check that cannot run is still a reason.
                    if (current is not null)
                        RegressionChecker.CheckAmbiguity(current, candidate);
                    else
                        RegressionChecker.CheckAmbiguity(currentJoinCheckOnly!.Value.Assessor,
                            currentJoinCheckOnly.Value.Words, candidate);
                }
                else
                {
                    var finding = RegressionChecker.Check(current, candidate, retargets, excusedCapped);
                    if (finding is { IsRegression: true })
                    {
                        reasons.Add($"it would be a regression: {finding.Describe()}");
                        isRegression = true;
                    }
                }
            }
            catch (AmbiguousWordCasesException exception)
            {
                // A check that could not run is a reason it is not ready, never a silent pass.
                reasons.Add($"its regression check could not run: {exception.Message}");
            }
        }

        var hasDroppedGrammar = droppedGrammar is { Introduced.Count: > 0 };
        string? droppedReason = null;
        if (hasDroppedGrammar) droppedReason = DescribeDroppedGrammar(droppedGrammar!);
        // Missing evidence, named once the Trial is otherwise ready so it is not buried among other reasons.
        else if (droppedGrammar is { Checked: false } && reasons.Count == 0)
            droppedReason = DescribeUncheckedGrammar(droppedGrammar);
        if (droppedReason is not null) reasons.Add(droppedReason);
        return new Decision(reasons, isRegression, HasDroppedGrammar: hasDroppedGrammar,
            DroppedGrammarReason: droppedReason, Dropped: hasDroppedGrammar ? droppedGrammar : null)
        {
            Orphans = orphans,
            RefusedStops = lacking.Where(StoppedAtALimit).GroupBy(word => Nfd(word.Word), StringComparer.Ordinal)
                .Select(group => new RefusedStop(group.Key,
                    group.All(word => Excuses(word, new HashSet<string>(StringComparer.Ordinal) { group.Key })),
                    group.Any(word => word.Morphology is { DepthCapped: true })))
                .ToArray(),
        };
    }

    /// <summary>Why changed words that no Assessment measured stop Apply.</summary>
    public static string DescribeUnmeasuredChangedWords(IEnumerable<string> words) =>
        $"its Assessment did not measure changed word(s): {string.Join(", ", words)}";

    private static IEnumerable<OrphanApproval> Orphans(AssessedWord word) =>
        word.Correctness!.Expectations
            .Where(item => item.Morphs.Count == 0 || item.Morphs.Any(morph => morph.Form is null || morph.Msa is null))
            .Select(item =>
            {
                var parts = new List<string>();
                if (item.Morphs.Count == 0) parts.Add("it has no morph bundles");
                for (var index = 0; index < item.Morphs.Count; index++)
                {
                    var morph = item.Morphs[index];
                    if (morph.Form is not null && morph.Msa is not null) continue;
                    parts.Add(morph.Form is null && morph.Msa is null
                        ? $"bundle {index + 1} of {item.Morphs.Count} is empty (no Morph and no MSA)"
                        : $"bundle {index + 1} of {item.Morphs.Count} has no {(morph.Form is null ? "Morph" : "MSA")}");
                }
                return new OrphanApproval(word.Word, item.SourceAnalysisId, string.Join(", ", parts));
            });

    private static bool SameInvalidReason(ParseWordEvidence before, ParseWordEvidence after) =>
        before.InvalidShape && after.InvalidShape &&
        string.Equals(before.Refusal?.Code, after.Refusal?.Code, StringComparison.Ordinal) &&
        string.Equals(before.Refusal?.Reason, after.Refusal?.Reason, StringComparison.Ordinal);

    internal static string Nfd(string word) => word.Normalize(System.Text.NormalizationForm.FormD);

    /// <summary>The words the person asked about, spelled as the Assessment stores them.</summary>
    internal static HashSet<string> TypedWords(IEnumerable<string> selection) =>
        selection.Select(Nfd).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether an invalid-shape row is one the person never asked about, which no Readiness rule counts.</summary>
    internal static bool IsUnaskedInvalidShape(AssessedWord word, HashSet<string> typed) =>
        word.Morphology is { InvalidShape: true } && !typed.Contains(Nfd(word.Word));

    /// <summary>True when a word stopped on a work limit, memory limit or compound depth alone and the Trial excused it.</summary>
    internal static bool IsExpectedCapped(AssessedWord word, IReadOnlySet<string>? expectedCappedWords) =>
        expectedCappedWords is { Count: > 0 } &&
        expectedCappedWords.Contains(Nfd(word.Word)) &&
        word.Correctness is not null &&
        word.Morphology is { InvalidShape: false, Refusal: null, TimedOut: false, Unavailable.Count: 0 } morphology &&
        IsCappedOutcome(word, morphology) &&
        !Orphans(word).Any();

    /// <summary>True when a matching Before row is complete or budget-capped (not timed out, killed, refused or unavailable).</summary>
    internal static bool BeforeAllowsExpectedCapped(AssessedWord before) =>
        before.Correctness is not null &&
        before.Morphology is { InvalidShape: false, Refusal: null, TimedOut: false, Unavailable.Count: 0 } morphology &&
        (IsCappedOutcome(before, morphology) ||
            (!morphology.Capped && before.Outcome is not ("timed-out" or "killed" or "skipped" or "stopped")));

    private static bool IsCappedOutcome(AssessedWord word, ParseWordEvidence morphology) =>
        word.Outcome is "capped" or "memory-capped" || (string.IsNullOrEmpty(word.Outcome) && morphology.Capped);

    private static bool StoppedAtALimit(AssessedWord word) =>
        word.Correctness is not null && word.Morphology is { InvalidShape: false } morphology &&
        (word.Outcome == "memory-capped" || morphology.Capped || morphology.TimedOut);

    // Names why one word lacks complete evidence, so the fix matches the cause.
    private static bool Lacks(AssessedWord word) => word.Correctness is null || word.Morphology is null ||
        CorrectnessCoverage.Require(word, "readiness").Status is "incomplete" or "unavailable";

    private static string LackCause(AssessedWord word) =>
        word.Correctness is null || word.Morphology is null
            ? "the Assessment holds no approved-morphology evidence for them; measure them again"
            : word.Morphology.InvalidShape
                ? "not a single parseable word (a line with spaces is the usual cause); put one word per line with no spaces in the Trial's word list"
                : word.Outcome == "memory-capped"
                    ? "the parser reached its memory limit for the word before finishing; review the word and grammar, then rerun the Trial"
                : word.Morphology.DepthCapped
                    ? $"the parser stopped at its compound depth before finishing. {ParseEnding.DepthWayOut.TrimEnd('.')}"
                : word.Morphology.Capped || word.Morphology.TimedOut
                    ? "the parser stopped at its work or time limit before finishing; raise the limit or rerun the Trial when the machine is quieter"
                    : "an approved reading lacks a lexicon Form or MSA identity, or the parser reported its result unavailable; check the approved analysis";

    /// <summary>Why a Trial that did not check for dropped grammar is not enough for Apply.</summary>
    public static string DescribeUncheckedGrammar(DroppedGrammar dropped) =>
        $"dropped grammar was not checked ({dropped.NotCheckedReason?.TrimEnd('.')}); run a new Trial";

    /// <summary>The dropped-grammar code for a template that has no slots.</summary>
    public const string TemplateDroppedForNoSlots = "grammar.template.no-slots";

    /// <summary>Why dropped grammar stops Apply, naming each dropped object and the way forward.</summary>
    /// <param name="dropped">What the check found.</param>
    /// <param name="brief">True for an answer with a size bound: the first findings only, with names cut.</param>
    public static string DescribeDroppedGrammar(DroppedGrammar dropped, bool brief = false)
    {
        var shown = brief ? dropped.Brief() : dropped;
        var findings = shown.Introduced.Select((finding, index) =>
        {
            var unnamed = dropped.Introduced[index].Objects.Count - finding.Objects.Count;
            return finding.Code + " on " + (finding.Objects.Count == 0
                ? "an object PanGloss did not identify"
                : string.Join(", ", finding.Objects.Select(item =>
                    $"{item.Kind ?? "object"} {(item.Name is null ? "" : item.Name + " ")}({item.MotifId})")) +
                (unnamed > 0 ? $" and {unnamed} more objects" : ""));
        });
        return "its Trial found grammar the parser dropped with only a warning, in what the Proposal adds or edits: " +
            string.Join("; ", findings) +
            (shown.OmittedFindings > 0 ? $"; and {shown.OmittedFindings} more" : "") +
            (dropped.Introduced.Any(finding => finding.Code == TemplateDroppedForNoSlots)
                ? "; delete a template that has no slots with compose-retire-affix-template"
                : "") +
            "; fix what it names, in the Proposal or in FieldWorks, then try the Proposal again";
    }
}
