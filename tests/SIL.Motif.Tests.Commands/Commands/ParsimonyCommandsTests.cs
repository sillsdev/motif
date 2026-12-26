using System.Text.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ParsimonyCommandsTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch(nameof(ParsimonyCommandsTests),
        Guid.NewGuid().ToString("N"));

    /// <summary>Keeps this test's Known projects out of the registry other tests scan.</summary>
    private readonly IDisposable _privateRoot;

    public ParsimonyCommandsTests() => _privateRoot = PrivateManagedRoot.Use(_root);

    [Fact]
    public void EnqueueRefusesCataloguedMeasuresWhenTheirFixedQueryIsUnavailable()
    {
        const string measureId = "B-adhoc-is-slot-order";
        Assert.NotNull(MeasureCatalog.Find(measureId));
        Assert.True(MeasureRunner.Supports(measureId));
        var request = new EnqueueParsimonyReportRequest(
            Path.Combine(_root, "missing.fwdata"), "1.0", measureId);

        var result = ParsimonyCommands.Enqueue(request, _ => false);

        Assert.False(result.Succeeded);
        Assert.Equal("parsimony.measure-unavailable", result.Refusal!.Code);
    }

    [Fact]
    public void ReviewedNegativeRequiresTheExactHumanConfirmationBeforeOpeningAProject()
    {
        var result = ParsimonyCommands.ConfirmReviewedNegative(new ConfirmReviewedNegativeRequest(
            Path.Combine(_root, "missing.fwdata"), "1.0", "negative-case", "{}", "yes"), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal("parsimony.negative-confirmation-required", result.Refusal!.Code);
        Assert.Contains(ParsimonyCommands.ReviewedNegativeConfirmationPhrase, result.Refusal.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void EnqueueAcceptsAllMeasuresForABaselineReportAndRefusesItForACandidate()
    {
        var fwDataPath = CreateProjectWithBaseline("enqueue-all");

        var queued = ParsimonyCommands.Enqueue(new EnqueueParsimonyReportRequest(fwDataPath, "1.0",
            ParsimonyAdmission.AllMeasures));
        var candidate = ParsimonyCommands.EnqueueCandidate(new EnqueueParsimonyCandidateRequest(fwDataPath, "1.0",
            "job/dry-run", ParsimonyAdmission.AllMeasures));

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        Assert.False(candidate.Succeeded);
        Assert.Equal("parsimony.invalid-measure", candidate.Refusal!.Code);
    }

    [Fact]
    public async Task CancellingAReportWaitCancelsTheJobInsteadOfWaitingOutTheTimeout()
    {
        var fwDataPath = CreateProjectWithBaseline("cancel-wait");
        var queued = ParsimonyCommands.Enqueue(new EnqueueParsimonyReportRequest(fwDataPath, "1.0",
            "P-adhoc-duplicate"));
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var started = System.Diagnostics.Stopwatch.StartNew();
        var waited = await ParsimonyCommands.WaitAsync(new WaitForParsimonyReportRequest(fwDataPath, "1.0",
            queued.Value!.JobId, TimeSpan.FromMinutes(5)), cancellation.Token);

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(30), "the wait took " + started.Elapsed);
        Assert.False(waited.Succeeded);
        Assert.Equal("job.wait-cancelled", waited.Refusal!.Code);
        var job = SIL.Motif.Commands.JobCommands.Show(new ShowJobRequest(fwDataPath, queued.Value.JobId, "1.0"));
        Assert.Equal(SIL.Motif.Contract.Jobs.JobStatus.Cancelled, job.Value!.Status);
    }

    [Fact]
    public async Task CancellingAnAllMeasuresWaitCancelsTheJob()
    {
        var fwDataPath = CreateProjectWithBaseline("cancel-all-wait");
        var queued = ParsimonyCommands.Enqueue(new EnqueueParsimonyReportRequest(fwDataPath, "1.0",
            ParsimonyAdmission.AllMeasures));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var waited = await ParsimonyCommands.WaitAllAsync(new WaitForParsimonyReportSetRequest(fwDataPath, "1.0",
            queued.Value!.JobId, TimeSpan.FromMinutes(5)), cancellation.Token);

        Assert.Equal("job.wait-cancelled", waited.Refusal!.Code);
    }

    [Fact]
    public void WaitAllReadsTheReportEachMeasureStoredAndASingleWaitRefusesTheSet()
    {
        var fwDataPath = CreateProject("wait-all");
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(fwDataPath, "project");
        string jobId;
        using (var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                   MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            var repository = new ReportRepository(database);
            SaveParsimonyReport(repository, "report/first", "bundle/shared", "2026-10-01T09:00:00.0000000+00:00");
            SaveParsimonyReport(repository, "report/second", "bundle/shared", "2026-10-01T09:00:01.0000000+00:00");
            var projectKey = ProjectWorkspaceKey.Compute(project);
            var now = SIL.Motif.Worker.Jobs.JobTimestamp.FormatUtc(DateTimeOffset.UtcNow);
            var jobs = new SIL.Motif.Worker.Jobs.JobRepository(database);
            jobId = jobs.Create(SIL.Motif.Contract.Ids.CanonicalId.Mint("job/").Value, projectKey,
                ParsimonyJobHandler.JobKind, "{}", now).JobId;
            var claims = new SIL.Motif.Worker.Jobs.JobClaims(database);
            var claimed = claims.Claim(projectKey, "wait-all-test", now, TimeSpan.FromMinutes(5))!;
            Assert.True(claims.Finish(jobId, claimed.ClaimToken!, SIL.Motif.Contract.Jobs.JobStatus.Completed,
                SIL.Motif.Contract.Jobs.JobFailureCategory.None,
                "{\"reportIds\":[\"report/first\",\"report/second\"],\"bundleId\":\"bundle/shared\"}"));
        }

        var set = ParsimonyCommands.WaitAll(new WaitForParsimonyReportSetRequest(fwDataPath, "1.0", jobId,
            TimeSpan.FromSeconds(5)));
        var single = ParsimonyCommands.Wait(new WaitForParsimonyReportRequest(fwDataPath, "1.0", jobId,
            TimeSpan.FromSeconds(5)));

        Assert.True(set.Succeeded, set.Refusal?.Message);
        Assert.Equal(["report/first", "report/second"], set.Value!.Reports.Select(report => report.ReportId));
        Assert.Equal("bundle/shared", set.Value.BundleId);
        Assert.False(single.Succeeded);
        Assert.Equal("parsimony.result-invalid", single.Refusal!.Code);
    }

    private string CreateProject(string name)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        var fwDataPath = Path.Combine(directory, "project.fwdata");
        File.WriteAllText(fwDataPath, "project marker");
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(fwDataPath, "project");
        using (MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                   MotifSchema.CurrentSchema, new Version(1, 0))) { }
        return fwDataPath;
    }

    /// <summary>A project with a current Baseline, so a Grammar-group enqueue captures nothing.</summary>
    private string CreateProjectWithBaseline(string name)
    {
        var fwDataPath = CreateProject(name);
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(fwDataPath, "project");
        var token = new BaselineToken("project-identity", "sha256:" + new string('1', 64), "projection-v1",
            "2026-10-05T00:00:00Z", "sha256:" + new string('2', 64));
        var baselineRoot = Path.Combine(_root, name, "baseline");
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        new BaselineRepository(database).Record(ProjectWorkspaceKey.Compute(project),
            new BaselinePublication(baselineRoot, Path.Combine(baselineRoot, "project.fwdata"), token),
            DateTimeOffset.Parse("2026-10-05T00:30:00Z"), DateTimeOffset.Parse("2026-10-05T00:00:00Z"),
            TestTextWords.Empty, new ProjectSummarySnapshot(0, 0, 0, 0, [], []));
        return fwDataPath;
    }

    private static void SaveParsimonyReport(ReportRepository repository, string reportId, string bundleId,
        string createdUtc)
    {
        var response = new ParsimonyReportResponse(reportId, Inputs(bundleId), [], "Stored recommendation.")
        {
            JoinQuality = new ParsimonyJoinQuality("default-selection", false, 0, 0, 0, 0, 0, 0, 0, null, null, null, null, null),
            Notes = [],
        };
        repository.Save(new ReportRecord(reportId, null, null,
            JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "{}",
            "parsimony", response.Text, createdUtc));
    }

    [Fact]
    public void DamagedReportWithNullAssessmentIdsIsRefused()
    {
        AssertDamagedReportRefused(node => node["assessmentIds"] = null);
    }

    [Fact]
    public void DamagedReportWithNullInputsIsRefused()
    {
        AssertDamagedReportRefused(node => node["inputs"] = null);
    }

    [Fact]
    public void DamagedReportWithNullFindingsIsRefused()
    {
        AssertDamagedReportRefused(node => node["findings"] = null);
    }

    [Fact]
    public void DamagedReportWithNullFindingMemberIsRefused()
    {
        AssertDamagedReportRefused(node =>
            node["findings"]![0]!.AsObject()["evidenceObjects"] = null, [Finding()]);
    }

    [Fact]
    public void AStoredReportFromBeforeEvidenceObjectsIsRefusedWithRerunGuidance()
    {
        var fwDataPath = CreateProject();
        var reportId = "report/old-evidence-refs";
        SaveReport(fwDataPath, reportId, ReportJson(node =>
        {
            var finding = node["findings"]![0]!.AsObject();
            finding.Remove("evidenceObjects");
            finding["evidenceRefs"] = new JsonArray();
        }, [Finding()]));

        var disposed = ParsimonyCommands.RecordDisposition(new RecordParsimonyDispositionFromFindingRequest(
            fwDataPath, "1.0", reportId, "finding-1", "keep", RecordTypeId, "draft"), TestActors.Person);

        Assert.False(disposed.Succeeded);
        Assert.Equal("parsimony.report-damaged", disposed.Refusal!.Code);
        Assert.EndsWith(ParsimonyCommands.DamagedReportGuidance, disposed.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AStoredReportWithoutNotesIsDamaged()
    {
        AssertDamagedReportRefused(node => node["notes"] = null);
    }

    [Fact]
    public void AStoredReportFromBeforeNotesIsRefusedWithRerunGuidance()
    {
        var fwDataPath = CreateProject();
        var reportId = "report/damaged-parsimony";
        SaveReport(fwDataPath, reportId, ReportJson(node => node.Remove("notes"), null));

        var disposed = ParsimonyCommands.RecordDisposition(new RecordParsimonyDispositionFromFindingRequest(
            fwDataPath, "1.0", reportId, "finding-1", "keep", RecordTypeId, "draft"), TestActors.Person);

        Assert.False(disposed.Succeeded);
        Assert.Equal("parsimony.report-damaged", disposed.Refusal!.Code);
        Assert.EndsWith("Run the measure again for a new Report; this one cannot be read.", disposed.Refusal.Message,
            StringComparison.Ordinal);
    }

    private void AssertDamagedReportRefused(Action<JsonObject> damage, ParsimonyFinding[]? findings = null)
    {
        var fwDataPath = CreateProject();
        var reportId = "report/damaged-parsimony";
        SaveReport(fwDataPath, reportId, ReportJson(damage, findings));

        var disposed = ParsimonyCommands.RecordDisposition(new RecordParsimonyDispositionFromFindingRequest(
            fwDataPath, "1.0", reportId, "finding-1", "keep", RecordTypeId, "draft"), TestActors.Person);
        Assert.False(disposed.Succeeded);
        Assert.Equal("parsimony.report-damaged", disposed.Refusal!.Code);
    }

    [Fact]
    public void EvidenceWithAnOlderSchemaIsRefusedWithRebuildGuidance()
    {
        Directory.CreateDirectory(_root);
        var evidencePath = Path.Combine(_root, "older-evidence.sqlite");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                   new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = evidencePath, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA application_id={EvidenceSchema.ApplicationId}; " +
                $"PRAGMA user_version={EvidenceSchema.Version - 1};";
            command.ExecuteNonQuery();
        }

        var exception = Assert.Throws<InvalidDataException>(() => EvidenceWriter.Validate(evidencePath,
            "{}", new string('a', 64), "sha256:" + new string('3', 64)));
        Assert.Contains("Delete", exception.Message, StringComparison.Ordinal);
        Assert.Contains("run the measure again", exception.Message, StringComparison.Ordinal);
        Assert.EndsWith("Delete this Parsimony evidence and run the measure again; Motif rebuilds it.",
            exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AVersion4EvidenceFileWithItsPassesColumnIsRefusedWithRebuildGuidance()
    {
        Directory.CreateDirectory(_root);
        var evidencePath = Path.Combine(_root, "v4-evidence.sqlite");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                   new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = evidencePath, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA application_id={EvidenceSchema.ApplicationId}; PRAGMA user_version=4; " +
                "CREATE TABLE assessment_cases (assessment_id TEXT, case_key TEXT, attempts INTEGER, passes INTEGER);";
            command.ExecuteNonQuery();
        }

        var exception = Assert.Throws<InvalidDataException>(() => EvidenceWriter.Validate(evidencePath,
            "{}", new string('a', 64), "sha256:" + new string('3', 64)));
        Assert.EndsWith("Delete this Parsimony evidence and run the measure again; Motif rebuilds it.",
            exception.Message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _privateRoot.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static ParsimonyReportInputs Inputs(string bundleId = "bundle/stored-parsimony") => new(
        bundleId,
        new BaselineToken("project-identity", "sha256:" + new string('1', 64), "projection-v1",
            "2026-10-05T00:00:00Z", "sha256:" + new string('2', 64)),
        "baseline", null, "sha256:" + new string('3', 64),
        new ParsimonyArtifactDigest(4, new string('4', 64)),
        new ParsimonyArtifactDigest(1, new string('5', 64)), null, null, []);

    private const string RecordTypeId = "AAAAAAAAAAAAAAAAAAAAAA";

    private string CreateProject()
    {
        Directory.CreateDirectory(_root);
        var fwDataPath = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(fwDataPath, "project marker");
        return fwDataPath;
    }

    private static void SaveReport(string fwDataPath, string reportId, string reportJson)
    {
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(fwDataPath, "project");
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        new ReportRepository(database).Save(new ReportRecord(reportId, null, null,
            reportJson, "{}", "parsimony", "Stored recommendation."));
    }

    private static string ReportJson(Action<JsonObject>? damage, ParsimonyFinding[]? findings)
    {
        var response = new ParsimonyReportResponse("report/damaged-parsimony", Inputs(), findings ?? [],
            "Stored recommendation.")
        {
            Notes = [],
            JoinQuality = new ParsimonyJoinQuality("default-selection", false, 0, 0, 0, 0, 0, 0, 0,
                null, null, null, null, null),
        };
        var node = JsonSerializer.SerializeToNode(response, new JsonSerializerOptions(JsonSerializerDefaults.Web))!
            .AsObject();
        damage?.Invoke(node);
        return node.ToJsonString();
    }

    private static ParsimonyFinding Finding() => new("finding-1", "measure-1", ParsimonyAxis.Parsimony,
        ParsimonyTier.Static, new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Project, "project"), null,
        new ParsimonyMeasureNumber(1, 2, "case"),
        new ParsimonyMeasureThreshold(ParsimonyThresholdOperator.GreaterThan, 1.0, "v1"),
        "digest", [], "recipe-link", [], ParsimonyVerification.NotRun);
}
