using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using Xunit;

namespace SIL.Motif.Tests.Commands.Commands;

public sealed class ApprovedExpectationsStoredDigestTests
{
    // The stored form that lists every wordform, spelled out for one word with no approved reading.
    private static readonly string ListsEveryWord = "sha256:" + Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes("[{\"Word\":\"word\",\"Analyses\":[]}]")));

    private static readonly Dictionary<string, IReadOnlyList<ApprovedMorphology>> OneUnapproved = new() { ["word"] = [] };

    [Fact]
    public void ADigestThatListsEveryWordStillMatchesTheSameWordforms() =>
        Assert.True(ApprovedExpectationsDigest.Matches(ListsEveryWord, OneUnapproved));

    [Fact]
    public void ADigestThatListsEveryWordNeverMatchesAfterAnApproval() =>
        Assert.False(ApprovedExpectationsDigest.Matches(ListsEveryWord,
            new Dictionary<string, IReadOnlyList<ApprovedMorphology>>
            {
                ["word"] = [new ApprovedMorphology([new ApprovedMorph("form", "msa", null, [])])],
            }));

    [Fact]
    public void AMissingDigestMatchesNothing() =>
        Assert.False(ApprovedExpectationsDigest.Matches(null, OneUnapproved));
}
