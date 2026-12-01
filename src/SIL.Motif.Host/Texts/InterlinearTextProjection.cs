namespace SIL.Motif.Host.Texts;

/// <summary>
/// Motif's own reading of one FieldWorks Text: the immutable spine every reader of a Text's paragraphs and
/// words works from.
/// </summary>
/// <param name="Guid">The Text's own identity, carried through unchanged from LibLCM.</param>
/// <param name="Title">
/// The Text's name in every populated writing system, each becoming one <c>item type="title"</c>.
/// </param>
/// <param name="Paragraphs">
/// The Text's <see cref="SIL.LCModel.IText.ContentsOA"/>, in <see cref="SIL.LCModel.IStText.ParagraphsOS"/>
/// order — never reordered.
/// </param>
public sealed record InterlinearTextProjection(
    Guid Guid,
    IReadOnlyList<FlexItem> Title,
    IReadOnlyList<InterlinearParagraph> Paragraphs);

/// <param name="Guid">The paragraph's own identity.</param>
/// <param name="Phrases">The paragraph's segments, in <c>SegmentsOS</c> order.</param>
public sealed record InterlinearParagraph(Guid Guid, IReadOnlyList<InterlinearPhrase> Phrases);

/// <param name="Guid">The segment's own identity.</param>
/// <param name="Items">
/// Segment-level items — free and literal translation, when present — never the words themselves.
/// </param>
/// <param name="Words">The segment's analyses, in <c>AnalysesRS</c> order.</param>
public sealed record InterlinearPhrase(
    Guid Guid, IReadOnlyList<FlexItem> Items, IReadOnlyList<InterlinearWord> Words);

/// <param name="WordformGuid">
/// The linked <c>WfiWordform</c>'s identity, or <see langword="null"/> for a punctuation occurrence,
/// which LibLCM represents with no wordform at all.
/// </param>
/// <param name="AnalysisStatus">
/// One of <see cref="InterlinearAnalysisStatus"/>'s three values. Carried on the word here because that
/// is where this projection's callers read it; the FLExText schema itself places the corresponding
/// <c>analysisStatus</c> attribute on <c>morphemes</c>, present only when <paramref name="Morphemes"/> is
/// non-empty — see the writers.
/// </param>
/// <param name="Items">Word-level items — surface form, and category when an analysis chose one.</param>
/// <param name="Morphemes">
/// The chosen analysis's morph bundles in <c>MorphBundlesOS</c> order, empty for an unanalysed word or
/// punctuation.
/// </param>
public sealed record InterlinearWord(
    Guid? WordformGuid,
    string AnalysisStatus,
    IReadOnlyList<FlexItem> Items,
    IReadOnlyList<InterlinearMorpheme> Morphemes);

/// <param name="MorphGuid">The chosen allomorph's identity, or <see langword="null"/> when none is set.</param>
/// <param name="Items">Morpheme-level items — form, citation form, gloss, and category abbreviation.</param>
public sealed record InterlinearMorpheme(Guid? MorphGuid, IReadOnlyList<FlexItem> Items);

/// <summary>
/// One FLExText <c>item</c> element, collapsed to its three attributes: which kind of content it carries,
/// which writing system it is written in, and the text itself.
/// </summary>
public sealed record FlexItem(string Type, string Lang, string Value);

/// <summary>
/// The three states <see cref="InterlinearWord.AnalysisStatus"/> can hold. FLExText's own
/// <c>analysisStatusTypes</c> enumeration is finer (it also distinguishes how a guess was produced); this
/// projection keeps only the distinction Motif's writers and reader agree on, and the XML writer maps
/// <see cref="Approved"/> to <c>humanApproved</c> and <see cref="Unapproved"/> to <c>guess</c>.
/// </summary>
public static class InterlinearAnalysisStatus
{
    /// <summary>No analysis is chosen for this occurrence — a bare wordform or a punctuation form.</summary>
    public const string Unanalysed = "unanalysed";

    /// <summary>An analysis is chosen and the project's human agent has approved it.</summary>
    public const string Approved = "approved";

    /// <summary>An analysis is chosen but carries no human approval evaluation.</summary>
    public const string Unapproved = "unapproved";
}
