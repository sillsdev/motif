using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The kept uses of <c>query corpus forms</c> run through the old engine and through <c>query words</c>, and the answers are compared by field.</summary>
public sealed class CorpusFormsSwitchTests
{
    private static string Now(CorpusParityFixture f) => "file:" + f.Grammar("now");

    private static string Base(CorpusParityFixture f) => "file:" + f.Grammar("base");

    private static SubjectQueryRequest Words(CorpusParityFixture f, string? at = null, string? where = null, string? group = null, string? vs = null,
        string? out_ = null, string? format = null, bool force = false, string? select = null, string? sample = null) =>
        new(null, "words", at, where, select, group, null, 0, null, 20, null, out_, format, force, false, "corpus:" + f.Corpus(), vs, null, false, sample);

    // The new engine call, with a state read from a file as the parity fixture does.
    private static Func<CorpusFormsRequest, SIL.Motif.Contract.Commands.CommandOutcome<CorpusFormsResponse>> Engine(CorpusParityFixture f) => request =>
        f.Forms(request with { At = null, Vs = null, GrammarPath = QueryState.FilePathOf(request.At), BaselineGrammarPath = QueryState.FilePathOf(request.Vs) });

    // A row of the old output named as the new one is: the keys the table lists as renamed.
    private static JsonObject Renamed(JsonObject old)
    {
        var row = new JsonObject();
        foreach (var (key, value) in old)
        {
            if (key == "signature") continue;
            else if (key == "vs" && value is JsonObject vs)
            {
                row["changeKind"] = vs["changeKind"]?.DeepClone();
                row["vs"] = new JsonObject { ["parseState"] = vs["parseState"]?.DeepClone(), ["readings"] = vs["readings"]?.DeepClone() };
            }
            else row[key] = value?.DeepClone();
        }
        return row;
    }

    private static List<JsonObject> Lines(string path) =>
        [.. File.ReadAllLines(path).Where(line => line.Length > 0).Select(line => JsonNode.Parse(line)!.AsObject())];

    [Fact]
    public void OutJsonlAtAProposalVsBaselineWritesTheSameRowsUnderTheRenamedKeys()
    {
        using var fixture = new CorpusParityFixture();
        var oldPath = Path.Combine(fixture.Folder, "old.jsonl");
        var newPath = Path.Combine(fixture.Folder, "new.jsonl");
        var old = fixture.Forms(new CorpusFormsRequest(fixture.Corpus(), "tokens > 0", At: Now(fixture), Vs: Base(fixture), Out: oldPath) with
        {
            At = null, Vs = null, GrammarPath = fixture.Grammar("now"), BaselineGrammarPath = fixture.Grammar("base"),
        });
        Assert.True(old.Succeeded, old.Refusal?.Message);
        var request = Words(fixture, Now(fixture), "tokens > 0", vs: Base(fixture), out_: newPath, format: "jsonl");
        var outcome = WordsSubject.Run(request, new SubjectOut(newPath, "jsonl", false), default, Engine(fixture));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var before = Lines(oldPath);
        var after = Lines(newPath);
        Assert.Equal(before.Count, after.Count);
        for (var i = 0; i < before.Count; i++)
            Assert.Equal(Renamed(before[i]).ToJsonString(), after[i].ToJsonString());
    }

    // The old engine over the fixture's files, then the same call as the words subject reads it.
    private static (JsonObject Old, JsonObject New) Both(CorpusParityFixture f, CorpusFormsRequest old, SubjectQueryRequest request)
    {
        var before = f.Forms(old with { CorpusPath = f.Corpus() });
        Assert.True(before.Succeeded, before.Refusal?.Message);
        var after = WordsSubject.Run(request, null, default, Engine(f));
        Assert.True(after.Succeeded, after.Refusal?.Message);
        return (SIL.Motif.Contract.Responses.ProjectionJson.ToNode(before.Value!)!.AsObject(), after.Value!);
    }

    private static CorpusFormsRequest OldAt(CorpusParityFixture f, string? where = null, string? group = null, bool vs = false, string? sum = null) =>
        new(null, where, GroupBy: group, Sum: sum, GrammarPath: f.Grammar("now"), BaselineGrammarPath: vs ? f.Grammar("base") : null);

    [Theory]
    [InlineData("parse.state", "parseState", false)]
    [InlineData("readings", "readings", false)]
    [InlineData("parse.state,readings", "parseState,readings", false)]
    [InlineData("change.kind", "changeKind", true)]
    public void GroupByWithSumTokensIsGroupWithTheSameTypesAndTokensAndTotals(string group, string keys, bool vs)
    {
        using var fixture = new CorpusParityFixture();
        var (old, now) = Both(fixture, OldAt(fixture, group: group, vs: vs, sum: "tokens"), Words(fixture, Now(fixture), group: group, vs: vs ? Base(fixture) : null));
        var oldGroups = old["groups"]!["groups"]!.AsArray();
        var newGroups = now["groups"]!.AsArray();
        Assert.Equal(oldGroups.Count, newGroups.Count);
        for (var i = 0; i < oldGroups.Count; i++)
        {
            Assert.Equal(oldGroups[i]!["types"]!.ToJsonString(), newGroups[i]!["types"]!.ToJsonString());
            Assert.Equal(oldGroups[i]!["tokens"]!.ToJsonString(), newGroups[i]!["tokens"]!.ToJsonString());
            Assert.Equal(keys.Split(',').Length, oldGroups[i]!["values"]!.AsArray().Count);
        }
        Assert.Equal(old["totals"]!.ToJsonString(), now["totals"]!.ToJsonString());
        Assert.Equal(old["matched"]!.ToJsonString(), now["total"]!.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteWordsIsOutWithFormatWordsAndSelectFormWithOrWithoutTokens(bool counts)
    {
        using var fixture = new CorpusParityFixture();
        var oldPath = Path.Combine(fixture.Folder, "old.txt");
        var newPath = Path.Combine(fixture.Folder, "new.txt");
        var old = fixture.Forms(OldAt(fixture, "tokens > 5") with { CorpusPath = fixture.Corpus(), WriteWords = oldPath, WithCounts = counts });
        Assert.True(old.Succeeded, old.Refusal?.Message);
        var request = Words(fixture, Now(fixture), "tokens > 5", out_: newPath, format: "words", select: counts ? "form,tokens" : "form");
        Assert.True(WordsSubject.Run(request, new SubjectOut(newPath, "words", false), default, Engine(fixture)).Succeeded);
        Assert.Equal(File.ReadAllBytes(oldPath), File.ReadAllBytes(newPath));
    }

    [Fact]
    public void SampleWithSeedIsSampleWithNColonSeedAndKeepsTheSameWords()
    {
        using var fixture = new CorpusParityFixture();
        var oldPath = Path.Combine(fixture.Folder, "old.txt");
        var newPath = Path.Combine(fixture.Folder, "new.txt");
        var old = fixture.Forms(OldAt(fixture, "tokens > 2") with { CorpusPath = fixture.Corpus(), Sample = 4, Seed = 7, WriteWords = oldPath, WithCounts = true });
        Assert.True(old.Succeeded, old.Refusal?.Message);
        var request = Words(fixture, Now(fixture), "tokens > 2", out_: newPath, format: "words", select: "form,tokens", sample: "4:7");
        Assert.True(WordsSubject.Run(request, new SubjectOut(newPath, "words", false), default, Engine(fixture)).Succeeded);
        Assert.Equal(File.ReadAllBytes(oldPath), File.ReadAllBytes(newPath));
    }

    [Fact]
    public void ApprovedIsVsApprovedAndCarriesTheSameTotals()
    {
        using var fixture = new CorpusParityFixture();
        var old = fixture.Forms(OldAt(fixture) with { CorpusPath = fixture.Corpus(), Approved = fixture.Approved(), ProjectPath = "p.fwdata" });
        Assert.True(old.Succeeded, old.Refusal?.Message);
        var request = Words(fixture, Now(fixture), vs: "approved:" + fixture.Approved());
        var outcome = WordsSubject.Run(request, null, default, f => fixture.Forms(f with { At = null, Vs = null, GrammarPath = fixture.Grammar("now"), Approved = f.Vs![9..], ProjectPath = "p.fwdata" }));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var before = SIL.Motif.Contract.Responses.ProjectionJson.ToNode(old.Value!)!["approved"]!["totals"]!.ToJsonString();
        Assert.Equal(before, outcome.Value!["approved"]!["totals"]!.ToJsonString());
    }

    [Fact]
    public void TheCorpusListOfSeveralFilesReadsAsOneUnderIn()
    {
        using var fixture = new CorpusParityFixture();
        var second = Path.Combine(fixture.Folder, "more.tsv");
        File.WriteAllText(second, "extra\t3\n");
        var list = fixture.Corpus() + "," + second;
        var old = fixture.Forms(OldAt(fixture, "tokens > 0") with { CorpusPath = list });
        var now = WordsSubject.Run(Words(fixture, Now(fixture), "tokens > 0") with { In = "corpus:" + list }, null, default, Engine(fixture));
        Assert.True(old.Succeeded && now.Succeeded, old.Refusal?.Message + now.Refusal?.Message);
        Assert.Equal(old.Value!.Matched, now.Value!["total"]!.GetValue<int>());
        Assert.Contains("extra", now.Value["rows"]!.AsArray().Select(row => row!["form"]!.GetValue<string>()));
    }

    [Fact]
    public void CursorPagesAnUnsortedReadLikeTheOldOneAndNoRowIsSilentlyLeftOut()
    {
        using var fixture = new CorpusParityFixture();
        var old = fixture.Forms(new CorpusFormsRequest(fixture.Corpus(), "tokens > 5", Limit: 100));
        var forms = new List<string>();
        var request = Words(fixture, where: "tokens > 5") with { Limit = 3 };
        for (var page = 0; page < 5; page++)
        {
            var outcome = WordsSubject.Run(request, null, default, Engine(fixture));
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Equal(old.Value!.Matched, outcome.Value!["total"]!.GetValue<int>());
            forms.AddRange(outcome.Value["rows"]!.AsArray().Select(row => row!["form"]!.GetValue<string>()));
            if (outcome.Value["nextCursor"] is not { } next) break;
            request = request with { Cursor = next.GetValue<string>() };
        }
        Assert.Equal(old.Value!.Rows.Select(row => row.Form), forms);
    }

    private static IEnumerable<JsonObject> GroupsOf(JsonObject answer) => answer["groups"]!.AsArray().Select(group => group!.AsObject());

    [Fact]
    public void GroupByCauseIsGroupCauseAndCauseDetailWithTheSameWordsAndTokensPerCause()
    {
        using var fixture = new CorpusParityFixture();
        var old = fixture.Forms(OldAt(fixture, group: "cause") with { CorpusPath = fixture.Corpus(), ProjectPath = "p.fwdata" });
        Assert.True(old.Succeeded, old.Refusal?.Message);
        var now = WordsSubject.Run(Words(fixture, Now(fixture), "readings > 1", group: "cause,cause.detail"), null, default, Engine(fixture));
        Assert.True(now.Succeeded, now.Refusal?.Message);
        var before = old.Value!.Causes!.Groups.ToDictionary(group => group.Cause + "/" + group.Detail, group => (group.Words, group.Tokens));
        var after = GroupsOf(now.Value!).ToDictionary(group => group["cause"]!.GetValue<string>() + "/" + group["causeDetail"]?.GetValue<string>(),
            group => (group["types"]!.GetValue<int>(), group["tokens"]!.GetValue<long>()));
        Assert.NotEmpty(before);
        Assert.Equal(before.OrderBy(pair => pair.Key), after.OrderBy(pair => pair.Key));
        // The groups come in the order the old list did.
        Assert.Equal(old.Value.Causes.Groups.Select(group => group.Cause + "/" + group.Detail), GroupsOf(now.Value!).Select(group => group["cause"]!.GetValue<string>() + "/" + group["causeDetail"]?.GetValue<string>()));
        Assert.Equal(old.Value.Causes.Words, now.Value!["total"]!.GetValue<int>());
    }

    [Fact]
    public void CauseIsASelectAndWhereColumnWithTheValueTheOldGroupGave()
    {
        using var fixture = new CorpusParityFixture();
        var old = fixture.Forms(OldAt(fixture, group: "cause") with { CorpusPath = fixture.Corpus(), ProjectPath = "p.fwdata" });
        var now = WordsSubject.Run(Words(fixture, Now(fixture), "readings > 1", select: "form,cause"), null, default, Engine(fixture));
        Assert.True(old.Succeeded && now.Succeeded, old.Refusal?.Message + now.Refusal?.Message);
        var rows = now.Value!["rows"]!.AsArray().Select(row => row!.AsObject()).ToList();
        foreach (var group in old.Value!.Causes!.Groups)
            Assert.Equal(group.Words, rows.Count(row => row["cause"]!.GetValue<string>() == group.Cause));
        Assert.Contains(old.Value.Causes.Groups, group => group.Example.Word == "tofauti");
        Assert.Equal(old.Value.Causes.Groups.First(group => group.Example.Word == "tofauti").Cause, rows.Single(row => row["form"]!.GetValue<string>() == "tofauti")["cause"]!.GetValue<string>());
        var filtered = WordsSubject.Run(Words(fixture, Now(fixture), "cause = same-morphs-reordered"), null, default, Engine(fixture));
        Assert.True(filtered.Succeeded, filtered.Refusal?.Message);
        Assert.Equal(old.Value.Causes.Groups.Single(group => group.Cause == "same-morphs-reordered").Words, filtered.Value!["total"]!.GetValue<int>());
    }

    [Fact]
    public void CauseNeedsTheGrammarAndTheProjectLikeTheOldGroup()
    {
        using var fixture = new CorpusParityFixture();
        var noState = WordsSubject.Run(Words(fixture, null, "readings > 1", group: "cause"), null, default, Engine(fixture));
        Assert.False(noState.Succeeded);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.QueryReadingsNeedsGrammar, noState.Refusal!.Code);
    }

    private static Dictionary<string, (long Types, long Tokens)> OldSequences(CorpusFormsResponse response) =>
        response.MorphSeqs!.Sequences.ToDictionary(item => string.Join(" + ", item.Seq), item => ((long)item.Types, item.Tokens));

    [Fact]
    public void CountByMorphSeqIsGroupMorphSeqWithTheSameTypesAndTokensPerSequence()
    {
        using var fixture = new CorpusParityFixture();
        var old = fixture.Forms(OldAt(fixture, "readings > 0") with { CorpusPath = fixture.Corpus(), CountBy = "morph-seq", ProjectPath = "p.fwdata", Limit = 3000 });
        Assert.True(old.Succeeded, old.Refusal?.Message);
        var now = WordsSubject.Run(Words(fixture, Now(fixture), "readings > 0", group: "morph-seq") with { Limit = 200 }, null, default, Engine(fixture));
        Assert.True(now.Succeeded, now.Refusal?.Message);
        var before = OldSequences(old.Value!);
        var after = GroupsOf(now.Value!).ToDictionary(group => group["morphSeq"]!.GetValue<string>(), group => ((long)group["types"]!.GetValue<int>(), group["tokens"]!.GetValue<long>()));
        Assert.Equal(14, before.Count);
        Assert.Equal(before.OrderBy(pair => pair.Key), after.OrderBy(pair => pair.Key));
        // The groups come in the order the old list did.
        Assert.Equal(old.Value!.MorphSeqs!.Sequences.Select(item => string.Join(" + ", item.Seq)), GroupsOf(now.Value!).Select(group => group["morphSeq"]!.GetValue<string>()));
        // A word with two sequences is in both groups, as the old count had it.
        Assert.True(after.Values.Sum(group => group.Item1) > now.Value!["total"]!.GetValue<int>());
    }

    [Fact]
    public void MorphSeqGroupsPageWithTheCursorInTheSameOrderAsOnePage()
    {
        using var fixture = new CorpusParityFixture();
        var whole = WordsSubject.Run(Words(fixture, Now(fixture), "readings > 0", group: "morph-seq") with { Limit = 200 }, null, default, Engine(fixture));
        Assert.True(whole.Succeeded, whole.Refusal?.Message);
        var request = Words(fixture, Now(fixture), "readings > 0", group: "morph-seq") with { Limit = 5 };
        var keys = new List<string>();
        for (var page = 0; page < 10; page++)
        {
            var answer = WordsSubject.Run(request, null, default, Engine(fixture));
            Assert.True(answer.Succeeded, answer.Refusal?.Message);
            keys.AddRange(GroupsOf(answer.Value!).Select(group => group["morphSeq"]!.GetValue<string>()));
            if (answer.Value!["nextCursor"] is not { } next) break;
            request = request with { Cursor = next.GetValue<string>() };
        }
        Assert.Equal(GroupsOf(whole.Value!).Select(group => group["morphSeq"]!.GetValue<string>()), keys);
    }

    [Fact]
    public void MorphSeqIsASelectAndWhereColumnWhoseValuesAreTheOldSequences()
    {
        using var fixture = new CorpusParityFixture();
        var old = fixture.Forms(OldAt(fixture, "readings > 0") with { CorpusPath = fixture.Corpus(), CountBy = "morph-seq", ProjectPath = "p.fwdata", Limit = 3000 });
        Assert.True(old.Succeeded, old.Refusal?.Message);
        var rows = WordsSubject.Run(Words(fixture, Now(fixture), "readings > 0", select: "form,morph-seq") with { Limit = 200 }, null, default, Engine(fixture));
        Assert.True(rows.Succeeded, rows.Refusal?.Message);
        var perWord = rows.Value!["rows"]!.AsArray().ToDictionary(row => row!["form"]!.GetValue<string>(), row => row!["morphSeq"]!.AsArray().Select(item => item!.GetValue<string>()).ToList());
        foreach (var sequence in old.Value!.MorphSeqs!.Sequences)
        {
            var key = string.Join(" + ", sequence.Seq);
            Assert.Equal(sequence.Types, perWord.Count(pair => pair.Value.Contains(key)));
            var filtered = WordsSubject.Run(Words(fixture, Now(fixture), "morph-seq = \"" + key + "\""), null, default, Engine(fixture));
            Assert.True(filtered.Succeeded, filtered.Refusal?.Message);
            Assert.Equal(sequence.Types, filtered.Value!["total"]!.GetValue<int>());
        }
    }

    [Fact]
    public void ByMorphIsGroupRealizesWithTheSameTypesAndTokensPerMorphemeIncludingTheOnesNoWordCarries()
    {
        using var fixture = new CorpusParityFixture();
        var where = "realizes(" + CorpusParityFixture.Sm + ", attested)";
        var old = fixture.Forms(OldAt(fixture, where) with { CorpusPath = fixture.Corpus(), ByMorph = true });
        Assert.True(old.Succeeded, old.Refusal?.Message);
        var now = WordsSubject.Run(Words(fixture, Now(fixture), where, group: "realizes"), null, default, Engine(fixture));
        Assert.True(now.Succeeded, now.Refusal?.Message);
        var before = old.Value!.ByMorph!.Select(group => (group.Morpheme, (long)group.Types, group.Tokens)).ToList();
        var after = GroupsOf(now.Value!).Select(group => (group["realizes"]!.GetValue<string>(), (long)group["types"]!.GetValue<int>(), group["tokens"]!.GetValue<long>())).ToList();
        Assert.NotEmpty(before);
        Assert.Equal(before, after);
    }

    [Fact]
    public void GroupRealizesRefusesAQueryWithNoRealizes()
    {
        using var fixture = new CorpusParityFixture();
        var now = WordsSubject.Run(Words(fixture, Now(fixture), "tokens > 0", group: "realizes"), null, default, Engine(fixture));
        Assert.False(now.Succeeded);
    }

    // The where texts the corpus-forms rewriter leaves in lane scripts, with shell variables given values.
    public static TheoryData<string> RewrittenWheres() => new()
    {
        "change.kind = gained", "change.kind = lost", "change.kind = more-readings", "change.kind = same", "not change.kind = same", "change.kind not same",
        "change.kind = gained or change.kind = lost",
        "change.kind = lost or change.kind = gained or change.kind = more-readings or change.kind = fewer-readings or change.kind = readings-changed",
        "tokens >= 0", "tokens > 0", "tokens > 100000", "readings > -1", "readings > 0", "readings < 1", "parse.state = none", "parse.state = none and tokens > 99",
        "form ~ \".*\"", "form ~ \"^\u0B85\u0BB5\u0BC8\"", "form ~ \".*\u0BC1\u0BB5\u0BC7.*\"", "form ~ \"vuohta$\"", "form ~ \"^\u00E1lgo\u00E1lbmot\"",
        "form matches \"(a|b).{3,}\" and parse.state is parsed", "form ~ \"^abc.*\"",
        "base.readings > 0 and (morph(ADV.AS) or morph(FOR) or morph(SANDHI))", "vs.readings > 0 and (morph(ADV.AS) or morph(FOR) or morph(SANDHI))",
        "morph(VOC)", "morph(entry:AaIM8IbrukkEEuVROmcOpw)", "morph(msa:AaIM8IbrukkEEuVROmcOpw)",
        "readings < 99 and (form = \"chanzo\" or form = \"kiapo\" or form = \"kianzio\")",
        "parse.state = none and form ~ \"x\" and twin.parse.state = parsed",
    };

    [Theory]
    [MemberData(nameof(RewrittenWheres))]
    public void EveryWhereTheRewriterWritesParsesAndFiltersLikeTheOldExpression(string where)
    {
        using var fixture = new CorpusParityFixture();
        var old = fixture.Forms(OldAt(fixture, where, vs: true) with { CorpusPath = fixture.Corpus() });
        var now = WordsSubject.Run(Words(fixture, Now(fixture), where, vs: Base(fixture)), null, default, Engine(fixture));
        Assert.True(old.Succeeded == now.Succeeded, $"old ({old.Succeeded}): {old.Refusal?.Message} | new ({now.Succeeded}): {now.Refusal?.Message}");
        if (now.Succeeded) Assert.Equal(old.Value!.Matched, now.Value!["total"]!.GetValue<int>());
        else Assert.Equal(old.Refusal!.Code, now.Refusal!.Code);
    }

    [Fact]
    public void ChangeKindNotSameFiltersLikeNotChangeKindEqualsSame()
    {
        using var fixture = new CorpusParityFixture();
        var notSame = WordsSubject.Run(Words(fixture, Now(fixture), "change.kind not same", vs: Base(fixture)), null, default, Engine(fixture));
        var negated = WordsSubject.Run(Words(fixture, Now(fixture), "not change.kind = same", vs: Base(fixture)), null, default, Engine(fixture));
        var same = WordsSubject.Run(Words(fixture, Now(fixture), "change.kind = same", vs: Base(fixture)), null, default, Engine(fixture));
        Assert.True(notSame.Succeeded && negated.Succeeded && same.Succeeded);
        Assert.Equal(negated.Value!["total"]!.GetValue<int>(), notSame.Value!["total"]!.GetValue<int>());
        var all = WordsSubject.Run(Words(fixture, Now(fixture), "tokens >= 0", vs: Base(fixture)), null, default, Engine(fixture));
        Assert.Equal(all.Value!["total"]!.GetValue<int>(), notSame.Value["total"]!.GetValue<int>() + same.Value!["total"]!.GetValue<int>());
        Assert.NotEqual(0, same.Value["total"]!.GetValue<int>() * notSame.Value["total"]!.GetValue<int>());
    }
}
