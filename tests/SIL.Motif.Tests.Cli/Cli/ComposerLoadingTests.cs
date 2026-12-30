using System.Reflection;
using System.Runtime.Loader;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.LCModel;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ComposerLoadingTests(PristineProjectFixture pristine)
{
    [Fact]
    public void ACommandBuildsNoComposerDefinitionButTheOneItRuns()
    {
        string path, ws;
        using (var cache = pristine.NewScratch())
        {
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        Assert.True(ProposalCommands.New(new(path, "0.1.0", "loading", "Composer loading"), TestActors.Person).Succeeded);
        var intent = "{\"entry\":\"" + CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value +
            "\",\"morphType\":\"" + CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value +
            "\",\"ws\":\"" + ws + "\",\"text\":\"motifalt\"}";
        var environment = new Dictionary<string, string?>
        {
            ["MOTIF_WORKER_ROOT"] = Path.Combine(Path.GetDirectoryName(path)!, "worker"),
        };

        var context = new ProductOnlyContext();
        try
        {
            var commands = context.LoadFromAssemblyName(new AssemblyName("SIL.Motif.Commands"));
            var program = context.LoadFromAssemblyName(new AssemblyName("motif")).GetTypes()
                .Single(type => type.Name == "Program");
            var run = program.GetMethod("Run", BindingFlags.Static | BindingFlags.NonPublic)!;
            var loaded = commands.GetType("SIL.Motif.Commands.ComposerDefinitions", throwOnError: true)!
                .GetProperty("LoadedCount", BindingFlags.Static | BindingFlags.NonPublic)!;

            void Succeeds(int definitions, params string[] arguments)
            {
                var error = new StringWriter();
                var exit = run.Invoke(null, [arguments, new StringWriter(), error, environment, null, null]);
                Assert.True(Equals(0, exit), string.Join(' ', arguments) + ": " + error);
                Assert.True(Equals(definitions, loaded.GetValue(null)),
                    $"'{string.Join(' ', arguments)}' left {loaded.GetValue(null)} composer definitions built.");
            }

            Succeeds(0, "help");
            Succeeds(0, "help", "compose-author-lexeme-form");
            Succeeds(0, "help", "compose-author-lexeme-form", "--full");
            Succeeds(0, "help", "--all", "--json");
            Succeeds(0, "jobs", "list");
            Succeeds(1, "compose-author-lexeme-form", "--project", path, "--draft", "loading", "--intent", intent);
        }
        finally
        {
            context.Unload();
        }
    }

    // Only the two assemblies under test are reloaded: LibLCM's native resolver can be set once a process.
    private sealed class ProductOnlyContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) => name.Name is "motif" or "SIL.Motif.Commands"
            ? LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, name.Name + ".dll"))
            : null;
    }
}
