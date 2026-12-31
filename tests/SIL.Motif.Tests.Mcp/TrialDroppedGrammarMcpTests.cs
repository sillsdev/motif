using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>What the MCP Trial answers say about templates the parser dropped.</summary>
public sealed class TrialDroppedGrammarMcpTests
{
    [Fact]
    public void TheTrialToolSaysTheGrammarWasDroppedWithinTheByteBudget()
    {
        var root = MachineScope.UniqueScratch("motif-dropped-");
        Directory.CreateDirectory(root);
        try
        {
            using var managed = PrivateManagedRoot.Use(root);
            using var fixture = new SqliteProjectFixture();
            const string job = "job/dropped";
            var proposal = "";
            var key = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
            {
                proposal = ProposalCompareExports.AddTrial(database, located,
                    [new ProposalCompareExports.FormSpec("same", [8], [8])], jobId: job);
                ProposalCompareExports.RecordCurrentBaseline(database, located);
                ProposalCompareExports.RecordDroppedGrammar(database, job, ProposalCompareExports.ManyEmptiedTemplates());
                return CommandOutcome<string>.Success(ProjectWorkspaceKey.Compute(located));
            }).Value!;
            var managedRoot = RunnerOptions.ResolveRoot();
            using (var machine = MachineDatabase.Open(managedRoot))
                new KnownProjectRegistry(machine).Record(key, fixture.Project, DateTimeOffset.UtcNow);
            var context = new ServerContext(fixture.Project, MotifProductVersion.CurrentText,
                new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)), new ActivityLog(),
                ToolProfile.Load("full"), TextWriter.Null).ForActor(TestActors.Mcp);

            var tool = TrialReviewTools.ReadJob(context, proposal, job, TimeSpan.FromSeconds(30));

            Assert.Null(tool.Refusal);
            var summary = tool.Value!.ToJsonString();
            Assert.True(Encoding.UTF8.GetByteCount(summary) <= ProposalTrialRequest.BudgetBytes, summary);
            Assert.Equal("dropped-grammar", (string?)tool.Value["gate"]!["state"]);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void TheReportResourceCarriesTheDroppedGrammar()
    {
        var root = MachineScope.UniqueScratch("motif-dropped-resource-");
        Directory.CreateDirectory(root);
        try
        {
            using var managed = PrivateManagedRoot.Use(root);
            using var fixture = new ReviewAcceptanceFixture();
            var recorded = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, _) =>
            {
                ProposalCompareExports.RecordDroppedGrammar(database, "job/acceptance", ProposalCompareExports.ManyEmptiedTemplates());
                return CommandOutcome<string>.Success("");
            });
            Assert.True(recorded.Succeeded, recorded.Refusal?.Message);
            var managedRoot = RunnerOptions.ResolveRoot();
            using (var machine = MachineDatabase.Open(managedRoot))
                new KnownProjectRegistry(machine).Record(fixture.ProjectKey, fixture.Project, DateTimeOffset.UtcNow);

            var resource = ReviewReportResources.Read(
                $"motif://projects/{fixture.ProjectKey}/trial-reports/{Uri.EscapeDataString(fixture.Report)}", MotifProductVersion.CurrentText, managedRoot);
            var text = ((ModelContextProtocol.Protocol.TextResourceContents)resource.Contents[0]).Text;

            Assert.NotEmpty(JsonNode.Parse(text)!["report"]!["droppedGrammar"]!["introduced"]!.AsArray());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }
}
