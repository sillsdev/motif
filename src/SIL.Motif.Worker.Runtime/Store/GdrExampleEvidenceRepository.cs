using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.PanGloss;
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
    private readonly CanonicalId? _proposalId;
    private readonly string? _intentDigest;
    private readonly EffectiveParserKey? _parserKey;

    /// <summary>
    /// Reads the newest Assessments that measured <paramref name="baseline"/>'s grammar, at most
    /// <see cref="AssessmentCap"/> of them plus the widest matching runs. A Trial's candidate rows are of another
    /// grammar until an Apply binds them.
    /// </summary>
    public GdrExampleEvidenceRepository(MotifDatabase database, BaselineToken baseline,
        EffectiveParserKey? parserKey = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _baseline = baseline ?? throw new ArgumentNullException(nameof(baseline));
        _parserKey = parserKey;
    }

    /// <summary>
    /// Reads the newest candidate Assessments that measured <paramref name="proposalId"/> at
    /// <paramref name="intentDigest"/> on <paramref name="baseline"/>'s grammar.
    /// </summary>
    public static GdrExampleEvidenceRepository ForProposal(MotifDatabase database, BaselineToken baseline,
        CanonicalId proposalId, string intentDigest, EffectiveParserKey? parserKey = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentException.ThrowIfNullOrWhiteSpace(intentDigest);
        return new GdrExampleEvidenceRepository(database, baseline, proposalId, intentDigest, parserKey);
    }

    private GdrExampleEvidenceRepository(MotifDatabase database, BaselineToken baseline,
        CanonicalId proposalId, string intentDigest, EffectiveParserKey? parserKey)
    {
        _database = database;
        _baseline = baseline;
        _proposalId = proposalId;
        _intentDigest = intentDigest;
        _parserKey = parserKey;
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

    private sealed record CandidateRow(string Id, bool Candidate, string Token, long? LayerId, string? ParserKey);

    private List<string> Measured(SqliteConnection connection, BaselineToken baseline)
    {
        if (_proposalId is { } proposalId && _intentDigest is { } intentDigest)
            return MeasuredForProposal(connection, baseline, proposalId, intentDigest);
        var bindings = new BeforeAssessmentBindingRepository(_database);
        var rows = new List<CandidateRow>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT a.AssessmentId, a.ProposalId IS NOT NULL, a.BaselineToken, a.LayerId, " +
                "COALESCE(json_extract(i.EvidenceJson, '$.ExecutableBytesSha256'), json_extract(i.EvidenceJson, '$.executableBytesSha256')) " +
                "FROM Assessments a LEFT JOIN AssessmentInvocations i ON i.InvocationId = a.InvocationId " +
                "WHERE a.SubjectKind = 'words' AND a.Kind IN ($a, $b) ORDER BY a.SavedUtc DESC, a.AssessmentId DESC;";
            list.Parameters.AddWithValue("$a", AssessmentKind.Coverage.ToStoredKind());
            list.Parameters.AddWithValue("$b", AssessmentKind.Correctness.ToStoredKind());
            using var reader = list.ExecuteReader();
            while (reader.Read())
                rows.Add(new CandidateRow(
                    reader.GetString(0),
                    reader.GetBoolean(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
        var options = MotifJson.CreateOptions();
        bool SameGrammar(string token) =>
            baseline.HasSameSemanticIdentity(JsonSerializer.Deserialize<BaselineToken>(token, options));
        var matching = rows.Where(row =>
            ParserMatches(row.ParserKey) &&
            ((!row.Candidate && SameGrammar(row.Token)) || bindings.Contains(row.Id, baseline.SemanticIdentity)))
            .ToList();
        return SelectNewestAndWidest(connection, matching);
    }

    private List<string> MeasuredForProposal(SqliteConnection connection, BaselineToken baseline,
        CanonicalId proposalId, string intentDigest)
    {
        var rows = new List<CandidateRow>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT a.AssessmentId, a.BaselineToken, a.LayerId, " +
                "COALESCE(json_extract(i.EvidenceJson, '$.ExecutableBytesSha256'), json_extract(i.EvidenceJson, '$.executableBytesSha256')) " +
                "FROM Assessments a LEFT JOIN AssessmentInvocations i ON i.InvocationId = a.InvocationId " +
                "WHERE a.ProposalId = $proposalId AND a.ProposalIntentDigest = $digest " +
                "AND a.SubjectKind = 'words' AND a.Kind IN ($a, $b) ORDER BY a.SavedUtc DESC, a.AssessmentId DESC;";
            list.Parameters.AddWithValue("$proposalId", proposalId.Value);
            list.Parameters.AddWithValue("$digest", intentDigest);
            list.Parameters.AddWithValue("$a", AssessmentKind.Coverage.ToStoredKind());
            list.Parameters.AddWithValue("$b", AssessmentKind.Correctness.ToStoredKind());
            using var reader = list.ExecuteReader();
            while (reader.Read())
                rows.Add(new CandidateRow(
                    reader.GetString(0),
                    Candidate: true,
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        var options = MotifJson.CreateOptions();
        var matching = rows.Where(row =>
            ParserMatches(row.ParserKey) &&
            baseline.HasSameSemanticIdentity(JsonSerializer.Deserialize<BaselineToken>(row.Token, options)))
            .ToList();
        return SelectNewestAndWidest(connection, matching);
    }

    private bool ParserMatches(string? recordedKey) =>
        _parserKey is null || string.IsNullOrWhiteSpace(recordedKey) || _parserKey.Compare(recordedKey).IsCurrent;

    // Keeps newest and widest matching runs, ordered newest-first so newer conclusive rows win.
    private static List<string> SelectNewestAndWidest(SqliteConnection connection, List<CandidateRow> matching)
    {
        if (matching.Count <= AssessmentCap)
            return matching.Select(row => row.Id).ToList();
        var selected = new HashSet<string>(matching.Take(AssessmentCap).Select(row => row.Id), StringComparer.Ordinal);
        var widest = matching
            .Select((row, index) => (row.Id, Index: index, Words: row.LayerId is { } layerId ? WordLayers.Count(connection, null, layerId) : 0L))
            .OrderByDescending(item => item.Words)
            .ThenBy(item => item.Index)
            .Take(AssessmentCap);
        foreach (var item in widest) selected.Add(item.Id);
        return matching.Where(row => selected.Contains(row.Id)).Select(row => row.Id).ToList();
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
