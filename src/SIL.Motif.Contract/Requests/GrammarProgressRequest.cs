namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Reads where the grammar of a project stands: one row per progress measure, each with its definition, its source and the
/// grammar and age of the data it reads. It reads the project's Motif store and, for structure debt, a saved copy of the
/// project; it writes neither and runs no parser.
/// </summary>
/// <param name="ProjectPath">The known project whose stored corpus parse, gate sets, Trials and lexicon are read.</param>
public sealed record GrammarProgressRequest(string ProjectPath);
