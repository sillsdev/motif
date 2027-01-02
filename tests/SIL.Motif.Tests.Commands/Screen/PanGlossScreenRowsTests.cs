using SIL.Motif.Commands.Screen;
using Xunit;

namespace SIL.Motif.Tests.Commands.Screen;

/// <summary>The <c>screen-row</c> reader, against rows written as <c>pangloss screen --query</c> documents them.</summary>
public sealed class PanGlossScreenRowsTests
{
    private static readonly string[] Words = ["kaonan", "baha", "lisan", "zzz"];

    private static string Row(int index, string word, string outcome, string extra = "") =>
        $$"""{"type":"screen-row","index":{{index}},"wordform":"{{word}}","outcome":"{{outcome}}"{{extra}}}""";

    [Fact]
    public void MaybeNoAndUndecidedAnswersAreReadWithTheirUsesAndReasons()
    {
        var rows = PanGlossScreenRows.Read(
        [
            Row(0, "kaonan", "yes", ""","queries":{"q":"maybe"},"uses":["q"],"affected":"maybe" """),
            Row(1, "baha", "no", ""","reason":"shape.invalid","affected":"no" """),
            Row(2, "lisan", "undecided", ""","reason":"budget.states","affected":"undecided","queryReasons":{"q":"budget.query-build"} """),
            Row(3, "zzz", "yes"),
        ], Words);

        Assert.Equal(["maybe", "no", "undecided", "undecided"], rows.Select(row => row.Affected));
        Assert.Equal(["q"], rows[0].Uses);
        Assert.Equal("shape.invalid", rows[1].Reason);
        Assert.Equal("budget.query-build", rows[2].QueryReason);
        Assert.Null(rows[0].QueryReason);
        Assert.Equal("budget.states", rows[2].Reason);
        Assert.Empty(rows[3].Uses);
    }

    [Fact]
    public void AQueryNameUsedByManyWordsIsOneString()
    {
        var rows = PanGlossScreenRows.Read([Row(0, "kaonan", "yes", ""","uses":["op-1/" """ + "]"), Row(1, "baha", "yes", ""","uses":["op-1/" """ + "]")], Words);
        Assert.Same(rows[0].Uses[0], rows[1].Uses[0]);
    }

    [Fact]
    public void RowsMayArriveInAnyOrder()
    {
        var rows = PanGlossScreenRows.Read([Row(3, "zzz", "no"), Row(0, "kaonan", "yes"), Row(2, "lisan", "no"), Row(1, "baha", "no")], Words);
        Assert.Equal(Words, rows.Select(row => row.Word));
        Assert.Equal(["yes", "no", "no", "no"], rows.Select(row => row.Outcome));
    }

    [Fact]
    public void AWordWithNoRowIsUndecidedWithNoRowNeverNo()
    {
        var rows = PanGlossScreenRows.Read([Row(0, "kaonan", "yes"), "", Row(2, "lisan", "no")], Words);
        Assert.Equal(("undecided", "no-row", "undecided"), (rows[1].Outcome, rows[1].Reason, rows[1].Affected));
        Assert.Equal(("undecided", "no-row", "undecided"), (rows[3].Outcome, rows[3].Reason, rows[3].Affected));
    }

    [Fact]
    public void ARowWithNoAffectedFieldIsUndecidedSoItsWordIsKept()
    {
        var rows = PanGlossScreenRows.Read([Row(0, "kaonan", "yes"), Row(1, "baha", "no", ""","reason":"shape.invalid" """)], Words);
        Assert.Equal(["undecided", "undecided"], rows.Take(2).Select(row => row.Affected));
    }

    [Fact]
    public void AUsesArrayHoldingNullIsRefusedWithItsLineNumber()
    {
        var failure = Assert.Throws<ScreenRowException>(() => PanGlossScreenRows.Read([Row(0, "kaonan", "yes", ""","affected":"maybe","uses":["q",null] """)], Words));
        Assert.Contains("line 1", failure.Message);
        Assert.Contains("uses", failure.Message);
    }

    [Theory]
    [InlineData("""{"type":"screen-row","index":0,"wordform":"kaonan","outcome":"maybe"}""", "line 1", "outcome")]
    [InlineData("""{"type":"screen-row","index":0,"wordform":"kaonan","outcome":"undecided"}""", "line 1", "no reason")]
    [InlineData("""{"type":"screen-row","index":0,"wordform":"other","outcome":"yes"}""", "line 1", "echoes")]
    [InlineData("""{"type":"screen-row","index":9,"wordform":"kaonan","outcome":"yes"}""", "line 1", "outside")]
    [InlineData("""{"type":"screen-row","index":0,"wordform":"kaonan"}""", "line 1", "outcome")]
    [InlineData("""{"type":"parse-analysis","index":0,"wordform":"kaonan","outcome":"yes"}""", "line 1", "type")]
    [InlineData("""{"index":0,"wordform":"kaonan","outcome":"yes"}""", "line 1", "type is missing")]
    [InlineData("""{"type":"screen-row","index":0,"wordform":"kaonan","outcome":"yes","affected":"perhaps"}""", "line 1", "affected")]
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

    [Fact]
    public void ARowKeepsOnlyTheFirstQueryReasonInOrdinalOrderAndSharesTheStrings()
    {
        var rows = PanGlossScreenRows.Read(
        [
            Row(0, "kaonan", "undecided", ""","reason":"budget.states","queryReasons":{"b":"z.late","a":"budget.query-build","c":"m.mid"} """),
            Row(1, "baha", "undecided", ""","reason":"budget.states","queryReasons":{"a":"budget.query-build"} """),
        ], Words);

        Assert.Equal("budget.query-build", rows[0].QueryReason);
        Assert.Same(rows[0].QueryReason, rows[1].QueryReason);
        Assert.Same(rows[0].Reason, rows[1].Reason);
    }

    [Fact]
    public void ARowRetainsOptionalUnsegmentableAtPosition()
    {
        var rows = PanGlossScreenRows.Read(
        [
            Row(0, "kaonan", "no", ""","reason":"shape.invalid","unsegmentableAt":{"charIndex":1,"offset":2} """),
            Row(1, "baha", "no", ""","reason":"shape.invalid" """),
        ], Words);

        Assert.Equal(new SIL.Motif.Contract.Responses.UnsegmentablePosition(1, 2), rows[0].UnsegmentableAt);
        Assert.Null(rows[1].UnsegmentableAt);
    }

    [Fact]
    public void ManyWordsEachNamingManyQueriesHoldOnlyTheirAnswers()
    {
        const int words = 3_000, queries = 1_000;
        var names = Enumerable.Range(0, queries).Select(at => $"op-{at:D4}/00000000-0000-0000-0000-{at:D12}").ToArray();
        var list = Enumerable.Range(0, words).Select(at => $"w{at:D5}").ToArray();
        var queryMap = "{" + string.Join(",", names.Select(name => "\"" + name + "\":\"undecided\"")) + "}";
        var reasonMap = "{" + string.Join(",", names.Select(name => "\"" + name + "\":\"budget.query-answers\"")) + "}";
        IEnumerable<string> Lines() => list.Select((word, at) =>
            "{\"type\":\"screen-row\",\"index\":" + at + ",\"wordform\":\"" + word + "\",\"outcome\":\"yes\",\"affected\":\"undecided\"," +
            "\"reason\":\"budget.query-answers\",\"queries\":" + queryMap + ",\"queryReasons\":" + reasonMap + "}");

        var rows = PanGlossScreenRows.Read(Lines(), list);

        Assert.Equal(words, rows.Count);
        Assert.All(rows, row => Assert.Equal("budget.query-answers", row.QueryReason));
        Assert.Single(rows.Select(row => row.QueryReason).Distinct(ReferenceEqualityComparer.Instance));
        Assert.Single(rows.Select(row => row.Reason).Distinct(ReferenceEqualityComparer.Instance));
        var retained = RetainedBytes(rows);
        // The old per-word query map held 2,000 strings a word, near 700 MB here.
        Assert.True(retained < 10_000_000, $"retained {retained:N0} bytes");
    }

    // Counts a fixed record cost per row plus each distinct string instance once.
    private static long RetainedBytes(IReadOnlyList<PanGlossScreenRow> rows)
    {
        const long recordBytes = 64;
        var strings = new HashSet<string>(ReferenceEqualityComparer.Instance);
        long usesBytes = 0;
        foreach (var row in rows)
        {
            strings.Add(row.Word);
            strings.Add(row.Outcome);
            if (row.Reason is not null) strings.Add(row.Reason);
            strings.Add(row.Affected);
            if (row.QueryReason is not null) strings.Add(row.QueryReason);
            usesBytes += row.Uses.Count * (long)IntPtr.Size;
            foreach (var use in row.Uses) strings.Add(use);
        }

        return rows.Count * recordBytes + usesBytes + strings.Sum(text => 22L + 2L * text.Length);
    }
}
