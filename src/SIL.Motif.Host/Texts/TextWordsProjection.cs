using SIL.Motif.Host.PanGloss;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Texts;

/// <summary>
/// The Text words data derived from one saved Baseline: its Texts, and every wordform their tokens use. It is
/// stored one Text and one wordform per row, so the Texts page reads only what the chosen Texts need.
/// </summary>
public sealed record TextWordsProjection(
    IReadOnlyList<TextWordsProjectedText> Texts,
    IReadOnlyList<TextWordsProjectedWordform> Wordforms);

/// <summary>
/// One Text with its ordered lines, and each analysis its tokens chose, stored once and referred to by key.
/// </summary>
public sealed record TextWordsProjectedText(
    Guid TextId,
    string Title,
    IReadOnlyList<TextWordsProjectedLine> Lines,
    IReadOnlyList<TextWordsProjectedAnalysis> Analyses)
{
    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? TitleWritingSystem { get; init; }

    /// <summary>True for a Text that is not evidence (<see cref="CountedTexts"/>): it is read only when named.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NotCounted { get; init; }
}

/// <summary>One line in a Text, retaining its source sentence and ordered token evidence.</summary>
public sealed record TextWordsProjectedLine(
    int Number,
    string Sentence,
    IReadOnlyList<TextWordsProjectedToken> Tokens,
    Guid ParagraphId,
    Guid SegmentId,
    bool ParseIsCurrent)
{
    /// <summary>The source paragraph's named style; Normal when none was authored.</summary>
    public string SentenceStyle { get; init; } = "Normal";

    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? SentenceWritingSystem { get; init; }
}

/// <summary>
/// One source token and all ordered wordform alternatives that contribute to Text words. A word token names its
/// chosen analysis by the key of an entry in its Text's <see cref="TextWordsProjectedText.Analyses"/>.
/// </summary>
public sealed record TextWordsProjectedToken(
    string Text,
    IReadOnlyList<WritingSystemText> Forms,
    Guid? WordformId,
    string? Status,
    string? AnalysisKey,
    string? WordGloss,
    string? Category,
    FieldWorksLinkTarget? WordLinkTarget,
    int OccurrenceIndex,
    Guid? AnalysisId)
{
    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? TextWritingSystem { get; init; }

    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? WordGlossWritingSystem { get; init; }

    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? CategoryWritingSystem { get; init; }
}

/// <summary>Project-level analysis standing for one wordform in the Baseline.</summary>
public sealed record TextWordsProjectedWordform(
    Guid WordformId,
    IReadOnlyList<TextWordsProjectedAnalysis> Approved,
    IReadOnlyList<TextWordsProjectedAnalysis> Disapproved,
    int CandidateCount,
    bool IncorrectSpelling,
    IReadOnlyList<TextWordsProjectedAnalysis> Analyses)
{
    /// <summary>The first eligible vernacular spelling in project order, normalized for counting.</summary>
    public string? CoverageSpelling { get; init; }

    /// <summary>The writing-system identity paired with <see cref="CoverageSpelling"/>.</summary>
    public string? CoverageWritingSystem { get; init; }

    /// <summary>Why occurrences are excluded from coverage, or null for eligible wordforms.</summary>
    public string? CoverageExclusion { get; init; }
}

/// <summary>
/// One stored analysis and its ordered display-ready morphology. Its key is the analysis content digest, so two
/// analyses sharing a key share their morphs and display the same.
/// </summary>
public sealed record TextWordsProjectedAnalysis(
    string Key,
    IReadOnlyList<TextWordsProjectedMorph> Morphs)
{
    public Guid AnalysisId { get; init; }
    public string Opinion { get; init; } = string.Empty;
    public ApprovedMorphology? Identity { get; init; }
}

/// <summary>One display-ready morph with a stable target for a request-specific FieldWorks link.</summary>
public sealed record TextWordsProjectedMorph(
    string Form,
    string Gloss,
    string Category,
    string? InflectionType,
    bool Guessed,
    FieldWorksLinkTarget? LinkTarget)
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

    /// <summary>The morph in the project's other vernacular writing system, as the live reading names it; null when none.</summary>
    public string? ScriptForm { get; init; }

    public string? Entry { get; init; }
}
