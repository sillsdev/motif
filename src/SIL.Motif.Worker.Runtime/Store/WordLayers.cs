using System.Globalization;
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
/// belong to an Assessment is for the caller's word list to say. A layer that <see cref="Append"/> writes over a base
/// holds rows only for the words whose result differs, and the time of every word of its list: a word it inherits reads
/// with its result, that time, and none of what the base's run judged beyond correctness and standing. The parser's raw signature is not stored, and a word
/// with <see cref="AssessedWord.Analyses"/> is refused. Every call works inside the caller's transaction.
/// </remarks>
internal static class WordLayers
{
    private const int OutcomeMask = 7;
    private const int Incomplete = 8, Capped = 16, TimedOut = 32, InvalidShape = 64, HasEvidence = 128, Unfinished = 256, Screened = 512;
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
            var (ending, readings, extra, _) = Encode(word, morphs);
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
            prepared.Rows.Select(Numbered(connection, transaction, prepared)), prepared);

    /// <summary>
    /// Stores a whole word list over <paramref name="baseLayerId"/>: only the words whose result differs from the base's,
    /// when the list holds every word of the base in the base's order, and otherwise all of them as a layer with no base.
    /// Either way <see cref="Read"/> of the new layer gives back exactly the list. With
    /// <paramref name="newWordsMayReadLast"/> the base's order is not asked for, and the list's other words read after it.
    /// </summary>
    /// <returns>The new layer's id, and whether the list holds every word of the base.</returns>
    /// <exception cref="ArgumentException">A word is listed twice.</exception>
    public static (long LayerId, bool CoversBase) Append(SqliteConnection connection, SqliteTransaction transaction,
        long baseLayerId, PreparedLayer prepared, bool newWordsMayReadLast = false)
    {
        var numbered = Numbered(connection, transaction, prepared);
        var order = WordOrder(connection, transaction, Chain(connection, transaction, baseLayerId));
        var listed = new string[prepared.Rows.Length];
        foreach (var row in prepared.Rows) listed[row.Ordinal] = row.Word;
        var held = order.ToHashSet(StringComparer.Ordinal);
        var covered = listed.Count(held.Contains);
        var covers = covered == held.Count;
        // A read gives the base's words first, in its order, and then the layer's new ones.
        if (!covers || !newWordsMayReadLast && !listed.Take(covered).SequenceEqual(order, StringComparer.Ordinal))
            return (InsertRows(connection, transaction, null, prepared.Rows.Select(numbered), prepared), covers);

        return (InsertRows(connection, transaction, baseLayerId,
            Differing(connection, transaction, baseLayerId, prepared.Rows.Select(numbered)), prepared), true);
    }

    // The words whose result the base does not already give. The base's rows are read a batch at a time.
    private static IEnumerable<Row> Differing(SqliteConnection connection, SqliteTransaction transaction,
        long baseLayerId, IEnumerable<Row> rows)
    {
        var chain = Chain(connection, transaction, baseLayerId);
        foreach (var batch in rows.Chunk(1000))
        {
            var held = Winners(connection, transaction, chain, [.. batch.Select(row => row.Word)])
                .ToDictionary(row => row.Word, StringComparer.Ordinal);
            var judged = Entries(connection, transaction,
                "SELECT JudgementId, JudgementJson FROM Judgements WHERE JudgementId IN",
                held.Values.Concat(batch).Select(row => row.JudgementId));
            foreach (var row in batch)
                if (!held.TryGetValue(row.Word, out var old) || old.Ending != row.Ending ||
                    old.ParserWork != row.ParserWork || !old.Readings.AsSpan().SequenceEqual(row.Readings) ||
                    Inherited(judged[old.JudgementId]) != judged[row.JudgementId] ||
                    InheritedExtra(old.ExtraJson) != row.ExtraJson)
                    yield return row;
        }
    }

    // What a later run that gave the same result says of the word, as judgement and extra text.
    private static string Inherited(string judgement) => Serialize(
        Deserialize<Judgement>(judgement, ParseMorphEvidence.JsonOptions).Inherited(), ParseMorphEvidence.JsonOptions);

    private static string? InheritedExtra(string? extra)
    {
        if (extra is null) return null;
        var json = Serialize(
            Deserialize<Extra>(extra, ParseMorphEvidence.StoredJsonOptions) with { Occurrences = null },
            ParseMorphEvidence.StoredJsonOptions);
        return json == "{}" ? null : json;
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
        IEnumerable<Row> rows, PreparedLayer run)
    {
        long layerId;
        using (var insert = Command(connection, transaction,
            """
            INSERT INTO ResultLayers (BaseLayerId, ElapsedMs, UntimedWords, TimedElapsedMs, TimedParserWork)
            VALUES ($base, $elapsed, $untimed, $timed, $work) RETURNING LayerId;
            """))
        {
            var timed = run.Rows.Where(row => row.ElapsedMs > 0 && row.ParserWork > 0).ToList();
            insert.Parameters.AddWithValue("$base", (object?)baseLayerId ?? DBNull.Value);
            insert.Parameters.AddWithValue("$elapsed", run.Rows.Sum(row => (long)(row.ElapsedMs ?? 0)));
            insert.Parameters.AddWithValue("$untimed", run.Rows.Count(row => row.ElapsedMs is null));
            insert.Parameters.AddWithValue("$timed", timed.Sum(row => (long)row.ElapsedMs!.Value));
            insert.Parameters.AddWithValue("$work",
                timed.Sum(row => (decimal)row.ParserWork!.Value).ToString(CultureInfo.InvariantCulture));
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
            stacked ? after.GetRange(before.Count, after.Count - before.Count) : after, null, whole: !stacked).ToList();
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

        // Attempts and occurrences follow from the run and the word list, not from the word's result. Repeats are
        // part of it only where both layers recorded them.
        static bool SameResult(string? old, string? now)
        {
            static Extra Read(string? json) => (json is null ? new Extra()
                    : Deserialize<Extra>(json, ParseMorphEvidence.StoredJsonOptions)) with
                { Attempts = null, EvidenceAttempts = null, Occurrences = null };
            var (before, after) = (Read(old), Read(now));
            if (before.Repeats is null || after.Repeats is null)
                (before, after) = (before with { Repeats = null }, after with { Repeats = null });
            return Serialize(before, ParseMorphEvidence.StoredJsonOptions) ==
                Serialize(after, ParseMorphEvidence.StoredJsonOptions);
        }

        var changed = now.Where(row => !held.TryGetValue(row.Word, out var old) || old.Ending != row.Ending ||
                !old.Readings.AsSpan().SequenceEqual(row.Readings) || judged[old.JudgementId] != judged[row.JudgementId] ||
                (old.ExtraJson != row.ExtraJson && !SameResult(old.ExtraJson, row.ExtraJson)))
            .Select(row => row.Word).ToList();
        if (stacked) return (changed, []);
        var kept = now.Select(row => row.Word).ToHashSet(StringComparer.Ordinal);
        return (changed, [.. held.Keys.Where(word => !kept.Contains(word))]);
    }

    /// <summary>Every distinct word a chain holds, without reading endings, readings, extras, or judgements.</summary>
    public static List<string> AllWords(SqliteConnection connection, SqliteTransaction? transaction, long layerId)
    {
        var chain = Chain(connection, transaction, layerId);
        using var command = chain.Count == 1
            ? Command(connection, transaction, "SELECT Word FROM WordResults WHERE LayerId = $layer ORDER BY Ordinal;")
            : Command(connection, transaction, "SELECT DISTINCT Word FROM WordResults WHERE LayerId IN (SELECT value FROM json_each($chain));");
        if (chain.Count == 1)
            command.Parameters.AddWithValue("$layer", layerId);
        else
            command.Parameters.AddWithValue("$chain", JsonSerializer.Serialize(chain));
        var words = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) words.Add(reader.GetString(0));
        return words;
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

    /// <summary>What a chain's winning rows say for a word without decoding morphs, judgements, or full extra JSON.</summary>
    internal readonly record struct RawRow(
        string Word,
        long LayerId,
        int Ending,
        byte[]? Readings,
        string? LowercaseOf,
        bool HasWhole)
    {
        public bool IsComplete => (Ending & Unfinished) == 0;
        public bool HasMorphology => (Ending & HasEvidence) != 0;
        public bool IsInventoryRejected => (Ending & Unfinished) == 0 && (Ending & InvalidShape) != 0;
    }

    /// <summary>
    /// Reads the chain's winning raw rows for <paramref name="words"/> (or every word when null), without decoding
    /// morphs, judgements, or full extra JSON. Preserves the exact layer-chain precedence of <see cref="Read"/>.
    /// </summary>
    public static Dictionary<string, RawRow> ReadRaw(SqliteConnection connection, SqliteTransaction? transaction,
        long layerId, IReadOnlySet<string>? words = null)
    {
        if (words is { Count: 0 }) return new Dictionary<string, RawRow>(StringComparer.Ordinal);
        const int jsonEachLimit = 1024;
        var filterInSql = words is { Count: > 0 and < jsonEachLimit };
        using var command = Command(connection, transaction, """
            SELECT Word, Ending, Readings,
                   CASE WHEN ExtraJson IS NOT NULL THEN json_extract(ExtraJson, '$.lowercaseOf') END,
                   CASE WHEN Readings IS NULL AND ExtraJson IS NOT NULL AND json_extract(ExtraJson, '$.whole') IS NOT NULL THEN 1 ELSE 0 END
            FROM WordResults WHERE LayerId = $layer
            """ + (filterInSql ? " AND Word IN (SELECT value FROM json_each($words));" : ";"));
        var layer = command.Parameters.Add("$layer", SqliteType.Integer);
        if (filterInSql) command.Parameters.AddWithValue("$words", JsonSerializer.Serialize(words));

        var winners = new Dictionary<string, RawRow>(words is null ? 0 : Math.Min(words.Count, 1024), StringComparer.Ordinal);
        foreach (var id in Chain(connection, transaction, layerId))
        {
            layer.Value = id;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var word = reader.GetString(0);
                if (words is not null && !filterInSql && !words.Contains(word)) continue;
                winners[word] = new RawRow(
                    word,
                    id,
                    reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : (byte[])reader[2],
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt64(4) != 0);
            }
        }

        return winners;
    }

    /// <summary>Counts counted readings and detects any unidentified reading without decoding morphs or allocating.</summary>
    internal static (int Counted, bool HasUnidentified) InspectReadings(byte[]? bytes)
    {
        if (bytes is null) return (0, false);
        var at = 0;
        var count = Count(bytes, ref at);
        var counted = 0;
        var unidentified = false;
        for (var i = 0; i < count; i++)
        {
            var flags = (int)Next(bytes, ref at);
            for (var left = Count(bytes, ref at); left > 0; left--) Next(bytes, ref at);
            if ((flags & NotCounted) != 0) continue;
            counted++;
            if ((flags & Unidentified) != 0) unidentified = true;
        }

        return at == bytes.Length ? (counted, unidentified)
            : throw new InvalidDataException("Stored readings have extra bytes.");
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

    /// <summary>Every word in the chain carrying a <c>lowercaseOf</c> link, without loading readings or unchanged rows.</summary>
    public static Dictionary<string, string> LowercasePairs(SqliteConnection connection,
        SqliteTransaction? transaction, long layerId)
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        using var command = Command(connection, transaction, "");
        var layer = command.Parameters.Add("$layer", SqliteType.Integer);
        foreach (var id in Chain(connection, transaction, layerId))
        {
            layer.Value = id;
            if (pairs.Count > 0)
            {
                command.CommandText = """
                    SELECT Word, json_extract(ExtraJson, '$.lowercaseOf')
                    FROM WordResults
                    WHERE LayerId = $layer AND (json_extract(ExtraJson, '$.lowercaseOf') IS NOT NULL
                        OR Word IN (SELECT value FROM json_each($known)));
                    """;
                if (command.Parameters.Contains("$known"))
                    command.Parameters["$known"].Value = JsonSerializer.Serialize(pairs.Keys);
                else
                    command.Parameters.AddWithValue("$known", JsonSerializer.Serialize(pairs.Keys));
            }
            else
            {
                command.CommandText = """
                    SELECT Word, json_extract(ExtraJson, '$.lowercaseOf')
                    FROM WordResults
                    WHERE LayerId = $layer AND json_extract(ExtraJson, '$.lowercaseOf') IS NOT NULL;
                    """;
            }
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var word = reader.GetString(0);
                if (reader.IsDBNull(1)) pairs.Remove(word);
                else pairs[word] = reader.GetString(1);
            }
        }
        return pairs;
    }

    /// <summary>The subset of <paramref name="words"/> present anywhere in the chain, without decoding readings.</summary>
    public static HashSet<string> PresentWords(SqliteConnection connection, SqliteTransaction? transaction,
        long layerId, IReadOnlyCollection<string> words)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        if (words.Count == 0) return present;
        using var command = Command(connection, transaction, """
            SELECT DISTINCT Word FROM WordResults
            WHERE LayerId IN (SELECT value FROM json_each($chain))
              AND Word IN (SELECT value FROM json_each($words));
            """);
        command.Parameters.AddWithValue("$chain", JsonSerializer.Serialize(Chain(connection, transaction, layerId)));
        command.Parameters.AddWithValue("$words", JsonSerializer.Serialize(words));
        using var reader = command.ExecuteReader();
        while (reader.Read()) present.Add(reader.GetString(0));
        return present;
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
            Winners(connection, transaction, chain.GetRange(shared, chain.Count - shared), null, whole: shared == 0)
                .ToDictionary(row => row.Word, StringComparer.Ordinal);
        var ownBefore = Own(before);
        var ownAfter = Own(after);
        // A word only one side holds itself is what the other side inherits, read through its whole chain.
        Dictionary<string, Row> Inherits(List<long> chain, IEnumerable<string> words, Dictionary<string, Row> own)
        {
            var missing = words.Where(word => !own.ContainsKey(word)).ToList();
            return missing.Count == 0 ? [] : Winners(connection, transaction, chain, missing)
                .ToDictionary(row => row.Word, StringComparer.Ordinal);
        }
        var inheritedBefore = Inherits(before, ownAfter.Keys, ownBefore);
        var inheritedAfter = Inherits(after, ownBefore.Keys, ownAfter);
        var corrected = CorrectnessJudgements(connection, transaction);

        var changes = new List<WordChange>();
        foreach (var word in ownBefore.Keys.Union(ownAfter.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var old = ownBefore.GetValueOrDefault(word) ?? inheritedBefore.GetValueOrDefault(word);
            var now = ownAfter.GetValueOrDefault(word) ?? inheritedAfter.GetValueOrDefault(word);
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

    /// <summary>The parser work and elapsed time of the words that had both above zero, over the whole run.</summary>
    public static (decimal ParserWork, decimal ElapsedMs) Totals(SqliteConnection connection,
        SqliteTransaction? transaction, long layerId)
    {
        using var command = Command(connection, transaction,
            "SELECT TimedParserWork, TimedElapsedMs FROM ResultLayers WHERE LayerId = $layer;");
        command.Parameters.AddWithValue("$layer", layerId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException($"Layer {layerId} does not exist.");
        return (decimal.Parse(reader.GetString(0), CultureInfo.InvariantCulture), reader.GetInt64(1));
    }

    /// <summary>
    /// The mean elapsed milliseconds per word for the whole chain, matching <c>AffectedSubject.Estimate</c>:
    /// when a delta inherits any base word (whose time is not kept), divides the layer's complete run total
    /// by the chain's distinct word count (or null when any word was untimed); otherwise averages every word
    /// whose elapsed time is above zero, whether or not it has parser work.
    /// </summary>
    public static decimal? MeanElapsedMs(SqliteConnection connection, SqliteTransaction? transaction, long layerId)
    {
        var chain = Chain(connection, transaction, layerId);
        var anyInherited = false;
        if (chain.Count > 1)
        {
            using var check = Command(connection, transaction, """
                SELECT EXISTS (
                    SELECT 1 FROM WordResults b
                    WHERE b.LayerId IN (SELECT value FROM json_each($bases))
                      AND NOT EXISTS (
                          SELECT 1 FROM WordResults o
                          WHERE o.LayerId = $layer AND o.Word = b.Word
                      )
                );
                """);
            check.Parameters.AddWithValue("$bases", JsonSerializer.Serialize(chain.GetRange(0, chain.Count - 1)));
            check.Parameters.AddWithValue("$layer", layerId);
            anyInherited = (long)check.ExecuteScalar()! != 0;
        }

        if (anyInherited)
        {
            long? runElapsedMs;
            using (var total = Command(connection, transaction,
                "SELECT ElapsedMs FROM ResultLayers WHERE LayerId = $layer AND UntimedWords = 0;"))
            {
                total.Parameters.AddWithValue("$layer", layerId);
                runElapsedMs = total.ExecuteScalar() is long value ? value : null;
            }
            if (runElapsedMs is null) return null;
            var wordCount = Count(connection, transaction, layerId);
            return wordCount > 0 ? (decimal)runElapsedMs.Value / wordCount : null;
        }

        using var command = Command(connection, transaction,
            "SELECT COUNT(*), COALESCE(SUM(ElapsedMs), 0) FROM WordResults WHERE LayerId = $layer AND ElapsedMs > 0;");
        command.Parameters.AddWithValue("$layer", layerId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var count = reader.GetInt64(0);
        return count > 0 ? (decimal)reader.GetInt64(1) / count : null;
    }

    /// <summary>
    /// Counts Complete (analysed, no-analysis), Incomplete (timed-out, capped, memory-capped), and Skipped words
    /// across the winning rows of a chain, without reading readings, extras, morphs, or judgements.
    /// </summary>
    public static (int Complete, int Incomplete, int Skipped) OutcomeCounts(SqliteConnection connection,
        SqliteTransaction? transaction, long layerId)
    {
        var chain = Chain(connection, transaction, layerId);
        using var command = chain.Count == 1
            ? Command(connection, transaction, $"""
                SELECT
                    COALESCE(SUM(CASE WHEN (Ending & {OutcomeMask}) IN (0, 1) THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN (Ending & {OutcomeMask}) IN (2, 3, 4) THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN (Ending & {OutcomeMask}) = 5 THEN 1 ELSE 0 END), 0),
                    COALESCE(MAX(Ending & {OutcomeMask}), 0)
                FROM WordResults
                WHERE LayerId = $layer;
                """)
            : Command(connection, transaction, $"""
                SELECT
                    COALESCE(SUM(CASE WHEN (Ending & {OutcomeMask}) IN (0, 1) THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN (Ending & {OutcomeMask}) IN (2, 3, 4) THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN (Ending & {OutcomeMask}) = 5 THEN 1 ELSE 0 END), 0),
                    COALESCE(MAX(Ending & {OutcomeMask}), 0)
                FROM (
                    SELECT Ending,
                           ROW_NUMBER() OVER (PARTITION BY Word ORDER BY LayerId DESC) AS rn
                    FROM WordResults
                    WHERE LayerId IN (SELECT value FROM json_each($chain))
                )
                WHERE rn = 1;
                """);
        if (chain.Count == 1)
            command.Parameters.AddWithValue("$layer", layerId);
        else
            command.Parameters.AddWithValue("$chain", JsonSerializer.Serialize(chain));

        using var reader = command.ExecuteReader();
        if (!reader.Read()) return (0, 0, 0);
        var maxOutcome = (int)reader.GetInt64(3);
        if (maxOutcome >= Outcomes.Length) throw new InvalidDataException($"Unknown stored outcome {maxOutcome}.");
        return ((int)reader.GetInt64(0), (int)reader.GetInt64(1), (int)reader.GetInt64(2));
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
        byte[]? Readings, long JudgementId, string? ExtraJson, string? LowercaseOf, bool IsInherited = false);

    private static IEnumerable<Row> Winners(SqliteConnection connection, SqliteTransaction? transaction,
        List<long> chain, IReadOnlyList<string>? words, bool layerOrder = false, bool whole = true)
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
        var own = new HashSet<string>(StringComparer.Ordinal);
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
            foreach (var row in rows)
            {
                winners[row.Word] = row;
                if (id == chain[^1]) own.Add(row.Word);
            }
        }

        // A word the newest layer has no row for gave the result of its base, and its time in that run is not kept.
        if (whole && chain.Count > 1)
            foreach (var (word, row) in winners.ToList())
                if (!own.Contains(word)) winners[word] = row with { ElapsedMs = null, IsInherited = true };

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
            identified ? SetOf(row.Readings, counted) : null, (row.Ending & Screened) != 0);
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
        private readonly HashSet<long> _checked = [];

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
            var signatures = new Dictionary<string, Lazy<ReadingSignature>>(StringComparer.Ordinal);

            ParseAnalysis Analysis(Reading reading)
            {
                if ((reading.Flags & Whole) != 0)
                    return Deserialize<ParseAnalysis>(Stored(_morphJson, reading.MorphIds[0]),
                        ParseMorphEvidence.StoredJsonOptions);
                var morphs = reading.MorphIds.Select(MorphAt).ToArray();
                var analysis = new ParseAnalysis([.. morphs.Select(morph => morph.Parse)])
                {
                    MorphemeAcceptance = (reading.Flags & WithAcceptance) == 0 ? null
                        : [.. morphs.Select(morph => morph.Acceptance!.Value)],
                };
                return (reading.Flags & WithSignature) == 0
                    ? analysis : analysis with { SignatureOnDemand = SignatureFor(reading.MorphIds, morphs) };
            }

            // A stored morpheme the identity would refuse stops the read here, whether or not anyone asks for it.
            Lazy<ReadingSignature> SignatureFor(long[] morphIds, Morph[] morphs)
            {
                var key = string.Join(',', morphIds);
                if (signatures.TryGetValue(key, out var signature)) return signature;
                for (var i = 0; i < morphIds.Length; i++)
                    if (!_checked.Contains(morphIds[i]))
                    {
                        ReadingSignature.Check(morphs[i].Signature);
                        _checked.Add(morphIds[i]);
                    }

                var facts = morphs.Select(morph => morph.Signature!).ToImmutableArray();
                return signatures[key] = new Lazy<ReadingSignature>(() => new ReadingSignature(facts));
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
                        [.. readings[i].Select((reading, at) => WithRepeats(Analysis(reading), extra.Repeats, at))],
                        extra.Unavailable ?? [])
                    {
                        SchemaVersion = ParseMorphEvidence.SchemaVersion,
                        Refusal = extra.Refusal,
                        Attempts = extra.EvidenceAttempts,
                        Screened = (row.Ending & Screened) != 0,
                    });
                if (!_judgements.TryGetValue(row.JudgementId, out var judgement))
                    throw new InvalidDataException($"Judgement {row.JudgementId} is missing.");
                if (row.IsInherited) judgement = judgement.Inherited();
                var (grades, comparison) = InStep(evidence, judgement.Grades, judgement.Comparison);
                words.Add(new AssessedWord(row.Word, Outcomes[outcome], [], row.ElapsedMs)
                {
                    Morphology = evidence,
                    ParserWork = row.ParserWork,
                    IsIncomplete = (row.Ending & Incomplete) != 0,
                    Attempts = extra.Attempts,
                    OccurrenceCount = row.IsInherited ? null : extra.Occurrences,
                    TimeNotKept = row.IsInherited,
                    LowercaseOf = extra.LowercaseOf,
                    Correctness = judgement.Correctness,
                    ReadingGrades = grades,
                    AnalysisComparison = comparison,
                    ProjectStanding = judgement.Standing,
                    MissedApprovedCount = judgement.MissedCount,
                    MissedApproved = judgement.Missed,
                });
            }

            return words;
        }
    }

    // Grades and compared readings stored beside copies are read where the reading that is kept stood.
    private static (IReadOnlyList<string>?, WordAnalysisComparison?) InStep(ParseWordEvidence? evidence,
        IReadOnlyList<string>? grades, WordAnalysisComparison? comparison)
    {
        if (evidence?.ReadingPositions is not { } positions) return (grades, comparison);
        if (grades is not null && grades.Count > evidence.Analyses.Count)
            grades = [.. positions.Where(at => at < grades.Count).Select(at => grades[at])];
        if (comparison is not null && comparison.Readings.Count > evidence.Analyses.Count)
            comparison = comparison with
            {
                Readings = [.. positions.Where(at => at < comparison.Readings.Count)
                    .Select((at, index) => comparison.Readings[at] with { Index = index })],
            };
        return (grades, comparison);
    }

    private sealed record Morph(ParseMorph Parse, ReadingMorpheme? Signature, ReadingAcceptance? Acceptance);

    /// <summary>Creates a fresh morph dictionary for building in-memory <see cref="RawRow"/> values without SQLite.</summary>
    internal static Interned NewInterned() => new();

    /// <summary>Encodes one <see cref="AssessedWord"/> into a <see cref="RawRow"/> with the exact flags and reading bytes of <see cref="ReadRaw"/>.</summary>
    internal static RawRow RawRowOf(long layerId, AssessedWord word, Interned morphs)
    {
        var (ending, readings, _, hasWhole) = Encode(word, morphs);
        return new RawRow(word.Word, layerId, ending, readings is null ? null : EncodeReadings(readings),
            word.LowercaseOf, readings is null && hasWhole);
    }

    private static (int Ending, List<Reading>? Readings, string? ExtraJson, bool HasWhole) Encode(AssessedWord word, Interned morphs)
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
            if (evidence.Screened) ending |= Screened;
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
            Repeats = derivable && evidence?.Analyses.Any(analysis => analysis.Occurrences is not null) == true
                ? [.. evidence.Analyses.Select(RepeatsOf)] : null,
        };
        var json = Serialize(extra, ParseMorphEvidence.StoredJsonOptions);
        return (ending, readings, json == "{}" ? null : json, extra.Whole is not null);
    }

    private static IReadOnlyList<IReadOnlyList<ParseMorph>>? RepeatsOf(ParseAnalysis analysis) =>
        analysis.Occurrences is [var only] && only.SequenceEqual(analysis.Morphs) ? [] : analysis.Occurrences;

    private static ParseAnalysis WithRepeats(ParseAnalysis analysis,
        IReadOnlyList<IReadOnlyList<IReadOnlyList<ParseMorph>>?>? repeats, int at) =>
        repeats is null || at >= repeats.Count || repeats[at] is not { } lists ? analysis
        : analysis with { Occurrences = lists.Count == 0 ? [analysis.Morphs] : lists };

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
            return new Reading(Whole | counts, [morphs.Id(Serialize(analysis with { Occurrences = null }, ParseMorphEvidence.StoredJsonOptions))]);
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

    internal sealed class Interned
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

    // A dictionary table: equal text has one number. Only the texts a write uses are looked up, by their hash.
    private sealed class Numbering
    {
        private readonly Dictionary<string, long> _ids = new(StringComparer.Ordinal);
        private readonly SqliteCommand _find;
        private readonly SqliteCommand _insert;
        private long _last;

        public Numbering(SqliteConnection connection, SqliteTransaction transaction, string table, string id, string json)
        {
            using (var last = Command(connection, transaction, $"SELECT IFNULL(MAX({id}), 0) FROM {table};"))
                _last = (long)last.ExecuteScalar()!;
            _find = Command(connection, transaction, $"SELECT {id} FROM {table} WHERE Hash = $hash AND {json} = $json;");
            _insert = Command(connection, transaction,
                $"INSERT INTO {table} ({id}, Hash, {json}) VALUES ($id, $hash, $json);");
            foreach (var command in new[] { _find, _insert })
            {
                command.Parameters.Add("$hash", SqliteType.Integer);
                command.Parameters.Add("$json", SqliteType.Text);
            }
            _insert.Parameters.Add("$id", SqliteType.Integer);
        }

        public long Id(string json)
        {
            if (_ids.TryGetValue(json, out var id)) return id;
            var hash = BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            _find.Parameters["$hash"].Value = hash;
            _find.Parameters["$json"].Value = json;
            if (_find.ExecuteScalar() is long held) return _ids[json] = held;
            id = ++_last;
            _insert.Parameters["$id"].Value = id;
            _insert.Parameters["$hash"].Value = hash;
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

        public Judgement Inherited() => new() { Correctness = Correctness, Standing = Standing };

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

        // In step with the readings, apart from them so that repeats change no reading bytes: null where not
        // recorded, empty where the only list is the reading's own morphs.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<IReadOnlyList<IReadOnlyList<ParseMorph>>?>? Repeats { get; init; }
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
    int StoredReadings, int Readings, UInt128? ReadingSet, bool ScreenedOut = false);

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
