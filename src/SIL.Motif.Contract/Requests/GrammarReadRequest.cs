namespace SIL.Motif.Contract.Requests;

/// <summary>The closed set of project objects available to the grammar read command.</summary>
public enum GrammarReadKind
{
    /// <summary>Phonemes and their written representations.</summary>
    phoneme,

    /// <summary>Natural classes and the phonemes or features that define them.</summary>
    natural_class,

    /// <summary>Phonological environments and their stored notation.</summary>
    environment,

    /// <summary>Parts of speech and their parent category.</summary>
    part_of_speech,

    /// <summary>Inflection features and their declared values.</summary>
    inflection_feature,

    /// <summary>Lexical entries, senses, forms and grammatical information.</summary>
    lexical_entry,

    /// <summary>Phonological rules with the whole intent a rule edit guards against.</summary>
    phonological_rule,

    /// <summary>Inflectional affix templates with their ordered slots and the affixes that fill each slot.</summary>
    affix_template,

    /// <summary>
    /// Inflection classes (FieldWorks <c>MoInflClass</c>) with their parent and subclasses, the stems whose stem analysis
    /// names the class, and the affix forms restricted to it.
    /// </summary>
    inflection_class,

    /// <summary>Phonological features (FieldWorks <c>PhFeatureSystem</c>) and their declared values.</summary>
    phonological_feature,

    /// <summary>Morphological strata (FieldWorks <c>MoStratum</c>).</summary>
    stratum,

    /// <summary>Morph types (FieldWorks <c>MoMorphType</c>) with the markers written around a form of that type.</summary>
    morph_type,
}

/// <summary>Reads a page of one authored object kind from a project's current Baseline.</summary>
/// <param name="ProjectPath">The path to the FieldWorks project.</param>
/// <param name="Kind">The one project object kind to read; omit it to get how many objects of each kind the grammar holds.</param>
/// <param name="Id">An exact canonical id, when one object is requested.</param>
/// <param name="Query">Text to match against names, forms, representations or sense glosses.</param>
/// <param name="Cursor">Opaque cursor from a previous response's nextCursor; omit for the first page.</param>
/// <param name="Limit">The maximum number of matches to return; the default page is 25 and the most is 100.</param>
/// <param name="Exact">
/// Text a name, form or representation must equal, ignoring case and Unicode normalization form, instead of
/// containing it. A bare form such as <c>zi</c> also equals an affix headword that carries a marker, such as
/// <c>zi-</c>; a form written with a marker equals only that marker.
/// </param>
/// <param name="MorphType">
/// Lexical entries only: morph type names, separated by commas, or canonical morph type ids, that the lexeme
/// form must have, such as <c>prefix,suffix</c>.
/// </param>
/// <param name="At">
/// What to read: <c>baseline</c> (or absent) for the current Baseline, or a Proposal id for the grammar after it: its
/// Trial copy when current, otherwise a scratch build that each page rebuilds.
/// </param>
/// <param name="Stems">
/// Inflection classes only, and only for one class: return the stems whose stem analysis names it (with that analysis and
/// the entry's forms) and the affix forms restricted to it. The cursor and limit page those rows, stems first.
/// </param>
/// <param name="Recursive">
/// Inflection classes only: count and list the stems and restricted affix forms of the class's subclasses, at any depth,
/// as well as its own.
/// </param>
public sealed record GrammarReadRequest(
    string ProjectPath,
    GrammarReadKind? Kind,
    string? Id = null,
    string? Query = null,
    string? Cursor = null,
    int Limit = 25,
    string? Exact = null,
    string? MorphType = null,
    string? At = null,
    bool Stems = false,
    bool Recursive = false)
{
    /// <summary>The rows to skip that <see cref="Cursor"/> names, or -1 when it is not a cursor this API issued. A method, so it is not a schema property.</summary>
    public int CursorOffset() => SIL.Motif.Contract.Responses.ResultPaging.OffsetOrInvalid(Cursor);
}
