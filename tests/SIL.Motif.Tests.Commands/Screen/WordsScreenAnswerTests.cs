using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Screen;

/// <summary>
/// The screen of a project's Texts is <c>query words --in texts --group parse.state</c>: may parse is parsed, cannot parse is none,
/// and undecided is capped, timed-out, failed or unsegmentable, by types and tokens, as the retired screen verb counted them.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class WordsScreenAnswerTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _cache = Directory.CreateTempSubdirectory("words-screen-cache").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_cache, true); } catch (IOException) { }
    }

    // kaonan/bahaan parse, baha has none, lisan caps, Lisan inherits lisan's cap (#2619), unseg is unsegmentable.
    private sealed class RecordedBuilder : IRealizesIndexBuilder
    {
        public string Identity => "recorded-parser-build-0001";

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var lines = new StringBuilder();
            foreach (var word in words)
            {
                var flags = word switch { "lisan" => ",\"capped\":true", "Lisan" or "unseg" => ",\"invalidShape\":true", _ => "" };
                var analyses = word is "kaonan" or "bahaan" or "lisan" ? "[{\"morphs\":[{\"form\":\"f\",\"msa\":\"m\"}]}]" : "[]";
                lines.Append($"{{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"word\":\"{word}\"{flags},\"analyses\":{analyses}}}\n");
            }
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-words-screen").FullName, "analyses.jsonl");
            File.WriteAllText(path, lines.ToString());
            return path;
        }
    }

    // Adds a word with no lowercase twin so the unsegmentable bucket stays distinct from capped lisan (#2619).
    private static string WithUnsegmentableWord(string project)
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(project)!;
        using var cache = loader.LoadCacheForWrite(project, lease);
        var services = cache.ServiceLocator;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var segment = services.GetInstance<ISegmentRepository>().AllInstances().First();
            var wordform = services.GetInstance<IWfiWordformFactory>().Create(
                TsStringUtils.MakeString("unseg", cache.DefaultVernWs));
            segment.AnalysesRS.Add(wordform);
        });
        loader.Save(cache);
        return project;
    }

    private System.Text.Json.Nodes.JsonObject Read(string project, string? select, string? group)
    {
        var request = new SubjectQueryRequest(project, "words", In: "texts", At: "file:" + project, Select: select, Group: group, Limit: 50);
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = project }, TestActors.Person, null, default, new RecordedBuilder(), _cache));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static long Count(System.Text.Json.Nodes.JsonNode? node) => long.Parse(node!.ToJsonString());

    [Fact]
    public void GroupingTheTextsByParseStateCountsTypesAndTokensAsTheScreenDid()
    {
        var answer = Read(WithUnsegmentableWord(GroupCorpusFixture.Create(pristine)), null, "parse.state");
        var groups = answer["groups"]!.AsArray().ToDictionary(group => (string)group!["parseState"]!, group => (Count(group!["types"]), Count(group["tokens"])));
        Assert.Equal((2L, 5L), groups["parsed"]);
        Assert.Equal((1L, 1L), groups["none"]);
        Assert.Equal((2L, 2L), groups["capped"]);
        Assert.Equal((1L, 1L), groups["unsegmentable"]);
        Assert.Equal(4, groups.Count);
    }

    [Fact]
    public void EachWordKeepsTheStateTheScreenGaveIt()
    {
        var answer = Read(WithUnsegmentableWord(GroupCorpusFixture.Create(pristine)), "form,tokens,parse.state", null);
        var states = answer["rows"]!.AsArray().ToDictionary(row => (string)row!["form"]!, row => (string)row!["parseState"]!);
        Assert.Equal(new Dictionary<string, string>
        {
            ["kaonan"] = "parsed", ["bahaan"] = "parsed", ["baha"] = "none",
            ["lisan"] = "capped", ["Lisan"] = "capped", ["unseg"] = "unsegmentable",
        }, states);
    }
}
