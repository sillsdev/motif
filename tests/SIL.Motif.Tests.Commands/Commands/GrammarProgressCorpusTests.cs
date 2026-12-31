using System.Text.Json;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Store;
using static SIL.Motif.Tests.Commands.StoredWords;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A lane project keeps no Texts and no default Selection: its corpus is a word list Source, its figures are the saved measurements
/// of that list's words on the current grammar, and its gold and negatives are the review word sets of <c>[gate] word-sets</c>.
/// </summary>
public sealed class GrammarProgressCorpusTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-25T10:45:00Z");
    private static readonly StructureDebt Debt = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private readonly string _root = MachineScope.Scratch("SIL.Motif.GrammarProgressCorpusTests", Guid.NewGuid().ToString("N"));

    public GrammarProgressCorpusTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private OverviewMeasuresFixture LaneProject() =>
        new(_root, new Dictionary<string, int> { ["z"] = 1 }, setDefaultSelection: false);

    private static readonly CorpusGrammar Current = new("sha256:" + new string('a', 64), "sha256:" + new string('b', 64));

    // a: one reading, b: two, c: none, d: stopped at the work limit; places 150, 25, 6 and 3.
    private static AssessedWord[] Measured() =>
    [
        StoredWords.Parsed("a", 1) with { ParserWork = 100 }, StoredWords.Parsed("b", 2) with { ParserWork = 200 },
        NoAnalysis("c") with { ParserWork = 300 }, Stopped("d", work: true, time: false) with { ParserWork = 400 },
    ];

    private static void WriteManifest(string path, params string[] words) => File.WriteAllLines(path,
        ["""{"schema":"motif.review-word-set","schemaVersion":1}""",
         .. words.Select(word => $$"""{"caseId":"c-{{word}}","word":"{{word}}","writingSystemId":"x","source":{"citation":"t"},"expectationRefs":[]}""")]);

    private void Configure(OverviewMeasuresFixture fixture, string toml, string tsv = "form\tcount\na\t150\nb\t25\nc\t6\nd\t3\n")
    {
        var directory = Path.GetDirectoryName(fixture.FwDataPath)!;
        Directory.CreateDirectory(Path.Combine(directory, "corpora"));
        File.WriteAllText(Path.Combine(directory, "corpora", "types.tsv"), tsv);
        WriteManifest(Path.Combine(directory, "gold.jsonl"), "a", "c");
        WriteManifest(Path.Combine(directory, "bad.jsonl"), "d", "b");
        File.WriteAllText(Path.ChangeExtension(fixture.FwDataPath, ".motif.toml"), toml);
    }

    private const string FullConfiguration = """
        [gate]
        word-sets = ["gold", "bad"]

        [[review-word-set]]
        id = "gold"
        name = "Gold"
        role = "reference"
        manifest = "gold.jsonl"

        [[review-word-set]]
        id = "bad"
        name = "Bad"
        role = "negative"
        manifest = "bad.jsonl"
        """;

    private static Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>> Declared(string path = "types.tsv") =>
        _ => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(
            [new SourceListEntry("T1", "Types", SourceKind.WordList, "", "", null, null, Path: path)]);

    private static GrammarProgressResponse Read(OverviewMeasuresFixture fixture,
        Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>>? sources = null, Func<string, CorpusGrammar?>? grammar = null) =>
        GrammarProgressCommand.Run(new GrammarProgressRequest(fixture.FwDataPath), Now, (_, _, _) => Debt,
            grammar ?? (_ => Current), sources).Value!;

    private static GrammarProgressMeasure Measure(GrammarProgressResponse response, string id) => response.Measures.Single(m => m.Id == id);

    private static void Record(OverviewMeasuresFixture fixture, AssessedWord[] words, string? grammar = null,
        ParserWorkLimit? work = null, string savedUtc = "2026-09-25T10:00:00Z")
    {
        var id = "corpus-assess-" + Guid.NewGuid().ToString("N")[..8];
        var forms = words.Select(word => word.Word).ToArray();
        var scope = ScopeCodec.Write(new StoredScope.Trial("words", forms, [AssessmentKind.Coverage], null,
            work ?? ParserWorkLimit.Default));
        var evidence = new BatchInvocationEvidence(id, null, "sha256:source", Current.Parser, null, "sha256:words", null,
            "sha256:tsv", null, "sha256:error", null, work ?? ParserWorkLimit.Default, 1)
        {
            GrammarDigest = grammar ?? Current.Digest,
            GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
        };
        new AssessmentRepository(fixture.Database).Record(new NewAssessmentRecord(id, null, null, "pangloss",
            AssessmentKinds.Coverage, scope, "sha256:scope",
            new AssessmentSubject.Words(Selection.Create("run", forms), "whitespace", "1"),
            JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions()), "sha256:outcome", "sha256:semantic",
            "sha256:grammar", "fingerprint", "pipeline", 0, new AssessmentRecordMaterial.Words(words, evidence), savedUtc));
    }

    private static readonly string[] Measures = ["1", "2", "3", "7a", "7b", "8", "9", "11a", "11b"];

    [Fact]
    public void ADeclaredCorpusFeedsEveryMeasureFromItsSavedMeasurementsWithNoTextsOrDefaultSelection()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);
        Record(fixture, Measured());

        var response = Read(fixture, Declared());

        var types = Measure(response, "2");
        Assert.Equal(GrammarProgressStatus.Current, types.Status);
        Assert.Equal((2, 3, 1), (types.Value!.Value.GetProperty("analysed").GetInt32(),
            types.Value.Value.GetProperty("adjudicated").GetInt32(), types.Value.Value.GetProperty("incomplete").GetInt32()));
        Assert.Equal(175d / 181, Measure(response, "1").Value!.Value.GetProperty("share").GetDouble(), 6);
        var bands = Measure(response, "3").Value!.Value.GetProperty("bands").EnumerateArray().ToArray();
        Assert.Equal([0, 1, 1, 1, 1], bands.Select(b => b.GetProperty("types").GetInt32()));
        var doubled = Measure(response, "9").Value!.Value;
        Assert.Equal((2, 1), (doubled.GetProperty("parsedTypes").GetInt32(), doubled.GetProperty("doubledTypes").GetInt32()));
        var gold = Measure(response, "7a").Value!.Value;
        Assert.Equal((2, 1), (gold.GetProperty("words").GetInt32(), gold.GetProperty("parsed").GetInt32()));
        Assert.Equal(["c"], gold.GetProperty("lost").EnumerateArray().Select(w => w.GetString()));
        var negatives = Measure(response, "8").Value!.Value;
        Assert.Equal(["b"], negatives.GetProperty("acceptedWords").EnumerateArray().Select(w => w.GetString()));
        Assert.Equal(400, Measure(response, "11a").Value!.Value.GetProperty("p95WorkUnits").GetInt64());
        Assert.Contains("saved measurements of the corpus Sources' words", Measure(response, "1").Source);
    }

    [Fact]
    public void TheNewestMeasurementOfEachWordStandsWhenRunsCoverTheListInParts()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);
        Record(fixture, [NoAnalysis("a"), NoAnalysis("b"), NoAnalysis("c"), NoAnalysis("d")], savedUtc: "2026-09-25T09:00:00Z");
        Record(fixture, [StoredWords.Parsed("a", 1), StoredWords.Parsed("b", 1)]);

        var types = Measure(Read(fixture, Declared()), "2");

        Assert.Equal(2, types.Value!.Value.GetProperty("analysed").GetInt32());
        Assert.Equal(4, types.Value.Value.GetProperty("adjudicated").GetInt32());
    }

    [Fact]
    public void AWordListWithNoCountsGivesTypeCoverageAndNoTokenShare()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration, "form\na\nb\nc\nd\n");
        Record(fixture, Measured());

        var response = Read(fixture, Declared());

        Assert.Equal(GrammarProgressStatus.Current, Measure(response, "2").Status);
        Assert.Equal(GrammarProgressStatus.Unavailable, Measure(response, "1").Status);
        Assert.Equal(GrammarProgressStatus.Unavailable, Measure(response, "3").Status);
    }

    [Theory]
    [InlineData("grammar")]
    [InlineData("work limit")]
    [InlineData("part of the words")]
    public void MeasurementsThatDoNotCoverTheSourcesNameTheAssessToRunAndHowManyWordsLack(string lacking)
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);
        if (lacking == "part of the words") Record(fixture, [.. Measured().Take(2)]);
        else
            Record(fixture, Measured(), lacking == "grammar" ? "sha256:" + new string('c', 64) : null,
                lacking == "work limit" ? new ParserWorkLimit(7) : null);

        var response = Read(fixture, Declared());

        foreach (var id in Measures)
        {
            var measure = Measure(response, id);
            Assert.Equal(GrammarProgressStatus.Unavailable, measure.Status);
            Assert.Contains(lacking == "part of the words" ? "2 of 4 word(s)" : "4 of 4 word(s)", measure.Reason);
            Assert.Contains($"motif assess \"{fixture.FwDataPath}\" --words", measure.Reason);
        }
    }

    [Fact]
    public void ADeclaredSourceWithNoPathIsReportedInsteadOfTheSelectionParse()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);

        var response = Read(fixture, _ => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(
            [new SourceListEntry("T1", "Types", SourceKind.WordList, "", "", null, "Give it one with compose-set-source-path.")]));

        var types = Measure(response, "2");
        Assert.Equal(GrammarProgressStatus.Unavailable, types.Status);
        Assert.Contains("compose-set-source-path", types.Reason);
    }

    [Fact]
    public void ARefusedSourcesListingIsReportedInsteadOfTheSelectionParse()
    {
        using var fixture = LaneProject();

        var response = Read(fixture, _ => CommandOutcome<IReadOnlyList<SourceListEntry>>.Refused(
            new Refusal("source.listing-refused", FailureReason.StoreInconsistent, "The Sources could not be listed.")));

        foreach (var id in Measures)
            Assert.Equal("The Sources could not be listed.", Measure(response, id).Reason);
    }

    [Fact]
    public void AProjectWithNoCorpusAndNoSelectionNamesTheKeyToSet()
    {
        using var fixture = LaneProject();

        var response = Read(fixture, _ => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success([]),
            _ => throw new InvalidOperationException("no corpus is declared"));

        foreach (var id in Measures)
        {
            var measure = Measure(response, id);
            Assert.Equal(GrammarProgressStatus.Unavailable, measure.Status);
            Assert.Contains("motif source add", measure.Reason);
        }
    }

    [Fact]
    public void ADeclaredCorpusThatCannotBeReadSaysWhichFile()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);

        var response = Read(fixture, Declared("missing.tsv"));

        var reason = Measure(response, "2").Reason!;
        Assert.Contains("missing.tsv", reason);
        Assert.Equal(GrammarProgressStatus.Unavailable, Measure(response, "2").Status);
    }
}
