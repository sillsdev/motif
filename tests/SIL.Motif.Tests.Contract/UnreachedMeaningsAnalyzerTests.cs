using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Contract;

public sealed class UnreachedMeaningsAnalyzerTests
{
    private const string MsaA = "11111111-1111-1111-1111-111111111111";
    private const string MsaB = "22222222-2222-2222-2222-222222222222";
    private const string MsaC = "33333333-3333-3333-3333-333333333333";
    private const string MsaD = "44444444-4444-4444-4444-444444444444";

    [Fact]
    public void ReportsEntriesSortedLargestFirstByRunningWords()
    {
        var entries = new[]
        {
            new EntryAnalysisCandidate("e-ceb", "maalamon",
            [
                new UnreachedMeaningAnalysis(MsaA, "adj", ["wise"]),
                new UnreachedMeaningAnalysis(MsaB, "n", []),
            ]),
            new EntryAnalysisCandidate("e-swh", "uganda",
            [
                new UnreachedMeaningAnalysis(MsaC, "n:Country", ["Uganda"]),
                new UnreachedMeaningAnalysis(MsaD, "n:People", ["Ugandan"]),
            ]),
        };
        var uses = new[]
        {
            new SavedMsaUse("maalamon", MsaB, 2_000),
            new SavedMsaUse("kamaalamon", MsaB, 1_024),
            new SavedMsaUse("uganda", MsaD.ToUpperInvariant(), 11_635),
        };

        var report = UnreachedMeaningsAnalyzer.Analyze(entries, uses);

        Assert.Equal(14_659, report.TotalRunningWords);
        Assert.Collection(report.Entries,
            first =>
            {
                Assert.Equal("uganda", first.Headword);
                Assert.Equal(11_635, first.RunningWords);
                Assert.Equal(["Uganda"], first.HiddenMeanings);
                Assert.Equal(MsaC, first.UnreachedAnalysis.MsaId);
                Assert.Equal(MsaD, first.ReachedAnalysis.MsaId);
                Assert.Equal(["uganda"], first.ExampleWords);
            },
            second =>
            {
                Assert.Equal("maalamon", second.Headword);
                Assert.Equal(3_024, second.RunningWords);
                Assert.Equal(["wise"], second.HiddenMeanings);
                Assert.Equal(["maalamon", "kamaalamon"], second.ExampleWords);
            });
    }

    [Fact]
    public void DoesNotReportFalsePositivesWhenBothAnalysesReadWordsShareMeaningsOrHaveNoReads()
    {
        var entries = new[]
        {
            // Both analyses read words.
            new EntryAnalysisCandidate("e-both", "both",
            [
                new UnreachedMeaningAnalysis(MsaA, "n", ["one"]),
                new UnreachedMeaningAnalysis(MsaB, "v", ["two"]),
            ]),
            // Unreached analysis shares its only meaning with the reached analysis.
            new EntryAnalysisCandidate("e-shared", "shared",
            [
                new UnreachedMeaningAnalysis(MsaC, "n", ["Wise"]),
                new UnreachedMeaningAnalysis(MsaD, "adj", ["wise", "clever"]),
            ]),
            // Neither analysis reads words.
            new EntryAnalysisCandidate("e-none", "none",
            [
                new UnreachedMeaningAnalysis("55555555-5555-5555-5555-555555555555", "n", ["rare"]),
                new UnreachedMeaningAnalysis("66666666-6666-6666-6666-666666666666", "v", ["also-rare"]),
            ]),
            // Single analysis only.
            new EntryAnalysisCandidate("e-single", "single",
            [
                new UnreachedMeaningAnalysis("77777777-7777-7777-7777-777777777777", "n", ["only"]),
            ]),
        };
        var uses = new[]
        {
            new SavedMsaUse("w1", MsaA, 10),
            new SavedMsaUse("w2", MsaB, 20),
            new SavedMsaUse("w3", MsaD, 30),
        };

        var report = UnreachedMeaningsAnalyzer.Analyze(entries, uses);

        Assert.Empty(report.Entries);
        Assert.Equal(0, report.TotalRunningWords);
    }

    [Fact]
    public void DeduplicatesMultipleReadingsOfTheSameWordAndStillDetectsZeroOccurrenceReads()
    {
        var entries = new[]
        {
            new EntryAnalysisCandidate("e-dup", "dup",
            [
                new UnreachedMeaningAnalysis(MsaA, "n", ["hidden", "shared"]),
                new UnreachedMeaningAnalysis(MsaB, "adj", ["shared"]),
            ]),
            new EntryAnalysisCandidate("e-list", "listed",
            [
                new UnreachedMeaningAnalysis(MsaC, "n", ["unreached"]),
                new UnreachedMeaningAnalysis(MsaD, "v", ["reached"]),
            ]),
        };
        var uses = new[]
        {
            new SavedMsaUse("dupword", MsaB, 50),
            new SavedMsaUse("dupword", MsaB, 50),
            new SavedMsaUse("listword", MsaD, 0),
        };

        var report = UnreachedMeaningsAnalyzer.Analyze(entries, uses);

        Assert.Collection(report.Entries,
            first =>
            {
                Assert.Equal("dup", first.Headword);
                Assert.Equal(50, first.RunningWords);
                Assert.Equal(["hidden"], first.HiddenMeanings);
            },
            second =>
            {
                Assert.Equal("listed", second.Headword);
                Assert.Equal(0, second.RunningWords);
                Assert.Equal(["unreached"], second.HiddenMeanings);
                Assert.Equal(["listword"], second.ExampleWords);
            });
    }
}
