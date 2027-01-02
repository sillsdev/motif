using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>One timed step of a Trial, as its receipt records it.</summary>
/// <param name="Name">One of <see cref="TrialPhaseNames"/>; the names are stable so later measurements compare.</param>
/// <param name="Seconds">Wall seconds the step took, or 0 when it did not run.</param>
public sealed record TrialPhase(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("seconds")] double Seconds)
{
    /// <summary>Why the step cost what it did: <see cref="TrialPhaseNames.Reused"/> or <see cref="TrialPhaseNames.NotRun"/>.</summary>
    [JsonPropertyName("note"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }

    /// <summary>Where a value the step used came from, such as the time limit an earlier measurement of this Baseline set.</summary>
    [JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    /// <summary>How many words a second pass took; null for every other phase.</summary>
    [JsonPropertyName("words"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Words { get; init; }

    /// <summary>Why a kept before side was refused and parsed again; only on <see cref="TrialPhaseNames.ParseBefore"/>.</summary>
    [JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    /// <summary>How many LibLCM project loads occurred during this phase; populated on <see cref="TrialPhaseNames.CliPrequeue"/>.</summary>
    [JsonPropertyName("projectLoads"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ProjectLoads { get; init; }

    /// <summary>Schema-additive sub-stage wall timings in seconds; populated on <see cref="TrialPhaseNames.CliPrequeue"/> and <see cref="TrialPhaseNames.ReportPublish"/>. Nested stages such as <c>liblcm-load</c> and <c>file-copy</c> may overlap enclosing stages.</summary>
    [JsonPropertyName("stages"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, double>? Stages { get; init; }

    /// <summary>Schema-additive work counts performed during this phase (for example <c>parserProcesses</c>, <c>wordsParsed</c>, <c>wordsScreened</c>, <c>screenQueries</c>, or <c>rows</c>, <c>statements</c>, <c>readingsBuilt</c>, <c>casesRead</c> on <see cref="TrialPhaseNames.ReportPublish"/>).</summary>
    [JsonPropertyName("counts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, long>? Counts { get; init; }
}

/// <summary>The stable names of a Trial's phases, in the order they happen.</summary>
public static class TrialPhaseNames
{
    /// <summary>The CLI's work before the Trial is queued, without the before-side parse.</summary>
    public const string CliPrequeue = "cli-prequeue";

    /// <summary>The before-side parse, or its reuse from an earlier Trial on the same Baseline, words and parser.</summary>
    public const string ParseBefore = "parse-before";

    /// <summary>The before side's second pass over unfinished words; part of <see cref="ParseBefore"/>.</summary>
    public const string SecondPassBefore = "second-pass-before";

    /// <summary>From the queued job's creation to the worker starting it.</summary>
    public const string QueueWait = "queue-wait";

    /// <summary>The worker's setup before preparing the candidate scratch copy: parse lease wait, loading inputs, scratch lease, and project lane wait.</summary>
    public const string Setup = "setup";

    /// <summary>The worker's scratch copy of the Baseline, applying the Proposal, and saving it.</summary>
    public const string ScratchPrepare = "scratch-prepare";

    /// <summary>The grammar-health check of the candidate.</summary>
    public const string GrammarHealthCandidate = "grammar-health-candidate";

    /// <summary>The grammar-health check of the Baseline.</summary>
    public const string GrammarHealthBaseline = "grammar-health-baseline";

    /// <summary>The candidate's Parsimony checks, and the Baseline's when none were kept.</summary>
    public const string Parsimony = "parsimony";

    /// <summary>Checking stored parses and Baseline rows for reuse, including any grammar digests read to match them.</summary>
    public const string ReuseCheck = "reuse-check";

    /// <summary>Staging the candidate for the after-side parse, up to the parser starting.</summary>
    public const string Export = "export";

    /// <summary>How long the after-side parse waited for a parser slot; the Detail names the runs.</summary>
    public const string ParserSlotWait = "parser-slot-wait";

    /// <summary>How long the after-side parse ran beside another job in the small lane; the Detail names the words.</summary>
    public const string ParserOverlap = "parser-overlap";

    /// <summary>The after-side parse, from the parser starting to its result, less any time it stood aside.</summary>
    public const string ParseAfter = "parse-after";

    /// <summary>The after side's second pass over unfinished words; part of <see cref="ParseAfter"/>.</summary>
    public const string SecondPassAfter = "second-pass-after";

    /// <summary>From the after-side parse giving its slot to a waiting run until its parser ran again.</summary>
    public const string ParserStoodAside = "parser-stood-aside";

    /// <summary>Building the Assessment records, evidence and result, up to committing them.</summary>
    public const string Report = "report";

    /// <summary>Serializing the completion record, taking the report turn, and committing the Assessment batch.</summary>
    public const string Commit = "commit";

    /// <summary>The worker's work after the commit: releasing superseded Trials and pruning copies.</summary>
    public const string Cleanup = "cleanup";

    /// <summary>Publishing the Trial's review report after the commit.</summary>
    public const string ReportPublish = "report-publish";

    /// <summary>The CLI's read of the published report after the worker released the report turn; never stored.</summary>
    public const string CliReport = "cli-report";

    /// <summary>The part of the total that no phase names; computed for an answer, never stored.</summary>
    public const string NotNamed = "not-named";

    /// <summary>Legacy name for <see cref="NotNamed"/>; kept so older readers and tests still compile.</summary>
    public const string Other = "other";

    /// <summary>A report refresh reading the Trial's retained parses.</summary>
    public const string Load = "load";

    /// <summary>A report refresh judging each word.</summary>
    public const string Classify = "classify";

    /// <summary>A report refresh computing the report's digest.</summary>
    public const string Digest = "digest";

    /// <summary>A report refresh writing the report to the store.</summary>
    public const string Store = "store";

    /// <summary>A report refresh raising the Alerts.</summary>
    public const string Alerts = "alerts";

    /// <summary>A report refresh writing its <c>--out</c> file.</summary>
    public const string WriteOut = "write-out";

    /// <summary>The note on a before-side parse that an earlier Trial's result served.</summary>
    public const string Reused = "reused";

    /// <summary>The note on a phase that did not run for this Trial.</summary>
    public const string NotRun = "not-run";

    /// <summary>Whether a phase's seconds are already inside another phase, so a total leaves them out.</summary>
    public static bool IsPartOfAnother(string name) => name is ParserOverlap or SecondPassBefore or SecondPassAfter;

    /// <summary>Whether a phase represents unaccounted residual time (<see cref="NotNamed"/> or legacy <see cref="Other"/>).</summary>
    public static bool IsResidual(string name) => name is NotNamed or Other;

    /// <summary>The phases of a report refresh, in the order an answer lists them.</summary>
    public static IReadOnlyList<string> Refresh { get; } = [Load, Classify, Digest, Store, Alerts, WriteOut];

    /// <summary>Every stored phase name, in the order a receipt lists them.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        CliPrequeue, ParseBefore, SecondPassBefore, QueueWait, Setup, ScratchPrepare, GrammarHealthCandidate,
        GrammarHealthBaseline, Parsimony, ReuseCheck, Export, ParserSlotWait, ParserOverlap, ParseAfter,
        SecondPassAfter, ParserStoodAside, Report, Commit, Cleanup, ReportPublish,
    ];
}

/// <summary>The stable phase names reported on <see cref="CheckResponse.Phases"/>.</summary>
public static class CheckPhaseNames
{
    /// <summary>Opening the project copy and reading configuration, Baseline, cases, and retargets.</summary>
    public const string Load = "load";

    /// <summary>Applying the Draft to the project copy and reading Draft metadata.</summary>
    public const string ApplyDraft = "apply-draft";

    /// <summary>Reading stored/cached before-side evidence and parsing missing before-side forms.</summary>
    public const string ParseBefore = "parse-before";

    /// <summary>Parsing after-side forms and checking already-built complex forms.</summary>
    public const string ParseAfter = "parse-after";

    /// <summary>Running dropped-grammar and meaning-loss checks.</summary>
    public const string GrammarChecks = "grammar-checks";

    /// <summary>Time spent waiting for parser admission slots; overlaps the parsing and check phases.</summary>
    public const string Waiting = "waiting";

    /// <summary>Every check phase name, in reporting order.</summary>
    public static IReadOnlyList<string> All { get; } =
        [Load, ApplyDraft, ParseBefore, ParseAfter, GrammarChecks, Waiting];
}
