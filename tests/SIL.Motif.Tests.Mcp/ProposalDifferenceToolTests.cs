using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class ProposalDifferenceToolTests
{
    private static string SourceValidatedProfile() =>
        Path.Combine(AppContext.BaseDirectory, "profiles", "source-validated.json");

    [Fact]
    public void OneProduceToolOffersBothReferencesAndTheOldSourceValidatedToolIsGone()
    {
        var all = MotifMcpServer.Expose(ToolProfile.Load("full"));
        var optIn = MotifMcpServer.Expose(ToolProfile.Load(SourceValidatedProfile()));

        var produce = all.Single(tool => tool.Name == "motif_difference_produce");
        var properties = (System.Text.Json.Nodes.JsonObject)produce.Tool.InputSchema["properties"]!;
        Assert.Equal(["human", "source-validated"],
            properties["reference"]!["enum"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray());
        Assert.DoesNotContain(all, tool => tool.Name == "motif_difference_produce_source_validated");
        Assert.DoesNotContain(optIn, tool => tool.Name == "motif_difference_produce_source_validated");
        Assert.Contains(optIn, tool => tool.Name == "motif_difference_produce");
    }

    [Fact]
    public async Task TheProduceToolPassesTheSourceValidatedReferenceToTheCommand()
    {
        var directory = Path.Combine(Path.GetTempPath(), "motif-proposal-difference-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var privateRoot = PrivateManagedRoot.Use(directory);
        var project = Path.Combine(directory, "project.fwdata");
        File.WriteAllText(project, "");
        var seen = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        var original = AgentTools.ProduceDifference;
        AgentTools.ProduceDifference = (request, reference) =>
        {
            seen[request.ProposalId] = reference;
            return original(request, reference);
        };
        try
        {
            using (var machine = MachineDatabase.Open(RunnerOptions.ResolveRoot()))
                new KnownProjectRegistry(machine).Record(ProjectWorkspaceKey.Compute(
                    new ProjectLocator(project, "project")), project, DateTimeOffset.UtcNow);
            var profile = ToolProfile.Load(SourceValidatedProfile());
            var context = new ServerContext(project, "1.0", new NoRunnerLauncher(
                new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)), new ActivityLog(),
                profile, TextWriter.Null);
            var arguments = new Dictionary<string, JsonElement>
            {
                ["project"] = JsonSerializer.SerializeToElement(project),
                ["proposal"] = JsonSerializer.SerializeToElement("proposal/none-for-reference"),
                ["text"] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString()),
                ["reference"] = JsonSerializer.SerializeToElement("source-validated"),
            };

            var result = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(profile),
                "motif_difference_produce", arguments, CancellationToken.None);

            Assert.True(result.IsError);
            Assert.Equal("difference.invalid-proposal", result.StructuredContent!.Value.GetProperty("code").GetString());
            Assert.Equal("source-validated", seen["proposal/none-for-reference"]);
        }
        finally
        {
            AgentTools.ProduceDifference = original;
            Directory.Delete(directory, true);
        }
    }
}
