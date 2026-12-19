using SIL.Motif.Contract.Gdr;
using Xunit;

namespace SIL.Motif.Tests.Contract.Gdr;

public sealed class GuidePatternBlockTests
{
    private static readonly Guid Pos = new("00000001-0000-0000-0000-000000000001");
    private static readonly GuidePatternBlock Block = new("cli:person", GuidePatternBlock.PersonClass,
        new DateTimeOffset(2026, 12, 9, 10, 30, 0, TimeSpan.Zero), Pos, null, null, "c1:0123456789abcdef", "c1:fedcba9876543210", ["en", "fr"]);

    // Each line as a paragraph; a narrowing line carries its link.
    private static List<GuidePatternLine> Paragraphs(IEnumerable<string> lines) =>
        [.. lines.Select(line => new GuidePatternLine(line, line.StartsWith("pos: ", StringComparison.Ordinal) ? [Pos] : [], ""))];

    [Fact]
    public void ABlockRoundTripsThroughItsLines()
    {
        var lines = Block.Lines(_ => "Noun");
        Assert.Equal(GuidePatternBlock.OpeningFence, lines[0]);
        Assert.Contains("pos: Noun", lines);
        var parsed = GuidePatternBlock.TryParse(Paragraphs(lines), out var problem);
        Assert.Null(problem);
        Assert.Equal(Block, parsed);
    }

    [Fact]
    public void ARetirementRoundTripsAndTheFirstOfSeveralIsKept()
    {
        var retired = Block with { Retirement = new GuidePatternRetirement("cli:person", new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero)) };
        var lines = retired.Lines(_ => "Noun").ToList();
        Assert.Contains("retired: cli:person 2026-12-10T08:00:00Z", lines);
        Assert.Equal(retired, GuidePatternBlock.TryParse(Paragraphs(lines), out _));

        lines.Insert(lines.Count - 1, "retired: mcp:agent 2026-12-11T08:00:00Z");
        Assert.Equal(retired, GuidePatternBlock.TryParse(Paragraphs(lines), out _));
    }

    [Fact]
    public void AnUntaggedHashOrAnImpreciseTimeIsAProblem()
    {
        var lines = Block.Lines(_ => "Noun").ToList();
        var untagged = lines.Select(line => line.StartsWith("stamp: ", StringComparison.Ordinal) ? "stamp: 0123456789abcdef" : line);
        Assert.Null(GuidePatternBlock.TryParse(Paragraphs(untagged), out var problem));
        Assert.Contains("tagged hash", problem);
        var loose = lines.Select(line => line.StartsWith("at: ", StringComparison.Ordinal) ? "at: 12/09/2026" : line);
        Assert.Null(GuidePatternBlock.TryParse(Paragraphs(loose), out _));
        Assert.Null(GuidePatternBlock.TryParse(Paragraphs(lines.Where(line => !line.StartsWith("morphemes: ", StringComparison.Ordinal))), out _));
    }

    [Fact]
    public void AnEmptyParagraphAtTheEndIsSkipped()
    {
        var lines = Block.Lines(_ => "Noun").Append("").ToList();
        Assert.Equal(Block, GuidePatternBlock.TryParse(Paragraphs(lines), out _));
        var a = Guid.NewGuid();
        Assert.Equal([a], GuidePatternBlock.TryParseForm([new GuidePatternLine("x", [a], ""), new GuidePatternLine("", [], "")], out _));
    }

    [Theory]
    [InlineData("version: 4")]
    [InlineData("class: robot")]
    [InlineData("at: yesterday")]
    [InlineData("colour: red")]
    public void AnUnknownOrBadLineIsAProblemNotAGuess(string replacement)
    {
        var lines = Block.Lines(_ => "Noun").ToList();
        lines[lines.FindIndex(line => line.Split(':')[0] == replacement.Split(':')[0] || line.StartsWith("by:", StringComparison.Ordinal))] = replacement;
        Assert.Null(GuidePatternBlock.TryParse(Paragraphs(lines), out var problem));
        Assert.NotNull(problem);
    }

    [Fact]
    public void AMissingClosingFenceOrTrailingTextIsAProblem()
    {
        var lines = Block.Lines(_ => "Noun").ToList();
        Assert.Null(GuidePatternBlock.TryParse(Paragraphs(lines.Take(lines.Count - 1)), out _));
        Assert.Null(GuidePatternBlock.TryParse(Paragraphs([.. lines, "more"]), out _));
    }

    [Fact]
    public void AFormLineIsLinksJoinedByPlusAndNothingElse()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Assert.Equal([a, b], GuidePatternBlock.TryParseForm([new GuidePatternLine("x + y", [a, b], " + ")], out _));
        Assert.Null(GuidePatternBlock.TryParseForm([new GuidePatternLine("x y", [a, b], " ")], out _));
        Assert.Null(GuidePatternBlock.TryParseForm([new GuidePatternLine("x and y", [a, b], " and ")], out _));
        Assert.Null(GuidePatternBlock.TryParseForm([new GuidePatternLine("text", [], "text")], out _));
        Assert.Empty(GuidePatternBlock.TryParseForm([new GuidePatternLine("(none)", [], "(none)")], out _)!);
        Assert.Null(GuidePatternBlock.TryParseForm([new GuidePatternLine("(none) x", [], "(none) x")], out _));
        Assert.Null(GuidePatternBlock.TryParseForm([new GuidePatternLine("x", [a], ""), new GuidePatternLine("y", [b], "")], out _));
    }

    [Fact]
    public void AnApprovedBlockWritesVersionThreeAndReadsBackAndOlderVersionsRefuseTheLine()
    {
        var approval = new GuidePatternApproval("cli:person", new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero));
        var reaffirmation = new GuidePatternReaffirmation("cli:person", new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero), "still holds");
        var block = new GuidePatternBlock("a", GuidePatternBlock.AgentClass, new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero), null, null, null,
            "c1:0123456789abcdef", "c1:fedcba9876543210", ["en"], Reaffirmations: [reaffirmation], Approval: approval);
        var lines = block.Lines(_ => "x");
        Assert.Contains("version: 3", lines);
        var back = GuidePatternBlock.TryParse([.. lines.Select(line => new GuidePatternLine(line, [], line))], out var problem);
        Assert.Null(problem);
        Assert.Equal(block, back);
        var asVersionTwo = lines.Select(line => line == "version: 3" ? "version: 2" : line).ToList();
        Assert.Null(GuidePatternBlock.TryParse([.. asVersionTwo.Select(line => new GuidePatternLine(line, [], line))], out var wrongVersion));
        Assert.Contains("version 3", wrongVersion, StringComparison.Ordinal);
    }

    [Fact]
    public void AReaffirmedBlockWritesVersionTwoAndReadsBackAndVersionOneRefusesTheLine()
    {
        var reaffirmation = new GuidePatternReaffirmation("cli:person", new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero), "still holds, see GDR-2");
        var block = new GuidePatternBlock("a", GuidePatternBlock.AgentClass, new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero), null, null, null,
            "c1:0123456789abcdef", "c1:fedcba9876543210", ["en"], Reaffirmations: [reaffirmation]);
        var lines = block.Lines(_ => "x");
        Assert.Contains("version: 2", lines);
        var back = GuidePatternBlock.TryParse([.. lines.Select(line => new GuidePatternLine(line, [], line))], out var problem);
        Assert.Null(problem);
        Assert.Equal(block, back);
        var asVersionOne = lines.Select(line => line == "version: 2" ? "version: 1" : line).ToList();
        Assert.Null(GuidePatternBlock.TryParse([.. asVersionOne.Select(line => new GuidePatternLine(line, [], line))], out var wrongVersion));
        Assert.Contains("version 2", wrongVersion, StringComparison.Ordinal);
    }
}
