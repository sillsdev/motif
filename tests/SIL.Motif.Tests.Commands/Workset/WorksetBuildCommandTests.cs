using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Workset;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins <see cref="WorksetBuildCommand"/> over a real, file-backed project with a small Text and one stored hypothesis.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class WorksetBuildCommandTests(PristineProjectFixture pristine)
{
    private static string AddHypothesis(string project, params string[] predictions)
    {
        var added = HypothesisCommands.Add(new AddHypothesisRequest(project, "1.0",
            new HypothesisDraft("n becomes m.", "environment", "n>m", "none-found", Predictions: predictions)));
        Assert.True(added.Succeeded, added.Refusal?.Message);
        return added.Value!.Hypothesis.HypothesisId;
    }

    [Fact]
    public void BuildsEveryPartFromTheLedgerAndTheTexts()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var id = AddHypothesis(project, "kaoman", "bahaam");
        var outcome = WorksetBuildCommand.Run(new WorksetBuildRequest(project, id, Sanity: 5));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var set = outcome.Value!;
        Assert.Equal(["cluster", "negatives", "siblings", "sanity"], set.Parts.Select(part => part.Name));
        Assert.Equal(["kaoman", "bahaam"], set.Words.Take(2));
        Assert.Equal(2, set.Parts[0].Count);
        Assert.Equal(2, set.Parts[1].Count);
        Assert.Contains("kaonan", set.Words);
        Assert.Contains("bahaan", set.Words);
        Assert.Equal(WorksetPlanner.DefaultSeed(id), set.Seed);
        Assert.False(set.Capped);
        Assert.Equal(set.Words.Count, set.Total);
    }

    [Fact]
    public void TheSameHypothesisGivesTheSameSet()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var id = AddHypothesis(project, "kaoman");
        var first = WorksetBuildCommand.Run(new WorksetBuildRequest(project, id)).Value!;
        var second = WorksetBuildCommand.Run(new WorksetBuildRequest(project, id)).Value!;
        Assert.Equal(first.Words, second.Words);
    }

    [Fact]
    public void AnUnknownHypothesisIsRefusedWithATypedCode()
    {
        var project = GroupCorpusFixture.Create(pristine);
        AddHypothesis(project, "kaoman");
        var outcome = WorksetBuildCommand.Run(new WorksetBuildRequest(project, "H-99"));
        Assert.Equal(RefusalCodes.HypothesisNotFound, outcome.Refusal?.Code);
        var noLedger = WorksetBuildCommand.Run(new WorksetBuildRequest(GroupCorpusFixture.Create(pristine), "H-1"));
        Assert.Equal(RefusalCodes.HypothesisNotFound, noLedger.Refusal?.Code);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(5001, 100)]
    [InlineData(500, -1)]
    [InlineData(500, 1001)]
    public void ACapOrSampleOutOfRangeIsRefused(int max, int sanity)
    {
        var outcome = WorksetBuildCommand.Run(new WorksetBuildRequest("unused.fwdata", "H-1", max, sanity));
        Assert.Equal(RefusalCodes.WorksetRequestInvalid, outcome.Refusal?.Code);
    }

    [Fact]
    public void OutWritesOneWordPerLineInTheShapeTrialWordsReads()
    {
        var path = Path.Combine(Path.GetTempPath(), "motif-workset-" + Guid.NewGuid().ToString("N") + ".tsv");
        try
        {
            WorksetBuildCommand.WriteWords(path, ["kaoman", "ñandú", "bahaan"]);
            var bytes = File.ReadAllBytes(path);
            Assert.NotEqual(0xEF, bytes[0]);
            Assert.Equal("kaoman\nñandú\nbahaan\n", System.Text.Encoding.UTF8.GetString(bytes));
            var read = SIL.Motif.Commands.Assess.WordListFile.Resolve(null, path);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            Assert.Equal(["kaoman", "ñandú", "bahaan"], read.Value!);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void BuildingNeverChangesTheProjectFile()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var id = AddHypothesis(project, "kaoman");
        var before = File.ReadAllBytes(project);
        Assert.True(WorksetBuildCommand.Run(new WorksetBuildRequest(project, id)).Succeeded);
        Assert.Equal(before, File.ReadAllBytes(project));
    }
}
