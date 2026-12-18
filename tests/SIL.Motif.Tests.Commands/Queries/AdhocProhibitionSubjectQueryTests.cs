using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary><c>query objects</c> reads ad hoc prohibitions as the <c>adhoc_prohibition</c> class, with adjacency and members.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class AdhocProhibitionSubjectQueryTests(PristineProjectFixture pristine)
{
    private const string Columns = "id,class,label,member-count,adjacency,member-ids,member-labels,disabled";

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private sealed record Seeded(Guid Allomorph, Guid Morpheme, Guid FirstForm, Guid SecondForm, Guid FirstMsa);

    private static Seeded Seed(string file)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, cacheLease);
        var entries = cache.LangProject.LexDbOA.Entries.Where(entry => entry.LexemeFormOA is not null && entry.MorphoSyntaxAnalysesOC.Any()).Take(2).ToArray();
        Seeded result = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.MorphologicalDataOA;
            var allo = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
            data.AdhocCoProhibitionsOC.Add(allo);
            allo.FirstAllomorphRA = entries[0].LexemeFormOA;
            allo.RestOfAllosRS.Add(entries[1].LexemeFormOA);
            allo.Adjacency = 4;
            allo.Disabled = true;
            var morph = cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create();
            data.AdhocCoProhibitionsOC.Add(morph);
            var msa = entries[0].MorphoSyntaxAnalysesOC.First();
            morph.FirstMorphemeRA = msa;
            morph.Adjacency = 0;
            result = new Seeded(allo.Guid, morph.Guid, entries[0].LexemeFormOA.Guid, entries[1].LexemeFormOA.Guid, msa.Guid);
        });
        loader.Save(cache);
        return result;
    }

    [Fact]
    public void AnAdHocProhibitionShowsItsAdjacencyDisabledFlagAndMembersWithoutReadingTheFwdata()
    {
        var file = pristine.CopyProjectFile();
        var seeded = Seed(file);
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "objects", "file:" + file, "class is adhoc_prohibition", Columns, Limit: 50), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var rows = outcome.Value!["rows"]!.AsArray().Select(row => row!.AsObject()).ToArray();
        Assert.Equal(2, rows.Length);

        var allo = rows.Single(row => row["id"]!.GetValue<string>() == Id(seeded.Allomorph));
        Assert.Equal("adhoc_prohibition", allo["class"]!.GetValue<string>());
        Assert.Equal(4, allo["adjacency"]!.GetValue<int>());
        Assert.Equal(2, allo["memberCount"]!.GetValue<int>());
        Assert.True(allo["disabled"]!.GetValue<bool>());
        Assert.Equal($"{Id(seeded.FirstForm)}, {Id(seeded.SecondForm)}", allo["memberIds"]!.GetValue<string>());
        Assert.Equal(2, allo["memberLabels"]!.GetValue<string>().Split(", ").Length);

        var morph = rows.Single(row => row["id"]!.GetValue<string>() == Id(seeded.Morpheme));
        Assert.Equal(0, morph["adjacency"]!.GetValue<int>());
        Assert.Equal(Id(seeded.FirstMsa), morph["memberIds"]!.GetValue<string>());
        Assert.False(morph["disabled"]!.GetValue<bool>());
    }

    [Fact]
    public void OtherObjectsHaveNoAdjacencyOrMembersColumnsFilled()
    {
        var file = pristine.CopyProjectFile();
        Seed(file);
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "objects", "file:" + file, "class is phoneme", Columns, Limit: 5), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        foreach (var row in outcome.Value!["rows"]!.AsArray())
        {
            Assert.Null(row!["adjacency"]);
            Assert.Null(row["memberIds"]);
        }
    }
}
