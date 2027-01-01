using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

/// <summary>A word stopped at the compound depth is named for it and is not told to raise a limit.</summary>
public sealed class CompoundDepthRemedyTests
{
    [Fact]
    public void ADepthStopIsNamedAsItsOwnCauseAndStillCountsAsCapped()
    {
        var ending = ParseEnding.Of("capped", new ParseWordEvidence("s", 0, "w", 1, true, false, false, [], [])
        {
            DepthCapped = true,
        });

        Assert.Equal("compound-depth", ending.StoppedBy);
        Assert.True(ending.HitDepthLimit);
        Assert.True(ending.HitWorkLimit);
        Assert.True(ending.Stopped);
    }

    [Fact]
    public void ApplyOffersNoLargerLimitForWordsStoppedAtTheDepth()
    {
        var line = ReportView.StoppedWayOut("p.fwdata", "id", refused: 2, declarable: 2, atDepth: 2);

        Assert.Contains("compound depth", line);
        Assert.Contains("--expect-capped", line);
        Assert.DoesNotContain("raise", line);
        Assert.DoesNotContain("per-word-limit-ms", line);
    }

    [Fact]
    public void ApplyStillOffersALargerLimitForTheOtherStoppedWords()
    {
        var line = ReportView.StoppedWayOut("p.fwdata", "id", refused: 2, declarable: 2, atDepth: 1);

        Assert.Contains("1 of them stopped at the parser's compound depth", line);
        Assert.Contains("For the others:", line);
        Assert.Contains("raise the limit", line);
    }

    [Fact]
    public void DepthWayOutNamesBothBeforeCompoundingOptions()
    {
        Assert.StartsWith(ParseEnding.DepthWayOutPrefix, ParseEnding.DepthWayOut, StringComparison.Ordinal);
        Assert.Contains("deriving before compounding", ParseEnding.DepthWayOut, StringComparison.Ordinal);
        Assert.Contains("inflecting before compounding", ParseEnding.DepthWayOut, StringComparison.Ordinal);
        Assert.Contains("--expect-capped", ParseEnding.DepthWayOut, StringComparison.Ordinal);
    }

    [Fact]
    public void DepthWayOutForNamesOnlyActiveOptionAndCanOmitExpectCapped()
    {
        var onlyInflect = ParseEnding.DepthWayOutFor(deriveOn: false, inflectOn: true);
        Assert.Contains("inflecting before compounding", onlyInflect, StringComparison.Ordinal);
        Assert.DoesNotContain("deriving before compounding", onlyInflect, StringComparison.Ordinal);
        Assert.Contains("--expect-capped", onlyInflect, StringComparison.Ordinal);

        var onlyDerive = ParseEnding.DepthWayOutFor(deriveOn: true, inflectOn: false);
        Assert.Contains("deriving before compounding", onlyDerive, StringComparison.Ordinal);
        Assert.DoesNotContain("inflecting before compounding", onlyDerive, StringComparison.Ordinal);
        Assert.Contains("--expect-capped", onlyDerive, StringComparison.Ordinal);

        var noWaiver = ParseEnding.DepthWayOutFor(deriveOn: false, inflectOn: true, offerExpectCapped: false);
        Assert.Contains("inflecting before compounding", noWaiver, StringComparison.Ordinal);
        Assert.DoesNotContain("--expect-capped", noWaiver, StringComparison.Ordinal);
    }
}
