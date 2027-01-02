using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary><c>query lexical-relation-types</c> and <c>query lexical-relations</c> list project relation types and existing links.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class LexicalRelationSubjectQueryTests(PristineProjectFixture pristine)
{
    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private sealed record Seeded(Guid SynType, Guid PartWholeType, Guid BigSense, Guid HugeSense, Guid SynLink, Guid PartWholeLink);

    private static void ClearReferences(string file)
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var list = cache.LangProject.LexDbOA.ReferencesOA;
            if (list is null) return;
            foreach (var item in list.PossibilitiesOS.OfType<ILexRefType>().ToArray())
                foreach (var member in item.MembersOC.ToArray())
                    member.Delete();
        });
        loader.Save(cache);
    }

    private static Seeded Seed(string file)
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, lease);
        Seeded seeded = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analWs = cache.DefaultAnalWs;
            var vernWs = cache.DefaultVernWs;
            var list = cache.LangProject.LexDbOA.ReferencesOA ??=
                services.GetInstance<ICmPossibilityListFactory>().Create();
            foreach (var existing in list.PossibilitiesOS.ToArray())
                list.PossibilitiesOS.Remove(existing);

            var syn = services.GetInstance<ILexRefTypeFactory>().Create();
            list.PossibilitiesOS.Add(syn);
            syn.MappingType = (int)LexRefTypeTags.MappingTypes.kmtSenseCollection;
            syn.Name.set_String(analWs, TsStringUtils.MakeString("Synonyms", analWs));
            syn.Abbreviation.set_String(analWs, TsStringUtils.MakeString("syn.", analWs));

            var partWhole = services.GetInstance<ILexRefTypeFactory>().Create();
            list.PossibilitiesOS.Add(partWhole);
            partWhole.MappingType = (int)LexRefTypeTags.MappingTypes.kmtEntryOrSenseTree;
            partWhole.Name.set_String(analWs, TsStringUtils.MakeString("Whole", analWs));
            partWhole.ReverseName.set_String(analWs, TsStringUtils.MakeString("Part", analWs));

            (ILexEntry Entry, ILexSense Sense) Entry(string form, string gloss)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.Form.set_String(vernWs, TsStringUtils.MakeString(form, vernWs));
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(analWs, TsStringUtils.MakeString(gloss, analWs));
                return (entry, sense);
            }

            var (_, big) = Entry("big", "large");
            var (_, huge) = Entry("huge", "enormous");
            var (hand, _) = Entry("hand", "hand");
            var (finger, _) = Entry("finger", "finger");

            var synLink = services.GetInstance<ILexReferenceFactory>().Create();
            syn.MembersOC.Add(synLink);
            synLink.TargetsRS.Add(big);
            synLink.TargetsRS.Add(huge);
            synLink.Comment.set_String(analWs, TsStringUtils.MakeString("close synonyms", analWs));

            var pwLink = services.GetInstance<ILexReferenceFactory>().Create();
            partWhole.MembersOC.Add(pwLink);
            pwLink.TargetsRS.Add(hand);
            pwLink.TargetsRS.Add(finger);

            seeded = new Seeded(syn.Guid, partWhole.Guid, big.Guid, huge.Guid, synLink.Guid, pwLink.Guid);
        });
        loader.Save(cache);
        return seeded;
    }

    private static JsonArray Query(string file, string subject, string? where = null, string? select = null)
    {
        var outcome = SubjectRunner.Run(null, "file:" + file,
            new SubjectQuery(subject, Where: where, Select: select), null, TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!["rows"]!.AsArray();
    }

    [Fact]
    public void ListsEmptyRelationsWhenNoneExist()
    {
        using var cache = pristine.NewScratch();
        var file = cache.ProjectId.Path;
        cache.Dispose();
        ClearReferences(file);

        var rows = Query(file, "lexical-relations");
        Assert.Empty(rows);
    }

    [Fact]
    public void ListsRelationTypesAndExistingLinksWithFiltering()
    {
        using var cache = pristine.NewScratch();
        var file = cache.ProjectId.Path;
        cache.Dispose();
        var seeded = Seed(file);

        var types = Query(file, "lexical-relation-types",
            select: "id,name,abbreviation,reverse-name,mapping-type,target-kind,directed,count");
        Assert.Equal(2, types.Count);

        var synType = Assert.Single(types, row => row!["id"]!.GetValue<string>() == Id(seeded.SynType))!;
        Assert.Equal("Synonyms", synType["name"]!.GetValue<string>());
        Assert.Equal("syn.", synType["abbreviation"]!.GetValue<string>());
        Assert.Equal("sense-collection", synType["mappingType"]!.GetValue<string>());
        Assert.Equal("sense", synType["targetKind"]!.GetValue<string>());
        Assert.False(synType["directed"]!.GetValue<bool>());
        Assert.Equal(1, synType["count"]!.GetValue<int>());

        var pwType = Assert.Single(types, row => row!["id"]!.GetValue<string>() == Id(seeded.PartWholeType))!;
        Assert.Equal("Whole", pwType["name"]!.GetValue<string>());
        Assert.Equal("Part", pwType["reverseName"]!.GetValue<string>());
        Assert.Equal("entry-or-sense-tree", pwType["mappingType"]!.GetValue<string>());
        Assert.Equal("entry-or-sense", pwType["targetKind"]!.GetValue<string>());
        Assert.True(pwType["directed"]!.GetValue<bool>());

        var relations = Query(file, "lexical-relations",
            select: "id,type-id,type,mapping-type,directed,targets,target-labels,target-count,comment,+members");
        Assert.Equal(2, relations.Count);

        var synRow = Assert.Single(relations, row => row!["id"]!.GetValue<string>() == Id(seeded.SynLink))!;
        Assert.Equal(Id(seeded.SynType), synRow["typeId"]!.GetValue<string>());
        Assert.Equal("Synonyms", synRow["type"]!.GetValue<string>());
        Assert.Equal("sense-collection", synRow["mappingType"]!.GetValue<string>());
        Assert.False(synRow["directed"]!.GetValue<bool>());
        Assert.Equal(2, synRow["targetCount"]!.GetValue<int>());
        Assert.Equal("close synonyms", synRow["comment"]!.GetValue<string>());
        Assert.Equal(2, synRow["members"]!.AsArray().Count);

        var filtered = Query(file, "lexical-relations", where: $"targets has {Id(seeded.BigSense)}");
        Assert.Single(filtered);
        Assert.Equal(Id(seeded.SynLink), filtered[0]!["id"]!.GetValue<string>());

        var directedOnly = Query(file, "lexical-relations", where: "directed is true");
        Assert.Single(directedOnly);
        Assert.Equal(Id(seeded.PartWholeLink), directedOnly[0]!["id"]!.GetValue<string>());
    }
}
