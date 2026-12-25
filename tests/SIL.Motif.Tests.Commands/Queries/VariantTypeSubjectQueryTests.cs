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

/// <summary><c>query objects</c> reads variant types as the <c>variant_type</c> class, with <c>slots</c> and <c>features</c> on <c>LexEntryInflType</c>.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class VariantTypeSubjectQueryTests(PristineProjectFixture pristine)
{
    private const string Columns = "id,class,liblcm-class,label,abbreviation,parent,slots,features,uses";

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private sealed record Seeded(Guid Parent, Guid Subtype, Guid EmptySubtype, Guid EntryRef);

    private static Seeded Seed(string file)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, cacheLease);
        Seeded result = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var ws = cache.DefaultAnalWs;
            var list = cache.LangProject.LexDbOA.VariantEntryTypesOA ??=
                services.GetInstance<ICmPossibilityListFactory>().Create();

            var parent = services.GetInstance<ILexEntryTypeFactory>().Create();
            list.PossibilitiesOS.Add(parent);
            parent.Name.set_String(ws, TsStringUtils.MakeString("Irregularly Inflected Form", ws));
            parent.Abbreviation.set_String(ws, TsStringUtils.MakeString("irr.", ws));

            var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            pos.Name.set_String(ws, TsStringUtils.MakeString("Verb", ws));

            IMoInflAffixSlot MakeSlot(string name)
            {
                var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
                pos.AffixSlotsOC.Add(slot);
                slot.Name.set_String(ws, TsStringUtils.MakeString(name, ws));
                return slot;
            }

            var slotTense = MakeSlot("Tense");
            var slotAspect = MakeSlot("Aspect");

            var featureSystem = cache.LangProject.MsFeatureSystemOA ??=
                services.GetInstance<IFsFeatureSystemFactory>().Create();
            var tense = services.GetInstance<IFsClosedFeatureFactory>().Create();
            featureSystem.FeaturesOC.Add(tense);
            tense.Name.set_String(ws, TsStringUtils.MakeString("Tense", ws));
            var pst = services.GetInstance<IFsSymFeatValFactory>().Create();
            tense.ValuesOC.Add(pst);
            pst.Name.set_String(ws, TsStringUtils.MakeString("PST", ws));

            var subtype = services.GetInstance<ILexEntryInflTypeFactory>().Create();
            parent.SubPossibilitiesOS.Add(subtype);
            subtype.Name.set_String(ws, TsStringUtils.MakeString("Past irregular", ws));
            subtype.Abbreviation.set_String(ws, TsStringUtils.MakeString("pst.irr", ws));
            subtype.SlotsRC.Add(slotTense);
            subtype.SlotsRC.Add(slotAspect);
            subtype.InflFeatsOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            var spec = services.GetInstance<IFsClosedValueFactory>().Create();
            subtype.InflFeatsOA.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = tense;
            spec.ValueRA = pst;

            var emptySubtype = services.GetInstance<ILexEntryInflTypeFactory>().Create();
            list.PossibilitiesOS.Add(emptySubtype);
            emptySubtype.Name.set_String(ws, TsStringUtils.MakeString("Bare irregular", ws));

            var entry = services.GetInstance<ILexEntryFactory>().Create();
            var entryRef = services.GetInstance<ILexEntryRefFactory>().Create();
            entry.EntryRefsOS.Add(entryRef);
            entryRef.RefType = LexEntryRefTags.krtVariant;
            entryRef.VariantEntryTypesRS.Add(subtype);

            result = new Seeded(parent.Guid, subtype.Guid, emptySubtype.Guid, entryRef.Guid);
        });
        loader.Save(cache);
        return result;
    }

    private static JsonObject[] Rows(string file, string subject, string where, string select)
    {
        var outcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest(null, subject, "file:" + file, where, select, Limit: 50), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return [.. outcome.Value!["rows"]!.AsArray().Select(row => row!.AsObject())];
    }

    private static string[] List(JsonObject row, string column) =>
        [.. row[column]!.AsArray().Select(item => item!.GetValue<string>())];

    [Fact]
    public void VariantTypesExposeClassParentSlotsFeaturesAndUses()
    {
        var file = pristine.CopyProjectFile();
        var seeded = Seed(file);

        var rows = Rows(file, "objects", "class is variant_type", Columns);

        var parent = rows.Single(row => row["id"]!.GetValue<string>() == Id(seeded.Parent));
        Assert.Equal("variant_type", parent["class"]!.GetValue<string>());
        Assert.Equal("LexEntryType", parent["liblcmClass"]!.GetValue<string>());
        Assert.Equal("Irregularly Inflected Form", parent["label"]!.GetValue<string>());
        Assert.Equal("irr.", parent["abbreviation"]!.GetValue<string>());
        Assert.Null(parent["parent"]);
        Assert.Null(parent["slots"]);
        Assert.Null(parent["features"]);

        var subtype = rows.Single(row => row["id"]!.GetValue<string>() == Id(seeded.Subtype));
        Assert.Equal("LexEntryInflType", subtype["liblcmClass"]!.GetValue<string>());
        Assert.Equal("Past irregular", subtype["label"]!.GetValue<string>());
        Assert.Equal("pst.irr", subtype["abbreviation"]!.GetValue<string>());
        Assert.Equal("Irregularly Inflected Form", subtype["parent"]!.GetValue<string>());
        Assert.Equal(["Aspect", "Tense"], List(subtype, "slots"));
        Assert.Equal(["Tense:PST"], List(subtype, "features"));
        Assert.Equal(1, subtype["uses"]!.GetValue<int>());

        var empty = rows.Single(row => row["id"]!.GetValue<string>() == Id(seeded.EmptySubtype));
        Assert.Equal("LexEntryInflType", empty["liblcmClass"]!.GetValue<string>());
        Assert.Null(empty["parent"]);
        Assert.Empty(List(empty, "slots"));
        Assert.Empty(List(empty, "features"));
        Assert.Equal(0, empty["uses"]!.GetValue<int>());

        var bySlot = Rows(file, "objects", "class is variant_type and slots has Tense", "label");
        Assert.Equal(["Past irregular"], bySlot.Select(row => row["label"]!.GetValue<string>()).ToArray());

        var byFeature = Rows(file, "objects", "class is variant_type and features has Tense:PST", "label");
        Assert.Equal(["Past irregular"], byFeature.Select(row => row["label"]!.GetValue<string>()).ToArray());

        var uses = Rows(file, "uses", "target-kind is variant_type", "target,user-kind,user");
        var use = Assert.Single(uses);
        Assert.Equal(Id(seeded.Subtype), use["target"]!.GetValue<string>());
        Assert.Equal("LexEntryRef", use["userKind"]!.GetValue<string>());
        Assert.Equal(Id(seeded.EntryRef), use["user"]!.GetValue<string>());
    }
}
