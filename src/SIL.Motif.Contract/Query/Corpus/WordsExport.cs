using SIL.Motif.Contract.Query.Readings;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>What <c>query words --format export</c> writes and <c>--vs export:&lt;file&gt;</c> reads: JSONL, one <see cref="ExportHeader"/> line, then one <see cref="WordsExportWord"/> line per word.</summary>
public static class WordsExportFormat
{
    /// <summary>The value of the header's <c>export</c> key, which marks the file.</summary>
    public const string Marker = "motif-words-export";

    /// <summary>The layout version a build writes and reads; a file of another version is refused by name of the build that wrote it.</summary>
    public const int Version = 2;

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
/// <param name="RecordsRepeats">True when a reading with no <c>occurrences</c> can be taken to repeat nothing.</param>
public sealed record ExportHeader(string Export, int Version, string Build, string GrammarDigest, string At, string In, string? Where, string? Sample, int Words, string? ProjectGuid = null, bool? RecordsRepeats = null);

/// <summary>One exported reading: the <see cref="WordReading"/> under <c>--signature allomorphs</c>, plus the <c>--signature morphs</c> digest and per-morph entry ids.</summary>
/// <param name="Reading">The reading under <c>--signature allomorphs</c>.</param>
/// <param name="IdentityByMorphs">The identity digest under <c>--signature morphs</c>.</param>
/// <param name="EntryByMorphs">For each morph of <paramref name="Reading"/>, the entry the project owns the allomorph under (falling back to the morph's entry); what <c>--signature morphs</c> compares.</param>
public sealed record WordsExportReading(WordReading Reading, string IdentityByMorphs, IReadOnlyList<string?> EntryByMorphs);

/// <summary>One exported word: its parse state and readings.</summary>
/// <param name="Form">The word.</param>
/// <param name="Tokens">How often it occurs in the source.</param>
/// <param name="State">One of <see cref="Readings.ReadingStates"/>.</param>
/// <param name="Readings">The readings the parse produced.</param>
public sealed record WordsExportWord(string Form, long Tokens, string State, IReadOnlyList<WordsExportReading> Readings)
{
    /// <summary>
    /// True when the word's parse did not record repeated endings. Otherwise, in an export whose header records them,
    /// a reading with no <c>occurrences</c> has neither a repeat nor a guess.
    /// </summary>
    public bool? RepeatsUnrecorded { get; init; }
}

/// <summary>The words of an export with the digest of the grammar that parsed them, as a query returns them for the writer.</summary>
/// <param name="GrammarDigest">The digest of the grammar the parser read.</param>
/// <param name="Words">The word of each matched row, in row order.</param>
public sealed record WordsExportBody(string GrammarDigest, IReadOnlyList<WordsExportWord> Words);
