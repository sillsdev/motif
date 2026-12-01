using SIL.Motif.Commands.Screen;
using Xunit;

namespace SIL.Motif.Tests.Commands.Screen;

/// <summary>The <c>pangloss.screen-row</c> version 1 reader, against hand-written rows of the PanGloss #635 contract.</summary>
public sealed class PanGlossScreenRowsTests
{
    private static readonly string[] Words = ["kaonan", "baha", "lisan", "zzz"];

    private static string Row(int index, string word, string outcome, string extra = "") =>
        $$"""{"schema":"pangloss.screen-row","schemaVersion":1,"index":{{index}},"wordform":"{{word}}","outcome":"{{outcome}}"{{extra}}}""";

    [Fact]
    public void YesNoAndUnknownRowsAreReadWithTheirReasonsAndSegmentations()
    {
        var rows = PanGlossScreenRows.Read(
        [
            Row(0, "kaonan", "yes", ""","segmentations":[["e1:m1","e2:m2"],["e1:m1","e3:m3","e2:m2"]]"""),
            Row(1, "baha", "no"),
            Row(2, "lisan", "undecided", ""","reason":"budget.states" """),
            Row(3, "zzz", "undecided", ""","reason":"construct.stack-loop" """),
        ], Words);

        Assert.Equal(["yes", "no", "undecided", "undecided"], rows.Select(row => row.Outcome));
        Assert.Equal([null, null, "budget.states", "construct.stack-loop"], rows.Select(row => row.Reason));
        Assert.Equal(2, rows[0].Segmentations.Count);
        Assert.Equal(["e1:m1", "e3:m3", "e2:m2"], rows[0].Segmentations[1].Morphemes);
        Assert.False(rows[0].SegmentationsTruncated);
        Assert.Empty(rows[1].Segmentations);
    }

    [Fact]
    public void RowsMayArriveInAnyOrderFromParallelWorkers()
    {
        var rows = PanGlossScreenRows.Read([Row(3, "zzz", "no"), Row(0, "kaonan", "yes"), Row(2, "lisan", "no"), Row(1, "baha", "no")], Words);
        Assert.Equal(Words, rows.Select(row => row.Word));
        Assert.Equal(["yes", "no", "no", "no"], rows.Select(row => row.Outcome));
    }

    [Fact]
    public void ATruncatedSegmentationListKeepsTheTrueTotalAndTheFlag()
    {
        var rows = PanGlossScreenRows.Read(
            [Row(0, "kaonan", "yes", ""","segmentations":[["a"],["b"]],"segmentationsTotal":57,"segmentationsTruncated":true""")], Words);
        Assert.Equal(2, rows[0].Segmentations.Count);
        Assert.Equal(57, rows[0].SegmentationsTotal);
        Assert.True(rows[0].SegmentationsTruncated);
    }

    [Fact]
    public void ASignatureWrittenAsAnObjectIsKeptAsItsJsonText()
    {
        var rows = PanGlossScreenRows.Read(
            [Row(0, "kaonan", "yes", ""","segmentations":[[{"entry":"e1","msa":"m1","allomorph":"a1"}]]""")], Words);
        Assert.Equal("""{"entry":"e1","msa":"m1","allomorph":"a1"}""", Assert.Single(rows[0].Segmentations[0].Morphemes));
    }

    [Fact]
    public void AWordWithNoRowIsUnknownNeverNo()
    {
        var rows = PanGlossScreenRows.Read([Row(0, "kaonan", "yes"), "", Row(2, "lisan", "no")], Words);
        Assert.Equal(("undecided", "no-row"), (rows[1].Outcome, rows[1].Reason));
        Assert.Equal(("undecided", "no-row"), (rows[3].Outcome, rows[3].Reason));
    }

    [Fact]
    public void SegmentationsOfARowThatIsNotYesAreDropped()
    {
        var rows = PanGlossScreenRows.Read([Row(1, "baha", "no", ""","segmentations":[["x"]]""")], Words);
        Assert.Empty(rows[1].Segmentations);
    }

    [Theory]
    [InlineData("""{"schema":"pangloss.screen-row","schemaVersion":1,"index":0,"wordform":"kaonan","outcome":"maybe"}""", "line 1", "outcome")]
    [InlineData("""{"schema":"pangloss.screen-row","schemaVersion":1,"index":0,"wordform":"kaonan","outcome":"undecided"}""", "line 1", "no reason")]
    [InlineData("""{"schema":"pangloss.screen-row","schemaVersion":1,"index":0,"wordform":"other","outcome":"yes"}""", "line 1", "echoes")]
    [InlineData("""{"schema":"pangloss.screen-row","schemaVersion":1,"index":9,"wordform":"kaonan","outcome":"yes"}""", "line 1", "outside")]
    [InlineData("""{"schema":"pangloss.screen-row","schemaVersion":1,"index":0,"wordform":"kaonan"}""", "line 1", "outcome")]
    [InlineData("""{"schema":"pangloss.parse-analysis","schemaVersion":1,"index":0,"wordform":"kaonan","outcome":"yes"}""", "line 1", "schema")]
    [InlineData("""{"schema":"pangloss.screen-row","schemaVersion":2,"index":0,"wordform":"kaonan","outcome":"yes"}""", "line 1", "version")]
    [InlineData("""{"schemaVersion":1,"index":0,"wordform":"kaonan","outcome":"yes"}""", "line 1", "schema is missing")]
    [InlineData("""{"schema":"pangloss.screen-row","index":0,"wordform":"kaonan","outcome":"yes"}""", "line 1", "schemaVersion is missing")]
    [InlineData("""{"index":0,""", "line 1", "")]
    public void AMalformedRowIsRefusedWithItsLineNumber(string line, string where, string why)
    {
        var failure = Assert.Throws<ScreenRowException>(() => PanGlossScreenRows.Read([line], Words));
        Assert.Contains(where, failure.Message);
        Assert.Contains(why, failure.Message);
    }

    [Fact]
    public void ATwiceWrittenIndexIsRefused()
    {
        var failure = Assert.Throws<ScreenRowException>(() => PanGlossScreenRows.Read([Row(0, "kaonan", "yes"), Row(0, "kaonan", "no")], Words));
        Assert.Contains("line 2", failure.Message);
        Assert.Contains("twice", failure.Message);
    }
}
