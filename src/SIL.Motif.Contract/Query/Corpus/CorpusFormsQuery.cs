using SIL.Motif.Contract.Ids;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Query.Phon;
using SIL.Motif.Contract.Query.Readings;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>Asks a plain corpus which forms satisfy a query expression, with no project (<c>motif query --corpus &lt;words&gt; forms</c>).</summary>
/// <param name="CorpusPath">A TSV word list or a folder of .txt files; null reads the corpus Sources of <paramref name="ProjectPath"/>.</param>
/// <param name="Where">The expression text, <c>phon(C V C V)</c> or any v2 text expression.</param>
/// <param name="GrammarPath">The grammar PanGloss loads to segment words and name natural classes; needed by <c>phon</c> and <c>env</c>, and parsed with by <c>realizes</c>.</param>
/// <param name="FoldCase">Lower-case every form before counting.</param>
/// <param name="Limit">The most rows one page returns; default 100. A cut names the rest in <c>truncated</c> and <c>nextCursor</c>.</param>
/// <param name="Cursor">The <c>nextCursor</c> of the page before; the rows start there, in the same order, with the same filters.</param>
/// <param name="ProjectPath">A FieldWorks project whose lexicon and stored analyses <c>realizes</c> reads, and whose entries name the morphs of a reading; with <paramref name="GrammarPath"/> both sources are used.</param>
/// <param name="GroupBy">One or two comma-separated columns (<c>parse.state</c>, <c>readings</c>, <c>shape</c>, <c>syllables</c>, <c>fold</c>, <c>initial:n</c>, <c>final:n</c>, <c>tokens</c>, <c>form</c>: types and tokens per distinct value.</param>
/// <param name="At">The grammar state the corpus is parsed at: <c>baseline</c>, a Proposal id, <c>draft:&lt;name&gt;</c>, <c>trial:&lt;jobId&gt;</c>, <c>file:&lt;fwdata&gt;</c> or <c>retire:&lt;ids&gt;</c>. A Draft or retire state answers what would change, an estimate; a Proposal with no current Trial copy is read from a scratch build.</param>
/// <param name="Vs">The grammar state to compare with, so the <c>base.</c> columns and <c>change</c> exist: <c>baseline</c>, a Proposal id, <c>trial:&lt;jobId&gt;</c> or <c>file:&lt;fwdata&gt;</c>.</param>
/// <param name="WhatIfRetire">Resolved from an <c>at</c> of <c>retire:</c>; never sent by a person.</param>
/// <param name="Sum"><c>tokens</c>: give <c>totals</c> (types and tokens of every match) even without a grouping; a grouping always carries tokens.</param>
/// <param name="Sample">Keep only this many of the matching words, chosen by <paramref name="Seed"/> and not by frequency; groups and totals still cover every match.</param>
/// <param name="Seed">The seed of the sample; default 0. The same seed over the same matches gives the same words.</param>
/// <param name="WriteWords">A file to write the matching (or sampled) forms to, one per line; every match, not just the first <paramref name="Limit"/>. A relative path resolves against the working directory of the process that runs the command (the server's, over MCP).</param>
/// <param name="WithCounts">Write <c>form&lt;TAB&gt;count</c> lines instead of the form alone.</param>
/// <param name="Force">Overwrite <paramref name="WriteWords"/> when it exists; otherwise that is refused and nothing is written.</param>
/// <param name="BaselineGrammarPath">Resolved from <c>vs</c>: the second grammar whose parse of the corpus is the baseline; the columns <c>vs.parse.state</c>, <c>vs.readings</c>, <c>vs.signature</c> and <c>change</c> compare <paramref name="GrammarPath"/> with it, word by word. Never sent by a person.</param>
/// <param name="Twin">Templates that rewrite each match of the where's <c>form ~</c> regex from its groups; the twin columns describe the results.</param>
/// <param name="Approved">A JSONL file of approved readings in the linguist-oracle format, one <c>{"type": "&lt;word&gt;", "readings": [{"gloss": "...", "key": "...", "class": "correct"}, ...]}</c> line per word, where a reading is approved when its <c>class</c> is <c>correct</c>. An entry with a <c>key</c> (<c>form|msa|inflType</c> joined by <c> + </c>, GUIDs or canonical ids) matches by reading identity regardless of glosses or senses; without <c>key</c>, <c>gloss</c> matches against any sense (including sub-senses) of each morph. The answer then carries an <c>approved</c> comparison with what the grammar produces. Needs <paramref name="GrammarPath"/>.</param>
/// <param name="NoWait">Refuse at once, naming the holder, when another query is building the parse index this one needs, instead of waiting for it.</param>
/// <param name="WhatIfDraft">Resolved from an <c>at</c> of <c>draft:</c>: the Draft of the project (<paramref name="ProjectPath"/>) whose answer reports, over the whole corpus parse and with no Trial, the words whose route runs through the objects its operations change; exact for retirements, candidates (needs parse) for the rest. Never sent by a person.</param>
/// <param name="Format">With <paramref name="Out"/> and no <c>draft:</c> state: <c>jsonl</c> (the default, one JSON row per line) or <c>tsv</c> (a header line, then one row per word with the JSON row's columns; tab, newline, carriage return and backslash in a value are written <c>\t</c>, <c>\n</c>, <c>\r</c> and <c>\\</c>, and a nested value is compact JSON). Both are UTF-8 with the text as written, never <c>\uXXXX</c>.</param>
/// <param name="Out">With an <c>at</c> of <c>draft:</c>, a file to write every affected word to, one <c>outcome&lt;TAB&gt;word&lt;TAB&gt;tokens&lt;TAB&gt;operations</c> line each; <paramref name="Force"/> overwrites it. Resolved like <paramref name="WriteWords"/>.</param>
/// <param name="NoParse">Answer only from saved readings (cached parse indexes and matching Assessments) and never run PanGloss; refuse with <c>query.parse-index-cold</c> if any word is missing.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorpusFormsRequest(string? CorpusPath, string? Where = null,
    [property: JsonIgnore] string? GrammarPath = null,
    bool FoldCase = false, int? Limit = null,
    string? ProjectPath = null, string? GroupBy = null, [property: JsonIgnore] IReadOnlyList<string>? WhatIfRetire = null, string? Sum = null, int? Sample = null,
    long? Seed = null, string? WriteWords = null, bool WithCounts = false, bool Force = false,
    IReadOnlyList<string>? Twin = null, [property: JsonIgnore] string? BaselineGrammarPath = null, string? Approved = null, bool NoWait = false,
    [property: JsonIgnore] string? WhatIfDraft = null, string? Out = null, string? At = null, string? Vs = null, string? Cursor = null, string? Format = null, bool NoParse = false)
{
    /// <summary>The project whose writing system splits a folder's words, when it is not <see cref="ProjectPath"/>.</summary>
    [JsonIgnore]
    public string? SplitAs { get; init; }

    /// <summary>The <c>max-words</c> limit applied by <c>query words</c> (positive whole number or <c>all</c>); null reads <c>[parser] max-words</c> or defaults to 1000.</summary>
    [JsonIgnore]
    public string? MaxWords { get; init; }

    /// <summary>Words explicitly named by the caller (tier (a)); always parsed even when exceeding <see cref="MaxWords"/>.</summary>
    [JsonIgnore]
    public IReadOnlySet<string>? ExplicitWords { get; init; }

    /// <summary>The corpus is a list of words the caller named, so the answer says what it could not show of them.</summary>
    [JsonIgnore]
    public bool NamedList { get; init; }

    /// <summary>Seed for the deterministic random half of tier (e) when <see cref="MaxWords"/> limits the parse.</summary>
    [JsonIgnore]
    public long? MaxWordsSeed { get; init; }

    /// <summary>Words containing the changed form or sound (tier (b)).</summary>
    [JsonIgnore]
    public IReadOnlySet<string>? ChangedMatch { get; init; }

    /// <summary>Direction for tier (b): <c>"unparsed-first"</c> for an added morpheme, or <c>"parsed-first"</c> for a rule or removal.</summary>
    [JsonIgnore]
    public string? ChangeBias { get; init; }

    /// <summary>Words whose screen answer differs between the two compared sides (tier (c)).</summary>
    [JsonIgnore]
    public IReadOnlySet<string>? ScreenDiffers { get; init; }

    /// <summary>Words known to have at least one reading now (used by tier (b) bias).</summary>
    [JsonIgnore]
    public IReadOnlySet<string>? CurrentlyParsed { get; init; }

    /// <summary>
    /// The approved analyses the project already holds, for a caller that has opened it: each word with one key per approved analysis (see <c>ApprovedAnalysisKey</c>),
    /// compared with the readings of the parse as the <c>Approved</c> file is. Never sent by a person: it has no flag and is not in a request's JSON.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? ApprovedAnalyses { get; init; }

    /// <summary>
    /// Parses every word of the corpus even when only an approved comparison reads the parse, for a caller whose other queries share that parse.
    /// Never sent by a person: it has no flag and is not in a request's JSON.
    /// </summary>
    [JsonIgnore]
    public bool ParseAllWords { get; init; }

    /// <summary>Whether <see cref="Vs"/> may be <c>approved:&lt;file&gt;</c>; only the words subject sets it, and it is not in a request's JSON.</summary>
    [JsonIgnore]
    public bool ApprovedVs { get; init; }

    /// <summary>Whether <see cref="Vs"/> may be <c>export:&lt;file&gt;</c> and the rows may be written as an export; only the words subject sets it, and it is not in a request's JSON.</summary>
    [JsonIgnore]
    public bool ExportVs { get; init; }

    /// <summary>Resolved from an <c>export:</c> <see cref="Vs"/>: the words export whose readings are the baseline; never sent by a person.</summary>
    [JsonIgnore]
    public string? BaselineExportPath { get; init; }

    /// <summary>Whether the response carries every row's readings for <c>--format export</c>; only the words subject sets it.</summary>
    [JsonIgnore]
    public bool WithExport { get; init; }

    /// <summary>What <c>--vs</c> identifies each morph by, <c>allomorphs</c> (the default) or <c>morphs</c>; only the words subject sets it, and it is not in a request's JSON.</summary>
    [JsonIgnore]
    public string? Signature { get; init; }

    /// <summary>
    /// Whether the rows must carry the parse at <see cref="At"/> even when the expression and the groups do not touch it, so a selected
    /// <c>parse.state</c>, <c>readings</c> or <c>signatures</c> column is read from the parse index and never left blank. Only the words subject sets it.
    /// </summary>
    [JsonIgnore]
    public bool ReadParse { get; init; }

    /// <summary>Whether each row carries <c>cause</c> and <c>causeDetail</c>; only the words subject sets it, for a selected <c>cause</c> or <c>cause.detail</c>.</summary>
    [JsonIgnore]
    public bool WithCause { get; init; }

    /// <summary>Whether each row carries its <c>morphSeq</c> list; only the words subject sets it, for a selected <c>morphSeq</c>.</summary>
    [JsonIgnore]
    public bool WithMorphSeq { get; init; }

    /// <summary>Whether each row carries its <c>ambiguity</c> signature and <c>ambiguity.ids</c>; only the words subject sets it, for a selected <c>ambiguity</c> or <c>ambiguity.ids</c>.</summary>
    [JsonIgnore]
    public bool WithAmbiguity { get; init; }

    /// <summary>Whether each row carries <c>built</c>; only the words subject sets it, for a selected <c>built</c>.</summary>
    [JsonIgnore]
    public bool WithBuilt { get; init; }

    /// <summary>Whether each row carries <c>partsGloss</c>; only the words subject sets it, for a selected <c>parts-gloss</c>.</summary>
    [JsonIgnore]
    public bool WithPartsGloss { get; init; }

    /// <summary>Whether each row carries <c>wholeEntry</c>; only the words subject sets it, for a selected <c>whole-entry</c>.</summary>
    [JsonIgnore]
    public bool WithWholeEntry { get; init; }

    /// <summary>Whether each row carries <c>stubOnly</c>; only the words subject sets it, for a selected <c>stub-only</c>.</summary>
    [JsonIgnore]
    public bool WithStubOnly { get; init; }

    /// <summary>Whether each row carries <c>dictionaryMeaning</c>; only the words subject sets it, for a selected <c>dictionary-meaning</c>.</summary>
    [JsonIgnore]
    public bool WithDictionaryMeaning { get; init; }

    /// <summary>Optional preloaded whole-entry forms (NFD keys) for tests; null reads from the queried state's lexicon when <c>whole-entry</c> is used.</summary>
    [JsonIgnore]
    public IReadOnlySet<string>? WholeEntries { get; init; }

    /// <summary>Optional lookup for <c>dictionary-meaning</c>, taking the word and the state's lowercase function; set by the words subject when <c>--dictionary</c> is given.</summary>
    [JsonIgnore]
    public Func<string, Func<string, string?>?, string?>? DictionaryLookup { get; init; }

    /// <summary>
    /// The ids of the approved ambiguity patterns that cover a word's readings (#1467), for a caller that has read the Guide; each row then carries them.
    /// Only the words subject sets it, for a selected <c>pattern</c>, and it is not in a request's JSON.
    /// </summary>
    [JsonIgnore]
    public Func<WordReadings, IReadOnlyList<string>>? PatternOf { get; init; }

    /// <summary>Whether each row also carries the readings of its parse at <see cref="At"/> as a <c>parse</c> object; only the words subject sets it, for <c>+parse</c>.</summary>
    [JsonIgnore]
    public bool WithParse { get; init; }

    /// <summary>Whether the response may keep <see cref="CorpusFormsResponse.Rows"/> as a lazy selection rather than materializing an array; only the words subject sets it when streaming <c>--out</c>.</summary>
    [JsonIgnore]
    public bool LazyRows { get; init; }

    /// <summary>Whether the caller pages the rows itself and wants a page after the first; a cut answer then parses no further words.</summary>
    [JsonIgnore]
    public bool LaterPage { get; init; }

    /// <summary>The mark of the first page's parse, from the cursor a caller that pages the rows itself was given.</summary>
    [JsonIgnore]
    public string? PageMark { get; init; }

    /// <summary>Whether this read is one part of a larger one, which checks the mark of the whole.</summary>
    [JsonIgnore]
    public bool InnerRead { get; init; }

    /// <summary>The analysis writing systems <c>+parse</c> gives each sense's glosses in, in the order asked; null asks for the project's default. Only the words subject sets it.</summary>
    [JsonIgnore]
    public IReadOnlyList<string>? GlossWritingSystems { get; init; }

    /// <summary>
    /// The category of every standing word type disposition, keyed by <c>WordTypeKey.Of</c> of the form, for a caller that has read the store; it makes
    /// <c>disposition</c> a column, a <c>where</c> field and a group key. Only the words subject sets it, and it is not in a request's JSON.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string>? Dispositions { get; init; }

    /// <summary>
    /// The Guide sections that cite each word type, keyed by <c>WordTypeKey.Of</c> of the form, for a caller that has read the project's Guide; it makes
    /// <c>guide</c> a column and a <c>where</c> field. Only the words subject sets it, and it is not in a request's JSON.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, IReadOnlyList<GuideRef>>? Guides { get; init; }
}

/// <summary>One word of a corpus that satisfied the query.</summary>
/// <param name="Form">The word.</param>
/// <param name="Tokens">How often it occurs.</param>
/// <param name="ParseState">Its parse state when the list carried one.</param>
/// <param name="Matches">Where each <c>phon</c> or <c>env</c> predicate matched it; null when the query has none.</param>
/// <param name="Realizes">For each <c>realizes</c> predicate the word satisfies, the forms of its variant set the word carries; null when the query has none.</param>
/// <param name="Readings">How many readings the grammar gives the word; null when the query does not read the corpus parse.</param>
/// <param name="Twins">The word rewritten by each <c>--twin</c> template; null when not asked or the regex does not match the word.</param>
/// <param name="Signature">The <c>--at</c> side's reading signatures, sorted and joined by <c> | </c>; given with <c>--vs</c>, whose own side is <c>vs.signature</c>; null otherwise.</param>
/// <param name="Vs">The word's parse under <c>--vs</c> (parseState, readings, signature) and the change from it to the <c>--at</c> parse; null when not asked.</param>
/// <param name="AtForm">With the sides paired by wordform, the word's spelling on the <c>--at</c> side (<c>vs.form</c> is its spelling on the <c>--vs</c> side); null otherwise.</param>
/// <param name="Disposition">The category of the word type's standing disposition; null when it has none or the read did not join the store's.</param>
/// <param name="Guide">The Guide sections that cite the word type; null when none does or the read did not join the Guide.</param>
/// <param name="Cause">With a selected <c>cause</c>: why the word's readings differ, one of <c>ReadingCause.All</c>; null for a word with fewer than two readings.</param>
/// <param name="CauseDetail">With a selected <c>cause.detail</c>: the sub-label of a same-segmentation cause; null otherwise.</param>
/// <param name="MorphSeq">With a selected <c>morphSeq</c>: the distinct morph sequences of the word's readings; null when not asked.</param>
/// <param name="Ambiguity">With a selected <c>ambiguity</c>: the readings' difference signature; null for a word with fewer than two readings or when not asked.</param>
/// <param name="AmbiguityIds">With a selected <c>ambiguity.ids</c>: the identities of each alternative of the signature; null when not asked or there is no difference.</param>
/// <param name="Pattern">With a selected <c>pattern</c>: the ids of the approved ambiguity patterns that cover the word; null when none does or not asked.</param>
/// <param name="Built">With a selected <c>built</c>: derived, compound, or mixed when every reading is built; null otherwise.</param>
/// <param name="PartsGloss">With a selected <c>parts-gloss</c>: span-free gloss sequences of the word's readings; null when not asked.</param>
/// <param name="WholeEntry">With a selected <c>whole-entry</c>: <c>"true"</c> or <c>"false"</c>; null when not asked.</param>
/// <param name="DictionaryMeaning">With a selected <c>dictionary-meaning</c>: the meaning from <c>--dictionary</c>; null when absent or not asked.</param>
/// <param name="StubOnly">With a selected <c>stub-only</c>: <c>"true"</c>, <c>"false"</c>, or null when not parsed or not asked.</param>
/// <param name="Parse">With <c>+parse</c>, the word's parse at <c>--at</c> with every reading; null otherwise. Never in the corpus-forms JSON: the words subject reads it from the row.</param>
public sealed record CorpusFormRow(string Form, long Tokens, string? ParseState = null, IReadOnlyList<QueryMatch>? Matches = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RealizesHit>? Realizes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Readings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TwinCell>? Twins = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Signature = null,
    [property: JsonPropertyName("vs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BaselineCell? Vs = null,
    [property: JsonPropertyName("atForm"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AtForm = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Disposition = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<GuideRef>? Guide = null,
    [property: JsonIgnore] RowParse? Parse = null,
    [property: JsonIgnore] string? Cause = null,
    [property: JsonIgnore] string? CauseDetail = null,
    [property: JsonIgnore] IReadOnlyList<string>? MorphSeq = null,
    [property: JsonIgnore] string? Ambiguity = null,
    [property: JsonIgnore] IReadOnlyList<string>? AmbiguityIds = null,
    [property: JsonIgnore] IReadOnlyList<string>? Pattern = null,
    [property: JsonIgnore] string? Built = null,
    [property: JsonIgnore] IReadOnlyList<string>? PartsGloss = null,
    [property: JsonIgnore] string? WholeEntry = null,
    [property: JsonIgnore] string? DictionaryMeaning = null,
    [property: JsonIgnore] string? StubOnly = null);

/// <summary>What the corpus parse behind a readings query covers, and whether its counts can be trusted.</summary>
/// <param name="Complete">False when a word's parse was capped, timed out or got no answer, or a morph is unknown to the project, so its readings may be fewer than the grammar's.</param>
/// <param name="Types">The word types parsed.</param>
/// <param name="Capped">Words stopped at the parser's work limit.</param>
/// <param name="TimedOut">Words stopped at the word timeout.</param>
/// <param name="Failed">Words the batch gave no answer for.</param>
/// <param name="Unsegmentable">Words the grammar's characters cannot segment; they have no reading and do not make the counts incomplete.</param>
/// <param name="UnknownMsa">Distinct analysis ids in the parse that the project's lexicon does not have (a grammar and project that do not match); they make the counts incomplete.</param>
/// <param name="MorphClasses"><c>project</c> when the project's lexicon named each morph's entry and class, else <c>unavailable</c> and entry ids and classes are absent.</param>
/// <param name="Note">What an incomplete or class-less run means for the answer; null when nothing needs saying.</param>
/// <param name="NotParsed">Words left unparsed by a <c>max-words</c> limit.</param>
/// <param name="MemoryCapped">Words stopped at the parser's memory limit.</param>
/// <param name="CappedAndTimedOut">Words that hit both the work limit and the word timeout.</param>
public sealed record ReadingsReport(bool Complete, int Types, int Capped, int TimedOut, int Failed, int Unsegmentable, int UnknownMsa, string MorphClasses, string? Note, int NotParsed = 0, int MemoryCapped = 0, int CappedAndTimedOut = 0);

/// <summary>One word's loss under <c>--at retire:</c>.</summary>
/// <param name="Word">The word.</param>
/// <param name="Tokens">Its tokens.</param>
/// <param name="Readings">How many readings it has now.</param>
/// <param name="ReadingsVia">How many use the retired morphemes.</param>
/// <param name="ReadingsOther">How many do not.</param>
/// <param name="Lost">Every reading uses them, so the word would lose its parse.</param>
/// <param name="Reduced">Some but not all use them, so the word would keep fewer readings.</param>
/// <param name="MayHaveMore">The word's parse was capped or timed out, so a hidden reading may keep it.</param>
/// <param name="Alternative">For a reduced word, the readings that remain, each as its PanGloss signature or its morph texts joined by +; null otherwise.</param>
public sealed record WhatIfWord(string Word, long Tokens, int Readings, int ReadingsVia, int ReadingsOther, bool Lost, bool Reduced, bool MayHaveMore,
    IReadOnlyList<string>? Alternative = null);

/// <summary>Types and tokens of one class of word.</summary>
/// <param name="Types">Word types.</param>
/// <param name="Tokens">Their tokens.</param>
public sealed record TypesTokens(int Types, long Tokens);

/// <summary>What retiring morphemes would do to the matched words, read from the cached reading sets; an estimate, not a Trial.</summary>
/// <param name="Estimate">Always true: retiring cannot add readings, but a capped parse can hide some; confirm with a Trial.</param>
/// <param name="Exact">Whether PanGloss re-parsed the affected words; false until its <c>batch --retire</c> is used.</param>
/// <param name="Method">How it was computed.</param>
/// <param name="Note">The caution to read with it.</param>
/// <param name="Retire">The morphemes retired.</param>
/// <param name="Complete">Mirrors <see cref="ReadingsReport.Complete"/>.</param>
/// <param name="Affected">Words with a finished parse and at least one reading via the morphemes; capped and failed words are counted apart, so the totals add up.</param>
/// <param name="Lost">Words that would lose every reading.</param>
/// <param name="Reduced">Words that would keep some readings.</param>
/// <param name="Capped">Words whose parse stopped at the work limit or the word timeout and that use the morphemes in a reading shown: not counted in Lost or Reduced, because a hidden reading may keep them.</param>
/// <param name="Failed">Matched words the batch gave no answer for: nothing is known about them.</param>
/// <param name="Words">The affected words, lost first then by tokens; at most the limit.</param>
/// <param name="PerId">With several ids, each id's own counts; a word that several ids affect counts under every one of them, so the rows do not add up to the joint totals. Null with one id.</param>
/// <param name="Shared">With several ids, the words that two or more of them affect; null with one id.</param>
public sealed record WhatIfReport(bool Estimate, bool Exact, string Method, string Note, IReadOnlyList<string> Retire, bool Complete,
    TypesTokens Affected, TypesTokens Lost, TypesTokens Reduced, TypesTokens Capped, TypesTokens Failed, IReadOnlyList<WhatIfWord> Words,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WhatIfId>? PerId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TypesTokens? Shared = null)
{
    /// <summary>What <c>--limit</c> left out of the list; null when it lists every entry.</summary>
    [JsonPropertyName("truncated"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.RowsTruncated? Truncated { get; init; }
}

/// <summary>What retiring one id alone would do, read with the other ids left in place.</summary>
/// <param name="Id">The id as <c>kind:id</c>.</param>
/// <param name="Affected">Words with a finished parse and a reading via this id.</param>
/// <param name="Lost">Words that would lose every reading if only this id were retired.</param>
/// <param name="Reduced">Words that would keep some readings if only this id were retired.</param>
/// <param name="Capped">Capped words that use this id in a reading shown: not counted in Lost or Reduced.</param>
public sealed record WhatIfId(string Id, TypesTokens Affected, TypesTokens Lost, TypesTokens Reduced, TypesTokens Capped);

/// <summary>One value (or pair of values) of the grouped columns with the matching words that carry it.</summary>
/// <param name="Key">The values joined by <c> | </c>; <c>(none)</c> for a word with no value.</param>
/// <param name="Values">One value per grouped column, in order.</param>
/// <param name="Types">Matching word types.</param>
/// <param name="Tokens">Their tokens.</param>
/// <param name="Changes">With <c>--vs</c>: the group's words counted per <c>change.kind</c> (<c>gained</c>, <c>lost</c>, <c>more-readings</c>, <c>unpaired</c> and the rest of <see cref="BaselineSet.Kinds"/>), in that order; a kind no word of the group has is absent, so absent means zero. Null without <c>--vs</c>.</param>
public sealed record ValueGroup(string Key, IReadOnlyList<string> Values, int Types, long Tokens,
    [property: JsonPropertyName("changes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ChangeKindCount>? Changes = null);

/// <summary>The words of one group that have one <c>change.kind</c>.</summary>
/// <param name="Kind">One of <see cref="BaselineSet.Kinds"/>.</param>
/// <param name="Types">Word types of the group with that kind.</param>
/// <param name="Tokens">Their tokens.</param>
public sealed record ChangeKindCount(string Kind, int Types, long Tokens);

/// <summary>The matching words grouped by columns (<c>--group-by parse.state</c>).</summary>
/// <param name="Columns">The grouped columns.</param>
/// <param name="Groups">One group per distinct value, by tokens then key.</param>
public sealed record ValueGroups(IReadOnlyList<string> Columns, IReadOnlyList<ValueGroup> Groups);

/// <summary>The sample <c>--sample</c> kept.</summary>
/// <param name="Count">Words kept.</param>
/// <param name="Seed">The seed.</param>
/// <param name="Of">How many words matched.</param>
public sealed record SampleInfo(int Count, long Seed, int Of);

/// <summary>The file <c>--write-words</c> wrote.</summary>
/// <param name="Path">The file.</param>
/// <param name="Words">Lines written.</param>
/// <param name="WithCounts">Whether each line carries the count.</param>
/// <param name="WholeCorpus">True when no <c>--where</c> or <c>--query-json</c> filtered the words, so the file holds every word type of the corpus.</param>
public sealed record WordsWritten(string Path, int Words, bool WithCounts, bool WholeCorpus = false);

/// <summary>The words of a corpus that satisfy a query, versioned <see cref="SchemaName"/>.</summary>
/// <param name="Schema">The schema name.</param>
/// <param name="Corpus">The corpus and how its forms were segmented; <c>grammar</c> when PanGloss segmented them.</param>
/// <param name="Where">The query as canonical text.</param>
/// <param name="Matched">Every word that satisfied it.</param>
/// <param name="Rows">At most <c>Limit</c> of them, by token count then form.</param>
/// <param name="Phon">What the pattern predicates could not decide, counted; null when the query has none.</param>
/// <param name="Realizes">The variant set each <c>realizes</c> predicate searched for, with its completeness and compiled pattern; null when the query has none.</param>
/// <param name="ReadingsInfo">The corpus parse a readings query read and whether it is complete; null when the query reads no readings.</param>
/// <param name="WhatIf">The <c>--at retire:</c> estimate; null when not asked.</param>
/// <param name="Groups">The <c>--group-by &lt;column&gt;</c> groups over every match; null when not asked.</param>
/// <param name="Totals">Types and tokens of every match; present with <c>--group-by &lt;column&gt;</c> or <c>--sum tokens</c>.</param>
/// <param name="Sample">The <c>--sample</c> that was drawn; null when not asked.</param>
/// <param name="Written">The <c>--write-words</c> file; null when not asked.</param>
/// <param name="BaselineInfo">The corpus parse under <c>--vs</c> and whether it is complete; null when not asked. When it is not complete <c>readingsInfo.complete</c> is false too.</param>
/// <param name="Approved">The <c>--approved</c> comparison of an approved-readings file with the grammar's readings; null when not asked.</param>
/// <param name="WhatIfDraft">The answer for an <c>--at draft:</c> state; null when not asked.</param>
/// <param name="Truncated">Present when <paramref name="Rows"/> stops before the last match: how many rows were left out and the cursor that reads them.</param>
/// <param name="NextCursor">The cursor of the next page of rows; null when this page reaches the last match.</param>
/// <param name="Pairing">With <c>--vs</c>, how the two sides' words were paired and how many words could not be; null without <c>--vs</c>.</param>
/// <param name="States">How each of <c>--at</c> and <c>--vs</c> was read: exact, a Trial copy or a scratch build, and what that costs; null when neither was given.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorpusFormsResponse(string Schema, CorpusSummary Corpus, string? Where, int Matched,
    IReadOnlyList<CorpusFormRow> Rows, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PhonReport? Phon,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RealizesResult>? Realizes = null,
    [property: JsonPropertyName("readingsInfo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReadingsReport? ReadingsInfo = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WhatIfReport? WhatIf = null,
    [property: JsonPropertyName("groups"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ValueGroups? Groups = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TypesTokens? Totals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SampleInfo? Sample = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WordsWritten? Written = null,
    [property: JsonPropertyName("baselineInfo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReadingsReport? BaselineInfo = null,
    [property: JsonPropertyName("approved"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovedReport? Approved = null,
    [property: JsonPropertyName("whatIfDraft"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StructuralWhatIfReport? WhatIfDraft = null,
    [property: JsonPropertyName("states"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CorpusStateNote>? States = null,
    [property: JsonPropertyName("pairing"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorpusPairing? Pairing = null,
    [property: JsonPropertyName("truncated"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SIL.Motif.Contract.Responses.RowsTruncated? Truncated = null,
    [property: JsonPropertyName("nextCursor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null)
{
    /// <summary>The schema name of the JSON form.</summary>
    public const string SchemaName = "motif.query.corpus-forms.v4";

    /// <summary>The file <c>--out</c> wrote: every matched row, one JSON object per line, whatever <c>--limit</c> shows; null when not asked.</summary>
    [JsonPropertyName("rowsWritten"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WordsWritten? RowsWritten { get; init; }

    /// <summary>What a cursor must remember of the parse this answer read; null when it read none.</summary>
    [JsonIgnore]
    public string? PageMark { get; init; }

    /// <summary>The per-word limits the corpus parse ran under; null when the read parsed nothing.</summary>
    [JsonPropertyName("parseLimits"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParseLimitsUsed? ParseLimits { get; init; }

    /// <summary>The <c>max-words</c> budget applied to this read; null when the read parsed nothing.</summary>
    [JsonPropertyName("maxWords"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Assess.MaxWordsReport? MaxWords { get; init; }

    /// <summary>With <see cref="CorpusFormsRequest.WithExport"/>: the readings of every matched word and the digest of the grammar that gave them; never in the JSON.</summary>
    [JsonIgnore]
    public WordsExportBody? Export { get; init; }

    /// <summary>With <see cref="CorpusFormsRequest.WithParse"/>: the writing systems and lexicon file the <c>parse</c> objects were made with, for the answer's header; never in the JSON.</summary>
    [JsonIgnore]
    public ParseInfo? ParseInfo { get; init; }

    /// <summary>With an <c>export:</c> <c>--vs</c>: the header of the export that was compared; never in the JSON.</summary>
    [JsonIgnore]
    public ExportHeader? VsExport { get; init; }

    /// <summary>The per-warning lines of a folder read; never in the JSON (the joined text is in <c>corpus.splitting</c>).</summary>
    [JsonIgnore]
    public IReadOnlyList<string>? SplittingWarnings { get; init; }
}

/// <summary>How the words of <c>--at</c> and <c>--vs</c> were paired for <c>change.kind</c>.</summary>
/// <param name="By"><see cref="PairingKinds.Wordform"/> or <see cref="PairingKinds.Form"/>.</param>
/// <param name="Reason">Why that pairing: what changed between the two sides, or why wordforms could not be read.</param>
/// <param name="Paired">Word types compared; every type when paired by form.</param>
/// <param name="Unpaired">Word types with no wordform on both sides; they are kind <c>unpaired</c>, never gained or lost.</param>
/// <param name="UnpairedTokens">Their tokens.</param>
/// <param name="ViaTransduction">Word types paired through a wordform that holds the form as a recorded transduction source rather than as its main spelling.</param>
public sealed record CorpusPairing(string By, string Reason, int Paired, int Unpaired, long UnpairedTokens, int ViaTransduction = 0);

/// <summary>The two ways <c>--vs</c> pairs the words of its sides.</summary>
public static class PairingKinds
{
    /// <summary>By the wordform object (its guid), because the Proposal changed wordform forms or the default vernacular writing system.</summary>
    public const string Wordform = "wordform";
    /// <summary>By the written form, as the corpus lists it.</summary>
    public const string Form = "form";
}

/// <summary>How one grammar state of a corpus read was obtained.</summary>
/// <param name="Flag"><c>at</c> or <c>vs</c>.</param>
/// <param name="State">The state as given.</param>
/// <param name="Label"><c>exact</c>, <c>trial-copy</c>, <c>scratch</c> or <c>estimate</c>.</param>
/// <param name="Note">What the label means and costs, such as the time its parse index took; null when exact.</param>
public sealed record CorpusStateNote(string Flag, string State, string Label, string? Note);

/// <summary>Evaluates a query expression over the word types of a corpus.</summary>
public static class CorpusFormsQuery
{
    /// <summary>The live parse-state column name.</summary>
    public const string ParseStateColumn = "parse.state";

    /// <summary>The reading-count column name.</summary>
    public const string ReadingsColumn = "readings";

    /// <summary>The legacy reading-signature column name.</summary>
    public const string SignatureColumn = "signature";

    /// <summary>The whole-entry column name.</summary>
    public const string WholeEntryColumn = "whole-entry";

    /// <summary>The dictionary-meaning column name.</summary>
    public const string DictionaryMeaningColumn = "dictionary-meaning";

    /// <summary>Compiles the expression against the corpus columns with no rows, so an unknown column or an operator the column cannot take is refused before any word is parsed.</summary>
    public static void CheckExpression(QueryExpr where) => QueryExprCompiler.CompileTri(where, Spec, (_, _) => Tri.Unknown);

    private static readonly QuerySpec Spec = new(
        column => Subjects.ReadSubjects.Words.FindByEngineName(column) is { CanFilter: true }
            || column is SignatureColumn or "vs.signature"
            || OnlyViaLowering.IsColumn(column)
            || MorphSeqLowering.IsColumn(column),
        column => Subjects.ReadSubjects.Words.FindByEngineName(column)?.Kind == Subjects.SubjectColumnKind.Multi,
        IsNumeric);

    /// <summary>Whether a name is a numeric column of a corpus word.</summary>
    public static bool IsNumeric(string column) =>
        Subjects.ReadSubjects.Words.FindByEngineName(column)?.Kind == Subjects.SubjectColumnKind.Number;

    /// <summary>Whether a name is a column a corpus <c>--where</c> reads.</summary>
    public static bool IsWhereColumn(string column) => Spec.IsColumn(column);

    /// <summary>Whether a name is a column a corpus word has, so it can be grouped by.</summary>
    public static bool IsGroupColumn(string column) =>
        Subjects.ReadSubjects.Words.FindByEngineName(column) is { CanGroup: true }
        || column is SignatureColumn or "vs.signature";

    /// <summary>The value a group key shows for a word with no value in the column.</summary>
    public const string NoValue = "(none)";

    /// <summary>Counts the types and tokens of the rows per distinct value of the columns; groups run by tokens then key. <paramref name="keepReading"/> narrows the readings the <c>morph-seq</c> column lists to those a <c>seq</c> or <c>morph</c> test of the <c>--where</c> keeps.</summary>
    public static ValueGroups Group(CorpusWordList corpus, IReadOnlyList<CorpusFormRow> rows, IReadOnlyList<string> columns, IReadingSource? readings = null, TwinSet? twins = null, BaselineCells? baseline = null, Func<WordReading, bool>? keepReading = null, Func<string, bool>? isWholeEntry = null, Func<string, string?>? dictionaryLookup = null)
    {
        var counts = new Dictionary<string, (string[] Values, int Types, long Tokens)>(StringComparer.Ordinal);
        var kinds = new Dictionary<string, Dictionary<string, (int Types, long Tokens)>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!corpus.TryGet(row.Form, out var word)) continue;
            var view = corpus.Row(word);
            // A column with several values per word (morphSeq) puts the word in one group per value.
            var choices = columns.Select(column => Choices(row, view, readings, column, twins, baseline, keepReading, isWholeEntry, dictionaryLookup)).ToList();
            foreach (var values in choices.Aggregate<IReadOnlyList<string>, IEnumerable<string[]>>([[]], (tails, options) => tails.SelectMany(tail => options.Select(option => (string[])[.. tail, option]))))
            {
                var key = string.Join(" | ", values);
                counts[key] = counts.TryGetValue(key, out var seen) ? (seen.Values, seen.Types + 1, seen.Tokens + row.Tokens) : (values, 1, row.Tokens);
                if (baseline?.Cell(row.Form) is not { } cell) continue;
                if (!kinds.TryGetValue(key, out var perKind)) kinds[key] = perKind = new Dictionary<string, (int, long)>(StringComparer.Ordinal);
                perKind[cell.ChangeKind] = perKind.TryGetValue(cell.ChangeKind, out var had) ? (had.Types + 1, had.Tokens + row.Tokens) : (1, row.Tokens);
            }
        }
        return new ValueGroups(columns, [.. counts.OrderByDescending(pair => pair.Value.Tokens).ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new ValueGroup(pair.Key, pair.Value.Values, pair.Value.Types, pair.Value.Tokens,
                baseline is null ? null : [.. BaselineSet.Kinds.Where(kind => kinds.GetValueOrDefault(pair.Key)?.ContainsKey(kind) == true)
                    .Select(kind => new ChangeKindCount(kind, kinds[pair.Key][kind].Types, kinds[pair.Key][kind].Tokens))]))]);
    }

    /// <summary>Keeps <paramref name="count"/> of the rows, the ones whose hash with the seed is smallest, so the choice ignores frequency and order; returned by tokens then form.</summary>
    public static IReadOnlyList<CorpusFormRow> Sample(IReadOnlyList<CorpusFormRow> rows, int count, long seed)
    {
        // Rank by position so a lazy selection builds only the rows it keeps.
        var chosen = Enumerable.Range(0, rows.Count).Select(at => (At: at, Form: rows is CorpusFormSelection selection ? selection.FormAt(at) : rows[at].Form))
            .Select(pair => (pair.At, pair.Form, Hash: SampleHash(seed, pair.Form)))
            .OrderBy(pair => pair.Hash).ThenBy(pair => pair.Form, StringComparer.Ordinal).Take(count).Select(pair => rows[pair.At]);
        return [.. chosen.OrderByDescending(row => row.Tokens).ThenBy(row => row.Form, StringComparer.Ordinal)];
    }

    private static ulong SampleHash(long seed, string form)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0" + form));
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes);
    }

    // The group keys one word has in a column: each value of a multi-valued one, else the joined values.
    private static IReadOnlyList<string> Choices(CorpusFormRow row, CorpusRow view, IReadingSource? readings, string column, TwinSet? twins, BaselineCells? baseline, Func<WordReading, bool>? keepReading, Func<string, bool>? isWholeEntry, Func<string, string?>? dictionaryLookup)
    {
        IReadOnlyList<string> found = column == ReadingColumns.Realizes
            ? [.. (row.Realizes ?? []).Select(hit => hit.Morpheme).Distinct(StringComparer.Ordinal)]
            : Values(view, readings, column, twins, baseline, keepReading, isWholeEntry, dictionaryLookup);
        if (found.Count == 0) return [NoValue];
        return ReadingColumns.IsMulti(column) ? found : [string.Join(",", found)];
    }

    private static IReadOnlyList<string> Values(CorpusRow row, IReadingSource? readings, string column, TwinSet? twins, BaselineCells? baseline, Func<WordReading, bool>? keepReading, Func<string, bool>? isWholeEntry, Func<string, string?>? dictionaryLookup)
    {
        if (column == WholeEntryColumn) return isWholeEntry is null ? [] : [isWholeEntry(row.Word.Form) ? "true" : "false"];
        if (column == DictionaryMeaningColumn) return dictionaryLookup?.Invoke(row.Word.Form) is { } meaning ? [meaning] : [];
        if (baseline is not null && BaselineSet.IsColumn(column)) return baseline.Value(row.Word.Form, column);
        if (twins is not null && TwinSet.IsColumn(column)) return twins.Value(row.Word.Form, column);
        if (readings is null) return row.Get(column);
        var word = readings.Get(row.Word.Form);
        if (column == ReadingsColumn) return word is null || word.State == ReadingStates.NotParsed ? [] : [word.Readings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)];
        if (column == SignatureColumn) return word is null || word.State == ReadingStates.NotParsed ? [] : [BaselineSet.SignatureText(word)];
        if (ReadingColumns.IsColumn(column)) return ReadingColumns.Values(word, column, keepReading);
        // A word with no parse entry is counted failed by the readings report, so it groups there.
        if (column == ParseStateColumn) return [word?.State ?? ReadingStates.Failed];
        return row.Get(column);
    }

    /// <summary>Runs the expression; the matches and the undecided words come back from <paramref name="phon"/>.</summary>
    /// <returns>Every matching word, by token count then form. Only the ordered word types are kept (references into the corpus); a <see cref="CorpusFormRow"/> is built when it is read, so a caller that streams a file or pages holds one row at a time.</returns>
    public static CorpusFormSelection Run(CorpusWordList corpus, QueryExpr? where, PhonSession? phon, IReadingSource? readings = null, ReadingTests? tests = null, TwinSet? twins = null, BaselineCells? baseline = null, bool withParse = false, bool withCause = false, bool withMorphSeq = false, bool withAmbiguity = false,
        bool withBuilt = false, bool withPartsGloss = false, bool withWholeEntry = false, bool withDictionaryMeaning = false,
        Func<string, bool>? isWholeEntry = null, Func<string, string?>? dictionaryLookup = null, bool withStubOnly = false)
    {
        ArgumentNullException.ThrowIfNull(corpus);
        // Ids: the engine keeps each match's form, not its row view.
        var record = new QueryRecord(QuerySources.Forms, [], [], Examples: 0, Ids: true, Filter: where);
        var rows = corpus.Words.Select(word => (IQueryRowView)new CorpusView(corpus.Row(word), readings, tests, twins, baseline, isWholeEntry, dictionaryLookup));
        var outcome = QueryEngine.Execute(record, rows, Spec, phon: phon);
        var entries = new List<CorpusEntry>(outcome.Ids.Count);
        foreach (var form in outcome.Ids) if (corpus.TryGet(form, out var word)) entries.Add(word);
        entries.Sort((left, right) => left.Tokens != right.Tokens ? right.Tokens.CompareTo(left.Tokens) : string.CompareOrdinal(left.Form, right.Form));
        return new CorpusFormSelection(entries, (word, includeParse) =>
        {
            var wordReadings = readings?.Get(word.Form);
            return new CorpusFormRow(word.Form, word.Tokens, readings is null ? word.ParseState : wordReadings?.State ?? "absent",
                phon is { Ran: true } ? phon.MatchesFor(word.Form) : null, Readings: wordReadings is null || wordReadings.State == ReadingStates.NotParsed ? null : wordReadings.Readings.Count, Twins: twins?.Cells(word.Form),
                Signature: baseline is not null && wordReadings is { } at && at.State != ReadingStates.NotParsed ? BaselineSet.SignatureText(at) : null, Vs: baseline?.Cell(word.Form), AtForm: baseline?.AtForm(word.Form), Disposition: word.Disposition, Guide: word.Guide,
                Parse: withParse && includeParse ? RowParse.Of(word.Form, wordReadings) : null,
                Cause: withCause ? ReadingColumns.Values(wordReadings, ReadingColumns.Cause) is [var cause] ? cause : null : null,
                CauseDetail: withCause ? ReadingColumns.Values(wordReadings, ReadingColumns.CauseDetail) is [var detail] ? detail : null : null,
                MorphSeq: withMorphSeq && readings is not null ? ReadingColumns.ShownSequences(wordReadings) : null,
                Ambiguity: withAmbiguity ? ReadingColumns.Values(wordReadings, ReadingColumns.Ambiguity) is [var signature] ? signature : null : null,
                AmbiguityIds: withAmbiguity && ReadingColumns.Values(wordReadings, ReadingColumns.AmbiguityIds) is { Count: > 0 } ids ? ids : null,
                Built: withBuilt ? BuiltReadings.Classify(wordReadings) : null,
                PartsGloss: withPartsGloss && readings is not null ? BuiltReadings.PartsGlosses(wordReadings) : null,
                WholeEntry: withWholeEntry && isWholeEntry is not null ? (isWholeEntry(word.Form) ? "true" : "false") : null,
                DictionaryMeaning: withDictionaryMeaning && dictionaryLookup is not null ? dictionaryLookup(word.Form) : null,
                StubOnly: withStubOnly ? (StubReadings.Classify(wordReadings) is { } stubOnly ? (stubOnly ? "true" : "false") : null) : null);
        });
    }

    private sealed class CorpusView(CorpusRow row, IReadingSource? readings, ReadingTests? tests, TwinSet? twins, BaselineCells? baseline,
        Func<string, bool>? isWholeEntry, Func<string, string?>? dictionaryLookup) : IQueryRowView
    {
        public CorpusRow Row { get; } = row;
        public string Id => Row.Word.Form;
        public string SortKey => Row.Word.Form;
        public long? Tokens => Row.Word.Tokens;
        public IReadOnlyList<string> Get(string column)
        {
            if (column == WholeEntryColumn) return isWholeEntry is null ? [] : [isWholeEntry(Row.Word.Form) ? "true" : "false"];
            if (column == DictionaryMeaningColumn) return dictionaryLookup?.Invoke(Row.Word.Form) is { } meaning ? [meaning] : [];
            if (twins is not null && TwinSet.IsColumn(column)) return twins.Value(Row.Word.Form, column);
            if (baseline is not null && BaselineSet.IsColumn(column)) return baseline.Value(Row.Word.Form, column);
            if (readings is null) return Row.Get(column);
            var word = readings.Get(Row.Word.Form);
            if (column == ReadingsColumn) return word is null || word.State == ReadingStates.NotParsed ? [] : [word.Readings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)];
            if (column == SignatureColumn) return word is null || word.State == ReadingStates.NotParsed ? [] : [BaselineSet.SignatureText(word)];
            if (column == ParseStateColumn) return word is null ? Row.Get(column) : [word.State];
            if (ReadingColumns.IsColumn(column)) return ReadingColumns.Values(word, column);
            if (OnlyViaLowering.TryTarget(column, out var target))
                return word is not null && ViaCount.Of(word, [target]).OnlyVia ? ["only"] : [];
            if (MorphSeqLowering.IsColumn(column))
                return word is not null && tests is not null && tests.Word(column, word) ? ["yes"] : [];
            return Row.Get(column);
        }
    }
}
