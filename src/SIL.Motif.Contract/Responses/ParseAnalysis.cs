using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Responses;

/// <summary>One FieldWorks parse morph with portable source GUIDs and conditional guessed text.</summary>
public sealed record ParseMorph(string? Form, string? Msa, string? InflType, string? GuessedString);

/// <summary>The ordered morph bundles of one parser reading.</summary>
public sealed record ParseAnalysis(IReadOnlyList<ParseMorph> Morphs) : IShownReading
{
    bool IShownReading.WritesOccurrences => ShownMorphs.Adds(Morphs, Occurrences,
        morph => morph.Msa, Morphs.Any(morph => morph.GuessedString is not null));

    private readonly ReadingSignature? _signature;
    private readonly Lazy<ReadingSignature>? _onDemand;

    /// <summary>The canonical Reading identity frozen against the measured project, when captured.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReadingSignature? Signature
    {
        get => _onDemand is null ? _signature : _onDemand.Value;
        init => (_signature, _onDemand) = (value, null);
    }

    // The store reader has already checked the morphemes, so building later cannot refuse them.
    internal Lazy<ReadingSignature> SignatureOnDemand
    {
        init => (_signature, _onDemand) = (null, value);
    }

    internal bool SignatureAwaitsFirstRead => _onDemand is { IsValueCreated: false };

    /// <summary>Lexicon evidence for each ordered morpheme, when inspected against the measured project.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReadingAcceptance>? MorphemeAcceptance { get; init; }

    /// <summary>
    /// Every morph list of this reading with each repeated ending kept (<see cref="ShownMorphs"/>); null when the parse did not
    /// record them. Equality leaves it out, so it changes no count and no comparison with an approved reading.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<IReadOnlyList<ParseMorph>>? Occurrences { get; init; }

    /// <summary>
    /// The id of a listed entry this compound reading splits into parts, as the parser marked it; null when it did not
    /// mark it, which does not say the reading is no split. Nor does the mark say the split is right. It is information
    /// only: equality, counts, comparisons and digests leave it out.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SplitOfListedEntry { get; init; }

    /// <summary>Compares the morphs, the Signature's value and the evidence list.</summary>
    public bool Equals(ParseAnalysis? other) => ReferenceEquals(this, other) || other is not null &&
        object.Equals(Morphs, other.Morphs) && object.Equals(Signature, other.Signature) &&
        object.Equals(MorphemeAcceptance, other.MorphemeAcceptance);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Morphs, Signature, MorphemeAcceptance);
}

/// <summary>Whether a parser observation has an identified lexicon Reading.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReadingAcceptance>))]
public enum ReadingAcceptance
{
    [JsonStringEnumMemberName("lexicon-backed")] LexiconBacked,
    [JsonStringEnumMemberName("guessed")] Guessed,
    [JsonStringEnumMemberName("unresolved")] Unresolved,
}

/// <summary>The scalar-value and byte offset where PanGloss failed to segment an invalid-shape word.</summary>
public sealed record UnsegmentablePosition(int CharIndex, int Offset);

/// <summary>One batch case's morphology and search termination, including partial findings.</summary>
public sealed record ParseWordEvidence(
    string Schema, int Index, string Word, int ElapsedMs, bool Capped, bool TimedOut, bool InvalidShape,
    IReadOnlyList<ParseAnalysis> Analyses, IReadOnlyList<string> Unavailable)
{
    private readonly (IReadOnlyList<ParseAnalysis> Readings, IReadOnlyList<int>? Positions) _analyses =
        EqualReadings.Once(Analyses, EqualReadings.Analyses, EqualReadings.Merge);

    /// <summary>The word's readings, equal ones held once (<see cref="EqualReadings"/>).</summary>
    public IReadOnlyList<ParseAnalysis> Analyses
    {
        get => _analyses.Readings;
        init => _analyses = EqualReadings.Once(value, EqualReadings.Analyses, EqualReadings.Merge);
    }

    public IReadOnlyList<string> Unavailable { get; init; } = Unavailable;

    /// <summary>
    /// Position where segmentation failed on an <see cref="InvalidShape"/> row; persisted additively when non-null
    /// so Trial reports and cached checks retain grapheme causes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UnsegmentablePosition? UnsegmentableAt { get; init; }

    /// <summary>
    /// Where each of <see cref="Analyses"/> stood among the readings given, when a copy was left out; null otherwise.
    /// A list stored in step with those readings is read at these positions.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<int>? ReadingPositions => _analyses.Positions;

    /// <summary>The <c>schemaVersion</c> of the <c>pangloss.parse-analysis</c> row this evidence was read from.</summary>
    public int SchemaVersion { get; init; } = 1;

    public ParserRefusal? Refusal { get; init; }
    /// <summary>
    /// Whether the search of a compound's affixed member stopped at its fixed depth. <see cref="Capped"/> is then true
    /// too, and no work, time or memory limit changes the result.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DepthCapped { get; init; }
    /// <summary>
    /// Whether the parser's memory limit stopped this word, on a row kept from a batch that did not finish. The parser's
    /// own row says only that the word was capped. A finished batch records this in the word's outcome instead.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MemoryCapped { get; init; }
    /// <summary>The analysis attempts attributed to this word by batch statistics.</summary>
    public int? Attempts { get; init; }
    /// <summary>Whether the PanGloss sound screen rejected this word without running a full parse.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Screened { get; init; }
    /// <summary>
    /// Candidate guessed roots refused because their surface form matched a listed stem; omitted when off or empty.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RefusedListedStemGuess>? RefusedListedStemGuesses { get; init; }
}

/// <summary>The listed stem a refused guessed root matched.</summary>
public sealed record MatchedListedStem(string Kind, string EntryId)
{
    /// <summary>The matched grammar stem allomorph id when <see cref="Kind"/> is <c>grammar</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AllomorphId { get; init; }

    /// <summary>The matched overlay realization id when <see cref="Kind"/> is <c>supplied</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RealizationId { get; init; }
}

/// <summary>One candidate guessed root refused because its case-sensitive NFD form matched a listed stem.</summary>
public sealed record RefusedListedStemGuess(string Guess, MatchedListedStem Matched, int Stratum, string Reason)
{
    /// <summary>The distinct refused guess forms in order.</summary>
    public static IReadOnlyList<string> StemsOf(IReadOnlyList<RefusedListedStemGuess>? refused) =>
        refused is { Count: > 0 }
            ? [.. refused.Select(item => item.Guess).Distinct(StringComparer.Ordinal)]
            : [];
}

/// <summary>A parser refusal code and its recorded explanation, independent of parse completion.</summary>
public sealed record ParserRefusal(string Code, string Reason);

/// <summary>One approved bundle's source references and literal form alternatives.</summary>
public sealed record ApprovedMorph(string? Form, string? Msa, string? InflType, IReadOnlyList<string> Forms);

/// <summary>An approved reading frozen from the source used for parsing.</summary>
public sealed record ApprovedMorphology(IReadOnlyList<ApprovedMorph> Morphs)
{
    /// <summary>The canonical ID of the source analysis, or <see langword="null"/> when it is not stored.</summary>
    public string? SourceAnalysisId { get; init; }

    public string? SourceWordformGuid { get; init; }
    public string? WritingSystem { get; init; }
}

/// <summary>Positive expectation matches; the status preserves incomplete and unavailable searches.</summary>
public sealed record WordCorrectness(
    int Expected, int Matched, string Status, IReadOnlyList<ApprovedMorphology> Expectations,
    IReadOnlyList<int> Unmatched)
{
    public IReadOnlyList<string> Unavailable { get; init; } = new string[0];
}

/// <summary>
/// One parser reading as a person reads an interlinear gloss: its morphs in order, each resolved from the
/// identifiers in the matching <see cref="ParseAnalysis"/> to the form, gloss and category the project gives it.
/// </summary>
public sealed record ParserReading(IReadOnlyList<ParserReadingMorph> Morphs) : IShownReading
{
    bool IShownReading.WritesOccurrences => ShownMorphs.Adds(Morphs, Occurrences,
        morph => morph.GrammaticalInfoId, Morphs.Any(morph => morph.Guessed));

    /// <summary>
    /// Every morph list of this reading with each repeated ending kept (<see cref="ShownMorphs"/>); omitted when the parse did not
    /// record them, so <see cref="Morphs"/> may name a repeated ending once.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<IReadOnlyList<ParserReadingMorph>>? Occurrences { get; init; }

    /// <summary>The canonical ID of this stored project analysis, or <see langword="null"/> for parser output.</summary>
    public string? StoredAnalysisId { get; init; }

    /// <summary>The project's opinion of this stored analysis, or <see langword="null"/> when it is not known.</summary>
    public string? StoredAnalysisOpinion { get; init; }

    /// <summary>
    /// Canonical identity from the measured source or stored native analysis. Null means identity is unavailable.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public ReadingSignature? Signature { get; init; }

    /// <summary>The stored source morphology used by the ADR 0020 analysis matcher.</summary>
    public ApprovedMorphology? Identity { get; init; }

    /// <summary>
    /// This reading's place among the word's distinct readings as the parser emitted them, which its reading
    /// grades follow; <see langword="null"/> when the reading was not reordered.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? SourceIndex { get; init; }

    /// <summary>
    /// The id of a listed entry this compound reading splits into parts, when the parser marked it; omitted when not
    /// marked, which does not say the reading is no split. The mark does not say the split is right.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SplitOfListedEntry { get; init; }
}

/// <summary>One morph of a <see cref="ParserReading"/>.</summary>
/// <param name="Form">The allomorph as written, with its morph type's affix markers, such as <c>-a</c>.</param>
/// <param name="Gloss">The gloss of the sense that uses this grammatical info, or empty when none does.</param>
/// <param name="Category">The grammatical info's interlinear abbreviation, such as <c>v</c> or <c>v:Any</c>.</param>
/// <param name="InflectionType">The irregularly inflected form type's abbreviation, when the reading used one.</param>
/// <param name="Guessed">Whether the parser guessed this morph rather than finding it in the lexicon.</param>
/// <param name="FieldWorksLink">A <c>silfw:</c> link opening the morph's entry, or <see langword="null"/>.</param>
public sealed record ParserReadingMorph(
    string Form, string Gloss, string Category, string? InflectionType, bool Guessed, string? FieldWorksLink)
{
    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? FormWritingSystem { get; init; }

    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? GlossWritingSystem { get; init; }

    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? CategoryWritingSystem { get; init; }

    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? InflectionTypeWritingSystem { get; init; }

    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? EntryWritingSystem { get; init; }

    /// <summary>
    /// The morph in the project's other vernacular writing system, marked like <c>Form</c>, taken from the allomorph's
    /// stored spelling and falling back to <c>Form</c> when it has none; null when the project has one vernacular
    /// writing system or the morph is guessed or unresolved.
    /// </summary>
    public string? ScriptForm { get; init; }

    /// <summary>The entry's lexeme form, marked with the morph type, or <see langword="null"/> when unresolved.</summary>
    public string? Entry { get; init; }

    /// <summary>
    /// The GUID of the allomorph this morph uses, as the reading names it whether or not the project still holds
    /// it, or <see langword="null"/> when the reading names none.
    /// </summary>
    public string? AllomorphId { get; init; }

    /// <summary>
    /// The GUID of the grammatical info this morph uses, as the reading names it whether or not the project still
    /// holds it, or <see langword="null"/> when the reading names none.
    /// </summary>
    public string? GrammaticalInfoId { get; init; }
}
