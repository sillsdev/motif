using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Stem = SIL.Motif.Commands.Queries.MissingFeatureValues.Stem;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class MissingFeatureValuesTests(PristineProjectFixture pristine) : IDisposable
{
    private static readonly Guid Noun = Guid.NewGuid();
    private static readonly Guid Class = Guid.NewGuid();
    private readonly string _root = MachineScope.Scratch("SIL.Motif.MissingValueTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static Stem One(string headword, Guid? inflectionClass, params string[] features) =>
        new(Guid.NewGuid(), headword, Noun, inflectionClass, features);

    private static Stem[] Like(int total, int with, Guid? inflectionClass) =>
        Enumerable.Range(0, total).Select(at => One("w" + at, inflectionClass, at < with ? ["gender"] : [])).ToArray();

    [Theory]
    [InlineData(20, 20, true)]
    [InlineData(20, 19, true)]
    [InlineData(40, 38, true)]
    [InlineData(40, 37, false)]
    [InlineData(20, 18, false)]
    [InlineData(19, 19, false)]
    public void AFeatureIsToldOnlyWhenTwentyStemsAndNinetyFivePercentHaveIt(int total, int with, bool told)
    {
        var gaps = MissingFeatureValues.Find(Like(total, with, Class), [One("new", Class)]);

        Assert.Equal(told ? 1 : 0, gaps.Count);
    }

    [Fact]
    public void OnlyStemsOfTheSameClassAreComparedAndAStemWithTheValueIsNotNamed()
    {
        var others = Like(20, 20, Class);

        var gaps = MissingFeatureValues.Find(others,
            [One("bare", Class), One("marked", Class, "gender"), One("elsewhere", null)]);

        var gap = Assert.Single(gaps);
        Assert.Equal((20, 20), (gap.Stems, gap.WithValue));
        Assert.Equal(["bare"], gap.Headwords);
    }

    [Fact]
    public void CheckNamesTheNewStemWithoutTheValueAndItsVerdictIsUnchanged()
    {
        var (path, vernacular, category) = ProjectWithGenderedNouns();
        Assert.True(ProposalCommands.New(new(path, "1.0", "a", "A"), TestActors.Person).Succeeded);
        var intent = new JsonObject
        {
            ["form"] = "zorbel", ["formWs"] = vernacular,
            ["morphType"] = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
            ["gloss"] = "made up", ["analysisWs"] = "en",
            ["msa"] = new JsonObject { ["kind"] = "stem", ["category"] = category },
        };
        var composed = ProposalCommands.ComposeIntent(
            new(path, "1.0", "a", "compose-author-lexical-entry", intent.ToJsonString()), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "check"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new object[] { new { word = "sag", outcome = "screened" } } });
        using var queue = new MachinePanGlossQueue(["MotifMissingValueTest-" + Guid.NewGuid().ToString("N")]);
        using var invoker = new PanGlossInvoker(parser, queue);

        var outcome = CheckCommand.Run(new CheckRequest(path, "a", ["sag"]), "pangloss", CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var row = Assert.Single(outcome.Value!.MissingValues!.Rows);
        Assert.Equal(("gender", "first", 20, 20, 1), (row.Feature, row.InflectionClass, row.Stems, row.WithValue, row.Added));
        Assert.Equal(["zorbel"], row.Entries);
        Assert.Equal(TrialGateState.Green, outcome.Value.Verdict);
        Assert.Null(outcome.Value.Hold);
    }

    // Twenty nouns name the default class and a gender; the new noun of the test names neither.
    private (string Path, string Vernacular, string Category) ProjectWithGenderedNouns()
    {
        using var cache = pristine.NewScratch();
        Guid nounId = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            // A part of speech of its own, so no stem of the seed counts among the like stems.
            var noun = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(noun);
            nounId = noun.Guid;
            var first = services.GetInstance<IMoInflClassFactory>().Create();
            noun.InflectionClassesOC.Add(first);
            first.Name.set_String(cache.DefaultAnalWs, "first");
            noun.DefaultInflectionClassRA = first;
            var system = cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            var gender = services.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(gender);
            gender.Name.set_String(cache.DefaultAnalWs, "gender");
            var neuter = services.GetInstance<IFsSymFeatValFactory>().Create();
            gender.ValuesOC.Add(neuter);
            for (var at = 0; at < MissingFeatureValues.MinimumStems; at++)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                form.Form.set_String(cache.DefaultVernWs, "noun" + at);
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = noun;
                if (at > 0) msa.InflectionClassRA = first;
                var features = services.GetInstance<IFsFeatStrucFactory>().Create();
                msa.MsFeaturesOA = features;
                var value = services.GetInstance<IFsClosedValueFactory>().Create();
                features.FeatureSpecsOC.Add(value);
                value.FeatureRA = gender;
                value.ValueRA = neuter;
            }
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return (cache.ProjectId.Path, cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id,
            CanonicalId.FromGuid(nounId).Value);
    }
}
