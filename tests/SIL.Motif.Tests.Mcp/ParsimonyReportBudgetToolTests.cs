using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>Issue 398: <c>motif_parsimony_report</c> and a finished <c>motif_run_parsimony_measure</c> cut a Report over 8 KB, and <c>out</c> keeps all of it.</summary>
public sealed class ParsimonyReportBudgetToolTests : IDisposable
{
    private const int Findings = 200;

    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(ParsimonyReportBudgetToolTests),
        Guid.NewGuid().ToString("N"));

    private readonly IDisposable _privateRoot;

    public ParsimonyReportBudgetToolTests() => _privateRoot = PrivateManagedRoot.Use(_root);

    public void Dispose()
    {
        _privateRoot.Dispose();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task TheReportToolAndAFinishedMeasureRunReturnACutReportAndOutWritesItWhole()
    {
        var fwDataPath = CreateProjectWithReport("report/big");
        var jobId = CompleteJob(fwDataPath, "report/big");
        var context = new ServerContext(fwDataPath, "1.0", new NoRunnerLauncher(
            new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)), new ActivityLog(), ToolProfile.Load("full"),
            TextWriter.Null);
        var tools = MotifMcpServer.Expose(ToolProfile.Load("full"));

        var shown = await Call(context, tools, "motif_parsimony_report", new() { ["report_id"] = "report/big" });
        AssertCut(shown);

        var waited = await Call(context, tools, "motif_run_parsimony_measure",
            new() { ["measure_id"] = "P-adhoc-duplicate", ["job"] = jobId, ["wait_seconds"] = 5 });
        AssertCut(waited);

        var outFolder = Path.Combine(Path.GetTempPath(), "motif-out", "report-budget-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(outFolder, "whole.json");
        var written = await Call(context, tools, "motif_parsimony_report",
            new() { ["report_id"] = "report/big", ["out"] = file });
        Assert.Equal(Findings, written.GetProperty("out").GetProperty("rows").GetInt32());
        Assert.Equal(Findings, JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("findings").GetArrayLength());
        Directory.Delete(outFolder, true);
    }

    private static void AssertCut(JsonElement text)
    {
        Assert.True(text.GetRawText().Length <= ReadBudget.Bytes, text.GetRawText().Length.ToString());
        Assert.Equal(Findings, text.GetProperty("findingsTotal").GetInt32());
        var shown = text.GetProperty("findings").GetArrayLength();
        Assert.InRange(shown, 1, Findings - 1);
        Assert.Equal(Findings - shown, text.GetProperty("findingsOmitted").GetInt32());
        Assert.Contains("parsimony show report/big --out", text.GetProperty("nextStep").GetString());
    }

    private static async Task<JsonElement> Call(ServerContext context, IReadOnlyList<ExposedTool> tools, string tool,
        Dictionary<string, object> arguments)
    {
        var args = arguments.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value));
        args["project"] = JsonSerializer.SerializeToElement(context.ProjectPath);
        var result = await MotifMcpServer.CallAsync(context, tools, tool, args, CancellationToken.None);
        var body = string.Concat(result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(block => block.Text));
        Assert.True(result.IsError != true, body);
        var envelope = JsonDocument.Parse(body).RootElement;
        return envelope.TryGetProperty("result", out var inner) ? inner.Clone() : envelope.Clone();
    }

    private string CreateProjectWithReport(string reportId)
    {
        Directory.CreateDirectory(_root);
        var fwDataPath = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(fwDataPath, "project marker");
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), fwDataPath, "parsimony-budget");
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(fwDataPath, "project");
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var response = Report(reportId);
        new ReportRepository(database).Save(new ReportRecord(reportId, null, null,
            JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "{}",
            "parsimony", response.Text, "2026-10-01T09:00:00.0000000+00:00"));
        return fwDataPath;
    }

    private static string CompleteJob(string fwDataPath, string reportId)
    {
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(fwDataPath, "project");
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var key = ProjectWorkspaceKey.Compute(project);
        var now = SIL.Motif.Worker.Jobs.JobTimestamp.FormatUtc(DateTimeOffset.UtcNow);
        var jobs = new SIL.Motif.Worker.Jobs.JobRepository(database);
        var jobId = jobs.Create(SIL.Motif.Contract.Ids.CanonicalId.Mint("job/").Value, key,
            ParsimonyJobHandler.JobKind, "{}", now).JobId;
        var claims = new SIL.Motif.Worker.Jobs.JobClaims(database);
        var claimed = claims.Claim(key, "budget-test", now, TimeSpan.FromMinutes(5))!;
        Assert.True(claims.Finish(jobId, claimed.ClaimToken!, SIL.Motif.Contract.Jobs.JobStatus.Completed,
            SIL.Motif.Contract.Jobs.JobFailureCategory.None,
            $"{{\"reportIds\":[\"{reportId}\"],\"bundleId\":\"bundle/big\"}}"));
        return jobId;
    }

    private static ParsimonyReportResponse Report(string reportId) =>
        new(reportId, new ParsimonyReportInputs("bundle/big",
            new BaselineToken("project-identity", "sha256:" + new string('1', 64), "projection-v1",
                "2026-10-05T00:00:00Z", "sha256:" + new string('2', 64)),
            "baseline", null, "sha256:" + new string('3', 64),
            new ParsimonyArtifactDigest(4, new string('4', 64)),
            new ParsimonyArtifactDigest(1, new string('5', 64)), null, null, []),
            [.. Enumerable.Range(1, Findings).Select(number => new ParsimonyFinding($"finding-{number}", "measure-1",
                ParsimonyAxis.Parsimony, ParsimonyTier.Static,
                new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Project, "project"), null,
                new ParsimonyMeasureNumber(1, 2, "case"),
                new ParsimonyMeasureThreshold(ParsimonyThresholdOperator.GreaterThan, 1.0, "v1"),
                "digest", [], "recipe-link", [], ParsimonyVerification.NotRun))], "Stored recommendation.")
        {
            JoinQuality = new ParsimonyJoinQuality("default-selection", false, 0, 0, 0, 0, 0, 0, 0, null, null, null, null, null),
            Notes = [],
        };
}
