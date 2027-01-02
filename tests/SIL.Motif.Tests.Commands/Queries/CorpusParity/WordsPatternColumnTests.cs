using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Gdr;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary>The words subject's pattern column: which approved ambiguity pattern covers a word, by the one matcher.</summary>
public sealed class WordsPatternColumnTests
{
    private static readonly Guid Root = Guid.Parse(CorpusParityFixture.Root), Sm = Guid.Parse(CorpusParityFixture.Sm), Om = Guid.Parse(CorpusParityFixture.Om),
        Deriv = Guid.Parse(CorpusParityFixture.Deriv);

    private static GdrPattern Pattern(int n, string state = GdrPattern.Ok, Guid? pos = null, string cls = "agent", params Guid[][] forms) =>
        new(Guid.Parse($"00000000-0000-0000-0000-{0x900 + n:x12}"), Guid.Empty, GuidePatternBlock.NamePrefix + n,
            new GuidePatternBlock("someone", cls, DateTimeOffset.UnixEpoch, pos, null, null, "c1:0000000000000000", "c1:0000000000000000", [],
                state == GdrPattern.Retired ? new GuidePatternRetirement("someone", DateTimeOffset.UnixEpoch) : null),
            [.. forms.Select((form, at) => new GdrPatternForm(Guid.NewGuid(), "f" + at, form, null, []))], state, []);

    private static string IdOf(GdrPattern pattern) => CanonicalId.FromGuid(pattern.Id).Value;

    private static WordsStore Store(IReadOnlyList<GdrPattern> patterns, IReadOnlyDictionary<Guid, HashSet<Guid>>? carried = null, string? opinion = null) =>
        new(_ => CommandOutcome<IReadOnlyDictionary<string, string>>.Success(new Dictionary<string, string>()),
            (_, forms, _) => CommandOutcome<WordsStoredAnalyses>.Success(new(forms.Where(form => opinion is not null && form == "pendwa")
                .ToDictionary(form => form, _ => new JsonArray(new JsonObject { ["opinion"] = opinion }), StringComparer.Ordinal), null)))
        {
            // The index is read only for a guide filter, which these queries do not use.
            Guides = (_, _, _) => CommandOutcome<WordsGuides>.Success(new WordsGuides(null!, new Dictionary<string, IReadOnlyList<GuideRef>>(), GuidePatternMatcher.Of(patterns, carried))),
        };

    private static JsonObject Read(CorpusParityFixture f, WordsStore store, string select = "form,pattern", string? where = null, string? at = null, string? project = "p.fwdata", string? sort = null)
    {
        var outcome = Run(f, store, select, where, at, project, sort);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static CommandOutcome<JsonObject> Run(CorpusParityFixture f, WordsStore store, string select = "form,pattern", string? where = null, string? at = null,
        string? project = "p.fwdata", string? sort = null) =>
        WordsSubject.Run(new SubjectQueryRequest(project, "words", At: at ?? "file:" + f.Grammar("now"), Where: where, Select: select, Sort: sort, Limit: 50, In: "corpus:" + f.Corpus()),
            null, TestActors.Person, default, request => f.Forms(request with { At = null, GrammarPath = QueryState.FilePathOf(request.At), ProjectPath = "p.fwdata" }), store);

    private static Dictionary<string, string[]> Covered(JsonObject answer) =>
        answer["rows"]!.AsArray().ToDictionary(row => row!["form"]!.ToString(), row => row!["pattern"]!.AsArray().Select(id => id!.ToString()).ToArray());

    [Fact]
    public void AWordIsCoveredWhenItsAlternativesAreExactlyThePatternsFormsInOrder()
    {
        using var f = new CorpusParityFixture();
        var plain = Pattern(1, forms: [[Sm], [Om]]);
        var ordered = Pattern(2, forms: [[Sm, Om], [Om, Sm]]);
        var wrongOrder = Pattern(3, forms: [[Sm, Om], [Sm, Om]]);
        var third = Pattern(4, forms: [[Sm], [Om], [Deriv]]);
        var covered = Covered(Read(f, Store([plain, ordered, wrongOrder, third]), where: "readings > 1"));
        Assert.Equal([IdOf(plain)], covered["pendwa"]);
        Assert.Equal([IdOf(ordered)], covered["kulishana"]);
        Assert.Empty(covered["tofauti"]);
        Assert.Empty(covered["dupe"]);
    }

    [Fact]
    public void OnlyAPatternThatReadsOkCountsWhateverItsClass()
    {
        using var f = new CorpusParityFixture();
        var byAgent = Pattern(1, cls: "agent", forms: [[Sm], [Om]]);
        var byPerson = Pattern(2, cls: "person", forms: [[Sm, Om], [Om, Sm]]);
        Assert.Equal([IdOf(byAgent)], Covered(Read(f, Store([byAgent, byPerson with { State = GdrPattern.Retired }]), where: "readings > 1"))["pendwa"]);
        Assert.Equal([IdOf(byPerson)], Covered(Read(f, Store([byAgent with { State = GdrPattern.DanglingState }, byPerson]), where: "readings > 1"))["kulishana"]);
        Assert.Empty(Covered(Read(f, Store([byAgent with { State = GdrPattern.Unreadable }, byPerson with { State = GdrPattern.Retired }]), where: "readings > 1"))["pendwa"]);
    }

    [Fact]
    public void ANarrowedPatternCoversOnlyAWordWhoseEveryReadingCarriesTheNarrowingObject()
    {
        using var f = new CorpusParityFixture();
        var noun = Guid.NewGuid();
        var narrowed = Pattern(1, pos: noun, forms: [[Sm], [Om]]);
        var carriedByRoot = new Dictionary<Guid, HashSet<Guid>> { [noun] = [Root] };
        Assert.Equal([IdOf(narrowed)], Covered(Read(f, Store([narrowed], carriedByRoot), where: "readings > 1"))["pendwa"]);
        Assert.Empty(Covered(Read(f, Store([narrowed], new Dictionary<Guid, HashSet<Guid>> { [noun] = [Deriv] }), where: "readings > 1"))["pendwa"]);
        Assert.Empty(Covered(Read(f, Store([narrowed]), where: "readings > 1"))["pendwa"]);
    }

    [Fact]
    public void ThePatternColumnIsRefusedWhereItCannotBeRead()
    {
        using var f = new CorpusParityFixture();
        var store = Store([Pattern(1, forms: [[Sm], [Om]])]);
        Assert.Equal("project", Run(f, store, project: null).Refusal!.Facts["argument"]);
        foreach (var (where, sort) in new (string?, string?)[] { ("pattern exists", null), (null, "pattern") })
        {
            var refused = Run(f, store, where: where, sort: sort).Refusal!;
            Assert.Contains("column of rows", refused.Message);
        }
    }

    [Fact]
    public void ThePatternCellIsBoundedByTheIdsOfThePatternsThatCoverTheWord()
    {
        using var f = new CorpusParityFixture();
        var twins = new[] { Pattern(1, forms: [[Sm], [Om]]), Pattern(2, forms: [[Sm], [Om]]) };
        var answer = Read(f, Store(twins), where: "readings > 1");
        Assert.Equal(2, Covered(answer)["pendwa"].Length);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(answer.ToJsonString()) < 8192);
    }

    private static SIL.Motif.Contract.Query.Readings.WordReading Reading(params (string Msa, bool Stem, int Start, int End)[] morphs) =>
        new([.. morphs.Select(morph => new SIL.Motif.Contract.Query.Readings.ReadingMorph(morph.Msa, morph.Msa, "", new SIL.Motif.Contract.Query.Readings.MorphPlace.Placed([new SIL.Motif.Contract.Query.Readings.MorphSpan(morph.Start, morph.End)]), null, morph.Stem ? "e-" + morph.Msa : null,
            (morph.Stem ? SIL.Motif.Contract.Query.Readings.MorphKinds.Stem : "affix")))]);

    [Fact]
    public void ASharedStemAfterAPrefixOfOneReadingCoversTheSameWordWhateverTheSpans()
    {
        var stem = Guid.NewGuid().ToString();
        var prefix = Guid.NewGuid();
        var suffix = Guid.NewGuid();
        var matcher = GuidePatternMatcher.Of([Pattern(1, forms: [[prefix], [suffix]])]);
        // The stem sits at different spans in the two readings, as real and as index spans.
        var real = new[] { Reading((prefix.ToString(), false, 0, 2), (stem, true, 2, 5)), Reading((stem, true, 0, 3), (suffix.ToString(), false, 3, 5)) };
        var byIndex = new[] { Reading((prefix.ToString(), false, 0, 1), (stem, true, 1, 2)), Reading((stem, true, 0, 1), (suffix.ToString(), false, 1, 2)) };
        Assert.Single(matcher.Cover(real));
        Assert.Single(matcher.Cover(byIndex));
    }

    [Fact]
    public void ThePatternCellNamesThreePatternsAndCountsTheRest()
    {
        var ids = Enumerable.Range(1, 5).Select(n => "p" + n).ToList();
        Assert.Equal(["p1", "p2", "p3"], GuidePatternRules.Cell(ids.Take(3).ToList()));
        Assert.Equal(["p1", "p2", "p3", "+2 more"], GuidePatternRules.Cell(ids));
    }

    [Theory]
    [InlineData("tsv")]
    [InlineData("jsonl")]
    public void PatternColumnOutMatchesNonOutForCoveredAndUncoveredWords(string format)
    {
        using var f = new CorpusParityFixture();
        var store = Store([Pattern(1, forms: [[Sm], [Om]])]);
        var expected = Read(f, store, select: "form,pattern", where: "readings > 1", sort: "form");
        var outPath = Path.Combine(f.Folder, $"pattern.{format}");
        var request = new SubjectQueryRequest("p.fwdata", "words", At: "file:" + f.Grammar("now"), Where: "readings > 1", Select: "form,pattern", Sort: "form", In: "corpus:" + f.Corpus());
        var outOutcome = WordsSubject.Run(request, new SubjectOut(outPath, format, true), TestActors.Person, default,
            req => f.Forms(req with { At = null, GrammarPath = QueryState.FilePathOf(req.At), ProjectPath = "p.fwdata" }), store);
        Assert.True(outOutcome.Succeeded, outOutcome.Refusal?.Message);
        var expectedRows = expected["rows"]!.AsArray().Select(row => row!.AsObject()).ToList();
        var lines = File.ReadAllLines(outPath);
        if (format == "jsonl")
        {
            Assert.Equal(expectedRows.Count + 1, lines.Length);
            for (var i = 0; i < expectedRows.Count; i++)
            {
                var actual = JsonNode.Parse(lines[i + 1])!.AsObject();
                Assert.Equal(expectedRows[i]["form"]!.ToString(), actual["form"]!.ToString());
                Assert.Equal(expectedRows[i]["pattern"]!.ToJsonString(), actual["pattern"]!.ToJsonString());
            }
        }
        else
        {
            Assert.Equal("form\tpattern", lines[0]);
            Assert.Equal(expectedRows.Count + 1, lines.Length);
            for (var i = 0; i < expectedRows.Count; i++)
            {
                var parts = lines[i + 1].Split('\t');
                Assert.Equal(expectedRows[i]["form"]!.ToString(), parts[0]);
                Assert.Equal(string.Join(';', expectedRows[i]["pattern"]!.AsArray().Select(id => id!.ToString())), parts[1]);
            }
        }
    }

    [Fact]
    public void BuildReshapedRowEmitsEmptyPatternArrayWhenPatternRequestedAndNull()
    {
        var row = new CorpusFormRow("word", 1, Pattern: null);
        var reshaped = WordsRowPipeline.BuildReshapedRow(row, glossWs: null, shape: null, whatIfByWord: null, includePattern: true);
        Assert.NotNull(reshaped["pattern"]);
        Assert.Empty(reshaped["pattern"]!.AsArray());
    }
}
