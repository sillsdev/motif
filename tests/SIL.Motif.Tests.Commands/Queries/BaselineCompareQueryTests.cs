using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>--vs</c>: two parses of one corpus compared word by word as <c>change</c>.</summary>
public sealed class BaselineCompareQueryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("baseline-query").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string Guid(string text) => new System.Guid(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToString("D");

    // A reading is a list of morph texts; the ids come from the texts, so the same morphs make the same reading.
    private static string Line(string word, bool capped, bool timedOut, params string[][] readings)
    {
        var analyses = new JsonArray();
        foreach (var reading in readings)
        {
            var morphs = new JsonArray();
            foreach (var text in reading) morphs.Add(new JsonObject { ["form"] = Guid("f" + text), ["msa"] = Guid("m" + text), ["inflType"] = null, ["guessedString"] = null });
            analyses.Add(new JsonObject { ["morphs"] = morphs });
        }
        return new JsonObject
        {
            ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0,
            ["capped"] = capped, ["timedOut"] = timedOut, ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    private static string[] R(params string[] morphs) => morphs;

    private static readonly string[] Words = ["gain", "lose", "more", "fewer", "swap", "same", "none", "capnow", "capbase", "failnow", "slow"];

    private static readonly long[] Counts = [100, 50, 20, 10, 8, 6, 4, 3, 2, 1, 1];

    // Each grammar's recording is chosen by the text of its file.
    private static readonly Dictionary<string, string[]> Recordings = new()
    {
        ["base"] =
        [
            Line("gain", false, false), Line("lose", false, false, R("a")), Line("more", false, false, R("a")),
            Line("fewer", false, false, R("a"), R("b")), Line("swap", false, false, R("a")), Line("same", false, false, R("a"), R("b")),
            Line("none", false, false), Line("capnow", false, false), Line("capbase", true, false, R("a")), Line("failnow", false, false, R("a")),
            Line("slow", false, true, R("a")),
        ],
        ["now"] =
        [
            Line("gain", false, false, R("a")), Line("lose", false, false), Line("more", false, false, R("a"), R("b")),
            Line("fewer", false, false, R("a")), Line("swap", false, false, R("c")), Line("same", false, false, R("b"), R("a")),
            Line("none", false, false), Line("capnow", true, false), Line("capbase", false, false, R("a")),
            Line("slow", false, false, R("a")),
        ],
        ["feat-a"] = FeatureReadings(),
        ["feat-b"] = FeatureReadings(),
        ["feat-missing"] = FeatureReadings(),
    };

    // The same readings under grammars whose identities differ only by features.
    private static string[] FeatureReadings() =>
        [Line("swap", false, false, R("a")), Line("same", false, false, R("a"), R("b")), Line("none", false, false)];

    private sealed class Recorded : IRealizesIndexBuilder
    {
        public string Identity { get; } = "compare-recording".PadRight(16, '0');

        public List<string> Built { get; } = [];

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var kind = File.ReadAllText(grammarPath);
            Built.Add(kind);
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-compare").FullName, "analyses.jsonl");
            File.WriteAllText(path, string.Join("\n", Recordings[kind]) + "\n");
            return path;
        }
    }

    private readonly Recorded _builder = new();

    private string Grammar(string name, string kind)
    {
        var path = Path.Combine(_folder, name + ".fwdata");
        File.WriteAllText(path, kind);
        return path;
    }

    private string Corpus()
    {
        var path = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(path, string.Concat(Words.Select((word, position) => word + "\t" + Counts[position] + "\n")));
        return path;
    }

    private CommandOutcome<CorpusFormsResponse> Run(string? where, string? groupBy = null, string? sum = null, string? baseline = "base", string? grammar = "now", int? limit = null) =>
        CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), where, null, grammar is null ? null : Grammar("g-" + grammar, grammar), GroupBy: groupBy, Sum: sum, Limit: limit,
            BaselineGrammarPath: baseline is null ? null : Grammar("b-" + baseline, baseline)), null, default, _builder, Path.Combine(_folder, "cache"));

    private static CorpusFormsResponse Ok(CommandOutcome<CorpusFormsResponse> outcome) => outcome.Refusal is null
        ? outcome.Value!
        : throw new Xunit.Sdk.XunitException(outcome.Refusal.Code + ": " + outcome.Refusal.Message);

    private static string[] Forms(CorpusFormsResponse response) => [.. response.Rows.Select(row => row.Form).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData("gained", "gain")]
    [InlineData("lost", "lose")]
    [InlineData("more-readings", "more")]
    [InlineData("fewer-readings", "fewer")]
    [InlineData("readings-changed", "swap")]
    [InlineData("same", "none,same")]
    [InlineData("unknown", "capbase,capnow,failnow,slow")]
    public void EachKindOfChangeFindsItsWords(string change, string expected)
    {
        var response = Ok(Run($"change = \"{change}\""));
        Assert.Equal(expected.Split(','), Forms(response));
        Assert.All(response.Rows, row => Assert.Equal(change, row.Vs!.Change));
    }

    [Fact]
    public void AFeatureOnlyChangeIsChangedWithItsKindAndIsVisibleInTheSignature()
    {
        {
            var response = Ok(Run("change = \"features-changed\"", baseline: "feat-a", grammar: "feat-b"));
            Assert.Equal(["same", "swap"], Forms(response));
            var row = response.Rows.First(item => item.Form == "swap");
            Assert.NotEqual(row.Signature, row.Vs!.Signature);
            Assert.Equal(["none"], Forms(Ok(Run("change = \"same\"", baseline: "feat-a", grammar: "feat-b"))).Where(form => form == "none"));
        }
    }

    [Fact]
    public void ASignatureEndsWithTwelveLowercaseHexOfTheIdentityDigest()
    {
        var text = BaselineSet.SignatureText(new SIL.Motif.Contract.Query.Readings.WordReadings("parsed",
            [new SIL.Motif.Contract.Query.Readings.WordReading([], "shape", "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]));
        Assert.Matches("^shape#[0-9a-f]{12}$", text);
        Assert.Equal("shape#0123456789ab", text);
    }

    [Fact]
    public void AMissingProjectIsRefusedNamingItNotThrown()
    {
        var before = ReadingIdentities.Open;
        ReadingIdentities.Open = path => File.ReadAllText(path) == "feat-missing" ? throw new FileNotFoundException("no such project", path) : before(path);
        try
        {
            var outcome = Run(null, baseline: "feat-a", grammar: "feat-missing");
            Assert.Equal(RefusalCodes.QueryStateInvalid, outcome.Refusal!.Code);
            Assert.Contains(".fwdata", outcome.Refusal.Message);
        }
        finally { ReadingIdentities.Open = before; }
    }

    [Fact]
    public void AnUnchangedGrammarIsSameWhenTheProjectIdentityIsRead()
    {
        {
            var response = Ok(Run("change = \"same\"", baseline: "feat-a", grammar: "feat-a"));
            Assert.Contains("swap", Forms(response));
            Assert.Empty(Forms(Ok(Run("change = \"features-changed\"", baseline: "feat-a", grammar: "feat-a"))));
        }
    }

    [Fact]
    public void ARowCarriesTheBaselineParseAndTheTargetsOwn()
    {
        var response = Ok(Run("form = more"));
        var row = Assert.Single(response.Rows);
        Assert.Equal(("parsed", 2), (row.ParseState, row.Readings));
        Assert.Equal(("parsed", 1, "more-readings"), (row.Vs!.ParseState, row.Vs.Readings, row.Vs.Change));
        Assert.Equal(["failnow", "lose"], Forms(Ok(Run("vs.readings = 1 and readings = 0"))));
        Assert.Equal(["gain", "none"], Forms(Ok(Run("vs.parse.state = none"))).Where(form => form is "gain" or "none").ToArray());
    }

    [Theory]
    [InlineData("only-via(msa:{0})")]
    [InlineData("morph(msa:{0})")]
    [InlineData("morph(form:{1})")]
    public void AVsPredicateAsksTheBeforeSideWhatTheSamePredicateAsksOfThatGrammar(string predicate)
    {
        var text = string.Format(System.Globalization.CultureInfo.InvariantCulture, predicate, Guid("ma"), Guid("fa"), Guid("mb"));
        var before = Forms(Ok(Run(text, baseline: null, grammar: "base")));
        Assert.NotEmpty(before);
        Assert.Equal(before, Forms(Ok(Run("vs." + text, baseline: "base", grammar: "now"))));
        var now = Forms(Ok(Run(text, baseline: null, grammar: "now")));
        Assert.NotEqual(before, now);
        Assert.Equal(now, Forms(Ok(Run(text, baseline: "base", grammar: "now"))));
        var both = Forms(Ok(Run($"vs.{text} and {text}", baseline: "base", grammar: "now")));
        Assert.Equal(before.Intersect(now, StringComparer.Ordinal).Order(StringComparer.Ordinal), both);
    }

    [Fact]
    public void AVsTermWithoutVsIsRefusedAndNamesTheFlag()
    {
        var outcome = Run($"vs.only-via(msa:{Guid("ma")})", baseline: null);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, outcome.Refusal!.Code);
        Assert.Contains("--vs", outcome.Refusal.Message);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, Run("vs.readings = 1", baseline: null).Refusal!.Code);
    }

    [Fact]
    public void AnyScalarColumnGroupsAndAColumnThatIsNoScalarIsRefusedNamingTheScalarOnes()
    {
        var groups = Ok(Run(null, groupBy: "readings", baseline: null)).Groups!;
        Assert.Equal(["readings"], groups.Columns);
        Assert.Contains(groups.Groups, group => group.Key == "2");
        var refused = Run(null, groupBy: "morphs", baseline: null);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, refused.Refusal!.Code);
        Assert.Contains("readings", refused.Refusal.Message);
        Assert.Contains("parse.state", refused.Refusal.Message);
    }

    [Fact]
    public void AWordEitherParseDidNotFinishIsUnknownNeverGainedOrLost()
    {
        var response = Ok(Run(null, groupBy: "change", sum: "tokens"));
        var groups = response.Groups!.Groups.ToDictionary(group => group.Key);
        Assert.Equal((1, 100L), (groups["gained"].Types, groups["gained"].Tokens));
        Assert.Equal((1, 50L), (groups["lost"].Types, groups["lost"].Tokens));
        Assert.Equal((4, 7L), (groups["unknown"].Types, groups["unknown"].Tokens));
        Assert.Equal((2, 10L), (groups["same"].Types, groups["same"].Tokens));
        Assert.Equal(11, response.Totals!.Types);
        Assert.Equal(["change"], response.Groups.Columns);
    }

    [Fact]
    public void UnknownWordsMakeTheResultIncompleteAndSaySoInTheNote()
    {
        var response = Ok(Run("change = gained"));
        Assert.False(response.ReadingsInfo!.Complete);
        Assert.Contains("change = unknown", response.ReadingsInfo.Note);
        Assert.Contains("1 words stopped at the work limit, 1 at the word timeout", response.ReadingsInfo.Note);
        Assert.False(response.BaselineInfo!.Complete);
        Assert.Equal((1, 1), (response.BaselineInfo.Capped, response.BaselineInfo.TimedOut));
    }

    [Fact]
    public void ACleanComparisonIsCompleteAndEachGrammarIsParsedOnceWhateverTheNumberOfRuns()
    {
        Recordings["cleanbase"] = [.. Words.Select(word => Line(word, false, false, R("a")))];
        Recordings["cleannow"] = [.. Words.Select(word => Line(word, false, false, R("a"), R("b")))];
        var first = Ok(Run("change = more-readings", baseline: "cleanbase", grammar: "cleannow"));
        Assert.Equal(11, first.Matched);
        Assert.True(first.ReadingsInfo!.Complete);
        Assert.True(first.BaselineInfo!.Complete);
        Ok(Run("change = same", baseline: "cleanbase", grammar: "cleannow"));
        Assert.Equal(["cleanbase", "cleannow"], [.. _builder.Built.Order(StringComparer.Ordinal)]);
    }

    [Fact]
    public void AVsRowCarriesTheExactKeysTheLanesPortAgainst()
    {
        var response = Ok(Run("form = more"));
        var json = System.Text.Json.JsonSerializer.SerializeToNode(response, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var row = json["rows"]![0]!.AsObject();
        Assert.Equal(["form", "tokens", "parseState", "readings", "signature", "vs"], row.Select(property => property.Key).Where(key => row[key] is not null));
        Assert.Equal(["parseState", "readings", "signature", "change"], row["vs"]!.AsObject().Select(property => property.Key));
        Assert.Contains(" | ", row["signature"]!.GetValue<string>());
        Assert.NotEqual(row["signature"]!.GetValue<string>(), row["vs"]!["signature"]!.GetValue<string>());
    }

    [Fact]
    public void ARowOfAJsonQueryNamesTheChange()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(Ok(Run("change = lost")), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"vs\":{\"parseState\":\"parsed\",\"readings\":1,\"signature\":", json);
        Assert.Contains(",\"change\":\"lost\"}", json);
        Assert.DoesNotContain("\"baseline\":{", json);
        Assert.DoesNotContain("signatures", json);
        Assert.Contains("\"baselineInfo\"", json);
    }

    [Fact]
    public void TheSameGrammarAsBaselineAndTargetIsRefused()
    {
        var path = Grammar("same", "now");
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "change = lost", null, path, BaselineGrammarPath: path), null, default, _builder, Path.Combine(_folder, "cache"));
        Assert.Equal(RefusalCodes.QueryBaselineSameGrammar, outcome.Refusal!.Code);
        Assert.Empty(_builder.Built);
    }

    [Fact]
    public void ABaselineNeedsAGrammarAndTheColumnsNeedABaseline()
    {
        Assert.Equal(RefusalCodes.QueryReadingsNeedsGrammar, Run("change = lost", grammar: null).Refusal!.Code);
        var columns = Run("change = lost", baseline: null);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, columns.Refusal!.Code);
        Assert.Contains("--vs", columns.Refusal.Message);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, Run(null, groupBy: "change", baseline: null).Refusal!.Code);
    }

    [Fact]
    public void ABaselineThatCannotBeParsedIsRefusedNotAnsweredAsAllLost()
    {
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "change = lost", null, Grammar("g", "now"), BaselineGrammarPath: Grammar("x", "missing")),
            null, default, new FailingBaseline(), Path.Combine(_folder, "cache"));
        Assert.Equal(RefusalCodes.QueryRealizesIndexFailed, outcome.Refusal!.Code);
    }

    private sealed class FailingBaseline : IRealizesIndexBuilder
    {
        public string Identity { get; } = "failing-recording".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            if (File.ReadAllText(grammarPath) == "missing") throw new RealizesIndexException("the baseline batch failed");
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-compare").FullName, "analyses.jsonl");
            File.WriteAllText(path, string.Join("\n", Recordings["now"]) + "\n");
            return path;
        }
    }
}
