using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using static SIL.Motif.Worker.Store.AssessmentRepository;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// The one reader of stored words: it follows a word set's owner and its base chain, and every query of the word
/// rows is here.
/// </summary>
internal static class WordReader
{
    internal sealed record WorkDeltaEntry(
        string Word,
        long? ParserWork,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        int? Attempts = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool AttemptsChanged = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        int? ElapsedMs = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool ElapsedChanged = false);

    internal sealed record DeltaManifest(
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<WorkDeltaEntry>? WorkUpdates,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? RemovedWords,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? WordOrder,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool RestrictToSelection = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? KeptExtras = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool ClearsEnrichment = false);

    internal sealed record ChainHop(
        string OwnerAssessmentId,
        string? BaseAssessmentId,
        byte[]? WorkDeltaBytes,
        IReadOnlyList<string> SelectionWords);

    internal static List<string> ComputeMergedOrder(
        IReadOnlyList<string> selectionWords,
        IReadOnlyList<string> baseOrder,
        IReadOnlyList<(int OrdinalIndex, string Word)> deltaRows,
        IReadOnlySet<string>? removedSet)
    {
        var available = new HashSet<string>(baseOrder.Count + deltaRows.Count, StringComparer.Ordinal);
        foreach (var w in baseOrder)
        {
            if (removedSet is null || !removedSet.Contains(w)) available.Add(w);
        }
        foreach (var (_, w) in deltaRows) available.Add(w);

        var result = new List<string>(available.Count);
        var emitted = new HashSet<string>(available.Count, StringComparer.Ordinal);
        foreach (var w in selectionWords)
        {
            if (available.Contains(w) && emitted.Add(w)) result.Add(w);
        }
        foreach (var w in baseOrder)
        {
            if ((removedSet is null || !removedSet.Contains(w)) && available.Contains(w) && emitted.Add(w))
                result.Add(w);
        }
        foreach (var (_, w) in deltaRows.OrderBy(item => item.OrdinalIndex))
        {
            if (emitted.Add(w)) result.Add(w);
        }
        return result;
    }

    internal static DeltaManifest? ReadDeltaManifest(byte[]? workDeltaBytes) =>
        workDeltaBytes is null ? null
        : JsonSerializer.Deserialize<DeltaManifest>(DecompressBytes(workDeltaBytes))
          ?? throw new InvalidDataException("Invalid Assessment work delta payload.");

    internal static string ResolveWordSetOwner(SqliteConnection connection, SqliteTransaction? transaction, string assessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE((SELECT OwnerAssessmentId FROM AssessmentWordSetBindings WHERE AssessmentId = $id), $id);";
        command.Parameters.AddWithValue("$id", assessmentId);
        return (command.ExecuteScalar() as string) ?? assessmentId;
    }

    internal sealed record HopHeader(string? BaseAssessmentId, byte[]? WorkDeltaBytes, IReadOnlyList<string> SelectionWords);

    internal static HopHeader? ReadHopHeader(
        SqliteConnection connection, SqliteTransaction? transaction, string ownerId, bool includeSelection)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = includeSelection
            ? """
              SELECT BaseAssessmentId, SelectionWordsJson,
                     (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = Assessments.SelectionWordsPayload) AS SelectionWordsPayload,
                     (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = Assessments.WorkDeltaPayload) AS WorkDeltaPayload,
                     (WorkDeltaPayload IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = Assessments.WorkDeltaPayload)) OR
                     (SelectionWordsPayload IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = Assessments.SelectionWordsPayload)) AS PayloadMissing
              FROM Assessments WHERE AssessmentId = $id;
              """
            : """
              SELECT BaseAssessmentId,
                     (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = Assessments.WorkDeltaPayload) AS WorkDeltaPayload,
                     (WorkDeltaPayload IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = Assessments.WorkDeltaPayload)) AS PayloadMissing
              FROM Assessments WHERE AssessmentId = $id;
              """;
        command.Parameters.AddWithValue("$id", ownerId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var row = new NamedColumns(reader);
        if (row.Bool("PayloadMissing"))
            throw new InvalidDataException("An Assessment header payload is missing.");
        var baseId = row.OptionalString("BaseAssessmentId");
        var workDeltaBytes = row.IsNull("WorkDeltaPayload") ? null : (byte[])row.Value("WorkDeltaPayload");
        IReadOnlyList<string> selectionWords = [];
        if (includeSelection)
        {
            var wordsJson = row.OptionalString("SelectionWordsJson")
                ?? (row.IsNull("SelectionWordsPayload") ? "[]" : Decompress(row, "SelectionWordsPayload"));
            selectionWords = JsonSerializer.Deserialize<List<string>>(wordsJson) ?? [];
        }
        return new HopHeader(baseId, workDeltaBytes, selectionWords);
    }

    internal static List<ChainHop> ResolveChain(
        SqliteConnection connection, SqliteTransaction? transaction, string assessmentId)
    {
        var chain = new List<ChainHop>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var currentId = assessmentId;
        while (currentId is not null)
        {
            var ownerId = ResolveWordSetOwner(connection, transaction, currentId);
            if (!visited.Add(ownerId))
                throw new InvalidDataException($"Circular BaseAssessmentId reference detected at '{ownerId}'.");
            var header = ReadHopHeader(connection, transaction, ownerId, includeSelection: true)
                ?? throw new InvalidDataException($"Base Assessment '{ownerId}' is missing.");
            chain.Add(new ChainHop(ownerId, header.BaseAssessmentId, header.WorkDeltaBytes, header.SelectionWords));
            currentId = header.BaseAssessmentId;
        }
        chain.Reverse();
        return chain;
    }

    internal static List<TWord> MergeChain<TWord>(
        IReadOnlyList<ChainHop> chain,
        IReadOnlySet<string>? wordForms,
        bool ordered,
        Func<ChainHop, List<(int OrdinalIndex, TWord Item)>> readHop,
        Func<TWord, string> getWord,
        Func<TWord, WorkDeltaEntry, TWord>? applyWorkUpdate = null,
        Func<TWord, TWord>? clearEnrichment = null)
    {
        if (chain.Count == 1 && (wordForms is null || !ordered))
            return readHop(chain[0]).ConvertAll(item => item.Item);

        var byWord = new Dictionary<string, TWord>(StringComparer.Ordinal);
        var currentOrder = ordered && wordForms is null ? new List<string>() : null;
        for (var hopIndex = 0; hopIndex < chain.Count; hopIndex++)
        {
            var hop = chain[hopIndex];
            var manifest = ReadDeltaManifest(hop.WorkDeltaBytes);
            HashSet<string>? removedSet;
            if (manifest is { RestrictToSelection: true })
            {
                var kept = hop.SelectionWords.ToHashSet(StringComparer.Ordinal);
                if (manifest.KeptExtras is { Count: > 0 } extras) kept.UnionWith(extras);
                if (manifest.RemovedWords is { Count: > 0 } removedInSelection) kept.ExceptWith(removedInSelection);
                var dropped = byWord.Keys.Where(w => !kept.Contains(w)).ToList();
                foreach (var w in dropped)
                    if (wordForms is null || wordForms.Contains(w)) byWord.Remove(w);
                removedSet = currentOrder is null ? null
                    : currentOrder.Where(w => !kept.Contains(w)).ToHashSet(StringComparer.Ordinal);
            }
            else
            {
                removedSet = manifest?.RemovedWords is { Count: > 0 } removed
                    ? removed.ToHashSet(StringComparer.Ordinal) : null;
                if (removedSet is not null)
                    foreach (var w in removedSet)
                        if (wordForms is null || wordForms.Contains(w)) byWord.Remove(w);
            }
            if (applyWorkUpdate is not null && manifest?.WorkUpdates is { Count: > 0 } workUpdates)
            {
                foreach (var entry in workUpdates)
                    if ((wordForms is null || wordForms.Contains(entry.Word)) && byWord.TryGetValue(entry.Word, out var existing))
                        byWord[entry.Word] = applyWorkUpdate(existing, entry);
            }

            if (clearEnrichment is not null && manifest is { ClearsEnrichment: true })
                foreach (var word in byWord.Keys.ToArray()) byWord[word] = clearEnrichment(byWord[word]);

            var hopRows = readHop(hop);
            var deltaOrdinals = currentOrder is null ? null : new List<(int OrdinalIndex, string Word)>(hopRows.Count);
            foreach (var (ordinal, item) in hopRows)
            {
                var word = getWord(item);
                byWord[word] = item;
                deltaOrdinals?.Add((ordinal, word));
            }
            if (currentOrder is not null)
            {
                if (hopIndex == 0) currentOrder = hopRows.ConvertAll(item => getWord(item.Item));
                else if (manifest?.WordOrder is { } explicitOrder) currentOrder = [.. explicitOrder];
                else currentOrder = ComputeMergedOrder(hop.SelectionWords, currentOrder, deltaOrdinals!, removedSet);
            }
        }

        if (currentOrder is not null)
        {
            var orderedList = new List<TWord>(currentOrder.Count);
            foreach (var w in currentOrder) orderedList.Add(byWord[w]);
            return orderedList;
        }
        if (wordForms is null) return [.. byWord.Values];

        var tipSelection = chain[^1].SelectionWords;
        var rank = new Dictionary<string, int>(tipSelection.Count, StringComparer.Ordinal);
        for (var i = 0; i < tipSelection.Count; i++) rank.TryAdd(tipSelection[i], i);
        return byWord.Values
            .OrderBy(item => rank.TryGetValue(getWord(item), out var idx) ? idx : int.MaxValue)
            .ThenBy(getWord, StringComparer.Ordinal)
            .ToList();
    }

    // One streaming pass over a word/analysis join, grouped by word — no N+1 querying.
    internal static List<AssessedWord> Read(SqliteConnection connection, string assessmentId,
        IReadOnlySet<string>? wordForms = null, SqliteTransaction? transaction = null,
        WordProjection projection = WordProjection.Full)
    {
        var chain = ResolveChain(connection, transaction, assessmentId);
        return MergeChain(
            chain, wordForms, ordered: wordForms is null,
            hop => ReadWordsDirect(connection, hop.OwnerAssessmentId, wordForms, transaction,
                requireContiguous: ReferenceEquals(hop, chain[0]) && wordForms is null, projection: projection),
            static word => word.Word,
            ApplyWorkUpdate,
            static word => word with
            {
                OccurrenceCount = null, MissedApprovedCount = null, ReadingGrades = null, MissedApproved = null,
                AnalysisComparison = null,
            });
    }

    internal static AssessedWord ApplyWorkUpdate(AssessedWord word, WorkDeltaEntry entry)
    {
        var updated = word with { ParserWork = entry.ParserWork };
        if (entry.ElapsedChanged) updated = updated with { ElapsedMs = entry.ElapsedMs };
        if (entry.AttemptsChanged || entry.Attempts is not null)
        {
            updated = updated with
            {
                Attempts = entry.Attempts,
                Morphology = updated.Morphology is null ? null : updated.Morphology with { Attempts = entry.Attempts },
            };
        }
        return updated;
    }

    internal static string WordReadSql(WordProjection projection) => projection switch
    {
        WordProjection.MorphologyOnly => """
          SELECT aw.AssessedWordId, aw.Word, aw.Outcome, aw.ElapsedMs, aw.RawSignature, aw.OrdinalIndex,
                 aw.IsIncomplete, aw.Attempts, aw.ParserWork, aw.LowercaseOf,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson) AS MorphologyPayload,
                 (aw.MorphologyJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)) AS PayloadMissing
          FROM AssessedWords aw
          WHERE aw.AssessmentId = $id
            AND ($forms IS NULL OR aw.Word IN (SELECT value FROM json_each($forms)))
          ORDER BY aw.AssessedWordId;
          """,
        WordProjection.CorrectnessOnly => """
          SELECT aw.AssessedWordId, aw.Word, aw.Outcome, aw.ElapsedMs, aw.RawSignature, aw.OrdinalIndex,
                 aw.IsIncomplete, aw.Attempts, aw.ParserWork, aw.LowercaseOf,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson) AS MorphologyPayload,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.CorrectnessJson) AS CorrectnessPayload,
                 (aw.MorphologyJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)) OR
                 (aw.CorrectnessJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.CorrectnessJson)) AS PayloadMissing
          FROM AssessedWords aw
          WHERE aw.AssessmentId = $id
            AND ($forms IS NULL OR aw.Word IN (SELECT value FROM json_each($forms)))
          ORDER BY aw.AssessedWordId;
          """,
        WordProjection.OverviewOnly => """
          SELECT aw.AssessedWordId, aw.Word, aw.Outcome, aw.ElapsedMs, aw.RawSignature, aw.OrdinalIndex,
                 aw.ProjectStanding, aw.OccurrenceCount, aw.MissedApprovedCount, aw.IsIncomplete, aw.Attempts,
                 aw.ParserWork, aw.LowercaseOf,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson) AS MorphologyPayload,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.ReadingGradesJson) AS ReadingGradesPayload,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.AnalysisComparisonJson) AS AnalysisComparisonPayload,
                 (aw.MorphologyJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)) OR
                 (aw.ReadingGradesJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.ReadingGradesJson)) OR
                 (aw.AnalysisComparisonJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.AnalysisComparisonJson)) AS PayloadMissing
          FROM AssessedWords aw
          WHERE aw.AssessmentId = $id
            AND ($forms IS NULL OR aw.Word IN (SELECT value FROM json_each($forms)))
          ORDER BY aw.AssessedWordId;
          """,
        _ => """
          SELECT aw.AssessedWordId, aw.Word, aw.Outcome, aw.ElapsedMs,
                 pa.CategoryGuid, pa.MorphemeGuidsJson, pa.RootIndex, pa.IdentityDigest, aw.RawSignature,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson) AS MorphologyPayload,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.CorrectnessJson) AS CorrectnessPayload, aw.OrdinalIndex, aw.ProjectStanding, aw.OccurrenceCount,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.ReadingGradesJson) AS ReadingGradesPayload,
                 aw.MissedApprovedCount, aw.IsIncomplete,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MissedApprovedJson) AS MissedApprovedPayload, aw.Attempts,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.AnalysisComparisonJson) AS AnalysisComparisonPayload,
                 aw.ParserWork,
                 (aw.MorphologyJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)) OR
                 (aw.CorrectnessJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.CorrectnessJson)) OR
                 (aw.ReadingGradesJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.ReadingGradesJson)) OR
                 (aw.AnalysisComparisonJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.AnalysisComparisonJson)) OR
                 (aw.MissedApprovedJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MissedApprovedJson)) AS PayloadMissing,
                 aw.LowercaseOf
          FROM AssessedWords aw
          LEFT JOIN ParsedAnalyses pa ON pa.AssessedWordId = aw.AssessedWordId
          WHERE aw.AssessmentId = $id
            AND ($forms IS NULL OR aw.Word IN (SELECT value FROM json_each($forms)))
          ORDER BY aw.AssessedWordId, pa.OrdinalIndex;
          """,
    };

    internal static List<(int OrdinalIndex, AssessedWord Word)> ReadWordsDirect(
        SqliteConnection connection, string ownerAssessmentId,
        IReadOnlySet<string>? wordForms, SqliteTransaction? transaction, bool requireContiguous,
        WordProjection projection = WordProjection.Full)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = WordReadSql(projection);
        command.Parameters.AddWithValue("$id", ownerAssessmentId);
        command.Parameters.AddWithValue("$forms", wordForms is null ? DBNull.Value :
            JsonSerializer.Serialize(wordForms));

        var words = new List<(int OrdinalIndex, AssessedWord Word)>();
        long? currentWordId = null;
        int currentOrdinal = 0;
        string currentWord = "";
        string currentOutcome = "";
        int? currentElapsedMs = null;
        string? currentSignature = null;
        ParseWordEvidence? currentMorphology = null;
        WordCorrectness? currentCorrectness = null;
        string? currentStanding = null;
        int? currentOccurrenceCount = null;
        IReadOnlyList<string>? currentReadingGrades = null;
        WordAnalysisComparison? currentComparison = null;
        int? currentMissedApprovedCount = null;
        IReadOnlyList<ParserReading>? currentMissedApproved = null;
        bool currentIncomplete = false;
        int? currentAttempts = null;
        long? currentParserWork = null;
        string? currentLowercaseOf = null;
        List<ParsedAnalysis> currentAnalyses = [];

        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var row = new NamedColumns(reader);
        while (reader.Read())
        {
            var wordId = row.Long("AssessedWordId");
            if (wordId != currentWordId)
            {
                if (row.Bool("PayloadMissing")) throw new InvalidDataException("An Assessment word payload is missing.");
                if (currentWordId is not null)
                {
                    RepositoryReadCounters.RecordDeserialized();
                    words.Add((currentOrdinal, new AssessedWord(currentWord, currentOutcome, currentAnalyses, currentElapsedMs, currentSignature)
                    { Morphology = currentMorphology, Correctness = currentCorrectness,
                        ProjectStanding = currentStanding, OccurrenceCount = currentOccurrenceCount,
                        ReadingGrades = currentReadingGrades, AnalysisComparison = currentComparison, MissedApprovedCount = currentMissedApprovedCount,
                        MissedApproved = currentMissedApproved, IsIncomplete = currentIncomplete,
                        Attempts = currentAttempts, ParserWork = currentParserWork, LowercaseOf = currentLowercaseOf }));
                }
                currentWordId = wordId;
                currentOrdinal = row.Int("OrdinalIndex");
                currentWord = row.String("Word");
                currentOutcome = row.String("Outcome");
                currentElapsedMs = row.OptionalInt("ElapsedMs");
                currentSignature = row.OptionalString("RawSignature");
                // Older copies hold real times; a delta over one must not show them.
                currentMorphology = row.IsNull("MorphologyPayload") ? null : CanonicalizeMorphology(
                    JsonSerializer.Deserialize<ParseWordEvidence>(Decompress(row, "MorphologyPayload"), ParseMorphEvidence.StoredJsonOptions));
                currentIncomplete = row.Int("IsIncomplete") != 0;
                currentAttempts = row.OptionalInt("Attempts");
                currentParserWork = row.OptionalLong("ParserWork");
                currentLowercaseOf = row.OptionalString("LowercaseOf");
                currentAnalyses = [];
                if (projection is WordProjection.CorrectnessOnly or WordProjection.Full)
                {
                    currentCorrectness = row.IsNull("CorrectnessPayload") ? null
                        : JsonSerializer.Deserialize<WordCorrectness>(Decompress(row, "CorrectnessPayload"), ParseMorphEvidence.JsonOptions);
                }
                if (projection is WordProjection.OverviewOnly or WordProjection.Full)
                {
                    currentStanding = row.OptionalString("ProjectStanding");
                    currentOccurrenceCount = row.OptionalInt("OccurrenceCount");
                    currentReadingGrades = row.IsNull("ReadingGradesPayload") ? null : JsonSerializer.Deserialize<string[]>(Decompress(row, "ReadingGradesPayload"));
                    currentMissedApprovedCount = row.OptionalInt("MissedApprovedCount");
                    currentComparison = row.IsNull("AnalysisComparisonPayload") ? null
                        : JsonSerializer.Deserialize<WordAnalysisComparison>(Decompress(row, "AnalysisComparisonPayload"), ParseMorphEvidence.JsonOptions);
                }
                if (projection == WordProjection.Full)
                {
                    currentMissedApproved = row.IsNull("MissedApprovedPayload") ? null
                        : JsonSerializer.Deserialize<ParserReading[]>(Decompress(row, "MissedApprovedPayload"), ParseMorphEvidence.JsonOptions);
                }
            }

            if (projection == WordProjection.Full && !row.IsNull("IdentityDigest")) // NULL here means no analysis row; the column itself is NOT NULL.
            {
                RepositoryReadCounters.RecordDeserialized();
                currentAnalyses.Add(new ParsedAnalysis(
                    CategoryGuid: row.OptionalString("CategoryGuid"),
                    MorphemeGuids: JsonSerializer.Deserialize<List<string>>(row.String("MorphemeGuidsJson"))!,
                    RootIndex: row.Int("RootIndex"),
                    IdentityDigest: row.String("IdentityDigest")));
            }
        }

        if (currentWordId is not null)
        {
            RepositoryReadCounters.RecordDeserialized();
            words.Add((currentOrdinal, new AssessedWord(currentWord, currentOutcome, currentAnalyses, currentElapsedMs, currentSignature)
            { Morphology = currentMorphology, Correctness = currentCorrectness,
                ProjectStanding = currentStanding, OccurrenceCount = currentOccurrenceCount,
                ReadingGrades = currentReadingGrades, AnalysisComparison = currentComparison, MissedApprovedCount = currentMissedApprovedCount,
                MissedApproved = currentMissedApproved, IsIncomplete = currentIncomplete,
                Attempts = currentAttempts, ParserWork = currentParserWork, LowercaseOf = currentLowercaseOf }));
        }
        words = InOrdinalOrder(words);
        if (requireContiguous && words.Where((word, index) => word.OrdinalIndex != index).Any())
            throw new InvalidDataException("Assessment case ordinals must be contiguous and begin at zero.");
        return words;
    }

    // Ordering by ordinal in SQL would sort every payload as temporary data.
    internal static List<(int OrdinalIndex, T Item)> InOrdinalOrder<T>(List<(int OrdinalIndex, T Item)> rows) =>
        rows.OrderBy(row => row.OrdinalIndex).ToList();

    // What a caller needs to know about a word without its stored payloads; the one payload is decoded on demand.
    internal sealed record WordFacts(
        string Word, string Outcome, int? ElapsedMs, long? ParserWork, bool IsIncomplete, string? LowercaseOf,
        bool HasCorrectness, bool HasAnalyses, byte[]? StopPayload)
    {
        /// <summary>The morphology of a stopped word whose outcome does not already say how it stopped.</summary>
        public ParseWordEvidence? StopEvidence() => StopPayload is null ? null
            : JsonSerializer.Deserialize<ParseWordEvidence>(DecompressBytes(StopPayload), ParseMorphEvidence.StoredJsonOptions);
    }

    internal const string FactsSql = """
        SELECT aw.OrdinalIndex, aw.Word, aw.Outcome, aw.ElapsedMs, aw.ParserWork, aw.IsIncomplete, aw.LowercaseOf,
               aw.CorrectnessJson IS NOT NULL AS HasCorrectness,
               EXISTS (SELECT 1 FROM ParsedAnalyses pa WHERE pa.AssessedWordId = aw.AssessedWordId) AS HasAnalyses,
               CASE WHEN aw.IsIncomplete != 0 AND aw.Outcome NOT IN ('timed-out', 'memory-capped')
                    THEN (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)
                    ELSE NULL END AS StopPayload,
               (aw.MorphologyJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)) OR
               (aw.CorrectnessJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.CorrectnessJson)) OR
               (aw.ReadingGradesJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.ReadingGradesJson)) OR
               (aw.AnalysisComparisonJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.AnalysisComparisonJson)) OR
               (aw.MissedApprovedJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MissedApprovedJson)) AS PayloadMissing
        FROM AssessedWords aw
        WHERE aw.AssessmentId = $id
        ORDER BY aw.AssessedWordId;
        """;

    /// <summary>The rows one Assessment owns itself, without its bases.</summary>
    /// <param name="verify">Whether a missing payload is refused.</param>
    /// <param name="contiguous">Whether the case ordinals must run from zero without a gap.</param>
    internal static List<(int OrdinalIndex, WordFacts Item)> OwnFacts(SqliteConnection connection,
        SqliteTransaction? transaction, string ownerAssessmentId, bool verify = false, bool contiguous = false)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = FactsSql;
        command.Parameters.AddWithValue("$id", ownerAssessmentId);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var row = new NamedColumns(reader);
        var list = new List<(int OrdinalIndex, WordFacts Item)>();
        while (reader.Read())
        {
            if (verify && row.Bool("PayloadMissing")) throw new InvalidDataException("An Assessment word payload is missing.");
            list.Add((row.Int("OrdinalIndex"), new WordFacts(row.String("Word"), row.String("Outcome"),
                row.OptionalInt("ElapsedMs"), row.OptionalLong("ParserWork"), row.Int("IsIncomplete") != 0,
                row.OptionalString("LowercaseOf"), row.Int("HasCorrectness") != 0, row.Int("HasAnalyses") != 0,
                row.IsNull("StopPayload") ? null : (byte[])row.Value("StopPayload"))));
        }
        list = InOrdinalOrder(list);
        if (contiguous && list.Where((word, index) => word.OrdinalIndex != index).Any())
            throw new InvalidDataException("Assessment case ordinals must be contiguous and begin at zero.");
        return list;
    }

    /// <summary>The words of a whole chain, later hops winning.</summary>
    internal static List<WordFacts> Facts(SqliteConnection connection, SqliteTransaction? transaction,
        IReadOnlyList<ChainHop> chain, bool ordered = false, bool verify = false) =>
        MergeChain(
            chain, null, ordered,
            hop => OwnFacts(connection, transaction, hop.OwnerAssessmentId, verify,
                contiguous: verify && ReferenceEquals(hop, chain[0])),
            static item => item.Word,
            static (item, entry) => item with
            {
                ParserWork = entry.ParserWork,
                ElapsedMs = entry.ElapsedChanged ? entry.ElapsedMs : item.ElapsedMs,
            });

    /// <summary>
    /// The outcome and analysis morphemes of those of <paramref name="forms"/> the Assessment holds, read newest hop
    /// first so that nothing older than a word's answer, or than its removal, is read.
    /// </summary>
    internal static Dictionary<string, (string Outcome, List<IReadOnlyList<Guid>> Analyses)> Find(
        SqliteConnection connection, string assessmentId, IReadOnlySet<string> forms)
    {
        var rows = new Dictionary<string, (string Outcome, List<IReadOnlyList<Guid>> Analyses)>(StringComparer.Ordinal);
        var pending = new HashSet<string>(forms, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? currentId = assessmentId;
        while (currentId is not null && pending.Count > 0)
        {
            var ownerId = ResolveWordSetOwner(connection, null, currentId);
            if (!visited.Add(ownerId)) break;
            var header = ReadHopHeader(connection, null, ownerId, includeSelection: true);
            if (header is null) break;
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

            if (pending.Count > 0 && ReadDeltaManifest(header.WorkDeltaBytes) is { } manifest)
            {
                if (manifest.RestrictToSelection)
                {
                    var kept = header.SelectionWords.ToHashSet(StringComparer.Ordinal);
                    if (manifest.KeptExtras is { } extras) kept.UnionWith(extras);
                    if (manifest.RemovedWords is { } removedInSelection) kept.ExceptWith(removedInSelection);
                    pending.RemoveWhere(word => !kept.Contains(word));
                }
                else if (manifest.RemovedWords is { } removed)
                    pending.ExceptWith(removed);
            }
            currentId = header.BaseAssessmentId;
        }
        return rows;
    }

    /// <summary>
    /// The parser work and elapsed time of the newest Assessment of <paramref name="kind"/> that owns its own rows,
    /// summed in the database; a delta's totals need its merged words, so only its id is returned for it.
    /// </summary>
    internal static (string? DeltaId, decimal ParserWork, decimal ElapsedMs) OwnTotals(
        SqliteConnection connection, SqliteTransaction transaction, string kind)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Parser work is summed in two 32-bit halves, because SQLite's SUM fails beyond 64 bits.
        command.CommandText = """
            WITH latest(Id) AS (
                SELECT AssessmentId FROM Assessments WHERE Kind = $kind ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT 1),
            owner(Id) AS (
                SELECT COALESCE((SELECT OwnerAssessmentId FROM AssessmentWordSetBindings WHERE AssessmentId = latest.Id), latest.Id)
                FROM latest)
            SELECT a.AssessmentId, a.BaseAssessmentId IS NOT NULL,
                   SUM(aw.ParserWork >> 32), SUM(aw.ParserWork & 4294967295), SUM(aw.ElapsedMs)
            FROM owner
            JOIN Assessments a ON a.AssessmentId = owner.Id
            LEFT JOIN AssessedWords aw ON aw.AssessmentId = a.AssessmentId AND aw.ElapsedMs > 0 AND aw.ParserWork > 0
            GROUP BY a.AssessmentId;
            """;
        command.Parameters.AddWithValue("$kind", kind);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return default;
        if (reader.GetInt64(1) != 0) return (reader.GetString(0), 0, 0);
        return reader.IsDBNull(4) ? default
            : (null, reader.GetInt64(2) * 4294967296m + reader.GetInt64(3), reader.GetInt64(4));
    }

    internal static string DecompressBytes(byte[] compressedBytes) =>
        Encoding.UTF8.GetString(StoredPayload.DecompressBytes(compressedBytes));

    internal static string Decompress(NamedColumns row, string column) =>
        DecompressBytes((byte[])row.Value(column));
}
