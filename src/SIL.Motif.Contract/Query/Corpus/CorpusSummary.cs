using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>One source file or folder of a corpus.</summary>
/// <param name="Path">The path as given.</param>
/// <param name="Kind"><c>weights.json</c> (a JSON object of form to count), <c>tsv</c> (a word list) or <c>texts</c> (a folder of .txt files).</param>
/// <param name="Types">Its word types on their own, after normalisation.</param>
/// <param name="Tokens">Its tokens on their own.</param>
public sealed record CorpusSourceInfo(string Path, string Kind, int Types, long Tokens);

/// <summary>The corpus a corpus query ran over.</summary>
/// <param name="Source">The corpus path; several sources are joined with commas.</param>
/// <param name="Types">Word types of the whole corpus, equal forms of different sources counted once.</param>
/// <param name="Tokens">Tokens of the whole corpus, the sum over the sources.</param>
/// <param name="Segmentation">How forms were segmented.</param>
/// <param name="FoldCase">Whether forms were lower-cased.</param>
/// <param name="Sources">Each source with its own type and token counts when there is more than one; null for a single source.</param>
/// <param name="Origin">corpus Sources when the path is the project's declared corpus and no path was given; null otherwise.</param>
/// <param name="Splitting">What to know of how a folder's words were split: that they were split approximately with no project, which undeclared marks parted words, or which declared apostrophes stayed at word edges; null otherwise.</param>
/// <param name="WritingSystemSource">Where the writing system that split a folder's words came from: <c>project</c>, <c>shared store</c> or
/// <c>standard definition</c>; null when no project's did.</param>
public sealed record CorpusSummary(string Source, int Types, long Tokens, string Segmentation, bool FoldCase,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CorpusSourceInfo>? Sources = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Origin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Splitting = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WritingSystemSource = null);
