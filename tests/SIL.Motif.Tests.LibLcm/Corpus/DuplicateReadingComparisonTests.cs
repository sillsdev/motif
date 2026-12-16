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
}
