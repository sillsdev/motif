using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Contract.Responses;

public sealed class EqualReadingsTests
{
    private static ParseAnalysis Analysis(string form = "f", string msa = "m", string? inflType = null, string? guessed = null) =>
        new([new ParseMorph(form, msa, inflType, guessed)]);

    private static ParseWordEvidence Parsed(params ParseAnalysis[] analyses) =>
        new("schema", 0, "word", 0, false, false, false, analyses, []);

    private static WordReading Reading(string form = "f", string msa = "m", string? inflType = null, string? identity = "i") =>
        new([new ReadingMorph(form, msa, "", new MorphPlace.Unplaced("test"), inflType)], Identity: identity);

    private static WordReadings Readings(params WordReading[] readings) => new(ReadingStates.Parsed, readings);

    [Fact]
    public void EqualParsedReadingsAreOneReading() =>
        Assert.Single(Parsed(Analysis(), Analysis()).Analyses);

    [Theory]
    [InlineData("other", "m", null, null)]
    [InlineData("f", "other", null, null)]
    [InlineData("f", "m", "other", null)]
    [InlineData("f", "m", null, "other")]
    public void AParsedReadingThatDiffersInAnyReportedFieldIsASecondReading(string form, string msa, string? inflType, string? guessed) =>
        Assert.Equal(2, Parsed(Analysis(), Analysis(form, msa, inflType, guessed)).Analyses.Count);

    [Fact]
    public void TheOrderOfTheMorphsTellsReadingsApart()
    {
        var a = new ParseMorph("a", "m", null, null);
        var b = new ParseMorph("b", "m", null, null);
        Assert.Equal(2, Parsed(new ParseAnalysis([a, b]), new ParseAnalysis([b, a])).Analyses.Count);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void ComparingCopiesWithoutThemShowsNoChange(int before, int after)
    {
        var cell = BaselineSet.Compare(Readings([.. Enumerable.Repeat(0, before).Select(_ => Reading())]),
            Readings([.. Enumerable.Repeat(0, after).Select(_ => Reading())]));

        Assert.Equal(BaselineSet.Same, cell.ChangeKind);
        Assert.Equal(1, cell.Readings);
    }

    [Theory]
    [InlineData("other", "m", null, "i")]
    [InlineData("f", "other", null, "i")]
    [InlineData("f", "m", "other", "i")]
    [InlineData("f", "m", null, "other features or sense")]
    public void AReadingThatDiffersStaysASecondReading(string form, string msa, string? inflType, string? identity)
    {
        var cell = BaselineSet.Compare(Readings(Reading()), Readings(Reading(), Reading(form, msa, inflType, identity)));

        Assert.Equal(BaselineSet.Doubled, cell.ChangeKind);
    }
}
