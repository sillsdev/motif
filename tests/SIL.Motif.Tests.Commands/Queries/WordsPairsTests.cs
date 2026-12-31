using SIL.Motif.Tests.TestFixtures;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Requests;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>query words --pair</c> reads base-and-affix pairs from a word source and nothing else.
/// </summary>
public sealed class WordsPairsTests : IDisposable
{
    internal const string Fixture = "kaon\t5\nkaonan\t3\nkaonin\t1\nbaha\t2\nbahaan\t4\nbahain\t1\nlisan\t4\nlis\t1\nsulat\t2\nsulatan\t1\nlisanan\t2\n";

    private readonly string _folder = Directory.CreateTempSubdirectory("words-pairs").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private string Words(string text = Fixture)
    {
        var path = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(path, text);
        return "file:" + path;
    }

    private static JsonObject Ok(SubjectQueryRequest request)
    {
        var outcome = SubjectQueryCommand.Run(request, TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static SubjectQueryRequest Request(string source, string? group = null, string pair = "suffix", int examples = 0) =>
        new(null, "words", In: source, Pair: pair, Group: group, Examples: examples);

    [Fact]
    public void PerXTheGroupsCountBasesAndTokensAndListExamples()
    {
        var answer = Ok(Request(Words(), examples: 2));

        var an = answer["groups"]!.AsArray().Single(group => (string)group!["x"]! == "an")!;
        Assert.Equal(5, (int)an["count"]!);
        Assert.Equal(3 + 4 + 4 + 1 + 2, (long)an["tokens"]!);
        Assert.Equal(5 + 2 + 1 + 4 + 2, (long)an["baseTokens"]!);
        Assert.Equal(2, an["examples"]!.AsArray().Count);
        Assert.Equal("bahaan", (string)an["examples"]![0]!["derived"]!);
        Assert.Equal("suffix", (string)answer["pair"]!["differ"]!);
        Assert.Null(Ok(Request(Words()))["groups"]![0]!["examples"]);
    }

    [Fact]
    public void PerBaseTheGroupsNameTheXsEachBaseTakes()
    {
        var answer = Ok(Request(Words(), group: "base"));

        var kaon = answer["groups"]!.AsArray().Single(group => (string)group!["base"]! == "kaon")!;
        Assert.Equal(["an", "in"], kaon["xs"]!.AsArray().Select(x => (string)x!).ToArray());
        Assert.Equal(2, (int)kaon["count"]!);
    }

    [Fact]
    public void WithKeepsOnlyBasesThatTakeEveryListedX()
    {
        var answer = Ok(Request(Words(), group: "base") with { With = "an,in", X = "an|in" });

        Assert.Equal(["baha", "kaon"], answer["groups"]!.AsArray().Select(group => (string)group!["base"]!).Order().ToArray());
    }

    [Fact]
    public void PrefixPairsTakeTheXBeforeTheBase()
    {
        var answer = Ok(Request(Words("kaon\t2\nmakaon\t3\nnakaon\t1\n"), pair: "prefix"));

        Assert.Equal(["ma", "na"], answer["groups"]!.AsArray().Select(group => (string)group!["x"]!).Order().ToArray());
    }

    [Fact]
    public void GroupsPageWithLimitAndCursor()
    {
        var first = Ok(Request(Words()) with { Limit = 1 });

        Assert.Single(first["groups"]!.AsArray());
        Assert.NotNull(first["nextCursor"]);
        var second = Ok(Request(Words()) with { Limit = 1, Cursor = (string)first["nextCursor"]! });
        Assert.NotEqual((string)first["groups"]![0]!["x"]!, (string)second["groups"]![0]!["x"]!);
    }

    [Fact]
    public void OutWritesEveryGroupAsJsonLines()
    {
        var path = Path.Combine(_folder, "pairs.jsonl");
        var answer = Ok(Request(Words()) with { Out = path, Format = "jsonl" });

        Assert.Equal((int)answer["total"]!, File.ReadAllLines(path).Length);
        Assert.Null(answer["groups"]);
    }

    [Fact]
    public void AnAgentsOutOutsideTheAllowedRootsIsRefusedAndNothingIsWritten()
    {
        var path = Path.Combine(_folder, "agent-pairs.jsonl");
        var project = Path.Combine(_folder, "project.fwdata");

        var outcome = SubjectQueryCommand.Run(Request(Words()) with { ProjectPath = project, Out = path, Format = "jsonl" }, TestActors.Mcp);

        Assert.False(outcome.Succeeded);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.ReadOutOutsideAllowedRoots, outcome.Refusal!.Code);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("at")]
    [InlineData("vs")]
    [InlineData("where")]
    [InlineData("select")]
    public void AGrammarOrRowFlagIsRefusedWithPair(string flag)
    {
        var request = flag switch
        {
            "at" => Request(Words()) with { At = "baseline" },
            "vs" => Request(Words()) with { Vs = "baseline" },
            "where" => Request(Words()) with { Where = "tokens > 1" },
            _ => Request(Words()) with { Select = "form" },
        };

        var outcome = SubjectQueryCommand.Run(request, TestActors.Person);

        Assert.Equal(flag, outcome.Refusal!.Facts!["argument"]);
    }

    [Fact]
    public void ThePairFlagsNeedPair_AndOtherSubjectsRefusePair()
    {
        Assert.Equal("x", SubjectQueryCommand.Run(new SubjectQueryRequest(null, "words", In: Words(), X: "an"), TestActors.Person).Refusal!.Facts!["argument"]);
        Assert.Equal("pair", SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", Pair: "suffix"), TestActors.Person).Refusal!.Facts!["argument"]);
    }

    [Fact]
    public void AnUnknownDifferOrGroupIsRefusedNamingTheChoices()
    {
        Assert.Equal("pair", SubjectQueryCommand.Run(Request(Words(), pair: "infix"), TestActors.Person).Refusal!.Facts!["argument"]);
        Assert.Equal("group", SubjectQueryCommand.Run(Request(Words(), group: "tokens"), TestActors.Person).Refusal!.Facts!["argument"]);
    }

    [Fact]
    public void SegmentsMakeAMultiCharacterGraphemeOneSegmentSoXLengthCountsIt()
    {
        var path = Path.Combine(_folder, "seg.txt");
        File.WriteAllText(path, "ng\n");
        var words = Words("ba\t1\nbang\t2\n");

        var plain = Ok(Request(words) with { MaxX = 1 });
        var segmented = Ok(Request(words) with { MaxX = 1, Segments = path });

        Assert.Empty(plain["groups"]!.AsArray());
        Assert.Equal(["ng"], segmented["groups"]!.AsArray().Select(group => (string)group!["x"]!).ToArray());
    }

    [Fact]
    public void SplitHyphensReadsTheHyphenatedPartsOfAFolderOfTextAsWords()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "texts")).FullName;
        File.WriteAllText(Path.Combine(folder, "a.txt"), "kaon kaonan kaon-in kaon-in");

        var joined = Ok(Request("corpus:" + folder));
        var split = Ok(Request("corpus:" + folder) with { SplitHyphens = true });

        Assert.Equal(["-in", "an"], joined["groups"]!.AsArray().Select(group => (string)group!["x"]!).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["an"], split["groups"]!.AsArray().Select(group => (string)group!["x"]!).ToArray());
    }

    [Fact]
    public void SplitHyphensIsRefusedWithAProjectBecauseFieldWorksDecidesWhatAHyphenDoes()
    {
        var outcome = SubjectQueryCommand.Run(Request(Words()) with { ProjectPath = Path.Combine(_folder, "p.fwdata"), SplitHyphens = true },
            TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Contains("Valid Characters", outcome.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AFolderReadWithNoProjectSaysItsWordsAreSplitApproximately()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "texts")).FullName;
        File.WriteAllText(Path.Combine(folder, "a.txt"), "kaon kaonan");

        var read = Ok(Request("corpus:" + folder));

        Assert.Contains("approximately", (string)read["corpus"]!["splitting"]!, StringComparison.Ordinal);
        Assert.Null(Ok(Request(Words()))["corpus"]!["splitting"]);
    }

    [Fact]
    public void ExamplesAreOffByDefaultAndCappedAtTheNumberAsked()
    {
        Assert.Null(Ok(Request(Words()))["groups"]![0]!["examples"]);
        var an = Ok(Request(Words(), examples: 1))["groups"]!.AsArray().Single(group => (string)group!["x"]! == "an")!;
        Assert.Single(an["examples"]!.AsArray());
        Assert.Equal("bahaan", (string)an["examples"]![0]!["derived"]!);
        Assert.Equal(4, (long)an["examples"]![0]!["derivedTokens"]!);
        Assert.Equal(2, (long)an["examples"]![0]!["baseTokens"]!);
    }

    [Fact]
    public void APageOverTheReadBudgetIsRefusedNotCut()
    {
        var text = string.Concat(Enumerable.Range(0, 190).SelectMany(index => new[] { $"baseaaaaaaaaaaaaaaaa{index:D3}\t1\n", $"baseaaaaaaaaaaaaaaaa{index:D3}x{index:D3}\t1\n" }));

        var outcome = SubjectQueryCommand.Run(Request(Words(text), group: "base") with { Limit = 200 }, TestActors.Person);

        Assert.Equal("words.pairs-over-budget", outcome.Refusal!.Code);
        Assert.True(int.Parse(outcome.Refusal.Facts!["bytes"]) > int.Parse(outcome.Refusal.Facts["budgetBytes"]));
        Assert.Contains("--out", outcome.Refusal.Message);
        var small = Ok(Request(Words(text), group: "base") with { Limit = 5 });
        Assert.Equal(5, small["groups"]!.AsArray().Count);
        Assert.Null(small["truncated"]);
    }
}
