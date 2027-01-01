using SIL.Motif.Contract.Requests;
using System.Linq;
using System.Text.Json;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Projection.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Commands;

internal static class ApplyAuthorizationWords
{
    /// <summary>Said when a stored Dry Run was skipped because its effect digest no longer matches its effects.</summary>
    internal const string StaleDryRun =
        "its stored Dry Run's effect digest no longer matches its effects (the digest rule changed); run a fresh Dry Run";

    /// <summary>Said when a declared gate does not hold the pending changes, which are applied without a Trial.</summary>
    internal const string NoGateJudged =
        "No gate was judged: apply --all-pending runs no Trial, so this project's gate does not hold the pending changes.";
}

/// <summary>What <c>apply</c> decided about one Proposal, with the evidence the decision used.</summary>
/// <param name="Readiness">The Readiness reasons, or none when the Proposal is ready.</param>
/// <param name="Candidate">The Correctness Assessment covering the Proposal's current content, if any.</param>
/// <param name="BoundDryRun">The Dry Run the Proposal's anchor names, if one is still current.</param>
/// <param name="HasAnchor">Whether a Dry Run is bound to the Proposal at all.</param>
/// <param name="Considered">How many Trials of the revision were weighed to find the candidate.</param>
/// <param name="Unread">How many older Trials of the revision were left unread past the newest ten.</param>
/// <param name="PendingRefusal">The pending changes that must be resolved before another Proposal can be applied.</param>
internal sealed record ApplyAuthorizationDecision(
    Readiness.Decision Readiness, AssessmentRecord? Candidate, DryRunModel? BoundDryRun, bool HasAnchor,
    int Considered = 0, int Unread = 0, Refusal? PendingRefusal = null)
{
    /// <summary>Why the Trial behind the required evidence cannot be relied on by this build; forcing sets that evidence aside.</summary>
    public Refusal? BuildRefusal { get; init; }

    /// <summary>Whether the project's declared gate holds this Apply to its Trial.</summary>
    public bool GatesApply { get; init; }

    /// <summary>Why the gate holds the Apply; a person may force past it.</summary>
    public Refusal? GateRefusal { get; init; }

    /// <summary>What the gate stopped the Apply for.</summary>
    public AutonomousTrialGate.GateStop? GateStop { get; init; }

    /// <summary>The waiver produced when this evaluation checked the gate against the live cache.</summary>
    public SIL.Motif.Model.Receipts.TrialGateWaiver? GateWaiver { get; init; }

    /// <summary>The exact Trial job id and gate verdict produced when this evaluation checked the gate against the live cache.</summary>
    public (string JobId, string Gate)? CheckedTrial { get; init; }

    /// <summary>How many Assessments of the candidate's Trial were judged together.</summary>
    public int JudgedTogether { get; init; } = 1;

    /// <summary>Whether <see cref="Considered"/> and <see cref="Unread"/> count Trials rather than Assessments.</summary>
    public bool CountsTrials { get; init; }

    /// <summary>Whether Apply may proceed: a bound Dry Run is required even with force, Readiness only without.</summary>
    public bool Authorized(bool force) =>
        PendingRefusal is null && HasAnchor &&
        (force ? GateStop is not { Unmeasured: true }
            : BuildRefusal is null && GateRefusal is null && Readiness.Reasons.Count == 0);

    /// <summary>The Readiness shown to a person, naming a missing bound Dry Run as a reason.</summary>
    public ReadinessProjection ToProjection(bool forced)
    {
        var reasons = HasAnchor ? Readiness.Reasons
            : [.. Readiness.Reasons, "no Dry Run is bound to it, so nothing has shown what it would change"];
        if (PendingRefusal is not null) reasons = [.. reasons, PendingRefusal.Message];
        if (BuildRefusal is not null) reasons = [.. reasons, BuildRefusal.Message];
        if (GateRefusal is not null) reasons = [.. reasons, GateRefusal.Message];
        return new ReadinessProjection(
            IsReady: reasons.Count == 0,
            CorrectnessAssessmentRequired: Readiness.CorrectnessAssessmentRequired,
            CorrectnessAssessmentExempt: !Readiness.CorrectnessAssessmentRequired,
            CorrectnessAssessmentExemptionReason: Readiness.CorrectnessAssessmentExemptionReason,
            Reasons: reasons,
            Forced: forced && reasons.Count > 0)
        {
            MissingBoundDryRun = !HasAnchor,
            RefusalCode = PendingRefusal?.Code ?? BuildRefusal?.Code ?? GateRefusal?.Code ??
                (Readiness.IsRegression ? RefusalCodes.ApplyRegression : null),
            DroppedGrammarReason = Readiness.DroppedGrammarReason,
            DroppedGrammar = Readiness.Dropped,
        };
    }
}

/// <summary>
/// The one place that decides whether a Proposal may be applied, so the window's Review and
/// <c>motif apply</c> cannot reach different verdicts from the same store.
/// </summary>
internal static class ApplyAuthorization
{
    /// <summary>The refusal for a Proposal holding an assistant's Correction of a person's decision that no person has recorded; null when none stands.</summary>
    internal static Refusal? PendingCorrectionsRefusal(Proposal envelope)
    {
        var pending = AnswerOperations.Records(envelope).Where(record => record.By == AnswerAuthors.Assistant && record.Correction)
            .Select(record => record.Change ?? record.Group ?? "").ToArray();
        if (pending.Length == 0) return null;
        var listed = string.Join(", ", pending.Take(3).Select(item => "change " + item[..Math.Min(12, item.Length)]));
        if (pending.Length > 3) listed += $" and {pending.Length - 3} more";
        var noun = pending.Length == 1 ? "Correction" : "Corrections";
        return new Refusal(RefusalCodes.ApplyPendingCorrections, FailureReason.Refused,
            $"The assistant asked for {pending.Length} {noun} of a person's decision ({listed}). A person must record each one before this Proposal is applied.");
    }

    /// <summary>The refusal for a Proposal holding Answer operations whose record is gone; null when none does.</summary>
    internal static Refusal? OrphanedAnswersRefusal(Proposal envelope)
    {
        var orphaned = AnswerOperations.Orphaned(envelope);
        if (orphaned.Count == 0) return null;
        return new Refusal(RefusalCodes.ApplyOrphanedAnswerOperations, FailureReason.Refused,
            $"The Proposal holds {orphaned.Count} operation(s) of an Answer whose record was removed (first: {orphaned[0].OperationId.Value}). " +
            "Remove them too, or record the Answer again.");
    }

    /// <summary>Whether a Trial speaks for the corpus: it screened for affected words or parsed every corpus word.</summary>
    internal static bool StandsForCorpus(TrialJobInput input) =>
        input.Affected is not null || input.WholeCorpus;

    // Down to the newest Trial standing for the corpus; a newer uncovering all-words Trial adds refusals only.
    private static IReadOnlyList<(string JobId, TrialJobInput Input)> CorpusTrialsToCheck(MotifDatabase database,
        ProjectLocator project, CanonicalId proposalId, IReadOnlyList<TrialJobListing>? listings = null,
        IReadOnlyDictionary<string, JobRecord>? jobsById = null)
    {
        var completed = listings is not null
            ? Trials.CompletedGateJobs(listings, proposalId.Value)
            : Trials.CompletedGateJobs(database, ProjectWorkspaceKey.Compute(project), proposalId.Value);
        JobRepository? jobs = null;
        var check = new List<(string JobId, TrialJobInput Input)>();
        foreach (var job in completed)
        {
            var json = jobsById is not null && jobsById.TryGetValue(job.JobId, out var known)
                ? known.InputJson
                : (jobs ??= new JobRepository(database)).GetWithoutDryRun(job.JobId)?.InputJson;
            if (json is null) continue;
            var input = TrialJobInput.Parse(json);
            var stands = StandsForCorpus(input);
            if (stands || input.AllWords) check.Add((job.JobId, input));
            if (stands) break;
        }
        return check;
    }

    private static Refusal? UnmeasuredWordsRefusal(MotifDatabase database, ProjectLocator project, CanonicalId proposalId,
        IReadOnlyList<TrialJobListing>? listings = null, IReadOnlyDictionary<string, JobRecord>? jobsById = null) =>
        CorpusTrialsToCheck(database, project, proposalId, listings, jobsById)
            .Select(corpus => UnmeasuredWordsOf(project, proposalId, corpus))
            .FirstOrDefault(refusal => refusal is not null);

    private static Refusal? UnmeasuredWordsOf(ProjectLocator project, CanonicalId proposalId,
        (string JobId, TrialJobInput Input) corpus)
    {
        if (corpus.Input.Affected is { MaxWords.Limited: true } limited)
        {
            var maxWords = limited.MaxWords!;
            return new Refusal(RefusalCodes.ApplyTrialLimited, FailureReason.Refused,
                $"The last Trial of the corpus was limited by --max-words {maxWords.Limit} (seed {maxWords.Seed}): " +
                $"{maxWords.NotParsed} of {maxWords.Total} word(s) were not parsed, so it cannot authorize an Apply. " +
                "Run: " + Queries.TrialAdvice.Command(project.FullFwDataPath, proposalId.Value) + " --max-words all",
                new Dictionary<string, string> { ["proposalId"] = proposalId.Value, ["jobId"] = corpus.JobId });
        }
        if (corpus.Input.Affected is not { NoBaselineRow: > 0 } affected) return null;
        var jobId = corpus.JobId;
        var next = affected.UnmeasuredReason ??
            "Parse every corpus word on the current Baseline, then rerun the Trial. Run: motif assess " +
            Queries.TrialAdvice.ProjectArg(project.FullFwDataPath) + " --words <corpus-words-file> --all-wordforms --no-background" +
            " (the file lists the words of the project's Sources, one per line; leave --words out when it has none). Then run: " +
            Queries.TrialAdvice.Command(project.FullFwDataPath, proposalId.Value);
        return new Refusal(RefusalCodes.ApplyUnmeasuredWords, FailureReason.Refused,
            $"The last Trial of the corpus left {affected.NoBaselineRow} word(s) unmeasured: they have no saved Baseline parse. " + next,
            new Dictionary<string, string> { ["proposalId"] = proposalId.Value, ["jobId"] = jobId });
    }

    /// <summary>Weighs the Proposal's evidence the way Apply does, without refusing or changing anything.</summary>
    public static ApplyAuthorizationDecision Evaluate(MotifDatabase database, ProjectLocator project,
        ProposalRecord record, SIL.Motif.Contract.Model.Proposal content, ManifestDocument manifest, Actor actor,
        string? parserPath = null) =>
        Evaluate(database, project, record, content, manifest, actor, parserPath, null, ApplyAdmissionPhase.Standing);

    /// <summary>
    /// <see cref="Evaluate(MotifDatabase, ProjectLocator, ProposalRecord, SIL.Motif.Contract.Model.Proposal, ManifestDocument, Actor, string?)"/>
    /// for a caller that already read the Proposal's gate Trial, so its Dry Run is not read and parsed again.
    /// </summary>
    internal static ApplyAuthorizationDecision Evaluate(MotifDatabase database, ProjectLocator project,
        ProposalRecord record, SIL.Motif.Contract.Model.Proposal content, ManifestDocument manifest, Actor actor,
        string? parserPath, Trials.TrialRead? gateTrial, ApplyAdmissionPhase admission = ApplyAdmissionPhase.Standing,
        SavedProjectRead? saved = null, bool judgeGate = true,
        SIL.LCModel.LcmCache? live = null, ProjectConfiguration? configuration = null)
    {
        var contentDigest = ApplyLoadMemo.ContentDigestOf(record);
        var trimmed = ApplyLoadMemo.WithoutProposalJson(record);
        using var memo = new ApplyLoadMemo(database, project, trimmed.ProposalId, live: live, saved: saved,
            knownGateTrial: gateTrial, contentDigest: contentDigest);
        return EvaluateCore(database, project, trimmed, content, manifest, actor, parserPath,
            admission, memo, judgeGate, configuration);
    }

    internal static ApplyAuthorizationDecision EvaluateCore(MotifDatabase database, ProjectLocator project,
        ProposalRecord record, SIL.Motif.Contract.Model.Proposal content, ManifestDocument manifest, Actor actor,
        string? parserPath, ApplyAdmissionPhase admission, ApplyLoadMemo memo,
        bool judgeGate = true, ProjectConfiguration? configuration = null)
    {
        var projectKey = ProjectWorkspaceKey.Compute(project);
        var live = memo.Live;
        var trialListings = memo.TrialListings;
        var proposalTrialJobs = memo.ProposalTrialJobs;
        var trialJobsById = memo.TrialJobsById;

        var admitted = admission == 0 ? null
            : ApplyAdmission.Check(new ApplyAdmissionContext(database, project, record.ProposalId,
                () => content.Operations, actor, record.IsPendingChanges,
                record.Status == ManifestStatus.Applied, Envelope: content, Saved: memo.SharedSaved, Cache: live), admission);
        var pendingRefusal = admitted ?? PendingCorrectionsRefusal(content) ?? OrphanedAnswersRefusal(content) ??
            (record.Status == ManifestStatus.Applied ? null
                : UnmeasuredWordsRefusal(database, project, record.ProposalId, trialListings.Value,
                    proposalTrialJobs.IsValueCreated ? trialJobsById.Value : null));
        if (manifest.Anchor is null)
            return new ApplyAuthorizationDecision(new Readiness.Decision([], false), null, null, false, PendingRefusal: pendingRefusal);

        configuration ??= new ProjectConfigurationReader().Read(project);
        var assessments = new AssessmentRepository(database);
        var headers = manifest.CurrentIntentDigest is null ? [] : assessments.ListByProposal(record.ProposalId);
        var candidateIds = manifest.CurrentIntentDigest is null
            ? []
            : ProposalCommands.CandidateAssessmentIds(headers, manifest.CurrentIntentDigest);
        IReadOnlySet<string> workingSetIds = candidateIds.Count == 0
            ? new HashSet<string>() : Trials.WorkingSetAssessmentIds(proposalTrialJobs.Value);
        var workingSetOnly = candidateIds.Count > 0 && candidateIds.All(workingSetIds.Contains);
        candidateIds = candidateIds.Where(id => !workingSetIds.Contains(id)).ToArray();
        var baselines = new BaselineRepository(database);
        var baseline = baselines.GetCurrent(projectKey);

        var unreadable = new List<string>();
        var boundDryRun = Host.CostTally.Time("find-dry-run", () =>
        {
            // Reuse the Dry Run already parsed by JudgeTrialBinding when it matches this anchor and digest.
            if (memo.KnownBoundDryRun is { } prebound && prebound.Anchor == manifest.Anchor &&
                !ProposalCommands.EffectDigestIsStale(prebound))
                return (DryRun: (DryRunModel?)prebound, Stale: false);
            return ProposalCommands.FindCurrentBoundDryRunByDigest(database, project, memo.ContentDigest, manifest,
                content, out var digestStaleLocal, unreadable) is { } currentDryRun
                ? (DryRun: (DryRunModel?)currentDryRun, Stale: digestStaleLocal)
                : (DryRun: ProposalCommands.FindTrialBoundDryRun(database, project, record.ProposalId, manifest, parserPath, memo.KnownGateTrial),
                    Stale: digestStaleLocal);
        });
        var digestStale = boundDryRun.Stale;
        var gdrSummaries = memo.GdrSummaries;
        var gdrTitles = new Lazy<HashSet<string>>(() =>
            gdrSummaries.Value.Select(item => OperationSlotRegistry.ByGuid(CanonicalId.Parse(item.Id)).Value)
                .ToHashSet(StringComparer.Ordinal));
        var safeSenseOps = new Lazy<IReadOnlySet<string>>(() =>
            OperationParseImpact.SafeSenseOperationIds(project, content.Operations, live, memo.SharedSaved));
        var exemptionReason = boundDryRun.DryRun is null
            ? null
            : OperationParseImpact.ExemptionReasonFor(content, boundDryRun.DryRun.ExpectedEffects,
                operation => operation.Target is { } target && gdrTitles.Value.Contains(OperationSlotRegistry.ByGuid(target).Value),
                operation => safeSenseOps.Value.Contains(operation.OperationId.Value));
        var changedWords = ProposalCommands.ChangedWords(content);
        // apply --all-pending has no Trial, so its door passes no gate to judge for a person.
        var exemptProposal = judgeGate && record.Status != ManifestStatus.Applied && configuration.GateWordSets is not null
            && OperationParseImpact.IsExempt(project, content.Operations, live, gdrSummaries, memo.SharedSaved);
        var gateJudges = judgeGate && record.Status != ManifestStatus.Applied && configuration.GateWordSets is not null &&
            !exemptProposal;
        var gatesApply = gateJudges && (actor.IsAgent || exemptionReason is null);
        AutonomousTrialGate.GateStop? gateStop = memo.Gate?.Stop;
        SIL.Motif.Model.Receipts.TrialGateWaiver? gateWaiver = memo.Gate?.Waiver;
        (string JobId, string Gate)? checkedTrial = memo.Gate?.CheckedTrial;
        Refusal? gateRefusal = memo.Gate?.Refusal;
        if (gatesApply && memo.Gate is null)
        {
            gateRefusal = AutonomousTrialGate.Check(database, project, record, out gateWaiver, out checkedTrial,
                live: live, forPerson: !actor.IsAgent, onStop: stop => gateStop = stop,
                configuration: configuration, exempt: exemptProposal,
                trialListings: trialListings.Value, gdrSummaries: gdrSummaries);
            memo.Gate = new CheckedGate(gateRefusal, gateStop, gateWaiver, checkedTrial, CheckedOnCache: live is not null);
        }
        // Only the words the gate itself holds are left to it; Readiness still judges every other stopped word.
        var gateHeldWords = gateStop?.Holds.SelectMany(hold => hold.Words)
            .Select(word => word.Normalize(System.Text.NormalizationForm.FormD)).ToHashSet(StringComparer.Ordinal);

        // The current Assessment and whether it sits on the current Baseline do not depend on the candidate.
        var currentHeader = assessments.GetCurrentHeader();
        var currentBaselineToken = baseline is null ? currentHeader?.BaselineToken
            : JsonSerializer.Serialize(baseline.Token, MotifJson.CreateOptions());
        var currentIsStale = baseline is not null &&
            !ProposalCommands.AssessmentUsesCurrentBaseline(baselines, projectKey, currentHeader);
        var currentLoaded = new Lazy<AssessmentRecord?>(() =>
            currentHeader is null || currentIsStale ? null : assessments.GetForCorrectness(currentHeader.AssessmentId));
        var currentWordForms = new Lazy<List<string>>(() =>
            currentHeader is null || currentIsStale ? [] : assessments.ReadWordForms(currentHeader.AssessmentId));

        var droppedByAssessment = new Lazy<IReadOnlyDictionary<string, DroppedGrammar>>(() =>
            Trials.DroppedGrammarByAssessment(proposalTrialJobs.Value));

        var recordedTrials = new Lazy<IReadOnlyList<Trials.RecordedTrial>>(() =>
            Trials.RecordedTrials(proposalTrialJobs.Value));
        var trialByAssessment = new Lazy<Dictionary<string, Trials.RecordedTrial>>(() =>
        {
            var index = new Dictionary<string, Trials.RecordedTrial>(StringComparer.Ordinal);
            foreach (var item in recordedTrials.Value)
                foreach (var assessmentId in item.AssessmentIds)
                    index.TryAdd(assessmentId, item);
            return index;
        });
        var retargets = new Lazy<DeclaredRetargets?>(() => SavedRetargets(project, content, live, memo.SharedSaved));
        var lowercasePass = live is not null
            ? new Lazy<SIL.Motif.Host.Parser.LowercasePass>(() => SIL.Motif.Host.Parser.LowercasePass.ForCache(live))
            : new Lazy<SIL.Motif.Host.Parser.LowercasePass>(() =>
                SIL.Motif.Host.Parser.LowercasePass.ForCache(memo.ReadProject(cache => cache)));

        Readiness.Decision EvaluateFor(AssessmentRecord? candidate, IReadOnlyCollection<string> demanded)
        {
            string? beforeIncomplete = null;
            var trial = candidate is null ? null : trialByAssessment.Value.GetValueOrDefault(candidate.AssessmentId);
            var severalWritingSystems = trial is { SeveralWritingSystems: true };
            var beforeQueued = false;
            var expectedCappedWords = trial is null ? null
                : ExpectedCappedWordsForTrial(database, projectKey, record.ProposalId.Value,
                    manifest.CurrentIntentDigest, trial.JobId);
            var knownTrialJob = trial is not null && proposalTrialJobs.IsValueCreated
                ? trialJobsById.Value.GetValueOrDefault(trial.JobId)
                : null;
            var writingSystemId = trial?.Partitions?.FirstOrDefault(partition =>
                candidate is not null && partition.AssessmentIds.Contains(candidate.AssessmentId, StringComparer.Ordinal))
                ?.WritingSystemId;
            var needsBeforeWords = !gateJudges ||
                expectedCappedWords is { Count: > 0 } ||
                (candidate?.Words?.Any(word =>
                    word.Morphology is { InvalidShape: true } or { Capped: true } or { TimedOut: true } ||
                    word.Outcome == "memory-capped") == true);

            AssessmentRecord? current = null;
            (string Assessor, IReadOnlyList<string> Words)? currentJoinCheckOnly = null;
            if (!needsBeforeWords && candidate is not null && configuration.GateOnRegression &&
                string.Equals(candidate.Kind, RegressionChecker.RequiredKind, StringComparison.Ordinal))
            {
                if (!currentIsStale && !severalWritingSystems)
                {
                    if (currentHeader is not null &&
                        string.Equals(currentHeader.Kind, RegressionChecker.RequiredKind, StringComparison.Ordinal) &&
                        string.Equals(currentHeader.Assessor, candidate.Assessor, StringComparison.Ordinal))
                        currentJoinCheckOnly = (currentHeader.Assessor, currentWordForms.Value);
                }
                else
                {
                    if (trial is not null)
                        currentJoinCheckOnly = ReusedBeforeJoinKeys(database, trial.JobId, assessments,
                            candidate, writingSystemId, knownTrialJob);
                    if (currentJoinCheckOnly is null && baseline is not null &&
                        assessments.FindLatestBaselineAssessmentHeader(
                            RegressionChecker.RequiredKind, currentBaselineToken!, candidate.Selection.Sha256,
                            candidate.Selection.Words) is { } latestHeader &&
                        string.Equals(latestHeader.Assessor, candidate.Assessor, StringComparison.Ordinal))
                        currentJoinCheckOnly = (latestHeader.Assessor, assessments.ReadWordForms(latestHeader.AssessmentId));
                }
            }
            else if (needsBeforeWords)
            {
                current = currentLoaded.Value;
                // The promoted current measures one writing system, so it cannot stand before the others.
                if (currentIsStale || severalWritingSystems)
                {
                    current = null;
                    if (candidate is not null && trial is not null)
                        (current, beforeIncomplete, beforeQueued) = ReusedBeforeCorrectness(database, trial.JobId,
                            assessments, candidate, writingSystemId, knownTrialJob);
                    if (current is null && candidate is not null && baseline is not null)
                    {
                        current = assessments.FindLatestBaselineAssessment(
                            RegressionChecker.RequiredKind, currentBaselineToken!, candidate.Selection.Sha256,
                            candidate.Selection.Words, AssessmentRepository.WordProjection.CorrectnessOnly);
                        if (current is not null) beforeIncomplete = null;
                    }
                }
            }
            // A change the Trial found to reach no word leaves no approved analysis a before run could show as lost.
            var nothingToCompare = current is null && trial is not null && candidate is { Words.Count: 0 } &&
                TrialBaselines.WorkedOutEmpty(TrialJobInput.Parse(
                    (knownTrialJob ?? new JobRepository(database).GetWithoutDryRun(trial.JobId))?.InputJson ?? "{}").Affected);
            var missingBefore = configuration.GateOnRegression && current is null && !nothingToCompare &&
                string.Equals(candidate?.Kind, RegressionChecker.RequiredKind, System.StringComparison.Ordinal) &&
                (currentHeader is not null || beforeQueued || severalWritingSystems);
            var candidateBaselineToken = candidate?.BaselineToken ?? "";
            if (baseline is not null && candidate is not null)
                candidateBaselineToken = ProposalCommands.AssessmentUsesCurrentBaseline(baselines, projectKey, candidate)
                    ? currentBaselineToken! : "stale:" + candidate.BaselineToken;
            var currentCorrectness = current is not null &&
                string.Equals(current.Kind, RegressionChecker.RequiredKind, System.StringComparison.Ordinal)
                    ? current.ToCorrectness()
                    : null;
            // Judged for the Trial that produced this Assessment; with that Trial gone nothing was checked.
            var dropped = candidate is null ? null : droppedByAssessment.Value.GetValueOrDefault(candidate.AssessmentId)
                ?? DroppedGrammar.NotChecked("The Trial that made this Assessment is no longer stored.");
            string? casingUnavailable = null;
            var decision = Host.Assess.Readiness.Evaluate(
                candidate?.ToCorrectness(), currentCorrectness, currentBaselineToken,
                candidateBaselineToken, configuration.GateOnRegression, demanded, exemptionReason, dropped,
                word =>
                {
                    if (live is not null || memo.HasOpenCache)
                        return lowercasePass.Value.LowercaseOf(word);
                    var lookup = SIL.Motif.Host.Parser.LowercasePass.TryForProjectIfNeeded(project.FullFwDataPath, [word]);
                    if (lookup is SIL.Motif.Host.Parser.LowercasePassLookup.Resolved resolved) return resolved.Pass.LowercaseOf(word);
                    if (lookup is SIL.Motif.Host.Parser.LowercasePassLookup.Unavailable unavailable)
                        casingUnavailable ??= unavailable.Reason;
                    return null;
                },
                retargets.Value, expectedCappedWords, gateJudges, gateHeldWords, currentJoinCheckOnly);
            if (casingUnavailable is not null)
                decision = decision with { Reasons = [.. decision.Reasons,
                    $"could not read the project's lowercase rules from '{Path.GetFileName(project.FullFwDataPath)}': {casingUnavailable}"] };
            if (!decision.CorrectnessAssessmentRequired || gateJudges)
                return decision;
            if (beforeIncomplete is not null)
                return decision with { Reasons = [.. decision.Reasons,
                    "its regression check could not cover every word: " + beforeIncomplete] };
            return !missingBefore ? decision
                : decision with { Reasons = [.. decision.Reasons,
                    "it has no before measurement, so a lost approved analysis could not be checked; " +
                    "run a Trial (`motif trial <id>`)"] };
        }

        var candidateTrials = candidateIds.Count == 0
            ? []
            : ProposalCommands.GroupByTrial(candidateIds, recordedTrials.Value,
                headers.Select(header => header.AssessmentId).ToHashSet(StringComparer.Ordinal));
        var choice = Host.CostTally.Time("choose-candidate",
            () => ProposalCommands.ChooseCandidate(candidateTrials, id => assessments.GetForCorrectness(id), EvaluateFor, changedWords));
        var candidate = choice.Candidate;
        var readiness = choice.Decision;
        if (boundDryRun.DryRun is null && digestStale)
            readiness = readiness with { Reasons = [.. readiness.Reasons,
                ApplyAuthorizationWords.StaleDryRun] };
        if (boundDryRun.DryRun is null && unreadable.Count > 0)
            readiness = readiness with { Reasons = [.. readiness.Reasons,
                "the stored Dry Run of job " + string.Join(", ", unreadable.Take(3)) +
                " could not be read and no other one was found; run a new Dry Run"] };
        if (workingSetOnly)
            readiness = readiness with { Reasons = [.. readiness.Reasons,
                "its only Trials are working-set Trials that measured a chosen word list, so none can stand as evidence; " +
                "run a Trial (`motif trial <id>`)"] };
        // Required evidence is a Trial's, so the builds behind it and behind the newest corpus Trial must be this one.
        Refusal? buildRefusal = null;
        if (readiness.CorrectnessAssessmentRequired && record.Status != ManifestStatus.Applied)
        {
            buildRefusal = CorpusTrialsToCheck(database, project, record.ProposalId, trialListings.Value,
                    proposalTrialJobs.IsValueCreated ? trialJobsById.Value : null)
                .Select(corpus => TrialBuildCheck.RefuseJob(database, project.FullFwDataPath, record.ProposalId.Value,
                    corpus.JobId, parserPath))
                .FirstOrDefault(refusal => refusal is not null);
            if (buildRefusal is null && candidate is not null &&
                Trials.TrialBehindAssessment(proposalTrialJobs.Value, candidate.AssessmentId) is { } behind)
                buildRefusal = TrialBuildCheck.Refuse(behind.Build, project.FullFwDataPath, record.ProposalId.Value,
                    behind.JobId, parserPath);
        }
        return new ApplyAuthorizationDecision(readiness, candidate, boundDryRun.DryRun, true, choice.Considered, choice.Unread, pendingRefusal)
        {
            BuildRefusal = buildRefusal,
            GatesApply = gatesApply,
            GateRefusal = gateRefusal, GateStop = gateStop,
            GateWaiver = gateWaiver, CheckedTrial = checkedTrial,
            JudgedTogether = choice.JudgedTogether,
            CountsTrials = choice.CountsTrials,
        };
    }

    /// <summary>
    /// A green Trial's answer with the stopped words Apply would still refuse, by the rules Apply weighs them. It reads
    /// the Assessments' words, so a command asks for it once, for the answer that carries the line.
    /// </summary>
    internal static CommandOutcome<TrialReviewResult> WithRefusedStops(CommandOutcome<TrialReviewResult> read,
        MotifDatabase database, Actor actor, string? parserPath)
    {
        if (read.Value is not AvailableTrialResult { Report: { StoppedWordsTotal: > 0 } report } available ||
            report.Gate?.State != TrialGateState.Green)
            return read;
        try
        {
            var refused = RefusedStopsOf(report.Pins, database, actor, parserPath);
            if (refused.Count == 0) return read;
            return CommandOutcome<TrialReviewResult>.Success(available with
            {
                Report = report with
                {
                    StoppedProjectArg = Queries.TrialAdvice.ProjectArg(database.Project.FullFwDataPath),
                    StoppedRefusedWords = refused.Count,
                    StoppedDeclarableWords = refused.Count(stop => stop.ExpectCappedExcuses),
                    StoppedDepthWords = refused.Count(stop => stop.AtCompoundDepth) is var deep and > 0 ? deep : null,
                },
            });
        }
        // The report is still read; the answer says that nobody looked.
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return CommandOutcome<TrialReviewResult>.Success(available with
            {
                Report = report with { StoppedRefusalUnread = exception.Message },
            });
        }
    }

    private static IReadOnlyList<Readiness.RefusedStop> RefusedStopsOf(ReportPins pins, MotifDatabase database,
        Actor actor, string? parserPath)
    {
        var project = database.Project;
        var id = CanonicalId.Parse(pins.ProposalId);
        // Apply judges the newest gating Trial, so an older report says nothing about what it would refuse.
        if (Trials.SelectGateJob(database, ProjectWorkspaceKey.Compute(project), id.Value)?.JobId != pins.TrialJobId)
            return [];
        var repository = new ProposalRepository(database);
        var record = repository.Get(id);
        if (record.Status == ManifestStatus.Applied) return [];
        SIL.Motif.Contract.Model.Proposal content;
        ManifestDocument manifest;
        if (record.DraftName is null)
        {
            (record, content) = repository.GetFinalized(id);
            manifest = ProposalRecordMapping.ToManifest(record);
        }
        else
        {
            content = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(
                ProposalCommands.DeserializeDraft(record.ProposalJson!)));
            manifest = new ManifestDocument
            {
                ProposalId = id.Value, Status = record.Status, CurrentIntentDigest = IntentDigest.Compute(content),
            };
        }
        var trial = Trials.GateTrialReadFor(database, project, id.Value, parserPath);
        // Apply binds the Trial's Dry Run first, so the question is asked as though it were bound.
        manifest.Anchor ??= trial is null ? null : ProposalCommands.BoundDryRunOf(trial)?.Anchor;
        var spec = new ApplyRequestSpec(project.FullFwDataPath, id.Value, actor, ApplyDryRunSource.Trial,
            ParserPath: parserPath);
        return ProposalApplyEvaluator.Evaluate(database, project, spec, ApplyInspectionDepth.ReadinessOnly,
            preloaded: new ApplyPreloaded(Record: record, Envelope: content, Manifest: manifest,
                KnownGateTrial: trial, Admission: ApplyAdmissionPhase.Standing, SkipGateInvocation: true))
            .Decision!.Readiness.RefusedStops;
    }

    // Excuses only words that this Trial's own report adjudicated (or start-time input if no report exists).
    private static IReadOnlySet<string>? ExpectedCappedWordsForTrial(MotifDatabase database,
        string projectKey, string proposalId, string? currentIntentDigest, string jobId)
    {
        var reports = new ReviewReportRepository(database);
        if (reports.ReadLatestForTrial(jobId) is { } latest)
        {
            var summary = reports.ReadManifest(new ReviewReportId(latest.ReportId))?.Summary;
            if (summary is null ||
                summary.Pins.ProjectKey != projectKey ||
                summary.Pins.ProposalId != proposalId ||
                summary.Pins.TrialJobId != jobId ||
                (currentIntentDigest is not null && summary.Pins.IntentDigest != currentIntentDigest))
                return null;
            return ParseExpectedCappedWords(summary.ExpectedCappedWords);
        }
        var job = new JobRepository(database).GetWithoutDryRun(jobId);
        if (job is null || job.ProjectKey != projectKey) return null;
        var input = TrialJobInput.Parse(job.InputJson);
        if (input.Proposal is not { } tried || tried.ProposalId != proposalId ||
            (currentIntentDigest is not null && tried.IntentDigest != currentIntentDigest))
            return null;
        return ParseExpectedCappedWords(input.ExpectedCapped);
    }

    private static IReadOnlySet<string>? ParseExpectedCappedWords(IReadOnlyList<string>? lines)
    {
        if (lines is not { Count: > 0 }) return null;
        var words = lines.Select(line => line.Split('\t', 2)[0].Trim())
            .Where(word => word.Length > 0)
            .Select(Readiness.Nfd)
            .ToHashSet(StringComparer.Ordinal);
        return words.Count == 0 ? null : words;
    }

    /// <summary>The replacements the Proposal declares, read against the saved project.</summary>
    internal static DeclaredRetargets? SavedRetargets(ProjectLocator project, Proposal content,
        SIL.LCModel.LcmCache? live = null, SavedProjectRead? saved = null) =>
        !ProposalRetargets.Declares(content) ? null
            : live is not null ? ProposalRetargets.Read(live, content)
            : saved is not null ? saved.Read((_, cache) => ProposalRetargets.Read(cache, content))
            : ProjectReadCache.ReadSaved(project, (_, cache) => ProposalRetargets.Read(cache, content));

    /// <summary>The replacements a stored Proposal declares, or null when it declares none or cannot be read.</summary>
    internal static DeclaredRetargets? SavedRetargets(MotifDatabase database, ProjectLocator project, string proposalId)
    {
        try
        {
            var record = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
            return SavedRetargets(project, ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record)));
        }
        catch (Exception exception) when (exception is KeyNotFoundException || Trials.IsUnreadableStoredProposal(exception))
        {
            return null;
        }
    }

    // The Trial's own before runs; a word or run missing from them is named.
    internal static (AssessmentRecord? Record, string? Incomplete, bool Queued) ReusedBeforeCorrectness(
        MotifDatabase database, string jobId, AssessmentRepository assessments, AssessmentRecord candidate,
        string? writingSystemId, JobRecord? knownJob = null)
    {
        var job = knownJob ?? new JobRepository(database).GetWithoutDryRun(jobId);
        if (job is null) return (null, "a Trial that used the before run is no longer stored", true);
        var parseIds = WritingSystemEvidence.BeforeRunIds(TrialJobInput.Parse(job.InputJson), writingSystemId);
        var queued = parseIds.Count > 0;
        var parts = new List<AssessmentRecord>();
        var seenInvocations = new HashSet<(string InvocationId, string SelectionSha256)>();
        string? lost = null;
        var runs = 0;
        foreach (var parseId in parseIds)
        {
            var parse = assessments.GetHeader(parseId);
            if (parse is null) { lost = "a before run the Trial used is no longer stored"; continue; }
            if (parse.Invocation is null ||
                !Assess.BeforeAssessmentReuse.MatchesBaseline(database, parse, candidate)) continue;
            if (parse.Kind == AssessmentKinds.Coverage)
            {
                if (!seenInvocations.Add((parse.Invocation.InvocationId, parse.Selection.Sha256))) continue;
                runs++;
                var sibling = assessments.ListByInvocationAndKind(parse.Invocation.InvocationId, AssessmentKinds.Correctness)
                    .FirstOrDefault(item => item.Selection.Sha256 == parse.Selection.Sha256);
                if (sibling is null) { lost ??= "a before run the Trial used has no correctness measurement"; continue; }
                parts.Add(assessments.GetForCorrectness(sibling.AssessmentId));
            }
            else if (parse.Kind == AssessmentKinds.Correctness)
            {
                if (!seenInvocations.Add((parse.Invocation.InvocationId, parse.Selection.Sha256))) continue;
                runs++;
                parts.Add(assessments.GetForCorrectness(parse.AssessmentId));
            }
        }
        if (runs == 0) return (null, lost, queued);
        if (runs == 1 && lost is null && parts.Count == 1 &&
            parts[0].Selection.Sha256 == candidate.Selection.Sha256 &&
            parts[0].Selection.Words.SequenceEqual(candidate.Selection.Words, StringComparer.Ordinal))
            return (parts[0], null, queued);
        if (parts.Count == 0) return (null, lost, queued);
        var merged = Assess.BeforeEvidenceMerge.MergeCorrectness(parts, candidate, out var uncovered);
        var incomplete = lost ?? (uncovered > 0
            ? $"its before-parse holds no result for {uncovered} of the Trial's words" : null);
        return (merged, incomplete, queued);
    }

    // Word-form-only equivalent when a declared gate checks join-key ambiguity.
    private static (string Assessor, IReadOnlyList<string> Words)? ReusedBeforeJoinKeys(
        MotifDatabase database, string jobId, AssessmentRepository assessments, AssessmentRecord candidate,
        string? writingSystemId, JobRecord? knownJob)
    {
        var job = knownJob ?? new JobRepository(database).GetWithoutDryRun(jobId);
        if (job is null) return null;
        var parseIds = WritingSystemEvidence.BeforeRunIds(TrialJobInput.Parse(job.InputJson), writingSystemId);
        var partHeaders = new List<AssessmentRecord>();
        var seenInvocations = new HashSet<(string InvocationId, string SelectionSha256)>();
        var lost = false;
        var runs = 0;
        foreach (var parseId in parseIds)
        {
            var parse = assessments.GetHeader(parseId);
            if (parse is null) { lost = true; continue; }
            if (parse.Invocation is null ||
                !Assess.BeforeAssessmentReuse.MatchesBaseline(database, parse, candidate)) continue;
            if (parse.Kind == AssessmentKinds.Coverage)
            {
                if (!seenInvocations.Add((parse.Invocation.InvocationId, parse.Selection.Sha256))) continue;
                runs++;
                var sibling = assessments.ListByInvocationAndKind(parse.Invocation.InvocationId, AssessmentKinds.Correctness)
                    .FirstOrDefault(item => item.Selection.Sha256 == parse.Selection.Sha256);
                if (sibling is null) { lost = true; continue; }
                partHeaders.Add(sibling);
            }
            else if (parse.Kind == AssessmentKinds.Correctness)
            {
                if (!seenInvocations.Add((parse.Invocation.InvocationId, parse.Selection.Sha256))) continue;
                runs++;
                partHeaders.Add(parse);
            }
        }
        if (runs == 0 || partHeaders.Count == 0) return null;
        var first = partHeaders[0];
        if (!string.Equals(first.Assessor, candidate.Assessor, StringComparison.Ordinal))
            return (first.Assessor, []);
        if (runs == 1 && !lost && partHeaders.Count == 1 &&
            first.Selection.Sha256 == candidate.Selection.Sha256 &&
            first.Selection.Words.SequenceEqual(candidate.Selection.Words, StringComparer.Ordinal))
            return (first.Assessor, assessments.ReadWordForms(first.AssessmentId));
        var needed = (candidate.Words ?? []).Select(word => word.Word).ToHashSet(StringComparer.Ordinal);
        var union = new HashSet<string>(StringComparer.Ordinal);
        foreach (var header in partHeaders)
            foreach (var word in assessments.ReadWordForms(header.AssessmentId))
                if (needed.Contains(word))
                    union.Add(word);
        return (first.Assessor, union.ToArray());
    }
}
