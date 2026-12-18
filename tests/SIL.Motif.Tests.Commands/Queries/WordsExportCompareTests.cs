using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Requests;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>--format export</c> writes a parse and <c>--vs export:&lt;file&gt;</c> compares a later parse with it, as <c>--vs</c> a second grammar does.</summary>
public sealed class WordsExportCompareTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("words-export").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string Guid(string text) => new System.Guid(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToString("D");

    // A reading is a list of morph texts; "a@2" is "a" under another MSA.
    private static string Line(string word, params string[][] readings)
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
            ["capped"] = false, ["timedOut"] = false, ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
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

    private static readonly string[] Words = ["gain", "lose", "more", "fewer", "swap", "same", "none", "retarget"];

    // Each grammar's recording is chosen by the text of its file; the merge grammars parse the one word "merged".
    private static readonly Dictionary<string, string[]> Recordings = new()
    {
        ["base"] = [Line("gain"), Line("lose", R("a")), Line("more", R("a")), Line("fewer", R("a"), R("b")), Line("swap", R("a")), Line("same", R("a"), R("b")), Line("none"), Line("retarget", R("a"))],
        ["now"] = [Line("gain", R("a")), Line("lose"), Line("more", R("a"), R("b")), Line("fewer", R("a")), Line("swap", R("c")), Line("same", R("b"), R("a")), Line("none"), Line("retarget", R("a@2"))],
        ["base-more"] = [Line("mixed", R("a")), Line("fewer", R("a"), R("b"))],
        ["now-more"] = [Line("mixed", R("b"), R("c")), Line("fewer", R("a"))],
        ["merge-before"] = [MergeLine("fa", "m1")],
        ["merge-after"] = [MergeLine("fb", "m1")],
    };

    private sealed class Recorded : IRealizesIndexBuilder
    {
        public string Identity { get; } = "export-recording".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-export").FullName, "analyses.jsonl");
            File.WriteAllText(path, string.Join("\n", Recordings[File.ReadAllText(grammarPath)]) + "\n");
            return path;
        }
    }

    private readonly Recorded _builder = new();

    private string Grammar(string kind)
    {
        var path = Path.Combine(_folder, "g-" + kind + ".fwdata");
        File.WriteAllText(path, kind);
        return path;
    }

    private string Corpus(params string[] words)
    {
        var path = Path.Combine(_folder, "words-" + string.Join("-", words.Take(2)) + ".tsv");
        File.WriteAllText(path, string.Concat(words.Select((word, position) => word + "\t" + (position + 1) + "\n")));
        return path;
    }

    private CommandOutcome<CorpusFormsResponse> Engine(CorpusFormsRequest request) =>
        CorpusQueryCommand.Forms(request, TestActors.Person, null, default, _builder, Path.Combine(_folder, "cache"));

    private CommandOutcome<JsonObject> Run(string corpus, string? at, string? vs = null, string? group = null, string? signature = null, string? where = null, SubjectOut? output = null) =>
        WordsSubject.Run(new SubjectQueryRequest(null, "words", at is null ? null : "file:" + Grammar(at), where, null, group, null, 0, null, 20, null, output?.Path, output?.Format,
            false, false, "corpus:" + corpus, vs, null, false, null, signature), output, TestActors.Person, default, Engine);

    private string Export(string corpus, string grammar, string? where = null)
    {
        var path = Path.Combine(_folder, grammar + "-" + Path.GetFileNameWithoutExtension(corpus) + ".export");
        var written = Run(corpus, grammar, where: where, output: new SubjectOut(path, "export", true));
        Assert.True(written.Succeeded, written.Refusal?.Message);
        return path;
    }

    private static JsonObject Ok(CommandOutcome<JsonObject> outcome) => outcome.Refusal is null
        ? outcome.Value!
        : throw new Xunit.Sdk.XunitException(outcome.Refusal.Code + ": " + outcome.Refusal.Message);

    private static Dictionary<string, string> Kinds(JsonObject answer) =>
        answer["rows"]!.AsArray().ToDictionary(row => row!["form"]!.GetValue<string>(), row => row!["changeKind"]!.GetValue<string>());

    [Fact]
    public void AnExportComparedWithTheSameStateIsSameForEveryWord()
    {
        var corpus = Corpus(Words);
        var export = Export(corpus, "base");
        var answer = Ok(Run(corpus, "base", "export:" + export));
        Assert.Equal(Words.Order(), Kinds(answer).Keys.Order());
        Assert.All(Kinds(answer).Values, kind => Assert.Equal("same", kind));
    }

    [Fact]
    public void AChangedGrammarGivesTheChangeKindsTheTwoGrammarsGive()
    {
        var corpus = Corpus(Words);
        var export = Export(corpus, "base");
        var fromExport = Kinds(Ok(Run(corpus, "now", "export:" + export)));
        var live = Kinds(Ok(Run(corpus, "now", "file:" + Grammar("base"))));
        Assert.Equal(live, fromExport);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["gain"] = "gained", ["lose"] = "lost", ["more"] = "doubled", ["fewer"] = "fewer-readings", ["swap"] = "readings-changed",
                ["same"] = "same", ["none"] = "same", ["retarget"] = "msa-retarget",
            }, fromExport);
    }

    [Fact]
    public void GroupByChangeKindCountsTheKindsOfAnExportComparison()
    {
        var corpus = Corpus(Words);
        var export = Export(corpus, "base");
        var groups = Ok(Run(corpus, "now", "export:" + export, group: "change.kind"))["groups"]!.AsArray();
        var counts = groups.ToDictionary(group => group!["changeKind"]!.GetValue<string>(), group => group!["count"]!.GetValue<int>());
        Assert.Equal(2, counts["same"]);
        Assert.Equal(1, counts["gained"]);
        Assert.Equal(1, counts["lost"]);
    }

    [Fact]
    public void TheAnswerNamesTheExportItComparedWith()
    {
        var corpus = Corpus(Words);
        var export = Export(corpus, "base");
        var vsExport = Ok(Run(corpus, "now", "export:" + export))["vsExport"]!.AsObject();
        Assert.Equal("motif-words-export", vsExport["export"]!.GetValue<string>());
        Assert.Equal(SIL.Motif.Host.MotifProductVersion.DisplayText, vsExport["build"]!.GetValue<string>());
        Assert.Equal(Words.Length, vsExport["words"]!.GetValue<int>());
        Assert.False(string.IsNullOrWhiteSpace(vsExport["grammarDigest"]!.GetValue<string>()));
        Assert.StartsWith("file:", vsExport["at"]!.GetValue<string>());
        Assert.StartsWith("corpus:", vsExport["in"]!.GetValue<string>());
    }

    [Fact]
    public void TheHeaderRecordsTheSelectionAndOneLineFollowsPerChosenWord()
    {
        var corpus = Corpus(Words);
        var export = Export(corpus, "base", where: "tokens > 4");
        var lines = File.ReadAllLines(export);
        var header = JsonNode.Parse(lines[0])!.AsObject();
        Assert.Equal("tokens > 4", header["where"]!.GetValue<string>());
        Assert.Equal(lines.Length - 1, header["words"]!.GetValue<int>());
        Assert.Equal(4, header["words"]!.GetValue<int>());
        Assert.All(lines.Skip(1), line => Assert.True(JsonNode.Parse(line)!.AsObject().ContainsKey("readings")));
    }

    [Fact]
    public void AWordTheExportLacksIsUnknownAndSaysSo()
    {
        var export = Export(Corpus("lose", "same"), "base");
        var answer = Ok(Run(Corpus("lose", "same", "gain"), "now", "export:" + export));
        Assert.Equal("unknown", Kinds(answer)["gain"]);
        Assert.Equal("lost", Kinds(answer)["lose"]);
    }

    [Theory]
    [InlineData("morphs", "same")]
    [InlineData("allomorphs", "readings-changed")]
    [InlineData(null, "readings-changed")]
    public void AMergeOfSameShapeAllomorphsFollowsTheSignatureAnExportIsReadWith(string? signature, string kind)
    {
        var corpus = Corpus("merged");
        var export = Export(corpus, "merge-before");
        Assert.Equal(kind, Kinds(Ok(Run(corpus, "merge-after", "export:" + export, signature: signature)))["merged"]);
    }

    private string Declared(string name, params string[] lines)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllLines(path, lines);
        return path;
    }

    private CommandOutcome<JsonObject> Judge(string corpus, string vs, string? loss = null, string? changed = null, string? gold = null, string at = "now") =>
        WordsSubject.Run(new SubjectQueryRequest(null, "words", "file:" + Grammar(at), null, null, null, null, 0, null, 2, null, null, null,
            false, false, "corpus:" + corpus, vs, null, false, null, null, ExpectLoss: loss, ExpectChanged: changed, ExpectGoldDoubled: gold), null, TestActors.Person, default, Engine);

    [Fact]
    public void AnUndeclaredLostWordIsNamedAndTheExpectationsAreNotMet()
    {
        var corpus = Corpus("lose", "same");
        var export = Export(corpus, "base");
        var block = Ok(Judge(corpus, "export:" + export, loss: Declared("empty.txt")))["expectations"]!.AsObject();
        Assert.False(block["met"]!.GetValue<bool>());
        Assert.Equal(1, block["undeclared"]!.GetValue<long>());
        Assert.Equal(1, block["lost"]!["words"]!.GetValue<int>());
        Assert.Equal(0, block["lost"]!["declared"]!.GetValue<int>());
        var word = Assert.Single(block["undeclaredWords"]!.AsArray())!.AsObject();
        Assert.Equal("lose", word["form"]!.GetValue<string>());
        Assert.Equal("lost", word["changeKind"]!.GetValue<string>());
        Assert.Equal(1, word["tokens"]!.GetValue<long>());
    }

    [Fact]
    public void EveryChangeDeclaredMeetsTheExpectationsAndTheCountsCoverTheWholeReadBeyondItsPage()
    {
        var corpus = Corpus(Words);
        var export = Export(corpus, "base");
        var answer = Ok(Judge(corpus, "export:" + export, loss: Declared("loss.txt", "lose"),
            changed: Declared("changed.txt", "swap", "fewer", "retarget", "same"),
            gold: Declared("gold.txt", "more\tthe new second reading is meant")));
        var block = answer["expectations"]!.AsObject();
        Assert.True(block["met"]!.GetValue<bool>());
        Assert.Equal(0, block["undeclared"]!.GetValue<long>());
        Assert.Equal(1, block["lost"]!["words"]!.GetValue<int>());
        Assert.Equal(3, block["changed"]!["words"]!.GetValue<int>());
        Assert.Equal(1, block["gained"]!.GetValue<long>());
        Assert.Equal(1, block["doubled"]!["words"]!.GetValue<int>());
        Assert.Equal(["same"], block["changed"]!["declaredUnchangedWords"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(1, block["changed"]!["declaredUnchanged"]!.GetValue<int>());
    }

    [Fact]
    public void ThreeDeclaredChangesAndOneUndeclaredNameOnlyTheUndeclaredOne()
    {
        var corpus = Corpus(Words);
        var export = Export(corpus, "base");
        var block = Ok(Judge(corpus, "export:" + export, loss: Declared("loss.txt", "lose"), changed: Declared("changed.txt", "swap", "fewer"),
            gold: Declared("gold.txt", "more\treason")))["expectations"]!.AsObject();
        Assert.False(block["met"]!.GetValue<bool>());
        Assert.Equal("retarget", Assert.Single(block["undeclaredWords"]!.AsArray())!["form"]!.GetValue<string>());
        Assert.Equal(1, block["changed"]!["undeclared"]!.GetValue<int>());
    }

    [Fact]
    public void AnUndeclaredGainDoesNotFailTheExpectationsButAnUndeclaredReadingsChangeDoes()
    {
        var corpus = Corpus("gain", "swap");
        var export = Export(corpus, "base");
        var gained = Ok(Judge(corpus, "export:" + export, changed: Declared("c.txt", "swap")))["expectations"]!.AsObject();
        Assert.True(gained["met"]!.GetValue<bool>());
        Assert.Equal(1, gained["gained"]!.GetValue<long>());
        var swapped = Ok(Judge(corpus, "export:" + export, changed: Declared("empty.txt")))["expectations"]!.AsObject();
        Assert.False(swapped["met"]!.GetValue<bool>());
        Assert.Equal("swap", Assert.Single(swapped["undeclaredWords"]!.AsArray())!["form"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("mixed", "more-readings")]
    [InlineData("fewer", "fewer-readings")]
    public void AnUndeclaredMoreOrFewerReadingsMakesTheExpectationsNotMet(string word, string kind)
    {
        var corpus = Corpus(word, "mixed", "fewer");
        var export = Export(corpus, "base-more");
        var all = Ok(Judge(corpus, "export:" + export, changed: Declared("empty.txt"), at: "now-more"))["expectations"]!.AsObject();
        Assert.False(all["met"]!.GetValue<bool>());
        Assert.Equal(2, all["changed"]!["undeclared"]!.GetValue<int>());
        var one = Ok(Judge(corpus, "export:" + export, changed: Declared("one.txt", word == "mixed" ? "fewer" : "mixed"), at: "now-more"))["expectations"]!.AsObject();
        Assert.False(one["met"]!.GetValue<bool>());
        var named = Assert.Single(one["undeclaredWords"]!.AsArray())!.AsObject();
        Assert.Equal(word, named["form"]!.GetValue<string>());
        Assert.Equal(kind, named["changeKind"]!.GetValue<string>());
    }

    [Fact]
    public void ADeclaredSpellingMatchesWhetherItIsPrecomposedOrDecomposed()
    {
        var corpus = Corpus("lose", "same");
        var export = Export(corpus, "base");
        var asked = Judge(corpus, "export:" + export, loss: Declared("nfd.txt", "lose".Normalize(System.Text.NormalizationForm.FormD)));
        Assert.True(Ok(asked)["expectations"]!["met"]!.GetValue<bool>());
        Assert.Equal(DeclaredReadingChanges.Key("\u00e9"), DeclaredReadingChanges.Key("e\u0301"));
        var declared = DeclaredReadingChanges.Read(Declared("c.txt", "e\u0301te\u0301"), null, null).Declared;
        Assert.True(declared!.Judge([("\u00e9t\u00e9", 3L, "lost")])["met"]!.GetValue<bool>());
    }

    [Fact]
    public void AReadWithoutExpectationsHasNoBlock()
    {
        var corpus = Corpus("lose", "same");
        var export = Export(corpus, "base");
        Assert.Null(Ok(Run(corpus, "now", "export:" + export))["expectations"]);
    }

    [Fact]
    public void ExpectationsWorkAgainstALiveGrammarLikeAnExport()
    {
        var corpus = Corpus(Words);
        var live = Ok(Judge(corpus, "file:" + Grammar("base"), loss: Declared("loss.txt", "lose")))["expectations"]!.AsObject();
        var export = Ok(Judge(corpus, "export:" + Export(corpus, "base"), loss: Declared("loss.txt", "lose")))["expectations"]!.AsObject();
        Assert.Equal(live.ToJsonString(), export.ToJsonString());
    }

    [Fact]
    public void ExpectationsWithoutVsAreRefusedAndNameTheFlag()
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "words", "file:x", ExpectLoss: Declared("l.txt", "a")), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Equal("expect-loss", outcome.Refusal!.Facts["argument"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void ABlankExpectationFileIsRefusedForEachFlag(string blank)
    {
        foreach (var request in new[]
        {
            new SubjectQueryRequest(null, "words", "file:x", Vs: "baseline", ExpectLoss: blank),
            new SubjectQueryRequest(null, "words", "file:x", Vs: "baseline", ExpectChanged: blank),
            new SubjectQueryRequest(null, "words", "file:x", Vs: "baseline", ExpectGoldDoubled: blank),
        })
        {
            var outcome = SubjectQueryCommand.Run(request, TestActors.Person);
            Assert.False(outcome.Succeeded);
            Assert.StartsWith("expect-", outcome.Refusal!.Facts["argument"]);
            Assert.Contains("blank", outcome.Refusal.Message);
        }
    }

    [Theory]
    [InlineData("where")]
    [InlineData("sample")]
    [InlineData("fold-case")]
    public void ExpectationsOnANarrowedReadAreRefused(string narrowing)
    {
        var request = new SubjectQueryRequest(null, "words", "file:x", Vs: "baseline", ExpectLoss: Declared("l.txt", "a"),
            Where: narrowing == "where" ? "tokens > 1" : null, Sample: narrowing == "sample" ? "5" : null, FoldCase: narrowing == "fold-case");
        var outcome = SubjectQueryCommand.Run(request, TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Equal(narrowing, outcome.Refusal!.Facts["argument"]);
        Assert.Contains("whole word list", outcome.Refusal.Message);
    }

    private string Edited(string source, Func<string[], string[]> edit)
    {
        var path = Path.Combine(_folder, "edited.export");
        File.WriteAllLines(path, edit(File.ReadAllLines(source)));
        return path;
    }

    private static void RefusedWith(CommandOutcome<JsonObject> outcome, string code, params string[] named)
    {
        Assert.NotNull(outcome.Refusal);
        Assert.Equal(code, outcome.Refusal!.Code);
        foreach (var text in named) Assert.Contains(text, outcome.Refusal.Message);
    }

    [Fact]
    public void AFileThatIsNotAnExportIsRefusedAndOldBuildsAreSaidToBeUnreadable()
    {
        var corpus = Corpus(Words);
        var plain = Path.Combine(_folder, "plain.txt");
        File.WriteAllText(plain, "gain\t1\nlose\t2\n");
        RefusedWith(Run(corpus, "now", "export:" + plain), "query.export-unreadable", "not a words export", "before --format export");
    }

    [Fact]
    public void AnExportOfAnotherVersionIsRefusedNamingTheBuildThatWroteIt()
    {
        var corpus = Corpus(Words);
        var export = Edited(Export(corpus, "base"), lines =>
        {
            var header = JsonNode.Parse(lines[0])!.AsObject();
            header["version"] = 9;
            header["build"] = "0.0.1-old";
            lines[0] = header.ToJsonString();
            return lines;
        });
        var outcome = Run(corpus, "now", "export:" + export);
        RefusedWith(outcome, "query.export-version", "0.0.1-old", "version 9");
        Assert.Equal("0.0.1-old", outcome.Refusal!.Facts["build"]);
    }

    [Fact]
    public void AV1ExportIsRefusedAskingToReExport()
    {
        var corpus = Corpus(Words);
        var export = Edited(Export(corpus, "base"), lines =>
        {
            var header = JsonNode.Parse(lines[0])!.AsObject();
            header["version"] = 1;
            header["build"] = "0.0.1-v1";
            lines[0] = header.ToJsonString();
            return lines;
        });
        var outcome = Run(corpus, "now", "export:" + export);
        RefusedWith(outcome, "query.export-version", "0.0.1-v1", "version 1", "Re-export");
        Assert.Contains("--format export", outcome.Refusal!.Facts["next"]);
    }

    [Fact]
    public void AWrittenExportRoundTripsReadingMorphPlacesAndMorphSignatures()
    {
        var path = Path.Combine(_folder, "roundtrip.export");
        var header = WordsExportFile.HeaderOf("sha256:digest", "baseline", "corpus:words.tsv", null, null, 2, null);
        var words = new WordsExportWord[]
        {
            new("placed", 4, ReadingStates.Parsed, [new WordsExportReading(
                new WordReading([
                    new ReadingMorph("f1", "m1", "pla", new MorphPlace.Placed([new MorphSpan(0, 3)]), "infl", "e-allomorph"),
                    new ReadingMorph("f2", "m2", "", new MorphPlace.Unplaced("span_lost_by_rule")),
                    new ReadingMorph("f0", "m0", "", new MorphPlace.Placed([])),
                ], "sig-1", "id-allomorphs"),
                "id-morphs", ["e-owner", null, "e-zero"])]),
            new("unrec", 1, ReadingStates.Parsed, [new WordsExportReading(
                new WordReading([new ReadingMorph("f3", "m3", "unrec", MorphPlace.NotRecorded)], null, "id-2"),
                "id-2-morphs", ["e-3"])]),
        };
        using (var writer = File.CreateText(path)) WordsExportFile.Write(writer, header, words);

        var read = WordsExportFile.Read(path);
        Assert.Equal(WordsExportFormat.Version, read.Header.Version);
        var placedReading = Assert.Single(read.Words["placed"].Readings);
        Assert.Equal("id-morphs", placedReading.IdentityByMorphs);
        Assert.Equal(["e-owner", null, "e-zero"], placedReading.EntryByMorphs);
        Assert.Equal([new MorphSpan(0, 3)], Assert.IsType<MorphPlace.Placed>(placedReading.Reading.Morphs[0].Place).Spans);
        Assert.Equal("span_lost_by_rule", Assert.IsType<MorphPlace.Unplaced>(placedReading.Reading.Morphs[1].Place).Reason);
        Assert.Empty(Assert.IsType<MorphPlace.Placed>(placedReading.Reading.Morphs[2].Place).Spans);
        Assert.Equal(MorphPlace.NotRecorded, read.Words["unrec"].Readings[0].Reading.Morphs[0].Place);
        var byMorphs = new ExportReadings(read, SignatureForm.Morphs).Get("placed")!;
        Assert.Equal(("id-morphs", "e-owner"), (byMorphs.Readings[0].Identity, byMorphs.Readings[0].Morphs[0].Entry));
    }

    [Fact]
    public void ANonIntegerExportVersionIsRefusedWithQueryExportVersion()
    {
        var corpus = Corpus(Words);
        var export = Edited(Export(corpus, "base"), lines =>
        {
            var header = JsonNode.Parse(lines[0])!.AsObject();
            header["version"] = 2.5;
            header["build"] = "0.0.1-frac";
            lines[0] = header.ToJsonString();
            return lines;
        });
        var outcome = Run(corpus, "now", "export:" + export);
        RefusedWith(outcome, "query.export-version", "0.0.1-frac", "version 2.5");
    }

    [Fact]
    public void OutOfOrderPlaceDiscriminatorReadsAndIncompletePlaceIsRefused()
    {
        var corpus = Corpus("lose");
        var source = Export(corpus, "base");
        var reordered = Edited(source, lines =>
        {
            var word = JsonNode.Parse(lines[1])!.AsObject();
            var morph = word["readings"]![0]!["reading"]!["morphs"]![0]!.AsObject();
            morph["place"] = new JsonObject { ["spans"] = new JsonArray(new JsonObject { ["start"] = 0, ["end"] = 1 }), ["kind"] = "placed" };
            lines[1] = word.ToJsonString();
            return lines;
        });
        var spans = Assert.IsType<MorphPlace.Placed>(WordsExportFile.Read(reordered).Words["lose"].Readings[0].Reading.Morphs[0].Place).Spans;
        Assert.Equal([new MorphSpan(0, 1)], spans);

        foreach (var corrupt in new[] { new JsonObject { ["kind"] = "placed" }, new JsonObject { ["kind"] = "unplaced" } })
        {
            var path = Path.Combine(_folder, "corrupt-" + corrupt["kind"]!.GetValue<string>() + ".export");
            var lines = File.ReadAllLines(source);
            var word = JsonNode.Parse(lines[1])!.AsObject();
            word["readings"]![0]!["reading"]!["morphs"]![0]!["place"] = corrupt.DeepClone();
            lines[1] = word.ToJsonString();
            File.WriteAllLines(path, lines);
            var refused = Assert.Throws<QueryRefusalException>(() => WordsExportFile.Read(path));
            Assert.Equal("query.export-unreadable", refused.Refusal.Code);
            Assert.Contains("place", refused.Refusal.Message);
        }
    }

    [Fact]
    public void AnExportWithoutIdentityDigestsIsRefusedNamingWhatIsMissingAndTheBuild()
    {
        var corpus = Corpus(Words);
        var export = Edited(Export(corpus, "base"), lines =>
        {
            var at = Array.FindIndex(lines, 1, line => JsonNode.Parse(line)!["readings"]!.AsArray().Count > 0);
            var word = JsonNode.Parse(lines[at])!.AsObject();
            foreach (var reading in word["readings"]!.AsArray()) reading!.AsObject().Remove("identityByMorphs");
            lines[at] = word.ToJsonString();
            return lines;
        });
        RefusedWith(Run(corpus, "now", "export:" + export), "query.export-unreadable", "identity", "line ", SIL.Motif.Host.MotifProductVersion.DisplayText);
    }

    [Fact]
    public void AnExportWithoutAGrammarDigestIsRefused()
    {
        var corpus = Corpus(Words);
        var export = Edited(Export(corpus, "base"), lines =>
        {
            var header = JsonNode.Parse(lines[0])!.AsObject();
            header.Remove("grammarDigest");
            lines[0] = header.ToJsonString();
            return lines;
        });
        RefusedWith(Run(corpus, "now", "export:" + export), "query.export-unreadable", "grammarDigest");
    }

    [Fact]
    public void ACutShortExportIsRefused()
    {
        var corpus = Corpus(Words);
        var export = Edited(Export(corpus, "base"), lines => [.. lines.Take(4)]);
        RefusedWith(Run(corpus, "now", "export:" + export), "query.export-unreadable", "cut short");
    }

    [Fact]
    public void AMissingExportFileIsRefusedNamingIt()
    {
        var corpus = Corpus(Words);
        RefusedWith(Run(corpus, "now", "export:" + Path.Combine(_folder, "nope.export")), "query.export-unreadable", "nope.export");
    }

    [Fact]
    public void AnExportNeedsAnAtStateToCompareWithAndToWrite()
    {
        var corpus = Corpus(Words);
        var export = Export(corpus, "base");
        Assert.Equal("query.state-invalid", Run(corpus, null, "export:" + export).Refusal!.Code);
        var path = Path.Combine(_folder, "none.export");
        var outcome = Run(corpus, null, output: new SubjectOut(path, "export", true));
        Assert.Equal("query.invalid", outcome.Refusal!.Code);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("where", "signatures > 1")]
    [InlineData("select", "form,signatures")]
    public void TheRetiredSignaturesRefusalNamesTheParsesCommandToRun(string argument, string text)
    {
        var outcome = WordsSubject.Run(new SubjectQueryRequest(null, "words", null, argument == "where" ? text : null, argument == "select" ? text : null, In: "corpus:x.tsv"), null, TestActors.Person, default, Engine);
        var next = outcome.Refusal!.Facts["next"];
        Assert.Equal("motif query words --in corpus:<words.tsv> --project <fwdata> --at baseline --select form,+parse", next);
        Assert.Equal(argument, outcome.Refusal.Facts["argument"]);
    }

    [Theory]
    [InlineData("draft:x")]
    [InlineData("retire:abc")]
    public void AWhatIfStateIsNotExportedAsIfItWereAParse(string at)
    {
        var corpus = Corpus(Words);
        var path = Path.Combine(_folder, "whatif.export");
        var outcome = WordsSubject.Run(new SubjectQueryRequest(null, "words", at, null, null, null, null, 0, null, 20, null, path, "export", false, false, "corpus:" + corpus, null, null, false, null, null),
            new SubjectOut(path, "export", true), TestActors.Person, default, Engine);
        Assert.Equal("query.invalid", outcome.Refusal!.Code);
        Assert.Contains("baseline", outcome.Refusal.Facts["next"]);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AnExportOfAnotherProjectIsRefusedAndOneOfTheSameProjectIsRead()
    {
        var corpus = Corpus(Words);
        var export = Edited(Export(corpus, "base"), lines =>
        {
            var header = JsonNode.Parse(lines[0])!.AsObject();
            header["projectGuid"] = "11111111-1111-1111-1111-111111111111";
            lines[0] = header.ToJsonString();
            return lines;
        });
        var refused = Assert.Throws<QueryRefusalException>(() => WordsExportFile.Read(export, "22222222-2222-2222-2222-222222222222"));
        Assert.Equal("query.export-unreadable", refused.Refusal.Code);
        Assert.Contains("11111111-1111-1111-1111-111111111111", refused.Refusal.Message);
        Assert.Contains("--format export", refused.Refusal.Facts["next"]);
        Assert.Equal("11111111-1111-1111-1111-111111111111", WordsExportFile.Read(export, "11111111-1111-1111-1111-111111111111").Header.ProjectGuid);
        Assert.Equal(Words.Length, WordsExportFile.Read(export).Words.Count);
    }

    [Fact]
    public void EveryUnreadableExportRefusalNamesTheCommandThatWritesOne()
    {
        var corpus = Corpus(Words);
        var plain = Path.Combine(_folder, "plain2.txt");
        File.WriteAllText(plain, "gain\t1\n");
        foreach (var path in new[] { plain, Path.Combine(_folder, "absent.export") })
            Assert.Contains("--format export", Assert.Throws<QueryRefusalException>(() => WordsExportFile.Read(path)).Refusal.Facts["next"]);
        File.WriteAllText(Path.Combine(_folder, "empty.export"), "");
        Assert.Contains("--format export", Assert.Throws<QueryRefusalException>(() => WordsExportFile.Read(Path.Combine(_folder, "empty.export"))).Refusal.Facts["next"]);
        _ = corpus;
    }
}
