using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The two-way Guide link read: the guide subject and the guide column of objects, entries, msas and senses.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class GuideLinksQueryTests(PristineProjectFixture pristine)
{
    private readonly string _file = Seed(pristine.CopyProjectFile());

    private static string Seed(string file)
    {
        using var cache = new FwDataProjectLoader().LoadCache(file);
        SeededGdrs.Seed(cache);
        SeededGdrs.SeedLinks(cache);
        new FwDataProjectLoader().Save(cache);
        return file;
    }

    private JsonObject Read(string subject, string? where = null, string? select = null)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(_file, subject, At: "file:" + _file, Where: where, Select: select));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private (Guid Entry, string EntryId) LinkedEntry()
    {
        using var cache = new FwDataProjectLoader().LoadCache(_file);
        var index = GuideLinkIndex.Build(cache);
        var entry = Assert.Single(index.Sections, section => section.Number == SeededGdrs.LinksRecord).Links.Single(link =>
            cache.ServiceLocator.ObjectRepository.TryGetObject(link, out var found) && found is ILexEntry);
        return (entry, CanonicalId.FromGuid(entry).Value);
    }

    [Fact]
    public void ASectionLinkedToAnOwnerCoversWhatItOwnsFromBothDirections()
    {
        var (entry, entryId) = LinkedEntry();
        using var cache = new FwDataProjectLoader().LoadCache(_file);
        var owned = ((ILexEntry)cache.ServiceLocator.ObjectRepository.GetObject(entry)).LexemeFormOA;
        var ownedId = CanonicalId.FromGuid(owned.Guid).Value;

        var sections = Read("guide", $"cites is {ownedId}", "id,number,links");
        var row = Assert.Single(sections["rows"]!.AsArray())!;
        Assert.Equal(SeededGdrs.LinksRecord, row["number"]!.GetValue<string>());

        var objects = Read("entries", "guide is " + SeededGdrs.LinksRecord, "id,guide");
        Assert.Equal(entryId, Assert.Single(objects["rows"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Empty(Read("entries", "guide is GDR-2")["rows"]!.AsArray());
        Assert.Equal(1, Read("senses", "guide is " + SeededGdrs.LinksRecord)["total"]!.GetValue<int>());
    }

    [Fact]
    public void TheCitedPresetListsTheLinkedObjectsAndAMissingOneSaysSo()
    {
        var rows = Read("guide", $"number is {SeededGdrs.LinksRecord}", "id,+cited")["rows"]!.AsArray();
        var cited = Assert.Single(rows)!["cited"]!.AsArray();
        Assert.Contains(cited, item => item!["class"]!.GetValue<string>() == "LexEntry");
        Assert.Contains(cited, item => item!["class"]!.GetValue<string>() == "missing");
    }

    [Fact]
    public void AnUnknownSectionIsNotFoundNotAnEmptyList()
    {
        foreach (var (subject, where) in new[] { ("guide", "id is GDR-404"), ("entries", "guide is GDR-404"), ("objects", "guide in GDR-2,GDR-404") })
        {
            var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(_file, subject, At: "file:" + _file, Where: where));
            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.GdrNotFound, outcome.Refusal!.Code);
        }
    }

    [Fact]
    public void BuildingTheIndexAgainFromTheSameProjectGivesTheSameRows()
    {
        var first = Read("guide", select: "id,number,links,words,cites")["rows"]!.ToJsonString();
        Assert.Equal(first, Read("guide", select: "id,number,links,words,cites")["rows"]!.ToJsonString());
        Assert.Contains(SeededGdrs.LinksRecord, first);
    }
}
