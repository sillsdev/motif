using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using System.Text;
using System.Text.Json;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// The four fields of an Assessment that decide whether, and how, it joins with another
/// (ADR 0020's amendment "comparability is a join on words, not containment of scopes"): which Assessor made
/// it, which kind it is, its tokeniser identity, and the per-word rows the join is computed over. Everything
/// else an Assessment carries — engine, limits, which corpus the words came from — is context a comparison
/// annotates with, never gates on.
/// </summary>
public sealed record ComparableAssessment(
    string AssessmentId,
    string Assessor,
    string Kind,
    string TokeniserName,
    string TokeniserVersion,
    IReadOnlyList<AssessedWord> Words,
    string? ParserVersion = null,
    string? ParserSha256 = null,
    bool StoppedWordRetried = false);

/// <summary>Where a caller turns what it already has into the narrow join view above.</summary>
public static class ComparableAssessmentProjections
{
    /// <summary>
    /// A <c>Correctness</c> Assessment's comparable view. <see cref="CorrectnessAssessment"/> carries no Kind
    /// field of its own — being that type already says a measurement is <see cref="AssessmentKind.Correctness"/> —
    /// so this is the one place that fact becomes the string a join gates on.
    /// </summary>
    public static ComparableAssessment ToComparable(this CorrectnessAssessment assessment) => new(
        assessment.AssessmentId, assessment.Assessor, AssessmentKind.Correctness.ToStoredKind(),
        assessment.TokeniserName, assessment.TokeniserVersion, assessment.Words);
}

/// <summary>
/// How one shared word's behaviour differed between two Assessments. A word absent from either side, or
/// present in both with identical outcome and the identical set of produced analyses, is not a change and
/// never appears here.
/// </summary>
public enum WordChangeKind
{
    /// <summary>The word was not analysed on one side and was analysed on the other.</summary>
    GainedAnalysis,

    /// <summary>The word was analysed on one side and was not analysed on the other.</summary>
    LostAnalysis,

    /// <summary>Neither side analysed the word, but the recorded outcome differs (for example a timeout).</summary>
    OutcomeChanged,

    /// <summary>Both sides analysed the word, but the set of analyses produced differs.</summary>
    AnalysisChanged,

    /// <summary>
    /// Both sides analysed the word and the later side kept every earlier analysis and added at least one, so nothing
    /// the word already parsed to was lost or replaced.
    /// </summary>
    ReadingAdded,
}

/// <summary>One shared word whose recorded behaviour differed between the two Assessments compared.</summary>
public sealed record WordChange(string Word, WordChangeKind Kind, string FromOutcome, string ToOutcome);

/// <summary>
/// Raised when two Assessments cannot be compared at all. Never raised for a differing word set or a
/// differing tokeniser — ADR 0020's amendment makes both of those context that annotates the comparison
/// rather than gates it.
/// </summary>
public class ComparisonRefusalException : Exception
{
    public ComparisonRefusalException(string reason) : base(reason) { }
}

/// <summary>
/// Raised when one Assessment holds the same word more than once once spelled alike (for instance both its composed
/// and its decomposed spelling), so a join on the word cannot tell which row is which. Only a Trial queued with
/// a hand-listed word list can hold both.
/// </summary>
public sealed class AmbiguousWordCasesException : ComparisonRefusalException
{
    public AmbiguousWordCasesException() : base(
        "An Assessment holds one word more than once, as both its composed and decomposed spelling, so a " +
        "comparison by word cannot tell the rows apart. Run the Trial again.") { }
}

/// <summary>
/// The result of joining two Assessments on the word. <see cref="Changes"/> holds only the words that
/// differed; a shared word that behaved identically on both sides is counted in
/// <see cref="SharedWords"/> but never itemised.
/// </summary>
public sealed record AssessmentComparison(
    int FromWordCount,
    int ToWordCount,
    IReadOnlyList<string> SharedWords,
    bool TokeniserMismatch,
    string? TokeniserWarning,
    IReadOnlyList<WordChange> Changes)
{
    /// <summary>Whether both Assessments recorded the parser that ran them, and it was not the same one.</summary>
    public bool ParserMismatch { get; init; }

    /// <summary>Names the two parsers when <see cref="ParserMismatch"/>; otherwise null.</summary>
    public string? ParserWarning { get; init; }
}

/// <summary>
/// Joins two Assessments on the word (ADR 0020's amendment). What must match to compare at all is the
/// Assessor (decision 1: two Assessments compare only when they share one) and the kind (the amendment: kind
/// is part of an Assessment's identity and what a comparison matches on alongside the word). Everything
/// else — engine, limits, which corpus the words came from, and the tokeniser — is context: a differing word
/// set narrows the join silently, and a differing tokeniser narrows it while saying so.
/// </summary>
public static class AssessmentComparer
{
    /// <exception cref="ComparisonRefusalException">
    /// The two Assessments do not share an Assessor, or are not the same kind — never for a differing word
    /// set or tokeniser, which are context rather than a gate (pinned by `DifferentKinds_Refuses_NamingBoth`,
    /// `DifferentAssessors_Refuses_NamingBoth`).
    /// </exception>
    public static AssessmentComparison Compare(ComparableAssessment from, ComparableAssessment to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);

        if (!string.Equals(from.Assessor, to.Assessor, StringComparison.Ordinal))
        {
            throw new ComparisonRefusalException(
                $"'{from.AssessmentId}' was made by '{from.Assessor}' and '{to.AssessmentId}' by " +
                $"'{to.Assessor}'; two Assessments compare only when they share an Assessor.");
        }
        if (!string.Equals(from.Kind, to.Kind, StringComparison.Ordinal))
        {
            throw new ComparisonRefusalException(
                $"'{from.AssessmentId}' is a '{from.Kind}' measurement and '{to.AssessmentId}' is a " +
                $"'{to.Kind}' measurement; a comparison joins on kind as well as on word.");
        }

        var tokeniserMismatch = !string.Equals(from.TokeniserName, to.TokeniserName, StringComparison.Ordinal) ||
            !string.Equals(from.TokeniserVersion, to.TokeniserVersion, StringComparison.Ordinal);
        var warning = tokeniserMismatch
            ? $"'{from.AssessmentId}' was tokenised with {from.TokeniserName} {from.TokeniserVersion}; " +
              $"'{to.AssessmentId}' with {to.TokeniserName} {to.TokeniserVersion}. An under-matched join " +
              "looks exactly like a smaller corpus, so treat the word counts below with that in mind."
            : null;

        // Joins on NFD, because an Assessment stored before its words were normalized may hold them composed.
        var fromByWord = IndexByJoinKey(from.Words);
        var toByWord = IndexByJoinKey(to.Words);
        var sharedWords = fromByWord.Keys.Where(toByWord.ContainsKey)
            .OrderBy(word => word, StringComparer.Ordinal).ToArray();

        var changes = new List<WordChange>();
        foreach (var word in sharedWords)
        {
            var change = Classify(word, fromByWord[word], toByWord[word]);
            if (change is not null) changes.Add(change);
        }

        // Unknown on either side (recorded before parsers were) is not a mismatch: there is nothing to compare.
        var parserMismatch = from.ParserSha256 is not null && to.ParserSha256 is not null &&
            !string.Equals(from.ParserSha256, to.ParserSha256, StringComparison.Ordinal);
        string? parserWarning = parserMismatch
            ? EffectiveParserKey.FromDigest(to.ParserSha256!, false).Compare(from.ParserSha256).Kind ==
              ParserFreshnessKind.SettingOnlyChanged
            ? $"'{from.AssessmentId}' and '{to.AssessmentId}' were parsed with different values of the project's " +
              $"[parser] {ListedStemGuesses.SettingName} setting. A word that differs below may differ because of the setting, " +
              "not the grammar."
            : $"'{from.AssessmentId}' was parsed by {ParserIdentity.Describe(from.ParserVersion, from.ParserSha256)}; " +
              $"'{to.AssessmentId}' by {ParserIdentity.Describe(to.ParserVersion, to.ParserSha256)}. A word that " +
              "differs below may differ because the parser changed, not the grammar."
            : null;

        if (from.StoppedWordRetried != to.StoppedWordRetried)
        {
            var retried = from.StoppedWordRetried ? from : to;
            parserWarning = (parserWarning is null ? string.Empty : parserWarning + " ") +
                $"'{retried.AssessmentId}' reran words stopped at the per-word time limit under a longer limit and " +
                "the other Assessment did not, so the two runs used different effective per-word limits.";
        }

        return new AssessmentComparison(from.Words.Count, to.Words.Count, sharedWords, tokeniserMismatch, warning, changes)
        {
            ParserMismatch = parserMismatch,
            ParserWarning = parserWarning,
        };
    }

    /// <summary>Returns sorted shared NFD keys without serializing analysis readings.</summary>
    internal static string[] SharedWords(ComparableAssessment from, ComparableAssessment to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (!string.Equals(from.Assessor, to.Assessor, StringComparison.Ordinal))
            throw new ComparisonRefusalException(
                $"'{from.AssessmentId}' was made by '{from.Assessor}' and '{to.AssessmentId}' by " +
                $"'{to.Assessor}'; two Assessments compare only when they share an Assessor.");
        if (!string.Equals(from.Kind, to.Kind, StringComparison.Ordinal))
            throw new ComparisonRefusalException(
                $"'{from.AssessmentId}' is a '{from.Kind}' measurement and '{to.AssessmentId}' is a " +
                $"'{to.Kind}' measurement; a comparison joins on kind as well as on word.");
        var fromByWord = IndexByJoinKey(from.Words);
        var toByWord = IndexByJoinKey(to.Words);
        var sharedWords = fromByWord.Keys.Where(toByWord.ContainsKey)
            .OrderBy(word => word, StringComparer.Ordinal).ToArray();
        foreach (var word in sharedWords)
            if ((fromByWord[word].Morphology is null) != (toByWord[word].Morphology is null))
                throw new ComparisonRefusalException("Both Assessments must retain the shared parse morphology format.");
        return sharedWords;
    }

    internal static Dictionary<string, AssessedWord> IndexByJoinKey(IReadOnlyList<AssessedWord> words)
    {
        var index = new Dictionary<string, AssessedWord>(words.Count, StringComparer.Ordinal);
        foreach (var word in words)
            if (!index.TryAdd(JoinKey(word), word))
                throw new AmbiguousWordCasesException();
        return index;
    }

    /// <summary>Throws <see cref="AmbiguousWordCasesException"/> if any word form repeats after NFD normalization.</summary>
    internal static void EnsureDistinctJoinKeys(IEnumerable<string> words)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in words)
            if (!seen.Add(word.Normalize(NormalizationForm.FormD)))
                throw new AmbiguousWordCasesException();
    }

    /// <summary>The key two Assessments join a word on: its NFD form, whichever spelling each side stored.</summary>
    internal static string JoinKey(AssessedWord word) => word.Word.Normalize(NormalizationForm.FormD);

    private static WordChange? Classify(string word, AssessedWord from, AssessedWord to)
    {
        if (from.Morphology is not null || to.Morphology is not null)
        {
            if (from.Morphology is null || to.Morphology is null)
                throw new ComparisonRefusalException("Both Assessments must retain the shared parse morphology format.");
            var before = from.Morphology;
            var after = to.Morphology;
            if (before.Capped != after.Capped || before.TimedOut != after.TimedOut ||
                before.InvalidShape != after.InvalidShape || !before.Unavailable.SequenceEqual(after.Unavailable))
                return new WordChange(word, WordChangeKind.OutcomeChanged, from.Outcome, to.Outcome);
            var beforeKeys = Keys(before.Analyses.Select(value => JsonSerializer.Serialize(value, ParseMorphEvidence.JsonOptions)));
            var afterKeys = Keys(after.Analyses.Select(value => JsonSerializer.Serialize(value, ParseMorphEvidence.JsonOptions)));
            if (beforeKeys.SetEquals(afterKeys)) return null;
            var kind = beforeKeys.Count == 0 ? WordChangeKind.GainedAnalysis
                : afterKeys.Count == 0 ? WordChangeKind.LostAnalysis
                : beforeKeys.IsSubsetOf(afterKeys) ? WordChangeKind.ReadingAdded : WordChangeKind.AnalysisChanged;
            return new WordChange(word, kind, from.Outcome, to.Outcome);
        }
        var fromAnalysed = string.Equals(from.Outcome, "analysed", StringComparison.Ordinal);
        var toAnalysed = string.Equals(to.Outcome, "analysed", StringComparison.Ordinal);

        if (fromAnalysed && !toAnalysed) return new WordChange(word, WordChangeKind.LostAnalysis, from.Outcome, to.Outcome);
        if (!fromAnalysed && toAnalysed) return new WordChange(word, WordChangeKind.GainedAnalysis, from.Outcome, to.Outcome);

        if (fromAnalysed) // both analysed: same digest scheme on both sides, since the Assessor is shared
        {
            var fromIdentities = Keys(from.Analyses.Select(a => a.IdentityDigest));
            var toIdentities = Keys(to.Analyses.Select(a => a.IdentityDigest));
            if (fromIdentities.SetEquals(toIdentities)) return null;
            return new WordChange(word, fromIdentities.Count > 0 && fromIdentities.IsSubsetOf(toIdentities)
                ? WordChangeKind.ReadingAdded : WordChangeKind.AnalysisChanged, from.Outcome, to.Outcome);
        }

        return string.Equals(from.Outcome, to.Outcome, StringComparison.Ordinal)
            ? null
            : new WordChange(word, WordChangeKind.OutcomeChanged, from.Outcome, to.Outcome);
    }

    // Equal readings are one reading, so each side is a set.
    private static HashSet<string> Keys(IEnumerable<string> readings) => new(readings, StringComparer.Ordinal);
}
