namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Reads the duplication report of a project's doubled words: per applied ambiguity pattern, the words it covers, the words it excuses, its
/// pattern-only words and the share of words that have one of its forms but not the other. It reads the stored parse and the current Baseline's Guide;
/// it writes nothing and runs no parser.
/// </summary>
/// <param name="ProjectPath">The known project whose stored parse and Guide are read.</param>
/// <param name="Limit">The most patterns one page holds, 1 to 200; with none, as many as fit the read budget.</param>
/// <param name="Cursor">The nextCursor of the page before.</param>
/// <param name="NextStep">Builds the command that reads the page after this one from its cursor.</param>
public sealed record GrammarDuplicationRequest(string ProjectPath, int? Limit = null, string? Cursor = null,
    [property: System.Text.Json.Serialization.JsonIgnore] Func<string, string>? NextStep = null);
