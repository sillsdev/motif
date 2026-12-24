using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string QueryInvalid = "query.invalid";
    /// <summary>
    /// A page of <c>query words --pair</c> groups is larger than a reply may be; narrow it or write it with
    /// <c>--out</c>.
    /// </summary>
    public const string WordsPairsOverBudget = "words.pairs-over-budget";
    /// <summary>A Text a query reads, named by <c>--in texts:&lt;guids&gt;</c> or by the default Selection, is not a Text of the project.</summary>
    public const string QueryTextNotFound = "query.text-not-found";
    /// <summary>The requested grouping exceeds the bounded result size.</summary>
    public const string QueryTooManyGroups = "query.too-many-groups";
    /// <summary>The query asks about a value the Trial facts did not measure.</summary>
    public const string QueryNotMeasured = "query.not-measured";
    /// <summary>A scorer was asked to count in a unit its hits or exceptions are not in.</summary>
    public const string QueryMixedUnits = "query.mixed-units";
    /// <summary>A query's op does not fit the type of the column it names, such as a numeric comparison on text.</summary>
    public const string QueryOpTypeMismatch = "query.op-type-mismatch";
    /// <summary>A query uses a kind the schema reserves for a later release, or a realizes tier that is not built yet.</summary>
    public const string QueryNotYetAvailable = "query.not-yet-available";
    /// <summary><c>not realizes(...)</c> was asked over a variant set that is not complete, so the absence it would claim is not proven.</summary>
    public const string QueryRealizesNegationIncomplete = "query.realizes-negation-incomplete";
    /// <summary><c>realizes(M, attested)</c> found no stored analysis that uses the morpheme to read its forms from.</summary>
    public const string QueryRealizesNoParses = "query.realizes-no-parses";
    /// <summary><c>--vs</c> names the same grammar file as <c>--at</c>, so nothing could change.</summary>
    public const string QueryBaselineSameGrammar = "query.baseline-same-grammar";
    /// <summary><c>--twin</c> was given with no <c>form ~</c> or <c>form matches</c> regex to rewrite the matches of.</summary>
    public const string QueryTwinNeedsRegex = "query.twin-needs-regex";
    /// <summary><c>--twin</c> was given with several distinct <c>form ~</c> patterns, or one under <c>or</c>, so the rewrite has no single regex.</summary>
    public const string QueryTwinRegexAmbiguous = "query.twin-regex-ambiguous";
    /// <summary>A pattern written decomposed cannot be composed to NFC without changing what it matches (a class or range holding a letter and its mark).</summary>
    public const string QueryPatternNotNormalizable = "query.pattern-not-normalizable";
    /// <summary>A <c>--twin</c> template names a group its regex does not have, or is malformed.</summary>
    public const string QueryTwinGroupUnknown = "query.twin-group-unknown";
    /// <summary><c>realizes(M, attested)</c> was given an id that no morph of the parse and no entry of the project carries.</summary>
    public const string QueryRealizesIdUnknown = "query.realizes-id-unknown";
    /// <summary><c>realizes(M, attested)</c> could not build the parse index of the corpus: <c>pangloss batch</c> failed or its analyses file is malformed.</summary>
    public const string QueryRealizesIndexFailed = "query.realizes-index-failed";
    /// <summary><c>realizes</c> ran with no project to resolve the morpheme in; corpus mode names one with <c>--project</c>.</summary>
    public const string QueryRealizesNeedsProject = "query.realizes-needs-project";
    /// <summary>A readings query (<c>readings</c>, <c>only-via</c>, <c>--at retire:</c>) ran with no grammar to parse the corpus with.</summary>
    public const string QueryReadingsNeedsGrammar = "query.readings-needs-grammar";
    /// <summary>A readings query named an entry, and only a project's lexicon says which entry owns a morph's analysis.</summary>
    public const string QueryReadingsNeedsProject = "query.readings-needs-project";
    /// <summary><c>only-via</c> or <c>--at retire:</c> named an id that no morph of the corpus parse and no entry, analysis or allomorph of the project carries, so it would silently match nothing.</summary>
    public const string QueryRetireIdUnknown = "query.retire-id-unknown";
    /// <summary><c>--at draft:</c> named a Draft or Proposal the project's store does not hold, or the store could not be read.</summary>
    public const string QueryDraftUnreadable = "query.what-if-draft-unreadable";
    /// <summary><c>--at draft:</c> met an operation (a derivational affix's category or class retarget, or a reparent, category or class retarget whose project structure it cannot read) that the stored corpus parse cannot cost soundly. The operation is refused in its row and a Trial parse answers it.</summary>
    public const string QueryDraftOperationNeedsTrial = "query.what-if-draft-operation-needs-trial";
    /// <summary><c>realizes(M, possible)</c> or <c>generated</c> needs PanGloss to answer the effects or generate call and it could not.</summary>
    public const string QueryRealizesGrammarUnavailable = "query.realizes-grammar-unavailable";
    /// <summary><c>realizes(M, possible)</c> or <c>generated</c> asks PanGloss about one morpheme, so it needs the entry and analysis ids, not one id or a bare form.</summary>
    public const string QueryRealizesNeedsIdentity = "query.realizes-needs-identity";
    /// <summary>A motif.query.v2 document or text expression is malformed or names an unsupported version.</summary>
    public const string QueryDocumentInvalid = "query.document-invalid";
    public const string QueryNoTrialRows = "query.no-trial-rows";
    /// <summary>A Trial's before side is a Baseline that is no longer the current one, so <c>--vs baseline</c> would name another grammar.</summary>
    public const string QueryTrialBaselineMoved = "query.trial-baseline-moved";
    /// <summary>A <c>--format</c> that only one subject writes was asked of another subject or source.</summary>
    public const string QueryFormatSubject = "query.format-subject";
    /// <summary>The Baseline or the Proposal's grammar a query was asked to read at is not available.</summary>
    public const string QueryStateUnavailable = "query.state-unavailable";
    /// <summary>An <c>--at</c> or <c>--vs</c> value is not a grammar state this read takes, such as a morph position.</summary>
    public const string QueryStateInvalid = "query.state-invalid";
    /// <summary>A corpus word list or segment file named by a corpus query cannot be read or is malformed.</summary>
    public const string QueryCorpusUnreadable = "query.corpus-unreadable";
    /// <summary>A Guide block asked for a parse index that is not built; a render never builds one, so the block says which command does.</summary>
    public const string QueryParseIndexCold = "query.parse-index-cold";
    /// <summary>Another query holds the build of the parse index this query needs and is stuck, or <c>--no-wait</c> was given; the message names the holder.</summary>
    public const string QueryParseIndexBusy = "query.parse-index-busy";
    /// <summary>A corpus query option is out of range or its pattern is not a valid regular expression.</summary>
    public const string QueryCorpusInvalid = "query.corpus-invalid";
    /// <summary><c>--at trial:&lt;job&gt;</c> names no Trial job of the project, so there are no frozen limits to read under.</summary>
    public const string QueryTrialNotFound = "query.trial-not-found";
    /// <summary><c>--write-words</c> names a file that exists and <c>--force</c> was not given; nothing was written.</summary>
    public const string QueryWriteWordsExists = "query.write-words-exists";
    /// <summary><c>not morph(...)</c> or <c>not seq(...)</c> was asked over a corpus parse that is not complete, so the absence it would claim is not proven.</summary>
    public const string QuerySeqNegationIncomplete = "query.seq-negation-incomplete";
    /// <summary>An item of <c>morph(...)</c> or <c>seq(...)</c> matches no morph of the corpus parse, so the query would silently answer nothing.</summary>
    public const string QuerySeqItemUnknown = "query.seq-item-unknown";
    /// <summary><c>root.class:</c> names a part of speech the project does not have; the refusal lists the near names.</summary>
    public const string QueryRootClassUnknown = "query.root-class-unknown";
    /// <summary><c>root.class:</c> names one category and abbreviates another, so it does not say which is meant; the refusal names both.</summary>
    public const string QueryRootClassAmbiguous = "query.root-class-ambiguous";
    /// <summary>A <c>phon</c> or <c>env</c> predicate ran with no grammar to segment words and name natural classes; corpus mode needs <c>--at</c>.</summary>
    public const string QueryPhonNeedsGrammar = "query.phon-needs-grammar";
    /// <summary>The installed PanGloss does not declare the <c>match</c> serve op, so <c>phon</c> and <c>env</c> cannot run.</summary>
    public const string QueryPhonUnavailable = "query.phon-unavailable";
    /// <summary>PanGloss refused a <c>phon</c> or <c>env</c> pattern with a typed reason: a parse error, an unknown class or feature, or a construct it does not yet support.</summary>
    public const string QueryPhonPatternRefused = "query.phon-pattern-refused";
    /// <summary>The resident PanGloss failed, timed out or sent a reply Motif cannot read while matching a <c>phon</c> or <c>env</c> pattern.</summary>
    public const string QueryPhonFailed = "query.phon-failed";
    /// <summary>An <c>--approved</c> file cannot be read, or one of its lines is not a word with approved readings; the refusal names the line.</summary>
    public const string QueryApprovedInvalid = "query.approved-invalid";
    /// <summary>A <c>--vs export:</c> file cannot be read as a words export, or lacks what the comparison needs; the refusal names what is missing and the build that wrote it.</summary>
    public const string QueryExportUnreadable = "query.export-unreadable";
    /// <summary>A <c>--vs export:</c> file is of a layout version this build does not read; the refusal names the build that wrote it.</summary>
    public const string QueryExportVersion = "query.export-version";
    /// <summary>A words export is asked of a grammar the parser could read only in part; the refusal names what could not be read.</summary>
    public const string QueryExportGrammarPartial = "query.export-grammar-partial";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsQuery() =>
    [
        Spec(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryTextNotFound, FailureReason.InvalidArgument,
            Command("texts list", Caller("project"))),
        Spec(RefusalCodes.QueryTooManyGroups, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryNotMeasured, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryOpTypeMismatch, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryNotYetAvailable, FailureReason.Refused),
        Spec(RefusalCodes.QueryRealizesNegationIncomplete, FailureReason.Refused),
        Spec(RefusalCodes.QueryRealizesNoParses, FailureReason.Refused),
        Spec(RefusalCodes.WordsPairsOverBudget, FailureReason.Refused),
        Spec(RefusalCodes.QueryRealizesIdUnknown, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryBaselineSameGrammar, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryTwinNeedsRegex, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryPatternNotNormalizable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryTwinGroupUnknown, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryTwinRegexAmbiguous, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryRealizesIndexFailed, FailureReason.Refused),
        Spec(RefusalCodes.QueryRealizesNeedsProject, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryReadingsNeedsGrammar, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryReadingsNeedsProject, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryRetireIdUnknown, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryRealizesGrammarUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.QueryRealizesNeedsIdentity, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryDocumentInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryMixedUnits, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryNoTrialRows, FailureReason.NotFound),
        Spec(RefusalCodes.QueryTrialBaselineMoved, FailureReason.Refused),
        Spec(RefusalCodes.QueryFormatSubject, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryStateUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.QueryStateInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryCorpusUnreadable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryParseIndexCold, FailureReason.Refused),
        Spec(RefusalCodes.QueryTrialNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.QueryParseIndexBusy, FailureReason.Refused),
        Spec(RefusalCodes.QueryDraftUnreadable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryDraftOperationNeedsTrial, FailureReason.Refused),
        Spec(RefusalCodes.QueryWriteWordsExists, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryApprovedInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryExportUnreadable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryExportVersion, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryExportGrammarPartial, FailureReason.Refused),
        Spec(RefusalCodes.QuerySeqNegationIncomplete, FailureReason.Refused),
        Spec(RefusalCodes.QuerySeqItemUnknown, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryRootClassUnknown, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryRootClassAmbiguous, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryPhonNeedsGrammar, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryPhonUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.QueryPhonPatternRefused, FailureReason.InvalidArgument),
        Spec(RefusalCodes.QueryPhonFailed, FailureReason.Refused),
    ];
}
