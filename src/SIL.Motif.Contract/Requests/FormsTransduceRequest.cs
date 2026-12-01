namespace SIL.Motif.Contract.Requests;

/// <summary>A request to fill one vernacular writing system's forms from another's through a script converter.</summary>
/// <param name="ProjectPath">The <c>.fwdata</c> file of the project.</param>
/// <param name="From">The language tag read, such as <c>ta</c>.</param>
/// <param name="To">The language tag written, such as <c>ta-Latn</c>; a vernacular writing system the project already has.</param>
/// <param name="Converter">An ICU transliterator id, such as <c>Tamil-Latin</c>; give this or <paramref name="ConverterRules"/>.</param>
/// <param name="Overwrite">Whether a form already stored in <paramref name="To"/> is replaced; default no.</param>
/// <param name="Write">Whether to stage the writes in a Draft; otherwise only the counts are reported.</param>
/// <param name="Draft">The Draft that receives the writes; required with <paramref name="Write"/>.</param>
/// <param name="ConverterRules">The path of a file of ICU transform rules, read as UTF-8, in place of <paramref name="Converter"/>.</param>
/// <param name="Kinds">A comma list of lexeme, allomorph, phoneme-code, wordform to convert; null converts all four.</param>
public sealed record FormsTransduceRequest(
    string ProjectPath,
    string From,
    string To,
    string? Converter,
    bool Overwrite = false,
    bool Write = false,
    string? Draft = null,
    string? ConverterRules = null,
    string? Kinds = null);
