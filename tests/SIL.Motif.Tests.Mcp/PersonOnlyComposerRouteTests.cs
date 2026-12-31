using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

// No real composer is person-only, so each test declares one so on its own flow.
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class PersonOnlyComposerRouteTests(PristineProjectFixture pristine)
{
    private const string LexemeForm = "compose-author-lexeme-form";

    [Theory]
    [InlineData("motif_compose_batch", "intents")]
    [InlineData("motif_compose", "steps")]
    [InlineData("motif_add_lexeme_form", null)]
    public async Task AnAgentCannotStageAPersonOnlyComposer(string tool, string? list)
    {
        using var project = Project();
        using var declared = PersonOnly(LexemeForm);
        var arguments = list is null ? ToolIntent(project) : new JsonObject { [list] = new JsonArray(Step(project)) };

        await project.AssertRefused(tool, arguments, LexemeForm);
        Assert.Equal(0, project.OperationCount());
    }

    [Fact]
    public void APersonStillStagesAPersonOnlyComposerByBatchComposeAndOneIntent()
    {
        using var project = Project();
        using var declared = PersonOnly(LexemeForm);
        var intent = JsonSerializer.SerializeToElement(Intent(project));

        var batch = ProposalCommands.ComposeBatch(new(project.Path, "0.1.0", "batch",
            new JsonObject { ["intents"] = new JsonArray(Step(project)) }.ToJsonString()), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var composed = ProposalCommands.Compose(new(project.Path, "0.1.0", "composed",
            [new ComposeStepRequest(LexemeForm, JsonSerializer.SerializeToElement(Intent(project, "motiftwo")))]),
            TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var one = ProposalCommands.ComposeIntent(new(project.Path, "0.1.0", "one", LexemeForm, intent.GetRawText()),
            TestActors.Person);
        Assert.True(one.Succeeded, one.Refusal?.Message);
    }

    [Theory]
    [InlineData("motif_retire_allomorph", "retire-allomorph")]
    [InlineData("motif_retire_redundant_zero_affix", "retire-redundant-zero-affix")]
    public async Task OnlyAPersonReachesAPersonOnlyRetirement(string tool, string verb)
    {
        using var project = Project();
        using var declared = PersonOnly(verb);

        await project.AssertRefused(tool, new() { ["intent_json"] = "{}" }, verb);
        var person = ProposalCommands.ComposeIntent(new(project.Path, "0.1.0", "readers", verb, "{}"), TestActors.Person);
        Assert.Equal("draft.invalid", person.Refusal!.Code);
    }

    [Fact]
    public async Task OnlyAPersonReachesAPersonOnlyAnalysisDecision()
    {
        const string verb = "compose-edit-analysis-decision";
        using var project = Project();
        using var declared = PersonOnly(verb);
        await project.AssertRefused("motif_decide_analysis",
            new() { ["decision"] = "approve", ["change"] = "c1" }, verb);
        var person = ProposalCommands.ComposeEditAnalysisDecision(new(project.Path, "0.1.0", "readers",
            new JsonObject { ["decision"] = "approve", ["change"] = "c1" }.ToJsonString()), TestActors.Person);
        Assert.NotEqual(RefusalCodes.AgentHumanOnly, person.Refusal?.Code);
    }

    [Fact]
    public void AHandBuiltStepNamingAPersonOnlyComposerIsRefusedToo()
    {
        using var project = Project();
        using var declared = PersonOnly(LexemeForm);
        var step = new ProposalCommands.ComposeStep(null, "AuthorLexemeForm",
            (_, _) => throw new InvalidOperationException("The step must not be built."));

        var outcome = ProposalCommands.ComposeStepsIntoDraft(null, new ProjectLocator(project.Path, "unused"), "readers",
            [step], TestActors.Mcp, unsaved: true);

        Assert.Equal(RefusalCodes.AgentHumanOnly, outcome.Refusal!.Code);
    }

    [Theory]
    [InlineData("compose-add-source")]
    [InlineData("compose-set-occurrence-approval")]
    public void ASourceCommandRefusesAnAgentBeforeItCreatesThePendingDraft(string verb)
    {
        using var project = Project();
        using var declared = PersonOnly(verb);
        var before = project.ProposalCount();

        var refusal = verb == "compose-add-source"
            ? ProposalCommands.StageSourceAdd(new(project.Path, "story", "Story"), TestActors.Mcp).Refusal
            : ProposalCommands.StageSourceApprove(new(project.Path, "story", "GEN 1:1 w1"), TestActors.Mcp).Refusal;

        Assert.Equal(RefusalCodes.AgentHumanOnly, refusal?.Code);
        Assert.Equal(before, project.ProposalCount());
    }

    private static Declaration PersonOnly(string verb)
    {
        ProposalCommands.MadeUpPersonOnlyVerb.Value = verb;
        return new Declaration();
    }

    private sealed class Declaration : IDisposable
    {
        public void Dispose() => ProposalCommands.MadeUpPersonOnlyVerb.Value = null;
    }

    private static JsonObject Intent(Scratch project, string text = "motifalt") => new()
    {
        ["ws"] = project.Ws,
        ["text"] = text,
        ["entry"] = project.Entry,
        ["morphType"] = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
    };

    private static JsonObject Step(Scratch project) => new() { ["verb"] = LexemeForm, ["intent"] = Intent(project) };

    private static JsonObject ToolIntent(Scratch project)
    {
        var intent = Intent(project);
        var morphType = intent["morphType"]!.DeepClone();
        intent.Remove("morphType");
        intent["morph_type"] = morphType;
        return intent;
    }

    private Scratch Project()
    {
        string path, ws;
        using (var cache = pristine.NewScratch())
        {
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            SeededGdrs.Seed(cache);
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        foreach (var draft in new[] { "readers", "batch", "composed", "one" })
            Assert.True(ProposalCommands.New(new(path, "0.1.0", draft, "Person only"), TestActors.Mcp).Succeeded);
        return new Scratch(path, ws, CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value);
    }

    private sealed class Scratch : IDisposable
    {
        private readonly IDisposable _privateRoot;
        private readonly ServerContext _context;
        private readonly IReadOnlyList<ExposedTool> _tools;

        public Scratch(string path, string ws, string entry)
        {
            (Path, Ws, Entry) = (path, ws, entry);
            _privateRoot = PrivateManagedRoot.Use(System.IO.Path.GetDirectoryName(path)!);
            KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, "person-only");
            var profile = new ToolProfile("person-only", null, null, "concise", [], AllTools: true);
            _context = new ServerContext(path, "0.1.0",
                new NoRunnerLauncher(new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)),
                new ActivityLog(), profile, TextWriter.Null);
            _tools = MotifMcpServer.Expose(profile);
        }

        public string Path { get; }
        public string Ws { get; }
        public string Entry { get; }

        public async Task AssertRefused(string tool, JsonObject arguments, string verb)
        {
            arguments["draft"] = "readers";
            arguments["project"] = Path;
            arguments["guide"] = "GDR-1";
            var result = await MotifMcpServer.CallAsync(_context, _tools, tool,
                arguments.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value)),
                CancellationToken.None);
            var content = result.StructuredContent?.ToString();
            Assert.True(result.IsError == true, tool + ": " + content);
            Assert.Contains(RefusalCodes.AgentHumanOnly, content);
            Assert.Contains($"{verb}", content);
            Assert.Contains("is person-only: an agent (MCP, MOTIF_AUTONOMOUS or --autonomous) never runs it.", content);
        }

        public int OperationCount() => ProposalCommands.Show(new ShowProposalRequest(Path, "0.1.0", "readers"),
            TestActors.Person).Value!.Operations.Count;

        public int ProposalCount() =>
            ProposalCommands.List(new(Path, "0.1.0", All: true)).Value!.Proposals.Count;

        public void Dispose() => _privateRoot.Dispose();
    }
}
