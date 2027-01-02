using SIL.Motif.Contract.Jobs;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Review;

[JsonConverter(typeof(StrictStringEnumConverter<ReviewFlagId>))]
public enum ReviewFlagId
{
    [JsonStringEnumMemberName("new-word-failures")] NewWordFailures,
    [JsonStringEnumMemberName("confirmed-readings-lost")] ConfirmedReadingsLost,
    [JsonStringEnumMemberName("known-nonwords-now-accepted")] KnownNonwordsNowAccepted,
    [JsonStringEnumMemberName("parser-work-increase")] ParserWorkIncrease,
    [JsonStringEnumMemberName("new-warnings-or-parsimony")] NewWarningsOrParsimony,
}

[JsonConverter(typeof(StrictStringEnumConverter<EvidenceState>))]
public enum EvidenceState
{
    [JsonStringEnumMemberName("complete")] Complete,
    [JsonStringEnumMemberName("partial")] Partial,
    [JsonStringEnumMemberName("unavailable")] Unavailable,
    [JsonStringEnumMemberName("not-configured")] NotConfigured,
}

[JsonConverter(typeof(StrictStringEnumConverter<DetailLevel>))]
public enum DetailLevel
{
    [JsonStringEnumMemberName("summary")] Summary,
    [JsonStringEnumMemberName("failures")] Failures,
    [JsonStringEnumMemberName("full")] Full,
}

[JsonConverter(typeof(StrictStringEnumConverter<FreshnessRelation>))]
public enum FreshnessRelation
{
    [JsonStringEnumMemberName("current")] Current,
    [JsonStringEnumMemberName("historical")] Historical,
    [JsonStringEnumMemberName("unknown")] Unknown,
}

[JsonConverter(typeof(StrictStringEnumConverter<DetailAvailability>))]
public enum DetailAvailability
{
    [JsonStringEnumMemberName("available")] Available,
    [JsonStringEnumMemberName("unavailable")] Unavailable,
    [JsonStringEnumMemberName("partial")] Partial,
}

[JsonConverter(typeof(StrictStringEnumConverter<Side>))]
public enum Side
{
    [JsonStringEnumMemberName("before")] Before,
    [JsonStringEnumMemberName("after")] After,
}

[JsonConverter(typeof(StrictStringEnumConverter<CoveragePrecision>))]
public enum CoveragePrecision
{
    [JsonStringEnumMemberName("exact")] Exact,
    [JsonStringEnumMemberName("lower-bound")] LowerBound,
    [JsonStringEnumMemberName("unavailable")] Unavailable,
}

[JsonConverter(typeof(StrictStringEnumConverter<ListAvailability>))]
public enum ListAvailability
{
    [JsonStringEnumMemberName("complete")] Complete,
    [JsonStringEnumMemberName("unavailable")] Unavailable,
    [JsonStringEnumMemberName("partial")] Partial,
}

[JsonConverter(typeof(StrictStringEnumConverter<Completion>))]
public enum Completion
{
    [JsonStringEnumMemberName("complete")] Complete,
    [JsonStringEnumMemberName("stopped")] Stopped,
    [JsonStringEnumMemberName("not-measured")] NotMeasured,
    [JsonStringEnumMemberName("unavailable")] Unavailable,
}

[JsonConverter(typeof(StrictStringEnumConverter<Attribution>))]
public enum Attribution
{
    [JsonStringEnumMemberName("exact")] Exact,
    [JsonStringEnumMemberName("candidate")] Candidate,
    [JsonStringEnumMemberName("not-attributed")] NotAttributed,
}

[JsonConverter(typeof(StrictStringEnumConverter<CellOutcome>))]
public enum CellOutcome
{
    [JsonStringEnumMemberName("covered")] Covered,
    [JsonStringEnumMemberName("uncovered")] Uncovered,
    [JsonStringEnumMemberName("unknown")] Unknown,
}

[JsonConverter(typeof(StrictStringEnumConverter<DiagnosticChange>))]
public enum DiagnosticChange
{
    [JsonStringEnumMemberName("added")] Added,
    [JsonStringEnumMemberName("removed")] Removed,
    [JsonStringEnumMemberName("unchanged")] Unchanged,
    [JsonStringEnumMemberName("changed")] Changed,
}

[JsonConverter(typeof(StrictStringEnumConverter<FindingChange>))]
public enum FindingChange
{
    [JsonStringEnumMemberName("added")] Added,
    [JsonStringEnumMemberName("removed")] Removed,
    [JsonStringEnumMemberName("unchanged")] Unchanged,
    [JsonStringEnumMemberName("evidence-changed")] EvidenceChanged,
}

[JsonConverter(typeof(StrictStringEnumConverter<IdentityState>))]
public enum IdentityState
{
    [JsonStringEnumMemberName("exact")] Exact,
    [JsonStringEnumMemberName("guessed")] Guessed,
    [JsonStringEnumMemberName("unavailable")] Unavailable,
}

[JsonConverter(typeof(StrictStringEnumConverter<ExpectationAssertion>))]
public enum ExpectationAssertion
{
    [JsonStringEnumMemberName("correct-reading")] CorrectReading,
    [JsonStringEnumMemberName("whole-word-negative")] WholeWordNegative,
}

[JsonConverter(typeof(StrictStringEnumConverter<ReferenceAuthority>))]
public enum ReferenceAuthority
{
    [JsonStringEnumMemberName("human")] Human,
    [JsonStringEnumMemberName("source-validated")] SourceValidated,
}

[JsonConverter(typeof(StrictStringEnumConverter<ExpectationOutcome>))]
public enum ExpectationOutcome
{
    [JsonStringEnumMemberName("matched")] Matched,
    [JsonStringEnumMemberName("missing")] Missing,
    [JsonStringEnumMemberName("unknown")] Unknown,
}

[JsonConverter(typeof(StrictStringEnumConverter<TraceOrigin>))]
public enum TraceOrigin
{
    [JsonStringEnumMemberName("stored")] Stored,
    [JsonStringEnumMemberName("diagnostic-rerun")] DiagnosticRerun,
}

[JsonConverter(typeof(StrictStringEnumConverter<ReadingAgreement>))]
public enum ReadingAgreement
{
    [JsonStringEnumMemberName("same")] Same,
    [JsonStringEnumMemberName("different")] Different,
    [JsonStringEnumMemberName("unknown")] Unknown,
}

[JsonConverter(typeof(StrictStringEnumConverter<TargetKind>))]
public enum TargetKind
{
    [JsonStringEnumMemberName("resource")] Resource,
    [JsonStringEnumMemberName("tool")] Tool,
}

/// <summary>A closed union of TrialReviewResult variants.</summary>
[JsonConverter(typeof(TrialReviewResultConverter))]
public abstract record TrialReviewResult;

/// <summary>A closed union of FlagFacts variants.</summary>
[JsonConverter(typeof(FlagFactsConverter))]
public abstract record FlagFacts;

/// <summary>A closed union of ReviewRow variants.</summary>
[JsonConverter(typeof(ReviewRowConverter))]
public abstract record ReviewRow;

/// <summary>A closed union of EvidencePin variants.</summary>
[JsonConverter(typeof(EvidencePinConverter))]
public abstract record EvidencePin;

/// <summary>A factual review of frozen Trial evidence, with disclosure independent of its summary.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReportView(
    [property: JsonRequired] string Schema,
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] string ReportId,
    [property: JsonRequired] string ReportDigest,
    [property: JsonRequired] DetailLevel Detail,
    [property: JsonRequired] ReportPins Pins,
    [property: JsonRequired] Freshness Freshness,
    [property: JsonRequired] ReviewSummary Summary,
    [property: JsonRequired] IReadOnlyList<FlagEvidence> FlagEvidence,
    [property: JsonRequired] IReadOnlyList<Limitation> Limitations,
    [property: JsonRequired] DetailAvailability DetailAvailability,
    [property: JsonRequired] IReadOnlyList<SectionView> Sections,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ReviewPage? Page,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] WordView? Word,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] TracePage? Trace,
    [property: JsonRequired] IReadOnlyList<ReadTarget> Links) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>The Guide sections the Proposal this report judges affects (#1282); null when not asked or not read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuideSectionsAffected? GuideSections { get; init; }

    /// <summary>The ambiguity patterns the Proposal this report judges reaffirms (#1459), each with its reason; null when it reaffirms none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuideReaffirmations? Reaffirmations { get; init; }

    /// <summary>What the parser left out of the candidate grammar, and whether that was checked; attached when the report is read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DroppedGrammar? DroppedGrammar { get; init; }

    /// <summary>The forms the Draft puts out of HermitCrab's reach; advice, attached when the report is read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HermitCrabDrops? HermitCrabDrops { get; init; }

    /// <summary>The verdict over this Trial's captured facts and expected losses.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialGate? Gate { get; init; }

    /// <summary>How the Trial's words were chosen: <c>stratified</c>, or <c>working-set</c> for exactly a chosen word list. Null on a report saved before it was recorded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sample { get; init; }

    /// <summary>The distinct words of a working-set Trial's list; null for any other Trial.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SampleWords { get; init; }

    /// <summary>The digest of a working-set Trial's word list; null for any other Trial.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WordListDigest { get; init; }

    /// <summary>The Affected Set the Trial froze and the universe it parsed, with the whole-corpus reason and the screen fallbacks; null for a Trial that measured a list of its own.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.TrialAffected? Affected { get; init; }

    /// <summary>The Motif and PanGloss builds that made the Trial; null on a report saved before builds were recorded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.TrialBuild? Build { get; init; }

    /// <summary>The canary the Trial measured from outside its Affected Set: size, seed and how it was drawn; null when it drew none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.TrialCanary? Canary { get; init; }

    /// <summary>The project declaration and required scope measured by this Trial.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialGateDeclaration? DeclaredGate { get; init; }

    /// <summary>The complete named loss categories, independent of optional detail retention.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialLosses? Losses { get; init; }

    /// <summary>The lost or regressed words, named with their analyses before and after, capped per group; null when none or not retained.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialRegressions? Regressions { get; init; }

    /// <summary>Approved words held for review of a new second reading, outside the optional detail index.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? HeldWords { get; init; }

    /// <summary>Words outside the approved and gold words that kept every reading and gained more, and that no <c>--expect-gold-doubled</c> line names; they hold the gate. Null when there is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? DoubledWords { get; init; }

    /// <summary>Words whose every new second reading carries the parser's <c>splitOfListedEntry</c> mark; kept visible even when declared with <c>--expect-split-listed</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SplitListedWords { get; init; }

    /// <summary>The reason declared with <c>--expect-split-listed</c> for new second readings that split a listed word; null when none applies.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedSplitListedReason { get; init; }

    /// <summary>The reason declared with <c>--expect-split-listed</c> when the Trial had no such words; a note, not a failure.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnusedSplitListedReason { get; init; }

    /// <summary>The doubled words no hold names because an approved ambiguity pattern accepts them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialPatternExcused>? PatternExcused { get; init; }

    /// <summary>How many patterns excused a word, set only when <see cref="PatternExcused"/> names fewer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PatternExcusedTotal { get; init; }

    /// <summary>Words that gained a competing reading and were declared with <c>--expect-gold-doubled</c>, as word, TAB, reason; they do not hold the report.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? HeldWaivedWords { get; init; }

    /// <summary>Approved or gold words with no reading before or after the change that no <c>--expect-open</c> line names; they hold the gate. Empty when there is none; null when the report does not say.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? OpenWords { get; init; }

    /// <summary>Words declared with <c>--expect-open</c> that have no reading, as word, TAB, reason; they do not hold the gate.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? OpenWaivedWords { get; init; }

    /// <summary>Words declared with <c>--expect-open</c> that now have a reading; a note, not a failure.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? DeclaredOpenButRead { get; init; }

    /// <summary>Words declared with <c>--expect-capped</c> that stopped at the parser work limit, the memory limit or the compound depth (<c>expected-capped</c>), each as the word, a tab and its Before state (the limit it hit, <c>work-limit</c>, <c>memory-limit</c> or <c>compound-depth</c>, joined as <c>memory-limit+work-limit</c> when several reasons applied, a semicolon, then <c>capped before too</c>, <c>parsed before</c> or <c>no parse before</c>); they do not fail the gate.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ExpectedCappedWords { get; init; }

    /// <summary>Words declared with <c>--expect-capped</c> that were measured and did not stop on a parser budget (<c>declared-capped-but-parsed</c>); a note, not a failure.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? DeclaredCappedButParsed { get; init; }

    /// <summary>The reason declared with <c>--expect-work</c> for parser work above the limit, which then does not hold the gate; null when none applies.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedWorkReason { get; init; }

    /// <summary>The reason declared with <c>--expect-work</c> while parser work was not above the limit or not measured; a note, not a failure.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnusedWorkReason { get; init; }

    /// <summary>Words declared with <c>--expect-gain</c>, each with its status (<c>gained</c>, <c>not gained</c> or <c>already parsed</c>); reported only, they never change the gate.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GainTarget>? GainTargets { get; init; }

    /// <summary>The first <see cref="StoppedWordsShown"/> stopped cases in case-key then side order; <see cref="StoppedWordsTotal"/> counts them all.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialStoppedWord>? StoppedWords { get; init; }

    /// <summary>How many stopped cases the Trial had; the full list is the <c>stopped</c> rows of <c>proposal trial --out</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? StoppedWordsTotal { get; init; }

    /// <summary>How many words stopped at a limit Apply would refuse although the gate is green.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? StoppedRefusedWords { get; init; }

    /// <summary>How many of <see cref="StoppedRefusedWords"/> <c>--expect-capped</c> would excuse.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? StoppedDeclarableWords { get; init; }

    /// <summary>How many of <see cref="StoppedRefusedWords"/> stopped at the compound depth, which no limit changes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? StoppedDepthWords { get; init; }

    /// <summary>The project as <see cref="StoppedUnheldLine"/> writes it in a command; null writes a placeholder.</summary>
    [JsonIgnore]
    public string? StoppedProjectArg { get; init; }

    /// <summary>Why the stopped words Apply would refuse could not be read; said in words, never on the wire as a field.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? StoppedRefusalUnread { get; init; }

    /// <summary>That Apply will refuse a green Trial's Proposal for its stopped words, or null when it will not.</summary>
    public string? StoppedUnheldLine()
    {
        if (StoppedRefusalUnread is { } why)
            return "Motif could not read whether Apply would refuse the stopped words: " + why;
        if (Gate?.State != TrialGateState.Green || StoppedRefusedWords is not { } refused) return null;
        return $"Apply will refuse this Proposal ({Commands.RefusalCodes.ApplyNotReady}): {refused} word(s) were stopped " +
            "at a limit and the gate does not hold them." +
            StoppedWayOut(StoppedProjectArg ?? "<fwdata>", Pins.ProposalId, refused, StoppedDeclarableWords ?? 0,
                StoppedDepthWords ?? 0);
    }

    /// <summary>
    /// What gets past Apply's refusal of stopped words. A declaration is offered only for a stop that is intended.
    /// </summary>
    /// <param name="projectArg">The project as a command writes it.</param>
    /// <param name="proposalId">The Proposal.</param>
    /// <param name="refused">How many stopped words stand in the way.</param>
    /// <param name="declarable">How many of them <c>--expect-capped</c> would excuse.</param>
    /// <param name="atDepth">How many of them stopped at the compound depth, which no limit changes.</param>
    public static string StoppedWayOut(string projectArg, string proposalId, long refused, long declarable,
        long atDepth = 0) =>
        atDepth > 0 && atDepth >= refused
            ? $" {atDepth} of them stopped at {Responses.ParseEnding.DepthCause}. {Responses.ParseEnding.DepthWayOut}" +
              (declarable > 0
                  ? $" Declare with `motif proposal trial --project {projectArg} {proposalId} --refresh-report --expect-capped <file>`."
                  : "")
            : (atDepth > 0
                ? $" {atDepth} of them stopped at {Responses.ParseEnding.DepthCause}. {Responses.ParseEnding.DepthWayOut} For the others:"
                : "") +
        (declarable > 0
            ? $" For {declarable} of them, if the stop is intended, declare it with " +
              $"`motif proposal trial --project {projectArg} {proposalId} --refresh-report --expect-capped <file>`; " +
              "if it is not intended, fix the grammar or raise the limit and run the Trial again."
            : "") +
        (refused > declarable
            ? $" --expect-capped does not excuse {refused - declarable} of them, stopped by time or without a usable " +
              "result before or after: raise per-word-limit-ms in .motif.toml, or run the Trial again when the " +
              $"machine is quieter, with `motif trial --project {projectArg} {proposalId}`."
            : "");

    /// <summary>The most stopped cases a report summary names; a bound on an unbounded list.</summary>
    public const int StoppedWordsShown = 25;

    /// <summary>Intended losses declared after the Trial, kept apart from the list the Trial was queued with; null when none were.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialLossDeclarations? LossDeclarations { get; init; }

    /// <summary>What was declared on the saved Trial after it finished, and by whom; null when nothing was.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialLaterDeclaration>? LaterDeclarations { get; init; }

    /// <summary>What the change did to the words, counted at publishing; null on a report that did not count it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialChangeFacts? ChangeFacts { get; init; }

    /// <summary>
    /// Informational summary of words reading through senses or entries removed or gloss-shortened by the Proposal;
    /// null when the Proposal removes no entry/sense and drops no gloss part. Never gates Trial or Apply.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MeaningLossSummary? MeaningLosses { get; init; }

    /// <summary>
    /// Informational before/after match totals for approved analyses, keeping person and agent authorities separate;
    /// null when no approved analyses were measured.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApprovedAnalysisSummary? ApprovedMatches { get; init; }

    /// <summary>
    /// Informational summary of <c>invalid_shape</c> words grouped by grapheme cause; null when none occurred.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Parsing.UnsegmentableAuditSummary? Unsegmentable { get; init; }

    /// <summary>When this report was last produced again from its retained evidence and so made the one Apply judges; null when it never was. <c>CreatedUtc</c> is never overwritten.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JudgedUtc { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (HeldWords?.Any(item => item is null) == true || DoubledWords?.Any(item => item is null) == true || SplitListedWords?.Any(item => item is null) == true || PatternExcused?.Any(item => item?.Words is null) == true || ExpectedCappedWords?.Any(item => item is null) == true ||
            DeclaredCappedButParsed?.Any(item => item is null) == true || OpenWords?.Any(item => item is null) == true ||
            OpenWaivedWords?.Any(item => item is null) == true || DeclaredOpenButRead?.Any(item => item is null) == true || GainTargets?.Any(item => item is null) == true || StoppedWords?.Any(item => item is null) == true ||
            Schema is null ||
            ReportId is null ||
            ReportDigest is null ||
            Pins is null ||
            Freshness is null ||
            Summary is null ||
            FlagEvidence is null ||
            FlagEvidence.Any(item => item is null) ||
            Limitations is null ||
            Limitations.Any(item => item is null) ||
            Sections is null ||
            Sections.Any(item => item is null) ||
            Links is null ||
            Links.Any(item => item is null) ||
            FlagEvidence.Count != 5 ||
            FlagEvidence.Select(item => item.Id).Distinct().Count() != 5 ||
            Schema != "motif.proposal-review-report" ||
            SchemaVersion != 1)
            throw new JsonException("Invalid ReportView.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReportPins(
    [property: JsonRequired] string ProjectKey,
    [property: JsonRequired] string ProposalId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Label,
    [property: JsonRequired] string IntentDigest,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Revision,
    [property: JsonRequired] IReadOnlyList<PrerequisitePin> Prerequisites,
    [property: JsonRequired] string TrialJobId,
    [property: JsonRequired]
    [property: JsonConverter(typeof(ReviewBaselineTokenConverter))] BaselineToken BaselineToken,
    [property: JsonRequired] CandidatePin Candidate,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DryRunPin? DryRun,
    [property: JsonRequired] IReadOnlyList<CheckpointPin> Checkpoints,
    [property: JsonRequired] long SetCount,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? SetsDigest,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ExpectationsDigest,
    [property: JsonRequired] WarningCheckPins WarningCheckIds,
    [property: JsonRequired] IReadOnlyList<ParsimonyPair> ParsimonyPairs,
    [property: JsonRequired] string EvidenceManifestDigest,
    [property: JsonRequired] string AlgorithmVersion) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (ProjectKey is null ||
            ProposalId is null ||
            IntentDigest is null ||
            Prerequisites is null ||
            Prerequisites.Any(item => item is null) ||
            TrialJobId is null ||
            BaselineToken is null ||
            Candidate is null ||
            Checkpoints is null ||
            Checkpoints.Any(item => item is null) ||
            SetCount is < 0 or > 9007199254740991L ||
            WarningCheckIds is null ||
            ParsimonyPairs is null ||
            ParsimonyPairs.Any(item => item is null) ||
            EvidenceManifestDigest is null ||
            AlgorithmVersion is null)
            throw new JsonException("Invalid ReportPins.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PrerequisitePin(
    [property: JsonRequired] string ProposalId,
    [property: JsonRequired] string IntentDigest) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (ProposalId is null ||
            IntentDigest is null)
            throw new JsonException("Invalid PrerequisitePin.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CandidatePin(
    [property: JsonRequired] string Identity,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? GrammarDigest,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ModelFingerprint) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Identity is null)
            throw new JsonException("Invalid CandidatePin.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DryRunPin(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string EffectDigest,
    [property: JsonRequired] string FootprintDigest) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Id is null ||
            EffectDigest is null ||
            FootprintDigest is null)
            throw new JsonException("Invalid DryRunPin.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CheckpointPin(
    [property: JsonRequired] Side Side,
    [property: JsonRequired] IReadOnlyList<string> AssessmentIds,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Assessor,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ParserVersion,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ParserDigest,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? CounterSemantics,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ScopeDigest,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] TokeniserPin? Tokeniser) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (AssessmentIds is null ||
            AssessmentIds.Any(item => item is null))
            throw new JsonException("Invalid CheckpointPin.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TokeniserPin(
    [property: JsonRequired] string Name,
    [property: JsonRequired] string Version) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Name is null ||
            Version is null)
            throw new JsonException("Invalid TokeniserPin.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WarningCheckPins(
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Before,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? After) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate() { }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ParsimonyPair(
    [property: JsonRequired] string Group,
    [property: JsonRequired] string MeasureId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? BeforeReportId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? AfterReportId) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Group is null ||
            MeasureId is null)
            throw new JsonException("Invalid ParsimonyPair.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Freshness(
    [property: JsonRequired] FreshnessRelation Relation,
    [property: JsonRequired] IReadOnlyList<string> Reasons) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>What a reason means here, such as the parser paths probed and the fix for <c>parser-unavailable</c>; null when the reasons say it all.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Reasons is null ||
            Reasons.Any(item => item is null))
            throw new JsonException("Invalid Freshness.");
    }
}

/// <summary>Observed flags and measurements; missing evidence remains distinct from zero.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReviewSummary(
    [property: JsonRequired] string Notice,
    [property: JsonRequired] IReadOnlyList<FlagFact> Flags,
    [property: JsonRequired] IncompleteSummary Incomplete,
    [property: JsonRequired] WordformSummary Wordforms,
    [property: JsonRequired] ApprovedSummary Approved,
    [property: JsonRequired] CoverageSummary SampledTokens,
    [property: JsonRequired] CoverageSummary ParadigmCells,
    [property: JsonRequired] IReadOnlyList<ControlSummary> Controls,
    [property: JsonRequired] NegativeSummary Negatives,
    [property: JsonRequired] ParserWorkChange ParserWork,
    [property: JsonRequired] WarningSummary Warnings,
    [property: JsonRequired] IReadOnlyList<ParsimonySummary> Parsimony,
    [property: JsonRequired] EffectsSummary Effects,
    [property: JsonRequired] IReadOnlyList<SectionCount> SectionCounts) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>Attested and generated gains with the grammar size delta; absent from older reports.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GainSummary? Gains { get; init; }

    /// <summary>Each measured word's parser work before and after, for the words whose cost rose; absent from older reports.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParseCostSummary? ParseCost { get; init; }

    /// <summary>Reused versus parsed word counts for Before and After (plus any reuse-refused reason); absent from older reports.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParseReuseSummary? ParseReuse { get; init; }

    /// <summary>The same-shape groups among the variants the Proposal adds; absent from older reports.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("ruleAttempts")]
    public SameShapeSummary? SameShapes { get; init; }

    /// <summary>
    /// PanGloss's shadowed alternates in the post-Proposal grammar, definite and maybe; absent when the grammar check did not
    /// run, and carrying a limitation when the installed PanGloss cannot report them. Advisory.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.ShadowedAlternatesReport? ShadowedAlternates { get; init; }

    /// <summary>The advisory Guide check of the post-Proposal project (ADR 0005); absent when it could not run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.GdrCheckResponse? GdrSync { get; init; }

    /// <summary>One line naming the words that stand in no Text any more; absent when the change leaves none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WordsInNoText { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Notice is null ||
            Flags is null ||
            Flags.Any(item => item is null) ||
            Incomplete is null ||
            Wordforms is null ||
            Approved is null ||
            SampledTokens is null ||
            ParadigmCells is null ||
            Controls is null ||
            Controls.Any(item => item is null) ||
            Negatives is null ||
            ParserWork is null ||
            Warnings is null ||
            Parsimony is null ||
            Parsimony.Any(item => item is null) ||
            Effects is null ||
            SectionCounts is null ||
            SectionCounts.Any(item => item is null) ||
            Flags.Select(item => item.Id).Distinct().Count() != Flags.Count ||
            Flags.Select(item => (int)item.Id).Where((value, index) => index > 0 && value < (int)Flags[index - 1].Id).Any() ||
            Notice != "No red flags means only 'not bad', never 'good'.")
            throw new JsonException("Invalid ReviewSummary.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WordformSummary(
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Requested,
    [property: JsonRequired] Coverage Before,
    [property: JsonRequired] Coverage After,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? NewNoParseWords,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? NewApprovedLossWords) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>Words only this Trial's declarations name, kept out of <see cref="Requested"/> and coverage; absent when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeclaredOnlySummary? DeclaredOnly { get; init; }

    /// <summary>
    /// Sorted words (NFC) only this Trial's declarations name, in no kept word set or project wordform.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UntrackedDeclaredWords { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Requested is < 0 or > 9007199254740991L ||
            Before is null ||
            After is null ||
            NewNoParseWords is < 0 or > 9007199254740991L ||
            NewApprovedLossWords is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid WordformSummary.");
    }
}

/// <summary>Counts words named only by this Trial's declaration files, in no corpus, word set or project wordform.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeclaredOnlySummary(
    [property: JsonRequired] long Count,
    [property: JsonRequired] long BeforeParsed,
    [property: JsonRequired] long AfterParsed) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Count is < 0 or > 9007199254740991L ||
            BeforeParsed is < 0 or > 9007199254740991L ||
            AfterParsed is < 0 or > 9007199254740991L ||
            BeforeParsed > Count ||
            AfterParsed > Count)
            throw new JsonException("Invalid DeclaredOnlySummary.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApprovedSummary(
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Expected,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? BeforeMatched,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? AfterMatched,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? NewlyLostReadings,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? UnknownAfter) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Expected is < 0 or > 9007199254740991L ||
            BeforeMatched is < 0 or > 9007199254740991L ||
            AfterMatched is < 0 or > 9007199254740991L ||
            NewlyLostReadings is < 0 or > 9007199254740991L ||
            UnknownAfter is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid ApprovedSummary.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CoverageSummary(
    [property: JsonRequired] long SetCount,
    [property: JsonRequired] Coverage Before,
    [property: JsonRequired] Coverage After,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? DeltaPoints) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (SetCount is < 0 or > 9007199254740991L ||
            Before is null ||
            After is null ||
            (DeltaPoints is double deltaPointsValue && !double.IsFinite(deltaPointsValue)))
            throw new JsonException("Invalid CoverageSummary.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ControlSummary(
    [property: JsonRequired] string Role,
    [property: JsonRequired] long SetCount,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? WordCount,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? ExpectedReadingCount,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? LostReadings,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? AdditionalReadings,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? UnresolvedExpectations) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Role is null ||
            SetCount is < 0 or > 9007199254740991L ||
            WordCount is < 0 or > 9007199254740991L ||
            ExpectedReadingCount is < 0 or > 9007199254740991L ||
            LostReadings is < 0 or > 9007199254740991L ||
            AdditionalReadings is < 0 or > 9007199254740991L ||
            UnresolvedExpectations is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid ControlSummary.");
    }
}

/// <summary>One never-form that newly parsed and the negative word sets that hold it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NewlyAcceptedNegativeWord(
    [property: JsonRequired] string Word,
    [property: JsonRequired] IReadOnlyList<string> SetIds) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (string.IsNullOrEmpty(Word) || SetIds is null || SetIds.Any(id => string.IsNullOrEmpty(id)))
            throw new JsonException("Invalid NewlyAcceptedNegativeWord.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NegativeSummary(
    [property: JsonRequired] long SetCount,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? NewlyAcceptedWords,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? AlreadyAcceptedWords,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? UnknownWords) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>Never-forms that newly parsed and the negative sets holding each; absent when none or when the report predates this field.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NewlyAcceptedNegativeWord>? NewlyAccepted { get; init; }

    /// <summary>Never-forms that parsed before the change and no longer parse after it; absent when the report predates this field.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NewlyRejectedWords { get; init; }

    /// <summary>The words counted in <see cref="NewlyRejectedWords"/>; absent when none or when the report predates this field.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? NewlyRejected { get; init; }

    /// <summary>The words counted in <see cref="AlreadyAcceptedWords"/>; absent when none or when the report predates this field.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AlreadyAccepted { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (SetCount is < 0 or > 9007199254740991L ||
            NewlyAcceptedWords is < 0 or > 9007199254740991L ||
            AlreadyAcceptedWords is < 0 or > 9007199254740991L ||
            UnknownWords is < 0 or > 9007199254740991L ||
            NewlyRejectedWords is < 0 or > 9007199254740991L ||
            NewlyAccepted is { } newlyAccepted && newlyAccepted.Any(item => item is null) ||
            NewlyRejected is { } rejected && rejected.Any(item => item is null) ||
            AlreadyAccepted is { } accepted && accepted.Any(item => item is null))
            throw new JsonException("Invalid NegativeSummary.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NewWarning(
    [property: JsonRequired] string Code,
    [property: JsonRequired] string Severity,
    [property: JsonRequired] string Description,
    [property: JsonRequired] IReadOnlyList<string> SubjectIds) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Code is null || Severity is null || Description is null ||
            SubjectIds is null || SubjectIds.Any(item => item is null))
            throw new JsonException("Invalid NewWarning.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WarningSummary(
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? NewCount,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? ResolvedCount,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? PreExistingCount) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>The maximum number of new warnings named in <see cref="Added"/>.</summary>
    public const int MaxAddedShown = 50;

    /// <summary>Why the counts are null; absent when they are integers, so null never reads as zero.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Unavailable { get; init; }

    /// <summary>Up to <see cref="MaxAddedShown"/> new warnings with their code, text and affected objects; omitted when none or unavailable.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NewWarning>? Added { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (NewCount is < 0 or > 9007199254740991L ||
            ResolvedCount is < 0 or > 9007199254740991L ||
            PreExistingCount is < 0 or > 9007199254740991L ||
            Added is { } added && added.Any(item => item is null))
            throw new JsonException("Invalid WarningSummary.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ParsimonySummary(
    [property: JsonRequired] string Group,
    [property: JsonRequired] string MeasureId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? NewFindings,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? ResolvedFindings,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? EvidenceChangedFindings,
    [property: JsonRequired] string Unit,
    [property: JsonRequired] EvidenceState EvidenceState) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Group is null ||
            MeasureId is null ||
            NewFindings is < 0 or > 9007199254740991L ||
            ResolvedFindings is < 0 or > 9007199254740991L ||
            EvidenceChangedFindings is < 0 or > 9007199254740991L ||
            Unit is null)
            throw new JsonException("Invalid ParsimonySummary.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EffectsSummary(
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? ChangeCount,
    [property: JsonRequired] bool DryRunAvailable) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (ChangeCount is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid EffectsSummary.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SectionCount(
    [property: JsonRequired] string Section,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Total,
    [property: JsonRequired] string Unit,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Available) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Section is null ||
            Total is < 0 or > 9007199254740991L ||
            Unit is null ||
            Available is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid SectionCount.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FlagFact(
    [property: JsonRequired] ReviewFlagId Id,
    [property: JsonRequired] string Text,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? WordCount,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? ReadingCount,
    [property: JsonRequired] EvidenceState EvidenceState,
    [property: JsonRequired] IReadOnlyList<string> SectionIds,
    [property: JsonRequired] IReadOnlyList<string> SampleEventIds,
    [property: JsonRequired] FlagFacts Facts) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Text is null ||
            WordCount is < 0 or > 9007199254740991L ||
            ReadingCount is < 0 or > 9007199254740991L ||
            SectionIds is null ||
            SectionIds.Any(item => item is null) ||
            SampleEventIds is null ||
            SampleEventIds.Any(item => item is null) ||
            Facts is null ||
            SampleEventIds.Count > 5 ||
            (Id == ReviewFlagId.NewWordFailures && Facts is not NewWordFacts) ||
            (Id == ReviewFlagId.ConfirmedReadingsLost && Facts is not ReadingLossFacts) ||
            (Id == ReviewFlagId.KnownNonwordsNowAccepted && Facts is not NegativeFacts) ||
            (Id == ReviewFlagId.ParserWorkIncrease && Facts is not ParserWorkChange) ||
            (Id == ReviewFlagId.NewWarningsOrParsimony && Facts is not NewFindingFacts))
            throw new JsonException("Invalid FlagFact.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NewWordFacts(
    [property: JsonRequired] long NoParseWords,
    [property: JsonRequired] long LostApprovedWords,
    [property: JsonRequired] long OverlapWords) : FlagFacts, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string Kind { get; init; } = "word-failures";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (NoParseWords is < 0 or > 9007199254740991L ||
            LostApprovedWords is < 0 or > 9007199254740991L ||
            OverlapWords is < 0 or > 9007199254740991L ||
            Kind != "word-failures")
            throw new JsonException("Invalid NewWordFacts.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReadingLossFacts(
    [property: JsonRequired] long UniqueReadings,
    [property: JsonRequired] long ApprovedConfirmed,
    [property: JsonRequired] long ReferenceConfirmed,
    [property: JsonRequired] long OverlapConfirmed,
    [property: JsonRequired] long OverlapWithWordFailures) : FlagFacts, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string Kind { get; init; } = "reading-loss";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (UniqueReadings is < 0 or > 9007199254740991L ||
            ApprovedConfirmed is < 0 or > 9007199254740991L ||
            ReferenceConfirmed is < 0 or > 9007199254740991L ||
            OverlapConfirmed is < 0 or > 9007199254740991L ||
            OverlapWithWordFailures is < 0 or > 9007199254740991L ||
            Kind != "reading-loss")
            throw new JsonException("Invalid ReadingLossFacts.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NegativeFacts(
    [property: JsonRequired] long Words,
    [property: JsonRequired] long Memberships,
    [property: JsonRequired] IReadOnlyList<string> SetIds) : FlagFacts, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string Kind { get; init; } = "negative-accepted";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Words is < 0 or > 9007199254740991L ||
            Memberships is < 0 or > 9007199254740991L ||
            SetIds is null ||
            SetIds.Any(item => item is null) ||
            Kind != "negative-accepted")
            throw new JsonException("Invalid NegativeFacts.");
    }
}

/// <summary>A word the parser worked harder on after the change.</summary>
/// <param name="Word">The word.</param>
/// <param name="Before">Its parser work before.</param>
/// <param name="After">Its parser work after.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ParserWorkWord(
    [property: JsonRequired] string Word, [property: JsonRequired] long Before, [property: JsonRequired] long After);

/// <summary>The words a parser work sum leaves out, each counted once under why.</summary>
/// <param name="Stopped">A limit stopped the search on either side, and the word is not one of <paramref name="StoppedOnlyAfter"/>.</param>
/// <param name="StoppedOnlyAfter">The word finished before and a limit stopped it after, so it got more costly by an unknown amount.</param>
/// <param name="NoAnswer">No limit stopped a side, and the parser still gave no answer for it.</param>
/// <param name="NoBaseline">The before side did not parse the word.</param>
/// <param name="NotMeasured">The after side did not parse the word.</param>
/// <param name="NoCount">A side recorded no parser work for the word.</param>
/// <param name="Screened">The sound screen rejected the word on a side, so that side never searched it.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ParserWorkLeftOut(
    [property: JsonRequired] int Stopped, [property: JsonRequired] int StoppedOnlyAfter,
    [property: JsonRequired] int NoAnswer, [property: JsonRequired] int NoBaseline,
    [property: JsonRequired] int NotMeasured, [property: JsonRequired] int NoCount, int Screened = 0)
{
    /// <summary>Every word left out.</summary>
    [JsonIgnore]
    public int Total => Stopped + StoppedOnlyAfter + NoAnswer + NoBaseline + NotMeasured + NoCount + Screened;
}

/// <summary>
/// Parser work before and after over the words whose search finished on both sides. A report saved before these fields
/// reads with no word compared.
/// </summary>
// Saved reports carry the earlier fields of this figure, and approvals and Apply still read them.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
public sealed record ParserWorkChange : FlagFacts
{
    /// <summary>The ratio of after to before past which <see cref="OverLimit"/> is true and a Trial holds.</summary>
    public const double Limit = 1.5;

    /// <summary>The most words <see cref="LargestIncreases"/> names.</summary>
    public const int ListedWords = 5;

    /// <summary>The discriminator of these facts.</summary>
    [JsonRequired]
    public string Kind { get; init; } = "parser-work";

    /// <summary>The words summed.</summary>
    public int WordsCompared { get; init; }

    /// <summary>How many of them took more work.</summary>
    public int WordsWithIncrease { get; init; }

    /// <summary>The before work over the words compared.</summary>
    public long WorkBefore { get; init; }

    /// <summary>The after work over the same words.</summary>
    public long WorkAfter { get; init; }

    /// <summary>After divided by before, such as 1.72; null when there is no before work to divide by.</summary>
    public double? Ratio { get; init; }

    /// <summary>The ratio the limit is judged by.</summary>
    public double LimitRatio { get; init; } = Limit;

    /// <summary>Whether the limit of <see cref="LimitRatio"/> was passed; null when that was not measured: with no ratio, or
    /// under the limit while a word that had a Reading or finished before was stopped after.</summary>
    public bool? OverLimit { get; init; }

    /// <summary>The words not summed.</summary>
    public ParserWorkLeftOut LeftOut { get; init; } = new(0, 0, 0, 0, 0, 0);

    /// <summary>Whether a rule did not load on a side, so the work is that of the grammar without it.</summary>
    public bool GrammarLoadedInPart { get; init; }

    /// <summary>The compared words whose work rose most.</summary>
    public IReadOnlyList<ParserWorkWord> LargestIncreases { get; init; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NewFindingFacts(
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Warnings,
    [property: JsonRequired] IReadOnlyList<FindingCount> Parsimony) : FlagFacts, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string Kind { get; init; } = "new-findings";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Warnings is < 0 or > 9007199254740991L ||
            Parsimony is null ||
            Parsimony.Any(item => item is null) ||
            Kind != "new-findings")
            throw new JsonException("Invalid NewFindingFacts.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FindingCount(
    [property: JsonRequired] string MeasureId,
    [property: JsonRequired] long Findings,
    [property: JsonRequired] string Unit) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (MeasureId is null ||
            Findings is < 0 or > 9007199254740991L ||
            Unit is null)
            throw new JsonException("Invalid FindingCount.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FlagEvidence(
    [property: JsonRequired] ReviewFlagId Id,
    [property: JsonRequired] EvidenceState State,
    [property: JsonRequired] IReadOnlyList<string> Reasons,
    [property: JsonRequired] long ObservedEvents) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Reasons is null ||
            Reasons.Any(item => item is null) ||
            ObservedEvents is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid FlagEvidence.");
    }
}

/// <summary>A rate with its denominator, unknown cases and precision rather than an acceptance target.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Coverage(
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Numerator,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Denominator,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? KnownNoMatch,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Unknown,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? Percent,
    [property: JsonRequired] CoveragePrecision Precision,
    [property: JsonRequired] IReadOnlyList<string> ReasonCodes) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Numerator is < 0 or > 9007199254740991L ||
            Denominator is < 0 or > 9007199254740991L ||
            KnownNoMatch is < 0 or > 9007199254740991L ||
            Unknown is < 0 or > 9007199254740991L ||
            (Percent is double percentValue && !double.IsFinite(percentValue)) ||
            ReasonCodes is null ||
            ReasonCodes.Any(item => item is null))
            throw new JsonException("Invalid Coverage.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IncompleteSummary(
    [property: JsonRequired] string Label,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? RequiredCases,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? AffectedWords,
    [property: JsonRequired] IncompleteSide Before,
    [property: JsonRequired] IncompleteSide After,
    [property: JsonRequired] IReadOnlyList<RunInterruption> RunInterruptions,
    [property: JsonRequired] long EvidenceGapCount) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Label is null ||
            RequiredCases is < 0 or > 9007199254740991L ||
            AffectedWords is < 0 or > 9007199254740991L ||
            Before is null ||
            After is null ||
            RunInterruptions is null ||
            RunInterruptions.Any(item => item is null) ||
            EvidenceGapCount is < 0 or > 9007199254740991L ||
            Label != "Incomplete")
            throw new JsonException("Invalid IncompleteSummary.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IncompleteSide(
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? NotMeasured,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Stopped,
    [property: JsonRequired] IReadOnlyList<IncompleteReason> Reasons) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (NotMeasured is < 0 or > 9007199254740991L ||
            Stopped is < 0 or > 9007199254740991L ||
            Reasons is null ||
            Reasons.Any(item => item is null))
            throw new JsonException("Invalid IncompleteSide.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IncompleteReason(
    [property: JsonRequired] string Reason,
    [property: JsonRequired] long Cases) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Reason is null ||
            Cases is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid IncompleteReason.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RunInterruption(
    [property: JsonRequired] string JobId,
    [property: JsonRequired] string Code,
    [property: JsonRequired] Side Side,
    [property: JsonRequired] string ScopeDigest,
    [property: JsonRequired] long AttributedStoppedCases,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? UnmeasuredCases) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (JobId is null ||
            Code is null ||
            ScopeDigest is null ||
            AttributedStoppedCases is < 0 or > 9007199254740991L ||
            UnmeasuredCases is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid RunInterruption.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Limitation(
    [property: JsonRequired] string Code,
    [property: JsonRequired] IReadOnlyList<string> SectionIds,
    [property: JsonRequired] string Text,
    [property: JsonRequired] IReadOnlyList<string> EvidenceRefs) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Code is null ||
            SectionIds is null ||
            SectionIds.Any(item => item is null) ||
            Text is null ||
            EvidenceRefs is null ||
            EvidenceRefs.Any(item => item is null))
            throw new JsonException("Invalid Limitation.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReadTarget(
    [property: JsonRequired] TargetKind Kind,
    [property: JsonRequired] string Name,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Uri,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Tool,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ReadArguments? Arguments) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Name is null ||
            (Kind == TargetKind.Resource && (Uri is null || Tool is not null || Arguments is not null)) ||
            (Kind == TargetKind.Tool && (Uri is not null || Tool is null || Arguments is null)))
            throw new JsonException("Invalid ReadTarget.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SectionView(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Label,
    [property: JsonRequired] string Definition,
    [property: JsonRequired] string ScopeDigest,
    [property: JsonRequired] SectionCounts Counts,
    [property: JsonRequired] IReadOnlyList<CauseGroup> Groups,
    [property: JsonRequired] IReadOnlyList<Limitation> Limitations,
    [property: JsonRequired] IReadOnlyList<ReadTarget> Links) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Id is null ||
            Label is null ||
            Definition is null ||
            ScopeDigest is null ||
            Counts is null ||
            Groups is null ||
            Groups.Any(item => item is null) ||
            Limitations is null ||
            Limitations.Any(item => item is null) ||
            Links is null ||
            Links.Any(item => item is null))
            throw new JsonException("Invalid SectionView.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SectionCounts(
    [property: JsonRequired] string Unit,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Total,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Observed,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Unknown) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Unit is null ||
            Total is < 0 or > 9007199254740991L ||
            Observed is < 0 or > 9007199254740991L ||
            Unknown is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid SectionCounts.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CauseGroup(
    [property: JsonRequired] string Cause,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Count,
    [property: JsonRequired] string Unit,
    [property: JsonRequired] IReadOnlyList<ReviewRow> Samples,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Remaining,
    [property: JsonRequired] ReadTarget Link) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>The number of sampled positions represented by the affected forms in this group.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SamplePositionsTotal { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (SamplePositionsTotal is < 0 or > 9007199254740991L || Cause is null ||
            Count is < 0 or > 9007199254740991L ||
            Unit is null ||
            Samples is null ||
            Samples.Any(item => item is null) ||
            Remaining is < 0 or > 9007199254740991L ||
            Link is null)
            throw new JsonException("Invalid CauseGroup.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReviewPage(
    [property: JsonRequired] string Section,
    [property: JsonRequired] string FilterDigest,
    [property: JsonRequired] string Unit,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? TotalInSection,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? TotalMatching,
    [property: JsonRequired] long Returned,
    [property: JsonRequired] long Limit,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? NextCursor,
    [property: JsonRequired] ListAvailability ListAvailability,
    [property: JsonRequired] IReadOnlyList<ReviewRow> Items) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Section is null ||
            FilterDigest is null ||
            Unit is null ||
            TotalInSection is < 0 or > 9007199254740991L ||
            TotalMatching is < 0 or > 9007199254740991L ||
            Returned is < 0 or > 9007199254740991L ||
            Limit is < 0 or > 9007199254740991L ||
            Items is null ||
            Items.Any(item => item is null) ||
            Limit is < 1 or > 200 ||
            Returned > Limit ||
            Items.Count != Returned)
            throw new JsonException("Invalid ReviewPage.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NoTrialResult(
    [property: JsonRequired] string ProposalId,
    [property: JsonRequired] IReadOnlyList<ReadTarget> Next) : TrialReviewResult, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string State { get; init; } = "no-trial";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (ProposalId is null ||
            Next is null ||
            Next.Any(item => item is null) ||
            State != "no-trial")
            throw new JsonException("Invalid NoTrialResult.");
    }
}

/// <summary>The Trial facts a Receipt keeps, because Apply removes the Trial's rows.</summary>
/// <param name="JobId">The Trial's job id.</param>
/// <param name="Standing">Where the Trial stood at Apply.</param>
/// <param name="Reason">Why it needed another try; null otherwise.</param>
/// <param name="Gate">The report's gate, as <c>gate.state</c> writes it; null when the Trial had no report.</param>
/// <param name="CompletedUtc">When the Trial finished; null when it had not.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record KeptTrial(
    [property: JsonRequired] string JobId,
    [property: JsonRequired] string Standing,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Reason,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Gate,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? CompletedUtc);

/// <summary>An applied Proposal, whose Trial is read from what its Receipt kept.</summary>
/// <param name="ProposalId">The Proposal.</param>
/// <param name="AppliedUtc">When it was applied; null when it has no readable Receipt.</param>
/// <param name="ReceiptId">The Receipt of the Apply; null when there is none.</param>
/// <param name="Trial">The Trial facts the Receipt kept; null when it keeps none.</param>
/// <param name="Note">What can no longer be read, in words.</param>
/// <param name="Next">Where the Receipt is read.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AppliedTrialResult(
    [property: JsonRequired] string ProposalId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? AppliedUtc,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ReceiptId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] KeptTrial? Trial,
    [property: JsonRequired] string Note,
    [property: JsonRequired] IReadOnlyList<ReadTarget> Next) : TrialReviewResult, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string State { get; init; } = "proposal-applied";

    /// <summary>What <c>--force</c> went past at Apply; absent when the Apply was not forced.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.AppliedForce? Forced { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (ProposalId is null ||
            Note is null ||
            Next is null ||
            Next.Any(item => item is null) ||
            State != "proposal-applied")
            throw new JsonException("Invalid AppliedTrialResult.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PendingTrialResult(
    [property: JsonRequired] string ProposalId,
    [property: JsonRequired] string JobId,
    [property: JsonRequired] string JobState,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ReportView? Report,
    [property: JsonRequired] IReadOnlyList<ReadTarget> Next) : TrialReviewResult, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string State { get; init; } = "pending";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (ProposalId is null ||
            JobId is null ||
            JobState is null ||
            Next is null ||
            Next.Any(item => item is null) ||
            State != "pending")
            throw new JsonException("Invalid PendingTrialResult.");
    }
}

/// <summary>The selected Trial job and the identity of its saved report, when available.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialJobResult(
    [property: JsonRequired] string ProposalId,
    [property: JsonRequired] string JobId,
    [property: JsonRequired] JobStatus JobStatus,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ReportId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ReportDigest)
    : TrialReviewResult, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string State { get; init; } = "job";

    /// <summary>The Affected Set the job froze, as the report and receipt state it; read by <c>--latest</c>, null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.TrialAffected? Affected { get; init; }

    /// <summary>The builds that made the Trial, null until it finishes; read by <c>--latest</c>, null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.TrialBuild? Build { get; init; }

    /// <summary>The canary the job drew, as the report and receipt state it; read by <c>--latest</c>, null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.TrialCanary? Canary { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (ProposalId is null || JobId is null || !Enum.IsDefined(JobStatus) || State != "job" ||
            (ReportId is null) != (ReportDigest is null))
            throw new JsonException("Invalid TrialJobResult.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AvailableTrialResult(
    [property: JsonRequired] ReportView Report) : TrialReviewResult, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string State { get; init; } = "report";

    /// <summary>The saved Trial verdict, shared by waited results and subsequent report reads.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialGate? Gate { get; init; }

    /// <summary>The newest word-list Trial of this Proposal that is newer than the shown Trial; it never gates and is listed apart.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LatestWorkingSetTrial { get; init; }

    /// <summary>The Trial's Alerts, raised from the project as it stands when read; set only on a waited Trial's answer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.Nodes.JsonObject? Alerts { get; init; }

    /// <summary>Seconds from the Trial command's start to its end.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TotalSeconds { get; init; }

    /// <summary>Where <see cref="TotalSeconds"/> went.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SIL.Motif.Contract.Responses.TrialPhase>? Phases { get; init; }

    /// <summary>Why a kept before side was refused and parsed again.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BeforeParsedAgain { get; init; }

    /// <summary>Total non-overlapping seconds the Trial spent waiting for parser or small-lane slots.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ParserWaitSeconds { get; init; }

    /// <summary>Guidance-only size context: running words changed, largest open issue, and finished Drafts that could join it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.SizeGuidance? SizeGuidance { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Report is null ||
            State != "report")
            throw new JsonException("Invalid AvailableTrialResult.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReadArguments(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Proposal = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Action = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Job = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Report = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DetailLevel? Detail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Section = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Set = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Outcome = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReviewFlagId? Flag = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Filter = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Word = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Case = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Side? Side = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Trace = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cursor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Limit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Words = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WordsFile = null,
    [property: JsonPropertyName("negative_words")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? NegativeWords = null,
    [property: JsonPropertyName("review_sets")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ReviewSets = null,
    [property: JsonPropertyName("wait_seconds")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? WaitSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Difference = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Offset = null,
    [property: JsonPropertyName("proposal_id")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProposalId = null,
    [property: JsonPropertyName("report_id")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReportId = null) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    internal void Validate()
    {
        if (Limit is < 1 or > 200 || Offset is < 0 or > 9007199254740991L || WaitSeconds is < 1 or > 300 ||
            Action is not null and not ("run" or "read" or "refresh-report") ||
            Filter is not null and not ("all" or "changed" or "unchanged" or "review" or "incomplete") ||
            (Words is not null && WordsFile is not null) || (Job is not null && Report is not null) ||
            (Word is not null && Case is not null) || (Trace == true && Word is null && Case is null) ||
            (Words?.Any(string.IsNullOrWhiteSpace) ?? false) || (NegativeWords?.Any(string.IsNullOrWhiteSpace) ?? false) ||
            (ReviewSets?.Any(string.IsNullOrWhiteSpace) ?? false))
            throw new JsonException("Invalid read target arguments.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetEvidencePin(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Role,
    [property: JsonRequired] string MembershipDigest,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ExpectationDigest) : EvidencePin, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string Kind { get; init; } = "set";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Id is null ||
            Role is null ||
            MembershipDigest is null ||
            Kind != "set")
            throw new JsonException("Invalid SetEvidencePin.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScopeEvidencePin(
    [property: JsonRequired] string ScopeDigest,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Assessor,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ParserDigest,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? CounterSemantics) : EvidencePin, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string Kind { get; init; } = "scope";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (ScopeDigest is null ||
            Kind != "scope")
            throw new JsonException("Invalid ScopeEvidencePin.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CheckpointEvidencePin(
    [property: JsonRequired] Side Side,
    [property: JsonRequired] IReadOnlyList<string> AssessmentIds,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ScopeDigest) : EvidencePin, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string Kind { get; init; } = "checkpoint";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (AssessmentIds is null ||
            AssessmentIds.Any(item => item is null) ||
            Kind != "checkpoint")
            throw new JsonException("Invalid CheckpointEvidencePin.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExpectationEvidencePin(
    [property: JsonRequired] string Id,
    [property: JsonRequired] ReferenceAuthority Reference,
    [property: JsonRequired] string ActorId,
    [property: JsonRequired] string RevisionId) : EvidencePin, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string Kind { get; init; } = "expectation";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Id is null ||
            ActorId is null ||
            RevisionId is null ||
            Kind != "expectation")
            throw new JsonException("Invalid ExpectationEvidencePin.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CheckEvidencePin(
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? BeforeId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? AfterId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Digest) : EvidencePin, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string Kind { get; init; } = "check";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Kind != "check")
            throw new JsonException("Invalid CheckEvidencePin.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ParsimonyEvidencePin(
    [property: JsonRequired] string Group,
    [property: JsonRequired] string MeasureId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? BeforeReportId,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? AfterReportId) : EvidencePin, IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonRequired]
    public string Kind { get; init; } = "parsimony";

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Group is null ||
            MeasureId is null ||
            Kind != "parsimony")
            throw new JsonException("Invalid ParsimonyEvidencePin.");
    }
}

/// <summary>
/// The intended losses a report was judged with, split by when the author declared them. A bare start-time word excuses
/// every loss of that word. Any other line excuses a word only when the evidence shows it lost all its Readings (a bare
/// <c>word</c>) or lost exactly the Readings named (<c>word</c>, TAB, analysis id).
/// </summary>
/// <param name="StartTime">The words the Trial was queued with, from <c>--expect-loss</c>, each with its analysis id when it named one.</param>
/// <param name="AfterTrial">The lines declared after the Trial, as given.</param>
/// <param name="AfterTrialExcused">The words the retained evidence let through, of <paramref name="AfterTrial"/> and the start-time lines that name an id.</param>
/// <param name="AfterTrialRefused">Each of those words the evidence did not let through, as word, TAB, reason.</param>
/// <param name="DeclaredUtc">When the after-the-Trial declaration was first made; when none was, when the Trial was queued.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialLossDeclarations(
    [property: JsonRequired] IReadOnlyList<string> StartTime,
    [property: JsonRequired] IReadOnlyList<string> AfterTrial,
    [property: JsonRequired] IReadOnlyList<string> AfterTrialExcused,
    [property: JsonRequired] IReadOnlyList<string> AfterTrialRefused,
    [property: JsonRequired] string DeclaredUtc);

/// <summary>The kinds of <see cref="TrialLaterDeclaration"/>.</summary>
public static class TrialDeclarationKinds
{
    /// <summary>Intended losses, from <c>--expect-loss</c>.</summary>
    public const string Loss = "loss";

    /// <summary>Intended second readings, from <c>--expect-gold-doubled</c>.</summary>
    public const string GoldDoubled = "gold-doubled";

    /// <summary>Words expected to stop on a parser budget, from <c>--expect-capped</c>.</summary>
    public const string ExpectedCapped = "expected-capped";

    /// <summary>Causes of lost gold-word readings declared as intended.</summary>
    public const string LostReading = "lost-reading";

    /// <summary>Words meant to stay without a reading, from <c>--expect-open</c>.</summary>
    public const string Open = "open";

    /// <summary>The reason for a meant rise in parser work, from <c>--expect-work</c>.</summary>
    public const string ExpectedWork = "expected-work";

    /// <summary>The reason for accepting new second readings that split a listed word, from <c>--expect-split-listed</c>.</summary>
    public const string ExpectedSplitListed = "expected-split-listed";
}

/// <summary>The lines one refresh declared on a finished Trial for one kind.</summary>
/// <param name="Kind">One of <see cref="TrialDeclarationKinds"/>.</param>
/// <param name="DeclaredBy">The identity that declared them.</param>
/// <param name="DeclaredUtc">When they were declared, after the Trial had finished.</param>
/// <param name="Lines">The declared lines, each new to the report: a word, a word, TAB and analysis id, or a word, TAB and reason.</param>
/// <param name="NotMeasured">The declared words of which the Trial measured no case.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialLaterDeclaration(
    [property: JsonRequired] string Kind,
    [property: JsonRequired] string DeclaredBy,
    [property: JsonRequired] string DeclaredUtc,
    [property: JsonRequired] IReadOnlyList<string> Lines,
    [property: JsonRequired] IReadOnlyList<string> NotMeasured);

/// <summary>The words one ambiguity pattern excused from a doubled-word hold.</summary>
/// <param name="PatternId">The pattern item's id.</param>
/// <param name="Name">The pattern's name.</param>
/// <param name="WordCount">How many words it excused.</param>
/// <param name="Words">The first <see cref="TrialGateEvaluation.MaxNamedHeldWords"/> of them in ordinal order.</param>
public sealed record TrialPatternExcused(string PatternId, string Name, int WordCount, IReadOnlyList<string> Words);
