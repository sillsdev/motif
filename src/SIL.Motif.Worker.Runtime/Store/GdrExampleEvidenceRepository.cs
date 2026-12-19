using System.Text.Json;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// Reads the newest stored parse outcome of example words from the Assessment rows a Trial or Assessment already wrote
/// (ADR 0005). It never parses. Newest first, at most <see cref="AssessmentCap"/> Assessments are tried, and each is asked
/// only for the words still unsettled, through the <c>(AssessmentId, Word)</c> index: O(examples log rows) per Assessment.
/// A word-set binding is followed to the Assessment that owns the rows, as every other word read does.
/// </summary>
public sealed class GdrExampleEvidenceRepository(MotifDatabase database) : IGdrExampleEvidence
{
    /// <summary>How many of the newest word Assessments are tried before the remaining words are called unverified.</summary>
    public const int AssessmentCap = 25;

    private readonly MotifDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    /// <inheritdoc />
    public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        var found = new Dictionary<string, GdrExampleReading>(StringComparer.Ordinal);
        if (words.Count == 0) return found;
        using var connection = _database.OpenConnection();
        var assessments = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT AssessmentId FROM Assessments WHERE SubjectKind = 'words' AND Kind IN ($a, $b) " +
                "ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT $cap;";
            list.Parameters.AddWithValue("$a", AssessmentKind.Coverage.ToStoredKind());
            list.Parameters.AddWithValue("$b", AssessmentKind.Correctness.ToStoredKind());
            list.Parameters.AddWithValue("$cap", AssessmentCap);
            using var reader = list.ExecuteReader();
            while (reader.Read()) assessments.Add(reader.GetString(0));
        }

        var remaining = new HashSet<string>(words, StringComparer.Ordinal);
        foreach (var assessment in assessments)
        {
            if (remaining.Count == 0) break;
            var rows = new Dictionary<string, (string Outcome, List<IReadOnlyList<Guid>> Analyses)>(StringComparer.Ordinal);
            var pending = new HashSet<string>(remaining, StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            string? currentId = assessment;
            while (currentId is not null && pending.Count > 0)
            {
                string? ownerId;
                string? baseId;
                byte[]? workDeltaBytes;
                string? selectionWordsJson;
                byte[]? selectionWordsPayload;
                bool selectionPayloadMissing;
                using (var hop = connection.CreateCommand())
                {
                    hop.CommandText = """
                        SELECT a.AssessmentId, a.BaseAssessmentId,
                               (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = a.WorkDeltaPayload) AS WorkDeltaPayload,
                               a.SelectionWordsJson,
                               (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = a.SelectionWordsPayload) AS SelectionWordsPayload,
                               (a.SelectionWordsJson IS NULL AND a.SelectionWordsPayload IS NOT NULL AND NOT EXISTS (
                                   SELECT 1 FROM AssessmentWordPayloads WHERE Hash = a.SelectionWordsPayload)) AS SelectionPayloadMissing
                        FROM Assessments a
                        WHERE a.AssessmentId = COALESCE((SELECT OwnerAssessmentId FROM AssessmentWordSetBindings
                            WHERE AssessmentId = $id), $id);
                        """;
                    hop.Parameters.AddWithValue("$id", currentId);
                    using var hopReader = hop.ExecuteReader();
                    if (!hopReader.Read()) break;
                    ownerId = hopReader.GetString(0);
                    if (!visited.Add(ownerId)) break;
                    baseId = hopReader.IsDBNull(1) ? null : hopReader.GetString(1);
                    workDeltaBytes = hopReader.IsDBNull(2) ? null : (byte[])hopReader.GetValue(2);
                    selectionWordsJson = hopReader.IsDBNull(3) ? null : hopReader.GetString(3);
                    selectionWordsPayload = hopReader.IsDBNull(4) ? null : (byte[])hopReader.GetValue(4);
                    selectionPayloadMissing = hopReader.GetInt64(5) != 0;
                }
                if (selectionPayloadMissing)
                    throw new InvalidDataException("An Assessment selection payload is missing.");

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = """
                        SELECT aw.Word, aw.Outcome, pa.MorphemeGuidsJson
                        FROM AssessedWords aw
                        LEFT JOIN ParsedAnalyses pa ON pa.AssessedWordId = aw.AssessedWordId
                        WHERE aw.AssessmentId = $owner
                          AND aw.Word IN (SELECT value FROM json_each($forms))
                        ORDER BY aw.AssessedWordId, pa.OrdinalIndex;
                        """;
                    command.Parameters.AddWithValue("$owner", ownerId);
                    command.Parameters.AddWithValue("$forms", JsonSerializer.Serialize(pending));
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var word = reader.GetString(0);
                        if (!rows.TryGetValue(word, out var row))
                        {
                            rows[word] = row = (reader.GetString(1), []);
                            pending.Remove(word);
                        }
                        if (!reader.IsDBNull(2))
                            row.Analyses.Add(JsonSerializer.Deserialize<string[]>(reader.GetString(2))!
                                .Select(id => Guid.TryParse(id, out var guid) ? guid : Guid.Empty).ToArray());
                    }
                }

                if (pending.Count > 0 && workDeltaBytes is not null)
                {
                    using var doc = JsonDocument.Parse(StoredPayload.DecompressBytes(workDeltaBytes));
                    if (doc.RootElement.TryGetProperty("RestrictToSelection", out var restrict) &&
                        restrict.ValueKind == JsonValueKind.True)
                    {
                        var kept = new HashSet<string>(StringComparer.Ordinal);
                        var rawSelection = selectionWordsJson ?? (selectionWordsPayload is null ? null
                            : System.Text.Encoding.UTF8.GetString(StoredPayload.DecompressBytes(selectionWordsPayload)));
                        if (rawSelection is null)
                            throw new InvalidDataException("An Assessment selection payload is missing.");
                        if (JsonSerializer.Deserialize<string[]>(rawSelection) is { } selected)
                            kept.UnionWith(selected);
                        if (doc.RootElement.TryGetProperty("KeptExtras", out var extras) && extras.ValueKind == JsonValueKind.Array)
                            foreach (var item in extras.EnumerateArray())
                                if (item.GetString() is { } extraWord) kept.Add(extraWord);
                        if (doc.RootElement.TryGetProperty("RemovedWords", out var removedInSelection) &&
                            removedInSelection.ValueKind == JsonValueKind.Array)
                            foreach (var item in removedInSelection.EnumerateArray())
                                if (item.GetString() is { } removedWord) kept.Remove(removedWord);
                        pending.RemoveWhere(word => !kept.Contains(word));
                    }
                    else if (doc.RootElement.TryGetProperty("RemovedWords", out var removed) && removed.ValueKind == JsonValueKind.Array)
                        foreach (var item in removed.EnumerateArray())
                            if (item.GetString() is { } removedWord) pending.Remove(removedWord);
                }

                currentId = baseId;
            }
            foreach (var (word, row) in rows)
            {
                var parsed = row.Outcome == "analysed";
                var conclusive = parsed || row.Outcome == "no-analysis";
                // A timed-out, capped or skipped word settles nothing, so an older Assessment may still answer it.
                if (!conclusive) continue;
                found[word] = new GdrExampleReading(assessment, parsed, true, row.Analyses);
                remaining.Remove(word);
            }
        }
        return found;
    }
}
