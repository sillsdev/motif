using SIL.Motif.Contract.Assess;

namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Which project to measure, and which Selection to measure it over (design decision 4). A per-word time limit,
/// in milliseconds, overrides the project's configured one for this run only; <see langword="null"/> keeps it.
/// <c>ReplaceAssessmentId</c> names the complete run whose main answers an explicit reparse replaces;
/// absent for exploration and ordinary new runs.
/// </summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Selection">The words or Texts to measure; null uses the saved Default Selection.</param>
/// <param name="PerWordLimitMs">The per-word duration limit in milliseconds; null keeps the configured limit.</param>
/// <param name="PerWordParserWorkLimit">The per-word parser work limit; null keeps the configured cap.</param>
/// <param name="ReplaceAssessmentId">The prior complete Assessment to replace for an explicit reparse.</param>
/// <param name="BudgetSeconds">Whole-run time limit in seconds; null uses the saved Parsing setting.</param>
/// <param name="Collect">The collector names (Coverage, Correctness) as the scope's <c>collect</c> in
/// <c>.motif.toml</c> takes them. The request's list wins over the toml scope, which wins over the built-in default; null
/// leaves the choice to the toml or the default. A non-null list is an explicit collect: an unknown name is refused with
/// <c>assess.unsupported-kind</c>, and an empty list is refused with <c>assess.collect-empty</c>.</param>
/// <param name="NoBackground">True runs any Baseline recapture this needs in the foreground only: no Source index or Parsimony job is queued and no runner is woken, so nothing commits after the command returns.</param>
/// <param name="MaxWords">Maximum number of words to parse (positive whole number or <c>all</c>); overrides <c>[parser] max-words</c>, defaulting to 1000.</param>
/// <param name="Seed">Optional seed for the deterministic random half of a limited run's sample.</param>
/// <param name="NoStore">True measures the saved project directly without opening or writing its Motif store, taking no store write lock, and writing no Baseline bundle or run files under MOTIF_WORKER_ROOT. Requires an explicit Selection and reports the project revision it read.</param>
public sealed record AssessRequest(
    string ProjectPath,
    SelectionRequest? Selection = null,
    int? PerWordLimitMs = null,
    ParserWorkLimit? PerWordParserWorkLimit = null,
    string? ReplaceAssessmentId = null,
    int? BudgetSeconds = null,
    IReadOnlyList<string>? Collect = null,
    bool NoBackground = false,
    string? MaxWords = null,
    long? Seed = null,
    bool NoStore = false);
