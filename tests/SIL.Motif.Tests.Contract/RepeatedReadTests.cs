using SIL.Motif.Contract;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using Xunit;

namespace SIL.Motif.Tests.Contract;

/// <summary>A command reads one stored revision and one job row many times; each is worked out once.</summary>
[Collection(Name)]
public sealed class RepeatedReadTests
{
    private const string Name = "Recent documents";

    // The kept documents are the process's, so no other test may parse in between.
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class Alone;

    [Fact]
    public void TheOldestDocumentsMakeRoomWithinTheByteAndCountLimits()
    {
        var recent = new RecentDocuments(byteLimit: 100, countLimit: 3);
        var first = new string('a', 20);
        var second = new string('b', 20);

        recent.Keep(first, "1");
        recent.Keep(second, "2");
        recent.Keep(new string('c', 51), "larger than the limit");
        Assert.Equal(80, recent.HeldBytes);
        recent.Keep(new string('d', 20), "3");

        Assert.Null(recent.Find<string>(first));
        Assert.Equal("2", recent.Find<string>(second));
        foreach (var text in new[] { "e", "f", "g" }) recent.Keep(text, text);
        Assert.Null(recent.Find<string>(second));
        recent.Keep("h", new object(), onlyOfItsType: true);
        recent.Keep("i", new object(), onlyOfItsType: true);
        Assert.Null(recent.Find<object>("h"));
        Assert.Equal("g", recent.Find<string>("g"));
        recent.Clear();
        Assert.Null(recent.Find<string>("g"));
        Assert.Equal(0, recent.HeldBytes);
    }

    [Fact]
    public void ReadingOneRevisionAgainParsesAndHashesItOnce()
    {
        var json = Document("wa");
        var parsed = ProposalJsonParser.ParsedForTest;
        var hashed = IntentDigest.HashedForTest;

        var first = ProposalJsonParser.Parse(json);
        var digest = IntentDigest.Compute(first);
        var again = ProposalJsonParser.Parse(new string(json.AsSpan()));

        Assert.Same(first, again);
        Assert.Equal(digest, IntentDigest.Compute(again));
        Assert.Equal(1, ProposalJsonParser.ParsedForTest - parsed);
        Assert.Equal(1, IntentDigest.HashedForTest - hashed);
    }

    [Fact]
    public void ADifferentRevisionIsParsedAndHashedForItself()
    {
        var first = ProposalJsonParser.Parse(Document("wa"));
        var second = ProposalJsonParser.Parse(Document("zu"));

        Assert.NotEqual(IntentDigest.Compute(first), IntentDigest.Compute(second));
    }

    [Fact]
    public void ALargeJobDocumentIsCheckedOnceAndAnInvalidOneEveryTime()
    {
        var json = "[\"" + new string('a', 100_000) + "\"]";
        var parsed = JobJson.ParsedForTest;

        JobJson.ValidateStructured(json, "result");
        JobJson.ValidateStructured(new string(json.AsSpan()), "result");

        Assert.Equal(1, JobJson.ParsedForTest - parsed);
        var invalid = json + "]";
        Assert.Throws<ArgumentException>(() => JobJson.ValidateStructured(invalid, "result"));
        Assert.Throws<ArgumentException>(() => JobJson.ValidateStructured(invalid, "result"));
    }

    private static string Document(string gloss) =>
        $$$"""
        {"contractVersions":{"lexical":"1.0"},"proposalId":"{{{CanonicalId.FromGuid(Guid.Empty).Value}}}",
         "operations":[{"operationId":"{{{CanonicalId.FromGuid(Guid.Empty).Value}}}","kind":"lexical/lexSense/setGloss",
         "target":"{{{CanonicalId.FromGuid(Guid.Empty).Value}}}","after":{"ws":"en","text":"{{{gloss}}}"}}]}
        """;
}
