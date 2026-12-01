namespace SIL.Motif.Contract.Responses;

/// <summary>What a transduction did for one kind of form.</summary>
/// <param name="Kind">lexemeForms, allomorphs, phonemeCodes or wordforms.</param>
/// <param name="Filled">Forms a write was staged for (or would be).</param>
/// <param name="Skipped">Forms left alone: already holding text and not overwritten, or already equal to the result.</param>
/// <param name="Failed">Forms the converter turned into nothing, or into text another wordform already holds.</param>
public sealed record FormsTransduceKindCounts(string Kind, int Filled, int Skipped, int Failed);

/// <summary>One conversion, to show the person what the converter made.</summary>
/// <param name="Kind">The kind of form.</param>
/// <param name="Source">The text read.</param>
/// <param name="Result">The text the converter produced.</param>
/// <param name="Outcome"><c>filled</c>, <c>empty</c> or <c>duplicate</c> (another wordform already has, or this run gives, that text).</param>
public sealed record FormsTransduceExample(string Kind, string Source, string Result, string Outcome = "filled");

/// <summary>The counts of a transduction and, with <c>--write</c>, the Draft that holds the writes.</summary>
/// <param name="From">The language tag read.</param>
/// <param name="To">The language tag written.</param>
/// <param name="Converter">The converter id.</param>
/// <param name="Written">Whether the writes were staged in <paramref name="Draft"/>.</param>
/// <param name="Draft">The Draft that received the writes, or null for a dry run.</param>
/// <param name="Filled">Forms filled in all kinds.</param>
/// <param name="Skipped">Forms skipped in all kinds.</param>
/// <param name="Failed">Forms that failed in all kinds.</param>
/// <param name="ByKind">The counts by kind of form.</param>
/// <param name="RulesSha256">The SHA-256 of the converter rules text, or null when the converter is an ICU id.</param>
/// <param name="Examples">At most 20 of each outcome of each kind; no response lists every form.</param>
public sealed record FormsTransduceResponse(
    string From,
    string To,
    string Converter,
    bool Written,
    string? Draft,
    int Filled,
    int Skipped,
    int Failed,
    IReadOnlyList<FormsTransduceKindCounts> ByKind,
    IReadOnlyList<FormsTransduceExample> Examples,
    string? RulesSha256 = null);
