using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>morph</c>, <c>seq</c>, <c>--count-by morph-seq</c> and <c>realizes(@stems)</c> with <c>--by-morph</c> over a corpus parse. The batch lines carry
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

    private CommandOutcome<CorpusFormsResponse> Run(string? where, bool capped = false, string? countBy = null, bool adjacent = false, bool byMorph = false,
        bool withCatalog = true, string? project = "p.fwdata", string? json = null, int? limit = null, bool grammar = true, MorphCatalog? catalog = null,
        string? recording = null, string[]? words = null)
    {
        if (words is not null) File.WriteAllText(Path.Combine(_folder, "words.tsv"), string.Concat(words.Select(word => word + "\t1\n")));
        var grammarPath = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammarPath, "grammar");
        var corpusPath = words is null ? Corpus() : Path.Combine(_folder, "words.tsv");
        return CorpusQueryCommand.Forms(new CorpusFormsRequest(corpusPath, where, json, grammar ? grammarPath : null, ProjectPath: project, Limit: limit, CountBy: countBy,
                Adjacent: adjacent, ByMorph: byMorph),
            null, default, new Recorded(recording ?? Recording(capped), capped || recording is not null), Path.Combine(_folder, "cache" + (recording is null ? "" : "-own")), catalog: withCatalog ? catalog ?? Catalog() : null,
            entryOfForm: item => item.Value == "fany" ? Entries[0] : item.Value == "ish" ? Entries[1] : null);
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
            new CorpusFormsRequest(Corpus(), where, null, now, ProjectPath: "p.fwdata", BaselineGrammarPath: vs), null, default, builder,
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
        Assert.Equal(["fanyisha"], Matched(Run($"seq(msa:{Caus}, msa:{Sm})", adjacent: true)));
        Assert.Equal(["fanyishana"], Matched(Run($"seq(msa:{Root}, msa:{Caus}, msa:{Recp})", adjacent: true)));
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
        Assert.DoesNotContain("bare", Matched(RunRootClass("morph(root.class:verb)")));
        Assert.DoesNotContain("bare", Matched(RunRootClass("morph(root.class:noun)")));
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

    [Fact]
    public void CountByMorphSeqCountsOneWordPerDistinctSequenceOverMatchingReadings()
    {
        var outcome = Run($"morph(msa:{Recp})", countBy: "morph-seq");
        var report = outcome.Value!.MorphSeqs!;
        Assert.True(report.Complete);
        Assert.Equal(2, report.Words);
        Assert.Equal(60, report.Tokens);
        Assert.Equal(3, report.Distinct);
        Assert.Equal(["fany/do", "ish/CAUS", "an/RECP", "a/SM"], report.Sequences[0].Seq);
        Assert.Equal([1, 40, 1], [report.Sequences[0].Types, (int)report.Sequences[0].Tokens, report.Sequences[0].Examples.Count]);
        Assert.Equal("fanyishana", report.Sequences[0].Examples[0]);
        Assert.Equal(["fanyaana"], report.Sequences.Single(entry => entry.Seq.Contains("ana/RECP")).Examples);
    }

    [Fact]
    public void CountByMorphSeqCarriesEachMorphsEntryMsaAndGloss()
    {
        var report = Run($"morph(msa:{Recp})", countBy: "morph-seq").Value!.MorphSeqs!;
        var morphs = report.Sequences[0].Morphs;
        Assert.Equal(report.Sequences[0].Seq.Count, morphs.Count);
        Assert.Equal(["fany", "ish", "an", "a"], morphs.Select(morph => morph.Text));
        Assert.Equal(["do", "CAUS", "RECP", "SM"], morphs.Select(morph => morph.Gloss));
        Assert.Equal([Root, Caus, Recp, Sm], morphs.Select(morph => morph.Msa));
        Assert.Equal([Entries[0], Entries[1], Entries[2], Entries[3]], morphs.Select(morph => morph.Entry));
    }

    [Fact]
    public void CountByMorphSeqWithASeqKeepsOnlyTheReadingsThatSatisfyIt()
    {
        var report = Run("seq(do, CAUS, RECP)", countBy: "morph-seq").Value!.MorphSeqs!;
        var only = Assert.Single(report.Sequences);
        Assert.Equal(["fany/do", "ish/CAUS", "an/RECP", "a/SM"], only.Seq);
        Assert.Equal(1, report.Distinct);
    }

    [Fact]
    public void CountByMorphSeqWithoutAWhereCountsEveryReadingAndIsMarkedIncompleteWhenAWordWasCapped()
    {
        var outcome = Run(null, capped: true, countBy: "morph-seq", limit: 2);
        var report = outcome.Value!.MorphSeqs!;
        Assert.False(report.Complete);
        Assert.Equal(2, report.Sequences.Count);
        Assert.True(report.Distinct > 2);
        Assert.Equal("fany/do ish/CAUS a/SM".Split(' '), report.Sequences[0].Seq);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, Run(null, countBy: "bogus").Refusal!.Code);
    }

    [Fact]
    public void ASeqInAQueryJsonDocumentRunsAndRoundTripsIntoTheHeader()
    {
        var json = "{\"version\":\"motif.query.v2\",\"from\":\"forms\",\"where\":{\"seq\":{\"items\":[\"msa:" + Caus + "\",\"msa:" + Sm + "\"],\"adjacent\":true}}}";
        var outcome = Run(null, json: json);
        Assert.Equal(["fanyisha"], Matched(outcome));
        Assert.Contains("adjacent=true", outcome.Value!.Where, StringComparison.Ordinal);
    }

    private string Stems(params string[] lines)
    {
        var path = Path.Combine(_folder, "stems-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllLines(path, lines);
        return path;
    }

    [Fact]
    public void ARealizesStemsFileMeansAnyOfItsLinesAndByMorphGroupsPerMorph()
    {
        var stems = Stems("# the stems", Root, "", Caus, $"{Entries[0]}:{Absent}");
        var outcome = Run($"realizes(@{stems}, attested)", byMorph: true, project: null, withCatalog: false);
        Assert.Equal(["cappedw", "fanyaana", "fanyisha", "fanyishana", "ishfany", "other", "plain"], Matched(outcome));
        var groups = outcome.Value!.ByMorph!;
        Assert.Equal(3, groups.Count);
        Assert.Equal(1, groups.Count(group => group.Types == 0 && group.Tokens == 0));
        var root = groups.Single(group => group.Morpheme.Contains(Root, StringComparison.Ordinal));
        Assert.Equal(7, root.Types);
        Assert.Equal(159, root.Tokens);
        Assert.Equal("fanyisha", root.Examples[0]);
        var caus = groups.Single(group => group.Morpheme.Contains(Caus, StringComparison.Ordinal));
        Assert.Equal(3, caus.Types);
        Assert.Equal(120, caus.Tokens);
        Assert.Equal(3, outcome.Value.Realizes!.Count);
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
    public void ABadStemsFileOrByMorphWithoutRealizesIsRefused()
    {
        Assert.Equal(RefusalCodes.QueryCorpusUnreadable, Run($"realizes(@{Path.Combine(_folder, "missing.txt")}, attested)", project: null, withCatalog: false).Refusal!.Code);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, Run($"realizes(@{Stems("# nothing", "")}, attested)", project: null, withCatalog: false).Refusal!.Code);
        Assert.Equal(RefusalCodes.QueryCorpusInvalid, Run($"morph(msa:{Root})", byMorph: true).Refusal!.Code);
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
        var outcome = Run($"realizes({Absent}, attested)", project: null, byMorph: true, catalog: Catalog().WithAllomorphs([Absent]));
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
        Assert.Equal(["doublew"], Matched(Run("seq(CAUS, CAUS)", adjacent: true, recording: recording, words: words)));
        Assert.Equal(["crossw", "doublew", "gapw", "onew"], Matched(Run("morph(CAUS) or morph(do)", recording: recording, words: words)));
    }

    [Fact]
    public void AClassTokenIsNeverASubstring()
    {
        Assert.Equal(RefusalCodes.QuerySeqItemUnknown, Run("seq(CAU, RECP)").Refusal!.Code);
        Assert.Equal(RefusalCodes.QuerySeqItemUnknown, Run("morph(deriv)").Refusal!.Code);
    }
}
