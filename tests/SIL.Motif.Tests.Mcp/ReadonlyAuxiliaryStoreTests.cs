using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class ReadonlyAuxiliaryStoreTests(PristineProjectFixture pristine)
{
    [Fact]
    public void StoredTrialReportReadDoesNotRecreateAMissingUseLease()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var request = new SIL.Motif.Contract.Requests.ProposalTrialRequest(fixture.Project, fixture.Proposal, ReportId: fixture.Report);
        var before = SIL.Motif.Commands.Review.ProposalTrialReads.Run(request, TestActors.Person);
        Assert.True(before.Succeeded, before.Refusal?.Message);
        Assert.Equal("report", System.Text.Json.Nodes.JsonNode.Parse(before.Value!.Json)!["state"]!.GetValue<string>());
        var files = RemoveLeaseAndSnapshot(fixture.Project);

        var result = SIL.Motif.Commands.Review.ProposalTrialReads.Run(request, TestActors.Person);

        Assert.False(result.Succeeded);
        AssertUnchanged(fixture.Project, files);
    }

    [Fact]
    public async Task StoredAssessmentPagesDoNotRecreateAMissingUseLease()
    {
        var projectPath = pristine.CopyProjectFile();
        SeedAssessments(projectPath);
        var tool = AgentTools.All.Single(item => item.Name == "motif_assess");
        var arguments = new JsonObject { ["assessment"] = "before", ["limit"] = 1 };
        var args = new ToolArgs(arguments, tool.ArgumentNames);
        var context = Context(projectPath, Path.GetDirectoryName(projectPath)!);
        var before = await tool.Run(context, args, CancellationToken.None);
        Assert.Null(before.Refusal);
        Assert.Single(before.Value!["words"]!.AsArray());
        var files = RemoveLeaseAndSnapshot(projectPath);

        var result = await tool.Run(context, args, CancellationToken.None);

        Assert.NotNull(result.Refusal);
        AssertUnchanged(projectPath, files);
    }

    [Fact]
    public async Task AStoredAssessmentGoesWholeToTheFileOutNames()
    {
        var projectPath = pristine.CopyProjectFile();
        SeedAssessments(projectPath);
        var tool = AgentTools.All.Single(item => item.Name == "motif_assess");
        var outPath = Path.Combine(MachineScope.TempRoot, "motif-out", Guid.NewGuid().ToString("N") + ".json");
        var arguments = new JsonObject { ["assessment"] = "before", ["out"] = outPath };
        var context = Context(projectPath, Path.GetDirectoryName(projectPath)!).ForActor(Actor.Agent("test"));
        try
        {
            var result = await tool.Run(context, new ToolArgs(arguments, tool.ArgumentNames), CancellationToken.None);

            Assert.Null(result.Refusal);
            Assert.Equal(1, result.Value!["out"]!["rows"]!.GetValue<int>());
            Assert.Null(result.Value!["words"]);
            var written = JsonNode.Parse(File.ReadAllText(outPath))!;
            Assert.Equal("first", written["words"]![0]!["word"]!.GetValue<string>());

            var unpaired = new JsonObject { ["assessment"] = "before", ["force"] = true };
            var refused = await Assert.ThrowsAsync<ToolArgumentException>(async () =>
                await tool.Run(context, new ToolArgs(unpaired, tool.ArgumentNames), CancellationToken.None));
            Assert.Contains("out", refused.Message, StringComparison.Ordinal);
        }
        finally { File.Delete(outPath); }
    }

    [Fact]
    public void BaselineReadDoesNotRecreateAMissingUseLease()
    {
        using var project = new WalkthroughProject(pristine);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.FwDataPath));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        using var readers = new BaselineReadSession(path => BaselineReadCache.Open(path));
        var before = BaselineReads.Read(project.FwDataPath,
            cache => new JsonObject { ["entries"] = cache.ServiceLocator.GetInstance<ILexEntryRepository>().Count }, readers);
        Assert.True(before.Succeeded, before.Refusal?.Message);
        Assert.True(before.Value!["entries"]!.GetValue<int>() > 0);
        var files = RemoveLeaseAndSnapshot(project.FwDataPath);
        var readProject = false;

        var result = BaselineReads.Read(project.FwDataPath, _ =>
        {
            readProject = true;
            return new JsonObject();
        }, readers);

        Assert.False(result.Succeeded);
        Assert.False(readProject);
        AssertUnchanged(project.FwDataPath, files);
    }

    private static void SeedAssessments(string projectPath)
    {
        var words = new[] { "first" };
        AssessedWord[] before = [new("first", "analysed", [])];
        AssessedWord[] after = [new("first", "no-analysis", [])];
        var stored = ProjectStoreCommand.Run(projectPath, "1.0", (database, _) =>
        {
            NewAssessmentRecord Record(string id, string kind, string scopeJson, IReadOnlyList<AssessedWord> rows) =>
                new(id, null, null, "fixture", kind, scopeJson, "scope",
                    new AssessmentSubject.Words(Selection.Create("fixture", words), "none", "1"),
                    "{}", "outcome", "semantic", "grammar", "model", "trial-difference/v1", 0,
                    new AssessmentRecordMaterial.Words(rows));
            new AssessmentRepository(database).RecordBatch([Record("before", "Correctness", "{}", before),
                Record("after", "Correctness", "{}", after)]);
            return CommandOutcome<JsonObject>.Success(new JsonObject());
        });
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
    }

    private static ServerContext Context(string projectPath, string root) => new(projectPath, "1.0",
        new NoRunnerLauncher(new JobRunnerLaunchOptions(root, null)), new ActivityLog(), ToolProfile.Builtin,
        TextWriter.Null);

    private static Dictionary<string, byte[]> RemoveLeaseAndSnapshot(string projectPath)
    {
        var lease = Path.ChangeExtension(projectPath, ".motif.db") + ".use.lock";
        Assert.True(File.Exists(lease));
        File.Delete(lease);
        return Snapshot(projectPath);
    }

    private static Dictionary<string, byte[]> Snapshot(string projectPath) => Directory
        .EnumerateFiles(Path.GetDirectoryName(projectPath)!, "*", SearchOption.AllDirectories)
        .Where(path => !path.EndsWith("-wal", StringComparison.Ordinal) && !path.EndsWith("-shm", StringComparison.Ordinal))
        .ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal);

    private static void AssertUnchanged(string projectPath, IReadOnlyDictionary<string, byte[]> before)
    {
        var after = Snapshot(projectPath);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, bytes) in before) Assert.Equal(bytes, after[path]);
    }
}
