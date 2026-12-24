namespace SIL.Motif.Contract.Responses;

/// <summary>A count of word types and the token weight they carry.</summary>
/// <param name="Types">How many word types.</param>
/// <param name="Tokens">The summed token weight of those types.</param>
public sealed record CoverageTally(long Types, long Tokens);

/// <summary>A tally split by whether the live parse proves it or the ledger's prior state is carried unproved.</summary>
/// <param name="Current">Types measured from the parse of the live grammar.</param>
/// <param name="Stale">Types whose ledger state is carried because the parse could not measure them.</param>
public sealed record CoverageCurrentStale(CoverageTally Current, CoverageTally Stale);

/// <summary>What pins the measurement: change any of these and the numbers are not comparable.</summary>
/// <param name="LedgerRevision">The grammar revision the ledger and sidecar record: the ledger's own pin, not the revision measured (that is <see cref="CoverageMeasured.GrammarRevision"/>).</param>
/// <param name="LedgerSha256">The digest of the ledger file as read.</param>
/// <param name="FrequencySha256">The digest of the frequency list as read.</param>
/// <param name="TokenizerId">The tokenizer the frequency list was made with.</param>
public sealed record CoverageStamp(string LedgerRevision, string LedgerSha256, string FrequencySha256, string TokenizerId);

/// <summary>The live parse the states were measured from.</summary>
/// <param name="GrammarRevision">The digest of the live grammar the parse was made at; the Correct and Stable tests are held to it too.</param>
/// <param name="IndexBuilt">True when this call built the parse index, false when it loaded a stored one.</param>
/// <param name="IndexSeconds">Seconds this call spent getting the index; a cold build takes minutes, so warm it first (<c>query words --at baseline</c>) when a caller has a short timeout.</param>
/// <param name="WordsInIndex">How many corpus word forms the parse index holds.</param>
/// <param name="WordsStopped">Words that stopped at a work limit or timeout with no analysis; each is Open (parse-stopped), so a reader sees how uncertain the Open count is.</param>
/// <param name="WordsFailed">Words the batch never answered, an infrastructure miss; each is in the <c>failed</c> state, never Open. A later call parses them again.</param>
/// <param name="TypesNotParsed">Ledger types the parse index has no word for; their state is the ledger's, stale.</param>
/// <param name="ReadingTypesSetAside">Types whose parsed Readings were set aside, so their Readings are unmeasured rather than Lost: no expected Reading of any type matched a produced one, which means the ledger names Readings in a format the parse does not write. Zero when the Readings were compared.</param>
public sealed record CoverageMeasured(string GrammarRevision, bool IndexBuilt, double IndexSeconds, long WordsInIndex, long WordsStopped, long WordsFailed, long TypesNotParsed, long ReadingTypesSetAside);

/// <summary>One of the three Done tests.</summary>
/// <param name="Verdict"><c>pass</c>, <c>fail</c> or <c>unmeasured</c>.</param>
/// <param name="Reasons">Why it did not pass, as stable kebab-case names such as <c>recurring-open-current</c>; empty on a pass.</param>
/// <param name="Counts">The counts the verdict rests on, by camelCase name.</param>
public sealed record CoverageDoneTest(string Verdict, IReadOnlyList<string> Reasons, IReadOnlyDictionary<string, long> Counts);

/// <summary>The Done verdict and the three tests it is the conjunction of.</summary>
/// <param name="Verdict"><c>fail</c> when any test fails, <c>pass</c> when all pass, otherwise <c>unmeasured</c>.</param>
/// <param name="Accounted">Every recurring word type is accounted for: no recurring type is Open.</param>
/// <param name="Correct">A frozen audit sample shows the analyses are right.</param>
/// <param name="Stable">A protected set of readings is still produced.</param>
public sealed record CoverageDone(string Verdict, CoverageDoneTest Accounted, CoverageDoneTest Correct, CoverageDoneTest Stable);

/// <summary>The word types in each state, each split into current and stale. <c>failed</c> holds the types whose word the batch never answered: not measured, and not Open.</summary>
public sealed record CoverageByState(
    CoverageCurrentStale Expected, CoverageCurrentStale Unverified, CoverageCurrentStale Disposition,
    CoverageCurrentStale Open, CoverageCurrentStale Lost, CoverageCurrentStale Failed);

/// <summary>The Open types of one mechanism, the ledger row's class.</summary>
/// <param name="Types">Open types of this mechanism.</param>
/// <param name="Current">Of those, measured Open from the live parse.</param>
/// <param name="Stale">Of those, carried from the ledger because the parse could not measure them.</param>
public sealed record CoverageMechanismCount(long Types, long Current, long Stale);

/// <summary>One recurring Open word type.</summary>
/// <param name="Word">The word type key.</param>
/// <param name="Weight">Its token weight.</param>
/// <param name="Mechanism">The mechanism, or <c>unclassified</c>.</param>
/// <param name="Stale">Whether the Open state is carried from the ledger rather than measured from the live parse.</param>
public sealed record CoverageRankedOpen(string Word, long Weight, string Mechanism, bool Stale);

/// <summary>What is still Open.</summary>
/// <param name="Recurring">Open types seen at least twice.</param>
/// <param name="Singletons">Open types seen once.</param>
/// <param name="ByMechanism">Open types of the heaviest mechanisms by type count, keyed by name, at most 10; the rest are summed in <paramref name="OtherMechanisms"/>.</param>
/// <param name="Ranked">The recurring Open types by weight, heaviest first, cut to the request's limit, or, when no limit was given, to as many as fit the read budget.</param>
/// <param name="RankedTotal">How many recurring Open types there are before the cut.</param>
/// <param name="MechanismTotal">How many distinct mechanisms the Open types have before the cap on <paramref name="ByMechanism"/>.</param>
/// <param name="OtherMechanisms">The summed counts of the mechanisms beyond the cap; null when none were cut.</param>
/// <param name="RankedOmitted">How many recurring Open types the answer left out of <paramref name="Ranked"/> to fit; null when none were.</param>
/// <param name="NextStep">How to read the rest: a larger <c>--limit</c>, or <c>--out</c>; null when nothing was left out.</param>
public sealed record CoverageOpen(
    CoverageTally Recurring, CoverageTally Singletons, IReadOnlyDictionary<string, CoverageMechanismCount> ByMechanism,
    IReadOnlyList<CoverageRankedOpen> Ranked, int RankedTotal, int MechanismTotal, CoverageMechanismCount? OtherMechanisms,
    int? RankedOmitted = null, string? NextStep = null);

/// <summary>A share of a named denominator, once by word types and once by running words; each is null when its denominator is zero, never 0.</summary>
/// <param name="Types">The share of types, from 0 to 1.</param>
/// <param name="Tokens">The share of running words (token weight), from 0 to 1.</param>
public sealed record CoverageShare(double? Types, double? Tokens);

/// <summary>The parsed types of one group by how many distinct analyses (form, analysis and inflection type ids in surface order) the live parse gave each; each analysis is one Reading before it is resolved against the project.</summary>
/// <param name="Parsed">Types the live parse analysed; the denominator of <paramref name="AmbiguousShare"/>. It is the sum of the next three.</param>
/// <param name="Ambiguous">Parsed types with 2 or more Readings. Certain even when a search stopped, because the Readings found are real.</param>
/// <param name="Single">Parsed types with exactly 1 Reading, every search for the type finished.</param>
/// <param name="ReadingsUnmeasured">Parsed types whose Reading count is unknown: a search for the type stopped at a limit or timeout with at most 1 Reading found, or the Readings were not read. They are in no other count, so <paramref name="AmbiguousShare"/> is a lower bound while this is above zero.</param>
/// <param name="AmbiguousShare"><paramref name="Ambiguous"/> over <paramref name="Parsed"/>.</param>
public sealed record CoverageAmbiguityCount(CoverageTally Parsed, CoverageTally Ambiguous, CoverageTally Single, CoverageTally ReadingsUnmeasured, CoverageShare AmbiguousShare);

/// <summary>How ambiguous the live parse is: the types and running words whose parse has 2 or more Readings.</summary>
/// <param name="GrammarRevision">The digest of the live grammar the parse was made at; the same as <see cref="CoverageMeasured.GrammarRevision"/>, repeated so the numbers carry their revision when copied alone.</param>
/// <param name="Denominator">Names what <see cref="CoverageAmbiguityCount.Parsed"/> counts: always <c>types the live parse analysed</c>. Types the parse did not analyse (stopped, failed, not in the index) are in <see cref="CoverageMeasured"/>, not here, and are not counted as single.</param>
/// <param name="All">Every parsed type.</param>
/// <param name="Expected">Parsed types in the Expected state.</param>
/// <param name="Unverified">Parsed types in the Unverified state.</param>
/// <param name="OtherStates">Parsed types in any other state (Disposition, Lost, or no ledger row), so that <c>all</c> is the sum of the three groups.</param>
public sealed record CoverageAmbiguity(
    string GrammarRevision, string Denominator, CoverageAmbiguityCount All, CoverageAmbiguityCount Expected,
    CoverageAmbiguityCount Unverified, CoverageAmbiguityCount OtherStates);

/// <summary>
/// The gold set by outcome: the types the ledger names expected Readings for, compared with the Readings the live parse produces. Each type is in exactly one outcome.
/// </summary>
/// <param name="Total">Types in the gold set; the denominator of every share here.</param>
/// <param name="Right">Every expected Reading is produced.</param>
/// <param name="PartlyRight">Some expected Readings are produced and some are not.</param>
/// <param name="WrongOnly">The parse produced Readings and none of them was expected.</param>
/// <param name="NotParsed">A finished search found no analysis.</param>
/// <param name="Unmeasured">The produced Readings are unknown (the type was not parsed, its search stopped, or its Readings were set aside); never counted as right or wrong.</param>
/// <param name="RightShare"><paramref name="Right"/> over <paramref name="Total"/>.</param>
/// <param name="PartlyRightShare"><paramref name="PartlyRight"/> over <paramref name="Total"/>.</param>
/// <param name="WrongOnlyShare"><paramref name="WrongOnly"/> over <paramref name="Total"/>.</param>
/// <param name="NotParsedShare"><paramref name="NotParsed"/> over <paramref name="Total"/>.</param>
/// <param name="UnmeasuredShare"><paramref name="Unmeasured"/> over <paramref name="Total"/>.</param>
public sealed record CoverageGoldSet(
    CoverageTally Total, CoverageTally Right, CoverageTally PartlyRight, CoverageTally WrongOnly, CoverageTally NotParsed, CoverageTally Unmeasured,
    CoverageShare RightShare, CoverageShare PartlyRightShare, CoverageShare WrongOnlyShare, CoverageShare NotParsedShare, CoverageShare UnmeasuredShare);

/// <summary>The frozen audit sample by outcome, counted in occurrences (running words).</summary>
/// <param name="Total">Occurrences in the sample; the denominator of every share here.</param>
/// <param name="Right">Occurrences scored right.</param>
/// <param name="PartlyRight">Occurrences scored partly right: some but not all of the gold Readings were produced.</param>
/// <param name="WrongOnly">Occurrences scored wrong-only.</param>
/// <param name="Miss">Occurrences scored miss.</param>
/// <param name="Unmeasured">Occurrences with no outcome bound to the live grammar revision.</param>
/// <param name="RightShare"><paramref name="Right"/> over <paramref name="Total"/>.</param>
/// <param name="PartlyRightShare"><paramref name="PartlyRight"/> over <paramref name="Total"/>.</param>
/// <param name="WrongOnlyShare"><paramref name="WrongOnly"/> over <paramref name="Total"/>.</param>
/// <param name="MissShare"><paramref name="Miss"/> over <paramref name="Total"/>.</param>
/// <param name="UnmeasuredShare"><paramref name="Unmeasured"/> over <paramref name="Total"/>.</param>
public sealed record CoverageAuditOccurrences(
    long Total, long Right, long PartlyRight, long WrongOnly, long Miss, long Unmeasured,
    double RightShare, double PartlyRightShare, double WrongOnlyShare, double MissShare, double UnmeasuredShare);

/// <summary>The frozen audit sample by outcome, counted in word types; a type with occurrences of different outcomes counts as the worst of them.</summary>
/// <param name="Total">Distinct word types in the sample; the denominator of every share here.</param>
/// <param name="Right">Types whose occurrences are all right.</param>
/// <param name="PartlyRight">Types scored partly right and none worse.</param>
/// <param name="WrongOnly">Types with a wrong-only occurrence and no miss.</param>
/// <param name="Miss">Types with a miss occurrence.</param>
/// <param name="Unmeasured">Types with an unmeasured occurrence and none worse.</param>
/// <param name="RightShare"><paramref name="Right"/> over <paramref name="Total"/>.</param>
/// <param name="PartlyRightShare"><paramref name="PartlyRight"/> over <paramref name="Total"/>.</param>
/// <param name="WrongOnlyShare"><paramref name="WrongOnly"/> over <paramref name="Total"/>.</param>
/// <param name="MissShare"><paramref name="Miss"/> over <paramref name="Total"/>.</param>
/// <param name="UnmeasuredShare"><paramref name="Unmeasured"/> over <paramref name="Total"/>.</param>
public sealed record CoverageAuditTypes(
    long Total, long Right, long PartlyRight, long WrongOnly, long Miss, long Unmeasured,
    double RightShare, double PartlyRightShare, double WrongOnlyShare, double MissShare, double UnmeasuredShare);

/// <summary>The audit sample's accuracy by running words and, when the sample names each word, by word types.</summary>
/// <param name="Occurrences">The sample by outcome, in occurrences.</param>
/// <param name="Types">The sample by outcome, in word types; null when the sample does not name its words (<paramref name="TypesUnavailable"/> says so).</param>
/// <param name="TypesUnavailable">Why <paramref name="Types"/> is null: <c>audit-sample-has-no-words</c>; null when types are given.</param>
public sealed record CoverageAuditAccuracy(CoverageAuditOccurrences Occurrences, CoverageAuditTypes? Types = null, string? TypesUnavailable = null);

/// <summary>Gold accuracy as shares, over the ledger's gold set and over the audit sample.</summary>
/// <param name="GrammarRevision">The digest of the live grammar both were measured at.</param>
/// <param name="SetDenominator">Names what <see cref="CoverageGoldSet.Total"/> counts: always <c>ledger types with expected Readings</c>.</param>
/// <param name="Set">The gold set by outcome.</param>
/// <param name="Audit">The audit sample by outcome; null when <c>--audit-dir</c> was not given or the sample was not usable (<c>done.correct.reasons</c> says why), never zeros.</param>
public sealed record CoverageGold(string GrammarRevision, string SetDenominator, CoverageGoldSet Set, CoverageAuditAccuracy? Audit);

/// <summary>
/// Word-type coverage over a lane ledger: where every type of the frequency list stands and whether the lane is Done.
/// This is not the <c>coverage</c> report kind, which is the share of a scope's words the parser analysed.
/// </summary>
/// <param name="SchemaVersion">Always 1.</param>
/// <param name="Stamp">What pins the measurement.</param>
/// <param name="Measured">The live parse the states were measured at.</param>
/// <param name="Done">The Done verdict and its three tests.</param>
/// <param name="ByState">Types and tokens in each state.</param>
/// <param name="Open">What is still Open.</param>
/// <param name="Ambiguity">Types and running words whose live parse has 2 or more Readings.</param>
/// <param name="Gold">Gold accuracy as shares.</param>
/// <param name="TokenShare">The share of eligible tokens carried by Open singletons, from 0 to 1; null unless <c>--tokens</c> was given.</param>
public sealed record CoverageResponse(
    int SchemaVersion, CoverageStamp Stamp, CoverageMeasured Measured, CoverageDone Done, CoverageByState ByState, CoverageOpen Open,
    CoverageAmbiguity Ambiguity, CoverageGold Gold, double? TokenShare)
{
    /// <summary>The file holding the whole answer when <c>out</c> asked for one; the rows are then left out of this reply.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }

    /// <summary>What the live parse must be read with, such as a writing system file that could not be opened; null when nothing.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ParseNote { get; init; }
}
