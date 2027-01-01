using System.Text;
using System.Text.Json;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Query.Readings;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>What a reading says about where each morph sits in the word, from made-up parser output.</summary>
public sealed class ReadingSpansTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("reading-spans").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    // Runs are UTF-16 [start,end) over the surface; null runs mean unplaced, with a reason.
    private sealed record Item(string Form, (int Start, int End)[]? Runs, string? Reason = null);

    private WordReadings Read(string word, string surface, Item[] items, params (int Start, int End, string Reason)[] unowned) =>
        ReadIn(null, word, surface, items, unowned);

    private WordReadings ReadIn(string? writingSystem, string word, string surface, Item[] items, params (int Start, int End, string Reason)[] unowned)
    {
        string Run(int start, int end, string? reason = null)
        {
            var from = Encoding.UTF8.GetByteCount(surface[..start]);
            var to = Encoding.UTF8.GetByteCount(surface[..end]);
            var text = JsonSerializer.Serialize(surface[start..end]);
            return $"{{\"segments\":[0,0],\"offsets\":[{from},{to}],\"text\":{text}" + (reason is null ? "" : $",\"reason\":\"{reason}\",\"rule\":null") + "}";
        }

        var morphs = string.Join(",", items.Select(item => $"{{\"form\":\"{item.Form}\",\"msa\":\"m-{item.Form}\"}}"));
        var spans = string.Join(",", items.Select((item, at) => $"{{\"item\":{at},\"reason\":" + (item.Reason is null ? "null" : $"\"{item.Reason}\"") + ",\"rule\":null,\"spans\":"
            + (item.Runs is null ? "null" : "[" + string.Join(",", item.Runs.Select(run => Run(run.Start, run.End))) + "]") + "}"));
        var unattributed = string.Join(",", unowned.Select(run => Run(run.Start, run.End, run.Reason)));
        var line = "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"word\":" + JsonSerializer.Serialize(word)
            + ",\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[{\"morphs\":[" + morphs + "],\"morphSpans\":{\"surface\":" + JsonSerializer.Serialize(surface)
            + $",\"segmentCount\":{surface.Length},\"morphemes\":[" + spans + "],\"unattributed\":[" + unattributed + "]}}]}";
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllText(path, line + "\n");
        return new ParsedReadings(RealizesParseIndex.FromBatch(path, [word], vernacularWritingSystem: writingSystem), null).Get(word)!;
    }

    private static WordReading Only(WordReadings readings) => Assert.Single(readings.Readings);

    [Fact]
    public void AnOrdinaryMorphHasOneSpanAndItsText()
    {
        var reading = Only(Read("kata", "kata", [new("root", [(0, 2)]), new("sfx", [(2, 4)])]));
        Assert.Equal([new MorphSpan(0, 2)], reading.Morphs[0].Spans);
        Assert.Equal("ka", reading.Morphs[0].Text);
        Assert.Equal([new MorphSpan(2, 4)], reading.Morphs[1].Spans);
        Assert.Null(reading.Unattributed);
    }

    [Fact]
    public void AZeroMorphHasAnEmptySpanListAndKeepsItsPlaceAndAllomorphId()
    {
        var reading = Only(Read("kata", "kata", [new("zero-prefix", []), new("root", [(0, 4)]), new("zero-suffix", [])]));
        Assert.Equal(["zero-prefix", "root", "zero-suffix"], reading.Morphs.Select(morph => morph.Form));
        Assert.Empty(reading.Morphs[0].Spans!);
        Assert.Equal("", reading.Morphs[0].Text);
        Assert.Null(reading.Morphs[0].SpanReason);
        Assert.Empty(reading.Morphs[2].Spans!);
    }

    [Fact]
    public void MorphsStayInMorphemeOrderWhetherTheirSpansAreEmptyNullOrPlaced()
    {
        var reading = Only(Read("kata", "kata", [new("a-deleted", []), new("b-lost", null, "span_lost_by_rule"), new("c-root", [(0, 4)]), new("d-zero", [])]));
        Assert.Equal(["a-deleted", "b-lost", "c-root", "d-zero"], reading.Morphs.Select(morph => morph.Form));
        Assert.Equal([false, true, false, false], reading.Morphs.Select(morph => morph.Spans is null));
    }

    [Fact]
    public void AMorphTheParserCouldNotPlaceHasNoSpansAndPanGlossesReason()
    {
        var reading = Only(Read("kata", "kata", [new("root", [(0, 4)]), new("lost", null, "span_lost_by_rule")]));
        Assert.Null(reading.Morphs[1].Spans);
        Assert.Equal("span_lost_by_rule", reading.Morphs[1].SpanReason);
    }

    [Fact]
    public void ALetterTwoMorphsFusedIntoGoesToNeitherButIsListedAsUnattributedWithTheReason()
    {
        // PanGloss nulls one morph, empties the other and lists the fused letters as unattributed.
        var reading = Only(Read("tek", "tek", [new("stem", null, "span_lost_by_rule"), new("sfx", [])], (0, 3, "span_lost_by_rule")));
        Assert.All(reading.Morphs, morph => Assert.Equal("", morph.Text));
        Assert.Equal([new UnattributedSpan(0, 3, "span_lost_by_rule")], reading.Unattributed);
    }

    [Fact]
    public void ASurfacePieceTwoMorphsClaimMakesTheReadingUntrustedAndNamedNotGivenToOne()
    {
        var reading = Only(Read("kata", "kata", [new("one", [(0, 3)]), new("two", [(2, 4)])]));
        Assert.All(reading.Morphs, morph =>
        {
            Assert.Null(morph.Spans);
            Assert.Equal(RealizesReasons.TilingBroken, morph.SpanReason);
        });
        Assert.Null(reading.Unattributed);
    }

    [Fact]
    public void AnInfixHasSeveralSpansAndItsTextIsTheirSurfaceTextJoined()
    {
        var reading = Only(Read("kumata", "kumata", [new("root", [(0, 1), (3, 6)]), new("infix", [(1, 3)])]));
        Assert.Equal([new MorphSpan(0, 1), new MorphSpan(3, 6)], reading.Morphs[0].Spans);
        Assert.Equal("kata", reading.Morphs[0].Text);
        Assert.Equal("um", reading.Morphs[1].Text);
    }

    [Fact]
    public void ACircumfixHasTwoSpansAroundTheRoot()
    {
        var reading = Only(Read("kakatak", "kakatak", [new("circumfix", [(0, 2), (5, 7)]), new("root", [(2, 5)])]));
        Assert.Equal([new MorphSpan(0, 2), new MorphSpan(5, 7)], reading.Morphs[0].Spans);
        Assert.Equal("kaak", reading.Morphs[0].Text);
    }

    [Fact]
    public void LettersNoMorphExplainsAreListedWithTheirReason()
    {
        var reading = Only(Read("kita", "kita", [new("root", [(0, 1)]), new("sfx", [(2, 4)])], (1, 2, "inserted_by_rule")));
        Assert.Equal([new UnattributedSpan(1, 2, "inserted_by_rule")], reading.Unattributed);
        Assert.Equal([new MorphSpan(0, 1)], reading.Morphs[0].Spans);
    }

    [Fact]
    public void OffsetsCountUtf16UnitsOfTheNfdLowerCaseSurfaceWhereNfcAndNfdLengthsDiffer()
    {
        var nfc = "k\u00E1ta";
        var nfd = nfc.Normalize(NormalizationForm.FormD);
        Assert.NotEqual(nfc.Length, nfd.Length);
        var reading = Only(Read(nfc, nfd, [new("first", [(0, 3)]), new("second", [(3, 5)])]));
        Assert.Equal([new MorphSpan(3, 5)], reading.Morphs[1].Spans);
        Assert.Equal("ta", reading.Morphs[1].Text);
    }

    [Fact]
    public void AnAstralLetterCountsAsTwoUnitsAndNotItsFourBytes()
    {
        var astral = "\U00010450";
        var surface = "k" + astral + "a";
        var reading = Only(Read(surface, surface, [new("root", [(0, 3)]), new("sfx", [(3, 4)])]));
        Assert.Equal([new MorphSpan(3, 4)], reading.Morphs[1].Spans);
        Assert.Equal("a", reading.Morphs[1].Text);
    }

    [Fact]
    public void ASplitVowelSignAfterNormalisationIsTwoUnitsAndSpansCanCutBetweenThem()
    {
        var nfd = "கொ".Normalize(NormalizationForm.FormD);
        Assert.Equal(3, nfd.Length);
        var reading = Only(Read(nfd, nfd, [new("root", [(0, 2)]), new("sfx", [(2, 3)])]));
        Assert.Equal([new MorphSpan(2, 3)], reading.Morphs[1].Spans);
    }

    [Fact]
    public void AReadingWhoseSurfaceIsNotTheWordIsUntrustedWithItsReason()
    {
        var reading = Only(Read("kata", "kota", [new("root", [(0, 4)])]));
        Assert.Null(reading.Morphs[0].Spans);
        Assert.Equal(RealizesReasons.SurfaceDiffers, reading.Morphs[0].SpanReason);
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("tr-x-custom")]
    [InlineData("az")]
    public void DottedAndDotlessILowerCaseInTheVernacularWritingSystemsLocale(string writingSystem)
    {
        var dotlessSurface = "ışık".Normalize(NormalizationForm.FormD);
        var dotlessReading = Only(ReadIn(writingSystem, "IŞIK", dotlessSurface,
            [new("root", [(0, dotlessSurface.Length)])]));
        Assert.Equal([new MorphSpan(0, dotlessSurface.Length)], dotlessReading.Morphs[0].Spans);
        Assert.Null(dotlessReading.Morphs[0].SpanReason);
        Assert.Equal(dotlessSurface, dotlessReading.Morphs[0].Text);

        var dottedReading = Only(ReadIn(writingSystem, "İsa", "isa",
            [new("root", [(0, 3)])]));
        Assert.Equal([new MorphSpan(0, 3)], dottedReading.Morphs[0].Spans);
        Assert.Null(dottedReading.Morphs[0].SpanReason);
        Assert.Equal("isa", dottedReading.Morphs[0].Text);

        // NFD input (I + U+0307) also folds cleanly to 'i' without leaving a stray combining dot.
        var nfdDottedReading = Only(ReadIn(writingSystem, "I\u0307sa", "isa",
            [new("root", [(0, 3)])]));
        Assert.Equal([new MorphSpan(0, 3)], nfdDottedReading.Morphs[0].Spans);
        Assert.Null(nfdDottedReading.Morphs[0].SpanReason);
    }

    [Theory]
    [InlineData("x-private")]
    [InlineData("invalid_tag!!!")]
    public void AnUnknownOrPrivateUseWritingSystemFallsBackToInvariantLowerCasing(string writingSystem)
    {
        var reading = Only(ReadIn(writingSystem, "Kata", "kata", [new("root", [(0, 4)])]));
        Assert.Equal([new MorphSpan(0, 4)], reading.Morphs[0].Spans);
        Assert.Null(reading.Morphs[0].SpanReason);
    }

    private sealed class FixedBatchBuilder(string jsonl) : IRealizesIndexBuilder
    {
        public string Identity { get; } = "ws-cache-test-0001";

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("ws-cache-batch").FullName, "analyses.jsonl");
            File.WriteAllText(path, jsonl);
            return path;
        }
    }

    [Fact]
    public void AnIndexKeptUnderThePreviousTagIsBuiltAgain()
    {
        var cache = Path.Combine(_folder, "retagged");
        var grammar = Path.Combine(_folder, "retagged.json");
        File.WriteAllText(grammar, "{}");
        var builder = new FixedBatchBuilder("{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"word\":\"a\","
            + "\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[]}\n");
        Assert.True(RealizesParseIndexCache.GetOrBuild(cache, grammar, ["a"], builder, _ => { }, default).Built);
        var kept = Assert.Single(Directory.GetFiles(cache, "*.v11.gz"));
        File.Move(kept, kept.Replace(".v11.gz", ".v10.gz", StringComparison.Ordinal));

        Assert.True(RealizesParseIndexCache.GetOrBuild(cache, grammar, ["a"], builder, _ => { }, default).Built);
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public void CacheKeysIsolateCulturesAndDefaultToTheProjectVernacularWritingSystem()
    {
        var digest = "sha256:0123456789abcdef0123456789abcdef";
        var id = "0123456789abcdef";
        var invariantKey = RealizesParseIndexCache.KeyFor(digest, ["IŞIK"], id, null);
        var trKey = RealizesParseIndexCache.KeyFor(digest, ["IŞIK"], id, "tr");
        var trCustomKey = RealizesParseIndexCache.KeyFor(digest, ["IŞIK"], id, "tr-x-custom");
        Assert.NotEqual(invariantKey, trKey);
        Assert.Equal(trKey, trCustomKey);
        Assert.EndsWith(".v11.gz", trKey, StringComparison.Ordinal);

        var dotlessSurface = "ışık".Normalize(NormalizationForm.FormD);
        var jsonl = "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"word\":\"I\\u015eIK\""
            + ",\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[{\"morphs\":[{\"form\":\"root\",\"msa\":\"m-root\"}],\"morphSpans\":{\"surface\":"
            + JsonSerializer.Serialize(dotlessSurface)
            + $",\"segmentCount\":{dotlessSurface.Length},\"morphemes\":[{{\"item\":0,\"reason\":null,\"rule\":null,\"spans\":[{{\"segments\":[0,0],\"offsets\":[0,{Encoding.UTF8.GetByteCount(dotlessSurface)}],\"text\":"
            + JsonSerializer.Serialize(dotlessSurface) + "}]}],\"unattributed\":[]}}]}\n";

        var cache = Path.Combine(_folder, "cache");
        var plainGrammar = Path.Combine(_folder, "plain.json");
        File.WriteAllText(plainGrammar, "{}");
        var builder = new FixedBatchBuilder(jsonl);

        // An invariant caller populates its own entry without poisoning the Turkish entry.
        var invariantHit = RealizesParseIndexCache.GetOrBuild(cache, plainGrammar, ["IŞIK"], builder, _ => { }, default, vernacularWritingSystem: null);
        Assert.Equal(RealizesReasons.SurfaceDiffers, invariantHit.Index.Get("IŞIK")!.Analyses[0].Problem);
        var trHit = RealizesParseIndexCache.GetOrBuild(cache, plainGrammar, ["IŞIK"], builder, _ => { }, default, vernacularWritingSystem: "tr");
        Assert.Null(trHit.Index.Get("IŞIK")!.Analyses[0].Problem);

        // A .fwdata caller omitting vernacularWritingSystem still resolves 'tr'.
        var fwdata = Path.Combine(_folder, "project.fwdata");
        File.WriteAllText(fwdata, "<languageproject><rt class=\"LangProject\"><CurVernWss><Uni>tr</Uni></CurVernWss></rt></languageproject>");
        var autoHit = RealizesParseIndexCache.GetOrBuild(cache, fwdata, ["IŞIK"], builder, _ => { }, default);
        Assert.Null(autoHit.Index.Get("IŞIK")!.Analyses[0].Problem);
    }
}
