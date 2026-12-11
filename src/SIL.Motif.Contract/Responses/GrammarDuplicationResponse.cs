using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>The identity of the duplication report's shape.</summary>
public static class GrammarDuplicationSchema
{
    /// <summary>The schema id every <see cref="GrammarDuplicationResponse"/> carries.</summary>
    public const string Id = "motif.grammar-duplication.v1";
}

/// <summary>The doubled-word counts of the overall statistics (#1462).</summary>
/// <param name="Total">Parsed word types with two or more readings.</param>
/// <param name="AccountedFor">Doubled words whose readings are all approved, or that an applied pattern covers and no person has disapproved a reading of.</param>
/// <param name="Unaccounted">The doubled words that are not accounted for.</param>
/// <param name="PatternOnly">Words that parse one way but have one of an applied pattern's forms; information, never a warning.</param>
/// <param name="Patterns">How many applied patterns were read.</param>
/// <param name="Note">Why patterns could not excuse or match any word; null when they could.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DoubledWordCounts(int Total, int AccountedFor, int Unaccounted, int PatternOnly, int Patterns, string? Note);

/// <summary>One applied pattern's duplication statistics (#1462).</summary>
/// <param name="Id">The pattern item's canonical id.</param>
/// <param name="Name">The pattern's name.</param>
/// <param name="Class">Who staged it, <c>person</c> or <c>agent</c>.</param>
/// <param name="Section">The Guide section that owns it.</param>
/// <param name="Covers">Doubled words whose readings reduce to exactly this pattern's forms.</param>
/// <param name="Excuses">Covered words this pattern accounts for: not already all approved, and no reading a person disapproved.</param>
/// <param name="PatternOnly">Words that parse one way and have one of its forms.</param>
/// <param name="OneSided">Words that have one of its forms but are not covered by it.</param>
/// <param name="OneSidedShare">One-sided words over covered plus one-sided words; null when there are none of either.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DuplicationPattern(string Id, string Name, string Class, string Section, int Covers, int Excuses, int PatternOnly, int OneSided,
    double? OneSidedShare);

/// <summary>The duplication report of one project: the doubled-word counts and one row per applied ambiguity pattern, most-covering first.</summary>
/// <param name="Schema"><see cref="GrammarDuplicationSchema.Id"/>.</param>
/// <param name="Project">The project's name.</param>
/// <param name="Words">The doubled-word counts, the same as measure 9 of <c>grammar progress</c> when the project declares no corpus Source; see <see cref="Parse"/>.</param>
/// <param name="Patterns">One page of rows.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GrammarDuplicationResponse(
    [property: JsonRequired] string Schema,
    [property: JsonRequired] string Project,
    [property: JsonRequired] DoubledWordCounts Words,
    [property: JsonRequired] IReadOnlyList<DuplicationPattern> Patterns)
{
    /// <summary>Which stored parse the counts read: always the stored parse of the default Selection, whatever corpus Sources the project declares.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Parse { get; init; }

    /// <summary>How many patterns the report holds when <see cref="Patterns"/> is one page of them; null when it is all of them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PatternsTotal { get; init; }

    /// <summary>The cursor that starts the next page; null at the end.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The command that reads the next page with the caller's own flags; null at the end.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>This page with the command for the next one, built from its cursor; unchanged at the end.</summary>
    public GrammarDuplicationResponse WithNextStep(Func<string, string> step) =>
        NextCursor is { } next ? this with { NextStep = step(next) } : this;

    /// <summary>One page of the rows; the total still says how many the report holds.</summary>
    public GrammarDuplicationResponse Window(int offset, int limit)
    {
        var page = ResultPaging.Window(Patterns, offset, limit);
        return this with { Patterns = page, PatternsTotal = Patterns.Count, NextCursor = ResultPaging.NextCursor(offset, page.Count, Patterns.Count) };
    }
}
