using SIL.Motif.Contract.Responses;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Query.Readings;

/// <summary>The morph classes a project lexicon can give an analysis; null on a morph when no project was named.</summary>
public static class MorphKinds
{
    /// <summary>A stem (root) analysis.</summary>
    public const string Stem = "stem";
    /// <summary>A derivational affix.</summary>
    public const string Derivational = "derivational";
    /// <summary>An inflectional affix.</summary>
    public const string Inflectional = "inflectional";
    /// <summary>Any other affix (unclassified, clitic and so on).</summary>
    public const string Affix = "affix";
}

/// <summary>The parse states a word carries when the grammar parsed the corpus.</summary>
public static class ReadingStates
{
    /// <summary>The parse finished with at least one reading.</summary>
    public const string Parsed = "parsed";
    /// <summary>The parse finished and the grammar gives the word no reading.</summary>
    public const string None = "none";
    /// <summary>The parse stopped at the work limit; readings may be missing.</summary>
    public const string Capped = "capped";
    /// <summary>The parse stopped at the word's memory limit; readings may be missing.</summary>
    public const string MemoryCapped = "memory-capped";
    /// <summary>The parse stopped at the word timeout; readings may be missing.</summary>
    public const string TimedOut = "timed-out";
    /// <summary>The parse hit both the work limit and the word timeout; readings may be missing.</summary>
    public const string CappedAndTimedOut = "capped-and-timed-out";
    /// <summary>The grammar's characters cannot segment the word.</summary>
    public const string Unsegmentable = "unsegmentable";
    /// <summary>The batch wrote no answer for the word.</summary>
    public const string Failed = "failed";
    /// <summary>The word was not parsed because of a <c>max-words</c> limit.</summary>
    public const string NotParsed = "not-parsed";

    /// <summary>Every state, in the order the help lists them.</summary>
    public static IReadOnlyList<string> All { get; } =
        [Parsed, None, Capped, MemoryCapped, TimedOut, CappedAndTimedOut, Unsegmentable, Failed, NotParsed];

    /// <summary>Whether the readings of a word in this state may be fewer than the grammar's.</summary>
    public static bool MayBeIncomplete(string state) =>
        state is Capped or MemoryCapped or TimedOut or CappedAndTimedOut or Failed or NotParsed;
}

/// <summary>One sense of an entry that uses an analysis: its id, its glosses by writing system and its number.</summary>
/// <param name="Id">The sense id.</param>
/// <param name="Glosses">The gloss in each analysis writing system of the project, in the project's order; null for a writing system in which the sense has no gloss. Never another language's gloss.</param>
/// <param name="Outline">The sense's number within its entry as FieldWorks shows it (<c>3.1</c> is the first sub-sense of the third sense); null when it was not read.</param>
public sealed record LexiconSense(string Id, IReadOnlyDictionary<string, string?> Glosses, string? Outline = null)
{
    /// <summary>Whether the sense belongs to the entry itself rather than to another sense; true when its number was not read.</summary>
    [JsonIgnore]
    public bool IsTopLevel => Outline?.Contains('.') != true;

    /// <summary>The gloss in one writing system; null when the sense has none there, or the project has no such writing system.</summary>
    public string? GlossIn(string writingSystem) => Glosses.GetValueOrDefault(writingSystem);
}

/// <summary>
/// What the project's lexicon says about a morph's analysis. A morph holds one only when the lexicon was read, so a gloss of a lexicon that was not
/// read cannot be asked for; <see cref="NotFound"/> is a lexicon that was read and has no such analysis.
/// </summary>
/// <param name="Found">False when the lexicon that was read has no analysis with the morph's id; every other member is then empty.</param>
/// <param name="Entry">The entry that owns the analysis.</param>
/// <param name="Headword">The entry's headword as FieldWorks shows it.</param>
/// <param name="Kind">One of <see cref="MorphKinds"/>.</param>
/// <param name="MorphType">The entry's morph type by its English name (stem, prefix, suffix, enclitic, ...); null when it has none or no English name.</param>
/// <param name="Category">The part of speech of a stem or an inflectional affix; null for a derivational one (see <see cref="FromCategory"/>) or none.</param>
/// <param name="FromCategory">For a derivational analysis, the part of speech it attaches to.</param>
/// <param name="ToCategory">For a derivational analysis, the part of speech it makes.</param>
/// <param name="RootClasses">For a stem, the names and abbreviations of its part of speech and of every category above it; null otherwise.</param>
/// <param name="Senses">Every sense of the entry that uses this analysis, sub-senses included, in FieldWorks order: what a reading shows.</param>
/// <param name="GlossWritingSystem">The analysis writing system a one-line view reads <see cref="Gloss"/> in (the project's first); null when the project has none.</param>
/// <param name="IsStub">True when the owning entry is structurally a stub (no variant or complex-form reference, no sense gloss or definition, and no analysis beyond a bare stem MSA).</param>
public sealed record MorphLexicon(bool Found, string? Entry = null, string? Headword = null, string? Kind = null, string? MorphType = null, string? Category = null,
    string? FromCategory = null, string? ToCategory = null, [property: JsonIgnore] IReadOnlyList<string>? RootClasses = null, IReadOnlyList<LexiconSense>? Senses = null,
    [property: JsonIgnore] string? GlossWritingSystem = null, [property: JsonIgnore] bool IsStub = false)
{
    /// <summary>A lexicon that was read and has no analysis with the morph's id.</summary>
    public static MorphLexicon NotFound { get; } = new(false);

    // Saved one-line labels use only top-level senses so sub-senses shown in Senses do not change them.
    /// <summary>The top-level senses of <see cref="Senses"/>, which one-line labels read.</summary>
    [JsonIgnore]
    public IReadOnlyList<LexiconSense> LabelSenses => Senses?.Where(sense => sense.IsTopLevel).ToArray() ?? [];

    /// <summary>The first label sense's gloss in <see cref="GlossWritingSystem"/>; null when there is none.</summary>
    [JsonIgnore]
    public string? Gloss => GlossWritingSystem is { } writingSystem && LabelSenses is [var first, ..] ? first.GlossIn(writingSystem) : null;

    /// <summary>The gloss as a one-line view shows it: <see cref="Gloss"/>, then <c>(+n)</c> for the n other label senses; empty when there is neither.</summary>
    [JsonIgnore]
    public string GlossLabel => (Gloss ?? "") + (LabelSenses.Count is var count and > 1 ? $"(+{count - 1})" : "");
}

/// <summary>One run of a morph's surface text: half-open UTF-16 code-unit offsets into the row's NFD lower-case surface.</summary>
public readonly record struct MorphSpan(int Start, int End);

/// <summary>A run of the surface no morph owns, with the reason PanGloss gives (inserted_by_rule, no_morph_owner, ...).</summary>
public readonly record struct UnattributedSpan(int Start, int End, string Reason);

/// <summary>
/// Where a morph sits on its row's surface, or why that is not known. A reading rebuilt from an identity or an export never recorded a place,
/// and says so by being <see cref="NotRecorded"/>, not by a reason a parser never gave.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Placed), "placed")]
[JsonDerivedType(typeof(Unplaced), "unplaced")]
[JsonDerivedType(typeof(Unrecorded), "unrecorded")]
public abstract record MorphPlace
{
    private MorphPlace() { }

    /// <summary>The morph's spans, in order: one for an ordinary morph, several for an infix or circumfix, none for a zero morph or one a rule deleted.</summary>
    /// <param name="Spans">The spans.</param>
    public sealed record Placed(IReadOnlyList<MorphSpan> Spans) : MorphPlace;

    /// <summary>The place is not known and PanGloss (or Motif, for a reading whose spans cannot be trusted) names why.</summary>
    /// <param name="Reason">The reason.</param>
    public sealed record Unplaced(string Reason) : MorphPlace;

    /// <summary>The reading was rebuilt from an identity or an export, which hold no places.</summary>
    public sealed record Unrecorded : MorphPlace;

    /// <summary>The place of a morph that was rebuilt from an identity or an export.</summary>
    public static MorphPlace NotRecorded { get; } = new Unrecorded();
}

/// <summary>One morph of a reading: its form and analysis ids, the surface text it occupies and, when the lexicon was read, what it says.</summary>
/// <param name="Form">The form (allomorph) id PanGloss reports.</param>
/// <param name="Msa">The morphosyntactic analysis id.</param>
/// <param name="Text">The surface text of the morph, its spans joined; empty when it has none or the place is unknown.</param>
/// <param name="Place">Where the text sits, or why that is unknown or was never recorded.</param>
/// <param name="InflType">PanGloss's inflection type, when it gives one.</param>
/// <param name="Entry">An entry id the reading's own identity or an export names, <see cref="EntryId"/> prefers it to the lexicon's.</param>
/// <param name="Kind">A kind the reading's identity names, set when no lexicon was read; <see cref="KindId"/> prefers it to the lexicon's.</param>
/// <param name="Lexicon">What the project's lexicon says; null when the lexicon was not read.</param>
/// <param name="Signature">PanGloss's own signature of the morph when its batch gives one; null today.</param>
/// <param name="Slot">The template slot id the reading's derivation filled with this affix, from PanGloss's <c>--rules-fired</c>; null when it fills no slot or the parser did not say.</param>
/// <param name="ListedForm">The allomorph's form exactly as the project writes it in its default vernacular writing system, never interpreted; null when it is blank, the lexicon was not read or has no such allomorph.</param>
/// <param name="GuessedString">The text the parser guessed for a root the lexicon does not list; <paramref name="Form"/> then names only the pattern that matched it.</param>
/// <param name="InflTypeName">The irregular variant type's name in the project's analysis writing system, when the lexicon holds it.</param>
/// <param name="GlossAppend">The string the irregular variant type appends to the stem's gloss, when set.</param>
/// <param name="InflTypeFeatures">The irregular variant type's inflection features in bracketed notation (<c>[feature:value, ...]</c>), when set.</param>
public sealed record ReadingMorph(string Form, string Msa, string Text, MorphPlace Place, string? InflType = null, string? Entry = null, string? Kind = null,
    MorphLexicon? Lexicon = null, string? Signature = null, string? Slot = null, string? ListedForm = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GuessedString = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InflTypeName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GlossAppend = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InflTypeFeatures = null)
{
    /// <summary>The spans, in order; empty for a zero or deleted morph, and null when the place is unknown or was never recorded.</summary>
    [JsonIgnore]
    public IReadOnlyList<MorphSpan>? Spans => (Place as MorphPlace.Placed)?.Spans;

    /// <summary>What <c>--signature morphs</c> counts of this morph: entry (form when none), MSA, inflection type and text.</summary>
    public string ShapeKey() => (EntryId ?? Form) + "/" + Msa + "/" + InflType + "/" + Text;

    /// <summary>The reason the place is unknown; null when it is known or was never recorded.</summary>
    [JsonIgnore]
    public string? SpanReason => (Place as MorphPlace.Unplaced)?.Reason;

    /// <summary>The first span's start to the last span's end, or null for a zero, deleted or unplaced morph; the stretch that readings compare by.</summary>
    [JsonIgnore]
    public MorphSpan? Extent => Spans is { Count: > 0 } spans ? new MorphSpan(spans[0].Start, spans[^1].End) : null;

    /// <summary>The entry of the morph: the one the stored row, the reading's identity or an export names, else the lexicon's.</summary>
    [JsonIgnore]
    public string? EntryId => Entry ?? Lexicon?.Entry;

    /// <summary>The kind of the morph: the one the reading's identity names, else the lexicon's; null when neither is known.</summary>
    [JsonIgnore]
    public string? KindId => Kind ?? Lexicon?.Kind;

    /// <summary>The identity two readings compare a morph by.</summary>
    [JsonIgnore]
    public (string Form, string Msa) Key => (Form, Msa);
}

/// <summary>One application of a morph in a reading, as its occurrences list it.</summary>
/// <param name="Allomorph">The form (allomorph) id.</param>
/// <param name="Msa">The morphosyntactic analysis id.</param>
/// <param name="InflType">The inflection type, when the parser gives one.</param>
/// <param name="Guessed">The text the parser guessed for a root the lexicon does not list.</param>
public sealed record ShownMorph(string Allomorph, string Msa,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InflType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Guessed = null);

/// <summary>One reading of a word: its morphs in surface order.</summary>
/// <param name="Morphs">The ordered morphs.</param>
/// <param name="Signature">PanGloss's own signature of the reading when its batch gives one; null today.</param>
/// <param name="Identity">The reading's canonical identity digest read against its grammar's project, the one a Trial compares; it includes the MSA's feature values. Null when the reading was not read against a project.</param>
/// <param name="Unattributed">The runs of the surface no morph owns, each with its reason; null when none, or when the spans of the reading cannot be trusted.</param>
/// <param name="Shape">With <c>--signature morphs</c>, the reading's morphs as entry, MSA, inflection type and surface text, so two allomorphs of one entry that spell alike read the same; null with <c>--signature allomorphs</c>.</param>
/// <param name="Approved">Whether a person approved this reading in the FieldWorks project.</param>
/// <param name="Occurrences">
/// Every morph list of the reading with each repeated ending kept; null when the parse did not record them, so
/// <paramref name="Morphs"/> may name a repeated ending once.
/// </param>
/// <param name="OccurrenceForms">By allomorph id, the listed form of an allomorph that <paramref name="Occurrences"/> names and <paramref name="Morphs"/> does not.</param>
/// <param name="SplitOfListedEntry">
/// The id of a listed entry this compound reading splits into parts, when the parser marked it. Information only: no
/// identity or comparison reads it, absent does not say the reading is no split, and it does not say the split is right.
/// </param>
public sealed record WordReading(IReadOnlyList<ReadingMorph> Morphs, string? Signature = null, string? Identity = null,
    [property: JsonIgnore] string? Shape = null, [property: JsonIgnore] IReadOnlyList<UnattributedSpan>? Unattributed = null,
    [property: JsonIgnore] bool Approved = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<IReadOnlyList<ShownMorph>>? Occurrences = null,
    [property: JsonIgnore] IReadOnlyDictionary<string, string>? OccurrenceForms = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SplitOfListedEntry = null);

/// <summary>What a reading's signature identifies each morph by when <c>--vs</c> compares two grammars (<c>--signature</c>).</summary>
public enum SignatureForm
{
    /// <summary>The allomorph id, with the MSA and inflection type: a merge of two allomorphs changes the signature. The default.</summary>
    Allomorphs,

    /// <summary>The entry, MSA, inflection type and surface shape: the allomorph id is not counted, so a merge of same-shape allomorphs does not change the signature.</summary>
    Morphs,
}

/// <summary>The names of <see cref="SignatureForm"/> on the command line.</summary>
public static class SignatureForms
{
    /// <summary>The names, the default first.</summary>
    public static IReadOnlyList<string> Names { get; } = ["allomorphs", "morphs"];

    /// <summary>Reads a name; null is the default, and a name outside <see cref="Names"/> is false.</summary>
    public static bool TryParse(string? text, out SignatureForm form)
    {
        form = SignatureForm.Allomorphs;
        if (text is null) return true;
        if (text == "morphs") form = SignatureForm.Morphs;
        return text is "morphs" or "allomorphs";
    }
}

/// <summary>Every reading of one word type with the state of its parse.</summary>
/// <param name="State">One of <see cref="ReadingStates"/>.</param>
/// <param name="Readings">The readings the parse produced.</param>
/// <param name="RefusedListedStemGuesses">Guessed roots refused because they matched a listed stem; null when off or none.</param>
public sealed record WordReadings(string State, IReadOnlyList<WordReading> Readings,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? RefusedListedStemGuesses = null)
{
    private readonly IReadOnlyList<WordReading> _readings = EqualReadings.Once(Readings, EqualReadings.Words, EqualReadings.Merge).Readings;

    /// <summary>The readings, equal ones held once (<see cref="EqualReadings"/>).</summary>
    public IReadOnlyList<WordReading> Readings
    {
        get => _readings;
        init => _readings = EqualReadings.Once(value, EqualReadings.Words, EqualReadings.Merge).Readings;
    }

    /// <summary>Whether the readings may be fewer than the grammar's.</summary>
    public bool MayBeIncomplete => ReadingStates.MayBeIncomplete(State);
}

/// <summary>The cached corpus parse as the readings queries see it.</summary>
public interface IReadingSource
{
    /// <summary>The readings of a word, or null for a word the parse was not run for.</summary>
    WordReadings? Get(string word);
}

/// <summary>A morpheme named for <c>only-via</c> and <c>--at retire:</c>: an entry, an analysis or a form id.</summary>
/// <param name="Kind"><c>entry</c>, <c>msa</c> or <c>form</c>; <c>id</c> is a bare guid taken as an analysis or a form id (the command line only).</param>
/// <param name="Id">The id, a guid.</param>
public sealed record ReadingTarget(string Kind, string Id)
{
    /// <summary>The kinds, in the order help lists them.</summary>
    public static IReadOnlyList<string> Kinds { get; } = ["entry", "msa", "form"];

    /// <summary>Whether a morph is the one named.</summary>
    public bool Matches(ReadingMorph morph) => Kind switch
    {
        "entry" => string.Equals(morph.EntryId, Id, StringComparison.OrdinalIgnoreCase),
        "msa" => string.Equals(morph.Msa, Id, StringComparison.OrdinalIgnoreCase),
        "form" => string.Equals(morph.Form, Id, StringComparison.OrdinalIgnoreCase),
        "id" => string.Equals(morph.Msa, Id, StringComparison.OrdinalIgnoreCase) || string.Equals(morph.Form, Id, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>The text form, <c>entry:ID</c>.</summary>
    public override string ToString() => Kind + ":" + Id;

    /// <summary>Reads <c>entry:ID</c>, <c>msa:ID</c> or <c>form:ID</c>; false when it is neither.</summary>
    public static bool TryParse(string text, out ReadingTarget target)
    {
        target = null!;
        var at = text.IndexOf(':');
        if (at < 0) return false;
        var kind = text[..at].Trim().ToLowerInvariant();
        var id = text[(at + 1)..].Trim();
        if (!(Kinds.Contains(kind) || kind == "id") || !Guid.TryParse(id, out var guid)) return false;
        target = new ReadingTarget(kind, guid.ToString("D"));
        return true;
    }
}

/// <summary>The counts <c>only-via</c> and <c>--at retire:</c> read from a word's reading set.</summary>
/// <param name="Readings">How many readings the word has.</param>
/// <param name="Via">How many use the target.</param>
public readonly record struct ViaCount(int Readings, int Via)
{
    /// <summary>The readings that do not use the target.</summary>
    public int Other => Readings - Via;

    /// <summary>The word has a reading and every reading uses the target.</summary>
    public bool OnlyVia => Readings > 0 && Via == Readings;

    /// <summary>Counts the readings of <paramref name="word"/> that use any of the targets.</summary>
    public static ViaCount Of(WordReadings word, IReadOnlyList<ReadingTarget> targets) =>
        new(word.Readings.Count, word.Readings.Count(reading => reading.Morphs.Any(morph => targets.Any(target => target.Matches(morph)))));
}
