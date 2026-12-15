using SIL.Motif.Tests.TestFixtures;
using System.Security.Cryptography;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

/// <summary>
/// A pinned review word set hashes its Selection as the record serializes. A Selection that excludes no Text must
/// serialize as it did before exclusions existed, so the digests already pinned stay valid (#1332).
/// </summary>
public sealed class NamedSelectionDigestTests
{
    private static readonly Guid Text = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");

    private static NamedSelectionRecord Record(IReadOnlyList<Guid>? excluded = null) => new("Default", [Text], ["alpha"],
        "2026-01-01T00:00:00Z", "2026-01-02T00:00:00Z",
        new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null), 3)
    { ExcludedTextIds = excluded ?? [] };

    // The record's JSON on main, which has no exclusion property: every property in declaration order.
    private const string JsonOnMain =
        """
        {"Name":"Default","TextIds":["aaaaaaaa-0000-0000-0000-00000000000a"],"AddedWords":["alpha"],"CreatedUtc":"2026-01-01T00:00:00Z","UpdatedUtc":"2026-01-02T00:00:00Z","Limits":{"PerWordParserWorkLimit":{"work":20000000,"isUnbounded":false},"TimeMode":0,"ExplicitPerWordLimitMs":null,"AssessBudgetSeconds":null},"Revision":3,"WordList":null}
        """;

    private static string Digest(NamedSelectionRecord record) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(record)));

    [Fact]
    public void ASelectionThatExcludesNothingSerializesExactlyAsItDidBeforeExclusionsExisted()
    {
        Assert.Equal(JsonOnMain, JsonSerializer.Serialize(Record()));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(JsonOnMain))), Digest(Record()));
    }

    [Fact]
    public void AnExclusionChangesTheDigest()
    {
        var excluding = Record([Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b")]);

        Assert.NotEqual(Digest(Record()), Digest(excluding));
        JsonAssert.HasMember(JsonSerializer.Serialize(excluding), "ExcludedTextIds", System.Text.Json.Nodes.JsonNode.Parse("[\"bbbbbbbb-0000-0000-0000-00000000000b\"]"));
    }
}
