using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>The identity of the response shape, so a reader can refuse a version it does not know.</summary>
public static class GrammarProgressSchema
{
    /// <summary>The schema id every <see cref="GrammarProgressResponse"/> carries.</summary>
    public const string Id = "motif.grammar-progress.v1";
}

/// <summary>How far a measure can be trusted today.</summary>
public static class GrammarProgressStatus
{
    /// <summary>The value describes the project as it stands now.</summary>
    public const string Current = "current";

    /// <summary>
    /// The value was measured when the grammar was different: the project has been saved since the Baseline the stored parse
    /// read. It is a true statement about that older grammar, and its age says how old.
    /// </summary>
    public const string Stale = "stale";

    /// <summary>The source is missing or cannot be read, so there is no value, only a reason.</summary>
    public const string Unavailable = "unavailable";
}

/// <summary>The grammar and age of the data one measure reads.</summary>
/// <param name="Subject">What was read: the stored parse and its Assessment, the saved project, or the Trial and Apply records.</param>
/// <param name="Grammar">The grammar identity the parse ran under (the parser's hash of the grammar source), or null when the measure reads no parse.</param>
/// <param name="Baseline">The Baseline the data was measured against: its bundle digest, or null when none applies.</param>
/// <param name="ParseInputDigest">The Baseline's semantic snapshot digest, which since #788 covers every parser input (exemplar characters and writing-system order included), or null when none applies.</param>
/// <param name="MeasuredUtc">When the data was recorded, or null when it has none.</param>
/// <param name="AgeSeconds">How old the data is at the time of the read, or null when it has no recorded time.</param>
public sealed record GrammarProgressAsOf(
    [property: JsonRequired] string Subject,
    string? Grammar,
    string? Baseline,
    string? ParseInputDigest,
    DateTimeOffset? MeasuredUtc,
    long? AgeSeconds);

/// <summary>One progress measure.</summary>
/// <param name="Id">The measure's number in the progress report, such as <c>1</c> or <c>7a</c>.</param>
/// <param name="Name">The measure's name.</param>
/// <param name="Status">One of <see cref="GrammarProgressStatus"/>.</param>
/// <param name="Value">The measure's structured value; null exactly when <paramref name="Status"/> is <c>unavailable</c>.</param>
/// <param name="Definition">One line saying what the value counts and over what.</param>
/// <param name="Source">The store or query the value is read from.</param>
/// <param name="AsOf">The grammar and age of the data read.</param>
/// <param name="Reason">Why the measure is unavailable or stale; null for a current one.</param>
public sealed record GrammarProgressMeasure(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Name,
    [property: JsonRequired] string Status,
    JsonElement? Value,
    [property: JsonRequired] string Definition,
    [property: JsonRequired] string Source,
    [property: JsonRequired] GrammarProgressAsOf AsOf,
    string? Reason);

/// <summary>
/// The progress report of one project: its measures in report order. A later measure, such as a may-parse screen over
/// the whole corpus, is one more row of <paramref name="Measures"/>; the shape does not change.
/// </summary>
/// <param name="Schema"><see cref="GrammarProgressSchema.Id"/>.</param>
/// <param name="Project">The project's name.</param>
/// <param name="Measures">One row per measure.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GrammarProgressResponse(
    [property: JsonRequired] string Schema,
    [property: JsonRequired] string Project,
    [property: JsonRequired] IReadOnlyList<GrammarProgressMeasure> Measures)
{
    /// <summary>How many measures the report holds when <see cref="Measures"/> is one page of them; null when it is all of them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MeasuresTotal { get; init; }

    /// <summary>The recorded Proposal events, oldest first; present only for a read since a point.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ProgressEvent>? Events { get; init; }

    /// <summary>How many events the read found, across every page.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EventsTotal { get; init; }

    /// <summary>How the recorded numbers moved since a point; present only when asked for, and never paged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GrammarProgressDelta? Delta { get; init; }

    /// <summary>The cursor that starts the next page of measures; null at the end or when this is not a page.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The command that reads the next page with the caller's own flags; null at the end or when not set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>The file holding every measure, when <c>out</c> asked for one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }

    /// <summary>This page with the command for the next one, built from its cursor; unchanged at the end.</summary>
    public GrammarProgressResponse WithNextStep(Func<string, string> step) =>
        NextCursor is { } next ? this with { NextStep = step(next) } : this;

    /// <summary>One page of the measures; the total still says how many the report holds.</summary>
    public GrammarProgressResponse Window(int offset, int limit)
    {
        if (Delta is not null) return this;
        if (Events is { } events)
        {
            var rows = ResultPaging.Window(events, offset, limit);
            return this with
            {
                Events = rows, EventsTotal = events.Count,
                NextCursor = ResultPaging.NextCursor(offset, rows.Count, events.Count),
            };
        }
        var page = ResultPaging.Window(Measures, offset, limit);
        return this with
        {
            Measures = page, MeasuresTotal = Measures.Count, NextCursor = ResultPaging.NextCursor(offset, page.Count, Measures.Count),
        };
    }
}
