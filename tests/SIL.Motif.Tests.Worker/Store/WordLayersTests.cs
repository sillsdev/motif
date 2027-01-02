using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Store;

/// <summary>What is written as a layer of words is read back, newest layer first.</summary>
public sealed class WordLayersTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-word-layers-");
    private readonly ITestOutputHelper _output;

    public WordLayersTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL;" + MotifSchema.WordLayerDdl;
        command.ExecuteNonQuery();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void EveryEndingIsReadBack()
    {
        var words = new List<AssessedWord>();
        foreach (var outcome in Enum.GetValues<WordOutcome>())
        {
            var stored = outcome.ToStoredOutcome();
            words.Add(new AssessedWord($"bare-{stored}", stored, []));
            foreach (var (capped, timedOut, invalid) in new[]
                { (false, false, false), (true, false, false), (false, true, false), (false, false, true) })
            {
                var word = $"{stored}-{capped}-{timedOut}-{invalid}";
                words.Add(new AssessedWord(word, stored, [], ElapsedMs: 7)
                {
                    Morphology = Evidence(word) with { Capped = capped, TimedOut = timedOut, InvalidShape = invalid },
                    IsIncomplete = capped || timedOut,
                    ParserWork = long.MaxValue,
                });
            }
        }

        AssertReadBack(words);
    }

    [Fact]
    public void AWordStoppedAtTheMemoryLimitIsReadBackAsStoppedThere()
    {
        var memory = WordOutcome.MemoryCapped.ToStoredOutcome();

        AssertReadBack(
        [
            new AssessedWord("memory", memory, []) { Morphology = Evidence("memory") with { MemoryCapped = true } },
            new AssessedWord("plain", memory, []) { Morphology = Evidence("plain") },
            new AssessedWord("other", "capped", []) { Morphology = Evidence("other") with { MemoryCapped = true } },
        ]);
    }

    [Fact]
    public void WhatFewWordsCarryIsReadBack()
    {
        AssertReadBack(
        [
            new AssessedWord("attempts", "capped", []) { Attempts = 9, Morphology = Evidence("attempts") with { Attempts = 4 } },
            new AssessedWord("often", "analysed", []) { OccurrenceCount = 0 },
            new AssessedWord("lower", "analysed", []) { LowercaseOf = "Lower" },
            new AssessedWord("refused", "skipped", [])
            {
                Morphology = Evidence("refused") with { Refusal = new ParserRefusal("too-long", "The word is too long.") },
            },
            new AssessedWord("unavailable", "no-analysis", [])
            {
                Morphology = Evidence("unavailable") with { Unavailable = ["no projection"] },
            },
            new AssessedWord("other", "no-analysis", []) { Morphology = Evidence("not-that-word") },
        ]);
    }

    [Fact]
    public void ReadingsAreReadBackWithGuessedRootsInflectionTypesAndShapesThatDoNotPairUp()
    {
        var plain = Signed(1, 2);
        var inflected = new ReadingSignature([Morpheme(3) with
        {
            InflectionTypeId = Id(30), SenseStatus = ReadingSenseStatus.Ambiguous, SenseId = null,
            SenseCandidates = [Id(31), Id(32)],
            Derivation = new ReadingDerivation(null, Id(33)),
            FeatureValues = [new ReadingFeatureValue(ReadingFeatureRole.Stem, [Id(34)], [Id(35)])],
        }]);
        // A guessed root: the signature names no allomorph, the parser does.
        var guessed = new ReadingSignature([Morpheme(4) with { AllomorphId = null }]);
        var words = new[]
        {
            new AssessedWord("many", "analysed", [])
            {
                Morphology = Evidence("many") with
                {
                    Analyses =
                    [
                        Reading(plain, ReadingAcceptance.LexiconBacked),
                        Reading(inflected, ReadingAcceptance.LexiconBacked),
                        new ParseAnalysis([new ParseMorph(Native(40), Native(41), null, "guess")])
                        {
                            Signature = guessed, MorphemeAcceptance = [ReadingAcceptance.Guessed],
                        },
                        new ParseAnalysis([new ParseMorph(Native(5), Native(6), Native(7), null)]),
                        new ParseAnalysis([new ParseMorph(Native(5), Native(6), null, null)]) { Signature = plain },
                    ],
                },
            },
            new AssessedWord("same", "analysed", [])
            {
                Morphology = Evidence("same") with { Analyses = [Reading(plain, ReadingAcceptance.Unresolved)] },
            },
            new AssessedWord("none", "no-analysis", []) { Morphology = Evidence("none") },
        };

        AssertReadBack(words);
    }

    [Fact]
    public void AStoredReadingBuildsItsSignatureOnlyWhenItIsFirstRead()
    {
        var signature = Signed(1, 2);
        var layer = Write(null, new AssessedWord("word", "analysed", [])
        {
            Morphology = Evidence("word") with { Analyses = [Reading(signature, ReadingAcceptance.LexiconBacked)] },
        });

        using var connection = Open();
        var read = Assert.Single(Assert.Single(WordLayers.Read(connection, null, layer)).Morphology!.Analyses);

        Assert.True(read.SignatureAwaitsFirstRead);
        Assert.Equal(signature, read.Signature);
        Assert.Equal(signature.Id, read.Signature!.Id);
        Assert.False(read.SignatureAwaitsFirstRead);
    }

    [Fact]
    public void AStoredMorphemeTheSignatureRefusesStopsTheReadBeforeAnyoneAsksForTheSignature()
    {
        var layer = Write(null, new AssessedWord("word", "analysed", [])
        {
            Morphology = Evidence("word") with { Analyses = [Reading(Signed(1), ReadingAcceptance.LexiconBacked)] },
        });
        using var connection = Open();
        using (var damage = connection.CreateCommand())
        {
            damage.CommandText = "UPDATE Morphs SET MorphJson = replace(MorphJson, $stored, 'not-an-id');";
            damage.Parameters.AddWithValue("$stored", Id(1001));
            Assert.Equal(1, damage.ExecuteNonQuery());
        }

        var refusal = Assert.Throws<ArgumentException>(() => WordLayers.Read(connection, null, layer));

        Assert.Contains("canonical ID", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void JudgementsAreReadBackWithTheirMissedReadings()
    {
        var missed = new ParserReading([new ParserReadingMorph("-a", "PL", "v", null, false, null)])
        {
            Signature = Signed(8), StoredAnalysisId = Id(50),
        };
        var judged = new AssessedWord("judged", "analysed", [])
        {
            Correctness = new WordCorrectness(1, 0, "unmatched",
                [new ApprovedMorphology([new ApprovedMorph(Native(8), Native(9), null, ["a"])])], [0]),
            ReadingGrades = ["approved", "unknown"],
            AnalysisComparison = new WordAnalysisComparison([], [], []),
            ProjectStanding = "approved",
            MissedApprovedCount = 1,
            MissedApproved = [missed],
        };

        AssertReadBack([judged, judged with { Word = "judged-too" }, new AssessedWord("unjudged", "analysed", [])]);
        Assert.Equal(2, Count("Judgements"));
    }

    [Fact]
    public void TheNewestLayerHoldingAWordWinsAndInheritedWordsKeepTheirBasesTime()
    {
        var first = Write(null, Plain("b", 1), Plain("a", 2), Plain("c", 3));
        var second = Write(first, Plain("a", 20), Plain("d", 4));
        var third = Write(second, Plain("a", 200));

        using var connection = Open();
        Assert.Equal(["b:1", "a:200", "c:3", "d:4"], Times(WordLayers.Read(connection, null, third)));
        Assert.Equal(["b:1", "a:2", "c:3"], Times(WordLayers.Read(connection, null, first)));
        Assert.Equal(["d:4", "a:200"], Times(WordLayers.Read(connection, null, third, ["d", "a", "d", "absent"])));
        Assert.Equal(20, WordLayers.Find(connection, null, second, "a")!.ElapsedMs);
        Assert.Null(WordLayers.Find(connection, null, third, "absent"));
        Assert.Equal((2000m, 200m), WordLayers.Totals(connection, null, third));
    }

    [Fact]
    public void AnAppendedRunKeepsOneRowPerChangedWordAndInheritsTheBasesTimeWhenMatched()
    {
        var judged = Word("judged", 1) with
        {
            ElapsedMs = 5, ParserWork = 10, OccurrenceCount = 3, ProjectStanding = "approved", ReadingGrades = ["approved"],
            AnalysisComparison = new WordAnalysisComparison([], [], []), MissedApprovedCount = 0, MissedApproved = [],
        };
        var first = Write(null, judged, Word("lost", 2) with { ElapsedMs = 6, ParserWork = 20 });
        AssessedWord[] later =
        [
            Word("judged", 1) with { ElapsedMs = 50, ParserWork = 10, ProjectStanding = "approved" },
            Word("lost") with { ElapsedMs = 60, ParserWork = 20 },
        ];

        long second;
        using (var connection = Open())
        using (var transaction = connection.BeginTransaction())
        {
            second = WordLayers.Append(connection, transaction, first, WordLayers.Prepare(later)).LayerId;
            transaction.Commit();
        }

        using var after = Open();
        var read = WordLayers.Read(after, null, second).ToList();
        Assert.Equal(new[] { later[0] with { ElapsedMs = 5 }, later[1] }.Select(word => JsonSerializer.Serialize(word)),
            read.Select(word => JsonSerializer.Serialize(word)));
        Assert.Equal([true, false], read.Select(word => word.TimeNotKept));
        Assert.Equal(3, Count("WordResults"));
        Assert.Equal(["judged:5", "lost:60"], WordLayers.Facts(after, null, second)
            .Select(fact => $"{fact.Word}:{fact.ElapsedMs}"));
        Assert.Equal((30m, 110m), WordLayers.Totals(after, null, second));
        Assert.Equal(5, WordLayers.Find(after, null, first, "judged")!.ElapsedMs);
    }

    [Fact]
    public void AnInheritedWordWhoseBaseHadNoTimeStillReadsWithoutATime()
    {
        var first = Write(null, Word("untimed", 1) with { ElapsedMs = null, ParserWork = 10 });
        AssessedWord[] later = [Word("untimed", 1) with { ElapsedMs = 50, ParserWork = 10 }];

        long second;
        using (var connection = Open())
        using (var transaction = connection.BeginTransaction())
        {
            second = WordLayers.Append(connection, transaction, first, WordLayers.Prepare(later)).LayerId;
            transaction.Commit();
        }

        using var after = Open();
        var read = Assert.Single(WordLayers.Read(after, null, second));
        Assert.Null(read.ElapsedMs);
        Assert.True(read.TimeNotKept);
        Assert.Null(Assert.Single(WordLayers.Facts(after, null, second)).ElapsedMs);
    }

    [Fact]
    public void AWriteThatIsNotCommittedLeavesTheLastLayers()
    {
        var first = Write(null, Plain("a", 1));
        using (var connection = Open())
        using (var transaction = connection.BeginTransaction())
            WordLayers.Write(connection, transaction, first, [Plain("a", 2),
                new AssessedWord("b", "analysed", []) { ProjectStanding = "approved" }]);

        using var after = Open();
        Assert.Equal(["a:1"], Times(WordLayers.Read(after, null, first)));
        Assert.Equal(1, Count("ResultLayers"));
        Assert.Equal(1, Count("WordResults"));
        Assert.Equal(1, Count("Judgements"));
    }

    [Fact]
    public void ALeafCanBeDeletedAndABaseUnderAChildCannot()
    {
        var first = Write(null, Plain("a", 1));
        var second = Write(first, Plain("a", 2));
        using var connection = Open();
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Throws<InvalidOperationException>(() => WordLayers.DeleteLeaf(connection, transaction, first));
            WordLayers.DeleteLeaf(connection, transaction, second);
            transaction.Commit();
        }

        Assert.Equal(["a:1"], Times(WordLayers.Read(connection, null, first)));
        Assert.Throws<InvalidDataException>(() => WordLayers.Read(connection, null, second));
        Assert.True(Write(first, Plain("a", 3)) > second, "A layer id is not used again.");
    }

    [Fact]
    public void AWordListedTwiceAndAWordWithAnalysesAreRefused()
    {
        Assert.Throws<ArgumentException>(() => Write(null, Plain("a", 1), Plain("a", 2)));
        Assert.Throws<ArgumentException>(() =>
            Write(null, new AssessedWord("a", "analysed", [new ParsedAnalysis(null, [], 0, "digest")])));
    }

    [Fact]
    public void ANewProjectStoreHoldsTheLayerTables()
    {
        var store = Path.Combine(_root, "project.motif.db");
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        using var database = MotifDatabase.OpenOwned(store, project, MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();

        var layer = WordLayers.Write(connection, transaction, null, [Plain("a", 1)]);
        var child = WordLayers.Write(connection, transaction, layer, [Plain("a", 2)]);

        Assert.Equal(["a:2"], Times(WordLayers.Read(connection, transaction, child)));
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Assessments') WHERE name = 'LayerId';";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void BytesPerWordOnAFixedSample()
    {
        const int count = 2000;
        const int warnAbove = 90;
        var words = Enumerable.Range(0, count).Select(i => new AssessedWord($"sample-word-{i:D5}", "analysed", [], 3)
        {
            ParserWork = 1000 + i,
            ProjectStanding = "unknown",
            Morphology = Evidence($"sample-word-{i:D5}") with
            {
                Analyses = [Reading(Signed(1 + i % 200, 300 + i % 40), ReadingAcceptance.LexiconBacked)],
            },
        }).ToList();
        var before = FileBytes();
        Write(null, words.ToArray());
        var perWord = (FileBytes() - before) / count;

        _output.WriteLine($"{perWord} bytes a word over {count} words");
        if (perWord > warnAbove) _output.WriteLine($"warning: above the {warnAbove} bytes a word bound");
    }

    [Fact]
    public void FactsFromTheRowsAgreeWithTheFullRead()
    {
        var (first, second, empty) = TwoSides();
        using var connection = Open();

        foreach (var layer in new[] { first, second, empty })
        {
            var words = WordLayers.Read(connection, null, layer);
            var facts = WordLayers.Facts(connection, null, layer);

            Assert.Equal(words.Select(Expected), facts);
        }

        Assert.Equal(["a", "lower"], WordLayers.Facts(connection, null, second, ["a", "absent", "lower"])
            .Select(fact => fact.Word));
    }

    [Fact]
    public void BatchesGiveTheFullReadAndShareEachMorph()
    {
        var (_, second, empty) = TwoSides();
        using var connection = Open();

        var batches = WordLayers.ReadBatches(connection, null, empty, batchSize: 3).ToList();

        Assert.All(batches.SkipLast(1), batch => Assert.Equal(3, batch.Count));
        Assert.Equal(WordLayers.Read(connection, null, second).Select(word => JsonSerializer.Serialize(word)),
            batches.SelectMany(batch => batch).Select(word => JsonSerializer.Serialize(word)));
        // "a" and "unfinished" have the same morph and fall in different batches.
        var words = batches.SelectMany(batch => batch).ToDictionary(word => word.Word);
        Assert.Same(words["a"].Morphology!.Analyses[0].Morphs[0], words["unfinished"].Morphology!.Analyses[0].Morphs[0]);
    }

    [Fact]
    public void APreparedLayerIsNumberedWhenItIsInserted()
    {
        var prepared = WordLayers.Prepare([Word("b", 2), Word("a", 1)]);
        var first = Write(null, Word("c", 1));
        using var connection = Open();
        using (var transaction = connection.BeginTransaction())
        {
            var second = WordLayers.Insert(connection, transaction, first, prepared);
            Assert.Equal(["c", "b", "a"], WordLayers.Read(connection, transaction, second).Select(word => word.Word));
            transaction.Commit();
        }

        Assert.Equal(2, Count("Morphs"));
    }

    // A base and a layer over it that changes some of its words, then an empty layer over that.
    private (long First, long Second, long Empty) TwoSides()
    {
        var guessed = new ParseAnalysis([new ParseMorph(Native(40), Native(41), null, "guess")])
        {
            MorphemeAcceptance = [ReadingAcceptance.Guessed],
        };
        var first = Write(null,
            Word("a", 1), Word("lost", 2), Word("gained"), Word("changed", 3), Word("doubled", 2),
            Word("replaced", 4), Word("order", 1, 2), Word("none"), Word("unfinished", 1),
            Word("unidentified", 1), new AssessedWord("bare", "analysed", []),
            Word("lower", 5) with
            {
                LowercaseOf = "Lower", Correctness = new WordCorrectness(1, 0, "matched", [], []),
            });
        var second = Write(first,
            Word("a", 1) with { ElapsedMs = 99 }, Word("lost"), Word("gained", 2), Word("changed", 30),
            Word("doubled", 2, 3), Word("replaced", 40, 41), Word("order", 2, 1),
            Word("unfinished", 1) with { Outcome = "capped", IsIncomplete = true },
            Word("unidentified") with
            {
                Morphology = Evidence("unidentified") with
                {
                    Analyses = [Reading(Signed(1), ReadingAcceptance.Unresolved), guessed],
                },
            },
            Word("new", 6), Word("none") with { Morphology = Evidence("none") with { Analyses = [guessed] } });
        // "none" differs only by a guessed reading, which no count includes, so it is put back.
        var third = Write(second, Word("none"));
        return (first, third, Write(third));
    }

    private static AssessedWord Word(string word, params int[] readings) =>
        new(word, "analysed", [])
        {
            Morphology = Evidence(word) with
            {
                Analyses = [.. readings.Select(number => Reading(Signed(number), ReadingAcceptance.LexiconBacked))],
            },
        };

    private static LayerFacts Expected(AssessedWord word)
    {
        var analyses = word.Morphology?.Analyses ?? [];
        return new LayerFacts(word.Word, word.Outcome, word.ElapsedMs, word.ParserWork, word.IsIncomplete,
            word.Morphology?.Capped ?? false, word.Morphology?.TimedOut ?? false, word.Morphology?.InvalidShape ?? false,
            !TrialReviewEvidence.IsWordComplete(word), word.LowercaseOf, word.Correctness is not null, analyses.Count);
    }

    private long FileBytes()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        command.ExecuteNonQuery();
        return new FileInfo(Path.Combine(_root, "words.db")).Length;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={Path.Combine(_root, "words.db")};Pooling=False;Foreign Keys=True");
        connection.Open();
        return connection;
    }

    private long Write(long? baseLayer, params AssessedWord[] words)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var layer = WordLayers.Write(connection, transaction, baseLayer, words);
        transaction.Commit();
        return layer;
    }

    private long Count(string table)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return (long)command.ExecuteScalar()!;
    }

    private void AssertReadBack(IReadOnlyList<AssessedWord> words)
    {
        var layer = Write(null, words.ToArray());
        using var connection = Open();
        var read = WordLayers.Read(connection, null, layer);

        Assert.Equal(words.Select(word => JsonSerializer.Serialize(word)), read.Select(word => JsonSerializer.Serialize(word)));
    }

    private static AssessedWord Plain(string word, int elapsed) =>
        new(word, "analysed", [], elapsed) { ParserWork = elapsed * 10L };

    private static IEnumerable<string> Times(IEnumerable<AssessedWord> words) =>
        words.Select(word => $"{word.Word}:{word.ElapsedMs}");

    [Fact]
    public void ScreenedFlagRoundTripsInEndingBitmaskAndMarksLayerDifference()
    {
        var unscreened = new AssessedWord("kat", "no-analysis", [], 10)
        {
            ParserWork = 120,
            Morphology = Evidence("kat") with { SchemaVersion = ParseMorphEvidence.SchemaVersion },
        };
        var screened = new AssessedWord("kat", "no-analysis", [], 0)
        {
            ParserWork = 0,
            Morphology = Evidence("kat") with { SchemaVersion = ParseMorphEvidence.SchemaVersion, Screened = true },
        };

        var firstLayer = Write(null, unscreened);
        var secondLayer = Write(firstLayer, screened);
        using var connection = Open();

        var firstRead = Assert.Single(WordLayers.Read(connection, null, firstLayer));
        var secondRead = Assert.Single(WordLayers.Read(connection, null, secondLayer));
        Assert.False(firstRead.Morphology!.Screened);
        Assert.True(secondRead.Morphology!.Screened);
        Assert.Equal(0L, secondRead.ParserWork);
        Assert.Equal("no-analysis", secondRead.Outcome);
        var (changed, removed) = WordLayers.Differences(connection, null, firstLayer, secondLayer);
        Assert.Equal(["kat"], changed);
        Assert.Empty(removed);
    }

    private static AssessedWord Repeated(string word, int? times)
    {
        var morph = $$"""{"form":"{{Native(1)}}","msa":"{{Native(2)}}","inflType":null,"guessedString":null}""";
        var all = times is null ? "" : $",\"morphOccurrences\":[{string.Join(",", Enumerable.Repeat(morph, times.Value))}]";
        var wire = $$"""{"schema":"{{ParseMorphEvidence.Schema}}","schemaVersion":1,"index":0,"word":"{{word}}","elapsedMs":0,"capped":false,"timedOut":false,"invalidShape":false,"analyses":[{"morphs":[{{morph}}]{{all}}}],"unavailable":[]}""";
        return new AssessedWord(word, "analysed", []) { Morphology = ParseMorphEvidence.Read(wire, [word])[0] };
    }

    [Fact]
    public void RecordedOccurrencesAreReadBack() => AssertReadBack([Repeated("once", 1), Repeated("twice", 2), Repeated("old", null)]);

    [Fact]
    public void OccurrencesMakeAWordDifferOnlyWhenBothLayersRecordedThem()
    {
        var old = Write(null, Repeated("kat", null), Repeated("sat", 2));
        var fresh = Write(null, Repeated("kat", 2), Repeated("sat", 3));
        using var connection = Open();

        var (changed, removed) = WordLayers.Differences(connection, null, old, fresh);

        Assert.Equal(["sat"], changed);
        Assert.Empty(removed);
    }

    // A batch row as the pinned parser writes it, with and without the members a newer parser added.
    private static AssessedWord Marked(string word, bool split, bool depth)
    {
        var morph = $$"""{"form":"{{Native(1)}}","msa":"{{Native(2)}}","inflType":null,"guessedString":null}""";
        var mark = split ? $",\"splitOfListedEntry\":\"{Native(9)}\"" : "";
        var capped = depth ? "true" : "false";
        var stopped = depth ? ",\"depthCapped\":true" : "";
        var wire = $$"""{"schema":"{{ParseMorphEvidence.Schema}}","schemaVersion":1,"index":0,"word":"{{word}}","elapsedMs":0,"capped":{{capped}}{{stopped}},"timedOut":false,"invalidShape":false,"analyses":[{"morphs":[{{morph}},{{morph}}]{{mark}}}],"unavailable":[]}""";
        return new AssessedWord(word, depth ? "capped" : "analysed", [])
        {
            Morphology = ParseMorphEvidence.Read(wire, [word])[0],
            IsIncomplete = depth,
        };
    }

    [Fact]
    public void ASplitMarkAndADepthStopAreReadBack()
    {
        AssertReadBack([Marked("split", true, false), Marked("deep", false, true), Marked("plain", false, false)]);
        var layer = Write(null, Marked("both", true, true));
        using var connection = Open();

        var read = Assert.Single(WordLayers.Read(connection, null, layer)).Morphology!;

        Assert.Equal(Native(9), Assert.Single(read.Analyses).SplitOfListedEntry);
        Assert.True(read.DepthCapped);
    }

    [Fact]
    public void AWordStoredWithoutTheMarkReadsAsNotMarked()
    {
        var layer = Write(null, Marked("kat", false, false));
        using var connection = Open();

        var read = Assert.Single(WordLayers.Read(connection, null, layer)).Morphology!;

        Assert.Null(Assert.Single(read.Analyses).SplitOfListedEntry);
        Assert.False(read.DepthCapped);
        Assert.DoesNotContain("splitOfListedEntry", JsonSerializer.Serialize(read, ParseMorphEvidence.StoredJsonOptions));
    }

    [Fact]
    public void AMarkOrADepthStopTheEarlierParserDidNotGiveChangesNoWord()
    {
        var older = Write(null, Marked("split", false, false),
            Marked("deep", false, true) with { Morphology = Marked("deep", false, true).Morphology! with { DepthCapped = false } });
        var newer = Write(null, Marked("split", true, false), Marked("deep", false, true));
        var appended = Write(older, Marked("split", true, false), Marked("deep", false, true));
        using var connection = Open();

        Assert.Empty(WordLayers.Differences(connection, null, older, newer).Changed);
        Assert.Empty(WordLayers.Differences(connection, null, older, appended).Changed);
        Assert.Empty(WordLayers.Differences(connection, null, newer, older).Changed);
        var split = WordLayers.Read(connection, null, appended).Single(word => word.Word == "split");
        Assert.Equal(Native(9), Assert.Single(split.Morphology!.Analyses).SplitOfListedEntry);
    }

    [Fact]
    public void AMarkedReadingIsTheSameReadingAsTheUnmarkedOne()
    {
        var marked = Assert.Single(Marked("kat", true, false).Morphology!.Analyses);
        var plain = marked with { SplitOfListedEntry = null };

        Assert.Equal(plain, marked);
        Assert.Equal(plain.GetHashCode(), marked.GetHashCode());
        Assert.Equal(JsonSerializer.Serialize(plain, ParseMorphEvidence.JsonOptions),
            JsonSerializer.Serialize(marked, ParseMorphEvidence.JsonOptions));
        var merged = Assert.Single((Evidence("kat") with { Analyses = [plain, marked] }).Analyses);
        Assert.Equal(Native(9), merged.SplitOfListedEntry);
    }

    private static ParseWordEvidence Evidence(string word) =>
        new(ParseMorphEvidence.Schema, 0, word, 0, false, false, false, [], []);

    private static string Id(int number) => CanonicalId.FromGuid(Guid.Parse(Native(number))).Value;

    private static string Native(int number) => $"00000000-0000-0000-0000-{number:D12}";

    private static ReadingMorpheme Morpheme(int number) => new(Id(number), Id(number + 1000), [],
        ReadingSenseStatus.Resolved, Id(number + 2000), Id(number + 3000), null, true, null, []);

    private static ReadingSignature Signed(params int[] numbers) => new([.. numbers.Select(Morpheme)]);

    private static ParseAnalysis Reading(ReadingSignature signature, ReadingAcceptance acceptance) =>
        new([.. signature.Morphemes.Select(morpheme => new ParseMorph(NativeOf(morpheme.AllomorphId),
            NativeOf(morpheme.MsaId), NativeOf(morpheme.InflectionTypeId), null))])
        {
            Signature = signature,
            MorphemeAcceptance = [.. signature.Morphemes.Select(_ => acceptance)],
        };

    private static string? NativeOf(string? id) => id is null ? null : CanonicalId.Parse(id).ToGuid().ToString("D");
}
