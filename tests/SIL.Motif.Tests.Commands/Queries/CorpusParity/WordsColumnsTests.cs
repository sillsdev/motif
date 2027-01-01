using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// The words subject's stored-data columns (#1190 <c>disposition</c>, <c>+analyses</c>), its <c>final:n</c> group key, and the two #998 reads it answers:
/// the words that use a morpheme (a null allomorph included) and a word list compared across two grammars in one call.
/// </summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class WordsColumnsTests(PristineProjectFixture pristine)
{
    private static SubjectQueryRequest Request(CorpusParityFixture f, string? project = null, string? at = null, string? where = null, string? select = null,
        string? group = null, string? vs = null, string? @in = null, int limit = 50) =>
        new(project, "words", at, where, select, group, null, 0, null, limit, null, null, null, false, false, @in ?? "corpus:" + f.Corpus(), vs);

    private static CommandOutcome<JsonObject> Run(CorpusParityFixture f, SubjectQueryRequest request, WordsStore? store = null) =>
        WordsSubject.Run(request, null, TestActors.Person, default, forms => f.Forms(forms with
        {
            At = null, Vs = null, GrammarPath = QueryState.FilePathOf(forms.At), BaselineGrammarPath = QueryState.FilePathOf(forms.Vs),
        }), store);

    private static JsonObject Ok(CommandOutcome<JsonObject> outcome)
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private string Project(CorpusParityFixture f, params (string Category, string Evidence, string Form)[] disposed)
    {
        string project;
        using (var cache = pristine.NewScratch()) project = cache.ProjectId.Path;
        var root = Path.GetDirectoryName(project)!;
        Assert.True(ProposalCommands.New(new NewDraftRequest(project, "1.0", "d", "dispositions"), TestActors.Person).Succeeded);
        foreach (var (category, evidence, form) in disposed)
        {
            var recorded = WordTypeDispositionCommands.Record(new DisposeWordFormsRequest(project, "1.0", [form], category, evidence, null, false, "ana", DraftName: "d"), TestActors.Person);
            Assert.True(recorded.Succeeded, recorded.Refusal?.Message);
        }
        if (disposed.Length > 0)
        {
            Assert.True(DraftRationale.Write(project, "1.0", "d", "Dispositions for words test.").Succeeded);
            var finalized = DraftRationale.Finalize(new FinalizeRequest(project, "1.0", "d"));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(project, "1.0", finalized.Value!.ProposalId),
                new InCommandRun(Path.Combine(root, "managed"), null), CancellationToken.None);
            Assert.True(dried.Succeeded, dried.Refusal?.Message);
            var applied = ProposalCommands.Apply(new ApplyRequest(project, "1.0", finalized.Value!.ProposalId, TestActors.Person, Force: true));
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
        }
        return project;
    }

    [Fact]
    public void TheSchemaListsDispositionAsAColumnAndAnalysesAsAPresetAndNoScreen()
    {
        var schema = SubjectSchema.Describe(ReadSubjects.Words);
        var columns = schema["columns"]!.AsArray().Select(column => (string)column!["name"]!).ToArray();
        Assert.Contains("disposition", columns);
        Assert.Contains("final:n", columns);
        Assert.DoesNotContain("screen", columns);
        Assert.Equal(["+analyses", "+positions", "+parse"], schema["presets"]!.AsArray().Select(preset => (string)preset!["name"]!));
    }

    [Fact]
    public void ADispositionIsAColumnAWhereFieldAndAGroupKeyJoinedToTheParse()
    {
        using var f = new CorpusParityFixture();
        var project = Project(f, ("other-language", "borrowed", "solo"), ("non-word", "typo", "nothing"));

        // A disposed type that now parses.
        var parsing = Ok(Run(f, Request(f, project, "file:" + f.Grammar("now"), "disposition exists and parse.state is parsed", "form,tokens,disposition")));
        var row = Assert.Single(parsing["rows"]!.AsArray());
        Assert.Equal(("solo", "other-language"), ((string)row!["form"]!, (string)row["disposition"]!));

        var all = Ok(Run(f, Request(f, project, "file:" + f.Grammar("now"), select: "form,disposition", where: "tokens > 7")))["rows"]!.AsArray();
        Assert.Equal("non-word", (string?)all.Single(item => (string?)item!["form"] == "nothing")!["disposition"]);
        Assert.Null(all.Single(item => (string?)item!["form"] == "tofauti")!["disposition"]);

        var groups = Ok(Run(f, Request(f, project, group: "disposition")))["groups"]!.AsArray();
        Assert.Equal([null, "non-word", "other-language"], groups.Select(item => (string?)item!["disposition"]).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal(CorpusParityFixture.Words.Length, groups.Sum(item => (int)item!["types"]!));
    }

    [Fact]
    public void ADispositionKeyIsTheWordTypeKeySoACanonicallyEquivalentSpellingMatches()
    {
        using var f = new CorpusParityFixture();
        var project = Project(f, ("other-language", "borrowed", "cafe\u0301"));
        var list = Path.Combine(f.Folder, "cafe.tsv");
        File.WriteAllText(list, "caf\u00e9\t3\nsolo\t2\n");

        var rows = Ok(Run(f, Request(f, project, where: "disposition exists", select: "form,disposition", @in: "file:" + list)))["rows"]!.AsArray();

        Assert.Equal(("caf\u00e9", "other-language"), ((string)Assert.Single(rows)!["form"]!, (string)rows[0]!["disposition"]!));
    }

    [Fact]
    public void ADispositionRowsAreUnchangedWhenTheQueryNeverNamesDisposition()
    {
        using var f = new CorpusParityFixture();
        var project = Project(f, ("other-language", "borrowed", "solo"));

        var withProject = Ok(Run(f, Request(f, project, where: "tokens > 5")));
        var without = Ok(Run(f, Request(f, null, where: "tokens > 5")));

        Assert.Equal(without["rows"]!.ToJsonString(), withProject["rows"]!.ToJsonString());
    }

    [Fact]
    public void DispositionWithoutAProjectIsRefusedWithTheFlagToGive()
    {
        using var f = new CorpusParityFixture();

        var refusal = Run(f, Request(f, null, where: "disposition exists")).Refusal!;

        Assert.Contains("--project", refusal.Message);
        Assert.Contains("disposition", refusal.Message);
    }

    [Fact]
    public void FinalNGroupsByTheLastNSegmentsOfTheWord()
    {
        using var f = new CorpusParityFixture();

        var groups = Ok(Run(f, Request(f, group: "final:2")))["groups"]!.AsArray();

        Assert.All(groups, item => Assert.Contains("final:2", item!.AsObject().Select(pair => pair.Key)));
        var shared = groups.Single(item => (string?)item!["final:2"] == "ng");
        Assert.Equal(2, (int)shared!["types"]!);
        Assert.Equal(CorpusParityFixture.Words.Length, groups.Sum(item => (int)item!["types"]!));
        var lilirunthu = groups.Single(item => (string?)item!["final:2"] == "hu");
        Assert.Equal(3, (int)lilirunthu!["types"]!);
    }

    [Fact]
    public void FinalNIsAFilterToo()
    {
        using var f = new CorpusParityFixture();

        var rows = Ok(Run(f, Request(f, where: "final:2 is \"hu\"", select: "form")))["rows"]!.AsArray();

        Assert.Equal(["kadilirunthu", "tamililirunthu", "tamirunthu"], rows.Select(item => (string)item!["form"]!).Order(StringComparer.Ordinal));
    }

    // #998.3: one call compares a word list across two grammars, and each row equals the call for that word alone.
    [Fact]
    public void ABatchCompareOfAWordListEqualsOneCallPerWord()
    {
        using var f = new CorpusParityFixture();
        var words = CorpusParityFixture.Words.Select(item => item.Word).ToArray();
        var list = Path.Combine(f.Folder, "batch.tsv");
        File.WriteAllText(list, string.Concat(words.Select(word => word + "\t1\n")));
        string Now() => "file:" + f.Grammar("now");
        string Base() => "file:" + f.Grammar("base");
        const string Columns = "form,tokens,parse.state,readings,change.kind,vs.parse.state,vs.readings";

        var batch = Ok(Run(f, Request(f, null, Now(), select: Columns, vs: Base(), @in: "file:" + list)))["rows"]!.AsArray();

        Assert.Equal(words.Length, batch.Count);
        foreach (var word in words)
        {
            var single = Path.Combine(f.Folder, "one-" + word + ".tsv");
            File.WriteAllText(single, word + "\t1\n");
            var alone = Ok(Run(f, Request(f, null, Now(), select: Columns, vs: Base(), @in: "file:" + single)))["rows"]!.AsArray();
            Assert.Equal(Assert.Single(alone)!.ToJsonString(), batch.Single(item => (string?)item!["form"] == word)!.ToJsonString());
        }
        Assert.Contains(batch, item => (string?)item!["changeKind"] != "same");
    }

    private static WordsStore Analyses(Func<IReadOnlyList<string>, IReadOnlyDictionary<string, JsonArray>> read, string? note = null) =>
        new(_ => CommandOutcome<IReadOnlyDictionary<string, string>>.Success(new Dictionary<string, string>()), (_, forms, _) => CommandOutcome<WordsStoredAnalyses>.Success(new(read(forms), note)));

    private static JsonArray Stored(string opinion, string form) =>
        [new JsonObject { ["opinion"] = opinion, ["morphs"] = new JsonArray(new JsonObject { ["form"] = form, ["gloss"] = "g", ["category"] = "n" }) }];

    [Fact]
    public void PlusAnalysesAddsTheStoredAnalysesOfEachWordOfThePageOnly()
    {
        using var f = new CorpusParityFixture();
        var asked = new List<string>();
        var store = Analyses(forms =>
        {
            asked.AddRange(forms);
            return forms.ToDictionary(form => form, form => Stored("approved", form));
        });

        var answer = Ok(Run(f, Request(f, "p.fwdata", select: "+analyses", limit: 2), store));

        var rows = answer["rows"]!.AsArray();
        Assert.Equal(["tofauti", "kulishana"], rows.Select(row => (string)row!["form"]!));
        Assert.Equal(["tofauti", "kulishana"], asked);
        Assert.All(rows, row => Assert.Equal("approved", (string?)row!["analyses"]![0]!["opinion"]));
        Assert.Equal(["form", "tokens", "analyses"], rows[0]!.AsObject().Select(pair => pair.Key));
    }

    [Fact]
    public void PlusAnalysesNeedsFormInTheSelectAndAProject()
    {
        using var f = new CorpusParityFixture();
        var store = Analyses(_ => new Dictionary<string, JsonArray>());

        var noForm = Run(f, Request(f, "p.fwdata", select: "tokens,+analyses"), store).Refusal!;
        var noProject = Run(f, Request(f, null, select: "form,+analyses"), store).Refusal!;

        Assert.Contains("form", noForm.Message);
        Assert.Contains("--project", noProject.Message);
    }

    [Fact]
    public void PlusParseGivesTheStateEveryReadingAndEachMorphsSpansIdsAndLexicon()
    {
        using var f = new CorpusParityFixture();

        var answer = Ok(Run(f, Request(f, "p.fwdata", "file:" + f.Grammar("now"), where: "form is tofauti", select: "form,+parse")));

        var row = Assert.Single(answer["rows"]!.AsArray())!.AsObject();
        Assert.Equal(["form", "parse"], row.Select(pair => pair.Key));
        var parse = row["parse"]!.AsObject();
        Assert.Equal(["state", "complete", "surface", "readings"], parse.Select(pair => pair.Key));
        Assert.Equal("parsed", (string)parse["state"]!);
        Assert.True((bool)parse["complete"]!);
        Assert.Equal("tofauti", (string)parse["surface"]!);
        var readings = parse["readings"]!.AsArray();
        Assert.Equal(2, readings.Count);
        var fused = readings.Single(reading => reading!["morphs"]!.AsArray().Count == 1)!["morphs"]!.AsArray().Single()!.AsObject();
        Assert.Equal(("tofauti", CanonicalId.FromGuid(Guid.Parse(CorpusParityFixture.Fused)).Value), ((string)fused["text"]!, (string)fused["msa"]!));
        Assert.Equal(CanonicalId.FromGuid(Guid.Parse(CorpusParityFixture.Fused.Replace("a", "c"))).Value, (string)fused["allomorph"]!);
        Assert.Equal(0, (int)fused["spans"]!.AsArray().Single()!["start"]!);
        Assert.Equal(7, (int)fused["spans"]!.AsArray().Single()!["end"]!);
        var lexicon = fused["lexicon"]!.AsObject();
        Assert.Equal("found", (string)lexicon["status"]!);
        Assert.True(CanonicalId.TryParse((string?)lexicon["entry"], out _));
        Assert.True(lexicon.ContainsKey("listedForm"));
        Assert.True(lexicon.ContainsKey("senses"));
        var split = readings.Single(reading => reading!["morphs"]!.AsArray().Count == 2)!["morphs"]!.AsArray();
        Assert.Equal(["tofaut", "i"], split.Select(morph => (string)morph!["text"]!));
        Assert.Equal(new[] { CorpusParityFixture.Root, CorpusParityFixture.Deriv }.Select(id => CanonicalId.FromGuid(Guid.Parse(id)).Value), split.Select(morph => (string)morph!["msa"]!));
        Assert.All(split, morph => Assert.False(string.IsNullOrEmpty((string?)morph!["lexicon"]!["entry"])));
        Assert.Equal(CanonicalId.FromGuid(Guid.Parse(CorpusParityFixture.SlotId)).Value, (string)split[1]!["slot"]!);
        Assert.Null(split[0]!["slot"]);
        Assert.Null(fused["slot"]);
        Assert.False(row.ContainsKey("parses"));
    }

    [Fact]
    public void PlusParseHeaderStatesOffsetsWritingSystemsAndTheLexiconFileRead()
    {
        using var f = new CorpusParityFixture();

        var answer = Ok(Run(f, Request(f, "p.fwdata", "file:" + f.Grammar("now"), where: "form is tofauti", select: "form,+parse")));

        var info = answer["parseInfo"]!.AsObject();
        Assert.Equal("utf16", (string)info["offsets"]!);
        Assert.Equal("NFD-lower", (string)info["surfaceForm"]!);
        Assert.Single(info["glossWritingSystems"]!.AsArray());
        Assert.Equal("project", (string)info["lexicon"]!["state"]!);
        Assert.True(info["lexicon"]!.AsObject().ContainsKey("file"));
    }

    [Fact]
    public void PlusParseAtAnUnknownWritingSystemIsRefusedWithTheProjectsOwn()
    {
        using var f = new CorpusParityFixture();

        var outcome = Run(f, Request(f, "p.fwdata", "file:" + f.Grammar("now"), select: "form,+parse@zz"));

        Assert.False(outcome.Succeeded);
        var refusal = outcome.Refusal!;
        Assert.Contains("zz is not an analysis writing system", refusal.Message);
        Assert.Contains("one of:", refusal.Message);
    }

    [Fact]
    public void PlusParseGivesAWordWithNoReadingAnEmptyListAndNeedsFormProjectAndAt()
    {
        using var f = new CorpusParityFixture();
        var now = "file:" + f.Grammar("now");

        var none = Ok(Run(f, Request(f, "p.fwdata", now, where: "form is nothing", select: "form,+parse")));
        var parse = Assert.Single(none["rows"]!.AsArray())!["parse"]!;
        Assert.Empty(parse["readings"]!.AsArray());
        Assert.Equal("none", (string)parse["state"]!);

        Assert.Contains("--project", Run(f, Request(f, null, now, select: "form,+parse")).Refusal!.Message);
        Assert.Contains("--at", Run(f, Request(f, "p.fwdata", select: "form,+parse")).Refusal!.Message);
        Assert.Contains("form", Run(f, Request(f, "p.fwdata", now, select: "tokens,+parse")).Refusal!.Message);
    }

    private static string WriteParses(CorpusParityFixture f, string format, string where)
    {
        var path = Path.Combine(f.Folder, "parse." + format);
        var request = Request(f, "p.fwdata", "file:" + f.Grammar("now"), where: where, select: "form,+parse");
        var outcome = WordsSubject.Run(request, new SubjectOut(path, format, true), TestActors.Person, default, forms => f.Forms(forms with
        {
            At = null, Vs = null, GrammarPath = QueryState.FilePathOf(forms.At), BaselineGrammarPath = QueryState.FilePathOf(forms.Vs),
        }));
        Ok(outcome);
        return File.ReadAllText(path);
    }

    [Fact]
    public void PlusParseInTsvKeepsTheReadingsAsJson()
    {
        using var f = new CorpusParityFixture();

        var lines = WriteParses(f, "tsv", "form is tofauti").TrimEnd('\n').Split('\n');

        Assert.Equal(["form\tparse", "tofauti"], [lines[0], lines[1].Split('\t')[0]]);
        var parse = JsonNode.Parse(lines[1].Split('\t')[1])!.AsObject();
        Assert.Equal([1, 2], parse["readings"]!.AsArray().Select(reading => reading!["morphs"]!.AsArray().Count).Order());
    }

    [Fact]
    public void JsonlStartsWithATypedHeaderThenTypedRowsAndAWordTheIndexCouldNotParseIsNotComplete()
    {
        using var f = new CorpusParityFixture();

        var lines = WriteParses(f, "jsonl", "form is missing or form is tofauti").TrimEnd('\n').Split('\n').Select(line => JsonNode.Parse(line)!.AsObject()).ToList();

        Assert.Equal(3, lines.Count);
        Assert.Equal("header", (string)lines[0]["type"]!);
        Assert.Equal("utf16", (string)lines[0]["parseInfo"]!["offsets"]!);
        Assert.False(lines[0].ContainsKey("rows"));
        Assert.All(lines.Skip(1), line => Assert.Equal("row", (string)line["type"]!));
        Assert.Equal(2, lines.Single(line => (string?)line["form"] == "tofauti")["parse"]!["readings"]!.AsArray().Count);
        var missing = lines.Single(line => (string?)line["form"] == "missing")["parse"]!;
        Assert.Equal("failed", (string)missing["state"]!);
        Assert.False((bool)missing["complete"]!);
    }

    [Fact]
    public void WhenTheProjectHasNoBaselineTheAnswerSaysSoInsteadOfShowingNulls()
    {
        using var f = new CorpusParityFixture();
        var store = Analyses(_ => new Dictionary<string, JsonArray>(), "The project has no Baseline; capture one to read its stored analyses.");

        var answer = Ok(Run(f, Request(f, "p.fwdata", select: "form,+analyses", limit: 1), store));

        Assert.Contains("Baseline", (string?)answer["analysesNote"]);
    }

    [Fact]
    public void AnUnknownPresetIsRefusedAndNamesTheOneThereIs()
    {
        using var f = new CorpusParityFixture();

        var refusal = Run(f, Request(f, "p.fwdata", select: "form,+guid")).Refusal!;

        Assert.Contains("+analyses", refusal.Message);
    }

    [Fact]
    public void ShapeAndSyllablesUseTheProjectGraphemesOrSayTheyReadCodePoints()
    {
        using var fixture = new CorpusParityFixture();
        string Shape(JsonObject answer) => answer["rows"]!.AsArray().Single(row => row!["form"]!.GetValue<string>() == "kulishana")!["shape"]!.GetValue<string>();
        var plain = Ok(Run(fixture, Request(fixture, where: "form is kulishana", select: "form,shape,syllables")));
        Assert.Equal("CVCVCCVCV", Shape(plain));
        Assert.Contains(plain["warnings"]!.AsArray(), warning => warning!.GetValue<string>().Contains("single code points", StringComparison.Ordinal));
        var project = Ok(Run(fixture, Request(fixture, project: "project.fwdata", where: "form is kulishana", select: "form,shape,syllables"),
            WordsStore.Project with { Graphemes = _ => ["sh"] }));
        Assert.Equal("CVCVCVCV", Shape(project));
        Assert.Equal(4, project["rows"]![0]!["syllables"]!.GetValue<long>());
        Assert.Null(project["warnings"]);
    }

    [Fact]
    public void SubjectDescriptorIsTheSingleAuthorityForWordsColumnsAndEngineMapping()
    {
        var words = ReadSubjects.Words;
        Assert.Equal(words.Selectable.Select(column => column.Name), WordsAnswer.Shown.Select(column => column.Name));
        Assert.Equal(["analyses", "positions", "parse"], words.Presets.Select(column => column.Name));
        Assert.Equal(["form", "tokens", "parse.state", "readings", "change.kind", "outcome"], words.Sortable.Select(column => column.Name));

        foreach (var column in words.Columns)
        {
            if (column.Template)
            {
                Assert.False(CorpusFormsQuery.IsWhereColumn(column.EngineColumn), column.Name);
                Assert.False(CorpusFormsQuery.IsGroupColumn(column.EngineColumn), column.Name);
                continue;
            }
            Assert.Equal(column.CanFilter, CorpusFormsQuery.IsWhereColumn(column.EngineColumn));
            Assert.Equal(column.CanGroup, CorpusFormsQuery.IsGroupColumn(column.EngineColumn));
            Assert.Equal(column.Kind == SubjectColumnKind.Number, CorpusFormsQuery.IsNumeric(column.EngineColumn));
            if (TwinSet.IsColumn(column.EngineColumn))
                Assert.Equal(column.Kind == SubjectColumnKind.Number, TwinSet.IsNumeric(column.EngineColumn));
            if (BaselineSet.IsColumn(column.EngineColumn))
                Assert.Equal(column.Kind == SubjectColumnKind.Number, BaselineSet.IsNumeric(column.EngineColumn));
            if (ReadingColumns.IsColumn(column.EngineColumn) || column.Name == ReadingColumns.Realizes)
            {
                Assert.Equal(column.Kind == SubjectColumnKind.Multi, ReadingColumns.IsMulti(column.EngineColumn));
                Assert.True(ReadingColumns.Descriptors.TryGetValue(column.EngineColumn, out var descriptor),
                    $"Missing ReadingColumns.Descriptors entry for '{column.EngineColumn}'.");
                Assert.Equal(descriptor.RequiresSpans, ReadingColumns.RequiresSpans(column.EngineColumn));
            }
        }
        Assert.True(ReadingColumns.Descriptors.ContainsKey(ReadingColumns.Realizes));
        Assert.All(ReadingColumns.Descriptors.Keys.Where(key => key != ReadingColumns.Realizes),
            key => Assert.True(ReadingColumns.IsColumn(key)));
        Assert.False(ReadingColumns.IsColumn(ReadingColumns.Realizes));
        Assert.False(ReadingColumns.RequiresSpans(ReadingColumns.Stem));

        Assert.Equal(words.Columns.Where(column => column.Name.StartsWith("twin.", StringComparison.Ordinal)).Select(column => column.EngineColumn["twin.".Length..]),
            TwinSet.ColumnParts);

        Assert.NotNull(words.FindConcrete("initial:1"));
        Assert.NotNull(words.FindConcrete("final:8"));
        Assert.Null(words.FindConcrete("initial:0"));
        Assert.Null(words.FindConcrete("initial:9"));
        Assert.Null(words.FindConcrete("initial:n"));
        Assert.Null(words.FindConcrete("final:n"));
        Assert.Null(words.Find("twin.inCorpus"));
        Assert.Null(words.Find("twin0.form"));
        Assert.Null(words.Find("parse@"));
        Assert.True(words.Find("parse@en") is { Preset: true });

        var twin2InCorpus = words.FindConcrete("twin2.in-corpus");
        Assert.NotNull(twin2InCorpus);
        Assert.Equal(("twin2.inCorpus", true, true, true, false),
            (twin2InCorpus.EngineColumn, twin2InCorpus.CanSelect, twin2InCorpus.CanFilter, twin2InCorpus.CanGroup, twin2InCorpus.CanSort));
        Assert.Equal(twin2InCorpus.Name, words.FindByEngineName("twin2.inCorpus")!.Name);
        Assert.Equal(SubjectColumnKind.Number, words.FindByEngineName("twin2.readings")!.Kind);

        Assert.Equal(("vs", "parseState"), SubjectNaming.Path("vs.parse.state"));
        Assert.Equal(("twin", "inCorpus"), SubjectNaming.Path("twin.in-corpus"));
        Assert.Equal(("twin2", "parseState"), SubjectNaming.Path("twin2.parse.state"));
        Assert.Equal((null, "changeKind"), SubjectNaming.Path("change.kind"));

        Assert.Equal("twin2.inCorpus", WordsAnswer.EngineColumn("twin2.in-corpus"));
        Assert.Equal("vs.inCorpus", WordsAnswer.EngineColumn("vs.in-corpus"));
        Assert.Equal("inCorpus", WordsAnswer.EngineColumn("in-corpus"));
        Assert.Equal("twin2.inCorpus is true and twin.inCorpus is \"twin.in-corpus\"",
            WordsAnswer.EngineWhere("twin2.in-corpus is true and twin.in-corpus is \"twin.in-corpus\""));
        Assert.Equal([("twin2.inCorpus", "twin2.in-corpus"), ("vs.inCorpus", "vs.in-corpus")],
            WordsAnswer.EngineSpellings("twin2.inCorpus is true and vs.inCorpus is false"));

        using var f = new CorpusParityFixture();
        static string[] Allowed(Refusal refusal) => [.. JsonNode.Parse(refusal.Facts!["allowed"])!.AsArray().Select(item => (string)item!)];

        var badGroup = Run(f, Request(f, group: "bogus")).Refusal!;
        Assert.Equal(words.Groupable.Select(column => column.Name), Allowed(badGroup));
        Assert.False(Run(f, Request(f, group: "initial:n")).Succeeded);
        Assert.True(Run(f, Request(f, group: "initial:2")).Succeeded);

        var badSort = Run(f, Request(f) with { Sort = "shape" }).Refusal!;
        Assert.Equal(words.Sortable.Select(column => column.Name), Allowed(badSort));

        var badPreset = Run(f, Request(f, select: "form,+bogus")).Refusal!;
        Assert.Equal(words.Presets.Select(column => "+" + column.Name), Allowed(badPreset));

        var multiTwin = Ok(Run(f, Request(f, where: CorpusParityFixture.Suffix, select: "form,twin2.form,twin2.in-corpus") with { Twin = ["$1il", "$1a"] }));
        var firstTwinRow = multiTwin["rows"]!.AsArray().First()!.AsObject();
        Assert.True(firstTwinRow.ContainsKey("twin2"));
        Assert.True(firstTwinRow["twin2"]!.AsObject().ContainsKey("inCorpus"));
    }

    [Theory]
    [InlineData("readings:desc", "dupe", "nothing")]
    [InlineData("parse.state:desc", "dupe", "cappedw")]
    [InlineData("parse.state:asc", "cappedw", "tofauti")]
    public void SortingByAParseColumnWithDirectionSuffixTriggersParseReadEvenWhenNotSelected(string sort, string expectedFirst, string expectedLast)
    {
        using var f = new CorpusParityFixture();
        bool? readParse = null;
        var request = Request(f, at: "file:" + f.Grammar("now")) with { Sort = sort };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms =>
        {
            readParse = forms.ReadParse;
            return f.Forms(forms with
            {
                At = null, Vs = null, GrammarPath = QueryState.FilePathOf(forms.At), BaselineGrammarPath = QueryState.FilePathOf(forms.Vs),
            });
        });
        var answer = Ok(outcome);
        Assert.True(readParse);
        Assert.NotNull(answer["parseLimits"]);
        var forms = answer["rows"]!.AsArray().Select(row => (string)row!["form"]!).ToList();
        Assert.Equal(expectedFirst, forms[0]);
        Assert.Equal(expectedLast, forms[^1]);
    }
}

/// <summary>#998.2: the corpus words that use a morpheme come from one read, and a null allomorph's words are among them.</summary>
public sealed class WordsMorphReadTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("words-morph-read").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string Id(int n) => Guid.Parse($"00000000-0000-0000-0000-0000000000b{n}").ToString("D");

    private static readonly string Root = Id(1), Appl = Id(2), Sm = Id(3);
    private static readonly string[] Entries = Enumerable.Range(1, 3).Select(n => Guid.Parse($"00000000-0000-0000-0000-0000000000f{n}").ToString("D")).ToArray();

    private static string Line(string word, params (string Msa, string Text)[] reading)
    {
        var morphs = new JsonArray();
        var spans = new JsonArray();
        var at = 0;
        for (var item = 0; item < reading.Length; item++)
        {
            morphs.Add(new JsonObject { ["form"] = reading[item].Msa, ["msa"] = reading[item].Msa, ["inflType"] = null, ["guessedString"] = null });
            var end = at + reading[item].Text.Length;
            spans.Add(new JsonObject
            {
                ["item"] = item, ["reason"] = null, ["rule"] = null,
                ["spans"] = reading[item].Text.Length == 0
                    ? new JsonArray()
                    : new JsonArray(new JsonObject { ["offsets"] = new JsonArray(at, end), ["segments"] = new JsonArray(at, end), ["text"] = reading[item].Text }),
            });
            at = end;
        }
        return new JsonObject
        {
            ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0,
            ["capped"] = false, ["timedOut"] = false, ["invalidShape"] = false,
            ["analyses"] = new JsonArray(new JsonObject
            {
                ["morphs"] = morphs,
                ["morphSpans"] = new JsonObject { ["morphemes"] = spans, ["segmentCount"] = at + 1, ["surface"] = word, ["unattributed"] = new JsonArray() },
            }),
            ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    private sealed class Recorded(string recording) : IRealizesIndexBuilder
    {
        public string Identity { get; } = "words-morph-read".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-words-morph").FullName, "analyses.jsonl");
            File.WriteAllText(path, recording);
            return path;
        }
    }

    [Fact]
    public void MorphOfAnAffixFindsTheWordsThatUseItIncludingTheOnesWhereItsAllomorphIsNull()
    {
        var recording = string.Join("\n",
            Line("pika", (Root, "pik"), (Appl, ""), (Sm, "a")),
            Line("pikia", (Root, "pik"), (Appl, "i"), (Sm, "a")),
            Line("pia", (Root, "pi"), (Sm, "a"))) + "\n";
        File.WriteAllText(Path.Combine(_folder, "words.tsv"), "pika\t5\npikia\t4\npia\t3\n");
        var grammar = Path.Combine(_folder, "grammar.txt");
        File.WriteAllText(grammar, "grammar");
        var catalog = MorphCatalog.From(new (string, string, string, string?)[]
        {
            (Root, Entries[0], MorphKinds.Stem, "do"), (Appl, Entries[1], MorphKinds.Derivational, "APPL"), (Sm, Entries[2], MorphKinds.Inflectional, "SM"),
        });
        var request = new SubjectQueryRequest(null, "words", "file:" + grammar, $"morph(msa:{Appl})", "form,tokens", Limit: 50, In: "corpus:" + Path.Combine(_folder, "words.tsv"));

        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammar, ProjectPath = "p.fwdata" },
            TestActors.Person, null, default, new Recorded(recording), Path.Combine(_folder, "cache"), catalog: catalog));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.Equal(["pika", "pikia"], outcome.Value!["rows"]!.AsArray().Select(row => (string)row!["form"]!).Order(StringComparer.Ordinal));
    }

    private CommandOutcome<JsonObject> ParseRows(string recording, string corpusText, MorphCatalog catalog, string where, string? project = "p.fwdata", string select = "form,+parse")
    {
        File.WriteAllText(Path.Combine(_folder, "words.tsv"), corpusText);
        var grammar = Path.Combine(_folder, "grammar.txt");
        File.WriteAllText(grammar, "grammar");
        var request = new SubjectQueryRequest(project, "words", "file:" + grammar, where, select, Limit: 50, In: "corpus:" + Path.Combine(_folder, "words.tsv"));
        return WordsSubject.Run(request, null, TestActors.Person, default, forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammar, ProjectPath = project },
            TestActors.Person, null, default, new Recorded(recording), Path.Combine(_folder, "cache"), catalog: catalog));
    }

    private static MorphCatalog Catalog() => MorphCatalog.From(new (string, string, string, string?)[]
    {
        (Root, Entries[0], MorphKinds.Stem, "do"), (Appl, Entries[1], MorphKinds.Derivational, "APPL"), (Sm, Entries[2], MorphKinds.Inflectional, "SM"),
    });

    [Fact]
    public void AZeroAllomorphAndADeletedOneBothHaveNoSpansAndTheListedFormTellsThemApart()
    {
        var recording = Line("pik", (Root, "pik"), (Appl, ""), (Sm, "")) + "\n";
        var catalog = Catalog().WithListedForms(new Dictionary<string, string?> { [Root] = "pik", [Appl] = null, [Sm] = "a" });

        var outcome = ParseRows(recording, "pik\t5\n", catalog, "tokens > 0");

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        var morphs = outcome.Value!["rows"]!.AsArray().Single()!["parse"]!["readings"]![0]!["morphs"]!.AsArray();
        Assert.All(morphs.Skip(1), morph => Assert.Empty(morph!["spans"]!.AsArray()));
        Assert.Null(morphs[1]!["lexicon"]!["listedForm"]);
        Assert.Equal("a", (string)morphs[2]!["lexicon"]!["listedForm"]!);
        Assert.Equal("pik", (string)morphs[0]!["lexicon"]!["listedForm"]!);
    }

    [Fact]
    public void AWordGivenDecomposedComesBackComposedWhileItsSurfaceIsDecomposed()
    {
        var composed = "k\u00f3\U0001D11E".Normalize(System.Text.NormalizationForm.FormC);
        var recording = Line(composed.Normalize(System.Text.NormalizationForm.FormD), (Root, composed.Normalize(System.Text.NormalizationForm.FormD))) + "\n";

        var outcome = ParseRows(recording, composed.Normalize(System.Text.NormalizationForm.FormD) + "\t5\n", Catalog(), "tokens > 0");

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        var row = outcome.Value!["rows"]!.AsArray().Single()!.AsObject();
        Assert.Equal(composed, (string)row["form"]!);
        Assert.Equal(composed.Normalize(System.Text.NormalizationForm.FormD), (string)row["parse"]!["surface"]!);
        Assert.NotEqual((string)row["form"]!, (string)row["parse"]!["surface"]!);
    }

    [Fact]
    public void PlusParseAtAWritingSystemNeedsAProjectThatLoadsAndOneThatNamesAnalysisWritingSystems()
    {
        var recording = Line("pik", (Root, "pik")) + "\n";

        var noCatalog = ParseRows(recording, "pik\t5\n", null!, "tokens > 0", project: null, select: "form,+parse@en");
        Assert.False(noCatalog.Succeeded);
        Assert.Contains("--project", noCatalog.Refusal!.Message);

        var none = Assert.Throws<QueryRefusalException>(() => CorpusQueryCommand.ChooseGlossWritingSystems(["en"],
            MorphCatalog.From(Array.Empty<LexiconAnalysis>(), null)));
        Assert.Contains("names no analysis writing system", none.Refusal.Message);
        Assert.DoesNotContain("one of:", none.Refusal.Message);
        var unknown = Assert.Throws<QueryRefusalException>(() => CorpusQueryCommand.ChooseGlossWritingSystems(["zz"], Catalog()));
        Assert.Contains("one of: en", unknown.Refusal.Message);
        Assert.Equal(["en"], CorpusQueryCommand.ChooseGlossWritingSystems(null, Catalog()));
    }

    [Fact]
    public void PlusParseMarksApprovedReadingsAndLeavesUnapprovedFalse()
    {
        var approved = CorpusParityFixture.Fused;
        var allomorph = approved.Replace("a", "c");
        var recording = string.Join("\n",
            new JsonObject
            {
                ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = "tofauti", ["elapsedMs"] = 0,
                ["capped"] = false, ["timedOut"] = false, ["invalidShape"] = false,
                ["analyses"] = new JsonArray(
                    new JsonObject
                    {
                        ["morphs"] = new JsonArray(new JsonObject { ["form"] = allomorph, ["msa"] = approved, ["inflType"] = null, ["guessedString"] = null }),
                        ["morphSpans"] = new JsonObject { ["morphemes"] = new JsonArray(new JsonObject { ["item"] = 0, ["reason"] = null, ["rule"] = null, ["spans"] = new JsonArray(new JsonObject { ["offsets"] = new JsonArray(0, 7), ["segments"] = new JsonArray(0, 7), ["text"] = "tofauti" }) }), ["segmentCount"] = 8, ["surface"] = "tofauti", ["unattributed"] = new JsonArray() },
                    },
                    new JsonObject
                    {
                        ["morphs"] = new JsonArray(
                            new JsonObject { ["form"] = CorpusParityFixture.Root.Replace("a", "c"), ["msa"] = CorpusParityFixture.Root, ["inflType"] = null, ["guessedString"] = null },
                            new JsonObject { ["form"] = CorpusParityFixture.Deriv.Replace("a", "c"), ["msa"] = CorpusParityFixture.Deriv, ["inflType"] = null, ["guessedString"] = null }),
                        ["morphSpans"] = new JsonObject { ["morphemes"] = new JsonArray(
                            new JsonObject { ["item"] = 0, ["reason"] = null, ["rule"] = null, ["spans"] = new JsonArray(new JsonObject { ["offsets"] = new JsonArray(0, 6), ["segments"] = new JsonArray(0, 6), ["text"] = "tofaut" }) },
                            new JsonObject { ["item"] = 1, ["reason"] = null, ["rule"] = null, ["spans"] = new JsonArray(new JsonObject { ["offsets"] = new JsonArray(6, 7), ["segments"] = new JsonArray(6, 7), ["text"] = "i" }) }), ["segmentCount"] = 8, ["surface"] = "tofauti", ["unattributed"] = new JsonArray() },
                    }),
                ["unavailable"] = new JsonArray(),
            }.ToJsonString()) + "\n";
        var catalog = CorpusParityFixture.Catalog().WithApproved([("tofauti", [ApprovedAnalysisKey.Of([(allomorph, approved, null)])])]);

        var outcome = ParseRows(recording, "tofauti\t5\n", catalog, "tokens > 0");

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        var readings = outcome.Value!["rows"]!.AsArray().Single()!["parse"]!["readings"]!.AsArray();
        Assert.True((bool)readings.Single(reading => reading!["morphs"]!.AsArray().Count == 1)!["approved"]!);
        Assert.False((bool)readings.Single(reading => reading!["morphs"]!.AsArray().Count == 2)!["approved"]!);
    }
}

/// <summary>End-to-end <c>+parse</c> approved marking from a saved FieldWorks project file without a separate approval lookup.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class WordsParseApprovedTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("words-parse-approved").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class Recorded(string recording) : IRealizesIndexBuilder
    {
        public string Identity { get; } = "words-parse-approved".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-approved").FullName, "analyses.jsonl");
            File.WriteAllText(path, recording);
            return path;
        }
    }

    private static string ParseLine(string word, params (string Form, string Msa, string Text)[][] readings)
    {
        var analyses = new JsonArray();
        foreach (var reading in readings)
        {
            var morphs = new JsonArray();
            var spans = new JsonArray();
            var at = 0;
            for (var item = 0; item < reading.Length; item++)
            {
                morphs.Add(new JsonObject { ["form"] = reading[item].Form, ["msa"] = reading[item].Msa, ["inflType"] = null, ["guessedString"] = null });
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
            ["capped"] = false, ["timedOut"] = false, ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    [Fact]
    public void PlusParseReadsApprovalsFromTheProjectSnapshotAndExcludesDisapprovedNonHumanAndDifferentAnalyses()
    {
        string fwdata;
        string approvedForm, approvedMsa, otherForm, otherMsa, unapprovedForm, unapprovedMsa, assistantForm, assistantMsa;
        using (var cache = pristine.NewScratch())
        {
            var text = SeededProject.SeedText(cache, pristine.Seed);
            var services = cache.ServiceLocator;
            var vern = cache.DefaultVernWs;
            var anal = cache.DefaultAnalWs;
            var firstEntry = services.GetInstance<SIL.LCModel.ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            var secondEntry = services.GetInstance<SIL.LCModel.ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            approvedForm = firstEntry.LexemeFormOA.Guid.ToString("D");
            approvedMsa = firstEntry.MorphoSyntaxAnalysesOC.First().Guid.ToString("D");
            otherForm = secondEntry.LexemeFormOA.Guid.ToString("D");
            otherMsa = secondEntry.MorphoSyntaxAnalysesOC.First().Guid.ToString("D");
            unapprovedForm = otherForm;
            unapprovedMsa = otherMsa;
            assistantForm = approvedForm;
            assistantMsa = approvedMsa;

            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordformFactory = services.GetInstance<SIL.LCModel.IWfiWordformFactory>();
                var analysisFactory = services.GetInstance<SIL.LCModel.IWfiAnalysisFactory>();
                var bundleFactory = services.GetInstance<SIL.LCModel.IWfiMorphBundleFactory>();
                var agentFactory = services.GetInstance<SIL.LCModel.ICmAgentFactory>();

                var assistant = agentFactory.Create();
                cache.LangProject.AnalyzingAgentsOC.Add(assistant);
                assistant.Human = false;
                assistant.Name.set_String(anal, "Motif assistant");

                // Add a human-disapproved analysis on the analysed wordform.
                var analysed = services.GetInstance<SIL.LCModel.IWfiWordformRepository>().GetObject(text.AnalysedWordformId);
                var disapproved = analysisFactory.Create();
                analysed.AnalysesOC.Add(disapproved);
                var disapprovedBundle = bundleFactory.Create();
                disapproved.MorphBundlesOS.Add(disapprovedBundle);
                disapprovedBundle.MorphRA = secondEntry.LexemeFormOA;
                disapprovedBundle.MsaRA = secondEntry.MorphoSyntaxAnalysesOC.First();
                cache.LangProject.DefaultUserAgent.SetEvaluation(disapproved, SIL.LCModel.Opinions.disapproves);

                // Add a wordform with only a non-human-agent approval.
                var assistantWord = wordformFactory.Create(SIL.LCModel.Core.Text.TsStringUtils.MakeString("botword", vern));
                var assistantAnalysis = analysisFactory.Create();
                assistantWord.AnalysesOC.Add(assistantAnalysis);
                var assistantBundle = bundleFactory.Create();
                assistantAnalysis.MorphBundlesOS.Add(assistantBundle);
                assistantBundle.MorphRA = firstEntry.LexemeFormOA;
                assistantBundle.MsaRA = firstEntry.MorphoSyntaxAnalysesOC.First();
                assistant.SetEvaluation(assistantAnalysis, SIL.LCModel.Opinions.approves);
            });
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().SavePrivate(cache);
            fwdata = cache.ProjectId.Path;
        }

        var word = SeededProject.AnalysedWordForm;
        var recording = string.Join("\n",
            ParseLine(word,
                [(approvedForm, approvedMsa, "a"), (otherForm, otherMsa, "b")],
                [(unapprovedForm, unapprovedMsa, word)],
                [(approvedForm, otherMsa, word)]),
            ParseLine("botword", [(assistantForm, assistantMsa, "botword")]),
            ParseLine(SeededProject.UnanalysedWordForm, [(approvedForm, approvedMsa, SeededProject.UnanalysedWordForm)])) + "\n";
        var corpus = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(corpus, $"{word}\t10\nbotword\t5\n{SeededProject.UnanalysedWordForm}\t2\n");
        var request = new SubjectQueryRequest(fwdata, "words", "file:" + fwdata, "tokens > 0", "form,+parse", Limit: 50, In: "corpus:" + corpus);

        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => CorpusQueryCommand.Forms(
            forms with { At = null, GrammarPath = QueryState.FilePathOf(forms.At) },
            TestActors.Person, null, default, new Recorded(recording), Path.Combine(_folder, "cache")));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        var rows = outcome.Value!["rows"]!.AsArray();
        var analysedReadings = rows.Single(row => (string?)row!["form"] == word)!["parse"]!["readings"]!.AsArray();
        Assert.Equal(3, analysedReadings.Count);
        Assert.True((bool)analysedReadings[0]!["approved"]!);
        Assert.False((bool)analysedReadings[1]!["approved"]!);
        Assert.False((bool)analysedReadings[2]!["approved"]!);

        var botReadings = rows.Single(row => (string?)row!["form"] == "botword")!["parse"]!["readings"]!.AsArray();
        Assert.False((bool)botReadings.Single()!["approved"]!);

        var unanalysedReadings = rows.Single(row => (string?)row!["form"] == SeededProject.UnanalysedWordForm)!["parse"]!["readings"]!.AsArray();
        Assert.False((bool)unanalysedReadings.Single()!["approved"]!);

        // Folded case and --out jsonl carry the same approved mark.
        var jsonlPath = Path.Combine(_folder, "approved.jsonl");
        var foldedRequest = request with { FoldCase = true, Where = $"form is {word.ToLowerInvariant()}" };
        var jsonlOutcome = WordsSubject.Run(foldedRequest, new SubjectOut(jsonlPath, "jsonl", true), TestActors.Person, default, forms => CorpusQueryCommand.Forms(
            forms with { At = null, GrammarPath = QueryState.FilePathOf(forms.At) },
            TestActors.Person, null, default, new Recorded(recording), Path.Combine(_folder, "cache-folded")));
        Assert.True(jsonlOutcome.Succeeded, jsonlOutcome.Refusal?.Code + ": " + jsonlOutcome.Refusal?.Message);
        var jsonlRows = File.ReadAllLines(jsonlPath).Skip(1).Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
        var foldedReadings = Assert.Single(jsonlRows)["parse"]!["readings"]!.AsArray();
        Assert.True((bool)foldedReadings[0]!["approved"]!);
        Assert.False((bool)foldedReadings[1]!["approved"]!);
        Assert.False((bool)foldedReadings[2]!["approved"]!);
    }

    [Fact]
    public void PlusParseInAProjectWithNoApprovedAnalysesEmitsApprovedFalseForEveryReading()
    {
        string fwdata;
        string formId, msaId;
        using (var cache = pristine.NewScratch())
        {
            var entry = cache.ServiceLocator.GetInstance<SIL.LCModel.ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            formId = entry.LexemeFormOA.Guid.ToString("D");
            msaId = entry.MorphoSyntaxAnalysesOC.First().Guid.ToString("D");
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().SavePrivate(cache);
            fwdata = cache.ProjectId.Path;
        }
        var recording = ParseLine("plainword", [(formId, msaId, "plainword")]) + "\n";
        var corpus = Path.Combine(_folder, "plain.tsv");
        File.WriteAllText(corpus, "plainword\t3\n");
        var request = new SubjectQueryRequest(fwdata, "words", "file:" + fwdata, "tokens > 0", "form,+parse", Limit: 50, In: "corpus:" + corpus);

        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => CorpusQueryCommand.Forms(
            forms with { At = null, GrammarPath = QueryState.FilePathOf(forms.At) },
            TestActors.Person, null, default, new Recorded(recording), Path.Combine(_folder, "cache2")));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        var reading = Assert.Single(outcome.Value!["rows"]!.AsArray().Single()!["parse"]!["readings"]!.AsArray())!;
        Assert.False((bool)reading["approved"]!);
    }
}
