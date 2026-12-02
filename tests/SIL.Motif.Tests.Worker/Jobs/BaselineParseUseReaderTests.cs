using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>The Baseline parse a Dry Run reads keeps, per word, every reading's form ids, so a stem's use of two forms shows.</summary>
public sealed class BaselineParseUseReaderTests
{
    private static readonly CanonicalId Stem = CanonicalId.Mint();
    private static readonly CanonicalId First = CanonicalId.Mint();
    private static readonly CanonicalId Second = CanonicalId.Mint();

    private static ParseAnalysis Reading(params CanonicalId[] forms) =>
        new([.. forms.Select(form => new ParseMorph(form.Value, null, null, null))]);

    private static AssessedWord Word(string word, params ParseAnalysis[] readings) =>
        new(word, "Parsed", []) { Morphology = new ParseWordEvidence("s", 0, word, 0, false, false, false, readings, []) };

    [Fact]
    public void AWordWithTwoReadingsKeepsEachReadingsFormsAndAStemKeepsBothFormsAcrossWords()
    {
        var parse = BaselineParseUseReader.From([
            Word("katva", Reading(Stem, First)),
            Word("katppa", Reading(Stem, Second), Reading(Stem, First))]);

        Assert.Equal(["katva", "katppa"], parse.Words!.Select(word => word.Word));
        Assert.Equal([[Stem, First]], parse.Words![0].Readings.Select(reading => reading.Forms.ToArray()));
        Assert.Equal([[Stem, Second], [Stem, First]], parse.Words![1].Readings.Select(reading => reading.Forms.ToArray()));
        var formsOfStem = parse.Words.SelectMany(word => word.Readings).Where(reading => reading.Forms.Contains(Stem))
            .SelectMany(reading => reading.Forms).Where(form => form != Stem).Distinct().ToArray();
        Assert.Equal([First, Second], formsOfStem.OrderBy(form => form == First ? 0 : 1));
    }

    [Fact]
    public void AWordWithoutStoredMorphologyIsLeftOutAndAnUnreadableFormIdIsDropped()
    {
        var parse = BaselineParseUseReader.From([
            new AssessedWord("none", "Failed", []),
            Word("odd", new ParseAnalysis([new ParseMorph("not an id", null, null, null), new ParseMorph(First.Value, null, null, null)]))]);

        var word = Assert.Single(parse.Words!);
        Assert.Equal([First], Assert.Single(word.Readings).Forms);
    }

    [Fact]
    public void WordsWithoutMorphologyAreCountedAndNoneAtAllMeansNotChecked()
    {
        var some = BaselineParseUseReader.From([new AssessedWord("none", "Failed", []), Word("w", Reading(Stem, First))]);
        Assert.Equal(1, some.Skipped);
        Assert.Single(some.Words!);

        var nothing = BaselineParseUseReader.From([new AssessedWord("none", "Failed", [])]);
        Assert.Null(nothing.Words);
        Assert.Contains("carries stored readings", nothing.Unavailable, StringComparison.Ordinal);
    }
}
