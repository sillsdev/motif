using System.Diagnostics;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Commands.Review;
using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Projection.Store;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Commands;

/// <summary>Applies pending changes through the catalog's UI-independent workflow.</summary>
public static class PendingChangesWorkflow
{
    /// <summary>
    /// Applies the pending changes through the one Apply path, at FieldWorks' save boundary. A project carrying an
    /// unresolved <see cref="ProjectReconciliationMarker"/> is refused with <c>apply.reconciliation-needed</c>
    /// before anything is read or changed, until the warning is cleared by reconciling the project in Motif.
    /// </summary>
    /// <param name="request">The project, the pending Draft and revision the caller reviewed, if any.</param>
    /// <param name="cancellationToken">Cancels the Dry Run and reopens the Draft.</param>
    /// <param name="runnerLauncher">
    /// Says where the Dry Run runs and which parser it uses, or <see langword="null"/> for
    /// <see cref="ProcessRunnerLauncher.FromEnvironment"/>, the command line's own.
    /// </param>
    public static CommandOutcome<ApplyPendingResult> Apply(
        ApplyPendingRequest request, CancellationToken cancellationToken = default,
        IJobRunnerLauncher? runnerLauncher = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ApplyAttributionCheck.Refusal(request.Actor, request.Attribution) is { } attributionRefusal)
            return CommandOutcome<ApplyPendingResult>.Refused(attributionRefusal);
        if (ProjectReconciliationMarker.Exists(request.ProjectPath))
        {
            return CommandOutcome<ApplyPendingResult>.Refused(ProjectReconciliationMarker.Unconfirmed());
        }
        var identity = ReadPendingIdentity(request.ProjectPath);
        if (!identity.Succeeded) return CommandOutcome<ApplyPendingResult>.Refused(identity.Refusal!);
        if (identity.Value!.Current is not { } current)
            return CommandOutcome<ApplyPendingResult>.Success(ApplyPendingResult.NothingPending);
        if (request.DraftId is { } expectedDraft && expectedDraft != current.DraftId)
            return RefuseApply("apply.changes-changed", ChangesChanged(isPending: true));
        return ApplyOne(new ApplyTarget(request.ProjectPath, current.DraftId, request.Revision, Force: false,
            ApplyDryRunSource.Fresh, request.Actor, request.Attribution, request.NoBackground, LockWait: request.LockWait,
            InputTokens: request.InputTokens, OutputTokens: request.OutputTokens),
            cancellationToken, runnerLauncher);
    }

    /// <summary>
    /// Applies one Proposal through the same path as the pending changes: finalize a Draft, check every change
    /// once, take its Dry Run, apply in one unit of work, and reopen the Draft under the same id on refusal.
    /// </summary>
    /// <param name="request">The project, the Proposal, and the revision the caller reviewed.</param>
    /// <param name="cancellationToken">Cancels the wait for the project to be released.</param>
    /// <param name="parserPath">The caller's parser, or null for the configured executable.</param>
    /// <remarks>
    /// The Proposal, the pending changes included, takes the Dry Run of its current Trial and is refused when it
    /// has none; only <c>apply --all-pending</c>, at FieldWorks' save boundary, runs a fresh one. With
    /// <see cref="ApplyProposalRequest.Force"/> it takes the Dry Run already bound by <c>dryrun</c> and overrides Readiness.
    /// </remarks>
    public static CommandOutcome<ApplyPendingResult> Apply(
        ApplyProposalRequest request, CancellationToken cancellationToken = default, string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var parser = parserPath is null ? null : AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [PanGlossExecutable.PathVariable] = parserPath,
        });
        var outcome = ApplyOne(new ApplyTarget(request.ProjectPath, request.ProposalId, request.ExpectedRevision,
            request.Force, request.Force || request.NoTrial ? ApplyDryRunSource.Bound : ApplyDryRunSource.Trial, request.Actor, request.Attribution, request.NoBackground,
            request.LockWait, request.InputTokens, request.OutputTokens),
            cancellationToken, null);
        return request.NoTrial && outcome.Refusal is { } refused
            ? CommandOutcome<ApplyPendingResult>.Refused(AutonomousTrialGate.ExplainNoTrial(refused, request.Actor))
            : outcome;
    }

    /// <summary>
    /// The library form for callers that hold a bound Dry Run: the same path, taking the Dry Run already bound by <c>dryrun</c>
    /// and, with <see cref="ApplyRequest.Force"/>, overriding Readiness.
    /// </summary>
    /// <param name="request">The project, the Proposal, and whether Readiness is overridden.</param>
    public static CommandOutcome<ApplyPendingResult> Apply(ApplyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ApplyOne(new ApplyTarget(request.FwDataPath, request.ProposalId, null, request.Force,
            ApplyDryRunSource.Bound, request.Actor, request.Attribution, request.NoBackground,
            request.LockWait), CancellationToken.None, null);
    }

    // Lets a test run a second Apply between this one's reads and its Finalize, the window two processes share.
    internal static readonly AsyncLocal<Action?> BeforeFinalizeForTests = new();

    internal sealed record ApplyTarget(string ProjectPath, string ProposalId, string? ExpectedRevision, bool Force,
        ApplyDryRunSource DryRun, Actor Actor, ApplyAttribution? Attribution, bool NoBackground = false,
        TimeSpan? LockWait = null, long? InputTokens = null, long? OutputTokens = null);

    // The one Apply orchestration; every front door above only names the Proposal and its Dry Run source.
    private static CommandOutcome<ApplyPendingResult> ApplyOne(ApplyTarget target,
        CancellationToken cancellationToken, IJobRunnerLauncher? runnerLauncher)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ApplyAttributionCheck.Refusal(target.Actor, target.Attribution, target.Force) is { } attributionRefusal)
            return CommandOutcome<ApplyPendingResult>.Refused(attributionRefusal);
        var applyStarted = Stopwatch.GetTimestamp();
        using var timed = ProgressEventFacts.TimeApply();
        using var tokens = ProgressEventFacts.WithTokens(target.InputTokens, target.OutputTokens);
        using var applyCost = CostTally.Start(mergeIntoOuter: true);
        using var fileDigestMemo = FileDigestMemo.Start();
        // Let the project loader report a missing project without leaving a sidecar lease behind.
        if (!File.Exists(target.ProjectPath))
            return WithApplyTimings(ApplyLeased(target, lease: null, cancellationToken, runnerLauncher), applyStarted, applyCost);
        CommandOutcome<ApplyPendingResult> outcome;
        var leaseWait = CostTally.Time("lock-wait", () => Contention.Await(
            ContentionResource.ApplyLock,
            Contention.Budgets.ApplyLock(target.LockWait),
            () => ProjectApplyLease.TryAcquire(target.ProjectPath),
            _ => ProjectLeaseRefusal.Busy(target.ProjectPath, offerWait: true, waited: target.LockWait),
            cancellationToken));
        if (leaseWait is ContentionWait<ProjectApplyLease>.Refused refused)
            return CommandOutcome<ApplyPendingResult>.Refused(refused.Refusal);
        using (var lease = ((ContentionWait<ProjectApplyLease>.Held)leaseWait).Lease)
        {
            HoldLeaseForTest(target.ProjectPath);
            outcome = ApplyLeased(target, lease, cancellationToken, runnerLauncher);
        }
        if (outcome.Succeeded && target.NoBackground && outcome.Value!.Receipt is { } receipt)
            outcome = CommandOutcome<ApplyPendingResult>.Success(ApplyPendingResult.AppliedWith(
                ProposalCommands.WithSourceIndexNote(receipt, target.ProjectPath, MotifProductVersion.CurrentText),
                outcome.Value.Summary));
        return WithApplyTimings(outcome, applyStarted, applyCost);
    }

    private static CommandOutcome<ApplyPendingResult> WithApplyTimings(
        CommandOutcome<ApplyPendingResult> outcome, long applyStarted, CostTally applyCost)
    {
        if (!outcome.Succeeded) return outcome;
        var timings = new ApplyTimings(
            Math.Round(Stopwatch.GetElapsedTime(applyStarted).TotalSeconds, 3),
            applyCost.ProjectLoads,
            applyCost.SnapshotStages());
        return CommandOutcome<ApplyPendingResult>.Success(outcome.Value! with { Timings = timings });
    }

    // Lets a test kill an Apply while it holds the lease, to show a dead process leaves no lock behind.
    private static void HoldLeaseForTest(string projectPath)
    {
        var requested = TestPoints.HoldApplyLeaseFor.Value;
        var comparison = HostPaths.Comparison;
        if (requested is null || !string.Equals(MachineScope.FullPath(requested), MachineScope.FullPath(projectPath), comparison))
            return;
        File.WriteAllText(ProjectApplyLease.PathFor(projectPath) + ".held", "held");
        Thread.Sleep(Timeout.Infinite);
    }

    private static CommandOutcome<ApplyPendingResult> ApplyLeased(ApplyTarget target,
        ProjectApplyLease? lease, CancellationToken cancellationToken, IJobRunnerLauncher? runnerLauncher)
    {
        var version = MotifProductVersion.CurrentText;
        var read = CostTally.Time("store-read", () => ProjectStoreCommand.Run(target.ProjectPath, version, (database, project) =>
            ReadApplyIdentity(database, project, target, runnerLauncher?.Options.ParserPath)));
        if (!read.Succeeded) return CommandOutcome<ApplyPendingResult>.Refused(read.Refusal!);
        var identity = read.Value!;
        if (identity.NothingToApply) return CommandOutcome<ApplyPendingResult>.Success(ApplyPendingResult.NothingPending);

        // Refuse FieldWorks' lock before finalizing, and reuse this one open for preflight and Apply.
        ProposalApplyRunner.OpenedApplyProject? openedProject = null;
        try
        {
            var canReuseOpen = identity.AlreadyApplied || !ProjectReconciliationMarker.Exists(target.ProjectPath);
            // Refuse a missing or stale Trial without opening .fwdata when no rule or exemption reads it.
            if (!identity.AlreadyApplied &&
                canReuseOpen &&
                identity.PendingTrialRefusal is { } earlyTrialRefusal &&
                identity.Content is { } earlyContent &&
                !ApplyAdmission.NeedsProjectReads(earlyContent.Operations, target.Actor) &&
                !AutonomousTrialGate.IsExemptWithoutProject(earlyContent.Operations) &&
                !AutonomousTrialGate.NeedsProjectReadForExemption(earlyContent.Operations))
                return CommandOutcome<ApplyPendingResult>.Refused(earlyTrialRefusal);
            var released = CostTally.Time("live-read-check", () => ProjectStoreCommand.Run(target.ProjectPath, version, (database, project) =>
            {
                CommandOutcome<ApplyIdentity> CheckLive(SIL.LCModel.LcmCache cache)
                {
                    if (identity.DraftName is null &&
                        ProjectAppliedLog.TryFindByProposalId(cache, CanonicalId.Parse(identity.ProposalId).ToGuid(), out _))
                        return CommandOutcome<ApplyIdentity>.Success(identity with { AlreadyInAppliedLog = true });
                    if (identity.AlreadyApplied)
                        return CommandOutcome<ApplyIdentity>.Success(identity);
                    return CheckSavedProject(database, project, identity, target.Actor, cache) is { } refused
                        ? CommandOutcome<ApplyIdentity>.Refused(refused)
                        : CommandOutcome<ApplyIdentity>.Success(identity);
                }
                if (canReuseOpen)
                {
                    var opened = ProposalCommands.OpenApplyCache(database, project, lease);
                    if (!opened.Succeeded) return CommandOutcome<ApplyIdentity>.Refused(opened.Refusal!);
                    openedProject = opened.Value!;
                    return CheckLive(openedProject.Cache);
                }
                using var readCache = new FwDataProjectLoader().LoadLiveReadCache(project.FullFwDataPath);
                return CheckLive(readCache);
            }));
            if (!released.Succeeded) return CommandOutcome<ApplyPendingResult>.Refused(released.Refusal!);
            if (released.Value!.AlreadyInAppliedLog || released.Value.AlreadyApplied)
            {
                var retryPreloaded = identity.FinalizedRecord is not null && identity.Content is not null
                    ? new ApplyPreloaded(Record: identity.FinalizedRecord, Envelope: identity.Content,
                        ContentDigest: identity.ContentDigest, KnownGateTrial: identity.TrialRead)
                    : null;
                var retry = ApplyLeased(new ApplyRequest(target.ProjectPath, version,
                    identity.ProposalId, target.Actor, target.Force, target.Attribution, target.NoBackground), lease,
                    cancellationToken, target.DryRun, openedProject, retryPreloaded);
                return retry.Succeeded
                    ? CommandOutcome<ApplyPendingResult>.Success(ApplyPendingResult.AppliedWith(retry.Value!, Summarize(target, identity.Summary!)))
                    : CommandOutcome<ApplyPendingResult>.Refused(retry.Refusal!);
            }

            // Every change is checked once, on the content as read, so a change that no longer fits finalizes nothing.
            var fit = CostTally.Time("preflight", () => openedProject is not null && identity.Content is not null
                ? ProposalCommands.PreflightOnCache(openedProject.Cache, identity.ProposalId, identity.ProposalId,
                    identity.Content, openedProject.CurrentBaseline)
                : ProposalCommands.Preflight(new PreflightRequest(target.ProjectPath, version, identity.ProposalId),
                    identity.Content));
            if (!fit.Succeeded) return CommandOutcome<ApplyPendingResult>.Refused(fit.Refusal!);
            if (FitRefusal(fit.Value!.Changes) is { } unfit)
                return CommandOutcome<ApplyPendingResult>.Refused(unfit);
            if (openedProject is not null && identity.Content is not null)
                openedProject.Preflighted = new ProposalApplyRunner.PreflightedEnvelope(
                    IntentDigest.Compute(identity.Content), openedProject.CurrentBaseline);

            BeforeFinalizeForTests.Value?.Invoke();
            string proposalId = identity.ProposalId;
            var finalizedRecord = identity.FinalizedRecord;
            if (identity.DraftName is { } draftName)
            {
                var finalized = CostTally.Time("finalize", () => ProposalCommands.Finalize(new FinalizeRequest(target.ProjectPath, version, draftName,
                    identity.Revision), target.Actor));
                if (!finalized.Succeeded)
                {
                    if (finalized.Refusal?.Code == "draft.revision-conflict")
                        return RefuseApply("apply.changes-changed", ChangesChanged(identity.IsPendingChanges));
                    return CommandOutcome<ApplyPendingResult>.Refused(finalized.Refusal!);
                }
                proposalId = finalized.Value!.ProposalId;
                finalizedRecord = null;
            }

            Trials.TrialRead? boundTrialRead = identity.TrialRead;
            SIL.Motif.Model.DryRun.DryRun? boundDryRun = null;
            Refusal? unbound = null;
            CostTally.Time("dry-run", () =>
            {
                switch (target.DryRun)
                {
                    case ApplyDryRunSource.Fresh:
                        unbound = RunFreshDryRun(target.ProjectPath, version, proposalId, cancellationToken,
                            runnerLauncher);
                        break;
                    case ApplyDryRunSource.Trial:
                        var bound = BindTrialDryRun(target.ProjectPath, version, proposalId,
                            runnerLauncher?.Options.ParserPath, cancellationToken, openedProject?.Cache,
                            finalizedRecord, identity.Content, identity.TrialRead);
                        unbound = bound.Refusal;
                        if (unbound is null)
                        {
                            boundTrialRead = bound.TrialRead;
                            boundDryRun = bound.Bound;
                            if (finalizedRecord is not null && bound.AnchorJson is not null)
                                finalizedRecord = finalizedRecord with { AnchorJson = bound.AnchorJson };
                        }
                        break;
                }
            });
            if (unbound is not null) return ReopenAfterRefusal(target.ProjectPath, identity, unbound);

            var preloaded = finalizedRecord is not null && identity.Content is not null
                ? new ApplyPreloaded(Record: finalizedRecord, Envelope: identity.Content,
                    ContentDigest: identity.ContentDigest, KnownGateTrial: boundTrialRead,
                    KnownBoundDryRun: boundDryRun)
                : (boundTrialRead is not null || boundDryRun is not null
                    ? new ApplyPreloaded(KnownGateTrial: boundTrialRead, KnownBoundDryRun: boundDryRun)
                    : null);
            var applied = ApplyLeased(new ApplyRequest(target.ProjectPath, version, proposalId, target.Actor, target.Force,
                target.Attribution, target.NoBackground), lease, cancellationToken, target.DryRun,
                openedProject, preloaded);
            if (applied.Succeeded)
                return CommandOutcome<ApplyPendingResult>.Success(ApplyPendingResult.AppliedWith(applied.Value!,
                    Summarize(target, identity.Summary!)));
            if (applied.Refusal?.Code == "apply.reconciliation-needed")
                return CommandOutcome<ApplyPendingResult>.Refused(applied.Refusal!);
            return ReopenAfterRefusal(target.ProjectPath, identity, applied.Refusal!);
        }
        finally
        {
            openedProject?.Dispose();
        }
    }

    /// <summary>The first refusal from the saved project's content, or else the Trial refusal held back for it.</summary>
    internal static Refusal? CheckSavedProject(MotifDatabase database, ProjectLocator project, ApplyIdentity identity,
        Actor actor, SIL.LCModel.LcmCache cache)
    {
        if (identity.Content is { } loaded &&
            ApplyAdmission.CheckProjectReads(new ApplyAdmissionContext(database, project, CanonicalId.Parse(identity.ProposalId),
                () => loaded.Operations, actor, identity.IsPendingChanges, identity.AlreadyApplied, Cache: cache)) is { } refused)
            return refused;
        if (identity.PendingTrialRefusal is { } trialRefusal &&
            !TrialExempt(() => AutonomousTrialGate.ExemptOperations(project, identity.Content!.Operations, cache)))
            return trialRefusal;
        return identity.ContentWithProvenance is { } draft
            ? ProposalCommands.CheckGdrTitleExpectations(draft, cache)
            : identity.Content is { } proposal
                ? ProposalCommands.CheckGdrTitleExpectations(proposal, cache)
                : null;
    }

    /// <summary>The refusal for changes that no longer fit the project, or null when all still do.</summary>
    internal static Refusal? FitRefusal(IReadOnlyList<ChangeFitResult> changes)
    {
        var uncertain = changes.Where(operation => operation.Status == ChangeFitStatus.Uncertain)
            .Select(operation => operation.ChangeId ?? operation.OperationId).ToArray();
        if (uncertain.Length > 0) return PendingChangeRefusals.Uncertain(uncertain);
        return changes.Any(operation => !operation.StillFits)
            ? new Refusal("apply.change-no-longer-fits", FailureReason.Refused,
                "One or more changes no longer fit the project. Remove those changes first.")
            : null;
    }

    // A person's apply --all-pending has no Trial, so where a gate is declared the answer says none was judged.
    private static string Summarize(ApplyTarget target, string summary)
    {
        if (target.DryRun != ApplyDryRunSource.Fresh || target.Actor.IsAgent) return summary;
        var path = SIL.Motif.Host.MachineScope.FullPath(target.ProjectPath);
        var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        return new ProjectConfigurationReader().Read(project).GateWordSets is null
            ? summary
            : summary + " " + ApplyAuthorizationWords.NoGateJudged;
    }

    // A store handle used after it closed is a Motif defect; the caller gets the CLI's unexpected-error refusal.
    private static CommandOutcome<ApplyProjection> ApplyLeased(ApplyRequest request, ProjectApplyLease? lease,
        CancellationToken cancellationToken, ApplyDryRunSource dryRunSource,
        ProposalApplyRunner.OpenedApplyProject? opened = null, ApplyPreloaded? preloaded = null)
    {
        try { return ProposalCommands.ApplyWithinLease(request, lease, cancellationToken, dryRunSource, opened, preloaded); }
        catch (ObjectDisposedException ex)
        {
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(HostRefusalCodes.CliUnexpected,
                SIL.Motif.Host.Store.UnexpectedFailure.ReasonFor(ex), SIL.Motif.Host.Store.UnexpectedFailure.MessageFor(ex), new Dictionary<string, string> { ["proposalId"] = request.ProposalId }));
        }
    }

    internal static CommandOutcome<ApplyIdentity> ReadApplyIdentity(MotifDatabase database, ProjectLocator project,
        ApplyTarget target, string? parserPath,
        ProposalRecord? preloadedHeader = null, ProposalRecord? preloadedFinalized = null,
        SIL.Motif.Contract.Model.Proposal? preloadedEnvelope = null, string? preloadedDigest = null)
    {
        var repository = new ProposalRepository(database);
        ProposalRecord record;
        string id;
        try
        {
            id = ProposalCommands.NormalizeId(target.ProposalId);
            record = preloadedHeader ?? repository.GetWithoutRevisionContent(CanonicalId.Parse(id));
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException)
        {
            return CommandOutcome<ApplyIdentity>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
        }
        IReadOnlyList<OperationEnvelope> operations = [];
        var isDraft = record.DraftName is not null;
        var isPending = isDraft && record.IsPendingChanges;
        var admission = new ApplyAdmissionContext(database, project, record.ProposalId, () => operations, target.Actor,
            isPending, record.Status == ManifestStatus.Applied, DeferProjectReads: true);
        if (ApplyAdmission.Check(admission, ApplyAdmissionPhase.Standing) is { } pendingRefusal)
            return CommandOutcome<ApplyIdentity>.Refused(pendingRefusal);

        string revision;
        DraftDocument? draft = null;
        SIL.Motif.Contract.Model.Proposal content;
        ProposalRecord? finalizedRecord = null;
        string? contentDigest = preloadedDigest;
        if (isDraft)
        {
            draft = ProposalCommands.DeserializeDraft(record.ProposalJson!);
            revision = DraftRevision.Compute(record.ProposalJson);
            if (target.ExpectedRevision is { } expected && expected != revision)
                return CommandOutcome<ApplyIdentity>.Refused(new Refusal("apply.changes-changed",
                    FailureReason.Refused, ChangesChanged(isPending)));
            if (draft.Operations.Count == 0)
                return CommandOutcome<ApplyIdentity>.Success(new ApplyIdentity(id, record.DraftName, revision, null,
                    true, isPending, record.ProposalJson));
            content = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        }
        else
        {
            // Finalized Proposals load and parse once directly from ProposalRevisions without a DraftDocument round-trip.
            if (preloadedFinalized is not null && preloadedEnvelope is not null)
            {
                finalizedRecord = preloadedFinalized;
                content = preloadedEnvelope;
            }
            else
            {
                (finalizedRecord, content) = repository.GetFinalized(record.ProposalId);
            }
            contentDigest ??= ApplyLoadMemo.ContentDigestOf(finalizedRecord);
            finalizedRecord = ApplyLoadMemo.WithoutProposalJson(finalizedRecord);
            revision = finalizedRecord.IntentDigest!;
            if (target.ExpectedRevision is { } expected && expected != revision)
                return CommandOutcome<ApplyIdentity>.Refused(new Refusal("apply.changes-changed",
                    FailureReason.Refused, ChangesChanged(isPending)));
            if (content.Operations.Count == 0)
                return CommandOutcome<ApplyIdentity>.Success(new ApplyIdentity(id, null, revision, null,
                    true, false, FinalizedRecord: finalizedRecord, ContentDigest: contentDigest));
        }

        // A person's approvals are refused to an agent before any Trial or gate is read.
        operations = content.Operations;
        if (ApplyAdmission.Check(admission, ApplyAdmissionPhase.Content) is { } admissionRefusal)
            return CommandOutcome<ApplyIdentity>.Refused(admissionRefusal);
        Refusal? pendingTrialRefusal = null;
        Trials.TrialRead? trialRead = null;
        if (target.DryRun == ApplyDryRunSource.Trial && record.Status != ManifestStatus.Applied)
        {
            trialRead = Trials.GateTrialReadFor(database, project, record.ProposalId.Value, parserPath);
            if (CheckTrial(trialRead?.Record, project.FullFwDataPath, record.ProposalId.Value, parserPath) is { } refusal)
                pendingTrialRefusal = refusal;
        }
        var changes = draft is null ? [] : PendingChanges.ReadChanges(draft);
        var summary = changes.Length > 0 || isPending ? SummaryOf(changes)
            : $"Applied {(string.IsNullOrWhiteSpace(record.Label) ? "the Proposal" : record.Label)}.";
        return CommandOutcome<ApplyIdentity>.Success(new ApplyIdentity(id, record.DraftName, revision, summary,
            false, isPending, isDraft ? record.ProposalJson : null,
            content, draft, AlreadyApplied: record.Status == ManifestStatus.Applied,
            PendingTrialRefusal: pendingTrialRefusal,
            FinalizedRecord: finalizedRecord, ContentDigest: contentDigest, TrialRead: trialRead));
    }

    // The Dry Run runs inside Apply, as `dry-run` runs it, so no wait limit counts or cancels its work.
    private static Refusal? RunFreshDryRun(string projectPath, string version, string proposalId,
        CancellationToken cancellationToken, IJobRunnerLauncher? runnerLauncher)
    {
        var options = (runnerLauncher ?? ProcessRunnerLauncher.FromEnvironment()).Options;
        var ran = InCommandJobs.DryRun(new EnqueueDryRunRequest(projectPath, version, proposalId),
            new InCommandRun(options.Root, options.ParserPath), cancellationToken);
        if (!ran.Succeeded) return ran.Refusal!;
        if (InCommandJobs.StoppedBeforeFinishing(projectPath, version, ran.Value!.JobId, cancellationToken))
            return new Refusal(RefusalCodes.AssessmentCancelled, FailureReason.Cancelled,
                "The Dry Run was cancelled, so nothing was applied. Run apply again.");
        var dryRun = JobCommands.WaitForDryRun(new WaitForDryRunRequest(projectPath, version, proposalId,
            ran.Value.JobId, JobCommands.DefaultWaitTimeout), cancellationToken);
        return dryRun.Succeeded ? null : dryRun.Refusal!;
    }

    // The Trial's runner may still hold the store's write lock, so the anchor write waits it out like a Dry Run's.
    private static (Refusal? Refusal, SIL.Motif.Model.DryRun.DryRun? Bound, Trials.TrialRead? TrialRead, string? AnchorJson)
        BindTrialDryRun(string projectPath, string version, string proposalId, string? parserPath,
            CancellationToken cancellationToken, SIL.LCModel.LcmCache? live = null,
            ProposalRecord? finalized = null, SIL.Motif.Contract.Model.Proposal? content = null,
            Trials.TrialRead? knownTrialRead = null)
    {
        var wait = JobWait.RunStoreWithinAsync(
            () => BindTrialDryRunOnce(projectPath, version, proposalId, parserPath, live, finalized, content, knownTrialRead),
            proposalId, JobCommands.DefaultWaitTimeout, cancellationToken).GetAwaiter().GetResult();
        return wait.Succeeded
            ? (null, wait.Value!.Bound, wait.Value.TrialRead, wait.Value.AnchorJson)
            : (wait.Refusal, null, null, null);
    }

    private sealed record BoundTrialDryRunResult(
        SIL.Motif.Model.DryRun.DryRun? Bound, Trials.TrialRead? TrialRead, string? AnchorJson);

    private static CommandOutcome<BoundTrialDryRunResult> BindTrialDryRunOnce(string projectPath, string version,
        string proposalId, string? parserPath, SIL.LCModel.LcmCache? live = null,
        ProposalRecord? finalized = null, SIL.Motif.Contract.Model.Proposal? content = null,
        Trials.TrialRead? knownTrialRead = null) =>
        ProjectStoreCommand.Run(projectPath, version, (database, project) =>
        {
            var (refusal, bound, trialRead) = JudgeTrialBinding(database, project, proposalId, parserPath, live,
                finalized, content, knownTrialRead);
            if (refusal is not null) return CommandOutcome<BoundTrialDryRunResult>.Refused(refusal);
            if (bound is null) return CommandOutcome<BoundTrialDryRunResult>.Success(new(null, trialRead, null));
            var anchorJson = SIL.Motif.Model.DryRun.PublishedDryRunCodec.WriteAnchor(bound.Anchor);
            new ProposalRepository(database).SetAnchor(CanonicalId.Parse(proposalId), anchorJson);
            return CommandOutcome<BoundTrialDryRunResult>.Success(new(bound, trialRead, anchorJson));
        });

    /// <summary>
    /// The Dry Run Apply would bind from the Proposal's Trial, or why it would not. Both are null for a Proposal that
    /// needs no Trial. Nothing is written.
    /// </summary>
    internal static (Refusal? Refusal, SIL.Motif.Model.DryRun.DryRun? Bound, Trials.TrialRead? TrialRead) JudgeTrialBinding(
        MotifDatabase database, ProjectLocator project, string proposalId, string? parserPath,
        SIL.LCModel.LcmCache? live = null, ProposalRecord? finalized = null,
        SIL.Motif.Contract.Model.Proposal? content = null, Trials.TrialRead? knownTrialRead = null)
    {
        var canonical = CanonicalId.Parse(proposalId);
        var projectPath = project.FullFwDataPath;
        // One read of the Trial: its record is judged and its Dry Run, parsed while the record was built, is bound.
        var read = knownTrialRead ?? Trials.GateTrialReadFor(database, project, proposalId, parserPath);
        var refusal = CheckTrial(read?.Record, projectPath, proposalId, parserPath);
        // Parse-neutral Proposals (Guide, Notes, gloss/sense, Motif decisions) use the bound Dry Run.
        if (refusal is not null && TrialExempt(() => content is not null
                ? OperationParseImpact.IsExempt(project, content.Operations, live)
                : AutonomousTrialGate.ExemptProposal(project,
                    finalized ?? new ProposalRepository(database).Get(canonical), live)))
            return (null, null, read);
        if (refusal is not null) return (refusal, null, read);
        if (read?.DryRun is not { } dryRun) return (TrialMissing(projectPath, proposalId), null, read);
        if (dryRun.IntentDigest != read.Record.IntentDigest) return (TrialStale(), null, read);
        // A Dry Run run since the Trial is newer evidence of the same revision and Baseline, so Apply takes it.
        var newer = ProposalCommands.FindNewestDryRun(database, project, canonical.Value, read.Record.IntentDigest,
            proposalJson: null, boundAnchor: null, out _);
        return (null, newer is not null && string.CompareOrdinal(newer.Anchor.DryRunAtUtc, dryRun.Anchor.DryRunAtUtc) >= 0
            ? newer : dryRun, read);
    }

    // An exemption that cannot be read leaves the Trial's own refusal standing.
    private static bool TrialExempt(Func<bool> exempt)
    {
        try { return exempt(); }
        catch (Exception exception) when (exception is not OperationCanceledException) { return false; }
    }

    internal static Refusal? CheckTrial(MotifDatabase database, ProjectLocator project, CanonicalId canonical, string? parserPath) =>
        CheckTrial(Trials.GateTrialFor(database, project, canonical.Value, parserPath), project.FullFwDataPath, canonical.Value, parserPath);

    private static Refusal? CheckTrial(TrialRecord? trial, string projectPath, string proposalId, string? parserPath = null)
    {
        if (trial is { Status: JobStatus.Queued or JobStatus.Running })
            return new Refusal("apply.trial-missing", FailureReason.Refused,
                "The newest Trial of this Proposal is " + JobStatusJson.ToWire(trial.Status) + ". " +
                AutonomousTrialGate.WaitAdvice(projectPath, trial.JobId));
        if (trial is null || trial.Status != JobStatus.Completed) return TrialMissing(projectPath, proposalId);
        if (trial.Freshness == TrialFreshness.ContentUnreadable)
            return Trials.ContentUnreadableRefusal(projectPath, proposalId);
        if (Trials.WorkingSetRefusal(trial, "apply this Proposal") is { } workingSet) return workingSet;
        // An unreadable parser is left to freshness, whose refusal says which path failed.
        if (trial.FreshnessReasons?.Contains("parser-unavailable") != true &&
            TrialBuildCheck.Refuse(trial.Build, projectPath, proposalId, trial.JobId, parserPath) is { } differs)
            return differs;
        if (trial.Freshness == TrialFreshness.ListedStemSettingChanged)
            return new Refusal("apply.trial-stale", FailureReason.Refused,
                "Since the Trial, " + ListedStemGuesses.ChangedReason + ".");
        return trial.Freshness == TrialFreshness.Current ? null : TrialStale();
    }

    private static Refusal TrialMissing(string projectPath, string proposalId) => new("apply.trial-missing", FailureReason.Refused,
        SIL.Motif.Commands.Queries.TrialAdvice.Missing("This Proposal has not been tried. Try it before applying.", projectPath, proposalId));

    private static Refusal TrialStale() => new("apply.trial-stale", FailureReason.Refused,
        "This Proposal or the project changed since it was tried. Try it again before applying.");

    // The window never calls the pending changes a Proposal.
    private static string ChangesChanged(bool isPending) => isPending
        ? "The changes changed. Reload and check them before applying."
        : "The Proposal changed. Reload and check it before applying.";

    // "Nothing pending" means no Draft, or a Draft with no operations.
    private static CommandOutcome<PendingDraftRead> ReadPendingIdentity(string projectPath) =>
        ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            var draft = new ProposalRepository(database).FindPendingChangesDraft();
            if (draft?.ProposalJson is not { } json || JsonSerializer.Deserialize<DraftDocument>(json,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))?.Operations.Count is null or 0)
                return CommandOutcome<PendingDraftRead>.Success(new PendingDraftRead(null));
            return CommandOutcome<PendingDraftRead>.Success(new PendingDraftRead(new PendingDraftIdentity(
                draft.ProposalId.Value, DraftRevision.Compute(json))));
        });

    // A Draft that Apply finalized is reopened exactly as it was read, so its revision is unchanged for the caller.
    private static CommandOutcome<ApplyPendingResult> ReopenAfterRefusal(
        string projectPath, ApplyIdentity identity, Refusal reason)
    {
        if (identity.DraftName is not { } draftName || identity.DraftJson is not { } draftJson)
            return CommandOutcome<ApplyPendingResult>.Refused(reason);
        var reopened = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            try
            {
                new ProposalRepository(database).ReopenAsDraft(CanonicalId.Parse(identity.ProposalId), draftName,
                    draftJson);
                return CommandOutcome<string>.Success(draftName);
            }
            catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
            {
                return CommandOutcome<string>.Refused(new Refusal("apply.reopen-failed", FailureReason.Refused,
                    exception.Message));
            }
        });
        return reopened.Succeeded ? CommandOutcome<ApplyPendingResult>.Refused(WithoutJobsWaitAdvice(reason))
            : RefuseApply("apply.reopen-failed",
                reason.Message + " The changes could not be reopened: " + reopened.Refusal!.Message);
    }

    // A reopened Draft has no wait to resume, so tell the caller to apply again.
    internal static Refusal WithoutJobsWaitAdvice(Refusal reason) =>
        reason.Code == RefusalCodes.JobWaitTimeout &&
        reason.Facts?.GetValueOrDefault("storeBusy") == "true" &&
        reason.Facts.TryGetValue("jobId", out var jobId)
            ? new Refusal(reason.Code, reason.Reason,
                reason.Message.Replace(JobWait.ResumeWaitAdvice(jobId),
                    "Nothing was applied and the Draft was reopened; run apply again when the project store is free.",
                    StringComparison.Ordinal),
                reason.Facts, reason.ParserDiagnostic)
            : reason;

    private static CommandOutcome<ApplyPendingResult> RefuseApply(string code, string message) =>
        CommandOutcome<ApplyPendingResult>.Refused(new Refusal(code, FailureReason.Refused, message));

    private static string SummaryOf(IReadOnlyList<PendingChange> changes)
    {
        var parts = new List<string>();
        Add(AnalysisChangeKinds.Approve, "Approved", "analysis", "analyses");
        Add(AnalysisChangeKinds.Reject, "Disapproved", "analysis", "analyses");
        var returned = Count(AnalysisChangeKinds.Candidate);
        if (returned > 0)
            parts.Add($"Set {Counted(returned, "analysis", "analyses")} to Unknown");
        Add(AnalysisChangeKinds.AddCandidate, "Added", "analysis as Unknown", "analyses as Unknown");
        Add(AnalysisChangeKinds.IncorrectSpelling, "Marked", "word as incorrectly spelled",
            "words as incorrectly spelled");
        var approvals = Count("source-approve");
        if (approvals > 0) parts.Add($"Approved {Counted(approvals, "Source Occurrence", "Source Occurrences")}");
        var clears = Count("source-clear");
        if (clears > 0) parts.Add($"Cleared {Counted(clears, "Source Occurrence", "Source Occurrences")}");
        var sources = changes.Count(change => change.Kind.StartsWith("source-", StringComparison.Ordinal)) - approvals - clears;
        if (sources > 0) parts.Add($"Changed {Counted(sources, "Source setting", "Source settings")}");
        return parts.Count == 0 ? "Applied pending changes." : string.Join(", ", parts) + ".";

        void Add(string kind, string verb, string singular, string plural)
        {
            var count = Count(kind);
            if (count > 0) parts.Add($"{verb} {Counted(count, singular, plural)}");
        }

        int Count(string kind) => changes.Count(change => change.Kind == kind);
    }

    private static string Counted(int count, string singular, string plural) =>
        $"{count} {(count == 1 ? singular : plural)}";

    internal sealed record ApplyIdentity(string ProposalId, string? DraftName, string Revision, string? Summary,
        bool NothingToApply, bool IsPendingChanges, string? DraftJson = null,
        SIL.Motif.Contract.Model.Proposal? Content = null, DraftDocument? ContentWithProvenance = null,
        bool AlreadyInAppliedLog = false, bool AlreadyApplied = false, Refusal? PendingTrialRefusal = null,
        ProposalRecord? FinalizedRecord = null, string? ContentDigest = null, Trials.TrialRead? TrialRead = null);

    private sealed record PendingDraftIdentity(string DraftId, string Revision);

    private sealed record PendingDraftRead(PendingDraftIdentity? Current);
}
