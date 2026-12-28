using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using Xunit;

namespace SIL.Motif.Tests.Corpus;

public class DuplicateReadingComparisonTests
{
    private static ParsedAnalysis Analysis(string digest) => new("cat", ["root"], 0, digest);

    private static ComparableAssessment Assessment(string id, params ParsedAnalysis[] analyses) =>
        new(id, "pangloss", "Correctness", "ws", "1", [new AssessedWord("word", "analysed", analyses)]);

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void CopiesOfAnAnalysisOnOneSideAreNoChange(int before, int after)
    {
        Assert.Empty(AssessmentComparer.Compare(
            Assessment("from", [.. Enumerable.Repeat(Analysis("sha256:a"), before)]),
            Assessment("to", [.. Enumerable.Repeat(Analysis("sha256:a"), after)])).Changes);
    }

    [Fact]
    public void ASecondDistinctAnalysisIsAReadingAdded()
    {
        var change = Assert.Single(AssessmentComparer.Compare(
            Assessment("from", Analysis("sha256:a"), Analysis("sha256:a")),
            Assessment("to", Analysis("sha256:a"), Analysis("sha256:b"))).Changes);

        Assert.Equal(WordChangeKind.ReadingAdded, change.Kind);
    }
}
