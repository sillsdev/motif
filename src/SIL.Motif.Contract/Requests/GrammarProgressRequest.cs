namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Reads where the grammar of a project stands: one row per progress measure, each with its definition, its source and the
/// grammar and age of the data it reads. It reads the project's Motif store and, for structure debt, a saved copy of the
/// project; it writes neither and runs no parser.
/// </summary>
/// <param name="ProjectPath">The known project whose stored corpus parse, gate sets, Trials and lexicon are read.</param>
/// <param name="Limit">The most measures one page holds; with none, as many as fit the read budget.</param>
/// <param name="Cursor">The <c>nextCursor</c> a previous page returned; with none, the first page.</param>
/// <param name="Out">A file to write every measure to, beside a receipt in the page; with none, no file.</param>
/// <param name="Force">Replace <paramref name="Out"/> when it exists.</param>
public sealed record GrammarProgressRequest(string ProjectPath, int? Limit = null, string? Cursor = null, string? Out = null,
    bool Force = false);
