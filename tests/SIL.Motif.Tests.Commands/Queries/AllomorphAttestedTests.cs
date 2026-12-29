using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Entries with a word source count, per allomorph, the words whose parse uses it (#977).</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class AllomorphAttestedTests(PristineProjectFixture pristine)
{
    private readonly string _file = pristine.CopyProjectFile();

    private static ReadingMorph Morph(string form) => new(form, "m", form, MorphPlace.NotRecorded);

    private static IReadOnlyList<WordReading> Readings(params string[][] readings) =>
        [.. readings.Select(reading => new WordReading([.. reading.Select(Morph)]))];

    private string FirstFormId => CanonicalId.FromGuid(pristine.Seed.FirstLexemeFormId).Value;

    [Fact]
    public void CountsTypesTokensAndTheWordsWhoseEveryReadingUsesTheAllomorph()
    {
        var counts = AllomorphAttestation.Count([
            (10, Readings(["a", "b"])),
            (5, Readings(["a"], ["c"])),
            (3, Readings()),
        ]);

        var all = new AllomorphAttestation(counts, new JsonObject());
        Assert.Equal(new AllomorphCount(2, 15, 1, 10), all.Of("a"));
        Assert.Equal(new AllomorphCount(1, 10, 1, 10), all.Of("b"));
        Assert.Equal(new AllomorphCount(1, 5, 0, 0), all.Of("c"));
        Assert.Equal(AllomorphCount.None, all.Of("d"));
    }

    [Fact]
    public void EachAllomorphCarriesItsCountBesideItsClassesAndAnUnusedOneShowsZeros()
    {
        var counts = new Dictionary<string, AllomorphCount> { [AllomorphAttestation.Key(FirstFormId)] = new(4, 40, 3, 30) };
        var attested = new AllomorphAttestation(counts, new JsonObject { ["in"] = "corpus:x" });
        var query = new SubjectQuery("entries", "headword is " + SeededProject.FirstForm + " or headword is " + SeededProject.SecondForm, "id,headword,+forms", [], null, 0, "headword", 25, null);

        var outcome = SubjectRunner.Run(null, "file:" + _file, query, null, TestActors.Person, default, attested);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var rows = outcome.Value!["rows"]!.AsArray().Select(row => row!.AsObject()).ToList();
        var first = rows.Single(row => row["headword"]!.GetValue<string>() == SeededProject.FirstForm)["forms"]![0]!.AsObject();
        Assert.Equal(["id", "form", "kind", "morphType", "environments", "classes", "stemName", "attested"], first.Select(pair => pair.Key));
        Assert.Equal(["types", "tokens", "onlyViaTypes", "onlyViaTokens"], first["attested"]!.AsObject().Select(pair => pair.Key));
        Assert.Equal(40L, first["attested"]!["tokens"]!.GetValue<long>());
        var second = rows.Single(row => row["headword"]!.GetValue<string>() == SeededProject.SecondForm)["forms"]![0]!;
        Assert.Equal(0L, second["attested"]!["types"]!.GetValue<long>());
        Assert.Equal("corpus:x", outcome.Value["attested"]!["in"]!.GetValue<string>());
    }

    [Fact]
    public void CountsFromAPartlyParsedSourceAreLeftOutAndTheAnswerSaysSoFirst()
    {
        var attested = new AllomorphAttestation(new Dictionary<string, AllomorphCount>(), new JsonObject { ["partial"] = "4 of 12 words parsed" });
        var query = new SubjectQuery("entries", null, "id,headword,+forms", [], null, 0, null, 25, null);

        var outcome = SubjectRunner.Run(null, "file:" + _file, query, null, TestActors.Person, default, attested);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("partial", outcome.Value!.First().Key);
        Assert.All(outcome.Value!["rows"]!.AsArray().SelectMany(row => row!["forms"]!.AsArray()), form => Assert.False(form!.AsObject().ContainsKey("attested")));
    }

    // PanGloss names a form by D-form guid; the rows name it by canonical id.
    [Fact]
    public void ParseIdsInDFormMeetTheCanonicalIdsOfTheLexemeAndTheAlternateForms()
    {
        var lexeme = pristine.Seed.FirstLexemeFormId;
        var other = pristine.Seed.SecondLexemeFormId;
        var counts = AllomorphAttestation.Count([(7, Readings([lexeme.ToString("D"), other.ToString("D").ToUpperInvariant()]))]);
        var attested = new AllomorphAttestation(counts, new JsonObject());

        Assert.Equal(7, attested.Of(CanonicalId.FromGuid(lexeme).Value).Tokens);
        Assert.Equal(7, attested.Of(CanonicalId.FromGuid(other).Value).Tokens);
        var query = new SubjectQuery("entries", null, "id,headword,+forms", [], null, 0, null, 25, null);
        var outcome = SubjectRunner.Run(null, "file:" + _file, query, null, TestActors.Person, default, attested);
        var forms = outcome.Value!["rows"]!.AsArray().SelectMany(row => row!["forms"]!.AsArray()).ToList();
        Assert.Contains(forms, form => form!["attested"]!["tokens"]!.GetValue<long>() == 7);
        Assert.All(forms, form => Assert.Equal(attested.Of(form!["id"]!.GetValue<string>()).Tokens, form["attested"]!["tokens"]!.GetValue<long>()));
    }

    [Fact]
    public void ARowPageWithAttestedStaysWithinTheReadBudgetAndGivesACursor()
    {
        var counts = new Dictionary<string, AllomorphCount>();
        var attested = new AllomorphAttestation(counts, new JsonObject { ["in"] = new string('x', 200) });
        var query = new SubjectQuery("entries", null, "id,headword,+forms,+senses,+msas", [], null, 0, null, 200, null);

        var outcome = SubjectRunner.Run(null, "file:" + _file, query, null, TestActors.Person, default, attested);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(outcome.Value!.ToJsonString()) <= 8 * 1024 + 512);
        Assert.Contains("attested", outcome.Value.ToJsonString());
    }

    [Fact]
    public void ASourceWithoutFormsIsRefusedBeforeAnyParse()
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, Select: "id", In: "corpus:/nonexistent/words.txt"), TestActors.Person);

        Assert.Contains("+forms", outcome.Refusal!.Message);
    }

    [Fact]
    public void WithoutASourceTheRowsAreUnchanged()
    {
        var query = new SubjectQuery("entries", null, "id,+forms", [], null, 0, null, 25, null);

        var outcome = SubjectRunner.Run(null, "file:" + _file, query, null, TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(outcome.Value!["attested"]);
        Assert.DoesNotContain("attested", outcome.Value.ToJsonString());
    }

    [Fact]
    public void ASourceNeedsEntriesWithForms()
    {
        var attested = new AllomorphAttestation(new Dictionary<string, AllomorphCount>(), new JsonObject());

        var noForms = SubjectRunner.Run(null, "file:" + _file, new SubjectQuery("entries", null, "id", [], null, 0, null, 25, null), null, TestActors.Person, default, attested);
        var msas = SubjectRunner.Run(null, "file:" + _file, new SubjectQuery("msas", null, null, [], null, 0, null, 25, null), null, TestActors.Person, default, attested);

        Assert.Equal("query.invalid", noForms.Refusal!.Code);
        Assert.Contains("+forms", noForms.Refusal.Message);
        Assert.NotNull(msas.Refusal);
    }

    [Fact]
    public void ASourceOnAnotherSubjectOrWithVsIsRefusedBeforeAnyParse()
    {
        var senses = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "senses", "file:" + _file, In: "corpus:x"), TestActors.Person);
        var vs = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, In: "corpus:x", Vs: "baseline"), TestActors.Person);

        Assert.False(senses.Succeeded);
        Assert.False(vs.Succeeded);
    }

    [Fact]
    public void ALaterPageFromTheCommandCountsTheStoredParseAndParsesNothing()
    {
        SubjectQueryRequest Page(string words, string? cursor)
        {
            var list = Path.Combine(Path.GetDirectoryName(_file)!, words + ".tsv");
            File.WriteAllLines(list, [words + "\t1"]);
            return new SubjectQueryRequest(null, "entries", "file:" + _file, Select: "id,+forms", Limit: 1, Cursor: cursor, In: "file:" + list);
        }
        var first = SubjectQueryCommand.Run(Page("pagedone", null), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var cursor = first.Value!["nextCursor"]!.GetValue<string>();

        var later = SubjectQueryCommand.Run(Page("pagedone", cursor), TestActors.Person);
        // A new word is refused on a later page; a read that dropped the cursor would parse it.
        var unparsed = SubjectQueryCommand.Run(Page("pagedtwo", cursor), TestActors.Person);

        Assert.True(later.Succeeded, later.Refusal?.Message);
        Assert.False(unparsed.Succeeded);
        Assert.Equal(RefusalCodes.PagingInvalid, unparsed.Refusal!.Code);
    }
}
