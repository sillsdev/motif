using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary><c>motif_proposal_trial</c> takes the declarations of <c>proposal trial --refresh-report</c> under the same rules.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ProposalTrialDeclarationParityTests(PristineProjectFixture pristine)
{
    private const string Proposal = "00000000-0000-4000-8000-000000000001";

    [Theory]
    [InlineData(false, "expect_capped")]
    [InlineData(true, "expect_capped")]
    [InlineData(true, "expect_gold_doubled")]
    public async Task ARefusedDeclarationReadsAsItDoesInTheSharedCommand(bool refresh, string argument)
    {
        var projectPath = pristine.CopyProjectFile();
        using var privateRoot = PrivateManagedRoot.UseTemporary("SIL.Motif.Tests.ReadTools");
        var managedRoot = RunnerOptions.ResolveRoot();
        using (var machine = MachineDatabase.Open(managedRoot))
            new KnownProjectRegistry(machine).Record(ProjectWorkspaceKey.Compute(
                new SIL.Motif.Contract.Projects.ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath))),
                projectPath, DateTimeOffset.UtcNow);
        var context = new ServerContext(projectPath, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null).ForActor(TestActors.Mcp);
        var tool = AgentTools.All.Single(item => item.Name == "motif_proposal_trial");
        var missing = Path.Combine(Path.GetDirectoryName(projectPath)!, "absent.txt");
        var arguments = new JsonObject { ["proposal_id"] = Proposal, ["project"] = projectPath, ["refresh_report"] = refresh, [argument] = missing };

        var outcome = await tool.Run(context, new ToolArgs(arguments, tool.ArgumentNames), CancellationToken.None);

        var request = new ProposalTrialRequest(projectPath, Proposal, RefreshReport: refresh,
            ExpectCapped: argument == "expect_capped" ? missing : null,
            ExpectGoldDoubled: argument == "expect_gold_doubled" ? missing : null);
        var shared = ProposalTrialReads.Run(request, TestActors.Mcp);
        Assert.False(shared.Succeeded);
        Assert.Contains(refresh ? "--" + argument.Replace('_', '-') : "--refresh-report", shared.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal((shared.Refusal.Code, shared.Refusal.Message), (outcome.Refusal?.Code, outcome.Refusal?.Message));
    }
}
