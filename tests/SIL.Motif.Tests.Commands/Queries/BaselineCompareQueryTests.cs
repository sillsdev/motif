using SIL.Motif.Commands.Review;
using SIL.Motif.Tests.TestFixtures;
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

    // A reading is a list of morph texts; "a@2" is "a" under another MSA.
    private static string Line(string word, bool capped, bool timedOut, params string[][] readings)
    {
        var analyses = new JsonArray();
        foreach (var reading in readings)
        {
            var morphs = new JsonArray();
            foreach (var text in reading) morphs.Add(new JsonObject { ["form"] = Guid("f" + text.Split('@')[0]), ["msa"] = Guid("m" + text), ["inflType"] = null, ["guessedString"] = null });
            analyses.Add(new JsonObject { ["morphs"] = morphs });
        }
        return new JsonObject
        {
            ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0,
            ["capped"] = capped, ["timedOut"] = timedOut, ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    private static string[] R(params string[] morphs) => morphs;

    private static string MergeLine(string form, string msa) => new JsonObject
    {
        ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = "merged", ["elapsedMs"] = 0,
        ["capped"] = false, ["timedOut"] = false, ["invalidShape"] = false, ["unavailable"] = new JsonArray(),
        ["analyses"] = new JsonArray(new JsonObject { ["morphs"] = new JsonArray(new JsonObject
            { ["form"] = Guid(form), ["msa"] = Guid(msa), ["inflType"] = null, ["guessedString"] = null }) }),
    }.ToJsonString();

    private static readonly string[] Words = ["gain", "lose", "more", "fewer", "swap", "same", "none", "capnow", "capbase", "failnow", "slow", "mixed", "retarget", "featdbl"];

    private static readonly long[] Counts = [100, 50, 20, 10, 8, 6, 4, 3, 2, 1, 1, 5, 9, 7];

    // Each grammar's recording is chosen by the text of its file.
    private static readonly Dictionary<string, string[]> Recordings = new()
    {
        ["base"] =
        [
            Line("gain", false, false), Line("lose", false, false, R("a")), Line("more", false, false, R("a")),
            Line("fewer", false, false, R("a"), R("b")), Line("swap", false, false, R("a")), Line("same", false, false, R("a"), R("b")),
            Line("none", false, false), Line("capnow", false, false), Line("capbase", true, false, R("a")), Line("failnow", false, false, R("a")),
            Line("slow", false, true, R("a")), Line("mixed", false, false, R("a")), Line("retarget", false, false, R("a")), Line("featdbl", false, false),
        ],
        ["now"] =
        [
            Line("gain", false, false, R("a")), Line("lose", false, false), Line("more", false, false, R("a"), R("b")),
            Line("fewer", false, false, R("a")), Line("swap", false, false, R("c")), Line("same", false, false, R("b"), R("a")),
            Line("none", false, false), Line("capnow", true, false), Line("capbase", false, false, R("a")),
            Line("slow", false, false, R("a")), Line("mixed", false, false, R("b"), R("c")), Line("retarget", false, false, R("a@2")), Line("featdbl", false, false),
        ],
        // One word, one morph: allomorph fa before the merge, fb (the keeper) after; the last two change more.
        ["merge-before"] = [MergeLine("fa", "m1")],
        ["merge-after"] = [MergeLine("fb", "m1")],
        ["merge-msa"] = [MergeLine("fb", "m2")],
        ["merge-entry"] = [MergeLine("fb", "m1")],
        ["dup-before"] = [Line("twin", false, false, R("a"), R("b"))],
        ["dup-after"] = [Line("twin", false, false, R("a"), R("b"), R("b"))],
        ["feat-a"] = FeatureReadings(false),
        ["feat-b"] = FeatureReadings(true),
        ["feat-missing"] = FeatureReadings(false),
    };

    // The same readings under grammars whose identities differ; featdbl gains a second reading when two is set.
    private static string[] FeatureReadings(bool two) =>
        [Line("swap", false, false, R("a")), Line("same", false, false, R("a"), R("b")), Line("none", false, false),
         two ? Line("featdbl", false, false, R("a"), R("c")) : Line("featdbl", false, false, R("a"))];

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
        CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), where, GrammarPath: grammar is null ? null : Grammar("g-" + grammar, grammar), GroupBy: groupBy, Sum: sum, Limit: limit,
            BaselineGrammarPath: baseline is null ? null : Grammar("b-" + baseline, baseline)), TestActors.Person, null, default, _builder, Path.Combine(_folder, "cache"));

    private CorpusFormRow MergedRow(string after, string? signature)
    {
        var corpus = Path.Combine(_folder, "merged.tsv");
        File.WriteAllText(corpus, "merged\t5\n");
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(corpus, null, GrammarPath: Grammar("g-" + after, after), Sum: "tokens",
            BaselineGrammarPath: Grammar("b-merge-before", "merge-before")) { Signature = signature }, TestActors.Person, null, default, _builder, Path.Combine(_folder, "cache"));
        return Assert.Single(Ok(outcome).Rows);
    }

    [Fact]
    public void AMergeOfSameShapeAllomorphsIsSameByMorphsAndReadingsChangedByAllomorphs()
    {
        var byMorphs = MergedRow("merge-after", "morphs");
        Assert.Equal("same", byMorphs.Vs!.ChangeKind);
        Assert.Equal(byMorphs.Signature, byMorphs.Vs.Signature);
        var byAllomorphs = MergedRow("merge-after", null);
        Assert.Equal("readings-changed", byAllomorphs.Vs!.ChangeKind);
        Assert.Equal("readings-changed", MergedRow("merge-after", "allomorphs").Vs!.ChangeKind);
    }

    [Theory]
    [InlineData("merge-msa", "msa-retarget")]
    [InlineData("merge-entry", "readings-changed")]
    public void ADifferentAnalysisOrEntryIsAChangeByMorphsToo(string after, string kind)
    {
        Assert.Equal(kind, MergedRow(after, "morphs").Vs!.ChangeKind);
        Assert.NotEqual("same", MergedRow(after, null).Vs!.ChangeKind);
    }

    [Theory]
    [InlineData("dup-after", "dup-before")]
    [InlineData("dup-before", "dup-after")]
    public void ACopyOfAReadingOnOneSideOfAComparisonIsNoChange(string now, string before)
    {
        var corpus = Path.Combine(_folder, "twin.tsv");
        File.WriteAllText(corpus, "twin\t5\n");
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(corpus, null, GrammarPath: Grammar("g-" + now, now), Sum: "tokens",
            BaselineGrammarPath: Grammar("b-" + before, before)), TestActors.Person, null, default, _builder, Path.Combine(_folder, "cache"));
        var row = Assert.Single(Ok(outcome).Rows);
        Assert.Equal("same", row.Vs!.ChangeKind);
        var judged = DeclaredReadingChanges.Read(null, null, null).Declared!.Judge([("twin", 5, row.Vs.ChangeKind!)]);
        Assert.True(judged["met"]!.GetValue<bool>());
    }

    private static CorpusFormsResponse Ok(CommandOutcome<CorpusFormsResponse> outcome) => outcome.Refusal is null
        ? outcome.Value!
        : throw new Xunit.Sdk.XunitException(outcome.Refusal.Code + ": " + outcome.Refusal.Message);

    private static string[] Forms(CorpusFormsResponse response) => [.. response.Rows.Select(row => row.Form).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData("gained", "gain")]
    [InlineData("lost", "lose")]
    [InlineData("doubled", "more")]
    [InlineData("more-readings", "mixed")]
    [InlineData("fewer-readings", "fewer")]
    [InlineData("readings-changed", "swap")]
    [InlineData("msa-retarget", "retarget")]
    [InlineData("same", "featdbl,none,same")]
    [InlineData("unknown", "capbase,capnow,failnow,slow")]
    public void EachKindOfChangeFindsItsWords(string change, string expected)
    {
        var response = Ok(Run($"change.kind = \"{change}\""));
        Assert.Equal(expected.Split(','), Forms(response));
        Assert.All(response.Rows, row => Assert.Equal(change, row.Vs!.ChangeKind));
    }

    [Fact]
    public void WhereOnTheKindFindsExactlyItsWordsAndGroupByCountsEachKindOnce()
    {
        Assert.Equal(["more"], Forms(Ok(Run("change.kind = doubled"))));
        Assert.Equal(["fewer", "lose", "swap"], Forms(Ok(Run("change.kind = fewer-readings or change.kind = lost or change.kind = readings-changed"))));
        var kinds = Ok(Run(null, groupBy: "change.kind")).Groups!.Groups.ToDictionary(group => group.Key, group => group.Types);
        Assert.Equal(
            new Dictionary<string, int>
            {
                ["gained"] = 1, ["lost"] = 1, ["doubled"] = 1, ["more-readings"] = 1, ["fewer-readings"] = 1,
                ["readings-changed"] = 1, ["msa-retarget"] = 1, ["same"] = 3, ["unknown"] = 4,
            }, kinds);
        Assert.All(kinds.Keys, kind => Assert.Contains(kind, BaselineSet.Kinds));
    }

    [Fact]
    public void AFeatureOnlyChangeIsChangedWithItsKindAndIsVisibleInTheSignature()
    {
        {
            var response = Ok(Run("change.kind = \"features-changed\"", baseline: "feat-a", grammar: "feat-b"));
            Assert.Equal(["same", "swap"], Forms(response));
            var row = response.Rows.First(item => item.Form == "swap");
            Assert.NotEqual(row.Signature, row.Vs!.Signature);
            Assert.Equal(["none"], Forms(Ok(Run("change.kind = \"same\"", baseline: "feat-a", grammar: "feat-b"))).Where(form => form == "none"));
        }
    }

    [Fact]
    public void AReadingWhoseFeaturesChangedIsRetiredSoANewReadingBesideItIsNotDoubled()
    {
        var response = Ok(Run("form = featdbl", baseline: "feat-a", grammar: "feat-b"));
        Assert.Equal("more-readings", Assert.Single(response.Rows).Vs!.ChangeKind);
    }

    [Fact]
    public void WhereOnTheKindFiltersTheCountsAndTheTruncationToTheFilteredSet()
    {
        var changed = Ok(Run("change.kind not same and change.kind not unknown", limit: 3));
        Assert.Equal(3, changed.Rows.Count);
        Assert.Equal(7, changed.Matched);
        Assert.Equal((4, 3, 7), (changed.Truncated!.Rows, changed.Truncated.Shown, changed.Truncated.Total));
        Assert.All(changed.Rows, row => Assert.NotEqual("same", row.Vs!.ChangeKind));
        var some = Ok(Run("change.kind in lost,fewer-readings"));
        Assert.Equal(["fewer", "lose"], Forms(some));
        Assert.Equal(2, some.Matched);
        Assert.Null(some.Truncated);
    }

    [Fact]
    public void AnUnknownChangeKindValueIsRefusedListingTheKinds()
    {
        var refusal = Run("change.kind = nonsense").Refusal!;
        Assert.Contains("nonsense", refusal.Message);
        Assert.Contains("lost", refusal.Facts["allowed"]);
    }

    [Fact]
    public void AnUnknownColumnIsRefusedListingTheValidColumns()
    {
        var refusal = Run("vs.nonsense = x").Refusal!;
        Assert.Contains("change.kind", refusal.Facts["allowed"]);
        Assert.Contains("vs.nonsense", refusal.Message);
    }

    [Theory]
    [InlineData("change = lost", null, null)]
    [InlineData(null, "change", null)]
    [InlineData("vs.change = lost", null, null)]
    public void TheRemovedChangeNameIsRefusedNamingChangeKind(string? where, string? groupBy, string? unused)
    {
        Assert.Null(unused);
        var refusal = Run(where, groupBy: groupBy).Refusal!;
        Assert.Contains("change.kind", refusal.Message);
        Assert.Contains("change.kind", refusal.Facts["next"]);
    }

    [Fact]
    public void TheGroupByRefusalListsChangeKind()
    {
        Assert.Contains("change.kind", Run(null, groupBy: "nonsense").Refusal!.Message);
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
        var before = ReadingIdentities.OpenHook.Value!;
        using var _hook = ReadingIdentities.OpenHook.Set(path => File.ReadAllText(path) == "feat-missing" ? throw new FileNotFoundException("no such project", path) : before(path));
        var outcome = Run(null, baseline: "feat-a", grammar: "feat-missing");
        Assert.Equal(RefusalCodes.QueryStateInvalid, outcome.Refusal!.Code);
        Assert.Contains(".fwdata", outcome.Refusal.Message);
    }

    [Fact]
    public void AnUnchangedGrammarIsSameWhenTheProjectIdentityIsRead()
    {
        {
            var response = Ok(Run("change.kind = \"same\"", baseline: "feat-a", grammar: "feat-a"));
            Assert.Contains("swap", Forms(response));
            Assert.Empty(Forms(Ok(Run("change.kind = \"features-changed\"", baseline: "feat-a", grammar: "feat-a"))));
        }
    }

    [Fact]
    public void ARowCarriesTheBaselineParseAndTheTargetsOwn()
    {
        var response = Ok(Run("form = more"));
        var row = Assert.Single(response.Rows);
        Assert.Equal(("parsed", 2), (row.ParseState, row.Readings));
        Assert.Equal(("parsed", 1, "doubled"), (row.Vs!.ParseState, row.Vs.Readings, row.Vs.ChangeKind));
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
        var response = Ok(Run(null, groupBy: "change.kind", sum: "tokens"));
        var groups = response.Groups!.Groups.ToDictionary(group => group.Key);
        Assert.Equal((1, 100L), (groups["gained"].Types, groups["gained"].Tokens));
        Assert.Equal((1, 50L), (groups["lost"].Types, groups["lost"].Tokens));
        Assert.Equal((4, 7L), (groups["unknown"].Types, groups["unknown"].Tokens));
        Assert.Equal((3, 17L), (groups["same"].Types, groups["same"].Tokens));
        Assert.Equal((1, 20L), (groups["doubled"].Types, groups["doubled"].Tokens));
        Assert.Equal((1, 5L), (groups["more-readings"].Types, groups["more-readings"].Tokens));
        Assert.Equal((1, 10L), (groups["fewer-readings"].Types, groups["fewer-readings"].Tokens));
        Assert.Equal((1, 8L), (groups["readings-changed"].Types, groups["readings-changed"].Tokens));
        Assert.Equal((1, 9L), (groups["msa-retarget"].Types, groups["msa-retarget"].Tokens));
        Assert.Equal(14, response.Totals!.Types);
        Assert.Equal(["change.kind"], response.Groups.Columns);
    }

    [Fact]
    public void GroupByWithVsCountsEachChangeKindPerGroupInTypesAndTokens()
    {
        var groups = Ok(Run(null, groupBy: "readings")).Groups!.Groups.ToDictionary(group => group.Key);
        string Changes(string key) => string.Join(" ", groups[key].Changes!.Select(change => $"{change.Kind}={change.Types}/{change.Tokens}"));
        // Two readings now: more is doubled, mixed is more-readings, same is same.
        Assert.Equal("doubled=1/20 more-readings=1/5 same=1/6", Changes("2"));
        // One reading now: gain gained, fewer, retarget, swap, and capbase and slow unknown.
        Assert.Equal("gained=1/100 fewer-readings=1/10 msa-retarget=1/9 readings-changed=1/8 unknown=2/3", Changes("1"));
        // No reading now: lose lost, none and featdbl same, capnow and failnow unknown.
        Assert.Equal("lost=1/50 same=2/11 unknown=2/4", Changes("0"));
        Assert.All(groups.Values, group => Assert.Equal(group.Types, group.Changes!.Sum(change => change.Types)));
        Assert.Equal(groups.Values.Sum(group => group.Tokens), groups.Values.Sum(group => group.Changes!.Sum(change => change.Tokens)));
    }

    [Fact]
    public void GroupByWithoutVsCarriesNoChangeCounts()
    {
        Assert.All(Ok(Run(null, groupBy: "readings", baseline: null)).Groups!.Groups, group => Assert.Null(group.Changes));
    }

    [Fact]
    public void UnknownWordsMakeTheResultIncompleteAndSaySoInTheNote()
    {
        var response = Ok(Run("change.kind = gained"));
        Assert.False(response.ReadingsInfo!.Complete);
        Assert.Contains("change.kind = unknown", response.ReadingsInfo.Note);
        Assert.Contains("1 words stopped at the work limit or compound depth, 1 at the word timeout", response.ReadingsInfo.Note);
        Assert.False(response.BaselineInfo!.Complete);
        Assert.Equal((1, 1), (response.BaselineInfo.Capped, response.BaselineInfo.TimedOut));
    }

    [Fact]
    public void ACleanComparisonIsCompleteAndEachGrammarIsParsedOnceWhateverTheNumberOfRuns()
    {
        Recordings["cleanbase"] = [.. Words.Select(word => Line(word, false, false, R("a")))];
        Recordings["cleannow"] = [.. Words.Select(word => Line(word, false, false, R("a"), R("b")))];
        var first = Ok(Run("change.kind = doubled", baseline: "cleanbase", grammar: "cleannow"));
        Assert.Equal(14, first.Matched);
        Assert.True(first.ReadingsInfo!.Complete);
        Assert.True(first.BaselineInfo!.Complete);
        Ok(Run("change.kind = same", baseline: "cleanbase", grammar: "cleannow"));
        Assert.Equal(["cleanbase", "cleannow"], [.. _builder.Built.Order(StringComparer.Ordinal)]);
    }

    [Fact]
    public void AVsRowCarriesTheExactKeysTheLanesPortAgainst()
    {
        var response = Ok(Run("form = more"));
        var json = System.Text.Json.JsonSerializer.SerializeToNode(response, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var row = json["rows"]![0]!.AsObject();
        Assert.Equal(["form", "tokens", "parseState", "readings", "signature", "vs"], row.Select(property => property.Key).Where(key => row[key] is not null));
        Assert.Equal(["parseState", "readings", "signature", "changeKind"], row["vs"]!.AsObject().Select(property => property.Key));
        Assert.Contains(" | ", row["signature"]!.GetValue<string>());
        Assert.NotEqual(row["signature"]!.GetValue<string>(), row["vs"]!["signature"]!.GetValue<string>());
    }

    [Fact]
    public void ARowOfAJsonQueryNamesTheChange()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(Ok(Run("change.kind = lost")), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        JsonAssert.HasMemberObject(json, "vs", new System.Text.Json.Nodes.JsonObject { ["parseState"] = "parsed", ["readings"] = 1, ["changeKind"] = "lost" }, "signature");
        JsonAssert.LacksKey(json, "baseline");
        Assert.DoesNotContain("signatures", json);
        JsonAssert.HasKey(json, "baselineInfo");
    }

    [Fact]
    public void TheSameGrammarAsBaselineAndTargetIsRefused()
    {
        var path = Grammar("same", "now");
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "change.kind = lost", GrammarPath: path, BaselineGrammarPath: path), TestActors.Person, null, default, _builder, Path.Combine(_folder, "cache"));
        Assert.Equal(RefusalCodes.QueryBaselineSameGrammar, outcome.Refusal!.Code);
        Assert.Empty(_builder.Built);
    }

    [Fact]
    public void ABaselineNeedsAGrammarAndTheColumnsNeedABaseline()
    {
        Assert.Equal(RefusalCodes.QueryReadingsNeedsGrammar, Run("change.kind = lost", grammar: null).Refusal!.Code);
        var columns = Run("change.kind = lost", baseline: null);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, columns.Refusal!.Code);
        Assert.Contains("--vs", columns.Refusal.Message);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, Run(null, groupBy: "change.kind", baseline: null).Refusal!.Code);
    }

    [Fact]
    public void ABaselineThatCannotBeParsedIsRefusedNotAnsweredAsAllLost()
    {
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "change.kind = lost", GrammarPath: Grammar("g", "now"), BaselineGrammarPath: Grammar("x", "missing")),
            TestActors.Person, null, default, new FailingBaseline(), Path.Combine(_folder, "cache"));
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
