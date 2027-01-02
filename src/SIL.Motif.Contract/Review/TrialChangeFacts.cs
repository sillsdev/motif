using System.Text.Json.Serialization;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Review;

/// <summary>
/// What happened to one word's readings, as the Trial page counts it. A word has at most one; where two fit, the earlier
/// one here, which is the more serious.
/// </summary>
[JsonConverter(typeof(StrictStringEnumConverter<TrialChangeKind>))]
public enum TrialChangeKind
{
    [JsonStringEnumMemberName("cannot-be-read")] CannotBeRead,
    [JsonStringEnumMemberName("cannot-be-segmented")] CannotBeSegmented,
    [JsonStringEnumMemberName("reading-gone")] ReadingGone,
    [JsonStringEnumMemberName("other-grammar")] OtherGrammar,
    [JsonStringEnumMemberName("another-meaning")] AnotherMeaning,
    [JsonStringEnumMemberName("not-compared")] NotCompared,
    [JsonStringEnumMemberName("second-reading-added")] SecondReadingAdded,
    [JsonStringEnumMemberName("second-reading-splits-listed-word")] SecondReadingSplitsListedWord,
    [JsonStringEnumMemberName("duplicate-gone")] DuplicateGone,
    [JsonStringEnumMemberName("now-read")] NowRead,
}

/// <summary>The ids a reading's meaning is named from.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialMorphemeIds(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntryId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SenseId);

/// <summary>One word the page names, with its readings before and after.</summary>
/// <param name="Word">The word.</param>
/// <param name="Uses">Its running words in the project's Texts, or null when Motif does not know them.</param>
/// <param name="Before">Up to <see cref="TrialChangeFacts.ReadingsKept"/> readings before the change.</param>
/// <param name="After">Up to <see cref="TrialChangeFacts.ReadingsKept"/> readings after it.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialChangeWord(
    [property: JsonRequired] string Word,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Uses,
    [property: JsonRequired] IReadOnlyList<IReadOnlyList<TrialMorphemeIds>> Before,
    [property: JsonRequired] IReadOnlyList<IReadOnlyList<TrialMorphemeIds>> After);

/// <summary>The words of one kind of change, or of one question, with the most used of them.</summary>
/// <param name="Words">How many words.</param>
/// <param name="Uses">Their running words in the project's Texts, or null when Motif does not know them.</param>
/// <param name="Top">The most used of the words, then ordinal order.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialWordGroup(
    [property: JsonRequired] long Words,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Uses,
    [property: JsonRequired] IReadOnlyList<TrialChangeWord> Top);

/// <summary>One kind of change and its words.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Group">The words it happened to.</param>
/// <param name="Expected">
/// How many of them a declaration names; only <see cref="TrialChangeKind.CannotBeRead"/> and
/// <see cref="TrialChangeKind.CannotBeSegmented"/> count it.
/// </param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialKindCount(
    [property: JsonRequired] TrialChangeKind Kind,
    [property: JsonRequired] TrialWordGroup Group,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Expected);

/// <summary>The words one of the gate's holds asks about.</summary>
/// <param name="Hold">The hold.</param>
/// <param name="Group">The words the question covers.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialQuestionWords(
    [property: JsonRequired] TrialHoldKind Hold,
    [property: JsonRequired] TrialWordGroup Group);

/// <summary>What a Trial changed, counted once when its report was published.</summary>
/// <param name="Kinds">The words per kind of change; a kind with no words has no entry.</param>
/// <param name="Questions">The words behind the gate's holds.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialChangeFacts(
    [property: JsonRequired] IReadOnlyList<TrialKindCount> Kinds,
    [property: JsonRequired] IReadOnlyList<TrialQuestionWords> Questions)
{
    /// <summary>The most words a group names.</summary>
    public const int WordsKept = 5;

    /// <summary>The most readings kept for each side of a named word.</summary>
    public const int ReadingsKept = 3;

    /// <summary>Whether some words could not be compared, so the kinds that compare readings may be short.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Incomplete { get; init; }

    /// <summary>Informational surface-echo gloss summary, including newly read echoing words when measured.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Diagnostics.SurfaceEchoSummary? SurfaceEchoes { get; init; }

    /// <summary>Informational summary of added or edited allomorphs never selected on any parsed word.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NeverFiredAllomorphsSummary? NeverFiredAllomorphs { get; init; }
}
