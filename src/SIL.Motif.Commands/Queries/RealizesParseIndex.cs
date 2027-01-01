using SIL.Motif.Host.Platform;
using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Projects;
using SIL.Motif.Worker;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Commands.Queries;

/// <summary>The parse index could not be built: <c>pangloss batch</c> failed, or what it wrote is malformed.</summary>
internal sealed class RealizesIndexException(string message) : Exception(message)
{
    /// <summary>Why a parse whose files were in memory may yet finish on disk, or null when disk would not help.</summary>
    public string? MemoryShortage { get; init; }
}

/// <summary>How the grammar answered one word of the index.</summary>
internal enum IndexedStatus
{
    /// <summary>The parse finished; the word has the analyses listed, possibly none.</summary>
    Ok,

    /// <summary>The parse stopped at the work limit, so analyses may be missing.</summary>
    Capped,

    /// <summary>The parse stopped at the word timeout, so analyses may be missing.</summary>
    TimedOut,

    /// <summary>The grammar's characters cannot segment the word.</summary>
    Unsegmentable,

    /// <summary>The batch wrote no answer for the word.</summary>
    Failed,

    /// <summary>The parse stopped at the word's memory limit, so analyses may be missing.</summary>
    MemoryCapped,

    /// <summary>The parse hit both the work limit and the word timeout, so analyses may be missing.</summary>
    CappedAndTimedOut,
}

/// <summary>The typed reasons a morph has no piece, and the codes of the reasons a variant set is incomplete.</summary>
internal static class RealizesReasons
{
    public const string SpansNull = "morph_spans_null";
    public const string NoOwner = "no_morph_owner";
    public const string SpansAbsent = "morph_spans_absent";
    public const string MorphNotInSpans = "morph_not_in_spans";
    public const string SurfaceDiffers = "surface_differs_from_word";
    public const string TilingBroken = "spans_do_not_tile_surface";
    public const string NoSegmentLeft = "no_segment_left";
    public const string Inconsistent = "inconsistent";
    public const string ParseStopped = "parse_stopped";
    public const string Unsegmentable = "unsegmentable";
    public const string ParseFailed = "parse_failed";
    public const string StoredNotListed = "stored_analyses_not_listed";
    public const string AllomorphNotGenerated = "allomorph_not_generated";
    public const string ContextCap = "context_cap";
    public const string ContextCombinationsUntested = "context_combinations_untested";
    public const string EdgeNotTested = "edge_not_tested";
    public const string EffectsPartial = "effects_partial";
    public const string FormPartial = "form_partial";
    public const string MayBeUnrealised = "may_be_unrealised";
    public const string MorphologicalProcess = "morphological_process";
    public const string NoGeneratedSurface = "no_generated_surface";
    public const string NoLexicon = "no_lexicon";
    public const string PieceUnknown = "piece_unknown";
    public const string RuleInteraction = "rule_interaction";
    public const string TemplateNotWalked = "template_not_walked";
    public const string Uncovered = "uncovered";
    public const string UnwrittenVariant = "unwritten_variant";
    public const string VariantsCapped = "variants_capped";
}

/// <summary>One run of surface text a morph occupies: where it starts in the analysis's surface (UTF-16 index) and its text, as PanGloss gives it.</summary>
internal readonly record struct IndexedRun(int Start, string Text);

/// <summary>
/// One morph of an indexed analysis, named by its form and analysis (MSA) ids as <c>pangloss batch</c> reports them, and where it sits on the
/// surface. <paramref name="Runs"/> is null when PanGloss could place no sound span, and <paramref name="Reason"/> then names why.
/// <paramref name="Entry"/> and <paramref name="Signature"/> are the seam for a PanGloss batch that names the entry and the signature itself; the
/// reader does not fill them today and the cache does not keep them, and readings queries prefer them over the project lexicon when set.
/// <paramref name="Slot"/> is the template slot id the reading's derivation filled with this morph's affix, from <c>--rules-fired</c>; null for a
/// morph that fills no slot and when the same affix filled different slots in one reading. <paramref name="GuessedString"/> is the text the
/// parser guessed for a root the lexicon does not list, where <paramref name="Form"/> names only the pattern that matched it.
/// </summary>
internal sealed record IndexedMorph(string Form, string Msa, IReadOnlyList<IndexedRun>? Runs = null, string? Reason = null, string? InflType = null,
    string? Entry = null, string? Signature = null, string? Slot = null, string? GuessedString = null);

/// <summary>A run of the surface no morph owns, as PanGloss lists it: its UTF-16 start in the analysis's surface, its text and the reason (inserted_by_rule, no_morph_owner, ...).</summary>
internal readonly record struct IndexedUnattributed(int Start, string Text, string Reason);

/// <summary>
/// One reading of a word. <paramref name="Surface"/> is the NFD lower-case surface its spans index; <paramref name="Problem"/> is null when
/// the morph and unattributed runs tile that surface and the surface is the word, else the typed reason the spans cannot be trusted.
/// <paramref name="Unattributed"/> are the runs no morph owns, null when there are none. <paramref name="Occurrences"/> are every morph
/// list of the reading with each repeated ending kept and no runs, null when the parse did not record them.
/// <paramref name="SplitOfListedEntry"/> is the parser's mark that a compound reading only splits that listed entry; no comparison reads it.
/// </summary>
internal sealed record IndexedAnalysis(IReadOnlyList<IndexedMorph> Morphs, string Surface = "", string? Problem = null, string? Signature = null,
    IReadOnlyList<IndexedUnattributed>? Unattributed = null, IReadOnlyList<IReadOnlyList<IndexedMorph>>? Occurrences = null,
    string? SplitOfListedEntry = null);

/// <summary>One word's answer in the index.</summary>
internal sealed record IndexedWord(IndexedStatus Status, IReadOnlyList<IndexedAnalysis> Analyses,
    IReadOnlyList<string>? RefusedListedStemGuesses = null)
{
    /// <summary>The readings, equal ones held once.</summary>
    public IReadOnlyList<IndexedAnalysis> Analyses { get; } =
        Analyses.Count < 2 ? Analyses : [.. Analyses.GroupBy(analysis => analysis, SameReading.Instance).Select(Merged)];

    private static IndexedAnalysis Merged(IEnumerable<IndexedAnalysis> copies)
    {
        var all = copies.ToList();
        var kept = all[0] with
        {
            SplitOfListedEntry = all.Select(copy => copy.SplitOfListedEntry).FirstOrDefault(entry => entry is not null),
        };
        if (all.Count == 1 || all.All(copy => copy.Occurrences is null)) return kept;
        var lists = new List<IReadOnlyList<IndexedMorph>>();
        foreach (var list in all.SelectMany(copy => copy.Occurrences ?? []))
            if (!lists.Any(held => held.SequenceEqual(list))) lists.Add(list);
        return kept with { Occurrences = lists };
    }

    // Equal in all a query reads; no morph is placed where spans are untrusted, so runs are not compared.
    private sealed class SameReading : IEqualityComparer<IndexedAnalysis>
    {
        public static readonly SameReading Instance = new();

        public bool Equals(IndexedAnalysis? left, IndexedAnalysis? right) => ReferenceEquals(left, right) ||
            left is not null && right is not null && left.Signature == right.Signature && left.Problem is null == right.Problem is null &&
            left.Morphs.Count == right.Morphs.Count && left.Morphs.Zip(right.Morphs).All(pair =>
                Unplaced(pair.First) == Unplaced(pair.Second) &&
                (left.Problem is not null || (pair.First.Runs is null
                    ? pair.Second.Runs is null
                    : pair.Second.Runs is not null && pair.First.Runs.SequenceEqual(pair.Second.Runs))));

        private static IndexedMorph Unplaced(IndexedMorph morph) => morph with { Runs = null, Reason = null };

        public int GetHashCode(IndexedAnalysis reading) =>
            reading.Morphs.Aggregate(0, (hash, morph) => HashCode.Combine(hash, Unplaced(morph)));
    }
}

// One copy of each string, run and morph, since a word's analyses repeat the same few.
internal sealed class IndexPool
{
    private readonly HashSet<string> _texts = new(StringComparer.Ordinal);
    private readonly Dictionary<IndexedRun, IndexedRun[]> _runs = [];
    private readonly HashSet<IndexedMorph> _morphs = [];

    [return: NotNullIfNotNull(nameof(text))]
    public string? Text(string? text)
    {
        if (text is null) return null;
        if (_texts.TryGetValue(text, out var held)) return held;
        _texts.Add(text);
        return text;
    }

    public IReadOnlyList<IndexedRun> Runs(List<IndexedRun> runs)
    {
        if (runs.Count != 1) return runs.ToArray();
        if (!_runs.TryGetValue(runs[0], out var held)) _runs[runs[0]] = held = [runs[0]];
        return held;
    }

    // Runs of one are shared above, so equal morphs compare equal by their runs' reference.
    public IndexedMorph Morph(IndexedMorph morph)
    {
        if (_morphs.TryGetValue(morph, out var held)) return held;
        _morphs.Add(morph);
        return morph;
    }
}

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
    int AnalysesAt, bool NotParsed, int RefusedAt = -1)
{
    public static BatchRow Read(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidOperationException("it is not an object");
        string? schema = null, word = null;
        int? version = null;
        bool invalidShape = false, timedOut = false, capped = false, notParsed = false;
        int analysesAt = -1, refusedAt = -1;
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
            reader.Skip();
        }
        // Anything after the object is refused.
        reader.Read();
        return new(schema, version ?? throw new KeyNotFoundException("schemaVersion"), word, invalidShape, timedOut, capped, analysesAt, notParsed, refusedAt);
    }
}

/// <summary>
/// Every word type of a corpus parsed once by <c>pangloss batch --analyses --morph-spans --rules-fired</c>: for each word, the morphs of each analysis
/// with the surface text each occupies, and whether the parse finished. A morpheme's piece is read from here; nothing is traced.
/// </summary>
internal sealed class RealizesParseIndex
{
    /// <summary>The format tag; a file with another header is not read, so an index of an older format is rebuilt, never misread.</summary>
    internal const string Header = "motif-realizes-parse-index/v11";

    /// <summary>The cache file suffix for this format, so older formats are never opened under the same key.</summary>
    internal const string FileTag = "v11";

    public RealizesParseIndex(IReadOnlyDictionary<string, IndexedWord> words) => Words = words;

    /// <summary>
    /// Every reading of a word, with its ordered morphs (form id, analysis id, inflection type and surface runs), and the parse state
    /// (<see cref="IndexedWord.Status"/>: finished, capped, timed out, unsegmentable or no answer); null for a word the index was not built for.
    /// The batch names no entry, so a morph's entry is not here. <c>realizes</c> is one consumer.
    /// </summary>
    public IndexedWord? Get(string word) => Words.GetValueOrDefault(WordTypeKey.Of(word));

    /// <summary>The answer for each word type.</summary>
    public IReadOnlyDictionary<string, IndexedWord> Words { get; }

    private static readonly Dictionary<string, string> EmptySlots = new(StringComparer.OrdinalIgnoreCase);

    private static readonly IndexedWord EmptyOk = new(IndexedStatus.Ok, []);
    private static readonly IndexedWord EmptyCapped = new(IndexedStatus.Capped, []);
    private static readonly IndexedWord EmptyTimedOut = new(IndexedStatus.TimedOut, []);
    private static readonly IndexedWord EmptyUnsegmentable = new(IndexedStatus.Unsegmentable, []);
    private static readonly IndexedWord EmptyFailed = new(IndexedStatus.Failed, []);
    private static readonly IndexedWord EmptyMemoryCapped = new(IndexedStatus.MemoryCapped, []);
    private static readonly IndexedWord EmptyCappedAndTimedOut = new(IndexedStatus.CappedAndTimedOut, []);

    private static IndexedWord EmptyWord(IndexedStatus status) => status switch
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
        var culture = ResolveCulture(vernacularWritingSystem);
        var pool = new IndexPool();
        if (File.Exists(again)) Read(again, all, pool, answered, passOver: null, unparsed, culture);
        Read(analysesPath, all, pool, answered: null, passOver: answered, unparsed, culture);
        if (unparsed.Count > 0)
            throw new RealizesIndexException(PanGlossInterfaceVersions.BatchNotParsedRefusal(unparsed.Count, parserVersion));
        return new RealizesParseIndex(all);
    }

    internal static string LowercaseNfd(string word, CultureInfo culture) =>
        word.Normalize(NormalizationForm.FormC).ToLower(culture).Normalize(NormalizationForm.FormD);

    internal static CultureInfo ResolveCulture(string? writingSystemTag)
    {
        if (string.IsNullOrWhiteSpace(writingSystemTag)) return CultureInfo.InvariantCulture;
        var tag = writingSystemTag.Trim();
        var privateUse = tag.IndexOf("-x-", StringComparison.OrdinalIgnoreCase);
        if (privateUse > 0) tag = tag[..privateUse];
        try { return CultureInfo.GetCultureInfo(tag); }
        catch (CultureNotFoundException) { return CultureInfo.InvariantCulture; }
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
        if (problem is null && !string.Equals(surface, LowercaseNfd(word, culture), StringComparison.Ordinal))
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
    public void Write(Stream destination)
    {
        using var zip = new GZipStream(destination, CompressionLevel.Fastest, leaveOpen: true);
        zip.Write(Encoding.UTF8.GetBytes(Header + "\n"));
        // Flushing a writer over the gzip stream would end a block at every word, so it writes to a buffer.
        var buffer = new ArrayBufferWriter<byte>();
        using var json = new Utf8JsonWriter(buffer);
        void Drain()
        {
            json.Flush();
            zip.Write(buffer.WrittenSpan);
            buffer.ResetWrittenCount();
        }
        foreach (var (word, entry) in Words)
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
    public static RealizesParseIndex? Read(Stream source, Func<string, IndexedStatus, bool>? wanted = null, IndexPool? shared = null)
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
                    if (!line.Span.SequenceEqual(Encoding.UTF8.GetBytes(Header))) return null;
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

/// <summary>
/// The grammar one query parses: what the parser reads of it as a digest, and the input that was digested, which a remembered digest takes only
/// when a parse needs it; disposing releases what holds that input.
/// </summary>
internal sealed class PreparedGrammar : IDisposable
{
    private Func<PreparedGrammar>? _take;
    private string? _path;
    private IDisposable? _held;

    /// <summary>
    /// A grammar whose input is already at <paramref name="path"/>; <paramref name="held"/> is what keeps it there unchanged, a private folder
    /// or a lease.
    /// </summary>
    public PreparedGrammar(string digest, string path, IDisposable? held) => (Digest, _path, _held) = (digest, path, held);

    /// <summary>A grammar known by its <paramref name="remembered"/> digest, whose input <paramref name="take"/> makes on demand.</summary>
    public PreparedGrammar(string remembered, Func<PreparedGrammar> take) => (Digest, _take) = (remembered, take);

    /// <summary>What the parser reads, as <c>sha256:</c> and hex; <see cref="Take"/> replaces a remembered one that the input does not hold.</summary>
    public string Digest { get; private set; }

    /// <summary>Asks, after a parse, whether an input read in place still holds what <see cref="Digest"/> stands for; null for a private one.</summary>
    public Func<bool>? Changed { get; private set; }

    /// <summary>Why the input is not the whole grammar, or null. Answers from such an input carry this and are not stored.</summary>
    public string? Note { get; set; }

    /// <summary>A grammar read where it is, at <paramref name="path"/>.</summary>
    public PreparedGrammar(string digest, string path, IDisposable held, Func<bool> changed) : this(digest, path, held) => Changed = changed;

    /// <summary>Throws when the parse just run may have read something else than <see cref="Digest"/>; its answers are then discarded.</summary>
    public void RequireUnchanged()
    {
        if (Changed?.Invoke() == true) throw new GrammarChangedException();
    }

    /// <summary>The file the parser is run on.</summary>
    public string Path
    {
        get
        {
            Take();
            return _path!;
        }
    }

    /// <summary>Makes the input now, so <see cref="Digest"/> is that of the very bytes the parser is given.</summary>
    public void Take()
    {
        if (_take is null) return;
        var taken = _take();
        _take = null;
        (Digest, _path, _held, Changed, Note) = (taken.Digest, taken._path, taken._held, taken.Changed, taken.Note);
    }

    public void Dispose() => _held?.Dispose();
}

/// <summary>The input a parse read in place changed under it.</summary>
internal sealed class GrammarChangedException() : Exception("The published Baseline changed while it was parsed.");

/// <summary>Runs <c>pangloss batch --analyses</c> over a word list; a test replays a recording instead.</summary>
internal interface IRealizesIndexBuilder
{
    /// <summary>What a cached index depends on beyond the grammar and the words: the parser build.</summary>
    string Identity { get; }

    /// <summary>
    /// Returns the grammar's digest if it can be known without spawning a parser, copying files, or mutating the cache; otherwise null.
    /// </summary>
    string? PeekDigest(string grammarPath, string cacheRoot) => BatchInvocationEvidence.DigestSource(grammarPath);

    /// <summary>
    /// Fixes the grammar one query parses: its <see cref="PreparedGrammar.Digest"/> names what the parser reads (never the texts or anything else
    /// in the project) and <see cref="PreparedGrammar.Path"/> holds the very bytes that digest stands for, which a build must be given.
    /// <paramref name="cacheRoot"/> is the index cache, where a builder may remember digests.
    /// A builder with no parser to ask (a test's recording) answers with the digest of the file's bytes and its writing system store, and the file itself.
    /// </summary>
    PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken) =>
        new(BatchInvocationEvidence.DigestSource(grammarPath), grammarPath, null);

    /// <summary>
    /// The per-word time net, in milliseconds, a build of this builder runs under (<see cref="long.MaxValue"/> for none), or null for a builder that keeps no
    /// such record. The net is a safety stop and not part of <see cref="Identity"/>; a word that timed out under a shorter net than this one is parsed again.
    /// </summary>
    long? TimeNetMs => null;

    /// <summary>False for a builder that must never run, such as a Guide render's: a missing index is then refused, not built.</summary>
    bool CanBuild => true;

    /// <summary>
    /// The effective parser key (executable digest with <c>refuse-listed-stem-guesses</c> applied for <paramref name="grammarPath"/>)
    /// matching <c>AssessmentInvocations.EvidenceJson.ExecutableBytesSha256</c>, or null when unknown.
    /// </summary>
    string? ParserKeyFor(string grammarPath) => null;

    /// <summary>The work and time limits this builder runs under, or null when unknown.</summary>
    ParseLimitsUsed? Limits => null;

    /// <summary>
    /// Parses <paramref name="words"/> with the grammar and returns the path of the <c>--analyses</c> file; the caller deletes the folder around it.
    /// <paramref name="progress"/> hears (words done, words total) while the parse runs, for a builder that can tell.
    /// </summary>
    string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken);

    /// <summary>The same parse, telling <paramref name="notice"/> when it starts again.</summary>
    string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, Action<string> notice,
        CancellationToken cancellationToken) => Build(grammarPath, words, progress, cancellationToken);
}

/// <summary>The real builder: one <c>pangloss batch</c> child process with a few threads, under the given parse limits.</summary>
internal sealed class PanGlossIndexBuilder(string executable, ParseLimitsUsed limits, bool refusesListedStemGuesses = false)
    : IRealizesIndexBuilder
{
    // The batch options that can change an answer; the time net is not one.
    private readonly string[] _answerOptions = ["--work-cap", limits.Work.ToWorkCapArgument(), "--morph-spans", "--rules-fired"];

    /// <summary>The net a timed-out word last ran under: the second pass's when there is one, else the first's.</summary>
    public long? TimeNetMs => (limits.SecondPass is { } second ? second.TimeoutMs : limits.TimeoutMs) is { } net ? net : long.MaxValue;

    public ParseLimitsUsed? Limits => limits;

    public string? ParserKeyFor(string grammarPath) =>
        ListedStemGuesses.ParserKey(ParserDigest(), refusesListedStemGuesses && ListedStemGuesses.GuessesRoots(grammarPath));

    // The variables PanGloss documents as changing which parses are found; the child gets them too.
    private static readonly string[] ParseSettingEnvironment = ["HC_RSL"];

    private static Dictionary<string, string> ParseSettings() => ParseSettingEnvironment
        .Select(name => (name, value: Environment.GetEnvironmentVariable(name))).Where(pair => pair.value is not null)
        .ToDictionary(pair => pair.name, pair => pair.value!);

    internal static bool HasParseSettingEnvironment() => ParseSettings().Values.Any(value => value.Length > 0);

    /// <summary>The parser's bytes, the batch options and the environment settings that shape an answer, so changing any rebuilds the index.</summary>
    public string Identity => _identity ??= "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        ListedStemGuesses.ParserKey(ParserDigest(), refusesListedStemGuesses) + "\n" + string.Join(' ', _answerOptions) + "\n" +
        (limits.SecondPass is { } pass ? "second-pass --work-cap " + pass.Work.ToWorkCapArgument() + "\n" : "") +
        string.Join(' ', ParseSettingEnvironment.Select(name => name + "=" + Environment.GetEnvironmentVariable(name))))));

    private string? _identity;

    private string? _parserDigest;

    private string ParserDigest() => _parserDigest ??= BatchInvocationEvidence.DigestFile(executable);

    /// <summary>
    /// A project state seen first has its grammar digest asked of <c>pangloss import --digest</c>, which writes no grammar. <c>pangloss batch</c>
    /// reads the project itself, in place when it is a published Baseline, else from a copy; a state whose digest <see cref="GrammarDigestMemo"/>
    /// remembers is not asked again. A digest the parser could not make from a whole read, or one of a project that changed meanwhile, is not
    /// remembered, and a private copy digested by itself is parsed. A grammar that is already a snapshot, or any other file, is copied into a
    /// private folder as it was read, and digested from that copy.
    /// </summary>
    public string? PeekDigest(string grammarPath, string cacheRoot)
    {
        try
        {
            var extension = Path.GetExtension(grammarPath);
            if (extension.Equals(".fwdata", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".fwbackup", StringComparison.OrdinalIgnoreCase))
            {
                var identity = SourceIdentity(grammarPath);
                return identity is null ? null : GrammarDigestMemo.Peek(cacheRoot, identity);
            }
            if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!File.Exists(grammarPath))
                return null;
            using var stream = File.OpenRead(grammarPath);
            return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(grammarPath);
        if (!extension.Equals(".fwdata", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".fwbackup", StringComparison.OrdinalIgnoreCase))
            return CopiedFile(grammarPath, extension, cancellationToken);
        PreparedGrammar Deferred(string identity, string digest) =>
            new(digest, () => Unexported(grammarPath, cacheRoot, identity, digest, cancellationToken));
        var identity = SourceIdentity(grammarPath);
        if (identity is not null && GrammarDigestMemo.Read(cacheRoot, identity) is { } remembered) return Deferred(identity, remembered);
        var stamp = GrammarDigestMemo.StampOf(grammarPath);
        var (digest, whole) = DigestOf(grammarPath, cancellationToken);
        // A project saved while it was read, or read only in part, has no digest that stands for these bytes.
        if (!whole || identity is null || identity != SourceIdentity(grammarPath) || stamp != GrammarDigestMemo.StampOf(grammarPath))
            return Copied(grammarPath, cacheRoot, null, null, cancellationToken);
        GrammarDigestMemo.Write(cacheRoot, identity, digest);
        return Deferred(identity, digest);
    }

    private PreparedGrammar CopiedFile(string grammarPath, string extension, CancellationToken cancellationToken)
    {
        var held = ScratchCopies.Lend("realizes-grammar-file");
        try
        {
            var bytes = File.ReadAllBytes(grammarPath);
            var input = Path.Combine(held.Path, "grammar" + extension);
            File.WriteAllBytes(input, bytes);
            var digest = extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                ? DigestOf(input, cancellationToken).Digest
                : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
            return new(digest, input, held);
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    // Set once a file read in place has changed, so it is then parsed from a copy.
    private bool _copyOnly;

    private static bool IsPublishedBaseline(string path) => MachineScope.FullPath(path).StartsWith(
        MachineScope.FullPath(MotifDataPaths.Baselines(RunnerOptions.ResolveRoot())) + Path.DirectorySeparatorChar, HostPaths.Comparison);

    // A published Baseline is written once, so it is parsed in place, leased against release.
    private PreparedGrammar Unexported(string projectPath, string cacheRoot, string identity, string remembered,
        CancellationToken cancellationToken)
    {
        if (!_copyOnly && IsPublishedBaseline(projectPath) &&
            AssessmentRunLock.AcquireForBaseline(projectPath, cancellationToken) is { } lease)
        {
            var stamp = GrammarDigestMemo.StampOf(projectPath);
            if (SourceIdentity(projectPath) == identity)
                return new(remembered, projectPath, lease,
                    () => _copyOnly = SourceIdentity(projectPath) != identity || stamp != GrammarDigestMemo.StampOf(projectPath));
            lease.Dispose();
        }
        return Copied(projectPath, cacheRoot, identity, remembered, cancellationToken);
    }

    // Copies read only in part, whose answers belong to the digest of that part.
    private readonly HashSet<string> _readInPart = new(HostPaths.Comparer);

    // A live project can be saved during the parse, so the parser gets a copy, digested by what it holds.
    private PreparedGrammar Copied(string projectPath, string cacheRoot, string? identity, string? remembered,
        CancellationToken cancellationToken)
    {
        ScratchFolder? folder = null;
        var kept = false;
        var unreadable = new List<string>();
        try
        {
            folder = RamScratch.LendForCopy("realizes-grammar", projectPath);
            var copy = Path.Combine(folder.Path, Path.GetFileName(projectPath));
            ScratchCopies.CopyFile(projectPath, copy);
            var store = new DirectoryInfo(Path.Combine(Path.GetDirectoryName(MachineScope.FullPath(projectPath))!, "WritingSystemStore"));
            if (store.Exists)
            {
                var into = Directory.CreateDirectory(Path.Combine(folder.Path, store.Name)).FullName;
                // The parser reads past a writing system it cannot open, so the copy goes without that one.
                foreach (var file in store.GetFiles("*.ldml"))
                    if (CanOpen(file.FullName, cancellationToken)) ScratchCopies.CopyFile(file.FullName, Path.Combine(into, file.Name));
                    else unreadable.Add(file.Name);
            }
            // A copy without a file has the identity and digest of a project that lacks it, so neither is remembered.
            var held = unreadable.Count == 0 ? SourceIdentity(copy) : null;
            var digest = identity is not null && held == identity ? remembered : held is null ? null : GrammarDigestMemo.Read(cacheRoot, held);
            if (digest is null)
            {
                (digest, var whole) = DigestOf(copy, cancellationToken);
                if (!whole) _readInPart.Add(copy);
                else if (held is not null) GrammarDigestMemo.Write(cacheRoot, held, digest);
            }
            var prepared = new PreparedGrammar(digest, copy, folder)
            {
                Note = unreadable.Count == 0 ? null : UnreadableNote(unreadable),
            };
            kept = true;
            return prepared;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new RealizesIndexException($"The project could not be copied to be parsed: {exception.Message}");
        }
        finally
        {
            if (!kept) folder?.Dispose();
        }
    }

    private static readonly TimeSpan SharingRetry = TimeSpan.FromSeconds(2);

    // Another program may hold a file for a moment, so a failed open is tried again before the file is left out.
    private static bool CanOpen(string path, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var opened = File.OpenRead(path);
                return true;
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) when (waited.Elapsed < SharingRetry)
            {
                cancellationToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(100));
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (IOException) { return false; }
        }
    }

    private static string UnreadableNote(IReadOnlyList<string> files) =>
        $"The writing system file {string.Join(", ", files.Order(StringComparer.Ordinal).Select(file => "WritingSystemStore/" + file))} " +
        "could not be opened, so the grammar was read without it and words may parse differently. Close any program that holds " +
        "the file, or give yourself permission to read it, and run the query again.";

    private string? SourceIdentity(string projectPath) => GrammarDigestMemo.IdentityOf(projectPath, ParserDigest, ParseSettings());

    // The grammar's digest, and whether the parser read the whole of it; one that cannot say is taken for a part.
    private (string Digest, bool Whole) DigestOf(string grammarPath, CancellationToken cancellationToken) =>
        ReadGrammarDigest(executable, grammarPath, "realizes-digest", cancellationToken, ParseSettings());

    /// <summary>The grammar's digest as <c>pangloss import --digest</c> prints it, and whether it read the whole grammar.</summary>
    /// <param name="executable">The parser executable to run without a machine slot.</param>
    /// <param name="grammarPath">The project or snapshot file whose grammar is digested.</param>
    /// <param name="label">The parser invocation label.</param>
    /// <param name="cancellationToken">Cancels the parser run.</param>
    /// <param name="environmentSet">Optional environment overrides for the parser process.</param>
    /// <param name="cap">The longest the run may take; null allows a query's safety net.</param>
    internal static (string Digest, bool Whole) ReadGrammarDigest(string executable, string grammarPath, string label,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? environmentSet = null,
        TimeSpan? cap = null)
    {
        var answered = Run(executable, new PanGlossRequest.ImportDigest(grammarPath) { EnvironmentSet = environmentSet },
            label, "grammar digest", cap ?? ParseRunLimits.SecondPassFallbackNet, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(answered.Output);
            var root = document.RootElement;
            var semantics = root.GetProperty("grammarDigestSemantics").GetString();
            if (semantics != PanGlossInterfaceVersions.GrammarDigestSemantics)
                throw new RealizesIndexException($"pangloss import --digest follows the rule '{semantics}', and Motif requires " +
                    $"'{PanGlossInterfaceVersions.GrammarDigestSemantics}'. Update PanGloss and Motif together.");
            var digest = root.GetProperty("grammarDigest").GetString();
            if (!GrammarDigestMemo.IsDigest(digest))
                throw new RealizesIndexException("pangloss import --digest printed no SHA-256 grammar digest.");
            return (digest!, root.GetProperty("complete").ValueKind == JsonValueKind.True);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new RealizesIndexException("pangloss import --digest printed an answer Motif cannot read: " + Tail(answered.Output));
        }
    }

    // Takes no machine slot, so a query does not wait behind a running Trial or Assess.
    private PanGlossOutcome.Completed Run(PanGlossRequest request, string label, string product, TimeSpan cap,
        CancellationToken cancellationToken) =>
        Run(executable, request, label, product, cap, cancellationToken);

    private static PanGlossOutcome.Completed Run(string executable, PanGlossRequest request, string label, string product,
        TimeSpan cap, CancellationToken cancellationToken)
    {
        PanGlossOutcome outcome;
        try
        {
            outcome = PanGlossInvoker.RunUnadmittedAsync(executable, request, label, cancellationToken, cap).GetAwaiter().GetResult();
        }
        catch (FileNotFoundException missing) { throw new RealizesIndexException(missing.Message); }
        if (outcome is PanGlossOutcome.Completed completed) return completed;
        if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
        throw new RealizesIndexException(RefusalText(request, product, outcome)) { MemoryShortage = MemoryShortage(outcome) };
    }

    /// <summary>What the index says about a parser run that did not complete.</summary>
    internal static string RefusalText(PanGlossRequest request, string product, PanGlossOutcome outcome)
    {
        var command = request.Subcommand;
        return outcome switch
        {
            PanGlossOutcome.Refused refused => $"pangloss {command} exited {refused.ExitCode} and wrote no {product}. " + Tail(refused.StandardError),
            PanGlossOutcome.Incomplete { TerminationUnconfirmed: true } =>
                $"pangloss {command} was still running after it was stopped, so the cancel is not complete.",
            PanGlossOutcome.Incomplete { WordsUnparsed: true } incomplete => incomplete.Detail,
            PanGlossOutcome.Incomplete { Cause: PanGlossIncompleteCause.InvalidEvidence } incomplete => $"pangloss {command} exited 0 and wrote no {product}. " + Tail(incomplete.StandardError),
            PanGlossOutcome.MemoryLimit memory => $"pangloss {command} was stopped by the memory ceiling and wrote no result. " + memory.Kill.Describe(),
            // Only a batch can be stopped for silence, and that message names it; an import has only its deadline.
            PanGlossOutcome.TimedOut timedOut when request is not PanGlossRequest.Batch =>
                $"pangloss {command} did not finish within {timedOut.Cap.TotalSeconds:0} s, so it was stopped and wrote no result.",
            PanGlossOutcome.Unavailable { StartFailure: { } reason } => $"pangloss {command} did not start: {reason}",
            _ => outcome.Message,
        };
    }

    public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
        Build(grammarPath, words, progress, _ => { }, cancellationToken);

    /// <summary>
    /// Parses in memory where there is room. A parse that memory could not hold is discarded whole and run once more on disk.
    /// </summary>
    public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, Action<string> notice,
        CancellationToken cancellationToken)
    {
        RequireBatchVersion();
        if (TryMemoryFolder(words.Count) is { } memory)
        {
            try { return BuildIn(memory, grammarPath, words, progress, cancellationToken); }
            catch (Exception exception) when (ShortageOf(exception) is { } why)
            {
                notice($"{why} while the parse files were held in memory, so the parse starts again on disk.");
            }
        }
        return BuildIn(DiskFolder(), grammarPath, words, progress, cancellationToken);
    }

    // Both passes in one folder, which a failure removes with everything the parser wrote there.
    private string BuildIn(string folder, string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress,
        CancellationToken cancellationToken)
    {
        var analyses = Path.Combine(folder, "analyses.jsonl");
        var kept = false;
        try
        {
            RunBatch(grammarPath, words, limits.Work, limits.TimeoutMs, progress, folder, cancellationToken);
            // As a Trial does, the stopped words are parsed again under the second pass's limits.
            if (limits.SecondPass is { } second && StoppedWords(analyses) is { Count: > 0 } stopped)
                RunBatch(grammarPath, stopped, second.Work, second.TimeoutMs, null,
                    Directory.CreateDirectory(SecondPassFolder(analyses)).FullName, cancellationToken);
            kept = true;
            return analyses;
        }
        finally
        {
            if (!kept) DiscardBatch(analyses);
        }
    }

    private static string? ShortageOf(Exception exception) => exception switch
    {
        RealizesIndexException failed => failed.MemoryShortage,
        IOException full when NoRoom(full.Message) => MemoryFilled,
        _ => null,
    };

    private const string MemoryFilled = "Memory ran out of room";

    private static bool NoRoom(string words) =>
        PanGlossOutcome.RanOutOfRoom(words) || words.Contains("No space left on device", StringComparison.Ordinal);

    // Files in memory count against the parser's ceiling, and the system ends a process for memory by SIGKILL.
    internal static string? MemoryShortage(PanGlossOutcome outcome)
    {
        const string Stopped = "The parser was stopped for memory";
        return outcome switch
        {
            PanGlossOutcome.MemoryLimit => Stopped,
            PanGlossOutcome.Refused { TerminationSignal: 9 } => Stopped,
            PanGlossOutcome.Refused { FailureCategory: JobFailureCategory.OutOfMemory } => Stopped,
            PanGlossOutcome.Refused refused when NoRoom(refused.StandardError) || NoRoom(refused.StandardOutput) => MemoryFilled,
            PanGlossOutcome.Unavailable unstaged when NoRoom(unstaged.Detail) => MemoryFilled,
            PanGlossOutcome.Incomplete unfinished when NoRoom(unfinished.Detail) => MemoryFilled,
            _ => null,
        };
    }

    /// <summary>The words an <c>--analyses</c> file answers as capped or timed out.</summary>
    internal static List<string> StoppedWords(string analysesPath)
    {
        var stopped = new List<string>();
        foreach (var line in Utf8Lines.Of(analysesPath))
        {
            if (Utf8Lines.IsBlank(line.Span)) continue;
            var row = BatchRow.Read(line.Span);
            if ((row.Capped || row.TimedOut) && row.Word is { } word) stopped.Add(word);
        }
        return stopped;
    }

    private void RunBatch(string grammarPath, IReadOnlyList<string> words, ParserWorkLimit work, int? wordTimeoutMs, Action<int, int>? progress,
        string folder, CancellationToken cancellationToken)
    {
        var analyses = Path.Combine(folder, "analyses.jsonl");
        using var watching = new CancellationTokenSource();
        Task? watcher = null;
        var batch = new PanGlossRequest.Batch(grammarPath, words,
            wordTimeoutMs is { } net ? TimeSpan.FromMilliseconds(net) : null, work)
        {
            CollectAnalyses = true,
            CollectMorphSpans = true,
            RefuseListedStemGuesses = refusesListedStemGuesses,
            ThreadCount = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            WorkDirectory = folder,
            EnvironmentSet = ParseSettings(),
            // Stopped only when silent, never for taking long.
            StallWindow = ParseRunLimits.BatchStallWindow(wordTimeoutMs),
            OnDispatched = progress is null ? null
                : (_, _) => watcher = ReportProgress(Path.Combine(folder, "out.tsv"), words, progress, watching.Token),
        };
        try
        {
            var parsed = Run(batch, "realizes-batch", "analyses", Timeout.InfiniteTimeSpan, cancellationToken);
            // A digest of a whole grammar must not take the answers of a part of it.
            if (!Path.GetExtension(grammarPath).Equals(".json", StringComparison.OrdinalIgnoreCase) && parsed.ReadInPart &&
                !_readInPart.Contains(grammarPath))
                throw new RealizesIndexException("pangloss batch could not read the project's writing systems, so its answers are not kept.");
        }
        finally
        {
            watching.Cancel();
            watcher?.GetAwaiter().GetResult();
        }
    }

    // The folders lent to builds, each held until its batch is discarded.
    private static readonly ConcurrentDictionary<string, ScratchFolder> Lent = new(HostPaths.Comparer);

    // The least parser memory ceiling that leaves the parser room for its files beside itself.
    private const ulong CeilingForMemoryFiles = 4UL << 30;

    // In memory, as a parse's files are read once and deleted; null where they belong on disk.
    private static string? TryMemoryFolder(int words)
    {
        try
        {
            if (PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Small) is { } ceiling && ceiling < CeilingForMemoryFiles)
            {
                RamScratch.SweepDead();
                return null;
            }
        }
        // An unreadable setting keeps the files on disk.
        catch (PanGlossMemoryLimitSettingException)
        {
            RamScratch.SweepDead();
            return null;
        }
        if (RamScratch.TryLendForBatch(words) is not { } lent) return null;
        Lent[lent.Path] = lent;
        return lent.Path;
    }

    // Lent, so a sweep sees the owner's lock even from where this process's number means nothing.
    internal static string DiskFolder()
    {
        var lent = ScratchCopies.Lend("realizes-index");
        Lent[lent.Path] = lent;
        return lent.Path;
    }

    /// <summary>Deletes the folder around an analyses file a build returned.</summary>
    internal static void DiscardBatch(string analysesPath)
    {
        var folder = Path.GetDirectoryName(analysesPath)!;
        if (Lent.TryRemove(folder, out var lent)) lent.Dispose();
        else TryDelete(folder);
    }

    private static string SecondPassFolder(string analysesPath) => Path.Combine(Path.GetDirectoryName(analysesPath)!, "again");

    /// <summary>Where the second pass's lines are, beside the first pass's <paramref name="analysesPath"/>; the file may not exist.</summary>
    internal static string SecondPassAnalyses(string analysesPath) => Path.Combine(SecondPassFolder(analysesPath), "analyses.jsonl");

    /// <summary>Throws the typed refusal when the parser is too old to run <c>batch</c>.</summary>
    private void RequireBatchVersion()
    {
        string version;
        try { version = ParserExecutableIdentity.CheckVersion(executable).Version; }
        catch (AssessorUnavailableException exception) { throw new RealizesIndexException(exception.Message); }
        if (PanGlossInterfaceVersions.BatchVersionRefusal(version) is { } tooOld) throw new RealizesIndexException(tooOld);
    }

    // Counts the finished rows once a second and republishes them as the heartbeat.
    private static Task ReportProgress(string path, IReadOnlyList<string> words, Action<int, int> progress, CancellationToken stop)
    {
        var reader = new BatchProgressReader(words);
        return RealLane.Instance.Watch("realprog", TimeSpan.FromSeconds(1), () =>
        {
            // Republished even when no word finished, so a slow word is not a silent holder.
            var done = reader.Read(path)?.Completed ?? 0;
            try { progress(done, words.Count); } catch (Exception) { }
            return true;
        }, stop);
    }

    private static string Tail(string text) => text.Length <= 400 ? text.Trim() : "..." + text[^400..].Trim();

    internal static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>An index with how it was got, and the digest of the grammar it answers for.</summary>
internal sealed record ParseIndexAt(RealizesParseIndex Index, bool Built, double Seconds, string GrammarDigest)
{
    /// <summary>How many words came from the stored parse (other word lists, this list's cached index, or saved Assessments) instead of being parsed.</summary>
    public int Borrowed { get; init; }

    /// <summary>How many words were hydrated in memory from matching saved Assessment rows (without spans or slots).</summary>
    public int FromAssessment { get; init; }

    /// <summary>What an answer from this index must say about how the grammar was read, or null.</summary>
    public string? Note { get; init; }
}

/// <summary>
/// The parse index of a corpus, kept under the user's Motif folder and keyed by what the parser reads: the grammar's content (not the
/// project's texts, nor the file's name or place), the corpus's word types, the parser build and the batch options that shape an answer.
/// An entry is shared by every project copy with the same grammar, so there is one tier, held under a size cap and evicted by last use.
/// </summary>
internal static class RealizesParseIndexCache
{
    /// <summary>Where the indexes are kept.</summary>
    public static string DefaultRoot => MotifDataPaths.RealizesParseIndexCache;

    /// <summary>The word types as the index keys them: NFD, one per type, in the caller's order, whatever normalization the caller read them in.</summary>
    internal static List<string> Keys(IEnumerable<string> words) =>
        [.. words.Select(WordTypeKey.Of).Distinct(StringComparer.Ordinal)];

    /// <summary>The file name for one grammar digest, parser identity, resolved casing culture and word list, in that order.</summary>
    public static string KeyFor(string grammarDigest, IEnumerable<string> words, string parserIdentity,
        string? vernacularWritingSystem = null) =>
        $"{SharedPrefix(grammarDigest, parserIdentity, vernacularWritingSystem)}{CorpusKey(words, vernacularWritingSystem)}.{RealizesParseIndex.FileTag}.gz";

    // What every index that can lend a row to another has in common.
    private static string SharedPrefix(string grammarDigest, string parserIdentity, string? vernacularWritingSystem) =>
        $"{Bare(grammarDigest)[..16]}-{Bare(parserIdentity)[..16]}-{CultureKey(vernacularWritingSystem)}_";

    private static string CultureKey(string? vernacularWritingSystem) =>
        RealizesParseIndex.ResolveCulture(vernacularWritingSystem).Name is { Length: > 0 } name ? name : "inv";

    private static string CorpusKey(IEnumerable<string> words, string? vernacularWritingSystem = null)
    {
        var culture = RealizesParseIndex.ResolveCulture(vernacularWritingSystem).Name;
        var payload = string.Join("\n", Keys(words).Order(StringComparer.Ordinal));
        if (culture.Length > 0) payload += "\n\0ws=" + culture;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16];
    }

    /// <summary>Reads the project's default vernacular writing system tag from a saved <c>.fwdata</c> file, or null.</summary>
    internal static string? TryReadDefaultVernacular(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
            !path.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            return FwDataIdentityReader.Read(path).WritingSystems
                .FirstOrDefault(ws => ws.Kind == WritingSystemKind.Vernacular && ws.IsDefault)?.Id;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// The most bytes of indexes kept in one cache folder. An index is 3 to 30 MB compressed; this holds about a dozen of the largest and a few dozen
    /// of the usual size, which covers the live grammar, a Baseline and a few Proposals for a few languages, and stays small enough for a laptop.
    /// </summary>
    internal const long KeepBytes = 384L * 1024 * 1024;

    /// <summary>The most indexes kept in one cache folder, so a run of tiny indexes (tests, small corpora) cannot pile up past the byte cap unseen.</summary>
    internal const int KeepIndexes = 48;

    /// <summary>The folder under the cache root that holds the indexes of twin batches; it counts toward the same cap as the corpus indexes beside it.</summary>
    internal const string TwinsFolder = "twins";

    /// <summary>
    /// Deletes all but the most recently used <paramref name="keep"/> digest entries, and the least recently used indexes until the cache (<paramref name="root"/> and its <see cref="TwinsFolder"/>, together) is within
    /// <see cref="KeepBytes"/> and <see cref="KeepIndexes"/>, never the one just <paramref name="written"/>, and stale temporary, lock and holder files
    /// of <paramref name="root"/>; each delete is its own best effort. Indexes named by an earlier key age out here like any other file.
    /// </summary>
    internal static void Prune(string root, string written, Action<FileInfo>? delete = null, long keepBytes = KeepBytes, int keep = KeepIndexes)
    {
        delete ??= file => file.Delete();
        void Try(FileInfo file)
        {
            try { delete(file); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            var directory = new DirectoryInfo(root);
            var pool = directory.Name == TwinsFolder && directory.Parent is { } parent ? parent : directory;
            var twins = new DirectoryInfo(Path.Combine(pool.FullName, TwinsFolder));
            var all = pool.EnumerateFiles("*.gz").Concat(twins.Exists ? twins.EnumerateFiles("*.gz") : []).ToList();
            var kept = all.Where(file => file.FullName == written).ToList();
            var bytes = kept.Sum(file => file.Length);
            var count = kept.Count;
            foreach (var other in all.Where(file => file.FullName != written).OrderByDescending(file => file.LastWriteTimeUtc))
            {
                if (count < keep && bytes + other.Length <= keepBytes)
                {
                    count++;
                    bytes += other.Length;
                }
                else Try(other);
            }
            foreach (var entry in pool.EnumerateFiles("*" + GrammarDigestMemo.Extension).OrderByDescending(file => file.LastWriteTimeUtc).Skip(keep).ToList()) Try(entry);
            foreach (var marker in directory.EnumerateFiles("*.retried").Concat(directory.EnumerateFiles("*.net")).Where(file => !File.Exists(file.FullName[..^(file.Extension.Length)])).ToList()) Try(marker);
            var stale = DateTime.UtcNow.AddDays(-1);
            foreach (var orphan in directory.EnumerateFiles("*.tmp").Concat(directory.EnumerateFiles("*.lock")).Concat(directory.EnumerateFiles("*.holder")).Concat(directory.EnumerateFiles("*.wait.*")).Where(file => file.LastWriteTimeUtc < stale).ToList())
                // Old is not free: deleting a held lock would let a second build start.
                if (orphan.Extension != ".lock" || BuildLock.IsFree(orphan.FullName)) Try(orphan);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The words the machine decided: the batch never answered them (a crash, a lost line), or they timed out, which depends on the load of the
    /// machine that parsed them. The index is kept with them marked by their status. An unanswered word is parsed again once per index
    /// (<paramref name="unanswered"/> is false once it was); a timed-out word is parsed again on every hit, whatever the time net, so a gate never
    /// serves another run's load as fact. A capped word is deterministic under the same grammar and limits and is never parsed again.
    /// <paramref name="timedOut"/> false leaves the timed-out words to the caller that has just parsed them again.
    /// </summary>
    internal static List<string> TransientWords(RealizesParseIndex index, bool timedOut = true, bool unanswered = true) =>
        [.. index.Words.Where(word => (unanswered && word.Value.Status == IndexedStatus.Failed) || (timedOut && word.Value.Status is IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut)).Select(word => word.Key)];

    /// <summary>Beside the index until it is rewritten: its unanswered words were parsed again once.</summary>
    private static string RetriedMarker(string path) => path + ".retried";

    private static bool Retried(string path) => File.Exists(RetriedMarker(path));

    private static void MarkRetried(string path)
    {
        try { File.WriteAllBytes(RetriedMarker(path), []); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static RealizesParseIndex? TryRead(string path, Action<string> notice)
    {
        if (!File.Exists(path)) return null;
        string? why = null;
        try
        {
            using var stream = File.OpenRead(path);
            if (RealizesParseIndex.Read(stream) is { } cached)
            {
                // A hit counts as a use, so the files kept are the most recently used.
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                return cached;
            }
            why = "it is not a parse index";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or FormatException or UnauthorizedAccessException)
        {
            why = exception.Message;
        }
        notice($"discarding the cached parse index {Path.GetFileName(path)} ({why}); rebuilding it");
        try { File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>The refusal for an index that is not built where a build is not allowed.</summary>
    internal static SIL.Motif.Contract.Commands.Refusal ColdRefusal(
        string path,
        int? unparsedWords = null,
        int? totalWords = null,
        string? side = null,
        bool forNoParse = false)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["index"] = Path.GetFileName(path),
        };
        if (unparsedWords is { } missing && totalWords is { } total)
        {
            var saved = Math.Max(0, total - missing);
            facts["unparsedWords"] = missing.ToString(CultureInfo.InvariantCulture);
            facts["totalWords"] = total.ToString(CultureInfo.InvariantCulture);
            facts["savedWords"] = saved.ToString(CultureInfo.InvariantCulture);
        }
        if (side is not null) facts["side"] = side;
        if (forNoParse)
            facts["next"] = "rerun without --no-parse, or run `motif assess <fwdata> --words <file> --no-background`";
        var message = forNoParse && unparsedWords is { } unparsed && totalWords is { } totalCount
            ? $"no parse run (--no-parse): {unparsed:N0} of {totalCount:N0} word type(s) have no saved readings on the current grammar, parser build and work limit."
            : "parse index not built: this query reads the parse of the corpus, and a render never builds one.";
        return new(SIL.Motif.Contract.Commands.RefusalCodes.QueryParseIndexCold,
            SIL.Motif.Contract.Responses.FailureReason.Refused, message, facts);
    }

    /// <summary>The one file, directly under the cache root, that holds the seconds per word type of the last build here.</summary>
    internal const string BuildRateFile = "build-rate";

    /// <summary>A build of fewer word types than this is dominated by start-up and does not set the rate.</summary>
    internal const int MinTypesForRate = 200;

    /// <summary>What the last build here predicts for <paramref name="types"/> word types; no number when no build has been measured.</summary>
    internal static string EstimateText(string rateFile, int types)
    {
        try
        {
            if (File.Exists(rateFile) && double.TryParse(File.ReadAllText(rateFile).Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var perType) && double.IsFinite(perType) && perType > 0)
            {
                var total = perType * types;
                return $"about {(total < 90 ? $"{total:N0} s" : $"{total / 60:N1} min")} by the last build on this machine ({perType * 1000:N1} ms per word type); it varies with the grammar and the load";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return "no estimate: no build has been measured on this machine yet, and the time depends on the grammar";
    }

    private static void RecordRate(string rateFile, double seconds, int types)
    {
        if (types < MinTypesForRate || !double.IsFinite(seconds) || seconds <= 0) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(rateFile)!);
            var temporary = rateFile + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temporary, (seconds / types).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            try { File.Move(temporary, rateFile, true); }
            catch { try { File.Delete(temporary); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } throw; }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string Bare(string digest) => digest[(digest.IndexOf(':') + 1)..];

    /// <summary>The cached index when one exists for this grammar, word list and parser build; null otherwise, and nothing is built.</summary>
    public static RealizesParseIndex? TryLoad(string root, string grammarPath, IReadOnlyList<string> words, IRealizesIndexBuilder builder,
        CancellationToken cancellationToken, string? vernacularWritingSystem = null)
    {
        words = Keys(words);
        vernacularWritingSystem ??= TryReadDefaultVernacular(grammarPath);
        try
        {
            using var grammar = builder.Prepare(grammarPath, root, cancellationToken);
            var path = Path.Combine(root, KeyFor(grammar.Digest, words, builder.Identity, vernacularWritingSystem));
            if (grammar.Note is not null) return null;
            if (!File.Exists(path))
            {
                var lent = Settled(root, grammar.Digest, builder.Identity, vernacularWritingSystem, words);
                return words.Count > 0 && lent.Count == words.Count ? new RealizesParseIndex(lent) : null;
            }
            using var stream = File.OpenRead(path);
            return RealizesParseIndex.Read(stream);
        }
        // A grammar that cannot be read or imported has no stored parse; a lookup never fails for it.
        catch (Exception exception) when (exception is IOException or InvalidDataException or RealizesIndexException) { return null; }
    }

    /// <summary>
    /// The cached index, or one built now, with the digest of the grammar it answers for (the revision a caller measured at). <paramref name="notice"/>
    /// hears before a slow build starts and, while another query holds the build, who holds it, how far it is and where this query stands.
    /// <paramref name="project"/> names the project for that notice. A cached index that holds unanswered words has just those parsed once more, where a builder
    /// may run, and is written back when one answered; a busy build or a failed parse returns it as it is, its words still marked.
    /// A stored index of <paramref name="covering"/>, a larger word list, answers instead when every one of <paramref name="words"/> finished in it.
    /// A list with no stored index takes each settled word from the indexes of other lists and parses only the rest.
    /// An empty word list prepares the grammar and parses nothing. <paramref name="known"/> spares reading those lists again. With
    /// <paramref name="storedOnly"/> nothing is parsed, and a word with no stored row is absent from the answer.
    /// </summary>
    public static ParseIndexAt GetOrBuild(string root, string grammarPath, IReadOnlyList<string> words,
        IRealizesIndexBuilder builder, Action<string> notice, CancellationToken cancellationToken, string? project = null, BuildWaiting? waiting = null,
        IReadOnlyList<string>? covering = null, string? vernacularWritingSystem = null, StoredRows? known = null, bool storedOnly = false,
        Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, IndexedWord>>? assessmentFallback = null,
        string? side = null, bool forNoParse = false)
    {
        ParseIndexAt Once() => GetOrBuildOnce(root, grammarPath, words, builder, notice, cancellationToken, project, waiting, covering, vernacularWritingSystem,
            known, storedOnly, assessmentFallback, side, forNoParse);
        try { return Once(); }
        catch (GrammarChangedException changed)
        {
            notice(changed.Message + " Its answers are discarded and it is parsed again.");
            return Once();
        }
    }

    /// <summary>
    /// Reads an already-cached index for <paramref name="words"/> strictly read-only: never acquires a build lock, never spawns PanGloss,
    /// never copies files, and never touches timestamps or deletes corrupt cache entries. Returns null when absent, uncached, or unreadable.
    /// </summary>
    internal static RealizesParseIndex? TryPeek(string root, string grammarPath, IReadOnlyList<string> words,
        IRealizesIndexBuilder builder, CancellationToken cancellationToken, string? vernacularWritingSystem = null)
    {
        try
        {
            _ = cancellationToken;
            var keyed = Keys(words);
            if (keyed.Count == 0 || !Directory.Exists(root)) return null;
            vernacularWritingSystem ??= TryReadDefaultVernacular(grammarPath);
            var digest = builder.PeekDigest(grammarPath, root);
            if (digest is null) return null;
            var path = Path.Combine(root, KeyFor(digest, keyed, builder.Identity, vernacularWritingSystem));
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            return RealizesParseIndex.Read(stream);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or FormatException or UnauthorizedAccessException or RealizesIndexException)
        {
            return null;
        }
    }

    /// <summary>The name a word list's index carries after the grammar, parser and casing it was parsed under.</summary>
    internal static string ListKey(string grammarPath, IReadOnlyList<string> words, string? vernacularWritingSystem, string? project) =>
        CorpusKey(Keys(words), Vernacular(grammarPath, vernacularWritingSystem, project));

    private static string? Vernacular(string grammarPath, string? given, string? project) =>
        given ?? TryReadDefaultVernacular(grammarPath) ?? TryReadDefaultVernacular(project);

    /// <summary>
    /// The rows of <paramref name="words"/> that stored indexes of this grammar, parser and casing already answer for good, whatever list each
    /// was built for. With <paramref name="listKey"/> naming a stored list, every row that list holds instead. Parses nothing; null when none can
    /// be told.
    /// </summary>
    internal static StoredRows? StoredWords(string root, string grammarPath, IReadOnlyList<string> words, IRealizesIndexBuilder builder,
        CancellationToken cancellationToken, string? vernacularWritingSystem = null, string? project = null, string? listKey = null)
    {
        vernacularWritingSystem = Vernacular(grammarPath, vernacularWritingSystem, project);
        try
        {
            if (!Directory.Exists(root) || !Directory.EnumerateFiles(root, $"*-{CultureKey(vernacularWritingSystem)}_*.{RealizesParseIndex.FileTag}.gz").Any())
                return null;
            using var grammar = builder.Prepare(grammarPath, root, cancellationToken);
            if (grammar.Note is not null) return null;
            var keyed = Keys(words);
            // The key comes from a cursor, so only the shape this cache writes reaches a file name.
            if (listKey is { Length: 16 } && listKey.All(char.IsAsciiHexDigitLower))
            {
                var named = Path.Combine(root, $"{SharedPrefix(grammar.Digest, builder.Identity, vernacularWritingSystem)}{listKey}.{RealizesParseIndex.FileTag}.gz");
                if (File.Exists(named))
                {
                    using var stream = File.OpenRead(named);
                    var wanted = keyed.ToHashSet(StringComparer.Ordinal);
                    if (RealizesParseIndex.Read(stream, (word, _) => wanted.Contains(word)) is { } list) return new StoredRows(grammar.Digest, list.Words);
                }
            }
            return new StoredRows(grammar.Digest, Settled(root, grammar.Digest, builder.Identity, vernacularWritingSystem, keyed));
        }
        // A lookup never fails a query: what it cannot tell is parsed, and the parse reports what is wrong.
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or RealizesIndexException) { return null; }
    }

    // The work cap is part of the name, so a capped word would stop there again; time and memory depend on the run.
    private static bool IsSettled(IndexedStatus status) => status is IndexedStatus.Ok or IndexedStatus.Capped or IndexedStatus.Unsegmentable;

    // Settled rows of the wanted words, newest file first until none is missing; a damaged file lends nothing.
    private static Dictionary<string, IndexedWord> Settled(string root, string grammarDigest, string parserIdentity, string? vernacularWritingSystem,
        IReadOnlyList<string> wanted)
    {
        var found = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
        var missing = wanted.ToHashSet(StringComparer.Ordinal);
        var pool = new IndexPool();
        List<FileInfo> files;
        try
        {
            files = [.. new DirectoryInfo(root).EnumerateFiles($"{SharedPrefix(grammarDigest, parserIdentity, vernacularWritingSystem)}*.{RealizesParseIndex.FileTag}.gz")
                .OrderByDescending(file => file.LastWriteTimeUtc)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return found; }
        foreach (var file in files)
        {
            if (missing.Count == 0) break;
            try
            {
                using var stream = file.OpenRead();
                var held = RealizesParseIndex.Read(stream, (word, status) => IsSettled(status) && missing.Contains(word), pool);
                if (held is null || held.Words.Count == 0) continue;
                foreach (var (word, answer) in held.Words)
                    if (missing.Remove(word)) found[word] = answer;
                // A file that lends is in use, so it is kept.
                file.LastWriteTimeUtc = DateTime.UtcNow;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException) { }
        }
        return found;
    }

    private static ParseIndexAt GetOrBuildOnce(string root, string grammarPath, IReadOnlyList<string> words, IRealizesIndexBuilder builder,
        Action<string> notice, CancellationToken cancellationToken, string? project, BuildWaiting? waiting, IReadOnlyList<string>? covering,
        string? vernacularWritingSystem, StoredRows? known, bool storedOnly,
        Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, IndexedWord>>? assessmentFallback,
        string? side, bool forNoParse)
    {
        words = Keys(words);
        vernacularWritingSystem = Vernacular(grammarPath, vernacularWritingSystem, project);
        var clock = Stopwatch.StartNew();
        var rateFile = Path.Combine(root, BuildRateFile);
        using var grammar = builder.Prepare(grammarPath, root, cancellationToken);
        string PathNow() => Path.Combine(root, KeyFor(grammar.Digest, words, builder.Identity, vernacularWritingSystem));
        var path = PathNow();
        ParseIndexAt At(RealizesParseIndex index, bool built) => new(index, built, Math.Round(clock.Elapsed.TotalSeconds, 1), grammar.Digest);
        // A grammar read only in part answers this query and no other: nothing is read from the cache or written to it.
        ParseIndexAt Unkept()
        {
            notice(grammar.Note!);
            if (words.Count == 0) return At(new RealizesParseIndex(new Dictionary<string, IndexedWord>()), false) with { Note = grammar.Note };
            if (!builder.CanBuild) throw new SIL.Motif.Contract.Query.QueryRefusalException(ColdRefusal(path, words.Count, words.Count, side, forNoParse));
            var parsed = builder.Build(grammar.Path, words, null, notice, cancellationToken);
            try
            {
                using var memoryScope = SIL.Motif.Host.MemoryBudget.Doing($"reading the parse of {words.Count} word types");
                return At(RealizesParseIndex.FromBatch(parsed, words, vernacularWritingSystem: vernacularWritingSystem), true) with { Note = grammar.Note };
            }
            finally { PanGlossIndexBuilder.DiscardBatch(parsed); }
        }
        if (grammar.Note is not null)
            return storedOnly ? At(new RealizesParseIndex(new Dictionary<string, IndexedWord>()), false) with { Note = grammar.Note } : Unkept();
        if (covering is not null && TryRead(Path.Combine(root, KeyFor(grammar.Digest, covering, builder.Identity, vernacularWritingSystem)), notice) is { } whole
            && words.All(word => whole.Get(word) is { Status: not (IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut or IndexedStatus.Failed) }))
            return At(whole, false) with { Borrowed = words.Count };
        if (words.Count == 0) return At(new RealizesParseIndex(new Dictionary<string, IndexedWord>()), false);
        var stored = TryRead(path, notice);
        if (storedOnly)
        {
            var held = stored ?? new RealizesParseIndex(Settled(root, grammar.Digest, builder.Identity, vernacularWritingSystem, words));
            var fromAssessmentCount = 0;
            if (assessmentFallback is not null)
            {
                var missingStored = words.Where(word => held.Get(word) is null).ToList();
                if (missingStored.Count > 0)
                {
                    var hydrated = assessmentFallback(grammar.Digest, missingStored);
                    if (hydrated.Count > 0)
                    {
                        var merged = new Dictionary<string, IndexedWord>(held.Words, StringComparer.Ordinal);
                        foreach (var (word, answer) in hydrated)
                            if (merged.TryAdd(word, answer)) fromAssessmentCount++;
                        held = new RealizesParseIndex(merged);
                    }
                }
            }
            return At(held, false) with { Borrowed = words.Count(word => held.Get(word) is not null), FromAssessment = fromAssessmentCount };
        }
        if (stored is { } candidate && !CoversAll(candidate, words)) stored = null;
        // A parse is due, so take the input now and key on what it really holds.
        var due = builder.CanBuild && (stored is null || HasWordsToParse(path, stored, builder));
        // With nothing stored the input is taken only after the wait, so a query that waits holds no copy.
        if (due && stored is not null)
        {
            var keyed = grammar.Digest;
            grammar.Take();
            if (grammar.Note is not null) return Unkept();
            if (grammar.Digest != keyed)
            {
                path = PathNow();
                stored = TryRead(path, notice);
                if (stored is { } reloaded && !CoversAll(reloaded, words)) stored = null;
            }
        }
        if (stored is { } hit0)
        {
            // Only a grammar already taken is parsed again, so nothing is stored under a key it was not read for.
            var (hit, widened) = due ? WidenTimeouts(root, path, hit0, grammar, grammarPath, project, builder, notice, waiting, cancellationToken, vernacularWritingSystem) : (hit0, 0);
            // Widening has just parsed the timed-out words again; this load does not parse them twice.
            var timedOut = widened == 0;
            var (final, reparsed) = due && TransientWords(hit, timedOut, !Retried(path)).Count > 0
                ? Reparse(root, path, hit, grammar, grammarPath, project, builder, notice, waiting, cancellationToken, timedOut, vernacularWritingSystem)
                : (hit, 0);
            var present = words.Count(word => final.Get(word) is not null);
            var reused = Math.Max(0, present - widened - reparsed);
            return At(final, false) with { Borrowed = reused };
        }
        while (true)
        {
            var lent = known?.Digest == grammar.Digest
                ? words.Where(known.Words.ContainsKey).ToDictionary(word => word, word => known.Words[word], StringComparer.Ordinal)
                : Settled(root, grammar.Digest, builder.Identity, vernacularWritingSystem, words);
            IReadOnlyList<string> missing = lent.Count == 0 ? words : [.. words.Where(word => !lent.ContainsKey(word))];
            // Hydrate missing words in memory from matching saved Assessments (never written into *.v11.gz).
            var fromAssessment = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
            if (missing.Count > 0 && assessmentFallback is not null)
            {
                var hydrated = assessmentFallback(grammar.Digest, missing);
                foreach (var (word, answer) in hydrated)
                    if (!lent.ContainsKey(word)) fromAssessment[word] = answer;
                if (fromAssessment.Count > 0)
                    missing = [.. missing.Where(word => !fromAssessment.ContainsKey(word))];
            }
            if (missing.Count == 0)
            {
                var combined = fromAssessment.Count == 0 ? lent : MergeRows(lent, fromAssessment);
                return At(new RealizesParseIndex(combined), false) with
                {
                    Borrowed = combined.Count,
                    FromAssessment = fromAssessment.Count,
                };
            }
            if (!builder.CanBuild) throw new SIL.Motif.Contract.Query.QueryRefusalException(ColdRefusal(path, missing.Count, words.Count, side, forNoParse));
            Directory.CreateDirectory(root);
            using var buildLock = BuildLock.Acquire(path, grammarPath, project, missing.Count, notice, waiting ?? BuildWaiting.Default, cancellationToken);
            // The process that held the lock may have written the index while this one waited.
            if (buildLock is not null && TryRead(path, notice) is { } built && CoversAll(built, words))
                return At(built, false) with { Borrowed = words.Count(word => built.Get(word) is not null) };
            var keyed = grammar.Digest;
            grammar.Take();
            if (grammar.Note is not null) return Unkept();
            if (grammar.Digest != keyed)
            {
                path = PathNow();
                continue;
            }
            notice($"building parse index for {missing.Count} word types (one-off per grammar content, word and PanGloss build); {EstimateText(rateFile, missing.Count)}");
            var buildClock = Stopwatch.StartNew();
            // Only the holder has a PanGloss child, bound to the holder's process; a waiter has none and kills nothing.
            var analyses = builder.Build(grammar.Path, missing, buildLock is null ? null : buildLock.Progress, notice, cancellationToken);
            RecordRate(rateFile, buildClock.Elapsed.TotalSeconds, missing.Count);
            try
            {
                grammar.RequireUnchanged();
                using var memoryScope = SIL.Motif.Host.MemoryBudget.Doing($"reading the parse of {missing.Count} word types");
                var index = RealizesParseIndex.FromBatch(analyses, missing, vernacularWritingSystem: vernacularWritingSystem);
                // Keep only span-bearing rows in *.v11.gz; never persist spanless Assessment rows.
                var toStore = new Dictionary<string, IndexedWord>(index.Words, StringComparer.Ordinal);
                foreach (var (word, answer) in lent) toStore[word] = answer;
                // When hydrated rows are omitted, key the file to toStore's own words so path stays unpoisoned.
                var storePath = fromAssessment.Count == 0
                    ? path
                    : Path.Combine(root, KeyFor(grammar.Digest, [.. toStore.Keys], builder.Identity, vernacularWritingSystem));
                if (toStore.Count > 0 && Store(root, storePath, new RealizesParseIndex(toStore), notice))
                    WriteNet(storePath, builder);
                var returned = fromAssessment.Count == 0 ? toStore : MergeRows(toStore, fromAssessment);
                return At(new RealizesParseIndex(returned), true) with
                {
                    Borrowed = lent.Count + fromAssessment.Count,
                    FromAssessment = fromAssessment.Count,
                };
            }
            finally
            {
                PanGlossIndexBuilder.DiscardBatch(analyses);
            }
        }
    }

    private static bool CoversAll(RealizesParseIndex index, IReadOnlyList<string> words) =>
        words.All(word => index.Get(word) is not null);

    private static Dictionary<string, IndexedWord> MergeRows(
        IReadOnlyDictionary<string, IndexedWord> primary,
        IReadOnlyDictionary<string, IndexedWord> fallback)
    {
        var merged = new Dictionary<string, IndexedWord>(primary.Count + fallback.Count, StringComparer.Ordinal);
        foreach (var (word, answer) in primary) merged[word] = answer;
        foreach (var (word, answer) in fallback) merged.TryAdd(word, answer);
        return merged;
    }

    // Whether serving this stored index would run the parser over some of its words first.
    private static bool HasWordsToParse(string path, RealizesParseIndex index, IRealizesIndexBuilder builder) =>
        TimedOutUnderShorterNet(path, index, builder).Count > 0 || TransientWords(index, unanswered: !Retried(path)).Count > 0;

    // A file held open cannot be replaced on every platform; the answer stands without the stored copy.
    private static bool Store(string root, string path, RealizesParseIndex index, Action<string> notice)
    {
        var temporary = path + "." + Environment.ProcessId + ".tmp";
        try
        {
            using (var stream = File.Create(temporary)) index.Write(stream);
            File.Move(temporary, path, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); } catch (Exception left) when (left is IOException or UnauthorizedAccessException) { }
            notice($"the parse was not stored, so a later query parses these words again; this answer stands ({exception.Message})");
            return false;
        }
        try { File.Delete(RetriedMarker(path)); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        Prune(root, path);
        return true;
    }

    /// <summary>Beside the index: the time net, in milliseconds, its last parse ran under.</summary>
    private static string NetFile(string path) => path + ".net";

    // Sets the net record; shorterOnly keeps the shorter of it and this builder's.
    private static void WriteNet(string path, IRealizesIndexBuilder builder, bool shorterOnly = false)
    {
        try
        {
            if (builder.TimeNetMs is not { } net)
            {
                if (!shorterOnly) File.Delete(NetFile(path));
                return;
            }
            if (shorterOnly) net = Math.Min(net, StoredNet(path));
            var temp = NetFile(path) + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temp, net.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(temp, NetFile(path), true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static long StoredNet(string path) =>
        File.Exists(NetFile(path)) && long.TryParse(File.ReadAllText(NetFile(path)).Trim(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var net) ? net : 0;

    /// <summary>The words that timed out, when the net this builder runs under is longer than the one the index was parsed under (none when it is not).</summary>
    internal static List<string> TimedOutUnderShorterNet(string path, RealizesParseIndex index, IRealizesIndexBuilder builder)
    {
        if (builder.TimeNetMs is not { } now) return [];
        var timedOut = index.Words.Where(word => word.Value.Status is IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut).Select(word => word.Key).ToList();
        return timedOut.Count > 0 && StoredNet(path) < now ? timedOut : [];
    }

    // A word that timed out under a shorter net than this query's is parsed again.
    private static (RealizesParseIndex Index, int Reparsed) WidenTimeouts(string root, string path, RealizesParseIndex hit, PreparedGrammar grammar, string grammarPath,
        string? project, IRealizesIndexBuilder builder, Action<string> notice, BuildWaiting? waiting, CancellationToken cancellationToken,
        string? vernacularWritingSystem)
    {
        if (TimedOutUnderShorterNet(path, hit, builder).Count == 0) return (hit, 0);
        try
        {
            using var buildLock = BuildLock.Acquire(path, grammarPath, project, 0, notice, waiting ?? BuildWaiting.Default, cancellationToken);
            var current = buildLock is not null && TryRead(path, notice) is { } fresh ? fresh : hit;
            var again = TimedOutUnderShorterNet(path, current, builder);
            if (again.Count == 0) return (current, 0);
            notice($"parsing again the {again.Count} word types that timed out under a shorter time limit");
            var analyses = builder.Build(grammar.Path, again, buildLock is null ? null : buildLock.Progress, notice, cancellationToken);
            try
            {
                grammar.RequireUnchanged();
                var merged = new Dictionary<string, IndexedWord>(current.Words, StringComparer.Ordinal);
                foreach (var (word, answer) in RealizesParseIndex.FromBatch(analyses, again, vernacularWritingSystem: vernacularWritingSystem).Words.Where(answer => answer.Value.Status != IndexedStatus.Failed))
                    merged[word] = answer;
                current = new RealizesParseIndex(merged);
                if (Store(root, path, current, notice)) WriteNet(path, builder);
                return (current, again.Count);
            }
            finally { PanGlossIndexBuilder.DiscardBatch(analyses); }
        }
        catch (Exception exception) when (exception is RealizesIndexException
            || exception is SIL.Motif.Contract.Query.QueryRefusalException { Refusal.Code: SIL.Motif.Contract.Commands.RefusalCodes.QueryParseIndexBusy })
        {
            notice("the parse index kept its timed-out words: " + exception.Message);
            return (hit, 0);
        }
    }

    // Parses the unanswered words once per index; a busy lock or failed parse serves the hit as it is.
    private static (RealizesParseIndex Index, int Reparsed) Reparse(string root, string path, RealizesParseIndex hit, PreparedGrammar grammar, string grammarPath,
        string? project, IRealizesIndexBuilder builder, Action<string> notice, BuildWaiting? waiting, CancellationToken cancellationToken, bool timedOut = true,
        string? vernacularWritingSystem = null)
    {
        try
        {
            using var buildLock = BuildLock.Acquire(path, grammarPath, project, TransientWords(hit, timedOut, !Retried(path)).Count, notice, waiting ?? BuildWaiting.Default, cancellationToken);
            // Another process may have parsed them again while this one waited.
            var current = buildLock is not null && TryRead(path, notice) is { } fresh ? fresh : hit;
            var again = TransientWords(current, timedOut, !Retried(path));
            if (again.Count == 0) return (current, 0);
            notice($"parsing again the {again.Count} word types of the parse index that got no answer or timed out");
            var analyses = builder.Build(grammar.Path, again, buildLock is null ? null : buildLock.Progress, notice, cancellationToken);
            try
            {
                grammar.RequireUnchanged();
                var changed = RealizesParseIndex.FromBatch(analyses, again, vernacularWritingSystem: vernacularWritingSystem).Words.Where(answer => answer.Value.Status != IndexedStatus.Failed).ToList();
                // Words that timed out again with the same status are parsed next load anyway, so skip rewriting.
                if (changed.Any(answer => answer.Value.Status != current.Words[answer.Key].Status ||
                    answer.Value.Status is not (IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut)))
                {
                    var merged = new Dictionary<string, IndexedWord>(current.Words, StringComparer.Ordinal);
                    foreach (var (word, answer) in changed) merged[word] = answer;
                    current = new RealizesParseIndex(merged);
                    if (Store(root, path, current, notice)) WriteNet(path, builder, shorterOnly: true);
                }
                MarkRetried(path);
                return (current, again.Count);
            }
            finally { PanGlossIndexBuilder.DiscardBatch(analyses); }
        }
        catch (Exception exception) when (exception is RealizesIndexException
            || exception is SIL.Motif.Contract.Query.QueryRefusalException { Refusal.Code: SIL.Motif.Contract.Commands.RefusalCodes.QueryParseIndexBusy })
        {
            notice("the parse index kept its unanswered words: " + exception.Message);
            return (hit, 0);
        }
    }
}

/// <summary>Rows already read from the stored indexes of one grammar digest.</summary>
internal sealed record StoredRows(string Digest, IReadOnlyDictionary<string, IndexedWord> Words);

/// <summary>
/// The right to build one parse index: an OS-held lock beside it, so a dead holder frees it by dying, and a small holder file that says
/// who has it, how far it is, and who waits. The waiter reads the holder file to tell its user what it waits for.
/// </summary>
internal sealed record BuildWaiting(TimeSpan NoticeEvery, TimeSpan PollEvery, bool NoWait = false)
{
    /// <summary>A notice every 30 s, the lock tried twice a second.</summary>
    public static BuildWaiting Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500));
}

internal sealed class BuildLock : IDisposable
{
    private readonly FileStream _lock;
    private readonly string _holderPath;
    private readonly Holder _holder;
    private DateTime _lastWrite = DateTime.MinValue;

    private BuildLock(FileStream lockStream, string holderPath, Holder holder)
    {
        _lock = lockStream;
        _holderPath = holderPath;
        _holder = holder;
    }

    /// <summary>What a holder publishes to the queries that wait for it.</summary>
    internal sealed record Holder(int Pid, string Command, string? Project, string Grammar, DateTime StartedAt, int Done, int Total, DateTime ReportedAt);

    /// <summary>Records how far the build is, at most about every two seconds.</summary>
    public void Progress(int done, int total)
    {
        if (done < total && DateTime.UtcNow - _lastWrite < TimeSpan.FromSeconds(2)) return;
        Publish(_holder with { Done = done, Total = total, ReportedAt = DateTime.UtcNow });
    }

    private void Publish(Holder holder)
    {
        _lastWrite = DateTime.UtcNow;
        try
        {
            var temporary = _holderPath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(holder));
            File.Move(temporary, _holderPath, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Waits for the lock as long as <paramref name="waiting"/> allows, or not at all when told not to wait; the caller's token ends the wait. A holder that died freed the OS lock, so it is taken
    /// over, and the notice says so. Null when the folder will not let a lock file be made, and the build then goes ahead without one.
    /// </summary>
    public static BuildLock? Acquire(string indexPath, string grammarPath, string? project, int total, Action<string> notice, BuildWaiting waiting,
        CancellationToken cancellationToken)
    {
        var lockPath = indexPath + ".lock";
        var holderPath = indexPath + ".holder";
        var ticket = indexPath + ".wait." + Environment.ProcessId;
        var nextNotice = DateTime.MinValue;
        var clock = SIL.Motif.Host.Timing.TimingLanes.Current.Clock;
        var waitStart = clock.GetTimestamp();
        var waiter = PanGlossSlotWait.Waiter;
        // As for a parser slot: a caller's own --wait-timeout-ms replaces the default.
        var given = PanGlossSlotWait.Current?.Allowance;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    var previous = ReadHolder(holderPath);
                    if (previous is not null && previous.Pid != Environment.ProcessId && !IsAlive(previous))
                        notice($"taking over the parse index build: pid {previous.Pid} ({previous.Command}) held it and is gone");
                    var holder = new Holder(Environment.ProcessId, Command(), project, grammarPath, DateTime.UtcNow, 0, total, DateTime.UtcNow);
                    var acquired = new BuildLock(stream, holderPath, holder);
                    acquired.Publish(holder);
                    given?.Spend(clock.GetElapsedTime(waitStart));
                    return acquired;
                }
                catch (IOException exception) when (IsLockHeld(exception))
                {
                    var seen = ReadLiveHolder(holderPath);
                    if (waiting.NoWait) throw Busy("another query is building this parse index and --no-wait was given", seen, indexPath);
                    if (!File.Exists(ticket)) { try { File.WriteAllText(ticket, ""); } catch (Exception write) when (write is IOException or UnauthorizedAccessException) { } }
                    if (DateTime.UtcNow >= nextNotice)
                    {
                        notice(WaitingNotice(ReadLiveHolder(holderPath), indexPath));
                        nextNotice = DateTime.UtcNow + waiting.NoticeEvery;
                    }
                    var waited = clock.GetElapsedTime(waitStart);
                    if (waited >= (given?.Left ?? PanGlossSlotWait.PatienceOf(waiter)))
                        throw Busy(string.Create(CultureInfo.InvariantCulture,
                                $"another query was still building this parse index after {waited.TotalSeconds:0} s"),
                            ReadLiveHolder(holderPath), indexPath,
                            ". " + PanGlossSlotsBusyException.Advice(given is not null, waiter));
                    Thread.Sleep(waiting.PollEvery);
                }
                catch (IOException exception)
                {
                    throw new RealizesIndexException($"the parse index lock {Path.GetFileName(lockPath)} could not be taken: {exception.Message}");
                }
                catch (UnauthorizedAccessException) { return null; }
            }
        }
        finally
        {
            try { File.Delete(ticket); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static SIL.Motif.Contract.Query.QueryRefusalException Busy(string reason, Holder? holder, string indexPath,
        string advice = "") =>
        new(new SIL.Motif.Contract.Commands.Refusal(SIL.Motif.Contract.Commands.RefusalCodes.QueryParseIndexBusy, SIL.Motif.Contract.Responses.FailureReason.Refused,
            reason + ": " + HolderText(holder) + advice,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["index"] = Path.GetFileName(indexPath) }));

    private static string HolderText(Holder? holder)
    {
        if (holder is null) return "the holder has not said who it is";
        var project = holder.Project is null ? "" : $", project {PanGlossSlotHolder.ProjectName(holder.Project)}";
        var progress = holder.Total > 0
            ? $"{holder.Done} of {holder.Total} word types parsed, last reported {(DateTime.UtcNow - holder.ReportedAt).TotalSeconds:0} s ago"
            : "progress not reported yet";
        return $"pid {holder.Pid} ({holder.Command}){project}, started {holder.StartedAt:u}, running {(DateTime.UtcNow - holder.StartedAt):d\\.hh\\:mm\\:ss}, {progress}";
    }

    internal static string WaitingNotice(Holder? holder, string indexPath)
    {
        var (position, waiting) = Queue(indexPath);
        var place = $"you are waiting {position} of {waiting}";
        if (holder is null) return $"another query is building this parse index; waiting for it ({place})";
        return $"another query is building this parse index; waiting for it: {HolderText(holder)}; {place}";
    }

    // Tickets are informational: the OS lock decides who builds next, but the earliest ticket is the one to expect.
    private static (int Position, int Waiting) Queue(string indexPath)
    {
        var directory = Path.GetDirectoryName(indexPath)!;
        var mine = Path.GetFileName(indexPath) + ".wait." + Environment.ProcessId;
        var live = new List<(DateTime Created, int Pid)>();
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(Path.GetFileName(indexPath) + ".wait.*"))
            {
                if (!int.TryParse(file.Name[(file.Name.LastIndexOf('.') + 1)..], out var pid)) continue;
                if (file.Name != mine && !IsAlive(pid)) { try { file.Delete(); } catch (IOException) { } continue; }
                live.Add((file.CreationTimeUtc, pid));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        live.Sort();
        var at = live.FindIndex(entry => entry.Pid == Environment.ProcessId);
        return (at < 0 ? live.Count + 1 : at + 1, Math.Max(live.Count, at < 0 ? live.Count + 1 : 1));
    }

    private static string Command() => KindOfRun(Environment.GetCommandLineArgs());

    /// <summary>The program and verb of a run, without its options, words or paths.</summary>
    internal static string KindOfRun(IReadOnlyList<string> arguments)
    {
        var program = Path.GetFileNameWithoutExtension(arguments[0]);
        return arguments.Count > 1 && arguments[1].All(character => char.IsAsciiLetter(character) || character == '-') &&
               !arguments[1].StartsWith('-')
            ? program + " " + arguments[1]
            : program;
    }

    private static Holder? ReadHolder(string path)
    {
        try { return JsonSerializer.Deserialize<Holder>(File.ReadAllText(path)); }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    // A crashed holder's file names a process that is gone: it says nothing.
    private static Holder? ReadLiveHolder(string path) => ReadHolder(path) is { } holder && IsAlive(holder) ? holder : null;

    private static bool IsAlive(Holder holder) => IsAlive(holder.Pid);

    internal static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return true; }
    }

    /// <summary>
    /// True for the error a lock held by another process gives: a sharing or lock violation on Windows (32, 33), the would-block
    /// error from flock on Unix. Any other failure (a missing folder, a read-only one, a full disk) is not a wait.
    /// </summary>
    internal static bool IsLockHeld(IOException exception) =>
        HostPlatform.IsWindows ? (exception.HResult & 0xFFFF) is 32 or 33 : exception.HResult is 11 or 35;

    /// <summary>True when nobody holds the lock file, so it may be deleted.</summary>
    internal static bool IsFree(string lockPath)
    {
        try
        {
            using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            return true;
        }
        catch (IOException exception) when (IsLockHeld(exception)) { return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Says the build is over, then releases the lock.</summary>
    public void Dispose()
    {
        try { File.Delete(_holderPath); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        _lock.Dispose();
    }
}

/// <summary>A builder wrapper that cannot build, so a block with a cold index gets a refusal in place of a wait.</summary>
internal sealed class NoBuildIndexBuilder(Func<IRealizesIndexBuilder> inner) : IRealizesIndexBuilder
{
    public string Identity => inner().Identity;

    public string? PeekDigest(string grammarPath, string cacheRoot) =>
        inner().PeekDigest(grammarPath, cacheRoot);

    public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken) =>
        inner().Prepare(grammarPath, cacheRoot, cancellationToken);

    public bool CanBuild => false;

    public string? ParserKeyFor(string grammarPath) => inner().ParserKeyFor(grammarPath);

    public ParseLimitsUsed? Limits => inner().Limits;

    public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("A render never builds a parse index.");
}
