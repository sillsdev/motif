using SIL.Motif.Contract.Assess;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Requests;

/// <summary>How a saved Selection determines the parser's per-word time limit.</summary>
public enum SelectionTimeLimitMode
{
    Estimated,
    Explicit,
}

/// <summary>The complete saved per-word limit policy for a Selection.</summary>
public sealed record SelectionParsingLimits(
    ParserWorkLimit PerWordParserWorkLimit,
    SelectionTimeLimitMode TimeMode,
    int? ExplicitPerWordLimitMs,
    int? AssessBudgetSeconds = null)
{
    /// <summary>The Assessment time limit a Selection gets when none was saved.</summary>
    public const int DefaultAssessBudgetSeconds = 3600;

    /// <summary>Explains why this limit policy cannot be saved, or returns <see langword="null"/>.</summary>
    public string? ValidationError()
    {
        if (AssessBudgetSeconds is < 60 or > 4294967) return "The Assessment time limit must be between 60 and 4294967 seconds.";
        if (PerWordParserWorkLimit is null) return "A per-word parser work limit is required.";
        if (!Enum.IsDefined(TimeMode)) return "The Selection time-limit mode is unknown.";
        if (PerWordParserWorkLimit.IsUnbounded)
            return TimeMode == SelectionTimeLimitMode.Estimated && ExplicitPerWordLimitMs is null
                ? null
                : "An unbounded parser work limit has no per-word time limit or explicit override.";
        return TimeMode switch
        {
            SelectionTimeLimitMode.Estimated when ExplicitPerWordLimitMs is null => null,
            SelectionTimeLimitMode.Explicit when ExplicitPerWordLimitMs is > 0 => null,
            SelectionTimeLimitMode.Estimated => "Estimated time limits cannot include explicit milliseconds.",
            _ => "An explicit time limit must be a positive number of milliseconds.",
        };
    }
}

/// <summary>Saves new chosen inputs and limits as the project's Default Selection.</summary>
/// <param name="ProjectPath">The saved project path.</param>
/// <param name="Name">The name the Default Selection is saved under.</param>
/// <param name="TextIds">The texts chosen as inputs; empty with <see cref="ExcludedTextIds"/> set means every Text but those.</param>
/// <param name="AddedWords">Extra words added to the Selection.</param>
/// <param name="Limits">The parsing limits saved with the Selection.</param>
/// <param name="ExpectedRevision">The revision the caller last saw; the save is refused if the Selection has changed since.</param>
[method: JsonConstructor]
public sealed record SetDefaultSelectionRequest(
    string ProjectPath,
    string Name,
    IReadOnlyList<Guid> TextIds,
    IReadOnlyList<string> AddedWords,
    SelectionParsingLimits Limits,
    string? ExpectedRevision = null)
{
    /// <summary>The word-list file the added words were read from, with the counts it gave; null for typed words.</summary>
    public SelectionWordList? WordList { get; init; }

    /// <summary>Texts kept out of the Selection for good, so a Text added later is still measured; empty for none. Exclusion wins over <see cref="TextIds"/>.</summary>
    public IReadOnlyList<Guid> ExcludedTextIds { get; init; } = [];

    [JsonIgnore]
    public int? PerWordLimitMs
    {
        get => Limits.TimeMode == SelectionTimeLimitMode.Explicit ? Limits.ExplicitPerWordLimitMs : null;
        init => Limits = new SelectionParsingLimits(Limits.PerWordParserWorkLimit,
            value is null ? SelectionTimeLimitMode.Estimated : SelectionTimeLimitMode.Explicit, value, Limits.AssessBudgetSeconds);
    }

    [JsonIgnore]
    public ParserWorkLimit PerWordParserWorkLimit
    {
        get => Limits.PerWordParserWorkLimit;
        init => Limits = new SelectionParsingLimits(value, Limits.TimeMode, Limits.ExplicitPerWordLimitMs, Limits.AssessBudgetSeconds);
    }

    /// <summary>Creates a Selection request for callers that supply the former explicit-millisecond shape.</summary>
    public SetDefaultSelectionRequest(
        string projectPath,
        string name,
        IReadOnlyList<Guid> textIds,
        IReadOnlyList<string> addedWords,
        int? perWordLimitMs = 1000,
        ParserWorkLimit? perWordParserWorkLimit = null)
        : this(projectPath, name, textIds, addedWords,
            new SelectionParsingLimits(perWordParserWorkLimit ?? ParserWorkLimit.Default,
                perWordLimitMs is null ? SelectionTimeLimitMode.Estimated : SelectionTimeLimitMode.Explicit,
                perWordLimitMs), null)
    {
    }
}

/// <summary>Changes only the saved parsing limits on the current Default Selection.</summary>
/// <param name="ProjectPath">The saved project path.</param>
/// <param name="SelectionName">The Selection whose limits change.</param>
/// <param name="ExpectedRevision">The revision the caller last saw; the change is refused if the Selection has changed since.</param>
/// <param name="Limits">The new parsing limits.</param>
public sealed record SetSelectionLimitsRequest(
    string ProjectPath,
    string SelectionName,
    string ExpectedRevision,
    SelectionParsingLimits Limits);
