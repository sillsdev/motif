using System.Globalization;
using System.Text;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>
/// One word type of a corpus with its token count and, when the list carried one, its parse state or its lane-ledger state
/// (<see cref="LedgerStates"/>). A ledger state is kept as read and is not a parse state. <paramref name="Disposition"/> is the
/// category of the word type's standing disposition when a caller joined the store's.
/// </summary>
public sealed record CorpusEntry(string Form, long Tokens, string? ParseState = null, string? LedgerState = null, string? Disposition = null,
    IReadOnlyList<GuideRef>? Guide = null);

/// <summary>A Grammar Guide section as a <c>guide</c> cell shows it: a filter matches its id or its name, its number.</summary>
/// <param name="Id">The section's canonical id.</param>
/// <param name="Name">The section number, or its title when it has none.</param>
/// <param name="Title">The section's title.</param>
public sealed record GuideRef(string Id, string Name, string Title);

/// <summary>How a corpus is read.</summary>
/// <param name="FoldCase">Lower-case every form (invariant culture) so spellings differing only in case are one type.</param>
/// <param name="Segments">The orthography's multi-character graphemes, or <see cref="CorpusSegments.None"/>.</param>
/// <param name="SplitHyphens">Split running text at a hyphen-minus between letters; by default it stays inside the word.</param>
/// <param name="Splitter">How a folder's running text splits into words; null splits it approximately (<see cref="CorpusWordList.Tokenize"/>).</param>
/// <param name="PartsAt">Whether <paramref name="Splitter"/> parts a word at this character between letters, so a folder read can say how often it did.</param>
/// <param name="SplitterSource">Where <paramref name="Splitter"/> took the writing system from, once it has split something.</param>
public sealed record CorpusOptions(bool FoldCase = false, CorpusSegments? Segments = null, bool SplitHyphens = false,
    Func<string, IEnumerable<string>>? Splitter = null, Func<string, bool>? PartsAt = null, Func<string?>? SplitterSource = null);

/// <summary>A corrupt corpus file: the message names the file and line.</summary>
public sealed class CorpusFormatException(string message) : Exception(message);

/// <summary>
/// A plain word list read from a TSV or a folder of text files: the types and token counts of surface forms, with no
/// project and no parse needed. Forms are NFC. Types are in ordinal order, so every analysis over a
/// corpus is deterministic.
/// </summary>
public sealed class CorpusWordList
{
    /// <summary>The segmentation label when no segment file names the orthography's graphemes.</summary>
    public const string ApproximateSegmentation = "approximate";

    /// <summary>The segmentation label when a segment file supplies multi-character graphemes.</summary>
    public const string SegmentFileSegmentation = "segment-file";

    /// <summary>What an answer says of a folder read with no project to split its words.</summary>
    public const string ApproximateSplitting =
        "No project was given, so the folder's words are split approximately, not as FieldWorks splits them: digits are " +
        "dropped, an apostrophe between letters always joins and one at a word's edge never does, a hyphen joins unless " +
        "--split-hyphens, and the writing system's Valid Characters are not read. Give --project for FieldWorks' words.";

    /// <summary>The words were split by the writing system file the project holds.</summary>
    public const string FromProject = "project";

    /// <summary>The project has no file, and this computer's shared writing-system store defines it.</summary>
    public const string FromSharedStore = "shared store";

    /// <summary>Neither the project nor the shared store defines it, so the language's standard definition was used.</summary>
    public const string FromStandardDefinition = "standard definition";

    private readonly Dictionary<string, CorpusEntry> _byForm;

    // How often the splitter parted a folder's words at each apostrophe or hyphen between letters or digits.
    private readonly IReadOnlyDictionary<int, long> _parted;

    // How often the splitter kept a declared apostrophe at a word's start or end.
    private readonly IReadOnlyDictionary<int, long> _edgeApostrophes;

    private CorpusWordList(List<CorpusEntry> words, CorpusOptions options, IReadOnlyDictionary<int, long>? parted = null,
        IReadOnlyDictionary<int, long>? edgeApostrophes = null)
    {
        _parted = parted ?? new Dictionary<int, long>();
        _edgeApostrophes = edgeApostrophes ?? new Dictionary<int, long>();
        Words = words;
        Options = options;
        Segments = options.Segments ?? CorpusSegments.None;
        _byForm = words.ToDictionary(word => word.Form, StringComparer.Ordinal);
        TokenCount = words.Sum(word => word.Tokens);
    }

    /// <summary>The word types in ordinal form order.</summary>
    public IReadOnlyList<CorpusEntry> Words { get; }

    /// <summary>The options the corpus was read with.</summary>
    public CorpusOptions Options { get; }

    /// <summary>
    /// What to know of how a folder's words were split: that no file or shared definition held the writing system, one
    /// line for each apostrophe or hyphen that stood between letters or digits and parted a word, and one line for each
    /// declared apostrophe kept at a word edge, with how often. It changes no word.
    /// </summary>
    public IReadOnlyList<string> Warnings => WritingSystemSource == FromStandardDefinition
        ? [StandardDefinitionNotice, .. PartedWarnings, .. EdgeApostropheWarnings]
        : [.. PartedWarnings, .. EdgeApostropheWarnings];

    /// <summary>Where the writing system that split a folder's words came from; null when no project's did.</summary>
    public string? WritingSystemSource { get; private init; }

    private const string StandardDefinitionNotice =
        "Neither the project nor this computer's shared writing-system store defines the writing system, so the folder's " +
        "words are split by the language's standard definition, which another computer may hold differently.";

    private IEnumerable<string> PartedWarnings => _parted.OrderBy(pair => pair.Key).Select(pair =>
        $"The folder's words are parted at U+{pair.Key:X4} ({new Rune(pair.Key)}) between letters or digits {pair.Value.ToString("N0", CultureInfo.InvariantCulture)} " +
        (pair.Value == 1 ? "time" : "times") + ", because the project's Valid Characters do not declare it.");

    private IEnumerable<string> EdgeApostropheWarnings => _edgeApostrophes.OrderBy(pair => pair.Key).Select(pair =>
        $"The folder's words keep U+{pair.Key:X4} ({new Rune(pair.Key)}) at a word edge {pair.Value.ToString("N0", CultureInfo.InvariantCulture)} " +
        (pair.Value == 1 ? "time" : "times") + ", because the project's Valid Characters declare it.");

    /// <summary>The graphemes used to segment forms.</summary>
    public CorpusSegments Segments { get; }

    /// <summary>The number of word types.</summary>
    public int TypeCount => Words.Count;

    /// <summary>False when a word of some source came with no count, so <see cref="Words"/> holds 1 for a line, not an occurrence.</summary>
    public bool HasCounts { get; private init; } = true;

    /// <summary>
    /// Names the rule that splits a folder's texts into words as a project does; change it whenever that rule changes.
    /// "1" named the approximate split, which a read without a project still uses.
    /// </summary>
    public const string FolderSplitting = "2";

    /// <summary>The sum of the token counts.</summary>
    public long TokenCount { get; }

    /// <summary><see cref="ApproximateSegmentation"/> unless a segment file lists multi-character graphemes.</summary>
    public string SegmentationLabel => Segments.IsEmpty ? ApproximateSegmentation : SegmentFileSegmentation;

    /// <summary>Whether a form is a type of the corpus (after the corpus's own normalisation).</summary>
    public bool TryGet(string form, out CorpusEntry word)
    {
        Interlocked.Increment(ref _lookups);
        return _byForm.TryGetValue(form, out word!);
    }

    // Lets a test bound the probes an analysis makes per type, which time cannot do reliably.
    internal long Lookups => Interlocked.Read(ref _lookups);

    private long _lookups;

    /// <summary>Builds a corpus from counted forms: NFC, optional case folding, equal forms merged.</summary>
    public static CorpusWordList FromCounts(IEnumerable<CorpusEntry> words, CorpusOptions? options = null)
    {
        options ??= new CorpusOptions();
        var merged = new Dictionary<string, CorpusEntry>(StringComparer.Ordinal);
        foreach (var word in words)
        {
            var form = Normalize(word.Form, options.FoldCase);
            if (form.Length == 0 || word.Tokens <= 0) continue;
            merged[form] = merged.TryGetValue(form, out var existing)
                ? existing with { Tokens = existing.Tokens + word.Tokens, ParseState = existing.ParseState ?? word.ParseState, LedgerState = existing.LedgerState ?? word.LedgerState, Disposition = existing.Disposition ?? word.Disposition, Guide = existing.Guide ?? word.Guide }
                : new CorpusEntry(form, word.Tokens, word.ParseState, word.LedgerState, word.Disposition, word.Guide);
        }
        var list = merged.Values.ToList();
        list.Sort((left, right) => string.CompareOrdinal(left.Form, right.Form));
        return new CorpusWordList(list, options);
    }

    private CorpusWordList With(IReadOnlyDictionary<int, long> parted, IReadOnlyDictionary<int, long> edgeApostrophes, string? source) =>
        new([.. Words], Options, parted, edgeApostrophes) { HasCounts = HasCounts, WritingSystemSource = source };

    /// <summary>
    /// The same corpus with each type that has a standing disposition carrying its category. <paramref name="categoryByKey"/> is keyed by
    /// <see cref="SIL.Motif.Contract.Dispositions.WordTypeKey.Of"/>, so a canonically equivalent spelling matches.
    /// </summary>
    public CorpusWordList WithDispositions(IReadOnlyDictionary<string, string> categoryByKey)
    {
        ArgumentNullException.ThrowIfNull(categoryByKey);
        return new CorpusWordList([.. Words.Select(word => categoryByKey.TryGetValue(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(word.Form), out var category)
            ? word with { Disposition = category } : word)], Options, _parted, _edgeApostrophes) { HasCounts = HasCounts, WritingSystemSource = WritingSystemSource };
    }

    /// <summary>
    /// The same corpus with each type that a Guide section cites carrying those sections. <paramref name="sectionsByKey"/> is keyed by
    /// <see cref="SIL.Motif.Contract.Dispositions.WordTypeKey.Of"/>, so a canonically equivalent spelling matches.
    /// </summary>
    public CorpusWordList WithGuides(IReadOnlyDictionary<string, IReadOnlyList<GuideRef>> sectionsByKey)
    {
        ArgumentNullException.ThrowIfNull(sectionsByKey);
        return new CorpusWordList([.. Words.Select(word => sectionsByKey.TryGetValue(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(word.Form), out var sections)
            ? word with { Guide = sections } : word)], Options, _parted, _edgeApostrophes) { HasCounts = HasCounts, WritingSystemSource = WritingSystemSource };
    }

    /// <summary>Reads a TSV file, a weights <c>.json</c> file or a folder of <c>.txt</c> files.</summary>
    public static CorpusWordList Load(string path, CorpusOptions? options = null)
    {
        if (Directory.Exists(path)) return LoadFolder(path, options);
        if (File.Exists(path)) return IsWeightsFile(path) ? LoadWeights(path, options) : LoadTsv(path, options);
        throw new FileNotFoundException("The corpus path is neither a file nor a folder.", path);
    }

    /// <summary>Whether a file is a weights file: a JSON object of form to count, named <c>*.json</c>.</summary>
    public static bool IsWeightsFile(string path) => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    /// <summary>The kind label of a source path: <c>weights.json</c>, <c>tsv</c> or <c>texts</c>.</summary>
    public static string KindOf(string path) => Directory.Exists(path) ? "texts" : IsWeightsFile(path) ? "weights.json" : "tsv";

    /// <summary>Splits a corpus argument into source paths: one existing path is kept whole, else commas and newlines separate paths.</summary>
    public static IReadOnlyList<string> SplitSources(string corpusPath)
    {
        if (File.Exists(corpusPath) || Directory.Exists(corpusPath)) return [corpusPath];
        var parts = corpusPath.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? [corpusPath] : parts;
    }

    /// <summary>
    /// Reads several sources as one corpus: the counts of a form are summed across sources. <paramref name="sources"/> names each
    /// source with its own type and token counts.
    /// </summary>
    public static CorpusWordList LoadMany(IReadOnlyList<string> paths, CorpusOptions? options, out IReadOnlyList<CorpusSourceInfo> sources)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var infos = new List<CorpusSourceInfo>();
        var all = new List<CorpusEntry>();
        CorpusWordList? only = null;
        var parted = new Dictionary<int, long>();
        var edgeApostrophes = new Dictionary<int, long>();
        var counted = true;
        string? source = null;
        foreach (var path in paths)
        {
            var list = Load(path, options);
            counted &= list.HasCounts;
            source ??= list.WritingSystemSource;
            infos.Add(new CorpusSourceInfo(path, KindOf(path), list.TypeCount, list.TokenCount));
            all.AddRange(list.Words);
            foreach (var (mark, times) in list._parted)
                parted[mark] = parted.GetValueOrDefault(mark) + times;
            foreach (var (mark, times) in list._edgeApostrophes)
                edgeApostrophes[mark] = edgeApostrophes.GetValueOrDefault(mark) + times;
            only = list;
        }
        sources = infos;
        if (paths.Count == 1) return only!;
        var merged = FromCounts(all, options).With(parted, edgeApostrophes, source);
        return counted ? merged : new CorpusWordList([.. merged.Words], merged.Options, parted, edgeApostrophes) { HasCounts = false, WritingSystemSource = source };
    }

    /// <summary>Reads a weights file: one JSON object whose names are forms and whose values are whole-number counts.</summary>
    public static CorpusWordList LoadWeights(string path, CorpusOptions? options = null) =>
        ParseWeights(File.ReadAllText(path, Encoding.UTF8), options, path);

    /// <summary>Parses weights JSON text; <paramref name="source"/> names the file in errors.</summary>
    public static CorpusWordList ParseWeights(string text, CorpusOptions? options = null, string source = "corpus")
    {
        var words = new List<CorpusEntry>();
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                throw new CorpusFormatException($"{source}: a weights file is one JSON object of form to count.");
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != System.Text.Json.JsonValueKind.Number || !property.Value.TryGetInt64(out var count) || count < 0)
                    throw new CorpusFormatException($"{source}: the count of '{property.Name}' is not a whole number.");
                words.Add(new CorpusEntry(property.Name.Trim(), count));
            }
        }
        catch (System.Text.Json.JsonException exception)
        {
            throw new CorpusFormatException($"{source}: not valid JSON ({exception.Message}).");
        }
        return FromCounts(words, options);
    }

    /// <summary>
    /// Reads <c>form&lt;TAB&gt;count</c> lines. A first line whose first cell is <c>form</c> or <c>word</c> is a header and names
    /// the columns (<c>count</c>, <c>tokens</c> or <c>frequency</c> for the count; <c>state</c> or <c>parse.state</c> for the parse state,
    /// which is approved, parsed or unparsed, or a lane-ledger state from <see cref="LedgerStates"/>, understood and kept apart from the parse state). Any other column is ignored. Without a header the columns are form and count, and a third cell is refused,
    /// because nothing says whether it is a state or a source name. A missing count is 1. Blank lines and lines starting <c>#</c> are skipped.
    /// </summary>
    public static CorpusWordList LoadTsv(string path, CorpusOptions? options = null) =>
        ParseTsv(File.ReadAllText(path, Encoding.UTF8), options, path);

    /// <summary>The TSV shapes a corpus file may have, with an example of each, as every refusal of a TSV lists them.</summary>
    public const string AcceptedShapes =
        "Accepted shapes: (1) no header, two columns, word<TAB>count, e.g. \"na<TAB>576392\"; " +
        "(2) a header row whose first cell is word, form or wordform, then any columns: count, tokens, frequency or freq is the count, " +
        "state, parse.state or parse-state is the state (parse state approved, parsed or unparsed, or a lane-ledger state Expected, Unverified, Disposition, Open, Lost), " +
        "and every other column is ignored, e.g. \"word<TAB>tokens<TAB>state<TAB>evidence\" then \"na<TAB>576392<TAB>Unverified<TAB>2 reading(s)\".";

    /// <summary>Parses TSV text; <paramref name="source"/> names the file in errors.</summary>
    public static CorpusWordList ParseTsv(string text, CorpusOptions? options = null, string source = "corpus")
    {
        var words = new List<CorpusEntry>();
        int formColumn = 0, countColumn = 1, stateColumn = -1;
        var counted = true;
        var headed = false;
        var lineNumber = 0;
        var first = true;
        foreach (var rawLine in text.Split('\n'))
        {
            lineNumber++;
            var line = rawLine.TrimEnd('\r');
            if (line.Trim().Length == 0 || line.StartsWith('#')) continue;
            var cells = line.Split('\t');
            if (first)
            {
                first = false;
                if (cells[0].Trim().ToLowerInvariant() is "form" or "word" or "wordform")
                {
                    formColumn = 0;
                    headed = true;
                    countColumn = stateColumn = -1;
                    for (var i = 0; i < cells.Length; i++)
                        switch (cells[i].Trim().ToLowerInvariant())
                        {
                            case "count" or "tokens" or "frequency" or "freq": countColumn = i; break;
                            case "state" or "parse.state" or "parse-state": stateColumn = i; break;
                        }
                    continue;
                }
            }
            if (!headed && cells.Length > 2)
                throw new CorpusFormatException($"{source} line {lineNumber}: a word list without a header row has two columns and this line has {cells.Length}. " +
                    "Hint: put a header row first that names the columns, such as word<TAB>tokens<TAB>sources; a column the header does not name as the count or the state is ignored. " + AcceptedShapes);
            var form = cells[formColumn].Trim();
            long tokens = 1;
            var count = countColumn >= 0 && countColumn < cells.Length ? cells[countColumn].Trim() : "";
            counted &= count.Length > 0;
            if (count.Length > 0 && !long.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out tokens))
                throw new CorpusFormatException($"{source} line {lineNumber}: the count '{count}' is not a whole number.");
            var cell = stateColumn >= 0 && stateColumn < cells.Length && cells[stateColumn].Trim() is { Length: > 0 } s ? s : null;
            string? state = null, ledgerState = null;
            if (cell is not null)
            {
                if (LedgerStates.IsLedgerState(cell)) ledgerState = cell;
                else if (cell.ToLowerInvariant() is CorpusParseStates.Approved or CorpusParseStates.Parsed or CorpusParseStates.Unparsed) state = cell.ToLowerInvariant();
                else throw new CorpusFormatException($"{source} line {lineNumber}: the state '{cell}' is not a known state. Valid: {LedgerStates.ValidList}. " + AcceptedShapes);
            }
            words.Add(new CorpusEntry(form, tokens, state, ledgerState));
        }
        var list = FromCounts(words, options);
        return counted ? list : new CorpusWordList([.. list.Words], list.Options) { HasCounts = false };
    }

    /// <summary>Tokenises every <c>.txt</c> file of a folder (recursively, in ordinal path order) and counts types and tokens.</summary>
    public static CorpusWordList LoadFolder(string folder, CorpusOptions? options = null)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var foldCase = options?.FoldCase ?? false;
        var parts = new Dictionary<int, bool>();
        var parted = new Dictionary<int, long>();
        var edgeApostrophes = new Dictionary<int, long>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.txt", SearchOption.AllDirectories).OrderBy(file => file, StringComparer.Ordinal))
        {
            var text = File.ReadAllText(file, Encoding.UTF8);
            var tokens = options?.Splitter is { } split
                ? split(text).Select(word => Normalize(word, foldCase))
                : Tokenize(text, foldCase, options?.SplitHyphens ?? false);
            foreach (var token in tokens)
            {
                counts[token] = counts.GetValueOrDefault(token) + 1;
                if (options?.Splitter is not null) CountEdgeApostrophes(token, edgeApostrophes);
            }
            if (options?.PartsAt is { } partsAt) CountParted(text, partsAt, parts, parted);
        }
        return FromCounts(counts.Select(pair => new CorpusEntry(pair.Key, pair.Value)), options)
            .With(parted, edgeApostrophes, options?.SplitterSource?.Invoke());
    }

    private static void CountEdgeApostrophes(string token, Dictionary<int, long> edgeApostrophes)
    {
        var hasWord = false;
        Rune first = default, last = default;
        var count = 0;
        foreach (var rune in token.EnumerateRunes())
        {
            if (count == 0) first = rune;
            last = rune;
            if (IsBesideWord(rune)) hasWord = true;
            count++;
        }
        if (!hasWord) return;
        if (IsApostrophe(first)) edgeApostrophes[first.Value] = edgeApostrophes.GetValueOrDefault(first.Value) + 1;
        if (count > 1 && IsApostrophe(last)) edgeApostrophes[last.Value] = edgeApostrophes.GetValueOrDefault(last.Value) + 1;
    }

    private static void CountParted(string text, Func<string, bool> partsAt, Dictionary<int, bool> parts,
        Dictionary<int, long> parted)
    {
        Rune before = default, mark = default;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsJoiner(mark) && IsBesideWord(before) && IsBesideWord(rune))
            {
                if (!parts.TryGetValue(mark.Value, out var splits)) parts[mark.Value] = splits = partsAt(mark.ToString());
                if (splits) parted[mark.Value] = parted.GetValueOrDefault(mark.Value) + 1;
            }
            before = mark;
            mark = rune;
        }
    }

    // A digit counts too, as in a number that takes an ending after an apostrophe.
    private static bool IsBesideWord(Rune rune) => IsWordRune(rune) || Rune.IsDigit(rune);

    // The apostrophes and hyphens a writing system may or may not count as part of a word.
    private static bool IsApostrophe(Rune rune) => rune.Value is 0x27 or 0x2019 or 0x2BC;

    private static bool IsJoiner(Rune rune) => IsApostrophe(rune) || rune.Value is 0x2D or 0x2010 or 0x2011;

    /// <summary>
    /// Splits running text into words: maximal runs of Unicode letters and combining marks, NFC. An apostrophe (U+0027,
    /// U+2019, U+02BC) or, unless <paramref name="splitHyphens"/>, a hyphen-minus with a letter on both sides stays inside the word.
    /// </summary>
    public static IEnumerable<string> Tokenize(string text, bool foldCase = false, bool splitHyphens = false)
    {
        var runes = text.Normalize(NormalizationForm.FormC).EnumerateRunes().ToArray();
        var builder = new StringBuilder();
        for (var i = 0; i < runes.Length; i++)
        {
            var rune = runes[i];
            var joiner = rune.Value is 0x27 or 0x2019 or 0x2BC || (rune.Value == '-' && !splitHyphens);
            if (IsWordRune(rune) || (joiner && builder.Length > 0 && i + 1 < runes.Length && IsWordRune(runes[i + 1])))
            { builder.Append(rune.ToString()); continue; }
            if (builder.Length > 0) { yield return Normalize(builder.ToString(), foldCase); builder.Clear(); }
        }
        if (builder.Length > 0) yield return Normalize(builder.ToString(), foldCase);
    }

    private static bool IsWordRune(Rune rune) => Rune.IsLetter(rune) || Rune.GetUnicodeCategory(rune) is
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    /// <summary>A form as the corpus holds it: NFC, and lower-cased with <paramref name="foldCase"/>.</summary>
    public static string Normalize(string form, bool foldCase)
    {
        var nfc = form.Normalize(NormalizationForm.FormC);
        return foldCase ? nfc.ToLowerInvariant().Normalize(NormalizationForm.FormC) : nfc;
    }

    /// <summary>
    /// A word as a row of the <c>forms</c> source: <c>form</c>, <c>tokens</c> (the frequency), <c>shape</c>, <c>syllables</c>,
    /// <c>fold</c>, <c>initial:n</c> and <c>final:n</c> from the same helper the project source uses, plus
    /// <c>parse.state</c> when the list carried one.
    /// </summary>
    public CorpusRow Row(CorpusEntry word) => new(word, Segments);
}

/// <summary>A corpus word read through the columns of the project <c>forms</c> source.</summary>
public sealed class CorpusRow
{
    private readonly TextColumns _text;

    internal CorpusRow(CorpusEntry word, CorpusSegments segments)
    {
        Word = word;
        _text = new TextColumns(word.Form, segments.Index, QueryFold.Compile(null), segments.Classes);
    }

    /// <summary>The word.</summary>
    public CorpusEntry Word { get; }

    /// <summary>The form's segments: graphemes from the segment file, else code points.</summary>
    public IReadOnlyList<string> Segments => _text.Segments;

    /// <summary>The values of a column: <c>form</c>, <c>tokens</c>, <c>parse.state</c>, or a text column of the forms source. No value is an empty list.</summary>
    public IReadOnlyList<string> Get(string column) => column switch
    {
        "form" => [Word.Form],
        "tokens" => [Word.Tokens.ToString(CultureInfo.InvariantCulture)],
        "parse.state" => Word.ParseState is { } state ? [state] : [],
        "disposition" => Word.Disposition is { } category ? [category] : [],
        "guide" => Word.Guide is { } sections ? [.. sections.SelectMany(section => new[] { section.Id, section.Name }).Distinct(StringComparer.Ordinal)] : [],
        _ => _text.Get(column),
    };
}
