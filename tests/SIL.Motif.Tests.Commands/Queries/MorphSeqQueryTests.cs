using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>morph</c>, <c>seq</c>, <c>realizes(@stems)</c> with <c>--by-morph</c> over a corpus parse. The batch lines carry
/// spans that tile each word, as in <see cref="ReadingsQueryTests"/>.
/// </summary>
public sealed class MorphSeqQueryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("morph-seq-query").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string Id(int n) => Guid.Parse($"00000000-0000-0000-0000-0000000000a{n}").ToString("D");

    private static readonly string Root = Id(1);
    private static readonly string Caus = Id(2);
    private static readonly string Recp = Id(3);
    private static readonly string Sm = Id(4);
    private static readonly string Absent = Id(9);
    private static readonly string[] Entries = Enumerable.Range(1, 4).Select(n => Guid.Parse($"00000000-0000-0000-0000-0000000000e{n}").ToString("D")).ToArray();

    private static string Form(string msa) => msa.Replace("a", "c");

    private static (string Msa, string Text) M(string msa, string text) => (msa, text);

    private static string Line(string word, bool capped, params (string Msa, string Text)[][] readings)
    {
        var analyses = new JsonArray();
        foreach (var reading in readings)
        {
            var morphs = new JsonArray();
            var spans = new JsonArray();
            var at = 0;
            for (var item = 0; item < reading.Length; item++)
            {
                morphs.Add(new JsonObject { ["form"] = Form(reading[item].Msa), ["msa"] = reading[item].Msa, ["inflType"] = null, ["guessedString"] = null });
                var end = at + reading[item].Text.Length;
                spans.Add(new JsonObject
                {
                    ["item"] = item, ["reason"] = null, ["rule"] = null,
                    ["spans"] = new JsonArray(new JsonObject { ["offsets"] = new JsonArray(at, end), ["segments"] = new JsonArray(at, end), ["text"] = reading[item].Text }),
                });
                at = end;
            }
            analyses.Add(new JsonObject
            {
                ["morphs"] = morphs,
                ["morphSpans"] = new JsonObject { ["morphemes"] = spans, ["segmentCount"] = at + 1, ["surface"] = word, ["unattributed"] = new JsonArray() },
            });
        }
        return new JsonObject
        {
            ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0,
            ["capped"] = capped, ["timedOut"] = false, ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    private sealed class Recorded(string recording, bool capped) : IRealizesIndexBuilder
    {
        public string Identity { get; } = (capped ? "seq-capped" : "seq-clean").PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-seq").FullName, "analyses.jsonl");
            File.WriteAllText(path, recording);
            return path;
        }
    }

    // Chains: root CAUS SM; root CAUS RECP SM and root RECP SM; CAUS root; root SM RECP.
    private static string Recording(bool withCapped) => string.Join("\n", new[]
    {
        Line("fanyisha", false, [M(Root, "fany"), M(Caus, "ish"), M(Sm, "a")]),
        Line("fanyishana", false, [M(Root, "fany"), M(Caus, "ish"), M(Recp, "an"), M(Sm, "a")], [M(Root, "fany"), M(Recp, "ishan"), M(Sm, "a")]),
        Line("ishfany", false, [M(Caus, "ish"), M(Root, "fany")]),
        Line("fanyaana", false, [M(Root, "fany"), M(Sm, "a"), M(Recp, "ana")]),
        Line("plain", false, [M(Root, "plai"), M(Sm, "n")]),
        Line("cappedw", withCapped, [M(Root, "cap"), M(Sm, "pedw")]),
        Line("other", false, [M(Root, "ot"), M(Sm, "her")]),
    }) + "\n";

    private static readonly string[] Words = ["fanyisha", "fanyishana", "ishfany", "fanyaana", "plain", "cappedw", "other"];

    private static readonly long[] Counts = [50, 40, 30, 20, 10, 5, 4];

    private string Corpus()
    {
        var path = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(path, string.Concat(Words.Select((word, position) => word + "\t" + Counts[position] + "\n")));
        return path;
    }

    private static MorphCatalog Catalog() => MorphCatalog.From(new (string, string, string, string?)[]
    {
        (Root, Entries[0], MorphKinds.Stem, "do"), (Caus, Entries[1], MorphKinds.Derivational, "CAUS"),
        (Recp, Entries[2], MorphKinds.Derivational, "RECP"), (Sm, Entries[3], MorphKinds.Inflectional, "SM"),
    });

    private CommandOutcome<CorpusFormsResponse> Run(string? where, bool capped = false, bool withCatalog = true, string? project = "p.fwdata", int? limit = null, bool grammar = true, MorphCatalog? catalog = null,
        string? recording = null, string[]? words = null)
    {
        if (words is not null) File.WriteAllText(Path.Combine(_folder, "words.tsv"), string.Concat(words.Select(word => word + "\t1\n")));
        var grammarPath = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammarPath, "grammar");
        var corpusPath = words is null ? Corpus() : Path.Combine(_folder, "words.tsv");
        return CorpusQueryCommand.Forms(new CorpusFormsRequest(corpusPath, where, GrammarPath: grammar ? grammarPath : null, ProjectPath: project, Limit: limit),
            TestActors.Person, null, default, new Recorded(recording ?? Recording(capped), capped || recording is not null), Path.Combine(_folder, "cache" + (recording is null ? "" : "-own")), catalog: withCatalog ? catalog ?? Catalog() : null,
            entryOfForm: item => item.Value == "fany" ? Entries[0] : item.Value == "ish" ? Entries[1] : null);
    }

    [Theory]
    [InlineData("tatdada", "tat/do + da/CAUS + da/CAUS")]
    [InlineData("tatdadada", "tat/do + da/CAUS + da/CAUS + da/CAUS")]
    [InlineData("tatdat", "tat/do + da/CAUS + t/CAUS")]
    public void ARepeatedSuffixIsShownWithItsOwnTextEveryTime(string word, string expected)
    {
        var row = Assert.Single(RepeatedSuffixRow(word, groupBy: null).Value!.Rows);

        Assert.Equal([expected], row.MorphSeq!);
    }

    [Fact]
    public void AGroupOfARepeatedSuffixNamesItOnceAndNeverAsOneJoinedText()
    {
        var groups = GroupsOf(RepeatedSuffixRow("tatdada", groupBy: "morph-seq"));

        Assert.Equal("tat/do + da/CAUS", Assert.Single(groups).Key);
    }

    [Theory]
    [InlineData("datatat", "da/CIRC + tat/do + at/CIRC")]
    [InlineData("dadatatatat", "da/CIRC + da/CIRC + tat/do + at/CIRC + at/CIRC")]
    public void ACircumfixRepeatsNothingAndEachHalfShowsItsOwnForm(string word, string expected)
    {
        var recorded = JsonNode.Parse(RepeatedSuffixRecording.Of(word))!;
        recorded["analyses"]![0]!.AsObject().Remove("morphOccurrences");
        var unrecorded = recorded.ToJsonString() + "\n";

        foreach (var groupBy in new[] { null, "morph-seq", "stem-prev", "stem-next" })
        {
            var with = RepeatedSuffixRow(word, groupBy);
            var without = RepeatedSuffixRow(word, groupBy, unrecorded);
            if (groupBy is not null) Assert.Equal(GroupsOf(without), GroupsOf(with));
        }
        Assert.Equal([expected], RepeatedSuffixRow(word, groupBy: null).Value!.Rows.Single().MorphSeq!);
        var parse = RepeatedSuffixRow(word, groupBy: null, parses: true).Value!.Rows.Single().Parse!;
        Assert.False(ShownMorphs.Adds(Assert.Single(parse.Readings)));
    }

    [Theory]
    [InlineData("listed", "mother", "listed/CIRC")]
    [InlineData(null, "mother", "mother/CIRC")]
    [InlineData(null, null, "CIRC")]
    public void ARowNamesAMorphWithNoTextByWhatTheLexiconHoldsAndGroupsItAsBefore(string? listed, string? headword, string expected)
    {
        var lexicon = new MorphLexicon(true, Headword: headword, Senses: [new LexiconSense("sense", new Dictionary<string, string?> { ["en"] = "CIRC" })],
            GlossWritingSystem: "en");
        var morph = new ReadingMorph("form", "abcdefgh-msa", "", MorphPlace.NotRecorded, Lexicon: lexicon, ListedForm: listed);
        var word = new WordReadings(ReadingStates.Parsed, [new WordReading([morph])]);

        Assert.Equal([expected], ReadingColumns.ShownSequences(word));
        Assert.Equal(["abcdefgh/CIRC"], ReadingColumns.Values(word, ReadingColumns.MorphSeq));
    }

    [Fact]
    public void ACompoundOfOneRootNamesTheRootEveryTime()
    {
        var row = RepeatedSuffixRow("tattat", groupBy: null).Value!.Rows.Single();

        Assert.Equal(["tat/do + tat/do"], row.MorphSeq!);
    }

    // PanGloss 0.57.0 gave no word two guesses, so this reading is built by hand.
    [Fact]
    public void ARepeatedGuessedRootShowsTheGuessAndNotThePatternsForm()
    {
        var root = new ReadingMorph("pattern", "guessed", "kuku", MorphPlace.NotRecorded, ListedForm: "[S]", GuessedString: "ku");
        var application = new ShownMorph("pattern", "guessed", Guessed: "ku");
        var reading = new WordReading([root], Occurrences: [[application, application]]);

        var shown = ReadingColumns.ShownSequences(new WordReadings(ReadingStates.Parsed, [reading]));

        Assert.Equal(["ku + ku"], shown);
    }

    private CommandOutcome<CorpusFormsResponse> RepeatedSuffixRow(string word, string? groupBy, string? recording = null, bool parses = false)
    {
        var words = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(words, word + "\t1\n");
        var grammarPath = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammarPath, "grammar");
        var catalog = MorphCatalog.From(new (string, string, string, string?)[]
        {
            (RepeatedSuffixRecording.Root, Entries[0], MorphKinds.Stem, "do"),
            (RepeatedSuffixRecording.Suffix, Entries[1], MorphKinds.Derivational, "CAUS"),
            (RepeatedSuffixRecording.Circumfix, Entries[2], MorphKinds.Derivational, "CIRC"),
        }).WithListedForms(new Dictionary<string, string?>
        {
            [RepeatedSuffixRecording.RootForm] = "tat", [RepeatedSuffixRecording.Da] = "da", [RepeatedSuffixRecording.T] = "t",
            [RepeatedSuffixRecording.CircumfixBefore] = "da", [RepeatedSuffixRecording.CircumfixAfter] = "at",
        });
        var outcome = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(words, "readings > 0", GrammarPath: grammarPath, ProjectPath: "p.fwdata", GroupBy: groupBy) { WithMorphSeq = groupBy is null && !parses, WithParse = parses },
            TestActors.Person, null, default, new Recorded(recording ?? RepeatedSuffixRecording.Of(word), true),
            Path.Combine(_folder, "cache-repeat-" + (recording is null ? "with" : "without")), catalog: catalog);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome;
    }

    private sealed class ByGrammar(string baseRecording, string nowRecording) : IRealizesIndexBuilder
    {
        public string Identity { get; } = "seq-by-grammar".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-seq").FullName, "analyses.jsonl");
            File.WriteAllText(path, File.ReadAllText(grammarPath) == "base" ? baseRecording : nowRecording);
            return path;
        }
    }

    [Fact]
    public void AVsSeqAsksTheVsGrammarsOwnParseAndNotTheAtGrammars()
    {
        var before = Path.Combine(_folder, "before.json");
        var now = Path.Combine(_folder, "now.json");
        File.WriteAllText(before, "base");
        File.WriteAllText(now, "now");
        // The --at grammar gives "ishfany" no reading, so the chain CAUS then root exists only under --vs.
        var nowRecording = Recording(false).Replace(Line("ishfany", false, [M(Caus, "ish"), M(Root, "fany")]), Line("ishfany", false));
        Assert.NotEqual(Recording(false), nowRecording);
        var builder = new ByGrammar(Recording(false), nowRecording);
        CommandOutcome<CorpusFormsResponse> Forms(string where, string? vs) => CorpusQueryCommand.Forms(
            new CorpusFormsRequest(Corpus(), where, GrammarPath: now, ProjectPath: "p.fwdata", BaselineGrammarPath: vs), TestActors.Person, null, default, builder,
            Path.Combine(_folder, "cache-vs"), catalog: Catalog(), entryOfForm: item => item.Value == "fany" ? Entries[0] : item.Value == "ish" ? Entries[1] : null);
        var chain = $"seq(msa:{Caus}, msa:{Root})";
        Assert.Empty(Matched(Forms(chain, null)));
        Assert.Equal(["ishfany"], Matched(Forms("vs." + chain, before)));
        Assert.Empty(Matched(Forms(chain, before)));
        Assert.Equal(["ishfany"], Matched(Forms($"vs.{chain} and change.kind = lost", before)));
    }

    private static string[] Matched(CommandOutcome<CorpusFormsResponse> outcome) => outcome.Refusal is null
        ? [.. outcome.Value!.Rows.Select(row => row.Form).Order(StringComparer.Ordinal)]
        : throw new Xunit.Sdk.XunitException(outcome.Refusal.Code + ": " + outcome.Refusal.Message);

    [Fact]
    public void SeqKeepsTheOrderAndAllowsGapsByDefault()
    {
        Assert.Equal(["fanyaana", "fanyishana"], Matched(Run($"seq(msa:{Root}, msa:{Recp})")));
        Assert.Equal(["fanyisha", "fanyishana"], Matched(Run($"seq(msa:{Root}, msa:{Caus})")));
        Assert.Equal(["ishfany"], Matched(Run($"seq(msa:{Caus}, msa:{Root})")));
    }

    [Fact]
    public void AdjacentNeedsTheMorphsNextToEachOtherByCallOrByFlag()
    {
        var gaps = Matched(Run($"seq(msa:{Caus}, msa:{Sm})"));
        Assert.Equal(["fanyisha", "fanyishana"], gaps);
        Assert.Equal(["fanyisha"], Matched(Run($"seq(msa:{Caus}, msa:{Sm}, adjacent=true)")));
        Assert.Equal(["fanyishana"], Matched(Run($"seq(msa:{Root}, msa:{Caus}, msa:{Recp}, adjacent=true)")));
    }

    [Fact]
    public void AMorphIsUsedOnceSoARepeatedItemNeedsTwoMorphs()
    {
        Assert.Empty(Matched(Run($"seq(msa:{Root}, msa:{Root})")));
        Assert.Empty(Matched(Run($"seq(msa:{Sm}, msa:{Sm})")));
    }

    [Fact]
    public void MorphMatchesAnyReadingWithTheMorph()
    {
        Assert.Equal(["fanyaana", "fanyishana"], Matched(Run($"morph(msa:{Recp})")));
        Assert.Equal(["fanyaana", "fanyishana"], Matched(Run($"morph({Recp})")));
        Assert.Equal(["fanyaana", "fanyishana"], Matched(Run($"morph(form:{Form(Recp)})")));
        Assert.Equal(["fanyishana"], Matched(Run("morph(text:ishan)")));
    }

    [Fact]
    public void ClassTokensMatchGlossClassOrInflectionTypeThroughTheProject()
    {
        Assert.Equal(["fanyishana"], Matched(Run("seq(do, CAUS, RECP)")));
        Assert.Equal(["fanyishana"], Matched(Run("seq(stem, caus, recp)")));
        Assert.Equal(["fanyaana", "fanyishana"], Matched(Run("morph(derivational) and morph(RECP)")));
    }

    [Fact]
    public void RootPfxAndSfxItemsResolveThroughTheLexiconToTheEntry()
    {
        Assert.Equal(["fanyisha", "fanyishana"], Matched(Run("seq(root:fany, sfx:ish)")));
        Assert.Equal(["ishfany"], Matched(Run("seq(sfx:ish, root:fany)")));
        Assert.Equal(["fanyisha", "fanyishana", "ishfany"], Matched(Run($"morph(entry:{Entries[1]})")));
    }

    [Fact]
    public void ItemsThatNeedTheProjectAreRefusedWithoutOne()
    {
        var refused = Run("seq(CAUS, RECP)", withCatalog: false, project: null);
        Assert.Equal(RefusalCodes.QueryReadingsNeedsProject, refused.Refusal!.Code);
        Assert.Equal(RefusalCodes.QueryReadingsNeedsProject, Run($"morph(entry:{Entries[0]})", withCatalog: false, project: null).Refusal!.Code);
        Assert.Equal(["fanyaana", "fanyishana"], Matched(Run($"morph(msa:{Recp})", withCatalog: false, project: null)));
        Assert.Equal(["fanyishana"], Matched(Run("morph(text:ishan)", withCatalog: false, project: null)));
    }

    [Fact]
    public void AnItemThatMatchesNoMorphIsRefusedNotAnsweredWithZero()
    {
        Assert.Equal(RefusalCodes.QuerySeqItemUnknown, Run("seq(do, CUAS)").Refusal!.Code);
        Assert.Equal(RefusalCodes.QuerySeqItemUnknown, Run($"morph(msa:{Absent})").Refusal!.Code);
        Assert.Equal(RefusalCodes.QuerySeqItemUnknown, Run("morph(text:nowhere)").Refusal!.Code);
    }

    private static readonly string NounRoot = Id(5);
    private static readonly string BareRoot = Id(6);
    private static readonly string TransitiveRoot = Id(7);

    // Roots: a verb, a noun, one with no category and one under Transitive Verb.
    private static string RootClassRecording() => string.Join("\n", new[]
    {
        Line("fanya", false, [M(Root, "fany"), M(Sm, "a")]),
        Line("mtoto", false, [M(NounRoot, "mtot"), M(Sm, "o")]),
        Line("bare", false, [M(BareRoot, "bar"), M(Sm, "e")]),
        Line("pika", false, [M(TransitiveRoot, "pik"), M(Sm, "a")]),
        Line("pikisha", false, [M(TransitiveRoot, "pik"), M(Caus, "ish"), M(Sm, "a")], [M(NounRoot, "pikish"), M(Sm, "a")]),
    }) + "\n";

    private static readonly string[] RootClassWords = ["fanya", "mtoto", "bare", "pika", "pikisha"];

    private static MorphCatalog CategorisedCatalog() => MorphCatalog.From(new (string, string, string, string?)[]
    {
        (Root, Entries[0], MorphKinds.Stem, "do"), (Caus, Entries[1], MorphKinds.Derivational, "CAUS"), (Sm, Entries[3], MorphKinds.Inflectional, "SM"),
        (NounRoot, Entries[2], MorphKinds.Stem, "thing"), (BareRoot, Entries[2], MorphKinds.Stem, "plain"), (TransitiveRoot, Entries[2], MorphKinds.Stem, "cook"),
    }).WithCategories(
        [(Root, ["Verb", "v"]), (NounRoot, ["Noun", "n"]), (TransitiveRoot, ["Transitive Verb", "vt", "Verb", "v"])],
        [new LexiconCategory("Verb", "v"), new LexiconCategory("Noun", "n"), new LexiconCategory("Transitive Verb", "vt")]);

    private CommandOutcome<CorpusFormsResponse> RunRootClass(string where, bool withCatalog = true) =>
        Run(where, recording: RootClassRecording(), words: RootClassWords, catalog: CategorisedCatalog(), withCatalog: withCatalog, project: withCatalog ? "p.fwdata" : null);

    [Fact]
    public void RootClassMatchesAReadingWhoseRootIsInTheCategoryOrBelowIt()
    {
        Assert.Equal(["fanya", "pika", "pikisha"], Matched(RunRootClass("morph(root.class:Verb)")));
        Assert.Equal(["fanya", "pika", "pikisha"], Matched(RunRootClass("morph(root.class:V)")));
        Assert.Equal(["pika", "pikisha"], Matched(RunRootClass("morph(root.class:vt)")));
        Assert.Equal(["pika", "pikisha"], Matched(RunRootClass("morph(\"root.class:Transitive Verb\")")));
        Assert.Equal(["mtoto", "pikisha"], Matched(RunRootClass("morph(root.class:noun)")));
    }

    [Fact]
    public void ANoneWhereOnTheRootBeingAVerbExcludesEveryWordWithAVerbRootReading()
    {
        Assert.Equal(["bare", "mtoto"], Matched(RunRootClass("not morph(root.class:verb)")));
        Assert.Equal(["mtoto"], Matched(RunRootClass("morph(root.class:noun) and not morph(root.class:verb)")));
    }

    [Fact]
    public void ARootWithNoCategoryHasNoRootClassSoItMatchesNoValueAndIsNeverAVerb()
    {
        Assert.DoesNotContain(Matched(RunRootClass("morph(root.class:verb)")), item => item == "bare");
        Assert.DoesNotContain(Matched(RunRootClass("morph(root.class:noun)")), item => item == "bare");
        Assert.Contains("bare", Matched(RunRootClass("not morph(root.class:verb) and not morph(root.class:noun)")));
    }

    [Fact]
    public void OnlyAStemHasARootClassSoAnAffixOfTheSameNameIsNotMatchedAsOne()
    {
        var catalog = MorphCatalog.From(new (string, string, string, string?)[] { (Root, Entries[0], MorphKinds.Stem, "do"), (Sm, Entries[3], MorphKinds.Inflectional, "SM") })
            .WithCategories([(Sm, ["Verb"])], [new LexiconCategory("Verb", "v")]);
        var outcome = Run("morph(root.class:verb)", recording: RootClassRecording(), words: ["fanya"], catalog: catalog);
        Assert.Equal(RefusalCodes.QuerySeqItemUnknown, outcome.Refusal!.Code);
    }

    [Fact]
    public void AnUnknownCategoryIsRefusedInPlainWordsWithTheNearNames()
    {
        var refused = RunRootClass("not morph(root.class:Vrb)").Refusal!;
        Assert.Equal(RefusalCodes.QueryRootClassUnknown, refused.Code);
        Assert.Contains("does not have", refused.Message);
        Assert.Contains("Verb", refused.Message);
        Assert.Equal("root.class:Vrb", refused.Facts!["item"]);
        var far = RunRootClass("morph(root.class:zzzzzzzz)").Refusal!;
        Assert.Equal(RefusalCodes.QueryRootClassUnknown, far.Code);
        Assert.Contains("No category name is near it", far.Message);
    }

    [Fact]
    public void RootClassWorksAsAnItemOfSeq()
    {
        Assert.Equal(["fanya", "pika", "pikisha"], Matched(RunRootClass("seq(root.class:verb, SM)")));
        Assert.Equal(["pikisha"], Matched(RunRootClass("seq(root.class:vt, CAUS, SM)")));
        Assert.Empty(Matched(RunRootClass("seq(SM, root.class:verb)")));
    }

    [Fact]
    public void AValueThatIsOneCategorysNameAndAnothersAbbreviationIsRefusedNamingBoth()
    {
        var catalog = CategorisedCatalog().WithCategories([(Root, ["Verb", "v"])],
            [new LexiconCategory("Verb", "v"), new LexiconCategory("Noun", "n"), new LexiconCategory("Adverb", "Verb")]);
        var refused = Run("morph(root.class:verb)", recording: RootClassRecording(), words: RootClassWords, catalog: catalog).Refusal!;
        Assert.Equal(RefusalCodes.QueryRootClassAmbiguous, refused.Code);
        Assert.Contains("Verb / v", refused.Message);
        Assert.Contains("Adverb / Verb", refused.Message);
    }

    [Fact]
    public void ARootClassNeedsTheProject()
    {
        Assert.Equal(RefusalCodes.QueryReadingsNeedsProject, RunRootClass("morph(root.class:verb)", withCatalog: false).Refusal!.Code);
    }

    [Fact]
    public void SeqNeedsAGrammar()
    {
        Assert.Equal(RefusalCodes.QueryReadingsNeedsGrammar, Run($"morph(msa:{Root})", grammar: false).Refusal!.Code);
    }

    [Fact]
    public void NegationIsRefusedUnlessTheParseIsComplete()
    {
        var refused = Run($"not seq(msa:{Caus}, msa:{Root})", capped: true);
        Assert.Equal(RefusalCodes.QuerySeqNegationIncomplete, refused.Refusal!.Code);
        var complete = Run($"not seq(msa:{Caus}, msa:{Root})");
        Assert.Equal(["cappedw", "fanyaana", "fanyisha", "fanyishana", "other", "plain"], Matched(complete));
        Assert.True(complete.Value!.ReadingsInfo!.Complete);
    }

    private string Stems(params string[] lines)
    {
        var path = Path.Combine(_folder, "stems-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllLines(path, lines);
        return path;
    }

    [Fact]
    public void ARealizesStemsFileMeansAnyOfItsLines()
    {
        var stems = Stems("# the stems", Root, "", Caus, $"{Entries[0]}:{Absent}");
        var outcome = Run($"realizes(@{stems}, attested)", project: null, withCatalog: false);
        Assert.Equal(["cappedw", "fanyaana", "fanyisha", "fanyishana", "ishfany", "other", "plain"], Matched(outcome));
        Assert.Equal(3, outcome.Value!.Realizes!.Count);
        Assert.Contains(outcome.Value.Realizes!, set => set.Reasons.Any(reason => reason.Code == "no-parses"));
    }

    [Fact]
    public void AStemsFileOfOneMorphBehavesAsTheSingleArgument()
    {
        var single = Matched(Run($"realizes({Recp}, attested)", project: null, withCatalog: false));
        var listed = Matched(Run($"realizes(@{Stems(Recp)}, attested)", project: null, withCatalog: false));
        Assert.Equal(single, listed);
        Assert.NotEmpty(listed);
    }

    [Fact]
    public void ABadStemsFileIsRefused()
    {
        Assert.Equal(RefusalCodes.QueryCorpusUnreadable, Run($"realizes(@{Path.Combine(_folder, "missing.txt")}, attested)", project: null, withCatalog: false).Refusal!.Code);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, Run($"realizes(@{Stems("# nothing", "")}, attested)", project: null, withCatalog: false).Refusal!.Code);
        Assert.Equal(RefusalCodes.QueryRealizesNoParses, Run($"realizes({Entries[0]}:{Absent}, attested)", project: null, withCatalog: false).Refusal!.Code);
    }

    [Fact]
    public void NegatedStemsFileWithAnAbsentMorphIsRefusedAsIncomplete()
    {
        var refused = Run($"not realizes(@{Stems(Root, $"{Entries[0]}:{Absent}")}, attested)", project: null, withCatalog: false);
        Assert.Equal(RefusalCodes.QueryRealizesNegationIncomplete, refused.Refusal!.Code);
    }

    private static string[] Realized(CommandOutcome<CorpusFormsResponse> outcome) => Matched(outcome);

    [Fact]
    public void AnEntryIdMeansEveryAnalysisOfTheEntryLikeMorphEntry()
    {
        var one = Run($"realizes({Entries[1]}, attested)", project: null);
        Assert.Equal(["fanyisha", "fanyishana", "ishfany"], Realized(one));
        Assert.Equal(Matched(Run($"morph(entry:{Entries[1]})")), Realized(one));
        Assert.Equal(Realized(one), Realized(Run($"realizes(entry:{Entries[1]}, attested)", project: null)));
        var two = MorphCatalog.From(new (string, string, string, string?)[]
        {
            (Root, Entries[0], MorphKinds.Stem, "do"), (Sm, Entries[0], MorphKinds.Inflectional, "SM"),
            (Caus, Entries[1], MorphKinds.Derivational, "CAUS"), (Recp, Entries[2], MorphKinds.Derivational, "RECP"),
        });
        var both = Run($"realizes({Entries[0]}, attested)", project: null, catalog: two);
        Assert.Equal(["cappedw", "fanyaana", "fanyisha", "fanyishana", "ishfany", "other", "plain"], Realized(both));
        Assert.Equal(Realized(both), Matched(Run($"morph(entry:{Entries[0]})", catalog: two)));
        Assert.Equal(["fanyaana", "fanyishana"], Realized(Run($"realizes({Recp}, attested)", project: null)));
    }

    [Fact]
    public void AnIdNoMorphAndNoEntryCarriesIsRefusedNotAnsweredAsNoParses()
    {
        var noProject = Run($"realizes({Entries[1]}, attested)", project: null, withCatalog: false);
        Assert.Equal(RefusalCodes.QueryRealizesIdUnknown, noProject.Refusal!.Code);
        Assert.Contains("--project", noProject.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(RefusalCodes.QueryRealizesIdUnknown, Run($"realizes({Id(8)}, attested)", project: null).Refusal!.Code);
        Assert.Equal(RefusalCodes.QueryRealizesIdUnknown, Run($"realizes({Absent}, attested)", project: null, withCatalog: false).Refusal!.Code);
    }

    [Fact]
    public void AnAllomorphTheProjectHoldsButNoParseCarriesRealizesNoWordsInsteadOfBeingRefused()
    {
        var outcome = Run($"realizes({Absent}, attested)", project: null, catalog: Catalog().WithAllomorphs([Absent]));
        Assert.Null(outcome.Refusal);
        Assert.Empty(Matched(outcome));
        Assert.Contains("carried by no corpus parse", outcome.Value!.Realizes!.SelectMany(set => set.Reasons).Select(reason => reason.Detail).Single());
        Assert.Equal(RefusalCodes.QueryRealizesIdUnknown, Run($"realizes({Id(8)}, attested)", project: null, catalog: Catalog().WithAllomorphs([Absent])).Refusal!.Code);
    }

    [Fact]
    public void AStemsFileLineThatIsRefusedNamesItsLineNumberEvenAfterBlankCommentAndDuplicateLines()
    {
        var stems = Stems("# the stems", Root, "", Root, Id(8));
        var refused = Run($"realizes(@{stems}, attested)", project: null).Refusal!;
        Assert.Equal(RefusalCodes.QueryRealizesIdUnknown, refused.Code);
        Assert.Contains("line 5", refused.Message, StringComparison.Ordinal);
        Assert.Contains(stems, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AStemsFileWithAByteOrderMarkReadsItsFirstLine()
    {
        var path = Path.Combine(_folder, "bom.txt");
        File.WriteAllText(path, Root + "\n" + Caus + "\n", new System.Text.UTF8Encoding(true));
        Assert.Equal(["cappedw", "fanyaana", "fanyisha", "fanyishana", "ishfany", "other", "plain"], Matched(Run($"realizes(@{path}, attested)", project: null, withCatalog: false)));
    }

    [Fact]
    public void OrderIsNeverCheckedAcrossReadingsAndARepeatedItemNeedsTwoMorphsInOneReading()
    {
        var recording = string.Join("\n", new[]
        {
            Line("crossw", false, [M(Root, "cro"), M(Sm, "ssw")], [M(Caus, "cro"), M(Recp, "ssw")]),
            Line("doublew", false, [M(Root, "dou"), M(Caus, "bl"), M(Caus, "e"), M(Sm, "w")]),
            Line("gapw", false, [M(Caus, "ga"), M(Root, "p"), M(Caus, "w")]),
            Line("onew", false, [M(Root, "on"), M(Caus, "ew")]),
        }) + "\n";
        string[] words = ["crossw", "doublew", "gapw", "onew"];
        Assert.Empty(Matched(Run($"seq(msa:{Sm}, msa:{Recp})", recording: recording, words: words)));
        Assert.Empty(Matched(Run($"seq(msa:{Root}, msa:{Recp})", recording: recording, words: words)));
        Assert.Equal(["doublew", "gapw"], Matched(Run("seq(CAUS, CAUS)", recording: recording, words: words)));
        Assert.Equal(["doublew"], Matched(Run("seq(CAUS, CAUS, adjacent=true)", recording: recording, words: words)));
        Assert.Equal(["crossw", "doublew", "gapw", "onew"], Matched(Run("morph(CAUS) or morph(do)", recording: recording, words: words)));
    }

    [Fact]
    public void AClassTokenIsNeverASubstring()
    {
        Assert.Equal(RefusalCodes.QuerySeqItemUnknown, Run("seq(CAU, RECP)").Refusal!.Code);
        Assert.Equal(RefusalCodes.QuerySeqItemUnknown, Run("morph(deriv)").Refusal!.Code);
    }

    // A project file the streaming reader accepts: one entry per analysis, each with one sense.
    private string ProjectFile(string name, string gloss)
    {
        var path = Path.Combine(_folder, name);
        var entries = new[] { (Entries[0], Root), (Entries[3], Sm) };
        File.WriteAllText(path, "<languageproject version=\"7000072\">" + string.Concat(entries.Select((pair, at) =>
            $"<rt class=\"LexEntry\" guid=\"{pair.Item1}\"><MorphoSyntaxAnalyses><objsur guid=\"{pair.Item2}\" t=\"o\"/></MorphoSyntaxAnalyses><Senses><objsur guid=\"s{at}\" t=\"o\"/></Senses></rt>" +
            $"<rt class=\"{(at == 0 ? "MoStemMsa" : "MoInflAffMsa")}\" guid=\"{pair.Item2}\"/>" +
            $"<rt class=\"LexSense\" guid=\"s{at}\"><MorphoSyntaxAnalysis><objsur guid=\"{pair.Item2}\" t=\"r\"/></MorphoSyntaxAnalysis><Gloss><AUni ws=\"en\">{gloss}{at}</AUni></Gloss></rt>")) +
            "</languageproject>");
        return path;
    }

    // A project whose stem analysis has these senses, read as English then French.
    private string ProjectWithSenses(string name, params (string Ws, string Text)[][] stemSenses)
    {
        var path = Path.Combine(_folder, name);
        var senses = string.Concat(stemSenses.Select((gloss, at) =>
            $"<rt class=\"LexSense\" guid=\"s{at}\"><MorphoSyntaxAnalysis><objsur guid=\"{Root}\" t=\"r\"/></MorphoSyntaxAnalysis><Gloss>" +
            string.Concat(gloss.Select(alternative => $"<AUni ws=\"{alternative.Ws}\">{alternative.Text}</AUni>")) + "</Gloss></rt>"));
        File.WriteAllText(path, "<languageproject version=\"7000072\"><rt class=\"LangProject\" guid=\"p\"><CurAnalysisWss><Uni>en fr</Uni></CurAnalysisWss></rt>" +
            $"<rt class=\"LexEntry\" guid=\"{Entries[0]}\"><MorphoSyntaxAnalyses><objsur guid=\"{Root}\" t=\"o\"/></MorphoSyntaxAnalyses><Senses>" +
            string.Concat(stemSenses.Select((_, at) => $"<objsur guid=\"s{at}\" t=\"o\"/>")) + "</Senses></rt>" +
            $"<rt class=\"MoStemMsa\" guid=\"{Root}\"/>" + senses + "</languageproject>");
        return path;
    }

    private string StemLabel(string project)
    {
        var outcome = RunReading(new CorpusFormsRequest(Corpus(), null, GrammarPath: project, ProjectPath: project) { WithMorphSeq = true });
        return Assert.Single(Assert.Single(outcome.Value!.Rows, row => row.Form == "plain").MorphSeq!);
    }

    private CommandOutcome<CorpusFormsResponse> RunReading(CorpusFormsRequest request) => CorpusQueryCommand.Forms(request with { Where = "readings > 0" }, TestActors.Person, null, default,
        new Recorded(Recording(false), false), Path.Combine(_folder, "cache-lexicon"), read: new CatalogRead());

    [Fact]
    public void AGlossInAnotherWritingSystemIsNeverBorrowed()
    {
        var project = ProjectWithSenses("fr-only.fwdata", [("fr", "livre")]);
        var lexicon = Assert.IsType<MorphLexicon>(MorphCatalog.FromFwdata(project, withForms: false).Of(Root));
        var sense = Assert.Single(lexicon.Senses!);
        Assert.Null(sense.GlossIn("en"));
        Assert.Equal("livre", sense.GlossIn("fr"));
        Assert.Null(lexicon.Gloss);
        Assert.DoesNotContain("/", StemLabel(project).Split(" + ")[0]);
    }

    [Fact]
    public void EverySenseOfAnAnalysisIsListedInFieldWorksOrderAndTheLabelMarksTheOthers()
    {
        var project = ProjectWithSenses("two.fwdata", [("en", "first")], [("en", "second")]);
        var lexicon = Assert.IsType<MorphLexicon>(MorphCatalog.FromFwdata(project, withForms: false).Of(Root));
        Assert.Equal(["first", "second"], lexicon.Senses!.Select(sense => sense.GlossIn("en")));
        Assert.StartsWith("plai/first(+1)", StemLabel(project));
    }

    [Fact]
    public void AnAnalysisWithNoSenseHasAnEmptyListNotAGuessedGloss()
    {
        var project = ProjectWithSenses("none.fwdata");
        var lexicon = Assert.IsType<MorphLexicon>(MorphCatalog.FromFwdata(project, withForms: false).Of(Root));
        Assert.True(lexicon.Found);
        Assert.Empty(lexicon.Senses!);
        Assert.Equal("plai", StemLabel(project).Split(" + ")[0]);
    }

    [Fact]
    public void AnAnalysisTheLexiconDoesNotHoldIsNotFoundNotUnloaded()
    {
        var catalog = MorphCatalog.FromFwdata(ProjectWithSenses("one.fwdata", [("en", "x")]), withForms: false);
        Assert.False(catalog.Lexicon("not-an-analysis").Found);
        Assert.Null(catalog.Of("not-an-analysis"));
    }

    [Fact]
    public void AMorphSeqColumnAloneNamesTheGlossesOfTheLexiconAtTheGrammarsState()
    {
        var grammar = ProjectFile("state.fwdata", "state");
        var live = ProjectFile("live.fwdata", "live");
        var outcome = RunReading(new CorpusFormsRequest(Corpus(), null, GrammarPath: grammar, ProjectPath: live) { WithMorphSeq = true });
        var row = Assert.Single(outcome.Value!.Rows, row => row.Form == "plain");
        Assert.Equal(["plai/state0 + n/state1"], row.MorphSeq);
    }

    [Fact]
    public void AParseColumnAloneNamesTheEntryOfEachMorph()
    {
        var outcome = RunReading(new CorpusFormsRequest(Corpus(), null, GrammarPath: ProjectFile("state.fwdata", "state"), ProjectPath: ProjectFile("live.fwdata", "live")) { WithParse = true });
        var morphs = Assert.Single(Assert.Single(outcome.Value!.Rows, row => row.Form == "plain").Parse!.Readings).Morphs;
        Assert.All(morphs, morph => Assert.NotNull(morph.Lexicon?.Entry));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMorphColumnWithoutAReadableLexiconIsRefusedNotAnsweredWithoutGlosses(bool parses)
    {
        var request = new CorpusFormsRequest(Corpus(), null, GrammarPath: Path.Combine(_folder, "grammar.json"), ProjectPath: null) { WithMorphSeq = !parses, WithParse = parses };
        File.WriteAllText(request.GrammarPath!, "grammar");
        Assert.Equal(RefusalCodes.QueryReadingsNeedsProject, RunReading(request).Refusal!.Code);
        var unreadable = request with { ProjectPath = Path.Combine(_folder, "missing.fwdata") };
        var refused = RunReading(unreadable).Refusal!;
        Assert.Equal(RefusalCodes.QueryReadingsNeedsProject, refused.Code);
        Assert.Contains("could not be read", refused.Message);
    }

    [Fact]
    public void ComparingTwoStatesNamesTheAtSideByItsOwnLexiconAndNeverByTheVsSides()
    {
        var at = ProjectFile("at.fwdata", "at");
        var vs = ProjectFile("vs.fwdata", "vs");
        var outcome = RunReading(new CorpusFormsRequest(Corpus(), null, GrammarPath: at, ProjectPath: ProjectFile("live.fwdata", "live"), BaselineGrammarPath: vs) { WithMorphSeq = true });
        Assert.Equal(["plai/at0 + n/at1"], Assert.Single(outcome.Value!.Rows, row => row.Form == "plain").MorphSeq);
        Assert.DoesNotContain(outcome.Value.Rows, row => row.MorphSeq?.Any(seq => seq.Contains("vs") || seq.Contains("live")) == true);
    }

    // Stem allomorphs: "kal" before SM, "kali" before CAUS and RECP; kalikali has a reading of each.
    private static string StemRecording() => string.Join("\n", new[]
    {
        Line("kala", false, [M(Root, "kal"), M(Sm, "a")]),
        Line("kalaa", false, [M(Root, "kal"), M(Sm, "aa")]),
        Line("kaliish", false, [M(Root, "kali"), M(Caus, "ish")]),
        Line("kalian", false, [M(Root, "kali"), M(Recp, "an")]),
        Line("kalikali", false, [M(Root, "kal"), M(Sm, "ikali")], [M(Root, "kali"), M(Sm, "kali")]),
    }) + "\n";

    private static IReadOnlyList<(string Key, int Types, long Tokens)> GroupsOf(CommandOutcome<CorpusFormsResponse> outcome) =>
        [.. (outcome.Refusal is null ? outcome.Value!.Groups! : throw new Xunit.Sdk.XunitException(outcome.Refusal.Code + ": " + outcome.Refusal.Message)).Groups.Select(group => (group.Key, group.Types, group.Tokens))];

    private CommandOutcome<CorpusFormsResponse> RunStemGroup(string groupBy)
    {
        var words = new[] { "kala", "kalaa", "kaliish", "kalian", "kalikali" };
        File.WriteAllText(Path.Combine(_folder, "words.tsv"), string.Concat(words.Select((word, at) => word + "\t" + (at + 1) * 10 + "\n")));
        var grammarPath = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammarPath, "grammar");
        return CorpusQueryCommand.Forms(new CorpusFormsRequest(Path.Combine(_folder, "words.tsv"), null, GrammarPath: grammarPath, ProjectPath: "p.fwdata", GroupBy: groupBy),
            TestActors.Person, null, default, new Recorded(StemRecording(), false), Path.Combine(_folder, "cache-stem"), catalog: Catalog());
    }

    [Fact]
    public void GroupingByStemAllomorphCountsEachWordOncePerAllomorphItsReadingsUse()
    {
        // Entry guids stand in for headwords here; kalikali counts under both allomorphs.
        var entry = Entries[0];
        (string, int, long)[] allomorphs = [($"{entry}/do:~kali", 3, 30L + 40 + 50), ($"{entry}/do:~kal", 3, 10L + 20 + 50)];
        Assert.Equal(allomorphs, GroupsOf(RunStemGroup("stem-allomorph")));
        (string, int, long)[] stems = [($"{entry}/do", 5, 150L)];
        Assert.Equal(stems, GroupsOf(RunStemGroup("stem")));
    }

    [Fact]
    public void GroupingByStemNextCountsEachStemAllomorphPerFollowingMorph()
    {
        var entry = Entries[0];
        (string, int, long)[] expected =
        [
            ($"{entry}/do:~kal + ikali/SM", 1, 50L), ($"{entry}/do:~kali + kali/SM", 1, 50L), ($"{entry}/do:~kali + an/RECP", 1, 40L), ($"{entry}/do:~kali + ish/CAUS", 1, 30L),
            ($"{entry}/do:~kal + aa/SM", 1, 20L), ($"{entry}/do:~kal + a/SM", 1, 10L),
        ];
        Assert.Equal(expected, GroupsOf(RunStemGroup("stem-next")));
    }

    [Fact]
    public void AStemAllomorphTheProjectListsNoFormForShowsTheSurfaceTextMarked()
    {
        var outcome = RunStemGroup("stem-allomorph");
        Assert.All(GroupsOf(outcome), group => Assert.Contains(":~", group.Key));
    }

    private static readonly string Root2 = Id(5);

    // Two homograph stems whose headwords carry their numbers, and a project that lists the allomorph forms.
    private static MorphCatalog HomographCatalog()
    {
        LexiconAnalysis Row(string msa, string entry, string kind, string headword, string gloss) =>
            new(msa, entry, kind, headword, null, [new LexiconSense(msa + "-sense", new Dictionary<string, string?> { ["en"] = gloss })]);
        return MorphCatalog.From(new[]
        {
            Row(Root, Entries[0], MorphKinds.Stem, "kal1", "do"), Row(Root2, Entries[1], MorphKinds.Stem, "kal2", "cut"), Row(Caus, Entries[2], MorphKinds.Derivational, "-ish", "CAUS"),
            Row(Sm, Entries[3], MorphKinds.Inflectional, "-a", "SM"),
        }, "en").WithListedForms(new Dictionary<string, string?> { [Form(Root)] = "kal", [Form(Root2)] = "kal", [Form(Caus)] = "ish", [Form(Sm)] = "a" });
    }

    private static string HomographRecording() => string.Join("\n", new[]
    {
        Line("kala", false, [M(Root, "kal"), M(Sm, "a")]),
        Line("kalab", false, [M(Root2, "kal"), M(Sm, "ab")]),
        Line("kalkal", false, [M(Root, "kal"), M(Root2, "kal")]),
        Line("ishkal", false, [M(Caus, "ish"), M(Root, "kal")]),
        Line("ishab", false, [M(Caus, "ish"), M(Sm, "ab")]),
    }) + "\n";

    private CommandOutcome<CorpusFormsResponse> RunHomograph(string? groupBy, string? where = null, string? project = "p.fwdata", bool catalog = true)
    {
        var words = new[] { "kala", "kalab", "kalkal", "ishkal", "ishab" };
        var path = Path.Combine(_folder, "homograph.tsv");
        File.WriteAllText(path, string.Concat(words.Select((word, at) => word + "\t" + (at + 1) * 10 + "\n")));
        var grammarPath = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammarPath, "grammar");
        return CorpusQueryCommand.Forms(new CorpusFormsRequest(path, where, GrammarPath: grammarPath, ProjectPath: project, GroupBy: groupBy),
            TestActors.Person, null, default, new Recorded(HomographRecording(), false), Path.Combine(_folder, "cache-homograph"), catalog: catalog ? HomographCatalog() : null);
    }

    [Fact]
    public void TwoHomographStemsAreToldApartByTheirHeadwordNumbers()
    {
        // kal1: kala, ishkal, kalkal; kal2: kalab, kalkal (a compound); ishab has no stem.
        (string, int, long)[] expected = [("kal1/do", 3, 80L), ("(none)", 1, 50L), ("kal2/cut", 2, 50L)];
        Assert.Equal(expected, GroupsOf(RunHomograph("stem")));
        (string, int, long)[] allomorphs = [("kal1/do:kal", 3, 80L), ("(none)", 1, 50L), ("kal2/cut:kal", 2, 50L)];
        Assert.Equal(allomorphs, GroupsOf(RunHomograph("stem-allomorph")));
    }

    [Fact]
    public void ACompoundHasTwoStemValuesAndTheFirstStemIsFollowedByTheSecond()
    {
        var next = GroupsOf(RunHomograph("stem-next")).ToDictionary(group => group.Key, group => group.Tokens);
        Assert.Equal(30L, next["kal1/do:kal + kal/cut"]);
        Assert.Equal(30L, next["kal2/cut:kal + (end)"]);
        Assert.Equal(40L, next["kal1/do:kal + (end)"]);
        Assert.Equal(10L, next["kal1/do:kal + a/SM"]);
    }

    [Fact]
    public void StemPrevNamesThePrefixBeforeTheStemAndStartWhenThereIsNone()
    {
        var prev = GroupsOf(RunHomograph("stem-prev")).ToDictionary(group => group.Key, group => group.Tokens);
        Assert.Equal(40L, prev["ish/CAUS + kal1/do:kal"]);
        Assert.Equal(40L, prev["(start) + kal1/do:kal"]);
        Assert.Equal(30L, prev["kal/do + kal2/cut:kal"]);
    }

    [Fact]
    public void AWhereOnTheStemAllomorphKeepsTheWordsWhoseReadingsUseIt()
    {
        Assert.Equal(["kalab", "kalkal"], Matched(RunHomograph(null, "stem-allomorph = \"kal2/cut:kal\"")));
        Assert.Equal(["ishkal", "kala", "kalkal"], Matched(RunHomograph(null, "stem = \"kal1/do\"")));
    }

    [Fact]
    public void AStemColumnWithoutAProjectIsRefusedNotAnsweredAsNone()
    {
        var refused = RunHomograph("stem-allomorph", project: null, catalog: false).Refusal!;
        Assert.Equal(RefusalCodes.QueryReadingsNeedsProject, refused.Code);
    }
}
