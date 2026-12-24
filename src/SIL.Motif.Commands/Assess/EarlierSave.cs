using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Assess;

/// <summary>
/// Judges whether evidence of an earlier save still holds for the current one. A save can change the project without
/// changing anything a reading depends on (a new word source, say): the parser must read the same grammar from both
/// sources, and every stored row must carry the opinions the current Baseline would give it.
/// </summary>
/// <param name="currentSource">The current Baseline's project file.</param>
/// <param name="project">The project being measured.</param>
/// <param name="parserPath">The parser that reads both grammars.</param>
internal sealed class EarlierSave(string currentSource, ProjectLocator project, string parserPath)
{
    private readonly Dictionary<string, string?> _digests = new(StringComparer.Ordinal);

    /// <summary>Whether the record's Baseline is another save of this project with the current save's grammar.</summary>
    internal bool SameGrammar(AssessmentRecord record, BaselineToken? earlier, BaselineToken current,
        CancellationToken cancellationToken)
    {
        if (earlier is null || earlier.ProjectIdentity != current.ProjectIdentity ||
            earlier.ProjectionVersion != current.ProjectionVersion || record.Invocation is not { } invocation)
            return false;
        var source = invocation.ImportedSnapshotPath ?? invocation.SourcePath;
        var digest = invocation.ImportedSnapshotPath is null ? invocation.SourceBytesSha256 : invocation.ImportedSnapshotSha256;
        if (source is null || digest is null || !File.Exists(source)) return false;
        var held = invocation.ImportedSnapshotPath is null
            ? BatchInvocationEvidence.DigestSource(source) : BatchInvocationEvidence.DigestFile(source);
        return held == digest && GrammarOf(source, cancellationToken) is { } before &&
            before == GrammarOf(currentSource, cancellationToken);
    }

    /// <summary>Whether every row holds the standing, grades and comparisons the current Baseline gives its word.</summary>
    internal bool SameOpinions(AssessmentRepository assessments, string assessmentId, BaselineToken current, LcmCache cache)
    {
        var rows = assessments.ReadWords(assessmentId, null);
        var judgments = WordJudgments.Read(cache, project, current, rows.Select(row => row.Word).ToArray(), [],
            withStored: true);
        return rows.All(row => Text(row) == Text(judgments.Judge(row)));

        static string Text(AssessedWord row) => JsonSerializer.Serialize(new
        {
            row.ProjectStanding, row.ReadingGrades, row.AnalysisComparison, row.MissedApprovedCount, row.MissedApproved,
        }, MotifJson.CreateOptions());
    }

    // Null when the parser cannot name the whole grammar, so nothing is carried over.
    private string? GrammarOf(string source, CancellationToken cancellationToken)
    {
        if (_digests.TryGetValue(source, out var known)) return known;
        var outcome = PanGlossInvoker.RunUnadmittedAsync(parserPath, new PanGlossRequest.ImportDigest(source),
            "reuse-grammar-digest", cancellationToken, ParseRunLimits.SecondPassFallbackNet).GetAwaiter().GetResult();
        if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
        string? digest = null;
        if (outcome is PanGlossOutcome.Completed completed)
        {
            using var document = JsonDocument.Parse(completed.Output);
            var root = document.RootElement;
            if (root.GetProperty("grammarDigestSemantics").GetString() == PanGlossInterfaceVersions.GrammarDigestSemantics &&
                root.GetProperty("complete").ValueKind == JsonValueKind.True)
                digest = root.GetProperty("grammarDigest").GetString();
        }
        return _digests[source] = digest;
    }
}
