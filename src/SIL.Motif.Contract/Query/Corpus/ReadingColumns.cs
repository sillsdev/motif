using SIL.Motif.Contract.Query.Readings;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>The columns of a corpus word that come from classifying or spelling out its readings: <c>cause</c>, <c>cause.detail</c>, <c>morph-seq</c>, <c>ambiguity</c> and <c>ambiguity.ids</c>.</summary>
public static class ReadingColumns
{
    /// <summary>Why the word's readings differ, one of <see cref="ReadingCause.All"/>; empty for a word with fewer than two readings.</summary>
    public const string Cause = "cause";

    /// <summary>The sub-label of a same-segmentation cause.</summary>
    public const string CauseDetail = "cause.detail";

    /// <summary>The distinct morph sequences of the word's readings, so a word with two readings has two values.</summary>
    public const string MorphSeq = "morph-seq";

    /// <summary>The readings' difference signature: the morphs every reading shares removed, each alternative as form.gloss, joined by <c> | </c>; empty for a word with fewer than two readings.</summary>
    public const string Ambiguity = "ambiguity";

    /// <summary>The identities behind <see cref="Ambiguity"/>, one value per alternative: the analysis id of each affix, the entry and analysis id of each stem.</summary>
    public const string AmbiguityIds = "ambiguity.ids";

    /// <summary>A group column only: the morphemes of the query's <c>realizes</c> predicates that the word carries.</summary>
    public const string Realizes = "realizes";

    /// <summary>Joins the morphs of a sequence.</summary>
    public const string MorphSeparator = " + ";

    /// <summary>Whether a name is one of these columns.</summary>
    public static bool IsColumn(string column) => column is Cause or CauseDetail or MorphSeq or Ambiguity or AmbiguityIds;

    /// <summary>Whether the column needs the project's lexicon (morph classes and glosses) as well as the readings.</summary>
    public static bool NeedsProject(string column) => column is Cause or CauseDetail or Ambiguity or AmbiguityIds;

    /// <summary>Whether a word can have several values in the column, so a grouping counts it under each.</summary>
    public static bool IsMulti(string column) => column is MorphSeq or AmbiguityIds or Realizes;

    /// <summary>One morph of a sequence: its text, then <c>/</c> and its gloss when the project gives one; the head of its analysis id when no text was placed.</summary>
    public static string Label(ReadingMorph morph) =>
        (morph.Text.Length > 0 ? morph.Text : morph.Msa.Length >= 8 ? morph.Msa[..8] : morph.Msa) + (morph.Gloss is { Length: > 0 } ? "/" + morph.Gloss : "");

    /// <summary>The values of <paramref name="column"/> for a word; empty when the word has none.</summary>
    public static IReadOnlyList<string> Values(WordReadings? word, string column, Func<WordReading, bool>? keepReading = null)
    {
        if (word is null) return [];
        if (column == MorphSeq)
            return [.. word.Readings.Where(reading => keepReading?.Invoke(reading) ?? true).Select(reading => string.Join(MorphSeparator, reading.Morphs.Select(Label))).Distinct(StringComparer.Ordinal)];
        if (word.Readings.Count < 2) return [];
        if (column == Ambiguity) return ReadingAmbiguity.Of(word.Readings) is { Count: > 0 } found ? [string.Join(ReadingAmbiguity.AlternativeSeparator, found.Select(alternative => alternative.Text))] : [];
        if (column == AmbiguityIds) return [.. ReadingAmbiguity.Of(word.Readings).Select(alternative => alternative.Ids)];
        var (cause, detail) = ReadingCause.Classify(word.Readings);
        return column == Cause ? [cause] : detail is null ? [] : [detail];
    }
}
