using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;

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

    /// <summary>A where and group column: the stem of each distinct reading, as headword/gloss; a word whose readings use two stems has two values.</summary>
    public const string Stem = "stem";

    /// <summary>A where and group column: the allomorph of the stem each reading used, as headword/gloss:form, the form as the project lists the allomorph; the stem's other allomorphs are other values, so a group counts the words per allomorph.</summary>
    public const string StemAllomorph = "stem-allomorph";

    /// <summary>A where and group column: the morph before the stem and the stem allomorph, as text/gloss + headword/gloss:form, or <c>(start)</c> when the stem is first.</summary>
    public const string StemPrev = "stem-prev";

    /// <summary>A where and group column: the stem allomorph and the morph after it, as headword/gloss:form + next, or <c>(end)</c> when the stem is last.</summary>
    public const string StemNext = "stem-next";

    /// <summary>Whether every reading of the word is built (compound, derived, or mixed); null otherwise.</summary>
    public const string Built = "built";

    /// <summary>Span-free gloss sequence for each distinct reading (<c>part + part</c>).</summary>
    public const string PartsGloss = "parts-gloss";

    /// <summary>Whether the word has at least one reading and every reading uses a stub entry.</summary>
    public const string StubOnly = "stub-only";

    /// <summary>A group column only: the morphemes of the query's <c>realizes</c> predicates that the word carries.</summary>
    public const string Realizes = "realizes";

    /// <summary>Joins the morphs of a sequence.</summary>
    public const string MorphSeparator = " + ";

    /// <summary>Declarative metadata for one reading column.</summary>
    /// <param name="Name">The engine column name.</param>
    /// <param name="RequiresSpans">Whether computing this column requires surface morph spans.</param>
    public sealed record Descriptor(string Name, bool RequiresSpans);

    /// <summary>Every reading column and whether it requires surface morph spans.</summary>
    public static IReadOnlyDictionary<string, Descriptor> Descriptors { get; } =
        new Dictionary<string, Descriptor>(StringComparer.Ordinal)
        {
            [Cause] = new(Cause, RequiresSpans: true),
            [CauseDetail] = new(CauseDetail, RequiresSpans: true),
            [Ambiguity] = new(Ambiguity, RequiresSpans: true),
            [AmbiguityIds] = new(AmbiguityIds, RequiresSpans: true),
            [MorphSeq] = new(MorphSeq, RequiresSpans: true),
            [Stem] = new(Stem, RequiresSpans: false),
            [StemAllomorph] = new(StemAllomorph, RequiresSpans: true),
            [StemPrev] = new(StemPrev, RequiresSpans: true),
            [StemNext] = new(StemNext, RequiresSpans: true),
            [Built] = new(Built, RequiresSpans: false),
            [PartsGloss] = new(PartsGloss, RequiresSpans: false),
            [StubOnly] = new(StubOnly, RequiresSpans: false),
            [Realizes] = new(Realizes, RequiresSpans: true),
        };

    /// <summary>Whether a name is one of these columns.</summary>
    public static bool IsColumn(string column) =>
        column != Realizes && Descriptors.ContainsKey(column);

    /// <summary>Whether computing <paramref name="column"/> requires surface morph spans.</summary>
    public static bool RequiresSpans(string column) =>
        Descriptors.TryGetValue(column, out var descriptor) && descriptor.RequiresSpans;


    /// <summary>Whether a word can have several values in the column, so a grouping counts it under each.</summary>
    public static bool IsMulti(string column) =>
        (IsColumn(column) || column == Realizes) && Subjects.ReadSubjects.Words.FindByEngineName(column)?.Kind == Subjects.SubjectColumnKind.Multi;

    /// <summary>One morph of a sequence: its text, then <c>/</c> and its gloss when the project gives one; the head of its analysis id when no text was placed.</summary>
    public static string Label(ReadingMorph morph) =>
        (morph.Text.Length > 0 ? morph.Text : morph.Msa.Length >= 8 ? morph.Msa[..8] : morph.Msa) + (morph.Lexicon is { GlossLabel: { Length: > 0 } label } ? "/" + label : "");

    /// <summary>The values of <paramref name="column"/> for a word; empty when the word has none.</summary>
    public static IReadOnlyList<string> Values(WordReadings? word, string column, Func<WordReading, bool>? keepReading = null)
    {
        if (word is null) return [];
        if (column == Built)
            return BuiltReadings.Classify(word) is { } built ? [built] : [];
        if (column == PartsGloss)
            return BuiltReadings.PartsGlosses(word);
        if (column == StubOnly)
            return StubReadings.Classify(word) is { } stubOnly ? [stubOnly ? "true" : "false"] : [];
        if (column == MorphSeq)
            return [.. word.Readings.Where(reading => keepReading?.Invoke(reading) ?? true).Select(Once).Distinct(StringComparer.Ordinal)];
        if (column is Stem or StemAllomorph or StemNext or StemPrev)
            return [.. word.Readings.Where(reading => keepReading?.Invoke(reading) ?? true).SelectMany(reading => StemValues(reading, column)).Distinct(StringComparer.Ordinal)];
        if (word.Readings.Count < 2) return [];
        if (column == Ambiguity) return ReadingAmbiguity.Of(word.Readings) is { Count: > 0 } found ? [string.Join(ReadingAmbiguity.AlternativeSeparator, found.Select(alternative => alternative.Text))] : [];
        if (column == AmbiguityIds) return [.. ReadingAmbiguity.Of(word.Readings).Select(alternative => alternative.Ids)];
        var (cause, detail) = ReadingCause.Classify(word.Readings);
        return column == Cause ? [cause] : detail is null ? [] : [detail];
    }

    /// <summary>
    /// The morph sequences a row shows, with every repeat the parse recorded. Filters, groups and counts read
    /// <see cref="Values"/>, which names a repeated ending once.
    /// </summary>
    public static IReadOnlyList<string> ShownSequences(WordReadings? word) => word is null ? [] :
        [.. word.Readings.SelectMany(Sequences).Distinct(StringComparer.Ordinal)];

    private static IEnumerable<string> Sequences(WordReading reading)
    {
        var repeated = Repeated(reading);
        if (reading.Occurrences is not { Count: > 0 } lists)
            return [string.Join(MorphSeparator, reading.Morphs.Select(InRow))];
        return lists.Select(list => string.Join(MorphSeparator, list.Select(shown => Applied(reading, shown, repeated))));
    }

    private static string Once(WordReading reading)
    {
        var repeated = Repeated(reading);
        return string.Join(MorphSeparator, reading.Morphs.Select(morph => Named(morph, repeated)));
    }

    // PanGloss joins the text of every application into the one morph it names for a morpheme.
    private static IReadOnlySet<string> Repeated(WordReading reading) => ShownMorphs.Repeated(
        reading.Morphs.Select(morph => morph.Msa), reading.Occurrences?.Select(list => list.Select(shown => shown.Msa)));

    private static string Named(ReadingMorph morph, IReadOnlySet<string> repeated) =>
        repeated.Contains(morph.Msa) ? Listed(morph, morph.GuessedString ?? morph.ListedForm) : Label(morph);

    private static string Applied(WordReading reading, ShownMorph shown, IReadOnlySet<string> repeated)
    {
        var named = reading.Morphs.FirstOrDefault(morph =>
            morph.Form == shown.Allomorph && morph.Msa == shown.Msa && morph.InflType == shown.InflType);
        if (named is not null && !repeated.Contains(shown.Msa)) return InRow(named);
        var morpheme = named ?? reading.Morphs.FirstOrDefault(morph => morph.Msa == shown.Msa)
            ?? new ReadingMorph(shown.Allomorph, shown.Msa, "", MorphPlace.NotRecorded);
        var form = shown.Guessed ?? named?.ListedForm ?? reading.OccurrenceForms?.GetValueOrDefault(shown.Allomorph);
        return Listed(morpheme, string.IsNullOrEmpty(form) ? morpheme.Lexicon?.Headword : form);
    }

    // Only a row reads this: groups and --where keep Label, so their values stay as they are.
    private static string InRow(ReadingMorph morph)
    {
        if (morph.Text.Length > 0) return Label(morph);
        var form = morph.GuessedString ?? morph.ListedForm;
        return Listed(morph, string.IsNullOrEmpty(form) ? morph.Lexicon?.Headword : form);
    }

    // No surface text: the guess or listed form, else the gloss; an id only for an analysis the lexicon lacks.
    private static string Listed(ReadingMorph morph, string? form)
    {
        var gloss = morph.Lexicon?.GlossLabel;
        if (string.IsNullOrEmpty(form))
        {
            if (!string.IsNullOrEmpty(gloss)) return gloss;
            if (morph.Lexicon is not { Found: true } known) return Label(morph with { Text = "" });
            return known.Headword is { Length: > 0 } headword ? headword : "(no gloss)";
        }
        return string.IsNullOrEmpty(gloss) ? form : form + "/" + gloss;
    }

    // One value per stem morph; an unlisted allomorph form shows as ~ and the surface text.
    private static IEnumerable<string> StemValues(WordReading reading, string column)
    {
        var repeated = Repeated(reading);
        for (var at = 0; at < reading.Morphs.Count; at++)
        {
            var morph = reading.Morphs[at];
            if (morph.KindId != MorphKinds.Stem) continue;
            var stem = (morph.Lexicon?.Headword is { Length: > 0 } headword ? headword : morph.EntryId ?? Named(morph, repeated)) + (morph.Lexicon is { GlossLabel: { Length: > 0 } label } ? "/" + label : "");
            if (column == Stem) { yield return stem; continue; }
            var allomorph = stem + ":" + (morph.ListedForm is { Length: > 0 } listed ? listed : "~" + (morph.Text.Length > 0 && !repeated.Contains(morph.Msa) ? morph.Text : morph.Form));
            yield return column switch
            {
                StemAllomorph => allomorph,
                StemPrev => (at > 0 ? Named(reading.Morphs[at - 1], repeated) : "(start)") + MorphSeparator + allomorph,
                _ => allomorph + MorphSeparator + (at + 1 < reading.Morphs.Count ? Named(reading.Morphs[at + 1], repeated) : "(end)"),
            };
        }
    }
}
