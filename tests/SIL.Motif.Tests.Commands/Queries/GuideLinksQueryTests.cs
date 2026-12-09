using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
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

    private (string Project, string Words) WordsProject()
    {
        using var cache = pristine.NewScratch();
        Guid wordform = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString("zorbul", cache.DefaultVernWs)).Guid);
        SeededGdrs.Seed(cache);
        SeededGdrs.SeedLinkedRecord(cache, "GDR-W", wordform);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "source-root");
        Directory.CreateDirectory(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var words = Path.Combine(Path.GetDirectoryName(path)!, "words.tsv");
        File.WriteAllText(words, "zorbul\t3\nplain\t1\n");
        return (path, words);
    }

    [Fact]
    public void AWordLinkedAsAWordformIsFoundByItsSectionAndShowsItsSections()
    {
        var (project, words) = WordsProject();
        var rows = Run(new SubjectQueryRequest(project, "words", Where: "guide is GDR-W", Select: "form,guide", In: "file:" + words));
        var row = Assert.Single(rows["rows"]!.AsArray())!;
        Assert.Equal("zorbul", row["form"]!.GetValue<string>());
        Assert.Equal("GDR-W", row["guide"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(RefusalCodes.GdrNotFound,
            Refused(new SubjectQueryRequest(project, "words", Where: "guide is GDR-404", In: "file:" + words)).Code);
    }

    [Fact]
    public void WordsAndReadingsRefuseTheGuideColumnWhereTheBaselineIsNotTheState()
    {
        var (project, words) = WordsProject();
        var other = Refused(new SubjectQueryRequest(project, "words", At: "P-1", Where: "guide is GDR-W", In: "file:" + words));
        Assert.Equal(RefusalCodes.GuideAtBaselineOnly, other.Code);
        Assert.Contains("baseline", other.Facts["next"]);
        var trial = Refused(new SubjectQueryRequest(project, "readings", Where: "guide is GDR-W", In: "trial:job-1"));
        Assert.Equal(RefusalCodes.GuideAtBaselineOnly, trial.Code);
        Assert.Equal("readings", trial.Facts["subject"]);
    }

    [Fact]
    public void AGuideRowLargerThanTheReadBudgetIsRefusedNotSentWhole()
    {
        var huge = new JsonObject { ["id"] = "g-1", ["evidence"] = new string('x', 9000) };
        var page = new JsonObject { ["rows"] = new JsonArray(huge) };
        var refusal = GuideSubject.OverBudget(SIL.Motif.Contract.Query.Subjects.ReadSubjects.Guide, page);
        Assert.Equal(RefusalCodes.GuideRowOverBudget, refusal!.Code);
        Assert.Equal("g-1", refusal.Facts["section"]);
        Assert.Null(GuideSubject.OverBudget(SIL.Motif.Contract.Query.Subjects.ReadSubjects.Guide, new JsonObject { ["rows"] = new JsonArray(new JsonObject { ["id"] = "g-2" }) }));
        Assert.Null(GuideSubject.OverBudget(SIL.Motif.Contract.Query.Subjects.ReadSubjects.Entries, page));
    }

    private JsonObject Run(SubjectQueryRequest request)
    {
        var outcome = SubjectQueryCommand.Run(request);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static Refusal Refused(SubjectQueryRequest request)
    {
        var outcome = SubjectQueryCommand.Run(request);
        Assert.False(outcome.Succeeded);
        return outcome.Refusal!;
    }
}
