using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Baselines;
using System.Text.Json.Nodes;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The MCP lexicon_find and grammar_read tools say what a bare exact form also matched and what they read at, as the CLI does.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GrammarReadAtParityTests(PristineProjectFixture pristine)
{
    private const string UnknownProposal = "AaHnUob1K5UlJwJZtEhh_w";

    private WalkthroughProject CaptureProject()
    {
        var project = new WalkthroughProject(pristine, configure: (cache, _, _) =>
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                void Entry(string form, Guid morphType, bool affix)
                {
                    var entry = services.GetInstance<ILexEntryFactory>().Create();
                    IMoForm lexeme = affix
                        ? services.GetInstance<IMoAffixAllomorphFactory>().Create()
                        : services.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.LexemeFormOA = lexeme;
                    lexeme.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(morphType);
                    lexeme.Form.set_String(cache.DefaultVernWs, form);
                }

                Entry("ka", MoMorphTypeTags.kguidMorphStem, affix: false);
                Entry("zi", MoMorphTypeTags.kguidMorphStem, affix: false);
                Entry("zi", MoMorphTypeTags.kguidMorphPrefix, affix: true);
            }));
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.FwDataPath), project.ManagedRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return project;
    }

    private static string[] Headwords(JsonObject result) => result["entries"]!.AsArray()
        .Select(entry => entry!["headword"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();

    private static async Task<ToolOutcome> Call(WalkthroughProject project, string tool, JsonObject args)
    {
        var found = AgentTools.All.Single(candidate => candidate.Name == tool);
        return await found.Run(WorkerVerbParityTests.Context(project.ManagedRoot, project.FwDataPath),
            new ToolArgs(args, found.ArgumentNames), CancellationToken.None);
    }

    private static Task<ToolOutcome> Lexicon(WalkthroughProject project, string exact, params string[] types) =>
        Call(project, "motif_lexicon_find", types.Length == 0
            ? new JsonObject { ["exact"] = exact }
            : new JsonObject { ["exact"] = exact, ["morph_type"] = new JsonArray(types.Select(type => (JsonNode)type).ToArray()) });

    private static Task<ToolOutcome> Grammar(WalkthroughProject project, string? at) =>
        Call(project, "motif_grammar_read", new JsonObject { ["kind"] = "phoneme", ["at"] = at });

    [Fact]
    public async Task ABareExactFormSaysItAlsoMatchedTheMarkedAffixAndAMarkedFormOrAMorphTypeSaysNothing()
    {
        using var project = CaptureProject();

        var bare = await Lexicon(project, "zi");
        Assert.True(bare.Refusal is null, bare.Refusal?.Message);
        Assert.Equal(["zi", "zi-"], Headwords((JsonObject)bare.Value!));
        var note = bare.Value!["exactNote"]!.GetValue<string>();
        Assert.Contains("also matched 1 marked headword(s): zi-", note, StringComparison.Ordinal);
        Assert.Contains("Give the marker (for example 'zi-')", note, StringComparison.Ordinal);

        Assert.False(((JsonObject)(await Lexicon(project, "zi-")).Value!).ContainsKey("exactNote"));
        Assert.False(((JsonObject)(await Lexicon(project, "ka")).Value!).ContainsKey("exactNote"));
        var narrowed = (JsonObject)(await Lexicon(project, "zi", "prefix")).Value!;
        Assert.Equal(["zi-"], Headwords(narrowed));
        Assert.False(narrowed.ContainsKey("exactNote"));
    }

    [Fact]
    public async Task AtBaselineOrAbsentReadsTheBaselineAndSaysSo()
    {
        using var project = CaptureProject();

        var lexicon = await Lexicon(project, "ka");
        Assert.True(lexicon.Refusal is null, lexicon.Refusal?.Message);
        Assert.Equal("baseline", lexicon.Value!["at"]!.GetValue<string>());
        Assert.False(((JsonObject)lexicon.Value!).ContainsKey("atLabel"));
        Assert.NotNull(lexicon.Value!["source"]);

        foreach (var at in new string?[] { null, "baseline" })
        {
            var grammar = await Grammar(project, at);
            Assert.True(grammar.Refusal is null, grammar.Refusal?.Message);
            Assert.Equal("baseline", grammar.Value!["at"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task NoKindReturnsTheCountOfEveryKindAsTheCliDoes()
    {
        using var project = CaptureProject();

        var counts = await Call(project, "motif_grammar_read", new JsonObject());

        Assert.True(counts.Refusal is null, counts.Refusal?.Message);
        var names = ((JsonObject)counts.Value!["counts"]!).Select(pair => pair.Key).Order().ToArray();
        Assert.Equal(Enum.GetNames<SIL.Motif.Contract.Requests.GrammarReadKind>().Order(), names);
    }

    [Theory]
    [InlineData("last-week")]
    [InlineData("  ")]
    public async Task AnAtThatIsNeitherBaselineNorAProposalIdIsRefusedAsInvalid(string at)
    {
        using var project = CaptureProject();

        var lexicon = await Call(project, "motif_lexicon_find", new JsonObject { ["at"] = at });
        var grammar = await Grammar(project, at);

        Assert.Equal("grammar-read.invalid-request", lexicon.Refusal!.Code);
        Assert.Equal("grammar-read.invalid-request", grammar.Refusal!.Code);
    }

    [Fact]
    public async Task AnAtProposalThatIsNotInTheStoreIsRefusedAsNotFound()
    {
        using var project = CaptureProject();

        var lexicon = await Call(project, "motif_lexicon_find", new JsonObject { ["at"] = UnknownProposal });
        var grammar = await Grammar(project, UnknownProposal);

        Assert.Equal("proposal.not-found", lexicon.Refusal!.Code);
        Assert.Equal("proposal.not-found", grammar.Refusal!.Code);
    }
}
