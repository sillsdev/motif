using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary><c>query objects</c> lists closed inflection features' values in <c>members</c> with id, name and abbreviation.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class InflectionFeatureSubjectQueryTests(PristineProjectFixture pristine)
{
    private sealed record Seeded(string File, Guid CaseId, Guid GenId, Guid AccId, Guid EmptyId, Guid ComplexId, Guid PhonologicalId);

    private Seeded Seed()
    {
        var file = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, cacheLease);
        Guid caseId = default, genId = default, accId = default, emptyId = default, complexId = default, phId = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var ws = cache.DefaultAnalWs;
            var ms = cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();

            var caseFeature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            ms.FeaturesOC.Add(caseFeature);
            caseFeature.Name.set_String(ws, TsStringUtils.MakeString("Case", ws));
            caseFeature.Abbreviation.set_String(ws, TsStringUtils.MakeString("case", ws));
            caseId = caseFeature.Guid;

            var gen = services.GetInstance<IFsSymFeatValFactory>().Create();
            caseFeature.ValuesOC.Add(gen);
            gen.Name.set_String(ws, TsStringUtils.MakeString("Genitive", ws));
            gen.Abbreviation.set_String(ws, TsStringUtils.MakeString("GEN", ws));
            genId = gen.Guid;

            var acc = services.GetInstance<IFsSymFeatValFactory>().Create();
            caseFeature.ValuesOC.Add(acc);
            acc.Name.set_String(ws, TsStringUtils.MakeString("Accusative", ws));
            acc.Abbreviation.set_String(ws, TsStringUtils.MakeString("ACC", ws));
            accId = acc.Guid;

            var empty = services.GetInstance<IFsClosedFeatureFactory>().Create();
            ms.FeaturesOC.Add(empty);
            empty.Name.set_String(ws, TsStringUtils.MakeString("Empty", ws));
            emptyId = empty.Guid;

            var complex = services.GetInstance<IFsComplexFeatureFactory>().Create();
            ms.FeaturesOC.Add(complex);
            complex.Name.set_String(ws, TsStringUtils.MakeString("Agreement", ws));
            complexId = complex.Guid;

            var ph = cache.LangProject.PhFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            var voice = services.GetInstance<IFsClosedFeatureFactory>().Create();
            ph.FeaturesOC.Add(voice);
            voice.Name.set_String(ws, TsStringUtils.MakeString("voice", ws));
            var plus = services.GetInstance<IFsSymFeatValFactory>().Create();
            voice.ValuesOC.Add(plus);
            plus.Name.set_String(ws, TsStringUtils.MakeString("+", ws));
            phId = voice.Guid;
        });
        loader.Save(cache);
        return new Seeded(file, caseId, genId, accId, emptyId, complexId, phId);
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static JsonObject[] Rows(string file, string where, string select)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "objects", "file:" + file, where, select, Limit: 50), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return [.. outcome.Value!["rows"]!.AsArray().Select(row => row!.AsObject())];
    }

    [Fact]
    public void ClosedInflectionFeaturesExposeOrderedValuesAndEmptyOrNonClosedFeaturesStayClear()
    {
        var seeded = Seed();
        var rows = Rows(seeded.File, "class is inflection_feature", "id,label,members");
        JsonObject ById(Guid guid) => rows.Single(row => row["id"]!.GetValue<string>() == Id(guid));

        var caseMembers = ById(seeded.CaseId)["members"]!.AsArray().Select(item => item!.AsObject()).ToArray();
        Assert.Equal(2, caseMembers.Length);
        Assert.Equal(Id(seeded.AccId), caseMembers[0]["id"]!.GetValue<string>());
        Assert.Equal("Accusative", caseMembers[0]["name"]!.GetValue<string>());
        Assert.Equal("ACC", caseMembers[0]["abbreviation"]!.GetValue<string>());
        Assert.Equal(Id(seeded.GenId), caseMembers[1]["id"]!.GetValue<string>());
        Assert.Equal("Genitive", caseMembers[1]["name"]!.GetValue<string>());
        Assert.Equal("GEN", caseMembers[1]["abbreviation"]!.GetValue<string>());

        Assert.Empty(ById(seeded.EmptyId)["members"]!.AsArray());
        Assert.Null(ById(seeded.ComplexId)["members"]);

        var phRow = Rows(seeded.File, "id is " + Id(seeded.PhonologicalId), "id,members").Single();
        Assert.Null(phRow["members"]);

        Assert.Equal([Id(seeded.CaseId)],
            Rows(seeded.File, $"class is inflection_feature and members has {Id(seeded.GenId)}", "id")
                .Select(row => row["id"]!.GetValue<string>()));
        Assert.Equal([Id(seeded.CaseId)],
            Rows(seeded.File, "class is inflection_feature and members has Accusative", "id")
                .Select(row => row["id"]!.GetValue<string>()));
    }
}
