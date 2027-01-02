using System;
using SIL.Motif.Contract.Assess;

namespace SIL.Motif.Commands.Requests;

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The exact canonical Proposal identity.</param>
/// <param name="NoBackground">True keeps the Dry Run foreground only, so nothing commits after the command returns.</param>
public sealed record EnqueueDryRunRequest(string FwDataPath, string ProductVersion, string ProposalId, bool NoBackground = false)
{
    /// <summary>Set when this command creates the job already claimed and runs it itself.</summary>
    internal SIL.Motif.Worker.Jobs.InCommandClaim? Claim { get; init; }
}

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The exact canonical Proposal identity.</param>
/// <param name="Scope">What to parse: <c>auto</c> (the default) for the Proposal's Affected Set plus the canary when finding the set costs under half of parsing everything, else every word; <c>affected</c> always finds the set; <c>all</c> parses every word of the Texts and the corpus.</param>
/// <param name="Words">The words an internal caller measures in place of the Affected Set; a Trial from the CLI or MCP never names any.</param>
/// <param name="AllWords">Whether to measure all project wordforms.</param>
/// <param name="ExpectedDraftRevision">The required Draft revision for this Trial.</param>
/// <param name="Limits">Optional per-word limits copied from the earlier Assessment being compared.</param>
/// <param name="BaselineAssessmentIds">The project Assessments used as the before side of a Trial Difference.</param>
/// <param name="NegativeWords">Attested counterexamples that should not parse.</param>
/// <param name="NoBackground">True runs any Baseline recapture this Trial needs in the foreground only: no Source index or Parsimony job is queued and no runner is woken, so nothing commits after the command returns.</param>
public sealed record EnqueueTrialRequest(
    string FwDataPath, string ProductVersion, string ProposalId, string? Scope = null,
    IReadOnlyList<string>? Words = null, bool AllWords = false, string? ExpectedDraftRevision = null,
    TrialLimits? Limits = null, IReadOnlyList<string>? BaselineAssessmentIds = null,
    IReadOnlyList<string>? NegativeWords = null, bool NoBackground = false)
{
    /// <summary>The default Selection the Trial froze when it was queued; null when it names its own words.</summary>
    internal SIL.Motif.Worker.Jobs.FrozenDefaultSelection? FrozenSelection { get; init; }

    /// <summary>Set when an all-words request is rewritten to name its words; chosen words never set it.</summary>
    internal bool WholeCorpus { get; init; }

    /// <summary>The declaration files as a command line read them; null when the lines came as a list.</summary>
    internal DeclarationSources? Declarations { get; init; }

    /// <summary>Where queueing leaves the notice about words without a reading, for the caller's answer.</summary>
    internal System.Runtime.CompilerServices.StrongBox<string?>? OpenWords { get; init; }

    /// <summary>Set with an all-words request when a Source could not be read.</summary>
    internal string? UnreadSource { get; init; }

    /// <summary>Time limit in seconds for the Trial's run and its before side; null uses the saved Parsing setting.</summary>
    public int? BudgetSeconds { get; init; }

    /// <summary>The <c>max-words</c> limit for this Trial (positive whole number or <c>all</c>); null reads <c>[parser] max-words</c>, defaulting to unlimited for Trials.</summary>
    public string? MaxWords { get; init; }

    /// <summary>True computes the Affected Set alongside a whole-corpus (<c>--scope all</c>) Trial and reports changed words outside it without holding the Trial.</summary>
    public bool AuditAffectedSet { get; init; }

    /// <summary>Optional seed for the deterministic random half of tier (e) when <see cref="MaxWords"/> limits the Trial.</summary>
    public long? MaxWordsSeed { get; init; }

    /// <summary>Words the author declares as intended losses before this Trial is queued.</summary>
    public IReadOnlyList<string>? ExpectedLosses { get; init; }

    /// <summary>Words the author allows to gain a Reading, each as the word, a tab and the reason.</summary>
    public IReadOnlyList<string>? ExpectedGoldDoubled { get; init; }

    /// <summary>Words the author expects to stop on a parser budget (work or memory limit); each is always measured.</summary>
    public IReadOnlyList<string>? ExpectedCapped { get; init; }

    /// <summary>Words the author expects the Trial to gain; each is always measured and reported as gained, not gained or already parsed.</summary>
    public IReadOnlyList<string>? ExpectedGain { get; init; }

    /// <summary>Approved or gold words the author means to leave without a reading, each as the word, a tab and the reason.</summary>
    public IReadOnlyList<string>? ExpectedOpen { get; init; }

    /// <summary>Why this change is meant to raise parser work above the limit; null when no rise is declared.</summary>
    public string? ExpectedWork { get; init; }

    /// <summary>Why new second readings that split a listed word are accepted on this Trial; null when none is declared.</summary>
    public string? ExpectedSplitListed { get; init; }

    /// <summary>Lost readings of gold words declared as intended: each a word or a cause, a tab and the reason.</summary>
    public IReadOnlyList<string>? ExpectedLostReadings { get; init; }

    /// <summary>The Affected Set this Trial froze, set by the workflow; null for a Trial that measures a list of its own.</summary>
    internal SIL.Motif.Contract.Responses.TrialAffected? Affected { get; init; }

    /// <summary>The canary this Trial froze beside its set; null when it drew none.</summary>
    internal SIL.Motif.Contract.Responses.TrialCanary? Canary { get; init; }

    /// <summary>The canary's words, which the Trial measures beside the set.</summary>
    internal IReadOnlyList<string>? CanaryWords { get; init; }

    /// <summary>The audited Affected Set's words, stored with the job for comparison against changed words on a whole-corpus Trial.</summary>
    internal IReadOnlyList<string>? AuditSetWords { get; init; }

    /// <summary>When the CLI began work toward queueing this Trial, as a <see cref="System.Diagnostics.Stopwatch"/> timestamp; 0 before it began.</summary>
    internal long PrequeueStartedTimestamp { get; init; }

    /// <summary>What the before-side parse took and whether a stored result served it; null when none ran.</summary>
    internal SIL.Motif.Contract.Responses.TrialPhase? BeforeParsePhase { get; init; }

    /// <summary>Before-side reused versus parsed word counts and any reuse-refused reason.</summary>
    internal SIL.Motif.Contract.Review.SideReuseCounts? BeforeReuse { get; init; }

    /// <summary>The before side's second pass, when it ran one.</summary>
    internal SIL.Motif.Contract.Responses.TrialPhase? BeforeSecondPassPhase { get; init; }

    /// <summary>Non-overlapping seconds the before-side parse waited for a parser or small-lane slot.</summary>
    internal double? BeforeSlotWaitSeconds { get; init; }

    /// <summary>Where the time limit came from when an earlier measurement of this Baseline set it; null when the policy's own limit was used.</summary>
    internal string? AdoptedNetDetail { get; init; }

    /// <summary>Starts the pre-queue clock once, at the first entry point a Trial passes through.</summary>
    internal EnqueueTrialRequest WithPrequeueClock() => PrequeueStartedTimestamp != 0 ? this
        : this with
        {
            PrequeueStartedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp(),
            PrequeueStores = ProjectStoreCommand.BeginOpenTally(),
            PrequeueCost = SIL.Motif.Host.CostTally.Current,
        };

    /// <summary>The stores this Trial's pre-queue work opened; null before the pre-queue clock starts.</summary>
    internal ProjectStoreCommand.OpenTally? PrequeueStores { get; init; }

    /// <summary>The LibLCM load count and sub-stage timings for this Trial's pre-queue work.</summary>
    internal SIL.Motif.Host.CostTally? PrequeueCost { get; init; }

    internal SIL.Motif.Worker.Jobs.ReviewInputReference? ReviewInputs { get; init; }
    internal SIL.Motif.Worker.Store.ProposalRecord? ReviewProposal { get; init; }
    internal bool ReviewLeaseHeld { get; init; }
    internal SIL.Motif.Contract.Review.FrozenReviewInputs? ReviewSnapshot { get; init; }
    internal IReadOnlyList<SIL.Motif.Worker.Jobs.ReviewBaselinePartition>? ReviewBaselines { get; init; }
    internal string? ReviewBeforeStopCode { get; init; }
    internal IReadOnlyDictionary<string, string>? ReviewBeforeExpansions { get; init; }
    internal IReadOnlyList<SIL.Motif.Worker.Jobs.TrialBeforeDispatch>? ReviewBeforeDispatches { get; init; }
    internal IReadOnlyList<SIL.Motif.Worker.Jobs.TrialReviewObservation>? ReviewBeforePartial { get; init; }

    /// <summary>Set when this command creates the job already claimed and runs it itself.</summary>
    internal SIL.Motif.Worker.Jobs.InCommandClaim? Claim { get; init; }
}

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The exact canonical Proposal identity.</param>
/// <param name="JobId">The exact job identity returned when evidence was queued.</param>
/// <param name="Timeout">The deadline for normal completion.</param>
/// <param name="WaitForTerminal">Cancel the job at the deadline and wait for its execution to end.</param>
public sealed record WaitForDryRunRequest(
    string FwDataPath, string ProductVersion, string ProposalId, string JobId, TimeSpan Timeout, bool WaitForTerminal = false);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="JobId">The exact job identity returned when evidence was queued.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="Timeout">The deadline for normal completion.</param>
/// <param name="WaitForTerminal">Cancel the job at the deadline and wait for its execution to end.</param>
public sealed record WaitForJobRequest(string FwDataPath, string JobId, string ProductVersion, TimeSpan Timeout, bool WaitForTerminal = false);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="JobId">The exact job identity returned when evidence was queued.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="Timeout">The deadline for normal completion.</param>
/// <param name="WaitForTerminal">Cancel the job at the deadline and wait for its execution to end.</param>
public sealed record JobsWaitRequest(string FwDataPath, string JobId, string ProductVersion, TimeSpan Timeout, bool WaitForTerminal = false);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="JobId">The exact job identity returned when evidence was queued.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="Invocations">Add a page of the <c>pangloss</c> runs the job made (argv, working directory, input digests, version, wall time, exit status, stop reason). Name the job <c>unscoped</c> to read the runs made outside any job.</param>
/// <param name="Limit">With Invocations, the most records on the page, 1 to 200; leave it out and the page fills its byte budget.</param>
/// <param name="Cursor">With Invocations, the previous page's nextCursor, or null for the first page.</param>
public sealed record ShowJobRequest(string FwDataPath, string JobId, string ProductVersion,
    bool Invocations = false, int? Limit = null, string? Cursor = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="JobId">The exact job identity returned when evidence was queued.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
public sealed record JobAssessmentsRequest(string FwDataPath, string JobId, string ProductVersion);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="JobId">The exact job identity returned when evidence was queued.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
public sealed record CancelJobRequest(string FwDataPath, string JobId, string ProductVersion);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="JobId">The exact job identity returned when evidence was queued.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
public sealed record RequeueJobRequest(string FwDataPath, string JobId, string ProductVersion);

/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="Limit">The most jobs to return, from 1 to 200. Leave it out and the page fills the 8 KB read budget and names the total.</param>
/// <param name="Cursor">The previous page's nextCursor, or null for the first page.</param>
public sealed record ListActiveJobsRequest(string ProductVersion, int? Limit = null, string? Cursor = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="JobId">The exact job identity returned when evidence was queued.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="Target">The exact canonical identity of the existing object.</param>
public sealed record MoveJobRequest(
    string FwDataPath, string JobId, string ProductVersion, JobMoveTarget Target);
