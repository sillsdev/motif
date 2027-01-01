using System.Text.Json.Serialization;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Review;

/// <summary>What kind of Proposal change removed or shortened a sense's gloss.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<MeaningLossKind>))]
public enum MeaningLossKind
{
    [JsonStringEnumMemberName("removed-entry")] RemovedEntry,
    [JsonStringEnumMemberName("removed-sense")] RemovedSense,
    [JsonStringEnumMemberName("gloss-edited")] GlossEdited,
}

/// <summary>One gloss part dropped in a writing system.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MeaningLossGlossPart(
    [property: JsonRequired] string Ws,
    [property: JsonRequired] string Text);

/// <summary>One Text (or dictionary examples) where an affected word occurs.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MeaningLossText(
    [property: JsonRequired] string Title,
    [property: JsonRequired] long Uses);

/// <summary>One word whose reading relied on a removed or gloss-shortened sense or entry.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MeaningLossWord(
    [property: JsonRequired] string Word,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Uses,
    [property: JsonRequired] bool NowhereElse,
    [property: JsonRequired] bool AfterMeasured,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AfterReadingCount,
    [property: JsonRequired] IReadOnlyList<MeaningLossText> Texts,
    [property: JsonRequired] int TextsTotal,
    [property: JsonRequired] IReadOnlyList<MeaningLossGlossPart> Dropped);

/// <summary>One removed entry, removed sense, or gloss-shortened sense and the project words reading through it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MeaningLossChange(
    [property: JsonRequired] MeaningLossKind Kind,
    [property: JsonRequired] string TargetId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntryId,
    [property: JsonRequired] string Headword,
    [property: JsonRequired] IReadOnlyList<MeaningLossGlossPart> Dropped,
    [property: JsonRequired] int TotalWords,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? TotalUses,
    [property: JsonRequired] int NowhereElseWords,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NowhereElseUses,
    [property: JsonRequired] IReadOnlyList<MeaningLossWord> Words);

/// <summary>
/// Informational summary of words reading through senses or entries removed or gloss-shortened by a Proposal.
/// Never gates check, Trial, or Apply.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MeaningLossSummary(
    [property: JsonRequired] IReadOnlyList<MeaningLossChange> Changes,
    [property: JsonRequired] int TotalChanges,
    [property: JsonRequired] int OmittedChanges,
    [property: JsonRequired] int TotalWords,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? TotalUses,
    [property: JsonRequired] int NowhereElseWords,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NowhereElseUses,
    [property: JsonRequired] bool ReadingsAvailable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceNote = null)
{
    /// <summary>The most meaning changes kept in a stored Trial report.</summary>
    public const int TrialChangesKept = 25;

    /// <summary>The most words kept per meaning change in a stored Trial report.</summary>
    public const int TrialWordsKept = 10;

    /// <summary>The most Texts named per word.</summary>
    public const int TextsPerWordKept = 3;

    /// <summary>The most meaning changes kept in a check response.</summary>
    public const int CheckChangesKept = 25;

    /// <summary>The most words kept per meaning change in a check response.</summary>
    public const int CheckWordsKept = CheckResponse.RowsShown;

    /// <summary>The provenance label for occurrences found in <c>LexSense.ExamplesOS</c>.</summary>
    public const string DictionaryExamplesLabel = "dictionary examples";
}
