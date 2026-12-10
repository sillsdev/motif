using System.Collections.Generic;
using SIL.Motif.Contract.Assess;

namespace SIL.Motif.Contract.Responses;

/// <summary>The <c>config show</c> report: a project's fully-resolved Assessment configuration.</summary>
public sealed record ProjectConfigurationProjection(
    bool GateOnRegression,
    bool PurgeOnApply,
    IReadOnlyList<AssessmentScopeProjection> Scopes)
{
    /// <summary>Required word sets for Autonomous Apply; null means no declared gate.</summary>
    public IReadOnlyList<string>? GateWordSets { get; init; }

    /// <summary>Recent standalone Assessments kept per kind alongside cited evidence.</summary>
    public int StandaloneAssessmentCount { get; init; } = 20;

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

    /// <summary>Whether an agent may remove unknown-author changes (<c>[agents] may-remove-unknown-author</c>); off by default.</summary>
    public bool MayRemoveUnknownAuthor { get; init; }
}

/// <summary>One declared Assessment scope, as reported by <c>config show</c>.</summary>
public sealed record AssessmentScopeProjection(
    string Name,
    string Query,
    string Assessor,
    IReadOnlyList<string> Collect,
    long PerWordLimitMs,
    ParserWorkLimit PerWordParserWorkLimit)
{
    /// <summary>Maximum slowest words retaining per-object timing detail in an ordinary Assessment.</summary>
    public int TimingDetailWords { get; init; } = 2000;
}
