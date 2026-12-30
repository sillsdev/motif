using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The progress read called with <c>since</c> through the server answers with the recorded Proposal events.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ProgressSinceToolTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task TheProgressToolCalledWithSinceListsTheEventsFromThatDateAndNoMeasures()
    {
        var path = pristine.CopyProjectFile();
        var seeded = ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            foreach (var (proposalId, day) in new[] { ("proposal/early", 1), ("proposal/late", 3) })
                ProgressEventStore.TryAppend(connection, transaction,
                    new ProgressEvent { ProposalId = proposalId, Outcome = ProgressOutcome.Discarded },
                    new DateTimeOffset(2026, 3, day, 9, 0, 0, TimeSpan.Zero),
                    exception => Assert.Fail(exception.ToString()));
            transaction.Commit();
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        using (var machine = SIL.Motif.Host.Store.MachineDatabase.Open(SIL.Motif.Worker.RunnerOptions.ResolveRoot()))
            new SIL.Motif.Host.Store.KnownProjectRegistry(machine).Record(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(
                new SIL.Motif.Contract.Projects.ProjectLocator(path, "project")), path, DateTimeOffset.UtcNow);
        var context = new ServerContext(path, "1.0",
            new NoRunnerLauncher(new JobRunnerLaunchOptions(SIL.Motif.Worker.RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);

        var result = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")),
            "motif_grammar_progress", new Dictionary<string, JsonElement>
            {
                ["project"] = JsonSerializer.SerializeToElement(path),
                ["since"] = JsonSerializer.SerializeToElement("2026-03-02"),
            }, CancellationToken.None);

        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.True(result.IsError != true, text);
        var answer = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!["result"]!;
        Assert.Equal(["proposal/late"], answer["events"]!.AsArray().Select(row => row!["proposalId"]!.GetValue<string>()));
        Assert.Equal(1, answer["eventsTotal"]!.GetValue<int>());
        Assert.Empty(answer["measures"]!.AsArray());
    }
}
