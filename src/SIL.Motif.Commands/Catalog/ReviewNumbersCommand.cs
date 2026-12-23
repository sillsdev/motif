using SIL.Motif.Contract;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Catalog;

/// <summary>Compares one Trial's correctness over words shared with the earlier Assessment.</summary>
public static class ReviewNumbersCommand
{
    /// <summary>Summarizes both Assessments over their shared words, using the regression comparison.</summary>
    public static ReviewNumbersResponse Summarize(AssessmentRecord? before, AssessmentRecord trial,
        int touchedWordCount)
    {
        ArgumentNullException.ThrowIfNull(trial);
        var trialWords = trial.Words ?? [];
        var complete = trialWords.Count == touchedWordCount && trialWords.All(word =>
            word.Correctness is not null && word.Morphology is { Capped: false, TimedOut: false,
                InvalidShape: false });
        var covered = trialWords.Count(word => word.Correctness?.Status == "covered");
        ReviewNumbersResponse Numbers(ReviewComparability comparability, int shared = 0, int keptBefore = 0,
            int keptAfter = 0) =>
            new(comparability, shared, keptBefore, keptAfter, trialWords.Count, covered, complete);

        if (before is null) return Numbers(ReviewComparability.NoEarlierAssessment);
        var finding = RegressionChecker.Check(before.ToCorrectness(), trial.ToCorrectness());
        if (finding is null) return Numbers(ReviewComparability.DifferentAssessor);
        if (!finding.CanCompare) return Numbers(ReviewComparability.NoSharedWords);
        return Numbers(ReviewComparability.Compared, finding.SharedWordCount, finding.PreviousCoverage.Analysed,
            finding.CandidateCoverage.Analysed) with
        {
            WordsLosingApprovedAnalysis = finding.LostAnalyses.Select(change => change.Word).ToArray(),
        };
    }
}
