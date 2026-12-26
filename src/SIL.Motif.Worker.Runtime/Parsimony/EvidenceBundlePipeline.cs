using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Retirement;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Parsimony;

/// <summary>
/// Publishes the stage a job enters, once per stage, so a waiting caller sees where a long job is. The step
/// count is fixed when the job learns how many measures it runs; the observer lets a test read every stage.
/// </summary>
/// <param name="publish">Writes each entered stage to the job's progress row.</param>
/// <param name="steps">The expected number of stages for the operation.</param>
internal sealed class ParsimonyStages(Action<JobStageProgress> publish, int steps)
{
    private int _step;

    /// <summary>The most recently entered stage, used by invocation-scoped capacity observers.</summary>
    public JobStageProgress? Current { get; private set; }

    /// <summary>Records that the job has entered <paramref name="stage"/>.</summary>
    /// <param name="stage">The stage name.</param>
    /// <param name="detail">Optional context for the stage.</param>
    /// <returns>The same stage payload published to the job row.</returns>
    public JobStageProgress Enter(string stage, string? detail = null)
    {
        // The two sides of a candidate job enter stages from different threads.
        lock (_gate)
        {
            Current = new JobStageProgress(stage, ++_step, Math.Max(steps, _step), detail);
            publish(Current);
            return Current;
        }
    }

    private readonly object _gate = new();

    /// <summary>Steps of a fresh Baseline build that runs <paramref name="measures"/> measures.</summary>
    public static int FreshSteps(int measures) => 6 + measures;

    /// <summary>Steps of a Report written onto an existing bundle that runs <paramref name="measures"/> measures.</summary>
    public static int ReuseSteps(int measures) => 2;
}

/// <summary>The checks a build runs on what it stages; tests replace them to count how often each one runs.</summary>
/// <param name="FactsIntegrity">The whole-file SQLite check of the staged grammar facts, run once per bundle.</param>
/// <param name="OpenSession">Opens the one verifying session a job renders from.</param>
/// <param name="BeforeFactsDiscard">Told the facts path and the staging directory just before the facts are discarded.</param>
internal sealed record EvidenceBundleChecks(Action<string> FactsIntegrity,
    Func<string, string, ParsimonyReportInputs, ParsimonyQuerySession> OpenSession,
    Action<string, string>? BeforeFactsDiscard = null)
{
    /// <summary>The production checks, with an optional replacement for the facts integrity check.</summary>
    public static EvidenceBundleChecks Create(Action<string>? factsIntegrity = null) =>
        new(factsIntegrity ?? ParsimonyFactsIntegrity.Verify,
            (facts, evidence, inputs) => new ParsimonyQuerySession(facts, evidence, inputs));
}

/// <summary>Everything one evidence bundle needs once its facts and evidence files exist on disk.</summary>
/// <param name="BundleId">The bundle being built.</param>
/// <param name="Token">The Baseline the evidence is bound to.</param>
/// <param name="InputKind">Either <c>baseline</c> or <c>candidate</c>.</param>
/// <param name="CandidateIdentity">The candidate identity, null for a Baseline input.</param>
/// <param name="MaterialKey">The identity-inputs key stored with the bundle.</param>
/// <param name="FactsPath">The grammar-facts file to stage.</param>
/// <param name="FactsSha256">The digest PanGloss reported for the facts file, without a prefix.</param>
/// <param name="FactsSchemaVersion">The facts schema generation.</param>
/// <param name="ModelFingerprint">The grammar model fingerprint the facts carry.</param>
/// <param name="EvidencePath">The evidence file to stage.</param>
/// <param name="Evidence">The schema generation and digest the evidence writer reported.</param>
/// <param name="Scope">The evidence scope the Report reads.</param>
/// <param name="MeasureId">The measure the Report evaluates.</param>
/// <param name="AssessmentIds">The Assessment references frozen into the bundle.</param>
/// <param name="Assessments">The loaded Assessments, in the order of <paramref name="AssessmentIds"/>.</param>
/// <param name="RetirementTranslation">The retirement expectation translation a candidate Report carries.</param>
/// <param name="BaselineRootDirectory">The Baseline bundle directory the evidence came from.</param>
/// <param name="IncludeDispositionProjection">Whether the stored Report carries the disposition projection.</param>
internal sealed record EvidenceBundleBuild(string BundleId, BaselineToken Token, string InputKind,
    string? CandidateIdentity, string MaterialKey, string FactsPath, string FactsSha256, int FactsSchemaVersion,
    string ModelFingerprint, string EvidencePath, ParsimonyArtifactDigest Evidence, ParsimonyScopeBinding Scope,
    string MeasureId, IReadOnlyList<string> AssessmentIds, IReadOnlyList<ReportableAssessment> Assessments,
    RetirementExpectationTranslation? RetirementTranslation, string BaselineRootDirectory,
    bool IncludeDispositionProjection, IReadOnlyList<string>? MoreMeasureIds = null)
{
    /// <summary>Every measure the bundle's Reports evaluate, <see cref="MeasureId"/> first.</summary>
    public IReadOnlyList<string> MeasureIds => [MeasureId, .. MoreMeasureIds ?? []];
}

/// <summary>A staged, verified bundle and its rendered Report, ready to be moved and recorded.</summary>
/// <param name="MoreReports">The Reports for the measures after the first, when the build ran several.</param>
internal sealed record PreparedEvidenceBundle(ParsimonyBundleRecord Bundle, ReportRecord Report,
    ParsimonyReportResponse Response, RenderedReport Rendered, string StagingDirectory, string FinalDirectory,
    IReadOnlyList<ReportRecord>? MoreReports = null);

/// <summary>The stored Reports of an existing Baseline bundle, reused instead of building a new one.</summary>
/// <param name="ReportIds">One Report id per measure, in the order the measures were requested.</param>
/// <param name="BundleId">The bundle the Reports pin.</param>
/// <param name="Reports">The stored Reports, in the same order.</param>
internal sealed record ReusedEvidenceBundle(IReadOnlyList<string> ReportIds, string BundleId,
    IReadOnlyList<ReportRecord> Reports);

/// <summary>One measure's rendered Report and the strings stored with it.</summary>
internal sealed record RenderedMeasure(string ReportId, ParsimonyReportResponse Response, RenderedReport Rendered,
    string ReportJson, string EvidenceJson)
{
    /// <summary>The record the store keeps for this Report.</summary>
    public ReportRecord Record => new(ReportId, null, null, ReportJson, EvidenceJson, "parsimony", Rendered.Text);
}

/// <summary>
/// The one sequence that turns written facts and evidence files into a publishable bundle: stage, compare digests,
/// check the facts once, open one verifying session that hashes each staged file, render. A Baseline job and a Dry Run comparison differ only
/// in the evidence they feed in, so the staging, digest and reuse rules live here and nowhere else.
/// </summary>
internal sealed class EvidenceBundlePipeline
{
    /// <summary>The project's orthographic fold rules for the near-duplicate lexeme measure.</summary>
    public IReadOnlyList<SIL.Motif.Contract.Parsimony.FoldRule> LexemeFold { get; init; } = [];

    /// <summary>Marks the key of a bundle built by a Baseline job.</summary>
    public const string BaselineJobOrigin = "baseline-job";

    /// <summary>Marks the key of a bundle built beside a candidate by a Dry Run comparison.</summary>
    public const string ComparisonOrigin = "dry-run-comparison";

    /// <summary>
    /// The name the grammar-facts file had inside a bundle. The file is no longer kept; the name stays in the
    /// bundle row and the Report evidence so the recorded shape and every stored path check are unchanged.
    /// </summary>
    public const string DiscardedFactsFileName = "grammar-facts.sqlite";

    private readonly EvidenceArtifactPublisher _publisher;
    private readonly EvidenceArtifactRepository _artifacts;
    private readonly RunnerOptions _options;
    private readonly string _projectKey;
    private readonly EvidenceBundleChecks _checks;
    private readonly FileDigestCache _digests;

    public EvidenceBundlePipeline(EvidenceArtifactPublisher publisher, EvidenceArtifactRepository artifacts,
        RunnerOptions options, string projectKey, EvidenceBundleChecks checks, FileDigestCache digests)
    {
        _publisher = publisher;
        _artifacts = artifacts;
        _options = options;
        _projectKey = projectKey;
        _checks = checks;
        _digests = digests;
    }

    /// <summary>The cached digest of the project file, so an unchanged frozen project is hashed once.</summary>
    public string ProjectDigest(string path) => _digests.OfSource(path);

    /// <summary>The digest of the configured parser executable, or null when it is absent.</summary>
    /// <param name="fresh">True to read the executable through again, as the after-the-run check requires.</param>
    public string? ParserIdentity(bool fresh = false) =>
        _options.ParserPath is { } parserPath && File.Exists(parserPath)
            ? fresh ? _digests.Fresh(parserPath) : _digests.Of(parserPath) : null;

    /// <summary>Strips the <c>sha256:</c> prefix a digest may carry.</summary>
    public static string RemoveDigestPrefix(string digest) =>
        digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest[7..] : digest;

    /// <summary>The key a bundle is stored under, covering every input that changes its content.</summary>
    public static string MaterialKey(string origin, string inputKind, BaselineToken token, string modelFingerprint,
        string parserDigest, int factsSchemaVersion, int evidenceSchemaVersion, ParsimonyScopeBinding scope,
        IReadOnlyList<string> assessmentIds, string? candidateIdentity) => Hash(JsonSerializer.Serialize(new
    {
        origin,
        baselineToken = token,
        inputKind,
        candidateIdentity,
        modelFingerprint,
        parserDigest,
        factsSchemaVersion,
        evidenceSchemaVersion,
        scope,
        assessmentIds,
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    /// <summary>The Baseline token as stored beside the evidence.</summary>
    public static string TokenJson(BaselineToken token) => JsonSerializer.Serialize(token,
        new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>Records the parser overlay and its capability status on a projection.</summary>
    public static ParsimonyEvidenceProjection WithParserOverlay(ParsimonyEvidenceProjection projection,
        ParserOverlayProjection overlay)
    {
        var status = !overlay.Requested ? "not_requested"
            : overlay.Runs.Any(item => item.Status == "complete") ? "complete" : "unavailable";
        var reason = status == "not_requested" ? "No Assessment overlay was requested."
            : status == "complete" ? null : "The requested parser sidecars were unavailable or invalid.";
        var capabilities = projection.Capabilities.Select(item => item.Capability == "parser-overlay"
            ? item with { Status = status, Reason = reason }
            : item).ToArray();
        return projection with { ParserOverlay = overlay, Capabilities = capabilities };
    }

    /// <summary>Stages, verifies and renders one bundle; the caller moves it into place and records it.</summary>
    /// <param name="build">The files and identity of the bundle.</param>
    /// <param name="located">Told the staging and final directories before any file is copied into them.</param>
    /// <param name="stages">Told each stage after staging, or null to publish none.</param>
    /// <param name="cancellation">Stops the measures and the rendering between statements and measures.</param>
    public PreparedEvidenceBundle Prepare(EvidenceBundleBuild build, Action<string, string> located,
        ParsimonyStages? stages = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var staging = _publisher.StagingDirectory(build.BundleId, build.Token, build.ModelFingerprint,
            build.MaterialKey, build.InputKind, build.CandidateIdentity);
        var final = _publisher.FinalDirectory(build.BundleId, build.Token, build.ModelFingerprint,
            build.MaterialKey, build.InputKind, build.CandidateIdentity);
        _artifacts.SetBuildClaimPaths(build.BundleId, staging, final);
        located(staging, final);
        _publisher.CreateStagingDirectory(build.BundleId, build.Token, build.ModelFingerprint, build.MaterialKey,
            build.InputKind, build.CandidateIdentity);
        var stagedEvidence = Path.Combine(staging, "evidence.sqlite");
        File.Copy(build.EvidencePath, stagedEvidence, overwrite: false);
        _publisher.FlushAndClose(staging);
        // The facts are not staged; the session below hashes them and the staged evidence against these digests.
        var factsSha = build.FactsSha256;
        var evidenceSha = build.Evidence.Sha256;
        var inputs = new ParsimonyReportInputs(build.BundleId, build.Token, build.InputKind, build.CandidateIdentity,
            build.ModelFingerprint, new ParsimonyArtifactDigest(build.FactsSchemaVersion, factsSha),
            new ParsimonyArtifactDigest(build.Evidence.SchemaVersion, evidenceSha),
            build.Scope.Selection is null ? null : RemoveDigestPrefix(build.Scope.Selection.SelectionSha256), null,
            build.AssessmentIds, build.Scope.Kind, build.RetirementTranslation);
        stages?.Enter("validate");
        _checks.FactsIntegrity(build.FactsPath);
        var measures = Render(inputs, build.FactsPath, stagedEvidence, build.Assessments, build.MeasureIds,
            build.AssessmentIds, build.IncludeDispositionProjection, stages, cancellation);
        // Nothing after the render needs the facts (ADR 0022).
        _checks.BeforeFactsDiscard?.Invoke(build.FactsPath, staging);
        DiscardFacts(build.FactsPath);
        var first = measures[0];
        var bundle = new ParsimonyBundleRecord(build.BundleId, TokenJson(build.Token), final,
            Path.Combine(final, DiscardedFactsFileName), Path.Combine(final, "evidence.sqlite"),
            build.ModelFingerprint, build.FactsSchemaVersion, factsSha, build.Evidence.SchemaVersion, evidenceSha,
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow), _projectKey, RemoveDigestPrefix(build.Token.BundleDigest),
            build.MaterialKey, "available", null, build.BaselineRootDirectory, build.InputKind,
            build.CandidateIdentity);
        return new PreparedEvidenceBundle(bundle, first.Record, first.Response, first.Rendered, staging, final,
            [.. measures.Skip(1).Select(item => item.Record)]);
    }

    /// <summary>
    /// Writes a new Report onto an available Baseline bundle whose identity inputs are unchanged, or returns null
    /// so the caller builds fresh. A Baseline job reuses only Baseline-origin bundles; a candidate-origin
    /// bundle is never reused, because its identity needs the facts model fingerprint, which exists only after
    /// PanGloss has run, and its key does not cover the Assessment contents, so the same key would not prove the
    /// same evidence (ADR 0022). A Baseline-origin reuse renders the disposition projection a Baseline job stores.
    /// A candidate job also passes <paramref name="reuseComparisonBefore"/>: the before side an earlier candidate job
    /// built from this Baseline is the same facts and evidence the Baseline job would write, because both come from
    /// the same Baseline project file, parser, facts schema, evidence schema and scope, all of which the key pins, and
    /// the report session below proves the stored bytes against their recorded digests. That reuse renders without
    /// the disposition projection, as a fresh candidate before side does.
    /// </summary>
    public ReusedEvidenceBundle? TryReuseBaseline(MotifDatabase database, ClaimedJob claimed, string claimToken,
        CurrentBaselineEvidence current, ParsimonyScopeBinding scope, IReadOnlyList<string> measureIds,
        IReadOnlyList<string> assessmentIds, ParsimonyStages? stages, CancellationToken cancellationToken,
        bool reuseComparisonBefore = false)
    {
        var parserIdentity = ParserIdentity();
        if (parserIdentity is null) return null;
        var parserDigest = RemoveDigestPrefix(parserIdentity);
        var baseline = current.Baseline;
        bool KeyMatches(ParsimonyBundleRecord bundle, string origin) => StringComparer.Ordinal.Equals(
            bundle.MaterialKey, MaterialKey(origin, "baseline", baseline.Token, bundle.ModelFingerprint, parserDigest,
                bundle.GrammarFactsSchemaVersion, bundle.EvidenceSchemaVersion, scope, assessmentIds, null));
        foreach (var bundle in _artifacts.ListAvailableBaselineBundles(_projectKey,
                     RemoveDigestPrefix(baseline.Token.BundleDigest)))
        {
            if (bundle.GrammarFactsSchemaVersion != SIL.Motif.Host.PanGloss.PanGlossInterfaceVersions.FactsSchemaVersion ||
                bundle.EvidenceSchemaVersion != EvidenceSchema.Version ||
                !(KeyMatches(bundle, BaselineJobOrigin) || (reuseComparisonBefore && KeyMatches(bundle, ComparisonOrigin))) ||
                !File.Exists(bundle.EvidencePath))
                continue;
            try
            {
                using var lease = _artifacts.AcquireReaderLease(bundle.BundleId, "job-" + claimed.JobId);
                var sourceDigest = ProjectDigest(baseline.FwDataPath);
                _ = ParserAssessmentMaterial.Read(database, assessmentIds, baseline.Token, sourceDigest,
                    parserDigest, out _);
                // No facts remain, so reuse stored Reports; a measure with no stored Report is a miss (ADR 0022).
                var stored = StoredReportsFor(bundle, measureIds, !reuseComparisonBefore);
                if (stored is null) continue;
                stages?.Enter("validate");
                // Re-verification reads what is kept: the evidence file is hashed against its recorded digest.
                if (!StringComparer.OrdinalIgnoreCase.Equals(RemoveDigestPrefix(_digests.Fresh(bundle.EvidencePath)),
                        bundle.EvidenceSha256)) continue;
                stages?.Enter("publish");
                _artifacts.ReuseExistingBundle(bundle.BundleId, claimed.JobId, claimToken, cancellationToken);
                return new ReusedEvidenceBundle([.. stored.Select(item => item.ReportId)], bundle.BundleId, stored);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or
                Microsoft.Data.Sqlite.SqliteException or KeyNotFoundException or JsonException)
            {
                // A damaged or vanished bundle is not reused; the fresh build replaces it.
            }
        }
        return null;
    }

    // The newest stored Report per measure bound to this bundle's digests, or null when any measure has none.
    private IReadOnlyList<ReportRecord>? StoredReportsFor(ParsimonyBundleRecord bundle,
        IReadOnlyList<string> measureIds, bool needDispositionProjection)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var reports = _artifacts.ListReports(bundle.BundleId);
        var found = new List<ReportRecord>();
        foreach (var measureId in measureIds)
        {
            ReportRecord? match = null;
            foreach (var report in reports)
            {
                var response = JsonSerializer.Deserialize<ParsimonyReportResponse>(report.ReportJson, options);
                if (response is null || response.MeasureRuns.Count == 0 ||
                    !StringComparer.Ordinal.Equals(response.MeasureRuns[0].MeasureId, measureId) ||
                    !StringComparer.Ordinal.Equals(response.Inputs.GrammarFacts.Sha256, bundle.GrammarFactsSha256) ||
                    !StringComparer.Ordinal.Equals(response.Inputs.Evidence.Sha256, bundle.EvidenceSha256) ||
                    !HasReadableFindings(response))
                    continue;
                if (needDispositionProjection && response.DispositionProjection is null) continue;
                match = report;
                break;
            }
            if (match is null) return null;
            found.Add(match);
        }
        return found;
    }

    // A Report serialized before EvidenceObjects replaced evidenceRefs deserializes with null and must be rebuilt.
    private static bool HasReadableFindings(ParsimonyReportResponse response) =>
        IsReadableFindingList(response.Findings) &&
        (response.DispositionProjection is null ||
            (response.DispositionProjection.Findings is not null &&
             response.DispositionProjection.Findings.All(row => row is not null && IsReadableFinding(row.Finding))));

    private static bool IsReadableFindingList(IReadOnlyList<ParsimonyFinding>? findings) =>
        findings is not null && findings.All(IsReadableFinding);

    private static bool IsReadableFinding(ParsimonyFinding? finding) =>
        finding is not null &&
        finding.EvidenceObjects is { } objects &&
        objects.All(item => item is not null && item.Kind is not null);

    private static void DiscardFacts(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The owner of the file (the working directory or the PanGloss lease) removes it later.
        }
    }

    private IReadOnlyList<RenderedMeasure> Render(ParsimonyReportInputs inputs, string factsPath,
        string evidencePath, IReadOnlyList<ReportableAssessment> assessments, IReadOnlyList<string> measureIds,
        IReadOnlyList<string> assessmentIds, bool includeDispositionProjection, ParsimonyStages? stages,
        CancellationToken cancellation)
    {
        // One session verifies the files and serves the join-quality read and every measure of the render.
        var produced = new List<(string MeasureId, RenderedReport Rendered)>();
        using (var session = _checks.OpenSession(factsPath, evidencePath, inputs))
        {
            session.LexemeFold = LexemeFold;
            var producer = new ParsimonyReportProducer();
            for (var index = 0; index < measureIds.Count; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                var measureId = measureIds[index];
                stages?.Enter("measure", measureIds.Count == 1 ? measureId : $"{measureId} ({index + 1} of {measureIds.Count})");
                var reportInput = ReportInput.FromParsimonyFiles(inputs, factsPath, evidencePath, assessments, measureId);
                produced.Add((measureId, producer.Produce(reportInput, session, cancellation)));
            }
        }
        stages?.Enter("render");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var measures = new List<RenderedMeasure>();
        foreach (var (_, rendered) in produced)
        {
            cancellation.ThrowIfCancellationRequested();
            var reportId = CanonicalId.Mint("report/").Value;
            var dispositionProjection = includeDispositionProjection ? rendered.ParsimonyDispositionProjection : null;
            if (dispositionProjection is not null)
                dispositionProjection = dispositionProjection with
                {
                    ReportId = reportId,
                    Findings = Array.AsReadOnly(dispositionProjection.Findings
                        .Select(item => item with { ReportId = reportId }).ToArray()),
                };
            var response = new ParsimonyReportResponse(reportId, inputs, rendered.ParsimonyFindings ?? [],
                rendered.Text)
            {
                AssessmentIds = assessmentIds,
                MeasureRuns = rendered.ParsimonyMeasureRuns ?? [],
                JoinQuality = rendered.ParsimonyJoinQuality,
                DispositionProjection = dispositionProjection,
                Notes = rendered.ParsimonyNotes ?? [],
            };
            var reportJson = JsonSerializer.Serialize(response, options);
            var evidenceJson = JsonSerializer.Serialize(new
            {
                inputs,
                grammarFactsPath = "grammar-facts.sqlite",
                evidencePath = "evidence.sqlite",
                findings = response.Findings.Select(item => new { item.FindingId, item.EvidenceDigest }),
                joinQuality = response.JoinQuality,
            }, options);
            measures.Add(new RenderedMeasure(reportId, response, rendered, reportJson, evidenceJson));
        }
        return measures;
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
