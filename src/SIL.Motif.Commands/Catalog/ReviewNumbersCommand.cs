using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Catalog;

/// <summary>Reads one Trial and compares its correctness over words shared with the earlier Assessment.</summary>
public static class ReviewNumbersCommand
{
    /// <summary>The Assessment identities and expected number of touched words for one Review Trial.</summary>
    public sealed record Request(string ProjectPath, string? BeforeAssessmentId, string TrialAssessmentId,
        int TouchedWordCount);

    /// <summary>Reads both recorded Assessments and returns one comparison.</summary>
    public static CommandOutcome<ReviewNumbersResponse> Read(Request request) =>
        ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<ReviewNumbersResponse>.Refused(new Refusal("review.assessment-not-found", FailureReason.NotFound, "The Assessment was not found.")),
            (database, _) =>
        {
            var repository = new AssessmentRepository(database);
            AssessmentRecord trial;
            AssessmentRecord? before = null;
            try
            {
                trial = repository.Get(request.TrialAssessmentId);
                if (request.BeforeAssessmentId is { } id) before = repository.Get(id);
            }
            catch (KeyNotFoundException exception)
            {
                return CommandOutcome<ReviewNumbersResponse>.Refused(new Refusal("review.assessment-not-found",
                    FailureReason.NotFound, exception.Message));
            }
            if (trial.Kind != RegressionChecker.RequiredKind ||
                before is not null && before.Kind != RegressionChecker.RequiredKind)
                return CommandOutcome<ReviewNumbersResponse>.Refused(new Refusal("review.wrong-assessment-kind",
                    FailureReason.InvalidArgument, "Review numbers require Correctness Assessments."));
            try
            {
                return CommandOutcome<ReviewNumbersResponse>.Success(
                    Summarize(before, trial, request.TouchedWordCount));
            }
            catch (Exception exception) when (exception is ReportRefusalException or ComparisonRefusalException)
            {
                return CommandOutcome<ReviewNumbersResponse>.Refused(Unavailable(exception));
            }
        });

    internal static Refusal Unavailable(Exception exception) =>
        new("review.numbers-unavailable", FailureReason.Refused, exception.Message);

    /// <summary>
    /// Adds up a Trial's writing systems, each against its own before run as Apply picks it, so a loss in any one of
    /// them is counted.
    /// </summary>
    internal static ReviewNumbersResponse SummarizeWritingSystems(MotifDatabase database, TrialRecord trial,
        IReadOnlyList<TrialWritingSystem> writingSystems, DeclaredRetargets? retargets)
    {
        var repository = new AssessmentRepository(database);
        var parts = new List<ReviewNumbersResponse>();
        var complete = true;
        // A spelling in two writing systems is one word, covered only when each of them covers it.
        var covered = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var side in writingSystems)
        {
            if (!side.AssessmentIds.TryGetValue(RegressionChecker.RequiredKind, out var id))
            {
                complete = false;
                continue;
            }
            var after = repository.Get(id);
            var (before, incomplete, _) =
                ApplyAuthorization.ReusedBeforeCorrectness(database, trial.JobId, repository, after,
                    side.WritingSystemId);
            if (before is null)
            {
                before = repository.FindLatestBaselineAssessment(RegressionChecker.RequiredKind, after.BaselineToken,
                    after.Selection.Sha256, after.Selection.Words);
                if (before is not null) incomplete = null;
            }
            complete &= incomplete is null;
            foreach (var word in after.Words ?? [])
            {
                var spelling = word.Word.Normalize(System.Text.NormalizationForm.FormD);
                covered[spelling] = covered.GetValueOrDefault(spelling, true) && word.Correctness?.Status == "covered";
            }
            parts.Add(Summarize(before, after, after.Selection.Words.Distinct(StringComparer.Ordinal).Count(),
                retargets));
        }
        var comparability = parts.Count == 0 ? ReviewComparability.NoEarlierAssessment
            : parts.Select(part => part.Comparability)
                .FirstOrDefault(value => value != ReviewComparability.Compared, ReviewComparability.Compared);
        return new ReviewNumbersResponse(comparability, parts.Sum(part => part.SharedWordCount),
            parts.Sum(part => part.ApprovedKeptBefore), parts.Sum(part => part.ApprovedKeptAfter),
            covered.Count, covered.Values.Count(value => value),
            complete && parts.All(part => part.EvidenceComplete))
        {
            WordsLosingApprovedAnalysis =
                [.. parts.SelectMany(part => part.WordsLosingApprovedAnalysis).Distinct(StringComparer.Ordinal)],
        };
    }

    /// <summary>Summarizes both Assessments over their shared words, using the regression comparison.</summary>
    public static ReviewNumbersResponse Summarize(AssessmentRecord? before, AssessmentRecord trial,
        int touchedWordCount, DeclaredRetargets? retargets = null)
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
        var finding = RegressionChecker.Check(before.ToCorrectness(), trial.ToCorrectness(), retargets);
        if (finding is null) return Numbers(ReviewComparability.DifferentAssessor);
        if (!finding.CanCompare) return Numbers(ReviewComparability.NoSharedWords);
        return Numbers(ReviewComparability.Compared, finding.SharedWordCount, finding.PreviousCoverage.Analysed,
            finding.CandidateCoverage.Analysed) with
        {
            WordsLosingApprovedAnalysis = finding.LostAnalyses.Select(change => change.Word).ToArray(),
        };
    }
}
