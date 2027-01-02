using System.Collections.Concurrent;
using System.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>Which entry owns an analysis and what class of morph it is, read from a project's lexicon.</summary>
internal sealed class MorphCatalog
{
    private readonly Dictionary<string, MorphLexicon> _byMsa;
    private readonly HashSet<string> _entries;

    private IReadOnlySet<string> _allomorphs = new HashSet<string>();
    private IReadOnlyList<LexiconCategory> _categories = [];

    private MorphCatalog(Dictionary<string, MorphLexicon> byMsa, HashSet<string> entries, string? glossWritingSystem, LexiconForms? forms = null)
    {
        _byMsa = byMsa;
        _entries = entries;
        GlossWritingSystem = glossWritingSystem;
        Forms = forms;
    }

    /// <summary>The analysis writing system whose gloss a one-line view shows (the project's first); null when the project has none.</summary>
    public string? GlossWritingSystem { get; }

    /// <summary>The project's analysis writing systems, the one a gloss is shown in by default first; empty for a catalog a test built.</summary>
    public IReadOnlyList<string> AnalysisWritingSystems { get; private init; } = [];

    /// <summary>The project's default vernacular writing system, which <see cref="ListedForm"/> reads; null when it has none or the catalog was built by a test.</summary>
    public string? VernacularWritingSystem { get; private init; }

    /// <summary>The lexicon file that was read; null for a catalog a test built.</summary>
    public string? File { get; private init; }

    /// <summary>True when the file is the grammar state the parses came from; false when it is the project named, which may have moved on since that state.</summary>
    public bool FromParseState { get; private init; }

    private IReadOnlyDictionary<string, string?> _listedForms = new Dictionary<string, string?>();
    private IReadOnlyDictionary<string, LexiconInflType> _inflTypes = new Dictionary<string, LexiconInflType>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, IReadOnlySet<string>> _approved = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, IReadOnlySet<string>>? _approvedFolded;
    private IReadOnlySet<string> _wholeEntryForms = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>An allomorph's form exactly as the project writes it in its default vernacular writing system; null when it is blank or the lexicon has no such allomorph.</summary>
    public string? ListedForm(string allomorph) => _listedForms.GetValueOrDefault(allomorph);

    /// <summary>NFD keys of non-affix entries' vernacular forms in the lexicon.</summary>
    public IReadOnlySet<string> WholeEntryForms => _wholeEntryForms;

    /// <summary>Whether <paramref name="form"/> matches a non-affix entry's vernacular form (by <see cref="SIL.Motif.Contract.Dispositions.WordTypeKey.Of"/>).</summary>
    public bool HasWholeEntry(string form) => _wholeEntryForms.Contains(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(form));

    /// <summary>The same lexicon with the whole-entry forms a test supplies.</summary>
    internal MorphCatalog WithWholeEntries(IEnumerable<string> forms)
    {
        _wholeEntryForms = new HashSet<string>(forms.Select(SIL.Motif.Contract.Dispositions.WordTypeKey.Of), StringComparer.Ordinal);
        return this;
    }

    /// <summary>What the lexicon holds for an irregular inflectional variant type (<c>LexEntryInflType</c>) id; null when unknown.</summary>
    public LexiconInflType? InflType(string id) => _inflTypes.TryGetValue(id, out var info) ? info : null;

    /// <summary>The same lexicon with the listed forms a test supplies, by allomorph id.</summary>
    internal MorphCatalog WithListedForms(IReadOnlyDictionary<string, string?> listedForms)
    {
        var copy = GlossingIn(GlossWritingSystem ?? TestWritingSystem);
        copy._listedForms = listedForms;
        return copy;
    }

    /// <summary>The same lexicon with the human-approved analysis keys a test supplies, keyed by wordform spelling.</summary>
    internal MorphCatalog WithApproved(IEnumerable<(string Word, IEnumerable<string> Keys)> approved)
    {
        var copy = GlossingIn(GlossWritingSystem ?? TestWritingSystem);
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (word, keys) in approved)
        {
            var nfc = word.Normalize(NormalizationForm.FormC);
            if (!map.TryGetValue(nfc, out var set)) map[nfc] = set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in keys) set.Add(key);
        }
        copy._approved = map.ToDictionary(pair => pair.Key, pair => (IReadOnlySet<string>)pair.Value, StringComparer.Ordinal);
        copy._approvedFolded = null;
        return copy;
    }

    /// <summary>Whether a person approved <paramref name="reading"/> for <paramref name="word"/> in the project.</summary>
    public bool IsApproved(string word, WordReading reading, bool foldCase = false)
    {
        if (_approved.Count == 0) return false;
        var nfc = word.Normalize(NormalizationForm.FormC);
        var map = foldCase ? FoldedApproved() : _approved;
        var key = foldCase ? nfc.ToLowerInvariant().Normalize(NormalizationForm.FormC) : nfc;
        return map.TryGetValue(key, out var keys) && keys.Contains(ApprovedAnalysisKey.Of(reading));
    }

    private IReadOnlyDictionary<string, IReadOnlySet<string>> FoldedApproved()
    {
        if (_approvedFolded is not null) return _approvedFolded;
        var folded = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (word, keys) in _approved)
        {
            var key = word.ToLowerInvariant().Normalize(NormalizationForm.FormC);
            if (!folded.TryGetValue(key, out var set)) folded[key] = set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in keys) set.Add(item);
        }
        return _approvedFolded = folded.ToDictionary(pair => pair.Key, pair => (IReadOnlySet<string>)pair.Value, StringComparer.Ordinal);
    }

    /// <summary>The same lexicon with a one-line view that reads glosses in <paramref name="writingSystem"/>.</summary>
    public MorphCatalog GlossingIn(string writingSystem)
    {
        var byMsa = _byMsa.ToDictionary(pair => pair.Key, pair => pair.Value with { GlossWritingSystem = writingSystem }, StringComparer.OrdinalIgnoreCase);
        return new MorphCatalog(byMsa, _entries, writingSystem, Forms)
        {
            _allomorphs = _allomorphs, _categories = _categories, _listedForms = _listedForms, _inflTypes = _inflTypes, _approved = _approved, _approvedFolded = _approvedFolded,
            _wholeEntryForms = _wholeEntryForms,
            AnalysisWritingSystems = AnalysisWritingSystems, VernacularWritingSystem = VernacularWritingSystem, File = File, FromParseState = FromParseState,
        };
    }

    /// <summary>Whether the project has an allomorph with this id, whether or not any parse carries it.</summary>
    public bool HasAllomorph(string id) => _allomorphs.Contains(id);

    /// <summary>The same catalog that also knows these allomorph ids; a test supplies them.</summary>
    internal MorphCatalog WithAllomorphs(IEnumerable<string> ids)
    {
        _allomorphs = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        return this;
    }

    /// <summary>The same catalog that also knows which part of speech each stem analysis has and the project's categories; a test supplies them.</summary>
    internal MorphCatalog WithCategories(IEnumerable<(string Msa, IReadOnlyList<string> Classes)> stems, IEnumerable<LexiconCategory> categories)
    {
        foreach (var (msa, classes) in stems)
            if (_byMsa.TryGetValue(msa, out var known)) _byMsa[msa] = known with { RootClasses = classes };
        _categories = [.. categories];
        return this;
    }

    /// <summary>
    /// The names and abbreviations of a stem analysis's part of speech and of every category above it; null for an analysis that is no stem,
    /// a stem with no category, or an analysis the project lacks.
    /// </summary>
    public IReadOnlyList<string>? RootClassesOf(string msa) => _byMsa.GetValueOrDefault(msa)?.RootClasses;

    /// <summary>Whether a part of speech of the project has this name or abbreviation, ignoring case.</summary>
    public bool HasCategory(string name) => CategoryNames().Any(known => string.Equals(known, name.Normalize(NormalizationForm.FormD), StringComparison.OrdinalIgnoreCase));

    /// <summary>At most five names or abbreviations of the project's categories that begin with, contain or are a few edits from <paramref name="name"/>, best first.</summary>
    public IReadOnlyList<string> NearCategories(string name)
    {
        var wanted = name.Normalize(NormalizationForm.FormD).ToLowerInvariant();
        var allowed = Math.Max(2, wanted.Length / 3);
        return [.. CategoryNames().Select(known =>
            {
                var other = known.ToLowerInvariant();
                var rank = other.StartsWith(wanted, StringComparison.Ordinal) || wanted.StartsWith(other, StringComparison.Ordinal) ? 0
                    : other.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(other, StringComparison.Ordinal) ? 1
                    : Distance(wanted, other) is var distance && distance <= allowed ? 1 + distance : int.MaxValue;
                return (known, rank);
            })
            .Where(pair => pair.rank != int.MaxValue)
            .OrderBy(pair => pair.rank).ThenBy(pair => pair.known.Length).ThenBy(pair => pair.known, StringComparer.Ordinal)
            .Select(pair => pair.known).Take(5)];
    }

    /// <summary>The categories one value names by name and others it abbreviates, as "Name (abbr)" each; empty when it is not both.</summary>
    public IReadOnlyList<LexiconCategory> AmbiguousCategories(string name)
    {
        var wanted = name.Normalize(NormalizationForm.FormD);
        bool Is(string? text) => text is not null && string.Equals(text, wanted, StringComparison.OrdinalIgnoreCase);
        var named = _categories.Where(category => Is(category.Name)).ToList();
        var abbreviated = _categories.Where(category => Is(category.Abbreviation) && !Is(category.Name)).ToList();
        return named.Count > 0 && abbreviated.Count > 0 ? [.. named.Concat(abbreviated).Distinct()] : [];
    }

    /// <summary>Every category name that is a name or an abbreviation of a category, each once.</summary>
    public IReadOnlyList<string> CategoryNames() =>
        [.. _categories.SelectMany(category => new[] { category.Name, category.Abbreviation }).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[b.Length];
    }

    /// <summary>The project's forms, by which <c>root:</c>, <c>pfx:</c> and <c>sfx:</c> items name entries; null unless the load asked for them.</summary>
    public LexiconForms? Forms { get; private init; }

    /// <summary>The number of analyses the catalog knows.</summary>
    public int Analyses => _byMsa.Count;

    /// <summary>What the lexicon says about an analysis; <see cref="MorphLexicon.NotFound"/> when the project has no such analysis.</summary>
    public MorphLexicon Lexicon(string msa) => _byMsa.GetValueOrDefault(msa) ?? MorphLexicon.NotFound;

    /// <summary>The lexicon entry of an analysis; null when the project has no such analysis.</summary>
    public MorphLexicon? Of(string msa) => _byMsa.GetValueOrDefault(msa);

    /// <summary>Whether any analysis of the project carries this class token as its gloss or class.</summary>
    public bool Names(MorphItem item) => _byMsa.Any(pair => item.Matcher()(new ReadingMorph("", pair.Key, "", MorphPlace.NotRecorded, Lexicon: pair.Value)));

    /// <summary>Whether the project has an entry with this id.</summary>
    public bool HasEntry(string entry) => _entries.Contains(entry);

    /// <summary>Every analysis of an entry; null when the project has no such entry.</summary>
    public IReadOnlyList<string>? MsasOf(string entry) => HasEntry(entry)
        ? [.. _byMsa.Where(pair => string.Equals(pair.Value.Entry, entry, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Key).Order(StringComparer.Ordinal)]
        : null;

    /// <summary>The writing system a test catalog's glosses are in.</summary>
    internal const string TestWritingSystem = "en";

    /// <summary>Builds a catalog from a catalog of analyses; a test supplies its own.</summary>
    internal static MorphCatalog From(IEnumerable<(string Msa, string Entry, string Kind)> rows) =>
        From(rows.Select(row => (row.Msa, row.Entry, row.Kind, (string?)null)));

    /// <summary>Builds a catalog whose analyses also carry one sense with the gloss of their entry, in <see cref="TestWritingSystem"/>.</summary>
    internal static MorphCatalog From(IEnumerable<(string Msa, string Entry, string Kind, string? Gloss)> rows)
    {
        var map = new Dictionary<string, MorphLexicon>(StringComparer.OrdinalIgnoreCase);
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (msa, entry, kind, gloss) in rows)
        {
            IReadOnlyList<LexiconSense> senses = gloss is null ? [] : [new LexiconSense(msa + "-sense", new Dictionary<string, string?> { [TestWritingSystem] = gloss })];
            map[msa] = new MorphLexicon(true, entry, entry, kind, null, Senses: senses, GlossWritingSystem: TestWritingSystem);
            entries.Add(entry);
        }
        return new MorphCatalog(map, entries, TestWritingSystem);
    }

    /// <summary>Builds a catalog from analyses with their senses; a test supplies its own.</summary>
    internal static MorphCatalog From(IEnumerable<LexiconAnalysis> rows, string? glossWritingSystem)
    {
        var map = new Dictionary<string, MorphLexicon>(StringComparer.OrdinalIgnoreCase);
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows) { map[row.Msa] = row.ToMorphLexicon() with { GlossWritingSystem = glossWritingSystem }; entries.Add(row.Entry); }
        return new MorphCatalog(map, entries, glossWritingSystem);
    }

    /// <summary>Reads the catalog by streaming the project file, with no LibLCM load; <paramref name="withForms"/> also reads the forms of the entries.</summary>
    internal static MorphCatalog FromFwdata(string path, bool withForms, bool fromParseState = false)
    {
        var lexicon = FwdataLexicon.Read(path, withForms);
        var catalog = From(lexicon.Analyses, lexicon.AnalysisWritingSystems.FirstOrDefault());
        return new MorphCatalog(catalog._byMsa, catalog._entries, catalog.GlossWritingSystem, lexicon.Forms)
        {
            _allomorphs = lexicon.Allomorphs, _categories = [.. lexicon.Categories], _listedForms = lexicon.ListedForms, _inflTypes = lexicon.InflTypes, _approved = lexicon.ApprovedAnalyses,
            _wholeEntryForms = lexicon.WholeEntryForms,
            AnalysisWritingSystems = lexicon.AnalysisWritingSystems, VernacularWritingSystem = lexicon.VernacularWritingSystem, File = path, FromParseState = fromParseState,
        };
    }

    internal static string KindOf(string className) => className switch
    {
        "MoStemMsa" => MorphKinds.Stem,
        "MoDerivAffMsa" => MorphKinds.Derivational,
        "MoInflAffMsa" => MorphKinds.Inflectional,
        _ => MorphKinds.Affix,
    };

    /// <summary>
    /// The file the lexicon is read from: the grammar the parses came from when it is a FieldWorks project file (a Baseline, Trial or scratch copy,
    /// so morphs are named by the state that parsed them), else the project named.
    /// </summary>
    internal static string? LexiconPath(string? projectPath, string? grammarPath) =>
        IsParseState(grammarPath) ? grammarPath
        : !string.IsNullOrWhiteSpace(projectPath) ? projectPath : null;

    private static bool IsParseState(string? grammarPath) => grammarPath?.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Reads the catalog of the grammar's project file, else of the project named, by streaming the file.
    /// Null when neither is, or the project cannot be read.
    /// </summary>
    public static MorphCatalog? Load(string? projectPath, string? grammarPath, out string? failure, bool withForms = false)
    {
        failure = null;
        var path = LexiconPath(projectPath, grammarPath);
        if (path is null) return null;
        try
        {
            return FromFwdata(path, withForms, IsParseState(grammarPath));
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or QueryRefusalException))
        {
            failure = $"The project '{path}' could not be read to name the morphs' entries: {exception.Message}";
            return null;
        }
    }
}

/// <summary>
/// One project read that the blocks of a single call share, so a refresh of many blocks streams the file once. It is a local of that call:
/// nothing holds it afterwards, and a read made without the forms is made again when a later block asks for them.
/// </summary>
internal sealed class CatalogRead
{
    private MorphCatalog? _catalog;
    private string? _path;
    private bool _withForms;

    /// <summary>How many times the file was actually read; a test counts them.</summary>
    public int Loads { get; private set; }

    /// <summary>The catalog of the project, as <see cref="MorphCatalog.Load"/> reads it, reusing this call's earlier read of the same file.</summary>
    public MorphCatalog? Load(string? projectPath, string? grammarPath, out string? failure, bool withForms)
    {
        var path = MorphCatalog.LexiconPath(projectPath, grammarPath);
        if (_catalog is not null && string.Equals(path, _path, StringComparison.Ordinal) && (_withForms || !withForms)) { failure = null; return _catalog; }
        var loaded = MorphCatalog.Load(projectPath, grammarPath, out failure, withForms);
        Loads++;
        if (loaded is not null) { _catalog = loaded; _path = path; _withForms = withForms; }
        return loaded;
    }
}

/// <summary>The cached corpus parse as <see cref="IReadingSource"/>: PanGloss's morphs, each given its entry and class from the catalog when there is one.</summary>
internal sealed class ParsedReadings(RealizesParseIndex index, MorphCatalog? catalog, IReadingIdentity? identity = null, SignatureForm form = SignatureForm.Allomorphs, bool foldCase = false) : IReadingSource
{
    private readonly ConcurrentDictionary<string, WordReadings?> _cache = new(StringComparer.Ordinal);

    /// <summary>The parse index behind it.</summary>
    public RealizesParseIndex Index { get; } = index;

    private HashSet<string>? _ids;
    private IReadOnlyList<string>? _words;

    /// <summary>Whether a form or analysis id appears in any reading of the parse.</summary>
    public bool Mentions(string id)
    {
        if (_ids is null)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var word in _words ?? [])
                if (Get(word) is { } entry)
                    foreach (var morph in entry.Readings.SelectMany(reading => reading.Morphs)) { ids.Add(morph.Form); ids.Add(morph.Msa); }
            _ids = ids;
        }
        return _ids.Contains(id);
    }

    /// <summary>Whether morphs carry entry ids and classes.</summary>
    public bool HasCatalog => catalog is not null;

    /// <summary>The parse of the twin forms the corpus lacks, which answers for them; null when there are none.</summary>
    public ParsedReadings? Extra { get; set; }

    /// <summary>What the answer must say about how the grammar these readings came from was read, or null.</summary>
    public string? Note { get; init; }

    /// <summary>The spelling the parse index holds a corpus word under, when the index was built over another spelling of the word; null when it is the word itself.</summary>
    public Func<string, string>? IndexKey { get; init; }

    /// <summary>The lowercase fallback spelling for a word rejected as written or parsed without readings, matching <c>check</c> and ADR 0019.</summary>
    public Func<string, string?>? LowercaseOf { get; init; }

    /// <summary>The most converted words kept; the oldest go first and are converted again when asked for.</summary>
    internal const int MaxCachedWords = 20_000;

    /// <summary>Words left unparsed by a <c>max-words</c> limit; returned as <see cref="ReadingStates.NotParsed"/>, never <see cref="ReadingStates.Failed"/>.</summary>
    public IReadOnlySet<string>? NotParsedWords { get; internal set; }

    /// <summary>Note appended to <see cref="ReadingsReport.Note"/> when <see cref="NotParsedWords"/> leaves words unparsed.</summary>
    public string? NotParsedNote { get; internal set; }

    private static readonly WordReadings NotParsedReadings = new(ReadingStates.NotParsed, []);

    private bool IsNotParsed(string word) =>
        NotParsedWords is { Count: > 0 } skipped &&
        (skipped.Contains(word) || skipped.Contains(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(word)));

    private readonly ConcurrentQueue<string> _cachedOrder = new();

    /// <summary>How many converted words are held now.</summary>
    internal int CachedWords => _cache.Count;

    // Uses the lowercase parse when raw is unsegmentable or empty-Ok.
    private (string Word, IndexedWord? Indexed) Resolve(string word, RealizesParseIndex? fallbackIndex = null)
    {
        var atWord = IndexKey?.Invoke(word) ?? word;
        var indexed = Index.Get(atWord) ?? fallbackIndex?.Get(atWord);
        if (indexed is { Status: IndexedStatus.Unsegmentable } or { Status: IndexedStatus.Ok, Analyses.Count: 0 } &&
            LowercaseOf?.Invoke(atWord) is { } lower &&
            (Index.Get(lower) ?? fallbackIndex?.Get(lower)) is { } lowerIndexed &&
            (indexed.Status == IndexedStatus.Unsegmentable
                ? lowerIndexed.Status != IndexedStatus.Unsegmentable
                : lowerIndexed.Status != IndexedStatus.Unsegmentable &&
                  (lowerIndexed.Status != IndexedStatus.Ok || lowerIndexed.Analyses.Count > 0)))
        {
            return (lower, lowerIndexed);
        }
        return (atWord, indexed);
    }

    public WordReadings? Get(string word)
    {
        if (IsNotParsed(word)) return NotParsedReadings;
        if (!_cache.TryGetValue(word, out var cached))
        {
            var (atWord, indexed) = Resolve(word);
            cached = indexed is not null ? Convert(atWord, indexed) : null;
            if (_cache.TryAdd(word, cached))
            {
                _cachedOrder.Enqueue(word);
                while (_cache.Count > MaxCachedWords && _cachedOrder.TryDequeue(out var oldest)) _cache.TryRemove(oldest, out _);
            }
        }
        return cached ?? Extra?.Get(word);
    }

    private WordReadings Convert(string word, IndexedWord indexed)
    {
        var state = indexed.Status switch
        {
            IndexedStatus.Capped => ReadingStates.Capped,
            IndexedStatus.MemoryCapped => ReadingStates.MemoryCapped,
            IndexedStatus.TimedOut => ReadingStates.TimedOut,
            IndexedStatus.CappedAndTimedOut => ReadingStates.CappedAndTimedOut,
            IndexedStatus.Unsegmentable => ReadingStates.Unsegmentable,
            IndexedStatus.Failed => ReadingStates.Failed,
            _ => indexed.Analyses.Count > 0 ? ReadingStates.Parsed : ReadingStates.None,
        };
        return new WordReadings(state, [.. indexed.Analyses.Select(analysis => Reading(word, analysis))],
            indexed.RefusedListedStemGuesses);
    }

    private WordReading Reading(string word, IndexedAnalysis analysis)
    {
        var morphs = analysis.Morphs.Select(morph => ToMorph(morph, analysis.Problem)).ToList();
        var byMorphs = form == SignatureForm.Morphs && identity is not null;
        if (byMorphs)
            morphs = [.. morphs.Select(morph => morph with { Entry = identity!.EntryOf(morph.Form) ?? morph.EntryId })];
        var reading = new WordReading(morphs, analysis.Signature,
            identity?.Identity(analysis.Morphs.Select(morph => (morph.Form, morph.Msa, morph.InflType)).ToList(), form),
            byMorphs ? ShapeOf(morphs) : null, analysis.Problem is null && analysis.Unattributed is { } unowned
                ? unowned.Select(run => new UnattributedSpan(run.Start, run.Start + run.Text.Length, run.Reason)).ToList() : null,
            Occurrences: analysis.Occurrences?.Select(list => (IReadOnlyList<ShownMorph>)list
                .Select(morph => new ShownMorph(morph.Form, morph.Msa, morph.InflType, morph.GuessedString)).ToList()).ToList(),
            OccurrenceForms: OtherForms(analysis), SplitOfListedEntry: analysis.SplitOfListedEntry);
        return catalog?.IsApproved(word, reading, foldCase) == true ? reading with { Approved = true } : reading;
    }

    /// <summary>The shape of a reading under <c>--signature morphs</c>: each morph as entry (form when none), MSA, inflection type and surface text.</summary>
    internal static string ShapeOf(IEnumerable<ReadingMorph> morphs) =>
        string.Join("+", morphs.Select(morph => morph.ShapeKey()));

    // An untrusted reading places no morph, and each carries why.
    private ReadingMorph ToMorph(IndexedMorph morph, string? problem)
    {
        IReadOnlyList<MorphSpan>? spans = null;
        string? reason = problem ?? morph.Reason ?? RealizesReasons.SpansNull;
        if (problem is null && morph.Runs is { } runs)
        {
            spans = [.. runs.Select(run => new MorphSpan(run.Start, run.Start + run.Text.Length))];
            reason = null;
        }
        var inflTypeInfo = morph.InflType is { } inflTypeId ? catalog?.InflType(inflTypeId) : null;
        return new ReadingMorph(morph.Form, morph.Msa, spans is null ? "" : string.Concat(morph.Runs!.Select(run => run.Text)),
            spans is null ? new MorphPlace.Unplaced(reason!) : new MorphPlace.Placed(spans), morph.InflType,
            morph.Entry, null, catalog?.Lexicon(morph.Msa), morph.Signature, morph.Slot, catalog?.ListedForm(morph.Form),
            morph.GuessedString, inflTypeInfo?.Name, inflTypeInfo?.GlossAppend, inflTypeInfo?.Features);
    }

    private IReadOnlyDictionary<string, string>? OtherForms(IndexedAnalysis analysis)
    {
        if (catalog is null || analysis.Occurrences is null) return null;
        Dictionary<string, string>? forms = null;
        foreach (var morph in analysis.Occurrences.SelectMany(list => list))
            if (analysis.Morphs.All(named => named.Form != morph.Form) && catalog.ListedForm(morph.Form) is { } listed)
                (forms ??= new(StringComparer.Ordinal))[morph.Form] = listed;
        return forms;
    }

    // A missing occurrence list otherwise reads like a reading with no repeat.
    internal static string? UnrecordedRepeats(int words) => words switch
    {
        0 => null,
        1 => "1 word comes from a parse that did not record repeated endings, so its readings may name once an ending the word holds more often.",
        _ => $"{words} words come from parses that did not record repeated endings, so their readings may name once an ending the word holds more often.",
    };

    // The same gap seen by --vs, where it can make a changed repeat read as no change.
    internal static string? UntoldRepeats(int words) => words switch
    {
        0 => null,
        1 => "1 word shows no changed reading, but one side's parse did not record repeated endings, so a changed repeat would not show.",
        _ => $"{words} words show no changed reading, but one side's parse did not record repeated endings, so a changed repeat would not show.",
    };

    /// <summary>What the parse covers, and whether its counts can be trusted.</summary>
    public ReadingsReport Report(IReadOnlyList<string> words, bool classesMatter)
    {
        _words = words;
        int types = 0, capped = 0, memoryCapped = 0, timedOut = 0, cappedAndTimedOut = 0, failed = 0, unsegmentable = 0, notParsed = 0;
        var unknown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var word in words)
        {
            types++;
            if (IsNotParsed(word)) { notParsed++; continue; }
            var (_, indexed) = Resolve(word, Extra?.Index);
            if (indexed is null) { failed++; continue; }
            if (catalog is not null)
                foreach (var analysis in indexed.Analyses)
                    foreach (var morph in analysis.Morphs)
                        if (catalog.Of(morph.Msa) is null) unknown.Add(morph.Msa);
            switch (indexed.Status)
            {
                case IndexedStatus.Capped: capped++; break;
                case IndexedStatus.MemoryCapped: memoryCapped++; break;
                case IndexedStatus.TimedOut: timedOut++; break;
                case IndexedStatus.CappedAndTimedOut: cappedAndTimedOut++; break;
                case IndexedStatus.Failed: failed++; break;
                case IndexedStatus.Unsegmentable: unsegmentable++; break;
            }
        }
        var complete = capped + memoryCapped + timedOut + cappedAndTimedOut + failed + notParsed + unknown.Count == 0;
        var notes = new List<string>();
        if (capped + memoryCapped + timedOut + cappedAndTimedOut + failed > 0)
            notes.Add(memoryCapped == 0 && cappedAndTimedOut == 0
                ? $"{capped} words stopped at the parser's work limit or compound depth, {timedOut} at its word timeout and {failed} got no answer, so their reading counts, cause groups and retire estimates may be low or missing."
                : $"{capped} words stopped at the parser's work limit or compound depth, {memoryCapped} at its memory limit, {timedOut} at its word timeout, {cappedAndTimedOut} at both the work limit and the word timeout and {failed} got no answer, so their reading counts, cause groups and retire estimates may be low or missing.");
        if (notParsed > 0)
            notes.Add(NotParsedNote ?? $"{notParsed} words were not parsed due to the max-words limit.");
        if (unknown.Count > 0)
            notes.Add($"{unknown.Count} analyses in the parse are not in the project's lexicon (the grammar and the project do not match); their readings are not attributed to any entry, so entry: counts may be low.");
        if (catalog is null && classesMatter)
            notes.Add("No project named the morphs: entry ids and morph classes are absent, so entry: ids are refused.");
        return new ReadingsReport(complete, types, capped, timedOut, failed, unsegmentable, unknown.Count, catalog is null ? "unavailable" : "project",
            notes.Count == 0 ? null : string.Join(" ", notes), notParsed, memoryCapped, cappedAndTimedOut);
    }
}

/// <summary>Refusals of the readings queries.</summary>
internal static class ReadingsRefusals
{
    public static QueryRefusalException NeedsGrammar(string what) => new(new Refusal(RefusalCodes.QueryReadingsNeedsGrammar, FailureReason.InvalidArgument,
        $"{what} reads the readings of each word, which come from parsing the corpus. Pass --at file:<path> (a grammar or the .fwdata), or --at baseline with --project <fwdata>.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["flag"] = "--at" }));

    public static QueryRefusalException NeedsProject(ReadingTarget target, string? failure) => new(new Refusal(RefusalCodes.QueryReadingsNeedsProject,
        FailureReason.InvalidArgument,
        $"{target} names an entry, and PanGloss's batch gives each morph its form and analysis ids but not its entry. An analysis belongs to exactly one entry, so " +
        "pass --project <fwdata> (or a .fwdata as --at file:<path>) to map them, or name the morpheme as msa:<id> or form:<id>." + (failure is null ? "" : " " + failure),
        new Dictionary<string, string>(StringComparer.Ordinal) { ["flag"] = "--project", ["morpheme"] = target.ToString() }));
}

/// <summary>The refusal of <c>root.class:</c> naming a part of speech the project lacks.</summary>
internal static class RootClassRefusals
{
    public static QueryRefusalException Unknown(MorphItem item, MorphCatalog catalog)
    {
        var near = catalog.NearCategories(item.Value);
        var known = catalog.CategoryNames();
        return new QueryRefusalException(new Refusal(RefusalCodes.QueryRootClassUnknown, FailureReason.InvalidArgument,
            $"'{item.Text}' names a part of speech the project does not have, so the query would silently answer nothing. " +
            (near.Count > 0 ? $"Near names: {string.Join(", ", near)}."
                : known.Count == 0 ? "The project has no parts of speech." : "No category name is near it; the project's first are " + string.Join(", ", known.Take(8)) + "."),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["item"] = item.Text, ["suggestions"] = string.Join(", ", near) }));
    }
}

/// <summary>The refusal of <c>root.class:</c> naming one category and abbreviating another.</summary>
internal static class RootClassAmbiguity
{
    public static QueryRefusalException Of(MorphItem item, IReadOnlyList<LexiconCategory> categories) => new(new Refusal(RefusalCodes.QueryRootClassAmbiguous,
        FailureReason.InvalidArgument,
        $"'{item.Text}' is ambiguous: it is the name of one part of speech and the abbreviation of another ({string.Join("; ", categories.Select(category => $"{category.Name ?? "(no name)"} / {category.Abbreviation ?? "(no abbreviation)"}"))}). " +
        "Rename one in the project, or ask by the other's abbreviation or name.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["item"] = item.Text }));
}

/// <summary>Further refusals of the readings queries.</summary>
internal static class ReadingsIdRefusals
{
    public static QueryRefusalException MorphsNeedProject(string? failure) => new(new Refusal(RefusalCodes.QueryReadingsNeedsProject, FailureReason.InvalidArgument,
        "Morph glosses, entries and classes (cause, morph-seq, ambiguity, +parse) come only from the project's lexicon; PanGloss's batch gives ids, so an answer without it would have no glosses. " +
        "Pass --project <fwdata> (or a .fwdata as --at file:<path>)." + (failure is null ? "" : " " + failure),
        new Dictionary<string, string>(StringComparer.Ordinal) { ["flag"] = "--project" }));

    public static QueryRefusalException Unknown(ReadingTarget target, bool hasProject) => new(new Refusal(RefusalCodes.QueryRetireIdUnknown, FailureReason.InvalidArgument,
        target.Kind == "entry"
            ? $"{target} is not an entry of the project, so retiring it would silently match nothing."
            : $"{target} is not the form id or analysis id of any morph in the corpus parse" + (hasProject
                ? " and not an entry, analysis or allomorph of the project, so it would silently match nothing."
                : "; as an entry id it would need --project <fwdata> to be mapped to its analyses. Nothing was searched but form and analysis ids."),
        new Dictionary<string, string>(StringComparer.Ordinal) { ["morpheme"] = target.ToString() }));
}

/// <summary>
/// What retiring morphemes would do to a set of words. The seam is this interface: today the answer is read from the cached reading sets
/// (<see cref="ReadingSetRetire"/>); PanGloss#472's <c>batch --retire</c> re-parses the affected words and will implement it exactly.
/// </summary>
internal interface IRetireEstimator
{
    /// <summary>The answer for the words of <paramref name="words"/>, each with its token count.</summary>
    WhatIfReport Estimate(IReadingSource readings, IReadOnlyList<(string Word, long Tokens)> words, IReadOnlyList<ReadingTarget> retire, bool complete, int limit);
}

/// <summary>The estimate from the cached reading sets: retiring cannot add a reading, but a capped parse may hide ones that would remain.</summary>
internal sealed class ReadingSetRetire : IRetireEstimator
{
    public const string MethodName = "reading-set difference over the cached corpus parse";
    public const string Caution = "estimate: confirm with a Trial";

    /// <summary>Said with several ids, where a word several ids affect is counted under every one of them.</summary>
    public const string PerIdNote = "perId counts each id alone; a word that several ids affect counts under every id, so the rows overlap and do not add up to the joint totals";

    /// <summary>The note that follows <see cref="Caution"/> when the project holds the retired ids but no corpus parse carries them.</summary>
    public static string UnparsedNote(IReadOnlyList<string> ids) =>
        $"carried by no corpus parse: {string.Join(", ", ids)}; retiring {(ids.Count == 1 ? "it loses" : "them loses")} no word";

    public WhatIfReport Estimate(IReadingSource readings, IReadOnlyList<(string Word, long Tokens)> words, IReadOnlyList<ReadingTarget> retire, bool complete, int limit)
    {
        var affected = new List<WhatIfWord>();
        var capped = new List<WhatIfWord>();
        var failed = new List<(string Word, long Tokens)>();
        var several = retire.Count > 1;
        var perId = retire.Select(_ => (Affected: new List<long>(), Lost: new List<long>(), Reduced: new List<long>(), Capped: new List<long>())).ToList();
        var shared = new List<long>();
        foreach (var (word, tokens) in words)
        {
            if (readings.Get(word) is not { } entry || entry.State == ReadingStates.Failed) { failed.Add((word, tokens)); continue; }
            var count = ViaCount.Of(entry, retire);
            if (count.Via == 0) continue;
            if (several)
            {
                var hit = 0;
                for (var at = 0; at < retire.Count; at++)
                {
                    var own = ViaCount.Of(entry, [retire[at]]);
                    if (own.Via == 0) continue;
                    hit++;
                    if (entry.MayBeIncomplete) { perId[at].Capped.Add(tokens); continue; }
                    perId[at].Affected.Add(tokens);
                    (own.OnlyVia ? perId[at].Lost : perId[at].Reduced).Add(tokens);
                }
                if (hit > 1 && !entry.MayBeIncomplete) shared.Add(tokens);
            }
            var kept = entry.Readings.Where(reading => !reading.Morphs.Any(morph => retire.Any(target => target.Matches(morph)))).ToList();
            var line = new WhatIfWord(word, tokens, count.Readings, count.Via, count.Other, count.OnlyVia, !count.OnlyVia, entry.MayBeIncomplete,
                count.OnlyVia ? null : [.. kept.Select(reading => reading.Signature ?? string.Join("+", reading.Morphs.Select(morph => morph.Text.Length > 0 ? morph.Text : morph.Msa[..8])))]);
            (entry.MayBeIncomplete ? capped : affected).Add(line);
        }
        TypesTokens Sum(IEnumerable<WhatIfWord> set) { var list = set.ToList(); return new TypesTokens(list.Count, list.Sum(item => item.Tokens)); }
        var ordered = affected.OrderByDescending(item => item.Lost).ThenByDescending(item => item.Tokens).ThenBy(item => item.Word, StringComparer.Ordinal);
        static TypesTokens Of(List<long> tokens) => new(tokens.Count, tokens.Sum());
        return new WhatIfReport(true, false, MethodName, several ? Caution + "; " + PerIdNote : Caution, [.. retire.Select(target => target.ToString())], complete,
            Sum(affected), Sum(affected.Where(item => item.Lost)), Sum(affected.Where(item => item.Reduced)), Sum(capped),
            new TypesTokens(failed.Count, failed.Sum(item => item.Tokens)), [.. ordered.Take(limit)],
            several ? [.. retire.Select((target, at) => new WhatIfId(target.ToString(), Of(perId[at].Affected), Of(perId[at].Lost), Of(perId[at].Reduced), Of(perId[at].Capped)))] : null,
            several ? Of(shared) : null)
            { Truncated = affected.Count > limit && limit > 0 ? new SIL.Motif.Contract.Responses.RowsTruncated(affected.Count - limit, limit, affected.Count) : null };
    }
}
