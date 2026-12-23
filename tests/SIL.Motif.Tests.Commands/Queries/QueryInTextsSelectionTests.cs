using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Host;
using SIL.Motif.Worker.Store;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>
/// <c>query words --in texts</c> reads the Texts the default Selection measures (#1357), the set Assess composes from, and
/// <c>--in texts:&lt;guids&gt;</c> reads exactly the Texts it names. Three Texts: A (alpha), B (beta), C (gamma, alpha).
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class QueryInTextsSelectionTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-query-in-texts", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private (string Path, Guid A, Guid B, Guid C) Project(params string[] extraWords)
    {
        Directory.CreateDirectory(_root);
        using var cache = pristine.NewScratch();
        var ids = new List<Guid>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var vern = cache.DefaultVernWs;
            foreach (var (name, words) in new[] { ("A", new[] { "alpha", "alpha" }), ("B", ["beta"]), ("C", ["gamma", "alpha", .. extraWords]) })
            {
                var text = services.GetInstance<ITextFactory>().Create();
                text.Name.set_String(cache.DefaultAnalWs, name);
                var contents = services.GetInstance<IStTextFactory>().Create();
                text.ContentsOA = contents;
                var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
                contents.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(string.Join(' ', words), vern);
                var segment = services.GetInstance<ISegmentFactory>().Create();
                paragraph.SegmentsOS.Add(segment);
                foreach (var word in words)
                    segment.AnalysesRS.Add(services.GetInstance<IWfiWordformRepository>().TryGetObject(TsStringUtils.MakeString(word, vern), out var found)
                        ? found : services.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString(word, vern)));
                paragraph.ParseIsCurrent = true;
                ids.Add(text.Guid);
            }
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return (cache.ProjectId.Path, ids[0], ids[1], ids[2]);
    }

    private static SetDefaultSelectionRequest Default(string path, IReadOnlyList<Guid> included, IReadOnlyList<Guid> excluded) =>
        new(path, "Default", included, [], SelectionLimitPolicy.Estimated(ParserWorkLimit.Default)) { ExcludedTextIds = excluded };

    private static JsonObject Read(string path, string? @in)
    {
        var outcome = WordsSubject.Run(new SubjectQueryRequest(path, "words", In: @in, Limit: 50), null, TestActors.Person, default);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static Dictionary<string, long> Rows(JsonObject answer) =>
        answer["rows"]!.AsArray().ToDictionary(row => row!["form"]!.GetValue<string>(), row => row!["tokens"]!.GetValue<long>());

    [Theory]
    [InlineData(null, "form,shape", "runs 1, loads 1")]
    // A parser may start, so the Baseline is released before the query and loaded again for the shapes.
    [InlineData("baseline", "form,parse.state,shape", "runs 1, loads 2")]
    public void ATextsReadWithShapesRunsItsQueryOnceAndHoldsNoLoadThroughAParse(string? at, string select, string expected)
    {
        // More words than one small first page holds, so a query repeated to fill the page would show.
        var (path, _, _, _) = Project([.. Enumerable.Range(0, 40).Select(index => "word" + (char)('a' + index / 26) + (char)('a' + index % 26))]);
        Capture(path);
        var runs = 0;
        using var tally = CostTally.Start();

        // The engine drops --at, so no parser runs; with --at the read is still shaped as a parse read.
        var outcome = WordsSubject.Run(new SubjectQueryRequest(path, "words", In: "texts", At: at, Select: select),
            null, TestActors.Person, default, forms => { runs++; return CorpusQueryCommand.Forms(forms with { At = null }, TestActors.Person); });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.Equal(43, outcome.Value!["rows"]!.AsArray().Count);
        Assert.Equal(expected, $"runs {runs}, loads {tally.ProjectLoads}");
    }

    [Fact]
    public void ATextsReadAfterTheProjectChangedPastTheBaselineReadsTheSavedProject()
    {
        var (path, _, _, _) = Project();
        Capture(path);
        var captured = File.GetLastWriteTimeUtc(path);
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadCache(path))
        {
            var vern = cache.DefaultVernWs;
            var beta = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(word => word.Form.get_String(vern).Text == "beta");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
                () => beta.Form.set_String(vern, TsStringUtils.MakeString("delta", vern)));
            loader.SavePrivate(cache);
        }
        Assert.NotEqual(captured, File.GetLastWriteTimeUtc(path));

        var rows = Rows(Read(path, "texts"));

        Assert.Contains("delta", rows.Keys);
        Assert.DoesNotContain("beta", rows.Keys);
    }

    private void Capture(string path)
    {
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path, NoBackground: true), Path.Combine(_root, "baselines"));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
    }

    [Fact]
    public void ADefaultThatIncludesTwoOfThreeTextsAndExcludesOneReadsTheSameWordsAssessComposes()
    {
        var (path, a, b, _) = Project();
        Assert.True(SelectionCommands.SetDefault(Default(path, [a, b], [b])).Succeeded);

        var answer = Read(path, "texts");

        var rows = Rows(answer);
        Assert.Equal(new Dictionary<string, long> { ["alpha"] = 2 }, rows);
        Assert.Equal("default-selection", answer["texts"]!["from"]!.GetValue<string>());
        Assert.Equal("Default", answer["texts"]!["selection"]!.GetValue<string>());
        Assert.Equal([a.ToString("D")], answer["texts"]!["ids"]!.AsArray().Select(id => id!.GetValue<string>()));
        using var cache = new FwDataProjectLoader().LoadCache(path);
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "assess.motif.db"),
            new ProjectLocator(path, cache.ProjectId.Name), MotifSchema.CurrentSchema, new Version(1, 0));
        var composed = SelectionComposer.Compose(cache, new SelectionRequest(false, [a, b], [], false, null, ExcludedTextIds: [b]),
            new AssessmentRepository(database));
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Assert.Equal(composed.Value!.Selection.Words.Order(), rows.Keys.Order());
            }

    [Fact]
    public void ADefaultThatOnlyExcludesReadsEveryOtherText()
    {
        var (path, _, _, c) = Project();
        Assert.True(SelectionCommands.SetDefault(Default(path, [], [c])).Succeeded);

        Assert.Equal(new Dictionary<string, long> { ["alpha"] = 2, ["beta"] = 1 }, Rows(Read(path, null)));
    }

    [Fact]
    public void ADefaultWithNoListsReadsEveryText()
    {
        var (path, _, _, _) = Project();
        Assert.True(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(path, "Default", [], ["alpha"],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default))).Succeeded);

        var answer = Read(path, "texts");

        Assert.Equal(new Dictionary<string, long> { ["alpha"] = 3, ["beta"] = 1, ["gamma"] = 1 }, Rows(answer));
        Assert.Equal("all", answer["texts"]!["from"]!.GetValue<string>());
    }

    [Fact]
    public void AnExplicitSubsetOverridesTheDefault()
    {
        var (path, a, b, c) = Project();
        Assert.True(SelectionCommands.SetDefault(Default(path, [a], [])).Succeeded);

        var answer = Read(path, $"texts:{b:D},{c:D}");

        Assert.Equal(new Dictionary<string, long> { ["alpha"] = 1, ["beta"] = 1, ["gamma"] = 1 }, Rows(answer));
        Assert.Equal("explicit", answer["texts"]!["from"]!.GetValue<string>());
        Assert.Equal(2, answer["texts"]!["count"]!.GetValue<int>());
        Assert.Equal($"texts:{b:D},{c:D}", answer["in"]!.GetValue<string>());
    }

    [Fact]
    public void AnUnknownTextGuidIsRefusedWithTheTextsListNext()
    {
        var (path, _, _, _) = Project();
        var unknown = Guid.NewGuid();

        var outcome = WordsSubject.Run(new SubjectQueryRequest(path, "words", In: $"texts:{unknown:D}"), null, TestActors.Person, default);

        Assert.False(outcome.Succeeded);
        Assert.Equal("query.text-not-found", outcome.Refusal!.Code);
        Assert.Equal(unknown.ToString("D"), outcome.Refusal.Facts!["textId"]);
        Assert.Equal(path, outcome.Refusal.Facts["project"]);
        Assert.NotNull(SIL.Motif.Contract.Commands.RefusalCatalog.Specs["query.text-not-found"].Next);
    }

    [Fact]
    public void AMalformedGuidListIsRefusedAsAnInvalidSource()
    {
        var (path, _, _, _) = Project();

        var outcome = WordsSubject.Run(new SubjectQueryRequest(path, "words", In: "texts:not-a-guid"), null, TestActors.Person, default);

        Assert.False(outcome.Succeeded);
        Assert.Equal("query.invalid", outcome.Refusal!.Code);
    }
}
