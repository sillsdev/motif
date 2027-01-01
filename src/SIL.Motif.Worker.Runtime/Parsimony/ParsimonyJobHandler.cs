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
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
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
    private readonly IPanGlossInvoker _invoker;
    private readonly EvidenceBundlePipeline _pipeline;
    private readonly Action<JobStageProgress>? _stageObserver;

    public ParsimonyJobHandler(MotifDatabase database, BaselineRepository baselines, string projectKey,
        ProjectLocator project, RunnerOptions options, IPanGlossInvoker invoker,
        Action<JobStageProgress>? stageObserver = null, Action<string>? factsIntegrityCheck = null)
        : this(database, baselines, projectKey, project, options, invoker,
            EvidenceBundleChecks.Create(factsIntegrityCheck), FileDigestCache.Shared, stageObserver)
    {
    }

    internal ParsimonyJobHandler(MotifDatabase database, BaselineRepository baselines, string projectKey,
        ProjectLocator project, RunnerOptions options, IPanGlossInvoker invoker,
        EvidenceBundleChecks checks, FileDigestCache digests, Action<JobStageProgress>? stageObserver = null)
    {
        _stageObserver = stageObserver;
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _baselines = baselines ?? throw new ArgumentNullException(nameof(baselines));
        _projectKey = string.IsNullOrWhiteSpace(projectKey)
            ? throw new ArgumentException("A project key is required.", nameof(projectKey)) : projectKey;
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);
        _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
        _pipeline = new EvidenceBundlePipeline(options, _projectKey, checks, digests)
        {
            LexemeFold = ProjectFoldRules.Read(project),
            ProjectPath = project.FullFwDataPath,
        };
    }

    public async Task<JobOutcome?> RunAsync(ClaimedJob claimed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claimed);
        var input = JsonSerializer.Deserialize<ParsimonyJobInput>(claimed.Job.InputJson, MotifJson.CreateOptions())
            ?? throw new InvalidDataException("The Parsimony job has no input.");
        // Such jobs can still be queued in a store, and running one writes the whole-corpus bundle.
        if (input.Note?.StartsWith("baseline-bundle:", StringComparison.Ordinal) == true)
            return new JobOutcome(JobStatus.Completed, ResultJson: JsonSerializer.Serialize(
                new { skipped = "Motif no longer builds a Baseline bundle ahead of a Trial." }));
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
        var root = MachineScope.FullPath(baseline.RootDirectory);
        if (!Directory.Exists(root) || !File.Exists(baseline.FwDataPath))
            return Failure(JobFailureCategory.Infrastructure,
                "The recorded Baseline bundle is missing; refresh the Baseline before requesting a Parsimony report.");

        var claimToken = claimed.Job.ClaimToken;
        if (string.IsNullOrWhiteSpace(claimToken))
            return Failure(JobFailureCategory.Infrastructure, "The Parsimony job has no active writer claim.");
        var reused = _pipeline.TryReuseBaselineReports(_database, claimed, claimToken, current, scope,
            measureIds, assessmentIds, StagesFor(claimed, ParsimonyStages.ReuseSteps(measureIds.Count)),
            cancellationToken);
        if (reused is not null)
            return Completed(reused.ReportIds, reused.BundleId, assessmentIds, reused.ParserDigest,
                reused.MaterialKey, reused.BaselineDigest);
        var stages = StagesFor(claimed, ParsimonyStages.FreshSteps(measureIds.Count));
        JobStageProgress Enter(string stage)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return stages.Enter(stage);
        }
        var bundleId = "parsimony-bundle-" + Guid.NewGuid().ToString("N");
        Enter("copy");
        EnsureBaselinePath(root, baseline.FwDataPath);
        var textWords = _baselines.GetCurrentTextWords(_projectKey,
            current.Summary.EveryText().Select(text => text.TextId).ToArray(), cancellationToken);
        if (textWords is null || textWords.Baseline.Token != baseline.Token)
            return Failure(JobFailureCategory.Semantic,
                "The Baseline changed while the Parsimony evidence was being prepared; retry against the current Baseline.");

        var parserIdentity = _pipeline.ParserIdentity();
        var tokenJson = EvidenceBundlePipeline.TokenJson(baseline.Token);
        var contextJson = ParsimonyFactsContext.ForBaseline(baseline.Token);
        var factsPhase = Enter("facts");
        var factsWait = claimed.ObserveParserWait(factsPhase);
        var factsOutcome = await _invoker.RunAsync(
            // The parser only reads, so it is given the Baseline itself, with no export and no copy.
            new PanGlossRequest.GrammarHealth(baseline.FwDataPath, Path.GetFileNameWithoutExtension(baseline.FwDataPath),
                Contract.Requests.StoredAnalysisComparison.Off)
            {
                FactsContextJson = contextJson, FactsLight = true,
                OnAdmissionWait = factsWait.Observe,
            },
            "parsimony-grammar-facts", cancellationToken).ConfigureAwait(false);
        if (factsOutcome is not PanGlossOutcome.Completed completed || completed.Facts is null)
        {
            if (factsOutcome is PanGlossOutcome.Completed empty) empty.FactsArtifactLease?.Dispose();
            return Failure(CategoryOf(factsOutcome), factsOutcome.Message);
        }
        var facts = completed.Facts;
        using var factsLease = completed.FactsArtifactLease;
        // Evidence must name one parser, pinned by `ReplacingTheParserWhileProducingFactsRefuses`.
        if (_pipeline.ParserIdentity(fresh: true) != parserIdentity)
            return Failure(JobFailureCategory.Infrastructure,
                "The parser executable changed during the invocation.");

        // The lease keeps the PanGloss output in place until rendering finishes; evidence stays in scratch.
        var factsPath = facts.Path;
        Enter("evidence");
        using var baselineRead = BaselineReadCache.Open(baseline.FwDataPath);
        var projection = EvidenceProjectionBuilder.Build(baselineRead.Cache, textWords.Projection, scope,
            cancellationToken);
        var parserDigest = parserIdentity is null ? "unavailable" : EvidenceBundlePipeline.RemoveDigestPrefix(parserIdentity);
        ParserOverlayProjection parserOverlay;
        IReadOnlyList<ReportableAssessment> reportableAssessments;
        try
        {
            var sourceDigest = _pipeline.ProjectDigest(baseline.FwDataPath);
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
        using var evidenceScratch = RamScratch.TryLend("parsimony-evidence")
            ?? ScratchCopies.Lend("parsimony-evidence");
        var evidencePath = Path.Combine(evidenceScratch.Path, "evidence.sqlite");
        var evidenceDigest = EvidenceWriter.Write(evidencePath, projection, tokenJson,
            baseline.Token.BundleDigest, facts.ModelFingerprint);

        var factsSha = EvidenceBundlePipeline.RemoveDigestPrefix(facts.OutputSha256);
        var baselineDigest = RemoveDigest(baseline.Token.BundleDigest);
        var materialKey = EvidenceBundlePipeline.MaterialKey(EvidenceBundlePipeline.BaselineJobOrigin,
            "baseline", baseline.Token, facts.ModelFingerprint, parserDigest, facts.SchemaVersion,
            evidenceDigest.SchemaVersion, scope, assessmentIds, null);
        var inputs = new ParsimonyReportInputs(bundleId, baseline.Token, "baseline", null,
            facts.ModelFingerprint, new ParsimonyArtifactDigest(facts.SchemaVersion, factsSha),
            new ParsimonyArtifactDigest(evidenceDigest.SchemaVersion, evidenceDigest.Sha256),
            scope.Selection is null ? null : EvidenceBundlePipeline.RemoveDigestPrefix(scope.Selection.SelectionSha256),
            null, assessmentIds, scope.Kind);
        var measures = _pipeline.RenderEphemeral(inputs, factsPath, evidencePath, reportableAssessments,
            measureIds, assessmentIds, includeDispositionProjection: true, stages, cancellationToken);
        Enter("publish");
        SaveReports(measures, baselineDigest, claimed.JobId, claimToken, cancellationToken);
        return Completed([.. measures.Select(item => item.ReportId)], bundleId, assessmentIds,
            parserDigest, materialKey, baselineDigest);
    }

    private void SaveReports(IReadOnlyList<RenderedMeasure> measures, string baselineDigest, string jobId,
        string claimToken, CancellationToken cancellationToken)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        EvidenceBundlePipeline.EnsureBaselineAndClaimStillValid(connection, transaction, _projectKey,
            baselineDigest, jobId, claimToken);
        foreach (var measure in measures)
            ReportRepository.SaveImmutable(connection, transaction, measure.Record);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    private static string RemoveDigest(string digest) => EvidenceBundlePipeline.RemoveDigestPrefix(digest);

    private ParsimonyStages StagesFor(ClaimedJob claimed, int steps) => new(progress =>
    {
        claimed.PublishStageProgress(progress);
        _stageObserver?.Invoke(progress);
    }, steps);

    // A single-measure job names its Report as reportId; a job that ran several names only reportIds.
    private static JobOutcome Completed(IReadOnlyList<string> reportIds, string bundleId,
        IReadOnlyList<string> assessmentIds, string parserDigest, string materialKey, string baselineDigest) =>
        new(JobStatus.Completed, ResultJson: JsonSerializer.Serialize(new
        {
            reportId = reportIds.Count == 1 ? reportIds[0] : null,
            reportIds,
            bundleId,
            assessmentIds,
            parserDigest,
            materialKey,
            baselineDigest,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));

    private static void EnsureBaselinePath(string baselineRoot, string fwDataPath)
    {
        var source = MachineScope.FullPath(fwDataPath);
        var relative = Path.GetRelativePath(baselineRoot, source);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) ||
            !File.Exists(source))
            throw new InvalidDataException("The recorded Baseline project path is outside its bundle or missing.");
        if ((File.GetAttributes(baselineRoot) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The Baseline bundle contains a reparse point.");
    }

    private static JobFailureCategory CategoryOf(PanGlossOutcome outcome) => outcome switch
    {
        PanGlossOutcome.Refused refused => refused.FailureCategory,
        PanGlossOutcome.MemoryLimit => JobFailureCategory.OutOfMemory,
        PanGlossOutcome.Cancelled => JobFailureCategory.Cancellation,
        PanGlossOutcome.Unavailable { SlotsBusy: true } => JobFailureCategory.SlotsBusy,
        _ => JobFailureCategory.Infrastructure,
    };

    private static JobOutcome Failure(JobFailureCategory category, string detail) =>
        category == JobFailureCategory.SlotsBusy ? JobFailureDetail.SlotsBusy(detail)
            : new(JobStatus.Failed, category, JsonSerializer.Serialize(new { detail }));
}

public sealed record ParsimonyJobInput(
    [property: JsonPropertyName("measureId")] string MeasureId,
    [property: JsonPropertyName("scopeBinding")] ParsimonyScopeBinding? ScopeBinding,
    [property: JsonPropertyName("assessmentIds")] IReadOnlyList<string>? AssessmentIds = null,
    [property: JsonPropertyName("measureIds")] IReadOnlyList<string>? MeasureIds = null,
    [property: JsonPropertyName("note")] string? Note = null);
