using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Runtime.Review;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// Reads the newest stored parse outcome of example words from the Assessment rows a Trial or Assessment already wrote
/// (ADR 0005). It never parses. Each Assessment is asked only for the words still unsettled, through the one word
/// reader: O(examples log rows) per Assessment.
/// </summary>
public sealed class GdrExampleEvidenceRepository : IGdrExampleEvidence
{
    /// <summary>How many of the newest word Assessments are tried before the remaining words are called unverified.</summary>
    public const int AssessmentCap = 25;

    private readonly MotifDatabase _database;
    private readonly BaselineToken? _baseline;
    private readonly IReadOnlyCollection<string>? _only;

    /// <summary>
    /// Reads the newest Assessments that measured <paramref name="baseline"/>'s grammar, at most
    /// <see cref="AssessmentCap"/> of them. A Trial's candidate rows are of another grammar until an Apply binds them.
    /// </summary>
    public GdrExampleEvidenceRepository(MotifDatabase database, BaselineToken baseline)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _baseline = baseline ?? throw new ArgumentNullException(nameof(baseline));
    }

    /// <summary>Reads the <paramref name="only"/> Assessments alone, in that order.</summary>
    public GdrExampleEvidenceRepository(MotifDatabase database, IReadOnlyCollection<string> only)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _only = only ?? throw new ArgumentNullException(nameof(only));
    }

    /// <summary>Stored rows do not say their writing system, so every writing system's words are read alike.</summary>
    public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words, string writingSystem) =>
        Read(words);

    /// <summary>The reading of each of <paramref name="words"/> that has one.</summary>
    public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        var found = new Dictionary<string, GdrExampleReading>(StringComparer.Ordinal);
        if (words.Count == 0) return found;
        using var connection = _database.OpenConnection();
        var assessments = _only ?? Measured(connection, _baseline!);
        var remaining = new HashSet<string>(words, StringComparer.Ordinal);
        foreach (var assessment in assessments)
        {
            if (remaining.Count == 0) break;
            foreach (var row in WordReader.Read(connection, null, assessment, remaining,
                AssessmentRepository.WordProjection.MorphologyOnly))
            {
                // A timed-out, capped or skipped word settles nothing, so an older Assessment may still answer it.
                if (Reading(assessment, row) is not { } reading) continue;
                found[row.Word] = reading;
                remaining.Remove(row.Word);
            }
        }
        return found;
    }

    private List<string> Measured(SqliteConnection connection, BaselineToken baseline)
    {
        var bindings = new BeforeAssessmentBindingRepository(_database);
        var rows = new List<(string Id, bool Candidate, string Token)>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT AssessmentId, ProposalId IS NOT NULL, BaselineToken FROM Assessments " +
                "WHERE SubjectKind = 'words' AND Kind IN ($a, $b) ORDER BY SavedUtc DESC, AssessmentId DESC;";
            list.Parameters.AddWithValue("$a", AssessmentKind.Coverage.ToStoredKind());
            list.Parameters.AddWithValue("$b", AssessmentKind.Correctness.ToStoredKind());
            using var reader = list.ExecuteReader();
            while (reader.Read()) rows.Add((reader.GetString(0), reader.GetBoolean(1), reader.GetString(2)));
        }
        var options = MotifJson.CreateOptions();
        bool SameGrammar(string token) =>
            baseline.HasSameSemanticIdentity(JsonSerializer.Deserialize<BaselineToken>(token, options));
        return rows.Where(row => (!row.Candidate && SameGrammar(row.Token)) ||
                bindings.Contains(row.Id, baseline.SemanticIdentity))
            .Take(AssessmentCap).Select(row => row.Id).ToList();
    }

    /// <summary>
    /// What one parsed row says about its word; null when the parser stopped before an answer. A word the grammar
    /// cannot segment is answered as not parsing, by the rule the Trial's gate counts it by.
    /// </summary>
    internal static GdrExampleReading? Reading(string assessmentId, AssessedWord row) =>
        row.Outcome is "analysed" or "no-analysis" || ReviewCaseClassifier.InventoryRejected(row.Morphology, row.Word)
            ? new GdrExampleReading(assessmentId, row.Outcome == "analysed", true, ExtractAnalyses(row))
            : null;

    private static IReadOnlyList<IReadOnlyList<Guid>> ExtractAnalyses(AssessedWord row)
    {
        if (row.Outcome != "analysed" || row.Morphology is not { Analyses.Count: > 0 } morphology) return [];
        var analyses = new List<IReadOnlyList<Guid>>(morphology.Analyses.Count);
        foreach (var analysis in morphology.Analyses)
        {
            var ids = new List<Guid>();
            foreach (var morph in analysis.Morphs)
            {
                AddGuid(ids, morph.Form);
                AddGuid(ids, morph.Msa);
            }
            if (analysis.Signature is { } signature)
                foreach (var morpheme in signature.Morphemes)
                {
                    AddGuid(ids, morpheme.EntryId);
                    AddGuid(ids, morpheme.SenseId);
                    AddGuid(ids, morpheme.MsaId);
                    AddGuid(ids, morpheme.AllomorphId);
                }
            if (ids.Count > 0) analyses.Add(ids);
        }
        return analyses;
    }

    private static void AddGuid(List<Guid> target, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        Guid guid;
        if (Guid.TryParse(value, out guid) || (CanonicalId.TryParse(value, out var canonical) && (guid = canonical.ToGuid()) != Guid.Empty))
        {
            if (!target.Contains(guid)) target.Add(guid);
        }
    }
}
