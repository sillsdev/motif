namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Reads the itemized structure-debt report of a project's lexicon and morphological data: shared glosses (entries per
/// gloss), one-member inflection classes, and classless entries in class-restricted categories. It reads the saved
/// project or its matching Baseline, writes nothing and runs no parser.
/// </summary>
/// <param name="ProjectPath">The FieldWorks project whose structure debt is read.</param>
/// <param name="Limit">The most items one page holds, 1 to 200; with none, as many as fit the read budget.</param>
/// <param name="Cursor">The nextCursor of the page before.</param>
/// <param name="Out">Writes the whole report to this file and returns its receipt with one page.</param>
/// <param name="Force">Allows <paramref name="Out"/> to overwrite an existing file.</param>
/// <param name="NextStep">Builds the command that reads the page after this one from its cursor.</param>
public sealed record GrammarStructureDebtRequest(
    string ProjectPath,
    int? Limit = null,
    string? Cursor = null,
    string? Out = null,
    bool Force = false,
    [property: System.Text.Json.Serialization.JsonIgnore] Func<string, string>? NextStep = null);
