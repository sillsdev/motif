using SIL.Motif.Host;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// <c>query words --select +analyses,+positions</c> answers what the retired <c>word-context</c> verb and <c>motif_word</c> tool answered,
/// and the approved half of <c>analyses</c>, from the Baseline's stored analyses.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class StoredAnalysesWordsTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-stored-analyses-");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>The analysed word holds approved, disapproved and candidate analyses.</summary>
    private string ProjectWithThreeOpinions(bool capture = true)
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
            var text = SeededProject.SeedText(cache, pristine.Seed);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var approved = cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(text.ApprovedAnalysisId);
                var wordform = (IWfiWordform)approved.Owner;
                IWfiAnalysis Copy()
                {
                    var copy = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                    wordform.AnalysesOC.Add(copy);
                    foreach (var source in approved.MorphBundlesOS)
                    {
                        var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                        copy.MorphBundlesOS.Add(bundle);
                        bundle.MorphRA = source.MorphRA;
                        bundle.MsaRA = source.MsaRA;
                        bundle.SenseRA = source.SenseRA;
                    }
                    return copy;
                }
                cache.LangProject.DefaultUserAgent.SetEvaluation(Copy(), Opinions.disapproves);
                Copy();
            });
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        if (capture)
        {
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            File.SetLastWriteTimeUtc(path, captured.Value!.SourceLastWriteUtc.UtcDateTime.AddMinutes(1));
        }
        return path;
    }

    private static JsonObject Read(string path, string where, string select, string? @in = null, int limit = 25)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(path, "words", null, where, select, Limit: limit, In: @in ?? "texts"), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static JsonObject OnlyRow(JsonObject answer) => Assert.Single(answer["rows"]!.AsArray())!.AsObject();

    [Fact]
    public void AWordReturnsEveryStoredAnalysisWithOpinionIdOccurrencesAndMorphs()
    {
        var path = ProjectWithThreeOpinions();
        using var owner = new FieldWorksSimulator(path).Hold();

        var row = OnlyRow(Read(path, "form is " + SeededProject.AnalysedWordForm, "form,+analyses"));

        var analyses = row["analyses"]!.AsArray().Select(item => item!.AsObject()).ToArray();
        Assert.Equal(["approved", "candidate", "disapproved"], analyses.Select(item => (string)item["opinion"]!).Order());
        Assert.All(analyses, item => Assert.False(string.IsNullOrEmpty((string?)item["id"])));
        Assert.True((int)analyses.Single(item => (string?)item["opinion"] == "approved")["occurrences"]! >= 1);
        Assert.Equal(0, (int)analyses.Single(item => (string?)item["opinion"] == "candidate")["occurrences"]!);
        var morph = analyses[0]["morphs"]![0]!.AsObject();
        Assert.Equal(["form", "gloss", "category", "link"], morph.Select(pair => pair.Key));
    }

    [Fact]
    public void TheRowSaysWhetherTheWordIsInFieldWorksAndTheAnswerNamesTheBaselineAndStaleness()
    {
        var path = ProjectWithThreeOpinions();
        using var owner = new FieldWorksSimulator(path).Hold();
        var list = Path.Combine(_root, "absent.tsv");
        File.WriteAllText(list, "absent-exact-form\t1\n");

        var present = Read(path, "form is " + SeededProject.AnalysedWordForm, "form,+analyses");
        var absent = Read(path, "form is absent-exact-form", "form,+analyses", "file:" + list);

        var row = OnlyRow(present);
        Assert.True((bool)row["inFieldWorks"]!);
        Assert.True(row.ContainsKey("wordLink") && row.ContainsKey("scriptSpelling"));
        Assert.True((bool)present["isStale"]!);
        Assert.NotNull(present["baseline"]!["token"]);
        var missing = OnlyRow(absent);
        Assert.False((bool)missing["inFieldWorks"]!);
        Assert.Empty(missing["analyses"]!.AsArray());
    }

    [Fact]
    public void AWordWithNoStoredAnalysisIsInFieldWorksWithAnEmptyList()
    {
        var path = ProjectWithThreeOpinions();
        using var owner = new FieldWorksSimulator(path).Hold();

        var row = OnlyRow(Read(path, "form is " + SeededProject.UnanalysedWordForm, "form,+analyses"));

        Assert.Empty(row["analyses"]!.AsArray());
        Assert.True((bool)row["inFieldWorks"]!);
    }

    [Fact]
    public void PositionsListEachSegmentAndIndexThatUsesAnAnalysisAndMatchTheCount()
    {
        var path = ProjectWithThreeOpinions();
        using var owner = new FieldWorksSimulator(path).Hold();

        var row = OnlyRow(Read(path, "form is " + SeededProject.AnalysedWordForm, "form,+analyses,+positions"));

        var approved = row["analyses"]!.AsArray().Select(item => item!.AsObject()).Single(item => (string?)item["opinion"] == "approved");
        var positions = Assert.Single(row["positions"]!.AsArray())!.AsObject();
        Assert.Equal((string?)approved["id"], (string?)positions["id"]);
        var spots = positions["positions"]!.AsArray().Select(item => (string)item!).ToArray();
        Assert.Equal((int)approved["occurrences"]!, spots.Length);
        Assert.Matches(@"^[0-9a-f-]{36}:\d+$", spots[0]);
    }

    [Fact]
    public void BeforeABaselineTheAnswerSaysSoAndABudgetedPageStaysWithinEightKilobytes()
    {
        var path = ProjectWithThreeOpinions(capture: false);

        var answer = Read(path, "tokens > 0", "form,tokens,+analyses,+positions", limit: 200);

        Assert.Contains("Baseline", (string?)answer["analysesNote"]);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(answer.ToJsonString()) <= 8 * 1024);
    }

    [Fact]
    public void ABudgetedPageOfRealAnalysesStaysWithinEightKilobytes()
    {
        var path = ProjectWithThreeOpinions();
        using var owner = new FieldWorksSimulator(path).Hold();

        var answer = Read(path, "tokens > 0", "form,tokens,+analyses,+positions", limit: 200);

        Assert.Contains(answer["rows"]!.AsArray(), row => row!["analyses"]!.AsArray().Count > 0);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(answer.ToJsonString()) <= 8 * 1024);
    }

    [Fact]
    public async Task TheCliAnswersWithTheSameRowsAsTheCommand()
    {
        var path = ProjectWithThreeOpinions();
        using var owner = new FieldWorksSimulator(path).Hold();
        var expected = Read(path, "form is " + SeededProject.AnalysedWordForm, "form,+analyses,+positions");

        var result = await CliInProcess.RunAsync(_root, null, false, "query", "words", "--project", path, "--in", "texts",
            "--where", "form is " + SeededProject.AnalysedWordForm, "--select", "form,+analyses,+positions", "--json");

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal(expected["rows"]!.ToJsonString(), JsonNode.Parse(result.Output)!["rows"]!.ToJsonString());
    }
}
