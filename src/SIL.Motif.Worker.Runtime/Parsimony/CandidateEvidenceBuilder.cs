using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Worker.Parsimony;

/// <summary>Builds paired Parsimony evidence from the exact source and candidate states of one Dry Run.</summary>
public sealed class ParsimonyCandidateEvidenceBuilder
{
    public const string JobKind = "parsimony-candidate";

    private readonly MotifDatabase _database;
    private readonly string _projectKey;
    private readonly ProjectLocator _project;
    private readonly RunnerOptions _options;
    private readonly IPanGlossInvoker _invoker;
    private readonly ProjectLaneRegistry _lanes;
    private readonly EvidenceArtifactPublisher _publisher;
    private readonly EvidenceBundlePipeline _pipeline;
    private readonly EvidenceArtifactRepository _artifacts;
    private readonly EvidenceRetentionCleaner _retention;
    private readonly FwDataProjectLoader _loader = new();

    public ParsimonyCandidateEvidenceBuilder(MotifDatabase database, string projectKey, ProjectLocator project,
        RunnerOptions options, IPanGlossInvoker invoker, ProjectLaneRegistry lanes,
        Action<string>? factsIntegrityCheck = null)
        : this(database, projectKey, project, options, invoker, lanes,
            EvidenceBundleChecks.Create(factsIntegrityCheck), FileDigestCache.Shared)
    {
    }

    internal ParsimonyCandidateEvidenceBuilder(MotifDatabase database, string projectKey, ProjectLocator project,
        RunnerOptions options, IPanGlossInvoker invoker, ProjectLaneRegistry lanes, EvidenceBundleChecks checks,
        FileDigestCache digests)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _projectKey = string.IsNullOrWhiteSpace(projectKey)
            ? throw new ArgumentException("A project key is required.", nameof(projectKey)) : projectKey;
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
        _lanes = lanes ?? throw new ArgumentNullException(nameof(lanes));
        _publisher = new EvidenceArtifactPublisher(options.Root, _projectKey);
        _artifacts = new EvidenceArtifactRepository(database);
        _pipeline = new EvidenceBundlePipeline(_publisher, _artifacts, options, _projectKey, checks, digests)
        {
            LexemeFold = ProjectFoldRules.Read(project),
        };
        _retention = new EvidenceRetentionCleaner(_artifacts, WorkspaceOwnership.Bootstrap(options.Root));
    }

    /// <summary>Runs the two sides one after the other; only tests set it.</summary>
    internal bool RunSidesInSequence { get; set; }

    /// <summary>Reconstructs a completed Dry Run on a private copy and stores paired evidence and Reports.</summary>
    public async Task<JobOutcome?> RunAsync(ClaimedJob claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        OperationRegistryBootstrap.Initialize();
        if (claim.Job.Status != JobStatus.Running || claim.Job.Kind != JobKind || claim.Job.ProjectKey != _projectKey ||
            ProjectWorkspaceKey.Compute(_project) != _projectKey)
            throw new InvalidOperationException("The job does not address this project's candidate Parsimony evidence.");

        ParsimonyCandidateJobInput input;
        ParsimonyCandidateSource candidateSource;
        DryRunJobInput dryRunInput;
        DryRunSourceBinding source;
        try
        {
            input = ParsimonyCandidateJobInput.Parse(claim.Job.InputJson);
            var read = ParsimonyCandidateSource.Read(_database, input.DryRunJobId);
            if (read is null)
                return Failure(JobFailureCategory.Semantic,
                    "Candidate evidence requires the completed Dry Run or Trial with its published effects.");
            candidateSource = read;
            dryRunInput = candidateSource.DryRunInput;
            source = candidateSource.Source;
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException or IOException or JsonException)
        {
            return Failure(JobFailureCategory.Semantic,
                "The Dry Run lacks sufficient frozen source or Proposal evidence. Rerun its Dry Run. " + exception.Message);
        }
        var dryRun = candidateSource.Job;

        var admission = ParsimonyAdmission.Check(input.MeasureId, input.ScopeBinding?.Kind, input.AssessmentIds);
        if (admission is not null) return Failure(JobFailureCategory.Semantic, admission.Message);
        if (_options.ParserPath is null || !File.Exists(_options.ParserPath))
            return Failure(JobFailureCategory.Infrastructure,
                "The configured PanGloss executable is unavailable for grammar facts.");

        var claimToken = claim.Job.ClaimToken;
        if (string.IsNullOrWhiteSpace(claimToken))
            return Failure(JobFailureCategory.Infrastructure, "The candidate Parsimony job has no active writer claim.");
        var measureIds = input.RunMeasureIds;

        var beforeBundleId = "parsimony-bundle-" + Guid.NewGuid().ToString("N");
        var afterBundleId = "parsimony-bundle-" + Guid.NewGuid().ToString("N");
        var beforeWorking = _publisher.WorkingDirectory(beforeBundleId);
        var afterWorking = _publisher.WorkingDirectory(afterBundleId);
        _artifacts.RegisterBuildClaim(new ParsimonyBuildClaim(beforeBundleId, _projectKey, claim.JobId,
            claimToken, source.RootDirectory, beforeWorking));
        _artifacts.RegisterBuildClaim(new ParsimonyBuildClaim(afterBundleId, _projectKey, claim.JobId,
            claimToken, source.RootDirectory, afterWorking));
        string? beforeStaging = null;
        string? afterStaging = null;
        string? beforeFinal = null;
        string? afterFinal = null;
        Task<BaselineSide>? baselineSide = null;
        // A candidate-side failure cancels the baseline side instead of waiting out its PanGloss pass.
        using var sides = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var assessmentIds = input.AssessmentIds ?? [];
            var assessmentSource = ParserAssessmentMaterial.ReadSourceArtifact(_database, assessmentIds, cancellationToken);
            var parserBefore = _pipeline.ParserIdentity();
            if (parserBefore is null)
                return Failure(JobFailureCategory.Infrastructure,
                    "The configured PanGloss executable is unavailable for grammar facts.");
            var parserIdentity = EvidenceBundlePipeline.RemoveDigestPrefix(parserBefore);
            _publisher.CreateWorkingDirectory(beforeBundleId);
            _publisher.CreateWorkingDirectory(afterBundleId);
            var timer = new ParsimonyStageTimer();
            var prepared = await timer.TimeAsync("states", null, () => PrepareProjectStatesAsync(dryRunInput,
                candidateSource.PublishedDryRunJson, source, Path.Combine(afterWorking, "project-copies"),
                input.ScopeBinding!, assessmentSource, cancellationToken)).ConfigureAwait(false);
            var stages = new ParsimonyStages(claim.PublishStageProgress, 4);
            var reused = input.RetirementExpectationTranslation is null
                ? timer.Time("baseline-reuse", "baseline", () => TryReuseBaselineSide(claim, claimToken, source.Token,
                    input.ScopeBinding!, measureIds, stages, cancellationToken))
                : null;
            var baselineTokenJson = EvidenceBundlePipeline.TokenJson(source.Token);
            // PanGloss runs one job at a time, so the baseline Report render overlaps the candidate's PanGloss calls.
            if (reused is null)
                baselineSide = BuildBaselineSideAsync(prepared, source, baselineTokenJson, parserIdentity,
                    beforeBundleId, beforeWorking, measureIds, input, claim, stages, timer,
                    (staging, final) => (beforeStaging, beforeFinal) = (staging, final), sides.Token);
            // Tests run the sides one after the other to prove both orders write the same Reports.
            if (RunSidesInSequence && baselineSide is not null) await baselineSide.ConfigureAwait(false);
            var candidateFacts = await BuildFactsAsync(prepared.CandidateProjectPath, source.Token, true,
                prepared.DryRun.EffectDigest, Path.Combine(afterWorking, "facts"), claim, stages, "candidate",
                timer, cancellationToken).ConfigureAwait(false);

            QuerySnapshotStore.Stored? querySnapshot = null;
            if (dryRun.Kind == TrialJobHandler.TrialKind)
            {
                string? ws;
                try { ws = QueryFactsReader.DefaultWritingSystem(candidateFacts.Path); }
                catch (InvalidDataException) { ws = null; }
                if (ws is not null)
                {
                    var rows = timer.Time("query-rows", "candidate", () => QueryFactsReader.Read(candidateFacts.Path, ws));
                    var baseline = new BaselineRepository(_database).GetCurrentPublished(_projectKey);
                    querySnapshot = new QuerySnapshotStore.Stored(dryRun.JobId, candidateFacts.ModelFingerprint,
                        afterBundleId, ws, rows, baseline?.Token == source.Token ? baseline.SourceLastWriteUtc.UtcTicks : 0);
                }
            }

            var judgmentDigest = CombineJudgmentDigests(prepared.BaselineJudgments, prepared.CandidateJudgments);
            var candidateIdentity = ComputeCandidateIdentity(dryRunInput.Proposal, prepared.Prerequisites,
                source.Token, prepared.DryRun.EffectDigest, AnchorDigest(prepared.PublishedAnchor),
                source.SourceSha256, prepared.CandidateSourceSha256, candidateFacts.ModelFingerprint,
                parserIdentity, candidateFacts.SchemaVersion, EvidenceSchema.Version, input.ScopeBinding!,
                judgmentDigest, input.RetirementExpectationTranslation?.MappingDigest,
                measureIds.Count > 1 ? measureIds : null);
            ParserOverlayProjection parserOverlay;
            IReadOnlyList<ReportableAssessment> reportableAssessments;
            try
            {
                var assessmentSources = ParserAssessmentMaterial.Read(_database, assessmentIds, source.Token,
                    prepared.CandidateSourceSha256, parserIdentity, out reportableAssessments,
                    dryRunInput.Proposal.ProposalId, dryRunInput.Proposal.IntentDigest);
                parserOverlay = AssessmentEvidenceProjector.Build(assessmentSources,
                    prepared.CandidateEvidence.Wordforms, prepared.CandidateSourceSha256, parserIdentity,
                    dryRunInput.Proposal.ProposalId, dryRunInput.Proposal.IntentDigest,
                    prepared.CandidateEvidence.ReviewedNegatives, cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or ArgumentException)
            {
                return Failure(JobFailureCategory.Semantic, exception.Message);
            }
            var candidateEvidenceProjection = EvidenceBundlePipeline.WithParserOverlay(prepared.CandidateEvidence, parserOverlay);
            var afterEvidencePath = Path.Combine(afterWorking, "evidence.sqlite");
            var afterEvidence = timer.Time("evidence", "candidate", () => EvidenceWriter.Write(afterEvidencePath,
                candidateEvidenceProjection, baselineTokenJson, source.Token.BundleDigest,
                candidateFacts.ModelFingerprint, "candidate", candidateIdentity));

            var afterMaterial = EvidenceBundlePipeline.MaterialKey(EvidenceBundlePipeline.ComparisonOrigin,
                "candidate", source.Token, candidateFacts.ModelFingerprint, parserIdentity,
                candidateFacts.SchemaVersion, afterEvidence.SchemaVersion, input.ScopeBinding!, [],
                candidateIdentity);
            PreparedEvidenceBundle after = timer.Time("report", "candidate", () => PrepareReport(afterBundleId,
                afterMaterial, source, candidateFacts, afterEvidence, afterEvidencePath, input.ScopeBinding!,
                measureIds, "candidate", candidateIdentity, assessmentIds, reportableAssessments,
                input.RetirementExpectationTranslation,
                (staging, final) => (afterStaging, afterFinal) = (staging, final), cancellationToken));
            PreparedEvidenceBundle? before = null;
            if (baselineSide is not null)
            {
                var built = await baselineSide.ConfigureAwait(false);
                before = built.Bundle;
                if (built.Facts.SchemaVersion != candidateFacts.SchemaVersion ||
                    _pipeline.ParserIdentity(fresh: true) != parserBefore)
                    return Failure(JobFailureCategory.Semantic,
                        "PanGloss changed during the comparison; rerun the candidate evidence job.");
            }
            timer.Time("publish", null, () =>
            {
                if (before is not null)
                {
                    beforeFinal = _publisher.Publish(before.StagingDirectory, before.Bundle.BundleId);
                    beforeStaging = null;
                }
                afterFinal = _publisher.Publish(after.StagingDirectory, after.Bundle.BundleId);
                afterStaging = null;

                if (before is not null)
                {
                    _artifacts.Publish(before.Bundle, before.Report, cancellationToken,
                        () => _publisher.BeforeStoreCommit(before.FinalDirectory),
                        () => _publisher.AfterStoreCommit(before.FinalDirectory),
                        requireCurrentBaseline: false, setCurrentBaseline: false, moreReports: before.MoreReports,
                        frozenViews: before.FrozenViews);
                    beforeFinal = null;
                }
                _artifacts.Publish(after.Bundle, after.Report, cancellationToken,
                    () => _publisher.BeforeStoreCommit(after.FinalDirectory),
                    () => _publisher.AfterStoreCommit(after.FinalDirectory), moreReports: after.MoreReports,
                    frozenViews: after.FrozenViews, querySnapshot: querySnapshot);
                afterFinal = null;
            });
            _ = _retention.Clean(_projectKey);

            var beforeResponse = before?.Response ?? reused!.Responses[0];
            var binding = new ParsimonyCandidateBinding(candidateIdentity, source.Token, dryRun.JobId,
                dryRunInput.Proposal.ProposalId, dryRunInput.Proposal.IntentDigest,
                dryRunInput.Proposal.ContentSha256, prepared.Prerequisites.Select(item =>
                    new ParsimonyPrerequisiteBinding(item.ProposalId, item.IntentDigest, item.ContentSha256)).ToArray(),
                prepared.DryRun.EffectDigest, AnchorDigest(prepared.PublishedAnchor), source.SourceSha256,
                prepared.CandidateSourceSha256, judgmentDigest);
            var response = new ParsimonyCandidateEvidenceResponse(1, input.MeasureId, binding,
                beforeResponse, after.Response, CompareFindings(beforeResponse, after.Response),
                CompareApprovedAnalyses(ApprovedTuples(prepared.BaselineEvidence),
                    ApprovedTuples(prepared.CandidateEvidence)),
                MoreMeasureResults(measureIds, before, reused, after), timer.Snapshot());
            return new JobOutcome(JobStatus.Completed, ResultJson: JsonSerializer.Serialize(response,
                MotifJson.CreateOptions()));
        }
        catch (OperationCanceledException)
        {
            return new JobOutcome(JobStatus.Cancelled, JobFailureCategory.Cancellation);
        }
        catch (PanGlossInvocationException exception)
        {
            return exception.Category == JobFailureCategory.Cancellation
                ? new JobOutcome(JobStatus.Cancelled, JobFailureCategory.Cancellation)
                : Failure(exception.Category, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or
                                          InvalidOperationException or JsonException or UnauthorizedAccessException)
        {
            return Failure(JobFailureCategory.Semantic, exception.Message);
        }
        finally
        {
            // The baseline side may still be writing into its working directory.
            if (baselineSide is not null)
            {
                sides.Cancel();
                await baselineSide.ContinueWith(side => _ = side.Exception, CancellationToken.None, TaskContinuationOptions.None,
                    TaskScheduler.Default).ConfigureAwait(false);
            }
            DiscardAttempt(beforeBundleId, beforeWorking, beforeStaging, beforeFinal);
            DiscardAttempt(afterBundleId, afterWorking, afterStaging, afterFinal);
        }
    }

    private static IReadOnlyList<ParsimonyCandidateMeasureResult>? MoreMeasureResults(
        IReadOnlyList<string> measureIds, PreparedEvidenceBundle? before, ReusedBeforeSide? reused,
        PreparedEvidenceBundle after)
    {
        if (measureIds.Count < 2) return null;
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        ParsimonyReportResponse Read(ReportRecord record) =>
            JsonSerializer.Deserialize<ParsimonyReportResponse>(record.ReportJson, web)
            ?? throw new InvalidDataException("A stored group Report is empty.");
        var afterMore = (after.MoreReports ?? []).Select(Read).ToArray();
        var beforeMore = reused is not null ? reused.Responses.Skip(1).ToArray()
            : (before!.MoreReports ?? []).Select(Read).ToArray();
        if (afterMore.Length != measureIds.Count - 1 || beforeMore.Length != afterMore.Length)
            throw new InvalidDataException("The group run did not produce one Report per measure on both sides.");
        return [.. measureIds.Skip(1).Select((id, index) => new ParsimonyCandidateMeasureResult(id,
            beforeMore[index], afterMore[index], CompareFindings(beforeMore[index], afterMore[index])))];
    }

    internal static string ComputeCandidateIdentity(FrozenProposalRevision proposal,
        IReadOnlyList<FrozenProposalRevision> prerequisites, BaselineToken baselineToken,
        string dryRunEffectDigest, string dryRunAnchorDigest, string baselineSourceSha256,
        string candidateSourceSha256, string modelFingerprint, string parserIdentity, int factsSchemaVersion,
        int evidenceSchemaVersion, ParsimonyScopeBinding scopeBinding, string humanJudgmentDigest,
        string? retirementExpectationMappingDigest = null, IReadOnlyList<string>? groupMeasureIds = null)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(prerequisites);
        ArgumentNullException.ThrowIfNull(baselineToken);
        ArgumentNullException.ThrowIfNull(scopeBinding);
        proposal.Validate();
        foreach (var prerequisite in prerequisites) prerequisite.Validate();
        var material = JsonSerializer.Serialize(new
        {
            format = "motif-parsimony-candidate-material",
            version = 1,
            baselineToken,
            proposal,
            prerequisites,
            dryRunEffectDigest,
            dryRunAnchorDigest,
            baselineSourceSha256,
            candidateSourceSha256,
            modelFingerprint,
            parserIdentity,
            factsSchemaVersion,
            evidenceSchemaVersion,
            scopeBinding,
            humanJudgmentDigest,
            retirementExpectationMappingDigest,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (groupMeasureIds is not null) material += "|measures:" + string.Join(',', groupMeasureIds);
        return Hash(material);
    }

    internal static BoundDryRunAnchor VerifyReconstructedDryRun(string publishedDryRunJson, DryRunModel reconstructed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publishedDryRunJson);
        ArgumentNullException.ThrowIfNull(reconstructed);
        using var published = JsonDocument.Parse(publishedDryRunJson);
        var root = published.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !StringComparer.Ordinal.Equals(root.GetProperty("intentDigest").GetString(), reconstructed.IntentDigest) ||
            !StringComparer.Ordinal.Equals(root.GetProperty("effectDigest").GetString(), reconstructed.EffectDigest))
            throw new InvalidDataException("The candidate copy did not reproduce the published Dry Run effects.");
        var publishedAnchor = JsonSerializer.Deserialize<BoundDryRunAnchor>(root.GetProperty("anchor").GetRawText(),
            MotifJson.CreateOptions()) ?? throw new InvalidDataException("The published Dry Run has no anchor.");
        if (publishedAnchor.IntentDigest != reconstructed.Anchor.IntentDigest ||
            publishedAnchor.FootprintDigest != reconstructed.Anchor.FootprintDigest ||
            publishedAnchor.EffectDigest != reconstructed.Anchor.EffectDigest ||
            publishedAnchor.RunnerVersion != reconstructed.Anchor.RunnerVersion ||
            publishedAnchor.LibLcmVersion != reconstructed.Anchor.LibLcmVersion ||
            publishedAnchor.ProjectionVersion != reconstructed.Anchor.ProjectionVersion)
            throw new InvalidDataException("The candidate copy did not reproduce the published Dry Run anchor.");
        return publishedAnchor;
    }

    internal static ParsimonyApprovedAnalysisPreservation CompareApprovedAnalyses(
        IReadOnlyList<ParsimonyApprovedAnalysisTuple> baseline,
        IReadOnlyList<ParsimonyApprovedAnalysisTuple> candidate)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);
        var candidateSet = candidate.ToHashSet();
        var unmatched = baseline.Where(tuple => !candidateSet.Contains(tuple))
            .OrderBy(tuple => tuple.WordformGuid, StringComparer.Ordinal)
            .ThenBy(tuple => tuple.AnalysisGuid, StringComparer.Ordinal)
            .ThenBy(tuple => tuple.ContentSha256, StringComparer.Ordinal).ToArray();
        return new ParsimonyApprovedAnalysisPreservation(
            unmatched.Length == 0 ? "preserved" : "inconclusive", baseline.Count,
            baseline.Count - unmatched.Length, unmatched);
    }

    private async Task<CandidateProjectStates> PrepareProjectStatesAsync(
        DryRunJobInput input, string publishedDryRunJson, DryRunSourceBinding source, string copyRoot,
        ParsimonyScopeBinding scope, ParserAssessmentSourceArtifact? assessmentSource,
        CancellationToken cancellationToken)
    {
        CandidateProjectStates? result = null;
        var lane = _lanes.GetOrCreate(_projectKey);
        await lane.EnqueueAsync(ProjectWorkItem.CandidateExport(async (_, laneToken) =>
        {
            var scratchFactory = new ScratchCacheFactory(_loader);
            var baselineCache = scratchFactory.CreateFromFileCopy(source.FwDataPath,
                Path.Combine(copyRoot, "baseline"));
            try
            {
                var baselinePath = MachineScope.FullPath(baselineCache.ProjectId.Path);
                var baselineWords = TextWordsProjectionBuilder.Build(baselineCache, laneToken);
                var baselineEvidence = EvidenceProjectionBuilder.Build(baselineCache, baselineWords, scope, laneToken);
                var baselineJudgments = HumanJudgmentReader.Read(baselineCache);
                var candidateCache = scratchFactory.CreateFromFileCopy(source.FwDataPath,
                    Path.Combine(copyRoot, "candidate"));
                using var scratch = DryRunScratch.Adopt(candidateCache, "candidate Parsimony file copy");
                var applied = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                var plan = input.BuildExecutionPlan(applied);
                var dryRun = ProposalDryRunner.Run(scratch, plan);
                var publishedAnchor = VerifyReconstructedDryRun(publishedDryRunJson, dryRun);
                var orderedPrerequisites = plan.Prerequisites.Select(item => input.Prerequisites.Single(frozen =>
                    frozen.ProposalId == item.ProposalId.Value)).ToArray();
                var candidate = scratch.PeekCache();
                var candidateWords = TextWordsProjectionBuilder.Build(candidate, laneToken);
                var reconstructedEvidence = EvidenceProjectionBuilder.Build(candidate, candidateWords, scope, laneToken);
                var candidateJudgments = HumanJudgmentReader.Read(candidate);
                ParsimonyEvidenceProjection candidateEvidence;
                string candidatePath;
                string candidateSourceSha256;
                if (assessmentSource is null)
                {
                    candidateEvidence = reconstructedEvidence;
                    _loader.Save(candidate);
                    candidatePath = MachineScope.FullPath(candidate.ProjectId.Path);
                    candidateSourceSha256 = SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestSource(candidatePath);
                }
                else
                {
                    var copiedPath = Path.Combine(copyRoot, "assessed-source.fwdata");
                    PrivateProjectCopy copiedSource;
                    Directory.CreateDirectory(copyRoot);
                    using (AssessmentRunLock.AcquireForFile(assessmentSource.SourcePath, laneToken))
                    {
                        AssessmentSourceArtifactStore.Verify(assessmentSource.SourcePath,
                            assessmentSource.SourceBytesSha256);
                        copiedSource = AssessmentSourceFolders.Copy(assessmentSource.SourcePath, copiedPath);
                        AssessmentSourceArtifactStore.Verify(copiedPath, assessmentSource.SourceBytesSha256);
                    }
                    using var assessedCandidate = _loader.LoadScratchCache(copiedSource);
                    var assessedWords = TextWordsProjectionBuilder.Build(assessedCandidate, laneToken);
                    candidateEvidence = EvidenceProjectionBuilder.Build(assessedCandidate, assessedWords, scope,
                        laneToken);
                    if (ProjectionDigest(reconstructedEvidence) != ProjectionDigest(candidateEvidence))
                        throw new InvalidDataException(
                            "The retained Trial source does not reproduce the candidate state in the Dry Run.");
                    candidateJudgments = HumanJudgmentReader.Read(assessedCandidate);
                    candidatePath = copiedPath;
                    candidateSourceSha256 = assessmentSource.SourceBytesSha256;
                }
                result = new CandidateProjectStates(baselinePath, candidatePath, dryRun,
                    baselineEvidence, candidateEvidence, baselineJudgments, candidateJudgments,
                    candidateSourceSha256, orderedPrerequisites, publishedAnchor);
            }
            finally
            {
                baselineCache.Dispose();
            }
        }), cancellationToken).ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("The project lane produced no candidate state.");
    }

    // Reuses the stored Baseline bundle for the before side; null means build both sides.
    private ReusedBeforeSide? TryReuseBaselineSide(ClaimedJob claim, string claimToken, BaselineToken token,
        ParsimonyScopeBinding scope, IReadOnlyList<string> measureIds, ParsimonyStages stages,
        CancellationToken cancellationToken)
    {
        var current = new BaselineRepository(_database).GetCurrentEvidence(_projectKey);
        if (current is null || current.Baseline.Token != token) return null;
        var reused = _pipeline.TryReuseBaseline(_database, claim, claimToken, current, scope, measureIds, [], stages,
            cancellationToken, reuseComparisonBefore: true);
        if (reused is null) return null;
        var bundle = _artifacts.Get(reused.BundleId);
        if (bundle is null) return null;
        // A fresh candidate before side carries no disposition projection, so a reused Baseline Report drops it too.
        var responses = reused.Reports.Select(report => (JsonSerializer.Deserialize<ParsimonyReportResponse>(
            report.ReportJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("The reused Baseline Report is empty.")) with
        {
            DispositionProjection = null,
        }).ToArray();
        return new ReusedBeforeSide(bundle, responses);
    }

    // Facts, evidence and Report of the Baseline's own side; a fresh candidate before side carries no disposition.
    private async Task<BaselineSide> BuildBaselineSideAsync(CandidateProjectStates prepared, DryRunSourceBinding source,
        string baselineTokenJson, string parserIdentity, string bundleId, string working,
        IReadOnlyList<string> measureIds, ParsimonyCandidateJobInput input, ClaimedJob claim, ParsimonyStages stages,
        ParsimonyStageTimer timer, Action<string, string> located, CancellationToken cancellationToken)
    {
        var facts = await BuildFactsAsync(prepared.BaselineProjectPath, source.Token, false, null,
            Path.Combine(working, "facts"), claim, stages, "baseline", timer, cancellationToken)
            .ConfigureAwait(false);
        var evidencePath = Path.Combine(working, "evidence.sqlite");
        var evidence = timer.Time("evidence", "baseline", () => EvidenceWriter.Write(evidencePath,
            prepared.BaselineEvidence, baselineTokenJson, source.Token.BundleDigest, facts.ModelFingerprint));
        var material = EvidenceBundlePipeline.MaterialKey(EvidenceBundlePipeline.ComparisonOrigin, "baseline",
            source.Token, facts.ModelFingerprint, parserIdentity, facts.SchemaVersion, evidence.SchemaVersion,
            input.ScopeBinding!, [], null);
        var bundle = timer.Time("report", "baseline", () => PrepareReport(bundleId, material, source, facts, evidence,
            evidencePath, input.ScopeBinding!, measureIds, "baseline", null, [], [],
            input.RetirementExpectationTranslation, located, cancellationToken));
        return new BaselineSide(facts, bundle);
    }

    private async Task<FactsResult> BuildFactsAsync(string projectPath, BaselineToken token, bool candidate,
        string? dryRunEffectDigest, string outputDirectory, ClaimedJob claim, ParsimonyStages stages,
        string inputName, ParsimonyStageTimer timer, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(outputDirectory);
        using var snapshot = RamScratch.ForSnapshot(projectPath, Path.Combine(outputDirectory, "grammar-snapshot.json"));
        var snapshotPath = snapshot.FilePath;
        var contextJson = JsonSerializer.Serialize(new
        {
            schema = PanGlossInterfaceVersions.FactsContextSchemaId,
            schemaVersion = PanGlossInterfaceVersions.FactsContextVersion,
            baselineToken = token,
            inputKind = candidate ? "proposal-dry-run" : "baseline",
            dryRunDigest = candidate ? dryRunEffectDigest : null,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var factsPhase = stages.Enter("facts", inputName);
        var factsWait = claim.ObserveParserWait(factsPhase);
        var outcome = await timer.TimeAsync("facts", inputName, () => _invoker.RunAsync(
            new PanGlossRequest.GrammarHealth(projectPath, Path.GetFileNameWithoutExtension(projectPath),
                Contract.Requests.StoredAnalysisComparison.Off)
            {
                SnapshotPath = snapshotPath, FactsContextJson = contextJson, FactsLight = true,
                OnAdmissionWait = factsWait.Observe,
            },
            "parsimony-candidate-facts", cancellationToken)).ConfigureAwait(false);
        if (outcome is not PanGlossOutcome.Completed completed || completed.Facts is null)
            throw new PanGlossInvocationException(CategoryOf(outcome), outcome.Message);
        using var lease = completed.FactsArtifactLease;
        var destination = Path.Combine(outputDirectory, "grammar-facts.sqlite");
        // The lease deletes its output on release, so the file moves out and is discarded after the render.
        timer.Time("adopt", inputName, () => File.Move(completed.Facts.Path, destination));
        return new FactsResult(destination, completed.Facts.ModelFingerprint, completed.Facts.SchemaVersion,
            StripDigest(completed.Facts.OutputSha256));
    }

    private PreparedEvidenceBundle PrepareReport(string bundleId, string materialKey,
        DryRunSourceBinding source, FactsResult facts, ParsimonyArtifactDigest evidenceDigest,
        string evidencePath, ParsimonyScopeBinding scope, IReadOnlyList<string> measureIds, string inputKind,
        string? candidateIdentity, IReadOnlyList<string> assessmentIds, IReadOnlyList<ReportableAssessment> assessments,
        SIL.Motif.Contract.Retirement.RetirementExpectationTranslation? retirementTranslation,
        Action<string, string> located, CancellationToken cancellation) =>
        _pipeline.Prepare(new EvidenceBundleBuild(bundleId, source.Token, inputKind, candidateIdentity, materialKey,
            facts.Path, facts.Sha256, facts.SchemaVersion, facts.ModelFingerprint, evidencePath, evidenceDigest,
            scope, measureIds[0], assessmentIds, assessments, retirementTranslation, source.RootDirectory,
            IncludeDispositionProjection: false, MoreMeasureIds: [.. measureIds.Skip(1)]), located,
            cancellation: cancellation);

    private static IReadOnlyList<ParsimonyCandidateFindingChange> CompareFindings(
        ParsimonyReportResponse before, ParsimonyReportResponse after)
    {
        var old = before.Findings.ToDictionary(item => item.FindingId, StringComparer.Ordinal);
        var current = after.Findings.ToDictionary(item => item.FindingId, StringComparer.Ordinal);
        var changes = new List<ParsimonyCandidateFindingChange>();
        foreach (var id in old.Keys.Union(current.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            old.TryGetValue(id, out var previous);
            current.TryGetValue(id, out var next);
            var kind = previous is null ? "added" : next is null ? "removed" :
                previous.EvidenceDigest == next.EvidenceDigest ? "unchanged" : "evidence-changed";
            changes.Add(new ParsimonyCandidateFindingChange(id, kind, previous, next));
        }
        return changes;
    }

    private static IReadOnlyList<ParsimonyApprovedAnalysisTuple> ApprovedTuples(
        ParsimonyEvidenceProjection projection) => projection.Wordforms
        .SelectMany(wordform => wordform.Analyses.Where(analysis => analysis.Opinion == "approved")
            .Select(analysis => new ParsimonyApprovedAnalysisTuple(GuidText(wordform.Guid),
                GuidText(analysis.Guid), analysis.ContentSha256)))
        .OrderBy(tuple => tuple.WordformGuid, StringComparer.Ordinal)
        .ThenBy(tuple => tuple.AnalysisGuid, StringComparer.Ordinal)
        .ThenBy(tuple => tuple.ContentSha256, StringComparer.Ordinal).ToArray();

    private static string CombineJudgmentDigests(HumanJudgmentProjectSnapshot baseline,
        HumanJudgmentProjectSnapshot candidate) => Hash(JsonSerializer.Serialize(new
    {
        baselineProjectId = baseline.ProjectId,
        baselineLogicalDigest = baseline.LogicalDigest,
        candidateProjectId = candidate.ProjectId,
        candidateLogicalDigest = candidate.LogicalDigest,
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static string AnchorDigest(BoundDryRunAnchor anchor) => Hash(JsonSerializer.Serialize(anchor,
        MotifJson.CreateOptions()));

    private void DiscardAttempt(string bundleId, string working, string? staging, string? final)
    {
        if (_artifacts.Get(bundleId) is null)
        {
            _publisher.Discard(staging);
            _publisher.Discard(final);
            _artifacts.RemoveBuildClaim(bundleId);
        }
        _publisher.Discard(working);
    }

    private static string ProjectionDigest(ParsimonyEvidenceProjection projection) =>
        Hash(CanonicalJson.Canonicalize(JsonSerializer.Serialize(projection, MotifJson.CreateOptions())));

    private static string GuidText(Guid value) => value.ToString("D").ToLowerInvariant();

    private static string StripDigest(string digest) => digest.StartsWith("sha256:", StringComparison.Ordinal)
        ? digest[7..] : digest;

    private static string Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));

    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private static JobFailureCategory CategoryOf(PanGlossOutcome outcome) => outcome switch
    {
        PanGlossOutcome.Refused refused => refused.FailureCategory,
        PanGlossOutcome.MemoryLimit => JobFailureCategory.OutOfMemory,
        PanGlossOutcome.Cancelled => JobFailureCategory.Cancellation,
        _ => JobFailureCategory.Infrastructure,
    };

    private static JobOutcome Failure(JobFailureCategory category, string detail) =>
        new(JobStatus.Failed, category, JsonSerializer.Serialize(new { detail }));

    private sealed record CandidateProjectStates(string BaselineProjectPath, string CandidateProjectPath,
        DryRunModel DryRun, ParsimonyEvidenceProjection BaselineEvidence,
        ParsimonyEvidenceProjection CandidateEvidence, HumanJudgmentProjectSnapshot BaselineJudgments,
        HumanJudgmentProjectSnapshot CandidateJudgments, string CandidateSourceSha256,
        IReadOnlyList<FrozenProposalRevision> Prerequisites, BoundDryRunAnchor PublishedAnchor);

    private sealed record ReusedBeforeSide(ParsimonyBundleRecord Bundle, IReadOnlyList<ParsimonyReportResponse> Responses);

    private sealed record BaselineSide(FactsResult Facts, PreparedEvidenceBundle Bundle);

    private sealed record FactsResult(string Path, string ModelFingerprint, int SchemaVersion, string Sha256);

    private sealed class PanGlossInvocationException(JobFailureCategory category, string message) : Exception(message)
    {
        public JobFailureCategory Category { get; } = category;
    }
}
