namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Reads where the grammar of a project stands: one row per progress measure, each with its definition, its source and the
/// grammar and age of the data it reads. It reads the project's Motif store and, for structure debt, a saved copy of the
/// project; it writes neither and runs no parser.
/// </summary>
/// <param name="ProjectPath">The known project whose stored corpus parse, gate sets, Trials and lexicon are read.</param>
/// <param name="Limit">The most measures one page holds, 1 to 200; with none, as many as fit the read budget.</param>
/// <param name="Cursor">The nextCursor of the page before.</param>
/// <param name="Out">A file to write every measure to; the page carries its receipt.</param>
/// <param name="Force">Whether out may replace an existing file.</param>
/// <param name="NextStep">Builds the command that reads the page after this one from its cursor; the page is cut to fit the budget with that command in it.</param>
/// <param name="Since">A date, a UTC time or a Proposal id: list the recorded Proposal events from there instead of the measures.</param>
/// <param name="Delta">With since, answer how each recorded number moved instead of listing the events.</param>
public sealed record GrammarProgressRequest(string ProjectPath, int? Limit = null, string? Cursor = null, string? Out = null,
    bool Force = false, [property: System.Text.Json.Serialization.JsonIgnore] Func<string, string>? NextStep = null, string? Since = null,
    bool Delta = false);
