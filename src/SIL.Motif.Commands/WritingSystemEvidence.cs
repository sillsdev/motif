using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Commands;

/// <summary>Reads the evidence of a Trial that measured its words once in each writing system.</summary>
internal static class WritingSystemEvidence
{
    /// <summary>The before runs of one writing system, or every before run when the Trial did not separate them.</summary>
    internal static IReadOnlyList<string> BeforeRunIds(TrialJobInput input, string? writingSystemId) =>
        input.ReviewBaselines?.FirstOrDefault(part =>
            string.Equals(part.WritingSystemId, writingSystemId, StringComparison.Ordinal))?.AssessmentIds
        ?? input.BaselineAssessmentIds ?? [];
}
