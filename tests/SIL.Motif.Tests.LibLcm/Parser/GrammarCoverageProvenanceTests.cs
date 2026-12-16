using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using Xunit;

namespace SIL.Motif.Tests.Parser;

/// <summary>
/// Covers that a coverage figure cites the run it came from, using a report no parser had to produce.
/// </summary>

public sealed class GrammarCoverageProvenanceTests
{
    [Fact]
    public void TheFigureCitesTheCorpusAndGrammarItWasComputedFrom()
    {
        var selection = Selection.Create("selection/sample", ["motifa", "zzznotaword"]);
        var report = Report;
        var batch = new BatchAnalysis(
            [new WordAnalysis(0, "motifa", 3, WordOutcome.Analysed, "sig-1"),
             new WordAnalysis(1, "zzznotaword", 2, WordOutcome.NoAnalysis, "sig-2")],
            5000, @"C:\projects\sample.fwdata", []);

        var figure = GrammarCoverageFigure.Compute(batch, selection, report);

        Assert.Equal(selection.Name, figure.SelectionName);
        Assert.Equal(selection.Sha256, figure.SelectionSha256);
        // The grammar identity comes from the parser's own hash rather than anything Motif computed.
        Assert.Equal(report.GrammarSourceSha256, figure.GrammarSourceSha256);
        Assert.Equal(5000, figure.PerWordTimeoutMs);
    }

    [Fact]
    public void EveryWordIsAccountedForAndTheFractionStaysWithinItsDenominator()
    {
        var selection = Selection.Create("selection/sample", ["a", "b", "c"]);
        var batch = new BatchAnalysis(
            [new WordAnalysis(0, "a", 1, WordOutcome.Analysed, "s"),
             new WordAnalysis(1, "b", 1, WordOutcome.NoAnalysis, "s"),
             new WordAnalysis(2, "c", 1, WordOutcome.TimedOut, "s")],
            5000, @"C:\projects\sample.fwdata", []);

        var figure = GrammarCoverageFigure.Compute(batch, selection, Report);

        Assert.Equal(selection.Words.Count, batch.Analysed + batch.NoAnalysis + batch.TimedOut + batch.Capped + batch.Skipped);
        Assert.True(figure.Adjudicated <= selection.Words.Count);
        Assert.True(figure.IsIncomplete);
        Assert.InRange(figure.Fraction!.Value, 0.0, 1.0);
    }

    private static readonly AssessReport Report = new(
        [new AssessedWord("motifa", "complete", [new ParsedAnalysis(null, ["11111111-1111-1111-1111-111111111111"], 0, "digest-1")])],
        "sha256:aaaa", "sha256:bbbb", "sha256:cccc", "fp-1", "foma-confirm", 0);
}
