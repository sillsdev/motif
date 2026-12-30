using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// The <c>Correctness</c>-kind fields <see cref="RegressionChecker"/> needs from an Assessment — never the
/// full stored row, so a caller in the store layer converts once rather than this type reaching upward for
/// one.
/// </summary>
public sealed record CorrectnessAssessment(
    string AssessmentId,
    string Assessor,
    string TokeniserName,
    string TokeniserVersion,
    StoredScope.Trial Scope,
    Selection Selection,
    string GrammarSourceSha256,
    IReadOnlyList<AssessedWord> Words);

/// <summary>
/// Whether applying would be a regression (ADR 0020 decision 5): coverage dropping, or a word that carried
/// an approved analysis no longer producing one. Both signals are computed from the same pair of
/// <c>Correctness</c> Assessments — the second is the sharper, word-level form of the first, not a second
/// measurement.
/// </summary>
public sealed record RegressionFinding(
    bool CoverageDropped,
    GrammarCoverageFigure PreviousCoverage,
    GrammarCoverageFigure CandidateCoverage,
    IReadOnlyList<WordChange> LostAnalyses)
{
    /// <summary>Whether the two Assessments measured at least one common word.</summary>
    public bool CanCompare { get; init; } = true;

    /// <summary>How many words the two Assessments share once each is spelled in NFD.</summary>
    public int SharedWordCount { get; init; }

    /// <summary>Either signal firing is enough to call this a regression.</summary>
    public bool IsRegression => CoverageDropped || LostAnalyses.Count > 0;

    /// <summary>One sentence naming what regressed, for a refusal message or an override's Decision comment.</summary>
    public string Describe()
    {
        if (!CanCompare) return "the regression check could not compare: the Assessments share no words";
        var parts = new List<string>();
        if (CoverageDropped)
        {
            parts.Add(
                $"grammar coverage dropped from {PreviousCoverage.Fraction:P1} to {CandidateCoverage.Fraction:P1}");
        }
        if (LostAnalyses.Count > 0)
        {
            parts.Add($"{LostAnalyses.Count} word(s) lost at least one previously matched approved reading: " +
                string.Join(", ", LostAnalyses.Select(change => change.Word)));
        }
        return parts.Count == 0 ? "no regression detected" : string.Join("; ", parts);
    }
}

/// <summary>
/// Compares a candidate's <c>Correctness</c> Assessment against the project's previous current one
/// (ADR 0020 decision 5). Never gates by itself — a caller decides, from its own configuration, whether a
/// finding blocks <c>apply</c>.
/// </summary>
public static class RegressionChecker
{
    /// <summary>The stored kind both inputs must carry.</summary>
    public static readonly string RequiredKind = AssessmentKind.Correctness.ToStoredKind();

    /// <summary>
    /// Validates that <paramref name="previous"/> and <paramref name="candidate"/> can be joined without duplicate
    /// NFD word keys, skipping reading serialization, lost-reading comparison, and coverage computation.
    /// </summary>
    /// <exception cref="AmbiguousWordCasesException">An Assessment holds one word twice after NFD normalization.</exception>
    internal static void CheckAmbiguity(CorrectnessAssessment? previous, CorrectnessAssessment candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (previous is null) return;
        if (!string.Equals(previous.Assessor, candidate.Assessor, StringComparison.Ordinal)) return;
        AssessmentComparer.EnsureDistinctJoinKeys(previous.Words.Select(word => word.Word));
        AssessmentComparer.EnsureDistinctJoinKeys(candidate.Words.Select(word => word.Word));
    }

    /// <summary>
    /// Validates that <paramref name="previousWords"/> and <paramref name="candidate"/> can be joined without duplicate
    /// NFD word keys, without loading <paramref name="previousWords"/>'s full word payloads.
    /// </summary>
    /// <exception cref="AmbiguousWordCasesException">An Assessment holds one word twice after NFD normalization.</exception>
    internal static void CheckAmbiguity(string previousAssessor, IEnumerable<string> previousWords, CorrectnessAssessment candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!string.Equals(previousAssessor, candidate.Assessor, StringComparison.Ordinal)) return;
        AssessmentComparer.EnsureDistinctJoinKeys(previousWords);
        AssessmentComparer.EnsureDistinctJoinKeys(candidate.Words.Select(word => word.Word));
    }

    /// <summary>
    /// <c>null</c> when there is nothing to regress against yet (no previous Assessment), or when the two
    /// are not comparable at all — not <c>Correctness</c>-kind, or made by different Assessors (ADR 0020
    /// decision 1) — since neither case is a regression finding one way or the other.
    /// </summary>
    /// <exception cref="AmbiguousWordCasesException">
    /// An Assessment holds one word twice, so the check could not run. That is not "no regression", and the
    /// caller must say so (pinned by `AnAssessmentHoldingBothSpellingsOfOneWordCannotBeCheckedAndSaysSo`).
    /// </exception>
    public static RegressionFinding? Check(CorrectnessAssessment? previous, CorrectnessAssessment candidate,
        DeclaredRetargets? retargets = null, IReadOnlySet<string>? expectedCappedWords = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (previous is null) return null;
        string[] sharedWords;
        try
        {
            sharedWords = AssessmentComparer.SharedWords(previous.ToComparable(), candidate.ToComparable());
        }
        catch (ComparisonRefusalException exception) when (exception is not AmbiguousWordCasesException)
        {
            // Different Assessors: ADR 0020 decision 1 says these were never comparable in the first place.
            return null;
        }
        var shared = sharedWords.ToHashSet(StringComparer.Ordinal);
        if (expectedCappedWords is { Count: > 0 })
        {
            var excused = expectedCappedWords.Select(Readiness.Nfd).ToHashSet(StringComparer.Ordinal);
            var beforeByWord = previous.Words.ToLookup(AssessmentComparer.JoinKey, StringComparer.Ordinal);
            var capped = candidate.Words
                .Where(word => Readiness.IsExpectedCapped(word, excused) &&
                    beforeByWord[AssessmentComparer.JoinKey(word)].All(Readiness.BeforeAllowsExpectedCapped))
                .Select(AssessmentComparer.JoinKey)
                .ToHashSet(StringComparer.Ordinal);
            shared.ExceptWith(capped);
        }
        var previousWords = previous.Words.Where(word => shared.Contains(AssessmentComparer.JoinKey(word))).ToArray();
        var candidateWords = candidate.Words.Where(word => shared.Contains(AssessmentComparer.JoinKey(word))).ToArray();
        var previousByWord = previousWords.ToDictionary(AssessmentComparer.JoinKey, StringComparer.Ordinal);
        var lostAnalyses = candidateWords.Where(word => previousByWord.TryGetValue(AssessmentComparer.JoinKey(word), out var before) &&
                LostApprovedReading(before, word, retargets))
            .Select(word => new WordChange(word.Word, WordChangeKind.LostAnalysis, "covered", "unmatched")).ToArray();

        var sharedSelection = Selection.Create("shared words", shared);
        var previousCoverage = CorrectnessCoverage.Compute(
            previousWords, previous.Scope, sharedSelection, previous.GrammarSourceSha256, "regression");
        var candidateCoverage = CorrectnessCoverage.Compute(
            candidateWords, candidate.Scope, sharedSelection, candidate.GrammarSourceSha256, "regression");
        var coverageDropped = previousCoverage.Fraction is { } previousFraction &&
            candidateCoverage.Fraction is { } candidateFraction && candidateFraction < previousFraction;

        return new RegressionFinding(coverageDropped, previousCoverage, candidateCoverage, lostAnalyses)
        {
            CanCompare = shared.Count > 0,
            SharedWordCount = shared.Count,
        };
    }

    private static bool LostApprovedReading(AssessedWord before, AssessedWord after, DeclaredRetargets? retargets)
    {
        var previous = CorrectnessCoverage.Require(before, "regression");
        CorrectnessCoverage.Require(after, "regression");
        var matched = previous.Expectations.Where((expected, index) => !previous.Unmatched.Contains(index) &&
            retargets?.Preserves(expected, after) != true).ToArray();
        return MorphologyCorrectness.Compare(after.Morphology!, matched).Status == "unmatched";
    }
}
