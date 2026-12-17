using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.Assess;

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
