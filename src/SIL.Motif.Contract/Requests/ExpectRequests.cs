namespace SIL.Motif.Contract.Requests;

/// <summary>Stages that the Readings of some words are expected: the Guide sections that say so, as evidence in FieldWorks.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Forms">The word forms the evidence is about.</param>
/// <param name="Guides">The Guide sections that justify it, by <c>GDR-n</c> number or canonical id; at least one, and each needs a typed source.</param>
/// <param name="Note">An optional one-line note, at most 500 characters.</param>
/// <param name="DryRun">Report what would be staged and write nothing.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
/// <param name="Out">A file to write every row result to, one JSON object per line, with its Readings; the answer lists only the rows that fit the 8 KB budget. Null writes no file.</param>
/// <param name="Force">Replace the <paramref name="Out"/> file if it exists.</param>
/// <param name="FromTrial">A Proposal id: each row records the Readings the Proposal's newest completed Trial parsed for the word, as the set the evidence expects; null records the word only.</param>
public sealed record ExpectStageRequest(string ProjectPath, IReadOnlyList<string> Forms, IReadOnlyList<string> Guides,
    string? Note = null, bool DryRun = false, string? Draft = null, string? FromTrial = null,
    string? Out = null, bool Force = false);

/// <summary>Stages expected-ambiguity evidence for the words of a file; each row names its own Guide sections.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="FilePath">A TSV file (<c>form</c>, <c>guides</c> comma-separated, optional <c>note</c>) or a JSONL file of <c>{"form","guides","note"}</c>.</param>
/// <param name="DryRun">Report what would be staged and write nothing.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
/// <param name="Out">A file to write every row result to, one JSON object per line, with its Readings; the answer lists only the rows that fit the 8 KB budget. Null writes no file.</param>
/// <param name="Force">Replace the <paramref name="Out"/> file if it exists.</param>
/// <param name="FromTrial">A Proposal id: each row records the Readings the Proposal's newest completed Trial parsed for the word, as the set the evidence expects; null records the word only.</param>
public sealed record ExpectFromFileRequest(string ProjectPath, string FilePath, bool DryRun = false, string? Draft = null, string? FromTrial = null,
    string? Out = null, bool Force = false);

/// <summary>Lists the expected-ambiguity evidence the current Baseline's Grammar Guide holds.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Guide">Only rows that cite this Guide section, by <c>GDR-n</c> number or canonical id; null lists every row.</param>
/// <param name="Limit">The page size; null uses the default.</param>
/// <param name="Cursor">The cursor a previous page returned; null starts at the beginning.</param>
public sealed record ExpectListRequest(string ProjectPath, string? Guide = null, int? Limit = null, string? Cursor = null);

/// <summary>Shows every evidence row, current and superseded, one word has in the current Baseline.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Limit">Superseded rows to return; omitted, as many as fit the 8 KB read budget.</param>
/// <param name="Cursor">The <c>nextCursor</c> of the previous page.</param>
/// <param name="Form">The word form.</param>
public sealed record ExpectShowRequest(string ProjectPath, string Form, int? Limit = null, string? Cursor = null);

/// <summary>Stages the removal of the evidence rows of some words. An agent may remove only rows it staged itself.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Forms">The word forms whose rows to remove.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record ExpectClearRequest(string ProjectPath, IReadOnlyList<string> Forms, string? Draft = null);
