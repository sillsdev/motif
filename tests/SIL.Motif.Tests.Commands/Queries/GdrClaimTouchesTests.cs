using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The claims a Trial's changed words touch: one bounded advisory line each.</summary>
public sealed class GdrClaimTouchesTests
{
    private static GdrCheckResponse Check() => new(true, true, [], [], new GdrSyncCounts(0, 0, 0, 0, 0, []));

    private static GdrClaimScope Scope(string id, string? pattern) => new(id, "GDR-1", "Plural", pattern);

    [Fact]
    public void AClaimIsTouchedByTheChangedWordsItsPatternMatchesAndNoOtherIsListed()
    {
        var touched = GdrClaimTouches.With(Check(), [Scope("pl-s", "(?<stem>.+)s$"), Scope("past", "ed$")], ["cats", "dogs", "bat"], "PROP-1");
        var claim = Assert.Single(touched.ClaimsTouched!);
        Assert.Equal(("pl-s", 2L), (claim.Id, claim.Words));
        Assert.Equal(["cats", "dogs"], claim.Examples);
        Assert.Contains("claim pl-s: 2 changed word(s) match its words (cats, dogs)", claim.Line, StringComparison.Ordinal);
        Assert.Contains("motif guide check --claims --at PROP-1", claim.Line, StringComparison.Ordinal);
        Assert.True(touched.InSync);
    }

    [Fact]
    public void TheLineNamesThreeWordsAtMostAndThereAreFiveLinesAtMostWithTheRestCounted()
    {
        var scopes = Enumerable.Range(1, 8).Select(n => Scope("c" + n, null)).ToArray();
        var touched = GdrClaimTouches.With(Check(), scopes, ["a", "b", "c", "d", "e"], "PROP-1");
        Assert.Equal(GdrCheckResponse.ClaimTouchLimit, touched.ClaimsTouched!.Count);
        Assert.Equal(3, touched.ClaimsTouched[0].Examples.Count);
        Assert.Contains("5 changed word(s) match its words (a, b, c, ...)", touched.ClaimsTouched[0].Line, StringComparison.Ordinal);
        Assert.Equal(3, touched.ClaimsTouchedMore);
    }

    [Fact]
    public void NothingIsTouchedWhenNoChangedWordMatches()
    {
        Assert.Null(GdrClaimTouches.With(Check(), [Scope("pl-s", "s$")], ["bat"], "PROP-1").ClaimsTouched);
        Assert.Null(GdrClaimTouches.With(Check(), [], ["bat"], "PROP-1").ClaimsTouched);
    }

    [Fact]
    public void ScopesTakeTheFirstFormPatternOfTheWordsBlockAndSkipAClaimWithDiagnostics()
    {
        var text = "```motif-query\nid: w\ntitle: t\nrun: motif query corpus forms --corpus c.tsv forms where 'form ~ \"(?<stem>.+)s$\"'\n```\n\n```motif-claim\nid: pl\nsays: s\nwords: w\nexpect: morph(PL)\n```";
        var blocks = GuideQueryBlocks.Parse(text);
        var source = new GdrClaimSource("GDR-1", "Plural", blocks.Claims.Single(), blocks.Queries.Single(), [], [], []);
        var scope = Assert.Single(GdrClaimTouches.Scopes([source]));
        Assert.Equal("(?<stem>.+)s$", scope.Pattern);
        Assert.Empty(GdrClaimTouches.Scopes([source with { Diagnostics = [new GuideBlockDiagnostic(GuideBlockDiagnosticKind.MalformedLine, "x", source.Claim.Span, 1)] }]));
    }
}
