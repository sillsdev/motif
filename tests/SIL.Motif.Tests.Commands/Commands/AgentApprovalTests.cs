using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An agent's compose call never stages the default user's evaluation or a Source occurrence approval, whichever verb makes it.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AgentApprovalTests : SourceApprovalTestBase
{
    private readonly PristineProjectFixture _fixture;

    public AgentApprovalTests(PristineProjectFixture pristine) : base(pristine) => _fixture = pristine;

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

    private static CommandOutcome<object> Run(string route, World world, string verb, string intent, bool autonomous, Actor actor)
    {
        var draft = "approval-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "Approvals"), actor).Succeeded);
        switch (route)
        {
            case "compose":
                using (var document = JsonDocument.Parse(intent))
                    return Erase(ProposalCommands.Compose(new ComposeRequest(world.Path, Version, draft,
                        [new ComposeStepRequest(verb, document.RootElement.Clone())], null, autonomous), actor));
            case "batch":
                return Erase(ProposalCommands.ComposeBatch(new ComposeBatchRequest(world.Path, Version, draft,
                    "{\"intents\":[{\"verb\":\"" + verb + "\",\"intent\":" + intent + "}]}", null, false, autonomous), actor));
            default:
                return Erase(ProposalCommands.ComposeIntent(new ComposeIntentRequest(world.Path, Version, draft, verb, intent, null, autonomous), actor));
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

        var result = Run(route, world, verb, verb == OccurrenceVerb ? Occurrence(world) : StoredAnalysis(world), autonomous: true, TestActors.Agent);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, result.Refusal!.Code);
    }

    [Theory]
    [InlineData(OccurrenceVerb)]
    [InlineData(DecisionVerb)]
    public void ACallThatCameInOverMcpIsAnAgentsEvenWhenTheRequestSaysPerson(string verb)
    {
        var world = World_();

        using var mcp = TestActors.Enter(CallerIdentity.McpPrefix + "lane/agent/session");
        var result = Run("batch", world, verb, verb == OccurrenceVerb ? Occurrence(world) : StoredAnalysis(world), autonomous: false, TestActors.Mcp);

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, result.Refusal?.Code);
    }

    [Theory]
    [InlineData(OccurrenceVerb)]
    [InlineData(DecisionVerb)]
    public void APersonStillStagesTheApproval(string verb)
    {
        var world = World_();

        var result = Run("intent", world, verb, verb == OccurrenceVerb ? Occurrence(world) : StoredAnalysis(world), autonomous: false, TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
    }

    // Guide verbs pass no agent argument, so only the caller identity turns the check on.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStepStagedWithNoAgentArgumentIsCheckedWhenTheCallerCameInOverMcp(bool overMcp)
    {
        var world = World_();
        var draft = "guide-route-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "Guide route"),
            overMcp ? TestActors.McpAs("lane/agent/session") : TestActors.Person).Succeeded);
        var approval = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            SIL.Motif.Runner.Operations.WfiAnalysisOperationKinds.AddRefEvaluations, target: world.LampA,
            after: JsonSerializer.SerializeToElement(new { }));
        var step = new ProposalCommands.ComposeStep(null, "guide-route", (_, _) => (JsonSerializer.SerializeToElement(new { }), [approval]));
        using var caller = overMcp ? TestActors.Enter(CallerIdentity.McpPrefix + "lane/agent/session") : null;

        var result = ProjectStoreCommand.Run(world.Path, Version, (database, project) =>
        {
            var staged = ProposalCommands.ComposeStepsIntoDraft(database, project, draft, [step],
                overMcp ? TestActors.McpAs("lane/agent/session") : TestActors.Person);
            return staged.Succeeded ? CommandOutcome<object>.Success(staged.Value!) : CommandOutcome<object>.Refused(staged.Refusal!);
        });

        if (overMcp) Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, result.Refusal?.Code);
        else Assert.NotEqual(RefusalCodes.ComposeApprovePersonOnly, result.Refusal?.Code);
    }

    [Fact]
    public void TheTypedDecisionVerbRefusesAnAutonomousApprovalAndAnAmbientCliAgent()
    {
        var world = World_();
        var draft = "typed-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "Typed"), TestActors.Person).Succeeded);

        var autonomous = ProposalCommands.ComposeEditAnalysisDecision(
            new(world.Path, Version, draft, StoredAnalysis(world), Autonomous: true), TestActors.Person);
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, autonomous.Refusal?.Code);

        using (TestActors.EnterAutonomousCli())
            Assert.Equal(RefusalCodes.ComposeApprovePersonOnly,
                ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, draft, StoredAnalysis(world)), TestActors.Agent).Refusal?.Code);
        using (TestActors.Enter(CallerIdentity.McpPrefix + "lane/agent/session"))
            Assert.Equal(RefusalCodes.ComposeApprovePersonOnly,
                ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, draft, StoredAnalysis(world)), TestActors.McpAs("lane/agent/session")).Refusal?.Code);
        Assert.True(ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, draft, StoredAnalysis(world)), TestActors.Person).Succeeded);
    }

    [Theory]
    [InlineData("person")]
    [InlineData("autonomous")]
    [InlineData("mcp")]
    public void ImportingAForgedApprovalsRowStagesNothingForItWhoeverImports(string who)
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Applied(world.Path);
        var folder = Path.Combine(world.Folder, "items-" + who);
        var exported = SIL.Motif.Commands.Records.RecordExportCommand.Run(new(world.Path, folder, Kind: "lists/item", All: true), TestActors.Person);
        Assert.True(exported.Succeeded, exported.Refusal?.Message);
        var source = Directory.GetFiles(folder).Single(path => File.ReadAllText(path).Contains("custom-CmPossibility-MotifApprovals"));
        var single = Path.Combine(world.Folder, who + "-source.fw.md");
        var text = File.ReadAllText(source);
        var edited = text.Replace(world.LampA.ToGuid().ToString("D"), world.LampB.ToGuid().ToString("D"))
            .Replace("    en: \"Test\"\n", "    en: \"Test renamed\"\n");
        Assert.NotEqual(text, edited);
        File.WriteAllText(single, edited);

        using var caller = who == "mcp" ? TestActors.Enter(CallerIdentity.McpPrefix + "lane/agent/session") : null;
        using var guide = GuideCitation.Enter(["GDR-1"]);
        var imported = SIL.Motif.Commands.Records.RecordImportCommand.Run(
            new RecordImportRequest(world.Path, single, DraftName: who + "-draft", Autonomous: who == "autonomous"),
            who == "mcp" ? TestActors.McpAs("lane/agent/session") : TestActors.Person);

        Assert.True(imported.Succeeded, imported.Refusal?.Code + ": " + imported.Refusal?.Message);
        var kinds = JsonSerializer.Serialize(imported.Value!.OperationsByKind);
        Assert.DoesNotContain("customField/setString", kinds);
        Assert.Contains("record-import.change-refused", JsonSerializer.Serialize(imported.Value.RefusalsByCode));
        Assert.Contains("setName", kinds);
    }

    [Fact]
    public void AnAgentsComposedWriteToTheApprovalsFieldOrAnApprovalOperationIsRefusedByEffect()
    {
        var write = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), "customField/setString",
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { field = "MotifApprovals", ws = "en", text = "forged" }));
        var other = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), "customField/setString",
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { field = "Other", ws = "en", text = "fine" }));

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, ProposalCommands.AgentApprovalRefusal([write])?.Code);
        Assert.Null(ProposalCommands.AgentApprovalRefusal([other]));
    }

    private static string Misspelled(World world) => JsonSerializer.Serialize(new
    {
        decision = "misspelled", wordform = world.LampWordform.Value,
        intendedForm = new { form = "lampe", writingSystem = "en" }, note = "typo",
    });

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void AnAutonomousCallCannotMarkAWordformMisspelledOnAnyRoute(string route)
    {
        var world = World_();

        var result = Run(route, world, DecisionVerb, Misspelled(world), autonomous: true, TestActors.Agent);

        Assert.Equal(RefusalCodes.ComposeSpellingPersonOnly, result.Refusal?.Code);
    }

    [Fact]
    public void ACallThatCameInOverMcpCannotMarkAWordformMisspelled()
    {
        var world = World_();

        using var mcp = TestActors.Enter(CallerIdentity.McpPrefix + "lane/agent/session");
        var result = Run("batch", world, DecisionVerb, Misspelled(world), autonomous: false, TestActors.Mcp);

        Assert.Equal(RefusalCodes.ComposeSpellingPersonOnly, result.Refusal?.Code);
    }

    [Fact]
    public void APersonStillMarksAWordformMisspelled()
    {
        var world = World_();

        var result = Run("intent", world, DecisionVerb, Misspelled(world), autonomous: false, TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
    }

    [Theory]
    [InlineData(SIL.Motif.Runner.Operations.WfiWordformSpellingStatusOperationKinds.SetSpellingStatus)]
    [InlineData(SIL.Motif.Runner.Operations.WfiWordformSpellingStatusOperationKinds.ClearSpellingStatus)]
    public void AnAgentsSpellingStatusOperationIsRefusedByKindWithItsOwnCode(string kind)
    {
        var operation = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), kind,
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(), after: JsonSerializer.SerializeToElement(new { value = 2 }));

        var refusal = ProposalCommands.AgentApprovalRefusal([operation]);

        Assert.Equal(RefusalCodes.ComposeSpellingPersonOnly, refusal?.Code);
        Assert.Contains("wordform dispose", refusal!.Message);
    }

    [Fact]
    public void AnAgentsAssistantAnswerMisspelledStaysAllowed()
    {
        // An Answer records the assistant's Attestation in the Motif store; it writes no spelling status.
        var answer = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            SIL.Motif.Contract.Model.AnswerOperations.RecordKind, target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { word = "lamp", decision = "misspelled", by = "assistant" }));

        Assert.Null(ProposalCommands.AgentApprovalRefusal([answer]));
    }

    [Fact]
    public void AnAgentCannotDuplicateAPersonsApprovalIntoItsOwnProposal()
    {
        var world = World_();
        var created = ProposalCommands.New(new(world.Path, Version, "person-p", "Person"), TestActors.Person);
        Assert.True(created.Succeeded);
        Assert.True(ProposalTexts.SetRationale(new SetRationaleRequest(world.Path, Version, created.Value!.ProposalId, "A person approves lamp.")).Succeeded);
        Assert.True(ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, "person-p", StoredAnalysis(world)), TestActors.Person).Succeeded);
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(world.Path, Version, "person-p"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var id = finalized.Value!.ProposalId;

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly,
            ProposalCommands.Duplicate(new DuplicateRequest(world.Path, Version, id, "agent-dup"), TestActors.Agent).Refusal?.Code);
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly,
            ProposalCommands.Reopen(new ReopenRequest(world.Path, Version, "agent-reopen", id), TestActors.Agent).Refusal?.Code);
        var operations = ProposalCommands.Show(new(world.Path, Version, id), TestActors.Person).Value!.Operations.Select(o => o.OperationId).ToList();
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly,
            ProposalCommands.Split(new SplitRequest(world.Path, Version, id, [new SplitGroup("agent-split", operations)], Force: false), TestActors.Agent).Refusal?.Code);
        Assert.True(ProposalCommands.Duplicate(new DuplicateRequest(world.Path, Version, id, "person-dup"), TestActors.Person).Succeeded);
    }

    [Fact]
    public void AnAgentCannotCopyAPersonsAnswerButMayCopyItsOwn()
    {
        static SIL.Motif.Contract.Model.OperationEnvelope Answer(string by) => new(SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            SIL.Motif.Contract.Model.AnswerOperations.RecordKind, target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { word = "lamp", decision = "approve", by }));
        var forgedField = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), "customField/setString",
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { field = "MotifApprovals", ws = "en", text = "forged" }));

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, ProposalCommands.AgentApprovalRefusal([Answer("person")])?.Code);
        Assert.Null(ProposalCommands.AgentApprovalRefusal([Answer("assistant")]));
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, ProposalCommands.AgentApprovalRefusal([forgedField])?.Code);
    }

    [Theory]
    [InlineData("MotifApprovals")]
    [InlineData("motifapprovals")]
    [InlineData("MOTIFAPPROVALS")]
    [InlineData("Custom-MotifApprovals")]
    public void TheApprovalsFieldNameIsMatchedWithoutCase(string field)
    {
        var write = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), "customField/setString",
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { field, ws = "en", text = "forged" }));

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, ProposalCommands.AgentApprovalRefusal([write])?.Code);
    }

    [Fact]
    public void AnAgentCannotClearAPersonsOccurrenceApproval()
    {
        var clear = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            SIL.Motif.Runner.Operations.ScriptureApprovalOperationKinds.Clear, target: SIL.Motif.Contract.Ids.CanonicalId.Mint());

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, ProposalCommands.AgentApprovalRefusal([clear])?.Code);
    }

    [Fact]
    public void AnApprovalsSubItemIsRecognisedByOperationKindNotByItsDescription()
    {
        // A rename of any item is not an approval write, whatever the item's Description says.
        var rename = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), "lists/item/setName",
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(), after: JsonSerializer.SerializeToElement(new { ws = "en", text = "x" }));

        Assert.Null(ProposalCommands.AgentApprovalRefusal([rename]));
    }

    [Theory]
    [InlineData("compose", true)]
    [InlineData("batch", true)]
    [InlineData("intent", true)]
    [InlineData("intent", false)]
    public void AnAgentsClearOfAnOccurrenceApprovalIsRefusedOnEveryRouteAndAPersonsIsNot(string route, bool autonomous)
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Applied(world.Path);
        var clear = JsonSerializer.Serialize(new { source = "WEB", anchor = "MAT 1:1#2", action = "Clear" });

        var result = Run(route, world, OccurrenceVerb, clear, autonomous, autonomous ? TestActors.Agent : TestActors.Person);

        if (autonomous) Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, result.Refusal?.Code);
        else Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
    }
}
