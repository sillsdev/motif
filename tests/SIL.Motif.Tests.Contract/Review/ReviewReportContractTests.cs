using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public class ReviewReportContractTests
{
    public static IEnumerable<object[]> NamedGateRecords()
    {
        yield return [typeof(TrialStoppedWord), "{\"caseKey\":\"c\",\"word\":\"w\",\"side\":\"after\",\"reasons\":[],\"details\":[]}"];
        yield return [typeof(TrialLostReading), "{\"word\":\"w\",\"caseKey\":\"c\",\"readingIdentity\":\"r\",\"approved\":true,\"referenceConfirmed\":false,\"assertionIds\":[]}"];
        yield return [typeof(TrialGateSet), "{\"id\":\"gold\",\"sourceDigest\":\"s\",\"membershipDigest\":\"m\",\"expectationDigest\":\"e\"}"];
        yield return [typeof(TrialGateDeclaration), "{\"policyDigest\":\"p\",\"scopeDigest\":\"s\",\"wordSets\":[{\"id\":\"gold\",\"sourceDigest\":\"s\",\"membershipDigest\":\"m\",\"expectationDigest\":\"e\"}],\"declaredSets\":{\"digest\":\"d\",\"sets\":[{\"id\":\"gold\",\"kind\":\"gold\",\"count\":1,\"sha256\":\"h\"}]}}"];
        yield return [typeof(TrialLosses), "{\"newNoParseWords\":[],\"newApprovedLossWords\":[],\"newlyLostReadings\":[]}"];
    }

    [Theory]
    [MemberData(nameof(NamedGateRecords))]
    public void NamedGateRecordsRequireEveryMemberAndRejectNulls(Type type, string valid)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(valid)!.AsObject();
        Assert.NotNull(JsonSerializer.Deserialize(valid, type, ReviewJson.Options));
        foreach (var property in node.ToArray())
        {
            var missing = node.DeepClone().AsObject();
            missing.Remove(property.Key);
            if (type == typeof(TrialGateDeclaration) && property.Key == "declaredSets")
            {
                var legacy = Assert.IsType<TrialGateDeclaration>(JsonSerializer.Deserialize(missing.ToJsonString(), type, ReviewJson.Options));
                Assert.Empty(legacy.DeclaredSets.Sets);
            }
            else Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(missing.ToJsonString(), type, ReviewJson.Options));
            var nulled = node.DeepClone().AsObject();
            nulled[property.Key] = null;
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(nulled.ToJsonString(), type, ReviewJson.Options));
            if (property.Value is System.Text.Json.Nodes.JsonArray)
            {
                nulled[property.Key] = new System.Text.Json.Nodes.JsonArray((System.Text.Json.Nodes.JsonNode?)null);
                Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(nulled.ToJsonString(), type, ReviewJson.Options));
            }
        }
    }

    [Fact]
    public void NamedGateRecordsRejectInvalidRuntimeValuesOnWrite()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new TrialStoppedWord(null!, "w", Side.After, [], []), ReviewJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new TrialLostReading("w", "c", "r", true, false, [null!]), ReviewJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new TrialLosses([], [], [null!]), ReviewJson.Options));
    }

    [Fact]
    public void FlagsHaveExactlyFiveIdsAndIncompleteIsSeparate()
    {
        Assert.Equal(5, Enum.GetValues<ReviewFlagId>().Length);
        Assert.DoesNotContain(Enum.GetNames<ReviewFlagId>(), name => name.Contains("Incomplete"));
        Assert.Equal(new[] { "\"new-word-failures\"", "\"confirmed-readings-lost\"", "\"known-nonwords-now-accepted\"",
            "\"parser-work-increase\"", "\"new-warnings-or-parsimony\"" },
            Enum.GetValues<ReviewFlagId>().Select(value => JsonSerializer.Serialize(value, ReviewJson.Options)));
    }

    [Fact]
    public void NumericEnumValuesAreRejected()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ReviewFlagId>("0", ReviewJson.Options));
    }

    [Fact]
    public void UnknownValuesRemainNull()
    {
        var json = JsonSerializer.Serialize(new ParserWorkChange(), ReviewJson.Options);
        JsonAssert.HasMember(json, "ratio", null);
        Assert.Null(JsonSerializer.Deserialize<ParserWorkChange>(json, ReviewJson.Options)!.Ratio);
    }

    [Fact]
    public void WireNumbersAreStrict() =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ParserWorkChange>(
            "{\"kind\":\"parser-work\",\"wordsCompared\":\"0\"}", ReviewJson.Options));

    [Fact]
    public void InvalidRuntimeCountsAreRejectedBeforeSerialization()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ReadArguments>("{\"limit\":0}", ReviewJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ReadArguments>("{\"limit\":201}", ReviewJson.Options));
    }

    [Fact]
    public void RequiredNullsSurviveAnIgnoreNullSerializer()
    {
        var options = new JsonSerializerOptions(ReviewJson.Options)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        var summary = JsonSerializer.Serialize(new WordSide(Completion.Complete, [], null, null, null, null, null, null,
            null, null, null), options);
        JsonAssert.HasMember(summary, "observedReadingCount", null);
    }

    [Fact]
    public void ParserWorkSavedInTheEarlierShapeReadsAsNothingCompared()
    {
        const string saved = "{\"kind\":\"parser-work\",\"percentChange\":null,\"wordCount\":3,\"scopeDigest\":\"x\"," +
            "\"comparison\":\"not-comparable\",\"reasonCodes\":[]}";
        var work = JsonSerializer.Deserialize<ParserWorkChange>(saved, ReviewJson.Options)!;
        Assert.Equal((0, (double?)null), (work.WordsCompared, work.Ratio));
    }

    [Fact]
    public void ReadTargetsCarryClosedTrialInputs()
    {
        const string json = "{\"proposal\":\"p\",\"action\":\"run\",\"review_sets\":[\"set\"],\"wait_seconds\":40}";
        var args = JsonSerializer.Deserialize<ReadArguments>(json, ReviewJson.Options)!;
        JsonAssert.HasMember(JsonSerializer.Serialize(args, ReviewJson.Options), "review_sets", System.Text.Json.Nodes.JsonNode.Parse("[\"set\"]"));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ReadArguments>(
            "{\"proposal\":\"p\",\"sql\":\"select\"}", ReviewJson.Options));
    }


}
