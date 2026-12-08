namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>What <c>query words --format export</c> writes and <c>--vs export:&lt;file&gt;</c> reads: JSONL, one <see cref="ExportHeader"/> line, then one <see cref="ExportWord"/> line per word.</summary>
public static class WordsExportFormat
{
    /// <summary>The value of the header's <c>export</c> key, which marks the file.</summary>
    public const string Marker = "motif-words-export";

    /// <summary>The layout version a build writes and reads; a file of another version is refused by name of the build that wrote it.</summary>
    public const int Version = 1;

    /// <summary>The <c>--format</c> name.</summary>
    public const string FormatName = "export";
}

/// <summary>The first line of an export: which build read which grammar over which words, and how many word lines follow.</summary>
/// <param name="Export">Always <see cref="WordsExportFormat.Marker"/>.</param>
/// <param name="Version">The layout version, <see cref="WordsExportFormat.Version"/> when written.</param>
/// <param name="Build">The Motif build that wrote the file, as <c>motif version</c> shows it.</param>
/// <param name="GrammarDigest">The digest of the grammar the parser read, as the parse index keys it.</param>
/// <param name="At">The <c>--at</c> state that gave the grammar.</param>
/// <param name="In">The word source, as <c>--in</c> names it.</param>
/// <param name="Where">The <c>--where</c> text that chose the words; null when none.</param>
/// <param name="Sample">The <c>--sample</c> text; null when none.</param>
/// <param name="Words">How many word lines follow.</param>
/// <param name="ProjectGuid">The GUID of the FieldWorks project the words were parsed for; null when the query named no project. A comparison with another project's export is refused.</param>
public sealed record ExportHeader(string Export, int Version, string Build, string GrammarDigest, string At, string In, string? Where, string? Sample, int Words, string? ProjectGuid = null);

/// <summary>One morph of an exported reading.</summary>
/// <param name="Form">The allomorph (form) id.</param>
/// <param name="Msa">The morphosyntactic analysis id.</param>
/// <param name="InflType">The parser's inflection type; null when it gave none.</param>
/// <param name="Entry">The entry id the parser named; null when it named none.</param>
/// <param name="EntryByMorphs">The entry the project owns the allomorph under, falling back to <paramref name="Entry"/>; what <c>--signature morphs</c> compares.</param>
/// <param name="Text">The surface text of the morph; empty when the parser placed no span.</param>
public sealed record ExportMorph(string Form, string Msa, string? InflType, string? Entry, string? EntryByMorphs, string Text);

/// <summary>One exported reading with the identity digest under each <c>--signature</c>.</summary>
/// <param name="Morphs">The ordered morphs.</param>
/// <param name="Signature">The parser's own signature of the reading; null when it gave none.</param>
/// <param name="Identity">The identity digest under <c>--signature allomorphs</c>.</param>
/// <param name="IdentityByMorphs">The identity digest under <c>--signature morphs</c>.</param>
public sealed record ExportReading(IReadOnlyList<ExportMorph> Morphs, string? Signature, string Identity, string IdentityByMorphs);

/// <summary>One exported word: its parse state and readings.</summary>
/// <param name="Form">The word.</param>
/// <param name="Tokens">How often it occurs in the source.</param>
/// <param name="State">One of <see cref="Readings.ReadingStates"/>.</param>
/// <param name="Readings">The readings the parse produced.</param>
public sealed record ExportWord(string Form, long Tokens, string State, IReadOnlyList<ExportReading> Readings);

/// <summary>The words of an export with the digest of the grammar that parsed them, as a query returns them for the writer.</summary>
/// <param name="GrammarDigest">The digest of the grammar the parser read.</param>
/// <param name="Words">The word of each matched row, in row order.</param>
public sealed record WordsExportBody(string GrammarDigest, IReadOnlyList<ExportWord> Words);
