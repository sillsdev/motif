using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// The stored words as layers: one row per word and layer, with readings as numbers into a morph dictionary. It alone
/// knows the tables of <c>MotifSchema.WordLayerDdl</c> and the format of the readings.
/// </summary>
/// <remarks>
/// A chain is a layer and its bases. A later layer's row for a word wins, and a layer removes nothing: which words
/// belong to an Assessment is for the caller's word list to say. The parser's raw signature is not stored, and a word
/// with <see cref="AssessedWord.Analyses"/> is refused. Every call works inside the caller's transaction.
/// </remarks>
internal static class WordLayers
{
    private const int OutcomeMask = 7;
    private const int Incomplete = 8, Capped = 16, TimedOut = 32, InvalidShape = 64, HasEvidence = 128, Unfinished = 256;
    // The last two say how a comparison takes the reading, so that it needs no morph.
    private const int WithSignature = 1, WithAcceptance = 2, Whole = 4, NotCounted = 8, Unidentified = 16;

    // The position is the stored number; append only.
    private static readonly string[] Outcomes =
    [
        WordOutcome.Analysed.ToStoredOutcome(), WordOutcome.NoAnalysis.ToStoredOutcome(),
        WordOutcome.TimedOut.ToStoredOutcome(), WordOutcome.Capped.ToStoredOutcome(),
        WordOutcome.MemoryCapped.ToStoredOutcome(), WordOutcome.Skipped.ToStoredOutcome(),
    ];

    private static readonly JsonSerializerOptions EntryJson = new(ParseMorphEvidence.StoredJsonOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Writes <paramref name="words"/> as a new layer over <paramref name="baseLayerId"/>.</summary>
    /// <returns>The new layer's id, above every earlier one.</returns>
    /// <exception cref="ArgumentException">A word is listed twice, has analyses or has an unknown outcome.</exception>
    public static long Write(SqliteConnection connection, SqliteTransaction transaction, long? baseLayerId,
        IReadOnlyList<AssessedWord> words) => Insert(connection, transaction, baseLayerId, Prepare(words));

    /// <summary>Sorts and encodes words for <see cref="Insert"/>, touching no database, so no lock is held.</summary>
    /// <exception cref="ArgumentException">A word has analyses or has an unknown outcome.</exception>
    public static PreparedLayer Prepare(IReadOnlyList<AssessedWord> words)
    {
        var order = new (byte[] Key, int Ordinal)[words.Count];
        for (var i = 0; i < words.Count; i++) order[i] = (Encoding.UTF8.GetBytes(words[i].Word), i);
        // Rows arrive in primary key order, so the table's pages fill once.
        Array.Sort(order, static (a, b) => a.Key.AsSpan().SequenceCompareTo(b.Key));

        var morphs = new Interned();
        var judgements = new Interned();
        var rows = new PreparedRow[words.Count];
        for (var i = 0; i < order.Length; i++)
        {
            var index = order[i].Ordinal;
            var word = words[index];
            var (ending, readings, extra) = Encode(word, morphs);
            rows[i] = new PreparedRow(word.Word, index, ending, word.ElapsedMs, word.ParserWork,
                readings is null ? null : EncodeReadings(readings),
                judgements.Id(Serialize(Judgement.Of(word), ParseMorphEvidence.JsonOptions)), extra);
        }

        return new PreparedLayer(rows, morphs.Values, judgements.Values);
    }

    /// <summary>Numbers a prepared layer's morphs and judgements and inserts it.</summary>
    /// <returns>The new layer's id, above every earlier one.</returns>
    /// <exception cref="ArgumentException">A word is listed twice.</exception>
    public static long Insert(SqliteConnection connection, SqliteTransaction transaction, long? baseLayerId,
        PreparedLayer prepared) =>
        InsertRows(connection, transaction, baseLayerId,
            prepared.Rows.Select(Numbered(connection, transaction, prepared)));

    /// <summary>
    /// Stores a whole word list over <paramref name="baseLayerId"/>: only the rows that differ from the base's, when the
    /// list holds every word of the base in the base's order, and otherwise all of them as a layer with no base. Either
    /// way <see cref="Read"/> of the new layer gives back exactly the list.
    /// </summary>
    /// <returns>The new layer's id, and whether the list holds every word of the base.</returns>
    /// <exception cref="ArgumentException">A word is listed twice.</exception>
    public static (long LayerId, bool CoversBase) Append(SqliteConnection connection, SqliteTransaction transaction,
        long baseLayerId, PreparedLayer prepared)
    {
        var numbered = Numbered(connection, transaction, prepared);
        var order = WordOrder(connection, transaction, Chain(connection, transaction, baseLayerId));
        var listed = new string[prepared.Rows.Length];
        foreach (var row in prepared.Rows) listed[row.Ordinal] = row.Word;
        var held = order.ToHashSet(StringComparer.Ordinal);
        var covered = listed.Count(held.Contains);
        var covers = covered == held.Count;
        // The base's words first and in its order, so that the layer's new words follow them.
        if (!covers || !listed.Take(covered).SequenceEqual(order, StringComparer.Ordinal))
            return (InsertRows(connection, transaction, null, prepared.Rows.Select(numbered)), covers);

        return (InsertRows(connection, transaction, baseLayerId,
            Differing(connection, transaction, baseLayerId, prepared.Rows.Select(numbered))), true);
    }

    // The base's rows are read a batch at a time, never all beside the new ones.
    private static IEnumerable<Row> Differing(SqliteConnection connection, SqliteTransaction transaction,
        long baseLayerId, IEnumerable<Row> rows)
    {
        var chain = Chain(connection, transaction, baseLayerId);
        foreach (var batch in rows.Chunk(1000))
        {
            var held = Winners(connection, transaction, chain, [.. batch.Select(row => row.Word)])
                .ToDictionary(row => row.Word, StringComparer.Ordinal);
            foreach (var row in batch)
                if (!held.TryGetValue(row.Word, out var old) || old.Ending != row.Ending ||
                    old.ElapsedMs != row.ElapsedMs || old.ParserWork != row.ParserWork ||
                    old.JudgementId != row.JudgementId || old.ExtraJson != row.ExtraJson ||
                    !old.Readings.AsSpan().SequenceEqual(row.Readings))
                    yield return row;
        }
    }

    // The chain's words in the order a whole read gives them.
    private static List<string> WordOrder(SqliteConnection connection, SqliteTransaction transaction, List<long> chain)
    {
        using var command = Command(connection, transaction,
            "SELECT Word FROM WordResults WHERE LayerId = $layer ORDER BY Ordinal;");
        var layer = command.Parameters.Add("$layer", SqliteType.Integer);
        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in chain)
        {
            layer.Value = id;
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (seen.Add(reader.GetString(0))) order.Add(reader.GetString(0));
        }

        return order;
    }

    // Gives a prepared row the store's own morph and judgement numbers, adding the ones it lacks.
    private static Func<PreparedRow, Row> Numbered(SqliteConnection connection, SqliteTransaction transaction,
        PreparedLayer prepared)
    {
        for (var i = 1; i < prepared.Rows.Length; i++)
            if (prepared.Rows[i].Word == prepared.Rows[i - 1].Word)
                throw new ArgumentException($"A layer lists each word once: '{prepared.Rows[i].Word}'.", nameof(prepared));
        var morphNumbers = new Numbering(connection, transaction, "Morphs", "MorphId", "MorphJson");
        var morphIds = prepared.Morphs.Select(morphNumbers.Id).ToArray();
        var judgementNumbers = new Numbering(connection, transaction, "Judgements", "JudgementId", "JudgementJson");
        var judgementIds = prepared.Judgements.Select(judgementNumbers.Id).ToArray();
        return word => new Row(word.Word, word.Ordinal, word.Ending, word.ElapsedMs, word.ParserWork,
            word.Readings is null ? null : EncodeReadings([.. DecodeReadings(word.Readings).Select(reading =>
                new Reading(reading.Flags, [.. reading.MorphIds.Select(local => morphIds[local])]))]),
            judgementIds[word.Judgement], word.ExtraJson, null);
    }

    private static long InsertRows(SqliteConnection connection, SqliteTransaction transaction, long? baseLayerId,
        IEnumerable<Row> rows)
    {
        long layerId;
        using (var insert = Command(connection, transaction,
            "INSERT INTO ResultLayers (BaseLayerId) VALUES ($base) RETURNING LayerId;"))
        {
            insert.Parameters.AddWithValue("$base", (object?)baseLayerId ?? DBNull.Value);
            layerId = (long)insert.ExecuteScalar()!;
        }

        using var command = Command(connection, transaction, """
            INSERT INTO WordResults (LayerId, Word, Ordinal, Ending, ElapsedMs, ParserWork, Readings, JudgementId, ExtraJson)
            VALUES ($layer, $word, $ordinal, $ending, $elapsed, $work, $readings, $judgement, $extra);
            """);
        var layer = command.Parameters.Add("$layer", SqliteType.Integer);
        var word = command.Parameters.Add("$word", SqliteType.Text);
        var ordinal = command.Parameters.Add("$ordinal", SqliteType.Integer);
        var ending = command.Parameters.Add("$ending", SqliteType.Integer);
        var elapsed = command.Parameters.Add("$elapsed", SqliteType.Integer);
        var work = command.Parameters.Add("$work", SqliteType.Integer);
        var readings = command.Parameters.Add("$readings", SqliteType.Blob);
        var judgement = command.Parameters.Add("$judgement", SqliteType.Integer);
        var extra = command.Parameters.Add("$extra", SqliteType.Text);
        layer.Value = layerId;
        foreach (var row in rows)
        {
            word.Value = row.Word;
            ordinal.Value = row.Ordinal;
            ending.Value = row.Ending;
            elapsed.Value = (object?)row.ElapsedMs ?? DBNull.Value;
            work.Value = (object?)row.ParserWork ?? DBNull.Value;
            readings.Value = (object?)row.Readings ?? DBNull.Value;
            judgement.Value = row.JudgementId;
            extra.Value = (object?)row.ExtraJson ?? DBNull.Value;
            command.ExecuteNonQuery();
        }

        return layerId;
    }

    /// <summary>
    /// The words of <paramref name="afterLayerId"/> that are new or whose ending, readings or judged result differ from
    /// <paramref name="beforeLayerId"/>'s, whatever the run's time and work, and the words only the earlier one has.
    /// </summary>
    public static (List<string> Changed, List<string> Removed) Differences(SqliteConnection connection,
        SqliteTransaction? transaction, long beforeLayerId, long afterLayerId)
    {
        var before = Chain(connection, transaction, beforeLayerId);
        var after = Chain(connection, transaction, afterLayerId);
        var stacked = after.Count >= before.Count && after.GetRange(0, before.Count).SequenceEqual(before);
        var now = Winners(connection, transaction,
            stacked ? after.GetRange(before.Count, after.Count - before.Count) : after, null).ToList();
        var held = Winners(connection, transaction, before, stacked ? [.. now.Select(row => row.Word)] : null)
            .ToDictionary(row => row.Word, StringComparer.Ordinal);
        var judged = new Dictionary<long, string>();
        foreach (var (id, json) in Entries(connection, transaction,
            "SELECT JudgementId, JudgementJson FROM Judgements WHERE JudgementId IN",
            held.Values.Concat(now).Select(row => row.JudgementId)))
        {
            var judgement = Deserialize<Judgement>(json, ParseMorphEvidence.JsonOptions);
            judged[id] = Serialize(new Judgement { Correctness = judgement.Correctness, Standing = judgement.Standing },
                ParseMorphEvidence.JsonOptions);
        }

        // Attempts and occurrences follow from the run and the word list, not from the word's result.
        static string Result(string? json) => json is null ? "{}" : Serialize(
            Deserialize<Extra>(json, ParseMorphEvidence.StoredJsonOptions) with
            {
                Attempts = null, EvidenceAttempts = null, Occurrences = null,
            }, ParseMorphEvidence.StoredJsonOptions);

        var changed = now.Where(row => !held.TryGetValue(row.Word, out var old) || old.Ending != row.Ending ||
                !old.Readings.AsSpan().SequenceEqual(row.Readings) || judged[old.JudgementId] != judged[row.JudgementId] ||
                (old.ExtraJson != row.ExtraJson && Result(old.ExtraJson) != Result(row.ExtraJson)))
            .Select(row => row.Word).ToList();
        if (stacked) return (changed, []);
        var kept = now.Select(row => row.Word).ToHashSet(StringComparer.Ordinal);
        return (changed, [.. held.Keys.Where(word => !kept.Contains(word))]);
    }

    /// <summary>How many words a chain holds.</summary>
    public static long Count(SqliteConnection connection, SqliteTransaction? transaction, long layerId)
    {
        using var command = Command(connection, transaction,
            "SELECT COUNT(DISTINCT Word) FROM WordResults WHERE LayerId IN (SELECT value FROM json_each($chain));");
        command.Parameters.AddWithValue("$chain", JsonSerializer.Serialize(Chain(connection, transaction, layerId)));
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// Deletes every layer no Assessment's chain holds, newest first, and the dictionaries once no word is left.
    /// </summary>
    public static void DeleteUnused(SqliteConnection connection, SqliteTransaction transaction)
    {
        while (true)
        {
            var leaves = new List<long>();
            using (var command = Command(connection, transaction, """
                SELECT LayerId FROM ResultLayers AS l
                WHERE NOT EXISTS (SELECT 1 FROM Assessments a WHERE a.LayerId = l.LayerId)
                  AND NOT EXISTS (SELECT 1 FROM ResultLayers c WHERE c.BaseLayerId = l.LayerId);
                """))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) leaves.Add(reader.GetInt64(0));
            if (leaves.Count == 0) break;
            foreach (var leaf in leaves) DeleteLeaf(connection, transaction, leaf);
        }

        using var clear = Command(connection, transaction, """
            DELETE FROM Morphs WHERE NOT EXISTS (SELECT 1 FROM ResultLayers);
            DELETE FROM Judgements WHERE NOT EXISTS (SELECT 1 FROM ResultLayers);
            """);
        clear.ExecuteNonQuery();
    }

    /// <summary>The words of a chain.</summary>
    /// <param name="words">
    /// The words wanted, answered in this order, skipping repeats and words the chain does not hold. Null reads every
    /// word, in the order the oldest layer wrote them, then each later layer's new words in its own order.
    /// </param>
    /// <param name="layerOrder">Answers the wanted words in the order of a whole read instead.</param>
    public static List<AssessedWord> Read(SqliteConnection connection, SqliteTransaction? transaction, long layerId,
        IReadOnlyList<string>? words = null, bool layerOrder = false) =>
        [.. ReadBatches(connection, transaction, layerId, words, layerOrder: layerOrder).SelectMany(batch => batch)];

    /// <summary>
    /// The words <see cref="Read"/> gives, <paramref name="batchSize"/> at a time, so that a whole corpus is never held
    /// as objects at once. A morph is decoded once for all batches.
    /// </summary>
    public static IEnumerable<IReadOnlyList<AssessedWord>> ReadBatches(SqliteConnection connection,
        SqliteTransaction? transaction, long layerId, IReadOnlyList<string>? words = null, int batchSize = 1000,
        bool layerOrder = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        // The rows are read before the first batch, so a later write does not change what follows.
        var rows = Winners(connection, transaction, Chain(connection, transaction, layerId), words, layerOrder).ToArray();
        var decoder = new Decoder(connection, transaction);
        for (var start = 0; start < rows.Length; start += batchSize)
        {
            var count = Math.Min(batchSize, rows.Length - start);
            var batch = decoder.Decode(new ArraySegment<Row>(rows, start, count));
            Array.Clear(rows, start, count);
            yield return batch;
        }
    }

    /// <summary>The word as the newest layer of the chain that holds it has it, or null.</summary>
    public static AssessedWord? Find(SqliteConnection connection, SqliteTransaction? transaction, long layerId,
        string word) =>
        Read(connection, transaction, layerId, [word]).SingleOrDefault();

    /// <summary>What a chain's rows alone say of its words, in the order of <see cref="Read"/>.</summary>
    public static List<LayerFacts> Facts(SqliteConnection connection, SqliteTransaction? transaction, long layerId,
        IReadOnlyList<string>? words = null)
    {
        var rows = Winners(connection, transaction, Chain(connection, transaction, layerId), words);
        var corrected = CorrectnessJudgements(connection, transaction);
        return [.. rows.Select(row => FactsOf(row, corrected))];
    }

    /// <summary>
    /// The words whose ending or counted readings differ between two layers, ordered by word. Only the layers the two
    /// chains do not share are scanned; a word one of them lacks is looked up in the shared ones.
    /// </summary>
    public static List<WordChange> Compare(SqliteConnection connection, SqliteTransaction? transaction,
        long beforeLayerId, long afterLayerId)
    {
        var before = Chain(connection, transaction, beforeLayerId);
        var after = Chain(connection, transaction, afterLayerId);
        var shared = 0;
        while (shared < before.Count && shared < after.Count && before[shared] == after[shared]) shared++;
        var common = before.GetRange(0, shared);

        Dictionary<string, Row> Own(List<long> chain) =>
            Winners(connection, transaction, chain.GetRange(shared, chain.Count - shared), null)
                .ToDictionary(row => row.Word, StringComparer.Ordinal);
        var ownBefore = Own(before);
        var ownAfter = Own(after);
        var missing = ownBefore.Keys.Where(word => !ownAfter.ContainsKey(word))
            .Concat(ownAfter.Keys.Where(word => !ownBefore.ContainsKey(word))).ToList();
        var inherited = common.Count == 0 || missing.Count == 0 ? []
            : Winners(connection, transaction, common, missing).ToDictionary(row => row.Word, StringComparer.Ordinal);
        var corrected = CorrectnessJudgements(connection, transaction);

        var changes = new List<WordChange>();
        foreach (var word in ownBefore.Keys.Union(ownAfter.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var old = ownBefore.GetValueOrDefault(word) ?? inherited.GetValueOrDefault(word);
            var now = ownAfter.GetValueOrDefault(word) ?? inherited.GetValueOrDefault(word);
            if (old is not null && now is not null && old.Ending == now.Ending &&
                old.Readings.AsSpan().SequenceEqual(now.Readings)) continue;
            var oldFacts = old is null ? null : FactsOf(old, corrected);
            var nowFacts = now is null ? null : FactsOf(now, corrected);
            // The same readings in another order are no change.
            if (oldFacts is not null && nowFacts is not null && old!.Ending == now!.Ending &&
                oldFacts.StoredReadings == nowFacts.StoredReadings && oldFacts.ReadingSet is not null &&
                oldFacts.ReadingSet == nowFacts.ReadingSet) continue;
            changes.Add(new WordChange(word, oldFacts, nowFacts, SharesReading(old?.Readings, now?.Readings)));
        }

        return changes;
    }

    /// <summary>The parser work and elapsed time of the chain's words that have both above zero.</summary>
    public static (decimal ParserWork, decimal ElapsedMs) Totals(SqliteConnection connection,
        SqliteTransaction? transaction, long layerId, IReadOnlyList<string>? words = null)
    {
        var chain = Chain(connection, transaction, layerId);
        // Layer ids rise along a chain, so a higher one is newer. Work is summed in halves: SUM fails beyond 64 bits.
        using var command = Command(connection, transaction, """
            SELECT SUM(ParserWork >> 32), SUM(ParserWork & 4294967295), SUM(ElapsedMs)
            FROM WordResults AS r
            WHERE r.LayerId IN (SELECT value FROM json_each($chain)) AND r.ElapsedMs > 0 AND r.ParserWork > 0
            """ + (chain.Count == 1 ? "" : """

              AND NOT EXISTS (SELECT 1 FROM json_each($chain) AS c CROSS JOIN WordResults AS n
                  ON n.LayerId = c.value AND n.Word = r.Word WHERE c.value > r.LayerId)
            """) + (words is null ? "" : " AND r.Word IN (SELECT value FROM json_each($words))"));
        command.Parameters.AddWithValue("$chain", JsonSerializer.Serialize(chain));
        if (words is not null) command.Parameters.AddWithValue("$words", JsonSerializer.Serialize(words));
        using var reader = command.ExecuteReader();
        reader.Read();
        return reader.IsDBNull(2) ? default
            : (reader.GetInt64(0) * 4294967296m + reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>Deletes a layer no other layer stands on. Dictionary rows it used are kept.</summary>
    /// <exception cref="InvalidOperationException">Another layer has this one as its base.</exception>
    public static void DeleteLeaf(SqliteConnection connection, SqliteTransaction transaction, long layerId)
    {
        using (var child = Command(connection, transaction,
            "SELECT 1 FROM ResultLayers WHERE BaseLayerId = $layer LIMIT 1;"))
        {
            child.Parameters.AddWithValue("$layer", layerId);
            if (child.ExecuteScalar() is not null)
                throw new InvalidOperationException($"Layer {layerId} is the base of another layer.");
        }

        using var delete = Command(connection, transaction, """
            DELETE FROM WordResults WHERE LayerId = $layer;
            DELETE FROM ResultLayers WHERE LayerId = $layer;
            """);
        delete.Parameters.AddWithValue("$layer", layerId);
        delete.ExecuteNonQuery();
    }

    // Oldest base first.
    private static List<long> Chain(SqliteConnection connection, SqliteTransaction? transaction, long layerId)
    {
        using var command = Command(connection, transaction,
            "SELECT BaseLayerId FROM ResultLayers WHERE LayerId = $layer;");
        var parameter = command.Parameters.Add("$layer", SqliteType.Integer);
        var chain = new List<long>();
        long? current = layerId;
        while (current is { } id)
        {
            parameter.Value = id;
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new InvalidDataException($"Word layer {id} is missing.");
            chain.Add(id);
            current = reader.IsDBNull(0) ? null : reader.GetInt64(0);
            if (current >= id) throw new InvalidDataException($"Word layer {id} does not stand on an older layer.");
        }

        chain.Reverse();
        return chain;
    }

    private sealed record Row(string Word, int Ordinal, int Ending, int? ElapsedMs, long? ParserWork,
        byte[]? Readings, long JudgementId, string? ExtraJson, string? LowercaseOf);

    private static IEnumerable<Row> Winners(SqliteConnection connection, SqliteTransaction? transaction,
        List<long> chain, IReadOnlyList<string>? words, bool layerOrder = false)
    {
        using var command = Command(connection, transaction, """
            SELECT Word, Ordinal, Ending, ElapsedMs, ParserWork, Readings, JudgementId, ExtraJson,
                   json_extract(ExtraJson, '$.lowercaseOf')
            FROM WordResults WHERE LayerId = $layer
            """ + (words is null ? ";" : " AND Word IN (SELECT value FROM json_each($words));"));
        var layer = command.Parameters.Add("$layer", SqliteType.Integer);
        if (words is not null) command.Parameters.AddWithValue("$words", JsonSerializer.Serialize(words));

        // A later layer's row replaces the earlier one without moving it.
        var winners = new Dictionary<string, Row>(StringComparer.Ordinal);
        foreach (var id in chain)
        {
            layer.Value = id;
            var rows = new List<Row>();
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    rows.Add(new Row(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2),
                        reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetInt64(4),
                        reader.IsDBNull(5) ? null : (byte[])reader[5], reader.GetInt64(6),
                        reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8)));
            rows.Sort(static (a, b) => a.Ordinal.CompareTo(b.Ordinal));
            foreach (var row in rows) winners[row.Word] = row;
        }

        if (words is null || layerOrder) return winners.Values;
        var ordered = new List<Row>(winners.Count);
        foreach (var word in words)
            if (winners.Remove(word, out var row)) ordered.Add(row);
        return ordered;
    }

    private static HashSet<long> CorrectnessJudgements(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction,
            "SELECT JudgementId FROM Judgements WHERE json_extract(JudgementJson, '$.correctness') IS NOT NULL;");
        using var reader = command.ExecuteReader();
        var ids = new HashSet<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    private static LayerFacts FactsOf(Row row, HashSet<long> corrected)
    {
        var outcome = row.Ending & OutcomeMask;
        if (outcome >= Outcomes.Length) throw new InvalidDataException($"Unknown stored outcome {outcome}.");
        var stored = 0;
        var counted = new List<(int Start, int Length)>();
        var identified = true;
        if (row.Readings is { } bytes)
            foreach (var (start, length, flags) in Spans(bytes))
            {
                stored++;
                if ((flags & NotCounted) != 0) continue;
                counted.Add((start, length));
                if ((flags & Unidentified) != 0) identified = false;
            }

        return new LayerFacts(row.Word, Outcomes[outcome], row.ElapsedMs, row.ParserWork,
            (row.Ending & Incomplete) != 0, (row.Ending & Capped) != 0, (row.Ending & TimedOut) != 0,
            (row.Ending & InvalidShape) != 0, (row.Ending & Unfinished) != 0, row.LowercaseOf,
            corrected.Contains(row.JudgementId), stored, counted.Count,
            identified ? SetOf(row.Readings, counted) : null);
    }

    // A hash of the counted readings' bytes, in byte order so that the parser's order does not matter.
    private static UInt128 SetOf(byte[]? bytes, List<(int Start, int Length)> readings)
    {
        ReadOnlySpan<byte> all = bytes;
        if (readings.Count > 1)
        {
            readings.Sort((a, b) => bytes.AsSpan(a.Start, a.Length).SequenceCompareTo(bytes.AsSpan(b.Start, b.Length)));
            var ordered = new byte[readings.Sum(reading => reading.Length)];
            var at = 0;
            foreach (var (start, length) in readings)
            {
                bytes.AsSpan(start, length).CopyTo(ordered.AsSpan(at));
                at += length;
            }

            all = ordered;
        }
        else
        {
            all = readings.Count == 0 ? [] : all.Slice(readings[0].Start, readings[0].Length);
        }

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(all, hash);
        return BinaryPrimitives.ReadUInt128LittleEndian(hash);
    }

    private static bool SharesReading(byte[]? before, byte[]? after)
    {
        if (before is null || after is null) return false;
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (start, length, flags) in Spans(before))
            if ((flags & NotCounted) == 0) held.Add(Convert.ToBase64String(before, start, length));
        foreach (var (start, length, flags) in Spans(after))
            if ((flags & NotCounted) == 0 && held.Contains(Convert.ToBase64String(after, start, length))) return true;
        return false;
    }

    // Where each reading lies in a readings blob, with its flags.
    private static List<(int Start, int Length, int Flags)> Spans(byte[] bytes)
    {
        var at = 0;
        var count = Count(bytes, ref at);
        var spans = new List<(int, int, int)>(count);
        for (var i = 0; i < count; i++)
        {
            var start = at;
            var flags = (int)Next(bytes, ref at);
            for (var left = Count(bytes, ref at); left > 0; left--) Next(bytes, ref at);
            spans.Add((start, at - start, flags));
        }

        return at == bytes.Length ? spans : throw new InvalidDataException("Stored readings have extra bytes.");
    }

    // Decodes rows of one store, keeping each morph and judgement it has decoded.
    private sealed class Decoder(SqliteConnection connection, SqliteTransaction? transaction)
    {
        private readonly Dictionary<long, string> _morphJson = [];
        private readonly Dictionary<long, Morph> _morphs = [];
        private readonly Dictionary<long, Judgement> _judgements = [];

        private Morph MorphAt(long id)
        {
            if (_morphs.TryGetValue(id, out var morph)) return morph;
            var entry = Deserialize<MorphEntry>(Stored(_morphJson, id), EntryJson);
            return _morphs[id] = new Morph(entry.ToParseMorph(), entry.Signature?.ToMorpheme(), entry.Acceptance);
        }

        public List<AssessedWord> Decode(IReadOnlyList<Row> list)
        {
            var readings = list.Select(row => row.Readings is null ? [] : DecodeReadings(row.Readings)).ToList();
            var morphIds = readings.SelectMany(word => word).SelectMany(reading => reading.MorphIds)
                .Where(id => !_morphJson.ContainsKey(id)).ToList();
            foreach (var (id, json) in Entries(connection, transaction,
                "SELECT MorphId, MorphJson FROM Morphs WHERE MorphId IN", morphIds)) _morphJson[id] = json;
            foreach (var (id, json) in Entries(connection, transaction,
                "SELECT JudgementId, JudgementJson FROM Judgements WHERE JudgementId IN",
                list.Select(row => row.JudgementId).Where(id => !_judgements.ContainsKey(id))))
                _judgements[id] = Deserialize<Judgement>(json, ParseMorphEvidence.JsonOptions);
            // Kept for one batch only: most readings belong to one word.
            var signatures = new Dictionary<string, ReadingSignature>(StringComparer.Ordinal);

            ParseAnalysis Analysis(Reading reading)
            {
                if ((reading.Flags & Whole) != 0)
                    return Deserialize<ParseAnalysis>(Stored(_morphJson, reading.MorphIds[0]),
                        ParseMorphEvidence.StoredJsonOptions);
                var morphs = reading.MorphIds.Select(MorphAt).ToArray();
                ReadingSignature? signature = null;
                if ((reading.Flags & WithSignature) != 0)
                {
                    var key = string.Join(',', reading.MorphIds);
                    if (!signatures.TryGetValue(key, out signature))
                        signatures[key] = signature = new ReadingSignature([.. morphs.Select(morph => morph.Signature!)]);
                }

                return new ParseAnalysis([.. morphs.Select(morph => morph.Parse)])
                {
                    Signature = signature,
                    MorphemeAcceptance = (reading.Flags & WithAcceptance) == 0 ? null
                        : [.. morphs.Select(morph => morph.Acceptance!.Value)],
                };
            }

            var words = new List<AssessedWord>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                var row = list[i];
                var extra = row.ExtraJson is null ? new Extra() : Deserialize<Extra>(row.ExtraJson, ParseMorphEvidence.StoredJsonOptions);
                var outcome = row.Ending & OutcomeMask;
                if (outcome >= Outcomes.Length) throw new InvalidDataException($"Unknown stored outcome {outcome}.");
                var evidence = extra.Whole ?? ((row.Ending & HasEvidence) == 0 ? null
                    : new ParseWordEvidence(ParseMorphEvidence.Schema, 0, row.Word, 0, (row.Ending & Capped) != 0,
                        (row.Ending & TimedOut) != 0, (row.Ending & InvalidShape) != 0,
                        [.. readings[i].Select(Analysis)], extra.Unavailable ?? [])
                    {
                        SchemaVersion = ParseMorphEvidence.SchemaVersion,
                        Refusal = extra.Refusal,
                        Attempts = extra.EvidenceAttempts,
                    });
                if (!_judgements.TryGetValue(row.JudgementId, out var judgement))
                    throw new InvalidDataException($"Judgement {row.JudgementId} is missing.");
                words.Add(new AssessedWord(row.Word, Outcomes[outcome], [], row.ElapsedMs)
                {
                    Morphology = evidence,
                    ParserWork = row.ParserWork,
                    IsIncomplete = (row.Ending & Incomplete) != 0,
                    Attempts = extra.Attempts,
                    OccurrenceCount = extra.Occurrences,
                    LowercaseOf = extra.LowercaseOf,
                    Correctness = judgement.Correctness,
                    ReadingGrades = judgement.Grades,
                    AnalysisComparison = judgement.Comparison,
                    ProjectStanding = judgement.Standing,
                    MissedApprovedCount = judgement.MissedCount,
                    MissedApproved = judgement.Missed,
                });
            }

            return words;
        }
    }

    private sealed record Morph(ParseMorph Parse, ReadingMorpheme? Signature, ReadingAcceptance? Acceptance);

    private static (int Ending, List<Reading>? Readings, string? ExtraJson) Encode(AssessedWord word, Interned morphs)
    {
        if (word.Analyses.Count != 0)
            throw new ArgumentException($"Stored words hold no parsed analyses: '{word.Word}'.", nameof(word));
        var ending = Array.IndexOf(Outcomes, word.Outcome);
        if (ending < 0) throw new ArgumentException($"Unknown outcome '{word.Outcome}'.", nameof(word));
        if (word.IsIncomplete) ending |= Incomplete;
        if (!TrialReviewEvidence.IsWordComplete(word)) ending |= Unfinished;

        // Elapsed time and batch position belong to the run, not to the evidence.
        var evidence = AssessmentRepository.CanonicalizeMorphology(word.Morphology);
        var derivable = evidence is null || (evidence.Schema == ParseMorphEvidence.Schema &&
            evidence.SchemaVersion == ParseMorphEvidence.SchemaVersion && evidence.Word == word.Word &&
            evidence.ElapsedMs == 0);
        List<Reading>? readings = null;
        if (evidence is not null)
        {
            ending |= HasEvidence;
            if (evidence.Capped) ending |= Capped;
            if (evidence.TimedOut) ending |= TimedOut;
            if (evidence.InvalidShape) ending |= InvalidShape;
            if (derivable && evidence.Analyses.Count > 0)
                readings = [.. evidence.Analyses.Select(analysis => ToReading(analysis, morphs))];
        }

        var extra = new Extra
        {
            Attempts = word.Attempts,
            Occurrences = word.OccurrenceCount,
            LowercaseOf = word.LowercaseOf,
            EvidenceAttempts = derivable ? evidence?.Attempts : null,
            Unavailable = derivable && evidence?.Unavailable is { Count: > 0 } unavailable ? unavailable : null,
            Refusal = derivable ? evidence?.Refusal : null,
            Whole = derivable ? null : evidence,
        };
        var json = Serialize(extra, ParseMorphEvidence.StoredJsonOptions);
        return (ending, readings, json == "{}" ? null : json);
    }

    private static Reading ToReading(ParseAnalysis analysis, Interned morphs)
    {
        var counts = TrialReviewEvidence.Classify(analysis, out _) switch
        {
            TrialReviewEvidence.ReadingIdentity.Ignored => NotCounted,
            TrialReviewEvidence.ReadingIdentity.Unidentified => Unidentified,
            _ => 0,
        };
        var signature = analysis.Signature?.Morphemes;
        var acceptance = analysis.MorphemeAcceptance;
        var count = analysis.Morphs.Count;
        // A reading whose lists do not run in step with its morphs is kept as it is.
        if (count == 0 || (signature is { } s && s.Length != count) || (acceptance is not null && acceptance.Count != count))
            return new Reading(Whole | counts, [morphs.Id(Serialize(analysis, ParseMorphEvidence.StoredJsonOptions))]);
        var ids = new long[count];
        for (var i = 0; i < count; i++)
        {
            var entry = MorphEntry.Of(analysis.Morphs[i], signature?[i], acceptance?[i]);
            ids[i] = morphs.Id(Serialize(entry, EntryJson));
        }

        return new Reading(counts | (signature is null ? 0 : WithSignature) | (acceptance is null ? 0 : WithAcceptance), ids);
    }

    internal readonly record struct Reading(int Flags, long[] MorphIds);

    // Unsigned LEB128: the reading count, then per reading its flags, morph count and morph ids.
    private static byte[] EncodeReadings(List<Reading> readings)
    {
        var bytes = new MemoryStream();
        void Put(ulong value)
        {
            for (; value >= 0x80; value >>= 7) bytes.WriteByte((byte)(value | 0x80));
            bytes.WriteByte((byte)value);
        }

        Put((ulong)readings.Count);
        foreach (var reading in readings)
        {
            Put((ulong)reading.Flags);
            Put((ulong)reading.MorphIds.Length);
            foreach (var id in reading.MorphIds) Put((ulong)id);
        }

        return bytes.ToArray();
    }

    private static long Next(byte[] bytes, ref int at)
    {
        long value = 0;
        for (var shift = 0; shift < 63; shift += 7)
        {
            if (at >= bytes.Length) break;
            var part = bytes[at++];
            value |= (long)(part & 0x7F) << shift;
            if (part < 0x80) return value;
        }

        throw new InvalidDataException("Stored readings are cut short.");
    }

    private static int Count(byte[] bytes, ref int at) => Next(bytes, ref at) is var count && count <= bytes.Length
        ? (int)count : throw new InvalidDataException("Stored readings are cut short.");

    private static List<Reading> DecodeReadings(byte[] bytes) =>
        [.. Spans(bytes).Select(span =>
        {
            var at = span.Start;
            var flags = (int)Next(bytes, ref at);
            var ids = new long[Count(bytes, ref at)];
            for (var i = 0; i < ids.Length; i++) ids[i] = Next(bytes, ref at);
            return new Reading(flags, ids);
        })];

    private static Dictionary<long, string> Entries(SqliteConnection connection, SqliteTransaction? transaction,
        string select, IEnumerable<long> ids)
    {
        using var command = Command(connection, transaction, select + " (SELECT value FROM json_each($ids));");
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids.Distinct()));
        var entries = new Dictionary<long, string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) entries[reader.GetInt64(0)] = reader.GetString(1);
        return entries;
    }

    private static string Stored(Dictionary<long, string> entries, long id) =>
        entries.TryGetValue(id, out var json) ? json : throw new InvalidDataException($"Morph {id} is missing.");

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static string Serialize<T>(T value, JsonSerializerOptions options) => JsonSerializer.Serialize(value, options);

    private static T Deserialize<T>(string json, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<T>(json, options) ?? throw new InvalidDataException("A stored word value is null.");

    private sealed class Interned
    {
        private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);

        public List<string> Values { get; } = [];

        public int Id(string json)
        {
            if (_ids.TryGetValue(json, out var id)) return id;
            Values.Add(json);
            return _ids[json] = Values.Count - 1;
        }
    }

    /// <summary>A layer sorted and encoded, its morphs and judgements not yet numbered.</summary>
    public sealed class PreparedLayer
    {
        internal PreparedLayer(PreparedRow[] rows, List<string> morphs, List<string> judgements) =>
            (Rows, Morphs, Judgements) = (rows, morphs, judgements);

        internal PreparedRow[] Rows { get; }
        internal List<string> Morphs { get; }
        internal List<string> Judgements { get; }
    }

    // MorphIds and Judgement are positions in the layer's own lists.
    internal sealed record PreparedRow(string Word, int Ordinal, int Ending, int? ElapsedMs, long? ParserWork,
        byte[]? Readings, int Judgement, string? ExtraJson);

    // A dictionary table: equal text has one number. It is loaded whole, so the table needs no unique index.
    private sealed class Numbering
    {
        private readonly Dictionary<string, long> _ids = new(StringComparer.Ordinal);
        private readonly SqliteCommand _insert;
        private long _last;

        public Numbering(SqliteConnection connection, SqliteTransaction transaction, string table, string id, string json)
        {
            using (var load = Command(connection, transaction, $"SELECT {id}, {json} FROM {table};"))
            using (var reader = load.ExecuteReader())
                while (reader.Read())
                {
                    _ids[reader.GetString(1)] = reader.GetInt64(0);
                    _last = Math.Max(_last, reader.GetInt64(0));
                }
            _insert = Command(connection, transaction, $"INSERT INTO {table} ({id}, {json}) VALUES ($id, $json);");
            _insert.Parameters.Add("$id", SqliteType.Integer);
            _insert.Parameters.Add("$json", SqliteType.Text);
        }

        public long Id(string json)
        {
            if (_ids.TryGetValue(json, out var id)) return id;
            id = ++_last;
            _insert.Parameters["$id"].Value = id;
            _insert.Parameters["$json"].Value = json;
            _insert.ExecuteNonQuery();
            return _ids[json] = id;
        }
    }

    private sealed record Judgement
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WordCorrectness? Correctness { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Grades { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WordAnalysisComparison? Comparison { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Standing { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MissedCount { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<ParserReading>? Missed { get; init; }

        public static Judgement Of(AssessedWord word) => new()
        {
            Correctness = word.Correctness, Grades = word.ReadingGrades, Comparison = word.AnalysisComparison,
            Standing = word.ProjectStanding, MissedCount = word.MissedApprovedCount, Missed = word.MissedApproved,
        };
    }

    // What few words have.
    private sealed record Extra
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Attempts { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Occurrences { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LowercaseOf { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? EvidenceAttempts { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Unavailable { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ParserRefusal? Refusal { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ParseWordEvidence? Whole { get; init; }
    }

    // A reading's signature morpheme without its nulls and empty lists.
    private sealed record SignatureEntry
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? EntryId { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SenseId { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? SenseCandidates { get; init; }
        public ReadingSenseStatus SenseStatus { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? MsaId { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AllomorphId { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? InflectionTypeId { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsStem { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReadingDerivation? Derivation { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReadingFeatureValue[]? FeatureValues { get; init; }

        public static SignatureEntry Of(ReadingMorpheme morpheme) => new()
        {
            EntryId = morpheme.EntryId, SenseId = morpheme.SenseId,
            SenseCandidates = morpheme.SenseCandidates.IsEmpty ? null : [.. morpheme.SenseCandidates],
            SenseStatus = morpheme.SenseStatus, MsaId = morpheme.MsaId, AllomorphId = morpheme.AllomorphId,
            InflectionTypeId = morpheme.InflectionTypeId, IsStem = morpheme.IsStem, Derivation = morpheme.Derivation,
            FeatureValues = morpheme.FeatureValues.IsEmpty ? null : [.. morpheme.FeatureValues],
        };

        public ReadingMorpheme ToMorpheme() => new(EntryId, SenseId, [.. SenseCandidates ?? []], SenseStatus, MsaId,
            AllomorphId, InflectionTypeId, IsStem, Derivation, [.. FeatureValues ?? []]);
    }

    // The parser's ids of a morph, kept only where the signature's ids do not give them.
    private sealed record ParserIds
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Form { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Msa { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? InflType { get; init; }
    }

    private sealed record MorphEntry
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SignatureEntry? Signature { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReadingAcceptance? Acceptance { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? GuessedString { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ParserIds? Parser { get; init; }

        public static MorphEntry Of(ParseMorph morph, ReadingMorpheme? signature, ReadingAcceptance? acceptance)
        {
            var derived = signature is not null && morph.Form == Native(signature.AllomorphId) &&
                morph.Msa == Native(signature.MsaId) && morph.InflType == Native(signature.InflectionTypeId);
            return new MorphEntry
            {
                Signature = signature is null ? null : SignatureEntry.Of(signature),
                Acceptance = acceptance,
                GuessedString = morph.GuessedString,
                Parser = derived ? null : new ParserIds { Form = morph.Form, Msa = morph.Msa, InflType = morph.InflType },
            };
        }

        public ParseMorph ToParseMorph() => Parser is { } ids
            ? new ParseMorph(ids.Form, ids.Msa, ids.InflType, GuessedString)
            : new ParseMorph(Native(Signature!.AllomorphId), Native(Signature.MsaId),
                Native(Signature.InflectionTypeId), GuessedString);

        private static string? Native(string? id) =>
            id is null ? null : CanonicalId.Parse(id).ToGuid().ToString("D");
    }
}

/// <summary>What a stored word's row says without decoding its readings.</summary>
/// <param name="Unfinished">Whether the parse did not end with a full answer, so the word cannot be compared.</param>
/// <param name="StoredReadings">Every reading the parser gave.</param>
/// <param name="Readings">The readings a comparison counts: the guessed ones are left out.</param>
/// <param name="ReadingSet">
/// Equal for two words of one store when they hold the same counted readings, in any order. Null when a counted
/// reading has no identity.
/// </param>
internal sealed record LayerFacts(string Word, string Outcome, int? ElapsedMs, long? ParserWork, bool IsIncomplete,
    bool Capped, bool TimedOut, bool InvalidShape, bool Unfinished, string? LowercaseOf, bool HasCorrectness,
    int StoredReadings, int Readings, UInt128? ReadingSet);

/// <summary>
/// A word two layers hold differently, with the classes of <c>ReadingDeltaBuilder</c> that its counts decide. Doubled
/// is any rise from at least one reading. Senses that only changed, merged entries and known non-words need the readings.
/// </summary>
internal sealed record WordChange(string Word, LayerFacts? Before, LayerFacts? After, bool SharesReading)
{
    /// <summary>Whether both sides finished and every counted reading has an identity.</summary>
    public bool Measured => Before is { Unfinished: false, ReadingSet: not null } &&
        After is { Unfinished: false, ReadingSet: not null };

    public bool Unfinished => !Measured;
    public bool Lost => Measured && Before!.Readings > 0 && After!.Readings == 0;
    public bool Gained => Measured && Before!.Readings == 0 && After!.Readings > 0;
    public bool Doubled => Measured && Before!.Readings > 0 && After!.Readings > Before.Readings;
    public bool Changed => Measured && Before!.Readings > 0 && After!.Readings > 0 && !SharesReading;
}
