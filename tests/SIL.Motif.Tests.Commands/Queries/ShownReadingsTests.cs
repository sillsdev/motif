using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>What query rows and <c>--vs</c> say of a reading with a repeated ending or a guessed root.</summary>
public sealed class ShownReadingsTests : IDisposable
{
    private const string Root = "m-root";
    private const string Ending = "m-causative";
    private readonly string _folder = Directory.CreateTempSubdirectory("shown-readings").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string Morph(string msa, string? guessed = null) =>
        $$"""{"form":"f-{{msa}}","msa":"{{msa}}","guessedString":{{(guessed is null ? "null" : $"\"{guessed}\"")}}}""";

    // The parser lists each morpheme once in morphs and every application in morphOccurrences.
    private static string Reading(int? times, string? guessed = null)
    {
        var morphs = $"\"morphs\":[{Morph(Root, guessed)},{Morph(Ending)}]";
        if (times is null) return "{" + morphs + "}";
        var all = string.Join(",", Enumerable.Repeat(Morph(Ending), times.Value).Prepend(Morph(Root, guessed)));
        return "{" + morphs + ",\"morphOccurrences\":[" + all + "]}";
    }

    private RealizesParseIndex Index(params string[] readings)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllText(path, """{"schema":"pangloss.parse-analysis","schemaVersion":1,"word":"tat","capped":false,"timedOut":false,"invalidShape":false,"analyses":["""
            + string.Join(",", readings) + "]}\n");
        return RealizesParseIndex.FromBatch(path, ["tat"]);
    }

    private static RealizesParseIndex Stored(RealizesParseIndex index)
    {
        using var stream = new MemoryStream();
        index.Write(stream);
        return RealizesParseIndex.Read(new MemoryStream(stream.ToArray()))!;
    }

    private static WordReadings Parsed(RealizesParseIndex index) => new ParsedReadings(index, null).Get("tat")!;

    private WordReadings Word(int? times, string? guessed = null) => Parsed(Index(Reading(times, guessed)));

    private static JsonObject Row(WordReadings readings) =>
        ParseJson.Of(RowParse.Of("tat", readings), ["en"])["readings"]![0]!.AsObject();

    private static int[] Lengths(JsonObject reading) =>
        [.. reading["occurrences"]!.AsArray().Select(pattern => pattern!.AsArray().Count)];

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void ARowShowsEveryOccurrenceAndKeepsTheShortMorphs(int times)
    {
        var index = Index(Reading(times));

        foreach (var read in new[] { index, Stored(index) })
        {
            var row = Row(Parsed(read));
            Assert.Equal(2, row["morphs"]!.AsArray().Count);
            Assert.Equal([times + 1], Lengths(row));
        }
    }

    [Fact]
    public void AReadingWithTwoPatternsIsOneReadingShowingBoth()
    {
        var readings = Parsed(Index(Reading(2), Reading(3)));

        Assert.Single(readings.Readings);
        Assert.Equal([3, 4], Lengths(Row(readings)));
    }

    [Fact]
    public void AParseThatDidNotRecordOccurrencesLeavesThemOut()
    {
        Assert.False(Row(Word(null)).ContainsKey("occurrences"));
        Assert.Null(Word(null).Readings[0].Occurrences);
        Assert.NotNull(Word(1).Readings[0].Occurrences);
    }

    [Fact]
    public void AnOrdinaryReadingGetsNoExtraFieldInAnAnswer()
    {
        Assert.False(Row(Word(1)).ContainsKey("occurrences"));
        var morph = new ParseMorph("f", "m", null, null);

        Assert.DoesNotContain("occurrences", ProjectionJson.Serialize(new ParseAnalysis([morph]) { Occurrences = [[morph]] }));
        Assert.Contains("occurrences", ProjectionJson.Serialize(new ParseAnalysis([morph]) { Occurrences = [[morph, morph]] }));
    }

    // Two allomorphs of one entry spelled alike; --signature morphs does not tell them apart.
    private static WordReadings ByMorphs(params string[] allomorphs)
    {
        ReadingMorph[] morphs = [.. allomorphs.Distinct(StringComparer.Ordinal).Select(allomorph =>
            new ReadingMorph(allomorph, "msa", "ta", new MorphPlace.Unrecorded(), Entry: allomorph == "root" ? "e-root" : "e-ending"))];
        return new(ReadingStates.Parsed, [new WordReading(morphs, Shape: ParsedReadings.ShapeOf(morphs),
            Occurrences: [[.. allomorphs.Select(allomorph => new ShownMorph(allomorph, "msa"))]])]);
    }

    [Theory]
    [InlineData("root,a", "root,b", BaselineSet.Same)]
    [InlineData("root,a,a", "root,b,b", BaselineSet.Same)]
    [InlineData("root,a,a", "root,b", BaselineSet.ReadingsChanged)]
    public void ComparingByShapeCountsARepeatButNotWhichAllomorphSpelledIt(string before, string after, string kind) =>
        Assert.Equal(kind, BaselineSet.Compare(ByMorphs(before.Split(',')), ByMorphs(after.Split(','))).ChangeKind);

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void ATrialsReadingDeltaKeepsARepeatedEndingBesideItsSignature(int times, bool repeats)
    {
        var root = new ParseMorph("11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", null, null);
        var ending = new ParseMorph("33333333-3333-3333-3333-333333333333", "44444444-4444-4444-4444-444444444444", null, null);
        static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;
        static ReadingMorpheme Named(int number) => new(Id(number), null, [Id(8), Id(9)], ReadingSenseStatus.Ambiguous,
            Id(number + 10), Id(number + 20), null, false, null, []);
        var analysis = new ParseAnalysis([root, ending])
        {
            Occurrences = [[root, .. Enumerable.Repeat(ending, times)]],
            MorphemeAcceptance = [ReadingAcceptance.LexiconBacked, ReadingAcceptance.LexiconBacked],
            Signature = new ReadingSignature([Named(1), Named(2)]),
        };
        var evidence = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "tat", 0, false, false, false, [analysis], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion };

        Assert.True(TrialReviewEvidence.TryReadLexiconReadings(evidence, out var copies));
        var form = Assert.Single(ReadingDeltaBuilder.Compute(
            [new ReadingDeltaInput("tat", "case", false, [], copies)]));

        Assert.Equal(repeats, form.AfterRepeats.Count > 0);
        if (repeats)
            Assert.Equal(times + 1, Assert.Single(Assert.Single(form.AfterRepeats).Value).Split(" + ").Length);
    }

    [Fact]
    public void AnExportKeepsThatARepeatWasRecordedWithoutWritingAPlainReadingsList()
    {
        var ordinary = Word(1);
        var path = Path.Combine(_folder, "export.jsonl");
        using (var writer = new StreamWriter(path))
        {
            WordsExportFile.Write(writer, WordsExportFile.HeaderOf("sha256:test", "baseline", "corpus", null, null, 2, null),
                [Exported("tat", ordinary), Exported("old", Word(null))]);
        }

        var read = new ExportReadings(WordsExportFile.Read(path), SignatureForm.Allomorphs);

        Assert.DoesNotContain("\"occurrences\"", File.ReadAllText(path));
        Assert.NotNull(read.Get("tat")!.Readings[0].Occurrences);
        Assert.Null(read.Get("old")!.Readings[0].Occurrences);
    }

    private static WordsExportWord Exported(string form, WordReadings readings) => new(form, 1, readings.State,
        [.. readings.Readings.Select(reading => new WordsExportReading(reading with { Identity = "same" }, "same",
            [.. reading.Morphs.Select(morph => morph.Entry)]))]);

    [Theory]
    [InlineData(3, 2, BaselineSet.ReadingsChanged)]
    [InlineData(2, 3, BaselineSet.ReadingsChanged)]
    [InlineData(2, 2, BaselineSet.Same)]
    [InlineData(null, 3, BaselineSet.Same)]
    [InlineData(3, null, BaselineSet.Same)]
    public void ComparingCountsARepeatOnlyWhenBothSidesRecordedIt(int? before, int? after, string kind) =>
        Assert.Equal(kind, BaselineSet.Compare(Word(before), Word(after)).ChangeKind);

    [Fact]
    public void ARowShowsTheGuessedText() =>
        Assert.Equal("tad", (string?)Row(Word(null, "tad"))["morphs"]![0]!["guessed"]);

    [Theory]
    [InlineData("tad", "tat", BaselineSet.ReadingsChanged)]
    [InlineData("tad", "tad", BaselineSet.Same)]
    [InlineData(null, "tad", BaselineSet.Same)]
    public void ComparingCountsAReplacedGuess(string? before, string after, string kind) =>
        Assert.Equal(kind, BaselineSet.Compare(Word(null, before), Word(null, after)).ChangeKind);

    [Fact]
    public void ComparingPairsTwoGuessesOfOnePatternByTheirText()
    {
        var before = Parsed(Index(Reading(null, "tad"), Reading(null, "tat")));

        Assert.Equal(BaselineSet.Same, BaselineSet.Compare(before, Parsed(Index(Reading(null, "tat"), Reading(null, "tad")))).ChangeKind);
        Assert.Equal(BaselineSet.ReadingsChanged,
            BaselineSet.Compare(before, Parsed(Index(Reading(null, "tat"), Reading(null, "tab")))).ChangeKind);
    }
}
