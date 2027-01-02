using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>The two universes a Trial can parse: the words its Proposal can change, or every word of the Texts and corpus.</summary>
public static class TrialUniverse
{
    /// <summary>The words the Proposal's marked screens reach, plus the words an operation names and the budget rules add.</summary>
    public const string Affected = "affected";

    /// <summary>Every word of the Texts and the corpus.</summary>
    public const string WholeCorpus = "whole-corpus";

    /// <summary>The <c>--scope</c> that screens only when the project's last screen cost less than half of parsing the words; the default.</summary>
    public const string ScopeAuto = "auto";

    /// <summary>The <c>--scope</c> that screens whatever the screen costs.</summary>
    public const string ScopeAffected = "affected";

    /// <summary>The <c>--scope</c> that never screens.</summary>
    public const string ScopeAll = "all";

    /// <summary>The <c>--scope</c> values, the default first.</summary>
    public static readonly IReadOnlyList<string> Scopes = [ScopeAuto, ScopeAffected, ScopeAll];
}

/// <summary>What <c>--scope auto</c> decided about the screen, and the recorded times it decided on.</summary>
/// <param name="Decision"><c>screened</c>, <c>skipped</c> (no screen ran) or <c>stopped</c> (the screen ran past half the parse cost).</param>
/// <param name="Line">The decision and why, in one sentence.</param>
/// <param name="ParseSeconds">The time to parse every word once, from stored parse times, on as many threads as a screen uses; null when too few words have one.</param>
/// <param name="ScreenSeconds">The time the project's last recorded screen took; null when none is recorded.</param>
public sealed record TrialScreenCost(string Decision, string Line, double? ParseSeconds, double? ScreenSeconds)
{
    /// <summary>The screen was worth its cost and ran.</summary>
    public const string Screened = "screened";

    /// <summary>No screen ran.</summary>
    public const string Skipped = "skipped";

    /// <summary>The screen ran past half the parse cost and was stopped.</summary>
    public const string Stopped = "stopped";

    /// <summary>The <see cref="Class"/> of a change that marks only roots and affixes.</summary>
    public const string Lexical = "lexical";

    /// <summary>The <see cref="Class"/> of a change that marks anything else.</summary>
    public const string Grammar = "grammar";

    /// <summary>Which earlier screens the decision goes by: <c>lexical</c> or <c>grammar</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Class { get; init; }

    /// <summary>On a skip, the share of words the last measured screen left in the set; null when it did not finish.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Share { get; init; }

    /// <summary>On a skip, the Trials in a row that parsed everything on that screen's figures.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Skips { get; init; }
}

/// <summary>A marked query a screen refused on one side, which made the whole corpus the set.</summary>
/// <param name="Query">The query's name.</param>
/// <param name="Side">before or after.</param>
/// <param name="Code">The screen's refusal code.</param>
public sealed record TrialAffectedFallback(string Query, string Side, string Code);

/// <summary>How many marked queries a Trial sent to the screens and what became of them.</summary>
/// <param name="Sent">Queries sent, once per side.</param>
/// <param name="Followed">Queries a screen answered.</param>
/// <param name="Refused">Queries a screen refused.</param>
public sealed record TrialAffectedMarks(int Sent, int Followed, int Refused);

/// <summary>The screen that answered, and what it cost.</summary>
/// <param name="Backend">The backend's name; <c>none needed</c> when the marks sent no query or the universe is empty.</param>
/// <param name="Seconds">The seconds both sides took together, waits for a parser slot left out.</param>
public sealed record TrialAffectedScreen(string Backend, double Seconds);

/// <summary>
/// The Affected Set a Trial froze before it measured, and the universe it parsed. A Trial never parses fewer words than this says.
/// </summary>
/// <param name="Scope">The <c>--scope</c> asked for: <c>auto</c>, <c>affected</c> or <c>all</c>.</param>
/// <param name="Universe">Which universe the Trial parsed: <see cref="TrialUniverse.Affected"/> or <see cref="TrialUniverse.WholeCorpus"/>.</param>
/// <param name="Count">The words of the set the Trial measured.</param>
/// <param name="UniverseWords">The words of the Texts and the corpus.</param>
/// <param name="Digest">The digest of the set, <c>sha256:</c> over each word in NFC.</param>
/// <param name="WholeCorpusReason">Why the universe is the whole corpus, or null when a screen bounded the set.</param>
/// <param name="Fallbacks">The queries a screen refused.</param>
/// <param name="Marks">What the marked queries became.</param>
/// <param name="Screen">The screen and its cost.</param>
public sealed record TrialAffected(string Scope, string Universe, int Count, int UniverseWords, string Digest,
    string? WholeCorpusReason, IReadOnlyList<TrialAffectedFallback> Fallbacks, TrialAffectedMarks Marks, TrialAffectedScreen Screen)
{
    /// <summary>Words that stayed in the set only because their last Baseline parse stopped or used a limit's margin: <c>budget:*</c> fallbacks.</summary>
    public int BudgetWords { get; init; }

    /// <summary>
    /// Words the screen said no to that still have no saved Baseline parse once the Trial tried to parse them, so they are
    /// unmeasured: the gate is not green and they block Apply.
    /// </summary>
    public int NoBaselineRow { get; init; }

    /// <summary>Words that had no saved Baseline parse and that the Trial parsed on the Before side and saved.</summary>
    public int RepairedBaselineRows { get; init; }

    /// <summary>
    /// Why the unmeasured words cannot be measured by assessing them again, and what to do; null when an Assessment
    /// of the corpus words can measure them.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UnmeasuredReason { get; init; }

    /// <summary>
    /// Words of the declared <c>[gate] word-sets</c> that the Affected Set and the canary did not already hold; the Trial parses them
    /// so the gate is measured. Counted apart from <see cref="Count"/> and the canary.
    /// </summary>
    public int GateWords { get; init; }

    /// <summary>What <c>--scope auto</c> decided about the screen; null when it did not have to decide.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialScreenCost? ScreenCost { get; init; }

    /// <summary>What the parser said when a side's screen ended without an answer; null when no screen failed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScreenDetail { get; init; }

    /// <summary>The operation id that made the set the whole corpus when <see cref="WholeCorpusReason"/> is <c>unmarkable:*</c>; null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WholeCorpusOperationId { get; init; }

    /// <summary>Why the operation named by <see cref="WholeCorpusOperationId"/> could not be marked; null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WholeCorpusDetail { get; init; }

    /// <summary>The <c>max-words</c> budget applied to this Trial when words were left unparsed; null for an unlimited Trial.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Assess.MaxWordsReport? MaxWords { get; init; }

    /// <summary>Audit of the Affected Set computed alongside a whole-corpus Trial; null when not requested.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialAffectedAudit? Audit { get; init; }
}

/// <summary>
/// Result of auditing the Affected Set on a whole-corpus Trial: the screen ran alongside parsing every word,
/// and changed words outside the computed set are recorded without holding the Trial.
/// </summary>
/// <param name="SetSize">Words in the computed Affected Set.</param>
/// <param name="UniverseWords">Words of the Texts and the corpus considered by the audit.</param>
/// <param name="ScreenSeconds">Seconds both screen sides took together, or null when no screen ran.</param>
/// <param name="NoScreenReason">Why no screen bounded the set, or null when a screen ran and bounded it.</param>
/// <param name="MissedCount">Changed words outside the computed Affected Set; null before comparison completes.</param>
/// <param name="MissedWords">Bounded sorted sample of changed words outside the computed set (NFC, at most <see cref="MaxNamedMissedWords"/>); null before comparison completes.</param>
public sealed record TrialAffectedAudit(
    [property: JsonPropertyName("setSize")] int SetSize,
    [property: JsonPropertyName("universeWords")] int UniverseWords,
    [property: JsonPropertyName("screenSeconds")] double? ScreenSeconds,
    [property: JsonPropertyName("noScreenReason")] string? NoScreenReason,
    [property: JsonPropertyName("missedCount")] int? MissedCount = null,
    [property: JsonPropertyName("missedWords")] IReadOnlyList<string>? MissedWords = null)
{
    /// <summary>Maximum number of missed words named in the audit record and report.</summary>
    public const int MaxNamedMissedWords = 20;

    /// <summary>The change class the audit saw: <c>lexical</c> or <c>grammar</c>; null when not determined.</summary>
    [JsonPropertyName("class"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Class { get; init; }

    /// <summary>The screen backend that answered, or null when no screen ran.</summary>
    [JsonPropertyName("backend"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Backend { get; init; }

    /// <summary>Digest of the computed Affected Set, <c>sha256:</c> over each word in NFD; null when no set was computed.</summary>
    [JsonPropertyName("digest"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Digest { get; init; }
}

/// <summary>The seeded sample of words from outside the Affected Set that a Trial also measures; any change in it is an Alert.</summary>
/// <param name="Size">The words sampled; at most <c>[trial] canary</c>, fewer when the universe outside the set is smaller.</param>
/// <param name="Seed">The seed of the sample: the Proposal's intent digest and the Baseline, so a Trial of one Proposal on one Baseline draws the same words.</param>
/// <param name="Digest">The digest of the sampled words, <c>sha256:</c> over each in NFC.</param>
public sealed record TrialCanary(int Size, long Seed, string Digest)
{
    /// <summary>How the words were drawn: <see cref="DrawnBySeededRank"/> for every canary.</summary>
    public string Method { get; init; } = DrawnBySeededRank;

    /// <summary>The <c>[trial] canary</c> size asked for; <see cref="Size"/> is smaller when the universe outside the set is.</summary>
    public int Requested { get; init; }

    /// <summary>The words of the universe outside the Affected Set, ranked by sha256 of the seed and the word, the first <c>Requested</c> kept.</summary>
    public const string DrawnBySeededRank = "seeded-rank-outside-affected";
}
