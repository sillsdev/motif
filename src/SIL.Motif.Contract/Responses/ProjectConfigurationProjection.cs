using System.Collections.Generic;
using SIL.Motif.Contract.Assess;

namespace SIL.Motif.Contract.Responses;

/// <summary>The <c>config show</c> report: a project's fully-resolved Assessment configuration.</summary>
public sealed record ProjectConfigurationProjection(
    bool GateOnRegression,
    IReadOnlyList<AssessmentScopeProjection> Scopes)
{
    /// <summary>Required word sets for Autonomous Apply; null means no declared gate.</summary>
    public IReadOnlyList<string>? GateWordSets { get; init; }

    /// <summary>Registered <c>[[review-word-set]]</c> ids omitted from <c>[gate] word-sets</c>, sorted ordinally; omitted when empty.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnlistedWordSets { get; init; }

    /// <summary><c>SharedSettings/*.jsonl</c> files not registered in <c>.motif.toml</c>, sorted ordinally; omitted when empty.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnregisteredWordSets { get; init; }

    /// <summary>Registered or <c>SharedSettings</c> review word set files that could not be loaded, sorted ordinally; omitted when empty.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SIL.Motif.Contract.Review.UnreadableWordSet>? UnreadableWordSets { get; init; }

    /// <summary>Parsimony measure ids the project blocks on (<c>[parsimony] block-on</c>); empty means advisory.</summary>
    public IReadOnlyList<string> ParsimonyBlockOn { get; init; } = [];

    /// <summary>Orthographic fold rules for near-duplicate lexemes (<c>[parsimony] fold</c>), each <c>from&gt;to</c>.</summary>
    public IReadOnlyList<string> ParsimonyFold { get; init; } = [];

    /// <summary>The project-wide parser work limit (<c>[parser] work-limit</c>); null when the project declares none.</summary>
    public ParserWorkLimit? ParserWorkLimit { get; init; }

    /// <summary>The limit a Trial's second pass measures unfinished words under (<c>[parser] second-pass-work-limit</c>); null when none is declared.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ParserWorkLimit? SecondPassWorkLimit { get; init; }

    /// <summary>The whole time an Affected Set may take, in milliseconds (<c>[parser] affected-budget-ms</c>); null when none is declared (30 minutes).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? AffectedBudgetMs { get; init; }

    /// <summary>The maximum number of words a run parses by default (<c>[parser] max-words</c>); null when none is declared (1000).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MaxWordsLimit? MaxWords { get; init; }

    /// <summary>Whether the project's parses refuse a guess spelled like a listed stem (<c>[parser] refuse-listed-stem-guesses</c>); off by default.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RefuseListedStemGuesses { get; init; }

    /// <summary>Why the listed-stem setting changes nothing in this project; null when it is off or it applies.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RefuseListedStemGuessesNoEffect { get; init; }

    /// <summary>Whether an agent may remove unknown-author changes (<c>[agents] may-remove-unknown-author</c>); off by default.</summary>
    public bool MayRemoveUnknownAuthor { get; init; }
}

/// <summary>The <c>config add-word-set</c> result after writing, validating, registering, and optionally activating a review word set.</summary>
public sealed record AddReviewWordSetResponse(
    string Id,
    string Name,
    string Role,
    string ManifestPath,
    string FullManifestPath,
    string ConfigPath,
    string WritingSystemId,
    int WordCount,
    bool Activated,
    IReadOnlyList<string>? GateWordSets,
    string Reason,
    string ConfirmedBy);

/// <summary>One declared Assessment scope, as reported by <c>config show</c>.</summary>
public sealed record AssessmentScopeProjection(
    string Name,
    string Query,
    string Assessor,
    IReadOnlyList<string> Collect,
    long PerWordLimitMs,
    ParserWorkLimit PerWordParserWorkLimit);
