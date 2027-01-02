using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class AssessNoStoreToolTests
{
    [Fact]
    public void AssessToolExposesNoStoreBooleanWithoutRawFieldPrefix()
    {
        var tool = MotifMcpServer.Expose(ToolProfile.Load("full"))
            .Single(candidate => candidate.Name == "motif_assess");

        var properties = tool.Tool.InputSchema["properties"]!.AsObject();
        Assert.True(properties.ContainsKey("no_store"));
        Assert.Equal("boolean", properties["no_store"]!["type"]!.GetValue<string>());
        Assert.DoesNotContain("NoStore:", tool.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AssessToolRefusesCombiningNoStoreWithStoredAssessmentId()
    {
        var directory = MachineScope.UniqueScratch("motif-assess-no-store-mcp-");
        Directory.CreateDirectory(directory);
        using var privateRoot = PrivateManagedRoot.Use(directory);
        var project = Path.Combine(directory, "project.fwdata");
        File.WriteAllText(project, "");
        try
        {
            using (var machine = MachineDatabase.Open(RunnerOptions.ResolveRoot()))
                new KnownProjectRegistry(machine).Record(ProjectWorkspaceKey.Compute(
                    new ProjectLocator(project, "project")), project, DateTimeOffset.UtcNow);
            var context = new ServerContext(project, "1.0", new NoRunnerLauncher(
                new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)), new ActivityLog(),
                ToolProfile.Load("full"), TextWriter.Null);
            var result = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")),
                "motif_assess",
                new Dictionary<string, JsonElement>
                {
                    ["project"] = JsonSerializer.SerializeToElement(project),
                    ["assessment"] = JsonSerializer.SerializeToElement("assessment/00000000-0000-0000-0000-000000000001"),
                    ["no_store"] = JsonSerializer.SerializeToElement(true),
                }, CancellationToken.None);

            Assert.True(result.IsError);
            Assert.Equal(RefusalCodes.AssessNoStoreIncompatible,
                result.StructuredContent!.Value.GetProperty("code").GetString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
