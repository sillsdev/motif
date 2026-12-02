namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Screens every word type of a project's Texts against its grammar: may parse, cannot parse, or undecided. It runs the parser over the
/// corpus, or reuses the parse of the same grammar, corpus and parser build, and records a summary in the project's Motif store.
/// It never changes the FieldWorks project.
/// </summary>
/// <param name="ProjectPath">The known project whose Texts supply the word types and whose grammar is screened.</param>
/// <param name="CorpusPath">A word list or folder to screen in place of the Texts; null screens the project's <c>[corpus] source</c> when it declares one, and the Texts when it does not.</param>
/// <param name="NoWait">Refuse at once when another query is building the same parse, in place of waiting for it.</param>
public sealed record CorpusScreenRequest(string ProjectPath, bool NoWait = false, string? CorpusPath = null);
