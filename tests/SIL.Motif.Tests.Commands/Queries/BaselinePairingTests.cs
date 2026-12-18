using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>--vs</c> across a script switch: the sides pair by wordform object, and a word without one is unpaired, never gained or lost.</summary>
public sealed class BaselinePairingTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("baseline-pairing").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string Guid(string text) => new System.Guid(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToString("D");

    private static string Line(string word, params string[][] readings)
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
            ["capped"] = false, ["timedOut"] = false, ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    private static string[] R(params string[] morphs) => morphs;

    private const string House = "வீடு", Tree = "மரம்", Water = "நீர்", Flower = "பூ", One = "ஒன்று", FlowerAlt = "பு";
    private const string HouseLatn = "viidu", TreeLatn = "maram", WaterLatn = "niir", FlowerLatn = "puu";

    // The phonemic grammar loses the tree and the unpaired word.
    private static readonly Dictionary<string, string[]> Recordings = new()
    {
        ["tamil"] = [Line(House, R("a")), Line(Tree, R("b")), Line(Water, R("c")), Line(Flower, R("d")), Line(One, R("e")), Line(FlowerAlt, R("d"))],
        ["latin"] = [Line(HouseLatn, R("a")), Line(TreeLatn), Line(WaterLatn, R("c")), Line(FlowerLatn, R("d")), Line(One)],
    };

    private sealed class Recorded : IRealizesIndexBuilder
    {
        public string Identity { get; } = "pairing-recording".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-pairing").FullName, "analyses.jsonl");
            File.WriteAllText(path, string.Join("\n", Recordings[File.ReadAllText(grammarPath)]) + "\n");
            return path;
        }
    }

    private string Grammar(string name, string kind)
    {
        var path = Path.Combine(_folder, name + ".fwdata");
        File.WriteAllText(path, kind);
        return path;
    }

    private string Corpus(params (string Word, int Tokens)[] words)
    {
        var path = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(path, string.Concat(words.Select(word => word.Word + "\t" + word.Tokens + "\n")));
        return path;
    }

    private static IReadOnlyList<(string Ws, string Text)> Forms(params (string Ws, string Text)[] forms) => forms;

    // The baseline holds Tamil spellings; the Proposal transduced them into ta-Latn and made that the default.
    private static WordformInventory Before() => WordformInventory.From("ta",
    [
        (Guid("house"), Forms(("ta", House))), (Guid("tree"), Forms(("ta", Tree))), (Guid("water"), Forms(("ta", Water))), (Guid("flower"), Forms(("ta", Flower), ("ta-fonipa", FlowerAlt))),
    ]);

    private static WordformInventory After(bool switched = true) => WordformInventory.From(switched ? "ta-Latn" : "ta",
    [
        (Guid("house"), Forms(("ta", House), ("ta-Latn", HouseLatn))), (Guid("tree"), Forms(("ta", Tree), ("ta-Latn", TreeLatn))),
        (Guid("water"), Forms(("ta", Water), ("ta-Latn", WaterLatn))), (Guid("flower"), Forms(("ta", Flower), ("ta-fonipa", FlowerAlt), ("ta-Latn", FlowerLatn))),
    ]);

    private CommandOutcome<CorpusFormsResponse> Run(string? where, Func<string, WordformInventory> wordforms, string? groupBy = null, params (string Word, int Tokens)[] words) =>
        CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(words), where, GrammarPath: Grammar("at", "latin"), GroupBy: groupBy, BaselineGrammarPath: Grammar("vs", "tamil")),
            TestActors.Person, null, default, new Recorded(), Path.Combine(_folder, "cache"), wordforms: wordforms);

    private static CorpusFormsResponse Ok(CommandOutcome<CorpusFormsResponse> outcome) => outcome.Refusal is null
        ? outcome.Value!
        : throw new Xunit.Sdk.XunitException(outcome.Refusal.Code + ": " + outcome.Refusal.Message);

    private Func<string, WordformInventory> Inventories(bool switched = true) =>
        path => path.EndsWith("at.fwdata", StringComparison.Ordinal) ? After(switched) : Before();

    private static readonly (string, int)[] Tamil = [(House, 10), (Tree, 8), (Water, 6), (Flower, 4)];

    [Fact]
    public void AScriptSwitchWithOneRealLossShowsExactlyOneLostRowAndNoGainedNoise()
    {
        var response = Ok(Run(null, Inventories(), words: Tamil));
        var kinds = response.Rows.ToDictionary(row => row.Form, row => row.Vs!.ChangeKind);
        Assert.Equal("lost", kinds[Tree]);
        Assert.Equal(["lost"], kinds.Values.Where(kind => kind != "same").Distinct());
        Assert.Equal(1, kinds.Values.Count(kind => kind == "lost"));
        Assert.DoesNotContain(kinds.Values, kind => kind == "gained");
        Assert.Equal(PairingKinds.Wordform, response.Pairing!.By);
        Assert.Equal(4, response.Pairing.Paired);
        Assert.Equal(0, response.Pairing.Unpaired);
    }

    [Fact]
    public void EachRowShowsBothFormsAndTheHeaderSaysWhatChanged()
    {
        var response = Ok(Run("form = " + Tree, Inventories(), words: Tamil));
        var row = Assert.Single(response.Rows);
        Assert.Equal(TreeLatn, row.AtForm);
        Assert.Equal(Tree, row.Vs!.Form);
        Assert.Contains("default vernacular writing system changed from ta to ta-Latn", response.Pairing!.Reason);
    }

    [Fact]
    public void GroupByKindCountsTheRealLossOnceAndTheRestSame()
    {
        var kinds = Ok(Run(null, Inventories(), groupBy: "change.kind", words: Tamil)).Groups!.Groups.ToDictionary(group => group.Key, group => group.Types);
        Assert.Equal(new Dictionary<string, int> { ["lost"] = 1, ["same"] = 3 }, kinds);
    }

    [Fact]
    public void AWordWithNoWordformIsUnpairedAndCountedNeverGainedOrLost()
    {
        var response = Ok(Run(null, Inventories(), words: [.. Tamil, (One, 5)]));
        var row = Assert.Single(response.Rows, item => item.Form == One);
        Assert.Equal(BaselineSet.Unpaired, row.Vs!.ChangeKind);
        Assert.Equal(1, response.Pairing!.Unpaired);
        Assert.Equal(5, response.Pairing.UnpairedTokens);
        Assert.Equal(4, response.Pairing.Paired);
        Assert.Equal(1, response.Rows.Count(item => item.Vs!.ChangeKind == BaselineSet.Lost));
    }

    [Fact]
    public void AWordHeldAsATransductionSourceOfAWordformPairsThroughIt()
    {
        var response = Ok(Run(null, Inventories(), words: [.. Tamil, (FlowerAlt, 2)]));
        var row = Assert.Single(response.Rows, item => item.Form == FlowerAlt);
        Assert.Equal(BaselineSet.Same, row.Vs!.ChangeKind);
        Assert.Equal(FlowerLatn, row.AtForm);
        Assert.Equal(1, response.Pairing!.ViaTransduction);
        Assert.Equal(0, response.Pairing.Unpaired);
    }

    [Fact]
    public void AWordformOnOneSideOnlyIsUnpaired()
    {
        var response = Ok(Run(null, path => path.EndsWith("at.fwdata", StringComparison.Ordinal) ? After() : Without(Before(), "tree"), words: Tamil));
        Assert.Equal(BaselineSet.Unpaired, Assert.Single(response.Rows, row => row.Form == Tree).Vs!.ChangeKind);
        Assert.DoesNotContain(response.Rows, row => row.Vs!.ChangeKind == BaselineSet.Lost);
    }

    private static WordformInventory Without(WordformInventory inventory, string guid) => WordformInventory.From(inventory.DefaultWritingSystem,
        inventory.Guids.Where(item => item != Guid(guid)).Select(item => (item, Forms((inventory.DefaultWritingSystem, inventory.FormOf(item)!)))));

    [Fact]
    public void WhenNoSpellingOrDefaultChangedTheSidesPairByForm()
    {
        var response = Ok(Run(null, _ => Before(), words: Tamil));
        Assert.Equal(PairingKinds.Form, response.Pairing!.By);
        Assert.Equal(0, response.Pairing.Unpaired);
        Assert.All(response.Rows, row => Assert.Null(row.AtForm));
    }

    [Fact]
    public void FilesThatAreNotProjectsPairByFormAndSaySo()
    {
        var response = Ok(Run(null, WordformInventory.Read, words: [(HouseLatn, 1)]));
        Assert.Equal(PairingKinds.Form, response.Pairing!.By);
        Assert.Contains("not a FieldWorks project file", response.Pairing.Reason);
    }

    [Fact]
    public void AProjectFileIsReadForItsWordformsAndDefaultVernacular()
    {
        var path = Path.Combine(_folder, "project.fwdata");
        File.WriteAllText(path, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <languageproject version="7000072">
            <rt class="LangProject" guid="{Guid("lp")}"><CurVernWss><Uni>ta-Latn ta</Uni></CurVernWss></rt>
            <rt class="WfiWordform" guid="{Guid("house")}"><Form><AUni ws="ta">{House}</AUni><AUni ws="ta-Latn">{HouseLatn}</AUni></Form></rt>
            </languageproject>
            """);
        var inventory = WordformInventory.Read(path);
        Assert.Equal("ta-Latn", inventory.DefaultWritingSystem);
        Assert.Equal(HouseLatn, inventory.FormOf(Guid("house")));
        Assert.Equal(Guid("house"), Assert.Single(inventory.GuidsByAnyForm(House)));
    }
}
