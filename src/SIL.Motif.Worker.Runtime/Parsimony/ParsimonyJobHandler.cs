using SIL.Motif.Host;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Parsimony;

/// <summary>Builds and publishes one frozen Baseline Parsimony Report without opening the live project.</summary>
public sealed class ParsimonyJobHandler
{
    public const string JobKind = "parsimony-report";

    private readonly MotifDatabase _database;
    private readonly BaselineRepository _baselines;
    private readonly string _projectKey;
    private readonly RunnerOptions _options;
    private readonly IPanGlossInvoker _invoker;
    private readonly EvidenceArtifactPublisher _publisher;
    private readonly EvidenceBundlePipeline _pipeline;
    private readonly EvidenceArtifactRepository _artifacts;
    private readonly EvidenceRetentionCleaner _retention;
    private readonly Action<JobStageProgress>? _stageObserver;

    public ParsimonyJobHandler(MotifDatabase database, BaselineRepository baselines, string projectKey,
        ProjectLocator project, RunnerOptions options, IPanGlossInvoker invoker,
        IEvidencePublicationHooks? publicationHooks = null, Action<string>? factsIntegrityCheck = null)
        : this(database, baselines, projectKey, project, options, invoker, publicationHooks,
            EvidenceBundleChecks.Create(factsIntegrityCheck), FileDigestCache.Shared)
    {
    }

    internal ParsimonyJobHandler(MotifDatabase database, BaselineRepository baselines, string projectKey,
        ProjectLocator project, RunnerOptions options, IPanGlossInvoker invoker,
        IEvidencePublicationHooks? publicationHooks, EvidenceBundleChecks checks, FileDigestCache digests,
        Action<JobStageProgress>? stageObserver = null)
    {
        _stageObserver = stageObserver;
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _baselines = baselines ?? throw new ArgumentNullException(nameof(baselines));
        _projectKey = string.IsNullOrWhiteSpace(projectKey)
            ? throw new ArgumentException("A project key is required.", nameof(projectKey)) : projectKey;
        ArgumentNullException.ThrowIfNull(project);
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
        _publisher = new EvidenceArtifactPublisher(options.Root, _projectKey, publicationHooks);
        _artifacts = new EvidenceArtifactRepository(database);
        _pipeline = new EvidenceBundlePipeline(_publisher, _artifacts, options, _projectKey, checks, digests)
        {
            LexemeFold = ProjectFoldRules.Read(project),
        };
        _retention = new EvidenceRetentionCleaner(_artifacts, WorkspaceOwnership.Bootstrap(options.Root));
    }

    public async Task<JobOutcome?> RunAsync(ClaimedJob claimed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claimed);
        var input = JsonSerializer.Deserialize<ParsimonyJobInput>(claimed.Job.InputJson, MotifJson.CreateOptions())
            ?? throw new InvalidDataException("The Parsimony job has no input.");
        var admission = input.MeasureIds is { Count: > 0 } named
            ? named.Select(id => ParsimonyAdmission.Check(id, input.ScopeBinding?.Kind, input.AssessmentIds,
                MeasureRunner.Supports)).FirstOrDefault(refusal => refusal is not null)
            : ParsimonyAdmission.CheckReport(input.MeasureId, input.ScopeBinding?.Kind, input.AssessmentIds,
                MeasureRunner.Supports);
        if (admission is not null) return Failure(JobFailureCategory.Semantic, admission.Message);
        var scope = input.ScopeBinding ?? throw new InvalidDataException("The Parsimony job has no evidence scope.");
        var assessmentIds = input.AssessmentIds ?? [];
        var measureIds = input.MeasureIds is { Count: > 0 } listed ? listed
            : input.MeasureId == ParsimonyAdmission.AllMeasures
                ? ParsimonyAdmission.SupportedMeasureIds() : [input.MeasureId];

        var current = _baselines.GetCurrentEvidence(_projectKey);
        if (current is null)
            return Failure(JobFailureCategory.Semantic,
                "No Baseline is recorded. Run: motif baseline capture --project <fwdata>");
        var baseline = current.Baseline;
        // A prebuild for a Baseline that has since been replaced would only serve a token nothing will ask for.
        if (input.Note is { } note && note.StartsWith(ParsimonyAutoRun.BaselineBundleNotePrefix, StringComparison.Ordinal) &&
            note != ParsimonyAutoRun.BaselineBundleNote(baseline.Token))
            return new JobOutcome(JobStatus.Completed,
                ResultJson: JsonSerializer.Serialize(new { skipped = "stale-baseline" }));
        var root = MachineScope.FullPath(baseline.RootDirectory);
        if (!Directory.Exists(root) || !File.Exists(baseline.FwDataPath))
            return Failure(JobFailureCategory.Infrastructure,
                "The recorded Baseline bundle is missing; refresh the Baseline before requesting a Parsimony report.");

        var claimToken = claimed.Job.ClaimToken;
        if (string.IsNullOrWhiteSpace(claimToken))
            return Failure(JobFailureCategory.Infrastructure, "The Parsimony job has no active writer claim.");
        var reused = _pipeline.TryReuseBaseline(_database, claimed, claimToken, current, scope,
            measureIds, assessmentIds, StagesFor(claimed, ParsimonyStages.ReuseSteps(measureIds.Count)),
            cancellationToken);
        if (reused is not null) return Completed(reused.ReportIds, reused.BundleId, assessmentIds);
        var stages = StagesFor(claimed, ParsimonyStages.FreshSteps(measureIds.Count));
        JobStageProgress Enter(string stage)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return stages.Enter(stage);
        }
        var bundleId = "parsimony-bundle-" + Guid.NewGuid().ToString("N");
        var working = _publisher.WorkingDirectory(bundleId);
        _artifacts.RegisterBuildClaim(new ParsimonyBuildClaim(bundleId, _projectKey, claimed.JobId, claimToken,
            root, working));
        string? staging = null;
        string? finalDirectory = null;
        try
        {
            _publisher.CreateWorkingDirectory(bundleId);
            Enter("copy");
            var privateProject = CopyBaseline(root, baseline.FwDataPath, Path.Combine(working, "source"),
                cancellationToken);
            var privateProjectPath = privateProject.FwDataPath;
            var textWords = _baselines.GetCurrentTextWords(_projectKey,
                current.Summary.Texts.Select(text => text.TextId).ToArray(), cancellationToken);
            if (textWords is null || textWords.Baseline.Token != baseline.Token)
                return Failure(JobFailureCategory.Semantic,
                    "The Baseline changed while the Parsimony evidence was being prepared; retry against the current Baseline.");

            using var snapshot = RamScratch.ForSnapshot(privateProjectPath, Path.Combine(working, "grammar-snapshot.json"));
            var snapshotPath = snapshot.FilePath;
            var parserIdentity = _pipeline.ParserIdentity();
            var tokenJson = EvidenceBundlePipeline.TokenJson(baseline.Token);
            var contextJson = JsonSerializer.Serialize(new
            {
                schema = PanGlossInterfaceVersions.FactsContextSchemaId,
                schemaVersion = PanGlossInterfaceVersions.FactsContextVersion,
                baselineToken = baseline.Token,
                inputKind = "baseline",
                dryRunDigest = (string?)null,
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var factsPhase = Enter("facts");
            var factsWait = claimed.ObserveParserWait(factsPhase);
            var factsOutcome = await _invoker.RunAsync(
                new PanGlossRequest.GrammarHealth(privateProjectPath, Path.GetFileNameWithoutExtension(privateProjectPath),
                    Contract.Requests.StoredAnalysisComparison.Off)
                {
                    SnapshotPath = snapshotPath, FactsContextJson = contextJson, FactsLight = true,
                    OnAdmissionWait = factsWait.Observe,
                },
                "parsimony-grammar-facts", cancellationToken).ConfigureAwait(false);
            if (factsOutcome is not PanGlossOutcome.Completed completed || completed.Facts is null)
                return Failure(CategoryOf(factsOutcome), factsOutcome.Message);
            var facts = completed.Facts;
            using var factsLease = completed.FactsArtifactLease;
            // Evidence must name one parser, pinned by `ReplacingTheParserWhileProducingFactsRefuses`.
            if (_pipeline.ParserIdentity(fresh: true) != parserIdentity)
                return Failure(JobFailureCategory.Infrastructure,
                    "The parser executable changed during the invocation.");

            // The lease keeps the PanGloss output in place until the bundle is staged, so it is staged from there.
            var factsPath = facts.Path;
            Enter("evidence");
            using var cache = new FwDataProjectLoader().LoadScratchCache(privateProject);
            var projection = EvidenceProjectionBuilder.Build(cache, textWords.Projection, scope,
                cancellationToken);
            var parserDigest = parserIdentity is null ? "unavailable" : EvidenceBundlePipeline.RemoveDigestPrefix(parserIdentity);
            ParserOverlayProjection parserOverlay;
            IReadOnlyList<ReportableAssessment> reportableAssessments;
            try
            {
                var sourceDigest = _pipeline.ProjectDigest(privateProjectPath);
                var assessmentSources = ParserAssessmentMaterial.Read(_database, assessmentIds, baseline.Token,
                    sourceDigest, parserDigest, out reportableAssessments);
                parserOverlay = AssessmentEvidenceProjector.Build(assessmentSources, projection.Wordforms,
                    sourceDigest, parserDigest, reviewedNegatives: projection.ReviewedNegatives,
                    cancellationToken: cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or ArgumentException)
            {
                return Failure(JobFailureCategory.Semantic, exception.Message);
            }
            projection = EvidenceBundlePipeline.WithParserOverlay(projection, parserOverlay);
            var workingEvidencePath = Path.Combine(working, "evidence.sqlite");
            var evidenceDigest = EvidenceWriter.Write(workingEvidencePath, projection, tokenJson,
                baseline.Token.BundleDigest, facts.ModelFingerprint);

            var materialKey = EvidenceBundlePipeline.MaterialKey(EvidenceBundlePipeline.BaselineJobOrigin,
                "baseline", baseline.Token, facts.ModelFingerprint, parserDigest, facts.SchemaVersion,
                evidenceDigest.SchemaVersion, scope, assessmentIds, null);
            var prepared = _pipeline.Prepare(new EvidenceBundleBuild(bundleId, baseline.Token, "baseline", null,
                materialKey, factsPath, EvidenceBundlePipeline.RemoveDigestPrefix(facts.OutputSha256), facts.SchemaVersion,
                facts.ModelFingerprint, workingEvidencePath, evidenceDigest, scope, measureIds[0],
                assessmentIds, reportableAssessments, null, root, IncludeDispositionProjection: true,
                MoreMeasureIds: [.. measureIds.Skip(1)]),
                (stagingDirectory, finalPlan) => (staging, finalDirectory) = (stagingDirectory, finalPlan), stages,
                cancellationToken);
            Enter("publish");
            finalDirectory = _publisher.Publish(prepared.StagingDirectory, bundleId);
            staging = null;
            _artifacts.Publish(prepared.Bundle, prepared.Report, cancellationToken,
                () => _publisher.BeforeStoreCommit(finalDirectory),
                () => _publisher.AfterStoreCommit(finalDirectory), moreReports: prepared.MoreReports, frozenViews: prepared.FrozenViews);
            _ = _retention.Clean(_projectKey);
            return Completed([prepared.Report.ReportId, .. (prepared.MoreReports ?? []).Select(item => item.ReportId)],
                bundleId, assessmentIds);
        }
        finally
        {
            var registered = _artifacts.Get(bundleId) is not null;
            if (!registered)
            {
                _publisher.Discard(staging);
                _publisher.Discard(finalDirectory);
            }
            _publisher.Discard(working);
            if (!registered) _artifacts.RemoveBuildClaim(bundleId);
        }
    }

    private ParsimonyStages StagesFor(ClaimedJob claimed, int steps) => new(progress =>
    {
        claimed.PublishStageProgress(progress);
        _stageObserver?.Invoke(progress);
    }, steps);

    // A single-measure job names its Report as reportId; a job that ran several names only reportIds.
    private static JobOutcome Completed(IReadOnlyList<string> reportIds, string bundleId,
        IReadOnlyList<string> assessmentIds) =>
        new(JobStatus.Completed, ResultJson: JsonSerializer.Serialize(new
        {
            reportId = reportIds.Count == 1 ? reportIds[0] : null,
            reportIds,
            bundleId,
            assessmentIds,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));

    private static PrivateProjectCopy CopyBaseline(string baselineRoot, string fwDataPath, string destination,
        CancellationToken cancellationToken)
    {
        var source = MachineScope.FullPath(fwDataPath);
        var relative = Path.GetRelativePath(baselineRoot, source);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) ||
            !File.Exists(source))
            throw new InvalidDataException("The recorded Baseline project path is outside its bundle or missing.");
        CopyDirectory(baselineRoot, destination, cancellationToken);
        return new PrivateProjectCopy(Path.Combine(destination, relative));
    }

    private static void CopyDirectory(string source, string destination, CancellationToken cancellationToken)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The Baseline bundle contains a reparse point.");
        Directory.CreateDirectory(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The Baseline bundle contains a reparse point.");
            var target = Path.Combine(destination, Path.GetFileName(entry));
            if ((attributes & FileAttributes.Directory) != 0)
                CopyDirectory(entry, target, cancellationToken);
            else
                File.Copy(entry, target, overwrite: false);
        }
    }

    private static JobFailureCategory CategoryOf(PanGlossOutcome outcome) => outcome switch
    {
        PanGlossOutcome.Refused refused => refused.FailureCategory,
        PanGlossOutcome.MemoryLimit => JobFailureCategory.OutOfMemory,
        PanGlossOutcome.Cancelled => JobFailureCategory.Cancellation,
        _ => JobFailureCategory.Infrastructure,
    };

    private static JobOutcome Failure(JobFailureCategory category, string detail) =>
        new(JobStatus.Failed, category, JsonSerializer.Serialize(new { detail }));
}

public sealed record ParsimonyJobInput(
    [property: JsonPropertyName("measureId")] string MeasureId,
    [property: JsonPropertyName("scopeBinding")] ParsimonyScopeBinding? ScopeBinding,
    [property: JsonPropertyName("assessmentIds")] IReadOnlyList<string>? AssessmentIds = null,
    [property: JsonPropertyName("measureIds")] IReadOnlyList<string>? MeasureIds = null,
    [property: JsonPropertyName("note")] string? Note = null);
