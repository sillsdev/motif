using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary><c>query objects</c> gives a phoneme its features and a natural class its members, and both answer <c>--where</c> with <c>has</c>.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class PhonemeFeatureSubjectQueryTests(PristineProjectFixture pristine)
{
    private string SeedPhonology()
    {
        var file = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, cacheLease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var ws = cache.DefaultAnalWs;
            var data = cache.LangProject.PhonologicalDataOA ??= services.GetInstance<IPhPhonDataFactory>().Create();
            var set = services.GetInstance<IPhPhonemeSetFactory>().Create();
            data.PhonemeSetsOS.Add(set);
            var system = cache.LangProject.PhFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            var voice = services.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(voice);
            voice.Name.set_String(ws, TsStringUtils.MakeString("voice", ws));
            var plus = services.GetInstance<IFsSymFeatValFactory>().Create();
            voice.ValuesOC.Add(plus);
            plus.Name.set_String(ws, TsStringUtils.MakeString("+", ws));
            var minus = services.GetInstance<IFsSymFeatValFactory>().Create();
            voice.ValuesOC.Add(minus);
            minus.Name.set_String(ws, TsStringUtils.MakeString("-", ws));

            IPhPhoneme Phoneme(string name, IFsSymFeatVal? value)
            {
                var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
                set.PhonemesOC.Add(phoneme);
                phoneme.Name.set_String(ws, TsStringUtils.MakeString(name, ws));
                if (value is null) return phoneme;
                phoneme.FeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                var spec = services.GetInstance<IFsClosedValueFactory>().Create();
                phoneme.FeaturesOA.FeatureSpecsOC.Add(spec);
                spec.FeatureRA = voice;
                spec.ValueRA = value;
                return phoneme;
            }

            var b = Phoneme("b", plus);
            var p = Phoneme("p", minus);
            Phoneme("h", null);
            var stops = services.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(stops);
            stops.Name.set_String(ws, TsStringUtils.MakeString("stops", ws));
            stops.SegmentsRC.Add(b);
            stops.SegmentsRC.Add(p);
            var voiced = services.GetInstance<IPhNCFeaturesFactory>().Create();
            data.NaturalClassesOS.Add(voiced);
            voiced.Name.set_String(ws, TsStringUtils.MakeString("voiced", ws));
            voiced.FeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            var defining = services.GetInstance<IFsClosedValueFactory>().Create();
            voiced.FeaturesOA.FeatureSpecsOC.Add(defining);
            defining.FeatureRA = voice;
            defining.ValueRA = plus;
            var place = services.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(place);
            place.Name.set_String(ws, TsStringUtils.MakeString("place of articulation", ws));
            var alveolar = services.GetInstance<IFsSymFeatValFactory>().Create();
            place.ValuesOC.Add(alveolar);
            alveolar.Name.set_String(ws, TsStringUtils.MakeString("alveolar", ws));
            var partial = services.GetInstance<IPhNCFeaturesFactory>().Create();
            data.NaturalClassesOS.Add(partial);
            partial.Name.set_String(ws, TsStringUtils.MakeString("partial", ws));
            partial.FeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            var blank = services.GetInstance<IFsClosedValueFactory>().Create();
            partial.FeaturesOA.FeatureSpecsOC.Add(blank);
            blank.FeatureRA = voice;
            var named = services.GetInstance<IFsClosedValueFactory>().Create();
            partial.FeaturesOA.FeatureSpecsOC.Add(named);
            named.FeatureRA = place;
            named.ValueRA = alveolar;
        });
        loader.Save(cache);
        return file;
    }

    private static JsonObject[] Rows(string file, string where, string select)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "objects", "file:" + file, where, select, Limit: 50), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return [.. outcome.Value!["rows"]!.AsArray().Select(row => row!.AsObject())];
    }

    private static string[] Labels(JsonObject[] rows) => [.. rows.Select(row => row["label"]!.GetValue<string>()).Order(StringComparer.Ordinal)];

    private static string[] List(JsonObject row, string column) => [.. row[column]!.AsArray().Select(item => item!.GetValue<string>())];

    [Fact]
    public void APhonemeShowsItsFeaturesAndTheWhereHasFindsThePhonemesWithAFeatureValue()
    {
        var file = SeedPhonology();

        var all = Rows(file, "class is phoneme", "label,features");
        Assert.Equal(["voice:+"], List(all.Single(row => row["label"]!.GetValue<string>() == "b"), "features"));
        Assert.Equal(["voice:-"], List(all.Single(row => row["label"]!.GetValue<string>() == "p"), "features"));
        Assert.Empty(List(all.Single(row => row["label"]!.GetValue<string>() == "h"), "features"));

        Assert.Equal(["b"], Labels(Rows(file, "class is phoneme and features has voice:+", "label,features")));
        Assert.Equal(["p"], Labels(Rows(file, "features has voice:-", "label")));
    }

    [Fact]
    public void ANaturalClassShowsItsMembersOrItsDefiningFeaturesAndOtherObjectsShowNeither()
    {
        var file = SeedPhonology();

        var classes = Rows(file, "class is natural_class", "label,members,member-count");
        Assert.Equal(["b", "p"], List(classes.Single(row => row["label"]!.GetValue<string>() == "stops"), "members"));
        Assert.Equal(2, classes.Single(row => row["label"]!.GetValue<string>() == "stops")["memberCount"]!.GetValue<int>());
        Assert.Equal(["voice:+"], List(classes.Single(row => row["label"]!.GetValue<string>() == "voiced"), "members"));

        Assert.Equal(["stops"], Labels(Rows(file, "class is natural_class and members has p", "label")));
        Assert.Equal(["voiced"], Labels(Rows(file, "class is natural_class and members has voice:+", "label")));

        var phoneme = Rows(file, "class is phoneme", "label,members,features").First();
        Assert.Null(phoneme["members"]);
        var other = Rows(file, "class is phonological_feature", "label,members,features").First();
        Assert.Null(other["members"]);
        Assert.Null(other["features"]);
    }

    [Fact]
    public void ASpecWithNoValueShowsAsStarAndAQuotedNameWithASpaceIsFound()
    {
        var file = SeedPhonology();

        var partial = Rows(file, "class is natural_class and label is partial", "label,members").Single();
        Assert.Equal(["place of articulation:alveolar", "voice:*"], List(partial, "members"));
        Assert.Equal(["partial"], Labels(Rows(file, "members has \"place of articulation:alveolar\"", "label")));
        Assert.Equal(["partial"], Labels(Rows(file, "members has voice:*", "label")));
    }
}
