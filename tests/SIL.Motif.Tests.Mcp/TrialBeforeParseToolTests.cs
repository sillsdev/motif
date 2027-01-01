using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Output;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>What <c>motif_trial</c> says before the changed grammar is parsed, through the tool itself.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class TrialBeforeParseToolTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task TheFirstAnswerCountsTheOpenWordsAndTheyAreSentBeforeTheTrialEnds()
    {
        using var files = new WalkthroughProject(pristine);
        var (context, proposal, tool) = Ready(files, gold: true);
        var sent = new List<(string Text, int TrialsEnded)>();
        var heard = context.ForCall(TestActors.Mcp, line => sent.Add((line.Text, Trials(files.FwDataPath)
            .Count(job => JobStateMachine.IsTerminal(job.Status)))));

        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        var outcome = await tool.Run(heard,
            new ToolArgs(new JsonObject { ["proposal"] = proposal }, tool.ArgumentNames), CancellationToken.None);

        Assert.Null(outcome.Refusal);
        var said = outcome.Value!["openWords"]?.GetValue<string>();
        // Alpha and beta of the gold set, and the seeded text's approved word.
        Assert.StartsWith("3 approved or gold words have no reading", said, StringComparison.Ordinal);
        Assert.Contains("motif proposal trial", said, StringComparison.Ordinal);
        Assert.Contains("--select open", said, StringComparison.Ordinal);
        Assert.Equal((said!, 0), Assert.Single(sent, line => line.Text == said));
    }

    private static IReadOnlyList<JobRecord> Trials(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return new JobRepository(database).ListByProjectAndKind(
            ProjectWorkspaceKey.Compute(Locator(path)), JobCommands.TrialKind);
    }

    [Fact]
    public async Task ABadDeclarationLineIsRefusedWithTheMeantIdAndNoJobIsLeft()
    {
        using var files = new WalkthroughProject(pristine);
        var (context, proposal, tool) = Ready(files, gold: false);
        var allomorph = files.Seed.FirstLexemeFormId;

        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        var outcome = await tool.Run(context, new ToolArgs(new JsonObject
        {
            ["proposal"] = proposal,
            ["expect_lost_reading"] = new JsonArray("talked\tintended", "@allomorph:" + allomorph + "\tintended"),
        }, tool.ArgumentNames), CancellationToken.None);

        Assert.Equal(RefusalCodes.TrialDeclarationLinesInvalid, outcome.Refusal?.Code);
        Assert.Contains("expect_lost_reading line 2:", outcome.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("@allomorph:" + CanonicalId.FromGuid(allomorph).Value, outcome.Refusal.Message,
            StringComparison.Ordinal);
        Assert.Empty(Trials(files.FwDataPath));
    }

    [Fact]
    public async Task AMistypedIdInTheSecondColumnOfTheListIsRefused()
    {
        using var files = new WalkthroughProject(pristine);
        var (context, proposal, tool) = Ready(files, gold: false);
        var motifId = CanonicalId.FromGuid(files.Seed.FirstLexemeFormId).Value;

        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        var outcome = await tool.Run(context, new ToolArgs(new JsonObject
        {
            ["proposal"] = proposal,
            ["expect_loss"] = new JsonArray("talked\t" + motifId, "talked\t0123456789abcdef",
                "talked\tcounterrevolutionaries", "talked\tthe old reading was wrong"),
        }, tool.ArgumentNames), CancellationToken.None);

        Assert.Equal(RefusalCodes.TrialDeclarationLinesInvalid, outcome.Refusal?.Code);
        var message = outcome.Refusal!.Message;
        Assert.StartsWith("2 declaration lines ", message, StringComparison.Ordinal);
        Assert.Contains("expect_loss line 1:", message, StringComparison.Ordinal);
        Assert.Contains("expect_loss line 2:", message, StringComparison.Ordinal);
        Assert.Empty(Trials(files.FwDataPath));
    }

    private static ProjectLocator Locator(string path) =>
        new(Path.GetFullPath(path), Path.GetFileNameWithoutExtension(path));

    // A captured project and a one-change Draft; with gold, a declared set of two words with no reading.
    private (ServerContext, string, AgentTool) Ready(WalkthroughProject files, bool gold)
    {
        var path = files.FwDataPath;
        if (gold)
        {
            string vernacular;
            using (var cache = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadPrivateCache(path))
                vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            string Line(string id, string word) => "{\"caseId\":\"" + id + "\",\"word\":\"" + word +
                "\",\"writingSystemId\":\"" + vernacular +
                "\",\"source\":{\"citation\":\"list\"},\"expectationRefs\":[]}\n";
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "gold.jsonl"),
                "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n" + Line("a", "alpha") +
                Line("b", "beta"));
            File.WriteAllText(ProjectConfigurationReader.PathFor(Locator(path)),
                "[gate]\nword-sets = [\"good\"]\n" +
                "[[review-word-set]]\nid = \"good\"\nname = \"Good\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n");
        }
        var parser = FakeParser.CopyReportingVersion(Path.Combine(files.ManagedRoot, "parser"), "0.50.0");
        FakeParser.BehaveBesideExecutable(parser, new { words = Array.Empty<object>() });
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), files.ManagedRoot).Succeeded);
        var created = ProposalCommands.New(new(path, MotifProductVersion.CurrentText, "before-parse",
            "A Draft with one change."), TestActors.Person);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, MotifProductVersion.CurrentText,
            "before-parse", CanonicalId.FromGuid(files.Seed.FirstSenseId).Value, "en", "measured gloss"),
            TestActors.Person).Succeeded);
        var context = new ServerContext(path, MotifProductVersion.CurrentText,
            new NoRunnerLauncher(new JobRunnerLaunchOptions(files.ManagedRoot, parser)), new ActivityLog(),
            ToolProfile.Builtin, TextWriter.Null, parser).ForActor(TestActors.Mcp);
        return (context, created.Value!.ProposalId, AgentTools.All.Single(item => item.Name == "motif_trial"));
    }
}
