using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary><c>guide check --claims</c> prints one line per Guide section, the words no section covers, and the page footer.</summary>
public sealed class GuideCheckSectionRenderingTests
{
    private static GdrCheckResponse Response(GdrGuideRemainder remainder) =>
        new(true, true, [], [], new GdrSyncCounts(2, 2, 0, 0, 0, []))
        {
            Sections =
            [
                new GdrSectionCoverage("GDR-1", "Plurals", 1, 1, 0, 7, 25, 1, 2, 2, 1, 1, 0, GdrSectionStatus.Current, 2, 1, GdrSectionDecision.NotApplied),
                new GdrSectionCoverage("GDR-2", "Verbs", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, GdrSectionStatus.Unclaimed, 1, 0, GdrSectionDecision.Applied),
            ],
            SectionsTotal = 5, NextCursor = "2", NextStep = "motif guide check --project p.fwdata --claims --cursor 2",
            Remainder = remainder,
        };

    [Fact]
    public void EachSectionIsOneLineAndTheFooterNamesTheNextPage()
    {
        var text = CommandTextRenderer.Render(CommandOutcome<GdrCheckResponse>.Success(Response(new GdrGuideRemainder(8, 33, 1, 8, 2, 0, true, null))), false).Output;

        Assert.Contains("5 Guide section(s):", text, StringComparison.Ordinal);
        Assert.Contains("GDR-1 Plurals  current  claims 1 of 1 ran; types 7, tokens 25: fit 1, fit unverified 2, does not fit 2, unknown 2 (predicted 1); decisions 2 applied, 1 not applied", text, StringComparison.Ordinal);
        Assert.Contains("GDR-2 Verbs  unclaimed; decisions 1 applied", text, StringComparison.Ordinal);
        Assert.Contains("Words no section covers: 1 of 8 type(s), 8 of 33 token(s); 2 claim(s) counted.", text, StringComparison.Ordinal);
        Assert.Contains("Showing 2 of 5 rows. Next: motif guide check --project p.fwdata --claims --cursor 2", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ARemainderThatCouldNotBeReadSaysWhyAndGivesNoNumber()
    {
        var text = CommandTextRenderer.Render(CommandOutcome<GdrCheckResponse>.Success(Response(new GdrGuideRemainder(null, null, null, null, 0, 2, null, "no claim ran"))), false).Output;

        Assert.Contains("Words no section covers: not checked (no claim ran).", text, StringComparison.Ordinal);
    }
}
