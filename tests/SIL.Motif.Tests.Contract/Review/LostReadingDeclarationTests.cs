using System.Text.Json;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public sealed class LostReadingDeclarationTests
{
    [Fact]
    public void AnErrorNamesTheLineAsTheFileNumbersIt()
    {
        var error = LostReadingCauses.Parse(["", "walked\tmeant", "", "talked"]).Error;

        Assert.StartsWith("--expect-lost-reading line 4:", error, StringComparison.Ordinal);
    }

    [Fact]
    public void OneCauseWithTwoReasonsIsRefusedNamingBothLines()
    {
        var error = LostReadingCauses.Parse(["@entry:x\tmerged", "", "@entry:x\tdeleted"]).Error;

        Assert.StartsWith("--expect-lost-reading lines 1 and 3:", error, StringComparison.Ordinal);
        Assert.Null(LostReadingCauses.Parse(["@entry:x\tmerged", "@entry:x\tmerged"]).Error);
    }

    [Fact]
    public void AHoldOverManyCausesCarriesASampleOfThem()
    {
        var causes = Enumerable.Range(0, 5_000)
            .Select(number => new TrialLostCause("@entry:" + number, 1, ["w" + number], 0, null)).ToArray();

        var hold = TrialGateEvaluation.LostReadingsHold(causes, [.. causes.Select(group => group.Words[0])]);

        Assert.Equal(5_000, hold.Count);
        Assert.Equal(TrialGateEvaluation.MaxNamedLostCauses, hold.Causes!.Count);
        Assert.True(JsonSerializer.Serialize(hold, ReviewJson.Options).Length < 4_000);
    }

    [Fact]
    public void OptionalHeaderRowsAreAcceptedByReasonedExpectationParsers()
    {
        var lost = LostReadingCauses.Parse(["cause\treason", "@entry:x\tmerged", "walked\tmeant"]);
        Assert.Null(lost.Error);
        Assert.Equal([("@entry:x", "merged"), ("walked", "meant")], lost.Lines);

        var waivers = CompetingParse.ParseWaivers(["word\treason", "walked\tintended"]);
        Assert.Null(waivers.Error);
        Assert.Equal([("walked", "intended")], waivers.Waivers);
    }
}
