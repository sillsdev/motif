using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using Xunit;

namespace SIL.Motif.Tests.Contract;

/// <summary>A command reads one stored revision and one job row many times; each is worked out once.</summary>
public sealed class RepeatedReadTests
{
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
