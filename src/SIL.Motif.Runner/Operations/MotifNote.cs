using System.Globalization;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Runner.Operations;

/// <summary>The fields formatted into one decision Note.</summary>
/// <param name="Word">The decided word.</param>
/// <param name="Decision">The decision tag written for the word.</param>
/// <param name="ByAgent">Whether an agent decided rather than a person.</param>
/// <param name="When">When the decision was made.</param>
/// <param name="Reading">The reading that is right, wrong, or withdrawn.</param>
/// <param name="IntendedForm">The intended spelling of a misspelling.</param>
/// <param name="Reason">Why the decision was made.</param>
/// <param name="Place">Where in the Source the word occurred.</param>
/// <param name="HasSentence">Whether a sentence was written beside the decision.</param>
/// <param name="SentencePicked">Whether Motif picked the sentence rather than the decider reading it.</param>
public readonly record struct MotifNoteEntry(
    string Word,
    MotifTagKind Decision,
    bool ByAgent,
    DateTimeOffset When,
    ParseAnalysis? Reading = null,
    string? IntendedForm = null,
    string? Reason = null,
    string? Place = null,
    bool HasSentence = false,
    bool SentencePicked = false);

/// <summary>The normalized fields that determine which decision owns a paragraph id.</summary>
public readonly record struct MotifNoteOwner(
    string? Word,
    string? Decision,
    string? DecidedBy,
    string? Reading,
    string? IntendedForm);

/// <summary>A parsed decision Note, keeping each field's raw text and exposing normalized comparisons.</summary>
public sealed record ParsedMotifNote(
    string? Word,
    string? DecisionName,
    MotifTagKind? Decision,
    string? DecidedBy,
    string? WhenText,
    DateTimeOffset? When,
    string? Reading,
    string? TakesBack,
    string? IntendedForm,
    string? Reason,
    string? Place,
    string? Sentence)
{
    /// <summary>Whether the Note names an agent as the decider.</summary>
    public bool ByAgent => DecidedBy == MotifNote.AgentDecider;

    /// <summary>The normalized identity key across word, decision, decider, time, reading, and intended form.</summary>
    public string IdentityKey() => string.Join('\n',
        CleanOrEmpty(Word),
        CleanOrEmpty(DecisionName),
        CleanOrEmpty(DecidedBy),
        CleanOrEmpty(WhenText),
        CleanOrEmpty(Reading),
        CleanOrEmpty(IntendedForm));

    /// <summary>The normalized ownership fields; time, reason, place, and sentence may be added later.</summary>
    public MotifNoteOwner Owner() => new(
        CleanOrNull(Word),
        CleanOrNull(DecisionName),
        CleanOrNull(DecidedBy),
        CleanOrNull(Reading),
        CleanOrNull(IntendedForm));

    /// <summary>Whether <paramref name="other"/> names the same word, decision, decider, reading, and intended form.</summary>
    public bool HasSameOwner(ParsedMotifNote other) => Owner() == other.Owner();

    private static string CleanOrEmpty(string? value) => value is null ? "" : MotifNote.Clean(value);

    private static string? CleanOrNull(string? value) => value is null ? null : MotifNote.Clean(value);
}

/// <summary>A numbered Decisions Text found for a Source.</summary>
public readonly record struct DecisionsTextSlot(int Number, CanonicalId Id);

/// <summary>
/// The Note Motif writes beside a decision, plus Decisions Text lookup: formatting, typed parsing,
/// identity and ownership comparisons, reading signatures, and gap-safe numbered Text discovery.
/// </summary>
public static class MotifNote
{
    /// <summary>The line that says Motif wrote the Note.</summary>
    public const string FirstLine = "Motif decision";

    /// <summary>How <c>When</c> is written.</summary>
    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>The <c>Decided by</c> text for an agent.</summary>
    public const string AgentDecider = "an agent";

    /// <summary>The <c>Decided by</c> text for a person.</summary>
    public const string PersonDecider = "a person";

    private const string WordField = "Word: ";
    private const string DecisionField = "Decision: ";
    private const string DecidedByField = "Decided by: ";
    private const string WhenField = "When: ";
    private const string ReadingField = "Reading: ";
    private const string TakesBackField = "Takes back: ";
    private const string IntendedFormField = "Intended form: ";
    private const string ReasonField = "Reason: ";
    private const string PlaceField = "Place: ";
    private const string SentenceField = "Sentence: ";
    private const int GapScanPadding = 1000;

    /// <summary>Formats a decision Note in the persisted wire layout.</summary>
    public static string Format(MotifNoteEntry entry)
    {
        var lines = new List<string>
        {
            FirstLine,
            WordField + SanitizeLine(entry.Word),
            DecisionField + MotifTags.NameOf(entry.Decision),
            DecidedByField + (entry.ByAgent ? AgentDecider : PersonDecider),
            WhenField + FormatTime(entry.When),
        };
        if (entry.Reading is { } reading)
            lines.Add(ReadingField + SanitizeLine(FormatReading(reading)));
        if (entry is { Decision: MotifTagKind.Withdrawn, Reading: not null })
            lines.Add(TakesBackField + "Motif's evaluation of this reading, if it still stands");
        if (entry.IntendedForm is { } form) lines.Add(IntendedFormField + SanitizeLine(form));
        if (entry.Reason is { } reason) lines.Add(ReasonField + SanitizeLine(reason));
        if (entry.Place is { } place) lines.Add(PlaceField + SanitizeLine(place));
        if (entry.HasSentence)
            lines.Add(SentenceField + (entry.SentencePicked ? "picked by Motif" : "read by the decider"));
        return string.Join('\n', lines);
    }

    /// <summary>Parses a Note written by Motif, or null when the first line does not match.</summary>
    public static ParsedMotifNote? Parse(string? note)
    {
        var lines = note?.Split('\n', '\u2028');
        if (lines is null || lines[0] != FirstLine) return null;

        string? word = null, decisionName = null, decidedBy = null, whenText = null, reading = null;
        string? takesBack = null, intendedForm = null, reason = null, place = null, sentence = null;
        for (var index = 1; index < lines.Length; index++)
        {
            var line = lines[index];
            if (word is null && line.StartsWith(WordField, StringComparison.Ordinal))
                word = line[WordField.Length..];
            else if (decisionName is null && line.StartsWith(DecisionField, StringComparison.Ordinal))
                decisionName = line[DecisionField.Length..];
            else if (decidedBy is null && line.StartsWith(DecidedByField, StringComparison.Ordinal))
                decidedBy = line[DecidedByField.Length..];
            else if (whenText is null && line.StartsWith(WhenField, StringComparison.Ordinal))
                whenText = line[WhenField.Length..];
            else if (reading is null && line.StartsWith(ReadingField, StringComparison.Ordinal))
                reading = line[ReadingField.Length..];
            else if (takesBack is null && line.StartsWith(TakesBackField, StringComparison.Ordinal))
                takesBack = line[TakesBackField.Length..];
            else if (intendedForm is null && line.StartsWith(IntendedFormField, StringComparison.Ordinal))
                intendedForm = line[IntendedFormField.Length..];
            else if (reason is null && line.StartsWith(ReasonField, StringComparison.Ordinal))
                reason = line[ReasonField.Length..];
            else if (place is null && line.StartsWith(PlaceField, StringComparison.Ordinal))
                place = line[PlaceField.Length..];
            else if (sentence is null && line.StartsWith(SentenceField, StringComparison.Ordinal))
                sentence = line[SentenceField.Length..];
        }

        return new ParsedMotifNote(
            word,
            decisionName,
            MotifTags.OfName(decisionName),
            decidedBy,
            whenText,
            Time(whenText),
            reading,
            takesBack,
            intendedForm,
            reason,
            place,
            sentence);
    }

    /// <summary>The normalized identity key of a Note Motif wrote, or null otherwise.</summary>
    public static string? Identity(string? note) => Parse(note)?.IdentityKey();

    /// <summary>The evaluation time formatted as a Note writes it.</summary>
    public static string FormatTime(DateTimeOffset when) =>
        when.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    /// <summary>A written time, or null when it is not one.</summary>
    public static DateTimeOffset? Time(string? text) => DateTimeOffset.TryParseExact(text, TimeFormat,
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    /// <summary>Free text flattened to one line so it cannot introduce a Note field line.</summary>
    public static string SanitizeLine(string text) => string.Create(text.Length, text, static (span, source) =>
    {
        for (var index = 0; index < span.Length; index++)
            span[index] = char.IsControl(source[index]) || source[index] is '\u2028' or '\u2029' ? ' ' : source[index];
    });

    /// <summary>Trims and decomposes text for internal Note and word comparisons.</summary>
    public static string Clean(string text) => text.Trim().Normalize(NormalizationForm.FormD);

    /// <summary>Formats a reading's morphs as stored in a Note's <c>Reading</c> line.</summary>
    public static string FormatReading(ParseAnalysis reading) => string.Join("; ", reading.Morphs.Select(morph =>
    {
        static string Id(string name, string? id) =>
            id is null ? "" : $"{name}={CanonicalId.FromGuid(Guid.Parse(id)).Value} ";
        return (Id("allomorph", morph.Form) + Id("msa", morph.Msa) + Id("inflType", morph.InflType) +
            (morph.GuessedString is { } guessed ? "guessed=" + guessed : "")).TrimEnd();
    }));

    /// <summary>The normalized single-line signature used to match readings across Notes and decisions.</summary>
    public static string ReadingSignature(ParseAnalysis reading) => Clean(SanitizeLine(FormatReading(reading)));

    /// <summary>Every Note of every Motif Text, of every Source, in the Genre or not, in the order of its paragraphs.</summary>
    public static IEnumerable<string> All(LcmCache cache) =>
        from text in cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances()
        where MotifGenre.Holds(text) || MotifGenre.Lost(text)
        from paragraph in text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>() ?? []
        from segment in paragraph.SegmentsOS
        from note in segment.NotesOS
        from ws in note.Content.AvailableWritingSystemIds
        select note.Content.get_String(ws).Text;

    /// <summary>Every parsed Motif Note across all Motif Texts, in paragraph order.</summary>
    public static IEnumerable<ParsedMotifNote> AllParsed(LcmCache cache) =>
        All(cache).Select(Parse).OfType<ParsedMotifNote>();

    /// <summary>Finds all numbered Decisions Text ids for <paramref name="source"/> within <paramref name="knownTexts"/>.</summary>
    public static DecisionsTextSlot[] FindDecisionsTexts(string source, IReadOnlySet<CanonicalId> knownTexts)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(knownTexts);
        return FindDecisionsTexts(source, knownTexts.Count, knownTexts.Contains);
    }

    /// <summary>Finds all numbered Decisions Text ids for <paramref name="source"/> in the project or <paramref name="writtenTexts"/>.</summary>
    public static DecisionsTextSlot[] FindDecisionsTexts(
        string source, LcmCache cache, IReadOnlySet<CanonicalId>? writtenTexts = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(cache);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var total = cache.ServiceLocator.GetInstance<ITextRepository>().Count + (writtenTexts?.Count ?? 0);
        return FindDecisionsTexts(source, total, id =>
            repository.IsValidObjectId(id.ToGuid()) || writtenTexts?.Contains(id) == true);
    }

    /// <summary>Finds all numbered Decisions Text ids for <paramref name="source"/>, scanning past gaps up to the padding limit.</summary>
    public static DecisionsTextSlot[] FindDecisionsTexts(
        string source, int knownTextCount, Func<CanonicalId, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(exists);
        var limit = Math.Max(0, knownTextCount) + GapScanPadding;
        var slots = new List<DecisionsTextSlot>();
        for (var number = 1; number <= limit; number++)
        {
            var id = MotifTextComposer.TextIdentity(source, number);
            if (exists(id)) slots.Add(new DecisionsTextSlot(number, id));
        }
        return [.. slots];
    }
}
