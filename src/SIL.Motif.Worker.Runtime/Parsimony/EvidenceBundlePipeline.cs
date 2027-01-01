using SIL.Motif.Host.PanGloss;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Responses;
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

/// <summary>Stored Baseline Reports reused directly from <c>Reports</c> without any bundle row or file.</summary>
/// <param name="ReportIds">One Report id per measure, in the order the measures were requested.</param>
/// <param name="BundleId">The bundle identity recorded on the first reused Report's inputs.</param>
/// <param name="ParserDigest">The parser digest that produced the reused Reports.</param>
/// <param name="MaterialKey">The material key recorded by the reused Reports.</param>
/// <param name="BaselineDigest">The Baseline bundle digest without a <c>sha256:</c> prefix.</param>
/// <param name="Reports">The stored Reports, in the same order.</param>
internal sealed record ReusedBaselineReports(IReadOnlyList<string> ReportIds, string BundleId,
    string ParserDigest, string MaterialKey, string BaselineDigest, IReadOnlyList<ReportRecord> Reports);

/// <summary>One measure's rendered Report and the strings stored with it.</summary>
internal sealed record RenderedMeasure(string ReportId, ParsimonyReportResponse Response, RenderedReport Rendered,
    string ReportJson, string EvidenceJson)
{
    /// <summary>The record the store keeps for this Report.</summary>
    public ReportRecord Record => new(ReportId, null, null, ReportJson, EvidenceJson, "parsimony", Rendered.Text);
}

/// <summary>
/// Validates and renders ephemeral Parsimony evidence into self-contained Reports, and reuses matching
/// Baseline Reports directly from <c>Reports</c> without writing managed bundle files.
/// </summary>
internal sealed class EvidenceBundlePipeline
{
    /// <summary>The project's orthographic fold rules for the near-duplicate lexeme measure.</summary>
    public IReadOnlyList<SIL.Motif.Contract.Parsimony.FoldRule> LexemeFold { get; init; } = [];

    /// <summary>Marks the key of a Report built by a Baseline job.</summary>
    public const string BaselineJobOrigin = "baseline-job";

    /// <summary>Marks the key of a Report built beside a candidate by a Dry Run comparison.</summary>
    public const string ComparisonOrigin = "dry-run-comparison";

    private readonly RunnerOptions _options;
    private readonly string _projectKey;
    private readonly EvidenceBundleChecks _checks;
    private readonly FileDigestCache _digests;

    public EvidenceBundlePipeline(RunnerOptions options, string projectKey, EvidenceBundleChecks checks,
        FileDigestCache digests)
    {
        _options = options;
        _projectKey = projectKey;
        _checks = checks;
        _digests = digests;
    }

    /// <summary>The project whose setting is part of the parser's key; set by the handler that builds the pipeline.</summary>
    public required string ProjectPath { get; init; }

    /// <summary>The cached digest of the project file, so an unchanged frozen project is hashed once.</summary>
    public string ProjectDigest(string path) => _digests.OfSource(path);

    /// <summary>The digest of the configured parser executable, or null when it is absent.</summary>
    /// <param name="fresh">True to read the executable through again, as the after-the-run check requires.</param>
    public string? ParserIdentity(bool fresh = false) =>
        _options.ParserPath is { } parserPath && File.Exists(parserPath)
            ? ListedStemGuesses.ParserKey(fresh ? _digests.Fresh(parserPath) : _digests.Of(parserPath),
                ListedStemGuesses.RefusedFor(ProjectPath)) : null;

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

    /// <summary>
    /// Validates and renders one ephemeral Parsimony run without staging or publishing any bundle files.
    /// </summary>
    public IReadOnlyList<RenderedMeasure> RenderEphemeral(ParsimonyReportInputs inputs, string factsPath,
        string evidencePath, IReadOnlyList<ReportableAssessment> assessments, IReadOnlyList<string> measureIds,
        IReadOnlyList<string> assessmentIds, bool includeDispositionProjection, ParsimonyStages? stages,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        stages?.Enter("validate");
        _checks.FactsIntegrity(factsPath);
        var measures = Render(inputs, factsPath, evidencePath, assessments, measureIds,
            assessmentIds, includeDispositionProjection, stages, cancellation);
        var evidenceDirectory = Path.GetDirectoryName(evidencePath) ?? string.Empty;
        _checks.BeforeFactsDiscard?.Invoke(factsPath, evidenceDirectory);
        DiscardFacts(factsPath);
        return measures;
    }

    /// <summary>
    /// Reuses readable Baseline Reports saved by earlier <c>parsimony-report</c> jobs (and, when
    /// <paramref name="allowComparisonBefore"/> is true, earlier <c>parsimony-candidate</c> baseline sides)
    /// whose material inputs match, without requiring a <c>ParsimonyBundles</c> row or an on-disk
    /// <c>evidence.sqlite</c> file.
    /// </summary>
    public ReusedBaselineReports? TryReuseBaselineReports(MotifDatabase database, ClaimedJob claimed,
        string claimToken, CurrentBaselineEvidence current, ParsimonyScopeBinding scope,
        IReadOnlyList<string> measureIds, IReadOnlyList<string> assessmentIds, ParsimonyStages? stages,
        CancellationToken cancellationToken, bool allowComparisonBefore = false)
    {
        var parserIdentity = ParserIdentity();
        if (parserIdentity is null) return null;
        var parserDigest = RemoveDigestPrefix(parserIdentity);
        var baseline = current.Baseline;
        var baselineDigest = RemoveDigestPrefix(baseline.Token.BundleDigest);
        var expectedSelectionSha = scope.Selection is null ? null : RemoveDigestPrefix(scope.Selection.SelectionSha256);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var expectedScopeJson = JsonSerializer.Serialize(scope, MotifJson.CreateOptions());

        var candidates = ListReusableBaselineReportCandidates(database, _projectKey, parserDigest,
            baselineDigest, allowComparisonBefore);
        if (candidates.Count == 0) return null;

        var reports = new ReportRepository(database);
        Dictionary<string, (ReportRecord Report, ParsimonyReportResponse Response, string MaterialKey)>? matched = null;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ScopeMatches(candidate.Kind, candidate.InputJson, expectedScopeJson)) continue;
            var currentMatched = new Dictionary<string, (ReportRecord Report, ParsimonyReportResponse Response, string MaterialKey)>(
                StringComparer.Ordinal);
            var needed = new HashSet<string>(measureIds, StringComparer.Ordinal);
            string? bundleId = null;
            foreach (var reportId in candidate.ReportIds)
            {
                if (needed.Count == 0) break;
                var report = reports.Get(reportId);
                if (report is null || report.Kind != "parsimony") continue;
                ParsimonyReportResponse? response;
                try
                {
                    response = JsonSerializer.Deserialize<ParsimonyReportResponse>(report.ReportJson, options);
                }
                catch (JsonException) { continue; }
                if (response is null || !IsReusableReport(report.ReportId, response) ||
                    response.MeasureRuns.Count == 0 ||
                    !StringComparer.Ordinal.Equals(response.Inputs.InputKind, "baseline") ||
                    response.Inputs.BaselineToken != baseline.Token ||
                    response.Inputs.GrammarFacts.SchemaVersion != SIL.Motif.Host.PanGloss.PanGlossInterfaceVersions.FactsSchemaVersion ||
                    response.Inputs.Evidence.SchemaVersion != EvidenceSchema.Version ||
                    response.Inputs.EvidenceScope != scope.Kind ||
                    !StringComparer.Ordinal.Equals(response.Inputs.SelectionSha256, expectedSelectionSha) ||
                    !response.Inputs.AssessmentIds.SequenceEqual(assessmentIds, StringComparer.Ordinal) ||
                    response.Inputs.RetirementExpectationTranslation is not null ||
                    (!allowComparisonBefore && response.DispositionProjection is null))
                    continue;
                if (bundleId is not null && !StringComparer.Ordinal.Equals(bundleId, response.Inputs.BundleId))
                    continue;
                var expectedBaselineMaterial = MaterialKey(BaselineJobOrigin, "baseline", baseline.Token,
                    response.Inputs.ModelFingerprint, parserDigest, response.Inputs.GrammarFacts.SchemaVersion,
                    response.Inputs.Evidence.SchemaVersion, scope, assessmentIds, null);
                var expectedComparisonMaterial = allowComparisonBefore &&
                    candidate.Kind == ParsimonyCandidateEvidenceBuilder.JobKind
                    ? MaterialKey(ComparisonOrigin, "baseline", baseline.Token,
                        response.Inputs.ModelFingerprint, parserDigest, response.Inputs.GrammarFacts.SchemaVersion,
                        response.Inputs.Evidence.SchemaVersion, scope, assessmentIds, null)
                    : null;
                var materialKey = StringComparer.Ordinal.Equals(candidate.MaterialKey, expectedBaselineMaterial)
                    ? expectedBaselineMaterial
                    : expectedComparisonMaterial is not null &&
                      StringComparer.Ordinal.Equals(candidate.MaterialKey, expectedComparisonMaterial)
                        ? expectedComparisonMaterial
                        : null;
                if (materialKey is null) continue;
                var measureId = response.MeasureRuns[0].MeasureId;
                if (!needed.Remove(measureId)) continue;
                bundleId ??= response.Inputs.BundleId;
                currentMatched[measureId] = (report, response, materialKey);
            }
            if (needed.Count == 0)
            {
                matched = currentMatched;
                break;
            }
        }
        if (matched is null) return null;

        try
        {
            var sourceDigest = ProjectDigest(baseline.FwDataPath);
            _ = ParserAssessmentMaterial.Read(database, assessmentIds, baseline.Token, sourceDigest,
                parserDigest, out _);
            stages?.Enter("validate");
            stages?.Enter("publish");
            EnsureBaselineAndClaimStillValid(database, _projectKey, baselineDigest, claimed.JobId, claimToken);
            var ordered = measureIds.Select(id => matched[id]).ToArray();
            return new ReusedBaselineReports([.. ordered.Select(item => item.Report.ReportId)],
                ordered[0].Response.Inputs.BundleId, parserDigest, ordered[0].MaterialKey, baselineDigest,
                [.. ordered.Select(item => item.Report)]);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or
            Microsoft.Data.Sqlite.SqliteException or KeyNotFoundException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed record ReusableReportCandidate(string Kind, string InputJson, string MaterialKey,
        IReadOnlyList<string> ReportIds);

    private static IReadOnlyList<ReusableReportCandidate> ListReusableBaselineReportCandidates(
        MotifDatabase database, string projectKey, string parserDigest, string baselineDigest,
        bool allowComparisonBefore)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = allowComparisonBefore
            ? """
                SELECT j.Kind, p.InputJson, j.ResultJson
                FROM Jobs AS j
                JOIN JobPayloads AS p ON p.JobId = j.JobId
                WHERE j.ProjectKey = $project
                  AND j.Status = 'completed'
                  AND j.ResultJson IS NOT NULL
                  AND json_valid(j.ResultJson)
                  AND (
                    (j.Kind = 'parsimony-report'
                      AND json_extract(j.ResultJson, '$.parserDigest') = $parserDigest
                      AND json_extract(j.ResultJson, '$.baselineDigest') = $baselineDigest
                      AND json_type(j.ResultJson, '$.materialKey') = 'text'
                      AND json_type(j.ResultJson, '$.reportIds') = 'array')
                    OR
                    (j.Kind = 'parsimony-candidate'
                      AND json_extract(j.ResultJson, '$.baselineParserDigest') = $parserDigest
                      AND REPLACE(json_extract(j.ResultJson, '$.Candidate.BaselineToken.BundleDigest'), 'sha256:', '') = $baselineDigest
                      AND json_type(j.ResultJson, '$.baselineMaterialKey') = 'text'
                      AND json_type(j.ResultJson, '$.Before.ReportId') = 'text')
                  )
                ORDER BY j.UpdatedUtc DESC, j.JobId DESC;
                """
            : """
                SELECT j.Kind, p.InputJson, j.ResultJson
                FROM Jobs AS j
                JOIN JobPayloads AS p ON p.JobId = j.JobId
                WHERE j.ProjectKey = $project
                  AND j.Kind = 'parsimony-report'
                  AND j.Status = 'completed'
                  AND j.ResultJson IS NOT NULL
                  AND json_valid(j.ResultJson)
                  AND json_extract(j.ResultJson, '$.parserDigest') = $parserDigest
                  AND json_extract(j.ResultJson, '$.baselineDigest') = $baselineDigest
                  AND json_type(j.ResultJson, '$.materialKey') = 'text'
                  AND json_type(j.ResultJson, '$.reportIds') = 'array'
                ORDER BY j.UpdatedUtc DESC, j.JobId DESC;
                """;
        command.Parameters.AddWithValue("$project", projectKey);
        command.Parameters.AddWithValue("$parserDigest", parserDigest);
        command.Parameters.AddWithValue("$baselineDigest", baselineDigest);
        var list = new List<ReusableReportCandidate>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var kind = reader.GetString(0);
            var inputJson = reader.GetString(1);
            var resultJson = reader.GetString(2);
            try
            {
                using var document = JsonDocument.Parse(resultJson);
                var root = document.RootElement;
                if (kind == ParsimonyCandidateEvidenceBuilder.JobKind)
                {
                    var materialKey = root.GetProperty("baselineMaterialKey").GetString();
                    if (string.IsNullOrEmpty(materialKey)) continue;
                    var ids = new List<string>();
                    var first = root.GetProperty("Before").GetProperty("ReportId").GetString();
                    if (!string.IsNullOrEmpty(first)) ids.Add(first);
                    if (root.TryGetProperty("MoreMeasures", out var more) && more.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in more.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object &&
                                item.TryGetProperty("Before", out var before) &&
                                before.ValueKind == JsonValueKind.Object &&
                                before.TryGetProperty("ReportId", out var idElement) &&
                                idElement.GetString() is { Length: > 0 } id)
                                ids.Add(id);
                        }
                    }
                    if (ids.Count > 0) list.Add(new ReusableReportCandidate(kind, inputJson, materialKey, ids));
                    continue;
                }
                var reportMaterialKey = root.GetProperty("materialKey").GetString();
                if (string.IsNullOrEmpty(reportMaterialKey)) continue;
                var reportIds = root.GetProperty("reportIds").EnumerateArray()
                    .Select(item => item.GetString())
                    .Where(id => !string.IsNullOrEmpty(id))
                    .Select(id => id!)
                    .ToArray();
                if (reportIds.Length > 0)
                    list.Add(new ReusableReportCandidate(kind, inputJson, reportMaterialKey, reportIds));
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // Ignore malformed historical results.
            }
        }
        return list;
    }

    private static bool ScopeMatches(string kind, string inputJson, string expectedScopeJson)
    {
        try
        {
            var options = MotifJson.CreateOptions();
            var scope = kind == ParsimonyCandidateEvidenceBuilder.JobKind
                ? ParsimonyCandidateJobInput.Parse(inputJson).ScopeBinding
                : JsonSerializer.Deserialize<ParsimonyJobInput>(inputJson, options)?.ScopeBinding;
            return scope is not null &&
                StringComparer.Ordinal.Equals(JsonSerializer.Serialize(scope, options), expectedScopeJson);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            return false;
        }
    }

    internal static void EnsureBaselineAndClaimStillValid(MotifDatabase database, string projectKey,
        string baselineDigest, string jobId, string claimToken)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        EnsureBaselineAndClaimStillValid(connection, transaction, projectKey, baselineDigest, jobId, claimToken);
        transaction.Commit();
    }

    internal static void EnsureBaselineAndClaimStillValid(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, string projectKey, string baselineDigest,
        string jobId, string claimToken)
    {
        using (var baseline = connection.CreateCommand())
        {
            baseline.Transaction = transaction;
            baseline.CommandText = "SELECT REPLACE(BundleDigest, 'sha256:', '') FROM Baselines WHERE ProjectKey=$project;";
            baseline.Parameters.AddWithValue("$project", projectKey);
            if (!StringComparer.Ordinal.Equals(baseline.ExecuteScalar() as string, baselineDigest))
                throw new InvalidOperationException("The Baseline changed before the Parsimony Report could be published.");
        }
        EnsureClaimStillValid(connection, transaction, jobId, claimToken);
    }

    internal static void EnsureClaimStillValid(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, string jobId, string claimToken)
    {
        var now = JobTimestamp.FormatUtc(DateTimeOffset.UtcNow);
        using var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "SELECT ClaimToken, Status, LeaseUntilUtc FROM Jobs WHERE JobId=$job;";
        job.Parameters.AddWithValue("$job", jobId);
        using var reader = job.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0) || reader.GetString(0) != claimToken ||
            reader.GetString(1) != "running" || reader.IsDBNull(2) || reader.GetString(2).CompareTo(now) <= 0)
            throw new InvalidOperationException("The Parsimony job no longer holds its writer claim.");
    }

    // Matches ParsimonyCommands.ReadReport / IsComplete so damaged Reports are never reused.
    private static bool IsReusableReport(string reportId, ParsimonyReportResponse response) =>
        response.ReportId == reportId &&
        response.Text is not null &&
        response.Inputs is not null &&
        response.JoinQuality is not null &&
        response.AssessmentIds is not null &&
        response.AssessmentIds.SequenceEqual(response.Inputs.AssessmentIds, StringComparer.Ordinal) &&
        response.Notes is not null &&
        response.Notes.All(note => note is not null && note.Kind is not null && note.MeasureId is not null &&
            note.Text is not null) &&
        HasReadableFindings(response);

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
        finding.FindingId is not null &&
        finding.MeasureId is not null &&
        finding.AttachesTo is { Identity: not null } &&
        finding.Number is not null &&
        finding.Threshold is not null &&
        finding.EvidenceDigest is not null &&
        finding.EvidenceObjects is { } objects &&
        objects.All(item => item is not null && item.Kind is not null) &&
        finding.RecipeLink is not null &&
        finding.Limitations is not null;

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
