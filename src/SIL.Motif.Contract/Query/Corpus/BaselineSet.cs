using System.Globalization;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>What changed for one word between the baseline grammar's parse and the target grammar's.</summary>
/// <param name="ParseState">The word's parse state under the baseline grammar.</param>
/// <param name="Readings">How many readings the baseline grammar gave it.</param>
/// <param name="Signature">The word's reading signatures under the <c>--vs</c> grammar, sorted and joined by <c> | </c>.</param>
/// <param name="ChangeKind">One of <see cref="BaselineSet.Kinds"/>, computed from the <c>--vs</c> parse to the <c>--at</c> parse.</param>
/// <param name="Form">The word's spelling on the <c>--vs</c> side when the sides are paired by wordform; null when paired by form, where it is the row's form.</param>
public sealed record BaselineCell(string ParseState, int Readings, string Signature, string ChangeKind,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Form = null)
{
    /// <summary>Whether the word reads unchanged only because a side did not record its repeated endings.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RepeatsUnknown { get; init; }

    /// <summary>The identities of the readings a <c>lost</c> word had, empty for a reading without one; null for any other kind.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string>? LostIdentities { get; init; }
}

/// <summary>
/// The comparison of <c>--vs</c> with <c>--at</c>, word by word. The columns <c>vs.parse.state</c>, <c>vs.readings</c> and <c>vs.signature</c> are the
/// <c>--vs</c> side's values (the plain <c>parse.state</c>, <c>readings</c> and <c>signature</c> are the <c>--at</c> side's), and <c>change.kind</c> is one of <see cref="Kinds"/>.
/// A word either parse could not finish (capped, timed out, no answer) is <c>unknown</c>, never gained or lost.
/// </summary>
/// <remarks>
/// A reading's morphology is its ordered morphs by form, MSA and inflection type, the parts a Trial's <c>SameMorphology</c> compares; its identity is the
/// Trial's signature digest, which also holds the MSA's feature values. A word's readings are compared: by morphology to tell a swap from a retarget, by identity (morphology where a reading has none) for <c>doubled</c>, as a Trial's second-reading evidence does. A sense-only change cannot be told from a feature change here, as the identity holds both. Exactly one kind applies,
/// the first of: <c>unknown</c>, <c>gained</c>, <c>lost</c>, then by the change in the reading count (<c>doubled</c>, <c>more-readings</c>,
/// <c>fewer-readings</c>), then, with the count equal, <c>same</c>, <c>features-changed</c>, <c>msa-retarget</c> and <c>readings-changed</c>.
/// </remarks>
public static class BaselineSet
{
    /// <summary>Whether a name is the removed column that <see cref="ChangeKindColumn"/> replaced; it is refused, never read.</summary>
    public static bool IsRemovedChangeColumn(string column) => column is "change" or "vs.change";

    /// <summary>The name of the column that holds a word's kind of change.</summary>
    public const string ChangeKindColumn = "change.kind";

    /// <summary>The word has no reading in the baseline and at least one now. A Trial's <c>gained</c> class.</summary>
    public const string Gained = "gained";
    /// <summary>The word had a reading in the baseline and has none now. A Trial's <c>lost</c> class.</summary>
    public const string Lost = "lost";
    /// <summary>The word parsed before, keeps every reading it had (by identity) and has more now: a new second reading. A Trial's <c>doubled</c> class.</summary>
    public const string Doubled = "doubled";
    /// <summary>Both parse and there are more readings now, but a reading the word had is gone.</summary>
    public const string MoreReadings = "more-readings";
    /// <summary>Both parse, and the target gives fewer readings.</summary>
    public const string FewerReadings = "fewer-readings";
    /// <summary>Both parse with the same number of readings, but a reading's morphs differ in form or inflection type, so the readings are not the same ones.</summary>
    public const string ReadingsChanged = "readings-changed";
    /// <summary>Both parse with the same number of readings, and each changed reading has a counterpart with the same entries and a different MSA (its allomorph and inflection type may differ too). A Trial's <c>msa-retarget</c> mechanism.</summary>
    public const string MsaRetarget = SIL.Motif.Contract.Review.ReadingMechanisms.MsaRetarget;
    /// <summary>Both parse with the same readings by morphology, but a reading's identity differs: the MSA's feature values (or the senses or derivation it carries) changed. A Trial's <c>features-changed</c> alert.</summary>
    public const string FeaturesChanged = SIL.Motif.Contract.Review.ReadingMechanisms.FeaturesChanged;
    /// <summary>Neither the readings nor their analyses differ.</summary>
    public const string Same = "same";
    /// <summary>
    /// The word has no wordform on both sides, so it cannot be paired by wordform and nothing is known of its change. It is counted in the
    /// header and is never gained or lost.
    /// </summary>
    public const string Unpaired = "unpaired";
    /// <summary>A parse stopped at the work limit or the timeout, or got no answer, so the change cannot be known.</summary>
    public const string Unknown = "unknown";
    /// <summary>At least one side did not parse the word because of a <c>max-words</c> limit.</summary>
    public const string NotParsed = "not-parsed";

    /// <summary>Every kind of change, in the order the help lists them.</summary>
    public static IReadOnlyList<string> Kinds { get; } = [Gained, Lost, Doubled, MoreReadings, FewerReadings, MsaRetarget, FeaturesChanged, ReadingsChanged, Same, Unpaired, Unknown, NotParsed];

    /// <summary>The columns: <c>vs.parse.state</c>, <c>vs.readings</c>, <c>vs.signature</c> and <c>change.kind</c>.</summary>
    public static IReadOnlyList<string> Columns { get; } = ["vs.parse.state", "vs.readings", "vs.signature", ChangeKindColumn];

    /// <summary>Whether a column name is a comparison column.</summary>
    public static bool IsColumn(string column) => Columns.Contains(column);

    /// <summary>Whether a comparison column holds a number.</summary>
    public static bool IsNumeric(string column) =>
        IsColumn(column) && Subjects.ReadSubjects.Words.FindByEngineName(column)?.Kind == Subjects.SubjectColumnKind.Number;

    /// <summary>Compares one word's parse under the baseline with its parse under the target grammar; a missing parse counts as failed.</summary>
    public static BaselineCell Compare(WordReadings? baseline, WordReadings? target)
    {
        var before = baseline ?? new WordReadings(ReadingStates.Failed, []);
        var now = target ?? new WordReadings(ReadingStates.Failed, []);
        var kind = Classify(before, now);
        return new BaselineCell(before.State, before.Readings.Count, SignatureText(before), kind)
        {
            LostIdentities = kind == Lost ? [.. Identities(before)] : null,
            RepeatsUnknown = kind is Same or FeaturesChanged &&
                before.Readings.Concat(now.Readings).Any(reading => reading.Occurrences is null),
        };
    }

    /// <summary>The cell of a word with no wordform on both sides: its own parse values and the kind <see cref="Unpaired"/>.</summary>
    public static BaselineCell ComparePaired(WordReadings? baseline, WordReadings? target, string? vsForm, bool paired)
    {
        var cell = Compare(baseline, target) with { Form = vsForm };
        return paired ? cell : cell with { ChangeKind = Unpaired, RepeatsUnknown = false };
    }

    private static string Classify(WordReadings before, WordReadings now)
    {
        if (before.State == ReadingStates.NotParsed || now.State == ReadingStates.NotParsed) return NotParsed;
        if (before.MayBeIncomplete || now.MayBeIncomplete) return Unknown;
        var had = before.Readings.Count;
        var has = now.Readings.Count;
        if (had == 0 && has > 0) return Gained;
        if (had > 0 && has == 0) return Lost;
        if (has > had) return KeepsAll(before, now) ? Doubled : MoreReadings;
        if (has < had) return FewerReadings;
        if (!Morphologies(before).SequenceEqual(Morphologies(now), StringComparer.Ordinal))
            return Retargets(before, now) ? MsaRetarget : ReadingsChanged;
        if (!ShowsTheSame(before, now)) return ReadingsChanged;
        return Identities(before).SequenceEqual(Identities(now), StringComparer.Ordinal) ? Same : FeaturesChanged;
    }

    // A guess or a repeat counts only where both sides recorded it, so an older parse never reads as a change.
    private static bool ShowsTheSame(WordReadings before, WordReadings now)
    {
        var left = now.Readings.ToList();
        bool Take(WordReading old, Func<WordReading, WordReading, bool> matches)
        {
            var at = left.FindIndex(next => Morphology(old, true) == Morphology(next, true) && matches(old, next));
            if (at >= 0) left.RemoveAt(at);
            return at >= 0;
        }
        var rest = before.Readings.Where(old => !Take(old, (a, b) => Guesses(a).SequenceEqual(Guesses(b)) && SameRepeats(a, b))).ToList();
        return rest.All(old => Take(old, (a, b) =>
            Guesses(a).Zip(Guesses(b)).All(pair => pair.First is null || pair.Second is null || pair.First == pair.Second) &&
            SameRepeats(a, b)));
    }

    private static IEnumerable<string?> Guesses(WordReading reading) => reading.Morphs.Select(morph => morph.GuessedString);

    private static bool SameRepeats(WordReading before, WordReading now) =>
        before.Occurrences is null || now.Occurrences is null ||
        Lists(before).SequenceEqual(Lists(now), StringComparer.Ordinal);

    private static IEnumerable<string> Lists(WordReading reading) => reading.Occurrences!
        .Select(list => string.Join("+", list.Select(morph => RepeatKey(reading, morph))))
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    // --signature morphs does not count the allomorph id, so a repeat is told apart only by what the shape counts.
    private static string RepeatKey(WordReading reading, ShownMorph shown)
    {
        if (reading.Shape is null) return shown.Allomorph + "/" + shown.Msa + "/" + shown.InflType;
        var held = reading.Morphs.FirstOrDefault(morph =>
            morph.Form == shown.Allomorph && morph.Msa == shown.Msa && morph.InflType == shown.InflType);
        return held?.ShapeKey() ?? shown.Msa + "/" + shown.InflType;
    }

    // Like the Trial's keepsAll: no old reading retired, by identity (morphology if none).
    private static bool KeepsAll(WordReadings before, WordReadings now)
    {
        var left = Keys(now).ToList();
        foreach (var kept in Keys(before))
            if (!left.Remove(kept)) return false;
        return true;
    }

    private static IEnumerable<string> Keys(WordReadings word) => word.Readings
        .Select(reading => reading.Identity is { Length: > 0 } identity ? "i:" + identity : "m:" + Morphology(reading, true));

    // Like the Trial's msa-retarget: each changed reading has a same-entry counterpart with another MSA.
    private static bool Retargets(WordReadings before, WordReadings now)
    {
        var gone = Unmatched(before, now);
        var added = Unmatched(now, before);
        return gone.Count > 0 && gone.All(old => added.Any(next => old.Morphs.Count == next.Morphs.Count &&
            old.Morphs.Zip(next.Morphs).All(SameEntry) &&
            old.Morphs.Zip(next.Morphs).Any(pair => pair.First.Msa != pair.Second.Msa)));
    }

    // The entry when both morphs name one; with no entry known, the same form stands in for it.
    private static bool SameEntry((ReadingMorph First, ReadingMorph Second) pair) =>
        pair.First.EntryId is { } left && pair.Second.EntryId is { } right ? left == right : pair.First.Form == pair.Second.Form;

    // The readings of one side with no copy on the other by morphology.
    private static List<WordReading> Unmatched(WordReadings side, WordReadings other)
    {
        var left = other.Readings.Select(reading => Morphology(reading, true)).ToList();
        var result = new List<WordReading>();
        foreach (var reading in side.Readings)
            if (!left.Remove(Morphology(reading, true))) result.Add(reading);
        return result;
    }

    // A reading's morphology is its morphs' forms, MSAs and inflection types, as SameMorphology compares them.
    private static string Morphology(WordReading reading, bool withMsa) => reading.Shape is not null ? reading.Shape : reading.Morphs.Count == 0
        ? reading.Signature ?? ""
        : string.Join("+", reading.Morphs.Select(morph => morph.Form + (withMsa ? "/" + morph.Msa : "") + "/" + morph.InflType));

    private static IEnumerable<string> Morphologies(WordReadings word) => word.Readings.Select(reading => Morphology(reading, true)).Order(StringComparer.Ordinal);

    // The identity is the Trial's reading signature digest; a reading without one has the empty identity.
    private static IEnumerable<string> Identities(WordReadings word) => word.Readings.Select(reading => reading.Identity ?? "").Order(StringComparer.Ordinal);

    // A reading shows its shape, then its identity digest start.
    private static IEnumerable<string> Signatures(WordReadings word) => word.Readings
        .Select(reading => (reading.Signature ?? reading.Shape ?? Shown(reading)) +
            (reading.Identity is { Length: > 0 } identity ? "#" + Short(identity) : ""))
        .Order(StringComparer.Ordinal);

    // Each list the reading is shown as, a guessed morph with its text.
    private static string Shown(WordReading reading) => string.Join(" & ", ShownMorphs.Of(
            [.. reading.Morphs.Select(morph => new ShownMorph(morph.Form, morph.Msa, morph.InflType, morph.GuessedString))],
            reading.Occurrences)
        .Select(list => string.Join("+", list.Select(morph =>
            morph.Allomorph + "/" + morph.Msa + (morph.Guessed is null ? "" : "=" + morph.Guessed)))));

    // The first 12 hex characters of an identity digest, without its sha256: prefix.
    private static string Short(string identity)
    {
        var hex = identity[(identity.IndexOf(':') + 1)..];
        return hex[..Math.Min(12, hex.Length)];
    }

    /// <summary>A word's reading signatures, sorted and joined by <c> | </c>; the value of the <c>signature</c> columns.</summary>
    public static string SignatureText(WordReadings word) => string.Join(" | ", Signatures(word));

    /// <summary>The value of a comparison column for a word's cell; a word with no cell has no value.</summary>
    public static IReadOnlyList<string> Value(BaselineCell? cell, string column) => cell is null ? [] : column switch
    {
        "vs.parse.state" => [cell.ParseState],
        "vs.signature" => cell.ParseState == ReadingStates.NotParsed ? [] : [cell.Signature],
        "vs.readings" => cell.ParseState == ReadingStates.NotParsed ? [] : [cell.Readings.ToString(CultureInfo.InvariantCulture)],
        _ => [cell.ChangeKind],
    };
}

/// <summary>The comparison of every corpus word, built once per query.</summary>
public sealed class BaselineCells
{
    private readonly Dictionary<string, BaselineCell> _cells = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _atForms = new(StringComparer.Ordinal);

    /// <summary>Compares each word of the corpus under the two parses.</summary>
    public static BaselineCells Bind(IEnumerable<string> words, IReadingSource baseline, IReadingSource target)
    {
        var cells = new BaselineCells();
        foreach (var word in words) cells._cells[word] = BaselineSet.Compare(baseline.Get(word), target.Get(word));
        return cells;
    }

    /// <summary>
    /// Compares each word under the two parses, both sources keyed by the corpus word; a word the pairing leaves unpaired gets the kind
    /// <see cref="BaselineSet.Unpaired"/>, and every cell records the word's spelling on each side.
    /// </summary>
    public static BaselineCells Bind(IEnumerable<string> words, IReadingSource baseline, IReadingSource target, Func<string, (bool Paired, string AtForm, string VsForm)> pairing)
    {
        var cells = new BaselineCells();
        foreach (var word in words)
        {
            var (paired, atForm, vsForm) = pairing(word);
            cells._cells[word] = BaselineSet.ComparePaired(baseline.Get(word), target.Get(word), vsForm, paired);
            cells._atForms[word] = atForm;
        }
        return cells;
    }

    /// <summary>The comparison of a word; null for a word the query did not compare.</summary>
    public BaselineCell? Cell(string word) => _cells.GetValueOrDefault(word);

    /// <summary>The word's spelling on the <c>--at</c> side when the sides are paired by wordform; null when paired by form.</summary>
    public string? AtForm(string word) => _atForms.GetValueOrDefault(word);

    /// <summary>The value of a comparison column for a word.</summary>
    public IReadOnlyList<string> Value(string word, string column) => BaselineSet.Value(Cell(word), column);
}
