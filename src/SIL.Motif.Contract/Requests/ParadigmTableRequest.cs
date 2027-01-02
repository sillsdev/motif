namespace SIL.Motif.Contract.Requests;

/// <summary>Builds a paradigm table for one lemma from stored or Assessment analyses.</summary>
/// <param name="FwDataPath">The FieldWorks project file; leave empty when <paramref name="At"/> names a <c>file:</c> path.</param>
/// <param name="Lemma">The target entry's canonical id, GUID, or unambiguous headword.</param>
/// <param name="At">The project state to read (<c>baseline</c>, a Proposal id, or <c>file:&lt;fwdata&gt;</c>); defaults to the current Baseline.</param>
/// <param name="Analysis">Which analyses to tabulate: <c>stored</c> (default, all FieldWorks wordform analyses), <c>approved</c> (human-approved stored analyses only), or a saved Assessment id (with optional <c>assessment:</c> prefix).</param>
/// <param name="ExpectedPath">Optional TSV or JSONL file of expected <c>(lemma, cell, form)</c> rows to compare against the observed table.</param>
/// <param name="Out">Optional file path to write the full JSON paradigm table response.</param>
/// <param name="Force">Whether <paramref name="Out"/> may replace an existing file.</param>
public sealed record ParadigmTableRequest(
    string? FwDataPath,
    string Lemma,
    string? At = null,
    string? Analysis = null,
    string? ExpectedPath = null,
    string? Out = null,
    bool Force = false);
