using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Parsing;
using Xunit;

namespace SIL.Motif.Tests.Contract;

/// <summary>
/// Intent digest determinism: identical authored intent always yields an identical digest; fields
/// the Change Set contract classifies as excluded (proposalId, rationale, confidence,
/// provenance, extensions, pretty-printing) never move it; unordered members may be authored in
/// any order without moving it; but the authoritative operation order does move it when changed.
/// </summary>
public class IntentDigestTests
{
    private static string Digest(string json) => IntentDigest.Compute(ProposalJsonParser.Parse(json));

    private static readonly string BaseProposal = $$"""
        {
          "contractVersions": { "lexical": "1.0" },
          "proposalId": "{{TestIds.Proposal1}}",
          "operations": [
            { "operationId": "{{TestIds.Op1}}", "kind": "lexical/entry/create", "entityId": "{{TestIds.Entity1}}", "after": { "headword": "run" } }
          ]
        }
        """;

    [Fact]
    public void DigestFormat_IsSha256PrefixPlusLowercaseHex()
    {
        var digest = Digest(BaseProposal);
        Assert.Matches("^sha256:[0-9a-f]{64}$", digest);
    }

    [Fact]
    public void SameIntent_ParsedTwice_ProducesSameDigest()
    {
        Assert.Equal(Digest(BaseProposal), Digest(BaseProposal));
    }

    [Fact]
    public void ProposalId_DoesNotAffectDigest()
    {
        var withDifferentId = BaseProposal.Replace(TestIds.Proposal1, TestIds.Proposal2);

        Assert.Equal(Digest(BaseProposal), Digest(withDifferentId));
    }

    [Fact]
    public void Rationale_Confidence_Provenance_Extensions_DoNotAffectDigest()
    {
        var withoutReviewMetadata = BaseProposal;

        var withReviewMetadata = $$"""
            {
              "contractVersions": { "lexical": "1.0" },
              "proposalId": "{{TestIds.Proposal1}}",
              "operations": [
                { "operationId": "{{TestIds.Op1}}", "kind": "lexical/entry/create", "entityId": "{{TestIds.Entity1}}",
                  "after": { "headword": "run" },
                  "rationale": "Corpus evidence suggests this gloss",
                  "confidence": 0.99,
                  "provenance": [ { "source": "corpus-42" } ],
                  "extensions": { "toolHint": "authored-in-flexicon" } }
              ],
              "extensions": { "sessionId": "abc-123" }
            }
            """;

        Assert.Equal(Digest(withoutReviewMetadata), Digest(withReviewMetadata));
    }

    [Fact]
    public void PrettyPrinting_DoesNotAffectDigest()
    {
        var compact =
            $$"""{"contractVersions":{"lexical":"1.0"},"proposalId":"{{TestIds.Proposal1}}","operations":[{"operationId":"{{TestIds.Op1}}","kind":"lexical/entry/create","entityId":"{{TestIds.Entity1}}","after":{"headword":"run"} }]}""";

        Assert.Equal(Digest(compact), Digest(BaseProposal));
    }

    [Fact]
    public void ReorderingRequires_DoesNotChangeDigest()
    {
        string ProposalWithRequires(string firstId, string secondId) => $$"""
            {
              "contractVersions": { "sequence": "1.0" },
              "proposalId": "{{TestIds.Proposal1}}",
              "requires": ["{{firstId}}", "{{secondId}}"],
              "operations": [
                { "operationId": "{{TestIds.Op1}}", "kind": "sequence/move", "target": "{{TestIds.Entity1}}", "placement": { "after": "{{TestIds.Left1}}" } }
              ]
            }
            """;

        var forward = ProposalWithRequires(TestIds.Left1, TestIds.Right1);
        var reversed = ProposalWithRequires(TestIds.Right1, TestIds.Left1);

        Assert.Equal(Digest(forward), Digest(reversed));
    }

    [Fact]
    public void ReorderingDependsOn_DoesNotChangeDigest()
    {
        string ProposalWithDependsOn(string firstDep, string secondDep) => $$"""
            {
              "contractVersions": { "lexical": "1.0" },
              "proposalId": "{{TestIds.Proposal1}}",
              "operations": [
                { "operationId": "{{TestIds.Op1}}", "kind": "lexical/entry/create", "entityId": "{{TestIds.Entity1}}" },
                { "operationId": "{{TestIds.Op2}}", "kind": "lexical/entry/create", "entityId": "{{TestIds.Entity2}}" },
                { "operationId": "{{TestIds.Op3}}", "kind": "lexical/entry/create", "entityId": "{{TestIds.Right1}}",
                  "dependsOn": ["{{firstDep}}", "{{secondDep}}"] }
              ]
            }
            """;

        var forward = ProposalWithDependsOn(TestIds.Op1, TestIds.Op2);
        var reversed = ProposalWithDependsOn(TestIds.Op2, TestIds.Op1);

        Assert.Equal(Digest(forward), Digest(reversed));
    }

    [Fact]
    public void ReorderingOperations_ChangesDigest()
    {
        string ProposalWithOperationOrder(string firstEntity, string secondEntity) => $$"""
            {
              "contractVersions": { "lexical": "1.0" },
              "proposalId": "{{TestIds.Proposal1}}",
              "operations": [
                { "operationId": "{{TestIds.Op1}}", "kind": "lexical/entry/create", "entityId": "{{firstEntity}}" },
                { "operationId": "{{TestIds.Op2}}", "kind": "lexical/entry/create", "entityId": "{{secondEntity}}" }
              ]
            }
            """;

        var forward = ProposalWithOperationOrder(TestIds.Entity1, TestIds.Entity2);
        var reversed = ProposalWithOperationOrder(TestIds.Entity2, TestIds.Entity1);

        Assert.NotEqual(Digest(forward), Digest(reversed));
    }

    [Fact]
    public void StorageIdOverride_ChangesDigest()
    {
        var withoutOverride = $$"""
            {
              "contractVersions": { "lexical": "1.0" },
              "proposalId": "{{TestIds.Proposal1}}",
              "operations": [
                { "operationId": "{{TestIds.Op1}}", "kind": "lexical/entry/create", "entityId": "{{TestIds.Entity1}}" }
              ]
            }
            """;

        var withOverride = $$"""
            {
              "contractVersions": { "lexical": "1.0" },
              "proposalId": "{{TestIds.Proposal1}}",
              "operations": [
                { "operationId": "{{TestIds.Op1}}", "kind": "lexical/entry/create", "entityId": "{{TestIds.Entity1}}",
                  "storageIdOverride": "{{TestIds.Entity2}}" }
              ]
            }
            """;

        Assert.NotEqual(Digest(withoutOverride), Digest(withOverride));
    }

    [Fact]
    public void DifferentAfterValue_ChangesDigest()
    {
        string ProposalWithHeadword(string headword) => $$"""
            {
              "contractVersions": { "lexical": "1.0" },
              "proposalId": "{{TestIds.Proposal1}}",
              "operations": [
                { "operationId": "{{TestIds.Op1}}", "kind": "lexical/entry/create", "entityId": "{{TestIds.Entity1}}", "after": { "headword": "{{headword}}" } }
              ]
            }
            """;

        Assert.NotEqual(Digest(ProposalWithHeadword("run")), Digest(ProposalWithHeadword("walk")));
    }

    [Fact]
    public void StreamingCanonicalBytes_MatchLegacyJsonCanonicalizerAcrossTrickyCases()
    {
        // Covers key sorting, escaping, non-ASCII/surrogates, empty placement, integers, and Answer exclusion.
        var json = $$"""
            {
              "contractVersions": { "sequence": "1.0", "lexical": "1.0", "analysis": "1.0" },
              "proposalId": "{{TestIds.Proposal1}}",
              "requires": ["{{TestIds.Right1}}", "{{TestIds.Left1}}"],
              "operations": [
                {
                  "operationId": "{{TestIds.Op1}}",
                  "kind": "lexical/entry/create",
                  "entityId": "{{TestIds.Entity1}}",
                  "target": "{{TestIds.Entity2}}",
                  "storageIdOverride": "{{TestIds.Left1}}",
                  "placement": { "before": "{{TestIds.Right1}}", "after": "{{TestIds.Left1}}" },
                  "after": {
                    "b": 1,
                    "a": { "10": "ten", "2": "two", "1": "one" },
                    "neg": -42,
                    "zero": 0,
                    "big": 1000000000,
                    "escaped": "\b\f\n\r\t\"\\/<>&'+ \u0001 € ɸ 😀",
                    "flag": true,
                    "nil": null,
                    "arr": [3, 1, 2]
                  }
                },
                {
                  "operationId": "op\"\\€😀/{{SIL.Motif.Contract.Ids.CanonicalId.Parse(TestIds.Op2).Suffix}}",
                  "kind": "lexical/entry/create",
                  "entityId": "ent\t\n/{{SIL.Motif.Contract.Ids.CanonicalId.Parse(TestIds.Entity2).Suffix}}",
                  "placement": { "before": "{{TestIds.Entity1}}" },
                  "dependsOn": ["{{TestIds.Op1}}"]
                },
                {
                  "operationId": "{{TestIds.Op3}}",
                  "kind": "sequence/move",
                  "target": "{{TestIds.Right1}}",
                  "dependsOn": ["op\"\\€😀/{{SIL.Motif.Contract.Ids.CanonicalId.Parse(TestIds.Op2).Suffix}}", "{{TestIds.Op1}}"],
                  "placement": { "after": "{{TestIds.Entity1}}" }
                },
                {
                  "operationId": "{{TestIds.Left1}}",
                  "kind": "analysis/answer/record",
                  "after": { "word": "cat", "decision": "approve", "by": "person", "held": false }
                }
              ]
            }
            """;

        var proposal = ProposalJsonParser.Parse(json);
        var legacyBytes = CanonicalJson.CanonicalizeToUtf8(IntentProjectionWriter.WriteProjectionJson(proposal));
        var legacyDigest = IntentDigest.Sha256Of(legacyBytes);

        Assert.Equal(legacyBytes, IntentDigest.CanonicalBytes(proposal));
        Assert.Equal(legacyDigest, IntentDigest.Compute(proposal));
    }

    [Fact]
    public void StreamingCanonicalBytes_MatchLegacyAcrossAllPrintableAsciiInIds()
    {
        var allPrintable = new string(Enumerable.Range(0x20, 0x7F - 0x20).Select(c => (char)c).ToArray());
        var suffix1 = SIL.Motif.Contract.Ids.CanonicalId.Parse(TestIds.Op1).Suffix;
        var suffix2 = SIL.Motif.Contract.Ids.CanonicalId.Parse(TestIds.Op2).Suffix;
        var id1 = allPrintable + "/" + suffix1;
        var id2 = "plain/" + suffix2;
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            contractVersions = new Dictionary<string, string> { ["lexical"] = "1.0" },
            proposalId = TestIds.Proposal1,
            operations = new object[]
            {
                new { operationId = id1, kind = "lexical/entry/create", entityId = TestIds.Entity1 },
                new { operationId = id2, kind = "lexical/entry/create", entityId = TestIds.Entity2, dependsOn = new[] { id1 } },
            },
        });

        var proposal = ProposalJsonParser.Parse(json);
        var legacyBytes = CanonicalJson.CanonicalizeToUtf8(IntentProjectionWriter.WriteProjectionJson(proposal));

        Assert.Equal(legacyBytes, IntentDigest.CanonicalBytes(proposal));
        Assert.Equal(IntentDigest.Sha256Of(legacyBytes), IntentDigest.Compute(proposal));
    }

    [Fact]
    public void Utf8Ordinal_MatchesUtf8ByteOrderAcrossAsciiBmpAndAstral()
    {
        // In UTF-8 byte order U+E000 precedes U+10000, opposite to UTF-16 code-unit order.
        string[] samples = ["", "a", "ab", "b", "A", "a\u007f", "a€", "a\uE000", "a\U00010000", "a😀"];
        foreach (var left in samples)
        {
            foreach (var right in samples)
            {
                var bytesLeft = System.Text.Encoding.UTF8.GetBytes(left);
                var bytesRight = System.Text.Encoding.UTF8.GetBytes(right);
                var expected = Math.Sign(bytesLeft.AsSpan().SequenceCompareTo(bytesRight));
                Assert.Equal(expected, Math.Sign(SIL.Motif.Contract.Ids.Utf8Ordinal.Compare(left, right)));
            }
        }
    }
}
