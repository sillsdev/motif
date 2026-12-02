using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The CLI and the MCP tool read an inflection class's stems from one command and return the same JSON.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class InflectionClassReadParityTests(PristineProjectFixture pristine)
{
    private static string Id(ICmObject target) => CanonicalId.FromGuid(target.Guid).Value;

    private static string seededClass = string.Empty;

    private WalkthroughProject CaptureProject()
    {
        var project = new WalkthroughProject(pristine, configure: (cache, _, _) =>
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var verb = services.GetInstance<IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(verb);
                verb.Name.set_String(cache.DefaultAnalWs, "Verb");
                var cls = services.GetInstance<IMoInflClassFactory>().Create();
                verb.InflectionClassesOC.Add(cls);
                cls.Name.set_String(cache.DefaultAnalWs, "Conj1");
                seededClass = Id(cls);
                var stemName = services.GetInstance<IMoStemNameFactory>().Create();
                verb.StemNamesOC.Add(stemName);
                stemName.Name.set_String(cache.DefaultAnalWs, "OBL");
                var data = cache.LangProject.MorphologicalDataOA;
                data.ProdRestrictOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
                var exception = services.GetInstance<ICmPossibilityFactory>().Create();
                data.ProdRestrictOA.PossibilitiesOS.Add(exception);
                exception.Name.set_String(cache.DefaultAnalWs, "Syncopates");
                var type = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                foreach (var form in new[] { "pend", "sek", "lal" })
                {
                    var entry = services.GetInstance<ILexEntryFactory>().Create(type,
                        TsStringUtils.MakeString(form, cache.DefaultVernWs), "g-" + form, SandboxGenericMSA.Create(MsaType.kStem, verb));
                    var msa = (IMoStemMsa)entry.MorphoSyntaxAnalysesOC.Single();
                    msa.InflectionClassRA = cls;
                    if (form == "sek") msa.ProdRestrictRC.Add(exception);
                    if (form != "lal") continue;
                    var alternate = services.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.AlternateFormsOS.Add(alternate);
                    alternate.MorphTypeRA = type;
                    alternate.Form.set_String(cache.DefaultVernWs, "lel");
                    alternate.StemNameRA = stemName;
                }
            }));
        using var root = PrivateManagedRoot.Use(project.ManagedRoot);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.FwDataPath), project.ManagedRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return project;
    }

    [Fact]
    public async Task TheCliAndTheMcpToolReturnTheSameJsonForAClassWithItsStems()
    {
        using var project = CaptureProject();
        using var root = PrivateManagedRoot.Use(project.ManagedRoot);
        var tool = AgentTools.All.Single(candidate => candidate.Name == "motif_grammar_read");
        var context = new ServerContext(project.FwDataPath, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(project.ManagedRoot, null)),
            new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);

        var mcp = await tool.Run(context, new ToolArgs(new JsonObject
        {
            ["kind"] = "inflection_class", ["id"] = seededClass, ["stems"] = true,
        }, tool.ArgumentNames), CancellationToken.None);
        var cli = await CliProcess.RunAsync(project.ManagedRoot, null, false, "grammar", "read", "--project", project.FwDataPath,
            "--kind", "inflection_class", "--id", seededClass, "--stems", "--json");

        Assert.Null(mcp.Refusal);
        Assert.True(cli.ExitCode == 0, cli.FailureDetails);
        var cliJson = JsonNode.Parse(cli.Output)!.AsObject();
        var read = Assert.Single(mcp.Value!["items"]!.AsArray())!.AsObject();
        Assert.Equal(3, read["stemCount"]!.GetValue<int>());
        Assert.Equal(["lal", "pend", "sek"], read["stems"]!.AsArray().Select(stem => stem!["headword"]!.GetValue<string>()));
        Assert.Equal(cliJson["items"]!.ToJsonString(), mcp.Value["items"]!.ToJsonString());
        Assert.Equal(cliJson["total"]!.ToJsonString(), mcp.Value["total"]!.ToJsonString());
        Assert.Equal(cliJson["kind"]!.ToJsonString(), mcp.Value["kind"]!.ToJsonString());
    }

    [Fact]
    public async Task AnAmbiguousNameIsRefusedTheSameWayByBothFrontEnds()
    {
        using var project = CaptureProject();
        using var root = PrivateManagedRoot.Use(project.ManagedRoot);
        var tool = AgentTools.All.Single(candidate => candidate.Name == "motif_grammar_read");
        var context = new ServerContext(project.FwDataPath, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(project.ManagedRoot, null)),
            new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);

        var mcp = await tool.Run(context, new ToolArgs(new JsonObject
        {
            ["kind"] = "inflection_class", ["exact"] = "NoSuchClass", ["stems"] = true,
        }, tool.ArgumentNames), CancellationToken.None);
        var cli = await CliProcess.RunAsync(project.ManagedRoot, null, false, "grammar", "read", "--project", project.FwDataPath,
            "--kind", "inflection_class", "--exact", "NoSuchClass", "--stems", "--json");

        Assert.Equal("grammar-read.invalid-request", mcp.Refusal?.Code);
        Assert.NotEqual(0, cli.ExitCode);
        Assert.Contains("grammar-read.invalid-request", cli.Output + cli.Error, StringComparison.Ordinal);
    }
}
