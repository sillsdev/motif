using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.Assess;

/// <summary>Converts a stored per-word outcome string back to the enum it was written from.</summary>
internal static class StoredWordOutcome
{
    /// <exception cref="ReportRefusalException"><paramref name="outcome"/> is not a recognised stored value.</exception>
    public static WordOutcome Parse(string outcome, string reportKind) =>
        outcome.TryParseStoredOutcome(out var parsed)
            ? parsed
            : throw new ReportRefusalException(reportKind, $"stored word outcome '{outcome}' is not recognised.");
}

/// <summary>
/// Grammar coverage — the share of a scope's words the parser analysed — rendered from a <c>Coverage</c>
/// Assessment's own stored words and outcomes. Delegates nothing to an Assessor and reimplements no part of
/// <see cref="GrammarCoverageFigure"/>; this type only rebuilds the <see cref="BatchAnalysis"/> that figure
/// already knows how to read.
/// </summary>
public sealed class CoverageReportProducer : IReportProducer
{
    /// <summary>The registry name this kind is asked for under.</summary>
    public const string KindName = "coverage";

    /// <inheritdoc />
    public string Kind => KindName;

    /// <inheritdoc />
    public string Description => "Grammar coverage: the share of a scope's words the parser analysed.";

    /// <inheritdoc />
    public RenderedReport Produce(ReportableAssessment assessment, ReportQuery query, IAssessorCatalog assessors) =>
        Produce(ReportInput.FromAssessment(assessment), query, assessors);

    public RenderedReport Produce(ReportInput input, ReportQuery query, IAssessorCatalog assessors)
    {
        var assessment = input.RequireAssessment(KindName);
        if (!string.IsNullOrWhiteSpace(query.Word))
            throw new ReportRefusalException(KindName,
                "--word narrows a correctness report; a coverage report covers the whole selection.");
        if (!string.IsNullOrWhiteSpace(query.Text))
            throw new ReportRefusalException(KindName,
                "--text is not supported by a coverage report; a coverage report covers the whole selection.");
        if (!assessment.Kind.IsStoredKind(AssessmentKind.Coverage))
        {
            throw new ReportRefusalException(KindName,
                $"this Assessment is a '{assessment.Kind}' measurement; a coverage report needs one collected " +
                "as 'Coverage' (per-word outcome under a timing pass), which this scope did not collect.");
        }

        var scope = ScopeCodec.ReadTrial(assessment.ScopeJson, KindName);
        var words = assessment.Words.Select((word, index) => new WordAnalysis(
            index, word.Word, 0, StoredWordOutcome.Parse(word.Outcome, KindName), string.Empty)).ToList();
        var batch = new BatchAnalysis(words,
            scope.PerWordLimit is { } limit ? (int?)limit.TotalMilliseconds : null,
            string.Empty, Array.Empty<string>()) { PerWordParserWorkLimit = scope.PerWordParserWorkLimit };
        var selection = new Selection(assessment.SelectionName, assessment.SelectionWords, assessment.SelectionSha256);
        var figure = GrammarCoverageFigure.Compute(batch, selection, assessment.GrammarSourceSha256);
        return new RenderedReport(KindName, figure.Describe(assessment.SelectionSha256, assessment.GrammarSourceSha256));
    }
}

/// <summary>Builds a coverage denominator only from completed, comparable approved expectations.</summary>
internal static class CorrectnessCoverage
{
    public static GrammarCoverageFigure Compute(
        IReadOnlyList<AssessedWord> words, StoredScope.Trial scope, Selection selection,
        string grammarSourceSha256, string reportKind)
    {
        var compared = words.Select((word, index) => new WordAnalysis(index, AssessmentComparer.JoinKey(word), 0,
            Require(word, reportKind).Status switch
            {
                "covered" => WordOutcome.Analysed,
                "unmatched" => WordOutcome.NoAnalysis,
                "incomplete" => WordOutcome.Capped,
                _ => WordOutcome.Skipped,
            }, string.Empty)).ToArray();
        return GrammarCoverageFigure.Compute(new BatchAnalysis(compared,
            scope.PerWordLimit is { } limit ? (int?)limit.TotalMilliseconds : null, string.Empty, [])
            { PerWordParserWorkLimit = scope.PerWordParserWorkLimit }, selection, grammarSourceSha256);
    }

    internal static SIL.Motif.Contract.Responses.WordCorrectness Require(AssessedWord word, string reportKind)
    {
        if (word.Correctness is null || word.Morphology is null)
            throw new ReportRefusalException(reportKind, "The word has no approved morphology comparison evidence.");
        return MorphologyCorrectness.Compare(word.Morphology, word.Correctness.Expectations);
    }
}

/// <summary>Reports every approved reading's match separately from search completion.</summary>
public sealed class CorrectnessReportProducer : IReportProducer
{
    public const string KindName = "correctness";
    public string Kind => KindName;
    public string Description => "Approved morphology matches, with incomplete and unavailable searches explicit.";

    public RenderedReport Produce(ReportableAssessment assessment, ReportQuery query, IAssessorCatalog assessors) =>
        Produce(ReportInput.FromAssessment(assessment), query, assessors);

    public RenderedReport Produce(ReportInput input, ReportQuery query, IAssessorCatalog assessors)
    {
        var assessment = input.RequireAssessment(KindName);
        if (!assessment.Kind.IsStoredKind(AssessmentKind.Correctness))
            throw new ReportRefusalException(KindName,
                $"This Assessment is '{assessment.Kind}'; a correctness report requires 'Correctness'.");
        if (!string.IsNullOrWhiteSpace(query.Text))
            throw new ReportRefusalException(KindName,
                "--text is not supported by a correctness report; narrow by --word instead.");
        var wordFilter = string.IsNullOrWhiteSpace(query.Word) ? null : query.Word.Normalize(System.Text.NormalizationForm.FormC);
        var selectedWords = wordFilter is null
            ? assessment.Words
            : assessment.Words.Where(word => word.Word.Normalize(System.Text.NormalizationForm.FormC) == wordFilter).ToArray();
        var rows = selectedWords.Select(word => (word, result: CorrectnessCoverage.Require(word, KindName))).ToArray();
        // A row the person never asked about (the Trial adds lowercase forms) in an unreadable shape is not counted.
        HashSet<string> skipped = [];
        if (wordFilter is null)
        {
            var typed = Readiness.TypedWords(assessment.SelectionWords);
            skipped = rows.Where(row => Readiness.IsUnaskedInvalidShape(row.word, typed))
                .Select(row => row.word.Word).ToHashSet();
            if (skipped.Count > 0) rows = rows.Where(row => !skipped.Contains(row.word.Word)).ToArray();
        }
        var complete = rows.Count(row => !row.word.Morphology!.Capped && !row.word.Morphology.TimedOut && !row.word.Morphology.InvalidShape);
        var incomplete = rows.Count(row => row.word.Morphology!.Capped || row.word.Morphology.TimedOut);
        var text = new System.Text.StringBuilder();
        if (wordFilter is not null && rows.Length == 0)
        {
            text.AppendLine($"No row for word '{wordFilter}' in this Assessment.");
            return new RenderedReport(KindName, text.ToString()) { TotalSearches = 0, CompletedSearches = 0 };
        }
        text.AppendLine($"{complete} searches completed; {incomplete} incomplete.");
        text.AppendLine($"{rows.Sum(row => row.result.Matched)}/{rows.Sum(row => row.result.Expected)} approved readings matched.");
        text.AppendLine($"{rows.Count(row => row.result.Status == "covered")} words covered; " +
            $"{rows.Count(row => row.result.Status == "unmatched")} unmatched; " +
            $"{rows.Count(row => row.result.Unavailable.Count > 0 || row.word.Morphology!.InvalidShape)} unavailable; " +
            $"{rows.Count(row => row.result.Expected == 0)} without approved expectations.");
        if (skipped.Count > 0)
            text.AppendLine($"Left out: {string.Join(", ", skipped.OrderBy(word => word, StringComparer.Ordinal))} " +
                "(not in your word list, in a shape the parser cannot read; the Trial adds lowercase forms of your words; not counted).");
        foreach (var (word, result) in rows)
        {
            var limits = string.Join(" and ", new[]
                { word.Morphology!.Capped ? word.Outcome == "memory-capped" ? "parser reached its memory limit for the word" : "work limit" : null, word.Morphology.TimedOut ? "time safety net" : null }
                .OfType<string>());
            var completion = word.Morphology!.Capped || word.Morphology.TimedOut
                ? $"INCOMPLETE — parsing did not finish ({limits})"
                : word.Morphology.InvalidShape ? "Not attempted" : "Search completed";
            text.AppendLine($"{word.Word}: {completion}; {result.Matched}/{result.Expected} approved readings matched; {result.Status}");
            foreach (var reason in result.Unavailable) text.AppendLine($"  Unavailable: {reason}");
            if (wordFilter is not null)
            {
                var analyses = word.Morphology.Analyses;
                text.AppendLine($"  Readings ({analyses.Count}):");
                const int shown = 25;
                foreach (var analysis in analyses.Take(shown))
                {
                    var morphs = string.Join(" + ", analysis.Morphs.Select(morph =>
                        $"{morph.Form ?? morph.GuessedString ?? "?"}/{morph.Msa ?? "?"}"));
                    text.AppendLine($"    {morphs}");
                }
                if (analyses.Count > shown)
                    text.AppendLine($"    ... and {analyses.Count - shown} more reading(s)");
            }
        }
        return new RenderedReport(KindName, text.ToString())
        {
            TotalSearches = rows.Length,
            CompletedSearches = complete,
        };
    }
}
