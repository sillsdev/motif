using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Diagnostics;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class CheckPageTests
{
    private static CheckResponse CleanCheck(int words = 2) =>
        new("draft-a", "rev1", "baseline", words, 0,
            new(0, []), new(0, []), 0, new(0, []),
            new(0, 0, [], []), new(0, []), new(0, []), [],
            new(0, 0, words, new(0, 0, 0, 0, 0, 0), false), 0.1, null);

    [Fact]
    public void CleanCheckSaysNothingNeedsYouAndFitsOneScreen()
    {
        var page = CheckPage.Build(CleanCheck());
        var lines = page.ToLines();

        Assert.Equal("Nothing needs you.", page.Heading);
        Assert.Empty(page.Decisions);
        Assert.True(lines.Count <= ShortPageLines.MostLines);
        Assert.DoesNotContain(lines, l => l.Contains("Approved ("));
        Assert.DoesNotContain(lines, l => l.Contains("Surface-echo"));
        Assert.DoesNotContain(lines, l => l.Contains("Unsegmentable"));
    }

    [Fact]
    public void MixedCheckOrdersLossesFirstUsesCountsAndIncludesDiagnosticsWithin25Lines()
    {
        var check = CleanCheck(10) with
        {
            StoppedParsing = new(1, [new CheckReadings("alpha", ["a:go"])]),
            LostApproved = new(1, [new CheckReadings("beta", ["b:run"])]),
            Doubled = new(1, [new CheckDoubled("gamma", 1, 2)]),
            Gained = new(1, [new CheckGained("delta", ["d:new"], 0, 1)]),
            AllomorphChanges = new(1, [new AllomorphChangeGroup("e1", "m1", "a1", "a2", 3, "allo")]),
            SenseReduced = new(1, [new SenseReducedGroup("e2", "m2", ["s1"], 2, "sense")]),
            ApprovedMatches = new(
                new ApprovedAuthorityTotals(10, 4, 8, 9, 10, 10, 10, 1.5, 1.6, 2,
                    [new ApprovedMatchMismatch("beta", 30, 1, 2, true)]),
                new ApprovedAuthorityTotals(2, 1, 2, 2, 2, 2, 2, 1.0, 1.0, 0, [])),
            SurfaceEchoes = new SurfaceEchoSummary(20, 3, 1, 0, 2, 2, 15, 100, 4, 19, true, []),
            Unsegmentable = new UnsegmentableAuditSummary(0, 3, 0, 12, 3, 0,
                [new UnsegmentableCause("- (U+002D)", UnsegmentableKind.MissingGrapheme, 3, 12, ["a-b"])]),
        };
        var uses = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["alpha"] = 50,
            ["beta"] = 30,
            ["gamma"] = 10,
            ["delta"] = 5,
        };

        var page = CheckPage.Build(check, uses);
        var lines = page.ToLines();

        Assert.True(lines.Count <= ShortPageLines.MostLines, $"Expected <= 25 lines, got {lines.Count}:\n" + string.Join('\n', lines));
        Assert.Contains("stopped parsing", page.Decisions[0].Ask);
        Assert.Contains("lost an approved reading", page.Decisions[1].Ask);
        Assert.Contains("alpha", page.Decisions[0].Ask);
        Assert.Contains("50 uses", page.Decisions[0].Ask);
        Assert.Contains(lines, l => l.Contains("Approved (person): exact 4/10 -> 8/10"));
        Assert.Contains(lines, l => l.Contains("Approved (agent): exact 1/2 -> 2/2"));
        Assert.Contains(lines, l => l.Contains("Surface-echo glosses (info): 4 newly read word(s)"));
        Assert.Contains(lines, l => l.Contains("Unsegmentable (invalid_shape, info): 3 word(s) after"));
    }

    [Fact]
    public void MissingUsesReportUsesUnknownNeverZero()
    {
        var check = CleanCheck(1) with
        {
            StoppedParsing = new(1, [new CheckReadings("alpha", ["a:go"])]),
        };

        var page = CheckPage.Build(check, usesByWordFormD: null);
        Assert.Contains(page.Changes, c => c.Contains("uses unknown"));
        Assert.Contains(page.Notes, n => n.Contains("How often words are used is not known."));
    }
}
