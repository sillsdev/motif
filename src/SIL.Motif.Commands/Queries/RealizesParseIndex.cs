using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Dispositions;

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
    /// <summary>
    /// In-memory provenance only: true when hydrated from a saved Assessment row rather than <c>pangloss batch</c> or the gzip cache.
    /// Never written to the <c>v11</c> wire format; pinned by <c>WordReadingStoreTests.StoreSpanBearingRejectsAssessmentHydratedRows</c>.
    /// </summary>
    internal bool FromAssessment { get; init; }

    /// <summary>
    /// In-memory provenance only: true for stopped/transient Assessment readings eligible to be upgraded by a settled reading.
    /// </summary>
    internal bool IsTransient { get; init; }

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

    public static RealizesParseIndex FromBatch(string analysesPath, IEnumerable<string> words, string? parserVersion = null,
        string? vernacularWritingSystem = null) =>
        IndexWireCodec.FromBatch(analysesPath, words, parserVersion, vernacularWritingSystem);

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

    public void Write(Stream destination) => IndexWireCodec.Write(this, destination);

    public static RealizesParseIndex? Read(Stream source, Func<string, IndexedStatus, bool>? wanted = null, IndexPool? shared = null) =>
        IndexWireCodec.ReadGzip(source, wanted, shared);
}
