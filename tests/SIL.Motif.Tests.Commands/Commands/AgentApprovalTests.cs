using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An agent's compose call never stages the default user's evaluation or a Source occurrence approval, whichever verb makes it.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AgentApprovalTests(PristineProjectFixture pristine) : SourceApprovalTestBase(pristine)
{
    private const string OccurrenceVerb = "compose-set-occurrence-approval";
    private const string DecisionVerb = "compose-edit-analysis-decision";
    private static int _drafts;

    private static string Version => MotifProductVersion.CurrentText;

    private static string Occurrence(World world) => JsonSerializer.Serialize(new
    {
        source = "WEB", anchor = "MAT 1:1#2", action = "Approve", analysis = world.LampA.Value,
    });

    private static string StoredAnalysis(World world) => JsonSerializer.Serialize(new { decision = "approve", analysis = world.LampA.Value });

    private static CommandOutcome<object> Erase<T>(CommandOutcome<T> outcome) where T : class =>
        outcome.Succeeded ? CommandOutcome<object>.Success(outcome.Value!) : CommandOutcome<object>.Refused(outcome.Refusal!);

    private static CommandOutcome<object> Run(string route, World world, string verb, string intent, bool autonomous)
    {
        var draft = "approval-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "Approvals")).Succeeded);
        switch (route)
        {
            case "compose":
                using (var document = JsonDocument.Parse(intent))
                    return Erase(ProposalCommands.Compose(new ComposeRequest(world.Path, Version, draft,
                        [new ComposeStepRequest(verb, document.RootElement.Clone())], null, autonomous)));
            case "batch":
                return Erase(ProposalCommands.ComposeBatch(new ComposeBatchRequest(world.Path, Version, draft,
                    "{\"intents\":[{\"verb\":\"" + verb + "\",\"intent\":" + intent + "}]}", null, false, autonomous)));
            default:
                return Erase(ProposalCommands.ComposeIntent(new ComposeIntentRequest(world.Path, Version, draft, verb, intent, null, autonomous)));
        }
    }

    [Theory]
    [InlineData("compose", OccurrenceVerb)]
    [InlineData("batch", OccurrenceVerb)]
    [InlineData("intent", OccurrenceVerb)]
    [InlineData("compose", DecisionVerb)]
    [InlineData("batch", DecisionVerb)]
    [InlineData("intent", DecisionVerb)]
    public void AnAutonomousCallRefusesAnApprovalOnEveryRouteWhateverVerbMakesIt(string route, string verb)
    {
        var world = World_();

        var result = Run(route, world, verb, verb == OccurrenceVerb ? Occurrence(world) : StoredAnalysis(world), autonomous: true);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, result.Refusal!.Code);
    }

    [Theory]
    [InlineData(OccurrenceVerb)]
    [InlineData(DecisionVerb)]
    public void ACallThatCameInOverMcpIsAnAgentsEvenWhenTheRequestSaysPerson(string verb)
    {
        var world = World_();

        using var mcp = CallerIdentity.Enter(CallerIdentity.McpPrefix + "lane/agent/session");
        var result = Run("batch", world, verb, verb == OccurrenceVerb ? Occurrence(world) : StoredAnalysis(world), autonomous: false);

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, result.Refusal?.Code);
    }

    [Theory]
    [InlineData(OccurrenceVerb)]
    [InlineData(DecisionVerb)]
    public void APersonStillStagesTheApproval(string verb)
    {
        var world = World_();

        var result = Run("intent", world, verb, verb == OccurrenceVerb ? Occurrence(world) : StoredAnalysis(world), autonomous: false);

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
    }

    [Fact]
    public void TheTypedDecisionVerbRefusesAnAutonomousApprovalAndAnAmbientCliAgent()
    {
        var world = World_();
        var draft = "typed-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "Typed")).Succeeded);

        var autonomous = ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, draft, StoredAnalysis(world), Autonomous: true));
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, autonomous.Refusal?.Code);

        using (CallerIdentity.EnterAutonomousCli())
            Assert.Equal(RefusalCodes.ComposeApprovePersonOnly,
                ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, draft, StoredAnalysis(world))).Refusal?.Code);
        using (CallerIdentity.Enter(CallerIdentity.McpPrefix + "lane/agent/session"))
            Assert.Equal(RefusalCodes.ComposeApprovePersonOnly,
                ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, draft, StoredAnalysis(world))).Refusal?.Code);
        Assert.True(ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, draft, StoredAnalysis(world))).Succeeded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAgentsRecordImportCannotWriteTheApprovalsField(bool mcp)
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Applied(world.Path);
        var file = Path.Combine(world.Folder, "items.fw.md");
        var exported = SIL.Motif.Commands.Records.RecordExportCommand.Run(new(world.Path, file, Kind: "lists/item", All: true));
        Assert.True(exported.Succeeded, exported.Refusal?.Message);
        var files = Directory.Exists(file) ? Directory.GetFiles(file) : [file];
        var forged = 0;
        foreach (var path in files)
        {
            var text = File.ReadAllText(path);
            var edited = System.Text.RegularExpressions.Regex.Replace(text, @"(custom-CmPossibility-MotifApprovals[^\n]*?:\s*)[^\n]*",
                "$1forged-approval-row");
            if (edited == text) continue;
            File.WriteAllText(path, edited);
            forged++;
        }
        Assert.True(forged > 0, "the export should list the approvals row");

        using var caller = mcp ? CallerIdentity.Enter(CallerIdentity.McpPrefix + "lane/agent/session") : null;
        var imported = SIL.Motif.Commands.Records.RecordImportCommand.Run(Directory.Exists(file)
            ? new RecordImportRequest(world.Path, null, DirPath: file, Autonomous: !mcp)
            : new RecordImportRequest(world.Path, file, Autonomous: !mcp));

        var plan = imported.Value;
        var stagedAnything = plan is not null && (plan.OperationCount > 0 || plan.Dir?.Updated > 0);
        Assert.False(stagedAnything, "a forged approvals row must stage nothing");
    }
}
