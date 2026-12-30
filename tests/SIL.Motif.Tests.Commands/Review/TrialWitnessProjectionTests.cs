using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialWitnessProjectionTests
{
    private static string Id(int value) =>
        CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    private static TrialWitnessReading Reading(int entry, int[] senses)
    {
        var signature = new ReadingSignature([
            new ReadingMorpheme(Id(entry),
                senses.Length == 1 ? Id(senses[0]) : null,
                senses.Length == 1 ? [] : [.. senses.Select(Id)],
                senses.Length == 1 ? ReadingSenseStatus.Resolved : ReadingSenseStatus.Ambiguous,
                Id(entry + 100), Id(entry + 200), null, true, null, []),
        ]);
        return new TrialWitnessReading(signature.Id, signature,
            ReadingAcceptance.LexiconBacked, [ReadingAcceptance.LexiconBacked]);
    }

    [Fact]
    public void WidenedSenseKeepsTheBaselineReadingInsteadOfReportingReadingLost()
    {
        var before = Reading(10, [1]);
        var after = Reading(10, [1, 2]);

        Assert.Empty(TrialWitnessReader.Lost([before], [after]));
    }

    [Fact]
    public void WidenedSensePlusNewStemIsNotReportedAsReadingLost()
    {
        var before = Reading(10, [1]);
        var afterWidened = Reading(10, [1, 2]);
        var afterOther = Reading(20, [3]);

        Assert.Empty(TrialWitnessReader.Lost([before], [afterWidened, afterOther]));
    }

    [Fact]
    public void ReplacedSenseOrEntryIsStillReportedAsReadingLost()
    {
        var before = Reading(10, [1]);
        Assert.Equal([before.Id], TrialWitnessReader.Lost([before], [Reading(10, [2])]));
        Assert.Equal([before.Id], TrialWitnessReader.Lost([before], [Reading(20, [1])]));
    }
}
