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
using SIL.Motif.Host.Parser;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Store;
using static SIL.Motif.Tests.Commands.StoredWords;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A lane project keeps no Texts and no default Selection: its corpus is a word list the project configuration names, its parse is the
/// cached parse index of that list, and its gold and negatives are the review word sets of <c>[gate] word-sets</c>.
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

    private static IndexedWord Parsed(int readings) => new(IndexedStatus.Ok,
        [.. Enumerable.Range(0, readings).Select(at => new IndexedAnalysis([new IndexedMorph("f" + at, "m")]))]);

    private static IndexedWord Copies() => new(IndexedStatus.Ok, [.. Parsed(1).Analyses, .. Parsed(1).Analyses]);

    // a: one reading, b: two, c: none, d: stopped at the work limit; places 150, 25, 6 and 3.
    private static RealizesParseIndex Index(IReadOnlyList<string> words) => new(new Dictionary<string, IndexedWord>(StringComparer.Ordinal)
    {
        ["a"] = Copies(), ["b"] = Parsed(2), ["c"] = Parsed(0), ["d"] = new(IndexedStatus.Capped, []),
    }.Where(pair => words.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));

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

    private static GrammarProgressResponse Read(OverviewMeasuresFixture fixture, Func<string, IReadOnlyList<string>, RealizesParseIndex?>? index,
        Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>>? sources = null) =>
        GrammarProgressCommand.Run(new GrammarProgressRequest(fixture.FwDataPath), Now, (_, _, _) => Debt, index, sources).Value!;

    private static GrammarProgressMeasure Measure(GrammarProgressResponse response, string id) => response.Measures.Single(m => m.Id == id);

    [Fact]
    public void ADeclaredCorpusFeedsCoverageBandsDoubledGoldAndNegativesWithNoTextsOrDefaultSelection()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);
        IReadOnlyList<string>? asked = null;

        var response = Read(fixture, (grammar, words) =>
        {
            Assert.Equal(fixture.FwDataPath, grammar);
            asked = words;
            return Index(words);
        }, Declared());

        Assert.Equal(["a", "b", "c", "d"], asked);
        var types = Measure(response, "2");
        Assert.Equal(GrammarProgressStatus.Current, types.Status);
        Assert.Equal((2, 3, 1), (types.Value!.Value.GetProperty("analysed").GetInt32(), types.Value.Value.GetProperty("adjudicated").GetInt32(),
            types.Value.Value.GetProperty("incomplete").GetInt32()));
        var tokens = Measure(response, "1").Value!.Value;
        Assert.Equal(175d / 181, tokens.GetProperty("share").GetDouble(), 6);
        var bands = Measure(response, "3").Value!.Value.GetProperty("bands").EnumerateArray().ToArray();
        Assert.Equal([0, 1, 1, 1, 1], bands.Select(b => b.GetProperty("types").GetInt32()));
        var doubled = Measure(response, "9").Value!.Value;
        Assert.Equal((2, 1), (doubled.GetProperty("parsedTypes").GetInt32(), doubled.GetProperty("doubledTypes").GetInt32()));
        var gold = Measure(response, "7a").Value!.Value;
        Assert.Equal((2, 1), (gold.GetProperty("words").GetInt32(), gold.GetProperty("parsed").GetInt32()));
        Assert.Equal(["c"], gold.GetProperty("lost").EnumerateArray().Select(w => w.GetString()));
        var negatives = Measure(response, "8").Value!.Value;
        Assert.Equal(["b"], negatives.GetProperty("acceptedWords").EnumerateArray().Select(w => w.GetString()));
        Assert.Contains("corpus Sources of the project", Measure(response, "1").Source);
    }

    [Fact]
    public void AMeasureTheCorpusParseCannotMakeSaysSoInsteadOfReportingZero()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);

        var response = Read(fixture, (_, words) => Index(words), Declared());

        var approved = Measure(response, "7b");
        Assert.Equal(GrammarProgressStatus.Unavailable, approved.Status);
        Assert.Contains("approved readings", approved.Reason);
        Assert.DoesNotContain("None of the", approved.Reason);
        Assert.Equal(GrammarProgressStatus.Unavailable, Measure(response, "11a").Status);
    }

    [Fact]
    public void ADeclaredSourceWithNoPathIsReportedInsteadOfTheSelectionParse()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);

        var response = Read(fixture, (_, words) => Index(words), _ => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(
            [new SourceListEntry("T1", "Types", SourceKind.WordList, "", "", null, "Give it one with compose-set-source-path.")]));

        var types = Measure(response, "2");
        Assert.Equal(GrammarProgressStatus.Unavailable, types.Status);
        Assert.Contains("compose-set-source-path", types.Reason);
    }

    [Fact]
    public void ADeclaredCorpusWhoseParseIsNotStoredNamesTheCommandThatBuildsIt()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);

        var response = Read(fixture, (_, _) => null, Declared());

        foreach (var id in new[] { "1", "2", "3", "7a", "7b", "8", "9", "11a", "11b" })
        {
            var measure = Measure(response, id);
            Assert.Equal(GrammarProgressStatus.Unavailable, measure.Status);
            Assert.Contains("motif query words --project <fwdata> --at baseline --group readings", measure.Reason);
            Assert.Contains("no --fold-case", measure.Reason);
            Assert.DoesNotContain("--in corpus", measure.Reason);
        }
    }

    [Fact]
    public void AProjectWithNoCorpusAndNoSelectionNamesTheKeyToSet()
    {
        using var fixture = LaneProject();

        var response = Read(fixture, (_, _) => throw new InvalidOperationException("no corpus is declared, so no index is asked for"));

        foreach (var id in new[] { "1", "2", "3", "7a", "7b", "8", "9", "11a", "11b" })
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

        var response = Read(fixture, (_, words) => Index(words), Declared("missing.tsv"));

        var reason = Measure(response, "2").Reason!;
        Assert.Contains("missing.tsv", reason);
        Assert.Equal(GrammarProgressStatus.Unavailable, Measure(response, "2").Status);
    }

    private static void RecordCorpusAssessment(OverviewMeasuresFixture fixture, IReadOnlyList<string> selectionWords,
        params AssessedWord[] words)
    {
        var tokenJson = JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions());
        new AssessmentRepository(fixture.Database).Record(new NewAssessmentRecord(
            AssessmentId: "corpus-assess-" + Guid.NewGuid().ToString("N")[..8], ProposalId: null,
            ProposalIntentDigest: null, Assessor: "pangloss", Kind: AssessmentKinds.Coverage,
            ScopeJson: "{}", ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(Selection.Create("corpus", selectionWords), "whitespace", "1"),
            BaselineToken: tokenJson, OutcomeDigest: "sha256:outcome", SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar", ModelFingerprint: "fingerprint", Pipeline: "pipeline",
            DiagnosticCount: 0, Material: new AssessmentRecordMaterial.Words(words),
            SavedUtc: "2026-09-25T10:00:00Z"));
    }

    [Fact]
    public void ADeclaredCorpusWithoutAParseIndexFallsBackToAMatchingBaselineCoverageAssessment()
    {
        using var fixture = LaneProject();
        File.SetLastWriteTimeUtc(fixture.FwDataPath, DateTimeOffset.Parse(fixture.Token.CapturedUtc).UtcDateTime);
        Configure(fixture, FullConfiguration);
        RecordCorpusAssessment(fixture, ["a", "b", "c", "d"],
            StoredWords.Parsed("a", 1) with { ParserWork = 100 },
            StoredWords.Parsed("b", 2) with { ParserWork = 200 },
            NoAnalysis("c") with { ParserWork = 300 },
            Stopped("d", work: true, time: false) with { ParserWork = 400 });

        var response = Read(fixture, (_, _) => null, Declared());

        var types = Measure(response, "2");
        Assert.Equal(GrammarProgressStatus.Current, types.Status);
        Assert.Equal((2, 3, 1), (types.Value!.Value.GetProperty("analysed").GetInt32(),
            types.Value.Value.GetProperty("adjudicated").GetInt32(),
            types.Value.Value.GetProperty("incomplete").GetInt32()));
        var tokens = Measure(response, "1").Value!.Value;
        Assert.Equal(175d / 181, tokens.GetProperty("share").GetDouble(), 6);
        var bands = Measure(response, "3").Value!.Value.GetProperty("bands").EnumerateArray().ToArray();
        Assert.Equal([0, 1, 1, 1, 1], bands.Select(b => b.GetProperty("types").GetInt32()));
        var gold = Measure(response, "7a").Value!.Value;
        Assert.Equal((2, 1), (gold.GetProperty("words").GetInt32(), gold.GetProperty("parsed").GetInt32()));
        var negatives = Measure(response, "8").Value!.Value;
        Assert.Equal(["b"], negatives.GetProperty("acceptedWords").EnumerateArray().Select(w => w.GetString()));
        var work = Measure(response, "11a");
        Assert.Equal(GrammarProgressStatus.Current, work.Status);
        Assert.Equal(400, work.Value!.Value.GetProperty("p95WorkUnits").GetInt64());
        Assert.Contains("Assessment recorded for the current Baseline over the corpus Sources' word list", types.Source);
        Assert.Contains("corpus Sources' counts", Measure(response, "1").Source);
        Assert.DoesNotContain("Selection's place counts", Measure(response, "1").Source);
        Assert.Equal("sha256:grammar", types.AsOf.Grammar);
    }

    [Fact]
    public void ADeclaredCorpusWithAnExistingParseIndexPrefersItOverAStoredAssessment()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);
        RecordCorpusAssessment(fixture, ["a", "b", "c", "d"],
            NoAnalysis("a"), NoAnalysis("b"), NoAnalysis("c"), NoAnalysis("d"));

        var response = Read(fixture, (_, words) => Index(words), Declared());

        var types = Measure(response, "2");
        Assert.Equal(GrammarProgressStatus.Current, types.Status);
        Assert.Equal(2, types.Value!.Value.GetProperty("analysed").GetInt32());
        Assert.Contains("corpus Sources of the project", types.Source);
    }

    [Fact]
    public void ADeclaredCorpusWithOnlyAPartialAssessmentStillReportsUnavailable()
    {
        using var fixture = LaneProject();
        Configure(fixture, FullConfiguration);
        RecordCorpusAssessment(fixture, ["a", "b"], StoredWords.Parsed("a", 1), StoredWords.Parsed("b", 1));

        var response = Read(fixture, (_, _) => null, Declared());

        foreach (var id in new[] { "1", "2", "3", "7a", "7b", "8", "9", "11a", "11b" })
        {
            var measure = Measure(response, id);
            Assert.Equal(GrammarProgressStatus.Unavailable, measure.Status);
            Assert.Contains("motif query words --project <fwdata> --at baseline --group readings", measure.Reason);
        }
    }

    [Fact]
    public void HasAnyForReturnsFalseWithoutTouchingTheParserWhenNoCacheDirectoryOrMatchExists()
    {
        var missing = Path.Combine(_root, "no-cache");
        Assert.False(RealizesParseIndexCache.HasAnyFor(missing, ["a", "b"]));

        var empty = Path.Combine(_root, "empty-cache");
        Directory.CreateDirectory(empty);
        Assert.False(RealizesParseIndexCache.HasAnyFor(empty, ["a", "b"]));

        var otherFile = Path.Combine(empty, RealizesParseIndexCache.KeyFor(
            "sha256:" + new string('1', 64), ["x", "y"], "sha256:" + new string('2', 64)));
        File.WriteAllBytes(otherFile, []);
        Assert.False(RealizesParseIndexCache.HasAnyFor(empty, ["a", "b"]));
        Assert.True(RealizesParseIndexCache.HasAnyFor(empty, ["x", "y"]));
    }
}
