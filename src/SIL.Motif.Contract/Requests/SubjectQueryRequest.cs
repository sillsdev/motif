namespace SIL.Motif.Contract.Requests;

/// <summary>A read of one LibLCM-shaped subject of the project: entries, msas, senses, objects, uses, readings, affected, words, guide, lexical-relation-types or lexical-relations.</summary>
/// <param name="ProjectPath">The FieldWorks project to read; not needed when <paramref name="At"/> is <c>file:&lt;fwdata&gt;</c>.</param>
/// <param name="Subject">entries, msas, senses, objects, uses, readings, affected, words, guide, lexical-relation-types or lexical-relations.</param>
/// <param name="At">The grammar state: <c>baseline</c>, a Proposal id or <c>file:&lt;fwdata&gt;</c>.</param>
/// <param name="Where">A where expression over the subject's columns.</param>
/// <param name="Select">Columns and presets: <c>a,b</c> replaces the default, <c>+name</c> adds one.</param>
/// <param name="Group">Comma-separated scalar or multi-valued columns to count rows by.</param>
/// <param name="Having">An expression over <c>count</c> and the group columns.</param>
/// <param name="Examples">How many rows each group lists.</param>
/// <param name="Sort">A column, with <c>:desc</c> for descending.</param>
/// <param name="Limit">Exactly this many rows or groups per page, 1 to 200; omit it and the page fills the 8 KB budget.</param>
/// <param name="Cursor">The <c>nextCursor</c> of the page before.</param>
/// <param name="Out">A file to write the matched rows to instead of returning them: every row, or the page limit and cursor name when either is given.</param>
/// <param name="Format">The format of <paramref name="Out"/>: tsv or jsonl.</param>
/// <param name="Force">Whether <paramref name="Out"/> may replace an existing file.</param>
/// <param name="FoldCase">Whether <c>is</c>, <c>not</c>, <c>in</c> and <c>has</c> ignore case.</param>
/// <param name="In">The word source: <c>trial:&lt;jobId&gt;</c> for <c>readings</c>.</param>
/// <param name="Vs">The grammar state read as the before side: <c>baseline</c> for <c>readings</c>; <c>approved:&lt;file.jsonl&gt;</c> for <c>words</c>.</param>
/// <param name="Twin">For <c>words</c>: templates that rewrite each match of the where's <c>form ~</c> regex; the twin columns describe the results.</param>
/// <param name="NoWait">For <c>words</c>: refuse at once, naming the holder, when another query is building the parse index this one needs.</param>
/// <param name="Signature">For <c>words</c> with <c>--vs</c>: what a reading's signature names each morph by. <c>allomorphs</c> (the default) names the allomorph id, so folding two allomorphs into one reads as a change; <c>morphs</c> names the entry, MSA, inflection type and surface text, so a neutral allomorph merge reads as no change.</param>
/// <param name="Sample">For <c>words</c>: <c>n</c> or <c>n:seed</c>, keep that many of the matching words, chosen by the seed and not by frequency.</param>
/// <param name="Pair">For <c>words</c>: <c>suffix</c> or <c>prefix</c> reads the pairs of source words that differ only by an affix (a base, and base+X or X+base) instead of the words; <c>--group x</c> (the default) answers per X, <c>--group base</c> per base.</param>
/// <param name="X">
/// For <c>words</c> with <c>--pair</c>: a regular expression the whole differing part must match.
/// </param>
/// <param name="With">
/// For <c>words</c> with <c>--pair</c>: comma-separated literal Xs a base must all take.
/// </param>
/// <param name="MaxX">
/// For <c>words</c> with <c>--pair</c>: the longest X in segments, 1 to 12; default 4.
/// </param>
/// <param name="Segments">
/// For <c>words</c> with <c>--pair</c>: a file of multi-character graphemes; the longest match wins.
/// </param>
/// <param name="SplitHyphens">
/// For <c>words</c> with <c>--pair</c>: split running text at hyphens between letters.
/// </param>
/// <param name="Affected">
/// For <c>guide</c> with <c>--at &lt;proposalId&gt;</c>: list only the sections the Proposal affects (#1282), with <c>edited</c> and <c>via</c>; <c>--vs baseline</c> is the only side it joins.
/// </param>
/// <param name="BudgetMs">
/// For <c>affected</c>: the whole time the set may take, in milliseconds, over the slot wait, both screens and the row read; null takes the project's <c>[parser] affected-budget-ms</c>, then 30 minutes. Past it the set is the whole corpus, labelled <c>screen-unavailable:budget</c> or <c>screen-unavailable:budget-slots</c>.
/// </param>
/// <param name="Scope">For <c>affected</c>: <c>auto</c> (the default) screens only when the last screen cost less than half of parsing the words, <c>affected</c> screens whatever it costs, <c>all</c> never screens and takes every word.</param>
/// <param name="ExpectLoss">For <c>words</c> with <c>--vs</c>: a file of the words meant to lose every reading, read as <c>motif trial --expect-loss</c> reads it.</param>
/// <param name="ExpectChanged">For <c>words</c> with <c>--vs</c>: a file of the words whose readings are meant to change: any change to a word that parsed before except a loss or a second reading.</param>
/// <param name="ExpectGoldDoubled">For <c>words</c> with <c>--vs</c>: a file of word, tab, reason lines for the words meant to gain a second reading, read as <c>motif trial --expect-gold-doubled</c> reads it.</param>
/// <param name="MaxWords">For <c>words</c> and for <c>entries</c> with a word source: maximum number of words to parse (positive whole number or <c>all</c>). Without it a <c>file:</c> list is parsed completely and another source takes <c>[parser] max-words</c>, defaulting to 1000.</param>
/// <param name="NoParse">For <c>words</c>: answer only from saved readings (cached parse indexes and matching Assessments) and never run PanGloss; refuse with <c>query.parse-index-cold</c> if any word is missing.</param>
/// <param name="Dictionary">For <c>words</c>: a TSV or JSONL file of headword meanings read in place for the <c>dictionary-meaning</c> column.</param>
public sealed record SubjectQueryRequest(
    string? ProjectPath,
    string Subject,
    string? At = null,
    string? Where = null,
    string? Select = null,
    string? Group = null,
    string? Having = null,
    int Examples = 0,
    string? Sort = null,
    int? Limit = null,
    string? Cursor = null,
    string? Out = null,
    string? Format = null,
    bool Force = false,
    bool FoldCase = false,
    string? In = null,
    string? Vs = null,
    IReadOnlyList<string>? Twin = null,
    bool NoWait = false,
    string? Sample = null,
    string? Signature = null,
    string? Pair = null,
    string? X = null,
    string? With = null,
    int? MaxX = null,
    string? Segments = null,
    bool SplitHyphens = false,
    bool Affected = false,
    long? BudgetMs = null,
    string? ExpectLoss = null,
    string? ExpectChanged = null,
    string? ExpectGoldDoubled = null,
    string? Scope = null,
    string? MaxWords = null,
    bool NoParse = false,
    string? Dictionary = null);
