namespace SIL.Motif.Contract.Review;

/// <summary>How a Trial's Reading delta reads against the author's expected-change manifests and doubled-word caps.</summary>
public static class ReadingExpectationStates
{
    /// <summary>Every measured word changed exactly as declared and the doubled caps hold.</summary>
    public const string Green = "green";

    /// <summary>A measured word's retired or added Readings differ from the manifest.</summary>
    public const string Mismatch = "mismatch";

    /// <summary>The words that kept every old Reading and gained more exceed a cap.</summary>
    public const string DoubledOverCap = "doubled-over-cap";

    /// <summary>
    /// A declared gold, negative or control set failed: a gold word lost its Readings, a negative newly parses or gained a
    /// Reading, or a control changed. The manifests and the doubled caps may still hold.
    /// </summary>
    public const string GateFailed = "gate-failed";

    /// <summary>
    /// The Trial cannot be held to the expectations: a form was not measured, none was, its measured words omit a declared
    /// gate, manifest or sibling word, or it predates the current Proposal revision or Baseline.
    /// </summary>
    public const string Unmeasured = "unmeasured";
}

/// <summary>The two sides of a manifest mismatch.</summary>
public static class ReadingExpectationKinds
{
    /// <summary>The retired Readings of a word, held against <c>--expect-retired</c>.</summary>
    public const string Retired = "retired";

    /// <summary>The added Readings of a word, held against <c>--expect-added</c>.</summary>
    public const string Added = "added";
}

/// <summary>The words one declared set names that the Trial did not measure.</summary>
/// <param name="Set">A declared gate word set's id, <c>expect-retired</c>, <c>expect-added</c> or <c>siblings</c>.</param>
/// <param name="Missing">How many of its words the Trial did not measure.</param>
/// <param name="Words">Up to twenty of them, ordered by spelling.</param>
public sealed record ReadingCoverageGap(string Set, long Missing, IReadOnlyList<string> Words);

/// <summary>The words of one declared gate set that failed (or were waived) for one reason.</summary>
/// <param name="Kind">
/// <c>lost</c>, <c>changed</c> or <c>partial-loss</c> (gold); <c>newly-parsing</c> or <c>reading-added</c> (negative);
/// <c>reading-retired</c> or <c>reading-added</c> (control); <c>lost-waived</c> and <c>newly-rejected</c> do not fail the set.
/// </param>
/// <param name="Blocks">Whether the finding makes the set fail.</param>
/// <param name="Count">How many words, however many are listed.</param>
/// <param name="Words">Up to fifty of them, ordered by spelling.</param>
public sealed record ReadingGateFinding(string Kind, bool Blocks, long Count, IReadOnlyList<string> Words);

/// <summary>How one declared gate set fared; the role is gold (<c>reference</c>, <c>regression</c>), <c>negative</c> or <c>control</c>.</summary>
/// <param name="Id">The set's id.</param>
/// <param name="Role">The set's declared role.</param>
/// <param name="Words">The words the set names.</param>
/// <param name="State"><c>green</c> or <c>failed</c>.</param>
/// <param name="Findings">What failed or was waived, ordered by kind; empty when the set is clean.</param>
public sealed record ReadingGateSet(string Id, string Role, long Words, string State, IReadOnlyList<ReadingGateFinding> Findings);

/// <summary>The losses the Trial declared as intended, and which of them the measurement used.</summary>
/// <param name="Declared">The words named as intended losses when the Trial was queued.</param>
/// <param name="Waived">The declared words that lost every Reading in a gold set, and so were not held against it.</param>
/// <param name="Unused">The declared words that lost nothing, or are in no gold set; they waive nothing.</param>
public sealed record ReadingIntendedLosses(IReadOnlyList<string> Declared, IReadOnlyList<string> Waived, IReadOnlyList<string> Unused);

/// <summary>
/// Draft manifests offered when the state is not green only because Readings changed. They enumerate the whole measured
/// delta; they are offered only when passing them back as the expectations would make the state green.
/// </summary>
/// <param name="Note">That they are drafts, not accepted.</param>
/// <param name="Retired">The retired draft file.</param>
/// <param name="Added">The added draft file.</param>
/// <param name="NewlyRejectedNegatives">Known non-words that stopped parsing: they need no row and no waiver.</param>
public sealed record ReadingDraftManifests(string Note, ReadingManifestSummary Retired, ReadingManifestSummary Added,
    IReadOnlyList<string> NewlyRejectedNegatives);

/// <summary>One word whose Readings differ from a manifest.</summary>
/// <param name="Kind">retired or added.</param>
/// <param name="Word">The word as the manifest spells it.</param>
/// <param name="Unexpected">Readings the Trial shows that the manifest does not declare; the id is the signature's id.</param>
/// <param name="Missing">Readings the manifest declares that the Trial does not show; the id is the manifest's own signature encoding.</param>
public sealed record ReadingExpectationMismatch(string Kind, string Word, IReadOnlyList<ReadingDeltaReading> Unexpected,
    IReadOnlyList<ReadingDeltaReading> Missing);

/// <summary>
/// A Trial's Reading delta held to the author's manifests and caps. Mirrors the grammar lanes' gate: a manifest names the
/// whole delta of every measured word, a known non-word that stopped parsing needs no row, and the doubled cap applies even
/// when the added Readings are declared.
/// </summary>
/// <param name="State">One of <see cref="ReadingExpectationStates"/>.</param>
/// <param name="Reason">Why the state is not green, or null when it is.</param>
/// <param name="MismatchedWords">Measured words whose retired or added Readings differ from a manifest, per manifest.</param>
/// <param name="Mismatches">Every one of those words, ordered by kind then spelling.</param>
/// <param name="ManifestWordsNotMeasured">Manifest words the Trial did not measure; each one makes the state unmeasured.</param>
/// <param name="Doubled">Words that parsed before, kept every old Reading and gained more.</param>
/// <param name="DoubledWords">Every one of them, ordered by spelling.</param>
/// <param name="DoubledParsedBefore">The measured words that parsed before the change, the denominator of the fraction cap.</param>
/// <param name="MaxDoubled">The cap on the count, or null when none was given.</param>
/// <param name="MaxDoubledFrac">The cap as a fraction of <paramref name="DoubledParsedBefore"/>, counting only doubled words the Trial did not declare with expect-gold-doubled, or null when none was given.</param>
/// <param name="DoubledOverCap">Whether either cap was exceeded.</param>
public sealed record ReadingExpectationResult(string State, string? Reason, long MismatchedWords,
    IReadOnlyList<ReadingExpectationMismatch> Mismatches, long ManifestWordsNotMeasured, long Doubled,
    IReadOnlyList<string> DoubledWords, long DoubledParsedBefore, long? MaxDoubled, double? MaxDoubledFrac, bool DoubledOverCap)
{
    /// <summary>The distinct words the Trial measured, whatever put them in its list.</summary>
    public long TrialWordCount { get; init; }

    /// <summary>How many doubled words the Trial declared with expect-gold-doubled.</summary>
    public long DoubledDeclared { get; init; }

    /// <summary>How many doubled words an approved ambiguity pattern accepts; they are neither flagged nor counted against the caps.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long DoubledPatterned { get; init; }

    /// <summary>One row per approved pattern that covered or was refused for a doubled word; null when no pattern met one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReadingPatternRow>? Patterns { get; init; }

    /// <summary>How many doubled words nobody declared; the count --max-doubled-frac holds to its fraction.</summary>
    public long DoubledUndeclared { get; init; }

    /// <summary>
    /// What put words in the Trial's list: <c>explicit-words</c>, <c>word-sets</c> (declared review sets), <c>all-words</c>,
    /// and <c>proposal-touched</c> for the rest.
    /// </summary>
    public IReadOnlyList<string> TrialWordSources { get; init; } = [];

    /// <summary>
    /// The declared words the Trial did not measure, by set: each declared gate word set, the manifests and the siblings.
    /// Empty when the Trial covers all of them.
    /// </summary>
    public IReadOnlyList<ReadingCoverageGap> Uncovered { get; init; } = [];

    /// <summary>The project's declared gold, negative and control sets, each held to the delta; empty when none is declared.</summary>
    public IReadOnlyList<ReadingGateSet> Sets { get; init; } = [];

    /// <summary>The intended losses the Trial declared and which of them waived a word; null when it declared none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReadingIntendedLosses? IntendedLosses { get; init; }

    /// <summary>The gold words declared as allowed to gain a Reading, which of them a gold word used, and which waive nothing; null when none was declared. Unused words do not block.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReadingIntendedLosses? GoldDoubled { get; init; }

    /// <summary>Draft manifests for review, present only when the read was asked to write them and they would pass.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReadingDraftManifests? Drafts { get; init; }
}

/// <summary>What one approved ambiguity pattern did in a Trial: the doubled words it accepted and the ones a person's disapproval took out.</summary>
/// <param name="PatternId">The pattern item's id.</param>
/// <param name="Name">The pattern's name.</param>
/// <param name="Section">The Guide section that owns it.</param>
/// <param name="Words">How many doubled words it accepted.</param>
/// <param name="Sample">The first accepted words, by spelling.</param>
/// <param name="Contested">The first doubled words that fit it but have a disapproved analysis, so they stay flagged.</param>
/// <param name="ContestedCount">How many such words there are in all.</param>
/// <param name="Before">How many measured words the pattern already covered in the Baseline.</param>
/// <param name="New">How many of the accepted words the pattern did not cover in the Baseline.</param>
/// <param name="Grew">Whether the pattern grew enough to flag (<c>GuidePatternRules.Grew</c>); the flag is shown, it does not block.</param>
public sealed record ReadingPatternRow(string PatternId, string Name, string Section, long Words, IReadOnlyList<string> Sample,
    IReadOnlyList<string> Contested, long ContestedCount, long Before, long New, bool Grew);
