using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// Judges a stored Guide check's example words anew by the Trial's own parse, when the stored check judged them by the
/// Baseline alone. Only the example findings change; the rest was read from the candidate project, which is gone.
/// </summary>
internal static class TrialGuideRejudge
{
    private const string ExampleCodePrefix = "guide.example-";

    public static GdrCheckResponse? Apply(MotifDatabase database, string jobId, TrialJobInput input, ReviewInputArtifact artifact,
        TrialJobHandler.TrialCompletion completion)
    {
        var stored = completion.ReviewGdrSync;
        if (stored is null || stored.Counts.Examples == 0 || completion.ReviewAfter is not { Count: > 0 } after ||
            after.SelectMany(part => part.AssessmentIds).Intersect(stored.Counts.EvidenceAssessments).Any() ||
            artifact.BaselineFile is not { } path || !File.Exists(path))
        {
            return stored;
        }

        return TrialJobHandler.GdrSyncAdvisory(jobId, () =>
        {
            GdrSyncPlan? plan;
            using (var project = BaselineReadCache.Open(path))
                plan = TrialJobHandler.ReadGuidePlan(jobId, database, project.Cache);
            if (plan is null) return stored;
            var repository = new AssessmentRepository(database);
            var measured = after.SelectMany(part => part.AssessmentIds.Select(id => new TrialExampleRows(
                part.WritingSystemId, id, repository.GetForTrialBefore(id).Words ?? []))).ToArray();
            var before = new TrialBaselineExampleEvidence(database,
                [.. after.Select(part => (part.WritingSystemId, TrialJobHandler.BaselineIdsFor(input, part.WritingSystemId) ?? []))],
                plan.DefaultWritingSystem);
            var judged = plan.Judge(new TrialExampleEvidence(measured, plan.DefaultWritingSystem,
                input.Affected is null ? null : before), before);
            // A Guide the Proposal edits differs from the Baseline's, whose examples then say nothing about it.
            return judged.Counts.Examples != stored.Counts.Examples ? stored : Merge(stored, judged);
        }) ?? stored;
    }

    private static GdrCheckResponse Merge(GdrCheckResponse stored, GdrCheckResponse judged)
    {
        static bool OfExample(GdrSyncFinding finding) => finding.Code.StartsWith(ExampleCodePrefix, StringComparison.Ordinal);
        var findings = stored.Findings.Where(finding => !OfExample(finding)).ToList();
        var at = stored.Findings.TakeWhile(finding => !OfExample(finding)).Count();
        findings.InsertRange(Math.Min(at, findings.Count), judged.Findings.Where(OfExample));
        return stored with
        {
            InSync = findings.All(finding => GdrSyncChecker.IsAdvisoryOnly(finding.Code)),
            Findings = findings,
            Counts = stored.Counts with
            {
                ExamplesChecked = judged.Counts.ExamplesChecked,
                EvidenceAssessments = judged.Counts.EvidenceAssessments,
            },
        };
    }
}
