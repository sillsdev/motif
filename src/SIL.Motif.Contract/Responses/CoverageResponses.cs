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
/// <param name="IndexSeconds">Seconds this call spent getting the index; a cold build takes minutes, so warm it first (<c>query corpus forms --at baseline</c>) when a caller has a short timeout.</param>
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
/// <param name="ByMechanism">Open types of the heaviest mechanisms by type count, keyed by name, at most 20; the rest are summed in <paramref name="OtherMechanisms"/>.</param>
/// <param name="Ranked">The recurring Open types by weight, heaviest first, cut to the request's limit.</param>
/// <param name="RankedTotal">How many recurring Open types there are before the cut.</param>
/// <param name="MechanismTotal">How many distinct mechanisms the Open types have before the cap on <paramref name="ByMechanism"/>.</param>
/// <param name="OtherMechanisms">The summed counts of the mechanisms beyond the cap; null when none were cut.</param>
public sealed record CoverageOpen(
    CoverageTally Recurring, CoverageTally Singletons, IReadOnlyDictionary<string, CoverageMechanismCount> ByMechanism,
    IReadOnlyList<CoverageRankedOpen> Ranked, int RankedTotal, int MechanismTotal, CoverageMechanismCount? OtherMechanisms);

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
/// <param name="TokenShare">The share of eligible tokens carried by Open singletons, from 0 to 1; null unless <c>--tokens</c> was given.</param>
public sealed record CoverageResponse(
    int SchemaVersion, CoverageStamp Stamp, CoverageMeasured Measured, CoverageDone Done, CoverageByState ByState, CoverageOpen Open, double? TokenShare);
