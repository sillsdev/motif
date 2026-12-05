using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Corpus;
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

    private static ParseMorph Morph(string form) => new(form, null, "m", form);

    private static IReadOnlyList<IReadOnlyList<ParseMorph>> Readings(params string[][] readings) =>
        [.. readings.Select(reading => (IReadOnlyList<ParseMorph>)[.. reading.Select(Morph)])];

    private string FirstFormId => CanonicalId.FromGuid(pristine.Seed.FirstLexemeFormId).Value;

    [Fact]
    public void CountsTypesTokensAndTheWordsWhoseEveryReadingUsesTheAllomorph()
    {
        var counts = AllomorphAttestation.Count([
            (10, Readings(["a", "b"])),
            (5, Readings(["a"], ["c"])),
            (3, Readings()),
        ]);

        Assert.Equal(new AllomorphCount(2, 15, 1, 10), counts["a"]);
        Assert.Equal(new AllomorphCount(1, 10, 1, 10), counts["b"]);
        Assert.Equal(new AllomorphCount(1, 5, 0, 0), counts["c"]);
        Assert.False(counts.ContainsKey("d"));
    }

    [Fact]
    public void EachAllomorphCarriesItsCountBesideItsClassesAndAnUnusedOneShowsZeros()
    {
        var counts = new Dictionary<string, AllomorphCount> { [FirstFormId] = new(4, 40, 3, 30) };
        var attested = new AllomorphAttestation(counts, new JsonObject { ["in"] = "corpus:x" });
        var query = new SubjectQuery("entries", "headword is " + SeededProject.FirstForm + " or headword is " + SeededProject.SecondForm, "id,headword,+forms", [], null, 0, "headword", 25, null);

        var outcome = SubjectRunner.Run(null, "file:" + _file, query, null, default, attested);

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
    public void WithoutASourceTheRowsAreUnchanged()
    {
        var query = new SubjectQuery("entries", null, "id,+forms", [], null, 0, null, 25, null);

        var outcome = SubjectRunner.Run(null, "file:" + _file, query, null);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(outcome.Value!["attested"]);
        Assert.DoesNotContain("attested", outcome.Value.ToJsonString());
    }

    [Fact]
    public void ASourceNeedsEntriesWithForms()
    {
        var attested = new AllomorphAttestation(new Dictionary<string, AllomorphCount>(), new JsonObject());

        var noForms = SubjectRunner.Run(null, "file:" + _file, new SubjectQuery("entries", null, "id", [], null, 0, null, 25, null), null, default, attested);
        var msas = SubjectRunner.Run(null, "file:" + _file, new SubjectQuery("msas", null, null, [], null, 0, null, 25, null), null, default, attested);

        Assert.Equal("query.invalid", noForms.Refusal!.Code);
        Assert.Contains("+forms", noForms.Refusal.Message);
        Assert.NotNull(msas.Refusal);
    }

    [Fact]
    public void ASourceOnAnotherSubjectOrWithVsIsRefusedBeforeAnyParse()
    {
        var senses = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "senses", "file:" + _file, In: "corpus:x"));
        var vs = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, In: "corpus:x", Vs: "baseline"));

        Assert.False(senses.Succeeded);
        Assert.False(vs.Succeeded);
    }
}
