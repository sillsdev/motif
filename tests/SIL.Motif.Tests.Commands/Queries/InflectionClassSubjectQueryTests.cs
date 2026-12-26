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

/// <summary>Covers inflection class matching for affix forms on <c>entries</c> and class columns on <c>objects</c>.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class InflectionClassSubjectQueryTests(PristineProjectFixture pristine)
{
    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private sealed record Seeded(
        Guid Pos,
        Guid ParentClass,
        Guid ChildClass,
        Guid GrandChildClass,
        Guid OtherClass,
        Guid ParentStem,
        Guid ChildStem,
        Guid LexemeRestrictedAffix,
        Guid AlternateRestrictedAffix,
        Guid ProcessRestrictedAffix,
        Guid UnrestrictedAffix);

    private static Seeded Seed(string file)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, cacheLease);
        Seeded result = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var anal = cache.DefaultAnalWs;
            var vern = cache.DefaultVernWs;
            var types = services.GetInstance<IMoMorphTypeRepository>();
            var stemType = types.GetObject(MoMorphTypeTags.kguidMorphStem);
            var suffixType = types.GetObject(MoMorphTypeTags.kguidMorphSuffix);

            var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            pos.Name.set_String(anal, TsStringUtils.MakeString("SynthVerb", anal));

            IMoInflClass MakeClass(string name, string abbr, IMoInflClass? parent = null)
            {
                var cls = services.GetInstance<IMoInflClassFactory>().Create();
                if (parent is null) pos.InflectionClassesOC.Add(cls);
                else parent.SubclassesOC.Add(cls);
                cls.Name.set_String(anal, TsStringUtils.MakeString(name, anal));
                cls.Abbreviation.set_String(anal, TsStringUtils.MakeString(abbr, anal));
                return cls;
            }

            var parentClass = MakeClass("ParentClass", "PC");
            var childClass = MakeClass("ChildClass", "CC", parentClass);
            var grandChildClass = MakeClass("GrandChildClass", "GC", childClass);
            var otherClass = MakeClass("OtherClass", "OC");

            ILexEntry MakeStem(string form, IMoInflClass cls)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = stemType;
                lexeme.Form.set_String(vern, TsStringUtils.MakeString(form, vern));
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = pos;
                msa.InflectionClassRA = cls;
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(anal, TsStringUtils.MakeString(form, anal));
                return entry;
            }

            var parentStem = MakeStem("pstem", parentClass);
            var childStem = MakeStem("cstem", childClass);

            ILexEntry MakeAffix(string form, IMoInflClass? lexemeClass = null, string? altForm = null, IMoInflClass? altClass = null)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var lexeme = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = suffixType;
                lexeme.Form.set_String(vern, TsStringUtils.MakeString(form, vern));
                if (lexemeClass is not null) lexeme.InflectionClassesRC.Add(lexemeClass);
                if (altForm is not null)
                {
                    var alt = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                    entry.AlternateFormsOS.Add(alt);
                    alt.MorphTypeRA = suffixType;
                    alt.Form.set_String(vern, TsStringUtils.MakeString(altForm, vern));
                    if (altClass is not null) alt.InflectionClassesRC.Add(altClass);
                }
                var msa = services.GetInstance<IMoInflAffMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = pos;
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(anal, TsStringUtils.MakeString("aff", anal));
                return entry;
            }

            var lexRestricted = MakeAffix("lax", lexemeClass: childClass);
            var altRestricted = MakeAffix("aax", altForm: "aax2", altClass: grandChildClass);
            var unrestricted = MakeAffix("uax");

            var procEntry = services.GetInstance<ILexEntryFactory>().Create();
            var procForm = services.GetInstance<IMoAffixProcessFactory>().Create();
            procEntry.LexemeFormOA = procForm;
            procForm.MorphTypeRA = suffixType;
            procForm.Form.set_String(vern, TsStringUtils.MakeString("pax", vern));
            procForm.InflectionClassesRC.Add(otherClass);
            var procMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            procEntry.MorphoSyntaxAnalysesOC.Add(procMsa);
            procMsa.PartOfSpeechRA = pos;

            // A compound rule MSA owned by IMoCompoundRule must not count in stem-count.
            var rule = services.GetInstance<IMoEndoCompoundFactory>().Create();
            cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
            rule.Name.set_String(anal, TsStringUtils.MakeString("SynthCompound", anal));
            var leftMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            rule.LeftMsaOA = leftMsa;
            leftMsa.PartOfSpeechRA = pos;
            leftMsa.InflectionClassRA = parentClass;

            result = new Seeded(
                pos.Guid, parentClass.Guid, childClass.Guid, grandChildClass.Guid, otherClass.Guid,
                parentStem.Guid, childStem.Guid,
                lexRestricted.Guid, altRestricted.Guid, procEntry.Guid, unrestricted.Guid);
        });
        loader.Save(cache);
        return result;
    }

    private static JsonObject Run(string file, string subject, string? where = null, string? select = null)
    {
        var outcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest(null, subject, "file:" + file, where, select, Limit: 200), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static string[] Ids(JsonObject answer) =>
        [.. answer["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>())];

    private static string[] List(JsonObject row, string column) =>
        [.. row[column]!.AsArray().Select(item => item!.GetValue<string>())];

    [Fact]
    public void EntriesClassIncludesAffixFormRestrictionsAndAncestorsWhileKeepingStemsUnchanged()
    {
        var file = pristine.CopyProjectFile();
        var seeded = Seed(file);

        var lexRow = Assert.Single(Run(file, "entries", "id is " + Id(seeded.LexemeRestrictedAffix), "id,class")["rows"]!.AsArray())!.AsObject();
        Assert.Equal("ChildClass", lexRow["class"]!.GetValue<string>());

        var altRow = Assert.Single(Run(file, "entries", "id is " + Id(seeded.AlternateRestrictedAffix), "id,class")["rows"]!.AsArray())!.AsObject();
        Assert.Equal("GrandChildClass", altRow["class"]!.GetValue<string>());

        var procRow = Assert.Single(Run(file, "entries", "id is " + Id(seeded.ProcessRestrictedAffix), "id,class,+forms")["rows"]!.AsArray())!.AsObject();
        Assert.Equal("OtherClass", procRow["class"]!.GetValue<string>());
        Assert.Equal("OtherClass", procRow["forms"]![0]!["classes"]![0]!["name"]!.GetValue<string>());

        var unresRow = Assert.Single(Run(file, "entries", "id is " + Id(seeded.UnrestrictedAffix), "id,class")["rows"]!.AsArray())!.AsObject();
        Assert.Null(unresRow["class"]);

        var pStemRow = Assert.Single(Run(file, "entries", "id is " + Id(seeded.ParentStem), "id,class")["rows"]!.AsArray())!.AsObject();
        Assert.Equal("ParentClass", pStemRow["class"]!.GetValue<string>());
        var cStemRow = Assert.Single(Run(file, "entries", "id is " + Id(seeded.ChildStem), "id,class")["rows"]!.AsArray())!.AsObject();
        Assert.Equal("ChildClass", cStemRow["class"]!.GetValue<string>());

        string[] expectedParentMembers = [Id(seeded.ParentStem), Id(seeded.ChildStem), Id(seeded.LexemeRestrictedAffix), Id(seeded.AlternateRestrictedAffix)];
        Assert.Equal(expectedParentMembers.Order(), Ids(Run(file, "entries", "class has \"ParentClass\"")).Order());
        Assert.Equal(expectedParentMembers.Order(), Ids(Run(file, "entries", "class has \"PC\"")).Order());
        Assert.Equal(expectedParentMembers.Order(), Ids(Run(file, "entries", "class has \"" + Id(seeded.ParentClass) + "\"")).Order());

        string[] expectedChildMembers = [Id(seeded.ChildStem), Id(seeded.LexemeRestrictedAffix), Id(seeded.AlternateRestrictedAffix)];
        Assert.Equal(expectedChildMembers.Order(), Ids(Run(file, "entries", "class has \"ChildClass\"")).Order());
        Assert.Equal(expectedChildMembers.Order(), Ids(Run(file, "entries", "class has \"CC\"")).Order());

        Assert.Equal([Id(seeded.ProcessRestrictedAffix)], Ids(Run(file, "entries", "class has \"OtherClass\"")));
        Assert.Null(Run(file, "entries", "class has \"ParentClass\"")["warnings"]);
    }

    [Fact]
    public void ObjectsInflectionClassRowsExposeDirectSubclassesAndStemCount()
    {
        var file = pristine.CopyProjectFile();
        var seeded = Seed(file);

        var rows = Run(file, "objects", "class is inflection_class", "id,label,parent,subclasses,stem-count")["rows"]!.AsArray()
            .Select(row => row!.AsObject()).ToArray();
        JsonObject ById(Guid guid) => rows.Single(row => row["id"]!.GetValue<string>() == Id(guid));

        var parent = ById(seeded.ParentClass);
        Assert.Equal(["ChildClass"], List(parent, "subclasses"));
        Assert.Equal(1, parent["stemCount"]!.GetValue<int>());

        var child = ById(seeded.ChildClass);
        Assert.Equal(["GrandChildClass"], List(child, "subclasses"));
        Assert.Equal(1, child["stemCount"]!.GetValue<int>());

        var grandChild = ById(seeded.GrandChildClass);
        Assert.Empty(List(grandChild, "subclasses"));
        Assert.Equal(0, grandChild["stemCount"]!.GetValue<int>());

        var other = ById(seeded.OtherClass);
        Assert.Empty(List(other, "subclasses"));
        Assert.Equal(0, other["stemCount"]!.GetValue<int>());

        var posRow = Run(file, "objects", "id is " + Id(seeded.Pos), "id,subclasses,stem-count")["rows"]!.AsArray().Single()!.AsObject();
        Assert.Null(posRow["subclasses"]);
        Assert.Null(posRow["stemCount"]);

        Assert.Equal([Id(seeded.ParentClass)], Ids(Run(file, "objects", "class is inflection_class and subclasses has \"ChildClass\"")));
        Assert.Equal(new[] { Id(seeded.ParentClass), Id(seeded.ChildClass) }.Order(),
            Ids(Run(file, "objects", "class is inflection_class and stem-count > 0")).Order());
        Assert.Equal(new[] { Id(seeded.GrandChildClass), Id(seeded.OtherClass) }.Order(),
            Ids(Run(file, "objects", "class is inflection_class and stem-count = 0")).Order());
    }
}
