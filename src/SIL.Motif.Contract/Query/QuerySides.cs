using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Query;

/// <summary>The names a query's sides, side labels and the one state that is not a parse state take.</summary>
public static class QuerySideNames
{
    /// <summary>The state text that names the project's current Baseline.</summary>
    public const string Baseline = "baseline";

    /// <summary>The column holding the number of tokens a state's parse read for a word.</summary>
    public const string ParseTokens = "parse.tokens";
    /// <summary>The <c>--at</c> side: its columns are the unprefixed ones.</summary>
    public const string At = "at";
    /// <summary>The <c>--vs</c> side: its columns carry the <c>vs.</c> prefix.</summary>
    public const string Vs = "vs";
    /// <summary>The side was read.</summary>
    public const string Ready = "ready";
    /// <summary>The form is not a word of the Texts, so it has no parse. It means no data, not a failed parse: a lexeme stem that is not itself a word of the Texts is absent even when its inflected words are parsed.</summary>
    public const string Absent = "absent";
    /// <summary>The state is read exactly: the Baseline itself, or a grammar file.</summary>
    public const string LabelExact = "exact";
    /// <summary>The state is a Trial's frozen copy of the Proposal's grammar.</summary>
    public const string LabelTrialCopy = "trial-copy";
    /// <summary>The state is a scratch build of the Proposal applied to a copy of the Baseline.</summary>
    public const string LabelScratch = "scratch";
    /// <summary>The state is the Baseline's parse with the retired objects taken out of its readings.</summary>
    public const string LabelEstimate = "estimate";
    /// <summary>Every side status a state takes.</summary>
    public static readonly IReadOnlyList<string> Statuses = [Ready];
    /// <summary>Every label a side carries: how its grammar was obtained.</summary>
    public static readonly IReadOnlyList<string> Labels = [LabelExact, LabelTrialCopy, LabelScratch, LabelEstimate];
}

/// <summary>One morph of a word's reading, cut from the word and tied to its lexicon entry.</summary>
/// <param name="Form">The morph's text as cut from the word.</param>
/// <param name="Gloss">The gloss of the entry the morph belongs to; empty when it has none.</param>
/// <param name="Category">The morph's class (stem, derivational, inflectional or affix); empty when the lexicon did not give one.</param>
/// <param name="Entry">The canonical id of the lexicon entry the morph belongs to; empty when the morph is not tied to one.</param>
public sealed record QueryMorph(string Form, string Gloss, string Category, string Entry);

/// <summary>One reading of a word under a side's grammar: its morphs in order.</summary>
/// <param name="Signature">The reading's signature, the value <c>signature</c> joins over a word's readings.</param>
/// <param name="Morphs">The morphs, in word order.</param>
public sealed record QueryReading(string Signature, IReadOnlyList<QueryMorph> Morphs);

/// <summary>The parse of the word whose spelling is a row's form, under one side's grammar: the same parse corpus forms reports.</summary>
/// <param name="State">One of the corpus parse states (parsed, none, capped, timed-out, unsegmentable, failed; failed also means the grammar's parse index has no answer for the word) or absent, which means the form is no word of the Texts (no data, not a failed parse).</param>
/// <param name="Tokens">How many times the word occurs in the Texts of this side's own copy; a form with no such word has 0.</param>
/// <param name="Signature">The word's reading signatures, sorted and joined by <c> | </c>; empty when it has none.</param>
/// <param name="Readings">The word's readings under this side's grammar, empty when it has none.</param>
public sealed record QueryWordParse(string State, int Tokens, string Signature, IReadOnlyList<QueryReading> Readings);

/// <summary>One row as one side reads it: the form's columns and its word's parse.</summary>
public sealed record QuerySideRow(QueryForm Form, QueryWordParse Parse);

/// <summary>One form's row with the <c>--at</c> side's reading and, when <c>--vs</c> is given, the <c>--vs</c> side's; a side not read or lacking the form is null.</summary>
/// <param name="Id">The form's id, unique per row and the same on both sides for a form that exists on both. A variant row's id is the variant form's id, then '@', then the id of the main entry it varies.</param>
/// <param name="At">The <c>--at</c> side's reading, or null.</param>
/// <param name="Vs">The <c>--vs</c> side's reading, or null.</param>
public sealed record QueryPairedRow(string Id, QuerySideRow? At, QuerySideRow? Vs);

/// <summary>Which grammar one side was read from.</summary>
/// <param name="Side">at or vs.</param>
/// <param name="Status">One of <see cref="QuerySideNames.Statuses"/>.</param>
/// <param name="Source">The state as written: baseline, a Proposal id, trial:&lt;jobId&gt;, file:&lt;path&gt; or retire:&lt;ids&gt;.</param>
/// <param name="TrialId">The Trial whose copy was read; null for the Baseline, a file and a scratch build.</param>
/// <param name="Label">How the grammar was obtained, one of <see cref="QuerySideNames.Labels"/>.</param>
/// <param name="Note">What the label costs or means, such as the parse-index cost of a scratch build; null for an exact side.</param>
public sealed record QuerySideState(string Side, string Status, string Source, string? TrialId, string Label, string? Note);

/// <summary>The sides of a query run with <c>--at</c>.</summary>
/// <param name="Version">The shape version, <see cref="CurrentVersion"/>; it rises when a property changes meaning or is removed.</param>
/// <param name="Mode">at when only <c>--at</c> was read, vs when <c>--vs</c> was read too.</param>
/// <param name="States">One state per side the query asked for.</param>
/// <param name="Rows">The matching rows, sorted; empty when the query grouped.</param>
public sealed record QuerySidesResult(int Version, string Mode, IReadOnlyList<QuerySideState> States, IReadOnlyList<QueryPairedRow> Rows)
{
    /// <summary>The shape version this build writes.</summary>
    public const int CurrentVersion = 3;
}
