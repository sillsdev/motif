using SIL.Motif.Contract.Commands;
using System.Text.Json;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Scripture;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using Xunit;
using static SIL.Motif.Tests.Commands.StoredWords;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

public sealed class GrammarProgressCommandTests : IDisposable
{
    private static readonly DateTimeOffset BaselineSave = DateTimeOffset.Parse("2026-09-24T10:00:00Z");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-25T10:45:00Z");

    private readonly string _root = MachineScope.Scratch("SIL.Motif.GrammarProgressCommandTests", Guid.NewGuid().ToString("N"));

    public GrammarProgressCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly StructureDebt Debt = new(3, 1, 40, 5, 4, 12, 7, 4, 0.3, 2);

    // Words a to g carry 150, 25, 6, 3, 1, 1 and 1 places; g is never measured.
    private OverviewMeasuresFixture Fixture(DateTimeOffset projectSave)
    {
        var fixture = new OverviewMeasuresFixture(_root, new Dictionary<string, int>
        { ["a"] = 150, ["b"] = 25, ["c"] = 6, ["d"] = 3, ["e"] = 1, ["f"] = 1, ["g"] = 1 });
        File.SetLastWriteTimeUtc(fixture.FwDataPath, projectSave.UtcDateTime);
        fixture.Assess(
            Parsed("a", 1) with { ParserWork = 100 },
            Parsed("b", 2) with { ReadingGrades = [ReadingGrade.Approved, ReadingGrade.Approved], ParserWork = 200 },
            Parsed("c", 2) with { ReadingGrades = [ReadingGrade.Approved, ReadingGrade.Disapproved], ParserWork = 300 },
            NoAnalysis("d") with { ParserWork = 400 }, NoAnalysis("e"), Stopped("f", work: true, time: false) with { ParserWork = 20_000_000 });
        return fixture;
    }

    // The fixture's Baseline has no file to list Sources from, and its project has none.
    private GrammarProgressResponse Read(OverviewMeasuresFixture fixture, DateTimeOffset now) =>
        GrammarProgressCommand.Run(new GrammarProgressRequest(fixture.FwDataPath), now, (_, _, _) => Debt,
            readSources: _ => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success([])).Value!;

    private static GrammarProgressMeasure Measure(GrammarProgressResponse response, string id) => response.Measures.Single(m => m.Id == id);

    [Fact]
    public void EveryMeasureCarriesItsDefinitionSourceAndAsOfUnderTheV1Schema()
    {
        using var fixture = Fixture(BaselineSave);

        var response = Read(fixture, Now);

        Assert.Equal("motif.grammar-progress.v1", response.Schema);
        Assert.Equal(["1", "2", "3", "7a", "7b", "8", "9", "11a", "11b", "10", "12", "13", "14"], response.Measures.Select(m => m.Id));
        Assert.All(response.Measures, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.Definition));
            Assert.False(string.IsNullOrWhiteSpace(m.Source));
            Assert.Equal(m.Status == GrammarProgressStatus.Unavailable, m.Value is null);
            Assert.Equal(m.Status != GrammarProgressStatus.Current, m.Reason is not null);
        });
        var coverage = Measure(response, "2");
        Assert.Equal("sha256:grammar", coverage.AsOf.Grammar);
        Assert.StartsWith("sha256:", coverage.AsOf.ParseInputDigest);
        Assert.StartsWith("sha256:", coverage.AsOf.Baseline);
        Assert.Equal((long)Now.Subtract(DateTimeOffset.Parse("2026-09-24T10:45:00Z")).TotalSeconds, coverage.AsOf.AgeSeconds);
    }

    [Fact]
    public void CoverageCountsOnlyWordsWhoseSearchCompletedAndSaysWhatItLeftOut()
    {
        using var fixture = Fixture(BaselineSave);

        var response = Read(fixture, Now);

        var types = Measure(response, "2");
        Assert.Equal(GrammarProgressStatus.Current, types.Status);
        Assert.Equal(0.6, types.Value!.Value.GetProperty("share").GetDouble(), 6);
        Assert.Equal((3, 5, 1, 1), (types.Value.Value.GetProperty("analysed").GetInt32(), types.Value.Value.GetProperty("adjudicated").GetInt32(),
            types.Value.Value.GetProperty("incomplete").GetInt32(), types.Value.Value.GetProperty("notMeasured").GetInt32()));
        Assert.True(types.Value.Value.GetProperty("lowerBound").GetBoolean());
        var tokens = Measure(response, "1").Value!.Value;
        Assert.Equal(181d / 185, tokens.GetProperty("share").GetDouble(), 6);
        Assert.Equal(1, tokens.GetProperty("incomplete").GetInt32());
    }

    [Fact]
    public void BandsPutEachWordInTheBandOfItsPlacesAndNoneInTwo()
    {
        using var fixture = Fixture(BaselineSave);

        var bands = Measure(Read(fixture, Now), "3").Value!.Value.GetProperty("bands").EnumerateArray().ToArray();

        Assert.Equal(["1", "2-4", "5-19", "20-99", "100+"], bands.Select(b => b.GetProperty("band").GetString()));
        Assert.Equal([3, 1, 1, 1, 1], bands.Select(b => b.GetProperty("types").GetInt32()));
        Assert.Equal([0, 0, 1, 1, 1], bands.Select(b => b.GetProperty("analysed").GetInt32()));
        Assert.Equal(0d, bands[1].GetProperty("typeShare").GetDouble());
        Assert.Equal(1d, bands[4].GetProperty("typeShare").GetDouble());
        Assert.Equal(1, bands[0].GetProperty("notMeasured").GetInt32());
    }

    [Fact]
    public void DoubledSplitsHomographsFromJunkByTheReadingGrades()
    {
        using var fixture = Fixture(BaselineSave);

        var doubled = Measure(Read(fixture, Now), "9").Value!.Value;

        Assert.Equal((3, 2), (doubled.GetProperty("parsedTypes").GetInt32(), doubled.GetProperty("doubledTypes").GetInt32()));
        var split = doubled.GetProperty("split");
        Assert.Equal((1, 1, 0), (split.GetProperty("homograph").GetInt32(), split.GetProperty("junk").GetInt32(), split.GetProperty("ungraded").GetInt32()));
    }

    [Fact]
    public void DoubledIsOneNumberWithANoteWhenNoApprovalDistinguishesTheReadings()
    {
        var parse = new StoredParse("S", "sha", ["x", "y"], new Dictionary<string, int> { ["x"] = 2, ["y"] = 1 },
            new Dictionary<string, AssessedWord> { ["x"] = Parsed("x", 2), ["y"] = Parsed("y", 1) }, null, null);

        var result = GrammarProgressMeasures.DoubledShare(parse);

        var value = System.Text.Json.JsonSerializer.SerializeToElement(result.Value!, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Equal(0.5, value.GetProperty("typeShare").GetDouble());
        Assert.Equal(JsonValueKind.Null, value.GetProperty("split").ValueKind);
        Assert.Contains("one number", value.GetProperty("note").GetString());
    }

    [Fact]
    public void ParseCostGivesTheNearestRankPercentileAndTheWordsAtTheCap()
    {
        using var fixture = Fixture(BaselineSave);

        var response = Read(fixture, Now);

        var work = Measure(response, "11a").Value!.Value;
        Assert.Equal(20_000_000, work.GetProperty("p95WorkUnits").GetInt64());
        Assert.Equal((5, 1), (work.GetProperty("wordsWithWork").GetInt32(), work.GetProperty("wordsWithoutWork").GetInt32()));
        var cap = Measure(response, "11b").Value!.Value;
        Assert.Equal((1, 6), (cap.GetProperty("atWorkLimit").GetInt32(), cap.GetProperty("measured").GetInt32()));
    }

    [Fact]
    public void AMeasureWithNoSourceIsUnavailableWithItsReasonAndNeverANumber()
    {
        using var fixture = Fixture(BaselineSave);

        var response = Read(fixture, Now);

        foreach (var id in new[] { "7a", "8", "12", "13" })
        {
            var measure = Measure(response, id);
            Assert.Equal(GrammarProgressStatus.Unavailable, measure.Status);
            Assert.Null(measure.Value);
            Assert.False(string.IsNullOrWhiteSpace(measure.Reason));
        }
        Assert.Contains("no gold word set", Measure(response, "7a").Reason);
        Assert.Contains("No Proposal has been applied", Measure(response, "13").Reason);
        Assert.Contains("No Proposal has been applied", Measure(response, "12").Reason);
    }

    [Fact]
    public void AProjectWithNoStoredParseMakesEveryParseMeasureUnavailableAndNamesTheCommandToRun()
    {
        using var fixture = new OverviewMeasuresFixture(_root, new Dictionary<string, int> { ["a"] = 3 });
        File.SetLastWriteTimeUtc(fixture.FwDataPath, BaselineSave.UtcDateTime);

        var response = Read(fixture, Now);

        foreach (var id in new[] { "1", "2", "3", "7a", "7b", "8", "9", "11a", "11b" })
        {
            var measure = Measure(response, id);
            Assert.Equal(GrammarProgressStatus.Unavailable, measure.Status);
            Assert.Contains("motif assess", measure.Reason);
        }
        Assert.Equal(GrammarProgressStatus.Current, Measure(response, "10").Status);
    }

    [Fact]
    public void AParseOlderThanTheLastSaveIsLabelledStaleWithItsAgeAndKeepsItsValue()
    {
        using var fixture = Fixture(BaselineSave.AddHours(2));
        File.WriteAllText(Path.ChangeExtension(fixture.FwDataPath, ".motif.toml"),
            "[gate]\nword-sets = [\"gold\", \"bad\"]\n" +
            "[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"reference\"\nselection = \"Default\"\n" +
            "[[review-word-set]]\nid = \"bad\"\nname = \"Bad\"\nrole = \"negative\"\nselection = \"Default\"\n");

        var response = Read(fixture, Now);

        var types = Measure(response, "2");
        Assert.Equal(GrammarProgressStatus.Stale, types.Status);
        Assert.NotNull(types.Value);
        Assert.Contains("grammar as it stood", types.Reason);
        Assert.Equal(86_400, types.AsOf.AgeSeconds);
        Assert.DoesNotContain("gate word sets", types.Reason);
        Assert.Contains("gate word sets are read as declared now", Measure(response, "7a").Reason);
        Assert.Contains("gate word sets are read as declared now", Measure(response, "8").Reason);
        Assert.Equal(GrammarProgressStatus.Current, Measure(response, "10").Status);
    }

    [Fact]
    public void StructureDebtReportsEachCountTheLexiconReaderFound()
    {
        using var fixture = Fixture(BaselineSave);

        var debt = Measure(Read(fixture, Now), "10").Value!.Value;

        Assert.Equal((3, 5, 12, 2), (debt.GetProperty("adhocProhibitions").GetInt32(), debt.GetProperty("duplicateMsas").GetInt32(),
            debt.GetProperty("listedAlternates").GetInt32(), debt.GetProperty("classlessEntries").GetInt32()));
        Assert.Equal(4, debt.GetProperty("maxAlternatesPerLexeme").GetInt32());
    }

    [Fact]
    public void GoldAndNegativeSetsAreHeldToTheStoredParseWordByWord()
    {
        using var fixture = Fixture(BaselineSave);
        var parse = new StoredParse("S", "sha", fixture.SelectionWords, null,
            new Dictionary<string, AssessedWord> { ["a"] = Parsed("a", 1), ["d"] = NoAnalysis("d"), ["b"] = Parsed("b", 1) }, null, null);
        GateWords[] sets = [new("gold", "reference", ["a", "d", "zz"]), new("bad", "negative", ["d", "b"])];
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var gold = JsonSerializer.SerializeToElement(GrammarProgressMeasures.GoldAcceptance(parse, sets, null).Value!, options);
        var negatives = JsonSerializer.SerializeToElement(GrammarProgressMeasures.NegativesAccepted(parse, sets, null).Value!, options);

        Assert.Equal((3, 2, 1, 1), (gold.GetProperty("words").GetInt32(), gold.GetProperty("measured").GetInt32(),
            gold.GetProperty("parsed").GetInt32(), gold.GetProperty("notMeasured").GetInt32()));
        Assert.Equal(["d"], gold.GetProperty("lost").EnumerateArray().Select(w => w.GetString()));
        Assert.Equal(["b"], negatives.GetProperty("acceptedWords").EnumerateArray().Select(w => w.GetString()));
        Assert.Contains("could not be read", GrammarProgressMeasures.GoldAcceptance(parse, sets, "The declared gate set 'x' could not be read.").Unavailable);
    }

    [Fact]
    public void AWordStoredNfdIsListedNfcWhateverSpellingTheGateSetUses()
    {
        const string nfc = "\u010d\u00e1hci", nfd = "c\u030ca\u0301hci";
        var parse = new StoredParse("S", "sha", [nfd], null,
            new Dictionary<string, AssessedWord> { [nfd] = NoAnalysis(nfd), ["ok"] = NoAnalysis("ok") }, null, null);
        GateWords[] sets = [new("gold", "reference", [nfc]), new("bad", "negative", [nfc])];
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var gold = JsonSerializer.SerializeToElement(GrammarProgressMeasures.GoldAcceptance(parse, sets, null).Value!, options);

        Assert.Equal([nfc], gold.GetProperty("lost").EnumerateArray().Select(w => w.GetString()));
        Assert.Equal(1, gold.GetProperty("measured").GetInt32());
    }

    [Fact]
    public void AProjectWithNoStoreIsRefusedAsHavingNoBaseline()
    {
        var path = Path.Combine(_root, "none.fwdata");
        File.WriteAllText(path, "marker");

        var outcome = GrammarProgressCommand.Run(new GrammarProgressRequest(path), TestActors.Person);

        Assert.False(outcome.Succeeded);
    }
}
