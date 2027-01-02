using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class ComposerArgumentsTests
{
    // Each row: the verb, the arguments as given, the expected intent, and the names it cannot do without.
    public static TheoryData<string, string, string, string[]> Readers => new()
    {
        {
            "compose-author-lexeme-form",
            """{"entry":" E ","morph_type":" M ","ws":" qaa ","text":" abc ","environments":["V"],"is_abstract":true,"sense":" S ","gloss_ws":" en ","gloss_text":" g "}""",
            """{"entry":"E","morphType":"M","ws":"qaa","text":"abc","environments":["V"],"isAbstract":true,"sense":"S","glossWs":"en","glossText":"g"}""",
            ["entry", "morph_type", "ws", "text"]
        },
        {
            "compose-author-lexeme-form",
            """{"entry":"E","morph_type":"M","ws":"qaa","text":"abc","environments":[],"is_abstract":false,"sense":" "}""",
            """{"entry":"E","morphType":"M","ws":"qaa","text":"abc"}""",
            []
        },
        {
            "compose-author-feature-structure",
            """{"msa":" A ","side":" from "}""",
            """{"msa":"A","side":"from"}""",
            ["msa"]
        },
        { "compose-author-feature-structure", """{"msa":"A","side":" "}""", """{"msa":"A"}""", [] },
        {
            "compose-author-affix-template",
            """{"category":" C ","name":" N ","ws":" en ","prefix_slots":["P"],"suffix_slots":[],"final":false}""",
            """{"category":"C","name":"N","ws":"en","prefixSlots":["P"],"suffixSlots":[],"final":false}""",
            ["category", "name", "ws", "prefix_slots", "suffix_slots", "final"]
        },
        {
            "compose-edit-adhoc-prohibition",
            """{"target":" T ","expected_disabled":false,"disabled":true,"expected_adjacency":" Anywhere ","adjacency":" AllAdjacent "}""",
            """{"target":"T","expectedDisabled":false,"disabled":true,"expectedAdjacency":"Anywhere","adjacency":"AllAdjacent"}""",
            ["target"]
        },
        { "compose-edit-adhoc-prohibition", """{"target":"T","adjacency":" "}""", """{"target":"T"}""", [] },
        {
            "compose-edit-affix-slot",
            """{"target":" T ","expected_optional":true,"optional":false,"writing_system":" en ","name":" N ","expected_name":""}""",
            """{"target":"T","expectedOptional":true,"optional":false,"writingSystem":"en","name":"N","expectedName":""}""",
            ["target"]
        },
        { "compose-edit-affix-slot", """{"target":"T","name":" "}""", """{"target":"T"}""", [] },
        {
            "compose-edit-affix-template",
            """{"target":" T ","expected_prefix_slots":[],"prefix_slots":["P"],"expected_suffix_slots":["S"],"suffix_slots":[],"writing_system":" en ","name":" N ","expected_name":""}""",
            """{"target":"T","expectedPrefixSlots":[],"prefixSlots":["P"],"expectedSuffixSlots":["S"],"suffixSlots":[],"writingSystem":"en","name":"N","expectedName":""}""",
            ["target"]
        },
        { "compose-edit-affix-template", """{"target":"T","writing_system":" "}""", """{"target":"T"}""", [] },
        {
            "compose-edit-inflectional-affix",
            """{"target":" T ","expected_slots":["A"],"slots":["B"]}""",
            """{"target":"T","expectedSlots":["A"],"slots":["B"]}""",
            ["target", "expected_slots", "slots"]
        },
        {
            "compose-edit-natural-class",
            """{"target":" T ","expected_members":["A"],"members":["B"],"writing_system":"en","expected_name":"","name":"Vowels","expected_abbreviation":"V","abbreviation":"Vw"}""",
            """{"target":"T","expectedMembers":["A"],"members":["B"],"writingSystem":"en","expectedName":"","name":"Vowels","expectedAbbreviation":"V","abbreviation":"Vw"}""",
            ["target"]
        },
        {
            "compose-edit-natural-class-features",
            """{"target":" T ","set":[{"feature":"F","value":"V"}],"clear":["C"],"writing_system":"en","expected_name":"","name":"Voiced","expected_abbreviation":"V","abbreviation":"Vd"}""",
            """{"target":"T","set":[{"feature":"F","value":"V"}],"clear":["C"],"writingSystem":"en","expectedName":"","name":"Voiced","expectedAbbreviation":"V","abbreviation":"Vd"}""",
            ["target"]
        },
    };

    [Theory]
    [MemberData(nameof(Readers))]
    public void AReaderTrimsItsArgumentsAndRefusesAMissingOne(string verb, string given, string expected, string[] required)
    {
        var read = ComposerIntentArguments.ByVerb[verb];
        var intent = JsonNode.Parse(read(Args(JsonNode.Parse(given)!.AsObject())));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), intent), intent!.ToJsonString());

        foreach (var name in required)
        {
            var without = JsonNode.Parse(given)!.AsObject();
            Assert.True(without.Remove(name), name);
            var refusal = Assert.Throws<ToolArgumentException>(() => read(Args(without)));
            Assert.Equal("tool.missing-argument", refusal.Code);
            Assert.Contains($"'{name}'", refusal.Message);
        }
    }

    [Fact]
    public void NaturalClassRenameArgumentsForwardBlankWhitespaceAndNonStringsVerbatim()
    {
        foreach (var verb in new[] { "compose-edit-natural-class", "compose-edit-natural-class-features" })
        {
            var read = ComposerIntentArguments.ByVerb[verb];
            var raw = JsonNode.Parse(
                """{"target":"T","writing_system":" en ","expected_name":123,"name":"   ","expected_abbreviation":"","abbreviation":""}""")!.AsObject();
            var intent = JsonNode.Parse(read(Args(raw)))!.AsObject();
            Assert.Equal(" en ", intent["writingSystem"]!.GetValue<string>());
            Assert.Equal(123, intent["expectedName"]!.GetValue<int>());
            Assert.Equal("   ", intent["name"]!.GetValue<string>());
            Assert.Equal("", intent["expectedAbbreviation"]!.GetValue<string>());
            Assert.Equal("", intent["abbreviation"]!.GetValue<string>());
        }
    }

    [Fact]
    public void EveryReaderIsTestedAndServesAGeneratedTool()
    {
        var tested = Readers.Select(row => (string)row[0]!).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(ComposerIntentArguments.ByVerb.Keys.Order(StringComparer.Ordinal), tested);

        ComposerTools.CheckReaders(ComposerIntentArguments.ByVerb.Keys);
        var mistyped = Assert.Throws<InvalidOperationException>(
            () => ComposerTools.CheckReaders(["compose-edit-affix-slots"]));
        Assert.Contains("compose-edit-affix-slots", mistyped.Message);
    }

    [Fact]
    public void AMistypedLastArgumentIsRefusedInsteadOfAddingANullProperty()
    {
        var properties = new JsonObject { ["first"] = "a", ["second"] = "b" };
        ComposerTools.MoveLast(properties, ["first"], "compose-example");
        Assert.Equal(["second", "first"], properties.Select(pair => pair.Key));

        var refusal = Assert.Throws<InvalidOperationException>(
            () => ComposerTools.MoveLast(properties, ["frist"], "compose-example"));
        Assert.Contains("frist", refusal.Message);
        Assert.Equal(2, properties.Count);
    }

    [Fact]
    public void TwoToolsCannotDeclareTheSamePosition()
    {
        var placed = ProposalCommands.ComposerDescriptors.First(composer => composer.ToolPosition is not null);
        var refusal = Assert.Throws<InvalidOperationException>(() => ComposerTools.InPlaceOrder([placed, placed]));
        Assert.Contains(placed.Verb, refusal.Message);
    }

    private static ToolArgs Args(JsonObject arguments) => new(arguments, arguments.Select(pair => pair.Key).ToArray());
}

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ComposerToolStagingTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task AddLexemeFormAndDecideAnalysisStageThroughTheirOwnTools()
    {
        string path, ws, wordform, msa;
        using (var cache = pristine.NewScratch())
        {
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            IWfiWordform created = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                created = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("motifmisspelt", cache.DefaultVernWs)));
            wordform = CanonicalId.FromGuid(created.Guid).Value;
            SeededGdrs.Seed(cache);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            msa = CanonicalId.FromGuid(entry.MorphoSyntaxAnalysesOC.First().Guid).Value;
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        Assert.True(ProposalCommands.New(new(path, "0.1.0", "readers", "Composer tools"), TestActors.Mcp).Succeeded);
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(path)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, "composer-tools");
        var profile = new ToolProfile("composer-tools", null, null, "concise", [], AllTools: true);
        var context = new ServerContext(path, "0.1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), profile, TextWriter.Null);
        var tools = MotifMcpServer.Expose(profile);

        var added = await MotifMcpServer.CallAsync(context, tools, "motif_add_lexeme_form", Arguments(new JsonObject
        {
            ["draft"] = "readers", ["project"] = path, ["guide"] = "GDR-1", ["ws"] = ws, ["text"] = " motifalt ",
            ["entry"] = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value,
            ["morph_type"] = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
        }), CancellationToken.None);
        Assert.False(added.IsError == true, added.StructuredContent?.ToString());
        Assert.Contains("Draft now has 1 change. Check them with motif_dry_run before Finalize.",
            added.StructuredContent?.ToString());

        var decided = await MotifMcpServer.CallAsync(context, tools, "motif_decide_analysis", Arguments(new JsonObject
        {
            ["draft"] = "readers", ["project"] = path, ["guide"] = "GDR-1", ["decision"] = "add-reading", ["wordform"] = wordform,
            ["morphs"] = new JsonArray(new JsonObject
            {
                ["form"] = CanonicalId.FromGuid(pristine.Seed.SecondLexemeFormId).Value, ["msa"] = msa,
            }),
        }), CancellationToken.None);
        Assert.False(decided.IsError == true, decided.StructuredContent?.ToString());
        Assert.Contains("Draft now has 2 changes. Run motif_dry_run", decided.StructuredContent?.ToString());
    }

    private static Dictionary<string, JsonElement> Arguments(JsonObject node) =>
        node.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value));
}
