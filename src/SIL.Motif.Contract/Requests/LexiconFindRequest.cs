namespace SIL.Motif.Contract.Requests;

/// <summary>How a lexicon read spells the ids it returns.</summary>
public enum LexiconIdFormat
{
    /// <summary>Canonical ids, the form a Proposal's intent names.</summary>
    Canonical,

    /// <summary>Plain hyphenated guids, the form a FieldWorks project file stores.</summary>
    Guid,
}

/// <summary>Finds lexical entries in a project's current Baseline by form, class, category and gloss.</summary>
/// <param name="ProjectPath">The path to the FieldWorks project.</param>
/// <param name="Query">Text the headword, a gloss or an alternate form contains.</param>
/// <param name="Exact">Text the headword or a form equals, ignoring case; a bare form also finds its marked affix.</param>
/// <param name="MorphTypes">Morph type names or ids an entry's lexeme form may have.</param>
/// <param name="Affix">True keeps affix entries; false keeps the rest.</param>
/// <param name="Category">A category name or id some analysis of the entry names.</param>
/// <param name="Headword">Text the headword starts with.</param>
/// <param name="HeadwordContains">Text the headword contains.</param>
/// <param name="HasGloss">True keeps entries with a gloss; false keeps those without one.</param>
/// <param name="FormRegex">A regular expression some form of the entry matches, searched in NFC text.</param>
/// <param name="Suffix">Text some form of the entry ends with, ignoring case and Unicode normalization form.</param>
/// <param name="InflectionClass">An inflection class name, abbreviation or id; a class also matches by its ancestors.</param>
/// <param name="Environment">Text the string form of an environment of some allomorph contains.</param>
/// <param name="StemName">A stem name or id some allomorph carries.</param>
/// <param name="UsedBy">An affix slot or template, by name or id, that an inflectional analysis of the entry reaches.</param>
/// <param name="ClassRestricted">True keeps entries with an affix form restricted to an inflection class; false keeps entries with an affix form that has none. An entry matches if any affix form qualifies, so a mixed entry appears under both; stem entries match neither.</param>
/// <param name="Detail">True adds every allomorph (forms in each writing system, stem name, environments, inflection classes) and the slots and templates using the entry.</param>
/// <param name="Cursor">Opaque cursor from a previous response's nextCursor; omit for the first page.</param>
/// <param name="Limit">The most entries one page returns.</param>
/// <param name="IdFormat">How ids are spelled in the result.</param>
/// <param name="At">What to read: <c>baseline</c> (or absent), or a Proposal id for the grammar after it: its Trial copy when current, otherwise a scratch build that each page rebuilds.</param>
public sealed record LexiconFindRequest(
    string ProjectPath,
    string? Query = null,
    string? Exact = null,
    IReadOnlyList<string>? MorphTypes = null,
    bool? Affix = null,
    string? Category = null,
    string? Headword = null,
    string? HeadwordContains = null,
    bool? HasGloss = null,
    string? FormRegex = null,
    string? Suffix = null,
    string? InflectionClass = null,
    string? Cursor = null,
    int Limit = 25,
    LexiconIdFormat IdFormat = LexiconIdFormat.Canonical,
    string? At = null,
    string? Environment = null,
    string? StemName = null,
    string? UsedBy = null,
    bool Detail = false,
    bool? ClassRestricted = null)
{
    /// <summary>The rows to skip that <see cref="Cursor"/> names, or -1 when it is not a cursor this API issued. A method, so it is not a schema property.</summary>
    public int CursorOffset() => SIL.Motif.Contract.Responses.ResultPaging.OffsetOrInvalid(Cursor);
}
