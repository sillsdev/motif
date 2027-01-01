using System.Collections.Generic;
using System.Text;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class UnreachedMeaningsReaderTests
{
    private const string MsaUnreached = "11111111-1111-1111-1111-111111111111";
    private const string MsaReached = "22222222-2222-2222-2222-222222222222";

    [Fact]
    public void ReadUsesSavedReadingsIgnoresGuessedMorphsAndResolvesNormalizedCounts()
    {
        var entries = new[]
        {
            new EntryAnalysisCandidate("e1", "kula",
            [
                new UnreachedMeaningAnalysis(MsaUnreached, "n", ["food"]),
                new UnreachedMeaningAnalysis(MsaReached, "v", ["eat"]),
            ]),
        };
        var nfdWord = "e\u0301kula";
        var nfcWord = nfdWord.Normalize(NormalizationForm.FormC);
        var words = new[]
        {
            new AssessmentWordResult(nfcWord, "Parsed", false, "complete", 1)
            {
                Readings =
                [
                    new ParserReading(
                    [
                        new ParserReadingMorph("ekula", "eat", "v", null, Guessed: false, null)
                        {
                            GrammaticalInfoId = MsaReached,
                        },
                    ]),
                ],
            },
            new AssessmentWordResult("guessword", "Parsed", false, "complete", 1)
            {
                Readings =
                [
                    new ParserReading(
                    [
                        new ParserReadingMorph("guessword", "food", "n", null, Guessed: true, null)
                        {
                            GrammaticalInfoId = MsaUnreached,
                        },
                    ]),
                ],
            },
        };
        var counts = new Dictionary<string, int>
        {
            [nfdWord] = 42,
            ["guessword"] = 999,
        };

        var report = UnreachedMeaningsReader.Read(entries, words, counts);

        var finding = Assert.Single(report.Entries);
        Assert.Equal("kula", finding.Headword);
        Assert.Equal(42, finding.RunningWords);
        Assert.Equal(["food"], finding.HiddenMeanings);
        Assert.Equal(MsaUnreached, finding.UnreachedAnalysis.MsaId);
        Assert.Equal(MsaReached, finding.ReachedAnalysis.MsaId);
    }
}
