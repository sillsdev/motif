using System.Diagnostics;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.Receipts;
using SIL.Motif.Projection.Store;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Commands;

/// <summary>Where the Dry Run an Apply binds comes from; it is the only thing the front doors choose.</summary>
internal enum ApplyDryRunSource
{
    /// <summary>FieldWorks' save boundary: a Dry Run run now, so the pending changes need no Trial.</summary>
    Fresh,

    /// <summary>A reviewed Proposal: the Dry Run of its current Trial.</summary>
    Trial,

    /// <summary>The developer verb: the Dry Run <c>dryrun</c> already bound.</summary>
    Bound,
}

/// <summary>How deeply <see cref="ProposalApplyEvaluator.Evaluate"/> inspects one Proposal.</summary>
internal enum ApplyInspectionDepth
{
    /// <summary>Store plus optional shared <see cref="SavedProjectRead"/>; never runs operations (Review / WithRefusedStops).</summary>
    ReadinessOnly,

    /// <summary>Full preflight + admission + authorization + gate on a private copy; runs ops only when ambiguity patterns exist (ApplyVerdict).</summary>
    VerdictOnCopy,

    /// <summary>Single-pass evaluation on the live opened project inside an Apply lease, returning reusable artifacts for Commit.</summary>
    LiveCommit,
}

/// <summary>What one Apply evaluation asks about.</summary>
internal sealed record ApplyRequestSpec(
    string ProjectPath,
    string ProposalId,
    Actor Actor,
    ApplyDryRunSource DryRunSource,
    bool Force = false,
    ApplyAttribution? Attribution = null,
    string? ExpectedRevision = null,
    bool NoBackground = false,
    TimeSpan? LockWait = null,
    string? ParserPath = null,
    long? InputTokens = null,
    long? OutputTokens = null)
{
    /// <summary>Whether a declared gate holds a person's Apply (only <see cref="ApplyDryRunSource.Fresh"/> runs no Trial).</summary>
    public bool GatesPerson => DryRunSource != ApplyDryRunSource.Fresh;
}

/// <summary>The single autonomous-Trial-gate check result captured during an evaluation.</summary>
internal sealed record CheckedGate(
    Refusal? Refusal,
    AutonomousTrialGate.GateStop? Stop,
    TrialGateWaiver? Waiver,
    (string JobId, string Gate)? CheckedTrial,
    bool CheckedOnCache,
    bool WasSkipped = false)
{
    /// <summary>Sentinel telling <see cref="ApplyAuthorization"/> not to re-run the gate when the caller already verified Trial standing.</summary>
    internal static readonly CheckedGate Skipped = new(null, null, null, null, false, WasSkipped: true);
}

/// <summary>Already-loaded artifacts threaded across Apply steps so a 53k-op Proposal and its Dry Run are parsed once.</summary>
internal sealed record ApplyPreloaded(
    ProposalRecord? Record = null,
    Proposal? Envelope = null,
    string? ContentDigest = null,
    ManifestDocument? Manifest = null,
    Trials.TrialRead? KnownGateTrial = null,
    DryRunModel? KnownBoundDryRun = null,
    ProjectConfiguration? Configuration = null,
    ApplyAdmissionPhase Admission = ApplyAdmissionPhase.Standing,
    bool SkipGateInvocation = false,
    Action<string>? OnStatus = null);

/// <summary>
/// Single-pass memo scoped to one Apply evaluation. Shares one <see cref="SavedProjectRead"/> (when no live cache
/// is open), one Trial job listing, one GDR summary list, one safe-sense check, one content digest, and one
/// <see cref="CheckedGate"/> result so large Proposals are neither re-parsed nor held in multiple copies.
/// </summary>
internal sealed class ApplyLoadMemo : IDisposable
{
    private readonly ProjectLocator _project;
    private readonly SavedProjectRead? _callerSaved;
    private SavedProjectRead? _ownedSaved;
    private int _disposed;

    internal ApplyLoadMemo(
        MotifDatabase database,
        ProjectLocator project,
        CanonicalId proposalId,
        LcmCache? live = null,
        SavedProjectRead? saved = null,
        Trials.TrialRead? knownGateTrial = null,
        DryRunModel? knownBoundDryRun = null,
        string? contentDigest = null)
    {
        _project = project;
        _callerSaved = saved;
        Live = live;
        KnownGateTrial = knownGateTrial;
        KnownBoundDryRun = knownBoundDryRun;
        ContentDigest = contentDigest;

        var projectKey = ProjectWorkspaceKey.Compute(project);
        TrialListings = new Lazy<IReadOnlyList<TrialJobListing>>(() =>
            Trials.OrderedListingsFor(database, projectKey));
        ProposalTrialJobs = new Lazy<IReadOnlyList<JobRecord>>(() =>
            Host.CostTally.Time("trials-read-jobs", () =>
                Trials.ReadJobsFor(database, TrialListings.Value, proposalId.Value)));
        TrialJobsById = new Lazy<Dictionary<string, JobRecord>>(() =>
            ProposalTrialJobs.Value.ToDictionary(job => job.JobId, StringComparer.Ordinal));
        GdrSummaries = new Lazy<IReadOnlyList<GdrSummary>>(() => ReadProject(GdrReader.List));
    }

    internal LcmCache? Live { get; }
    internal Lazy<IReadOnlyList<TrialJobListing>> TrialListings { get; }
    internal Lazy<IReadOnlyList<JobRecord>> ProposalTrialJobs { get; }
    internal Lazy<Dictionary<string, JobRecord>> TrialJobsById { get; }
    internal Lazy<IReadOnlyList<GdrSummary>> GdrSummaries { get; }
    internal Trials.TrialRead? KnownGateTrial { get; set; }
    internal DryRunModel? KnownBoundDryRun { get; set; }
    internal string? ContentDigest { get; set; }
    internal CheckedGate? Gate { get; set; }

    /// <summary>The shared <see cref="SavedProjectRead"/> when no live cache is open; null when <see cref="Live"/> is set.</summary>
    internal SavedProjectRead? SharedSaved =>
        Live is not null ? null : (_callerSaved ?? (_ownedSaved ??= new SavedProjectRead(_project)));

    /// <summary>True when a project cache (live or already-opened scratch copy) is in hand without opening a new one.</summary>
    internal bool HasOpenCache => Live is not null || _callerSaved?.IsOpen == true || _ownedSaved?.IsOpen == true;

    internal T ReadProject<T>(Func<LcmCache, T> read) =>
        Live is { } cache ? read(cache) : SharedSaved!.Read((_, loaded) => read(loaded));

    internal static string? ContentDigestOf(ProposalRecord record) =>
        record.ProposalJsonBytes is { } bytes ? FrozenProposalRevision.Digest(bytes)
            : record.ProposalJson is { } json ? FrozenProposalRevision.Digest(Encoding.UTF8.GetBytes(json))
            : null;

    /// <summary>Drops raw JSON buffers from a <see cref="ProposalRecord"/> once its content digest has been captured.</summary>
    internal static ProposalRecord WithoutProposalJson(ProposalRecord record) =>
        record.ProposalJson is null && record.ProposalJsonBytes is null
            ? record
            : record with { ProposalJson = null, ProposalJsonBytes = null };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ownedSaved?.Dispose();
        _ownedSaved = null;
    }
}

/// <summary>Artifacts produced by <see cref="ApplyInspectionDepth.LiveCommit"/> and consumed by <c>ProposalApplyRunner.Commit</c>.</summary>
internal sealed record PreparedApply(
    CanonicalId CanonicalId,
    string NormalizedId,
    ProposalRecord RecordWithoutJson,
    Proposal Envelope,
    string ContentDigest,
    ManifestDocument Manifest,
    ProjectConfiguration Configuration,
    ApplyAuthorizationDecision Authorization,
    CheckedGate? Gate,
    bool AlreadyApplied,
    bool AlreadyInAppliedLog,
    bool NeedsMarkerRecovery);

/// <summary>The unified outcome of evaluating an Apply request at any inspection depth.</summary>
internal sealed record ApplyEvaluation(
    ApplyAuthorizationDecision? Decision,
    Refusal? FirstRefusal,
    string? Status,
    bool NothingToApply = false,
    bool AlreadyApplied = false,
    bool AlreadyInAppliedLog = false,
    bool NoNotebook = false,
    string? Unknown = null,
    PreparedApply? Prepared = null);

/// <summary>
/// The single deep seam that evaluates whether a Proposal may be applied by an actor right now,
/// across Review readiness, <c>ApplyVerdict</c>, and live Apply.
/// </summary>
internal static class ProposalApplyEvaluator
{
    /// <summary>
    /// Evaluates every Apply rule in canonical order without writing the project or store.
    /// </summary>
    internal static ApplyEvaluation Evaluate(
        MotifDatabase database,
        ProjectLocator project,
        ApplyRequestSpec spec,
        ApplyInspectionDepth depth,
        ProposalApplyRunner.OpenedApplyProject? opened = null,
        SavedProjectRead? saved = null,
        ApplyPreloaded? preloaded = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(spec);

        return depth switch
        {
            ApplyInspectionDepth.ReadinessOnly => EvaluateReadinessOnly(database, project, spec, opened, saved, preloaded),
            ApplyInspectionDepth.VerdictOnCopy => EvaluateVerdictOnCopy(database, project, spec, saved, preloaded),
            ApplyInspectionDepth.LiveCommit => EvaluateLiveCommit(database, project, spec, opened, preloaded),
            _ => throw new ArgumentOutOfRangeException(nameof(depth), depth, null),
        };
    }

    private static ApplyEvaluation EvaluateReadinessOnly(
        MotifDatabase database,
        ProjectLocator project,
        ApplyRequestSpec spec,
        ProposalApplyRunner.OpenedApplyProject? opened,
        SavedProjectRead? saved,
        ApplyPreloaded? preloaded)
    {
        var record = preloaded?.Record ?? throw new ArgumentException("ReadinessOnly requires a preloaded ProposalRecord.", nameof(preloaded));
        var content = preloaded.Envelope ?? throw new ArgumentException("ReadinessOnly requires a preloaded Proposal.", nameof(preloaded));
        var manifest = preloaded.Manifest ?? ProposalRecordMapping.ToManifest(record);
        var contentDigest = preloaded.ContentDigest ?? ApplyLoadMemo.ContentDigestOf(record);
        var trimmed = ApplyLoadMemo.WithoutProposalJson(record);

        using var memo = new ApplyLoadMemo(database, project, trimmed.ProposalId,
            live: opened?.Cache, saved: saved,
            knownGateTrial: preloaded.KnownGateTrial,
            knownBoundDryRun: preloaded.KnownBoundDryRun,
            contentDigest: contentDigest);
        if (preloaded.SkipGateInvocation) memo.Gate = CheckedGate.Skipped;

        var decision = ApplyAuthorization.EvaluateCore(
            database, project, trimmed, content, manifest, spec.Actor, spec.ParserPath,
            preloaded.Admission, memo,
            judgeGate: spec.GatesPerson || spec.Actor.IsAgent,
            configuration: preloaded.Configuration);
        return new ApplyEvaluation(decision, decision.PendingRefusal, trimmed.Status);
    }

    private static ApplyEvaluation EvaluateVerdictOnCopy(
        MotifDatabase database,
        ProjectLocator project,
        ApplyRequestSpec spec,
        SavedProjectRead? callerSaved,
        ApplyPreloaded? preloaded)
    {
        var path = project.FullFwDataPath;
        var repository = new ProposalRepository(database);
        var id = ProposalCommands.NormalizeId(spec.ProposalId);
        var canonical = CanonicalId.Parse(id);

        // Read the lightweight header first so finalized Proposals only load and parse their JSON once.
        var header = repository.GetWithoutRevisionContent(canonical);
        preloaded?.OnStatus?.Invoke(header.Status);

        // A stand-in message: the one an agent must give is its own to write, and no check here reads it.
        var attribution = spec.Attribution ?? new ApplyAttribution("Apply");
        var target = new PendingChangesWorkflow.ApplyTarget(path, id, null, Force: false,
            spec.DryRunSource, spec.Actor, attribution);

        var isDraft = header.DraftName is not null;
        ProposalRecord? finalizedRecord = null;
        Proposal? finalizedEnvelope = null;
        string? finalizedDigest = null;
        if (!isDraft)
        {
            (finalizedRecord, finalizedEnvelope) = repository.GetFinalized(canonical);
            finalizedDigest = ApplyLoadMemo.ContentDigestOf(finalizedRecord);
            finalizedRecord = ApplyLoadMemo.WithoutProposalJson(finalizedRecord);
        }

        var read = PendingChangesWorkflow.ReadApplyIdentity(database, project, target, spec.ParserPath,
            header, finalizedRecord, finalizedEnvelope, finalizedDigest);
        if (!read.Succeeded) return new ApplyEvaluation(null, read.Refusal, header.Status);
        var identity = read.Value!;
        if (identity.NothingToApply) return new ApplyEvaluation(null, null, header.Status, NothingToApply: true);

        using var ownedSaved = callerSaved is null ? new SavedProjectRead(project) : null;
        var saved = callerSaved ?? ownedSaved!;
        var cache = saved.Read((_, loaded) => loaded);

        var record = finalizedRecord ?? header;
        var contentDigest = identity.ContentDigest ?? finalizedDigest;
        var applied = record.Status == ManifestStatus.Applied;
        var inLog = record.DraftName is null &&
            ProjectAppliedLog.TryFindByProposalId(cache, canonical.ToGuid(), out _);
        var content = identity.Content!;

        if (!applied && !inLog)
        {
            if (PendingChangesWorkflow.CheckSavedProject(database, project, identity, spec.Actor, cache) is { } fromProject)
                return new ApplyEvaluation(null, fromProject, record.Status);
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))?.Token;
            var fit = ProposalCommands.PreflightOnCache(cache, id, id, content, baseline);
            if (!fit.Succeeded) return new ApplyEvaluation(null, fit.Refusal, record.Status);
            if (PendingChangesWorkflow.FitRefusal(fit.Value!.Changes) is { } unfit)
                return new ApplyEvaluation(null, unfit, record.Status);
        }

        if (record.DraftName is { } draftName)
        {
            var judged = ProposalCommands.JudgeDraft(database, project, repository, draftName, record,
                reachesReviewer: true, ProposalTexts.Check);
            if (judged.Refusal is not null) return new ApplyEvaluation(null, judged.Refusal, record.Status);
            content = judged.Envelope!;
            contentDigest = judged.ProposalJson is null ? null
                : FrozenProposalRevision.Digest(Encoding.UTF8.GetBytes(judged.ProposalJson));
            record = ApplyLoadMemo.WithoutProposalJson(record with
            {
                DraftName = null,
                IntentDigest = IntentDigest.Compute(content),
                Status = ManifestStatus.Proposed,
            });
        }

        DryRunModel? bound = null;
        var trialRead = identity.TrialRead;
        if (!applied && !inLog)
        {
            var (binding, dryRun, readTrial) = PendingChangesWorkflow.JudgeTrialBinding(
                database, project, id, spec.ParserPath, cache, record, content, trialRead);
            if (binding is not null) return new ApplyEvaluation(null, binding, record.Status);
            bound = dryRun;
            trialRead = readTrial;
        }

        if (ProposalCommands.ClosedStatusRefusal(record, id) is { } closed)
            return new ApplyEvaluation(null, closed, record.Status);
        if (!applied && ProjectReconciliationMarker.Exists(path))
            return new ApplyEvaluation(null, inLog ? null : ProposalCommands.ReconciliationNeededRefusal(project, id),
                record.Status, AlreadyInAppliedLog: inLog);

        using var memo = new ApplyLoadMemo(database, project, canonical, live: cache, saved: saved,
            knownGateTrial: trialRead, knownBoundDryRun: bound, contentDigest: contentDigest);
        var admissionRefusal = ApplyAdmission.Check(new ApplyAdmissionContext(database, project, canonical,
                () => content.Operations, spec.Actor, record.IsPendingChanges, applied, record, content,
                target.Attribution, Cache: cache,
                OnTrialGateChecked: (waived, trial, stop) =>
                    memo.Gate = new CheckedGate(null, stop, waived, trial, CheckedOnCache: true)),
            ApplyAdmissionPhase.All);
        if (admissionRefusal is not null) return new ApplyEvaluation(null, admissionRefusal, record.Status);

        if (applied)
            return new ApplyEvaluation(null,
                ProposalApplier.FindAlreadyApplied(cache, content) is null
                    ? ProposalCommands.AppliedNotInProjectRefusal(id) : null,
                record.Status, AlreadyApplied: true);

        var manifest = ProposalRecordMapping.ToManifest(record);
        if (bound is not null) manifest.Anchor = bound.Anchor;
        if (manifest.Anchor is null)
            return new ApplyEvaluation(null, ProposalCommands.DryRunMissingRefusal(id), record.Status);

        var configuration = preloaded?.Configuration ?? new ProjectConfigurationReader().Read(project);
        var authorization = ApplyAuthorization.EvaluateCore(
            database, project, record, content, manifest, spec.Actor, spec.ParserPath,
            admission: 0, memo, judgeGate: true, configuration: configuration);
        var refusal = ProposalCommands.AuthorizationRefusal(authorization, project, id, applied: false, force: spec.Force);
        if (refusal is not null) return new ApplyEvaluation(authorization, refusal, record.Status);

        if (File.Exists(path + ".lock"))
            return new ApplyEvaluation(authorization, null, record.Status,
                Unknown: "FieldWorks has the project open, or left its lock file, and Apply needs it closed.");

        var reviewed = authorization.BoundDryRun ?? ProposalCommands.FindAnchoredDryRun(database, project, manifest);
        var change = ChangeOnCopy(cache, project, spec.ProposalId, content, manifest.Anchor, spec.Actor, reviewed);
        return new ApplyEvaluation(authorization, change, record.Status, NoNotebook: !ApplyNoteWriter.CanWrite(cache));
    }

    private static ApplyEvaluation EvaluateLiveCommit(
        MotifDatabase database,
        ProjectLocator project,
        ApplyRequestSpec spec,
        ProposalApplyRunner.OpenedApplyProject? opened,
        ApplyPreloaded? preloaded)
    {
        var repository = new ProposalRepository(database);
        var id = ProposalCommands.NormalizeId(spec.ProposalId);
        var canonical = CanonicalId.Parse(id);

        ProposalRecord record;
        Proposal envelope;
        string? contentDigest = preloaded?.ContentDigest;
        if (preloaded?.Record is { } knownRecord && preloaded.Envelope is { } knownEnvelope)
        {
            record = knownRecord;
            envelope = knownEnvelope;
            contentDigest ??= ApplyLoadMemo.ContentDigestOf(record);
        }
        else
        {
            try
            {
                (record, envelope) = repository.GetFinalized(canonical);
                contentDigest = ApplyLoadMemo.ContentDigestOf(record);
            }
            catch (KeyNotFoundException)
            {
                ProposalRecord? stored = null;
                try { stored = repository.GetWithoutRevisionContent(canonical); }
                catch (KeyNotFoundException) { }
                if (stored?.DraftName is null) throw;
                return new ApplyEvaluation(null, new Refusal(
                    "proposal.has-draft", FailureReason.Refused,
                    $"Proposal {id} has an open Draft '{stored.DraftName}'. Finalize or discard the Draft before applying it.",
                    ProposalCommands.Fact(("proposalId", id), ("draftName", stored.DraftName))), stored.Status);
            }
        }

        // Release raw ProposalJson / ProposalJsonBytes before admission Dry Run reads and cache loading.
        record = ApplyLoadMemo.WithoutProposalJson(record);

        if (ProposalCommands.ClosedStatusRefusal(record, id) is { } closed)
            return new ApplyEvaluation(null, closed, record.Status);

        if (record.Status != ManifestStatus.Applied && ProjectReconciliationMarker.Exists(project.FullFwDataPath))
        {
            var preparedRecovery = new PreparedApply(canonical, id, record, envelope, contentDigest ?? "",
                ProposalRecordMapping.ToManifest(record),
                preloaded?.Configuration ?? new ProjectConfigurationReader().Read(project),
                new ApplyAuthorizationDecision(new Readiness.Decision([], false), null, null, false),
                Gate: null, AlreadyApplied: false, AlreadyInAppliedLog: false, NeedsMarkerRecovery: true);
            return new ApplyEvaluation(null, null, record.Status, Prepared: preparedRecovery);
        }

        var attribution = spec.Attribution ?? new ApplyAttribution();
        using var memo = new ApplyLoadMemo(database, project, canonical, live: opened?.Cache,
            knownGateTrial: preloaded?.KnownGateTrial, knownBoundDryRun: preloaded?.KnownBoundDryRun,
            contentDigest: contentDigest);

        var admissionStarted = Stopwatch.GetTimestamp();
        var admissionRefusal = ApplyAdmission.Check(new ApplyAdmissionContext(database, project, record.ProposalId,
                () => envelope.Operations, spec.Actor, record.IsPendingChanges, record.Status == ManifestStatus.Applied,
                record, envelope, attribution, Saved: memo.SharedSaved, Cache: opened?.Cache,
                OnTrialGateChecked: (waived, trial, stop) =>
                    memo.Gate = new CheckedGate(null, stop, waived, trial, CheckedOnCache: opened?.Cache is not null)),
            ApplyAdmissionPhase.All);
        if (admissionRefusal is not null)
        {
            CostTally.RecordStage("apply-admission", Stopwatch.GetTimestamp() - admissionStarted);
            return new ApplyEvaluation(null, admissionRefusal, record.Status);
        }

        var manifest = ProposalRecordMapping.ToManifest(record);
        if (manifest.Anchor is null)
        {
            CostTally.RecordStage("apply-admission", Stopwatch.GetTimestamp() - admissionStarted);
            return new ApplyEvaluation(null, ProposalCommands.DryRunMissingRefusal(id), record.Status);
        }

        var configuration = preloaded?.Configuration ?? new ProjectConfigurationReader().Read(project);
        var authorization = ApplyAuthorization.EvaluateCore(
            database, project, record, envelope, manifest, spec.Actor, spec.ParserPath,
            admission: 0, memo,
            judgeGate: spec.GatesPerson || spec.Actor.IsAgent,
            configuration: configuration);
        CostTally.RecordStage("apply-admission", Stopwatch.GetTimestamp() - admissionStarted);

        if (ProposalCommands.AuthorizationRefusal(authorization, project, id, record.Status == ManifestStatus.Applied, spec.Force) is { } unauthorized)
            return new ApplyEvaluation(authorization, unauthorized, record.Status);

        var prepared = new PreparedApply(canonical, id, record, envelope, contentDigest ?? "",
            manifest, configuration, authorization, memo.Gate,
            AlreadyApplied: record.Status == ManifestStatus.Applied,
            AlreadyInAppliedLog: false, NeedsMarkerRecovery: false);
        return new ApplyEvaluation(authorization, null, record.Status,
            AlreadyApplied: prepared.AlreadyApplied, Prepared: prepared);
    }

    // Last, because running the operations changes the private copy. Nothing saves it.
    private static Refusal? ChangeOnCopy(LcmCache cache, ProjectLocator project, string proposalId, Proposal content,
        SIL.Motif.Model.DryRun.BoundDryRunAnchor anchor, Actor actor, DryRunModel? reviewed)
    {
        var id = ProposalCommands.NormalizeId(proposalId);
        try
        {
            if (ProposalApplier.FindAlreadyApplied(cache, content) is not null) return null;
            var patterns = ApplyStaleLinks.Snapshot(cache);
            if (patterns.Count == 0 && !content.Operations.Any(operation =>
                    operation.Kind.StartsWith("guide/pattern/", StringComparison.Ordinal)))
            {
                ProposalApplier.RequirePreconditions(cache, content, anchor);
                return null;
            }
            try
            {
                ProposalApplier.Apply(cache, content, anchor, string.Empty, "Apply", ApplyModes.Of(actor), null,
                    reviewed?.ExpectedEffects, checkAfterState: after => ApplyStaleLinks.Verify(id, patterns, after));
            }
            catch (Exception exception) when (exception is not (ProposalRefusalException or
                AppliedContentMismatchException or OperationCanceledException))
            {
                throw new InvalidOperationException(
                    "The change could not be tried on a copy of the project: " + exception.Message, exception);
            }
            return null;
        }
        catch (AppliedContentMismatchException mismatch)
        {
            return ProposalCommands.AppliedContentMismatchRefusal(project, proposalId, mismatch);
        }
        catch (ProposalRefusalException refused)
        {
            return ProposalRefusals.ToRefusal(refused, ("proposalId", proposalId));
        }
    }
}
