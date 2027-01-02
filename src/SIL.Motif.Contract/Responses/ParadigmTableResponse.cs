using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>One observed surface form in a paradigm cell.</summary>
/// <param name="Form">Surface wordform normalized to NFC.</param>
/// <param name="Opinion">Stored analysis opinion (<c>approved</c>, <c>disapproved</c>, <c>candidate</c>) or <c>parsed</c> for Assessment readings.</param>
/// <param name="Allomorph">The lemma allomorph form used in this reading, normalized to NFC, when known.</param>
/// <param name="AnalysisId">The stored analysis canonical id, or <see langword="null"/> for Assessment readings.</param>
public sealed record ParadigmCellForm(
    string Form,
    string Opinion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Allomorph = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AnalysisId = null);

/// <summary>One cell in a lemma's inflection paradigm.</summary>
/// <param name="Cell">Canonical cell key: bracketed sorted features when present, else ordered affix/variant labels, else <c>bare</c>.</param>
/// <param name="Features">Sorted inflection feature-value pairs contributed by affixes and irregular variant types.</param>
/// <param name="Slots">Sorted affix slot names filled in this cell.</param>
/// <param name="Affixes">Non-stem morph labels in surface order.</param>
/// <param name="Forms">Distinct NFC surface forms observed for this cell, sorted ordinally.</param>
/// <param name="Attested">Detailed attested form entries for this cell, sorted by form then opinion then id.</param>
public sealed record ParadigmCell(
    string Cell,
    IReadOnlyList<string> Features,
    IReadOnlyList<string> Slots,
    IReadOnlyList<string> Affixes,
    IReadOnlyList<string> Forms,
    IReadOnlyList<ParadigmCellForm> Attested);

/// <summary>A reading whose surface form differs from the expected table for its lemma and cell.</summary>
/// <param name="Cell">Canonical cell key.</param>
/// <param name="ExpectedForms">Surface forms listed for this lemma and cell in the expected table.</param>
/// <param name="ObservedForm">Surface form produced or stored in this cell.</param>
/// <param name="Opinion">Opinion or source tag for the observed reading.</param>
public sealed record ParadigmMismatch(
    string Cell,
    IReadOnlyList<string> ExpectedForms,
    string ObservedForm,
    string Opinion);

/// <summary>A reading whose lemma and cell are absent from the expected table.</summary>
/// <param name="Cell">Canonical cell key absent from the expected table.</param>
/// <param name="ObservedForm">Surface form observed in this unexpected cell.</param>
/// <param name="Opinion">Opinion or source tag for the observed reading.</param>
public sealed record ParadigmUnexpectedCell(
    string Cell,
    string ObservedForm,
    string Opinion);

/// <summary>A cell present in the expected table that no analysis realizes.</summary>
/// <param name="Cell">Expected canonical cell key.</param>
/// <param name="ExpectedForms">Surface forms listed for this cell in the expected table.</param>
public sealed record ParadigmMissingCell(
    string Cell,
    IReadOnlyList<string> ExpectedForms);

/// <summary>Comparison between observed paradigm readings and an expected <c>(lemma, cell, form)</c> table.</summary>
/// <param name="Matched">Count of observed readings whose <c>(cell, form)</c> pair matches an expected entry.</param>
/// <param name="Mismatched">Readings whose form differs from the expected table's form for that lemma and cell.</param>
/// <param name="Unexpected">Readings whose lemma and cell the expected table does not contain.</param>
/// <param name="Missing">Cells of the expected table that no observed reading realizes.</param>
public sealed record ParadigmComparison(
    int Matched,
    IReadOnlyList<ParadigmMismatch> Mismatched,
    IReadOnlyList<ParadigmUnexpectedCell> Unexpected,
    IReadOnlyList<ParadigmMissingCell> Missing);

/// <summary>Inflection paradigm table built for one lemma from stored or Assessment analyses.</summary>
/// <param name="LemmaId">The target lexical entry's canonical id.</param>
/// <param name="Headword">The entry's headword normalized to NFC.</param>
/// <param name="Category">The entry's first stem part of speech name, when present.</param>
/// <param name="Source">The analysis source read (<c>stored</c>, <c>approved</c>, or <c>assessment:&lt;id&gt;</c>).</param>
/// <param name="At">The grammar state read (<c>baseline</c>, Proposal id, or <c>file:&lt;path&gt;</c>).</param>
/// <param name="CellCount">Number of distinct cells in <paramref name="Cells"/>.</param>
/// <param name="FormCount">Number of distinct surface forms across <paramref name="Cells"/>.</param>
/// <param name="Cells">The paradigm cells sorted ordinally by cell key.</param>
public sealed record ParadigmTableResponse(
    string LemmaId,
    string Headword,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category,
    string Source,
    string At,
    int CellCount,
    int FormCount,
    IReadOnlyList<ParadigmCell> Cells)
{
    /// <summary>Comparison against the expected table when <c>--expected</c> was supplied.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParadigmComparison? Comparison { get; init; }

    /// <summary>Count of non-empty morph references in an Assessment that did not resolve in the opened project state.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UnresolvedMorphCount { get; init; }

    /// <summary>Receipt for the file written when <c>--out</c> was supplied.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }
}
