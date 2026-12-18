using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Issue 398: a stored Parsimony Report over the 8 KB read budget is cut on every read route, and <c>--out</c> keeps all of it.</summary>
public sealed class ParsimonyReportBudgetTests : IDisposable
{
    private const int Findings = 200;

    private readonly string _root = MachineScope.Scratch(nameof(ParsimonyReportBudgetTests),
        Guid.NewGuid().ToString("N"));

    private readonly IDisposable _privateRoot;

    public ParsimonyReportBudgetTests() => _privateRoot = PrivateManagedRoot.Use(_root);

    public void Dispose()
    {
        _privateRoot.Dispose();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ShowCutsAReportOverTheBudgetAndOutWritesEveryFinding()
    {
        var fwDataPath = CreateProject();
        SaveReport(fwDataPath, "report/big", "bundle/big", "2026-10-01T09:00:00.0000000+00:00");

        var shown = ParsimonyCommands.Show(new ShowParsimonyReportRequest(fwDataPath, "1.0", "report/big"), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        AssertCut(shown.Value!, "report/big");

        var file = Path.Combine(_root, "whole.json");
        var written = ParsimonyCommands.Show(new ShowParsimonyReportRequest(fwDataPath, "1.0", "report/big", file), TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        Assert.Equal(Findings, written.Value!.Out!.Rows);
        var whole = JsonSerializer.Deserialize<ParsimonyReportResponse>(File.ReadAllText(file),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(Findings, whole.Findings.Count);
    }

    [Fact]
    public void AWaitedReportAndAWaitedSetOverTheBudgetAreCutTheSameWay()
    {
        var fwDataPath = CreateProject();
        var jobId = CompleteJob(fwDataPath, "report/first", "report/second");

        var set = ParsimonyReportBudget.Bound(ParsimonyCommands.WaitAll(
            new WaitForParsimonyReportSetRequest(fwDataPath, "1.0", jobId, TimeSpan.FromSeconds(5))));

        Assert.True(set.Succeeded, set.Refusal?.Message);
        Assert.True(ReadBudget.EmittedBytes(set.Value!) <= ReadBudget.Bytes);
        Assert.Equal(["report/first", "report/second"], set.Value!.Reports.Select(report => report.ReportId));
        Assert.All(set.Value.Reports, report =>
        {
            Assert.Equal(Findings, report.FindingsTotal);
            Assert.Equal(Findings - report.Findings.Count, report.FindingsOmitted);
            Assert.True(report.FindingsOmitted > 0);
            Assert.Contains($"parsimony show {report.ReportId} --out", report.NextStep);
        });

        var singleJob = CompleteJob(fwDataPath, "report/third");
        var single = ParsimonyReportBudget.Bound(ParsimonyCommands.Wait(
            new WaitForParsimonyReportRequest(fwDataPath, "1.0", singleJob, TimeSpan.FromSeconds(5))));
        Assert.True(single.Succeeded, single.Refusal?.Message);
        AssertCut(single.Value!, "report/third");
    }

    [Fact]
    public void AReportThatFitsIsReturnedWhole()
    {
        var response = Report("report/small", "bundle/small", 2);

        Assert.Same(response, ParsimonyReportBudget.Bound(response));
    }

    private static void AssertCut(ParsimonyReportResponse report, string reportId)
    {
        Assert.True(ReadBudget.EmittedBytes(report) <= ReadBudget.Bytes);
        Assert.Equal(Findings, report.FindingsTotal);
        Assert.NotEmpty(report.Findings);
        Assert.Equal(Findings - report.Findings.Count, report.FindingsOmitted);
        Assert.True(report.FindingsOmitted > 0);
        Assert.Equal(0, report.NotesOmitted);
        Assert.Contains($"parsimony show {reportId} --out <file>", report.NextStep);
        Assert.Contains("parsimony view parsimony-active-findings", report.NextStep);
    }

    private string CompleteJob(string fwDataPath, params string[] reportIds)
    {
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(fwDataPath, "project");
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ReportRepository(database);
        var created = DateTimeOffset.Parse("2026-10-01T09:00:00Z");
        foreach (var reportId in reportIds)
        {
            Save(repository, Report(reportId, "bundle/shared", Findings), created.ToString("O"));
            created = created.AddSeconds(1);
        }
        var key = ProjectWorkspaceKey.Compute(project);
        var now = SIL.Motif.Worker.Jobs.JobTimestamp.FormatUtc(DateTimeOffset.UtcNow);
        var jobs = new SIL.Motif.Worker.Jobs.JobRepository(database);
        var jobId = jobs.Create(SIL.Motif.Contract.Ids.CanonicalId.Mint("job/").Value, key,
            ParsimonyJobHandler.JobKind, "{}", now).JobId;
        var claims = new SIL.Motif.Worker.Jobs.JobClaims(database);
        var claimed = claims.Claim(key, "budget-test", now, TimeSpan.FromMinutes(5))!;
        var ids = string.Join(",", reportIds.Select(id => $"\"{id}\""));
        Assert.True(claims.Finish(jobId, claimed.ClaimToken!, SIL.Motif.Contract.Jobs.JobStatus.Completed,
            SIL.Motif.Contract.Jobs.JobFailureCategory.None, $"{{\"reportIds\":[{ids}],\"bundleId\":\"bundle/shared\"}}"));
        return jobId;
    }

    private string CreateProject()
    {
        Directory.CreateDirectory(_root);
        var fwDataPath = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(fwDataPath, "project marker");
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(fwDataPath, "project");
        using (MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                   MotifSchema.CurrentSchema, new Version(1, 0))) { }
        return fwDataPath;
    }

    private static void SaveReport(string fwDataPath, string reportId, string bundleId, string created)
    {
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(fwDataPath, "project");
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        Save(new ReportRepository(database), Report(reportId, bundleId, Findings), created);
    }

    private static void Save(ReportRepository repository, ParsimonyReportResponse response, string created) =>
        repository.Save(new ReportRecord(response.ReportId, null, null,
            JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "{}",
            "parsimony", response.Text, created));

    private static ParsimonyReportResponse Report(string reportId, string bundleId, int findings) =>
        new(reportId, Inputs(bundleId), [.. Enumerable.Range(1, findings).Select(Finding)], "Stored recommendation.")
        {
            JoinQuality = new ParsimonyJoinQuality("default-selection", false, 0, 0, 0, 0, 0, 0, 0, null, null, null, null, null),
            Notes = [],
        };

    private static ParsimonyReportInputs Inputs(string bundleId) => new(
        bundleId,
        new BaselineToken("project-identity", "sha256:" + new string('1', 64), "projection-v1",
            "2026-10-05T00:00:00Z", "sha256:" + new string('2', 64)),
        "baseline", null, "sha256:" + new string('3', 64),
        new ParsimonyArtifactDigest(4, new string('4', 64)),
        new ParsimonyArtifactDigest(1, new string('5', 64)), null, null, []);

    private static ParsimonyFinding Finding(int number) => new($"finding-{number}", "measure-1", ParsimonyAxis.Parsimony,
        ParsimonyTier.Static, new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Project, "project"), null,
        new ParsimonyMeasureNumber(1, 2, "case"),
        new ParsimonyMeasureThreshold(ParsimonyThresholdOperator.GreaterThan, 1.0, "v1"),
        "digest", [], "recipe-link", [], ParsimonyVerification.NotRun);
}
