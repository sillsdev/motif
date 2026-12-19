using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// Turns one produced Assessment's raw material into a recordable row: the one interpretation of
/// <see cref="AssessmentRaw"/> and <see cref="ProducedAssessment"/> every recorder shares, so a Trial's
/// job handler and a Baseline's <c>assess</c> command can never read <c>ProducedAssessment</c> two
/// different ways.
/// </summary>
public static class AssessmentMaterial
{
    /// <summary>Reduces one kind's raw shape to word rows.</summary>
    public static IReadOnlyList<AssessedWord> From(AssessmentRaw raw) => raw switch
    {
        AssessmentRaw.WordMeasurements measurements => measurements.Words,
        AssessmentRaw.Batch batch => batch.Analysis.Words
            .Select(word => new AssessedWord(
                word.Word, word.Outcome.ToStoredOutcome(), Array.Empty<ParsedAnalysis>(), word.ElapsedMs, word.Signature)
            {
                Morphology = word.Morphology,
                Correctness = word.Correctness,
                Attempts = word.Morphology?.Attempts,
                ParserWork = word.ParserWork,
                LowercaseOf = word.LowercaseOf,
                IsIncomplete = word.Outcome is WordOutcome.Capped or WordOutcome.MemoryCapped or WordOutcome.TimedOut ||
                    word.Morphology is { Capped: true } or { TimedOut: true },
            }).ToArray(),
        _ => throw new ArgumentOutOfRangeException(nameof(raw)),
    };

    /// <summary>Builds one recordable Assessment from what an Assessor produced, sharing every recorder's fields.</summary>
    public static NewAssessmentRecord ToWordRecord(
        ProducedAssessment produced, string assessmentId, CanonicalId? proposalId, string? proposalIntentDigest,
        string assessor, string scopeJson, string scopeDigest, string baselineToken, AssessmentSubject.Words subject) =>
        ToWordRecord(produced, assessmentId, proposalId, proposalIntentDigest, assessor, scopeJson, scopeDigest,
            baselineToken, subject, prebuiltRows: null);

    internal static NewAssessmentRecord ToWordRecord(
        ProducedAssessment produced, string assessmentId, CanonicalId? proposalId, string? proposalIntentDigest,
        string assessor, string scopeJson, string scopeDigest, string baselineToken, AssessmentSubject.Words subject,
        IReadOnlyList<AssessedWord>? prebuiltRows)
    {
        var words = prebuiltRows ?? From(produced.Raw);
        return new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: proposalId,
            ProposalIntentDigest: proposalIntentDigest,
            Assessor: assessor,
            Kind: produced.Kind.ToStoredKind(),
            ScopeJson: scopeJson,
            ScopeDigest: scopeDigest,
            Subject: subject,
            BaselineToken: baselineToken,
            OutcomeDigest: produced.OutcomeDigest,
            SemanticDigest: produced.SemanticDigest,
            GrammarSourceSha256: produced.GrammarSourceSha256,
            ModelFingerprint: produced.ModelFingerprint,
            Pipeline: produced.Pipeline,
            DiagnosticCount: produced.DiagnosticCount,
            Material: new AssessmentRecordMaterial.Words(words, produced.Invocation)
        );
    }

    /// <summary>Hashes a recorded scope's wire JSON the same way for every recorder.</summary>
    public static string Digest(string json)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json));
        return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
    }
}
