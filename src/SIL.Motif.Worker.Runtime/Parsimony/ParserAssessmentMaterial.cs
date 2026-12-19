using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Parsimony;

internal static class ParserAssessmentMaterial
{
    public static ParserAssessmentSourceArtifact? ReadSourceArtifact(MotifDatabase database,
        IReadOnlyList<string> assessmentIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(assessmentIds);
        if (assessmentIds.Count == 0) return null;

        var repository = new AssessmentRepository(database);
        ParserAssessmentSourceArtifact? artifact = null;
        string? expectedDigest = null;
        var anyMissingSource = false;
        foreach (var assessmentId in assessmentIds)
        {
            var assessment = repository.GetHeader(assessmentId)
                ?? throw new InvalidDataException($"Parser Assessment '{assessmentId}' was not found.");
            var invocation = assessment.Invocation;
            if (invocation is null || string.IsNullOrWhiteSpace(invocation.SourcePath))
            {
                anyMissingSource = true;
                continue;
            }
            if (expectedDigest is not null && expectedDigest != invocation.SourceBytesSha256)
                throw new InvalidDataException("Parser Assessments do not share one retained candidate source.");
            expectedDigest ??= invocation.SourceBytesSha256;
            using (AssessmentRunLock.AcquireForFile(invocation.SourcePath, cancellationToken))
                AssessmentSourceArtifactStore.Verify(invocation.SourcePath, invocation.SourceBytesSha256);
            artifact ??= new ParserAssessmentSourceArtifact(invocation.SourcePath, invocation.SourceBytesSha256);
        }
        return anyMissingSource ? null : artifact;
    }

    public static IReadOnlyList<ParserAssessmentSource> Read(MotifDatabase database,
        IReadOnlyList<string> assessmentIds, BaselineToken baselineToken, string sourceSha256,
        string parserSha256, out IReadOnlyList<ReportableAssessment> reportableAssessments,
        string? proposalId = null, string? proposalIntentDigest = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        var repository = new AssessmentRepository(database);
        var result = new List<ParserAssessmentSource>(assessmentIds.Count);
        var reportable = new List<ReportableAssessment>(assessmentIds.Count);
        foreach (var assessmentId in assessmentIds)
        {
            AssessmentRecord assessment;
            try
            {
                assessment = repository.Get(assessmentId);
            }
            catch (KeyNotFoundException exception)
            {
                throw new InvalidDataException($"Parser Assessment '{assessmentId}' was not found.", exception);
            }
            BaselineToken? recordedToken;
            try
            {
                recordedToken = JsonSerializer.Deserialize<BaselineToken>(assessment.BaselineToken,
                    MotifJson.CreateOptions());
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException($"Parser Assessment '{assessmentId}' has an invalid Baseline binding.", exception);
            }
            var invocation = assessment.Invocation;
            if (recordedToken != baselineToken)
                throw new InvalidDataException(
                    $"Parser Assessment '{assessmentId}' does not match the candidate Baseline.");
            if (assessment.Assessor != "pangloss" || assessment.Kind != AssessmentKinds.Coverage ||
                assessment.ProposalId?.Value != proposalId || assessment.ProposalIntentDigest != proposalIntentDigest)
                throw new InvalidDataException(
                    $"Parser Assessment '{assessmentId}' does not match the candidate Proposal.");
            // Unretained candidate Trials are bound by Baseline, Proposal intent, and parser digest.
            var allowReconstructedCandidate = proposalId is not null && string.IsNullOrWhiteSpace(invocation?.SourcePath);
            if (invocation is null ||
                string.IsNullOrWhiteSpace(assessment.GrammarSourceSha256) ||
                assessment.GrammarSourceSha256 != invocation.SourceBytesSha256 ||
                (!allowReconstructedCandidate && assessment.GrammarSourceSha256 != sourceSha256))
                throw new InvalidDataException(
                    $"Parser Assessment '{assessmentId}' does not match the candidate source bytes.");
            if (invocation.ExecutableBytesSha256 != "sha256:" + parserSha256)
                throw new InvalidDataException(
                    $"Parser Assessment '{assessmentId}' does not match the PanGloss executable.");

            result.Add(new ParserAssessmentSource(assessment.AssessmentId, assessment.Assessor, assessment.Kind,
                assessment.ProposalId?.Value, assessment.ProposalIntentDigest, invocation.SourceBytesSha256,
                invocation.ExecutableBytesSha256, assessment.ModelFingerprint, invocation.InvocationId,
                invocation.SourcePath, invocation.AnalysesPath, invocation.AnalysesSha256,
                invocation.PerWordTimeoutMs, invocation.PerWordParserWorkLimit.ToArgument(), invocation.Threads,
                assessment.Words?.Select(item => item.Morphology).ToArray() ?? []));
            reportable.Add(assessment.ToReportable());
        }
        reportableAssessments = Array.AsReadOnly(reportable.ToArray());
        return Array.AsReadOnly(result.ToArray());
    }
}

internal sealed record ParserAssessmentSourceArtifact(string SourcePath, string SourceBytesSha256);
