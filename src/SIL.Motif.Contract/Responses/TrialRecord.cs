using System.Text.Json.Serialization;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;

namespace SIL.Motif.Contract.Responses;

/// <summary>How a Proposal's latest Trial relates to the project and Proposal now.</summary>
public enum TrialFreshness
{
    /// <summary>The completed Trial matches the current Baseline, Proposal, prerequisites and parser.</summary>
    Current,
    /// <summary>The project published a different Baseline after the Trial.</summary>
    BaselineMoved,
    /// <summary>The Proposal content changed after the Trial.</summary>
    ProposalChanged,
    /// <summary>The Trial has not completed with a full Assessment result.</summary>
    Incomplete,
    /// <summary>No Trial exists for this Proposal.</summary>
    None,
    /// <summary>The selected parser executable differs from the Trial's recorded parser.</summary>
    ParserChanged,
    /// <summary>The project's [parser] refuse-listed-stem-guesses setting changed after the Trial.</summary>
    ListedStemSettingChanged,
    /// <summary>Newer Trial evidence exists or another pinned input changed.</summary>
    Historical,
    /// <summary>Some of the evidence required to check freshness is unavailable.</summary>
    Unknown,
    /// <summary>The Proposal content the completed Trial names is missing, damaged or from another build.</summary>
    ContentUnreadable,
}

/// <summary>How a Trial's words were chosen, as its receipt records it.</summary>
public static class TrialSampleKind
{
    /// <summary>The caller's words plus the configured review word sets: the Trial that can gate and be compared.</summary>
    public const string Stratified = "stratified";

    /// <summary>Exactly the caller's word list, with no review word set added; never a gate or a baseline.</summary>
    public const string WorkingSet = "working-set";

    /// <summary>The Affected Set Motif computed, plus the canary: the Trial that can gate and be compared.</summary>
    public const string Affected = "affected";

    /// <summary>Whether a recorded sample is the working-set kind; a Trial recorded before the field reads as stratified.</summary>
    public static bool IsWorkingSet(string? sample) => string.Equals(sample, WorkingSet, StringComparison.Ordinal);

    /// <summary>The scope label a working-set Trial's numbers carry, or null for an ordinary Trial.</summary>
    public static string? Label(string? sample, int? words) =>
        IsWorkingSet(sample) ? words is { } count ? $"working set ({count} listed words)" : "working set" : null;
}

/// <summary>Which words a Trial was asked to measure.</summary>
public enum TrialWordScope
{
    /// <summary>A chosen word list.</summary>
    ChosenWords,
    /// <summary>The words of the project's Default Selection, as the Trial resolved them.</summary>
    DefaultSelection,
    /// <summary>Every wordform in the project.</summary>
    AllWords,
}

/// <summary>The Assessments one writing system's words were measured by.</summary>
/// <param name="WritingSystemId">The writing system, or null when the words named none.</param>
/// <param name="AssessmentIds">Its Assessment ids keyed by kind.</param>
public sealed record TrialWritingSystem(string? WritingSystemId, IReadOnlyDictionary<string, string> AssessmentIds);

/// <summary>One Proposal's latest Trial and the evidence it produced.</summary>
/// <param name="JobId">The durable Trial job id.</param>
/// <param name="ProposalId">The Proposal identity carried by the Trial.</param>
/// <param name="IntentDigest">The Proposal content measured by the Trial.</param>
/// <param name="Baseline">The Baseline measured by the Trial, or the current Baseline while it is queued.</param>
/// <param name="DryRun">The Trial's published Dry Run, when it has reached that step.</param>
/// <param name="AssessmentIds">
/// The completed Trial's Assessment ids keyed by kind; over several writing systems, those of the last one.
/// </param>
/// <param name="Words">The words selected by the Trial's Assessment scope.</param>
/// <param name="AllWords">Whether the Trial explicitly selected all wordforms.</param>
/// <param name="Limits">The Trial's optional per-word limits.</param>
/// <param name="Status">The durable job status.</param>
/// <param name="CompletedUtc">The job's terminal timestamp, or <see langword="null"/> while it is active.</param>
/// <param name="Freshness">Whether the completed evidence is still current.</param>
public sealed record TrialRecord(
    string JobId,
    string ProposalId,
    string IntentDigest,
    BaselineToken Baseline,
    DryRunProjection? DryRun,
    IReadOnlyDictionary<string, string> AssessmentIds,
    IReadOnlyList<string> Words,
    bool AllWords,
    TrialLimits? Limits,
    JobStatus Status,
    DateTimeOffset? CompletedUtc,
    TrialFreshness Freshness)
{
    /// <summary>
    /// Every writing system's Assessments, for a Trial that measured words in more than one; otherwise null.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialWritingSystem>? WritingSystems { get; init; }

    /// <summary>
    /// The digest of the Proposal's Answers, canonically ordered. <c>intentDigest</c> covers the Proposal's grammar operations
    /// only; Answers are excluded from it, so recording one never makes a Trial or Dry Run stale.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnswersDigest { get; init; }

    /// <summary>The population this Trial measured: its name, word count and source, as an Assess reports its own.</summary>
    public WordPopulation? Population { get; init; }

    /// <summary>
    /// Every reason the Trial is not current, such as <c>parser-changed</c> and <c>prerequisite-changed</c> together;
    /// <see cref="Freshness"/> names only the first that applies. Null when none applies.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? FreshnessReasons { get; init; }

    /// <summary>The Proposal label at read time, or <see langword="null"/> when it has no label.</summary>
    public string? Label { get; init; }

    /// <summary>The sample kind the Trial recorded: <see cref="TrialSampleKind.Stratified"/> or <see cref="TrialSampleKind.WorkingSet"/>.</summary>
    public string Sample { get; init; } = TrialSampleKind.Stratified;

    /// <summary>The Affected Set the Trial froze and the universe it parsed; null for a Trial that measured a list of its own.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialAffected? Affected { get; init; }

    /// <summary>The canary the Trial measured from outside its Affected Set; null when it drew none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialCanary? Canary { get; init; }

    /// <summary>The Motif and PanGloss builds that made this Trial; null for a Trial recorded before builds were.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialBuild? Build { get; init; }

    /// <summary>The distinct words of a working-set Trial's list; null for any other Trial.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SampleWords { get; init; }

    /// <summary>The digest of a working-set Trial's word list; null for any other Trial.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WordListDigest { get; init; }

    /// <summary>
    /// Where the Trial's wall time went, by <see cref="TrialPhaseNames"/>; <see langword="null"/> for a Trial recorded
    /// before phases were, or one that has not finished.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialPhase>? Phases { get; init; }

    /// <summary>The named grammar check for this Trial revision, when the Trial produced one.</summary>
    public string? GrammarCheckId { get; init; }

    /// <summary>The root Coverage word results when the caller requested them.</summary>
    public IReadOnlyList<AssessmentWordResult> WordResults { get; init; } = [];

    /// <summary>
    /// For a Proposal that removes an exception feature: whether the Trial words kept the same readings before and after
    /// (ADR 0015, built on ADR 0015). Null for any other Proposal and for a Trial that has not finished.
    /// </summary>
    public ReadingIdentityResult? ReadingIdentity { get; init; }

    /// <summary>Parser work compared with the Baseline on the Trial words, when available.</summary>
    public TrialWork? Work { get; init; }

    /// <summary>A grammar-check failure that did not prevent the Trial from continuing.</summary>
    public string? GrammarCheckWarning { get; init; }

    /// <summary>What the Trial took from an earlier Trial of its Proposal; null when it parsed every word.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialTakenOver? TakenOver { get; init; }

    /// <summary>
    /// One line for each Parsimony count the Proposal raises and one for the checks that could not be compared; null
    /// when there is nothing to say. It only advises.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ParsimonyWarnings { get; init; }

    /// <summary>
    /// The grammar PanGloss dropped with only a warning while checking the candidate, split into what the
    /// Proposal adds or edits and what the Baseline already had; <see langword="null"/> when the Trial recorded none.
    /// </summary>
    public DroppedGrammar? DroppedGrammar { get; init; }

    /// <summary>
    /// True only when the Trial checked for dropped grammar and the Proposal introduced none; false when it
    /// introduced some, and false when the check did not run or the Trial has not finished. It says nothing
    /// about the correctness numbers, which a Trial reports separately.
    /// </summary>
    public bool Clean => DroppedGrammar is { IsClean: true };

    /// <summary>The recorded check, or a not-checked result when the Trial recorded none.</summary>
    [JsonIgnore]
    public DroppedGrammar DroppedGrammarOrUnchecked =>
        DroppedGrammar ?? Responses.DroppedGrammar.NotChecked("The Trial recorded no dropped-grammar check.");

    /// <summary>Which words the Trial was asked to measure.</summary>
    /// <remarks>Unset, it follows <see cref="AllWords"/>: all words, or words someone chose.</remarks>
    public TrialWordScope WordScope
    {
        get => _wordScope ?? (AllWords ? TrialWordScope.AllWords : TrialWordScope.ChosenWords);
        init => _wordScope = value;
    }

    private readonly TrialWordScope? _wordScope;

    /// <summary>What the person can do next with this Trial's Proposal; see <see cref="TrialStanding"/>.</summary>
    public TrialStanding Standing =>
        TrialStanding.From(Status, Freshness, DroppedGrammarNotChecked, TrialSampleKind.IsWorkingSet(Sample));

    /// <summary>"working set (N listed words)" for a working-set Trial, otherwise null.</summary>
    [JsonIgnore]
    public string? ScopeLabel => TrialSampleKind.Label(Sample, SampleWords);

    /// <summary>
    /// Whether a completed Trial has no completed check for dropped grammar, which only another Trial can settle.
    /// Set when the Trial is read from the store; a record built any other way leaves it false.
    /// </summary>
    public bool DroppedGrammarNotChecked { get; init; }

    /// <summary>
    /// Whether this Trial's numbers can stand beside today's: it completed with a Coverage Assessment, whatever
    /// its word scope, because a word the Trial did not measure carries today's value into the Trial's totals
    /// (pinned by <c>OverviewForATouchedWordTrialCarriesTodaysUnmeasuredValues</c>). A stale Trial stays
    /// comparable; its <see cref="Standing"/> says it needs another try.
    /// </summary>
    [JsonIgnore]
    public bool HasComparableNumbers => Status == JobStatus.Completed &&
        Freshness is not (TrialFreshness.Incomplete or TrialFreshness.ContentUnreadable) &&
        AssessmentIds.ContainsKey(AssessmentKinds.Coverage);
}

/// <summary>
/// Words a Trial's After side took in place of parsing them: from its own Before side, or from the latest completed
/// Trial of its Proposal. The source had the same grammar, parser and limits, and the Trial still measured the words
/// under the present Baseline.
/// </summary>
/// <param name="Words">Distinct words taken without parsing; none when the sample dropped the take-over.</param>
/// <param name="SourceTrialJobId">The earlier Trial some words came from; null when none did.</param>
/// <param name="SampledWords">Words parsed anyway and compared; none when no batch ran for other words.</param>
/// <param name="SampleDifferences">Sampled words that answered differently; any one drops the take-over.</param>
public sealed record TrialTakenOver(int Words,
    string? SourceTrialJobId,
    int SampledWords, int SampleDifferences)
{
    /// <summary>How many of <see cref="Words"/> came from this Trial's Before side.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int WordsFromBefore { get; init; }

    /// <summary>The earlier Trial's stored words could not be read, so none of them were taken.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SourceUnreadable { get; init; }

    /// <summary>Why the sample could not vouch for the rest, so every word was parsed; null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NotTakenReason { get; init; }

    /// <summary>Sampled words whose stored Before row answered differently; the Trial compared against that row.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? WrongBaselineWords { get; init; }

    /// <summary>What to say and do about <see cref="WrongBaselineWords"/>; null when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Warning { get; init; }
}
