using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

internal enum TrialEvidenceSide { Before, After }

internal readonly record struct TrialReportCaseRow(string CaseKey, string Word, string? WritingSystemId, bool IsNegative);

/// <summary>
/// One reader for a finished Trial's retained evidence: partitions, dispatch and partial maps,
/// lowercase expansions, delta words, raw comparison rows, and decoded words.
/// </summary>
internal interface ITrialEvidenceReader
{
    IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> BeforePartitions { get; }
    IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> AfterPartitions { get; }
    IReadOnlySet<string> PartitionsWithBeforeDispatch { get; }
    IReadOnlySet<(string? WritingSystem, string Form)> BeforeDispatched { get; }
    IReadOnlyDictionary<string, TrialReviewObservation> BeforePartial { get; }
    IReadOnlyDictionary<(string? WritingSystem, string Original), List<string>> ReadBeforeLowercase();
    IReadOnlyDictionary<(string? WritingSystem, string Original), List<string>> ReadAfterLowercase();
    bool HoldsSparseDetail { get; }
    bool SupportsRawRows { get; }
    void VerifyChainsAvailable(IEnumerable<string> assessmentIds);
    bool ReadReportCases(Action<TrialReportCaseRow> onCase);
    ReviewInputArtifact? ReadInputArtifact(ReviewInputReference reference);
    AssessmentRepository.OwnDeltaWords ReadOwnDeltaWords(string assessmentId);
    IReadOnlyList<string> ReadOwnIncompleteWords(string assessmentId);
    bool LoadRawRows(TrialEvidenceSide side, Func<string?, IReadOnlySet<string>?> formsForWs,
        Dictionary<(string? WritingSystemId, string Word), WordLayers.RawRow> target, bool ignoreMissing = false);
    bool LoadWords(TrialEvidenceSide side, Func<string?, IReadOnlySet<string>?> formsForWs,
        Dictionary<(string? WritingSystemId, string Word), AssessedWord> target, bool ignoreMissing = false);
}

/// <summary>SQLite-backed <see cref="ITrialEvidenceReader"/> preserving the SQL-first raw-row fast path.</summary>
internal sealed class StoreTrialEvidenceReader : ITrialEvidenceReader
{
    private readonly MotifDatabase _database;
    private readonly AssessmentRepository _assessments;
    private readonly string? _reportId;
    private readonly IReadOnlyList<TrialBeforeDispatch>? _beforeDispatchRefs;
    private readonly string? _beforePartialDigest;
    private (HashSet<string> Partitions, HashSet<(string? WritingSystem, string Form)> Dispatched)? _beforeDispatches;
    private Dictionary<string, TrialReviewObservation>? _beforePartial;
    private bool? _holdsSparseDetail;

    internal StoreTrialEvidenceReader(
        MotifDatabase database,
        string? reportId,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> beforePartitions,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> afterPartitions,
        IReadOnlyList<TrialBeforeDispatch>? beforeDispatches,
        string? beforePartialDigest)
    {
        _database = database;
        _assessments = new AssessmentRepository(database);
        _reportId = reportId;
        BeforePartitions = beforePartitions;
        AfterPartitions = afterPartitions;
        _beforeDispatchRefs = beforeDispatches;
        _beforePartialDigest = beforePartialDigest;
    }

    internal static StoreTrialEvidenceReader Open(MotifDatabase database, string? reportId,
        TrialJobInput? input, TrialJobHandler.TrialCompletion? completion, ReviewReportProvenance provenance)
    {
        var (_, beforePartitions) = TrialReviewEvidence.ResolvePartitions(input?.ReviewBaselines,
            static p => p.WritingSystemId, static p => (IReadOnlyList<string>)p.AssessmentIds, provenance.BeforeAssessmentIds);
        var (_, afterPartitions) = TrialReviewEvidence.ResolvePartitions(completion?.ReviewAfter,
            static p => p.WritingSystemId, static p => (IReadOnlyList<string>)p.AssessmentIds, provenance.AfterAssessmentIds);
        return new StoreTrialEvidenceReader(database, reportId, beforePartitions, afterPartitions,
            input?.ReviewBeforeDispatches, input?.ReviewBeforePartial);
    }

    public IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> BeforePartitions { get; }
    public IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> AfterPartitions { get; }
    public IReadOnlySet<string> PartitionsWithBeforeDispatch =>
        (_beforeDispatches ??= TrialReviewEvidence.ReadBeforeDispatches(_database, _beforeDispatchRefs)).Partitions;
    public IReadOnlySet<(string? WritingSystem, string Form)> BeforeDispatched =>
        (_beforeDispatches ??= TrialReviewEvidence.ReadBeforeDispatches(_database, _beforeDispatchRefs)).Dispatched;
    public IReadOnlyDictionary<string, TrialReviewObservation> BeforePartial =>
        _beforePartial ??= TrialReviewEvidence.ReadBeforePartialMap(_database, _beforePartialDigest);
    public IReadOnlyDictionary<(string? WritingSystem, string Original), List<string>> ReadBeforeLowercase() =>
        _assessments.ReadLowercaseMappingsByPartition(BeforePartitions);
    public IReadOnlyDictionary<(string? WritingSystem, string Original), List<string>> ReadAfterLowercase() =>
        _assessments.ReadLowercaseMappingsByPartition(AfterPartitions);

    public bool HoldsSparseDetail
    {
        get
        {
            if (_holdsSparseDetail is { } cached) return cached;
            if (_reportId is null) return (_holdsSparseDetail = false).Value;
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM ReviewReports WHERE ReportId=$id AND DetailAvailable=1 AND IsDeltaIndexed=1;";
            command.Parameters.AddWithValue("$id", _reportId);
            return (_holdsSparseDetail = command.ExecuteScalar() is not null).Value;
        }
    }

    public bool SupportsRawRows => true;
    public void VerifyChainsAvailable(IEnumerable<string> assessmentIds) => _assessments.VerifyChainsAvailable(assessmentIds);

    public bool ReadReportCases(Action<TrialReportCaseRow> onCase)
    {
        if (_reportId is null) return false;
        var found = false;
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.CaseKey, c.Word, c.WritingSystemId,
                   EXISTS (SELECT 1 FROM ReviewReportMemberships m WHERE m.ReportId = c.ReportId AND m.CaseKey = c.CaseKey AND m.Role = 'negative') AS IsNegative
            FROM ReviewReportCases c
            WHERE c.ReportId = $reportId;
            """;
        command.Parameters.AddWithValue("$reportId", _reportId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            found = true;
            onCase(new TrialReportCaseRow(reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3) != 0));
        }
        return found;
    }

    public ReviewInputArtifact? ReadInputArtifact(ReviewInputReference reference) => ReviewInputArtifacts.Read(_database, reference);
    public AssessmentRepository.OwnDeltaWords ReadOwnDeltaWords(string assessmentId) => _assessments.ReadOwnDeltaWords(assessmentId);
    public IReadOnlyList<string> ReadOwnIncompleteWords(string assessmentId) => _assessments.ReadOwnIncompleteWords(assessmentId);

    public bool LoadRawRows(TrialEvidenceSide side, Func<string?, IReadOnlySet<string>?> formsForWs,
        Dictionary<(string? WritingSystemId, string Word), WordLayers.RawRow> target, bool ignoreMissing = false) =>
        TrialReviewEvidence.LoadPartitionRawRows(_assessments, side == TrialEvidenceSide.Before ? BeforePartitions : AfterPartitions, formsForWs, target, ignoreMissing);

    public bool LoadWords(TrialEvidenceSide side, Func<string?, IReadOnlySet<string>?> formsForWs,
        Dictionary<(string? WritingSystemId, string Word), AssessedWord> target, bool ignoreMissing = false) =>
        TrialReviewEvidence.LoadPartitionWords(_assessments, side == TrialEvidenceSide.Before ? BeforePartitions : AfterPartitions, formsForWs, target, ignoreMissing);
}

/// <summary>In-memory <see cref="ITrialEvidenceReader"/> for fast unit tests without SQLite or LibLCM.</summary>
internal sealed class InMemoryTrialEvidenceReader : ITrialEvidenceReader
{
    private sealed record PartitionData(Dictionary<string, AssessedWord> Words, Dictionary<string, WordLayers.RawRow> Raw);

    private readonly WordLayers.Interned _morphs = WordLayers.NewInterned();
    private readonly Dictionary<string, PartitionData> _assessments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AssessmentRepository.OwnDeltaWords> _ownDeltas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _ownIncomplete = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReviewInputArtifact> _artifacts = new(StringComparer.Ordinal);
    private readonly List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> _beforePartitions = [];
    private readonly List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> _afterPartitions = [];
    private readonly List<TrialReportCaseRow> _reportCases = [];
    private readonly HashSet<string> _partitionsWithBeforeDispatch = new(StringComparer.Ordinal);
    private readonly HashSet<(string? WritingSystem, string Form)> _beforeDispatched = [];
    private readonly Dictionary<string, TrialReviewObservation> _beforePartial = new(StringComparer.Ordinal);
    private readonly Dictionary<(string? WritingSystem, string Original), List<string>> _beforeLowercase = [];
    private readonly Dictionary<(string? WritingSystem, string Original), List<string>> _afterLowercase = [];
    private readonly HashSet<string> _unavailableAssessments = new(StringComparer.Ordinal);
    private readonly List<string> _decodedWordForms = [];
    private long _nextLayerId = 1;

    public IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> BeforePartitions => _beforePartitions;
    public IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> AfterPartitions => _afterPartitions;
    public IReadOnlySet<string> PartitionsWithBeforeDispatch => _partitionsWithBeforeDispatch;
    public IReadOnlySet<(string? WritingSystem, string Form)> BeforeDispatched => _beforeDispatched;
    public IReadOnlyDictionary<string, TrialReviewObservation> BeforePartial => _beforePartial;
    public IReadOnlyDictionary<(string? WritingSystem, string Original), List<string>> ReadBeforeLowercase() => _beforeLowercase;
    public IReadOnlyDictionary<(string? WritingSystem, string Original), List<string>> ReadAfterLowercase() => _afterLowercase;
    public bool HoldsSparseDetail { get; init; }
    public bool SupportsRawRows { get; init; } = true;
    public int RawRowLoadCount { get; private set; }
    public int DecodedWordLoadCount { get; private set; }
    public IReadOnlyList<string> DecodedWordForms => _decodedWordForms;

    internal InMemoryTrialEvidenceReader AddPartition(TrialEvidenceSide side, string? ws, string assessmentId,
        IEnumerable<AssessedWord> words, long? layerId = null, AssessmentRepository.OwnDeltaWords? ownDelta = null,
        IReadOnlyList<string>? incomplete = null)
    {
        var id = layerId ?? _nextLayerId++;
        var wordMap = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        var rawMap = new Dictionary<string, WordLayers.RawRow>(StringComparer.Ordinal);
        foreach (var word in words)
        {
            if (!wordMap.TryGetValue(word.Word, out var held) || TrialReviewEvidence.OutranksWord(word, held))
                wordMap[word.Word] = word;
            var raw = WordLayers.RawRowOf(id, word, _morphs);
            if (!rawMap.TryGetValue(raw.Word, out var heldRaw) || TrialReviewEvidence.OutranksRawRow(raw, heldRaw))
                rawMap[raw.Word] = raw;
        }
        _assessments[assessmentId] = new PartitionData(wordMap, rawMap);
        (side == TrialEvidenceSide.Before ? _beforePartitions : _afterPartitions).Add((ws, [assessmentId]));
        _ownDeltas[assessmentId] = ownDelta ?? new AssessmentRepository.OwnDeltaWords(null, [.. wordMap.Keys], []);
        if (incomplete is not null) _ownIncomplete[assessmentId] = incomplete;
        return this;
    }

    internal InMemoryTrialEvidenceReader AddReportCases(IEnumerable<TrialReportCaseRow> rows) { _reportCases.AddRange(rows); return this; }
    internal InMemoryTrialEvidenceReader AddArtifact(ReviewInputReference reference, ReviewInputArtifact artifact) { _artifacts[reference.Sha256] = artifact; return this; }
    internal InMemoryTrialEvidenceReader AddBeforePartial(string caseKey, TrialReviewObservation observation) { _beforePartial[caseKey] = observation; return this; }
    internal InMemoryTrialEvidenceReader MarkUnavailable(params string[] ids) { foreach (var id in ids) _unavailableAssessments.Add(id); return this; }

    internal InMemoryTrialEvidenceReader AddBeforeDispatch(string? ws, IEnumerable<string> forms)
    {
        _partitionsWithBeforeDispatch.Add(ws ?? "");
        foreach (var form in forms) _beforeDispatched.Add((ws, form));
        return this;
    }

    internal InMemoryTrialEvidenceReader AddLowercase(TrialEvidenceSide side, string? ws, string original, params string[] lowers)
    {
        var map = side == TrialEvidenceSide.Before ? _beforeLowercase : _afterLowercase;
        if (!map.TryGetValue((ws, original), out var list)) map[(ws, original)] = list = [];
        foreach (var lower in lowers)
            if (!list.Contains(lower, StringComparer.Ordinal)) list.Add(lower);
        return this;
    }

    public void VerifyChainsAvailable(IEnumerable<string> assessmentIds)
    {
        foreach (var id in assessmentIds)
            if (_unavailableAssessments.Contains(id))
                throw new KeyNotFoundException($"Assessment '{id}' is unavailable.");
    }

    public bool ReadReportCases(Action<TrialReportCaseRow> onCase)
    {
        foreach (var row in _reportCases) onCase(row);
        return _reportCases.Count > 0;
    }

    public ReviewInputArtifact? ReadInputArtifact(ReviewInputReference reference) => _artifacts.GetValueOrDefault(reference.Sha256);
    public AssessmentRepository.OwnDeltaWords ReadOwnDeltaWords(string assessmentId) =>
        _ownDeltas.TryGetValue(assessmentId, out var delta) ? delta : new(null, [], []);
    public IReadOnlyList<string> ReadOwnIncompleteWords(string assessmentId)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (_ownIncomplete.TryGetValue(assessmentId, out var explicitWords))
            result.UnionWith(explicitWords);
        if (_assessments.TryGetValue(assessmentId, out var entry))
            foreach (var word in ReadOwnDeltaWords(assessmentId).ChangedWords)
                if (entry.Words.TryGetValue(word, out var row) && row.IsIncomplete)
                    result.Add(word);
        return [.. result];
    }

    public bool LoadRawRows(TrialEvidenceSide side, Func<string?, IReadOnlySet<string>?> formsForWs,
        Dictionary<(string? WritingSystemId, string Word), WordLayers.RawRow> target, bool ignoreMissing = false)
    {
        RawRowLoadCount++;
        return Load(side, formsForWs, static p => p.Raw, TrialReviewEvidence.OutranksRawRow, null, target, ignoreMissing);
    }

    public bool LoadWords(TrialEvidenceSide side, Func<string?, IReadOnlySet<string>?> formsForWs,
        Dictionary<(string? WritingSystemId, string Word), AssessedWord> target, bool ignoreMissing = false)
    {
        DecodedWordLoadCount++;
        return Load(side, formsForWs, static p => p.Words, TrialReviewEvidence.OutranksWord, _decodedWordForms.Add, target, ignoreMissing);
    }

    private bool Load<T>(TrialEvidenceSide side, Func<string?, IReadOnlySet<string>?> formsForWs,
        Func<PartitionData, Dictionary<string, T>> select, Func<T, T, bool> outranks, Action<string>? onRead,
        Dictionary<(string? WritingSystemId, string Word), T> target, bool ignoreMissing)
    {
        var allLoaded = true;
        foreach (var (ws, ids) in side == TrialEvidenceSide.Before ? _beforePartitions : _afterPartitions)
        {
            if (formsForWs(ws) is not { Count: > 0 } words) continue;
            foreach (var id in ids)
            {
                if (_unavailableAssessments.Contains(id) || !_assessments.TryGetValue(id, out var entry))
                {
                    if (!ignoreMissing) throw new KeyNotFoundException($"Assessment '{id}' was not found.");
                    allLoaded = false;
                    continue;
                }
                var map = select(entry);
                foreach (var word in words)
                {
                    if (!map.TryGetValue(word, out var row)) continue;
                    onRead?.Invoke(word);
                    if (!target.TryGetValue((ws, word), out var held) || outranks(row, held))
                        target[(ws, word)] = row;
                }
            }
        }
        return allLoaded;
    }
}
