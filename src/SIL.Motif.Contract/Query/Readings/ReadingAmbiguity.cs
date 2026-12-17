
namespace SIL.Motif.Contract.Query.Readings;

/// <summary>
/// The reading-difference signature of a word with several readings: the morphs every reading shares are removed, and what is left of each
/// reading is one alternative. Equal signatures mean the same difference, so doubles group into patterns.
/// </summary>
public static class ReadingAmbiguity
{
    /// <summary>Joins the alternatives of a signature.</summary>
    public const string AlternativeSeparator = " | ";

    /// <summary>Joins the morphs of one alternative.</summary>
    public const string MorphSeparator = " ";

    /// <summary>Shown for an alternative that has nothing left after the shared morphs are removed.</summary>
    public const string Nothing = "∅";

    /// <summary>One alternative: the morphs of a reading that the other readings do not all share.</summary>
    /// <param name="Morphs">The differing morphs in surface order.</param>
    public sealed record Alternative(IReadOnlyList<ReadingMorph> Morphs)
    {
        /// <summary>The morphs as form.gloss, joined by a space; <see cref="Nothing"/> when there are none.</summary>
        public string Text => Morphs.Count == 0 ? Nothing : string.Join(MorphSeparator, Morphs.Select(Label));

        /// <summary>Identity and span, so the same morph at another span is another alternative.</summary>
        internal string Key => Ids + "@" + string.Join(",", Morphs.Select(morph => morph.Spans is null ? "?" : string.Join("+", morph.Spans.Select(span => span.Start + "-" + span.End))));

        /// <summary>The identity of each morph in the order of <see cref="Text"/>: the analysis id of an affix, the entry id and analysis id of a stem.</summary>
        public string Ids => Morphs.Count == 0 ? Nothing : string.Join(MorphSeparator, Morphs.Select(ReadingCause.Identity));
    }

    /// <summary>One morph as its text, then <c>.</c> and its gloss when the project gives one; the head of its analysis id when no text was placed.</summary>
    public static string Label(ReadingMorph morph) =>
        (morph.Text.Length > 0 ? morph.Text : morph.Msa.Length >= 8 ? morph.Msa[..8] : morph.Msa) + (morph.Lexicon is { GlossLabel: { Length: > 0 } label } ? "." + label : "");

    /// <summary>
    /// The distinct alternatives of the readings in canonical order (by identity, then span, so a gloss edit never reorders them); empty for fewer than two readings or when every
    /// reading has the same identity at every span, so the readings differ only in allomorph.
    /// </summary>
    public static IReadOnlyList<Alternative> Of(IReadOnlyList<WordReading> readings)
    {
        if (readings.Count < 2) return [];
        var found = readings.Select(reading => new Alternative(ReadingCause.Unshared(reading, readings)))
            .DistinctBy(alternative => alternative.Key, StringComparer.Ordinal)
            .OrderBy(alternative => alternative.Ids, StringComparer.Ordinal).ThenBy(alternative => alternative.Key, StringComparer.Ordinal).ToList();
        return found.Count < 2 ? [] : found;
    }

    /// <summary>The signature: the alternatives' texts joined by <see cref="AlternativeSeparator"/>; empty when there is no difference.</summary>
    public static string Signature(IReadOnlyList<WordReading> readings) => string.Join(AlternativeSeparator, Of(readings).Select(alternative => alternative.Text));
}
