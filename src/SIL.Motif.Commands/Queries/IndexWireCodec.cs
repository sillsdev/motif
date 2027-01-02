using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Commands.Queries;

// Lines as UTF-8 bytes in one reused buffer: a word's line can be tens of megabytes, too big for a string.
internal static class Utf8Lines
{
    public static IEnumerable<ReadOnlyMemory<byte>> Of(string path)
    {
        using var file = File.OpenRead(path);
        var first = true;
        foreach (var line in Of(file))
        {
            yield return first && line.Span.StartsWith(Encoding.UTF8.Preamble) ? line[Encoding.UTF8.Preamble.Length..] : line;
            first = false;
        }
    }

    // Each line is valid only until the next one is asked for.
    public static IEnumerable<ReadOnlyMemory<byte>> Of(Stream source)
    {
        var buffer = new byte[1 << 16];
        int start = 0, scanned = 0, end = 0;
        while (true)
        {
            var found = Array.IndexOf(buffer, (byte)'\n', scanned, end - scanned);
            if (found >= 0)
            {
                yield return new ReadOnlyMemory<byte>(buffer, start, found - start);
                start = scanned = found + 1;
                continue;
            }
            Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
            end -= start;
            start = 0;
            scanned = end;
            if (end == buffer.Length) Array.Resize(ref buffer, checked(buffer.Length * 2));
            var read = source.Read(buffer, end, buffer.Length - end);
            if (read == 0)
            {
                if (end > 0) yield return new ReadOnlyMemory<byte>(buffer, 0, end);
                yield break;
            }
            end += read;
        }
    }

    public static bool IsBlank(ReadOnlySpan<byte> line) => line.Trim(" \t\r"u8).IsEmpty;
}

// One --analyses line without its analyses, which are left where they are to be read one at a time.
internal readonly record struct BatchRow(string? Schema, int SchemaVersion, string? Word, bool InvalidShape, bool TimedOut, bool Capped,
    int AnalysesAt, bool NotParsed, int RefusedAt = -1, UnsegmentablePosition? UnsegmentableAt = null)
{
    public static BatchRow Read(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidOperationException("it is not an object");
        string? schema = null, word = null;
        int? version = null;
        bool invalidShape = false, timedOut = false, capped = false, notParsed = false;
        int analysesAt = -1, refusedAt = -1;
        UnsegmentablePosition? unsegmentableAt = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            reader.Read();
            if (name == "schema") schema = reader.GetString();
            else if (name == "schemaVersion") version = reader.GetInt32();
            else if (name == "word") word = reader.GetString();
            else if (name == "invalidShape") invalidShape = reader.TokenType == JsonTokenType.True;
            else if (name == "timedOut") timedOut = reader.TokenType == JsonTokenType.True;
            else if (name == "capped") capped = reader.TokenType == JsonTokenType.True;
            else if (name == "notParsed") notParsed = reader.TokenType == JsonTokenType.True;
            else if (name == "analyses" && reader.TokenType == JsonTokenType.StartArray) analysesAt = (int)reader.TokenStartIndex;
            else if (name == "refusedListedStemGuesses" && reader.TokenType == JsonTokenType.StartArray) refusedAt = (int)reader.TokenStartIndex;
            else if (name == "unsegmentableAt" && reader.TokenType == JsonTokenType.StartObject)
            {
                int? charIndex = null, offset = null;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var field = reader.GetString();
                    reader.Read();
                    if (field == "charIndex") charIndex = reader.GetInt32();
                    else if (field == "offset") offset = reader.GetInt32();
                    else reader.Skip();
                }
                if (charIndex is >= 0 and var ci && offset is >= 0 and var off)
                    unsegmentableAt = new UnsegmentablePosition(ci, off);
                continue;
            }
            reader.Skip();
        }
        // Anything after the object is refused.
        reader.Read();
        return new(schema, version ?? throw new KeyNotFoundException("schemaVersion"), word, invalidShape, timedOut, capped, analysesAt, notParsed, refusedAt, unsegmentableAt);
    }
}

/// <summary>Decodes <c>pangloss batch --analyses</c> JSONL output and reads/writes the gzipped parse-index wire format.</summary>
internal static class IndexWireCodec
{
    private static readonly Dictionary<string, string> EmptySlots = new(StringComparer.OrdinalIgnoreCase);

    private static readonly IndexedWord EmptyOk = new(IndexedStatus.Ok, []);
    private static readonly IndexedWord EmptyCapped = new(IndexedStatus.Capped, []);
    private static readonly IndexedWord EmptyTimedOut = new(IndexedStatus.TimedOut, []);
    private static readonly IndexedWord EmptyUnsegmentable = new(IndexedStatus.Unsegmentable, []);
    private static readonly IndexedWord EmptyFailed = new(IndexedStatus.Failed, []);
    private static readonly IndexedWord EmptyMemoryCapped = new(IndexedStatus.MemoryCapped, []);
    private static readonly IndexedWord EmptyCappedAndTimedOut = new(IndexedStatus.CappedAndTimedOut, []);

    internal static IndexedWord EmptyWord(IndexedStatus status) => status switch
    {
        IndexedStatus.Ok => EmptyOk,
        IndexedStatus.Capped => EmptyCapped,
        IndexedStatus.MemoryCapped => EmptyMemoryCapped,
        IndexedStatus.TimedOut => EmptyTimedOut,
        IndexedStatus.CappedAndTimedOut => EmptyCappedAndTimedOut,
        IndexedStatus.Unsegmentable => EmptyUnsegmentable,
        _ => EmptyFailed,
    };

    /// <summary>
    /// Reads the <c>pangloss.parse-analysis</c> version 1 lines <c>pangloss batch --analyses --morph-spans</c> wrote; a word with no line is
    /// <see cref="IndexedStatus.Failed"/>. A word the second pass answered (<see cref="PanGlossIndexBuilder.SecondPassAnalyses"/>) takes that
    /// answer, and its first-pass line is passed over.
    /// </summary>
    public static RealizesParseIndex FromBatch(string analysesPath, IEnumerable<string> words, string? parserVersion = null,
        string? vernacularWritingSystem = null)
    {
        var all = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
        foreach (var word in words) all[WordTypeKey.Of(word)] = EmptyFailed;
        var answered = new HashSet<string>(StringComparer.Ordinal);
        var unparsed = new HashSet<string>(StringComparer.Ordinal);
        var again = PanGlossIndexBuilder.SecondPassAnalyses(analysesPath);
        var culture = RealizesParseIndex.ResolveCulture(vernacularWritingSystem);
        var pool = new IndexPool();
        if (File.Exists(again)) Read(again, all, pool, answered, passOver: null, unparsed, culture);
        Read(analysesPath, all, pool, answered: null, passOver: answered, unparsed, culture);
        if (unparsed.Count > 0)
            throw new RealizesIndexException(PanGlossInterfaceVersions.BatchNotParsedRefusal(unparsed.Count, parserVersion));
        return new RealizesParseIndex(all);
    }

    private static HashSet<string> ReadMemoryCappedWords(string analysesPath)
    {
        var tsvPath = Path.Combine(Path.GetDirectoryName(analysesPath) ?? "", "out.tsv");
        var memoryCapped = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(tsvPath)) return memoryCapped;
        using var reader = new StreamReader(tsvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var columns = line.Split('\t');
            if (columns.Length < PanGlossInterfaceVersions.BatchTsvCompletionColumnCount) continue;
            if (!int.TryParse(columns[PanGlossInterfaceVersions.BatchTsvElapsedMsColumn], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out _))
                continue;
            if (columns[PanGlossInterfaceVersions.BatchTsvStatusColumn] == "MEMCAP")
                memoryCapped.Add(WordTypeKey.Of(columns[PanGlossInterfaceVersions.BatchTsvWordColumn]));
        }
        return memoryCapped;
    }

    private static void Read(string analysesPath, Dictionary<string, IndexedWord> all, IndexPool pool, HashSet<string>? answered,
        HashSet<string>? passOver, HashSet<string> unparsed, CultureInfo culture)
    {
        var memoryCapped = ReadMemoryCappedWords(analysesPath);
        var number = 0;
        foreach (var line in Utf8Lines.Of(analysesPath))
        {
            number++;
            if (Utf8Lines.IsBlank(line.Span)) continue;
            try
            {
                var row = BatchRow.Read(line.Span);
                if (row.Schema != PanGlossInterfaceVersions.ParseAnalysisSchemaId ||
                    row.SchemaVersion != PanGlossInterfaceVersions.ParseAnalysisSchemaVersion)
                    throw new InvalidOperationException(
                        $"its schema is not {PanGlossInterfaceVersions.ParseAnalysisSchemaId} version {PanGlossInterfaceVersions.ParseAnalysisSchemaVersion}");
                var word = WordTypeKey.Of(row.Word ?? throw new KeyNotFoundException("word"));
                // Motif always asks for --max-words all, so a NOTPARSED row fails the whole index build.
                if (row.NotParsed)
                {
                    unparsed.Add(word);
                    continue;
                }
                if (!all.ContainsKey(word) || passOver?.Contains(word) == true) continue;
                answered?.Add(word);
                var status = row.InvalidShape ? IndexedStatus.Unsegmentable
                    : memoryCapped.Contains(word) ? IndexedStatus.MemoryCapped
                    : row.TimedOut && row.Capped ? IndexedStatus.CappedAndTimedOut
                    : row.TimedOut ? IndexedStatus.TimedOut
                    : row.Capped ? IndexedStatus.Capped
                    : IndexedStatus.Ok;
                List<IndexedAnalysis>? analyses = null;
                if (row.AnalysesAt >= 0)
                {
                    var listed = new Utf8JsonReader(line.Span[row.AnalysesAt..]);
                    listed.Read();
                    while (listed.Read() && listed.TokenType != JsonTokenType.EndArray)
                    {
                        using var one = JsonDocument.ParseValue(ref listed);
                        if (!ParseMorphEvidence.IsOnSuppliedRoot(one.RootElement)) (analyses ??= []).Add(ReadAnalysis(word, one.RootElement, pool, culture));
                    }
                }
                IReadOnlyList<string>? refused = null;
                if (row.RefusedAt >= 0)
                {
                    var items = new Utf8JsonReader(line.Span[row.RefusedAt..]);
                    items.Read();
                    var stems = new List<string>();
                    while (items.Read() && items.TokenType != JsonTokenType.EndArray)
                    {
                        using var one = JsonDocument.ParseValue(ref items);
                        if (one.RootElement.ValueKind == JsonValueKind.Object &&
                            one.RootElement.TryGetProperty("guess", out var guess) &&
                            guess.ValueKind == JsonValueKind.String &&
                            guess.GetString() is { Length: > 0 } stem &&
                            !stems.Contains(stem, StringComparer.Ordinal))
                            stems.Add(pool.Text(stem)!);
                    }
                    if (stems.Count > 0) refused = stems.ToArray();
                }
                all[word] = analyses is null && refused is null ? EmptyWord(status)
                    : new IndexedWord(status, analyses is null ? [] : analyses.ToArray(), refused);
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
            {
                throw new RealizesIndexException($"line {number} of the analyses pangloss batch wrote is malformed ({exception.Message}).");
            }
        }
    }

    private static IndexedAnalysis ReadAnalysis(string word, JsonElement analysis, IndexPool pool, CultureInfo culture)
    {
        var morphs = analysis.GetProperty("morphs").EnumerateArray().ToList();
        if (!analysis.TryGetProperty("morphSpans", out var spans) || spans.ValueKind != JsonValueKind.Object)
        {
            var why = spans.ValueKind == JsonValueKind.Null ? RealizesReasons.SpansNull : RealizesReasons.SpansAbsent;
            var slotsOfMsa = SlotsOf(analysis);
            return new IndexedAnalysis([.. morphs.Select(morph => pool.Morph(new IndexedMorph(pool.Text(Text(morph, "form")), pool.Text(Text(morph, "msa")),
                null, why, pool.Text(Infl(morph)), Slot: pool.Text(slotsOfMsa.GetValueOrDefault(Text(morph, "msa"))),
                GuessedString: pool.Text(Guessed(morph)))))], Occurrences: Occurrences(analysis, pool),
                SplitOfListedEntry: SplitMark(analysis, pool));
        }
        var slots = SlotsOf(analysis);
        var surface = spans.GetProperty("surface").GetString() ?? "";
        var bytes = Encoding.UTF8.GetBytes(surface);
        int CharIndex(int offset) => Encoding.UTF8.GetString(bytes, 0, offset).Length;
        var covered = new List<(int Start, int End, string Text)>();
        void Cover(JsonElement run)
        {
            var offsets = run.GetProperty("offsets");
            var text = run.GetProperty("text").GetString() ?? "";
            covered.Add((offsets[0].GetInt32(), offsets[1].GetInt32(), text));
        }
        var runsOf = new Dictionary<int, (IReadOnlyList<IndexedRun>? Runs, string? Reason)>();
        foreach (var morpheme in spans.GetProperty("morphemes").EnumerateArray())
        {
            var item = morpheme.GetProperty("item").GetInt32();
            var list = morpheme.GetProperty("spans");
            if (list.ValueKind != JsonValueKind.Array)
            {
                var reason = morpheme.TryGetProperty("reason", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString()! : RealizesReasons.SpansNull;
                runsOf[item] = (null, pool.Text(reason));
                continue;
            }
            var runs = new List<IndexedRun>();
            foreach (var run in list.EnumerateArray())
            {
                Cover(run);
                runs.Add(new IndexedRun(CharIndex(run.GetProperty("offsets")[0].GetInt32()), pool.Text(run.GetProperty("text").GetString() ?? "")));
            }
            runsOf[item] = (pool.Runs(runs), null);
        }
        var unattributedNull = false;
        var unowned = new List<IndexedUnattributed>();
        if (spans.TryGetProperty("unattributed", out var unattributed) && unattributed.ValueKind == JsonValueKind.Array)
            foreach (var run in unattributed.EnumerateArray())
                if (run.GetProperty("offsets").ValueKind == JsonValueKind.Array)
                {
                    Cover(run);
                    var reason = run.TryGetProperty("reason", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString()! : RealizesReasons.NoOwner;
                    unowned.Add(new IndexedUnattributed(CharIndex(run.GetProperty("offsets")[0].GetInt32()),
                        pool.Text(run.GetProperty("text").GetString() ?? ""), pool.Text(reason)));
                }
                else unattributedNull = true;
        var problem = Tiles(covered, bytes, surface, unattributedNull) ? null : RealizesReasons.TilingBroken;
        if (problem is null && !string.Equals(surface, RealizesParseIndex.LowercaseNfd(word, culture), StringComparison.Ordinal))
            problem = RealizesReasons.SurfaceDiffers;
        return new IndexedAnalysis([.. morphs.Select((morph, at) =>
        {
            var (runs, reason) = runsOf.GetValueOrDefault(at, (null, RealizesReasons.MorphNotInSpans));
            return pool.Morph(new IndexedMorph(pool.Text(Text(morph, "form")), pool.Text(Text(morph, "msa")), runs, runs is null ? reason : null,
                pool.Text(Infl(morph)), Slot: pool.Text(slots.GetValueOrDefault(Text(morph, "msa"))), GuessedString: pool.Text(Guessed(morph))));
        })], pool.Text(surface), problem, Unattributed: unowned.Count > 0 ? unowned : null, Occurrences: Occurrences(analysis, pool),
            SplitOfListedEntry: SplitMark(analysis, pool));
    }

    private static string? SplitMark(JsonElement analysis, IndexPool pool) =>
        analysis.TryGetProperty("splitOfListedEntry", out var entry) ? pool.Text(entry.GetString()) : null;

    private static IReadOnlyList<IReadOnlyList<IndexedMorph>>? Occurrences(JsonElement analysis, IndexPool pool) =>
        analysis.TryGetProperty("morphOccurrences", out var listed) && listed.ValueKind == JsonValueKind.Array
            ? [[.. listed.EnumerateArray().Select(morph => pool.Morph(new IndexedMorph(pool.Text(Text(morph, "form")),
                pool.Text(Text(morph, "msa")), InflType: pool.Text(Infl(morph)), GuessedString: pool.Text(Guessed(morph)))))]]
            : null;

    // A morph as an occurrence list names it: what it is, with no place.
    private static IndexedMorph Bare(IndexedMorph morph) =>
        new(morph.Form, morph.Msa, InflType: morph.InflType, GuessedString: morph.GuessedString);

    // The slot each affix MSA filled, from rulesFired; two different slots for one MSA leave it out.
    private static Dictionary<string, string> SlotsOf(JsonElement analysis)
    {
        if (!analysis.TryGetProperty("rulesFired", out var fired) || fired.ValueKind != JsonValueKind.Array || fired.GetArrayLength() == 0)
            return EmptySlots;
        var found = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in fired.EnumerateArray())
        {
            if (rule.ValueKind != JsonValueKind.Object || !rule.TryGetProperty("slot", out var slot) || slot.ValueKind != JsonValueKind.String ||
                !rule.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String) continue;
            var msa = key.GetString()!;
            found[msa] = found.TryGetValue(msa, out var seen) && !string.Equals(seen, slot.GetString(), StringComparison.OrdinalIgnoreCase) ? null : slot.GetString();
        }
        return found.Count == 0 ? EmptySlots : found.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase);
    }

    // The runs, in order, must leave no gap or overlap from the first byte to the last and spell the surface.
    private static bool Tiles(List<(int Start, int End, string Text)> covered, byte[] bytes, string surface, bool unattributedNull)
    {
        if (unattributedNull) return false;
        var at = 0;
        var spelled = new StringBuilder();
        foreach (var (start, end, text) in covered.OrderBy(run => run.Start).ThenBy(run => run.End))
        {
            if (start != at || end < start || end > bytes.Length) return false;
            if (!string.Equals(text, Encoding.UTF8.GetString(bytes, start, end - start), StringComparison.Ordinal)) return false;
            spelled.Append(text);
            at = end;
        }
        return at == bytes.Length && spelled.ToString() == surface;
    }

    private static string? Infl(JsonElement morph) =>
        morph.TryGetProperty("inflType", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Guessed(JsonElement morph) =>
        morph.TryGetProperty("guessedString", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string Text(JsonElement morph, string name) =>
        morph.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    /// <summary>Writes the index as gzip text: the header, then one JSON line per word.</summary>
    public static void Write(RealizesParseIndex index, Stream destination)
    {
        using var zip = new GZipStream(destination, CompressionLevel.Fastest, leaveOpen: true);
        zip.Write(Encoding.UTF8.GetBytes(RealizesParseIndex.Header + "\n"));
        // Flushing a writer over the gzip stream would end a block at every word, so it writes to a buffer.
        var buffer = new ArrayBufferWriter<byte>();
        using var json = new Utf8JsonWriter(buffer);
        void Drain()
        {
            json.Flush();
            zip.Write(buffer.WrittenSpan);
            buffer.ResetWrittenCount();
        }
        foreach (var (word, entry) in index.Words)
        {
            json.Reset();
            json.WriteStartObject();
            json.WriteString("w", word);
            json.WriteNumber("s", (int)entry.Status);
            json.WriteStartArray("a");
            foreach (var analysis in entry.Analyses)
            {
                json.WriteStartObject();
                json.WriteString("u", analysis.Surface);
                if (analysis.Problem is not null) json.WriteString("p", analysis.Problem);
                if (analysis.SplitOfListedEntry is not null) json.WriteString("k", analysis.SplitOfListedEntry);
                if (analysis.Unattributed is { Count: > 0 } unowned)
                {
                    json.WriteStartArray("n");
                    foreach (var run in unowned)
                    {
                        json.WriteStartArray();
                        json.WriteNumberValue(run.Start);
                        json.WriteStringValue(run.Text);
                        json.WriteStringValue(run.Reason);
                        json.WriteEndArray();
                    }
                    json.WriteEndArray();
                }
                json.WriteStartArray("m");
                foreach (var morph in analysis.Morphs)
                {
                    json.WriteStartObject();
                    json.WriteString("f", morph.Form);
                    json.WriteString("i", morph.Msa);
                    if (morph.InflType is not null) json.WriteString("t", morph.InflType);
                    if (morph.Slot is not null) json.WriteString("l", morph.Slot);
                    if (morph.GuessedString is not null) json.WriteString("g", morph.GuessedString);
                    if (morph.Runs is null) json.WriteString("x", morph.Reason ?? RealizesReasons.SpansNull);
                    else
                    {
                        json.WriteStartArray("r");
                        foreach (var run in morph.Runs)
                        {
                            json.WriteStartArray();
                            json.WriteNumberValue(run.Start);
                            json.WriteStringValue(run.Text);
                            json.WriteEndArray();
                        }
                        json.WriteEndArray();
                    }
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                if (analysis.Occurrences is { } lists)
                {
                    // Empty stands for the one list that is the morphs themselves.
                    json.WriteStartArray("o");
                    if (!(lists is [var only] && only.SequenceEqual(analysis.Morphs.Select(Bare))))
                        foreach (var list in lists)
                        {
                            json.WriteStartArray();
                            foreach (var morph in list)
                            {
                                json.WriteStartObject();
                                json.WriteString("f", morph.Form);
                                json.WriteString("i", morph.Msa);
                                if (morph.InflType is not null) json.WriteString("t", morph.InflType);
                                if (morph.GuessedString is not null) json.WriteString("g", morph.GuessedString);
                                json.WriteEndObject();
                            }
                            json.WriteEndArray();
                        }
                    json.WriteEndArray();
                }
                json.WriteEndObject();
                if (json.BytesPending > 1 << 16) Drain();
            }
            json.WriteEndArray();
            if (entry.RefusedListedStemGuesses is { Count: > 0 } refused)
            {
                json.WriteStartArray("r");
                foreach (var stem in refused) json.WriteStringValue(stem);
                json.WriteEndArray();
            }
            json.WriteEndObject();
            json.Flush();
            buffer.Write("\n"u8);
            if (buffer.WrittenCount > 1 << 16) Drain();
        }
        Drain();
    }

    private static IndexedAnalysis ReadStored(JsonElement analysis, IndexPool pool)
    {
        var morphs = new List<IndexedMorph>();
        foreach (var morph in analysis.GetProperty("m").EnumerateArray())
        {
            IReadOnlyList<IndexedRun>? runs = null;
            if (morph.TryGetProperty("r", out var listed))
                runs = pool.Runs([.. listed.EnumerateArray().Select(run => new IndexedRun(run[0].GetInt32(), pool.Text(run[1].GetString() ?? "")))]);
            morphs.Add(pool.Morph(new IndexedMorph(pool.Text(morph.GetProperty("f").GetString() ?? ""),
                pool.Text(morph.GetProperty("i").GetString() ?? ""), runs,
                runs is null && morph.TryGetProperty("x", out var reason) ? pool.Text(reason.GetString()) : null,
                morph.TryGetProperty("t", out var infl) ? pool.Text(infl.GetString()) : null,
                Slot: morph.TryGetProperty("l", out var slot) ? pool.Text(slot.GetString()) : null,
                GuessedString: morph.TryGetProperty("g", out var guessed) ? pool.Text(guessed.GetString()) : null)));
        }
        IReadOnlyList<IReadOnlyList<IndexedMorph>>? occurrences = null;
        if (analysis.TryGetProperty("o", out var lists))
            occurrences = lists.GetArrayLength() == 0 ? [[.. morphs.Select(morph => pool.Morph(Bare(morph)))]]
                : [.. lists.EnumerateArray().Select(list => list.EnumerateArray().Select(morph => pool.Morph(new IndexedMorph(
                    pool.Text(morph.GetProperty("f").GetString() ?? ""), pool.Text(morph.GetProperty("i").GetString() ?? ""),
                    InflType: morph.TryGetProperty("t", out var type) ? pool.Text(type.GetString()) : null,
                    GuessedString: morph.TryGetProperty("g", out var text) ? pool.Text(text.GetString()) : null))).ToArray())];
        return new IndexedAnalysis(morphs.ToArray(), pool.Text(analysis.GetProperty("u").GetString() ?? ""),
            analysis.TryGetProperty("p", out var problem) ? problem.GetString() : null,
            Unattributed: analysis.TryGetProperty("n", out var owned)
                ? [.. owned.EnumerateArray().Select(run => new IndexedUnattributed(run[0].GetInt32(), run[1].GetString() ?? "", run[2].GetString() ?? RealizesReasons.NoOwner))]
                : null, Occurrences: occurrences,
            SplitOfListedEntry: analysis.TryGetProperty("k", out var split) ? pool.Text(split.GetString()) : null);
    }

    /// <summary>
    /// Reads an index written by <see cref="Write"/>; null when the stream is not one of this format. <paramref name="wanted"/> keeps only the rows it
    /// accepts.
    /// </summary>
    public static RealizesParseIndex? ReadGzip(Stream source, Func<string, IndexedStatus, bool>? wanted = null, IndexPool? shared = null)
    {
        using var zip = new GZipStream(source, CompressionMode.Decompress);
        var words = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
        var pool = shared ?? new IndexPool();
        try
        {
            var headed = false;
            foreach (var line in Utf8Lines.Of(zip))
            {
                if (!headed)
                {
                    if (!line.Span.SequenceEqual(Encoding.UTF8.GetBytes(RealizesParseIndex.Header))) return null;
                    headed = true;
                    continue;
                }
                var row = new Utf8JsonReader(line.Span);
                string? word = null;
                int? status = null;
                List<IndexedAnalysis>? analyses = null;
                List<string>? refused = null;
                var take = true;
                if (!row.Read() || row.TokenType != JsonTokenType.StartObject) throw new InvalidOperationException("not an object");
                while (row.Read() && row.TokenType != JsonTokenType.EndObject)
                {
                    var name = row.GetString();
                    row.Read();
                    if (name == "w") word = row.GetString();
                    else if (name == "s") status = row.GetInt32();
                    else if (name == "a")
                    {
                        analyses = [];
                        take = wanted is null || word is not null && status is { } known && wanted(word, (IndexedStatus)known);
                        if (!take)
                        {
                            row.Skip();
                            continue;
                        }
                        while (row.Read() && row.TokenType != JsonTokenType.EndArray)
                        {
                            using var document = JsonDocument.ParseValue(ref row);
                            analyses.Add(ReadStored(document.RootElement, pool));
                        }
                    }
                    else if (name == "r" && row.TokenType == JsonTokenType.StartArray && take)
                    {
                        refused = [];
                        while (row.Read() && row.TokenType != JsonTokenType.EndArray)
                            if (row.TokenType == JsonTokenType.String && row.GetString() is { Length: > 0 } stem)
                                refused.Add(pool.Text(stem)!);
                    }
                    else row.Skip();
                }
                if (status is not { } code || analyses is null || !Enum.IsDefined((IndexedStatus)code)) return null;
                if (!take) continue;
                words[word ?? throw new KeyNotFoundException("w")] =
                    analyses.Count == 0 && refused is not { Count: > 0 }
                        ? EmptyWord((IndexedStatus)code)
                        : new IndexedWord((IndexedStatus)code, analyses.ToArray(),
                            refused is { Count: > 0 } ? refused.ToArray() : null);
            }
            if (!headed) return null;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or FormatException)
        {
            return null;
        }
        return new RealizesParseIndex(words);
    }
}
