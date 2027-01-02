using Microsoft.Data.Sqlite;
using SIL.Motif.Host;
using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Query.Subjects;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.RichText;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Platform;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Model.Effects;
using SIL.Motif.Projection;
using SIL.Motif.Projection.Store;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.LCModel;

namespace SIL.Motif.Commands;

/// <summary>
/// Executes Apply after <see cref="ProposalApplyEvaluator"/> validates the Proposal: opens/reuses the live
/// project cache, applies once, saves, records the Receipt, verifies/binds Before evidence, releases superseded
/// rows, and owns Dry Run lookup and reconciliation recovery.
/// </summary>
internal static class ProposalApplyRunner
{
    public static CommandOutcome<ApplyProjection> Apply(ApplyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var timed = ProgressEventFacts.TimeApply();
        if (ApplyAttributionCheck.Refusal(request.Actor, request.Attribution, request.Force) is { } refusal)
            return CommandOutcome<ApplyProjection>.Refused(refusal);
        // A missing project stops here, so no Apply runs without its lease.
        if (ProjectStoreCommand.LocateProject(request.FwDataPath) is { Succeeded: false } missing)
            return CommandOutcome<ApplyProjection>.Refused(missing.Refusal!);
        CommandOutcome<ApplyProjection> outcome;
        using (var lease = ProjectApplyLease.TryAcquire(request.FwDataPath))
        {
            if (lease is null) return CommandOutcome<ApplyProjection>.Refused(ProjectLeaseRefusal.Busy(request.FwDataPath));
            outcome = ApplyWithinLease(request, lease);
        }
        return outcome;
    }

    internal sealed record PreflightedEnvelope(string IntentDigest, SIL.Motif.Contract.Baselines.BaselineToken? BaselineToken);

    internal sealed class OpenedApplyProject(
        LcmCache cache,
        FwDataProjectLoader loader,
        string? recordedSource,
        ProgressSourceIdentity? originalIdentity,
        ProgressSidecarIdentity? loadedSidecars,
        SIL.Motif.Contract.Baselines.BaselineToken? currentBaseline) : IDisposable
    {
        private LcmCache? _cache = cache;

        public LcmCache Cache => _cache ?? throw new ObjectDisposedException(nameof(OpenedApplyProject));
        public FwDataProjectLoader Loader { get; } = loader;
        public string? RecordedSource { get; } = recordedSource;
        public ProgressSourceIdentity? OriginalIdentity { get; } = originalIdentity;
        public ProgressSidecarIdentity? LoadedSidecars { get; } = loadedSidecars;
        public SIL.Motif.Contract.Baselines.BaselineToken? CurrentBaseline { get; } = currentBaseline;
        public PreflightedEnvelope? Preflighted { get; set; }

        public LcmCache TakeCache()
        {
            var taken = Cache;
            _cache = null;
            return taken;
        }

        public void Dispose()
        {
            var cache = _cache;
            _cache = null;
            cache?.Dispose();
        }
    }

    internal static CommandOutcome<OpenedApplyProject> OpenApplyCache(
        MotifDatabase database, ProjectLocator project, ProjectApplyLease? lease)
    {
        var loader = ApplyLoaderFactory();
        if (IsTestTarget(TestPoints.FailLiveApplyWritingSystemFor, project.FullFwDataPath))
            throw ProjectWritingSystemsUnavailableException.MissingStore(project.FullFwDataPath);
        var recordedSource = ProgressRepository.ReadSourceIdentity(database);
        var originalIdentity = ProgressSourceIdentity.Parse(recordedSource);
        var loadedSidecars = ProgressSourceIdentity.CaptureSidecars(project.FullFwDataPath);
        var published = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
        LcmCache cache;
        try
        {
            cache = LoadedProjectDigest.Load(project.FullFwDataPath, published, () => lease is null
                ? loader.LoadCache(project.FullFwDataPath) : loader.LoadCacheForWrite(project.FullFwDataPath, lease));
        }
        catch (ProjectModelOlderException exception)
        {
            return CommandOutcome<OpenedApplyProject>.Refused(ProjectLeaseRefusal.OlderModel(project.FullFwDataPath, exception));
        }
        return CommandOutcome<OpenedApplyProject>.Success(new OpenedApplyProject(
            cache, loader, recordedSource, originalIdentity, loadedSidecars, published?.Token));
    }

    internal static CommandOutcome<ApplyProjection> ApplyWithinLease(ApplyRequest request, ProjectApplyLease? lease,
        CancellationToken cancellationToken = default, ApplyDryRunSource dryRunSource = ApplyDryRunSource.Trial,
        OpenedApplyProject? opened = null, ApplyPreloaded? preloaded = null)
    {
        using var fileDigestMemo = FileDigestMemo.Current is null ? FileDigestMemo.Start() : null;
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
            Commit(database, project, request.ProposalId, request.Actor, lease, request.Force, request.Attribution,
                request.NoBackground, cancellationToken, dryRunSource, opened, preloaded));
    }

    /// <summary>Lets a test give the calling flow its own loader to control the save; other flows are unaffected.</summary>
    internal static AsyncLocal<Func<FwDataProjectLoader>?> ApplyLoaderOverride { get; } = new();
    internal static AsyncLocal<Action?> BeforeProgressPublication { get; } = new();

    private static ProposalRepository CommandRepository(MotifDatabase database, ProjectLocator project) =>
        new(database)
        {
            CleanupFailed = exception => ProjectDiagnosticLog.Append(project.FullFwDataPath,
                "A Receipt was recorded, but tidying after it failed.", exception),
            ProgressFailed = ProgressFailure(project),
        };

    internal static Action<Exception> ProgressFailure(ProjectLocator project) => exception =>
        ProjectDiagnosticLog.Append(project.FullFwDataPath,
            "The change was made, but its progress event could not be written.", exception);

    private static (string? Cause, string? SqliteCode) DescribeCause(Exception? exception)
    {
        if (exception is null) return (null, null);
        string? code = null;
        for (var inner = exception; inner is not null; inner = inner.InnerException)
            if (inner is Microsoft.Data.Sqlite.SqliteException sqlite) { code = sqlite.SqliteErrorCode.ToString(); break; }
        return (exception.GetType().Name + ": " + exception.Message, code);
    }

    private static CommandOutcome<ApplyProjection> RecoverFromMarker(MotifDatabase database,
        ProposalRepository repository, ProjectLocator project, string id, SIL.Motif.Contract.Model.Proposal envelope)
    {
        var loader = ApplyLoaderFactory();
        var markerCache = loader.LoadCache(project.FullFwDataPath);
        try
        {
            FwDataProjectLoader.RequireProjectPath(markerCache, project.FullFwDataPath);
            var recovered = RecordAlreadyAppliedFromLog(database, repository, project, id, envelope, markerCache);
            if (recovered is null)
            {
                return CommandOutcome<ApplyProjection>.Refused(ReconciliationNeededRefusal(project, id));
            }
            return WithWarning(recovered, ClearMarkerIfNothingOutstanding(database, repository, project, markerCache));
        }
        finally { markerCache.Dispose(); }
    }

    private static CommandOutcome<ApplyProjection> WithWarning(CommandOutcome<ApplyProjection> outcome, string? warning) =>
        warning is null ? outcome
            : CommandOutcome<ApplyProjection>.Success(outcome.Value! with { ResultNote = outcome.Value.ResultNote + " " + warning });

    // Clears the marker once everything it names is recorded; a failure here is a warning.
    private static string? ClearMarkerIfNothingOutstanding(MotifDatabase database,
        ProposalRepository repository, ProjectLocator project,
        LcmCache cache)
    {
        var path = project.FullFwDataPath;
        try
        {
            if (!ProjectReconciliationMarker.Exists(path)) return null;
            if (!ProjectReconciliationMarker.ClearableByCommand(path, out var named)) return null;
            var (_, unresolved) = RecordRemainingUnrecorded(database, repository, project, cache);
            if (unresolved > 0)
                return "Another saved Apply could not be recorded, so the warning beside the project stays; " +
                    "run 'motif apply --proposal <id>' for it, or inspect the project and choose Refresh in the Motif window.";
            foreach (var namedId in named)
                if (repository.Get(CanonicalId.Parse(namedId)).Status != ManifestStatus.Applied) return null;
            ProjectReconciliationMarker.Clear(path);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return "Motif could not finish checking the warning beside the project, so it stays: " + exception.Message;
        }
    }

    private static (int Recorded, int Unresolved) RecordRemainingUnrecorded(MotifDatabase database,
        ProposalRepository repository,
        ProjectLocator project, LcmCache cache)
    {
        var recorded = 0;
        var unresolved = 0;
        foreach (var listed in repository.List(new ProposalListFilter(ManifestStatus.Proposed)))
        {
            SIL.Motif.Contract.Model.Proposal envelope;
            try { (_, envelope) = repository.GetFinalized(listed.ProposalId); }
            catch (KeyNotFoundException) { continue; }
            try
            {
                if (RecordAlreadyAppliedFromLog(database, repository, project, listed.ProposalId.Value, envelope, cache) is not null)
                    recorded++;
            }
            catch (AppliedContentMismatchException) { unresolved++; }
            catch (NeedsReconciliationException)
            {
                unresolved++;
                ProjectReconciliationMarker.Mark(project.FullFwDataPath, ReconciliationBoundary.ReceiptRecording,
                    listed.ProposalId.Value);
            }
        }
        return (recorded, unresolved);
    }

    /// <summary>Adds the composers that made the Apply's effects to its Receipt.</summary>
    private static SIL.Motif.Model.Receipts.Receipt WithComposers(SIL.Motif.Model.Receipts.Receipt receipt,
        SIL.Motif.Contract.Model.Proposal envelope)
    {
        if (receipt.AlreadyApplied) return receipt;
        var rows = SIL.Motif.Projection.EffectProjectionBuilder.Build(receipt.ActualEffects, envelope, ComposerVerbNames.Of)
            .Where(effect => effect.Field != SIL.Motif.Model.Effects.ExpectedEffect.WarningField);
        var composers = rows.GroupBy(effect => effect.Composer ?? SIL.Motif.Contract.Model.OperationComposers.Unknown,
                StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new SIL.Motif.Model.Receipts.AppliedComposer(group.Key,
                group.Select(effect => effect.ChangeId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray(),
                group.Select(effect => effect.CanonicalId).Distinct(StringComparer.Ordinal).ToArray()))
            .ToArray();
        return receipt with { Composers = composers };
    }

    private const int ForcedReasonsKept = 10;
    private const int ForcedReasonLimit = 1000;

    // What --force went past, for the Receipt; read before the project changes, or the Trial would read as stale.
    private static AppliedForce ForcedPast(MotifDatabase database, ProjectLocator project, CanonicalId proposal,
        SIL.Motif.Contract.Model.Proposal envelope, ApplyAuthorizationDecision authorization,
        AutonomousTrialGate.GateStop? gateStop, LcmCache? live = null)
    {
        var refusals = new List<Refusal?>();
        try
        {
            if (!AutonomousTrialGate.ExemptOperations(project, envelope.Operations, live))
                refusals.Add(PendingChangesWorkflow.CheckTrial(database, project, proposal, parserPath: null));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning("The Trial of '{0}' could not be read: {1}", proposal.Value, exception.Message);
        }
        refusals.Add(authorization.BuildRefusal);
        var readiness = authorization.Readiness;
        // One entry per hold, without the refusal's wording about an Apply that did not happen.
        var held = gateStop is null ? []
            : gateStop.Holds.Count == 0 ? [(gateStop.Code, Reason: gateStop.Reason)]
            : gateStop.Holds.Select(hold => (gateStop.Code,
                Reason: AutonomousTrialGate.Describe(hold, ForcedReasonLimit))).ToArray();
        var reasons = refusals.OfType<Refusal>().DistinctBy(refusal => refusal.Code)
            .Select(refusal => (refusal.Code, Reason: refusal.Message))
            .Concat(held)
            .Concat(readiness.Reasons.Select(reason => (
                Code: reason == readiness.DroppedGrammarReason ? RefusalCodes.ApplyDroppedGrammar
                    : readiness.IsRegression ? RefusalCodes.ApplyRegression : RefusalCodes.ApplyNotReady,
                Reason: reason)))
            .ToList();
        if (reasons.Count > ForcedReasonsKept)
        {
            var left = reasons.Count - (ForcedReasonsKept - 1);
            var code = reasons[ForcedReasonsKept - 1].Code;
            reasons.RemoveRange(ForcedReasonsKept - 1, left);
            reasons.Add((code, left + " more reason(s) this Receipt does not keep"));
        }
        return new AppliedForce(reasons
            .Select(item => new OverriddenReason(item.Code, RefusalText.Bound(item.Reason, ForcedReasonLimit))).ToArray());
    }

    /// <summary>The gating Trial's result, which Apply records before it releases the jobs.</summary>
    private static SIL.Motif.Model.Receipts.AppliedTrial? TrialAtApply(MotifDatabase database, ProjectLocator project,
        CanonicalId proposal, (string JobId, string Gate)? checkedTrial)
    {
        // A Trial that cannot be read must not stop an Apply that was already admitted.
        try
        {
            if (Trials.GateStandingFor(database, project, proposal, checkedTrial?.JobId) is not { } trial) return null;
            var standing = TrialStanding.Of(trial);
            var gate = checkedTrial?.Gate;
            if (gate is null)
            {
                try
                {
                    var read = new SIL.Motif.Commands.Review.TrialReviewCommands(database).Read(new SIL.Motif.Contract.Review.ReviewReadRequest(
                        ProjectWorkspaceKey.Compute(project), proposal.Value, JobId: trial.JobId));
                    if (read.Value is SIL.Motif.Contract.Review.AvailableTrialResult { Gate: { } judged }) gate = SIL.Motif.Contract.Review.TrialGateStateNames.Name(judged.State);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceWarning("The gate of Trial '{0}' could not be read: {1}", trial.JobId, exception.Message);
                }
            }
            return new SIL.Motif.Model.Receipts.AppliedTrial(trial.JobId, standing.Kind, standing.Reason, gate, trial.CompletedUtc);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning("The Trial of Proposal '{0}' could not be read: {1}", proposal.Value, exception.Message);
            return null;
        }
    }

    /// <summary>Records the first Trial's creation time in the Receipt; Apply releases the jobs.</summary>
    private static SIL.Motif.Model.Receipts.Receipt WithFirstTrial(MotifDatabase database, ProjectLocator project,
        CanonicalId proposal, SIL.Motif.Model.Receipts.Receipt receipt)
    {
        if (receipt.FirstTrialUtc is not null) return receipt;
        try
        {
            var first = Trials.JobsFor(database, project, proposal).Select(job => job.CreatedUtc)
                .OrderBy(created => DateTimeOffset.Parse(created, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind)).FirstOrDefault();
            return first is null ? receipt : receipt with { FirstTrialUtc = first };
        }
        catch (Exception exception) when (exception is FormatException or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            return receipt;
        }
    }

    /// <summary>Adds a record-import Proposal's saved file digests to its Receipt.</summary>
    private static SIL.Motif.Model.Receipts.Receipt WithRecordFiles(SIL.Motif.Model.Receipts.Receipt receipt,
        SIL.Motif.Contract.Model.Proposal envelope, LcmCache applied)
    {
        if (receipt.AlreadyApplied || envelope.Extensions?.GetRawText().Contains("\"RecordImport\"", StringComparison.Ordinal) != true)
            return receipt;
        try
        {
            // The cache Apply just saved holds the state the file reads back, so the project is not loaded a second time.
            var files = SIL.Motif.Commands.Records.RecordImportCommand.PostApplyFiles(applied, envelope);
            return files is null ? receipt : receipt with { RecordFiles = files };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return receipt;
        }
    }

    /// <summary>Records the Receipt of a Proposal the applied log holds; null if absent.</summary>
    private static CommandOutcome<ApplyProjection>? RecordAlreadyAppliedFromLog(MotifDatabase database,
        ProposalRepository repository,
        ProjectLocator project, string id, SIL.Motif.Contract.Model.Proposal envelope, LcmCache cache)
    {
        if (ProposalApplier.FindAlreadyApplied(cache, envelope) is not { } found) return null;
        // The Apply that saved the project recorded nothing, so whether it was forced is not known.
        var receipt = found with { Forced = new AppliedForce([]) { NotRecorded = true } };
        var progress = ProgressEventFacts.ForApply(database, project, CanonicalId.Parse(id), envelope.Operations.Count,
            before: null, after: null, gateJobId: null,
            IntentDigest.Compute(envelope), recovered: true);
        try { repository.RecordAppliedReceipt(WithFirstTrial(database, project, CanonicalId.Parse(id), receipt), progress); }
        catch (Exception ex)
        {
            throw new NeedsReconciliationException(
                ReconciliationBoundary.ReceiptRecording,
                $"Proposal {id} is in the project's applied log, but recording that in the proposal store " +
                "failed again. The project is not changed. Run 'motif apply --proposal " + id + " --project " +
                project.FullFwDataPath + "' again once the store is free.",
                ex);
        }
        var entry = receipt.AppliedLogEntry;
        return CommandOutcome<ApplyProjection>.Success(new ApplyProjection(id, true,
            receipt.ResultNote + " Motif had not recorded it in the proposal store; it is recorded now.", [],
            receipt.EffectDigest, new AppliedLogEntrySummary(entry.ProposalId.ToString("D"), entry.TimestampUtc,
                entry.User, entry.IntentDigest, receipt.Mode, receipt.Message), null)
        {
            RestorePoint = RestorePointReport.NotWritten("the Proposal was already applied"),
        });
    }

    /// <summary>
    /// Records a Receipt for every <c>proposed</c> Proposal whose change the project's applied log already holds
    /// with a matching intent digest, then clears the project's reconciliation marker unless one holds different content.
    /// </summary>
    public static CommandOutcome<ProposalCommands.UnrecordedAppliesResult> RecordUnrecordedApplies(string fwDataPath, string productVersion)
    {
        using var lease = ProjectApplyLease.TryAcquire(fwDataPath);
        if (lease is null)
            return CommandOutcome<ProposalCommands.UnrecordedAppliesResult>.Refused(ProjectLeaseRefusal.Busy(fwDataPath));
        return ProjectStoreCommand.Run(fwDataPath, productVersion, (database, project) =>
        {
            var repository = CommandRepository(database, project);
            var recorded = 0;
            var unresolved = 0;
            LcmCache? cache = null;
            try
            {
                if (repository.List(new ProposalListFilter(ManifestStatus.Proposed)).Count > 0)
                {
                    cache = ApplyLoaderFactory().LoadCache(project.FullFwDataPath);
                    (recorded, unresolved) = RecordRemainingUnrecorded(database, repository, project, cache);
                }
            }
            catch (LcmFileLockedException)
            {
                return CommandOutcome<ProposalCommands.UnrecordedAppliesResult>.Refused(new Refusal(
                    "apply.project-in-use", FailureReason.Busy,
                    ProjectStoreCommand.ProjectInUseMessage(project.FullFwDataPath, "apply"), ProposalCommands.Fact()));
            }
            catch (NeedsReconciliationException ex)
            {
                var (cause, causeCode) = DescribeCause(ex.InnerException);
                return CommandOutcome<ProposalCommands.UnrecordedAppliesResult>.Refused(new Refusal(
                    "apply.reconciliation-needed", ProposalCommands.ReasonFor(ex), ex.Message,
                    ProposalCommands.Fact(("cause", cause), ("causeSqliteCode", causeCode))));
            }
            finally { cache?.Dispose(); }
            if (unresolved == 0) ProjectReconciliationMarker.Clear(project.FullFwDataPath);
            return CommandOutcome<ProposalCommands.UnrecordedAppliesResult>.Success(new ProposalCommands.UnrecordedAppliesResult(recorded, unresolved));
        });
    }

    private static FwDataProjectLoader ApplyLoaderFactory() =>
        ApplyLoaderOverride.Value?.Invoke() ?? new FwDataProjectLoader { KeepWritingSystemsInProject = true };

    /// <summary>The Correctness Assessments of one Proposal revision, newest first.</summary>
    internal static IReadOnlyList<string> CandidateAssessmentIds(
        IReadOnlyList<AssessmentRecord> headers, string intentDigest) =>
        headers.Where(header => string.Equals(header.ProposalIntentDigest, intentDigest, StringComparison.Ordinal) &&
                string.Equals(header.Kind, RegressionChecker.RequiredKind, StringComparison.Ordinal))
            .Select(header => header.AssessmentId).Reverse().ToArray();

    /// <summary>One Correctness Assessment and the writing system its Trial measured it in.</summary>
    internal sealed record CandidateRecord(string Id, string? WritingSystem = null);

    /// <summary>The Correctness Assessments that are judged together: those of one Trial.</summary>
    /// <param name="Records">Newest first.</param>
    /// <param name="SeveralWritingSystems">Whether each record speaks for one writing system only.</param>
    /// <param name="RecordMissing">Whether an Assessment the Trial recorded is no longer stored.</param>
    internal sealed record CandidateTrial(IReadOnlyList<CandidateRecord> Records,
        bool SeveralWritingSystems = false, bool RecordMissing = false);

    /// <summary>
    /// Groups a revision's Correctness Assessments by the Trial that recorded them, in the order of each Trial's newest
    /// one. An Assessment no stored Trial names stands alone.
    /// </summary>
    internal static IReadOnlyList<CandidateTrial> GroupByTrial(IReadOnlyList<string> idsNewestFirst,
        IReadOnlyList<Trials.RecordedTrial> trials, IReadOnlySet<string> storedIds)
    {
        var candidates = idsNewestFirst.ToHashSet(StringComparer.Ordinal);
        var trialByAssessment = new Dictionary<string, Trials.RecordedTrial>(StringComparer.Ordinal);
        foreach (var item in trials)
            foreach (var assessmentId in item.AssessmentIds)
                trialByAssessment.TryAdd(assessmentId, item);
        var grouped = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<CandidateTrial>();
        foreach (var id in idsNewestFirst)
        {
            if (grouped.Contains(id)) continue;
            var trial = trialByAssessment.GetValueOrDefault(id);
            if (trial is null || !trial.SeveralWritingSystems)
            {
                result.Add(new CandidateTrial([new CandidateRecord(id)]));
                continue;
            }
            var records = trial.Partitions!.SelectMany(partition => partition.AssessmentIds
                    .Where(candidates.Contains)
                    .Select(recorded => new CandidateRecord(recorded, partition.WritingSystemId)))
                .OrderBy(record => record.Id == id ? 0 : 1).ToArray();
            grouped.UnionWith(records.Select(record => record.Id));
            result.Add(new CandidateTrial(records, SeveralWritingSystems: true,
                RecordMissing: !trial.AssessmentIds.All(storedIds.Contains)));
        }
        return result;
    }

    /// <summary>How many of a revision's newest Trials Review and Apply judge.</summary>
    internal const int MaxCandidatesRead = 10;

    /// <summary>The Assessment Readiness read, why, how many Trials were weighed, and how many were left unread.</summary>
    internal sealed record CandidateChoice(AssessmentRecord? Candidate, Readiness.Decision Decision, int Considered,
        int Unread = 0)
    {
        /// <summary>How many Assessments of the chosen Trial were judged together.</summary>
        public int JudgedTogether { get; init; } = 1;

        /// <summary>Whether any weighed Trial holds more than one Assessment, so Trials are counted, not Assessments.</summary>
        public bool CountsTrials { get; init; }
    }

    /// <summary>
    /// Takes the newest Trial of the revision that leaves the Proposal ready, so a later Trial of another
    /// Selection never hides an Apply-ready one; a newer ready Trial always wins over an older one. A Trial is ready
    /// only when each of its Assessments is. It stops at the first ready Trial and judges no more than the newest
    /// <see cref="MaxCandidatesRead"/>, so a Proposal with many Trials costs a bounded read on every Review refresh;
    /// older ones are counted as unread. When none is ready the newest is the one reported. <c>evaluate</c> judges one
    /// Assessment against the changed words that one has to have measured.
    /// </summary>
    internal static CandidateChoice ChooseCandidate(IReadOnlyList<CandidateTrial> trialsNewestFirst,
        Func<string, AssessmentRecord> load,
        Func<AssessmentRecord?, IReadOnlyCollection<string>, Readiness.Decision> evaluate,
        IReadOnlyCollection<string> changedWords)
    {
        if (trialsNewestFirst.Count == 0) return new CandidateChoice(null, evaluate(null, changedWords), 0);
        var read = Math.Min(trialsNewestFirst.Count, MaxCandidatesRead);
        var unread = trialsNewestFirst.Count - read;
        var countsTrials = trialsNewestFirst.Take(read).Any(trial => trial.SeveralWritingSystems);
        CandidateChoice? newest = null;
        for (var index = 0; index < read; index++)
        {
            var trial = trialsNewestFirst[index];
            var (candidate, decision) = Judge(trial, load, evaluate, changedWords);
            var choice = new CandidateChoice(candidate, decision, read, unread)
            { JudgedTogether = trial.Records.Count, CountsTrials = countsTrials };
            if (decision.Reasons.Count == 0) return choice;
            newest ??= choice;
        }
        return newest!;
    }

    // Loads one Assessment at a time: the one that stands for the Trial is kept without its words.
    private static (AssessmentRecord Candidate, Readiness.Decision Decision) Judge(CandidateTrial trial,
        Func<string, AssessmentRecord> load,
        Func<AssessmentRecord?, IReadOnlyCollection<string>, Readiness.Decision> evaluate,
        IReadOnlyCollection<string> changedWords)
    {
        if (!trial.SeveralWritingSystems)
        {
            var only = load(trial.Records[0].Id);
            return (only, evaluate(only, changedWords));
        }

        var changed = changedWords.Select(Nfd).ToHashSet(StringComparer.Ordinal);
        var unclaimed = new HashSet<string>(changed, StringComparer.Ordinal);
        var verdicts = new List<(string? WritingSystem, Readiness.Decision Decision)>();
        AssessmentRecord? standing = null;
        var standingIsReady = true;
        foreach (var record in trial.Records)
        {
            var candidate = load(record.Id);
            var own = candidate.Selection.Words.Select(Nfd).Where(changed.Contains).ToArray();
            unclaimed.ExceptWith(own);
            var decision = evaluate(candidate, own);
            verdicts.Add((record.WritingSystem, decision));
            if (standing is not null && (!standingIsReady || decision.Reasons.Count == 0)) continue;
            standing = candidate with { Details = new AssessmentRecordDetails.Unloaded(candidate.Invocation) };
            standingIsReady = decision.Reasons.Count == 0;
        }
        return (standing!, Together(trial, verdicts, unclaimed));

        static string Nfd(string word) => word.Normalize(System.Text.NormalizationForm.FormD);
    }

    // The union of what stops each writing system, each reason named for the writing systems that give it.
    private static Readiness.Decision Together(CandidateTrial trial,
        IReadOnlyList<(string? WritingSystem, Readiness.Decision Decision)> verdicts, IReadOnlyCollection<string> unclaimed)
    {
        var first = verdicts[0].Decision;
        if (!first.CorrectnessAssessmentRequired) return first;
        var grammar = verdicts.Select(item => item.Decision).FirstOrDefault(item => item.HasDroppedGrammar)
            ?? verdicts.Select(item => item.Decision).FirstOrDefault(item => item.DroppedGrammarReason is not null);
        var reasons = new List<string>();
        if (trial.RecordMissing)
            reasons.Add("an Assessment its Trial recorded is no longer stored, so not every writing system can be " +
                "judged; run a new Trial");
        if (unclaimed.Count > 0)
            reasons.Add(Readiness.DescribeUnmeasuredChangedWords(unclaimed.Order(StringComparer.Ordinal)));
        reasons.AddRange(verdicts
            .SelectMany(item => item.Decision.Reasons.Where(reason => reason != item.Decision.DroppedGrammarReason)
                .Select(reason => (Reason: reason, item.WritingSystem)))
            .GroupBy(item => item.Reason, item => item.WritingSystem, StringComparer.Ordinal)
            .Select(group => Named([.. group.Distinct(StringComparer.Ordinal)], group.Key)));
        // Dropped grammar is the Trial's; an unchecked one is named only when alone.
        if (grammar is { HasDroppedGrammar: false } && reasons.Count > 0) grammar = null;
        if (grammar is not null) reasons.Add(grammar.DroppedGrammarReason!);
        return new Readiness.Decision(reasons, verdicts.Any(item => item.Decision.IsRegression),
            HasDroppedGrammar: grammar?.HasDroppedGrammar == true,
            DroppedGrammarReason: grammar?.DroppedGrammarReason, Dropped: grammar?.Dropped)
        { Orphans = [.. verdicts.SelectMany(item => item.Decision.Orphans).Distinct()] };

        static string Named(string?[] writingSystems, string reason)
        {
            var named = writingSystems.OfType<string>().Order(StringComparer.Ordinal).ToArray();
            var parts = new List<string>();
            if (named.Length > 0)
                parts.Add((named.Length == 1 ? "writing system " : "writing systems ") + string.Join(" and ", named));
            if (named.Length < writingSystems.Length) parts.Add("words with no writing system");
            return "in " + string.Join(" and in ", parts) + ", " + reason;
        }
    }

    /// <summary>Names the Assessment Readiness read, so a refusal says which Trial's evidence it judged.</summary>
    internal static string DescribeCandidate(AssessmentRecord? candidate, int considered, int unread = 0,
        int judgedTogether = 1, bool countsTrials = false)
    {
        if (candidate is null) return "";
        var unit = countsTrials ? "Trial(s)" : "Assessment(s)";
        return $" Apply read Correctness Assessment {candidate.AssessmentId} (Selection '{candidate.Selection.Name}', " +
            $"{candidate.Selection.Words.Count} words, saved {candidate.SavedUtc})" +
            (judgedTogether > 1
                ? $" together with the {judgedTogether - 1} other(s) of its Trial, one for each writing system"
                : "") +
            (considered > 1
                ? $"; the other {considered - 1} {unit} of this revision were checked too and none is ready"
                : "") +
            (unread > 0
                ? $"; {unread} older {unit} were not read, as only the newest {MaxCandidatesRead} are"
                : "") +
            ".";
    }

    internal static SIL.Motif.Model.DryRun.DryRun? FindCurrentBoundDryRun(
        MotifDatabase database,
        ProjectLocator project,
        string proposalJson,
        ManifestDocument manifest,
        SIL.Motif.Contract.Model.Proposal proposal) =>
        FindCurrentBoundDryRun(database, project, proposalJson, manifest, proposal, out _);

    /// <summary>Whether a stored Dry Run's recorded effect digest no longer equals the digest of its effects.</summary>
    internal static bool EffectDigestIsStale(SIL.Motif.Model.DryRun.DryRun dryRun) =>
        !string.Equals(ExpectedEffectSetDigest.Compute(dryRun.ExpectedEffects), dryRun.EffectDigest, StringComparison.Ordinal);

    /// <summary><paramref name="digestStale"/> is set when a stored Dry Run of this anchor was skipped because its effect digest no longer matches its effects.</summary>
    internal static SIL.Motif.Model.DryRun.DryRun? FindCurrentBoundDryRun(
        MotifDatabase database,
        ProjectLocator project,
        string proposalJson,
        ManifestDocument manifest,
        SIL.Motif.Contract.Model.Proposal proposal,
        out bool digestStale,
        ICollection<string>? unreadable = null)
    {
        digestStale = false;
        if (manifest.CurrentIntentDigest is not { } currentIntentDigest || manifest.Anchor is not { } boundAnchor ||
            !string.Equals(IntentDigest.Compute(proposal), currentIntentDigest, StringComparison.Ordinal))
            return null;

        // Matches share the bound anchor, so they are one Dry Run in substance; bind the newest.
        return FindNewestDryRun(database, project, proposal.ProposalId.Value, currentIntentDigest, proposalJson,
            boundAnchor, out digestStale, unreadable);
    }

    internal static SIL.Motif.Model.DryRun.DryRun? FindCurrentBoundDryRunByDigest(
        MotifDatabase database,
        ProjectLocator project,
        string? expectedContentDigest,
        ManifestDocument manifest,
        SIL.Motif.Contract.Model.Proposal proposal,
        out bool digestStale,
        ICollection<string>? unreadable = null)
    {
        digestStale = false;
        if (manifest.CurrentIntentDigest is not { } currentIntentDigest || manifest.Anchor is not { } boundAnchor ||
            !string.Equals(IntentDigest.Compute(proposal), currentIntentDigest, StringComparison.Ordinal))
            return null;

        return FindNewestDryRunByDigest(database, project, proposal.ProposalId.Value, currentIntentDigest,
            expectedContentDigest, boundAnchor, out digestStale, unreadable);
    }

    /// <summary>
    /// The newest published Dry Run of one Proposal revision against the current Baseline, or null. A
    /// <paramref name="proposalJson"/> or <paramref name="boundAnchor"/> also narrows it to that stored content or anchor.
    /// </summary>
    internal static SIL.Motif.Model.DryRun.DryRun? FindNewestDryRun(
        MotifDatabase database,
        ProjectLocator project,
        string proposalId,
        string currentIntentDigest,
        string? proposalJson,
        SIL.Motif.Model.DryRun.BoundDryRunAnchor? boundAnchor,
        out bool digestStale,
        ICollection<string>? unreadable = null,
        Func<string, string?>? readDryRunJson = null) =>
        FindNewestDryRunByDigest(database, project, proposalId, currentIntentDigest,
            proposalJson is null ? null : FrozenProposalRevision.Digest(Encoding.UTF8.GetBytes(proposalJson)),
            boundAnchor, out digestStale, unreadable, readDryRunJson);

    private static SIL.Motif.Model.DryRun.DryRun? FindNewestDryRunByDigest(
        MotifDatabase database,
        ProjectLocator project,
        string proposalId,
        string currentIntentDigest,
        string? expectedContentDigest,
        SIL.Motif.Model.DryRun.BoundDryRunAnchor? boundAnchor,
        out bool digestStale,
        ICollection<string>? unreadable = null,
        Func<string, string?>? readDryRunJson = null)
    {
        digestStale = false;
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var baselines = new BaselineRepository(database);
        var currentBaseline = baselines.GetCurrent(workspaceKey);
        if (currentBaseline is null)
            return null;

        var jobs = new JobRepository(database);
        var readDryRun = readDryRunJson ?? jobs.GetDryRunJson;
        // Filter in SQLite newest-first so non-matching jobs skip payload reads and source hashing.
        var candidateJobIds = jobs.ListDryRunCandidateJobIds(workspaceKey, proposalId, currentIntentDigest,
            expectedContentDigest);
        foreach (var jobId in candidateJobIds)
        {
            try
            {
                if (jobs.GetWithoutDryRun(jobId) is not { ResultJson: { } resultJson } job) continue;
                if (!DryRunInputNames(job.InputJson, expectedContentDigest))
                    continue;

                var input = DryRunJobInput.ParseWithoutSourceCheck(job.InputJson);
                if (!string.Equals(input.Proposal.ProposalId, proposalId, StringComparison.Ordinal) ||
                    !string.Equals(input.Proposal.IntentDigest, currentIntentDigest, StringComparison.Ordinal))
                    continue;

                var completion = DryRunJobCompletion.Parse(resultJson);
                if (input.SourceBaseline is { } queuedSource && queuedSource != completion.SourceBaseline)
                    continue;

                if (completion.ContentDigest != currentIntentDigest ||
                    !DryRunUsesCurrentBaseline(completion, currentBaseline.Token) ||
                    !baselines.IsCurrentEvidence(workspaceKey, completion.BaselineToken))
                    continue;

                input.SourceBaseline?.Validate();

                if (readDryRun(jobId) is not { } dryRunJson)
                    continue;

                RepositoryReadCounters.DryRunParsed();
                var dryRun = SIL.Motif.Model.DryRun.PublishedDryRunCodec.ReadPublished(dryRunJson);
                if (!string.Equals(dryRun.IntentDigest, currentIntentDigest, StringComparison.Ordinal) ||
                    !string.Equals(dryRun.Anchor.IntentDigest, currentIntentDigest, StringComparison.Ordinal) ||
                    (boundAnchor is not null && (dryRun.Anchor != boundAnchor ||
                        !string.Equals(dryRun.EffectDigest, boundAnchor.EffectDigest, StringComparison.Ordinal))))
                    continue;
                if (EffectDigestIsStale(dryRun))
                {
                    digestStale = true;
                    continue;
                }

                return dryRun;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                               KeyNotFoundException or JsonException or ContractParseException or
                                               InvalidDataException or IOException or UnauthorizedAccessException or
                                               NotSupportedException)
            {
                unreadable?.Add(jobId);
            }
        }

        return null;
    }

    /// <summary>The stored Dry Run the bound anchor names, whether or not it is still current.</summary>
    internal static SIL.Motif.Model.DryRun.DryRun? FindAnchoredDryRun(
        MotifDatabase database, ProjectLocator project, ManifestDocument manifest)
    {
        if (manifest.Anchor is not { } anchor) return null;
        var jobs = new JobRepository(database);
        foreach (var header in jobs.ListHeadersByProjectAndKind(
                     ProjectWorkspaceKey.Compute(project), JobCommands.DryRunKind))
        {
            if (!header.DryRunPublished || !header.HasDryRun) continue;
            try
            {
                if (jobs.Get(header.JobId)?.DryRunJson is not { } json) continue;
                RepositoryReadCounters.DryRunParsed();
                var dryRun = SIL.Motif.Model.DryRun.PublishedDryRunCodec.ReadPublished(json);
                if (dryRun.Anchor == anchor) return dryRun;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                               KeyNotFoundException or JsonException or ContractParseException or
                                               InvalidDataException or IOException)
            {
                // Another stored Dry Run may still hold it; without one, only removals by name are allowed.
            }
        }
        return null;
    }

    /// <summary>The Dry Run of the Proposal's current Trial, when it is the one the bound anchor names.</summary>
    internal static SIL.Motif.Model.DryRun.DryRun? FindTrialBoundDryRun(
        MotifDatabase database, ProjectLocator project, CanonicalId proposalId, ManifestDocument manifest,
        string? parserPath = null, Trials.TrialRead? known = null)
    {
        if (manifest.Anchor is not { } anchor) return null;
        var dryRun = known is null ? TrialDryRun(database, project, proposalId, parserPath) : BoundDryRunOf(known);
        return dryRun is not null && dryRun.Anchor == anchor ? dryRun : null;
    }

    /// <summary>The Dry Run a current Trial of this Proposal published, or null without one.</summary>
    internal static SIL.Motif.Model.DryRun.DryRun? TrialDryRun(
        MotifDatabase database, ProjectLocator project, CanonicalId proposalId, string? parserPath = null)
    {
        // The Trial read parsed the stored Dry Run once to build its record; it hands that parse back.
        var read = Trials.GateTrialReadFor(database, project, proposalId.Value, parserPath);
        return read is null ? null : BoundDryRunOf(read);
    }

    /// <summary>The Dry Run of a read Trial that is current and not a working-set Trial, or null.</summary>
    internal static SIL.Motif.Model.DryRun.DryRun? BoundDryRunOf(Trials.TrialRead read) =>
        read.Record is { Freshness: TrialFreshness.Current } trial && !TrialSampleKind.IsWorkingSet(trial.Sample)
            ? read.DryRun : null;

    // A Dry Run another build queued is skipped; a given document also has to be the one it measured.
    private static bool DryRunInputNames(string inputJson, string? expectedContentDigest)
    {
        using var document = JsonDocument.Parse(inputJson);
        var root = document.RootElement;
        if (!DryRunJobInput.HasCurrentSchema(root)) return false;
        if (expectedContentDigest is null) return true;
        return root.TryGetProperty("proposal", out var named) && named.ValueKind == JsonValueKind.Object &&
            named.TryGetProperty("contentSha256", out var digest) && digest.ValueKind == JsonValueKind.String &&
            digest.GetString() == expectedContentDigest;
    }

    private static bool DryRunUsesCurrentBaseline(DryRunJobCompletion completion, BaselineToken currentBaseline)
    {
        if (completion.Freshness is not ("current" or "currentness-not-checked"))
            return false;
        return currentBaseline.HasSameSemanticIdentity(completion.BaselineToken);
    }

    internal static bool AssessmentUsesCurrentBaseline(BaselineRepository baselines, string projectKey,
        AssessmentRecord? assessment)
    {
        if (assessment is null) return false;
        try
        {
            var token = JsonSerializer.Deserialize<BaselineToken>(assessment.BaselineToken, MotifJson.CreateOptions());
            return token is not null && baselines.IsCurrentEvidence(projectKey, token);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return false;
        }
    }

    private static bool LiveMatchesCandidateBaseline(LcmCache live, AssessmentRecord? candidate)
    {
        if (candidate is null) return false;
        try
        {
            var token = JsonSerializer.Deserialize<BaselineToken>(candidate.BaselineToken, MotifJson.CreateOptions());
            return token is not null && AutonomousTrialGate.LiveMatchesBaseline(live, token);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return false;
        }
    }

    private sealed record VerifiedBeforeBinding(
        BaselineSemanticIdentity Identity, IReadOnlyList<string> AssessmentIds, int Words,
        int? PerWordTimeoutMs, string CoverageAssessmentId);

    /// <summary>One run of the applied Trial: verified for binding, or why not.</summary>
    private sealed record BeforeRun(string AssessmentId, int? Words, VerifiedBeforeBinding? Verified, string? Reason);

    /// <summary>Checks every After run of <paramref name="candidate"/>'s Trial, its own first.</summary>
    private static IReadOnlyList<BeforeRun> VerifyTrialRuns(MotifDatabase database, ProjectLocator project,
        AssessmentRepository assessments, CanonicalId proposalId, string expectedIntentDigest,
        AssessmentRecord candidate, LcmCache current, string? parserPath,
        CancellationToken cancellationToken, Action<Exception> recordFailure)
    {
        var runs = new List<(string Id, AssessmentRecord? Record)> { (candidate.AssessmentId, candidate) };
        try
        {
            var trial = Trials.RecordedTrials(database, project, proposalId)
                .FirstOrDefault(item => item.AssessmentIds.Contains(candidate.AssessmentId, StringComparer.Ordinal));
            var others = (trial?.AssessmentIds ?? [])
                .Select(id => (Id: id, Record: assessments.GetHeader(id)))
                .Where(item => item.Record is null || (item.Record.Invocation?.InvocationId is { } invocationId &&
                    invocationId != candidate.Invocation?.InvocationId &&
                    item.Record.Kind is AssessmentKinds.Coverage or AssessmentKinds.Correctness))
                .ToArray();
            runs.AddRange(others.Where(item => item.Record is null));
            // A run is checked from its correctness assessment when it has one, as the gate's own run is.
            runs.AddRange(others.Where(item => item.Record is not null)
                .GroupBy(item => item.Record!.Invocation!.InvocationId, StringComparer.Ordinal)
                .Select(run => run.OrderBy(item => item.Record!.Kind == AssessmentKinds.Correctness ? 0 : 1).First()));
        }
        catch (Exception exception)
        {
            try { recordFailure(exception); }
            catch (Exception) { /* A log that cannot be written must not fail a committed Apply. */ }
        }

        var digests = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? Digest(string path, string label) => digests.TryGetValue(path, out var known)
            ? known
            : digests[path] = CostTally.Time("applied-grammar-digest",
                () => ReadAppliedDigest(parserPath!, path, label, cancellationToken));
        string? cachedSemanticDigest = null;
        string SemanticDigest() => cachedSemanticDigest ??= CostTally.Time("baseline-semantic-digest",
            () => BaselineSemanticDigest.Compute(current));
        var proposalAssessments = new Lazy<IReadOnlyList<AssessmentRecord>>(
            () => assessments.ListByProposal(proposalId));
        var parserVersion = parserPath is null ? null
            : new Lazy<string>(() => ParserExecutableIdentity.CheckVersion(parserPath, fresh: true).Version);
        return runs.Select(run =>
        {
            if (run.Record is not { } record)
                return new BeforeRun(run.Id, null, null, "the Trial's assessment is no longer stored");
            var (verified, failure) = VerifyBeforeAssessment(assessments, proposalId, expectedIntentDigest,
                record, current, parserPath, Digest, SemanticDigest, proposalAssessments, parserVersion,
                cancellationToken, recordFailure);
            return new BeforeRun(run.Id, record.Selection.Words.Count, verified, failure.Reason);
        }).ToArray();
    }

    private static (VerifiedBeforeBinding? Verified, BeforeEvidenceReport Failure) VerifyBeforeAssessment(
        AssessmentRepository assessments, CanonicalId proposalId, string expectedIntentDigest,
        AssessmentRecord candidate, LcmCache current, string? parserPath, Func<string, string, string?> appliedDigest,
        Func<string> semanticDigest, Lazy<IReadOnlyList<AssessmentRecord>> proposalAssessments,
        Lazy<string>? parserVersion, CancellationToken cancellationToken, Action<Exception> recordFailure)
    {
        // The change is already committed and receipted, so nothing here may fail the Apply.
        try
        {
            return VerifyBeforeAssessmentCore(assessments, proposalId, expectedIntentDigest,
                candidate, current, parserPath, appliedDigest, semanticDigest, proposalAssessments, parserVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (null, BeforeEvidenceReport.NotBound(
                "binding was cancelled after the change was applied, while confirming the applied grammar"));
        }
        catch (Exception exception)
        {
            try { recordFailure(exception); }
            catch (Exception) { /* A log that cannot be written must not fail a committed Apply. */ }
            return (null, BeforeEvidenceReport.NotBound("binding failed: " + exception.Message));
        }
    }

    private static (VerifiedBeforeBinding? Verified, BeforeEvidenceReport Failure) VerifyBeforeAssessmentCore(
        AssessmentRepository assessments, CanonicalId proposalId, string expectedIntentDigest,
        AssessmentRecord candidate, LcmCache current, string? parserPath, Func<string, string, string?> appliedDigest,
        Func<string> semanticDigest, Lazy<IReadOnlyList<AssessmentRecord>> proposalAssessments,
        Lazy<string>? parserVersion)
    {
        static (VerifiedBeforeBinding?, BeforeEvidenceReport) Unbound(string reason) =>
            (null, BeforeEvidenceReport.NotBound(reason));
        var invocation = candidate.Invocation;
        if (invocation?.ApprovedExpectationsSha256 is null)
            return Unbound("the Trial's after-evidence has no approved-expectations digest");
        if (!string.Equals(candidate.ProposalIntentDigest, expectedIntentDigest, StringComparison.Ordinal))
            return Unbound("the Trial measured a different Proposal intent than was applied");
        var unretainedTrial = candidate.ProposalId is not null &&
            invocation.SourcePath is null && invocation.WordsPath is null &&
            invocation.TsvPath is null && invocation.StandardErrorPath is null &&
            invocation.AnalysesPath is null && invocation.ImportedSnapshotPath is null &&
            invocation.ImportedSnapshotSha256 is null;
        if (unretainedTrial)
        {
            if (invocation.SourceBytesSha256 is null ||
                !string.Equals(candidate.GrammarSourceSha256, invocation.SourceBytesSha256, StringComparison.Ordinal))
                return Unbound("the Trial's after-evidence source digest does not match its Assessment");
        }
        else
        {
            if (string.IsNullOrEmpty(invocation.SourcePath) || invocation.SourceBytesSha256 is null)
                return Unbound("the Trial's after-evidence names no grammar file");
            if (!File.Exists(invocation.SourcePath) ||
                BatchInvocationEvidence.DigestSource(invocation.SourcePath) != invocation.SourceBytesSha256)
                return Unbound("the evidence's source grammar file changed since it was parsed");
        }
        var baseline = JsonSerializer.Deserialize<BaselineToken>(candidate.BaselineToken, MotifJson.CreateOptions());
        if (baseline is null || baseline.ProjectionVersion != BaselineSemanticDigest.ProjectionVersion)
            return Unbound("the evidence's baseline projection version is not current");
        var storedScope = ScopeCodec.ReadTrial(candidate.ScopeJson, "apply");
        var collectedCoverage = storedScope.Collect.Count == 0 || storedScope.Collect.Contains(AssessmentKind.Coverage);
        var collectedCorrectness = storedScope.Collect.Count == 0 || storedScope.Collect.Contains(AssessmentKind.Correctness);
        AssessmentRecord before;
        string[] assessmentIds;
        string missingWordsReason;
        if (collectedCoverage)
        {
            var coverage = proposalAssessments.Value.LastOrDefault(record =>
                record.Kind == AssessmentKinds.Coverage && record.Invocation?.InvocationId == invocation.InvocationId);
            if (coverage is null) return Unbound("the Trial's coverage assessment was not found");
            if (coverage.Selection.Sha256 != candidate.Selection.Sha256 ||
                !coverage.Selection.Words.SequenceEqual(candidate.Selection.Words, StringComparer.Ordinal))
                return Unbound("the Trial's coverage and correctness assessments cover different words");
            before = coverage;
            assessmentIds = [candidate.AssessmentId, coverage.AssessmentId];
            missingWordsReason = "the Trial's coverage words could not be read";
        }
        else if (collectedCorrectness)
        {
            var correctness = candidate.Kind == AssessmentKinds.Correctness
                ? candidate
                : proposalAssessments.Value.LastOrDefault(record =>
                    record.Kind == AssessmentKinds.Correctness && record.Invocation?.InvocationId == invocation.InvocationId);
            if (correctness is null) return Unbound("the Trial's correctness assessment was not found");
            if (correctness.Selection.Sha256 != candidate.Selection.Sha256 ||
                !correctness.Selection.Words.SequenceEqual(candidate.Selection.Words, StringComparer.Ordinal))
                return Unbound("the Trial's correctness assessments cover different words");
            before = correctness;
            assessmentIds = correctness.AssessmentId == candidate.AssessmentId
                ? [candidate.AssessmentId]
                : [candidate.AssessmentId, correctness.AssessmentId];
            missingWordsReason = "the Trial's correctness words could not be read";
        }
        else
        {
            return Unbound("the Trial's scope collected neither coverage nor correctness");
        }
        if (parserPath is null)
            return Unbound("no parser is available to confirm the applied project matches the Trial");
        if (!File.Exists(parserPath))
            return Unbound("the parser changed since the Trial measured it");
        var effectiveParser = EffectiveParserKey.ForProject(current.ProjectId.Path, parserPath);
        if (!effectiveParser.MatchesExecutable(invocation.ExecutableBytesSha256))
            return Unbound("the parser changed since the Trial measured it");
        if (effectiveParser.Compare(invocation.ExecutableBytesSha256) is { IsCurrent: false } parserFreshness)
            return Unbound(parserFreshness.Reason ?? ListedStemGuesses.ChangedReason);
        var version = parserVersion!.Value;
        if (version == "unavailable" || version != invocation.ExecutableVersion)
            return Unbound("the parser version changed since the Trial measured it");
        var expectedGrammarDigest = unretainedTrial
            ? invocation.GrammarDigestSemantics == PanGlossInterfaceVersions.GrammarDigestSemantics &&
                PanGlossGrammarDigest.IsDigest(invocation.GrammarDigest)
                ? invocation.GrammarDigest : null
            : appliedDigest(invocation.SourcePath!, "apply-trial-source-digest");
        if (expectedGrammarDigest is null)
            return Unbound("the Trial's after-state grammar digest is unavailable or uses another rule");
        var appliedGrammarDigest = appliedDigest(current.ProjectId.Path, "apply-project-digest");
        if (appliedGrammarDigest is null)
            return Unbound("the applied project's grammar digest could not be read");
        if (!string.Equals(appliedGrammarDigest, expectedGrammarDigest, StringComparison.Ordinal))
            return Unbound("the applied project's grammar differs from the Trial's after-state");
        var beforeFacts = assessments.ReadWordReuseFacts(before.AssessmentId);
        if (beforeFacts?.Words is not { } parsedWords)
            return Unbound(missingWordsReason);
        var approved = ApprovedMorphologyReader.Read(current, ApprovedMorphologyReader.FormsOf(parsedWords));
        if (!ApprovedExpectationsDigest.Matches(invocation.ApprovedExpectationsSha256, approved))
            return Unbound("the applied project's approved expectations differ from the Trial's after-evidence");
        var digest = semanticDigest();
        var identity = new BaselineSemanticIdentity(baseline.ProjectIdentity, digest, baseline.ProjectionVersion);
        return (new VerifiedBeforeBinding(identity, assessmentIds,
            before.Selection.Words.Count, invocation.PerWordTimeoutMs, before.AssessmentId),
            BeforeEvidenceReport.NotBound("binding did not complete"));
    }

    // No machine slot, because Apply holds the project lease; null for a partial grammar.
    internal static string? ReadAppliedDigest(string parserPath, string path, string label,
        CancellationToken cancellationToken)
    {
        var cacheRoot = SIL.Motif.Commands.Queries.RealizesParseIndexCache.DefaultRoot;
        string? parserDigest = null;
        string ParserDigest() => parserDigest ??= BatchInvocationEvidence.DigestFile(parserPath);
        var noSettings = new Dictionary<string, string>(StringComparer.Ordinal);
        var identity = SIL.Motif.Commands.Queries.GrammarDigestMemo.IdentityOf(path, ParserDigest, noSettings);
        if (identity is not null && SIL.Motif.Commands.Queries.GrammarDigestMemo.Read(cacheRoot, identity) is { } remembered)
            return remembered;
        var stamp = SIL.Motif.Commands.Queries.GrammarDigestMemo.StampOf(path);
        var (digest, whole) = SIL.Motif.Commands.Queries.PanGlossIndexBuilder.ReadGrammarDigest(
            parserPath, path, label, cancellationToken, cap: PanGlossGrammarDigest.DefaultTimeout);
        if (!whole) return null;
        if (identity is not null &&
            identity == SIL.Motif.Commands.Queries.GrammarDigestMemo.IdentityOf(path, ParserDigest, noSettings) &&
            stamp == SIL.Motif.Commands.Queries.GrammarDigestMemo.StampOf(path))
            SIL.Motif.Commands.Queries.GrammarDigestMemo.Write(cacheRoot, identity, digest);
        return digest;
    }

    private static bool ShouldFailBindForTest(string fwDataPath) =>
        IsTestTarget(TestPoints.FailBindFor, fwDataPath);

    internal static IReadOnlyCollection<string> ChangedWords(SIL.Motif.Contract.Model.Proposal proposal) =>
        Distinct(proposal, FitWord);

    internal static IEnumerable<string> ChangedWords(JsonElement? extension) =>
        extension is { ValueKind: JsonValueKind.Object } payload
            ? FitWord(payload).Where(word => !string.IsNullOrWhiteSpace(word)).Select(word => word!)
            : [];

    // Trial scope only: never an Apply readiness or overlap "changed word".
    internal static IReadOnlyCollection<string> TrialScopeWords(SIL.Motif.Contract.Model.Proposal proposal) =>
        Distinct(proposal, extension => FitWord(extension).Concat(TrialWords(extension)));

    private static IReadOnlyCollection<string> Distinct(
        SIL.Motif.Contract.Model.Proposal proposal, Func<JsonElement, IEnumerable<string?>> pick) =>
        proposal.Operations.Select(operation => operation.Extensions)
            .Where(extension => extension is { ValueKind: JsonValueKind.Object })
            .SelectMany(extension => pick(extension!.Value))
            .Where(word => !string.IsNullOrWhiteSpace(word))
            .Select(word => word!)
            .Distinct(StringComparer.Ordinal).ToArray();

    private static IEnumerable<string?> FitWord(JsonElement extension) =>
        extension.TryGetProperty("changeFit", out var fit) && fit.ValueKind == JsonValueKind.Object &&
        fit.TryGetProperty("wordformForm", out var form)
            ? [form.GetString()] : [];

    // An operation that moves no parse may still name the words it sits on, so a Trial measures just those.
    private static IEnumerable<string?> TrialWords(JsonElement extension) =>
        extension.TryGetProperty("trialWords", out var words) && words.ValueKind == JsonValueKind.Array
            ? words.EnumerateArray().Where(word => word.ValueKind == JsonValueKind.String).Select(word => word.GetString())
            : [];

    /// <summary>Why a declined, withdrawn or superseded Proposal cannot be applied, or null for any other status.</summary>
    internal static Refusal? ClosedStatusRefusal(ProposalRecord record, string id)
    {
        (string? StatusWord, string? NextStep) closed = record.Status switch
        {
            ManifestStatus.Rejected => ("Declined", "Reopen it, then Finalize its Draft, before applying it."),
            ManifestStatus.Withdrawn => ("Withdrawn", "Reopen it, then Finalize its Draft, before applying it."),
            ManifestStatus.Superseded => ("Superseded", $"Open replacement Proposal {record.SupersededBy} instead."),
            _ => (null, null),
        };
        return closed.StatusWord is null ? null : new Refusal(
            "proposal.invalid-status", FailureReason.Refused,
            $"Proposal {id} is {closed.StatusWord} and cannot be applied. {closed.NextStep}",
            ProposalCommands.Fact(("proposalId", id), ("status", record.Status), ("supersededBy", record.SupersededBy)));
    }

    internal static Refusal AppliedContentMismatchRefusal(ProjectLocator project, string id,
        AppliedContentMismatchException mismatch) => new(
        "apply.applied-content-mismatch", FailureReason.Refused,
        mismatch.Message + (ProjectReconciliationMarker.Exists(project.FullFwDataPath)
            ? " The project carries a reconciliation warning: inspect the project, then choose Refresh in the Motif window to acknowledge it."
            : ""),
        ProposalCommands.Fact(("proposalId", id)));

    internal static Refusal DryRunMissingRefusal(string id) => new(
        "apply.dry-run-missing", FailureReason.Refused,
        $"Proposal {id} has no bound DryRun recorded. Run 'motif dry-run {id} --project <fwdata>' first, " +
        $"then 'motif apply --proposal {id} --project <fwdata>'.",
        ProposalCommands.Fact(("proposalId", id)));

    internal static Refusal ReconciliationNeededRefusal(ProjectLocator project, string id) => new(
        "apply.reconciliation-needed", FailureReason.StoreInconsistent,
        $"An earlier Apply left a warning beside this project ({ProjectReconciliationMarker.PathFor(project.FullFwDataPath)}), " +
        $"and the project's applied log has no entry for Proposal {id}. Inspect the project file, then choose " +
        "Refresh in the Motif window to acknowledge the warning, before applying.",
        ProposalCommands.Fact(("proposalId", id)));

    internal static Refusal AppliedNotInProjectRefusal(string id) => new(
        RefusalCodes.ApplyAppliedNotInProject, FailureReason.Refused,
        $"Proposal {id} is recorded as applied, but the project does not hold it (a restored backup or " +
        "a Send/Receive may have reverted it). Its Trial evidence is gone. Next: author a new Proposal " +
        "and run a Trial on it.",
        ProposalCommands.Fact(("proposalId", id)));

    /// <summary>The first refusal Apply gives from the weighed evidence, or null when it may go on.</summary>
    internal static Refusal? AuthorizationRefusal(ApplyAuthorizationDecision authorization, ProjectLocator project,
        string id, bool applied, bool force)
    {
        if (authorization.PendingRefusal is { } pending) return pending;
        if (!force && authorization.BuildRefusal is { } build) return build;
        if (authorization.GateRefusal is { } heldByGate && (!force || authorization.GateStop is { Unmeasured: true }))
            return heldByGate;
        var candidate = authorization.Candidate;
        var readiness = authorization.Readiness;
        // An applied Proposal's evidence is released at Apply; its repeat records nothing new, so it needs none.
        if (applied || authorization.Authorized(force)) return null;
        var guidance = candidate is null
            ? "Apply requires a Correctness Assessment for this revision. Run a Trial that collects " +
              "approved morphology comparisons; timing-only evidence cannot satisfy this requirement. " +
              "In a project with no stems, inspect the recorded parse results and approved comparisons. " +
              "A Correctness result with zero approved expectations supplies no comparison of approved readings."
            : "Review the Correctness evidence and resolve the reported readiness reasons before applying.";
        return new Refusal(
            readiness.IsRegression ? "apply.regression"
                : readiness.HasDroppedGrammar ? "apply.dropped-grammar" : "apply.not-ready",
            FailureReason.Refused,
            $"Proposal {id} is not ready to apply: {string.Join("; ", readiness.Reasons)}. {guidance}" +
            SIL.Motif.Contract.Review.ReportView.StoppedWayOut(
                Queries.TrialAdvice.ProjectArg(project.FullFwDataPath), id, readiness.RefusedStops.Count,
                readiness.RefusedStops.Count(stop => stop.ExpectCappedExcuses),
                readiness.RefusedStops.Count(stop => stop.AtCompoundDepth)) +
            DescribeCandidate(candidate, authorization.Considered, authorization.Unread,
                authorization.JudgedTogether, authorization.CountsTrials) +
            (readiness.Orphans.Count > 0 ? " Next: " + Readiness.RetireNext + "." : ""),
            readiness.Orphans.Count > 0
                ? ProposalCommands.Fact(("proposalId", id), ("assessmentId", candidate?.AssessmentId), ("next", Readiness.RetireNext))
                : ProposalCommands.Fact(("proposalId", id), ("assessmentId", candidate?.AssessmentId)));
    }

    internal static CommandOutcome<ApplyProjection> Commit(
        MotifDatabase database, ProjectLocator project, string proposalId, Actor actor, ProjectApplyLease? lease,
        bool force = false, ApplyAttribution? attribution = null, bool noBackground = false,
        CancellationToken cancellationToken = default, ApplyDryRunSource dryRunSource = ApplyDryRunSource.Trial,
        OpenedApplyProject? opened = null, ApplyPreloaded? preloaded = null)
    {
        LcmCache? cache = null;
        var receiptRecorded = false;
        ApplyRestorePoint.Staged? restorePoint = null;
        Exception? restorePointFailure = null;
        RestorePointReport? restorePointReport = null;
        attribution ??= new ApplyAttribution();
        if (ApplyAttributionCheck.Refusal(actor, attribution, force) is { } attributionRefusal)
            return CommandOutcome<ApplyProjection>.Refused(attributionRefusal);
        try
        {
            var repository = CommandRepository(database, project);
            var spec = new ApplyRequestSpec(project.FullFwDataPath, proposalId, actor, dryRunSource, force,
                attribution, NoBackground: noBackground);
            var evaluation = ProposalApplyEvaluator.Evaluate(database, project, spec,
                ApplyInspectionDepth.LiveCommit, opened: opened, preloaded: preloaded);
            if (evaluation.Prepared is not { } prepared)
                return CommandOutcome<ApplyProjection>.Refused(evaluation.FirstRefusal!);

            var id = prepared.NormalizedId;
            var canonicalId = prepared.CanonicalId;
            var record = prepared.RecordWithoutJson;
            var envelope = prepared.Envelope;
            if (prepared.NeedsMarkerRecovery)
                return RecoverFromMarker(database, repository, project, id, envelope);

            var manifest = prepared.Manifest;
            var authorization = prepared.Authorization;
            var candidate = authorization.Candidate;
            var readiness = authorization.Readiness;
            var assessments = new AssessmentRepository(database);
            var gateWaiver = prepared.Gate?.Waiver;
            var checkedTrial = prepared.Gate?.CheckedTrial;
            var checkedGateStop = prepared.Gate?.Stop;
            var checkedGateOnCache = prepared.Gate?.CheckedOnCache == true;

            FwDataProjectLoader loader;
            string? recordedSource;
            ProgressSourceIdentity? originalIdentity;
            ProgressSidecarIdentity? loadedSidecars;
            PreflightedEnvelope? openedPreflighted = null;
            if (opened is not null)
            {
                loader = opened.Loader;
                recordedSource = opened.RecordedSource;
                originalIdentity = opened.OriginalIdentity;
                loadedSidecars = opened.LoadedSidecars;
                openedPreflighted = opened.Preflighted;
                cache = opened.TakeCache();
            }
            else
            {
                var openedNow = OpenApplyCache(database, project, lease);
                if (!openedNow.Succeeded) return CommandOutcome<ApplyProjection>.Refused(openedNow.Refusal!);
                loader = openedNow.Value!.Loader;
                recordedSource = openedNow.Value.RecordedSource;
                originalIdentity = openedNow.Value.OriginalIdentity;
                loadedSidecars = openedNow.Value.LoadedSidecars;
                cache = openedNow.Value.TakeCache();
            }
            try
            {
                FwDataProjectLoader.RequireProjectPath(cache, project.FullFwDataPath);
                // The skips above trust the store's Applied status; the project's own applied log must agree.
                if (record.Status == ManifestStatus.Applied && ProposalApplier.FindAlreadyApplied(cache, envelope) is null)
                    return CommandOutcome<ApplyProjection>.Refused(AppliedNotInProjectRefusal(id));
                if (record.Status != ManifestStatus.Applied &&
                    RecordAlreadyAppliedFromLog(database, repository, project, id, envelope, cache) is { } recordedFromLog)
                {
                    receiptRecorded = true;
                    return WithWarning(recordedFromLog, ClearMarkerIfNothingOutstanding(database, repository, project, cache));
                }
                // Re-check the gate on the opened live cache only when evaluation did not already check it on that cache.
                Refusal? liveGateRefusal = null;
                AutonomousTrialGate.GateStop? liveStop = checkedGateStop;
                if ((actor.IsAgent || authorization.GatesApply) && record.Status != ManifestStatus.Applied &&
                    !(opened is not null && checkedGateOnCache))
                {
                    liveGateRefusal = AutonomousTrialGate.Check(database, project, record, out gateWaiver, out checkedTrial,
                        cache, forPerson: !actor.IsAgent, onStop: stop => liveStop = stop,
                        exempt: authorization.GatesApply ? false : null, operations: envelope.Operations);
                }
                if (liveGateRefusal is not null && (!force || liveStop is { Unmeasured: true }))
                    return CommandOutcome<ApplyProjection>.Refused(liveGateRefusal);
                if (loadedSidecars?.Current(project.FullFwDataPath) != true) loadedSidecars = null;
                var loadedSource = originalIdentity is null ? null
                    : CostTally.Time("source-identity", () => ProgressSourceIdentity.Capture(project.FullFwDataPath));
                if (record.Status != ManifestStatus.Applied)
                {
                    var currentBaseline = new BaselineRepository(database)
                        .GetCurrent(ProjectWorkspaceKey.Compute(project))?.Token;
                    var alreadyPreflighted = openedPreflighted is not null &&
                        openedPreflighted.BaselineToken == currentBaseline &&
                        openedPreflighted.IntentDigest == IntentDigest.Compute(envelope) &&
                        FwDataProjectLoader.HasNoPendingChange(cache);
                    var nonFitting = alreadyPreflighted
                        ? []
                        : CostTally.Time("change-fit-preflight", () => ChangeFitPreflight.Check(cache, envelope, currentBaseline)
                            .Where(change => !change.StillFits).ToArray());
                    if (nonFitting.Length > 0)
                    {
                        var uncertain = nonFitting
                            .Where(change => change.Status == ChangeFitStatus.Uncertain).ToArray();
                        if (uncertain.Length > 0)
                        {
                            var changeIds = uncertain.Select(change => change.ChangeId ?? change.OperationId).ToArray();
                            return CommandOutcome<ApplyProjection>.Refused(
                                PendingChangeRefusals.Uncertain(changeIds, id));
                        }
                        return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                            "apply.change-no-longer-fits", FailureReason.Refused,
                            $"Cannot apply Proposal {id}: {string.Join("; ", nonFitting.Select(change => change.Reason))}. " +
                            "Reopen it and remove or replace the changes that no longer fit.",
                            ProposalCommands.Fact(("proposalId", id))));
                    }
                }
                if (attribution.WriteNote && !ApplyNoteWriter.CanWrite(cache))
                {
                    return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                        RefusalCodes.ApplyNoteUnavailable, FailureReason.Refused,
                        "This project has no Research Notebook, so Apply cannot write a note there. " +
                        "Apply again without the note.", ProposalCommands.Fact(("proposalId", id))));
                }
                var description = string.IsNullOrWhiteSpace(attribution.Message)
                    ? manifest.Label ?? ""
                    : attribution.Message.Trim();
                var note = attribution.WriteNote
                    ? new ApplyNote(manifest.Label ?? "Motif change", record.Rationale)
                    : null;
                if (ApplyAdmission.Check(new ApplyAdmissionContext(database, project, canonicalId,
                        () => envelope.Operations, actor, Cache: cache), ApplyAdmissionPhase.Standing) is { } beforeMutationRefusal)
                    return CommandOutcome<ApplyProjection>.Refused(beforeMutationRefusal);
                if (record.Status != ManifestStatus.Applied)
                {
                    // The point is written before anything changes and swapped in after the Receipt commits.
                    try { restorePoint = CostTally.Time("restore-point", () => ApplyRestorePoint.Stage(database, project, canonicalId.Value)); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        restorePointFailure = exception;
                        restorePointReport = RestorePointReport.NotWritten("staging failed: " + exception.Message);
                        // An older point would otherwise stay the newest and be mistaken for this Apply's.
                        ApplyRestorePoint.DropAll(project.FullFwDataPath);
                    }
                }
                else
                {
                    restorePointReport = RestorePointReport.NotWritten("the Proposal was already applied");
                }
                var candidateMatchedBaselineBeforeApply = CostTally.Time("baseline-match",
                    () => LiveMatchesCandidateBaseline(cache, candidate));
                var patternsBefore = CostTally.Time("stale-links-snapshot",
                    () => ApplyStaleLinks.Snapshot(cache));
                // Read before the project changes, or the Trial that admitted this Apply would read as stale.
                var trialAtApply = record.Status == ManifestStatus.Applied ? null : TrialAtApply(database, project, canonicalId, checkedTrial);
                var forced = force && record.Status != ManifestStatus.Applied
                    ? ForcedPast(database, project, canonicalId, envelope, authorization,
                        liveStop ?? authorization.GateStop, cache) : null;
                // The anchored Dry Run's list stays what was reviewed after the Baseline moves.
                var reviewed = authorization.BoundDryRun ?? FindAnchoredDryRun(database, project, manifest);
                var expectedEffects = reviewed?.ExpectedEffects;
                // Release evaluation-only Dry Run / Assessment word buffers before mutating the project.
                var candidateForBind = candidate is null ? null
                    : candidate with { Details = new AssessmentRecordDetails.Unloaded(candidate.Invocation) };
                candidate = candidateForBind;
                reviewed = null;
                prepared = null!;
                evaluation = null!;
                authorization = authorization with { BoundDryRun = null, Candidate = candidateForBind };
                var countsBefore = CostTally.Time("progress-event", () => ProgressEventFacts.Count(cache));
                var receipt = CostTally.Time("apply-ops", () => ProposalApplier.Apply(cache, envelope, manifest.Anchor!, string.Empty, description,
                    ApplyModes.Of(actor), note, expectedEffects,
                    checkAfterState: after => ApplyStaleLinks.Verify(id, patternsBefore, after)));
                if (receipt.AlreadyApplied)
                {
                    restorePoint?.Discard();
                    restorePoint = null;
                    restorePointReport = RestorePointReport.NotWritten("the Proposal was already applied");
                }
                var countsAfter = CostTally.Time("progress-event", () => ProgressEventFacts.Count(cache));

                // The core never saves; the host does, only after the unit of work has closed.
                IReadOnlyList<string> closedTrackers = [];
                if (!receipt.AlreadyApplied)
                {
                    try
                    {
                        closedTrackers = IssueCommands.CloseTrackedInCache(cache, id,
                            SIL.Motif.LiveHost.Issues.MotifIssueStatuses.Done,
                            $"Applied Proposal {id} (receipt {receipt.AppliedLogEntry.TimestampUtc}, digest {receipt.EffectDigest}).",
                            actor);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        ProjectDiagnosticLog.Append(project.FullFwDataPath,
                            $"Apply of Proposal {id} continued, but its auto-filed tracker issue could not be closed.",
                            exception);
                    }
                    try
                    {
                        ApplyRestorePoint.FaultForTest.Value?.Invoke("save");
                        CostTally.Time("xml-save", () => loader.Save(cache, project.FullFwDataPath));
                    }
                    catch (Exception ex)
                    {
                        var keptCopy = restorePoint?.Keep();
                        throw new NeedsReconciliationException(
                            ReconciliationBoundary.Save,
                            (keptCopy is null ? "" : $"The project as it was before this Apply is saved in {keptCopy}. ") +
                            $"Proposal {id} committed to the live project, but saving it to the .fwdata " +
                            "file failed partway through. This is not a rollback: the file's on-disk " +
                            "state is not guaranteed intact, and the project's WritingSystemStore (the LDML files) may also " +
                            "have changed, because it is written just before the commit. Do not retry automatically -- inspect the " +
                            "project file before doing anything else with it.",
                            ex);
                    }
                    finally
                    {
                        FileDigestMemo.Invalidate(project.FullFwDataPath);
                    }
                    // The save returned; confirm the file holds the change before anything is recorded.
                    CostTally.Time("save-verify", () => ApplySaveCheck.RequireOnDisk(project.FullFwDataPath, receipt.AppliedLogEntry.ProposalId));
                }

                if (DisposedInApplyForTest.Value is { } disposedFor && IsSamePath(disposedFor, project.FullFwDataPath))
                    throw new ObjectDisposedException("SQLitePCL.sqlite3");

                string? coverageNotice = null;
                try
                {
                    if (ShouldFailReceiptWriteForTest(project.FullFwDataPath))
                        throw new IOException("Injected receipt write failure.", unchecked((int)0x80070020));
                    if (IsTestTarget(TestPoints.BusyReceiptWriteFor, project.FullFwDataPath))
                        throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);
                    var progressFacts = CostTally.Time("progress-event", () => ProgressEventFacts.ForApply(database, project, canonicalId, envelope.Operations.Count,
                        countsBefore, countsAfter, trialAtApply?.JobId, IntentDigest.Compute(envelope), receipt.AlreadyApplied,
                        saved: new ProgressEventFacts.AppliedProject(cache, PanGlossExecutable.TryLocate())));
                    coverageNotice = progressFacts.CoverageNotice;
                    CostTally.Time("receipt-write", () => repository.RecordAppliedReceipt(WithFirstTrial(database, project, canonicalId, WithComposers(WithRecordFiles(gateWaiver is null ? receipt : receipt with { TrialGateWaiver = gateWaiver }, envelope, cache), envelope)) with { Trial = trialAtApply, Forced = forced }, progressFacts));
                }
                catch (Exception ex)
                {
                    throw new NeedsReconciliationException(
                        ReconciliationBoundary.ReceiptRecording,
                        $"Proposal {id} was applied and saved to the project, but recording that in the " +
                        "proposal store failed. The project and the store now disagree about whether " +
                        "this Proposal is applied. To recover, run 'motif apply --proposal " + id + " --project " +
                        project.FullFwDataPath + "': Motif checks the project's applied log and records the " +
                        "Receipt only if the change is there.",
                        ex);
                }

                receiptRecorded = true;
                var postApplyNotes = new List<string>();
                if (closedTrackers.Count > 0)
                    postApplyNotes.Add($"Closed auto-filed tracker issue(s): {string.Join(", ", closedTrackers)}.");
                if (coverageNotice is not null) postApplyNotes.Add(coverageNotice);
                var logged = false;
                void NotePostApplyFailure(string note, Exception exception)
                {
                    postApplyNotes.Add(note);
                    if (logged) return;
                    logged = ProjectDiagnosticLog.Append(project.FullFwDataPath,
                        $"Apply of Proposal {id} completed, but: {note}", exception);
                    if (logged)
                        postApplyNotes.Add($"Details are in {ProjectDiagnosticLog.PathFor(project.FullFwDataPath)}.");
                }
                void TryPostApplyStep(string action, string next, Action work)
                {
                    try { Contention.RunStore(Contention.Budgets.StoreRetry, work); }
                    catch (Exception exception)
                    {
                        NotePostApplyFailure($"Apply completed, but {action} could not be completed. " +
                            $"The apply succeeded. {next}", exception);
                    }
                }
                if (restorePointFailure is not null)
                    NotePostApplyFailure("Apply completed, but no restore point was written, and the earlier one was removed, so `motif store restore-point` has nothing to restore.", restorePointFailure);
                var quotedProject = "\"" + project.FullFwDataPath + "\"";
                var refreshVerb = $"Finish this stage with `motif baseline capture --project {quotedProject}`.";
                var promoteNext = "The new Assessment was not made current; `motif assess " + quotedProject +
                    "` creates a fresh current one.";
                var bindNext = "The Before Assessment was not bound to the saved project state, so a later Trial of this " +
                    "project may measure its Before state again.";

                if (restorePoint is not null)
                    TryPostApplyStep("writing the restore point", "The earlier restore point was removed, so `motif store restore-point` has nothing to restore.", () =>
                    {
                        try { restorePointReport = ApplyRestorePoint.Promote(restorePoint, project.FullFwDataPath); }
                        catch (Exception exception)
                        {
                            restorePointReport = RestorePointReport.NotWritten("promoting failed: " + exception.Message);
                            ApplyRestorePoint.DropAll(project.FullFwDataPath);
                            throw;
                        }
                    });
                TryPostApplyStep("keeping the Answers about words the project does not hold",
                    $"Run `motif apply --proposal {canonicalId.Value} --project <fwdata>` again to keep them.", () =>
                    SIL.Motif.Commands.Answers.AnswerStoreWriter.Carry(database, canonicalId.Value, envelope));
                TryPostApplyStep("Source index queueing", refreshVerb, () =>
                {
                    var sources = SIL.Motif.Scripture.SourceList.Read(cache);
                    // Foreground-only: build from the already-loaded cache so no copy or second project load runs.
                    if (noBackground)
                    {
                        var failure = SIL.Motif.Worker.Sources.SourceIndexRefresh.BuildInForeground(database, sources,
                            cancellationToken, loadedCache: cache);
                        if (!string.IsNullOrEmpty(failure))
                        {
                            ProjectDiagnosticLog.Append(project.FullFwDataPath,
                                "Apply completed, but its Source index could not be built in the foreground.",
                                new InvalidOperationException(failure));
                            postApplyNotes.Add("Apply completed, but the Source index could not be built in the foreground " +
                                "and stays pending-foreground. The apply succeeded. Finish this stage with " +
                                "`motif baseline capture --project \"" + project.FullFwDataPath + "\"`.");
                        }
                    }
                    else SIL.Motif.Worker.Sources.SourceIndexRefresh.Enqueue(database, sources);
                });
                TryPostApplyStep("Progress publication", refreshVerb, () => CostTally.Time("progress-publish", () =>
                {
                    var pending = ProgressRepository.PendingReceipt(database, canonicalId.Value);
                    if (pending is null) return;
                    BeforeProgressPublication.Value?.Invoke();
                    var existing = ProgressRepository.ReadPending(database, pending);
                    if (existing is null) return;
                    var sourceMatches = !receipt.AlreadyApplied && loadedSource is not null &&
                        originalIdentity is not null && loadedSource.Digest == originalIdentity.Digest &&
                        existing.Value.State.SourceIdentityJson == recordedSource;
                    var progress = sourceMatches
                        ? ProgressDeltaBuilder.Apply(cache, existing.Value.Projection, envelope.Operations) : null;
                    var incremental = progress is not null;
                    var contentRevision = existing.Value.State.ContentRevision;
                    if (progress is null)
                    {
                        progress = CostTally.Time("progress-rebuild", () =>
                        {
                            var textWords = TextWordsProjectionBuilder.Build(cache, CancellationToken.None, includeCoverage: true);
                            return ProgressProjectionBuilder.Build(textWords);
                        });
                        contentRevision = "content/" + pending;
                    }
                    var saved = new DateTimeOffset(File.GetLastWriteTimeUtc(project.FullFwDataPath), TimeSpan.Zero);
                    var savedSource = CostTally.Time("source-identity",
                        () => ProgressSourceIdentity.Capture(project.FullFwDataPath));
                    if (loadedSidecars is null || savedSource?.SidecarDigest != loadedSidecars.Digest) return;
                    ProgressRepository.PublishApplied(database, progress, pending, saved, contentRevision,
                        incremental ? existing.Value.Projection : null, savedSource.Serialize());
                }));

                TryPostApplyStep("post-receipt housekeeping", refreshVerb, () =>
                {
                    if (ShouldFailAfterReceiptForTest(project.FullFwDataPath))
                        throw new IOException("Injected post-receipt failure.");
                });
                BeforeEvidenceReport? beforeEvidence;
                if (candidate is null)
                    beforeEvidence = BeforeEvidenceReport.NotBound("the Apply had no Trial after-evidence to bind")
                        with { NoTrial = true };
                else if (!candidateMatchedBaselineBeforeApply)
                    beforeEvidence = BeforeEvidenceReport.NotBound("the live project differed from the Trial's Baseline before Apply");
                else
                {
                    var bindStarted = Stopwatch.GetTimestamp();
                    var expectedIntentDigest = IntentDigest.Compute(envelope);
                    var bindParserPath = PanGlossExecutable.TryLocate();
                    var runs = VerifyTrialRuns(database, project, assessments, canonicalId, expectedIntentDigest,
                        candidate, cache, bindParserPath, cancellationToken, exception => ProjectDiagnosticLog.Append(
                            project.FullFwDataPath,
                            $"Apply of Proposal {id} completed, but its Before evidence could not be bound.", exception));
                    var verified = runs.Where(run => run.Verified is not null).Select(run => run.Verified!).ToArray();
                    var unbound = runs.Where(run => run.Verified is null)
                        .Select(run => new UnboundBeforeRun(run.AssessmentId, run.Words, run.Reason!)).ToArray();
                    var unboundOrNull = unbound.Length == 0 ? null : unbound;
                    beforeEvidence = BeforeEvidenceReport.NotBound(runs[0].Reason ?? "binding did not complete")
                        with { Unbound = unboundOrNull };
                    if (verified.Length > 0)
                        TryPostApplyStep("Before Assessment binding", bindNext, () =>
                        {
                            if (ShouldFailBindForTest(cache.ProjectId.Path))
                            {
                                beforeEvidence = BeforeEvidenceReport.NotBound("binding failed: Injected before-evidence binding failure.");
                                return;
                            }
                            // One transaction, so a retry after a lock never repeats rows an earlier attempt wrote.
                            new BeforeAssessmentBindingRepository(database).BindAll(
                                verified.SelectMany(run => run.AssessmentIds).ToArray(), verified[0].Identity);
                            beforeEvidence = new BeforeEvidenceReport(true, verified.Sum(run => run.Words),
                                verified[0].PerWordTimeoutMs, verified[0].CoverageAssessmentId, Unbound: unboundOrNull);
                        });
                    if (beforeEvidence.Bound && runs[0].Verified is not null)
                        TryPostApplyStep("Assessment promotion", promoteNext, () =>
                            assessments.PromoteToCurrent(candidate.AssessmentId));
                    CostTally.RecordStage("before-evidence-bind", Stopwatch.GetTimestamp() - bindStarted);
                }
                TryPostApplyStep("release of the Trial evidence and states this Apply superseded",
                    "Run `motif store prune --project " + quotedProject + "`, then repeat it with the plan id and --apply --plan, to release them.", () =>
                    CostTally.Time("store-prune-release", () =>
                {
                    // A busy lease leaves a marker; the project's next Assess or Trial finishes the release.
                    using var releaseLease = Contention.TryAcquireParseLease(database);
                    if (releaseLease is null)
                    {
                        PendingRelease.Mark(RunnerOptions.ResolveRoot(), ProjectWorkspaceKey.Compute(project), rows: true);
                        return;
                    }
                    StorePruneCommand.ReleaseSuperseded(database, project, releaseLease,
                        candidate is null ? [] : [candidate.AssessmentId]);
                }));

                var projectionStarted = Stopwatch.GetTimestamp();
                var readinessProjection = authorization.ToProjection(force);
                ApplyProjection projection;
                try
                {
                    var citations = envelope.Operations
                        .Select(operation => (Operation: operation, Citation: CitationView.Of(operation)))
                        .Where(item => item.Citation is not null)
                        .Select(item => new CitedOperationRow(id, manifest.Label, item.Operation.OperationId.Value,
                            item.Operation.Kind, item.Operation.Target?.Value, item.Operation.EntityId?.Value,
                            item.Citation))
                        .ToArray();
                    projection = ApplyProjectionBuilder.Build(id, receipt, readinessProjection,
                        citations.Length == 0 ? null : citations,
                        envelope.Operations.Select(operation => operation.Kind).ToArray(), envelope, ComposerVerbNames.Of);
                }
                catch (Exception exception)
                {
                    NotePostApplyFailure("The Apply result could not include its complete effect summary.", exception);
                    projection = new ApplyProjection(id, receipt.AlreadyApplied, receipt.ResultNote, [],
                        receipt.EffectDigest, new AppliedLogEntrySummary(
                            receipt.AppliedLogEntry.ProposalId.ToString("D"), receipt.AppliedLogEntry.TimestampUtc,
                            receipt.AppliedLogEntry.User, receipt.AppliedLogEntry.IntentDigest,
                            receipt.Mode, receipt.Message), readinessProjection)
                    {
                        OperationKinds = envelope.Operations.Select(operation => operation.Kind).ToArray(),
                    };
                }
                if (readiness.CorrectnessAssessmentExemptionReason is { } reason)
                    postApplyNotes.Add("Correctness Assessment not required: " + reason);
                if (!receipt.AlreadyApplied)
                    postApplyNotes.Add("The Baseline is now stale: Apply changed the project. " +
                        $"Capture a new one before the next Trial or Dry Run: motif baseline capture --project {project.FullFwDataPath}");
                // Disposed here rather than in the finally so a failure can still reach the result's note.
                try
                {
                    if (ShouldFailCacheDisposeForTest(project.FullFwDataPath))
                        throw new IOException("Injected cache disposal failure.");
                    cache.Dispose();
                }
                catch (Exception exception)
                {
                    NotePostApplyFailure("Apply completed, but Motif could not close the project cleanly.", exception);
                }
                CostTally.RecordStage("projection-build", Stopwatch.GetTimestamp() - projectionStarted);
                projection = projection with
                {
                    BeforeEvidence = beforeEvidence,
                    WaivedLosses = gateWaiver?.Losses.Select(loss => loss.Word).ToArray(),
                    DeclaredSets = AutonomousTrialGate.EchoOf(gateWaiver),
                    RestorePoint = restorePointReport,
                };
                if (postApplyNotes.Count > 0)
                    projection = projection with { ResultNote = projection.ResultNote + " " +
                        string.Join(" ", postApplyNotes) };
                return CommandOutcome<ApplyProjection>.Success(projection);
            }
            finally
            {
                restorePoint?.Discard();
                if (cache is { IsDisposed: false })
                {
                    if (!receiptRecorded) cache.Dispose();
                    else
                    {
                        try { cache.Dispose(); }
                        catch (Exception exception)
                        {
                            ProjectDiagnosticLog.Append(project.FullFwDataPath,
                                $"Apply of Proposal {proposalId} recorded its receipt, but closing the project failed.",
                                exception);
                        }
                    }
                }
            }
        }
        catch (ProjectStartupBusyException failure)
        {
            return CommandOutcome<ApplyProjection>.Refused(failure.ToRefusal(proposalId));
        }
        catch (LcmFileLockedException)
        {
            // A held project is retryable once it is let go, which is what Busy tells a caller.
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "apply.project-in-use", FailureReason.Busy,
                ProjectStoreCommand.ProjectInUseMessage(project.FullFwDataPath, "apply"),
                ProposalCommands.Fact(("proposalId", proposalId))));
        }
        catch (NeedsReconciliationException ex)
        {
            // Distinct from the rollback wording below: the mutation may already be durable.
            var message = ex.Message;
            try { ProjectReconciliationMarker.Mark(project.FullFwDataPath, ex.Boundary, ProposalCommands.NormalizeId(proposalId)); }
            catch (Exception markerFailure) when (markerFailure is IOException or UnauthorizedAccessException)
            {
                message += " Motif could not save a warning beside the project: " + markerFailure.Message;
            }
            var (cause, causeCode) = DescribeCause(ex.InnerException);
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "apply.reconciliation-needed", ProposalCommands.ReasonFor(ex), message,
                ProposalCommands.Fact(("proposalId", proposalId), ("boundary", ex.Boundary.ToString()), ("cause", cause),
                    ("causeSqliteCode", causeCode))));
        }
        catch (ApplySaveNotLandedException ex)
        {
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                RefusalCodes.ApplyNotSaved, FailureReason.Refused, ex.Message, ProposalCommands.Fact(("proposalId", proposalId))));
        }
        catch (AppliedContentMismatchException ex)
        {
            return CommandOutcome<ApplyProjection>.Refused(AppliedContentMismatchRefusal(project, proposalId, ex));
        }
        catch (ProposalRefusalException ex)
        {
            // Thrown before the unit of work opens, or by the after-state check inside it, which rolls it back.
            return CommandOutcome<ApplyProjection>.Refused(ProposalRefusals.ToRefusal(ex, ("proposalId", proposalId)));
        }
        catch (ArgumentException ex)
        {
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "proposal.invalid-id", FailureReason.InvalidArgument, ex.Message,
                ProposalCommands.Fact(("proposalId", proposalId))));
        }
        catch (KeyNotFoundException ex)
        {
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "proposal.not-found", FailureReason.NotFound, ex.Message,
                ProposalCommands.Fact(("proposalId", proposalId))));
        }
        catch (Exception ex) when (ex is not (ProjectWritingSystemsUnavailableException or ObjectDisposedException))
        {
            // A failed apply rolled back, not Undo: derived caches may be stale (ADR 0017) -- see the remarks above.
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "apply.drift", FailureReason.StoreInconsistent,
                ex.Message +
                " [This LcmCache is no longer trustworthy: a failed apply rolls back, which does not " +
                "refresh LibLCM's derived caches. Discard it and reload the project.]",
                ProposalCommands.Fact(("proposalId", proposalId))));
        }
    }

    private static bool ShouldFailReceiptWriteForTest(string fwDataPath) =>
        IsTestTarget(TestPoints.FailReceiptWriteFor, fwDataPath);

    private static bool ShouldFailCacheDisposeForTest(string fwDataPath) =>
        IsTestTarget(TestPoints.FailCacheDisposeFor, fwDataPath);

    private static bool ShouldFailAfterReceiptForTest(string fwDataPath) =>
        IsTestTarget(TestPoints.FailAfterReceiptFor, fwDataPath);

    // Per async flow, so a parallel test's fault cannot replace it.
    internal static readonly AsyncLocal<string?> DisposedInApplyForTest = new();

    private static bool IsTestTarget(TestHook<string> hook, string fwDataPath) =>
        hook.Value is { } requestedPath && IsSamePath(requestedPath, fwDataPath);

    private static bool IsSamePath(string requestedPath, string fwDataPath) =>
        string.Equals(MachineScope.FullPath(requestedPath), MachineScope.FullPath(fwDataPath), HostPaths.Comparison);

}
