using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using Xunit;

namespace SIL.Motif.Tests.Corpus;

public class DuplicateReadingComparisonTests
{
    private static ParsedAnalysis Analysis(string digest) => new("cat", ["root"], 0, digest);

    private static ComparableAssessment Assessment(string id, params ParsedAnalysis[] analyses) =>
        new(id, "pangloss", "Correctness", "ws", "1", [new AssessedWord("word", "analysed", analyses)]);

    [Fact]
    public void AnIdenticalSecondCopyOfAnAnalysisIsAReadingAdded()
    {
        var change = Assert.Single(AssessmentComparer.Compare(
            Assessment("from", Analysis("sha256:a")),
            Assessment("to", Analysis("sha256:a"), Analysis("sha256:a"))).Changes);

        Assert.Equal(WordChangeKind.ReadingAdded, change.Kind);
    }

    [Fact]
    public void AnAnalysisRepeatedTheSameNumberOfTimesIsNoChange()
    {
        Assert.Empty(AssessmentComparer.Compare(
            Assessment("from", Analysis("sha256:a"), Analysis("sha256:a")),
            Assessment("to", Analysis("sha256:a"), Analysis("sha256:a"))).Changes);
    }

    [Fact]
    public void TheParsersCountOfCopiesMakesThatManyReadings()
    {
        var report = AssessReportParser.Parse("""
            {
              "keyTable": ["11111111-1111-1111-1111-111111111111"],
              "cases": [
                { "input": "word", "outcome": "complete",
                  "analyses": [ { "identity": { "morphemes": [0], "rootIndex": 0 }, "identityDigest": "digest-1", "duplicateCount": 3 } ] }
              ],
              "outcomeDigest": "sha256:aaaa", "semanticDigest": "sha256:bbbb",
              "provenance": { "sourceSha256": "sha256:cccc", "modelFingerprint": "fp-1" },
              "execution": { "pipeline": "foma-confirm" }, "diagnostics": []
            }
            """);

        Assert.Equal(3, Assert.Single(report.Words).Analyses.Count);
    }
}
